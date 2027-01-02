// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using CheatL.Core;
using Microsoft.Diagnostics.Runtime;

namespace CheatL.GodotProbe.DotNet;

internal enum DotNetBindingKind
{
    StaticScalar,
    RootedChain,
    DirectHeapObject
}

/// <summary>
/// One pointer-dereference step along a GC-safe managed object chain.
/// On every live read/write/lock pulse, TTC verifies *(ulong*)curObj == ExpectedMethodTable
/// and (when NextFieldOffset &gt;= 0) follows *(ulong*)(curObj + NextFieldOffset) to the next managed object.
/// </summary>
internal sealed record DotNetPointerHop(
    ulong ExpectedMethodTable,
    int NextFieldOffset,
    int MinArrayLength = -1,
    int ListSizeFieldOffset = -1,
    int MinListSize = -1,
    int EntryNextFieldOffset = -1,
    int EntryKeyFieldOffset = -1,
    ulong ExpectedEntryKeyU64 = 0,
    int EntryKeyByteSize = 0);

internal sealed record DotNetInlineGuard(
    int OffsetFromOwner,
    ulong ExpectedValue,
    int ByteSize);

internal sealed record DotNetScalarCandidate(
    string Name,
    string SourceName,
    string ValueType,
    int ByteSize,
    DotNetBindingKind BindingKind,
    ulong StaticFieldAddress,
    ulong RootSlotAddress,
    IReadOnlyList<DotNetPointerHop> Chain,
    ulong DirectObjectAddress,
    ulong DirectExpectedMethodTable,
    int LeafFieldOffset,
    int FieldScore,
    string OriginTag,
    string LabelPrefix = "",
    double EditScale = 1.0,
    bool NonNegativeOnly = false,
    bool ForbidInt32MinValue = false,
    IReadOnlyList<DotNetInlineGuard>? InlineGuards = null,
    IReadOnlyList<int>? SiblingMirrorOffsets = null);

internal sealed record DotNetDiscoveredObject(
    string Identity,
    string DisplayName,
    string TypeFullName,
    DotNetBindingKind RootKind,
    ulong PrimaryAddress,
    ulong PrimaryMethodTable,
    int ObjectScore,
    IReadOnlyList<DotNetScalarCandidate> Fields);

internal sealed record DotNetWatchedNullSlot(
    string SlotKey,
    string OwnerTypeName,
    string FieldName,
    string DeclaredTypeName,
    DotNetBindingKind BindingKind,
    ulong RootSlotAddress,
    IReadOnlyList<DotNetPointerHop> ParentChain,
    ulong DirectObjectAddress,
    ulong ExpectedMethodTable,
    int FieldOffset);

internal sealed record DotNetClrDiscoveryResult(
    DotNetClrInstallInfo InstallInfo,
    IReadOnlyList<DotNetDiscoveredObject> Objects,
    int ScannedModules,
    int ScannedStaticRoots,
    int ScannedHandles,
    int ScannedHeapObjects,
    bool UsedPssSnapshot,
    string? Diagnostic = null,
    IReadOnlyList<DotNetWatchedNullSlot>? WatchedNullChildSlots = null,
    IReadOnlyList<DotNetInventoryItemCandidate>? InventoryItems = null,
    IReadOnlyList<DotNetWatchedInventoryCounter>? WatchedInventoryCounters = null);

/// <summary>
/// Zero-injection external .NET (CoreCLR / .NET Framework x64) runtime discovery powered by Microsoft ClrMD.
/// Uses DataTarget.CreateSnapshotAndAttach (Windows PssCaptureSnapshot COW snapshot) with strictly offline DAC loading,
/// disposes the snapshot immediately after discovery, and emits live re-dereferenceable pointer chains + MethodTable* guards.
/// </summary>
internal static partial class DotNetClrRuntimeDiscovery
{
    const int MaxObjects = 12;
    const int MaxInstancesPerType = 4;
    internal const int MaxFieldsPerObject = 128;
    internal const int MaxChainDepth = 7;
    const int MaxFieldsPerChildBranch = 48;
    const int MaxFieldsPerObjectScan = 1024;
    internal const int MaxWatchedNullSlots = 32;
    const int MaxCollectionElements = 16;
    const int MaxDictionaryElements = 24;
    const int MaxHeapScanObjects = 120_000;
    const int HeapScanTimeBudgetMs = 950;
    const int MaxStaticTypesPerModule = 32_000;
    const int MaxHandlesScan = 300_000;

    static readonly Regex BackingFieldRegex = new(
        @"^<([A-Za-z_][A-Za-z0-9_]*)>k__BackingField$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static readonly string[] FrameworkAssemblyPrefixes =
    [
        "System", "Microsoft", "mscorlib", "netstandard", "WindowsBase", "PresentationCore",
        "PresentationFramework", "Accessibility", "DirectWriteForwarder",
        "GodotSharp", "GodotPlugins", "MonoGame", "FNA", "SDL2", "Vortice", "SharpDX",
        "OpenTK", "Silk.NET", "Newtonsoft", "0Harmony", "Harmony", "MonoMod", "Mono.",
        "Sentry", "Steamworks", "Facepunch", "FMOD", "Spine", "NLog", "Serilog",
        "LiteDB", "SQLite", "YamlDotNet", "ICSharpCode", "SkiaSharp", "ImGui", "Stb",
        "BepInEx", "MelonLoader", "Avalonia", "CommunityToolkit", "Google.Protobuf",
        "Grpc", "K4os", "ZstdSharp", "Iced", "SmartFormat", "FuzzySharp", "Nakama", "Satori",
        "CheatL.Core", "CheatL.GodotProbe", "CheatL.Assistant", "CheatL.Desktop"
    ];

    static readonly string[] NoiseNamespacePrefixes =
    [
        "System.", "Microsoft.", "Internal.", "Interop.", "Godot.", "MonoGame.", "FNA.",
        "Newtonsoft.", "HarmonyLib.", "MonoMod.", "Sentry.", "Steamworks.", "FMOD.",
        "Spine.", "SkiaSharp.", "ImGuiNET.", "NLog.", "Serilog."
    ];

    static readonly string[] VisualAudioNoiseTokens =
    [
        "shader", "texture", "mesh", "material", "audio", "sound", "music", "sfx", "bgm",
        "volume", "mute", "camera", "fov", "viewport", "screen", "window", "resolution",
        "pixel", "font", "glyph", "atlas", "sprite", "particle", "vfx", "shadowmap", "castshadow",
        "pointlight", "spotlight", "fog", "skybox", "anim", "animation", "animclip", "audioclip", "skeleton", "tween",
        "easing", "cursor", "mouse", "keyboard", "gamepad", "joystick", "scroll", "scrollbar",
        "tooltip", "margin", "padding", "anchor", "layout", "render", "renderer", "canvas",
        "vertex", "uv", "matrix", "quaternion", "color", "colour", "alpha", "opacity",
        "tint", "hue", "saturation", "brightness", "gamma", "bloom", "blur", "lod", "cull",
        "frustum", "socket", "http", "https", "url", "uri", "telemetry", "sentry", "analytics",
        "logger", "logging", "debug", "profiler", "gizmo", "benchmark", "localization", "locale",
        "language", "subtitle", "caption", "discord", "steam", "achievement", "leaderboard",
        "keybind", "hotkey", "controlscheme", "fps", "framerate", "vsync", "msaa", "antialias"
    ];

    static readonly string[] DebugRenderNoiseTokens =
    [
        "debuglog", "debuglogger", "debugdraw", "debugoverlay", "debugrender", "debuggizmo",
        "logger", "logging", "profiler", "gizmo", "telemetry", "benchmark"
    ];

    static readonly HashSet<string> BuiltInGameplayToggleNames = new(StringComparer.Ordinal)
    {
        "godmode", "isgodmode", "god", "invincible", "isinvincible",
        "onehitkill", "onehitkills", "isonehitkill", "instakill",
        "infinitehp", "infinitehealth", "infinitelife", "infiniteammo", "infiniteenergy",
        "infinitestamina", "infinitemana", "infinitefuel", "infinitebattery", "infinitedurability", "infinitewater",
        "nocooldown", "nocooldowns", "nocost", "freecraft", "freebuild", "freebuilding",
        "instantbuild", "instantcraft", "instantresearch", "noreload", "norecoil",
        "noradiation", "nostress", "freezetime", "noweight", "zeroweight", "ignorestorage",
        "cheatsenabled", "debugmode",
        "fullconsole", "devconsole", "unlockall", "noclip",
        "abundantpickups", "alwayslifesteal", "alwaysdodge"
    };

    static readonly HashSet<string> PriorityCombatResourceTokens = new(StringComparer.Ordinal)
    {
        "energy", "mana", "stamina", "endurance", "ap", "actionpoint", "actionpoints",
        "star", "stars", "block", "shield", "armor", "armour",
        "ammo", "clip", "magazine", "bullet", "bullets",
        "gold", "coin", "coins", "money", "cash", "credits", "hp", "health",
        "evopoints", "dnapoints", "dna", "reiki", "soulstone", "crystal", "crystals",
        "food", "wood", "stone", "iron", "potion", "potions", "herb", "scroll", "charm",
        "timeofday", "gametimeinterval", "addedspeed", "movespeed", "dailyluck", "luck",
        "friendship", "stress", "radiation", "sanity", "fuel", "battery", "oxygen", "durability",
        "clubcoins", "qigems", "goldenwalnuts", "skillpoints", "talentpoints", "attributepoints",
        "rerolls", "banishes", "torchlight"
    };

    static readonly string[] WatchedNullSlotTokens =
    [
        "combat", "battle", "turn", "active", "current", "runstate", "player", "party", "session",
        "selected", "hovered", "focused", "inspected", "target", "clickablemenu", "currenttool", "helditem"
    ];

    internal static bool IsHoveredOrSelectedSlotName(string cleanFieldName)
    {
        if (string.IsNullOrWhiteSpace(cleanFieldName)) return false;
        string tok = EngineFieldNames.GameplayToken(cleanFieldName);
        return tok is ("hovereditem" or "hoveritem" or "helditem" or "selecteditem"
            or "selectedentity" or "selectedunit" or "selectednpc" or "selectedactor"
            or "selectedbuilding" or "selectedcity" or "selectedcharacter"
            or "inspecteditem" or "inspectedobject" or "inspectedunit"
            or "currenttool" or "activetool" or "activeitem" or "activeweapon"
            or "equippedweapon" or "equippeditem" or "focusedtarget" or "currenttarget")
            || tok.StartsWith("lastmouseovered", StringComparison.Ordinal)
            || tok.StartsWith("lasthovered", StringComparison.Ordinal);
    }

    static bool IsMenuHoverContainerField(string cleanFieldName)
    {
        if (string.IsNullOrWhiteSpace(cleanFieldName)) return false;
        string tok = EngineFieldNames.GameplayToken(cleanFieldName);
        return tok is ("activeclickablemenu" or "currentmenu" or "activemenu" or "openmenu" or "hovermenu");
    }

    static readonly string[] PriorityObjectTokens =
    [
        "player", "hero", "character", "actor", "creature", "unit", "party", "squad",
        "run", "combat", "battle", "game", "main", "internalstate", "session", "state", "stats", "stat", "status",
        "inventory", "bag", "bank", "wallet", "currency", "currencystacks", "itemstacks", "resource", "resources", "economy",
        "health", "globalhealth", "hitpoints", "experience", "leveled", "mastery", "components",
        "manager", "controller", "director", "profile", "save", "progress", "deck", "hand",
        "relic", "potion", "skill", "ability", "weapon", "armor", "ship", "base", "castle",
        "village", "colony", "farm", "farmer"
    ];

    static readonly string[] StaticCatalogSkipTokens =
    [
        "eventlog", "eventbus", "milestone", "milestones", "presence", "notification", "notifications",
        "modal", "modals", "serializer", "registry", "background", "offlineprogress", "datamanager",
        "markers", "periodconfig", "statnode", "statnodes", "modifiersystem", "associatedtags",
        "costtracker", "bulksaletracker", "placeholderitems", "selecteditemstacks", "eventhandler",
        "weakreference", "readerwriterlock", "tween", "packedscene", "defaultitemtabs", "itemtablookup",
        "itemfound", "timeandweather", "recentlyadded", "itemlookup", "stackcache", "placeholder",
        "defaultsortorder", "combatareas", "activeareas", "recipe", "recipes", "currentdescription",
        "sellsfor", "experiencetable", "equipmentgrid", "requirements", "purchaseableitems",
        "offlinesnapshot", "quantitymode", "tracker",
        "contentmanager", "assetmanager", "resourcemanager", "texturemanager", "fontmanager",
        "audiomanager", "soundmanager", "musicmanager"
    ];

    static readonly HashSet<string> LiveStateProtectedCatalogTokens = new(StringComparer.Ordinal)
    {
        "player", "hero", "farmer", "character", "party", "squad", "save", "run", "session",
        "profile", "progress", "wallet", "currency", "resource", "inventory", "bag", "bank",
        "storage", "stash", "stat", "stats", "skill", "skills", "combat", "battle", "team", "unit"
    };

    static readonly HashSet<string> WrapperValueFieldNames = new(StringComparer.Ordinal)
    {
        "value", "currentvalue", "curvalue", "rawvalue", "internalvalue", "backingvalue"
    };

    static readonly HashSet<string> WrapperAlwaysMirrorFieldNames = new(StringComparer.Ordinal)
    {
        "targetvalue", "desiredvalue", "predictedvalue", "pendingvalue"
    };

    static readonly HashSet<string> WrapperConditionalMirrorFieldNames = new(StringComparer.Ordinal)
    {
        "networkvalue", "syncedvalue", "servervalue"
    };

    static readonly HashSet<string> WrapperPlumbingPrimitiveNames = new(StringComparer.Ordinal)
    {
        "value", "currentvalue", "curvalue", "rawvalue", "internalvalue", "backingvalue",
        "previousvalue", "prevvalue", "oldvalue", "lastvalue",
        "targetvalue", "desiredvalue", "predictedvalue", "pendingvalue",
        "networkvalue", "syncedvalue", "servervalue",
        "defaultvalue", "initialvalue", "minvalue", "maxvalue", "minimum", "maximum", "min", "max",
        "clampmin", "clampmax", "bools", "flags", "flag", "mask", "version", "hasvalue",
        "isdirty", "dirty", "enabled", "disabled", "readonly", "isreadonly", "locked",
        "valid", "isvalid", "changed", "haschanged", "modified", "pending",
        "disposed", "isdisposed", "initialized", "isinitialized", "xmlinitialized",
        "needstick", "childneedstick", "dirtytick", "minnextdirtytime", "deltaaggregateticks",
        "interpolationstarttick", "dirtythreshold", "deltatype", "canpublishvalueonsubscribe",
        "hash", "hashcode", "appendposition"
    };

    static readonly HashSet<string> WrapperPlumbingRefNames = new(StringComparer.Ordinal)
    {
        "parent", "root", "owner", "host", "context", "previousvalue", "prevvalue", "oldvalue",
        "targetvalue", "defaultvalue", "initialvalue", "serializer", "xmlserializer",
        "comparer", "equalitycomparer", "connections", "clock", "netclock",
        "observers", "listeners", "subscriptions", "subscribers", "callbacks", "handlers",
        "events", "publisher", "subject", "syncroot", "lock", "name", "netfields",
        "onchanged", "onvaluechanged", "valuechanged", "changed", "onchange",
        "onupdate", "onupdated", "onmodified", "ondirty",
        "onconflictresolve", "filterstringevent", "fieldchangeevent", "fieldchangevisibleevent",
        "onelementchanged", "onarrayreplaced", "onfieldcreate"
    };

    static readonly string[] SentinelConfigFieldTokens =
    [
        "maxstacksize", "minstacksize", "maxstackquantity", "minstackquantity", "basemaxstacks",
        "basesamplecount", "stacksversion", "unreadcount", "hiddentreecount", "hiddenrockcount",
        "customquantity", "dirtychildcount", "levelcap", "maxstacks", "maxaffordable", "totalrecipe",
        "unlockedrecipe", "totalselecteditem", "internalstackcount", "baseinterval", "baseexperience",
        "basemaxhealth", "basepoints", "basefoodconsumption"
    ];

    static readonly string[] CoreFieldTokens =
    [
        "hp", "health", "maxhp", "maxhealth", "currenthp", "currenthealth", "life", "lives",
        "vitality", "shield", "block", "armor", "armour", "barrier", "ward",
        "mp", "mana", "maxmana", "energy", "maxenergy", "stamina", "maxstamina", "ap", "actionpoint", "actionpoints", "sp", "rage", "fury", "focus",
        "gold", "coin", "coins", "money", "cash", "credit", "credits", "gem", "gems", "crystal", "crystals",
        "soul", "souls", "essence", "rune", "runes", "star", "stars", "scrap", "wood", "stone", "iron", "food", "water", "fuel",
        "ammo", "bullet", "bullets", "clip", "magazine", "charge", "charges", "potion", "potions",
        "damage", "dmg", "attack", "atk", "power", "strength", "str", "dexterity", "dex", "intellect", "int",
        "defense", "def", "speed", "spd", "movespeed", "crit", "critrate", "critchance", "critdamage", "luck",
        "level", "lvl", "xp", "exp", "experience", "score", "points", "skillpoint", "statpoint",
        "wave", "turn", "round", "floor", "act", "day", "days", "morale", "sanity", "hunger", "thirst", "oxygen",
        "draw", "handsize", "reroll", "rerolls", "banish", "skip", "count", "amount", "quantity", "stack", "stacks"
    ];

    static readonly string[] FlagNoiseTokens =
    [
        "reported", "timeout", "stale", "dirty", "pending", "waiting", "disposed", "initialized",
        "initializing", "loaded", "loading", "cached", "loop", "warned", "logged", "acked",
        "acknowledged", "triggered", "notified", "subscribed", "registered", "started", "stopped",
        "paused", "finished", "completed", "cancelled", "canceled", "aborted", "failed", "succeeded"
    ];

    static readonly string[] UiWidgetNoiseTokens =
    [
        "button", "panel", "popup", "menu", "hud", "dialog", "icon", "portrait",
        "healthbar", "banner", "badge", "label",
        "view", "widget", "footer", "header", "sidebar", "modal", "toast", "overlay", "legacy"
    ];

    static readonly string[] DerivedFollowerTokens =
    [
        "cached", "display", "visual", "lerp", "smooth", "interpolated", "preview", "shadow_copy"
    ];

    internal static bool MatchesSource(IMemorySource source) => DotNetClrInstallationInspector.MatchesLiveModules(source);

    internal static DotNetClrDiscoveryResult Discover(IMemorySource source, BoundedReader budget)
        => Discover(source, budget, targetValueHint: null);

    internal static DotNetClrDiscoveryResult Discover(IMemorySource source, BoundedReader budget, string? targetValueHint)
    {
        var install = DotNetClrInstallationInspector.Inspect(source.ExecutablePath, source.Modules);

        if (string.Equals(install.Architecture, "x86", StringComparison.OrdinalIgnoreCase))
        {
            return new DotNetClrDiscoveryResult(
                install, [], 0, 0, 0, 0, UsedPssSnapshot: false,
                Diagnostic: "检测到 32 位 (x86) .NET 进程：当前 64 位 (x64) 探针暂不支持跨位宽 DAC 读取；可改用类 CE 扫描或存档修改。");
        }

        if (source is not NativeMemorySource)
        {
            return new DotNetClrDiscoveryResult(
                install, [], 0, 0, 0, 0, UsedPssSnapshot: false,
                Diagnostic: "非活体原生进程源，跳过外部 ClrMD 快照采集。");
        }

        DataTarget? target = null;
        bool usedPss = false;
        try
        {
            var opts = new DataTargetOptions
            {
                VerifyDacOnWindows = false,
                AllowPrivateSymbolServers = false
            };

            try
            {
                target = DataTarget.CreateSnapshotAndAttach(source.ProcessId, opts);
                usedPss = true;
            }
            catch
            {
                target = DataTarget.AttachToProcess(source.ProcessId, suspend: false, opts);
                usedPss = false;
            }

            if (target.ClrVersions.Length == 0)
            {
                return new DotNetClrDiscoveryResult(
                    install, [], 0, 0, 0, 0, usedPss,
                    Diagnostic: "目标进程已加载 .NET 模块，但未枚举到已初始化的 CLR 实例（可能仍在启动阶段，请稍后重新识别）。");
            }

            ClrInfo clrInfo = target.ClrVersions[0];
            DotNetRuntimeKind detectedKind = clrInfo.Flavor == ClrFlavor.Core
                ? DotNetRuntimeKind.CoreClr
                : DotNetRuntimeKind.Framework;
            string verStr = clrInfo.Version != default ? clrInfo.Version.ToString() : install.RuntimeVersion;

            var dacNames = clrInfo.DebuggingLibraries
                .Where(d => d.Kind == DebugLibraryKind.Dac && !string.IsNullOrWhiteSpace(d.FileName))
                .Select(d => d.FileName!)
                .ToList();

            var searchDirs = new List<string>();
            if (!string.IsNullOrWhiteSpace(clrInfo.ModuleInfo?.FileName))
            {
                string? rtDir = Path.GetDirectoryName(clrInfo.ModuleInfo.FileName);
                if (!string.IsNullOrEmpty(rtDir)) searchDirs.Add(rtDir);
            }
            if (!string.IsNullOrWhiteSpace(install.RuntimeModulePath))
            {
                string? rtDir = Path.GetDirectoryName(install.RuntimeModulePath);
                if (!string.IsNullOrEmpty(rtDir) && !searchDirs.Contains(rtDir, StringComparer.OrdinalIgnoreCase))
                    searchDirs.Add(rtDir);
            }
            string? exeDir = Path.GetDirectoryName(source.ExecutablePath);
            if (!string.IsNullOrEmpty(exeDir))
            {
                searchDirs.Add(exeDir);
                try
                {
                    foreach (string sub in Directory.EnumerateDirectories(exeDir, "data_*", SearchOption.TopDirectoryOnly))
                        searchDirs.Add(sub);
                }
                catch { }
            }

            string? localDac = DotNetClrInstallationInspector.FindLocalDacPath(
                detectedKind, clrInfo.ModuleInfo?.FileName ?? install.RuntimeModulePath, verStr, searchDirs, dacNames);

            install = install with
            {
                IsDotNet = true,
                RuntimeKind = detectedKind,
                RuntimeVersion = string.IsNullOrEmpty(install.RuntimeVersion) ? verStr : install.RuntimeVersion,
                LocalDacPath = localDac ?? install.LocalDacPath
            };

            ClrRuntime? runtime = null;
            try
            {
                if (!string.IsNullOrEmpty(localDac) && File.Exists(localDac))
                    runtime = clrInfo.CreateRuntime(localDac, ignoreMismatch: false);
                else
                    runtime = clrInfo.CreateRuntime();
            }
            catch (Exception ex)
            {
                return new DotNetClrDiscoveryResult(
                    install, [], 0, 0, 0, 0, usedPss,
                    Diagnostic: $"已识别 .NET ({detectedKind} {verStr})，但未找到版本匹配的本机离线 DAC 组件（未自动联网下载）：{ex.Message}。可改用类 CE 扫描或存档修改。");
            }

            using (runtime)
            {
                return DiscoverFromRuntime(source, runtime, install, usedPss, targetValueHint);
            }
        }
        catch (Exception ex)
        {
            return new DotNetClrDiscoveryResult(
                install, [], 0, 0, 0, 0, usedPss,
                Diagnostic: $"外部 ClrMD 快照读取失败（{ex.GetType().Name}: {ex.Message}）；可改用类 CE 扫描或存档修改。");
        }
        finally
        {
            target?.Dispose();
        }
    }

    static DotNetClrDiscoveryResult DiscoverFromRuntime(
        IMemorySource liveSource,
        ClrRuntime runtime,
        DotNetClrInstallInfo install,
        bool usedPss,
        string? targetValueHint = null)
    {
        var hintQueries = !string.IsNullOrWhiteSpace(targetValueHint) ? NamedValueLocate.Parse(targetValueHint) : [];
        var hintStemSets = hintQueries.Count > 0
            ? hintQueries.Select(static q => NamedValueLocate.ExpandSemanticStems(q.Label)).ToArray()
            : [];
        IReadOnlyList<DotNetScalarCandidate> FinalizeObjectFields(List<DotNetScalarCandidate> raw)
        {
            if (hintQueries.Count > 0 && raw.Count > 0)
                ApplyTargetValueHintBoost(liveSource, raw, hintQueries, hintStemSets);
            return DeduplicateAndTrimFields(raw);
        }
        var objects = new List<DotNetDiscoveredObject>();
        var visitedRootedAddresses = new HashSet<ulong>();
        var staticScalarFieldsByType = new Dictionary<string, List<DotNetScalarCandidate>>(StringComparer.Ordinal);
        var watchedByObjectIdentity = new Dictionary<string, List<DotNetWatchedNullSlot>>(StringComparer.Ordinal);
        var staticWatchedNullSlots = new List<DotNetWatchedNullSlot>();
        int scannedModules = 0;
        int scannedStaticRoots = 0;
        int scannedHandles = 0;
        int scannedHeap = 0;

        var gameModules = new List<ClrModule>();
        foreach (var module in runtime.EnumerateModules())
        {
            if (IsGameModule(module))
                gameModules.Add(module);
        }
        scannedModules = gameModules.Count;

        // ===== TIER A & B: Static scalars + GC-safe static singleton reference chains =====
        foreach (var module in gameModules)
        {
            var domain = module.AppDomain ?? runtime.AppDomains.FirstOrDefault();
            if (domain == null) continue;

            int typeCount = 0;
            IEnumerable<(ulong MethodTable, int Token)> typeMap;
            try { typeMap = module.EnumerateTypeDefToMethodTableMap().ToArray(); }
            catch { continue; }
            foreach (var (mt, _) in typeMap)
            {
                if (++typeCount > MaxStaticTypesPerModule) break;
                if (mt == 0) continue;
                ClrType? type;
                System.Collections.Immutable.ImmutableArray<ClrStaticField> staticFields;
                try
                {
                    type = runtime.GetTypeByMethodTable(mt);
                    if (type == null || !IsCandidateGameType(type)) continue;
                    staticFields = type.StaticFields;
                }
                catch { continue; }
                if (staticFields.Length == 0) continue;

                string shortType = ShortTypeName(type.Name ?? "Type");
                foreach (var sf in staticFields)
                {
                    if (sf.Name is not { Length: > 0 } rawName) continue;
                    string cleanName = CleanFieldName(rawName);
                    if (IsNoiseName(cleanName)) continue;
                    string cleanLower = cleanName.ToLowerInvariant();
                    if (cleanLower is "placeholder" or "empty" or "default" or "none" or "selector" or "zero")
                        continue;

                    ulong slotAddr;
                    try
                    {
                        if (!sf.IsInitialized(domain)) continue;
                        slotAddr = sf.GetAddress(domain);
                    }
                    catch { continue; }
                    if (slotAddr < 0x10000UL) continue;

                    scannedStaticRoots++;

                    if (TryMapScalarType(sf.ElementType, out string scalarType, out int byteSize))
                    {
                        int score = ScoreField(cleanName, shortType, scalarType, isRooted: true, ownerTypeName: type.Name) + 12;
                        if (score < 0) continue;
                        if (!staticScalarFieldsByType.TryGetValue(type.Name!, out var list))
                        {
                            list = [];
                            staticScalarFieldsByType[type.Name!] = list;
                        }
                        list.Add(new DotNetScalarCandidate(
                            Name: $"clr.{shortType}.{cleanName}",
                            SourceName: cleanName,
                            ValueType: scalarType,
                            ByteSize: byteSize,
                            BindingKind: DotNetBindingKind.StaticScalar,
                            StaticFieldAddress: slotAddr,
                            RootSlotAddress: 0,
                            Chain: [],
                            DirectObjectAddress: 0,
                            DirectExpectedMethodTable: 0,
                            LeafFieldOffset: 0,
                            FieldScore: score,
                            OriginTag: "静态标量",
                            LabelPrefix: shortType));
                    }
                    else if (sf.IsObjectReference)
                    {
                        if (!TryReadLiveU64(liveSource, slotAddr, out ulong objAddr))
                            continue;
                        if (objAddr == 0)
                        {
                            if (staticWatchedNullSlots.Count < MaxWatchedNullSlots
                                && ScoreTypeNamePriority(type.Name ?? "") > 0
                                && IsWatchedNullSlotCandidate(cleanName, sf.Type?.Name))
                            {
                                staticWatchedNullSlots.Add(new DotNetWatchedNullSlot(
                                    SlotKey: $"static:{slotAddr:X}:{cleanName}",
                                    OwnerTypeName: type.Name ?? shortType,
                                    FieldName: cleanName,
                                    DeclaredTypeName: sf.Type?.Name ?? "",
                                    BindingKind: DotNetBindingKind.StaticScalar,
                                    RootSlotAddress: slotAddr,
                                    ParentChain: [],
                                    DirectObjectAddress: 0,
                                    ExpectedMethodTable: 0,
                                    FieldOffset: 0));
                            }
                            continue;
                        }
                        if (!IsValidManagedPointer(objAddr))
                            continue;
                        ClrObject rootObj;
                        try { rootObj = runtime.Heap.GetObject(objAddr); }
                        catch { continue; }
                        if (!rootObj.IsValid || rootObj.IsNull || rootObj.Type == null) continue;
                        if (rootObj.Type.IsFree || rootObj.Type.IsString || IsDelegateType(rootObj.Type)) continue;
                        if (IsStaticCatalogOrPlumbingBranch(cleanName, rootObj.Type.Name)) continue;
                        if (IsStaticReadOnlyCatalogCollection(cleanName, rootObj.Type.Name)) continue;

                        // Confirm the live process currently has the exact MethodTable at objAddr before recording.
                        if (!TryReadLiveU64(liveSource, objAddr, out ulong liveMt) || liveMt != rootObj.Type.MethodTable)
                            continue;

                        // Static managed scalar wrapper (e.g. static NetInt / ReactiveProperty<int>): bind directly as a scalar field!
                        if (TryInspectManagedScalarWrapper(rootObj, liveSource, out string wrapScalarType, out int wrapByteSize,
                            out int wrapValOff, out ulong wrapValAddr, out var wrapMirrors))
                        {
                            if (!IsSentinelMaxScalarValue(liveSource, wrapValAddr, wrapScalarType))
                            {
                                string semanticName = UnwrapWrapperMemberName(cleanName);
                                int wScore = ScoreField(semanticName, shortType, wrapScalarType, isRooted: true, ownerTypeName: type.Name) + 12;
                                if (wScore >= 0)
                                {
                                    if (!staticScalarFieldsByType.TryGetValue(type.Name!, out var wList))
                                    {
                                        wList = [];
                                        staticScalarFieldsByType[type.Name!] = wList;
                                    }
                                    wList.Add(new DotNetScalarCandidate(
                                        Name: $"clr.{shortType}.{cleanName}",
                                        SourceName: semanticName,
                                        ValueType: wrapScalarType,
                                        ByteSize: wrapByteSize,
                                        BindingKind: DotNetBindingKind.RootedChain,
                                        StaticFieldAddress: 0,
                                        RootSlotAddress: slotAddr,
                                        Chain: [new DotNetPointerHop(liveMt, NextFieldOffset: -1)],
                                        DirectObjectAddress: 0,
                                        DirectExpectedMethodTable: 0,
                                        LeafFieldOffset: wrapValOff,
                                        FieldScore: wScore,
                                        OriginTag: "静态包装标量",
                                        LabelPrefix: shortType,
                                        SiblingMirrorOffsets: wrapMirrors.Count > 0 ? wrapMirrors : null));
                                }
                            }
                            continue;
                        }

                        // Unwrap top-level static single-reference wrappers (e.g. static NetRef<Player> / NetRoot<GameState>)
                        IReadOnlyList<DotNetPointerHop> rootPrefixChain = [];
                        ClrObject effectiveRootObj = rootObj;
                        if (TryUnwrapManagedReferenceWrapper(runtime, liveSource, rootObj, out ClrObject unwrappedRoot, out int rootWrapOff))
                        {
                            rootPrefixChain = [new DotNetPointerHop(liveMt, NextFieldOffset: rootWrapOff)];
                            effectiveRootObj = unwrappedRoot;
                            if (IsStaticCatalogOrPlumbingBranch(cleanName, effectiveRootObj.Type?.Name)
                                || IsStaticReadOnlyCatalogCollection(cleanName, effectiveRootObj.Type?.Name))
                                continue;
                        }

                        bool rootIsCollection = effectiveRootObj.IsArray
                            || (effectiveRootObj.Type?.Name is { } rcn && rcn.StartsWith("System.Collections.", StringComparison.Ordinal));
                        bool isHoverMenuRoot = IsMenuHoverContainerField(cleanName);
                        if (!rootIsCollection && !isHoverMenuRoot && (effectiveRootObj.Type == null || !IsCandidateGameType(effectiveRootObj.Type)))
                            continue;
                        if (isHoverMenuRoot && effectiveRootObj.Type != null)
                        {
                            // Strictly 1-hop hover/selected item extraction from active menu (e.g. Game1.activeClickableMenu.hoveredItem)
                            // without traversing generic UI layout/render fields.
                            try
                            {
                                ulong menuMt = effectiveRootObj.Type.MethodTable;
                                foreach (var mf in effectiveRootObj.Type.Fields)
                                {
                                    if (!mf.IsObjectReference || mf.Name is not { Length: > 0 } mRaw) continue;
                                    string mClean = CleanFieldName(mRaw);
                                    if (!IsHoveredOrSelectedSlotName(mClean)) continue;
                                    ulong mfAddr = mf.GetAddress(effectiveRootObj.Address, interior: false);
                                    if (mfAddr < effectiveRootObj.Address || mfAddr - effectiveRootObj.Address > 0x4000UL) continue;
                                    int mOff = (int)(mfAddr - effectiveRootObj.Address);
                                    if (!TryReadLiveU64(liveSource, mfAddr, out ulong hoverAddr) || !IsValidManagedPointer(hoverAddr))
                                        continue;
                                    var hoverObj = runtime.Heap.GetObject(hoverAddr);
                                    if (!hoverObj.IsValid || hoverObj.IsNull || hoverObj.Type == null || !IsCandidateGameType(hoverObj.Type))
                                        continue;
                                    if (!TryReadLiveU64(liveSource, hoverAddr, out ulong hoverMt) || hoverMt != hoverObj.Type.MethodTable)
                                        continue;
                                    var hoverChain = AppendHop(rootPrefixChain, new DotNetPointerHop(menuMt, NextFieldOffset: mOff));
                                    var hoverOut = new List<DotNetScalarCandidate>(32);
                                    CollectObjectFields(
                                        runtime, liveSource, hoverObj,
                                        bindingKind: DotNetBindingKind.RootedChain,
                                        rootSlotAddress: slotAddr,
                                        prefixChain: hoverChain,
                                        namePrefix: $"clr.{shortType}.{cleanName}.{mClean}",
                                        labelPrefix: $"悬停 · {ShortTypeName(hoverObj.Type.Name ?? mClean)}",
                                        originTag: "当前悬停/选中",
                                        depth: 1,
                                        visited: new HashSet<ulong>(),
                                        output: hoverOut,
                                        watchedNullSlots: null,
                                        outputLimit: 24);
                                    if (hoverOut.Count > 0)
                                    {
                                        if (!staticScalarFieldsByType.TryGetValue(type.Name!, out var hList))
                                        {
                                            hList = [];
                                            staticScalarFieldsByType[type.Name!] = hList;
                                        }
                                        foreach (var hf in hoverOut)
                                            hList.Add(hf with { FieldScore = Math.Max(hf.FieldScore, 92) });
                                    }
                                }
                            }
                            catch { }
                            continue;
                        }

                        var extracted = new List<DotNetScalarCandidate>();
                        var objWatched = new List<DotNetWatchedNullSlot>();
                        var chainVisited = new HashSet<ulong>();
                        CollectObjectFields(
                            runtime, liveSource, effectiveRootObj,
                            bindingKind: DotNetBindingKind.RootedChain,
                            rootSlotAddress: slotAddr,
                            prefixChain: rootPrefixChain,
                            namePrefix: $"clr.{shortType}.{cleanName}",
                            labelPrefix: ShortTypeName(effectiveRootObj.Type?.Name ?? shortType),
                            originTag: "静态根链",
                            depth: 0,
                            visited: chainVisited,
                            output: extracted,
                            watchedNullSlots: objWatched,
                            outputLimit: MaxFieldsPerObject * 3);

                        if (extracted.Count > 0)
                        {
                            visitedRootedAddresses.Add(effectiveRootObj.Address);
                            string identity = $"{liveSource.StartTicks}:clr:static:{slotAddr:X}";
                            if (objWatched.Count > 0)
                                watchedByObjectIdentity[identity] = objWatched;
                            string objDisplay = $"{shortType}.{cleanName} ({ShortTypeName(effectiveRootObj.Type?.Name ?? shortType)})";
                            int objScore = ScoreObject(effectiveRootObj.Type?.Name ?? shortType, cleanName, extracted, isRooted: true) + 35;
                            objects.Add(new DotNetDiscoveredObject(
                                Identity: identity,
                                DisplayName: objDisplay,
                                TypeFullName: effectiveRootObj.Type?.Name ?? shortType,
                                RootKind: DotNetBindingKind.RootedChain,
                                PrimaryAddress: slotAddr,
                                PrimaryMethodTable: rootObj.Type.MethodTable,
                                ObjectScore: objScore,
                                Fields: FinalizeObjectFields(extracted)));
                        }
                    }
                }
            }
        }

        foreach (var kv in staticScalarFieldsByType)
        {
            string shortType = ShortTypeName(kv.Key);
            var trimmed = FinalizeObjectFields(kv.Value);
            if (trimmed.Count == 0) continue;
            int objScore = ScoreObject(kv.Key, shortType, trimmed, isRooted: true) + 25;
            objects.Add(new DotNetDiscoveredObject(
                Identity: $"{liveSource.StartTicks}:clr:statics:{kv.Key}",
                DisplayName: $"{shortType} (静态属性)",
                TypeFullName: kv.Key,
                RootKind: DotNetBindingKind.StaticScalar,
                PrimaryAddress: trimmed[0].StaticFieldAddress,
                PrimaryMethodTable: 0,
                ObjectScore: objScore,
                Fields: trimmed));
        }

        // ===== TIER C1: GCHandle-rooted live game objects (ALL Godot 4 C# Node scripts!) =====
        var perTypeCounter = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var obj in objects)
            perTypeCounter[obj.TypeFullName] = perTypeCounter.GetValueOrDefault(obj.TypeFullName) + 1;

        var handleCandidates = new List<(ClrHandle Handle, ClrObject Obj, int Priority)>();
        try
        {
            foreach (var handle in runtime.EnumerateHandles())
            {
                if (++scannedHandles > MaxHandlesScan) break;
                if (!handle.Object.IsValid || handle.Object.IsNull) continue;
                var obj = handle.Object;
                if (obj.Type == null || !IsCandidateGameType(obj.Type)) continue;
                if (visitedRootedAddresses.Contains(obj.Address)) continue;
                int pri = ScoreTypeNamePriority(obj.Type.Name ?? "") + (handle.IsStrong ? 12 : 4);
                if (pri < -20) continue;
                handleCandidates.Add((handle, obj, pri));
            }
        }
        catch { }

        int c1Added = 0;
        foreach (var (handle, obj, _) in handleCandidates.OrderByDescending(x => x.Priority))
        {
            string fullType = obj.Type!.Name ?? "Object";
            if (visitedRootedAddresses.Contains(obj.Address)) continue;
            if (perTypeCounter.GetValueOrDefault(fullType) >= MaxInstancesPerType) continue;
            if (!TryReadLiveU64(liveSource, obj.Address, out ulong liveMt) || liveMt != obj.Type.MethodTable)
                continue;

            // Verify live strong GCHandle table slot directly stores obj.Address (weak handles can be recycled/cleared).
            bool verifiedHandleSlot = handle.IsStrong
                && handle.Address >= 0x10000UL
                && TryReadLiveU64(liveSource, handle.Address, out ulong slotPtr)
                && slotPtr == obj.Address;

            string shortType = ShortTypeName(fullType);
            var extracted = new List<DotNetScalarCandidate>();
            var objWatched = new List<DotNetWatchedNullSlot>();
            var visited = new HashSet<ulong>();
            CollectObjectFields(
                runtime, liveSource, obj,
                bindingKind: verifiedHandleSlot ? DotNetBindingKind.RootedChain : DotNetBindingKind.DirectHeapObject,
                rootSlotAddress: verifiedHandleSlot ? handle.Address : 0,
                prefixChain: [],
                namePrefix: $"clr.{shortType}",
                labelPrefix: shortType,
                originTag: verifiedHandleSlot ? "GCHandle 根链" : "托管实例",
                depth: 0,
                visited: visited,
                output: extracted,
                watchedNullSlots: objWatched,
                outputLimit: MaxFieldsPerObject * 3);

            if (extracted.Count == 0) continue;
            visitedRootedAddresses.Add(obj.Address);
            perTypeCounter[fullType] = perTypeCounter.GetValueOrDefault(fullType) + 1;

            int objScore = ScoreObject(fullType, shortType, extracted, isRooted: verifiedHandleSlot)
                + (verifiedHandleSlot ? 24 : 8);
            string idSuffix = verifiedHandleSlot ? $"gch:{handle.Address:X}" : $"obj:{obj.Address:X}";
            string identity = $"{liveSource.StartTicks}:clr:{idSuffix}";
            if (objWatched.Count > 0)
                watchedByObjectIdentity[identity] = objWatched;
            objects.Add(new DotNetDiscoveredObject(
                Identity: identity,
                DisplayName: $"{shortType} (#{perTypeCounter[fullType]})",
                TypeFullName: fullType,
                RootKind: verifiedHandleSlot ? DotNetBindingKind.RootedChain : DotNetBindingKind.DirectHeapObject,
                PrimaryAddress: verifiedHandleSlot ? handle.Address : obj.Address,
                PrimaryMethodTable: obj.Type.MethodTable,
                ObjectScore: objScore,
                Fields: FinalizeObjectFields(extracted)));

            if (++c1Added >= 96) break;
        }

        // ===== TIER C2: Bounded Gen2/LOH/Live Heap Scan for unrooted gameplay objects =====
        int richNumericObjects = objects.Count(o => o.Fields.Count(f => f.ValueType != "Bool") >= 3);
        if (runtime.Heap.CanWalkHeap && richNumericObjects < 8)
        {
            var sw = Stopwatch.StartNew();
            var heapCandidates = new List<(ClrObject Obj, int Priority)>();
            try
            {
                foreach (var obj in runtime.Heap.EnumerateObjects())
                {
                    if (++scannedHeap > MaxHeapScanObjects || sw.ElapsedMilliseconds > HeapScanTimeBudgetMs)
                        break;
                    if (!obj.IsValid || obj.IsNull || obj.IsFree) continue;
                    if (obj.Type == null || !IsCandidateGameType(obj.Type)) continue;
                    if (visitedRootedAddresses.Contains(obj.Address)) continue;

                    var seg = runtime.Heap.GetSegmentByAddress(obj.Address);
                    Generation gen = seg != null ? seg.GetGeneration(obj.Address) : Generation.Unknown;
                    int genBonus = gen switch
                    {
                        Generation.Generation2 or Generation.Large or Generation.Pinned or Generation.Frozen => 14,
                        Generation.Generation1 => 6,
                        _ => 0
                    };
                    int pri = ScoreTypeNamePriority(obj.Type.Name ?? "") + genBonus;
                    if (pri < 0) continue;
                    heapCandidates.Add((obj, pri));
                }
            }
            catch { }

            int c2Added = 0;
            foreach (var (obj, genPri) in heapCandidates.OrderByDescending(x => x.Priority))
            {
                string fullType = obj.Type!.Name ?? "Object";
                if (visitedRootedAddresses.Contains(obj.Address)) continue;
                if (perTypeCounter.GetValueOrDefault(fullType) >= MaxInstancesPerType) continue;
                if (!TryReadLiveU64(liveSource, obj.Address, out ulong liveMt) || liveMt != obj.Type.MethodTable)
                    continue;

                string shortType = ShortTypeName(fullType);
                var extracted = new List<DotNetScalarCandidate>();
                var objWatched = new List<DotNetWatchedNullSlot>();
                var visited = new HashSet<ulong>();
                CollectObjectFields(
                    runtime, liveSource, obj,
                    bindingKind: DotNetBindingKind.DirectHeapObject,
                    rootSlotAddress: 0,
                    prefixChain: [],
                    namePrefix: $"clr.{shortType}",
                    labelPrefix: shortType,
                    originTag: "托管堆实例",
                    depth: 0,
                    visited: visited,
                    output: extracted,
                    watchedNullSlots: objWatched,
                    outputLimit: MaxFieldsPerObject * 3);

                if (extracted.Count == 0) continue;
                visitedRootedAddresses.Add(obj.Address);
                perTypeCounter[fullType] = perTypeCounter.GetValueOrDefault(fullType) + 1;

                int objScore = ScoreObject(fullType, shortType, extracted, isRooted: false) + Math.Min(14, genPri);
                string identity = $"{liveSource.StartTicks}:clr:obj:{obj.Address:X}";
                if (objWatched.Count > 0)
                    watchedByObjectIdentity[identity] = objWatched;
                objects.Add(new DotNetDiscoveredObject(
                    Identity: identity,
                    DisplayName: $"{shortType} (#{perTypeCounter[fullType]})",
                    TypeFullName: fullType,
                    RootKind: DotNetBindingKind.DirectHeapObject,
                    PrimaryAddress: obj.Address,
                    PrimaryMethodTable: obj.Type.MethodTable,
                    ObjectScore: objScore,
                    Fields: DeduplicateAndTrimFields(extracted)));

                if (++c2Added >= 64) break;
            }
        }

        var sortedCandidates = objects
            .OrderByDescending(o => o.ObjectScore)
            .ThenByDescending(o => o.Fields.Count)
            .ToArray();

        // Deduplicate sibling objects that merely mirror >=70% of an already-ranked superior object's field leaves.
        var keptObjects = new List<DotNetDiscoveredObject>(Math.Min(MaxObjects, sortedCandidates.Length));
        var keptFieldSets = new List<HashSet<string>>(MaxObjects);
        foreach (var candidate in sortedCandidates)
        {
            if (keptObjects.Count >= MaxObjects) break;
            var leafSig = candidate.Fields
                .Select(static f => $"{f.ValueType}:{f.LeafFieldOffset}:{f.SourceName}")
                .ToHashSet(StringComparer.Ordinal);
            bool duplicateMirror = false;
            if (leafSig.Count >= 6)
            {
                foreach (var existing in keptFieldSets)
                {
                    int overlap = leafSig.Count(existing.Contains);
                    if (overlap * 10 >= leafSig.Count * 7)
                    {
                        duplicateMirror = true;
                        break;
                    }
                }
            }
            if (duplicateMirror) continue;
            keptObjects.Add(candidate);
            keptFieldSets.Add(leafSig);
        }
        var rankedObjects = keptObjects.ToArray();

        // Merge high-value static world-clock & built-in-cheat scalars (e.g. Game1.timeOfDay, Game1.gameTimeInterval,
        // TimeManager.dayTime, CheatManager.freeBuild) into the #1 primary player/game object so players immediately
        // get one-click Freeze Time & built-in switches on first connect without hunting through secondary objects.
        if (rankedObjects.Length > 0 && staticScalarFieldsByType.Count > 0)
        {
            var primaryObj = rankedObjects[0];
            var existingNames = primaryObj.Fields.Select(static f => f.Name).ToHashSet(StringComparer.Ordinal);
            var existingSourceNames = primaryObj.Fields.Select(static f => f.SourceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string primaryRootPrefix = primaryObj.DisplayName.IndexOf('.') is int dotIdx && dotIdx > 0
                ? primaryObj.DisplayName[..dotIdx]
                : "";
            var promotedStaticFields = new List<DotNetScalarCandidate>(8);
            foreach (var kv in staticScalarFieldsByType)
            {
                string stShort = ShortTypeName(kv.Key);
                bool sameDeclaringRoot = primaryRootPrefix.Length > 0
                    && string.Equals(stShort, primaryRootPrefix, StringComparison.OrdinalIgnoreCase);
                foreach (var sf in kv.Value)
                {
                    if (promotedStaticFields.Count >= 8) break;
                    if (existingNames.Contains(sf.Name) || existingSourceNames.Contains(sf.SourceName)) continue;
                    string tok = EngineFieldNames.GameplayToken(sf.SourceName);
                    bool isWorldClock = tok is ("timeofday" or "gametimeinterval" or "daytime" or "worldtime"
                        or "clocktime" or "dayprogress" or "daytimer" or "wavetimer" or "remainingtime"
                        or "timeleft" or "countdown" or "dayofmonth" or "currentday");
                    bool isBuiltInSwitch = sf.ValueType == "Bool" && BuiltInGameplayToggleNames.Contains(tok);
                    bool isHoverSelected = sf.OriginTag.StartsWith("当前悬停/选中", StringComparison.Ordinal);
                    if (!isWorldClock && !isBuiltInSwitch && !isHoverSelected) continue;
                    if (!sameDeclaringRoot && !isBuiltInSwitch && !isWorldClock && !isHoverSelected) continue;
                    promotedStaticFields.Add(sf with { FieldScore = Math.Max(sf.FieldScore, isWorldClock ? 96 : isHoverSelected ? 94 : 88) });
                    existingNames.Add(sf.Name);
                    existingSourceNames.Add(sf.SourceName);
                }
            }
            if (promotedStaticFields.Count > 0)
            {
                var merged = new List<DotNetScalarCandidate>(primaryObj.Fields.Count + promotedStaticFields.Count);
                merged.AddRange(primaryObj.Fields);
                merged.AddRange(promotedStaticFields);
                rankedObjects[0] = primaryObj with { Fields = merged };
            }
        }

        var watchedSlots = new List<DotNetWatchedNullSlot>(MaxWatchedNullSlots);
        var watchedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var obj in rankedObjects)
        {
            if (watchedSlots.Count >= MaxWatchedNullSlots) break;
            if (!watchedByObjectIdentity.TryGetValue(obj.Identity, out var slots)) continue;
            foreach (var slot in slots)
            {
                if (watchedSlots.Count >= MaxWatchedNullSlots) break;
                if (watchedKeys.Add(slot.SlotKey))
                    watchedSlots.Add(slot);
            }
        }
        foreach (var slot in staticWatchedNullSlots)
        {
            if (watchedSlots.Count >= MaxWatchedNullSlots) break;
            if (watchedKeys.Add(slot.SlotKey))
                watchedSlots.Add(slot);
        }

        CollectClrInventories(runtime, liveSource, rankedObjects, out var inventoryItems, out var watchedCounters);

        return new DotNetClrDiscoveryResult(
            InstallInfo: install,
            Objects: rankedObjects,
            ScannedModules: scannedModules,
            ScannedStaticRoots: scannedStaticRoots,
            ScannedHandles: scannedHandles,
            ScannedHeapObjects: scannedHeap,
            UsedPssSnapshot: usedPss,
            WatchedNullChildSlots: watchedSlots,
            InventoryItems: inventoryItems,
            WatchedInventoryCounters: watchedCounters);
    }

    static void CollectObjectFields(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject obj,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string namePrefix,
        string labelPrefix,
        string originTag,
        int depth,
        HashSet<ulong> visited,
        List<DotNetScalarCandidate> output,
        List<DotNetWatchedNullSlot>? watchedNullSlots = null,
        int outputLimit = MaxFieldsPerObject * 2)
    {
        if (depth > MaxChainDepth || output.Count >= outputLimit) return;
        if (!obj.IsValid || obj.IsNull || obj.Type == null) return;
        if (!visited.Add(obj.Address)) return;

        ulong objMt = obj.Type.MethodTable;
        if (objMt == 0) return;

        // Handle top-level or nested T[] arrays of game objects (e.g., Players[])
        if (obj.IsArray && depth < MaxChainDepth)
        {
            ExpandObjectArray(runtime, liveSource, obj, bindingKind, rootSlotAddress, prefixChain,
                namePrefix, labelPrefix, originTag, depth, visited, output, watchedNullSlots, outputLimit: outputLimit);
            return;
        }

        // Handle System.Collections.* strictly via collection expanders (NEVER fall through to internal _count/_freeCount/_version fields!).
        if (obj.Type.Name is { } typeName && typeName.StartsWith("System.Collections.", StringComparison.Ordinal))
        {
            if (depth >= MaxChainDepth) return;
            if (typeName.StartsWith("System.Collections.Generic.List<", StringComparison.Ordinal))
            {
                ExpandGenericList(runtime, liveSource, obj, bindingKind, rootSlotAddress, prefixChain,
                    namePrefix, labelPrefix, originTag, depth, visited, output, watchedNullSlots, outputLimit);
            }
            else if (typeName.StartsWith("System.Collections.ObjectModel.ReadOnlyCollection<", StringComparison.Ordinal))
            {
                ExpandReadOnlyCollection(runtime, liveSource, obj, bindingKind, rootSlotAddress, prefixChain,
                    namePrefix, labelPrefix, originTag, depth, visited, output, watchedNullSlots, outputLimit);
            }
            else if (typeName.StartsWith("System.Collections.Generic.Dictionary<", StringComparison.Ordinal))
            {
                ExpandGenericDictionary(runtime, liveSource, obj, bindingKind, rootSlotAddress, prefixChain,
                    namePrefix, labelPrefix, originTag, depth, visited, output, watchedNullSlots, outputLimit);
            }
            else if (typeName.StartsWith("System.Collections.ObjectModel.ReadOnlyDictionary<", StringComparison.Ordinal))
            {
                ExpandReadOnlyDictionary(runtime, liveSource, obj, bindingKind, rootSlotAddress, prefixChain,
                    namePrefix, labelPrefix, originTag, depth, visited, output, watchedNullSlots, outputLimit);
            }
            return;
        }

        System.Collections.Immutable.ImmutableArray<ClrInstanceField> fields;
        try { fields = obj.Type.Fields; }
        catch { return; }
        if (fields.Length == 0) return;

        // Pass 1: scan all fields (bounded) to collect direct scalar + inline ValueType struct fields AND
        // discover child object references & combat/session null slots without early truncation starving child branches.
        string ownerTypeName = obj.Type.Name ?? labelPrefix;
        var directScalars = new List<DotNetScalarCandidate>();
        int directScalarCap = Math.Max(outputLimit, MaxFieldsPerObject * 2);
        List<(string CleanName, ulong ChildAddr, int OffsetFromObj, int Priority)>? childRefs = null;
        int scannedFields = 0;
        foreach (var field in fields)
        {
            if (++scannedFields > MaxFieldsPerObjectScan) break;
            if (field.Name is not { Length: > 0 } rawName) continue;
            string cleanName = CleanFieldName(rawName);
            if (IsNoiseName(cleanName)) continue;

            ulong fieldAddr;
            try { fieldAddr = field.GetAddress(obj.Address, interior: false); }
            catch { continue; }
            if (fieldAddr < obj.Address || fieldAddr - obj.Address > 0x10000UL) continue;
            int offsetFromObj = (int)(fieldAddr - obj.Address);

            if (TryMapScalarType(field.ElementType, out string scalarType, out int byteSize))
            {
                if (directScalars.Count >= directScalarCap) continue;
                if (IsSentinelMaxScalarValue(liveSource, fieldAddr, scalarType)) continue;
                if (cleanName.Equals("quantity", StringComparison.OrdinalIgnoreCase) && scalarType == "Int32"
                    && TryPeekLiveDouble(liveSource, fieldAddr, scalarType, byteSize, out double qv) && qv < 0)
                    continue;
                int score = ScoreField(cleanName, labelPrefix, scalarType, isRooted: bindingKind == DotNetBindingKind.RootedChain, ownerTypeName: ownerTypeName);
                if (score < -25) continue;

                var finalChain = AppendHop(prefixChain, new DotNetPointerHop(objMt, NextFieldOffset: -1));
                directScalars.Add(new DotNetScalarCandidate(
                    Name: $"{namePrefix}.{cleanName}",
                    SourceName: cleanName,
                    ValueType: scalarType,
                    ByteSize: byteSize,
                    BindingKind: bindingKind,
                    StaticFieldAddress: 0,
                    RootSlotAddress: rootSlotAddress,
                    Chain: bindingKind == DotNetBindingKind.RootedChain ? finalChain : [],
                    DirectObjectAddress: bindingKind == DotNetBindingKind.DirectHeapObject ? obj.Address : 0,
                    DirectExpectedMethodTable: bindingKind == DotNetBindingKind.DirectHeapObject ? objMt : 0,
                    LeafFieldOffset: offsetFromObj,
                    FieldScore: score,
                    OriginTag: originTag,
                    LabelPrefix: labelPrefix));
            }
            else if (field.IsValueType && field.Type != null && !field.Type.IsEnum && !field.Type.IsPrimitive)
            {
                if (directScalars.Count >= directScalarCap) continue;
                // Inline ValueType struct (e.g. System.Decimal, System.Numerics.BigInteger, StatValue { Base, Current })
                CollectInlineStructScalars(
                    liveSource, obj.Address, objMt, field, cleanName, bindingKind, rootSlotAddress, prefixChain,
                    $"{namePrefix}.{cleanName}", labelPrefix, $"{labelPrefix}.{cleanName}", originTag, directScalars, directScalarCap, ownerTypeName);
            }
            else if (field.IsObjectReference && depth < MaxChainDepth)
            {
                if (!TryReadLiveU64(liveSource, fieldAddr, out ulong childAddr))
                    continue;
                if (childAddr == 0)
                {
                    if (watchedNullSlots != null && watchedNullSlots.Count < MaxWatchedNullSlots
                        && (bindingKind == DotNetBindingKind.RootedChain || (bindingKind == DotNetBindingKind.DirectHeapObject && depth == 0))
                        && IsWatchedNullSlotCandidate(cleanName, field.Type?.Name))
                    {
                        string slotKey = FormatWatchedSlotKey(bindingKind, rootSlotAddress, prefixChain, obj.Address, objMt, offsetFromObj);
                        watchedNullSlots.Add(new DotNetWatchedNullSlot(
                            SlotKey: slotKey,
                            OwnerTypeName: ownerTypeName,
                            FieldName: cleanName,
                            DeclaredTypeName: field.Type?.Name ?? "",
                            BindingKind: bindingKind,
                            RootSlotAddress: bindingKind == DotNetBindingKind.RootedChain ? rootSlotAddress : 0,
                            ParentChain: bindingKind == DotNetBindingKind.RootedChain ? prefixChain.ToArray() : [],
                            DirectObjectAddress: bindingKind == DotNetBindingKind.DirectHeapObject ? obj.Address : 0,
                            ExpectedMethodTable: objMt,
                            FieldOffset: offsetFromObj));
                    }
                }
                else if (bindingKind == DotNetBindingKind.RootedChain && IsValidManagedPointer(childAddr))
                {
                    if (cleanName.Equals("parent", StringComparison.OrdinalIgnoreCase)
                        || cleanName.Equals("root", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (IsStaticCatalogOrPlumbingBranch(cleanName, field.Type?.Name))
                        continue;

                    // Transparently unwrap managed single-value scalar wrappers (e.g. NetInt, NetFloat, NetIntDelta,
                    // ReactiveProperty<T>, Bindable<T>, NetworkVariable<T>) directly in Pass 1 so wrapped vitals
                    // receive first-class field scoring & atomic sibling mirror sync without leaking wrapper plumbing!
                    ClrObject quickChild = default;
                    try { quickChild = runtime.Heap.GetObject(childAddr); }
                    catch { }
                    if (quickChild.IsValid && !quickChild.IsNull && quickChild.Type != null
                        && !quickChild.Type.IsFree && !quickChild.Type.IsString && !quickChild.IsArray
                        && !IsDelegateType(quickChild.Type)
                        && TryReadLiveU64(liveSource, childAddr, out ulong quickMt)
                        && quickMt == quickChild.Type.MethodTable)
                    {
                        if (TryInspectManagedScalarWrapper(quickChild, liveSource,
                            out string wrapScalarType, out int wrapByteSize, out int wrapValOff, out ulong wrapValAddr, out var wrapMirrors))
                        {
                            if (directScalars.Count < directScalarCap && !IsSentinelMaxScalarValue(liveSource, wrapValAddr, wrapScalarType))
                            {
                                string semanticName = UnwrapWrapperMemberName(cleanName);
                                int wScore = ScoreField(semanticName, labelPrefix, wrapScalarType, isRooted: true, ownerTypeName: ownerTypeName);
                                if (wScore >= -25)
                                {
                                    var wrapChain = AppendHop(
                                        AppendHop(prefixChain, new DotNetPointerHop(objMt, NextFieldOffset: offsetFromObj)),
                                        new DotNetPointerHop(quickMt, NextFieldOffset: -1));
                                    directScalars.Add(new DotNetScalarCandidate(
                                        Name: $"{namePrefix}.{cleanName}",
                                        SourceName: semanticName,
                                        ValueType: wrapScalarType,
                                        ByteSize: wrapByteSize,
                                        BindingKind: DotNetBindingKind.RootedChain,
                                        StaticFieldAddress: 0,
                                        RootSlotAddress: rootSlotAddress,
                                        Chain: wrapChain,
                                        DirectObjectAddress: 0,
                                        DirectExpectedMethodTable: 0,
                                        LeafFieldOffset: wrapValOff,
                                        FieldScore: wScore,
                                        OriginTag: originTag + " · 包装标量",
                                        LabelPrefix: labelPrefix,
                                        SiblingMirrorOffsets: wrapMirrors.Count > 0 ? wrapMirrors : null));
                                }
                            }
                            continue;
                        }
                        if (IsManagedStringWrapper(quickChild))
                            continue;
                    }

                    if (IsStaticReadOnlyCatalogCollection(cleanName, quickChild.Type?.Name ?? field.Type?.Name))
                        continue;

                    int refPriority = Math.Max(ScoreTypeNamePriority(cleanName), ScoreTypeNamePriority(quickChild.Type?.Name ?? field.Type?.Name ?? ""));
                    if (quickChild.IsValid && !quickChild.IsNull
                        && TryUnwrapManagedReferenceWrapper(runtime, liveSource, quickChild, out ClrObject peekTarget, out _))
                    {
                        refPriority = Math.Max(refPriority, ScoreTypeNamePriority(peekTarget.Type?.Name ?? "")) + 10;
                    }
                    if (IsWatchedNullSlotCandidate(cleanName, field.Type?.Name))
                        refPriority += 12;
                    childRefs ??= [];
                    childRefs.Add((cleanName, childAddr, offsetFromObj, refPriority));
                }
            }
        }

        if (directScalars.Count > 0)
        {
            int remaining = outputLimit - output.Count;
            if (remaining > 0)
            {
                int directTake = childRefs is { Count: > 0 } && remaining > 16
                    ? Math.Max(16, remaining - Math.Min(MaxFieldsPerChildBranch, remaining / 2))
                    : remaining;
                var keptDirect = DeduplicateAndTrimFields(directScalars, directTake);
                for (int i = 0; i < keptDirect.Count && output.Count < outputLimit; i++)
                    output.Add(keptDirect[i]);
            }
        }

        // Pass 2: recurse into child object references/collections with a per-child cap,
        // preserving priority combat/resource leaves before trimming each child branch.
        if (childRefs == null || output.Count >= outputLimit) return;
        foreach (var (cleanName, childAddr, offsetFromObj, _) in childRefs.OrderByDescending(c => c.Priority))
        {
            if (output.Count >= outputLimit) break;
            ClrObject child = runtime.Heap.GetObject(childAddr);
            if (!child.IsValid || child.IsNull || child.Type == null) continue;
            if (child.Type.IsFree || child.Type.IsString) continue;

            if (!TryReadLiveU64(liveSource, childAddr, out ulong childMt) || childMt != child.Type.MethodTable)
                continue;

            var nextChain = AppendHop(prefixChain, new DotNetPointerHop(objMt, NextFieldOffset: offsetFromObj));
            ClrObject targetChild = child;
            int nextDepth = depth + 1;
            if (TryUnwrapManagedReferenceWrapper(runtime, liveSource, child, out ClrObject unwrappedChild, out int wrapValOff))
            {
                if (nextChain.Count >= MaxChainDepth + 6) continue;
                nextChain = AppendHop(nextChain, new DotNetPointerHop(childMt, NextFieldOffset: wrapValOff));
                targetChild = unwrappedChild;
                // Unwrapping a transparent reference wrapper (e.g. NetRef<T>/NetRoot<T>) does not consume semantic depth.
                nextDepth = depth;
                if (targetChild.Type == null || targetChild.Type.IsFree || targetChild.Type.IsString || IsDelegateType(targetChild.Type))
                    continue;
                bool unwrappedIsCol = targetChild.IsArray
                    || (targetChild.Type.Name is { } ucn
                        && (ucn.StartsWith("System.Collections.Generic.List<", StringComparison.Ordinal)
                            || ucn.StartsWith("System.Collections.ObjectModel.ReadOnlyCollection<", StringComparison.Ordinal)
                            || ucn.StartsWith("System.Collections.Generic.Dictionary<", StringComparison.Ordinal)
                            || ucn.StartsWith("System.Collections.ObjectModel.ReadOnlyDictionary<", StringComparison.Ordinal)));
                if (!unwrappedIsCol && !IsCandidateGameType(targetChild.Type)) continue;
                if (IsStaticCatalogOrPlumbingBranch(cleanName, targetChild.Type.Name)
                    || IsStaticReadOnlyCatalogCollection(cleanName, targetChild.Type.Name))
                    continue;
            }
            else
            {
                bool isCollection = child.IsArray
                    || (child.Type.Name is { } cn
                        && (cn.StartsWith("System.Collections.Generic.List<", StringComparison.Ordinal)
                            || cn.StartsWith("System.Collections.ObjectModel.ReadOnlyCollection<", StringComparison.Ordinal)
                            || cn.StartsWith("System.Collections.Generic.Dictionary<", StringComparison.Ordinal)
                            || cn.StartsWith("System.Collections.ObjectModel.ReadOnlyDictionary<", StringComparison.Ordinal)));
                if (!isCollection && !IsCandidateGameType(child.Type)) continue;
                if (IsStaticCatalogOrPlumbingBranch(cleanName, child.Type.Name)
                    || IsStaticReadOnlyCatalogCollection(cleanName, child.Type.Name))
                    continue;
            }

            int perBranchBudget = depth <= 1 ? Math.Max(MaxFieldsPerChildBranch * 3, outputLimit) : MaxFieldsPerChildBranch;
            int branchCap = Math.Min(perBranchBudget, outputLimit - output.Count);
            if (branchCap <= 0) break;

            var childOut = new List<DotNetScalarCandidate>(branchCap * 2);
            bool childIsHoveredOrSelected = IsHoveredOrSelectedSlotName(cleanName);
            string childOrigin = childIsHoveredOrSelected ? "当前悬停/选中" : originTag;
            CollectObjectFields(
                runtime, liveSource, targetChild,
                bindingKind, rootSlotAddress, nextChain,
                namePrefix: $"{namePrefix}.{cleanName}",
                labelPrefix: childIsHoveredOrSelected ? $"选中 · {cleanName}" : $"{labelPrefix}.{cleanName}",
                originTag: childOrigin,
                depth: nextDepth,
                visited: visited,
                output: childOut,
                watchedNullSlots: watchedNullSlots,
                outputLimit: Math.Max(branchCap * 2, perBranchBudget));
            if (childOut.Count > 0)
            {
                var trimmedChild = DeduplicateAndTrimFields(childOut, branchCap);
                for (int i = 0; i < trimmedChild.Count && output.Count < outputLimit; i++)
                    output.Add(trimmedChild[i]);
            }
        }
    }

    static void CollectInlineStructScalars(
        IMemorySource liveSource,
        ulong ownerObjAddr,
        ulong ownerObjMt,
        ClrInstanceField structField,
        string cleanStructFieldName,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string namePrefix,
        string parentLabelPrefix,
        string labelPrefix,
        string originTag,
        List<DotNetScalarCandidate> output,
        int outputLimit = MaxFieldsPerObject * 2,
        string ownerTypeName = "")
    {
        var structType = structField.Type;
        if (structType == null || structType.Fields.Length is 0 or > 16) return;
        string stName = structType.Name ?? "";
        if (stName.StartsWith("System.DateTime", StringComparison.Ordinal)
            || stName.StartsWith("System.TimeSpan", StringComparison.Ordinal)
            || stName.StartsWith("System.Guid", StringComparison.Ordinal)
            || stName.StartsWith("Godot.Vector", StringComparison.Ordinal)
            || stName.StartsWith("Godot.Color", StringComparison.Ordinal)
            || stName.StartsWith("Godot.Transform", StringComparison.Ordinal)
            || stName.StartsWith("Godot.Rect", StringComparison.Ordinal)
            || stName.StartsWith("Microsoft.Xna.Framework.Vector", StringComparison.Ordinal)
            || stName.StartsWith("Microsoft.Xna.Framework.Color", StringComparison.Ordinal)
            || stName.StartsWith("Microsoft.Xna.Framework.Matrix", StringComparison.Ordinal)
            || stName.StartsWith("Microsoft.Xna.Framework.Rectangle", StringComparison.Ordinal))
            return;

        ulong structBase;
        try { structBase = structField.GetAddress(ownerObjAddr, interior: false); }
        catch { return; }

        // Guarded System.Numerics.BigInteger unpacking: ONLY expose inline Int32 _sign when _bits == null (8B zero guard).
        // Always return so _sign is never leaked unguarded through the generic loop below.
        if (string.Equals(stName, "System.Numerics.BigInteger", StringComparison.Ordinal))
        {
            TryCollectInlineBigInteger(
                liveSource, ownerObjAddr, ownerObjMt, structType, structBase, cleanStructFieldName,
                bindingKind, rootSlotAddress, prefixChain, namePrefix, parentLabelPrefix, originTag, output, outputLimit, ownerTypeName);
            return;
        }

        // Guarded System.Decimal unpacking: verify sign=0, _hi32=0, scale in 0..3, pin _flags/_hi32 (and _mid32 if present)
        // via InlineGuards, and attach transparent EditScale = 10^-scale with NonNegativeOnly write protection.
        if (string.Equals(stName, "System.Decimal", StringComparison.Ordinal))
        {
            TryCollectInlineDecimal(
                liveSource, ownerObjAddr, ownerObjMt, structType, structBase, cleanStructFieldName,
                bindingKind, rootSlotAddress, prefixChain, namePrefix, parentLabelPrefix, originTag, output, outputLimit, ownerTypeName);
            return;
        }

        foreach (var sub in structType.Fields)
        {
            if (output.Count >= outputLimit) break;
            if (sub.Name is not { Length: > 0 } rawSub) continue;
            string cleanSub = CleanFieldName(rawSub);
            if (IsNoiseName(cleanSub)) continue;
            if (!TryMapScalarType(sub.ElementType, out string scalarType, out int byteSize)) continue;

            ulong leafAddr;
            try { leafAddr = sub.GetAddress(structBase, interior: true); }
            catch { continue; }
            if (leafAddr < ownerObjAddr || leafAddr - ownerObjAddr > 0x10000UL) continue;
            int leafOffset = (int)(leafAddr - ownerObjAddr);

            int score = ScoreField(cleanSub, labelPrefix, scalarType, isRooted: bindingKind == DotNetBindingKind.RootedChain, ownerTypeName: ownerTypeName);
            if (score < -25) continue;

            var finalChain = AppendHop(prefixChain, new DotNetPointerHop(ownerObjMt, NextFieldOffset: -1));
            output.Add(new DotNetScalarCandidate(
                Name: $"{namePrefix}.{cleanSub}",
                SourceName: cleanSub,
                ValueType: scalarType,
                ByteSize: byteSize,
                BindingKind: bindingKind,
                StaticFieldAddress: 0,
                RootSlotAddress: rootSlotAddress,
                Chain: bindingKind == DotNetBindingKind.RootedChain ? finalChain : [],
                DirectObjectAddress: bindingKind == DotNetBindingKind.DirectHeapObject ? ownerObjAddr : 0,
                DirectExpectedMethodTable: bindingKind == DotNetBindingKind.DirectHeapObject ? ownerObjMt : 0,
                LeafFieldOffset: leafOffset,
                FieldScore: score,
                OriginTag: originTag,
                LabelPrefix: labelPrefix));
        }
    }

    static bool TryReadLiveU32(IMemorySource liveSource, ulong addr, out uint value)
    {
        value = 0;
        byte[] buf = new byte[4];
        if (!liveSource.Read(addr, buf, 4)) return false;
        value = BinaryPrimitives.ReadUInt32LittleEndian(buf);
        return true;
    }

    static void TryCollectInlineBigInteger(
        IMemorySource liveSource,
        ulong ownerObjAddr,
        ulong ownerObjMt,
        ClrType structType,
        ulong structBase,
        string cleanStructFieldName,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string namePrefix,
        string parentLabelPrefix,
        string originTag,
        List<DotNetScalarCandidate> output,
        int outputLimit,
        string ownerTypeName)
    {
        if (output.Count >= outputLimit) return;
        ClrInstanceField? signField = null;
        ClrInstanceField? bitsField = null;
        foreach (var sub in structType.Fields)
        {
            if (sub.Name == "_sign" && sub.ElementType == ClrElementType.Int32) signField = sub;
            else if (sub.Name == "_bits" && sub.IsObjectReference) bitsField = sub;
        }
        if (signField == null || bitsField == null) return;

        ulong signAddr, bitsAddr;
        try
        {
            signAddr = signField.GetAddress(structBase, interior: true);
            bitsAddr = bitsField.GetAddress(structBase, interior: true);
        }
        catch { return; }
        if (signAddr < ownerObjAddr || signAddr - ownerObjAddr > 0x10000UL
            || bitsAddr < ownerObjAddr || bitsAddr - ownerObjAddr > 0x10000UL)
            return;

        // Strict inline-Int32 invariant: only bind when _bits == null and _sign != int.MinValue.
        if (!TryReadLiveU64(liveSource, bitsAddr, out ulong bitsPtr) || bitsPtr != 0UL) return;
        if (!TryReadLiveU32(liveSource, signAddr, out uint signRaw) || unchecked((int)signRaw) == int.MinValue) return;

        int score = ScoreField(cleanStructFieldName, parentLabelPrefix, "Int32", isRooted: bindingKind == DotNetBindingKind.RootedChain, ownerTypeName: ownerTypeName);
        if (score < -25) return;

        int signOffset = (int)(signAddr - ownerObjAddr);
        int bitsOffset = (int)(bitsAddr - ownerObjAddr);
        var finalChain = AppendHop(prefixChain, new DotNetPointerHop(ownerObjMt, NextFieldOffset: -1));
        output.Add(new DotNetScalarCandidate(
            Name: namePrefix,
            SourceName: cleanStructFieldName,
            ValueType: "Int32",
            ByteSize: 4,
            BindingKind: bindingKind,
            StaticFieldAddress: 0,
            RootSlotAddress: rootSlotAddress,
            Chain: bindingKind == DotNetBindingKind.RootedChain ? finalChain : [],
            DirectObjectAddress: bindingKind == DotNetBindingKind.DirectHeapObject ? ownerObjAddr : 0,
            DirectExpectedMethodTable: bindingKind == DotNetBindingKind.DirectHeapObject ? ownerObjMt : 0,
            LeafFieldOffset: signOffset,
            FieldScore: score,
            OriginTag: originTag + " · BigInteger",
            LabelPrefix: parentLabelPrefix,
            EditScale: 1.0,
            NonNegativeOnly: false,
            ForbidInt32MinValue: true,
            InlineGuards: [new DotNetInlineGuard(bitsOffset, 0UL, 8)]));
    }

    static void TryCollectInlineDecimal(
        IMemorySource liveSource,
        ulong ownerObjAddr,
        ulong ownerObjMt,
        ClrType structType,
        ulong structBase,
        string cleanStructFieldName,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string namePrefix,
        string parentLabelPrefix,
        string originTag,
        List<DotNetScalarCandidate> output,
        int outputLimit,
        string ownerTypeName)
    {
        if (output.Count >= outputLimit) return;
        ClrInstanceField? flagsField = null;
        ClrInstanceField? hiField = null;
        ClrInstanceField? lo64Field = null;
        ClrInstanceField? lo32Field = null;
        ClrInstanceField? mid32Field = null;
        foreach (var sub in structType.Fields)
        {
            if (sub.Name is "_flags" or "flags") flagsField = sub;
            else if (sub.Name is "_hi32" or "hi") hiField = sub;
            else if (sub.Name == "_lo64") lo64Field = sub;
            else if (sub.Name is "_lo32" or "lo") lo32Field = sub;
            else if (sub.Name is "_mid32" or "mid") mid32Field = sub;
        }
        if (flagsField == null || hiField == null) return;

        ulong flagsAddr, hiAddr;
        try
        {
            flagsAddr = flagsField.GetAddress(structBase, interior: true);
            hiAddr = hiField.GetAddress(structBase, interior: true);
        }
        catch { return; }
        if (flagsAddr < ownerObjAddr || flagsAddr - ownerObjAddr > 0x10000UL
            || hiAddr < ownerObjAddr || hiAddr - ownerObjAddr > 0x10000UL)
            return;

        if (!TryReadLiveU32(liveSource, flagsAddr, out uint flagsRaw)
            || !TryReadLiveU32(liveSource, hiAddr, out uint hiRaw)
            || hiRaw != 0u)
            return;

        // Require non-negative (bit 31 == 0), no reserved flags bits, and decimal scale in 0..3.
        if ((flagsRaw & 0x80000000u) != 0u || (flagsRaw & ~0x00FF0000u) != 0u) return;
        int scale = (int)((flagsRaw >> 16) & 0xFFu);
        double editScale = scale switch { 0 => 1.0, 1 => 0.1, 2 => 0.01, 3 => 0.001, _ => 0.0 };
        if (editScale <= 0.0) return;

        int flagsOffset = (int)(flagsAddr - ownerObjAddr);
        int hiOffset = (int)(hiAddr - ownerObjAddr);
        string valueType;
        int byteSize;
        int leafOffset;
        DotNetInlineGuard[] inlineGuards;

        if (lo64Field != null)
        {
            ulong lo64Addr;
            try { lo64Addr = lo64Field.GetAddress(structBase, interior: true); }
            catch { return; }
            if (lo64Addr < ownerObjAddr || lo64Addr - ownerObjAddr > 0x10000UL) return;
            if (!TryReadLiveU64(liveSource, lo64Addr, out ulong lo64Raw) || lo64Raw > (ulong)long.MaxValue) return;
            valueType = "Int64";
            byteSize = 8;
            leafOffset = (int)(lo64Addr - ownerObjAddr);
            inlineGuards = [new DotNetInlineGuard(flagsOffset, flagsRaw, 4), new DotNetInlineGuard(hiOffset, 0UL, 4)];
        }
        else if (lo32Field != null && mid32Field != null)
        {
            ulong lo32Addr, mid32Addr;
            try
            {
                lo32Addr = lo32Field.GetAddress(structBase, interior: true);
                mid32Addr = mid32Field.GetAddress(structBase, interior: true);
            }
            catch { return; }
            if (lo32Addr < ownerObjAddr || lo32Addr - ownerObjAddr > 0x10000UL
                || mid32Addr < ownerObjAddr || mid32Addr - ownerObjAddr > 0x10000UL)
                return;
            if (!TryReadLiveU32(liveSource, mid32Addr, out uint midRaw) || midRaw != 0u) return;
            if (!TryReadLiveU32(liveSource, lo32Addr, out uint loRaw) || loRaw > (uint)int.MaxValue) return;
            valueType = "Int32";
            byteSize = 4;
            leafOffset = (int)(lo32Addr - ownerObjAddr);
            int midOffset = (int)(mid32Addr - ownerObjAddr);
            inlineGuards = [
                new DotNetInlineGuard(flagsOffset, flagsRaw, 4),
                new DotNetInlineGuard(hiOffset, 0UL, 4),
                new DotNetInlineGuard(midOffset, 0UL, 4)
            ];
        }
        else
        {
            return;
        }

        int score = ScoreField(cleanStructFieldName, parentLabelPrefix, valueType, isRooted: bindingKind == DotNetBindingKind.RootedChain, ownerTypeName: ownerTypeName);
        if (score < -25) return;

        var finalChain = AppendHop(prefixChain, new DotNetPointerHop(ownerObjMt, NextFieldOffset: -1));
        output.Add(new DotNetScalarCandidate(
            Name: namePrefix,
            SourceName: cleanStructFieldName,
            ValueType: valueType,
            ByteSize: byteSize,
            BindingKind: bindingKind,
            StaticFieldAddress: 0,
            RootSlotAddress: rootSlotAddress,
            Chain: bindingKind == DotNetBindingKind.RootedChain ? finalChain : [],
            DirectObjectAddress: bindingKind == DotNetBindingKind.DirectHeapObject ? ownerObjAddr : 0,
            DirectExpectedMethodTable: bindingKind == DotNetBindingKind.DirectHeapObject ? ownerObjMt : 0,
            LeafFieldOffset: leafOffset,
            FieldScore: score,
            OriginTag: originTag + " · Decimal",
            LabelPrefix: parentLabelPrefix,
            EditScale: editScale,
            NonNegativeOnly: true,
            ForbidInt32MinValue: false,
            InlineGuards: inlineGuards));
    }

    static void ExpandReadOnlyCollection(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject rocObj,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string namePrefix,
        string labelPrefix,
        string originTag,
        int depth,
        HashSet<ulong> visited,
        List<DotNetScalarCandidate> output,
        List<DotNetWatchedNullSlot>? watchedNullSlots = null,
        int outputLimit = MaxFieldsPerObject * 2)
    {
        if (rocObj.Type == null || prefixChain.Count >= MaxChainDepth + 6) return;
        ClrInstanceField? listField = rocObj.Type.Fields.FirstOrDefault(f => f.Name == "list");
        if (listField == null) return;
        ulong listFieldAddr;
        try { listFieldAddr = listField.GetAddress(rocObj.Address, interior: false); }
        catch { return; }
        if (listFieldAddr < rocObj.Address || listFieldAddr - rocObj.Address > 0x10000UL) return;
        int listOffset = (int)(listFieldAddr - rocObj.Address);
        if (!TryReadLiveU64(liveSource, listFieldAddr, out ulong innerAddr) || !IsValidManagedPointer(innerAddr)) return;
        ClrObject innerObj;
        try { innerObj = runtime.Heap.GetObject(innerAddr); }
        catch { return; }
        if (!innerObj.IsValid || innerObj.IsNull || innerObj.Type == null) return;
        if (!TryReadLiveU64(liveSource, innerAddr, out ulong innerMt) || innerMt != innerObj.Type.MethodTable) return;
        var nextChain = AppendHop(prefixChain, new DotNetPointerHop(rocObj.Type.MethodTable, NextFieldOffset: listOffset));
        CollectObjectFields(runtime, liveSource, innerObj, bindingKind, rootSlotAddress, nextChain,
            namePrefix, labelPrefix, originTag, depth, visited, output, watchedNullSlots, outputLimit);
    }

    static void ExpandGenericList(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject listObj,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string namePrefix,
        string labelPrefix,
        string originTag,
        int depth,
        HashSet<ulong> visited,
        List<DotNetScalarCandidate> output,
        List<DotNetWatchedNullSlot>? watchedNullSlots = null,
        int outputLimit = MaxFieldsPerObject * 2)
    {
        if (listObj.Type == null || prefixChain.Count >= MaxChainDepth + 6) return;
        ClrInstanceField? itemsField = listObj.Type.Fields.FirstOrDefault(f => f.Name == "_items");
        ClrInstanceField? sizeField = listObj.Type.Fields.FirstOrDefault(f => f.Name == "_size");
        if (itemsField == null || sizeField == null) return;

        ulong itemsFieldAddr;
        ulong sizeAddr;
        try
        {
            itemsFieldAddr = itemsField.GetAddress(listObj.Address, interior: false);
            sizeAddr = sizeField.GetAddress(listObj.Address, interior: false);
        }
        catch { return; }
        if (itemsFieldAddr < listObj.Address || itemsFieldAddr - listObj.Address > 0x10000UL) return;
        if (sizeAddr < listObj.Address || sizeAddr - listObj.Address > 0x10000UL) return;
        int itemsOffset = (int)(itemsFieldAddr - listObj.Address);
        int sizeOffset = (int)(sizeAddr - listObj.Address);

        byte[] sb = new byte[4];
        if (!liveSource.Read(sizeAddr, sb, 4)) return;
        int liveSize = BinaryPrimitives.ReadInt32LittleEndian(sb);
        if (liveSize <= 0 || liveSize > 4096) return;
        int count = Math.Min(liveSize, MaxCollectionElements);

        if (!TryReadLiveU64(liveSource, itemsFieldAddr, out ulong arrayAddr) || !IsValidManagedPointer(arrayAddr))
            return;
        ClrObject arrayObj;
        try { arrayObj = runtime.Heap.GetObject(arrayAddr); }
        catch { return; }
        if (!arrayObj.IsValid || arrayObj.IsNull || !arrayObj.IsArray || arrayObj.Type == null) return;
        if (!TryReadLiveU64(liveSource, arrayAddr, out ulong arrMt) || arrMt != arrayObj.Type.MethodTable) return;

        var listChain = AppendHop(prefixChain, new DotNetPointerHop(
            listObj.Type.MethodTable, NextFieldOffset: itemsOffset, ListSizeFieldOffset: sizeOffset, MinListSize: 1));
        ExpandObjectArray(runtime, liveSource, arrayObj, bindingKind, rootSlotAddress, listChain,
            namePrefix, labelPrefix, originTag, depth, visited, output, watchedNullSlots,
            maxItems: count, outputLimit: outputLimit, listHopIndex: listChain.Count - 1);
    }

    static void ExpandObjectArray(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject arrayObj,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string namePrefix,
        string labelPrefix,
        string originTag,
        int depth,
        HashSet<ulong> visited,
        List<DotNetScalarCandidate> output,
        List<DotNetWatchedNullSlot>? watchedNullSlots = null,
        int maxItems = MaxCollectionElements,
        int outputLimit = MaxFieldsPerObject * 2,
        int listHopIndex = -1)
    {
        if (arrayObj.Type == null) return;
        if (arrayObj.Type.ComponentType is not { IsObjectReference: true }) return;
        ClrArray arr;
        int arrLen;
        try
        {
            arr = arrayObj.AsArray();
            arrLen = arr.Length;
        }
        catch { return; }
        if (arrLen <= 0 || arrLen > 4096) return;
        int take = Math.Min(arrLen, maxItems);

        for (int i = 0; i < take && output.Count < outputLimit; i++)
        {
            ulong elemSlotAddr;
            try { elemSlotAddr = arrayObj.Type.GetArrayElementAddress(arrayObj.Address, i); }
            catch { break; }
            if (elemSlotAddr < arrayObj.Address || elemSlotAddr - arrayObj.Address > 0x10000UL) continue;
            int elemOffset = (int)(elemSlotAddr - arrayObj.Address);

            if (!TryReadLiveU64(liveSource, elemSlotAddr, out ulong elemObjAddr) || !IsValidManagedPointer(elemObjAddr))
                continue;
            ClrObject elemObj = runtime.Heap.GetObject(elemObjAddr);
            if (!elemObj.IsValid || elemObj.IsNull || elemObj.Type == null) continue;
            if (!IsCandidateGameType(elemObj.Type)) continue;
            if (!TryReadLiveU64(liveSource, elemObjAddr, out ulong elemMt) || elemMt != elemObj.Type.MethodTable)
                continue;

            IReadOnlyList<DotNetPointerHop> elemPrefix = prefixChain;
            if (listHopIndex >= 0 && listHopIndex < prefixChain.Count)
            {
                var updated = prefixChain.ToArray();
                updated[listHopIndex] = updated[listHopIndex] with { MinListSize = i + 1 };
                elemPrefix = updated;
            }
            var nextChain = AppendHop(elemPrefix, new DotNetPointerHop(arrayObj.Type.MethodTable, NextFieldOffset: elemOffset, MinArrayLength: i + 1));
            string elemShort = ShortTypeName(elemObj.Type.Name ?? $"Item{i}");
            string? readableKey = ExtractReadableObjectKey(elemObj);
            string segName = !string.IsNullOrEmpty(readableKey) ? $"{namePrefix}[{readableKey}]" : $"{namePrefix}[{i}]";
            string segLabel = !string.IsNullOrEmpty(readableKey) ? $"{labelPrefix}.{readableKey}" : $"{labelPrefix}[{i}].{elemShort}";
            CollectObjectFields(
                runtime, liveSource, elemObj,
                bindingKind, rootSlotAddress, nextChain,
                namePrefix: segName,
                labelPrefix: segLabel,
                originTag: originTag,
                depth: depth + 1,
                visited: visited,
                output: output,
                watchedNullSlots: watchedNullSlots,
                outputLimit: outputLimit);
        }
    }

    static void ExpandReadOnlyDictionary(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject rodObj,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string namePrefix,
        string labelPrefix,
        string originTag,
        int depth,
        HashSet<ulong> visited,
        List<DotNetScalarCandidate> output,
        List<DotNetWatchedNullSlot>? watchedNullSlots = null,
        int outputLimit = MaxFieldsPerObject * 2)
    {
        if (rodObj.Type == null || prefixChain.Count >= MaxChainDepth + 6) return;
        ClrInstanceField? dictField = rodObj.Type.Fields.FirstOrDefault(f => f.Name is "m_dictionary" or "_dictionary");
        if (dictField == null) return;
        ulong dictFieldAddr;
        try { dictFieldAddr = dictField.GetAddress(rodObj.Address, interior: false); }
        catch { return; }
        if (dictFieldAddr < rodObj.Address || dictFieldAddr - rodObj.Address > 0x10000UL) return;
        int dictOffset = (int)(dictFieldAddr - rodObj.Address);
        if (!TryReadLiveU64(liveSource, dictFieldAddr, out ulong innerAddr) || !IsValidManagedPointer(innerAddr)) return;
        ClrObject innerObj;
        try { innerObj = runtime.Heap.GetObject(innerAddr); }
        catch { return; }
        if (!innerObj.IsValid || innerObj.IsNull || innerObj.Type == null) return;
        if (!TryReadLiveU64(liveSource, innerAddr, out ulong innerMt) || innerMt != innerObj.Type.MethodTable) return;
        var nextChain = AppendHop(prefixChain, new DotNetPointerHop(rodObj.Type.MethodTable, NextFieldOffset: dictOffset));
        CollectObjectFields(runtime, liveSource, innerObj, bindingKind, rootSlotAddress, nextChain,
            namePrefix, labelPrefix, originTag, depth, visited, output, watchedNullSlots, outputLimit);
    }

    static void ExpandGenericDictionary(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject dictObj,
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        string namePrefix,
        string labelPrefix,
        string originTag,
        int depth,
        HashSet<ulong> visited,
        List<DotNetScalarCandidate> output,
        List<DotNetWatchedNullSlot>? watchedNullSlots = null,
        int outputLimit = MaxFieldsPerObject * 2)
    {
        if (dictObj.Type == null || prefixChain.Count >= MaxChainDepth + 6) return;
        ClrInstanceField? entriesField = dictObj.Type.Fields.FirstOrDefault(f => f.Name is "_entries" or "entries");
        ClrInstanceField? countField = dictObj.Type.Fields.FirstOrDefault(f => f.Name is "_count" or "count");
        if (entriesField == null || countField == null) return;

        ulong entriesFieldAddr;
        ulong countAddr;
        try
        {
            entriesFieldAddr = entriesField.GetAddress(dictObj.Address, interior: false);
            countAddr = countField.GetAddress(dictObj.Address, interior: false);
        }
        catch { return; }
        if (entriesFieldAddr < dictObj.Address || entriesFieldAddr - dictObj.Address > 0x10000UL) return;
        if (countAddr < dictObj.Address || countAddr - dictObj.Address > 0x10000UL) return;
        int entriesOffset = (int)(entriesFieldAddr - dictObj.Address);
        int countOffset = (int)(countAddr - dictObj.Address);

        byte[] cntBuf = new byte[4];
        if (!liveSource.Read(countAddr, cntBuf, 4)) return;
        int liveCount = BinaryPrimitives.ReadInt32LittleEndian(cntBuf);
        if (liveCount <= 0 || liveCount > 4096) return;

        if (!TryReadLiveU64(liveSource, entriesFieldAddr, out ulong arrayAddr) || !IsValidManagedPointer(arrayAddr))
            return;
        ClrObject arrayObj;
        try { arrayObj = runtime.Heap.GetObject(arrayAddr); }
        catch { return; }
        if (!arrayObj.IsValid || arrayObj.IsNull || !arrayObj.IsArray || arrayObj.Type == null) return;
        if (!TryReadLiveU64(liveSource, arrayAddr, out ulong arrMt) || arrMt != arrayObj.Type.MethodTable) return;

        ClrArray arr;
        int arrLen;
        try
        {
            arr = arrayObj.AsArray();
            arrLen = arr.Length;
        }
        catch { return; }
        if (arrLen <= 0 || arrLen > 8192) return;

        var entryType = arrayObj.Type.ComponentType;
        if (entryType == null || !entryType.IsValueType) return;
        var nextF = entryType.Fields.FirstOrDefault(f => f.Name == "next");
        var keyF = entryType.Fields.FirstOrDefault(f => f.Name == "key");
        var valF = entryType.Fields.FirstOrDefault(f => f.Name == "value");
        if (nextF == null || keyF == null || valF == null) return;

        var dictHop = new DotNetPointerHop(dictObj.Type.MethodTable, NextFieldOffset: entriesOffset,
            ListSizeFieldOffset: countOffset, MinListSize: 1);
        var entriesPrefix = AppendHop(prefixChain, dictHop);

        int scanLimit = Math.Min(arrLen, liveCount);
        var activeEntries = new List<(int Index, int Priority, string KeyLabel, int NextOff, int KeyOff, ulong KeyBits, int KeySize, int ValOff, bool ValIsRef, ClrObject ValObj, string ScalarType, int ScalarSize)>();

        for (int i = 0; i < scanLimit && activeEntries.Count < MaxDictionaryElements * 3; i++)
        {
            ulong elemAddr;
            try { elemAddr = arrayObj.Type.GetArrayElementAddress(arrayObj.Address, i); }
            catch { break; }
            if (elemAddr < arrayObj.Address || elemAddr - arrayObj.Address > 0x40000UL) break;

            ulong nextAddr, keyAddr, valAddr;
            try
            {
                nextAddr = nextF.GetAddress(elemAddr, interior: true);
                keyAddr = keyF.GetAddress(elemAddr, interior: true);
                valAddr = valF.GetAddress(elemAddr, interior: true);
            }
            catch { continue; }
            if (nextAddr < arrayObj.Address || keyAddr < arrayObj.Address || valAddr < arrayObj.Address) continue;
            int nextOff = (int)(nextAddr - arrayObj.Address);
            int keyOff = (int)(keyAddr - arrayObj.Address);
            int valOff = (int)(valAddr - arrayObj.Address);

            byte[] nextBuf = new byte[4];
            if (!liveSource.Read(nextAddr, nextBuf, 4)) continue;
            int liveNext = BinaryPrimitives.ReadInt32LittleEndian(nextBuf);
            if (liveNext < -1) continue; // Free-list entry in .NET Core Dictionary<K,V>

            ulong keyBits = 0;
            int keySize = 0;
            string? keyLabel = null;
            if (keyF.IsObjectReference)
            {
                if (!TryReadLiveU64(liveSource, keyAddr, out ulong kPtr) || !IsValidManagedPointer(kPtr))
                    continue;
                keyBits = kPtr;
                keySize = 8;
                ClrObject kObj;
                try { kObj = runtime.Heap.GetObject(kPtr); }
                catch { continue; }
                keyLabel = ExtractReadableObjectKey(kObj);
            }
            else if (TryMapScalarType(keyF.ElementType, out string kt, out int ks) && ks is 4 or 8)
            {
                byte[] kb = new byte[ks];
                if (!liveSource.Read(keyAddr, kb, ks)) continue;
                keyBits = ks == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(kb) : BinaryPrimitives.ReadUInt32LittleEndian(kb);
                keySize = ks;
                keyLabel = ks == 8
                    ? (kt == "Int64" ? ((long)keyBits).ToString(CultureInfo.InvariantCulture) : keyBits.ToString(CultureInfo.InvariantCulture))
                    : (kt == "Int32" ? unchecked((int)keyBits).ToString(CultureInfo.InvariantCulture) : ((uint)keyBits).ToString(CultureInfo.InvariantCulture));
            }
            else continue;

            if (string.IsNullOrWhiteSpace(keyLabel)) keyLabel = $"k{i}";
            if (IsStaticCatalogOrPlumbingBranch(keyLabel, null)) continue;

            if (valF.IsObjectReference)
            {
                if (!TryReadLiveU64(liveSource, valAddr, out ulong vPtr) || !IsValidManagedPointer(vPtr))
                    continue;
                ClrObject vObj;
                try { vObj = runtime.Heap.GetObject(vPtr); }
                catch { continue; }
                if (!vObj.IsValid || vObj.IsNull || vObj.Type == null) continue;
                if (vObj.Type.IsFree || vObj.Type.IsString) continue;
                bool isCol = vObj.IsArray || (vObj.Type.Name is { } vn
                    && (vn.StartsWith("System.Collections.Generic.List<", StringComparison.Ordinal)
                        || vn.StartsWith("System.Collections.Generic.Dictionary<", StringComparison.Ordinal)
                        || vn.StartsWith("System.Collections.ObjectModel.ReadOnly", StringComparison.Ordinal)));
                if (!isCol && !IsCandidateGameType(vObj.Type)) continue;
                if (IsStaticCatalogOrPlumbingBranch(keyLabel, vObj.Type.Name)) continue;
                if (!TryReadLiveU64(liveSource, vPtr, out ulong vMt) || vMt != vObj.Type.MethodTable) continue;

                int pri = Math.Max(ScoreTypeNamePriority(keyLabel), ScoreTypeNamePriority(vObj.Type.Name ?? ""));
                activeEntries.Add((i, pri, keyLabel, nextOff, keyOff, keyBits, keySize, valOff, true, vObj, "", 0));
            }
            else if (TryMapScalarType(valF.ElementType, out string vst, out int vsz))
            {
                if (IsSentinelMaxScalarValue(liveSource, valAddr, vst)) continue;
                int pri = ScoreField(keyLabel, labelPrefix, vst, isRooted: bindingKind == DotNetBindingKind.RootedChain);
                if (pri < -25) continue;
                activeEntries.Add((i, pri, keyLabel, nextOff, keyOff, keyBits, keySize, valOff, false, default, vst, vsz));
            }
        }

        int processed = 0;
        foreach (var e in activeEntries.OrderByDescending(static x => x.Priority))
        {
            if (output.Count >= outputLimit || processed >= MaxDictionaryElements) break;
            processed++;

            if (e.ValIsRef)
            {
                var arrHop = new DotNetPointerHop(
                    arrayObj.Type.MethodTable,
                    NextFieldOffset: e.ValOff,
                    MinArrayLength: e.Index + 1,
                    EntryNextFieldOffset: e.NextOff,
                    EntryKeyFieldOffset: e.KeyOff,
                    ExpectedEntryKeyU64: e.KeyBits,
                    EntryKeyByteSize: e.KeySize);
                var nextChain = AppendHop(entriesPrefix, arrHop);
                CollectObjectFields(
                    runtime, liveSource, e.ValObj,
                    bindingKind, rootSlotAddress, nextChain,
                    namePrefix: $"{namePrefix}[{e.KeyLabel}]",
                    labelPrefix: $"{labelPrefix}.{e.KeyLabel}",
                    originTag: originTag,
                    depth: depth + 1,
                    visited: visited,
                    output: output,
                    watchedNullSlots: watchedNullSlots,
                    outputLimit: outputLimit);
            }
            else
            {
                var leafHop = new DotNetPointerHop(
                    arrayObj.Type.MethodTable,
                    NextFieldOffset: -1,
                    MinArrayLength: e.Index + 1,
                    EntryNextFieldOffset: e.NextOff,
                    EntryKeyFieldOffset: e.KeyOff,
                    ExpectedEntryKeyU64: e.KeyBits,
                    EntryKeyByteSize: e.KeySize);
                var finalChain = AppendHop(entriesPrefix, leafHop);
                output.Add(new DotNetScalarCandidate(
                    Name: $"{namePrefix}[{e.KeyLabel}]",
                    SourceName: e.KeyLabel,
                    ValueType: e.ScalarType,
                    ByteSize: e.ScalarSize,
                    BindingKind: bindingKind,
                    StaticFieldAddress: 0,
                    RootSlotAddress: rootSlotAddress,
                    Chain: bindingKind == DotNetBindingKind.RootedChain ? finalChain : [],
                    DirectObjectAddress: bindingKind == DotNetBindingKind.DirectHeapObject ? arrayObj.Address : 0,
                    DirectExpectedMethodTable: bindingKind == DotNetBindingKind.DirectHeapObject ? arrayObj.Type.MethodTable : 0,
                    LeafFieldOffset: e.ValOff,
                    FieldScore: Math.Max(e.Priority, 24),
                    OriginTag: originTag,
                    LabelPrefix: labelPrefix));
            }
        }
    }

    static string? ExtractReadableObjectKey(ClrObject obj)
    {
        if (!obj.IsValid || obj.IsNull || obj.Type == null) return null;
        if (obj.Type.IsString)
            return SanitizeKeySegment(obj.AsString(64));

        // 1. Direct string identity field (LocalId / Id / Name / Key)
        foreach (string fname in new[] { "<LocalId>k__BackingField", "LocalId", "_localId", "<Name>k__BackingField", "Name", "_name", "<Id>k__BackingField", "Id", "_id", "Key", "_key" })
        {
            var f = obj.Type.GetFieldByName(fname);
            if (f == null || !f.IsObjectReference) continue;
            try
            {
                var so = f.ReadObject(obj.Address, false);
                if (so.IsValid && !so.IsNull && so.Type?.IsString == true)
                {
                    string? clean = SanitizeKeySegment(so.AsString(64));
                    if (!string.IsNullOrEmpty(clean)) return clean;
                }
            }
            catch { }
        }

        // 2. Single-hop Item / Currency / Data definition reference (e.g. ItemStack.Item.LocalId, CurrencyStack.Currency.LocalId)
        foreach (string refName in new[] { "<Item>k__BackingField", "_item", "Item", "<Currency>k__BackingField", "_currency", "Currency", "<Data>k__BackingField", "_data", "<Entity>k__BackingField" })
        {
            var rf = obj.Type.GetFieldByName(refName);
            if (rf == null || !rf.IsObjectReference) continue;
            try
            {
                var ro = rf.ReadObject(obj.Address, false);
                if (!ro.IsValid || ro.IsNull || ro.Type == null || ro.Type.IsString) continue;
                foreach (string fname in new[] { "<LocalId>k__BackingField", "LocalId", "<Name>k__BackingField", "Name", "<Id>k__BackingField", "Id" })
                {
                    var f = ro.Type.GetFieldByName(fname);
                    if (f == null || !f.IsObjectReference) continue;
                    var so = f.ReadObject(ro.Address, false);
                    if (so.IsValid && !so.IsNull && so.Type?.IsString == true)
                    {
                        string? clean = SanitizeKeySegment(so.AsString(64));
                        if (!string.IsNullOrEmpty(clean)) return clean;
                    }
                }
            }
            catch { }
        }

        return null;
    }

    static string? SanitizeKeySegment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        int colon = s.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < s.Length) s = s[(colon + 1)..];
        var sb = new System.Text.StringBuilder(Math.Min(s.Length, 40));
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c) || c == '_') sb.Append(c);
            if (sb.Length >= 40) break;
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    static bool IsSentinelMaxScalarValue(IMemorySource source, ulong addr, string scalarType)
    {
        if (scalarType is not ("Int32" or "Int64" or "UInt32" or "UInt64")) return false;
        byte[] buf = new byte[8];
        if (scalarType is "Int32" or "UInt32")
        {
            if (!source.Read(addr, buf, 4)) return false;
            int iv = BinaryPrimitives.ReadInt32LittleEndian(buf);
            return iv == int.MaxValue || iv == int.MinValue;
        }
        if (!source.Read(addr, buf, 8)) return false;
        long lv = BinaryPrimitives.ReadInt64LittleEndian(buf);
        return lv == long.MaxValue || lv == long.MinValue;
    }

    static bool IsStaticCatalogOrPlumbingBranch(string fieldName, string? typeName)
    {
        string fComp = (fieldName ?? "").ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        string tComp = string.IsNullOrWhiteSpace(typeName) ? "" : ShortTypeName(typeName).ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        if (fComp is "statistics" or "characterstatistics" or "bankstatistics" or "simplestatistics"
            || tComp.EndsWith("statistics", StringComparison.Ordinal) || tComp.EndsWith("statistic", StringComparison.Ordinal))
            return true;
        foreach (string tok in StaticCatalogSkipTokens)
        {
            if ((fComp.Length > 0 && fComp.Contains(tok, StringComparison.Ordinal))
                || (tComp.Length > 0 && tComp.Contains(tok, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    static void ApplyTargetValueHintBoost(
        IMemorySource liveSource,
        List<DotNetScalarCandidate> candidates,
        IReadOnlyList<NamedValueQueryItem> hintQueries,
        IReadOnlySet<string>[] stemSets)
    {
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (c.ValueType == "Bool") continue;
            if (!DotNetClrAdapterSession.TryResolveFieldLive(liveSource, c, out ulong addr, out _)) continue;
            if (!TryPeekLiveDouble(liveSource, addr, c.ValueType, c.ByteSize, out double liveVal)) continue;

            int bestBoost = 0;
            for (int qi = 0; qi < hintQueries.Count; qi++)
            {
                var (matched, valScore, _) = NamedValueLocate.MatchValue(hintQueries[qi], liveVal);
                if (!matched) continue;
                string hay = $"{c.Name} {c.SourceName} {c.LabelPrefix}".ToLowerInvariant();
                bool nameHit = stemSets[qi].Any(s => s.Length >= 2 && hay.Contains(s, StringComparison.OrdinalIgnoreCase));
                if (valScore < 90 && !nameHit) continue;
                bestBoost = Math.Max(bestBoost, nameHit ? 245 : 210);
            }
            if (bestBoost > c.FieldScore)
                candidates[i] = c with { FieldScore = bestBoost };
        }
    }

    static bool TryPeekLiveDouble(IMemorySource source, ulong addr, string type, int size, out double val)
    {
        val = 0;
        if (size <= 0 || size > 8) return false;
        byte[] b = new byte[size];
        if (!source.Read(addr, b, size)) return false;
        switch (type)
        {
            case "Byte": val = b[0]; return true;
            case "SByte": val = unchecked((sbyte)b[0]); return true;
            case "Int16": val = BinaryPrimitives.ReadInt16LittleEndian(b); return true;
            case "UInt16": val = BinaryPrimitives.ReadUInt16LittleEndian(b); return true;
            case "Int32": val = BinaryPrimitives.ReadInt32LittleEndian(b); return true;
            case "UInt32": val = BinaryPrimitives.ReadUInt32LittleEndian(b); return true;
            case "Int64": val = BinaryPrimitives.ReadInt64LittleEndian(b); return true;
            case "UInt64": val = BinaryPrimitives.ReadUInt64LittleEndian(b); return true;
            case "Float32": float f = BinaryPrimitives.ReadSingleLittleEndian(b); if (float.IsFinite(f)) { val = f; return true; } return false;
            case "Float64": double d = BinaryPrimitives.ReadDoubleLittleEndian(b); if (double.IsFinite(d)) { val = d; return true; } return false;
            default: return false;
        }
    }

    static bool IsGameModule(ClrModule module)
    {
        if (module.IsDynamic) return false;
        string raw = module.AssemblyName ?? module.Name ?? "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string fileName = Path.GetFileNameWithoutExtension(raw);
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        return !FrameworkAssemblyPrefixes.Any(p =>
            fileName.Equals(p, StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith(p + ".", StringComparison.OrdinalIgnoreCase));
    }

    static bool IsCandidateGameType(ClrType type)
    {
        if (type.IsFree || type.IsPrimitive || type.IsEnum || type.IsString || type.IsArray)
            return false;
        if (IsDelegateType(type))
            return false;
        if (type.Name is not { Length: > 0 } name) return false;
        if (type.Module != null && !IsGameModule(type.Module))
            return false;
        if (!IsCandidateGameTypeName(name))
            return false;
        if (!IsBuiltInCheatOwnerType(name))
        {
            var bt = type.BaseType;
            for (int depth = 0; depth < 8 && bt != null; depth++, bt = bt.BaseType)
            {
                string? bName = bt.Name;
                if (string.IsNullOrEmpty(bName) || bName is "System.Object" or "System.ValueType") break;
                if (IsUiBaseTypeName(ShortTypeName(bName)))
                    return false;
            }
        }
        return true;
    }

    static bool IsDelegateType(ClrType? type)
    {
        if (type == null) return false;
        string? name = type.Name;
        if (!string.IsNullOrEmpty(name)
            && (name.StartsWith("System.EventHandler", StringComparison.Ordinal)
                || name.StartsWith("System.Action", StringComparison.Ordinal)
                || name.StartsWith("System.Func", StringComparison.Ordinal)
                || name.Contains("Delegate", StringComparison.Ordinal)))
            return true;
        var bt = type.BaseType;
        for (int i = 0; i < 4 && bt != null; i++, bt = bt.BaseType)
        {
            if (bt.Name is "System.MulticastDelegate" or "System.Delegate")
                return true;
        }
        return false;
    }

    internal static bool IsCompilerGeneratedTypeName(string name) =>
        name.StartsWith("<", StringComparison.Ordinal)
        || name.Contains(".<", StringComparison.Ordinal)
        || name.Contains("+<", StringComparison.Ordinal)
        || name.Contains("<>", StringComparison.Ordinal)
        || name.Contains("__DisplayClass", StringComparison.Ordinal)
        || name.Contains("AnonymousType", StringComparison.Ordinal);

    internal static bool IsUiBaseTypeName(string shortTypeName)
    {
        if (string.IsNullOrWhiteSpace(shortTypeName)) return false;
        string[] tokens = SplitIdentifierTokens(shortTypeName);
        if (tokens.Length == 0) return false;
        string last = tokens[^1];
        return last is "view" or "widget" or "footer" or "header" or "sidebar" or "popup" or "modal" or "dialog"
            or "tooltip" or "toast" or "overlay" or "button" or "panel" or "hud" or "banner" or "badge"
            or "label" or "menu" or "uielement";
    }

    internal static bool IsStaticReadOnlyCatalogCollection(string cleanFieldName, string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return false;
        bool isCollection = typeName.EndsWith("[]", StringComparison.Ordinal)
            || typeName.StartsWith("System.Collections.Generic.Dictionary<", StringComparison.Ordinal)
            || typeName.StartsWith("System.Collections.ObjectModel.ReadOnlyDictionary<", StringComparison.Ordinal)
            || typeName.StartsWith("System.Collections.Generic.List<", StringComparison.Ordinal)
            || typeName.StartsWith("System.Collections.ObjectModel.ReadOnlyCollection<", StringComparison.Ordinal);
        if (!isCollection) return false;

        string[] fTokens = SplitIdentifierTokens(cleanFieldName ?? "");
        if (fTokens.Any(t => LiveStateProtectedCatalogTokens.Contains(t)))
            return false;

        bool fieldLooksLikeCatalog = fTokens.Length >= 2
            && fTokens[^1] is "data" or "defs" or "definitions" or "configs" or "templates" or "catalog" or "database" or "datatable" or "blueprints";

        // Inspect dictionary/list generic element type argument (e.g. Dictionary<string, WeaponData> -> WeaponData)
        bool valueTypeLooksLikeCatalog = false;
        int lt = typeName.IndexOf('<');
        int gt = typeName.LastIndexOf('>');
        if (lt > 0 && gt > lt)
        {
            string args = typeName[(lt + 1)..gt];
            int comma = args.LastIndexOf(',');
            string valType = (comma >= 0 ? args[(comma + 1)..] : args).Trim();
            if (!valType.StartsWith("System.", StringComparison.Ordinal))
            {
                string valShort = ShortTypeName(valType);
                string[] vTokens = SplitIdentifierTokens(valShort);
                if (vTokens.Any(t => LiveStateProtectedCatalogTokens.Contains(t)))
                    return false;
                if (vTokens.Length >= 2
                    && vTokens[^1] is "data" or "def" or "definition" or "config" or "template" or "spec" or "metadata" or "blueprint" or "catalog")
                    valueTypeLooksLikeCatalog = true;
            }
        }
        return fieldLooksLikeCatalog || valueTypeLooksLikeCatalog;
    }

    internal static bool IsWrapperPlumbingPrimitiveName(string cleanFieldName)
    {
        if (string.IsNullOrWhiteSpace(cleanFieldName)) return true;
        string comp = cleanFieldName.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        if (WrapperPlumbingPrimitiveNames.Contains(comp)) return true;
        return comp.Contains("dirty", StringComparison.Ordinal)
            || comp.Contains("interpolat", StringComparison.Ordinal)
            || comp.Contains("xmlinit", StringComparison.Ordinal)
            || comp.Contains("needstick", StringComparison.Ordinal)
            || comp.Contains("aggregatetick", StringComparison.Ordinal)
            || comp.Contains("dispos", StringComparison.Ordinal)
            || comp.Contains("subscrib", StringComparison.Ordinal)
            || comp.Contains("publish", StringComparison.Ordinal);
    }

    static bool IsWrapperPlumbingRefName(string cleanFieldName, ClrType? fieldType)
    {
        if (fieldType != null && (fieldType.IsString || IsDelegateType(fieldType))) return true;
        if (string.IsNullOrWhiteSpace(cleanFieldName)) return true;
        string comp = cleanFieldName.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        if (WrapperPlumbingRefNames.Contains(comp)) return true;
        return comp.Contains("event", StringComparison.Ordinal)
            || comp.Contains("callback", StringComparison.Ordinal)
            || comp.Contains("handler", StringComparison.Ordinal)
            || comp.Contains("listener", StringComparison.Ordinal)
            || comp.Contains("observer", StringComparison.Ordinal)
            || comp.Contains("subscrib", StringComparison.Ordinal)
            || comp.Contains("serializ", StringComparison.Ordinal)
            || comp.Contains("comparer", StringComparison.Ordinal);
    }

    static bool IsWrapperPlumbingStruct(ClrType? structType)
    {
        if (structType == null) return true;
        string stName = structType.Name ?? "";
        if (stName.StartsWith("System.Nullable<", StringComparison.Ordinal)) return true;
        if (structType.Fields.Length > 8) return false;
        foreach (var sub in structType.Fields)
        {
            if (sub.Name is not { Length: > 0 } rn) continue;
            string cl = CleanFieldName(rn);
            if (sub.IsObjectReference)
            {
                bool isPrimitiveCollection = sub.Type?.IsArray == true
                    || (sub.Type?.Name is { } stn
                        && (stn.StartsWith("System.Collections.Generic.List<System.", StringComparison.Ordinal)
                            || stn.StartsWith("System.Collections.Generic.Dictionary<System.", StringComparison.Ordinal)));
                if (!IsWrapperPlumbingRefName(cl, sub.Type) && !isPrimitiveCollection) return false;
            }
            else if (TryMapScalarType(sub.ElementType, out _, out _))
            {
                string comp = cl.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
                if (!IsWrapperPlumbingPrimitiveName(cl)
                    && comp is not ("size" or "length" or "count" or "vector" or "id" or "peer"))
                    return false;
            }
        }
        return true;
    }

    internal static string UnwrapWrapperMemberName(string cleanFieldName)
    {
        if (cleanFieldName.Length > 3
            && cleanFieldName.StartsWith("net", StringComparison.Ordinal)
            && char.IsAsciiLetterUpper(cleanFieldName[3]))
        {
            string rest = cleanFieldName[3..];
            if (rest.ToLowerInvariant() is not ("worth" or "profit" or "income" or "loss" or "weight" or "force" or "value"))
                return char.ToLowerInvariant(rest[0]) + rest[1..];
        }
        if (cleanFieldName.Length > 4
            && cleanFieldName.StartsWith("net_", StringComparison.OrdinalIgnoreCase))
        {
            string rest = cleanFieldName[4..];
            if (rest.Length >= 2) return rest;
        }
        return cleanFieldName;
    }

    static bool TryInspectManagedScalarWrapper(
        ClrObject wrapperObj,
        IMemorySource liveSource,
        out string scalarType,
        out int byteSize,
        out int valueOffset,
        out ulong valueLiveAddr,
        out IReadOnlyList<int> siblingMirrorOffsets)
    {
        scalarType = "";
        byteSize = 0;
        valueOffset = -1;
        valueLiveAddr = 0;
        siblingMirrorOffsets = [];

        if (!wrapperObj.IsValid || wrapperObj.IsNull || wrapperObj.IsArray || wrapperObj.Type == null)
            return false;
        if (wrapperObj.Type.IsValueType || wrapperObj.Type.IsString || IsDelegateType(wrapperObj.Type))
            return false;
        System.Collections.Immutable.ImmutableArray<ClrInstanceField> fields;
        try { fields = wrapperObj.Type.Fields; }
        catch { return false; }
        if (fields.Length is 0 or > 48) return false;

        ClrInstanceField? primaryField = null;
        string primaryScalarType = "";
        int primaryByteSize = 0;
        List<(ClrInstanceField Field, bool AlwaysSync)>? candidateMirrors = null;

        foreach (var f in fields)
        {
            if (f.Name is not { Length: > 0 } rawName) continue;
            string clean = CleanFieldName(rawName);
            string comp = clean.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);

            if (TryMapScalarType(f.ElementType, out string st, out int sz))
            {
                if (primaryField == null && WrapperValueFieldNames.Contains(comp))
                {
                    primaryField = f;
                    primaryScalarType = st;
                    primaryByteSize = sz;
                    continue;
                }
                if (WrapperAlwaysMirrorFieldNames.Contains(comp))
                {
                    candidateMirrors ??= [];
                    candidateMirrors.Add((f, true));
                    continue;
                }
                if (WrapperConditionalMirrorFieldNames.Contains(comp))
                {
                    candidateMirrors ??= [];
                    candidateMirrors.Add((f, false));
                    continue;
                }
                if (!IsWrapperPlumbingPrimitiveName(clean))
                    return false;
            }
            else if (f.IsObjectReference)
            {
                if (!IsWrapperPlumbingRefName(clean, f.Type))
                    return false;
            }
            else if (f.IsValueType && f.Type?.IsEnum != true)
            {
                if (!IsWrapperPlumbingStruct(f.Type))
                    return false;
            }
        }

        if (primaryField == null) return false;

        ulong addr;
        try { addr = primaryField.GetAddress(wrapperObj.Address, interior: false); }
        catch { return false; }
        if (addr < wrapperObj.Address || addr - wrapperObj.Address > 0x4000UL) return false;

        byte[] primaryBytes = new byte[primaryByteSize];
        if (!liveSource.Read(addr, primaryBytes, primaryByteSize)) return false;

        int valOff = (int)(addr - wrapperObj.Address);
        List<int>? mirrors = null;
        if (candidateMirrors != null)
        {
            foreach (var (mf, alwaysSync) in candidateMirrors)
            {
                if (mf.ElementType != primaryField.ElementType) continue;
                ulong mAddr;
                try { mAddr = mf.GetAddress(wrapperObj.Address, interior: false); }
                catch { continue; }
                if (mAddr < wrapperObj.Address || mAddr - wrapperObj.Address > 0x4000UL) continue;
                int mOff = (int)(mAddr - wrapperObj.Address);
                if (mOff == valOff) continue;
                if (!alwaysSync)
                {
                    byte[] mBuf = new byte[primaryByteSize];
                    if (!liveSource.Read(mAddr, mBuf, primaryByteSize) || !mBuf.AsSpan().SequenceEqual(primaryBytes))
                        continue;
                }
                mirrors ??= [];
                if (!mirrors.Contains(mOff)) mirrors.Add(mOff);
            }
        }

        scalarType = primaryScalarType;
        byteSize = primaryByteSize;
        valueOffset = valOff;
        valueLiveAddr = addr;
        siblingMirrorOffsets = mirrors ?? [];
        return true;
    }

    static bool IsManagedStringWrapper(ClrObject wrapperObj)
    {
        if (!wrapperObj.IsValid || wrapperObj.IsNull || wrapperObj.IsArray || wrapperObj.Type == null)
            return false;
        if (wrapperObj.Type.IsValueType || wrapperObj.Type.IsString || IsDelegateType(wrapperObj.Type))
            return false;
        System.Collections.Immutable.ImmutableArray<ClrInstanceField> fields;
        try { fields = wrapperObj.Type.Fields; }
        catch { return false; }
        if (fields.Length is 0 or > 48) return false;

        bool hasStringValue = false;
        foreach (var f in fields)
        {
            if (f.Name is not { Length: > 0 } rawName) continue;
            string clean = CleanFieldName(rawName);
            string comp = clean.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
            if (f.IsObjectReference && WrapperValueFieldNames.Contains(comp) && f.Type?.IsString == true)
            {
                hasStringValue = true;
                continue;
            }
            if (TryMapScalarType(f.ElementType, out _, out _))
            {
                if (!IsWrapperPlumbingPrimitiveName(clean)) return false;
            }
            else if (f.IsObjectReference)
            {
                if (!IsWrapperPlumbingRefName(clean, f.Type)) return false;
            }
            else if (f.IsValueType && f.Type?.IsEnum != true)
            {
                if (!IsWrapperPlumbingStruct(f.Type)) return false;
            }
        }
        return hasStringValue;
    }

    static bool TryReadManagedStringOrWrapper(ClrRuntime runtime, IMemorySource liveSource, ClrObject obj, out string? text)
    {
        text = null;
        if (!obj.IsValid || obj.IsNull || obj.Type == null) return false;
        if (obj.Type.IsString)
        {
            try { text = obj.AsString(96); return text != null; }
            catch { return false; }
        }
        if (!IsManagedStringWrapper(obj)) return false;
        foreach (var f in obj.Type.Fields)
        {
            if (!f.IsObjectReference || f.Name is not { Length: > 0 } rn) continue;
            string comp = CleanFieldName(rn).ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
            if (!WrapperValueFieldNames.Contains(comp)) continue;
            ulong fAddr;
            try { fAddr = f.GetAddress(obj.Address, interior: false); }
            catch { return false; }
            if (!TryReadLiveU64(liveSource, fAddr, out ulong strPtr) || !IsValidManagedPointer(strPtr)) return false;
            ClrObject so;
            try { so = runtime.Heap.GetObject(strPtr); }
            catch { return false; }
            if (!so.IsValid || so.IsNull || so.Type?.IsString != true) return false;
            try { text = so.AsString(96); return text != null; }
            catch { return false; }
        }
        return false;
    }

    static bool TryUnwrapManagedReferenceWrapper(
        ClrRuntime runtime,
        IMemorySource liveSource,
        ClrObject wrapperObj,
        out ClrObject targetObj,
        out int valueOffset)
    {
        targetObj = default;
        valueOffset = -1;
        if (!wrapperObj.IsValid || wrapperObj.IsNull || wrapperObj.IsArray || wrapperObj.Type == null)
            return false;
        if (wrapperObj.Type.IsValueType || wrapperObj.Type.IsString || IsDelegateType(wrapperObj.Type))
            return false;
        string tName = wrapperObj.Type.Name ?? "";
        if (tName.StartsWith("System.Collections.", StringComparison.Ordinal))
            return false;

        System.Collections.Immutable.ImmutableArray<ClrInstanceField> fields;
        try { fields = wrapperObj.Type.Fields; }
        catch { return false; }
        if (fields.Length is 0 or > 48) return false;

        ClrInstanceField? primaryRef = null;
        foreach (var f in fields)
        {
            if (f.Name is not { Length: > 0 } rawName) continue;
            string clean = CleanFieldName(rawName);
            string comp = clean.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
            if (f.IsObjectReference && primaryRef == null && WrapperValueFieldNames.Contains(comp)
                && f.Type?.IsString != true && !IsDelegateType(f.Type))
            {
                primaryRef = f;
                continue;
            }
            if (TryMapScalarType(f.ElementType, out _, out _))
            {
                if (!IsWrapperPlumbingPrimitiveName(clean)) return false;
            }
            else if (f.IsObjectReference)
            {
                if (!IsWrapperPlumbingRefName(clean, f.Type)) return false;
            }
            else if (f.IsValueType && f.Type?.IsEnum != true)
            {
                if (!IsWrapperPlumbingStruct(f.Type)) return false;
            }
        }
        if (primaryRef == null) return false;

        ulong fieldAddr;
        try { fieldAddr = primaryRef.GetAddress(wrapperObj.Address, interior: false); }
        catch { return false; }
        if (fieldAddr < wrapperObj.Address || fieldAddr - wrapperObj.Address > 0x4000UL) return false;
        if (!TryReadLiveU64(liveSource, fieldAddr, out ulong targetAddr) || !IsValidManagedPointer(targetAddr))
            return false;

        ClrObject resolved;
        try { resolved = runtime.Heap.GetObject(targetAddr); }
        catch { return false; }
        if (!resolved.IsValid || resolved.IsNull || resolved.Type == null
            || resolved.Type.IsFree || resolved.Type.IsString || IsDelegateType(resolved.Type))
            return false;
        if (!TryReadLiveU64(liveSource, targetAddr, out ulong targetMt) || targetMt != resolved.Type.MethodTable)
            return false;

        targetObj = resolved;
        valueOffset = (int)(fieldAddr - wrapperObj.Address);
        return true;
    }

    internal static bool IsCandidateGameTypeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (IsCompilerGeneratedTypeName(name))
            return false;
        if (NoiseNamespacePrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
            return false;
        if (name.EndsWith("Exception", StringComparison.Ordinal) || name.EndsWith("Attribute", StringComparison.Ordinal)
            || name.EndsWith("EventArgs", StringComparison.Ordinal))
            return false;
        string shortName = ShortTypeName(name);
        if (shortName.Length <= 2)
            return false;
        string lower = shortName.ToLowerInvariant();
        if (IsDebugLoggerOrRenderNoise(lower))
            return false;
        bool isBuiltInCheat = IsBuiltInCheatOwnerType(name);
        if (VisualAudioNoiseTokens.Any(tok => (!isBuiltInCheat || tok != "debug") && lower.Contains(tok, StringComparison.Ordinal)))
            return false;
        if (!isBuiltInCheat && IsUiViewTypeName(shortName))
            return false;
        return true;
    }

    internal static bool IsUiViewTypeName(string shortTypeName)
    {
        if (string.IsNullOrWhiteSpace(shortTypeName)) return false;
        string[] tokens = SplitIdentifierTokens(shortTypeName);
        if (tokens.Length == 0) return false;
        string last = tokens[^1];
        if (last is "view" or "widget" or "footer" or "header" or "sidebar" or "popup" or "modal" or "dialog"
            or "tooltip" or "toast" or "overlay" or "button" or "panel" or "hud" or "banner" or "badge"
            or "label" or "legacy" or "select" or "container" or "menu" or "icon" or "options" or "option"
            or "grid" or "selector" or "condition" or "placeholder")
            return true;
        return tokens.Any(static t => t is "widget" or "footer" or "sidebar" or "popup" or "modal" or "tooltip" or "toast" or "presence" or "placeholder");
    }

    internal static bool IsValidManagedPointer(ulong ptr) => ptr >= 0x10000UL && ptr < 0x0000800000000000UL;

    internal static bool IsDebugLoggerOrRenderNoise(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string compact = name.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        return DebugRenderNoiseTokens.Any(tok => compact.Contains(tok, StringComparison.Ordinal));
    }

    internal static bool IsBuiltInCheatOwnerType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return false;
        string shortLower = ShortTypeName(typeName).ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        if (IsDebugLoggerOrRenderNoise(shortLower)) return false;
        if (shortLower.Contains("cheatsheet", StringComparison.Ordinal)) return false;
        return shortLower.Contains("cheat", StringComparison.Ordinal)
            || shortLower.Contains("devconsole", StringComparison.Ordinal);
    }

    internal static bool IsBuiltInGameplayToggleField(string cleanName, string? ownerTypeOrLabel, string scalarType)
    {
        if (scalarType != "Bool" || string.IsNullOrWhiteSpace(cleanName)) return false;
        if (IsDebugLoggerOrRenderNoise(cleanName) || IsDebugLoggerOrRenderNoise(ownerTypeOrLabel)) return false;
        string[] tokens = SplitIdentifierTokens(cleanName);
        if (tokens.Any(t => FlagNoiseTokens.Contains(t, StringComparer.Ordinal))) return false;
        string compact = cleanName.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        if (BuiltInGameplayToggleNames.Contains(compact)) return true;
        if (compact.StartsWith("debug", StringComparison.Ordinal) && BuiltInGameplayToggleNames.Contains(compact[5..]))
            return true;
        if (IsBuiltInCheatOwnerType(ownerTypeOrLabel)
            && !VisualAudioNoiseTokens.Any(tok => tok != "debug" && compact.Contains(tok, StringComparison.Ordinal)))
            return true;
        return false;
    }

    internal static bool IsPriorityCombatResourceField(string cleanName, string scalarType)
    {
        if (scalarType == "Bool" || string.IsNullOrWhiteSpace(cleanName)) return false;
        string lower = cleanName.ToLowerInvariant();
        if (DerivedFollowerTokens.Any(tok => lower.Contains(tok, StringComparison.Ordinal))) return false;
        string[] tokens = SplitIdentifierTokens(cleanName);
        if (tokens.Any(t => FlagNoiseTokens.Contains(t, StringComparer.Ordinal))) return false;
        string compact = lower.Replace("_", "", StringComparison.Ordinal);
        if (PriorityCombatResourceTokens.Contains(compact)) return true;
        if (tokens.Any(t => PriorityCombatResourceTokens.Contains(t))) return true;
        return compact.Contains("actionpoint", StringComparison.Ordinal);
    }

    internal static bool IsWatchedNullSlotCandidate(string cleanFieldName, string? declaredTypeName)
    {
        if (string.IsNullOrWhiteSpace(cleanFieldName)) return false;
        if (IsNoiseName(cleanFieldName) || IsDebugLoggerOrRenderNoise(cleanFieldName)) return false;
        if (!string.IsNullOrWhiteSpace(declaredTypeName))
        {
            if (declaredTypeName.StartsWith("System.String", StringComparison.Ordinal)
                || declaredTypeName.StartsWith("System.Action", StringComparison.Ordinal)
                || declaredTypeName.StartsWith("System.Func", StringComparison.Ordinal)
                || declaredTypeName.StartsWith("System.EventHandler", StringComparison.Ordinal)
                || declaredTypeName.Contains("Delegate", StringComparison.Ordinal))
                return false;
            string shortDecl = ShortTypeName(declaredTypeName).ToLowerInvariant();
            if (IsDebugLoggerOrRenderNoise(shortDecl)
                || VisualAudioNoiseTokens.Any(tok => shortDecl.Contains(tok, StringComparison.Ordinal))
                || UiWidgetNoiseTokens.Any(tok => shortDecl.Contains(tok, StringComparison.Ordinal)))
                return false;
        }
        string fieldCompact = cleanFieldName.ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        string typeCompact = string.IsNullOrWhiteSpace(declaredTypeName)
            ? ""
            : ShortTypeName(declaredTypeName).ToLowerInvariant().Replace("_", "", StringComparison.Ordinal);
        return WatchedNullSlotTokens.Any(tok =>
            fieldCompact.Contains(tok, StringComparison.Ordinal)
            || (typeCompact.Length > 0 && typeCompact.Contains(tok, StringComparison.Ordinal)));
    }

    static string FormatWatchedSlotKey(
        DotNetBindingKind bindingKind,
        ulong rootSlotAddress,
        IReadOnlyList<DotNetPointerHop> prefixChain,
        ulong directObjectAddress,
        ulong expectedMethodTable,
        int fieldOffset)
    {
        if (bindingKind == DotNetBindingKind.RootedChain)
        {
            var sb = new System.Text.StringBuilder(64);
            sb.Append($"chain:{rootSlotAddress:X}");
            for (int i = 0; i < prefixChain.Count; i++)
            {
                var h = prefixChain[i];
                sb.Append($">{h.ExpectedMethodTable:X}+{h.NextFieldOffset:X}");
            }
            sb.Append($">{expectedMethodTable:X}+{fieldOffset:X}");
            return sb.ToString();
        }
        return $"obj:{directObjectAddress:X}:{expectedMethodTable:X}+{fieldOffset:X}";
    }

    internal static string CleanFieldName(string raw)
    {
        var m = BackingFieldRegex.Match(raw);
        string s = m.Success ? m.Groups[1].Value : raw;
        if (s.StartsWith("m_", StringComparison.Ordinal) && s.Length > 2) s = s[2..];
        else if (s.StartsWith("_", StringComparison.Ordinal) && s.Length > 1) s = s[1..];
        return s;
    }

    static string ShortTypeName(string fullName)
    {
        int genericCut = fullName.IndexOfAny(['`', '<']);
        string clean = genericCut > 0 ? fullName[..genericCut] : fullName;
        int sep = clean.LastIndexOfAny(['.', '+']);
        return sep >= 0 && sep + 1 < clean.Length ? clean[(sep + 1)..] : clean;
    }

    internal static bool IsNoiseName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80) return true;
        if (name.StartsWith("<", StringComparison.Ordinal) || name.Contains("$", StringComparison.Ordinal)) return true;
        string lower = name.ToLowerInvariant();
        if (lower is "id" or "uid" or "uuid" or "guid" or "hash" or "hashcode" or "ptr" or "handle"
            or "nativeptr" or "nativeinstance" or "disposed" or "isdisposed" or "version"
            or "freecount" or "freelist" or "buckets" or "fastmodmultiplier"
            or "dirtytick" or "minnextdirtytime" or "interpolationstarttick" or "deltaaggregateticks"
            or "needstick" or "childneedstick" or "xmlinitialized" or "dirtythreshold")
            return true;
        if (lower.StartsWith("obsolete", StringComparison.Ordinal) || lower.StartsWith("deprecated", StringComparison.Ordinal))
            return true;
        if (IsDebugLoggerOrRenderNoise(lower))
            return true;
        string compact = lower.Replace("_", "", StringComparison.Ordinal);
        bool isExplicitToggle = BuiltInGameplayToggleNames.Contains(compact)
            || (compact.StartsWith("debug", StringComparison.Ordinal) && BuiltInGameplayToggleNames.Contains(compact[5..]));
        if (isExplicitToggle)
            return false;
        return VisualAudioNoiseTokens.Any(tok => lower.Contains(tok, StringComparison.Ordinal));
    }

    static bool TryMapScalarType(ClrElementType elemType, out string scalarType, out int byteSize)
    {
        switch (elemType)
        {
            case ClrElementType.Int32: scalarType = "Int32"; byteSize = 4; return true;
            case ClrElementType.UInt32: scalarType = "UInt32"; byteSize = 4; return true;
            case ClrElementType.Int64: scalarType = "Int64"; byteSize = 8; return true;
            case ClrElementType.UInt64: scalarType = "UInt64"; byteSize = 8; return true;
            case ClrElementType.Float: scalarType = "Float32"; byteSize = 4; return true;
            case ClrElementType.Double: scalarType = "Float64"; byteSize = 8; return true;
            case ClrElementType.Boolean: scalarType = "Bool"; byteSize = 1; return true;
            case ClrElementType.Int16: scalarType = "Int16"; byteSize = 2; return true;
            case ClrElementType.UInt16: scalarType = "UInt16"; byteSize = 2; return true;
            case ClrElementType.UInt8: scalarType = "Byte"; byteSize = 1; return true;
            case ClrElementType.Int8: scalarType = "SByte"; byteSize = 1; return true;
            default: scalarType = ""; byteSize = 0; return false;
        }
    }

    static int ScoreTypeNamePriority(string fullName)
    {
        string lower = ShortTypeName(fullName).ToLowerInvariant();
        int score = 0;
        if (IsDebugLoggerOrRenderNoise(lower))
            return -60;
        bool isBuiltInCheat = IsBuiltInCheatOwnerType(fullName);
        if (isBuiltInCheat)
            score += 28;
        if (lower is "main" or "game" or "gamedriver" or "gamemanager" or "gamestate" or "world" or "runstate"
            or "player" or "playerstate" or "bankentity" or "combatentity" or "wallet" or "currencywalletcomponent")
            score += 42;
        foreach (string tok in PriorityObjectTokens)
        {
            if (lower.Contains(tok, StringComparison.Ordinal))
                score += 18;
        }
        if (VisualAudioNoiseTokens.Any(tok => (!isBuiltInCheat || tok != "debug") && lower.Contains(tok, StringComparison.Ordinal)))
            score -= 40;
        if (UiWidgetNoiseTokens.Any(tok => lower.Contains(tok, StringComparison.Ordinal)))
            score -= 30;
        return score;
    }

    internal static int ScoreField(string cleanName, string ownerLabel, string scalarType, bool isRooted, string? ownerTypeName = null)
    {
        string lower = cleanName.ToLowerInvariant();
        string compact = lower.Replace("_", "", StringComparison.Ordinal);
        string[] tokens = SplitIdentifierTokens(cleanName);
        bool isBool = scalarType == "Bool";
        bool hasFlagNoise = tokens.Any(t => FlagNoiseTokens.Contains(t, StringComparer.Ordinal));
        bool isBuiltInToggle = IsBuiltInGameplayToggleField(cleanName, ownerTypeName ?? ownerLabel, scalarType)
            || IsBuiltInGameplayToggleField(cleanName, ownerLabel, scalarType);

        int score = isRooted ? 10 : 4;
        if (scalarType is "Int32" or "Float32" or "Float64" or "Int64") score += 6;
        else if (isBool && !isBuiltInToggle) score -= 8;

        if (hasFlagNoise)
            score -= isBool ? 42 : 24;
        if (SentinelConfigFieldTokens.Any(tok => compact.Contains(tok, StringComparison.Ordinal)))
            score -= 48;

        if (isBuiltInToggle)
        {
            score += 64;
        }
        else if (!hasFlagNoise)
        {
            foreach (string tok in CoreFieldTokens)
            {
                if (compact == tok || lower == tok || tokens.Contains(tok, StringComparer.Ordinal))
                {
                    score += isBool ? 14 : 44;
                    break;
                }
                if (tok.Length >= 4 && compact.Contains(tok, StringComparison.Ordinal))
                {
                    score += isBool ? 8 : 26;
                    break;
                }
            }
            if (IsPriorityCombatResourceField(cleanName, scalarType))
                score += 18;
            // Boost live currency/item quantity & health current fields owned by wallet/inventory/health objects
            string ownerLow = (ownerLabel ?? "").ToLowerInvariant();
            if (!isBool && compact is "quantity" or "current" or "amount" or "value"
                && (ownerLow.Contains("currency", StringComparison.Ordinal) || ownerLow.Contains("wallet", StringComparison.Ordinal)
                    || ownerLow.Contains("gold", StringComparison.Ordinal) || ownerLow.Contains("coin", StringComparison.Ordinal)
                    || ownerLow.Contains("health", StringComparison.Ordinal) || ownerLow.Contains("hp", StringComparison.Ordinal)
                    || ownerLow.Contains("inventory", StringComparison.Ordinal) || ownerLow.Contains("bank", StringComparison.Ordinal)
                    || ownerLow.Contains("stack", StringComparison.Ordinal)))
                score += 56;
            if (compact.EndsWith("mode", StringComparison.Ordinal))
                score -= 36;
        }

        if (!isBool && (lower.EndsWith("_base", StringComparison.Ordinal) || lower.StartsWith("base", StringComparison.Ordinal)
            || lower.StartsWith("max", StringComparison.Ordinal) || lower.EndsWith("max", StringComparison.Ordinal)))
            score += 8;
        if (DerivedFollowerTokens.Any(tok => lower.Contains(tok, StringComparison.Ordinal)))
            score -= 18;
        string ownerLow2 = (ownerLabel ?? "").ToLowerInvariant();
        if (ownerLow2.Contains("player", StringComparison.Ordinal)
            || ownerLow2.Contains("hero", StringComparison.Ordinal)
            || ownerLow2.Contains("run", StringComparison.Ordinal))
            score += 6;
        return score;
    }

    internal static int ScoreObject(string fullType, string alias, IReadOnlyList<DotNetScalarCandidate> fields, bool isRooted)
    {
        string shortName = ShortTypeName(fullType);
        int score = ScoreTypeNamePriority(fullType);
        if (!string.IsNullOrWhiteSpace(alias)
            && !string.Equals(alias, shortName, StringComparison.OrdinalIgnoreCase)
            && !shortName.Contains(alias, StringComparison.OrdinalIgnoreCase))
        {
            score += ScoreTypeNamePriority(alias) / 2;
        }
        if (isRooted) score += 16;

        string aliasLower = (alias ?? "").Trim().TrimStart('_').ToLowerInvariant();
        if (aliasLower is "player" or "localplayer" or "mainplayer" or "activeplayer" or "currentplayer"
            or "hero" or "farmer" or "character" or "party")
            score += 48;

        int numericCount = fields.Count(f => f.ValueType != "Bool");
        int shallowNumeric = fields.Count(f => f.ValueType != "Bool" && f.Chain.Count <= 3);
        int highValueNumeric = fields.Count(f => f.ValueType != "Bool" && f.FieldScore >= 32);
        int distinctNumericLeaves = fields
            .Where(f => f.ValueType != "Bool" && f.FieldScore >= 24)
            .Select(f => f.SourceName.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Count();
        int builtInToggleCount = fields.Count(f =>
            IsBuiltInGameplayToggleField(f.SourceName, fullType, f.ValueType)
            || IsBuiltInGameplayToggleField(f.SourceName, f.LabelPrefix, f.ValueType));

        if (numericCount == 0)
        {
            if (builtInToggleCount > 0)
                score += Math.Min(48, builtInToggleCount * 16);
            else
                // Bool-only flag containers (e.g. timeout/reported debug flags) must NEVER outrank numeric gameplay objects!
                score -= 140;
        }
        else
        {
            score += Math.Min(90, distinctNumericLeaves * 16);
            score += Math.Min(56, shallowNumeric * 7);
            score += Math.Min(40, highValueNumeric * 6);
            score += Math.Min(30, numericCount * 2);
            if (builtInToggleCount > 0)
                score += Math.Min(24, builtInToggleCount * 8);
        }

        score += fields.OrderByDescending(f => f.FieldScore).Take(6).Sum(f => Math.Max(0, f.FieldScore));
        return score;
    }

    static string[] SplitIdentifierTokens(string name)
    {
        var list = new List<string>(6);
        int start = 0;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c is '_' or '.' or '-' or '[' or ']')
            {
                if (i > start) list.Add(name[start..i].ToLowerInvariant());
                start = i + 1;
            }
            else if (i > start && char.IsUpper(c) && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
            {
                list.Add(name[start..i].ToLowerInvariant());
                start = i;
            }
        }
        if (start < name.Length) list.Add(name[start..].ToLowerInvariant());
        return list.ToArray();
    }

    internal static IReadOnlyList<DotNetScalarCandidate> DeduplicateAndTrimFields(
        IReadOnlyList<DotNetScalarCandidate> raw,
        int maxFields = MaxFieldsPerObject)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<DotNetScalarCandidate>(Math.Min(raw.Count, maxFields));
        foreach (var item in raw
            .OrderByDescending(static f => f.FieldScore >= 200 ? 2
                : (IsPriorityCombatResourceField(f.SourceName, f.ValueType)
                    || IsBuiltInGameplayToggleField(f.SourceName, f.LabelPrefix, f.ValueType)
                    || (f.ValueType != "Bool" && f.FieldScore >= 64) ? 1 : 0))
            .ThenByDescending(static f => f.FieldScore)
            .ThenBy(static f => f.Name, StringComparer.Ordinal))
        {
            if (seen.Add(item.Name))
                unique.Add(item);
            if (unique.Count >= maxFields) break;
        }
        return unique;
    }

    static IReadOnlyList<DotNetPointerHop> AppendHop(IReadOnlyList<DotNetPointerHop> existing, DotNetPointerHop hop)
    {
        var arr = new DotNetPointerHop[existing.Count + 1];
        for (int i = 0; i < existing.Count; i++) arr[i] = existing[i];
        arr[existing.Count] = hop;
        return arr;
    }

    internal static bool TryReadLiveU64(IMemorySource source, ulong address, out ulong value)
    {
        value = 0;
        if (address < 0x10000UL) return false;
        byte[] b = new byte[8];
        if (!source.Read(address, b, 8)) return false;
        value = BinaryPrimitives.ReadUInt64LittleEndian(b);
        return true;
    }
}
