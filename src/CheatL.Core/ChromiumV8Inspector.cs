// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace CheatL.Core;

public sealed record ChromiumV8VariableMeta(
    string Id,
    string Name,
    string Category = "");

public sealed record ChromiumV8InstallInfo(
    string ShellKind,
    string AppDirectory,
    bool HasProjectMetadata,
    bool IsNonGameDesktopApp);

/// <summary>
/// Cross-game generic, pure-external, read-only inspector for Electron / NW.js / Chromium V8 desktop games
/// (Yami RPG Editor, RPG Maker MV/MZ, Construct 3, PixiJS, Phaser, HTML5/JS games).
/// Handles engine detection, automatic zero-WMI PEB resolution of the active <c>--type=renderer</c> process,
/// and generic loading of project-declared variable/attribute JSON metadata tables.
/// </summary>
public static class ChromiumV8Inspector
{
    const int MaxMetadataFileBytes = 2 * 1024 * 1024;
    const long MaxManifestFileBytes = 32L * 1024 * 1024;
    const uint ProcessQueryLimitedOrVmRead = 0x0400 | 0x0010; // PROCESS_QUERY_INFORMATION | PROCESS_VM_READ
    static readonly ConcurrentDictionary<string, (long Ticks, Dictionary<string, string> HudLabels)> UiHudLabelCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly Regex GlobalVarRefRegex = new(@"<global:([0-9a-zA-Z_-]{4,48})>", RegexOptions.Compiled);
    static readonly Regex LocRefRegex = new(@"<ref:([0-9a-zA-Z_-]{4,48})>", RegexOptions.Compiled);
    static readonly Regex InlineLabelGlobalRegex = new(@"<ref:([0-9a-zA-Z_-]{4,48})>\s*[:：]\s*<global:([0-9a-zA-Z_-]{4,48})>", RegexOptions.Compiled);

    static readonly HashSet<string> KnownNonGameChromiumExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "msedgewebview2", "brave", "opera", "vivaldi", "arc", "chromium",
        "code", "cursor", "windsurf", "antigravity", "discord", "slack", "teams", "ms-teams",
        "notion", "obsidian", "spotify", "wechat", "weixin", "qq", "dingtalk", "feishu", "lark",
        "postman", "figma", "githubdesktop", "clash-verge", "mihomo", "steamwebhelper", "epicwebhelper"
    };

    public static ChromiumV8InstallInfo? TryInspect(string? executablePath, IEnumerable<string?>? moduleNames = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;
        string? dir = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

        string exeStem = Path.GetFileNameWithoutExtension(executablePath);
        bool isKnownNonGame = KnownNonGameChromiumExes.Contains(exeStem);

        bool hasNwModule = moduleNames?.Any(m =>
            !string.IsNullOrEmpty(m) && string.Equals(Path.GetFileName(m), "nw.dll", StringComparison.OrdinalIgnoreCase)) == true;
        bool hasNwFiles = hasNwModule
            || File.Exists(Path.Combine(dir, "nw.dll"))
            || File.Exists(Path.Combine(dir, "nw_100_percent.pak"))
            || File.Exists(Path.Combine(dir, "package.nw"));

        bool hasV8Snapshot = File.Exists(Path.Combine(dir, "v8_context_snapshot.bin"))
            || File.Exists(Path.Combine(dir, "snapshot_blob.bin"));
        bool hasChromePaks = File.Exists(Path.Combine(dir, "resources.pak"))
            && (File.Exists(Path.Combine(dir, "chrome_100_percent.pak"))
                || File.Exists(Path.Combine(dir, "icudtl.dat"))
                || File.Exists(Path.Combine(dir, "ffmpeg.dll")));
        bool hasElectronResources = Directory.Exists(Path.Combine(dir, "resources", "app"))
            || File.Exists(Path.Combine(dir, "resources", "app.asar"))
            || File.Exists(Path.Combine(dir, "resources", "default_app.asar"));

        if (!hasNwFiles && !(hasV8Snapshot && (hasChromePaks || hasElectronResources)) && !hasElectronResources)
            return null;

        string shellKind = hasNwFiles ? "NW.js" : hasElectronResources ? "Electron" : "Chromium";
        bool hasProjectMeta = HasDeclaredProjectMetadata(dir);
        return new ChromiumV8InstallInfo(shellKind, dir, hasProjectMeta, isKnownNonGame);
    }

    static bool HasDeclaredProjectMetadata(string dir) =>
        File.Exists(Path.Combine(dir, "Data", "variables.json"))
        || File.Exists(Path.Combine(dir, "data", "System.json"))
        || File.Exists(Path.Combine(dir, "www", "data", "System.json"))
        || File.Exists(Path.Combine(dir, "resources", "app", "Data", "variables.json"))
        || File.Exists(Path.Combine(dir, "resources", "app", "data", "System.json"))
        || File.Exists(Path.Combine(dir, "index.html"));

    /// <summary>
    /// Loads generic project-declared ID/index -> human-readable name maps from adjacent game JSON tables:
    /// 1) Recursive <c>[{id, name, children?}]</c> trees (e.g. <c>Data/variables.json</c>, <c>Data/attribute.json</c>);
    /// 2) RPG Maker MV/MZ <c>data/System.json</c> (<c>variables[]</c> array).
    /// Pure read-only, bounded size, zero game-specific hardcoding.
    /// </summary>
    public static Dictionary<string, ChromiumV8VariableMeta> LoadProjectVariableCatalog(string? pathHint)
    {
        var map = new Dictionary<string, ChromiumV8VariableMeta>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(pathHint)) return map;

        string? root = Directory.Exists(pathHint) ? pathHint : Path.GetDirectoryName(pathHint);
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return map;

        // Also check parent directory when pathHint is inside a Save/ subdirectory.
        string[] searchRoots = [root, Path.Combine(root, "resources", "app"), Path.GetDirectoryName(root) ?? ""];
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string candidateRoot in searchRoots)
        {
            if (string.IsNullOrEmpty(candidateRoot) || !visited.Add(candidateRoot) || !Directory.Exists(candidateRoot))
                continue;

            TryLoadTreeVariableJson(Path.Combine(candidateRoot, "Data", "variables.json"), map);
            TryLoadTreeVariableJson(Path.Combine(candidateRoot, "Data", "attribute.json"), map);
            TryLoadTreeVariableJson(Path.Combine(candidateRoot, "data", "variables.json"), map);
            TryLoadTreeVariableJson(Path.Combine(candidateRoot, "data", "attribute.json"), map);
            TryLoadSystemVariablesArray(Path.Combine(candidateRoot, "data", "System.json"), map);
            TryLoadSystemVariablesArray(Path.Combine(candidateRoot, "www", "data", "System.json"), map);
            if (map.Count > 0)
            {
                TryEnrichWithUiHudTooltips(Path.Combine(candidateRoot, "Data"), map);
                TryEnrichWithUiHudTooltips(Path.Combine(candidateRoot, "data"), map);
                break;
            }
        }

        return map;
    }

    /// <summary>
    /// Enriches internal variable names (which developers often keep as early prototype names, e.g. 剩余可使用补给)
    /// with the game's actual player-facing HUD tooltip text from <c>manifest.json</c> + <c>localization.json</c>
    /// (e.g. 剩余空闲居民数量). Pure read-only, 100% generic across JSON-UI HTML5/Electron projects, cached by mtime.
    /// </summary>
    static void TryEnrichWithUiHudTooltips(string dataDir, Dictionary<string, ChromiumV8VariableMeta> output)
    {
        if (output.Count == 0 || !Directory.Exists(dataDir)) return;
        string manifestPath = Path.Combine(dataDir, "manifest.json");
        string locPath = Path.Combine(dataDir, "localization.json");
        if (!File.Exists(manifestPath) || !File.Exists(locPath)) return;

        try
        {
            var mfi = new FileInfo(manifestPath);
            var lfi = new FileInfo(locPath);
            if (mfi.Length is <= 16 or > MaxManifestFileBytes || lfi.Length is <= 16 or > MaxMetadataFileBytes * 4)
                return;

            long cacheTicks = mfi.LastWriteTimeUtc.Ticks ^ (lfi.LastWriteTimeUtc.Ticks * 397L);
            if (!UiHudLabelCache.TryGetValue(manifestPath, out var cached) || cached.Ticks != cacheTicks)
            {
                var extracted = ExtractUiHudTooltipBindings(manifestPath, locPath);
                cached = (cacheTicks, extracted);
                UiHudLabelCache[manifestPath] = cached;
            }

            foreach (var (varId, hudLabel) in cached.HudLabels)
            {
                if (!output.TryGetValue(varId, out var meta)) continue;
                if (string.Equals(meta.Name, hudLabel, StringComparison.Ordinal)
                    || meta.Name.Contains(hudLabel, StringComparison.Ordinal))
                    continue;
                output[varId] = meta with { Name = $"{hudLabel}（{meta.Name}）" };
            }
        }
        catch { }
    }

    static Dictionary<string, string> ExtractUiHudTooltipBindings(string manifestPath, string locPath)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var locMap = new Dictionary<string, string>(StringComparer.Ordinal);

        using (var ls = File.OpenRead(locPath))
        using (var ldoc = JsonDocument.Parse(ls, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }))
        {
            WalkLocalizationTable(ldoc.RootElement, locMap, depth: 0);
        }
        if (locMap.Count == 0) return result;

        // Pass 1: Fast streaming/text scan for inline `<ref:LOC_ID>: <global:VAR_ID>` tooltip pairs & `setText` bindings.
        var presetVarCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        using (var ms = File.OpenRead(manifestPath))
        using (var mdoc = JsonDocument.Parse(ms, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }))
        {
            CollectSetTextAndInlineRefs(mdoc.RootElement, presetVarCounts, locMap, result, depth: 0);

            // Keep only dominant (>= 70%) single-variable HUD text bindings per presetId to avoid mislabeling shared labels.
            var dominantPresetVar = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (presetId, counts) in presetVarCounts)
            {
                int total = 0;
                string? bestVar = null;
                int bestCount = 0;
                foreach (var (vid, cnt) in counts)
                {
                    total += cnt;
                    if (cnt > bestCount) { bestCount = cnt; bestVar = vid; }
                }
                if (bestVar != null && total > 0 && bestCount * 10 >= total * 7)
                    dominantPresetVar[presetId] = bestVar;
            }

            if (dominantPresetVar.Count > 0 && mdoc.RootElement.ValueKind == JsonValueKind.Object
                && mdoc.RootElement.TryGetProperty("ui", out var uiRoot))
            {
                WalkUiNodesForHoverTooltips(uiRoot, dominantPresetVar, locMap, result, depth: 0);
            }
        }

        return result;
    }

    static void WalkLocalizationTable(JsonElement el, Dictionary<string, string> locMap, int depth)
    {
        if (depth > 16) return;
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                WalkLocalizationTable(item, locMap, depth + 1);
            return;
        }
        if (el.ValueKind != JsonValueKind.Object) return;

        if (el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
            && el.TryGetProperty("contents", out var cEl) && cEl.ValueKind == JsonValueKind.Object)
        {
            string id = (idEl.GetString() ?? "").Trim();
            string? text = null;
            if (cEl.TryGetProperty("zh-CN", out var zhCn) && zhCn.ValueKind == JsonValueKind.String) text = zhCn.GetString();
            else if (cEl.TryGetProperty("zh", out var zh) && zh.ValueKind == JsonValueKind.String) text = zh.GetString();
            else
            {
                foreach (var p in cEl.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString()))
                    {
                        text = p.Value.GetString();
                        break;
                    }
                }
            }
            if (id.Length is >= 4 and <= 48 && !string.IsNullOrWhiteSpace(text))
                locMap.TryAdd(id, text.Trim());
        }

        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object && prop.Name != "contents")
                WalkLocalizationTable(prop.Value, locMap, depth + 1);
        }
    }

    static void CollectSetTextAndInlineRefs(
        JsonElement el,
        Dictionary<string, Dictionary<string, int>> presetVarCounts,
        Dictionary<string, string> locMap,
        Dictionary<string, string> inlineBindings,
        int depth)
    {
        if (depth > 40) return;
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                CollectSetTextAndInlineRefs(item, presetVarCounts, locMap, inlineBindings, depth + 1);
            return;
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            string s = el.GetString() ?? "";
            if (s.Contains("<ref:", StringComparison.Ordinal) && s.Contains("<global:", StringComparison.Ordinal))
            {
                foreach (Match m in InlineLabelGlobalRegex.Matches(s))
                {
                    string locId = m.Groups[1].Value;
                    string varId = m.Groups[2].Value;
                    if (!inlineBindings.ContainsKey(varId) && locMap.TryGetValue(locId, out string? rawLabel)
                        && TryCleanShortHudLabel(rawLabel, out string clean))
                    {
                        inlineBindings[varId] = clean;
                    }
                }
            }
            return;
        }
        if (el.ValueKind != JsonValueKind.Object) return;

        if (el.TryGetProperty("id", out var cmdId) && cmdId.ValueKind == JsonValueKind.String
            && string.Equals(cmdId.GetString(), "setText", StringComparison.Ordinal)
            && el.TryGetProperty("params", out var pEl) && pEl.ValueKind == JsonValueKind.Object
            && pEl.TryGetProperty("element", out var elemEl) && elemEl.ValueKind == JsonValueKind.Object
            && elemEl.TryGetProperty("presetId", out var pidEl) && pidEl.ValueKind == JsonValueKind.String
            && pEl.TryGetProperty("properties", out var propsEl) && propsEl.ValueKind == JsonValueKind.Array)
        {
            string presetId = pidEl.GetString() ?? "";
            if (presetId.Length >= 4)
            {
                foreach (var pr in propsEl.EnumerateArray())
                {
                    if (pr.ValueKind != JsonValueKind.Object) continue;
                    if (!pr.TryGetProperty("value", out var vEl) || vEl.ValueKind != JsonValueKind.String) continue;
                    string val = (vEl.GetString() ?? "").Trim();
                    var gm = GlobalVarRefRegex.Match(val);
                    if (gm.Success && val == gm.Value)
                    {
                        string varId = gm.Groups[1].Value;
                        if (!presetVarCounts.TryGetValue(presetId, out var map))
                        {
                            map = new Dictionary<string, int>(StringComparer.Ordinal);
                            presetVarCounts[presetId] = map;
                        }
                        map[varId] = map.TryGetValue(varId, out int c) ? c + 1 : 1;
                    }
                }
            }
        }

        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.String)
                CollectSetTextAndInlineRefs(prop.Value, presetVarCounts, locMap, inlineBindings, depth + 1);
        }
    }

    static void WalkUiNodesForHoverTooltips(
        JsonElement el,
        Dictionary<string, string> dominantPresetVar,
        Dictionary<string, string> locMap,
        Dictionary<string, string> output,
        int depth)
    {
        if (depth > 32) return;
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                WalkUiNodesForHoverTooltips(item, dominantPresetVar, locMap, output, depth + 1);
            return;
        }
        if (el.ValueKind != JsonValueKind.Object) return;

        if (el.TryGetProperty("presetId", out var pidEl) && pidEl.ValueKind == JsonValueKind.String
            && dominantPresetVar.TryGetValue(pidEl.GetString() ?? "", out string? varId)
            && el.TryGetProperty("events", out var evsEl) && evsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var ev in evsEl.EnumerateArray())
            {
                if (ev.ValueKind != JsonValueKind.Object) continue;
                if (!ev.TryGetProperty("type", out var tEl) || tEl.ValueKind != JsonValueKind.String
                    || !string.Equals(tEl.GetString(), "mouseenter", StringComparison.Ordinal))
                    continue;
                string? hoverLocId = FindSingleHoverLocRef(ev);
                if (hoverLocId != null && locMap.TryGetValue(hoverLocId, out string? rawLabel)
                    && TryCleanShortHudLabel(rawLabel, out string clean))
                {
                    // Direct HUD mouseenter tooltip takes highest precedence over inline template references.
                    output[varId] = clean;
                    break;
                }
            }
        }

        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array && prop.Name != "events")
                WalkUiNodesForHoverTooltips(prop.Value, dominantPresetVar, locMap, output, depth + 1);
        }
    }

    static string? FindSingleHoverLocRef(JsonElement evEl)
    {
        string raw = evEl.GetRawText();
        var matches = LocRefRegex.Matches(raw);
        if (matches.Count != 1) return null;
        return matches[0].Groups[1].Value;
    }

    static bool TryCleanShortHudLabel(string raw, out string clean)
    {
        clean = (raw ?? "").Trim().TrimEnd(':', '：');
        if (clean.Length is < 2 or > 18) return false;
        if (clean.Contains('\n') || clean.Contains('\r') || clean.Contains('<') || clean.Contains('>'))
            return false;
        return true;
    }

    public static IReadOnlyDictionary<string, string> LoadProjectVariableLabels(string? pathHint)
    {
        var catalog = LoadProjectVariableCatalog(pathHint);
        var labels = new Dictionary<string, string>(catalog.Count, StringComparer.Ordinal);
        foreach (var kv in catalog)
        {
            if (!string.IsNullOrWhiteSpace(kv.Value.Name))
                labels[kv.Key] = kv.Value.Name;
        }
        return labels;
    }

    static void TryLoadTreeVariableJson(string filePath, Dictionary<string, ChromiumV8VariableMeta> output)
    {
        if (!File.Exists(filePath)) return;
        try
        {
            var fi = new FileInfo(filePath);
            if (fi.Length is <= 2 or > MaxMetadataFileBytes) return;
            using var stream = File.OpenRead(filePath);
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                WalkVariableTree(doc.RootElement, "", output, depth: 0);
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (string prop in new[] { "keys", "items", "variables", "attributes", "list", "entries" })
                {
                    if (doc.RootElement.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
                        WalkVariableTree(arr, "", output, depth: 0);
                }
            }
        }
        catch { }
    }

    static void WalkVariableTree(JsonElement array, string category, Dictionary<string, ChromiumV8VariableMeta> output, int depth)
    {
        if (depth > 16 || array.ValueKind != JsonValueKind.Array) return;
        foreach (var el in array.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            string name = el.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                ? (nEl.GetString() ?? "").Trim()
                : "";
            if (el.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                string nextCat = string.IsNullOrEmpty(category) ? name
                    : string.IsNullOrEmpty(name) ? category : $"{category}/{name}";
                WalkVariableTree(children, nextCat, output, depth + 1);
                continue;
            }
            if (el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            {
                string id = (idEl.GetString() ?? "").Trim();
                if (id.Length is >= 4 and <= 64 && !string.IsNullOrWhiteSpace(name) && !output.ContainsKey(id))
                    output[id] = new ChromiumV8VariableMeta(id, name, category);
            }
            if (el.TryGetProperty("key", out var keyEl) && keyEl.ValueKind == JsonValueKind.String)
            {
                string key = (keyEl.GetString() ?? "").Trim();
                if (key.Length is >= 2 and <= 64 && !string.IsNullOrWhiteSpace(name) && !output.ContainsKey(key))
                    output[key] = new ChromiumV8VariableMeta(key, name, category);
            }
        }
    }

    static void TryLoadSystemVariablesArray(string filePath, Dictionary<string, ChromiumV8VariableMeta> output)
    {
        if (!File.Exists(filePath)) return;
        try
        {
            var fi = new FileInfo(filePath);
            if (fi.Length is <= 2 or > MaxMetadataFileBytes) return;
            using var stream = File.OpenRead(filePath);
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (!doc.RootElement.TryGetProperty("variables", out var vars) || vars.ValueKind != JsonValueKind.Array)
                return;
            int idx = 0;
            foreach (var v in vars.EnumerateArray())
            {
                if (idx > 0 && v.ValueKind == JsonValueKind.String)
                {
                    string name = (v.GetString() ?? "").Trim();
                    if (name.Length > 0)
                    {
                        string key = $"var[{idx}]";
                        if (!output.ContainsKey(key))
                            output[key] = new ChromiumV8VariableMeta(key, name, "System.variables");
                    }
                }
                idx++;
                if (idx > 4096) break;
            }
        }
        catch { }
    }

    /// <summary>
    /// For multi-process Electron / NW.js / Chromium games, resolves the active <c>--type=renderer</c>
    /// child process hosting the V8 JavaScript heap when the user selected the main browser window process.
    /// Uses fast zero-WMI PEB command-line inspection; returns the original <paramref name="pid"/> if already
    /// a renderer or if no sibling renderer process exists.
    /// </summary>
    public static int TryResolveRendererProcess(int pid, string? executablePath, out bool redirected)
    {
        redirected = false;
        if (pid <= 0 || string.IsNullOrWhiteSpace(executablePath)) return pid;

        string? currentCmd = TryReadProcessCommandLine(pid);
        if (!string.IsNullOrEmpty(currentCmd)
            && currentCmd.Contains("--type=renderer", StringComparison.OrdinalIgnoreCase))
        {
            return pid;
        }

        string procName = Path.GetFileNameWithoutExtension(executablePath);
        int bestPid = pid;
        long bestWorkingSet = -1;
        Process[] siblings;
        try { siblings = Process.GetProcessesByName(procName); }
        catch { return pid; }

        foreach (var proc in siblings)
        {
            using (proc)
            {
                try
                {
                    int spid = proc.Id;
                    if (spid == pid || spid == Environment.ProcessId) continue;
                    string? spath = null;
                    try { spath = proc.MainModule?.FileName; } catch { }
                    if (!string.IsNullOrEmpty(spath)
                        && !string.Equals(spath, executablePath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string? cmd = TryReadProcessCommandLine(spid);
                    if (string.IsNullOrEmpty(cmd)
                        || !cmd.Contains("--type=renderer", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (cmd.Contains("--extension-process", StringComparison.OrdinalIgnoreCase))
                        continue;

                    long ws = 0;
                    try { ws = proc.WorkingSet64; } catch { }
                    if (ws > bestWorkingSet)
                    {
                        bestWorkingSet = ws;
                        bestPid = spid;
                    }
                }
                catch { }
            }
        }

        redirected = bestPid != pid;
        return bestPid;
    }

    /// <summary>
    /// Pure read-only 64-bit Win32 PEB command-line reader (<c>NtQueryInformationProcess</c> + <c>ReadProcessMemory</c>).
    /// Zero WMI overhead (~0.2 ms per process).
    /// </summary>
    public static string? TryReadProcessCommandLine(int pid)
    {
        if (!Environment.Is64BitProcess || pid <= 0) return null;
        using var handle = OpenProcess(ProcessQueryLimitedOrVmRead, false, pid);
        if (handle.IsInvalid) return null;
        try
        {
            if (IsWow64Process(handle, out bool wow64) && wow64) return null;
            int status = NtQueryInformationProcess(handle, 0, out PROCESS_BASIC_INFORMATION pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);
            if (status != 0 || pbi.PebBaseAddress == 0) return null;

            // 64-bit PEB: +0x20 = RTL_USER_PROCESS_PARAMETERS* ProcessParameters
            var ptrBuf = new byte[8];
            if (!ReadProcessMemory(handle, (nuint)(pbi.PebBaseAddress + 0x20UL), ptrBuf, 8, out nuint read) || read < 8)
                return null;
            ulong paramsAddr = BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf);
            if (paramsAddr < 0x10000UL) return null;

            // 64-bit RTL_USER_PROCESS_PARAMETERS: +0x70 = UNICODE_STRING CommandLine (Length:u16, MaxLength:u16, pad:u32, Buffer:u64)
            var usBuf = new byte[16];
            if (!ReadProcessMemory(handle, (nuint)(paramsAddr + 0x70UL), usBuf, 16, out read) || read < 16)
                return null;
            ushort byteLen = BinaryPrimitives.ReadUInt16LittleEndian(usBuf.AsSpan(0, 2));
            ulong strAddr = BinaryPrimitives.ReadUInt64LittleEndian(usBuf.AsSpan(8, 8));
            if (byteLen == 0 || byteLen > 32768 || strAddr < 0x10000UL) return null;

            var strBuf = new byte[byteLen];
            if (!ReadProcessMemory(handle, (nuint)strAddr, strBuf, byteLen, out read) || read < 2)
                return null;
            return Encoding.Unicode.GetString(strBuf, 0, (int)read);
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_BASIC_INFORMATION
    {
        public nint Reserved1;
        public ulong PebBaseAddress;
        public nint Reserved2_0;
        public nint Reserved2_1;
        public nuint UniqueProcessId;
        public nint Reserved3;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsWow64Process(SafeProcessHandle process, [MarshalAs(UnmanagedType.Bool)] out bool wow64);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ReadProcessMemory(SafeProcessHandle process, nuint address, [Out] byte[] buffer, nuint size, out nuint read);

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(SafeProcessHandle processHandle, int processInformationClass,
        out PROCESS_BASIC_INFORMATION processInformation, int processInformationLength, out int returnLength);
}
