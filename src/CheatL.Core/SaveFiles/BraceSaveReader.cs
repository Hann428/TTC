using System.Globalization;

namespace CheatL.Core.SaveFiles;

// Offsets refer to the original UTF-8 bytes, including BOM and CRLF. Only the
// interior of a scalar token is replaced, never surrounding quotes or trivia.
internal sealed class BraceSaveReader(byte[] bytes, bool clausewitz)
{
    readonly SaveTree tree = new(clausewitz ? SaveFormat.Clausewitz : SaveFormat.KeyValues, bytes);
    int pos, count, groups;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    readonly record struct Token(string Text, int Offset, int Length, bool Quoted);

    internal static SaveLayout? Detect(byte[] data, string name)
    {
        string ext = Path.GetExtension(name).ToLowerInvariant();
        bool kv = ext is ".vdf" or ".kv" or ".kv1";
        bool paradox = name.Equals("gamestate", StringComparison.OrdinalIgnoreCase)
            || ext is ".gamestate" or ".ck3" or ".hoi4" or ".eu4" or ".v3" or ".imperator";
        if (!kv && !paradox)
        {
            if (ext is not (".txt" or ".sav" or ".save" or ".cfg" or ".dat" or "")) return null;
            ReadOnlySpan<byte> span = data;
            if (span.StartsWith(SaveFormatDetector.Utf8Bom)) span = span[3..];
            span = span.TrimStart(" \t\r\n"u8);
            int brace = span.IndexOf((byte)'{');
            if (brace <= 0 || span.Contains((byte)0)) return null;
            var prefix = span[..brace].TrimEnd(" \t\r\n"u8);
            if (prefix.IsEmpty || prefix[0] == '[') return null;
            if (prefix[^1] == '=') paradox = true;
            else if (prefix[^1] != '"' && prefix.Contains((byte)'=')) return null;
            else if (prefix.ContainsAny((byte)':', (byte)'[')) return null;
        }
        try
        {
            var reader = new BraceSaveReader(data, paradox);
            _ = SaveFormatDetector.Utf8.GetCharCount(data);
            if (data.AsSpan().Contains((byte)0)) throw Invalid();
            if (data.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom)) reader.pos = 3;
            if (paradox)
            {
                reader.Skip();
                int start = reader.pos;
                var marker = reader.Word().Text;
                if (marker is not ("EU4txt" or "HOI4txt" or "CK2txt" or "VIC2txt") || reader.Peek is not ('\n' or '\r'))
                {
                    reader.Skip();
                    if (ext == ".gamestate" && reader.Peek is '{' or '[')
                        return Detect(data, Path.ChangeExtension(name, ".kv"));
                    reader.pos = start;
                }
            }
            var fields = reader.Group("", 0);
            if (reader.groups == 0 && !kv && !paradox || fields.Count == 0) throw Invalid();
            return reader.tree.Finish(fields);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException)
        {
            return SaveLayout.ReadOnly(paradox ? SaveFormat.Clausewitz : SaveFormat.KeyValues, Invalid().Message);
        }
    }

    static InvalidDataException Invalid() => new("括号、键名、标量或文本语法超出支持范围。");
    char Peek => pos >= bytes.Length ? '\0' : (char)bytes[pos];
    bool Comment => clausewitz && Peek == '#' || Peek == '/' && pos+1 < bytes.Length && bytes[pos+1] == '/';

    void Skip()
    {
        while (true)
        {
            while (Peek is ' ' or '\r' or '\n' or '\t') pos++;
            if (!Comment) return;
            while (Peek is not ('\0' or '\r' or '\n')) pos++;
        }
    }

    Token Word()
    {
        bool quoted = Peek == '"';
        if (quoted) pos++;
        int start = pos;
        while (pos < bytes.Length)
        {
            char c = Peek;
            if (quoted)
            {
                if (c == '"') break;
                if (c == '\\')
                {
                    if (++pos >= bytes.Length || Peek is '\r' or '\n') throw Invalid();
                }
                else if (c is '\r' or '\n') throw Invalid();
            }
            else if (c is ' ' or '\t' or '\n' or '\r' or '=' or '"' or '{' or '}' || c == '[' || Comment) break;
            pos++;
        }
        int length = pos - start;
        if (length > 65536 || (quoted ? Peek != '"' : length == 0)) throw Invalid();
        string text = SaveFormatDetector.Utf8.GetString(bytes, start, length);
        if (!quoted && (text.StartsWith('#') || text.StartsWith('[') || text.Any(char.IsControl))) throw Invalid();
        if (quoted) pos++;
        return new(text, start, length, quoted);
    }

    List<SaveFieldNode> Group(string path, int depth)
    {
        if (depth > 32 || path.Length > 768) throw Invalid();
        var result = new List<SaveFieldNode>();
        bool list = false;
        var ordinal = new Dictionary<string, int>(StringComparer.Ordinal);
        HashSet<string> paths = new(StringComparer.Ordinal);
        while (true)
        {
            Skip();
            if (Peek is '\0' or '}')
            {
                if ((Peek == '}') != (depth > 0)) throw Invalid();
                if (depth > 0) pos++;
                return result;
            }
            if (++count > SaveTree.MaximumNodes) throw Invalid();
            if (clausewitz && depth>0 && Peek=='{')
            {
                if (!list && result.Count>0) throw Invalid();
                list=true;
                string position=result.Count.ToString(Inv);
                string nested=SaveTree.Path(path,position);
                groups++;
                pos++;
                result.Add(tree.Branch(nested,position,"Group",Group(nested,depth+1)));
                continue;
            }
            var token = Word();
            string key=token.Text;
            if (token.Quoted && !ValveKeyValuesReader.TryUnquote(token.Text,out key)) throw Invalid();
            Skip();
            // Counted scalar sequences are positional. Never mix them with
            // named entries or reinterpret a missing '=' inside a named block.
            if (clausewitz && depth > 0 && Peek != '=')
            {
                if (!list && result.Count > 0) throw Invalid();
                list = true;
                string index = result.Count.ToString(Inv);
                var field = Scalar(SaveTree.Path(path, index), index, token);
                if (!field.CanEdit) throw Invalid();
                result.Add(field);
                continue;
            }
            if (list) throw Invalid();
            if (key.Length is 0 or > 256 || key.Any(char.IsControl)) throw Invalid();
            int occurrence = ordinal.GetValueOrDefault(key);
            ordinal[key] = occurrence + 1;
            string label = occurrence == 0 ? key : key + "[" + occurrence.ToString(Inv) + "]";
            string child = SaveTree.Path(path, label);
            if (!paths.Add(child)) throw Invalid();
            if (clausewitz)
            {
                if (Peek != '=') throw Invalid();
                pos++;
                Skip();
            }
            bool condition = !clausewitz && Peek == '[';
            if (condition)
            {
                pos = ValveKeyValuesReader.AfterCondition(bytes, pos);
                Skip();
                if (Peek != '{') throw Invalid();
            }
            if (Peek == '{')
            {
                groups++;
                pos++;
                result.Add(tree.Branch(child, label, "Group", Group(child, depth + 1)));
            }
            else result.Add(Scalar(child, label, Word()));
            Skip();
            if (!clausewitz && Peek == '[')
            {
                if (condition) throw Invalid();
                pos = ValveKeyValuesReader.AfterCondition(bytes, pos);
            }
        }
    }

    SaveFieldNode Scalar(string path, string name, Token token)
    {
        string raw = token.Text;
        string lower=raw.Length<=5 ? raw.ToLowerInvariant() : "";
        if (lower is "yes" or "no" or "true" or "false")
        {
            bool yesNo = lower is "yes" or "no";
            return tree.Leaf(path, name, "Boolean", lower is "yes" or "true" ? "true" : "false", s =>
            {
                bool on = s.ToLowerInvariant() switch { "true" or "yes" => true, "false" or "no" => false, _ => throw Invalid() };
                string value = on ? "true" : "false";
                string encoded=yesNo ? on ? "yes" : "no" : value;
                if (raw.All(char.IsUpper)) encoded=encoded.ToUpperInvariant();
                else if (char.IsUpper(raw[0])) encoded=char.ToUpperInvariant(encoded[0])+encoded[1..];
                return (value,SaveFormatDetector.Utf8.GetBytes(encoded));
            }, token.Offset, token.Length);
        }
        bool integer = Int128.TryParse(raw, NumberStyles.AllowLeadingSign, Inv, out _);
        if (raw.Length <= 128 && (integer || Fraction(raw)))
            return tree.Leaf(path, name, integer ? "Integer" : "Number", raw, target =>
            {
                if (!integer && Int128.TryParse(target, NumberStyles.AllowLeadingSign, Inv, out _)) target += ".0";
                if (target.Length > 128 || (integer ? !Int128.TryParse(target, NumberStyles.AllowLeadingSign, Inv, out _)
                                                     : !Fraction(target))) throw Invalid();
                return (target, SaveFormatDetector.Utf8.GetBytes(target));
            }, token.Offset, token.Length);
        if (token.Quoted && ValveKeyValuesReader.TryUnquote(raw, out string decoded)
            && decoded.Length <= SaveFormatDetector.MaximumTargetLength && !decoded.Any(char.IsControl))
            return tree.Leaf(path, name, "String", decoded, input =>
            {
                if (decoded == input) return (decoded, bytes.AsSpan(token.Offset, token.Length).ToArray());
                return (input, ValveKeyValuesReader.QuoteContents(input));
            }, token.Offset, token.Length);
        return tree.Leaf(path, name, "String", raw, reason:"未加引号或转义规则不明确的文本只读。");
    }

    static bool Fraction(string text) => text.AsSpan().ContainsAny('.', 'e', 'E') &&
        double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint |
            NumberStyles.AllowExponent, Inv, out double value) && double.IsFinite(value) && (value!=0 || !SaveTree.NonzeroMantissa(text));
}
