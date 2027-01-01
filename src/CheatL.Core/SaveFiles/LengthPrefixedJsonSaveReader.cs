using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CheatL.Core.SaveFiles;

/// <summary>
/// Cross-game generic reader/rewriter for binary streams (plain or compressed, e.g. .NET BinaryWriter + GZip)
/// with embedded BinaryWriter strings or a complete sequence of fixed-width prefixed UTF-8 objects.
/// Untouched binary regions (headers, version tags, embedded PNG previews) are preserved byte-for-byte on save.
/// </summary>
internal static class LengthPrefixedJsonSaveReader
{
    const int MaxPrimitiveArrayExpand = 128;
    const int MaxChunks = 64;
    const int MaxNodeDepth = 32;

    static readonly JsonSerializerOptions Literal = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    enum Prefix { BinaryWriter, Little, Big }
    readonly record struct JsonChunk(int Index, int PrefixOffset, int PrefixLength, int JsonOffset, int JsonLength,
        Prefix Codec, int BomLength);

    internal static SaveLayout? TryRead(byte[] bytes)
    {
        if (bytes.Length < 4 || bytes.Length > 16 * 1024 * 1024 || bytes is [0x50,0x4B,0x03,0x04,..] or [31,139,..]
            || SqliteSaveReader.HasMagic(bytes)) return null;
        // Whitespace (including 0x20 before a 32-byte object) is also a possible
        // one-byte length. Never rewrite a whole, independently valid text document as binary.
        if (bytes[0] is 9 or 10 or 13 or 32 && StartsObject(bytes) && IsValidSingleJsonObject(bytes)) return null;
        try { return Read(bytes); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException
            or OverflowException or InvalidOperationException)
        {
            return SaveLayout.ReadOnly(SaveFormat.StructuredBinary, "文件中的数据段不完整、超过 64 段或格式不一致，只能查看。");
        }
    }

    static SaveLayout? Read(byte[] bytes)
    {
        var chunks = FindChunks(bytes);
        if (chunks.Count == 0) return null;
        if (chunks.Count == 1 && chunks[0] is { Codec: Prefix.BinaryWriter, JsonLength: <128 } only
            && (only.PrefixOffset != 0 || only.JsonOffset + only.JsonLength != bytes.Length)) return null;

        var tree = new SaveTree(SaveFormat.StructuredBinary, bytes);
        var rootNodes = new List<SaveFieldNode>(chunks.Count);
        foreach (var chunk in chunks)
        {
            string chunkKey = chunks.Count == 1 ? "json" : $"chunk_{chunk.Index}";
            string chunkPath = "/" + chunkKey;
            var span = bytes.AsSpan(chunk.JsonOffset, chunk.JsonLength);
            var reader = new Utf8JsonReader(span, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
                MaxDepth = 64
            });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return null;
            var node = ReadValue(ref reader, span, chunk.JsonOffset, chunkPath, chunkKey, tree, depth: 0);
            if (node != null)
                rootNodes.Add(node);
        }

        if (rootNodes.Count == 0)
            return null;

        var layout = tree.Finish(rootNodes, chunks[0].Codec switch
        {
            Prefix.Little => "JSON · 32 LE", Prefix.Big => "JSON · 32 BE", _ => "BinaryWriter · JSON"
        });
        if (layout.Slots.Count == 0)
            return null;

        return layout with
        {
            Rewrite = edits => RewriteStream(bytes, chunks, edits)
        };
    }

    static bool StartsObject(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(SaveFormatDetector.Utf8Bom)) data = data[3..];
        while (!data.IsEmpty && data[0] is 9 or 10 or 13 or 32) data = data[1..];
        return !data.IsEmpty && data[0]=='{';
    }

    static bool Chunk(byte[] bytes, int start, int width, int length, Prefix kind, int index, out JsonChunk chunk)
    {
        chunk = default;
        int offset = start + width;
        if (length < 2 || length > bytes.Length - offset) return false;
        int bom = bytes.AsSpan(offset,length).StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
        var body = bytes.AsSpan(offset+bom, length-bom);
        if (!IsValidSingleJsonObject(body)) return false;
        chunk = new(index, start, width, offset+bom, length-bom, kind, bom);
        return true;
    }

    // Fixed widths have no magic. Only accept one byte order consuming the entire file.
    // A one-byte suffix of a big endian length is not a second, rooted BinaryWriter stream.
    static List<JsonChunk>? Series(byte[] bytes, Prefix kind)
    {
        var chunks = new List<JsonChunk>();
        for (int at=0; at<bytes.Length;)
        {
            if (chunks.Count >= MaxChunks) return null;
            int width=4, length=0;
            if (kind == Prefix.BinaryWriter)
            {
                width=1;
                while (width<=4 && at+width<=bytes.Length && !TryDecodeCanonical7Bit(bytes,at,width,out length)) width++;
                if (width>4 || at+width>bytes.Length) return null;
            }
            else
            {
                if (bytes.Length-at < 4) return null;
                length = kind == Prefix.Little ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at))
                    : BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));
            }
            if (!Chunk(bytes, at, width, length, kind, chunks.Count, out var item)) return null;
            chunks.Add(item);
            at=item.JsonOffset+item.JsonLength;
        }
        return chunks;
    }

    static List<JsonChunk> FindChunks(byte[] bytes)
    {
        bool anchored=false;
        for (int width=1; width<=4; width++)
        {
            if (!TryDecodeCanonical7Bit(bytes,0,width,out _)) continue;
            anchored=StartsObject(bytes.AsSpan(width));
            break;
        }
        if (anchored && Series(bytes,Prefix.BinaryWriter) is { } legacy) return legacy;
        if ((bytes[0]==0 || bytes[3]==0) && StartsObject(bytes.AsSpan(4)))
        {
            var little=Series(bytes,Prefix.Little);
            var big=Series(bytes,Prefix.Big);
            if ((little==null)==(big==null)) throw new InvalidDataException();
            return (little ?? big)!;
        }
        if (anchored && bytes[0] is not (9 or 10 or 13 or 32 or 123 or 91)) throw new InvalidDataException();

        // Older BinaryWriter saves may surround JSON with version data and preview bytes.
        var chunks = new List<JsonChunk>();
        int minimum=0;
        long work=0;
        for (int pos=1;pos<bytes.Length;pos++)
        {
            if (bytes[pos]!='{') continue;
            int payload=pos>=3 && bytes.AsSpan(pos-3,3).SequenceEqual(SaveFormatDetector.Utf8Bom) ? pos-3 : pos;
            bool matched=false;
            for (int width=1; width<=4 && payload-width>=minimum; width++)
            {
                if (!TryDecodeCanonical7Bit(bytes,payload-width,width,out int length) ||
                    length<2 || length>bytes.Length-payload || bytes[payload+length-1]!='}') continue;
                if ((work+=length)>bytes.Length*4L) throw new InvalidDataException();
                if (!Chunk(bytes,payload-width,width,length,Prefix.BinaryWriter,chunks.Count,out var item)) continue;
                if (chunks.Count>=MaxChunks) throw new InvalidDataException();
                chunks.Add(item);
                minimum=payload+length;
                pos=minimum-1;
                matched=true;
                break;
            }
            if (!matched && chunks.Count>0 && payload-minimum is >=1 and <=4) throw new InvalidDataException();
        }
        return chunks;
    }

    static bool TryDecodeCanonical7Bit(byte[] bytes, int start, int len, out int value)
    {
        value = 0;
        int shift = 0;
        for (int i = 0; i < len; i++)
        {
            byte b = bytes[start + i];
            bool hasMore = (b & 0x80) != 0;
            if (i < len - 1 && !hasMore) return false;
            if (i == len - 1 && hasMore) return false;
            if (i == len - 1 && len > 1 && b == 0) return false; // non-canonical overlong
            if (shift >= 28) return false;
            value |= (b & 0x7F) << shift;
            shift += 7;
        }
        return value > 0 && Encoded7BitLength(value) == len;
    }

    static int Encoded7BitLength(int value)
    {
        uint v = (uint)value;
        int n = 1;
        while (v >= 0x80u) { v >>= 7; n++; }
        return n;
    }

    static void Write7BitInt(Stream output, int value)
    {
        uint v = (uint)value;
        while (v >= 0x80u)
        {
            output.WriteByte((byte)((v & 0x7Fu) | 0x80u));
            v >>= 7;
        }
        output.WriteByte((byte)v);
    }

    static bool IsValidSingleJsonObject(ReadOnlySpan<byte> slice)
    {
        try
        {
            var r = new Utf8JsonReader(slice, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
                MaxDepth = 64
            });
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject)
                return false;
            if (!r.TrySkip())
                return false;
            return !r.Read() && r.BytesConsumed == slice.Length;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    static SaveFieldNode? ReadValue(
        ref Utf8JsonReader reader, ReadOnlySpan<byte> chunkSpan, int chunkBaseOffset,
        string path, string key, SaveTree tree, int depth)
    {
        if (depth > MaxNodeDepth)
        {
            reader.Skip();
            return tree.Leaf(path, key, "Object", "(嵌套层级过深 · 只读)", reason: "只读（嵌套深度超过安全上限）。");
        }

        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
            {
                var children = new List<SaveFieldNode>();
                var names = new HashSet<string>(StringComparer.Ordinal);
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                        throw new InvalidDataException("JSON 对象属性名无效。");
                    string prop = reader.GetString() ?? "";
                    if (!names.Add(prop)) throw new InvalidDataException("重复字段。");
                    if (!reader.Read())
                        throw new InvalidDataException("JSON 属性值截断。");
                    string childPath = SaveTree.Path(path, prop);
                    var child = ReadValue(ref reader, chunkSpan, chunkBaseOffset, childPath, prop, tree, depth + 1);
                    if (child != null) children.Add(child);
                }
                return tree.Branch(path, key, "Object", children);
            }
            case JsonTokenType.StartArray:
            {
                // Peek whether this is a huge primitive array (e.g. map tiles / fog-of-war visibility grid)
                // so we don't exhaust node budgets on 20,000 non-gameplay map cells.
                if (TryCountLargePrimitiveArray(reader, out int primCount) && primCount > MaxPrimitiveArrayExpand)
                {
                    reader.Skip();
                    return tree.Leaf(path, key, "Array", $"[{primCount} 项基础数组 · 已折叠]", reason: "只读（超长地图/网格基础数组已自动折叠）。");
                }
                var children = new List<SaveFieldNode>();
                int idx = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    string idxKey = idx.ToString(CultureInfo.InvariantCulture);
                    string childPath = SaveTree.Path(path, idxKey);
                    var child = ReadValue(ref reader, chunkSpan, chunkBaseOffset, childPath, idxKey, tree, depth + 1);
                    if (child != null) children.Add(child);
                    idx++;
                }
                return tree.Branch(path, key, "Array", children);
            }
            case JsonTokenType.Number:
            {
                int start = (int)reader.TokenStartIndex;
                int len = (int)reader.BytesConsumed - start;
                string raw = Encoding.UTF8.GetString(chunkSpan.Slice(start, len));
                bool isFloat = raw.Contains('.') || raw.Contains('e') || raw.Contains('E');
                return tree.Leaf(path, key, isFloat ? "Float" : "Number", raw,
                    value => EncodeNumber(value, isFloat), chunkBaseOffset + start, len);
            }
            case JsonTokenType.True:
            case JsonTokenType.False:
            {
                int start = (int)reader.TokenStartIndex;
                int len = (int)reader.BytesConsumed - start;
                string raw = reader.TokenType == JsonTokenType.True ? "true" : "false";
                return tree.Leaf(path, key, "Boolean", raw, EncodeBool, chunkBaseOffset + start, len);
            }
            case JsonTokenType.String:
            {
                int start = (int)reader.TokenStartIndex;
                int len = (int)reader.BytesConsumed - start;
                string val = reader.GetString() ?? "";
                if (val.Length > SaveFormatDetector.MaximumTargetLength)
                    return tree.Leaf(path, key, "String", val[..120] + "...", reason: "只读（文本长度超出单字段上限）。");
                return tree.Leaf(path, key, "String", val, EncodeString, chunkBaseOffset + start, len);
            }
            case JsonTokenType.Null:
                return tree.Leaf(path, key, "Null", "null", reason: "只读（空值节点）。");
            default:
                reader.Skip();
                return null;
        }
    }

    static bool TryCountLargePrimitiveArray(Utf8JsonReader lookahead, out int count)
    {
        count = 0;
        while (lookahead.Read())
        {
            if (lookahead.TokenType == JsonTokenType.EndArray)
                return count > MaxPrimitiveArrayExpand;
            if (lookahead.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                return false;
            count++;
        }
        return false;
    }

    static (string, byte[]) EncodeNumber(string input, bool allowFloat)
    {
        string trimmed = input.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 64 || trimmed.Any(char.IsControl))
            throw new InvalidDataException("数值格式无效。");
        if (!allowFloat && long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv))
        {
            string norm = iv.ToString(CultureInfo.InvariantCulture);
            return (norm, Encoding.UTF8.GetBytes(norm));
        }
        if (allowFloat && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) && double.IsFinite(dv))
        {
            string norm = allowFloat && !trimmed.Contains('.') && !trimmed.Contains('e') && !trimmed.Contains('E')
                ? dv.ToString("0.0", CultureInfo.InvariantCulture)
                : dv.ToString("G17", CultureInfo.InvariantCulture);
            return (norm, Encoding.UTF8.GetBytes(norm));
        }
        throw new InvalidDataException("请输入有效数字。");
    }

    static (string, byte[]) EncodeBool(string input)
    {
        string trimmed = input.Trim().ToLowerInvariant();
        if (trimmed is "true" or "1") return ("true", "true"u8.ToArray());
        if (trimmed is "false" or "0") return ("false", "false"u8.ToArray());
        throw new InvalidDataException("布尔值仅支持 true 或 false。");
    }

    static (string, byte[]) EncodeString(string input)
    {
        if (input.Length > SaveFormatDetector.MaximumTargetLength)
            throw new InvalidDataException("文本长度超出安全范围。");
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(input, Literal);
        return (input, jsonBytes);
    }

    static byte[] RewriteStream(byte[] original, IReadOnlyList<JsonChunk> chunks, IReadOnlyList<SaveEdit> edits)
    {
        var byChunk = new Dictionary<int, List<SaveEdit>>();
        foreach (var edit in edits)
        {
            int owner = -1;
            foreach (var chunk in chunks)
            {
                if (edit.Offset >= chunk.JsonOffset && edit.Offset + edit.Length <= chunk.JsonOffset + chunk.JsonLength)
                {
                    owner = chunk.Index;
                    break;
                }
            }
            if (owner < 0)
                throw new InvalidDataException("待修改字段不在已知 JSON 块范围内。");
            if (!byChunk.TryGetValue(owner, out var list))
            {
                list = [];
                byChunk[owner] = list;
            }
            list.Add(edit);
        }

        using var output = new MemoryStream(original.Length + 256);
        int cursor = 0;
        foreach (var chunk in chunks)
        {
            if (chunk.PrefixOffset > cursor)
                output.Write(original, cursor, chunk.PrefixOffset - cursor);

            if (!byChunk.TryGetValue(chunk.Index, out var chunkEdits) || chunkEdits.Count == 0)
            {
                output.Write(original, chunk.PrefixOffset, chunk.PrefixLength + chunk.BomLength + chunk.JsonLength);
            }
            else
            {
                using var patched = new MemoryStream(chunk.JsonLength + 64);
                int cPos = chunk.JsonOffset;
                foreach (var edit in chunkEdits.OrderBy(e => e.Offset))
                {
                    if (edit.Offset < cPos)
                        throw new InvalidDataException("修改槽位重叠，已取消写入。");
                    if (edit.Offset > cPos)
                        patched.Write(original, cPos, edit.Offset - cPos);
                    patched.Write(edit.Replacement, 0, edit.Replacement.Length);
                    cPos = edit.Offset + edit.Length;
                }
                int chunkEnd = chunk.JsonOffset + chunk.JsonLength;
                if (cPos < chunkEnd)
                    patched.Write(original, cPos, chunkEnd - cPos);
                byte[] newJson = patched.ToArray();
                if (!IsValidSingleJsonObject(newJson))
                    throw new InvalidDataException("改写后的嵌入式 JSON 结构校验失败，已取消写入。");
                int length = checked(newJson.Length+chunk.BomLength);
                if (chunk.Codec == Prefix.BinaryWriter) Write7BitInt(output,length);
                else
                {
                    byte[] header = new byte[4];
                    if (chunk.Codec==Prefix.Big) BinaryPrimitives.WriteInt32BigEndian(header,length);
                    else BinaryPrimitives.WriteInt32LittleEndian(header,length);
                    output.Write(header);
                }
                if (chunk.BomLength!=0) output.Write(SaveFormatDetector.Utf8Bom);
                output.Write(newJson, 0, newJson.Length);
            }
            cursor = chunk.JsonOffset + chunk.JsonLength;
        }
        if (cursor < original.Length)
            output.Write(original, cursor, original.Length - cursor);
        return output.ToArray();
    }
}
