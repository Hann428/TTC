using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

internal static partial class XmlSaveReader
{
    // One encoded preference can contain many JSON leaves. Apply their offsets in
    // decoded space and replace the preference body exactly once, even in a batch.
    sealed class Preferences(SaveTree tree, byte[] bytes, string raw, Encoding encoding, Func<int,int> position)
    {
        sealed record Body(int Start, int Length, byte[] Json);
        readonly Dictionary<string,Body> wrapped = new(StringComparer.Ordinal);

        internal SaveLayout Finish(SaveLayout layout) =>
            wrapped.Count == 0 ? layout : layout with { Rewrite = Rewrite };

        byte[] Rewrite(IReadOnlyList<SaveEdit> changes)
        {
            var outer = changes.Where(c=>!wrapped.ContainsKey(c.Path)).ToList();
            foreach (var group in changes.Where(c=>wrapped.ContainsKey(c.Path)).GroupBy(c=>wrapped[c.Path]))
            {
                var body = group.Key;
                byte[] data = Splice(body.Json,group);
                outer.Add(new("",body.Start,body.Length,"","",encoding.GetBytes(Convert.ToBase64String(data))));
            }
            return Splice(bytes,outer);
        }

        static byte[] Splice(byte[] data,IEnumerable<SaveEdit> changes)
        {
            using var result = new MemoryStream();
            int cursor = 0;
            foreach (var edit in changes.OrderBy(e=>e.Offset))
            {
                if (edit.Offset < cursor || edit.Offset > data.Length-edit.Length ||
                    result.Length + edit.Offset-cursor + edit.Replacement.Length > SaveFormatDetector.MaximumBytes)
                    throw Invalid("JSON 修改范围重叠或超限。");
                result.Write(data.AsSpan(cursor,edit.Offset-cursor));
                result.Write(edit.Replacement);
                cursor = edit.Offset+edit.Length;
            }
            if (result.Length + data.Length-cursor > SaveFormatDetector.MaximumBytes) throw Invalid("输出超限。");
            result.Write(data.AsSpan(cursor));
            return result.ToArray();
        }

        internal SaveLayout Linux(Element root)
        {
            if (root.Namespace != "" || root.Text.ToString().Trim().Length != 0 ||
                root.Attributes.Any(a=>a.Name is not ("version_major" or "version_minor") ||
                    !uint.TryParse(a.Value,NumberStyles.None,CultureInfo.InvariantCulture,out _)))
                throw Invalid("PlayerPrefs 根节点格式无效。");
            var list = new List<SaveFieldNode>();
            HashSet<string> keys = new(StringComparer.Ordinal);
            foreach (var child in root.Children)
            {
                var name = child.Attributes.Find(a=>a.Name=="name")?.Value;
                var type = child.Attributes.Find(a=>a.Name=="type")?.Value;
                if (child.Name != "pref" || child.Namespace != "" || child.Children.Count != 0 ||
                    child.Attributes.Count != 2 || string.IsNullOrWhiteSpace(name) || !keys.Add(name) ||
                    type is not ("string" or "int" or "float") || child.Empty && type != "string")
                    throw Invalid("PlayerPrefs 键名重复、类型错误或值结构无效。");
                string path = SaveTree.Path("/prefs",name);
                var (start,end,cdata) = Content(child);
                int offset = position(start), length = position(end)-offset;
                string value = child.Text.ToString();
                bool encoded = type == "string" && root.Name == "unity_prefs" && !LooksJson(value);
                if (encoded)
                {
                    byte[] decoded;
                    try { decoded = Convert.FromBase64String(value); }
                    catch (FormatException) { throw Invalid("PlayerPrefs 字符串的 Base64 不完整。"); }
                    if (Convert.ToBase64String(decoded) != value) throw Invalid("PlayerPrefs 编码不规范。");
                    value = SaveFormatDetector.Utf8.GetString(decoded);
                }
                if (type == "string" && LooksJson(value))
                {
                    list.Add(Json(child,path,name,value,encoded));
                    continue;
                }
                bool Valid(string s) => type switch
                {
                    "int" => int.TryParse(s,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out _),
                    "float" => s.Trim()==s && float.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out float n)
                        && float.IsFinite(n) && (n != 0 || !SaveTree.NonzeroMantissa(s)),
                    _ => !LooksJson(s)
                };
                if (!Valid(value)) throw Invalid("PlayerPrefs 原值超出声明类型。");
                string kind = type switch { "int"=>"Int32","float"=>"Float32",_=>"String" };
                bool canEdit = !child.Empty && value.Length <= SaveFormatDetector.MaximumTargetLength;
                list.Add(tree.Leaf(path,name,kind,value,canEdit ? s=>
                {
                    if (!Valid(s)) throw Invalid("PlayerPrefs 目标与字段类型不符。");
                    if (s==value) return (s,bytes.AsSpan(offset,length).ToArray());
                    string body = encoded ? Convert.ToBase64String(SaveFormatDetector.Utf8.GetBytes(s)) : AsText(s,cdata);
                    return (s,encoding.GetBytes(body));
                } : null,offset,length,canEdit ? "" : "空标签或超长文本只读。"));
            }
            if (list.Count==0) throw Invalid("PlayerPrefs 为空。");
            return Finish(tree.Finish(list,"PlayerPrefs XML"));
        }

        static string AsText(string s,bool cdata)
        {
            if (!cdata) return Escape(s,false);
            if (s.Contains("]]>",StringComparison.Ordinal)) throw Invalid("CDATA 结束标记无效。");
            return s;
        }

        (int Start,int End,bool Cdata) Content(Element e)
        {
            if (!e.MixedMarkup) return (e.ContentStart,e.ContentEnd,false);
            var text = raw.AsSpan(e.ContentStart,e.ContentEnd-e.ContentStart);
            if (!text.StartsWith("<![CDATA[") || !text.EndsWith("]]>") || text.Length < 12 ||
                text[9..^3].Contains("]]>",StringComparison.Ordinal)) throw Invalid("混合 XML 内容不可编辑。");
            return (e.ContentStart+9,e.ContentEnd-3,true);
        }

        // Translate UTF-8 token offsets through entity expansion and XML line-end normalization.
        // Leave the original spelling of every untouched entity, whitespace and quote intact.
        int[] Positions(string text,int start,int end,bool cdata,int byteCount)
        {
            var map = new int[byteCount+1];
            int at=start, utf8=0;
            for (int i=0;i<text.Length;)
            {
                if (at>=end) throw Invalid("JSON 与 XML 位置不一致。");
                map[utf8]=position(at);
                int width = char.IsHighSurrogate(text[i]) ? 2 : 1;
                utf8+=SaveFormatDetector.Utf8.GetByteCount(text.AsSpan(i,width));
                if (!cdata && raw[at]=='&')
                {
                    int semi=raw.IndexOf(';',at,end-at);
                    if (semi<0) throw Invalid("XML 实体不完整。");
                    at=semi+1;
                }
                else if (raw[at]=='\r' && at+1<end && raw[at+1]=='\n') at+=2;
                else at+=width;
                i+=width;
            }
            if (at!=end || utf8!=byteCount) throw Invalid("JSON 字节边界不匹配。");
            map[utf8]=position(end);
            return map;
        }

        internal SaveFieldNode Json(Element e,string path,string key,string text,bool encoded=false)
        {
            var (start,end,cdata)=Content(e);
            byte[] data=SaveFormatDetector.Utf8.GetBytes(text);
            if (data.Length > 8*1024*1024) throw Invalid("单个偏好项的 JSON 超限。");
            var json=JsonSaveReader.Read(data);
            if (json.Format != SaveFormat.Json || json.Fields.Count==0) throw Invalid("JSON 类型或结构不受支持。");
            var map = encoded ? null : Positions(text,start,end,cdata,data.Length);
            var body = new Body(position(start),position(end)-position(start),data);
            SaveFieldNode Project(SaveFieldNode node)
            {
                string field=path+node.Path;
                if (node.ValueType is "Array" or "Object")
                    return tree.Branch(field,node.DisplayKey,node.ValueType,node.Children.Select(Project).ToList());
                if (!json.Slots.TryGetValue(node.Path,out var slot))
                    return tree.Leaf(field,node.DisplayKey,node.ValueType,node.RawValue,reason:"JSON 非可写标量。");
                if (encoded) wrapped.Add(field,body);
                int offset=map==null ? slot.Offset : map[slot.Offset];
                int size=map==null ? slot.Length : map[slot.Offset+slot.Length]-offset;
                return tree.Leaf(field,node.DisplayKey,node.ValueType,node.RawValue,s=>
                {
                    var (value,token)=slot.Encode(s);
                    if (encoded) return (value,token);
                    if (value==node.RawValue) return (value,bytes.AsSpan(offset,size).ToArray());
                    string tokenText = AsText(value,cdata);
                    if (!cdata && node.ValueType == "String" && bytes.AsSpan(offset,size).StartsWith(encoding.GetBytes("&quot;")))
                        tokenText = tokenText.Replace("\"","&quot;",StringComparison.Ordinal);
                    return (value,encoding.GetBytes(tokenText));
                },offset,size);
            }
            return tree.Branch(path,key,"JSON",json.Fields.Select(Project).ToList());
        }
    }

    static bool LooksJson(string text) => text.AsSpan().TrimStart() is ['{' or '[', ..];
}
