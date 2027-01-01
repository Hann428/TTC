using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CheatL.Core.SaveFiles;

// Unity's text serialization subset. Consume complete documents and edit scalar spans only.
// Directives, object identities, references, indentation and comments belong to the container.
internal sealed class UnityYamlSaveReader(byte[] bytes, bool plain = false)
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly Regex Header = new(@"^--- +!u!([0-9]+) +&(-?[0-9]+)(?: +stripped)?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static InvalidDataException Bad() => new("Unity YAML 的文档标识、缩进或标量不受支持，已停止写入。");
    readonly record struct Line(int Indent, int Start, string Text);
    readonly SaveTree tree = new(plain ? SaveFormat.Yaml : SaveFormat.UnityYaml, bytes);
    readonly List<Line> lines = [];
    string source = "";
    int[] offsets = [];
    int cursor;

    internal static bool HasSequence(ReadOnlySpan<byte> data)
    {
        foreach (var range in data.Split((byte)'\n'))
        {
            var line = data[range].TrimStart(" "u8);
            if (line.StartsWith("- "u8) || line.TrimEnd("\r "u8).SequenceEqual("-"u8) ||
                line.IndexOf(": ["u8) >= 0) return true;
        }
        return false;
    }

    internal static bool Matches(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(SaveFormatDetector.Utf8Bom)) data = data[3..];
        data = data.TrimStart(" \r\n\t"u8);
        while (data.StartsWith("#"u8))
        {
            int end = data.IndexOf((byte)'\n');
            if (end < 0) return false;
            data = data[(end+1)..].TrimStart(" \r\n\t"u8);
        }
        return data.StartsWith("--- !u!"u8) || data.StartsWith("%YAML"u8) ||
            data.StartsWith("%TAG !u!"u8);
    }

    internal SaveLayout Read()
    {
        if (bytes.Length is 0 or > SaveFormatDetector.MaximumBytes) throw Bad();
        int bom = bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
        source = SaveFormatDetector.Utf8.GetString(bytes, bom, bytes.Length - bom);
        if (source.Contains('\0')) throw Bad();
        offsets = new int[source.Length + 1];
        for (int i = 0, at = bom; i < source.Length;)
        {
            offsets[i] = at;
            int len = char.IsHighSurrogate(source[i]) ? 2 : 1;
            at += SaveFormatDetector.Utf8.GetByteCount(source.AsSpan(i, len));
            i += len;
        }
        offsets[^1] = bytes.Length;
        bool yaml = false, tag = false;
        var ids = new HashSet<long>();
        var documents = new List<SaveFieldNode>();
        string? identity = plain ? "" : null;
        void Finish()
        {
            if (identity == null) return;
            if (lines.Count == 0 || lines[0].Indent != 0) throw Bad();
            cursor = 0;
            if (plain)
            {
                if (Dash(lines[0].Text)) throw Bad();
                documents.AddRange(Block("",0,0));
                if (cursor != lines.Count) throw Bad();
                return;
            }
            string path = SaveTree.Path("", identity);
            var fields = Block(path, 0, 0);
            if (fields.Count != 1 || fields[0].ValueType != "Mapping" || cursor != lines.Count) throw Bad();
            documents.Add(tree.Branch(path, identity, "UnityDocument", fields));
            lines.Clear();
        }
        for (int start = 0; start < source.Length;)
        {
            int end = source.IndexOf('\n', start);
            if (end < 0) end = source.Length;
            var raw = source.AsSpan(start, end - start);
            if (raw.EndsWith("\r")) raw = raw[..^1];
            int at = start;
            start = end + 1;
            if (raw.Length > 131072 || raw.Contains('\r') || raw.Contains('\t')) throw Bad();
            int indent = raw.Length - raw.TrimStart(' ').Length;
            if (indent > 128) throw Bad();
            var text = raw[indent..].TrimEnd().ToString();
            if (text.Length == 0 || text.StartsWith('#')) continue;
            int comment = Separator(text, '#');
            if (comment >= 0) text = text[..comment].TrimEnd();
            if (text.StartsWith('%'))
            {
                if (identity != null || indent != 0) throw Bad();
                if (text == "%YAML 1.1" && !yaml && !tag) yaml = true;
                else if (text == "%TAG !u! tag:unity3d.com,2011:" && !tag) tag = true;
                else throw Bad();
                continue;
            }
            if (text.StartsWith("---", StringComparison.Ordinal))
            {
                var match = Header.Match(text);
                if (plain || indent != 0 || !match.Success || !uint.TryParse(match.Groups[1].Value, Inv, out uint classId) || classId == 0 ||
                    !long.TryParse(match.Groups[2].Value, Inv, out long id) || !ids.Add(id)) throw Bad();
                Finish();
                identity = "&" + id.ToString(Inv);
                continue;
            }
            if (identity == null || lines.Count >= SaveTree.MaximumNodes) throw Bad();
            lines.Add(new(indent, at + indent, text));
        }
        Finish();
        if (documents.Count == 0) throw Bad();
        return tree.Finish(documents, plain ? "YAML" : "Unity YAML");
    }

    static int Separator(string s, char needle, int start = 0)
    {
        char quote = '\0';
        for (int i = start; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0')
            {
                if (quote == '"' && c == '\\') { i++; continue; }
                if (c == quote)
                {
                    if (c == '\'' && i + 1 < s.Length && s[i+1] == '\'') { i++; continue; }
                    quote = '\0';
                }
            }
            else if (c is '"' or '\'' && (i == 0 || s[i-1] is ' ' or ':' or ',' or '{' or '[')) quote = c;
            else if (c == needle && (c != '#' || i == 0 || s[i-1] == ' ')) return i;
        }
        if (quote != '\0') throw Bad();
        return -1;
    }

    static bool Dash(string text) => text == "-" || text.StartsWith("- ", StringComparison.Ordinal);

    List<SaveFieldNode> Block(string parent, int indent, int depth)
    {
        if (depth > 32 || parent.Length > 768) throw Bad();
        bool sequence = Dash(lines[cursor].Text);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var children = new List<SaveFieldNode>();
        while (cursor < lines.Count && lines[cursor].Indent == indent && Dash(lines[cursor].Text) == sequence)
        {
            var line = lines[cursor++];
            string key;
            if (sequence)
            {
                key = children.Count.ToString(Inv);
                var value = line.Text[1..].TrimStart();
                int skip = line.Text.Length - value.Length;
                if (value.Length > 0 && value[0] is not ('{' or '[') && Separator(value, ':') >= 0)
                {
                    // Inline first key of a list item. The next mapping level owns this line.
                    lines[--cursor] = new(indent + skip, line.Start + skip, value);
                    string child = SaveTree.Path(parent, key);
                    children.Add(tree.Branch(child, key, "Mapping", Block(child, indent + skip, depth + 1)));
                    continue;
                }
                line = new(indent, line.Start + skip, value);
            }
            else line = Pair(line, names, out key);

            string path = SaveTree.Path(parent, key);
            if (line.Text.Length > 0)
                children.Add(Value(path, key, line,depth));
            else if (cursor < lines.Count && (lines[cursor].Indent > indent ||
                     !sequence && lines[cursor].Indent == indent && Dash(lines[cursor].Text)))
            {
                var next = lines[cursor];
                children.Add(tree.Branch(path, key, Dash(next.Text) ? "Sequence" : "Mapping",
                    Block(path, next.Indent, depth + 1)));
            }
            else children.Add(tree.Leaf(path, key, "Empty", "", reason:"空节点没有确定类型。"));
        }
        if (cursor < lines.Count && lines[cursor].Indent > indent) throw Bad();
        return children;
    }

    static Line Pair(Line line, HashSet<string> names, out string key)
    {
        int sep = Separator(line.Text, ':');
        if (sep <= 0 || sep+1 < line.Text.Length && line.Text[sep+1] != ' ') throw Bad();
        key = line.Text[..sep].TrimEnd();
        if (key.Length is 0 or > 256 || key[0] is '&' or '*' or '!' or '?' || key == "<<" ||
            key.Any(c => c is '[' or ']' or '{' or '}' or '"' or '\'' || char.IsControl(c)) || !names.Add(key))
            throw Bad();
        var value = line.Text[(sep+1)..].TrimStart();
        return new(line.Indent, line.Start + line.Text.Length - value.Length, value);
    }

    SaveFieldNode Value(string path, string key, Line line, int depth)
    {
        if (depth>32 || path.Length>768) throw Bad();
        string text = line.Text;
        if (text[0] is not ('{' or '[')) return Scalar(path, key, line);
        bool mapping = text[0] == '{';
        if (text[^1] != (mapping ? '}' : ']')) throw Bad();
        var children = new List<SaveFieldNode>();
        var parts = new List<(string Key, Line Value)>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (index,length) in InlineCollection.Parts(text,true))
        {
            var sub = new Line(0,line.Start+index,text.Substring(index,length));
            string label = parts.Count.ToString(Inv);
            if (mapping) sub = Pair(sub, names, out label);
            if (sub.Text.Length == 0) throw Bad();
            parts.Add((label, sub));
        }
        // Keep structural object links out of the editable slot table.
        bool reference = mapping && names.Contains("fileID");
        foreach (var (label, part) in parts)
        {
            string subPath = SaveTree.Path(path, label);
            if (reference)
            {
                if (!Plain(part.Text) || label == "fileID" && !long.TryParse(part.Text, Inv, out _)) throw Bad();
                children.Add(tree.Leaf(subPath, label, "Reference", part.Text, reason:"Unity 对象引用只读。"));
            }
            else children.Add(Value(subPath,label,part,depth+1));
        }
        return tree.Branch(path, key, mapping ? "Mapping" : "Sequence", children);
    }

    static bool Integer(string s)
    {
        if (!Int128.TryParse(s, NumberStyles.AllowLeadingSign, Inv, out _)) return false;
        int offset = s[0] is '-' or '+' ? 1 : 0;
        return s.Length == offset + 1 || s[offset] != '0';
    }
    static bool Number(string s) => double.TryParse(s, NumberStyles.Float, Inv, out var n) &&
        double.IsFinite(n) && (n != 0 || !SaveTree.NonzeroMantissa(s));
    static bool Boolean(string s) => s is "true" or "false" or "True" or "False" or "TRUE" or "FALSE";
    static bool Plain(string s) => s.Length > 0 && !s.Any(char.IsControl) &&
        !s.Contains(": ", StringComparison.Ordinal) && !s.Contains(" #", StringComparison.Ordinal) &&
        s[0] is not ('&' or '*' or '!' or '|' or '>' or '#' or '%' or '@' or '\u0060') &&
        s.IndexOfAny(['{','}','[',']',',','"']) < 0;

    SaveFieldNode Scalar(string path, string key, Line line)
    {
        var raw = line.Text;
        int offset = offsets[line.Start], size = offsets[line.Start + raw.Length] - offset;
        if (key == "fileID")
        {
            if (!long.TryParse(raw, Inv, out _)) throw Bad();
            return tree.Leaf(path, key, "Reference", raw, reason:"Unity 对象引用只读。");
        }
        bool quoted = raw[0] is '"' or '\'';
        string value = raw, kind;
        if (quoted)
        {
            if (raw.Length < 2 || raw[^1] != raw[0]) throw Bad();
            if (raw[0] == '"') value = JsonSerializer.Deserialize<string>(raw) ?? throw Bad();
            else
            {
                value = raw[1..^1].Replace("''", "'");
                if (value.Replace("'", "''") != raw[1..^1]) throw Bad();
            }
            kind = "String";
        }
        else
        {
            if (!Plain(raw)) throw Bad();
            if (Boolean(raw)) kind = "Boolean";
            else if (Integer(raw)) kind = "Integer";
            else if (raw.AsSpan().ContainsAny('.','e','E') && Number(raw)) kind = "Number";
            else if (char.IsDigit(raw[0]) || raw[0] is '-' or '+' or '.' ||
                raw.ToLowerInvariant() is "null" or "~" or "yes" or "no" or "on" or "off" or "true" or "false")
                return tree.Leaf(path, key, "Opaque", raw, reason:"保留原始标量表示。");
            else kind = "String";
        }
        if (value.Length > SaveFormatDetector.MaximumTargetLength || value.Any(char.IsControl))
            return tree.Leaf(path, key, kind, value, reason:"超长值或控制字符只读。");
        return tree.Leaf(path, key, kind, value, input =>
        {
            if (input == value) return (value, bytes.AsSpan(offset, size).ToArray());
            if (kind != "String" && (input.Length > 128 || input.Trim() != input)) throw Bad();
            if (kind == "Number" && Integer(input)) input += ".0";
            string encoded = kind switch
            {
                "Integer" when Integer(input) => input,
                "Number" when Number(input) => input,
                "Boolean" when Boolean(input) => input,
                "String" when raw[0] == '\'' => "'" + input.Replace("'", "''") + "'",
                "String" when raw[0] == '"' => JsonSerializer.Serialize(input),
                "String" when input.Trim() == input && Plain(input) => input,
                _ => throw Bad()
            };
            return (input, SaveFormatDetector.Utf8.GetBytes(encoded));
        }, offset, size);
    }
}
