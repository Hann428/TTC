using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;

namespace CheatL.Assistant;

public enum L0PriorStatus { Available, Unavailable }

public sealed record L0PriorPattern(
    string ConceptId, string Label, string GenreHint, long SampleCount, long MaterialCount);

public sealed record L0PriorSymbolClue(
    string SymbolToken, string ConceptId, string Label, long HitCount, long MaterialCount)
{
    public string Kind { get; init; } = "unresolved";
    public string RoleTier { get; init; } = "unresolved";
    public double? Confidence { get; init; }
}

public sealed record L0PriorResult(
    L0PriorStatus Status, string? Reason, IReadOnlyList<L0PriorPattern> Patterns,
    IReadOnlyList<L0PriorSymbolClue> SymbolClues, double ElapsedMs)
{
    public string Disclaimer => "static_only_non_authoritative";
}

public sealed partial class L0PriorStore(string? explicitPath = null, Func<string, string?>? conceptLabel = null)
{
    const int MaxTokens = 48;
    const int MaxRows = 50;
    const long MaxCatalogBytes = 150_000_000;
    const string CatalogSchema = "cheatl.l0_prior/1";
    static readonly string[] Sidecars = ["-wal", "-shm", "-journal"];

    public L0PriorResult Query(string engineFamily, string genreHint, IReadOnlyList<string> candidateTokens,
        int maxPatterns = 8, int maxSymbolClues = 12)
    {
        long start = Stopwatch.GetTimestamp();
        L0PriorResult Unavailable(string reason) =>
            new(L0PriorStatus.Unavailable, reason, [], [], Stopwatch.GetElapsedTime(start).TotalMilliseconds);

        try
        {
            string? pathError = CheckCatalogPath(out string path);
            if (pathError is not null) return Unavailable(pathError);
            using var connection = OpenCatalog(path);
            if (!HasCatalogTables(connection)) return Unavailable("catalog_tables_missing");
            if (!ValidMetadata(connection)) return Unavailable("catalog_metadata_outside_contract");

            string engine = Normalize(engineFamily);
            if (!IsToken(engine) || engine is "unknown" or "unresolved")
                return new(L0PriorStatus.Available, null, [], [], Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            string genre = Normalize(genreHint);
            if (!IsToken(genre) || genre == "unresolved") genre = "unknown";
            var tokens = candidateTokens.Take(MaxTokens).Select(Normalize).Where(IsToken)
                .Distinct(StringComparer.Ordinal).ToArray();

            int patternLimit = Math.Clamp(maxPatterns, 0, MaxRows);
            var patterns = ReadPatterns(connection, engine, genre, patternLimit);
            if (patterns.Count == 0 && genre != "unknown")
                patterns = ReadPatterns(connection, engine, "unknown", patternLimit);
            var symbols = ReadSymbols(connection, engine, tokens, Math.Clamp(maxSymbolClues, 0, MaxRows));
            return new(L0PriorStatus.Available, null, patterns, symbols, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or DllNotFoundException or TypeInitializationException)
        {
            return Unavailable("catalog_unreadable");
        }
    }

    string? CheckCatalogPath(out string path) => CheckCatalogPath(out path, out _, out _);

    string? CheckCatalogPath(out string path, out long length, out DateTime lastWriteUtc)
    {
        length = 0;
        lastWriteUtc = default;
        path = ResolvePath();
        if (!Path.IsPathFullyQualified(path))
            return "catalog_path_not_local";
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "catalog_path_not_local";
        }
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return "catalog_path_not_local";
        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || new DriveInfo(root).DriveType == DriveType.Network)
            return "catalog_path_not_local";
        path = full;
        var file = new FileInfo(path);
        if (!file.Exists) return "catalog_missing";
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
            return "catalog_path_not_local";
        length = file.Length;
        lastWriteUtc = file.LastWriteTimeUtc;
        if (length is <= 0 or > MaxCatalogBytes) return "catalog_size_outside_contract";
        return Sidecars.Any(suffix => Path.Exists(file.FullName + suffix)) ? "catalog_has_active_sidecar" : null;
    }

    static SqliteConnection OpenCatalog(string path)
    {
        // Immutable local snapshots do not need SQLite file locks or sidecars.
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(path).AbsoluteUri + "?mode=ro&immutable=1",
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());
        try
        {
            connection.Open();
            using var setup = connection.CreateCommand();
            setup.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY;";
            setup.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    string ResolvePath()
    {
        if (!string.IsNullOrWhiteSpace(explicitPath)) return explicitPath;
        string? configured = Environment.GetEnvironmentVariable("CHEATL_L0_PRIOR_PATH");
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        string canonical = Path.Combine(AppContext.BaseDirectory, "priors", "l0-prior.sqlite");
        if (File.Exists(canonical)) return canonical;
        string rootFallback = Path.Combine(AppContext.BaseDirectory, "l0-prior.sqlite");
        if (File.Exists(rootFallback)) return rootFallback;
        string? userDir = ResolveUserPriorsDir();
        if (!string.IsNullOrWhiteSpace(userDir))
        {
            string userPath = Path.Combine(userDir, "l0-prior.sqlite");
            if (File.Exists(userPath)) return userPath;
        }
        return canonical;
    }

    internal static string? ResolveUserPriorsDir()
    {
        string? configured = Environment.GetEnvironmentVariable("CHEATL_USER_PRIORS_DIR");
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localApp) ? null : Path.Combine(localApp, "CheatL", "priors");
    }

    static bool HasCatalogTables(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*) FROM pragma_table_list
            WHERE "schema" = 'main' AND type = 'table'
              AND name IN ('build_metadata', 'prior_engine_concept_patterns', 'prior_symbol_clues')
            """;
        return command.ExecuteScalar() is 3L;
    }

    static bool ValidMetadata(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT key, value FROM main.build_metadata
            WHERE key IN ('schema_version', 'evidence_tier', 'training_approved')
              AND typeof(value) = 'text' AND length(value) <= 64
            LIMIT 4
            """;
        using var rows = command.ExecuteReader();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        while (rows.Read())
            if (!values.TryAdd(rows.GetString(0), rows.GetString(1))) return false;
        return values.GetValueOrDefault("schema_version") == CatalogSchema
            && values.GetValueOrDefault("evidence_tier") == "static_only"
            && values.GetValueOrDefault("training_approved") is "0" or "false";
    }

    static string ReadCatalogVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT value FROM main.build_metadata WHERE key = 'prior_release'
              AND typeof(value) = 'text' AND length(value) BETWEEN 2 AND 20 LIMIT 2
            """;
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return CatalogSchema + "（无发行版本）";
        string release = rows.GetString(0);
        return !rows.Read() && release.StartsWith('v') && Version.TryParse(release[1..], out var parsed)
            ? "v" + parsed : CatalogSchema + "（无可确认的发行版本）";
    }

    IReadOnlyList<L0PriorPattern> ReadPatterns(SqliteConnection connection, string engine, string genre, int limit)
    {
        if (limit == 0) return [];
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT concept_id, sample_count, material_count FROM main.prior_engine_concept_patterns
            WHERE engine_family = $engine AND genre_hint = $genre
              AND concept_id GLOB 'M-[0-9][0-9][0-9][0-9]'
              AND typeof(sample_count) = 'integer' AND sample_count > 0
              AND typeof(material_count) = 'integer' AND material_count > 0
            ORDER BY material_count DESC, sample_count DESC, concept_id
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$engine", engine);
        command.Parameters.AddWithValue("$genre", genre);
        command.Parameters.AddWithValue("$limit", limit);
        using var rows = command.ExecuteReader();
        var patterns = new List<L0PriorPattern>();
        while (rows.Read())
        {
            string id = rows.GetString(0);
            patterns.Add(new(id, Label(id), genre, rows.GetInt64(1), rows.GetInt64(2)));
        }
        return patterns.AsReadOnly();
    }

    IReadOnlyList<L0PriorSymbolClue> ReadSymbols(SqliteConnection connection, string engine, string[] tokens, int limit)
    {
        if (tokens.Length == 0 || limit == 0) return [];
        using var command = connection.CreateCommand();
        string[] parameters = Enumerable.Range(0, tokens.Length).Select(index => $"$token{index}").ToArray();
        bool typed = L0RankingSnapshot.SupportsTypedMetadata(ReadCatalogVersion(connection));
        string metadata = typed ? ", kind, role_tier, zh_label, confidence" : "";
        string metadataCheck = typed ? """
              AND typeof(zh_label) = 'text' AND length(zh_label) <= 80
              AND kind IN ('unresolved','current','max','tuning') AND role_tier IN ('unresolved','core','primary')
              AND (confidence IS NULL OR (typeof(confidence) IN ('integer','real') AND confidence BETWEEN 0 AND 1))
            """ : "";
        command.CommandText = $"""
            SELECT lower(symbol_token), concept_id, hit_count, material_count{metadata} FROM main.prior_symbol_clues
            WHERE engine_family = $engine AND symbol_token COLLATE NOCASE IN ({string.Join(", ", parameters)})
              AND concept_id GLOB 'M-[0-9][0-9][0-9][0-9]'
              AND typeof(hit_count) = 'integer' AND hit_count > 0
              AND typeof(material_count) = 'integer' AND material_count > 0
              {metadataCheck}
            ORDER BY material_count DESC, hit_count DESC, symbol_token, concept_id
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$engine", engine);
        command.Parameters.AddWithValue("$limit", limit);
        for (int index = 0; index < tokens.Length; index++)
            command.Parameters.AddWithValue(parameters[index], tokens[index]);
        using var rows = command.ExecuteReader();
        var symbols = new List<L0PriorSymbolClue>();
        while (rows.Read())
        {
            string id = rows.GetString(1);
            var clue = typed
                ? Symbol(rows.GetString(0), id, rows.GetInt64(2), rows.GetInt64(3), rows.GetString(4),
                    rows.GetString(5), rows.GetString(6), rows.IsDBNull(7) ? null : rows.GetDouble(7))
                : new L0PriorSymbolClue(rows.GetString(0), id, Label(id), rows.GetInt64(2), rows.GetInt64(3));
            if (clue is not null) symbols.Add(clue);
        }
        return symbols.AsReadOnly();
    }

    L0PriorSymbolClue? Symbol(string token, string id, long hits, long materials,
        string kind, string role, string zhLabel, double? confidence)
    {
        if (kind == "unresolved" && role == "unresolved" && confidence is null && zhLabel.Length == 0)
            return new(token, id, Label(id), hits, materials);
        if (materials < 2 || confidence is not (>= 0 and <= 1) || zhLabel.Length == 0 || !IsSafeText(zhLabel, 80)
            || (kind, role) is not (("current" or "max", "core") or ("tuning", "primary"))) return null;
        return new(token, id, conceptLabel?.Invoke(id) is { Length: > 0 } label ? label : zhLabel, hits, materials)
            { Kind = kind, RoleTier = role, Confidence = confidence };
    }

    string Label(string id) => conceptLabel?.Invoke(id) is { Length: > 0 } label ? label : id;

    static string Normalize(string? text) => text is { Length: <= 256 }
        ? text.Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant() : "";

    static bool IsToken(string text) => text.Length is > 0 and <= 64
        && char.IsAsciiLetterLower(text[0])
        && text.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '_');
}
