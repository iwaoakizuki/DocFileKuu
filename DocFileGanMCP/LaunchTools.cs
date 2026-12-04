using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using DocFileKuu.Integration;

namespace DocFileKuuMCP;

[McpServerToolType]
internal sealed class LaunchTools(HostClient client)
{
    private static readonly JsonSerializerOptions JsonIndented = new() { WriteIndented = true };

    [McpServerTool(Name = "open_docfilegan")]
    [Description("Open or reactivate the DocFileKuu GUI window.")]
    public Task<CallToolResult> Open(CancellationToken cancellationToken) => ShowAsync("OpenGui", cancellationToken);

    [McpServerTool(Name = "new_docfilegan_window")]
    [Description("Open a new DocFileKuu main window inside the single GUI process, or start the GUI with its first window.")]
    public Task<CallToolResult> NewWindow(CancellationToken cancellationToken) =>
        ShowAsync("NewGuiWindow", cancellationToken);

    [McpServerTool(Name = "open_vault_folder")]
    [Description("Open the DocFileKuu vault folder (default: %USERPROFILE%\\DocFileKuu) in Windows Explorer.")]
    public async Task<CallToolResult> OpenVaultFolder(CancellationToken cancellationToken)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            var reply = await client.CallAsync("OpenVaultFolder", cancellationToken);
            return ToResult(reply, reply.PayloadJson ?? reply.Message);
        }
        catch (Exception ex) { return ErrorResult("LAUNCH_FAILED", ex.Message); }
    }

    [McpServerTool(Name = "get_docfilekuu_status")]
    [Description("Get DocFileKuu resident host status, vault/staging paths, document counts, and whether the Gemini API key is configured (never exposes secret values).")]
    public async Task<CallToolResult> GetStatus(CancellationToken cancellationToken)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            var (reply, snap) = await client.CallWithPayloadAsync<object, HostSnapshotDto>("GetSnapshot", null, cancellationToken);
            if (!reply.Success) return ToResult(reply, "");
            var body = JsonSerializer.Serialize(new
            {
                reply.HostPid,
                reply.GuiPid,
                reply.State,
                snap?.TotalDocumentCount,
                snap?.StagingCount,
                snap?.UnanalyzedStagingCount,
                Settings = snap?.Settings
            }, JsonIndented);
            return OkResult(body);
        }
        catch (Exception ex) { return ErrorResult("STATUS_FAILED", ex.Message); }
    }

    [McpServerTool(Name = "configure_docfilekuu")]
    [Description("Configure DocFileKuu settings such as vaultPath, geminiModel, or importApiKeyFromPath (imports an API key from a local file into DPAPI storage without exposing the key).")]
    public async Task<CallToolResult> Configure(
        [Description("Optional absolute vault folder path.")] string? vaultPath = null,
        [Description("Optional Gemini model name (e.g. gemini-flash-latest or gemini-3.8-flash).")] string? geminiModel = null,
        [Description("Optional local file path containing the Gemini API key to encrypt and save in %LOCALAPPDATA%\\DocFileKuu.")] string? importApiKeyFromPath = null,
        [Description("Set true to clear the stored API key.")] bool clearApiKey = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            var input = new UpdateSettingsInput(
                VaultPath: vaultPath,
                GeminiModel: geminiModel,
                ImportApiKeyFromPath: importApiKeyFromPath,
                ClearApiKey: clearApiKey);
            var reply = await client.CallAsync("UpdateSettings", cancellationToken, JsonSerializer.Serialize(input));
            return ToResult(reply, reply.PayloadJson ?? reply.Message);
        }
        catch (Exception ex) { return ErrorResult("CONFIGURE_FAILED", ex.Message); }
    }

    [McpServerTool(Name = "list_staging_items")]
    [Description("Scan and list files/folders currently in the desktop DocFileKuu staging folder, including new drops and active edit copies.")]
    public async Task<CallToolResult> ListStagingItems(CancellationToken cancellationToken)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            var reply = await client.CallAsync("ListStaging", cancellationToken);
            return ToResult(reply, reply.PayloadJson ?? "[]");
        }
        catch (Exception ex) { return ErrorResult("STAGING_FAILED", ex.Message); }
    }

    [McpServerTool(Name = "retry_staging_analysis")]
    [Description("Run or retry Gemini AI analysis for pending or failed items in the desktop DocFileKuu staging folder.")]
    public async Task<CallToolResult> RetryStagingAnalysis(
        [Description("Optional comma-separated staging item IDs; omit to retry all draft items.")] string? stagingIdsCsv = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            var ids = string.IsNullOrWhiteSpace(stagingIdsCsv)
                ? null
                : stagingIdsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            var reply = await client.CallAsync("RetryStagingAnalysis", cancellationToken, ids is null ? null : JsonSerializer.Serialize(ids));
            return ToResult(reply, reply.PayloadJson ?? reply.Message);
        }
        catch (Exception ex) { return ErrorResult("ANALYSIS_FAILED", ex.Message); }
    }

    [McpServerTool(Name = "commit_staging_items")]
    [Description("Commit ready documents, attachments, and edited copies from the desktop DocFileKuu staging folder into the vault and clean up processed staging files (equivalent to clicking OK).")]
    public async Task<CallToolResult> CommitStagingItems(
        [Description("Optional comma-separated staging item IDs to commit; omit to commit all ready items.")] string? stagingIdsCsv = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            var ids = string.IsNullOrWhiteSpace(stagingIdsCsv)
                ? null
                : stagingIdsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            var reply = await client.CallAsync("CommitStaging", cancellationToken, JsonSerializer.Serialize(new CommitStagingInput(ids)));
            return ToResult(reply, reply.PayloadJson ?? reply.Message);
        }
        catch (Exception ex) { return ErrorResult("COMMIT_FAILED", ex.Message); }
    }

    [McpServerTool(Name = "search_documents")]
    [Description("Search documents in DocFileKuu using natural language (interpreted via DocFileKuu's AI API), flat category/relation filters, or date ranges, and optionally display the candidates in the GUI.")]
    public async Task<CallToolResult> SearchDocuments(
        [Description("Optional natural language query or keyword.")] string? query = null,
        [Description("Optional category name filter.")] string? categoryName = null,
        [Description("Optional relation name filter (e.g. から来た, へ送った, 受け取った, 一種である).")] string? relationName = null,
        [Description("Optional start date (YYYY-MM-DD).")] string? timeFromIso = null,
        [Description("Optional end date (YYYY-MM-DD).")] string? timeToIso = null,
        [Description("Whether to use DocFileKuu's AI API to interpret the natural language query (default true when query is provided).")] bool useAiInterpretation = true,
        [Description("Whether to push the search result to open DocFileKuu GUI windows (default true).")] bool updateGui = true,
        [Description("Maximum number of document cards to return (default 30).")] int limit = 30,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            var filters = new List<SearchFilterItem>();
            if (!string.IsNullOrWhiteSpace(categoryName) || !string.IsNullOrWhiteSpace(relationName))
            {
                var label = !string.IsNullOrWhiteSpace(categoryName) && !string.IsNullOrWhiteSpace(relationName)
                    ? $"{categoryName}・{relationName}"
                    : categoryName ?? relationName!;
                filters.Add(new SearchFilterItem(label, CategoryName: categoryName, RelationName: relationName));
            }

            var input = new SearchQueryInput(
                NaturalLanguageText: query,
                SelectedFilters: filters,
                TimeFromIso: timeFromIso,
                TimeToIso: timeToIso,
                UseAiInterpretation: useAiInterpretation && !string.IsNullOrWhiteSpace(query),
                RefreshOptionsForNextStep: true,
                PushToGui: updateGui,
                Limit: limit);

            var reply = await client.CallAsync("SearchDocuments", cancellationToken, JsonSerializer.Serialize(input));
            return ToResult(reply, reply.PayloadJson ?? "{}");
        }
        catch (Exception ex) { return ErrorResult("SEARCH_FAILED", ex.Message); }
    }

    [McpServerTool(Name = "get_document")]
    [Description("Get full details of a document by documentId, including heading, summary, flat classifications, attachments, peer group members, versions, and extracted text.")]
    public async Task<CallToolResult> GetDocument(
        [Description("Target document ID (e.g. doc_...).")] string documentId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            var reply = await client.CallAsync("GetDocumentDetail", cancellationToken, JsonSerializer.Serialize(documentId));
            return ToResult(reply, reply.PayloadJson ?? "{}");
        }
        catch (Exception ex) { return ErrorResult("GET_DOCUMENT_FAILED", ex.Message); }
    }

    [McpServerTool(Name = "open_document_for_edit")]
    [Description("Create or reuse an edit copy of the specified document in the desktop DocFileKuu staging folder, record its version mapping, and optionally open it in the OS associated application.")]
    public async Task<CallToolResult> OpenDocumentForEdit(
        [Description("Target document ID.")] string documentId,
        [Description("Set true (default) to launch the external associated app, or false to only stage the edit copy.")] bool launchExternalApp = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            var reply = await client.CallAsync("OpenForEdit", cancellationToken, JsonSerializer.Serialize(new OpenForEditInput(documentId, launchExternalApp)));
            return ToResult(reply, reply.PayloadJson ?? reply.Message);
        }
        catch (Exception ex) { return ErrorResult("OPEN_EDIT_FAILED", ex.Message); }
    }

    [McpServerTool(Name = "update_document_metadata")]
    [Description("Update human-authored metadata on a document or staging draft (heading, summary, add/remove category, or ban a deleted category so AI never recreates it).")]
    public async Task<CallToolResult> UpdateDocumentMetadata(
        [Description("Document ID (doc_...) or staging item ID (stg_...).")] string targetId,
        [Description("Optional new heading.")] string? heading = null,
        [Description("Optional new summary.")] string? summary = null,
        [Description("Optional category name to add as human-confirmed classification.")] string? addCategoryName = null,
        [Description("Optional relation name when adding category (default: 一種である).")] string? addRelationName = null,
        [Description("Optional value text when adding category.")] string? addValueText = null,
        [Description("Optional classification fact ID (dcr_...) to remove.")] string? removeClassificationId = null,
        [Description("Optional category ID (cat_...) to delete globally and ban from future AI recreation.")] string? deleteAndBanCategoryId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            if (targetId.StartsWith("stg_", StringComparison.Ordinal))
            {
                var draftReq = new UpdateStagingDraftInput(targetId, Heading: heading, Summary: summary);
                var sReply = await client.CallAsync("UpdateStagingDraft", cancellationToken, JsonSerializer.Serialize(draftReq));
                return ToResult(sReply, sReply.PayloadJson ?? sReply.Message);
            }

            List<ClassificationFactDto>? upserts = null;
            if (!string.IsNullOrWhiteSpace(addCategoryName))
            {
                upserts =
                [
                    new ClassificationFactDto(
                        Id: "",
                        CategoryId: "",
                        CategoryName: addCategoryName.Trim(),
                        RelationTypeId: "",
                        RelationName: string.IsNullOrWhiteSpace(addRelationName) ? "一種である" : addRelationName.Trim(),
                        ValueType: string.IsNullOrWhiteSpace(addValueText) ? "none" : "text",
                        DisplayValue: addValueText,
                        Source: "human")
                ];
            }

            var input = new UpdateDocumentMetadataInput(
                DocumentId: targetId,
                Heading: heading,
                Summary: summary,
                UpsertClassifications: upserts,
                RemoveClassificationIds: string.IsNullOrWhiteSpace(removeClassificationId) ? null : [removeClassificationId],
                DeleteAndBanCategoryId: deleteAndBanCategoryId);

            var reply = await client.CallAsync("UpdateDocumentMetadata", cancellationToken, JsonSerializer.Serialize(input));
            return ToResult(reply, reply.PayloadJson ?? reply.Message);
        }
        catch (Exception ex) { return ErrorResult("UPDATE_METADATA_FAILED", ex.Message); }
    }

    [McpServerTool(Name = "manage_document_relations")]
    [Description("Manage attachments (attach a staging non-document/folder or document to a parent document, or detach back to staging) and equal peer document groups (group, merge, or remove).")]
    public async Task<CallToolResult> ManageDocumentRelations(
        [Description("Action: 'attach', 'detach', 'group_add', 'group_merge', or 'group_remove'.")] string action,
        [Description("Primary document ID or child staging/document ID.")] string primaryId,
        [Description("Target parent document ID (for attach) or peer document ID (for group_add/group_merge).")] string? secondaryId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            if (action.Equals("attach", StringComparison.OrdinalIgnoreCase))
            {
                var reply = await client.CallAsync("ManageAttachment", cancellationToken,
                    JsonSerializer.Serialize(new ManageAttachmentInput(primaryId, TargetDocumentId: secondaryId, DetachToStaging: false)));
                return ToResult(reply, reply.Message);
            }
            if (action.Equals("detach", StringComparison.OrdinalIgnoreCase))
            {
                var reply = await client.CallAsync("ManageAttachment", cancellationToken,
                    JsonSerializer.Serialize(new ManageAttachmentInput(primaryId, DetachToStaging: true)));
                return ToResult(reply, reply.Message);
            }

            var grpAction = action.Equals("group_merge", StringComparison.OrdinalIgnoreCase) ? "merge" :
                action.Equals("group_remove", StringComparison.OrdinalIgnoreCase) ? "remove" : "add";
            var grpReply = await client.CallAsync("ManageGroup", cancellationToken,
                JsonSerializer.Serialize(new ManageGroupInput(grpAction, primaryId, SecondaryDocumentId: secondaryId)));
            return ToResult(grpReply, grpReply.Message);
        }
        catch (Exception ex) { return ErrorResult("RELATION_FAILED", ex.Message); }
    }

    private async Task<CallToolResult> ShowAsync(string operation, CancellationToken cancellationToken)
    {
        try
        {
            await client.EnsureStartedAsync(cancellationToken);
            var reply = await client.CallAsync(operation, cancellationToken);
            if (!reply.Success) return ToResult(reply, "");
            return OkResult($"{reply.Message} (processId: {reply.GuiPid})");
        }
        catch (Exception ex) { return ErrorResult("LAUNCH_FAILED", ex.Message); }
    }

    private static CallToolResult ToResult(HostReply reply, string successText) =>
        reply.Success ? OkResult(successText) : ErrorResult(reply.Code, reply.Message);

    private static CallToolResult OkResult(string text) =>
        new() { IsError = false, Content = [new TextContentBlock { Text = text }] };

    private static CallToolResult ErrorResult(string code, string message) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = $"{code}: {message}" }] };
}
