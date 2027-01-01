// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;

namespace CheatL.GodotProbe;

internal sealed record LuaPlayerFieldClue(string Label, int Priority, AttributeMeaning? Meaning, bool IsTentative = false);

// Sorting clues for an already linked player table. Names do not grant ownership or application.
internal static class LuaPlayerFieldClues
{
    static readonly HashSet<string> InventoryScopes = new(StringComparer.Ordinal)
    {
        "inventory", "bag", "backpack", "resources", "materials", "wallet", "currencies"
    };
    static readonly HashSet<string> InventoryCollections = new(StringComparer.Ordinal)
    {
        "items", "stacks", "stackables", "quantities", "amounts", "entries", "materials", "currencies", "resources", "balances"
    };
    static readonly HashSet<string> PointNames = new(StringComparer.Ordinal)
    {
        "availabletalentpoints", "unspenttalentpoints", "availableskillpoints", "unspentskillpoints",
        "availableattributepoints", "unspentattributepoints"
    };
    static readonly HashSet<string> RuntimeScopes = new(StringComparer.Ordinal)
    {
        "health", "life", "hitpoints", "hp", "stamina", "endurance", "mana", "energy", "shield",
        "combat", "movement", "locomotion", "attributes", "stats", "progression", "experience", "revival", "revives"
    };
    static readonly HashSet<string> GenericNames = new(StringComparer.Ordinal)
    {
        "current", "currentvalue", "value", "amount", "count", "quantity", "qty", "capacity", "max", "maximum", "limit",
        "default", "cost", "price", "total", "base", "scale", "multiplier", "factor", "progress", "remaining",
        "item", "items", "stack", "stacks", "size", "number", "data", "entry", "entries", "state", "flags", "type", "index",
        "length", "slot", "key", "time", "timer", "elapsed", "timestamp", "version", "generation", "seed", "frame", "tick"
    };

    internal static LuaPlayerFieldClue? Classify(string path, string name, Lua546MemoryReader.Value value)
    {
        if (path.Length > 192 || name.Length is < 1 or > 49
            || value.Tag is not (Lua546MemoryReader.IntegerTag or Lua546MemoryReader.FloatTag))
            return null;
        var parts = path.Length == 0 ? [] : path.Split('.');
        if (parts.Length > 6 || parts.Any(part => !IsSegment(part) || IsExcluded(part)))
            return null;
        string token = EngineFieldNames.Normalize(name);
        bool namedPoints = PointNames.Contains(token);
        string lexicalName = namedPoints && name.StartsWith('_') ? name[1..] : name;
        if (!IsSegment(lexicalName) || IsExcluded(name)) return null;

        var scopes = parts.Select(EngineFieldNames.Normalize).ToArray();
        string parent = scopes.Length == 0 ? "" : scopes[^1];
        double numeric = value.Number();
        if (!double.IsFinite(numeric)) return null;
        bool nonnegative = numeric >= 0;
        bool count = nonnegative && (value.Tag == Lua546MemoryReader.IntegerTag
            || numeric <= 9_007_199_254_740_992d && numeric == Math.Truncate(numeric));
        bool current = token is "current" or "currentvalue" or "value";
        bool health = parent is "health" or "life" or "hitpoints" or "hp" or "healthstats";
        var kind = value.Tag == Lua546MemoryReader.IntegerTag ? NumberKind.Int64 : NumberKind.Float64;
        var healthRole = EngineFieldNames.HealthRoleClue(path.Length == 0 ? name : path + "." + name, kind);

        if (nonnegative && (healthRole == HealthNameClue.Current || health && current))
            return Known("当前生命", 0, "M-0232");
        if (numeric > 0 && (healthRole == HealthNameClue.EffectiveMaximum
            || health && token is "effectivemax" or "effectivemaximum" or "effectivecap" or "effectivecapacity"))
            return Known("有效生命上限", 1, "M-0233", "total_cache");
        if (numeric > 0 && (token is "basemaxhealth" or "basehealthcap" or "basehpmax"
            || health && token is "basemax" or "basemaximum" or "basecapacity"))
            return Known("基础生命上限", 6, "M-0233", "source");
        if (numeric > 0 && (token is "maxhealth" or "maximumhealth" or "maxhp" or "healthcap"
            || health && token is "max" or "maximum" or "capacity" or "cap"))
            return Tentative("生命上限字段", 35);
        if (nonnegative && token is "health" or "hp" or "hitpoints")
            return Tentative("生命字段", 46);

        if (nonnegative && (token is "currentstamina" or "stamina" or "currentendurance"
            || current && parent is "stamina" or "endurance"))
            return Known("当前体力", 8, "M-0007");
        if (numeric > 0 && (token is "maxstamina" or "maximumstamina" or "staminacap"
            || parent is "stamina" or "endurance" && token is "max" or "maximum" or "capacity"))
            return Known("体力上限字段", 18, "M-0007", "source");
        if (nonnegative && (token is "mana" or "currentmana" or "energy" or "currentenergy" or "currentmp"
            || current && parent is "mana" or "energy" or "mp"))
            return Known(token.EndsWith("energy", StringComparison.Ordinal) || parent == "energy" ? "当前能量" : "当前法力", 10, "M-0008");
        if (numeric > 0 && (token is "maxmana" or "maxmp" or "maxenergy" or "manacap" or "energycap"
            || parent is "mana" or "energy" or "mp" && token is "max" or "maximum" or "capacity"))
            return Known(token.Contains("energy", StringComparison.Ordinal) || parent == "energy" ? "能量上限字段" : "法力上限字段", 19, "M-0008", "source");
        if (nonnegative && (token is "shield" or "currentshield" || current && parent == "shield"))
            return Known("当前护盾", 12, "M-0004");
        if (count && token is "revivesremaining" or "remainingrevives" or "resurrectionsremaining" or "remaininglives")
            return Known("剩余复活次数", 13, "M-0122");
        if (count && token is "revivecount" or "resurrectioncount" or "revives" or "lives")
            return Tentative("复活次数", 42);
        if (count && (EngineFieldNames.IsMoney(token) || token is "goldbalance" or "coinbalance" or "currentgold" or "cash"
            || parent is "wallet" or "currencies" && token is "balance" or "currentbalance"))
            return Known(token is "gold" or "goldbalance" or "currentgold" or "coin" or "coins" or "coinbalance" ? "金币" : "游玩货币",
                15, "M-0065");

        if (count && scopes.Length > 0)
        {
            if (IsStackCountKey(name))
            {
                bool namedItem = scopes.Length >= 2
                    && (IsInventoryScope(scopes[^2])
                        || InventoryCollections.Contains(scopes[^2]) && scopes.Take(scopes.Length - 2).Any(IsInventoryScope)
                        || scopes.Length >= 3 && IsInventoryScope(scopes[^3]) && IsQuantityKey(scopes[^2]));
                if (namedItem && IsQuantityKey(parent)) return Quantity(parts[^1]);
            }
            else if ((IsInventoryScope(parent) || InventoryCollections.Contains(parent) && scopes[..^1].Any(IsInventoryScope))
                && IsQuantityKey(token))
            {
                return Quantity(name);
            }
        }

        if (count && token is "level" or "playerlevel" or "characterlevel")
            return Known("角色等级", 30, "M-0026");
        if (count && namedPoints)
        {
            string label = token.EndsWith("talentpoints", StringComparison.Ordinal) ? "可用天赋点"
                : token.EndsWith("skillpoints", StringComparison.Ordinal) ? "可用技能点" : "可用属性点";
            return Known(label, 29, "M-0033");
        }
        if (nonnegative && token is "xp" or "experience" or "currentxp" or "currentexperience")
            return Known("经验", 31, "M-0027");
        if (health && token is "armor" or "armour" or "maxarmor" or "maxarmour")
            return null;
        if (token is "armor" or "armour" or "defense" or "defence")
            return Known("护甲与防御", 33, "M-0005");
        if (numeric > 0 && IsDirectOutgoingDamageMultiplier(path, name))
            return Known("出手伤害倍率", 24, "M-0012", "source");
        if (nonnegative && token is "attackpower" or "attackdamage" or "weapondamage")
            return Known("攻击伤害", 34, "M-0012");
        if (nonnegative && token is "damage" or "critdamage" or "critchance" or "criticalchance" or "attackspeed")
            return Tentative(name, 63);
        if (nonnegative && token is "movespeed" or "movementspeed" or "walkspeed" or "runspeed")
            return Known("移动速度", 38, "M-0126");
        if (nonnegative && token is "basemovespeed" or "basemovementspeed" or "basewalkspeed" or "baserunspeed")
            return Known(token is "basewalkspeed" ? "基础行走速度" : token is "baserunspeed" ? "基础奔跑速度" : "基础移动速度",
                54, "M-0126", "source");
        if (token is "baseluck")
            return Known("基础幸运", 57, "M-0029", "source");
        if (count && token is "maxuses" or "maximumuses" && parent is "consumable" or "potions" or "charges")
            return Known("使用次数上限字段", 58, "M-0010", "source");

        return Math.Abs(numeric) <= 1e12 && token.Length >= 4 && !GenericNames.Contains(token)
            && !token.EndsWith("duration", StringComparison.Ordinal) && !token.EndsWith("decaytime", StringComparison.Ordinal)
            && !token.EndsWith("pct", StringComparison.Ordinal) && !token.EndsWith("modifier", StringComparison.Ordinal)
            && scopes.Any(RuntimeScopes.Contains) ? Tentative(name, 90) : null;
    }

    static LuaPlayerFieldClue Known(string label, int priority, string concept, string role = "current_state") =>
        new(label, priority, new(concept, role, "current_object", Basis: "adapter_contract"));

    internal static int InventoryKeyPriority(string item)
    {
        string token = EngineFieldNames.Normalize(item);
        if (EngineFieldNames.IsMoney(token) || token is "cash" or "credits" or "tokens")
            return 0;
        return 1 + Math.Min(5, item.Count(character => character is '_' or '-') + item.Length / 12);
    }

    static LuaPlayerFieldClue Quantity(string item) => new($"{item} 数量", 51 + InventoryKeyPriority(item), FeatureVocabulary.OwnedQuantity);

    internal static bool IsStackCountKey(string name) => EngineFieldNames.Normalize(name) is
        "count" or "amount" or "quantity" or "qty" or "stackcount" or "stacksize" or "numitems";

    internal static bool IsDirectOutgoingDamageMultiplier(string path, string name)
    {
        if (EngineFieldNames.Normalize(name) is not ("outgoingdamagemultiplier" or "damagedealtmultiplier"))
            return false;
        var parts = path.Split('.');
        return parts is [var group, var component]
            && EngineFieldNames.Normalize(group) == "components"
            && EngineFieldNames.Normalize(component) is "combat" or "combatstats";
    }

    static LuaPlayerFieldClue Tentative(string label, int priority) => new($"推测：{label}", priority, null, true);

    static bool IsSegment(string name) => name.Length is >= 1 and <= 48 && char.IsLetter(name[0])
        && name.All(character => char.IsLetterOrDigit(character) || character == '_');

    static bool IsInventoryScope(string token) => InventoryScopes.Contains(token)
        || token.StartsWith("inventory", StringComparison.Ordinal) || token.EndsWith("inventory", StringComparison.Ordinal);

    static bool IsQuantityKey(string token) => token.Length >= 2 && !GenericNames.Contains(token)
        && !InventoryCollections.Contains(token) && !IsInventoryScope(token)
        && !EngineFieldNames.IsActivity(token) && token is not ("maxstack" or "stacklimit" or "stacksize" or "occupied" or "occupancy");

    static bool IsExcluded(string name)
    {
        string token = EngineFieldNames.Normalize(name);
        return EngineFieldNames.IsNonLiveScope(name)
            || token is "id" or "uid" or "guid" or "handle" or "pointer" or "address" or "index" or "entityindex" or "netid"
                or "slot" or "slotindex" or "frame" or "framenumber" or "tick" or "tickcount" or "seed" or "version"
                or "generation" or "timestamp" or "flags" or "bits" or "mask" or "hash" or "size" or "status" or "pvpmode"
                or "revision" or "serial" or "sequence" or "lifetime" or "profileref" or "slotcount"
                or "kind" or "type" or "key" or "enum" or "timer" or "elapsed" or "duration" or "clock"
                or "ui" or "hud" or "widget" or "view" or "panel" or "overlay" or "display" or "mirror"
                or "renderer" or "healthbar" or "statusbar"
                or "owner" or "equipment" or "merchant" or "vendor" or "shop" or "enemy" or "npc"
            || token.StartsWith("debug", StringComparison.Ordinal) || token.StartsWith("cache", StringComparison.Ordinal)
            || token.StartsWith("config", StringComparison.Ordinal) || token.StartsWith("template", StringComparison.Ordinal)
            || token.StartsWith("default", StringComparison.Ordinal) || token.StartsWith("hud", StringComparison.Ordinal)
            || token.StartsWith("display", StringComparison.Ordinal) || token.StartsWith("preview", StringComparison.Ordinal)
            || token.StartsWith("total", StringComparison.Ordinal) || token.StartsWith("lastupdate", StringComparison.Ordinal)
            || token.EndsWith("mirror", StringComparison.Ordinal) || token.EndsWith("cache", StringComparison.Ordinal)
            || token.EndsWith("config", StringComparison.Ordinal) || token.EndsWith("template", StringComparison.Ordinal)
            || token.EndsWith("preview", StringComparison.Ordinal) || token.EndsWith("widget", StringComparison.Ordinal)
            || token.EndsWith("hud", StringComparison.Ordinal) || token.EndsWith("healthbar", StringComparison.Ordinal)
            || token.EndsWith("viewmodel", StringComparison.Ordinal) || token.EndsWith("price", StringComparison.Ordinal)
            || token.EndsWith("cost", StringComparison.Ordinal) || token.EndsWith("guid", StringComparison.Ordinal)
            || token.EndsWith("index", StringComparison.Ordinal) || token.EndsWith("timestamp", StringComparison.Ordinal)
            || name.EndsWith("Id", StringComparison.Ordinal) || name.EndsWith("ID", StringComparison.Ordinal)
            || name.EndsWith("_id", StringComparison.OrdinalIgnoreCase);
    }
}
