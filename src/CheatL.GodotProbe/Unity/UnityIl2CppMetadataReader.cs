// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Reflection;
using System.Text;

namespace CheatL.GodotProbe.Unity;

public static class UnityIl2CppMetadataReader
{
    public const int MaxFileBytes = 64 * 1024 * 1024;

    private const uint Magic = 0xFAB11BAF;
    private const int StringsSection = 2;
    private const int MethodsSection = 5;
    private const int FieldDefaultsSection = 7;
    private const int DefaultDataSection = 8;
    private const int ParametersSection = 10;
    private const int FieldsSection = 11;
    private const int NestedTypesSection = 15;
    private const int InterfacesSection = 16;
    private const int TypesSection = 19;
    private const int MaxDecodedIdentifierBytes = 32 * 1024 * 1024;
    private const int MaxQualifiedNameChars = 16 * 1024 * 1024;
    private const int MaxMethods = 1_000_000;
    private const int MaxInterfaceReferences = 2_000_000;
    private const int MaxNesting = 64;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly record struct Section(int Offset, int Bytes);
    private readonly record struct Layout(string Name, int HeaderSections, int TypeStride,
        int FieldStartOffset, int FieldCountOffset, int FieldStride, int MethodStride, int ParameterStride,
        int ByValueIndexOffset, int DeclaringIndexOffset, bool RequireExactHeaderBoundary = false);

    private readonly record struct DefinitionRange(int Start, int Count)
    {
        internal bool IsWithin(int rows) => Start >= (Count == 0 ? -1 : 0) && Start <= rows - Count;
    }

    private readonly record struct TypeRow(string Name, string Namespace, int ByValueRuntimeIndex,
        int DeclaringRuntimeIndex, int BaseRuntimeIndex, DefinitionRange Fields, DefinitionRange Methods,
        DefinitionRange NestedTypes, DefinitionRange Interfaces);

    private sealed record TypeIdentity(string Namespace, string Name, string FullName, bool IsCandidate, int Nesting);

    // The requested tables use fixed-width indexes in these layout families. In v24 the
    // on-disk version alone does not distinguish the optional custom attributes and RGCTX columns.
    // Layout evidence: LibCpp2IL 2022.1.0-pre-release.21, Metadata.Il2CppGlobalMetadataHeader,
    // Metadata.Il2CppTypeDefinition, Metadata.Il2CppFieldDefinition, Metadata.Il2CppMethodDefinition,
    // Metadata.Il2CppParameterDefinition, and Metadata.Il2CppFieldDefaultValue Read methods.
    private static readonly Layout[] V24 =
    [
        new("v24:early-custom-attributes-rgctx", 33, 104, 48, 84, 16, 56, 16, 12, 20),
        new("v24:rgctx", 33, 100, 44, 80, 12, 52, 12, 8, 16),
        new("v24:late", 32, 92, 36, 72, 12, 32, 12, 8, 16),
        new("v24:late-31", 31, 92, 36, 72, 12, 32, 12, 8, 16, RequireExactHeaderBoundary: true),
    ];
    private static readonly Layout[] V27And29 = [new("v27-v31:fixed-width", 31, 88, 32, 68, 12, 32, 12, 8, 12)];
    private static readonly Layout[] V31 = [V27And29[0] with { MethodStride = 36 }];

    public static UnityMetadataSummary Read(string path)
    {
        var input = UnityStaticMetadata.ReadFile(path, MaxFileBytes);
        if (input.Bytes is not { } data)
            return new(input.Status, input.Diagnostic);
        if (data.Length < 8 || UInt32(data, 0) != Magic)
            return Unsupported("IL2CPP 魔数缺失或无效，文件可能已损坏、加密或不是标准元数据。");

        int version = Int32(data, 4);
        var layouts = version switch { 24 => V24, 27 or 29 => V27And29, 31 => V31, _ => null };
        if (layouts == null)
            return Unsupported($"尚未验证该元数据主版本的布局 ({version})。", version);

        UnityMetadataSummary? match = null;
        foreach (var layout in layouts)
        {
            if (!TryRead(data, layout, version, out var result)) continue;
            if (match != null)
                return Unsupported("元数据同时吻合多个布局，无法唯一确认。", version);
            match = result;
        }
        return match ?? Unsupported("元数据的节边界、行结构或字段归属校验失败。", version);
    }

    private static UnityMetadataSummary Unsupported(string reason, int? version = null) =>
        new(UnityMetadataStatus.EncryptedOrUnsupported, reason, version);

    private static bool TryRead(byte[] data, Layout layout, int version, out UnityMetadataSummary? result)
    {
        result = null;
        if (ReadSections(data, layout.HeaderSections, layout.RequireExactHeaderBoundary) is not { } sections)
            return false;
        var strings = sections[StringsSection];
        var types = sections[TypesSection];
        var fields = sections[FieldsSection];
        var methods = sections[MethodsSection];
        var parameters = sections[ParametersSection];
        var nested = sections[NestedTypesSection];
        var interfaces = sections[InterfacesSection];
        var defaults = sections[FieldDefaultsSection];
        if (strings.Bytes == 0 || types.Bytes == 0 || types.Bytes % layout.TypeStride != 0 || fields.Bytes % layout.FieldStride != 0
            || methods.Bytes % layout.MethodStride != 0 || parameters.Bytes % layout.ParameterStride != 0
            || nested.Bytes % 4 != 0 || interfaces.Bytes % 4 != 0 || defaults.Bytes % 12 != 0)
            return false;
        int typeCount = types.Bytes / layout.TypeStride, fieldCount = fields.Bytes / layout.FieldStride,
            methodCount = methods.Bytes / layout.MethodStride, parameterCount = parameters.Bytes / layout.ParameterStride,
            nestedCount = nested.Bytes / 4, interfaceCount = interfaces.Bytes / 4;
        if (typeCount > UnityStaticMetadata.MaxTypeCount || fieldCount > UnityStaticMetadata.MaxFieldCount
            || methodCount > MaxMethods || nestedCount > typeCount || interfaceCount > MaxInterfaceReferences
            || defaults.Bytes / 12 > fieldCount)
            return false;

        var cache = new Dictionary<int, string>();
        int remainingNameBytes = MaxDecodedIdentifierBytes;
        string? NameAt(int index)
        {
            if (index < 0 || index >= strings.Bytes) return null;
            if (cache.TryGetValue(index, out string? name)) return name;
            var span = data.AsSpan(strings.Offset + index, Math.Min(strings.Bytes - index, UnityStaticMetadata.MaxNameLength + 1));
            int end = span.IndexOf((byte)0);
            if (end < 0 || end + 1 > remainingNameBytes) return null;
            name = StrictUtf8.GetString(span[..end]);
            if (!UnityStaticMetadata.IsValidIdentifier(name, allowEmpty: true)) return null;
            remainingNameBytes -= end + 1;
            cache.Add(index, name);
            return name;
        }

        try
        {
            var typeRows = new TypeRow[typeCount];
            var fieldOwners = new int[fieldCount];
            var methodOwners = new int[methodCount];
            var nestedParents = new int[typeCount];
            var nestedRowsClaimed = new bool[nestedCount];
            Array.Fill(fieldOwners, -1);
            Array.Fill(methodOwners, -1);
            Array.Fill(nestedParents, -1);
            int fieldTotal = 0, methodTotal = 0, nestedTotal = 0, interfaceTotal = 0;
            var typeByRuntimeIndex = new Dictionary<int, int>();
            for (int i = 0; i < typeCount; i++)
            {
                int row = types.Offset + i * layout.TypeStride;
                int byValue = Int32(data, row + layout.ByValueIndexOffset);
                int declaring = Int32(data, row + layout.DeclaringIndexOffset);
                int parent = Int32(data, row + layout.DeclaringIndexOffset + 4);
                var fieldRange = Range(data, row, layout.FieldStartOffset, layout.FieldCountOffset);
                var methodRange = Range(data, row, layout.FieldStartOffset + 4, layout.FieldCountOffset - 4);
                var nestedRange = Range(data, row, layout.FieldStartOffset + 16, layout.FieldCountOffset + 4);
                var interfaceRange = Range(data, row, layout.FieldStartOffset + 20, layout.FieldCountOffset + 8);
                if (!HasTokenKind(data, row + layout.TypeStride - 4, 0x02)
                    || NameAt(Int32(data, row)) is not { Length: > 0 } name || NameAt(Int32(data, row + 4)) is not { } nameSpace
                    || byValue < -1 || declaring < -1 || parent < -1
                    || !Claim(fieldRange, fieldOwners, i) || !Claim(methodRange, methodOwners, i)
                    || !nestedRange.IsWithin(nestedCount) || !interfaceRange.IsWithin(interfaceCount))
                    return false;

                typeRows[i] = new(name, nameSpace, byValue, declaring, parent, fieldRange, methodRange, nestedRange, interfaceRange);
                if (byValue >= 0 && !typeByRuntimeIndex.TryAdd(byValue, i))
                    typeByRuntimeIndex[byValue] = -1; // The index is recorded, but the name is not uniquely resolved.
                fieldTotal += fieldRange.Count;
                methodTotal += methodRange.Count;
                nestedTotal += nestedRange.Count;
                interfaceTotal += interfaceRange.Count;
                if (interfaceTotal > MaxInterfaceReferences) return false;
                for (int j = 0; j < nestedRange.Count; j++)
                {
                    int relation = nestedRange.Start + j;
                    int child = Int32(data, nested.Offset + relation * 4);
                    if (nestedRowsClaimed[relation] || (uint)child >= typeCount || nestedParents[child] != -1 || child == i)
                        return false;
                    nestedRowsClaimed[relation] = true;
                    nestedParents[child] = i;
                }
            }
            if (fieldTotal != fieldCount || methodTotal != methodCount || nestedTotal != nestedCount)
                return false;

            var identities = new TypeIdentity?[typeCount];
            var resolving = new bool[typeCount];
            int remainingQualifiedChars = MaxQualifiedNameChars;
            for (int i = 0; i < typeCount; i++)
                if (!ResolveIdentity(i, 0)) return false;
            bool ResolveIdentity(int i, int depth)
            {
                if (identities[i] != null) return true;
                if (depth >= MaxNesting || resolving[i]) return false;
                resolving[i] = true;
                var row = typeRows[i];
                int parent = nestedParents[i];
                TypeIdentity? owner = null;
                if (parent >= 0)
                {
                    if (!ResolveIdentity(parent, depth + 1)) return false;
                    owner = identities[parent]!;
                }
                int nesting = (owner?.Nesting ?? 0) + 1;
                string nameSpace = owner?.Namespace ?? row.Namespace;
                int qualifiedLength = (owner == null ? 0 : owner.FullName.Length + 1) + row.Name.Length
                    + (owner == null && nameSpace.Length > 0 ? nameSpace.Length + 1 : 0);
                if (nesting > MaxNesting || qualifiedLength > 4096 || qualifiedLength > remainingQualifiedChars) return false;
                remainingQualifiedChars -= qualifiedLength;
                string name = owner != null ? owner.Name + "+" + row.Name : row.Name;
                string fullName = nameSpace.Length == 0 ? name : nameSpace + "." + name;
                bool candidate = (owner?.IsCandidate ?? !UnityStaticMetadata.IsFrameworkNamespace(nameSpace))
                    && !UnityStaticMetadata.IsGeneratedName(row.Name);
                identities[i] = new(nameSpace, name, fullName, candidate, nesting);
                resolving[i] = false;
                return true;
            }

            var knownDefaults = new bool[fieldCount];
            for (int row = defaults.Offset; row < defaults.Offset + defaults.Bytes; row += 12)
            {
                int field = Int32(data, row), type = Int32(data, row + 4), value = Int32(data, row + 8);
                if ((uint)field >= fieldCount || type < 0 || value < -1 || value >= sections[DefaultDataSection].Bytes || knownDefaults[field])
                    return false;
                knownDefaults[field] = true;
            }
            var declarations = new UnityMetadataField[fieldCount];
            for (int i = 0; i < fieldCount; i++)
            {
                int row = fields.Offset + i * layout.FieldStride;
                int typeIndex = Int32(data, row + 4);
                if (typeIndex < 0 || !HasTokenKind(data, row + layout.FieldStride - 4, 0x04)
                    || NameAt(Int32(data, row)) is not { Length: > 0 } name)
                    return false;
                // A default-table row is not proof a field is literal, readonly or static.
                declarations[i] = new(name, null, typeIndex, null, null, null)
                {
                    DeclaringType = identities[fieldOwners[i]]!.FullName,
                    HasDefaultRecord = knownDefaults[i],
                };
            }

            var methodDeclarations = new UnityMetadataMethod[methodCount];
            for (int i = 0; i < methodCount; i++)
            {
                int row = methods.Offset + i * layout.MethodStride;
                int declaringType = Int32(data, row + 4);
                int returnIndex = Int32(data, row + 8);
                ushort flags = UInt16(data, row + layout.MethodStride - 8);
                var parameterRange = Range(data, row, version >= 31 ? 16 : 12, layout.MethodStride - 2);
                if (declaringType != methodOwners[i] || returnIndex < 0 || !parameterRange.IsWithin(parameterCount)
                    || !HasTokenKind(data, row + layout.MethodStride - 12, 0x06)
                    || NameAt(Int32(data, row)) is not { Length: > 0 } name)
                    return false;
                methodDeclarations[i] = new(identities[declaringType]!.FullName, name, parameterRange.Count,
                    (flags & (ushort)MethodAttributes.Static) != 0, flags)
                {
                    DeclaringTypeDefinitionIndex = declaringType,
                    ReturnRuntimeTypeIndex = returnIndex,
                    MetadataToken = UInt32(data, row + layout.MethodStride - 12),
                };
            }

            var allInterfaceTypes = new int[interfaceCount];
            for (int i = 0; i < interfaceCount; i++)
            {
                allInterfaceTypes[i] = Int32(data, interfaces.Offset + i * 4);
                if (allInterfaceTypes[i] < 0) return false;
            }
            string? ResolveRuntimeName(int runtimeIndex) =>
                typeByRuntimeIndex.TryGetValue(runtimeIndex, out int definition) && definition >= 0
                    ? identities[definition]!.FullName : null;
            var candidates = new List<UnityMetadataType>();
            var searchableTypes = new List<UnityMetadataType>(typeCount);
            for (int i = 0; i < typeCount; i++)
            {
                var identity = identities[i]!;
                var row = typeRows[i];
                int[] indices = Slice(allInterfaceTypes, row.Interfaces);
                int parent = nestedParents[i];
                var entry = new UnityMetadataType(identity.Namespace, identity.Name, Array.AsReadOnly(Slice(declarations, row.Fields)))
                {
                    TypeDefinitionIndex = i,
                    ByValueRuntimeTypeIndex = KnownIndex(row.ByValueRuntimeIndex),
                    BaseRuntimeTypeIndex = KnownIndex(row.BaseRuntimeIndex),
                    BaseType = ResolveRuntimeName(row.BaseRuntimeIndex),
                    DeclaringRuntimeTypeIndex = KnownIndex(row.DeclaringRuntimeIndex),
                    DeclaringTypeDefinitionIndex = KnownIndex(parent),
                    DeclaringType = parent < 0 ? null : identities[parent]!.FullName,
                    InterfaceRuntimeTypeIndices = Array.AsReadOnly(indices),
                    Interfaces = indices.Select(ResolveRuntimeName).OfType<string>().ToList().AsReadOnly(),
                    Methods = Array.AsReadOnly(Slice(methodDeclarations, row.Methods)),
                };
                searchableTypes.Add(entry);
                if (identity.IsCandidate) candidates.Add(entry);
            }
            result = new(UnityMetadataStatus.Parsed, "已核对类型、字段、默认值与方法表。IL2CPP 字段标志和未解析类型保留未知。",
                version, layout.Name, false, typeCount, fieldCount, candidates, searchableTypes, methodCount);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static DefinitionRange Range(ReadOnlySpan<byte> data, int row, int start, int count) =>
        new(Int32(data, row + start), UInt16(data, row + count));

    private static bool Claim(DefinitionRange range, int[] owners, int owner)
    {
        if (!range.IsWithin(owners.Length)) return false;
        for (int i = 0; i < range.Count; i++)
        {
            int index = range.Start + i;
            if (owners[index] != -1) return false;
            owners[index] = owner;
        }
        return true;
    }

    private static T[] Slice<T>(T[] values, DefinitionRange range) =>
        range.Count == 0 ? [] : values[range.Start..(range.Start + range.Count)];

    private static int? KnownIndex(int index) => index < 0 ? null : index;

    private static Section[]? ReadSections(ReadOnlySpan<byte> data, int count, bool requireExactHeaderBoundary = false)
    {
        int headerSize = 8 + count * 8;
        if (data.Length < headerSize) return null;
        var sections = new Section[count];
        int minNonEmptyOffset = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int offset = Int32(data, 8 + i * 8), bytes = Int32(data, 12 + i * 8);
            if (offset < 0 || bytes < 0 || offset > data.Length - bytes || bytes > 0 && offset < headerSize)
                return null;
            if (bytes > 0 && offset < minNonEmptyOffset)
                minNonEmptyOffset = offset;
            sections[i] = new(offset, bytes);
        }
        if (requireExactHeaderBoundary && minNonEmptyOffset != headerSize)
            return null;
        int lastEnd = headerSize;
        foreach (var section in sections.Where(section => section.Bytes > 0).OrderBy(section => section.Offset))
        {
            if (section.Offset < lastEnd) return null;
            lastEnd = section.Offset + section.Bytes;
        }
        return sections;
    }

    private static bool HasTokenKind(ReadOnlySpan<byte> data, int offset, uint kind)
    {
        uint token = UInt32(data, offset);
        return token >> 24 == kind && (token & 0x00FFFFFF) != 0;
    }

    private static int Int32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
    private static uint UInt32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
    private static ushort UInt16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
}
