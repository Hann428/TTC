using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

// A data grammar only. Never invoke Lua, resolve names, evaluate arithmetic, or follow includes.
internal sealed class LuaTableSaveReader(byte[] bytes)
{
    readonly SaveTree tree = new(SaveFormat.LuaTable, bytes);
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    int pos, count;
    char Peek => pos < bytes.Length ? (char)bytes[pos] : '\0';
    bool Starts(ReadOnlySpan<byte> prefix) => bytes.AsSpan(pos).StartsWith(prefix);
    static InvalidDataException Bad() => new("仅支持完整的 Lua 数据表与字面量。");

    internal static SaveLayout? Detect(byte[] bytes, string ext)
    {
        bool named = ext == ".lua";
        if (!named && ext is not (".txt" or ".sav" or ".save" or ".dat" or ".bin" or "")) return null;
        var reader = new LuaTableSaveReader(bytes);
        if (reader.Starts(SaveFormatDetector.Utf8Bom)) reader.pos = 3;
        if (!named && !bytes.AsSpan().Contains((byte)'{')) return null;
        try
        {
            reader.Skip();
            if (!char.IsAsciiLetter(reader.Peek) && reader.Peek != '_')
            {
                if (!named) return null;
                throw Bad();
            }
            string key = reader.Identifier();
            if (key != "return" && !named)
            {
                reader.Skip();
                if (reader.Peek != '=') return null;
                reader.pos++;
                reader.Skip();
                // Unquoted assignments in generic containers can also be Clausewitz.
                if (reader.Peek != '{') return null;
                if (!bytes.AsSpan().ContainsAny((byte)',', (byte)';', (byte)'[')) return null;
                reader.pos = bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
                reader.Skip();
                key = reader.Identifier();
            }
            if (bytes.AsSpan().Contains((byte)0)) throw Bad();
            _ = SaveFormatDetector.Utf8.GetCharCount(bytes);
            return reader.Root(key);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException)
        {
            return SaveLayout.ReadOnly(SaveFormat.LuaTable,Bad().Message);
        }
    }

    void Skip()
    {
        while (true)
        {
            while (Peek is ' ' or '\t' or '\r' or '\n') pos++;
            if (!Starts("--"u8)) return;
            pos += 2;
            if (Starts("[["u8))
            {
                pos += 2;
                int end = bytes.AsSpan(pos).IndexOf("]]"u8);
                if (end < 0) throw Bad();
                pos += end+2;
            }
            else
            {
                if (Starts("[="u8)) throw Bad();
                while (pos < bytes.Length && Peek is not ('\n' or '\r')) pos++;
            }
        }
    }

    void Expect(char c)
    {
        Skip();
        if (Peek != c) throw Bad();
        pos++;
        Skip();
    }

    string Identifier()
    {
        int start = pos;
        if (!char.IsAsciiLetter(Peek) && Peek != '_') throw Bad();
        while (char.IsAsciiLetterOrDigit(Peek) || Peek == '_') pos++;
        if (pos-start > 256) throw Bad();
        return Encoding.ASCII.GetString(bytes,start,pos-start);
    }

    static void CheckName(string key)
    {
        if (key is "and" or "break" or "do" or "else" or "elseif" or "end" or "false" or "for" or "function"
            or "goto" or "if" or "in" or "local" or "nil" or "not" or "or" or "repeat" or "return" or "then"
            or "true" or "until" or "while") throw Bad();
    }

    SaveLayout Root(string key)
    {
        var roots = new List<SaveFieldNode>();
        if (key == "return")
        {
            roots = Table("", 0);
            Skip();
            if (Peek == ';') { pos++; Skip(); }
            if (pos != bytes.Length) throw Bad();
        }
        else
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                CheckName(key);
                if (!names.Add(key)) throw Bad();
                Expect('=');
                string path = SaveTree.Path("",key);
                roots.Add(tree.Branch(path,key,"Table",Table(path,0)));
                Skip();
                if (Peek == ';') { pos++; Skip(); }
                if (pos == bytes.Length) break;
                key = Identifier();
            }
        }
        return tree.Finish(roots);
    }

    List<SaveFieldNode> Table(string parent, int depth)
    {
        if (depth > 32 || parent.Length > 768) throw Bad();
        Expect('{');
        var fields = new List<SaveFieldNode>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        int sequence = 0;
        while (Peek != '}')
        {
            if (++count > SaveTree.LargeLuaLimit) throw Bad();
            string? key = null;
            if (Peek == '[')
            {
                Expect('[');
                if (Peek is '\'' or '"') key = Quoted();
                else
                {
                    var n = Bare();
                    if (!long.TryParse(n,NumberStyles.AllowLeadingSign,Inv,out long index)) throw Bad();
                    key = index.ToString(Inv);
                }
                Expect(']');
                Expect('=');
            }
            else if (char.IsAsciiLetter(Peek) || Peek == '_')
            {
                int start = pos;
                string test = Identifier();
                Skip();
                if (Peek == '=') { CheckName(test); key = test; Expect('='); }
                else pos = start;
            }
            key ??= (++sequence).ToString(Inv);
            if (key.Length is 0 or > 256 || !keys.Add(key)) throw Bad();
            string path = SaveTree.Path(parent,key);
            fields.Add(Peek == '{' ? tree.Branch(path,key,"Table",Table(path,depth+1)) : Scalar(path,key));
            Skip();
            if (Peek == '}') break;
            if (Peek is not (',' or ';')) throw Bad();
            pos++;
            Skip();
        }
        pos++;
        return fields;
    }

    string Quoted()
    {
        char quote = Peek;
        pos++;
        int start = pos;
        var value = new StringBuilder();
        while (pos < bytes.Length && Peek != quote)
        {
            if (pos-start > 65536 || Peek is '\n' or '\r') throw Bad();
            if (Peek != '\\') { pos++; continue; }
            value.Append(SaveFormatDetector.Utf8.GetString(bytes,start,pos-start));
            pos++;
            value.Append(Peek switch
            {
                'n' => '\n', 't' => '\t', 'r' => '\r', '\\' or '\'' or '"' => Peek, _ => throw Bad()
            });
            start = ++pos;
        }
        if (Peek != quote) throw Bad();
        value.Append(SaveFormatDetector.Utf8.GetString(bytes,start,pos-start));
        pos++;
        return value.ToString();
    }

    string Bare()
    {
        int begin = pos;
        while (pos < bytes.Length && Peek is not (' ' or '\t' or '\r' or '\n' or ',' or ';' or '}' or ']')
            && !Starts("--"u8)) pos++;
        if (pos == begin || pos-begin > 128) throw Bad();
        return SaveFormatDetector.Utf8.GetString(bytes,begin,pos-begin);
    }

    static string Kind(string token)
    {
        if (token is "true" or "false") return "Boolean";
        if (token.StartsWith('+') || token.Any(char.IsWhiteSpace)) throw Bad();
        if (long.TryParse(token,NumberStyles.AllowLeadingSign,Inv,out _)) return "Integer";
        if (token.AsSpan().ContainsAny('.','e','E') &&
            double.TryParse(token,NumberStyles.Float,Inv,out var n) && double.IsFinite(n)) return "Float";
        throw Bad();
    }

    SaveFieldNode Scalar(string path,string key)
    {
        int start = pos;
        if (Peek is '"' or '\'')
        {
            string quote = Peek.ToString();
            string raw = Quoted();
            if (raw.Length > SaveFormatDetector.MaximumTargetLength || raw.Any(char.IsControl))
                return tree.Leaf(path,key,"String",raw);
            return tree.Leaf(path,key,"String",raw,s => (s,SaveFormatDetector.Utf8.GetBytes(
                s.Replace("\\","\\\\").Replace(quote,"\\"+quote))), start+1,pos-start-2);
        }
        string token = Bare();
        if (token == "nil") return tree.Leaf(path,key,"Nil",token);
        string kind = Kind(token);
        return tree.Leaf(path,key,kind,token,target =>
        {
            if (target.Length > 128) throw Bad();
            if (kind == "Float" && Kind(target) == "Integer") target += ".0";
            if (Kind(target) != kind || target.Length > 128) throw Bad();
            return (target, SaveFormatDetector.Utf8.GetBytes(target));
        },start,pos-start);
    }
}
