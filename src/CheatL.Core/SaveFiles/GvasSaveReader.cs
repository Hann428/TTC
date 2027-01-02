using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

// FSaveGameHeader and tagged FProperty serialization. Every container
// must end within its declared byte span before any scalar is exposed as editable.
internal static partial class GvasSaveReader
{
    const int MaximumCollectionItems = 4096;
    const int MaximumDepth = 24;
    const int PropertyGuidVersion = 503;
    const int FinalUe4PackageVersion = 522;
    const int LastLegacyUe5PackageVersion = 1009;
    static readonly UnicodeEncoding WideString = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);

    internal static SaveLayout Read(byte[] bytes)
    {
        var input = new Reader(bytes, 4, bytes.Length);
        var (className, format) = ReadHeader(input);
        try
        {
            var tree = new SaveTree(format, bytes);
            var fields = ReadProperties(input, tree, "", 0, format == SaveFormat.UnrealGvasModern);
            bool verifiedTail = false;
            if (input.Remaining != 0)
            {
                bool trailingOk = false;
                if (input.Remaining == sizeof(int)
                    && BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(input.Position, sizeof(int))) == 0)
                {
                    trailingOk = true;
                }
                else if (SaveChecksumPatcher.TryDetectUnambiguous(bytes, out var cs)
                    && cs != null
                    && cs.ChecksumOffset >= input.Position
                    && cs.ChecksumOffset + cs.ChecksumLength == bytes.Length)
                {
                    verifiedTail = true;
                    int gap = cs.ChecksumOffset - input.Position;
                    trailingOk = gap == 0
                        || (gap == sizeof(int)
                            && BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(input.Position, sizeof(int))) == 0);
                }
                if (!trailingOk)
                    throw new InvalidDataException("只读（GVAS 的 None 之后存在未知尾部数据）。");
            }
            return tree.Finish(fields, className) with
            {
                UpdateLengths = input.Lengths.Update,
                VerifiedGvasTail = verifiedTail
            };
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or OverflowException)
        {
            return SaveLayout.ReadOnly(format,
                error is InvalidDataException ? error.Message : "只读（GVAS 字符串或大小无效）。") with { ClassName = className };
        }
    }

    static (string ClassName, SaveFormat Format) ReadHeader(Reader input)
    {
        int saveVersion = input.Int32();
        if (saveVersion is not (2 or 3))
            throw new InvalidDataException("只读（未支持的 GVAS SaveGameFileVersion）。");
        int ue4 = input.Int32();
        int ue5 = saveVersion == 3 ? input.Int32() : 0;
        int major = input.UInt16(), minor = input.UInt16(), patch = input.UInt16();
        _ = input.UInt32(); // Changelist
        _ = input.String(); // Branch
        bool modern = saveVersion == 3 && major == 5 && ue4 == FinalUe4PackageVersion
            && (minor == 4 && ue5 == Ue54PackageVersion
                || minor == 5 && ue5 == Ue55PackageVersion
                || minor is >= 6 and <= 8 && ue5 is >= 1014 and <= 1024);
        bool legacy = saveVersion == 2 && major == 4 && minor is >= 14 and <= 27
            || saveVersion == 3 && major == 5 && minor <= 3 && ue5 is >= 1000 and <= LastLegacyUe5PackageVersion;
        if (ue4 is < PropertyGuidVersion or > FinalUe4PackageVersion || !(modern || legacy) || patch > 999)
            throw new InvalidDataException("只读（GVAS 引擎和包版本组合未支持）。");
        if (input.Int32() != 3) throw new InvalidDataException("只读（未支持的 GVAS 自定义版本记录格式）。");
        int customVersions = input.Count();
        var identifiers = new HashSet<Guid>();
        for (int i = 0; i < customVersions; i++)
        {
            if (!identifiers.Add(new Guid(input.Take(16))))
                throw new InvalidDataException("只读（GVAS 包含重复自定义版本 GUID）。");
            _ = input.Int32();
        }
        string className = input.Name();
        if (!className.StartsWith("/", StringComparison.Ordinal) || !className.Contains('.'))
            throw new InvalidDataException("只读（GVAS SaveGameClassName 不是完整类路径）。");
        return (className, modern ? SaveFormat.UnrealGvasModern : SaveFormat.UnrealGvas);
    }

    sealed record Tag(string Name, string Type, int Length, string? InnerType, int BoolOffset, byte BoolValue,
        int ArrayIndex = 0, ModernFlags Flags = 0, string? MapValue = null, int LengthOffset = -1);

    static Tag ReadTag(Reader input, string name)
    {
        string type = input.Name();
        int lengthOffset = input.Position;
        int length = input.Int32(), index = input.Int32();
        if (length < 0 || index != 0)
            throw new InvalidDataException("只读（GVAS 标头长度无效，或包含未支持的静态项索引）。");
        string? innerType = null, mapValue = null;
        int boolOffset = 0;
        byte boolValue = 0;
        switch (type)
        {
            case "StructProperty":
                innerType = input.Name();
                input.Take(16); // Struct GUID
                break;
            case "MapProperty":
                innerType = input.Name();
                mapValue = input.Name();
                break;
            case "SetProperty":
            case "EnumProperty":
            case "ArrayProperty":
            case "ByteProperty":
                innerType = input.Name();
                break;
            case "BoolProperty":
                boolOffset = input.Position;
                boolValue = input.Byte();
                if (boolValue > 1 || length != 0)
                    throw new InvalidDataException("只读（GVAS 布尔标头无效）。");
                break;
            case "IntProperty" or "Int64Property" or "UInt32Property" or "Int16Property" or "UInt16Property" or "UInt64Property" or "Int8Property" or "FloatProperty" or "DoubleProperty" or "StrProperty" or "NameProperty" or "TextProperty" or "ObjectProperty" or "SoftObjectProperty" or "LazyObjectProperty" or "WeakObjectProperty":
                break;
            default:
                throw new InvalidDataException($"只读（GVAS 属性类型 {type} 的布局未支持）。");
        }
        byte guid = input.Byte();
        if (guid > 1) throw new InvalidDataException("只读（GVAS 属性 GUID 标记无效）。");
        if (guid == 1) input.Take(16);
        return new(name, type, length, innerType, boolOffset, boolValue, MapValue: mapValue, LengthOffset: lengthOffset);
    }

    static List<SaveFieldNode> ReadProperties(Reader input, SaveTree tree, string parent, int depth, bool modern)
    {
        if (depth >= MaximumDepth) throw new InvalidDataException("只读（GVAS 嵌套深度超过预算）。");
        var children = new List<SaveFieldNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            string name = input.Name();
            if (name == "None") return children;
            var tag = modern ? ReadModernTag(input, name) : ReadTag(input, name);
            string key = tag.ArrayIndex == 0 ? name : FormattableString.Invariant($"{name}[{tag.ArrayIndex}]");
            if (!seen.Add(key)) throw new InvalidDataException("只读（GVAS 存在重复属性路径）。");
            string path = SaveTree.Path(parent, key);
            input.Lengths.Track(tag, input.Position);
            var payload = input.Section(tag.Length);
            var field = tag.Type switch
            {
                "StructProperty" when IsOpaqueCoreStruct(tag.InnerType)
                    && (!modern || (tag.Flags & ModernFlags.HasBinaryOrNativeSerialize) != 0) =>
                    ReadOpaqueTag(payload, tree, path, key, tag.InnerType!),
                "StructProperty" => tree.Branch(path, key, tag.InnerType!, ReadProperties(payload, tree, path, depth + 1, modern)),
                "MapProperty" => tree.Branch(path, key, "Map", ReadMap(payload, tree, path, tag, depth, modern)),
                "SetProperty" => tree.Branch(path, key, "Set", ReadSet(payload, tree, path, tag)),
                "ArrayProperty" => tree.Branch(path, key, "Array", ReadArray(payload, tree, path, tag, depth, modern)),
                "BoolProperty" => tree.Leaf(path, key, "Bool", tag.BoolValue == 0 ? "false" : "true",
                    modern ? target => EncodeModernBool(target, tag.Flags) : Boolean, tag.BoolOffset, 1),
                "ByteProperty" when tag.InnerType is null or "None" && payload.Remaining == 1 =>
                    ReadByteProperty(payload, tree, path, key),
                "ByteProperty" when tag.InnerType is not (null or "None") =>
                    ReadScalar(payload, tree, path, key, "EnumProperty", depth > 0),
                "Int8Property" when payload.Remaining == 1 =>
                    ReadInt8Property(payload, tree, path, key),
                "TextProperty" or "ObjectProperty" or "SoftObjectProperty" or "LazyObjectProperty" or "WeakObjectProperty" =>
                    ReadOpaqueTag(payload, tree, path, key, tag.Type),
                _ => ReadScalar(payload, tree, path, key, tag.Type, depth > 0)
            };
            if (payload.Remaining != 0)
                throw new InvalidDataException("只读（GVAS 属性有效负载未恰好消耗声明长度）。");
            children.Add(field);
        }
    }

    // Only complete tagged maps. Removed keys, custom serializers and ambiguous key layouts stay read-only.
    static List<SaveFieldNode> ReadMap(Reader input, SaveTree tree, string path, Tag tag, int depth, bool modern)
    {
        if (input.Remaining < 8 || tag.InnerType is not ("IntProperty" or "StrProperty") ||
            tag.MapValue is not { } valueType || !(IsScalar(valueType) || valueType == "StructProperty") || input.Int32() != 0)
            throw new InvalidDataException("只读（GVAS Map 属性类型或参数、删除集或长度未支持）。");
        int count = input.Count();
        var children = new List<SaveFieldNode>(count);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string key = tag.InnerType == "IntProperty" ? input.Int32().ToString(CultureInfo.InvariantCulture) : input.Name();
            if (!keys.Add(key)) throw new InvalidDataException("只读（GVAS Map 键重复）。");
            string itemPath = SaveTree.Path(path, key);
            children.Add(valueType == "StructProperty"
                ? tree.Branch(itemPath, key, "Struct", ReadProperties(input, tree, itemPath, depth + 1, modern))
                : ReadScalar(input, tree, itemPath, key, valueType, true));
        }
        return children;
    }

    static List<SaveFieldNode> ReadSet(Reader payload, SaveTree tree, string path, Tag tag)
    {
        if (tag.InnerType is not { } type || !IsScalar(type) || payload.Int32() != 0)
            throw new InvalidDataException("GVAS 集合只支持完整的标量集合。");
        int count = payload.Count();
        var children = new List<SaveFieldNode>(count);
        var values = new HashSet<string>(type is "NameProperty" or "EnumProperty"
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (int i = 0; i < count; ++i)
        {
            string key = i.ToString(CultureInfo.InvariantCulture);
            var child = ReadScalar(payload, tree, SaveTree.Path(path, key), key, type, true);
            string value = child.RawValue;
            if (value == "-0" && type is "FloatProperty" or "DoubleProperty") value = "0";
            if (!values.Add(value)) throw new InvalidDataException("GVAS 集合元素重复。");
            children.Add(child);
        }
        return children;
    }

    static List<SaveFieldNode> ReadArray(Reader payload, SaveTree tree, string path, Tag outer, int depth, bool modern)
    {
        int count = payload.Count();
        var children = new List<SaveFieldNode>(count);
        string type = outer.InnerType!;
        if (type == "StructProperty")
        {
            if (!modern)
            {
                string name = payload.Name();
                var inner = ReadTag(payload, name);
                payload.Lengths.Track(inner, payload.Position);
                if (name != outer.Name || inner.Type != type || inner.Length != payload.Remaining)
                    throw new InvalidDataException("只读（GVAS 结构体数组未匹配旧式内部标头与有效负载）。");
            }
        }
        else if (!IsScalar(type))
            throw new InvalidDataException($"只读（GVAS 数组元素类型 {type} 的布局未支持）。");

        for (int i = 0; i < count; i++)
        {
            string key = i.ToString(CultureInfo.InvariantCulture);
            string itemPath = SaveTree.Path(path, key);
            children.Add(type == "StructProperty"
                ? tree.Branch(itemPath, key, "Struct", ReadProperties(payload, tree, itemPath, depth + 1, modern))
                : ReadScalar(payload, tree, itemPath, key, type, true));
        }
        return children;
    }

    static SaveFieldNode ReadScalar(Reader input, SaveTree tree, string path, string key, string type, bool nested)
    {
        if (type is "StrProperty" or "NameProperty" or "EnumProperty")
        {
            int start = input.Position;
            bool wide = input.IsWide();
            bool name = type != "StrProperty";
            string value = name ? input.Name() : input.String();
            string label = name ? type[..^8] : "String";
            if (value.Length > SaveFormatDetector.MaximumTargetLength || value.Any(char.IsControl))
                return tree.Leaf(path, key, label, value);
            return tree.Leaf(path, key, label, value, target =>
            {
                if (name && (target.Length > 512 || string.IsNullOrWhiteSpace(target)))
                    throw new InvalidDataException("GVAS 名称或枚举值无效。");
                bool useWide = wide || target.Any(c => c > 127);
                var encoding = useWide ? (Encoding)WideString : SaveFormatDetector.Utf8;
                var body = encoding.GetBytes(target + "\0");
                byte[] result = new byte[4 + body.Length];
                BinaryPrimitives.WriteInt32LittleEndian(result, useWide ? -body.Length / 2 : body.Length);
                body.CopyTo(result, 4);
                return (target, result);
            }, start, input.Position - start);
        }
        if (type is "UInt16Property" or "Int16Property" or "UInt64Property" || type == "UInt32Property" && nested)
        {
            int start = input.Position;
            int width = type == "UInt64Property" ? 8 : type == "UInt32Property" ? 4 : 2;
            var bytes = input.Take(width);
            Int128 value = type switch
            {
                "Int16Property" => BinaryPrimitives.ReadInt16LittleEndian(bytes),
                "UInt16Property" => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
                "UInt32Property" => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(bytes)
            };
            return tree.Leaf(path, key, type[..^8], value.ToString(CultureInfo.InvariantCulture), target =>
            {
                if (!Int128.TryParse(target, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
                    || (type == "Int16Property" ? n < short.MinValue || n > short.MaxValue
                        : n < 0 || n >= (Int128.One << (width * 8))))
                    throw new InvalidDataException("GVAS 整数超出位宽。");
                byte[] encoded = new byte[width];
                for (int i = 0; i < width; i++) encoded[i] = (byte)(n >> (8 * i));
                return (n.ToString(CultureInfo.InvariantCulture), encoded);
            }, start, width);
        }
        if (type == "UInt32Property")
            return tree.Leaf(path, key, "UInt32", input.UInt32().ToString(CultureInfo.InvariantCulture),
                reason: "UInt32 在当前 GVAS 版本只读。");

        var kind = type switch
        {
            "IntProperty" => NumberKind.Int32,
            "Int64Property" => NumberKind.Int64,
            "FloatProperty" => NumberKind.Float32,
            "DoubleProperty" => NumberKind.Float64,
            _ => throw new InvalidDataException($"只读（GVAS 标量类型 {type} 的布局未支持）。")
        };
        int offset = input.Position, size = Numbers.Size(kind);
        var raw = input.Take(size);
        if (!double.IsFinite(Numbers.Decode(raw, kind)))
            throw new InvalidDataException("只读（GVAS 包含非有限浮点值）。");
        return tree.Leaf(path, key, kind.ToString(), Numbers.Format(raw, kind), target => Encode(target, kind), offset, size);
    }

    static (string, byte[]) Encode(string target, NumberKind kind)
    {
        try
        {
            byte[] bytes = Numbers.Encode(target.Trim(), kind);
            return (Numbers.Format(bytes, kind), bytes);
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            throw new InvalidDataException($"输入须为 {kind} 范围内的有限数值。");
        }
    }

    static (string, byte[]) Boolean(string target) => target.Trim() switch
    {
        "true" => ("true", [1]),
        "false" => ("false", [0]),
        _ => throw new InvalidDataException("布尔目标须为 true 或 false。")
    };

    // A length covers the original payload, excluding the tag. Translate both
    // endpoints through the sorted edits, including legacy array inner tags.
    sealed class LengthMap
    {
        readonly List<(int Header, int Start, int End)> ranges = [];
        internal void Track(Tag tag, int start) =>
            ranges.Add((tag.LengthOffset, start, checked(start + tag.Length)));

        internal void Update(byte[] data, IReadOnlyList<SaveEdit> changes)
        {
            var edits = changes.OrderBy(e => e.Offset).ToArray();
            int[] shifts = new int[edits.Length + 1], ends = new int[edits.Length];
            for (int i = 0; i < edits.Length; ++i)
            {
                var e = edits[i];
                ends[i] = checked(e.Offset + e.Length);
                shifts[i + 1] = checked(shifts[i] + e.Replacement.Length - e.Length);
            }
            int Translate(int position)
            {
                int i = Array.BinarySearch(ends, position);
                return checked(position + shifts[i < 0 ? ~i : i + 1]);
            }
            foreach (var range in ranges)
            {
                int size = Translate(range.End) - Translate(range.Start);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(Translate(range.Header)), size);
            }
        }
    }

    sealed class Reader(byte[] bytes, int start, int end, LengthMap? lengths = null)
    {
        internal LengthMap Lengths { get; } = lengths ?? new();
        internal bool IsWide() => Remaining >= 4 && BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(Position)) < 0;
        internal int Position { get; private set; } = start;
        internal int Remaining => end - Position;

        internal ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > Remaining)
                throw new InvalidDataException("只读（GVAS 已截断或记录大小越界）。");
            var result = bytes.AsSpan(Position, count);
            Position += count;
            return result;
        }

        internal Reader Section(int count)
        {
            int start = Position;
            Take(count);
            return new(bytes, start, Position, Lengths);
        }

        internal byte Byte() => Take(1)[0];
        internal ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        internal uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal int Count()
        {
            int count = Int32();
            return count is >= 0 and <= MaximumCollectionItems
                ? count : throw new InvalidDataException("只读（GVAS 记录数量无效或超过预算）。");
        }

        internal string Name()
        {
            string name = String();
            if (name.Length is 0 or > 512 || name.Any(char.IsControl))
                throw new InvalidDataException("只读（GVAS 属性名或类型名无效）。");
            return name;
        }

        internal string String()
        {
            int count = Int32();
            if (count is < -32768 or > 32768)
                throw new InvalidDataException("只读（GVAS 字符串长度无效或超过预算）。");
            if (count == 0) return "";
            bool wide = count < 0;
            int terminator = wide ? 2 : 1;
            var encoded = Take(wide ? -count * 2 : count);
            if (encoded[^terminator..].IndexOfAnyExcept((byte)0) >= 0)
                throw new InvalidDataException("只读（GVAS 字符串缺少结束符）。");
            string value = (wide ? WideString : (Encoding)SaveFormatDetector.Utf8).GetString(encoded[..^terminator]);
            if (value.Contains('\0')) throw new InvalidDataException("只读（GVAS 字符串包含中间结束符）。");
            return value;
        }
    }
}
