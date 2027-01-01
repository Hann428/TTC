// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe;

internal sealed record NativeRttiClassInfo(
    string ModuleName,
    ulong ModuleBase,
    string ClassName,
    ulong VftableAddress,
    ulong CompleteObjectLocatorAddress,
    int PointerWidthBytes,
    int RelevanceScore);

internal sealed record NativeExportScalar(
    string ModuleName,
    string SymbolName,
    ulong Address,
    NumberKind Kind,
    double Value,
    string DisplayValue);

internal sealed record NativeRttiSemanticField(
    string CanonicalKey,
    string OffsetLabel,
    ulong Address,
    NumberKind Kind,
    double NumericValue,
    int ConfidenceRank);

internal sealed record NativeRttiInstance(
    NativeRttiClassInfo ClassInfo,
    ulong InstanceAddress,
    string Origin,
    IReadOnlyList<NativeNeighborSlot> Fields,
    IReadOnlyList<NativeRttiSemanticField>? SemanticFields = null,
    bool IsRootOwned = false,
    string? InstanceDisplayName = null);

internal sealed record NativeNamedResourceScalar(
    string SourceLabel,
    string ResourceName,
    ulong ValueAddress,
    ulong GuardNameAddress,
    byte[] ExpectedGuardNameBytes,
    NumberKind Kind,
    double Value,
    int PriorityScore);

internal sealed record NativeCVarSideEffect(
    ulong CapturedObjectAddress,
    ulong CapturedObjectVftable,
    int PointerHopOffset,
    int ValueOffset,
    int DirtyFlagOffset,
    byte DirtyFlagValue);

internal sealed record NativeTemplatedCVar(
    string ModuleName,
    string TemplateFamily,
    string Name,
    ulong ObjectAddress,
    ulong VftableAddress,
    ulong ValueAddress,
    NumberKind Kind,
    bool IsBoolean,
    int PointerWidthBytes,
    string DisplayValue,
    int PriorityScore,
    IReadOnlyList<NativeCVarSideEffect>? SideEffects = null,
    bool HasOpaqueCallback = false);

internal sealed record NativeInventoryItemScalar(
    string ContainerClassName,
    string ItemId,
    ulong ItemAddress,
    ulong ItemVftableAddress,
    ulong QuantityAddress,
    int Quantity,
    int PointerWidthBytes,
    int PriorityScore);

internal sealed record NativePeDiscoveryResult(
    int PointerWidthBytes,
    IReadOnlyList<NativeExportScalar> ExportGlobals,
    IReadOnlyList<NativeRttiClassInfo> GameplayClasses,
    IReadOnlyList<NativeRttiInstance> Instances,
    int FilteredNoiseClasses,
    long ReadBytes,
    IReadOnlyList<NativeTemplatedCVar>? TemplatedCVars = null,
    IReadOnlyList<NativeInventoryItemScalar>? InventoryItems = null,
    IReadOnlyList<NativeNamedResourceScalar>? NamedResources = null);

/// <summary>
/// Bounded, read-only, zero-injection PE32/PE32+ MSVC RTTI vftable/instance and PE export global data discovery.
/// Follows standard MSVC RTTICompleteObjectLocator layout (x86 signature=0 VA; x64 signature=1 RVA).
/// </summary>
internal static class NativePeRttiDiscovery
{
    const int MaxModules = 8;
    const int MaxSectionReadBytes = 48 * 1024 * 1024;
    const long MaxDiskPeBytes = 512L * 1024 * 1024;
    const uint MaxStaticDataScanBytes = 32 * 1024 * 1024U;
    const long MaxHeapScanBytes = 2048L * 1024 * 1024;
    const long MaxHeapScanMillis = 2500;
    const int MaxClassesToProbe = 512;
    const int MaxInstancesTotal = 24;
    const int MaxRawInstancesScan = 240;
    const int MaxInstancesPerClass = 2;
    const int MaxRootGraphWalks = 12;
    const long MaxRootGraphBytes = 4L * 1024 * 1024;
    const int MaxExportGlobals = 64;
    const int MaxTemplatedCVars = 160;
    const int ChunkSize = 65536;
    const int HeapChunkSize = 262144;

    static readonly HashSet<string> SystemModulePrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ntdll", "kernel32", "kernelbase", "user32", "gdi32", "gdi32full", "win32u", "advapi32",
        "shell32", "ole32", "oleaut32", "combase", "comctl32", "comdlg32", "rpcrt4", "sechost",
        "ucrtbase", "msvcrt", "vcruntime", "msvcp", "mfc", "shlwapi", "shcore", "ws2_32",
        "winmm", "wininet", "winhttp", "crypt32", "bcrypt", "imm32", "uxtheme", "dwmapi",
        "d3d", "dxgi", "ddraw", "dsound", "dinput", "opengl32", "glu32", "xinput", "xaudio",
        "version", "dbghelp", "imagehlp", "psapi", "setupapi", "cfgmgr32", "powrprof",
        "avrt", "mmdevapi", "audioses", "clbcatq", "msctf", "textinputframework", "coremessaging",
        "profapi", "ntmarta", "wintrust", "msasn1", "ncrypt", "sspicli", "iphlpapi", "dnsapi",
        // Common third-party graphics/upscaler/codec/physics/audio/network/overlay middleware DLLs shipped beside native game binaries
        "amd_ags", "amd_fidelityfx", "d3dcompiler", "dxcompiler", "dxil", "gfsdk", "gfesdk",
        "libxess", "xess", "ffx_", "nrd", "nvngx", "dlss", "fsr", "sl.", "runtime_dx",
        "libfbxsdk", "nvtoolsext", "nvapi", "physx", "pxfoundation", "pxpvd", "winpixeventruntime",
        "fmod", "wwise", "bink", "avcodec", "avformat", "avutil", "swscale", "swresample",
        "steam_api", "steamclient", "tier0_s", "vstdlib_s", "gameoverlayrenderer",
        "gamenetworkingsockets", "eossdk", "eos_", "webrtc", "discord_game_sdk", "galaxy64", "uplay_r1", "ubiorbitapi",
        "libsodium", "libprotobuf", "libhttpclient", "libcurl", "libcrypto", "libssl",
        "rmlui", "lfx", "lightfx", "alienfx", "openxr", "openvr", "cef", "libcef", "chrome_elf", "webview2",
        "renderer", "rd3d", "imagelib", "sourcecontrol", "animdriver",
        "tbb", "concrt", "vcomp", "openal", "sdl", "glfw", "zlib", "crashpad", "sentry"
    };

    static readonly string[] NoiseClassPrefixes =
    [
        "std::", "boost::", "atl::", "wtl::", "wil::", "wrl::", "microsoft::", "windows::", "directx::",
        "wpfgui::", "rlink::", "rlink_", "xbox::", "xal::", "playfab", "alembic::",
        "hkcd", "hkp", "hka", "ak::", "wwise::", "bink::",
        "type_info", "bad_", "__non_rtti", "ios_base", "basic_", "locale", "facet", "codecvt",
        "ctype", "numpunct", "num_get", "num_put", "time_get", "time_put", "moneypunct",
        "cobject", "cexception", "cole", "csimpleexception", "cmemoryexception", "cfileexception",
        "carchiveexception", "cnotsupportedexception", "cresourceexception", "cuserexception",
        "cwnd", "cdialog", "cframewnd", "cview", "cdocument", "cwinapp", "cwinthread", "ccmdtarget",
        "cdc", "cgdiobject", "cbitmap", "cbrush", "cfont", "cpen", "cmenu", "cbutton", "cedit",
        "clistbox", "ccombobox", "cstatic", "ctoolbar", "cstatusbar", "cfile", "cstring", "carchive",
        "cptrarray", "cptrlist", "cmap", "carray", "clist", "cpoint", "crect", "csize",
        "iunknown", "idispatch", "istream", "istorage", "d3d", "dxgi", "id3d", "idxgi",
        "imgui", "sdl_", "glfw", "vulkan", "vk", "al_", "fmod", "wwise", "bink", "rad_",
        "rtti::", "reflection::", "meta::", "bt::", "aiperception::", "gui::", "ui::",
        "social::", "online::", "lobby::", "matchmaking::", "workshop::", "savegame::",
        "validation::", "tests::", "story::", "barksystem::"
    ];

    static readonly string[] NoiseClassKeywords =
    [
        "exception", "allocator", "iterator", "streambuf", "iostream", "ostream", "istream",
        "mutex", "lock", "thread", "socket", "stream", "serializer", "deserializer", "parser",
        "lexer", "logger", "log_", "shader", "texture", "mesh", "vertex", "pixel", "renderer",
        "render", "camera", "light", "shadow", "particle", "audio", "sound", "music", "voice",
        "font", "glyph", "cursor", "tooltip", "scrollbar", "textbox", "checkbox", "dropdown",
        "widget", "panel", "window", "dialog", "button", "menu", "canvas", "sprite", "atlas",
        "profiler", "debug", "crash", "telemetry", "analytics", "http", "json", "xml", "zip",
        "timesource", "clock", "stopwatch", "scheduler", "dispatcher", "eventloop", "callback",
        "notifier", "observer", "delegate", "handler", "listener", "surface", "framebuffer",
        "swapchain", "pipeline", "buffer", "decoder", "encoder", "mixer", "resampler",
        "hashtable", "hashmap", "rbtree", "bvh", "octree", "quadtree", "collision", "physics",
        "rigidbody", "network", "packet", "protocol", "crypto", "compress", "archive",
        "filesystem", "gamepad", "joystick", "keyboard", "mouse", "clipboard", "ime", "locale",
        "crtti", "rtti", "enumtype", "enumeration", "enumproperty", "propertybuilder",
        "propertydesc", "propertyinfo", "typedesc", "typeinfo", "classdesc", "classinfo",
        "metaclass", "reflection", "descriptor", "factory", "registry", "binder", "scriptbinding",
        "multiplayer", "propertyinout", "propertybase", "propertybinding", "propertytyped",
        "prop_internals", "valuesetter", "valuegetter", "propertygetter", "propertysetter",
        "sevent", "evn_", "event", "message", "signal", "command", "animaction", "activitymodule",
        "cnd_", "act_", "example", "dummy", "mock", "backup", "validator", "validation",
        "tutorial", "hud", "healthbar", "staminabar", "gui", "speech", "animator", "appearance",
        "condition", "bark", "scoreboard", "sensor", "teleport", "waitlogic", "scriptcondition",
        "recordedstate", "vismodule", "logic", "node", "assetmanager",
        "cappmodule", "appmodule", "playfab", "xbox", "leaderboard", "cloudupload", "clouddownload",
        "dragobject", "dragdata", "droparea", "slotinterface", "logitem", "logdata", "logtem",
        "query", "achievement", "userservices", "storagedevice", "controllerstate", "overlay",
        "interactionresult", "tableentry", "tableentries", "sideeffect", "requirement", "buildoptions",
        "prng", "minstd", "mersenne", "xorshift"
    ];

    static readonly (string Token, int Score)[] GameplayClassKeywords =
    [
        ("player", 14), ("hero", 12), ("character", 11), ("avatar", 10), ("protagonist", 10),
        ("health", 14), ("stamina", 12), ("mana", 12), ("energy", 10), ("fury", 10), ("rage", 10),
        ("shield", 11), ("armor", 11), ("oxygen", 9), ("hunger", 8), ("infection", 8),
        ("inventory", 12), ("wallet", 12), ("money", 12), ("gold", 12), ("currency", 11), ("cash", 11),
        ("ammo", 11), ("weapon", 10), ("gun", 8), ("wand", 8), ("spell", 8), ("potion", 7), ("skill", 10), ("stat", 10), ("attribute", 10), ("legend", 8), ("cooldown", 7),
        ("durability", 10), ("craft", 8), ("item", 8), ("equip", 8), ("bag", 8), ("backpack", 9),
        ("unit", 8), ("actor", 7), ("entity", 7), ("creature", 7), ("fighter", 8), ("soldier", 8),
        ("party", 9), ("squad", 9), ("troop", 8), ("army", 8), ("team", 7), ("ally", 7),
        ("ability", 8), ("combat", 8), ("battle", 8), ("damage", 7), ("score", 7), ("xp", 8), ("experience", 8),
        ("game", 5), ("world", 5), ("session", 5), ("level", 5), ("stage", 4),
        ("manager", 5), ("controller", 6), ("module", 4), ("gamestate", 7), ("playerstate", 10),
        ("unitstate", 8), ("battlestate", 8), ("resource", 8), ("economy", 8), ("status", 7)
    ];

    internal sealed record PeSection(string Name, uint VirtualAddress, uint VirtualSize, uint Characteristics);

    internal sealed record PeLayout(
        ModuleInfo Module,
        int PointerWidthBytes,
        IReadOnlyList<PeSection> Sections,
        uint ExportRva,
        uint ExportSize);

    /// <summary>
    /// Fast check for ProbeSession routing: returns true if a non-Godot/Unity/Unreal/Lua process has
    /// inspectable PE modules containing valid MSVC RTTI gameplay classes or writable PE export global data.
    /// </summary>
    internal static bool MatchesSource(IMemorySource source)
    {
        if (!source.IsAlive || source.Modules.Count == 0) return false;
        if (GodotPackLocation.ReadVersion(source.ExecutablePath) is not null) return false;
        if (GameMakerDataWinInspector.TryLocateDataWin(source.ExecutablePath) is not null) return false;

        var candidates = SelectCandidateModules(source);
        foreach (var mod in candidates.Take(4))
        {
            var layout = TryReadPeLayout(source, mod);
            if (layout == null) continue;
            if (HasWritableExportGlobals(source, layout)) return true;
            var cvars = new List<NativeTemplatedCVar>();
            if (ScanModuleRttiClasses(source, layout, maxClasses: 4, out _, out _, cvars).Count > 0 || cvars.Count > 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Static disk-only preflight check for EngineDetector (reads bounded PE headers/sections without touching any process).
    /// Also checks up to 2 largest non-middleware sibling DLLs for thin-launcher native games.
    /// </summary>
    internal static bool HasDiskNativePeEvidence(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath)) return false;
        if (GameMakerDataWinInspector.TryLocateDataWin(executablePath) is not null) return false;
        if (HasSingleFileDiskNativePeEvidence(executablePath)) return true;

        try
        {
            string? dir = Path.GetDirectoryName(executablePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            var siblingDlls = new DirectoryInfo(dir)
                .EnumerateFiles("*.dll", SearchOption.TopDirectoryOnly)
                .Where(f => f.Length is >= 16384 and <= MaxDiskPeBytes && !IsSystemModule(Path.GetFileNameWithoutExtension(f.Name)))
                .OrderByDescending(f => f.Length)
                .Take(2);
            foreach (var dll in siblingDlls)
            {
                if (HasSingleFileDiskNativePeEvidence(dll.FullName)) return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        return false;
    }

    static bool HasSingleFileDiskNativePeEvidence(string pePath)
    {
        try
        {
            var info = new FileInfo(pePath);
            if (info.Length is < 256 or > MaxDiskPeBytes) return false;
            using var stream = File.OpenRead(pePath);
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var headers = pe.PEHeaders;
            if (headers.PEHeader is not { } opt) return false;
            int ptrSize = opt.Magic == PEMagic.PE32Plus ? 8 : opt.Magic == PEMagic.PE32 ? 4 : 0;
            if (ptrSize == 0) return false;

            // Check writable exported data symbols
            var expDir = opt.ExportTableDirectory;
            if (expDir.Size > 0 && expDir.RelativeVirtualAddress > 0)
            {
                var sec = headers.SectionHeaders.FirstOrDefault(s =>
                    expDir.RelativeVirtualAddress >= (uint)s.VirtualAddress
                    && expDir.RelativeVirtualAddress < (uint)s.VirtualAddress + (uint)Math.Max(s.VirtualSize, s.SizeOfRawData));
                if (sec.SizeOfRawData > 0)
                {
                    var writableRanges = headers.SectionHeaders
                        .Where(IsWritableDataSection)
                        .Select(s => ((uint)s.VirtualAddress, (uint)Math.Max(s.VirtualSize, s.SizeOfRawData)))
                        .ToArray();
                    if (writableRanges.Length > 0 && DiskHasExportInRanges(pe, expDir.RelativeVirtualAddress, writableRanges))
                        return true;
                }
            }

            // Check for non-noise MSVC RTTI descriptors in .rdata/.data sections
            foreach (var sec in headers.SectionHeaders)
            {
                if (sec.SizeOfRawData is <= 0 or > MaxSectionReadBytes) continue;
                bool isData = (sec.SectionCharacteristics & (SectionCharacteristics.ContainsInitializedData | SectionCharacteristics.MemRead)) != 0
                              && (sec.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0;
                if (!isData) continue;
                var data = pe.GetSectionData(sec.VirtualAddress).GetContent();
                if (HasNonNoiseRttiTypeDescriptor(data.AsSpan()))
                    return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            return false;
        }
    }

    internal static NativePeDiscoveryResult Discover(IMemorySource source, BoundedReader budget, NativeCodeStructAnalysis? codeAnalysis = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);
        long bytesBefore = budget.Bytes;

        int pointerWidth = NativeStructureClusterer.DetectPointerSize(source);
        var exports = new List<NativeExportScalar>();
        var gameplayClasses = new List<NativeRttiClassInfo>();
        var templatedCVars = new List<NativeTemplatedCVar>();
        int filteredNoise = 0;

        var modules = SelectCandidateModules(source);
        var layouts = new List<PeLayout>();
        foreach (var mod in modules)
        {
            if (!source.IsAlive) break;
            var layout = TryReadPeLayout(source, mod);
            if (layout == null) continue;
            pointerWidth = layout.PointerWidthBytes;
            layouts.Add(layout);

            if (exports.Count < MaxExportGlobals)
                CollectExportGlobals(source, layout, exports, MaxExportGlobals - exports.Count);

            var found = ScanModuleRttiClasses(source, layout, maxClasses: 320, out int noiseCount, out _, templatedCVars);
            filteredNoise += noiseCount;
            gameplayClasses.AddRange(found);
        }

        var rankedCVars = templatedCVars
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.PriorityScore).First())
            .OrderByDescending(c => c.PriorityScore)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxTemplatedCVars)
            .ToArray();

        var topClasses = gameplayClasses
            .OrderByDescending(c => c.RelevanceScore)
            .ThenBy(c => c.ClassName.Length)
            .ThenBy(c => c.ClassName, StringComparer.Ordinal)
            .GroupBy(c => (c.ModuleName, c.ClassName))
            .Select(g => g.First())
            .GroupBy(c => c.VftableAddress)
            .Select(g => g.First())
            .Take(MaxClassesToProbe)
            .ToArray();

        var instances = new List<NativeRttiInstance>();
        IReadOnlyList<NativeInventoryItemScalar> inventoryItems = [];
        IReadOnlyList<NativeNamedResourceScalar> namedResources = [];
        if (topClasses.Length > 0 && source.IsAlive)
        {
            var byVftable = topClasses.ToDictionary(c => c.VftableAddress);
            var seenInstances = new HashSet<ulong>();
            var countPerClass = new Dictionary<ulong, int>();

            // Phase 1: check static pointers inside module writable data sections (.data/.bss), including bounded
            // static-root component graph walks (e.g. .data -> Player -> component table / inventory container -> Health/Stamina/Money)
            foreach (var layout in layouts)
            {
                if (instances.Count >= MaxRawInstancesScan) break;
                ScanStaticPointersForInstances(source, layout, layouts, byVftable, seenInstances, countPerClass, instances);
            }

            // Phase 2A: Priority heap scan for high-value core vital/wallet/player classes not yet discovered from static roots
            var missingPriorityVftables = topClasses
                .Where(c => (c.RelevanceScore >= 28 || IsMultiInstanceGameplayClass(c.ClassName) || IsInventoryContainerClass(c.ClassName))
                            && countPerClass.GetValueOrDefault(c.VftableAddress) < GetPerClassInstanceCap(c.ClassName))
                .ToDictionary(c => c.VftableAddress);
            if (missingPriorityVftables.Count > 0 && source.IsAlive)
            {
                ScanHeapForInstances(source, pointerWidth, missingPriorityVftables, seenInstances, countPerClass, instances, MaxHeapScanBytes / 2, MaxHeapScanMillis / 2);
            }

            // Phase 2B: fast, time-bounded heap scan for remaining top gameplay classes
            if (instances.Count < MaxRawInstancesScan && source.IsAlive)
            {
                ScanHeapForInstances(source, pointerWidth, byVftable, seenInstances, countPerClass, instances, MaxHeapScanBytes, MaxHeapScanMillis);
            }

            // Phase 3: Generic C++ inventory container vector expansion (Ammo, Crafting Parts, Lockpicks, Consumables, Key Items,
            // plus value-type std::vector<InlineNamedSlot> inventories), code-serializer blueprint enrichment onto live
            // RTTI characters (resolving authoritative Current HP / Stress / XP / Ranks over HUD copies), and static-rooted
            // wallet / singleton discovery.
            if (pointerWidth == 8 && source.IsAlive)
            {
                EnrichCharacterInstancesFromCodeBlueprintsAndConsensus(source, instances, codeAnalysis);
                namedResources = CollectStaticRootedResourceVectors(source, layouts, codeAnalysis, byVftable, seenInstances, countPerClass, instances);
                inventoryItems = CollectInventoryContainerItems(source, layouts, instances);
            }

            if (instances.Count > MaxInstancesTotal)
            {
                instances = instances
                    .OrderByDescending(i => i.SemanticFields is { Count: > 0 })
                    .ThenByDescending(i => !string.IsNullOrEmpty(i.InstanceDisplayName))
                    .ThenByDescending(i => i.IsRootOwned)
                    .ThenByDescending(i => ComputeInstanceQuality(i))
                    .ThenByDescending(i => i.ClassInfo.RelevanceScore)
                    .ThenBy(i => i.ClassInfo.ClassName, StringComparer.Ordinal)
                    .Take(MaxInstancesTotal)
                    .ToList();
            }
        }
        else if (pointerWidth == 8 && layouts.Count > 0 && source.IsAlive)
        {
            namedResources = CollectStaticRootedResourceVectors(source, layouts, codeAnalysis);
        }

        return new NativePeDiscoveryResult(
            pointerWidth,
            exports,
            topClasses,
            instances,
            filteredNoise,
            budget.Bytes - bytesBefore,
            rankedCVars,
            inventoryItems,
            namedResources);
    }

    internal static bool IsNoiseClassName(string className)
    {
        if (string.IsNullOrWhiteSpace(className) || className.Length < 2) return true;
        // Post-build RTTI scrubbers replace first-party class names with pure decimal/hex hashes (e.g. "22067541980818").
        if (className.All(char.IsAsciiDigit)) return true;
        string low = className.ToLowerInvariant();
        if (low.StartsWith("_", StringComparison.Ordinal) || low.StartsWith("?", StringComparison.Ordinal))
            return true;
        // C++ template instantiations: filter STL/allocator/delegate plumbing, but rescue gameplay template entities
        // (e.g. TAttribute<float>, Singleton<PlayerManager>, ResourcePool<Ammo>, StatComponent<Hero>).
        if (className.Contains("?$", StringComparison.Ordinal) || className.Contains('$')
            || className.Contains('<') || className.Contains('`'))
        {
            if (!IsGameplayTemplateClassName(low))
                return true;
        }
        foreach (var p in NoiseClassPrefixes)
            if (low.StartsWith(p, StringComparison.Ordinal)) return true;
        foreach (var kw in NoiseClassKeywords)
            if (low.Contains(kw, StringComparison.Ordinal)) return true;
        return false;
    }

    internal static bool IsGameplayTemplateClassName(string lowClassName)
    {
        if (lowClassName.Contains("std::", StringComparison.Ordinal)
            || lowClassName.Contains("allocator", StringComparison.Ordinal)
            || lowClassName.Contains("basic_string", StringComparison.Ordinal)
            || lowClassName.Contains("vector<", StringComparison.Ordinal)
            || lowClassName.Contains("map<", StringComparison.Ordinal)
            || lowClassName.Contains("unordered_", StringComparison.Ordinal)
            || lowClassName.Contains("shared_ptr", StringComparison.Ordinal)
            || lowClassName.Contains("unique_ptr", StringComparison.Ordinal)
            || lowClassName.Contains("weak_ptr", StringComparison.Ordinal)
            || lowClassName.Contains("function<", StringComparison.Ordinal)
            || lowClassName.Contains("tuple<", StringComparison.Ordinal)
            || lowClassName.Contains("pair<", StringComparison.Ordinal)
            || lowClassName.Contains("hash<", StringComparison.Ordinal)
            || lowClassName.Contains("less<", StringComparison.Ordinal)
            || lowClassName.Contains("delegate", StringComparison.Ordinal)
            || lowClassName.Contains("propertyinout", StringComparison.Ordinal)
            || lowClassName.Contains("iterator", StringComparison.Ordinal))
            return false;
        return lowClassName.Contains("player", StringComparison.Ordinal)
            || lowClassName.Contains("hero", StringComparison.Ordinal)
            || lowClassName.Contains("character", StringComparison.Ordinal)
            || lowClassName.Contains("health", StringComparison.Ordinal)
            || lowClassName.Contains("ammo", StringComparison.Ordinal)
            || lowClassName.Contains("weapon", StringComparison.Ordinal)
            || lowClassName.Contains("inventory", StringComparison.Ordinal)
            || lowClassName.Contains("wallet", StringComparison.Ordinal)
            || lowClassName.Contains("currency", StringComparison.Ordinal)
            || lowClassName.Contains("resourcepool", StringComparison.Ordinal)
            || lowClassName.Contains("tattribute", StringComparison.Ordinal)
            || lowClassName.Contains("statcomponent", StringComparison.Ordinal)
            || lowClassName.Contains("singleton<", StringComparison.Ordinal)
            || lowClassName.Contains("gamemanager", StringComparison.Ordinal);
    }

    internal static int ScoreGameplayClassName(string className)
    {
        if (IsNoiseClassName(className)) return -10;
        int lastSep = className.LastIndexOf("::", StringComparison.Ordinal);
        string leaf = lastSep >= 0 ? className[(lastSep + 2)..] : className;
        string leafLow = leaf.ToLowerInvariant();
        string fullLow = className.ToLowerInvariant();

        // Score primarily on the leaf class name so deep namespaces cannot inflate plumbing classes above concrete gameplay classes.
        int score = 1;
        foreach (var (token, pts) in GameplayClassKeywords)
        {
            if (leafLow.Contains(token, StringComparison.Ordinal))
                score += pts;
        }
        if (score <= 1 && lastSep >= 0)
        {
            foreach (var (token, pts) in GameplayClassKeywords)
            {
                if (fullLow.Contains(token, StringComparison.Ordinal))
                    score += Math.Max(1, pts / 3);
            }
        }
        if (score > 1 && leaf.Length <= 26 && lastSep < 0)
            score += 6;
        if (leafLow.StartsWith("player", StringComparison.Ordinal)
            || leafLow.StartsWith("hero", StringComparison.Ordinal)
            || leafLow.StartsWith("character", StringComparison.Ordinal)
            || leafLow.StartsWith("avatar", StringComparison.Ordinal))
            score += 6;
        if (leaf.Length >= 3 && leaf[0] == 'I' && char.IsAsciiLetterUpper(leaf[1]))
            score -= 6;
        // Demote generic ECS system/processor/factory classes so concrete *Component/*State/*Stats classes are not crowded out,
        // while preserving namespace-qualified concrete inventory/wallet/currency/party systems (e.g. Inventory::System).
        if (leafLow == "system" && lastSep >= 0)
        {
            string nsLow = className[..lastSep].ToLowerInvariant();
            if (nsLow.Contains("inventory", StringComparison.Ordinal)
                || nsLow.Contains("wallet", StringComparison.Ordinal)
                || nsLow.Contains("currency", StringComparison.Ordinal)
                || nsLow.Contains("party", StringComparison.Ordinal)
                || nsLow.Contains("economy", StringComparison.Ordinal)
                || nsLow.Contains("resource", StringComparison.Ordinal))
            {
                score = Math.Max(score, 12);
                return score;
            }
        }
        if (leafLow.EndsWith("system", StringComparison.Ordinal)
            || leafLow.EndsWith("processor", StringComparison.Ordinal)
            || leafLow.EndsWith("dispatcher", StringComparison.Ordinal)
            || leafLow.EndsWith("registry", StringComparison.Ordinal)
            || leafLow.EndsWith("factory", StringComparison.Ordinal)
            || leafLow.EndsWith("loader", StringComparison.Ordinal))
            score -= 12;
        else if (score > 1 && leafLow.EndsWith("component", StringComparison.Ordinal))
            score += 4;
        return score;
    }

    internal static string DemangleMsvcTypeName(string raw)
    {
        // Typical MSVC RTTITypeDescriptor name: ".?AVMyClass@@", ".?AUCPlayer@@", ".?AVPlayer@Game@@"
        string s = raw.Trim();
        if (s.StartsWith(".?AV", StringComparison.Ordinal) || s.StartsWith(".?AU", StringComparison.Ordinal))
            s = s[4..];
        else if (s.StartsWith(".?", StringComparison.Ordinal) && s.Length > 4)
            s = s[4..];

        if (s.EndsWith("@@", StringComparison.Ordinal))
            s = s[..^2];
        if (s.Length == 0) return "";

        var parts = s.Split('@', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "";
        Array.Reverse(parts);
        return string.Join("::", parts);
    }

    static List<ModuleInfo> SelectCandidateModules(IMemorySource source)
    {
        string? exeDir = null;
        if (!string.IsNullOrWhiteSpace(source.ExecutablePath))
        {
            try { exeDir = Path.GetDirectoryName(source.ExecutablePath); }
            catch (ArgumentException) { }
        }

        var result = new List<(int Priority, ModuleInfo Module)>();
        foreach (var mod in source.Modules)
        {
            if (mod.Length < 256 || mod.Address == 0) continue;
            string stem = Path.GetFileNameWithoutExtension(mod.Name);
            if (IsSystemModule(stem)) continue;

            bool isMain = (!string.IsNullOrWhiteSpace(source.ExecutablePath)
                           && string.Equals(mod.Path, source.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                          || mod.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            bool sameDir = !string.IsNullOrEmpty(exeDir) && !string.IsNullOrEmpty(mod.Path)
                           && mod.Path.StartsWith(exeDir, StringComparison.OrdinalIgnoreCase);

            if (!isMain && !sameDir && !string.IsNullOrEmpty(mod.Path) && mod.Path.Contains("\\Windows\\", StringComparison.OrdinalIgnoreCase))
                continue;

            result.Add((isMain ? 0 : sameDir ? 1 : 2, mod));
        }

        return result
            .OrderBy(x => x.Priority)
            .ThenByDescending(x => x.Module.Length)
            .ThenBy(x => x.Module.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxModules)
            .Select(x => x.Module)
            .ToList();
    }

    static bool IsSystemModule(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) return true;
        foreach (var prefix in SystemModulePrefixes)
            if (stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static bool IsWritableDataSection(SectionHeader s) =>
        (s.SectionCharacteristics & SectionCharacteristics.MemWrite) != 0
        && (s.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0
        && (s.SectionCharacteristics & SectionCharacteristics.MemRead) != 0;

    static bool IsWritableDataSection(PeSection s) =>
        (s.Characteristics & 0x80000000U) != 0 // IMAGE_SCN_MEM_WRITE
        && (s.Characteristics & 0x20000000U) == 0 // !IMAGE_SCN_MEM_EXECUTE
        && (s.Characteristics & 0x40000000U) != 0; // IMAGE_SCN_MEM_READ

    static bool IsReadOnlyDataSection(PeSection s) =>
        (s.Characteristics & 0x40000000U) != 0 // MEM_READ
        && (s.Characteristics & 0x20000000U) == 0; // !MEM_EXECUTE

    static bool IsExecutableSection(PeSection s) =>
        (s.Characteristics & 0x20000000U) != 0; // IMAGE_SCN_MEM_EXECUTE

    internal static PeLayout? TryReadPeLayout(IMemorySource source, ModuleInfo module)
    {
        var header = new byte[Math.Min(4096, Math.Max(512, module.Length))];
        if (!source.Read(module.Address, header, header.Length)) return null;
        if (header.Length < 128 || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0, 2)) != 0x5A4D)
            return null;

        int peOff = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x3C, 4));
        if (peOff < 0x40 || peOff > header.Length - 24) return null;
        if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(peOff, 4)) != 0x00004550) return null;

        ushort sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(peOff + 6, 2));
        ushort optSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(peOff + 20, 2));
        int optStart = peOff + 24;
        if (optStart + 2 > header.Length) return null;

        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(optStart, 2));
        int ptrWidth = magic switch { 0x010B => 4, 0x020B => 8, _ => 0 };
        if (ptrWidth == 0) return null;

        int ddOffset = optStart + (ptrWidth == 8 ? 112 : 96);
        uint expRva = 0, expSize = 0;
        if (ddOffset + 8 <= header.Length && optSize >= (ptrWidth == 8 ? 120 : 104))
        {
            expRva = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(ddOffset, 4));
            expSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(ddOffset + 4, 4));
        }

        int secStart = optStart + optSize;
        var sections = new List<PeSection>();
        for (int i = 0; i < Math.Min(sectionCount, (ushort)32); i++)
        {
            int off = secStart + i * 40;
            if (off + 40 > header.Length) break;
            string name = Encoding.ASCII.GetString(header, off, 8).TrimEnd('\0');
            uint vSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(off + 8, 4));
            uint vAddr = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(off + 12, 4));
            uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(off + 16, 4));
            uint chars = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(off + 36, 4));
            uint len = Math.Max(vSize, rawSize);
            if (len > 0 && vAddr > 0)
                sections.Add(new PeSection(name, vAddr, len, chars));
        }

        return new PeLayout(module, ptrWidth, sections, expRva, expSize);
    }

    static bool HasWritableExportGlobals(IMemorySource source, PeLayout layout)
    {
        var list = new List<NativeExportScalar>();
        CollectExportGlobals(source, layout, list, 1);
        return list.Count > 0;
    }

    static void CollectExportGlobals(IMemorySource source, PeLayout layout, List<NativeExportScalar> output, int limit)
    {
        if (limit <= 0 || layout.ExportRva == 0 || layout.ExportSize < 40) return;
        var writable = layout.Sections.Where(IsWritableDataSection).ToArray();
        if (writable.Length == 0) return;

        var dir = new byte[40];
        if (!source.Read(layout.Module.Address + layout.ExportRva, dir, 40)) return;
        uint numFuncs = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(20, 4));
        uint numNames = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(24, 4));
        uint addrFuncsRva = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(28, 4));
        uint addrNamesRva = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(32, 4));
        uint addrOrdsRva = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(36, 4));

        if (numFuncs == 0 || numNames == 0 || numFuncs > 65536 || numNames > 65536) return;
        int cappedNames = (int)Math.Min(numNames, 4096U);
        var funcsBuf = new byte[numFuncs * 4];
        var namesBuf = new byte[cappedNames * 4];
        var ordsBuf = new byte[cappedNames * 2];
        if (!source.Read(layout.Module.Address + addrFuncsRva, funcsBuf, funcsBuf.Length)) return;
        if (!source.Read(layout.Module.Address + addrNamesRva, namesBuf, namesBuf.Length)) return;
        if (!source.Read(layout.Module.Address + addrOrdsRva, ordsBuf, ordsBuf.Length)) return;

        var nameBuf = new byte[128];
        var valBuf = new byte[8];
        for (int i = 0; i < cappedNames && output.Count < limit; i++)
        {
            ushort ord = BinaryPrimitives.ReadUInt16LittleEndian(ordsBuf.AsSpan(i * 2, 2));
            if (ord >= numFuncs) continue;
            uint targetRva = BinaryPrimitives.ReadUInt32LittleEndian(funcsBuf.AsSpan(ord * 4, 4));
            if (targetRva == 0) continue;
            // Skip forwarded exports (inside export directory) and code sections
            if (targetRva >= layout.ExportRva && targetRva < layout.ExportRva + layout.ExportSize) continue;
            if (!writable.Any(s => targetRva >= s.VirtualAddress && targetRva + 4 <= s.VirtualAddress + s.VirtualSize))
                continue;

            uint nameRva = BinaryPrimitives.ReadUInt32LittleEndian(namesBuf.AsSpan(i * 4, 4));
            if (nameRva == 0 || !source.Read(layout.Module.Address + nameRva, nameBuf, nameBuf.Length)) continue;
            int nul = Array.IndexOf(nameBuf, (byte)0);
            if (nul <= 0) continue;
            string sym = Encoding.ASCII.GetString(nameBuf, 0, nul).Trim();
            if (IsNoiseExportSymbol(sym)) continue;

            ulong addr = layout.Module.Address + targetRva;
            if (!source.Read(addr, valBuf, 4)) continue;
            int i32 = BinaryPrimitives.ReadInt32LittleEndian(valBuf.AsSpan(0, 4));
            float f32 = BinaryPrimitives.ReadSingleLittleEndian(valBuf.AsSpan(0, 4));

            NumberKind kind;
            double val;
            if (float.IsFinite(f32) && Math.Abs(f32) is >= 0.01f and <= 1_000_000f && Math.Abs(i32) > 100_000_000)
            {
                kind = NumberKind.Float32;
                val = f32;
            }
            else if (i32 is >= -100_000_000 and <= 1_000_000_000)
            {
                kind = NumberKind.Int32;
                val = i32;
            }
            else
            {
                continue;
            }

            output.Add(new NativeExportScalar(
                layout.Module.Name,
                sym,
                addr,
                kind,
                val,
                Numbers.Format(valBuf.AsSpan(0, 4), kind)));
        }
    }

    internal static bool IsGraphicsExtensionNoiseSymbol(string sym) =>
        sym.StartsWith("GL_", StringComparison.OrdinalIgnoreCase)
        || sym.StartsWith("WGL_", StringComparison.OrdinalIgnoreCase)
        || sym.StartsWith("GLX_", StringComparison.OrdinalIgnoreCase)
        || sym.StartsWith("EGL_", StringComparison.OrdinalIgnoreCase)
        || sym.StartsWith("GLEW_", StringComparison.OrdinalIgnoreCase)
        || sym.StartsWith("__GLEW_", StringComparison.OrdinalIgnoreCase)
        || sym.StartsWith("GLAD_", StringComparison.OrdinalIgnoreCase)
        || sym.StartsWith("VK_KHR_", StringComparison.OrdinalIgnoreCase)
        || sym.StartsWith("VK_EXT_", StringComparison.OrdinalIgnoreCase);

    internal static bool IsNoiseExportSymbol(string sym)
    {
        if (string.IsNullOrWhiteSpace(sym) || sym.Length < 2) return true;
        if (IsGraphicsExtensionNoiseSymbol(sym)
            || sym.StartsWith("??_", StringComparison.Ordinal)
            || sym.Equals("AmdPowerXpressRequestHighPerformance", StringComparison.OrdinalIgnoreCase)
            || sym.Equals("NvOptimusEnablement", StringComparison.OrdinalIgnoreCase)
            || sym.Equals("D3D12SDKVersion", StringComparison.OrdinalIgnoreCase)
            || sym.Equals("D3D12SDKPath", StringComparison.OrdinalIgnoreCase))
            return true;

        // MSVC mangled C++ static data exports (e.g. ?AESNI@cpuid@@3EA, ?ALL@FJobTarget@CJobManager@@2GA, ?IDENTITY@mtx34@@2V1@B):
        // reject pointer-type singletons (@@3PE / @@3PA / @@2PE / @@2PA), hardware/threading/math/runtime internals,
        // and require a whole-word gameplay token to surface mangled exports.
        if (sym[0] == '?')
        {
            if (sym.Contains("@@3PE", StringComparison.Ordinal) || sym.Contains("@@3PA", StringComparison.Ordinal)
                || sym.Contains("@@2PE", StringComparison.Ordinal) || sym.Contains("@@2PA", StringComparison.Ordinal))
                return true;
            string low = sym.ToLowerInvariant();
            if (low.Contains("@cpuid@", StringComparison.Ordinal)
                || low.Contains("@cjobmanager@", StringComparison.Ordinal)
                || low.Contains("@fjobtarget@", StringComparison.Ordinal)
                || low.Contains("@mtx", StringComparison.Ordinal)
                || low.Contains("@vec", StringComparison.Ordinal)
                || low.Contains("@quat", StringComparison.Ordinal)
                || low.Contains("@std@", StringComparison.Ordinal)
                || low.Contains("@detail@", StringComparison.Ordinal)
                || low.Contains("@internal@", StringComparison.Ordinal)
                || low.Contains("@rtti@", StringComparison.Ordinal)
                || low.Contains("@debug@", StringComparison.Ordinal)
                || low.Contains("@logger@", StringComparison.Ordinal)
                || low.Contains("@profiler@", StringComparison.Ordinal)
                || low.Contains("@allocator@", StringComparison.Ordinal))
                return true;

            // Split the mangled identifier portion (before @@) into CamelCase / underscore words so
            // "IDENTITY" never false-matches "entity" and "ExponentialMovingAverage" never false-matches "exp".
            int endMeta = sym.IndexOf("@@", StringComparison.Ordinal);
            string stem = endMeta > 1 ? sym[1..endMeta] : sym[1..];
            var words = SplitIdentifierWords(stem);
            foreach (var (token, _) in GameplayClassKeywords)
            {
                if (token.Length < 3) continue;
                for (int w = 0; w < words.Count; w++)
                {
                    if (string.Equals(words[w], token, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            }
            return true;
        }
        return false;
    }

    static List<string> SplitIdentifierWords(string text)
    {
        var words = new List<string>();
        int start = -1;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (!char.IsAsciiLetter(c))
            {
                if (start >= 0) { words.Add(text[start..i]); start = -1; }
                continue;
            }
            if (start < 0)
            {
                start = i;
            }
            else if (char.IsAsciiLetterUpper(c) && i > start && char.IsAsciiLetterLower(text[i - 1]))
            {
                words.Add(text[start..i]);
                start = i;
            }
        }
        if (start >= 0) words.Add(text[start..]);
        return words;
    }

    internal readonly record struct ScalarTemplateSpec(string Family, NumberKind Kind, bool IsBoolean, int ValueSize);
    internal readonly record struct ReflectedHolderSpec(string OwnerKey, string OwnerDisplay);
    internal readonly record struct ReflectedFieldMetaSpec(string OwnerKey, string FieldTypeRaw);

    internal static List<NativeRttiClassInfo> ScanModuleRttiClasses(
        IMemorySource source,
        PeLayout layout,
        int maxClasses,
        out int filteredNoiseCount,
        out int totalValidClasses,
        List<NativeTemplatedCVar>? templatedCVarsOut = null)
    {
        filteredNoiseCount = 0;
        totalValidClasses = 0;
        var results = new List<NativeRttiClassInfo>();
        ulong modBase = layout.Module.Address;
        ulong modEnd = modBase + (ulong)layout.Module.Length;
        int ptrSize = layout.PointerWidthBytes;

        var execSections = layout.Sections.Where(IsExecutableSection).ToArray();
        var dataSections = layout.Sections.Where(IsReadOnlyDataSection).ToArray();
        if (dataSections.Length == 0) return results;

        var seenCols = new HashSet<ulong>();
        var colToClass = new Dictionary<ulong, (string Name, int Score)>();
        bool collectReflected = templatedCVarsOut != null && maxClasses > 4;
        var tdToCvarSpec = templatedCVarsOut != null ? new Dictionary<ulong, ScalarTemplateSpec>() : null;
        var colToCvarSpec = templatedCVarsOut != null ? new Dictionary<ulong, ScalarTemplateSpec>() : null;
        var funcImplTds = templatedCVarsOut != null ? new HashSet<ulong>() : null;
        var funcImplCols = templatedCVarsOut != null ? new HashSet<ulong>() : null;
        var tdToHolderSpec = collectReflected ? new Dictionary<ulong, ReflectedHolderSpec>() : null;
        var colToHolderSpec = collectReflected ? new Dictionary<ulong, ReflectedHolderSpec>() : null;
        var tdToFieldMetaSpec = collectReflected ? new Dictionary<ulong, ReflectedFieldMetaSpec>() : null;
        var colToFieldMetaSpec = collectReflected ? new Dictionary<ulong, ReflectedFieldMetaSpec>() : null;
        var tdToWrapperRawKey = collectReflected ? new Dictionary<ulong, string>() : null;
        var colToWrapperRawKey = collectReflected ? new Dictionary<ulong, string>() : null;

        // Step 1: Read module data sections ONCE (bounded to MaxSectionReadBytes per section) and locate
        // MSVC RTTI TypeDescriptors (".?AV...@@" / ".?AU...@@"). Reusing these buffers in Steps 2, 3 & 4
        // halves ReadProcessMemory traffic and supports modern 64-bit game DLLs with 16-24 MiB .rdata sections.
        var tdByAddress = new Dictionary<ulong, string>();
        var rdataBuffers = new List<(PeSection Section, ulong BaseAddr, byte[] Data)>();
        foreach (var sec in dataSections)
        {
            int len = (int)Math.Min(sec.VirtualSize, (uint)MaxSectionReadBytes);
            if (len < 24) continue;
            ulong secBase = modBase + sec.VirtualAddress;
            if (ReadSectionChunked(source, secBase, len) is not { } buf) continue;
            rdataBuffers.Add((sec, secBase, buf));
            if (len < 32) continue;

            // Scan for ".?AV" or ".?AU" at TypeDescriptor.name (+0x08 on x86, +0x10 on x64)
            int nameOffInTd = ptrSize * 2;
            for (int i = nameOffInTd; i < len - 6; i++)
            {
                if (buf[i] == (byte)'.' && buf[i + 1] == (byte)'?' && buf[i + 2] == (byte)'A'
                    && (buf[i + 3] == (byte)'V' || buf[i + 3] == (byte)'U'))
                {
                    int end = Array.IndexOf(buf, (byte)0, i, Math.Min(220, len - i));
                    if (end <= i + 5) continue;
                    string raw = Encoding.ASCII.GetString(buf, i, end - i);
                    if (!raw.EndsWith("@@", StringComparison.Ordinal)) continue;
                    ulong tdAddr = secBase + (ulong)(i - nameOffInTd);
                    if (tdToCvarSpec != null && TryParseScalarTemplateCVar(raw, out var spec))
                        tdToCvarSpec[tdAddr] = spec;
                    if (funcImplTds != null && raw.Contains("_Func_impl", StringComparison.Ordinal))
                        funcImplTds.Add(tdAddr);
                    if (collectReflected)
                    {
                        if (TryParseReflectedHolderTemplate(raw, out var holderSpec))
                            tdToHolderSpec![tdAddr] = holderSpec;
                        else if (TryParseReflectedFieldMetaTemplate(raw, out var metaSpec))
                            tdToFieldMetaSpec![tdAddr] = metaSpec;
                        else if (TryExtractScalarWrapperRawKey(raw, out var wrapperKey))
                            tdToWrapperRawKey![tdAddr] = wrapperKey;
                    }
                    string demangled = DemangleMsvcTypeName(raw);
                    if (string.IsNullOrEmpty(demangled)) continue;
                    tdByAddress[tdAddr] = demangled;
                }
            }
        }

        if (tdByAddress.Count == 0 && (tdToCvarSpec == null || tdToCvarSpec.Count == 0)) return results;

        // Step 2: Scan cached data sections for RTTICompleteObjectLocator referencing known TypeDescriptors
        foreach (var (sec, secBase, buf) in rdataBuffers)
        {
            int len = buf.Length;
            int colSize = ptrSize == 8 ? 24 : 20;
            for (int off = 0; off <= len - colSize; off += 4)
            {
                uint sig = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off, 4));
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 4, 4));
                uint cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 8, 4));
                if (offset > 0x4000 || cdOffset > 0x4000) continue;

                ulong tdAddr;
                if (ptrSize == 4)
                {
                    if (sig != 0) continue;
                    tdAddr = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 12, 4));
                }
                else
                {
                    if (sig != 1) continue;
                    uint tdRva = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 12, 4));
                    uint selfRva = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 20, 4));
                    uint expectedSelf = sec.VirtualAddress + (uint)off;
                    if (selfRva != expectedSelf) continue;
                    tdAddr = modBase + tdRva;
                }

                ulong colAddr = secBase + (ulong)off;
                if (tdToCvarSpec != null && tdToCvarSpec.TryGetValue(tdAddr, out var cvarSpec))
                    colToCvarSpec![colAddr] = cvarSpec;
                if (funcImplTds != null && funcImplTds.Contains(tdAddr))
                    funcImplCols!.Add(colAddr);
                if (collectReflected && offset == 0)
                {
                    if (tdToHolderSpec!.TryGetValue(tdAddr, out var hSpec))
                        colToHolderSpec![colAddr] = hSpec;
                    if (tdToFieldMetaSpec!.TryGetValue(tdAddr, out var mSpec))
                        colToFieldMetaSpec![colAddr] = mSpec;
                    if (tdToWrapperRawKey!.TryGetValue(tdAddr, out var wKey))
                        colToWrapperRawKey![colAddr] = wKey;
                }

                // Only index primary vftables (COL.offset == 0) so multiple-inheritance sub-vtables do not
                // crowd out concrete player/health/stamina/wallet classes or produce shifted object bases.
                if (offset != 0) continue;
                if (!tdByAddress.TryGetValue(tdAddr, out string? clsName)) continue;
                if (!seenCols.Add(colAddr)) continue;

                totalValidClasses++;
                int score = ScoreGameplayClassName(clsName);
                if (score <= 0)
                {
                    filteredNoiseCount++;
                    continue;
                }
                colToClass[colAddr] = (clsName, score);
            }
        }

        if (colToClass.Count == 0
            && (colToCvarSpec == null || colToCvarSpec.Count == 0)
            && (colToHolderSpec == null || colToHolderSpec.Count == 0)) return results;

        // Step 3: Find vftables where slot[-1] == COL and slot[0] points inside an executable section (when present).
        // When maxClasses > 4 (full discovery), collect matching gameplay vftables and compact by RelevanceScore before
        // truncating to 2048 so high-value Player/Health/Resource classes are never dropped by earlier .rdata layout order.
        const int maxRankedVftables = 2048;
        bool fastCheck = maxClasses <= 4;
        var resolvedCvarVtables = templatedCVarsOut != null ? new Dictionary<ulong, ScalarTemplateSpec>() : null;
        var funcImplVtables = templatedCVarsOut != null ? new HashSet<ulong>() : null;
        var resolvedHolderVtables = collectReflected ? new Dictionary<ulong, ReflectedHolderSpec>() : null;
        var resolvedMetaVtables = collectReflected ? new Dictionary<ulong, ReflectedFieldMetaSpec>() : null;
        var resolvedWrapperVtablesByRaw = collectReflected ? new Dictionary<string, ulong>(StringComparer.Ordinal) : null;
        foreach (var (_, secBase, buf) in rdataBuffers)
        {
            for (int off = 0; off <= buf.Length - ptrSize * 2; off += ptrSize)
            {
                ulong maybeCol = ptrSize == 4
                    ? BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off, 4))
                    : BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));

                (string Name, int Score) info = default;
                ScalarTemplateSpec cvarSpec = default;
                ReflectedHolderSpec holderSpec = default;
                ReflectedFieldMetaSpec metaSpec = default;
                string? wrapperRawKey = null;
                bool isClassCol = (!fastCheck || results.Count < maxClasses) && colToClass.TryGetValue(maybeCol, out info);
                bool isCvarCol = colToCvarSpec != null && colToCvarSpec.TryGetValue(maybeCol, out cvarSpec);
                bool isFuncImplCol = funcImplCols != null && funcImplCols.Contains(maybeCol);
                bool isHolderCol = colToHolderSpec != null && colToHolderSpec.TryGetValue(maybeCol, out holderSpec);
                bool isMetaCol = colToFieldMetaSpec != null && colToFieldMetaSpec.TryGetValue(maybeCol, out metaSpec);
                bool isWrapperCol = colToWrapperRawKey != null && colToWrapperRawKey.TryGetValue(maybeCol, out wrapperRawKey);
                if (!isClassCol && !isCvarCol && !isFuncImplCol && !isHolderCol && !isMetaCol && !isWrapperCol) continue;

                ulong firstMethod = ptrSize == 4
                    ? BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 4, 4))
                    : BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off + 8, 8));

                if (execSections.Length > 0)
                {
                    bool inExec = firstMethod >= modBase && firstMethod < modEnd
                        && execSections.Any(s => firstMethod >= modBase + s.VirtualAddress
                                                 && firstMethod < modBase + s.VirtualAddress + s.VirtualSize);
                    if (!inExec) continue;
                }
                else if (firstMethod < 0x1000)
                {
                    continue;
                }

                ulong vftableAddr = secBase + (ulong)(off + ptrSize);
                if (isClassCol)
                {
                    results.Add(new NativeRttiClassInfo(
                        layout.Module.Name,
                        modBase,
                        info.Name ?? "",
                        vftableAddr,
                        maybeCol,
                        ptrSize,
                        info.Score));
                    if (!fastCheck && results.Count >= maxRankedVftables * 2)
                    {
                        results = results
                            .OrderByDescending(c => c.RelevanceScore)
                            .ThenBy(c => c.ClassName, StringComparer.Ordinal)
                            .Take(maxRankedVftables)
                            .ToList();
                    }
                }
                if (isCvarCol)
                {
                    resolvedCvarVtables![vftableAddr] = cvarSpec;
                }
                if (isFuncImplCol)
                {
                    funcImplVtables!.Add(vftableAddr);
                }
                if (isHolderCol)
                {
                    resolvedHolderVtables![vftableAddr] = holderSpec;
                }
                if (isMetaCol)
                {
                    resolvedMetaVtables![vftableAddr] = metaSpec;
                }
                if (isWrapperCol && wrapperRawKey != null)
                {
                    resolvedWrapperVtablesByRaw!.TryAdd(wrapperRawKey, vftableAddr);
                }
                if (fastCheck && results.Count >= maxClasses)
                    break;
            }
            if (fastCheck && results.Count >= maxClasses)
                break;
        }

        if (!fastCheck && results.Count > 1)
        {
            results = results
                .OrderByDescending(c => c.RelevanceScore)
                .ThenBy(c => c.ClassName, StringComparer.Ordinal)
                .Take(Math.Min(maxClasses, maxRankedVftables))
                .ToList();
        }

        // Step 4: Generic MSVC templated scalar CVar/ConfigVariable discovery (reusing cached writable .data buffers!)
        if (templatedCVarsOut != null && resolvedCvarVtables is { Count: > 0 })
        {
            CollectTemplatedCVars(source, layout, rdataBuffers, execSections, resolvedCvarVtables, funcImplVtables, templatedCVarsOut);
        }

        // Step 4B: Generic MSVC RTTI Reflected DataSet / TypedFieldMeta discovery (e.g. Holder<T> + TypedFieldMeta<ScalarVar>)
        if (collectReflected && resolvedHolderVtables is { Count: > 0 } && resolvedMetaVtables is { Count: > 0 })
        {
            CollectReflectedDataSetFields(source, layout, rdataBuffers, execSections,
                resolvedHolderVtables, resolvedMetaVtables, resolvedWrapperVtablesByRaw!, templatedCVarsOut!);
        }

        return results;
    }

    internal static bool TryParseReflectedHolderTemplate(string rawTypeName, out ReflectedHolderSpec spec)
    {
        spec = default;
        if (!rawTypeName.StartsWith(".?AV?$", StringComparison.Ordinal)
            && !rawTypeName.StartsWith(".?AU?$", StringComparison.Ordinal))
            return false;
        int at1 = rawTypeName.IndexOf('@', 6);
        if (at1 <= 6) return false;
        string tplName = rawTypeName[6..at1];
        string lowTpl = tplName.ToLowerInvariant();
        if (!(lowTpl.Contains("holder", StringComparison.Ordinal) || lowTpl.Contains("container", StringComparison.Ordinal)))
            return false;
        if (lowTpl.Contains("multi", StringComparison.Ordinal) || lowTpl.Contains("abstract", StringComparison.Ordinal))
            return false;

        int argStart = at1 + 1;
        if (argStart >= rawTypeName.Length || (rawTypeName[argStart] != 'V' && rawTypeName[argStart] != 'U'))
            return false;
        int argEnd = rawTypeName.IndexOf("@@", argStart, StringComparison.Ordinal);
        if (argEnd <= argStart + 1) return false;
        string ownerKey = rawTypeName[argStart..argEnd];
        if (ownerKey.Contains("?$", StringComparison.Ordinal)) return false;

        string ownerDisplay = DemangleMsvcTypeName(".?A" + ownerKey + "@@");
        if (string.IsNullOrEmpty(ownerDisplay) || ScoreGameplayClassName(ownerDisplay) < 6)
            return false;
        spec = new ReflectedHolderSpec(ownerKey, ownerDisplay);
        return true;
    }

    internal static bool TryParseReflectedFieldMetaTemplate(string rawTypeName, out ReflectedFieldMetaSpec spec)
    {
        spec = default;
        if (!rawTypeName.StartsWith(".?AV?$", StringComparison.Ordinal)
            && !rawTypeName.StartsWith(".?AU?$", StringComparison.Ordinal))
            return false;
        int at1 = rawTypeName.IndexOf('@', 6);
        if (at1 <= 6) return false;
        string tplName = rawTypeName[6..at1];
        string lowTpl = tplName.ToLowerInvariant();
        if (!(lowTpl.Contains("fieldmeta", StringComparison.Ordinal)
              || lowTpl.Contains("propertymeta", StringComparison.Ordinal)
              || lowTpl.Contains("fielddesc", StringComparison.Ordinal)
              || lowTpl.Contains("membermeta", StringComparison.Ordinal)))
            return false;

        int argStart = at1 + 1;
        if (argStart >= rawTypeName.Length) return false;
        string fieldTypeRaw;
        int scanFrom;
        if (rawTypeName[argStart] is 'V' or 'U')
        {
            if (rawTypeName.AsSpan(argStart).StartsWith("V?$", StringComparison.Ordinal)
                || rawTypeName.AsSpan(argStart).StartsWith("U?$", StringComparison.Ordinal))
                return false;
            int argEnd = rawTypeName.IndexOf("@@", argStart, StringComparison.Ordinal);
            if (argEnd <= argStart + 1) return false;
            fieldTypeRaw = rawTypeName[argStart..argEnd];
            scanFrom = argEnd + 2;
        }
        else
        {
            int argEnd = rawTypeName.IndexOf('@', argStart);
            if (argEnd <= argStart) return false;
            fieldTypeRaw = rawTypeName[argStart..argEnd];
            scanFrom = argEnd + 1;
        }

        // Extract owning dataset type from enclosing template (e.g. ?$FieldsCollection@VPlayerVariables@@)
        int collIdx = rawTypeName.IndexOf("Collection@", scanFrom, StringComparison.OrdinalIgnoreCase);
        int ownerStart = -1;
        if (collIdx >= 0)
        {
            ownerStart = collIdx + "Collection@".Length;
        }
        else
        {
            while (scanFrom < rawTypeName.Length && rawTypeName[scanFrom] == '@') scanFrom++;
            if (scanFrom < rawTypeName.Length && rawTypeName[scanFrom] is 'V' or 'U')
                ownerStart = scanFrom;
        }
        if (ownerStart < 0 || ownerStart >= rawTypeName.Length || rawTypeName[ownerStart] is not ('V' or 'U'))
            return false;
        int ownerEnd = rawTypeName.IndexOf("@@", ownerStart, StringComparison.Ordinal);
        if (ownerEnd <= ownerStart + 1) return false;
        string ownerKey = rawTypeName[ownerStart..ownerEnd];
        if (ownerKey.Contains("?$", StringComparison.Ordinal)) return false;

        spec = new ReflectedFieldMetaSpec(ownerKey, fieldTypeRaw);
        return true;
    }

    static bool TryExtractScalarWrapperRawKey(string rawTypeName, out string rawKey)
    {
        rawKey = "";
        if (rawTypeName.Length < 8 || rawTypeName.Contains("?$", StringComparison.Ordinal))
            return false;
        if (!(rawTypeName.StartsWith(".?AV", StringComparison.Ordinal) || rawTypeName.StartsWith(".?AU", StringComparison.Ordinal)))
            return false;
        if (!rawTypeName.EndsWith("@@", StringComparison.Ordinal)) return false;
        string low = rawTypeName.ToLowerInvariant();
        if (!(low.Contains("var", StringComparison.Ordinal)
              || low.Contains("prop", StringComparison.Ordinal)
              || low.Contains("param", StringComparison.Ordinal)
              || low.Contains("stat", StringComparison.Ordinal)
              || low.Contains("val", StringComparison.Ordinal)))
            return false;
        rawKey = rawTypeName[3..^2];
        return rawKey.Length >= 3;
    }

    static int DecodeHolderBaseOffset(IMemorySource source, ulong holderVftable, int ptrSize, ulong modBase, ulong modEnd, PeSection[] execSections)
    {
        if (ptrSize != 8) return -1;
        var vtBuf = new byte[6 * 8];
        if (!source.Read(holderVftable, vtBuf, vtBuf.Length)) return -1;
        var code = new byte[24];
        for (int slot = 0; slot < 6; slot++)
        {
            ulong mva = BinaryPrimitives.ReadUInt64LittleEndian(vtBuf.AsSpan(slot * 8, 8));
            if (mva < modBase || mva >= modEnd) continue;
            if (execSections.Length > 0 && !execSections.Any(s => mva >= modBase + s.VirtualAddress && mva < modBase + s.VirtualAddress + s.VirtualSize))
                continue;
            if (!source.Read(mva, code, code.Length)) continue;
            // `48 8D 41 <disp8> C3` : lea rax, [rcx + disp8]; ret
            if (code[0] == 0x48 && code[1] == 0x8D && code[2] == 0x41 && code[4] == 0xC3 && code[3] is > 0 and <= 0x7F)
                return code[3];
            // `48 8D 81 <disp32> C3` : lea rax, [rcx + disp32]; ret
            if (code[0] == 0x48 && code[1] == 0x8D && code[2] == 0x81 && code[7] == 0xC3)
            {
                int disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(3, 4));
                if (disp is > 0 and <= 0x1000) return disp;
            }
        }
        return -1;
    }

    static bool DecodeFieldMetaLayout(IMemorySource source, ulong metaVftable, int ptrSize, ulong modBase, ulong modEnd, PeSection[] execSections,
        out int nameOffset, out int offsetMemberOffset)
    {
        nameOffset = -1;
        offsetMemberOffset = -1;
        if (ptrSize != 8) return false;
        var vtBuf = new byte[6 * 8];
        if (!source.Read(metaVftable, vtBuf, vtBuf.Length)) return false;
        var code = new byte[48];
        var candidateNameOffsets = new List<int>();
        for (int slot = 0; slot < 6; slot++)
        {
            ulong mva = BinaryPrimitives.ReadUInt64LittleEndian(vtBuf.AsSpan(slot * 8, 8));
            if (mva < modBase || mva >= modEnd) continue;
            if (execSections.Length > 0 && !execSections.Any(s => mva >= modBase + s.VirtualAddress && mva < modBase + s.VirtualAddress + s.VirtualSize))
                continue;
            if (!source.Read(mva, code, code.Length)) continue;
            // `48 8B 41 <disp8> C3` (mov rax, [rcx+disp8]; ret) or `8B 41 <disp8> C3` (mov eax, [rcx+disp8]; ret)
            if (offsetMemberOffset < 0 && code[0] == 0x48 && code[1] == 0x8B && code[2] == 0x41 && code[4] == 0xC3 && code[3] is >= 8 and <= 0x40)
            {
                offsetMemberOffset = code[3];
                continue;
            }
            if (offsetMemberOffset < 0 && code[0] == 0x8B && code[1] == 0x41 && code[3] == 0xC3 && code[2] is >= 8 and <= 0x40)
            {
                offsetMemberOffset = code[2];
                continue;
            }
            // Tagged/SSO string getter: `48 8B 41 <disp8>` followed by `48 8D 51 <disp8>` (lea rdx, [rcx+disp8]) or `48 8D 41 <disp8>`
            if (code[0] == 0x48 && code[1] == 0x8B && code[2] == 0x41 && code[3] is >= 8 and <= 0x40
                && code[4] == 0x48 && code[5] == 0x8D && (code[6] is 0x51 or 0x41) && code[7] == code[3])
            {
                nameOffset = code[3];
                continue;
            }
            if (code[0] == 0x48 && code[1] is 0x8B or 0x8D && code[2] == 0x41 && code[3] is >= 8 and <= 0x40)
            {
                candidateNameOffsets.Add(code[3]);
            }
        }
        if (nameOffset < 0)
        {
            int offCopy = offsetMemberOffset;
            nameOffset = candidateNameOffsets.FirstOrDefault(o => o != offCopy, -1);
        }
        return nameOffset >= 8 && offsetMemberOffset >= 8 && nameOffset != offsetMemberOffset;
    }

    static bool DecodeScalarWrapperLayout(IMemorySource source, ulong wrapperVftable, int ptrSize, ulong modBase, ulong modEnd, PeSection[] execSections,
        out NumberKind kind, out bool isBool, out int valueOffset)
    {
        kind = NumberKind.Float32;
        isBool = false;
        valueOffset = -1;
        if (ptrSize != 8) return false;
        var vtBuf = new byte[6 * 8];
        if (!source.Read(wrapperVftable, vtBuf, vtBuf.Length)) return false;
        var code = new byte[48];

        // Prefer pure getter methods (methods that do NOT overwrite [rcx+disp]) so Reset() copying default->current never wins.
        for (int pass = 0; pass < 2; pass++)
        {
            bool allowResetFallback = pass == 1;
            for (int slot = 1; slot < 6; slot++)
            {
                ulong mva = BinaryPrimitives.ReadUInt64LittleEndian(vtBuf.AsSpan(slot * 8, 8));
                if (mva < modBase || mva >= modEnd) continue;
                if (execSections.Length > 0 && !execSections.Any(s => mva >= modBase + s.VirtualAddress && mva < modBase + s.VirtualAddress + s.VirtualSize))
                    continue;
                if (!source.Read(mva, code, code.Length)) continue;

                bool hasRcxWrite = false;
                for (int i = 0; i < code.Length - 3; i++)
                {
                    if ((code[i] is 0x88 or 0x89) && (code[i + 1] & 0xC7) == 0x41 && code[i + 2] is >= 8 and <= 0x40)
                    {
                        hasRcxWrite = true;
                        break;
                    }
                    if (code[i] == 0xC3) break;
                }
                if (hasRcxWrite && !allowResetFallback) continue;

                for (int i = 0; i < code.Length - 5; i++)
                {
                    if (code[i] == 0xC3) break;
                    // `F3 0F 10 <modrm:mod=1,rm=1> <disp8>` : movss xmm*, [rcx + disp8]
                    if (code[i] == 0xF3 && code[i + 1] == 0x0F && code[i + 2] == 0x10
                        && (code[i + 3] & 0xC7) == 0x41 && code[i + 4] is >= 8 and <= 0x40)
                    {
                        kind = NumberKind.Float32; isBool = false; valueOffset = code[i + 4];
                        return true;
                    }
                    // `F2 0F 10 <modrm:mod=1,rm=1> <disp8>` : movsd xmm*, [rcx + disp8]
                    if (code[i] == 0xF2 && code[i + 1] == 0x0F && code[i + 2] == 0x10
                        && (code[i + 3] & 0xC7) == 0x41 && code[i + 4] is >= 8 and <= 0x40)
                    {
                        kind = NumberKind.Float64; isBool = false; valueOffset = code[i + 4];
                        return true;
                    }
                    // `0F B6 <modrm:mod=1,rm=1> <disp8>` : movzx r32, byte ptr [rcx + disp8]
                    if (code[i] == 0x0F && code[i + 1] == 0xB6
                        && (code[i + 2] & 0xC7) == 0x41 && code[i + 3] is >= 8 and <= 0x40)
                    {
                        // If immediately followed by `88 41 <dst>` (Reset copying default->current), take <dst>!
                        int off = code[i + 3];
                        if (i + 6 < code.Length && code[i + 4] == 0x88 && code[i + 5] == 0x41 && code[i + 6] is >= 8 and <= 0x40)
                            off = code[i + 6];
                        kind = NumberKind.Byte; isBool = true; valueOffset = off;
                        return true;
                    }
                    // `8B 41 <disp8> C3` : mov eax, [rcx + disp8]; ret
                    if (i == 0 && code[0] == 0x8B && code[1] == 0x41 && code[2] is >= 8 and <= 0x40 && code[3] == 0xC3)
                    {
                        kind = NumberKind.Int32; isBool = false; valueOffset = code[2];
                        return true;
                    }
                }
            }
        }
        return false;
    }

    static string? ReadFlexibleIdentifier(IMemorySource source, byte[] objBuf, int nameOff, int ptrSize, int validLen = -1)
    {
        int avail = validLen > 0 ? Math.Min(validLen, objBuf.Length) : objBuf.Length;
        if (nameOff < 0 || nameOff + ptrSize > avail) return null;
        string? candidate = null;
        if (ptrSize == 8)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(objBuf.AsSpan(nameOff, 8));
            // Case 1: 56-bit tagged string pointer (e.g. top byte tag >= 0x10, low 56 bits = const char*)
            if (word >= 0x1000000000000000UL)
            {
                ulong ptr = word & 0x00FFFFFFFFFFFFFFUL;
                if (ptr is >= 0x10000UL and <= 0x00007FFFFFFFFFFFUL)
                    candidate = ReadAsciiZ(source, ptr);
            }
            // Case 2: Standard const char*
            if (candidate == null && word is >= 0x10000UL and <= 0x00007FFFFFFFFFFFUL)
                candidate = ReadAsciiZ(source, word);
            // Case 3: Inline <=7-byte NUL-terminated short string stored directly in the 8-byte slot
            if (candidate == null && objBuf[nameOff] is >= (byte)'A' and <= (byte)'z')
            {
                int nul = Array.IndexOf(objBuf, (byte)0, nameOff, 8);
                if (nul is > 0 && nul - nameOff >= 2)
                    candidate = Encoding.ASCII.GetString(objBuf, nameOff, nul - nameOff);
            }
            // Case 4: MSVC std::string SSO
            if (candidate == null && nameOff + 0x20 <= avail)
                return ReadEmbeddedIdentifier(source, objBuf, nameOff, ptrSize, isStdString: true);
        }
        else
        {
            return ReadEmbeddedIdentifier(source, objBuf, nameOff, ptrSize, isStdString: false);
        }

        if (string.IsNullOrEmpty(candidate) || candidate.Length is < 2 or > 80 || !char.IsAsciiLetter(candidate[0]))
            return null;
        bool hasLowerOrUnderscore = false;
        foreach (char c in candidate)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_')) return null;
            if (c == '_' || char.IsAsciiLetterLower(c)) hasLowerOrUnderscore = true;
        }
        return hasLowerOrUnderscore ? candidate : null;
    }

    static string? ReadAsciiZ(IMemorySource source, ulong addr)
    {
        var tmp = new byte[84];
        if (!source.Read(addr, tmp, tmp.Length)) return null;
        int nul = Array.IndexOf(tmp, (byte)0);
        if (nul < 2) return null;
        return Encoding.ASCII.GetString(tmp, 0, nul);
    }

    sealed record ResolvedMetaBinding(
        string OwnerKey,
        string OwnerDisplay,
        ulong HolderAddress,
        ulong HolderVftable,
        ulong ContainerBase,
        ulong? WrapperVftable,
        NumberKind Kind,
        bool IsBoolean,
        int ValueOffset,
        int NameOffset,
        int OffsetMemberOffset);

    static void CollectReflectedDataSetFields(
        IMemorySource source,
        PeLayout layout,
        List<(PeSection Section, ulong BaseAddr, byte[] Data)> cachedBuffers,
        PeSection[] execSections,
        Dictionary<ulong, ReflectedHolderSpec> holderVtables,
        Dictionary<ulong, ReflectedFieldMetaSpec> metaVtables,
        Dictionary<string, ulong> wrapperVtablesByRaw,
        List<NativeTemplatedCVar> output)
    {
        int ptrSize = layout.PointerWidthBytes;
        if (ptrSize != 8) return;
        ulong modBase = layout.Module.Address;
        ulong modEnd = modBase + (ulong)layout.Module.Length;

        // 1. Decode baseOffset per holder vftable & locate live holder singletons in writable .data (0 extra syscalls!)
        var holderBaseOffsetByVt = new Dictionary<ulong, int>();
        foreach (var (hvt, _) in holderVtables)
        {
            int boff = DecodeHolderBaseOffset(source, hvt, ptrSize, modBase, modEnd, execSections);
            if (boff > 0) holderBaseOffsetByVt[hvt] = boff;
        }
        if (holderBaseOffsetByVt.Count == 0) return;

        var liveHolderByOwner = new Dictionary<string, (ulong HolderAddr, ulong HolderVt, ulong ContainerBase, string OwnerDisplay)>(StringComparer.Ordinal);
        var ptrBuf = new byte[8];
        foreach (var (sec, secBase, buf) in cachedBuffers)
        {
            if (!IsWritableDataSection(sec)) continue;
            for (int off = 0; off <= buf.Length - 8; off += 8)
            {
                ulong val = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));
                if (holderBaseOffsetByVt.TryGetValue(val, out int directBoff))
                {
                    var hSpec = holderVtables[val];
                    ulong hAddr = secBase + (ulong)off;
                    liveHolderByOwner.TryAdd(hSpec.OwnerKey, (hAddr, val, hAddr + (ulong)directBoff, hSpec.OwnerDisplay));
                }
                else if (val is >= 0x10000UL and <= 0x00007FFFFFFFFFFFUL && (val & 7UL) == 0
                         && source.Read(val, ptrBuf, 8))
                {
                    ulong vptr = BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf.AsSpan(0, 8));
                    if (holderBaseOffsetByVt.TryGetValue(vptr, out int ptrBoff))
                    {
                        var hSpec = holderVtables[vptr];
                        liveHolderByOwner.TryAdd(hSpec.OwnerKey, (val, vptr, val + (ulong)ptrBoff, hSpec.OwnerDisplay));
                    }
                }
            }
        }
        if (liveHolderByOwner.Count == 0) return;

        // 2. Match TypedFieldMeta vftables to live holders & dynamically decode FieldMeta + ScalarWrapper layouts
        var activeMetaByVtable = new Dictionary<ulong, ResolvedMetaBinding>();
        foreach (var (mvt, mSpec) in metaVtables)
        {
            if (!liveHolderByOwner.TryGetValue(mSpec.OwnerKey, out var liveHolder)) continue;
            if (!DecodeFieldMetaLayout(source, mvt, ptrSize, modBase, modEnd, execSections, out int nameOff, out int offMemberOff))
                continue;

            NumberKind kind;
            bool isBool;
            int valOff;
            ulong? wrapperVt = null;
            if (mSpec.FieldTypeRaw is "M" or "N" or "_N" or "H" or "I" or "_J" or "_K")
            {
                (kind, isBool) = mSpec.FieldTypeRaw switch
                {
                    "M" => (NumberKind.Float32, false),
                    "N" => (NumberKind.Float64, false),
                    "_N" => (NumberKind.Byte, true),
                    "H" or "I" => (NumberKind.Int32, false),
                    _ => (NumberKind.Int64, false)
                };
                valOff = 0;
            }
            else if (wrapperVtablesByRaw.TryGetValue(mSpec.FieldTypeRaw, out ulong wvt)
                     && DecodeScalarWrapperLayout(source, wvt, ptrSize, modBase, modEnd, execSections, out kind, out isBool, out valOff))
            {
                wrapperVt = wvt;
            }
            else
            {
                continue;
            }

            activeMetaByVtable[mvt] = new ResolvedMetaBinding(
                mSpec.OwnerKey, liveHolder.OwnerDisplay, liveHolder.HolderAddr, liveHolder.HolderVt,
                liveHolder.ContainerBase, wrapperVt, kind, isBool, valOff, nameOff, offMemberOff);
        }
        if (activeMetaByVtable.Count == 0) return;

        // 3. Collect live FieldMeta instances (check .data first, then fast prioritized 64 KiB..16 MiB heap scan)
        var seenMetaAddrs = new HashSet<ulong>();
        var seenFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var objBuf = new byte[0x30];
        var valBuf = new byte[8];
        int collected = 0;
        const int maxReflectedFields = 1024;

        void TryHarvestMeta(ulong metaAddr, ResolvedMetaBinding mb)
        {
            if (collected >= maxReflectedFields || !seenMetaAddrs.Add(metaAddr)) return;
            int minBytes = Math.Max(mb.NameOffset + 8, mb.OffsetMemberOffset + 8);
            int readLen = source.Read(metaAddr, objBuf, objBuf.Length) ? objBuf.Length
                : source.Read(metaAddr, objBuf, minBytes) ? minBytes : 0;
            if (readLen < minBytes) return;
            if (BinaryPrimitives.ReadUInt64LittleEndian(objBuf.AsSpan(0, 8)) != 0)
            {
                string? name = ReadFlexibleIdentifier(source, objBuf, mb.NameOffset, ptrSize, readLen);
                if (name == null || IsNoisyCVarName(name)) return;
                ulong fieldOff = BinaryPrimitives.ReadUInt64LittleEndian(objBuf.AsSpan(mb.OffsetMemberOffset, 8));
                if (fieldOff > 0x80000UL) return;

                ulong fieldObjAddr = mb.ContainerBase + fieldOff;
                // Cryptographic self-verification: verify the wrapper vftable at containerBase + fieldOff!
                if (mb.WrapperVftable is ulong expectedWvt)
                {
                    if (!source.Read(fieldObjAddr, ptrBuf, 8)) return;
                    if (BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf.AsSpan(0, 8)) != expectedWvt) return;
                }

                ulong valueAddr = fieldObjAddr + (ulong)mb.ValueOffset;
                int vSize = Numbers.Size(mb.Kind);
                if (!source.Read(valueAddr, valBuf, vSize)) return;
                string display;
                if (mb.IsBoolean)
                {
                    if (valBuf[0] > 1) return;
                    display = valBuf[0] != 0 ? "true" : "false";
                }
                else
                {
                    if (mb.Kind == NumberKind.Float32)
                    {
                        float f = BinaryPrimitives.ReadSingleLittleEndian(valBuf.AsSpan(0, 4));
                        if (!float.IsFinite(f)) return;
                    }
                    else if (mb.Kind == NumberKind.Float64)
                    {
                        double d = BinaryPrimitives.ReadDoubleLittleEndian(valBuf.AsSpan(0, 8));
                        if (!double.IsFinite(d)) return;
                    }
                    display = Numbers.Format(valBuf.AsSpan(0, vSize), mb.Kind);
                }

                if (!seenFieldNames.Add(name)) return;
                int score = ScoreGameplayCVarName(name, mb.IsBoolean);
                if (score <= 0) return;

                collected++;
                output.Add(new NativeTemplatedCVar(
                    layout.Module.Name,
                    mb.OwnerDisplay,
                    name,
                    mb.WrapperVftable is not null ? fieldObjAddr : mb.HolderAddress,
                    mb.WrapperVftable ?? mb.HolderVftable,
                    valueAddr,
                    mb.Kind,
                    mb.IsBoolean,
                    ptrSize,
                    display,
                    score));
            }
        }

        // Phase A: check writable .data buffers already in memory
        foreach (var (sec, secBase, buf) in cachedBuffers)
        {
            if (!IsWritableDataSection(sec)) continue;
            for (int off = 0; off <= buf.Length - 8; off += 8)
            {
                ulong vptr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));
                if (activeMetaByVtable.TryGetValue(vptr, out var mb))
                    TryHarvestMeta(secBase + (ulong)off, mb);
            }
        }

        // Phase B: fast prioritized heap scan for live FieldMeta objects (reuses 1-cycle range pre-filter)
        if (collected < maxReflectedFields && source.IsAlive)
        {
            ulong minVt = ulong.MaxValue, maxVt = 0;
            foreach (ulong vt in activeMetaByVtable.Keys)
            {
                if (vt < minVt) minVt = vt;
                if (vt > maxVt) maxVt = vt;
            }
            ulong span = maxVt - minVt;

            var orderedRegions = source.Regions()
                .OrderBy(r => r.Length is >= 65536 and <= 16 * 1024 * 1024 ? 0
                            : r.Length is > 16 * 1024 * 1024 and <= 64 * 1024 * 1024 ? 1
                            : r.Length > 64 * 1024 * 1024 ? 2 : 3)
                .ThenBy(r => r.Length is >= 65536 and <= 16 * 1024 * 1024 ? Math.Abs(r.Length - 2 * 1024 * 1024) : r.Length);

            var heapBuf = new byte[HeapChunkSize];
            var sw = Stopwatch.StartNew();
            long totalRead = 0;
            foreach (var region in orderedRegions)
            {
                if (totalRead >= MaxHeapScanBytes || collected >= maxReflectedFields || sw.ElapsedMilliseconds >= MaxHeapScanMillis || !source.IsAlive)
                    break;
                ulong cursor = region.Address;
                int remaining = region.Length;
                while (remaining >= 8 && totalRead < MaxHeapScanBytes && collected < maxReflectedFields && sw.ElapsedMilliseconds < MaxHeapScanMillis)
                {
                    int chunk = (int)Math.Min(HeapChunkSize, Math.Min((long)remaining, MaxHeapScanBytes - totalRead));
                    chunk -= chunk & 7;
                    if (chunk < 8) break;
                    totalRead += chunk;

                    if (source.Read(cursor, heapBuf, chunk))
                    {
                        var qwords = MemoryMarshal.Cast<byte, ulong>(heapBuf.AsSpan(0, chunk));
                        for (int idx = 0; idx < qwords.Length; idx++)
                        {
                            ulong vptr = qwords[idx];
                            if (unchecked(vptr - minVt) > span) continue;
                            if (activeMetaByVtable.TryGetValue(vptr, out var mb))
                            {
                                TryHarvestMeta(cursor + (ulong)(idx * 8), mb);
                                if (collected >= maxReflectedFields) return;
                            }
                        }
                    }
                    cursor += (ulong)chunk;
                    remaining -= chunk;
                }
            }
        }
    }

    internal static bool TryParseScalarTemplateCVar(string rawTypeName, out ScalarTemplateSpec spec)
    {
        spec = default;
        if (!rawTypeName.StartsWith(".?AV?$", StringComparison.Ordinal)
            && !rawTypeName.StartsWith(".?AU?$", StringComparison.Ordinal))
            return false;
        int bodyStart = 6;
        int at1 = rawTypeName.IndexOf('@', bodyStart);
        if (at1 <= bodyStart) return false;
        string tplName = rawTypeName[bodyStart..at1];
        string lowTpl = tplName.ToLowerInvariant();
        bool looksLikeVar = lowTpl.Contains("var", StringComparison.Ordinal)
            || lowTpl.Contains("cvar", StringComparison.Ordinal)
            || lowTpl.Contains("convar", StringComparison.Ordinal)
            || lowTpl.Contains("config", StringComparison.Ordinal)
            || lowTpl.Contains("console", StringComparison.Ordinal)
            || lowTpl.Contains("setting", StringComparison.Ordinal);
        if (!looksLikeVar) return false;
        if (lowTpl.Contains("event", StringComparison.Ordinal)
            || lowTpl.Contains("request", StringComparison.Ordinal)
            || lowTpl.Contains("render", StringComparison.Ordinal)
            || lowTpl.Contains("shader", StringComparison.Ordinal)
            || lowTpl.Contains("texture", StringComparison.Ordinal)
            || lowTpl.Contains("audio", StringComparison.Ordinal)
            || lowTpl.Contains("sound", StringComparison.Ordinal)
            || lowTpl.Contains("allocator", StringComparison.Ordinal)
            || lowTpl.Contains("iterator", StringComparison.Ordinal)
            || lowTpl.Contains("vector", StringComparison.Ordinal))
            return false;

        int at2 = rawTypeName.IndexOf('@', at1 + 1);
        if (at2 <= at1 + 1) return false;
        string prim = rawTypeName[(at1 + 1)..at2];
        // Ensure there are no nested template/class type args (single primitive scalar parameter)
        (NumberKind Kind, bool IsBool, int Size)? mapped = prim switch
        {
            "_N" => (NumberKind.Byte, true, 1),
            "M" => (NumberKind.Float32, false, 4),
            "N" => (NumberKind.Float64, false, 8),
            "H" or "I" => (NumberKind.Int32, false, 4),
            "_J" or "_K" => (NumberKind.Int64, false, 8),
            _ => null
        };
        if (mapped is not { } m) return false;

        string nsTail = rawTypeName[(at2 + 1)..].TrimEnd('@');
        string family = string.IsNullOrEmpty(nsTail) ? tplName : $"{nsTail}::{tplName}";
        spec = new ScalarTemplateSpec(family, m.Kind, m.IsBool, m.Size);
        return true;
    }

    static void CollectTemplatedCVars(
        IMemorySource source,
        PeLayout layout,
        List<(PeSection Section, ulong BaseAddr, byte[] Data)> cachedBuffers,
        PeSection[] execSections,
        Dictionary<ulong, ScalarTemplateSpec> cvarVtables,
        HashSet<ulong>? funcImplVtables,
        List<NativeTemplatedCVar> output)
    {
        int ptrSize = layout.PointerWidthBytes;
        ulong modBase = layout.Module.Address;
        ulong modEnd = modBase + (ulong)layout.Module.Length;

        // 1. Dynamically decode exact value offset per template family from virtual method machine code (zero hardcoded offsets!).
        var familyValueOffset = new Dictionary<string, int>(StringComparer.Ordinal);
        var vtableValueOffset = new Dictionary<ulong, int>();
        foreach (var (vt, spec) in cvarVtables)
        {
            int off = DecodeTemplatedCVarValueOffset(source, vt, ptrSize, modBase, modEnd, execSections, spec.ValueSize);
            if (off > 0)
            {
                vtableValueOffset[vt] = off;
                familyValueOffset.TryAdd(spec.Family, off);
            }
        }
        // Sibling instantiations of the same C++ template family (e.g. ConfigVariable<bool> alongside ConfigVariable<float>)
        // inherit the exact same base-class layout offset before the T value member.
        foreach (var (vt, spec) in cvarVtables)
        {
            if (!vtableValueOffset.ContainsKey(vt) && familyValueOffset.TryGetValue(spec.Family, out int sharedOff))
                vtableValueOffset[vt] = sharedOff;
        }
        if (vtableValueOffset.Count == 0) return;

        // 2. Scan already-cached writable .data buffers for static instances pointing at these vftables.
        var rawHits = new List<(ulong ObjAddr, ulong Vftable, ScalarTemplateSpec Spec, int ValueOff, byte[] Data, int BufOff)>();
        foreach (var (sec, secBase, buf) in cachedBuffers)
        {
            if (!IsWritableDataSection(sec)) continue;
            for (int off = 0; off <= buf.Length - 0x40; off += ptrSize)
            {
                ulong ptr = ptrSize == 4
                    ? BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off, 4))
                    : BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));
                if (!vtableValueOffset.TryGetValue(ptr, out int valOff)) continue;
                if (off + valOff + cvarVtables[ptr].ValueSize > buf.Length) continue;
                rawHits.Add((secBase + (ulong)off, ptr, cvarVtables[ptr], valOff, buf, off));
            }
        }
        if (rawHits.Count == 0) return;

        // 3. Dynamically calibrate the embedded name string offset per template family (supports MSVC std::string SSO/heap and const char*).
        foreach (var familyGroup in rawHits.GroupBy(h => h.Spec.Family, StringComparer.Ordinal))
        {
            var members = familyGroup.ToList();
            int minValOff = members.Min(m => m.ValueOff);
            int nameOff = CalibrateEmbeddedNameOffset(source, members, ptrSize, minValOff, out bool isMsvcStdString);
            if (nameOff < 0) continue;

            foreach (var hit in members)
            {
                string? name = ReadEmbeddedIdentifier(source, hit.Data, hit.BufOff + nameOff, ptrSize, isMsvcStdString);
                if (string.IsNullOrEmpty(name) || IsNoisyCVarName(name)) continue;

                int score = ScoreGameplayCVarName(name, hit.Spec.IsBoolean);
                if (score <= 0) continue;

                int valPos = hit.BufOff + hit.ValueOff;
                ReadOnlySpan<byte> rawVal = hit.Data.AsSpan(valPos, hit.Spec.ValueSize);
                string formatted;
                if (hit.Spec.IsBoolean)
                {
                    if (rawVal[0] > 1) continue;
                    formatted = rawVal[0] == 1 ? "true" : "false";
                }
                else
                {
                    double decoded = Numbers.Decode(rawVal, hit.Spec.Kind);
                    if (!double.IsFinite(decoded) || Math.Abs(decoded) > 1e12) continue;
                    formatted = Numbers.Format(rawVal, hit.Spec.Kind);
                }

                IReadOnlyList<NativeCVarSideEffect>? sideEffects = null;
                bool hasOpaqueCallback = false;
                if (ptrSize == 8 && funcImplVtables is { Count: > 0 })
                {
                    sideEffects = DiscoverCVarCallbackSideEffects(
                        source, layout, execSections, funcImplVtables,
                        hit.Data, hit.BufOff, nameOff, isMsvcStdString ? 0x20 : ptrSize,
                        hit.ValueOff, hit.Spec.ValueSize, out hasOpaqueCallback);
                }

                output.Add(new NativeTemplatedCVar(
                    layout.Module.Name,
                    hit.Spec.Family,
                    name,
                    hit.ObjAddr,
                    hit.Vftable,
                    hit.ObjAddr + (ulong)hit.ValueOff,
                    hit.Spec.Kind,
                    hit.Spec.IsBoolean,
                    ptrSize,
                    formatted,
                    score,
                    sideEffects is { Count: > 0 } ? sideEffects : null,
                    hasOpaqueCallback));
            }
        }
    }

    static int DecodeTemplatedCVarValueOffset(
        IMemorySource source, ulong vftable, int ptrSize, ulong modBase, ulong modEnd, PeSection[] execSections, int valueSize)
    {
        if (ptrSize != 8 || valueSize < 4) return -1;
        var slotBuf = new byte[8 * 8];
        if (!source.Read(vftable, slotBuf, slotBuf.Length)) return -1;

        var codeBuf = new byte[48];
        var methodOffsets = new List<HashSet<int>>();
        for (int s = 0; s < 8; s++)
        {
            ulong fn = BinaryPrimitives.ReadUInt64LittleEndian(slotBuf.AsSpan(s * 8, 8));
            if (fn < modBase || fn >= modEnd) break;
            if (execSections.Length > 0 && !execSections.Any(sec => fn >= modBase + sec.VirtualAddress && fn < modBase + sec.VirtualAddress + sec.VirtualSize))
                break;
            if (!source.Read(fn, codeBuf, codeBuf.Length)) continue;

            var offs = new HashSet<int>();
            for (int i = 0; i <= codeBuf.Length - 7; i++)
            {
                // `lea rdx/rax, [rcx + disp32]` (48 8D 91/81 <i32>) or `mov rax, [rcx + disp32]` (48 8B 81 <i32>)
                if (codeBuf[i] == 0x48 && (codeBuf[i + 1] == 0x8D || codeBuf[i + 1] == 0x8B)
                    && (codeBuf[i + 2] & 0xC7) == 0x81)
                {
                    int disp = BinaryPrimitives.ReadInt32LittleEndian(codeBuf.AsSpan(i + 3, 4));
                    if (disp is >= 0x10 and <= 0x200) offs.Add(disp);
                }
                // `lea rdx/rax, [rcx + disp8]` (48 8D 51/41 <i8>) or `mov rax, [rcx + disp8]` (48 8B 41 <i8>)
                else if (codeBuf[i] == 0x48 && (codeBuf[i + 1] == 0x8D || codeBuf[i + 1] == 0x8B)
                    && (codeBuf[i + 2] & 0xC7) == 0x41)
                {
                    int disp = (sbyte)codeBuf[i + 3];
                    if (disp is >= 0x10 and <= 0x7F) offs.Add(disp);
                }
                // `movss/movsd xmm, [rcx + disp32]` (F3/F2 0F 10 81 <i32>)
                else if ((codeBuf[i] == 0xF3 || codeBuf[i] == 0xF2) && codeBuf[i + 1] == 0x0F && codeBuf[i + 2] == 0x10
                    && (codeBuf[i + 3] & 0xC7) == 0x81 && i + 8 <= codeBuf.Length)
                {
                    int disp = BinaryPrimitives.ReadInt32LittleEndian(codeBuf.AsSpan(i + 4, 4));
                    if (disp is >= 0x10 and <= 0x200) offs.Add(disp);
                }
            }
            if (offs.Count > 0) methodOffsets.Add(offs);
        }

        // Look for paired (current, default) offsets differing by exactly valueSize across two virtual methods
        for (int a = 0; a < methodOffsets.Count; a++)
        {
            for (int b = a + 1; b < methodOffsets.Count; b++)
            {
                foreach (int offA in methodOffsets[a])
                {
                    if (methodOffsets[b].Contains(offA + valueSize))
                        return offA;
                    if (offA >= 0x10 + valueSize && methodOffsets[b].Contains(offA - valueSize))
                        return offA - valueSize;
                }
            }
        }
        return -1;
    }

    static int CalibrateEmbeddedNameOffset(
        IMemorySource source,
        List<(ulong ObjAddr, ulong Vftable, ScalarTemplateSpec Spec, int ValueOff, byte[] Data, int BufOff)> members,
        int ptrSize, int minValOff, out bool isMsvcStdString)
    {
        isMsvcStdString = false;
        int sampleCount = Math.Min(members.Count, 24);
        int bestOff = -1;
        int bestHits = 0;
        bool bestIsStd = false;

        for (int off = ptrSize; off <= Math.Min(minValOff - ptrSize, 0x78); off += ptrSize)
        {
            int stdHits = 0, ptrHits = 0;
            for (int i = 0; i < sampleCount; i++)
            {
                var m = members[i];
                if (off + 0x20 <= minValOff && ReadEmbeddedIdentifier(source, m.Data, m.BufOff + off, ptrSize, isStdString: true) != null)
                    stdHits++;
                if (ReadEmbeddedIdentifier(source, m.Data, m.BufOff + off, ptrSize, isStdString: false) != null)
                    ptrHits++;
            }
            if (stdHits > bestHits)
            {
                bestHits = stdHits;
                bestOff = off;
                bestIsStd = true;
            }
            if (ptrHits > bestHits)
            {
                bestHits = ptrHits;
                bestOff = off;
                bestIsStd = false;
            }
        }

        int threshold = Math.Max(1, Math.Min(3, sampleCount));
        if (bestHits < threshold) return -1;
        isMsvcStdString = bestIsStd;
        return bestOff;
    }

    internal readonly record struct DecodedCallbackEffect(
        int CaptureOffset,
        int PointerHopOffset,
        int ValueOffset,
        int ValueSize,
        int DirtyFlagOffset,
        byte DirtyFlagValue);

    enum RegTagKind { Unknown, FuncImpl, NewValPtr, NewVal, CapturedObj, SubObj }

    readonly record struct RegTag(RegTagKind Kind, int CaptureOffset = 0, int PointerHopOffset = -1);

    /// <summary>
    /// Generic zero-injection discovery of MSVC std::function OnChange callbacks attached to templated CVars.
    /// Locates callback listener containers ({ptr, count} or {begin, end} or inline std::function) inside the CVar
    /// object before ValueOffset, resolves MSVC _Func_base::_Do_call (slot[2]), and decodes pure short setter/dirty-flag
    /// lambdas into verifiable vftable-guarded NativeCVarSideEffect entries.
    /// </summary>
    static List<NativeCVarSideEffect> DiscoverCVarCallbackSideEffects(
        IMemorySource source,
        PeLayout layout,
        PeSection[] execSections,
        HashSet<ulong> funcImplVtables,
        byte[] dataBuf,
        int bufOff,
        int nameOff,
        int nameBytes,
        int valueOff,
        int expectedValueSize,
        out bool hasOpaqueCallback)
    {
        hasOpaqueCallback = false;
        var results = new List<NativeCVarSideEffect>();
        ulong modBase = layout.Module.Address;
        ulong modEnd = modBase + (ulong)layout.Module.Length;
        var roSections = layout.Sections.Where(IsReadOnlyDataSection).ToArray();
        var rwSections = layout.Sections.Where(IsWritableDataSection).ToArray();

        for (int off = 8; off <= valueOff - 8; off += 8)
        {
            if (off >= nameOff && off < nameOff + nameBytes) continue;
            if (bufOff + off + 8 > dataBuf.Length) break;

            ulong q0 = BinaryPrimitives.ReadUInt64LittleEndian(dataBuf.AsSpan(bufOff + off, 8));
            if (q0 < 0x10000 || q0 >= 0x00007FFFFFFFFFFFUL || (q0 & 7) != 0) continue;

            // Case A: Direct inline std::function _Func_impl vftable inside the CVar object itself
            if (funcImplVtables.Contains(q0))
            {
                InspectFuncImplEntry(source, layout, execSections, roSections, rwSections,
                    q0, dataBuf.AsSpan(bufOff + off, Math.Min(0x40, dataBuf.Length - (bufOff + off))),
                    expectedValueSize, results, ref hasOpaqueCallback);
                continue;
            }

            // Case B: Pointer to listener array ({ptr, count} or std::vector {begin, end})
            if (off + 16 > valueOff || bufOff + off + 16 > dataBuf.Length) continue;
            ulong q1 = BinaryPrimitives.ReadUInt64LittleEndian(dataBuf.AsSpan(bufOff + off + 8, 8));
            int maxListeners;
            int readLen;
            if (q1 is >= 1 and <= 8)
            {
                maxListeners = (int)q1;
                // Bound read strictly to 1 entry (0x50 bytes) when count == 1 so we never bleed into adjacent heap blocks!
                readLen = maxListeners == 1 ? 0x50 : Math.Min(maxListeners * 0x60, 0x300);
            }
            else if (q1 > q0 && (q1 - q0) is >= 0x40 and <= 8 * 0x60 && ((q1 - q0) & 7) == 0)
            {
                readLen = (int)(q1 - q0);
                maxListeners = Math.Max(1, readLen / 0x40);
            }
            else
            {
                continue;
            }

            var cbBuf = new byte[readLen];
            if (!source.Read(q0, cbBuf, readLen)) continue;

            int matched = 0;
            for (int pos = 0; pos <= cbBuf.Length - 16 && matched < maxListeners; pos += 8)
            {
                ulong maybeVft = BinaryPrimitives.ReadUInt64LittleEndian(cbBuf.AsSpan(pos, 8));
                if (!funcImplVtables.Contains(maybeVft)) continue;

                // Validate MSVC SBO std::function self-pointer when the full 0x40-byte storage fits
                if (pos + 0x40 <= cbBuf.Length)
                {
                    ulong sboSelf = BinaryPrimitives.ReadUInt64LittleEndian(cbBuf.AsSpan(pos + 0x38, 8));
                    if (sboSelf != q0 + (ulong)pos)
                    {
                        // Non-SBO or unrelated vtable match: skip if slot[2] isn't executable
                        if (sboSelf != 0 && (sboSelf < 0x10000 || sboSelf >= 0x00007FFFFFFFFFFFUL))
                            continue;
                    }
                }

                matched++;
                InspectFuncImplEntry(source, layout, execSections, roSections, rwSections,
                    maybeVft, cbBuf.AsSpan(pos, Math.Min(0x40, cbBuf.Length - pos)),
                    expectedValueSize, results, ref hasOpaqueCallback);
                pos += 0x38; // advance past this 0x40-byte std::function body
            }
            if (matched > 0) break;
        }

        return results;
    }

    static void InspectFuncImplEntry(
        IMemorySource source,
        PeLayout layout,
        PeSection[] execSections,
        PeSection[] roSections,
        PeSection[] rwSections,
        ulong funcVftable,
        ReadOnlySpan<byte> funcImplBytes,
        int expectedValueSize,
        List<NativeCVarSideEffect> results,
        ref bool hasOpaqueCallback)
    {
        ulong modBase = layout.Module.Address;
        ulong modEnd = modBase + (ulong)layout.Module.Length;
        var slotBuf = new byte[24];
        if (!source.Read(funcVftable, slotBuf, slotBuf.Length)) return;
        ulong doCall = BinaryPrimitives.ReadUInt64LittleEndian(slotBuf.AsSpan(16, 8)); // MSVC _Func_base::slot[2] = _Do_call
        if (doCall < modBase || doCall >= modEnd) return;
        if (execSections.Length > 0 && !execSections.Any(s => doCall >= modBase + s.VirtualAddress && doCall < modBase + s.VirtualAddress + s.VirtualSize))
            return;

        var codeBuf = new byte[96];
        if (!source.Read(doCall, codeBuf, codeBuf.Length)) return;

        if (!TryDecodePureSetterCallback(codeBuf, expectedValueSize, out var decoded))
        {
            hasOpaqueCallback = true;
            return;
        }

        if (decoded.CaptureOffset + 8 > funcImplBytes.Length)
        {
            hasOpaqueCallback = true;
            return;
        }

        ulong capObj = BinaryPrimitives.ReadUInt64LittleEndian(funcImplBytes.Slice(decoded.CaptureOffset, 8));
        if (capObj < 0x10000 || capObj >= 0x00007FFFFFFFFFFFUL || (capObj & 7) != 0)
        {
            hasOpaqueCallback = true;
            return;
        }

        // Verify captured object identity: either a live virtual object (vftable in module read-only data)
        // or a static object inside module writable data.
        var ptrBuf = new byte[8];
        if (!source.Read(capObj, ptrBuf, 8))
        {
            hasOpaqueCallback = true;
            return;
        }
        ulong capVft = BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf.AsSpan(0, 8));
        bool validVft = capVft >= modBase && capVft < modEnd
            && (roSections.Length == 0 || roSections.Any(s => capVft >= modBase + s.VirtualAddress && capVft < modBase + s.VirtualAddress + s.VirtualSize));
        bool isStaticDataObj = capObj >= modBase && capObj < modEnd
            && rwSections.Any(s => capObj >= modBase + s.VirtualAddress && capObj < modBase + s.VirtualAddress + s.VirtualSize);
        if (!validVft && !isStaticDataObj)
        {
            hasOpaqueCallback = true;
            return;
        }
        if (!validVft) capVft = 0;

        // If the lambda dereferences a sub-object pointer ([capObj + PointerHopOffset]), verify it is currently live and readable.
        if (decoded.PointerHopOffset >= 0)
        {
            if (!source.Read(capObj + (ulong)decoded.PointerHopOffset, ptrBuf, 8))
            {
                hasOpaqueCallback = true;
                return;
            }
            ulong subObj = BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf.AsSpan(0, 8));
            if (subObj < 0x10000 || subObj >= 0x00007FFFFFFFFFFFUL)
            {
                hasOpaqueCallback = true;
                return;
            }
            var probeBuf = new byte[expectedValueSize];
            if (!source.Read(subObj + (ulong)decoded.ValueOffset, probeBuf, expectedValueSize))
            {
                hasOpaqueCallback = true;
                return;
            }
        }
        else
        {
            var probeBuf = new byte[expectedValueSize];
            if (!source.Read(capObj + (ulong)decoded.ValueOffset, probeBuf, expectedValueSize))
            {
                hasOpaqueCallback = true;
                return;
            }
        }

        results.Add(new NativeCVarSideEffect(
            capObj,
            capVft,
            decoded.PointerHopOffset,
            decoded.ValueOffset,
            decoded.DirtyFlagOffset,
            decoded.DirtyFlagValue));
    }

    /// <summary>
    /// Deterministic abstract-register decoder for short x64 MSVC std::function::_Do_call(rcx=impl, rdx=&amp;newVal)
    /// setter lambdas. Recognizes pure memory-write thunks (no call/indirect-jmp/loops) that copy newVal to
    /// [capturedObj + valOff] or [[capturedObj + hopOff] + valOff] and optionally set a dirty byte [capturedObj + dirtyOff] = imm8.
    /// </summary>
    internal static bool TryDecodePureSetterCallback(
        ReadOnlySpan<byte> code,
        int expectedValueSize,
        out DecodedCallbackEffect effect)
    {
        effect = default;
        if (code.Length < 4) return false;

        var gp = new RegTag[16];
        var xmm = new RegTag[16];
        gp[1] = new RegTag(RegTagKind.FuncImpl);   // rcx = _Func_impl*
        gp[2] = new RegTag(RegTagKind.NewValPtr);  // rdx = const T& newVal (or T by value)
        xmm[1] = new RegTag(RegTagKind.NewVal);    // xmm1 = float/double by value

        bool sawValueDeref = false;
        bool hasValueWrite = false;
        int valCap = -1, valHop = -1, valOff = -1, valSize = 0;
        bool hasDirtyWrite = false;
        int dirtyCap = -1, dirtyOff = -1;
        byte dirtyVal = 0;

        int ip = 0;
        int maxIp = Math.Min(code.Length, 80);
        while (ip < maxIp)
        {
            byte op = code[ip];
            if (op == 0xC3) // ret
            {
                if (!hasValueWrite || valSize != expectedValueSize) return false;
                if (hasDirtyWrite && dirtyCap != valCap) return false;
                effect = new DecodedCallbackEffect(valCap, valHop, valOff, valSize, hasDirtyWrite ? dirtyOff : -1, dirtyVal);
                return true;
            }
            if (op == 0x90) { ip++; continue; } // nop

            // Forward early-exit conditional jump to ret (`je`/`jne` rel8)
            if (op is 0x74 or 0x75)
            {
                if (ip + 2 > maxIp) return false;
                sbyte rel8 = (sbyte)code[ip + 1];
                int target = ip + 2 + rel8;
                if (rel8 <= 0 || target >= code.Length || code[target] != 0xC3) return false;
                ip += 2;
                continue;
            }

            // Reject calls, unconditional jumps, returns with imm, or system instructions
            if (op is 0xE8 or 0xE9 or 0xEB or 0xFF or 0xC2 or 0xCC) return false;

            // Optional legacy prefixes (F2/F3/66) and REX (40..4F)
            byte legacyPrefix = 0;
            while (ip < maxIp && code[ip] is 0xF2 or 0xF3 or 0x66)
                legacyPrefix = code[ip++];
            if (ip >= maxIp) return false;

            bool rexW = false, rexR = false, rexX = false, rexB = false;
            if (code[ip] >= 0x40 && code[ip] <= 0x4F)
            {
                byte rex = code[ip++];
                rexW = (rex & 8) != 0;
                rexR = (rex & 4) != 0;
                rexX = (rex & 2) != 0;
                rexB = (rex & 1) != 0;
            }
            if (ip >= maxIp) return false;

            byte opc = code[ip++];
            if (opc == 0x0F)
            {
                if (ip >= maxIp) return false;
                byte opc2 = code[ip++];
                // Forward early-exit `je`/`jne` rel32 to ret
                if (opc2 is 0x84 or 0x85)
                {
                    if (ip + 4 > maxIp) return false;
                    int rel32 = BinaryPrimitives.ReadInt32LittleEndian(code.Slice(ip, 4));
                    long target = (long)ip + 4 + rel32;
                    if (rel32 <= 0 || target >= code.Length || code[(int)target] != 0xC3) return false;
                    ip += 4;
                    continue;
                }
                if (!DecodeModRm(code, ref ip, maxIp, rexR, rexX, rexB, out int reg, out int baseReg, out int disp, out bool hasMem, out bool isRipRel))
                    return false;

                if (opc2 == 0xB6) // movzx r32/64, byte ptr [mem]
                {
                    if (hasMem && !isRipRel && gp[baseReg].Kind == RegTagKind.NewValPtr && disp == 0)
                    {
                        gp[reg] = new RegTag(RegTagKind.NewVal);
                        sawValueDeref = true;
                    }
                    else
                    {
                        gp[reg] = default;
                    }
                    continue;
                }
                if (opc2 == 0x10 && legacyPrefix is 0xF3 or 0xF2) // movss/movsd xmm, [mem]
                {
                    if (hasMem && !isRipRel && gp[baseReg].Kind == RegTagKind.NewValPtr && disp == 0)
                    {
                        xmm[reg] = new RegTag(RegTagKind.NewVal);
                        sawValueDeref = true;
                    }
                    else if (!hasMem)
                    {
                        xmm[reg] = xmm[baseReg];
                    }
                    else
                    {
                        xmm[reg] = default;
                    }
                    continue;
                }
                if (opc2 == 0x11 && legacyPrefix is 0xF3 or 0xF2) // movss/movsd [mem], xmm
                {
                    if (!hasMem || isRipRel) return false;
                    int sz = legacyPrefix == 0xF2 ? 8 : 4;
                    if (xmm[reg].Kind != RegTagKind.NewVal) return false;
                    if (!TryRecordValueStore(gp[baseReg], disp, sz, ref hasValueWrite, ref valCap, ref valHop, ref valOff, ref valSize))
                        return false;
                    continue;
                }
                if (opc2 == 0x2E) // ucomiss/ucomisd (read-only compare)
                {
                    continue;
                }
                return false;
            }

            if (opc is 0x8B or 0x8A) // mov reg, [mem] / mov reg, reg
            {
                if (!DecodeModRm(code, ref ip, maxIp, rexR, rexX, rexB, out int reg, out int baseReg, out int disp, out bool hasMem, out bool isRipRel))
                    return false;
                if (!hasMem)
                {
                    gp[reg] = gp[baseReg];
                    continue;
                }
                if (isRipRel) { gp[reg] = default; continue; }

                var srcTag = gp[baseReg];
                if (opc == 0x8B && rexW && srcTag.Kind == RegTagKind.FuncImpl && disp is >= 8 and <= 0x30)
                {
                    gp[reg] = new RegTag(RegTagKind.CapturedObj, CaptureOffset: disp);
                }
                else if (opc == 0x8B && rexW && srcTag.Kind == RegTagKind.CapturedObj && disp is >= 0 and <= 0x4000)
                {
                    gp[reg] = new RegTag(RegTagKind.SubObj, CaptureOffset: srcTag.CaptureOffset, PointerHopOffset: disp);
                }
                else if (srcTag.Kind == RegTagKind.NewValPtr && disp == 0)
                {
                    gp[reg] = new RegTag(RegTagKind.NewVal);
                    sawValueDeref = true;
                }
                else
                {
                    gp[reg] = default;
                }
                continue;
            }

            if (opc is 0x38 or 0x39 or 0x3A or 0x3B or 0x84 or 0x85) // cmp / test (read-only)
            {
                if (!DecodeModRm(code, ref ip, maxIp, rexR, rexX, rexB, out _, out _, out _, out _, out _))
                    return false;
                continue;
            }

            if (opc == 0xC6) // mov byte ptr [mem], imm8
            {
                if (!DecodeModRm(code, ref ip, maxIp, rexR, rexX, rexB, out int subOp, out int baseReg, out int disp, out bool hasMem, out bool isRipRel))
                    return false;
                if ((subOp & 7) != 0 || !hasMem || isRipRel || ip >= maxIp) return false;
                byte imm8 = code[ip++];
                var dstTag = gp[baseReg];
                if (dstTag.Kind == RegTagKind.CapturedObj && disp is >= 0 and <= 0x4000)
                {
                    if (hasDirtyWrite) return false;
                    hasDirtyWrite = true;
                    dirtyCap = dstTag.CaptureOffset;
                    dirtyOff = disp;
                    dirtyVal = imm8;
                    continue;
                }
                return false;
            }

            if (opc is 0x88 or 0x89) // mov [mem], reg8 / mov [mem], reg32/64
            {
                if (!DecodeModRm(code, ref ip, maxIp, rexR, rexX, rexB, out int reg, out int baseReg, out int disp, out bool hasMem, out bool isRipRel))
                    return false;
                if (!hasMem)
                {
                    gp[baseReg] = gp[reg];
                    continue;
                }
                if (isRipRel) return false;
                int sz = opc == 0x88 ? 1 : (rexW ? 8 : 4);
                bool isNewVal = gp[reg].Kind == RegTagKind.NewVal
                    || (!sawValueDeref && gp[reg].Kind == RegTagKind.NewValPtr);
                if (!isNewVal) return false;
                if (!TryRecordValueStore(gp[baseReg], disp, sz, ref hasValueWrite, ref valCap, ref valHop, ref valOff, ref valSize))
                    return false;
                continue;
            }

            // Unknown or unsafe instruction
            return false;
        }

        return false;
    }

    static bool TryRecordValueStore(
        RegTag dstTag,
        int disp,
        int size,
        ref bool hasValueWrite,
        ref int valCap,
        ref int valHop,
        ref int valOff,
        ref int valSize)
    {
        if (hasValueWrite || disp is < 0 or > 0x4000) return false;
        if (dstTag.Kind == RegTagKind.SubObj)
        {
            hasValueWrite = true;
            valCap = dstTag.CaptureOffset;
            valHop = dstTag.PointerHopOffset;
            valOff = disp;
            valSize = size;
            return true;
        }
        if (dstTag.Kind == RegTagKind.CapturedObj)
        {
            hasValueWrite = true;
            valCap = dstTag.CaptureOffset;
            valHop = -1;
            valOff = disp;
            valSize = size;
            return true;
        }
        return false;
    }

    static bool DecodeModRm(
        ReadOnlySpan<byte> code,
        ref int ip,
        int maxIp,
        bool rexR,
        bool rexX,
        bool rexB,
        out int reg,
        out int baseReg,
        out int disp,
        out bool hasMem,
        out bool isRipRel)
    {
        reg = 0; baseReg = 0; disp = 0; hasMem = false; isRipRel = false;
        if (ip >= maxIp) return false;
        byte modrm = code[ip++];
        int mod = (modrm >> 6) & 3;
        reg = ((modrm >> 3) & 7) | (rexR ? 8 : 0);
        int rmLow = modrm & 7;
        if (mod == 3)
        {
            baseReg = rmLow | (rexB ? 8 : 0);
            return true;
        }
        hasMem = true;
        if (rmLow == 4) // SIB byte
        {
            if (ip >= maxIp) return false;
            byte sib = code[ip++];
            int index = ((sib >> 3) & 7) | (rexX ? 8 : 0);
            if (index != 4) return false; // reject scaled-index addressing
            int sibBaseLow = sib & 7;
            if (mod == 0 && sibBaseLow == 5) return false; // disp32-only absolute
            baseReg = sibBaseLow | (rexB ? 8 : 0);
        }
        else if (mod == 0 && rmLow == 5)
        {
            isRipRel = true;
            if (ip + 4 > maxIp) return false;
            disp = BinaryPrimitives.ReadInt32LittleEndian(code.Slice(ip, 4));
            ip += 4;
            return true;
        }
        else
        {
            baseReg = rmLow | (rexB ? 8 : 0);
        }

        if (mod == 1)
        {
            if (ip >= maxIp) return false;
            disp = (sbyte)code[ip++];
        }
        else if (mod == 2)
        {
            if (ip + 4 > maxIp) return false;
            disp = BinaryPrimitives.ReadInt32LittleEndian(code.Slice(ip, 4));
            ip += 4;
        }
        return true;
    }

    static string? ReadEmbeddedIdentifier(IMemorySource source, byte[] buf, int pos, int ptrSize, bool isStdString)
    {
        if (pos < 0 || pos + ptrSize > buf.Length) return null;
        string candidate;
        if (isStdString)
        {
            if (ptrSize != 8 || pos + 0x20 > buf.Length) return null;
            ulong sz = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(pos + 0x10, 8));
            ulong cap = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(pos + 0x18, 8));
            if (sz is < 3 or > 80 || cap < 15 || cap > 512 || sz > cap) return null;
            if (cap >= 16)
            {
                ulong heapPtr = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(pos, 8));
                if (heapPtr < 0x10000 || heapPtr > 0x00007FFFFFFFFFFFUL) return null;
                byte[] tmp = new byte[(int)sz];
                if (!source.Read(heapPtr, tmp, tmp.Length)) return null;
                candidate = Encoding.ASCII.GetString(tmp);
            }
            else
            {
                candidate = Encoding.ASCII.GetString(buf, pos, (int)sz);
            }
        }
        else
        {
            ulong strPtr = ptrSize == 4
                ? BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos, 4))
                : BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(pos, 8));
            if (strPtr < 0x10000 || (ptrSize == 8 && strPtr > 0x00007FFFFFFFFFFFUL)) return null;
            byte[] tmp = new byte[80];
            if (!source.Read(strPtr, tmp, tmp.Length)) return null;
            int nul = Array.IndexOf(tmp, (byte)0);
            if (nul < 3) return null;
            candidate = Encoding.ASCII.GetString(tmp, 0, nul);
        }

        if (candidate.Length is < 3 or > 80 || !char.IsAsciiLetter(candidate[0])) return null;
        bool hasUnderscoreOrLower = false;
        foreach (char c in candidate)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_')) return null;
            if (c == '_' || char.IsAsciiLetterLower(c)) hasUnderscoreOrLower = true;
        }
        return hasUnderscoreOrLower ? candidate : null;
    }

    static readonly string[] NoisyCVarPrefixes =
    [
        "r_", "d3d", "dx12", "gpu_", "gfx_", "shadow", "render", "audio_", "sound_", "sfx_", "bgm_",
        "hud_", "gui_", "ui_", "camera_", "telemetry", "log_", "net_", "steam_", "mods_", "email_",
        "toast_", "season_", "blas_", "multiplayer_", "server_lobby_", "show_", "open_", "last_",
        "enable_biom_", "map_generator_", "map_no_", "map_non_", "disable_blueprint_", "disable_research_",
        "damage_highlight_", "building_icon_", "g_buildings_damage_annoucements", "g_buildings_destroy_annoucements",
        "g_buildings_leave_ruins", "g_buildings_ruins_lifetime", "g_boss_health_bars", "g_enable_tutorials",
        "full_storage_", "ammo_prediction_", "debug_gns_", "debug_check_", "debug_show_", "debug_display_",
        "debug_disable_", "debug_autosave_", "debug_audio_", "debug_camera_", "debug_dialog_", "debug_dirty_",
        "debug_entity_", "debug_energy_", "debug_build_", "debug_building_", "debug_area_", "debug_action_",
        "debug_active_", "debug_campaign_", "debug_converters", "debug_crash_", "debug_custom_", "debug_databases",
        "debug_difficulty", "debug_rebuild_", "debug_client_", "debug_server_", "debug_net_"
    ];

    static bool IsNoisyCVarName(string name)
    {
        string low = name.ToLowerInvariant();
        foreach (string p in NoisyCVarPrefixes)
            if (low.StartsWith(p, StringComparison.Ordinal)) return true;
        if (low.Contains("_debug", StringComparison.Ordinal) && !low.StartsWith("cheat_", StringComparison.Ordinal))
            return true;
        if (low.Contains("telemetry", StringComparison.Ordinal) || low.Contains("popup", StringComparison.Ordinal)
            || low.Contains("newsletter", StringComparison.Ordinal) || low.Contains("shader", StringComparison.Ordinal)
            || low.Contains("texture", StringComparison.Ordinal) || low.Contains("profiler", StringComparison.Ordinal)
            || low.Contains("annoucement", StringComparison.Ordinal) || low.Contains("announcement", StringComparison.Ordinal)
            || low.Contains("mouse", StringComparison.Ordinal) || low.Contains("gamepad", StringComparison.Ordinal)
            || low.Contains("_pad", StringComparison.Ordinal) || low.Contains("camera", StringComparison.Ordinal)
            || low.Contains("fov", StringComparison.Ordinal) || low.Contains("breath", StringComparison.Ordinal)
            || low.Contains("widget", StringComparison.Ordinal) || low.Contains("highlight", StringComparison.Ordinal)
            || low.Contains("sound", StringComparison.Ordinal) || low.Contains("audio", StringComparison.Ordinal)
            || low.Contains("voice", StringComparison.Ordinal) || low.Contains("rumble", StringComparison.Ordinal)
            || low.Contains("vibration", StringComparison.Ordinal) || low.Contains("tutorial", StringComparison.Ordinal)
            || low.Contains("subtitle", StringComparison.Ordinal) || low.Contains("ragdoll", StringComparison.Ordinal)
            || low.Contains("decal", StringComparison.Ordinal) || low.Contains("overshoot", StringComparison.Ordinal)
            || low.Contains("undershoot", StringComparison.Ordinal) || low.StartsWith("look", StringComparison.Ordinal))
            return true;
        return false;
    }

    internal static int ScoreGameplayCVarName(string name, bool isBool)
    {
        string low = name.ToLowerInvariant();
        int score = 0;
        if (low.StartsWith("cheat_", StringComparison.Ordinal)) score += 90;
        if (low.Contains("god_mode", StringComparison.Ordinal) || low.Contains("godmode", StringComparison.Ordinal)
            || low.Contains("invinc", StringComparison.Ordinal) || low.Contains("invulnerab", StringComparison.Ordinal)
            || low.Contains("nodamage", StringComparison.Ordinal) || low.Contains("no_damage", StringComparison.Ordinal)) score += 55;
        if (low.Contains("unlimited", StringComparison.Ordinal) || low.Contains("infinite", StringComparison.Ordinal)) score += 45;
        if (low.Contains("free_build", StringComparison.Ordinal) || low.Contains("no_clip", StringComparison.Ordinal)
            || low.Contains("noclip", StringComparison.Ordinal) || low.Contains("ignore_limit", StringComparison.Ordinal)) score += 40;
        if (low.Contains("money", StringComparison.Ordinal) || low.Contains("ammo", StringComparison.Ordinal)
            || low.Contains("arrow", StringComparison.Ordinal) || low.Contains("throwable", StringComparison.Ordinal)
            || low.Contains("consumable", StringComparison.Ordinal) || low.Contains("lockpick", StringComparison.Ordinal)
            || low.Contains("health", StringComparison.Ordinal) || low.Contains("stamina", StringComparison.Ordinal)
            || low.Contains("damage", StringComparison.Ordinal) || low.Contains("durability", StringComparison.Ordinal)
            || low.Contains("inventory", StringComparison.Ordinal) || low.Contains("resource", StringComparison.Ordinal)
            || low.Contains("energy", StringComparison.Ordinal) || low.Contains("fury", StringComparison.Ordinal)
            || low.Contains("mana", StringComparison.Ordinal) || low.Contains("armor", StringComparison.Ordinal)
            || low.Contains("shield", StringComparison.Ordinal) || low.Contains("skill", StringComparison.Ordinal)
            || low.Contains("experience", StringComparison.Ordinal) || low.Contains("stealth", StringComparison.Ordinal)
            || low.Contains("recoil", StringComparison.Ordinal) || low.Contains("craft", StringComparison.Ordinal)) score += 25;
        if (low.Contains("multiplier", StringComparison.Ordinal) || low.Contains("factor", StringComparison.Ordinal)
            || low.Contains("mul", StringComparison.Ordinal) || low.Contains("bonus", StringComparison.Ordinal)
            || low.Contains("speed", StringComparison.Ordinal) || low.Contains("fire_rate", StringComparison.Ordinal)
            || low.Contains("lifesteal", StringComparison.Ordinal) || low.Contains("loot", StringComparison.Ordinal)
            || low.Contains("time_scale", StringComparison.Ordinal) || low.Contains("cooldown", StringComparison.Ordinal)
            || low.Contains("regen", StringComparison.Ordinal) || low.Contains("drain", StringComparison.Ordinal)
            || low.Contains("jump", StringComparison.Ordinal) || low.Contains("sprint", StringComparison.Ordinal)
            || low.Contains("reload", StringComparison.Ordinal) || low.Contains("carry", StringComparison.Ordinal)
            || low.Contains("weight", StringComparison.Ordinal) || low.Contains("falldamage", StringComparison.Ordinal))
        {
            score += 20;
            if (low.Contains("building", StringComparison.Ordinal) || low.Contains("weapon", StringComparison.Ordinal)
                || low.Contains("max", StringComparison.Ordinal))
                score += 12;
        }
        if (low.Contains("unlock", StringComparison.Ordinal) || low.Contains("reveal", StringComparison.Ordinal)
            || low.Contains("teleport", StringComparison.Ordinal) || low.Contains("research", StringComparison.Ordinal)) score += 18;
        if (isBool && low.Contains("friendly_fire", StringComparison.Ordinal)) score = Math.Min(score, 20);

        // Prioritize clean, player-wide L1 core attributes (MaxHealth, MaxStamina, InfiniteStamina, MaxInventorySize,
        // MoveSpeed, JumpHeight, DurabilityBonus, FuryChargeMultiplier) ahead of verbose niche/single-weapon tuning knobs.
        if (score > 0)
        {
            if (low is "maxhealth" or "maxstamina" or "infinitestamina" or "unlimitedstamina" or "unlimitedammo"
                or "infiniteammo" or "infinitearrows" or "unlimitedarrows" or "infiniteoxygen" or "infiniteconsumables"
                or "infinitethrowables" or "infinitedurability" or "noreload" or "norecoil" or "freecraft"
                or "nodamage" or "godmode" or "maxinventorysize"
                or "carryweight" or "maxcarryweight" or "movespeed" or "sprintspeed" or "jumpheight"
                or "skillpoints" or "durabilitybonus" or "maxhealthtotalmul" or "maxstaminamultiplier"
                or "maxstaminadrainfactor" or "furychargemultiplier" or "actionsxpmultiplier"
                or "criticalhitdamagemul" or "bulletreloadspeed" or "buffaddhealthmul" or "chargeweapondurabilitymul")
                score += 40;
            else if (name.Length <= 22)
                score += 18;
            else if (name.Length >= 32)
                score -= 22;

            if (low.Contains("scaledby", StringComparison.Ordinal) || low.Contains("relativefor", StringComparison.Ordinal)
                || low.Contains("during", StringComparison.Ordinal) || low.Contains("threshold", StringComparison.Ordinal)
                || low.Contains("flamethrower", StringComparison.Ordinal) || low.Contains("crossbow", StringComparison.Ordinal)
                || low.Contains("pistol", StringComparison.Ordinal) || low.Contains("revolver", StringComparison.Ordinal)
                || low.Contains("rifle", StringComparison.Ordinal) || low.Contains("shotgun", StringComparison.Ordinal)
                || low.Contains("smg", StringComparison.Ordinal)
                || low.Contains("buggy", StringComparison.Ordinal) || low.Contains("slope", StringComparison.Ordinal)
                || low.Contains("effect", StringComparison.Ordinal) || low.Contains("delay", StringComparison.Ordinal)
                || low.Contains("manual", StringComparison.Ordinal) || low.Contains("block", StringComparison.Ordinal)
                || low.Contains("dlc", StringComparison.Ordinal) || low.Contains("npc", StringComparison.Ordinal)
                || low.Contains("enemy", StringComparison.Ordinal))
                score -= 30;
        }
        return score;
    }

    static byte[]? ReadSectionChunked(IMemorySource source, ulong baseAddress, int length)
    {
        if (length <= 0) return null;
        if (length <= ChunkSize)
        {
            var single = new byte[length];
            if (source.Read(baseAddress, single, length)) return single;
            return ReadPagesFallback(source, baseAddress, single, 0, length) > 0 ? single : null;
        }
        var buf = new byte[length];
        var chunk = new byte[ChunkSize];
        int readableBytes = 0;
        for (int offset = 0; offset < length; offset += ChunkSize)
        {
            int toRead = Math.Min(ChunkSize, length - offset);
            if (source.Read(baseAddress + (ulong)offset, chunk, toRead))
            {
                Buffer.BlockCopy(chunk, 0, buf, offset, toRead);
                readableBytes += toRead;
            }
            else
            {
                readableBytes += ReadPagesFallback(source, baseAddress + (ulong)offset, buf, offset, toRead);
            }
        }
        return readableBytes > 0 ? buf : null;
    }

    static int ReadPagesFallback(IMemorySource source, ulong baseAddress, byte[] destination, int destOffset, int length)
    {
        const int pageSize = 4096;
        var page = new byte[pageSize];
        int readable = 0;
        for (int off = 0; off < length; off += pageSize)
        {
            int toRead = Math.Min(pageSize, length - off);
            if (source.Read(baseAddress + (ulong)off, page, toRead))
            {
                Buffer.BlockCopy(page, 0, destination, destOffset + off, toRead);
                readable += toRead;
            }
        }
        return readable;
    }

    static bool IsPointerInsideModuleReadOnlyData(ulong addr, IReadOnlyList<PeLayout> layouts)
    {
        for (int i = 0; i < layouts.Count; i++)
        {
            var l = layouts[i];
            ulong modBase = l.Module.Address;
            ulong modEnd = modBase + (ulong)l.Module.Length;
            if (addr < modBase || addr >= modEnd) continue;
            uint rva = (uint)(addr - modBase);
            foreach (var sec in l.Sections)
            {
                if (IsReadOnlyDataSection(sec) && rva >= sec.VirtualAddress && rva < sec.VirtualAddress + sec.VirtualSize)
                    return true;
            }
        }
        return false;
    }

    static void ScanStaticPointersForInstances(
        IMemorySource source,
        PeLayout layout,
        IReadOnlyList<PeLayout> allLayouts,
        Dictionary<ulong, NativeRttiClassInfo> byVftable,
        HashSet<ulong> seenInstances,
        Dictionary<ulong, int> countPerClass,
        List<NativeRttiInstance> output)
    {
        int ptrSize = layout.PointerWidthBytes;
        ulong addrLimit = ptrSize == 4 ? (1UL << 32) : (1UL << 47);
        var ptrBuf = new byte[8];
        var subObjBuf = new byte[0x200];
        var seenRoots = new HashSet<ulong>();
        var walkedComponentRoots = new HashSet<ulong>();
        long graphBytesUsed = 0;
        const int maxSecondHopRoots = 1024;

        foreach (var sec in layout.Sections.Where(IsWritableDataSection))
        {
            int len = (int)Math.Min(sec.VirtualSize, MaxStaticDataScanBytes);
            if (len < ptrSize) continue;
            ulong secBase = layout.Module.Address + sec.VirtualAddress;
            if (ReadSectionChunked(source, secBase, len) is not { } buf) continue;

            for (int off = 0; off <= len - ptrSize; off += ptrSize)
            {
                ulong val = ptrSize == 4
                    ? BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off, 4))
                    : BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));

                // Direct static instance (vptr directly in .data)
                if (byVftable.TryGetValue(val, out var directCls))
                {
                    ulong instAddr = secBase + (ulong)off;
                    TryCollectInstance(source, directCls, instAddr, $"{layout.Module.Name}+0x{sec.VirtualAddress + (uint)off:X}",
                        seenInstances, countPerClass, output, isRootOwned: true);
                    if (ShouldWalkComponentGraph(directCls.ClassName) && walkedComponentRoots.Count < MaxRootGraphWalks && walkedComponentRoots.Add(instAddr))
                    {
                        WalkRootComponentGraph(source, instAddr, ptrSize, addrLimit, allLayouts, byVftable, seenInstances, countPerClass, output, ref graphBytesUsed);
                    }
                }
                // 1-level static global pointer -> heap instance (plus bounded component-graph & 2-level hop for singleton/player roots)
                else if (val >= 0x10000 && val < addrLimit && (val % (ulong)ptrSize) == 0)
                {
                    if (source.Read(val, ptrBuf, ptrSize))
                    {
                        ulong vptr = ptrSize == 4
                            ? BinaryPrimitives.ReadUInt32LittleEndian(ptrBuf.AsSpan(0, 4))
                            : BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf.AsSpan(0, 8));
                        if (byVftable.TryGetValue(vptr, out var heapCls))
                        {
                            TryCollectInstance(source, heapCls, val, $"*{layout.Module.Name}+0x{sec.VirtualAddress + (uint)off:X}",
                                seenInstances, countPerClass, output, isRootOwned: true);
                            if (ShouldWalkComponentGraph(heapCls.ClassName) && walkedComponentRoots.Count < MaxRootGraphWalks && walkedComponentRoots.Add(val))
                            {
                                WalkRootComponentGraph(source, val, ptrSize, addrLimit, allLayouts, byVftable, seenInstances, countPerClass, output, ref graphBytesUsed);
                            }
                        }
                        else if (seenRoots.Count < maxSecondHopRoots
                                 && IsPointerInsideModuleReadOnlyData(vptr, allLayouts)
                                 && seenRoots.Add(val)
                                 && source.Read(val, subObjBuf, subObjBuf.Length))
                        {
                            for (int subOff = ptrSize; subOff <= subObjBuf.Length - ptrSize; subOff += ptrSize)
                            {
                                ulong subPtr = ptrSize == 4
                                    ? BinaryPrimitives.ReadUInt32LittleEndian(subObjBuf.AsSpan(subOff, 4))
                                    : BinaryPrimitives.ReadUInt64LittleEndian(subObjBuf.AsSpan(subOff, 8));
                                if (subPtr < 0x10000 || subPtr >= addrLimit || (subPtr % (ulong)ptrSize) != 0) continue;
                                if (!source.Read(subPtr, ptrBuf, ptrSize)) continue;
                                ulong subVptr = ptrSize == 4
                                    ? BinaryPrimitives.ReadUInt32LittleEndian(ptrBuf.AsSpan(0, 4))
                                    : BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf.AsSpan(0, 8));
                                if (byVftable.TryGetValue(subVptr, out var subCls))
                                {
                                    TryCollectInstance(source, subCls, subPtr, $"**{layout.Module.Name}+0x{sec.VirtualAddress + (uint)off:X}+0x{subOff:X}",
                                        seenInstances, countPerClass, output, isRootOwned: true);
                                    if (ShouldWalkComponentGraph(subCls.ClassName) && walkedComponentRoots.Count < MaxRootGraphWalks && walkedComponentRoots.Add(subPtr))
                                    {
                                        WalkRootComponentGraph(source, subPtr, ptrSize, addrLimit, allLayouts, byVftable, seenInstances, countPerClass, output, ref graphBytesUsed);
                                    }
                                    if (output.Count >= MaxRawInstancesScan) return;
                                }
                            }
                        }
                    }
                }
                if (output.Count >= MaxRawInstancesScan) return;
            }
        }
    }

    static bool ShouldWalkComponentGraph(string className)
    {
        string low = className.ToLowerInvariant();
        return low.Contains("player", StringComparison.Ordinal)
            || low.Contains("hero", StringComparison.Ordinal)
            || low.Contains("character", StringComparison.Ordinal)
            || low.Contains("avatar", StringComparison.Ordinal)
            || low.Contains("protagonist", StringComparison.Ordinal)
            || low.Contains("inventory", StringComparison.Ordinal)
            || low.Contains("gamestate", StringComparison.Ordinal)
            || low.Contains("world", StringComparison.Ordinal)
            || low.Contains("session", StringComparison.Ordinal);
    }

    static byte[]? ReadBestEffortPrefix(IMemorySource source, ulong addr, int preferredSize, int fallbackSize, int minSize, ref long budgetUsed)
    {
        int[] sizes = [preferredSize, fallbackSize, minSize];
        foreach (int sz in sizes)
        {
            if (sz <= 0 || budgetUsed + sz > MaxRootGraphBytes) continue;
            var buf = new byte[sz];
            if (source.Read(addr, buf, sz))
            {
                budgetUsed += sz;
                return buf;
            }
        }
        return null;
    }

    /// <summary>
    /// Generic bounded component-graph walk from a live static-rooted Player/Entity/Manager object.
    /// Follows direct component pointers (root -> component) and 1-level container/component-table buffers
    /// (root -> InventoryContainer / ComponentTable -> HealthModule / StaminaModule / InventoryMoney),
    /// locating the active player's owned runtime components in milliseconds without full heap scanning.
    /// </summary>
    static void WalkRootComponentGraph(
        IMemorySource source,
        ulong rootAddr,
        int ptrSize,
        ulong addrLimit,
        IReadOnlyList<PeLayout> allLayouts,
        Dictionary<ulong, NativeRttiClassInfo> byVftable,
        HashSet<ulong> seenInstances,
        Dictionary<ulong, int> countPerClass,
        List<NativeRttiInstance> output,
        ref long graphBytesUsed)
    {
        if (graphBytesUsed >= MaxRootGraphBytes || !source.IsAlive) return;
        byte[]? rootBuf = ReadBestEffortPrefix(source, rootAddr, 0x4000, 0x1000, 0x200, ref graphBytesUsed);
        if (rootBuf is null) return;

        var ptrBuf = new byte[8];
        var visitedPtrs = new HashSet<ulong> { rootAddr };
        int tablesInspected = 0;
        const int maxTablesPerRoot = 96;

        for (int off = ptrSize; off <= rootBuf.Length - ptrSize && graphBytesUsed < MaxRootGraphBytes && output.Count < MaxRawInstancesScan; off += ptrSize)
        {
            ulong childPtr = ptrSize == 4
                ? BinaryPrimitives.ReadUInt32LittleEndian(rootBuf.AsSpan(off, 4))
                : BinaryPrimitives.ReadUInt64LittleEndian(rootBuf.AsSpan(off, 8));
            if (childPtr < 0x10000 || childPtr >= addrLimit || (childPtr % (ulong)ptrSize) != 0) continue;
            if (!visitedPtrs.Add(childPtr)) continue;

            if (!source.Read(childPtr, ptrBuf, ptrSize)) continue;
            graphBytesUsed += ptrSize;
            ulong childVptr = ptrSize == 4
                ? BinaryPrimitives.ReadUInt32LittleEndian(ptrBuf.AsSpan(0, 4))
                : BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf.AsSpan(0, 8));

            bool childIsKnownRtti = byVftable.TryGetValue(childVptr, out var childCls);
            if (childIsKnownRtti)
            {
                TryCollectInstance(source, childCls!, childPtr, "root_component", seenInstances, countPerClass, output, isRootOwned: true);
            }

            // Inspect either matched container objects (e.g. InventoryContainer -> InventoryMoney) OR
            // raw heap pointer tables / std::vector<Component*> / component hash tables (e.g. Player -> module table -> HealthModule/StaminaModule)
            bool childHasModuleVtable = IsPointerInsideModuleReadOnlyData(childVptr, allLayouts);
            bool shouldScanChildren = childIsKnownRtti
                ? ShouldWalkComponentGraph(childCls!.ClassName)
                : (!childHasModuleVtable && tablesInspected < maxTablesPerRoot);
            if (!shouldScanChildren || graphBytesUsed >= MaxRootGraphBytes) continue;

            tablesInspected++;
            int prefSize = childIsKnownRtti ? 0x400 : 0x2000;
            byte[]? subBuf = ReadBestEffortPrefix(source, childPtr, prefSize, 0x400, 0x80, ref graphBytesUsed);
            if (subBuf is null) continue;

            // For non-RTTI heap buffers, quickly verify that early slots actually contain pointers into module vtables
            // so we do not spend reads scanning vertex/audio/texture arrays.
            if (!childIsKnownRtti)
            {
                bool looksLikePointerTable = false;
                int checkedNonZero = 0;
                for (int probeOff = 0; probeOff <= subBuf.Length - ptrSize && checkedNonZero < 32; probeOff += ptrSize)
                {
                    ulong cand = ptrSize == 4
                        ? BinaryPrimitives.ReadUInt32LittleEndian(subBuf.AsSpan(probeOff, 4))
                        : BinaryPrimitives.ReadUInt64LittleEndian(subBuf.AsSpan(probeOff, 8));
                    if (cand < 0x10000 || cand >= addrLimit || (cand % (ulong)ptrSize) != 0) continue;
                    checkedNonZero++;
                    if (source.Read(cand, ptrBuf, ptrSize))
                    {
                        graphBytesUsed += ptrSize;
                        ulong cv = ptrSize == 4
                            ? BinaryPrimitives.ReadUInt32LittleEndian(ptrBuf.AsSpan(0, 4))
                            : BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf.AsSpan(0, 8));
                        if (byVftable.ContainsKey(cv) || IsPointerInsideModuleReadOnlyData(cv, allLayouts))
                        {
                            looksLikePointerTable = true;
                            break;
                        }
                    }
                }
                if (!looksLikePointerTable) continue;
            }

            int startSubOff = childIsKnownRtti ? ptrSize : 0;
            for (int subOff = startSubOff; subOff <= subBuf.Length - ptrSize && graphBytesUsed < MaxRootGraphBytes && output.Count < MaxRawInstancesScan; subOff += ptrSize)
            {
                ulong grandPtr = ptrSize == 4
                    ? BinaryPrimitives.ReadUInt32LittleEndian(subBuf.AsSpan(subOff, 4))
                    : BinaryPrimitives.ReadUInt64LittleEndian(subBuf.AsSpan(subOff, 8));
                if (grandPtr < 0x10000 || grandPtr >= addrLimit || (grandPtr % (ulong)ptrSize) != 0) continue;
                if (!visitedPtrs.Add(grandPtr)) continue;
                if (!source.Read(grandPtr, ptrBuf, ptrSize)) continue;
                graphBytesUsed += ptrSize;
                ulong grandVptr = ptrSize == 4
                    ? BinaryPrimitives.ReadUInt32LittleEndian(ptrBuf.AsSpan(0, 4))
                    : BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf.AsSpan(0, 8));
                if (byVftable.TryGetValue(grandVptr, out var grandCls))
                {
                    TryCollectInstance(source, grandCls, grandPtr, childIsKnownRtti ? "root_component" : "root_table_component",
                        seenInstances, countPerClass, output, isRootOwned: true);
                }
            }
        }
    }

    static void ScanHeapForInstances(
        IMemorySource source,
        int ptrSize,
        Dictionary<ulong, NativeRttiClassInfo> byVftable,
        HashSet<ulong> seenInstances,
        Dictionary<ulong, int> countPerClass,
        List<NativeRttiInstance> output,
        long maxBytes,
        long maxMillis = MaxHeapScanMillis)
    {
        if (byVftable.Count == 0) return;
        ulong minVtable = ulong.MaxValue, maxVtable = 0;
        foreach (ulong vt in byVftable.Keys)
        {
            if (vt < minVtable) minVtable = vt;
            if (vt > maxVtable) maxVtable = vt;
        }
        ulong vtableSpan = maxVtable - minVtable;

        // Prioritize small-to-medium C++ object allocator arenas (64 KiB..4 MiB, then 16 KiB..64 KiB, then 4..16 MiB)
        // in ascending size order so typical gameplay component pools (112 KB..1 MB) are scanned before multi-megabyte buffers.
        var orderedRegions = source.Regions()
            .OrderBy(r => r.Length is >= 65536 and <= 4 * 1024 * 1024 ? 0
                        : r.Length is >= 16384 and < 65536 ? 1
                        : r.Length is > 4 * 1024 * 1024 and <= 16 * 1024 * 1024 ? 2
                        : r.Length is > 16 * 1024 * 1024 and <= 64 * 1024 * 1024 ? 3 : 4)
            .ThenBy(r => r.Length);

        var buffer = new byte[HeapChunkSize];
        var sw = Stopwatch.StartNew();
        long totalRead = 0;
        foreach (var region in orderedRegions)
        {
            if (totalRead >= maxBytes || output.Count >= MaxRawInstancesScan || sw.ElapsedMilliseconds >= maxMillis || !source.IsAlive)
                break;
            ulong cursor = region.Address;
            int remaining = region.Length;
            while (remaining >= ptrSize && totalRead < maxBytes && output.Count < MaxRawInstancesScan && sw.ElapsedMilliseconds < maxMillis)
            {
                int chunk = (int)Math.Min(HeapChunkSize, Math.Min((long)remaining, maxBytes - totalRead));
                chunk -= chunk % ptrSize;
                if (chunk < ptrSize) break;
                totalRead += chunk;

                if (source.Read(cursor, buffer, chunk))
                {
                    if (ptrSize == 8)
                    {
                        var qwords = MemoryMarshal.Cast<byte, ulong>(buffer.AsSpan(0, chunk));
                        for (int idx = 0; idx < qwords.Length; idx++)
                        {
                            ulong vptr = qwords[idx];
                            if (unchecked(vptr - minVtable) > vtableSpan) continue;
                            if (byVftable.TryGetValue(vptr, out var cls))
                            {
                                TryCollectInstance(source, cls, cursor + (ulong)(idx * 8), "heap_vptr",
                                    seenInstances, countPerClass, output);
                                if (output.Count >= MaxRawInstancesScan) return;
                            }
                        }
                    }
                    else
                    {
                        var dwords = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan(0, chunk));
                        for (int idx = 0; idx < dwords.Length; idx++)
                        {
                            ulong vptr = dwords[idx];
                            if (unchecked(vptr - minVtable) > vtableSpan) continue;
                            if (byVftable.TryGetValue(vptr, out var cls))
                            {
                                TryCollectInstance(source, cls, cursor + (ulong)(idx * 4), "heap_vptr",
                                    seenInstances, countPerClass, output);
                                if (output.Count >= MaxRawInstancesScan) return;
                            }
                        }
                    }
                }

                cursor += (ulong)chunk;
                remaining -= chunk;
            }
        }
    }

    static bool[]? BuildPointerHalfMask(IMemorySource source, ulong instanceAddress, int ptrSize, out byte[]? rawBytes)
    {
        rawBytes = null;
        if (ptrSize != 8) return null;
        const int scanBytes = 0x208;
        var rawBuf = new byte[scanBytes];
        int actualLen = scanBytes;
        if (!source.Read(instanceAddress, rawBuf, scanBytes))
        {
            actualLen = 0x80;
            if (!source.Read(instanceAddress, rawBuf, actualLen)) return null;
        }
        rawBytes = actualLen == scanBytes ? rawBuf : rawBuf[..actualLen];

        var masked = new bool[actualLen];
        var probe8 = new byte[8];
        for (int off = 8; off <= actualLen - 8; off += 8)
        {
            ulong q = BinaryPrimitives.ReadUInt64LittleEndian(rawBuf.AsSpan(off, 8));
            if (q == 0) continue;
            ulong candidatePtr = 0;
            if (q >= 0x00000001_00000000UL && q < 0x00008000_00000000UL)
            {
                candidatePtr = q;
            }
            else if ((q >> 48) != 0)
            {
                // Check 48-bit tagged heap pointer (e.g. high-byte type/generation tag + 48-bit user pointer)
                ulong untagged = q & 0x0000FFFFFFFFFFFFUL;
                if (untagged >= 0x00000001_00000000UL && untagged < 0x00008000_00000000UL)
                    candidatePtr = untagged;
            }

            if (candidatePtr != 0 && source.Read(candidatePtr, probe8, 8))
            {
                for (int b = 0; b < 8 && off + b < actualLen; b++)
                    masked[off + b] = true;
            }
        }
        return masked;
    }

    static bool IsMultiInstanceGameplayClass(string className)
    {
        int lastSep = className.LastIndexOf("::", StringComparison.Ordinal);
        string rawLeaf = lastSep >= 0 ? className[(lastSep + 2)..] : className;
        var words = TokenizeClassLeafWords(rawLeaf);
        if (words.Contains("class") || words.Contains("skill") || words.Contains("buff")
            || words.Contains("goal") || words.Contains("data") || words.Contains("def")
            || words.Contains("desc") || words.Contains("config") || words.Contains("preset")
            || words.Contains("template") || words.Contains("factory"))
            return false;
        return words.Contains("hero") || words.Contains("character") || words.Contains("actor")
            || words.Contains("player") || words.Contains("unit") || words.Contains("party")
            || words.Contains("fighter") || words.Contains("soldier");
    }

    static int GetPerClassInstanceCap(string className)
    {
        if (IsInventoryContainerClass(className)) return 32;
        if (IsMultiInstanceGameplayClass(className)) return 8;
        return MaxInstancesPerClass;
    }

    static bool HasLiveInlineInventorySlot(IMemorySource source, byte[]? rawObjBytes, int ptrSize)
    {
        if (ptrSize != 8 || rawObjBytes is not { Length: >= 0x20 }) return false;
        int lim = Math.Min(rawObjBytes.Length - 24, 0x60);
        var slot0 = new byte[0x40];
        for (int off = 8; off <= lim; off += 8)
        {
            ulong beg = BinaryPrimitives.ReadUInt64LittleEndian(rawObjBytes.AsSpan(off, 8));
            ulong end = BinaryPrimitives.ReadUInt64LittleEndian(rawObjBytes.AsSpan(off + 8, 8));
            ulong cap = BinaryPrimitives.ReadUInt64LittleEndian(rawObjBytes.AsSpan(off + 16, 8));
            if (beg < 0x10000 || beg >= 0x00008000_00000000UL || (beg & 7) != 0) continue;
            if (end <= beg || cap < end) continue;
            ulong span = end - beg;
            if (span is < 0x40 or > 0x12000) continue;
            if (!source.Read(beg, slot0, slot0.Length)) continue;
            int amt = BinaryPrimitives.ReadInt32LittleEndian(slot0.AsSpan(0, 4));
            string? tp = TryReadInlineAsciiIdent(slot0, 4, 36);
            if (amt is >= 1 and <= 999_999 && tp != null && tp.Length >= 3 && !IsNoisyInlineInventoryType(tp))
                return true;
        }
        return false;
    }

    static bool HasPopulatedVectorHeader(byte[]? rawObjBytes, int ptrSize)
    {
        if (ptrSize != 8 || rawObjBytes is not { Length: >= 0x20 }) return false;
        int lim = Math.Min(rawObjBytes.Length - 24, 0x60);
        for (int off = 8; off <= lim; off += 8)
        {
            ulong beg = BinaryPrimitives.ReadUInt64LittleEndian(rawObjBytes.AsSpan(off, 8));
            ulong end = BinaryPrimitives.ReadUInt64LittleEndian(rawObjBytes.AsSpan(off + 8, 8));
            ulong cap = BinaryPrimitives.ReadUInt64LittleEndian(rawObjBytes.AsSpan(off + 16, 8));
            if (beg >= 0x10000 && beg < 0x00008000_00000000UL && (beg & 7) == 0
                && end > beg && cap >= end && (end - beg) <= 0x200000UL)
                return true;
        }
        return false;
    }

    static void TryCollectInstance(
        IMemorySource source,
        NativeRttiClassInfo cls,
        ulong instanceAddress,
        string origin,
        HashSet<ulong> seenInstances,
        Dictionary<ulong, int> countPerClass,
        List<NativeRttiInstance> output,
        bool isRootOwned = false)
    {
        if (!seenInstances.Add(instanceAddress)) return;
        int classCap = GetPerClassInstanceCap(cls.ClassName);
        int currentCount = countPerClass.GetValueOrDefault(cls.VftableAddress);
        bool atClassCap = currentCount >= classCap;
        if (!atClassCap && output.Count >= MaxRawInstancesScan) return;

        bool[]? ptrMask = BuildPointerHalfMask(source, instanceAddress, cls.PointerWidthBytes, out byte[]? rawObjBytes);

        // Inspect 4-byte aligned scalar fields right after the vptr (up to 512 bytes), avoiding overlapping Int16 sub-words,
        // masking out verified 64-bit pointer halves, and preferring clean finite gameplay-range scalars.
        var rawSlots = NativeStructureClusterer.InspectNeighborhood(
            source, instanceAddress, cls.PointerWidthBytes == 4 ? NumberKind.Int32 : NumberKind.Int64,
            beforeBytes: 0, afterBytes: 0x200);
        var fields = rawSlots
            .Where(s => s.OffsetBytes >= cls.PointerWidthBytes && s.OffsetBytes <= 0x200
                        && (s.OffsetBytes & 3) == 0
                        && (ptrMask == null || s.OffsetBytes >= ptrMask.Length || !ptrMask[s.OffsetBytes])
                        && s.Kind is NumberKind.Float32 or NumberKind.Int32 or NumberKind.Float64)
            .GroupBy(s => s.OffsetBytes)
            .Select(g => g.OrderBy(s => RankNeighborhoodScalar(s)).First())
            .OrderBy(s => s.OffsetBytes <= 0x80 && RankNeighborhoodScalar(s) <= 1 ? 0 : 1 + RankNeighborhoodScalar(s))
            .ThenBy(s => s.OffsetBytes)
            .Take(24)
            .ToArray();

        bool isInvContainer = IsInventoryContainerClass(cls.ClassName);
        bool hasPopulatedInvVec = isInvContainer && HasPopulatedVectorHeader(rawObjBytes, cls.PointerWidthBytes);
        bool hasLiveInlineInv = hasPopulatedInvVec && HasLiveInlineInventorySlot(source, rawObjBytes, cls.PointerWidthBytes);
        if (fields.Length == 0 && !hasPopulatedInvVec) return;

        string? displayName = null;
        IReadOnlyList<NativeRttiSemanticField> semanticFields = InferSemanticRttiFields(cls.ClassName, fields, isRootOwned, rawObjBytes);

        // For live x64 character/hero/actor/player/unit objects, detect inline display names (e.g. +0x08 "Reynauld")
        // and self-describing equal-stride inline named-stat tables (e.g. damage_low, max_hp, speed_rating, crit_chance).
        if (cls.PointerWidthBytes == 8 && IsMultiInstanceGameplayClass(cls.ClassName))
        {
            displayName = TryExtractInlineCharacterName(rawObjBytes);
            var inlineStats = ExtractInlineNamedStatFields(source, instanceAddress, fields, rawObjBytes, displayName != null);
            if (inlineStats.Count > 0)
            {
                if (semanticFields.Count == 0)
                    semanticFields = inlineStats;
                else
                {
                    var merged = new List<NativeRttiSemanticField>(semanticFields);
                    var seenKeys = new HashSet<string>(semanticFields.Select(s => s.CanonicalKey), StringComparer.OrdinalIgnoreCase);
                    foreach (var st in inlineStats)
                    {
                        if (seenKeys.Add(st.CanonicalKey))
                            merged.Add(st);
                    }
                    semanticFields = merged;
                }
            }
        }

        // For inventory containers, ignore all-zero static prototypes when heap scan already found populated containers
        if (isInvContainer && !hasPopulatedInvVec && fields.All(f => RankNeighborhoodScalar(f) >= 3))
            return;

        var candidate = new NativeRttiInstance(cls, instanceAddress, origin, fields, semanticFields, isRootOwned || hasLiveInlineInv, displayName);

        if (atClassCap)
        {
            // Allow a higher-quality instance (e.g. active named party member, player-root-owned, or live non-zero wallet/health)
            // to supersede a weaker earlier instance of the same class (e.g. blank pool slot or empty stash).
            int weakestIdx = -1;
            int weakestScore = ComputeInstanceQuality(candidate);
            for (int i = 0; i < output.Count; i++)
            {
                if (output[i].ClassInfo.VftableAddress != cls.VftableAddress) continue;
                int qScore = ComputeInstanceQuality(output[i]);
                if (qScore < weakestScore)
                {
                    weakestScore = qScore;
                    weakestIdx = i;
                }
            }
            if (weakestIdx >= 0)
            {
                output[weakestIdx] = candidate;
            }
            return;
        }

        countPerClass[cls.VftableAddress] = currentCount + 1;
        output.Add(candidate);
    }

    static int ComputeInstanceQuality(NativeRttiInstance inst)
    {
        int nonZeroClean = 0;
        foreach (var f in inst.Fields)
        {
            if (RankNeighborhoodScalar(f) <= 1) nonZeroClean++;
        }
        bool hasSemantics = inst.SemanticFields is { Count: > 0 };
        bool hasName = !string.IsNullOrEmpty(inst.InstanceDisplayName);
        int score = (inst.IsRootOwned && (hasSemantics || nonZeroClean > 0 || hasName)) ? 100 : 0;
        if (hasName) score += 70;
        // Strongly prioritize active spawned characters (with live header transform/HUD scalars) over unspawned pool/recruit slots!
        if (hasName && nonZeroClean >= 3) score += 60;
        if (hasSemantics)
        {
            score += 40 + Math.Min(45, inst.SemanticFields!.Count * 15);
            if (inst.SemanticFields.Any(sf => Math.Abs(sf.NumericValue) > 0.001))
                score += 40;
            if (inst.SemanticFields.Any(sf => sf.NumericValue >= 10.0))
                score += 10;
            if (inst.SemanticFields.Any(sf => string.Equals(sf.CanonicalKey, "Money", StringComparison.OrdinalIgnoreCase) && sf.NumericValue >= 100.0))
                score += 25;
        }
        score += Math.Min(20, nonZeroClean * 3);
        return score;
    }

    internal static IReadOnlyList<NativeRttiSemanticField> InferSemanticRttiFields(
        string className,
        IReadOnlyList<NativeNeighborSlot> fields,
        bool isRootOwned,
        byte[]? rawObjectBytes = null)
    {
        if (fields.Count == 0 || string.IsNullOrWhiteSpace(className)) return [];
        int lastSep = className.LastIndexOf("::", StringComparison.Ordinal);
        string rawLeaf = lastSep >= 0 ? className[(lastSep + 2)..] : className;
        string leaf = rawLeaf.ToLowerInvariant();
        var words = TokenizeClassLeafWords(rawLeaf);

        // Only infer semantic fields on concrete single-domain component/state classes (never managers/systems/factories/UI/presets/anim controllers).
        if (leaf.Contains("manager", StringComparison.Ordinal)
            || leaf.EndsWith("system", StringComparison.Ordinal)
            || words.Contains("system")
            || words.Contains("processor")
            || words.Contains("dispatcher")
            || words.Contains("registry")
            || words.Contains("factory")
            || words.Contains("serializer")
            || leaf.Contains("preset", StringComparison.Ordinal)
            || leaf.Contains("config", StringComparison.Ordinal)
            || leaf.Contains("desc", StringComparison.Ordinal)
            || leaf.Contains("def", StringComparison.Ordinal)
            || leaf.Contains("bar", StringComparison.Ordinal)
            || leaf.Contains("hud", StringComparison.Ordinal)
            || leaf.Contains("gui", StringComparison.Ordinal)
            || leaf.Contains("widget", StringComparison.Ordinal)
            || leaf.Contains("tooltip", StringComparison.Ordinal)
            || leaf.Contains("threshold", StringComparison.Ordinal)
            || leaf.Contains("cooldown", StringComparison.Ordinal)
            || words.Contains("query")
            || words.Contains("interest")
            || words.Contains("buff")
            || words.Contains("log")
            || words.Contains("logitem")
            || words.Contains("logdata")
            || words.Contains("drag")
            || words.Contains("dragobject")
            || words.Contains("dragdata")
            || words.Contains("slotinterface")
            || words.Contains("interface")
            || words.Contains("achievement")
            || words.Contains("sideeffect")
            || words.Contains("requirement")
            || words.Contains("entry")
            || words.Contains("entries")
            || words.Contains("interaction")
            || words.Contains("goal")
            || words.Contains("building")
            || words.Contains("store")
            || words.Contains("district")
            || words.Contains("activity")
            || words.Contains("preview")
            || words.Contains("animation")
            || words.Contains("storage")
            || words.Contains("lobby")
            || (leaf.Contains("controller", StringComparison.Ordinal)
                && !words.Contains("health")
                && !words.Contains("stamina")
                && !words.Contains("money")
                && !words.Contains("wallet")
                && !words.Contains("currency")))
            return [];

        var parsed = new List<(NativeNeighborSlot Slot, double Val)>();
        foreach (var f in fields)
        {
            if (double.TryParse(f.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) && double.IsFinite(dv))
                parsed.Add((f, dv));
        }
        if (parsed.Count == 0) return [];
        parsed.Sort((a, b) => a.Slot.OffsetBytes.CompareTo(b.Slot.OffsetBytes));

        int baseRank = isRootOwned ? 11 : 9;
        var results = new List<NativeRttiSemanticField>();

        static void TryAddFloatPairOrSingle(
            List<(NativeNeighborSlot Slot, double Val)> items,
            byte[]? objBytes,
            string curKey,
            string maxKey,
            double minVal,
            double maxVal,
            int rank,
            List<NativeRttiSemanticField> dst)
        {
            var floats = items
                .Where(x => x.Slot.Kind == NumberKind.Float32 && x.Val >= minVal && x.Val <= maxVal)
                .ToList();
            if (floats.Count == 0)
            {
                floats = items
                    .Where(x => x.Slot.Kind == NumberKind.Int32 && x.Val >= Math.Max(1.0, minVal) && x.Val <= maxVal)
                    .ToList();
            }
            if (floats.Count == 0) return;

            static bool LooksLikeStdStringSsoCap(double cur, double cap)
            {
                long ci = (long)Math.Round(cur);
                long mi = (long)Math.Round(cap);
                if (Math.Abs(cur - ci) > 1e-6 || Math.Abs(cap - mi) > 1e-6) return false;
                bool isSsoBucket = mi == 15 || mi == 192 || (mi >= 31 && mi <= 1023 && (mi + 1) % 16 == 0);
                return isSsoBucket && ci >= 1 && ci <= mi;
            }

            // Priority 1: Repeated wrapped-stat slots sharing an identical non-zero 4-byte header tag right before the value
            // (e.g. `struct BoundedStat { uint32 flags; float val; float delta; ... } cur, max;` at stride 0x10/0x18/0x20).
            // Prevents mistaking a transient buffer right after `cur.val` (+4) for `MaxHealth`!
            if (objBytes is { Length: >= 0x20 })
            {
                for (int i = 0; i < floats.Count; i++)
                {
                    var a = floats[i];
                    if (a.Slot.OffsetBytes < 12 || a.Slot.OffsetBytes > objBytes.Length) continue;
                    uint tagA = BinaryPrimitives.ReadUInt32LittleEndian(objBytes.AsSpan(a.Slot.OffsetBytes - 4, 4));
                    if (tagA == 0 || tagA == 0xFFFFFFFFU) continue;
                    float tagAF = BitConverter.Int32BitsToSingle((int)tagA);
                    if (float.IsFinite(tagAF) && Math.Abs(tagAF) is >= 0.01f and <= 100_000f) continue;

                    for (int j = i + 1; j < floats.Count; j++)
                    {
                        var b = floats[j];
                        int gap = b.Slot.OffsetBytes - a.Slot.OffsetBytes;
                        if (gap is not (0x10 or 0x18 or 0x20)) continue;
                        if (b.Slot.OffsetBytes > objBytes.Length) continue;
                        if (b.Val < a.Val * 0.99 || b.Val > a.Val * 50.0) continue;
                        if (a.Val is >= 0.98 and <= 1.02 && b.Val is >= 0.98 and <= 1.02) continue;
                        uint tagB = BinaryPrimitives.ReadUInt32LittleEndian(objBytes.AsSpan(b.Slot.OffsetBytes - 4, 4));
                        if (tagB == tagA)
                        {
                            dst.Add(new NativeRttiSemanticField(curKey, a.Slot.RelativeOffset, a.Slot.Address, a.Slot.Kind, a.Val, rank + 1));
                            dst.Add(new NativeRttiSemanticField(maxKey, b.Slot.RelativeOffset, b.Slot.Address, b.Slot.Kind, b.Val, rank));
                            return;
                        }
                    }
                }
            }

            // Priority 2: Standard adjacent C++ scalar pair (`float cur; float max;` within 4..16 bytes)
            for (int i = 0; i < floats.Count; i++)
            {
                var a = floats[i];
                for (int j = i + 1; j < floats.Count; j++)
                {
                    var b = floats[j];
                    int gap = b.Slot.OffsetBytes - a.Slot.OffsetBytes;
                    if (gap is >= 4 and <= 16 && b.Val >= a.Val * 0.99 && b.Val <= a.Val * 50.0)
                    {
                        bool looksLikeUnitScale = a.Val is >= 0.98 and <= 1.02 && b.Val is >= 0.98 and <= 1.02;
                        if (looksLikeUnitScale) continue;
                        if (a.Slot.Kind == NumberKind.Int32 && b.Slot.Kind == NumberKind.Int32 && LooksLikeStdStringSsoCap(a.Val, b.Val))
                            continue;
                        dst.Add(new NativeRttiSemanticField(curKey, a.Slot.RelativeOffset, a.Slot.Address, a.Slot.Kind, a.Val, rank + 1));
                        dst.Add(new NativeRttiSemanticField(maxKey, b.Slot.RelativeOffset, b.Slot.Address, b.Slot.Kind, b.Val, rank));
                        return;
                    }
                }
            }

            var firstNonUnit = floats.FirstOrDefault(x =>
            {
                if (x.Val is >= 0.98 and <= 1.02) return false;
                if (x.Slot.Kind == NumberKind.Int32
                    && floats.Any(y => y.Slot.OffsetBytes - x.Slot.OffsetBytes is >= 4 and <= 16
                        && LooksLikeStdStringSsoCap(x.Val, y.Val)))
                    return false;
                if (x.Slot.Kind == NumberKind.Int32
                    && floats.Any(y => x.Slot.OffsetBytes - y.Slot.OffsetBytes is >= 4 and <= 16
                        && LooksLikeStdStringSsoCap(y.Val, x.Val)))
                    return false;
                return true;
            });
            if (firstNonUnit.Slot is not null)
                dst.Add(new NativeRttiSemanticField(curKey, firstNonUnit.Slot.RelativeOffset, firstNonUnit.Slot.Address, firstNonUnit.Slot.Kind, firstNonUnit.Val, rank));
        }

        if (words.Contains("health") || words.Contains("hitpoint") || words.Contains("hitpoints"))
        {
            TryAddFloatPairOrSingle(parsed, rawObjectBytes, "Health", "MaxHealth", 1.0, 100_000.0, baseRank, results);
        }
        else if (words.Contains("stamina") || words.Contains("endurance") || words.Contains("vigor"))
        {
            TryAddFloatPairOrSingle(parsed, rawObjectBytes, "Stamina", "MaxStamina", 0.5, 10_000.0, baseRank, results);
        }
        else if (words.Contains("money") || words.Contains("wallet")
                 || words.Contains("currency") || words.Contains("gold")
                 || words.Contains("cash") || words.Contains("coin") || words.Contains("coins"))
        {
            static bool IsPlausibleMoneyValue(double v, bool rootOwned)
            {
                if (v < 1 || v > 500_000_000) return false;
                if (!rootOwned && v > 10_000_000 && ((long)Math.Round(v) % 100L) != 0) return false;
                if (v > 50_000_000 && ((long)Math.Round(v) % 100L) != 0) return false;
                return true;
            }
            var ints = parsed.Where(x => x.Slot.Kind == NumberKind.Int32 && IsPlausibleMoneyValue(x.Val, isRootOwned) && x.Slot.OffsetBytes <= 0xC0).ToList();
            var pick = ints.Where(x => x.Val >= 10).OrderByDescending(x => x.Val).FirstOrDefault();
            if (pick.Slot is null && ints.Count > 0) pick = ints.OrderByDescending(x => x.Val).First();
            if (pick.Slot is null)
            {
                var flts = parsed.Where(x => x.Slot.Kind == NumberKind.Float32 && IsPlausibleMoneyValue(x.Val, isRootOwned) && x.Slot.OffsetBytes <= 0xC0).ToList();
                if (flts.Count > 0) pick = flts.OrderByDescending(x => x.Val).First();
            }
            if (pick.Slot is not null)
            {
                results.Add(new NativeRttiSemanticField("Money", pick.Slot.RelativeOffset, pick.Slot.Address, pick.Slot.Kind, pick.Val, baseRank + 1));
            }
        }
        else if (words.Contains("mana"))
        {
            TryAddFloatPairOrSingle(parsed, rawObjectBytes, "Mana", "MaxMana", 0.5, 100_000.0, baseRank, results);
        }
        else if (words.Contains("shield"))
        {
            TryAddFloatPairOrSingle(parsed, rawObjectBytes, "Shield", "MaxShield", 0.5, 100_000.0, baseRank, results);
        }
        else if (words.Contains("armor") || words.Contains("armour"))
        {
            TryAddFloatPairOrSingle(parsed, rawObjectBytes, "Armor", "MaxArmor", 0.5, 100_000.0, baseRank, results);
        }
        else if (words.Contains("fury") || words.Contains("rage"))
        {
            TryAddFloatPairOrSingle(parsed, rawObjectBytes, "Fury", "MaxFury", 0.5, 10_000.0, baseRank, results);
        }
        else if (words.Contains("oxygen"))
        {
            TryAddFloatPairOrSingle(parsed, rawObjectBytes, "Oxygen", "MaxOxygen", 0.5, 10_000.0, baseRank, results);
        }
        else if (words.Contains("hunger"))
        {
            TryAddFloatPairOrSingle(parsed, rawObjectBytes, "Hunger", "MaxHunger", 0.5, 10_000.0, baseRank, results);
        }
        else if (words.Contains("infection") || words.Contains("immunity") || words.Contains("toxicity") || words.Contains("radiation"))
        {
            TryAddFloatPairOrSingle(parsed, rawObjectBytes, "Immunity", "MaxImmunity", 1.0, 100_000.0, baseRank, results);
        }

        return results;
    }

    static bool IsInventoryContainerClass(string className)
    {
        string fullLow = className.ToLowerInvariant();
        if (fullLow.Contains("drag", StringComparison.Ordinal) || fullLow.Contains("slotinterface", StringComparison.Ordinal)
            || fullLow.Contains("logitem", StringComparison.Ordinal) || fullLow.Contains("logdata", StringComparison.Ordinal)
            || fullLow.Contains("query", StringComparison.Ordinal) || fullLow.Contains("interaction", StringComparison.Ordinal)
            || fullLow.Contains("gui", StringComparison.Ordinal) || fullLow.Contains("hud", StringComparison.Ordinal)
            || fullLow.Contains("widget", StringComparison.Ordinal) || fullLow.Contains("desc", StringComparison.Ordinal)
            || fullLow.Contains("def", StringComparison.Ordinal) || fullLow.Contains("config", StringComparison.Ordinal))
            return false;

        int lastSep = className.LastIndexOf("::", StringComparison.Ordinal);
        string rawLeaf = lastSep >= 0 ? className[(lastSep + 2)..] : className;
        var words = TokenizeClassLeafWords(rawLeaf);
        if (words.Contains("money") || words.Contains("wallet") || words.Contains("currency")
            || words.Contains("manager") || words.Contains("container") || words.Contains("module")
            || words.Contains("interface") || words.Contains("buff"))
            return false;
        if (words.Contains("inventory") || words.Contains("ammo") || words.Contains("items")
            || words.Contains("bag") || words.Contains("backpack") || words.Contains("token")
            || words.Contains("consumable") || words.Contains("consumables") || words.Contains("craft")
            || words.Contains("stash") || words.Contains("pouch") || words.Contains("satchel"))
            return true;
        if (words.Contains("system") && lastSep >= 0)
        {
            string nsLow = className[..lastSep].ToLowerInvariant();
            return nsLow.Contains("inventory", StringComparison.Ordinal)
                || nsLow.Contains("bag", StringComparison.Ordinal)
                || nsLow.Contains("backpack", StringComparison.Ordinal)
                || nsLow.Contains("stash", StringComparison.Ordinal);
        }
        return false;
    }

    static string? TryReadCleanItemIdentifier(IMemorySource source, ulong rawWord, ref long budget)
    {
        ulong ptr = rawWord & 0x0000FFFFFFFFFFFFUL;
        if (ptr < 0x10000 || ptr >= 0x00008000_00000000UL) return null;
        var buf = new byte[80];
        if (!source.Read(ptr, buf, buf.Length)) return null;
        budget += buf.Length;
        int nul = Array.IndexOf(buf, (byte)0);
        if (nul is < 3 or > 76) return null;
        int letters = 0;
        for (int i = 0; i < nul; i++)
        {
            byte b = buf[i];
            bool ok = (b >= (byte)'A' && b <= (byte)'Z')
                      || (b >= (byte)'a' && b <= (byte)'z')
                      || (b >= (byte)'0' && b <= (byte)'9')
                      || b == (byte)'_' || b == (byte)'-' || b == (byte)'.' || b == (byte)' ';
            if (!ok) return null;
            if ((b >= (byte)'A' && b <= (byte)'Z') || (b >= (byte)'a' && b <= (byte)'z')) letters++;
        }
        if (letters < 3) return null;
        string s = Encoding.ASCII.GetString(buf, 0, nul).Trim();
        if (s.Length < 3 || !char.IsAsciiLetter(s[0])) return null;
        // Reject raw file paths or class mangled names
        if (s.Contains(".dll", StringComparison.OrdinalIgnoreCase) || s.Contains(".exe", StringComparison.OrdinalIgnoreCase))
            return null;
        return s;
    }

    /// <summary>
    /// 100% cross-game generic C++ inventory pointer-vector expander.
    /// Dynamically locates `{ptr/taggedPtr, count, cap}` or `std::vector<Item*>` `{begin, end, cap}` inside
    /// root-owned Inventory/Ammo/Items/Bag/Token RTTI components, calibrates item name (direct or 1-hop ItemDef->name)
    /// and stack-count Int32 offsets by cross-item consensus (zero hardcoded offsets), and guards every item with its vftable.
    /// </summary>
    static IReadOnlyList<NativeInventoryItemScalar> CollectInventoryContainerItems(
        IMemorySource source,
        IReadOnlyList<PeLayout> layouts,
        List<NativeRttiInstance> instances)
    {
        var containers = instances
            .Where(i => IsInventoryContainerClass(i.ClassInfo.ClassName))
            .OrderByDescending(i => i.IsRootOwned)
            .ThenByDescending(i => i.ClassInfo.RelevanceScore)
            .Take(32)
            .ToArray();
        if (containers.Length == 0) return [];

        const long maxInventoryBudget = 3L * 1024 * 1024;
        long budget = 0;
        var seenArrays = new HashSet<ulong>();
        var seenItems = new HashSet<ulong>();
        var collected = new List<NativeInventoryItemScalar>();

        var hdrBuf = new byte[0xC0];
        foreach (var cont in containers)
        {
            if (budget >= maxInventoryBudget || collected.Count >= 128 || !source.IsAlive) break;
            if (!source.Read(cont.InstanceAddress, hdrBuf, hdrBuf.Length)) continue;
            budget += hdrBuf.Length;

            // Locate candidate dynamic pointer-array OR value-type inline-slot vector descriptors inside the container header
            for (int off = 8; off <= hdrBuf.Length - 16 && budget < maxInventoryBudget; off += 8)
            {
                ulong arrPtr = 0;
                int count = 0;

                // Layout A: {ptr (or 48-bit tagged ptr), int32 count, int32 cap}
                ulong rawA = BinaryPrimitives.ReadUInt64LittleEndian(hdrBuf.AsSpan(off, 8));
                ulong ptrA = rawA & 0x0000FFFFFFFFFFFFUL;
                int cntA = BinaryPrimitives.ReadInt32LittleEndian(hdrBuf.AsSpan(off + 8, 4));
                int capA = BinaryPrimitives.ReadInt32LittleEndian(hdrBuf.AsSpan(off + 12, 4));
                if (ptrA >= 0x10000 && ptrA < 0x00008000_00000000UL && (ptrA & 7) == 0
                    && cntA is >= 1 and <= 256 && capA >= cntA && capA <= 4096)
                {
                    arrPtr = ptrA;
                    count = cntA;
                }
                else if (off <= hdrBuf.Length - 24)
                {
                    // Layout B: std::vector<Item*> {begin, end, cap}
                    ulong beg = rawA;
                    ulong end = BinaryPrimitives.ReadUInt64LittleEndian(hdrBuf.AsSpan(off + 8, 8));
                    ulong cap = BinaryPrimitives.ReadUInt64LittleEndian(hdrBuf.AsSpan(off + 16, 8));
                    if (beg >= 0x10000 && beg < 0x00008000_00000000UL && (beg & 7) == 0
                        && end > beg && cap >= end)
                    {
                        ulong spanBytes = end - beg;
                        if ((spanBytes & 7) == 0 && spanBytes / 8 is >= 1 and <= 256 && (cap - beg) / 8 <= 4096)
                        {
                            arrPtr = beg;
                            count = (int)(spanBytes / 8);
                        }
                        // Layout C: std::vector<InlineNamedSlot> {begin, end, cap} where each contiguous struct slot
                        // starts with { int32 amount; char type[N]; ... } (e.g. 16 slots x 1448 B = 23168 B).
                        if (arrPtr == 0 && spanBytes is >= 0x40 and <= 0x12000 && seenArrays.Add(beg))
                        {
                            TryCollectInlineValueInventoryVector(source, cont, beg, (int)spanBytes, seenItems, collected, ref budget, maxInventoryBudget);
                            continue;
                        }
                    }
                }

                if (arrPtr == 0 || !seenArrays.Add(arrPtr)) continue;

                int readCount = Math.Min(count, 64);
                var ptrArrBuf = new byte[readCount * 8];
                if (!source.Read(arrPtr, ptrArrBuf, ptrArrBuf.Length)) continue;
                budget += ptrArrBuf.Length;

                // Read item bodies for valid vtable-backed item objects
                var sampled = new List<(ulong Addr, ulong Vft, byte[] Body)>();
                int probeLimit = Math.Min(readCount, 64);
                for (int idx = 0; idx < probeLimit && budget < maxInventoryBudget; idx++)
                {
                    ulong itemPtr = BinaryPrimitives.ReadUInt64LittleEndian(ptrArrBuf.AsSpan(idx * 8, 8)) & 0x0000FFFFFFFFFFFFUL;
                    if (itemPtr < 0x10000 || itemPtr >= 0x00008000_00000000UL || (itemPtr & 7) != 0) continue;
                    var itemBuf = new byte[0xA0];
                    if (!source.Read(itemPtr, itemBuf, itemBuf.Length)) continue;
                    budget += itemBuf.Length;
                    ulong itemVft = BinaryPrimitives.ReadUInt64LittleEndian(itemBuf.AsSpan(0, 8));
                    if (!IsPointerInsideModuleReadOnlyData(itemVft, layouts)) continue;
                    sampled.Add((itemPtr, itemVft, itemBuf));
                }

                if (sampled.Count == 0) continue;

                // 1. Dynamically calibrate Item Name offset (direct char* OR 1-hop ItemDef* -> char*) across first <= 12 items
                int calN = Math.Min(sampled.Count, 12);
                int bestNameOff = -1, bestDefOff = -1, bestNameHits = 0;
                for (int no = 8; no <= 0x90 && budget < maxInventoryBudget; no += 8)
                {
                    int directHits = 0;
                    var defSubHits = new Dictionary<int, int>();
                    var defBuf = new byte[0x40];
                    for (int s = 0; s < calN; s++)
                    {
                        ulong w = BinaryPrimitives.ReadUInt64LittleEndian(sampled[s].Body.AsSpan(no, 8));
                        if (TryReadCleanItemIdentifier(source, w, ref budget) is not null)
                        {
                            directHits++;
                            continue;
                        }
                        ulong defPtr = w & 0x0000FFFFFFFFFFFFUL;
                        if (defPtr >= 0x10000 && defPtr < 0x00008000_00000000UL && (defPtr & 7) == 0 && source.Read(defPtr, defBuf, defBuf.Length))
                        {
                            budget += defBuf.Length;
                            for (int dso = 0; dso <= 0x38; dso += 8)
                            {
                                ulong dw = BinaryPrimitives.ReadUInt64LittleEndian(defBuf.AsSpan(dso, 8));
                                if (TryReadCleanItemIdentifier(source, dw, ref budget) is not null)
                                {
                                    defSubHits[dso] = defSubHits.GetValueOrDefault(dso) + 1;
                                    break;
                                }
                            }
                        }
                    }

                    if (directHits > bestNameHits)
                    {
                        bestNameHits = directHits;
                        bestNameOff = no;
                        bestDefOff = -1;
                    }
                    foreach (var (dso, cntH) in defSubHits)
                    {
                        if (cntH > bestNameHits)
                        {
                            bestNameHits = cntH;
                            bestNameOff = no;
                            bestDefOff = dso;
                        }
                    }
                }

                int minNameHits = Math.Max(1, (calN * 3) / 5);
                if (bestNameOff < 0 || bestNameHits < minNameHits) continue;

                // 2. Dynamically calibrate Quantity (Int32) offset across sampled items (pointer-masked, preferring varying counts!)
                var ptrProbe = new byte[8];
                int bestQtyOff = -1;
                int bestQtyScore = int.MinValue;
                for (int qo = 8; qo <= 0x90; qo += 4)
                {
                    if (qo == bestNameOff || qo == bestNameOff + 4) continue;
                    int valid = 0;
                    int ptrCollisions = 0;
                    var distinctVals = new HashSet<int>();
                    for (int s = 0; s < calN; s++)
                    {
                        int qAligned = qo & ~7;
                        ulong qw = BinaryPrimitives.ReadUInt64LittleEndian(sampled[s].Body.AsSpan(qAligned, 8));
                        ulong untagged = qw & 0x0000FFFFFFFFFFFFUL;
                        if (untagged >= 0x00000001_00000000UL && untagged < 0x00008000_00000000UL && source.Read(untagged, ptrProbe, 8))
                        {
                            ptrCollisions++;
                            continue;
                        }
                        int v = BinaryPrimitives.ReadInt32LittleEndian(sampled[s].Body.AsSpan(qo, 4));
                        if (v is >= 1 and <= 999_999)
                        {
                            valid++;
                            distinctVals.Add(v);
                        }
                    }
                    if (ptrCollisions > 0) continue;
                    int minQtyHits = Math.Max(1, (calN * 4) / 5);
                    if (valid < minQtyHits) continue;
                    // Strongly prefer slots where item quantities actually vary across the inventory (e.g. 266, 340, 295, 117)
                    // over constant 1/flag/version fields!
                    bool varies = distinctVals.Count >= 2;
                    bool hasMultiStack = distinctVals.Any(v => v >= 2);
                    int qScore = (varies ? 2000 : 0) + (hasMultiStack ? 500 : 0) + valid * 20 - qo;
                    if (qScore > bestQtyScore)
                    {
                        bestQtyScore = qScore;
                        bestQtyOff = qo;
                    }
                }

                if (bestQtyOff < 0) continue;

                // 3. Harvest all verified vtable-guarded items in this container
                var defReadBuf = new byte[0x40];
                foreach (var item in sampled)
                {
                    if (collected.Count >= 128) break;
                    if (!seenItems.Add(item.Addr)) continue;
                    string? itemId = null;
                    ulong nw = BinaryPrimitives.ReadUInt64LittleEndian(item.Body.AsSpan(bestNameOff, 8));
                    if (bestDefOff < 0)
                    {
                        itemId = TryReadCleanItemIdentifier(source, nw, ref budget);
                    }
                    else
                    {
                        ulong defPtr = nw & 0x0000FFFFFFFFFFFFUL;
                        if (defPtr >= 0x10000 && defPtr < 0x00008000_00000000UL && source.Read(defPtr, defReadBuf, defReadBuf.Length))
                        {
                            budget += defReadBuf.Length;
                            ulong dw = BinaryPrimitives.ReadUInt64LittleEndian(defReadBuf.AsSpan(bestDefOff, 8));
                            itemId = TryReadCleanItemIdentifier(source, dw, ref budget);
                        }
                    }
                    if (string.IsNullOrWhiteSpace(itemId)) continue;
                    int qty = BinaryPrimitives.ReadInt32LittleEndian(item.Body.AsSpan(bestQtyOff, 4));
                    if (qty is < 0 or > 999_999) continue;

                    int pScore = ScoreInventoryItemPriority(cont.ClassInfo.ClassName, itemId, qty);
                    collected.Add(new NativeInventoryItemScalar(
                        cont.ClassInfo.ClassName,
                        itemId,
                        item.Addr,
                        item.Vft,
                        item.Addr + (ulong)bestQtyOff,
                        qty,
                        8,
                        pScore));
                }
            }
        }

        return collected
            .OrderByDescending(i => i.PriorityScore)
            .ThenByDescending(i => i.Quantity)
            .ThenBy(i => i.ItemId, StringComparer.OrdinalIgnoreCase)
            .Take(128)
            .ToArray();
    }

    static int ScoreInventoryItemPriority(string containerClass, string itemId, int quantity)
    {
        string low = itemId.ToLowerInvariant();
        string cLow = containerClass.ToLowerInvariant();
        int score = 20;
        if (cLow.Contains("ammo", StringComparison.Ordinal) || low.Contains("bullet", StringComparison.Ordinal)
            || low.Contains("ammo", StringComparison.Ordinal) || low.Contains("arrow", StringComparison.Ordinal)
            || low.Contains("bolt", StringComparison.Ordinal))
            score += 45;
        if (low.Contains("lockpick", StringComparison.Ordinal) || low.Contains("medkit", StringComparison.Ordinal)
            || low.Contains("bandage", StringComparison.Ordinal) || low.Contains("potion", StringComparison.Ordinal)
            || low.Contains("heal", StringComparison.Ordinal) || low.Contains("consumable", StringComparison.Ordinal)
            || low.Contains("grenade", StringComparison.Ordinal) || low.Contains("molotov", StringComparison.Ordinal)
            || low.Contains("throwable", StringComparison.Ordinal))
            score += 42;
        if (low.Contains("craft", StringComparison.Ordinal) || low.Contains("upgrade", StringComparison.Ordinal)
            || low.Contains("component", StringComparison.Ordinal) || low.Contains("part", StringComparison.Ordinal)
            || low.Contains("material", StringComparison.Ordinal) || low.Contains("fuel", StringComparison.Ordinal)
            || low.Contains("scrap", StringComparison.Ordinal) || low.Contains("metal", StringComparison.Ordinal)
            || low.Contains("token", StringComparison.Ordinal))
            score += 38;
        if (quantity >= 2) score += 25;
        if (quantity >= 10) score += 10;
        if (low.Contains("outfit", StringComparison.Ordinal) || low.Contains("skin", StringComparison.Ordinal)
            || low.Contains("cosmetic", StringComparison.Ordinal) || low.Contains("charm", StringComparison.Ordinal))
            score -= 35;
        return score;
    }

    static HashSet<string> TokenizeClassLeafWords(string rawLeaf)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        for (int i = 0; i < rawLeaf.Length; i++)
        {
            char c = rawLeaf[i];
            if (!char.IsAsciiLetterOrDigit(c))
            {
                if (sb.Length > 0) { words.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            if (sb.Length > 0 && char.IsAsciiLetterUpper(c))
            {
                bool prevLower = char.IsAsciiLetterLower(rawLeaf[i - 1]);
                bool nextLower = i + 1 < rawLeaf.Length && char.IsAsciiLetterLower(rawLeaf[i + 1]);
                if (prevLower || nextLower)
                {
                    words.Add(sb.ToString());
                    sb.Clear();
                }
            }
            sb.Append(char.ToLowerInvariant(c));
        }
        if (sb.Length > 0) words.Add(sb.ToString());
        return words;
    }

    static int RankNeighborhoodScalar(NativeNeighborSlot s)
    {
        if (!double.TryParse(s.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) || !double.IsFinite(dv))
            return 5;
        double av = Math.Abs(dv);
        if (s.Kind == NumberKind.Float32)
        {
            if (av is >= 0.05 and <= 100_000) return 0;
            if (av is > 0 and <= 10_000_000) return 2;
        }
        if (s.Kind == NumberKind.Int32)
        {
            if (av is >= 1 and <= 1_000_000) return 1;
            if (av == 0) return 3;
            return 4; // huge hex bit-pattern / packed flag word
        }
        return 5;
    }

    static bool DiskHasExportInRanges(PEReader pe, int exportRva, (uint Start, uint Size)[] writableRanges)
    {
        try
        {
            var data = pe.GetSectionData(exportRva).GetContent();
            if (data.Length < 40) return false;
            uint numFuncs = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(20, 4));
            uint addrFuncsRva = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28, 4));
            if (numFuncs == 0 || numFuncs > 65536 || addrFuncsRva == 0) return false;
            var funcData = pe.GetSectionData((int)addrFuncsRva).GetContent();
            int check = (int)Math.Min(numFuncs, Math.Min(2048U, (uint)(funcData.Length / 4)));
            for (int i = 0; i < check; i++)
            {
                uint rva = BinaryPrimitives.ReadUInt32LittleEndian(funcData.AsSpan(i * 4, 4));
                if (writableRanges.Any(r => rva >= r.Start && rva + 4 <= r.Start + r.Size))
                    return true;
            }
            return false;
        }
        catch { return false; }
    }

    static bool HasNonNoiseRttiTypeDescriptor(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length - 6; i++)
        {
            if (data[i] == (byte)'.' && data[i + 1] == (byte)'?' && data[i + 2] == (byte)'A'
                && (data[i + 3] == (byte)'V' || data[i + 3] == (byte)'U'))
            {
                int limit = Math.Min(160, data.Length - i);
                int end = data.Slice(i, limit).IndexOf((byte)0);
                if (end <= 5) continue;
                string raw = Encoding.ASCII.GetString(data.Slice(i, end));
                if (!raw.EndsWith("@@", StringComparison.Ordinal)) continue;
                if (TryParseScalarTemplateCVar(raw, out _)) return true;
                string cls = DemangleMsvcTypeName(raw);
                if (ScoreGameplayClassName(cls) >= 6) return true;
            }
        }
        return false;
    }

    static readonly HashSet<string> RejectedCharacterNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "null", "default", "true", "false", "empty", "test", "root", "base", "unknown", "invalid", "void"
    };

    static readonly string[] InlineStatNameKeywords =
    [
        "max_hp", "max_health", "current_hp", "health", "damage", "defense", "protection",
        "speed", "attack", "crit", "armor", "armour", "dodge", "mana", "stamina", "stress",
        "accuracy", "riposte", "resist", "shield", "power", "strength", "agility", "intellect",
        "vitality", "luck", "evade", "parry", "block", "regen", "healing", "energy", "fury",
        "rage", "morale", "sanity"
    ];

    static readonly HashSet<string> KnownResourceCurrencyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "gold", "money", "coin", "coins", "cash", "credit", "credits", "gem", "gems",
        "crystal", "crystals", "wood", "stone", "iron", "food", "ore", "mana", "shard", "shards",
        "essence", "soul", "souls", "token", "tokens", "bust", "portrait", "deed", "crest",
        "blueprint", "oil", "coal", "steel", "silver", "copper", "platinum", "ruby", "diamond",
        "relic", "honor", "glory", "fame", "prestige", "supply", "supplies", "scrap", "metal",
        "fuel", "water", "energy", "science", "culture", "faith", "amber", "salt", "spice",
        "memory", "heirloom", "provision", "torch"
    };

    static string? TryExtractInlineCharacterName(byte[]? rawObjBytes)
    {
        if (rawObjBytes is not { Length: >= 0x20 }) return null;
        int[] offsets = [0x08, 0x10, 0x18];
        foreach (int off in offsets)
        {
            if (off + 4 > rawObjBytes.Length) continue;
            int maxEnd = Math.Min(rawObjBytes.Length, off + 36);
            int nul = Array.IndexOf(rawObjBytes, (byte)0, off, maxEnd - off);
            if (nul < off + 2 || nul > off + 32) continue;
            int len = nul - off;

            string s;
            try
            {
                s = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(rawObjBytes, off, len).Trim();
            }
            catch (DecoderFallbackException)
            {
                continue;
            }
            if (s.Length is < 2 or > 24 || RejectedCharacterNames.Contains(s)) continue;
            if (!char.IsLetter(s[0])) continue;
            bool ok = true;
            int letters = 0;
            foreach (char ch in s)
            {
                if (char.IsLetter(ch)) letters++;
                else if (ch is ' ' or '-' or '\'' or '·') continue;
                else { ok = false; break; }
            }
            if (!ok || letters < 2) continue;
            return s;
        }
        return null;
    }

    static string? TryReadInlineAsciiIdent(byte[] buf, int off, int maxLen = 36, bool requirePrecedingBoundary = true)
    {
        if (off < 0 || off + 2 >= buf.Length) return null;
        if (requirePrecedingBoundary && off > 0)
        {
            byte prev = buf[off - 1];
            bool prevIsIdentChar = (prev >= (byte)'a' && prev <= (byte)'z')
                                   || (prev >= (byte)'A' && prev <= (byte)'Z')
                                   || (prev >= (byte)'0' && prev <= (byte)'9')
                                   || prev == (byte)'_';
            if (prevIsIdentChar) return null;
        }
        byte first = buf[off];
        if (!((first >= (byte)'a' && first <= (byte)'z') || (first >= (byte)'A' && first <= (byte)'Z')))
            return null;
        int limit = Math.Min(buf.Length, off + maxLen);
        int end = off;
        bool hasLower = false;
        while (end < limit && buf[end] != 0)
        {
            byte b = buf[end];
            bool valid = (b >= (byte)'a' && b <= (byte)'z')
                         || (b >= (byte)'A' && b <= (byte)'Z')
                         || (b >= (byte)'0' && b <= (byte)'9')
                         || b == (byte)'_';
            if (!valid) return null;
            if (b >= (byte)'a' && b <= (byte)'z') hasLower = true;
            end++;
        }
        if (end >= limit || buf[end] != 0) return null;
        int len = end - off;
        if (len < 2 || !hasLower) return null;
        return Encoding.ASCII.GetString(buf, off, len);
    }

    static bool IsInlineGameplayStatName(string name)
    {
        if (name.Length is < 3 or > 36) return false;
        string low = name.ToLowerInvariant();
        foreach (string kw in InlineStatNameKeywords)
        {
            if (low == kw || low.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 100% cross-game generic scanner for self-describing equal-stride inline named-stat tables embedded inside
    /// live C++ character/hero/actor RTTI objects (e.g. `{ char statName[32]; ... std::vector<float> mods; }` or
    /// `{ char statName[32]; float value; }`), plus cross-corroboration of header Current HP against discovered max_hp.
    /// </summary>
    static IReadOnlyList<NativeRttiSemanticField> ExtractInlineNamedStatFields(
        IMemorySource source,
        ulong instanceAddress,
        NativeNeighborSlot[] headerFields,
        byte[]? rawObjBytes,
        bool hasDisplayName)
    {
        int readLen = hasDisplayName ? 0x1600 : 0x1200;
        var buf = new byte[readLen];
        if (!source.Read(instanceAddress, buf, buf.Length))
        {
            readLen = 0x1200;
            buf = new byte[readLen];
            if (!source.Read(instanceAddress, buf, buf.Length))
            {
                readLen = 0x800;
                buf = new byte[readLen];
                if (!source.Read(instanceAddress, buf, buf.Length))
                    return [];
            }
        }

        // Locate all 4-byte-aligned inline gameplay stat names in the object body
        var hits = new List<(int Offset, string Name)>();
        for (int off = 0x20; off <= buf.Length - 0x20; off += 4)
        {
            string? ident = TryReadInlineAsciiIdent(buf, off, 36);
            if (ident != null && IsInlineGameplayStatName(ident))
                hits.Add((off, ident));
        }
        if (hits.Count < 3) return [];

        // Find dominant constant stride S in [0x18 .. 0x100] (4-byte aligned) linking >= 3 consecutive stat names
        int bestStride = 0;
        int bestStartOff = -1;
        int bestChainLen = 0;
        var offsetSet = new HashSet<int>(hits.Select(h => h.Offset));
        for (int i = 0; i < hits.Count - 1; i++)
        {
            for (int j = i + 1; j < Math.Min(hits.Count, i + 6); j++)
            {
                int stride = hits[j].Offset - hits[i].Offset;
                if (stride is < 0x18 or > 0x100 || (stride & 3) != 0) continue;
                int chain = 1;
                int cur = hits[i].Offset;
                while (cur + stride < buf.Length - 0x18)
                {
                    if (offsetSet.Contains(cur + stride))
                    {
                        chain++;
                        cur += stride;
                    }
                    else if (cur + stride * 2 < buf.Length - 0x18 && offsetSet.Contains(cur + stride * 2))
                    {
                        // Allow 1 intermediate non-keyword stat inside the same array
                        chain++;
                        cur += stride * 2;
                    }
                    else
                    {
                        break;
                    }
                }
                if (chain >= 3 && (chain > bestChainLen || (chain == bestChainLen && stride < bestStride)))
                {
                    bestChainLen = chain;
                    bestStride = stride;
                    bestStartOff = hits[i].Offset;
                }
            }
        }
        if (bestStride == 0 || bestStartOff < 0) return [];

        // Walk backward to the true start of the equal-stride table if earlier entries also carry clean identifiers
        while (bestStartOff - bestStride >= 0x20 && TryReadInlineAsciiIdent(buf, bestStartOff - bestStride, 36, requirePrecedingBoundary: false) != null)
            bestStartOff -= bestStride;

        var results = new List<NativeRttiSemanticField>();
        var seenStatNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        double? discoveredMaxHp = null;

        for (int entryOff = bestStartOff; entryOff + bestStride <= buf.Length && results.Count < 16; entryOff += bestStride)
        {
            string? statName = TryReadInlineAsciiIdent(buf, entryOff, 36, requirePrecedingBoundary: false);
            if (statName == null || !IsInlineGameplayStatName(statName)) break;
            if (!seenStatNames.Add(statName)) continue;

            // Skip obscure zero-value proc stats unless they actually carry a non-zero scalar
            ulong valueAddr = 0;
            NumberKind valueKind = NumberKind.Float32;
            double valueNum = 0;
            string offsetLabel = $"+0x{entryOff:X}";
            bool hasValidVector = false;

            // Case 1: 1-hop std::vector<float / StatMod> payload inside the entry
            int minVecOff = ((entryOff + 0x18 + 7) & ~7);
            int maxVecOff = entryOff + bestStride - 24;
            for (int vo = minVecOff; vo <= maxVecOff; vo += 8)
            {
                ulong beg = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(vo, 8));
                ulong end = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(vo + 8, 8));
                ulong cap = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(vo + 16, 8));
                if (beg < 0x10000 || beg >= 0x00008000_00000000UL || (beg & 3) != 0) continue;
                if (end <= beg || cap < end) continue;
                ulong span = end - beg;
                if (span < 4 || span > 0x80 || (span & 3) != 0 || cap - beg > 0x400) continue;

                var payBuf = new byte[(int)span];
                if (!source.Read(beg, payBuf, payBuf.Length)) continue;
                hasValidVector = true;
                int foundOff = -1;
                float foundVal = 0f;
                for (int po = 0; po + 4 <= payBuf.Length; po += 4)
                {
                    float fv = BinaryPrimitives.ReadSingleLittleEndian(payBuf.AsSpan(po, 4));
                    if (float.IsFinite(fv) && Math.Abs(fv) is >= 0.001f and <= 100_000f
                        && (foundOff < 0 || Math.Abs(fv) > Math.Abs(foundVal)))
                    {
                        foundOff = po;
                        foundVal = fv;
                    }
                }
                if (foundOff >= 0)
                {
                    valueAddr = beg + (ulong)foundOff;
                    valueKind = NumberKind.Float32;
                    valueNum = foundVal;
                    offsetLabel = $"+0x{entryOff:X}->+0x{foundOff:X}";
                    break;
                }
            }

            // Case 2: Direct inline Float32 scalar inside the entry (ONLY when entry is NOT vector-backed,
            // so we never mistake a trailing max-clamp constant like 0.8f / FLT_MAX for an empty vector stat).
            if (valueAddr == 0 && !hasValidVector)
            {
                int strEnd = entryOff + statName.Length + 1;
                int aligned = (strEnd + 3) & ~3;
                for (int so = aligned; so + 4 <= entryOff + bestStride; so += 4)
                {
                    float fv = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(so, 4));
                    if (float.IsFinite(fv) && Math.Abs(fv) is >= 0.01f and <= 100_000f)
                    {
                        valueAddr = instanceAddress + (ulong)so;
                        valueKind = NumberKind.Float32;
                        valueNum = fv;
                        offsetLabel = $"+0x{so:X}";
                        break;
                    }
                }
            }

            if (valueAddr == 0) continue;

            string canonical = statName.Equals("max_hp", StringComparison.OrdinalIgnoreCase)
                || statName.Equals("max_health", StringComparison.OrdinalIgnoreCase)
                ? "MaxHealth"
                : statName;
            if (canonical == "MaxHealth" && valueNum is >= 5.0 and <= 100_000.0)
                discoveredMaxHp = valueNum;

            results.Add(new NativeRttiSemanticField(canonical, offsetLabel, valueAddr, valueKind, valueNum, 11));
        }

        // Cross-corroborate Current HP (`Health`) against discovered MaxHealth (zero hardcoded offsets!).
        // CRITICAL: Prefer standalone post-stat-table Float32 fields (e.g. CombatState::m_CurrentHp after tableEnd)
        // over spatial/HUD header twin pairs (`[off] == maxHp && [off+4] == maxHp` next to screen X/Y coordinates).
        int tableEndOff = bestStartOff + seenStatNames.Count * bestStride;
        if (discoveredMaxHp is double maxHp && !results.Any(r => r.CanonicalKey.Equals("Health", StringComparison.OrdinalIgnoreCase)))
        {
            static bool IsHudTwinPair(byte[] data, int off, double targetMax)
            {
                if (off + 8 > data.Length) return false;
                float a = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(off, 4));
                float b = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(off + 4, 4));
                return float.IsFinite(a) && float.IsFinite(b)
                    && Math.Abs(a - targetMax) <= 0.01 && Math.Abs(b - targetMax) <= 0.01;
            }

            // Priority 1: Standalone Float32 AFTER the inline stat table (where authoritative combat state lives in C++ actors)
            int bestPostOff = -1;
            double bestPostVal = 0;
            int bestPostScore = -1;
            for (int off = Math.Max(tableEndOff, 0x200); off + 4 <= buf.Length; off += 4)
            {
                // Skip 8-byte pointer halves (high dword of a readable heap pointer like 0x000001FB...)
                int qOff = off & ~7;
                if (qOff + 8 <= buf.Length)
                {
                    ulong qw = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(qOff, 8));
                    if (qw >= 0x00000001_00000000UL && qw < 0x00008000_00000000UL) continue;
                }
                float fv = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(off, 4));
                if (!float.IsFinite(fv) || fv < 1.0f || fv > maxHp + 0.01) continue;
                if (Math.Abs(fv - Math.Round(fv)) > 0.05) continue;
                if (IsHudTwinPair(buf, off, maxHp)) continue;
                // Prefer exact match to maxHp OR realistic combat HP (>= 2.0 and not a tiny constant 1/2/3/4/5 if maxHp >= 15)
                bool isExact = Math.Abs(fv - maxHp) <= 0.01;
                if (!isExact && maxHp >= 15.0 && fv <= 5.0f) continue;
                int score = isExact ? 200 : 120;
                if (score > bestPostScore)
                {
                    bestPostScore = score;
                    bestPostOff = off;
                    bestPostVal = fv;
                }
            }

            if (bestPostOff >= 0)
            {
                results.Insert(0, new NativeRttiSemanticField(
                    "Health",
                    $"+0x{bestPostOff:X}",
                    instanceAddress + (ulong)bestPostOff,
                    NumberKind.Float32,
                    bestPostVal,
                    bestPostScore >= 200 ? 11 : 10));
            }
            else
            {
                // Priority 2: Header fallback ONLY when NOT a HUD twin pair (`[off]==maxHp && [off+4]==maxHp`)
                NativeNeighborSlot? exactHp = null;
                NativeNeighborSlot? injuredHp = null;
                foreach (var f in headerFields)
                {
                    if (f.Kind != NumberKind.Float32 || f.OffsetBytes is < 8 or > 0xC0) continue;
                    if (!double.TryParse(f.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double fv) || !double.IsFinite(fv))
                        continue;
                    if (IsHudTwinPair(buf, f.OffsetBytes, maxHp)) continue;
                    if (Math.Abs(fv - maxHp) <= 0.01)
                    {
                        exactHp = f;
                        break;
                    }
                    if (injuredHp == null && fv >= 2.0 && fv < maxHp && Math.Abs(fv - Math.Round(fv)) <= 0.05)
                    {
                        injuredHp = f;
                    }
                }
                var chosenHp = exactHp ?? injuredHp;
                if (chosenHp != null && double.TryParse(chosenHp.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double hpVal))
                {
                    results.Insert(0, new NativeRttiSemanticField(
                        "Health",
                        chosenHp.RelativeOffset,
                        chosenHp.Address,
                        chosenHp.Kind,
                        hpVal,
                        10));
                }
            }
        }

        return results;
    }

    /// <summary>
    /// 100% cross-game generic enrichment: matches official x64/x86 serializer blueprint offsets recovered from
    /// live code (`current_hp`, `m_Stress`, `resolveXp`, `weapon_rank`, `armour_rank`, `stamina`, `mana`, etc.)
    /// directly onto live RTTI character instances via strict multi-instance live value corroboration, overriding
    /// any heuristic/HUD copy offset with the exact authoritative combat storage offset!
    /// </summary>
    static void EnrichCharacterInstancesFromCodeBlueprintsAndConsensus(
        IMemorySource source,
        List<NativeRttiInstance> instances,
        NativeCodeStructAnalysis? codeAnalysis)
    {
        if (codeAnalysis is not { Blueprints.Count: > 0 } || instances.Count == 0) return;

        // Collect all candidate gameplay serializer fields from code blueprints (deduped by canonical name + offset)
        var candidateHpOffsets = new List<(string Name, int Offset, NumberKind Kind)>();
        var candidateExtraFields = new List<(string CanonicalKey, string RawName, int Offset, NumberKind Kind, double MinVal, double MaxVal, int Rank)>();
        var seenExtra = new HashSet<(string, int)>();

        foreach (var bp in codeAnalysis.Blueprints)
        {
            foreach (var f in bp.Fields)
            {
                if (f.IsLikelyInternalNoise || f.OffsetBytes is < 8 or > 0x2000) continue;
                string low = f.FieldName.ToLowerInvariant();
                if (low is "current_hp" or "cur_hp" or "currenthp" or "current_health" or "cur_health" or "hp" or "health")
                {
                    if (!candidateHpOffsets.Any(x => x.Offset == f.OffsetBytes))
                        candidateHpOffsets.Add((f.FieldName, f.OffsetBytes, f.Kind));
                }
                else if (low is "m_stress" or "stress" or "current_stress")
                {
                    if (seenExtra.Add(("stress", f.OffsetBytes)))
                        candidateExtraFields.Add(("stress", f.FieldName, f.OffsetBytes, NumberKind.Float32, 0.0, 400.0, 11));
                }
                else if (low is "resolvexp" or "resolve_xp" or "exp" or "xp" or "experience")
                {
                    if (seenExtra.Add(("resolveXp", f.OffsetBytes)))
                        candidateExtraFields.Add(("resolveXp", f.FieldName, f.OffsetBytes, NumberKind.Int32, 0.0, 10_000_000.0, 9));
                }
                else if (low is "weapon_rank" or "weapon_level" or "weaponlevel")
                {
                    if (seenExtra.Add(("weapon_rank", f.OffsetBytes)))
                        candidateExtraFields.Add(("weapon_rank", f.FieldName, f.OffsetBytes, NumberKind.Int32, 0.0, 99.0, 9));
                }
                else if (low is "armour_rank" or "armor_rank" or "armor_level" or "armour_level")
                {
                    if (seenExtra.Add(("armour_rank", f.OffsetBytes)))
                        candidateExtraFields.Add(("armour_rank", f.FieldName, f.OffsetBytes, NumberKind.Int32, 0.0, 99.0, 9));
                }
            }
        }
        if (candidateHpOffsets.Count == 0 && candidateExtraFields.Count == 0) return;

        // Group character instances by VftableAddress so we corroborate offsets across ALL instances of the same class
        var charIndicesByVft = new Dictionary<ulong, List<int>>();
        for (int i = 0; i < instances.Count; i++)
        {
            var inst = instances[i];
            if (inst.ClassInfo.PointerWidthBytes != 8 || !IsMultiInstanceGameplayClass(inst.ClassInfo.ClassName)) continue;
            if (!charIndicesByVft.TryGetValue(inst.ClassInfo.VftableAddress, out var list))
                charIndicesByVft[inst.ClassInfo.VftableAddress] = list = [];
            list.Add(i);
        }

        var tmp4 = new byte[4];
        foreach (var (_, idxList) in charIndicesByVft)
        {
            // Require at least 1 instance with MaxHealth discovered from its inline stat table
            var withMaxHp = idxList
                .Select(i => (Idx: i, Inst: instances[i], MaxHp: instances[i].SemanticFields?.FirstOrDefault(s => s.CanonicalKey == "MaxHealth")?.NumericValue ?? 0.0))
                .Where(x => x.MaxHp >= 5.0)
                .ToArray();
            if (withMaxHp.Length == 0) continue;

            // Find the code-recovered current_hp offset that matches (0 < val <= maxHp) across EVERY instance with MaxHealth!
            int verifiedHpOff = -1;
            NumberKind verifiedHpKind = NumberKind.Float32;
            int bestHpHits = 0;
            foreach (var cand in candidateHpOffsets)
            {
                int hits = 0, misses = 0;
                NumberKind detectedKind = cand.Kind;
                foreach (var item in withMaxHp)
                {
                    if (!source.Read(item.Inst.InstanceAddress + (ulong)cand.Offset, tmp4, 4)) { misses++; continue; }
                    int i32 = BinaryPrimitives.ReadInt32LittleEndian(tmp4);
                    float f32 = BinaryPrimitives.ReadSingleLittleEndian(tmp4);
                    bool asFloat = (i32 & 0x7FFFFFFF) is >= 0x38000000 and <= 0x4E000000 && float.IsFinite(f32);
                    double val = asFloat ? f32 : i32;
                    if (asFloat) detectedKind = NumberKind.Float32;
                    else if (i32 > 0 && i32 <= item.MaxHp + 0.05) detectedKind = NumberKind.Int32;
                    else { misses++; continue; }

                    if (val >= 0.0 && val <= item.MaxHp + 0.05 && (val > 0.0 || withMaxHp.Length > 1))
                        hits++;
                    else
                        misses++;
                }
                if (hits > 0 && misses == 0 && hits > bestHpHits)
                {
                    bestHpHits = hits;
                    verifiedHpOff = cand.Offset;
                    verifiedHpKind = detectedKind;
                }
            }

            if (verifiedHpOff < 0) continue;

            // Also corroborate sibling serializer fields (m_Stress, resolveXp, weapon_rank, armour_rank) in the same object footprint!
            var verifiedExtras = new List<(string CanonicalKey, int Offset, NumberKind Kind, int Rank)>();
            foreach (var ex in candidateExtraFields)
            {
                // Must sit reasonably near the verified combat state region (within +-0x600 of verifiedHpOff)
                if (Math.Abs(ex.Offset - verifiedHpOff) > 0x600) continue;
                int okCount = 0;
                foreach (var item in withMaxHp)
                {
                    if (!source.Read(item.Inst.InstanceAddress + (ulong)ex.Offset, tmp4, 4)) break;
                    int i32 = BinaryPrimitives.ReadInt32LittleEndian(tmp4);
                    float f32 = BinaryPrimitives.ReadSingleLittleEndian(tmp4);
                    if (ex.Kind == NumberKind.Float32)
                    {
                        bool okFloat = (i32 == 0) || ((i32 & 0x7FFFFFFF) is >= 0x38000000 and <= 0x4E000000 && float.IsFinite(f32) && f32 >= ex.MinVal && f32 <= ex.MaxVal);
                        if (okFloat) okCount++;
                    }
                    else
                    {
                        if (i32 >= ex.MinVal && i32 <= ex.MaxVal) okCount++;
                    }
                }
                if (okCount == withMaxHp.Length)
                    verifiedExtras.Add((ex.CanonicalKey, ex.Offset, ex.Kind, ex.Rank));
            }

            // Apply authoritative Health + sibling serializer fields onto every verified instance of this class
            foreach (var item in withMaxHp)
            {
                var inst = instances[item.Idx];
                if (!source.Read(inst.InstanceAddress + (ulong)verifiedHpOff, tmp4, 4)) continue;
                double hpVal = verifiedHpKind == NumberKind.Float32
                    ? BinaryPrimitives.ReadSingleLittleEndian(tmp4)
                    : BinaryPrimitives.ReadInt32LittleEndian(tmp4);

                var updated = new List<NativeRttiSemanticField>
                {
                    new("Health", $"+0x{verifiedHpOff:X}", inst.InstanceAddress + (ulong)verifiedHpOff, verifiedHpKind, hpVal, 12)
                };
                if (inst.SemanticFields != null)
                {
                    foreach (var sf in inst.SemanticFields)
                    {
                        if (sf.CanonicalKey.Equals("Health", StringComparison.OrdinalIgnoreCase)) continue;
                        updated.Add(sf);
                    }
                }
                foreach (var ex in verifiedExtras)
                {
                    if (updated.Any(u => u.CanonicalKey.Equals(ex.CanonicalKey, StringComparison.OrdinalIgnoreCase))) continue;
                    if (!source.Read(inst.InstanceAddress + (ulong)ex.Offset, tmp4, 4)) continue;
                    double ev = ex.Kind == NumberKind.Float32
                        ? BinaryPrimitives.ReadSingleLittleEndian(tmp4)
                        : BinaryPrimitives.ReadInt32LittleEndian(tmp4);
                    updated.Add(new NativeRttiSemanticField(
                        ex.CanonicalKey,
                        $"+0x{ex.Offset:X}",
                        inst.InstanceAddress + (ulong)ex.Offset,
                        ex.Kind,
                        ev,
                        ex.Rank));
                }
                instances[item.Idx] = inst with { SemanticFields = updated };
            }
        }
    }

    static bool IsNoisyInlineInventoryType(string typeName)
    {
        string low = typeName.ToLowerInvariant();
        return low.Contains("quest_item", StringComparison.Ordinal)
            || low.Contains("survive_", StringComparison.Ordinal)
            || low.Contains("hero_class", StringComparison.Ordinal)
            || low.Contains("activate_", StringComparison.Ordinal)
            || low.Contains("static_", StringComparison.Ordinal)
            || low.Contains("override", StringComparison.Ordinal)
            || low.Contains("final_room", StringComparison.Ordinal)
            || low.Contains("none", StringComparison.Ordinal)
            || low.Contains("null", StringComparison.Ordinal)
            || low.StartsWith("set_", StringComparison.Ordinal);
    }

    /// <summary>
    /// Layout C for CollectInventoryContainerItems: value-type `std::vector&lt;InlineNamedSlot&gt;` inside an
    /// Inventory RTTI container where fixed-stride slots start with `{ int32 amount; char type[N]; ... }`.
    /// Every discovered item is guarded by the owning container's vftable.
    /// </summary>
    static void TryCollectInlineValueInventoryVector(
        IMemorySource source,
        NativeRttiInstance container,
        ulong arrayStart,
        int spanBytes,
        HashSet<ulong> seenItems,
        List<NativeInventoryItemScalar> collected,
        ref long budget,
        long maxBudget)
    {
        int readLen = Math.Min(spanBytes, 32768);
        if (budget + readLen > maxBudget) return;
        var buf = new byte[readLen];
        if (!source.Read(arrayStart, buf, readLen)) return;
        budget += readLen;

        // First slot must begin with a clean positive stack amount + clean ASCII item/resource identifier at +0x04
        int firstAmt = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, 4));
        string? firstType = TryReadInlineAsciiIdent(buf, 4, 36);
        if (firstAmt is < 1 or > 999_999 || firstType == null || firstType.Length < 3 || IsNoisyInlineInventoryType(firstType))
            return;

        // Deduce slot stride from standard inventory slot counts dividing spanBytes
        int[] candidateSlotCounts = [16, 12, 8, 20, 24, 32, 10, 6, 4, 48, 64, 2, 1];
        int chosenStride = 0;
        foreach (int n in candidateSlotCounts)
        {
            if (spanBytes % n != 0) continue;
            int s = spanBytes / n;
            if (s is < 0x20 or > 0x1000 || (s & 3) != 0) continue;
            // Verify slot 0's type doesn't collide and if slot 1 is populated it also aligns cleanly
            chosenStride = s;
            if (n >= 2 && s + 8 <= buf.Length)
            {
                int amt1 = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(s, 4));
                string? type1 = TryReadInlineAsciiIdent(buf, s + 4, 36);
                if (amt1 is >= 0 and <= 999_999 && type1 != null && !IsNoisyInlineInventoryType(type1))
                    break;
            }
            if (n == 16) break;
        }
        if (chosenStride == 0) chosenStride = spanBytes;

        int maxSlots = Math.Min(spanBytes / chosenStride, buf.Length / chosenStride);
        for (int idx = 0; idx < maxSlots && collected.Count < 128; idx++)
        {
            int off = idx * chosenStride;
            if (off + 0x10 > buf.Length) break;
            int amt = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off, 4));
            if (amt is < 1 or > 999_999) continue;
            string? itemType = TryReadInlineAsciiIdent(buf, off + 4, 36);
            if (itemType == null || itemType.Length < 3 || IsNoisyInlineInventoryType(itemType)) continue;

            // Optional subtype/id string at +0x48 (e.g. type="heirloom", id="crest")
            string itemLabel = itemType;
            if (off + 0x58 <= buf.Length)
            {
                string? subId = TryReadInlineAsciiIdent(buf, off + 0x48, 36);
                if (subId != null && subId.Length >= 3 && !IsNoisyInlineInventoryType(subId)
                    && !subId.Equals(itemType, StringComparison.OrdinalIgnoreCase))
                    itemLabel = $"{itemType}_{subId}";
            }

            ulong qtyAddr = arrayStart + (ulong)off;
            if (!seenItems.Add(qtyAddr)) continue;
            int pScore = ScoreInventoryItemPriority(container.ClassInfo.ClassName, itemLabel, amt) + 15;
            collected.Add(new NativeInventoryItemScalar(
                container.ClassInfo.ClassName,
                itemLabel,
                container.InstanceAddress,
                container.ClassInfo.VftableAddress,
                qtyAddr,
                amt,
                8,
                pScore));
        }
    }

    /// <summary>
    /// 100% cross-game generic scanner for static-rooted value-type named resource/currency vectors
    /// (`.data` root pointer -> singleton object -> `std::vector&lt;NamedEntry&gt; { begin, end, cap }` where
    /// consecutive fixed-stride entries hold `{ int32 amount; char name[N]; }` or `{ char name[N]; ...; int32 amount; }`).
    /// Strictly gated by vector geometry, constant stride divisibility, >= 3 clean identifiers with >= 2 known
    /// resource/currency names, clean [0..100M] integer amounts, and guarded on write by the inline ASCII name bytes.
    /// </summary>
    static IReadOnlyList<NativeNamedResourceScalar> CollectStaticRootedResourceVectors(
        IMemorySource source,
        IReadOnlyList<PeLayout> layouts,
        NativeCodeStructAnalysis? codeAnalysis = null,
        Dictionary<ulong, NativeRttiClassInfo>? byVftable = null,
        HashSet<ulong>? seenInstances = null,
        Dictionary<ulong, int>? countPerClass = null,
        List<NativeRttiInstance>? rttiInstancesOut = null)
    {
        var collected = new List<NativeNamedResourceScalar>();
        var seenRoots = new HashSet<ulong>();
        var seenVectors = new HashSet<ulong>();
        var seenValueAddrs = new HashSet<ulong>();
        const ulong addrLimit = 0x00008000_00000000UL;
        const int maxRoots = 4096;
        const long maxBudget = 24L * 1024 * 1024;
        const long maxMillis = 500;
        long budget = 0;
        var sw = Stopwatch.StartNew();

        // Collect high-value singleton survival/environment serializer pairs (e.g. torchlight + ambush_start_torchlight)
        // from code blueprints so live .data-rooted singletons (like Raid) surface automatically with a .data pointer guard!
        var singletonFloatProbes = new List<(string Name, int Offset, int SiblingOffset)>();
        if (codeAnalysis is { Blueprints.Count: > 0 })
        {
            foreach (var bp in codeAnalysis.Blueprints)
            {
                var torchField = bp.Fields.FirstOrDefault(f =>
                    f.FieldName.Equals("torchlight", StringComparison.OrdinalIgnoreCase) && f.OffsetBytes is >= 0x10 and <= 0x7F00);
                if (torchField != null)
                {
                    var sib = bp.Fields.FirstOrDefault(f => f.OffsetBytes != torchField.OffsetBytes && Math.Abs(f.OffsetBytes - torchField.OffsetBytes) <= 0x10);
                    if (sib != null && !singletonFloatProbes.Any(p => p.Offset == torchField.OffsetBytes))
                        singletonFloatProbes.Add((torchField.FieldName, torchField.OffsetBytes, sib.OffsetBytes));
                }
            }
        }
        bool foundSingletonProbe = false;
        var probeBuf4 = new byte[4];
        var sibBuf4 = new byte[4];

        bool IsInsideAnyModule(ulong addr)
        {
            for (int i = 0; i < layouts.Count; i++)
            {
                ulong b = layouts[i].Module.Address;
                ulong e = b + (ulong)layouts[i].Module.Length;
                if (addr >= b && addr < e) return true;
            }
            return false;
        }

        var rootBuf = new byte[0x1200];
        foreach (var layout in layouts)
        {
            if (layout.PointerWidthBytes != 8 || !source.IsAlive || budget >= maxBudget || collected.Count >= 32) break;
            foreach (var sec in layout.Sections.Where(IsWritableDataSection))
            {
                if (budget >= maxBudget || collected.Count >= 32) break;
                int len = (int)Math.Min(sec.VirtualSize, MaxStaticDataScanBytes);
                if (len < 8) continue;
                ulong secBase = layout.Module.Address + sec.VirtualAddress;
                if (ReadSectionChunked(source, secBase, len) is not { } secBuf) continue;

                for (int off = 0; off <= secBuf.Length - 8 && seenRoots.Count < maxRoots && budget < maxBudget && collected.Count < 32 && sw.ElapsedMilliseconds < maxMillis; off += 8)
                {
                    ulong rootPtr = BinaryPrimitives.ReadUInt64LittleEndian(secBuf.AsSpan(off, 8));
                    if (rootPtr < 0x10000 || rootPtr >= addrLimit || (rootPtr & 7) != 0) continue;
                    if (IsInsideAnyModule(rootPtr) || !seenRoots.Add(rootPtr)) continue;

                    int gotLen = rootBuf.Length;
                    if (!source.Read(rootPtr, rootBuf, gotLen))
                    {
                        gotLen = 0x400;
                        if (!source.Read(rootPtr, rootBuf, gotLen)) continue;
                    }
                    budget += gotLen;

                    // Scan 8-byte-aligned std::vector {begin, end, cap} headers inside the rooted singleton
                    for (int vo = 0; vo <= gotLen - 24 && budget < maxBudget && collected.Count < 32; vo += 8)
                    {
                        ulong beg = BinaryPrimitives.ReadUInt64LittleEndian(rootBuf.AsSpan(vo, 8));
                        ulong end = BinaryPrimitives.ReadUInt64LittleEndian(rootBuf.AsSpan(vo + 8, 8));
                        ulong cap = BinaryPrimitives.ReadUInt64LittleEndian(rootBuf.AsSpan(vo + 16, 8));
                        if (beg < 0x10000 || beg >= addrLimit || (beg & 7) != 0) continue;
                        if (end <= beg || cap < end) continue;
                        ulong span = end - beg;
                        if (span < 0x40 || span > 0x2000 || cap - beg > 0x4000) continue;
                        if (IsInsideAnyModule(beg) || !seenVectors.Add(beg)) continue;

                        var vecBuf = new byte[(int)span];
                        if (!source.Read(beg, vecBuf, vecBuf.Length)) continue;
                        budget += vecBuf.Length;

                        if (TryExtractNamedResourceVectorEntries(vecBuf, beg, $"{layout.Module.Name}+0x{sec.VirtualAddress + (uint)off:X}", seenValueAddrs, collected))
                            break;
                    }

                    // Scan embedded value-member Inventory RTTI sub-objects inside .data-rooted singletons (e.g. Raid::m_Inventory)
                    if (byVftable != null && seenInstances != null && countPerClass != null && rttiInstancesOut != null)
                    {
                        for (int eo = 8; eo <= gotLen - 32; eo += 8)
                        {
                            ulong maybeVft = BinaryPrimitives.ReadUInt64LittleEndian(rootBuf.AsSpan(eo, 8));
                            if (byVftable.TryGetValue(maybeVft, out var embCls) && IsInventoryContainerClass(embCls.ClassName))
                            {
                                TryCollectInstance(source, embCls, rootPtr + (ulong)eo,
                                    $"*{layout.Module.Name}+0x{sec.VirtualAddress + (uint)off:X}+0x{eo:X}",
                                    seenInstances, countPerClass, rttiInstancesOut, isRootOwned: true);
                            }
                        }
                    }

                    // Check code-recovered singleton float fields (e.g. Raid+0x5F14 torchlight) guarded by the .data root pointer itself!
                    if (!foundSingletonProbe && singletonFloatProbes.Count > 0)
                    {
                        foreach (var sp in singletonFloatProbes)
                        {
                            ulong valAddr = rootPtr + (ulong)sp.Offset;
                            ulong sibAddr = rootPtr + (ulong)sp.SiblingOffset;
                            if (!source.Read(valAddr, probeBuf4, 4) || !source.Read(sibAddr, sibBuf4, 4)) continue;
                            float fv = BinaryPrimitives.ReadSingleLittleEndian(probeBuf4);
                            float sv = BinaryPrimitives.ReadSingleLittleEndian(sibBuf4);
                            int fi = BinaryPrimitives.ReadInt32LittleEndian(probeBuf4);
                            int si = BinaryPrimitives.ReadInt32LittleEndian(sibBuf4);
                            bool fvOk = (fi & 0x7FFFFFFF) is >= 0x3F800000 and <= 0x42C80000 && float.IsFinite(fv) && fv is >= 1.0f and <= 100.0f;
                            bool svOk = (si == 0) || ((si & 0x7FFFFFFF) is >= 0x3F800000 and <= 0x42C80000 && float.IsFinite(sv) && sv is >= 0.0f and <= 100.0f);
                            if (fvOk && svOk && seenValueAddrs.Add(valAddr))
                            {
                                ulong dataPtrAddr = secBase + (ulong)off;
                                collected.Add(new NativeNamedResourceScalar(
                                    $"{layout.Module.Name}+0x{sec.VirtualAddress + (uint)off:X}",
                                    sp.Name,
                                    valAddr,
                                    dataPtrAddr,
                                    BitConverter.GetBytes(rootPtr),
                                    NumberKind.Float32,
                                    fv,
                                    96));
                                foundSingletonProbe = true;
                                break;
                            }
                        }
                    }
                }
            }
        }

        return collected
            .OrderByDescending(r => r.PriorityScore)
            .ThenByDescending(r => r.Value)
            .ThenBy(r => r.ResourceName, StringComparer.OrdinalIgnoreCase)
            .Take(32)
            .ToArray();
    }

    internal static bool TryExtractNamedResourceVectorEntries(
        byte[] vecBuf,
        ulong baseAddr,
        string sourceLabel,
        HashSet<ulong> seenValueAddrs,
        List<NativeNamedResourceScalar> output)
    {
        int span = vecBuf.Length;
        for (int stride = 0x14; stride <= 0x100; stride += 4)
        {
            if (span % stride != 0) continue;
            int count = span / stride;
            if (count is < 3 or > 64) continue;

            // Pattern A: { int32 amount (+0x00); char name[N] (+0x04); ... }
            int validA = 0, knownA = 0;
            var namesA = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entriesA = new List<(string Name, ulong ValAddr, ulong NameAddr, int Amount)>(count);
            for (int i = 0; i < count; i++)
            {
                int eo = i * stride;
                int amt = BinaryPrimitives.ReadInt32LittleEndian(vecBuf.AsSpan(eo, 4));
                string? name = TryReadInlineAsciiIdent(vecBuf, eo + 4, Math.Min(32, stride - 4));
                if (amt is < 0 or > 100_000_000 || name == null || name.Length < 2) continue;
                if (!namesA.Add(name)) continue;
                validA++;
                if (KnownResourceCurrencyNames.Contains(name)) knownA++;
                entriesA.Add((name, baseAddr + (ulong)eo, baseAddr + (ulong)(eo + 4), amt));
            }

            if (validA >= 3 && validA * 100 >= count * 75 && knownA >= 2)
            {
                foreach (var e in entriesA)
                {
                    if (!seenValueAddrs.Add(e.ValAddr)) continue;
                    int prio = e.Name.Equals("gold", StringComparison.OrdinalIgnoreCase)
                               || e.Name.Equals("money", StringComparison.OrdinalIgnoreCase)
                               || e.Name.Equals("coin", StringComparison.OrdinalIgnoreCase)
                        ? 100
                        : KnownResourceCurrencyNames.Contains(e.Name) ? 85 : 65;
                    if (e.Amount > 0) prio += 10;
                    output.Add(new NativeNamedResourceScalar(
                        sourceLabel,
                        e.Name,
                        e.ValAddr,
                        e.NameAddr,
                        Encoding.ASCII.GetBytes(e.Name + "\0"),
                        NumberKind.Int32,
                        e.Amount,
                        prio));
                }
                return true;
            }

            // Pattern B: { char name[N] (+0x00); ...; int32 amount (+valOff); }
            int validNamesB = 0, knownB = 0;
            var namesB = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                string? name = TryReadInlineAsciiIdent(vecBuf, i * stride, Math.Min(32, stride - 4));
                if (name == null || name.Length < 2 || !namesB.Add(name)) continue;
                validNamesB++;
                if (KnownResourceCurrencyNames.Contains(name)) knownB++;
            }
            if (validNamesB >= 3 && validNamesB * 100 >= count * 75 && knownB >= 2)
            {
                int bestValOff = -1, bestScore = -1;
                for (int vo = 0x10; vo + 4 <= stride; vo += 4)
                {
                    int ok = 0, nonZero = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int v = BinaryPrimitives.ReadInt32LittleEndian(vecBuf.AsSpan(i * stride + vo, 4));
                        if (v is >= 0 and <= 100_000_000)
                        {
                            ok++;
                            if (v > 0 && v < 10_000_000) nonZero++;
                        }
                    }
                    if (ok == count && nonZero >= 1 && nonZero * 100 + ok > bestScore)
                    {
                        bestScore = nonZero * 100 + ok;
                        bestValOff = vo;
                    }
                }
                if (bestValOff >= 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        int eo = i * stride;
                        string? name = TryReadInlineAsciiIdent(vecBuf, eo, Math.Min(32, stride - 4));
                        if (name == null) continue;
                        int amt = BinaryPrimitives.ReadInt32LittleEndian(vecBuf.AsSpan(eo + bestValOff, 4));
                        ulong valAddr = baseAddr + (ulong)(eo + bestValOff);
                        if (!seenValueAddrs.Add(valAddr)) continue;
                        int prio = ePrio(name, amt);
                        output.Add(new NativeNamedResourceScalar(
                            sourceLabel,
                            name,
                            valAddr,
                            baseAddr + (ulong)eo,
                            Encoding.ASCII.GetBytes(name + "\0"),
                            NumberKind.Int32,
                            amt,
                            prio));
                    }
                    return true;
                }
            }
        }
        return false;

        static int ePrio(string name, int amt)
        {
            int p = name.Equals("gold", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("money", StringComparison.OrdinalIgnoreCase)
                ? 100 : KnownResourceCurrencyNames.Contains(name) ? 85 : 65;
            return amt > 0 ? p + 10 : p;
        }
    }
}
