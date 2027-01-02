using System.Globalization;

namespace CheatL.Core.SaveFiles;

internal static partial class GvasSaveReader
{
    // Cross-checked against UAssetAPI's UE5VersionToObjectVersion and
    // FPropertyTypeName. The SaveGame name proxy stores each FName as an FString.
    const int Ue54PackageVersion = 1012;
    const int Ue55PackageVersion = 1013;
    const int MaximumTypeTreeDepth = 16;
    const int MaximumTypeTreeNodes = 128;

    [Flags]
    enum ModernFlags : byte
    {
        HasArrayIndex = 1,
        HasPropertyGuid = 2,
        HasPropertyExtensions = 4,
        HasBinaryOrNativeSerialize = 8,
        BoolTrue = 16,
        SkippedSerialize = 32
    }

    sealed record PropertyType(string Name, PropertyType[] Parameters);

    static Tag ReadModernTag(Reader input, string name)
    {
        int nodes = 0;
        var type = ReadType(input, depth: 0, ref nodes);
        int lengthOffset = input.Position;
        int length = input.Int32();
        if (length < 0) throw new InvalidDataException("只读（新版 GVAS 标头声明了负长度）。");

        int flagsOffset = input.Position;
        var flags = (ModernFlags)input.Byte();
        const ModernFlags known = ModernFlags.HasArrayIndex | ModernFlags.HasPropertyGuid | ModernFlags.HasPropertyExtensions
            | ModernFlags.HasBinaryOrNativeSerialize | ModernFlags.BoolTrue | ModernFlags.SkippedSerialize;
        if ((flags & ~known) != 0) throw new InvalidDataException("只读（新版 GVAS 属性存在未知标志位）。");
        bool hasNativeFlag = (flags & ModernFlags.HasBinaryOrNativeSerialize) != 0;
        string? innerType = SupportedTypeParameter(type, hasNativeFlag);
        if (hasNativeFlag && !(type.Name == "StructProperty" && IsOpaqueCoreStruct(innerType)))
            throw new InvalidDataException("只读（新版 GVAS 属性采用二进制或原生自定义序列化）。");
        if ((flags & ModernFlags.SkippedSerialize) != 0)
            throw new InvalidDataException("只读（新版 GVAS 属性标为跳过序列化，不能推定存储值）。");

        int index = 0;
        if ((flags & ModernFlags.HasArrayIndex) != 0)
        {
            index = input.Int32();
            if (index is <= 0 or >= MaximumCollectionItems)
                throw new InvalidDataException("只读（新版 GVAS 静态数组索引无效或超过预算）。");
        }
        if ((flags & ModernFlags.HasPropertyGuid) != 0) input.Take(16);
        if ((flags & ModernFlags.HasPropertyExtensions) != 0)
        {
            byte extension = input.Byte();
            if (extension == 2)
                throw new InvalidDataException("只读（新版 GVAS 属性含覆盖语义扩展）。");
            if (extension != 0)
                throw new InvalidDataException("只读（新版 GVAS 属性含未知扩展块）。");
        }

        bool trueValue = (flags & ModernFlags.BoolTrue) != 0;
        if (type.Name == "BoolProperty" ? length != 0 : trueValue)
            throw new InvalidDataException("只读（新版 GVAS 布尔标志或负载长度与属性类型冲突）。");
        return new(name, type.Name, length, innerType, flagsOffset, trueValue ? (byte)1 : (byte)0, index, flags,
            type.Name == "MapProperty" ? type.Parameters[1].Name : null, lengthOffset);
    }

    static PropertyType ReadType(Reader input, int depth, ref int nodes)
    {
        if (depth >= MaximumTypeTreeDepth || ++nodes > MaximumTypeTreeNodes)
            throw new InvalidDataException("只读（新版 GVAS 属性类型参数树超出解析预算）。");
        string name = input.Name();
        int count = input.Int32();
        if (name == "None" || count < 0 || count > MaximumTypeTreeNodes - nodes)
            throw new InvalidDataException("只读（新版 GVAS 属性类型参数树无效）。");
        var parameters = new PropertyType[count];
        for (int i = 0; i < parameters.Length; i++)
            parameters[i] = ReadType(input, depth + 1, ref nodes);
        return new(name, parameters);
    }

    static bool IsOpaqueCoreStruct(string? name) => name is
        "Vector" or "Vector2D" or "Vector4" or "Rotator" or "Quat" or "Transform"
        or "Guid" or "DateTime" or "Timespan" or "LinearColor" or "Color"
        or "Box" or "Box2D" or "IntPoint" or "IntVector" or "GameplayTag";

    static SaveFieldNode ReadOpaqueTag(Reader payload, SaveTree tree, string path, string key, string typeName)
    {
        int len = payload.Remaining;
        _ = payload.Take(len);
        return tree.Leaf(path, key, typeName, $"<{len} 字节>", reason: $"GVAS 原生/只读属性 {typeName} 已保留原样。");
    }

    static SaveFieldNode ReadByteProperty(Reader payload, SaveTree tree, string path, string key)
    {
        int offset = payload.Position;
        byte v = payload.Byte();
        return tree.Leaf(path, key, "Byte", v.ToString(CultureInfo.InvariantCulture), target =>
        {
            if (!byte.TryParse(target.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte parsed))
                throw new InvalidDataException("GVAS Byte 须为 0..255 整数。");
            return (parsed.ToString(CultureInfo.InvariantCulture), [parsed]);
        }, offset, 1);
    }

    static SaveFieldNode ReadInt8Property(Reader payload, SaveTree tree, string path, string key)
    {
        int offset = payload.Position;
        sbyte v = unchecked((sbyte)payload.Byte());
        return tree.Leaf(path, key, "Int8", v.ToString(CultureInfo.InvariantCulture), target =>
        {
            if (!sbyte.TryParse(target.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out sbyte parsed))
                throw new InvalidDataException("GVAS Int8 须为 -128..127 整数。");
            return (parsed.ToString(CultureInfo.InvariantCulture), [unchecked((byte)parsed)]);
        }, offset, 1);
    }

    static string? SupportedTypeParameter(PropertyType type, bool allowNativeCoreStruct = false)
    {
        if (type.Name is "EnumProperty" or "ByteProperty")
        {
            if (type.Parameters.Length == 0) return null;
            if (type.Parameters is [var identity] &&
                (identity.Parameters.Length == 0 || identity.Parameters is [{ Name: var pkg, Parameters.Length: 0 }] && pkg.StartsWith('/')))
                return identity.Name;
        }
        else if (IsScalar(type.Name) || type.Name is "BoolProperty" or "ByteProperty" or "Int8Property" or "TextProperty" or "ObjectProperty" or "SoftObjectProperty" or "LazyObjectProperty" or "WeakObjectProperty")
        {
            if (type.Parameters.Length == 0) return null;
        }
        else if (type.Name == "StructProperty" && type.Parameters is [var identity])
        {
            if (identity.Parameters is [{ Name: "/Script/CoreUObject" }] && allowNativeCoreStruct && IsOpaqueCoreStruct(identity.Name))
                return identity.Name;
            if (identity.Parameters is [{ Name: "/Script/CoreUObject" }])
                throw new InvalidDataException("只读（新版 GVAS 原生核心结构体的专用布局未支持）。");
            if (identity.Parameters.Length == 0 || identity.Parameters is [{ Name: var package, Parameters.Length: 0 }]
                && package.StartsWith('/')) return identity.Name;
        }
        else if (type.Name == "MapProperty" && type.Parameters is [var key, var value]
            && key.Name is "IntProperty" or "StrProperty" && key.Parameters.Length == 0
            && (IsScalar(value.Name) || value.Name == "StructProperty"))
        {
            _ = SupportedTypeParameter(value);
            return key.Name;
        }
        else if (type.Name is "ArrayProperty" or "SetProperty" && type.Parameters is [var item]
            && (IsScalar(item.Name) || type.Name == "ArrayProperty" && item.Name == "StructProperty"))
        {
            _ = SupportedTypeParameter(item);
            return item.Name;
        }
        throw new InvalidDataException($"只读（新版 GVAS 属性类型或参数 {type.Name} 未支持）。");
    }

    static bool IsScalar(string type) =>
        type is "IntProperty" or "Int64Property" or "UInt32Property" or "Int16Property" or "UInt16Property" or "UInt64Property" or "FloatProperty" or "DoubleProperty" or "StrProperty" or "NameProperty" or "EnumProperty";

    static (string, byte[]) EncodeModernBool(string target, ModernFlags original)
    {
        var (text, bytes) = Boolean(target);
        var flags = original & ~ModernFlags.BoolTrue;
        if (bytes[0] != 0) flags |= ModernFlags.BoolTrue;
        return (text, [(byte)flags]);
    }
}
