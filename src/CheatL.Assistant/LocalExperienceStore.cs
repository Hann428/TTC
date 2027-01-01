using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CheatL.Assistant;

public sealed record VerifiedFieldExperience(
    long ExpId,
    string FingerprintId,
    string EngineFamily,
    string ConceptKey,
    string DisplayLabel,
    string LocatorKind,
    string LocatorSignature,
    string ValueType,
    string? AnchorConcept,
    int? RelativeOffset,
    string AntiSnapbackMethod,
    int SuccessCount,
    int FailureCount,
    string SourceOrigin,
    string VersionStatus,
    string LastVerifiedUtc);

public sealed record ExperienceReviewRow(long Id, string FingerprintSummary, string Concept, string Label,
    string LocatorKind, int SuccessCount, int FailureCount, string VersionStatus, bool HasSideEffect, string UpdatedUtc)
{
    public double Confidence => (SuccessCount + 1.0) / (SuccessCount + 3.0 * FailureCount + 2.0);
}

public sealed record PatchRiskAssessment(
    string MotifKey,
    string PatchStrategy,
    int SuccessCount,
    int FailureCount,
    bool HasSideEffectHistory,
    string? LastFailureReason,
    double ConfidenceScore);

public sealed record LabelCountItem(string Key, int Count, double Ratio);

public sealed record CurrentGameExperienceSummary(
    string FingerprintSummary,
    string EngineFamily,
    int ActiveFields,
    int StaleFields,
    int NeedsReverifyFields,
    int SideEffectPatches);

public sealed record LocalExperienceDiagnostics(
    bool DatabaseExists,
    string SchemaVersion,
    long FileSizeBytes,
    int CorruptBackupCount,
    int FingerprintCount,
    int TotalSessionCount,
    int TotalFieldExperiences,
    int ActiveFieldCount,
    int StaleFieldCount,
    int NeedsReverifyFieldCount,
    int TotalPatchOutcomes,
    int ConfirmedPatchCount,
    int SideEffectPatchCount,
    double AverageFieldConfidence,
    string? LatestActivityUtc,
    IReadOnlyList<LabelCountItem> ByLocatorKind,
    IReadOnlyList<LabelCountItem> ByEngineFamily,
    IReadOnlyList<LabelCountItem> ByTopConcepts,
    CurrentGameExperienceSummary? CurrentGame);

public sealed record MotifLocalOutcomeSummary(
    int TotalOutcomes,
    int ConfirmedCount,
    int SideEffectCount,
    int CurrentGameSideEffectCount);

public sealed record StructuralExperienceBoost(
    int ScoreDelta,
    string? PreferredLabel,
    string AntiSnapbackMethod,
    bool SameGameMatch,
    int SuccessCount,
    int FailureCount);

public sealed record FewShotMemoryExample(
    string OwnerToken,
    string FieldToken,
    string ValueType,
    string DisplayLabel,
    string ConceptKey,
    string AntiSnapbackMethod,
    int SuccessCount,
    int FailureCount,
    bool SameGameMatch);

/// <summary>
/// Local continuous-learning SQLite experience store (`%LocalAppData%\CheatL\experience-store.sqlite`).
/// Records only user-verified, reusable locators (strictly rejecting bare dynamic heap addresses),
/// invalidates fixed RVA entries automatically when a game updates, and penalizes harmful patches.
/// </summary>
public sealed class LocalExperienceStore
{
    public const string SchemaVersion = "experience_store/1";
    static readonly HashSet<string> AllowedLocatorKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "engine_field", "pointer_chain", "aob_hook", "struct_neighbor", "exact_scan_recipe", "vft_struct_fingerprint"
    };

    static readonly HashSet<string> ExportCategories = new(AllowedLocatorKinds, StringComparer.OrdinalIgnoreCase)
    {
        "unity_il2cpp", "unity_mono", "other", "godot", "godot3", "godot4", "unity", "mono", "il2cpp", "unreal", "ue4", "ue5", "native_x64", "generic",
        "health", "max_health", "energy", "mana", "currency", "cooldown", "resource", "level", "experience",
        "generic_scalar", "Int8", "Int16", "Int32", "Int64", "UInt8", "UInt16", "UInt32", "UInt64",
        "Float32", "Float64", "Bool", "none", "user_manual", "user_apply_confirmed", "user_lock_confirmed", "user_ineffective", "snapback_observed", "lock", "external_api_confirmed", "enemy_affected",
        "shared_function", "unknown", "nop_patch", "multiplier_hook", "pointer_capture_hook", "code_injection_hook"
    };

    static string Category(string value) =>
        ExportCategories.TryGetValue(value, out var canonical) ? canonical : "other";

    readonly string dbPath;
    static readonly object[] SchemaGates = Enumerable.Range(0, 32).Select(_ => new object()).ToArray();
    readonly object schemaGate;
    volatile bool schemaEnsured;
    volatile int maintainedDay;

    public LocalExperienceStore(string? explicitPath = null)
    {
        dbPath = string.IsNullOrWhiteSpace(explicitPath)
            ? Path.Combine(UserDataPaths.Root, "experience-store.sqlite")
            : Path.GetFullPath(explicitPath);
        schemaGate = SchemaGates[StringComparer.OrdinalIgnoreCase.GetHashCode(dbPath) & (SchemaGates.Length - 1)];
    }

    public string DatabasePath => dbPath;

    public static string ComputeFingerprintId(string moduleStem, uint peTimestamp, uint imageSize, string engineFamily)
    {
        string raw = $"{moduleStem.Trim().ToLowerInvariant()}|{peTimestamp}|{imageSize}|{engineFamily.Trim().ToLowerInvariant()}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public string TouchGameFingerprint(string moduleStem, uint peTimestamp, uint imageSize, string engineFamily)
    {
        string stem = Path.GetFileNameWithoutExtension(moduleStem).Trim().ToLowerInvariant();
        if (stem.Length == 0) stem = "unknown_module";
        string eng = string.IsNullOrWhiteSpace(engineFamily) ? "generic" : engineFamily.Trim().ToLowerInvariant();
        string fp = ComputeFingerprintId(stem, peTimestamp, imageSize, eng);
        string now = DateTimeOffset.UtcNow.ToString("O");

        using var conn = OpenInitialized();
        using var tx = conn.BeginTransaction();

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO game_fingerprints (fingerprint_id, module_stem, engine_family, pe_timestamp, image_size, first_seen_utc, last_seen_utc, session_count)
                VALUES ($fp, $stem, $eng, $ts, $sz, $now, $now, 1)
                ON CONFLICT(fingerprint_id) DO UPDATE SET
                    last_seen_utc = excluded.last_seen_utc,
                    session_count = game_fingerprints.session_count + 1;
                """;
            cmd.Parameters.AddWithValue("$fp", fp);
            cmd.Parameters.AddWithValue("$stem", stem);
            cmd.Parameters.AddWithValue("$eng", eng);
            cmd.Parameters.AddWithValue("$ts", (long)peTimestamp);
            cmd.Parameters.AddWithValue("$sz", (long)imageSize);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }

        // Automatically downgrade stale fixed-pointer records from older builds of the same module
        using (var stale = conn.CreateCommand())
        {
            stale.Transaction = tx;
            stale.CommandText = """
                UPDATE verified_field_experiences
                SET version_status = CASE
                    WHEN locator_kind = 'pointer_chain' THEN 'stale_version'
                    ELSE 'needs_reverify'
                END
                WHERE fingerprint_id IN (
                    SELECT fingerprint_id FROM game_fingerprints
                    WHERE module_stem = $stem AND fingerprint_id <> $fp
                ) AND version_status = 'exact_match';
                """;
            stale.Parameters.AddWithValue("$stem", stem);
            stale.Parameters.AddWithValue("$fp", fp);
            stale.ExecuteNonQuery();
        }

        tx.Commit();
        return fp;
    }

    public bool TryRecordVerifiedField(
        string fingerprintId,
        string engineFamily,
        string conceptKey,
        string displayLabel,
        string locatorKind,
        string locatorSignature,
        string valueType,
        string sourceOrigin,
        string? anchorConcept = null,
        int? relativeOffset = null,
        string antiSnapbackMethod = "none",
        bool succeeded = true)
    {
        // Strict anti-pollution guard: never persist bare dynamic heap addresses
        if (string.IsNullOrWhiteSpace(fingerprintId)
            || string.IsNullOrWhiteSpace(locatorSignature)
            || !AllowedLocatorKinds.Contains(locatorKind))
            return false;

        string eng = string.IsNullOrWhiteSpace(engineFamily) ? "generic" : engineFamily.Trim().ToLowerInvariant();
        string concept = string.IsNullOrWhiteSpace(conceptKey) ? "generic_scalar" : conceptKey.Trim().ToLowerInvariant();
        string now = DateTimeOffset.UtcNow.ToString("O");

        using var conn = OpenInitialized();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO verified_field_experiences (
                fingerprint_id, engine_family, concept_key, display_label, locator_kind,
                locator_signature, value_type, anchor_concept, relative_offset,
                anti_snapback_method, success_count, failure_count, source_origin,
                version_status, last_verified_utc
            )
            VALUES (
                $fp, $eng, $concept, $label, $kind,
                $sig, $vt, $anchor, $off,
                $snap, $succ, $fail, $orig,
                'exact_match', $now
            )
            ON CONFLICT(fingerprint_id, locator_kind, locator_signature) DO UPDATE SET
                display_label = excluded.display_label,
                concept_key = excluded.concept_key,
                anchor_concept = COALESCE(excluded.anchor_concept, verified_field_experiences.anchor_concept),
                relative_offset = COALESCE(excluded.relative_offset, verified_field_experiences.relative_offset),
                anti_snapback_method = excluded.anti_snapback_method,
                success_count = verified_field_experiences.success_count + $succ,
                failure_count = verified_field_experiences.failure_count + $fail,
                version_status = 'exact_match',
                last_verified_utc = MAX(verified_field_experiences.last_verified_utc, excluded.last_verified_utc)
            WHERE verified_field_experiences.engine_family = excluded.engine_family
              AND verified_field_experiences.value_type = excluded.value_type COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$fp", fingerprintId);
        cmd.Parameters.AddWithValue("$eng", eng);
        cmd.Parameters.AddWithValue("$concept", concept);
        cmd.Parameters.AddWithValue("$label", displayLabel.Trim());
        cmd.Parameters.AddWithValue("$kind", locatorKind.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$sig", locatorSignature.Trim());
        cmd.Parameters.AddWithValue("$vt", valueType.Trim());
        cmd.Parameters.AddWithValue("$anchor", (object?)anchorConcept?.Trim().ToLowerInvariant() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$off", relativeOffset.HasValue ? relativeOffset.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$snap", string.IsNullOrWhiteSpace(antiSnapbackMethod) ? "none" : antiSnapbackMethod.Trim());
        cmd.Parameters.AddWithValue("$succ", succeeded ? 1 : 0);
        cmd.Parameters.AddWithValue("$fail", succeeded ? 0 : 1);
        cmd.Parameters.AddWithValue("$orig", string.IsNullOrWhiteSpace(sourceOrigin) ? "user_manual" : sourceOrigin.Trim());
        cmd.Parameters.AddWithValue("$now", now);
        return cmd.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<VerifiedFieldExperience> QueryFieldExperiences(
        string fingerprintId, string? anchorConcept = null, bool includeStale = false, int limit = 32)
    {
        var list = new List<VerifiedFieldExperience>();
        try
        {
            using var conn = OpenExisting(SqliteOpenMode.ReadOnly);
            if (conn is null) return list;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT exp_id, fingerprint_id, engine_family, concept_key, display_label,
                       locator_kind, locator_signature, value_type, anchor_concept, relative_offset,
                       anti_snapback_method, success_count, failure_count, source_origin,
                       version_status, last_verified_utc
                FROM verified_field_experiences
                WHERE fingerprint_id = $fp
                  AND ($anchor IS NULL OR anchor_concept = $anchor)
                  AND ($incStale = 1 OR version_status = 'exact_match')
                ORDER BY (CAST(success_count AS REAL) + 1.0) / (success_count + 3.0 * failure_count + 2.0) DESC,
                         last_verified_utc DESC
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$fp", fingerprintId);
            cmd.Parameters.AddWithValue("$anchor", (object?)anchorConcept?.Trim().ToLowerInvariant() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$incStale", includeStale ? 1 : 0);
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 128));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new VerifiedFieldExperience(
                    r.GetInt64(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.GetString(4),
                    r.GetString(5),
                    r.GetString(6),
                    r.GetString(7),
                    r.IsDBNull(8) ? null : r.GetString(8),
                    r.IsDBNull(9) ? null : r.GetInt32(9),
                    r.GetString(10),
                    r.GetInt32(11),
                    r.GetInt32(12),
                    r.GetString(13),
                    r.GetString(14),
                    r.GetString(15)));
            }
        }
        catch (Exception ex) when (ex is SqliteException or InvalidCastException) { }
        return list;
    }

    /// <summary>
    /// Batch-loads structural experience boosts for `engine_field` records in a single read-only query,
    /// combining exact same-game matches (strongest) with same-engine cross-game matches (conservative).
    /// Keyed by normalized `"owner.field"` (lowercase). Never creates a missing database.
    /// </summary>
    public IReadOnlyDictionary<string, StructuralExperienceBoost> QueryStructuralBoostMap(
        string? fingerprintId,
        string engineFamily)
    {
        var map = new Dictionary<string, StructuralExperienceBoost>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(engineFamily)) return map;
        string eng = engineFamily.Trim().ToLowerInvariant();
        string fp = fingerprintId?.Trim() ?? "";
        try
        {
            using var conn = OpenExisting(SqliteOpenMode.ReadOnly);
            if (conn is null) return map;

            // 1. Cross-game structural consensus within the same engine family
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT lower(locator_signature),
                           SUM(success_count),
                           SUM(failure_count),
                           MAX(anti_snapback_method)
                    FROM verified_field_experiences
                    WHERE locator_kind = 'engine_field'
                      AND engine_family = $eng
                      AND version_status IN ('exact_match', 'needs_reverify')
                      AND ($fp = '' OR fingerprint_id <> $fp)
                    GROUP BY lower(locator_signature)
                    LIMIT 512;
                    """;
                cmd.Parameters.AddWithValue("$eng", eng);
                cmd.Parameters.AddWithValue("$fp", fp);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string sig = r.GetString(0).Trim();
                    if (!TrySplitStructuralSignature(sig, out _, out _)) continue;
                    int succ = r.GetInt32(1);
                    int fail = r.GetInt32(2);
                    string snap = r.IsDBNull(3) ? "none" : r.GetString(3);
                    int delta = ComputeCrossGameBoostDelta(succ, fail);
                    if (delta != 0)
                        map[sig] = new StructuralExperienceBoost(delta, null, snap, SameGameMatch: false, succ, fail);
                }
            }

            // 2. Exact same-game matches override cross-game entries and may supply a verified local label
            if (fp.Length > 0)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(locator_signature),
                           display_label,
                           anti_snapback_method,
                           success_count,
                           failure_count
                    FROM verified_field_experiences
                    WHERE locator_kind = 'engine_field'
                      AND fingerprint_id = $fp
                      AND version_status IN ('exact_match', 'needs_reverify')
                    LIMIT 256;
                    """;
                cmd.Parameters.AddWithValue("$fp", fp);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string sig = r.GetString(0).Trim();
                    if (!TrySplitStructuralSignature(sig, out _, out _)) continue;
                    string label = r.GetString(1).Trim();
                    string snap = r.GetString(2).Trim();
                    int succ = r.GetInt32(3);
                    int fail = r.GetInt32(4);
                    int delta = ComputeSameGameBoostDelta(succ, fail);
                    string? preferredLabel = succ > fail && LocalTrainerTranslator.IsTrainerLabel(label) ? label : null;
                    if (delta != 0 || preferredLabel != null)
                        map[sig] = new StructuralExperienceBoost(delta, preferredLabel, snap, SameGameMatch: true, succ, fail);
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or InvalidCastException or IOException or UnauthorizedAccessException) { }
        return map;
    }

    public StructuralExperienceBoost? QueryStructuralFieldBoost(
        string? fingerprintId,
        string engineFamily,
        string ownerToken,
        string fieldToken)
    {
        if (string.IsNullOrWhiteSpace(ownerToken) || string.IsNullOrWhiteSpace(fieldToken))
            return null;
        string key = $"{ownerToken.Trim().ToLowerInvariant()}.{fieldToken.Trim().ToLowerInvariant()}";
        return QueryStructuralBoostMap(fingerprintId, engineFamily).GetValueOrDefault(key);
    }

    /// <summary>
    /// Retrieves compact, desensitized verified field experiences (same-game first, then same-engine
    /// token-matched / high-confidence) for RAG Few-Shot injection into local 3B/7B and future online models.
    /// </summary>
    public IReadOnlyList<FewShotMemoryExample> QueryFewShotExamples(
        string? fingerprintId,
        string engineFamily,
        IReadOnlyCollection<string>? candidateTokens = null,
        int maxItems = 5)
    {
        int cap = Math.Clamp(maxItems, 1, 8);
        var collected = new List<(FewShotMemoryExample Item, int Priority)>();
        if (string.IsNullOrWhiteSpace(engineFamily)) return Array.Empty<FewShotMemoryExample>();
        string eng = engineFamily.Trim().ToLowerInvariant();
        string fp = fingerprintId?.Trim() ?? "";
        var tokenSet = candidateTokens is { Count: > 0 }
            ? new HashSet<string>(candidateTokens.Where(static t => !string.IsNullOrWhiteSpace(t)).Select(static t => t.Trim().ToLowerInvariant()), StringComparer.OrdinalIgnoreCase)
            : null;
        try
        {
            using var conn = OpenExisting(SqliteOpenMode.ReadOnly);
            if (conn is null) return Array.Empty<FewShotMemoryExample>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT fingerprint_id, concept_key, display_label, locator_signature, value_type,
                       anti_snapback_method, success_count, failure_count
                FROM verified_field_experiences
                WHERE locator_kind = 'engine_field'
                  AND version_status IN ('exact_match', 'needs_reverify')
                  AND (fingerprint_id = $fp OR engine_family = $eng)
                ORDER BY CASE WHEN $fp <> '' AND fingerprint_id = $fp THEN 0 ELSE 1 END,
                         (CAST(success_count AS REAL) + 1.0) / (success_count + 3.0 * failure_count + 2.0) DESC,
                         last_verified_utc DESC
                LIMIT 64;
                """;
            cmd.Parameters.AddWithValue("$fp", fp);
            cmd.Parameters.AddWithValue("$eng", eng);
            using var r = cmd.ExecuteReader();
            var seenSig = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (r.Read())
            {
                string rowFp = r.GetString(0);
                string concept = r.GetString(1).Trim();
                string label = r.GetString(2).Trim();
                string sig = r.GetString(3).Trim();
                string vtype = r.GetString(4).Trim();
                string snap = r.GetString(5).Trim();
                int succ = r.GetInt32(6);
                int fail = r.GetInt32(7);
                if (!TrySplitStructuralSignature(sig, out string owner, out string field)) continue;
                string normSig = $"{owner}.{field}";
                if (!seenSig.Add(normSig)) continue;
                bool sameGame = fp.Length > 0 && string.Equals(rowFp, fp, StringComparison.Ordinal);
                bool tokenHit = tokenSet != null && (tokenSet.Contains(field) || tokenSet.Contains(owner));
                int prio = (sameGame ? 100 : 0) + (tokenHit ? 40 : 0) + Math.Min(20, succ * 4) + (fail > succ ? 10 : 0);
                collected.Add((new FewShotMemoryExample(owner, field, vtype, label, concept, snap, succ, fail, sameGame), prio));
            }
        }
        catch (Exception ex) when (ex is SqliteException or InvalidCastException or IOException or UnauthorizedAccessException) { }
        return collected
            .OrderByDescending(static x => x.Priority)
            .Take(cap)
            .Select(static x => x.Item)
            .ToArray();
    }

    internal static bool TrySplitStructuralSignature(string signature, out string owner, out string field)
    {
        owner = "";
        field = "";
        if (string.IsNullOrWhiteSpace(signature) || signature.Length > 140) return false;
        int dot = signature.IndexOf('.');
        if (dot <= 0 || dot + 1 >= signature.Length || signature.IndexOf('.', dot + 1) >= 0) return false;
        string left = signature[..dot].Trim().ToLowerInvariant();
        string right = signature[(dot + 1)..].Trim().ToLowerInvariant();
        if (!LocalTrainerTranslator.IsSymbol(left) || !LocalTrainerTranslator.IsSymbol(right)) return false;
        owner = left;
        field = right;
        return true;
    }

    static int ComputeSameGameBoostDelta(int succ, int fail)
    {
        if (succ > fail)
            return Math.Clamp(10 + succ * 4 - fail * 4, 8, 24);
        if (fail > succ)
            return -Math.Clamp(10 + fail * 4 - succ * 2, 8, 18);
        return 0;
    }

    static int ComputeCrossGameBoostDelta(int succ, int fail)
    {
        if (succ >= 1 && succ > fail)
            return Math.Clamp(4 + succ * 2 - fail * 2, 4, 12);
        if (fail >= 2 && fail > succ)
            return -Math.Clamp(6 + fail * 2 - succ, 6, 12);
        return 0;
    }

    // The two tables have independent positive IDs. Negative review IDs identify individual outcome rows.
    public IReadOnlyList<ExperienceReviewRow> ListAllExperiences(string? filterStatus = null, int limit = 200) =>
        ListAllExperiences(filterStatus, limit, 0, null, null);

    public IReadOnlyList<ExperienceReviewRow> ListAllExperiences(string? filterStatus, int limit, int offset) =>
        ListAllExperiences(filterStatus, limit, offset, null, null);

    public IReadOnlyList<ExperienceReviewRow> ListAllExperiences(
        string? filterStatus, int limit, int offset, string? searchKeyword, string? onlyFingerprintId)
    {
        if (filterStatus is not (null or "all" or "exact_match" or "stale_version" or "needs_reverify" or "side_effect"))
            throw new ArgumentOutOfRangeException(nameof(filterStatus));
        var result = new List<ExperienceReviewRow>();
        if (limit <= 0) return result;
        int safeLimit = Math.Clamp(limit, 1, 2000);
        using var conn = OpenExisting(SqliteOpenMode.ReadOnly);
        if (conn is null) return result;
        string kw = string.IsNullOrWhiteSpace(searchKeyword) ? "" : searchKeyword.Trim();
        string fpFilter = string.IsNullOrWhiteSpace(onlyFingerprintId) ? "" : onlyFingerprintId.Trim();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH entries(id, fp, concept, label, locator, successes, failures, status, side_effect, updated) AS (
                SELECT exp_id, fingerprint_id, concept_key, display_label, locator_kind, success_count,
                       failure_count, version_status, 0, last_verified_utc FROM verified_field_experiences
                UNION ALL
                SELECT -patch_id, fingerprint_id, motif_key, '', patch_strategy, effect_confirmed,
                       1 - effect_confirmed, 'outcome', (shared_func_observed <> 0 OR effect_confirmed = 0),
                       recorded_utc FROM verified_patch_outcomes
            )
            SELECT id, substr(fp, 1, 12), concept, label, locator, successes, failures, status, side_effect, updated
            FROM entries
            WHERE ($filter = 'all' OR status = $filter OR ($filter = 'side_effect' AND side_effect <> 0))
              AND ($fpFilter = '' OR fp = $fpFilter)
              AND ($kw = '' OR lower(concept) LIKE $kwLike OR lower(label) LIKE $kwLike OR lower(locator) LIKE $kwLike)
            ORDER BY updated DESC, id DESC LIMIT $limit OFFSET $offset;
            """;
        cmd.Parameters.AddWithValue("$filter", filterStatus ?? "all");
        cmd.Parameters.AddWithValue("$fpFilter", fpFilter);
        cmd.Parameters.AddWithValue("$kw", kw);
        cmd.Parameters.AddWithValue("$kwLike", $"%{kw.ToLowerInvariant()}%");
        cmd.Parameters.AddWithValue("$limit", safeLimit);
        cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetInt32(5), r.GetInt32(6), r.GetString(7), r.GetBoolean(8), r.GetString(9)));
        return result;
    }

    /// <summary>
    /// Strictly read-only aggregate diagnostics. Never creates a missing database or triggers recovery writes.
    /// </summary>
    public LocalExperienceDiagnostics GetDiagnosticsSummary(string? currentFingerprintId = null)
    {
        int corruptBackups = CountCorruptBackups();
        if (!File.Exists(dbPath))
        {
            return new LocalExperienceDiagnostics(
                false, "", 0, corruptBackups, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.0, null,
                Array.Empty<LabelCountItem>(), Array.Empty<LabelCountItem>(), Array.Empty<LabelCountItem>(), null);
        }

        long fileBytes = new FileInfo(dbPath).Length;
        try
        {
            using var conn = OpenExisting(SqliteOpenMode.ReadOnly);
            if (conn is null)
            {
                return new LocalExperienceDiagnostics(
                    false, "", fileBytes, corruptBackups, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.0, null,
                    Array.Empty<LabelCountItem>(), Array.Empty<LabelCountItem>(), Array.Empty<LabelCountItem>(), null);
            }

            string schema = SchemaVersion;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT value FROM store_metadata WHERE key = 'schema_version' LIMIT 1;";
                if (cmd.ExecuteScalar() is string s && !string.IsNullOrWhiteSpace(s)) schema = s;
            }

            int fpCount = 0, totalSessions = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(session_count), 0) FROM game_fingerprints;";
                using var r = cmd.ExecuteReader();
                if (r.Read()) { fpCount = r.GetInt32(0); totalSessions = r.GetInt32(1); }
            }

            int totalFields = 0, activeFields = 0, staleFields = 0, reverifyFields = 0;
            double avgConf = 0.0;
            string? latestFieldUtc = null;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT COUNT(*),
                           COALESCE(SUM(CASE WHEN version_status = 'exact_match' THEN 1 ELSE 0 END), 0),
                           COALESCE(SUM(CASE WHEN version_status = 'stale_version' THEN 1 ELSE 0 END), 0),
                           COALESCE(SUM(CASE WHEN version_status = 'needs_reverify' THEN 1 ELSE 0 END), 0),
                           COALESCE(AVG((CAST(success_count AS REAL) + 1.0) / (success_count + 3.0 * failure_count + 2.0)), 0.0),
                           MAX(last_verified_utc)
                    FROM verified_field_experiences;
                    """;
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    totalFields = r.GetInt32(0);
                    activeFields = r.GetInt32(1);
                    staleFields = r.GetInt32(2);
                    reverifyFields = r.GetInt32(3);
                    avgConf = r.GetDouble(4);
                    latestFieldUtc = r.IsDBNull(5) ? null : r.GetString(5);
                }
            }

            int totalPatches = 0, confirmedPatches = 0, sideEffectPatches = 0;
            string? latestPatchUtc = null;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT COUNT(*),
                           COALESCE(SUM(CASE WHEN effect_confirmed <> 0 THEN 1 ELSE 0 END), 0),
                           COALESCE(SUM(CASE WHEN shared_func_observed <> 0 OR effect_confirmed = 0 THEN 1 ELSE 0 END), 0),
                           MAX(recorded_utc)
                    FROM verified_patch_outcomes;
                    """;
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    totalPatches = r.GetInt32(0);
                    confirmedPatches = r.GetInt32(1);
                    sideEffectPatches = r.GetInt32(2);
                    latestPatchUtc = r.IsDBNull(3) ? null : r.GetString(3);
                }
            }

            string? latestUtc = (latestFieldUtc, latestPatchUtc) switch
            {
                (null, var p) => p,
                (var f, null) => f,
                (var f, var p) => string.CompareOrdinal(f, p) >= 0 ? f : p
            };

            var byLocator = ReadGroupedCounts(conn,
                "SELECT locator_kind, COUNT(*) FROM verified_field_experiences GROUP BY locator_kind ORDER BY COUNT(*) DESC LIMIT 8;",
                totalFields);
            var byEngine = ReadGroupedCounts(conn,
                "SELECT engine_family, COUNT(*) FROM verified_field_experiences GROUP BY engine_family ORDER BY COUNT(*) DESC LIMIT 8;",
                totalFields);
            var byConcept = ReadGroupedCounts(conn,
                "SELECT concept_key, COUNT(*) FROM verified_field_experiences GROUP BY concept_key ORDER BY COUNT(*) DESC LIMIT 8;",
                totalFields);

            CurrentGameExperienceSummary? currentGame = null;
            if (!string.IsNullOrWhiteSpace(currentFingerprintId))
            {
                string fp = currentFingerprintId.Trim();
                string eng = "generic";
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT engine_family FROM game_fingerprints WHERE fingerprint_id = $fp LIMIT 1;";
                    cmd.Parameters.AddWithValue("$fp", fp);
                    if (cmd.ExecuteScalar() is string e && !string.IsNullOrWhiteSpace(e)) eng = e;
                }
                int cgActive = 0, cgStale = 0, cgReverify = 0, cgSide = 0;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT COALESCE(SUM(CASE WHEN version_status = 'exact_match' THEN 1 ELSE 0 END), 0),
                               COALESCE(SUM(CASE WHEN version_status = 'stale_version' THEN 1 ELSE 0 END), 0),
                               COALESCE(SUM(CASE WHEN version_status = 'needs_reverify' THEN 1 ELSE 0 END), 0)
                        FROM verified_field_experiences WHERE fingerprint_id = $fp;
                        """;
                    cmd.Parameters.AddWithValue("$fp", fp);
                    using var r = cmd.ExecuteReader();
                    if (r.Read()) { cgActive = r.GetInt32(0); cgStale = r.GetInt32(1); cgReverify = r.GetInt32(2); }
                }
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT COALESCE(SUM(CASE WHEN shared_func_observed <> 0 OR effect_confirmed = 0 THEN 1 ELSE 0 END), 0)
                        FROM verified_patch_outcomes WHERE fingerprint_id = $fp;
                        """;
                    cmd.Parameters.AddWithValue("$fp", fp);
                    cgSide = Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
                }
                currentGame = new CurrentGameExperienceSummary(
                    fp.Length > 12 ? fp[..12] : fp, eng, cgActive, cgStale, cgReverify, cgSide);
            }

            return new LocalExperienceDiagnostics(
                true, schema, fileBytes, corruptBackups, fpCount, totalSessions,
                totalFields, activeFields, staleFields, reverifyFields,
                totalPatches, confirmedPatches, sideEffectPatches,
                Math.Round(avgConf, 4), latestUtc, byLocator, byEngine, byConcept, currentGame);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidCastException)
        {
            return new LocalExperienceDiagnostics(
                false, "", fileBytes, corruptBackups, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.0, null,
                Array.Empty<LabelCountItem>(), Array.Empty<LabelCountItem>(), Array.Empty<LabelCountItem>(), null);
        }
    }

    public MotifLocalOutcomeSummary GetPatchOutcomeSummaryForMotif(string motifKey, string? currentFingerprintId = null)
    {
        if (string.IsNullOrWhiteSpace(motifKey)) return new(0, 0, 0, 0);
        try
        {
            using var conn = OpenExisting(SqliteOpenMode.ReadOnly);
            if (conn is null) return new(0, 0, 0, 0);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*),
                       COALESCE(SUM(CASE WHEN effect_confirmed <> 0 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN shared_func_observed <> 0 OR effect_confirmed = 0 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN $fp <> '' AND fingerprint_id = $fp AND (shared_func_observed <> 0 OR effect_confirmed = 0) THEN 1 ELSE 0 END), 0)
                FROM verified_patch_outcomes
                WHERE motif_key = $motif;
                """;
            cmd.Parameters.AddWithValue("$motif", motifKey.Trim());
            cmd.Parameters.AddWithValue("$fp", currentFingerprintId?.Trim() ?? "");
            using var r = cmd.ExecuteReader();
            return r.Read() ? new(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3)) : new(0, 0, 0, 0);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new(0, 0, 0, 0);
        }
    }

    /// <summary>
    /// Builds a strictly desensitized plain-text summary containing only aggregate counts,
    /// whitelisted categories, schema/index versions, and runtime hit rates (never paths,
    /// game names, locator signatures, or free-form labels).
    /// </summary>
    public static string BuildRedactedDiagnosticsText(
        LocalExperienceDiagnostics exp,
        DecisionIndexDiagnostics? idx,
        DecisionLayerTelemetrySnapshot? telemetry)
    {
        static string SafeCat(string key) => ExportCategories.Contains(key) ? key : "other";
        var sb = new StringBuilder();
        sb.AppendLine("[TTC Decision & Experience Diagnostics (Redacted)]");
        sb.AppendLine($"LocalExperience: exists={exp.DatabaseExists}, schema={(string.IsNullOrEmpty(exp.SchemaVersion) ? "none" : exp.SchemaVersion)}, bytes={exp.FileSizeBytes}, corrupt_backups={exp.CorruptBackupCount}");
        sb.AppendLine($"  fingerprints={exp.FingerprintCount}, sessions={exp.TotalSessionCount}, fields={exp.TotalFieldExperiences} (active={exp.ActiveFieldCount}, reverify={exp.NeedsReverifyFieldCount}, stale={exp.StaleFieldCount}), avg_conf={exp.AverageFieldConfidence:P1}");
        sb.AppendLine($"  patch_outcomes={exp.TotalPatchOutcomes} (confirmed={exp.ConfirmedPatchCount}, side_effect={exp.SideEffectPatchCount})");
        if (exp.ByLocatorKind.Count > 0)
            sb.AppendLine("  locators=" + string.Join(", ", exp.ByLocatorKind.Select(x => $"{SafeCat(x.Key)}:{x.Count}")));
        if (exp.ByEngineFamily.Count > 0)
            sb.AppendLine("  engines=" + string.Join(", ", exp.ByEngineFamily.Select(x => $"{SafeCat(x.Key)}:{x.Count}")));
        if (idx is not null)
        {
            sb.AppendLine($"DecisionIndex: exists={idx.FileExists}, validated={idx.IsValidated}, reason={(string.IsNullOrEmpty(idx.FailureReason) ? "ok" : idx.FailureReason)}, bytes={idx.FileSizeBytes}");
            if (idx.IsValidated && idx.Metadata is { } m)
            {
                sb.AppendLine($"  catalog={m.CatalogVersion}, built={idx.BuiltUtc}, zero_game_names={m.ZeroGameNamesVerified}, min_games={idx.MinDistinctGames}, source_rows={idx.SourceTotalRows}");
                sb.AppendLine($"  rules: motifs={m.OpcodeMotifCount} (high_risk={idx.HighRiskMotifCount}), struct_cooc={m.StructCooccurrenceCount}, discovery_priors={m.DiscoveryPriorCount}");
            }
            sb.AppendLine($"L0Prior: exists={idx.L0PriorExists}, bytes={idx.L0PriorBytes}, tables={idx.L0PriorTableCount}");
        }
        if (telemetry is not null)
        {
            sb.AppendLine($"SessionTelemetry: total_queries={telemetry.TotalQueries}, total_hits={telemetry.TotalHits} ({telemetry.OverallHitRate:P1}), exp={telemetry.ExperienceHits}/{telemetry.ExperienceQueries}, motif={telemetry.MotifHits}/{telemetry.MotifQueries}, neighbor={telemetry.NeighborHits}/{telemetry.NeighborQueries}, discovery={telemetry.DiscoveryHits}/{telemetry.DiscoveryQueries}, high_risk_warnings={telemetry.HighRiskWarningsShown}");
        }
        return sb.ToString().TrimEnd();
    }

    int CountCorruptBackups()
    {
        try
        {
            string? dir = Path.GetDirectoryName(dbPath);
            string name = Path.GetFileName(dbPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
            return Directory.GetFiles(dir, name + ".corrupt.*").Length;
        }
        catch { return 0; }
    }

    static IReadOnlyList<LabelCountItem> ReadGroupedCounts(SqliteConnection conn, string sql, int total)
    {
        var list = new List<LabelCountItem>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            int count = r.GetInt32(1);
            list.Add(new LabelCountItem(r.GetString(0), count, total > 0 ? (double)count / total : 0.0));
        }
        return list;
    }

    public bool DeleteExperienceById(long id)
    {
        if (id is 0 or long.MinValue) return false;
        using var conn = OpenExisting(SqliteOpenMode.ReadWrite);
        if (conn is null) return false;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = id > 0
            ? "DELETE FROM verified_field_experiences WHERE exp_id = $id"
            : "DELETE FROM verified_patch_outcomes WHERE patch_id = $id";
        cmd.Parameters.AddWithValue("$id", Math.Abs(id));
        return cmd.ExecuteNonQuery() == 1;
    }

    public int PurgeStaleExperiences()
    {
        using var conn = OpenExisting(SqliteOpenMode.ReadWrite);
        if (conn is null) return 0;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM verified_field_experiences WHERE version_status = 'stale_version'";
        return cmd.ExecuteNonQuery();
    }

    // Review must never create a database, migrate it or invoke recovery on a locked or damaged file.
    SqliteConnection? OpenExisting(SqliteOpenMode mode)
    {
        if (!File.Exists(dbPath)) return null;
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = dbPath, Mode = mode, Pooling = false, DefaultTimeout = 3 }.ToString());
        try
        {
            conn.Open();
            using var pragma = conn.CreateCommand();
            pragma.CommandText = mode == SqliteOpenMode.ReadOnly
                ? "PRAGMA busy_timeout=3000; PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;"
                : "PRAGMA busy_timeout=3000; PRAGMA trusted_schema=OFF;";
            pragma.ExecuteNonQuery();
            return conn;
        }
        catch { conn.Dispose(); throw; }
    }

    public void RecordPatchOutcome(
        string fingerprintId,
        string motifKey,
        string patchStrategy,
        bool effectConfirmed,
        bool sharedFuncObserved = false,
        string? failureReason = null)
    {
        if (string.IsNullOrWhiteSpace(fingerprintId) || string.IsNullOrWhiteSpace(motifKey)) return;
        string now = DateTimeOffset.UtcNow.ToString("O");
        using var conn = OpenInitialized();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO verified_patch_outcomes (
                fingerprint_id, motif_key, patch_strategy, shared_func_observed,
                effect_confirmed, failure_reason, recorded_utc
            )
            VALUES ($fp, $motif, $strat, $shared, $ok, $reason, $now);
            """;
        cmd.Parameters.AddWithValue("$fp", fingerprintId);
        cmd.Parameters.AddWithValue("$motif", motifKey.Trim());
        cmd.Parameters.AddWithValue("$strat", patchStrategy.Trim());
        cmd.Parameters.AddWithValue("$shared", sharedFuncObserved ? 1 : 0);
        cmd.Parameters.AddWithValue("$ok", effectConfirmed ? 1 : 0);
        cmd.Parameters.AddWithValue("$reason", (object?)failureReason?.Trim() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
    }

    public PatchRiskAssessment? GetPatchRiskAssessment(string fingerprintId, string motifKey, string patchStrategy)
    {
        try
        {
            using var conn = OpenExisting(SqliteOpenMode.ReadOnly);
            if (conn is null) return null;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                    SUM(CASE WHEN effect_confirmed = 1 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN effect_confirmed = 0 THEN 1 ELSE 0 END),
                    MAX(shared_func_observed),
                    (SELECT failure_reason FROM verified_patch_outcomes
                     WHERE fingerprint_id = $fp AND motif_key = $motif AND patch_strategy = $strat AND effect_confirmed = 0
                     ORDER BY patch_id DESC LIMIT 1)
                FROM verified_patch_outcomes
                WHERE fingerprint_id = $fp AND motif_key = $motif AND patch_strategy = $strat;
                """;
            cmd.Parameters.AddWithValue("$fp", fingerprintId);
            cmd.Parameters.AddWithValue("$motif", motifKey.Trim());
            cmd.Parameters.AddWithValue("$strat", patchStrategy.Trim());
            using var r = cmd.ExecuteReader();
            if (!r.Read() || r.IsDBNull(0)) return null;
            int succ = r.GetInt32(0);
            int fail = r.IsDBNull(1) ? 0 : r.GetInt32(1);
            bool shared = !r.IsDBNull(2) && r.GetInt32(2) != 0;
            string? lastFail = r.IsDBNull(3) ? null : r.GetString(3);
            double score = (succ + 1.0) / (succ + 3.0 * fail + 2.0);
            return new PatchRiskAssessment(motifKey, patchStrategy, succ, fail, fail > 0 || shared, lastFail, Math.Round(score, 4));
        }
        catch (Exception ex) when (ex is SqliteException or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>
    /// Exports strictly desensitized cross-game experience records (stripping module names,
    /// fingerprints, and display labels) for optional next-generation SFT/DPO fine-tuning.
    /// </summary>
    public int ExportDesensitizedFeedbackJsonl(string outputPath) => ExportFeedback(outputPath, reviewExport: false);

    public int ExportDesensitizedJsonl(string outputPath) => ExportFeedback(outputPath, reviewExport: true);

    // Serialize the entire snapshot-to-rename interval so a late writer cannot publish an older read.
    static readonly object[] ExportLocks = Enumerable.Range(0, 32).Select(_ => new object()).ToArray();

    int ExportFeedback(string outputPath, bool reviewExport)
    {
        int hash = StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFullPath(outputPath));
        lock (ExportLocks[hash & (ExportLocks.Length - 1)])
            return ExportSnapshot(outputPath, reviewExport);
    }

    int ExportSnapshot(string outputPath, bool reviewExport)
    {
        string destination = Path.GetFullPath(outputPath);
        if (string.Equals(destination, Path.GetFullPath(dbPath), StringComparison.OrdinalIgnoreCase)
            || new[] { "-wal", "-shm", "-journal" }.Any(s => string.Equals(destination, dbPath + s, StringComparison.OrdinalIgnoreCase))
            || !string.Equals(Path.GetExtension(destination), ".jsonl", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a JSONL output file distinct from the database.", nameof(outputPath));
        using var conn = OpenExisting(SqliteOpenMode.ReadOnly);
        string? directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Expected a file path inside a directory.", nameof(outputPath));
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".jsonl.tmp");
        try
        {
            int count;
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                count = conn is null ? 0 : WriteFeedback(conn, writer, reviewExport);
            File.Move(temp, destination, overwrite: true);
            return count;
        }
        finally { File.Delete(temp); }
    }

    static int WriteFeedback(SqliteConnection conn, TextWriter writer, bool reviewExport)
    {
        // Apply exactly the same vocabulary to both export modes. reviewExport only affects selection.
        int count = 0;
        using var tx = conn.BeginTransaction(deferred: true);

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT engine_family, concept_key, locator_kind, value_type,
                       anchor_concept, relative_offset, anti_snapback_method,
                       success_count, failure_count, source_origin
                FROM verified_field_experiences
                WHERE $includeFailures = 1 OR success_count > 0
                ORDER BY exp_id;
                """;
            cmd.Parameters.AddWithValue("$includeFailures", reviewExport ? 1 : 0);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var obj = new
                {
                    kind = "field_experience",
                    engine_family = Category(r.GetString(0)),
                    concept_key = Category(r.GetString(1)),
                    locator_kind = Category(r.GetString(2)),
                    value_type = Category(r.GetString(3)),
                    anchor_concept = r.IsDBNull(4) ? null : Category(r.GetString(4)),
                    relative_offset = r.IsDBNull(5) ? (int?)null : r.GetInt32(5),
                    anti_snapback_method = Category(r.GetString(6)),
                    success_count = r.GetInt32(7),
                    failure_count = r.GetInt32(8),
                    source_origin = Category(r.GetString(9))
                };
                writer.WriteLine(JsonSerializer.Serialize(obj));
                count++;
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT NULL, patch_strategy, shared_func_observed, effect_confirmed, failure_reason
                FROM verified_patch_outcomes ORDER BY patch_id;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var obj = new
                {
                    kind = "patch_outcome",
                    motif_key = (string?)null,
                    patch_strategy = Category(r.GetString(1)),
                    shared_func_observed = r.GetInt32(2) != 0,
                    effect_confirmed = r.GetInt32(3) != 0,
                    failure_reason = r.IsDBNull(4) ? null : Category(r.GetString(4))
                };
                writer.WriteLine(JsonSerializer.Serialize(obj));
                count++;
            }
        }

        tx.Commit();
        return count;
    }

    // Imported observations are review data, never trusted local evidence or prompt material.
    // Accept only the complete canonical shapes emitted above, without identifiers or free text.
    static (string Bucket, int Success, int Failure) ParseObservation(string line)
    {
        static InvalidDataException Bad() => new("Invalid anonymous experience.");
        using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 2, AllowDuplicateProperties = false });
        var root = doc.RootElement;
        JsonElement Get(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var item)
            ? item : throw Bad();
        string? Token(string name, bool optional = false)
        {
            var value = Get(name);
            if (optional && value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not string key ||
                !ExportCategories.TryGetValue(key, out string? canonical)) throw Bad();
            return canonical;
        }
        int Number(string name) => Get(name) is { ValueKind: JsonValueKind.Number } e &&
            e.TryGetInt32(out int n) ? n : throw Bad();
        bool Flag(string name) => Get(name).ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false, _ => throw Bad()
        };

        if (Get("kind").ValueKind != JsonValueKind.String) throw Bad();
        int keys = root.EnumerateObject().Count();
        switch (Get("kind").GetString())
        {
            case "field_experience" when keys == 11:
                int good = Number("success_count"), bad = Number("failure_count");
                if (good < 0 || bad < 0 || (long)good + bad is < 1 or > 1_000_000) throw Bad();
                int? offset = Get("relative_offset").ValueKind == JsonValueKind.Null ? null : Number("relative_offset");
                return (JsonSerializer.Serialize(new
                {
                    kind = "field_experience", engine_family = Token("engine_family"), concept_key = Token("concept_key"),
                    locator_kind = Token("locator_kind"), value_type = Token("value_type"),
                    anchor_concept = Token("anchor_concept", true), relative_offset = offset,
                    anti_snapback_method = Token("anti_snapback_method"), source_origin = Token("source_origin")
                }), good, bad);
            case "patch_outcome" when keys == 6:
                if (Get("motif_key").ValueKind != JsonValueKind.Null) throw Bad();
                bool confirmed = Flag("effect_confirmed");
                return (JsonSerializer.Serialize(new
                {
                    kind = "patch_outcome", patch_strategy = Token("patch_strategy"),
                    shared_func_observed = Flag("shared_func_observed"), failure_reason = Token("failure_reason", true)
                }), confirmed ? 1 : 0, confirmed ? 0 : 1);
            default: throw Bad();
        }
    }

    /// <summary>Returns changed anonymous categories. Replay never inflates their support.</summary>
    public int ImportDesensitizedJsonl(string inputPath)
    {
        if (!string.Equals(Path.GetExtension(inputPath), ".jsonl", StringComparison.OrdinalIgnoreCase)
            || File.GetAttributes(inputPath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Expected a regular JSONL file.");
        using var file = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > 4 * 1024 * 1024) throw new InvalidDataException("Experience file too large.");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true), false);
        var rows = new Dictionary<string, (int Good,int Bad)>(StringComparer.Ordinal);
        int lines = 0;
        try
        {
            while (reader.ReadLine() is string line)
            {
                if (++lines > 10_000 || line.Length > 2048) throw new InvalidDataException("Experience limit.");
                var (key, good, bad) = ParseObservation(line);
                var prev = rows.GetValueOrDefault(key);
                rows[key] = (Math.Max(prev.Good, good), Math.Max(prev.Bad, bad));
            }
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            throw new InvalidDataException("Malformed anonymous experience.");
        }
        if (rows.Count == 0) return 0;
        using var conn = OpenInitialized();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS imported_feedback (
                category_json TEXT PRIMARY KEY, success_count INTEGER NOT NULL, failure_count INTEGER NOT NULL
            ) WITHOUT ROWID;
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            INSERT INTO imported_feedback VALUES ($key,$good,$bad)
            ON CONFLICT(category_json) DO UPDATE SET
                success_count = MAX(success_count, excluded.success_count),
                failure_count = MAX(failure_count, excluded.failure_count)
            WHERE success_count < excluded.success_count OR failure_count < excluded.failure_count;
            """;
        var keyParam = cmd.Parameters.Add("$key", SqliteType.Text);
        var goodParam = cmd.Parameters.Add("$good", SqliteType.Integer);
        var badParam = cmd.Parameters.Add("$bad", SqliteType.Integer);
        int changed = 0;
        foreach (var (key, counts) in rows)
        {
            keyParam.Value = key;
            goodParam.Value = counts.Good;
            badParam.Value = counts.Bad;
            changed += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return changed;
    }

    static bool HasValidSqliteHeader(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 100) return false;
            Span<byte> hdr = stackalloc byte[16];
            return fs.Read(hdr) == 16 && hdr.SequenceEqual("SQLite format 3\0"u8);
        }
        catch
        {
            return false;
        }
    }

    SqliteConnection OpenInitialized()
    {
        if (schemaEnsured && maintainedDay == DateOnly.FromDateTime(DateTime.UtcNow).DayNumber && HasValidSqliteHeader(dbPath))
        {
            SqliteConnection? fastConn = null;
            try
            {
                fastConn = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false,
                    DefaultTimeout = 3
                }.ToString());
                fastConn.Open();
                using var pragma = fastConn.CreateCommand();
                pragma.CommandText = "PRAGMA busy_timeout=3000; PRAGMA trusted_schema=OFF;";
                pragma.ExecuteNonQuery();
                pragma.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('store_metadata','game_fingerprints','verified_field_experiences')";
                if (pragma.ExecuteScalar() is 3L) return fastConn;
                fastConn.Dispose();
                schemaEnsured = false;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
            {
                fastConn?.Dispose();
                schemaEnsured = false;
            }
            catch
            {
                fastConn?.Dispose();
                throw;
            }
        }

        lock (schemaGate)
        {
            string? dir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            try
            {
                var conn = OpenAndEnsureSchema();
                schemaEnsured = true;
                return conn;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26) // SQLITE_CORRUPT or SQLITE_NOTADB only; never wipe on SQLITE_BUSY/LOCKED
            {
                schemaEnsured = false;
                // Backup the whole family. Never delete or attach a stale journal to the new database.
                string backup = $"{dbPath}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.{Guid.NewGuid():N}";
                var moved = new Stack<string>();
                try
                {
                    foreach (var suffix in new[] { "-wal", "-shm", "-journal", "" })
                    {
                        if (suffix.Length != 0 && !File.Exists(dbPath + suffix)) continue;
                        File.Move(dbPath + suffix, backup + suffix);
                        moved.Push(suffix);
                    }
                }
                catch
                {
                    foreach (var suffix in moved) File.Move(backup + suffix, dbPath + suffix);
                    throw;
                }
                var recovered = OpenAndEnsureSchema();
                schemaEnsured = true;
                return recovered;
            }
        }
    }

    SqliteConnection OpenAndEnsureSchema()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 3
        }.ToString();
        var conn = new SqliteConnection(cs);
        try
        {
            conn.Open();
            using (var timeoutCmd = conn.CreateCommand())
            {
                timeoutCmd.CommandText = "PRAGMA busy_timeout=3000; PRAGMA trusted_schema=OFF;";
                timeoutCmd.ExecuteNonQuery();
            }
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;

                CREATE TABLE IF NOT EXISTS store_metadata (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS game_fingerprints (
                    fingerprint_id TEXT PRIMARY KEY,
                    module_stem TEXT NOT NULL,
                    engine_family TEXT NOT NULL,
                    pe_timestamp INTEGER NOT NULL,
                    image_size INTEGER NOT NULL,
                    first_seen_utc TEXT NOT NULL,
                    last_seen_utc TEXT NOT NULL,
                    session_count INTEGER NOT NULL DEFAULT 1
                );
                CREATE INDEX IF NOT EXISTS idx_fp_module ON game_fingerprints(module_stem);

                CREATE TABLE IF NOT EXISTS verified_field_experiences (
                    exp_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    fingerprint_id TEXT NOT NULL,
                    engine_family TEXT NOT NULL,
                    concept_key TEXT NOT NULL,
                    display_label TEXT NOT NULL,
                    locator_kind TEXT NOT NULL,
                    locator_signature TEXT NOT NULL,
                    value_type TEXT NOT NULL,
                    anchor_concept TEXT,
                    relative_offset INTEGER,
                    anti_snapback_method TEXT NOT NULL DEFAULT 'none',
                    success_count INTEGER NOT NULL DEFAULT 1,
                    failure_count INTEGER NOT NULL DEFAULT 0,
                    source_origin TEXT NOT NULL,
                    version_status TEXT NOT NULL DEFAULT 'exact_match',
                    last_verified_utc TEXT NOT NULL,
                    UNIQUE(fingerprint_id, locator_kind, locator_signature)
                );
                CREATE INDEX IF NOT EXISTS idx_vfe_fp ON verified_field_experiences(fingerprint_id, version_status);

                CREATE TABLE IF NOT EXISTS verified_patch_outcomes (
                    patch_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    fingerprint_id TEXT NOT NULL,
                    motif_key TEXT NOT NULL,
                    patch_strategy TEXT NOT NULL,
                    shared_func_observed INTEGER NOT NULL DEFAULT 0,
                    effect_confirmed INTEGER NOT NULL DEFAULT 1,
                    failure_reason TEXT,
                    recorded_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_vpo_lookup ON verified_patch_outcomes(fingerprint_id, motif_key, patch_strategy);

                INSERT OR IGNORE INTO store_metadata(key, value) VALUES ('schema_version', 'experience_store/1');
                """;
            cmd.ExecuteNonQuery();
            // Quarantine unsupported single positives before removing them. Preserve failures and
            // confirmed observations. An explicit re-verification starts a new age window.
            var today = DateTime.UtcNow;
            using var tx = conn.BeginTransaction();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE verified_field_experiences SET version_status = 'stale_version'
                 WHERE success_count = 1 AND failure_count = 0 AND version_status <> 'stale_version'
                   AND anti_snapback_method NOT IN ('user_ineffective','snapback_observed')
                   AND julianday(last_verified_utc) <= julianday($now) - 90;
                DELETE FROM verified_field_experiences
                 WHERE success_count = 1 AND failure_count = 0 AND version_status = 'stale_version'
                   AND anti_snapback_method NOT IN ('user_ineffective','snapback_observed')
                   AND julianday(last_verified_utc) <= julianday($now) - 180;
                """;
            cmd.Parameters.AddWithValue("$now", today.ToString("O"));
            cmd.ExecuteNonQuery();
            tx.Commit();
            maintainedDay = DateOnly.FromDateTime(today).DayNumber;
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }
}
