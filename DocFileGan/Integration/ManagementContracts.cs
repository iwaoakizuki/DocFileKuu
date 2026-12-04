using System.Text.Json.Serialization;

namespace DocFileKuu.Integration;

internal sealed record VaultSettingsDto(
    string VaultPath,
    string StagingPath,
    string DataDirectory,
    string AiProvider,
    string GeminiModel,
    bool ApiKeyConfigured,
    bool AutoStartEnabled);

internal sealed record UpdateSettingsInput(
    string? VaultPath = null,
    string? GeminiModel = null,
    string? NewApiKey = null,
    string? ImportApiKeyFromPath = null,
    bool ClearApiKey = false,
    bool? AutoStartEnabled = null);

internal sealed record ClassificationFactDto(
    string Id,
    string CategoryId,
    string CategoryName,
    string RelationTypeId,
    string RelationName,
    string ValueType,
    string? DisplayValue = null,
    double? NumericValue = null,
    string? DateIso = null,
    string? MonthDay = null,
    string? DatePrecision = null,
    string? Currency = null,
    string Source = "ai");

internal sealed record AttachmentDto(
    string DocumentId,
    string FileName,
    string Extension,
    bool IsDocument,
    string Heading,
    long FileSize);

internal sealed record GroupMemberDto(
    string GroupId,
    string DocumentId,
    string Heading,
    string FileName,
    string Extension);

internal sealed record GeneralLinkDto(
    string Id,
    string TargetDocumentId,
    string TargetHeading,
    string LinkType,
    string Rationale,
    string Source);

internal sealed record DocumentVersionDto(
    string Id,
    int VersionNo,
    string OriginalFileName,
    long FileSize,
    string ContentSha256,
    string SavedAt,
    string Note);

internal sealed record DocumentCardDto(
    string Id,
    string FileName,
    string Extension,
    string AssociatedAppName,
    bool IsDocument,
    string? AttachedToDocumentId,
    string Heading,
    string HeadingSource,
    string Summary,
    string SummarySource,
    int CurrentVersionNo,
    long FileSize,
    string FileCreatedAt,
    string FileModifiedAt,
    string RegisteredAt,
    string UpdatedAt,
    string AnalysisState,
    List<ClassificationFactDto> Classifications,
    List<AttachmentDto> Attachments,
    List<GroupMemberDto> GroupMembers,
    List<GeneralLinkDto> GeneralLinks,
    bool IsEditingInStaging);

internal sealed record DocumentDetailDto(
    DocumentCardDto Card,
    string ExtractedText,
    List<DocumentVersionDto> Versions);

internal sealed record StagingItemDto(
    string Id,
    string StagingPath,
    string FileName,
    string Extension,
    bool IsFolder,
    string? LinkedDocumentId,
    int? BaseVersionNo,
    bool IsDocumentCandidate,
    string AnalysisState,
    string AnalysisErrorCode,
    string AnalysisErrorMessage,
    string ProposedFileName,
    string Heading,
    bool HeadingEditedByHuman,
    string Summary,
    bool SummaryEditedByHuman,
    List<ClassificationFactDto> Classifications,
    string? TargetParentId,
    string? PendingGroupKey,
    string CommitState,
    long FileSize,
    string DetectedAt,
    string UpdatedAt);

internal sealed record UpdateStagingDraftInput(
    string StagingId,
    bool? IsDocumentCandidate = null,
    string? Heading = null,
    string? Summary = null,
    List<ClassificationFactDto>? Classifications = null,
    string? TargetParentId = null,
    bool ClearTargetParent = false,
    string? PartnerStagingOrDocIdForGroup = null,
    bool ClearPendingGroup = false);

internal sealed record CommitStagingInput(
    List<string>? StagingIds = null);

internal sealed record CommitStagingResultDto(
    int CommittedCount,
    int CleanedUpCount,
    int PendingCleanupCount,
    int SkippedUnassignedNonDocumentCount,
    List<string> CreatedOrUpdatedDocumentIds,
    List<string> Warnings);

internal sealed record SearchOptionChipDto(
    string OptionId,
    string Label,
    string Kind,
    string? CategoryId = null,
    string? CategoryName = null,
    string? RelationTypeId = null,
    string? RelationName = null,
    string? ValueText = null,
    string? TimePreset = null,
    int DocumentCount = 0);

internal sealed record SearchFilterItem(
    string Label,
    string? CategoryId = null,
    string? CategoryName = null,
    string? RelationTypeId = null,
    string? RelationName = null,
    string? ValueText = null,
    double? MinNumber = null,
    double? MaxNumber = null,
    string? DateFromIso = null,
    string? DateToIso = null,
    string? MonthDay = null);

internal sealed record SearchQueryInput(
    string? NaturalLanguageText = null,
    List<SearchFilterItem>? SelectedFilters = null,
    string? TimeFromIso = null,
    string? TimeToIso = null,
    string? TimePreset = null,
    bool UseAiInterpretation = false,
    bool RefreshOptionsForNextStep = false,
    bool PushToGui = false,
    int Limit = 50);

internal sealed record SearchResultDto(
    List<DocumentCardDto> Documents,
    int TotalMatchingCount,
    List<SearchOptionChipDto> SuggestedOptions,
    List<SearchFilterItem> ActiveFilters,
    List<StagingItemDto> AttachableStagingNonDocuments,
    string? MinDocumentDateIso,
    string? MaxDocumentDateIso,
    long SearchStateRevision,
    string? AiNoticeCode = null,
    string? AiNoticeMessage = null);

internal sealed record UpdateDocumentMetadataInput(
    string DocumentId,
    string? Heading = null,
    string? Summary = null,
    List<ClassificationFactDto>? UpsertClassifications = null,
    List<string>? RemoveClassificationIds = null,
    List<string>? RemoveCategoryIds = null,
    string? DeleteAndBanCategoryId = null);

internal sealed record ManageAttachmentInput(
    string ChildDocumentOrStagingId,
    string? TargetDocumentId = null,
    bool DetachToStaging = false);

internal sealed record ManageGroupInput(
    string Action,
    string PrimaryDocumentId,
    string? SecondaryDocumentId = null,
    List<string>? DocumentIds = null,
    string? GroupId = null);

internal sealed record OpenForEditInput(
    string DocumentId,
    bool LaunchExternalApp = true,
    string? SpecificAppPath = null);

internal sealed record OpenForEditResultDto(
    string DocumentId,
    string StagingItemId,
    string StagingCopyPath,
    bool LaunchedExternalApp);

internal sealed record RestoreVersionInput(
    string DocumentId,
    int VersionNo,
    bool OpenCopyOnly = false,
    bool LaunchExternalApp = true);

internal sealed record HostSnapshotDto(
    long StateRevision,
    VaultSettingsDto Settings,
    int TotalDocumentCount,
    int StagingCount,
    int UnanalyzedStagingCount,
    SearchResultDto? PushedSearchResult);
