using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace CheatL.Assistant;

public enum DecisionIndexStatus { Available, Unavailable }

public sealed record DecisionMotifMatch(
    string MotifKey,
    string MotifLevel,
    string PrimaryOp,
    string DominantMethod,
    string MethodProbsJson,
    double SharedFuncRiskRate,
    double FactionGuardRate,
    double RevertRequiredRate,
    int DistinctGameCount,
    int SupportCount,
    string GuidanceZh);

public sealed record DecisionNeighborSuggestion(
    string AnchorConcept,
    string NeighborConcept,
    string OffsetBucket,
    string ValueType,
    int SupportCount,
    int DistinctGameCount,
    double ConditionalProb);

public sealed record DecisionDiscoveryPrior(
    string EngineClass,
    string ConceptKey,
    string DiscoveryMethod,
    string StorageWidthHint,
    string AntiSnapbackMethod,
    string RecommendedContract,
    double SlgMultiUnitRate,
    int SupportCount,
    int DistinctGameCount,
    double Confidence);

public sealed record DecisionIndexMetadata(
    string SchemaVersion,
    string CatalogVersion,
    int OpcodeMotifCount,
    int StructCooccurrenceCount,
    int DiscoveryPriorCount,
    bool ZeroGameNamesVerified);

public sealed record MotifLevelStat(string Level, int MotifCount, long TotalSupport, int MaxDistinctGames);

public sealed record MotifMethodStat(
    string Method,
    int MotifCount,
    double Share,
    double AvgSharedFuncRisk,
    double AvgFactionGuardRate);

public sealed record AnchorCooccurrenceStat(
    string AnchorConcept,
    int RuleCount,
    int MaxDistinctGames,
    string TopNeighbor,
    double TopConditionalProb);

public sealed record EngineDiscoveryStat(
    string EngineClass,
    int PriorCount,
    int DistinctConcepts,
    long TotalSupport);

public sealed record DecisionIndexDiagnostics(
    bool FileExists,
    bool IsValidated,
    string FailureReason,
    string DisplayFileName,
    long FileSizeBytes,
    DecisionIndexMetadata? Metadata,
    string BuiltUtc,
    int MinDistinctGames,
    long SourceTotalRows,
    int HighRiskMotifCount,
    double HighRiskMotifRate,
    int DistinctAnchorCount,
    int DistinctNeighborCount,
    long StructTotalSupport,
    IReadOnlyList<MotifLevelStat> MotifLevels,
    IReadOnlyList<MotifMethodStat> DominantMethods,
    IReadOnlyList<AnchorCooccurrenceStat> TopAnchors,
    IReadOnlyList<EngineDiscoveryStat> EngineCoverage,
    bool L0PriorExists,
    long L0PriorBytes,
    int L0PriorTableCount);

public sealed record DecisionMotifDetailedResult(
    IReadOnlyList<string> LookupKeys,
    string? MatchedKey,
    DecisionMotifMatch? Match);

/// <summary>
/// Zero-VRAM offline SQLite RAG reader for cross-game `priors\decision-index.sqlite`.
/// Strictly read-only, fail-closed on missing or unverified catalogs, zero per-game hardcoding.
/// </summary>
public sealed class DecisionIndexStore(string? explicitPath = null)
{
    const string ExpectedSchema = "decision_index/1";
    const long MaxCatalogBytes = 150_000_000;

    static readonly Regex OpcodeRegex = new(
        @"^\s*(?:[a-zA-Z_][\w.]*:\s*)?(movss|movsd|vmovss|vmovsd|movaps|movups|movdqu|movzx|movsx|movsxd|mov|" +
        @"subss|subsd|vsubss|vsubsd|sub|addss|addsd|vaddss|vaddsd|add|" +
        @"mulss|mulsd|vmulss|vmulsd|imul|mul|divss|divsd|vdivss|vdivsd|idiv|div|" +
        @"dec|inc|fld|fstp|fst|fsubp|fsub|faddp|fadd|fmulp|fmul|" +
        @"cmp|ucomiss|ucomisd|vucomiss|vucomisd|comiss|comisd|test|" +
        @"je|jne|jz|jnz|jg|jge|jl|jle|ja|jae|jb|jbe|jmp|" +
        @"cmove|cmovne|cmovg|cmovge|cmovl|cmovle|maxss|minss|xorps|xorpd|xor|and|or|shl|shr|sar|lea|xadd)\b(.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static readonly Regex XmmRegex = new(@"^(?:xmm|ymm|zmm)\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex FpuRegex = new(@"^(?:st\d*|st\(\d\))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex GprRegex = new(@"^(?:r(?:ax|bx|cx|dx|si|di|bp|sp|8|9|1[0-5])|e(?:ax|bx|cx|dx|si|di|bp|sp)|[abcd][xlh]|sil|dil|bpl|spl|r\d+[dwb])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex ImmRegex = new(@"^(?:(?:0x)?[0-9a-f]+h?|-?\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static readonly HashSet<string> WritePriorityOps = new(StringComparer.OrdinalIgnoreCase)
    {
        "movss", "movsd", "vmovss", "vmovsd", "subss", "subsd", "vsubss", "sub", "dec", "addss", "add", "mov", "fstp", "mulss", "imul"
    };

    public string ResolvePath()
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);
        string baseDir = AppContext.BaseDirectory;
        string canonical = Path.Combine(baseDir, "priors", "decision-index.sqlite");
        if (File.Exists(canonical)) return canonical;
        string fallback = Path.Combine(baseDir, "decision-index.sqlite");
        if (File.Exists(fallback)) return fallback;
        string? userDir = L0PriorStore.ResolveUserPriorsDir();
        if (!string.IsNullOrWhiteSpace(userDir))
        {
            string userPath = Path.Combine(userDir, "decision-index.sqlite");
            if (File.Exists(userPath)) return userPath;
        }
        return canonical;
    }

    public DecisionIndexMetadata? TryReadMetadata()
    {
        try
        {
            using var conn = TryOpenValidated();
            if (conn is null) return null;
            var map = ReadMetadataMap(conn);
            return new DecisionIndexMetadata(
                map.GetValueOrDefault("schema_version", ""),
                map.GetValueOrDefault("catalog_version", ""),
                int.TryParse(map.GetValueOrDefault("opcode_motif_rows"), out int m) ? m : 0,
                int.TryParse(map.GetValueOrDefault("struct_cooccurrence_rows"), out int c) ? c : 0,
                int.TryParse(map.GetValueOrDefault("discovery_prior_rows"), out int d) ? d : 0,
                string.Equals(map.GetValueOrDefault("zero_game_names_verified"), "true", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    public DecisionMotifMatch? QueryOpcodeMotif(IReadOnlyList<string> rawAsmLines) =>
        QueryOpcodeMotifDetailed(rawAsmLines).Match;

    public DecisionMotifDetailedResult QueryOpcodeMotifDetailed(IReadOnlyList<string> rawAsmLines)
    {
        var keys = BuildMotifLookupKeys(rawAsmLines);
        if (keys.Count == 0) return new(keys, null, null);
        try
        {
            using var conn = TryOpenValidated();
            if (conn is null) return new(keys, null, null);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT motif_key, motif_level, primary_op, dominant_method, method_probs_json,
                       shared_func_risk_rate, faction_guard_rate, revert_required_rate,
                       distinct_game_count, support_count, guidance_zh
                FROM opcode_motifs
                WHERE motif_key = $k
                LIMIT 1;
                """;
            var param = cmd.Parameters.Add("$k", SqliteType.Text);
            foreach (string key in keys)
            {
                param.Value = key;
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    var match = new DecisionMotifMatch(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetDouble(5),
                        reader.GetDouble(6),
                        reader.GetDouble(7),
                        reader.GetInt32(8),
                        reader.GetInt32(9),
                        reader.GetString(10));
                    return new(keys, key, match);
                }
            }
            return new(keys, null, null);
        }
        catch
        {
            return new(keys, null, null);
        }
    }

    public DecisionIndexDiagnostics GetDiagnosticsSummary()
    {
        string path;
        string displayName = "decision-index.sqlite";
        try
        {
            path = ResolvePath();
            displayName = Path.GetFileName(path);
        }
        catch
        {
            return new(false, false, "invalid_path", displayName, 0, null, "", 0, 0, 0, 0.0, 0, 0, 0,
                Array.Empty<MotifLevelStat>(), Array.Empty<MotifMethodStat>(),
                Array.Empty<AnchorCooccurrenceStat>(), Array.Empty<EngineDiscoveryStat>(),
                false, 0, 0);
        }

        var (l0Exists, l0Bytes, l0Tables) = ProbeL0PriorHealth(path);

        DecisionIndexDiagnostics Fail(bool exists, long bytes, string reason) => new(
            exists, false, reason, displayName, bytes, null, "", 0, 0, 0, 0.0, 0, 0, 0,
            Array.Empty<MotifLevelStat>(), Array.Empty<MotifMethodStat>(),
            Array.Empty<AnchorCooccurrenceStat>(), Array.Empty<EngineDiscoveryStat>(),
            l0Exists, l0Bytes, l0Tables);

        long bytes = 0;
        try
        {
            if (!File.Exists(path)) return Fail(false, 0, "missing_file");
            bytes = new FileInfo(path).Length;
            if (bytes <= 0 || bytes > MaxCatalogBytes) return Fail(true, bytes, "oversized_or_corrupt");

            using var conn = OpenHardenedReadOnly(path);
            var map = ReadMetadataMap(conn);
            if (!string.Equals(map.GetValueOrDefault("schema_version"), ExpectedSchema, StringComparison.Ordinal))
                return Fail(true, bytes, "invalid_schema");
            bool zeroGame = string.Equals(map.GetValueOrDefault("zero_game_names_verified"), "true", StringComparison.OrdinalIgnoreCase);
            if (!zeroGame)
                return Fail(true, bytes, "unverified_zero_game_names");

            int motifCount = int.TryParse(map.GetValueOrDefault("opcode_motif_rows"), out int m) ? m : 0;
            int structCount = int.TryParse(map.GetValueOrDefault("struct_cooccurrence_rows"), out int c) ? c : 0;
            int priorCount = int.TryParse(map.GetValueOrDefault("discovery_prior_rows"), out int d) ? d : 0;
            int minGames = int.TryParse(map.GetValueOrDefault("min_distinct_games"), out int mg) ? mg : 0;
            long srcTotal =
                (long.TryParse(map.GetValueOrDefault("source_r03_asm_rows"), out long s1) ? s1 : 0) +
                (long.TryParse(map.GetValueOrDefault("source_r03_ptr_rows"), out long s2) ? s2 : 0) +
                (long.TryParse(map.GetValueOrDefault("source_r04_rows"), out long s3) ? s3 : 0) +
                (long.TryParse(map.GetValueOrDefault("source_archetype_rows"), out long s4) ? s4 : 0);
            int highRiskCount = 0;
            int actualMotifCount = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(CASE WHEN shared_func_risk_rate >= 0.5 THEN 1 ELSE 0 END), 0) FROM opcode_motifs;";
                using var r = cmd.ExecuteReader();
                if (r.Read()) { actualMotifCount = r.GetInt32(0); highRiskCount = r.GetInt32(1); }
            }
            using (var counts = conn.CreateCommand())
            {
                counts.CommandText = "SELECT (SELECT COUNT(*) FROM struct_cooccurrence), (SELECT COUNT(*) FROM discovery_archetype_priors)";
                using var rows = counts.ExecuteReader();
                if (!rows.Read() || motifCount != actualMotifCount || structCount != rows.GetInt64(0)
                    || priorCount != rows.GetInt64(1)) return Fail(true, bytes, "catalog_row_count_mismatch");
            }
            var meta = new DecisionIndexMetadata(
                map.GetValueOrDefault("schema_version", ""),
                map.GetValueOrDefault("catalog_version", ""),
                motifCount, structCount, priorCount, zeroGame);

            var levels = new List<MotifLevelStat>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT motif_level, COUNT(*), COALESCE(SUM(support_count), 0), COALESCE(MAX(distinct_game_count), 0) FROM opcode_motifs GROUP BY motif_level ORDER BY COUNT(*) DESC;";
                using var r = cmd.ExecuteReader();
                while (r.Read()) levels.Add(new(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt32(3)));
            }

            var methods = new List<MotifMethodStat>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT dominant_method, COUNT(*), COALESCE(AVG(shared_func_risk_rate), 0.0), COALESCE(AVG(faction_guard_rate), 0.0) FROM opcode_motifs GROUP BY dominant_method ORDER BY COUNT(*) DESC LIMIT 10;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    int cnt = r.GetInt32(1);
                    methods.Add(new(r.GetString(0), cnt, actualMotifCount > 0 ? (double)cnt / actualMotifCount : 0.0, r.GetDouble(2), r.GetDouble(3)));
                }
            }

            int distinctAnchors = 0, distinctNeighbors = 0;
            long structSupport = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(DISTINCT anchor_concept), COUNT(DISTINCT neighbor_concept), COALESCE(SUM(support_count), 0) FROM struct_cooccurrence;";
                using var r = cmd.ExecuteReader();
                if (r.Read()) { distinctAnchors = r.GetInt32(0); distinctNeighbors = r.GetInt32(1); structSupport = r.GetInt64(2); }
            }

            var topAnchors = new List<AnchorCooccurrenceStat>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT a.anchor_concept,
                           COUNT(*) AS rule_cnt,
                           COALESCE(MAX(a.distinct_game_count), 0) AS max_games,
                           (SELECT s.neighbor_concept FROM struct_cooccurrence s
                            WHERE s.anchor_concept = a.anchor_concept
                            ORDER BY s.conditional_prob DESC, s.distinct_game_count DESC LIMIT 1),
                           (SELECT s.conditional_prob FROM struct_cooccurrence s
                            WHERE s.anchor_concept = a.anchor_concept
                            ORDER BY s.conditional_prob DESC, s.distinct_game_count DESC LIMIT 1)
                    FROM struct_cooccurrence a
                    GROUP BY a.anchor_concept
                    ORDER BY max_games DESC, rule_cnt DESC
                    LIMIT 12;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    topAnchors.Add(new(
                        r.IsDBNull(0) ? "" : r.GetString(0), r.GetInt32(1), r.IsDBNull(2) ? 0 : r.GetInt32(2),
                        r.IsDBNull(3) ? "" : r.GetString(3),
                        r.IsDBNull(4) ? 0.0 : r.GetDouble(4)));
                }
            }

            var engines = new List<EngineDiscoveryStat>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT engine_class, COUNT(*), COUNT(DISTINCT concept_key), COALESCE(SUM(support_count), 0) FROM discovery_archetype_priors GROUP BY engine_class ORDER BY COUNT(*) DESC;";
                using var r = cmd.ExecuteReader();
                while (r.Read()) engines.Add(new(r.GetString(0), r.GetInt32(1), r.GetInt32(2), r.GetInt64(3)));
            }

            return new DecisionIndexDiagnostics(
                true, true, "", displayName, bytes, meta,
                map.GetValueOrDefault("built_utc", ""), minGames, srcTotal,
                highRiskCount, actualMotifCount > 0 ? (double)highRiskCount / actualMotifCount : 0.0,
                distinctAnchors, distinctNeighbors, structSupport,
                levels, methods, topAnchors, engines,
                l0Exists, l0Bytes, l0Tables);
        }
        catch
        {
            return Fail(true, bytes, "oversized_or_corrupt");
        }
    }

    public IReadOnlyList<string> ListAvailableAnchorConcepts() =>
        ReadDistinctStrings("SELECT DISTINCT anchor_concept FROM struct_cooccurrence ORDER BY anchor_concept;");

    public IReadOnlyList<string> ListAvailableEngineClasses() =>
        ReadDistinctStrings("SELECT DISTINCT engine_class FROM discovery_archetype_priors ORDER BY engine_class;");

    public IReadOnlyList<string> ListAvailableDiscoveryConcepts() =>
        ReadDistinctStrings("SELECT DISTINCT concept_key FROM discovery_archetype_priors ORDER BY concept_key;");

    IReadOnlyList<string> ReadDistinctStrings(string sql)
    {
        try
        {
            using var conn = TryOpenValidated();
            if (conn is null) return [];
            var list = new List<string>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }
        catch { return []; }
    }

    static (bool Exists, long Bytes, int Tables) ProbeL0PriorHealth(string decisionIndexPath)
    {
        bool exists = false;
        long len = 0;
        try
        {
            string? dir = Path.GetDirectoryName(decisionIndexPath);
            if (string.IsNullOrEmpty(dir)) return (false, 0, 0);
            string l0Path = Path.Combine(dir, "l0-prior.sqlite");
            if (!File.Exists(l0Path)) return (false, 0, 0);
            exists = true;
            len = new FileInfo(l0Path).Length;
            if (len <= 0 || len > MaxCatalogBytes) return (true, len, 0);
            using var conn = OpenHardenedReadOnly(l0Path);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
            int tables = Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
            return (true, len, tables);
        }
        catch { return (exists, len, 0); }
    }

    public IReadOnlyList<DecisionNeighborSuggestion> QueryStructNeighbors(
        string anchorConcept, int relativeOffset, string valueType = "Any", int limit = 5)
    {
        if (string.IsNullOrWhiteSpace(anchorConcept)) return [];
        string? bucket = BucketOffset(relativeOffset);
        if (bucket is null) return [];
        string anchor = anchorConcept.Trim().ToLowerInvariant();
        string vt = NormalizeValueType(valueType);
        int capped = Math.Clamp(limit, 1, 20);

        try
        {
            using var conn = TryOpenValidated();
            if (conn is null) return [];

            var list = ReadNeighbors(conn, anchor, bucket, vt, capped);
            if (list.Count == 0 && !string.Equals(vt, "Any", StringComparison.Ordinal))
                list = ReadNeighbors(conn, anchor, bucket, "Any", capped);
            return list;
        }
        catch
        {
            return [];
        }
    }

    public IReadOnlyList<DecisionDiscoveryPrior> QueryDiscoveryPriors(
        string engineClass, string conceptKey, int limit = 4)
    {
        if (string.IsNullOrWhiteSpace(conceptKey)) return [];
        string eng = string.IsNullOrWhiteSpace(engineClass) ? "generic" : engineClass.Trim().ToLowerInvariant();
        string concept = conceptKey.Trim().ToLowerInvariant();
        int capped = Math.Clamp(limit, 1, 16);

        try
        {
            using var conn = TryOpenValidated();
            if (conn is null) return [];

            var list = ReadDiscoveryPriors(conn, eng, concept, capped);
            if (list.Count == 0)
            {
                string? parentEng = eng switch
                {
                    "unity_il2cpp" or "unity_mono" => "unity",
                    "godot3" or "godot4" => "godot",
                    "unreal4" or "unreal5" or "ue3" or "ue4" or "ue5" => "unreal",
                    "goldsrc" => "source",
                    "xna" or "fna" => "monogame",
                    "dotnet" => "dotnet_clr",
                    _ => null
                };
                if (parentEng is not null)
                    list = ReadDiscoveryPriors(conn, parentEng, concept, capped);
            }
            if (list.Count == 0 && !string.Equals(eng, "generic", StringComparison.Ordinal))
                list = ReadDiscoveryPriors(conn, "generic", concept, capped);
            return list;
        }
        catch
        {
            return [];
        }
    }

    public static IReadOnlyList<string> BuildMotifLookupKeys(IReadOnlyList<string> rawAsmLines)
    {
        var ops = new List<(string Mnemonic, string Token)>();
        foreach (string raw in rawAsmLines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string line = raw;
            int commentIdx = line.IndexOf("//", StringComparison.Ordinal);
            if (commentIdx >= 0) line = line[..commentIdx];
            int semiIdx = line.IndexOf(';');
            if (semiIdx >= 0) line = line[..semiIdx];
            line = line.Trim();
            if (line.Length == 0) continue;

            var m = OpcodeRegex.Match(line);
            if (!m.Success) continue;
            string mnem = m.Groups[1].Value.ToLowerInvariant();
            string shape = NormalizeOperandShape(m.Groups[2].Value);
            ops.Add((mnem, $"{mnem}:{shape}"));
            if (ops.Count >= 16) break;
        }
        if (ops.Count == 0) return [];

        // Ordered from most specific (seq3 -> seq2) to primary op/mnemonic fallback
        var keys = new List<string>(4);
        if (ops.Count >= 3)
            keys.Add($"seq3|{ops[0].Token}|{ops[1].Token}|{ops[2].Token}");
        if (ops.Count >= 2)
            keys.Add($"seq2|{ops[0].Token}|{ops[1].Token}");

        var primary = ops[0];
        for (int i = 0; i < Math.Min(ops.Count, 6); i++)
        {
            if (WritePriorityOps.Contains(ops[i].Mnemonic))
            {
                primary = ops[i];
                break;
            }
        }
        keys.Add($"op|{primary.Token}");
        keys.Add($"mnem|{primary.Mnemonic}");
        return keys;
    }

    public static string? BucketOffset(int delta)
    {
        if (delta == 0) return "same_slot";
        if (delta is < -1024 or > 1024) return null;
        int a = Math.Abs(delta);
        string sign = delta > 0 ? "pos" : "neg";
        if (a <= 16) return $"near_{sign}_4_16";
        if (a <= 64) return $"near_{sign}_20_64";
        if (a <= 256) return $"mid_{sign}_68_256";
        return $"far_{sign}_257_1024";
    }

    static string NormalizeOperandShape(string operands)
    {
        string s = operands.Trim();
        if (s.Length == 0) return "none";
        var parts = s.Split(',', 3, StringSplitOptions.TrimEntries);
        var tokens = new List<string>(2);
        for (int i = 0; i < Math.Min(parts.Length, 2); i++)
        {
            string pl = parts[i].ToLowerInvariant();
            if (pl.Contains('[') && pl.Contains(']'))
            {
                if (pl.Contains("rip", StringComparison.Ordinal)) tokens.Add("rip_mem");
                else if (pl.Contains("rsp", StringComparison.Ordinal) || pl.Contains("esp", StringComparison.Ordinal)
                    || pl.Contains("rbp", StringComparison.Ordinal) || pl.Contains("ebp", StringComparison.Ordinal))
                    tokens.Add("stack_mem");
                else tokens.Add("mem");
            }
            else if (XmmRegex.IsMatch(pl)) tokens.Add("xmm");
            else if (FpuRegex.IsMatch(pl)) tokens.Add("fpu");
            else if (GprRegex.IsMatch(pl)) tokens.Add("reg");
            else if (ImmRegex.IsMatch(pl)) tokens.Add("imm");
            else tokens.Add("sym");
        }
        return string.Join('_', tokens);
    }

    static string NormalizeValueType(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "int32" or "4 bytes" or "dword" or "int" => "Int32",
        "float32" or "float" or "single" => "Float32",
        "float64" or "double" => "Float64",
        "int64" or "8 bytes" or "qword" => "Int64",
        "int16" or "2 bytes" or "uint16" or "word" => "Int16",
        "byte" or "1 byte" => "Byte",
        _ => "Any"
    };

    static SqliteConnection OpenHardenedReadOnly(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (full.StartsWith(@"\\", StringComparison.Ordinal)
            || string.IsNullOrEmpty(root)
            || new DriveInfo(root).DriveType == DriveType.Network)
            throw new InvalidOperationException("remote_catalog_rejected");
        if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("reparse_catalog_rejected");
        string uri = new Uri(full).AbsoluteUri + "?mode=ro&immutable=1";
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = uri,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString();
        var conn = new SqliteConnection(cs);
        try
        {
            conn.Open();
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF;";
            pragma.ExecuteNonQuery();
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    SqliteConnection? TryOpenValidated()
    {
        string path = ResolvePath();
        if (!File.Exists(path)) return null;
        var info = new FileInfo(path);
        if (info.Length <= 0 || info.Length > MaxCatalogBytes) return null;

        var conn = OpenHardenedReadOnly(path);
        try
        {
            var meta = ReadMetadataMap(conn);
            if (!string.Equals(meta.GetValueOrDefault("schema_version"), ExpectedSchema, StringComparison.Ordinal)
                || !string.Equals(meta.GetValueOrDefault("zero_game_names_verified"), "true", StringComparison.OrdinalIgnoreCase))
            {
                conn.Dispose();
                return null;
            }
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    static Dictionary<string, string> ReadMetadataMap(SqliteConnection conn)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM index_metadata;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (r.IsDBNull(0)) continue;
            map[r.GetString(0)] = r.IsDBNull(1) ? "" : r.GetString(1);
        }
        return map;
    }

    static List<DecisionNeighborSuggestion> ReadNeighbors(
        SqliteConnection conn, string anchor, string bucket, string vt, int limit)
    {
        var list = new List<DecisionNeighborSuggestion>(limit);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT anchor_concept, neighbor_concept, offset_bucket, value_type,
                   support_count, distinct_game_count, conditional_prob
            FROM struct_cooccurrence
            WHERE anchor_concept = $a AND offset_bucket = $b AND value_type = $v
            ORDER BY conditional_prob DESC, distinct_game_count DESC
            LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$a", anchor);
        cmd.Parameters.AddWithValue("$b", bucket);
        cmd.Parameters.AddWithValue("$v", vt);
        cmd.Parameters.AddWithValue("$lim", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new DecisionNeighborSuggestion(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetInt32(4), r.GetInt32(5), r.GetDouble(6)));
        }
        return list;
    }

    static List<DecisionDiscoveryPrior> ReadDiscoveryPriors(
        SqliteConnection conn, string eng, string concept, int limit)
    {
        var list = new List<DecisionDiscoveryPrior>(limit);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT engine_class, concept_key, discovery_method, storage_width_hint,
                   anti_snapback_method, recommended_contract, slg_multi_unit_rate,
                   support_count, distinct_game_count, confidence
            FROM discovery_archetype_priors
            WHERE engine_class = $e AND concept_key = $c
            ORDER BY confidence DESC, support_count DESC
            LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$e", eng);
        cmd.Parameters.AddWithValue("$c", concept);
        cmd.Parameters.AddWithValue("$lim", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new DecisionDiscoveryPrior(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetString(4), r.GetString(5), r.GetDouble(6),
                r.GetInt32(7), r.GetInt32(8), r.GetDouble(9)));
        }
        return list;
    }
}
