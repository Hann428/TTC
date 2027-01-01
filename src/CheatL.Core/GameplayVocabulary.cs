using System.Text;

namespace CheatL.Core;

// Display only. These names do not change discovery, ownership or write eligibility.
internal static class GameplayVocabulary
{
    static readonly Dictionary<string, string[]> Names = new(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> FieldRoots = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, string[]> Modifiers = new(StringComparer.OrdinalIgnoreCase);

    static GameplayVocabulary()
    {
        Load("GameplayVocabulary", 1);
        Load("GameplayRoots", 0);
        Load("GameplayFieldRoots", 0);
    }

    static void Load(string resource, int start)
    {
        using var stream = typeof(GameplayVocabulary).Assembly.GetManifestResourceStream("CheatL." + resource + ".tsv")!;
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        while (reader.ReadLine() is { } line)
        {
            var cells = line.Split('\t');
            if (cells.Length != start + 8 || cells.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("Invalid localized gameplay vocabulary");
            var labels = cells[(start + 1)..];
            var keys = cells[start];
            if (keys.StartsWith('@'))
            {
                foreach (string key in keys[1..].Split(','))
                    Modifiers.Add(key, labels);
                continue;
            }
            if (resource == "GameplayFieldRoots")
            {
                foreach (string key in keys.Split(','))
                {
                    string token = Compact(key);
                    if (Names.TryAdd(token, labels)) FieldRoots.Add(token);
                }
                continue;
            }
            // Specific display terms such as satiety take priority over their broader ontology family.
            foreach (string key in keys.Split(',').Concat(labels))
                Names[Compact(key)] = labels;
            if (start == 1)
                Names[Compact(cells[0])] = labels;
        }
    }

    // Only an explicit field translation can outrank a composed qualifier. Broad
    // ontology aliases such as movement speed must not hide "walk" or "sprint".
    internal static string? FieldRootTitle(string token) => FieldRoots.Contains(token) ? Names[token][0] : null;

    static string Compact(string key) => string.Concat(key.Normalize(NormalizationForm.FormKC)
        .Where(c => c is not (' ' or '_' or '-')));

    static bool IsShortcut(string text)
    {
        string shortcut = text.Replace(" ", "", StringComparison.Ordinal).Replace("+", "", StringComparison.Ordinal)
            .ToLowerInvariant();
        foreach (var prefix in new[] { "ctrl", "alt", "shift" })
            if (shortcut.StartsWith(prefix, StringComparison.Ordinal)) shortcut = shortcut[prefix.Length..];
        if (shortcut is "pageup" or "pagedown" or "home" or "insert" or "end" or "delete") return true;
        if (shortcut.StartsWith('f') && shortcut.Length <= 3 && int.TryParse(shortcut[1..], out int fn))
            return fn is >= 1 and <= 24;
        return shortcut.StartsWith("num", StringComparison.Ordinal) && shortcut.Length == 4 &&
               (char.IsAsciiDigit(shortcut[3]) || shortcut[3] is '-' or '.' or '*' or '/');
    }

    // Only compose labels if all the content words are known. Preserve case on
    // literal abbreviations (e.g. AP) without assigning them a specific meaning.
    static string? Compose(string key, int language, string? languageCode)
    {
        if (key.Length is 0 or > 96 ||
            key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (' ' or '_' or '-'))) return null;
        var parts = new List<string>();
        int start = -1;
        for (int i = 0; i <= key.Length; i++)
        {
            char c = i == key.Length ? '\0' : key[i];
            bool word = char.IsAsciiLetterOrDigit(c);
            if (start >= 0 && (!word || char.IsAsciiDigit(c) != char.IsAsciiDigit(key[i-1])
                || (char.IsAsciiLetterUpper(c) && (char.IsAsciiLetterLower(key[i-1])
                    || (i+1 < key.Length && char.IsAsciiLetterLower(key[i+1]))))))
            {
                parts.Add(key[start..i]);
                start = -1;
            }
            if (word && start == -1) start = i;
        }
        if (parts.Count is 0 or > 12 || parts.Any(x => x.ToLowerInvariant() is
            "hud" or "ui" or "tooltip" or "network" or "online" or "multiplayer")) return null;
        var labels = new List<string>();
        int translated = 0;
        for (int i = 0; i < parts.Count;)
        {
            string? found = null;
            int take = Math.Min(parts.Count - i, 5);
            for (; take >= 1; take--)
            {
                string combined = string.Concat(parts.GetRange(i, take));
                if (Names.TryGetValue(combined, out var word) || Modifiers.TryGetValue(combined, out word))
                {
                    found = word[language];
                    break;
                }
            }
            string part = parts[i];
            if (found == null)
            {
                take = 1;
                found = TrainerFieldLocalization.GlossaryToken(part.ToLowerInvariant(), languageCode);
            }
            if (found != null)
            {
                translated++;
                labels.Add(found);
            }
            else if ((part.Length <= 4 && part.All(char.IsAsciiDigit)) ||
                (part.Length <= 5 && part.All(char.IsAsciiLetterUpper)))
                labels.Add(part);
            else return null;
            i += take;
        }
        if (translated == 0) return null;
        return string.Join(language is 0 or 1 or 3 ? "" : " · ", labels);
    }

    // Retain literal qualifiers; never guess an expansion for a title or a name.
    static string? Qualified(string key, int language, string? languageCode)
    {
        if (key.Length is < 3 or > 96 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (' ' or '-' or '_')))
            return null;
        foreach (var blocked in new[] { "online", "network", "multiplayer", "tooltip", "hud", "unknown", "opaque" })
            if (key.Contains(blocked, StringComparison.OrdinalIgnoreCase)) return null;
        string? Term(string s) => Names.TryGetValue(Compact(s),out var names)
            ? names[language] : Compose(s,language,languageCode);
        static bool Name(string s) => s.Length is >= 2 and <= 36 && char.IsAsciiLetterUpper(s[0])
            && s.Split(' ').All(x => x.Length != 0 && (char.IsAsciiLetterUpper(x[0]) || x.All(char.IsAsciiDigit)));
        int divider = key.IndexOf(" - ",StringComparison.Ordinal);
        if (divider > 0 && Name(key[..divider]) && Term(key[(divider+3)..]) is { } action)
            return key[..divider] + " · " + action;
        foreach (var suffix in new[] { " AOB Script", " Trainer", " Multiplier", " Orbs", " Tickets" })
            if (key.EndsWith(suffix,StringComparison.OrdinalIgnoreCase) && Name(key[..^suffix.Length])
                && Term(suffix.Trim()) is { } term)
                return key[..^suffix.Length]+" · "+term;
        foreach (var tail in new[] { "EXP", "HP", "MP" })
            if (key.EndsWith(tail,StringComparison.Ordinal) && key.Length-tail.Length is >=2 and <=5
                && key[..^tail.Length].All(char.IsAsciiLetterUpper) && Term(tail) is { } label)
                return key[..^tail.Length]+" · "+label;
        if (key.EndsWith(" v2",StringComparison.OrdinalIgnoreCase) && Term(key[..^3].Trim()) is { } tagged)
            return tagged+" · v2";
        foreach (var verb in new[] { "Infinite", "Edit" })
        {
            if (!key.StartsWith(verb+" ",StringComparison.OrdinalIgnoreCase) || Term(verb) is not { } op) continue;
            string rest=key[(verb.Length+1)..];
            // A verb alone does not establish a field. Require an independently
            // understood measure, preserving the original qualified name.
            int space=rest.LastIndexOf(' ');
            if (space>0 && Name(rest[..space]) && Term(rest[(space+1)..]) is { } unit)
                return op+" · "+rest[..space]+" · "+unit;
        }
        // A qualified phrase is useful only when an independently meaningful term
        // survives. Keep the opaque part verbatim, including capitalization.
        foreach (var (prefix, token) in LeadingTerms)
        {
            if (!key.StartsWith(prefix,StringComparison.Ordinal) || !Name(key[prefix.Length..])) continue;
            if (Term(token) is { } text) return text + " · " + key[prefix.Length..];
        }
        foreach (var (literal, token) in PhraseTerms)
        {
            int at = key.IndexOf(literal,StringComparison.OrdinalIgnoreCase);
            if (at < 0 || (at > 0 && key[at-1] != ' ') ||
                (at+literal.Length < key.Length && key[at+literal.Length] != ' ')) continue;
            if (Term(token) is { } translation)
                return string.Join(" · ", new[] {key[..at].Trim(),translation,key[(at+literal.Length)..].Trim()}
                    .Where(part => part.Length > 0));
        }
        foreach (var (suffix, token) in TrailingTerms)
        {
            if (!key.EndsWith(suffix,StringComparison.Ordinal) || !Name(key[..^suffix.Length])) continue;
            if (Term(token) is { } text) return key[..^suffix.Length] + " · " + text;
        }
        if (key.Length > 4 && key.EndsWith("Pre",StringComparison.Ordinal)
            && Term(key[..^3].TrimEnd('_')) is { } labelBefore)
            return (key == "MovePre" ? Term("movementAction") : labelBefore) + " · Pre";
        if (key.StartsWith("NFOV",StringComparison.Ordinal) && key.Length > 4 && key[4..].All(char.IsAsciiDigit))
            return "N · " + Term("fov") + " · " + key[4..];
        if (key.StartsWith("MoveEncumEffect",StringComparison.Ordinal) && Name(key[15..]))
            return Term("moveEncumEffect") + " · " + key[15..];
        return null;
    }

    static readonly (string Affix,string Root)[] LeadingTerms =
    [
        ("EnableInfinite","infiniteAmount"), ("Enable","enableToggle"), ("Infinite ","infiniteAmount"),
        ("Time Since ","timeSince"), ("Enhancement Without ","enhancementWithout"),
        ("Always Legendary ","alwaysLegendary"), ("Current","currentValue"), ("Render","render")
    ];
    static readonly (string Affix,string Root)[] TrailingTerms =
    [
        (" Freeze Time","freezeTime"), (" Injector","injector"), (" Damage Manager","damageManager"),
        (" Invincible","invincible"), ("Edit","editValue"), ("Locked","locked"), ("Coin","coin"),
        ("Skill","skill"), ("Exp","experiencePoints"), ("Mul","fieldFactor"), ("Mtp","fieldFactor"),
    ];
    static readonly (string Affix,string Root)[] PhraseTerms =
    [
        ("Camera Info","cameraInfo"), ("camera writes","cameraWrites"), ("1 hit kills","oneHitKill"),
        ("Enemy Units","enemyUnits"), ("Level","progressLevel"), ("Auto Assemble script","assemblyScript"),
        ("Get xx item on drop","itemOnDrop")
    ];

    // Describe only the recognizable notation. Do not infer the meaning of the prefix
    // or give a processor register or a fragment of bytes a gameplay role.
    static string? Notation(string text, int language)
    {
        if (text.Length == 5 && text[..2].All(char.IsAsciiLetter) &&
            (text[..2].All(char.IsAsciiLetterLower) && text[2..].All(char.IsAsciiLetterUpper) ||
             text[..2].All(char.IsAsciiLetterUpper) && text[2..].All(char.IsAsciiLetterLower)) &&
            text[2..].ToUpperInvariant() is "EAX" or "EBX" or "ECX" or "EDX" or "ESI" or "EDI" or "ESP" or "EBP")
            return text + " · " + Names["registerName"][language] + " " + text[2..].ToUpperInvariant();
        if (text.Length < 11 || !text.Contains(' ')) return null;
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 4 or > 32 || parts.Count(x => x.Length == 2 && x.All(char.IsAsciiHexDigit)) < 3)
            return null;
        if (parts.All(x => x.Length == 2 && (x.All(char.IsAsciiHexDigit) || x[0] == 's' && char.IsAsciiDigit(x[1]))))
            return Names["bytePattern"][language] + " · " + text;
        return null;
    }

    internal static string? Lookup(string raw, string? languageCode, bool compose = true)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 160)
            return null;
        int language = TrainerFieldLocalization.NormalizeLanguage(languageCode) switch
        {
            "zh-TW" => 1,
            "en-US" => 2,
            "ja-JP" => 3,
            "ko-KR" => 4,
            "ru-RU" => 5,
            "es-ES" => 6,
            _ => 0
        };
        var key = raw.Trim();
        if (Notation(key, language) is { } notation) return notation;
        if (key.StartsWith("Num - - ", StringComparison.OrdinalIgnoreCase)) key = key[8..];
        if (key.Equals("Daytime -1 Hour", StringComparison.OrdinalIgnoreCase)) key = "daytimeMinusOneHour";
        int dash = key.IndexOf(" - ", StringComparison.Ordinal);
        if (dash is > 0 and <= 18 && IsShortcut(key[..dash])) key = key[(dash + 3)..];
        if (key.Length > 2 && key[1] == '_' && key[0] is 'm' or 'k' or 's' or 'g')
            key = key[2..];
        if (key.Length > 2 && key[0] is 'i' or 'b' or 'f' or 'u' or 'n' or 'p' && (char.IsUpper(key[1]) || key[0]=='b' && char.IsAsciiDigit(key[1])))
            key = key[1..];
        if (key.Length > 1 && key[0] == '@' && key[1] != '@') key = key[1..];
        if (dash > 0 && key.StartsWith("Edit ",StringComparison.Ordinal) && IsShortcut(raw.Trim()[..dash])
            && key.Length is > 5 and <= 36 && char.IsAsciiLetterUpper(key[5]) && key[5..].All(char.IsAsciiLetter)
            && !Names.ContainsKey(key[5..]) && !key.Contains("unknown",StringComparison.OrdinalIgnoreCase)
            && key[5..].ToLowerInvariant() is not ("online" or "network" or "multiplayer" or "opaque" or "hud" or "ui"))
            return Names["editValue"][language] + " · " + key[5..];
        string token;
        try
        {
            token = Compact(key);
        }
        catch (ArgumentException) { return null; }
        if (Names.TryGetValue(token, out var labels))
            return labels[language];

        // Exact token boundaries only. Keep UI and online labels separate from
        // gameplay labels and never infer editability from a translated word.
        if (key.StartsWith("UI", StringComparison.Ordinal) && key.Length > 3 && char.IsAsciiLetter(key[2])
            && Names.TryGetValue(key[2..],out var caption))
            return Names["userInterface"][language] + " · " + caption[language];
        if (key.EndsWith(" - Online", StringComparison.OrdinalIgnoreCase) && key.Length > 9)
        {
            string root = Compact(key[..^9]);
            if (root.Equals("timer", StringComparison.OrdinalIgnoreCase)) root = "gameTimer";
            if ((root.Equals("gameTimer", StringComparison.OrdinalIgnoreCase) ||
                root.Equals("timerStop", StringComparison.OrdinalIgnoreCase) ||
                root.Equals("stopTimer", StringComparison.OrdinalIgnoreCase)) && Names.TryGetValue(root, out var time))
                return time[language] + " · " + Names["onlineMode"][language];
        }

        // A modifier is considered only when the entire remainder is a known field.
        foreach (var (prefix, words) in Modifiers)
        {
            bool suffix = prefix is "multiplier" or "mul" or "mtp";
            if (suffix ? !token.EndsWith(prefix, StringComparison.OrdinalIgnoreCase)
                       : !token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            string rest = suffix ? token[..^prefix.Length] : token[prefix.Length..];
            if (!Names.TryGetValue(rest, out var target))
                continue;
            string join = language is 0 or 1 or 3 ? "" : " · ";
            return suffix ? target[language] + join + words[language] : words[language] + join + target[language];
        }
        return compose ? Compose(key, language, languageCode) ?? Qualified(key, language, languageCode) : null;
    }
}
