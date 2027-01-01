// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Reflection.Metadata;

namespace CheatL.GodotProbe.Unity;

internal readonly record struct MonoSignatureType(string Name, string? FieldType = null, TypeDefinitionHandle Definition = default);
internal sealed record MonoMethodSignature(bool IsInstance, string ReturnType, IReadOnlyList<string> Parameters);

// ECMA-335 signature decoding without reflection loading. Bound nested syntax before recursing,
// including TypeSpec references and function pointers. A corrupt blob cannot exhaust the managed stack.
internal sealed class UnityMonoSignatures(MetadataReader metadata, Func<EntityHandle, MonoSignatureType> describeNamed)
{
    private const int MaxDepth = 48;
    private const int MaxSignatureBytes = 64 * 1024;
    private const int MaxParameters = 1024;
    private const int MaxTypeNameLength = 4096;
    private int remainingBlobBytes = 64 * 1024 * 1024;
    private readonly Dictionary<BlobHandle, MonoSignatureType> fields = new();
    private readonly Dictionary<BlobHandle, MonoMethodSignature> methods = new();

    internal MonoSignatureType Field(BlobHandle handle)
    {
        if (fields.TryGetValue(handle, out var found)) return found;
        var reader = Open(handle);
        if (reader.ReadSignatureHeader().RawValue != 0x06)
            throw Invalid();
        var result = ReadType(ref reader, 0);
        RequireEnd(reader);
        fields.Add(handle, result);
        return result;
    }

    internal MonoMethodSignature Method(BlobHandle handle)
    {
        if (methods.TryGetValue(handle, out var found)) return found;
        var reader = Open(handle);
        var result = ReadMethod(ref reader, 0);
        RequireEnd(reader);
        methods.Add(handle, result);
        return result;
    }

    internal MonoSignatureType Named(EntityHandle handle) => ReadNamed(handle, 0);

    private BlobReader Open(BlobHandle handle)
    {
        if (handle.IsNil) throw Invalid();
        var reader = metadata.GetBlobReader(handle);
        if (reader.Length is <= 0 or > MaxSignatureBytes || reader.Length > remainingBlobBytes)
            throw Invalid();
        remainingBlobBytes -= reader.Length;
        return reader;
    }

    private MonoMethodSignature ReadMethod(ref BlobReader reader, int depth)
    {
        RequireDepth(depth);
        var header = reader.ReadSignatureHeader();
        int convention = header.RawValue & 15;
        if (header.Kind != SignatureKind.Method || (header.RawValue & 0x80) != 0
            || (header.RawValue & 0x40) != 0 && !header.IsInstance
            || convention is not (0 or 1 or 2 or 3 or 4 or 5 or 9 or 11))
            throw Invalid();
        if (header.IsGeneric && BoundedCount(ref reader, MaxParameters) == 0) throw Invalid();
        int parameterCount = BoundedCount(ref reader, MaxParameters);
        var returnType = ReadType(ref reader, depth + 1, allowVoid: true);
        var parameters = new string[parameterCount];
        int length = returnType.Name.Length;
        for (int i = 0; i < parameters.Length; i++)
        {
            parameters[i] = ReadType(ref reader, depth + 1).Name;
            length += parameters[i].Length;
            if (length > MaxSignatureBytes) throw Invalid();
        }
        return new(header.IsInstance, returnType.Name, Array.AsReadOnly(parameters));
    }

    private MonoSignatureType ReadType(ref BlobReader reader, int depth, bool allowVoid = false)
    {
        RequireDepth(depth);
        int code = reader.ReadByte();
        for (int i = 0; code is 0x1f or 0x20; i++)
        {
            if (i == 16) throw Invalid();
            _ = ReadNamed(reader.ReadTypeHandle(), depth + 1);
            code = reader.ReadByte();
        }
        return code switch
        {
            0x01 when allowVoid => new("Void"),
            0x02 => new("Boolean", "Boolean"),
            0x03 => new("Char"),
            0x04 => new("SByte"),
            0x05 => new("Byte"),
            0x06 => new("Int16"),
            0x07 => new("UInt16"),
            0x08 => new("Int32", "Int32"),
            0x09 => new("UInt32"),
            0x0a => new("Int64", "Int64"),
            0x0b => new("UInt64"),
            0x0c => new("Single", "Single"),
            0x0d => new("Double", "Double"),
            0x0e => new("String", "String"),
            0x0f => new(Decorate(ReadType(ref reader, depth + 1, allowVoid: true).Name, "*")),
            0x10 => new(Decorate(ReadType(ref reader, depth + 1).Name, "&")),
            0x11 or 0x12 => ReadNamed(reader.ReadTypeHandle(), depth + 1) with { FieldType = code == 0x12 ? "ObjectRef" : null },
            0x13 or 0x1e => new((code == 0x13 ? "!" : "!!") + BoundedCount(ref reader, ushort.MaxValue).ToString(CultureInfo.InvariantCulture)),
            0x14 => ReadArray(ref reader, depth + 1),
            0x15 => ReadGeneric(ref reader, depth + 1),
            0x16 => new("TypedReference"),
            0x18 => new("IntPtr"),
            0x19 => new("UIntPtr"),
            0x1b => FunctionPointer(ref reader, depth + 1),
            0x1c => new("System.Object", "ObjectRef"),
            0x1d => new(Decorate(ReadType(ref reader, depth + 1).Name, "[]")),
            _ => throw Invalid()
        };
    }

    private MonoSignatureType ReadNamed(EntityHandle handle, int depth)
    {
        RequireDepth(depth);
        if (handle.IsNil) throw Invalid();
        if (handle.Kind != HandleKind.TypeSpecification)
            return describeNamed(handle);
        var reader = Open(metadata.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
        var result = ReadType(ref reader, depth + 1);
        RequireEnd(reader);
        return result;
    }

    private MonoSignatureType ReadArray(ref BlobReader reader, int depth)
    {
        var element = ReadType(ref reader, depth).Name;
        int rank = BoundedCount(ref reader, 32);
        if (rank == 0) throw Invalid();
        int sizes = BoundedCount(ref reader, rank);
        for (int i = 0; i < sizes; i++) _ = reader.ReadCompressedInteger();
        int bounds = BoundedCount(ref reader, rank);
        for (int i = 0; i < bounds; i++) _ = reader.ReadCompressedSignedInteger();
        return new(Decorate(element, rank == 1 ? "[*]" : "[" + new string(',', rank - 1) + "]"));
    }

    private MonoSignatureType ReadGeneric(ref BlobReader reader, int depth)
    {
        int kind = reader.ReadByte();
        if (kind is not (0x11 or 0x12)) throw Invalid();
        var owner = ReadNamed(reader.ReadTypeHandle(), depth);
        int count = BoundedCount(ref reader, MaxParameters);
        if (count == 0) throw Invalid();
        int length = owner.Name.Length + count + 1;
        var arguments = new string[count];
        for (int i = 0; i < count; i++)
        {
            arguments[i] = ReadType(ref reader, depth).Name;
            length += arguments[i].Length;
            if (length > MaxTypeNameLength) throw Invalid();
        }
        return new(owner.Name + "<" + string.Join(",", arguments) + ">", kind == 0x12 ? "ObjectRef" : null, owner.Definition);
    }

    private MonoSignatureType FunctionPointer(ref BlobReader reader, int depth)
    {
        var signature = ReadMethod(ref reader, depth);
        int length = signature.ReturnType.Length + signature.Parameters.Count + signature.Parameters.Sum(parameter => parameter.Length);
        if (length > MaxTypeNameLength - 8) throw Invalid();
        return new("fn(" + string.Join(",", signature.Parameters) + ")->" + signature.ReturnType);
    }

    private static int BoundedCount(ref BlobReader reader, int max)
    {
        int count = reader.ReadCompressedInteger();
        if (count < 0 || count > max) throw Invalid();
        return count;
    }

    private static string Decorate(string name, string suffix)
    {
        if (name.Length > MaxTypeNameLength - suffix.Length) throw Invalid();
        return name + suffix;
    }

    private static void RequireEnd(BlobReader reader)
    {
        if (reader.RemainingBytes != 0) throw Invalid();
    }

    private static void RequireDepth(int depth)
    {
        if (depth > MaxDepth) throw Invalid();
    }

    private static BadImageFormatException Invalid() => new("ECMA-335 成员签名截断、越界或包含未支持的签名形式。");
}
