// SPDX-License-Identifier: GPL-3.0-or-later
namespace CheatL.Core.GamePacks;

/// <summary>
/// Classification of a read-only game asset/config pack backend.
/// UnityAssets / UnrealPak / GodotPck are reserved for future provider plugins (e.g., AssetsTools.NET / CUE4Parse).
/// </summary>
public enum GamePackKind
{
    LooseDirectory,
    ZipArchive,
    UnityAssets,
    UnrealPak,
    GodotPck,
    Custom
}

/// <summary>
/// Supported read-only text/config table formats inside game packs or loose directories.
/// </summary>
public enum GamePackEntryFormat
{
    Unknown,
    Json,
    Xml,
    Ini,
    Lua,
    BraceKv,
    Delimited
}

/// <summary>
/// Strict safety and resource budgets enforced during read-only game-pack indexing.
/// </summary>
public sealed record GamePackIndexBudget(
    int MaxPacks = 24,
    int MaxEntriesPerPack = 4096,
    int MaxParsedEntries = 600,
    int MaxEntryBytes = 512 * 1024,
    long MaxTotalReadBytes = 32L * 1024 * 1024,
    int MaxTimeMs = 2500,
    int MaxDirectoryDepth = 4)
{
    public static GamePackIndexBudget Default { get; } = new();
}

/// <summary>
/// Metadata describing a single readable entry discovered inside a game pack or directory.
/// </summary>
public sealed record GamePackEntry(
    string PackPath,
    string EntryPath,
    long UncompressedBytes,
    GamePackEntryFormat Format,
    int Priority = 0)
{
    public bool IsSizeEstimate { get; init; }
}

/// <summary>
/// A gameplay resource, entity, item, or numeric field prior extracted read-only from game packs.
/// Never grants write permissions or bypasses live verification.
/// </summary>
public sealed record GamePackFieldPrior(
    string NormalizedKey,
    string RawKey,
    string Category,
    int OccurrenceCount,
    string SampleValue,
    string SampleSource,
    string? LocalizationKey = null,
    string? DisplayHint = null);

/// <summary>
/// A read-only entity/item template summary extracted from structured pack configs.
/// </summary>
public sealed record GamePackEntityTemplate(
    string TemplateId,
    string SourceEntry,
    IReadOnlyList<string> ResourceKeys,
    IReadOnlyList<string> NumericKeys);

/// <summary>
/// Bounded read-only index of gameplay identifiers, resource/item IDs, entity templates,
/// and numeric key hints extracted from a game's installation packs and config files.
/// </summary>
public sealed class GamePackIndex
{
    readonly Dictionary<string, GamePackFieldPrior> priorByNormalized;
    readonly Dictionary<string, GamePackFieldPrior> priorByRaw;

    public GamePackIndex(
        string gameRoot,
        IReadOnlyList<string> providerNames,
        IReadOnlyList<string> indexedPacks,
        int examinedEntries,
        int parsedEntries,
        long bytesRead,
        bool limitReached,
        TimeSpan elapsed,
        IReadOnlyList<GamePackFieldPrior> fieldPriors,
        IReadOnlyList<GamePackEntityTemplate> entityTemplates,
        IReadOnlyDictionary<string, string> resourceIds,
        IReadOnlyDictionary<string, string> numericKeyHints)
    {
        GameRoot = gameRoot;
        ProviderNames = providerNames;
        IndexedPacks = indexedPacks;
        ExaminedEntries = examinedEntries;
        ParsedEntries = parsedEntries;
        BytesRead = bytesRead;
        LimitReached = limitReached;
        Elapsed = elapsed;
        FieldPriors = fieldPriors;
        EntityTemplates = entityTemplates;
        ResourceIds = resourceIds;
        NumericKeyHints = numericKeyHints;

        priorByNormalized = new Dictionary<string, GamePackFieldPrior>(StringComparer.OrdinalIgnoreCase);
        priorByRaw = new Dictionary<string, GamePackFieldPrior>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in fieldPriors)
        {
            priorByNormalized.TryAdd(p.NormalizedKey, p);
            priorByRaw.TryAdd(p.RawKey, p);
        }
    }

    public string GameRoot { get; }
    public IReadOnlyList<string> ProviderNames { get; }
    public IReadOnlyList<string> IndexedPacks { get; }
    public int ExaminedEntries { get; }
    public int ParsedEntries { get; }
    public long BytesRead { get; }
    public bool LimitReached { get; }
    public TimeSpan Elapsed { get; }
    public IReadOnlyList<GamePackFieldPrior> FieldPriors { get; }
    public IReadOnlyList<GamePackEntityTemplate> EntityTemplates { get; }
    public IReadOnlyDictionary<string, string> ResourceIds { get; }
    public IReadOnlyDictionary<string, string> NumericKeyHints { get; }
    // ID 1 in an items table is unrelated to ID 1 in a skills table.
    public IReadOnlyDictionary<(string Pack, string Entry, ulong Id),string> TableNames { get; internal init; }
        = new Dictionary<(string,string,ulong),string>();

    public bool TryGetFieldPrior(string fieldNameOrToken, out GamePackFieldPrior? prior)
    {
        prior = null;
        if (string.IsNullOrWhiteSpace(fieldNameOrToken)) return false;
        if (priorByRaw.TryGetValue(fieldNameOrToken, out prior)) return true;
        string normalized = EngineFieldNames.Normalize(fieldNameOrToken);
        if (normalized.Length > 0 && priorByNormalized.TryGetValue(normalized, out prior)) return true;
        string gameplayToken = EngineFieldNames.GameplayToken(fieldNameOrToken);
        if (gameplayToken.Length > 0 && priorByNormalized.TryGetValue(gameplayToken, out prior)) return true;
        return false;
    }

    public bool HasResourceId(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return false;
        if (ResourceIds.ContainsKey(identifier)) return true;
        string normalized = EngineFieldNames.Normalize(identifier);
        return normalized.Length > 0 && ResourceIds.ContainsKey(normalized);
    }

    /// <summary>
    /// Returns a bounded, deterministic list of the highest-signal ASCII resource/stat tokens
    /// suitable for non-invasive injection into local translation context.
    /// </summary>
    public IReadOnlyList<string> TopContextTerms(int maxCount = 16)
    {
        if (maxCount <= 0 || FieldPriors.Count == 0) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var terms = new List<string>(Math.Min(maxCount, FieldPriors.Count));
        foreach (var prior in FieldPriors
            .OrderByDescending(p => p.Category == "resource" ? 3 : p.Category == "stat_key" ? 2 : 1)
            .ThenByDescending(p => p.OccurrenceCount)
            .ThenBy(p => p.RawKey, StringComparer.OrdinalIgnoreCase))
        {
            if (terms.Count >= maxCount) break;
            string clean = prior.RawKey.Trim().ToLowerInvariant();
            if (clean.Length is < 3 or > 32) continue;
            if (!char.IsAsciiLetter(clean[0]) || !clean.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                continue;
            if (seen.Add(clean)) terms.Add(clean);
        }
        return terms;
    }
}

/// <summary>
/// Unified read-only provider contract for enumerating and reading game configuration/asset packs.
/// Phase 1 ships <see cref="ZipGamePackProvider"/> and <see cref="LooseDirectoryGamePackProvider"/>;
/// future providers (e.g. AssetsTools.NET for Unity bundles/assets or CUE4Parse for Unreal .pak/.utoc)
/// plug directly into <see cref="GamePackIndexer"/> by implementing this interface.
/// </summary>
public interface IGamePackProvider
{
    string ProviderId { get; }
    string DisplayName { get; }
    GamePackKind Kind { get; }

    /// <summary>Higher priority providers are queried first.</summary>
    int Priority { get; }

    /// <summary>Quick read-only probe whether this provider has candidate sources under <paramref name="gameRootDirectory"/>.</summary>
    bool CanHandle(string gameRootDirectory);

    /// <summary>Discovers bounded pack archive paths or config roots under <paramref name="gameRootDirectory"/>.</summary>
    IReadOnlyList<string> DiscoverSources(
        string gameRootDirectory,
        GamePackIndexBudget budget,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Enumerates readable config/table entries from a discovered source, invoking <paramref name="onEntry"/>
    /// with a lazy stream opener so unread entries incur zero decompression I/O.
    /// Return false from <paramref name="onEntry"/> to stop enumeration early when budget is reached.
    /// </summary>
    void CollectEntries(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken = default);
}
