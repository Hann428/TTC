// SPDX-License-Identifier: GPL-3.0-or-later
using static CheatL.Core.EngineFieldNames;

namespace CheatL.GodotProbe;

internal static class Godot4LinkedFieldNames
{
    internal const int CurrentHealthRank = 70;
    internal const int MaximumHealthRank = 69;

    // Only exact ClassDB names qualify. A custom class may extend a utility class
    // and declare its own useful properties even if the inherited ones are omitted.
    internal static bool IsUtilityClass(string name) => name is
        "Sprite2D" or "Sprite3D" or "AnimatedSprite2D" or "AnimatedSprite3D"
        or "CollisionShape2D" or "CollisionShape3D" or "CollisionPolygon2D" or "CollisionPolygon3D"
        or "Label" or "Label3D" or "RichTextLabel" or "TextureRect" or "ColorRect" or "Timer" or "SceneTreeTimer"
        or "AudioStreamPlayer" or "AudioStreamPlayer2D" or "AudioStreamPlayer3D"
        or "GPUParticles2D" or "GPUParticles3D" or "CPUParticles2D" or "CPUParticles3D"
        or "Light2D" or "PointLight2D" or "DirectionalLight2D" or "LightOccluder2D"
        or "Light3D" or "DirectionalLight3D" or "OmniLight3D" or "SpotLight3D"
        or "Polygon2D" or "Line2D" or "MeshInstance2D" or "MeshInstance3D"
        or "VisibleOnScreenNotifier2D" or "VisibleOnScreenNotifier3D" or "Camera2D" or "Camera3D"
        or "AnimationPlayer" or "AnimationTree" or "Marker2D" or "Marker3D" or "RemoteTransform2D" or "RemoteTransform3D";

    internal static bool IsEngineBaseClass(string name) => IsUtilityClass(name) || name is
        "Object" or "RefCounted" or "Resource" or "Node" or "CanvasItem" or "CanvasLayer" or "Node2D" or "Node3D"
        or "Control" or "Container" or "BaseButton" or "Button" or "Range" or "ProgressBar" or "TextureProgressBar"
        or "Panel" or "PanelContainer" or "BoxContainer" or "HBoxContainer" or "VBoxContainer" or "GridContainer"
        or "MarginContainer" or "CenterContainer" or "ScrollContainer" or "Window" or "Viewport" or "SubViewport"
        or "SceneTree" or "VisualInstance3D" or "GeometryInstance3D" or "SpriteBase3D" or "AnimationMixer"
        or "CollisionObject2D" or "CollisionObject3D" or "PhysicsBody2D" or "PhysicsBody3D"
        or "CharacterBody2D" or "CharacterBody3D" or "RigidBody2D" or "RigidBody3D"
        or "StaticBody2D" or "StaticBody3D" or "AnimatableBody2D" or "AnimatableBody3D" or "Area2D" or "Area3D";

    internal static bool IncludeNativeProperty(string declaringClass, string name)
        => !IsEngineBaseClass(declaringClass)
            || Token(name) is not ("angle" or "range" or "speed" or "energy" or "level" or "year") && Describe(name).Rank > 0;

    internal readonly record struct Description(string Title, int Rank, string? NamedScope)
    {
        internal string Group => Rank >= 50 ? "核心状态" : Rank > 0 ? "主要" : "待判断";

        internal string Label(string? wrapperScope)
        {
            if (Rank == 0) return "待判断";
            string? scope = wrapperScope ?? NamedScope;
            return scope == null ? $"推测：{Title}" : $"推测：{Title}（{scope}）";
        }
    }

    static string Token(string member)
        => Normalize(member.StartsWith("m_", StringComparison.OrdinalIgnoreCase) ? member[2..] : member);

    static int InitialPrefixLength(string token) => token.StartsWith("base", StringComparison.Ordinal) ? 4
        : token.StartsWith("init", StringComparison.Ordinal) ? 4
        : token.StartsWith("default", StringComparison.Ordinal) ? 7 : 0;

    internal static bool IsInitial(string member)
    {
        string token = Token(member);
        int prefix = InitialPrefixLength(token);
        return prefix > 0 && token.Length > prefix;
    }

    internal static string SemanticKey(string member, string? ownerPath = null)
    {
        string token = Token(member);
        if (token.StartsWith("modified", StringComparison.Ordinal)) token = token[8..];
        else if (IsInitial(member)) token = token[InitialPrefixLength(token)..];
        if (token == "speed" && IsWeaponLikeOwner(ownerPath)) return "attackspeed";
        return token switch
        {
            "maximumhealth" or "maxhealth" or "healthmax" or "maxhp" or "maximumhp" or "maxhitpoints" => "maxhealth",
            "regen" or "regeneration" or "healthregen" or "healthregeneration" or "regenerationpersecond"
                or "healthregenpersecond" or "healthregenerationpersecond" => "regeneration",
            "defense" or "defence" or "defensevalue" or "defencevalue" => "defense",
            "block" or "blockvalue" or "blockstrength" => "blockvalue",
            "critchance" or "criticalchance" or "critrate" or "criticalrate" => "critchance",
            "critbonus" or "criticalbonus" or "critmultiplier" or "criticalmultiplier" => "critbonus",
            "range" or "attackrange" or "meleerange" or "weaponrange" => "range",
            "angle" or "attackangle" or "meleeangle" or "spreadangle" => "angle",
            "attackspeed" or "emitspeed" or "attackrate" or "firerate" or "swingspeed" => "attackspeed",
            "speed" or "currentspeed" or "movementspeed" or "movespeed" or "walkspeed" or "walkingspeed" => "movespeed",
            _ => token
        };
    }

    static bool IsWeaponLikeOwner(string? ownerPath)
    {
        if (string.IsNullOrEmpty(ownerPath)) return false;
        string normalized = Normalize(ownerPath);
        return normalized.Contains("weapon", StringComparison.Ordinal)
            || normalized.Contains("emitter", StringComparison.Ordinal)
            || normalized.Contains("gun", StringComparison.Ordinal)
            || normalized.Contains("attack", StringComparison.Ordinal);
    }

    internal static Description Describe(string member, string? ownerPath = null)
    {
        string token = Token(member);
        bool modified = token.StartsWith("modified", StringComparison.Ordinal);
        if (modified) token = token[8..];
        bool baseValue = IsInitial(member);
        if (baseValue) token = token[InitialPrefixLength(token)..];
        var (title, rank) = token switch
        {
            "speed" when IsWeaponLikeOwner(ownerPath) => ("攻击速度", 36),
            "health" or "hp" when baseValue => ("生命", 59),
            "health" or "hp" or "currenthealth" or "currenthp" or "currenthitpoints" => ("当前生命", CurrentHealthRank),
            "maximumhealth" or "maxhealth" or "healthmax" or "maxhp" or "maximumhp" or "maxhitpoints" => ("最大生命", MaximumHealthRank),
            "regen" or "regeneration" or "healthregen" or "healthregeneration" or "regenerationpersecond"
                or "healthregenpersecond" or "healthregenerationpersecond" => ("生命回复", 67),
            "shield" or "currentshield" or "maxshield" or "shieldcapacity" => ("护盾", 65),
            "stamina" or "currentstamina" or "maxstamina" or "staminacapacity" or "endurance" => ("耐力", 64),
            "mana" or "currentmana" or "maxmana" or "manacapacity" or "mp" or "currentmp" => ("法力", 63),
            "energy" or "currentenergy" or "maxenergy" => ("能量", 63),
            "ammo" or "currentammo" or "maxammo" or "ammunition" or "ammocount" => ("弹药", 62),
            "magazine" or "magazineammo" => ("弹匣弹药", 62),
            "magazinesize" or "magazinecapacity" => ("弹匣容量", 62),
            "move" or "speed" or "currentspeed" or "movementspeed" or "movespeed" or "walkspeed" or "walkingspeed"
                or "runspeed" or "runningspeed" => ("移动速度", 61),
            "experience" or "currentexperience" or "totalexperience" or "xp" or "currentxp" or "exp" or "currentexp" => ("经验", 58),
            "level" or "currentlevel" or "playerlevel" or "characterlevel" or "lvl" => ("等级", 57),
            "gold" or "money" or "coin" or "coins" or "currency" or "credits" or "currentcurrency" => ("货币", 56),
            "lives" or "currentlives" or "remaininglives" or "livesleft" => ("剩余生命数", 55),
            "defense" or "defence" or "defensevalue" or "defencevalue" => ("防御力", 40),
            "armor" or "armour" or "armorvalue" or "armourvalue" => ("护甲", 39),
            "block" or "blockvalue" or "blockstrength" => ("格挡强度", 38),
            "blockchance" or "blockrate" => ("格挡率", 38),
            "damage" or "attackdamage" or "dmg" or "damagevalue" => ("攻击伤害", 37),
            "meleedamage" => ("近战伤害", 37),
            "rangeddamage" => ("远程伤害", 37),
            "attackspeed" or "emitspeed" or "attackrate" or "firerate" or "swingspeed" => ("攻击速度", 36),
            "critchance" or "criticalchance" or "critrate" or "criticalrate" => ("暴击率", 35),
            "critdamage" or "criticaldamage" => ("暴击伤害", 34),
            "critbonus" or "criticalbonus" => ("暴击加成", 34),
            "critmultiplier" or "criticalmultiplier" => ("暴击倍率", 34),
            "range" or "attackrange" or "meleerange" or "weaponrange" => ("攻击范围", 33),
            "angle" or "attackangle" or "meleeangle" or "spreadangle" => ("攻击角度", 32),
            "multiattack" or "multiattackcount" or "multiemittimes" or "multishot" or "multistrike" => ("多重攻击", 31),
            "emitcount" or "projectilecount" => ("发射数量", 31),
            "cooldown" or "cooldownremaining" or "attackcooldown" or "skillcooldown" or "abilitycooldown" or "cd" => ("冷却", 30),
            "pickuprange" or "pickupradius" or "pickupdistance" or "collectrange" or "collectionradius"
                or "magnetrange" or "magnetradius" => ("拾取范围", 29),
            "abilityslots" or "abilityslotcount" or "skillslots" or "skillslotcount" => ("技能槽位", 28),
            "elementaldamage" => ("元素伤害", 27),
            "elementalresistance" => ("元素抗性", 27),
            "experiencegain" or "expgain" or "xpgain" or "xpmult" or "xpmultiplier" or "experiencemultiplier" => ("经验获取倍率", 28),
            "area" or "radius" or "arearadius" or "effectradius" => ("作用范围", 28),
            "knockback" or "knockbackstrength" or "knockbackforce" => ("击退", 28),
            "pierce" or "piercecount" or "piercing" or "piercingcount" => ("穿透", 28),
            "spawndelay" or "respawndelay" or "respawntime" or "respawninterval" => ("敌人重生间隔", 28),
            "spawnrate" or "respawnrate" or "enemyspawnrate" => ("敌人刷新速率", 28),
            "maxenemies" or "maximumenemies" or "maxenemycount" => ("最大敌人数量", 28),
            "holydamage" or "holystrength" or "holypower" or "judgmentdamage" or "judgementdamage"
                or "judgedamage" or "judgmentstrength" or "judgementstrength" or "judgmentpower" or "judgementpower" => ("神圣／审判伤害", 27),
            "corruptdamage" or "corruptiondamage" or "corruptstrength" or "corruptionstrength"
                or "corruptpower" or "corruptionpower" => ("腐败伤害", 27),
            "burndamage" or "burnstrength" or "burnpower" or "firestrength" or "firepower" => ("燃烧伤害", 27),
            "firedamage" or "burnchance" => ("火焰伤害／效果", 27),
            "froststrength" or "frostpower" or "icestrength" or "icepower" or "coldstrength" or "coldpower" => ("冰霜伤害", 27),
            "icedamage" or "frostdamage" or "colddamage" or "freezechance" => ("冰霜伤害／效果", 27),
            "sparkstrength" or "sparkpower" or "lightningstrength" or "lightningpower" or "shockstrength" or "shockpower" => ("雷电伤害", 27),
            "lightningdamage" or "shockdamage" or "sparkdamage" or "shockchance" => ("雷电伤害／效果", 27),
            "poisonstrength" or "poisonpower" or "toxicstrength" or "toxicpower" => ("毒素伤害", 27),
            "poisondamage" or "toxicdamage" or "poisonchance" => ("毒素伤害／效果", 27),
            "decaydamage" or "decaystrength" or "decaypower" => ("衰减伤害", 27),
            "luck" or "luckvalue" => ("幸运", 26),
            "score" or "currentscore" or "runscore" or "points" => ("得分", 25),
            "pickupcount" or "collectiblecount" => ("拾取数量", 24),
            _ => ("", 0)
        };
        return new(title, rank, baseValue ? "基础" : modified ? "修正后" : null);
    }
}
