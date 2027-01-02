using System.Globalization;
using System.Text;
using System.Xml;

namespace CheatL.Core.SaveFiles;

internal static partial class XmlSaveReader
{
    const int MaxDepth = 64;
    const int MaxNodes = 200_000;
    const string AppleDoctype = """<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">""";

    sealed record Attribute(string Name, string Value, int Start, int End);
    sealed class Element(string name, string ns, int start, bool empty)
    {
        internal readonly string Name = name, Namespace = ns;
        internal readonly int NameStart = start;
        internal readonly bool Empty = empty;
        internal readonly List<Element> Children = [];
        internal readonly List<Attribute> Attributes = [];
        internal readonly StringBuilder Text = new();
        internal int ContentStart, ContentEnd;
        internal bool MixedMarkup;
    }

    internal static SaveFormat? Identify(byte[] bytes, string extension)
    {
        if (extension == ".plist") return SaveFormat.Plist;
        if (extension == ".xml") return SaveFormat.Xml;
        var input = bytes.AsSpan();
        if (input.StartsWith(SaveFormatDetector.Utf8Bom)) input = input[3..];
        if (input is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..]) input = input[2..];
        if (input is [0, (byte)'<', ..] or [(byte)'<', 0, ..]) return SaveFormat.Xml;
        int i = 0;
        while (i < input.Length && input[i] is (9 or 10 or 13 or 32)) i++;
        return i < input.Length && input[i] == '<' ? SaveFormat.Xml : null;
    }

    internal static SaveLayout Read(byte[] bytes, SaveFormat expected)
    {
        if (bytes.AsSpan().StartsWith("bplist00"u8))
            throw Invalid("二进制 Apple Plist 未支持。");
        var (encoding, bom) = ReadEncoding(bytes);
        string raw = encoding.GetString(bytes, bom, bytes.Length - bom);
        string validation = MaskAppleDoctype(raw, out bool appleDoctype);
        Element root;
        try { root = ReadRoot(raw, validation, encoding); }
        catch (XmlException) { throw Invalid("XML 结构、编码声明或实体不受支持，禁止使用 DTD 与外部实体。"); }
        bool plist = root is { Name: "plist", Namespace.Length: 0 };
        if ((appleDoctype || expected == SaveFormat.Plist) && !plist)
            throw Invalid("Apple Plist 根节点无效。");

        var tree = new SaveTree(plist ? SaveFormat.Plist : SaveFormat.Xml, bytes);
        // UTF-16 offsets are fixed. UTF-8 needs a single map because tree projection can visit
        // children and attributes in an order different from the XML token stream.
        int[]? offsets = encoding.CodePage == 65001 ? Utf8Offsets(raw, bom) : null;
        int ByteIndex(int index) => offsets == null ? bom + index * 2 : offsets[index];
        var preferences = new Preferences(tree,bytes,raw,encoding,ByteIndex);
        if (root.Name is "unity_prefs" or "PlayerPrefs") return preferences.Linux(root);
        SaveFieldNode Scalar(string path, string key, Element element, string? forcedType = null)
        {
            string value = element.Text.ToString();
            if (forcedType is "String" && LooksJson(value))
                return preferences.Json(element, path, key, value);
            if (forcedType == null && !plist && element.Name is "json" or "JSON" or "pref" or "data" or "value"
                && LooksJson(value))
            {
                try { return preferences.Json(element, path, key, value); }
                catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException) { }
            }
            string type = forcedType ?? Classify(value) ?? "未支持";
            bool valid = type != "未支持" && IsSameType(value, type, forcedType != null);
            return Leaf(path, key, type, value, element.ContentStart, element.ContentEnd,
                valid && !element.Empty && !element.MixedMarkup, attribute: false, forcedType != null);
        }
        SaveFieldNode Leaf(string path, string key, string type, string value, int start, int end,
            bool editable, bool attribute, bool fixedType = false)
        {
            editable &= value.Length <= SaveFormatDetector.MaximumTargetLength;
            int first = ByteIndex(start), size = ByteIndex(end)-first;
            return tree.Leaf(path, key, type, value, editable ? target =>
            {
                if (target == value) return (value, bytes.AsSpan(first,size).ToArray());
                if (attribute && type is "Float64" or "Int64")
                {
                    // Keep the original value's padding. Keep numeric character references
                    // in the same radix when the complete scalar used that convention.
                    int left=value.Length-value.TrimStart().Length;
                    string tail=value[value.TrimEnd().Length..];
                    target=value[..left]+target.Trim()+tail;
                }
                if (!IsSameType(target, type, fixedType) || target.Any(char.IsControl))
                    throw Invalid("目标须为同类型的单行 XML 标量。");
                if (attribute && type is "Float64" or "Int64" && EntityRadix(raw.AsSpan(start,end-start)) is int radix)
                {
                    string escaped=string.Concat(target.Select(c=>radix==16 ? $"&#x{(int)c:X};" : $"&#{(int)c};"));
                    return (target,encoding.GetBytes(escaped));
                }
                return (target, encoding.GetBytes(Escape(target, attribute)));
            } : null, first, size,
                editable ? "" : "空元素、混合标记、特殊类型或超长值只读。");
        }
        SaveFieldNode WalkXml(Element element, string path)
        {
            if (element.Attributes.Count == 0 && element.Children.Count == 0)
                return Scalar(path, element.Name, element);
            var children = new List<SaveFieldNode>();
            foreach (var a in element.Attributes)
            {
                string? type=Classify(a.Value);
                children.Add(Leaf(SaveTree.Path(path, "@" + a.Name), a.Name, type ?? "未支持",
                    a.Value, a.Start, a.End, type != null, attribute: true));
            }
            if (element.Children.Count == 0 && !element.Empty)
                children.Add(Scalar(SaveTree.Path(path, "#text"), element.Name, element));
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var child in element.Children)
            {
                names.TryGetValue(child.Name, out int seen);
                names[child.Name] = seen + 1;
                string part = seen == 0 ? child.Name : FormattableString.Invariant($"{child.Name}[{seen}]");
                children.Add(WalkXml(child, SaveTree.Path(path, part)));
            }
            return tree.Branch(path, element.Name, "XML 元素", children);
        }
        SaveFieldNode WalkPlist(Element element, string path, string key)
        {
            if (element.Namespace.Length != 0 || element.Attributes.Count != 0)
                throw Invalid("Plist 值包含非标准名称空间或属性。");
            if (element.Name is "dict" or "array")
            {
                if (element.Text.ToString().AsSpan().Trim().Length != 0)
                    throw Invalid("Plist 容器含非结构化文字。");
                var values = new List<SaveFieldNode>();
                if (element.Name == "array")
                {
                    foreach (var child in element.Children)
                    {
                        string index = values.Count.ToString(CultureInfo.InvariantCulture);
                        values.Add(WalkPlist(child, SaveTree.Path(path, index), index));
                    }
                }
                else
                {
                    var keys = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < element.Children.Count; i += 2)
                    {
                        var name = element.Children[i];
                        string entry = name.Text.ToString();
                        if (name is not { Name: "key", Namespace.Length: 0, Attributes.Count: 0, Children.Count: 0 }
                            || i + 1 == element.Children.Count || !keys.Add(entry))
                            throw Invalid("Plist 字典的键值未配对，存在重复键或无效键。");
                        values.Add(WalkPlist(element.Children[i + 1], SaveTree.Path(path, entry), entry));
                    }
                }
                return tree.Branch(path, key, element.Name == "dict" ? "字典" : "数组", values);
            }
            if (element.Children.Count != 0) throw Invalid("Plist 标量不能含子元素。");
            if (element.Name is "true" or "false")
            {
                if (element.Text.Length != 0) throw Invalid("Plist 布尔标签不能含文字。");
                int start = ByteIndex(element.NameStart);
                int end = element.NameStart + element.Name.Length;
                // For <true></true> replace both names in a single non-overlapping slice.
                bool pair = !element.Empty && !element.MixedMarkup && element.ContentEnd == element.ContentStart;
                string between = pair ? raw[end..(element.ContentEnd + 2)] : "";
                if (pair) end = element.ContentEnd + 2 + element.Name.Length;
                return tree.Leaf(path, key, "Boolean", element.Name, element.Empty || pair ? target =>
                {
                    if (target is not ("true" or "false")) throw Invalid("Plist 布尔目标须为 true 或 false。");
                    return (target, encoding.GetBytes(pair ? target + between + target : target));
                } : null, start, ByteIndex(end) - start,
                    element.Empty || pair ? "" : "含特殊标记的开关仅可查看。");
            }
            return element.Name switch
            {
                "string" => Scalar(path, key, element, "String"),
                "integer" => Scalar(path, key, element, "Int64"),
                "real" => Scalar(path, key, element, "Float64"),
                "date" or "data" => tree.Leaf(path, key, element.Name, element.Text.ToString(), reason: "Plist 日期与二进制数据只读。"),
                _ => throw Invalid("Plist 值类型不受支持。"),
            };
        }
        if (!plist) return tree.Finish([WalkXml(root, SaveTree.Path("", root.Name))]);
        if (root.Children.Count != 1 || root.Text.ToString().AsSpan().Trim().Length != 0
            || root.Attributes.Any(a => a.Name != "version" || a.Value != "1.0"))
            throw Invalid("Plist 根节点必须包含一个值，并使用可识别版本。");
        return preferences.Finish(tree.Finish([WalkPlist(root.Children[0], "/plist", "plist")]));
    }

    static Element ReadRoot(string raw, string validation, Encoding encoding)
    {
        using var input = new StringReader(validation);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = SaveFormatDetector.MaximumBytes,
            MaxCharactersFromEntities = 4096,
        });
        var lineStarts = new List<int> { 0 };
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\r' && i + 1 < raw.Length && raw[i + 1] == '\n') i++;
            if (raw[i] is '\r' or '\n') lineStarts.Add(i + 1);
        }
        int Location()
        {
            var line = (IXmlLineInfo)reader;
            int position = lineStarts[line.LineNumber - 1] + line.LinePosition - 1;
            if (!raw.AsSpan(position).StartsWith(reader.Name, StringComparison.Ordinal))
                throw Invalid("XML 记录位置与原始文字不匹配。");
            return position;
        }
        var active = new Stack<Element>();
        Element? root = null;
        int nodes = 0;
        while (reader.Read())
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.XmlDeclaration:
                    if (reader.GetAttribute("encoding") is { } declared && !MatchesEncoding(declared, encoding))
                        throw Invalid("XML 编码声明与字节编码不一致或不受支持。");
                    break;
                case XmlNodeType.Element:
                    nodes += 1 + reader.AttributeCount;
                    if (active.Count >= MaxDepth || nodes > MaxNodes) throw Invalid("XML 嵌套深度或节点数超限。");
                    var element = new Element(reader.Name, reader.NamespaceURI, Location(), reader.IsEmptyElement);
                    element.ContentStart = EndOpeningTag(raw, element.NameStart + element.Name.Length);
                    element.ContentEnd = element.ContentStart;
                    for (int attribute = 0; attribute < reader.AttributeCount; attribute++)
                    {
                        reader.MoveToAttribute(attribute);
                        if (reader.NamespaceURI is "http://www.w3.org/2000/xmlns/" or "http://www.w3.org/XML/1998/namespace") continue;
                        int equal = SkipWhitespace(raw, Location() + reader.Name.Length);
                        int quote = SkipWhitespace(raw, equal + 1);
                        if (raw[equal] != '=' || raw[quote] is not ('"' or '\''))
                            throw Invalid("XML 属性坐标不完整。");
                        int end = raw.IndexOf(raw[quote], quote + 1);
                        if (end < quote || end >= element.ContentStart)
                            throw Invalid("XML 属性坐标不完整。");
                        element.Attributes.Add(new(reader.Name, reader.Value, quote + 1, end));
                    }
                    reader.MoveToElement();
                    if (active.TryPeek(out var parent)) parent.Children.Add(element);
                    else root = element;
                    if (!element.Empty) active.Push(element);
                    break;
                case XmlNodeType.EndElement:
                    var ending = active.Pop();
                    ending.ContentEnd = Location() - 2;
                    if (ending.ContentEnd < ending.ContentStart || raw[ending.ContentEnd] != '<')
                        throw Invalid("XML 结束标签坐标异常。");
                    break;
                case XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
                    if (active.TryPeek(out var text)) text.Text.Append(reader.Value);
                    break;
                case XmlNodeType.CDATA or XmlNodeType.Comment or XmlNodeType.ProcessingInstruction:
                    if (active.TryPeek(out var mixed))
                    {
                        mixed.MixedMarkup = true;
                        if (reader.NodeType == XmlNodeType.CDATA) mixed.Text.Append(reader.Value);
                    }
                    break;
            }
        }
        return root ?? throw Invalid("XML 不含根元素。");
    }

    static int EndOpeningTag(string raw, int start)
    {
        for (int i = start; i < raw.Length; i++)
        {
            if (raw[i] == '>') return i + 1;
            if (raw[i] is '"' or '\'')
            {
                i = raw.IndexOf(raw[i], i + 1);
                if (i < 0) break;
            }
        }
        throw Invalid("XML 开始标签坐标异常。");
    }

    static string MaskAppleDoctype(string xml, out bool masked)
    {
        int position = SkipWhitespace(xml, 0);
        if (xml.AsSpan(position).StartsWith("<?xml ", StringComparison.Ordinal))
        {
            int end = xml.IndexOf("?>", position, StringComparison.Ordinal);
            if (end >= 0) position = SkipWhitespace(xml, end + 2);
        }
        masked = xml.AsSpan(position).StartsWith(AppleDoctype, StringComparison.Ordinal);
        // The fixed declaration has no internal subset. Leave its original bytes untouched,
        // and never present it to the DTD-disabled reader.
        return masked ? $"{xml[..position]}{new string(' ', AppleDoctype.Length)}{xml[(position + AppleDoctype.Length)..]}" : xml;
    }

    static int SkipWhitespace(string text, int index)
    {
        while (index < text.Length && text[index] is ' ' or '\t' or '\r' or '\n') index++;
        return index;
    }

    static (Encoding Encoding, int Bom) ReadEncoding(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0xFF, 0xFE, 0, 0, ..] or [0, 0, 0xFE, 0xFF, ..] => throw Invalid("XML 的 UTF-32 编码不受支持。"),
        [0xFF, 0xFE, ..] => (new UnicodeEncoding(false, false, true), 2),
        [0xFE, 0xFF, ..] => (new UnicodeEncoding(true, false, true), 2),
        [0xEF, 0xBB, 0xBF, ..] => (SaveFormatDetector.Utf8, 3),
        [0, (byte)'<', ..] => (new UnicodeEncoding(true, false, true), 0),
        [(byte)'<', 0, ..] => (new UnicodeEncoding(false, false, true), 0),
        _ => (SaveFormatDetector.Utf8, 0),
    };

    static bool MatchesEncoding(string label, Encoding encoding) => label.ToLowerInvariant() switch
    {
        "utf-8" => encoding.CodePage == 65001,
        "utf-16" => encoding.CodePage is 1200 or 1201,
        "utf-16le" => encoding.CodePage == 1200,
        "utf-16be" => encoding.CodePage == 1201,
        _ => false,
    };

    static int[] Utf8Offsets(string text, int bom)
    {
        var offsets = new int[text.Length + 1];
        int position = bom;
        for (int i = 0; i < text.Length; i++)
        {
            offsets[i] = position;
            char ch = text[i];
            if (char.IsHighSurrogate(ch))
            {
                offsets[++i] = position;
                position += 4;
            }
            else position += ch <= 0x7F ? 1 : ch <= 0x7FF ? 2 : 3;
        }
        offsets[^1] = position;
        return offsets;
    }

    static int? EntityRadix(ReadOnlySpan<char> raw)
    {
        if (raw.IsEmpty || !raw.StartsWith("&#")) return null;
        bool hex=raw.StartsWith("&#x");
        while (!raw.IsEmpty)
        {
            if (!raw.StartsWith("&#") || hex!=raw.StartsWith("&#x")) return null;
            int end=raw.IndexOf(';');
            if (end<0) return null;
            raw=raw[(end+1)..];
        }
        return hex ? 16 : 10;
    }

    static string Escape(string text, bool attribute)
    {
        try { _ = XmlConvert.VerifyXmlChars(text); }
        catch (XmlException) { throw Invalid("目标包含 XML 无法表达的字符。"); }
        string result = text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
        return attribute ? result.Replace("\"", "&quot;", StringComparison.Ordinal).Replace("'", "&apos;", StringComparison.Ordinal) : result;
    }

    static string? Classify(string value)
    {
        if (bool.TryParse(value, out _)) return "Boolean";
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return "Int64";
        if (value.IndexOfAny(['.', 'e', 'E']) >= 0 && Finite(value)) return "Float64";
        var token = value.AsSpan().Trim();
        if (!token.IsEmpty && token[0] is '+' or '-') token = token[1..];
        if (!token.IsEmpty && token.IndexOfAnyExceptInRange('0', '9') < 0) return null;
        return "String";
    }

    static bool IsSameType(string value, string type, bool fixedType) => fixedType ? type switch
    {
        "String" => true,
        "Float64" => Finite(value),
        _ => Classify(value) == type,
    } : Classify(value) == type;

    static bool Finite(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
        && double.IsFinite(number);

    static InvalidDataException Invalid(string detail) => new($"只读（{detail}）");
}
