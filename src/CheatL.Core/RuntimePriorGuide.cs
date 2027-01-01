// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Frozen;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace CheatL.Core;

/// <summary>
/// Strictly read-only, zero-VRAM runtime methodology guide backed by local cross-game
/// <c>priors/l0-prior.sqlite</c> and <c>priors/decision-index.sqlite</c>.
/// Feeds real-trainer structural &amp; semantic priors directly into live engine discovery
/// BEFORE quota truncation (Unity Mono/IL2CPP, Unreal, LuaJIT, GameMaker, Native struct dissect),
/// while failing closed to <see cref="Empty"/> on clean installs without any prior database.
/// </summary>
public sealed class RuntimePriorGuide
{
    const long MaxCatalogBytes = 150_000_000;
    const int MaxRowsPerCatalog = 200_000;
    const int MaxSqlSteps = 60_000_000;
    static readonly string[] Sidecars = ["-wal", "-shm", "-journal"];

    public sealed record FieldPriorEntry(string RoleTier, string ConceptId, string ZhLabel, int MaterialCount, double Confidence);
    public sealed record TopologyPriorEntry(int PriorityBoost, bool IsNoise, int MaterialCount);
    public sealed record StructNeighborHint(string NeighborConcept, string ZhLabel, double ConditionalProb, int DistinctGameCount);
    public sealed record OpcodeRiskHint(string DominantMethod, double SharedFuncRiskRate, double FactionGuardRate, int DistinctGameCount,
        double ZeroDrainRate = 0.0, double MultiplierRate = 0.0);
    public sealed record FeatureDemandEntry(string ConceptSlug, string Category, string DominantMode, int TotalGames,
        int WandGames, int FlingGames, int XiuMasterGames, string DemandTier, int BoostScore, string ZhLabel, string EnLabel);
    public sealed record ZhLexiconEntry(string ZhLabel, string ConceptSlug, int DistinctTrainers, double Confidence);
    public sealed record ActivationHintEntry(string TriggerPattern, int DistinctGames, string ZhHint, string EnHint);

    public static RuntimePriorGuide Empty { get; } = new(
        l0Loaded: false,
        decisionIndexLoaded: false,
        ct31kLoaded: false,
        multiTrainerLoaded: false,
        ownerFieldRules: FrozenDictionary<(string, string, string), FieldPriorEntry>.Empty,
        engineFieldRules: FrozenDictionary<(string, string), FieldPriorEntry>.Empty,
        noiseTokens: FrozenSet<string>.Empty,
        topologyRules: FrozenDictionary<(string, string), TopologyPriorEntry>.Empty,
        gameplayOwnerTokens: FrozenSet<string>.Empty,
        structNeighbors: FrozenDictionary<(string, string, string), StructNeighborHint>.Empty,
        opcodeRisks: FrozenDictionary<string, OpcodeRiskHint>.Empty,
        featureDemands: FrozenDictionary<string, FeatureDemandEntry>.Empty,
        zhLexicon: FrozenDictionary<string, ZhLexiconEntry>.Empty,
        activationHints: FrozenDictionary<string, IReadOnlyList<ActivationHintEntry>>.Empty);

    static readonly object DefaultLock = new();
    static RuntimePriorGuide? defaultInstance;
    public static RuntimePriorGuide Default
    {
        get
        {
            var current = Volatile.Read(ref defaultInstance);
            if (current is not null) return current;
            lock (DefaultLock)
            {
                current = defaultInstance;
                if (current is not null) return current;
                current = Load();
                Volatile.Write(ref defaultInstance, current);
                return current;
            }
        }
    }

    public static RuntimePriorGuide ReloadDefault()
    {
        var reloaded = Load();
        lock (DefaultLock)
        {
            Volatile.Write(ref defaultInstance, reloaded);
        }
        return reloaded;
    }

    readonly FrozenDictionary<(string Engine, string Owner, string Field), FieldPriorEntry> ownerFieldRules;
    readonly FrozenDictionary<(string Engine, string Field), FieldPriorEntry> engineFieldRules;
    readonly FrozenSet<string> noiseTokens;
    readonly FrozenDictionary<(string Engine, string Node), TopologyPriorEntry> topologyRules;
    readonly FrozenSet<string> gameplayOwnerTokens;
    readonly FrozenDictionary<(string Anchor, string Bucket, string ValueType), StructNeighborHint> structNeighbors;
    readonly FrozenDictionary<string, OpcodeRiskHint> opcodeRisks;
    readonly FrozenDictionary<string, FeatureDemandEntry> featureDemands;
    readonly FrozenDictionary<string, ZhLexiconEntry> zhLexicon;
    readonly FrozenDictionary<string, IReadOnlyList<ActivationHintEntry>> activationHints;

    RuntimePriorGuide(
        bool l0Loaded,
        bool decisionIndexLoaded,
        bool ct31kLoaded,
        bool multiTrainerLoaded,
        FrozenDictionary<(string, string, string), FieldPriorEntry> ownerFieldRules,
        FrozenDictionary<(string, string), FieldPriorEntry> engineFieldRules,
        FrozenSet<string> noiseTokens,
        FrozenDictionary<(string, string), TopologyPriorEntry> topologyRules,
        FrozenSet<string> gameplayOwnerTokens,
        FrozenDictionary<(string, string, string), StructNeighborHint> structNeighbors,
        FrozenDictionary<string, OpcodeRiskHint> opcodeRisks,
        FrozenDictionary<string, FeatureDemandEntry> featureDemands,
        FrozenDictionary<string, ZhLexiconEntry> zhLexicon,
        FrozenDictionary<string, IReadOnlyList<ActivationHintEntry>> activationHints)
    {
        L0Loaded = l0Loaded;
        DecisionIndexLoaded = decisionIndexLoaded;
        Ct31kLoaded = ct31kLoaded;
        MultiTrainerLoaded = multiTrainerLoaded;
        this.ownerFieldRules = ownerFieldRules;
        this.engineFieldRules = engineFieldRules;
        this.noiseTokens = noiseTokens;
        this.topologyRules = topologyRules;
        this.gameplayOwnerTokens = gameplayOwnerTokens;
        this.structNeighbors = structNeighbors;
        this.opcodeRisks = opcodeRisks;
        this.featureDemands = featureDemands;
        this.zhLexicon = zhLexicon;
        this.activationHints = activationHints;
    }

    public bool L0Loaded { get; }
    public bool DecisionIndexLoaded { get; }
    public bool Ct31kLoaded { get; }
    public bool MultiTrainerLoaded { get; }
    public bool IsAvailable => L0Loaded || DecisionIndexLoaded || Ct31kLoaded || MultiTrainerLoaded;
    public int OwnerFieldRuleCount => ownerFieldRules.Count;
    public int FieldRuleCount => ownerFieldRules.Count + engineFieldRules.Count;
    public int TopologyRuleCount => topologyRules.Count;
    public int StructCooccurrenceCount => structNeighbors.Count;
    public int OpcodeMotifCount => opcodeRisks.Count;
    public int FeatureDemandCount => featureDemands.Count;
    public int ZhFieldLexiconCount => zhLexicon.Count;
    public int ActivationHintCount => activationHints.Count;

    public static RuntimePriorGuide Load(string? explicitDirectoryOrFile = null)
    {
        string? l0Path = ResolveCatalogPath("l0-prior.sqlite", "CHEATL_L0_PRIOR_PATH", explicitDirectoryOrFile);
        string? decPath = ResolveCatalogPath("decision-index.sqlite", "CHEATL_DECISION_INDEX_PATH", explicitDirectoryOrFile);
        string? ct31kPath = ResolveCatalogPath("ct31k-methodology.sqlite", "CHEATL_CT31K_METHODOLOGY_PATH", explicitDirectoryOrFile);
        string? multiPath = ResolveCatalogPath("multi-trainer-methodology.sqlite", "CHEATL_MULTI_TRAINER_METHODOLOGY_PATH", explicitDirectoryOrFile);
        if (l0Path is null && decPath is null && ct31kPath is null && multiPath is null)
            return Empty;

        var ownerRules = new Dictionary<(string, string, string), FieldPriorEntry>();
        var fieldRules = new Dictionary<(string, string), FieldPriorEntry>();
        var noise = new HashSet<string>(StringComparer.Ordinal);
        var topology = new Dictionary<(string, string), TopologyPriorEntry>();
        var owners = new HashSet<string>(StringComparer.Ordinal);
        var neighbors = new Dictionary<(string, string, string), StructNeighborHint>();
        var opcodes = new Dictionary<string, OpcodeRiskHint>(StringComparer.Ordinal);
        var demands = new Dictionary<string, FeatureDemandEntry>(StringComparer.Ordinal);
        var zhLex = new Dictionary<string, ZhLexiconEntry>(StringComparer.Ordinal);
        var actHints = new Dictionary<string, List<ActivationHintEntry>>(StringComparer.Ordinal);

        // Publish a source only after the last query succeeds. A corrupt optional table must
        // neither leak its earlier rows nor erase stronger rules from a healthy catalog.
        bool l0Ok = ReadCatalog(l0Path, p => TryLoadL0Prior(p, ownerRules, fieldRules, noise, topology, owners));
        if (!l0Ok)
        {
            ownerRules.Clear();
            fieldRules.Clear();
            noise.Clear();
            topology.Clear();
            owners.Clear();
        }
        bool decOk = ReadCatalog(decPath, p => TryLoadDecisionIndex(p, neighbors, opcodes));
        if (!decOk)
        {
            neighbors.Clear();
            opcodes.Clear();
        }

        var layer = new RuleLayer();
        bool ct31kOk = ReadCatalog(ct31kPath, p => TryLoadCt31kMethodology(p, layer.OwnerRules,
            layer.FieldRules, layer.Noise, layer.Topology, layer.Owners, layer.Neighbors, layer.Opcodes));
        if (ct31kOk) Merge(layer);
        layer = new RuleLayer();
        bool multiOk = ReadCatalog(multiPath, p => TryLoadMultiTrainerMethodology(p, layer.OwnerRules,
            layer.FieldRules, layer.Topology, layer.Owners, layer.Opcodes, demands, zhLex, actHints));
        if (multiOk) Merge(layer);
        else
        {
            demands.Clear();
            zhLex.Clear();
            actHints.Clear();
        }

        void Merge(RuleLayer incoming)
        {
            MergeStronger(ownerRules, incoming.OwnerRules, x => x.MaterialCount);
            MergeStronger(fieldRules, incoming.FieldRules, x => x.MaterialCount);
            MergeStronger(topology, incoming.Topology, x => x.MaterialCount);
            MergeStronger(neighbors, incoming.Neighbors, x => x.DistinctGameCount);
            MergeStronger(opcodes, incoming.Opcodes, x => x.DistinctGameCount);
            owners.UnionWith(incoming.Owners);
            noise.UnionWith(incoming.Noise);
        }
        if (!l0Ok && !decOk && !ct31kOk && !multiOk)
            return Empty;

        return new RuntimePriorGuide(
            l0Ok,
            decOk,
            ct31kOk,
            multiOk,
            ownerRules.ToFrozenDictionary(),
            fieldRules.ToFrozenDictionary(),
            noise.ToFrozenSet(StringComparer.Ordinal),
            topology.ToFrozenDictionary(),
            owners.ToFrozenSet(StringComparer.Ordinal),
            neighbors.ToFrozenDictionary(),
            opcodes.ToFrozenDictionary(StringComparer.Ordinal),
            demands.ToFrozenDictionary(StringComparer.Ordinal),
            zhLex.ToFrozenDictionary(StringComparer.Ordinal),
            actHints.ToFrozenDictionary(kv => kv.Key, kv => (IReadOnlyList<ActivationHintEntry>)kv.Value.AsReadOnly(), StringComparer.Ordinal));
    }

    /// <summary>
    /// Computes a bounded discovery-time score adjustment for a candidate field using real-trainer priors
    /// BEFORE quota truncation. Returns 0 when unavailable or neutral.
    /// </summary>
    public int ScoreFieldBoost(string engineFamily, string? ownerClassName, string fieldName)
    {
        if ((!L0Loaded && !Ct31kLoaded && !MultiTrainerLoaded) || string.IsNullOrWhiteSpace(fieldName))
            return 0;

        string fieldTok = NormalizeToken(fieldName);
        if (fieldTok.Length < 2)
            return 0;
        string ownerTok = NormalizeToken(ownerClassName);
        string eng = NormalizeEngine(engineFamily);

        // 1. Exact (engine, owner, field) or (*, owner, field) match from real trainer corpus
        string? stripped = StripLeadingPrefix(fieldTok);
        if (ownerTok.Length >= 2)
        {
            if (TryLookupOwnerField(eng, ownerTok, fieldTok, out var exact))
                return RoleToBoost(exact.RoleTier, isExactOwner: true);
            if (stripped is not null && TryLookupOwnerField(eng, ownerTok, stripped, out var strippedExact))
                return RoleToBoost(strippedExact.RoleTier, isExactOwner: true);
        }

        // 2. Engine-scoped or cross-engine field token match (prior_component_field_semantics + prior_symbol_clues + native lexicon)
        if (TryLookupField(eng, fieldTok, out var rule))
            return RoleToBoost(rule.RoleTier, isExactOwner: false);

        // 3. Compound token fallback: check meaningful tail/stem token (e.g. "m_currentStamina" -> "currentstamina" / "stamina")
        if (stripped is not null && TryLookupField(eng, stripped, out var strippedRule))
            return RoleToBoost(strippedRule.RoleTier, isExactOwner: false);

        if (noiseTokens.Contains(fieldTok))
            return -18;

        return 0;
    }

    /// <summary>
    /// Computes a discovery-time traversal priority boost for a class / child-object / table name
    /// using <c>prior_engine_topology</c> and known gameplay owner tokens from real trainers.
    /// </summary>
    public int ScoreOwnerTopologyBoost(string engineFamily, string? classOrFieldName)
    {
        if ((!L0Loaded && !Ct31kLoaded && !MultiTrainerLoaded) || string.IsNullOrWhiteSpace(classOrFieldName))
            return 0;

        string eng = NormalizeEngine(engineFamily);
        var parts = SplitNormalizedTokens(classOrFieldName).ToArray();
        var candidates = new List<string>(parts.Length * 2 + 1);
        string full = NormalizeToken(classOrFieldName);
        if (full.Length >= 2) candidates.Add(full);
        for (int i = 0; i < parts.Length; i++)
        {
            candidates.Add(parts[i]);
            if (i + 1 < parts.Length)
                candidates.Add(parts[i] + parts[i + 1]);
        }

        int best = 0;
        foreach (string tok in candidates)
        {
            if (TryLookupTopology(eng, tok, out var topo))
            {
                if (topo.IsNoise)
                    return -25;
                int boost = Math.Clamp(topo.PriorityBoost, -25, 25);
                if (boost > best) best = boost;
            }
            else if (gameplayOwnerTokens.Contains(tok) && best < 12)
            {
                best = 12;
            }
        }
        return best;
    }

    /// <summary>
    /// Predicts the most likely sibling gameplay concept at <paramref name="relativeOffset"/> from an anchor
    /// field in a native C++ struct using <c>decision-index.sqlite!struct_cooccurrence</c>.
    /// </summary>
    public StructNeighborHint? PredictNativeStructNeighbor(string anchorConcept, int relativeOffset, string valueType)
    {
        if ((!DecisionIndexLoaded && !Ct31kLoaded) || string.IsNullOrWhiteSpace(anchorConcept) || relativeOffset == 0)
            return null;

        string anchor = NormalizeAnchorConcept(anchorConcept);
        string? bucket = OffsetToBucket(relativeOffset);
        if (anchor.Length == 0 || bucket is null)
            return null;

        if (!string.IsNullOrWhiteSpace(valueType)
            && structNeighbors.TryGetValue((anchor, bucket, valueType), out var typed))
            return typed;

        return structNeighbors.TryGetValue((anchor, bucket, "Any"), out var any) ? any : null;
    }

    /// <summary>
    /// Looks up real-trainer shared-function &amp; faction-guard risk for a captured x64 write instruction
    /// using <c>decision-index.sqlite!opcode_motifs</c>.
    /// </summary>
    public OpcodeRiskHint? QueryOpcodeRisk(string mnemonic, string? operandShape = null)
    {
        if ((!DecisionIndexLoaded && !Ct31kLoaded && !MultiTrainerLoaded) || string.IsNullOrWhiteSpace(mnemonic))
            return null;

        string m = mnemonic.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(operandShape))
        {
            string opKey = $"op|{m}:{operandShape.Trim().ToLowerInvariant()}";
            if (opcodeRisks.TryGetValue(opKey, out var exact))
                return exact;
        }
        return opcodeRisks.TryGetValue($"mnem|{m}", out var fallback) ? fallback : null;
    }

    /// <summary>
    /// Looks up a cross-trainer Chinese player-friendly label from <c>multi-trainer-methodology.sqlite!zh_field_lexicon</c>
    /// (mined across Wand, FLiNG, and XiuMaster with distinct_trainers >= 3 and high confidence).
    /// Intended strictly as a last-resort fallback before emitting "待译".
    /// </summary>
    public string? TryResolveZhPlayerLabel(string? fieldName)
    {
        if (!MultiTrainerLoaded || string.IsNullOrWhiteSpace(fieldName))
            return null;

        string tok = NormalizeToken(fieldName);
        if (tok.Length < 2)
            return null;
        if (zhLexicon.TryGetValue(tok, out var exact) && exact.Confidence >= 0.65 && exact.DistinctTrainers >= 3)
            return exact.ZhLabel;

        string? stripped = StripLeadingPrefix(tok);
        if (stripped is not null && zhLexicon.TryGetValue(stripped, out var stem) && stem.Confidence >= 0.65 && stem.DistinctTrainers >= 3)
            return stem.ZhLabel;

        return null;
    }

    // Only exact semantic terms. Demand is descriptive, never an authorization or storage binding.
    public static string? DemandSlug(string? field)
    {
        if (string.IsNullOrWhiteSpace(field) || field.Length > 256) return null;
        return EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(field)) switch
        {
            "life" or "currentlife" or "health" or "hp" or "currenthealth" or "currenthp" or "生命" or "生命值" or "血量" => "health",
            "maxhealth" or "maxhp" or "maxlife" => "max_health",
            "mana" or "currentmana" or "mp" or "法力" => "mana",
            "shield" or "currentshield" or "护盾" => "shield",
            "stamina" or "currentstamina" or "体力" => "stamina",
            "money" or "gold" or "coins" or "currency" or "金币" or "金钱" => "money",
            "ammo" or "ammunition" or "弹药" => "ammo",
            "damage" => "damage",
            "inventory" or "items" or "itemcount" or "背包" or "道具" => "items_inventory",
            "exp" or "xp" or "experience" or "level" => "exp_level",
            "skillpoints" => "skill_points",
            "行动点" or "移动点" or "movementpoints" or "actionpoints" => "action_points",
            "兵种数量" or "troopcount" => "troops_army",
            "刷新次数" or "reroll" or "rerollcharges" => "reroll_charges",
            "population" or "happiness" or "satisfaction" => "population_city",
            "resources" or "wood" or "stone" or "iron" or "food" or "mithril" or "soulstone" or "资源" => "resources",
            "stealth" => "stealth",
            "durability" => "durability",
            "jumpheight" => "jump_height",
            "weightcapacity" or "carryweight" => "weight_capacity",
            "techpoints" or "researchpoints" => "research_tech",
            "cooldown" => "cooldown",
            "oxygen" => "oxygen",
            "droprate" or "dropchance" => "drop_rate",
            "gamespeed" => "game_speed",
            "energy" => "energy",
            "movespeed" => "move_speed",
            _ => null
        };
    }

    /// <summary>
    /// Returns cross-trainer feature demand statistics (Wand + FLiNG + XiuMaster) for a canonical concept slug.
    /// </summary>
    public FeatureDemandEntry? QueryConceptDemand(string conceptSlug)
    {
        if (!MultiTrainerLoaded || string.IsNullOrWhiteSpace(conceptSlug))
            return null;
        return featureDemands.TryGetValue(conceptSlug.Trim().ToLowerInvariant(), out var entry) ? entry : null;
    }

    /// <summary>
    /// Returns generalized cross-game activation timing/safety hints mined from Wand instructions and FLiNG Notes.
    /// </summary>
    public IReadOnlyList<ActivationHintEntry> QueryActivationHints(string conceptSlug)
    {
        if (!MultiTrainerLoaded || string.IsNullOrWhiteSpace(conceptSlug))
            return Array.Empty<ActivationHintEntry>();
        return activationHints.TryGetValue(conceptSlug.Trim().ToLowerInvariant(), out var list)
            ? list
            : Array.Empty<ActivationHintEntry>();
    }

    bool TryLookupOwnerField(string eng, string owner, string field, out FieldPriorEntry entry)
    {
        if (ownerFieldRules.TryGetValue((eng, owner, field), out entry!)) return true;
        if (eng.StartsWith("unity_", StringComparison.Ordinal) && ownerFieldRules.TryGetValue(("unity", owner, field), out entry!)) return true;
        return ownerFieldRules.TryGetValue(("*", owner, field), out entry!);
    }

    bool TryLookupField(string eng, string field, out FieldPriorEntry entry)
    {
        if (engineFieldRules.TryGetValue((eng, field), out entry!)) return true;
        if (eng.StartsWith("unity_", StringComparison.Ordinal) && engineFieldRules.TryGetValue(("unity", field), out entry!)) return true;
        return engineFieldRules.TryGetValue(("*", field), out entry!);
    }

    bool TryLookupTopology(string eng, string node, out TopologyPriorEntry entry)
    {
        if (topologyRules.TryGetValue((eng, node), out entry!)) return true;
        if (eng.StartsWith("unity_", StringComparison.Ordinal) && topologyRules.TryGetValue(("unity", node), out entry!)) return true;
        return topologyRules.TryGetValue(("*", node), out entry!);
    }

    static int RoleToBoost(string roleTier, bool isExactOwner) => roleTier switch
    {
        "core" => isExactOwner ? 28 : 18,
        "primary" => isExactOwner ? 18 : 10,
        "secondary" => isExactOwner ? 8 : 4,
        "noise" => -20,
        _ => 0
    };

    sealed class RuleLayer
    {
        public readonly Dictionary<(string,string,string),FieldPriorEntry> OwnerRules = new();
        public readonly Dictionary<(string,string),FieldPriorEntry> FieldRules = new();
        public readonly Dictionary<(string,string),TopologyPriorEntry> Topology = new();
        public readonly Dictionary<(string,string,string),StructNeighborHint> Neighbors = new();
        public readonly Dictionary<string,OpcodeRiskHint> Opcodes = new(StringComparer.Ordinal);
        public readonly HashSet<string> Noise = new(StringComparer.Ordinal);
        public readonly HashSet<string> Owners = new(StringComparer.Ordinal);
    }

    static void MergeStronger<K,V>(Dictionary<K,V> target, Dictionary<K,V> incoming, Func<V,int> weight)
        where K : notnull
    {
        foreach (var (key,value) in incoming)
            if (!target.TryGetValue(key, out var existing) || weight(value) > weight(existing))
                target[key] = value;
    }

    static bool ReadCatalog(string? path, Func<string,bool> read)
    {
        if (path is null) return false;
        try
        {
            using var lease = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[100];
            lease.ReadExactly(header);
            if (!header[..16].SequenceEqual("SQLite format 3\0"u8)) return false;
            int page = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(header[16..]);
            if (page == 1) page = 65536;
            if (page < 512 || (page & (page - 1)) != 0 || lease.Length % page != 0) return false;
            return ValidateLocalFile(path) != null && read(path) && ValidateLocalFile(path) != null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    static bool TryLoadL0Prior(
        string path,
        Dictionary<(string, string, string), FieldPriorEntry> ownerRules,
        Dictionary<(string, string), FieldPriorEntry> fieldRules,
        HashSet<string> noise,
        Dictionary<(string, string), TopologyPriorEntry> topology,
        HashSet<string> owners)
    {
        try
        {
            using var conn = OpenReadOnly(path);
            int remainingRows = MaxRowsPerCatalog;
            if (!HasVersion(conn, "build_metadata", "cheatl.l0_prior/1") ||
                !TableExists(conn, "prior_component_field_semantics") || !TableExists(conn, "prior_symbol_clues"))
                return false;

            // 1. prior_component_field_semantics (28k+ real trainer rows)
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT lower(engine_family), lower(owner_class_token), lower(field_token),
                           coalesce(concept_id, ''), coalesce(zh_label, ''), lower(role_tier),
                           coalesce(material_count, 0), coalesce(confidence, 0.5)
                    FROM main.prior_component_field_semantics
                    WHERE length(field_token) BETWEEN 2 AND 64
                      AND role_tier IN ('core', 'primary', 'secondary', 'noise')
                      AND (material_count >= 2 OR owner_class_token != '*')
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string eng = NormalizeEngine(r.GetString(0));
                    string own = NormalizeToken(r.GetString(1));
                    string fld = NormalizeToken(r.GetString(2));
                    if (fld.Length < 2) continue;
                    string cid = r.GetString(3);
                    string zh = r.GetString(4);
                    string role = r.GetString(5);
                    int mat = r.GetInt32(6);
                    double conf = r.GetDouble(7);
                    var entry = new FieldPriorEntry(role, cid, zh, mat, conf);

                    if (r.GetString(1) != "*" && own.Length >= 2)
                    {
                        var k = (eng, own, fld);
                        if (!ownerRules.TryGetValue(k, out var ex) || mat > ex.MaterialCount)
                            ownerRules[k] = entry;
                        if (role is "core" or "primary")
                            owners.Add(own);
                    }
                    else
                    {
                        var k = (eng, fld);
                        if (!fieldRules.TryGetValue(k, out var ex) || mat > ex.MaterialCount)
                            fieldRules[k] = entry;
                    }
                }
            }

            // 2. prior_symbol_clues (engine-scoped symbol clues from real trainers)
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT lower(engine_family), lower(symbol_token), coalesce(concept_id, ''),
                           coalesce(zh_label, ''), lower(coalesce(role_tier, 'primary')),
                           coalesce(material_count, 0), coalesce(confidence, 0.5)
                    FROM main.prior_symbol_clues
                    WHERE length(symbol_token) BETWEEN 2 AND 64
                      AND material_count >= 2
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string eng = NormalizeEngine(r.GetString(0));
                    string tok = NormalizeToken(r.GetString(1));
                    if (tok.Length < 2) continue;
                    string role = r.GetString(4);
                    if (role is not ("core" or "primary" or "secondary" or "noise"))
                        role = "primary";
                    int mat = r.GetInt32(5);
                    var entry = new FieldPriorEntry(role, r.GetString(2), r.GetString(3), mat, r.GetDouble(6));
                    var k = (eng, tok);
                    if (!fieldRules.TryGetValue(k, out var ex) || mat > ex.MaterialCount)
                        fieldRules[k] = entry;
                }
            }

            // 3. prior_native_field_lexicon (1,654 gameplay + 761 noise tokens)
            if (TableExists(conn, "prior_native_field_lexicon"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(field_token), coalesce(zh_label, ''), lower(coalesce(role_tier, 'primary')),
                           coalesce(is_noise, 0), coalesce(material_count, 0)
                    FROM main.prior_native_field_lexicon
                    WHERE length(field_token) BETWEEN 2 AND 64 AND material_count >= 2
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string tok = NormalizeToken(r.GetString(0));
                    if (tok.Length < 2) continue;
                    bool isNoise = r.GetInt32(3) != 0;
                    int mat = r.GetInt32(4);
                    if (isNoise)
                    {
                        noise.Add(tok);
                        continue;
                    }
                    string role = r.GetString(2);
                    if (role is not ("core" or "primary" or "secondary"))
                        role = "primary";
                    var k = ("*", tok);
                    if (!fieldRules.TryGetValue(k, out var ex) || mat > ex.MaterialCount)
                        fieldRules[k] = new FieldPriorEntry(role, "", r.GetString(1), mat, 0.7);
                }
            }

            // 4. prior_engine_topology (39 cross-engine topology nodes)
            if (TableExists(conn, "prior_engine_topology"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(engine_family), lower(node_token), cast(round(coalesce(priority_boost, 0)) as integer),
                           coalesce(is_noise, 0), coalesce(material_count, 0)
                    FROM main.prior_engine_topology
                    WHERE length(node_token) BETWEEN 2 AND 64
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string eng = NormalizeEngine(r.GetString(0));
                    string node = NormalizeToken(r.GetString(1));
                    if (node.Length < 2) continue;
                    var entry = new TopologyPriorEntry(r.GetInt32(2), r.GetInt32(3) != 0, r.GetInt32(4));
                    var k = (eng, node);
                    if (!topology.TryGetValue(k, out var ex) || entry.MaterialCount > ex.MaterialCount)
                        topology[k] = entry;
                }
            }

            return fieldRules.Count > 0 || ownerRules.Count > 0 || topology.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    static bool TryLoadDecisionIndex(
        string path,
        Dictionary<(string, string, string), StructNeighborHint> neighbors,
        Dictionary<string, OpcodeRiskHint> opcodes)
    {
        try
        {
            using var conn = OpenReadOnly(path);
            int remainingRows = MaxRowsPerCatalog;
            if (!HasVersion(conn, "index_metadata", "decision_index/1") ||
                !TableExists(conn, "struct_cooccurrence") || !TableExists(conn, "opcode_motifs"))
                return false;

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT lower(anchor_concept), lower(neighbor_concept), lower(offset_bucket),
                           value_type, coalesce(distinct_game_count, 0), coalesce(conditional_prob, 0.0)
                    FROM main.struct_cooccurrence
                    WHERE distinct_game_count >= 5 AND conditional_prob >= 0.25
                      AND anchor_concept != neighbor_concept
                    ORDER BY conditional_prob DESC, distinct_game_count DESC
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string anchor = r.GetString(0);
                    string neighbor = r.GetString(1);
                    string bucket = r.GetString(2);
                    string vtype = r.GetString(3);
                    int games = r.GetInt32(4);
                    double prob = r.GetDouble(5);
                    var key = (anchor, bucket, vtype);
                    if (!neighbors.ContainsKey(key))
                        neighbors[key] = new StructNeighborHint(neighbor, ConceptKeyToZhLabel(neighbor), prob, games);
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT lower(motif_key), coalesce(dominant_method, ''),
                           coalesce(shared_func_risk_rate, 0.0), coalesce(faction_guard_rate, 0.0),
                           coalesce(distinct_game_count, 0)
                    FROM main.opcode_motifs
                    WHERE distinct_game_count >= 10
                      AND (motif_key LIKE 'mnem|%' OR motif_key LIKE 'op|%')
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string key = r.GetString(0);
                    if (!opcodes.ContainsKey(key))
                        opcodes[key] = new OpcodeRiskHint(r.GetString(1), r.GetDouble(2), r.GetDouble(3), r.GetInt32(4));
                }
            }

            return neighbors.Count > 0 || opcodes.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    static bool TryLoadCt31kMethodology(
        string path,
        Dictionary<(string, string, string), FieldPriorEntry> ownerRules,
        Dictionary<(string, string), FieldPriorEntry> fieldRules,
        HashSet<string> noise,
        Dictionary<(string, string), TopologyPriorEntry> topology,
        HashSet<string> owners,
        Dictionary<(string, string, string), StructNeighborHint> neighbors,
        Dictionary<string, OpcodeRiskHint> opcodes)
    {
        try
        {
            using var conn = OpenReadOnly(path);
            int remainingRows = MaxRowsPerCatalog;
            if (!HasVersion(conn, "build_metadata", "cheatl.ct31k_methodology/1") || !TableExists(conn, "ct_owner_field_priors"))
                return false;

            int loaded = 0;

            // 1. ct_owner_field_priors (cross-game real-trainer (engine, owner, field) pairs, distinct_files >= 3)
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT lower(engine_family), lower(owner_class_token), lower(field_token),
                           lower(role_tier), coalesce(concept_hint, ''), distinct_files
                    FROM main.ct_owner_field_priors
                    WHERE distinct_files >= 3
                      AND (role_tier IN ('core', 'primary', 'noise') AND (concept_hint != '' OR role_tier = 'noise'))
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string eng = NormalizeEngine(r.GetString(0));
                    string own = NormalizeToken(r.GetString(1));
                    string fld = NormalizeToken(r.GetString(2));
                    if (own.Length < 3 || fld.Length < 2) continue;
                    string role = r.GetString(3);
                    string concept = r.GetString(4);
                    int files = r.GetInt32(5);
                    var entry = new FieldPriorEntry(role, concept, ConceptKeyToZhLabel(concept), files, 0.75);
                    var key = (eng, own, fld);
                    if (!ownerRules.TryGetValue(key, out var ex) || files > ex.MaterialCount)
                        ownerRules[key] = entry;
                    if (role is "core" or "primary" && files >= 5)
                        owners.Add(own);
                    loaded++;
                }
            }

            // 2. ct_class_topology_priors (cross-game real-trainer class/component topology nodes)
            if (TableExists(conn, "ct_class_topology_priors"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(engine_family), lower(class_token), priority_boost, is_noise, distinct_files
                    FROM main.ct_class_topology_priors
                    WHERE distinct_files >= 5
                      AND (is_noise = 1 OR role_kind != 'gameplay_owner')
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string eng = NormalizeEngine(r.GetString(0));
                    string cls = NormalizeToken(r.GetString(1));
                    if (cls.Length < 3) continue;
                    var entry = new TopologyPriorEntry(r.GetInt32(2), r.GetInt32(3) != 0, r.GetInt32(4));
                    var key = (eng, cls);
                    if (!topology.TryGetValue(key, out var ex) || entry.MaterialCount > ex.MaterialCount)
                        topology[key] = entry;
                    loaded++;
                }
            }

            // 3. ct_field_lexicon_priors (cross-game field vocabulary with concept/noise classification)
            if (TableExists(conn, "ct_field_lexicon_priors"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(engine_family), lower(field_token), coalesce(dominant_concept, ''),
                           lower(role_tier), distinct_files, is_noise
                    FROM main.ct_field_lexicon_priors
                    WHERE distinct_files >= 5
                      AND (dominant_concept != '' OR is_noise = 1)
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string eng = NormalizeEngine(r.GetString(0));
                    string fld = NormalizeToken(r.GetString(1));
                    if (fld.Length < 2) continue;
                    string concept = r.GetString(2);
                    string role = r.GetString(3);
                    int files = r.GetInt32(4);
                    bool isNoise = r.GetInt32(5) != 0;
                    if (isNoise)
                    {
                        noise.Add(fld);
                    }
                    else if (role is "core" or "primary")
                    {
                        var key = (eng, fld);
                        if (!fieldRules.TryGetValue(key, out var ex) || files > ex.MaterialCount)
                            fieldRules[key] = new FieldPriorEntry(role, concept, ConceptKeyToZhLabel(concept), files, 0.72);
                    }
                    loaded++;
                }
            }

            // 4. ct_struct_cooccurrence (mined from real CE <Structure> + multi-level pointer siblings)
            if (TableExists(conn, "ct_struct_cooccurrence"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(anchor_concept), lower(neighbor_concept), lower(offset_bucket),
                           value_type, distinct_files, conditional_prob
                    FROM main.ct_struct_cooccurrence
                    WHERE distinct_files >= 5 AND conditional_prob >= 0.25
                      AND anchor_concept != neighbor_concept
                    ORDER BY conditional_prob DESC, distinct_files DESC
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    var key = (r.GetString(0), r.GetString(2), r.GetString(3));
                    var hint = new StructNeighborHint(r.GetString(1), ConceptKeyToZhLabel(r.GetString(1)), r.GetDouble(5), r.GetInt32(4));
                    if (!neighbors.TryGetValue(key, out var ex) || hint.DistinctGameCount > ex.DistinctGameCount)
                        neighbors[key] = hint;
                    loaded++;
                }
            }

            // 5. ct_opcode_motifs (empirical shared-func, faction-guard, zero-drain & multiplier rates from 22k+ .ct)
            if (TableExists(conn, "ct_opcode_motifs"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(motif_key), dominant_method, shared_func_risk_rate, faction_guard_rate,
                           zero_drain_rate, multiplier_rate, distinct_files
                    FROM main.ct_opcode_motifs
                    WHERE distinct_files >= 10
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string key = r.GetString(0);
                    var hint = new OpcodeRiskHint(
                        r.GetString(1), r.GetDouble(2), r.GetDouble(3), r.GetInt32(6),
                        r.GetDouble(4), r.GetDouble(5));
                    if (!opcodes.TryGetValue(key, out var ex) || hint.DistinctGameCount > ex.DistinctGameCount)
                        opcodes[key] = hint;
                    loaded++;
                }
            }

            return loaded > 0;
        }
        catch
        {
            return false;
        }
    }

    static bool TryLoadMultiTrainerMethodology(
        string path,
        Dictionary<(string, string, string), FieldPriorEntry> ownerRules,
        Dictionary<(string, string), FieldPriorEntry> fieldRules,
        Dictionary<(string, string), TopologyPriorEntry> topology,
        HashSet<string> owners,
        Dictionary<string, OpcodeRiskHint> opcodes,
        Dictionary<string, FeatureDemandEntry> demands,
        Dictionary<string, ZhLexiconEntry> zhLex,
        Dictionary<string, List<ActivationHintEntry>> actHints)
    {
        try
        {
            using var conn = OpenReadOnly(path);
            int remainingRows = MaxRowsPerCatalog;
            if (!HasVersion(conn, "build_metadata", "cheatl.multi_trainer_methodology/1") || !TableExists(conn, "trainer_feature_demand"))
                return false;

            int loaded = 0;

            // 1. trainer_feature_demand (Wand + FLiNG + XiuMaster fused demand weights)
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT lower(concept_slug), lower(canonical_category), lower(dominant_mode),
                           total_games, wand_games, fling_games, xiumaster_games,
                           lower(demand_tier), boost_score, zh_player_label, en_player_label
                    FROM main.trainer_feature_demand
                    WHERE total_games >= 3
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string slug = r.GetString(0);
                    demands[slug] = new FeatureDemandEntry(
                        slug, r.GetString(1), r.GetString(2),
                        r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6),
                        r.GetString(7), r.GetInt32(8), r.GetString(9), r.GetString(10));
                    loaded++;
                }
            }

            // 2. zh_field_lexicon (XiuMaster + Wand/FLiNG canonical Chinese player labels & discovery field rules)
            if (TableExists(conn, "zh_field_lexicon"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(field_token), zh_label, lower(coalesce(concept_slug, '')),
                           distinct_trainers, confidence
                    FROM main.zh_field_lexicon
                    WHERE distinct_trainers >= 3 AND length(field_token) BETWEEN 2 AND 48
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string fld = NormalizeToken(r.GetString(0));
                    if (fld.Length < 2) continue;
                    string zh = r.GetString(1);
                    string slug = r.GetString(2);
                    int cnt = r.GetInt32(3);
                    double conf = r.GetDouble(4);
                    zhLex[fld] = new ZhLexiconEntry(zh, slug, cnt, conf);
                    if (demands.TryGetValue(slug, out var dem))
                    {
                        var key = ("*", fld);
                        if (!fieldRules.TryGetValue(key, out var ex) || dem.TotalGames > ex.MaterialCount)
                            fieldRules[key] = new FieldPriorEntry(dem.DemandTier, slug, zh, dem.TotalGames, conf);
                    }
                    loaded++;
                }
            }

            // 3. script_owner_field_priors (XiuMaster .CT + raw .cea/.lua + open-source mods, gameplay-concept-backed only)
            if (TableExists(conn, "script_owner_field_priors"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(engine_family), lower(owner_class_token), lower(field_token),
                           lower(role_tier), coalesce(concept_id, ''), distinct_files
                    FROM main.script_owner_field_priors
                    WHERE distinct_files >= 3 AND concept_id != ''
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string eng = NormalizeEngine(r.GetString(0));
                    string own = NormalizeToken(r.GetString(1));
                    string fld = NormalizeToken(r.GetString(2));
                    if (own.Length < 3 || fld.Length < 2) continue;
                    string role = r.GetString(3);
                    string concept = r.GetString(4);
                    int files = r.GetInt32(5);
                    string zh = demands.TryGetValue(concept, out var dem) ? dem.ZhLabel : ConceptKeyToZhLabel(concept);
                    var key = (eng, own, fld);
                    if (!ownerRules.TryGetValue(key, out var ex) || files > ex.MaterialCount)
                        ownerRules[key] = new FieldPriorEntry(role, concept, zh, files, 0.78);
                    if (role is "core" or "primary" && files >= 4)
                        owners.Add(own);
                    loaded++;
                }
            }

            // 4. script_class_topology_priors
            if (TableExists(conn, "script_class_topology_priors"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(engine_family), lower(class_token), priority_boost, is_noise, distinct_files
                    FROM main.script_class_topology_priors
                    WHERE distinct_files >= 3 AND (is_noise = 1 OR role_kind != 'gameplay_owner')
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string eng = NormalizeEngine(r.GetString(0));
                    string cls = NormalizeToken(r.GetString(1));
                    if (cls.Length < 3) continue;
                    var entry = new TopologyPriorEntry(r.GetInt32(2), r.GetInt32(3) != 0, r.GetInt32(4));
                    var key = (eng, cls);
                    if (!topology.TryGetValue(key, out var ex) || entry.MaterialCount > ex.MaterialCount)
                        topology[key] = entry;
                    loaded++;
                }
            }

            // 5. script_opcode_motifs
            if (TableExists(conn, "script_opcode_motifs"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(motif_key), dominant_method, shared_func_risk_rate, faction_guard_rate,
                           zero_drain_rate, multiplier_rate, distinct_files
                    FROM main.script_opcode_motifs
                    WHERE distinct_files >= 5
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string key = r.GetString(0);
                    var hint = new OpcodeRiskHint(
                        r.GetString(1), r.GetDouble(2), r.GetDouble(3), r.GetInt32(6),
                        r.GetDouble(4), r.GetDouble(5));
                    if (!opcodes.TryGetValue(key, out var ex) || hint.DistinctGameCount > ex.DistinctGameCount)
                        opcodes[key] = hint;
                    loaded++;
                }
            }

            // 6. trainer_activation_hints (Wand instructions + FLiNG Notes generalized cross-game mechanics)
            if (TableExists(conn, "trainer_activation_hints"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT lower(concept_slug), trigger_pattern, distinct_games, zh_hint, en_hint
                    FROM main.trainer_activation_hints
                    WHERE distinct_games >= 5
                    ORDER BY distinct_games DESC
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (--remainingRows < 0) return false;
                    string slug = r.GetString(0);
                    if (!actHints.TryGetValue(slug, out var list))
                    {
                        list = new List<ActivationHintEntry>();
                        actHints[slug] = list;
                    }
                    list.Add(new ActivationHintEntry(r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4)));
                    loaded++;
                }
            }

            return loaded > 0;
        }
        catch
        {
            return false;
        }
    }

    static bool HasVersion(SqliteConnection conn, string metadata, string expected)
    {
        if (!TableExists(conn, metadata)) return false;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = metadata == "index_metadata"
            ? "SELECT value FROM main.index_metadata WHERE key='schema_version' LIMIT 2"
            : "SELECT value FROM main.build_metadata WHERE key='schema_version' LIMIT 2";
        using var reader = cmd.ExecuteReader();
        return reader.Read() && reader.GetValue(0) is string version && version == expected && !reader.Read();
    }

    static bool TableExists(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1";
        cmd.Parameters.AddWithValue("$name", tableName);
        return cmd.ExecuteScalar() is not null;
    }

    static SqliteConnection OpenReadOnly(string path)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(path).AbsoluteUri + "?mode=ro&immutable=1",
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());
        try
        {
            conn.Open();
            var handle = conn.Handle ?? throw new InvalidDataException();
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_LENGTH, 64 * 1024);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_ATTACHED, 0);
            int ticks = 0;
            const int interval = 10_000;
            raw.sqlite3_progress_handler(handle, interval, _ => ++ticks > MaxSqlSteps / interval ? 1 : 0, null);
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY;";
            pragma.ExecuteNonQuery();
            // A valid header and successful SELECTs cannot detect damage in unused pages.
            pragma.CommandText = "PRAGMA main.quick_check(1)";
            if (pragma.ExecuteScalar() is not "ok") throw new InvalidDataException();
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    static string? ResolveCatalogPath(string fileName, string envVar, string? explicitDirOrFile)
    {
        try
        {
            return ResolvePath(fileName, envVar, explicitDirOrFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    static string? ResolvePath(string fileName, string envVar, string? explicitDirOrFile)
    {
        var candidates = new List<string>(5);
        if (!string.IsNullOrWhiteSpace(explicitDirOrFile))
        {
            if (!Path.IsPathFullyQualified(explicitDirOrFile) || Path.GetFullPath(explicitDirOrFile).StartsWith(@"\\", StringComparison.Ordinal))
                return null;
            if (Directory.Exists(explicitDirOrFile))
                candidates.Add(Path.Combine(explicitDirOrFile, fileName));
            else if (Path.GetFileName(explicitDirOrFile).Equals(fileName, StringComparison.OrdinalIgnoreCase))
                candidates.Add(explicitDirOrFile);
            else if (Path.GetExtension(explicitDirOrFile).Equals(".sqlite", StringComparison.OrdinalIgnoreCase) &&
                     Path.GetDirectoryName(explicitDirOrFile) is { Length: > 0 } dir)
                candidates.Add(Path.Combine(dir, fileName));
        }
        else
        {
            string? envPath = Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrWhiteSpace(envPath))
                candidates.Add(envPath);

            string baseDir = AppContext.BaseDirectory;
            candidates.Add(Path.Combine(baseDir, "priors", fileName));
            candidates.Add(Path.Combine(baseDir, fileName));
            // CheatL.GodotProbe runs under <appRoot>/engine/ while priors live under <appRoot>/priors/
            string? parentDir = Directory.GetParent(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
            if (!string.IsNullOrWhiteSpace(parentDir))
                candidates.Add(Path.Combine(parentDir, "priors", fileName));
            string? userPriorsDir = ResolveUserPriorsDirectory();
            if (!string.IsNullOrWhiteSpace(userPriorsDir))
                candidates.Add(Path.Combine(userPriorsDir, fileName));
        }

        foreach (string raw in candidates)
        {
            if (ValidateLocalFile(raw) is { } valid)
                return valid;
        }
        return null;
    }

    public static string? ResolveUserPriorsDirectory()
    {
        string? configured = Environment.GetEnvironmentVariable("CHEATL_USER_PRIORS_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            return null;
        return Path.Combine(localAppData, "CheatL", "priors");
    }

    static string? ValidateLocalFile(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathFullyQualified(rawPath))
            return null;
        string full;
        try { full = Path.GetFullPath(rawPath); }
        catch { return null; }
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return null;
        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || new DriveInfo(root).DriveType == DriveType.Network)
            return null;
        var fi = new FileInfo(full);
        for (var parent = fi.Directory; parent != null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0)
            return null;
        if (fi.Length is <= 0 or > MaxCatalogBytes)
            return null;
        if (Sidecars.Any(s => Path.Exists(fi.FullName + s)))
            return null;
        return full;
    }

    static string NormalizeEngine(string? engine)
    {
        if (string.IsNullOrWhiteSpace(engine)) return "*";
        string e = engine.Trim().ToLowerInvariant();
        if (e.Contains("il2cpp", StringComparison.Ordinal)) return "unity_il2cpp";
        if (e.Contains("mono", StringComparison.Ordinal) && !e.Contains("monogame", StringComparison.Ordinal)) return "unity_mono";
        if (e.Contains("unity", StringComparison.Ordinal)) return "unity";
        if (e.Contains("unreal", StringComparison.Ordinal) || e.StartsWith("ue", StringComparison.Ordinal)) return "unreal";
        if (e.Contains("godot", StringComparison.Ordinal)) return "godot";
        if (e.Contains("gamemaker", StringComparison.Ordinal)) return "gamemaker";
        if (e.Contains("lua", StringComparison.Ordinal)) return "lua";
        if (e.Contains("native", StringComparison.Ordinal)) return "custom_native";
        return e;
    }

    static readonly System.Buffers.SearchValues<char> NormalizedCharacters =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789");

    static string NormalizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        // Catalog SELECTs already lowercase most tokens. Avoid a builder and string copy
        // for the common case, while retaining the same punctuation/Unicode handling.
        if (raw.AsSpan().IndexOfAnyExcept(NormalizedCharacters) < 0) return raw;
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsAsciiLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    static string? StripLeadingPrefix(string tok)
    {
        if (tok.Length > 3 && tok[0] == 'm' && char.IsAsciiLetter(tok[1]))
            return tok[1..];
        if (tok.StartsWith("cur", StringComparison.Ordinal) && tok.Length > 5)
            return tok[3..];
        if (tok.StartsWith("current", StringComparison.Ordinal) && tok.Length > 9)
            return tok[7..];
        return null;
    }

    static IEnumerable<string> SplitNormalizedTokens(string raw)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            bool split = !char.IsAsciiLetterOrDigit(c)
                || (sb.Length > 0 && char.IsAsciiLetterUpper(c) && char.IsAsciiLetterLower(raw[i - 1]));
            if (split && sb.Length > 0)
            {
                if (sb.Length >= 2) yield return sb.ToString();
                sb.Clear();
            }
            if (char.IsAsciiLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        if (sb.Length >= 2) yield return sb.ToString();
    }

    static string NormalizeAnchorConcept(string concept)
    {
        string c = concept.Trim().ToLowerInvariant();
        if (c.Contains("max", StringComparison.Ordinal) && (c.Contains("health", StringComparison.Ordinal) || c.Contains("hp", StringComparison.Ordinal)))
            return "max_health";
        if (c.Contains("health", StringComparison.Ordinal) || c.Contains("hp", StringComparison.Ordinal) || c.Contains("life", StringComparison.Ordinal))
            return "health";
        if (c.Contains("mana", StringComparison.Ordinal) || c == "mp") return "mana";
        if (c.Contains("stamina", StringComparison.Ordinal)) return "stamina";
        if (c.Contains("shield", StringComparison.Ordinal) || c.Contains("armor", StringComparison.Ordinal)) return "shield";
        if (c.Contains("gold", StringComparison.Ordinal) || c.Contains("coin", StringComparison.Ordinal) || c.Contains("money", StringComparison.Ordinal) || c.Contains("currency", StringComparison.Ordinal))
            return "currency";
        if (c.Contains("ammo", StringComparison.Ordinal)) return "ammo";
        if (c.Contains("energy", StringComparison.Ordinal)) return "energy";
        if (c.Contains("exp", StringComparison.Ordinal) || c == "xp") return "xp";
        if (c.Contains("level", StringComparison.Ordinal)) return "level";
        if (c.Contains("attack", StringComparison.Ordinal) || c.Contains("damage", StringComparison.Ordinal)) return "attack";
        if (c.Contains("speed", StringComparison.Ordinal)) return "speed";
        if (c.Contains("resource", StringComparison.Ordinal)) return "resource";
        return c;
    }

    static string? OffsetToBucket(int delta) => delta switch
    {
        >= 4 and <= 16 => "near_pos_4_16",
        <= -4 and >= -16 => "near_neg_4_16",
        >= 17 and <= 64 => "near_pos_20_64",
        <= -17 and >= -64 => "near_neg_20_64",
        >= 65 and <= 256 => "mid_pos_68_256",
        <= -65 and >= -256 => "mid_neg_68_256",
        >= 257 and <= 1024 => "far_pos_257_1024",
        <= -257 and >= -1024 => "far_neg_257_1024",
        _ => null
    };

    static string ConceptKeyToZhLabel(string conceptKey) => conceptKey switch
    {
        "health" => "生命",
        "max_health" => "最大生命",
        "mana" => "法力",
        "stamina" => "体力",
        "energy" => "能量",
        "shield" => "护盾",
        "currency" => "货币",
        "resource" => "资源",
        "ammo" => "弹药",
        "attack" => "攻击",
        "defense" => "防御",
        "crit" => "暴击",
        "speed" => "速度",
        "level" => "等级",
        "xp" => "经验",
        "skill_point" => "技能点",
        "cooldown" => "冷却",
        "durability" => "耐久",
        "hunger" => "饥饿",
        "weight" => "负重",
        _ => conceptKey
    };
}
