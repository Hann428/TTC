namespace CheatL.Desktop;

/// <summary>
/// Read-only, declarative catalog of ALL games actually live-tested with TTC (compiled from project test receipts).
/// Pure UI presentation metadata — NEVER drives runtime engine dispatch or game-specific probing.
/// </summary>
internal sealed record TestedGameEntry(
    string Id,
    string NameZh,
    string NameEn,
    string EngineDisplay,
    string EngineFamilyKey,
    string GenreKey,
    string StatusKey,
    string BuildTag,
    string SummaryZh,
    string SummaryEn,
    string SearchAliases = "",
    string? ReleaseUrl = null,
    string? DirectDownloadUrl = null);

internal readonly record struct TestedGamesStats(
    int Total,
    int AdaptiveTotal,
    int Passed,
    int Partial,
    int Failed,
    int Standalone,
    double AdaptivePassRatePercent,
    double AdaptiveCoveragePercent);

internal static class TestedGamesCatalog
{
    public const string PhantomBladeZeroReleaseUrl = "https://github.com/Hann428/TTC/releases/tag/v1.0.0";
    public const string PhantomBladeZeroExeUrl = "https://github.com/Hann428/TTC/releases/download/v1.0.0/CheatL.PhantomBladeZero.exe";
    public const string EnshroudedReleaseUrl = "https://github.com/Hann428/TTC/releases/tag/enshrouded-v0.6.4";
    public const string EnshroudedExeUrl = "https://github.com/Hann428/TTC/releases/download/enshrouded-v0.6.4/Enshrouded.Trainer.v0.6.4.exe";

    public static readonly IReadOnlyList<TestedGameEntry> All =
    [
        // === Group A: Universal Adaptive TTC Live-Tested Commercial / Classic PC Games (48) ===
        new("border-pioneer", "边境开拓者", "Border Pioneer", "Chromium / V8 (Electron · 指针压缩)", "v8", "strategy", "passed", "b372–b377",
            "零注入外部 V8 4 GiB 指针压缩笼首款通过：自动穿透渲染子进程 + NameDictionary/Fast-mode/PropertyArray 与只读空间布尔开关反射 + HUD 提示词译名对齐；金钱/食物/木材/矿石实机直改零回弹、锁空闲居民可破上限建造，并直出主城源头与 4 个内置开关",
            "First zero-injection external Chromium/Electron V8 pointer-compression pass: auto renderer redirect, NameDictionary/Fast-mode/PropertyArray & ReadOnlySpace boolean switches, HUD tooltip alignment; gold/food/wood/ore live edits & resident-cap bypass verified",
            "border pioneer 边境开拓者 electron chromium v8 策略 建造 塔防 卡牌 金钱 食物 木材 居民 补给"),
        new("darkest-dungeon", "暗黑地牢", "Darkest Dungeon", "原生 64 位 C++ (MSVC RTTI)", "native", "roguelike", "passed", "b370–b371",
            "x64 C++ 序列化通用反演（106 组/639 字段）+ 多实例权威战斗血量共识（剔除 HUD 孪生镜像）+ 压力/火把/钱包/嵌套背包与 DSON 存档，实机锁血与改值全部通过",
            "Generic x64 C++ serializer inversion (106 structs/639 fields), authoritative combat HP consensus (rejecting HUD twins), stress/torchlight/wallet/inventory & DSON saves verified live",
            "darkest dungeon 暗黑地牢 原生 c++ 回合 肉鸽 压力 火把 存档 dson"),
        new("stardew-valley", "星露谷物语", "Stardew Valley", "MonoGame / .NET 6", "godot", "sim", "passed", "b368–b369",
            "零注入 ClrMD 托管包装器（NetInt/NetFloat/NetIntDelta/NetRef）自动拆包 + 兄弟镜像同步写回 + 背包道具汉化，实机生命/体力/金币与 11 组背包道具修改通过",
            "Zero-injection ClrMD wrapper unpacking (NetInt/NetFloat/NetIntDelta/NetRef), sibling mirror writeback, and localized inventory items verified live",
            "stardew valley 星露谷物语 星露谷 农场 经营 模拟 monogame dotnet 体力 金币 背包"),
        new("the-alters", "多重人生", "The Alters", "Unreal Engine 5", "unreal", "sim", "passed", "b360–b362",
            "UE5 大世界对象池与子系统通用反射 + 资源表与背包容器直读改写 + 资源/道具中文译名与实时回读全部通过",
            "UE5 large-world UObject/subsystem reflection, live resource/inventory writes, and Chinese localization verified",
            "the alters alters 多重人生 ue5 虚幻5 生存 建造 基地 资源 道具 富集金属 有机物"),
        new("melvor-idle-2", "梅尔沃放置2", "Melvor Idle 2", "Godot 4 (.NET / C#)", "godot", "rpg", "passed", "b349–b352",
            "零注入 ClrMD 快照 + 内嵌 PCK 8,545 条官方译名；金币、生命与仓库道具识别与联动写回通过",
            "Zero-injection ClrMD snapshot + 8,545 embedded PCK .po terms; gold, HP, and bank item edits verified",
            "melvor2 idle runescape 放置 仓库 道具"),
        new("kingdom-rush-origins", "王国保卫战：起源", "Kingdom Rush Origins", "LÖVE2D / LuaJIT", "luajit", "strategy", "passed", "b347",
            "LuaJIT 外部探针直读；生命数与金币一级核心置顶，区分回复速率与真实生命",
            "External LuaJIT probe; lives and player gold promoted to core with regen disambiguation",
            "kro 塔防 td"),
        new("two-point-hospital", "双点医院", "Two Point Hospital", "Unity Mono", "unity-mono", "sim", "passed", "b346",
            "大对象子引用采集；医院资金、赞誉点与声誉值识别与修改生效",
            "Large-object child collection; funds, Kudosh, and hospital reputation read and edit verified",
            "tph 经营 模拟 医院"),
        new("richman-11", "大富翁11", "Richman 11", "Unity Mono", "unity-mono", "strategy", "passed", "b345",
            "实体数组自动筛选本地玩家；现金与银行存款独立分离并修改生效",
            "Local-player entity array filtering; cash and bank deposit separated and independently editable",
            "richman 棋盘 大富翁 现金 存款"),
        new("dyson-sphere-program", "戴森球计划", "Dyson Sphere Program", "Unity Mono", "unity-mono", "sim", "passed", "b341–b343",
            "机甲生命与核心能量直读；背包 10/10 官方中文道具名还原与直写修改生效",
            "Mecha HP and core energy direct read; 10/10 official item names and direct inventory writes verified",
            "dsp dspgame 建造 自动化 机甲 背包"),
        new("aoe4", "帝国时代4：周年纪念版", "Age of Empires IV: Anniversary Edition", "原生 64 位 C++ (Essence)", "native", "strategy", "passed", "b334–b339",
            "去 RTTI 原生大进程突破：DX12 暗幕离线识图 + 多值联合结构体 + 6 处同步镜像，食物/木材/黄金/石材零回弹生效",
            "RTTI-stripped native x64 breakthrough: dark-HUD offline OCR + multi-value struct + 6-mirror write for food/wood/gold/stone",
            "aoe aoe4 帝国时代 即时战略 rts 识图 镜像"),
        new("plague-inc-evolved", "瘟疫公司：进化", "Plague Inc: Evolved", "Unity Mono", "unity-mono", "strategy", "passed", "b317",
            "超大状态类展开；DNA 点数与传染/严重/致命属性纯中文识别与控制",
            "Large state-class expansion; DNA points and infectivity/severity/lethality recognized and editable",
            "plagueinc dna 策略 模拟"),
        new("yaoling", "妖之乡", "Yaoling: Mythical Journey", "Unity IL2CPP", "unity-il2cpp", "rpg", "passed", "b316",
            "64 位道具 ID 与嵌套译名解析；货币与 209/209 背包道具官方中文名还原",
            "64-bit item IDs and nested catalog decoding; currencies and 209/209 official Chinese item names",
            "yaoling 妖灵 背包 rpg"),
        new("magicraft", "魔法工艺", "Magicraft", "Unity Mono (DOTS ECS)", "unity-mono", "roguelike", "passed", "b311–b315",
            "Unity DOTS ECS 1.x 原生 Chunk 反射 + BigDouble 拆包；生命/法力/法杖识别与跨图统一自动重绑锁定通过",
            "Unity DOTS ECS 1.x native chunk reflection + BigDouble unpacking; HP/mana and cross-map auto-rebind lock verified",
            "dots ecs 法杖 肉鸽 跨图 锁定"),
        new("jianghu-chronicles", "江湖录", "Jianghu Chronicles", "Unity Mono", "unity-mono", "sim", "passed", "b309–b310",
            "门派金钱/粮食/令牌/名望与库房材料容器道具识别、译名与修改生效",
            "Sect money/food/tokens/fame and warehouse material container items localized and verified editable",
            "武侠 门派 经营 仓库 道具"),
        new("cat-god-ranch", "猫神牧场", "Cat God Ranch", "Unity IL2CPP", "unity-il2cpp", "roguelike", "passed", "b307–b308",
            "IL2CPP BigInteger/Decimal 拆包、开新局自动重绑与提醒、首日金钱识别",
            "IL2CPP BigInteger/Decimal unpacking, new-run auto-rebind prompt, and day-1 currency discovery",
            "牧场 肉鸽 策略"),
        new("gtfo", "GTFO", "GTFO", "Unity IL2CPP", "unity-il2cpp", "action", "passed", "b299–b305",
            "本地玩家血量与当前持握弹匣识别；高频锁保与定向零跌落代码锁防误伤队友/怪物",
            "Local player HP and active magazine clip; sub-1ms lock keeper and pinned zero-drop code lock",
            "fps 合作 射击 弹药"),
        new("soulstone-survivors", "灵魂石幸存者", "Soulstone Survivors", "Unity IL2CPP", "unity-il2cpp", "roguelike", "passed", "b295–b306",
            "生命、6 种灵魂石货币容器与通用复合词根译名识别修改通过",
            "Health, 6 soulstone currency containers, and compound-root localized naming verified",
            "幸存者 肉鸽 灵魂石"),
        new("diceomancer", "骰子浪游者", "DICEOMANCER", "Unity Mono", "unity-mono", "roguelike", "passed", "b289–b290",
            "自定义 RNumber 单值包装类自动拆包；生命、法力与金币识别修改",
            "Generic custom RNumber scalar wrapper unpacking; HP, mana, and gold read/edit verified",
            "卡牌 骰子 肉鸽"),
        new("jotunnslayer", "巨人杀手：暗黑之潮", "Jotunnslayer: Hordes of Hel", "Unity 6.3 IL2CPP", "unity-il2cpp", "roguelike", "passed", "b276–b277",
            "Unity 6.3 IL2CPP 程序集解码 + 装箱标量字典；生命、灵魂石与无限刷新/放逐开关直出",
            "Unity 6.3 IL2CPP decoding + boxed scalar dictionary; HP, soulstones, and reroll/banish switches discovered",
            "hordes of hel 幸存者 肉鸽 暗黑之潮"),
        new("thriving-city-song", "满庭芳：宋上繁华", "Thriving City: Song", "Unity Mono (ET / HybridCLR)", "unity-mono", "sim", "passed", "b274–b275",
            "ET / HybridCLR 优先图展开 + 大仓库字典与配置译名；资源实机修改生效（稳态轮询 18.4 ms）",
            "ET/HybridCLR priority traversal + warehouse dictionary & config names; live resource edits verified (18.4 ms poll)",
            "宋上繁华 城建 建造 模拟"),
        new("kingdom-rush-5", "王国保卫战5：联盟", "Kingdom Rush 5: Alliance", "LÖVE2D / LuaJIT", "luajit", "strategy", "passed", "b272–b306",
            "LuaJIT 闭包上值与 LJ_DUALNUM 整型解码；金币、生命与升级点数识别修改",
            "LuaJIT closure upvalues and LJ_DUALNUM decoding; gold, lives, and upgrade points discovered",
            "kr5 塔防 alliance"),
        new("necrosmith-2", "死灵铁匠2", "Necrosmith 2", "Unity IL2CPP", "unity-il2cpp", "roguelike", "passed", "b265–b269",
            "I2 多语表 + 分桶货币共识合并 + 字典尸块道具栏 1:1 吻合；金币/法力/塔血与尸块修改通过",
            "I2 localization + bucketed currency consensus + 1:1 body-part inventory; gold, mana, tower HP, and parts verified",
            "necrosmith 死灵 肉鸽 塔防 道具"),
        new("reus-2", "造物主2", "Reus 2", "Unity Mono", "unity-mono", "sim", "passed", "b262–b263",
            "零注入外部反射根治死锁；繁荣/人口/科技/财富/巨人技能点实机通过",
            "Zero-injection external reflection without hangs; prosperity, population, science, wealth, and giant points verified",
            "reus2 模拟 策略"),
        new("wandering-village", "漂泊牧歌", "The Wandering Village", "Unity Mono (Coop-GC)", "unity-mono", "sim", "passed", "b257–b260",
            "Coop-GC 包装穿透、平行配置表译名与内联结构体数组双字段联动改数生效",
            "Coop-GC wrapper decoding, parallel config names, and paired inline struct-array writes verified",
            "城建 建造 巨兽"),
        new("cataclismo", "灾厄堡垒", "Cataclismo", "Unity IL2CPP (Zenject)", "unity-il2cpp", "strategy", "passed", "b256–b258",
            "Zenject DI 容器服务发现、资源字典与原生资产名解析、木材/石材/氧气/矿物与免消耗开关通过",
            "Zenject DI container traversal, resource dictionaries with native asset names, built-in free-build switch",
            "塔防 建造 策略"),
        new("noita", "女巫", "Noita", "原生 32 位 C++ ECS", "native", "roguelike", "passed", "b250–b254",
            "RTTI + 代码反演、HUD 倍率自动换算 (×25)、ECS 魔杖/背包/魔药液体百分比与栏位保序通过",
            "RTTI + code struct blueprints, automatic HUD scale (x25), ECS wand/inventory/flask percentage",
            "ecs 动作 肉鸽 魔杖"),
        new("homm-olden-era", "英雄无敌：上古纪元", "Heroes of Might & Magic: Olden Era", "Unity IL2CPP", "unity-il2cpp", "strategy", "passed", "b246–b249",
            "7 项战略资源、行动步数、部队槽位战后自恢复、LEB128 存档与 ZIP 数据表全部通过",
            "7 strategic resources, movement points, post-battle squad recovery, LEB128 saves, and ZIP data tables",
            "战棋 英雄无敌 回合制"),
        new("drova", "困兽之国", "Drova - Forsaken Kin", "Unity IL2CPP + Odin", "unity-il2cpp", "rpg", "passed", "b239–b244",
            "闭合泛型单例与属性字典、无敌开关/当前生命/129 项背包道具与 LZ4Pickler + Odin 存档修改均通过",
            "Closed generic singleton & stat dictionary, 129 inventory items, and LZ4Pickler + Odin binary save edits verified",
            "动作 rpg 存档"),
        new("unconventional-card", "不正经卡牌传说", "Fickle Card Legend", "Unity IL2CPP", "unity-il2cpp", "roguelike", "passed", "b234–b238",
            "188/188 背包/仓库道具全中文译名、耐久修改与非堆叠槽位增删实机生效",
            "188/188 Chinese inventory/storage names, durability edits, and non-stacked slot count changes verified",
            "unconventional card legend 卡牌 背包"),
        new("zhenxie-2", "镇邪II", "Zhen Xie 2", "Unity IL2CPP", "unity-il2cpp", "rpg", "passed", "b226–b230",
            "同体系属性去重排序、动态堆叠上限、血量与移速加点后重绑实机确认生效",
            "Same-family stat deduplication, dynamic stack caps, and post-levelup HP/speed rebinding verified",
            "镇邪2 动作 修仙 rpg"),
        new("dying-light-beast", "消逝的光芒：困兽", "Dying Light: The Beast", "原生 64 位 C++ (Chrome Engine)", "native", "action", "passed", "b211–b225",
            "RTTI 组件图 + CVar 识别生命/体力/金钱/无限耐力 + 4,645 项反射存档呈表搜索实机通过",
            "RTTI component graph + CVars for HP/stamina/money + 4,645-field reflected save editing verified",
            "消光 动作 生存 存档"),
        new("ball-x-pit", "球比伦", "BALL x PIT", "Unity IL2CPP", "unity-il2cpp", "roguelike", "passed", "2026-12-12",
            "核对真实金币与生命存储后修改测试通过",
            "Verified true gold and health backing storage and live edits",
            "ball pit 弹球 肉鸽"),
        new("slay-the-spire-2", "杀戮尖塔2", "Slay the Spire II", "Godot 4 (.NET / C#)", "godot", "roguelike", "passed", "2026-12-12",
            "首次连接即一次成功识别并修改生命与金币等核心属性",
            "First-attach discovery and live edits of HP and gold succeeded cleanly",
            "sts2 卡牌 肉鸽 尖塔"),
        new("the-king-is-watching", "王之凝视", "The King is Watching", "GameMaker Studio 2", "gamemaker", "strategy", "passed", "b136–b139",
            "首发漏检后补齐零注入 GameMaker YYObjectBase / ds_map 外部反射；城墙生命与金币修改锁定通过",
            "Added zero-injection GameMaker YYObjectBase/ds_map reflection; wall HP and gold edits/locks verified",
            "gms2 gamemaker 策略 肉鸽 塔防"),
        new("orcdom", "兽人领地", "Orcdom", "Unity Mono", "unity-mono", "strategy", "passed", "2026-12-11",
            "首次开局一次扫描直接成功修改核心数值的独立游戏样本",
            "First-run single scan cleanly located and modified core stats",
            "兽人 策略 模拟"),
        new("legend-of-cao-cao", "三国志曹操传威力版", "Legend of Cao Cao", "早期原生 Win32 x86", "native", "strategy", "partial", "2026-12-10",
            "古老 Win32 引擎无自动具名识别；经通用二进制存档编辑器成功修改 .e5s 存档并进游戏生效（内存走类 CE）",
            "Legacy Win32 x86 lacks live named discovery; generic binary .e5s save edits verified in-game (memory via CE scan)",
            "曹操传 三国志 战棋 存档 e5s 复古 x86"),
        new("the-riftbreaker", "银河破裂者", "The Riftbreaker", "原生 64 位 C++ (Schmetterling)", "native", "action", "passed", "b97",
            "首发 0 识别后借通用原生/内置开关及三方表静态导入实现无限弹药/无敌/免费建造/资源改数生效",
            "After initial 0-hit attach, generic native switches & static table import verified infinite ammo, god mode, free build, and resources",
            "riftbreaker 建造 动作 机甲 射击"),
        new("helltaker", "Helltaker", "Helltaker", "Unity Mono", "unity-mono", "puzzle", "passed", "2026-12-06",
            "首发各档未识别步数；补齐益智步数语义与核心绑定后成功锁定步数",
            "Fixed puzzle step-count semantics and core binding after initial miss; move-count lock verified",
            "地狱把妹王 推箱子 益智 解谜 步数"),
        new("dome-keeper", "穹顶守护者", "Dome Keeper", "Godot 4.3 x64", "godot", "roguelike", "passed", "b75–b77",
            "穹顶当前生命高频锁定与铁/水/钴矿物库存修改实机通过",
            "Dome current HP lock recovery and iron/water/cobalt stock modification verified in-game",
            "生存 防御 挖矿"),
        new("fantasia-sango-2", "幻世录2", "Fantasia Sango 2", "早期原生 Win32 x86", "native", "strategy", "partial", "b55–b56",
            "首发 0 识别；补齐原生代码反演与 .SAV 存档/数据表后，内存金币改数与背包加物品生效（部分存档写回待续）",
            "After initial 0-hit, native code inversion + .SAV table verified live gold edit & inventory add (partial save writeback)",
            "幻世录 战棋 rpg 复古 x86 存档"),
        new("cs-15", "反恐精英 1.5", "Counter-Strike 1.5", "早期原生 Win32 (GoldSrc)", "native", "action", "passed", "2026-12-05",
            "原生结构与高频锁定验证通过：金钱修改生效，护甲与子弹成功锁住",
            "Native struct & high-frequency lock verified: money edit applied and armor/ammo locked cleanly",
            "cs1.5 cs15 half-life fps 射击 复古"),
        new("cs-16", "反恐精英 1.6", "Counter-Strike 1.6", "早期原生 Win32 (GoldSrc)", "native", "action", "passed", "2026-12-05",
            "修复多目标干扰与最近应用锁冲突后，金钱/护甲/生命/子弹修改与锁血生效",
            "Resolved multi-target interference & lock conflict; money, armor, HP, and ammo edit/lock verified",
            "cs1.6 cs16 half-life fps 射击 复古"),
        new("brotato", "土豆兄弟", "Brotato", "Godot 3.7 x64", "godot", "roguelike", "passed", "b11–b26",
            "连续 4 波 1000 血零掉血零闪回、跨波自动续锁、解除保值与带锁退出后自然恢复全通过",
            "4 consecutive waves at 1000 HP zero-drop, cross-wave lock resume, unlock retention, and clean recovery after exit",
            "肉鸽 弹幕 跨波"),
        new("pacific-drive", "超自然车旅", "Pacific Drive", "Unreal 4.27.2", "unreal", "action", "partial", "b9–b10",
            "SAVC LZ4 存档燃油/电量修改实机读档生效 + 全局倍速生效；运行时具名自动首连与油电免耗开关待补",
            "SAVC LZ4 save fuel/battery edits & global time dilation verified; live named UE auto-discovery pending",
            "驾驶 生存 虚幻 存档"),
        new("halls-of-torment", "苦痛殿堂", "Halls of Torment", "Godot 4.3.1 x64", "godot", "roguelike", "passed", "2026-11-29",
            "通用版 Godot 4 稳定性验收通过：局内金币与玩家生命实读、应用与拾取结算核对生效",
            "Universal Godot 4 stability verified: in-run gold and player HP readback and post-edit pickup confirmed",
            "幸存者 肉鸽 金币"),
        new("tainted-grail", "污痕圣杯：阿瓦隆的陨落", "Tainted Grail: The Fall of Avalon", "Unity 6000.3 IL2CPP", "unity-il2cpp", "rpg", "passed", "2026-11-19",
            "金币与冥丝归属排第 1/2、商店扣款实读核对、重开进程自动重定位、天赋点/属性点应用生效",
            "Gold & Cobweb ranked #1/#2, live vendor deduction verified, fresh-process rebind & stat points confirmed",
            "阿瓦隆 avalon rpg 货币"),
        new("rotwood", "熔炉密林", "Rotwood", "原生 + Lua 5.4.6", "luajit", "action", "passed", "2026-11-20",
            "当前生命换房续锁、跑速/礼物/宝石粉尘/天赋点应用、5 倍与 10 倍伤害换房锁定全部生效",
            "Cross-room HP lock, speed/gift/gem dust/talent points edit, and 5x/10x damage multiplier verified",
            "动作 肉鸽 联机"),
        new("tiny-pasture", "动物栏：桌面牧场", "Tiny Pasture", "Godot 4.3 x64", "godot", "sim", "passed", "2026-11-13",
            "首发盲扫漏检后补齐 project.binary 自动加载采样；复扫金币排首位且消费扣款实机验证生效",
            "Added project.binary autoload sampling after initial miss; coins ranked #1 and live spend verified",
            "桌面 牧场 放置 模拟"),

        // === Group B: Early / Codex-Downloaded Small Open-Source & Indie Holdout Games (15) ===
        new("cave-story", "洞窟物语", "Cave Story", "早期原生 Win32 x86", "native", "action", "partial", "2026-11-17",
            "普通入口连接与通用变化观察候选通过，自动具名主要属性待补",
            "Standard attach and generic value-change candidates verified; automatic named discovery pending",
            "平台 动作 复古 x86 小型样本"),
        new("banyan-defense", "Banyan Defense", "Banyan Defense", "Godot 4", "godot", "strategy", "passed", "2026-12-02",
            "早期独立小样本：首发排序不明，调整受击状态与属性优先级后实机修改生效",
            "Early indie holdout: after ranking adjustment, live stat edits verified in-game",
            "塔防 独立 小型样本 codex"),
        new("silk-melody", "Silk Melody", "Silk Melody", "Godot 4", "godot", "action", "passed", "b42",
            "早期独立小样本：首发锁最大生命失败，修复当前生命源头后成功锁血并修改跳跃力生效",
            "Early indie holdout: fixed current-HP source binding; HP lock and jump-force edit verified",
            "平台 动作 独立 小型样本 codex"),
        new("openttd", "OpenTTD", "OpenTTD", "原生 64 位 C++", "native", "sim", "passed", "2026-12-03",
            "早期开源样本：经通用多类型候选定位公司 10 万初始资金并成功修改生效",
            "Early open-source sample: generic multi-type scan located and modified company cash",
            "运输大亨 开源 模拟 小型样本 codex"),
        new("shopkeepers-duty", "店主职责", "Shopkeeper's Duty", "Godot 3.1.1 x64", "godot", "sim", "passed", "2026-11-15",
            "早期独立小样本：区分店主箱与英雄钱包交易侧别，修改 50 后交易扣款至 45 实机生效",
            "Early indie holdout: separated shopkeeper chest vs hero wallet; edited balance deducted cleanly in trade",
            "经营 模拟 小型样本 codex"),
        new("harvest-time", "收获时光", "Harvest Time", "Godot 3.5.1 x64", "godot", "sim", "passed", "2026-11-15",
            "早期独立小样本：区分金币与商品标价，应用 2000 后实际购买扣减至 1900 生效",
            "Early indie holdout: distinguished coins from item price; applying 2000 deducted cleanly to 1900",
            "农场 经营 小型样本 codex"),
        new("trash-piles", "Trash Piles", "Trash Piles", "Godot 3.5 x64", "godot", "sim", "passed", "2026-11-14",
            "早期独立小样本：盲测首扫金钱排第 1，应用 10 后购买升级余额实读 8 且移速生效",
            "Early indie blind holdout: money ranked #1 on first attach; post-edit purchase and speed verified",
            "独立 模拟 小型样本 codex"),
        new("coin-dash", "Coin Dash", "Coin Dash", "Godot 4.3 x64", "godot", "action", "passed", "2026-11-14",
            "早期独立小样本：盲测首扫分数排第 1，应用 20 拾取后 HUD 与复读均为 21（注：12-03 另一变体复测未过）",
            "Early indie blind holdout: score ranked #1 and verified 20->21 on pickup (note: a 12-03 variant failed)",
            "独立 街机 小型样本 codex"),
        new("jump-quest", "Jump Quest", "Jump Quest", "Godot 4.3 x64", "godot", "action", "passed", "2026-11-13",
            "早期独立小样本：盲测首扫分数排第 1，应用/锁定/解除与退出后自然累加全通过",
            "Early indie blind holdout: points ranked #1; apply, lock, unlock, and exit recovery all passed",
            "平台 独立 小型样本 codex"),
        new("spell-cascade", "Spell Cascade", "Spell Cascade", "Godot 4.3 x64", "godot", "roguelike", "passed", "2026-11-13",
            "早期独立小样本：单 EXE 内嵌 PCK 盲测首扫塔排第 1，生命改 200 升级回血实读 250/550 生效",
            "Early indie blind holdout: embedded-PCK tower HP ranked #1 and verified 200->250 on level-up heal",
            "肉鸽 塔防 小型样本 codex"),
        new("the-adventure", "The Adventure", "The Adventure", "Godot 4.3 x64", "godot", "action", "partial", "2026-11-15",
            "早期独立小样本（无 HUD 数字）：通用首扫捕获金币拾取计数 0→1，写入效果未测",
            "Early indie holdout (no HUD digits): generic scan caught coin pickup 0->1; write effect untested",
            "独立 冒险 小型样本 codex"),
        new("deliverit", "DeliverIt", "DeliverIt", "Godot / 轻量独立", "godot", "sim", "failed", "2026-12-02",
            "早期独立小样本（未通过）：识别出的字段在游戏画面中无明显可验证表现，未形成修改闭环",
            "Early indie holdout (failed): discovered fields lacked verifiable in-game visual impact",
            "独立 小型样本 codex 失败 未通过"),
        new("karlson", "Karlson", "Karlson", "Unity Mono", "unity-mono", "action", "failed", "2026-12-02",
            "早期独立小样本（未通过）：纯跑酷计时关卡缺少肉眼可见数值，排序偏离核心未达成修改闭环",
            "Early indie holdout (failed): pure speedrun timer demo lacked core numeric HUD; ranking missed target",
            "跑酷 独立 小型样本 codex 失败 未通过"),
        new("chocolate-doom", "Chocolate Doom", "Chocolate Doom", "早期原生 C", "native", "action", "failed", "2026-12-03",
            "早期开源复古样本（未通过）：早期原生引擎未自动识别出可改玩家属性，终止本轮实测",
            "Early retro open-source sample (failed): legacy C engine yielded no auto-discovered editable player stats",
            "doom 复古 开源 fps 小型样本 codex 失败 未通过"),
        new("window-creatures", "Window Creatures", "Window Creatures", "Godot 4", "godot", "sim", "failed", "2026-11-15",
            "早期独立小样本（无法联测）：游戏窗口强行持续置顶遮挡所有工具窗，被迫终止实测",
            "Early indie holdout (blocked): game forced always-on-top over all windows, blocking live verification",
            "桌面 独立 小型样本 codex 失败 未通过"),

        // === Group C: Early Standalone Finished Trainers (Published on GitHub Hann428/TTC) (2) ===
        new("phantom-blade-zero", "影之刃零", "Phantom Blade Zero", "Unreal Engine 5 (早期成品专项)", "unreal", "action", "standalone", "成品 v1.0.0",
            "早期成品独立修改器「影之刃零·代打工具 v1.0.0」（30.55 MiB 单 EXE）：100%防蓝光/抗红光/入白刃三项自动挡、描边透视、地图传送、跳过 CG、39 项战斗与数值开关、小键盘/主键盘切换与 Ctrl+F8 急停。",
            "Early standalone trainer v1.0.0 (30.55 MiB single EXE): auto-parry/dodge assists, outline ESP, map teleport, skip CG, 39 combat/stat toggles, numpad/main-key switch & Ctrl+F8 emergency stop.",
            "pbz 影之刃 代打 成品 修改器 下载 github ttc",
            PhantomBladeZeroReleaseUrl,
            PhantomBladeZeroExeUrl),
        new("enshrouded", "雾锁王国", "Enshrouded", "原生自研 (Holistic / 早期成品专项)", "native", "action", "standalone", "成品 v0.6.4",
            "早期成品独立修改器「雾锁王国工具 v0.6.4」（65.98 MiB 单文件精简版）：角色生存/战斗、移速/跳跃/昼夜/倍速、3,914 条离线物品图鉴与背包添加、地图传送、制作免耗与经验倍率。",
            "Early standalone trainer v0.6.4 (65.98 MiB compact EXE): survival/combat, speed/jump/day-night/timescale, 3,914 offline item catalog & inventory add, teleport, free craft & XP multiplier.",
            "雾锁 成品 修改器 物品 传送 下载 github ttc",
            EnshroudedReleaseUrl,
            EnshroudedExeUrl)
    ];

    public static IReadOnlyList<TestedGameEntry> StandaloneTrainers =>
        All.Where(e => e.StatusKey == "standalone").ToArray();

    public static TestedGamesStats ComputeStats()
    {
        int total = All.Count;
        int passed = 0, partial = 0, failed = 0, standalone = 0;
        foreach (var e in All)
        {
            switch (e.StatusKey)
            {
                case "passed": passed++; break;
                case "partial": partial++; break;
                case "failed": failed++; break;
                case "standalone": standalone++; break;
            }
        }
        int adaptiveTotal = passed + partial + failed;
        double passRate = adaptiveTotal > 0 ? passed * 100.0 / adaptiveTotal : 0.0;
        double coverage = adaptiveTotal > 0 ? (passed + partial) * 100.0 / adaptiveTotal : 0.0;
        return new TestedGamesStats(total, adaptiveTotal, passed, partial, failed, standalone, passRate, coverage);
    }

    public static bool Matches(TestedGameEntry entry, string? query, string? engineFamilyKey, string? statusKey)
    {
        if (!string.IsNullOrEmpty(engineFamilyKey) && engineFamilyKey != "all"
            && !entry.EngineFamilyKey.Equals(engineFamilyKey, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(statusKey) && statusKey != "all"
            && !entry.StatusKey.Equals(statusKey, StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(query)) return true;

        string[] tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string token in tokens)
        {
            bool hit = entry.NameZh.Contains(token, StringComparison.OrdinalIgnoreCase)
                || entry.NameEn.Contains(token, StringComparison.OrdinalIgnoreCase)
                || entry.EngineDisplay.Contains(token, StringComparison.OrdinalIgnoreCase)
                || entry.SummaryZh.Contains(token, StringComparison.OrdinalIgnoreCase)
                || entry.SummaryEn.Contains(token, StringComparison.OrdinalIgnoreCase)
                || entry.BuildTag.Contains(token, StringComparison.OrdinalIgnoreCase)
                || entry.SearchAliases.Contains(token, StringComparison.OrdinalIgnoreCase);
            if (!hit) return false;
        }
        return true;
    }
}
