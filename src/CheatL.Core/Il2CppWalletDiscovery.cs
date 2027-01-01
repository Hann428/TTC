namespace CheatL.Core;

public sealed record Il2CppFieldDeclaration(int Index, string DeclaringType, string Name);
public sealed record Il2CppFieldSchema(string MetadataSha256, IReadOnlyList<Il2CppFieldDeclaration> Declarations);
public sealed record Il2CppCurrencyBinding(Il2CppFieldDeclaration Declaration, NumberKind Kind, string CurrencyId,
    string Label, string ConceptId);
public sealed record Il2CppCurrencyRead(int FieldIndex, NumberKind Kind, string CurrencyId,
    string OwnerIdentity, string StorageBinding, string Value);
public sealed record Il2CppWalletSample(int ProcessId, long StartTicks, string MetadataSha256, string BinarySha256,
    string CurrentPlayerIdentity, bool Complete, IReadOnlyList<Il2CppCurrencyRead> Fields);

// The sampler independently proves the current-player reference. Names and matching values alone carry no ownership.
public static class Il2CppWalletDiscovery
{
    public static EngineSnapshot? Confirm(Il2CppFieldSchema schema, string binarySha256,
        IReadOnlyList<Il2CppCurrencyBinding> bindings, Il2CppWalletSample first, Il2CppWalletSample second)
    {
        if (!Matches(schema, binarySha256, first) || !Matches(schema, binarySha256, second)
            || first.ProcessId != second.ProcessId || first.StartTicks != second.StartTicks
            || first.CurrentPlayerIdentity != second.CurrentPlayerIdentity || bindings.Count is < 1 or > 128
            || bindings.Select(binding => binding.CurrencyId).Distinct(StringComparer.Ordinal).Count() != bindings.Count)
            return null;

        var fields = new List<EngineAttribute>();
        foreach (var binding in bindings)
        {
            var declaration = schema.Declarations.Where(d => d.Index == binding.Declaration.Index).Take(2).ToArray();
            if (declaration.Length != 1 || declaration[0] != binding.Declaration || !Enum.IsDefined(binding.Kind)
                || string.IsNullOrWhiteSpace(binding.CurrencyId) || string.IsNullOrWhiteSpace(binding.Label)
                || binding.ConceptId is not ("M-0065" or "M-0066"))
                continue;

            var previous = FindRead(first, binding);
            var current = FindRead(second, binding);
            if (previous == null || current == null || previous.StorageBinding != current.StorageBinding
                || !TryMatchValue(previous.Value, current.Value, binding.Kind, out var value))
                continue;

            var source = declaration[0].DeclaringType + "." + declaration[0].Name;
            fields.Add(new EngineAttribute(binding.CurrencyId, value, binding.Kind.ToString(), binding.Label,
                Note: "已核对当前玩家归属、类型和两次读数", SourceName: source,
                Meaning: new(binding.ConceptId, "current_state", "unknown", ["attributes"], "adapter_contract"),
                EvidenceRank: 1, WriteUnavailableReason: "当前余额已确认 · 应用路径待验证", CanLock: false)
                { StorageBinding = current.StorageBinding });
        }
        if (fields.Count == 0) return null;
        var player = new EnginePlayer(second.CurrentPlayerIdentity, 1, fields, "当前玩家",
            "同进程双读，已核对角色归属和字段存储绑定");
        return new(second.ProcessId, second.StartTicks, "已确认当前玩家的货币字段", "Unity / IL2CPP",
            "元数据声明与对象归属复读", [player], 0, 0, true, GenericReadOnly: true);
    }

    static bool Matches(Il2CppFieldSchema schema, string binarySha256, Il2CppWalletSample sample) =>
        sample is { Complete: true, ProcessId: > 0, StartTicks: > 0 }
        && !string.IsNullOrWhiteSpace(sample.CurrentPlayerIdentity) && sample.Fields.Count <= 256
        && IsDigest(schema.MetadataSha256) && IsDigest(binarySha256)
        && string.Equals(schema.MetadataSha256, sample.MetadataSha256, StringComparison.OrdinalIgnoreCase)
        && string.Equals(binarySha256, sample.BinarySha256, StringComparison.OrdinalIgnoreCase);

    static bool IsDigest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    static Il2CppCurrencyRead? FindRead(Il2CppWalletSample sample, Il2CppCurrencyBinding binding)
    {
        var matches = sample.Fields.Where(field => field.OwnerIdentity == sample.CurrentPlayerIdentity
            && field.CurrencyId == binding.CurrencyId).Take(2).ToArray();
        if (matches is not [var read] || read.FieldIndex != binding.Declaration.Index || read.Kind != binding.Kind
            || string.IsNullOrWhiteSpace(read.StorageBinding)
            || sample.Fields.Count(field => field.StorageBinding == read.StorageBinding) != 1)
            return null;
        return read;
    }

    static bool TryMatchValue(string previous, string current, NumberKind kind, out string value)
    {
        value = "";
        if (previous.Length is < 1 or > 100 || current.Length is < 1 or > 100)
            return false;
        try
        {
            var first = Numbers.Encode(previous, kind);
            var second = Numbers.Encode(current, kind);
            if (!first.AsSpan().SequenceEqual(second)) return false;
            value = Numbers.Format(second, kind);
            return true;
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            return false;
        }
    }
}
