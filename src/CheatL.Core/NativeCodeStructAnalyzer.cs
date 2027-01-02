using System.Buffers.Binary;
using System.Text;

namespace CheatL.Core;

/// <summary>
/// A single official field name and byte offset recovered from live native code string cross-references.
/// </summary>
public sealed record NativeBlueprintField(
    string FieldName,
    int OffsetBytes,
    NumberKind Kind,
    ulong CodeAddress,
    ulong StringAddress,
    bool IsLikelyGameplay,
    bool IsLikelyInternalNoise,
    string Category,
    int ArrayCount = 1,
    bool IsObjectPointer = false);

/// <summary>
/// A struct member offset recovered generically from code cross-references to a registered message/event global
/// (e.g. a gameplay HUD/network message global whose payload pushes [this + offset]).
/// </summary>
public sealed record NativeMessageFieldHint(
    string FieldName,
    string Category,
    int OffsetBytes,
    NumberKind Kind,
    int HitCount);

/// <summary>
/// A cohesive native struct layout recovered from a parser/loader routine in live process memory.
/// </summary>
public sealed record NativeStructBlueprint(
    string Id,
    string Label,
    ulong FunctionRegionStart,
    ulong FunctionRegionEnd,
    string BaseRegister,
    int PointerWidthBytes,
    int EstimatedMinStride,
    int GameplayFieldCount,
    IReadOnlyList<NativeBlueprintField> Fields);

/// <summary>
/// A static global variable recovered from a string-referenced direct memory store in live native code.
/// </summary>
public sealed record NativeStaticGlobalField(
    string FieldName,
    ulong Address,
    NumberKind Kind,
    ulong CodeAddress,
    string Category,
    bool IsVerifiedCvar = false);

/// <summary>
/// Result of read-only live PE string-xref structural analysis (works on unpacked memory even if on-disk PE is packed).
/// </summary>
public sealed record NativeCodeStructAnalysis(
    string ModuleName,
    ulong ModuleBase,
    int PointerWidthBytes,
    int ScannedCodeBytes,
    int CandidateStringCount,
    int MatchedXrefCount,
    IReadOnlyList<NativeStructBlueprint> Blueprints,
    IReadOnlyList<NativeStaticGlobalField> StaticGlobals,
    string Summary,
    IReadOnlyList<NativeMessageFieldHint>? MessageFieldHints = null);

/// <summary>
/// Cross-game generic read-only native struct reconstructor. Reads unpacked PE sections directly from live process
/// memory (bypassing on-disk packers like ASPack/UPX), locates identifier strings in readable sections, traces
/// x86/x64 code cross-references to parser calls, and decodes struct member offsets and widths with zero memory writes.
/// </summary>
public static class NativeCodeStructAnalyzer
{
    const int MaxCodeBytes = 96 * 1024 * 1024;
    const int MaxDataBytes = 48 * 1024 * 1024;
    const int ChunkBytes = 65536;
    const int MaxStructOffset = 0x8000;
    const int MaxClusterCodeGap = 0x2000;
    const uint ScnMemExecute = 0x20000000;
    const uint ScnMemRead = 0x40000000;
    const uint ScnCntCode = 0x00000020;

    readonly record struct PeSection(string Name, ulong VirtualAddress, int VirtualSize, uint Characteristics);
    readonly record struct StringCandidate(ulong Va, string Text, bool IsGameplay, bool IsNoise, string Category);
    readonly record struct RawFieldHit(
        ulong CodeVa,
        ulong CallTarget,
        string BaseRegister,
        int OffsetBytes,
        NumberKind Kind,
        StringCandidate Token);

    readonly record struct RawStaticHit(
        string FieldName,
        ulong Address,
        NumberKind Kind,
        ulong CodeVa,
        ulong CallTarget,
        string Category);

    static readonly string[] GameplayRoots =
    [
        "hp", "mp", "sp", "ap", "ep", "lv", "lvl", "exp", "xp", "gold", "money", "coin", "cash", "credit",
        "cost", "sell", "price", "buy", "str", "dex", "con", "int", "vit", "agi", "luk", "luck", "mind", "wis",
        "atk", "attack", "def", "defense", "dmg", "damage", "armor", "armour", "shield", "guard", "resist",
        "mov", "move", "speed", "spd", "power", "magic", "mana", "health", "life", "stamina", "energy", "hunger",
        "thirst", "morale", "stress", "torch", "torchlight", "resolve", "troop", "ammo", "bullet", "clip", "reload", "cooldown", "range", "radius",
        "hit", "miss", "crit", "critical", "evade", "dodge", "steal", "drop", "ratio", "rate", "chance",
        "level", "rank", "tier", "score", "point", "skill", "talent", "perk", "equip", "weapon", "item",
        "slot", "bag", "weight", "carry", "capacity", "max", "min", "cur", "current", "base", "add", "bonus",
        "attr", "stat", "regen", "heal", "cure", "poison", "status", "buff", "flag", "special", "action",
        "turn", "round", "limit", "cap", "num", "count", "use_level", "job", "class", "race", "element"
    ];

    static readonly string[] NoiseTokens =
    [
        "shp", "pic", "bmp", "png", "jpg", "dds", "tga", "tex", "sprite", "icon", "cursor", "font", "fnt",
        "sfx", "bgm", "wav", "mp3", "ogg", "sound", "audio", "voice", "music", "movie", "avi", "video",
        "shadow", "light", "glow", "bloom", "fog", "shader", "mesh", "vertex", "pixel", "color", "alpha",
        "collide", "collision", "bbox", "rect", "zoom", "scale", "plane", "layer", "camera", "viewport",
        "delay", "fps", "frame", "anim", "render", "draw", "blit", "ddraw", "d3d", "opengl", "vulkan",
        "err_msg", "error", "debug", "log", "trace", "assert", "warning", "window", "hwnd", "mutex",
        "talk", "dialog", "msg", "text", "string", "help_string", "caption", "tooltip", "menu", "button",
        "script", "event", "trigger", "ai_", "path", "nav", "waypoint", "disp", "offset_x", "offset_y",
        "head_pic", "batshp", "shape", "no_default", "not_exist", "use_full_screen", "hardware_video", "sk_",
        "serv", "service", "popup", "proc", "thread", "module", "dll", "driver", "codec", "mixer", "midi",
        "pcm", "vorbis", "flac", "fmod", "bink", "mss", "miles", "directx", "dsound", "dinput",
        "spline", "ctrlpoint", "bezier", "tangent", "latency", "resend", "netspeed", "packet", "bandwidth",
        "highlight", "higlight", "trail", "decal", "gizmo", "frustum", "occlusion", "cull", "mipmap",
        "vignette", "chromatic", "foliage", "recast", "detour", "navmesh", "multiplayer", "lobby", "telemetry",
        "lfx_", "lightfx", "alienfx", "webrtc", "nrd_", "dxrt", "blur", "_ao_", "_gi_", "f_pp_",
        "denoiser", "ssr_", "ssao", "taa_", "rtx_", "hdr_", "postprocess", "tonemap", "dof_", "ray_max",
        "flashlight_history",
        "splat", "droppal", "palette", "point_interest", "statetree", "state_tree",
        "behaviortree", "behavior_tree", "tracking",
        "badgemanager", "permissionsmanager", "extension_registry", "ax_ts_", "is_form_submission",
        "current_site_info", "ever_had_load", "blink::", "mojo::"
    ];

    static readonly HashSet<string> OsApiLeadingWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "get", "set", "create", "open", "close", "delete", "destroy", "register", "unregister",
        "query", "enum", "find", "load", "free", "virtual", "heap", "global", "local", "enter",
        "leave", "initialize", "release", "dispatch", "translate", "post", "send", "peek", "wait",
        "sleep", "show", "update", "validate", "invalidate", "begin", "end", "direct", "is", "has",
        "co", "ole", "rtl", "nt", "zw", "wsa", "reg", "sh", "gdi", "imm", "midi", "wave", "mci",
        "rpc", "crypt", "cert", "win", "lstr", "wsprintf", "interlocked", "message", "format",
        "wide", "multi", "unhandled", "terminate", "raise", "output", "debug", "check", "verify"
    };

    static readonly HashSet<string> Win32ApiTailWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "section", "popup", "window", "process", "thread", "handle", "module", "file", "directory",
        "library", "address", "memory", "heap", "mutex", "event", "semaphore", "message", "string",
        "strings", "buffer", "context", "info", "version", "error", "status", "counter", "frequency",
        "device", "surface", "sound", "draw", "input", "object", "present", "alloc", "free", "lock",
        "unlock", "notify", "callback", "hook", "filter", "handler", "create", "destroy", "startup",
        "cleanup", "proc", "id", "pid", "tid", "ex", "class", "rect", "point", "cursor", "icon",
        "font", "brush", "pen", "bitmap", "dc", "menu", "dialog", "box", "ctrl", "control", "registry"
    };

    static readonly HashSet<string> ExactReject = new(StringComparer.OrdinalIgnoreCase)
    {
        "null", "none", "true", "false", "void", "char", "short", "long", "float", "double", "bool",
        "auto", "const", "static", "extern", "return", "switch", "default", "break", "continue",
        "class", "struct", "union", "enum", "public", "private", "protected", "virtual", "inline",
        "kernel32", "user32", "gdi32", "advapi32", "ntdll", "msvcrt", "ddraw", "dsound", "dinput",
        "winmm", "shell32", "ole32", "comctl32", "ws2_32", "opengl32", "d3d9", "d3d11", "dxgi",
        "text", "rdata", "data", "idata", "edata", "rsrc", "reloc", "pdata", "bss", "aspack", "upx0", "upx1",
        "main", "winmain", "dllmain", "start", "init", "exit", "free", "malloc", "calloc", "realloc",
        "memcpy", "memset", "memcmp", "strcpy", "strcmp", "strlen", "sprintf", "printf", "fopen", "fclose",
        "fread", "fwrite", "fseek", "ftell", "atoi", "atof", "strtol", "qsort", "rand", "srand",
        "code", "name", "type", "id", "index", "key", "value", "file", "path", "dir", "url", "http", "https"
    };

    /// <summary>
    /// Analyzes the target process's main executable (or specified module) directly in live memory to reconstruct
    /// official struct layouts and static globals via string cross-references. Strictly read-only (zero writes).
    /// </summary>
    public static NativeCodeStructAnalysis AnalyzeProcess(
        IMemorySource memory,
        ModuleInfo? module = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!memory.IsAlive)
            return Empty("", 0, 4, "目标进程已退出，无法执行原生结构反演。");

        if (module is not null)
        {
            if (module.Address == 0)
                return Empty("", 0, 4, "未找到可读主模块，无法执行原生结构反演。");
            return AnalyzeModuleInMemory(memory, module.Name, module.Address, (ulong)Math.Max(0, module.Length), cancellation);
        }

        var targets = SelectGameAnalysisModules(memory);
        if (targets.Count == 0)
            return Empty("", 0, 4, "未找到可读主模块，无法执行原生结构反演。");

        if (targets.Count == 1)
            return AnalyzeModuleInMemory(memory, targets[0].Name, targets[0].Address, (ulong)Math.Max(0, targets[0].Length), cancellation);

        var mergedBlueprints = new List<NativeStructBlueprint>();
        var mergedGlobals = new Dictionary<ulong, NativeStaticGlobalField>();
        var mergedHints = new List<NativeMessageFieldHint>();
        int totalCode = 0, totalStrings = 0, totalXrefs = 0;
        int ptrWidth = 4;
        var activeModNames = new List<string>();

        foreach (var mod in targets)
        {
            cancellation.ThrowIfCancellationRequested();
            if (mod.Address == 0) continue;
            var part = AnalyzeModuleInMemory(memory, mod.Name, mod.Address, (ulong)Math.Max(0, mod.Length), cancellation);
            totalCode += part.ScannedCodeBytes;
            totalStrings += part.CandidateStringCount;
            totalXrefs += part.MatchedXrefCount;
            if (part.PointerWidthBytes is 4 or 8) ptrWidth = part.PointerWidthBytes;
            if (part.Blueprints.Count > 0 || part.StaticGlobals.Count > 0)
                activeModNames.Add(mod.Name);
            foreach (var bp in part.Blueprints)
            {
                string uniqueId = $"struct_{mergedBlueprints.Count + 1}";
                string label = bp.Label.Contains(mod.Name, StringComparison.OrdinalIgnoreCase)
                    ? bp.Label : $"{mod.Name} · {bp.Label}";
                mergedBlueprints.Add(bp with { Id = uniqueId, Label = label });
            }
            foreach (var g in part.StaticGlobals)
            {
                if (!mergedGlobals.TryGetValue(g.Address, out var existing) || (!existing.IsVerifiedCvar && g.IsVerifiedCvar))
                    mergedGlobals[g.Address] = g;
            }
            if (part.MessageFieldHints is { Count: > 0 })
                mergedHints.AddRange(part.MessageFieldHints);
        }

        var sortedGlobals = DeduplicateAndSortStaticGlobals(mergedGlobals.Values);
        var dedupHints = mergedHints
            .GroupBy(h => (h.FieldName.ToLowerInvariant(), h.OffsetBytes))
            .Select(grp => grp.OrderByDescending(x => x.HitCount).First())
            .OrderByDescending(x => x.HitCount)
            .ToArray();
        string primaryName = activeModNames.Count > 0 ? string.Join("+", activeModNames.Take(3)) : targets[0].Name;
        int gameplayFields = mergedBlueprints.Sum(b => b.GameplayFieldCount);
        string summary = mergedBlueprints.Count > 0 || sortedGlobals.Length > 0
            ? $"多模块活体结构反演完成（{primaryName}）：发现 {mergedBlueprints.Count} 组结构体蓝图（{gameplayFields} 项玩法字段）与 {sortedGlobals.Length} 项静态全局。"
            : $"已扫描 {targets.Count} 个游戏模块（{totalCode / 1024} KiB），未发现可反演的原生结构蓝图或控制台变量。";
        return new NativeCodeStructAnalysis(primaryName, targets[0].Address, ptrWidth, totalCode, totalStrings, totalXrefs,
            mergedBlueprints, sortedGlobals, summary, dedupHints);
    }

    /// <summary>
    /// Analyzes a PE image already loaded at <paramref name="moduleBase"/> inside <paramref name="memory"/>.
    /// </summary>
    public static NativeCodeStructAnalysis AnalyzeModuleInMemory(
        IMemorySource memory,
        string moduleName,
        ulong moduleBase,
        ulong declaredSize,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        byte[] header = new byte[4096];
        if (!TryReadExact(memory, moduleBase, header))
            return Empty(moduleName, moduleBase, 4, $"无法读取模块 {moduleName} 的内存 PE 头。");

        if (!TryParsePeHeader(header, moduleBase, out int pointerWidth, out var sections))
            return Empty(moduleName, moduleBase, 4, $"模块 {moduleName} 内存头不是标准 PE 格式。");

        var codeSlices = new List<(ulong Va, byte[] Bytes)>();
        var dataSlices = new List<(ulong Va, byte[] Bytes)>();
        int totalCode = 0;
        int totalData = 0;

        foreach (var sec in sections)
        {
            cancellation.ThrowIfCancellationRequested();
            if (sec.VirtualSize <= 0) continue;
            string lowerName = sec.Name.ToLowerInvariant();
            if (lowerName is ".rsrc" or ".reloc" or ".idata" or ".pdata" or ".aspack" or ".adata")
                continue;

            bool isCode = (sec.Characteristics & (ScnMemExecute | ScnCntCode)) != 0
                || lowerName is ".text" or ".code" or "code";
            bool isReadable = (sec.Characteristics & ScnMemRead) != 0 || lowerName is ".rdata" or ".data" or ".rodata";

            if (isCode && totalCode < MaxCodeBytes)
            {
                int want = Math.Min(sec.VirtualSize, MaxCodeBytes - totalCode);
                byte[] buf = ReadSectionBounded(memory, sec.VirtualAddress, want, cancellation);
                if (buf.Length > 0)
                {
                    codeSlices.Add((sec.VirtualAddress, buf));
                    totalCode += buf.Length;
                }
            }
            // Some packed/merged PE sections carry both code and data; also scan non-code readable sections for strings
            if (!isCode && isReadable && totalData < MaxDataBytes)
            {
                int want = Math.Min(sec.VirtualSize, MaxDataBytes - totalData);
                byte[] buf = ReadSectionBounded(memory, sec.VirtualAddress, want, cancellation);
                if (buf.Length > 0)
                {
                    dataSlices.Add((sec.VirtualAddress, buf));
                    totalData += buf.Length;
                }
            }
        }

        // Fallback: if packed PE merged everything into executable sections and no separate data slices exist, scan code slices for strings too
        if (dataSlices.Count == 0 && codeSlices.Count > 0)
            dataSlices.AddRange(codeSlices);

        if (codeSlices.Count == 0 || dataSlices.Count == 0)
            return Empty(moduleName, moduleBase, pointerWidth, $"模块 {moduleName} 未发现可读代码或数据节区。");

        return AnalyzeBuffers(moduleName, moduleBase, pointerWidth, codeSlices, dataSlices, cancellation, memory);
    }

    /// <summary>
    /// Pure in-memory buffer analyzer (used both by live memory scanner and offline unit tests).
    /// Also extracts static C/C++ field-descriptor reflection tables (TYPEDESCRIPTION/DATADESC) and
    /// live named-float console variable tables (cvar_t / ConVar) across game modules.
    /// </summary>
    public static NativeCodeStructAnalysis AnalyzeBuffers(
        string moduleName,
        ulong moduleBase,
        int pointerWidth,
        IReadOnlyList<(ulong Va, byte[] Bytes)> codeSlices,
        IReadOnlyList<(ulong Va, byte[] Bytes)> dataSlices,
        CancellationToken cancellation = default,
        IMemorySource? liveMemory = null)
    {
        var stringByVa = ExtractCandidateStrings(dataSlices, cancellation);
        var rawHits = new List<RawFieldHit>();
        var rawStatics = new List<RawStaticHit>();
        var staticGlobals = new Dictionary<ulong, NativeStaticGlobalField>();
        int matchedXrefs = 0;

        if (stringByVa.Count > 0)
        {
            ulong minStrVa = ulong.MaxValue, maxStrVa = 0;
            foreach (ulong va in stringByVa.Keys)
            {
                if (va < minStrVa) minStrVa = va;
                if (va > maxStrVa) maxStrVa = va;
            }

            ulong minDataVa = dataSlices.Min(s => s.Va);
            ulong maxDataVa = dataSlices.Max(s => s.Va + (ulong)s.Bytes.Length);

            foreach (var (codeVa, bytes) in codeSlices)
            {
                cancellation.ThrowIfCancellationRequested();
                if (pointerWidth == 4)
                    ScanX86CodeSlice(codeVa, bytes, stringByVa, minStrVa, maxStrVa, minDataVa, maxDataVa, rawHits, rawStatics, ref matchedXrefs, cancellation);
                else
                    ScanX64CodeSlice(codeVa, bytes, stringByVa, minStrVa, maxStrVa, minDataVa, maxDataVa, rawHits, rawStatics, ref matchedXrefs, cancellation);
            }
        }

        // Filter out registration-table sequential IDs (e.g. RegUserMsg returning 64..128) and live pointer handles
        // (e.g. cvar_t* / factory fn pointers), while extracting generic struct-field offset hints from gameplay message xrefs!
        var messageHints = FilterRawStaticsAndExtractMessageHints(
            rawStatics, codeSlices, pointerWidth, liveMemory, staticGlobals, cancellation);

        var blueprints = new List<NativeStructBlueprint>(ClusterBlueprints(rawHits, pointerWidth));

        // Universal C/C++ static reflection extractors (work across GoldSrc, Source, idTech/Quake, custom C++ engines):
        // 1) Compiler-emitted field-descriptor tables (TYPEDESCRIPTION / DATADESC arrays)
        var tableBlueprints = ExtractFieldDescriptorBlueprints(dataSlices, pointerWidth, blueprints.Count, cancellation);
        blueprints.AddRange(tableBlueprints);

        // 2) Live named-float console variable descriptors (cvar_t / ConVar structs & linked list)
        ExtractCvarStaticGlobals(dataSlices, pointerWidth, staticGlobals, liveMemory, cancellation);

        if (blueprints.Count == 0 && staticGlobals.Count == 0 && messageHints.Count == 0)
        {
            int scanned = codeSlices.Sum(s => s.Bytes.Length);
            return new NativeCodeStructAnalysis(moduleName, moduleBase, pointerWidth, scanned, stringByVa.Count, matchedXrefs, [], [],
                $"模块 {moduleName} 未提取到可反演的配置/结构体字段或控制台变量。", []);
        }

        var sortedStatics = DeduplicateAndSortStaticGlobals(staticGlobals.Values);

        int totalCodeBytes = codeSlices.Sum(s => s.Bytes.Length);
        int totalFields = blueprints.Sum(b => b.Fields.Count);
        int gameplayFields = blueprints.Sum(b => b.GameplayFieldCount);
        string summary = blueprints.Count > 0 || sortedStatics.Length > 0
            ? $"从 {moduleName}（{(pointerWidth == 4 ? "x86" : "x64")} 活体镜像）反演出 {blueprints.Count} 组原生结构体蓝图（{totalFields} 个正式字段，含 {gameplayFields} 个玩法属性）与 {sortedStatics.Length} 项静态全局。"
            : $"已扫描 {moduleName}（{totalCodeBytes / 1024} KiB 代码、{stringByVa.Count} 候选词、{matchedXrefs} 处引用），暂未成簇还原出多字段结构体。";

        return new NativeCodeStructAnalysis(
            moduleName,
            moduleBase,
            pointerWidth,
            totalCodeBytes,
            stringByVa.Count,
            matchedXrefs,
            blueprints,
            sortedStatics,
            summary,
            messageHints);
    }

    static Dictionary<ulong, StringCandidate> ExtractCandidateStrings(
        IReadOnlyList<(ulong Va, byte[] Bytes)> dataSlices,
        CancellationToken cancellation)
    {
        var result = new Dictionary<ulong, StringCandidate>();
        foreach (var (sliceVa, bytes) in dataSlices)
        {
            cancellation.ThrowIfCancellationRequested();
            int i = 0;
            while (i < bytes.Length)
            {
                // Must start at index 0 or right after a NUL byte (C-string boundary)
                if (i > 0 && bytes[i - 1] != 0)
                {
                    i++;
                    continue;
                }
                if (!IsIdentStart(bytes[i]))
                {
                    i++;
                    continue;
                }
                int start = i;
                while (i < bytes.Length && i - start <= 42 && IsIdentChar(bytes[i]))
                    i++;

                int len = i - start;
                // Must be NUL-terminated right after the identifier
                if (len is >= 2 and <= 40 && i < bytes.Length && bytes[i] == 0)
                {
                    string token = Encoding.ASCII.GetString(bytes, start, len);
                    if (TryClassifyIdentifier(token, out bool isGameplay, out bool isNoise, out string category))
                    {
                        ulong va = sliceVa + (ulong)start;
                        result[va] = new StringCandidate(va, token, isGameplay, isNoise, category);
                    }
                }
                i++;
            }
        }
        return result;
    }

    public static bool TryClassifyIdentifier(string token, out bool isGameplay, out bool isNoise, out string category)
    {
        isGameplay = false;
        isNoise = false;
        category = "generic";

        if (ExactReject.Contains(token)) return false;
        if (token.StartsWith("__", StringComparison.Ordinal) || token.StartsWith("AV", StringComparison.Ordinal)) return false;
        if (token.All(c => char.IsUpper(c) || char.IsDigit(c) || c == '_') && token.Length <= 3 && !token.Equals("HP", StringComparison.Ordinal) && !token.Equals("MP", StringComparison.Ordinal) && !token.Equals("SP", StringComparison.Ordinal) && !token.Equals("AP", StringComparison.Ordinal) && !token.Equals("LV", StringComparison.Ordinal) && !token.Equals("EXP", StringComparison.Ordinal))
            return false;
        // Reject Win32 API CamelCase ending in A/W like CreateFileA, GetTickCount
        if (token.Length >= 8 && !token.Contains('_') && char.IsUpper(token[0]) && token[^1] is 'A' or 'W' && char.IsLower(token[^2]))
            return false;
        // Reject OpenGL / Vulkan / EGL / CLR-GC low-level runtime API symbols (e.g. glBindBufferRange, glDepthRange, GCRegionRange)
        if ((token.Length >= 5 && token.StartsWith("gl", StringComparison.Ordinal) && char.IsUpper(token[2]))
            || (token.Length >= 6 && (token.StartsWith("wgl", StringComparison.Ordinal) || token.StartsWith("egl", StringComparison.Ordinal)) && char.IsUpper(token[3]))
            || (token.Length >= 5 && token.StartsWith("vk", StringComparison.Ordinal) && char.IsUpper(token[2]))
            || token.StartsWith("GCRegion", StringComparison.Ordinal)
            || token.StartsWith("GCHeap", StringComparison.Ordinal))
            return false;
        // Reject pure digits with leading underscore
        if (token[0] == '_' && token.Skip(1).All(char.IsDigit))
            return false;

        string lower = token.ToLowerInvariant();
        bool hasSnake = token.Contains('_');
        bool hasCamel = !hasSnake && token.Any(char.IsLower) && token.Skip(1).Any(char.IsUpper);

        string[] parts = SplitTokenWords(token);
        foreach (string n in NoiseTokens)
        {
            bool hit = n.Contains('_') || n.Length >= 6
                ? lower.Contains(n, StringComparison.Ordinal)
                : parts.Contains(n);
            if (hit)
            {
                isNoise = true;
                category = "internal_noise";
                return true;
            }
        }

        // Reject Win32 / COM / CRT / DirectX PascalCase API symbol names (e.g. GetLastActivePopup, EnterCriticalSection,
        // DirectSoundCreate, VirtualAlloc) BEFORE gameplay substring matching (so "Critical" in EnterCriticalSection or
        // "Current" in GetCurrentThreadId never false-triggers), without rejecting short engine messages like SetFOV or
        // genuine gameplay accessors like GetPlayerHealth.
        if (!hasSnake && char.IsUpper(token[0]) && token.Length >= 10 && OsApiLeadingWords.Contains(parts[0])
            && (parts.Length >= 3 || (parts.Length == 2 && parts[1].Length >= 5))
            && (Win32ApiTailWords.Contains(parts[^1]) || !parts.Any(p => GameplayRoots.Contains(p))))
            return false;

        foreach (string root in GameplayRoots)
        {
            if (lower == root || parts.Any(p => p == root) || (root.Length >= 4 && lower.Contains(root, StringComparison.Ordinal)))
            {
                isGameplay = true;
                category = CategorizeToken(lower, parts);
                return true;
            }
        }

        // Still accept clean snake_case or camelCase identifiers (min 4 chars) as generic struct members
        if ((hasSnake || hasCamel) && token.Length >= 4 && token.Any(char.IsLetter))
        {
            category = "generic";
            return true;
        }
        return false;
    }

    static string[] SplitTokenWords(string token)
    {
        var words = new List<string>();
        var sb = new StringBuilder();
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (c == '_')
            {
                if (sb.Length > 0) { words.Add(sb.ToString().ToLowerInvariant()); sb.Clear(); }
                continue;
            }
            bool splitHere = false;
            if (i > 0 && sb.Length > 0 && char.IsUpper(c))
            {
                char prev = token[i - 1];
                if (char.IsLower(prev) || char.IsDigit(prev))
                    splitHere = true;
                else if (char.IsUpper(prev) && i + 1 < token.Length && char.IsLower(token[i + 1]))
                    splitHere = true;
            }
            if (splitHere)
            {
                words.Add(sb.ToString().ToLowerInvariant());
                sb.Clear();
            }
            sb.Append(c);
        }
        if (sb.Length > 0) words.Add(sb.ToString().ToLowerInvariant());
        return words.ToArray();
    }

    static string CategorizeToken(string lower, string[] parts)
    {
        if (HasAny(lower, parts, "hp", "health", "life", "mp", "mana", "sp", "stamina", "energy", "shield", "heal", "regen", "stress", "torch", "torchlight", "morale"))
            return "survival";
        if (HasAny(lower, parts, "atk", "attack", "def", "defense", "dmg", "damage", "str", "con", "dex", "int", "mind", "vit", "agi", "luk", "power", "magic", "armor", "armour", "crit", "hit", "miss", "resist", "weapon"))
            return "combat";
        if (HasAny(lower, parts, "gold", "money", "coin", "cash", "credit", "cost", "sell", "price", "buy", "steal"))
            return "economy";
        if (HasAny(lower, parts, "exp", "xp", "lv", "lvl", "level", "rank", "tier", "score", "skill", "job", "resolve"))
            return "growth";
        if (HasAny(lower, parts, "mov", "move", "speed", "spd", "ap", "action", "turn", "round", "range", "cooldown"))
            return "movement";
        if (HasAny(lower, parts, "equip", "item", "slot", "bag", "ammo", "carry", "weight", "max_num", "flag", "special"))
            return "equipment";
        return "stat";
    }

    static bool HasAny(string lower, string[] parts, params string[] keys)
    {
        foreach (string k in keys)
        {
            if (lower == k || parts.Contains(k) || (k.Length >= 4 && lower.Contains(k, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    static int ScoreCategory(string cat) => cat switch
    {
        "currency" => 8,
        "gameplay" => 7,
        "survival" => 6,
        "combat" => 5,
        "economy" => 5,
        "movement" => 5,
        "growth" => 4,
        "equipment" => 3,
        "stat" => 3,
        "generic" => 1,
        _ => 0
    };

    static void ScanX86CodeSlice(
        ulong codeVa,
        byte[] bytes,
        Dictionary<ulong, StringCandidate> stringByVa,
        ulong minStrVa,
        ulong maxStrVa,
        ulong minDataVa,
        ulong maxDataVa,
        List<RawFieldHit> rawHits,
        List<RawStaticHit> rawStatics,
        ref int matchedXrefs,
        CancellationToken cancellation)
    {
        int len = bytes.Length;
        for (int i = 0; i < len - 5; i++)
        {
            if ((i & 0xFFFF) == 0) cancellation.ThrowIfCancellationRequested();

            int immPos = -1;
            int nextAfterRef = -1;
            byte op = bytes[i];
            if (op == 0x68) // push imm32
            {
                immPos = i + 1;
                nextAfterRef = i + 5;
            }
            else if (op is >= 0xB8 and <= 0xBF) // mov reg32, imm32
            {
                immPos = i + 1;
                nextAfterRef = i + 5;
            }
            else if (op == 0xC7 && i + 8 <= len && bytes[i + 1] == 0x44 && bytes[i + 2] == 0x24) // mov [esp+disp8], imm32
            {
                immPos = i + 4;
                nextAfterRef = i + 8;
            }
            else if (op == 0xC7 && i + 7 <= len && bytes[i + 1] == 0x04 && bytes[i + 2] == 0x24) // mov [esp], imm32
            {
                immPos = i + 3;
                nextAfterRef = i + 7;
            }
            else
            {
                continue;
            }

            uint imm = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(immPos, 4));
            if (imm < minStrVa || imm > maxStrVa || !stringByVa.TryGetValue(imm, out var token))
                continue;

            matchedXrefs++;
            ulong xrefVa = codeVa + (ulong)i;

            // Find the call that consumes this string (usually within 0..28 bytes forward)
            int callEnd = FindNextCallX86(bytes, nextAfterRef, Math.Min(len, nextAfterRef + 32), out ulong callTarget);
            if (callEnd >= 0)
            {
                // 1) Look AFTER this call (up to next call/ret or 44 bytes) for `mov [baseReg+disp], eax/ax/al` or `fstp [baseReg+disp]`
                //    This accurately handles MSVC pipelining where `push next_string` precedes the store of the current call's EAX!
                if (TryDecodePostCallStoreX86(bytes, callEnd, Math.Min(len, callEnd + 44), minDataVa, maxDataVa,
                        out string baseReg, out int disp, out NumberKind kind, out ulong staticAddr))
                {
                    if (staticAddr != 0)
                    {
                        rawStatics.Add(new RawStaticHit(token.Text, staticAddr, kind, xrefVa, callTarget, token.Category));
                    }
                    else if (disp is >= 0 and <= MaxStructOffset)
                    {
                        rawHits.Add(new RawFieldHit(xrefVa, callTarget, baseReg, disp, kind, token));
                    }
                    continue;
                }

                // 2) Fallback: check BEFORE the call (up to 20 bytes before xref) for `lea reg, [baseReg+disp]` passed as out-param
                int lookBackStart = Math.Max(0, i - 20);
                if (TryDecodeLeaOutParamX86(bytes, lookBackStart, callEnd, out string leaBase, out int leaDisp))
                {
                    if (leaDisp is >= 0 and <= MaxStructOffset)
                        rawHits.Add(new RawFieldHit(xrefVa, callTarget, leaBase, leaDisp, NumberKind.Int32, token));
                }
            }
        }
    }

    static int FindNextCallX86(byte[] bytes, int start, int limit, out ulong callTarget)
    {
        callTarget = 0;
        for (int p = start; p < limit - 1; p++)
        {
            byte b = bytes[p];
            if (b is 0xC3 or 0xC2 or 0xCC) return -1; // ret / int3
            // Skip immediate/displacement operand bytes of common MSVC pipelined instructions so bytes like 0xCC in
            // `mov [esi+0x1CC], eax` (89 86 CC 01 00 00) are never mistaken for INT3/RET.
            if (b == 0x68 && p + 5 <= limit) { p += 4; continue; } // push imm32
            if (b == 0x6A && p + 2 <= limit) { p += 1; continue; } // push imm8
            if (b == 0x83 && p + 3 <= limit) { p += 2; continue; } // add/sub reg, imm8
            if (b is 0x89 or 0x8B or 0x8D && p + 2 <= limit)
            {
                byte m = bytes[p + 1];
                int mod = (m >> 6) & 3;
                int rm = m & 7;
                int skip = mod switch
                {
                    0 when rm == 5 => 5,
                    0 when rm == 4 => 2,
                    0 => 1,
                    1 when rm == 4 => 3,
                    1 => 2,
                    2 when rm == 4 => 6,
                    2 => 5,
                    3 => 1,
                    _ => 1
                };
                if (p + skip < limit) { p += skip; continue; }
            }
            if (b == 0xE8 && p + 5 <= limit)
            {
                int rel = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(p + 1, 4));
                callTarget = unchecked((ulong)(p + 5 + rel));
                return p + 5;
            }
            if (b == 0xFF && p + 2 <= limit)
            {
                byte modrm = bytes[p + 1];
                int regOp = (modrm >> 3) & 7;
                if (regOp == 2) // call r/m32
                {
                    int mod = (modrm >> 6) & 3;
                    int rm = modrm & 7;
                    int insLen = mod switch
                    {
                        0 when rm == 5 => 6,
                        0 when rm == 4 => 3,
                        0 => 2,
                        1 when rm == 4 => 4,
                        1 => 3,
                        2 when rm == 4 => 7,
                        2 => 6,
                        3 => 2,
                        _ => 2
                    };
                    if (p + insLen <= limit)
                    {
                        callTarget = 0xFFFF_0000UL | (uint)modrm;
                        return p + insLen;
                    }
                }
            }
        }
        return -1;
    }

    static bool TryDecodePostCallStoreX86(
        byte[] bytes,
        int start,
        int limit,
        ulong minDataVa,
        ulong maxDataVa,
        out string baseReg,
        out int disp,
        out NumberKind kind,
        out ulong staticAddr)
    {
        baseReg = "";
        disp = 0;
        kind = NumberKind.Int32;
        staticAddr = 0;

        for (int p = start; p < limit - 1; p++)
        {
            byte b = bytes[p];
            // Stop at next call or ret
            if (b is 0xE8 or 0xC3 or 0xC2 or 0xCC) return false;

            // Skip `push imm32` (68 xx xx xx xx) — MSVC pipelines next key push before storing EAX!
            if (b == 0x68 && p + 5 <= limit) { p += 4; continue; }
            // Skip `add esp, imm8` (83 C4 xx)
            if (b == 0x83 && p + 3 <= limit && bytes[p + 1] == 0xC4) { p += 2; continue; }
            // Skip `push imm8` (6A xx)
            if (b == 0x6A && p + 2 <= limit) { p += 1; continue; }

            // `A3 <abs32>` : mov [abs32], eax
            if (b == 0xA3 && p + 5 <= limit)
            {
                uint addr = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p + 1, 4));
                if (addr >= minDataVa && addr < maxDataVa)
                {
                    staticAddr = addr;
                    kind = NumberKind.Int32;
                    return true;
                }
            }

            // `66 89 <modrm>` : mov [base+disp], r16 (prefer eax/ax -> reg field 0)
            if (b == 0x66 && p + 3 <= limit && bytes[p + 1] == 0x89)
            {
                if (TryDecodeModRmStore32(bytes, p + 2, limit, requireEax: true, out baseReg, out disp, out uint absAddr))
                {
                    kind = NumberKind.Int16;
                    if (absAddr >= minDataVa && absAddr < maxDataVa) staticAddr = absAddr;
                    return staticAddr != 0 || baseReg.Length > 0;
                }
            }

            // `88 <modrm>` : mov [base+disp], al
            if (b == 0x88 && p + 2 <= limit)
            {
                if (TryDecodeModRmStore32(bytes, p + 1, limit, requireEax: true, out baseReg, out disp, out uint absAddr))
                {
                    kind = NumberKind.Byte;
                    if (absAddr >= minDataVa && absAddr < maxDataVa) staticAddr = absAddr;
                    return staticAddr != 0 || baseReg.Length > 0;
                }
            }

            // `89 <modrm>` : mov [base+disp], eax (reg==0)
            if (b == 0x89 && p + 2 <= limit)
            {
                if (TryDecodeModRmStore32(bytes, p + 1, limit, requireEax: true, out baseReg, out disp, out uint absAddr))
                {
                    kind = NumberKind.Int32;
                    if (absAddr >= minDataVa && absAddr < maxDataVa) staticAddr = absAddr;
                    return staticAddr != 0 || baseReg.Length > 0;
                }
            }

            // `D9 <modrm>` (regOp == 3 -> fstp dword [base+disp]) / `DD <modrm>` (regOp == 3 -> fstp qword [base+disp])
            if (b is 0xD9 or 0xDD && p + 2 <= limit)
            {
                byte modrm = bytes[p + 1];
                if (((modrm >> 3) & 7) == 3 && TryDecodeModRmMem32(bytes, p + 1, limit, out baseReg, out disp, out uint absAddr))
                {
                    kind = b == 0xD9 ? NumberKind.Float32 : NumberKind.Float64;
                    if (absAddr >= minDataVa && absAddr < maxDataVa) staticAddr = absAddr;
                    return staticAddr != 0 || baseReg.Length > 0;
                }
            }

            // `F3 0F 11` / `F2 0F 11` : movss/movsd [base+disp], xmm0
            if (b is 0xF3 or 0xF2 && p + 4 <= limit && bytes[p + 1] == 0x0F && bytes[p + 2] == 0x11)
            {
                if (TryDecodeModRmStore32(bytes, p + 3, limit, requireEax: true, out baseReg, out disp, out uint absAddr))
                {
                    kind = b == 0xF3 ? NumberKind.Float32 : NumberKind.Float64;
                    if (absAddr >= minDataVa && absAddr < maxDataVa) staticAddr = absAddr;
                    return staticAddr != 0 || baseReg.Length > 0;
                }
            }
        }
        return false;
    }

    static bool TryDecodeLeaOutParamX86(byte[] bytes, int start, int limit, out string baseReg, out int disp)
    {
        baseReg = "";
        disp = 0;
        for (int p = start; p < limit - 2; p++)
        {
            if (bytes[p] == 0x8D) // lea r32, [base+disp]
            {
                if (TryDecodeModRmMem32(bytes, p + 1, limit, out string br, out int d, out _)
                    && br.Length > 0 && br != "esp" && br != "ebp" && d is > 0 and <= MaxStructOffset)
                {
                    baseReg = br;
                    disp = d;
                    return true;
                }
            }
        }
        return false;
    }

    static bool TryDecodeModRmStore32(
        byte[] bytes, int modrmPos, int limit, bool requireEax,
        out string baseReg, out int disp, out uint absAddr)
    {
        baseReg = "";
        disp = 0;
        absAddr = 0;
        byte modrm = bytes[modrmPos];
        int reg = (modrm >> 3) & 7;
        if (requireEax && reg != 0) return false;
        return TryDecodeModRmMem32(bytes, modrmPos, limit, out baseReg, out disp, out absAddr);
    }

    static bool TryDecodeModRmMem32(
        byte[] bytes, int modrmPos, int limit,
        out string baseReg, out int disp, out uint absAddr)
    {
        baseReg = "";
        disp = 0;
        absAddr = 0;
        byte modrm = bytes[modrmPos];
        int mod = (modrm >> 6) & 3;
        int rm = modrm & 7;
        if (mod == 3) return false; // register-to-register, not memory
        if (rm == 4) return false;  // skip SIB (usually stack [esp+...] or complex index)

        if (mod == 0 && rm == 5)
        {
            if (modrmPos + 5 > limit) return false;
            absAddr = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(modrmPos + 1, 4));
            return true;
        }

        string regName = RegName32(rm);
        if (regName is "esp" or "ebp") return false; // skip stack frame locals

        if (mod == 0)
        {
            baseReg = regName;
            disp = 0;
            return true;
        }
        if (mod == 1)
        {
            if (modrmPos + 2 > limit) return false;
            disp = (sbyte)bytes[modrmPos + 1];
            if (disp < 0) return false;
            baseReg = regName;
            return true;
        }
        if (mod == 2)
        {
            if (modrmPos + 5 > limit) return false;
            disp = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(modrmPos + 1, 4));
            if (disp < 0 || disp > MaxStructOffset) return false;
            baseReg = regName;
            return true;
        }
        return false;
    }

    static void ScanX64CodeSlice(
        ulong codeVa,
        byte[] bytes,
        Dictionary<ulong, StringCandidate> stringByVa,
        ulong minStrVa,
        ulong maxStrVa,
        ulong minDataVa,
        ulong maxDataVa,
        List<RawFieldHit> rawHits,
        List<RawStaticHit> rawStatics,
        ref int matchedXrefs,
        CancellationToken cancellation)
    {
        int len = bytes.Length;
        for (int i = 0; i < len - 7; i++)
        {
            if ((i & 0xFFFF) == 0) cancellation.ThrowIfCancellationRequested();

            // `48 8D <modrm> <disp32>` or `4C 8D <modrm> <disp32>` : lea r64, [rip+disp32]
            byte rex = bytes[i];
            if (rex is not (0x48 or 0x4C) || bytes[i + 1] != 0x8D) continue;
            byte modrm = bytes[i + 2];
            if ((modrm & 0xC7) != 0x05) continue; // mod=00, rm=101 (RIP-relative)

            int rel = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i + 3, 4));
            ulong targetVa = unchecked(codeVa + (ulong)(i + 7) + (ulong)(long)rel);
            if (targetVa < minStrVa || targetVa > maxStrVa || !stringByVa.TryGetValue(targetVa, out var token))
                continue;

            matchedXrefs++;
            ulong xrefVa = codeVa + (ulong)i;
            int nextAfterRef = i + 7;

            int callEnd = FindNextCallX86(bytes, nextAfterRef, Math.Min(len, nextAfterRef + 36), out ulong callTarget);
            if (callEnd >= 0)
            {
                if (TryDecodePostCallStoreX64(codeVa, bytes, callEnd, Math.Min(len, callEnd + 48), minDataVa, maxDataVa,
                        out string baseReg, out int disp, out NumberKind kind, out ulong staticAddr))
                {
                    if (staticAddr != 0)
                    {
                        rawStatics.Add(new RawStaticHit(token.Text, staticAddr, kind, xrefVa, callTarget, token.Category));
                    }
                    else if (disp is >= 0 and <= MaxStructOffset)
                    {
                        rawHits.Add(new RawFieldHit(xrefVa, callTarget, baseReg, disp, kind, token));
                    }
                    continue;
                }

                // Fallback: C++ x64 out-param / by-reference serializer idiom (`lea r8/r9/rdx/rcx, [baseReg + disp]; lea rdx, [rip+"field"]; call serializer->Serialize(...)`)
                if (TryDecodeLeaOutParamX64(bytes, i, callEnd, out string leaBase, out int leaDisp))
                {
                    var inferredKind = InferOutParamScalarKind(token.Text);
                    rawHits.Add(new RawFieldHit(xrefVa, callTarget, leaBase, leaDisp, inferredKind, token));
                }
            }
        }
    }

    static NumberKind InferOutParamScalarKind(string fieldName)
    {
        string low = fieldName.ToLowerInvariant();
        if (low.StartsWith("is_", StringComparison.Ordinal) || low.StartsWith("has_", StringComparison.Ordinal)
            || low.StartsWith("did_", StringComparison.Ordinal) || low.StartsWith("was_", StringComparison.Ordinal)
            || low.StartsWith("b_", StringComparison.Ordinal))
            return NumberKind.Byte;
        if (low.Contains("hp", StringComparison.Ordinal) || low.Contains("health", StringComparison.Ordinal)
            || low.Contains("stress", StringComparison.Ordinal) || low.Contains("torch", StringComparison.Ordinal)
            || low.Contains("stamina", StringComparison.Ordinal) || low.Contains("mana", StringComparison.Ordinal)
            || low.Contains("energy", StringComparison.Ordinal) || low.Contains("shield", StringComparison.Ordinal)
            || low.Contains("ratio", StringComparison.Ordinal) || low.Contains("percent", StringComparison.Ordinal)
            || low.Contains("chance", StringComparison.Ordinal) || low.Contains("rate", StringComparison.Ordinal)
            || low.Contains("speed", StringComparison.Ordinal) || low.Contains("damage", StringComparison.Ordinal))
            return NumberKind.Float32;
        return NumberKind.Int32;
    }

    static bool TryDecodeLeaOutParamX64(byte[] bytes, int xrefPos, int callEnd, out string baseReg, out int disp)
    {
        baseReg = "";
        disp = 0;

        static bool TryReadLeaAt(byte[] buf, int p, int limit, out string bReg, out int d)
        {
            bReg = "";
            d = 0;
            if (p < 0 || p + 3 > limit) return false;
            byte rex = buf[p];
            if (rex is not (0x48 or 0x49 or 0x4C or 0x4D)) return false;
            if (buf[p + 1] != 0x8D) return false;
            byte modrm = buf[p + 2];
            int mod = (modrm >> 6) & 3;
            int reg = ((modrm >> 3) & 7) | ((rex & 0x04) != 0 ? 8 : 0);
            int rm = (modrm & 7) | ((rex & 0x01) != 0 ? 8 : 0);
            // Must target a Win64 argument register (rcx=1, rdx=2, r8=8, r9=9) and use non-SIB/non-RIP base register
            if (reg is not (1 or 2 or 8 or 9)) return false;
            if (mod is not (1 or 2)) return false;
            if ((modrm & 7) == 4) return false;
            string rn = RegName64(rm);
            if (rn is "" or "rsp" or "rbp") return false;

            if (mod == 1)
            {
                if (p + 4 > limit) return false;
                d = (sbyte)buf[p + 3];
            }
            else
            {
                if (p + 7 > limit) return false;
                d = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(p + 3, 4));
            }
            if (d is < 4 or > MaxStructOffset) return false;
            bReg = rn;
            return true;
        }

        // Prefer the closest LEA right BEFORE the string xref (typical MSVC: `lea r8, [rsi+off]; lea rdx, [rip+"key"]; mov rcx, rdi; call`)
        int backLimit = Math.Max(0, xrefPos - 24);
        for (int p = xrefPos - 4; p >= backLimit; p--)
        {
            if (TryReadLeaAt(bytes, p, xrefPos, out baseReg, out disp))
                return true;
        }
        // Secondary: check between string xref and call (`lea rdx, [rip+"key"]; lea r8, [rsi+off]; call`)
        for (int p = xrefPos + 7; p < callEnd - 3; p++)
        {
            if (TryReadLeaAt(bytes, p, callEnd, out baseReg, out disp))
                return true;
        }
        return false;
    }

    static bool TryDecodePostCallStoreX64(
        ulong codeVa,
        byte[] bytes,
        int start,
        int limit,
        ulong minDataVa,
        ulong maxDataVa,
        out string baseReg,
        out int disp,
        out NumberKind kind,
        out ulong staticAddr)
    {
        baseReg = "";
        disp = 0;
        kind = NumberKind.Int32;
        staticAddr = 0;

        for (int p = start; p < limit - 2; p++)
        {
            byte b = bytes[p];
            if (b is 0xE8 or 0xC3 or 0xC2 or 0xCC) return false;
            if (b == 0xFF && (((bytes[p + 1] >> 3) & 7) is 2 or 4)) return false; // indirect call / jmp

            // Skip pipelined `lea r64, [rip+disp32]` (48/4C 8D modrm disp32)
            if (b is 0x48 or 0x4C && p + 7 <= limit && bytes[p + 1] == 0x8D && (bytes[p + 2] & 0xC7) == 0x05)
            {
                p += 6;
                continue;
            }

            // Optional REX prefix (0x40..0x4F)
            byte rex = 0;
            int opPos = p;
            if (b is >= 0x40 and <= 0x4F)
            {
                rex = b;
                opPos = p + 1;
            }
            if (opPos >= limit - 1) return false;
            byte op = bytes[opPos];

            // `F3 [REX] 0F 11` / `F2 [REX] 0F 11` : movss / movsd [base+disp], xmm0
            if (b is 0xF3 or 0xF2)
            {
                int q = p + 1;
                byte fRex = 0;
                if (q < limit && bytes[q] is >= 0x40 and <= 0x4F) { fRex = bytes[q]; q++; }
                if (q + 3 <= limit && bytes[q] == 0x0F && bytes[q + 1] == 0x11)
                {
                    if (TryDecodeModRmStore64(codeVa, bytes, q + 2, limit, fRex, out baseReg, out disp, out ulong ripAddr))
                    {
                        kind = b == 0xF3 ? NumberKind.Float32 : NumberKind.Float64;
                        if (ripAddr >= minDataVa && ripAddr < maxDataVa) staticAddr = ripAddr;
                        return staticAddr != 0 || baseReg.Length > 0;
                    }
                }
            }

            // `66 [REX] 89` : mov [base+disp], ax
            if (b == 0x66)
            {
                int q = p + 1;
                byte wRex = 0;
                if (q < limit && bytes[q] is >= 0x40 and <= 0x4F) { wRex = bytes[q]; q++; }
                if (q + 2 <= limit && bytes[q] == 0x89)
                {
                    if (TryDecodeModRmStore64(codeVa, bytes, q + 1, limit, wRex, out baseReg, out disp, out ulong ripAddr))
                    {
                        kind = NumberKind.Int16;
                        if (ripAddr >= minDataVa && ripAddr < maxDataVa) staticAddr = ripAddr;
                        return staticAddr != 0 || baseReg.Length > 0;
                    }
                }
            }

            // `[REX] 88` (Byte) / `[REX] 89` (Int32 or Int64 if REX.W)
            if (op is 0x88 or 0x89 && opPos + 2 <= limit)
            {
                if (TryDecodeModRmStore64(codeVa, bytes, opPos + 1, limit, rex, out baseReg, out disp, out ulong ripAddr))
                {
                    kind = op == 0x88
                        ? NumberKind.Byte
                        : ((rex & 0x08) != 0 ? NumberKind.Int64 : NumberKind.Int32);
                    if (ripAddr >= minDataVa && ripAddr < maxDataVa) staticAddr = ripAddr;
                    return staticAddr != 0 || baseReg.Length > 0;
                }
            }
        }
        return false;
    }

    static bool TryDecodeModRmStore64(
        ulong codeVa, byte[] bytes, int modrmPos, int limit, byte rex,
        out string baseReg, out int disp, out ulong ripTarget)
    {
        baseReg = "";
        disp = 0;
        ripTarget = 0;
        byte modrm = bytes[modrmPos];
        int reg = ((modrm >> 3) & 7) | (((rex & 0x04) != 0) ? 8 : 0);
        if (reg != 0) return false; // require RAX/EAX/AL/XMM0 return register
        int mod = (modrm >> 6) & 3;
        int rm = (modrm & 7) | (((rex & 0x01) != 0) ? 8 : 0);
        if (mod == 3) return false;
        if ((rm & 7) == 4) return false; // skip SIB

        if (mod == 0 && (modrm & 7) == 5)
        {
            if (modrmPos + 5 > limit) return false;
            int rel = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(modrmPos + 1, 4));
            ripTarget = unchecked(codeVa + (ulong)(modrmPos + 5) + (ulong)(long)rel);
            return true;
        }

        string regName = RegName64(rm);
        if (regName is "rsp" or "rbp") return false;

        if (mod == 0)
        {
            baseReg = regName;
            disp = 0;
            return true;
        }
        if (mod == 1)
        {
            if (modrmPos + 2 > limit) return false;
            disp = (sbyte)bytes[modrmPos + 1];
            if (disp < 0) return false;
            baseReg = regName;
            return true;
        }
        if (mod == 2)
        {
            if (modrmPos + 5 > limit) return false;
            disp = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(modrmPos + 1, 4));
            if (disp < 0 || disp > MaxStructOffset) return false;
            baseReg = regName;
            return true;
        }
        return false;
    }

    static IReadOnlyList<NativeStructBlueprint> ClusterBlueprints(List<RawFieldHit> rawHits, int pointerWidth)
    {
        if (rawHits.Count == 0) return [];
        var ordered = rawHits.OrderBy(h => h.CodeVa).ToList();
        var clusters = new List<List<RawFieldHit>>();

        foreach (var hit in ordered)
        {
            // Join the most recent compatible cluster (same base register and within function code window)
            List<RawFieldHit>? best = null;
            for (int c = clusters.Count - 1; c >= 0; c--)
            {
                var cl = clusters[c];
                var last = cl[^1];
                if (hit.CodeVa > last.CodeVa + (ulong)MaxClusterCodeGap)
                    break;
                if (string.Equals(last.BaseRegister, hit.BaseRegister, StringComparison.Ordinal))
                {
                    best = cl;
                    break;
                }
            }
            if (best is not null) best.Add(hit);
            else clusters.Add([hit]);
        }

        var result = new List<NativeStructBlueprint>();
        int idx = 0;
        foreach (var cl in clusters)
        {
            // Deduplicate by offset (keep gameplay-prioritized or first hit at each offset)
            var byOffset = new Dictionary<int, NativeBlueprintField>();
            foreach (var h in cl)
            {
                var field = new NativeBlueprintField(
                    h.Token.Text, h.OffsetBytes, h.Kind, h.CodeVa, h.Token.Va,
                    h.Token.IsGameplay, h.Token.IsNoise, h.Token.Category);
                if (!byOffset.TryGetValue(h.OffsetBytes, out var existing)
                    || (!existing.IsLikelyGameplay && field.IsLikelyGameplay))
                {
                    byOffset[h.OffsetBytes] = field;
                }
            }
            if (byOffset.Count < 2) continue;

            var fields = byOffset.Values.OrderBy(f => f.OffsetBytes).ToArray();
            int gameplayCount = fields.Count(f => f.IsLikelyGameplay && !f.IsLikelyInternalNoise);
            if (gameplayCount == 0 && fields.All(f => f.IsLikelyInternalNoise)) continue;

            int minStride = fields.Max(f => f.OffsetBytes + Numbers.Size(f.Kind));
            string topPreview = string.Join(", ", fields
                .Where(f => !f.IsLikelyInternalNoise)
                .OrderByDescending(f => ScoreCategory(f.Category))
                .ThenBy(f => f.OffsetBytes)
                .Take(3)
                .Select(f => f.FieldName));
            if (string.IsNullOrEmpty(topPreview))
                topPreview = string.Join(", ", fields.Take(3).Select(f => f.FieldName));

            idx++;
            result.Add(new NativeStructBlueprint(
                $"bp_{idx}_{cl[0].CodeVa:X}",
                $"原生结构体 #{idx}（{topPreview} 等 {fields.Length} 项）",
                cl[0].CodeVa,
                cl[^1].CodeVa,
                cl[0].BaseRegister,
                pointerWidth,
                minStride,
                gameplayCount,
                fields));
        }

        return result
            .OrderByDescending(b => b.GameplayFieldCount)
            .ThenByDescending(b => b.Fields.Count)
            .ThenBy(b => b.FunctionRegionStart)
            .ToArray();
    }

    static bool TryParsePeHeader(byte[] header, ulong moduleBase, out int pointerWidth, out List<PeSection> sections)
    {
        pointerWidth = 4;
        sections = [];
        if (header.Length < 0x100 || header[0] != (byte)'M' || header[1] != (byte)'Z') return false;
        int eLfanew = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x3C, 4));
        if (eLfanew < 0x40 || eLfanew > header.Length - 26) return false;
        if (header[eLfanew] != (byte)'P' || header[eLfanew + 1] != (byte)'E' || header[eLfanew + 2] != 0 || header[eLfanew + 3] != 0)
            return false;

        ushort sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(eLfanew + 6, 2));
        ushort optSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(eLfanew + 20, 2));
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(eLfanew + 24, 2));
        pointerWidth = magic switch
        {
            0x10B => 4,
            0x20B => 8,
            _ => 0
        };
        if (pointerWidth == 0) return false;

        long secTableLong = (long)eLfanew + 24L + optSize;
        if (sectionCount == 0 || sectionCount > 64 || secTableLong + (long)sectionCount * 40L > header.Length)
            return false;
        int secTable = (int)secTableLong;

        for (int i = 0; i < sectionCount; i++)
        {
            int o = secTable + i * 40;
            string name = Encoding.ASCII.GetString(header, o, 8).TrimEnd('\0');
            uint vSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(o + 8, 4));
            uint vAddr = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(o + 12, 4));
            uint rSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(o + 16, 4));
            uint chars = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(o + 36, 4));
            int effectiveSize = (int)Math.Min(Math.Max(vSize, rSize), 32 * 1024 * 1024U);
            if (effectiveSize > 0)
                sections.Add(new PeSection(name, moduleBase + vAddr, effectiveSize, chars));
        }
        return sections.Count > 0;
    }

    static byte[] ReadSectionBounded(IMemorySource memory, ulong startVa, int totalBytes, CancellationToken cancellation)
    {
        byte[] result = new byte[totalBytes];
        byte[] chunkBuf = new byte[Math.Min(ChunkBytes, totalBytes)];
        int offset = 0;
        int anyRead = 0;
        while (offset < totalBytes)
        {
            cancellation.ThrowIfCancellationRequested();
            int chunk = Math.Min(chunkBuf.Length, totalBytes - offset);
            if (memory.Read(startVa + (ulong)offset, chunkBuf, chunk))
            {
                Buffer.BlockCopy(chunkBuf, 0, result, offset, chunk);
                anyRead += chunk;
            }
            offset += chunk;
        }
        return anyRead > 0 ? result : [];
    }

    static bool TryReadExact(IMemorySource memory, ulong address, byte[] buffer) =>
        memory.Read(address, buffer, buffer.Length);

    static readonly string[] IgnoredGameDllPrefixes =
    [
        "mss32", "mp3dec", "mssv", "a3dapi", "vgui", "steam", "tier0", "vstdlib", "dbg",
        "filesystem", "voice_", "sdl", "fmod", "wwise", "bink", "physx", "pxfoundation", "pxpvd",
        "d3d", "dxgi", "dxcompiler", "dxil", "xaudio", "amd_ags", "amd_fidelityfx", "winpixeventruntime",
        "gamenetworkingsockets", "libsodium", "libprotobuf", "libcrypto", "libssl", "gameoverlayrenderer",
        "nrd", "nvngx", "dlss", "fsr", "sl.", "libxess", "xess", "ffx_", "runtime_dx",
        "eossdk", "eos_", "webrtc", "discord_game_sdk", "galaxy64", "uplay_r1", "ubiorbitapi",
        "avcodec", "avformat", "avutil", "swscale", "swresample", "rmlui", "lfx", "lightfx", "alienfx",
        "renderer", "rd3d", "imagelib", "sourcecontrol", "animdriver",
        "openxr", "openvr", "webview2", "opengl", "vulkan", "msvcr", "msvcp", "vcruntime", "ucrtbase",
        "won", "sierra", "platinfo", "survey", "hl_res", "demoplayer", "libcef", "chrome", "qt5", "qt6"
    ];

    static readonly string[] PriorityGameDllNames =
    [
        "mp.dll", "server.dll", "client.dll", "game.dll", "hw.dll", "sw.dll", "engine.dll",
        "gameassembly.dll", "core.dll", "gamex86.dll", "gamex64.dll"
    ];

    static List<ModuleInfo> SelectGameAnalysisModules(IMemorySource memory)
    {
        var result = new List<ModuleInfo>();
        var main = FindMainModule(memory);
        if (main is { Address: > 0 }) result.Add(main);

        string? gameDir = string.IsNullOrWhiteSpace(memory.ExecutablePath) ? null : Path.GetDirectoryName(memory.ExecutablePath);
        string prefix = string.IsNullOrWhiteSpace(gameDir) ? "" : Path.TrimEndingDirectorySeparator(gameDir) + Path.DirectorySeparatorChar;
        if (prefix.Length == 0) return result;

        var extras = new List<(ModuleInfo Mod, int Priority)>();
        foreach (var m in memory.Modules)
        {
            if (m.Address == 0 || m.Length < 16384) continue;
            if (main is not null && m.Address == main.Address) continue;
            if (string.IsNullOrWhiteSpace(m.Path) || !m.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            string lowName = m.Name.ToLowerInvariant();
            if (!lowName.EndsWith(".dll", StringComparison.Ordinal)) continue;
            if (IgnoredGameDllPrefixes.Any(p => lowName.StartsWith(p, StringComparison.Ordinal))) continue;
            int prio = PriorityGameDllNames.Contains(lowName)
                || lowName.StartsWith("gamedll", StringComparison.Ordinal)
                || lowName.StartsWith("engine_", StringComparison.Ordinal)
                ? 2 : 1;
            extras.Add((m, prio));
        }

        foreach (var item in extras.OrderByDescending(x => x.Priority).ThenByDescending(x => x.Mod.Length).Take(6))
            result.Add(item.Mod);
        return result;
    }

    static string? TryReadAsciiFromSlices(IReadOnlyList<(ulong Va, byte[] Bytes)> slices, ulong va, int maxLen = 64)
    {
        if (va == 0) return null;
        for (int s = 0; s < slices.Count; s++)
        {
            var (baseVa, buf) = slices[s];
            if (va < baseVa || va >= baseVa + (ulong)buf.Length) continue;
            int start = (int)(va - baseVa);
            int end = start;
            int limit = Math.Min(buf.Length, start + maxLen);
            while (end < limit && buf[end] != 0)
            {
                if (buf[end] is < 0x20 or > 0x7E) return null;
                end++;
            }
            if (end >= buf.Length || buf[end] != 0 || end == start) return null;
            return Encoding.ASCII.GetString(buf, start, end - start);
        }
        return null;
    }

    static string? TryReadAsciiFromLiveOrSlices(IReadOnlyList<(ulong Va, byte[] Bytes)> slices, IMemorySource? memory, ulong va, int maxLen = 64)
    {
        string? local = TryReadAsciiFromSlices(slices, va, maxLen);
        if (local is not null || memory is null || va < 0x10000UL) return local;
        byte[] tmp = new byte[maxLen];
        if (!memory.Read(va, tmp, tmp.Length)) return null;
        int end = 0;
        while (end < tmp.Length && tmp[end] != 0)
        {
            if (tmp[end] is < 0x20 or > 0x7E) return null;
            end++;
        }
        if (end == 0 || end >= tmp.Length) return null;
        return Encoding.ASCII.GetString(tmp, 0, end);
    }

    static readonly string[] GameplayCvarKeywords =
    [
        "money", "gold", "health", "armor", "ammo", "clip", "dmg", "damage", "gravity", "speed",
        "cheat", "freeze", "buytime", "c4timer", "roundtime", "timelimit", "friendlyfire",
        "jump", "accelerate", "knockback", "respawn", "stamina", "mana", "energy", "score",
        "autoteambalance", "limitteams", "startmoney", "maxspeed", "forwardspeed", "god", "noclip"
    ];

    static readonly string[] NoiseCvarPrefixes =
    [
        "r_", "gl_", "s_", "snd_", "net_", "voice_", "con_", "v_", "vid_", "tex_", "scr_",
        "hud_", "joy_", "m_", "in_", "sys_", "com_", "fs_", "cl_dl", "sv_dl", "cl_cmd", "cl_up",
        "ex_", "fps_", "graph", "hisound", "bgm", "volume", "gamma", "brightness", "spec_", "sk_"
    ];

    static bool IsGameplayCvarName(string name)
    {
        if (name.Length is < 4 or > 48) return false;
        string low = name.ToLowerInvariant();
        if (!low.Contains('_', StringComparison.Ordinal)) return false;
        for (int i = 0; i < low.Length; i++)
        {
            char ch = low[i];
            if (!(ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_')) return false;
        }
        if (NoiseCvarPrefixes.Any(p => low.StartsWith(p, StringComparison.Ordinal))) return false;
        return GameplayCvarKeywords.Any(k => low.Contains(k, StringComparison.Ordinal));
    }

    static string ClassifyCvarCategory(string name)
    {
        string low = name.ToLowerInvariant();
        if (low.Contains("money") || low.Contains("gold")) return "currency";
        if (low.Contains("health") || low.Contains("armor")) return "survival";
        if (low.Contains("ammo") || low.Contains("clip") || low.Contains("dmg") || low.Contains("damage") || low.Contains("c4")) return "combat";
        if (low.Contains("gravity") || low.Contains("speed") || low.Contains("jump") || low.Contains("accelerate")) return "movement";
        return "gameplay";
    }

    /// <summary>
    /// Universal C/C++ named-float console variable (cvar_t / ConVar) extractor for x86/x64 game modules.
    /// Locates live { const char* name; const char* string; int flags; float value; cvar_t* next; } structs
    /// in data sections and walks the registered linked list (bounded to 512 nodes) across loaded modules.
    /// </summary>
    static void ExtractCvarStaticGlobals(
        IReadOnlyList<(ulong Va, byte[] Bytes)> dataSlices,
        int pointerWidth,
        Dictionary<ulong, NativeStaticGlobalField> staticGlobals,
        IMemorySource? liveMemory,
        CancellationToken cancellation)
    {
        if (pointerWidth != 4) return; // Standard 20-byte x86 cvar_t layout
        var visitedNodes = new HashSet<ulong>();
        var queue = new Queue<ulong>();

        foreach (var (sliceVa, buf) in dataSlices)
        {
            if (buf.Length < 20) continue;
            for (int p = 0; p + 20 <= buf.Length; p += 4)
            {
                if ((p & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                uint nameVa = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(p, 4));
                uint strVa = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(p + 4, 4));
                int flags = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(p + 8, 4));
                float fval = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(p + 12, 4));
                uint nextVa = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(p + 16, 4));

                if (nameVa < 0x10000U || strVa < 0x10000U || flags is < 0 or > 0xFFFFF || !float.IsFinite(fval)) continue;
                string? name = TryReadAsciiFromLiveOrSlices(dataSlices, liveMemory, nameVa, 52);
                if (name is null || name.Length is < 3 or > 48 || !name.Contains('_', StringComparison.Ordinal)) continue;
                string? strVal = TryReadAsciiFromLiveOrSlices(dataSlices, liveMemory, strVa, 24);
                if (strVal is null || !float.TryParse(strVal, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float parsed))
                    continue;
                // Strict validation: either live float matches its string value (initialized cvar), or uninitialized pre-init with next==0
                bool valueMatches = Math.Abs(fval - parsed) <= Math.Max(0.01f, Math.Abs(parsed) * 0.001f);
                if (!valueMatches && !(fval == 0f && nextVa == 0)) continue;

                ulong nodeVa = sliceVa + (ulong)p;
                if (visitedNodes.Add(nodeVa))
                {
                    if (IsGameplayCvarName(name))
                    {
                        ulong valAddr = nodeVa + 12;
                        staticGlobals[valAddr] = new NativeStaticGlobalField(
                            name, valAddr, NumberKind.Float32, nodeVa, ClassifyCvarCategory(name), IsVerifiedCvar: true);
                    }
                    if (liveMemory is not null && nextVa >= 0x10000U && visitedNodes.Count < 2048)
                        queue.Enqueue(nextVa);
                }
            }
        }

        // Follow live cvar_t->next linked list across modules (catches cvars registered inside packed engine DLLs!)
        if (liveMemory is not null)
        {
            byte[] nodeBuf = new byte[20];
            while (queue.Count > 0 && visitedNodes.Count < 2048)
            {
                cancellation.ThrowIfCancellationRequested();
                ulong nodeVa = queue.Dequeue();
                if (!visitedNodes.Add(nodeVa)) continue;
                if (!liveMemory.Read(nodeVa, nodeBuf, 20)) continue;

                uint nameVa = BinaryPrimitives.ReadUInt32LittleEndian(nodeBuf.AsSpan(0, 4));
                uint strVa = BinaryPrimitives.ReadUInt32LittleEndian(nodeBuf.AsSpan(4, 4));
                int flags = BinaryPrimitives.ReadInt32LittleEndian(nodeBuf.AsSpan(8, 4));
                float fval = BinaryPrimitives.ReadSingleLittleEndian(nodeBuf.AsSpan(12, 4));
                uint nextVa = BinaryPrimitives.ReadUInt32LittleEndian(nodeBuf.AsSpan(16, 4));
                if (nameVa < 0x10000U || strVa < 0x10000U || flags is < 0 or > 0xFFFFF || !float.IsFinite(fval)) continue;

                string? name = TryReadAsciiFromLiveOrSlices(dataSlices, liveMemory, nameVa, 52);
                string? strVal = TryReadAsciiFromLiveOrSlices(dataSlices, liveMemory, strVa, 24);
                if (name is null || strVal is null) continue;
                if (float.TryParse(strVal, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float parsed)
                    && Math.Abs(fval - parsed) <= Math.Max(0.01f, Math.Abs(parsed) * 0.001f)
                    && IsGameplayCvarName(name))
                {
                    ulong valAddr = nodeVa + 12;
                    staticGlobals[valAddr] = new NativeStaticGlobalField(
                        name, valAddr, NumberKind.Float32, nodeVa, ClassifyCvarCategory(name), IsVerifiedCvar: true);
                }
                if (nextVa >= 0x10000U) queue.Enqueue(nextVa);
            }
        }
    }

    static bool TryMapFieldDescriptorType(int fieldType, out NumberKind kind)
    {
        switch (fieldType)
        {
            case 0:  // FIELD_FLOAT
            case 15: // FIELD_TIME
                kind = NumberKind.Float32; return true;
            case 10: // FIELD_INTEGER
            case 12: // FIELD_BOOLEAN
                kind = NumberKind.Int32; return true;
            case 16: // FIELD_SHORT
                kind = NumberKind.Int16; return true;
            case 17: // FIELD_CHARACTER
                kind = NumberKind.Byte; return true;
            default:
                kind = default; return false;
        }
    }

    /// <summary>
    /// Universal compiler-emitted C++ struct field reflection table (TYPEDESCRIPTION / DATADESC) extractor.
    /// Detects contiguous runs (>= 4 entries) of { int fieldType; char* fieldName; int offset; short count; short flags; }
    /// in PE data sections and emits NativeStructBlueprint records with exact official field names, offsets, and types.
    /// </summary>
    static List<NativeStructBlueprint> ExtractFieldDescriptorBlueprints(
        IReadOnlyList<(ulong Va, byte[] Bytes)> dataSlices,
        int pointerWidth,
        int existingCount,
        CancellationToken cancellation)
    {
        var results = new List<NativeStructBlueprint>();
        if (pointerWidth != 4) return results;

        foreach (var (sliceVa, buf) in dataSlices)
        {
            if (buf.Length < 64) continue;
            int p = 0;
            while (p + 16 <= buf.Length)
            {
                if ((p & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                if (!TryReadDescriptorEntry(dataSlices, buf, p, out int ft, out string? name, out ulong nameVa, out int off, out short cnt))
                {
                    p += 4;
                    continue;
                }

                // Walk contiguous 16-byte descriptor array
                int runStart = p;
                var fields = new List<NativeBlueprintField>();
                var seenOffsets = new HashSet<int>();
                int runEntries = 0;
                while (p + 16 <= buf.Length && runEntries < 256
                    && TryReadDescriptorEntry(dataSlices, buf, p, out ft, out name, out nameVa, out off, out cnt))
                {
                    runEntries++;
                    if (ft == 3 && seenOffsets.Add(off))
                    {
                        // FIELD_CLASSPTR (object pointer to active item / weapon / component)
                        if (!TryClassifyIdentifier(name!, out bool isGameplay, out bool isNoise, out string category))
                        {
                            isGameplay = false; isNoise = false; category = "pointer";
                        }
                        fields.Add(new NativeBlueprintField(
                            name!, off, pointerWidth == 4 ? NumberKind.Int32 : NumberKind.Int64,
                            sliceVa + (ulong)p, nameVa, isGameplay, isNoise, category,
                            ArrayCount: Math.Max(1, (int)cnt), IsObjectPointer: true));
                    }
                    else if (TryMapFieldDescriptorType(ft, out var kind) && seenOffsets.Add(off))
                    {
                        if (!TryClassifyIdentifier(name!, out bool isGameplay, out bool isNoise, out string category))
                        {
                            isGameplay = false; isNoise = false; category = "other";
                        }
                        fields.Add(new NativeBlueprintField(
                            name!, off, kind, sliceVa + (ulong)p, nameVa, isGameplay, isNoise, category,
                            ArrayCount: Math.Max(1, (int)cnt), IsObjectPointer: false));
                    }
                    p += 16;
                }

                int gameplayCount = fields.Count(f => !f.IsObjectPointer && f.IsLikelyGameplay && !f.IsLikelyInternalNoise);
                int scalarCount = fields.Count(f => !f.IsObjectPointer);
                if (runEntries >= 4 && scalarCount >= 3 && gameplayCount >= 2)
                {
                    int maxEnd = fields.Max(f => f.OffsetBytes + Numbers.Size(f.Kind));
                    int estStride = Math.Max(16, (maxEnd + 15) & ~15);
                    string topNames = string.Join(", ", fields.Where(f => !f.IsObjectPointer && f.IsLikelyGameplay && !f.IsLikelyInternalNoise).Take(3).Select(f => f.FieldName));
                    if (string.IsNullOrEmpty(topNames)) topNames = string.Join(", ", fields.Where(f => !f.IsObjectPointer).Take(3).Select(f => f.FieldName));
                    int idx = existingCount + results.Count + 1;
                    results.Add(new NativeStructBlueprint(
                        $"struct_{idx}",
                        $"反射结构体 #{idx}（{topNames} 等 {fields.Count} 项）",
                        sliceVa + (ulong)runStart,
                        sliceVa + (ulong)p,
                        "table",
                        pointerWidth,
                        estStride,
                        gameplayCount,
                        fields.OrderBy(f => f.OffsetBytes).ToArray()));
                }
            }
        }
        return results;
    }

    static bool TryReadDescriptorEntry(
        IReadOnlyList<(ulong Va, byte[] Bytes)> slices,
        byte[] buf,
        int offset,
        out int fieldType,
        out string? name,
        out ulong nameVa,
        out int fieldOffset,
        out short fieldSize)
    {
        fieldType = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset, 4));
        uint nVa = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(offset + 4, 4));
        fieldOffset = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset + 8, 4));
        fieldSize = BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(offset + 12, 2));
        short flags = BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(offset + 14, 2));
        nameVa = nVa;
        name = null;

        if (fieldType is < 0 or > 18 || nVa < 0x10000U || fieldOffset is < 0 or > MaxStructOffset
            || fieldSize is < 1 or > 256 || flags is < 0 or > 32)
            return false;

        string? s = TryReadAsciiFromSlices(slices, nVa, 52);
        if (s is null || s.Length is < 2 or > 48 || !IsIdentStart((byte)s[0])) return false;
        for (int i = 1; i < s.Length; i++)
            if (!IsIdentChar((byte)s[i])) return false;
        name = s;
        return true;
    }

    static ModuleInfo? FindMainModule(IMemorySource memory)
    {
        if (!string.IsNullOrWhiteSpace(memory.ExecutablePath))
        {
            var byPath = memory.Modules.FirstOrDefault(m =>
                string.Equals(m.Path, memory.ExecutablePath, StringComparison.OrdinalIgnoreCase));
            if (byPath is not null) return byPath;

            string exeName = Path.GetFileName(memory.ExecutablePath);
            var byName = memory.Modules.FirstOrDefault(m =>
                string.Equals(m.Name, exeName, StringComparison.OrdinalIgnoreCase));
            if (byName is not null) return byName;
        }
        return memory.Modules.FirstOrDefault(m => m.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            ?? memory.Modules.FirstOrDefault();
    }

    static bool IsIdentStart(byte b) =>
        (b >= (byte)'A' && b <= (byte)'Z') || (b >= (byte)'a' && b <= (byte)'z') || b == (byte)'_';

    static bool IsIdentChar(byte b) =>
        IsIdentStart(b) || (b >= (byte)'0' && b <= (byte)'9');

    static string RegName32(int rm) => rm switch
    {
        0 => "eax",
        1 => "ecx",
        2 => "edx",
        3 => "ebx",
        4 => "esp",
        5 => "ebp",
        6 => "esi",
        7 => "edi",
        _ => ""
    };

    static string RegName64(int rm) => rm switch
    {
        0 => "rax",
        1 => "rcx",
        2 => "rdx",
        3 => "rbx",
        4 => "rsp",
        5 => "rbp",
        6 => "rsi",
        7 => "rdi",
        8 => "r8",
        9 => "r9",
        10 => "r10",
        11 => "r11",
        12 => "r12",
        13 => "r13",
        14 => "r14",
        15 => "r15",
        _ => ""
    };

    static NativeCodeStructAnalysis Empty(string moduleName, ulong moduleBase, int pointerWidth, string summary) =>
        new(moduleName, moduleBase, pointerWidth, 0, 0, 0, [], [], summary, []);

    static NativeStaticGlobalField[] DeduplicateAndSortStaticGlobals(IEnumerable<NativeStaticGlobalField> items)
    {
        var byName = new Dictionary<string, NativeStaticGlobalField>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in items)
        {
            if (g.Category == "internal_noise") continue;
            if (!byName.TryGetValue(g.FieldName, out var existing))
            {
                byName[g.FieldName] = g;
                continue;
            }
            // Prefer verified cvar_t Float32 > other Float32 > higher category score
            int scoreNew = (g.IsVerifiedCvar ? 100 : 0) + (g.Kind == NumberKind.Float32 ? 20 : 0) + ScoreCategory(g.Category);
            int scoreOld = (existing.IsVerifiedCvar ? 100 : 0) + (existing.Kind == NumberKind.Float32 ? 20 : 0) + ScoreCategory(existing.Category);
            if (scoreNew > scoreOld) byName[g.FieldName] = g;
        }
        return byName.Values
            .OrderByDescending(g => g.IsVerifiedCvar ? 1 : 0)
            .ThenByDescending(g => g.Kind == NumberKind.Float32 ? 1 : 0)
            .ThenByDescending(g => ScoreCategory(g.Category))
            .ThenBy(g => g.Address)
            .ToArray();
    }

    static bool IsInsideAnyLoadedModule(IMemorySource memory, ulong addr)
    {
        foreach (var m in memory.Modules)
        {
            if (m.Length <= 0) continue;
            if (addr >= m.Address && addr < m.Address + (ulong)m.Length) return true;
        }
        return false;
    }

    static bool LooksLikeLivePointerHandle(IMemorySource memory, int raw32)
    {
        uint u = unchecked((uint)raw32);
        if (u < 0x00100000U || u >= 0x7FFF0000U) return false;
        if (IsInsideAnyLoadedModule(memory, u)) return true;
        if ((u & 3U) != 0) return false;
        byte[] probe = new byte[16];
        if (!memory.Read(u, probe, probe.Length)) return false;
        // Check if target memory starts with a valid pointer (e.g. cvar_t->name, vptr, object handle) or printable C-string
        uint firstWord = BinaryPrimitives.ReadUInt32LittleEndian(probe.AsSpan(0, 4));
        if (firstWord >= 0x00100000U && firstWord < 0x7FFF0000U
            && (IsInsideAnyLoadedModule(memory, firstWord) || memory.Read(firstWord, new byte[4], 4)))
            return true;
        int printable = 0;
        for (int i = 0; i < 8 && probe[i] != 0; i++)
        {
            if (probe[i] is >= 0x20 and <= 0x7E) printable++;
            else { printable = 0; break; }
        }
        return printable >= 4;
    }

    static bool IsGameplayMessageHintName(string name)
    {
        string low = name.ToLowerInvariant();
        return low is "money" or "gold" or "coin" or "cash" or "credit" or "account"
            or "ammo" or "ammox" or "clip" or "battery" or "armor" or "shield"
            or "health" or "stamina" or "mana" or "energy" or "score";
    }

    /// <summary>
    /// Filters out registration-table sequential IDs (e.g. RegUserMsg returning 64..128) and live pointer handles
    /// from code-xref static globals, while tracing xrefs to rejected gameplay message globals to recover exact
    /// struct member offsets pushed right after the first message-begin call (e.g. Money -> +0x1CC).
    /// </summary>
    static List<NativeMessageFieldHint> FilterRawStaticsAndExtractMessageHints(
        List<RawStaticHit> rawStatics,
        IReadOnlyList<(ulong Va, byte[] Bytes)> codeSlices,
        int pointerWidth,
        IMemorySource? liveMemory,
        Dictionary<ulong, NativeStaticGlobalField> outputGlobals,
        CancellationToken cancellation)
    {
        var hints = new List<NativeMessageFieldHint>();
        if (rawStatics.Count == 0) return hints;

        // Deduplicate raw static hits by address (keep first)
        var dedupByAddr = new Dictionary<ulong, RawStaticHit>();
        foreach (var hit in rawStatics)
            dedupByAddr.TryAdd(hit.Address, hit);
        var uniqueHits = dedupByAddr.Values.ToList();

        var rejectedAddrs = new HashSet<ulong>();
        var messageGlobals = new List<RawStaticHit>();

        if (liveMemory is not null)
        {
            var int32Hits = uniqueHits.Where(h => h.Kind == NumberKind.Int32).ToList();
            var liveVals = new Dictionary<ulong, int>(int32Hits.Count);
            byte[] buf4 = new byte[4];
            foreach (var h in int32Hits)
            {
                if (liveMemory.Read(h.Address, buf4, 4))
                    liveVals[h.Address] = BinaryPrimitives.ReadInt32LittleEndian(buf4);
            }

            // Group Int32 static stores by (CallTarget, 8KiB code bucket) to detect registration/lookup tables
            foreach (var grp in int32Hits.GroupBy(h => (h.CallTarget, Bucket: h.CodeVa >> 13)))
            {
                var list = grp.ToList();
                if (list.Count < 6) continue;

                var nonZero = new List<(RawStaticHit Hit, int Val)>();
                int ptrLike = 0;
                foreach (var h in list)
                {
                    if (!liveVals.TryGetValue(h.Address, out int v) || v == 0) continue;
                    nonZero.Add((h, v));
                    if (LooksLikeLivePointerHandle(liveMemory, v)) ptrLike++;
                }

                // Signal 1: Pointer / factory / cvar_t* registration table (e.g. weapon_ak47=0x17B7..., skill=0x01DF...)
                if (nonZero.Count >= 4 && ptrLike * 100 >= nonZero.Count * 40)
                {
                    foreach (var h in list) rejectedAddrs.Add(h.Address);
                    continue;
                }

                // Signal 2: Sequential small-integer message/event ID table (e.g. RegUserMsg returning 64..128)
                var smallIds = nonZero.Where(x => x.Val is >= 1 and <= 255).Select(x => x.Val).ToList();
                if (smallIds.Count >= 6)
                {
                    int distinct = smallIds.Distinct().Count();
                    int span = smallIds.Max() - smallIds.Min();
                    if (distinct * 100 >= smallIds.Count * 60 && span <= Math.Max(64, distinct * 3))
                    {
                        foreach (var h in list)
                        {
                            rejectedAddrs.Add(h.Address);
                            if (IsGameplayMessageHintName(h.FieldName))
                                messageGlobals.Add(h);
                        }
                    }
                }
            }

            // Signal 3: Global CallTarget 32-bit string-hash / CRC / FNV / intern-ID initializer table.
            // Unlike single-function registration loops, C++ static string-hash globals (`static uint32_t s_gold = Hash("gold");`)
            // are initialized across many CRT _initterm stubs scattered across .text, all calling the same hash helper and storing
            // high-entropy non-round 32-bit integers (e.g. 15651954, -1919802387).
            static bool LooksLikeHashConstant32(int v) =>
                Math.Abs((long)v) >= 1_000_000L && (v % 1000) != 0;

            foreach (var grp in int32Hits.Where(h => h.CallTarget != 0).GroupBy(h => h.CallTarget))
            {
                var list = grp.ToList();
                if (list.Count < 4) continue;
                int nonZero = 0, hashLike = 0;
                var distinctHashVals = new HashSet<int>();
                foreach (var h in list)
                {
                    if (!liveVals.TryGetValue(h.Address, out int v) || v == 0) continue;
                    nonZero++;
                    if (LooksLikeHashConstant32(v))
                    {
                        hashLike++;
                        distinctHashVals.Add(v);
                    }
                }
                if (nonZero >= 4 && distinctHashVals.Count >= 3 && hashLike * 100 >= nonZero * 60)
                {
                    foreach (var h in list) rejectedAddrs.Add(h.Address);
                }
            }

            // Fallback module-wide string-hash guard (handles indirect/thunked hash calls or inlined per-TU stubs)
            var remainingInt32 = int32Hits.Where(h => !rejectedAddrs.Contains(h.Address)).ToList();
            if (remainingInt32.Count >= 4)
            {
                int remNonZero = 0, remHashLike = 0, remNegHash = 0;
                var remDistinct = new HashSet<int>();
                foreach (var h in remainingInt32)
                {
                    if (!liveVals.TryGetValue(h.Address, out int v) || v == 0) continue;
                    remNonZero++;
                    if (LooksLikeHashConstant32(v))
                    {
                        remHashLike++;
                        remDistinct.Add(v);
                        if (v < -1_000_000) remNegHash++;
                    }
                }
                if (remNonZero >= 4 && remDistinct.Count >= 3 && remHashLike * 100 >= remNonZero * 60
                    && (remNegHash >= 1 || remDistinct.Max() - (long)remDistinct.Min() > 100_000_000L))
                {
                    foreach (var h in remainingInt32)
                    {
                        if (liveVals.TryGetValue(h.Address, out int v) && LooksLikeHashConstant32(v))
                            rejectedAddrs.Add(h.Address);
                    }
                }
            }

            // Also reject individual Int32 code-xref globals whose live value is clearly a module/heap pointer
            // or a huge negative high-entropy 32-bit hash constant.
            foreach (var h in int32Hits)
            {
                if (rejectedAddrs.Contains(h.Address)) continue;
                if (liveVals.TryGetValue(h.Address, out int v)
                    && (LooksLikeLivePointerHandle(liveMemory, v)
                        || (v < -1_000_000 && (v % 1000) != 0)))
                    rejectedAddrs.Add(h.Address);
            }

            // On x64 modules, GetProcAddress/function-pointer tables store 64-bit DLL/code addresses in Int64 slots.
            // Reject individual 64-bit pointer handles and entire registration buckets where >=40% of nonzero slots are pointers.
            var int64Hits = uniqueHits.Where(h => h.Kind == NumberKind.Int64).ToList();
            if (int64Hits.Count > 0)
            {
                var live64 = new Dictionary<ulong, ulong>(int64Hits.Count);
                byte[] buf8 = new byte[8];
                foreach (var h in int64Hits)
                {
                    if (liveMemory.Read(h.Address, buf8, 8))
                        live64[h.Address] = BinaryPrimitives.ReadUInt64LittleEndian(buf8);
                }

                static bool LooksLikeLivePointer64(IMemorySource mem, ulong val)
                {
                    if (val < 0x00000001_00000000UL || val > 0x00007FFF_FFFFFFFFUL) return false;
                    foreach (var m in mem.Modules)
                    {
                        if (m.Address > 0 && m.Length > 0 && val >= m.Address && val < m.Address + (ulong)m.Length)
                            return true;
                    }
                    if ((val & 3UL) == 0)
                    {
                        byte[] probe = new byte[4];
                        if (mem.Read(val, probe, 4)) return true;
                    }
                    return false;
                }

                foreach (var grp in int64Hits.GroupBy(h => (h.CallTarget, Bucket: h.CodeVa >> 14)))
                {
                    var list = grp.ToList();
                    int nonZero = 0, ptrLike = 0;
                    foreach (var h in list)
                    {
                        if (!live64.TryGetValue(h.Address, out ulong v) || v == 0) continue;
                        nonZero++;
                        if (LooksLikeLivePointer64(liveMemory, v)) ptrLike++;
                    }
                    if (nonZero >= 2 && ptrLike * 100 >= nonZero * 40)
                    {
                        foreach (var h in list) rejectedAddrs.Add(h.Address);
                    }
                }

                foreach (var h in int64Hits)
                {
                    if (rejectedAddrs.Contains(h.Address)) continue;
                    if (live64.TryGetValue(h.Address, out ulong v) && LooksLikeLivePointer64(liveMemory, v))
                        rejectedAddrs.Add(h.Address);
                }
            }
        }

        foreach (var h in uniqueHits)
        {
            if (rejectedAddrs.Contains(h.Address)) continue;
            // Standalone code-xref static globals (`push "str"; call fn; mov [global], eax`) are often GetProcAddress
            // slots, audio/service handles, or subsystem singletons unless the token matches a real gameplay category.
            if (ScoreCategory(h.Category) < 3) continue;
            outputGlobals.TryAdd(h.Address, new NativeStaticGlobalField(h.FieldName, h.Address, h.Kind, h.CodeVa, h.Category));
        }

        // Recover exact struct member offsets from code xrefs to rejected gameplay message globals (x86)
        if (pointerWidth == 4 && messageGlobals.Count > 0 && codeSlices.Count > 0)
        {
            foreach (var msg in messageGlobals.Take(12))
            {
                cancellation.ThrowIfCancellationRequested();
                var dispCounts = new Dictionary<int, int>();
                byte[] addrBytes = BitConverter.GetBytes((uint)msg.Address);
                foreach (var (codeVa, bytes) in codeSlices)
                {
                    int len = bytes.Length;
                    for (int i = 0; i <= len - 4; i++)
                    {
                        if (bytes[i] != addrBytes[0] || bytes[i + 1] != addrBytes[1]
                            || bytes[i + 2] != addrBytes[2] || bytes[i + 3] != addrBytes[3])
                            continue;
                        ulong xrefVa = codeVa + (ulong)i;
                        if (Math.Abs((long)xrefVa - (long)msg.CodeVa) < 32) continue; // skip registration store

                        // Find first call after loading message ID (MESSAGE_BEGIN), then read struct member load [reg+disp]
                        int callEnd = FindNextCallX86(bytes, i + 4, Math.Min(len, i + 44), out _);
                        if (callEnd < 0) continue;
                        var seenInSite = new HashSet<int>();
                        int scanEnd = Math.Min(len - 2, callEnd + 24);
                        for (int p = callEnd; p < scanEnd; p++)
                        {
                            byte b = bytes[p];
                            if (b is 0xC3 or 0xC2 or 0xCC) break;
                            // `8B <modrm> <disp32/disp8>` : mov r32, [baseReg + disp]
                            if (b == 0x8B && p + 2 <= scanEnd)
                            {
                                byte modrm = bytes[p + 1];
                                int mod = (modrm >> 6) & 3;
                                int rm = modrm & 7;
                                if (rm == 4 || rm == 5) continue; // skip esp/SIB and ebp
                                int disp = -1;
                                if (mod == 1 && p + 3 <= len)
                                    disp = (sbyte)bytes[p + 2];
                                else if (mod == 2 && p + 6 <= len)
                                    disp = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(p + 2, 4));
                                if (disp is >= 0x10 and <= 0x1000 && (disp & 3) == 0 && seenInSite.Add(disp))
                                    dispCounts[disp] = dispCounts.GetValueOrDefault(disp) + 1;
                            }
                        }
                    }
                }

                if (dispCounts.Count > 0)
                {
                    var top = dispCounts.OrderByDescending(kv => kv.Value).First();
                    if (top.Value >= 2)
                        hints.Add(new NativeMessageFieldHint(msg.FieldName, msg.Category, top.Key, NumberKind.Int32, top.Value));
                }
            }
        }

        return hints;
    }
}
