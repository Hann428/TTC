using System.Collections.Frozen;

namespace CheatL.Assistant;

public sealed class L0RankingSnapshot
{
    readonly FrozenDictionary<(string, string), L0GenrePriority> priorities;
    readonly FrozenDictionary<(string, string, string), L0ComponentSemantics> components;
    readonly FrozenDictionary<(string, string, string), L0PriorPattern> patterns;
    readonly FrozenDictionary<(string, string), L0EngineTopology> topology;
    readonly FrozenDictionary<(string, string), L0PriorSymbolClue> symbols;

    public L0PriorStatus Status { get; }
    public string? CatalogVersion { get; }
    public bool HasLexicalFieldKeys => SupportsLexicalFieldKeys(CatalogVersion);
    internal static bool SupportsTypedMetadata(string? version) => IsAtLeast(version, 4, 0);
    internal static bool SupportsLexicalFieldKeys(string? version) => IsAtLeast(version, 4, 1);

    static bool IsAtLeast(string? version, int minMajor, int minMinor) =>
        !string.IsNullOrEmpty(version) && version[0] == 'v'
        && Version.TryParse(version.AsSpan(1), out var parsed)
        && (parsed.Major > minMajor || (parsed.Major == minMajor && parsed.Minor >= minMinor));
    public string? Reason { get; }
    public IReadOnlySet<string> Extensions { get; }
    public IReadOnlyList<L0GenreFingerprint> Fingerprints { get; }
    public IReadOnlyList<L0StoragePattern> StoragePatterns { get; }
    public IReadOnlyList<L0ModificationStrategy> ModificationStrategies { get; }

    public IReadOnlyDictionary<string, int> RankingRowCounts => new Dictionary<string, int>
    {
        ["prior_engine_concept_patterns"] = patterns.Count,
        ["prior_symbol_clues"] = symbols.Count,
        ["prior_genre_fingerprints"] = Fingerprints.Count,
        ["prior_genre_concept_priority"] = priorities.Count,
        ["prior_component_field_semantics"] = components.Count,
        ["prior_engine_topology"] = topology.Count,
        ["prior_storage_patterns"] = StoragePatterns.Count,
        ["prior_modification_strategies"] = ModificationStrategies.Count
    };

    internal L0RankingSnapshot(
        IEnumerable<string>? extensions = null,
        IEnumerable<L0GenreFingerprint>? fingerprints = null,
        IEnumerable<L0GenrePriority>? priorities = null,
        IEnumerable<L0ComponentSemantics>? components = null,
        IEnumerable<L0EngineTopology>? topology = null,
        IEnumerable<L0StoragePattern>? storage = null,
        IEnumerable<L0ModificationStrategy>? strategies = null,
        IEnumerable<(string Engine, L0PriorPattern Record)>? patterns = null,
        IEnumerable<(string Engine, L0PriorSymbolClue Record)>? symbols = null,
        string? reason = null,
        string? catalogVersion = null)
    {
        Status = reason is null ? L0PriorStatus.Available : L0PriorStatus.Unavailable;
        CatalogVersion = catalogVersion;
        Reason = reason;
        Extensions = (extensions ?? []).ToFrozenSet(StringComparer.Ordinal);
        Fingerprints = Array.AsReadOnly((fingerprints ?? []).ToArray());
        StoragePatterns = Array.AsReadOnly((storage ?? []).ToArray());
        ModificationStrategies = Array.AsReadOnly((strategies ?? []).ToArray());
        this.priorities = Index(priorities, row => (row.SubGenre, row.ConceptId));
        this.components = Index(components, row => (row.EngineFamily, row.OwnerClassToken, row.FieldToken));
        this.topology = Index(topology, row => (row.EngineFamily, row.NodeToken));
        this.patterns = (patterns ?? []).DistinctBy(row => (row.Engine, row.Record.GenreHint, row.Record.ConceptId))
            .ToFrozenDictionary(row => (row.Engine, row.Record.GenreHint, row.Record.ConceptId), row => row.Record);
        this.symbols = (symbols ?? []).DistinctBy(row => (row.Engine, row.Record.SymbolToken))
            .ToFrozenDictionary(row => (row.Engine, row.Record.SymbolToken), row => row.Record);
    }

    static FrozenDictionary<TKey, TValue> Index<TKey, TValue>(IEnumerable<TValue>? rows, Func<TValue, TKey> key)
        where TKey : notnull => (rows ?? []).DistinctBy(key).ToFrozenDictionary(key);

    internal static L0RankingSnapshot Unavailable(string reason) => new(reason: reason);

    public L0ComponentSemantics? MatchComponent(string engine, string owner, string field)
    {
        engine = L0PriorStore.RankingToken(engine);
        owner = L0PriorStore.RankingToken(owner);
        field = L0PriorStore.RankingToken(field);
        L0ComponentSemantics? Find(string key) => components.GetValueOrDefault((engine, owner, key))
            ?? components.GetValueOrDefault((engine, "*", key))
            ?? components.GetValueOrDefault(("*", owner, key))
            ?? components.GetValueOrDefault(("*", "*", key));
        var exact = Find(field);
        if (exact is not null || !HasLexicalFieldKeys || L0LexicalField.IsCanonical(field)) return exact;
        string lexical = L0LexicalField.FromDisplay(field);
        return lexical.Length == 0 ? null : Find(lexical);
    }

    public L0EngineTopology? MatchTopology(string engine, string node)
    {
        engine = L0PriorStore.RankingToken(engine);
        node = L0PriorStore.RankingToken(node);
        return topology.GetValueOrDefault((engine, node)) ?? topology.GetValueOrDefault(("*", node));
    }

    public L0GenrePriority? GenrePriority(string subGenre, string concept) =>
        priorities.GetValueOrDefault((L0PriorStore.RankingToken(subGenre), concept));

    public L0PriorPattern? LegacyPattern(string engine, string genre, string concept)
    {
        engine = L0PriorStore.RankingToken(engine);
        genre = L0PriorStore.RankingToken(genre);
        return patterns.GetValueOrDefault((engine, genre, concept))
            ?? patterns.GetValueOrDefault((engine, "unknown", concept));
    }

    public L0PriorSymbolClue? LegacySymbol(string engine, string field) =>
        symbols.GetValueOrDefault((L0PriorStore.RankingToken(engine), L0PriorStore.RankingToken(field)));
}
