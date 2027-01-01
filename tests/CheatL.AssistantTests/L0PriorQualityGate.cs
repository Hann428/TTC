using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CheatL.Assistant;
using CheatL.Core;
using Microsoft.Data.Sqlite;
using SQLitePCL;

internal sealed record L0AuditCheck(string Name, bool Passed, object Evidence);
internal sealed record L0AuditReport(string? CatalogSha256, string? PolicySha256, IReadOnlyList<L0AuditCheck> Checks)
{
    public string Schema => "cheatl.l0_audit/1";
    public bool Passed => Checks.Count == 8 && Checks.All(check => check.Passed);
}

internal static class L0PriorQualityGate
{
    const long MaximumFileBytes = 150_000_000;
    const int MaximumColumns = 48, MaximumRows = 250_000, MaximumTextLength = 32_768, MaximumAuditMilliseconds = 12_000;
    const int MaximumUnsupportedRatioPercent = 5;
    const string Components = "prior_component_field_semantics", Strategies = "prior_modification_strategies";
    static readonly string[] StrategyColumns = ["engine_family", "sub_genre", "trigger_pattern", "strategy_kind", "target_root_hint",
        "target_token_pattern", "target_type_hint", "action_hint", "priority_weight", "material_count", "note_zh"];
    static readonly HashSet<string> CatalogTables = new(StringComparer.Ordinal)
    {
        "build_metadata", "concept_key_map", Components, "prior_engine_concept_patterns", "prior_engine_topology",
        "prior_genre_concept_priority", "prior_genre_fingerprints", Strategies, "prior_storage_patterns", "prior_symbol_clues"
    };

    // Optional v3.9 data tables carry static observations. Their shapes and contents remain
    // subject to the same whole-file, row, text, time, title and protected-source checks.
    static readonly Dictionary<string, string> StaticTables = new(StringComparer.Ordinal)
    {
        ["prior_component_cooccurrence"] = "owner_scope,left_field,right_field,declared_support,menu_support,material_count",
        ["prior_unity_field_observations"] = "owner_scope,field_token,concept_id,declared_support,menu_support,material_count",
        ["prior_material_engine_annotations"] = "material_sha256,engine_family,channel_count",
        ["prior_label_observations"] = "label,field_token,concept_id,occurrences",
        ["prior_static_strategy_facets"] = "strategy_kind,facet,value,cluster_count",
        ["prior_static_pattern_evidence"] = "pattern_id,material_count,title_count,lua_sources,aa_sources,pointer_sources,structure_sources",
        ["prior_native_class_roles"] = "class_token,concept_id,role_tier,zh_label,is_slg_or_party_array,is_scaffold_or_noise,recommended_contract,material_count",
        ["prior_native_struct_layouts"] = "layout_signature,concept_id,role_tier,zh_label,is_slg_or_party_array,is_scaffold_or_noise,recommended_contract,material_count",
        ["prior_discovery_playbooks"] = "archetype_code,archetype_zh,target_engine_class,storage_width_hint,discovery_method,anti_snapback_method,recommended_contract,is_slg_multi_unit,source_count,source_set_sha256,reverse_steps_zh",
        ["prior_noise_signatures"] = "signature_token,archetype_code,archetype_zh,source_count,source_set_sha256",
        ["prior_native_field_lexicon"] = "field_token,zh_label,role_tier,value_kind,is_noise,material_count,evidence_digest"
    };

    internal static int RunCommand(string[] args)
    {
        if (args.Length is not (2 or 4) || args[0] != "--audit-l0" || (args.Length == 4 && args[2] != "--policy"))
        {
            Console.Error.WriteLine("用法：--audit-l0 <本机 SQLite 路径> [--policy <本机审计策略 JSON 路径>]");
            return 2;
        }
        string? policyPath = args.Length == 4 ? args[3] : Environment.GetEnvironmentVariable("CHEATL_L0_AUDIT_POLICY_PATH");
        L0AuditReport report;
        try
        {
            if (string.IsNullOrWhiteSpace(policyPath)) throw new InvalidDataException("missing_required_protection_policy");
            report = Audit(args[1], L0AuditPolicy.Load(policyPath));
        }
        catch (Exception error) when (ExpectedInputError(error))
        {
            report = Failure(null, null, "policy", error);
        }
        TextWriter summary = Console.Error;
        summary.WriteLine($"L0 质检 {(report.Passed ? "PASS" : "FAIL")}。有效硬门禁 {report.Checks.Count(check => check.Passed)}/8。");
        foreach (var check in report.Checks)
            summary.WriteLine($"{(check.Passed ? "PASS" : "FAIL")} {check.Name}");
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerOptions.Web) { WriteIndented = true }));
        return report.Passed ? 0 : 1;
    }

    internal static L0AuditReport Audit(string path, L0AuditPolicy policy)
    {
        string? hash = null;
        try
        {
            string local = CheckLocalFile(path);
            if (HasSidecar(local)) return new(null, policy.Sha256, [new("single_file_integrity", false, "active_sidecar")]);
            using var file = File.Open(local, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > MaximumFileBytes) throw new InvalidDataException("catalog_size_outside_contract");
            hash = Convert.ToHexStringLower(SHA256.HashData(file));
            var budget = Stopwatch.StartNew();
            using var db = OpenReadOnly(local, budget);
            var tableNames = ListCatalogTables(db);
            using (var integrity = db.CreateCommand())
            {
                integrity.CommandText = "PRAGMA integrity_check(1)";
                if (integrity.ExecuteScalar() is not "ok")
                    return new(hash, policy.Sha256, [new("single_file_integrity", false, "sqlite_integrity_check_failed")]);
            }

            var facts = ScanData(db, policy, tableNames, budget);
            // Measure the shipped acceptance path, including constraints and SQLite type conversions.
            var snapshot = new L0PriorStore(local).GetRankingSnapshot();
            var rejectedReasons = MeasureStrategies(facts.StrategyRows, snapshot.ModificationStrategies);
            var positives = PositiveHoldout(snapshot);
            var negatives = NegativeHoldout(snapshot, facts.Engines, facts.Owners);
            if (budget.ElapsedMilliseconds > MaximumAuditMilliseconds)
                throw new InvalidDataException("audit_time_limit");
            file.Position = 0;
            bool unchanged = Convert.ToHexStringLower(SHA256.HashData(file)) == hash && !HasSidecar(local);
            return new(hash, policy.Sha256,
            [
                new("real_loading_contract", snapshot.Status == L0PriorStatus.Available && snapshot.Extensions.Count >= 6
                    && facts.StrategyRows.Count > 0 && rejectedReasons.Count == 0 &&
                    snapshot.ModificationStrategies.Count == facts.StrategyRows.Count, new
                    {
                        status = snapshot.Status.ToString(), snapshot.Reason, extensions = snapshot.Extensions.Count,
                        strategyRows = facts.StrategyRows.Count, accepted = snapshot.ModificationStrategies.Count,
                        rejected = rejectedReasons.Values.Sum(), rejectedReasons
                    }),
                new("canonical_field_tokens", facts.FieldRows > 0 && facts.InvalidTokens == 0,
                    new { rows = facts.FieldRows, rejected = facts.InvalidTokens, withUnderscore = facts.UnderscoreTokens }),
                new("registered_owner_classes", facts.FieldRows > 0 && facts.InvalidOwners == 0,
                    new { rows = facts.FieldRows, rejected = facts.InvalidOwners }),
                new("zero_evidence_and_combinations", facts.FieldRows > 0
                    && 100L * facts.ZeroEvidence <= (long)MaximumUnsupportedRatioPercent * facts.FieldRows
                    && facts.InvalidSupportCounts == 0 && facts.SuspiciousZeroEvidence == 0 && facts.ZeroSupportStrategies == 0, new
                    {
                        rows = facts.FieldRows, zeroEvidence = facts.ZeroEvidence, capPercent = MaximumUnsupportedRatioPercent,
                        zeroEvidencePercent = facts.FieldRows == 0 ? 0 : Math.Round(100.0 * facts.ZeroEvidence / facts.FieldRows, 2),
                        invalidSupportCounts = facts.InvalidSupportCounts, suspiciousCombinations = facts.SuspiciousCombinations,
                        suspiciousZeroEvidence = facts.SuspiciousZeroEvidence,
                        zeroSupportStrategyRows = facts.ZeroSupportStrategies,
                        otherTables = facts.Support.ToDictionary(pair => pair.Key, pair => new { pair.Value.Rows, pair.Value.Zero })
                    }),
                new("title_and_protection_leakage", facts.TitleRows == 0 && facts.ProtectedRows == 0,
                    new { tables = facts.TableCount, rows = facts.TotalRows, titleDefinitions = policy.ProtectedTitles.Length,
                        protectedKeys = policy.ProtectedKeys.Length, titleRows = facts.TitleRows, protectedRows = facts.ProtectedRows }),
                new("fixed_positive_holdout", positives.All(row => row.Missing.Length == 0), positives),
                new("fixed_noise_holdout", negatives.Hits.Length == 0, negatives),
                new("single_file_integrity", unchanged, new { integrityCheck = "ok", unchanged, sidecarsAbsent = !HasSidecar(local) })
            ]);
        }
        catch (Exception error) when (ExpectedInputError(error))
        {
            return Failure(hash, policy.Sha256, "catalog_read", error);
        }
    }

    static bool ExpectedInputError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException
        or InvalidOperationException or InvalidDataException or SqliteException or JsonException or NotSupportedException;

    static L0AuditReport Failure(string? hash, string? policyHash, string check, Exception error) =>
        new(hash, policyHash, [new(check, false, error is InvalidDataException ? error.Message :
            error is SqliteException sqlite ? $"sqlite_error_{sqlite.SqliteErrorCode}" : error.GetType().Name)]);

    internal static string CheckLocalFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("path_not_local_absolute");
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full)!;
        if (new DriveInfo(root).DriveType is DriveType.Network || full.AsSpan(root.Length).Contains(':'))
            throw new InvalidDataException("path_not_local_file");
        string current = root;
        foreach (string part in full[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("path_has_reparse_point");
        }
        if ((File.GetAttributes(full) & FileAttributes.Directory) != 0)
            throw new InvalidDataException("path_is_directory");
        return full;
    }

    static bool IsV5OrHigher(string? tag) =>
        tag is { Length: >= 3 } && tag[0] == 'v'
        && Version.TryParse(tag.AsSpan(1), out var parsed) && parsed.Major >= 5;

    static bool HasSidecar(string path) => new[] { "-wal", "-shm", "-journal" }.Any(suffix => Path.Exists(path + suffix));

    static SqliteConnection OpenReadOnly(string path, Stopwatch budget)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(path).AbsoluteUri + "?mode=ro&immutable=1",
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());
        try
        {
            db.Open();
            var handle = db.Handle ?? throw new InvalidDataException("sqlite_handle_unavailable");
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_LENGTH, 1_048_576);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_SQL_LENGTH, 65_536);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_VDBE_OP, 65_536);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_EXPR_DEPTH, 64);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_ATTACHED, 0);
            raw.sqlite3_progress_handler(handle, 2_048, static state =>
                ((Stopwatch)state).ElapsedMilliseconds > MaximumAuditMilliseconds ? 1 : 0, budget);
            using var setup = db.CreateCommand();
            setup.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON; PRAGMA temp_store=MEMORY";
            setup.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    sealed class DataFacts
    {
        public int TableCount, TotalRows, FieldRows, InvalidTokens, UnderscoreTokens, InvalidOwners, ZeroEvidence, InvalidSupportCounts,
            SuspiciousCombinations, SuspiciousZeroEvidence, ZeroSupportStrategies, TitleRows, ProtectedRows;
        public List<L0ModificationStrategy?> StrategyRows { get; } = [];
        public HashSet<string> Owners { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Engines { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (int Rows, int Zero)> Support { get; } = new(StringComparer.Ordinal);
    }

    static List<string> ListCatalogTables(SqliteConnection db)
    {
        using var schema = db.CreateCommand();
        schema.CommandText = """
            SELECT name,type,ncol FROM pragma_table_list WHERE "schema" = 'main'
            AND name NOT LIKE 'sqlite\_%' ESCAPE '\' ORDER BY name LIMIT $bound
            """;
        schema.Parameters.AddWithValue("$bound", CatalogTables.Count + StaticTables.Count + 1);
        var tableNames = new List<string>();
        using (var list = schema.ExecuteReader())
        {
            while (list.Read())
            {
                string name = list.GetString(0);
                if (list.GetString(1) != "table" || list.GetInt32(2) is <= 0 or > MaximumColumns
                    || !(CatalogTables.Contains(name) || StaticTables.ContainsKey(name)))
                    throw new InvalidDataException("sqlite_schema_outside_audit_bounds");
                tableNames.Add(name);
            }
        }
        using var columns = db.CreateCommand();
        columns.CommandText = "SELECT count(*) FROM pragma_table_xinfo($name, 'main') WHERE hidden <> 0";
        var nameParameter = columns.Parameters.AddWithValue("$name", "");
        foreach (string name in tableNames)
        {
            nameParameter.Value = name;
            if (columns.ExecuteScalar() is not 0L)
                throw new InvalidDataException("sqlite_generated_or_hidden_columns");
            if (StaticTables.TryGetValue(name, out string? expected))
            {
                using var shape = db.CreateCommand();
                shape.CommandText = "SELECT name FROM pragma_table_info($name, 'main') ORDER BY cid";
                shape.Parameters.AddWithValue("$name", name);
                var actual = new List<string>();
                using var reader = shape.ExecuteReader();
                while (reader.Read()) actual.Add(reader.GetString(0));
                if (!actual.SequenceEqual(expected.Split(','), StringComparer.Ordinal))
                    throw new InvalidDataException("static_evidence_column_mismatch");
            }
        }
        int extra = tableNames.Count(StaticTables.ContainsKey);
        using var version = db.CreateCommand();
        version.CommandText = "SELECT value FROM build_metadata WHERE key='prior_release'";
        string? tag = version.ExecuteScalar() as string;
        bool isV5 = IsV5OrHigher(tag);
        bool hasStaticFacets = isV5 || tag is "v4.2" or "v4.3" or "v4.4" or "v4.5" or "v4.6" or "v4.7" or "v4.8" or "v4.9" or "v4.9.4.1";
        bool hasNativePriors = tag is "v4.4";
        bool hasV45Playbooks = isV5 || tag is "v4.5" or "v4.6" or "v4.7" or "v4.8" or "v4.9" or "v4.9.4.1";
        bool hasV46Lexicon = isV5 || tag is "v4.6" or "v4.7" or "v4.8" or "v4.9" or "v4.9.4.1";
        bool facets = tableNames.Contains("prior_static_strategy_facets");
        bool nativeRoles = tableNames.Contains("prior_native_class_roles");
        bool nativeLayouts = tableNames.Contains("prior_native_struct_layouts");
        bool playbooks = tableNames.Contains("prior_discovery_playbooks");
        bool noiseSigs = tableNames.Contains("prior_noise_signatures");
        bool lexicon = tableNames.Contains("prior_native_field_lexicon");
        int expectedTables = StaticTables.Count - (hasStaticFacets ? 0 : 1) - (hasNativePriors ? 0 : 2) - (hasV45Playbooks ? 0 : 2) - (hasV46Lexicon ? 0 : 1);
        if (facets != hasStaticFacets || nativeRoles != hasNativePriors || nativeLayouts != hasNativePriors
            || playbooks != hasV45Playbooks || noiseSigs != hasV45Playbooks || lexicon != hasV46Lexicon
            || (extra > 0 || isV5 || tag is "v3.9" or "v4.0" or "v4.1" or "v4.2" or "v4.3" or "v4.4" or "v4.5" or "v4.6" or "v4.7" or "v4.8" or "v4.9" or "v4.9.4.1") && extra != expectedTables)
            throw new InvalidDataException("incomplete_static_evidence_tables");
        return tableNames;
    }

    static DataFacts ScanData(SqliteConnection db, L0AuditPolicy policy, IReadOnlyList<string> tableNames, Stopwatch budget)
    {
        using var release = db.CreateCommand();
        release.CommandText = "SELECT value FROM build_metadata WHERE key='prior_release'";
        string? relTag = release.ExecuteScalar() as string;
        bool multilingualFields = IsV5OrHigher(relTag)
            || relTag is "v4.1" or "v4.2" or "v4.3" or "v4.4" or "v4.5" or "v4.6" or "v4.7" or "v4.8" or "v4.9" or "v4.9.4.1";
        var facts = new DataFacts { TableCount = tableNames.Count };
        foreach (string table in tableNames)
        {
            using var query = db.CreateCommand();
            query.CommandText = $"SELECT * FROM main.\"{table}\"";
            using var rows = query.ExecuteReader();
            var columns = Enumerable.Range(0, rows.FieldCount).ToDictionary(rows.GetName, index => index, StringComparer.Ordinal);
            int total = 0, zero = 0;
            int sample = columns.GetValueOrDefault("sample_count", columns.GetValueOrDefault("hit_count", -1));
            int material = columns.GetValueOrDefault("material_count", -1);
            bool checkComponents = table == Components;
            bool checkStrategies = table == Strategies;
            if (checkComponents && !(new[] { "engine_family", "owner_class_token", "field_token", "hit_count", "material_count" }).All(columns.ContainsKey))
                throw new InvalidDataException("component_columns_missing");
            if (checkStrategies && !StrategyColumns.All(columns.ContainsKey))
                throw new InvalidDataException("strategy_columns_missing");
            while (rows.Read())
            {
                if (++facts.TotalRows > MaximumRows) throw new InvalidDataException("audit_row_limit");
                if (budget.ElapsedMilliseconds > MaximumAuditMilliseconds) throw new InvalidDataException("audit_time_limit");
                var values = new object[rows.FieldCount];
                rows.GetValues(values);
                if (StaticTables.ContainsKey(table) && !ValidStaticObservation(table, values))
                    throw new InvalidDataException("static_evidence_invalid_row");
                bool titleMatch = false, hashMatch = false;
                foreach (object cell in values)
                {
                    if (cell is byte[]) throw new InvalidDataException("audit_blob_outside_contract");
                    if (cell is not string text) continue;
                    if (text.Length > MaximumTextLength) throw new InvalidDataException("audit_text_length_limit");
                    hashMatch |= policy.ProtectedKeys.Any(key => text.Contains(key, StringComparison.OrdinalIgnoreCase));
                    string titleKey = L0AuditPolicy.TitleKey(text);
                    titleMatch |= policy.ProtectedTitles.Any(title => titleKey.Contains(title, StringComparison.Ordinal));
                }
                if (titleMatch) facts.TitleRows++;
                if (hashMatch) facts.ProtectedRows++;
                bool supportTracked = sample >= 0 && material >= 0;
                bool supportValid = supportTracked && values[sample] is long and >= 0L && values[material] is long and >= 0L;
                if (supportTracked && !supportValid) facts.InvalidSupportCounts++;
                bool unsupported = supportValid && values[sample] is 0L && values[material] is 0L;
                total++;
                if (unsupported) zero++;
                if (checkComponents)
                {
                    string field = values[columns["field_token"]] as string ?? "";
                    string owner = values[columns["owner_class_token"]] as string ?? "";
                    string engine = values[columns["engine_family"]] as string ?? "";
                    facts.FieldRows++;
                    if (field.Contains('_')) facts.UnderscoreTokens++;
                    if (!(multilingualFields ? L0LexicalField.IsCanonical(field) : IsCanonicalField(field))) facts.InvalidTokens++;
                    if (!L0PriorQualityVocabulary.IsOfficialOwner(engine, owner)) facts.InvalidOwners++;
                    if (owner.Length > 0 && owner != "*") facts.Owners.Add(owner);
                    if (engine.Length > 0 && engine != "*") facts.Engines.Add(engine);
                    if (unsupported) facts.ZeroEvidence++;
                    if (L0PriorQualityVocabulary.IsSuspiciousCombination(field))
                    {
                        facts.SuspiciousCombinations++;
                        if (unsupported) facts.SuspiciousZeroEvidence++;
                    }
                }
                if (checkStrategies)
                {
                    if (material < 0 || values[material] is not long support || support <= 0) facts.ZeroSupportStrategies++;
                    facts.StrategyRows.Add(BindStrategy(StrategyColumns.Select(column => values[columns[column]]).ToArray()));
                }
            }
            if (!checkComponents && sample >= 0 && material >= 0) facts.Support.Add(table, (total, zero));
        }
        return facts;
    }

    static bool ValidStaticObservation(string table, object[] v)
    {
        static bool Digest(object x) => x is string { Length: 64 } s && s.All(char.IsAsciiHexDigitLower);
        static bool Token(object x) => x is string { Length: >= 1 and <= 64 } s
            && char.IsAsciiLetterLower(s[0]) && s.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_');
        static bool Concept(object x) => x is string { Length: 6 } s && s.StartsWith("M-", StringComparison.Ordinal)
            && s.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;
        static bool Support(object a, object b, object total) => a is long x and >= 0 && b is long y and >= 0
            && total is long n and > 0 && x <= n && y <= n && n - x <= y;
        return table switch
        {
            "prior_static_strategy_facets" => Token(v[0]) && v[3] is long and > 0 && (v[1] switch
            {
                "source_kind" => v[2] is "aa" or "lua",
                "observed_pattern" => v[2] is "none" or "nop_instruction" or "register_pin" or "value_scale" or "branch_bypass" or "timer_rewrite",
                "reported_contract" => v[2] is "observe_only" or "apply_only" or "apply_and_lock" or "lock_only",
                "concept_hint" => Concept(v[2]),
                "classification_zh" => v[2] is string { Length: >= 1 and <= 60 } name && name.All(c => char.IsLetterOrDigit(c) || " ·（）()/_-".Contains(c)),
                _ => false
            }),
            "prior_component_cooccurrence" => Token(v[0]) && Token(v[1]) && Token(v[2])
                && string.CompareOrdinal((string)v[1], (string)v[2]) < 0 && Support(v[3], v[4], v[5]),
            "prior_unity_field_observations" => Token(v[0]) && Token(v[1]) && Concept(v[2]) && Support(v[3], v[4], v[5]),
            "prior_material_engine_annotations" => Digest(v[0]) && v[1] is "unity" or "unreal" or "godot" or "rpgmaker" or "gamemaker"
                && v[2] is long and > 0,
            "prior_label_observations" => v[0] is string { Length: >= 1 and <= 96 } label
                && !label.Any(char.IsControl) && Token(v[1]) && Concept(v[2]) && v[3] is long and > 0,
            "prior_static_pattern_evidence" => Token(v[0]) && v[1] is long total and > 0 &&
                v.Skip(2).All(x => x is long count && count >= 0 && count <= total) &&
                v.Skip(3).Any(x => x is long and > 0),
            "prior_native_class_roles" => v[0] is string { Length: >= 3 and <= 48 } cls
                && cls.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
                && Token(v[1]) && Token(v[2])
                && v[3] is string { Length: >= 1 and <= 36 } zh && !zh.Any(char.IsControl)
                && v[4] is long slg and (0 or 1) && v[5] is long noise and (0 or 1)
                && v[6] is "observe_only" or "apply_only" or "apply_and_lock" or "lock_only"
                && v[7] is long mc and >= 2,
            "prior_native_struct_layouts" => v[0] is string { Length: >= 8 and <= 256 } sig
                && sig.All(c => char.IsAsciiLetterOrDigit(c) || "+:;".Contains(c))
                && Token(v[1]) && Token(v[2])
                && v[3] is string { Length: >= 1 and <= 36 } zh2 && !zh2.Any(char.IsControl)
                && v[4] is long slg2 and (0 or 1) && v[5] is long noise2 and (0 or 1)
                && v[6] is "observe_only" or "apply_only" or "apply_and_lock" or "lock_only"
                && v[7] is long mc2 and >= 3,
            "prior_discovery_playbooks" => Token(v[0])
                && v[1] is string { Length: >= 1 and <= 48 } pzh && !pzh.Any(char.IsControl)
                && v[2] is "native_x86" or "native_x64" or "unity" or "unreal" or "godot" or "generic"
                && v[3] is "Byte" or "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Mixed" or "CodePatch"
                && v[4] is "exact_scan" or "grouped_scan" or "pointer_chain" or "veh_write_break" or "aob_code_patch" or "rtti_vtable" or "save_xref" or "engine_reflection"
                && v[5] is "none" or "nop_instruction" or "branch_bypass" or "register_pin" or "timer_rewrite" or "value_scale" or "veh_guard"
                && v[6] is "observe_only" or "apply_only" or "apply_and_lock" or "lock_only"
                && v[7] is long pslg and (0 or 1)
                && v[8] is long psc and >= 3
                && Digest(v[9])
                && v[10] is string psteps && psteps.Length <= 80 && !psteps.Any(char.IsControl),
            "prior_noise_signatures" => v[0] is string { Length: >= 2 and <= 64 } ntok && !ntok.Any(char.IsControl)
                && Token(v[1])
                && v[2] is string { Length: >= 1 and <= 48 } nzh && !nzh.Any(char.IsControl)
                && v[3] is long nsc and >= 5
                && Digest(v[4]),
            "prior_native_field_lexicon" => v[0] is string { Length: >= 2 and <= 48 } ltok
                && ltok.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
                && v[1] is string { Length: >= 1 and <= 28 } lzh && !lzh.Any(char.IsControl)
                && v[2] is "core_stat" or "resource" or "economy" or "growth" or "combat" or "movement" or "equipment" or "tuning" or "flag" or "noise"
                && v[3] is "current" or "max" or "tuning" or "unresolved"
                && v[4] is long lnoise and (0 or 1)
                && v[5] is long lmc and >= 2
                && Digest(v[6]),
            _ => false
        };
    }

    static bool IsCanonicalField(string field) => field.Length is >= 1 and <= 64 && char.IsAsciiLetterLower(field[0])
        && field.All(char.IsAsciiLetterOrDigit) && EngineFieldNames.Normalize(field) == field;

    static L0ModificationStrategy? BindStrategy(object[] cells) => cells is
        [string engine, string genre, string trigger, string kind, string root, string token, string type, string action,
            long or double, long count, string note]
        ? new(engine, genre, trigger, kind, root, token, type, action,
            cells[8] is long weight ? weight : (double)cells[8], count, note)
        : null;

    static Dictionary<string, int> MeasureStrategies(IReadOnlyList<L0ModificationStrategy?> rawRows, IReadOnlyList<L0ModificationStrategy> accepted)
    {
        var remaining = accepted.GroupBy(row => row).ToDictionary(group => group.Key, group => group.Count());
        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rawRows)
        {
            string? reason = row is null ? "sqlite_type_contract" : null;
            if (row is not null)
            {
                if (remaining.GetValueOrDefault(row) > 0) remaining[row]--;
                else reason = row.TargetTokenPattern.Length > 80 ? "target_token_pattern_exceeds_runtime_limit" :
                    "not_accepted_by_L0PriorStore";
            }
            if (reason is not null) reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
        }
        return reasons;
    }

    sealed record PositiveResult(string Engine, int Total, int Matched, string[] Missing);
    static PositiveResult[] PositiveHoldout(L0RankingSnapshot snapshot) =>
        L0PriorQualityVocabulary.Suites.Select(suite =>
        {
            string[] missing = suite.Positives.Where(query =>
                snapshot.MatchComponent(suite.Engine, L0PriorQualityVocabulary.UnknownOwner, EngineFieldNames.GameplayToken(query))
                    is null or { RoleTier: "noise" }).ToArray();
            return new PositiveResult(suite.Engine, suite.Positives.Length, suite.Positives.Length - missing.Length, missing);
        }).ToArray();

    sealed record NoiseResult(int Words, int MatchCalls, string[] Hits);
    static NoiseResult NegativeHoldout(L0RankingSnapshot snapshot, HashSet<string> observedEngines, HashSet<string> observedOwners)
    {
        // Include every scope that can hide a noise hit, even when the owner gate already
        // rejected its label. An unknown owner also exercises the wildcard-only fallback.
        var owners = observedOwners.Append(L0PriorQualityVocabulary.UnknownOwner).Order(StringComparer.Ordinal).ToArray();
        string[] engines = [.. observedEngines.Concat(L0PriorQualityVocabulary.Suites.Select(suite => suite.Engine))
            .Append(L0PriorQualityVocabulary.UnknownEngine).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        if ((long)engines.Length * owners.Length > 65_536) throw new InvalidDataException("audit_scope_limit");
        var hits = new HashSet<string>(StringComparer.Ordinal);
        foreach (string engine in engines)
            foreach (string owner in owners)
                foreach (string noise in L0PriorQualityVocabulary.Noise)
                    if (snapshot.MatchComponent(engine, owner, noise) != null) hits.Add(noise);
        return new(L0PriorQualityVocabulary.Noise.Length, checked(engines.Length * owners.Length * L0PriorQualityVocabulary.Noise.Length),
            hits.Order(StringComparer.Ordinal).ToArray());
    }
}
