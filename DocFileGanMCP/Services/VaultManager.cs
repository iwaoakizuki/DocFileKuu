using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using DocFileKuu.Integration;
using DocFileKuuMCP.Ai;
using DocFileKuuMCP.Configuration;
using DocFileKuuMCP.Extraction;
using DocFileKuuMCP.Persistence;
using DocFileKuuMCP.Platform;

namespace DocFileKuuMCP.Services;

internal sealed class VaultManager : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IPlatformServices platform;
    private readonly AppSettingsStore settings;
    private readonly DocumentContentExtractor extractor = new();
    private readonly IAiProvider aiProvider;
    private readonly Func<CancellationToken, Task>? notifyStagingGuiPopup;

    private readonly object dbSwapLock = new();
    private VaultDatabase db;
    private FileSystemWatcher? stagingWatcher;
    private readonly ConcurrentDictionary<string, DateTimeOffset> pendingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> inFlightOrQueuedAnalysis = new(StringComparer.Ordinal);
    private readonly Channel<string> analysisQueue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim scanGate = new(1, 1);
    private readonly SemaphoreSlim commitGate = new(1, 1);

    private long stateRevision = 1;
    private long searchRevision = 1;
    private SearchResultDto? pushedSearchResult;
    private CancellationTokenSource? loopCts;
    private Task? monitorTask;
    private Task? analysisWorkerTask;

    public VaultManager(
        IPlatformServices platform,
        AppSettingsStore settings,
        IAiProvider aiProvider,
        Func<CancellationToken, Task>? notifyStagingGuiPopup = null)
    {
        this.platform = platform;
        this.settings = settings;
        this.aiProvider = aiProvider;
        this.notifyStagingGuiPopup = notifyStagingGuiPopup;
        db = new VaultDatabase(settings.VaultPath, platform);
        Directory.CreateDirectory(settings.StagingPath);
    }

    public VaultDatabase Database
    {
        get { lock (dbSwapLock) return db; }
    }

    public long StateRevision => Interlocked.Read(ref stateRevision);

    private void BumpState() => Interlocked.Increment(ref stateRevision);

    public void Start(CancellationToken hostToken)
    {
        loopCts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        var ct = loopCts.Token;
        SetupWatcher();
        EnqueueFullStagingScan();
        monitorTask = Task.Run(() => MonitorStagingLoopAsync(ct), ct);
        analysisWorkerTask = Task.Run(() => AnalysisWorkerLoopAsync(ct), ct);
    }

    private void SetupWatcher()
    {
        stagingWatcher?.Dispose();
        stagingWatcher = null;
        var stagingDir = settings.StagingPath;
        Directory.CreateDirectory(stagingDir);

        var watcher = new FileSystemWatcher(stagingDir)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        watcher.Created += (_, e) => QueueCandidatePath(e.FullPath);
        watcher.Changed += (_, e) => QueueCandidatePath(e.FullPath);
        watcher.Renamed += (_, e) =>
        {
            QueueCandidatePath(e.FullPath);
            EnqueueFullStagingScan();
        };
        watcher.Deleted += (_, _) => EnqueueFullStagingScan();
        watcher.Error += (_, _) => EnqueueFullStagingScan();
        watcher.EnableRaisingEvents = true;
        stagingWatcher = watcher;
    }

    private void QueueCandidatePath(string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        if (IsIgnoredTemporaryEntry(name)) return;
        pendingPaths[Path.GetFullPath(fullPath)] = DateTimeOffset.UtcNow;
    }

    public void EnqueueFullStagingScan()
    {
        try
        {
            var stagingDir = settings.StagingPath;
            if (!Directory.Exists(stagingDir)) return;
            foreach (var entry in Directory.EnumerateFileSystemEntries(stagingDir))
            {
                var name = Path.GetFileName(entry);
                if (!IsIgnoredTemporaryEntry(name))
                    pendingPaths[Path.GetFullPath(entry)] = DateTimeOffset.UtcNow;
            }
            pendingPaths["__FULL_SWEEP__"] = DateTimeOffset.UtcNow;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient enumeration errors; next periodic scan will retry.
        }
    }

    private static bool IsIgnoredTemporaryEntry(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (name.StartsWith("~$", StringComparison.Ordinal) || name.StartsWith(".~", StringComparison.Ordinal)) return true;
        var ext = Path.GetExtension(name);
        return ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".crdownload", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".part", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase);
    }

    private async Task MonitorStagingLoopAsync(CancellationToken ct)
    {
        var lastPeriodicSweep = DateTimeOffset.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(350, ct);
                if (DateTimeOffset.UtcNow - lastPeriodicSweep > TimeSpan.FromSeconds(8))
                {
                    lastPeriodicSweep = DateTimeOffset.UtcNow;
                    EnqueueFullStagingScan();
                }

                await ProcessPendingStagingPathsAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("STAGING_MONITOR_ERROR: " + ex.GetType().Name);
            }
        }
    }

    public async Task ScanStagingNowAsync(CancellationToken ct)
    {
        EnqueueFullStagingScan();
        await ProcessPendingStagingPathsAsync(ct, immediate: true);
    }

    private void TryQueueAnalysis(string stagingId)
    {
        if (inFlightOrQueuedAnalysis.TryAdd(stagingId, 0))
            analysisQueue.Writer.TryWrite(stagingId);
    }

    private async Task ProcessPendingStagingPathsAsync(CancellationToken ct, bool immediate = false)
    {
        await scanGate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var readyKeys = pendingPaths
                .Where(kv => immediate || (now - kv.Value).TotalMilliseconds >= 300)
                .Select(kv => kv.Key)
                .ToList();

            if (readyKeys.Count == 0) return;

            var doSweep = false;
            var newlyQueuedForAi = false;

            foreach (var key in readyKeys)
            {
                pendingPaths.TryRemove(key, out _);
                if (key == "__FULL_SWEEP__")
                {
                    doSweep = true;
                    continue;
                }

                if (Directory.Exists(key))
                {
                    var folderHash = ComputeDirectoryFingerprint(key);
                    var folderSize = ComputeDirectoryTotalBytes(key);
                    Database.UpsertStagingDetection(key, isFolder: true, fileSize: folderSize, sha256: folderHash);
                    BumpState();
                    continue;
                }

                if (!File.Exists(key))
                    continue;

                if (!platform.IsFileReadyForRead(key))
                {
                    pendingPaths[key] = DateTimeOffset.UtcNow;
                    continue;
                }

                string sha;
                long size;
                try
                {
                    using var fs = new FileStream(key, FileMode.Open, FileAccess.Read, FileShare.Read);
                    size = fs.Length;
                    sha = Convert.ToHexString(SHA256.HashData(fs));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    pendingPaths[key] = DateTimeOffset.UtcNow;
                    continue;
                }

                var item = Database.UpsertStagingDetection(key, isFolder: false, fileSize: size, sha256: sha);
                BumpState();
                if (item.AnalysisState == "pending")
                {
                    TryQueueAnalysis(item.Id);
                    newlyQueuedForAi = true;
                }
            }

            if (doSweep)
            {
                var stagingDir = settings.StagingPath;
                if (Directory.Exists(stagingDir))
                {
                    var currentSet = Directory.EnumerateFileSystemEntries(stagingDir)
                        .Where(p => !IsIgnoredTemporaryEntry(Path.GetFileName(p)))
                        .Select(Path.GetFullPath)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    foreach (var pendingClean in Database.ListStagingItems().Where(s => s.CommitState == "saved_pending_cleanup"))
                    {
                        var (_, _) = TryCleanupStagingEntry(pendingClean);
                    }

                    Database.RemoveMissingDraftStagingItems(currentSet);

                    // Ensure no 'pending' item is ever stranded out of the worker queue!
                    foreach (var stranded in Database.ListStagingItems().Where(s => !s.IsFolder && s.CommitState == "draft" && s.AnalysisState == "pending"))
                    {
                        TryQueueAnalysis(stranded.Id);
                    }
                    BumpState();
                }
            }

            if (newlyQueuedForAi && notifyStagingGuiPopup is not null)
            {
                try { await notifyStagingGuiPopup(ct); }
                catch { /* Best-effort popup notification */ }
            }
        }
        finally
        {
            scanGate.Release();
        }
    }

    private async Task AnalysisWorkerLoopAsync(CancellationToken ct)
    {
        await foreach (var stagingId in analysisQueue.Reader.ReadAllAsync(ct))
        {
            try
            {
                await AnalyzeSingleStagingItemAsync(stagingId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("ANALYSIS_WORKER_ERROR: " + ex.GetType().Name);
            }
            finally
            {
                inFlightOrQueuedAnalysis.TryRemove(stagingId, out _);
                // If content changed mid-analysis, re-queue immediately so it never stays stuck in 'analyzing'!
                var latest = Database.GetStagingItemById(stagingId);
                if (latest is { CommitState: "draft", IsFolder: false, AnalysisState: "pending" or "analyzing" })
                {
                    Database.MarkStagingAnalysisFailure(stagingId, "pending", "", "", latest.IsDocumentCandidate, "");
                    TryQueueAnalysis(stagingId);
                }
            }
        }
    }

    public async Task AnalyzeSingleStagingItemAsync(string stagingId, CancellationToken ct)
    {
        var item = Database.GetStagingItemById(stagingId);
        if (item is null || item.IsFolder || item.CommitState != "draft")
            return;

        if (!File.Exists(item.StagingPath) || !platform.IsFileReadyForRead(item.StagingPath))
            return;

        var (expectedSha, _) = Database.GetStagingVersionContext(stagingId);
        var extraction = extractor.Extract(item.StagingPath);
        if (!extraction.Success)
        {
            Database.MarkStagingAnalysisFailure(
                stagingId,
                "failed",
                extraction.ErrorCode,
                extraction.ErrorMessage,
                fallbackIsDoc: false,
                extractedText: "");
            BumpState();
            return;
        }

        // Known binary non-documents (.png, .jpg, .zip, etc.) are immediately classified as non-documents without wasting an LLM call!
        if (extraction.ExtractedKind == "non_document_binary")
        {
            Database.ApplyAiAnalysisToStaging(
                stagingId,
                expectedSha,
                "",
                new AiDocumentAnalysisResponse(
                    IsDocument: false,
                    ProposedBaseFileName: Path.GetFileNameWithoutExtension(item.FileName),
                    Heading: Path.GetFileNameWithoutExtension(item.FileName),
                    Summary: "",
                    Classifications: [],
                    GeneralLinks: []));
            BumpState();
            return;
        }

        Database.MarkStagingAnalyzing(stagingId, extraction.Text);
        BumpState();

        try
        {
            var aiReq = new AiDocumentAnalysisRequest(
                FileName: item.FileName,
                Extension: item.Extension,
                FileSize: item.FileSize,
                ExtractedKind: extraction.ExtractedKind,
                ExtractedText: extraction.Text,
                IsLikelyDocumentByFormat: extraction.IsLikelyDocumentByFormat,
                ExistingCategories: Database.GetActiveCategories(),
                ExistingRelations: Database.GetActiveRelationTypes(),
                BannedCategoryNames: Database.GetGloballyBannedCategoryNames(),
                RecentDocuments: Database.GetRecentDocumentBriefs(20));

            var aiRes = await aiProvider.AnalyzeDocumentAsync(aiReq, ct);
            Database.ApplyAiAnalysisToStaging(stagingId, expectedSha, extraction.Text, aiRes);
            BumpState();
        }
        catch (AiOperationException aiEx)
        {
            var state = aiEx.Code == "AI_NOT_CONFIGURED" ? "skipped_offline" : "failed";
            Database.MarkStagingAnalysisFailure(
                stagingId,
                state,
                aiEx.Code,
                aiEx.Message,
                fallbackIsDoc: extraction.IsLikelyDocumentByFormat,
                extractedText: extraction.Text);
            BumpState();
        }
    }

    public async Task<int> RetryStagingAnalysisAsync(List<string>? targetIds, CancellationToken ct)
    {
        await ScanStagingNowAsync(ct);
        var items = Database.ListStagingItems()
            .Where(s => s.CommitState == "draft" && !s.IsFolder)
            .Where(s => targetIds is null || targetIds.Count == 0 || targetIds.Contains(s.Id))
            .ToList();

        // Fail fast with clear AI error if AI is required and unconfigured!
        if (!aiProvider.IsConfigured)
            throw new AiOperationException("AI_NOT_CONFIGURED", UiText.Get("AiNotConfigured"));

        var count = 0;
        foreach (var item in items)
        {
            await AnalyzeSingleStagingItemAsync(item.Id, ct);
            var refreshed = Database.GetStagingItemById(item.Id);
            if (refreshed?.AnalysisState == "completed") count++;
            else if (refreshed?.AnalysisErrorCode == "AI_OFFLINE_OR_FAILED")
                throw new AiOperationException(refreshed.AnalysisErrorCode, refreshed.AnalysisErrorMessage);
        }
        return count;
    }

    public async Task<CommitStagingResultDto> CommitStagingAsync(CommitStagingInput input, CancellationToken ct)
    {
        await commitGate.WaitAsync(ct);
        try
        {
            await ScanStagingNowAsync(ct);
            var allItems = Database.ListStagingItems();
            var targetSet = input.StagingIds is { Count: > 0 }
                ? input.StagingIds.ToHashSet(StringComparer.Ordinal)
                : null;

            var candidates = allItems
                .Where(s => s.CommitState == "draft" && (targetSet is null || targetSet.Contains(s.Id)))
                .ToList();

            var committedCount = 0;
            var cleanedUpCount = 0;
            var pendingCleanupCount = 0;
            var skippedNonDocCount = 0;
            var warnings = new List<string>();
            var createdOrUpdatedIds = new List<string>();
            var stagingToCommittedDocMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var pendingGroupBuckets = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            // Pass 1: Commit independent documents and edit-copy updates first so attachments referencing them can resolve parent IDs!
            var primaryDocs = candidates
                .Where(s => s.LinkedDocumentId is not null || (s.IsDocumentCandidate && string.IsNullOrWhiteSpace(s.TargetParentId)))
                .ToList();

            foreach (var item in primaryDocs)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (item.LinkedDocumentId is not null)
                    {
                        var (docId, cleaned) = CommitEditedCopy(item);
                        stagingToCommittedDocMap[item.Id] = docId;
                        createdOrUpdatedIds.Add(docId);
                        committedCount++;
                        if (cleaned) cleanedUpCount++; else pendingCleanupCount++;
                    }
                    else
                    {
                        var (docId, cleaned) = CommitNewEntry(item, attachedParentDocId: null);
                        stagingToCommittedDocMap[item.Id] = docId;
                        createdOrUpdatedIds.Add(docId);
                        committedCount++;
                        if (cleaned) cleanedUpCount++; else pendingCleanupCount++;

                        if (!string.IsNullOrWhiteSpace(item.PendingGroupKey))
                        {
                            if (!pendingGroupBuckets.TryGetValue(item.PendingGroupKey, out var list))
                            {
                                list = [];
                                pendingGroupBuckets[item.PendingGroupKey] = list;
                            }
                            list.Add(docId);
                        }
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add($"{item.FileName}: {ex.Message}");
                }
            }

            // Pass 2: Handle non-documents, folders, and explicitly attached documents.
            var dependentItems = candidates.Except(primaryDocs).ToList();
            foreach (var item in dependentItems)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(item.TargetParentId))
                {
                    // Per Section 7.2 #8 & 7.3: Unassigned non-documents stay in staging silently without warning!
                    skippedNonDocCount++;
                    continue;
                }

                string? resolvedParentDocId = null;
                if (stagingToCommittedDocMap.TryGetValue(item.TargetParentId, out var mappedDocId))
                {
                    resolvedParentDocId = mappedDocId;
                }
                else if (Database.GetDocumentPhysicalInfo(item.TargetParentId) is not null)
                {
                    resolvedParentDocId = item.TargetParentId;
                }

                if (string.IsNullOrWhiteSpace(resolvedParentDocId))
                {
                    warnings.Add($"{item.FileName}: Target parent document was not found.");
                    continue;
                }

                try
                {
                    var (attId, cleaned) = CommitNewEntry(item, attachedParentDocId: resolvedParentDocId);
                    createdOrUpdatedIds.Add(attId);
                    committedCount++;
                    if (cleaned) cleanedUpCount++; else pendingCleanupCount++;
                }
                catch (Exception ex)
                {
                    warnings.Add($"{item.FileName}: {ex.Message}");
                }
            }

            // Finalize pending document groups created on staging cards
            foreach (var kv in pendingGroupBuckets)
            {
                if (kv.Key.StartsWith("docgrp:", StringComparison.Ordinal))
                {
                    var existingDocId = kv.Key["docgrp:".Length..];
                    var allGroupDocs = new List<string> { existingDocId };
                    allGroupDocs.AddRange(kv.Value);
                    Database.ManageDocumentGroup(new ManageGroupInput("add", existingDocId, DocumentIds: allGroupDocs));
                }
                else if (kv.Value.Count >= 2)
                {
                    Database.ManageDocumentGroup(new ManageGroupInput("create", kv.Value[0], DocumentIds: kv.Value));
                }
            }

            BumpState();
            return new CommitStagingResultDto(
                CommittedCount: committedCount,
                CleanedUpCount: cleanedUpCount,
                PendingCleanupCount: pendingCleanupCount,
                SkippedUnassignedNonDocumentCount: skippedNonDocCount,
                CreatedOrUpdatedDocumentIds: createdOrUpdatedIds,
                Warnings: warnings);
        }
        finally
        {
            commitGate.Release();
        }
    }

    private (string DocId, bool CleanedUp) CommitNewEntry(StagingItemDto item, string? attachedParentDocId)
    {
        var docId = "doc_" + Guid.NewGuid().ToString("N")[..16];
        var opId = "op_" + Guid.NewGuid().ToString("N")[..16];
        Database.RecordOperationLog(opId, "commit_new", docId, "started", JsonSerializer.Serialize(new { item.Id, item.StagingPath }));

        if (item.IsFolder)
        {
            if (!Directory.Exists(item.StagingPath))
                throw new DirectoryNotFoundException("Staging folder does not exist.");

            var baseName = platform.SanitizeFileNameBase(item.Heading, item.FileName);
            var vaultZipName = AllocateUniqueVaultFileName(baseName, ".zip");
            var vaultZipPath = Path.Combine(Database.FilesDirectoryPath, vaultZipName);
            var tempZipPath = Path.Combine(Database.VaultRootPath, $".tmp_{docId}.zip");
            if (File.Exists(tempZipPath)) File.Delete(tempZipPath);

            ZipFile.CreateFromDirectory(item.StagingPath, tempZipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
            byte[] zipHashBytes;
            long zipSize;
            using (var zfs = File.OpenRead(tempZipPath))
            {
                zipSize = zfs.Length;
                zipHashBytes = SHA256.HashData(zfs);
            }
            var zipSha = Convert.ToHexString(zipHashBytes);
            var histName = $"{docId}_v1.zip";
            var histPath = Path.Combine(Database.HistoryDirectoryPath, histName);

            File.Copy(tempZipPath, histPath, overwrite: true);
            File.Move(tempZipPath, vaultZipPath, overwrite: false);

            var dInfo = new DirectoryInfo(item.StagingPath);
            Database.SaveCommittedNewDocument(
                docId: docId,
                vaultFileName: vaultZipName,
                extension: ".zip",
                isDocument: false,
                attachedToDocumentId: attachedParentDocId,
                heading: string.IsNullOrWhiteSpace(item.Heading) ? item.FileName : item.Heading,
                headingByHuman: item.HeadingEditedByHuman,
                summary: item.Summary,
                summaryByHuman: item.SummaryEditedByHuman,
                extractedText: "",
                sha256: zipSha,
                fileSize: zipSize,
                fileCreatedAtIso: dInfo.CreationTimeUtc.ToString("o", CultureInfo.InvariantCulture),
                fileModifiedAtIso: dInfo.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture),
                historyFileName: histName,
                originalStagingFileName: item.FileName,
                classifications: item.Classifications,
                generalLinks: []);

            var folderDeleted = TryDeleteFolderSafely(item.StagingPath);
            Database.CompleteOrMarkPendingStagingCleanup(item.Id, docId, folderDeleted);
            Database.RecordOperationLog(opId, "commit_new", docId, folderDeleted ? "completed" : "saved_pending_cleanup");
            return (docId, folderDeleted);
        }

        if (!File.Exists(item.StagingPath))
            throw new FileNotFoundException("Staging file does not exist.", item.StagingPath);

        // Copy to same-volume temporary file in vault and verify hash has not changed mid-write!
        var tempVaultFile = Path.Combine(Database.VaultRootPath, $".tmp_{docId}{item.Extension}");
        string copiedSha;
        long copiedSize;
        using (var src = new FileStream(item.StagingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var dst = new FileStream(tempVaultFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            src.CopyTo(dst);
            dst.Flush(flushToDisk: true);
            copiedSize = dst.Length;
            dst.Position = 0;
            copiedSha = Convert.ToHexString(SHA256.HashData(dst));
        }

        var (recordedSha, _) = Database.GetStagingVersionContext(item.Id);
        if (!string.IsNullOrWhiteSpace(recordedSha) && !string.Equals(recordedSha, copiedSha, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(tempVaultFile);
            throw new IOException("File changed during commit; retry after save completes.");
        }

        var rawDetail = GetStagingExtraFields(item.Id);
        var desiredBase = platform.SanitizeFileNameBase(
            !string.IsNullOrWhiteSpace(item.ProposedFileName) ? item.ProposedFileName : item.Heading,
            Path.GetFileNameWithoutExtension(item.FileName));
        var finalVaultFileName = AllocateUniqueVaultFileName(desiredBase, item.Extension);
        var finalVaultPath = Path.Combine(Database.FilesDirectoryPath, finalVaultFileName);
        var historyFileName = $"{docId}_v1{item.Extension}";
        var historyFilePath = Path.Combine(Database.HistoryDirectoryPath, historyFileName);

        File.Copy(tempVaultFile, historyFilePath, overwrite: true);
        File.Move(tempVaultFile, finalVaultPath, overwrite: false);

        var fInfo = new FileInfo(item.StagingPath);
        Database.SaveCommittedNewDocument(
            docId: docId,
            vaultFileName: finalVaultFileName,
            extension: item.Extension,
            isDocument: item.IsDocumentCandidate,
            attachedToDocumentId: attachedParentDocId,
            heading: string.IsNullOrWhiteSpace(item.Heading) ? desiredBase : item.Heading,
            headingByHuman: item.HeadingEditedByHuman,
            summary: item.Summary,
            summaryByHuman: item.SummaryEditedByHuman,
            extractedText: rawDetail.ExtractedText,
            sha256: copiedSha,
            fileSize: copiedSize,
            fileCreatedAtIso: fInfo.CreationTimeUtc.ToString("o", CultureInfo.InvariantCulture),
            fileModifiedAtIso: fInfo.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture),
            historyFileName: historyFileName,
            originalStagingFileName: item.FileName,
            classifications: item.Classifications,
            generalLinks: rawDetail.GeneralLinks);

        var deleted = platform.TryDeleteFileSafely(item.StagingPath, copiedSha);
        Database.CompleteOrMarkPendingStagingCleanup(item.Id, docId, deleted);
        Database.RecordOperationLog(opId, "commit_new", docId, deleted ? "completed" : "saved_pending_cleanup");
        return (docId, deleted);
    }

    private (string DocId, bool CleanedUp) CommitEditedCopy(StagingItemDto item)
    {
        var docId = item.LinkedDocumentId!;
        var phys = Database.GetDocumentPhysicalInfo(docId)
            ?? throw new InvalidOperationException("Original document no longer exists in vault.");

        if (!File.Exists(item.StagingPath))
            throw new FileNotFoundException("Edited staging copy not found.", item.StagingPath);

        var opId = "op_" + Guid.NewGuid().ToString("N")[..16];
        Database.RecordOperationLog(opId, "commit_edit", docId, "started");

        var tempCopy = Path.Combine(Database.VaultRootPath, $".tmp_edit_{docId}{phys.Extension}");
        string newSha;
        long newSize;
        using (var src = new FileStream(item.StagingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var dst = new FileStream(tempCopy, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            src.CopyTo(dst);
            dst.Flush(flushToDisk: true);
            newSize = dst.Length;
            dst.Position = 0;
            newSha = Convert.ToHexString(SHA256.HashData(dst));
        }

        var contentChanged = !string.Equals(newSha, phys.ContentSha256, StringComparison.OrdinalIgnoreCase);
        var vaultFilePath = Path.Combine(Database.FilesDirectoryPath, phys.FileName);

        // Protect existing vault version in history before overwriting (Section 13.1 #2)
        EnsureCurrentVersionBackedUpInHistory(docId, phys.CurrentVersionNo, vaultFilePath, phys.Extension, phys.ContentSha256);

        string? newHistoryName = null;
        string extractedText = "";
        if (contentChanged)
        {
            var nextVer = phys.CurrentVersionNo + 1;
            newHistoryName = $"{docId}_v{nextVer}{phys.Extension}";
            var newHistoryPath = Path.Combine(Database.HistoryDirectoryPath, newHistoryName);
            File.Copy(tempCopy, newHistoryPath, overwrite: true);
            File.Move(tempCopy, vaultFilePath, overwrite: true);
            extractedText = extractor.Extract(vaultFilePath).Text;
        }
        else
        {
            File.Delete(tempCopy);
        }

        var modIso = File.GetLastWriteTimeUtc(item.StagingPath).ToString("o", CultureInfo.InvariantCulture);
        Database.SaveEditedDocumentVersion(
            docId: docId,
            expectedBaseVersionNo: item.BaseVersionNo ?? phys.CurrentVersionNo,
            contentChanged: contentChanged,
            newHistoryFileName: newHistoryName,
            originalStagingFileName: item.FileName,
            newSha256: newSha,
            newFileSize: newSize,
            fileModifiedAtIso: modIso,
            extractedText: extractedText,
            heading: item.Heading,
            headingByHuman: item.HeadingEditedByHuman,
            summary: item.Summary,
            summaryByHuman: item.SummaryEditedByHuman,
            classifications: item.Classifications);

        var deleted = platform.TryDeleteFileSafely(item.StagingPath, newSha);
        Database.CompleteOrMarkPendingStagingCleanup(item.Id, docId, deleted);
        Database.RecordOperationLog(opId, "commit_edit", docId, deleted ? "completed" : "saved_pending_cleanup");
        return (docId, deleted);
    }

    public OpenForEditResultDto OpenDocumentForEdit(OpenForEditInput input)
    {
        var card = Database.GetDocumentCardById(input.DocumentId)
            ?? throw new InvalidOperationException("DOCUMENT_NOT_FOUND");
        var phys = Database.GetDocumentPhysicalInfo(input.DocumentId)
            ?? throw new InvalidOperationException("DOCUMENT_NOT_FOUND");

        var vaultFilePath = Path.Combine(Database.FilesDirectoryPath, phys.FileName);
        if (!File.Exists(vaultFilePath))
            throw new FileNotFoundException("Vault file missing.", vaultFilePath);

        // Reuse existing edit copy in staging if still present (Section 7.7)
        var existingEdit = Database.ListStagingItems()
            .FirstOrDefault(s => s.LinkedDocumentId == input.DocumentId && s.CommitState == "draft");
        if (existingEdit is not null && File.Exists(existingEdit.StagingPath))
        {
            if (input.LaunchExternalApp)
                platform.OpenFileInExternalApp(existingEdit.StagingPath, input.SpecificAppPath);
            return new OpenForEditResultDto(input.DocumentId, existingEdit.Id, existingEdit.StagingPath, input.LaunchExternalApp);
        }

        EnsureCurrentVersionBackedUpInHistory(input.DocumentId, phys.CurrentVersionNo, vaultFilePath, phys.Extension, phys.ContentSha256);

        Directory.CreateDirectory(settings.StagingPath);
        var stagingTarget = AllocateUniqueStagingPath(phys.FileName);
        var fileInfo = new FileInfo(vaultFilePath);

        // Record mapping in DB BEFORE creating the copy in staging so the watcher never mistakes it for a new document! (Section 7.7 / A22)
        var stgItem = Database.RegisterEditSessionBeforeCopy(
            documentId: input.DocumentId,
            targetStagingPath: stagingTarget,
            baseVersionNo: phys.CurrentVersionNo,
            baseSha256: phys.ContentSha256,
            fileSize: fileInfo.Length,
            currentHeading: card.Heading,
            currentSummary: card.Summary,
            currentClassifications: card.Classifications);

        File.Copy(vaultFilePath, stagingTarget, overwrite: false);
        BumpState();

        if (input.LaunchExternalApp)
            platform.OpenFileInExternalApp(stagingTarget, input.SpecificAppPath);

        return new OpenForEditResultDto(input.DocumentId, stgItem.Id, stagingTarget, input.LaunchExternalApp);
    }

    public DocumentCardDto RestoreOrPreviewVersion(RestoreVersionInput input)
    {
        var verInfo = Database.GetVersionPhysicalInfo(input.DocumentId, input.VersionNo)
            ?? throw new InvalidOperationException("VERSION_NOT_FOUND");
        var phys = Database.GetDocumentPhysicalInfo(input.DocumentId)
            ?? throw new InvalidOperationException("DOCUMENT_NOT_FOUND");
        var card = Database.GetDocumentCardById(input.DocumentId)
            ?? throw new InvalidOperationException("DOCUMENT_NOT_FOUND");

        var histPath = Path.Combine(Database.HistoryDirectoryPath, verInfo.HistoryFileName);
        if (!File.Exists(histPath))
            throw new FileNotFoundException("History version file missing.", histPath);

        if (input.OpenCopyOnly)
        {
            var previewDir = Path.Combine(settings.DataDirectory, "preview_versions");
            Directory.CreateDirectory(previewDir);
            var previewPath = Path.Combine(previewDir, $"{Path.GetFileNameWithoutExtension(phys.FileName)}_v{input.VersionNo}{phys.Extension}");
            File.Copy(histPath, previewPath, overwrite: true);
            if (input.LaunchExternalApp)
                platform.OpenFileInExternalApp(previewPath);
            return card;
        }

        // Restore creates a NEW current version without overwriting or destroying past history (Section 9.4 & 13.1 #6)!
        var vaultFilePath = Path.Combine(Database.FilesDirectoryPath, phys.FileName);
        EnsureCurrentVersionBackedUpInHistory(input.DocumentId, phys.CurrentVersionNo, vaultFilePath, phys.Extension, phys.ContentSha256);

        var nextVer = phys.CurrentVersionNo + 1;
        var newHistName = $"{input.DocumentId}_v{nextVer}{phys.Extension}";
        var newHistPath = Path.Combine(Database.HistoryDirectoryPath, newHistName);

        File.Copy(histPath, newHistPath, overwrite: true);
        File.Copy(histPath, vaultFilePath, overwrite: true);

        var restoredInfo = new FileInfo(vaultFilePath);
        var extracted = extractor.Extract(vaultFilePath).Text;
        Database.SaveEditedDocumentVersion(
            docId: input.DocumentId,
            expectedBaseVersionNo: phys.CurrentVersionNo,
            contentChanged: true,
            newHistoryFileName: newHistName,
            originalStagingFileName: phys.FileName,
            newSha256: verInfo.ContentSha256,
            newFileSize: restoredInfo.Length,
            fileModifiedAtIso: DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            extractedText: extracted,
            heading: card.Heading,
            headingByHuman: card.HeadingSource == "human",
            summary: card.Summary,
            summaryByHuman: card.SummarySource == "human",
            classifications: [],
            versionNote: $"Restored from v{input.VersionNo}");

        BumpState();
        return Database.GetDocumentCardById(input.DocumentId)!;
    }

    public async Task ManageAttachmentAsync(ManageAttachmentInput input, CancellationToken ct)
    {
        if (input.ChildDocumentOrStagingId.StartsWith("stg_", StringComparison.Ordinal))
        {
            Database.UpdateStagingDraft(new UpdateStagingDraftInput(
                StagingId: input.ChildDocumentOrStagingId,
                TargetParentId: input.DetachToStaging ? null : input.TargetDocumentId,
                ClearTargetParent: input.DetachToStaging));
            BumpState();
            return;
        }

        if (input.DetachToStaging)
        {
            var detached = Database.DetachAndSoftRemoveChildForStagingReturn(input.ChildDocumentOrStagingId);
            if (detached is { IsDocument: false } nonDoc)
            {
                var vaultPath = Path.Combine(Database.FilesDirectoryPath, nonDoc.FileName);
                if (File.Exists(vaultPath))
                {
                    Directory.CreateDirectory(settings.StagingPath);
                    var returnPath = AllocateUniqueStagingPath(nonDoc.FileName);
                    File.Move(vaultPath, returnPath, overwrite: false);
                    await ScanStagingNowAsync(ct);
                }
            }
            BumpState();
            return;
        }

        if (!string.IsNullOrWhiteSpace(input.TargetDocumentId))
        {
            Database.AttachExistingDocumentToParent(input.ChildDocumentOrStagingId, input.TargetDocumentId);
            BumpState();
        }
    }

    public async Task<SearchResultDto> SearchAsync(SearchQueryInput input, CancellationToken ct)
    {
        var explicitFilters = (input.SelectedFilters ?? []).ToList();
        var combinedFilters = explicitFilters.ToList();
        var keywords = new List<string>();
        var softTerms = new List<string>();
        var timeFrom = input.TimeFromIso;
        var timeTo = input.TimeToIso;
        List<AiSuggestedChipProposal> aiExtraChips = [];

        var nlText = input.NaturalLanguageText?.Trim();
        if (!string.IsNullOrWhiteSpace(nlText))
        {
            if (input.UseAiInterpretation)
            {
                var interpReq = new AiSearchInterpretationRequest(
                    NaturalLanguageQuery: nlText,
                    CurrentFilterLabels: explicitFilters.Select(f => f.Label).ToList(),
                    ExistingCategories: Database.GetActiveCategories(),
                    ExistingRelations: Database.GetActiveRelationTypes(),
                    CurrentLocalDateIso: DateTimeOffset.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

                var interpRes = await aiProvider.InterpretSearchAsync(interpReq, ct);
                foreach (var mf in interpRes.MatchedFilters)
                {
                    combinedFilters.Add(new SearchFilterItem(
                        Label: string.IsNullOrWhiteSpace(mf.Label) ? (mf.CategoryName ?? nlText) : mf.Label,
                        CategoryName: mf.CategoryName,
                        RelationName: mf.RelationName,
                        ValueText: mf.ValueText,
                        MinNumber: mf.MinNumber,
                        MaxNumber: mf.MaxNumber,
                        DateFromIso: mf.DateFromIso,
                        DateToIso: mf.DateToIso,
                        MonthDay: mf.MonthDay));
                    if (!string.IsNullOrWhiteSpace(mf.CategoryName)) softTerms.Add(mf.CategoryName);
                    if (!string.IsNullOrWhiteSpace(mf.ValueText)) softTerms.Add(mf.ValueText);
                }
                keywords.AddRange(interpRes.FullTextKeywords.Where(k => !string.IsNullOrWhiteSpace(k)));
                softTerms.AddRange(interpRes.FullTextKeywords.Where(k => !string.IsNullOrWhiteSpace(k)));
                if (string.IsNullOrWhiteSpace(timeFrom) && !string.IsNullOrWhiteSpace(interpRes.TimeFromIso))
                    timeFrom = interpRes.TimeFromIso;
                if (string.IsNullOrWhiteSpace(timeTo) && !string.IsNullOrWhiteSpace(interpRes.TimeToIso))
                    timeTo = interpRes.TimeToIso;
                aiExtraChips = interpRes.ExtraSuggestedOptions;
            }
            else
            {
                keywords.Add(nlText);
            }
        }

        var rev = Interlocked.Increment(ref searchRevision);
        var result = Database.ExecuteUnifiedSearch(
            filters: combinedFilters,
            fullTextKeywords: keywords,
            timeFromIso: timeFrom,
            timeToIso: timeTo,
            timePreset: input.TimePreset,
            refreshOptionsForNextStep: input.RefreshOptionsForNextStep,
            limit: input.Limit <= 0 ? 50 : input.Limit,
            searchRevision: rev,
            softNaturalTerms: softTerms);

        // Per F-10 #5 & F-41: If AI-inferred strict category/date filters caused 0 matches,
        // fall back to explicit user filters + scored natural-language terms so valid documents are never lost to AI over-constraining!
        if (result.TotalMatchingCount == 0 && input.UseAiInterpretation && !string.IsNullOrWhiteSpace(nlText) && softTerms.Count > 0)
        {
            result = Database.ExecuteUnifiedSearch(
                filters: explicitFilters,
                fullTextKeywords: [],
                timeFromIso: input.TimeFromIso,
                timeToIso: input.TimeToIso,
                timePreset: input.TimePreset,
                refreshOptionsForNextStep: input.RefreshOptionsForNextStep,
                limit: input.Limit <= 0 ? 50 : input.Limit,
                searchRevision: rev,
                softNaturalTerms: softTerms);
        }

        if (aiExtraChips.Count > 0)
        {
            var existingLabels = result.SuggestedOptions.Select(o => o.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var extra in aiExtraChips)
            {
                if (string.IsNullOrWhiteSpace(extra.Label) || !existingLabels.Add(extra.Label)) continue;
                result.SuggestedOptions.Add(new SearchOptionChipDto(
                    OptionId: "opt_ai_" + Guid.NewGuid().ToString("N")[..8],
                    Label: extra.Label,
                    Kind: !string.IsNullOrWhiteSpace(extra.TimePreset) ? "time_preset" :
                          !string.IsNullOrWhiteSpace(extra.RelationName) ? "category_relation" : "category",
                    CategoryName: extra.CategoryName,
                    RelationName: extra.RelationName,
                    ValueText: extra.ValueText,
                    TimePreset: extra.TimePreset,
                    DocumentCount: 0));
                if (result.SuggestedOptions.Count >= 16) break;
            }
        }

        if (input.PushToGui)
        {
            pushedSearchResult = result;
            BumpState();
        }

        return result;
    }

    public void ApplySettingsUpdate(UpdateSettingsInput input, Action<bool>? updateAutoStart = null)
    {
        var previousVault = settings.VaultPath;
        var previousStaging = settings.StagingPath;

        settings.Update(input);
        if (input.AutoStartEnabled.HasValue)
            updateAutoStart?.Invoke(input.AutoStartEnabled.Value);

        if (!string.Equals(previousVault, settings.VaultPath, StringComparison.OrdinalIgnoreCase))
        {
            lock (dbSwapLock)
            {
                db = new VaultDatabase(settings.VaultPath, platform);
            }
        }

        if (!string.Equals(previousStaging, settings.StagingPath, StringComparison.OrdinalIgnoreCase))
        {
            SetupWatcher();
            EnqueueFullStagingScan();
        }

        BumpState();
    }

    public HostSnapshotDto GetSnapshot(bool autoStartEnabled)
    {
        var (totalDocs, stagingCount, unanalyzedCount) = Database.GetCounts();
        return new HostSnapshotDto(
            StateRevision: StateRevision,
            Settings: settings.ToDto(autoStartEnabled),
            TotalDocumentCount: totalDocs,
            StagingCount: stagingCount,
            UnanalyzedStagingCount: unanalyzedCount,
            PushedSearchResult: pushedSearchResult);
    }

    public void OpenVaultFolder() => platform.OpenFolderInFileManager(settings.VaultPath);
    public void OpenStagingFolder() => platform.OpenFolderInFileManager(settings.StagingPath);

    private void EnsureCurrentVersionBackedUpInHistory(string docId, int currentVersionNo, string vaultFilePath, string ext, string sha256)
    {
        if (Database.GetVersionPhysicalInfo(docId, currentVersionNo) is var info && info is not null)
        {
            var existingHist = Path.Combine(Database.HistoryDirectoryPath, info.Value.HistoryFileName);
            if (File.Exists(existingHist)) return;
            File.Copy(vaultFilePath, existingHist, overwrite: true);
            return;
        }
        var fallbackHist = Path.Combine(Database.HistoryDirectoryPath, $"{docId}_v{currentVersionNo}{ext}");
        if (!File.Exists(fallbackHist) && File.Exists(vaultFilePath))
            File.Copy(vaultFilePath, fallbackHist, overwrite: true);
    }

    private string AllocateUniqueVaultFileName(string baseName, string extension)
    {
        var ext = string.IsNullOrWhiteSpace(extension) ? "" : (extension.StartsWith('.') ? extension : "." + extension);
        var candidate = baseName + ext;
        var counter = 2;
        while (File.Exists(Path.Combine(Database.FilesDirectoryPath, candidate)))
        {
            candidate = $"{baseName}_{counter}{ext}";
            counter++;
        }
        return candidate;
    }

    private string AllocateUniqueStagingPath(string fileName)
    {
        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var candidate = Path.Combine(settings.StagingPath, fileName);
        var counter = 2;
        while (File.Exists(candidate) || Directory.Exists(candidate))
        {
            candidate = Path.Combine(settings.StagingPath, $"{baseName}_{counter}{ext}");
            counter++;
        }
        return candidate;
    }

    private (string ExtractedText, List<AiGeneralLinkProposal> GeneralLinks) GetStagingExtraFields(string stagingId)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(Database.ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT extracted_text, general_links_json FROM StagingItems WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", stagingId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return ("", []);
        var txt = r.GetString(0);
        var links = JsonSerializer.Deserialize<List<AiGeneralLinkProposal>>(r.GetString(1), JsonOpts) ?? [];
        return (txt, links);
    }

    private (bool Attempted, bool Deleted) TryCleanupStagingEntry(StagingItemDto item)
    {
        if (item.IsFolder)
        {
            var deleted = TryDeleteFolderSafely(item.StagingPath);
            if (deleted) Database.CompleteOrMarkPendingStagingCleanup(item.Id, item.LinkedDocumentId ?? "", true);
            return (true, deleted);
        }
        var (sha, _) = Database.GetStagingVersionContext(item.Id);
        var fileDeleted = platform.TryDeleteFileSafely(item.StagingPath, sha);
        if (fileDeleted) Database.CompleteOrMarkPendingStagingCleanup(item.Id, item.LinkedDocumentId ?? "", true);
        return (true, fileDeleted);
    }

    private static bool TryDeleteFolderSafely(string folderPath)
    {
        try
        {
            if (!Directory.Exists(folderPath)) return true;
            foreach (var f in Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories))
            {
                using var check = new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            Directory.Delete(folderPath, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ComputeDirectoryFingerprint(string folderPath)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var f in Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var fi = new FileInfo(f);
            sb.Append(Path.GetRelativePath(folderPath, f)).Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static long ComputeDirectoryTotalBytes(string folderPath)
    {
        long sum = 0;
        foreach (var f in Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories))
        {
            try { sum += new FileInfo(f).Length; } catch { }
        }
        return sum;
    }

    public void Dispose()
    {
        try { loopCts?.Cancel(); } catch { }
        stagingWatcher?.Dispose();
        analysisQueue.Writer.TryComplete();
        loopCts?.Dispose();
        scanGate.Dispose();
        commitGate.Dispose();
    }
}
