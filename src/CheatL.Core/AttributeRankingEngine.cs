using System.Globalization;

namespace CheatL.Core;

public enum TrainerSubGenre
{
    General, RogueliteCombat, ActionCombat, Shooter, Rpg, SurvivalCrafting, DrivingSurvival,
    StrategyManagement, CityBuilder, StoryNarrative, LifeSimGrowth, PlatformerAdventure, PuzzleTurnBased
}

public sealed record AttributeRankingSignals(string FieldToken, string Topology, string Storage,
    string SemanticRole, double SemanticConfidence, double TopologyBoost, double GenreWeight,
    double StorageBoost, int PriorWeight, int FeedbackWeight, bool Changed, bool BoundCurrentHealth = false)
{
    public bool BoundCurrentResource { get; init; }
    public int PackPriorBoost { get; init; }
}

public sealed record AttributeRank(int Genre, int Topology, int Semantics, int Storage, int Value, int Behavior, int Prior)
{
    public int Score => Genre + Topology + Semantics + Storage + Value + Behavior + Prior;
    public string Explain() =>
        $"品类 {Genre} · 拓扑 {Topology} · 语义 {Semantics} · 存储 {Storage} · 数值 {Value} · 变化 {Behavior} · 先验与反馈 {Prior}";
}

// Presentation reads the current field. The ranking result carries no write capability or binding.
public static class AttributeRankingEngine
{
    static readonly (TrainerSubGenre Genre, string Key, string Label, string[] Description, string[] Fields)[] Genres =
    [
        (TrainerSubGenre.RogueliteCombat, "roguelite_combat", "轻肉鸽战斗",
            ["肉鸽", "类幸存者", "幸存者类", "roguelike", "roguelite", "bullet heaven", "survivors-like"],
            ["health", "maxhp", "maxhealth", "experience", "xp", "level", "damage", "crit", "regen", "pickup",
                "defense", "armor", "dodge", "speed", "attackspeed", "lifesteal", "luck", "cooldown", "shield",
                "energy", "mana", "ammo", "reroll", "banish", "gold", "coin", "gem", "currency", "bullet"]),
        (TrainerSubGenre.ActionCombat, "action_combat", "动作战斗",
            ["动作战斗", "横版动作", "action combat", "soulslike", "hack and slash", "魂类", "类魂"],
            ["health", "maxhealth", "stamina", "maxstamina", "infinitestamina", "energy", "fury", "rage",
                "damage", "attack", "defense", "armor", "poise", "posture", "dodge", "parry", "crit",
                "cooldown", "speed", "xp", "skill", "durability", "ammo", "mana", "heal", "combo", "coin", "currency", "gem"]),
        (TrainerSubGenre.Shooter, "shooter", "射击",
            ["射击", "shooter", "fps"],
            ["ammo", "unlimitedammo", "infiniteammo", "magazine", "clip", "reload", "recoil", "firerate",
                "accuracy", "spread", "health", "maxhealth", "shield", "armor", "armorvalue", "stamina",
                "damage", "speed", "grenade", "xp", "skill", "money", "bullet"]),
        (TrainerSubGenre.Rpg, "rpg", "角色扮演",
            ["角色扮演", "arpg", "rpg", "role-playing", "role playing"],
            ["experience", "xp", "level", "mana", "maxmana", "health", "maxhealth", "stamina", "skillpoints",
                "attack", "defense", "damage", "crit", "speed", "gold", "money", "coin", "gem", "currency",
                "armor", "equip", "inventory", "carry", "weight", "durability", "reputation", "affinity", "stat"]),
        (TrainerSubGenre.SurvivalCrafting, "survival_crafting", "生存制作",
            ["生存制作", "建造生存", "生存", "survival craft", "survival"],
            ["health", "maxhealth", "stamina", "maxstamina", "infinitestamina", "durability", "inventory",
                "carry", "weight", "ammo", "unlimitedammo", "damage", "armor", "hunger", "thirst", "oxygen",
                "fuel", "food", "water", "wood", "stone", "temperature", "craft", "loot", "xp", "experience",
                "skill", "fury", "speed", "jump", "money", "immunity", "regen", "medkit"]),
        (TrainerSubGenre.DrivingSurvival, "driving_survival", "驾驶生存",
            ["驾驶生存", "车辆生存", "driving survival", "vehicle survival", "竞速", "racing"],
            ["fuel", "gas", "battery", "charge", "durability", "speed", "health", "energy", "shield", "engine", "currency",
                "damage", "infinite", "consumption", "death", "nobreak", "nitro", "boost"]),
        (TrainerSubGenre.StrategyManagement, "strategy_management", "策略经营",
            ["策略", "经营", "strategy", "management"],
            ["gold", "money", "currency", "income", "budget", "population", "resources", "energy", "power",
                "food", "wood", "stone", "iron", "ore", "oil", "gem", "gemstones", "crystal", "crystals",
                "mercury", "dust", "mana", "research", "science", "happiness", "morale", "lives", "health",
                "manpower", "moves", "movepoints", "actionpoints", "movement", "influence", "troopcount", "rerollcharges", "upgradepoints",
                "offence", "defence", "spellpower", "level", "exp"]),
        (TrainerSubGenre.CityBuilder, "city_builder", "城市建造",
            ["城市建造", "城市建设", "城市营造", "殖民模拟", "建造村庄", "基地建造", "city builder", "city building", "city-building", "colony sim", "base building"],
            ["population", "budget", "income", "money", "gold", "wood", "stone", "iron", "coal", "food",
                "water", "power", "energy", "happiness", "morale", "satisfaction", "resources", "research", "buildspeed",
                "clay", "brick", "sand", "glass", "herb", "salt", "tools", "plank", "woodplank", "slab",
                "stoneslab", "ore", "ironore", "compost", "biogas", "wheat", "flour", "bread", "fish",
                "berry", "beet", "tomato", "mushroom", "kelp", "knowledge", "productivity", "trust",
                "hunger", "poison", "health", "freebuilding", "noresearchcost", "noupkeep", "nobuildingdamage"]),
        (TrainerSubGenre.StoryNarrative, "story_narrative", "剧情叙事",
            ["剧情", "叙事", "narrative", "story rich", "visual novel"],
            ["progress", "chapter", "reputation", "affinity", "relationship", "trust", "favor", "money",
                "gold", "clue", "sanity", "stress", "charm", "courage", "knowledge", "stat", "skill"]),
        (TrainerSubGenre.LifeSimGrowth, "life_sim_growth", "生活养成",
            ["生活模拟", "生活养成", "种田", "养成", "life sim", "farming sim"],
            ["energy", "stamina", "health", "hunger", "mood", "happiness", "affinity", "friendship",
                "relationship", "reputation", "money", "gold", "currency", "skill", "level", "xp",
                "experience", "inventory", "craft", "harvest"]),
        (TrainerSubGenre.PlatformerAdventure, "platformer_adventure", "平台冒险",
            ["平台跳跃", "平台冒险", "platformer", "metroidvania"],
            ["jump", "jumps", "doublejump", "dash", "glide", "health", "maxhealth", "stamina", "mana",
                "energy", "lives", "damage", "attack", "coins", "gold", "gem", "currency", "key", "keys",
                "speed", "invincible"]),
        (TrainerSubGenre.PuzzleTurnBased, "puzzle_turn_based", "益智解谜 / 回合步数",
            ["益智", "解谜", "推箱子", "步数", "回合解谜", "puzzle", "sokoban", "turn-based puzzle"],
            ["will", "willpower", "moves", "movesleft", "remainingmoves", "steps", "stepsleft",
                "turns", "turnsleft", "actionpoints", "hearts", "health", "hpleft", "timelimit", "keys", "keymaster"])
    ];

    // Do not allocate a capturing predicate and an enumerator for every presented scalar.
    static readonly Dictionary<TrainerSubGenre, string[]> GenreFields = Genres.ToDictionary(x => x.Genre, x => x.Fields);

    static int MatchGenre(TrainerSubGenre genre, string name)
    {
        if (GenreFields.TryGetValue(genre, out var fields))
            foreach (string token in fields)
                if (name.Equals(token, StringComparison.Ordinal)
                    || token.Length >= 4 && name.Contains(token, StringComparison.Ordinal)) return 12;
        return 0;
    }

    public static string GenreKey(TrainerSubGenre genre) => Genres.FirstOrDefault(entry => entry.Genre == genre).Key ?? "general";
    public static string GenreLabel(TrainerSubGenre genre) => Genres.FirstOrDefault(entry => entry.Genre == genre).Label ?? "通用排序";
    public static TrainerSubGenre GenreFromKey(string key) => Genres.FirstOrDefault(entry => entry.Key == key).Genre;

    public static string LegacyGenre(TrainerSubGenre genre) => genre switch
    {
        TrainerSubGenre.RogueliteCombat or TrainerSubGenre.ActionCombat => "action",
        TrainerSubGenre.Shooter => "shooter",
        TrainerSubGenre.Rpg => "rpg",
        TrainerSubGenre.SurvivalCrafting or TrainerSubGenre.DrivingSurvival => "survival",
        TrainerSubGenre.StrategyManagement or TrainerSubGenre.PuzzleTurnBased => "strategy",
        TrainerSubGenre.CityBuilder or TrainerSubGenre.LifeSimGrowth => "simulation",
        TrainerSubGenre.StoryNarrative or TrainerSubGenre.PlatformerAdventure => "adventure",
        _ => "unknown"
    };

    public static TrainerSubGenre FromDescription(string description)
    {
        var matches = Genres.Where(entry => entry.Description.Any(term => ContainsTerm(description, term)))
            .Select(entry => entry.Genre).ToHashSet();
        if (matches.Contains(TrainerSubGenre.DrivingSurvival)) matches.Remove(TrainerSubGenre.SurvivalCrafting);
        if (matches.Contains(TrainerSubGenre.RogueliteCombat)) matches.Remove(TrainerSubGenre.ActionCombat);
        return matches.Count == 1 ? matches.Single() : TrainerSubGenre.General;
    }

    static bool ContainsTerm(string description, string term)
    {
        if (term[0] > 127) return description.Contains(term, StringComparison.Ordinal);
        for (int start = 0; start < description.Length;)
        {
            int found = description.IndexOf(term, start, StringComparison.OrdinalIgnoreCase);
            if (found < 0) break;
            start = found + term.Length;
            if ((found == 0 || !char.IsAsciiLetterOrDigit(description[found - 1]))
                && (start == description.Length || !char.IsAsciiLetterOrDigit(description[start]))) return true;
        }
        return false;
    }

    public static TrainerSubGenre FromFields(IReadOnlySet<string> tokens)
    {
        bool health = tokens.Any(t => EngineFieldNames.IsCurrentHealth(t) || EngineFieldNames.IsMaximumHealth(t));
        bool combat = tokens.Overlaps(["damage", "attackdamage", "attackpower", "crit", "critchance", "regen", "healthregen",
            "defense", "defence", "armor", "armorvalue", "pickup", "pickuprange", "bulletdamage", "bulletdamageaddby", "canattacked"]);
        bool hasAmmo = tokens.Contains("ammocount") || tokens.Contains("clip") || tokens.Contains("miclip")
            || tokens.Contains("mrgammo") || tokens.Contains("rgammo") || tokens.Contains("ammo")
            || tokens.Any(t => EngineFieldNames.ResourceClue(t) is { GenreTerm: "ammo", IsCapacity: false });
        if (hasAmmo && (tokens.Overlaps(["magazine", "reload", "recoil", "reloadtime", "pulltriggertime"])
            || (health && tokens.Overlaps(["armor", "armorvalue", "shield", "money"]))))
            return TrainerSubGenre.Shooter;
        // A settlement may include combat stats too. Require both civic and production evidence.
        if (tokens.Contains("population") && tokens.Overlaps(["happiness","satisfaction","morale"])
            && new[] { "wood", "stone", "iron", "food", "clay", "brick" }.Count(tokens.Contains)>=3)
            return TrainerSubGenre.CityBuilder;
        if (tokens.Contains("troopcount") && tokens.Overlaps(["actionpoints","movementpoints","upgradepoints"]))
            return TrainerSubGenre.StrategyManagement;
        if (health && combat && tokens.Overlaps(["experience", "xp", "gold", "coin", "coins", "currentcoin", "gem", "gems", "currentgems"]))
            return TrainerSubGenre.RogueliteCombat;
        if (tokens.Overlaps(["fuel", "fuelamount", "fuellevel"]) && tokens.Overlaps(["battery", "batterycharge", "durability"]))
            return TrainerSubGenre.DrivingSurvival;
        if (tokens.Overlaps(["level", "lv"]) && tokens.Overlaps(["exp", "experience", "xp"])
            && tokens.Overlaps(["mana", "mp", "gold", "money", "skillpoints", "attackpower", "defense"]))
            return TrainerSubGenre.Rpg;
        int cityResourceHits = new[] { "wood", "stone", "iron", "water", "clay", "brick", "glass", "sand",
            "herb", "food", "coal", "tools", "plank", "woodplank", "happiness", "population", "research" }
            .Count(tokens.Contains);
        if (!combat && cityResourceHits >= 4)
            return TrainerSubGenre.CityBuilder;
        int survivalHits = new[] { "hunger", "thirst", "oxygen", "temperature", "wood", "stone", "durability", "stamina" }
            .Count(tokens.Contains);
        if (health && survivalHits >= 2)
            return TrainerSubGenre.SurvivalCrafting;
        int strategyHits = new[] { "population", "budget", "income", "resources", "food", "wood", "stone", "gold", "money" }
            .Count(tokens.Contains);
        if (tokens.Select(EngineFieldNames.StrategyTerm).OfType<string>().Distinct().Take(2).Count()==2)
            return TrainerSubGenre.StrategyManagement;
        if (!health && strategyHits >= 2)
            return TrainerSubGenre.StrategyManagement;
        bool puzzleMoveCounter = tokens.Overlaps([
            "will", "willpower", "moves", "movesleft", "remainingmoves", "movecount",
            "steps", "stepsleft", "remainingsteps", "stepcount",
            "turns", "turnsleft", "remainingturns", "actionpoints"
        ]);
        if (puzzleMoveCounter && !combat)
            return TrainerSubGenre.PuzzleTurnBased;
        return health && combat ? TrainerSubGenre.ActionCombat : TrainerSubGenre.General;
    }

    /// <summary>
    /// Bounded, empirically proven engine storage-width prior (never grants write permission or bypasses verification).
    /// </summary>
    public static double EngineStorageRuleBoost(string engineFamily, string fieldToken, string storageType)
    {
        if (string.IsNullOrWhiteSpace(engineFamily) || string.IsNullOrWhiteSpace(storageType)) return 0;
        string eng = engineFamily.Trim().ToLowerInvariant();
        string type = storageType.Trim().ToLowerInvariant();
        string tok = fieldToken.Trim().ToLowerInvariant();
        if (eng == "godot")
        {
            // Godot 3/4 Variant stores scripted integers as Int64 and floats as Double/Float64.
            return type is "int64" or "float64" or "double" ? 4 : 0;
        }
        if (eng == "gamemaker")
        {
            // GameMaker / YYC RValue stores numeric scalars as IEEE-754 Float64 (double).
            return type is "float64" or "double" ? 4 : 0;
        }
        if (eng == "goldsrc")
        {
            bool floatVital = tok is "health" or "maxhealth" or "armorvalue" or "armor" or "gravity" or "speed";
            bool intEconomy = tok is "money" or "miclip" or "clip" or "mrgammo" or "rgammo" or "ammo";
            if (floatVital && type is "float32" or "single" or "float") return 4;
            if (intEconomy && type is "int32" or "uint32" or "int" or "uint") return 4;
            return 0;
        }
        if (eng == "unreal" && tok is "health" or "maxhealth" or "stamina" or "mana" or "shield" or "armor")
        {
            return type is "float32" or "float64" or "single" or "double" or "float" ? 2 : 0;
        }
        if (eng.StartsWith("unity", StringComparison.Ordinal)
            && tok is "health" or "maxhealth" or "money" or "gold" or "coins" or "ammo" or "stamina")
        {
            return type is "float32" or "int32" or "uint32" or "single" or "float" or "int" or "uint" ? 2 : 0;
        }
        return 0;
    }

    public static AttributeRank Score(EngineAttribute field, TrainerSubGenre genre, AttributeRankingSignals signals)
    {
        var resourceClue = EngineFieldNames.ResourceClue(signals.FieldToken) ?? EngineFieldNames.ResourceClueForPath(field.Name);
        string genreToken = resourceClue?.GenreTerm ?? signals.FieldToken;
        bool auxiliary = signals.FieldToken.StartsWith("debug", StringComparison.Ordinal)
            || signals.FieldToken.EndsWith("timer", StringComparison.Ordinal);
        int genreWeight = MatchGenre(genre, genreToken);
        if (signals.SemanticRole != "noise" && signals.Topology != "tool"
            && signals.Storage is "runtime_direct" or "runtime_paired" && TrainerCatalog.BoundStat(field) is { } stat)
            genreWeight = Math.Max(genreWeight, stat.Bonus ? 16 : genre is TrainerSubGenre.StrategyManagement or TrainerSubGenre.CityBuilder ? 32 : 20);
        int topology = signals.Topology switch
        {
            "player_core" => 24, "player_child" => 21, "player_nested" => 18, "scene_manager" => 7,
            "resource" => 2, "global" => -4, "tool" => -20, _ => 0
        };
        if (EngineScalarReview.AnonymousWorld(field)) topology = Math.Min(topology,-24);
        int semantics = signals.SemanticRole switch
        {
            "core" => 12, "primary" => 8, "noise" => -14, _ => 0
        };
        // Current playable resources (当前生命/体力/法力/专注/架势/护盾/弹药) always outrank their max/cap counterparts.
        if (EngineFieldNames.ScalarContext(field) is { } role)
            semantics += role.Capacity ? -2 : role.Qualifier != null ? 0 : signals.SemanticRole == "noise" ? 0 : 6;
        else if (resourceClue is { } clue)
            semantics += clue.IsCapacity ? -2 : 6;
        // A bound current-state reading carries one additional core-role weight over a capacity or tuning value.
        if ((signals.BoundCurrentHealth || signals.BoundCurrentResource) && signals.SemanticRole == "core") semantics += 12;
        if (signals.SemanticRole!="noise" && signals.Topology!="tool" && signals.Storage is "runtime_direct" or "runtime_paired"
            && TrainerCatalog.IsPlayerCounter(field,signals.FieldToken)) semantics+=8;
        if (auxiliary || TrainerCatalog.IsTentativeGameSwitch(field))
        {
            genreWeight = 0;
            semantics = Math.Min(semantics,-6);
        }
        int storage = signals.Storage switch
        {
            "runtime_paired" => 18, "runtime_direct" => 12, "cached_only" => 2,
            "init_config" => field.Structure?.SupersededByPair == true ? -22 : -6,
            "derived_readonly" => -24, _ => 0
        };
        int value = ValueWeight(field, signals.FieldToken);
        return new(genreWeight + Bounded(signals.GenreWeight / 5, -12, 20),
            topology + Bounded(signals.TopologyBoost / 2, -12, 12),
            semantics + Bounded(signals.SemanticConfidence * 6, 0, 6),
            storage + Bounded(signals.StorageBoost, -6, 6), value,
            (signals.Changed ? 13 : 0) + Math.Clamp(field.EvidenceRank, 0, 12),
            Math.Clamp(signals.PriorWeight, 0, 8) + Math.Clamp(signals.PackPriorBoost, 0, 8) + Math.Clamp(signals.FeedbackWeight, -30, 30));
    }

    // Small additive weight for already-presented readings. Never infer storage or permissions from popularity.
    public static int DemandWeight(RuntimePriorGuide guide, EngineAttribute field, AttributeRankingSignals signals)
    {
        if (!guide.MultiTrainerLoaded || signals.SemanticRole is not ("core" or "primary") ||
            signals.Topology=="tool" || signals.Storage is not ("runtime_direct" or "runtime_paired") ||
            !field.CanTrialWrite || field.Type=="Bool" || string.IsNullOrWhiteSpace(field.StorageBinding) ||
            TrainerCatalog.RecognizedFieldTier(field) is not ("核心状态" or "主要") ||
            EngineScalarReview.AnonymousWorld(field) ||
            RuntimePriorGuide.DemandSlug(field.Name) is not { } slug) return 0;
        return Math.Clamp((guide.QueryConceptDemand(slug)?.BoostScore ?? 0) / 4, 0, 4);
    }

    static int ValueWeight(EngineAttribute field, string token)
    {
        if (field.Type == "Bool")
            return TrainerCatalog.IsGameSwitch(field) ? 6
                : token is "initializationdone" or "freshstart" || token.Contains("flag", StringComparison.Ordinal)
                || token.Contains("identifier", StringComparison.Ordinal) ? -10 : -2;
        if (!TrainerCatalog.IsScalarField(field)) return 0;
        if (!double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || !double.IsFinite(value)) return -15;
        if (value is 0 or -1) return -4;
        return Math.Abs(value) is >= 0.000001 and <= 1_000_000_000 ? 4 : 0;
    }

    static int Bounded(double value, int min, int max) =>
        double.IsFinite(value) ? (int)Math.Round(Math.Clamp(value, min, max)) : 0;
}
