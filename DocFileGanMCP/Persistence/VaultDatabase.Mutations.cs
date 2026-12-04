using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using DocFileKuu.Integration;
using DocFileKuuMCP.Ai;

namespace DocFileKuuMCP.Persistence;

internal sealed partial class VaultDatabase
{
    public string SaveCommittedNewDocument(
        string docId,
        string vaultFileName,
        string extension,
        bool isDocument,
        string? attachedToDocumentId,
        string heading,
        bool headingByHuman,
        string summary,
        bool summaryByHuman,
        string extractedText,
        string sha256,
        long fileSize,
        string fileCreatedAtIso,
        string fileModifiedAtIso,
        string historyFileName,
        string originalStagingFileName,
        List<ClassificationFactDto> classifications,
        List<AiGeneralLinkProposal> generalLinks)
    {
        lock (writeLock)
        {
            var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using (var insDoc = conn.CreateCommand())
            {
                insDoc.Transaction = tx;
                insDoc.CommandText = """
                    INSERT INTO Documents(
                        id, file_name, extension, is_document, attached_to_document_id,
                        heading, heading_source, summary, summary_source, extracted_text,
                        current_version_no, content_sha256, file_size,
                        file_created_at, file_modified_at, registered_at, updated_at,
                        is_deleted, analysis_state
                    ) VALUES (
                        $id, $fn, $ext, $isDoc, $parent,
                        $head, $hsrc, $sum, $ssrc, $txt,
                        1, $sha, $sz,
                        $fca, $fma, $now, $now,
                        0, $astate
                    )
                    """;
                insDoc.Parameters.AddWithValue("$id", docId);
                insDoc.Parameters.AddWithValue("$fn", vaultFileName);
                insDoc.Parameters.AddWithValue("$ext", extension);
                insDoc.Parameters.AddWithValue("$isDoc", isDocument ? 1 : 0);
                insDoc.Parameters.AddWithValue("$parent", (object?)attachedToDocumentId ?? DBNull.Value);
                insDoc.Parameters.AddWithValue("$head", string.IsNullOrWhiteSpace(heading) ? Path.GetFileNameWithoutExtension(vaultFileName) : heading);
                insDoc.Parameters.AddWithValue("$hsrc", headingByHuman ? "human" : "ai");
                insDoc.Parameters.AddWithValue("$sum", summary ?? "");
                insDoc.Parameters.AddWithValue("$ssrc", summaryByHuman ? "human" : "ai");
                insDoc.Parameters.AddWithValue("$txt", extractedText ?? "");
                insDoc.Parameters.AddWithValue("$sha", sha256);
                insDoc.Parameters.AddWithValue("$sz", fileSize);
                insDoc.Parameters.AddWithValue("$fca", fileCreatedAtIso);
                insDoc.Parameters.AddWithValue("$fma", fileModifiedAtIso);
                insDoc.Parameters.AddWithValue("$now", now);
                insDoc.Parameters.AddWithValue("$astate", classifications.Count > 0 || !isDocument ? "completed" : "unprocessed");
                insDoc.ExecuteNonQuery();
            }

            SyncDocumentFtsInTx(conn, tx, docId, heading, summary ?? "", extractedText ?? "");

            using (var insVer = conn.CreateCommand())
            {
                insVer.Transaction = tx;
                insVer.CommandText = """
                    INSERT INTO DocumentVersions(
                        id, document_id, version_no, history_file_name, original_file_name,
                        content_sha256, file_size, saved_at, note
                    ) VALUES (
                        $vid, $doc, 1, $hfn, $ofn, $sha, $sz, $now, 'Initial registration'
                    )
                    """;
                insVer.Parameters.AddWithValue("$vid", "ver_" + Guid.NewGuid().ToString("N")[..14]);
                insVer.Parameters.AddWithValue("$doc", docId);
                insVer.Parameters.AddWithValue("$hfn", historyFileName);
                insVer.Parameters.AddWithValue("$ofn", originalStagingFileName);
                insVer.Parameters.AddWithValue("$sha", sha256);
                insVer.Parameters.AddWithValue("$sz", fileSize);
                insVer.Parameters.AddWithValue("$now", now);
                insVer.ExecuteNonQuery();
            }

            SaveClassificationsInTx(conn, tx, docId, 1, classifications, replaceAiFacts: true);
            SaveGeneralLinksInTx(conn, tx, docId, generalLinks);

            tx.Commit();
            return docId;
        }
    }

    public int SaveEditedDocumentVersion(
        string docId,
        int expectedBaseVersionNo,
        bool contentChanged,
        string? newHistoryFileName,
        string originalStagingFileName,
        string newSha256,
        long newFileSize,
        string fileModifiedAtIso,
        string extractedText,
        string heading,
        bool headingByHuman,
        string summary,
        bool summaryByHuman,
        List<ClassificationFactDto> classifications,
        string versionNote = "Edited via staging copy")
    {
        lock (writeLock)
        {
            var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            int currentVer;
            using (var verCmd = conn.CreateCommand())
            {
                verCmd.Transaction = tx;
                verCmd.CommandText = "SELECT current_version_no FROM Documents WHERE id = $id AND is_deleted = 0";
                verCmd.Parameters.AddWithValue("$id", docId);
                var obj = verCmd.ExecuteScalar() ?? throw new InvalidOperationException("DOCUMENT_NOT_FOUND");
                currentVer = Convert.ToInt32(obj, CultureInfo.InvariantCulture);
            }

            if (expectedBaseVersionNo > 0 && currentVer != expectedBaseVersionNo)
                throw new InvalidOperationException("VERSION_CONFLICT");

            var nextVer = contentChanged ? currentVer + 1 : currentVer;

            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE Documents
                    SET heading = $head,
                        heading_source = CASE WHEN $hsrc = 'human' THEN 'human' ELSE heading_source END,
                        summary = $sum,
                        summary_source = CASE WHEN $ssrc = 'human' THEN 'human' ELSE summary_source END,
                        extracted_text = CASE WHEN $changed = 1 THEN $txt ELSE extracted_text END,
                        current_version_no = $ver,
                        content_sha256 = CASE WHEN $changed = 1 THEN $sha ELSE content_sha256 END,
                        file_size = CASE WHEN $changed = 1 THEN $sz ELSE file_size END,
                        file_modified_at = CASE WHEN $changed = 1 THEN $fma ELSE file_modified_at END,
                        updated_at = $now
                    WHERE id = $id
                    """;
                upd.Parameters.AddWithValue("$head", heading);
                upd.Parameters.AddWithValue("$hsrc", headingByHuman ? "human" : "ai");
                upd.Parameters.AddWithValue("$sum", summary);
                upd.Parameters.AddWithValue("$ssrc", summaryByHuman ? "human" : "ai");
                upd.Parameters.AddWithValue("$changed", contentChanged ? 1 : 0);
                upd.Parameters.AddWithValue("$txt", extractedText);
                upd.Parameters.AddWithValue("$ver", nextVer);
                upd.Parameters.AddWithValue("$sha", newSha256);
                upd.Parameters.AddWithValue("$sz", newFileSize);
                upd.Parameters.AddWithValue("$fma", fileModifiedAtIso);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$id", docId);
                upd.ExecuteNonQuery();
            }

            if (contentChanged && !string.IsNullOrWhiteSpace(newHistoryFileName))
            {
                using var insVer = conn.CreateCommand();
                insVer.Transaction = tx;
                insVer.CommandText = """
                    INSERT INTO DocumentVersions(
                        id, document_id, version_no, history_file_name, original_file_name,
                        content_sha256, file_size, saved_at, note
                    ) VALUES (
                        $vid, $doc, $ver, $hfn, $ofn, $sha, $sz, $now, $note
                    )
                    """;
                insVer.Parameters.AddWithValue("$vid", "ver_" + Guid.NewGuid().ToString("N")[..14]);
                insVer.Parameters.AddWithValue("$doc", docId);
                insVer.Parameters.AddWithValue("$ver", nextVer);
                insVer.Parameters.AddWithValue("$hfn", newHistoryFileName);
                insVer.Parameters.AddWithValue("$ofn", originalStagingFileName);
                insVer.Parameters.AddWithValue("$sha", newSha256);
                insVer.Parameters.AddWithValue("$sz", newFileSize);
                insVer.Parameters.AddWithValue("$now", now);
                insVer.Parameters.AddWithValue("$note", versionNote);
                insVer.ExecuteNonQuery();
            }

            using (var txtCmd = conn.CreateCommand())
            {
                txtCmd.Transaction = tx;
                txtCmd.CommandText = "SELECT heading, summary, extracted_text FROM Documents WHERE id = $id";
                txtCmd.Parameters.AddWithValue("$id", docId);
                using var r = txtCmd.ExecuteReader();
                if (r.Read())
                {
                    var h = r.GetString(0);
                    var s = r.GetString(1);
                    var t = r.GetString(2);
                    r.Close();
                    SyncDocumentFtsInTx(conn, tx, docId, h, s, t);
                }
            }

            if (classifications.Count > 0)
                SaveClassificationsInTx(conn, tx, docId, nextVer, classifications, replaceAiFacts: false);

            tx.Commit();
            return nextVer;
        }
    }

    public void CompleteOrMarkPendingStagingCleanup(string stagingId, string committedDocId, bool deletedFromStaging)
    {
        lock (writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            if (deletedFromStaging)
            {
                cmd.CommandText = "DELETE FROM StagingItems WHERE id = $id";
                cmd.Parameters.AddWithValue("$id", stagingId);
            }
            else
            {
                cmd.CommandText = """
                    UPDATE StagingItems
                    SET commit_state = 'saved_pending_cleanup',
                        committed_document_id = $doc,
                        updated_at = $now
                    WHERE id = $id
                    """;
                cmd.Parameters.AddWithValue("$doc", committedDocId);
                cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$id", stagingId);
            }
            cmd.ExecuteNonQuery();
        }
    }

    private static void SyncDocumentFtsInTx(SqliteConnection conn, SqliteTransaction tx, string docId, string heading, string summary, string extractedText)
    {
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM DocumentFTS WHERE document_id = $id";
            del.Parameters.AddWithValue("$id", docId);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO DocumentFTS(document_id, heading, summary, extracted_text) VALUES ($id, $h, $s, $t)";
            ins.Parameters.AddWithValue("$id", docId);
            ins.Parameters.AddWithValue("$h", heading);
            ins.Parameters.AddWithValue("$s", summary);
            ins.Parameters.AddWithValue("$t", extractedText);
            ins.ExecuteNonQuery();
        }
    }

    private static void SaveClassificationsInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string docId,
        int versionNo,
        List<ClassificationFactDto> facts,
        bool replaceAiFacts)
    {
        var suppressed = GetSuppressedCategoryNormsForDocInTx(conn, tx, docId);
        var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        if (replaceAiFacts)
        {
            using var delAi = conn.CreateCommand();
            delAi.Transaction = tx;
            delAi.CommandText = "DELETE FROM DocumentCategoryRelations WHERE document_id = $doc AND source = 'ai'";
            delAi.Parameters.AddWithValue("$doc", docId);
            delAi.ExecuteNonQuery();
        }

        foreach (var f in facts)
        {
            var actor = f.Source == "human" ? "human" : "ai";
            var catNorm = NormalizeName(f.CategoryName);
            if (actor == "ai" && suppressed.Contains(catNorm)) continue;
            if (actor == "human")
            {
                using var unsuppress = conn.CreateCommand();
                unsuppress.Transaction = tx;
                unsuppress.CommandText = "DELETE FROM ClassificationCorrections WHERE document_id = $doc AND category_name_norm = $cn";
                unsuppress.Parameters.AddWithValue("$doc", docId);
                unsuppress.Parameters.AddWithValue("$cn", catNorm);
                unsuppress.ExecuteNonQuery();
            }

            var catId = EnsureCategoryInTx(conn, tx, f.CategoryName, "", actor);
            if (catId is null) continue;
            var relId = EnsureRelationTypeInTx(conn, tx, f.RelationName, f.ValueType);

            using (var dupCheck = conn.CreateCommand())
            {
                dupCheck.Transaction = tx;
                dupCheck.CommandText = """
                    SELECT id FROM DocumentCategoryRelations
                    WHERE document_id = $doc AND category_id = $cid AND relation_type_id = $rid
                      AND IFNULL(value_text, '') = $vt AND state = 'active'
                    LIMIT 1
                    """;
                dupCheck.Parameters.AddWithValue("$doc", docId);
                dupCheck.Parameters.AddWithValue("$cid", catId);
                dupCheck.Parameters.AddWithValue("$rid", relId);
                dupCheck.Parameters.AddWithValue("$vt", f.DisplayValue ?? "");
                if (dupCheck.ExecuteScalar() is not null) continue;
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO DocumentCategoryRelations(
                    id, document_id, category_id, relation_type_id, value_type,
                    value_text, value_number, value_date_iso, month_day, date_precision, currency,
                    source, state, document_version_no, updated_at
                ) VALUES (
                    $id, $doc, $cid, $rid, $vtype,
                    $vtxt, $vnum, $vdate, $mday, $dprec, $curr,
                    $src, 'active', $ver, $now
                )
                """;
            ins.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(f.Id) ? "dcr_" + Guid.NewGuid().ToString("N")[..14] : f.Id);
            ins.Parameters.AddWithValue("$doc", docId);
            ins.Parameters.AddWithValue("$cid", catId);
            ins.Parameters.AddWithValue("$rid", relId);
            ins.Parameters.AddWithValue("$vtype", NormalizeValueType(f.ValueType));
            ins.Parameters.AddWithValue("$vtxt", (object?)f.DisplayValue ?? DBNull.Value);
            ins.Parameters.AddWithValue("$vnum", f.NumericValue.HasValue ? f.NumericValue.Value : DBNull.Value);
            ins.Parameters.AddWithValue("$vdate", (object?)f.DateIso ?? DBNull.Value);
            ins.Parameters.AddWithValue("$mday", (object?)f.MonthDay ?? DBNull.Value);
            ins.Parameters.AddWithValue("$dprec", (object?)f.DatePrecision ?? DBNull.Value);
            ins.Parameters.AddWithValue("$curr", (object?)f.Currency ?? DBNull.Value);
            ins.Parameters.AddWithValue("$src", actor);
            ins.Parameters.AddWithValue("$ver", versionNo);
            ins.Parameters.AddWithValue("$now", now);
            ins.ExecuteNonQuery();
        }
    }

    private static void SaveGeneralLinksInTx(SqliteConnection conn, SqliteTransaction tx, string fromDocId, List<AiGeneralLinkProposal> links)
    {
        var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        foreach (var l in links)
        {
            if (string.IsNullOrWhiteSpace(l.TargetDocumentId) || l.TargetDocumentId == fromDocId) continue;
            using (var exists = conn.CreateCommand())
            {
                exists.Transaction = tx;
                exists.CommandText = "SELECT 1 FROM Documents WHERE id = $id AND is_deleted = 0";
                exists.Parameters.AddWithValue("$id", l.TargetDocumentId);
                if (exists.ExecuteScalar() is null) continue;
            }
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO GeneralLinks(id, from_document_id, to_document_id, link_type, rationale, source, state, created_at)
                VALUES ($id, $from, $to, $lt, $rat, 'ai', 'active', $now)
                """;
            ins.Parameters.AddWithValue("$id", "lnk_" + Guid.NewGuid().ToString("N")[..14]);
            ins.Parameters.AddWithValue("$from", fromDocId);
            ins.Parameters.AddWithValue("$to", l.TargetDocumentId);
            ins.Parameters.AddWithValue("$lt", string.IsNullOrWhiteSpace(l.LinkType) ? "関連" : l.LinkType.Trim());
            ins.Parameters.AddWithValue("$rat", l.Rationale ?? "");
            ins.Parameters.AddWithValue("$now", now);
            ins.ExecuteNonQuery();
        }
    }

    public DocumentCardDto? UpdateDocumentMetadataByHuman(UpdateDocumentMetadataInput input)
    {
        lock (writeLock)
        {
            var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            int verNo;
            using (var check = conn.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "SELECT current_version_no FROM Documents WHERE id = $id AND is_deleted = 0";
                check.Parameters.AddWithValue("$id", input.DocumentId);
                var obj = check.ExecuteScalar();
                if (obj is null) return null;
                verNo = Convert.ToInt32(obj, CultureInfo.InvariantCulture);
            }

            if (input.Heading is not null)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE Documents SET heading = $h, heading_source = 'human', updated_at = $now WHERE id = $id";
                cmd.Parameters.AddWithValue("$h", input.Heading.Trim());
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$id", input.DocumentId);
                cmd.ExecuteNonQuery();
            }

            if (input.Summary is not null)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE Documents SET summary = $s, summary_source = 'human', updated_at = $now WHERE id = $id";
                cmd.Parameters.AddWithValue("$s", input.Summary.Trim());
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$id", input.DocumentId);
                cmd.ExecuteNonQuery();
            }

            if (input.RemoveClassificationIds is { Count: > 0 })
            {
                foreach (var dcrId in input.RemoveClassificationIds)
                {
                    string? catId = null, catNorm = null, relId = null;
                    using (var q = conn.CreateCommand())
                    {
                        q.Transaction = tx;
                        q.CommandText = """
                            SELECT dcr.category_id, c.normalized_name, dcr.relation_type_id
                            FROM DocumentCategoryRelations dcr
                            JOIN Categories c ON c.id = dcr.category_id
                            WHERE dcr.id = $id AND dcr.document_id = $doc
                            """;
                        q.Parameters.AddWithValue("$id", dcrId);
                        q.Parameters.AddWithValue("$doc", input.DocumentId);
                        using var r = q.ExecuteReader();
                        if (r.Read()) { catId = r.GetString(0); catNorm = r.GetString(1); relId = r.GetString(2); }
                    }
                    using (var del = conn.CreateCommand())
                    {
                        del.Transaction = tx;
                        del.CommandText = "UPDATE DocumentCategoryRelations SET state = 'removed', source = 'human', updated_at = $now WHERE id = $id AND document_id = $doc";
                        del.Parameters.AddWithValue("$now", now);
                        del.Parameters.AddWithValue("$id", dcrId);
                        del.Parameters.AddWithValue("$doc", input.DocumentId);
                        del.ExecuteNonQuery();
                    }
                    if (catNorm is not null)
                    {
                        RecordCorrectionInTx(conn, tx, input.DocumentId, catNorm, catId, relId, "suppress_doc_relation", "Removed by user");
                    }
                }
            }

            if (input.RemoveCategoryIds is { Count: > 0 })
            {
                foreach (var cid in input.RemoveCategoryIds)
                {
                    string? catNorm = null;
                    using (var q = conn.CreateCommand())
                    {
                        q.Transaction = tx;
                        q.CommandText = "SELECT normalized_name FROM Categories WHERE id = $cid";
                        q.Parameters.AddWithValue("$cid", cid);
                        catNorm = q.ExecuteScalar() as string;
                    }
                    using (var del = conn.CreateCommand())
                    {
                        del.Transaction = tx;
                        del.CommandText = "UPDATE DocumentCategoryRelations SET state = 'removed', source = 'human', updated_at = $now WHERE document_id = $doc AND category_id = $cid";
                        del.Parameters.AddWithValue("$now", now);
                        del.Parameters.AddWithValue("$doc", input.DocumentId);
                        del.Parameters.AddWithValue("$cid", cid);
                        del.ExecuteNonQuery();
                    }
                    if (catNorm is not null)
                    {
                        RecordCorrectionInTx(conn, tx, input.DocumentId, catNorm, cid, null, "suppress_doc_category", "Category detached by user");
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(input.DeleteAndBanCategoryId))
            {
                string? catNorm = null;
                using (var q = conn.CreateCommand())
                {
                    q.Transaction = tx;
                    q.CommandText = "SELECT normalized_name FROM Categories WHERE id = $cid";
                    q.Parameters.AddWithValue("$cid", input.DeleteAndBanCategoryId);
                    catNorm = q.ExecuteScalar() as string;
                }
                if (catNorm is not null)
                {
                    using (var deact = conn.CreateCommand())
                    {
                        deact.Transaction = tx;
                        deact.CommandText = "UPDATE Categories SET status = 'deleted', updated_by = 'human', updated_at = $now WHERE id = $cid";
                        deact.Parameters.AddWithValue("$now", now);
                        deact.Parameters.AddWithValue("$cid", input.DeleteAndBanCategoryId);
                        deact.ExecuteNonQuery();
                    }
                    using (var remAll = conn.CreateCommand())
                    {
                        remAll.Transaction = tx;
                        remAll.CommandText = "UPDATE DocumentCategoryRelations SET state = 'removed', updated_at = $now WHERE category_id = $cid";
                        remAll.Parameters.AddWithValue("$now", now);
                        remAll.Parameters.AddWithValue("$cid", input.DeleteAndBanCategoryId);
                        remAll.ExecuteNonQuery();
                    }
                    RecordCorrectionInTx(conn, tx, null, catNorm, input.DeleteAndBanCategoryId, null, "ban_category_global", "Category deleted and banned by user");
                }
            }

            if (input.UpsertClassifications is { Count: > 0 })
            {
                var humanFacts = input.UpsertClassifications.Select(f => f with { Source = "human" }).ToList();
                SaveClassificationsInTx(conn, tx, input.DocumentId, verNo, humanFacts, replaceAiFacts: false);
            }

            using (var txtCmd = conn.CreateCommand())
            {
                txtCmd.Transaction = tx;
                txtCmd.CommandText = "SELECT heading, summary, extracted_text FROM Documents WHERE id = $id";
                txtCmd.Parameters.AddWithValue("$id", input.DocumentId);
                using var r = txtCmd.ExecuteReader();
                if (r.Read())
                {
                    var h = r.GetString(0);
                    var s = r.GetString(1);
                    var t = r.GetString(2);
                    r.Close();
                    SyncDocumentFtsInTx(conn, tx, input.DocumentId, h, s, t);
                }
            }

            tx.Commit();
            return GetDocumentCardById(input.DocumentId);
        }
    }

    private static void RecordCorrectionInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string? docId,
        string catNorm,
        string? catId,
        string? relId,
        string action,
        string reason)
    {
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO ClassificationCorrections(id, document_id, category_name_norm, category_id, relation_type_id, action, reason, created_at)
            VALUES ($id, $doc, $cn, $cid, $rid, $act, $rsn, $now)
            """;
        ins.Parameters.AddWithValue("$id", "cor_" + Guid.NewGuid().ToString("N")[..14]);
        ins.Parameters.AddWithValue("$doc", (object?)docId ?? DBNull.Value);
        ins.Parameters.AddWithValue("$cn", catNorm);
        ins.Parameters.AddWithValue("$cid", (object?)catId ?? DBNull.Value);
        ins.Parameters.AddWithValue("$rid", (object?)relId ?? DBNull.Value);
        ins.Parameters.AddWithValue("$act", action);
        ins.Parameters.AddWithValue("$rsn", reason);
        ins.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        ins.ExecuteNonQuery();
    }

    public void ManageDocumentGroup(ManageGroupInput input)
    {
        lock (writeLock)
        {
            var now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            if (input.Action.Equals("remove", StringComparison.OrdinalIgnoreCase))
            {
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    if (!string.IsNullOrWhiteSpace(input.GroupId))
                    {
                        del.CommandText = "DELETE FROM DocumentGroupMembers WHERE document_id = $doc AND group_id = $gid";
                        del.Parameters.AddWithValue("$doc", input.PrimaryDocumentId);
                        del.Parameters.AddWithValue("$gid", input.GroupId);
                    }
                    else
                    {
                        del.CommandText = "DELETE FROM DocumentGroupMembers WHERE document_id = $doc";
                        del.Parameters.AddWithValue("$doc", input.PrimaryDocumentId);
                    }
                    del.ExecuteNonQuery();
                }

                // Clean up groups reduced to fewer than 2 members so orphan singleton groups do not linger.
                using (var clean = conn.CreateCommand())
                {
                    clean.Transaction = tx;
                    clean.CommandText = """
                        DELETE FROM DocumentGroupMembers WHERE group_id IN (
                            SELECT group_id FROM DocumentGroupMembers GROUP BY group_id HAVING COUNT(*) < 2
                        );
                        DELETE FROM DocumentGroups WHERE id NOT IN (SELECT DISTINCT group_id FROM DocumentGroupMembers);
                        """;
                    clean.ExecuteNonQuery();
                }
                tx.Commit();
                return;
            }

            var memberIds = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(input.PrimaryDocumentId)) memberIds.Add(input.PrimaryDocumentId);
            if (!string.IsNullOrWhiteSpace(input.SecondaryDocumentId)) memberIds.Add(input.SecondaryDocumentId);
            if (input.DocumentIds is not null)
            {
                foreach (var d in input.DocumentIds.Where(x => !string.IsNullOrWhiteSpace(x)))
                    memberIds.Add(d);
            }

            // Filter to existing independent documents only (F-01: never group non-documents or self-only).
            var validDocIds = new List<string>();
            foreach (var did in memberIds)
            {
                using var chk = conn.CreateCommand();
                chk.Transaction = tx;
                chk.CommandText = "SELECT 1 FROM Documents WHERE id = $id AND is_deleted = 0 AND is_document = 1 AND attached_to_document_id IS NULL";
                chk.Parameters.AddWithValue("$id", did);
                if (chk.ExecuteScalar() is not null) validDocIds.Add(did);
            }
            if (validDocIds.Count < 2)
            {
                tx.Commit();
                return;
            }

            var existingGroups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var did in validDocIds)
            {
                using var gq = conn.CreateCommand();
                gq.Transaction = tx;
                gq.CommandText = "SELECT group_id FROM DocumentGroupMembers WHERE document_id = $id";
                gq.Parameters.AddWithValue("$id", did);
                using var r = gq.ExecuteReader();
                while (r.Read()) existingGroups.Add(r.GetString(0));
            }

            string targetGroupId;
            if (existingGroups.Count == 0)
            {
                targetGroupId = "grp_" + Guid.NewGuid().ToString("N")[..14];
                using var insG = conn.CreateCommand();
                insG.Transaction = tx;
                insG.CommandText = "INSERT INTO DocumentGroups(id, name, created_at) VALUES ($id, NULL, $now)";
                insG.Parameters.AddWithValue("$id", targetGroupId);
                insG.Parameters.AddWithValue("$now", now);
                insG.ExecuteNonQuery();
            }
            else if (existingGroups.Count == 1)
            {
                targetGroupId = existingGroups.First();
            }
            else
            {
                // Per F-02 restriction: do not silently merge two distinct existing groups unless explicitly requested via "merge".
                if (!input.Action.Equals("merge", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("DISTINCT_GROUPS_CONFLICT");

                targetGroupId = existingGroups.First();
                foreach (var otherGid in existingGroups.Skip(1))
                {
                    using var moveCmd = conn.CreateCommand();
                    moveCmd.Transaction = tx;
                    moveCmd.CommandText = "INSERT OR IGNORE INTO DocumentGroupMembers(group_id, document_id, added_at) SELECT $target, document_id, $now FROM DocumentGroupMembers WHERE group_id = $other";
                    moveCmd.Parameters.AddWithValue("$target", targetGroupId);
                    moveCmd.Parameters.AddWithValue("$now", now);
                    moveCmd.Parameters.AddWithValue("$other", otherGid);
                    moveCmd.ExecuteNonQuery();

                    using var delOther = conn.CreateCommand();
                    delOther.Transaction = tx;
                    delOther.CommandText = "DELETE FROM DocumentGroupMembers WHERE group_id = $other; DELETE FROM DocumentGroups WHERE id = $other;";
                    delOther.Parameters.AddWithValue("$other", otherGid);
                    delOther.ExecuteNonQuery();
                }
            }

            foreach (var did in validDocIds)
            {
                using var insM = conn.CreateCommand();
                insM.Transaction = tx;
                insM.CommandText = "INSERT OR IGNORE INTO DocumentGroupMembers(group_id, document_id, added_at) VALUES ($gid, $did, $now)";
                insM.Parameters.AddWithValue("$gid", targetGroupId);
                insM.Parameters.AddWithValue("$did", did);
                insM.Parameters.AddWithValue("$now", now);
                insM.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void AttachExistingDocumentToParent(string childDocId, string parentDocId)
    {
        if (childDocId == parentDocId) throw new ArgumentException("SELF_ATTACHMENT_PROHIBITED");
        lock (writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            // Prevent cycle
            var cursor = parentDocId;
            while (!string.IsNullOrWhiteSpace(cursor))
            {
                if (cursor == childDocId) throw new InvalidOperationException("ATTACHMENT_CYCLE_PROHIBITED");
                using var pCmd = conn.CreateCommand();
                pCmd.Transaction = tx;
                pCmd.CommandText = "SELECT attached_to_document_id FROM Documents WHERE id = $id";
                pCmd.Parameters.AddWithValue("$id", cursor);
                cursor = pCmd.ExecuteScalar() as string;
            }

            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE Documents SET attached_to_document_id = $p, updated_at = $now WHERE id = $c AND is_deleted = 0";
            upd.Parameters.AddWithValue("$p", parentDocId);
            upd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            upd.Parameters.AddWithValue("$c", childDocId);
            upd.ExecuteNonQuery();

            tx.Commit();
        }
    }

    public (string FileName, string Extension, bool IsDocument)? DetachAndSoftRemoveChildForStagingReturn(string childDocId)
    {
        lock (writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            string? fn = null, ext = null;
            bool isDoc = false;
            using (var q = conn.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "SELECT file_name, extension, is_document FROM Documents WHERE id = $id AND is_deleted = 0 AND attached_to_document_id IS NOT NULL";
                q.Parameters.AddWithValue("$id", childDocId);
                using var r = q.ExecuteReader();
                if (r.Read())
                {
                    fn = r.GetString(0);
                    ext = r.GetString(1);
                    isDoc = r.GetInt32(2) != 0;
                }
            }
            if (fn is null) return null;

            if (isDoc)
            {
                // Document remains independent in vault when detached!
                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE Documents SET attached_to_document_id = NULL, updated_at = $now WHERE id = $id";
                upd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                upd.Parameters.AddWithValue("$id", childDocId);
                upd.ExecuteNonQuery();
            }
            else
            {
                // Non-document cannot stand alone in vault; mark deleted so VaultManager returns physical file to staging!
                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE Documents SET attached_to_document_id = NULL, is_deleted = 1, updated_at = $now WHERE id = $id";
                upd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                upd.Parameters.AddWithValue("$id", childDocId);
                upd.ExecuteNonQuery();
            }

            tx.Commit();
            return (fn, ext!, isDoc);
        }
    }
}
