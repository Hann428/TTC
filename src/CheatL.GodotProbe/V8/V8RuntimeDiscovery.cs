// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe.V8;

internal enum V8ValueKind
{
    Smi = 1,
    HeapNumber = 2,
    Boolean = 3
}

internal sealed record V8DiscoveredField(
    string Name,
    string SourceName,
    string DisplayLabel,
    string Group,
    ulong SlotAddress,
    ulong GuardAddress,
    uint ExpectedGuardU32,
    ulong CageBase,
    uint HeapNumberMapU32,
    V8ValueKind ValueKind,
    ulong HeapNumberAddress,
    double InitialValue,
    bool IsDictionarySlot,
    int PriorityScore,
    ulong SecondGuardAddress = 0,
    uint SecondExpectedGuardU32 = 0,
    uint FalseOddballU32 = 0,
    uint TrueOddballU32 = 0);

internal sealed record V8DiscoveredObject(
    string Identity,
    string Label,
    ulong ObjectAddress,
    ulong CageBase,
    uint ExpectedHeaderGuardU32,
    bool IsDictionary,
    IReadOnlyList<V8DiscoveredField> Fields);

internal sealed record V8DiscoveryResult(
    string ShellKind,
    ulong CageBase,
    uint HeapNumberMapU32,
    int ScannedCageMiB,
    int ScannedDictionaries,
    int ScannedFastObjects,
    int LoadedMetadataLabels,
    IReadOnlyList<V8DiscoveredObject> Objects,
    string Diagnostic = "",
    uint FalseOddballU32 = 0,
    uint TrueOddballU32 = 0);

/// <summary>
/// Pure-external, zero-injection V8 Pointer-Compression (4 GiB Cage) runtime heap discovery for
/// Electron / NW.js / Chromium HTML5 desktop games (Yami RPG Editor, RPG Maker MV/MZ, Construct 3,
/// Phaser, PixiJS, etc.).
/// Supports both:
/// 1) Dictionary-mode JS objects (<c>NameDictionary</c>) with self-calibrating V8 header layout;
/// 2) Fast-mode JS objects (<c>Map -> DescriptorArray</c> + in-object properties).
/// Every discovered slot carries a 4-byte V8 compressed key or Map guard so GC compaction fails closed.
/// </summary>
internal static class V8RuntimeDiscovery
{
    const long MaxScanBytes = 224L * 1024 * 1024;
    const int MaxRegionBytes = 64 * 1024 * 1024;
    const long MaxScanMs = 4_500;
    const uint ReadOnlySpaceCutoff = 0x40000U;
    const int MaxFieldsPerObject = 96;
    const int MaxReturnedObjects = 8;

    static readonly HashSet<string> JsRuntimeNoiseKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "require", "exports", "module", "__filename", "__dirname", "process", "window", "document",
        "navigator", "location", "addEventListener", "removeEventListener", "prototype", "__proto__",
        "constructor", "toString", "valueOf", "hasOwnProperty", "webpackChunk", "__webpack_require__",
        "console", "setTimeout", "setInterval", "requestAnimationFrame", "localStorage", "sessionStorage",
        "Buffer", "globalThis", "WebAssembly", "HTMLCanvasElement", "WebGLRenderingContext"
    };

    static readonly HashSet<string> GameplayEnglishKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "gold", "_gold", "money", "_money", "coin", "coins", "cash", "credits", "gems", "gem",
        "hp", "_hp", "curhp", "currenthp", "health", "curhealth", "currenthealth", "maxhp", "maxhealth",
        "mp", "_mp", "curmp", "mana", "maxmp", "maxmana", "tp", "_tp", "sp", "_sp", "stamina", "energy", "maxstamina", "maxenergy",
        "food", "wood", "stone", "ore", "iron", "metal", "mineral", "coal", "water", "fuel", "supply", "supplies",
        "exp", "_exp", "xp", "level", "_level", "lv", "skillpoints", "talentpoints", "points", "score", "lives",
        "attack", "atk", "defense", "def", "mattack", "mdefense", "speed", "movespeed", "attackspeed",
        "crit", "critical", "dodge", "shield", "armor", "armour", "ammo", "bullets", "stress", "sanity", "torchlight",
        "durable", "durability", "population", "morale", "happiness", "reputation", "playtime", "day", "turn", "wave",
        "_steps", "_battleCount", "_winCount", "_escapeCount", "_saveCount", "_actorId", "_classId"
    };

    static readonly Dictionary<string, string> RpgMakerFieldZh = new(StringComparer.OrdinalIgnoreCase)
    {
        ["_gold"] = "队伍金币",
        ["_hp"] = "当前生命 (HP)",
        ["_mp"] = "当前魔力 (MP)",
        ["_tp"] = "当前战意 (TP)",
        ["_level"] = "角色等级",
        ["_exp"] = "当前经验",
        ["_steps"] = "步数",
        ["_battleCount"] = "战斗次数",
        ["_winCount"] = "胜利次数",
        ["_escapeCount"] = "逃跑次数",
        ["_saveCount"] = "存档次数"
    };

    static readonly string[] PrimaryLiveResourceZhTokens =
    [
        "金钱", "金币", "货币", "资金", "现金", "银币",
        "食物", "粮食", "木材", "木头", "矿石", "石材", "铁矿", "煤炭", "金属", "水晶", "宝石",
        "补给", "人口", "人力", "居民", "劳动力",
        "生命", "血量", "魔力", "法力", "体力", "耐力", "能量", "护盾", "护甲", "弹药",
        "燃料", "燃油", "电量", "氧气", "火把", "理智", "压力", "辐射",
        "抽卡", "刷新次数", "行动点", "技能点", "天赋点", "科技等级", "当前科技经验", "当天时刻", "时间流逝"
    ];

    static readonly string[] DerivedModifierZhTokens =
    [
        "倍率", "系数", "加成", "百分比", "击杀", "下一级", "维护费", "预估", "统计",
        "消耗", "费用", "提示", "反弹", "战斗速度", "召唤", "士兵额外", "建筑额外",
        "额外生命", "额外攻击", "额外防御", "额外射程", "减益", "生产力", "获得金钱", "经验值"
    ];

    static readonly string[] DerivedModifierEnTokens =
    [
        "multiplier", "mult", "factor", "rate", "bonus", "percent", "pct",
        "perkill", "onkill", "nextlevel", "upkeep", "maintenance", "cost", "price", "estimate"
    ];

    static readonly string[] StatNoiseZhTokens =
    [
        "统计", "消耗显示", "预估", "上周", "累计", "历史", "显示", "记录", "图标", "坐标", "宽度", "高度",
        "颜色", "透明度", "音效", "音量", "动画", "帧", "字体", "按钮", "窗口", "菜单", "界面", "调试", "测试", "开关", "提示"
    ];

    static readonly string[] StatNoiseEnTokens =
    [
        "total", "spent", "earned", "gained", "history", "stat", "stats", "preview", "display",
        "shown", "ui", "hud", "width", "height", "color", "alpha", "opacity", "volume", "sound",
        "audio", "frame", "anim", "font", "button", "window", "menu", "debug", "test", "coord", "offset"
    ];

    static readonly string[] GameplaySwitchZhTokens =
    [
        "无敌", "免疫伤害", "免伤", "免费建造", "免费制作", "免费升级", "无限资源", "无限弹药",
        "无限体力", "无限法力", "不消耗", "减耗", "偷工减料", "调试模式", "编辑器启动",
        "作弊", "一击必杀", "秒杀", "秒建", "瞬间研究", "瞬间建造", "开启作弊"
    ];

    static readonly string[] GameplaySwitchEnTokens =
    [
        "godmode", "invincible", "invulnerable", "immortal", "nodamage", "nocost", "freecraft",
        "freebuild", "freeupgrade", "unlimited", "infinite", "cheatmode", "cheatsenabled",
        "debugmode", "sandboxmode", "editormode", "noclip", "onehitkill", "instakill",
        "instantbuild", "instantcraft", "instantresearch", "zerocost"
    ];

    static readonly string[] SwitchNoiseZhTokens =
    [
        "全屏", "窗口", "音量", "音效", "字体", "确认", "提示", "显示", "拖拽", "拖动",
        "加载", "按下", "禁止", "禁用", "界面", "菜单", "语言", "音乐", "震动", "自动保存", "读档"
    ];

    static readonly HashSet<string> EnemyClassHints = new(StringComparer.OrdinalIgnoreCase)
    {
        "enemy", "enemies", "monster", "monsters", "boss", "hostile", "foe", "mob", "creep"
    };

    internal static bool MatchesSource(IMemorySource source)
    {
        if (source is null) return false;
        var info = ChromiumV8Inspector.TryInspect(source.ExecutablePath, source.Modules.Select(m => m.Name));
        return info is { IsNonGameDesktopApp: false };
    }

    internal static V8DiscoveryResult Discover(IMemorySource source, BoundedReader budget)
    {
        var sw = Stopwatch.StartNew();
        var install = ChromiumV8Inspector.TryInspect(source.ExecutablePath, source.Modules.Select(m => m.Name));
        string shellKind = install?.ShellKind ?? "Chromium";
        var varCatalog = ChromiumV8Inspector.LoadProjectVariableCatalog(source.ExecutablePath);

        // 1. Group candidate writable/private memory regions by 4 GiB V8 Pointer Compression Cage alignment.
        var cageRegions = new Dictionary<ulong, List<MemoryRegion>>();
        foreach (var reg in source.Regions())
        {
            if (reg.Address < 0x10000UL || reg.Length < 4096 || reg.Length > MaxRegionBytes) continue;
            ulong cage = reg.Address & 0xFFFFFFFF00000000UL;
            if (cage == 0) continue; // V8 compressed cages on 64-bit Windows are allocated at >= 4 GiB boundaries (or synthetic test cage >= 0x1_0000_0000).
            if (!cageRegions.TryGetValue(cage, out var list))
            {
                list = [];
                cageRegions[cage] = list;
            }
            list.Add(reg);
        }

        if (cageRegions.Count == 0)
        {
            string legacyHint = shellKind.Contains("NW.js", StringComparison.OrdinalIgnoreCase)
                ? "（若为 RPG Maker MV 早期 Chromium 65/无指针压缩版本，请直接使用第 3 页「修改存档」打开 save/*.rpgsave 或使用第 2 页通用变化扫描）"
                : "；请确认已连接渲染进程（--type=renderer）并已进入游戏。";
            return new V8DiscoveryResult(shellKind, 0, 0, 0, 0, 0, varCatalog.Count, [],
                $"Chromium / V8（{shellKind}）未找到 4 GiB 指针压缩堆区{legacyHint}");
        }

        // Score candidate 4 GiB buckets: a real V8 cage has readable ReadOnlySpace at cageBase + 0
        // (even though ReadOnlySpace is PAGE_READONLY and excluded from writable Regions()!).
        var roProbe = new byte[64];
        var orderedCages = cageRegions
            .Select(kv => (
                CageBase: kv.Key,
                Regions: kv.Value,
                HasReadOnlySpace: kv.Value.Any(r => (r.Address - kv.Key) < 0x100000UL) || source.Read(kv.Key, roProbe, roProbe.Length),
                TotalBytes: kv.Value.Sum(r => (long)r.Length)))
            .OrderByDescending(x => x.HasReadOnlySpace ? 1 : 0)
            .ThenByDescending(x => x.TotalBytes)
            .Take(4)
            .ToArray();

        ulong bestCage = 0;
        uint bestHeapNumberMap = 0;
        uint bestFalseOddball = 0;
        uint bestTrueOddball = 0;
        long totalReadBytes = 0;
        int totalDicts = 0;
        int totalFastObjs = 0;
        var scoredObjects = new List<(int Score, V8DiscoveredObject Obj)>();

        foreach (var cageInfo in orderedCages)
        {
            if (sw.ElapsedMilliseconds > MaxScanMs || totalReadBytes >= MaxScanBytes) break;

            // Load committed regions of this 4 GiB cage into an in-memory map for zero-syscall random reads.
            // Also read V8 ReadOnlySpace (first 64 KiB at cageBase) explicitly since it is PAGE_READONLY.
            var cagePages = new List<(ulong BaseAddr, byte[] Data)>(cageInfo.Regions.Count + 1);
            if (!cageInfo.Regions.Any(r => r.Address == cageInfo.CageBase))
            {
                var roBuf = new byte[0x10000];
                if (source.Read(cageInfo.CageBase, roBuf, roBuf.Length))
                    cagePages.Add((cageInfo.CageBase, roBuf));
                else
                {
                    var roSmall = new byte[0x4000];
                    if (source.Read(cageInfo.CageBase, roSmall, roSmall.Length))
                        cagePages.Add((cageInfo.CageBase, roSmall));
                }
            }
            foreach (var reg in cageInfo.Regions)
            {
                if (totalReadBytes + reg.Length > MaxScanBytes || sw.ElapsedMilliseconds > MaxScanMs) break;
                var buf = new byte[reg.Length];
                if (!source.Read(reg.Address, buf, reg.Length)) continue;
                totalReadBytes += reg.Length;
                cagePages.Add((reg.Address, buf));
            }
            if (cagePages.Count == 0) continue;

            var reader = new CageSnapshot(cageInfo.CageBase, cagePages);
            uint heapNumberMap = CalibrateHeapNumberMap(reader);
            var (falseOddball, trueOddball) = CalibrateBooleanOddballs(reader);

            var dictObjs = ScanNameDictionaries(reader, heapNumberMap, falseOddball, trueOddball, varCatalog, ref totalDicts, sw);
            var fastObjs = ScanFastModeObjects(reader, heapNumberMap, falseOddball, trueOddball, varCatalog, ref totalFastObjs, sw);

            if (dictObjs.Count > 0 || fastObjs.Count > 0)
            {
                bestCage = cageInfo.CageBase;
                bestHeapNumberMap = heapNumberMap;
                bestFalseOddball = falseOddball;
                bestTrueOddball = trueOddball;
                scoredObjects.AddRange(dictObjs);
                scoredObjects.AddRange(fastObjs);
                if (scoredObjects.Any(x => x.Score >= 80)) break;
            }
        }

        var winners = scoredObjects
            .OrderByDescending(x => x.Score)
            .Take(MaxReturnedObjects)
            .Select(x => x.Obj)
            .ToList();

        int scannedMiB = (int)Math.Max(1, totalReadBytes / (1024L * 1024L));
        string diag = winners.Count == 0
            ? $"Chromium / V8（{shellKind}）已扫描 {scannedMiB} MiB 堆区（{totalDicts} 张字典），暂未命中活体游戏变量；请确认已载入存档/进入局内后点击「识别 / 重新识别」，或查看第 3 页明文 JSON 存档。"
            : "";

        return new V8DiscoveryResult(shellKind, bestCage, bestHeapNumberMap, scannedMiB, totalDicts, totalFastObjs, varCatalog.Count, winners, diag,
            FalseOddballU32: bestFalseOddball, TrueOddballU32: bestTrueOddball);
    }

    static uint CalibrateHeapNumberMap(CageSnapshot cage)
    {
        // In V8 ReadOnlySpace (low offsets in cage < 0x40000), a Map object has:
        //   +0: meta_map (u32, odd, points to itself or RO MetaMap)
        //   +4: instance_size_in_words (byte) == 3 (12 bytes: 4B map + 8B IEEE754 double)
        //   +5: inobject_properties_start (byte) == 0 or >= 0xA0 (non-JSObject sentinel, e.g. 0xA8)
        // We collect all candidate 12-byte RO Maps and validate them against actual NameDictionary values;
        // if multiple candidates exist, we resolve the exact HeapNumber Map dynamically via live observations.
        var roCandidates = new HashSet<uint>();
        foreach (var (baseAddr, data) in cage.Pages)
        {
            if (baseAddr - cage.CageBase >= ReadOnlySpaceCutoff) continue;
            int limit = Math.Min(data.Length - 16, (int)(ReadOnlySpaceCutoff - (baseAddr - cage.CageBase)));
            for (int off = 0; off <= limit; off += 4)
            {
                uint m0 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off, 4));
                if ((m0 & 1) != 1 || m0 < 0x40 || m0 >= ReadOnlySpaceCutoff) continue;
                byte instSizeWords = data[off + 4];
                if (instSizeWords != 3) continue; // 3 * 4 = 12 bytes
                // Check self/meta-map points back into RO space
                if (!cage.TryReadU32(cage.CageBase + (m0 - 1), out uint metaOfMeta)) continue;
                if ((metaOfMeta & 1) != 1 || metaOfMeta >= ReadOnlySpaceCutoff) continue;
                uint selfComp = (uint)((baseAddr + (ulong)off - cage.CageBase) | 1UL);
                roCandidates.Add(selfComp);
            }
        }
        // Count BOTH total instances and valid clean IEEE754 double instances per 12-byte RO Map.
        // A real V8 HeapNumber Map has ~100% clean finite (zero or normal-exponent) doubles across all its instances,
        // whereas 12-byte pointer structs (FeedbackCell/ConsString/Cell) have tagged pointer pairs whose high u32
        // produces subnormals (< 1e-100) or NaN/Inf on >80% of instances.
        var totalHits = new Dictionary<uint, int>();
        var validDoubleHits = new Dictionary<uint, int>();
        var crispNumericHits = new Dictionary<uint, int>();
        foreach (var (baseAddr, data) in cage.Pages)
        {
            if (baseAddr - cage.CageBase < ReadOnlySpaceCutoff) continue;
            int scanLimit = Math.Min(data.Length - 12, 8 * 1024 * 1024);
            for (int off = 0; off <= scanLimit; off += 4)
            {
                uint m = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off, 4));
                if (!roCandidates.Contains(m)) continue;
                totalHits[m] = totalHits.TryGetValue(m, out int tc) ? tc + 1 : 1;
                double d = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(off + 4, 8));
                if (!double.IsFinite(d)) continue;
                double abs = Math.Abs(d);
                // Reject subnormal/tiny garbage caused by 2 compressed heap pointers (< 1e-30) and huge noise (> 1e15).
                if (abs == 0.0 || (abs >= 1e-12 && abs <= 1e15))
                {
                    validDoubleHits[m] = validDoubleHits.TryGetValue(m, out int vc) ? vc + 1 : 1;
                    if (abs >= 1e-4 && abs <= 1e9)
                        crispNumericHits[m] = crispNumericHits.TryGetValue(m, out int cc) ? cc + 1 : 1;
                }
            }
        }
        uint bestMap = 0;
        double bestScore = 0;
        foreach (var (m, total) in totalHits)
        {
            if (total < 1) continue;
            int valid = validDoubleHits.GetValueOrDefault(m);
            int crisp = crispNumericHits.GetValueOrDefault(m);
            double ratio = (double)valid / total;
            if (ratio < 0.85 || crisp < 1) continue;
            double score = crisp * ratio;
            if (score > bestScore)
            {
                bestScore = score;
                bestMap = m;
            }
        }
        if (bestMap != 0) return bestMap;
        return roCandidates.Count == 1 ? roCandidates.First() : 0U;
    }

    static (uint FalseOddballU32, uint TrueOddballU32) CalibrateBooleanOddballs(CageSnapshot cage)
    {
        // Universal V8 Oddball layout in ReadOnlySpace (< 0x40000):
        //   +0:  map (boolean_map, shared by BOTH false and true)
        //   +4:  to_number_raw (IEEE 754 double: 0.0 for false, 1.0 for true)
        //   +12: to_string (compressed SeqOneByteString: "false" / "true")
        //   +16: to_number (Smi: 0 for false, 2 [=1<<1] for true)
        //   +20: type_of (compressed SeqOneByteString: "boolean")
        var falseByMap = new Dictionary<uint, uint>();
        var trueByMap = new Dictionary<uint, uint>();
        foreach (var (baseAddr, data) in cage.Pages)
        {
            if (baseAddr - cage.CageBase >= ReadOnlySpaceCutoff) continue;
            int limit = Math.Min(data.Length - 28, (int)(ReadOnlySpaceCutoff - (baseAddr - cage.CageBase)));
            for (int off = 0; off <= limit; off += 4)
            {
                uint map = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off, 4));
                if ((map & 1) != 1 || map < 0x40 || map >= ReadOnlySpaceCutoff) continue;
                uint toStrComp = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 12, 4));
                uint typeOfComp = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 20, 4));
                if ((toStrComp & 1) != 1 || toStrComp >= ReadOnlySpaceCutoff) continue;
                if ((typeOfComp & 1) != 1 || typeOfComp >= ReadOnlySpaceCutoff) continue;
                string? typeOf = cage.TryReadV8String(typeOfComp);
                if (!string.Equals(typeOf, "boolean", StringComparison.Ordinal)) continue;
                string? toStr = cage.TryReadV8String(toStrComp);
                double rawNum = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(off + 4, 8));
                uint smiNum = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 16, 4));
                uint selfComp = (uint)((baseAddr + (ulong)off - cage.CageBase) | 1UL);
                if (string.Equals(toStr, "false", StringComparison.Ordinal) && rawNum == 0.0 && smiNum == 0U)
                    falseByMap[map] = selfComp;
                else if (string.Equals(toStr, "true", StringComparison.Ordinal) && rawNum == 1.0 && smiNum == 2U)
                    trueByMap[map] = selfComp;
            }
        }
        foreach (var (map, falseComp) in falseByMap)
        {
            if (trueByMap.TryGetValue(map, out uint trueComp))
                return (falseComp, trueComp);
        }
        return (0U, 0U);
    }

    static bool IsGameplaySwitchKey(string rawKey, string displayName)
    {
        if (SwitchNoiseZhTokens.Any(t => displayName.Contains(t, StringComparison.Ordinal)))
            return false;
        if (GameplaySwitchZhTokens.Any(t => displayName.Contains(t, StringComparison.Ordinal)))
            return true;
        string tok = EngineFieldNames.GameplayToken(rawKey);
        if (tok.Length >= 5 && GameplaySwitchEnTokens.Any(t => tok.Contains(t, StringComparison.Ordinal)))
            return true;
        return false;
    }

    static List<(int Score, V8DiscoveredObject Obj)> ScanNameDictionaries(
        CageSnapshot cage,
        uint heapNumberMap,
        uint falseOddball,
        uint trueOddball,
        Dictionary<string, ChromiumV8VariableMeta> varCatalog,
        ref int dictCount,
        Stopwatch sw)
    {
        var results = new List<(int Score, V8DiscoveredObject Obj)>();
        var seenDictAddrs = new HashSet<ulong>();

        foreach (var (baseAddr, data) in cage.Pages)
        {
            if (sw.ElapsedMilliseconds > MaxScanMs) break;
            if (baseAddr - cage.CageBase < ReadOnlySpaceCutoff && cage.Pages.Count > 1) continue;

            for (int off = 0; off + 44 <= data.Length; off += 4)
            {
                // V8 NameDictionary header layout:
                // +0: map (u32, odd RO map)
                // +4: length (Smi = cap * 3 + prefixCount, prefixCount in 3..8)
                // +8: numElements (Smi)
                // +12: numDeleted (Smi)
                // +16: capacity (Smi, power of 2 in 8..65536)
                uint w0 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off, 4));
                if ((w0 & 1) != 1 || w0 < 0x40 || w0 >= ReadOnlySpaceCutoff) continue;
                uint w1 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 4, 4));
                uint w2 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 8, 4));
                uint w3 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 12, 4));
                uint w4 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 16, 4));
                if (((w1 | w2 | w3 | w4) & 1) != 0) continue;

                int len = (int)(w1 >> 1);
                int numElem = (int)(w2 >> 1);
                int numDel = (int)(w3 >> 1);
                int cap = (int)(w4 >> 1);
                if (cap < 8 || cap > 65536 || (cap & (cap - 1)) != 0) continue;
                if (numElem < 2 || numElem > cap || numDel < 0 || numElem + numDel > cap) continue;
                int prefixCount = len - cap * 3;
                if (prefixCount is < 3 or > 8) continue;

                int entriesStart = off + 8 + prefixCount * 4;
                int dictEnd = entriesStart + cap * 12;
                if (dictEnd > data.Length) continue;

                ulong dictAddr = baseAddr + (ulong)off;
                if (!seenDictAddrs.Add(dictAddr)) continue;
                dictCount++;

                // Sample/parse entries in this NameDictionary
                int catalogMatches = 0;
                int englishGameplayMatches = 0;
                int jsNoiseMatches = 0;
                int nonZeroNumerics = 0;
                string? entityClassHint = null;
                double? entityHealthValue = null;
                double? entitySupplyProvide = null;
                var fields = new List<V8DiscoveredField>();
                var seenKeys = new HashSet<string>(StringComparer.Ordinal);

                for (int i = 0; i < cap; i++)
                {
                    int eoff = entriesStart + i * 12;
                    uint keyComp = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(eoff, 4));
                    if ((keyComp & 1) != 1 || keyComp < 0x1000) continue;
                    uint detSmi = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(eoff + 8, 4));
                    if ((detSmi & 1) != 0) continue;

                    string? keyStr = cage.TryReadV8String(keyComp);
                    if (string.IsNullOrEmpty(keyStr) || keyStr.Length > 64) continue;
                    if (JsRuntimeNoiseKeys.Contains(keyStr))
                    {
                        jsNoiseMatches++;
                        if (jsNoiseMatches >= 2) break;
                        continue;
                    }
                    if (!seenKeys.Add(keyStr)) continue;

                    uint valWord = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(eoff + 4, 4));
                    if (entityClassHint == null && keyStr is ("class" or "type" or "category"))
                    {
                        string? clsVal = cage.TryReadV8String(valWord);
                        if (!string.IsNullOrWhiteSpace(clsVal) && clsVal.Length <= 24)
                            entityClassHint = clsVal.Trim();
                    }

                    bool hasCatalog = varCatalog.TryGetValue(keyStr, out var meta);
                    string display = hasCatalog ? meta!.Name : BuildEnglishDisplayName(keyStr);

                    // Generic V8 Boolean Oddball gameplay switches (zero-write-barrier immortal RO roots).
                    if (falseOddball != 0 && trueOddball != 0 && (valWord == falseOddball || valWord == trueOddball))
                    {
                        if (hasCatalog) catalogMatches++;
                        if (IsGameplaySwitchKey(keyStr, display))
                        {
                            ulong keySlotAddrB = baseAddr + (ulong)eoff;
                            fields.Add(new V8DiscoveredField(
                                Name: $"v8.var.{SanitizeFieldSegment(keyStr)}",
                                SourceName: hasCatalog ? meta!.Name : keyStr,
                                DisplayLabel: display,
                                Group: "其它已识别",
                                SlotAddress: keySlotAddrB + 4UL,
                                GuardAddress: keySlotAddrB,
                                ExpectedGuardU32: keyComp,
                                CageBase: cage.CageBase,
                                HeapNumberMapU32: heapNumberMap,
                                ValueKind: V8ValueKind.Boolean,
                                HeapNumberAddress: 0,
                                InitialValue: valWord == trueOddball ? 1.0 : 0.0,
                                IsDictionarySlot: true,
                                PriorityScore: 142,
                                FalseOddballU32: falseOddball,
                                TrueOddballU32: trueOddball));
                        }
                        continue;
                    }

                    if (!TryDecodeNumericSlot(cage, heapNumberMap, valWord, out V8ValueKind kind, out double numVal, out ulong hnAddr))
                        continue;
                    if (!double.IsFinite(numVal) || Math.Abs(numVal) > 1e14) continue;

                    bool isEngGameplay = !hasCatalog && IsEnglishGameplayKey(keyStr);
                    if (hasCatalog) catalogMatches++;
                    else if (isEngGameplay) englishGameplayMatches++;
                    if (numVal != 0) nonZeroNumerics++;

                    if (keyStr.Equals("health", StringComparison.OrdinalIgnoreCase)
                        || keyStr.Equals("hp", StringComparison.OrdinalIgnoreCase)
                        || display == "生命值")
                        entityHealthValue = numVal;
                    if (keyStr.Equals("supplyMax", StringComparison.OrdinalIgnoreCase)
                        || display == "提供补给")
                        entitySupplyProvide = numVal;

                    var (group, prio) = ClassifyField(keyStr, display, meta?.Category ?? "", numVal, hasCatalog, isEngGameplay);
                    ulong keySlotAddr = baseAddr + (ulong)eoff;
                    ulong valSlotAddr = keySlotAddr + 4UL;
                    string safeKey = SanitizeFieldSegment(keyStr);
                    string fieldName = $"v8.var.{safeKey}";

                    fields.Add(new V8DiscoveredField(
                        Name: fieldName,
                        SourceName: hasCatalog ? meta!.Name : keyStr,
                        DisplayLabel: display,
                        Group: group,
                        SlotAddress: valSlotAddr,
                        GuardAddress: keySlotAddr,
                        ExpectedGuardU32: keyComp,
                        CageBase: cage.CageBase,
                        HeapNumberMapU32: heapNumberMap,
                        ValueKind: kind,
                        HeapNumberAddress: hnAddr,
                        InitialValue: numVal,
                        IsDictionarySlot: true,
                        PriorityScore: prio));
                }

                if (jsNoiseMatches >= 2 || fields.Count < 2) continue;
                // Skip dead/destroyed or hostile/enemy actor entity dictionaries.
                if (catalogMatches < 60 && (entityHealthValue is <= 0 || IsEnemyClassHint(entityClassHint))) continue;

                int dictScore = ScoreV8Entity(catalogMatches, englishGameplayMatches, nonZeroNumerics,
                    entityClassHint, entityHealthValue, entitySupplyProvide);
                // Require genuine gameplay signal (either >= 2 catalog variable matches OR >= 2 gameplay English keys).
                if (catalogMatches < 2 && englishGameplayMatches < 2) continue;

                var trimmed = fields
                    .OrderByDescending(f => f.PriorityScore)
                    .ThenBy(f => f.DisplayLabel, StringComparer.OrdinalIgnoreCase)
                    .Take(MaxFieldsPerObject)
                    .ToList();

                string label = FormatV8EntityLabel(catalogMatches, fields.Count, entityClassHint, entityHealthValue, entitySupplyProvide, isFastMode: false);

                results.Add((dictScore, new V8DiscoveredObject(
                    Identity: $"v8:dict:0x{dictAddr:X}",
                    Label: label,
                    ObjectAddress: dictAddr,
                    CageBase: cage.CageBase,
                    ExpectedHeaderGuardU32: w0,
                    IsDictionary: true,
                    Fields: trimmed)));

                // Skip past this dictionary body
                off = dictEnd - 4;
            }
        }

        return results;
    }

    static bool IsEnemyClassHint(string? classHint) =>
        !string.IsNullOrWhiteSpace(classHint) && EnemyClassHints.Contains(classHint.Trim());

    static int ScoreV8Entity(
        int catalogMatches,
        int englishGameplayMatches,
        int nonZeroNumerics,
        string? entityClassHint,
        double? entityHealthValue,
        double? entitySupplyProvide)
    {
        int score = catalogMatches * 10 + englishGameplayMatches * 12 + Math.Min(nonZeroNumerics, 40);
        if (entitySupplyProvide is > 0)
            score += 120 + (int)Math.Min(entitySupplyProvide.Value * 3.0, 90.0);
        if (string.Equals(entityClassHint, "build", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entityClassHint, "building", StringComparison.OrdinalIgnoreCase))
            score += 35;
        if (entityHealthValue is > 0 && catalogMatches < 60)
            score += (int)Math.Min(Math.Log10(entityHealthValue.Value + 1.0) * 18.0, 60.0);
        return score;
    }

    static string FormatV8EntityLabel(
        int catalogMatches,
        int fieldCount,
        string? entityClassHint,
        double? entityHealthValue,
        double? entitySupplyProvide,
        bool isFastMode)
    {
        if (catalogMatches >= 60)
            return $"V8 全局变量表（{fieldCount} 项数值 · 命中 {catalogMatches} 项官方变量名）";
        if (catalogMatches >= 2)
        {
            string roleName = entityClassHint?.ToLowerInvariant() switch
            {
                "build" or "building" => "V8 建筑实体",
                "unit" or "soldier" or "hero" => "V8 单位实体",
                _ => "V8 活体实体"
            };
            var summaryParts = new List<string>(2);
            if (entitySupplyProvide is > 0) summaryParts.Add($"提供补给 {entitySupplyProvide:G6}");
            if (entityHealthValue is > 0) summaryParts.Add($"生命 {entityHealthValue:G6}");
            return summaryParts.Count > 0
                ? $"{roleName}（{string.Join(" · ", summaryParts)}）"
                : $"{roleName}（{fieldCount} 项属性）";
        }
        return isFastMode ? $"V8 活体对象（{fieldCount} 项属性）" : $"V8 活体状态字典（{fieldCount} 项数值）";
    }

    static List<(int Score, V8DiscoveredObject Obj)> ScanFastModeObjects(
        CageSnapshot cage,
        uint heapNumberMap,
        uint falseOddball,
        uint trueOddball,
        Dictionary<string, ChromiumV8VariableMeta> varCatalog,
        ref int fastObjCount,
        Stopwatch sw)
    {
        // Universal V8 Fast-mode JSObject scanner (V8 8..13 Pointer Compression):
        // Covers Yami RPG Editor live actors/buildings, RPG Maker MV/MZ $gameParty/$gameActor, Construct 3, Phaser.
        // Auto-detects PropertyDetails shift (>>19 in V8 10..13 vs >>10 in V8 8..9), supports NativeContext meta_maps
        // outside ReadOnlySpace, validates JSObject raw_properties/elements to eliminate Map+20 false positives,
        // and reads BOTH in-object properties AND out-of-object PropertyArray slots (with dual GC guards).
        var results = new List<(int Score, V8DiscoveredObject Obj)>();
        var gameplayDescriptors = new Dictionary<uint, (int NumDesc, List<(int DescIndex, string Key, int FieldIndex)> Props)>();
        var descriptorArrayMaps = new HashSet<uint>();

        foreach (var (baseAddr, data) in cage.Pages)
        {
            if (sw.ElapsedMilliseconds > MaxScanMs) break;
            if (baseAddr - cage.CageBase < ReadOnlySpaceCutoff && cage.Pages.Count > 1) continue;

            for (int off = 0; off + 40 <= data.Length; off += 4)
            {
                // DescriptorArray layout (V8 8..13):
                // +0: map (u32, odd RO map)
                // +4: number_of_all_descriptors (u16), number_of_descriptors (u16)
                // +8: raw_number_of_marked_descriptors (u16) + filler (u16) OR enum_cache (u32)
                // Entries start at +16 (V8 10+) or +12 (V8 8..9): each 12 bytes = [key_cptr, details_smi, value_cptr]
                uint m = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off, 4));
                if ((m & 1) != 1 || m < 0x40 || m >= ReadOnlySpaceCutoff) continue;
                ushort numAll = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(off + 4, 2));
                ushort numDesc = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(off + 6, 2));
                if (numDesc < 2 || numDesc > 512 || numAll < numDesc || numAll > 1024) continue;

                foreach (int startDelta in new[] { 16, 12 })
                {
                    int endOff = off + startDelta + numDesc * 12;
                    if (endOff > data.Length) continue;

                    int engHits = 0;
                    int catHits = 0;
                    int validEntries = 0;
                    int noiseHits = 0;
                    bool hasHighFieldIndexBits = false;
                    var rawProps = new List<(int DescIndex, string Key, uint Details)>();

                    for (int i = 0; i < numDesc; i++)
                    {
                        int eoff = off + startDelta + i * 12;
                        uint keyComp = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(eoff, 4));
                        uint detSmi = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(eoff + 4, 4));
                        // Every DescriptorArray entry has a tagged key pointer (odd) and a Smi details word (even).
                        if ((keyComp & 1) != 1 || keyComp < 0x40 || (detSmi & 1) != 0)
                        {
                            validEntries = 0;
                            break;
                        }
                        validEntries++;

                        // Skip Symbols / ConsStrings / non-ASCII keys cleanly without discarding the whole DescriptorArray.
                        string? ks = cage.TryReadV8String(keyComp);
                        if (string.IsNullOrEmpty(ks) || ks.Length > 48) continue;
                        if (JsRuntimeNoiseKeys.Contains(ks)) { noiseHits++; break; }

                        uint details = detSmi >> 1;
                        // V8 PropertyDetails: bit 0 = Kind (0=Data, 1=Accessor), bit 1 = Constness (0=Mutable, 1=Const),
                        // bit 5 = Location (0=Field, 1=Descriptor). Allow both Mutable and Const data fields!
                        bool isDataField = (details & 0x21U) == 0U;
                        if (isDataField)
                        {
                            if (((details >> 19) & 0x3FFU) > 0) hasHighFieldIndexBits = true;
                            rawProps.Add((i, ks, details));
                            if (varCatalog.ContainsKey(ks)) catHits++;
                            else if (IsEnglishGameplayKey(ks)) engHits++;
                        }
                    }

                    if (noiseHits == 0 && validEntries == numDesc && (engHits >= 2 || catHits >= 2) && rawProps.Count >= 2)
                    {
                        int fieldIdxShift = hasHighFieldIndexBits ? 19 : 10;
                        var props = new List<(int DescIndex, string Key, int FieldIndex)>(rawProps.Count);
                        foreach (var (dIdx, ks, det) in rawProps)
                        {
                            int fieldIdx = (int)((det >> fieldIdxShift) & 0x3FFU);
                            if (fieldIdx < 256) props.Add((dIdx, ks, fieldIdx));
                        }
                        if (props.Count >= 2)
                        {
                            uint descComp = (uint)((baseAddr + (ulong)off - cage.CageBase) | 1UL);
                            gameplayDescriptors[descComp] = (numDesc, props);
                            descriptorArrayMaps.Add(m);
                            off = endOff - 4;
                            break;
                        }
                    }
                }
            }
        }

        if (gameplayDescriptors.Count == 0) return results;

        // Locate Map objects referencing any gameplay DescriptorArray (V8 Map is 40 bytes, descriptors at +24/+28/+32).
        // Note: In V8 10+, user JSObject Maps carry a NativeContext meta_map in OldSpace (>= 0x40000) whose own
        // instance_size_in_words (+4) == 10 (40 bytes). Accept both RO MetaMap and validated NativeContext meta_maps!
        var targetMaps = new Dictionary<uint, (int InObjectStartWords, int InstanceSizeWords, int OwnDesc, List<(int DescIndex, string Key, int FieldIndex)> Props)>();
        foreach (var (baseAddr, data) in cage.Pages)
        {
            if (sw.ElapsedMilliseconds > MaxScanMs) break;
            for (int off = 0; off + 40 <= data.Length; off += 4)
            {
                uint meta = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off, 4));
                if ((meta & 1) != 1 || meta < 0x40) continue;
                byte instWords = data[off + 4];
                byte inObjStartWords = data[off + 5];
                if (instWords < 4 || instWords > 255 || inObjStartWords < 3 || inObjStartWords > instWords) continue;

                for (int dOff = 24; dOff <= 32; dOff += 4)
                {
                    uint dComp = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + dOff, 4));
                    if (!gameplayDescriptors.TryGetValue(dComp, out var dInfo)) continue;

                    // Validate meta_map: either directly in RO space, or an OldSpace meta_map with Map size == 10 words (40B).
                    if (meta >= ReadOnlySpaceCutoff)
                    {
                        if (!cage.TryReadU32(cage.CageBase + (meta - 1UL) + 4UL, out uint metaSizeWord)
                            || (metaSizeWord & 0xFFU) != 10U)
                            break;
                    }

                    uint bf3 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 12, 4));
                    int bf3Own = (int)((bf3 >> 10) & 0x3FFU);
                    int ownDesc = bf3Own > 0 && bf3Own <= dInfo.NumDesc ? bf3Own : dInfo.NumDesc;

                    uint mapComp = (uint)((baseAddr + (ulong)off - cage.CageBase) | 1UL);
                    targetMaps[mapComp] = (inObjStartWords, instWords, ownDesc, dInfo.Props);
                    break;
                }
            }
        }

        if (targetMaps.Count == 0) return results;

        // Scan cage for live JSObject instances with any matching Map!
        var seenObj = new HashSet<ulong>();
        foreach (var (baseAddr, data) in cage.Pages)
        {
            if (sw.ElapsedMilliseconds > MaxScanMs) break;
            if (baseAddr - cage.CageBase < ReadOnlySpaceCutoff && cage.Pages.Count > 1) continue;

            for (int off = 0; off + 16 <= data.Length; off += 4)
            {
                uint mapComp = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off, 4));
                if (!targetMaps.TryGetValue(mapComp, out var info)) continue;
                int objBytes = info.InstanceSizeWords * 4;
                if (off + objBytes > data.Length) continue;

                // Validate JSObject header slots (+4 raw_properties_or_hash, +8 elements) to reject Map+20 lookalikes.
                uint rawProps = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 4, 4));
                uint elems = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 8, 4));
                if ((rawProps & 1) == 1)
                {
                    if (rawProps < 0x40 || gameplayDescriptors.ContainsKey(rawProps)) continue;
                    if (!cage.TryReadU32(cage.CageBase + (rawProps - 1UL), out uint propsMap)
                        || (propsMap & 1) != 1 || propsMap >= ReadOnlySpaceCutoff
                        || descriptorArrayMaps.Contains(propsMap))
                        continue;
                }
                if ((elems & 1) == 1)
                {
                    if (elems < 0x40) continue;
                    if (!cage.TryReadU32(cage.CageBase + (elems - 1UL), out uint elemsMap)
                        || (elemsMap & 1) != 1 || elemsMap >= ReadOnlySpaceCutoff)
                        continue;
                }

                ulong objAddr = baseAddr + (ulong)off;
                if (!seenObj.Add(objAddr)) continue;
                int inObjCount = info.InstanceSizeWords - info.InObjectStartWords;

                // Resolve out-of-object PropertyArray if present (V8 layout: +0 map, +4 length_and_hash Smi, +8 slots[]).
                ulong propArrVa = 0;
                int propArrLen = 0;
                if ((rawProps & 1) == 1 && rawProps >= ReadOnlySpaceCutoff)
                {
                    ulong candidateVa = cage.CageBase + (rawProps - 1UL);
                    if (cage.TryReadU32(candidateVa + 4UL, out uint lhSmi) && (lhSmi & 1) == 0)
                    {
                        int pLen = (int)((lhSmi >> 1) & 0x3FFU);
                        if (pLen > 0 && pLen <= 512)
                        {
                            propArrVa = candidateVa;
                            propArrLen = pLen;
                        }
                    }
                }

                var fields = new List<V8DiscoveredField>();
                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                int nonZero = 0;
                int engMatches = 0;
                int catMatches = 0;
                string? entityClassHint = null;
                double? entityHealthValue = null;
                double? entitySupplyProvide = null;

                foreach (var (descIdx, key, fieldIdx) in info.Props)
                {
                    if (descIdx >= info.OwnDesc) continue;
                    if (!seenKeys.Add(key)) continue;

                    ulong slotAddr;
                    ulong secondGuardAddr = 0;
                    uint secondExpectedGuard = 0;
                    uint valWord;

                    if (fieldIdx < inObjCount)
                    {
                        int propOff = (info.InObjectStartWords + fieldIdx) * 4;
                        if (off + propOff + 4 > data.Length) continue;
                        slotAddr = objAddr + (ulong)propOff;
                        valWord = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + propOff, 4));
                    }
                    else
                    {
                        int outIdx = fieldIdx - inObjCount;
                        if (propArrVa == 0 || outIdx < 0 || outIdx >= propArrLen) continue;
                        slotAddr = propArrVa + 8UL + (ulong)(outIdx * 4);
                        if (!cage.TryReadU32(slotAddr, out valWord)) continue;
                        secondGuardAddr = objAddr + 4UL;
                        secondExpectedGuard = rawProps;
                    }

                    if (entityClassHint == null && key is ("class" or "type" or "category"))
                    {
                        string? clsVal = cage.TryReadV8String(valWord);
                        if (!string.IsNullOrWhiteSpace(clsVal) && clsVal.Length <= 24)
                            entityClassHint = clsVal.Trim();
                    }

                    bool hasCat = varCatalog.TryGetValue(key, out var meta);
                    string display = hasCat ? meta!.Name : BuildEnglishDisplayName(key);

                    if (falseOddball != 0 && trueOddball != 0 && (valWord == falseOddball || valWord == trueOddball))
                    {
                        if (hasCat) catMatches++;
                        if (IsGameplaySwitchKey(key, display))
                        {
                            fields.Add(new V8DiscoveredField(
                                Name: $"v8.obj.{SanitizeFieldSegment(key)}",
                                SourceName: hasCat ? meta!.Name : key,
                                DisplayLabel: display,
                                Group: "其它已识别",
                                SlotAddress: slotAddr,
                                GuardAddress: objAddr,
                                ExpectedGuardU32: mapComp,
                                CageBase: cage.CageBase,
                                HeapNumberMapU32: heapNumberMap,
                                ValueKind: V8ValueKind.Boolean,
                                HeapNumberAddress: 0,
                                InitialValue: valWord == trueOddball ? 1.0 : 0.0,
                                IsDictionarySlot: false,
                                PriorityScore: 142,
                                SecondGuardAddress: secondGuardAddr,
                                SecondExpectedGuardU32: secondExpectedGuard,
                                FalseOddballU32: falseOddball,
                                TrueOddballU32: trueOddball));
                        }
                        continue;
                    }

                    if (!TryDecodeNumericSlot(cage, heapNumberMap, valWord, out V8ValueKind kind, out double numVal, out ulong hnAddr))
                        continue;
                    if (!double.IsFinite(numVal) || Math.Abs(numVal) > 1e14) continue;
                    if (numVal != 0) nonZero++;

                    bool isEng = !hasCat && IsEnglishGameplayKey(key);
                    if (hasCat) catMatches++;
                    else if (isEng) engMatches++;

                    if (key.Equals("health", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("hp", StringComparison.OrdinalIgnoreCase)
                        || display == "生命值")
                        entityHealthValue = numVal;
                    if (key.Equals("supplyMax", StringComparison.OrdinalIgnoreCase)
                        || display == "提供补给")
                        entitySupplyProvide = numVal;

                    var (group, prio) = ClassifyField(key, display, meta?.Category ?? "", numVal, hasCat, isEng);

                    fields.Add(new V8DiscoveredField(
                        Name: $"v8.obj.{SanitizeFieldSegment(key)}",
                        SourceName: hasCat ? meta!.Name : key,
                        DisplayLabel: display,
                        Group: group,
                        SlotAddress: slotAddr,
                        GuardAddress: objAddr,
                        ExpectedGuardU32: mapComp,
                        CageBase: cage.CageBase,
                        HeapNumberMapU32: heapNumberMap,
                        ValueKind: kind,
                        HeapNumberAddress: hnAddr,
                        InitialValue: numVal,
                        IsDictionarySlot: false,
                        PriorityScore: prio,
                        SecondGuardAddress: secondGuardAddr,
                        SecondExpectedGuardU32: secondExpectedGuard));
                }

                if (fields.Count < 2 || (engMatches < 2 && catMatches < 2) || nonZero < 1) continue;
                if (catMatches < 60 && (entityHealthValue is <= 0 || IsEnemyClassHint(entityClassHint))) continue;

                fastObjCount++;
                int score = ScoreV8Entity(catMatches, engMatches, nonZero, entityClassHint, entityHealthValue, entitySupplyProvide);
                string label = FormatV8EntityLabel(catMatches, fields.Count, entityClassHint, entityHealthValue, entitySupplyProvide, isFastMode: true);
                results.Add((score, new V8DiscoveredObject(
                    Identity: $"v8:obj:0x{objAddr:X}",
                    Label: label,
                    ObjectAddress: objAddr,
                    CageBase: cage.CageBase,
                    ExpectedHeaderGuardU32: mapComp,
                    IsDictionary: false,
                    Fields: fields.OrderByDescending(f => f.PriorityScore).ThenBy(f => f.DisplayLabel, StringComparer.OrdinalIgnoreCase).Take(MaxFieldsPerObject).ToList())));
            }
        }

        return results;
    }

    internal static bool TryDecodeNumericSlot(
        CageSnapshot cage,
        uint heapNumberMap,
        uint valWord,
        out V8ValueKind kind,
        out double value,
        out ulong heapNumberAddr)
    {
        heapNumberAddr = 0;
        if ((valWord & 1) == 0)
        {
            kind = V8ValueKind.Smi;
            value = unchecked((int)valWord) >> 1;
            return true;
        }

        kind = V8ValueKind.HeapNumber;
        value = 0;
        if (valWord < 0x100) return false;
        ulong hnVa = cage.CageBase + (valWord - 1UL);
        if (!cage.TryReadBytes(hnVa, 12, out var hnBytes)) return false;
        uint mapU32 = BinaryPrimitives.ReadUInt32LittleEndian(hnBytes.AsSpan(0, 4));
        if (heapNumberMap != 0)
        {
            if (mapU32 != heapNumberMap) return false;
        }
        else
        {
            // Fallback verification when HeapNumberMap couldn't be uniquely calibrated:
            // require map to reside in ReadOnlySpace with instance_size == 12 bytes.
            if ((mapU32 & 1) != 1 || mapU32 >= ReadOnlySpaceCutoff) return false;
            if (!cage.TryReadBytes(cage.CageBase + (mapU32 - 1UL), 8, out var mapHdr) || mapHdr[4] != 3)
                return false;
        }

        double d = BinaryPrimitives.ReadDoubleLittleEndian(hnBytes.AsSpan(4, 8));
        if (!double.IsFinite(d)) return false;
        value = d;
        heapNumberAddr = hnVa;
        return true;
    }

    static bool IsEnglishGameplayKey(string key)
    {
        if (GameplayEnglishKeys.Contains(key)) return true;
        string tok = EngineFieldNames.GameplayToken(key);
        return tok.Length >= 2 && GameplayEnglishKeys.Contains(tok);
    }

    static string BuildEnglishDisplayName(string key)
    {
        if (RpgMakerFieldZh.TryGetValue(key, out string? rmZh))
            return rmZh;
        var attr = new EngineAttribute($"v8.{key}", "0", "Int32", SourceName: key);
        string title = TrainerCatalog.ChineseTitle(attr);
        if (!title.Contains("待译", StringComparison.Ordinal))
            return title.StartsWith("推测：", StringComparison.Ordinal) ? title["推测：".Length..] : title;
        return key;
    }

    static (string Group, int Score) ClassifyField(
        string rawKey, string displayName, string category, double val, bool hasCatalog, bool isEngGameplay)
    {
        int score = hasCatalog ? 40 : (isEngGameplay ? 35 : 5);
        string lowKey = rawKey.ToLowerInvariant();

        bool isNoise = StatNoiseZhTokens.Any(t => displayName.Contains(t, StringComparison.Ordinal))
            || StatNoiseEnTokens.Any(t => lowKey.Contains(t, StringComparison.Ordinal));
        bool isEnemyOrDifficulty = displayName.Contains("敌人", StringComparison.Ordinal)
            || displayName.Contains("敌方", StringComparison.Ordinal)
            || displayName.Contains("怪物", StringComparison.Ordinal)
            || displayName.Contains("无尽强度", StringComparison.Ordinal)
            || displayName.Contains("无尽进阶", StringComparison.Ordinal)
            || lowKey.Contains("enemy", StringComparison.Ordinal)
            || lowKey.Contains("monster", StringComparison.Ordinal)
            || lowKey.Contains("boss", StringComparison.Ordinal);

        bool isCurrentXp = displayName.Contains("当前科技经验", StringComparison.Ordinal)
            || displayName.Contains("当前经验", StringComparison.Ordinal);
        bool isDerivedModifier = !isCurrentXp
            && (DerivedModifierZhTokens.Any(t => displayName.Contains(t, StringComparison.Ordinal))
                || DerivedModifierEnTokens.Any(t => lowKey.Contains(t, StringComparison.Ordinal)));

        bool isPrimaryStockZh = !isDerivedModifier
            && PrimaryLiveResourceZhTokens.Any(t => displayName.Contains(t, StringComparison.Ordinal));
        bool isExactHudStock = !isDerivedModifier
            && (displayName.EndsWith("数量", StringComparison.Ordinal)
                || displayName.Contains("数量（", StringComparison.Ordinal)
                || displayName.Contains("剩余可使用", StringComparison.Ordinal)
                || displayName.Contains("剩余空闲", StringComparison.Ordinal)
                || displayName.EndsWith("补给上限", StringComparison.Ordinal)
                || displayName.EndsWith("人口上限", StringComparison.Ordinal)
                || displayName.EndsWith("提供补给", StringComparison.Ordinal)
                || displayName is "生命值" or "最大生命值" or "金钱" or "金币" or "食物" or "木材" or "矿石" or "抽卡数" or "科技等级" or "当前科技经验值");
        bool isCoreCategory = category.Contains("资源", StringComparison.Ordinal)
            || category.Contains("常用", StringComparison.Ordinal)
            || category.Contains("角色", StringComparison.Ordinal);

        if (isNoise || isEnemyOrDifficulty)
        {
            score -= isEnemyOrDifficulty ? 28 : 38;
        }
        else if (isDerivedModifier)
        {
            // Keep multipliers, per-kill gains, next-level thresholds, upkeep & unit buffs cleanly editable in 主要
            // so primary HUD stocks & vitals always occupy the top of 核心状态.
            score += (val != 0 ? 18 : 4);
        }
        else
        {
            if (isPrimaryStockZh) score += 52;
            if (isExactHudStock) score += 32;
            if (isEngGameplay) score += 42;
            if (isCoreCategory) score += 12;
            if (val > 0 && val < 1_000_000_000) score += 20;
            else if (val == 0 && !isExactHudStock) score -= 12;
        }

        bool enterCore = !isNoise && !isEnemyOrDifficulty && !isDerivedModifier
            && (val != 0 || isExactHudStock)
            && (score >= 105 || (isEngGameplay && val != 0));
        string group = enterCore ? "核心状态"
            : (!isNoise && !isEnemyOrDifficulty && score >= 42) ? "主要" : "次要";
        return (group, score);
    }

    static string SanitizeFieldSegment(string key)
    {
        var sb = new StringBuilder(key.Length);
        foreach (char c in key)
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        return sb.Length > 0 ? sb.ToString() : "field";
    }

    internal sealed class CageSnapshot
    {
        readonly ulong cageBase;
        readonly List<(ulong BaseAddr, ulong EndAddr, byte[] Data)> pages;
        readonly Dictionary<uint, string?> stringCache = [];

        public ulong CageBase => cageBase;
        public IReadOnlyList<(ulong BaseAddr, byte[] Data)> Pages { get; }

        public CageSnapshot(ulong cageBase, List<(ulong BaseAddr, byte[] Data)> rawPages)
        {
            this.cageBase = cageBase;
            Pages = rawPages;
            pages = rawPages
                .Select(p => (p.BaseAddr, p.BaseAddr + (ulong)p.Data.Length, p.Data))
                .OrderBy(p => p.BaseAddr)
                .ToList();
        }

        public bool TryReadBytes(ulong va, int count, out byte[] slice)
        {
            int lo = 0, hi = pages.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                var p = pages[mid];
                if (va < p.BaseAddr) hi = mid - 1;
                else if (va >= p.EndAddr) lo = mid + 1;
                else
                {
                    int off = (int)(va - p.BaseAddr);
                    if (off + count <= p.Data.Length)
                    {
                        slice = new byte[count];
                        Buffer.BlockCopy(p.Data, off, slice, 0, count);
                        return true;
                    }
                    slice = [];
                    return false;
                }
            }
            slice = [];
            return false;
        }

        public bool TryReadU32(ulong va, out uint value)
        {
            int lo = 0, hi = pages.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                var p = pages[mid];
                if (va < p.BaseAddr) hi = mid - 1;
                else if (va >= p.EndAddr) lo = mid + 1;
                else
                {
                    int off = (int)(va - p.BaseAddr);
                    if (off + 4 <= p.Data.Length)
                    {
                        value = BinaryPrimitives.ReadUInt32LittleEndian(p.Data.AsSpan(off, 4));
                        return true;
                    }
                    value = 0;
                    return false;
                }
            }
            value = 0;
            return false;
        }

        public string? TryReadV8String(uint compPtr)
        {
            if (stringCache.TryGetValue(compPtr, out var cached)) return cached;
            string? parsed = ReadV8StringCore(compPtr);
            stringCache[compPtr] = parsed;
            return parsed;
        }

        string? ReadV8StringCore(uint compPtr)
        {
            if ((compPtr & 1) != 1 || compPtr < 0x100) return null;
            ulong va = cageBase + (compPtr - 1UL);
            if (!TryReadBytes(va, 12, out var hdr)) return null;
            uint strMap = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0, 4));
            if ((strMap & 1) != 1 || strMap >= ReadOnlySpaceCutoff) return null;
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(8, 4));
            if (len == 0 || len > 64) return null;

            // Try SeqOneByteString (ASCII / Latin-1) first
            if (!TryReadBytes(va + 12UL, (int)len, out var raw)) return null;
            bool allAsciiPrintable = true;
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] < 0x20 || raw[i] >= 0x7F) { allAsciiPrintable = false; break; }
            }
            if (allAsciiPrintable)
                return Encoding.ASCII.GetString(raw);

            // Try SeqTwoByteString (UTF-16LE, e.g. CJK property keys)
            if (len <= 32 && TryReadBytes(va + 12UL, (int)(len * 2), out var raw16))
            {
                string s = Encoding.Unicode.GetString(raw16);
                bool valid = true;
                foreach (char c in s)
                {
                    if (char.IsControl(c) || char.IsSurrogate(c)) { valid = false; break; }
                }
                if (valid && s.Length > 0) return s;
            }
            return null;
        }
    }
}
