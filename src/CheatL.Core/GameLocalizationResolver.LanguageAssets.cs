using System.Text;
using System.Text.Json;

namespace CheatL.Core;

public sealed partial class GameLocalizationResolver
{
    static readonly string[] EnglishAliases = LanguageAliases("en-US");

    internal static bool IsLanguageAsset(string path)
    {
        string lower = path.ToLowerInvariant();
        return lower.Contains("i2lang") || lower.Contains("i2loc") || lower.Contains("keyvalue")
            || lower.Contains("key-value") || lower.Contains("key_value") || lower.Contains("language") || lower.Contains("localiz")
            || lower.Contains("strings") || lower.Contains("lang/") || lower.Contains("i18n/");
    }

    // Treat locale names as labels, not arbitrary substrings or script instructions.
    static int LocaleColumn(string[] labels, string[] aliases)
    {
        string[] normalized = labels.Select(s => s.Trim().ToLowerInvariant().Replace('_','-')).ToArray();
        int exact = Array.FindIndex(normalized,s => aliases.Contains(s) && s.Contains('-'));
        if (exact >= 0) return exact;
        return Array.FindIndex(normalized,s => MatchesLanguage(s,aliases));
    }

    static void ParseLanguageAsset(string ext, string text, string? origin, string[] aliases,
        Dictionary<string,string> local, Dictionary<string,string> english)
    {
        if (text.Contains('\0')) return;
        bool current = origin != null && MatchesLanguage(origin,aliases);
        bool secondary = !current && origin != null && MatchesLanguage(origin,EnglishAliases);
        Dictionary<string,string>? plain = current ? local : secondary ? english : null;
        void Term(string key, string? value, Dictionary<string,string>? destination)
        {
            if (destination == null || string.IsNullOrWhiteSpace(value)) return;
            UnityAssetLocalizationLoader.AddLocalizedTerm(destination,key,value,MaxEntries);
        }
        void Row(string key, string[] values, int target, int fallback)
        {
            if ((uint)target < values.Length) Term(key,values[target],local);
            if ((uint)fallback < values.Length && fallback!=target) Term(key,values[fallback],english);
        }

        string first = text.TrimStart();
        if (ext==".json" || (ext==".txt" && first.StartsWith('{')))
        {
            using var doc=JsonDocument.Parse(text,new JsonDocumentOptions { MaxDepth=24, AllowTrailingCommas=true, CommentHandling=JsonCommentHandling.Skip });
            var root=doc.RootElement;
            if (root.ValueKind==JsonValueKind.Object && root.TryGetProperty("mSource",out var source)) root=source;
            if (root.ValueKind==JsonValueKind.Object && root.TryGetProperty("mTerms",out var terms))
            {
                if (!root.TryGetProperty("mLanguages",out var langs) || langs.GetArrayLength() is 0 or > 64 ||
                    terms.GetArrayLength()>MaxEntries) return;
                var titles=langs.EnumerateArray().Select(l=>l.ValueKind==JsonValueKind.String ? l.GetString()! :
                    l.TryGetProperty("Code",out var code) && !string.IsNullOrEmpty(code.GetString()) ? code.GetString()! :
                    l.TryGetProperty("Name",out var name) ? name.GetString()! : "").ToArray();
                if (titles.Any(string.IsNullOrWhiteSpace)) return;
                int col=LocaleColumn(titles,aliases), en=LocaleColumn(titles,EnglishAliases);
                foreach (var term in terms.EnumerateArray())
                {
                    if (!term.TryGetProperty("Term",out var k) || k.GetString() is not { } key ||
                        !term.TryGetProperty("Languages",out var vals) || vals.GetArrayLength()!=titles.Length)
                        throw new InvalidDataException();
                    Row(key,vals.EnumerateArray().Select(x=>x.GetString()??"").ToArray(),col,en);
                }
                return;
            }
            if (plain!=null) ParseJsonBytes(StrictUtf8.GetBytes(text),plain);
            if (root.ValueKind is JsonValueKind.Object or JsonValueKind.Array) FlattenJson(root,aliases,plain,local,english);
            return;
        }

        int lineEnd=first.IndexOfAny(['\r','\n']);
        var line=first.AsSpan(0,lineEnd<0 ? first.Length : lineEnd);
        if (ext is ".csv" or ".tsv" || ext==".txt" && line.IndexOfAny(',', ';','\t')>=0 && !line.Contains('='))
        {
            char delimiter=ext==".tsv" || line.Contains('\t') ? '\t' : line.Contains(';') ? ';' : ',';
            using var rows=ReadColumns(first,delimiter).GetEnumerator();
            if (!rows.MoveNext()) return;
            string[] headings=rows.Current;
            int id=Array.FindIndex(headings,h=>h.Trim().ToLowerInvariant() is "id" or "key" or "keys" or "sid" or "token" or "term" or "stringid" or "identifier" or "msgid");
            if (id<0 && (headings[0].Length==0 || origin==null || IsLanguageAsset(origin))) id=0;
            if (headings.Length > 96 || headings.Select(h => h.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != headings.Length)
                return;
            int target=LocaleColumn(headings,aliases), en=LocaleColumn(headings,EnglishAliases);
            int value=Array.FindIndex(headings,h=>h.Trim().ToLowerInvariant() is "text" or "value" or "translation");
            if (id<0 || id==target || id==en || target<0 && en<0 && (plain==null || value<0)) return;
            int count=0;
            while (rows.MoveNext())
            {
                var cells=rows.Current;
                if (cells.Length!=headings.Length || ++count>MaxEntries) throw new InvalidDataException();
                Row(cells[id],cells,target,en);
                if (target<0 && en<0 && value>=0) Term(cells[id],cells[value],plain);
            }
            return;
        }
        if (ext==".txt")
        {
            if (plain!=null) ParsePairs(new StringReader(first),plain,false);
            return;
        }
        if (ext == ".toml" || ext is ".yaml" or ".yml" && !first.Contains("mTerms:") &&
            !first.Contains("- Key:") && !first.Contains("- key:") && !first.Contains("m_Key:"))
            ReadPaths(text, ext == ".toml", aliases, plain, local, english);
        else ReadYaml(first,aliases,plain,local,english);
    }

    static IEnumerable<string[]> ReadColumns(string text,char delimiter)
    {
        int pos=0;
        var cells=new List<string>();
        var cell=new StringBuilder();
        while (pos<text.Length)
        {
            if (cells.Count==0 && text[pos] is '\r' or '\n') { pos++; continue; }
            cell.Clear();
            if (text[pos]=='"')
            {
                pos++;
                while (true)
                {
                    if (pos>=text.Length || cell.Length>65536) throw new InvalidDataException();
                    char ch=text[pos++];
                    if (ch!='"') { cell.Append(ch); continue; }
                    if (pos>=text.Length || text[pos]!='"') break;
                    cell.Append('"');
                    pos++;
                }
                while (pos<text.Length && text[pos]==' ') pos++;
            }
            else while (pos<text.Length && text[pos]!=delimiter && text[pos] is not ('\r' or '\n'))
            {
                if (text[pos]=='"' || cell.Length>65536) throw new InvalidDataException();
                cell.Append(text[pos++]);
            }
            if (cells.Count>=128) throw new InvalidDataException();
            cells.Add(cell.ToString());
            if (pos<text.Length && text[pos]==delimiter)
            {
                if (++pos<text.Length) continue;
                cells.Add("");
            }
            if (pos<text.Length && text[pos] is not ('\r' or '\n')) throw new InvalidDataException();
            yield return cells.ToArray();
            cells.Clear();
        }
    }


    // Restricted Unity text export. Never follow YAML references, tags or external files.
    static void ReadYaml(string text, string[] aliases, Dictionary<string,string>? plain,
        Dictionary<string,string> local, Dictionary<string,string> english)
    {
        static string Literal(string value)
        {
            value=value.Trim();
            if (value.Length>4096 || value.Length>0 && value[0] is '&' or '*' or '!' or '|' or '>') throw new InvalidDataException();
            if (value.StartsWith('"')) return JsonSerializer.Deserialize<string>(value) ?? "";
            if (value.StartsWith('\''))
            {
                if (value.Length<2 || !value.EndsWith('\'')) throw new InvalidDataException();
                return value[1..^1].Replace("''","'");
            }
            int comment=value.IndexOf(" #",StringComparison.Ordinal);
            return comment<0 ? value : value[..comment];
        }
        var langs=new List<string>();
        var rows=new List<(string Key,List<string> Values)>();
        bool inHeaders=false, inValues=false;
        string? pending=null;
        using var lines=new StringReader(text);
        while (lines.ReadLine() is { } raw)
        {
            string s=raw.Trim();
            if (s.Length==0 || s[0] is '#' or '%') continue;
            if (s.StartsWith("---",StringComparison.Ordinal))
            {
                if (rows.Count!=0 || langs.Count!=0) throw new InvalidDataException();
                continue;
            }
            bool item=s=="-" || s.StartsWith("- ",StringComparison.Ordinal);
            if (item) s=s[1..].TrimStart();
            int split=s.IndexOf(':');
            string key=split<0 ? "" : s[..split].Trim(), tail=split<0 ? "" : s[(split+1)..].Trim();
            if (key=="mLanguages") { inHeaders=true; inValues=false; continue; }
            if (key=="mTerms") { inHeaders=false; inValues=false; continue; }
            if (item && key=="Term")
            {
                if (rows.Count>=MaxEntries) throw new InvalidDataException();
                rows.Add((Literal(tail),[]));
                inHeaders=false;
                inValues=false;
            }
            else if (inHeaders && item && key=="Name")
            {
                if (langs.Count>=64) throw new InvalidDataException();
                langs.Add(Literal(tail));
            }
            else if (inHeaders && key=="Code" && langs.Count>0 && tail.Length>0)
                langs[^1]=Literal(tail);
            else if (key=="Languages" && rows.Count!=0) inValues=true;
            else if (inValues && item)
            {
                if (rows[^1].Values.Count>=64) throw new InvalidDataException();
                rows[^1].Values.Add(Literal(s));
            }
            else
            {
                inValues=false;
                if (plain==null || rows.Count!=0 || inHeaders) continue;
                if (key is "Key" or "key" or "m_Key") pending=Literal(tail);
                else if (pending!=null && key is "Value" or "value" or "m_Value")
                {
                    UnityAssetLocalizationLoader.AddLocalizedTerm(plain,pending,Literal(tail),MaxEntries);
                    pending=null;
                }
                else if (!item && split>0 && tail.Length>0 && !key.StartsWith("m_",StringComparison.Ordinal))
                    UnityAssetLocalizationLoader.AddLocalizedTerm(plain,Literal(key),Literal(tail),MaxEntries);
            }
        }
        int col=LocaleColumn(langs.ToArray(),aliases), en=LocaleColumn(langs.ToArray(),EnglishAliases);
        foreach (var (key,values) in rows)
        {
            if (values.Count!=langs.Count) throw new InvalidDataException();
            if (col>=0) UnityAssetLocalizationLoader.AddLocalizedTerm(local,key,values[col],MaxEntries);
            if (en>=0 && col!=en) UnityAssetLocalizationLoader.AddLocalizedTerm(english,key,values[en],MaxEntries);
        }
    }
}
