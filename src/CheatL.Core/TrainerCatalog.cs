using System.Globalization;

namespace CheatL.Core;

// Presentation only: these priorities never grant ownership, write or lock permission.
public sealed record TrainerFeature(string Key, string Title, int Priority, IReadOnlyList<EngineAttribute> Modes,
    int EvidenceOrder = int.MaxValue)
{
    public string DisplayTitle => TrainerCatalog.ChineseTitle(Modes[0]);
}
public enum TrainerGameplay { General, Combat, Story, Growth, Construction, DrivingSurvival }
public static partial class TrainerCatalog
{
    public static string NormalizeSearch(string query)
    {
        string trimmed = (query ?? "").Trim();
        return trimmed switch
        {
            "移速" => "移动速度",
            "血量" or "生命值" => "生命",
            "蓝量" or "魔力" => "法力",
            "攻速" => "攻击速度",
            "耐力" => "体力",
            "金钱" or "钱" => "金币",
            _ => trimmed
        };
    }

    public static bool MatchesSearchQuery(string? rawQuery, params string?[] haystacks)
    {
        string query = (rawQuery ?? "").Trim();
        if (query.Length == 0) return true;
        string[] tokens = query.Split([' ', '\t', '　'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return true;
        foreach (string rawToken in tokens)
        {
            bool matched = false;
            foreach (string candidate in ExpandSearchToken(rawToken))
            {
                string compactToken = CompactSearchToken(candidate);
                foreach (string? hay in haystacks)
                {
                    if (string.IsNullOrEmpty(hay)) continue;
                    if (hay.Contains(candidate, StringComparison.OrdinalIgnoreCase)
                        || (compactToken.Length >= 2 && CompactSearchToken(hay).Contains(compactToken, StringComparison.OrdinalIgnoreCase)))
                    {
                        matched = true;
                        break;
                    }
                }
                if (matched) break;
            }
            if (!matched) return false;
        }
        return true;
    }

    static string[] ExpandSearchToken(string token) => token.Trim() switch
    {
        "移速" => ["移动速度", "移速"],
        "血量" or "生命值" => ["生命", token.Trim()],
        "蓝量" or "魔力" => ["法力", token.Trim()],
        "攻速" => ["攻击速度", "攻速"],
        "耐力" => ["体力", "耐力"],
        "金钱" or "钱" => ["金币", "金钱", "钱"],
        "上限" => ["上限", "最大"],
        _ => [token.Trim()]
    };

    static string CompactSearchToken(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var chars = new char[text.Length];
        int len = 0;
        foreach (char c in text)
        {
            if (c is not ('_' or '.' or '-' or ' ' or '\t' or ':'))
                chars[len++] = c;
        }
        return len == text.Length ? text : new string(chars, 0, len);
    }
    public static bool IsScalarField(EngineAttribute field)
        => field.Type is "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Float32" or "Float64" or "Bool";

    public static string LocalizedTitle(EngineAttribute field, string? languageCode) =>
        TrainerFieldLocalization.LocalizedTitle(field, languageCode);

    public static string LocalizeDisplayLabel(EngineAttribute field, string zhLabel, string? languageCode) =>
        TrainerFieldLocalization.LocalizeDisplayLabel(field, zhLabel, languageCode);

    // Table labels are cached per column. Prefer exact terms over inferred compounds.
    public static string? TableTerm(string path, string language)
    {
        string key = EngineFieldNames.SemanticKey(path);
        return EngineFieldNames.StatFor(path,key)?.Label(language) ?? GameplayVocabulary.Lookup(key,language,compose:false);
    }

    public static string PendingJudgmentSuffix(string? languageCode) =>
        TrainerFieldLocalization.PendingJudgmentSuffix(languageCode);

    // Display terms only. A translated name never changes the field's identity or evidence.
    public static string ChineseTitle(EngineAttribute field)
    {
        const string tentative = "推测：";
        const string quantitySuffix = " 数量";
        string label = field.Label.Trim();
        bool guessed = label.StartsWith(tentative, StringComparison.Ordinal);
        string name = guessed ? label[tentative.Length..].TrimStart()
            : label.StartsWith("待判断：", StringComparison.Ordinal) ? label["待判断：".Length..].TrimStart() : label;
        string member = EngineFieldNames.SemanticKey(field.Name);
        if (member.Length == 0 && field.Name.LastIndexOf('.') is int lastDot && lastDot >= 0 && lastDot + 1 < field.Name.Length)
        {
            string tail = field.Name[(lastDot + 1)..];
            if (tail.Length <= 48 && char.IsAsciiLetter(tail[0]) && tail.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                member = tail;
        }

        if (field.Structure?.Topology is "inventory_item" or "rtti_inventory"
            && name.Length > 0 && name is not ("待判断" or "推测"))
        {
            if (HasChinese(name)) return label;
            if ((TranslateAssetIdentifierZh(name) ?? TranslateTokenPhrase(name)) is { Length: > 0 } itemZh) return itemZh;
            return name;
        }
        if (field.Meaning?.CalculationRole == "quantity" && name.EndsWith(quantitySuffix, StringComparison.Ordinal))
        {
            string item = name[..^quantitySuffix.Length];
            if (!HasChinese(item))
            {
                string? translated = TranslateFieldTerm(item) ?? GameplayVocabulary.Lookup(item, "zh-CN");
                return translated == null ? item + " 数量 · 待译" : (guessed ? tentative : "") + translated + "数量";
            }
        }
        if ((name is "" or "库存数量" || name.StartsWith("库存数量 · ", StringComparison.Ordinal))
            && EngineFieldNames.IsInventoryQuantity(field.Name))
        {
            string? translated = TranslateFieldTerm(member) ?? GameplayVocabulary.Lookup(member, "zh-CN");
            if (translated != null)
            {
                string suffix = name.StartsWith("库存数量 · ", StringComparison.Ordinal) ? name["库存数量".Length..] : "";
                return tentative + translated + "数量" + suffix;
            }
            if (name is "" or "库存数量") return member + " 数量 · 待译";
        }
        if (field.Meaning?.ConceptId == "M-0194"
            && (name is "待判断" or "推测" || !HasChinese(name)
                || FeatureVocabulary.Concepts.TryGetValue("M-0194", out var supplyConcept) && name == supplyConcept.Label)
            && TranslateFieldTerm(member, SupplyFieldTerms) is { } supplyTerm)
            return tentative + supplyTerm;
        if (name is not ("待判断" or "推测") && HasChinese(name) && name.Contains(" · ", StringComparison.Ordinal))
        {
            int sep = name.IndexOf(" · ", StringComparison.Ordinal);
            if (sep > 0 && sep + 3 < name.Length)
            {
                string head = name[..sep];
                string tail = name[(sep + 3)..];
                if (head is "资源" or "货币" or "储量" && !HasChinese(tail)
                    && TranslateAssetIdentifierZh(tail) is { Length: > 0 } tailZh)
                    return (guessed ? tentative : "") + head + " · " + tailZh;
            }
            return label;
        }
        if (field.Meaning?.Basis != "adapter_contract" && !field.Name.StartsWith("tp:",StringComparison.Ordinal)
            && EngineFieldNames.StatFor(field.Name,member)?.Label("zh-CN") is { } specific)
            return tentative + specific;
        if (name is not ("待判断" or "推测") && HasChinese(name))
        {
            int sep = name.IndexOf(" · ", StringComparison.Ordinal);
            if (sep > 0 && sep + 3 < name.Length)
            {
                string head = name[..sep];
                string tail = name[(sep + 3)..];
                if (head is "资源" or "货币" or "储量" && !HasChinese(tail)
                    && TranslateAssetIdentifierZh(tail) is { Length: > 0 } tailZh)
                    return (guessed ? tentative : "") + head + " · " + tailZh;
            }
            return label;
        }
        if (field.Meaning?.ConceptId is not { Length: > 0 } &&
            EngineFieldNames.ScalarContext(field)?.In("zh-CN") is { } context)
            return tentative + context;
        if (FeatureVocabulary.Concepts.TryGetValue(field.Meaning?.ConceptId ?? "", out var concept))
            return field.Meaning?.Basis == "adapter_contract" && !guessed ? concept.Label : tentative + concept.Label;

        string? contextual = ContextualOwnerTerm(field.Name, member);
        if (contextual != null) return tentative + contextual;
        // An exact standalone field can share its label with the save editor. Keep the
        // context-specific vocabulary for qualified paths and composed phrases.
        string? term = GameplayVocabulary.FieldRootTitle(field.Name)
            ?? TranslateFieldTerm(member) ?? TranslateFieldTerm(name)
            ?? GameplayVocabulary.Lookup(member, "zh-CN", compose: false)
            ?? GameplayVocabulary.Lookup(name, "zh-CN", compose: false);
        if (term != null) return tentative + term;
        string root = CompoundFieldMember(field, member);
        string? priorZh = RuntimePriorGuide.Default.TryResolveZhPlayerLabel(member)
            ?? RuntimePriorGuide.Default.TryResolveZhPlayerLabel(root);
        if (priorZh != null) return tentative + priorZh;
        string? compound = TranslateFieldTerm(root) ?? TranslateCompoundField(root) ?? TranslateCompoundField(name)
            ?? ComposeName(root, "zh-CN")
            ?? TranslateTokenPhrase(root) ?? TranslateTokenPhrase(name)
            ?? GameplayVocabulary.Lookup(member, "zh-CN") ?? GameplayVocabulary.Lookup(name, "zh-CN");
        if (compound != null) return tentative + compound;
        return name.Length > 0 && name is not ("待判断" or "推测") && name != member && name != field.Name
            ? Untranslated(name) : Untranslated();

        string Untranslated(string context = "")
        {
            if (field.Name.StartsWith("il2cpp.", StringComparison.Ordinal) || field.Name.StartsWith("mono.", StringComparison.Ordinal)
                || field.Name.StartsWith("lua.", StringComparison.Ordinal) || field.Name.StartsWith("luajit.", StringComparison.Ordinal))
            {
                string shortMember = member.Length > 0 ? member : field.Name;
                string owner = field.Structure?.OwnerClassToken is { Length: > 0 } ownerTok
                    ? ownerTok
                    : ExtractManagedOwner(field.SourceName, field.Name);
                return owner.Length > 0 && !owner.Equals(shortMember, StringComparison.OrdinalIgnoreCase)
                    ? $"{shortMember} · {owner} · 待译"
                    : $"{shortMember} · 待译";
            }
            return context.Length == 0
                ? field.Name + " · 待译" : field.Name + " · " + context + " · 待译";
        }
        static string ExtractManagedOwner(string sourceName, string fullName)
        {
            string source = !string.IsNullOrEmpty(sourceName) && !sourceName.Contains(" -> ", StringComparison.Ordinal)
                ? sourceName : fullName;
            var segs = source.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 2 && segs[0] is "il2cpp" or "mono" or "lua" or "luajit") return segs[^2];
            return segs.Length >= 2 ? segs[^2] : "";
        }
        static bool HasChinese(string value) => value.Any(c => c is >= '\u3400' and <= '\u9fff');
    }

    static readonly Dictionary<string, string> AssetWordZh = new(StringComparer.OrdinalIgnoreCase)
    {
        ["metal"] = "金属", ["metals"] = "金属", ["mineral"] = "矿物", ["minerals"] = "矿物",
        ["organic"] = "有机", ["organics"] = "有机物", ["matter"] = "物质", ["organicmatter"] = "有机物",
        ["polymer"] = "聚合物", ["polymers"] = "聚合物", ["enriched"] = "富集", ["alloy"] = "合金",
        ["iron"] = "铁", ["copper"] = "铜", ["bronze"] = "青铜", ["silver"] = "银", ["gold"] = "金币",
        ["steel"] = "钢", ["titanium"] = "钛", ["silicon"] = "硅", ["carbon"] = "碳", ["uranium"] = "铀",
        ["coal"] = "煤炭", ["wood"] = "木材", ["stone"] = "石头", ["ore"] = "矿石", ["crystal"] = "水晶",
        ["gem"] = "宝石", ["scrap"] = "废料", ["plastic"] = "塑料", ["rubber"] = "橡胶", ["fabric"] = "织物",
        ["chemical"] = "化学品", ["acid"] = "酸液", ["oil"] = "石油", ["water"] = "水", ["gas"] = "气体",
        ["food"] = "食物", ["raw"] = "生", ["cooked"] = "熟", ["meal"] = "餐食", ["rawfood"] = "生食", ["cookedmeal"] = "熟食",
        ["feast"] = "大餐", ["soup"] = "汤", ["tomato"] = "番茄", ["tomatosoup"] = "番茄汤",
        ["mush"] = "糊糊", ["ration"] = "口粮", ["bread"] = "面包", ["meat"] = "肉", ["fish"] = "鱼",
        ["dumplings"] = "饺子", ["coffee"] = "咖啡", ["tea"] = "茶",
        ["radiation"] = "辐射", ["filter"] = "过滤器", ["oxygen"] = "氧气", ["fuel"] = "燃料",
        ["battery"] = "电池", ["energy"] = "能量", ["power"] = "电力", ["plasma"] = "等离子",
        ["shield"] = "护盾", ["anomaly"] = "异常", ["charge"] = "充能", ["recharge"] = "充能", ["recharger"] = "充能器",
        ["sample"] = "样本", ["samples"] = "样本", ["planetary"] = "行星",
        ["chip"] = "芯片", ["circuit"] = "电路", ["component"] = "零件", ["module"] = "模块",
        ["core"] = "核心", ["qcore"] = "量子核心", ["upgrade"] = "升级", ["console"] = "游戏机", ["game"] = "游戏",
        ["challenge"] = "挑战", ["damaged"] = "损坏", ["broken"] = "破损",
        ["repair"] = "修理", ["kit"] = "工具包", ["medkit"] = "医疗包", ["stim"] = "兴奋剂",
        ["suit"] = "防护服", ["pack"] = "背包", ["scanner"] = "扫描仪", ["flashlight"] = "手电筒",
        ["beacon"] = "信标", ["tower"] = "信号塔", ["pylon"] = "桥墩", ["bridge"] = "桥梁",
        ["outpost"] = "前哨站", ["sensor"] = "传感器", ["gravity"] = "重力",
        ["drill"] = "钻头", ["rock"] = "岩石", ["hook"] = "钩爪", ["long"] = "加长",
        ["wrench"] = "扳手", ["cable"] = "电缆", ["wire"] = "电线", ["ammo"] = "弹药",
        ["grenade"] = "手雷", ["turret"] = "炮塔", ["drone"] = "无人机", ["farm"] = "农场",
        ["advanced"] = "高级", ["non"] = "非", ["auto"] = "自动", ["automining"] = "自动采矿", ["autominig"] = "自动采矿",
        ["collectible"] = "收藏品", ["custom"] = "定制", ["video"] = "录像带",
        ["miner"] = "矿工", ["guard"] = "守卫", ["refiner"] = "精炼师", ["technician"] = "技师",
        ["guitar"] = "吉他", ["dumbbells"] = "哑铃", ["gym"] = "健身房",
        ["neutralizer"] = "中和器", ["polygonal"] = "多边形", ["unlocker"] = "解锁器",
        ["currency"] = "货币", ["money"] = "金钱", ["coin"] = "硬币", ["coins"] = "硬币", ["credit"] = "信用点", ["credits"] = "信用点",
        ["dummy"] = "占位", ["dumy"] = "占位",
        ["fiber"] = "纤维", ["sap"] = "树液", ["seed"] = "种子", ["seeds"] = "种子",
        ["parsnip"] = "防风草", ["turnip"] = "芜菁", ["potato"] = "土豆", ["cauliflower"] = "花椰菜",
        ["melon"] = "甜瓜", ["pumpkin"] = "南瓜", ["berry"] = "浆果", ["berries"] = "浆果",
        ["herb"] = "草药", ["flower"] = "花朵", ["clay"] = "黏土", ["hay"] = "干草", ["bait"] = "鱼饵",
        ["torch"] = "火把", ["plank"] = "木板", ["planks"] = "木板", ["log"] = "原木", ["logs"] = "原木",
        ["stick"] = "木棍", ["sticks"] = "木棍", ["axe"] = "斧头", ["hoe"] = "锄头", ["pickaxe"] = "镐子",
        ["scythe"] = "镰刀", ["watering"] = "浇水", ["can"] = "壶", ["wateringcan"] = "浇水壶",
        ["sword"] = "剑", ["dagger"] = "匕首", ["club"] = "木棒", ["rod"] = "钓竿", ["fishing"] = "钓鱼",
        ["fertilizer"] = "肥料", ["bomb"] = "炸弹", ["chest"] = "箱子", ["fence"] = "栅栏", ["gate"] = "大门",
        ["quartz"] = "石英", ["geode"] = "晶球", ["slime"] = "史莱姆", ["egg"] = "蛋", ["milk"] = "牛奶",
        ["cheese"] = "奶酪", ["honey"] = "蜂蜜", ["jelly"] = "果酱", ["juice"] = "果汁", ["wine"] = "果酒",
        ["beer"] = "啤酒", ["salad"] = "沙拉", ["cake"] = "蛋糕", ["pie"] = "派",
        ["bust"] = "半身像", ["busts"] = "半身像", ["portrait"] = "肖像", ["portraits"] = "肖像",
        ["deed"] = "地契", ["deeds"] = "地契", ["crest"] = "徽章", ["crests"] = "徽章",
        ["shard"] = "碎片", ["shards"] = "碎片", ["memory"] = "记忆", ["memories"] = "记忆",
        ["blueprint"] = "蓝图", ["blueprints"] = "蓝图", ["provision"] = "补给", ["provisions"] = "补给",
        ["heirloom"] = "祖产", ["heirlooms"] = "祖产", ["bandage"] = "绷带", ["bandages"] = "绷带",
        ["antivenom"] = "解毒药", ["shovel"] = "铲子", ["shovels"] = "铲子", ["holy"] = "圣",
        ["laudanum"] = "鸦片酊", ["medicinal"] = "药用", ["skeleton"] = "万能", ["key"] = "钥匙", ["keys"] = "钥匙",
        ["blood"] = "鲜血", ["aegis"] = "庇护鳞片", ["firewood"] = "柴火", ["supply"] = "补给", ["supplies"] = "补给"
    };

    public static bool TryLookupAssetWordZh(string key, out string zh) =>
        AssetWordZh.TryGetValue(key, out zh!);

    public static string? TranslateAssetIdentifierZh(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.EndsWith("_C", StringComparison.Ordinal) && s.Length > 2) s = s[..^2];
        if (AssetWordZh.TryGetValue(s, out string? exact)) return exact;

        var parts = new List<string>();
        foreach (string seg in s.Split(['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (AssetWordZh.ContainsKey(seg)) { parts.Add(seg); continue; }
            int start = 0;
            for (int i = 1; i < seg.Length; i++)
            {
                if (char.IsUpper(seg[i]) && char.IsLower(seg[i - 1]))
                {
                    parts.Add(seg[start..i]);
                    start = i;
                }
            }
            parts.Add(seg[start..]);
        }
        if (parts.Count == 0) return null;

        var translated = new List<string>(parts.Count);
        int hits = 0;
        for (int i = 0; i < parts.Count;)
        {
            if (i + 1 < parts.Count && AssetWordZh.TryGetValue(parts[i] + parts[i + 1], out string? pairZh))
            {
                translated.Add(pairZh);
                hits += 2;
                i += 2;
                continue;
            }
            if (AssetWordZh.TryGetValue(parts[i], out string? wordZh))
            {
                translated.Add(wordZh);
                hits++;
            }
            else
            {
                translated.Add(parts[i]);
            }
            i++;
        }
        if (hits == 0) return null;
        return hits == parts.Count ? string.Concat(translated) : string.Join(" · ", translated);
    }

    public static string? ContextualOwnerTerm(string fullName, string member)
    {
        string leaf = EngineFieldNames.GameplayToken(member);
        var parts = (EngineFieldNames.SemanticPath(fullName) ?? fullName).Split(['.', ':', '/', '\\', '+'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            string directOwner = EngineFieldNames.GameplayToken(parts[^2]);
            if (directOwner is "regen" or "regeneration" or "recovery" or "recover" or "heal" or "healing")
            {
                if (leaf is "health" or "hp" or "life") return "生命回复";
                if (leaf is "mana" or "mp") return "法力回复";
                if (leaf is "stamina" or "endurance") return "体力回复";
                if (leaf is "shield") return "护盾回复";
                if (leaf is "energy") return "能量回复";
            }
        }
        if (leaf is not ("value" or "curvalue" or "currentvalue" or "currvalue" or "maxvalue" or "maximumvalue"
            or "internalcurrent" or "internalmax" or "current" or "max" or "ison" or "ismaxed"
            or "level" or "rank" or "tier" or "score" or "points"))
            return null;
        if (parts.Length < 2) return null;
        string owner = EngineFieldNames.GameplayToken(parts[^2]);
        if (owner is "resource" or "stat" or "value" or "counter" or "entry" or "field" or "data" or "item" && parts.Length >= 3)
            owner = EngineFieldNames.GameplayToken(parts[^3]);
        if (leaf is "level" or "rank" or "tier" or "score" or "points")
        {
            bool isRankLeaf = leaf is "level" or "rank" or "tier";
            if (owner.Contains("honor", StringComparison.Ordinal) || owner.Contains("honour", StringComparison.Ordinal)
                || owner.Contains("reputation", StringComparison.Ordinal) || owner.Contains("prestige", StringComparison.Ordinal)
                || owner.Contains("renown", StringComparison.Ordinal) || owner.Contains("fame", StringComparison.Ordinal))
                return isRankLeaf ? "名望 / 荣誉等级" : "名望 / 荣誉值";
            if (owner.Contains("loyalty", StringComparison.Ordinal))
                return isRankLeaf ? "忠诚度等级" : "忠诚度";
            if (owner.Contains("affinity", StringComparison.Ordinal) || owner.Contains("favor", StringComparison.Ordinal)
                || owner.Contains("favour", StringComparison.Ordinal) || owner.Contains("friendship", StringComparison.Ordinal)
                || owner.Contains("relationship", StringComparison.Ordinal) || owner.Contains("trust", StringComparison.Ordinal))
                return isRankLeaf ? "好感度等级" : "好感度";
            return null;
        }
        if (leaf is "ison" or "ismaxed")
        {
            if (owner.Contains("godmode", StringComparison.Ordinal)) return "上帝模式开关";
            if (owner.Contains("dontdie", StringComparison.Ordinal) || owner.Contains("nodie", StringComparison.Ordinal)) return "不死模式开关";
            if (owner.Contains("damage", StringComparison.Ordinal)) return "最大伤害开关";
            if (owner.Contains("noclip", StringComparison.Ordinal)) return "穿墙模式开关";
            return null;
        }
        bool isMax = leaf is "maxvalue" or "maximumvalue" or "internalmax" or "max";
        if (owner.Contains("flow", StringComparison.Ordinal) || owner.Contains("focus", StringComparison.Ordinal))
            return isMax ? "最大专注" : "当前专注";
        if (owner.Contains("poise", StringComparison.Ordinal))
            return isMax ? "最大架势" : "当前架势";
        if (owner.Contains("stamina", StringComparison.Ordinal))
            return isMax ? "最大体力" : "当前体力";
        if (owner.Contains("health", StringComparison.Ordinal))
            return isMax ? "最大生命" : "当前生命";
        if (owner.Contains("mana", StringComparison.Ordinal))
            return isMax ? "最大法力" : "当前法力";
        if (owner.Contains("movepoint", StringComparison.Ordinal) || owner.Contains("actionpoint", StringComparison.Ordinal))
            return isMax ? "行动步数上限" : "行动步数";
        return owner switch
        {
            "gold" or "money" or "coin" or "coins" => "金币",
            "wood" or "lumber" => "木材",
            "ore" => "矿石",
            "mineral" or "minerals" => "矿物",
            "iron" => "铁",
            "stone" => "石材",
            "fuel" => "燃料",
            "gem" or "gems" or "gemstones" => "宝石",
            "crystal" or "crystals" => "水晶",
            "mercury" => "水银",
            "sulfur" => "硫磺",
            "dust" => "魔尘",
            "stardust" => "星尘",
            "food" => "食物",
            "oil" => "石油",
            "coal" => "煤炭",
            _ => null
        };
    }

    public static bool IsRecognizedGameplayKey(string key) =>
        FieldTerms.ContainsKey(EngineFieldNames.GameplayToken(key));

    // Display evidence for the numeric member itself; never infer a permission or an owner.
    public static ResourceNameClue? BoundResource(EngineAttribute field)
    {
        if (EngineFieldNames.ResourceClueForPath(field.Name) is not { } clue || !field.CanTrialWrite || !IsScalarField(field) || field.Type == "Bool"
            || string.IsNullOrWhiteSpace(field.StorageBinding) || field.Structure?.SupersededByPair == true
            || field.Structure?.StorageKind is "cache" or "initial" or "readonly" or "derived_cache" or "total_cache"
            || field.EditScope is "配置（高级）" or "只改总计" || IsDerivedCacheField(field)
            || !double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || !double.IsFinite(value) || value < 0
            || NonPlayerState(field.Name) || field.SourceName.Length != 0 && NonPlayerState(field.SourceName)) return null;
        // A named material in an empty inventory slot is not evidence of held stock.
        // Zero remains meaningful on a bound service balance or capacity.
        if (value == 0 && clue is { ConceptId: "M-0065", IsCapacity: false }
            && EngineFieldNames.IsInventoryQuantity(field.Name)) return null;
        if (field.Meaning?.ConceptId is { Length: > 0 } declared && !clue.MatchesConcept(declared)) return null;
        return clue;
    }

    internal static EngineFieldNames.Stat? BoundStat(EngineAttribute field)
    {
        if (EngineFieldNames.StatFor(field.Name,EngineFieldNames.SemanticKey(field.Name)) is not { } stat
            || !field.CanTrialWrite || field.Type=="Bool" || !IsScalarField(field) || string.IsNullOrWhiteSpace(field.StorageBinding)
            || field.Structure?.SupersededByPair==true || field.EditScope is "配置（高级）" or "只改总计" or "派生缓存"
            || field.Structure?.StorageKind is "cache" or "initial" or "readonly" or "derived_cache" or "total_cache"
            || IsDerivedCacheField(field) || EngineScalarReview.AnonymousWorld(field)
            || !double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || !double.IsFinite(value) || NonPlayerState(field.Name) || field.SourceName.Length != 0 && NonPlayerState(field.SourceName)
            || field.Name.Split(['.', '/', ':']).Any(x=>EngineFieldNames.GameplayToken(x) is "cost" or "preview" or "npc" or "template"))
            return null;
        return stat;
    }

    static bool NonPlayerState(string path) => EngineFieldNames.MetadataHintPriority(path) == 3
            || EngineFieldNames.IsPresentationHintNoise(path)
            || (EngineFieldNames.SemanticPath(path) ?? path).Split(['.', ':', '/', '\\', '+'])
                .Any(part =>
                {
                    string tok = EngineFieldNames.GameplayToken(part);
                    return tok is "cache" or "cached" or "derived" or "computed" or "settings"
                        || tok.Contains("monster", StringComparison.Ordinal)
                        || tok.Contains("enemy", StringComparison.Ordinal)
                        || tok.Contains("enemies", StringComparison.Ordinal)
                        || tok.Contains("modifier", StringComparison.Ordinal)
                        || tok.Contains("difficulty", StringComparison.Ordinal);
                });

    // Only direct readings qualify. A coincidental suffix on a timer, toggle or debug path is not a match.
    internal static bool IsPlayerCounter(EngineAttribute field, string token) =>
        token is "actionpoints" or "movementpoints" or "troopcount" or "rerollcharges" or "upgradepoints"
            or "life" or "currentlife" or "lives" or "currentlives" or "remaininglives" or "playerlives"
            or "soulstone" or "mithril" or "reroll" or "banish" or "seal"
            or "population" or "happiness" or "morale" or "satisfaction" or "reputation" or "overallreputation"
            or "wood" or "stone" or "food" or "iron"
        && field.CanTrialWrite && field.Type!="Bool" && HasScalarReading(field) && !string.IsNullOrWhiteSpace(field.StorageBinding)
        && field.Structure?.SupersededByPair != true && field.Structure?.StorageKind is not ("cache" or "initial" or "readonly" or "derived_cache" or "total_cache")
        && field.EditScope is not ("配置（高级）" or "只改总计" or "派生缓存") && !IsDerivedCacheField(field)
        && !EngineScalarReview.AnonymousWorld(field) && !NonPlayerState(field.Name)
        && (field.SourceName.Length==0 || !NonPlayerState(field.SourceName))
        && double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
        && double.IsFinite(value) && value>=0
        && (value!=0 || !EngineFieldNames.IsInventoryQuantity(field.Name));

    public static string? BoundHealthConcept(EngineAttribute field) =>
        BoundResource(field) is { GenreTerm: "health" } health ? health.ConceptId : null;

    // A vocabulary match may recommend a display section for an already bound
    // scalar. Snapshot and adapter checks still own all application decisions.
    public static string? RecognizedFieldTier(EngineAttribute field)
    {
        if (!field.CanTrialWrite || !HasScalarReading(field) || string.IsNullOrWhiteSpace(field.StorageBinding)
            || field.Structure?.SupersededByPair == true
            || field.EditScope is "派生缓存" or "配置（高级）") return null;
        if (IsTentativeGameSwitch(field)) return "其它已识别";
        string token = EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(field.Name));
        if (BoundStat(field) is { } stat) return stat.Bonus ? "主要" : "核心状态";
        if (EngineFieldNames.ResourceClueForPath(field.Name) != null)
            return BoundResource(field) == null ? null : "核心状态";
        if (IsPlayerCounter(field,token)) return "核心状态";
        bool isNativeCvar = field.Structure?.Topology == "native_cvar";
        if (isNativeCvar)
        {
            bool isNicheWeaponKnob = token.Contains("pistol", StringComparison.Ordinal)
                || token.Contains("revolver", StringComparison.Ordinal)
                || token.Contains("rifle", StringComparison.Ordinal)
                || token.Contains("shotgun", StringComparison.Ordinal)
                || token.Contains("smg", StringComparison.Ordinal)
                || token.Contains("flamethrower", StringComparison.Ordinal)
                || token.Contains("crossbow", StringComparison.Ordinal)
                || token.Contains("buggy", StringComparison.Ordinal);
            if (!isNicheWeaponKnob && (token is "cheatgodmode" or "godmode" or "nodamage" or "invincible" or "invulnerable"
                or "infinitestamina" or "unlimitedstamina" or "infinitehealth" or "infinitehp"
                or "infiniteammo" or "unlimitedammo" or "infinitearrows" or "unlimitedarrows"
                or "infiniteenergy" or "infiniteoxygen" or "infinitefuel" or "infinitebattery"
                or "infinitedurability" or "infinitewater" or "noreload" or "norecoil"
                or "noradiation" or "nostress" or "freezetime" or "noweight" or "zeroweight" or "ignorestorage"
                or "infiniteresources" or "isinfiniteresources" or "infiniteresource"
                or "ignorecost" or "ignorecostcheatenabled" or "nocost"
                or "freebuilding" or "freebuildingupgrades" or "noresearchcost" or "freecraft"
                or "instantbuild" or "instantcraft" or "instantresearch" or "instantmining"
                or "donotrequireparentresearch" or "novillagerupkeep" or "noanimalupkeep"
                or "noupkeep" or "nobuildingdamage" or "unlocktimescale" or "allowcheatkeys"
                or "buildingsdonothavemaintenancecost" or "unitsdonothavemaintenancecost"
                or "onehitkill" or "nocooldown" or "cheatunlimitedmoney" or "unlimitedmoney"
                or "cheatunlimitedammo" or "cheatfreebuild" or "freebuild"
                or "cheatbuildingsignorelimit" or "cheatunlimitedactivations" or "cheatnoclip" or "noclip"
                or "maxhealth" or "maxhealthtotalmul" or "maxstamina" or "maxstaminamultiplier"
                or "maxstaminadrainfactor" or "maxstaminadrainenabled" or "healthregenerationenabled"
                or "maxinventorysize" or "carryweight" or "maxcarryweight" or "furychargemultiplier"
                or "durabilitybonus" or "movespeed" or "sprintspeed" or "jumpheight"
                or "skillpoints" or "experiencepoints" or "actionsxpmultiplier" or "criticalhitdamagemul"
                or "bulletreloadspeed" or "buffaddhealthmul" or "chargeweapondurabilitymul"
                or "buildingspeedmultiplier" or "debugdamagefactoroverride" or "ammospeedfactor"
                or "weaponmaxfireratemodificationfactor"))
                return "核心状态";
            if (isNicheWeaponKnob) return "主要";
            if (GameplayFieldTerms.ContainsKey(token)) return "主要";
        }
        if (IsGameSwitch(field))
            return "核心状态";
        bool active = field.Type == "Bool" ? bool.TryParse(field.Value, out bool enabled) && enabled
            : double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                && double.IsFinite(value) && value != 0;
        if (!active) return null;

        if (EngineFieldNames.IsInventoryQuantity(field.Name))
            return IsTransientInventoryToken(token) ? "主要" : "核心状态";

        if (token is "skillpoints" or "upgradepoints" or "talentpoints"
            or "rerolls" or "banishes" or "freererolls")
            return "核心状态";
        if (!GameplayFieldTerms.ContainsKey(token)) return null;
        return token is "invulnerable" or "instantwaves" or "isendlessrun"
            or "currentwave" or "nbofwaves" or "currentdifficulty" ? "核心状态" : "主要";
    }

    public static bool IsTransientInventoryToken(string token) =>
        token.StartsWith("floating", StringComparison.Ordinal)
        || token.StartsWith("dropped", StringComparison.Ordinal)
        || token.StartsWith("pending", StringComparison.Ordinal)
        || token.StartsWith("queued", StringComparison.Ordinal);

    static string CompoundFieldMember(EngineAttribute field, string member)
    {
        string token = EngineFieldNames.Normalize(member);
        if (token is not ("baseandtotal" or "cachedvalue" or "modifiedvalue")) return member;
        if (field.Structure?.StorageKind is not ("paired" or "cache") && field.EditScope is not ("基础及总计" or "只改总计"))
            return member;
        string source = field.SourceName;
        if (source.Length == 0)
        {
            int separator = field.Name.LastIndexOf('.');
            if (separator <= 0) return member;
            source = field.Name[..separator];
        }
        string memberName = EngineFieldNames.SemanticKey(source).TrimStart('_');
        return memberName.StartsWith("modified", StringComparison.OrdinalIgnoreCase) ? memberName[8..] : memberName;
    }

    static string? TranslateCompoundField(string member)
    {
        string token = EngineFieldNames.GameplayToken(member);
        if (token.Length is < 4 or > 64 || !token.All(char.IsAsciiLetterLower)) return null;
        foreach (var (suffix, translation) in CompoundSuffixes)
        {
            if (!token.EndsWith(suffix, StringComparison.Ordinal)) continue;
            string root = token[..^suffix.Length];
            string? noun = TranslateFieldTerm(root) ?? CompoundRoots.GetValueOrDefault(root);
            if (noun == null)
            {
                foreach (var (prefix, qualifier) in FieldQualifiers)
                {
                    if (!root.StartsWith(prefix, StringComparison.Ordinal)
                        || !CompoundRoots.TryGetValue(root[prefix.Length..], out var found)) continue;
                    noun = qualifier + found;
                    break;
                }
            }
            if (noun != null) return noun + translation;
        }
        return null;
    }

    static readonly (string Token, string Translation)[] CompoundSuffixes =
    [
        ("multiplier", "倍率"), ("resistance", "抗性"), ("reduction", "减免"), ("distance", "距离"),
        ("strength", "强度"), ("cooldown", "冷却"), ("duration", "持续时间"), ("factor", "倍率"),
        ("chance", "几率"), ("radius", "范围"), ("resist", "抗性"), ("amount", "数量"), ("stacks", "层数"),
        ("range", "范围"), ("power", "强度"), ("bonus", "加成"), ("angle", "角度"), ("count", "数量"),
        ("limit", "上限"), ("slots", "槽位"), ("gain", "获取"), ("rate", "速率"), ("area", "范围"),
        ("mult", "倍率"), ("slot", "槽位"), ("max", "上限"), ("cap", "上限")
    ];

    static readonly IReadOnlyDictionary<string, string> CompoundRoots = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["regen"] = "回复", ["regeneration"] = "回复", ["block"] = "格挡", ["crit"] = "暴击", ["critical"] = "暴击",
        ["attack"] = "攻击", ["move"] = "移动", ["speed"] = "速度", ["burn"] = "燃烧", ["fire"] = "火焰",
        ["frost"] = "冰霜", ["ice"] = "冰冻", ["spark"] = "电火花", ["lightning"] = "闪电", ["poison"] = "中毒",
        ["decay"] = "衰败", ["corrupt"] = "腐化", ["holy"] = "神圣", ["judg"] = "审判", ["judgment"] = "审判",
        ["pickup"] = "拾取", ["spawn"] = "生成", ["enemy"] = "敌人", ["skill"] = "技能", ["ability"] = "能力",
        ["weapon"] = "武器", ["ammo"] = "弹药", ["drop"] = "掉落", ["loot"] = "战利品",
        ["time"] = "时间", ["timer"] = "计时", ["cargo"] = "货物", ["package"] = "包裹", ["delivery"] = "交付"
    };

    static readonly IReadOnlyDictionary<string, string> GeneralWordTerms = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["max"] = "最大", ["maximum"] = "最大", ["min"] = "最小", ["minimum"] = "最小",
        ["current"] = "当前", ["base"] = "基础", ["effective"] = "有效", ["bonus"] = "额外", ["total"] = "总",
        ["remaining"] = "剩余", ["left"] = "剩余", ["elapsed"] = "已过",
        ["time"] = "时间", ["timer"] = "计时器", ["countdown"] = "倒计时", ["duration"] = "持续时间",
        ["wait"] = "等待", ["delay"] = "延迟", ["interval"] = "间隔", ["cooldown"] = "冷却",
        ["game"] = "游戏", ["over"] = "结束", ["score"] = "得分", ["points"] = "点数", ["combo"] = "连击",
        ["package"] = "包裹", ["packages"] = "包裹", ["cargo"] = "货物", ["delivery"] = "交付",
        ["delivered"] = "已送达", ["completed"] = "已完成", ["complete"] = "完成", ["collected"] = "已收集",
        ["obtained"] = "获得", ["gained"] = "获得", ["earned"] = "获得", ["from"] = "",
        ["gem"] = "宝石", ["gems"] = "宝石", ["wood"] = "木材", ["stone"] = "石料",
        ["leaf"] = "叶片", ["leaves"] = "叶片", ["seed"] = "种子", ["seeds"] = "种子",
        ["sun"] = "阳光", ["water"] = "水分", ["nutrient"] = "养分", ["nutrients"] = "养分",
        ["skill"] = "技能", ["enhancer"] = "强化", ["enhance"] = "强化", ["upgrade"] = "升级",
        ["powerup"] = "强化状态", ["power"] = "力量", ["up"] = "提升",
        ["bullet"] = "子弹", ["bullets"] = "子弹", ["weapon"] = "武器", ["ammo"] = "弹药", ["rounds"] = "弹药",
        ["slowmo"] = "慢动作", ["dead"] = "死亡状态", ["sensitivity"] = "灵敏度", ["stop"] = "停止", ["playing"] = "进行中",
        ["reload"] = "换弹", ["shoot"] = "射击", ["trigger"] = "触发", ["pull"] = "扣动",
        ["sprint"] = "冲刺", ["dash"] = "冲刺", ["heal"] = "治疗", ["healing"] = "治疗",
        ["collection"] = "收集", ["collect"] = "收集", ["pickup"] = "拾取",
        ["mission"] = "任务", ["quest"] = "任务", ["tower"] = "防御塔", ["turret"] = "炮塔",
        ["collectible"] = "收集物", ["environment"] = "环境", ["effect"] = "效果", ["intensity"] = "强度",
        ["light"] = "光照", ["initial"] = "初始", ["sfx"] = "音效", ["sound"] = "音效", ["audio"] = "音频", ["bgm"] = "背景音乐",
        ["dying"] = "濒死", ["called"] = "调用", ["been"] = "", ["high"] = "最高", ["play"] = "游玩", ["seconds"] = "秒",
        ["leftover"] = "结余", ["multiple"] = "倍率", ["kill"] = "击杀", ["kills"] = "击杀", ["killed"] = "击杀",
        ["target"] = "目标", ["progress"] = "进度", ["inventory"] = "背包", ["open"] = "打开",
        ["add"] = "增加", ["divide"] = "缩减", ["by"] = "",
        ["cost"] = "消耗", ["price"] = "价格", ["value"] = "数值", ["radius"] = "半径", ["range"] = "范围",
        ["spawn"] = "生成", ["enemy"] = "敌人", ["wave"] = "波次", ["difficulty"] = "难度",
        ["can"] = "可", ["allow"] = "允许", ["allowed"] = "允许", ["enable"] = "启用", ["enabled"] = "启用",
        ["active"] = "激活", ["unlock"] = "解锁", ["unlocked"] = "已解锁",
        ["attack"] = "攻击", ["attacked"] = "受击", ["damage"] = "伤害", ["defense"] = "防御",
        ["speed"] = "速度", ["velocity"] = "速度", ["acceleration"] = "加速度", ["jump"] = "跳跃",
        ["gravity"] = "重力", ["boost"] = "加速", ["nitro"] = "氮气",
        ["life"] = "生命", ["lives"] = "生命数", ["health"] = "生命", ["hp"] = "生命",
        ["mp"] = "法力", ["sp"] = "精力", ["atk"] = "攻击", ["patk"] = "物理攻击", ["matk"] = "法术攻击",
        ["spell"] = "法术攻击", ["def"] = "防御", ["pdef"] = "物理防御", ["mdef"] = "法术防御",
        ["str"] = "力量", ["dex"] = "敏捷", ["con"] = "体质", ["vit"] = "体魄", ["agi"] = "身法", ["luk"] = "幸运",
        ["cri"] = "暴击", ["eva"] = "闪避", ["fate"] = "气运", ["lv"] = "等级", ["exp"] = "经验",
        ["endurance"] = "耐力", ["mood"] = "心情", ["curr"] = "当前", ["difficult"] = "难度",
        ["justice"] = "正气", ["evil"] = "邪气", ["res"] = "回复", ["base"] = "基础", ["result"] = "总计",
        ["pctadd"] = "百分比加成", ["enhance"] = "强化", ["soil"] = "土", ["ef"] = "效果", ["int"] = "智力", ["wis"] = "智慧",
        ["shield"] = "护盾", ["armor"] = "护甲", ["stamina"] = "体力", ["energy"] = "能量",
        ["mana"] = "法力", ["fuel"] = "燃料", ["battery"] = "电量", ["durability"] = "耐久",
        ["gold"] = "金币", ["coin"] = "金币", ["coins"] = "金币", ["money"] = "金钱", ["cash"] = "现金", ["currency"] = "货币",
        ["now"] = "当前", ["init"] = "初始", ["deposit"] = "存款", ["savings"] = "存款", ["card"] = "卡片", ["cards"] = "卡片",
        ["use"] = "使用", ["get"] = "获得", ["house"] = "房产", ["ground"] = "地产", ["toll"] = "过路费",
        ["overall"] = "综合", ["normalised"] = "归一化", ["normalized"] = "归一化", ["desired"] = "目标",
        ["medical"] = "医疗", ["patient"] = "病人", ["patients"] = "病人", ["generated"] = "产出", ["this"] = "本",
        ["month"] = "月", ["average"] = "平均", ["cumulative"] = "累计", ["balance"] = "余额", ["silver"] = "银币", ["shares"] = "股份",
        ["per"] = "每", ["counter"] = "计数", ["standoff"] = "停顿", ["spiked"] = "反伤", ["types"] = "类型", ["last"] = "上次", ["lifetime"] = "存续时间",
        ["level"] = "关卡", ["stage"] = "阶段", ["round"] = "回合", ["lap"] = "圈数",
        ["move"] = "步数", ["moves"] = "步数", ["step"] = "步数", ["steps"] = "步数", ["turn"] = "回合", ["turns"] = "回合",
        ["will"] = "意志/步数", ["heart"] = "生命心", ["hearts"] = "生命心数", ["key"] = "钥匙", ["keys"] = "钥匙",
        ["protection"] = "防护", ["armored"] = "护甲状态",
        ["count"] = "数量", ["amount"] = "数量", ["limit"] = "上限", ["cap"] = "上限",
        ["rate"] = "速率", ["multiplier"] = "倍率", ["factor"] = "倍率", ["scale"] = "缩放",
        ["pause"] = "暂停", ["paused"] = "暂停", ["player"] = "玩家", ["is"] = "", ["has"] = "", ["be"] = "",
        ["infinite"] = "无限", ["unlimited"] = "无限", ["no"] = "无", ["free"] = "免费", ["instant"] = "瞬间",
        ["drain"] = "消耗", ["regen"] = "回复", ["regeneration"] = "回复", ["recovery"] = "恢复", ["recover"] = "恢复",
        ["reactor"] = "反应堆", ["mecha"] = "机甲", ["mech"] = "机甲", ["enhancement"] = "强化",
        ["muzzle"] = "炮口", ["cd"] = "冷却", ["gen"] = "发电", ["rof"] = "射速",
        ["sail"] = "航行", ["warp"] = "曲率", ["drone"] = "无人机", ["mining"] = "采矿", ["replicate"] = "合成",
        ["inc"] = "增产", ["hatred"] = "仇恨", ["select"] = "选择",
        ["block"] = "阻断", ["during"] = "期间", ["for"] = "", ["of"] = "", ["to"] = "", ["in"] = "", ["the"] = "",
        ["firearm"] = "枪械", ["firearms"] = "枪械", ["flame"] = "火焰", ["flamethrower"] = "火焰喷射器",
        ["thrower"] = "投掷器", ["throwable"] = "投掷物", ["melee"] = "近战", ["ranged"] = "远程",
        ["bow"] = "弓箭", ["arrow"] = "箭矢", ["crossbow"] = "弩箭", ["clip"] = "弹匣", ["magazine"] = "弹匣",
        ["recoil"] = "后坐力", ["spread"] = "散布", ["accuracy"] = "精准度", ["crit"] = "暴击", ["critical"] = "暴击",
        ["headshot"] = "爆头", ["manual"] = "手动", ["scaled"] = "按比例", ["relative"] = "相对",
        ["size"] = "容量", ["capacity"] = "容量", ["fury"] = "怒气", ["beast"] = "兽化",
        ["carry"] = "负重", ["weight"] = "负重", ["fall"] = "坠落", ["height"] = "高度",
        ["walk"] = "行走", ["run"] = "奔跑", ["climb"] = "攀爬", ["glide"] = "滑翔", ["paraglider"] = "滑翔伞",
        ["grapple"] = "抓钩", ["dodge"] = "闪避", ["parry"] = "招架", ["parkour"] = "跑酷",
        ["craft"] = "制作", ["crafting"] = "制作", ["repair"] = "修理", ["loot"] = "战利品", ["drop"] = "掉落",
        ["xp"] = "经验", ["experience"] = "经验", ["talent"] = "天赋", ["perk"] = "专长",
        ["stealth"] = "潜行", ["detection"] = "侦测", ["noise"] = "噪音", ["medkit"] = "医疗包",
        ["hunger"] = "饥饿", ["thirst"] = "口渴", ["oxygen"] = "氧气", ["temperature"] = "体温", ["sanity"] = "理智",
        ["affinity"] = "好感度", ["reputation"] = "声望", ["morale"] = "士气", ["population"] = "人口",
        ["income"] = "收入", ["budget"] = "预算", ["research"] = "科研", ["building"] = "建造",
        ["threshold"] = "阈值", ["percentage"] = "百分比", ["percent"] = "百分比", ["mul"] = "倍率", ["mult"] = "倍率",
        ["consumption"] = "消耗", ["usage"] = "消耗", ["charge"] = "充能", ["mode"] = "模式",
        ["state"] = "状态", ["status"] = "状态", ["auto"] = "自动", ["always"] = "始终",
        ["disable"] = "禁用", ["disabled"] = "禁用", ["toggle"] = "开关", ["action"] = "行动",
        ["slot"] = "槽位", ["slots"] = "槽位", ["item"] = "物品", ["items"] = "物品",
        ["equipment"] = "装备", ["equip"] = "装备", ["vehicle"] = "载具", ["car"] = "载具", ["buggy"] = "越野车",
        ["lockpick"] = "开锁", ["flashlight"] = "手电", ["immunity"] = "免疫", ["infection"] = "感染",
        ["poison"] = "中毒", ["bleed"] = "流血", ["burn"] = "燃烧", ["freeze"] = "冰冻", ["shock"] = "电击",
        ["resist"] = "抗性", ["resistance"] = "抗性", ["reduction"] = "减免", ["chance"] = "几率",
        ["all"] = "全部", ["night"] = "夜晚", ["day"] = "白天", ["after"] = "后", ["change"] = "变更",
        ["update"] = "更新", ["legend"] = "传奇", ["actions"] = "行动", ["hit"] = "命中",
        ["pistol"] = "手枪", ["revolver"] = "左轮", ["rifle"] = "步枪", ["shotgun"] = "霰弹枪",
        ["smg"] = "冲锋枪", ["sniper"] = "狙击枪", ["lmg"] = "轻机枪", ["gun"] = "枪械", ["guns"] = "枪械",
        ["grenade"] = "手雷", ["bomb"] = "炸弹", ["mine"] = "地雷", ["molotov"] = "燃烧瓶",
        ["knife"] = "匕首", ["blade"] = "利刃", ["sword"] = "长剑", ["axe"] = "战斧", ["hammer"] = "战锤",
        ["spear"] = "长矛", ["machete"] = "砍刀", ["katana"] = "武士刀", ["dagger"] = "短刀",
        ["potion"] = "药水", ["bandage"] = "绷带", ["trap"] = "陷阱", ["hook"] = "抓钩", ["rope"] = "绳索",
        ["zipline"] = "滑索", ["uv"] = "紫外线", ["flare"] = "照明弹", ["bolt"] = "弩箭", ["shell"] = "霰弹",
        ["rocket"] = "火箭", ["explosive"] = "爆炸", ["acid"] = "酸液", ["toxic"] = "剧毒",
        ["electric"] = "电击", ["thermal"] = "热能", ["stagger"] = "硬直", ["stun"] = "眩晕",
        ["knockback"] = "击退", ["knockdown"] = "击倒", ["finisher"] = "终结技", ["takedown"] = "暗杀",
        ["crouch"] = "蹲伏", ["slide"] = "滑铲", ["vault"] = "翻越", ["wallrun"] = "跑墙",
        ["swim"] = "游泳", ["swimming"] = "游泳", ["dive"] = "潜水", ["diving"] = "潜水",
        ["exhaust"] = "力竭", ["exhausted"] = "力竭", ["fatigue"] = "疲劳", ["overheat"] = "过热",
        ["radiation"] = "辐射", ["bounty"] = "赏金", ["blueprint"] = "蓝图", ["recipe"] = "配方",
        ["material"] = "材料", ["scrap"] = "废料", ["parts"] = "零件", ["herb"] = "草药", ["meat"] = "肉类",
        ["soul"] = "灵魂", ["souls"] = "灵魂", ["essence"] = "精华", ["rune"] = "符文", ["runes"] = "符文",
        ["shard"] = "碎片", ["shards"] = "碎片", ["token"] = "代币", ["tokens"] = "代币",
        ["credit"] = "信用点", ["credits"] = "信用点", ["buff"] = "增益", ["camouflage"] = "伪装",
        ["dismantle"] = "拆解", ["weapons"] = "武器", ["expert"] = "专家", ["proficiency"] = "熟练度",
        ["receive"] = "获取", ["recieve"] = "获取", ["award"] = "奖励", ["backstab"] = "背刺",
        ["air"] = "空中", ["kick"] = "踢击", ["fists"] = "拳击", ["stick"] = "棍棒", ["penetration"] = "穿透",
        ["marksman"] = "射手步枪", ["upgrade"] = "升级", ["component"] = "组件", ["card"] = "卡片",
        ["military"] = "军用", ["quest"] = "任务", ["remote"] = "遥控", ["control"] = "控制", ["outfit"] = "服装",
        ["outfitset"] = "套装", ["torso"] = "上装", ["headwear"] = "头饰", ["bracers"] = "护腕", ["gloves"] = "手套",
        ["legs"] = "下装", ["shoes"] = "鞋靴", ["rag"] = "布料", ["rags"] = "布料", ["leather"] = "皮革",
        ["resin"] = "树脂", ["feather"] = "羽毛", ["oxidizer"] = "氧化剂", ["wiring"] = "电线", ["metal"] = "金属",
        ["consumable"] = "消耗品", ["consumables"] = "消耗品", ["throwables"] = "投掷物",
        ["fire"] = "火焰", ["arrows"] = "箭矢", ["sawblade"] = "锯片", ["launcher"] = "发射器",
        ["pigments"] = "颜料", ["pigment"] = "颜料", ["dlc"] = "", ["ft"] = "",
        // Universal RPG / roguelike / survival / strategy modifiers, elements, materials & meta stats
        ["minor"] = "次级", ["major"] = "主级", ["lesser"] = "低级", ["greater"] = "高级",
        ["common"] = "普通", ["uncommon"] = "优秀", ["rare"] = "稀有", ["epic"] = "史诗",
        ["legendary"] = "传说", ["mythic"] = "神话", ["ancient"] = "远古", ["primal"] = "原始",
        ["basic"] = "基础", ["advanced"] = "进阶", ["elite"] = "精英", ["master"] = "大师",
        ["grand"] = "宗师", ["supreme"] = "至高", ["ultimate"] = "终极",
        ["small"] = "小型", ["medium"] = "中型", ["large"] = "大型", ["huge"] = "巨型",
        ["mega"] = "巨量", ["super"] = "超级", ["raw"] = "原生", ["pure"] = "纯净",
        ["refined"] = "精炼", ["crude"] = "粗糙", ["flawed"] = "瑕疵", ["perfect"] = "完美",
        ["blessed"] = "祝福", ["cursed"] = "诅咒", ["corrupted"] = "腐化", ["corrupt"] = "腐化",
        ["tainted"] = "污秽", ["vile"] = "邪秽", ["wicked"] = "邪恶", ["hateful"] = "憎恨",
        ["rogue"] = "游荡", ["feral"] = "狂野", ["savage"] = "野蛮", ["wild"] = "荒野",
        ["chaotic"] = "混沌", ["sacred"] = "神圣", ["divine"] = "神圣", ["celestial"] = "天界",
        ["astral"] = "星界", ["infernal"] = "炼狱", ["abyssal"] = "深渊", ["eternal"] = "永恒",
        ["golden"] = "黄金", ["silver"] = "白银", ["crimson"] = "猩红", ["azure"] = "苍蓝",
        ["emerald"] = "翡翠", ["obsidian"] = "黑曜", ["radiant"] = "光耀", ["frozen"] = "冰封",
        ["burning"] = "烈焰", ["molten"] = "熔岩", ["arcane"] = "奥术", ["mystic"] = "神秘",
        ["magic"] = "魔法", ["magical"] = "魔法", ["elemental"] = "元素", ["physical"] = "物理",
        ["ice"] = "冰霜", ["frost"] = "冰霜", ["cold"] = "寒冷", ["wind"] = "疾风",
        ["storm"] = "风暴", ["thunder"] = "雷霆", ["lightning"] = "闪电", ["earth"] = "大地",
        ["nature"] = "自然", ["dark"] = "暗影", ["darkness"] = "暗影", ["shadow"] = "暗影",
        ["void"] = "虚空", ["chaos"] = "混沌", ["holy"] = "神圣", ["blood"] = "鲜血",
        ["death"] = "死亡", ["spirit"] = "灵能", ["ghost"] = "幽灵", ["dragon"] = "巨龙",
        ["demon"] = "恶魔", ["angel"] = "天使", ["star"] = "星辰", ["moon"] = "月光",
        ["solar"] = "烈阳", ["lunar"] = "月影", ["decay"] = "衰败", ["doom"] = "末日",
        ["rot"] = "腐朽", ["plague"] = "瘟疫", ["venom"] = "毒液", ["crystal"] = "水晶",
        ["crystals"] = "水晶", ["crystalline"] = "水晶", ["aether"] = "以太", ["ether"] = "以太",
        ["plasma"] = "等离子", ["laser"] = "激光", ["nano"] = "纳米", ["quantum"] = "量子",
        ["cyber"] = "赛博", ["chrono"] = "时空",
        ["stones"] = "石", ["ore"] = "矿石", ["ores"] = "矿石", ["ingot"] = "锭", ["ingots"] = "锭",
        ["diamond"] = "钻石", ["diamonds"] = "钻石", ["ruby"] = "红宝石", ["rubies"] = "红宝石",
        ["sapphire"] = "蓝宝石", ["jade"] = "玉石", ["amber"] = "琥珀", ["pearl"] = "珍珠",
        ["iron"] = "铁", ["copper"] = "铜", ["bronze"] = "青铜", ["steel"] = "钢铁",
        ["titanium"] = "钛金", ["mithril"] = "秘银", ["adamantite"] = "精金", ["platinum"] = "铂金",
        ["coal"] = "煤炭", ["oil"] = "石油", ["clay"] = "黏土", ["sand"] = "沙土",
        ["ash"] = "灰烬", ["ashes"] = "灰烬", ["dust"] = "粉尘", ["powder"] = "粉末",
        ["bone"] = "骨骸", ["bones"] = "骨骸", ["skull"] = "骷髅", ["skulls"] = "骷髅",
        ["fang"] = "獠牙", ["claw"] = "利爪", ["scales"] = "鳞片", ["hide"] = "兽皮",
        ["cloth"] = "布料", ["silk"] = "丝绸", ["fiber"] = "纤维", ["timber"] = "原木",
        ["plank"] = "木板", ["planks"] = "木板", ["lumber"] = "木材", ["brick"] = "砖块", ["bricks"] = "砖块",
        ["food"] = "食物", ["fruit"] = "果实", ["fish"] = "鱼类", ["grain"] = "谷物",
        ["bread"] = "面包", ["milk"] = "牛奶", ["honey"] = "蜂蜜",
        ["orb"] = "宝珠", ["orbs"] = "宝珠", ["relic"] = "遗物", ["relics"] = "遗物",
        ["artifact"] = "神器", ["artifacts"] = "神器", ["medal"] = "勋章", ["medals"] = "勋章",
        ["badge"] = "徽章", ["badges"] = "徽章", ["seal"] = "印记", ["seals"] = "印记",
        ["sigil"] = "符印", ["sigils"] = "符印", ["crest"] = "纹章", ["crests"] = "纹章",
        ["scroll"] = "卷轴", ["scrolls"] = "卷轴", ["tome"] = "典籍", ["tomes"] = "典籍",
        ["book"] = "书籍", ["books"] = "书籍", ["flask"] = "药瓶", ["elixir"] = "灵药",
        ["vial"] = "小瓶", ["ticket"] = "票券", ["tickets"] = "票券", ["voucher"] = "兑换券",
        ["coupon"] = "礼券", ["chip"] = "筹码", ["chips"] = "筹码", ["core"] = "核心", ["cores"] = "核心",
        ["fragment"] = "残片", ["fragments"] = "残片", ["piece"] = "碎片", ["pieces"] = "碎片",
        ["gear"] = "齿轮", ["gears"] = "齿轮", ["cog"] = "齿轮", ["cell"] = "电池", ["cells"] = "电池",
        ["data"] = "数据", ["hero"] = "英雄", ["heroes"] = "英雄", ["champion"] = "勇士",
        ["knight"] = "骑士", ["mage"] = "法师", ["archer"] = "弓手", ["warrior"] = "战士",
        ["boss"] = "首领", ["minion"] = "随从", ["pet"] = "宠物", ["mount"] = "坐骑",
        ["ally"] = "友军", ["unit"] = "单位", ["units"] = "单位", ["troop"] = "部队", ["troops"] = "部队",
        ["army"] = "军队", ["worker"] = "工人", ["citizen"] = "居民", ["villager"] = "村民",
        ["character"] = "角色", ["characters"] = "角色", ["dice"] = "骰子", ["deck"] = "牌组",
        ["hand"] = "手牌", ["draw"] = "抽牌", ["discard"] = "弃牌",
        ["potency"] = "威力", ["mastery"] = "精通", ["haste"] = "急速", ["might"] = "威能",
        ["agility"] = "敏捷", ["vitality"] = "活力", ["strength"] = "力量", ["dexterity"] = "敏捷",
        ["intelligence"] = "智力", ["wisdom"] = "智慧", ["luck"] = "幸运", ["fortune"] = "幸运",
        ["charisma"] = "魅力", ["willpower"] = "意志", ["perception"] = "感知",
        ["resilience"] = "韧性", ["tenacity"] = "韧性", ["evasion"] = "闪避", ["precision"] = "精准",
        ["lethality"] = "致死", ["pierce"] = "穿透", ["piercing"] = "穿透", ["thorns"] = "荆棘",
        ["lifesteal"] = "吸血", ["leech"] = "汲取", ["vampirism"] = "吸血", ["reflect"] = "反伤",
        ["barrier"] = "护罩", ["ward"] = "结界", ["absorption"] = "吸收", ["mitigation"] = "减伤",
        ["vulnerability"] = "易伤", ["weakness"] = "虚弱", ["slow"] = "减速", ["chill"] = "寒冷",
        ["ignite"] = "点燃", ["bleeding"] = "流血", ["curse"] = "诅咒", ["hex"] = "妖术",
        ["aura"] = "光环", ["cast"] = "施法", ["casting"] = "施法", ["channel"] = "引导",
        ["area"] = "范围", ["aoe"] = "范围", ["projectile"] = "投射物", ["projectiles"] = "投射物",
        ["multicast"] = "多重施法", ["chain"] = "连锁", ["bounce"] = "弹射", ["split"] = "分裂",
        ["fork"] = "分裂", ["summon"] = "召唤", ["summons"] = "召唤", ["cooldowns"] = "冷却",
        ["reroll"] = "刷新", ["rerolls"] = "刷新次数", ["banish"] = "禁用", ["banishes"] = "禁用次数",
        ["lock"] = "锁定", ["locks"] = "锁定次数", ["skip"] = "跳过", ["skips"] = "跳过次数",
        ["revive"] = "复活", ["revives"] = "复活次数", ["resurrect"] = "复活",
        ["prestige"] = "声望", ["ascension"] = "飞升", ["rank"] = "阶位", ["tier"] = "品阶",
        ["grade"] = "品级", ["rarity"] = "稀有度", ["quality"] = "品质", ["glory"] = "荣耀",
        ["honor"] = "荣誉", ["fame"] = "名望", ["favor"] = "恩惠", ["influence"] = "影响力",
        ["piety"] = "虔诚", ["faith"] = "信仰", ["devotion"] = "奉献", ["karma"] = "业力",
        ["merit"] = "功德", ["contribution"] = "贡献", ["point"] = "点数", ["stat"] = "属性",
        ["stats"] = "属性", ["modifier"] = "修正", ["modifiers"] = "修正", ["bonuses"] = "加成",
        ["penalty"] = "惩罚", ["efficiency"] = "效率", ["effectiveness"] = "效能",
        ["output"] = "产出", ["yield"] = "产量", ["harvest"] = "收获", ["gather"] = "采集",
        ["mining"] = "采矿", ["fishing"] = "钓鱼", ["farming"] = "耕种", ["cooking"] = "烹饪",
        ["alchemy"] = "炼金", ["smithing"] = "锻造", ["forging"] = "锻造", ["enchant"] = "附魔",
        ["enchantment"] = "附魔", ["socket"] = "插槽", ["passive"] = "被动", ["special"] = "特殊",
        ["secondary"] = "副", ["primary"] = "主", ["global"] = "全局", ["local"] = "局部",
        ["flat"] = "固定", ["added"] = "附加", ["increased"] = "提高", ["reduced"] = "降低",
        ["extra"] = "额外", ["additional"] = "额外", ["refresh"] = "刷新", ["reset"] = "重置",
        ["charges"] = "充能", ["stack"] = "层数", ["stacks"] = "层数", ["streak"] = "连胜",
        ["deaths"] = "死亡数", ["wins"] = "胜场", ["losses"] = "败场", ["runs"] = "局数",
        ["match"] = "对局", ["battle"] = "战斗", ["combat"] = "战斗", ["attempts"] = "尝试次数",
        ["floor"] = "层数", ["depth"] = "深度", ["room"] = "房间", ["zone"] = "区域",
        ["map"] = "地图", ["world"] = "世界", ["chapter"] = "章节", ["act"] = "幕",
        ["year"] = "年份", ["season"] = "季节", ["week"] = "周数", ["hour"] = "小时",
        ["minute"] = "分钟", ["second"] = "秒", ["profile"] = "存档", ["save"] = "存档",
        ["currencies"] = "货币", ["wallet"] = "钱包", ["treasury"] = "宝库", ["bank"] = "银行",
        ["bag"] = "背包", ["storage"] = "仓库", ["stash"] = "储物箱", ["shop"] = "商店",
        ["store"] = "商店", ["market"] = "市场", ["merchant"] = "商人", ["trade"] = "交易",
        ["buy"] = "购买", ["sell"] = "出售", ["discount"] = "折扣", ["tax"] = "税率",
        ["upkeep"] = "维护费", ["maintenance"] = "维护", ["salary"] = "薪资", ["wage"] = "工资",
        ["rent"] = "租金", ["debt"] = "债务", ["loan"] = "贷款", ["interest"] = "利息",
        ["profit"] = "利润", ["revenue"] = "收入", ["wealth"] = "财富",
        ["resource"] = "资源", ["resources"] = "资源", ["materials"] = "材料",
        ["supply"] = "补给", ["supplies"] = "补给", ["stock"] = "库存",
        ["wand"] = "法杖", ["wands"] = "法杖", ["staff"] = "法杖", ["staves"] = "法杖",
        ["cfg"] = "配置", ["config"] = "配置", ["ppt"] = "属性", ["property"] = "属性", ["prop"] = "道具",
        ["mgr"] = "管理", ["ctrl"] = "控制", ["ctrller"] = "控制", ["controller"] = "控制",
        ["selected"] = "当前", ["school"] = "门派", ["sect"] = "门派", ["guild"] = "公会",
        ["ui"] = "界面", ["hud"] = "界面", ["dots"] = "实体", ["ett"] = "实体", ["entity"] = "实体"
    };

    public static string? TranslateReadableToken(string rawIdentifier)
    {
        if (string.IsNullOrWhiteSpace(rawIdentifier) || rawIdentifier.Length > 72) return null;
        string cleaned = EngineFieldNames.StripMemberPrefixes(rawIdentifier.Trim());
        if (cleaned.Length == 0) return null;
        string lower = cleaned.ToLowerInvariant();
        if (TryLookupGeneralWord(lower, out string direct) && direct.Length > 0)
            return direct;
        return TranslateTokenPhrase(cleaned);
    }

    static bool TryLookupGeneralWord(string word, out string zh)
    {
        if (GeneralWordTerms.TryGetValue(word, out zh!)) return true;
        if (word.Length >= 5 && word.EndsWith("ies", StringComparison.Ordinal)
            && GeneralWordTerms.TryGetValue(word[..^3] + "y", out zh!))
            return true;
        if (word.Length >= 5 && word.EndsWith("es", StringComparison.Ordinal)
            && GeneralWordTerms.TryGetValue(word[..^2], out zh!))
            return true;
        if (word.Length >= 4 && word.EndsWith('s')
            && GeneralWordTerms.TryGetValue(word[..^1], out zh!))
            return true;
        zh = "";
        return false;
    }

    static bool TrySplitCompoundWord(string token, List<string> outSubTokens, int depth = 0)
    {
        if (token.Length < 6 || depth > 2 || !token.All(char.IsAsciiLetterLower)) return false;
        // Prefer clean 2-part splits (e.g. soul+stones, hero+coins, skill+points, mithril+ore).
        for (int split = token.Length - 3; split >= 3; split--)
        {
            string left = token[..split];
            string right = token[split..];
            if (!TryLookupGeneralWord(right, out _)) continue;
            if (TryLookupGeneralWord(left, out _))
            {
                outSubTokens.Add(left);
                outSubTokens.Add(right);
                return true;
            }
            if (depth < 2 && left.Length >= 6)
            {
                var nested = new List<string>(3);
                if (TrySplitCompoundWord(left, nested, depth + 1))
                {
                    outSubTokens.AddRange(nested);
                    outSubTokens.Add(right);
                    return true;
                }
            }
        }
        return false;
    }

    static string? TranslateTokenPhrase(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 72) return null;
        var tokens = new List<string>(8);
        var rawTokens = new List<string>(8);
        int start = -1;
        for (int i = 0; i <= name.Length; i++)
        {
            char c = i < name.Length ? name[i] : '\0';
            bool boundary = c == '\0' || !char.IsAsciiLetterOrDigit(c)
                || (start >= 0 && char.IsAsciiLetterUpper(c) && (char.IsAsciiLetterLower(name[i - 1])
                    || (i + 1 < name.Length && char.IsAsciiLetterUpper(name[i - 1]) && char.IsAsciiLetterLower(name[i + 1]))));
            if (boundary && start >= 0)
            {
                string rawPart = name[start..i];
                string part = rawPart.ToLowerInvariant();
                if (part is not ("m" or "f" or "b" or "s" or "k" or "g" or "i" or "n" or "p"))
                {
                    if (!TryLookupGeneralWord(part, out _))
                    {
                        var splitParts = new List<string>(3);
                        if (TrySplitCompoundWord(part, splitParts))
                        {
                            foreach (var sp in splitParts)
                            {
                                tokens.Add(sp);
                                rawTokens.Add(sp);
                            }
                            start = char.IsAsciiLetterOrDigit(c) ? i : -1;
                            continue;
                        }
                    }
                    tokens.Add(part);
                    rawTokens.Add(rawPart);
                }
                start = char.IsAsciiLetterOrDigit(c) ? i : -1;
            }
            else if (start < 0 && char.IsAsciiLetterOrDigit(c))
            {
                start = i;
            }
        }
        if (tokens.Count < 2 || tokens.Count > 8) return null;
        var translated = new List<string>(tokens.Count);
        int matchedCount = 0;
        int unknownCount = 0;
        bool hasCoreStat = false;
        for (int ti = 0; ti < tokens.Count; ti++)
        {
            string token = tokens[ti];
            if (TryLookupGeneralWord(token, out var zh))
            {
                matchedCount++;
                // Render compound gemstone/fantasy stone suffixes naturally (e.g. soul+stone -> 灵魂石 instead of 灵魂石料).
                if (ti > 0 && token == "stone" && tokens[ti - 1] is not ("wood" or "brick" or "clay" or "building" or "wall"))
                    zh = "石";
                if (zh.Length > 0) translated.Add(zh);
                if (token is "health" or "hp" or "mp" or "sp" or "stamina" or "endurance" or "mana" or "energy" or "ammo" or "bullet" or "bullets"
                    or "arrow" or "arrows" or "bolt" or "lockpick" or "upgrade" or "component" or "fuel"
                    or "medkit" or "bandage" or "grenade" or "molotov" or "material" or "materials" or "scrap" or "parts" or "token" or "tokens"
                    or "atk" or "attack" or "patk" or "matk" or "spell" or "def" or "pdef" or "mdef" or "defense"
                    or "str" or "dex" or "con" or "vit" or "agi" or "luk" or "cri" or "crit" or "hit" or "eva" or "fate"
                    or "soul" or "souls" or "stone" or "stones" or "gem" or "gems" or "crystal" or "crystals"
                    or "shard" or "shards" or "essence" or "ore" or "ores" or "ingot" or "ingots" or "rune" or "runes"
                    or "orb" or "orbs" or "relic" or "relics" or "dust" or "powder" or "scroll" or "scrolls" or "tome" or "tomes"
                    or "potion" or "elixir" or "card" or "dice" or "potency" or "mastery" or "haste"
                    or "reroll" or "rerolls" or "banish" or "banishes" or "revive" or "revives" or "currency" or "currencies"
                    or "lv" or "level" or "exp" or "damage" or "durability" or "speed" or "jump" or "money" or "gold" or "cash" or "coin" or "coins" or "xp"
                    or "experience" or "skill" or "points" or "point" or "fury" or "oxygen" or "hunger" or "thirst" or "armor" or "shield"
                    or "inventory" or "weight" or "carry" or "infinite" or "unlimited" or "loot" or "craft" or "reload")
                    hasCoreStat = true;
            }
            else
            {
                unknownCount++;
                translated.Add(rawTokens[ti]);
            }
        }
        if (translated.Count == 0) return null;
        // Accept full matches unconditionally; accept partial matches only when >= 60% of tokens translated AND a core stat matched.
        if (unknownCount > 0 && !(hasCoreStat && matchedCount * 10 >= tokens.Count * 6))
            return null;
        if (tokens.Count >= 4 && tokens[1] is "obtained" or "gained" or "earned" or "collected" && tokens[2] == "from"
            && translated.Count >= 3)
            return string.Concat(translated.Skip(2)) + translated[1] + translated[0];
        if (tokens.Count >= 3 && tokens[^2] == "add" && tokens[^1] == "by")
            return string.Concat(translated.Take(Math.Max(1, translated.Count - 1))) + "加成";
        if (tokens.Count >= 3 && tokens[^2] == "divide" && tokens[^1] == "by")
            return string.Concat(translated.Take(Math.Max(1, translated.Count - 1))) + "缩减";
        if (translated.Count == 2 && tokens[^1] is "left" or "remaining" or "delivered" or "completed" or "collected")
            return translated[1] + translated[0];
        if (translated.Count >= 2 && tokens[^1] == "base")
            return "基础" + string.Concat(translated.Take(translated.Count - 1));
        if (translated.Count >= 2 && tokens[^1] == "result")
            return string.Concat(translated.Take(translated.Count - 1)) + "总计";
        return string.Concat(translated);
    }

    internal static string? ChineseGlossaryToken(string token) =>
        GeneralWordTerms.GetValueOrDefault(token) ?? FieldTerms.GetValueOrDefault(token)
        ?? GameplayFieldTerms.GetValueOrDefault(token) ?? SupplyFieldTerms.GetValueOrDefault(token);

    static string? TranslateFieldTerm(string name, IReadOnlyDictionary<string, string>? terms = null)
    {
        terms ??= FieldTerms;
        string token = EngineFieldNames.GameplayToken(name)
            .Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (terms.TryGetValue(token, out var exact)) return exact;
        foreach (var (prefix, qualifier) in FieldQualifiers)
            if (token.StartsWith(prefix, StringComparison.Ordinal)
                && terms.TryGetValue(token[prefix.Length..], out var term))
                return ReferenceEquals(terms, FieldTerms)
                    ? GameplayVocabulary.FieldRootTitle(token) ?? qualifier + term
                    : qualifier + term;
        return null;
    }

    static readonly (string Token, string Translation)[] FieldQualifiers =
    [
        ("maximum", "最大"), ("minimum", "最小"), ("max", "最大"), ("min", "最小"),
        ("current", "当前"), ("now", "当前"), ("cur", "当前"), ("base", "基础"), ("effective", "有效"), ("bonus", "额外"), ("total", "总")
    ];

    static readonly IReadOnlyDictionary<string, string> SupplyFieldTerms = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["fuel"] = "燃料", ["fuellevel"] = "燃料余量", ["fuelamount"] = "燃料量", ["fuelcapacity"] = "燃料容量",
        ["fuelliters"] = "燃油量", ["fuellitres"] = "燃油量",
        ["fuelconsumptionscale"] = "燃油消耗倍率", ["fuelusagemultiplier"] = "燃油消耗倍率",
        ["fuelrate"] = "燃油变化率", ["fuelconsumptionrate"] = "燃油消耗速率",
        ["batterycharge"] = "电池电量", ["batterychargelevel"] = "电池电量", ["batterylevel"] = "电池电量"
    };

    static readonly IReadOnlyDictionary<string, string> GameplayFieldTerms = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["invulnerable"] = "无敌开关", ["instantwaves"] = "瞬间过波开关",
        ["isendlessrun"] = "无尽模式开关", ["usesban"] = "禁用功能开关", ["isbanmodeactive"] = "禁用功能开关",
        ["remainingbantoken"] = "剩余禁用次数", ["bantoken"] = "剩余禁用次数", ["banishes"] = "剩余禁用次数",
        ["freererolls"] = "免费刷新次数", ["initialfreererolls"] = "免费刷新次数",
        ["rerollprice"] = "刷新价格", ["rerollcount"] = "刷新次数", ["rerolldiscount"] = "刷新折扣",
        ["itemsteals"] = "偷窃次数", ["currentwave"] = "当前波次", ["nbofwaves"] = "总波数",
        ["currentdifficulty"] = "当前难度", ["bonusgold"] = "奖励金币", ["totalbonusgold"] = "奖励金币",
        ["retries"] = "重试次数", ["maxhp"] = "最大生命", ["armor"] = "护甲", ["dodge"] = "闪避",
        ["speed"] = "移动速度", ["attackspeed"] = "攻击速度", ["critchance"] = "暴击率",
        ["luck"] = "幸运", ["harvesting"] = "收获", ["meleedamage"] = "近战伤害",
        ["rangeddamage"] = "远程伤害", ["elementaldamage"] = "元素伤害", ["engineering"] = "工程学",
        ["hpregeneration"] = "生命再生", ["lifesteal"] = "生命窃取", ["range"] = "攻击范围",
        ["xpgain"] = "经验获取", ["itemsprice"] = "道具价格", ["pickuprange"] = "拾取范围",
        ["cheatgodmode"] = "无敌模式开关", ["godmode"] = "无敌模式开关", ["isgodmode"] = "无敌模式开关",
        ["invincible"] = "无敌开关", ["isinvincible"] = "无敌开关", ["cheatinvincible"] = "内置无敌开关",
        ["cheatmodeenabled"] = "内置作弊开关",
        ["onehitkill"] = "一击必杀开关", ["onehitkills"] = "一击必杀开关", ["instakill"] = "一击必杀开关",
        ["infinitehp"] = "无限生命开关", ["infinitehealth"] = "无限生命开关",
        ["infinitestamina"] = "无限体力开关", ["hasinfinitestamina"] = "无限体力开关", ["unlimitedstamina"] = "无限体力开关",
        ["infiniteflow"] = "无限专注开关", ["hasinfiniteflow"] = "无限专注开关",
        ["infinitepoise"] = "无限架势开关", ["hasinfinitepoise"] = "无限架势开关",
        ["infinitemana"] = "无限法力开关", ["hasinfinitemana"] = "无限法力开关",
        ["infiniteammo"] = "无限弹药开关", ["hasinfiniteammo"] = "无限弹药开关", ["infinitearrows"] = "无限箭矢开关", ["unlimitedarrows"] = "无限箭矢开关",
        ["infiniteoxygen"] = "无限氧气开关", ["immunity"] = "免疫度", ["maximmunity"] = "最大免疫度",
        ["infiniteresources"] = "无限资源开关", ["isinfiniteresources"] = "无限资源开关", ["infiniteresource"] = "无限资源开关",
        ["ignorecost"] = "免消耗开关", ["ignorecostcheatenabled"] = "内置免消耗开关", ["nocost"] = "免消耗开关",
        ["freebuilding"] = "免费建造开关", ["freebuildingupgrades"] = "免费升级开关",
        ["noresearchcost"] = "研究免消耗开关", ["donotrequireparentresearch"] = "跳过前置研究开关",
        ["novillagerupkeep"] = "村民免消耗开关", ["noanimalupkeep"] = "巨兽免消耗开关", ["noupkeep"] = "免维持消耗开关",
        ["nobuildingdamage"] = "建筑无敌开关", ["unlocktimescale"] = "解锁倍速上限开关", ["allowcheatkeys"] = "内置作弊键开关",
        ["buildingsdonothavemaintenancecost"] = "建筑免维护费开关",
        ["unitsdonothavemaintenancecost"] = "单位免维护费开关",
        ["mineral"] = "矿物", ["minerals"] = "矿物", ["maxmineral"] = "最大矿物", ["maxminerals"] = "最大矿物",
        ["maxwood"] = "最大木材", ["maxstone"] = "最大石材", ["maxoxygen"] = "最大氧气", ["maxfuel"] = "最大燃料",
        ["usedfuel"] = "已用燃料",
        ["military"] = "士兵数", ["maxmilitary"] = "士兵上限", ["usedmilitary"] = "已用士兵",
        ["inhabitant"] = "居民人口", ["maxinhabitant"] = "居民上限", ["usedinhabitant"] = "已用居民",
        ["glory"] = "荣耀", ["maxglory"] = "最大荣耀", ["orb"] = "法球", ["maxorb"] = "最大法球",
        ["infiniteenergy"] = "无限能量开关", ["hasinfiniteenergy"] = "无限能量开关", ["nodamage"] = "免伤无敌开关",
        ["alwaysattributecrit"] = "必定属性暴击开关", ["alwaysweaponcrit"] = "必定武器暴击开关",
        ["maxinventorysize"] = "最大背包容量",
        ["maxhealthtotalmul"] = "最大生命总倍率", ["maxstaminamultiplier"] = "最大耐力倍率",
        ["maxstaminadrainfactor"] = "最大耐力消耗倍率", ["maxstaminadrainenabled"] = "最大耐力消耗开关",
        ["healthregenerationenabled"] = "生命回复开关", ["furychargemultiplier"] = "怒气充能倍率",
        ["durabilitybonus"] = "耐久加成", ["maxcarryweight"] = "最大负重",
        ["actionsxpmultiplier"] = "行动经验倍率", ["criticalhitdamagemul"] = "暴击伤害倍率",
        ["bulletreloadspeed"] = "子弹装弹速度", ["buffaddhealthmul"] = "增益生命倍率",
        ["chargeweapondurabilitymul"] = "蓄力武器耐久倍率",
        ["sprintspeed"] = "冲刺速度", ["experiencepoints"] = "经验值",
        ["falldamage"] = "坠落伤害", ["nocooldown"] = "无冷却开关", ["unlockall"] = "全解锁开关", ["cheatmode"] = "内置作弊开关",
        ["abundantpickups"] = "丰沛掉落开关", ["alwayslifesteal"] = "必定吸血开关", ["alwaysdodge"] = "必定闪避开关",
        ["fullconsole"] = "完整控制台开关", ["devconsole"] = "开发者控制台开关",
        ["cheatunlimitedmoney"] = "无限金钱 / 资源开关", ["unlimitedmoney"] = "无限金钱 / 资源开关",
        ["cheatunlimitedammo"] = "无限弹药开关", ["unlimitedammo"] = "无限弹药开关",
        ["cheatfreebuild"] = "免费建造开关", ["freebuild"] = "免费建造开关",
        ["freecraft"] = "免费制作开关", ["instantbuild"] = "瞬间建造开关",
        ["instantcraft"] = "瞬间制作开关", ["instantresearch"] = "瞬间研究开关",
        ["instantmining"] = "瞬间采集开关", ["noreload"] = "免装填开关", ["norecoil"] = "无后坐力开关",
        ["noradiation"] = "零辐射开关", ["nostress"] = "零压力开关", ["freezetime"] = "冻结时间开关",
        ["infinitefuel"] = "无限燃料开关", ["infinitebattery"] = "无限电量开关",
        ["infinitedurability"] = "无限耐久开关", ["infinitewater"] = "无限水源开关",
        ["noweight"] = "零负重开关", ["zeroweight"] = "零负重开关", ["ignorestorage"] = "无视存储上限开关",
        ["cheatbuildingsignorelimit"] = "无视建筑数量上限开关",
        ["cheatunlimitedactivations"] = "技能无限激活开关",
        ["cheatnoclip"] = "穿墙模式开关", ["noclip"] = "穿墙模式开关",
        ["cheatunlockall"] = "全科技 / 蓝图解锁开关",
        ["cheatrevealminimap"] = "全图迷雾揭示开关",
        ["cheatminimapteleportonclick"] = "小地图点击传送开关",
        ["cheatdisablecultivatorbiomerequirement"] = "无视群系限制开关",
        ["cheatfullbestiary"] = "全图鉴解锁开关",
        ["cheatshowhiddenresearch"] = "显示隐藏科技开关",
        ["cheatenabledebugmenu"] = "开发者调试菜单开关",
        ["buildingspeedmultiplier"] = "建造速度倍率",
        ["buildingdestroylootmultiplier"] = "拆解返还倍率",
        ["ammospeedfactor"] = "弹道速度倍率",
        ["debugdamagefactoroverride"] = "全局伤害倍率覆写",
        ["weaponmaxfireratemodificationfactor"] = "射速改造上限倍率",
        ["weaponmaxammocostmodificationfactor"] = "弹药消耗改造倍率",
        ["damagelifesteallimit"] = "吸血触发上限",
        ["areadamagelifesteallimit"] = "范围吸血触发上限"
    };

    static readonly IReadOnlyDictionary<string, string> FieldTerms = new Dictionary<string, string>(SupplyFieldTerms, StringComparer.Ordinal)
    {
        ["gemdust"] = "宝石粉尘", ["gem"] = "宝石", ["gems"] = "宝石", ["friendgift"] = "礼物", ["wood"] = "木材", ["stone"] = "石料",
        ["iron"] = "铁", ["water"] = "水", ["sand"] = "沙", ["gold"] = "金币", ["goldinternal"] = "金币", ["coin"] = "金币", ["coins"] = "金币", ["coinsinternal"] = "金币", ["cash"] = "现金",
        ["nowcash"] = "当前现金", ["curcash"] = "当前现金", ["currentcash"] = "当前现金",
        ["nowmoney"] = "当前现金", ["curmoney"] = "当前现金", ["currentmoney"] = "当前现金",
        ["bank"] = "银行存款", ["nowbank"] = "银行存款", ["curbank"] = "银行存款", ["currentbank"] = "银行存款",
        ["bankmoney"] = "银行存款", ["bankbalance"] = "银行存款", ["deposit"] = "银行存款", ["savings"] = "存款",
        ["balance"] = "资金 / 余额", ["currentbalance"] = "当前资金 / 余额", ["curbalance"] = "当前资金 / 余额",
        ["silver"] = "赞誉点 / 银币", ["totalsilver"] = "赞誉点 / 银币", ["totalsilvercumulative"] = "累计赞誉 / 银币",
        ["kudosh"] = "赞誉点", ["kudos"] = "赞誉点", ["totalshares"] = "总股份", ["stars"] = "星数", ["star"] = "星数",
        ["reputation"] = "声誉 / 声望", ["overallreputation"] = "综合声誉",
        ["normalisedoverallreputation"] = "综合声誉进度 (0~1)", ["normalizedoverallreputation"] = "综合声誉进度 (0~1)",
        ["staffreputation"] = "员工声誉", ["totalstaffreputation"] = "总员工声誉",
        ["nowdicenum"] = "当前骰子数", ["dicenum"] = "骰子数", ["maxcard"] = "卡片上限", ["nowusecardnum"] = "当前可用卡片数",
        ["money"] = "金钱", ["moneyinternal"] = "金钱", ["currency"] = "货币", ["currencyinternal"] = "货币", ["manainternal"] = "法力", ["oreinternal"] = "矿石", ["health"] = "生命", ["hp"] = "生命",
        ["timer"] = "计时器", ["timeleft"] = "剩余时间", ["remainingtime"] = "剩余时间", ["countdown"] = "倒计时",
        ["elapsedtime"] = "已用时间", ["waittime"] = "等待时间", ["playtime"] = "游玩时间", ["playtimeinseconds"] = "游玩时间",
        ["gameover"] = "游戏结束开关", ["isgameover"] = "游戏结束开关",
        ["ispowerup"] = "强化开关", ["powerup"] = "强化状态",
        ["score"] = "得分", ["highscore"] = "最高分", ["bestscore"] = "最高分", ["points"] = "点数", ["lives"] = "生命数",
        ["roundsleft"] = "剩余弹药", ["maxround"] = "弹匣上限", ["bulletdamage"] = "子弹伤害",
        ["packagesdelivered"] = "已送达包裹数", ["deliveredpackages"] = "已送达包裹数", ["cargo"] = "货物", ["package"] = "包裹", ["packages"] = "包裹",
        ["maxspeed"] = "最大速度", ["topspeed"] = "最高速度", ["acceleration"] = "加速度", ["jumpforce"] = "跳跃力度", ["jumpheight"] = "跳跃高度",
        ["stage"] = "关卡", ["lap"] = "圈数", ["laps"] = "圈数", ["round"] = "回合", ["paused"] = "暂停开关", ["ispaused"] = "暂停开关",
        ["currenthealth"] = "当前生命", ["currenthp"] = "当前生命", ["curhealth"] = "当前生命", ["currhealth"] = "当前生命", ["curhp"] = "当前生命", ["currhp"] = "当前生命", ["maxhealth"] = "最大生命",
        ["healthpoint"] = "当前生命", ["healthpoints"] = "当前生命", ["hitpoint"] = "当前生命", ["hitpoints"] = "当前生命", ["lifepoint"] = "当前生命", ["lifepoints"] = "当前生命",
        ["maxhealthpoint"] = "最大生命", ["maxhealthpoints"] = "最大生命", ["maxhitpoint"] = "最大生命", ["maxhitpoints"] = "最大生命", ["maxlifepoint"] = "最大生命", ["maxlifepoints"] = "最大生命",
        ["mp"] = "法力", ["sp"] = "精力", ["endurance"] = "耐力",
        ["endurancevalue"] = "当前耐力", ["maxendurancevalue"] = "最大耐力",
        ["currplayerhp"] = "当前生命", ["currplayermp"] = "当前法力",
        ["playerexp"] = "当前经验", ["playerlv"] = "当前等级", ["maxmovespeed"] = "最大移动速度",
        ["basemovespeed"] = "基础移动速度", ["normalrunspeed"] = "奔跑速度", ["normalwalkspeed"] = "行走速度",
        ["atk"] = "物理攻击", ["patk"] = "物理攻击", ["matk"] = "法术攻击", ["spell"] = "法术攻击",
        ["def"] = "防御", ["pdef"] = "物理防御", ["mdef"] = "法术防御",
        ["str"] = "力量", ["strength"] = "力量", ["dex"] = "敏捷", ["dexterity"] = "敏捷", ["mind"] = "心智", ["magicresist"] = "魔法抗性", ["con"] = "体质", ["vit"] = "体魄", ["agi"] = "身法",
        ["int"] = "智力", ["wis"] = "智慧", ["luk"] = "幸运", ["charm"] = "魅力",
        ["cri"] = "暴击率", ["crit"] = "暴击", ["criatk"] = "暴击伤害", ["hit"] = "命中率",
        ["eva"] = "闪避率", ["fate"] = "气运", ["soul"] = "灵魂", ["maxsoul"] = "最大灵魂",
        ["hpres"] = "生命回复", ["mpres"] = "法力回复", ["lv"] = "等级", ["exp"] = "经验",
        ["justiceandevil"] = "正邪值", ["difficult"] = "游戏难度", ["difficulty"] = "游戏难度",
        ["sanity"] = "理智", ["mood"] = "心情", ["hat"] = "仇恨值", ["alert"] = "警戒值",
        ["contaminate"] = "污染值", ["maxcontaminate"] = "污染上限",
        ["rspd"] = "移动速度", ["hspd"] = "攻击速度", ["sspd"] = "施法速度", ["spd"] = "速度",
        ["oldexp"] = "旧经验", ["oldlevel"] = "旧等级", ["equipskillcd"] = "装备技能冷却",
        ["fire"] = "火属性", ["metal"] = "金属性", ["soil"] = "土属性",
        ["skillcd"] = "技能冷却", ["debuffcd"] = "负面冷却", ["gaincd"] = "增益冷却",
        ["stamina"] = "体力", ["currentstamina"] = "当前体力", ["curstamina"] = "当前体力", ["currstamina"] = "当前体力", ["maxstamina"] = "最大体力", ["basestamina"] = "基础体力",
        ["mana"] = "法力", ["currentmana"] = "当前法力", ["curmana"] = "当前法力", ["currmana"] = "当前法力", ["currentmp"] = "当前法力", ["curmp"] = "当前法力", ["currmp"] = "当前法力", ["maxmana"] = "最大法力", ["manamax"] = "最大法力", ["maxmp"] = "最大法力", ["mpmax"] = "最大法力", ["mprecovery"] = "法力回复", ["mpregen"] = "法力回复", ["manachargespeed"] = "法力回复速度",
        ["flyingtimeleft"] = "浮空能量", ["flytimeleft"] = "浮空能量", ["flytimemax"] = "最大浮空能量", ["maxflytime"] = "最大浮空能量",
        ["flyrechargespd"] = "浮空回复速度", ["flyrechargespdground"] = "地面浮空回复速度", ["flyingneedsrecharge"] = "浮空需要充能",
        ["airinlungs"] = "当前氧气", ["airinlungsmax"] = "最大氧气", ["airneeded"] = "需要氧气",
        ["invincibilityframes"] = "无敌帧数", ["neverreload"] = "免装填开关", ["cooldownframes"] = "冷却帧数",
        ["fallingdamages"] = "坠落伤害开关", ["materialsdamage"] = "环境材质伤害开关", ["criticaldamageresistance"] = "暴击抗性",
        ["flyspeedmaxup"] = "最大上升速度", ["flyspeedmult"] = "飞行速度倍率", ["velocitymaxx"] = "最大移动速度", ["jumpvelocityy"] = "跳跃高度",
        ["moneyspent"] = "已花费金钱", ["maxhpcap"] = "最大生命上限",
        ["energy"] = "能量", ["currentenergy"] = "当前能量", ["curenergy"] = "当前能量", ["currenergy"] = "当前能量",
        ["flow"] = "专注", ["currentflow"] = "当前专注", ["curflow"] = "当前专注", ["maxflow"] = "最大专注",
        ["focus"] = "专注", ["currentfocus"] = "当前专注", ["curfocus"] = "当前专注", ["maxfocus"] = "最大专注",
        ["poise"] = "架势", ["currentpoise"] = "当前架势", ["curpoise"] = "当前架势", ["maxpoise"] = "最大架势",
        ["shield"] = "护盾", ["currentshield"] = "当前护盾", ["curshield"] = "当前护盾", ["armour"] = "护甲", ["curarmor"] = "当前护甲", ["defense"] = "防御", ["defence"] = "防御",
        ["curammo"] = "当前弹药", ["currammo"] = "当前弹药",
        ["learningpoints"] = "学习点",
        ["damage"] = "伤害", ["attackdamage"] = "攻击伤害", ["attackpower"] = "攻击力",
        ["criticalchance"] = "暴击率", ["critdamage"] = "暴击伤害",
        ["movespeed"] = "移动速度", ["movementspeed"] = "移动速度", ["runspeed"] = "奔跑速度",
        ["walkspeed"] = "行走速度", ["carryweight"] = "负重", ["inventorycapacity"] = "库存容量",
        ["durability"] = "耐久", ["equipmentdurability"] = "装备耐久", ["partdurability"] = "部件耐久",
        ["level"] = "等级", ["xp"] = "经验", ["experience"] = "经验",
        ["hitstreak"] = "连击数", ["hitstreakdamagetotal"] = "连击总伤害",
        ["talentpoints"] = "天赋点", ["skillpoints"] = "技能点", ["attributepoints"] = "属性点",
        ["cobalt"] = "钴矿",
        ["copper"] = "铜", ["steel"] = "钢材", ["coal"] = "煤炭", ["ore"] = "矿石",
        ["wood"] = "木材", ["stone"] = "石料", ["crystal"] = "水晶", ["food"] = "食物",
        ["fuel"] = "燃料", ["oil"] = "石油", ["relic"] = "遗物", ["powercore"] = "能量核心",
        ["gadget"] = "装置", ["carbonium"] = "碳矿", ["ironium"] = "铁矿", ["titanium"] = "钛矿",
        ["will"] = "剩余步数 / 意志", ["willpower"] = "意志力", ["currentwill"] = "剩余步数 / 意志",
        ["moves"] = "剩余步数", ["movesleft"] = "剩余步数", ["remainingmoves"] = "剩余步数", ["movecount"] = "步数",
        ["steps"] = "剩余步数", ["stepsleft"] = "剩余步数", ["remainingsteps"] = "剩余步数", ["stepcount"] = "步数",
        ["turns"] = "剩余回合", ["turnsleft"] = "剩余回合", ["remainingturns"] = "剩余回合",
        ["actionpoints"] = "行动点", ["currentactionpoints"] = "当前行动点",
        ["worldmovepoints"] = "行动步数", ["movepoints"] = "行动步数", ["movementpoints"] = "行动步数",
        ["currentmovepoints"] = "当前行动步数", ["maxmovepoints"] = "行动步数上限", ["maxworldmovepoints"] = "行动步数上限",
        ["offence"] = "攻击力", ["spellpower"] = "法术强度", ["moral"] = "士气",
        ["gemstones"] = "宝石", ["crystals"] = "水晶", ["mercury"] = "水银", ["dust"] = "魔尘", ["stardust"] = "星尘",
        ["hearts"] = "生命心数", ["currenthearts"] = "当前生命心数", ["maxhearts"] = "最大生命心数",
        ["hpleft"] = "剩余生命", ["timelimit"] = "时间上限",
        ["keymaster"] = "钥匙持有开关", ["armored"] = "护甲防护开关", ["protection"] = "防护状态",
        ["clay"] = "黏土", ["brick"] = "砖块", ["glass"] = "玻璃", ["herb"] = "草药", ["salt"] = "盐",
        ["tools"] = "工具", ["woodplank"] = "木板", ["plank"] = "木板", ["planks"] = "木板",
        ["stoneslab"] = "石板", ["slab"] = "石板", ["ironore"] = "铁矿石", ["saltwater"] = "咸水",
        ["watertainted"] = "污染水", ["compost"] = "堆肥", ["biogas"] = "沼气", ["bile"] = "胆汁",
        ["blood"] = "血液", ["dung"] = "粪便", ["fish"] = "鱼", ["flour"] = "面粉", ["wheat"] = "小麦",
        ["wheatgrain"] = "小麦", ["bread"] = "面包", ["berry"] = "浆果", ["berryseed"] = "浆果种子",
        ["beet"] = "甜菜", ["tomato"] = "番茄", ["mushroom"] = "蘑菇", ["kelp"] = "海带",
        ["sporeessence"] = "孢子精华", ["scavengingration"] = "探索口粮", ["survivalgear"] = "生存装备",
        ["happiness"] = "幸福度", ["hunger"] = "饥饿度", ["poison"] = "中毒值", ["trust"] = "信任度",
        ["heartbeat"] = "心跳", ["productivity"] = "生产效率", ["currentresearchamount"] = "当前科研进度",
        ["knowledgeancient"] = "远古知识",
        ["prosperity"] = "繁荣度", ["highestprosperityreached"] = "最高繁荣度",
        ["bonusprosperity"] = "额外繁荣度", ["eraprosperity"] = "纪元繁荣度", ["diversityprosperity"] = "多样性繁荣度",
        ["eon"] = "纪元点数 / 宙", ["eons"] = "纪元点数 / 宙", ["devpoints"] = "发展点数",
        ["innovation"] = "科技", ["technology"] = "科技", ["wealth"] = "财富", ["population"] = "人口",
        ["powerupgradepoints"] = "技能升级点", ["globallevel"] = "全局等级", ["levelups"] = "升级次数",
        ["sparks"] = "火花", ["spark"] = "火花", ["drafts"] = "蓝图抽取次数", ["draft"] = "蓝图抽取",
        ["rerolls"] = "重随次数", ["developmentpoint"] = "发展点数", ["upgradepoints"] = "升级点数",
        ["goldamount"] = "金币", ["moneyamount"] = "金钱", ["coinamount"] = "金币", ["coinsamount"] = "金币", ["currencyamount"] = "货币",
        ["goldnum"] = "金币", ["moneynum"] = "金钱", ["coinnum"] = "金币", ["coinsnum"] = "金币", ["currencynum"] = "货币",
        ["gemnum"] = "宝石", ["gemsnum"] = "宝石", ["gemcount"] = "宝石", ["crystalnum"] = "水晶", ["soulstonenum"] = "灵魂石",
        ["heartstone"] = "心石", ["heartstonenum"] = "心石", ["featsnum"] = "功勋 / 战绩点",
        ["currendurance"] = "当前体力", ["curendurance"] = "当前体力", ["currentendurance"] = "当前体力", ["maxendurance"] = "最大体力",
        ["reiki"] = "当前灵气", ["currentreiki"] = "当前灵气", ["maxreiki"] = "灵气上限",
        ["spiritpower"] = "灵力", ["maxspirit"] = "灵力上限",
        ["levrank"] = "等阶", ["rankvalue"] = "等阶经验", ["totalrankvalue"] = "等阶经验上限", ["levseal"] = "封印等级上限",
        ["evopoints"] = "进化点数 / DNA 点数", ["evolutionpoints"] = "进化点数 / DNA 点数",
        ["dnapoints"] = "DNA 点数", ["dna"] = "DNA 点数", ["mutationpoints"] = "变异点数", ["genepoints"] = "基因点数",
        ["evopointsspent"] = "已消耗进化点数", ["dnapointsgained"] = "累计获得 DNA 点数",
        ["curecompletepercent"] = "解药研发进度", ["globalcureresearch"] = "全球解药研发值",
        ["globalinfectiousness"] = "全局传染性", ["globalseverity"] = "全局严重性", ["globallethality"] = "全局致命性",
        ["cheatsenabled"] = "内置作弊开关",
        ["crystalcount"] = "水晶", ["magiccrystal"] = "魔法水晶", ["magiccrystalcount"] = "魔法水晶",
        ["ancientblood"] = "远古鲜血", ["ancientbloodcount"] = "远古鲜血",
        ["chaoscore"] = "混沌核心", ["chaoscorecount"] = "混沌核心",
        ["key"] = "钥匙", ["keys"] = "钥匙", ["keycount"] = "钥匙",
        ["soulstone"] = "灵魂石", ["soulstones"] = "灵魂石", ["soulstoneamount"] = "灵魂石",
        ["mithril"] = "秘银", ["mithrilamount"] = "秘银",
        ["essence"] = "精华", ["essenceamount"] = "精华",
        ["shards"] = "碎片", ["shardamount"] = "碎片", ["gemamount"] = "宝石",
        ["infinitereroll"] = "无限刷新", ["infinitebanish"] = "无限放逐", ["infiniteseal"] = "无限封印",
        ["infiniteskip"] = "无限跳过", ["infiniterefresh"] = "无限刷新",
        ["skillpointsbought"] = "已购技能点", ["goldconverted"] = "已兑换金币",
        ["microcharge"] = "生态充能", ["nomad"] = "游牧民", ["eonlimit"] = "纪元宙上限",
        ["requiredprosperity"] = "所需繁荣度",
        ["timeofday"] = "当天时刻", ["gametimeinterval"] = "时间流逝间隔", ["daytime"] = "白天时间",
        ["timepassspeed"] = "时间流逝速度", ["addedspeed"] = "附加移速", ["dailyluck"] = "当日幸运值",
        ["clubcoins"] = "赌场币", ["qigems"] = "齐钻", ["goldenwalnuts"] = "金核桃",
        ["soilpile"] = "沙土数量", ["sandcount"] = "沙土数量",
        ["suitenergy"] = "宇航服能量", ["carbattery"] = "车辆电量", ["battery"] = "电量",
        ["currentbattery"] = "当前电量", ["currentfuel"] = "当前燃料", ["curfuel"] = "当前燃料",
        ["currentoxygen"] = "当前氧气", ["radiation"] = "辐射值", ["currentradiation"] = "当前辐射值",
        ["basemass"] = "基地质量", ["storagespace"] = "存储空间",
        ["stress"] = "压力", ["currentstress"] = "当前压力", ["mstress"] = "压力",
        ["currentsanity"] = "当前理智", ["morale"] = "士气", ["respite"] = "扎营休整点",
        ["torchlight"] = "火把亮度", ["friendship"] = "好感度", ["hygiene"] = "卫生度",
        ["cureprogress"] = "解药进度",
        ["farmingexp"] = "农耕经验", ["miningexp"] = "采矿经验", ["foragingexp"] = "采集经验",
        ["fishingexp"] = "钓鱼经验", ["combatexp"] = "战斗经验",
        ["farminglevel"] = "农耕等级", ["mininglevel"] = "采矿等级", ["foraginglevel"] = "采集等级",
        ["fishinglevel"] = "钓鱼等级", ["combatlevel"] = "战斗等级", ["lucklevel"] = "幸运等级"
    }.Concat(GameplayFieldTerms).ToDictionary(term => term.Key, term => term.Value, StringComparer.Ordinal);
    // Text classification is a display suggestion, never an adapter capability.
    // Mixed/unknown descriptions keep the common baseline instead of guessing.
    public static TrainerGameplay Gameplay(string description, bool confirmed, bool combatAdapter = false)
    {
        if(confirmed && description.Length>0)
        {
            string english = description.Replace('-', ' ');
            bool Has(params string[] words) => words.Any(word => char.IsAsciiLetter(word[0])
                ? ContainsEnglishGameplayTerm(english, word)
                : description.Contains(word, StringComparison.OrdinalIgnoreCase));
            bool combat=Has("战斗","射击","动作","格斗","combat","shooter","shooters","action");
            bool story=Has("剧情","叙事","视觉小说","文字冒险","story","storytelling","narrative","visual novel","visual novels");
            bool construction=Has("建设","建造","城市规划","city builder","city builders","base building","construction","colony builder","colony builders");
            bool growth=Has("养成","种田","培育","育成","farming","life sim","life sims","life simulator","life simulation")
                || !construction && Has("经营","管理模拟","management");
            bool driving = Has("驾驶生存", "行车生存", "driving survival");
            if((combat?1:0)+(story?1:0)+(growth?1:0)+(construction?1:0)+(driving?1:0)==1)
                return combat?TrainerGameplay.Combat:story?TrainerGameplay.Story
                    :construction?TrainerGameplay.Construction:driving?TrainerGameplay.DrivingSurvival:TrainerGameplay.Growth;
            return TrainerGameplay.General;
        }
        return combatAdapter?TrainerGameplay.Combat:TrainerGameplay.General;
    }

    static bool ContainsEnglishGameplayTerm(string description, string term)
    {
        int offset = 0;
        while ((offset = description.IndexOf(term, offset, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = offset + term.Length;
            if ((offset == 0 || !char.IsAsciiLetterOrDigit(description[offset - 1]))
                && (end == description.Length || !char.IsAsciiLetterOrDigit(description[end])))
                return true;
            offset = end;
        }
        return false;
    }

    public static string GameplayLabel(TrainerGameplay gameplay)=>gameplay switch {
        TrainerGameplay.Combat=>"战斗优先",TrainerGameplay.Story=>"剧情优先",
        TrainerGameplay.Growth=>"养成优先",TrainerGameplay.Construction=>"建设优先",
        TrainerGameplay.DrivingSurvival=>"驾驶生存优先",_=>"通用排序"};
    // Sorting/category evidence only. A familiar name or a writable flag does
    // not establish gameplay semantics and never grants write/lock permission.
    public static int CoreStatePriority(EngineAttribute field)=>CoreStatePriority(field,TrainerGameplay.General);
    public static int CoreStatePriority(EngineAttribute field, TrainerGameplay gameplay)
    {
        if(!IsScalarField(field))return 1000;
        var meaning=FeatureVocabulary.Normalize(field.Meaning);
        if(meaning.Basis!="adapter_contract")return 1000;
        // Confirmed progress flags may be Bool, but HP/source records cannot be
        // promoted merely because the game has a story or growth description.
        int topical=gameplay switch {
            TrainerGameplay.Story when meaning.CalculationRole is "current_state" or "run_record" => meaning.ConceptId switch {
                "M-0086"=>0,"M-0087"=>1,"M-0102"=>2,"M-0103"=>3,"M-0250" or "M-0114"=>4,_=>1000 },
            TrainerGameplay.Growth when meaning.CalculationRole is "current_state" or "quantity" => meaning.ConceptId switch {
                "M-0065" or "M-0066"=>0,"M-0027"=>1,"M-0026"=>2,"M-0030"=>3,"M-0067"=>4,"M-0035"=>5,"M-0250" or "M-0114"=>6,_=>1000 },
            TrainerGameplay.Construction when field.Type != "Bool" && meaning.CalculationRole is ("current_state" or "quantity") => meaning.ConceptId switch {
                "M-0067"=>0,"M-0194"=>1,"M-0183"=>2,"M-0185"=>3,"M-0065" or "M-0066"=>4,_=>1000 },
            TrainerGameplay.DrivingSurvival when meaning.CalculationRole == "current_state" =>
                (meaning.ConceptId, meaning.IntendedScope) switch {
                    ("M-0232" or "M-0003", _) when field.Type != "Bool" => 0,
                    ("M-0194", "current_object") when field.Type != "Bool" || field.EditScope == "游戏开关" => 1,
                    ("M-0051", "current_object") when field.Type != "Bool" || field.EditScope == "游戏开关" => 2,
                    _ => 1000 },
            _=>1000 };
        if(topical<1000)return topical;
        if(field.Type=="Bool")return 1000;
        int baseline=CommonStatePriority(meaning);
        if(baseline==1000)return baseline;
        if(gameplay is TrainerGameplay.Story or TrainerGameplay.Growth or TrainerGameplay.Construction or TrainerGameplay.DrivingSurvival)return 20+baseline;
        if(gameplay==TrainerGameplay.Combat && meaning.ConceptId=="M-0009")return 5;
        if(gameplay==TrainerGameplay.Combat && meaning.ConceptId is "M-0065" or "M-0066")return 6;
        return baseline;
    }
    static int CommonStatePriority(AttributeMeaning meaning)
    {
        if(meaning.ConceptId=="M-0126" && meaning.CalculationRole is "base_and_total" or "total_cache")return 6;
        if(meaning.CalculationRole is "base_and_total" or "total_cache" && meaning.ConceptId=="M-0233")return 1;
        if(meaning.CalculationRole=="timer" && meaning.ConceptId=="M-0259")return 9;
        if(meaning.CalculationRole!="current_state")return 1000;
        return meaning.ConceptId switch {
            "M-0232" or "M-0003"=>0, "M-0008"=>2, "M-0007"=>3,
            "M-0004"=>4, "M-0065" or "M-0066"=>5, "M-0009"=>6,
            "M-0026"=>7, "M-0027"=>8, _=>1000 };
    }

    public static bool IsLinkedPlayerField(EngineAttribute field)
        => field.ShowInQuickPanel && field.Name.StartsWith("player.", StringComparison.Ordinal)
            && field.Group is "核心状态" or "主要" or "待判断";

    static string FeatureKey(EngineAttribute field)
    {
        if (field.Name.StartsWith("tp:", StringComparison.Ordinal))
            return "field:" + field.Name;
        if (EngineFieldNames.StatFor(field.Name,EngineFieldNames.SemanticKey(field.Name)) != null)
            return "field:" + field.Name;
        // Current resources have their own storage even when an adapter shares a source label with gauges or settings.
        bool currentResource = field.Meaning is { ConceptId: "M-0194", Basis: "adapter_contract",
            IntendedScope: "current_object", CalculationRole: "current_state" or "quantity" };
        return !currentResource && !IsLinkedPlayerField(field) && field.EditScope.Length > 0
            && field.EditScope != "直接成员" && field.SourceName.Length > 0
            ? "semantic:" + field.SourceName : "field:" + field.Name;
    }

    public static IReadOnlyList<TrainerFeature> Create(EnginePlayer player) => EngineScalarReview.Order(player.Fields
        .Where(IsScalarField)
        .GroupBy(FeatureKey)
        .Select((g, index) => {
            var modes = g.OrderBy(f => f.CanTrialWrite ? 0 : 1).ThenBy(f => f.EditScope switch {
                "来源值" => 0, "基础及总计" => 0, "当前值" => 1, "只改总计" => 2, "配置（高级）" => 3, _ => 4 }).ToArray();
            var title = modes[0].Name.StartsWith("tp:", StringComparison.Ordinal)
                ? (modes[0].Label.Length > 0 ? modes[0].Label : modes[0].SourceName)
                : !IsLinkedPlayerField(modes[0]) && modes[0].EditScope.Length > 0
                    && modes[0].EditScope is not ("探索试改" or "来源值" or "直接成员") && modes[0].SourceName.Length > 0 ? "推测：" + modes[0].SourceName
                : modes[0].Label.Length > 0 ? modes[0].Label : "待判断：" + modes[0].Name;
            if(modes[0].EditScope=="来源值")title+="（来源值）";
            int evidenceOrder = modes.Any(m => m.EvidenceRank > 0) ? index : int.MaxValue;
            int priority = Priority(title + " " + modes[0].Name);
            if (BoundStat(modes[0]) is { } stat) priority = Math.Min(priority, stat.Bonus ? 8 : 9);
            return new TrainerFeature(g.Key, title, priority, modes, evidenceOrder);
        }).OrderByDescending(f => f.Modes.Max(m => m.EvidenceRank))
        .ThenBy(f => f.EvidenceOrder)
        .ThenBy(f => f.Priority).ThenBy(f => f.Modes.Any(m => m.CanTrialWrite) ? 0 : 1)
        .ThenBy(f => f.Modes[0].EditScope == "基础及总计" ? 0 : f.Modes[0].EditScope == "配置（高级）" ? 2 : 1)
        .ThenBy(f => f.Title, StringComparer.Ordinal).ToArray());

    static readonly (string[] Tokens, int Rank)[] PriorityGroups =
    [
        (["当前生命", "生命值", "currentHealth", "curHealth", "currHealth", "current_health", "cur_health", "current_hp", "cur_hp", "curr_hp",
          "当前体力", "当前耐力", "currentStamina", "curStamina", "currStamina", "current_stamina", "cur_stamina",
          "当前法力", "当前专注", "当前架势", "当前能量", "宇航服能量", "currentMana", "curMana", "currentFocus", "curFocus", "currentFlow", "curFlow", "currentPoise", "curPoise", "suitEnergy"], 0),
        (["最大生命", "最大血量", "MaxHealth", "max_health", "max_hp", "最大体力", "最大耐力", "MaxStamina", "max_stamina", "最大法力", "MaxMana", "mana_max", "最大浮空能量", "fly_time_max", "最大氧气", "air_in_lungs_max"], 1),
        (["回复", "再生", "Regeneration"], 2), (["防御", "护甲", "Defense", "armor"], 3),
        (["格挡", "闪避", "BlockValue", "dodge"], 4), (["伤害", "Damage"], 5),
        (["攻击速度", "EmitSpeed"], 6), (["暴击", "Critical", "CritChance"], 7),
        (["移动速度", "附加移速", "速度", "CurrentSpeed", "speed"], 8),
        (["金钱", "金币", "食物", "粮食", "木材", "矿石", "石材", "补给", "人口", "燃料", "燃油", "电量", "电池", "氧气", "火把", "理智", "压力", "辐射", "库存数量",
          "gold", "money", "currency", "food", "wood", "stone", "ore", "supply", "fuel", "battery", "oxygen", "torchlight", "stress", "radiation"], 9),
        (["经验", "等级", "抽卡", "行动点", "刷新次数", "experience", "current_xp", "level"], 10),
        (["倒计时", "当天时刻", "时间流逝", "白天时间", "timeOfDay", "gameTimeInterval", "dayTime", "time_left", "timer"], 11),
        (["范围", "拾取", "Range"], 12),
        (["多重", "击退", "技能槽", "MultiEmit"], 13)
    ];

    static readonly string[] DerivedModifierPriorityDemoteZh =
    [
        "倍率", "系数", "加成", "百分比", "击杀获得", "下一级", "维护费", "预估", "统计",
        "消耗", "费用", "提示", "反弹", "战斗速度", "召唤", "士兵额外", "建筑额外", "树人", "佣兵", "图书馆"
    ];

    static int Priority(string text)
    {
        bool isDerivedModifier = false;
        foreach (string dem in DerivedModifierPriorityDemoteZh)
        {
            if (text.Contains(dem, StringComparison.Ordinal))
            {
                isDerivedModifier = true;
                break;
            }
        }
        foreach (var (tokens, rank) in PriorityGroups)
            foreach (string token in tokens)
                if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return isDerivedModifier ? rank + 40 : rank;
        return 100;
    }

    static readonly string[] LocalizedCorePrimaryZh =
    [
        "金钱", "金币", "现金", "资金", "货币",
        "食物", "粮食", "木材", "木头", "矿石", "石材", "铁矿", "煤炭", "水晶", "宝石",
        "补给", "人口", "人力",
        "生命值", "当前生命", "血量", "法力", "魔力", "体力", "耐力", "能量", "护盾", "弹药",
        "燃料", "燃油", "电量", "氧气", "火把", "理智", "压力", "辐射",
        "抽卡数", "额外刷新次数", "行动点", "科技等级", "当前科技经验", "当天时刻", "时间流逝"
    ];

    static readonly string[] LocalizedDerivedDemoteZh =
    [
        "倍率", "系数", "加成", "百分比", "击杀获得", "击杀", "下一级", "维护费", "预估", "统计",
        "消耗显示", "提示", "反弹", "战斗速度", "召唤", "士兵额外", "建筑额外",
        "额外生命", "额外攻击", "额外防御", "额外射程", "树人", "佣兵", "图书馆", "减益"
    ];

    static readonly string[] FreezeTimeTokensEn =
    [
        "timeofday", "gametimeinterval", "daytime", "worldtime", "clocktime", "timeofdayseconds",
        "dayprogress", "daytimer", "wavetimer", "turntimer", "remainingtime", "timeleft", "countdown", "missiontimer"
    ];

    static readonly string[] FreezeTimeTokensZh =
    [
        "当天时刻", "时间流逝", "白天时间", "世界时间", "剩余时间", "倒计时", "波次计时", "回合计时"
    ];

    static readonly string[] ZeroClampPositiveTokensEn =
    [
        "stress", "mstress", "currentstress", "radiation", "currentradiation",
        "toxicity", "poison", "venom", "infection", "corruption", "contagion",
        "madness", "insanity", "fear", "panic", "overheat", "heatlevel", "wanted", "wantedlevel",
        "suspicion", "detection", "alertlevel", "fatigue", "exhaustion", "weariness",
        "bleed", "bleeding", "cooldown", "currentcooldown", "reloadtime", "casttime",
        "cureprogress", "basemass", "encumbrance", "overweight", "carryweight",
        "refreshcost", "rerollcost", "rerollprice", "buildcost", "craftcost", "upkeepcost", "maintenancecost"
    ];

    static readonly string[] ZeroClampPositiveTokensZh =
    [
        "压力", "辐射", "毒素", "中毒", "感染", "腐化", "疯狂", "恐惧", "恐慌",
        "过热", "通缉", "警戒", "警觉", "疲劳", "出血", "冷却", "装填时间",
        "解药进度", "基地质量", "负重", "刷新消耗", "重建费用", "维护费", "消耗系数"
    ];

    static readonly string[] ZeroClampExcludeTokensEn =
    [
        "max", "limit", "cap", "resist", "resistance", "immunity", "reduction", "rate", "speed", "mult", "multiplier",
        "hunger", "thirst", "oxygen", "sanity", "torch", "health", "hp", "stamina", "fuel", "battery", "energy", "mana"
    ];

    static readonly string[] ZeroClampExcludeTokensZh =
    [
        "上限", "最大", "抗性", "免疫", "减免", "倍率", "速度", "回复",
        "饥饿", "口渴", "氧气", "理智", "火把", "生命", "血量", "体力", "耐力", "燃料", "电量", "能量", "法力"
    ];

    public static bool IsDerivedModifierLabel(EngineAttribute field)
    {
        if (field.Type == "Bool") return false;
        string lbl = field.Label ?? "";
        if (lbl.Length > 0 && !lbl.Contains("当前科技经验", StringComparison.Ordinal))
        {
            foreach (string t in LocalizedDerivedDemoteZh)
                if (lbl.Contains(t, StringComparison.Ordinal)) return true;
        }
        string tok = EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(field.Name));
        return tok.Length >= 5 && (tok.Contains("multiplier", StringComparison.Ordinal)
            || tok.EndsWith("mult", StringComparison.Ordinal)
            || tok.Contains("perkill", StringComparison.Ordinal)
            || tok.Contains("nextlevel", StringComparison.Ordinal)
            || tok.Contains("upkeep", StringComparison.Ordinal));
    }

    public static bool IsPrimaryLocalizedCoreResource(EngineAttribute field)
    {
        if (field.Type == "Bool") return false;
        string lbl = field.Label ?? "";
        if (lbl.Length == 0 || IsDerivedModifierLabel(field)) return false;
        if (lbl.Contains("敌人", StringComparison.Ordinal) || lbl.Contains("敌方", StringComparison.Ordinal)
            || lbl.Contains("怪物", StringComparison.Ordinal) || lbl.Contains("无尽强度", StringComparison.Ordinal)
            || lbl.Contains("显示", StringComparison.Ordinal) || lbl.Contains("统计", StringComparison.Ordinal))
            return false;
        foreach (string t in LocalizedCorePrimaryZh)
            if (lbl.Contains(t, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// True for cross-game world-clock, daytime, countdown, and wave-timer scalars where one-click locking
    /// freezes the current in-game time (covers 56.1% of real commercial trainers).
    /// </summary>
    public static bool IsFreezeTimeCandidate(EngineAttribute field)
    {
        if (field.Type == "Bool") return false;
        if (field.Meaning?.CalculationRole == "timer") return true;
        string tok = EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(field.Name));
        if (tok.Length >= 5 && !tok.Contains("max", StringComparison.Ordinal) && !tok.Contains("scale", StringComparison.Ordinal))
        {
            foreach (string t in FreezeTimeTokensEn)
                if (tok == t || tok.EndsWith(t, StringComparison.Ordinal)) return true;
        }
        string lbl = field.Label ?? "";
        if (lbl.Length > 0 && !lbl.Contains("倍率", StringComparison.Ordinal) && !lbl.Contains("上限", StringComparison.Ordinal))
        {
            foreach (string t in FreezeTimeTokensZh)
                if (lbl.Contains(t, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// True for unambiguously "lower-is-better" inverse gauges (stress, radiation, toxicity, cooldown,
    /// encumbrance, cure progress, upkeep/refresh cost) where one-click Lock should default to
    /// <see cref="LockModes.ZeroClamp"/> (0) rather than locking at the current undesirable reading.
    /// Explicitly excludes ambiguous survival meters (hunger/thirst/oxygen/sanity/torch) whose 0 can mean death.
    /// </summary>
    public static bool IsZeroClampPreferred(EngineAttribute field)
    {
        if (field.Type == "Bool") return false;
        string tok = EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(field.Name));
        string lbl = field.Label ?? "";
        foreach (string ex in ZeroClampExcludeTokensZh)
            if (lbl.Contains(ex, StringComparison.Ordinal)) return false;
        if (tok.Length > 0)
        {
            foreach (string ex in ZeroClampExcludeTokensEn)
                if (tok.Contains(ex, StringComparison.Ordinal)) return false;
            foreach (string pos in ZeroClampPositiveTokensEn)
                if (tok == pos || tok.EndsWith(pos, StringComparison.Ordinal)) return true;
        }
        if (lbl.Length > 0)
        {
            foreach (string pos in ZeroClampPositiveTokensZh)
                if (lbl.Contains(pos, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static bool HasScalarReading(EngineAttribute field) => IsScalarField(field)
        && !string.IsNullOrWhiteSpace(field.Value) && field.Value is not ("—" or "读取失效");

    // The adapter supplies storage capability. Field names, meanings and rank never grant or gate application.
    public static bool CanApply(EngineSnapshot snapshot, EngineAttribute field) =>
        snapshot.Complete && HasScalarReading(field) && field.CanTrialWrite
        && (!snapshot.GenericReadOnly || snapshot.SingleTrialAvailable);

    public static bool CanShowInQuickPanel(EngineSnapshot snapshot, EngineAttribute field) =>
        CanApply(snapshot, field) || snapshot.Complete
        && (field.ShowInQuickPanel && HasScalarReading(field) || IsVehicleResourceTotal(field));

    // Every adapter reports live reads and application coverage separately.
    public static (int Read, int Writable) ScalarCoverage(EngineSnapshot snapshot, EnginePlayer player)
    {
        int read = 0;
        int writable = 0;
        foreach (var field in player.Fields)
        {
            if (HasScalarReading(field)) read++;
            if (CanApply(snapshot, field)) writable++;
        }
        return (read, writable);
    }

    public static string ApplyUnavailableReason(EngineAttribute? field) =>
        field?.WriteUnavailableReason is { Length: > 0 } reason ? reason : "应用存储待定位";

    // Direct applications share lock support unless their adapter requires a different write contract.
    public static bool CanLock(EngineSnapshot snapshot, EngineAttribute field) => CanApply(snapshot, field) && field.CanLock != false
        && (snapshot.ExperimentalLockAvailable || !snapshot.GenericReadOnly);

    public static bool IsDerivedCacheField(EngineAttribute field) =>
        field.EditScope == "派生缓存"
        || field.Structure?.StorageKind is "derived_cache" or "total_cache" or "cache"
        || field.Note.Contains("派生缓存", StringComparison.Ordinal)
        || field.Note.Contains("重算覆盖", StringComparison.Ordinal);

    public static bool IsRevertProneCurrentHealth(EngineAttribute field)
    {
        if (field.Type == "Bool") return false;
        if (field.Meaning?.ConceptId is "M-0232" or "M-0003") return true;
        if (field.Name.Contains("current_stats.health", StringComparison.OrdinalIgnoreCase)
            || field.SourceName.Contains("current_stats.health", StringComparison.OrdinalIgnoreCase)) return true;
        string token = EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(field.Name));
        return token is "currenthealth" or "currenthp" or "curhealth" or "curhp" or "currhealth" or "currhp";
    }

    /// <summary>Canonical write/lock capability resolved from snapshot authorization and structural behavior.</summary>
    public static AttributeActionPolicy ResolveActionPolicy(EngineSnapshot snapshot, EngineAttribute field)
    {
        if (!CanApply(snapshot, field)) return AttributeActionPolicy.ReadOnly;
        if (CanLock(snapshot, field))
            return field.RevertProne || field.ObservedSnapback || IsDerivedCacheField(field)
                ? AttributeActionPolicy.LockOnly
                : AttributeActionPolicy.ApplyAndLock;
        return AttributeActionPolicy.ApplyOnly;
    }

    public static AttributeControlMode ResolveControlMode(EngineSnapshot snapshot, EngineAttribute field) =>
        ResolveActionPolicy(snapshot, field) switch
        {
            AttributeActionPolicy.ReadOnly => AttributeControlMode.ReadOnly,
            AttributeActionPolicy.LockOnly when field.Type == "Bool" =>
                IsGameSwitch(field) ? AttributeControlMode.SingleSwitch : AttributeControlMode.BooleanApplyAndLock,
            AttributeActionPolicy.LockOnly => AttributeControlMode.NumericLockOnly,
            AttributeActionPolicy.ApplyOnly when field.Type == "Bool" => AttributeControlMode.SingleSwitch,
            AttributeActionPolicy.ApplyOnly => AttributeControlMode.NumericApplyOnly,
            AttributeActionPolicy.ApplyAndLock when field.Type == "Bool" =>
                IsGameSwitch(field) ? AttributeControlMode.SingleSwitch : AttributeControlMode.BooleanApplyAndLock,
            _ => AttributeControlMode.NumericApplyAndLock
        };

    public static (string Label, string Reason) DescribeActionPolicy(EngineSnapshot snapshot, EngineAttribute field) =>
        ResolveActionPolicy(snapshot, field) switch
        {
            AttributeActionPolicy.ApplyAndLock => ("应用 + 锁定",
                "可独立持久修改的源头或直接字段；单次应用后可保留并参与计算，需要固定目标时可开启锁定。"),
            AttributeActionPolicy.LockOnly => ("仅锁定",
                field.ActionPolicyReason is { Length: > 0 } reason ? reason
                : IsDerivedCacheField(field) ? "派生汇总/实测回弹字段易被游戏重算覆盖，仅保留锁定开关。"
                : "该状态易受上限钳位或游戏规则回拉，仅保留锁定开关。"),
            AttributeActionPolicy.ApplyOnly => ("仅应用",
                "支持单次应用修改，当前存储边界暂不开放持续锁定。"),
            _ => ("仅读数", ApplyUnavailableReason(field))
        };

    /// <summary>Derived caches and confirmed revert-prone fields retain Lock without a standalone Apply button.</summary>
    public static bool RequiresLockOnlyControl(EngineAttribute field) =>
        field.CanLock != false && (field.RevertProne || field.ObservedSnapback || IsDerivedCacheField(field));
    public const string VehicleResourceTotalScope = "整车汇总";
    public static bool IsVehicleResourceTotal(EngineAttribute field) => field.EditScope == VehicleResourceTotalScope
        && field.StorageBinding == null && !field.CanTrialWrite && field.CanLock == false
        && HasScalarReading(field) && field.RelatedQuantity is { Capacity: > 0 };
    public static bool IsTentativeGameSwitch(EngineAttribute field) =>
        IsGameSwitch(field) && field.Meaning?.Basis != "adapter_contract";

    /// <summary>
    /// True when the normalized owner class token is a dedicated player currency/wallet/material
    /// container (e.g. PlayerProfileCurrencies, CurrencyManager, WalletData, ResourceBag) rather than
    /// a shop pricing/UI/config/sync-error helper. Lets custom fantasy currency fields (like *Soulstones)
    /// automatically surface in 核心状态 across all games without per-game hardcoding.
    /// </summary>
    public static bool IsCurrencyOrMaterialContainerOwner(string? ownerToken)
    {
        if (string.IsNullOrWhiteSpace(ownerToken)) return false;
        string t = ownerToken.ToLowerInvariant();
        if (t.Contains("config", StringComparison.Ordinal) || t.Contains("setting", StringComparison.Ordinal)
            || t.Contains("cost", StringComparison.Ordinal) || t.Contains("price", StringComparison.Ordinal)
            || t.Contains("shop", StringComparison.Ordinal) || t.Contains("storeui", StringComparison.Ordinal)
            || t.Contains("view", StringComparison.Ordinal) || t.Contains("popup", StringComparison.Ordinal)
            || t.Contains("panel", StringComparison.Ordinal) || t.Contains("hud", StringComparison.Ordinal)
            || t.Contains("bar", StringComparison.Ordinal) || t.Contains("debug", StringComparison.Ordinal)
            || t.Contains("tooltip", StringComparison.Ordinal) || t.Contains("localiz", StringComparison.Ordinal)
            || t.Contains("sync", StringComparison.Ordinal) || t.Contains("error", StringComparison.Ordinal)
            || t.Contains("metadata", StringComparison.Ordinal) || t.Contains("template", StringComparison.Ordinal))
            return false;
        return t.Contains("currencies", StringComparison.Ordinal) || t.Contains("currency", StringComparison.Ordinal)
            || t.Contains("wallet", StringComparison.Ordinal) || t.Contains("treasury", StringComparison.Ordinal)
            || t.Contains("materials", StringComparison.Ordinal) || t.Contains("resourcebag", StringComparison.Ordinal)
            || t.Contains("resourcestock", StringComparison.Ordinal) || t.Contains("coinpurse", StringComparison.Ordinal)
            || t.Contains("pouch", StringComparison.Ordinal);
    }

    public static bool IsNonGameplayMetadataToken(string? fieldToken)
    {
        if (string.IsNullOrWhiteSpace(fieldToken)) return false;
        string t = fieldToken.ToLowerInvariant();
        return t.Contains("utcticks", StringComparison.Ordinal)
            || t.Contains("errormessage", StringComparison.Ordinal)
            || t.Contains("syncerror", StringComparison.Ordinal)
            || t.Contains("lastplayed", StringComparison.Ordinal)
            || t.Contains("timestamp", StringComparison.Ordinal)
            || t.Contains("versionhash", StringComparison.Ordinal)
            || t.Contains("telemetry", StringComparison.Ordinal);
    }

    public static bool IsGameSwitch(EngineAttribute field) => field.Type == "Bool" && field.EditScope == "游戏开关";
    public static (string Label,string Explanation) LockGuidance(EngineAttribute field) => IsGameSwitch(field)
        ? ("功能开关", "开启时核对回读。支持维持的开关会继续核对开启状态。关闭时解除本项维持。")
        : IsZeroClampPreferred(field)
        ? ("越低越好 · 归零锁", "该项为负面/冷却/维护类数值，输入框留空直接点「归零锁」即可一键锁定为 0；也可手动输入目标值再锁定。")
        : IsFreezeTimeCandidate(field)
        ? ("时间字段 · 冻结时刻", "输入框留空直接点「冻结时间」即可锁定在当前游戏时刻，暂停白天/倒计时流逝；解除锁定后恢复流动。")
        : field.Meaning?.CalculationRole=="timer"
        ? ("锁定会暂停倒数","固定剩余秒数可能阻止结算；解除后才正常倒数。")
        : field.EditScope is "来源值" or "基础及总计"
        ? ("优先应用","应用后允许正常道具、升级及重算；只有需要固定此来源/基础目标时才锁定，最终面板仍可能受倍率或上限影响。")
        : field.EditScope=="只改总计"
        ? ("可能重算","应用可能被游戏重算；固定总计时可锁定，仍应核对实际玩法效果。")
        : field.EditScope=="配置（高级）"
        ? ("配置待验效","配置值未必立即参与当前角色计算；锁定不保证使配置立即生效。")
        : field.Meaning?.CalculationRole == "current_state" || field.EditScope == "直接成员"
        ? ("按需锁定", "应用只赋值一次，游戏仍可改变数值。需要固定目标时再锁定，实际核对周期受读取及归属核对耗时影响。"
            + (field.Meaning is { Basis: "adapter_contract", CalculationRole: "current_state", ConceptId: "M-0232" or "M-0003" }
                ? "最大生命需另行修改。锁定当前生命无法保证逐帧无敌，跨升级保持仍需实测。" : ""))
        : ("语义待确认","存储类型不决定是否需要锁定；物品数量等需要固定目标时可手动锁定，先用应用核对字段含义和效果。容器重建或归属变化时停止。 ");
    public static IReadOnlyList<string> Recommended(IReadOnlyList<TrainerFeature> features)
    {
        var relevant = features.Where(f => f.Priority < 100)
            .OrderBy(f=>f.Modes.Any(m=>m.CanTrialWrite)?0:1).ThenBy(f=>f.Priority)
            .ThenBy(f=>f.Modes[0].EditScope=="来源值"?0:1).ToArray();
        var critical=relevant.GroupBy(f => f.Priority).Select(g => g.First()).Concat(relevant)
            .DistinctBy(f => f.Key).Take(12);
        // The adapter already mapped these fields to the game's visible stat
        // panels. Neither change history nor a title keyword is needed again.
        var panel=features.Where(f=>f.Modes.Any(m=>m.SourceName.Length>0 && m.Group is "主要" or "次要"));
        return critical.Concat(panel).DistinctBy(f=>f.Key).OrderBy(f=>f.Priority).Select(f=>f.Key).ToArray();
    }
}
