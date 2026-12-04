using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using DocFileKuu.Integration;

namespace DocFileKuuMCP.Persistence;

internal sealed partial class VaultDatabase
{
    public DocumentCardDto? GetDocumentCardById(string docId)
    {
        using var conn = OpenConnection();
        var cards = LoadDocumentCardsByIds(conn, [docId]);
        return cards.FirstOrDefault();
    }

    public DocumentDetailDto? GetDocumentDetailById(string docId)
    {
        using var conn = OpenConnection();
        var card = LoadDocumentCardsByIds(conn, [docId]).FirstOrDefault();
        if (card is null) return null;

        string extracted = "";
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT extracted_text FROM Documents WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", docId);
            extracted = cmd.ExecuteScalar() as string ?? "";
        }

        var versions = GetDocumentVersions(docId);
        return new DocumentDetailDto(card, extracted, versions);
    }

    public List<DocumentVersionDto> GetDocumentVersions(string docId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, version_no, original_file_name, file_size, content_sha256, saved_at, note
            FROM DocumentVersions
            WHERE document_id = $doc
            ORDER BY version_no DESC
            """;
        cmd.Parameters.AddWithValue("$doc", docId);
        using var r = cmd.ExecuteReader();
        var list = new List<DocumentVersionDto>();
        while (r.Read())
        {
            list.Add(new DocumentVersionDto(
                Id: r.GetString(0),
                VersionNo: r.GetInt32(1),
                OriginalFileName: r.GetString(2),
                FileSize: r.GetInt64(3),
                ContentSha256: r.GetString(4),
                SavedAt: r.GetString(5),
                Note: r.GetString(6)));
        }
        return list;
    }

    public (string HistoryFileName, string OriginalFileName, string ContentSha256)? GetVersionPhysicalInfo(string docId, int versionNo)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT history_file_name, original_file_name, content_sha256
            FROM DocumentVersions
            WHERE document_id = $doc AND version_no = $ver
            """;
        cmd.Parameters.AddWithValue("$doc", docId);
        cmd.Parameters.AddWithValue("$ver", versionNo);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return (r.GetString(0), r.GetString(1), r.GetString(2));
    }

    public (string FileName, string Extension, int CurrentVersionNo, string ContentSha256)? GetDocumentPhysicalInfo(string docId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT file_name, extension, current_version_no, content_sha256
            FROM Documents
            WHERE id = $id AND is_deleted = 0
            """;
        cmd.Parameters.AddWithValue("$id", docId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return (r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3));
    }

    public SearchResultDto ExecuteUnifiedSearch(
        IReadOnlyList<SearchFilterItem> filters,
        IReadOnlyList<string> fullTextKeywords,
        string? timeFromIso,
        string? timeToIso,
        string? timePreset,
        bool refreshOptionsForNextStep,
        int limit,
        long searchRevision,
        IReadOnlyList<string>? softNaturalTerms = null,
        string? aiNoticeCode = null,
        string? aiNoticeMessage = null)
    {
        using var conn = OpenConnection();

        var (minDateIso, maxDateIso) = GetVaultDateBounds(conn);

        // Start from all active independent documents (never restrict to recent window when a category filter is chosen: F-13).
        var candidateIds = GetAllActiveIndependentDocIdsOrderedByRecent(conn);
        var candidateSet = new HashSet<string>(candidateIds, StringComparer.Ordinal);

        // Explicit time preset or time slider filter (F-13, F-43)
        var effectiveFrom = ParseFlexibleDateStart(timeFromIso);
        var effectiveTo = ParseFlexibleDateEnd(timeToIso);
        if (!string.IsNullOrWhiteSpace(timePreset))
        {
            var nowUtc = DateTimeOffset.UtcNow;
            if (timePreset.Equals("recent", StringComparison.OrdinalIgnoreCase))
            {
                var recentStart = nowUtc.AddDays(-14);
                if (effectiveFrom is null || recentStart > effectiveFrom) effectiveFrom = recentStart;
            }
            else if (timePreset.Equals("slightly_ago", StringComparison.OrdinalIgnoreCase))
            {
                var agoStart = nowUtc.AddDays(-120);
                var agoEnd = nowUtc.AddDays(-7);
                if (effectiveFrom is null || agoStart > effectiveFrom) effectiveFrom = agoStart;
                if (effectiveTo is null || agoEnd < effectiveTo) effectiveTo = agoEnd;
            }
        }

        if (effectiveFrom.HasValue || effectiveTo.HasValue)
        {
            var timeMatched = FilterByTimeRange(conn, effectiveFrom, effectiveTo);
            candidateSet.IntersectWith(timeMatched);
        }

        // Order-independent intersection of each explicit filter condition (F-12, F-27, F-36).
        // Within a single composite filter (e.g. Category + Relation + Value), all predicates match on the SAME DocumentCategoryRelations row!
        foreach (var filter in filters)
        {
            var matchedForFilter = MatchSingleCompositeFilter(conn, filter);
            candidateSet.IntersectWith(matchedForFilter);
        }

        // Keep snapshot of explicit-condition matches for F-10/F-41 natural-language recovery
        var baseExplicitSet = new HashSet<string>(candidateSet, StringComparer.Ordinal);

        // Full-text keywords (includes attached readable documents per Section 11.1!)
        foreach (var kw in fullTextKeywords.Where(k => !string.IsNullOrWhiteSpace(k)))
        {
            var matchedKw = MatchFullTextKeyword(conn, kw.Trim());
            candidateSet.IntersectWith(matchedKw);
        }

        Dictionary<string, int>? relevanceScores = null;
        if (softNaturalTerms is { Count: > 0 })
        {
            relevanceScores = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var term in softNaturalTerms.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var hits = MatchFullTextKeyword(conn, term.Trim());
                foreach (var docId in hits)
                {
                    if (baseExplicitSet.Contains(docId))
                        relevanceScores[docId] = relevanceScores.GetValueOrDefault(docId) + 1;
                }
            }

            // If strict keyword intersection yielded 0 due to AI over-splitting or missing category (F-10 #5 / F-41),
            // recover documents within baseExplicitSet that matched at least one natural term, ranked by hit score!
            if (candidateSet.Count == 0 && relevanceScores.Count > 0)
            {
                candidateSet = relevanceScores.Keys.ToHashSet(StringComparer.Ordinal);
            }
            else if (fullTextKeywords.Count == 0 && relevanceScores.Count > 0)
            {
                candidateSet.IntersectWith(relevanceScores.Keys);
            }
        }

        var orderedMatchedIds = relevanceScores is { Count: > 0 }
            ? candidateIds
                .Where(candidateSet.Contains)
                .OrderByDescending(id => relevanceScores.GetValueOrDefault(id))
                .ToList()
            : candidateIds.Where(candidateSet.Contains).ToList();
        var totalCount = orderedMatchedIds.Count;
        var pageIds = orderedMatchedIds.Take(Math.Clamp(limit, 1, 200)).ToList();

        var isUnconditionalInitial = filters.Count == 0 && fullTextKeywords.Count == 0 &&
            !effectiveFrom.HasValue && !effectiveTo.HasValue && string.IsNullOrWhiteSpace(timePreset);

        // For initial screen (F-09), derive options from recent documents; otherwise from the matched document set (F-14, F-43, F-44).
        var optionSourceDocIds = isUnconditionalInitial
            ? orderedMatchedIds.Take(30).ToList()
            : orderedMatchedIds;

        var suggestedOptions = BuildDynamicOptions(
            conn,
            optionSourceDocIds,
            filters,
            timePreset,
            isUnconditionalInitial,
            refreshOptionsForNextStep);

        var cards = LoadDocumentCardsByIds(conn, pageIds);

        var attachableNonDocs = ListStagingItems()
            .Where(s => !s.IsDocumentCandidate && s.CommitState == "draft" && string.IsNullOrWhiteSpace(s.TargetParentId))
            .ToList();

        return new SearchResultDto(
            Documents: cards,
            TotalMatchingCount: totalCount,
            SuggestedOptions: suggestedOptions,
            ActiveFilters: filters.ToList(),
            AttachableStagingNonDocuments: attachableNonDocs,
            MinDocumentDateIso: minDateIso,
            MaxDocumentDateIso: maxDateIso,
            SearchStateRevision: searchRevision,
            AiNoticeCode: aiNoticeCode,
            AiNoticeMessage: aiNoticeMessage);
    }

    private static (string? MinIso, string? MaxIso) GetVaultDateBounds(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT MIN(substr(updated_at, 1, 10)), MAX(substr(updated_at, 1, 10))
            FROM Documents
            WHERE is_deleted = 0 AND is_document = 1 AND attached_to_document_id IS NULL
            """;
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (null, null);
        return (r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1));
    }

    private static List<string> GetAllActiveIndependentDocIdsOrderedByRecent(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id
            FROM Documents
            WHERE is_deleted = 0 AND is_document = 1 AND attached_to_document_id IS NULL
            ORDER BY updated_at DESC, registered_at DESC
            """;
        using var r = cmd.ExecuteReader();
        var ids = new List<string>();
        while (r.Read()) ids.Add(r.GetString(0));
        return ids;
    }

    private static HashSet<string> FilterByTimeRange(SqliteConnection conn, DateTimeOffset? from, DateTimeOffset? to)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, updated_at, file_modified_at, registered_at
            FROM Documents
            WHERE is_deleted = 0 AND is_document = 1 AND attached_to_document_id IS NULL
            """;
        using var r = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read())
        {
            var id = r.GetString(0);
            var updStr = r.GetString(1);
            if (!DateTimeOffset.TryParse(updStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts))
                continue;
            if (from.HasValue && ts < from.Value) continue;
            if (to.HasValue && ts > to.Value) continue;
            set.Add(id);
        }
        return set;
    }

    private static HashSet<string> MatchSingleCompositeFilter(SqliteConnection conn, SearchFilterItem f)
    {
        var sql = new StringBuilder("""
            SELECT DISTINCT dcr.document_id
            FROM DocumentCategoryRelations dcr
            JOIN Categories c ON c.id = dcr.category_id AND c.status = 'active'
            JOIN RelationTypes rt ON rt.id = dcr.relation_type_id AND rt.status = 'active'
            JOIN Documents d ON d.id = dcr.document_id AND d.is_deleted = 0
            WHERE dcr.state = 'active'
            """);

        using var cmd = conn.CreateCommand();

        if (!string.IsNullOrWhiteSpace(f.CategoryId))
        {
            sql.Append(" AND dcr.category_id = $cid");
            cmd.Parameters.AddWithValue("$cid", f.CategoryId);
        }
        else if (!string.IsNullOrWhiteSpace(f.CategoryName))
        {
            sql.Append(" AND c.normalized_name = $cnorm");
            cmd.Parameters.AddWithValue("$cnorm", NormalizeName(f.CategoryName));
        }

        if (!string.IsNullOrWhiteSpace(f.RelationTypeId))
        {
            sql.Append(" AND dcr.relation_type_id = $rid");
            cmd.Parameters.AddWithValue("$rid", f.RelationTypeId);
        }
        else if (!string.IsNullOrWhiteSpace(f.RelationName))
        {
            sql.Append(" AND rt.normalized_name = $rnorm");
            cmd.Parameters.AddWithValue("$rnorm", NormalizeName(f.RelationName));
        }

        if (!string.IsNullOrWhiteSpace(f.ValueText))
        {
            sql.Append(" AND LOWER(IFNULL(dcr.value_text, '')) LIKE $vtxt");
            cmd.Parameters.AddWithValue("$vtxt", "%" + f.ValueText.Trim().ToLowerInvariant() + "%");
        }

        if (f.MinNumber.HasValue)
        {
            sql.Append(" AND dcr.value_number IS NOT NULL AND dcr.value_number >= $minn");
            cmd.Parameters.AddWithValue("$minn", f.MinNumber.Value);
        }

        if (f.MaxNumber.HasValue)
        {
            sql.Append(" AND dcr.value_number IS NOT NULL AND dcr.value_number <= $maxn");
            cmd.Parameters.AddWithValue("$maxn", f.MaxNumber.Value);
        }

        if (!string.IsNullOrWhiteSpace(f.MonthDay))
        {
            sql.Append(" AND (dcr.month_day = $md OR substr(IFNULL(dcr.value_date_iso, ''), 6, 5) = $md)");
            cmd.Parameters.AddWithValue("$md", f.MonthDay.Trim());
        }

        if (!string.IsNullOrWhiteSpace(f.DateFromIso))
        {
            sql.Append(" AND dcr.value_date_iso IS NOT NULL AND dcr.value_date_iso >= $df");
            cmd.Parameters.AddWithValue("$df", f.DateFromIso.Trim());
        }

        if (!string.IsNullOrWhiteSpace(f.DateToIso))
        {
            sql.Append(" AND dcr.value_date_iso IS NOT NULL AND dcr.value_date_iso <= $dt");
            cmd.Parameters.AddWithValue("$dt", f.DateToIso.Trim());
        }

        cmd.CommandText = sql.ToString();
        using var r = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    private static HashSet<string> MatchFullTextKeyword(SqliteConnection conn, string keyword)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var escapedLike = "%" + keyword.ToLowerInvariant() + "%";

        // Match independent documents directly, OR parent documents via readable attached documents (Section 11.1), OR category names.
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT CASE WHEN d.attached_to_document_id IS NOT NULL THEN d.attached_to_document_id ELSE d.id END AS root_doc_id
            FROM Documents d
            LEFT JOIN DocumentCategoryRelations dcr ON dcr.document_id = d.id AND dcr.state = 'active'
            LEFT JOIN Categories c ON c.id = dcr.category_id AND c.status = 'active'
            WHERE d.is_deleted = 0
              AND (
                    LOWER(d.heading) LIKE $kw
                 OR LOWER(d.summary) LIKE $kw
                 OR LOWER(d.extracted_text) LIKE $kw
                 OR LOWER(d.file_name) LIKE $kw
                 OR LOWER(IFNULL(c.name, '')) LIKE $kw
                 OR LOWER(IFNULL(dcr.value_text, '')) LIKE $kw
              )
            """;
        cmd.Parameters.AddWithValue("$kw", escapedLike);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!r.IsDBNull(0)) set.Add(r.GetString(0));
        }
        return set;
    }

    private static List<SearchOptionChipDto> BuildDynamicOptions(
        SqliteConnection conn,
        IReadOnlyList<string> sourceDocIds,
        IReadOnlyList<SearchFilterItem> activeFilters,
        string? activeTimePreset,
        bool includeInitialTimePresets,
        bool refreshForNextStep)
    {
        var options = new List<SearchOptionChipDto>();

        if (includeInitialTimePresets)
        {
            if (!string.Equals(activeTimePreset, "recent", StringComparison.OrdinalIgnoreCase))
                options.Add(new("opt_time_recent", UiText.Get("ChipRecent"), "time_preset", TimePreset: "recent", DocumentCount: sourceDocIds.Count));
            if (!string.Equals(activeTimePreset, "slightly_ago", StringComparison.OrdinalIgnoreCase))
                options.Add(new("opt_time_ago", UiText.Get("ChipSlightlyAgo"), "time_preset", TimePreset: "slightly_ago", DocumentCount: 0));
        }

        if (sourceDocIds.Count == 0) return options;

        var selectedCategoryIds = activeFilters
            .Where(f => !string.IsNullOrWhiteSpace(f.CategoryId) && string.IsNullOrWhiteSpace(f.RelationTypeId) && string.IsNullOrWhiteSpace(f.ValueText))
            .Select(f => f.CategoryId!)
            .ToHashSet(StringComparer.Ordinal);

        var selectedCompositeKeys = activeFilters
            .Select(f => $"{f.CategoryId ?? NormalizeName(f.CategoryName ?? "")}|{f.RelationTypeId ?? NormalizeName(f.RelationName ?? "")}|{f.ValueText ?? ""}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var paramNames = new List<string>(sourceDocIds.Count);
        using var cmd = conn.CreateCommand();
        for (var i = 0; i < sourceDocIds.Count; i++)
        {
            var pn = "$d" + i;
            paramNames.Add(pn);
            cmd.Parameters.AddWithValue(pn, sourceDocIds[i]);
        }

        cmd.CommandText = $"""
            SELECT dcr.document_id, c.id, c.name, rt.id, rt.name, dcr.value_type, IFNULL(dcr.value_text, '')
            FROM DocumentCategoryRelations dcr
            JOIN Categories c ON c.id = dcr.category_id AND c.status = 'active'
            JOIN RelationTypes rt ON rt.id = dcr.relation_type_id AND rt.status = 'active'
            WHERE dcr.state = 'active'
              AND dcr.document_id IN ({string.Join(",", paramNames)})
            """;

        var catDocs = new Dictionary<(string CatId, string CatName), HashSet<string>>();
        var relDocs = new Dictionary<(string CatId, string CatName, string RelId, string RelName), HashSet<string>>();
        var valDocs = new Dictionary<(string CatId, string CatName, string RelId, string RelName, string Val), HashSet<string>>();

        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var docId = r.GetString(0);
                var catId = r.GetString(1);
                var catName = r.GetString(2);
                var relId = r.GetString(3);
                var relName = r.GetString(4);
                var valType = r.GetString(5);
                var valText = r.GetString(6).Trim();

                var ck = (catId, catName);
                if (!catDocs.TryGetValue(ck, out var cs)) { cs = new HashSet<string>(StringComparer.Ordinal); catDocs[ck] = cs; }
                cs.Add(docId);

                if (relName != "一種である" && relName != "である" && relName != "文書の日付である" && relName != "金額である")
                {
                    var rk = (catId, catName, relId, relName);
                    if (!relDocs.TryGetValue(rk, out var rs)) { rs = new HashSet<string>(StringComparer.Ordinal); relDocs[rk] = rs; }
                    rs.Add(docId);
                }

                if (valType == "text" && valText.Length is > 0 and <= 24 && (relName == "である" || catName.Contains("方法") || catName.Contains("形態")))
                {
                    var vk = (catId, catName, relId, relName, valText);
                    if (!valDocs.TryGetValue(vk, out var vs)) { vs = new HashSet<string>(StringComparer.Ordinal); valDocs[vk] = vs; }
                    vs.Add(docId);
                }
            }
        }

        var dynamicCandidates = new List<(SearchOptionChipDto Chip, int PriorityScore)>();

        foreach (var kv in relDocs)
        {
            var key = $"{kv.Key.CatId}|{kv.Key.RelId}|";
            if (selectedCompositeKeys.Contains(key)) continue;
            var label = FormatNaturalCompositeLabel(kv.Key.CatName, kv.Key.RelName);
            var chip = new SearchOptionChipDto(
                OptionId: $"opt_cr_{kv.Key.CatId}_{kv.Key.RelId}",
                Label: label,
                Kind: "category_relation",
                CategoryId: kv.Key.CatId,
                CategoryName: kv.Key.CatName,
                RelationTypeId: kv.Key.RelId,
                RelationName: kv.Key.RelName,
                DocumentCount: kv.Value.Count);
            dynamicCandidates.Add((chip, kv.Value.Count + (refreshForNextStep ? 5 : 2)));
        }

        foreach (var kv in valDocs)
        {
            var key = $"{kv.Key.CatId}|{kv.Key.RelId}|{kv.Key.Val}";
            if (selectedCompositeKeys.Contains(key)) continue;
            var label = $"{kv.Key.Val}で";
            var chip = new SearchOptionChipDto(
                OptionId: $"opt_cv_{kv.Key.CatId}_{kv.Key.Val}",
                Label: label,
                Kind: "category_value",
                CategoryId: kv.Key.CatId,
                CategoryName: kv.Key.CatName,
                RelationTypeId: kv.Key.RelId,
                RelationName: kv.Key.RelName,
                ValueText: kv.Key.Val,
                DocumentCount: kv.Value.Count);
            dynamicCandidates.Add((chip, kv.Value.Count + (refreshForNextStep ? 6 : 1)));
        }

        foreach (var kv in catDocs)
        {
            if (selectedCategoryIds.Contains(kv.Key.CatId)) continue;
            if (selectedCompositeKeys.Contains($"{kv.Key.CatId}||")) continue;
            if (kv.Key.CatName is "日付" or "合計金額") continue;

            var chip = new SearchOptionChipDto(
                OptionId: $"opt_c_{kv.Key.CatId}",
                Label: kv.Key.CatName,
                Kind: "category",
                CategoryId: kv.Key.CatId,
                CategoryName: kv.Key.CatName,
                DocumentCount: kv.Value.Count);
            dynamicCandidates.Add((chip, kv.Value.Count));
        }

        var seenLabels = new HashSet<string>(options.Select(o => o.Label), StringComparer.OrdinalIgnoreCase);
        foreach (var item in dynamicCandidates.OrderByDescending(x => x.PriorityScore).ThenBy(x => x.Chip.Label))
        {
            if (seenLabels.Add(item.Chip.Label))
                options.Add(item.Chip);
            if (options.Count >= 14) break;
        }

        return options;
    }

    private static string FormatNaturalCompositeLabel(string categoryName, string relationName) =>
        relationName switch
        {
            "から来た" => $"{categoryName}から来た",
            "へ送った" => $"{categoryName}へ送った",
            "受け取った" => $"{categoryName}を受け取った",
            "催促する" => $"{categoryName}の要求",
            _ => $"{categoryName}（{relationName}）"
        };

    private List<DocumentCardDto> LoadDocumentCardsByIds(SqliteConnection conn, IReadOnlyList<string> orderedIds)
    {
        if (orderedIds.Count == 0) return [];

        var editingDocIds = new HashSet<string>(StringComparer.Ordinal);
        using (var stgCmd = conn.CreateCommand())
        {
            stgCmd.CommandText = "SELECT DISTINCT linked_document_id FROM StagingItems WHERE linked_document_id IS NOT NULL AND commit_state = 'draft'";
            using var sr = stgCmd.ExecuteReader();
            while (sr.Read()) editingDocIds.Add(sr.GetString(0));
        }

        var pNames = new List<string>(orderedIds.Count);
        using var docCmd = conn.CreateCommand();
        for (var i = 0; i < orderedIds.Count; i++)
        {
            var pn = "$id" + i;
            pNames.Add(pn);
            docCmd.Parameters.AddWithValue(pn, orderedIds[i]);
        }

        docCmd.CommandText = $"""
            SELECT id, file_name, extension, is_document, attached_to_document_id,
                   heading, heading_source, summary, summary_source,
                   current_version_no, file_size, file_created_at, file_modified_at,
                   registered_at, updated_at, analysis_state
            FROM Documents
            WHERE id IN ({string.Join(",", pNames)}) AND is_deleted = 0
            """;

        var baseRows = new Dictionary<string, DocumentCardDto>(StringComparer.Ordinal);
        using (var r = docCmd.ExecuteReader())
        {
            while (r.Read())
            {
                var id = r.GetString(0);
                var ext = r.GetString(2);
                baseRows[id] = new DocumentCardDto(
                    Id: id,
                    FileName: r.GetString(1),
                    Extension: ext,
                    AssociatedAppName: platform.GetAssociatedApplicationName(ext),
                    IsDocument: r.GetInt32(3) != 0,
                    AttachedToDocumentId: r.IsDBNull(4) ? null : r.GetString(4),
                    Heading: r.GetString(5),
                    HeadingSource: r.GetString(6),
                    Summary: r.GetString(7),
                    SummarySource: r.GetString(8),
                    CurrentVersionNo: r.GetInt32(9),
                    FileSize: r.GetInt64(10),
                    FileCreatedAt: r.GetString(11),
                    FileModifiedAt: r.GetString(12),
                    RegisteredAt: r.GetString(13),
                    UpdatedAt: r.GetString(14),
                    AnalysisState: r.GetString(15),
                    Classifications: [],
                    Attachments: [],
                    GroupMembers: [],
                    GeneralLinks: [],
                    IsEditingInStaging: editingDocIds.Contains(id));
            }
        }

        if (baseRows.Count == 0) return [];

        // Load classifications
        using (var clsCmd = conn.CreateCommand())
        {
            for (var i = 0; i < orderedIds.Count; i++) clsCmd.Parameters.AddWithValue(pNames[i], orderedIds[i]);
            clsCmd.CommandText = $"""
                SELECT dcr.id, dcr.document_id, dcr.category_id, c.name, dcr.relation_type_id, rt.name,
                       dcr.value_type, dcr.value_text, dcr.value_number, dcr.value_date_iso,
                       dcr.month_day, dcr.date_precision, dcr.currency, dcr.source
                FROM DocumentCategoryRelations dcr
                JOIN Categories c ON c.id = dcr.category_id AND c.status = 'active'
                JOIN RelationTypes rt ON rt.id = dcr.relation_type_id AND rt.status = 'active'
                WHERE dcr.state = 'active' AND dcr.document_id IN ({string.Join(",", pNames)})
                ORDER BY c.name, rt.name
                """;
            using var r = clsCmd.ExecuteReader();
            while (r.Read())
            {
                var docId = r.GetString(1);
                if (!baseRows.TryGetValue(docId, out var card)) continue;
                card.Classifications.Add(new ClassificationFactDto(
                    Id: r.GetString(0),
                    CategoryId: r.GetString(2),
                    CategoryName: r.GetString(3),
                    RelationTypeId: r.GetString(4),
                    RelationName: r.GetString(5),
                    ValueType: r.GetString(6),
                    DisplayValue: r.IsDBNull(7) ? null : r.GetString(7),
                    NumericValue: r.IsDBNull(8) ? null : r.GetDouble(8),
                    DateIso: r.IsDBNull(9) ? null : r.GetString(9),
                    MonthDay: r.IsDBNull(10) ? null : r.GetString(10),
                    DatePrecision: r.IsDBNull(11) ? null : r.GetString(11),
                    Currency: r.IsDBNull(12) ? null : r.GetString(12),
                    Source: r.GetString(13)));
            }
        }

        // Load attachments
        using (var attCmd = conn.CreateCommand())
        {
            for (var i = 0; i < orderedIds.Count; i++) attCmd.Parameters.AddWithValue(pNames[i], orderedIds[i]);
            attCmd.CommandText = $"""
                SELECT attached_to_document_id, id, file_name, extension, is_document, heading, file_size
                FROM Documents
                WHERE is_deleted = 0 AND attached_to_document_id IN ({string.Join(",", pNames)})
                ORDER BY registered_at ASC
                """;
            using var r = attCmd.ExecuteReader();
            while (r.Read())
            {
                var parentId = r.GetString(0);
                if (!baseRows.TryGetValue(parentId, out var card)) continue;
                card.Attachments.Add(new AttachmentDto(
                    DocumentId: r.GetString(1),
                    FileName: r.GetString(2),
                    Extension: r.GetString(3),
                    IsDocument: r.GetInt32(4) != 0,
                    Heading: r.GetString(5),
                    FileSize: r.GetInt64(6)));
            }
        }

        // Load peer group members (F-05: symmetric peer list excluding self)
        using (var grpCmd = conn.CreateCommand())
        {
            for (var i = 0; i < orderedIds.Count; i++) grpCmd.Parameters.AddWithValue(pNames[i], orderedIds[i]);
            grpCmd.CommandText = $"""
                SELECT me.document_id, peer.group_id, peer.document_id, d.heading, d.file_name, d.extension
                FROM DocumentGroupMembers me
                JOIN DocumentGroupMembers peer ON peer.group_id = me.group_id AND peer.document_id <> me.document_id
                JOIN Documents d ON d.id = peer.document_id AND d.is_deleted = 0
                WHERE me.document_id IN ({string.Join(",", pNames)})
                ORDER BY d.heading
                """;
            using var r = grpCmd.ExecuteReader();
            while (r.Read())
            {
                var docId = r.GetString(0);
                if (!baseRows.TryGetValue(docId, out var card)) continue;
                card.GroupMembers.Add(new GroupMemberDto(
                    GroupId: r.GetString(1),
                    DocumentId: r.GetString(2),
                    Heading: r.GetString(3),
                    FileName: r.GetString(4),
                    Extension: r.GetString(5)));
            }
        }

        // Load general links (both outgoing and incoming)
        using (var lnkCmd = conn.CreateCommand())
        {
            for (var i = 0; i < orderedIds.Count; i++) lnkCmd.Parameters.AddWithValue(pNames[i], orderedIds[i]);
            lnkCmd.CommandText = $"""
                SELECT gl.id, gl.from_document_id, gl.to_document_id, d.heading, gl.link_type, gl.rationale, gl.source
                FROM GeneralLinks gl
                JOIN Documents d ON d.id = gl.to_document_id AND d.is_deleted = 0
                WHERE gl.state = 'active' AND gl.from_document_id IN ({string.Join(",", pNames)})
                """;
            using var r = lnkCmd.ExecuteReader();
            while (r.Read())
            {
                var fromId = r.GetString(1);
                if (!baseRows.TryGetValue(fromId, out var card)) continue;
                card.GeneralLinks.Add(new GeneralLinkDto(
                    Id: r.GetString(0),
                    TargetDocumentId: r.GetString(2),
                    TargetHeading: r.GetString(3),
                    LinkType: r.GetString(4),
                    Rationale: r.GetString(5),
                    Source: r.GetString(6)));
            }
        }

        return orderedIds.Where(baseRows.ContainsKey).Select(id => baseRows[id]).ToList();
    }

    public void RecordOperationLog(string opId, string opType, string targetId, string state, string payloadJson = "{}")
    {
        lock (writeLock)
        {
            var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO OperationLogs(id, operation_type, target_id, state, payload_json, created_at, updated_at)
                VALUES ($id, $t, $tid, $s, $p, $now, $now)
                ON CONFLICT(id) DO UPDATE SET state = $s, payload_json = $p, updated_at = $now
                """;
            cmd.Parameters.AddWithValue("$id", opId);
            cmd.Parameters.AddWithValue("$t", opType);
            cmd.Parameters.AddWithValue("$tid", targetId);
            cmd.Parameters.AddWithValue("$s", state);
            cmd.Parameters.AddWithValue("$p", payloadJson);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }
    }

    private static DateTimeOffset? ParseFlexibleDateStart(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return null;
        if (DateTime.TryParseExact(iso.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d))
            return new DateTimeOffset(d.Year, d.Month, d.Day, 0, 0, 0, TimeZoneInfo.Local.GetUtcOffset(d)).ToUniversalTime();
        if (DateTimeOffset.TryParse(iso.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto;
        return null;
    }

    private static DateTimeOffset? ParseFlexibleDateEnd(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return null;
        if (DateTime.TryParseExact(iso.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d))
            return new DateTimeOffset(d.Year, d.Month, d.Day, 23, 59, 59, TimeZoneInfo.Local.GetUtcOffset(d)).ToUniversalTime();
        if (DateTimeOffset.TryParse(iso.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto;
        return null;
    }
}
