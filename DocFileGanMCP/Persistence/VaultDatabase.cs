using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using DocFileKuu.Integration;
using DocFileKuuMCP.Ai;
using DocFileKuuMCP.Platform;

namespace DocFileKuuMCP.Persistence;

internal sealed partial class VaultDatabase
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IPlatformServices platform;
    private readonly object writeLock = new();

    public string VaultRootPath { get; }
    public string FilesDirectoryPath { get; }
    public string HistoryDirectoryPath { get; }
    public string DatabaseFilePath { get; }
    public string ConnectionString { get; }

    public VaultDatabase(string vaultRootPath, IPlatformServices platform)
    {
        this.platform = platform;
        VaultRootPath = Path.GetFullPath(vaultRootPath);
        FilesDirectoryPath = Path.Combine(VaultRootPath, "files");
        HistoryDirectoryPath = Path.Combine(VaultRootPath, "history");
        DatabaseFilePath = Path.Combine(VaultRootPath, "catalog.sqlite");

        Directory.CreateDirectory(VaultRootPath);
        Directory.CreateDirectory(FilesDirectoryPath);
        Directory.CreateDirectory(HistoryDirectoryPath);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabaseFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        ConnectionString = builder.ToString();
        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(ConnectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            """;
        pragma.ExecuteNonQuery();
        return conn;
    }

    public static string NormalizeName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var normalized = value.Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();
        return string.Join(" ", normalized.Split([' ', '\t', '　'], StringSplitOptions.RemoveEmptyEntries));
    }

    private void InitializeSchema()
    {
        lock (writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS SchemaMeta (
                        key TEXT PRIMARY KEY,
                        value TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS Documents (
                        id TEXT PRIMARY KEY,
                        file_name TEXT NOT NULL,
                        extension TEXT NOT NULL,
                        is_document INTEGER NOT NULL DEFAULT 1,
                        attached_to_document_id TEXT NULL,
                        heading TEXT NOT NULL,
                        heading_source TEXT NOT NULL DEFAULT 'ai',
                        summary TEXT NOT NULL DEFAULT '',
                        summary_source TEXT NOT NULL DEFAULT 'ai',
                        extracted_text TEXT NOT NULL DEFAULT '',
                        current_version_no INTEGER NOT NULL DEFAULT 1,
                        content_sha256 TEXT NOT NULL,
                        file_size INTEGER NOT NULL,
                        file_created_at TEXT NOT NULL,
                        file_modified_at TEXT NOT NULL,
                        registered_at TEXT NOT NULL,
                        updated_at TEXT NOT NULL,
                        is_deleted INTEGER NOT NULL DEFAULT 0,
                        analysis_state TEXT NOT NULL DEFAULT 'completed'
                    );

                    CREATE VIRTUAL TABLE IF NOT EXISTS DocumentFTS USING fts5(
                        document_id UNINDEXED,
                        heading,
                        summary,
                        extracted_text
                    );

                    CREATE TABLE IF NOT EXISTS DocumentVersions (
                        id TEXT PRIMARY KEY,
                        document_id TEXT NOT NULL,
                        version_no INTEGER NOT NULL,
                        history_file_name TEXT NOT NULL,
                        original_file_name TEXT NOT NULL,
                        content_sha256 TEXT NOT NULL,
                        file_size INTEGER NOT NULL,
                        saved_at TEXT NOT NULL,
                        note TEXT NOT NULL DEFAULT '',
                        UNIQUE(document_id, version_no)
                    );

                    CREATE TABLE IF NOT EXISTS Categories (
                        id TEXT PRIMARY KEY,
                        name TEXT NOT NULL,
                        normalized_name TEXT NOT NULL UNIQUE,
                        definition TEXT NOT NULL DEFAULT '',
                        status TEXT NOT NULL DEFAULT 'active',
                        created_by TEXT NOT NULL DEFAULT 'ai',
                        updated_by TEXT NOT NULL DEFAULT 'ai',
                        updated_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS RelationTypes (
                        id TEXT PRIMARY KEY,
                        name TEXT NOT NULL,
                        normalized_name TEXT NOT NULL UNIQUE,
                        definition TEXT NOT NULL DEFAULT '',
                        expected_value_type TEXT NOT NULL DEFAULT 'none',
                        status TEXT NOT NULL DEFAULT 'active'
                    );

                    CREATE TABLE IF NOT EXISTS DocumentCategoryRelations (
                        id TEXT PRIMARY KEY,
                        document_id TEXT NOT NULL,
                        category_id TEXT NOT NULL,
                        relation_type_id TEXT NOT NULL,
                        value_type TEXT NOT NULL DEFAULT 'none',
                        value_text TEXT NULL,
                        value_number REAL NULL,
                        value_date_iso TEXT NULL,
                        month_day TEXT NULL,
                        date_precision TEXT NULL,
                        currency TEXT NULL,
                        source TEXT NOT NULL DEFAULT 'ai',
                        state TEXT NOT NULL DEFAULT 'active',
                        document_version_no INTEGER NOT NULL DEFAULT 1,
                        updated_at TEXT NOT NULL
                    );

                    CREATE INDEX IF NOT EXISTS idx_dcr_doc_cat ON DocumentCategoryRelations(document_id, category_id, state);
                    CREATE INDEX IF NOT EXISTS idx_dcr_cat_rel ON DocumentCategoryRelations(category_id, relation_type_id, state);

                    CREATE VIEW IF NOT EXISTS DocumentCategories AS
                    SELECT DISTINCT document_id, category_id
                    FROM DocumentCategoryRelations
                    WHERE state = 'active';

                    CREATE TABLE IF NOT EXISTS ClassificationCorrections (
                        id TEXT PRIMARY KEY,
                        document_id TEXT NULL,
                        category_name_norm TEXT NOT NULL,
                        category_id TEXT NULL,
                        relation_type_id TEXT NULL,
                        action TEXT NOT NULL,
                        reason TEXT NOT NULL DEFAULT '',
                        created_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS DocumentGroups (
                        id TEXT PRIMARY KEY,
                        name TEXT NULL,
                        created_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS DocumentGroupMembers (
                        group_id TEXT NOT NULL,
                        document_id TEXT NOT NULL,
                        added_at TEXT NOT NULL,
                        PRIMARY KEY(group_id, document_id)
                    );

                    CREATE TABLE IF NOT EXISTS GeneralLinks (
                        id TEXT PRIMARY KEY,
                        from_document_id TEXT NOT NULL,
                        to_document_id TEXT NOT NULL,
                        link_type TEXT NOT NULL,
                        rationale TEXT NOT NULL DEFAULT '',
                        source TEXT NOT NULL DEFAULT 'ai',
                        state TEXT NOT NULL DEFAULT 'active',
                        created_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS StagingItems (
                        id TEXT PRIMARY KEY,
                        staging_path TEXT NOT NULL UNIQUE,
                        file_name TEXT NOT NULL,
                        extension TEXT NOT NULL,
                        is_folder INTEGER NOT NULL DEFAULT 0,
                        linked_document_id TEXT NULL,
                        base_version_no INTEGER NULL,
                        base_sha256 TEXT NULL,
                        latest_sha256 TEXT NOT NULL DEFAULT '',
                        file_size INTEGER NOT NULL DEFAULT 0,
                        is_document_candidate INTEGER NOT NULL DEFAULT 1,
                        analysis_state TEXT NOT NULL DEFAULT 'pending',
                        analysis_error_code TEXT NOT NULL DEFAULT '',
                        analysis_error_message TEXT NOT NULL DEFAULT '',
                        proposed_file_name TEXT NOT NULL DEFAULT '',
                        heading TEXT NOT NULL DEFAULT '',
                        heading_edited_by_human INTEGER NOT NULL DEFAULT 0,
                        summary TEXT NOT NULL DEFAULT '',
                        summary_edited_by_human INTEGER NOT NULL DEFAULT 0,
                        extracted_text TEXT NOT NULL DEFAULT '',
                        classifications_json TEXT NOT NULL DEFAULT '[]',
                        general_links_json TEXT NOT NULL DEFAULT '[]',
                        target_parent_id TEXT NULL,
                        pending_group_key TEXT NULL,
                        commit_state TEXT NOT NULL DEFAULT 'draft',
                        committed_document_id TEXT NULL,
                        detected_at TEXT NOT NULL,
                        updated_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS OperationLogs (
                        id TEXT PRIMARY KEY,
                        operation_type TEXT NOT NULL,
                        target_id TEXT NOT NULL,
                        state TEXT NOT NULL,
                        payload_json TEXT NOT NULL DEFAULT '{}',
                        created_at TEXT NOT NULL,
                        updated_at TEXT NOT NULL
                    );
                    """;
                cmd.ExecuteNonQuery();
            }

            EnsureMetaValue(conn, tx, "schema_version", "1");
            EnsureMetaValue(conn, tx, "vault_id", "vault_" + Guid.NewGuid().ToString("N")[..16]);

            SeedDefaultRelationTypes(conn, tx);
            tx.Commit();
        }
    }

    private static void EnsureMetaValue(SqliteConnection conn, SqliteTransaction tx, string key, string defaultValue)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO SchemaMeta(key, value) VALUES ($k, $v)";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", defaultValue);
        cmd.ExecuteNonQuery();
    }

    private static void SeedDefaultRelationTypes(SqliteConnection conn, SqliteTransaction tx)
    {
        var defaults = new (string Id, string Name, string Definition, string ValueType)[]
        {
            ("rel_is_a", "一種である", "文書の種類・性質を示す", "none"),
            ("rel_from", "から来た", "文書の送信元・発行元を示す", "text"),
            ("rel_to", "へ送った", "文書の宛先・提出先を示す", "text"),
            ("rel_received", "受け取った", "受領した対象であることを示す", "none"),
            ("rel_doc_date", "文書の日付である", "文書に記載された日付を示す", "date"),
            ("rel_amount", "金額である", "金額・費用を示す", "money"),
            ("rel_shows", "示す", "文書が表す内容・対象を示す", "text"),
            ("rel_requests", "催促する", "要求・催促・依頼を示す", "none"),
            ("rel_equals", "である", "属性・手段・形態などの値を示す", "text")
        };

        foreach (var item in defaults)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO RelationTypes(id, name, normalized_name, definition, expected_value_type, status)
                VALUES ($id, $name, $norm, $def, $vt, 'active')
                """;
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.Parameters.AddWithValue("$name", item.Name);
            cmd.Parameters.AddWithValue("$norm", NormalizeName(item.Name));
            cmd.Parameters.AddWithValue("$def", item.Definition);
            cmd.Parameters.AddWithValue("$vt", item.ValueType);
            cmd.ExecuteNonQuery();
        }
    }

    public (int TotalDocs, int StagingCount, int UnanalyzedStagingCount) GetCounts()
    {
        using var conn = OpenConnection();
        int docs, staging, unanalyzed;
        using (var c1 = conn.CreateCommand())
        {
            c1.CommandText = "SELECT COUNT(*) FROM Documents WHERE is_deleted = 0 AND is_document = 1 AND attached_to_document_id IS NULL";
            docs = Convert.ToInt32(c1.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        using (var c2 = conn.CreateCommand())
        {
            c2.CommandText = "SELECT COUNT(*) FROM StagingItems";
            staging = Convert.ToInt32(c2.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        using (var c3 = conn.CreateCommand())
        {
            c3.CommandText = "SELECT COUNT(*) FROM StagingItems WHERE analysis_state IN ('pending', 'failed', 'skipped_offline')";
            unanalyzed = Convert.ToInt32(c3.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        return (docs, staging, unanalyzed);
    }

    public List<ExistingCategorySummary> GetActiveCategories()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, definition FROM Categories WHERE status = 'active' ORDER BY name";
        using var reader = cmd.ExecuteReader();
        var list = new List<ExistingCategorySummary>();
        while (reader.Read())
            list.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return list;
    }

    public List<ExistingRelationSummary> GetActiveRelationTypes()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, expected_value_type FROM RelationTypes WHERE status = 'active' ORDER BY name";
        using var reader = cmd.ExecuteReader();
        var list = new List<ExistingRelationSummary>();
        while (reader.Read())
            list.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return list;
    }

    public List<string> GetGloballyBannedCategoryNames()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT category_name_norm FROM ClassificationCorrections WHERE action = 'ban_category_global'";
        using var reader = cmd.ExecuteReader();
        var list = new List<string>();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    }

    public List<ExistingDocBrief> GetRecentDocumentBriefs(int limit = 25)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, heading, summary
            FROM Documents
            WHERE is_deleted = 0 AND is_document = 1 AND attached_to_document_id IS NULL
            ORDER BY updated_at DESC
            LIMIT $lim
            """;
        cmd.Parameters.AddWithValue("$lim", limit);
        using var reader = cmd.ExecuteReader();
        var list = new List<ExistingDocBrief>();
        while (reader.Read())
            list.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return list;
    }

    public StagingItemDto UpsertStagingDetection(
        string fullPath,
        bool isFolder,
        long fileSize,
        string sha256)
    {
        lock (writeLock)
        {
            var normalizedPath = Path.GetFullPath(fullPath);
            var fileName = Path.GetFileName(normalizedPath);
            var ext = isFolder ? "" : Path.GetExtension(normalizedPath);
            var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);

            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            string? existingId = null;
            string? existingSha = null;
            string? linkedDocId = null;
            string commitState = "draft";

            using (var check = conn.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "SELECT id, latest_sha256, linked_document_id, commit_state FROM StagingItems WHERE staging_path = $p COLLATE NOCASE";
                check.Parameters.AddWithValue("$p", normalizedPath);
                using var r = check.ExecuteReader();
                if (r.Read())
                {
                    existingId = r.GetString(0);
                    existingSha = r.GetString(1);
                    linkedDocId = r.IsDBNull(2) ? null : r.GetString(2);
                    commitState = r.GetString(3);
                }
            }

            if (existingId is null)
            {
                var newId = "stg_" + Guid.NewGuid().ToString("N")[..16];
                var initialHeading = Path.GetFileNameWithoutExtension(fileName);
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO StagingItems(
                        id, staging_path, file_name, extension, is_folder,
                        latest_sha256, file_size, is_document_candidate, analysis_state,
                        proposed_file_name, heading, detected_at, updated_at
                    ) VALUES (
                        $id, $p, $fn, $ext, $folder,
                        $sha, $sz, $isDoc, $state,
                        $prop, $head, $now, $now
                    )
                    """;
                ins.Parameters.AddWithValue("$id", newId);
                ins.Parameters.AddWithValue("$p", normalizedPath);
                ins.Parameters.AddWithValue("$fn", fileName);
                ins.Parameters.AddWithValue("$ext", ext);
                ins.Parameters.AddWithValue("$folder", isFolder ? 1 : 0);
                ins.Parameters.AddWithValue("$sha", sha256);
                ins.Parameters.AddWithValue("$sz", fileSize);
                ins.Parameters.AddWithValue("$isDoc", isFolder ? 0 : 1);
                ins.Parameters.AddWithValue("$state", isFolder ? "completed" : "pending");
                ins.Parameters.AddWithValue("$prop", initialHeading);
                ins.Parameters.AddWithValue("$head", initialHeading);
                ins.Parameters.AddWithValue("$now", now);
                ins.ExecuteNonQuery();
                existingId = newId;
            }
            else if (!string.Equals(existingSha, sha256, StringComparison.OrdinalIgnoreCase))
            {
                // Content changed on disk. If it was awaiting cleanup after commit, treat re-saved content as a fresh draft!
                var nextCommitState = commitState == "saved_pending_cleanup" ? "draft" : commitState;
                var nextLinkedDoc = commitState == "saved_pending_cleanup" ? null : linkedDocId;
                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE StagingItems
                    SET latest_sha256 = $sha,
                        file_size = $sz,
                        analysis_state = CASE WHEN is_folder = 1 THEN 'completed' ELSE 'pending' END,
                        commit_state = $cs,
                        linked_document_id = $ld,
                        updated_at = $now
                    WHERE id = $id
                    """;
                upd.Parameters.AddWithValue("$sha", sha256);
                upd.Parameters.AddWithValue("$sz", fileSize);
                upd.Parameters.AddWithValue("$cs", nextCommitState);
                upd.Parameters.AddWithValue("$ld", (object?)nextLinkedDoc ?? DBNull.Value);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$id", existingId);
                upd.ExecuteNonQuery();
            }

            tx.Commit();
            return GetStagingItemById(existingId)!;
        }
    }

    public StagingItemDto RegisterEditSessionBeforeCopy(
        string documentId,
        string targetStagingPath,
        int baseVersionNo,
        string baseSha256,
        long fileSize,
        string currentHeading,
        string currentSummary,
        List<ClassificationFactDto> currentClassifications)
    {
        lock (writeLock)
        {
            var normalizedPath = Path.GetFullPath(targetStagingPath);
            var fileName = Path.GetFileName(normalizedPath);
            var ext = Path.GetExtension(normalizedPath);
            var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            var classJson = JsonSerializer.Serialize(currentClassifications);

            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            string id = "stg_" + Guid.NewGuid().ToString("N")[..16];
            using (var existingCmd = conn.CreateCommand())
            {
                existingCmd.Transaction = tx;
                existingCmd.CommandText = "SELECT id FROM StagingItems WHERE linked_document_id = $doc AND commit_state = 'draft'";
                existingCmd.Parameters.AddWithValue("$doc", documentId);
                if (existingCmd.ExecuteScalar() is string foundId)
                {
                    tx.Commit();
                    return GetStagingItemById(foundId)!;
                }
            }

            using (var delOld = conn.CreateCommand())
            {
                delOld.Transaction = tx;
                delOld.CommandText = "DELETE FROM StagingItems WHERE staging_path = $p COLLATE NOCASE AND commit_state = 'saved_pending_cleanup'";
                delOld.Parameters.AddWithValue("$p", normalizedPath);
                delOld.ExecuteNonQuery();
            }

            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO StagingItems(
                        id, staging_path, file_name, extension, is_folder,
                        linked_document_id, base_version_no, base_sha256, latest_sha256, file_size,
                        is_document_candidate, analysis_state, proposed_file_name,
                        heading, heading_edited_by_human, summary, summary_edited_by_human,
                        classifications_json, commit_state, detected_at, updated_at
                    ) VALUES (
                        $id, $p, $fn, $ext, 0,
                        $doc, $ver, $sha, $sha, $sz,
                        1, 'completed', $prop,
                        $head, 1, $sum, 1,
                        $cls, 'draft', $now, $now
                    )
                    """;
                ins.Parameters.AddWithValue("$id", id);
                ins.Parameters.AddWithValue("$p", normalizedPath);
                ins.Parameters.AddWithValue("$fn", fileName);
                ins.Parameters.AddWithValue("$ext", ext);
                ins.Parameters.AddWithValue("$doc", documentId);
                ins.Parameters.AddWithValue("$ver", baseVersionNo);
                ins.Parameters.AddWithValue("$sha", baseSha256);
                ins.Parameters.AddWithValue("$sz", fileSize);
                ins.Parameters.AddWithValue("$prop", Path.GetFileNameWithoutExtension(fileName));
                ins.Parameters.AddWithValue("$head", currentHeading);
                ins.Parameters.AddWithValue("$sum", currentSummary);
                ins.Parameters.AddWithValue("$cls", classJson);
                ins.Parameters.AddWithValue("$now", now);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
            return GetStagingItemById(id)!;
        }
    }

    public void RemoveMissingDraftStagingItems(IReadOnlySet<string> existingNormalizedPaths)
    {
        lock (writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            var toRemove = new List<string>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT id, staging_path, linked_document_id, commit_state FROM StagingItems";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var id = r.GetString(0);
                    var path = r.GetString(1);
                    var linkedDoc = r.IsDBNull(2) ? null : r.GetString(2);
                    var commitState = r.GetString(3);
                    if (!existingNormalizedPaths.Contains(Path.GetFullPath(path)))
                    {
                        // If a cleanup-pending item finally disappeared, or an unlinked draft was removed externally, clean up record.
                        if (commitState == "saved_pending_cleanup" || linkedDoc is null)
                            toRemove.Add(id);
                    }
                }
            }

            foreach (var id in toRemove)
            {
                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM StagingItems WHERE id = $id";
                del.Parameters.AddWithValue("$id", id);
                del.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<StagingItemDto> ListStagingItems()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM StagingItems ORDER BY detected_at DESC";
        using var reader = cmd.ExecuteReader();
        var list = new List<StagingItemDto>();
        while (reader.Read())
            list.Add(ReadStagingItem(reader));
        return list;
    }

    public StagingItemDto? GetStagingItemById(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM StagingItems WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadStagingItem(reader) : null;
    }

    private static StagingItemDto ReadStagingItem(SqliteDataReader r)
    {
        var clsJson = r.GetString(r.GetOrdinal("classifications_json"));
        var classifications = JsonSerializer.Deserialize<List<ClassificationFactDto>>(clsJson, JsonOpts) ?? [];
        return new StagingItemDto(
            Id: r.GetString(r.GetOrdinal("id")),
            StagingPath: r.GetString(r.GetOrdinal("staging_path")),
            FileName: r.GetString(r.GetOrdinal("file_name")),
            Extension: r.GetString(r.GetOrdinal("extension")),
            IsFolder: r.GetInt32(r.GetOrdinal("is_folder")) != 0,
            LinkedDocumentId: r.IsDBNull(r.GetOrdinal("linked_document_id")) ? null : r.GetString(r.GetOrdinal("linked_document_id")),
            BaseVersionNo: r.IsDBNull(r.GetOrdinal("base_version_no")) ? null : r.GetInt32(r.GetOrdinal("base_version_no")),
            IsDocumentCandidate: r.GetInt32(r.GetOrdinal("is_document_candidate")) != 0,
            AnalysisState: r.GetString(r.GetOrdinal("analysis_state")),
            AnalysisErrorCode: r.GetString(r.GetOrdinal("analysis_error_code")),
            AnalysisErrorMessage: r.GetString(r.GetOrdinal("analysis_error_message")),
            ProposedFileName: r.GetString(r.GetOrdinal("proposed_file_name")),
            Heading: r.GetString(r.GetOrdinal("heading")),
            HeadingEditedByHuman: r.GetInt32(r.GetOrdinal("heading_edited_by_human")) != 0,
            Summary: r.GetString(r.GetOrdinal("summary")),
            SummaryEditedByHuman: r.GetInt32(r.GetOrdinal("summary_edited_by_human")) != 0,
            Classifications: classifications,
            TargetParentId: r.IsDBNull(r.GetOrdinal("target_parent_id")) ? null : r.GetString(r.GetOrdinal("target_parent_id")),
            PendingGroupKey: r.IsDBNull(r.GetOrdinal("pending_group_key")) ? null : r.GetString(r.GetOrdinal("pending_group_key")),
            CommitState: r.GetString(r.GetOrdinal("commit_state")),
            FileSize: r.GetInt64(r.GetOrdinal("file_size")),
            DetectedAt: r.GetString(r.GetOrdinal("detected_at")),
            UpdatedAt: r.GetString(r.GetOrdinal("updated_at")));
    }

    public (string Sha256, string? LinkedDocumentId) GetStagingVersionContext(string stagingId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT latest_sha256, linked_document_id FROM StagingItems WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", stagingId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return ("", null);
        return (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1));
    }

    public void MarkStagingAnalyzing(string stagingId, string extractedText)
    {
        lock (writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE StagingItems
                SET analysis_state = 'analyzing',
                    analysis_error_code = '',
                    analysis_error_message = '',
                    extracted_text = $txt,
                    updated_at = $now
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$txt", extractedText);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$id", stagingId);
            cmd.ExecuteNonQuery();
        }
    }

    public void MarkStagingAnalysisFailure(string stagingId, string state, string errorCode, string errorMessage, bool fallbackIsDoc, string extractedText)
    {
        lock (writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE StagingItems
                SET analysis_state = $st,
                    analysis_error_code = $code,
                    analysis_error_message = $msg,
                    is_document_candidate = CASE WHEN is_folder = 1 THEN 0 ELSE $isDoc END,
                    extracted_text = $txt,
                    updated_at = $now
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$st", state);
            cmd.Parameters.AddWithValue("$code", errorCode);
            cmd.Parameters.AddWithValue("$msg", errorMessage);
            cmd.Parameters.AddWithValue("$isDoc", fallbackIsDoc ? 1 : 0);
            cmd.Parameters.AddWithValue("$txt", extractedText);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$id", stagingId);
            cmd.ExecuteNonQuery();
        }
    }

    public void ApplyAiAnalysisToStaging(
        string stagingId,
        string expectedSha256,
        string extractedText,
        AiDocumentAnalysisResponse aiResult)
    {
        lock (writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            // Verify content hash has not changed while AI was running, and respect human edits!
            string currentSha;
            bool humanHeading, humanSummary;
            string? linkedDocId;
            List<ClassificationFactDto> existingFacts;

            using (var check = conn.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = """
                    SELECT latest_sha256, heading_edited_by_human, summary_edited_by_human, linked_document_id, classifications_json
                    FROM StagingItems WHERE id = $id
                    """;
                check.Parameters.AddWithValue("$id", stagingId);
                using var r = check.ExecuteReader();
                if (!r.Read()) return;
                currentSha = r.GetString(0);
                humanHeading = r.GetInt32(1) != 0;
                humanSummary = r.GetInt32(2) != 0;
                linkedDocId = r.IsDBNull(3) ? null : r.GetString(3);
                existingFacts = JsonSerializer.Deserialize<List<ClassificationFactDto>>(r.GetString(4), JsonOpts) ?? [];
            }

            if (!string.Equals(currentSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                return;

            var bannedGlobal = GetBannedSetInTx(conn, tx);
            var suppressedForDoc = linkedDocId is null ? new HashSet<string>() : GetSuppressedCategoryNormsForDocInTx(conn, tx, linkedDocId);

            // Preserve any human-authored facts on the draft, then merge valid AI proposals.
            var mergedFacts = existingFacts.Where(f => f.Source == "human").ToList();
            foreach (var prop in aiResult.Classifications)
            {
                var catNorm = NormalizeName(prop.CategoryName);
                var relNorm = NormalizeName(prop.RelationName);
                if (string.IsNullOrWhiteSpace(catNorm) || string.IsNullOrWhiteSpace(relNorm)) continue;
                if (bannedGlobal.Contains(catNorm) || suppressedForDoc.Contains(catNorm)) continue;

                var catId = EnsureCategoryInTx(conn, tx, prop.CategoryName.Trim(), prop.CategoryDefinition ?? "", "ai");
                var relId = EnsureRelationTypeInTx(conn, tx, prop.RelationName.Trim(), prop.ValueType ?? "none");
                if (catId is null) continue;

                if (mergedFacts.Any(x =>
                    x.CategoryId == catId &&
                    x.RelationTypeId == relId &&
                    string.Equals(x.DisplayValue ?? "", prop.DisplayValue ?? "", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                mergedFacts.Add(new ClassificationFactDto(
                    Id: "fact_" + Guid.NewGuid().ToString("N")[..14],
                    CategoryId: catId,
                    CategoryName: prop.CategoryName.Trim(),
                    RelationTypeId: relId,
                    RelationName: prop.RelationName.Trim(),
                    ValueType: NormalizeValueType(prop.ValueType),
                    DisplayValue: prop.DisplayValue,
                    NumericValue: prop.NumericValue,
                    DateIso: prop.DateIso,
                    MonthDay: prop.MonthDay,
                    DatePrecision: prop.DatePrecision,
                    Currency: prop.Currency,
                    Source: "ai"));
            }

            var safeProposed = platform.SanitizeFileNameBase(aiResult.ProposedBaseFileName, "document");
            var linksJson = JsonSerializer.Serialize(aiResult.GeneralLinks ?? []);
            var clsJson = JsonSerializer.Serialize(mergedFacts);
            var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);

            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE StagingItems
                    SET is_document_candidate = $isDoc,
                        analysis_state = 'completed',
                        analysis_error_code = '',
                        analysis_error_message = '',
                        proposed_file_name = $prop,
                        heading = CASE WHEN heading_edited_by_human = 1 THEN heading ELSE $head END,
                        summary = CASE WHEN summary_edited_by_human = 1 THEN summary ELSE $sum END,
                        extracted_text = $txt,
                        classifications_json = $cls,
                        general_links_json = $links,
                        updated_at = $now
                    WHERE id = $id
                    """;
                upd.Parameters.AddWithValue("$isDoc", aiResult.IsDocument ? 1 : 0);
                upd.Parameters.AddWithValue("$prop", safeProposed);
                upd.Parameters.AddWithValue("$head", string.IsNullOrWhiteSpace(aiResult.Heading) ? safeProposed : aiResult.Heading.Trim());
                upd.Parameters.AddWithValue("$sum", aiResult.Summary?.Trim() ?? "");
                upd.Parameters.AddWithValue("$txt", extractedText);
                upd.Parameters.AddWithValue("$cls", clsJson);
                upd.Parameters.AddWithValue("$links", linksJson);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$id", stagingId);
                upd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public StagingItemDto? UpdateStagingDraft(UpdateStagingDraftInput input)
    {
        lock (writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            var item = GetStagingItemInTx(conn, tx, input.StagingId);
            if (item is null) return null;

            var isDoc = input.IsDocumentCandidate ?? item.IsDocumentCandidate;
            var heading = input.Heading is not null ? input.Heading.Trim() : item.Heading;
            var headingHuman = input.Heading is not null || item.HeadingEditedByHuman;
            var summary = input.Summary is not null ? input.Summary.Trim() : item.Summary;
            var summaryHuman = input.Summary is not null || item.SummaryEditedByHuman;

            List<ClassificationFactDto> facts = item.Classifications;
            if (input.Classifications is not null)
            {
                facts = [];
                foreach (var c in input.Classifications)
                {
                    if (string.IsNullOrWhiteSpace(c.CategoryName)) continue;
                    var relName = string.IsNullOrWhiteSpace(c.RelationName) ? "一種である" : c.RelationName.Trim();
                    var catId = EnsureCategoryInTx(conn, tx, c.CategoryName.Trim(), "", "human")!;
                    var relId = EnsureRelationTypeInTx(conn, tx, relName, c.ValueType);
                    facts.Add(c with
                    {
                        Id = string.IsNullOrWhiteSpace(c.Id) ? "fact_" + Guid.NewGuid().ToString("N")[..14] : c.Id,
                        CategoryId = catId,
                        CategoryName = c.CategoryName.Trim(),
                        RelationTypeId = relId,
                        RelationName = relName,
                        Source = "human"
                    });
                }
            }

            var targetParent = input.ClearTargetParent ? null : (input.TargetParentId ?? item.TargetParentId);
            if (targetParent == item.Id) targetParent = null; // Prevent self-attachment

            var groupKey = input.ClearPendingGroup ? null : item.PendingGroupKey;
            if (!string.IsNullOrWhiteSpace(input.PartnerStagingOrDocIdForGroup) && input.PartnerStagingOrDocIdForGroup != item.Id)
            {
                if (input.PartnerStagingOrDocIdForGroup.StartsWith("stg_", StringComparison.Ordinal))
                {
                    var partner = GetStagingItemInTx(conn, tx, input.PartnerStagingOrDocIdForGroup);
                    if (partner is not null)
                    {
                        groupKey = partner.PendingGroupKey ?? item.PendingGroupKey ?? ("pgrp_" + Guid.NewGuid().ToString("N")[..12]);
                        using var pUpd = conn.CreateCommand();
                        pUpd.Transaction = tx;
                        pUpd.CommandText = "UPDATE StagingItems SET pending_group_key = $gk WHERE id = $pid";
                        pUpd.Parameters.AddWithValue("$gk", groupKey);
                        pUpd.Parameters.AddWithValue("$pid", partner.Id);
                        pUpd.ExecuteNonQuery();
                    }
                }
                else
                {
                    groupKey = "docgrp:" + input.PartnerStagingOrDocIdForGroup;
                }
            }

            var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE StagingItems
                    SET is_document_candidate = $isDoc,
                        heading = $head,
                        heading_edited_by_human = $hh,
                        summary = $sum,
                        summary_edited_by_human = $sh,
                        classifications_json = $cls,
                        target_parent_id = $tp,
                        pending_group_key = $gk,
                        updated_at = $now
                    WHERE id = $id
                    """;
                upd.Parameters.AddWithValue("$isDoc", isDoc ? 1 : 0);
                upd.Parameters.AddWithValue("$head", heading);
                upd.Parameters.AddWithValue("$hh", headingHuman ? 1 : 0);
                upd.Parameters.AddWithValue("$sum", summary);
                upd.Parameters.AddWithValue("$sh", summaryHuman ? 1 : 0);
                upd.Parameters.AddWithValue("$cls", JsonSerializer.Serialize(facts));
                upd.Parameters.AddWithValue("$tp", (object?)targetParent ?? DBNull.Value);
                upd.Parameters.AddWithValue("$gk", (object?)groupKey ?? DBNull.Value);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$id", item.Id);
                upd.ExecuteNonQuery();
            }

            tx.Commit();
            return GetStagingItemById(item.Id);
        }
    }

    private static StagingItemDto? GetStagingItemInTx(SqliteConnection conn, SqliteTransaction tx, string id)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT * FROM StagingItems WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadStagingItem(r) : null;
    }

    private static HashSet<string> GetBannedSetInTx(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT category_name_norm FROM ClassificationCorrections WHERE action = 'ban_category_global'";
        using var r = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    private static HashSet<string> GetSuppressedCategoryNormsForDocInTx(SqliteConnection conn, SqliteTransaction tx, string docId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT category_name_norm FROM ClassificationCorrections WHERE document_id = $doc AND action = 'suppress_doc_category'";
        cmd.Parameters.AddWithValue("$doc", docId);
        using var r = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    private static string? EnsureCategoryInTx(SqliteConnection conn, SqliteTransaction tx, string name, string definition, string actor)
    {
        var norm = NormalizeName(name);
        if (string.IsNullOrWhiteSpace(norm)) return null;

        if (actor == "ai")
        {
            using var banCmd = conn.CreateCommand();
            banCmd.Transaction = tx;
            banCmd.CommandText = "SELECT 1 FROM ClassificationCorrections WHERE category_name_norm = $n AND action = 'ban_category_global' LIMIT 1";
            banCmd.Parameters.AddWithValue("$n", norm);
            if (banCmd.ExecuteScalar() is not null)
                return null;
        }
        else if (actor == "human")
        {
            // Human re-creation lifts global ban!
            using var unban = conn.CreateCommand();
            unban.Transaction = tx;
            unban.CommandText = "DELETE FROM ClassificationCorrections WHERE category_name_norm = $n AND action = 'ban_category_global'";
            unban.Parameters.AddWithValue("$n", norm);
            unban.ExecuteNonQuery();
        }

        using (var find = conn.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = "SELECT id, status FROM Categories WHERE normalized_name = $n";
            find.Parameters.AddWithValue("$n", norm);
            using var r = find.ExecuteReader();
            if (r.Read())
            {
                var existingId = r.GetString(0);
                var status = r.GetString(1);
                r.Close();
                if (status != "active")
                {
                    if (actor == "ai") return null;
                    using var reactivate = conn.CreateCommand();
                    reactivate.Transaction = tx;
                    reactivate.CommandText = "UPDATE Categories SET status = 'active', updated_by = 'human', updated_at = $now WHERE id = $id";
                    reactivate.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                    reactivate.Parameters.AddWithValue("$id", existingId);
                    reactivate.ExecuteNonQuery();
                }
                return existingId;
            }
        }

        var id = "cat_" + Guid.NewGuid().ToString("N")[..14];
        var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO Categories(id, name, normalized_name, definition, status, created_by, updated_by, updated_at)
                VALUES ($id, $name, $norm, $def, 'active', $actor, $actor, $now)
                """;
            ins.Parameters.AddWithValue("$id", id);
            ins.Parameters.AddWithValue("$name", name.Trim());
            ins.Parameters.AddWithValue("$norm", norm);
            ins.Parameters.AddWithValue("$def", definition);
            ins.Parameters.AddWithValue("$actor", actor);
            ins.Parameters.AddWithValue("$now", now);
            ins.ExecuteNonQuery();
        }
        return id;
    }

    private static string EnsureRelationTypeInTx(SqliteConnection conn, SqliteTransaction tx, string name, string expectedValueType)
    {
        var clean = string.IsNullOrWhiteSpace(name) ? "一種である" : name.Trim();
        var norm = NormalizeName(clean);
        using (var find = conn.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = "SELECT id FROM RelationTypes WHERE normalized_name = $n";
            find.Parameters.AddWithValue("$n", norm);
            if (find.ExecuteScalar() is string existingId)
                return existingId;
        }

        var id = "rel_" + Guid.NewGuid().ToString("N")[..14];
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO RelationTypes(id, name, normalized_name, definition, expected_value_type, status)
                VALUES ($id, $name, $norm, '', $vt, 'active')
                """;
            ins.Parameters.AddWithValue("$id", id);
            ins.Parameters.AddWithValue("$name", clean);
            ins.Parameters.AddWithValue("$norm", norm);
            ins.Parameters.AddWithValue("$vt", NormalizeValueType(expectedValueType));
            ins.ExecuteNonQuery();
        }
        return id;
    }

    private static string NormalizeValueType(string? valueType) =>
        (valueType?.Trim().ToLowerInvariant()) switch
        {
            "text" => "text",
            "number" or "integer" or "decimal" => "number",
            "money" => "money",
            "date" => "date",
            "month_day" => "month_day",
            "datetime" => "datetime",
            _ => "none"
        };
}
