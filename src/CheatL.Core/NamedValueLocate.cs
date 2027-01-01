// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text.RegularExpressions;

namespace CheatL.Core;

public sealed record NamedValueQueryItem(
    string Label,
    double Value,
    bool IsPercent,
    double? UnitMultiplier,
    string RawValueText);

public sealed record NamedValueMatch(
    EnginePlayer Player,
    EngineAttribute Field,
    NamedValueQueryItem Query,
    int TotalScore,
    int ValueScore,
    int NameScore,
    string ScaleHint,
    string MatchReason,
    bool IsInventoryItem);

/// <summary>
/// Cross-game generic "Name + Value" targeted locator engine.
/// Parses human HUD pairs (e.g. "赞誉点=3345", "生命 20", "耐久 1500", "声誉 50%", "核心能量 45.7M"),
/// matches exact/rounded/percent/fixed-point/unit-scaled live storage, and fuses value uniqueness,
/// bidirectional Chinese-English gameplay stems, and ownership topology. Zero game-specific hardcoding.
/// </summary>
public static class NamedValueLocate
{
    static readonly (string[] ZhTriggers, string[] EnStems)[] BidirectionalStems =
    [
        (["生命", "血量", "血条", "血", "耐久", "红心", "心", "体力条", "生命值", "生命数"],
            ["hp", "health", "life", "lives", "durability", "vitality", "heart", "hearts", "hitpoint", "healthpoint"]),
        (["赞誉", "声誉", "声望", "名望", "荣誉", "威望", "口碑", "信誉"],
            ["reputation", "prestige", "kudosh", "kudos", "silver", "fame", "honor", "honour", "renown", "glory", "overallreputation"]),
        (["金钱", "资金", "现金", "金币", "余额", "钱", "货币", "经费", "钞票", "银币", "铜钱", "信用点"],
            ["money", "gold", "coin", "coins", "cash", "balance", "currency", "fund", "funds", "credit", "credits", "wealth", "silver", "totalsilver", "nowmoney"]),
        (["银行", "存款", "储蓄"],
            ["bank", "deposit", "savings", "nowbank", "bankmoney", "bankbalance"]),
        (["子弹", "弹药", "弹匣", "备弹", "炮弹", "箭", "箭矢"],
            ["ammo", "clip", "magazine", "bullet", "bullets", "round", "rounds", "arrow", "arrows", "shell"]),
        (["法力", "蓝量", "蓝", "魔力", "灵力", "灵气", "专注", "架势"],
            ["mana", "mp", "magic", "spirit", "reiki", "focus", "flow", "poise"]),
        (["能量", "电力", "核心能量", "能源", "电量", "燃料"],
            ["energy", "power", "battery", "fuel", "coreenergy", "reactor", "charge"]),
        (["体力", "耐力", "精力"],
            ["stamina", "endurance", "sp", "vigor", "energy"]),
        (["护盾", "护甲", "防御", "盾", "防"],
            ["shield", "armor", "armour", "defense", "defence", "barrier", "def"]),
        (["攻击", "伤害", "战力", "威力", "物攻", "法攻"],
            ["attack", "atk", "damage", "dmg", "power", "offence", "spellpower"]),
        (["经验", "经验值"],
            ["exp", "xp", "experience"]),
        (["等级", "级别", "品阶", "阶位"],
            ["level", "lv", "lvl", "rank", "tier"]),
        (["宝石", "水晶", "钻石", "魂石", "灵魂石", "秘银", "精华", "碎片"],
            ["gem", "gems", "crystal", "crystals", "diamond", "soulstone", "mithril", "essence", "shard"]),
        (["技能点", "天赋点", "属性点", "点数", "进化", "科研", "科技", "dna"],
            ["skillpoint", "talentpoint", "statpoint", "upgradepoint", "points", "dna", "evo", "evolution", "mutation", "research", "tech"]),
        (["速度", "移速", "攻速", "射速"],
            ["speed", "spd", "movespeed", "attackspeed", "velocity", "firerate"]),
        (["暴击", "幸运", "气运", "闪避"],
            ["crit", "critical", "luck", "fortune", "fate", "dodge", "evasion"]),
        (["步数", "回合", "行动点", "行动力"],
            ["move", "moves", "step", "steps", "turn", "turns", "actionpoints", "movepoints", "ap", "will"]),
        (["骰子", "卡片", "卡牌", "手牌", "牌"],
            ["dice", "card", "cards", "deck", "hand"]),
        (["粮食", "食物", "肉", "小麦", "面包"],
            ["food", "grain", "wheat", "meat", "bread", "ration"]),
        (["木材", "木", "木头", "原木", "橡木", "松木", "柳木", "枫木", "桦木", "树枝"],
            ["wood", "lumber", "timber", "plank", "log", "logs", "oak", "pine", "willow", "maple", "birch", "stick", "twig"]),
        (["石材", "石料", "石矿", "石头", "石"],
            ["stone", "rock", "slab", "brick"]),
        (["铁矿", "铁", "钢", "铜矿", "铜", "煤矿", "煤", "硅石", "硅", "钛石", "钛", "矿石", "矿物", "矿块", "锭"],
            ["iron", "steel", "copper", "coal", "silicon", "titanium", "ore", "mineral", "material", "lump", "bar", "ingot"]),
        (["亚麻", "麻", "布料", "棉花", "羊毛", "兽皮", "皮革", "绳子", "羽毛", "骨头"],
            ["flax", "hemp", "cloth", "cotton", "wool", "hide", "leather", "rope", "feather", "bone"]),
        (["种子", "玉米", "土豆", "洋葱", "草莓", "胡萝卜", "番茄", "草药", "蘑菇", "浆果", "鸟巢"],
            ["seed", "corn", "potato", "onion", "strawberry", "carrot", "tomato", "herb", "mushroom", "berry", "berries", "nest", "bird"]),
        (["鱼", "虾", "鲑鱼", "鳟鱼", "龙虾", "蟹", "鲨鱼"],
            ["fish", "shrimp", "salmon", "trout", "lobster", "crab", "shark"]),
        (["药水", "魔药", "药瓶", "卷轴", "符文", "绷带"],
            ["potion", "elixir", "flask", "vial", "scroll", "rune", "bandage"]),
        (["水", "石油", "油", "氧气"],
            ["water", "oil", "fuel", "oxygen"]),
        (["人口", "居民", "村民", "工人", "士兵", "部队"],
            ["population", "inhabitant", "citizen", "villager", "worker", "soldier", "military", "troop", "manpower"]),
        (["士气", "幸福", "满意度", "忠诚", "好感", "理智", "饥饿"],
            ["morale", "happiness", "happy", "satisfaction", "loyalty", "trust", "affinity", "sanity", "hunger"]),
        (["股份", "股票"],
            ["share", "shares", "stock", "stocks"]),
        (["星", "星数", "星辰", "星级"],
            ["star", "stars"]),
        (["钥匙", "令牌", "票券", "筹码", "刷新", "重随"],
            ["key", "keys", "token", "tokens", "ticket", "chip", "reroll", "banish", "seal"])
    ];

    static readonly Regex NumericTokenRegex = new(
        @"^([+-]?\d+(?:\.\d+)?)\s*(%|mj|kw|mw|gj|k|m|b|w|万|亿|千|百万)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Split pairs on CJK/semicolon/newline delimiters or ASCII commas that are NOT thousands separators (e.g. $199,700 / 1,000,000).
    static readonly Regex DelimiterRegex = new(
        @"(?:[，;；\r\n]|(?<!\d),|,(?!\d{3}(?!\d)))+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Parses single or multiple "Name=Value" or "Name Value" pairs from free-form player input.
    /// Supports currency prefixes ($/¥/€/£), thousands commas (3,345), percentages (50%), and units (45.7M, 10万, 80kW).
    /// </summary>
    public static IReadOnlyList<NamedValueQueryItem> Parse(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return [];
        var results = new List<NamedValueQueryItem>();
        string normalized = rawInput.Trim()
            .Replace('＝', '=')
            .Replace('：', ':')
            .Replace('\t', ' ');

        // Split into whitespace/comma segments while preserving explicit `key=val` or `key:val` bindings.
        var chunks = DelimiterRegex.Split(normalized);
        foreach (string chunk in chunks)
        {
            string trimmed = chunk.Trim();
            if (trimmed.Length == 0) continue;

            // Tokenize by spaces, accumulating multi-word labels (e.g. "Core Energy 45.7M", "Gold Pieces=255")
            // while supporting explicit `key=val`, `key val`, `cur/max` ("生命 85/120"), and inline attached ("生命20").
            var tokens = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var pendingLabel = new List<string>(3);
            for (int i = 0; i < tokens.Length; i++)
            {
                string tok = tokens[i].Trim();
                int sep = tok.IndexOfAny(['=', ':']);
                if (sep > 0)
                {
                    string lbl = tok[..sep].Trim();
                    string valStr = tok[(sep + 1)..].Trim();
                    if (valStr.Length == 0 && i + 1 < tokens.Length)
                    {
                        valStr = tokens[++i].Trim();
                    }
                    if (pendingLabel.Count > 0 && lbl.Length > 0)
                        lbl = string.Join(" ", pendingLabel) + " " + lbl;
                    pendingLabel.Clear();
                    if (lbl.Length > 0 && TryParseNumericOrRatioToken(valStr, out double v, out bool isPct, out double? mult))
                    {
                        results.Add(new(lbl, v, isPct, mult, valStr));
                    }
                    continue;
                }

                // Numeric (or cur/max) token completes any accumulated label tokens (e.g. "赞誉点 3345", "Core Energy 45.7M", "生命 85/120").
                if (TryParseNumericOrRatioToken(tok, out double numVal, out bool numPct, out double? numMult))
                {
                    if (pendingLabel.Count > 0)
                    {
                        results.Add(new(string.Join(" ", pendingLabel), numVal, numPct, numMult, tok));
                        pendingLabel.Clear();
                    }
                    continue;
                }

                // Inline attached suffix without space/separator (e.g. "生命20", "赞誉点3345", "声誉50%", "生命85/120")
                int numStart = FindAttachedNumericStart(tok);
                if (numStart > 0)
                {
                    string lbl = tok[..numStart].Trim();
                    string valStr = tok[numStart..].Trim();
                    if (lbl.Length > 0 && TryParseNumericOrRatioToken(valStr, out double attVal, out bool attPct, out double? attMult))
                    {
                        if (pendingLabel.Count > 0)
                            lbl = string.Join(" ", pendingLabel) + " " + lbl;
                        pendingLabel.Clear();
                        results.Add(new(lbl, attVal, attPct, attMult, valStr));
                        continue;
                    }
                }

                if (pendingLabel.Count >= 3) pendingLabel.RemoveAt(0);
                pendingLabel.Add(tok);
            }
        }
        return results;
    }

    static bool TryParseNumericOrRatioToken(string raw, out double value, out bool isPercent, out double? unitMultiplier)
    {
        if (TryParseNumericToken(raw, out value, out isPercent, out unitMultiplier))
            return true;
        value = 0; isPercent = false; unitMultiplier = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        int slash = raw.IndexOf('/');
        if (slash <= 0 || slash >= raw.Length - 1 || raw.IndexOf('/', slash + 1) >= 0)
            return false;
        string left = raw[..slash].Trim();
        string right = raw[(slash + 1)..].Trim();
        if (!TryParseNumericToken(left, out double cur, out bool leftPct, out double? leftMult)
            || !TryParseNumericToken(right, out double max, out bool rightPct, out _)
            || leftPct || rightPct || cur < 0 || max <= 0)
            return false;
        // Reject calendar dates like 2026/12 (year >= 1900 paired with month 1..12).
        if (cur >= 1900 && cur <= 2100 && max >= 1 && max <= 12)
            return false;
        if (cur > max * 1.5 && max < 100)
            return false;
        value = cur;
        unitMultiplier = leftMult;
        return true;
    }

    static int FindAttachedNumericStart(string token)
    {
        if (token.Length < 2 || char.IsAsciiDigit(token[0])) return -1;
        for (int i = 1; i < token.Length; i++)
        {
            char c = token[i];
            if ((char.IsAsciiDigit(c) || c is '$' or '¥' or '￥' or '€' or '£') && !char.IsAsciiDigit(token[i - 1]))
            {
                // Avoid splitting identifiers like `hp1` or `mp2` unless preceding char is CJK or non-letter
                if (char.IsAsciiLetter(token[i - 1]) && token[i - 1] < 128)
                    continue;
                if (token[i - 1] is '/' or '-' or '.')
                    continue;
                return i;
            }
        }
        return -1;
    }

    public static bool TryParseNumericToken(string raw, out double value, out bool isPercent, out double? unitMultiplier)
    {
        value = 0;
        isPercent = false;
        unitMultiplier = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim()
            .TrimStart('$', '¥', '￥', '€', '£', '+')
            .Replace(",", "", StringComparison.Ordinal)
            .Replace("_", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal);
        if (s.Length == 0) return false;

        var m = NumericTokenRegex.Match(s);
        if (!m.Success) return false;
        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double baseNum)
            || !double.IsFinite(baseNum))
            return false;

        string suffix = m.Groups[2].Value.ToLowerInvariant();
        switch (suffix)
        {
            case "":
                value = baseNum;
                return true;
            case "%":
                value = baseNum;
                isPercent = true;
                return true;
            case "k" or "kw" or "千":
                unitMultiplier = 1_000d;
                value = baseNum * 1_000d;
                return true;
            case "w" or "万":
                unitMultiplier = 10_000d;
                value = baseNum * 10_000d;
                return true;
            case "m" or "mj" or "mw" or "百万":
                unitMultiplier = 1_000_000d;
                value = baseNum * 1_000_000d;
                return true;
            case "b" or "gj":
                unitMultiplier = 1_000_000_000d;
                value = baseNum * 1_000_000_000d;
                return true;
            case "亿":
                unitMultiplier = 100_000_000d;
                value = baseNum * 100_000_000d;
                return true;
            default:
                return false;
        }
    }

    public static IReadOnlySet<string> ExpandSemanticStems(string label)
    {
        var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(label)) return stems;
        string trimmed = label.Trim();
        string low = trimmed.ToLowerInvariant();

        // Add any direct ASCII alphanumeric words from user input (e.g. "HP", "DNA", "Kudosh", "Gold")
        int start = -1;
        for (int i = 0; i <= low.Length; i++)
        {
            bool ok = i < low.Length && char.IsAsciiLetter(low[i]);
            if (ok && start < 0) start = i;
            else if (!ok && start >= 0)
            {
                if (i - start >= 2) stems.Add(low[start..i]);
                start = -1;
            }
        }

        foreach (var (zhTriggers, enStems) in BidirectionalStems)
        {
            bool hit = false;
            foreach (string zh in zhTriggers)
            {
                if (low.Contains(zh, StringComparison.OrdinalIgnoreCase))
                {
                    hit = true;
                    break;
                }
            }
            if (!hit)
            {
                foreach (string en in enStems)
                {
                    if (stems.Contains(en) || (en.Length >= 4 && low.Contains(en, StringComparison.OrdinalIgnoreCase)))
                    {
                        hit = true;
                        break;
                    }
                }
            }
            if (hit)
            {
                foreach (string en in enStems) stems.Add(en);
            }
        }
        return stems;
    }

    public static (bool Matched, int ValueScore, string ScaleHint) MatchValue(NamedValueQueryItem query, double liveValue)
    {
        if (!double.IsFinite(liveValue)) return (false, 0, "");

        if (query.IsPercent)
        {
            double normTarget = query.Value / 100.0;
            if (liveValue >= -0.001 && liveValue <= 1.05 && Math.Abs(liveValue - normTarget) <= 0.035)
                return (true, 96, "归一化 0~1");
            double pctTol = Math.Max(0.6, Math.Abs(query.Value) * 0.02);
            if (Math.Abs(liveValue - query.Value) <= pctTol)
                return (true, 100, "");
            return (false, 0, "");
        }

        if (query.UnitMultiplier.HasValue)
        {
            double tol = Math.Max(query.UnitMultiplier.Value * 0.02, Math.Abs(query.Value) * 0.02);
            if (Math.Abs(liveValue - query.Value) <= tol)
                return (true, 92, $"单位换算 {query.RawValueText}");
            return (false, 0, "");
        }

        double diff = Math.Abs(liveValue - query.Value);
        if (diff <= 1e-4)
            return (true, 100, "");

        // HUD often truncates or rounds floating-point values (e.g. 20.49 shown as 20, or 57.74 shown as 57.7)
        if (Math.Abs(query.Value) >= 1.0)
        {
            bool queryIsInt = Math.Abs(query.Value - Math.Round(query.Value)) < 1e-6;
            if (queryIsInt && (Math.Abs(Math.Floor(liveValue) - query.Value) < 1e-6
                || Math.Abs(Math.Round(liveValue) - query.Value) < 1e-6))
            {
                return (true, 92, "取整显示");
            }
            if (!queryIsInt && diff <= 0.06)
            {
                return (true, 92, "小数近似");
            }
        }

        // Fixed-point storage scaling (e.g. centi-HP 150000 = 1500, deci-stat 150 = 15, milli-unit 1500000 = 1500)
        if (query.Value >= 1.0 && Math.Abs(query.Value - Math.Round(query.Value)) < 1e-6)
        {
            if (Math.Abs(liveValue - query.Value * 100.0) <= 50.0)
                return (true, 86, "100× 定点存储");
            if (Math.Abs(liveValue - query.Value * 10.0) <= 5.0)
                return (true, 84, "10× 定点存储");
            if (Math.Abs(liveValue - query.Value * 1000.0) <= 500.0)
                return (true, 82, "1000× 定点存储");
        }

        return (false, 0, "");
    }

    public static int ScoreSemanticName(NamedValueQueryItem query, EngineAttribute field, string displayTitle, IReadOnlySet<string> stems)
    {
        string qLabel = query.Label.Trim();
        if (qLabel.Length == 0) return 0;
        string cleanTitle = displayTitle
            .Replace("推测：", "", StringComparison.Ordinal)
            .Replace("待判断：", "", StringComparison.Ordinal)
            .Trim();

        int best = 0;
        if (cleanTitle.Length > 0)
        {
            if (cleanTitle.Equals(qLabel, StringComparison.OrdinalIgnoreCase))
                best = Math.Max(best, 85);
            else if (cleanTitle.Contains(qLabel, StringComparison.OrdinalIgnoreCase)
                || (cleanTitle.Length >= 2 && qLabel.Contains(cleanTitle, StringComparison.OrdinalIgnoreCase)))
                best = Math.Max(best, 68);
        }

        string leaf = EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(field.Name));
        if (leaf.Length == 0 && field.Name.LastIndexOf('.') is int dot && dot >= 0 && dot + 1 < field.Name.Length)
            leaf = EngineFieldNames.GameplayToken(field.Name[(dot + 1)..]);
        string pathLow = (field.SourceName.Length > 0 ? field.SourceName : field.Name).ToLowerInvariant();
        string ownerLow = (field.Structure?.OwnerClassToken ?? "").ToLowerInvariant();

        if (stems.Count > 0)
        {
            foreach (string stem in stems)
            {
                if (leaf.Equals(stem, StringComparison.OrdinalIgnoreCase))
                    best = Math.Max(best, 76);
                else if (stem.Length >= 3 && leaf.Contains(stem, StringComparison.OrdinalIgnoreCase))
                    best = Math.Max(best, 60);
                else if (stem.Length >= 4 && (ownerLow.Contains(stem, StringComparison.OrdinalIgnoreCase)
                    || pathLow.Contains(stem, StringComparison.OrdinalIgnoreCase)))
                    best = Math.Max(best, 32);
            }
        }
        return best;
    }

    public static IReadOnlyList<NamedValueMatch> RankLiveCandidates(
        EngineSnapshot snapshot,
        NamedValueQueryItem query,
        string languageCode = "zh-CN",
        int maxResults = 8,
        Func<EngineAttribute, string?>? itemTitleResolver = null)
    {
        if (snapshot.Players.Count == 0) return [];
        var stems = ExpandSemanticStems(query.Label);
        var hits = new List<NamedValueMatch>();

        foreach (var player in snapshot.Players)
        {
            bool isInvPlayer = player.Identity.EndsWith(":inventory", StringComparison.Ordinal);
            foreach (var field in player.Fields)
            {
                if (field.Type == "Bool" || !TrainerCatalog.IsScalarField(field)) continue;
                if (!double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double liveVal)
                    || !double.IsFinite(liveVal))
                    continue;

                bool matched = false;
                int valueScore = 0;
                string scaleHint = "";
                if (field.EditScale != 1.0 && double.IsFinite(field.EditScale) && field.EditScale > 0)
                {
                    double shownVal = liveVal * field.EditScale;
                    if (double.IsFinite(shownVal))
                    {
                        var (sMatch, sScore, sHint) = MatchValue(query, shownVal);
                        if (sMatch)
                        {
                            matched = true;
                            valueScore = sScore;
                            scaleHint = sHint.Length > 0 ? $"显示换算·{sHint}" : "显示换算";
                        }
                    }
                }
                if (!matched)
                {
                    (matched, valueScore, scaleHint) = MatchValue(query, liveVal);
                }
                if (!matched) continue;

                // For inventory items, evaluate BOTH the localized display title (e.g. "橡木原木") and raw label ("OakLog").
                string displayTitle = isInvPlayer
                    ? (itemTitleResolver?.Invoke(field) is { Length: > 0 } resolved ? resolved
                        : (!string.IsNullOrWhiteSpace(field.Label) ? field.Label : TrainerCatalog.LocalizedTitle(field, languageCode)))
                    : TrainerCatalog.LocalizedTitle(field, languageCode);
                int nameScore = ScoreSemanticName(query, field, displayTitle, stems);
                if (isInvPlayer && !string.IsNullOrWhiteSpace(field.Label) && !string.Equals(displayTitle, field.Label, StringComparison.Ordinal))
                    nameScore = Math.Max(nameScore, ScoreSemanticName(query, field, field.Label, stems));
                // Searching for 0 requires semantic name confirmation so zero-value lookups target named items/fields rather than unrelated zeros.
                if (Math.Abs(query.Value) < 1e-6 && nameScore < 32)
                    continue;
                // For scaled/approximate matches (like ×100 or 10×), require either name/stem affinity or writable core topology
                if (valueScore < 90 && nameScore == 0 && field.Structure?.Topology is not ("player_core" or "player_child"))
                    continue;

                int topoBonus = field.Structure?.Topology switch
                {
                    "player_core" => 26,
                    "player_child" => 20,
                    "inventory_item" => 22,
                    "player_nested" => 16,
                    "scene_manager" => 8,
                    "resource" => 2,
                    "tool" => -40,
                    _ => isInvPlayer ? 22 : 0
                };
                int writeBonus = field.CanTrialWrite ? 22 : -15;
                int penalty = 0;
                if (field.EditScope is "派生缓存" or "配置（高级）" || field.RevertProne || field.ObservedSnapback)
                    penalty -= 28;
                string leaf = EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(field.Name));
                if (leaf.StartsWith("init", StringComparison.Ordinal) || leaf.StartsWith("initial", StringComparison.Ordinal)
                    || leaf.StartsWith("default", StringComparison.Ordinal) || leaf.StartsWith("start", StringComparison.Ordinal))
                    penalty -= 26;

                int total = valueScore + nameScore + topoBonus + writeBonus + penalty + Math.Clamp(field.EvidenceRank, 0, 12);
                string reason = (scaleHint.Length > 0, nameScore >= 60, nameScore > 0) switch
                {
                    (true, true, _) => $"{scaleHint} + 语义吻合",
                    (true, false, true) => $"{scaleHint} + 语境相关",
                    (true, false, false) => $"{scaleHint}（归属核心）",
                    (false, true, _) => "精确数值 + 语义吻合",
                    (false, false, true) => "精确数值 + 语境相关",
                    _ => "精确数值命中"
                };

                hits.Add(new(player, field, query, total, valueScore, nameScore, scaleHint, reason, isInvPlayer));
            }
        }

        return hits
            .OrderByDescending(static h => h.TotalScore)
            .ThenByDescending(static h => h.NameScore)
            .ThenByDescending(static h => h.ValueScore)
            .ThenByDescending(static h => h.Field.CanTrialWrite ? 1 : 0)
            .ThenBy(static h => h.Field.Name.Length)
            .Take(maxResults)
            .ToArray();
    }

    /// <summary>
    /// Searches live attributes and inventory items by bare display/semantic name when the user omits a numeric value
    /// (e.g. "甘蔗", "活血草", "金币", "柳木"). Never fabricates unowned items; returns empty when no live match exists.
    /// </summary>
    public static IReadOnlyList<NamedValueMatch> RankLiveByNameOnly(
        EngineSnapshot snapshot,
        string rawQuery,
        string languageCode = "zh-CN",
        int maxResults = 8,
        Func<EngineAttribute, string?>? itemTitleResolver = null)
    {
        string qText = (rawQuery ?? "").Trim();
        if (snapshot.Players.Count == 0 || qText.Length == 0 || qText.Length > 64) return [];
        var query = new NamedValueQueryItem(qText, 0, false, null, "");
        var stems = ExpandSemanticStems(qText);
        var hits = new List<NamedValueMatch>();

        foreach (var player in snapshot.Players)
        {
            bool isInvPlayer = player.Identity.EndsWith(":inventory", StringComparison.Ordinal);
            foreach (var field in player.Fields)
            {
                if (field.Type == "Bool" || !TrainerCatalog.IsScalarField(field)) continue;
                string displayTitle = isInvPlayer
                    ? (itemTitleResolver?.Invoke(field) is { Length: > 0 } resolved ? resolved
                        : (!string.IsNullOrWhiteSpace(field.Label) ? field.Label : TrainerCatalog.LocalizedTitle(field, languageCode)))
                    : TrainerCatalog.LocalizedTitle(field, languageCode);
                int nameScore = ScoreSemanticName(query, field, displayTitle, stems);
                if (!string.IsNullOrWhiteSpace(field.Label) && !string.Equals(displayTitle, field.Label, StringComparison.Ordinal))
                    nameScore = Math.Max(nameScore, ScoreSemanticName(query, field, field.Label, stems));
                // Require a direct title match (>=68) or exact leaf stem match (76); avoid loose substring stem false positives without a value.
                if (nameScore < 68) continue;

                int topoBonus = field.Structure?.Topology switch
                {
                    "player_core" => 24,
                    "player_child" => 18,
                    "inventory_item" => 22,
                    "player_nested" => 14,
                    "tool" => -40,
                    _ => isInvPlayer ? 22 : 0
                };
                int writeBonus = field.CanTrialWrite ? 20 : -15;
                int total = nameScore + topoBonus + writeBonus + Math.Clamp(field.EvidenceRank, 0, 12);
                hits.Add(new(player, field, query, total, 0, nameScore, "", "按名称命中", isInvPlayer));
            }
        }

        return hits
            .OrderByDescending(static h => h.TotalScore)
            .ThenByDescending(static h => h.NameScore)
            .ThenByDescending(static h => h.Field.CanTrialWrite ? 1 : 0)
            .ThenBy(static h => h.Field.Name.Length)
            .Take(maxResults)
            .ToArray();
    }
}
