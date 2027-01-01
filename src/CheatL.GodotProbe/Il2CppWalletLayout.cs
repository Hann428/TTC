using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CheatL.Core;

namespace CheatL.GodotProbe;

internal sealed record Il2CppWalletLayout(int Version, string ExecutableSha256, string MetadataSha256,
    string BinarySha256, Il2CppPlayerLayout Player, Il2CppCurrencyLayout Currency, Il2CppWalletField[] Fields,
    EngineFieldNameHint[]? FieldNameHints = null, Il2CppPlayerStatistic[]? PlayerStatistics = null)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<NumberKind>(allowIntegerValues: false) }
    };

    internal static Il2CppWalletLayout? Open(string directory, string executable, ModuleInfo assembly)
    {
        if (!Directory.Exists(directory)) return null;
        var root = Path.GetDirectoryName(executable);
        if (root == null || !Path.IsPathFullyQualified(assembly.Path)
            || !string.Equals(Path.GetDirectoryName(assembly.Path), root, StringComparison.OrdinalIgnoreCase))
            return null;

        string digest = Hash(assembly.Path);
        string file = Path.Combine(directory, digest.ToLowerInvariant() + ".json");
        if (!File.Exists(file)) return null;
        using var input = File.OpenRead(file);
        if (input.Length > 32 * 1024) throw new InvalidDataException("IL2CPP 只读证据文件超过 32 KiB。");
        var layout = JsonSerializer.Deserialize<Il2CppWalletLayout>(input, Json)
            ?? throw new InvalidDataException("IL2CPP 只读证据文件为空。");
        layout.Validate(assembly.Length);
        if (!DigestMatches(layout.BinarySha256, digest) || !DigestMatches(layout.ExecutableSha256, Hash(executable)))
            throw new InvalidDataException("IL2CPP 只读证据与当前程序构建不匹配。");

        string metadata = Path.Combine(root, Path.GetFileNameWithoutExtension(executable) + "_Data",
            "il2cpp_data", "Metadata", "global-metadata.dat");
        if (!DigestMatches(layout.MetadataSha256, Hash(metadata)))
            throw new InvalidDataException("IL2CPP 只读证据与当前元数据不匹配。");
        return layout with
        {
            FieldNameHints = layout.Fields.Select(field => new EngineFieldNameHint(
                    field.Declaration.DeclaringType + "::" + field.Declaration.Name, field.Label + "线索",
                    "构建证据匹配；待核对本次对象归属和当前数值。"))
                .Concat((layout.PlayerStatistics ?? []).Select(stat => new EngineFieldNameHint(
                    stat.Declaration.DeclaringType + "::" + stat.Declaration.Name, stat.Label + "线索",
                    "构建证据匹配；待核对本次对象归属和当前数值。")))
                .Concat(layout.FieldNameHints ?? [])
                .Where(hint => hint != null && ValidText(hint.Name)
                    && ValidText(hint.Label) && ValidText(hint.Reason))
                .DistinctBy(hint => hint.Name, StringComparer.Ordinal).Take(32).ToArray()
        };
    }

    void Validate(int assemblySize)
    {
        if (Version != 1 || Player == null || Currency == null || Fields is not { Length: >= 1 and <= 8 }
            || PlayerStatistics is { Length: < 1 or > 48 }
            || assemblySize < sizeof(ulong) || Player.ClassSlotRva > (ulong)(assemblySize - sizeof(ulong))
            || !QualifiedName(Player.ActorType) || !QualifiedName(Player.ComponentType)
            || !QualifiedName(Currency.ObjectType) || !QualifiedName(Currency.KindType))
            throw new InvalidDataException("IL2CPP 只读证据布局无效。");
        if (Currency.AllowCachedMirrorApply && !Currency.AllowUncachedBaseApply)
            throw new InvalidDataException("IL2CPP 货币缓存应用需要有效的基础值应用授权。");

        int[] offsets = [Player.ClassNameOffset, Player.ClassNamespaceOffset, Player.StaticFieldsOffset,
            Player.CurrentActorOffset, Player.ComponentListOffset, Player.ListItemsOffset, Player.ListSizeOffset,
            Player.ArrayLengthOffset, Player.ArrayElementsOffset, Currency.OwnerOffset, Currency.KindOffset,
            Currency.BaseValueOffset, Currency.HasCacheOffset, Currency.CachedValueOffset];
        if (offsets.Any(offset => !ValidOffset(offset)) || Fields.Any(field => field == null
            || field.Declaration == null || field.Declaration.Index < 0 || field.Declaration.DeclaringType != Player.ComponentType
            || !ValidText(field.Declaration.Name) || !ValidText(field.Id) || !ValidText(field.Label)
            || field.ConceptId is not ("M-0065" or "M-0066") || !Enum.IsDefined(field.Kind) || !ValidOffset(field.ComponentOffset)))
            throw new InvalidDataException("IL2CPP 只读证据含有无效或重复字段。");
        int currencyWidth = Fields.Max(field => Numbers.Size(field.Kind));
        if (Currency.AllowUncachedBaseApply && !DisjointSlots(
            (0, 2 * sizeof(ulong)), (Currency.OwnerOffset, sizeof(ulong)), (Currency.KindOffset, sizeof(ulong)),
            (Currency.BaseValueOffset, currencyWidth), (Currency.HasCacheOffset, sizeof(byte)),
            (Currency.CachedValueOffset, currencyWidth)))
            throw new InvalidDataException("IL2CPP 货币可应用存储区间有重叠。");

        var statistics = PlayerStatistics ?? [];
        if (statistics.Any(stat => !ValidStatistic(stat)))
            throw new InvalidDataException("IL2CPP 玩家统计证据含有无效字段。");
        var allFields = Fields.Select(field => (field.Id, field.Declaration, field.ComponentOffset))
            .Concat(statistics.Select(stat => (stat.Id, stat.Declaration, stat.ComponentOffset))).ToArray();
        if (allFields.Select(field => field.Id).Distinct(StringComparer.Ordinal).Count() != allFields.Length
            || allFields.Select(field => field.Declaration.Index).Distinct().Count() != allFields.Length
            || allFields.Select(field => (field.Declaration.DeclaringType, field.Declaration.Name)).Distinct().Count() != allFields.Length
            || allFields.Select(field => (field.Declaration.DeclaringType, field.ComponentOffset)).Distinct().Count() != allFields.Length)
            throw new InvalidDataException("IL2CPP 证据含有重复字段。");
    }

    static bool ValidStatistic(Il2CppPlayerStatistic? stat)
    {
        if (stat?.Declaration is not { Index: >= 0 } declaration || !QualifiedName(declaration.DeclaringType)
            || !ValidText(declaration.Name) || !ValidText(stat.Id) || !ValidText(stat.Label) || !QualifiedName(stat.StatType)
            || !ValidStatisticMeaning(stat) || !Enum.IsDefined(stat.Kind)
            || !ValidOffset(stat.ComponentOffset))
            return false;

        if (stat.Application is { } application
            && (stat.EffectiveCache != null || !double.IsFinite(application.Minimum) || !double.IsFinite(application.Maximum)
                || application.Minimum < 0 || application.Maximum < application.Minimum))
            return false;

        int width = Numbers.Size(stat.Kind);
        (int Offset, int Width)[] slots = [(stat.OwnerOffset, sizeof(ulong)), (stat.BaseValueOffset, width),
            (stat.HasCacheOffset, sizeof(byte)), (stat.CachedValueOffset, width)];
        if (stat.EffectiveCache is { } effective)
            return DisjointSlots([(0, 2 * sizeof(ulong)), ..slots,
                (effective.HasCacheOffset, sizeof(byte)), (effective.CachedValueOffset, width)]);
        return stat.Application == null ? DisjointSlots(slots) : DisjointSlots([(0, 2 * sizeof(ulong)), ..slots]);
    }

    static bool ValidStatisticMeaning(Il2CppPlayerStatistic stat) =>
        (stat.CalculationRole, stat.ConceptId) is
            ("current_state", "M-0232" or "M-0007" or "M-0008" or "M-0004") or
            ("total_cache", "M-0233" or "M-0007" or "M-0008") or
            ("quantity", "M-0030") or
            ("unknown", "");

    static bool DisjointSlots(params (int Offset, int Width)[] locations)
    {
        var slots = locations.OrderBy(slot => slot.Offset).ToArray();
        return slots.All(slot => ValidOffset(slot.Offset))
            && slots.Zip(slots.Skip(1), (left, right) => left.Offset + left.Width <= right.Offset).All(separate => separate);
    }

    static bool ValidOffset(int offset) => offset is >= 0 and <= 4096;
    static bool ValidText(string? value) => value is { Length: >= 1 and <= 224 } && value.All(c => !char.IsControl(c));
    static bool QualifiedName(string? value) => ValidText(value) && value!.LastIndexOf('.') > 0;
    static bool DigestMatches(string? expected, string actual) => expected?.Equals(actual, StringComparison.OrdinalIgnoreCase) == true;

    static string Hash(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        if (file.Length is < 1 or > 512L * 1024 * 1024)
            throw new InvalidDataException("IL2CPP 构建文件超出指纹读取范围。");
        return Convert.ToHexString(SHA256.HashData(file));
    }
}

internal sealed record Il2CppPlayerLayout(ulong ClassSlotRva, string ActorType, string ComponentType,
    int ClassNameOffset, int ClassNamespaceOffset, int StaticFieldsOffset, int CurrentActorOffset, int ComponentListOffset,
    int ListItemsOffset, int ListSizeOffset, int ArrayLengthOffset, int ArrayElementsOffset);

internal sealed record Il2CppCurrencyLayout(string ObjectType, string KindType, int OwnerOffset, int KindOffset,
    int BaseValueOffset, int HasCacheOffset, int CachedValueOffset, bool AllowUncachedBaseApply = false,
    bool AllowCachedMirrorApply = false);

internal sealed record Il2CppWalletField(Il2CppFieldDeclaration Declaration, string Id, string Label, string ConceptId,
    NumberKind Kind, int ComponentOffset);

internal sealed record Il2CppPlayerStatistic(Il2CppFieldDeclaration Declaration, string Id, string Label, string ConceptId,
    NumberKind Kind, int ComponentOffset, string StatType, int OwnerOffset, int BaseValueOffset, int HasCacheOffset,
    int CachedValueOffset, string CalculationRole = "current_state", Il2CppStatApplication? Application = null,
    Il2CppStatCache? EffectiveCache = null);

internal sealed record Il2CppStatApplication(double Minimum, double Maximum, bool AllowCachedMirrorApply = false);

internal sealed record Il2CppStatCache(int HasCacheOffset, int CachedValueOffset);
