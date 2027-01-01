using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// This holdout is fixed by the audit source. Its examples are general gameplay vocabulary
// from distinct usage contexts and are never selected from an input catalog or its receipts.
internal static class L0PriorQualityVocabulary
{
    internal const string UnknownOwner = "l0audit_owner_unknown";
    internal const string UnknownEngine = "l0audit_engine_unknown";
    internal static readonly (string Engine, string Owner, string[] Positives)[] Suites =
    [
        ("godot", "characterbody2d",
         ["health", "max_health", "stamina", "move_speed", "jump_height", "gravity", "damage", "armor", "attack_speed",
          "cooldown", "coins", "experience", "level", "wave", "score", "lives", "mana", "critical_chance", "pickup_range", "knockback"]),
        ("unity", "monobehaviour",
         ["current_health", "max_hp", "player_health", "m_health", "stamina", "time_scale", "movement_speed", "jump_force", "ammo",
          "reload_speed", "currency", "inventory_slots", "mana", "poise", "critical_rate", "skill_points", "attack_power", "credits", "gems", "carry_weight"]),
        ("unreal", "gameusersettings",
         ["health", "max_health", "stamina", "fuel", "battery", "armor", "movement_speed", "jump_z_velocity", "time_dilation",
          "max_walk_speed", "sprint_speed", "fall_damage", "recoil", "ammo", "durability", "inventory_capacity", "gold", "crafting_cost", "weight", "loot_rate"]),
        ("save", "",
         ["health", "max_hp", "money", "gold", "experience", "level", "skill_points", "inventory_slots", "stack_size",
          "ammo", "unlocked_recipes", "lives", "score", "mana", "max_mana", "stamina", "checkpoint", "quest_progress", "earned_currency", "play_time"])
    ];

    internal static readonly string[] Noise =
    [
        "id", "index", "ptr", "hash", "version", "width", "height", "timestamp", "uuid", "temp", "flag", "data", "value", "count",
        "size", "name", "guid", "path", "type", "objectid", "instanceid", "offset", "address", "pointer", "handle", "alignment",
        "stride", "capacity", "flags", "raw", "reserved", "padding", "buffer", "checksum", "crc", "key", "label", "tag", "group",
        "format", "extension", "schema", "build", "revision", "serial", "positionindex", "arrayindex", "parentid", "resourceid",
        "fileid", "elementid", "bitmask", "metadata", "blob", "recordid", "texturewidth"
    ];

    internal static readonly IReadOnlyDictionary<string, string[]> OfficialOwners = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["godot"] = ["object", "node", "node2d", "node3d", "reference", "refcounted", "resource", "control", "canvasitem",
            "spatial", "kinematicbody", "kinematicbody2d", "characterbody2d", "characterbody3d", "rigidbody2d", "rigidbody3d",
            "animationplayer", "timer", "camera2d", "camera3d", "area2d", "area3d", "sprite2d"],
        ["unity"] = ["object", "gameobject", "component", "behaviour", "monobehaviour", "scriptableobject", "transform",
            "charactercontroller", "rigidbody", "rigidbody2d", "animator", "camera", "collider", "collider2d"],
        ["unreal"] = ["object", "uobject", "actor", "aactor", "pawn", "apawn", "character", "acharacter", "controller",
            "playercontroller", "gamemodebase", "gamestatebase", "playerstate", "actorcomponent", "scenecomponent",
            "charactermovementcomponent", "gameinstance", "gameusersettings", "worldsettings", "world"]
    };

    internal static bool IsOfficialOwner(string engine, string owner)
    {
        if (owner == "*") return true;
        string family = engine is "unity_il2cpp" or "unity_mono" ? "unity" : engine;
        return OfficialOwners.TryGetValue(family, out var owners) && owners.Contains(owner, StringComparer.Ordinal);
    }

    static readonly string[] Ranged = ["shotgun", "rifle", "pistol", "sniper", "submachinegun"];
    static readonly string[] Melee = ["swing", "swingrate", "swingdamage", "slash", "stab", "parry"];
    static readonly string[] Elements = ["fire", "ice", "poison", "lightning"];
    static readonly string[] Metadata = ["fontkerning", "savepath", "networkport", "layoutdpi", "buildtimestamp"];

    internal static bool IsSuspiciousCombination(string field) =>
        Ranged.Any(prefix => field.StartsWith(prefix, StringComparison.Ordinal) && Melee.Contains(field[prefix.Length..]))
        || Elements.Any(prefix => field.StartsWith(prefix, StringComparison.Ordinal) && Metadata.Contains(field[prefix.Length..]));
}

internal sealed record L0AuditPolicy(string Sha256, string[] ProtectedKeys, string[] ProtectedTitles)
{
    const string ProtectedKeySetSha256 = "2ae6c42f1e79a4900af8057e6568540a5b5c06693e6685b28ea564c38d32e13e";
    const int MaximumBytes = 64 * 1024;

    internal static L0AuditPolicy Load(string path)
    {
        string localPath = L0PriorQualityGate.CheckLocalFile(path);
        using var file = File.Open(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("policy_size_outside_contract");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        ReadOnlyMemory<byte> json = bytes;
        if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) json = bytes.AsMemory(3);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schema", out var schema) || schema.GetString() != "cheatl.l0_audit_policy/1" ||
            !root.TryGetProperty("protected_keys", out var keys) || !root.TryGetProperty("protected_titles", out var titles))
            throw new InvalidDataException("policy_schema_outside_contract");
        string[] keyList = ReadList(keys, 76, 76).Select(key => key.ToLowerInvariant()).Order(StringComparer.Ordinal).ToArray();
        if (keyList.Any(key => key.Length != 64 || !key.All(Uri.IsHexDigit)) ||
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', keyList) + "\n"))) != ProtectedKeySetSha256)
            throw new InvalidDataException("protected_lineage_set_mismatch");
        string[] titleList = ReadList(titles, 5, 256).Select(TitleKey).ToArray();
        if (titleList.Any(title => title.Length is < 4 or > 100) || titleList.Distinct(StringComparer.Ordinal).Count() != titleList.Length)
            throw new InvalidDataException("title_policy_invalid");
        return new(Convert.ToHexStringLower(SHA256.HashData(bytes)), keyList, titleList);
    }

    internal static string TitleKey(string input) =>
        string.Concat(input.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Where(char.IsLetterOrDigit));

    static string[] ReadList(JsonElement value, int minimum, int maximum)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < minimum || value.GetArrayLength() > maximum)
            throw new InvalidDataException("policy_list_outside_contract");
        return value.EnumerateArray().Select(entry => entry.GetString() is { Length: > 0 and <= 192 } text
            && !text.Any(char.IsControl) ? text : throw new InvalidDataException("policy_entry_invalid")).ToArray();
    }
}
