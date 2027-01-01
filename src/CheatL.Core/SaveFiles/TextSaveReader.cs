using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CheatL.Core.SaveFiles;

internal static class TextSaveReader
{
    // Only the named sections own properties. Keep reference declarations and
    // scene wiring as bytes in the original document, never resolve external paths.
    internal static SaveLayout Resource(byte[] bytes,string extension) =>
        Read(bytes,SaveFormat.GodotText,configFile:true,resourceHeader:extension==".tscn" ? "gd_scene" : "gd_resource");

    static InvalidDataException BadResource() => new("文件中的分组或属性不完整，请保留原件。");

    static string HeaderKind(string section,HashSet<string> ids,bool declared)
    {
        int end=section.AsSpan().IndexOfAny(' ','\t');
        string name=end<0 ? section : section[..end];
        // Older headerless text resources use ConfigFile-style section names.
        // Never allow that fallback inside a declared scene or resource.
        if (!declared && end<0 && !name.StartsWith("gd_",StringComparison.Ordinal)
            && name is not ("resource" or "sub_resource" or "node" or "ext_resource" or "connection" or "editable")
            && name.All(c=>char.IsLetterOrDigit(c) || c is '_' or '/' or '.' or '-')) return "legacy";
        if (name is not ("gd_scene" or "gd_resource" or "node" or "resource" or "connection" or
            "editable" or "sub_resource" or "ext_resource")) throw BadResource();
        // Header attributes can include quoted spaces and packed group names. Neither
        // declarations nor their IDs are editable. A repeated ID makes references ambiguous.
        if (section.Length>768) throw BadResource();
        var attributes=new HashSet<string>(StringComparer.Ordinal);
        var tail=end<0 ? ReadOnlySpan<char>.Empty : section.AsSpan(end).TrimStart();
        while (!tail.IsEmpty)
        {
            int eq=tail.IndexOf('=');
            if (eq<1) throw BadResource();
            string key=tail[..eq].TrimEnd().ToString();
            if (key.Length==0 || key.Any(char.IsWhiteSpace) || !attributes.Add(key)) throw BadResource();
            tail=tail[(eq+1)..].TrimStart();
            int i=0, depth=0;
            bool quoted=false;
            for (;i<tail.Length;i++)
            {
                char c=tail[i];
                if (quoted && c=='\\') { i++; continue; }
                if (c=='"') quoted=!quoted;
                if (quoted) continue;
                if (c is '(' or '[' or '{') depth++;
                if (c is ')' or ']' or '}') depth--;
                if (depth==0 && char.IsWhiteSpace(c)) break;
            }
            if (i==0 || i>tail.Length || quoted || depth!=0) throw BadResource();
            var value=tail[..i];
            if (key=="format" && (name is "gd_scene" or "gd_resource") && !value.SequenceEqual("3") && !value.SequenceEqual("2"))
                throw BadResource();
            if (key=="id" && name is "ext_resource" or "sub_resource")
            {
                string id=value[0]=='"' ? JsonSerializer.Deserialize<string>(value) ?? "" : value.ToString();
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(name+"/"+id)) throw BadResource();
            }
            tail=tail[i..].TrimStart();
        }
        if ((name is "ext_resource" or "sub_resource") && !attributes.Contains("id")) throw BadResource();
        return name;
    }

    internal static SaveLayout Read(byte[] bytes, SaveFormat format, bool configFile = false, string? resourceHeader = null)
    {
        bool godot = format == SaveFormat.GodotText;
        var encoding = DetectEncoding(bytes);
        int byteOffset = encoding.Preamble.Length;
        string text = encoding.GetString(bytes.AsSpan(byteOffset));
        if (text.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException("只读（存档包含非文本控制字符）。");

        var tree = new SaveTree(format, bytes);
        var roots = new List<SaveFieldNode>();
        var children = new List<SaveFieldNode>();
        var seen = new HashSet<string>(godot ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var arrays = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string? section = null;
        string? sectionKind = null;
        bool declared = false, hasBody = false;
        var resourceIds = resourceHeader==null ? null : new HashSet<string>(StringComparer.Ordinal);
        for (int position = 0; position < text.Length;)
        {
            int length = text.AsSpan(position).IndexOfAny('\r', '\n');
            if (length < 0) length = text.Length - position;
            if (godot && configFile) length=LogicalLength(text.AsSpan(position),length);
            var line = text.AsSpan(position, length);
            var trimmed = line.Trim();
            if (!trimmed.IsEmpty && trimmed[0] is not (';' or '#'))
            {
                if (trimmed[0] == '[')
                {
                    if (section != null)
                    {
                        roots.Add(tree.Branch(SaveTree.Path("", section), section, "Section", children));
                        children = [];
                    }
                    string header = trimmed[..CommentStart(trimmed)].TrimEnd().ToString();
                    if (header.Length < 3 || header[^1] != ']'
                        || !Balanced(header.AsSpan(), allowSingleQuote: !godot))
                        throw new InvalidDataException("只读（存档节标题不完整）。");
                    section = header[1..^1].Trim();
                    if (resourceIds != null)
                    {
                        sectionKind=HeaderKind(section,resourceIds,declared);
                        if (sectionKind is "gd_scene" or "gd_resource")
                        {
                            if (roots.Count!=0 || declared || sectionKind!=resourceHeader) throw BadResource();
                            declared=true;
                        }
                        if (sectionKind==(resourceHeader=="gd_scene" ? "node" : "resource")) hasBody=true;
                    }
                    string sectionPath = SaveTree.Path("", section);
                    if (section.Length == 0 || !seen.Add(sectionPath))
                        throw new InvalidDataException("只读（存档存在重复节名）。");
                }
                else
                {
                    if (resourceHeader!=null && sectionKind is not ("resource" or "sub_resource" or "node" or "legacy"))
                        throw BadResource();
                    var node = ReadLine(tree, line, byteOffset, encoding, section, godot, seen, arrays,resourceHeader!=null);
                    (section == null ? roots : children).Add(node);
                }
            }
            int next = position + length;
            if (next < text.Length && text[next] == '\r') next++;
            if (next < text.Length && text[next] == '\n') next++;
            byteOffset += encoding.GetByteCount(text.AsSpan(position, next - position));
            position = next;
        }
        if (section != null)
            roots.Add(tree.Branch(SaveTree.Path("", section), section, "Section", children));
        if (declared && !hasBody) throw BadResource();
        return tree.Finish(roots);
    }

    static SaveFieldNode ReadLine(SaveTree tree, ReadOnlySpan<char> line, int byteOffset, Encoding encoding,
        string? section, bool godot, HashSet<string> seen, Dictionary<string, int> arrays, bool resource)
    {
        int separator = line.IndexOf('=');
        if (separator <= 0) throw new InvalidDataException("只读（存档含多行、非键值或不完整语法）。");
        string key = line[..separator].Trim().ToString();
        bool operatorKey = !godot && key.Length > 0 && key[0] is '+' or '-' or '.' or '!';
        char op = operatorKey ? key[0] : default;
        if (operatorKey) key = key[1..].TrimStart();
        if (key.Length == 0 || key.IndexOfAny(['=', '[', ']', ';', '#']) >= 0)
            throw new InvalidDataException("只读（存档键名无效）。");
        string path = SaveTree.Path(section == null ? "" : SaveTree.Path("", section), key);
        if (operatorKey)
        {
            if (seen.Contains(path)) throw new InvalidDataException("普通键与数组操作冲突。");
            int occurrence = arrays.GetValueOrDefault(path);
            arrays[path] = occurrence+1;
            key = $"{op}{key}[{occurrence}]";
            path = SaveTree.Path(path, $"{op}{occurrence}");
        }
        else if (arrays.ContainsKey(path) || !seen.Add(path)) throw new InvalidDataException("只读（存档存在重复键，或普通键与数组操作冲突）。");
        var right = line[(separator + 1)..];
        var value = right[..CommentStart(right)].Trim();
        int leading = right.Length - right.TrimStart().Length;
        string raw = value.ToString();
        string? type = Classify(raw, godot);
        if ((godot || operatorKey) && !Balanced(value, allowSingleQuote: !godot))
            throw new InvalidDataException("只读（Godot 多行或不完整 Variant 不能安全重写）。");
        if (resource)
        {
            if (value.IsEmpty || raw[0]=='"' && type==null) throw BadResource();
            if (key is "script" or "resource_path" or "resource_local_to_scene" or "resource_name" or "uid"
                || key.StartsWith("metadata/",StringComparison.Ordinal) || key.StartsWith("script/",StringComparison.Ordinal)
                || section!.Contains("type=\"GDScript\"",StringComparison.Ordinal)
                || raw.Contains("ExtResource(",StringComparison.Ordinal) || raw.Contains("SubResource(",StringComparison.Ordinal)
                || raw.StartsWith("NodePath(",StringComparison.Ordinal)
                || raw.StartsWith("\"res://",StringComparison.Ordinal) || raw.StartsWith("\"uid://",StringComparison.Ordinal))
                return tree.Leaf(path,key,"Reference",raw,reason:"此项用于连接其他内容，请保留原值。");
        }
        if (!godot && op!='!' && raw.Length>0 && raw[0] is '(' or '[')
            return UnrealGroup(tree,path,key,raw,byteOffset+encoding.GetByteCount(line[..(separator+1+leading)]),encoding,1);
        if (godot && IsCollection(value))
            return Collection(tree,path,key,raw,byteOffset+encoding.GetByteCount(line[..(separator+1+leading)]),encoding,1);
        if (godot && Components(tree, path, key, raw,
                byteOffset + encoding.GetByteCount(line[..(separator + 1 + leading)]), encoding) is { } parts)
            return parts;
        bool editable = op != '!' && type != null && value.Length <= SaveFormatDetector.MaximumTargetLength;
        return tree.Leaf(path, key, type ?? "未支持", raw, editable ? target => Encode(target, type!, encoding, godot, operatorKey) : null,
            byteOffset + encoding.GetByteCount(line[..(separator + 1 + leading)]), encoding.GetByteCount(value),
            editable ? "" : "复合值、数组操作或超长值只读。");
    }

    static SaveFieldNode UnrealGroup(SaveTree tree,string path,string key,string text,int offset,Encoding encoding,int depth)
    {
        static InvalidDataException Bad() => new("配置分组内含重复键或不完整条目。");
        if (depth>24 || path.Length>768) throw Bad();
        var entries=new List<SaveFieldNode>();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool? named=null;
        int previous=0;
        foreach (var (index,length) in InlineCollection.Parts(text,false))
        {
            var item=text.AsSpan(index,length);
            int separator=item[0] is '"' or '\'' or '(' or '[' ? -1 : item.IndexOf('=');
            if (named.HasValue && named.Value!=(separator>=0)) throw Bad();
            named=separator>=0;
            string label=named.Value ? item[..separator].Trim().ToString()
                : entries.Count.ToString(CultureInfo.InvariantCulture);
            if (label.Length is 0 or >256 || label.Any(c=>!(char.IsLetterOrDigit(c) || c is '_' or '-' or '.'))
                || !names.Add(label)) throw Bad();
            var value=item[(separator+1)..].TrimStart();
            if (value.IsEmpty) throw Bad();
            int start=index+length-value.Length;
            offset+=encoding.GetByteCount(text.AsSpan(previous,start-previous));
            previous=start;
            string token=value.ToString(), child=SaveTree.Path(path,label);
            if (token[0] is '(' or '[')
            {
                entries.Add(UnrealGroup(tree,child,label,token,offset,encoding,depth+1));
                continue;
            }
            string? type=Classify(token,false);
            if (token[0]=='"' && type==null || token[0] is not ('"' or '\'') && token.Contains('=')) throw Bad();
            bool number=type is "Boolean" or "Int64" or "Float64";
            entries.Add(tree.Leaf(child,label,type ?? "Text",token,
                number ? target=>Encode(target,type!,encoding,false,true) : null,
                offset,encoding.GetByteCount(value),number ? "" : "配置中的名称和引用只读。"));
        }
        return tree.Branch(path,key,named==true?"Struct":"Array",entries);
    }

    static bool IsCollection(ReadOnlySpan<char> value) =>
        !value.IsEmpty && (value[0] is '[' or '{' || value.StartsWith("Array[") || value.StartsWith("Dictionary[")
            || value.StartsWith("Array(") || value.StartsWith("Dictionary("));

    static InvalidDataException BadValue()=>new("这组数值的格式不完整或有歧义，已停止修改。");

    // ConfigFile commonly breaks dictionaries across lines. Stop at the matching
    // top-level delimiter. Count source characters here, not bytes or decoded values.
    static int LogicalLength(ReadOnlySpan<char> source,int firstLine)
    {
        var line=source[..firstLine];
        int eq=line.IndexOf('=');
        if (eq<1 || !IsCollection(line[(eq+1)..].TrimStart())) return firstLine;
        bool quoted=false;
        int depth=0;
        for (int i=eq+1;i<source.Length;i++)
        {
            if (i>131072) throw BadValue();
            char c=source[i];
            if (c is '\r' or '\n')
            {
                if (quoted) throw BadValue();
                if (depth==0) return i;
                continue;
            }
            if (quoted && c=='\\') {i++;continue;}
            if (c=='"') quoted=!quoted;
            if (quoted) continue;
            if (c is ';' or '#')
            {
                if (depth!=0) throw BadValue();
                int end=source[i..].IndexOfAny('\r','\n');
                return end<0 ? source.Length : i+end;
            }
            if (c is '[' or '{' or '(') depth++;
            if (c is ']' or '}' or ')') depth--;
            if (depth<0 || depth>32) throw BadValue();
        }
        return source.Length;
    }

    static SaveFieldNode Collection(SaveTree tree,string path,string key,string text,int offset,Encoding encoding,int depth)
    {
        if (depth>24 || path.Length>768 || text.Length>131072) throw BadValue();
        bool map=text[0]=='{' || text.StartsWith("Dictionary",StringComparison.Ordinal);
        string? declared=null;
        if (text[0] is not ('[' or '{'))
        {
            int open=text.IndexOf('(');
            if (open<0 || !text.EndsWith(')')) throw BadValue();
            string header=text[(map?10:5)..open].Trim();
            if (header.Length!=0)
            {
                if (!header.StartsWith('[') || !header.EndsWith(']')) throw BadValue();
                var types=header[1..^1].Split(',',StringSplitOptions.TrimEntries);
                if (types.Length!=(map?2:1)) throw BadValue();
                declared=types[^1];
                if (map && types[0]!="String" || declared is not ("int" or "bool" or "float" or "String" or "Vector2" or "Color" or "Dictionary" or "Array"))
                    return tree.Leaf(path,key,"Group",text,reason:"这组内容的类型暂不支持修改。");
            }
            var inside=text.AsSpan(open+1,text.Length-open-2);
            offset+=encoding.GetByteCount(text.AsSpan(0,open+1+inside.Length-inside.TrimStart().Length));
            text=inside.Trim().ToString();
        }
        if (text.Length<2 || text[0]!=(map?'{':'[')) throw BadValue();
        var children=new List<SaveFieldNode>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        int cursor=0;
        foreach (var (at,length) in InlineCollection.Parts(text,false))
        {
            var value=text.AsSpan(at,length);
            string label=children.Count.ToString(CultureInfo.InvariantCulture);
            if (map)
            {
                if (value[0]!='"') throw BadValue();
                int stop=1;
                while (stop<value.Length && value[stop]!='"')
                {
                    if (value[stop]=='\\') stop++;
                    stop++;
                }
                if (stop>=value.Length) throw BadValue();
                label=JsonSerializer.Deserialize<string>(value[..(stop+1)]) ?? throw BadValue();
                if (label.Length is 0 or >256 || !seen.Add(label)) throw BadValue();
                value=value[(stop+1)..].TrimStart();
                if (value.IsEmpty || value[0]!=':') throw BadValue();
                value=value[1..].TrimStart();
                if (value.IsEmpty) throw BadValue();
            }
            int start=at+length-value.Length;
            offset+=encoding.GetByteCount(text.AsSpan(cursor,start-cursor));
            cursor=start;
            string child=SaveTree.Path(path,label), raw=value.ToString();
            string? type=Classify(raw,true);
            if (declared!=null && (declared switch {
                "int"=>type!="Int64", "float"=>type!="Float64", "bool"=>type!="Boolean", "String"=>type!="String",
                "Dictionary"=>!value.StartsWith("{") && !value.StartsWith("Dictionary("),
                "Array"=>!value.StartsWith("[") && !value.StartsWith("Array("),
                _=>!raw.StartsWith(declared+"(",StringComparison.Ordinal) })) throw BadValue();
            if (IsCollection(value))
                children.Add(Collection(tree,child,label,raw,offset,encoding,depth+1));
            else if (Components(tree,child,label,raw,offset,encoding) is { } parts) children.Add(parts);
            else
            {
                if (type==null && raw!="null" && !(char.IsLetter(raw[0]) && raw.Contains('(') && raw.EndsWith(')')))
                    throw BadValue();
                bool edit=type!=null && raw.Length<=SaveFormatDetector.MaximumTargetLength;
                children.Add(tree.Leaf(child,label,type ?? "Other",raw,
                    edit ? target=>Encode(target,type!,encoding,true,false) : null,offset,encoding.GetByteCount(value),
                    edit ? "" : "此项保留原值。"));
            }
        }
        return tree.Branch(path,key,map?"Dictionary":"Array",children);
    }

    internal static SaveFormat ConfigFormat(byte[] data)
    {
        var span = data.AsSpan();
        foreach (var range in span.Split((byte)'\n'))
        {
            var line=span[range];
            int eq=line.IndexOf((byte)'=');
            if (eq<1) continue;
            var raw=line[(eq+1)..];
            while (!raw.IsEmpty && raw[0] is 32 or 9) raw=raw[1..];
            if (raw.IsEmpty) continue;
            if (raw[0] is (byte)'{' or (byte)'[' || raw.StartsWith("Array["u8) || raw.StartsWith("Dictionary["u8)
                || raw[0] is >=65 and <=90 && raw.Contains((byte)'(')) return SaveFormat.GodotText;
        }
        return span.IndexOf("Vector2("u8) >= 0 || span.IndexOf("Vector3("u8) >= 0 ||
            span.IndexOf("PackedInt32Array("u8) >= 0 || span.IndexOf("Color("u8) >= 0 ||
            span.IndexOf("[gd_"u8) >= 0 ? SaveFormat.GodotText : SaveFormat.Ini;
    }

    static SaveFieldNode? Components(SaveTree tree, string path, string key, string raw,
        int offset, Encoding encoding)
    {
        int open = raw.IndexOf('(');
        if (open < 1) return null;
        string type = raw[..open].TrimEnd();
        int expected = type switch { "Vector2" => 2, "Vector3" => 3, "Color" => 4, "PackedInt32Array" => -1, _ => 0 };
        if (expected == 0) return null;
        if (!raw.EndsWith(')')) throw Invalid();
        bool packed = expected < 0;
        var children = new List<SaveFieldNode>();
        int start = open+1;
        int cursor = offset + encoding.GetByteCount(raw.AsSpan(0, start));
        if (packed && raw.AsSpan(start, raw.Length-start-1).Trim().IsEmpty)
            return tree.Branch(path,key,type,children);
        while (true)
        {
            int comma = raw.IndexOf(',',start);
            int end = comma < 0 ? raw.Length-1 : comma;
            ReadOnlySpan<char> fragment = raw.AsSpan(start,end-start);
            var piece = fragment.Trim();
            int number = children.Count;
            if (piece.IsEmpty || piece.Length > 96 || !packed && number >= expected) throw Invalid();
            string name = packed ? number.ToString(CultureInfo.InvariantCulture)
                : (type == "Color" ? "rgba" : "xyz")[number].ToString();
            int at = cursor + encoding.GetByteCount(fragment[..(fragment.Length-fragment.TrimStart().Length)]);
            string token = piece.ToString();
            Validate(token);
            children.Add(tree.Leaf(SaveTree.Path(path,name),name,packed ? "Int32" : "Float32",token, target =>
            {
                Validate(target);
                return (target,encoding.GetBytes(target));
            }, at, encoding.GetByteCount(piece)));
            if (comma < 0) break;
            cursor += encoding.GetByteCount(raw.AsSpan(start,comma+1-start));
            start = comma+1;
        }
        if (!packed && children.Count != expected && !(type == "Color" && children.Count == 3)) throw Invalid();
        return tree.Branch(path,key,type,children);

        void Validate(string value)
        {
            if (value.Length > 96 || value.Any(char.IsWhiteSpace) ||
                (packed ? !int.TryParse(value,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out _)
                : !float.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out var f) || !float.IsFinite(f)))
                throw Invalid();
        }
        static InvalidDataException Invalid() => new("Godot 标量构造参数无效。");
    }

    static (string, byte[]) Encode(string target, string type, Encoding encoding, bool godot, bool array)
    {
        string value = target.Trim();
        if (value.Any(char.IsControl) || CommentStart(value) != value.Length || Classify(value, godot) != type
            || (godot || array) && !Balanced(value, allowSingleQuote: !godot))
            throw new InvalidDataException("目标须为原类型的单行标量，不能增加注释或新行。");
        return (value, encoding.GetBytes(value));
    }

    static Encoding DetectEncoding(ReadOnlySpan<byte> value) => value switch
    {
        [0xEF, 0xBB, 0xBF, ..] => new UTF8Encoding(true, true),
        [0xFF, 0xFE, 0x00, 0x00, ..] or [0x00, 0x00, 0xFE, 0xFF, ..] =>
            throw new InvalidDataException("只读（未支持的 UTF-32 编码）。"),
        [0xFF, 0xFE, ..] => new UnicodeEncoding(false, true, true),
        [0xFE, 0xFF, ..] => new UnicodeEncoding(true, true, true),
        _ => SaveFormatDetector.Utf8
    };

    static string? Classify(string value, bool godot)
    {
        if (godot ? value is "true" or "false" : bool.TryParse(value, out _)) return "Boolean";
        if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) return "Int64";
        if (value.IndexOfAny(['.', 'e', 'E']) >= 0
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) && (number!=0 || !SaveTree.NonzeroMantissa(value)))
            return "Float64";
        if (value.Length == 0 || value.All(char.IsAsciiDigit)
            || value.Length > 1 && value[0] is '+' or '-' && value.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0)
            return null;
        if (value[0] == '"')
        {
            try { return JsonSerializer.Deserialize<string>(value) == null ? null : "String"; }
            catch (JsonException) { return null; }
        }
        return godot ? null : "String";
    }

    static int CommentStart(ReadOnlySpan<char> line)
    {
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (quote != '\0')
            {
                if (ch == '\\') i++;
                else if (ch == quote) quote = '\0';
            }
            else if (ch is '"' or '\'') quote = ch;
            else if (ch is ';' or '#' && (i == 0 || char.IsWhiteSpace(line[i - 1]))) return i;
        }
        return line.Length;
    }

    static bool Balanced(ReadOnlySpan<char> value, bool allowSingleQuote)
    {
        Span<char> expected = stackalloc char[32];
        int depth = 0;
        char quote = '\0';
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            if (quote != '\0')
            {
                if (ch == '\\') i++;
                else if (ch == quote) quote = '\0';
                continue;
            }
            if (ch == '"' || allowSingleQuote && ch == '\'')
            {
                quote = ch;
                continue;
            }
            char close = ch switch { '(' => ')', '[' => ']', '{' => '}', _ => '\0' };
            if (close != '\0')
            {
                if (depth >= expected.Length) return false;
                expected[depth++] = close;
            }
            else if (ch is ')' or ']' or '}' && (depth == 0 || expected[--depth] != ch)) return false;
        }
        return depth == 0 && quote == '\0';
    }
}
