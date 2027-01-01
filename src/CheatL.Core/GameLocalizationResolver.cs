using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Xml;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CheatL.Core.SaveFiles;
using CheatL.Core.GamePacks;

namespace CheatL.Core;

/// <summary>
/// Cross-game generic, strictly read-only loader for official localization name tables shipped inside
/// a game's installation directory (loose multilingual files or ZIP data archives).
/// Resolves internal string IDs (e.g. unit/hero/item/artifact keys) into the player's chosen language
/// without any game-specific hardcoding.
/// </summary>
public sealed partial class GameLocalizationResolver
{
    public static readonly GameLocalizationResolver Empty = new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    const int MaxEntries = 32_768;
    const int MaxArchiveBytes = 64 * 1024 * 1024;
    const int MaxSingleFileBytes = 4 * 1024 * 1024;
    const int MaxFilesToParse = 32;
    const int MaxValueLength = 48;

    static readonly ConcurrentDictionary<string, GameLocalizationResolver> Cache = new(StringComparer.OrdinalIgnoreCase);

    readonly Dictionary<string, string> exactNames;

    internal sealed class NameCatalog() : Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
    {
        public readonly Dictionary<string,string> English = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<GodotNameTable> Optimized = [];
        public int HashedEntries;
    }

    readonly GameLocalizationResolver? fallback;
    GameLocalizationResolver(Dictionary<string, string> exactNames)
    {
        this.exactNames = exactNames;
        if (exactNames is NameCatalog { English.Count: >0 } current)
            fallback = new GameLocalizationResolver(current.English);
    }

    public int Count => exactNames.Count + (exactNames is NameCatalog c ? c.HashedEntries : 0) + (fallback?.Count ?? 0);

    string? Lookup(string key)
    {
        if (exactNames.TryGetValue(key, out string? hit)) return hit;
        if (exactNames is NameCatalog c)
            foreach (var table in c.Optimized)
                if (table.Lookup(key) is { } text)
                {
                    var checkedName = new Dictionary<string,string>();
                    AddNameEntry(checkedName,key,text);
                    if (checkedName.TryGetValue(key,out hit)) return hit;
                }
        return null;
    }

    public string? Resolve(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId) || rawId.Length > 256) return null;
        string key = rawId.Trim();
        if (key.StartsWith('$') && key.Length > 1) key = key[1..];
        string? hit;
        if ((hit=Lookup(key)) != null) return hit;
        string spaced = SplitIdentifierToSpacedWords(key);
        if (spaced.Length > 0 && !string.Equals(spaced, key, StringComparison.Ordinal) && (hit=Lookup(spaced)) != null) return hit;
        if ((hit=Lookup(key + "_name")) != null) return hit;
        if ((hit=Lookup(key + ".name")) != null) return hit;
        if ((hit=Lookup("name_" + key)) != null) return hit;
        foreach (string addPrefix in new[] { "action_", "item_", "spell_", "skill_", "unit_", "hero_" })
        {
            if ((hit=Lookup(addPrefix + key)) != null) return hit;
        }
        foreach (string prefix in new[] { "item_", "action_", "spell_", "unit_", "hero_", "misc_", "weapon_", "armor_", "equip_" })
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && key.Length > prefix.Length)
            {
                string trimmed = key[prefix.Length..];
                if ((hit=Lookup(trimmed)) != null) return hit;
                string trimmedSpaced = SplitIdentifierToSpacedWords(trimmed);
                if (trimmedSpaced.Length > 0 && !string.Equals(trimmedSpaced, trimmed, StringComparison.Ordinal) && (hit=Lookup(trimmedSpaced)) != null) return hit;
                if ((hit=Lookup(trimmed + "_name")) != null) return hit;
            }
        }
        return fallback?.Resolve(rawId);
    }

    static string SplitIdentifierToSpacedWords(string key)
    {
        if (key.Length < 3 || key.Contains(' ')) return key;
        var sb = new StringBuilder(key.Length + 8);
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (c is '_' or '-')
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                continue;
            }
            if (i > 0 && char.IsUpper(c) && (char.IsLower(key[i - 1])
                || (i + 1 < key.Length && char.IsLower(key[i + 1]) && char.IsUpper(key[i - 1]))))
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            }
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    // Attribute IDs have a different namespace from inventory, action and spell names.
    // Require a resource/stat context and keep exact adapter labels and unknown paths intact.
    public string? ResolveAttribute(EngineAttribute field)
    {
        if (Count == 0 || field.Type == "Bool" || field.Meaning?.Basis == "adapter_contract"
            || field.Name.Length is 0 or > 512 || field.SourceName.Length > 512) return null;
        string path = field.SourceName.Length > 0 ? field.SourceName : field.Name;
        if (path.Length == 0 || path.Any(char.IsControl)) return null;
        string? Look(string key) => Lookup(key)
            ?? Lookup(key + "_name") ?? Lookup(key + ".name");
        string[] parts = path.Split(['.', ':', '/', '[', ']'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return null;
        string id = parts[^1].Trim('\'', '"', '$');
        if (parts.Length > 1 && id.ToLowerInvariant() is ("amount" or "current" or "value" or "count" or "quantity"))
            id = parts[^2].Trim('\'', '"', '$');
        if (id.Length is < 2 or > 80 || !id.Any(char.IsLetter)
            || id.Any(c => !char.IsLetterOrDigit(c) && c is not ('_' or '-' or ' '))) return null;
        string context = (field.Name + "." + path + "." + field.Structure?.OwnerClassToken).ToLowerInvariant();
        bool resource = context.Contains("resource") || context.Contains("stock") || context.Contains("warehouse")
            || context.Contains("currency") || context.Contains("wallet") || context.Contains("inventory")
            || EngineFieldNames.ResourceClueForPath(path) != null;
        bool stat = context.Contains("stats") || context.Contains("attribute") || context.Contains("status")
            || context.Contains("stat_") || context.Contains("state") || context.Contains("animal.");
        if (!resource && !stat) return null;
        if (parts.Length > 1 && Look(path) is { } exact) return exact;
        var a = resource ? Look("resource_" + id) ?? Look("resource." + id) : null;
        var b = stat ? Look("stat_" + id) ?? Look("stat." + id) : null;
        if (a != null && b != null && a != b) return null;
        return a ?? b ?? Look(id) ?? fallback?.ResolveAttribute(field);
    }

    public static GameLocalizationResolver ForExecutable(string? executablePath, string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return Empty;
        try { return ForInstallDirectory(Path.GetDirectoryName(executablePath) ?? "", languageCode); }
        catch (ArgumentException) { return Empty; }
    }

    static bool OrdinaryFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException
        or ArgumentException or NotSupportedException or JsonException or XmlException or InvalidOperationException
        or OverflowException or FormatException;

    public static GameLocalizationResolver ForInstallDirectory(string installDirectory, string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(installDirectory) || installDirectory.Split('/','\\').Contains("..")) return Empty;
        try
        {
            string root = Path.TrimEndingDirectorySeparator(SavePaths.Normalize(installDirectory));
            if (!Directory.Exists(root)) return Empty;
            SavePaths.CheckLinks(root);
            string lang = TrainerFieldLocalization.NormalizeLanguage(languageCode);
            string key = root + "|" + lang;
            if (Cache.TryGetValue(key, out var cached)) return cached;
            var result = LoadInternal(root, lang);
            if (result.Count > 0 && Cache.Count < 64) Cache.TryAdd(key, result);
            return result;
        }
        catch (Exception ex) when (OrdinaryFailure(ex)) { return Empty; }
    }

    static GameLocalizationResolver LoadInternal(string installDirectory, string lang)
    {
        var clock = Stopwatch.StartNew();
        var budget = TimeSpan.FromMilliseconds(1500);
        var map = new NameCatalog();
        var aliases = LanguageAliases(lang);

        try
        {
            string root = SavePaths.Normalize(installDirectory);
            SavePaths.CheckLinks(root);
            var queue = new Queue<(string Dir, int Depth)>();
            queue.Enqueue((root, 0));
            var looseFiles = new List<(string Path, int Priority)>();
            var zipFiles = new List<string>();
            var pckFiles = new List<string>();
            int dirs = 0;

            while (queue.TryDequeue(out var cur) && dirs < 128 && clock.Elapsed < budget)
            {
                dirs++;
                try
                {
                    SavePaths.CheckLinks(cur.Dir);
                    foreach (var entry in SaveFileLocator.Entries(cur.Dir).Take(256))
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        string name = Path.GetFileName(entry.Path);
                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            if (cur.Depth < 6 && !name.StartsWith('.') && !IsExcludedDir(name))
                                queue.Enqueue((entry.Path, cur.Depth + 1));
                            continue;
                        }
                        string ext = Path.GetExtension(name).ToLowerInvariant();
                        if (ext == ".pck" && pckFiles.Count < 4 && entry.Length >= 88)
                            pckFiles.Add(entry.Path);
                        else if (ext == ".exe" && cur.Depth == 0 && pckFiles.Count < 4 && entry.Length >= 88
                            && GodotPckGamePackProvider.InspectHeader(entry.Path) is { IsEmbeddedInExecutable: true, IsDirectoryEncrypted: false })
                            pckFiles.Add(entry.Path);
                        else if (ext == ".zip" && zipFiles.Count < 4 && entry.Length is >= 22 and <= MaxArchiveBytes)
                        {
                            zipFiles.Add(entry.Path);
                        }
                        else if (Supported(ext) && entry.Length is > 0 and <= MaxSingleFileBytes)
                        {
                            string rel = Path.GetRelativePath(root, entry.Path).Replace('\\', '/');
                            int prio = ScoreLocalizationPath(rel, aliases);
                            if (prio > 0) looseFiles.Add((entry.Path, prio));
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            var native = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            int parsed = 0;
            long remaining = 32 * 1024 * 1024;
            foreach (var (filePath, _) in looseFiles.OrderByDescending(x => x.Priority).ThenBy(x=>x.Path,StringComparer.Ordinal).Take(MaxFilesToParse))
            {
                if (clock.Elapsed >= budget || map.Count >= MaxEntries || parsed >= MaxFilesToParse) break;
                try
                {
                    parsed++;
                    SavePaths.CheckLinks(filePath);
                    using var file = File.OpenRead(filePath);
                    if (file.Length is <= 0 or > MaxSingleFileBytes) continue;
                    if (file.Length > remaining) continue;
                    remaining -= file.Length;
                    byte[] bytes = new byte[(int)file.Length];
                    file.ReadExactly(bytes);
                    if (file.ReadByte() == -1) ParseSource(Path.GetRelativePath(root,filePath).Replace('\\','/'), bytes, aliases, map, native);
                }
                catch (Exception ex) when (OrdinaryFailure(ex)) { }
            }

            foreach (string zipPath in zipFiles.Order(StringComparer.Ordinal))
            {
                if (clock.Elapsed >= budget || map.Count >= MaxEntries || parsed >= MaxFilesToParse) break;
                try
                {
                    SavePaths.CheckLinks(zipPath);
                    using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (fs.Length > MaxArchiveBytes) continue;
                    using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
                    if (archive.Entries.Count > ArchiveEntryPolicy.MaximumEntries) continue;
                    native.Clear();
                    var matchingEntries = new List<(ZipArchiveEntry Entry, int Priority)>();
                    foreach (var ze in archive.Entries)
                    {
                        if (clock.Elapsed >= budget) break;
                        if (ze.Length == 0 || !ArchiveEntryPolicy.Readable(ze, MaxSingleFileBytes)) continue;
                        string full = ze.FullName.Replace('\\', '/');
                        string ext = Path.GetExtension(full).ToLowerInvariant();
                        if (!Supported(ext)) continue;
                        int prio = ScoreLocalizationPath(full, aliases);
                        if (prio > 0) matchingEntries.Add((ze, prio));
                    }
                    foreach (var (ze, _) in matchingEntries.OrderByDescending(x => x.Priority).ThenBy(x=>x.Entry.FullName,StringComparer.Ordinal).Take(MaxFilesToParse - parsed))
                    {
                        if (clock.Elapsed >= budget || map.Count >= MaxEntries || parsed >= MaxFilesToParse) break;
                        try
                        {
                            if (ze.Length > remaining) continue;
                            remaining -= ze.Length;
                            parsed++;
                            ParseSource(ze.FullName, ArchiveEntryPolicy.Read(ze, MaxSingleFileBytes), aliases, map, native);
                        }
                        catch (Exception ex) when (OrdinaryFailure(ex)) { }
                    }
                }
                catch (Exception ex) when (OrdinaryFailure(ex)) { }
            }

            foreach (string pck in pckFiles.Order(StringComparer.Ordinal))
            {
                if (clock.Elapsed >= budget || parsed >= MaxFilesToParse || remaining <= 0) break;
                try
                {
                    SavePaths.CheckLinks(pck);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(1, (budget-clock.Elapsed).TotalMilliseconds)));
                    GodotPckGamePackProvider.CollectLocalization(pck,
                        new GamePackIndexBudget(MaxEntriesPerPack: 64, MaxEntryBytes: MaxSingleFileBytes), (entry, open) =>
                    {
                        if (clock.Elapsed >= budget || map.Count >= MaxEntries || parsed >= MaxFilesToParse) return false;
                        if (entry.UncompressedBytes > remaining || !ArchiveEntryPolicy.SafeName(entry.EntryPath)
                            || ScoreLocalizationPath(entry.EntryPath, aliases) <= 0) return true;
                        remaining -= entry.UncompressedBytes;
                        parsed++;
                        try
                        {
                            using var input = open();
                            var bytes = new byte[checked((int)entry.UncompressedBytes)];
                            input.ReadExactly(bytes);
                            ParseSource(entry.EntryPath,bytes,aliases,map,native);
                        }
                        catch (Exception ex) when (OrdinaryFailure(ex)) { }
                        return true;
                    }, timeout.Token);
                }
                catch (Exception ex) when (OrdinaryFailure(ex) || ex is OperationCanceledException) { }
            }
            if (map.Count < MaxEntries)
            {
                var unityClock = Stopwatch.StartNew();
                UnityAssetLocalizationLoader.LoadFromInstallDirectory(root, aliases, map, MaxEntries, unityClock, TimeSpan.FromMilliseconds(1200));
            }
        }
        catch (Exception ex) when (OrdinaryFailure(ex)) { }

        return map.Count + map.HashedEntries + map.English.Count == 0 ? Empty : new GameLocalizationResolver(map);
    }

    static bool IsExcludedDir(string name)
    {
        string low = name.ToLowerInvariant();
        return low is "il2cpp_data" or "monobleedingedge" or "logs" or "crashes" or "crashdumps"
            or "video" or "videos" or "movies" or "audio" or "music" or "aa" or "addressables" or ".git";
    }

    static string[] LanguageAliases(string lang) => lang switch
    {
        "zh-CN" => ["zh", "zh-hans", "zh-rcn", "zhcn", "zh_cn", "zh-cn", "schinese", "chinese_s", "chs", "simplified", "chinese", "cn"],
        "zh-TW" => ["zh-hant", "zh-rtw", "zhtw", "zh_tw", "zh-tw", "tchinese", "chinese_t", "cht", "traditional"],
        "ja-JP" => ["japanese", "ja_jp", "ja-jp", "jpn", "jp", "ja"],
        "ko-KR" => ["korean", "ko_kr", "ko-kr", "kor", "kr", "ko"],
        "ru-RU" => ["russian", "ru_ru", "ru-ru", "rus", "ru"],
        "es-ES" => ["spanish", "es_es", "es-es", "esp", "es"],
        _ => ["english", "en_us", "en-us", "eng", "en"]
    };

    internal static bool MatchesLanguage(string path, string[] aliases)
    {
        string normalized = "-" + path.ToLowerInvariant().Replace('_','-').Replace('/','-').Replace('.','-').Replace(' ','-').Replace('(','-').Replace(')','-') + "-";
        if (aliases.Contains("zh") && new[]{"-zh-tw-","-zh-rtw-","-zh-hant-","-zh-hk-","-chinese-t-","-traditional-"}
            .Any(token=>normalized.Contains(token,StringComparison.Ordinal))) return false;
        return aliases.Any(a=>normalized.Contains("-"+a.Replace('_','-')+"-",StringComparison.Ordinal));
    }

    static int ScoreLocalizationPath(string relPath, string[] aliases)
    {
        string low = relPath.ToLowerInvariant();
        // Skip bulky dialogue/cinematic/tutorial/lore scripts that bloat memory without naming items/units.
        if (low.Contains("dialogue", StringComparison.Ordinal) || low.Contains("dialog", StringComparison.Ordinal)
            || low.Contains("cinematic", StringComparison.Ordinal) || low.Contains("tutorial", StringComparison.Ordinal)
            || low.Contains("credits", StringComparison.Ordinal) || low.Contains("guide", StringComparison.Ordinal)
            || low.Contains("subtitle", StringComparison.Ordinal) || low.Contains("buff", StringComparison.Ordinal))
            return 0;

        string extension = Path.GetExtension(low);
        if (extension == ".locmeta") return 110;
        if (DatabaseKind(low) is { } kind) return kind == "system" ? 105 : 50;
        if (extension == ".locres") return MatchesLanguage(low, aliases) ? 90 : 5;
        if (extension == ".rpy") return low.Contains("/tl/") || low.StartsWith("tl/") ||
            low.Contains("strings") || low.Contains("translat") ? 35 : 2;
        if (low.Contains("streamingassets/") && extension is ".json" or ".csv") return 15;
        if (extension == ".translation") return 80; // locale in the resource is authoritative
        if (IsLanguageAsset(low) && extension is ".asset" or ".txt" or ".yaml" or ".yml" or ".json" or ".csv" or ".tsv")
            return MatchesLanguage(low, aliases) ? 18 : 10;
        bool inLocFolder = low.Contains("lang/", StringComparison.Ordinal) || low.Contains("localiz", StringComparison.Ordinal)
            || low.Contains("locale", StringComparison.Ordinal) || low.Contains("texts/", StringComparison.Ordinal)
            || low.Contains("i18n/", StringComparison.Ordinal);
        bool android = low.EndsWith("/strings.xml", StringComparison.Ordinal) &&
            (low.StartsWith("values", StringComparison.Ordinal) || low.Contains("/values", StringComparison.Ordinal));
        bool bundle = low.EndsWith(".locres", StringComparison.Ordinal) || aliases.Contains(Path.GetFileNameWithoutExtension(low))
            || low.EndsWith(".po", StringComparison.Ordinal) || low.EndsWith(".mo", StringComparison.Ordinal)
            || low.EndsWith(".properties", StringComparison.Ordinal)
            || low.Contains("strings", StringComparison.Ordinal) || low.Contains("translation", StringComparison.Ordinal);
        if (!inLocFolder && !android && !bundle && !low.Contains("languages/",StringComparison.Ordinal)
            && !low.Contains("localisation",StringComparison.Ordinal) && !low.Contains("translations/",StringComparison.Ordinal))
            return extension is ".csv" or ".tsv" ? 1 : 0;

        bool langMatch = MatchesLanguage(low, aliases);
        if (android && ("/"+low).EndsWith("/values/strings.xml",StringComparison.Ordinal))
            return aliases.Contains("en") ? 1 : 0;
        // For multi-language CSV/TSV files, allow matching even without language in filename.
        if (!langMatch && extension is ".json" or ".yaml" or ".yml" or ".toml") return 9;
        if (!langMatch && !low.EndsWith(".csv", StringComparison.Ordinal) && !low.EndsWith(".tsv", StringComparison.Ordinal))
            return 0;

        int score = 20;
        if (low.Contains("unit", StringComparison.Ordinal) || low.Contains("hero", StringComparison.Ordinal)
            || low.Contains("item", StringComparison.Ordinal) || low.Contains("artifact", StringComparison.Ordinal)
            || low.Contains("equip", StringComparison.Ordinal) || low.Contains("card", StringComparison.Ordinal)
            || low.Contains("creature", StringComparison.Ordinal) || low.Contains("monster", StringComparison.Ordinal))
            score += 60;
        else if (low.Contains("skill", StringComparison.Ordinal) || low.Contains("magic", StringComparison.Ordinal)
            || low.Contains("spell", StringComparison.Ordinal) || low.Contains("city", StringComparison.Ordinal)
            || low.Contains("cities", StringComparison.Ordinal) || low.Contains("building", StringComparison.Ordinal))
            score += 40;
        else if (low.Contains("ui", StringComparison.Ordinal) || low.Contains("menu", StringComparison.Ordinal))
            score += 10;
        return score;
    }

    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    static bool Supported(string ext) => ext is ".rpy" or ".locmeta" or ".toml" or ".translation" or ".txt" or ".yaml" or ".yml" or ".asset" or ".locres" or ".json" or ".csv" or ".tsv" or ".po" or ".mo" or ".ini" or ".properties" or ".xml";

    // A parse error must not leave the first few rows of a damaged file in the language cache.
    internal static void ParseFile(string ext, byte[] bytes, string[] aliases, Dictionary<string,string> map, string? origin = null)
    {
        if (bytes.Length is 0 or > MaxSingleFileBytes) return;
        var local = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var english = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var utf8 = bytes.AsSpan(bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0);
        if (ext == ".translation")
        {
            var table = GodotNameTable.Read(bytes);
            if (!MatchesLanguage(table.Locale, aliases)) return;
            if (table.Plain.Count > 0)
                foreach (var (k,v) in table.Plain) AddNameEntry(local,k,v);
            else if (map is NameCatalog catalog && table.Count <= MaxEntries-catalog.HashedEntries)
            {
                catalog.Optimized.Add(table);
                catalog.HashedEntries += table.Count;
            }
        }
        else if (ext == ".rpy") ReadTranslations(StrictUtf8.GetString(utf8), aliases, local, english);
        else if (ext is ".toml" or ".csv" or ".tsv" or ".txt" or ".yaml" or ".yml" or ".asset" ||
            (ext == ".json" && origin != null))
        {
            ParseLanguageAsset(ext, StrictUtf8.GetString(utf8), origin, aliases, local, english);
        }
        else if (ext == ".locres")
        {
            var target = origin != null && !MatchesLanguage(origin,aliases) && MatchesLanguage(origin,EnglishAliases) ? english : local;
            var names = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in UnrealLocresParser.Parse(bytes, MaxEntries))
            {
                if (e.Namespace.Length > 0) AddNameEntry(target, e.Namespace + "." + e.Key, e.Value);
                if (!names.TryAdd(e.Key, e.Value) && names[e.Key] != e.Value) names[e.Key] = null;
            }
            foreach (var item in names) AddNameEntry(target, item.Key, item.Value);
        }
        else if (ext == ".mo") ParseGettextMo(bytes, local, aliases);
        else if (ext == ".json") ParseJsonBytes(bytes, local);
        else
        {
            string text = StrictUtf8.GetString(utf8);
            if (text.Contains('\0')) return;
            using var input = new StringReader(text);
            if (ext == ".po") ParseGettext(input, local, aliases);
            else if (ext == ".xml") ParseStrings(input, local);
            else ParsePairs(input, local, ext == ".properties");
        }
        if (map is NameCatalog all)
            foreach (var (k,v) in english)
            {
                if (all.English.Count >= MaxEntries) break;
                all.English.TryAdd(k,v);
            }
        foreach (var item in local)
        {
            if (map.Count >= MaxEntries) break;
            map.TryAdd(item.Key, item.Value);
        }
    }

    static string? Unescape(ReadOnlySpan<char> text, bool quoted=false)
    {
        var value = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted && c == '"') return null;
            if (c == '\\')
            {
                if (++i >= text.Length) return null;
                char esc = text[i];
                if (esc == 'u')
                {
                    if (text.Length - i < 5 || !ushort.TryParse(text.Slice(i+1, 4),
                            NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var u)) return null;
                    c = (char)u;
                    i += 4;
                }
                else
                {
                    c = esc switch { 'n'=>'\n', 'r'=>'\r', 't'=>'\t', 'f'=>'\f', 'b'=>'\b',
                        '\\' or '"' or '\'' or ':' or '=' or ' ' or '#' or '!' => esc, _ => '\0' };
                }
            }
            if (c == '\0') return null;
            value.Append(c);
        }
        string decoded = value.ToString();
        try { StrictUtf8.GetByteCount(decoded); }
        catch (EncoderFallbackException) { return null; }
        return decoded;
    }

    static void ParseGettext(StringReader input, Dictionary<string,string> map, string[] aliases)
    {
        string? ctx = null, id = null, translation = null;
        bool skip = false, fuzzy = false, inCtx = false, inPluralId = false, ignoreRest = false;
        void Flush()
        {
            if (!skip && id != null && translation != null)
            {
                if (id.Length > 0) AddNameEntry(map, id, translation);
                else foreach (string line in translation.Split('\n'))
                {
                    if (line.StartsWith("Language:", StringComparison.OrdinalIgnoreCase)
                        && line[9..].Trim() is { Length: >0 } code && !MatchesLanguage(code, aliases))
                        throw new InvalidDataException("语言与文件名不一致。");
                }
            }
            ctx = id = translation = null;
            skip = inCtx = inPluralId = ignoreRest = false;
        }
        while (input.ReadLine() is { } raw && map.Count < MaxEntries)
        {
            string line = raw.Trim();
            if (line.Length == 0) { Flush(); fuzzy = false; continue; }
            if (line[0] == '#')
            {
                if (id != null) Flush();
                fuzzy |= line.StartsWith("#,", StringComparison.Ordinal) && line.Contains("fuzzy", StringComparison.Ordinal);
                continue;
            }
            if (line.StartsWith("msgctxt ", StringComparison.Ordinal) || line.StartsWith("msgctxt\t", StringComparison.Ordinal))
            {
                Flush();
                ctx = "";
                inCtx = true;
                line = line[8..].TrimStart();
            }
            else if (line.StartsWith("msgid ", StringComparison.Ordinal) || line.StartsWith("msgid\t", StringComparison.Ordinal))
            {
                string? savedCtx = inCtx ? ctx : null;
                if (id != null || !inCtx) Flush();
                ctx = savedCtx;
                inCtx = false;
                inPluralId = false;
                ignoreRest = false;
                skip = fuzzy;
                fuzzy = false;
                id = "";
                line = line[6..].TrimStart();
            }
            else if (line.StartsWith("msgid_plural ", StringComparison.Ordinal) || line.StartsWith("msgid_plural\t", StringComparison.Ordinal))
            {
                inCtx = false;
                if (id == null || translation != null || string.IsNullOrEmpty(ctx)) { skip = true; continue; }
                inPluralId = true;
                line = line[13..].TrimStart();
            }
            else if (line.StartsWith("msgstr ", StringComparison.Ordinal) || line.StartsWith("msgstr\t", StringComparison.Ordinal))
            {
                inCtx = false;
                inPluralId = false;
                if (id == null || translation != null) skip = true;
                translation = "";
                line = line[7..].TrimStart();
            }
            else if (line.StartsWith("msgstr[0] ", StringComparison.Ordinal) || line.StartsWith("msgstr[0]\t", StringComparison.Ordinal))
            {
                inCtx = false;
                if (id == null || translation != null || !inPluralId || string.IsNullOrEmpty(ctx)) { skip = true; continue; }
                inPluralId = false;
                translation = "";
                line = line[10..].TrimStart();
            }
            else if (line.StartsWith("msgstr[", StringComparison.Ordinal))
            {
                inCtx = false;
                if (translation != null && !skip) { ignoreRest = true; continue; }
                skip = true;
                continue;
            }
            if (ignoreRest) continue;
            if (inCtx)
            {
                if (line.Length is < 2 or > 4096 || line[0] != '"' || line[^1] != '"'
                    || Unescape(line.AsSpan(1, line.Length - 2), quoted:true) is not { } ctxWord)
                {
                    ctx = null;
                    inCtx = false;
                    continue;
                }
                ctx += ctxWord;
                if (ctx.Length > 96) { ctx = null; inCtx = false; }
                continue;
            }
            if (skip || id == null) continue;
            if (line.Length is < 2 or > 4096 || line[0] != '"' || line[^1] != '"'
                || Unescape(line.AsSpan(1, line.Length - 2), quoted:true) is not { } word)
            {
                skip = true;
                continue;
            }
            if (inPluralId) continue;
            if (translation == null) id += word;
            else translation += word;
            if (id.Length > 96 || translation?.Length > (id.Length == 0 ? 8192 : MaxValueLength)) skip = true;
        }
        Flush();
    }

    // Strict fail-closed GNU Gettext binary .mo parser (LE 0x950412DE / BE 0xDE120495).
    static void ParseGettextMo(byte[] bytes, Dictionary<string, string> map, string[] aliases)
    {
        if (bytes.Length < 28) throw new InvalidDataException("MO 文件头长度不足。");
        uint magicLe = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        bool bigEndian = magicLe switch
        {
            0x950412DEu => false,
            0xDE120495u => true,
            _ => throw new InvalidDataException("MO 魔数无效。")
        };
        uint ReadU32(int offset) => bigEndian
            ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4))
            : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));

        uint revision = ReadU32(4);
        if ((revision >> 16) > 1u) throw new InvalidDataException("不支持的 MO 主版本。");
        uint count = ReadU32(8);
        if (count == 0) return;
        if (count > MaxEntries + 1) throw new InvalidDataException("MO 词条数超出上限。");
        uint origTableOffset = ReadU32(12);
        uint transTableOffset = ReadU32(16);
        long tableBytes = (long)count * 8L;
        if (origTableOffset < 28 || transTableOffset < 28
            || origTableOffset + tableBytes > bytes.Length
            || transTableOffset + tableBytes > bytes.Length)
            throw new InvalidDataException("MO 字符串索引表越界。");

        for (int i = 0; i < count && map.Count < MaxEntries; i++)
        {
            uint origLen = ReadU32((int)origTableOffset + i * 8);
            uint origOff = ReadU32((int)origTableOffset + i * 8 + 4);
            uint transLen = ReadU32((int)transTableOffset + i * 8);
            uint transOff = ReadU32((int)transTableOffset + i * 8 + 4);
            if ((long)origOff + origLen > bytes.Length || (long)transOff + transLen > bytes.Length)
                throw new InvalidDataException("MO 字符串数据越界。");
            if (origLen == 0)
            {
                if (transLen > 8192) throw new InvalidDataException("MO 头部元数据过长。");
                string header = StrictUtf8.GetString(bytes, (int)transOff, (int)transLen);
                foreach (string line in header.Split('\n'))
                {
                    if (line.StartsWith("Language:", StringComparison.OrdinalIgnoreCase)
                        && line[9..].Trim() is { Length: > 0 } code && !MatchesLanguage(code, aliases))
                        throw new InvalidDataException("语言与文件名不一致。");
                }
                continue;
            }
            if (origLen > 512 || transLen == 0 || transLen > 1024) continue;
            string origText = StrictUtf8.GetString(bytes, (int)origOff, (int)origLen);
            string transText = StrictUtf8.GetString(bytes, (int)transOff, (int)transLen);

            int ctxSep = origText.IndexOf('\x04');
            string idPart;
            string valPart;
            if (ctxSep > 0)
            {
                string rest = origText[(ctxSep + 1)..];
                int nul = rest.IndexOf('\0');
                idPart = nul >= 0 ? rest[..nul] : rest;
                int valNul = transText.IndexOf('\0');
                valPart = valNul >= 0 ? transText[..valNul] : transText;
            }
            else
            {
                // Match .po fail-closed contract: bare plural entries without msgctxt are skipped.
                if (origText.IndexOf('\0') >= 0 || transText.IndexOf('\0') >= 0) continue;
                idPart = origText;
                valPart = transText;
            }
            if (idPart.Length > 0 && idPart.Length <= 96 && valPart.Length > 0 && valPart.Length <= MaxValueLength)
                AddNameEntry(map, idPart, valPart);
        }
    }

    static void ParsePairs(StringReader input, Dictionary<string,string> map, bool properties)
    {
        string? section = null;
        while (input.ReadLine() is { } raw && map.Count < MaxEntries)
        {
            string line = raw.TrimStart();
            if (line.Length == 0 || line[0] is '#' or ';' or '!') continue;
            while (properties && (line.Length - line.TrimEnd('\\').Length) % 2 == 1)
            {
                if (line.Length > 4096 || input.ReadLine() is not { } next) throw new InvalidDataException();
                line = line[..^1] + next.TrimStart();
            }
            if (line.Length > 4096) continue;
            if (!properties && line[0]=='[')
            {
                section = line.TrimEnd().EndsWith(']') ? line.Trim()[1..^1].Trim() : null;
                continue;
            }
            int at = 0;
            for (; at < line.Length; at++)
            {
                if (line[at] == '\\') { at++; continue; }
                if (line[at] is '=' or ':' || properties && char.IsWhiteSpace(line[at])) break;
            }
            if (at <= 0 || at >= line.Length || Unescape(line.AsSpan(0,at).Trim()) is not { } key) continue;
            var payload = line.AsSpan(at).Trim();
            if (!payload.IsEmpty && payload[0] is '=' or ':') payload = payload[1..].TrimStart();
            if (!properties && !payload.IsEmpty && payload[0]=='"')
            {
                if (payload.Length < 2 || payload[^1]!='"') continue;
                payload = payload[1..^1];
            }
            string? value = Unescape(payload);
            AddNameEntry(map, key, value);
            if (!string.IsNullOrEmpty(section) && section.Length <= 96)
                AddNameEntry(map, section+"."+key, value);
        }
    }

    static void ParseStrings(StringReader input, Dictionary<string,string> map)
    {
        using var xml = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = MaxSingleFileBytes, IgnoreComments = true
        });
        while (xml.Read())
        {
            if (xml.Depth > 32) throw new InvalidDataException();
            if (xml.NodeType != XmlNodeType.Element || xml.LocalName is not ("string" or "entry" or "data")
                || xml.IsEmptyElement || xml.GetAttribute("translatable") == "false" || map.Count >= MaxEntries) continue;
            string? key = xml.GetAttribute(xml.LocalName == "entry" ? "key" : "name");
            if (string.IsNullOrEmpty(key)) continue;
            bool resx = xml.LocalName == "data";
            using var node = xml.ReadSubtree();
            node.Read();
            if (resx && !node.ReadToDescendant("value")) continue;
            var val = node.ReadElementContentAsString();
            AddNameEntry(map, key, val);
        }
    }

    static void ParseJsonBytes(byte[] bytes, Dictionary<string, string> map)
    {
        var span = bytes.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        using var doc = JsonDocument.Parse(span.ToArray(), new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            // Pattern A: {"tokens": [{"sid":"...", "text":"..."}]} or {"entries": [...]}
            foreach (var prop in root.EnumerateObject())
            {
                if (map.Count >= MaxEntries) break;
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    AddNameEntry(map, prop.Name, prop.Value.GetString());
                }
                else if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    ParseTokenArray(prop.Value, map);
                }
            }
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            ParseTokenArray(root, map);
        }
    }

    static void ParseTokenArray(JsonElement arr, Dictionary<string, string> map)
    {
        foreach (var elem in arr.EnumerateArray())
        {
            if (map.Count >= MaxEntries) break;
            if (elem.ValueKind != JsonValueKind.Object) continue;
            string? id = null;
            string? text = null;
            foreach (var p in elem.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) continue;
                string k = p.Name.ToLowerInvariant();
                if (id == null && k is "sid" or "id" or "key" or "token" or "code")
                    id = p.Value.GetString();
                else if (text == null && k is "text" or "value" or "name" or "translation" or "localized" or "label")
                    text = p.Value.GetString();
            }
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(text))
                AddNameEntry(map, id, text);
        }
    }

    internal static void AddNameEntry(Dictionary<string, string> map, string rawKey, string? rawVal)
    {
        if (map.Count >= MaxEntries || string.IsNullOrWhiteSpace(rawKey) || string.IsNullOrWhiteSpace(rawVal)) return;
        string key = rawKey.Trim();
        string val = rawVal.Trim();
        if (key.Length > 96 || val.Length == 0 || val.Length > MaxValueLength || key.Any(char.IsControl) || val.Any(char.IsControl)) return;
        if (val.Contains('\n') || val.Contains('\r') || val.Contains('<') || val.Contains('{')
            || val.Contains("$0", StringComparison.Ordinal) || val.Contains("$1", StringComparison.Ordinal)
            || val.Contains("%s", StringComparison.Ordinal) || val.Contains("%d", StringComparison.Ordinal)) return;
        // Skip narrative/description/motto/tooltip keys by token boundary so real words like Herblore/Explore/History remain valid.
        string lowKey = key.ToLowerInvariant();
        if (HasExcludedKeyToken(lowKey))
            return;

        map.TryAdd(key, val);
        if (map.Count >= MaxEntries) return;
        if (lowKey.EndsWith("_name", StringComparison.Ordinal) && key.Length > 5)
            map.TryAdd(key[..^5], val);
        else if (lowKey.EndsWith(".name", StringComparison.Ordinal) && key.Length > 5)
            map.TryAdd(key[..^5], val);
    }

    static bool HasExcludedKeyToken(string lowKey)
    {
        foreach (string token in lowKey.Split(['_', '.', '-', '/', ':', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token is "desc" or "description" or "motto" or "tooltip" or "lore" or "narrative" or "story")
                return true;
        }
        return false;
    }
}
