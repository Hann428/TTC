// SPDX-License-Identifier: GPL-3.0-or-later
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace CheatL.GodotProbe.Unity;

public static class UnityMonoAssemblyInspector
{
    public const int MaxFileBytes = 32 * 1024 * 1024;
    private const int MaxDeclaringTypeDepth = 64;
    private const int MaxMethods = 500_000;
    private const int MaxDecodedNameChars = 16 * 1024 * 1024;
    private const int MaxQualifiedNameChars = 4096;
    private const int MaxProjectedFields = 1_000_000;

    private sealed record TypeName(string Namespace, string Name, string FullName, bool Generated, string? Container, int Depth);
    private sealed record FieldDeclaration(UnityMetadataField Field, bool Inheritable);
    private sealed record Declaration(TypeName Name, MonoSignatureType? Base, IReadOnlyList<string> Interfaces,
        List<FieldDeclaration> Fields, IReadOnlyList<UnityMetadataMethod> Methods);

    public static UnityMetadataSummary Inspect(string path)
    {
        var input = UnityStaticMetadata.ReadFile(path, MaxFileBytes);
        if (input.Bytes is not { } bytes) return new(input.Status, input.Diagnostic);
        try
        {
            using var pe = new PEReader(new MemoryStream(bytes, writable: false));
            if (!pe.HasMetadata) return Invalid("文件无 ECMA-335 CLI 元数据。");
            var metadata = pe.GetMetadataReader(MetadataReaderOptions.None, new MetadataStringDecoder(new UTF8Encoding(false, true)));
            if (!metadata.IsAssembly) return Invalid("文件没有托管程序集清单。");
            int typeCount = metadata.GetTableRowCount(TableIndex.TypeDef);
            int fieldCount = metadata.GetTableRowCount(TableIndex.Field);
            int methodCount = metadata.GetTableRowCount(TableIndex.MethodDef);
            if (typeCount > UnityStaticMetadata.MaxTypeCount || fieldCount > UnityStaticMetadata.MaxFieldCount || methodCount > MaxMethods)
                return TooLarge("托管元数据行数超出静态检查预算。");

            var names = new Names(metadata);
            foreach (var handle in metadata.TypeDefinitions) names.Definition(handle);
            var signatures = new UnityMonoSignatures(metadata, names.SignatureType);
            var declarations = new Dictionary<TypeDefinitionHandle, Declaration>();
            int remainingText = MaxDecodedNameChars;
            foreach (var handle in metadata.TypeDefinitions)
            {
                var identity = names.Definition(handle);
                if (identity.Generated) continue;
                var definition = metadata.GetTypeDefinition(handle);
                var inheritedFrom = definition.BaseType.IsNil ? (MonoSignatureType?)null : signatures.Named(definition.BaseType);
                var interfaces = new List<string>();
                foreach (var implementation in definition.GetInterfaceImplementations())
                {
                    if (interfaces.Count == 1024) throw new BadImageFormatException("接口声明过多。");
                    string label = signatures.Named(metadata.GetInterfaceImplementation(implementation).Interface).Name;
                    remainingText -= label.Length;
                    interfaces.Add(label);
                }
                var fields = ReadFields(metadata, signatures, names, definition, identity.FullName);
                var methods = ReadMethods(metadata, signatures, names, handle, definition, identity.FullName);
                remainingText -= fields.Sum(field => field.Field.Name.Length + (field.Field.DeclaredTypeName?.Length ?? 0))
                    + methods.Sum(method => method.Name.Length + (method.ReturnType?.Length ?? 0)
                        + method.ParameterTypes.Sum(parameter => parameter.Length));
                if (remainingText < 0) return TooLarge("托管成员签名超出静态检查预算。");
                declarations.Add(handle, new(identity, inheritedFrom, interfaces.AsReadOnly(), fields, methods.AsReadOnly()));
            }

            var candidates = new List<UnityMetadataType>();
            var searchable = new List<UnityMetadataType>();
            int remainingFields = MaxProjectedFields;
            foreach (var (handle, item) in declarations)
            {
                bool candidate = !UnityStaticMetadata.IsFrameworkNamespace(item.Name.Namespace);
                List<UnityMetadataField> fields = candidate ? ExpandFields(handle, declarations, ref remainingFields)
                    : item.Fields.Select(field => field.Field).ToList();
                var type = new UnityMetadataType(item.Name.Namespace, item.Name.Name, fields.AsReadOnly())
                {
                    BaseType = item.Base?.Name,
                    DeclaringType = item.Name.Container,
                    Interfaces = item.Interfaces,
                    Methods = item.Methods,
                    TypeDefinitionIndex = MetadataTokens.GetRowNumber(handle) - 1
                };
                if (candidate) candidates.Add(type);
                if (item.Methods.Count > 0) searchable.Add(type);
            }
            return new(UnityMetadataStatus.Parsed, "已读取托管字段、方法签名与本程序集继承关系。",
                layout: "ECMA-335", isEncrypted: false, typeCount: typeCount, fieldCount: fieldCount,
                types: candidates, searchableTypes: searchable, methodCount: methodCount);
        }
        catch (MonoBudgetException error)
        {
            return TooLarge(error.Message);
        }
        catch (Exception error) when (error is BadImageFormatException or ArgumentException or InvalidOperationException or OverflowException)
        {
            return Invalid("PE 或 ECMA-335 元数据、成员签名或继承关系异常，未接纳声明。");
        }
    }

    private static List<FieldDeclaration> ReadFields(MetadataReader metadata, UnityMonoSignatures signatures, Names names,
        TypeDefinition definition, string owner)
    {
        var fields = new List<FieldDeclaration>();
        foreach (var handle in definition.GetFields())
        {
            var field = metadata.GetFieldDefinition(handle);
            if ((field.Attributes & FieldAttributes.RTSpecialName) != 0) continue;
            var decoded = signatures.Field(field.Signature);
            if (decoded.FieldType is not { } kind) continue;
            var flags = field.Attributes;
            var access = flags & FieldAttributes.FieldAccessMask;
            bool isStatic = (flags & FieldAttributes.Static) != 0;
            bool literal = (flags & FieldAttributes.Literal) != 0;
            var result = new UnityMetadataField(names.Identifier(field.Name), kind, null, isStatic, literal,
                (flags & FieldAttributes.InitOnly) != 0)
            {
                DeclaringType = owner,
                DeclaredTypeName = decoded.Name,
                HasDefaultRecord = !field.GetDefaultValue().IsNil
            };
            fields.Add(new(result, !isStatic && !literal && access is not (FieldAttributes.PrivateScope or FieldAttributes.Private)));
        }
        return fields;
    }

    private static List<UnityMetadataMethod> ReadMethods(MetadataReader metadata, UnityMonoSignatures signatures, Names names,
        TypeDefinitionHandle type, TypeDefinition definition, string owner)
    {
        var methods = new List<UnityMetadataMethod>();
        foreach (var handle in definition.GetMethods())
        {
            var method = metadata.GetMethodDefinition(handle);
            bool isStatic = (method.Attributes & MethodAttributes.Static) != 0;
            var signature = signatures.Method(method.Signature);
            if (signature.IsInstance == isStatic) throw new BadImageFormatException("方法签名与静态标记不一致。");
            methods.Add(new(owner, names.Identifier(method.Name), signature.Parameters.Count, isStatic,
                (ushort)method.Attributes, signature.ReturnType)
            {
                ParameterTypes = signature.Parameters,
                DeclaringTypeDefinitionIndex = MetadataTokens.GetRowNumber(type) - 1,
                MetadataToken = unchecked((uint)MetadataTokens.GetToken(handle))
            });
        }
        return methods;
    }

    private static List<UnityMetadataField> ExpandFields(TypeDefinitionHandle start,
        Dictionary<TypeDefinitionHandle, Declaration> declarations, ref int remaining)
    {
        var fields = new List<UnityMetadataField>();
        var seen = new HashSet<TypeDefinitionHandle>();
        var cursor = start;
        while (!cursor.IsNil && declarations.TryGetValue(cursor, out var item))
        {
            if (seen.Count >= MaxDeclaringTypeDepth || !seen.Add(cursor))
                throw new BadImageFormatException("基类深度或引用异常。");
            bool inherited = cursor != start;
            if (!inherited || !UnityStaticMetadata.IsFrameworkNamespace(item.Name.Namespace))
                foreach (var field in item.Fields)
                {
                    if (inherited && !field.Inheritable) continue;
                    if (--remaining < 0) throw new MonoBudgetException("展开的继承字段超出静态检查预算。");
                    fields.Add(inherited ? field.Field with { IsInherited = true } : field.Field);
                }
            cursor = item.Base?.Definition ?? default;
        }
        return fields;
    }

    private sealed class Names(MetadataReader metadata)
    {
        private readonly Dictionary<StringHandle, string> strings = new();
        private readonly Dictionary<TypeDefinitionHandle, TypeName> definitions = new();
        private readonly Dictionary<string, TypeDefinitionHandle> local = new(StringComparer.Ordinal);
        private readonly Dictionary<TypeReferenceHandle, MonoSignatureType> references = new();
        private int remainingStrings = MaxDecodedNameChars;
        private int remainingQualified = MaxDecodedNameChars;

        internal string Identifier(StringHandle handle, bool allowEmpty = false)
        {
            if (!strings.TryGetValue(handle, out string? name))
            {
                name = metadata.GetString(handle);
                if (!UnityStaticMetadata.IsValidIdentifier(name, allowEmpty: true))
                    throw new BadImageFormatException("托管元数据标识符无效。");
                remainingStrings -= name.Length;
                if (remainingStrings < 0) throw new MonoBudgetException("托管元数据标识符超出静态检查预算。");
                strings.Add(handle, name);
            }
            if (!allowEmpty && name.Length == 0) throw new BadImageFormatException("托管元数据缺少标识符。");
            return name;
        }

        internal TypeName Definition(TypeDefinitionHandle handle, int depth = 0)
        {
            if (depth >= MaxDeclaringTypeDepth) throw new BadImageFormatException("嵌套类型层级或引用异常。");
            if (definitions.TryGetValue(handle, out var found)) return found;
            var definition = metadata.GetTypeDefinition(handle);
            var enclosingHandle = definition.GetDeclaringType();
            var enclosing = enclosingHandle.IsNil ? null : Definition(enclosingHandle, depth + 1);
            int nesting = (enclosing?.Depth ?? 0) + 1;
            if (nesting > MaxDeclaringTypeDepth) throw new BadImageFormatException("嵌套类型层级或引用异常。");
            string part = Identifier(definition.Name);
            string ns = enclosing?.Namespace ?? Identifier(definition.Namespace, allowEmpty: true);
            string name = enclosing == null ? part : enclosing.Name + "+" + part;
            string fullName = Qualify(ns, name);
            var item = new TypeName(ns, name, fullName,
                enclosing?.Generated == true || UnityStaticMetadata.IsGeneratedName(part)
                    || HasCompilerGeneratedAttribute(metadata, definition),
                enclosing?.FullName, nesting);
            definitions.Add(handle, item);
            if (!local.TryAdd(fullName, handle))
                throw new BadImageFormatException("托管元数据定义了重复的完整类型名称。");
            return item;
        }

        internal MonoSignatureType SignatureType(EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeDefinition => new(Definition((TypeDefinitionHandle)handle).FullName, Definition: (TypeDefinitionHandle)handle),
            HandleKind.TypeReference => Reference((TypeReferenceHandle)handle),
            _ => throw new BadImageFormatException("托管类型引用无效。")
        };

        private MonoSignatureType Reference(TypeReferenceHandle handle)
        {
            if (references.TryGetValue(handle, out var found)) return found;
            var parts = new Stack<string>();
            EntityHandle scope = handle;
            string nameSpace = "";
            while (scope.Kind == HandleKind.TypeReference)
            {
                if (parts.Count >= MaxDeclaringTypeDepth) throw new BadImageFormatException("引用类型嵌套层级异常。");
                var node = metadata.GetTypeReference((TypeReferenceHandle)scope);
                parts.Push(Identifier(node.Name));
                nameSpace = Identifier(node.Namespace, allowEmpty: true);
                scope = node.ResolutionScope;
                if (scope.IsNil) break;
            }
            string qualified = Qualify(nameSpace, string.Join("+", parts));
            var result = new MonoSignatureType(qualified, Definition: !scope.IsNil && scope.Kind == HandleKind.ModuleDefinition
                && local.TryGetValue(qualified, out var definition) ? definition : default);
            references.Add(handle, result);
            return result;
        }

        private string Qualify(string nameSpace, string name)
        {
            int length = name.Length + (nameSpace.Length == 0 ? 0 : nameSpace.Length + 1);
            if (length > MaxQualifiedNameChars || length > remainingQualified)
                throw new MonoBudgetException("完整类型名称超出静态检查预算。");
            remainingQualified -= length;
            return nameSpace.Length == 0 ? name : nameSpace + "." + name;
        }
    }

    private static bool HasCompilerGeneratedAttribute(MetadataReader metadata, TypeDefinition type)
    {
        foreach (var handle in type.GetCustomAttributes())
        {
            var constructor = metadata.GetCustomAttribute(handle).Constructor;
            EntityHandle attributeType = constructor.Kind switch
            {
                HandleKind.MemberReference => metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent,
                HandleKind.MethodDefinition => metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
                _ => default
            };
            var (name, nameSpace) = attributeType.Kind switch
            {
                HandleKind.TypeDefinition => ReadAttributeType(metadata.GetTypeDefinition((TypeDefinitionHandle)attributeType)),
                HandleKind.TypeReference => ReadAttributeReference(metadata.GetTypeReference((TypeReferenceHandle)attributeType)),
                _ => default
            };
            if (!name.IsNil && metadata.StringComparer.Equals(name, "CompilerGeneratedAttribute")
                && metadata.StringComparer.Equals(nameSpace, "System.Runtime.CompilerServices"))
                return true;
        }
        return false;
    }

    private static (StringHandle, StringHandle) ReadAttributeType(TypeDefinition type) => (type.Name, type.Namespace);
    private static (StringHandle, StringHandle) ReadAttributeReference(TypeReference type) => (type.Name, type.Namespace);
    private static UnityMetadataSummary Invalid(string reason) => new(UnityMetadataStatus.InvalidManagedAssembly, reason);
    private static UnityMetadataSummary TooLarge(string reason) => new(UnityMetadataStatus.SizeLimitExceeded, reason);
    private sealed class MonoBudgetException(string message) : Exception(message);
}
