// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

/// <summary>
/// Cross-game reader/writer for DSON binary-JSON save files (magic 0x01 0xB1 0x00 0x00: 64-byte header +
/// Meta1 parent/child hierarchy + Meta2 hashed key offsets + 4-byte-aligned scalar/string/nested-DSON data block).
/// Supports recursive parsing of length-prefixed embedded DSON blobs and safe fixed-width in-place edits
/// (Int32, Float32, Bool) without shifting table offsets.
/// </summary>
internal static class DsonSaveReader
{
    const uint Magic = 0x0000B101U; // bytes: 01 B1 00 00
    const int HeaderSize = 64;
    const int MaxMetaEntries = 65536;
    const int MaxNestingDepth = 6;

    readonly record struct Meta1Entry(int ParentIndex, int Meta2Index, int DirectChildren, int AllChildren);
    readonly record struct Meta2Entry(int Index, string Name, bool IsObject, int Meta1Index, int DataRelOffset, int ValueStartOffset, int ValueEndOffset);

    internal static bool Identify(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)) != Magic) return false;
        uint headerLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4));
        if (headerLen != HeaderSize) return false;

        uint meta1ByteLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0x10, 4));
        uint meta1Count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0x14, 4));
        uint meta1Offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0x18, 4));
        uint meta2Count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0x2C, 4));
        uint meta2Offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0x30, 4));
        uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0x38, 4));
        uint dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0x3C, 4));

        if (meta1Offset != HeaderSize || meta1Count > MaxMetaEntries || meta2Count == 0 || meta2Count > MaxMetaEntries)
            return false;
        if ((ulong)meta1Count * 16UL != meta1ByteLen) return false;
        if ((ulong)meta1Offset + meta1ByteLen > meta2Offset) return false;
        if ((ulong)meta2Offset + (ulong)meta2Count * 12UL > dataOffset) return false;
        if ((ulong)dataOffset + dataLen > (ulong)bytes.Length) return false;
        return true;
    }

    internal static SaveLayout Read(byte[] bytes)
    {
        if (!Identify(bytes))
            throw new InvalidDataException("文件头不符合 DSON 二进制 JSON 存档结构。");

        var tree = new SaveTree(SaveFormat.StructuredBinary, bytes);
        var roots = ParseBlock(bytes, baseOffset: 0, blockLength: bytes.Length, parentPath: "", tree, depth: 0);
        return tree.Finish(roots, className: "DSON");
    }

    static List<SaveFieldNode> ParseBlock(
        byte[] bytes,
        int baseOffset,
        int blockLength,
        string parentPath,
        SaveTree tree,
        int depth)
    {
        if (depth > MaxNestingDepth || blockLength < HeaderSize || baseOffset < 0 || baseOffset + blockLength > bytes.Length)
            return [];

        ReadOnlySpan<byte> span = bytes.AsSpan(baseOffset, blockLength);
        if (!Identify(span)) return [];

        int meta1Count = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x14, 4));
        int meta1Offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x18, 4));
        int meta2Count = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x2C, 4));
        int meta2Offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x30, 4));
        int dataLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x38, 4));
        int dataOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x3C, 4));

        var meta1 = new Meta1Entry[meta1Count];
        for (int i = 0; i < meta1Count; i++)
        {
            int o = meta1Offset + i * 16;
            meta1[i] = new Meta1Entry(
                BinaryPrimitives.ReadInt32LittleEndian(span.Slice(o, 4)),
                BinaryPrimitives.ReadInt32LittleEndian(span.Slice(o + 4, 4)),
                BinaryPrimitives.ReadInt32LittleEndian(span.Slice(o + 8, 4)),
                BinaryPrimitives.ReadInt32LittleEndian(span.Slice(o + 12, 4)));
        }

        // First pass: decode Meta2 offsets & names
        var rawMeta2 = new (string Name, bool IsObject, int Meta1Index, int RelOff, int NameLen)[meta2Count];
        for (int i = 0; i < meta2Count; i++)
        {
            int o = meta2Offset + i * 12;
            uint relOff = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(o + 4, 4));
            uint info = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(o + 8, 4));
            bool isObj = (info & 1U) != 0;
            int nameLen = (int)((info >> 2) & 0x1FFU);
            // Bit 31 (bit 20 after >> 11) is a DSON internal flag on some files; low 20 bits hold the Meta1 index.
            int m1Idx = (int)((info >> 11) & 0xFFFFFU);

            if ((ulong)relOff + (ulong)nameLen > (ulong)dataLen)
                throw new InvalidDataException("DSON 字段名偏移超出数据区边界。");

            string name = Encoding.UTF8.GetString(span.Slice(dataOffset + (int)relOff, nameLen)).TrimEnd('\0');
            if (name.Length == 0) name = $"field_{i}";
            rawMeta2[i] = (SanitizeKey(name), isObj, m1Idx, (int)relOff, nameLen);
        }

        var entries = new Meta2Entry[meta2Count];
        for (int i = 0; i < meta2Count; i++)
        {
            var r = rawMeta2[i];
            int valStart = dataOffset + r.RelOff + r.NameLen;
            int valEnd = i + 1 < meta2Count ? dataOffset + rawMeta2[i + 1].RelOff : dataOffset + dataLen;
            if (valEnd < valStart || valEnd > dataOffset + dataLen)
                valEnd = valStart;
            entries[i] = new Meta2Entry(i, r.Name, r.IsObject, r.Meta1Index, r.RelOff, valStart, valEnd);
        }

        // Reconstruct tree via Meta2 preorder traversal + Meta1 direct/total child counts.
        int cursor = 0;
        var roots = new List<SaveFieldNode>();
        var usedRootNames = new HashSet<string>(StringComparer.Ordinal);
        while (cursor < entries.Length)
        {
            var node = BuildNode(bytes, baseOffset, dataOffset, meta1, entries, ref cursor, parentPath, usedRootNames, tree, depth);
            if (node != null) roots.Add(node);
        }
        return roots;
    }

    static SaveFieldNode? BuildNode(
        byte[] bytes,
        int baseOffset,
        int dataOffset,
        Meta1Entry[] meta1,
        Meta2Entry[] entries,
        ref int cursor,
        string parentPath,
        HashSet<string> siblingNames,
        SaveTree tree,
        int depth)
    {
        var e = entries[cursor++];
        string uniqueKey = siblingNames.Add(e.Name) ? e.Name : $"{e.Name}_{e.Index}";
        string nodePath = SaveTree.Path(parentPath, uniqueKey);

        if (e.IsObject)
        {
            int directChildren = (e.Meta1Index >= 0 && e.Meta1Index < meta1.Length)
                ? meta1[e.Meta1Index].DirectChildren
                : 0;
            var children = new List<SaveFieldNode>(Math.Max(0, directChildren));
            var childNames = new HashSet<string>(StringComparer.Ordinal);
            for (int c = 0; c < directChildren && cursor < entries.Length; c++)
            {
                var child = BuildNode(bytes, baseOffset, dataOffset, meta1, entries, ref cursor, nodePath, childNames, tree, depth);
                if (child != null) children.Add(child);
            }
            return tree.Branch(nodePath, e.Name, "对象", children);
        }

        int rawLen = e.ValueEndOffset - e.ValueStartOffset;
        if (rawLen <= 0)
            return tree.Leaf(nodePath, e.Name, "Null", "", reason: "空字段");

        // 1-byte boolean / flag (unpadded right after key NUL)
        if (rawLen == 1)
        {
            int fileOff = baseOffset + e.ValueStartOffset;
            byte bv = bytes[fileOff];
            if (bv <= 1)
            {
                return tree.Leaf(
                    nodePath,
                    e.Name,
                    "Bool",
                    bv == 1 ? "true" : "false",
                    EncodeBool,
                    fileOff,
                    1);
            }
            return tree.Leaf(nodePath, e.Name, "Byte", bv.ToString(CultureInfo.InvariantCulture), EncodeByte, fileOff, 1);
        }

        // 4-byte aligned value region relative to dataOffset
        int relAfterKey = e.ValueStartOffset - dataOffset;
        int pad = (4 - (relAfterKey & 3)) & 3;
        int alignedStart = e.ValueStartOffset + pad;
        int alignedLen = e.ValueEndOffset - alignedStart;
        if (alignedLen <= 0)
            return tree.Leaf(nodePath, e.Name, "Bytes", $"{rawLen} B", reason: "非标准定长字段");

        int absAligned = baseOffset + alignedStart;
        ReadOnlySpan<byte> payload = bytes.AsSpan(absAligned, alignedLen);

        // Single 4-byte scalar: Int32 or Float32
        if (alignedLen == 4)
        {
            int i32 = BinaryPrimitives.ReadInt32LittleEndian(payload);
            float f32 = BinaryPrimitives.ReadSingleLittleEndian(payload);
            bool asFloat = ShouldDecodeAsFloat32(e.Name, i32, f32);
            if (asFloat)
            {
                string rawVal = f32.ToString("G9", CultureInfo.InvariantCulture);
                return tree.Leaf(nodePath, e.Name, "Float32", rawVal, EncodeFloat32, absAligned, 4);
            }
            return tree.Leaf(nodePath, e.Name, "Int32", i32.ToString(CultureInfo.InvariantCulture), EncodeInt32, absAligned, 4);
        }

        // Embedded length-prefixed DSON blob (e.g. roster hero_file_data.raw_data)
        if (alignedLen >= 4 + HeaderSize)
        {
            uint blobLen = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
            if (blobLen >= HeaderSize && blobLen <= (uint)(alignedLen - 4)
                && Identify(payload.Slice(4, (int)blobLen)))
            {
                var nested = ParseBlock(bytes, absAligned + 4, (int)blobLen, nodePath, tree, depth + 1);
                if (nested.Count > 0)
                    return tree.Branch(nodePath, e.Name, "内嵌 DSON", nested);
            }
        }

        // Length-prefixed UTF-8 string (u32 len including trailing NUL + bytes)
        if (alignedLen >= 5)
        {
            uint strLen = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
            if (strLen >= 1 && strLen <= (uint)(alignedLen - 4) && payload[4 + (int)strLen - 1] == 0)
            {
                string text = Encoding.UTF8.GetString(payload.Slice(4, (int)strLen - 1));
                if (!text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
                    return tree.Leaf(nodePath, e.Name, "String", text, reason: "定长模式暂不直接改写变长文本");
            }
        }

        // Fixed-width 8-byte Int32 pair / Double or small int32 array
        if (alignedLen == 8)
        {
            int first = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(0, 4));
            int second = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
            if (first == 1 && Math.Abs(second) < 10_000_000)
                return tree.Leaf(nodePath, e.Name, "Int32", second.ToString(CultureInfo.InvariantCulture), EncodeInt32, absAligned + 4, 4);
        }

        return tree.Leaf(nodePath, e.Name, "Array", $"[{alignedLen} B]", reason: "变长数组或复合载荷暂为只读");
    }

    static bool ShouldDecodeAsFloat32(string fieldName, int i32, float f32)
    {
        int absBits = i32 & 0x7FFFFFFF;
        // Standard IEEE-754 positive/negative normal floats in [~3e-5 .. ~5e8] always have raw int magnitude >= 0x38000000 (~9.4e8)
        if (absBits is >= 0x38000000 and <= 0x4E000000 && float.IsFinite(f32))
            return true;
        if (i32 == 0)
        {
            string low = fieldName.ToLowerInvariant();
            if (low.Contains("hp", StringComparison.Ordinal)
                || low.Contains("health", StringComparison.Ordinal)
                || low.Contains("stress", StringComparison.Ordinal)
                || low.Contains("torch", StringComparison.Ordinal)
                || low.Contains("light", StringComparison.Ordinal)
                || low.Contains("ratio", StringComparison.Ordinal)
                || low.Contains("percent", StringComparison.Ordinal)
                || low.Contains("chance", StringComparison.Ordinal)
                || low.Contains("rate", StringComparison.Ordinal)
                || low.Contains("elapsed", StringComparison.Ordinal)
                || low.Contains("mult", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    static string SanitizeKey(string key)
    {
        var sb = new StringBuilder(key.Length);
        foreach (char c in key)
            if (!char.IsControl(c)) sb.Append(c);
        return sb.Length > 0 ? sb.ToString() : "field";
    }

    static (string, byte[]) EncodeInt32(string text)
    {
        if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            throw new InvalidDataException("请输入有效 32 位整数。");
        byte[] buf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, v);
        return (v.ToString(CultureInfo.InvariantCulture), buf);
    }

    static (string, byte[]) EncodeFloat32(string text)
    {
        string trimmed = text.Trim();
        if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) || !float.IsFinite(v))
            throw new InvalidDataException("请输入有效浮点数。");
        if (v == 0f && SaveTree.NonzeroMantissa(trimmed))
            throw new InvalidDataException("数值精度超出单精度浮点表示范围。");
        byte[] buf = new byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, v);
        return (v.ToString("G9", CultureInfo.InvariantCulture), buf);
    }

    static (string, byte[]) EncodeBool(string text)
    {
        string t = text.Trim();
        if (t.Equals("true", StringComparison.OrdinalIgnoreCase) || t == "1") return ("true", [1]);
        if (t.Equals("false", StringComparison.OrdinalIgnoreCase) || t == "0") return ("false", [0]);
        throw new InvalidDataException("请输入 true/false 或 1/0。");
    }

    static (string, byte[]) EncodeByte(string text)
    {
        if (!byte.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte v))
            throw new InvalidDataException("请输入 0–255 之间的整数。");
        return (v.ToString(CultureInfo.InvariantCulture), [v]);
    }
}
