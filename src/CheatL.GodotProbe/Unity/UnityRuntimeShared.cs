// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe.Unity;

internal enum UnityContainerKind : byte
{
    None = 0,
    List = 1,
    Dictionary = 2
}

internal sealed record UnityContainerBinding(
    UnityContainerKind Kind,
    ulong ContainerSlotAddress,
    ulong ExpectedContainerClassOrVTable,
    int ItemsOrEntriesFieldOffset,
    int SizeOrCountFieldOffset,
    ulong ExpectedArrayClassOrVTable,
    int ElementIndex,
    int ElementStride,
    int HashCodeOffset = -1,
    bool HashCodeIsUnsigned = false,
    int NextOffset = -1,
    int KeyOffset = -1,
    int ValueOffset = -1,
    int ExpectedKey = 0,
    string? KeyEnumName = null);

internal static partial class UnityMonoRuntimeDiscovery
{
    internal const byte MonoTypeChar = 0x03;
    internal const byte MonoTypeI1 = 0x04;
    internal const byte MonoTypeU1 = 0x05;
    internal const byte MonoTypeI2 = 0x06;
    internal const byte MonoTypeU2 = 0x07;
    internal const byte MonoTypeValueType = 0x11;

    static readonly HashSet<string> UnambiguousBuiltinGameplayToggles = new(StringComparer.Ordinal)
    {
        "godmode", "isgodmode",
        "invincible", "isinvincible", "cheatinvincible",
        "onehitkill", "onehitkills", "instakill",
        "infinitehp", "infinitehealth", "infiniteammo", "hasinfiniteammo",
        "infiniteenergy", "hasinfiniteenergy", "infinitestamina", "hasinfinitestamina",
        "infinitemana", "hasinfinitemana", "infiniteflow", "hasinfiniteflow",
        "infinitepoise", "hasinfinitepoise",
        "infinitereroll", "infinitebanish", "infiniteseal", "infiniteskip", "infiniterefresh",
        "unlimitedreroll", "unlimitedbanish",
        "infiniteresources", "isinfiniteresources", "infiniteresource",
        "ignorecost", "ignorecostcheat", "ignorecostcheatenabled",
        "nocost", "freebuild", "freebuilding", "freebuildingupgrades",
        "noresearchcost", "donotrequireparentresearch",
        "novillagerupkeep", "noanimalupkeep", "noupkeep", "nobuildingdamage",
        "unlocktimescale", "allowcheatkeys",
        "nomaintenance", "nomaintenancecost",
        "buildingsdonothavemaintenancecost", "unitsdonothavemaintenancecost",
        "nocooldown", "unlockall", "noclip",
        "abundantpickups", "alwayslifesteal", "alwaysdodge",
        "alwaysweaponcrit", "alwaysattributecrit",
        "fullconsole", "devconsole", "cheatmode", "cheatmodeenabled"
    };

    static readonly HashSet<string> ExcludedCheatClassBoolFields = new(StringComparer.Ordinal)
    {
        "enablelog", "debuglog", "showfps", "showui",
        "isinitialized", "enabled", "active"
    };

    internal static string NormalizeToggleFieldName(string fieldName)
    {
        string s = fieldName.Trim();
        int lastDot = s.LastIndexOf('.');
        if (lastDot >= 0 && lastDot + 1 < s.Length)
            s = s[(lastDot + 1)..];
        if (s.StartsWith("m_", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("s_", StringComparison.OrdinalIgnoreCase))
        {
            s = s[2..];
        }
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsAsciiLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    internal static bool IsBuiltinGameplayToggle(string? className, string? fieldName, string? targetType)
    {
        if (!string.Equals(targetType, "Bool", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(fieldName))
            return false;
        string norm = NormalizeToggleFieldName(fieldName);
        if (norm.Length == 0)
            return false;
        bool isRewardActionToggle = norm is "infinitereroll" or "infinitebanish" or "infiniteseal"
            or "infiniteskip" or "infiniterefresh" or "unlimitedreroll" or "unlimitedbanish";
        bool isDebugToolClass = !string.IsNullOrWhiteSpace(className)
            && className.Contains("debug", StringComparison.OrdinalIgnoreCase)
            && !className.Contains("cheat", StringComparison.OrdinalIgnoreCase);
        if (isDebugToolClass)
            return false;
        if (!string.IsNullOrWhiteSpace(className) && !isRewardActionToggle && InferUnityClassTopology(className) == "tool")
            return false;
        if (UnambiguousBuiltinGameplayToggles.Contains(norm))
            return true;

        if (!string.IsNullOrWhiteSpace(className))
        {
            string clsLow = className.ToLowerInvariant();
            if (clsLow.Contains("cheatmgr", StringComparison.Ordinal)
                || clsLow.Contains("cheats", StringComparison.Ordinal)
                || clsLow.Contains("gamecheat", StringComparison.Ordinal)
                || (clsLow.StartsWith("cheat_", StringComparison.Ordinal)
                    && !clsLow.Contains("cam", StringComparison.Ordinal)
                    && !clsLow.Contains("gui", StringComparison.Ordinal)
                    && !clsLow.Contains("bar", StringComparison.Ordinal)
                    && !clsLow.Contains("show", StringComparison.Ordinal)
                    && !clsLow.Contains("hide", StringComparison.Ordinal)
                    && !clsLow.Contains("stop", StringComparison.Ordinal)
                    && !clsLow.Contains("noclip", StringComparison.Ordinal)))
            {
                return !ExcludedCheatClassBoolFields.Contains(norm) && !IsVisualOrAudioNoiseField(fieldName)
                    && !norm.Contains("reload", StringComparison.Ordinal);
            }
        }
        return false;
    }

    internal static bool IsGenericListClass(string? className, string? ns) =>
        string.Equals(className, "List`1", StringComparison.Ordinal)
        && (string.IsNullOrEmpty(ns) || string.Equals(ns, "System.Collections.Generic", StringComparison.Ordinal));

    internal static bool IsGenericDictionaryClass(string? className, string? ns) =>
        string.Equals(className, "Dictionary`2", StringComparison.Ordinal)
        && (string.IsNullOrEmpty(ns) || string.Equals(ns, "System.Collections.Generic", StringComparison.Ordinal));

    static readonly HashSet<string> ReactiveScalarWrapperNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ReactiveProperty", "ReadOnlyReactiveProperty",
        "IntReactiveProperty", "FloatReactiveProperty", "DoubleReactiveProperty",
        "LongReactiveProperty", "BoolReactiveProperty", "ByteReactiveProperty",
        "BindableProperty", "ObservableValue", "ObservableProperty",
        "TrackedValue", "LiveData",
        "NetworkVariable", "SyncedValue", "SyncVar",
        "ModifiableInt", "ModifiableFloat", "ModifiableValue",
        "FloatVariable", "IntVariable", "FloatReference", "IntReference",
        "StatValue", "ClampedFloat", "ClampedInt"
    };

    internal static bool IsReactiveScalarWrapperClass(string? className)
    {
        if (string.IsNullOrWhiteSpace(className)) return false;
        int tick = className.IndexOf('`');
        string stem = tick > 0 ? className[..tick] : className;
        return ReactiveScalarWrapperNames.Contains(stem);
    }

    static readonly string[] CustomScalarWrapperClassSuffixes =
    [
        "Number", "Value", "Stat", "Counter", "Holder", "Variable", "Reference",
        "Property", "Prop", "Metric", "Gauge", "Amount"
    ];

    static readonly string[] NonScalarWrapperClassFragments =
    [
        "List", "Dictionary", "HashSet", "Queue", "Stack", "Array", "Collection",
        "Transform", "GameObject", "Text", "TMP_", "Image", "Sprite", "Material",
        "Color", "Renderer", "Collider", "Animator", "Audio", "Canvas", "Rect",
        "Button", "Slider", "Toggle", "Dropdown", "Camera", "Prefab", "Manager",
        "Controller", "System", "Service", "Pool", "Config", "Table", "Database",
        "Factory", "Tween", "Effect", "Particle", "Tooltip", "Dialogue", "View",
        "Panel", "Screen", "Menu", "Window", "HealthBar", "ProgressBar", "Bar"
    ];

    static readonly string[] GameplayStatWrapperFieldStems =
    [
        "money", "gold", "coin", "currency", "credit", "health", "hp", "life",
        "mana", "mp", "stamina", "shield", "armor", "energy", "ammo", "charge",
        "level", "exp", "xp", "score", "point", "power", "attack", "damage",
        "defense", "speed", "crit", "luck", "gem", "crystal", "soul", "essence",
        "food", "wood", "stone", "iron", "reroll", "ascension", "dice"
    ];

    internal static bool IsPotentialCustomScalarWrapper(string? fieldName, string? childClassName)
    {
        if (string.IsNullOrWhiteSpace(childClassName) || string.IsNullOrWhiteSpace(fieldName))
            return false;
        int tick = childClassName.IndexOf('`');
        string stem = tick > 0 ? childClassName[..tick] : childClassName;
        foreach (string bad in NonScalarWrapperClassFragments)
        {
            if (stem.Contains(bad, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (GuidedDiscoveryHints.IsGuidedWrapperClass(childClassName))
            return true;
        foreach (string suffix in CustomScalarWrapperClassSuffixes)
        {
            if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        string fLow = fieldName.ToLowerInvariant();
        foreach (string stat in GameplayStatWrapperFieldStems)
        {
            if (fLow.Contains(stat, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static bool IsDistinctGameplayScalarName(string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName)) return false;
        string s = fieldName.TrimStart('_').ToLowerInvariant();
        if (s.StartsWith("m_", StringComparison.Ordinal)) s = s[2..];
        return s is "health" or "hp" or "maxhealth" or "maxhp" or "mana" or "mp" or "maxmana"
            or "stamina" or "shield" or "armor" or "gold" or "money" or "coins" or "ammo"
            or "damage" or "attack" or "defense" or "speed" or "movespeed" or "level" or "exp" or "xp";
    }

    internal static int ScoreWrapperScalarValueFieldName(string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName)) return 0;
        string s = fieldName.Trim();
        if (s.StartsWith("m_", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        s = s.TrimStart('_').ToLowerInvariant();
        return s switch
        {
            "value" or "currentvalue" or "internalvalue" or "rawvalue" => 100,
            "number" or "currentnumber" => 95,
            "num" or "count" or "cur" or "current" or "val" or "amount" => 85,
            "basevalue" or "initialvalue" => 50,
            _ => 0
        };
    }

    internal static bool IsResourceStockDictionary(string effectiveBase, string ownerClsName)
    {
        string fLow = effectiveBase.TrimStart('_').ToLowerInvariant();
        string oLow = ownerClsName.ToLowerInvariant();
        if (fLow.Contains("capacity", StringComparison.Ordinal) || fLow.Contains("custom", StringComparison.Ordinal)
            || fLow.Contains("agree", StringComparison.Ordinal) || fLow.Contains("type", StringComparison.Ordinal)
            || fLow.Contains("order", StringComparison.Ordinal) || fLow.Contains("price", StringComparison.Ordinal)
            || fLow.Contains("cost", StringComparison.Ordinal) || fLow.Contains("cache", StringComparison.Ordinal)
            || fLow.Contains("lock", StringComparison.Ordinal) || fLow.Contains("tip", StringComparison.Ordinal)
            || fLow.Contains("unlock", StringComparison.Ordinal) || fLow.Contains("state", StringComparison.Ordinal))
            return false;
        if (fLow is "res" or "resources" or "items" or "goods" or "stock" or "materials" or "currencies" or "supplies" or "inventory" or "bag")
            return true;
        if (fLow.Contains("resource", StringComparison.Ordinal) || fLow.Contains("inventory", StringComparison.Ordinal)
            || fLow.Contains("currency", StringComparison.Ordinal) || fLow.Contains("stock", StringComparison.Ordinal)
            || fLow.Contains("goods", StringComparison.Ordinal) || fLow.Contains("material", StringComparison.Ordinal))
            return true;
        return (oLow.Contains("store", StringComparison.Ordinal) || oLow.Contains("warehouse", StringComparison.Ordinal)
                || oLow.Contains("storage", StringComparison.Ordinal) || oLow.Contains("inventory", StringComparison.Ordinal)
                || oLow.Contains("treasury", StringComparison.Ordinal) || oLow.Contains("resource", StringComparison.Ordinal))
            && (fLow.Contains("res", StringComparison.Ordinal) || fLow.Contains("item", StringComparison.Ordinal)
                || fLow.Contains("count", StringComparison.Ordinal) || fLow.Contains("amount", StringComparison.Ordinal)
                || fLow.Contains("num", StringComparison.Ordinal));
    }

    internal static bool ShouldExpandDictionary(
        string effectiveBase,
        string? keyEnumName,
        string ownerClsName,
        string? parentClassName,
        ulong count)
    {
        if (count == 0) return false;
        if (string.IsNullOrEmpty(keyEnumName) && count <= 96 && IsResourceStockDictionary(effectiveBase, ownerClsName))
            return true;
        if (count > 64) return false;
        ulong nameFilterLen = Math.Min(count, 16UL);
        if (ShouldExpandPrimitiveArray(effectiveBase, ownerClsName, parentClassName, nameFilterLen))
            return true;
        if (!string.IsNullOrWhiteSpace(keyEnumName)
            && !IsVisualOrAudioNoiseField(effectiveBase)
            && ShouldExpandPrimitiveArray(keyEnumName, ownerClsName, parentClassName, nameFilterLen))
            return true;
        return false;
    }

    internal static (string TargetType, double Min, double Max, bool IntOnly, int ByteSize)? MapNumericContainerValueType(byte monoType) =>
        monoType switch
        {
            MonoTypeI1 => ("SByte", sbyte.MinValue, sbyte.MaxValue, true, 1),
            MonoTypeU1 => ("Byte", byte.MinValue, byte.MaxValue, true, 1),
            MonoTypeI2 => ("Int16", short.MinValue, short.MaxValue, true, 2),
            MonoTypeU2 => ("UInt16", ushort.MinValue, ushort.MaxValue, true, 2),
            MonoTypeI4 => ("Int32", -1_000_000_000, 1_000_000_000, true, 4),
            MonoTypeU4 => ("UInt32", 0, 2_000_000_000, true, 4),
            MonoTypeI8 => ("Int64", -1_000_000_000_000, 1_000_000_000_000, true, 8),
            MonoTypeU8 => ("UInt64", 0, 1_000_000_000_000, true, 8),
            MonoTypeR4 => ("Float32", -1_000_000_000, 1_000_000_000, false, 4),
            MonoTypeR8 => ("Float64", -1_000_000_000_000, 1_000_000_000_000, false, 8),
            _ => null
        };

    internal static int EstimateFieldByteSize(byte monoType) => monoType switch
    {
        MonoTypeBoolean or MonoTypeI1 or MonoTypeU1 => 1,
        MonoTypeChar or MonoTypeI2 or MonoTypeU2 => 2,
        MonoTypeI4 or MonoTypeU4 or MonoTypeR4 => 4,
        MonoTypeI8 or MonoTypeU8 or MonoTypeR8 => 8,
        MonoTypeClass or MonoTypeGenericInst or MonoTypeSzArray or 0x0E or 0x18 or 0x19 or 0x1C => 8,
        _ => 0
    };

    internal static int DecodeClassSizeOffset(BoundedReader reader, ulong va)
    {
        int direct = DecodeSimpleRegLoad32(reader, va, 64);
        if (direct >= 0 && direct <= 0x280)
            return direct;

        va = FollowJumpIfPresent(reader, va, out byte[]? code, 64);
        if (code == null) return -1;
        for (int i = 0; i <= code.Length - 4; i++)
        {
            if (code[i] != 0x8B) continue;
            byte modrm = code[i + 1];
            int disp = -1;
            int after = 0;
            if ((modrm & 0xC0) == 0x40 && (modrm & 0x07) != 4 && i + 3 <= code.Length)
            {
                disp = (sbyte)code[i + 2];
                after = i + 3;
            }
            else if ((modrm & 0xC0) == 0x80 && (modrm & 0x07) != 4 && i + 6 <= code.Length)
            {
                disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 2, 4));
                after = i + 6;
            }
            if (disp is < 0x10 or > 0x280) continue;
            for (int j = after; j < Math.Min(code.Length, after + 12); j++)
            {
                if (code[j] == 0xC3)
                    return disp;
            }
        }
        return -1;
    }

    internal sealed class UnityEnumCatalog
    {
        readonly Dictionary<(string Stem, int Count), List<IReadOnlyList<string>>> entries = new();
        readonly Dictionary<string, List<Dictionary<int, string>>> byExactName = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string enumName, IReadOnlyList<string> rawMembers, IReadOnlyDictionary<int, string>? explicitValues = null)
        {
            if (string.IsNullOrWhiteSpace(enumName) || rawMembers.Count < 2 || rawMembers.Count > 64)
                return;

            var cleaned = new List<string>(rawMembers.Count);
            foreach (string m in rawMembers)
            {
                if (string.IsNullOrWhiteSpace(m) || m == "value__") continue;
                cleaned.Add(StripEnumMemberPrefix(m));
            }
            if (cleaned.Count >= 2 && IsTrailingSentinel(cleaned[^1]))
                cleaned.RemoveAt(cleaned.Count - 1);
            if (cleaned.Count == 0)
                return;

            // Register by short enum class name for Dictionary<TEnum, V> key lookups (up to 64 members).
            string shortName = ExtractShortEnumName(enumName);
            if (shortName.Length >= 2)
            {
                var valueMap = new Dictionary<int, string>(cleaned.Count);
                if (explicitValues != null && explicitValues.Count > 0)
                {
                    foreach (var kv in explicitValues)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Value) && kv.Value != "value__")
                            valueMap[kv.Key] = StripEnumMemberPrefix(kv.Value);
                    }
                }
                else
                {
                    for (int i = 0; i < cleaned.Count; i++)
                        valueMap[i] = cleaned[i];
                }

                if (valueMap.Count > 0)
                {
                    if (!byExactName.TryGetValue(shortName, out var nameList))
                    {
                        nameList = [];
                        byExactName[shortName] = nameList;
                    }
                    if (!nameList.Any(existing => MapsEqual(existing, valueMap)))
                        nameList.Add(valueMap);
                }
            }

            // Register by (stem, exact_count) strictly for 2..16 element arrays and Lists.
            if (rawMembers.Count > 24 || cleaned.Count is < 2 or > 16)
                return;
            string stem = NormalizeEnumStem(shortName);
            if (stem.Length < 2) return;

            var key = (stem, cleaned.Count);
            if (!entries.TryGetValue(key, out var list))
            {
                list = [];
                entries[key] = list;
            }
            if (!list.Any(existing => existing.SequenceEqual(cleaned, StringComparer.OrdinalIgnoreCase)))
                list.Add(cleaned);
        }

        public string? TryResolveElementName(string fieldName, string? ownerClassName, int index, int arrayLength)
        {
            if (index < 0 || index >= arrayLength || arrayLength is < 2 or > 16)
                return null;

            int br = fieldName.IndexOf('[');
            string baseName = br > 0 ? fieldName[..br] : fieldName;
            var candidateStems = new HashSet<string>(StringComparer.Ordinal);
            foreach (string tok in SplitIdentifierTokens(baseName))
            {
                string s = SingularizeStem(tok.ToLowerInvariant());
                if (s.Length >= 3) candidateStems.Add(s);
            }
            if (!string.IsNullOrWhiteSpace(ownerClassName))
            {
                string cs = NormalizeEnumStem(ownerClassName);
                if (cs.Length >= 3) candidateStems.Add(cs);
            }

            IReadOnlyList<string>? uniqueMatch = null;
            foreach (string stem in candidateStems)
            {
                if (!entries.TryGetValue((stem, arrayLength), out var matches))
                    continue;
                if (matches.Count != 1)
                    return null; // Ambiguous for this stem+length -> fail closed
                if (uniqueMatch != null && !ReferenceEquals(uniqueMatch, matches[0]))
                    return null; // Multiple distinct stems matched -> fail closed
                uniqueMatch = matches[0];
            }
            return uniqueMatch != null ? uniqueMatch[index] : null;
        }

        public string? TryResolveByEnumName(string? enumClassName, int keyValue)
        {
            if (string.IsNullOrWhiteSpace(enumClassName))
                return null;
            string shortName = ExtractShortEnumName(enumClassName);
            if (!byExactName.TryGetValue(shortName, out var matches) || matches.Count != 1)
                return null; // Unknown or ambiguous enum class name -> fail closed
            return matches[0].TryGetValue(keyValue, out string? memberName) ? memberName : null;
        }

        static string ExtractShortEnumName(string enumName)
        {
            string s = enumName.Trim();
            int dot = s.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < s.Length) s = s[(dot + 1)..];
            int plus = s.LastIndexOf('+');
            if (plus >= 0 && plus + 1 < s.Length) s = s[(plus + 1)..];
            return s;
        }

        static bool MapsEqual(Dictionary<int, string> a, Dictionary<int, string> b)
        {
            if (a.Count != b.Count) return false;
            foreach (var kv in a)
            {
                if (!b.TryGetValue(kv.Key, out string? bv)
                    || !string.Equals(kv.Value, bv, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        internal static string NormalizeEnumStem(string enumName)
        {
            string s = ExtractShortEnumName(enumName);
            if (s.Length >= 2 && s[0] is 'E' or 'e' && char.IsUpper(s[1]))
                s = s[1..];
            string low = s.ToLowerInvariant();
            foreach (string suffix in new[] { "types", "type", "kinds", "kind", "enums", "enum", "ids", "id" })
            {
                if (low.Length > suffix.Length + 2 && low.EndsWith(suffix, StringComparison.Ordinal))
                {
                    low = low[..^suffix.Length];
                    break;
                }
            }
            return SingularizeStem(low);
        }

        internal static string StripEnumMemberPrefix(string memberName)
        {
            string s = memberName.Trim().TrimStart('_');
            if (s.Length >= 2 && s[0] is 'k' or 'K' or 'e' or 'E' && char.IsUpper(s[1]))
                s = s[1..];
            return s;
        }

        static bool IsTrailingSentinel(string name)
        {
            string low = name.ToLowerInvariant();
            return low is "num" or "count" or "max" or "length" or "total" or "last" or "end" or "size" or "sentinel";
        }

        static string SingularizeStem(string word)
        {
            if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal))
                return word[..^3] + "y";
            if (word.Length > 3 && word.EndsWith("s", StringComparison.Ordinal) && !word.EndsWith("ss", StringComparison.Ordinal))
                return word[..^1];
            return word;
        }
    }
}
