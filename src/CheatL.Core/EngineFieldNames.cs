namespace CheatL.Core;

public enum HealthNameClue { None, Current, EffectiveMaximum, Ambiguous }

// Capacity and current amount can share a vocabulary family without sharing a role.
public readonly record struct ResourceNameClue(string ConceptId, string GenreTerm, bool IsCapacity = false)
{
    public bool MatchesConcept(string id) => ConceptId == id || (ConceptId, id) is
        ("M-0232", "M-0003") or ("M-0235" or "M-0236", "M-0004")
        or ("M-0064", "M-0065" or "M-0066");
}

// Exact name clues used for presentation and discovery. Ownership is verified separately.
public static class EngineFieldNames
{
    static readonly string[] QuantityMetadata = ["capacity", "total", "cumulative", "aggregate", "lifetime", "preview"];

    public static string Normalize(string name) => name.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();

    // These presentation helpers never change the underlying adapter field identifier.
    // A null path leaves the original identifier visible without a semantic lookup.
    public static string? SemanticPath(string path) => SemanticPath(path, out _);

    public static string? SemanticPath(string path, out bool dictionaryKey)
    {
        dictionaryKey = false;
        ReadOnlySpan<char> value = path.AsSpan();
        int suffix = value.LastIndexOfAny('#', '@');
        if (suffix > 0 && suffix + 1 < value.Length && value[(suffix + 1)..].IndexOfAnyExceptInRange('0', '9') < 0)
            value = value[..suffix];
        if (value.IsEmpty || value.IndexOfAny('#', '@') >= 0) return null;

        // The overview can expose a single scalar array slot as [0]. Other numeric
        // keys may be unresolved dictionary hashes and cannot identify a concept.
        if (value.EndsWith("[0]", StringComparison.Ordinal)) value = value[..^3];
        int bracket = value.IndexOf('[');
        if (bracket < 0)
        {
            if (value.IsEmpty || value.Contains(']')) return null;
            return value.Length == path.Length ? path : value.ToString();
        }
        if (bracket==0 || value[..bracket].Contains(']')) return null;
        if (value[(bracket+1)..].Contains('[') || value[^1]!=']')
        {
            // Nested dictionary / resource names are for display only. Keep the unflattened
            // field.Name as the identity, even when a quoted key contains a dot.
            if (value.Length>1024 || !IsTextKey(value[..bracket])) return null;
            var result=new System.Text.StringBuilder(value[..bracket].ToString());
            int at=bracket;
            for (int level=0; at<value.Length; level++)
            {
                if (level>=32) return null;
                char marker=value[at++];
                if (marker=='[')
                {
                    int end=value[at..].IndexOf(']');
                    if (end<=0) return null;
                    var item=value.Slice(at,end);
                    at+=end+1;
                    if (item.Length>=2 && item[0]=='"' && item[^1]=='"') item=item[1..^1];
                    if (!IsTextKey(item)) return null;
                    result.Append('.').Append(item);
                }
                else if (marker=='.')
                {
                    int n=value[at..].IndexOfAny('.','[');
                    if (n<0) n=value.Length-at;
                    if (!IsTextKey(value.Slice(at,n))) return null;
                    result.Append('.').Append(value.Slice(at,n));
                    at+=n;
                }
                else return null;
            }
            dictionaryKey=true;
            return result.ToString();
        }

        ReadOnlySpan<char> key = value[(bracket + 1)..^1];
        if (key.Length >= 2 && key[0] == '"' && key[^1] == '"') key = key[1..^1];
        if (!IsTextKey(key)) return null;
        dictionaryKey = true;
        return string.Concat(value[..bracket], ".".AsSpan(), key);

        static bool IsTextKey(ReadOnlySpan<char> key)
        {
            bool first = true;
            foreach (char c in key)
            {
                if (!first && c == '.') { first = true; continue; }
                if (!char.IsAsciiLetter(c) && c != '_' && (first || !char.IsAsciiDigit(c))) return false;
                first = false;
            }
            return !first;
        }
    }

    public static string SemanticKey(string path)
    {
        if (SemanticPath(path) is not { } semantic) return "";
        int separator = semantic.LastIndexOfAny(['.', ':', '/', '\\', '+']);
        string member = semantic[(separator + 1)..];
        int backingEnd = member.IndexOf('>');
        return member.StartsWith('<') && backingEnd > 1 ? member[1..backingEnd] : member;
    }

    public static string GameplayToken(string key)
    {
        string name = StripMemberPrefixes(key);
        return Normalize(name);
    }

    static bool IsPrimitiveOrModifierPrefix(string stem) => stem.ToLowerInvariant() is
        "int" or "uint" or "long" or "ulong" or "short" or "float" or "double" or "bool" or "byte"
        or "string" or "readonly" or "vector" or "color" or "reactive" or "observable" or "bindable" or "modifiable";

    static readonly string[] ScalarWrapperFieldSuffixes =
    [
        "ReactiveProperty", "BindableProperty", "ObservableValue", "ObservableProperty",
        "IntVariable", "FloatVariable", "StatValue", "NumberHolder", "ValueHolder",
        "RNumber"
    ];

    public static string StripMemberPrefixes(string key)
    {
        string name = key.TrimStart('_');
        if (name.Length >= 3 && name[1] == '_'
            && char.ToLowerInvariant(name[0]) is 'm' or 'f' or 'b' or 's' or 'k' or 'g' or 'i' or 'n' or 'p')
            name = name[2..];
        else if (name.Length >= 3 && name[0] is 'm' or 'f' or 'b' or 'i' or 'n' or 'p'
            && char.IsAsciiLetterUpper(name[1])
            && !name.StartsWith("iOS", StringComparison.Ordinal))
            name = name[1..];
        if (name.StartsWith("stat_", StringComparison.OrdinalIgnoreCase)) name = name["stat_".Length..];
        else if (name.Length > 3 && name.StartsWith("net", StringComparison.Ordinal) && char.IsAsciiLetterUpper(name[3]))
        {
            string rest = name[3..];
            if (rest.ToLowerInvariant() is not ("worth" or "profit" or "income" or "loss" or "weight" or "force" or "value"))
                name = rest;
        }
        else if (name.Length > 4 && name.StartsWith("net_", StringComparison.OrdinalIgnoreCase))
            name = name[4..];
        foreach (string suffix in ScalarWrapperFieldSuffixes)
        {
            if (name.Length > suffix.Length + 1 && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                string stem = name[..^suffix.Length].TrimEnd('_');
                if (stem.Length >= 2 && !IsPrimitiveOrModifierPrefix(stem))
                {
                    name = stem;
                    break;
                }
            }
        }
        return name.TrimStart('_');
    }

    // Only whole member names, with optional ownership qualifiers. Never infer ownership from a name.
    internal static string? StrategyTerm(string token)
    {
        if (token.Length < 7) return null;
        foreach (var prefix in StrategyPrefixes)
            if (token.StartsWith(prefix,StringComparison.Ordinal)) { token=token[prefix.Length..]; break; }
        return token switch
        {
            "lawpoint" or "lawpoints" or "lawspoints" => "lawspoints",
            "technologypoints" => "techpoints",
            "techpoints" or "researchpoints" or "astrology" or "astrologypoints" or "astrologylevel"
                or "astrologyprogress" or "astrologyskill" or "astrologyexperience" or "astrologyxp"
                or "influencepoints" or "prestigepoints" or "culturepoints" or "faithpoints" => token,
            _ => null
        };
    }

    static readonly string[] StrategyPrefixes = ["current","global","empire","player","kingdom","nation","faction",
        "total","available","stored","remaining","team","realm","country","unspent","civilization","world",
        "city","clan","alliance","state","political","free","earned","accumulated","balance","base"];

    internal readonly record struct Stat(string Term, bool Bonus)
    {
        internal string? Label(string language)
        {
            string? name=GameplayVocabulary.Lookup(Term,language,compose:false);
            return name!=null && Bonus ? GameplayVocabulary.Lookup("statBonusLabel",language)+" · "+name : name;
        }
    }

    internal static Stat? StatFor(string path, string key)
    {
        if (key.Length is < 4 or > 96) return null;
        if (key.Contains('.')) key = SemanticKey(key);
        string token=GameplayToken(key);
        if (token is "graal" or "grail" or "manacrystal" or "manacrystals" or "amber" or "sulfur" or "sulphur" or "gems" or "mithril")
            return new(token,false);
        if (StrategyTerm(token) is { } term) return new(term,false);
        if (token is "attack" or "defense" or "defence" or "spellpower" or "magicpower" or "knowledge"
            or "morale" or "luck" or "crit" or "critical" or "critchance" or "criticalchance" or "criticalhitchance"
            or "speed" or "power" or "attackpower" or "attackdamage" or "movespeed" or "armor")
        {
            if (path.Contains("stats",StringComparison.OrdinalIgnoreCase) && ScopeParts(path)
                .Any(part=>GameplayToken(part) is "additionalstats" or "bonusstats" or "extrastats"))
                return new(token=="defence" ? "defense" : token,true);
        }
        return null;
    }

    // A display hint only. Never unwrap a value or turn a label into a binding.
    internal readonly record struct ScalarLabel(string Term, string? Qualifier, bool Capacity)
    {
        public string? In(string language)
        {
            string? label = GameplayVocabulary.Lookup(Term, language);
            if (Qualifier == null || label == null) return label;
            return GameplayVocabulary.Lookup(Qualifier, language) is { } q ? $"{label} · {q}" : null;
        }
    }

    internal static ScalarLabel? ScalarContext(EngineAttribute field)
    {
        if (field.Meaning?.Basis == "adapter_contract" || field.Name.Length > 1024 ||
            !field.Name.Contains('.') || field.Name.StartsWith("tp:",StringComparison.Ordinal) ||
            SemanticPath(field.Name) is not { } path) return null;
        int stop = path.LastIndexOf('.');
        if (stop <= 0) return null;
        var leaf = GameplayToken(path[(stop+1)..]);
        if (leaf is not ("value" or "currentvalue" or "basevalue" or "base" or "bonus")) return null;
        int split = path.LastIndexOf('.',stop-1);
        string owner = GameplayToken(path[(split+1)..stop]);
        string? qualifier = null;
        if (leaf == "value")
        {
            if (split <= 0 || owner is not ("reactiveproperty" or "intreactiveproperty" or "floatreactiveproperty"
                or "readonlyreactiveproperty" or "obscuredint" or "obscuredfloat" or "obscureddouble"
                or "obscuredlong" or "obscuredbool")) return null;
            owner = GameplayToken(path[(path.LastIndexOf('.',split-1)+1)..split]);
        }
        else if (leaf is "base" or "bonus")
        {
            if (field.Structure?.StorageKind != "BaseBonus") return null;
            qualifier = leaf == "bonus" ? "statBonusLabel" : "base";
        }
        else
        {
            if (field.Structure?.StorageKind != "FGameplayAttributeData") return null;
            if (leaf == "basevalue") qualifier = "base";
        }
        string? term = owner switch
        {
            "health" or "currenthealth" or "hp" or "currenthp" => qualifier == null ? "currentHealth" : "health",
            "maxhealth" or "maximumhealth" or "maxhp" => "maxHealth",
            "shield" or "currentshield" => qualifier == null ? "currentShield" : "shield",
            "maxshield" => "maxShield",
            "mana" or "stamina" or "gold" or "energy" or "armor" or "ammo" => owner,
            _ => null
        };
        return term == null ? null : new(term,qualifier,term.StartsWith("max", StringComparison.Ordinal));
    }

    public static bool IsCurrentHealth(string token) => token is "currenthealth" or "currenthp" or "curhealth" or "curhp" or "currhealth" or "currhp" or "health" or "hp"
        or "life" or "currentlife" or "curlife" or "currlife"
        or "healthpoint" or "healthpoints" or "currenthealthpoint" or "currenthealthpoints"
        or "hitpoint" or "hitpoints" or "currenthitpoint" or "currenthitpoints"
        or "lifepoint" or "lifepoints" or "currentlifepoint" or "currentlifepoints";
    public static bool IsMaximumHealth(string token) => token is "maxhealth" or "maximumhealth" or "maxhp" or "maxlife" or "maximumlife"
        or "maxhealthpoint" or "maxhealthpoints" or "maximumhealthpoint" or "maximumhealthpoints"
        or "maxhitpoint" or "maxhitpoints" or "maxlifepoint" or "maxlifepoints";

    public static bool IsCurrentMana(string token) => token is "currentmana" or "curmana" or "currmana"
        or "currentmp" or "curmp" or "currmp" or "mana" or "mp";

    public static bool IsMoney(string token) => token is "gold" or "money" or "coin" or "coins" or "currency"
        or "cash" or "nowcash" or "curcash" or "currentcash" or "playercash"
        or "nowmoney" or "bank" or "nowbank" or "curbank" or "currentbank" or "playerbank"
        or "bankmoney" or "bankbalance" or "deposit" or "savings"
        or "balance" or "currentbalance" or "curbalance" or "currbalance" or "nowbalance" or "playerbalance" or "accountbalance"
        or "silver" or "totalsilver" or "currentsilver" or "cursilver" or "playersilver" or "kudosh" or "kudos"
        or "goldinternal" or "moneyinternal" or "coinsinternal" or "currencyinternal"
        or "goldamount" or "moneyamount" or "coinamount" or "coinsamount" or "currencyamount"
        or "goldcount" or "moneycount" or "coincount" or "coinscount" or "currencycount"
        or "goldnum" or "moneynum" or "coinnum" or "coinsnum" or "currencynum"
        or "goldpiece" or "goldpieces" or "goldcoin" or "goldcoins" or "silvercoin" or "silvercoins"
        or "coppercoin" or "coppercoins" or "slayercoin" or "slayercoins" or "prayerpoint" or "prayerpoints"
        or "shopgold" or "todaymoney" or "totalmoney" or "curmoney" or "currentmoney" or "playermoney" or "playergold"
        or "runmoney" or "rungold" or "debtmoney" or "tributemoney"
        || IsPrefixedCurrencyToken(token);

    /// <summary>
    /// Universal matcher for secondary/domain-prefixed currencies and tokens (e.g. <c>jhMoney</c>, <c>sectGold</c>,
    /// <c>guildCoin</c>, <c>honorToken</c>) while rejecting prices, costs, rewards, limits, rates, and config seeds.
    /// </summary>
    public static bool IsPrefixedCurrencyToken(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length < 6 || token.Length > 18)
            return false;
        int suffixLen = token.EndsWith("currency", StringComparison.Ordinal) ? 8
            : token.EndsWith("tokens", StringComparison.Ordinal) ? 6
            : token.EndsWith("money", StringComparison.Ordinal) || token.EndsWith("coins", StringComparison.Ordinal) || token.EndsWith("token", StringComparison.Ordinal) ? 5
            : token.EndsWith("gold", StringComparison.Ordinal) || token.EndsWith("coin", StringComparison.Ordinal) ? 4
            : 0;
        if (suffixLen == 0) return false;
        int prefixLen = token.Length - suffixLen;
        if (prefixLen < 2 || prefixLen > 8) return false;
        string prefix = token[..prefixLen];
        if (token.EndsWith("token", StringComparison.Ordinal) || token.EndsWith("tokens", StringComparison.Ordinal))
        {
            // "token" is overloaded in code (auth/parser/ban/opaque tokens); only match explicit gameplay currency prefixes.
            return prefix is "honor" or "honour" or "guild" or "sect" or "clan" or "faction"
                or "arena" or "battle" or "war" or "boss" or "quest" or "event" or "season"
                or "raid" or "dungeon" or "soul" or "hero" or "spirit" or "gold" or "silver"
                or "bronze" or "jade" or "star" or "moon" or "sun" or "rank" or "merit"
                or "fame" or "glory" or "royal" or "king" or "crown" or "craft" or "trade"
                or "market" or "vip" or "jh" or "pvp" or "pve" or "tower" or "trial" or "world";
        }
        if (prefix is "max" or "min" or "cost" or "price" or "rate" or "delay" or "reward" or "drop" or "count"
            or "apply" or "start" or "init" or "origin" or "history" or "per" or "need" or "require" or "consume"
            or "spend" or "sell" or "buy" or "mvp" or "last" or "prev" or "base" or "bonus" or "mult" or "cap"
            or "limit" or "gain" or "add" or "sub" or "delta" or "change" or "fee" or "tax" or "wage" or "rent"
            or "refresh" or "remove" or "day" or "total" or "today" or "debt" or "shop" or "cur" or "current" or "player" or "run" or "rank"
            or "use" or "nowuse" or "get" or "gethouse" or "ground" or "house" or "toll" or "eff"
            or "ban" or "banish" or "reroll" or "skip" or "seal" or "cancel" or "auth" or "access" or "session")
            return false;
        return !token.Contains("cost", StringComparison.Ordinal)
            && !token.Contains("price", StringComparison.Ordinal)
            && !token.Contains("reward", StringComparison.Ordinal)
            && !token.Contains("drop", StringComparison.Ordinal)
            && !token.Contains("rate", StringComparison.Ordinal)
            && !token.Contains("delay", StringComparison.Ordinal)
            && !token.Contains("max", StringComparison.Ordinal)
            && !token.Contains("min", StringComparison.Ordinal)
            && !token.Contains("init", StringComparison.Ordinal)
            && !token.Contains("start", StringComparison.Ordinal)
            && !token.Contains("apply", StringComparison.Ordinal)
            && !token.Contains("need", StringComparison.Ordinal)
            && !token.Contains("limit", StringComparison.Ordinal)
            && !token.Contains("count", StringComparison.Ordinal);
    }

    public static bool IsCoreManagementResource(string token) => token is
        "food" or "grain" or "grains" or "ration" or "rations" or "rice" or "wheat"
        or "wood" or "lumber" or "timber" or "stone" or "iron" or "ore" or "coal" or "oil" or "fuel" or "water"
        or "supply" or "supplies" or "provision" or "provisions" or "manpower" or "population"
        or "morale" or "loyalty" or "honor" or "honour" or "reputation" or "prestige" or "renown" or "fame"
        or "influence" or "authority" or "piety" or "favor" or "favour" or "harmony" or "popularity"
        or "happiness" or "happyvalue" or "mood" or "prosperity";

    public static ResourceNameClue? ResourceClue(string token) => token switch
    {
        _ when IsCurrentHealth(token) => new("M-0232", "health"),
        "hpleft" or "hearts" or "currenthearts" => new("M-0232", "health"),
        _ when IsMaximumHealth(token) => new("M-0233", "health", true),
        "maxhearts" or "maximumhearts" => new("M-0233", "health", true),
        "will" or "willpower" or "currentwill"
            or "moves" or "movesleft" or "remainingmoves" or "movecount"
            or "movepoints" or "movementpoints" or "worldmovepoints"
            or "currentmovepoints" or "currentmovementpoints" or "remainingmovepoints"
            or "curmovepoints" or "currmovepoints"
            or "steps" or "stepsleft" or "remainingsteps" or "stepcount"
            or "turns" or "turnsleft" or "remainingturns"
            or "actionpoints" or "actionpoint" or "currentactionpoints" or "currentap" or "ap" => new("M-0007", "moves"),
        "maxwill" or "maxmoves" or "maxmovepoints" or "maxmovementpoints" or "maxworldmovepoints"
            or "maxsteps" or "maxturns" or "maxactionpoints" or "maxap" => new("M-0007", "moves", true),
        "currentmana" or "curmana" or "currmana" or "currentmp" or "curmp" or "currmp" or "mana" or "mp"
            or "reiki" or "currentreiki" or "curreiki" or "currreiki"
            or "spirit" or "currentspirit" or "curspirit" or "currspirit" or "spiritpower"
            or "qi" or "currentqi" or "aura" or "currentaura" => new("M-0008", "mana"),
        "maxmana" or "manamax" or "maxmp" or "maximummana" or "maximummp"
            or "maxreiki" or "maximumreiki" or "maxspirit" or "maximumspirit"
            or "maxqi" or "maximumqi" or "maxaura" => new("M-0008", "mana", true),
        "currentstamina" or "curstamina" or "currstamina" or "stamina"
            or "currentendurance" or "curendurance" or "currendurance" or "endurance" => new("M-0007", "stamina"),
        "maxstamina" or "maximumstamina" or "basestamina"
            or "maxendurance" or "maximumendurance" or "baseendurance" => new("M-0007", "stamina", true),
        "currentenergy" or "curenergy" or "currenergy" or "energy"
            or "coreenergy" or "reactorenergy"
            or "flyingtimeleft" or "flytimeleft" or "jetpack" or "jetpackfuel" or "airinlungs" or "oxygen"
            or "currentflow" or "curflow" or "currflow" or "flow"
            or "currentfocus" or "curfocus" or "currfocus" or "focus"
            or "currentpoise" or "curpoise" or "currpoise" or "poise" => new("M-0007", "energy"),
        "maxenergy" or "maximumenergy" or "coreenergycap" or "energycap" or "energycapacity"
            or "flytimemax" or "maxflytime" or "airinlungsmax" or "maxoxygen"
            or "maxflow" or "maximumflow"
            or "maxfocus" or "maximumfocus" or "maxpoise" or "maximumpoise" => new("M-0007", "energy", true),
        "currentshield" or "curshield" or "currshield" or "shield"
            or "energyshieldenergy" or "shieldenergy" => new("M-0235", "shield"),
        "maxshield" or "maximumshield" or "energyshieldcapacity" or "shieldcapacity" => new("M-0236", "shield", true),
        "currentarmor" or "curarmor" or "currarmor" or "currentarmour" or "armorvalue" => new("M-0005", "armor"),
        "maxarmor" or "maximumarmor" or "maxarmour" or "maximumarmour" => new("M-0005", "armor", true),
        "ammo" or "currentammo" or "curammo" or "currammo" or "roundsleft" or "ammoinclip" or "currentmag" or "clip" or "iclip" or "clipammo" or "reserveammo" or "rgammo" => new("M-0009", "ammo"),
        "maxammo" or "maximumammo" or "maxround" or "maxrounds" or "clipsize" or "magazinesize" => new("M-0009", "ammo", true),
        "credits" or "funds" or "startmoney" or "mpstartmoney" => new("M-0064", "currency"),
        "wood" or "lumber" or "stone" or "mineral" or "minerals" or "ore" or "iron" or "coal"
            or "food" or "oil" or "fuel" or "mercury" or "sulfur" or "crystal" or "crystals"
            or "gemstones" or "stardust" or "glory" or "orb" or "military" or "inhabitant"
            or "soulstone" or "soulstones" or "soulstoneamount" or "soulstonenum" or "mithril" or "mithrilamount"
            or "essence" or "essenceamount" or "shards" or "shardamount"
            or "gems" or "gemamount" or "gemnum" or "gemsnum" or "gemcount" or "crystalnum"
            or "heartstone" or "heartstonenum" or "featsnum"
            or "evopoints" or "evolutionpoints" or "dnapoints" or "dna" or "mutationpoints" or "genepoints" => new("M-0065", token),
        "maxwood" or "maxlumber" => new("M-0065", "wood", true),
        "maxstone" => new("M-0065", "stone", true),
        "maxmineral" or "maxminerals" => new("M-0065", "mineral", true),
        "maxore" => new("M-0065", "ore", true),
        "maxiron" => new("M-0065", "iron", true),
        "maxfood" => new("M-0065", "food", true),
        "maxfuel" => new("M-0065", "fuel", true),
        "maxoil" => new("M-0065", "oil", true),
        "maxcoal" => new("M-0065", "coal", true),
        "maxmilitary" or "usedmilitary" => new("M-0065", "military", token == "maxmilitary"),
        "maxinhabitant" or "usedinhabitant" => new("M-0065", "inhabitant", token == "maxinhabitant"),
        "maxglory" => new("M-0065", "glory", true),
        "maxorb" => new("M-0065", "orb", true),
        _ when IsMoney(token) => new("M-0064", "currency"),
        _ => null
    };

    /// <summary>
    /// Resolves a resource clue from the leaf token, falling back to immediate resource-controller owner context
    /// for generic value members (e.g. <c>FlowController._value</c>, <c>PoiseController._curValue</c>).
    /// </summary>
    public static ResourceNameClue? ResourceClueForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string leaf = GameplayToken(SemanticKey(path));
        var pathParts = ScopeParts(path);
        if (pathParts.Length >= 2)
        {
            string immediateOwner = GameplayToken(pathParts[^2]);
            if (immediateOwner is "regen" or "regeneration" or "recovery" or "recover" or "heal" or "healing"
                && (IsCurrentHealth(leaf) || IsCurrentMana(leaf)
                    || leaf is "stamina" or "energy" or "shield" or "armor"))
            {
                // e.g. `main_hero.regen.health` is a per-tick regeneration amount, never current HP.
                return null;
            }
        }
        if (ResourceClue(leaf) is { } direct)
        {
            if (direct.ConceptId != "M-0065" || !IsInventoryQuantity(path))
                return direct;
        }
        if (leaf is not ("value" or "curvalue" or "currentvalue" or "currvalue" or "maxvalue" or "maximumvalue"
            or "internalcurrent" or "internalmax" or "current" or "max" or "quantity" or "amount" or "count"))
            return null;
        var parts = pathParts;
        if (parts.Length < 2) return null;
        int ownerIdx = parts.Length - 2;
        string owner = GameplayToken(parts[ownerIdx]);
        if (owner.Length > 0 && owner.All(char.IsAsciiDigit) && ownerIdx > 0)
            owner = GameplayToken(parts[--ownerIdx]);
        if (owner is "resource" or "stat" or "value" or "counter" or "entry" or "field" or "data" or "item" && ownerIdx > 0)
            owner = GameplayToken(parts[ownerIdx - 1]);
        bool isMax = leaf is "maxvalue" or "maximumvalue" or "internalmax" or "max";
        if (leaf is "quantity" or "amount" or "count")
        {
            if (IsMoney(owner) || owner is "credits" or "funds")
                return new("M-0064", "gold", false);
            return null;
        }
        if (owner.Contains("health", StringComparison.Ordinal))
            return isMax ? new("M-0233", "health", true) : new("M-0232", "health");
        if (owner.Contains("stamina", StringComparison.Ordinal))
            return new("M-0007", "stamina", isMax);
        if (owner.Contains("mana", StringComparison.Ordinal))
            return new("M-0008", "mana", isMax);
        if (owner.Contains("flow", StringComparison.Ordinal) || owner.Contains("focus", StringComparison.Ordinal)
            || owner.Contains("poise", StringComparison.Ordinal) || owner.Contains("energy", StringComparison.Ordinal))
            return new("M-0007", "energy", isMax);
        if (owner.Contains("shield", StringComparison.Ordinal))
            return isMax ? new("M-0236", "shield", true) : new("M-0235", "shield");
        if (IsMoney(owner) || owner is "credits" or "funds")
            return new("M-0064", "gold", isMax);
        if (owner is "wood" or "lumber" or "ore" or "iron" or "stone" or "mineral" or "minerals" or "gem" or "gems" or "gemstones"
            or "crystal" or "crystals" or "mercury" or "sulfur" or "dust" or "stardust" or "food" or "oil" or "coal" or "fuel")
            return new("M-0065", owner, isMax);
        if (owner.Contains("movepoint", StringComparison.Ordinal) || owner.Contains("actionpoint", StringComparison.Ordinal))
            return new("M-0007", "moves", isMax);
        return null;
    }

    public static bool IsActivity(string token) => token is "gametime" or "elapsedtime" or "remainingtime" or "playbacktime"
        or "previousplaybacktime" or "experience" or "experiencerest" or "experienceoverflow" or "totalexperience" or "currentexperience" or "xp";

    // A name describes a candidate role. It cannot establish live ownership or a resolved field.
    public static HealthNameClue HealthRoleClue(string path, NumberKind kind)
    {
        if (!Enum.IsDefined(kind) || string.IsNullOrWhiteSpace(path)) return HealthNameClue.None;
        var parts = ScopeParts(path).Select(RoleToken).ToArray();
        if (parts.Length == 0 || parts.Any(IsDisplayScope)) return HealthNameClue.None;

        string token = parts[^1];
        string parent = parts.Length > 1 ? Unqualified(parts[^2]) : "";
        bool healthContext = IsCurrentHealth(parent) || parent is "hitpoints" or "healthstats" or "healthcomponent";
        string capToken = Unqualified(token);

        bool current = token is "currenthealth" or "currenthp" or "curhealth" or "curhp" or "currhealth" or "currhp" or "currenthitpoints"
            || healthContext && (token is "current" or "currentvalue" or "cur" or "curvalue" or "currvalue");
        bool effective = capToken is "effectivemaxhealth" or "effectivemaximumhealth" or "effectivemaxhp" or "effectivehealthcap"
            || healthContext && (capToken is "effectivemax" or "effectivemaximum" or "effectivecap" or "effectivecapacity");
        if (current || effective)
        {
            if (parts.Take(parts.Length - 1).Select(Unqualified)
                .Any(part => IsNonLiveScope(part) || part is "cache" or "cached" or "derived" or "computed"))
                return HealthNameClue.Ambiguous;
            return current ? HealthNameClue.Current : HealthNameClue.EffectiveMaximum;
        }

        bool ambiguous = IsCurrentHealth(token) || capToken is "hitpoints" or "maxhealth" or "maximumhealth" or "maxhp" or "healthcap"
            or "healthcapacity" or "basehealth" or "basehp" or "basemaxhealth" or "cachedhealth" or "cachedmaxhealth"
            or "derivedhealth" or "derivedmaxhealth" or "totalhealth" or "healthpercent" or "healthratio"
            || (healthContext || parts.Length == 1) && (capToken is "max" or "maximum" or "cap" or "capacity")
            || healthContext && (capToken is "value" or "base" or "basemax" or "basemaximum"
                or "cached" or "cachedmax" or "derived" or "derivedmax" or "computed" or "total" or "percent" or "ratio");
        return ambiguous ? HealthNameClue.Ambiguous : HealthNameClue.None;

        static string RoleToken(string part)
        {
            int end = part.IndexOf('>');
            if (part.StartsWith('<') && end > 1) part = part[1..end];
            var token = Normalize(part);
            return token.StartsWith("the", StringComparison.Ordinal) ? token["the".Length..] : token;
        }
    }

    static string[] ScopeParts(string path)
    {
        if (DictionaryKey(path) is { } key)
        {
            string context = path[..path.IndexOf("[\"", StringComparison.Ordinal)] + "." + key;
            return context.Split(['.', ':', '/', '\\', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        return path.Split(['.', ':', '/', '\\', '+', '[', ']'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    static string Unqualified(string token) => token.StartsWith("current", StringComparison.Ordinal)
        ? token["current".Length..] : token;

    static bool IsDisplayScope(string token)
    {
        token = Unqualified(token);
        return token is "ui" or "widget" or "view" or "presentation"
            || token.StartsWith("hud", StringComparison.Ordinal) || token.EndsWith("hud", StringComparison.Ordinal)
            || token.StartsWith("render", StringComparison.Ordinal) || token.EndsWith("renderer", StringComparison.Ordinal)
            || token.StartsWith("preview", StringComparison.Ordinal) || token.EndsWith("preview", StringComparison.Ordinal)
            || token.StartsWith("display", StringComparison.Ordinal) || token.EndsWith("healthbar", StringComparison.Ordinal)
            || token.EndsWith("viewmodel", StringComparison.Ordinal);
    }

    public static int MetadataHintPriority(string path)
    {
        string[] parts = ScopeParts(path);
        if (parts.Length == 0) return 2;
        if (parts.Any(part => IsNonLiveScope(part) || IsDisplayScope(Normalize(part)))) return 3;

        string name = parts[^1];
        int end = name.IndexOf('>');
        if (name.StartsWith('<') && end > 1)
            name = name[1..end]; // A managed property backing field carries its original name in angle brackets.
        string token = Normalize(name);
        string parent = parts.Length > 1 ? Normalize(parts[^2]) : "";
        if (IsCurrentHealth(token) || IsMoney(token) || IsInventoryQuantity(path)
            || (token is "current" or "value") && IsCurrentHealth(parent))
            return 0;
        if (IsMaximumHealth(token) || IsActivity(token))
            return 1;
        return 2;
    }

    // Display-only classification of declarations. This does not change observation priorities.
    public static bool IsPresentationHintNoise(string path) => ScopeParts(path).Any(part =>
    {
        string token = GameplayToken(SemanticKey(part));
        return IsDisplayScope(token) || token is "audio" or "audiosource" or "audiomixer" or "sfx"
            or "sound" or "volume" or "mastervolume" or "musicvolume" or "sfxvolume" or "soundvolume"
            or "light" or "lighting" or "lightintensity" or "lightcolor" or "canvas" or "shader"
            || token.StartsWith("debug", StringComparison.Ordinal) || token.StartsWith("postprocess", StringComparison.Ordinal)
            || part.StartsWith("UI", StringComparison.Ordinal) && part.Length > 2 && char.IsUpper(part[2]);
    });

    public static bool IsNonLiveScope(string part) => Normalize(part) is "base" or "default" or "defaults" or "config"
        or "configuration" or "gameproperties" or "template" or "templates" or "preview" or "price" or "cost"
        or "defaultprofile" or "defaultplayerprofile" or "templateprofile" or "templateplayerprofile"
        or "devprofile" or "devplayerprofile" or "developmentprofile" or "developmentplayerprofile";

    public static string? DictionaryKey(string path)
    {
        int start = path.IndexOf("[\"", StringComparison.Ordinal);
        return start > 0 && path.EndsWith("\"]", StringComparison.Ordinal) ? path[(start + 2)..^2] : null;
    }

    public static bool IsInventoryQuantity(string path)
    {
        if (DictionaryKey(path) is not { } key) return false;
        string[] parts = key.Split('.');
        if (parts.Length < 2 || !parts[^2].Equals("inventory", StringComparison.OrdinalIgnoreCase)) return false;
        string item = Normalize(parts[^1]);
        return char.IsAsciiLetter(item.FirstOrDefault()) && !IsActivity(item)
            && parts.All(IsLiveQuantityPart) && IsLiveQuantityPart(path[..path.IndexOf("[\"", StringComparison.Ordinal)]);
    }

    static bool IsLiveQuantityPart(string part)
    {
        if (part.Length == 0 || !part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') || IsNonLiveScope(part))
            return false;
        string token = Normalize(part);
        return token is not ("count" or "size" or "limit" or "limits" or "bonus" or "reward"
                or "max" or "maximum" or "maxstats" or "maximumstats")
            && !QuantityMetadata.Any(marker => token.StartsWith(marker, StringComparison.Ordinal) || token.EndsWith(marker, StringComparison.Ordinal))
            && !token.EndsWith("price", StringComparison.Ordinal) && !token.EndsWith("cost", StringComparison.Ordinal);
    }
}
