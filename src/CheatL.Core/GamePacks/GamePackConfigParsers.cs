// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace CheatL.Core.GamePacks;

internal sealed record ExtractedPackSignals(
    List<(string Key, string Value, string Category, string? LocalizationKey)> Fields,
    List<GamePackEntityTemplate> Templates)
{
    internal Dictionary<ulong,string> IdNames { get; } = [];
}

internal static class GamePackFormatClassifier
{
    static readonly string[] HighValuePathTerms =
    [
        "resource", "resources", "item", "items", "weapon", "weapons", "building", "buildings",
        "unit", "units", "player", "mech", "hero", "character", "stat", "stats", "skill", "skills",
        "economy", "currency", "inventory", "loot", "craft", "recipe", "upgrade", "upgrades", "config", "balance"
    ];

    static readonly string[] LowValuePathTerms =
    [
        "props/", "rocks/", "trees/", "cactus/", "mushrooms/", "decals", "effects/", "lights/",
        "decorations/", "ambient", "sound/", "audio/", "music/", "voice/", "camera_shake",
        "weather/", "foliage/", "particles/", "shaders/", "textures/", "skins/", "appearance/"
    ];

    internal static GamePackEntryFormat ClassifyExtension(string entryPath)
    {
        string ext = Path.GetExtension(entryPath).ToLowerInvariant();
        return ext switch
        {
            ".json" or ".jsonc" => GamePackEntryFormat.Json,
            ".xml" or ".lsx" => GamePackEntryFormat.Xml,
            ".ini" or ".cfg" or ".tres" or ".tscn" => GamePackEntryFormat.Ini,
            ".lua" or ".gd" or ".rpy" or ".scr" or ".ws" or ".reds" or ".khn" or ".psc" => GamePackEntryFormat.Lua,
            ".ent" or ".resource" or ".vdf" or ".def" => GamePackEntryFormat.BraceKv,
            ".csv" or ".tsv" => GamePackEntryFormat.Delimited,
            _ => GamePackEntryFormat.Unknown
        };
    }

    internal static int ScoreEntryPath(string entryPath, GamePackEntryFormat format, long bytes)
    {
        string lower = entryPath.Replace('\\', '/').ToLowerInvariant();
        int score = format switch
        {
            GamePackEntryFormat.Json or GamePackEntryFormat.Xml or GamePackEntryFormat.Ini => 35,
            GamePackEntryFormat.Lua => 30,
            GamePackEntryFormat.BraceKv => 30,
            GamePackEntryFormat.Delimited => 25,
            _ => 0
        };

        if (lower.EndsWith(".resource", StringComparison.Ordinal)) score += 60;
        foreach (string good in HighValuePathTerms)
        {
            if (lower.Contains(good, StringComparison.Ordinal))
            {
                score += 20;
                break;
            }
        }
        foreach (string low in LowValuePathTerms)
        {
            if (lower.Contains(low, StringComparison.Ordinal))
            {
                score -= 35;
                break;
            }
        }
        if (bytes > 256 * 1024) score -= 10;
        return score;
    }
}

internal static class GamePackConfigParsers
{
    const int MaxSignalsPerFile = 512;

    static readonly Regex LuaNumericAssignRegex = new(
        @"(?:\[\s*[""']([A-Za-z_][A-Za-z0-9_\-]{1,47})[""']\s*\]|\b([A-Za-z_][A-Za-z0-9_]{1,47}))\s*=\s*(-?\d+(?:\.\d+)?)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static readonly Regex LuaStringAssignRegex = new(
        @"\b(id|name|resource|resource_name|item|item_id|currency|stat|blueprint)\s*=\s*[""']([A-Za-z0-9_./\-]{2,64})[""']",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    static readonly Regex LuaCallResourceRegex = new(
        @"\b(?:Get|Set|Add|Remove|Has|Spend|Consume|Produce|Store|Modify|Change)(?:Resource|ResourceAmount|Item|Currency|Ammo)(?:Amount|Count|Storage|Value)?\s*\([^()\r\n]{0,40}[""']([A-Za-z_][A-Za-z0-9_]{2,32})[""']",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    static readonly Regex LuaClassRegex = new(
        @"\bclass\s+[""']([A-Za-z_][A-Za-z0-9_]{2,48})[""']",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static ExtractedPackSignals Parse(GamePackEntry entry, string text)
    {
        var signals = new ExtractedPackSignals([], []);
        if (string.IsNullOrWhiteSpace(text)) return signals;

        try
        {
            switch (entry.Format)
            {
                case GamePackEntryFormat.Json:
                    ParseJson(entry.EntryPath, text, signals);
                    break;
                case GamePackEntryFormat.Xml:
                    ParseXml(entry.EntryPath, text, signals);
                    break;
                case GamePackEntryFormat.Ini:
                    if (LooksLikeBraceKv(text))
                        ParseBraceKv(entry.EntryPath, text, signals);
                    else
                        ParseIni(entry.EntryPath, text, signals);
                    break;
                case GamePackEntryFormat.Lua:
                    ParseLua(entry.EntryPath, text, signals);
                    break;
                case GamePackEntryFormat.BraceKv:
                    ParseBraceKv(entry.EntryPath, text, signals);
                    break;
                case GamePackEntryFormat.Delimited:
                    ParseDelimited(entry.EntryPath, text, signals);
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or XmlException or InvalidDataException or ArgumentException or FormatException or InvalidOperationException or OverflowException)
        {
            // Never publish a prefix of a broken document.
            return new([], []);
        }
        return signals;
    }

    static bool LooksLikeBraceKv(string text)
    {
        int braces = 0, equals = 0;
        int limit = Math.Min(text.Length, 2048);
        for (int i = 0; i < limit; i++)
        {
            char c = text[i];
            if (c is '{' or '}') braces++;
            else if (c == '=') equals++;
        }
        return braces >= 2 && equals == 0;
    }

    static void ParseJson(string entryPath, string text, ExtractedPackSignals signals)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            MaxDepth = 32,
            CommentHandling = JsonCommentHandling.Skip,
            AllowDuplicateProperties = false,
            AllowTrailingCommas = true
        });
        var resourceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var numericKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Walk(JsonElement elem, string parentKey, int depth)
        {
            if (depth > 24 || signals.Fields.Count >= MaxSignalsPerFile) return;
            switch (elem.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    string? objId = null;
                    string? locKey = null;
                    bool isResourceBlock = IsResourceContainerKey(parentKey);
                    var localRes = new List<string>();
                    var localNum = new List<string>();

                    foreach (var prop in elem.EnumerateObject())
                    {
                        if (signals.Fields.Count >= MaxSignalsPerFile) break;
                        string k = prop.Name.Trim();
                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            string s = prop.Value.GetString()?.Trim() ?? "";
                            if (s.Length is >= 2 and <= 64)
                            {
                                if (k.Equals("localization_id", StringComparison.OrdinalIgnoreCase) || k.Equals("locKey", StringComparison.OrdinalIgnoreCase))
                                    locKey = s;
                                else if (k.Equals("id", StringComparison.OrdinalIgnoreCase) || k.Equals("name", StringComparison.OrdinalIgnoreCase)
                                    || k.Equals("defName", StringComparison.OrdinalIgnoreCase))
                                {
                                    objId ??= s;
                                    if (isResourceBlock || entryPath.Contains("resource", StringComparison.OrdinalIgnoreCase))
                                    {
                                        AddField(signals, s, "1", "resource", locKey);
                                        localRes.Add(s);
                                    }
                                    else if (entryPath.Contains("item", StringComparison.OrdinalIgnoreCase) || parentKey.Contains("item", StringComparison.OrdinalIgnoreCase))
                                    {
                                        AddField(signals, s, "1", "item", locKey);
                                    }
                                }
                                else if (k.Equals("resource", StringComparison.OrdinalIgnoreCase) || k.Equals("currency", StringComparison.OrdinalIgnoreCase))
                                {
                                    AddField(signals, s, "1", "resource", locKey);
                                    localRes.Add(s);
                                }
                                else if (TryParsePlausibleNumber(s, out _))
                                {
                                    string cat = isResourceBlock ? "resource" : "stat_key";
                                    AddField(signals, k, s, cat, null);
                                    if (isResourceBlock) localRes.Add(k); else localNum.Add(k);
                                }
                            }
                        }
                        else if (prop.Value.ValueKind == JsonValueKind.Number)
                        {
                            string raw = prop.Value.GetRawText();
                            if (TryParsePlausibleNumber(raw, out _))
                            {
                                string cat = isResourceBlock ? "resource" : "stat_key";
                                AddField(signals, k, raw, cat, null);
                                if (isResourceBlock) localRes.Add(k); else localNum.Add(k);
                            }
                        }
                        else if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        {
                            Walk(prop.Value, k, depth + 1);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(objId) && (localRes.Count > 0 || localNum.Count > 0) && signals.Templates.Count < 32)
                    {
                        signals.Templates.Add(new GamePackEntityTemplate(
                            objId, entryPath,
                            localRes.Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray(),
                            localNum.Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray()));
                    }
                    break;
                }
                case JsonValueKind.Array:
                    int count = 0;
                    foreach (var item in elem.EnumerateArray())
                    {
                        if (++count > 256 || signals.Fields.Count >= MaxSignalsPerFile) break;
                        Walk(item, parentKey, depth + 1);
                    }
                    break;
            }
        }

        if (doc.RootElement.ValueKind == JsonValueKind.Array)
            foreach (var row in RpgMakerGamePackProvider.ReadIdNames(doc.RootElement, 4096))
                signals.IdNames.Add(row.Key,row.Value);
        Walk(doc.RootElement, Path.GetFileNameWithoutExtension(entryPath), 0);
    }

    static void ParseXml(string entryPath, string text, ExtractedPackSignals signals)
    {
        using var sr = new StringReader(text);
        using var xr = XmlReader.Create(sr, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 1024 * 1024,
            IgnoreComments = true
        });
        var doc = XDocument.Load(xr);
        if (doc.Root == null) return;

        void Walk(XElement el, int depth)
        {
            if (depth > 24 || signals.Fields.Count >= MaxSignalsPerFile) return;
            string tag = el.Name.LocalName;
            bool isResBlock = IsResourceContainerKey(tag) || entryPath.Contains("resource", StringComparison.OrdinalIgnoreCase);
            string? entityId = null;
            var localRes = new List<string>();
            var localNum = new List<string>();

            foreach (var attr in el.Attributes())
            {
                string k = attr.Name.LocalName;
                string v = attr.Value.Trim();
                if (k.Equals("id", StringComparison.OrdinalIgnoreCase) || k.Equals("name", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("defName", StringComparison.OrdinalIgnoreCase))
                {
                    entityId ??= v;
                    if (isResBlock) { AddField(signals, v, "1", "resource", null); localRes.Add(v); }
                    else if (entryPath.Contains("item", StringComparison.OrdinalIgnoreCase)) AddField(signals, v, "1", "item", null);
                }
                else if (k.Equals("resource", StringComparison.OrdinalIgnoreCase))
                {
                    AddField(signals, v, "1", "resource", null);
                    localRes.Add(v);
                }
                else if (TryParsePlausibleNumber(v, out _))
                {
                    string cat = isResBlock ? "resource" : "stat_key";
                    AddField(signals, k, v, cat, null);
                    if (isResBlock) localRes.Add(k); else localNum.Add(k);
                }
            }

            if (!el.HasElements)
            {
                string val = el.Value.Trim();
                if (tag.Equals("id", StringComparison.OrdinalIgnoreCase) || tag.Equals("defName", StringComparison.OrdinalIgnoreCase))
                {
                    if (isResBlock) AddField(signals, val, "1", "resource", null);
                }
                else if (tag.Equals("resource", StringComparison.OrdinalIgnoreCase))
                {
                    AddField(signals, val, "1", "resource", null);
                }
                else if (TryParsePlausibleNumber(val, out _))
                {
                    string cat = isResBlock ? "resource" : "stat_key";
                    AddField(signals, tag, val, cat, null);
                }
                return;
            }

            foreach (var child in el.Elements())
            {
                if (!child.HasElements)
                {
                    string ck = child.Name.LocalName;
                    string cv = child.Value.Trim();
                    if (ck.Equals("id", StringComparison.OrdinalIgnoreCase) || ck.Equals("name", StringComparison.OrdinalIgnoreCase)
                        || ck.Equals("defName", StringComparison.OrdinalIgnoreCase))
                        entityId ??= cv;
                    else if (TryParsePlausibleNumber(cv, out _))
                        localNum.Add(ck);
                }
                Walk(child, depth + 1);
            }

            if (!string.IsNullOrWhiteSpace(entityId) && (localRes.Count > 0 || localNum.Count > 0) && signals.Templates.Count < 32)
            {
                signals.Templates.Add(new GamePackEntityTemplate(
                    entityId, entryPath,
                    localRes.Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray(),
                    localNum.Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray()));
            }
        }

        Walk(doc.Root, 0);
    }

    static void ParseIni(string entryPath, string text, ExtractedPackSignals signals)
    {
        string currentSection = Path.GetFileNameWithoutExtension(entryPath);
        var sectionNums = new List<string>();
        var sectionRes = new List<string>();

        void FlushSection()
        {
            if (sectionNums.Count == 0 && sectionRes.Count == 0) return;
            if (signals.Templates.Count < 32 && !string.IsNullOrWhiteSpace(currentSection))
            {
                signals.Templates.Add(new GamePackEntityTemplate(
                    currentSection, entryPath,
                    sectionRes.Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray(),
                    sectionNums.Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray()));
            }
            sectionNums.Clear();
            sectionRes.Clear();
        }

        using var sr = new StringReader(text);
        string? line;
        while ((line = sr.ReadLine()) != null && signals.Fields.Count < MaxSignalsPerFile)
        {
            string trim = line.Trim();
            if (trim.Length == 0 || trim.StartsWith(';') || trim.StartsWith('#') || trim.StartsWith("//", StringComparison.Ordinal))
                continue;
            if (trim.StartsWith('[') && trim.EndsWith(']') && trim.Length > 2)
            {
                FlushSection();
                currentSection = trim[1..^1].Trim();
                continue;
            }
            int eq = trim.IndexOf('=');
            if (eq <= 0) continue;
            string key = trim[..eq].Trim();
            string val = StripInlineComment(trim[(eq + 1)..]).Trim().Trim('"', '\'');
            bool isResSection = IsResourceContainerKey(currentSection) || entryPath.Contains("resource", StringComparison.OrdinalIgnoreCase);

            if (key.Equals("id", StringComparison.OrdinalIgnoreCase) || key.Equals("resource", StringComparison.OrdinalIgnoreCase))
            {
                if (isResSection || key.Equals("resource", StringComparison.OrdinalIgnoreCase))
                {
                    AddField(signals, val, "1", "resource", null);
                    sectionRes.Add(val);
                }
            }
            else if (TryParsePlausibleNumber(val, out _))
            {
                string cat = isResSection ? "resource" : "stat_key";
                AddField(signals, key, val, cat, null);
                if (isResSection) sectionRes.Add(key); else sectionNums.Add(key);
            }
        }
        FlushSection();
    }

    static void ParseLua(string entryPath, string text, ExtractedPackSignals signals)
    {
        // Pure static lexical extraction: NEVER executes Lua code.
        string stripped = StripLuaComments(text);
        var resourceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var numericKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? className = null;

        var clsMatch = LuaClassRegex.Match(stripped);
        if (clsMatch.Success) className = clsMatch.Groups[1].Value;

        foreach (Match m in LuaCallResourceRegex.Matches(stripped))
        {
            if (signals.Fields.Count >= MaxSignalsPerFile) break;
            string id = m.Groups[1].Value;
            if (IsCleanSymbol(id))
            {
                AddField(signals, id, "1", "resource", null);
                resourceKeys.Add(id);
            }
        }

        foreach (Match m in LuaStringAssignRegex.Matches(stripped))
        {
            if (signals.Fields.Count >= MaxSignalsPerFile) break;
            string k = m.Groups[1].Value;
            string v = m.Groups[2].Value;
            if (k.Equals("resource", StringComparison.OrdinalIgnoreCase)
                || k.Equals("resource_name", StringComparison.OrdinalIgnoreCase)
                || k.Equals("currency", StringComparison.OrdinalIgnoreCase))
            {
                AddField(signals, v, "1", "resource", null);
                resourceKeys.Add(v);
            }
            else if (k.Equals("item", StringComparison.OrdinalIgnoreCase) || k.Equals("item_id", StringComparison.OrdinalIgnoreCase))
            {
                AddField(signals, v, "1", "item", null);
            }
            else if (k.Equals("id", StringComparison.OrdinalIgnoreCase) || k.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                className ??= v;
            }
        }

        foreach (Match m in LuaNumericAssignRegex.Matches(stripped))
        {
            if (signals.Fields.Count >= MaxSignalsPerFile) break;
            string key = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            string val = m.Groups[3].Value;
            if (key.Equals("i", StringComparison.OrdinalIgnoreCase) || key.Equals("j", StringComparison.OrdinalIgnoreCase)
                || key.Equals("k", StringComparison.OrdinalIgnoreCase) || key.Equals("local", StringComparison.OrdinalIgnoreCase)
                || key.Equals("return", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!TryParsePlausibleNumber(val, out _)) continue;
            AddField(signals, key, val, "stat_key", null);
            numericKeys.Add(key);
        }

        if (!string.IsNullOrWhiteSpace(className) && (resourceKeys.Count > 0 || numericKeys.Count > 0))
        {
            signals.Templates.Add(new GamePackEntityTemplate(
                className, entryPath,
                resourceKeys.Take(16).ToArray(),
                numericKeys.Take(16).ToArray()));
        }
    }

    static void ParseBraceKv(string entryPath, string text, ExtractedPackSignals signals)
    {
        // Generic tokenizer for brace-delimited config files (e.g. .ent, .resource, .vdf, .def, OGRE/Valve/Clausewitz style).
        var tokens = TokenizeBraceKv(text, maxTokens: 16384);
        if (tokens.Count < 3) return;

        var blockStack = new Stack<string>();
        string? entityName = null;
        string? currentBlockId = null;
        string? currentBlockLoc = null;
        var entityResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entityNumerics = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool isResourceFile = entryPath.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)
            || entryPath.Contains("/resources/", StringComparison.OrdinalIgnoreCase);

        for (int i = 0; i < tokens.Count && signals.Fields.Count < MaxSignalsPerFile; i++)
        {
            string tok = tokens[i];
            if (tok == "{")
            {
                string blockName = i > 0 && tokens[i - 1] is not ("{" or "}") ? tokens[i - 1] : "block";
                blockStack.Push(blockName);
                currentBlockId = null;
                currentBlockLoc = null;
                continue;
            }
            if (tok == "}")
            {
                if (blockStack.Count > 0)
                {
                    string closed = blockStack.Pop();
                    if (!string.IsNullOrWhiteSpace(currentBlockId) && IsResourceDefinitionBlock(closed))
                    {
                        AddField(signals, currentBlockId, "1", "resource", currentBlockLoc);
                        entityResources.Add(currentBlockId);
                    }
                }
                currentBlockId = null;
                currentBlockLoc = null;
                continue;
            }

            // Look ahead: if next token is "{", current token is a block header, not a key-value pair.
            if (i + 1 < tokens.Count && tokens[i + 1] == "{")
                continue;

            // Otherwise, pair (key, value) when next token is a value (not "{" or "}").
            if (i + 1 < tokens.Count && tokens[i + 1] is not ("{" or "}"))
            {
                string key = tok;
                string val = tokens[++i];
                string currentBlock = blockStack.Count > 0 ? blockStack.Peek() : "";
                bool inResourceContext = isResourceFile
                    || IsResourceDefinitionBlock(currentBlock)
                    || blockStack.Any(IsResourceContainerKey);

                if (key.Equals("localization_id", StringComparison.OrdinalIgnoreCase))
                {
                    currentBlockLoc = val;
                }
                else if (key.Equals("id", StringComparison.OrdinalIgnoreCase))
                {
                    currentBlockId = val;
                    if ((isResourceFile || IsResourceDefinitionBlock(currentBlock)) && IsCleanSymbol(val))
                    {
                        AddField(signals, val, "1", "resource", currentBlockLoc);
                        entityResources.Add(val);
                    }
                }
                else if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
                {
                    if (blockStack.Count == 1 || currentBlock.Equals("EntityBlueprint", StringComparison.OrdinalIgnoreCase))
                        entityName ??= val;
                }
                else if (key.Equals("resource", StringComparison.OrdinalIgnoreCase) || key.Equals("ore", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsCleanSymbol(val))
                    {
                        AddField(signals, val, "1", "resource", currentBlockLoc);
                        entityResources.Add(val);
                    }
                }
                else if (TryParsePlausibleNumber(val, out _))
                {
                    if (IsDirectResourceCostMapBlock(currentBlock))
                    {
                        AddField(signals, key, val, "resource", null);
                        entityResources.Add(key);
                    }
                    else
                    {
                        AddField(signals, key, val, "stat_key", null);
                        entityNumerics.Add(key);
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(entityName) && (entityResources.Count > 0 || entityNumerics.Count > 0))
        {
            signals.Templates.Add(new GamePackEntityTemplate(
                entityName, entryPath,
                entityResources.Take(16).ToArray(),
                entityNumerics.Take(16).ToArray()));
        }
    }

    static void ParseDelimited(string entryPath, string text, ExtractedPackSignals signals)
    {
        // Use the writer's quote-aware reader so commas, escaped quotes and embedded lines agree.
        byte[] raw = Encoding.UTF8.GetBytes(text);
        var doc = DataTables.GameDataTableParser.Parse(entryPath, new(raw, default, ""));
        string[] headers = doc.Records[0].Fields.Select(f => f.Name.Trim()).ToArray();

        int idCol = Array.FindIndex(headers, h => h.Equals("id", StringComparison.OrdinalIgnoreCase)
            || h.Equals("name", StringComparison.OrdinalIgnoreCase)
            || h.Equals("resource", StringComparison.OrdinalIgnoreCase));

        foreach (var record in doc.Records.Take(200))
        {
            if (signals.Fields.Count >= MaxSignalsPerFile) break;
            string[] cols = record.Fields.Select(f => f.OriginalValue.Trim()).ToArray();
            if (cols.Length != headers.Length) continue;
            for (int c = 0; c < cols.Length; c++)
            {
                if (c == idCol)
                {
                    if (entryPath.Contains("resource", StringComparison.OrdinalIgnoreCase) && IsCleanSymbol(cols[c]))
                        AddField(signals, cols[c], "1", "resource", null);
                    else if (entryPath.Contains("item", StringComparison.OrdinalIgnoreCase) && IsCleanSymbol(cols[c]))
                        AddField(signals, cols[c], "1", "item", null);
                }
                else if (TryParsePlausibleNumber(cols[c], out _))
                {
                    AddField(signals, headers[c], cols[c], "stat_key", null);
                }
            }
        }
    }

    static List<string> TokenizeBraceKv(string text, int maxTokens)
    {
        var tokens = new List<string>(256);
        int i = 0, len = text.Length;
        while (i < len && tokens.Count < maxTokens)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < len && text[i + 1] == '/')
            {
                while (i < len && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < len && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i += 2;
                continue;
            }
            if (c == '#')
            {
                while (i < len && text[i] != '\n') i++;
                continue;
            }
            if (c is '{' or '}')
            {
                tokens.Add(c == '{' ? "{" : "}");
                i++;
                continue;
            }
            if (c == '"')
            {
                i++;
                int start = i;
                var sb = new StringBuilder();
                while (i < len && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < len) { i++; sb.Append(text[i++]); }
                    else sb.Append(text[i++]);
                }
                if (i < len) i++;
                tokens.Add(sb.ToString());
                continue;
            }
            int wordStart = i;
            while (i < len && !char.IsWhiteSpace(text[i]) && text[i] is not ('{' or '}' or '"' or ';'))
            {
                if (text[i] == '/' && i + 1 < len && text[i + 1] is '/' or '*') break;
                i++;
            }
            if (i > wordStart)
                tokens.Add(text[wordStart..i]);
            else
                i++;
        }
        return tokens;
    }

    static string StripLuaComments(string text)
    {
        var sb = new StringBuilder(text.Length);
        int i = 0, len = text.Length;
        while (i < len)
        {
            if (text[i] == '-' && i + 1 < len && text[i + 1] == '-')
            {
                if (i + 3 < len && text[i + 2] == '[' && text[i + 3] == '[')
                {
                    i += 4;
                    while (i + 1 < len && !(text[i] == ']' && text[i + 1] == ']')) i++;
                    i += 2;
                }
                else
                {
                    while (i < len && text[i] != '\n') i++;
                }
                continue;
            }
            sb.Append(text[i++]);
        }
        return sb.ToString();
    }

    static string StripInlineComment(string value)
    {
        bool inQuotes = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '"') inQuotes = !inQuotes;
            else if (!inQuotes && (c is ';' or '#' || (c == '/' && i + 1 < value.Length && value[i + 1] == '/')))
                return value[..i];
        }
        return value;
    }

    static void AddField(ExtractedPackSignals signals, string key, string value, string category, string? locKey)
    {
        if (signals.Fields.Count >= MaxSignalsPerFile) return;
        string clean = key.Trim();
        if (!IsCleanSymbol(clean)) return;
        signals.Fields.Add((clean, value.Trim(), category, string.IsNullOrWhiteSpace(locKey) ? null : locKey.Trim()));
    }

    static bool IsCleanSymbol(string s) =>
        s.Length is >= 2 and <= 48
        && char.IsAsciiLetter(s[0])
        && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    static bool TryParsePlausibleNumber(string raw, out double value) =>
        double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
        && double.IsFinite(value)
        && Math.Abs(value) <= 1_000_000_000d;

    static bool IsResourceDefinitionBlock(string blockName) =>
        blockName.Contains("ResourceDef", StringComparison.OrdinalIgnoreCase)
        || blockName.Equals("GameplayResource", StringComparison.OrdinalIgnoreCase)
        || blockName.Equals("Resource", StringComparison.OrdinalIgnoreCase);

    static bool IsDirectResourceCostMapBlock(string blockName) =>
        blockName.Equals("building_cost", StringComparison.OrdinalIgnoreCase)
        || blockName.Equals("cost", StringComparison.OrdinalIgnoreCase)
        || blockName.Equals("costs", StringComparison.OrdinalIgnoreCase)
        || blockName.Equals("ingredients", StringComparison.OrdinalIgnoreCase)
        || blockName.Equals("resources", StringComparison.OrdinalIgnoreCase)
        || blockName.Equals("resource_cost", StringComparison.OrdinalIgnoreCase);

    static bool IsResourceContainerKey(string key) =>
        key.Contains("resource", StringComparison.OrdinalIgnoreCase)
        || key.Contains("cost", StringComparison.OrdinalIgnoreCase)
        || key.Contains("currency", StringComparison.OrdinalIgnoreCase)
        || key.Contains("storage", StringComparison.OrdinalIgnoreCase);
}
