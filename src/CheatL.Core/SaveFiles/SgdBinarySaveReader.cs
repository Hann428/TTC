// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

/// <summary>
/// Cross-game reader/writer for self-describing chunked binary reflection saves
/// structured as SGDD (CRC64-Jones schema dictionary) + SGDm (root object ID) + SGDS (CRC64-Jones object instances).
/// Extracts every fixed-width scalar field from the file's own embedded schema table, resolves 1-hop object names,
/// and recalculates per-chunk CRC64-Jones checksums automatically on write.
/// </summary>
internal static class SgdBinarySaveReader
{
    const int MaxProbeBytes = 4096;
    const int MaxSections = 128;
    const int MaxSchemasPerSection = 512;
    const int MaxFieldsPerSchema = 256;
    const int MaxObjectsPerSection = 16384;
    const int MaxTotalObjects = 32768;
    const int MaxEmittedLeaves = SaveTree.LargeNodeLimit;
    const int MaxArrayElements = 262144;
    const ulong Crc64JonesPoly = 0x95AC9329AC4BC9B5UL;

    static readonly ulong[] Crc64Table = BuildCrc64Table();

    sealed record SchemaField(string Name, ushort TypeTag);
    sealed record SchemaDef(ulong TypeId, string ClassName, IReadOnlyList<SchemaField> Fields);
    sealed record ParsedScalar(string Name, ushort TypeTag, int PayloadOffset, int Length, string RawValue);
    sealed record ParsedObject(
        ulong ObjectId,
        string ClassName,
        int SectionIndex,
        string? DirectName,
        string? DirectEnumTag,
        ulong? FirstRefId,
        List<ParsedScalar> Scalars);
    sealed record SgdSection(int SgdsHeaderOffset, int SgdsBodyOffset, int SgdsBodyLength, List<ParsedObject> Objects);

    internal static bool Identify(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 48) return false;
        int limit = Math.Min(bytes.Length - 20, MaxProbeBytes);
        for (int i = 0; i <= limit; i++)
        {
            if (bytes[i] != (byte)'S' || bytes[i + 1] != (byte)'G' || bytes[i + 2] != (byte)'D' || bytes[i + 3] != (byte)'D')
                continue;
            uint ver = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(i + 4, 4));
            if (ver != 2) continue;
            ulong expectedHash = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(i + 8, 8));
            uint bodySize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(i + 16, 4));
            if (bodySize < 24 || (long)i + 20 + bodySize > bytes.Length) continue;
            var body = bytes.Slice(i + 20, (int)bodySize);
            if (!body.StartsWith("SGDd"u8)) continue;
            if (ComputeCrc64Jones(body) == expectedHash)
                return true;
        }
        return false;
    }

    internal static SaveLayout Read(byte[] bytes)
    {
        var sections = ParseAllSections(bytes);
        if (sections.Count == 0)
            throw new InvalidDataException("未找到完整的自描述 SGD 二进制结构区段。");

        // Build global ObjectId -> human-readable name map from objects that expose m_NameId / m_Name / Name.
        var nameByObjId = new Dictionary<ulong, string>();
        foreach (var sec in sections)
        {
            foreach (var obj in sec.Objects)
            {
                if (!string.IsNullOrWhiteSpace(obj.DirectName)
                    && !obj.DirectName.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    nameByObjId.TryAdd(obj.ObjectId, obj.DirectName);
                }
            }
        }

        // Order objects so core gameplay states & named objects come first (preserving determinism across edits).
        var orderedObjects = new List<(ParsedObject Obj, string DisplayGroup, string DisplayObject, int Priority)>();
        var groupCounters = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var sec in sections)
        {
            foreach (var obj in sec.Objects)
            {
                if (obj.Scalars.Count == 0) continue;
                string shortClass = ShortClassName(obj.ClassName);
                string? resolvedName = !string.IsNullOrWhiteSpace(obj.DirectEnumTag)
                    ? obj.DirectEnumTag
                    : !string.IsNullOrWhiteSpace(obj.DirectName)
                        ? obj.DirectName
                        : (obj.FirstRefId is ulong refId && nameByObjId.TryGetValue(refId, out string? linked) ? linked : null);

                // Skip pure lookup-dictionary helper objects whose only scalar is an internal ID hash.
                if (obj.Scalars.Count == 1
                    && shortClass.EndsWith("Id", StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(obj.DirectName))
                    continue;

                string labelBase = string.IsNullOrWhiteSpace(resolvedName) || resolvedName.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
                    ? shortClass
                    : $"{shortClass} · {SanitizeSegment(resolvedName)}";
                int seq = groupCounters.TryGetValue(labelBase, out int prev) ? prev + 1 : 1;
                groupCounters[labelBase] = seq;
                string objDisplay = seq == 1 ? labelBase : $"{labelBase} #{seq}";
                int priority = ScoreClassPriority(shortClass);
                orderedObjects.Add((obj, shortClass, objDisplay, priority));
            }
        }

        var tree = new SaveTree(SaveFormat.StructuredBinary, bytes);
        var byGroup = new Dictionary<string, List<SaveFieldNode>>(StringComparer.Ordinal);
        var groupOrder = new List<string>();
        int emittedNodes = 0;

        foreach (var item in orderedObjects
            .OrderByDescending(x => x.Priority)
            .ThenBy(x => x.Obj.SectionIndex)
            .ThenBy(x => x.DisplayObject, StringComparer.Ordinal))
        {
            if (emittedNodes + 2 >= MaxEmittedLeaves) break;
            var obj = item.Obj;
            string groupKey = item.DisplayGroup;
            string groupPath = SaveTree.Path("/sgd", groupKey);
            string objPath = SaveTree.Path(groupPath, item.DisplayObject);

            var fieldNodes = new List<SaveFieldNode>(obj.Scalars.Count);
            var usedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var scalar in obj.Scalars)
            {
                if (emittedNodes + 2 >= MaxEmittedLeaves) break;
                string fieldKey = usedNames.Add(scalar.Name) ? scalar.Name : $"{scalar.Name}_{scalar.PayloadOffset:X}";
                string leafPath = SaveTree.Path(objPath, fieldKey);
                ushort localTag = scalar.TypeTag;
                fieldNodes.Add(tree.Leaf(
                    leafPath,
                    scalar.Name,
                    FormatTypeName(localTag),
                    scalar.RawValue,
                    value => EncodeScalar(value, localTag),
                    scalar.PayloadOffset,
                    scalar.Length));
                emittedNodes++;
            }

            if (fieldNodes.Count == 0) continue;
            if (!byGroup.TryGetValue(groupKey, out var groupChildren))
            {
                groupChildren = [];
                byGroup[groupKey] = groupChildren;
                groupOrder.Add(groupKey);
                emittedNodes++;
            }
            groupChildren.Add(tree.Branch(objPath, item.DisplayObject, "结构对象", fieldNodes));
            emittedNodes++;
        }

        var rootNodes = new List<SaveFieldNode>(groupOrder.Count);
        foreach (string groupKey in groupOrder)
        {
            var children = byGroup[groupKey];
            string groupPath = SaveTree.Path("/sgd", groupKey);
            rootNodes.Add(tree.Branch(groupPath, $"{groupKey}（{children.Count}）", "对象分组", children));
        }

        var chunkBounds = sections
            .Select(s => (HeaderOffset: s.SgdsHeaderOffset, BodyOffset: s.SgdsBodyOffset, BodyLength: s.SgdsBodyLength))
            .ToArray();

        var layout = tree.Finish(rootNodes, "SGD 反射二进制");
        return layout with
        {
            Rewrite = edits => RewriteWithCrc64(bytes, chunkBounds, edits),
        };
    }

    static byte[] RewriteWithCrc64(
        byte[] original,
        (int HeaderOffset, int BodyOffset, int BodyLength)[] sgdsChunks,
        IReadOnlyList<SaveEdit> edits)
    {
        byte[] updated = (byte[])original.Clone();
        var touchedChunks = new HashSet<int>();
        foreach (var edit in edits)
        {
            if (edit.Offset < 0 || edit.Length <= 0 || edit.Replacement.Length != edit.Length
                || edit.Offset + edit.Length > updated.Length)
                throw new InvalidDataException("SGD 标量编辑偏移或定长字节数无效。");
            edit.Replacement.CopyTo(updated.AsSpan(edit.Offset, edit.Length));
            for (int c = 0; c < sgdsChunks.Length; c++)
            {
                var chunk = sgdsChunks[c];
                if (edit.Offset >= chunk.BodyOffset && edit.Offset + edit.Length <= chunk.BodyOffset + chunk.BodyLength)
                {
                    touchedChunks.Add(c);
                    break;
                }
            }
        }
        // Recalculate exact CRC64-Jones for every modified SGDS chunk header.
        foreach (int c in touchedChunks)
        {
            var chunk = sgdsChunks[c];
            ulong crc = ComputeCrc64Jones(updated.AsSpan(chunk.BodyOffset, chunk.BodyLength));
            BinaryPrimitives.WriteUInt64LittleEndian(updated.AsSpan(chunk.HeaderOffset + 8, 8), crc);
        }
        return updated;
    }

    static List<SgdSection> ParseAllSections(byte[] bytes)
    {
        var sections = new List<SgdSection>();
        int totalObjects = 0;
        int pos = 0;
        while (pos + 20 <= bytes.Length && sections.Count < MaxSections)
        {
            int sgddAt = IndexOfFourCc(bytes, pos, (byte)'S', (byte)'G', (byte)'D', (byte)'D');
            if (sgddAt < 0) break;
            if (!TryReadChunk64(bytes, sgddAt, "SGDD"u8, out int sgddBodyOffset, out int sgddBodyLen, out ulong sgddHash))
            {
                pos = sgddAt + 4;
                continue;
            }
            if (ComputeCrc64Jones(bytes.AsSpan(sgddBodyOffset, sgddBodyLen)) != sgddHash)
            {
                pos = sgddAt + 4;
                continue;
            }

            var schemas = ParseSchemas(bytes, sgddBodyOffset, sgddBodyOffset + sgddBodyLen);
            int next = sgddBodyOffset + sgddBodyLen;
            if (schemas.Count == 0)
            {
                pos = next;
                continue;
            }

            // Skip optional SGDm root metadata chunk.
            if (next + 12 <= bytes.Length
                && bytes[next] == (byte)'S' && bytes[next + 1] == (byte)'G'
                && bytes[next + 2] == (byte)'D' && bytes[next + 3] == (byte)'m')
            {
                uint msz = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(next + 8, 4));
                if ((long)next + 12 + msz <= bytes.Length)
                    next += 12 + (int)msz;
            }

            if (!TryReadChunk64(bytes, next, "SGDS"u8, out int sgdsBodyOffset, out int sgdsBodyLen, out ulong sgdsHash))
            {
                pos = next;
                continue;
            }
            if (ComputeCrc64Jones(bytes.AsSpan(sgdsBodyOffset, sgdsBodyLen)) != sgdsHash)
                throw new InvalidDataException("SGD 数据区段 CRC64-Jones 校验失败。");

            var objects = ParseObjects(bytes, sgdsBodyOffset, sgdsBodyOffset + sgdsBodyLen, schemas, sections.Count, ref totalObjects);
            sections.Add(new SgdSection(next, sgdsBodyOffset, sgdsBodyLen, objects));
            pos = sgdsBodyOffset + sgdsBodyLen;
        }
        return sections;
    }

    static Dictionary<ulong, SchemaDef> ParseSchemas(byte[] bytes, int start, int end)
    {
        var schemas = new Dictionary<ulong, SchemaDef>();
        int p = start;
        while (p + 12 <= end && schemas.Count < MaxSchemasPerSection)
        {
            if (bytes[p] != (byte)'S' || bytes[p + 1] != (byte)'G'
                || bytes[p + 2] != (byte)'D' || bytes[p + 3] != (byte)'d')
                break;
            uint ssz = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p + 8, 4));
            int q = p + 12;
            int qend = q + (int)ssz;
            if (ssz < 18 || qend > end || qend < q) break;

            ulong typeId = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(q, 8));
            q += 12; // typeId (8) + classFlags/version (4)
            ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(q, 2));
            q += 2;
            if (q + nameLen + 4 > qend) break;
            string className = Encoding.UTF8.GetString(bytes, q, nameLen);
            q += nameLen;
            uint fieldCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(q, 4));
            q += 4;
            if (fieldCount > MaxFieldsPerSchema) break;

            var fields = new List<SchemaField>((int)fieldCount);
            bool valid = true;
            for (int f = 0; f < fieldCount; f++)
            {
                if (q + 2 > qend) { valid = false; break; }
                ushort fLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(q, 2));
                q += 2;
                if (q + fLen + 2 > qend) { valid = false; break; }
                string fName = Encoding.UTF8.GetString(bytes, q, fLen);
                q += fLen;
                ushort fType = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(q, 2));
                q += 2;
                fields.Add(new SchemaField(fName, fType));
            }
            if (valid && q == qend)
                schemas[typeId] = new SchemaDef(typeId, className, fields);
            p = qend;
        }
        return schemas;
    }

    static List<ParsedObject> ParseObjects(
        byte[] bytes,
        int start,
        int end,
        Dictionary<ulong, SchemaDef> schemas,
        int sectionIndex,
        ref int totalObjects)
    {
        var list = new List<ParsedObject>();
        int p = start;
        int sectionCount = 0;
        while (p + 12 <= end && sectionCount < MaxObjectsPerSection && totalObjects < MaxTotalObjects)
        {
            if (bytes[p] != (byte)'S' || bytes[p + 1] != (byte)'G'
                || bytes[p + 2] != (byte)'D' || bytes[p + 3] != (byte)'s')
                break;
            uint ssz = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p + 8, 4));
            int q = p + 12;
            int qend = q + (int)ssz;
            if (ssz < 16 || qend > end || qend < q) break;

            ulong objId = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(q, 8));
            ulong typeId = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(q + 8, 8));
            q += 16;

            if (schemas.TryGetValue(typeId, out var schema))
            {
                var scalars = new List<ParsedScalar>();
                string? directName = null;
                string? directEnum = null;
                ulong? firstRef = null;
                bool ok = true;
                foreach (var field in schema.Fields)
                {
                    if (!TryConsumeField(bytes, ref q, qend, field, scalars, ref directName, ref directEnum, ref firstRef))
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok && q == qend)
                {
                    list.Add(new ParsedObject(objId, schema.ClassName, sectionIndex, directName, directEnum, firstRef, scalars));
                    sectionCount++;
                    totalObjects++;
                }
            }
            p = qend;
        }
        return list;
    }

    static bool TryConsumeField(
        byte[] bytes,
        ref int q,
        int qend,
        SchemaField field,
        List<ParsedScalar> scalars,
        ref string? directName,
        ref string? directEnum,
        ref ulong? firstRef)
    {
        int start = q;
        switch (field.TypeTag)
        {
            case 0x0002: // Byte / UInt8
                if (q + 1 > qend) return false;
                scalars.Add(new(field.Name, field.TypeTag, start, 1, bytes[q].ToString(CultureInfo.InvariantCulture)));
                q += 1;
                return true;
            case 0x000B: // Bool
                if (q + 1 > qend) return false;
                scalars.Add(new(field.Name, field.TypeTag, start, 1, bytes[q] != 0 ? "true" : "false"));
                q += 1;
                return true;
            case 0x0003: // UInt16
                if (q + 2 > qend) return false;
                scalars.Add(new(field.Name, field.TypeTag, start, 2,
                    BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(q, 2)).ToString(CultureInfo.InvariantCulture)));
                q += 2;
                return true;
            case 0x0005: // Int32
                if (q + 4 > qend) return false;
                scalars.Add(new(field.Name, field.TypeTag, start, 4,
                    BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(q, 4)).ToString(CultureInfo.InvariantCulture)));
                q += 4;
                return true;
            case 0x0006: // UInt32
                if (q + 4 > qend) return false;
                scalars.Add(new(field.Name, field.TypeTag, start, 4,
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(q, 4)).ToString(CultureInfo.InvariantCulture)));
                q += 4;
                return true;
            case 0x0007: // Int64
                if (q + 8 > qend) return false;
                scalars.Add(new(field.Name, field.TypeTag, start, 8,
                    BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(q, 8)).ToString(CultureInfo.InvariantCulture)));
                q += 8;
                return true;
            case 0x0008: // UInt64
                if (q + 8 > qend) return false;
                scalars.Add(new(field.Name, field.TypeTag, start, 8,
                    BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(q, 8)).ToString(CultureInfo.InvariantCulture)));
                q += 8;
                return true;
            case 0x0009: // Float32
                if (q + 4 > qend) return false;
                float fv = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(q, 4));
                if (float.IsFinite(fv))
                    scalars.Add(new(field.Name, field.TypeTag, start, 4, fv.ToString("G9", CultureInfo.InvariantCulture)));
                q += 4;
                return true;
            case 0x000C: // u16-prefixed UTF-8/ASCII string
                if (q + 2 > qend) return false;
                ushort sLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(q, 2));
                q += 2;
                if (q + sLen > qend) return false;
                string sVal = Encoding.UTF8.GetString(bytes, q, sLen);
                q += sLen;
                if (directName == null && IsIdentityStringField(field.Name) && !string.IsNullOrWhiteSpace(sVal))
                    directName = sVal;
                return true;
            case 0x000E: // Vec3 (3 * Float32)
                if (q + 12 > qend) return false;
                q += 12;
                return true;
            case 0x0014: // Enum (u32 value + u16 nameLen + ASCII name)
                if (q + 6 > qend) return false;
                ushort eLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(q + 4, 2));
                if (q + 6 + eLen > qend) return false;
                string eName = Encoding.UTF8.GetString(bytes, q + 6, eLen);
                q += 6 + eLen;
                if (directEnum == null
                    && (field.Name.Equals("m_Type", StringComparison.OrdinalIgnoreCase)
                        || field.Name.Equals("m_SubType", StringComparison.OrdinalIgnoreCase)
                        || field.Name.Equals("m_Mode", StringComparison.OrdinalIgnoreCase))
                    && !string.IsNullOrWhiteSpace(eName))
                    directEnum = eName;
                return true;
            case 0x0055: // Object reference (u64)
                if (q + 8 > qend) return false;
                ulong refId = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(q, 8));
                q += 8;
                if (firstRef == null && refId != 0
                    && (field.Name.Equals("m_Id", StringComparison.OrdinalIgnoreCase)
                        || field.Name.Equals("m_Item", StringComparison.OrdinalIgnoreCase)
                        || field.Name.Equals("m_ItemId", StringComparison.OrdinalIgnoreCase)))
                    firstRef = refId;
                return true;
            case 0x0027: // Array<Int8>
            case 0x0028: // Array<UInt8>
                return SkipFixedArray(bytes, ref q, qend, 1);
            case 0x0029: // Array<Int16/UInt16>
            case 0x002A: // Array<UInt16>
                return SkipFixedArray(bytes, ref q, qend, 2);
            case 0x002B: // Array<Int32>
            case 0x002C: // Array<UInt32>
            case 0x002F: // Array<Float32>
                return SkipFixedArray(bytes, ref q, qend, 4);
            case 0x0019: // Array<EmbeddedRef>
            case 0x002D: // Array<Int64>
            case 0x002E: // Array<UInt64>
            case 0x0039: // Array<UInt64/Hash>
            case 0x003B: // Array<UInt64/Ref>
            case 0x0056: // Array<ObjRef>
                return SkipFixedArray(bytes, ref q, qend, 8);
            case 0x001E: // Array<String>
                if (q + 4 > qend) return false;
                uint strCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(q, 4));
                q += 4;
                if (strCount > MaxArrayElements) return false;
                for (uint i = 0; i < strCount; i++)
                {
                    if (q + 2 > qend) return false;
                    ushort len = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(q, 2));
                    q += 2;
                    if (q + len > qend) return false;
                    q += len;
                }
                return true;
            default:
                return false;
        }
    }

    static bool SkipFixedArray(byte[] bytes, ref int q, int qend, int elemBytes)
    {
        if (q + 4 > qend) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(q, 4));
        q += 4;
        if (count > MaxArrayElements) return false;
        long byteLen = (long)count * elemBytes;
        if (q + byteLen > qend) return false;
        q += (int)byteLen;
        return true;
    }

    static bool IsIdentityStringField(string name) =>
        name.Equals("m_NameId", StringComparison.OrdinalIgnoreCase)
        || name.Equals("m_Name", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Name", StringComparison.OrdinalIgnoreCase)
        || name.Equals("m_Id", StringComparison.OrdinalIgnoreCase);

    static int ScoreClassPriority(string shortClass)
    {
        string low = shortClass.ToLowerInvariant();
        if (low.Contains("health", StringComparison.Ordinal) || low.Contains("stamina", StringComparison.Ordinal))
            return 100;
        if (low.Contains("inventory.group", StringComparison.Ordinal) || low.Contains("wallet", StringComparison.Ordinal) || low.Contains("money", StringComparison.Ordinal))
            return 95;
        if (low.Contains("progression", StringComparison.Ordinal) || low.Contains("player", StringComparison.Ordinal) || low.Contains("gametypeinfo", StringComparison.Ordinal))
            return 90;
        if (low.Contains("inventory.item", StringComparison.Ordinal))
            return 80;
        if (low.Contains("skill", StringComparison.Ordinal) || low.Contains("buff", StringComparison.Ordinal))
            return 75;
        if (low.Contains("hint", StringComparison.Ordinal) || low.Contains("encounter", StringComparison.Ordinal) || low.Contains("spot", StringComparison.Ordinal))
            return 10;
        return 50;
    }

    static string ShortClassName(string className)
    {
        string trimmed = className.StartsWith("Savegame::", StringComparison.OrdinalIgnoreCase)
            ? className["Savegame::".Length..]
            : className;
        return trimmed.Replace("::", ".", StringComparison.Ordinal);
    }

    static string SanitizeSegment(string value)
    {
        var sb = new StringBuilder(Math.Min(value.Length, 48));
        foreach (char c in value)
        {
            if (sb.Length >= 48) break;
            if (char.IsControl(c) || c is '/' or '\\') continue;
            sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "item";
    }

    static string FormatTypeName(ushort typeTag) => typeTag switch
    {
        0x0002 => "Byte",
        0x0003 => "UInt16",
        0x0005 => "Int32",
        0x0006 => "UInt32",
        0x0007 => "Int64",
        0x0008 => "UInt64",
        0x0009 => "Float32",
        0x000B => "Bool",
        _ => "Scalar",
    };

    static (string Normalized, byte[] Bytes) EncodeScalar(string input, ushort typeTag)
    {
        string trimmed = input.Trim();
        switch (typeTag)
        {
            case 0x0002:
                if (!byte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte u8))
                    throw new InvalidDataException("请输入 0–255 之间的整数。");
                return (u8.ToString(CultureInfo.InvariantCulture), [u8]);
            case 0x000B:
                bool b;
                if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) || trimmed == "1") b = true;
                else if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase) || trimmed == "0") b = false;
                else throw new InvalidDataException("布尔字段请输入 true/false 或 1/0。");
                return (b ? "true" : "false", [b ? (byte)1 : (byte)0]);
            case 0x0003:
                if (!ushort.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort u16))
                    throw new InvalidDataException("请输入 0–65535 之间的无符号整数。");
                var b16 = new byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(b16, u16);
                return (u16.ToString(CultureInfo.InvariantCulture), b16);
            case 0x0005:
                if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i32))
                    throw new InvalidDataException("请输入有效的 32 位整数。");
                var bi32 = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(bi32, i32);
                return (i32.ToString(CultureInfo.InvariantCulture), bi32);
            case 0x0006:
                if (!uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint u32))
                    throw new InvalidDataException("请输入有效的 32 位无符号整数。");
                var bu32 = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(bu32, u32);
                return (u32.ToString(CultureInfo.InvariantCulture), bu32);
            case 0x0007:
                if (!long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i64))
                    throw new InvalidDataException("请输入有效的 64 位整数。");
                var bi64 = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(bi64, i64);
                return (i64.ToString(CultureInfo.InvariantCulture), bi64);
            case 0x0008:
                if (!ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong u64))
                    throw new InvalidDataException("请输入有效的 64 位无符号整数。");
                var bu64 = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(bu64, u64);
                return (u64.ToString(CultureInfo.InvariantCulture), bu64);
            case 0x0009:
                if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float f32) || !float.IsFinite(f32))
                    throw new InvalidDataException("请输入有效的有限浮点数。");
                var bf32 = new byte[4];
                BinaryPrimitives.WriteSingleLittleEndian(bf32, f32);
                return (f32.ToString("G9", CultureInfo.InvariantCulture), bf32);
            default:
                throw new InvalidDataException("不支持该 SGD 标量类型编码。");
        }
    }

    static bool TryReadChunk64(byte[] bytes, int offset, ReadOnlySpan<byte> expectedTag,
        out int bodyOffset, out int bodyLength, out ulong hash64)
    {
        bodyOffset = 0;
        bodyLength = 0;
        hash64 = 0;
        if (offset < 0 || offset + 20 > bytes.Length) return false;
        if (!bytes.AsSpan(offset, 4).SequenceEqual(expectedTag)) return false;
        uint ver = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
        if (ver != 2) return false;
        hash64 = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset + 8, 8));
        uint sz = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 16, 4));
        if (sz == 0 || (long)offset + 20 + sz > bytes.Length) return false;
        bodyOffset = offset + 20;
        bodyLength = (int)sz;
        return true;
    }

    static int IndexOfFourCc(byte[] bytes, int start, byte a, byte b, byte c, byte d)
    {
        for (int i = start; i <= bytes.Length - 4; i++)
        {
            if (bytes[i] == a && bytes[i + 1] == b && bytes[i + 2] == c && bytes[i + 3] == d)
                return i;
        }
        return -1;
    }

    internal static ulong ComputeCrc64Jones(ReadOnlySpan<byte> data)
    {
        ulong crc = ulong.MaxValue;
        for (int i = 0; i < data.Length; i++)
            crc = Crc64Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc ^ ulong.MaxValue;
    }

    static ulong[] BuildCrc64Table()
    {
        var table = new ulong[256];
        for (ulong i = 0; i < 256; i++)
        {
            ulong c = i;
            for (int bit = 0; bit < 8; bit++)
                c = (c & 1) != 0 ? (c >> 1) ^ Crc64JonesPoly : c >> 1;
            table[i] = c;
        }
        return table;
    }
}
