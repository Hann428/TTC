using Microsoft.Data.Sqlite;

namespace CheatL.Assistant;

public sealed record L0GenrePriority(string SubGenre, string ConceptId, int PriorityRank, double Weight,
    string TypicalUnit, double? TypicalMin, double? TypicalMax, long SampleCount, long MaterialCount);

public sealed record L0GenreFingerprint(string SubGenre, string Token, string TokenKind, double Weight,
    long MaterialCount);

public sealed record L0ComponentSemantics(string EngineFamily, string OwnerClassToken, string FieldToken,
    string ConceptId, string ZhLabel, string RoleTier, double Confidence, long HitCount, long MaterialCount)
{
    public string Kind { get; init; } = "unresolved";
}

public sealed record L0EngineTopology(string EngineFamily, string NodeToken, string RoleKind, int DrillDepthHint,
    double PriorityBoost, bool IsNoise, bool IsCombatEntity, long MaterialCount);

public sealed record L0StoragePattern(string EngineFamily, string PatternId, string LivePattern,
    string SupersededBasePattern, string FidelityTier, double ScoreDelta, string NoteZh);

// Static advisory metadata. A strategy never establishes ownership, a storage binding, or permission.
public sealed record L0ModificationStrategy(string EngineFamily, string SubGenre, string TriggerPattern,
    string StrategyKind, string TargetRootHint, string TargetTokenPattern, string TargetTypeHint,
    string ActionHint, double PriorityWeight, long MaterialCount, string NoteZh);

public sealed partial class L0PriorStore
{
    const int MaxRankingRowsPerTable = 32_768;
    readonly object rankingLoadLock = new();
    L0RankingSnapshot? rankingSnapshot;
    CatalogStamp? rankingStamp;

    public L0RankingSnapshot GetRankingSnapshot()
    {
        if (Volatile.Read(ref rankingSnapshot) is { } snapshot) return snapshot;
        lock (rankingLoadLock)
            return rankingSnapshot ?? PublishRankingSnapshot(ReadStamp());
    }

    public L0RankingSnapshot RefreshRankingSnapshot()
    {
        lock (rankingLoadLock)
        {
            var stamp = ReadStamp();
            return rankingSnapshot is { } snapshot && stamp == rankingStamp ? snapshot : PublishRankingSnapshot(stamp);
        }
    }

    CatalogStamp ReadStamp()
    {
        try
        {
            string? error = CheckCatalogPath(out string path, out long length, out DateTime lastWriteUtc);
            return new(path, length, lastWriteUtc, error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return new("", 0, default, "catalog_unreadable");
        }
    }

    L0RankingSnapshot PublishRankingSnapshot(CatalogStamp stamp)
    {
        var snapshot = stamp.Error is { } error ? L0RankingSnapshot.Unavailable(error) : LoadRankingSnapshot(stamp.Path);
        if (stamp.Error is null && ReadStamp() != stamp)
        {
            rankingStamp = null;
            snapshot = L0RankingSnapshot.Unavailable("catalog_changed_during_load");
        }
        else
            rankingStamp = stamp.Error is not null || snapshot.Status == L0PriorStatus.Available ? stamp : null;
        Volatile.Write(ref rankingSnapshot, snapshot);
        return snapshot;
    }

    readonly record struct CatalogStamp(string Path, long Size, DateTime LastWriteUtc, string? Error);

    L0RankingSnapshot LoadRankingSnapshot(string path)
    {
        try
        {
            using var connection = OpenCatalog(path);
            if (!HasCatalogTables(connection)) return L0RankingSnapshot.Unavailable("catalog_tables_missing");
            if (!ValidMetadata(connection)) return L0RankingSnapshot.Unavailable("catalog_metadata_outside_contract");
            string catalogVersion = ReadCatalogVersion(connection);
            bool typed = L0RankingSnapshot.SupportsTypedMetadata(catalogVersion);

            var patterns = ReadRankingRows<(string, L0PriorPattern)>(connection, "prior_engine_concept_patterns",
                "engine_family, genre_hint, concept_id, sample_count, material_count",
                "material_count DESC, sample_count DESC, concept_id",
                values => ValidEngine(values[0]) && IsToken(values[1]) && IsConcept(values[2])
                    && Positive(values, 3) && Positive(values, 4)
                        ? (values[0], new L0PriorPattern(values[2], Label(values[2]), values[1],
                            Integer(values, 3), Integer(values, 4))) : ((string, L0PriorPattern)?)null);
            var symbols = ReadRankingRows<(string, L0PriorSymbolClue)>(connection, "prior_symbol_clues",
                "engine_family, symbol_token, concept_id, hit_count, material_count" + (typed ? ", kind, role_tier, zh_label, confidence" : ""),
                "material_count DESC, hit_count DESC, concept_id, symbol_token",
                values => ValidEngine(values[0]) && IsToken(values[1].ToLowerInvariant()) && IsConcept(values[2])
                    && Positive(values, 3) && Positive(values, 4)
                    && Symbol(values[1].ToLowerInvariant(), values[2], Integer(values, 3), Integer(values, 4),
                        typed ? values[5] : "unresolved", typed ? values[6] : "unresolved",
                        typed ? values[7] : "", typed ? NullableReal(values, 8) : null) is { } symbol
                        ? (values[0], symbol) : ((string, L0PriorSymbolClue)?)null);
            if (patterns is null || symbols is null) return L0RankingSnapshot.Unavailable("catalog_tables_missing");

            if (!HasRankingExtensions(connection))
                return new(patterns: patterns, symbols: symbols, catalogVersion: catalogVersion);

            var extensions = new List<string>();
            var priorities = ReadExtension<L0GenrePriority>(connection, extensions, "prior_genre_concept_priority",
                "sub_genre, concept_id, priority_rank, weight, typical_unit, typical_min, typical_max, sample_count, material_count",
                "priority_rank, material_count DESC",
                v => IsToken(v[0]) && (IsConcept(v[1]) ||
                    (catalogVersion == "v8.2" && v[1] is "EXT-DEFENSE" or "EXT-DROP-RATE" or "EXT-STEALTH") ||
                    (catalogVersion is "v8.3" or "v8.4" or "v8.5" or "v8.6" or "v8.7" or "v8.8" or "v8.9" or "v9.0" or "v9.1" or "v9.2" or "v9.3" or "v9.4" or "v9.5" or "v9.6" && v[1] is "EXT-ACCURACY" or "EXT-AFFINITY" or "EXT-CLOCK-RATE" or "EXT-COMBO" or "EXT-DEFENSE" or "EXT-DROP-RATE" or "EXT-FIRE-RATE" or "EXT-FOV" or "EXT-GRAVITY" or "EXT-HUNGER" or "EXT-RECOIL" or "EXT-STAT-EDIT" or "EXT-STEALTH" or "EXT-TURN-ENERGY"))
                    && Integer(v, 2) is > 0 and <= int.MaxValue
                    && Real(v, 3) is >= 0 and <= 100 && IsSafeText(v[4], 40)
                    && OptionalReal(v, 5) && OptionalReal(v, 6) && Nonnegative(v, 7) && Nonnegative(v, 8)
                        ? new(v[0], v[1], (int)Integer(v, 2), Real(v, 3), v[4], NullableReal(v, 5),
                            NullableReal(v, 6), Integer(v, 7), Integer(v, 8)) : null);
            var fingerprints = ReadExtension<L0GenreFingerprint>(connection, extensions, "prior_genre_fingerprints",
                "sub_genre, token, token_kind, weight, material_count", "sub_genre, token_kind, token",
                v => IsToken(v[0]) && (v[2] == "concept" ? IsConcept(v[1]) || IsToken(v[1])
                    : (v[2] is "component" or "field") && IsToken(v[1]))
                    && Real(v, 3) is > 0 and <= 100 && Nonnegative(v, 4)
                        ? new(v[0], v[1], v[2], Real(v, 3), Integer(v, 4)) : null);
            var components = ReadExtension<L0ComponentSemantics>(connection, extensions, "prior_component_field_semantics",
                "engine_family, owner_class_token, field_token, concept_id, zh_label, role_tier, confidence, hit_count, material_count" + (typed ? ", kind" : ""),
                "confidence DESC, material_count DESC, concept_id",
                v => WildcardToken(v[0]) && WildcardToken(v[1]) && (L0RankingSnapshot.SupportsLexicalFieldKeys(catalogVersion) ? L0LexicalField.IsCanonical(v[2]) : IsToken(v[2]))
                    && (v[3].Length == 0 || IsConcept(v[3])) && v[4].Length > 0 && IsSafeText(v[4], 80)
                    && (v[5] is "core" or "primary" or "secondary" or "noise")
                    && Real(v, 6) is >= 0 and <= 1 && Nonnegative(v, 7) && Nonnegative(v, 8)
                    && (!typed || v[9] is "unresolved" or "current" or "max" or "tuning")
                        ? new(v[0], v[1], v[2], v[3], v[4], v[5], Real(v, 6), Integer(v, 7), Integer(v, 8))
                            { Kind = typed ? v[9] : "unresolved" } : null);
            var topology = ReadExtension<L0EngineTopology>(connection, extensions, "prior_engine_topology",
                "engine_family, node_token, role_kind, drill_depth_hint, priority_boost, is_noise, is_combat_entity, material_count",
                "material_count DESC, priority_boost DESC, role_kind, engine_family, node_token",
                v => WildcardToken(v[0]) && IsToken(v[1]) && IsToken(v[2]) && Integer(v, 3) is >= 0 and <= 2
                    && Real(v, 4) is >= -100 and <= 100 && Integer(v, 5) is 0 or 1 && Integer(v, 6) is 0 or 1
                    && Nonnegative(v, 7)
                        ? new(v[0], v[1], v[2], (int)Integer(v, 3), Real(v, 4), Integer(v, 5) == 1,
                            Integer(v, 6) == 1, Integer(v, 7)) : null);
            var storage = ReadExtension<L0StoragePattern>(connection, extensions, "prior_storage_patterns",
                "engine_family, pattern_id, live_pattern, superseded_base_pattern, fidelity_tier, score_delta, note_zh",
                "engine_family, pattern_id",
                v => WildcardToken(v[0]) && IsToken(v[1]) && IsStoragePattern(v[2]) && IsStoragePattern(v[3])
                    && (v[4] is "cached_only" or "derived_readonly" or "init_config" or "runtime_direct" or "runtime_paired")
                    && Real(v, 5) is >= -100 and <= 100 && IsSafeText(v[6], 256)
                        ? new(v[0], v[1], v[2], v[3], v[4], Real(v, 5), v[6]) : null);
            var strategies = ReadExtension<L0ModificationStrategy>(connection, extensions, "prior_modification_strategies",
                "engine_family, sub_genre, trigger_pattern, strategy_kind, target_root_hint, target_token_pattern, target_type_hint, action_hint, priority_weight, material_count, note_zh",
                "priority_weight DESC, material_count DESC, engine_family, sub_genre, trigger_pattern, strategy_kind",
                v => WildcardToken(v[0]) && WildcardToken(v[1]) && IsToken(v[2]) && IsToken(v[3])
                    && (IsToken(v[4]) || (v[4] == "*" && v[7] is "observe_only" or "apply_only" or "lock_only" or "apply_and_lock"))
                    && IsModificationTargetPattern(v[5])
                    && (v[6] is "bool" or "float" or "int" or "array_struct" or "*")
                    && (v[7] is "set_zero" or "set_zero_lock" or "toggle_true" or "toggle_false" or "set_one" or "scale"
                        or "observe_only" or "apply_only" or "lock_only" or "apply_and_lock")
                    && Real(v, 8) is >= 0 and <= 100 && Nonnegative(v, 9) && IsSafeText(v[10], 120)
                        ? new(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], Real(v, 8), Integer(v, 9), v[10]) : null);
            return new(extensions, fingerprints, priorities, components, topology, storage, strategies, patterns, symbols,
                catalogVersion: catalogVersion);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or DllNotFoundException or TypeInitializationException)
        {
            return L0RankingSnapshot.Unavailable("catalog_unreadable");
        }
    }

    static bool HasRankingExtensions(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM main.build_metadata WHERE key='extensions_version' LIMIT 2";
        using var rows = command.ExecuteReader();
        return rows.Read() && rows.GetValue(0) is string text && text == "cheatl.l0_prior_ext/1" && !rows.Read();
    }

    static IReadOnlyList<T> ReadExtension<T>(SqliteConnection connection, List<string> extensions, string table,
        string columns, string order, Func<RankingValues, T?> parse) where T : class
    {
        try
        {
            var rows = ReadRankingRows(connection, table, columns, order,
                values => parse(values) is { } row ? new RankingRow<T>(row) : (RankingRow<T>?)null);
            if (rows is null) return [];
            extensions.Add(table);
            return rows.ConvertAll(row => row.Value);
        }
        catch (SqliteException)
        {
            return [];
        }
    }

    readonly record struct RankingRow<T>(T Value);

    static List<T>? ReadRankingRows<T>(SqliteConnection connection, string table, string columns, string order,
        Func<RankingValues, T?> parse) where T : struct
    {
        // The table, column and ordering expressions are compile-time literals, never catalog data.
        using var check = connection.CreateCommand();
        check.CommandText = """
            SELECT name FROM pragma_table_info($table, 'main')
            WHERE EXISTS (
                SELECT 1 FROM pragma_table_list WHERE "schema"='main' AND type='table' AND name=$table)
            """;
        check.Parameters.AddWithValue("$table", table);
        var actual = new HashSet<string>(StringComparer.Ordinal);
        using (var names = check.ExecuteReader())
            while (names.Read()) actual.Add(names.GetString(0));
        string[] selected = columns.Split(", ");
        if (!selected.All(actual.Contains)) return null;

        using var command = connection.CreateCommand();
        var boundedProjection = selected.Select(column =>
            $"CASE WHEN typeof({column}) IN ('integer', 'real', 'null') OR (typeof({column})='text' AND length({column})<=256) THEN {column} ELSE x'' END");
        command.CommandText = $"SELECT {string.Join(", ", boundedProjection)} FROM main.{table} ORDER BY {order} LIMIT $limit";
        command.Parameters.AddWithValue("$limit", MaxRankingRowsPerTable + 1);
        using var reader = command.ExecuteReader();
        var result = new List<T>();
        int readCount = 0;
        while (reader.Read())
        {
            if (++readCount > MaxRankingRowsPerTable) return null;
            var values = new object?[selected.Length];
            for (int i = 0; i < values.Length; i++)
                values[i] = reader.GetValue(i) switch
                {
                    string value when value.Length <= 256 => value,
                    long integer => integer,
                    double real => real,
                    DBNull => null,
                    _ => InvalidColumn
                };
            if (parse(new(values)) is { } row) result.Add(row);
        }
        return result;
    }

    internal static string RankingToken(string? token)
    {
        try { return Normalize(token); }
        catch (ArgumentException) { return ""; }
    }
    internal static bool ValidEngine(string value) => IsToken(value) && value is not ("unknown" or "unresolved");
    static bool WildcardToken(string value) => value == "*" || IsToken(value);
    static bool IsConcept(string value) => value.Length == 6 && value.StartsWith("M-", StringComparison.Ordinal)
        && value.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;
    static bool IsSafeText(string value, int maxLength) => value.Length <= maxLength && !value.Any(char.IsControl);
    static bool IsStoragePattern(string value) => value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c)
        || c is '_' or '*' or '|' or '(' or ')');
    static bool IsModificationTargetPattern(string value)
    {
        if (value.Length is 0 or > 80) return false;
        foreach (string part in value.Split('|'))
        {
            if (part.Length == 0 || !(char.IsAsciiLetterLower(part[0]) || part[0] == '*')) return false;
            if (!part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '*')) return false;
        }
        return true;
    }
    static readonly object InvalidColumn = new();
    readonly record struct RankingValues(object?[] Values)
    {
        public string this[int i] => Values[i] as string ?? "\0";
    }
    static long Integer(RankingValues values, int i) => values.Values[i] is long number ? number : long.MinValue;
    static double Real(RankingValues values, int i) => values.Values[i] switch
    {
        long integer => integer,
        double real => real,
        _ => double.NaN
    };
    static bool OptionalReal(RankingValues values, int i) => values.Values[i] is null || double.IsFinite(Real(values, i));
    static double? NullableReal(RankingValues values, int i) => values.Values[i] is null ? null : Real(values, i);
    static bool Positive(RankingValues values, int i) => Integer(values, i) > 0;
    static bool Nonnegative(RankingValues values, int i) => Integer(values, i) >= 0;
}
