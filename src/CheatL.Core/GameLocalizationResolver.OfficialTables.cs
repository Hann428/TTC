using System.Text.Json;
using CheatL.Core.GamePacks;

namespace CheatL.Core;

public sealed partial class GameLocalizationResolver
{
    static readonly string[][] Languages = new[] { "en-US", "zh-CN", "zh-TW", "ja-JP", "ko-KR", "es-ES", "ru-RU" }
        .Select(LanguageAliases).ToArray();

    static string[]? LanguageKey(string raw)
    {
        if (raw.Length > 40) return null;
        string key = raw.ToLowerInvariant().Replace('_', '-');
        if (key == "traditional-chinese") key = "zh-tw";
        if (key == "simplified-chinese") key = "zh-cn";
        if (key.Contains('(') && key.EndsWith(')'))
            return Languages.FirstOrDefault(set => MatchesLanguage(key,set));
        return Languages.FirstOrDefault(set => set.Contains(key));
    }

    static string? DatabaseKind(string path)
    {
        var parts = path.Split('/');
        if (parts.Length < 2 || !parts[^2].Equals("data", StringComparison.OrdinalIgnoreCase)) return null;
        return parts[^1].ToLowerInvariant() switch
        {
            "system.json" => "system", "items.json" => "item", "weapons.json" => "weapon",
            "armors.json" => "armor", "skills.json" => "skill", _ => null
        };
    }

    // Scope native-language declarations to a single loose root or a single archive.
    // Untrusted filenames can only label already enumerated entries. They are never opened.
    static void ParseSource(string name, byte[] bytes, string[] aliases, NameCatalog map, Dictionary<string,string> native)
    {
        if (!ArchiveEntryPolicy.SafeName(name)) return;
        string ext = Path.GetExtension(name).ToLowerInvariant();
        string folder = name[..(name.LastIndexOf('/') + 1)];
        if (ext == ".locmeta")
        {
            if (UnrealLocresParser.TryNativeTable(bytes, out var locale, out var path))
            {
                string key = folder + path;
                if (native.TryGetValue(key, out var old) && old != locale) locale = "";
                native[key] = locale;
            }
            return;
        }
        if (ext == ".locres")
        {
            if (native.TryGetValue(name, out var locale))
            {
                if (!MatchesLanguage(locale, aliases) && !MatchesLanguage(locale, EnglishAliases)) return;
                if (Languages.Any(set => MatchesLanguage(name, set)) && !MatchesLanguage(name, LanguageKey(locale) ?? [locale])) return;
                name = locale + "/" + name;
            }
            else if (!MatchesLanguage(name, aliases) && !MatchesLanguage(name, EnglishAliases)) return;
        }
        if (DatabaseKind(name) is { } kind)
        {
            if (kind == "system") native[folder] = "";
            using var file = JsonDocument.Parse(bytes.AsMemory(bytes.AsSpan().StartsWith(SaveFiles.SaveFormatDetector.Utf8Bom) ? 3 : 0),
                new JsonDocumentOptions { MaxDepth = 32 });
            var root = file.RootElement;
            string? language = native.GetValueOrDefault(folder);
            if (kind == "system")
            {
                if (root.ValueKind != JsonValueKind.Object) return;
                language = root.TryGetProperty("locale", out var token) ? token.GetString() : null;
                if (language is { Length: > 40 } || language != null &&
                    (language.Length < 2 || language.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
                    Languages.Count(set => MatchesLanguage(language,set)) != 1))
                    return;
            }
            var entries = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            ParseDatabase(root, kind, entries);
            if (kind == "system") native[folder] = language ?? folder;
            string hint = language ?? folder;
            if (hint == "" || !MatchesLanguage(hint, aliases) && !MatchesLanguage(hint, EnglishAliases) &&
                (hint != folder || Languages.Any(set => MatchesLanguage(folder, set)))) return;
            var target = !MatchesLanguage(hint, aliases) && MatchesLanguage(hint, EnglishAliases) ? map.English : map;
            foreach (var pair in entries)
            {
                if (target.Count >= MaxEntries) break;
                target.TryAdd(pair.Key, pair.Value);
            }
            return;
        }
        ParseFile(ext, bytes, aliases, map, name);
    }

    static void ParseDatabase(JsonElement root, string kind, Dictionary<string,string> result)
    {
        if (kind == "system")
        {
            if (root.TryGetProperty("currencyUnit", out var currency))
            {
                AddNameEntry(result, "currencyUnit", currency.GetString());
                AddNameEntry(result, "system.currencyUnit", currency.GetString());
            }
            if (root.TryGetProperty("terms", out var terms))
            {
                string[] props = ["mhp", "mmp", "atk", "def", "mat", "mdf", "agi", "luk", "hit", "eva"];
                foreach (string group in new[] { "params", "basic", "commands" })
                {
                    if (!terms.TryGetProperty(group, out var names)) continue;
                    if (names.GetArrayLength() > 512) throw new InvalidDataException();
                    int index = 0;
                    foreach (var term in names.EnumerateArray())
                    {
                        AddNameEntry(result, $"terms.{group}.{index}", term.GetString());
                        if (group == "params" && index < props.Length) AddNameEntry(result, "stat_" + props[index], term.GetString());
                        index++;
                    }
                }
            }
            return;
        }
        if (root.GetArrayLength() > MaxEntries + 1) throw new InvalidDataException();
        var seen = new HashSet<int>();
        foreach (var entry in root.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Null) continue;
            if (!entry.TryGetProperty("id", out var number) || !number.TryGetInt32(out int id) || id <= 0 ||
                !seen.Add(id) || !entry.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                throw new InvalidDataException();
            AddNameEntry(result, $"{kind}_{id}", name.GetString());
        }
    }

    static void ReadTranslations(string text, string[] aliases, Dictionary<string,string> local, Dictionary<string,string> english)
    {
        using var lines = new StringReader(text);
        Dictionary<string,string>? selected = null;
        string? old = null;
        while (lines.ReadLine() is { } raw)
        {
            if (raw.Length > 8192) throw new InvalidDataException();
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (!char.IsWhiteSpace(raw[0]))
            {
                if (old != null) throw new InvalidDataException();
                selected = null;
                var words = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (words is ["translate", var lang, "strings:"] && LanguageKey(lang) is { } tag)
                    selected = aliases.SequenceEqual(tag) ? local : tag.SequenceEqual(EnglishAliases) ? english : null;
                continue;
            }
            if (selected == null) continue;
            if (!line.StartsWith(old == null ? "old " : "new ", StringComparison.Ordinal)) throw new InvalidDataException();
            string literal = line[4..].Trim();
            if (literal.Length < 2 || literal[0] is not ('"' or '\'') || literal[^1] != literal[0])
                throw new InvalidDataException();
            for (int i = 1; i < literal.Length - 1; i++)
                if (literal[i] == '\\') i++;
                else if (literal[i] == literal[0]) throw new InvalidDataException();
            string value = Unescape(literal.AsSpan(1, literal.Length-2)) ?? throw new InvalidDataException();
            if (old == null) old = value;
            else
            {
                if (!value.Contains('[') && !old.Contains('[') && !old.Contains('{')) AddNameEntry(selected, old, value);
                old = null;
            }
        }
        if (old != null) throw new InvalidDataException();
    }

    // Language can occur anywhere in a key path. Never promote a foreign leaf or
    // collapse two namespaces that happen to use the same terminal key.
    static void AddPath(string[] path, string value, string[] aliases, Dictionary<string,string>? plain,
        Dictionary<string,string> local, Dictionary<string,string> english)
    {
        var target = plain;
        var keys = new List<string>();
        bool tagged = false;
        foreach (var part in path)
        {
            if (LanguageKey(part) is { } language)
            {
                if (tagged) return;
                tagged = true;
                target = language.SequenceEqual(aliases) ? local : language.SequenceEqual(EnglishAliases) ? english : null;
            }
            else keys.Add(part);
        }
        if (target == null || keys.Count == 0) return;
        if (tagged && keys.Count == 1)
            UnityAssetLocalizationLoader.AddLocalizedTerm(target,keys[0],value,MaxEntries);
        else AddNameEntry(target, string.Join('.', keys), value);
    }

    static void FlattenJson(JsonElement root, string[] aliases, Dictionary<string,string>? plain,
        Dictionary<string,string> local, Dictionary<string,string> english)
    {
        int remaining = MaxEntries * 4;
        void Walk(JsonElement node, string[] path)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in node.EnumerateArray())
                {
                    if (--remaining < 0) throw new InvalidDataException();
                    if (row.ValueKind != JsonValueKind.Object) continue;
                    if (!(row.TryGetProperty("key", out var id) || row.TryGetProperty("id", out id))
                        || id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: >0 and <=96 } key) continue;
                    var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var column in row.EnumerateObject())
                    {
                        if (!columns.Add(column.Name) || --remaining < 0) throw new InvalidDataException();
                        if (column.Value.ValueKind == JsonValueKind.String && LanguageKey(column.Name) != null)
                            AddPath([key, column.Name],column.Value.GetString()!,aliases,null,local,english);
                        else if (column.Name is "translations" or "values" && column.Value.ValueKind == JsonValueKind.Object)
                            Walk(column.Value,[key]);
                    }
                }
                return;
            }
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in node.EnumerateObject())
            {
                if (--remaining < 0 || !keys.Add(item.Name)) throw new InvalidDataException();
                if (item.Name.Length is 0 or > 96) continue;
                string[] next = [..path, item.Name];
                if (item.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) Walk(item.Value, next);
                else if (item.Value.ValueKind == JsonValueKind.String)
                    AddPath(next, item.Value.GetString()!, aliases, plain, local, english);
            }
        }
        Walk(root, []);
    }

    static void ReadPaths(string text, bool toml, string[] aliases, Dictionary<string,string>? plain,
        Dictionary<string,string> local, Dictionary<string,string> english)
    {
        using var lines = new StringReader(text);
        var parents = new Stack<(int Indent, string Name)>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] section = [];
        int? childIndent = null;
        static string Key(string s)
        {
            s = s.Trim();
            if (s.Length >= 2 && s[0] is '"' or '\'' && s[0] == s[^1]) s = s[1..^1];
            if (s.Length is 0 or > 96 || s.Any(c => !char.IsLetterOrDigit(c) && c is not ('_' or '-' or ' ')))
                throw new InvalidDataException();
            return s;
        }
        while (lines.ReadLine() is { } line)
        {
            if (line.Length > 8192 || line.Contains('\t')) throw new InvalidDataException();
            string raw = line.TrimStart();
            int indent = line.Length - raw.Length;
            char quote = '\0';
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (quote == '"' && ch == '\\') { i++; continue; }
                if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
                if (ch == '#') { raw = raw[..i]; break; }
                if (ch is '"' or '\'' && (i == 0 || char.IsWhiteSpace(raw[i-1]) || raw[i-1] is '=' or ':' or '[' or '.')) quote = ch;
            }
            if (quote != '\0') throw new InvalidDataException();
            raw = raw.TrimEnd();
            if (raw.Length == 0 || !toml && raw == "---" && keys.Count == 0) continue;
            if (toml && raw.StartsWith('[') && raw.EndsWith(']'))
            {
                section = raw[1..^1].Split('.').Select(Key).ToArray();
                if (section.Length > 20) throw new InvalidDataException();
                continue;
            }
            int sep = raw.IndexOf(toml ? '=' : ':');
            if (sep <= 0) throw new InvalidDataException();
            string[] name = raw[..sep].Split('.').Select(Key).ToArray();
            string val = raw[(sep+1)..].Trim();
            if (!toml)
            {
                while (parents.TryPeek(out var parent) && parent.Indent >= indent) parents.Pop();
                if (parents.Count == 0 && indent != 0 || childIndent is int prev && indent > prev)
                    throw new InvalidDataException();
                childIndent = val.Length == 0 ? null : indent;
                section = parents.Reverse().Select(x => x.Name).ToArray();
            }
            string[] path = [..section, ..name];
            if (path.Length > 24 || keys.Count >= MaxEntries || !keys.Add(string.Join('.', path))) throw new InvalidDataException();
            if (!toml && val.Length == 0)
            {
                parents.Push((indent, string.Join('.', name)));
                continue;
            }
            if (val.Length == 0 || val[0] is '&' or '*' or '!' or '{' or '[' or '|' or '>') throw new InvalidDataException();
            if (val.StartsWith('"')) val = JsonSerializer.Deserialize<string>(val) ?? throw new InvalidDataException();
            else if (val.StartsWith('\''))
            {
                if (val.Length < 2 || !val.EndsWith('\'')) throw new InvalidDataException();
                val = val[1..^1].Replace("''","'");
            }
            else if (toml || val is "true" or "false" or "null" or "~") continue;
            AddPath(path, val, aliases, plain, local, english);
        }
    }
}
