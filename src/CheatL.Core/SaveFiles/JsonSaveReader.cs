using System.Globalization;
using System.Text.Json;

namespace CheatL.Core.SaveFiles;

internal static class JsonSaveReader
{
    static readonly JsonReaderOptions Options = new() { MaxDepth = 32 };

    internal static SaveLayout Read(byte[] bytes, SaveFormat format = SaveFormat.Json, Func<byte[], byte[]>? wrap = null)
    {
        _ = SaveFormatDetector.Utf8.GetCharCount(bytes);
        var tree = new SaveTree(format, bytes);
        int start = bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
        var result = tree.Finish(ReadRoot(bytes.AsSpan(start), tree, "", start), wrap: wrap);
        while (start < bytes.Length && bytes[start] is 9 or 10 or 13 or 32) start++;
        if (format == SaveFormat.Json && bytes[start] == '{' && result.Fields.Any(IsTypedEnvelope))
        {
            // A typed envelope must never fall back to editable untyped fields.
            try { return Es3SaveReader.Project(result); }
            catch (InvalidDataException e) { return SaveLayout.ReadOnly(SaveFormat.EasySave3,e.Message); }
        }
        return result;
    }

    // A type annotation alone is common in ordinary JSON. An ES3 key must wrap a value.
    static bool IsTypedEnvelope(SaveFieldNode field) => field.ValueType == "Object"
        && field.Children.Any(c => c.DisplayKey == "__type") && field.Children.Any(c => c.DisplayKey == "value");

    internal static SaveLayout ReadLines(byte[] bytes, SaveFormat format = SaveFormat.GodotText)
    {
        _ = SaveFormatDetector.Utf8.GetCharCount(bytes);
        if (bytes.Length > SaveFormatDetector.MaximumBytes) throw new InvalidDataException("JSON 行文件超出限制。");
        var tree = new SaveTree(format, bytes);
        var fields = new List<SaveFieldNode>();
        int start = bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
        int lineNumber = 0;
        while (start < bytes.Length)
        {
            int length = bytes.AsSpan(start).IndexOfAny((byte)'\r', (byte)'\n');
            if (length < 0) length = bytes.Length - start;
            if (format == SaveFormat.JsonLines && (lineNumber >= SaveTree.LargeNodeLimit ||
                length > 1024 * 1024 || start+length < bytes.Length && bytes[start+length] == '\r' &&
                (start+length+1 >= bytes.Length || bytes[start+length+1] != '\n')))
                throw new InvalidDataException("JSON 行数、单行长度或换行符不受支持。");
            var line = bytes.AsSpan(start, length);
            if (!IsBlank(line))
            {
                string key = lineNumber.ToString(CultureInfo.InvariantCulture);
                string path = SaveTree.Path("", key);
                var children = ReadRoot(line, tree, path, start, objectOnly: true);
                if (children.Any(IsTypedEnvelope))
                    throw new InvalidDataException("JSON 行内的 ES3 类型包装只读。");
                fields.Add(tree.Branch(path, key, "JSON 对象", children));
            }
            start += length;
            if (start < bytes.Length && bytes[start] == '\r') start++;
            if (start < bytes.Length && bytes[start] == '\n') start++;
            lineNumber++;
        }
        if (fields.Count == 0) throw new InvalidDataException("存档未包含可识别的 JSON 行。");
        return tree.Finish(fields);
    }

    static bool IsBlank(ReadOnlySpan<byte> line)
    {
        foreach (byte value in line)
            if (value is not ((byte)' ' or (byte)'\t')) return false;
        return true;
    }

    static List<SaveFieldNode> ReadRoot(ReadOnlySpan<byte> bytes, SaveTree tree, string path, int offset, bool objectOnly = false)
    {
        var reader = new Utf8JsonReader(bytes, Options);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject
            && (objectOnly || reader.TokenType != JsonTokenType.StartArray))
            throw new InvalidDataException("JSON 存档根必须为对象或数组。");
        var fields = ReadChildren(ref reader, bytes, tree, path, offset);
        if (reader.Read()) throw new InvalidDataException("JSON 存档包含多余数据。");
        return fields;
    }

    static List<SaveFieldNode> ReadChildren(ref Utf8JsonReader reader, ReadOnlySpan<byte> bytes, SaveTree tree,
        string path, int offset)
    {
        bool isObject = reader.TokenType == JsonTokenType.StartObject;
        var end = isObject ? JsonTokenType.EndObject : JsonTokenType.EndArray;
        HashSet<string>? seen = isObject ? new(StringComparer.Ordinal) : null;
        var children = new List<SaveFieldNode>();
        while (reader.Read() && reader.TokenType != end)
        {
            string key = isObject ? reader.GetString()! : children.Count.ToString(CultureInfo.InvariantCulture);
            if (isObject && (!seen!.Add(key) || !reader.Read()))
                throw new InvalidDataException("JSON 存档包含重复键或不完整属性。");
            string childPath = SaveTree.Path(path, key);
            var token = reader.TokenType;
            if (token is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                var nested = ReadChildren(ref reader, bytes, tree, childPath, offset);
                children.Add(tree.Branch(childPath, key, token == JsonTokenType.StartObject ? "Object" : "Array", nested));
                continue;
            }

            if (token == JsonTokenType.String) _ = reader.GetString();
            int start = checked((int)reader.TokenStartIndex);
            int length = checked((int)reader.BytesConsumed - start);
            string value = SaveFormatDetector.Utf8.GetString(bytes.Slice(start, length));
            string type = ScalarType(token);
            bool editable = token != JsonTokenType.Null && value.Length <= SaveFormatDetector.MaximumTargetLength
                && (token != JsonTokenType.Number || reader.TryGetDouble(out double number) && double.IsFinite(number)
                    && (number != 0 || !SaveTree.NonzeroMantissa(value)));
            Func<string, (string, byte[])>? encode = editable ? target => Encode(target, type) : null;
            children.Add(tree.Leaf(childPath, key, type, value, encode, start + offset, length,
                editable ? "" : "空值、超长值或不可表示的数字只读。"));
        }
        if (reader.TokenType != end) throw new InvalidDataException("JSON 存档未完整结束。");
        return children;
    }

    static string ScalarType(JsonTokenType token) => token switch
    {
        JsonTokenType.Number => "Number",
        JsonTokenType.String => "String",
        JsonTokenType.True or JsonTokenType.False => "Boolean",
        JsonTokenType.Null => "Null",
        _ => throw new InvalidDataException("JSON 存档包含非标量数据。")
    };

    static (string, byte[]) Encode(string target, string type)
    {
        // A property edit replaces a single original token. Even the original whitespace stays in place.
        string value = target.Trim();
        byte[] bytes = SaveFormatDetector.Utf8.GetBytes(value);
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 2 });
            if (!reader.Read() || ScalarType(reader.TokenType) != type
                || type == "Number" && (!reader.TryGetDouble(out double number) || !double.IsFinite(number)
                    || number == 0 && SaveTree.NonzeroMantissa(value)))
                throw InvalidTarget();
            if (type == "String") _ = reader.GetString();
            if (reader.Read()) throw InvalidTarget();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw InvalidTarget();
        }
        return (value, bytes);
    }

    static InvalidDataException InvalidTarget() =>
        new("目标须为同类 JSON 标量。输入字符串时保留 JSON 双引号。");

    internal static bool TryDecodeBase64(byte[] bytes, int start, out byte[] decoded, out int end)
    {
        if (!TryDecodeBase64Raw(bytes, start, out byte[] raw, out end, out _))
        {
            decoded = [];
            return false;
        }
        int offset = raw.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
        while (offset < raw.Length && raw[offset] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') offset++;
        if (offset >= raw.Length || raw[offset] is not ((byte)'{' or (byte)'['))
        {
            decoded = [];
            return false;
        }
        decoded = raw;
        return true;
    }

    internal static bool TryDecodeBase64Raw(byte[] bytes, int start, out byte[] decoded, out int end, out bool hadLineBreaks)
    {
        decoded = [];
        hadLineBreaks = false;
        end = bytes.Length;
        while (end > start && bytes[end - 1] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') end--;
        int rawLen = end - start;
        if (rawLen < 4) return false;

        // Fast zero-allocation character validation pass before allocating compact buffer
        var span = bytes.AsSpan(start, rawLen);
        int compactLen = 0;
        foreach (byte value in span)
        {
            if (value is (byte)'\r' or (byte)'\n')
            {
                hadLineBreaks = true;
                continue;
            }
            if (value is not (>= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z'
                or >= (byte)'0' and <= (byte)'9' or (byte)'+' or (byte)'/' or (byte)'='))
                return false;
            compactLen++;
        }
        if (compactLen < 4 || compactLen % 4 != 0) return false;

        byte[] clean;
        if (hadLineBreaks)
        {
            clean = new byte[compactLen];
            int w = 0;
            foreach (byte value in span)
            {
                if (value is not ((byte)'\r' or (byte)'\n'))
                    clean[w++] = value;
            }
        }
        else
        {
            clean = span.ToArray();
        }
        var result = new byte[clean.Length / 4 * 3];
        if (System.Buffers.Text.Base64.DecodeFromUtf8(clean, result, out int consumed, out int written)
            != System.Buffers.OperationStatus.Done || consumed != clean.Length || written == 0)
            return false;
        decoded = result.AsSpan(0, written).ToArray();
        return true;
    }
}
