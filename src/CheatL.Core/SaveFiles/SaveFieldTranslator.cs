using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace CheatL.Core.SaveFiles;

/// <summary>
/// Cross-game generic translator and priority ranker for structured save-file fields (JSON, XML, GVAS,
/// SQLite, Godot, RPG Maker, INI). Resolves sibling entity names (e.g. character/item "name" next to stats),
/// decomposes compound camelCase/snake_case identifiers, and ranks gameplay-relevant editable fields first.
/// </summary>
public static class SaveFieldTranslator
{
    static readonly HashSet<string> EntityNameKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "_name", "displayname", "display_name", "charname", "char_name", "charactername",
        "character_name", "heroname", "hero_name", "unitname", "unit_name", "actorname", "actor_name",
        "itemname", "item_name", "playername", "player_name", "nickname", "title", "label", "sid", "configsid"
    };

    static readonly HashSet<string> GenericLeafKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "value", "val", "cur", "current", "max", "min", "base", "bonus", "total", "count",
        "num", "number", "qty", "quantity", "amount", "level", "lv", "lvl", "exp", "xp",
        "hp", "mp", "sp", "ap", "rate", "ratio", "mult", "multiplier", "points", "point", "pts"
    };

    static readonly Regex GuidRegex = new(
        @"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static readonly Dictionary<string, string> ExactCompoundMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hitpoints"] = "生命值", ["currenthitpoints"] = "当前生命值", ["manapoints"] = "法力值",
        ["currmp"] = "当前法力", ["sta"] = "耐力", ["stam"] = "耐力",
        ["staminapts"] = "耐力点", ["shld"] = "护盾", ["barrierhp"] = "护盾值",
        ["xpnext"] = "升级所需经验", ["lvl"] = "等级", ["skillpts"] = "技能点",
        ["unspentskillpoints"] = "未分配技能点", ["gld"] = "金币", ["currencybalance"] = "货币余额",
        ["resqty"] = "资源数量", ["woodstock"] = "木材库存", ["ammocount"] = "弹药数量",
        ["reserveammo"] = "备用弹药", ["dur"] = "耐久", ["itemdurability"] = "物品耐久",
        ["bagcap"] = "背包容量", ["invslots"] = "背包格数", ["inventorycapacity"] = "背包容量",
        ["maxcarryweight"] = "负重上限", ["affinity"] = "好感度", ["friendship"] = "好感度",
        ["favorability"] = "好感度", ["reputationpoints"] = "声望点", ["turnno"] = "回合编号",
        ["daycount"] = "天数", ["currentturn"] = "当前回合", ["speedmult"] = "速度倍率",
        ["timescale"] = "时间倍率", ["gamespeedmultiplier"] = "游戏速度倍率", ["hungerlevel"] = "饥饿度",
        ["thirstlevel"] = "口渴度", ["buildprogress"] = "建造进度", ["生命力"] = "生命值",
        ["残り体力"] = "剩余体力", ["最大体力"] = "体力上限", ["魔力"] = "魔力",
        ["マナ"] = "法力", ["スタミナ"] = "耐力", ["シールド"] = "护盾",
        ["経験値"] = "经验值", ["レベル"] = "等级", ["スキルポイント"] = "技能点",
        ["所持金"] = "持有金钱", ["資源"] = "资源", ["残弾数"] = "剩余弹药",
        ["耐久値"] = "耐久值", ["持ち物上限"] = "背包容量", ["名声"] = "名声",
        ["好感度"] = "好感度", ["経過日数"] = "经过天数", ["ターン数"] = "回合数",
        ["移動速度"] = "移动速度", ["速度倍率"] = "速度倍率",
        ["maxhp"] = "生命上限", ["max_hp"] = "生命上限", ["hpmax"] = "生命上限", ["hp_max"] = "生命上限",
        ["maxhealth"] = "生命上限", ["max_health"] = "生命上限", ["healthmax"] = "生命上限",
        ["curhp"] = "当前生命", ["cur_hp"] = "当前生命", ["currenthp"] = "当前生命", ["current_hp"] = "当前生命",
        ["currenthealth"] = "当前生命", ["current_health"] = "当前生命",
        ["maxmp"] = "法力上限", ["max_mp"] = "法力上限", ["mpmax"] = "法力上限", ["maxmana"] = "法力上限", ["max_mana"] = "法力上限",
        ["curmp"] = "当前法力", ["cur_mp"] = "当前法力", ["currentmp"] = "当前法力", ["currentmana"] = "当前法力",
        ["maxsp"] = "精力上限", ["max_sp"] = "精力上限", ["maxstamina"] = "耐力上限", ["max_stamina"] = "耐力上限",
        ["maxenergy"] = "能量上限", ["max_energy"] = "能量上限", ["maxshield"] = "护盾上限", ["max_shield"] = "护盾上限",
        ["maxarmor"] = "护甲上限", ["max_armor"] = "护甲上限",
        ["critrate"] = "暴击率", ["crit_rate"] = "暴击率", ["critchance"] = "暴击率", ["crit_chance"] = "暴击率",
        ["critdamage"] = "暴击伤害", ["crit_damage"] = "暴击伤害", ["critdmg"] = "暴击伤害", ["crit_dmg"] = "暴击伤害",
        ["movespeed"] = "移动速度", ["move_speed"] = "移动速度", ["movementspeed"] = "移动速度", ["walkspeed"] = "移速", ["runspeed"] = "奔跑速度",
        ["attackspeed"] = "攻击速度", ["attack_speed"] = "攻击速度", ["atkspeed"] = "攻速", ["firerate"] = "射速", ["fire_rate"] = "射速",
        ["attackpower"] = "攻击力", ["attack_power"] = "攻击力", ["atkpower"] = "攻击力",
        ["skillpoints"] = "技能点", ["skill_points"] = "技能点", ["skillpoint"] = "技能点", ["sp_points"] = "技能点",
        ["talentpoints"] = "天赋点", ["talent_points"] = "天赋点", ["statpoints"] = "属性点", ["stat_points"] = "属性点",
        ["attributepoints"] = "属性点", ["attribute_points"] = "属性点", ["perkpoints"] = "专长点",
        ["learningpoints"] = "学习点", ["learning_points"] = "学习点", ["learningpoint"] = "学习点",
        ["carryweight"] = "负重上限", ["carry_weight"] = "负重上限", ["maxweight"] = "最大负重", ["max_weight"] = "最大负重",
        ["playtime"] = "游玩时长", ["play_time"] = "游玩时长", ["gametime"] = "游戏时间",
        ["reloadspeed"] = "换弹速度", ["reload_speed"] = "换弹速度", ["reloadtime"] = "换弹时间",
        ["magsize"] = "弹匣容量", ["clipsize"] = "弹匣容量", ["maxammo"] = "最大弹药", ["max_ammo"] = "最大弹药",
        ["godmode"] = "无敌模式", ["god_mode"] = "无敌模式", ["isgodmode"] = "无敌模式", ["is_god_mode"] = "无敌模式",
        ["invincible"] = "无敌", ["isinvincible"] = "无敌", ["is_invincible"] = "无敌",
        ["onehitkill"] = "一击必杀", ["one_hit_kill"] = "一击必杀", ["onehitkills"] = "一击必杀", ["instakill"] = "一击必杀", ["insta_kill"] = "一击必杀",
        ["infinitehp"] = "无限生命", ["infinite_hp"] = "无限生命", ["infinitehealth"] = "无限生命", ["infinite_health"] = "无限生命",
        ["infiniteammo"] = "无限弹药", ["infinite_ammo"] = "无限弹药", ["infiniteenergy"] = "无限能量", ["infinite_energy"] = "无限能量",
        ["nocooldown"] = "无冷却", ["no_cooldown"] = "无冷却", ["unlockall"] = "全部解锁", ["unlock_all"] = "全部解锁",
        ["noclip"] = "穿墙模式", ["no_clip"] = "穿墙模式", ["cheatmode"] = "作弊模式", ["cheat_mode"] = "作弊模式",
        ["currplayerhp"] = "当前玩家生命", ["currplayermp"] = "当前玩家法力",
        ["playerexp"] = "玩家经验", ["playerlv"] = "玩家等级", ["playername"] = "角色名",
        ["pdef"] = "物理防御", ["mdef"] = "法术防御", ["patk"] = "物理攻击", ["matk"] = "法术攻击",
        ["cri"] = "暴击率", ["criatk"] = "暴击伤害", ["cri_atk"] = "暴击伤害",
        ["eva"] = "闪避率", ["fate"] = "气运", ["hpres"] = "生命回复", ["hp_res"] = "生命回复",
        ["mpres"] = "法力回复", ["mp_res"] = "法力回复", ["maxsoul"] = "灵魂上限",
        ["rspd"] = "移动速度", ["r_spd"] = "移动速度", ["hspd"] = "攻击速度", ["h_spd"] = "攻击速度",
        ["sspd"] = "施法速度", ["s_spd"] = "施法速度", ["skillcd"] = "技能冷却",
        ["justiceandevil"] = "正邪值", ["difficult"] = "游戏难度", ["restcdtime"] = "休息冷却",
        ["playalltime"] = "总游玩时长", ["playteamtime"] = "组队时长",
        ["durabilityfall"] = "耐久损耗", ["chargecount"] = "充能次数", ["chargetime"] = "充能时间",
        ["uselimitcount"] = "使用上限次数", ["curpointlevel"] = "技能当前点数等级",
        ["refinesoulcount"] = "炼魂次数", ["contaminate"] = "污染值", ["maxcontaminate"] = "污染上限",
        ["endurancevalue"] = "当前耐力", ["maxendurancevalue"] = "耐力上限",
        ["worldmovepoints"] = "行动步数", ["movepoints"] = "行动步数", ["movementpoints"] = "行动步数",
        ["currentlevel"] = "当前等级", ["currentexp"] = "当前经验",
        ["offence"] = "攻击力", ["defence"] = "防御力", ["spellpower"] = "法术强度", ["moral"] = "士气",
        ["gemstones"] = "宝石", ["crystals"] = "水晶", ["mercury"] = "水银", ["dust"] = "魔尘", ["stardust"] = "星尘",
        ["torchlight"] = "火把亮度", ["m_stress"] = "压力", ["stress"] = "压力", ["resolvexp"] = "决心经验",
        ["resolve_xp"] = "决心经验", ["weaponrank"] = "武器等级", ["weapon_rank"] = "武器等级",
        ["armorrank"] = "护甲等级", ["armor_rank"] = "护甲等级", ["heroclass"] = "职业", ["hero_class"] = "职业",
    };

    static readonly Dictionary<string, string> WordZh = new(StringComparer.OrdinalIgnoreCase)
    {
        ["curr"] = "当前",
        ["stam"] = "耐力",
        ["shld"] = "护盾",
        ["dur"] = "耐久",
        ["gld"] = "金币",
        ["affinity"] = "好感度",
        ["inv"] = "背包",
        ["stacks"] = "堆叠数",
        ["affection"] = "好感度",
        ["ration"] = "口粮",
        ["blueprint"] = "蓝图",
        ["crafting"] = "制作",
        ["construction"] = "建造",
        ["farming"] = "耕种",
        ["fishing"] = "钓鱼",
        ["foraging"] = "采集",
        ["torch"] = "火把",
        ["torchlight"] = "火把亮度",
        ["stress"] = "压力",
        ["bust"] = "半身像",
        ["portrait"] = "肖像",
        ["deed"] = "地契",
        ["crest"] = "徽章",
        ["shard"] = "碎片",
        ["provision"] = "补给",
        ["heirloom"] = "祖产",
        ["resolve"] = "决心",
        ["wallet"] = "钱包",
        ["roster"] = "名册",
        ["estate"] = "领地",
        ["raid"] = "远征",
        ["mining"] = "采矿",
        ["unspent"] = "未分配",
        ["prestigepts"] = "声望点",
        // Entities & containers
        ["player"] = "玩家", ["hero"] = "主角", ["party"] = "队伍", ["team"] = "小队", ["squad"] = "小队",
        ["unit"] = "单位", ["units"] = "单位", ["actor"] = "角色", ["actors"] = "角色", ["char"] = "角色",
        ["character"] = "角色", ["characters"] = "角色", ["companion"] = "同伴", ["ally"] = "友军",
        ["enemy"] = "敌方", ["boss"] = "首领", ["npc"] = "NPC", ["pet"] = "宠物", ["mount"] = "坐骑",
        ["inventory"] = "背包", ["bag"] = "背包", ["backpack"] = "背包", ["storage"] = "仓库",
        ["warehouse"] = "仓库", ["stash"] = "储藏箱", ["bank"] = "银行", ["shop"] = "商店",
        ["item"] = "物品", ["items"] = "物品", ["equip"] = "装备", ["equipment"] = "装备",
        ["weapon"] = "武器", ["weapons"] = "武器", ["armor"] = "防具", ["armour"] = "防具",
        ["helmet"] = "头盔", ["shield"] = "护盾", ["accessory"] = "饰品", ["ring"] = "戒指",
        ["potion"] = "药水", ["consumable"] = "消耗品", ["slot"] = "槽位", ["slots"] = "槽位",
        ["skill"] = "技能", ["skills"] = "技能", ["spell"] = "法术", ["magic"] = "魔法",
        ["talent"] = "天赋", ["perk"] = "专长", ["quest"] = "任务", ["quests"] = "任务",
        ["world"] = "世界", ["map"] = "地图", ["stage"] = "关卡", ["chapter"] = "章节", ["floor"] = "层数",
        ["wave"] = "波次", ["turn"] = "回合", ["round"] = "回合", ["day"] = "天数", ["days"] = "天数",
        ["campaign"] = "战役", ["mission"] = "任务", ["stats"] = "属性", ["stat"] = "属性", ["attr"] = "属性", ["attributes"] = "属性",

        // Survival & vitals
        ["hp"] = "生命", ["health"] = "生命", ["life"] = "生命", ["vitality"] = "体力", ["vit"] = "体力",
        ["mp"] = "法力", ["mana"] = "法力", ["sp"] = "精力", ["stamina"] = "耐力", ["energy"] = "能量",
        ["ap"] = "行动点", ["ep"] = "能量", ["spirit"] = "精神", ["focus"] = "专注", ["flow"] = "专注", ["ki"] = "气力",
        ["oxygen"] = "氧气", ["o2"] = "氧气", ["hunger"] = "饥饿", ["food"] = "食物", ["thirst"] = "口渴",
        ["water"] = "水分", ["sanity"] = "理智", ["warmth"] = "体温", ["fatigue"] = "疲劳", ["poise"] = "韧性",
        ["barrier"] = "护盾", ["morale"] = "士气", ["loyalty"] = "忠诚", ["mood"] = "心情", ["stress"] = "压力",
        ["regen"] = "恢复", ["regeneration"] = "回复", ["heal"] = "治疗", ["healing"] = "治疗", ["recovery"] = "恢复",

        // Economy & resources
        ["gold"] = "金币", ["money"] = "金钱", ["coin"] = "硬币", ["coins"] = "硬币", ["cash"] = "现金",
        ["credit"] = "信用点", ["credits"] = "信用点", ["currency"] = "货币", ["silver"] = "银币",
        ["copper"] = "铜币", ["gem"] = "宝石", ["gems"] = "宝石", ["gemstones"] = "宝石", ["diamond"] = "钻石",
        ["crystal"] = "水晶", ["crystals"] = "水晶", ["mercury"] = "水银", ["dust"] = "魔尘", ["stardust"] = "星尘",
        ["offence"] = "攻击", ["defence"] = "防御", ["moral"] = "士气", ["sides"] = "阵营", ["side"] = "阵营", ["res"] = "资源", ["heroes"] = "英雄",
        ["soul"] = "灵魂", ["souls"] = "灵魂", ["essence"] = "精华", ["shard"] = "碎片", ["scrap"] = "废料",
        ["token"] = "代币", ["tokens"] = "代币", ["ticket"] = "券", ["score"] = "分数", ["points"] = "点数",
        ["point"] = "点数", ["pts"] = "点数", ["price"] = "价格", ["cost"] = "消耗", ["sell"] = "售价", ["buy"] = "买入",
        ["wood"] = "木材", ["lumber"] = "木材", ["stone"] = "石材", ["iron"] = "铁矿", ["ore"] = "矿石",
        ["metal"] = "金属", ["steel"] = "钢材", ["coal"] = "煤炭", ["oil"] = "石油", ["fuel"] = "燃料",
        ["wheat"] = "小麦", ["grain"] = "谷物", ["flour"] = "面粉", ["bread"] = "面包", ["meat"] = "肉类",
        ["wine"] = "葡萄酒", ["grape"] = "葡萄", ["grapes"] = "葡萄", ["clay"] = "黏土", ["brick"] = "砖块",
        ["star"] = "星星", ["stars"] = "星星", ["blood"] = "鲜血", ["furniture"] = "家具", ["dread"] = "恐惧",
        ["rune"] = "符文", ["runes"] = "符文", ["relic"] = "遗物", ["relics"] = "遗物", ["nether"] = "冥界",
        ["bananas"] = "香蕉", ["banana"] = "香蕉", ["organs"] = "器官", ["dark"] = "暗影",
        ["supply"] = "补给", ["supplies"] = "补给", ["material"] = "材料", ["materials"] = "材料",
        ["resource"] = "资源", ["resources"] = "资源", ["production"] = "产出", ["meta"] = "局外",
        ["population"] = "人口", ["pop"] = "人口", ["troop"] = "兵力", ["troops"] = "兵力", ["army"] = "军队",
        ["castle"] = "城堡", ["wall"] = "城墙", ["village"] = "村庄", ["tower"] = "防御塔", ["fort"] = "要塞",
        ["king"] = "国王", ["barracks"] = "兵营", ["building"] = "建筑", ["gaze"] = "凝视", ["multi"] = "倍率",

        // Combat & core stats
        ["atk"] = "攻击", ["attack"] = "攻击", ["dmg"] = "伤害", ["damage"] = "伤害", ["power"] = "威力",
        ["def"] = "防御", ["defense"] = "防御", ["defence"] = "防御", ["guard"] = "格挡", ["block"] = "格挡",
        ["parry"] = "招架", ["resist"] = "抗性", ["resistance"] = "抗性", ["penetration"] = "穿透",
        ["str"] = "力量", ["strength"] = "力量", ["dex"] = "敏捷", ["dexterity"] = "敏捷", ["agi"] = "敏捷",
        ["agility"] = "敏捷", ["int"] = "智力", ["intel"] = "智力", ["intelligence"] = "智力", ["wis"] = "智慧",
        ["wisdom"] = "智慧", ["con"] = "体质", ["constitution"] = "体质", ["end"] = "耐力", ["endurance"] = "耐力",
        ["luk"] = "运气", ["luck"] = "运气", ["cha"] = "魅力", ["charisma"] = "魅力", ["mind"] = "精神",
        ["lead"] = "统率", ["leadership"] = "统率", ["command"] = "统率",
        ["crit"] = "暴击", ["critical"] = "暴击", ["hit"] = "命中", ["accuracy"] = "精准", ["acc"] = "命中",
        ["dodge"] = "闪避", ["evade"] = "闪避", ["evasion"] = "闪避", ["stealth"] = "潜行",
        ["ammo"] = "弹药", ["bullet"] = "子弹", ["bullets"] = "子弹", ["clip"] = "弹匣", ["magazine"] = "弹匣",
        ["arrow"] = "箭矢", ["bolt"] = "弩箭", ["reload"] = "换弹", ["recoil"] = "后坐力", ["durability"] = "耐久",
        ["fire"] = "火", ["ice"] = "冰", ["frost"] = "冰霜", ["lightning"] = "雷电", ["poison"] = "毒素", ["bleed"] = "流血",

        // Growth, movement, modifiers
        ["lv"] = "等级", ["lvl"] = "等级", ["level"] = "等级", ["rank"] = "军阶", ["tier"] = "阶位",
        ["exp"] = "经验", ["xp"] = "经验", ["experience"] = "经验", ["prestige"] = "声望",
        ["reputation"] = "声望", ["rep"] = "声望", ["fame"] = "名声", ["honor"] = "荣誉", ["karma"] = "善恶",
        ["speed"] = "速度", ["spd"] = "速度", ["move"] = "移动", ["movement"] = "移动", ["jump"] = "跳跃",
        ["dash"] = "冲刺", ["range"] = "射程", ["radius"] = "半径", ["cooldown"] = "冷却", ["cd"] = "冷却",
        ["weight"] = "负重", ["carry"] = "负重", ["capacity"] = "容量", ["size"] = "大小",
        ["kill"] = "击杀", ["kills"] = "击杀", ["death"] = "死亡", ["deaths"] = "死亡", ["combo"] = "连击",
        ["win"] = "胜场", ["wins"] = "胜场", ["loss"] = "败场", ["difficulty"] = "难度",

        // Qualifiers
        ["max"] = "上限", ["maximum"] = "上限", ["cap"] = "上限", ["limit"] = "上限",
        ["min"] = "下限", ["minimum"] = "下限",
        ["cur"] = "当前", ["current"] = "当前", ["now"] = "当前",
        ["base"] = "基础", ["bonus"] = "加成", ["add"] = "附加", ["extra"] = "额外", ["total"] = "总计",
        ["mult"] = "倍率", ["multiplier"] = "倍率", ["scale"] = "倍率", ["factor"] = "系数",
        ["rate"] = "率", ["ratio"] = "比例", ["chance"] = "几率", ["percent"] = "百分比", ["pct"] = "百分比",
        ["count"] = "数量", ["num"] = "数量", ["qty"] = "数量", ["quantity"] = "数量", ["amount"] = "数量",
        ["unlocked"] = "已解锁", ["unlock"] = "解锁", ["owned"] = "已拥有", ["equipped"] = "已装备",
        ["active"] = "激活", ["enabled"] = "启用", ["completed"] = "已完成", ["cleared"] = "已通关",
        ["value"] = "数值", ["val"] = "数值", ["time"] = "时间", ["timer"] = "计时", ["duration"] = "持续时间",
        // Extended RPG / save-container vocabulary
        ["role"] = "角色", ["self"] = "自身", ["restype"] = "资源货币", ["res"] = "资源",
        ["pdef"] = "物理防御", ["mdef"] = "法术防御", ["cri"] = "暴击", ["eva"] = "闪避", ["fate"] = "气运",
        ["pctadd"] = "百分比加成", ["enhance"] = "强化", ["charge"] = "充能", ["refine"] = "炼化",
        ["talisman"] = "符箓", ["dungeon"] = "副本", ["alchemy"] = "炼丹", ["achievement"] = "成就",
        ["task"] = "任务", ["monster"] = "怪物", ["treasure"] = "法宝", ["adventure"] = "奇遇",
        ["weather"] = "天气", ["story"] = "剧情", ["guide"] = "引导", ["scene"] = "场景",
        ["trigger"] = "触发", ["mechanism"] = "机关", ["romance"] = "好感", ["night"] = "夜晚",
        ["raid"] = "袭击", ["pickup"] = "拾取", ["reward"] = "奖励", ["actionbar"] = "快捷栏",
        ["soil"] = "土", ["ef"] = "效果", ["difficult"] = "难度", ["justice"] = "正气", ["evil"] = "邪气",
        ["formula"] = "配方", ["buff"] = "增益", ["debuff"] = "负面", ["revive"] = "复活",
        ["engaged"] = "已装备", ["locked"] = "已锁定", ["type"] = "类型", ["index"] = "序号",
        ["id"] = "编号", ["cache"] = "", ["data"] = "", ["info"] = "", ["list"] = "", ["tb"] = "",
    };

    static readonly SearchValues<string> HighPriorityKeywords = SearchValues.Create(
    [
        "金币", "金钱", "货币", "硬币", "现金", "银元", "纸钱", "信用点", "宝石", "钻石", "水晶", "水银", "魔尘", "星尘", "属性点", "技能点", "学习点", "灵魂", "精华", "废料", "点数"
    ], StringComparison.Ordinal);

    static readonly SearchValues<string> SurvivalKeywords = SearchValues.Create(
    [
        "生命", "血量", "法力", "魔力", "精力", "耐力", "专注", "能量", "护盾", "护甲", "体力", "行动点", "行动步数", "移动力", "饥饿", "理智"
    ], StringComparison.Ordinal);

    static readonly SearchValues<string> CombatGrowthKeywords = SearchValues.Create(
    [
        "等级", "经验", "攻击", "防御", "伤害", "暴击", "力量", "敏捷", "智力", "体质", "气运", "闪避", "命中", "武力", "统率", "运气", "灵魂", "技能", "天赋", "属性点", "弹药", "速度", "冷却"
    ], StringComparison.Ordinal);

    static readonly SearchValues<string> ResourceInventoryKeywords = SearchValues.Create(
    [
        "背包", "仓库", "物品", "道具", "装备", "武器", "防具", "数量", "木材", "石材", "铁矿", "矿石", "燃料", "补给", "材料", "资源", "兵力", "士气", "忠诚"
    ], StringComparison.Ordinal);

    static readonly SearchValues<string> SecondaryBranches = SearchValues.Create(
        ["petcache", "petbag", "npccache", "monstercache", "skillcache", "mappos", "triggercache", "weather", "achievement", "warehouse", "equipcache",
         "/objects/", "/markers/", "/fogdata/", "visibilitymap", "/startsettings/", "/restartinfo/", "/previewoverride/", "/baninfodata/", "/aidata/", "/areas/", "/squads/", "/pool/", "/resourcesrequest/"], StringComparison.OrdinalIgnoreCase);
    static readonly SearchValues<string> PlayerBranches = SearchValues.Create(
        ["rolecache", "selfdata", "player", "hero", "heroes", "party", "/res/", "sides", "restype", "currency", "wallet"], StringComparison.OrdinalIgnoreCase);

    static readonly SearchValues<string> LowPriorityNoiseTokens = SearchValues.Create(
    [
        "guid", "uuid", "hash", "checksum", "version", "schema", "timestamp", "created", "modified",
        "savedat", "datetime", "camera", "rotation", "quaternion", "resolution", "fullscreen", "vsync",
        "windowed", "volume", "brightness", "gamma", "language", "locale", "subtitle", "tutorial", "telemetry"
    ], StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns true when a translated field label is still unresolved ("待判断" or "前缀 · 待判断").
    /// </summary>
    public static bool IsUnresolvedLabel(string? label) =>
        string.IsNullOrWhiteSpace(label)
        || string.Equals(label, "待判断", StringComparison.Ordinal)
        || label.EndsWith("· 待判断", StringComparison.Ordinal);

    static readonly Regex EmbeddedGuidRegex = new(
        @"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|(?<![0-9a-f])[0-9a-f]{32}(?![0-9a-f])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Walks the parsed save tree (or flattened leaf nodes) and extracts human-readable sibling names
    /// (e.g. character/item "name") and serializer dictionary entry keys ({ "$k", "$v" }) keyed by their branch path.
    /// </summary>
    public static Dictionary<string, string> BuildEntityNameMap(IReadOnlyList<SaveFieldNode> nodes)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        void Walk(IEnumerable<SaveFieldNode> list, string? outerOwner)
        {
            foreach (var node in list)
            {
                if (node.Children.Count == 0)
                {
                    if (EntityNameKeys.Contains(node.DisplayKey))
                    {
                        string cleaned = CleanEntityName(node.RawValue);
                        string? parent = ParentPathOf(node.Path);
                        if (cleaned.Length > 0 && !string.IsNullOrEmpty(parent) && !map.ContainsKey(parent))
                            map[parent] = cleaned;
                    }
                    continue;
                }
                string? nextOwner = outerOwner;
                SaveFieldNode? kvKey = null;
                SaveFieldNode? kvVal = null;
                string? fallbackType = null;
                bool hasQuantityChild = false;
                foreach (var child in node.Children)
                {
                    if (child.Children.Count == 0 && child.DisplayKey == "$k" && !string.IsNullOrWhiteSpace(child.RawValue))
                        kvKey = child;
                    else if (child.DisplayKey == "$v" && child.Children.Count > 0)
                        kvVal = child;
                    else if (child.Children.Count == 0 && EntityNameKeys.Contains(child.DisplayKey))
                    {
                        string cleaned = CleanEntityName(child.RawValue);
                        if (cleaned.Length > 0 && !map.ContainsKey(node.Path))
                        {
                            map[node.Path] = cleaned;
                            nextOwner ??= cleaned;
                            break;
                        }
                    }
                    else if (child.Children.Count == 0 && child.ValueType == "String"
                             && child.DisplayKey.Equals("type", StringComparison.OrdinalIgnoreCase))
                    {
                        string cleanedType = CleanEntityName(child.RawValue);
                        if (cleanedType.Length > 0) fallbackType = cleanedType;
                    }
                    else if (child.Children.Count == 0 && child.CanEdit
                             && (child.DisplayKey.Equals("amount", StringComparison.OrdinalIgnoreCase)
                                 || child.DisplayKey.Equals("count", StringComparison.OrdinalIgnoreCase)
                                 || child.DisplayKey.Equals("quantity", StringComparison.OrdinalIgnoreCase)))
                    {
                        hasQuantityChild = true;
                    }
                }
                if (fallbackType != null && hasQuantityChild && !map.ContainsKey(node.Path))
                {
                    string display = TranslateCompoundToken(fallbackType) ?? fallbackType;
                    map[node.Path] = display;
                    nextOwner ??= display;
                }
                if (kvKey != null && kvVal != null)
                {
                    string dictOwner = FormatDictionaryKeyOwner(kvKey.RawValue, outerOwner);
                    if (dictOwner.Length > 0)
                    {
                        map[kvVal.Path] = dictOwner;
                        // Outer entity owner (e.g. Player / GUID entity) propagates to inner component dictionaries.
                        string propagated = outerOwner ?? dictOwner;
                        Walk(kvVal.Children, propagated);
                        continue;
                    }
                }
                Walk(node.Children, nextOwner);
            }
        }
        Walk(nodes, null);
        return map;
    }

    static string FormatDictionaryKeyOwner(string rawKey, string? outerOwner)
    {
        string s = (rawKey ?? "").Trim().Trim('"');
        if (s.Length == 0 || s.Length > 96) return "";
        if (EmbeddedGuidRegex.Match(s) is { Success: true } guidMatch)
        {
            string shortId = guidMatch.Value[..6].ToLowerInvariant();
            return outerOwner == null ? $"对象 {shortId}" : outerOwner;
        }
        // Strip generic engine/serializer prefixes like "GO#", "Saveable_", trailing "#"
        string stripped = s;
        if (stripped.StartsWith("GO#", StringComparison.OrdinalIgnoreCase)) stripped = stripped[3..];
        stripped = stripped.Trim('#', '_', ' ');
        if (stripped.StartsWith("Saveable_", StringComparison.OrdinalIgnoreCase)) stripped = stripped[9..];
        if (stripped.StartsWith("SaveData_", StringComparison.OrdinalIgnoreCase)) stripped = stripped[9..];
        if (stripped.Length == 0) return outerOwner ?? "";

        string? zh = stripped.Equals("Player", StringComparison.OrdinalIgnoreCase) ? "玩家"
            : stripped.Equals("Hero", StringComparison.OrdinalIgnoreCase) ? "主角"
            : TranslateDictionaryModuleKey(stripped);

        if (outerOwner == null)
            return zh ?? (stripped.Length <= 24 ? stripped : "");
        if (string.IsNullOrWhiteSpace(zh))
            return outerOwner;
        // Avoid redundant module suffix like "玩家 · 玩家属性" or "对象 0315fa · 玩家属性"
        string cleanModule = zh.StartsWith("玩家", StringComparison.Ordinal) ? zh[2..].TrimStart('·', ' ') : zh;
        if (cleanModule.Length == 0 || outerOwner.Contains(cleanModule, StringComparison.Ordinal)
            || cleanModule is "属性" or "生命" or "数据")
            return outerOwner;
        return $"{outerOwner} · {cleanModule}";
    }

    static string? TranslateDictionaryModuleKey(string key)
    {
        string lower = key.ToLowerInvariant();
        if (lower.Contains("stamina") || lower.Contains("endurance")) return "耐力";
        if (lower.Contains("flow") || lower.Contains("focus")) return "专注";
        if (lower.Contains("mana") || lower.Contains("magic")) return "法力";
        if (lower.Contains("health") || lower.Contains("vital")) return "生命";
        if (lower.Contains("quickbar") || lower.Contains("hotbar")) return "快捷栏";
        if (lower.Contains("inventory") || lower.Contains("bag")) return "背包";
        if (lower.Contains("equip")) return "装备";
        if (lower.Contains("skill") || lower.Contains("talent")) return "技能";
        if (lower.Contains("quest")) return "任务";
        if (lower.Contains("achievement")) return "成就";
        if (lower.Contains("attributestat") || lower.Contains("playerstat")) return "属性";
        if (lower.Contains("transform") || lower.Contains("position")) return "位置";
        return TranslateCompoundToken(key);
    }

    static string? ParentPathOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        int sep = path.LastIndexOf('/');
        return sep > 0 ? path[..sep] : null;
    }

    /// <summary>
    /// Translates a save field node using sibling entity context, exact/prior dictionaries, and compound root
    /// decomposition. Preserves existing Chinese labels and never fabricates unknown meanings ("待判断").
    /// </summary>
    public static string TranslateField(
        SaveFieldNode field,
        IReadOnlyDictionary<string, string>? entityNames = null,
        Func<string, string?>? priorLookup = null,
        Func<string, string?>? fallbackLookup = null) =>
        TranslateCore(field, entityNames, priorLookup, fallbackLookup, null, null);

    // Per-document cache of context-free titles only. Never cache a field-value
    // fallback, owner name, path-derived qualifier or unresolved translation.
    public sealed class Batch(IReadOnlyDictionary<string,string>? entityNames = null,
        Func<string,string?>? priorLookup = null)
    {
        readonly Dictionary<string,string> titles = new(StringComparer.Ordinal);
        readonly Dictionary<string,string> tables = new(StringComparer.Ordinal);

        public string Translate(SaveFieldNode field, Func<string,string?>? fallbackLookup = null) =>
            TranslateCore(field, entityNames, priorLookup, fallbackLookup, titles, tables);
    }

    static string TranslateCore(SaveFieldNode field, IReadOnlyDictionary<string,string>? entityNames,
        Func<string,string?>? priorLookup, Func<string,string?>? fallbackLookup, Dictionary<string,string>? cache,
        Dictionary<string,string>? tables)
    {
        if (cache != null && cache.TryGetValue(field.DisplayKey, out string? title))
            return WithContext(field, entityNames, title, tables);
        if (!string.IsNullOrWhiteSpace(field.DisplayKey) && ContainsCjk(field.DisplayKey)
            && !ExactCompoundMap.ContainsKey(field.DisplayKey) && !HasKana(field.DisplayKey))
            return GameplayVocabulary.Lookup(field.DisplayKey, "zh-CN", compose:false) ?? field.DisplayKey;

        string key = CleanTechnicalKey(field.DisplayKey);
        if (HasKana(key) && !ExactCompoundMap.ContainsKey(key) && GameplayVocabulary.Lookup(key, "zh-CN") == null)
            return "待判断";
        string? leafZh = null;
        if (key.Length == 0)
            leafZh = GameplayVocabulary.Lookup(field.DisplayKey, "zh-CN", compose:false);
        if (key.Length > 0)
        {
            string? p = priorLookup?.Invoke(key);
            if (IsUsableZhLabel(p, key)) leafZh = StripGuessPrefix(p!);

            if (string.IsNullOrWhiteSpace(leafZh) && ExactCompoundMap.TryGetValue(key, out string? exact))
                leafZh = exact;

            leafZh ??= GameplayVocabulary.Lookup(field.DisplayKey, "zh-CN")
                ?? GameplayVocabulary.Lookup(key, "zh-CN");
            if (cache is { Count: < 4096 } && !string.IsNullOrWhiteSpace(leafZh))
                cache.Add(field.DisplayKey, leafZh);
            if (string.IsNullOrWhiteSpace(leafZh))
            {
                string? f = fallbackLookup?.Invoke(key);
                if (IsUsableZhLabel(f, key)) leafZh = StripGuessPrefix(f!);
            }
            if (string.IsNullOrWhiteSpace(leafZh))
                leafZh = TranslateCompoundToken(key);
        }

        return WithContext(field, entityNames, leafZh, tables);
    }

    // Most large tables are /collection/row/column. Cache the collection
    // translation alone, leaving the row identity and per-value fallback live.
    static string? TryRowLabel(SaveFieldNode field, string leaf, Dictionary<string,string> tables)
    {
        var path = field.Path.AsSpan();
        if (path.Length is < 6 or > 768 || path[0]!='/' || path.IndexOfAny('[','.', '"')>=0) return null;
        int split = path[1..].IndexOf('/') + 1;
        if (split <= 1) return null;
        var name = path[1..split];
        var rest = path[(split+1)..];
        int end = rest.IndexOf('/');
        if (end < 1 || name.Length>48 || !rest[(end+1)..].SequenceEqual(field.DisplayKey) ||
            !long.TryParse(rest[..end], out _) || name is "root" or "data" or "save" or "binary") return null;
        var lookup = tables.GetAlternateLookup<ReadOnlySpan<char>>();
        if (!lookup.TryGetValue(name, out string? prefix))
        {
            string token=name.ToString();
            if (!token.All(c=>char.IsLetterOrDigit(c) || c is '_' or '-')) return null;
            prefix = "推测：" + (TranslateCompoundToken(token) ?? token) + " #";
            if (tables.Count < 256) tables.Add(token,prefix);
        }
        return string.Concat(prefix,rest[..end]," · ",leaf);
    }

    // The path is stable even if the same component occurs several times.
    // Attribute names alone are not evidence of component ownership.
    static (string Group,string Term,bool Capacity,int Index)? Component(SaveFieldNode field)
    {
        if (!field.Path.Contains("/@",StringComparison.Ordinal) || ParentPathOf(field.Path) is not { } path)
            return null;
        string part=path[(path.LastIndexOf('/')+1)..];
        int index=0, begin=part.LastIndexOf('[');
        if (begin>0 && part.EndsWith(']') && int.TryParse(part.AsSpan(begin+1,part.Length-begin-2),out int n))
        {
            index=n;
            part=part[..begin];
        }
        if (!part.EndsWith("Component",StringComparison.OrdinalIgnoreCase)) return null;
        string group=EngineFieldNames.GameplayToken(part[..^9]) switch
        {
            "damagemodel" or "health" or "vital" or "vitals" or "life" or "damage" => "componentVitals",
            "wallet" or "currency" or "economy" or "purse" => "componentFunds",
            "ability" or "magic" or "mana" or "skill" or "energy" => "componentAbility",
            _ => ""
        };
        string token=EngineFieldNames.GameplayToken(field.DisplayKey);
        string? term=(group,token) switch
        {
            ("componentVitals","hp" or "health" or "currenthealth" or "currenthp" or "life" or "hitpoints") => "currentHealth",
            ("componentVitals","maxhp" or "maxhealth" or "hpmax" or "healthmax" or "maxhitpoints") => "maxHealth",
            ("componentFunds","money" or "gold" or "coins" or "balance" or "currency" or "cash") => "money",
            ("componentAbility","mana" or "mp" or "currentmana" or "currentmp") => "currentMana",
            ("componentAbility","maxmana" or "maxmp" or "manamax") => "maxMana",
            ("componentAbility","stamina" or "energy") => token,
            _ => null
        };
        return term==null ? null : (group,term,term.StartsWith("max",StringComparison.Ordinal),index);
    }

    static string? ComponentLabel(SaveFieldNode field,string lang,IReadOnlyDictionary<string,string>? owners)
    {
        if (Component(field) is not { } match || GameplayVocabulary.Lookup(match.Group,lang) is not { } group
            || GameplayVocabulary.Lookup(match.Term,lang) is not { } term) return null;
        string prefix=match.Index>0 ? $"{group} {match.Index+1}" : group;
        if (owners!=null)
            for (string? p=ParentPathOf(field.Path);p!=null;p=ParentPathOf(p))
                if (owners.TryGetValue(p,out var owner)) return owner+" · "+prefix+" · "+term;
        return prefix+" · "+term;
    }

    static string WithContext(SaveFieldNode field, IReadOnlyDictionary<string,string>? entityNames, string? leafZh,
        Dictionary<string,string>? tables)
    {
        if (ComponentLabel(field,"zh-CN",entityNames) is { } component) return "推测："+component;
        leafZh = EngineFieldNames.StatFor(field.Path,field.DisplayKey)?.Label("zh-CN") ?? leafZh;
        if (tables != null && entityNames is not { Count: > 0 } && !string.IsNullOrWhiteSpace(leafZh) &&
            TryRowLabel(field, leafZh, tables) is { } row) return row;
        if (StructuredLabel(field,"zh-CN",leafZh,entityNames) is { } contextual)
            return "推测：" + contextual;
        string? contextPrefix = ResolveContextPrefix(field.Path, field.DisplayKey, entityNames, leafZh);
        if (string.IsNullOrWhiteSpace(leafZh))
            return string.IsNullOrWhiteSpace(contextPrefix) ? "待判断" : $"{contextPrefix} · 待判断";

        string combined = !string.IsNullOrWhiteSpace(contextPrefix) && !leafZh.StartsWith(contextPrefix, StringComparison.Ordinal)
            ? $"{contextPrefix} · {leafZh}"
            : leafZh;
        return combined.StartsWith("推测", StringComparison.Ordinal) ? combined : "推测：" + combined;
    }

    // A view predicate only. Do not treat either a translated label or a player's name
    // as evidence that the underlying field can safely be written.
    public static bool IsPlayerOrCoreEditable(SaveFieldNode field, IReadOnlyDictionary<string,string>? owners = null)
    {
        if (!EligibleScalar(field, owners, out bool player)) return false;
        string key = CleanTechnicalKey(field.DisplayKey);
        if (Component(field)!=null || EngineFieldNames.StatFor(field.Path,field.DisplayKey)!=null) return true;
        string known = ExactCompoundMap.GetValueOrDefault(key) ?? GameplayVocabulary.Lookup(key,"zh-CN")
            ?? (ContainsCjk(field.DisplayKey) ? field.DisplayKey : "");
        return known.AsSpan().ContainsAny(SurvivalKeywords) || known.AsSpan().ContainsAny(HighPriorityKeywords)
            || known.AsSpan().ContainsAny(CombatGrowthKeywords) || known.AsSpan().ContainsAny(ResourceInventoryKeywords)
            || player && known.Length>0;
    }

    internal static bool EligibleScalar(SaveFieldNode field, IReadOnlyDictionary<string,string>? owners, out bool player)
    {
        player = false;
        if (!field.CanEdit || IsMetadata(field.Path) || field.DisplayKey.StartsWith('$') ||
            field.Path.AsSpan().ContainsAny(SecondaryBranches) || EmbeddedGuidRegex.IsMatch(field.Path))
            return false;
        string type = field.ValueType;
        if (!(type.Contains("Int",StringComparison.OrdinalIgnoreCase) || type.Contains("Float",StringComparison.OrdinalIgnoreCase)
            || type.Contains("Double",StringComparison.OrdinalIgnoreCase) || type.Contains("Bool",StringComparison.OrdinalIgnoreCase)
            || type is "Number" or "Byte" or "SByte" or "Decimal" or "REAL" or "Real" or "Single"))
            return false;

        foreach (var range in field.Path.AsSpan().SplitAny("/.[]".AsSpan()))
        {
            var part = field.Path.AsSpan()[range];
            if (part.StartsWith("npc",StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith("enemy",StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith("monster",StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith("world",StringComparison.OrdinalIgnoreCase) ||
                part.Equals("pet",StringComparison.OrdinalIgnoreCase)) return false;
            player |= part.Equals("Player",StringComparison.OrdinalIgnoreCase) ||
                part.Equals("Hero",StringComparison.OrdinalIgnoreCase) || part.Equals("PlayerData",StringComparison.OrdinalIgnoreCase)
                || part.Equals("SelfData",StringComparison.OrdinalIgnoreCase);
        }
        if (owners is { Count: > 0 })
        {
            for (string? p = ParentPathOf(field.Path); !string.IsNullOrEmpty(p); p = ParentPathOf(p))
            {
                if (!owners.TryGetValue(p, out var owner)) continue;
                if (owner.StartsWith("对象 ",StringComparison.Ordinal) || owner.StartsWith("NPC",StringComparison.OrdinalIgnoreCase)
                    || owner.StartsWith("Enemy",StringComparison.OrdinalIgnoreCase) || EmbeddedGuidRegex.IsMatch(owner)) return false;
                player |= owner is "玩家" or "主角" || owner.StartsWith("玩家 ·",StringComparison.Ordinal)
                    || owner.StartsWith("主角 ·",StringComparison.Ordinal);
            }
        }
        string key = CleanTechnicalKey(field.DisplayKey);
        if (key.Length == 0 || key is "id" or "index" or "flags" or "key" or "seed" or "counter"
            || key.EndsWith("index",StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>
    /// Computes a deterministic gameplay-first priority score for sorting editable save rows.
    /// Higher score sorts earlier.
    /// </summary>
    public static int ComputePriorityScore(SaveFieldNode field, string translatedLabel)
    {
        int score = field.CanEdit ? 100 : 0;
        if (IsMetadata(field.Path))
            score -= 45;

        string vt = field.ValueType;
        bool isNumeric = vt.Contains("Int", StringComparison.OrdinalIgnoreCase)
            || vt.Contains("Float", StringComparison.OrdinalIgnoreCase)
            || vt.Contains("Double", StringComparison.OrdinalIgnoreCase)
            || vt.Contains("Number", StringComparison.OrdinalIgnoreCase)
            || vt.Equals("Byte", StringComparison.OrdinalIgnoreCase)
            || vt.Equals("SByte", StringComparison.OrdinalIgnoreCase);
        if (isNumeric) score += 20;

        if (!string.IsNullOrWhiteSpace(translatedLabel) && !translatedLabel.EndsWith("待判断", StringComparison.Ordinal))
        {
            score += 15;
            if (translatedLabel.AsSpan().ContainsAny(SurvivalKeywords)) score += 65;
            else if (translatedLabel.AsSpan().ContainsAny(HighPriorityKeywords)) score += 60;
            else if (translatedLabel.AsSpan().ContainsAny(CombatGrowthKeywords)) score += 52;
            else if (translatedLabel.AsSpan().ContainsAny(ResourceInventoryKeywords)) score += 42;
        }

        // Strongly prioritize player-owned / resource-currency branches over secondary NPC/Pet/Skill/Map sub-objects,
        // and demote zero-valued secondary stats and anonymous GUID world entities so real player stats always surface first.
        bool isAnonymousGuidEntity = translatedLabel.StartsWith("推测：对象 ", StringComparison.Ordinal)
            || translatedLabel.StartsWith("对象 ", StringComparison.Ordinal);
        bool isExplicitPlayerOwner = !isAnonymousGuidEntity && (translatedLabel.StartsWith("推测：玩家 ·", StringComparison.Ordinal)
            || translatedLabel.StartsWith("推测：主角 ·", StringComparison.Ordinal)
            || translatedLabel.StartsWith("玩家 ·", StringComparison.Ordinal)
            || translatedLabel.StartsWith("主角 ·", StringComparison.Ordinal));
        bool isSecondaryBranch = isAnonymousGuidEntity || field.Path.AsSpan().ContainsAny(SecondaryBranches);
        bool isPlayerOrCurrencyBranch = isExplicitPlayerOwner || (!isSecondaryBranch && field.Path.AsSpan().ContainsAny(PlayerBranches));

        if (isNumeric && field.CanEdit && !isSecondaryBranch && !IsMetadata(field.Path)
            && EngineFieldNames.StatFor(field.Path,field.DisplayKey) is { } stat)
            score += stat.Bonus ? 25 : 45;
        if (isNumeric && field.CanEdit && Component(field) is { } part && !isSecondaryBranch && !IsMetadata(field.Path))
        {
            bool other = field.Path.Split('/').Any(s=>s.StartsWith("enemy",StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("npc",StringComparison.OrdinalIgnoreCase) || s.StartsWith("monster",StringComparison.OrdinalIgnoreCase));
            if (other || EmbeddedGuidRegex.IsMatch(field.Path)) score-=80;
            else score+=part.Capacity ? 24 : 62;
        }
        if (isExplicitPlayerOwner) score += 75;
        else if (isPlayerOrCurrencyBranch) score += 35;
        else if (isAnonymousGuidEntity) score -= 55;
        else if (isSecondaryBranch) score -= 28;

        bool isZeroVal = field.RawValue is "0" or "0.0" or "-0" or "false";
        bool isUnsetSentinel = field.RawValue is "-1" or "-1.0";
        if (isUnsetSentinel) score -= 18;
        else if (isZeroVal && isSecondaryBranch) score -= 25;
        else if (isZeroVal) score -= 8;

        if (field.DisplayKey.Equals("id", StringComparison.OrdinalIgnoreCase)
            || field.DisplayKey.Equals("type", StringComparison.OrdinalIgnoreCase))
            score -= 20;
        else if (field.DisplayKey.EndsWith("Type", StringComparison.Ordinal)
            || (field.DisplayKey.Length > 4 && field.DisplayKey.StartsWith("type", StringComparison.OrdinalIgnoreCase) && char.IsAsciiLetterUpper(field.DisplayKey[4])))
            score -= 40;

        return score;
    }

    internal static bool IsMetadata(string path)
    {
        string compact = path.Replace("_", "").Replace("-", "");
        return compact.AsSpan().ContainsAny(LowPriorityNoiseTokens)
            || compact.EndsWith("/crc32", StringComparison.OrdinalIgnoreCase) || compact.EndsWith("/filetime", StringComparison.OrdinalIgnoreCase);
    }

    public static string LocalizeKnownField(SaveFieldNode field, string original, string? languageCode,
        IReadOnlyDictionary<string, string>? entityNames = null)
    {
        var lang = TrainerFieldLocalization.NormalizeLanguage(languageCode);
        if (lang == "zh-CN") return original;
        if (ComponentLabel(field,lang,entityNames) is { } component) return component;
        string? title = EngineFieldNames.StatFor(field.Path,field.DisplayKey)?.Label(lang)
            ?? GameplayVocabulary.Lookup(field.DisplayKey, lang)
            ?? GameplayVocabulary.Lookup(CleanTechnicalKey(field.DisplayKey), lang);
        if (StructuredLabel(field,lang,title,entityNames) is { } contextual) return contextual;
        if (title == null)
        {
            if (lang == "zh-TW" && !IsUnresolvedLabel(original))
                return TrainerFieldLocalization.ToTraditionalChinese(original);
            // Never leak Chinese "推测：" prefix into non-Chinese locales.
            if (original.StartsWith("推测：", StringComparison.Ordinal))
            {
                string rest = original["推测：".Length..].Trim();
                string prefix = lang switch
                {
                    "zh-TW" => "推測：",
                    "ja-JP" => "推定：",
                    "ko-KR" => "추정: ",
                    "ru-RU" => "Предп.: ",
                    "es-ES" => "Inferido: ",
                    _ => "Inferred: "
                };
                if (lang == "zh-TW") return prefix + TrainerFieldLocalization.ToTraditionalChinese(rest);
                return prefix + (rest.Any(c => c >= '\u4E00' && c <= '\u9FFF') ? CleanTechnicalKey(field.DisplayKey) : rest);
            }
            return original;
        }
        // Preserve the actual sibling/entity name when several save objects share a key.
        string? parent = ParentPathOf(field.Path);
        if (parent != null && entityNames != null && entityNames.TryGetValue(parent, out string? owner))
            return owner + " · " + title;
        return title;
    }

    // Structural labels are display-only. The cache always holds a context-free
    // leaf, never an entity, row number, member path or collection subscript.
    static string? StructuredLabel(SaveFieldNode field, string lang, string? leaf,
        IReadOnlyDictionary<string,string>? owners)
    {
        string path = field.Path;
        if (path.Length is 0 or > 768 || path.IndexOfAny(['[','.', '/']) < 0) return null;
        if (path.StartsWith('/') && path.IndexOf('/',1)<0 && !path.Contains('.') && !path.Contains('[')) return null;
        if (owners is { Count: > 0 })
        {
            for (string? p = ParentPathOf(path); !string.IsNullOrEmpty(p); p = ParentPathOf(p))
                if (owners.ContainsKey(p)) return null;
        }
        string? Term(string s) => GameplayVocabulary.Lookup(s,lang);
        var parts = path.Split('/',StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is 0 or > 48) return null;
        var tokens = new List<string>();
        bool structured = false;
        foreach (var part in parts)
        {
            // Preserve a whole bracketed section and its optional quoted identifiers.
            if (part.StartsWith('[') && part.IndexOf(']') is int close && close > 1)
            {
                tokens.Add(part[1..close]);
                if (close+1 < part.Length) tokens.AddRange(part[(close+1)..].Split('.',StringSplitOptions.RemoveEmptyEntries));
                structured = true;
            }
            else if (part.Contains('.') && !part.Contains('"') && !part.StartsWith('.'))
            {
                tokens.AddRange(part.Split('.',StringSplitOptions.RemoveEmptyEntries));
                structured = true;
            }
            else tokens.Add(part);
        }
        if (tokens.Count is < 2 or > 48) return null;
        string raw = tokens[^1];
        string? operation = null;
        if (raw.Length >= 2 && raw[0] is '+' or '-' or '.' && raw.AsSpan(1).IndexOfAnyExceptInRange('0','9') < 0)
        {
            operation = raw[0]+"["+raw[1..]+"]";
            tokens.RemoveAt(tokens.Count-1);
            raw = tokens[^1];
            structured = true;
        }
        else if (raw.Length > 3 && raw[0] is '+' or '-' or '.' && raw.IndexOf('[') is int ix && ix > 1 && raw.EndsWith(']'))
        {
            operation = raw[0]+raw[ix..];
            raw = raw[1..ix];
            structured = true;
        }
        var hints = new List<string>(2);
        for (int i=tokens.Count-2; i>=0 && hints.Count<2; i--)
        {
            string token=tokens[i], index="";
            if (token.StartsWith('$')) continue;
            if (long.TryParse(token, out _))
            {
                if (i == 0 || long.TryParse(tokens[i - 1], out _) || tokens[i - 1].StartsWith('$')) continue;
                string prevClean = tokens[i - 1].TrimStart('_');
                if (prevClean.Equals("root", StringComparison.OrdinalIgnoreCase)
                    || prevClean.Equals("data", StringComparison.OrdinalIgnoreCase)
                    || prevClean.Equals("save", StringComparison.OrdinalIgnoreCase)
                    || prevClean.Equals("binary", StringComparison.OrdinalIgnoreCase)
                    || prevClean.Equals("objectdict", StringComparison.OrdinalIgnoreCase))
                    continue;
                index = " #"+token;
                token = tokens[--i];
                structured = true;
            }
            else if (token.IndexOf('[') is int start && start>0 && token.EndsWith(']') &&
                long.TryParse(token.AsSpan(start+1,token.Length-start-2),out _))
            {
                index = " #"+token[(start+1)..^1];
                token = token[..start];
                structured = true;
            }
            string cleanToken = token.TrimStart('_');
            string? hint;
            if (token.StartsWith("sub_resource ",StringComparison.Ordinal) || token == "sub_resource" ||
                token.StartsWith("node ",StringComparison.Ordinal))
            {
                structured = true;
                hint = Term(token.StartsWith("node ",StringComparison.Ordinal) ? "sceneNode" : "subResource");
                int id = token.IndexOf(" id=\"",StringComparison.Ordinal);
                if (id < 0) id = token.IndexOf(" name=\"",StringComparison.Ordinal);
                if (id >= 0)
                {
                    int begin = token.IndexOf('"',id)+1, end=token.IndexOf('"',begin);
                    if (end>begin && end-begin<=64) hint += " "+token[begin..end];
                }
            }
            else if (token == "store" && path.Contains("store.",StringComparison.Ordinal)) hint = Term("storeScope");
            else if (cleanToken.Equals("root", StringComparison.OrdinalIgnoreCase)
                || cleanToken.Equals("data", StringComparison.OrdinalIgnoreCase)
                || cleanToken.Equals("save", StringComparison.OrdinalIgnoreCase)
                || cleanToken.Equals("binary", StringComparison.OrdinalIgnoreCase)
                || cleanToken.Equals("objectdict", StringComparison.OrdinalIgnoreCase)) continue;
            else hint = lang == "zh-CN" ? TranslateCompoundToken(token) : Term(token);
            if (hint == null && (index.Length != 0 || path.StartsWith('[')) && token.Length<=48 &&
                token.All(c => char.IsLetterOrDigit(c) || c is '_' or '-')) hint=token;
            if (hint != null) hints.Insert(0,hint+index);
        }
        if (!structured) return null;
        bool qualified = operation != null || field.DisplayKey.Contains('.') || field.DisplayKey.StartsWith('[');
        if (!qualified && raw != field.DisplayKey) return null;
        string? label = qualified ? Term(raw) ?? leaf : leaf;
        if (string.IsNullOrWhiteSpace(label)) return null;
        if (operation != null) label += " "+operation;
        if (hints.Count == 0) return label;
        hints.Add(label);
        return string.Join(" · ",hints);
    }

    public static string? TranslateCompoundToken(string rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return null;
        string cleaned = CleanTechnicalKey(rawToken);
        if (cleaned.Length == 0) return null;
        if (ExactCompoundMap.TryGetValue(cleaned, out string? exact)) return exact;

        if (GameplayVocabulary.Lookup(cleaned, "zh-CN") is { } label) return label;
        var parts = SplitIdentifierWords(cleaned);
        if (parts.Count > 1 && ExactCompoundMap.TryGetValue(string.Concat(parts), out var compound)) return compound;
        if (parts.Count == 0) return null;

        var translated = new List<string>(parts.Count);
        int matchedCount = 0;
        bool hasMax = false, hasMin = false, hasCur = false, hasRate = false;
        var coreParts = new List<string>();

        foreach (string w in parts)
        {
            if (w.Length == 1 && (w[0] is 'm' or 'b' or 'i' or 'f' or 'u' or 'n' or 's' or 'k')) continue;
            if (WordZh.TryGetValue(w, out string? zh))
            {
                matchedCount++;
                if (w is "max" or "maximum" or "cap") hasMax = true;
                else if (w is "min" or "minimum") hasMin = true;
                else if (w is "cur" or "current") hasCur = true;
                else if (w is "rate" or "chance") hasRate = true;
                else if (!coreParts.Contains(zh)) coreParts.Add(zh);
                translated.Add(zh);
            }
        }

        if (matchedCount == 0) return null;
        // Require at least half of non-trivial parts to match so unrelated identifiers aren't mistranslated
        int nonTrivial = parts.Count(p => p.Length >= 2 && !p.All(char.IsDigit));
        if (nonTrivial > 0 && matchedCount * 2 < nonTrivial) return null;

        if (coreParts.Count == 0) return matchedCount == nonTrivial ? string.Join("", translated.Distinct()) : null;
        var sb = new StringBuilder();
        if (hasCur) sb.Append("当前");
        foreach (string c in coreParts.Take(3)) sb.Append(c);
        if (hasMax && !sb.ToString().EndsWith("上限", StringComparison.Ordinal)) sb.Append("上限");
        else if (hasMin && !sb.ToString().EndsWith("下限", StringComparison.Ordinal)) sb.Append("下限");
        if (hasRate && !sb.ToString().EndsWith("率", StringComparison.Ordinal)) sb.Append("率");
        return sb.ToString();
    }

    static string? ResolveContextPrefix(
        string path,
        string leafKey,
        IReadOnlyDictionary<string, string>? entityNames,
        string? leafZh)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        // 1. Prefer closest ancestor that carries a sibling entity name (e.g. "Arthur", "Iron Sword", "玩家 · 背包")
        if (entityNames is { Count: > 0 })
        {
            string probe = path;
            while (true)
            {
                int slash = probe.LastIndexOf('/');
                if (slash <= 0) break;
                probe = probe[..slash];
                if (entityNames.TryGetValue(probe, out string? entityName) && !string.IsNullOrWhiteSpace(entityName))
                {
                    // Preserve array/slot index between the owning container and the leaf (e.g. /_items/0/3/Amount -> "玩家 · 背包 #3")
                    // so repeated inventory/equipment list slots stay distinguishable instead of showing identical names.
                    int leafSlash = path.LastIndexOf('/');
                    if (leafSlash > probe.Length + 1)
                    {
                        var mid = path.AsSpan(probe.Length + 1, leafSlash - probe.Length - 1);
                        int lastSep = mid.LastIndexOf('/');
                        var lastSeg = lastSep >= 0 ? mid[(lastSep + 1)..] : mid;
                        if (lastSeg.Length is >= 1 and <= 6 && long.TryParse(lastSeg, out _))
                            return $"{entityName} #{lastSeg}";
                    }
                    return entityName;
                }
            }
        }

        // 2. Otherwise, if leaf is generic (e.g. "amount", "value", "max", "hp") or unmapped, derive concise parent context
        bool leafIsGeneric = string.IsNullOrWhiteSpace(leafZh) || GenericLeafKeys.Contains(CleanTechnicalKey(leafKey));
        if (!leafIsGeneric) return null;

        var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length < 2) return null;

        var hints = new List<string>();
        for (int i = segs.Length - 2; i >= 0 && hints.Count < 2; i--)
        {
            string seg = segs[i];
            if (seg.All(char.IsDigit))
            {
                if (i > 0 && TranslateCompoundToken(segs[i - 1]) is { Length: > 0 } parentZh)
                {
                    hints.Insert(0, $"{parentZh} #{seg}");
                    i--;
                }
                continue;
            }
            if (seg.Equals("root", StringComparison.OrdinalIgnoreCase)
                || seg.Equals("data", StringComparison.OrdinalIgnoreCase)
                || seg.Equals("save", StringComparison.OrdinalIgnoreCase)
                || seg.Equals("binary", StringComparison.OrdinalIgnoreCase))
                continue;
            string? zh = ContainsCjk(seg) ? seg : TranslateCompoundToken(seg);
            if (!string.IsNullOrWhiteSpace(zh) && !hints.Contains(zh))
                hints.Insert(0, zh);
        }
        return hints.Count > 0 ? string.Join(" · ", hints) : null;
    }

    static string CleanEntityName(string raw)
    {
        string s = (raw ?? "").Trim().Trim('"');
        if (s.Length is < 1 or > 32) return "";
        if (s.Equals("null", StringComparison.OrdinalIgnoreCase)
            || s.Equals("none", StringComparison.OrdinalIgnoreCase)
            || s.Equals("true", StringComparison.OrdinalIgnoreCase)
            || s.Equals("false", StringComparison.OrdinalIgnoreCase)
            || s.Equals("default", StringComparison.OrdinalIgnoreCase))
            return "";
        if (GuidRegex.IsMatch(s) || s.Contains('\\') || s.Contains('/')) return "";
        if (s.All(c => char.IsDigit(c) || c == '-' || c == '.')) return "";
        return s;
    }

    static string CleanTechnicalKey(string raw)
    {
        string s = (raw ?? "").Trim();
        if (s.Length == 0) return "";
        // Strip leading array brackets or common C++/Unity/Unreal prefixes like m_, k_, s_, _
        while (s.StartsWith('_')) s = s[1..];
        if (s.Length > 2 && s[1] == '_' && s[0] is 'm' or 'M' or 'k' or 'K' or 's' or 'S' or 'g' or 'G')
            s = s[2..];
        if (s.Length > 3 && s.StartsWith("fl", StringComparison.Ordinal) && char.IsUpper(s[2]))
            s = s[2..];
        else if (s.Length > 2 && s[0] is 'b' or 'i' or 'f' or 'u' or 'n' && char.IsUpper(s[1]))
            s = s[1..];
        return s.Trim();
    }

    static List<string> SplitIdentifierWords(string token)
    {
        var words = new List<string>();
        var sb = new StringBuilder();
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (c is '_' or '-' or '.' or ' ' or '[' or ']' or ':')
            {
                if (sb.Length > 0) { words.Add(sb.ToString().ToLowerInvariant()); sb.Clear(); }
                continue;
            }
            if (i > 0 && sb.Length > 0 && char.IsUpper(c))
            {
                char prev = token[i - 1];
                if (char.IsLower(prev) || char.IsDigit(prev)
                    || (char.IsUpper(prev) && i + 1 < token.Length && char.IsLower(token[i + 1])))
                {
                    words.Add(sb.ToString().ToLowerInvariant());
                    sb.Clear();
                }
            }
            sb.Append(c);
        }
        if (sb.Length > 0) words.Add(sb.ToString().ToLowerInvariant());
        return words;
    }

    static bool HasKana(string s) => s.Any(c => c is >= '\u3040' and <= '\u30ff');

    static bool ContainsCjk(string s) => s.Any(c => c is >= '\u3400' and <= '\u9fff');

    static bool IsUsableZhLabel(string? s, string rawKey) =>
        !string.IsNullOrWhiteSpace(s)
        && !s.Equals(rawKey, StringComparison.OrdinalIgnoreCase)
        && !s.EndsWith("待译", StringComparison.Ordinal)
        && !s.Equals("待判断", StringComparison.Ordinal)
        && ContainsCjk(s);

    static string StripGuessPrefix(string s) =>
        s.StartsWith("推测：", StringComparison.Ordinal) ? s[3..]
        : s.StartsWith("推测:", StringComparison.Ordinal) ? s[3..] : s;
}
