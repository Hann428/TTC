// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe;

internal sealed record GameMakerLiveVariable(
    string Name,
    string SourceName,
    ulong RValueAddress,
    int ExpectedRawKind,
    bool IsBoolean,
    double InitialValue,
    int FieldScore,
    ulong OwnerObjectAddress = 0,
    ulong OwnerExpectedVftable = 0,
    ulong DsMapNodeKeyPtrAddress = 0,
    ulong ExpectedDsMapKeyAddress = 0,
    string? LabelPrefix = null,
    ulong ArrayDataPtrAddress = 0,
    ulong ExpectedArrayDataPtr = 0,
    ulong OwnerObjectPtrAddress = 0,
    ulong ExpectedObjectPtr = 0);

internal sealed record GameMakerLiveObject(
    string Identity,
    string DisplayName,
    ulong ObjectAddress,
    ulong ExpectedVftable,
    int ObjectScore,
    IReadOnlyList<GameMakerLiveVariable> Variables,
    string? RawClassName = null,
    ulong ObjectPtrAddress = 0,
    ulong ExpectedObjectPtr = 0);

internal sealed record GameMakerDiscoveryResult(
    string RuntimeKind,
    byte BytecodeVersion,
    int VariableNameCount,
    int ScannedInstances,
    IReadOnlyList<GameMakerLiveObject> Objects,
    long ReadBytes,
    int ExpandedDsMaps = 0,
    string Generation = "Unknown",
    string Architecture = "x64",
    string? Diagnostic = null,
    int ExpandedArrays = 0);

/// <summary>
/// Pure-external, read-only, zero-injection live reflection discovery for GameMaker Studio 2 / GM2024
/// processes (both VM and YYC). Resolves YYObjectBase/CInstance/DS_GCProxy/RefDynamicArrayOfRValue MSVC
/// RTTI vftables, GameMaker's master CHashMap&lt;const char*, int&gt; variable-name table, g_pGlobal,
/// the global CDS_Map registry (both GM2024 VALUE_REF and legacy GMS 2.3/2022 integer handles),
/// DynamicArrayOfRValue (VALUE_ARRAY) containers, and live CInstance objects on the heap with dynamic
/// struct-offset probing across GMS 2.3–GM2024 builds.
/// </summary>
internal static class GameMakerRuntimeDiscovery
{
    internal const int ValueReal = 0;
    internal const int ValueString = 1;
    internal const int ValueArray = 2;
    internal const int ValueObject = 6;
    internal const int ValueInt32 = 7;
    internal const int ValueInt64 = 10;
    internal const int ValueBool = 13;
    internal const int ValueRef = 15;
    const uint RefTypeDsMap = 0x02000002u;
    const int DsTypeMap = 2;

    const int MaxImageReadBytes = 256 * 1024 * 1024;
    const int MaxCInstances = 12000;
    const int MaxObjectsReturned = 20;
    const int MaxFieldsPerObject = 96;
    const int MaxPrimaryObjectFields = 112;
    const int MaxInstancesPerObjectClass = 2;
    const int MaxArrayElementsExpanded = 16;
    const int MaxArrayStructElementsExpanded = 8;
    const int MaxArrayLengthToInspect = 32;

    static readonly int[] CandidateYYVarsOffsets = [0x08, 0x10, 0x18, 0x20];
    static readonly int[] CandidateCInstanceObjectOffsets =
    [
        0x88, 0x90, 0x98, 0x80, 0xA0, 0x78, 0xA8, 0xB0, 0x70,
        0xB8, 0xC0, 0xC8, 0xD0, 0xD8, 0xE0, 0xE8, 0xF0, 0xF8, 0x100, 0x108, 0x110, 0x118, 0x120
    ];
    static readonly int[] CandidateCObjectNameOffsets = [0x00, 0x08, 0x10];
    static readonly int[] CandidateDsProxyTypeOffsets = [0x68, 0x60, 0x70, 0x58];

    static readonly string[] LegacyDsMapContainerKeywords =
    [
        "map", "resources", "resource", "inventory", "inv_", "_inv", "stats", "data",
        "wallet", "currencies", "currency", "storage", "stock", "bag", "items",
        "dict", "table", "lookup", "counters", "economy", "bank", "supplies"
    ];

    static readonly string[] GameplayArrayKeywords =
    [
        "stat", "stats", "party", "resource", "resources", "inventory", "slot", "slots",
        "item", "items", "skill", "skills", "ammo", "bullet", "clip", "mag", "hp", "health", "gold", "coin", "mana",
        "stamina", "endurance", "damage", "dmg", "atk", "def", "armor", "shield", "upgrade", "level", "score",
        "deck", "hand", "bag", "crew", "unit", "units", "hero", "heroes", "player", "players",
        "team", "member", "members", "weapon", "weapons", "potion", "potions", "herb", "scroll", "charm", "elixir",
        "material", "gem", "gems", "currency", "currencies", "attr", "attrs", "perk", "perks", "card", "cards", "relic"
    ];

    static readonly string[] NoiseArrayKeywords =
    [
        "sprite", "frame", "coord", "vertex", "vertices", "tile", "color", "colour", "sound",
        "audio", "font", "glyph", "shader", "surface", "particle", "anim", "path", "curve",
        "key", "button", "input", "touch", "mouse", "matrix", "mesh", "polygon", "line", "pixel",
        "text", "string", "char", "label", "tooltip", "popup", "dialog", "history", "log"
    ];

    static readonly string[] GameplayObjectBoost =
    [
        "gameplay", "controller", "manager", "player", "hero", "king", "resource", "wallet",
        "inventory", "stats", "status", "party", "castle", "wall", "base", "army", "global", "run_king", "run_state"
    ];

    static readonly string[] NoiseObjectKeywords =
    [
        "terrain", "tree", "stump", "monument", "bush", "rock", "grass", "flower", "cloud",
        "decor", "prop", "particle", "effect", "popup", "tooltip", "button", "btn_", "spawner_menu",
        "menu", "cursor", "camera", "shadow", "light", "sound", "audio", "music", "scribble", "input",
        "gamepad", "_icon", "_dnd", "slider", "hud_", "ui_", "label", "panel", "sc_controller"
    ];

    static readonly string[] NoiseFieldSuffixesOrContains =
    [
        "sprite", "img_speed", "anim_speed", "frame", "x_center", "y_center", "y_top", "y_bottom",
        "x_start", "x_end", "start_x", "start_y", "backline", "frontline", "patrol_area",
        "scroll", "popup", "icon", "color", "alpha", "scale", "angle", "depth", "hash",
        "guid", "uuid", "app_id", "dlc_", "description", "original_text", "font", "sound",
        "audio", "volume", "window_", "ui_", "button_", "border_", "position_", "coords",
        "display_mode", "threshold", "skip_unit", "delay_time", "delay_timer", "slowdown",
        "week_start", "week_end", "rain_event", "wind_event", "leaf_fall", "sands_switch",
        "spawn_x", "spawn_y", "spawn_y_", "engage_border", "unlocked_gallery", "update_requests",
        "last_step", "completion_timer", "offset_x", "offset_y", "slider_", "x_max", "y_max",
        "x_min", "y_min", "hovered_", "keyboard_prompts"
    ];

    static readonly string[] NoiseDsMapKeywords =
    [
        "font", "glyph", "sound", "audio", "sfx", "sprite", "outline", "surface", "language",
        "string", "text", "offset", "priority", "priorities", "index_to", "remains", "empty",
        "readonly", "generated", "spent", "history", "game_speed", "reward_amount", "selling",
        "discovered", "completed", "seen", "tutorial", "compat", "intro", "skin", "challenge",
        "achievement", "anim", "shader", "color", "seal", "shape", "rotation", "layout", "tile",
        "popup", "advisor", "encounter", "artifact", "ascension", "spell", "improvement", "upgrade",
        "level", "king", "wave", "boss", "record", "view", "event", "class_mod", "unit_class", "saving"
    ];

    static readonly string[] PriorityDsMapKeywords =
    [
        "resource", "currency", "currencies", "wallet", "inventory", "bag", "stock", "storage",
        "material", "supply", "supplies", "economy", "bank", "counter", "stat", "capacity", "gold", "coin",
        "potion", "herb", "scroll", "charm", "ammo", "item"
    ];

    static readonly (string Token, int Score)[] GameplayFieldKeywords =
    [
        ("hp", 20), ("health", 20), ("mana", 18), ("mp", 16), ("stamina", 16), ("endurance", 16), ("energy", 16),
        ("gold", 22), ("coin", 20), ("money", 20), ("crystal", 20), ("star", 18), ("gem", 18),
        ("dna", 18), ("evo", 17), ("reiki", 17), ("soul", 17),
        ("resource", 18), ("wood", 18), ("wheat", 18), ("ore", 18), ("stone", 18), ("food", 18),
        ("water", 18), ("wine", 17), ("flour", 17), ("metal", 18), ("clay", 16), ("meat", 17),
        ("grape", 16), ("iron", 17), ("steel", 17), ("coal", 16), ("fuel", 16), ("blood", 16),
        ("herb", 16), ("potion", 16), ("scroll", 16), ("charm", 16), ("elixir", 16), ("material", 16),
        ("sanity", 16), ("hunger", 16), ("thirst", 16), ("oxygen", 16),
        ("furniture", 15), ("dread", 15), ("rune", 16), ("relic", 16), ("morale", 16),
        ("limit", 14), ("capacity", 14), ("damage", 16), ("dmg", 16), ("atk", 15), ("attack", 15),
        ("def", 14), ("armor", 14), ("shield", 14), ("speed", 12), ("multi", 14), ("cost", 14),
        ("production", 15), ("spell", 14), ("wave", 12), ("day", 12), ("level", 14), ("exp", 14),
        ("xp", 14), ("points", 15), ("score", 14), ("ammo", 16), ("bullet", 16), ("clip", 15), ("mag", 14),
        ("crit", 15), ("vision", 13),
        ("gaze", 13), ("chance", 12), ("refund", 13), ("upgrade", 13), ("progress", 12),
        ("unit_limit", 18), ("amount", 14), ("current", 8), ("max", 8)
    ];

    internal static bool MatchesSource(IMemorySource source)
    {
        if (!source.IsAlive || source.Modules.Count == 0) return false;
        return GameMakerDataWinInspector.TryLocateDataWin(source.ExecutablePath) is not null;
    }

    internal static GameMakerDiscoveryResult Discover(IMemorySource source, BoundedReader budget)
    {
        var dataInfo = GameMakerDataWinInspector.TryInspect(source.ExecutablePath, extractSymbols: false);
        string runtimeKind = dataInfo?.RuntimeKind ?? "YYC";
        byte bytecodeVer = dataInfo?.BytecodeVersion ?? 17;
        string generation = dataInfo?.Generation ?? (bytecodeVer <= 15 ? "GMS 1.4" : "GMS 2.3+");
        string exeArch = dataInfo?.ExecutableArchitecture ?? "Unknown";

        int ptrWidth = NativeStructureClusterer.DetectPointerSize(source);
        if (source.Modules.Count == 0)
            return new GameMakerDiscoveryResult(runtimeKind, bytecodeVer, 0, 0, [], budget.Bytes,
                Generation: generation, Architecture: exeArch);

        var mainMod = source.Modules[0];
        // Also inspect in-memory PE header to catch 32-bit x86 targets even when the on-disk exe stub is unavailable.
        byte[] pePeek = new byte[0x200];
        if (source.Read(mainMod.Address, pePeek, pePeek.Length))
        {
            string memArch = GameMakerDataWinInspector.DetectPeArchitectureFromHeader(pePeek);
            if (memArch != "Unknown")
                exeArch = memArch;
        }

        if (ptrWidth == 4 || exeArch.Equals("x86", StringComparison.OrdinalIgnoreCase))
        {
            string diag = $"检测到 32 位 (x86) GameMaker 进程（{generation} · {runtimeKind} · Bytecode {bytecodeVer}）：当前实时反射仅支持 64 位 (x64) GameMaker 进程；可改用类 CE 扫描（Float64）或存档修改。";
            return new GameMakerDiscoveryResult(runtimeKind, bytecodeVer, 0, 0, [], budget.Bytes,
                Generation: generation, Architecture: "x86", Diagnostic: diag);
        }

        if (ptrWidth != 8)
            return new GameMakerDiscoveryResult(runtimeKind, bytecodeVer, 0, 0, [], budget.Bytes,
                Generation: generation, Architecture: exeArch);

        if (mainMod.Length <= 0 || mainMod.Length > MaxImageReadBytes)
        {
            string? diag = mainMod.Length > MaxImageReadBytes
                ? $"GameMaker 主模块体积 {mainMod.Length / (1024 * 1024)} MB 超出外部反射镜像上限（{MaxImageReadBytes / (1024 * 1024)} MB）；可改用类 CE 扫描（Float64）或存档修改。"
                : null;
            return new GameMakerDiscoveryResult(runtimeKind, bytecodeVer, 0, 0, [], budget.Bytes,
                Generation: generation, Architecture: "x64", Diagnostic: diag);
        }

        byte[] img = ReadModuleImage(source, mainMod.Address, mainMod.Length, out long modReadBytes);
        if (img.Length < 0x400)
            return new GameMakerDiscoveryResult(runtimeKind, bytecodeVer, 0, 0, [], modReadBytes,
                Generation: generation, Architecture: "x64");

        // 1. Find YYObjectBase, CInstance, DS_GCProxy, and RefDynamicArrayOfRValue vftables via standard x64 MSVC RTTI
        var vftYy = FindX64RttiVftables(img, mainMod.Address, "YYObjectBase");
        var vftCi = FindX64RttiVftables(img, mainMod.Address, "CInstance");
        var vftDsProxy = FindX64RttiVftables(img, mainMod.Address, "DS_GCProxy");
        var vftRefArray = FindX64RttiVftables(img, mainMod.Address, "RefDynamicArrayOfRValue");
        if (vftYy.Count == 0 && vftCi.Count == 0)
            return new GameMakerDiscoveryResult(runtimeKind, bytecodeVer, 0, 0, [], modReadBytes,
                Generation: generation, Architecture: "x64");

        var vftYySet = new HashSet<ulong>(vftYy);
        var vftCiSet = new HashSet<ulong>(vftCi);
        var vftDsProxySet = new HashSet<ulong>(vftDsProxy);
        var vftArraySet = new HashSet<ulong>(vftRefArray);
        foreach (ulong v in vftYy) vftArraySet.Add(v);
        var dataSections = ParseWritableSections(img);
        if (dataSections.Count == 0)
            return new GameMakerDiscoveryResult(runtimeKind, bytecodeVer, 0, 0, [], modReadBytes,
                Generation: generation, Architecture: "x64");

        long totalRead = modReadBytes;

        // 2. Locate GameMaker's master variable-name CHashMap<const char*, int> and global CDS_Map table in .data
        var varNames = DiscoverVariableNameMap(source, img, dataSections, ref totalRead);
        if (varNames.Count == 0)
            return new GameMakerDiscoveryResult(runtimeKind, bytecodeVer, 0, 0, [], totalRead,
                Generation: generation, Architecture: "x64");

        TryDiscoverDsMapTable(source, img, dataSections, vftDsProxySet, ref totalRead, out ulong dsMapTablePtr, out int dsMapCapacity);

        var objtNameSet = new HashSet<string>(
            dataInfo != null ? GameMakerDataWinInspector.TryReadObjectNames(dataInfo.DataFilePath, 2048) : [],
            StringComparer.OrdinalIgnoreCase);
        int expectedObjCount = dataInfo?.ObjectCount ?? 0;

        var discoveredObjects = new List<GameMakerLiveObject>();
        var seenObjectAddresses = new HashSet<ulong>();
        var seenDsMapIds = new HashSet<int>();
        var seenArrayAddresses = new HashSet<ulong>();
        int expandedDsMaps = 0;
        int expandedArrays = 0;
        int preferredYYVarsOffset = 0x08;

        // 3. Locate g_pGlobal (largest YYObjectBase CHashMap in .data), its nested structs, arrays, and live global ds_maps
        if (TryFindGlobalObject(source, img, dataSections, vftYySet, varNames, ref totalRead,
            out ulong globalPtr, out ulong globalVft, out int globalVarsOffset))
        {
            preferredYYVarsOffset = globalVarsOffset;
            seenObjectAddresses.Add(globalPtr);
            var globalRawVars = ReadYYVars(source, globalPtr, varNames, preferredYYVarsOffset, ref totalRead, out _);
            var globalScalars = FilterAndScoreVariables(globalRawVars, prefix: "global.", ownerAddr: globalPtr, ownerVft: globalVft, ownerObjectName: "global");

            // Expand gameplay VALUE_ARRAY containers on global (pre-sorted by priority keyword before the cap)
            var globalExistingNames = new HashSet<string>(globalScalars.Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
            int globalArraysAdded = 0;
            foreach (var gvar in globalRawVars
                .Where(v => v.Kind == ValueArray && IsPlausibleUserPtr(v.RawQword))
                .OrderByDescending(v => ScoreContainerCandidateName(v.Name, isDsMap: false))
                .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (globalArraysAdded >= 4) break;
                var arrVars = ExpandArrayVariables(
                    source, gvar.RawQword, gvar.Name, prefix: "global.",
                    ownerAddr: globalPtr, ownerVft: globalVft,
                    vftYySet, vftArraySet, varNames, preferredYYVarsOffset, seenArrayAddresses, ref totalRead);
                if (arrVars.Count == 0) continue;
                expandedArrays++;
                globalArraysAdded++;
                foreach (var av in arrVars)
                {
                    if (globalExistingNames.Add(av.Name))
                        globalScalars.Add(av);
                }
            }
            if (globalArraysAdded > 0)
            {
                globalScalars = globalScalars
                    .OrderByDescending(x => x.FieldScore)
                    .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            // Expand live gameplay global ds_maps (both GM2024 VALUE_REF and legacy GMS 2.3/2022 integer handles)
            var expandedGlobalLegacyHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (dsMapTablePtr != 0 && dsMapCapacity > 0)
            {
                int globalMapsAdded = 0;
                foreach (var gvar in globalRawVars
                    .OrderByDescending(v => ScoreContainerCandidateName(v.Name, isDsMap: true) + (v.Kind == ValueRef ? 10 : 0))
                    .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (globalMapsAdded >= 8) break;
                    bool isLegacyHandle = false;
                    int mapId;
                    if (TryExtractDsMapId(gvar, out mapId))
                    {
                        if (IsNoiseDsMapName(gvar.Name)) continue;
                    }
                    else if (TryExtractLegacyDsMapId(gvar, dsMapCapacity, out mapId))
                    {
                        if (IsNoiseDsMapName(gvar.Name)) continue;
                        isLegacyHandle = true;
                    }
                    else
                    {
                        continue;
                    }

                    if (seenDsMapIds.Contains(mapId)) continue;

                    var mapVars = ExpandDsMapVariables(
                        source, dsMapTablePtr, dsMapCapacity, mapId, gvar.Name,
                        ownerAddr: globalPtr, ownerVft: globalVft,
                        vftYySet, varNames, preferredYYVarsOffset,
                        includeStructValues: true, requireLegacyStrictValidation: isLegacyHandle, ref totalRead);
                    if (mapVars.Count == 0) continue;

                    seenDsMapIds.Add(mapId);
                    if (isLegacyHandle) expandedGlobalLegacyHandles.Add("global." + gvar.Name);
                    expandedDsMaps++;
                    globalMapsAdded++;
                    int mapScore = 24 + ScoreDsMapObject(gvar.Name, mapVars);
                    discoveredObjects.Add(new GameMakerLiveObject(
                        Identity: $"gm:dsmap:global:{SanitizeId(gvar.Name)}:{mapId}",
                        DisplayName: $"global.{gvar.Name}",
                        ObjectAddress: globalPtr,
                        ExpectedVftable: globalVft,
                        ObjectScore: mapScore,
                        Variables: mapVars.Take(MaxFieldsPerObject).ToArray()));
                }
            }

            if (expandedGlobalLegacyHandles.Count > 0)
                globalScalars.RemoveAll(v => expandedGlobalLegacyHandles.Contains(v.Name));

            if (globalScalars.Count > 0)
            {
                discoveredObjects.Add(new GameMakerLiveObject(
                    Identity: $"gm:global:0x{globalPtr:X}",
                    DisplayName: "global (全局变量)",
                    ObjectAddress: globalPtr,
                    ExpectedVftable: globalVft,
                    ObjectScore: 65 + Math.Min(40, globalScalars.Count * 2),
                    Variables: globalScalars.Take(MaxFieldsPerObject).ToArray()));
            }

            // Inspect top nested YYObjectBase structs on global (pre-sorted by priority keyword before the cap)
            int nestedAdded = 0;
            foreach (var gvar in globalRawVars
                .Where(v => v.Kind == ValueObject && IsPlausibleUserPtr(v.RawQword))
                .OrderByDescending(v => ScoreContainerCandidateName(v.Name, isDsMap: false))
                .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (nestedAdded >= 6) break;
                if (IsNoiseIdentifier(gvar.Name) || !seenObjectAddresses.Add(gvar.RawQword)) continue;
                if (!VerifyObjectVftable(source, gvar.RawQword, vftYySet, ref totalRead, out ulong subVft)) continue;

                var subRaw = ReadYYVars(source, gvar.RawQword, varNames, preferredYYVarsOffset, ref totalRead, out _);
                var subScalars = FilterAndScoreVariables(subRaw, prefix: "", ownerAddr: gvar.RawQword, ownerVft: subVft, ownerObjectName: gvar.Name);
                bool hasSubBuiltinToggle = subScalars.Any(v => v.IsBoolean
                    && Unity.UnityMonoRuntimeDiscovery.IsBuiltinGameplayToggle(gvar.Name, v.SourceName, "Bool"));
                if (subScalars.Count < 2 && !hasSubBuiltinToggle) continue;

                int score = ScoreObjectName(gvar.Name, subScalars);
                if (score < 20) continue;
                discoveredObjects.Add(new GameMakerLiveObject(
                    Identity: $"gm:struct:{SanitizeId(gvar.Name)}:0x{gvar.RawQword:X}",
                    DisplayName: $"global.{gvar.Name}",
                    ObjectAddress: gvar.RawQword,
                    ExpectedVftable: subVft,
                    ObjectScore: score,
                    Variables: subScalars.Take(MaxFieldsPerObject).ToArray()));
                nestedAdded++;
            }
        }

        // 4. Scan private RW heap for live CInstance objects (nearest to g_pGlobal first -> < 100 ms!)
        int scannedInstances = 0;
        var totalHeapClassCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (vftCi.Count > 0)
        {
            var cinstAddrs = ScanHeapForVftables(source, vftCiSet, globalPtr, ref totalRead);
            scannedInstances = cinstAddrs.Count;

            // Dynamically probe CInstance.m_pObject and CObjectGM.m_pName offsets across GMS 2.3–GM2024 builds
            (int probedObjOff, int probedNameOff) = ProbeCInstanceLayout(
                source, cinstAddrs, objtNameSet, expectedObjCount, ref totalRead);

            var candidates = new List<(int Score, string ClassName, ulong Addr, ulong Vft, ulong ObjPtrAddr, ulong ObjPtr, List<GameMakerLiveVariable> Vars)>();
            foreach (ulong ciAddr in cinstAddrs)
            {
                if (!seenObjectAddresses.Add(ciAddr)) continue;
                string className = ReadCInstanceObjectName(source, ciAddr, probedObjOff, probedNameOff, objtNameSet, ref totalRead, out ulong ciObjPtrAddr, out ulong ciObjPtr);
                if (string.IsNullOrEmpty(className)) continue;

                totalHeapClassCounts[className] = totalHeapClassCounts.GetValueOrDefault(className) + 1;
                if (IsNoiseObjectName(className)) continue;

                var rawVars = ReadYYVars(source, ciAddr, varNames, preferredYYVarsOffset, ref totalRead, out int resolvedOffset);
                if (rawVars.Count == 0) continue;
                if (resolvedOffset > 0) preferredYYVarsOffset = resolvedOffset;

                if (!VerifyObjectVftable(source, ciAddr, vftCiSet, ref totalRead, out ulong vft)) continue;
                var scalars = FilterAndScoreVariables(rawVars, prefix: "", ownerAddr: ciAddr, ownerVft: vft, ownerObjectName: className,
                    ownerObjPtrAddr: ciObjPtrAddr, expectedObjPtr: ciObjPtr);
                var existingNames = new HashSet<string>(scalars.Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
                bool addedContainerFields = false;

                // Inline live gameplay scalar ds_maps referenced directly by this CInstance (pre-sorted by priority keyword)
                if (dsMapTablePtr != 0 && dsMapCapacity > 0)
                {
                    int instanceMapsAdded = 0;
                    var expandedLegacyHandleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var rv in rawVars
                        .OrderByDescending(v => ScoreContainerCandidateName(v.Name, isDsMap: true) + (v.Kind == ValueRef ? 10 : 0))
                        .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (instanceMapsAdded >= 6) break;
                        bool isLegacyHandle = false;
                        int mapId;
                        if (TryExtractDsMapId(rv, out mapId))
                        {
                            if (IsNoiseDsMapName(rv.Name)) continue;
                        }
                        else if (TryExtractLegacyDsMapId(rv, dsMapCapacity, out mapId))
                        {
                            if (IsNoiseDsMapName(rv.Name)) continue;
                            isLegacyHandle = true;
                        }
                        else
                        {
                            continue;
                        }

                        var mapVars = ExpandDsMapVariables(
                            source, dsMapTablePtr, dsMapCapacity, mapId, rv.Name,
                            ownerAddr: ciAddr, ownerVft: vft,
                            vftYySet, varNames, preferredYYVarsOffset,
                            includeStructValues: false, requireLegacyStrictValidation: isLegacyHandle, ref totalRead);
                        if (mapVars.Count == 0) continue;

                        if (isLegacyHandle) expandedLegacyHandleNames.Add(rv.Name);
                        expandedDsMaps++;
                        instanceMapsAdded++;
                        addedContainerFields = true;
                        foreach (var mv in mapVars)
                        {
                            if (existingNames.Add(mv.Name))
                                scalars.Add(ciObjPtrAddr != 0
                                    ? mv with { OwnerObjectPtrAddress = ciObjPtrAddr, ExpectedObjectPtr = ciObjPtr }
                                    : mv);
                        }
                    }

                    if (expandedLegacyHandleNames.Count > 0)
                        scalars.RemoveAll(v => expandedLegacyHandleNames.Contains(v.Name));
                }

                // Inline small gameplay VALUE_ARRAY containers (pre-sorted by priority keyword before the cap)
                int instanceArraysAdded = 0;
                foreach (var rv in rawVars
                    .Where(v => v.Kind == ValueArray && IsPlausibleUserPtr(v.RawQword))
                    .OrderByDescending(v => ScoreContainerCandidateName(v.Name, isDsMap: false))
                    .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (instanceArraysAdded >= 4) break;

                    var arrVars = ExpandArrayVariables(
                        source, rv.RawQword, rv.Name, prefix: "",
                        ownerAddr: ciAddr, ownerVft: vft,
                        vftYySet, vftArraySet, varNames, preferredYYVarsOffset, seenArrayAddresses, ref totalRead);
                    if (arrVars.Count == 0) continue;

                    expandedArrays++;
                    instanceArraysAdded++;
                    addedContainerFields = true;
                    foreach (var av in arrVars)
                    {
                        if (existingNames.Add(av.Name))
                            scalars.Add(ciObjPtrAddr != 0
                                ? av with { OwnerObjectPtrAddress = ciObjPtrAddr, ExpectedObjectPtr = ciObjPtr }
                                : av);
                    }
                }

                // Inline 1-hop nested gameplay VALUE_OBJECT structs on this CInstance (e.g., obj_player.stats / obj_player.inventory)
                int instanceStructsAdded = 0;
                var seenNestedStructs = new HashSet<ulong> { ciAddr };
                foreach (var rv in rawVars
                    .Where(v => v.Kind == ValueObject && IsPlausibleUserPtr(v.RawQword))
                    .OrderByDescending(v => ScoreContainerCandidateName(v.Name, isDsMap: false))
                    .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (instanceStructsAdded >= 4) break;
                    if (IsNoiseIdentifier(rv.Name) || !seenNestedStructs.Add(rv.RawQword)) continue;
                    if (!VerifyObjectVftable(source, rv.RawQword, vftYySet, ref totalRead, out ulong subVft)) continue;

                    var subRaw = ReadYYVars(source, rv.RawQword, varNames, preferredYYVarsOffset, ref totalRead, out _);
                    if (subRaw.Count == 0) continue;
                    var subScalars = FilterAndScoreVariables(subRaw, prefix: rv.Name + ".",
                        ownerAddr: rv.RawQword, ownerVft: subVft, ownerObjectName: rv.Name,
                        ownerObjPtrAddr: ciObjPtrAddr, expectedObjPtr: ciObjPtr);
                    if (subScalars.Count == 0) continue;

                    instanceStructsAdded++;
                    addedContainerFields = true;
                    foreach (var sv in subScalars.Take(24))
                    {
                        if (existingNames.Add(sv.Name))
                            scalars.Add(sv with { LabelPrefix = rv.Name });
                    }
                }

                if (addedContainerFields)
                {
                    scalars = scalars
                        .OrderByDescending(x => x.FieldScore)
                        .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                if (scalars.Count == 0) continue;

                int objScore = ScoreObjectName(className, scalars)
                    + (scalars.Any(v => v.DsMapNodeKeyPtrAddress != 0 || v.ArrayDataPtrAddress != 0) ? 24 : 0);
                if (objScore < 18) continue;

                candidates.Add((objScore, className, ciAddr, vft, ciObjPtrAddr, ciObjPtr, scalars));
            }

            // Keep at most MaxInstancesPerObjectClass per class name so identical instances don't flood 2窗
            var perClassCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in candidates.OrderByDescending(x => x.Score).ThenByDescending(x => x.Vars.Count))
            {
                perClassCount.TryGetValue(c.ClassName, out int existing);
                if (existing >= MaxInstancesPerObjectClass) continue;
                perClassCount[c.ClassName] = existing + 1;

                string suffix = existing > 0 ? $" #{existing + 1}" : "";
                discoveredObjects.Add(new GameMakerLiveObject(
                    Identity: $"gm:inst:{SanitizeId(c.ClassName)}:0x{c.Addr:X}",
                    DisplayName: $"{c.ClassName}{suffix}",
                    ObjectAddress: c.Addr,
                    ExpectedVftable: c.Vft,
                    ObjectScore: c.Score,
                    Variables: c.Vars.Take(MaxFieldsPerObject).ToArray(),
                    RawClassName: c.ClassName,
                    ObjectPtrAddress: c.ObjPtrAddr,
                    ExpectedObjectPtr: c.ObjPtr));
            }
        }

        var ordered = discoveredObjects
            .OrderByDescending(o => o.ObjectScore)
            .ThenByDescending(o => o.Variables.Count)
            .Take(MaxObjectsReturned)
            .ToList();

        // 5. Cross-game generic companion promotion:
        //    When the primary controller/manager object lacks direct HP/vital fields or global currencies,
        //    promote live HP/HP_MAX from unique singleton CInstances (count == 1 in room) and compact global
        //    currency ds_maps directly onto the primary view (preserving each variable's exact own write guards).
        if (ordered.Count > 1)
            ordered[0] = PromoteCompanionSingletonFields(ordered[0], ordered, totalHeapClassCounts);

        return new GameMakerDiscoveryResult(runtimeKind, bytecodeVer, varNames.Count, scannedInstances, ordered, totalRead,
            expandedDsMaps, generation, "x64", null, expandedArrays);
    }

    static GameMakerLiveObject PromoteCompanionSingletonFields(
        GameMakerLiveObject primary,
        List<GameMakerLiveObject> ordered,
        Dictionary<string, int> totalHeapClassCounts)
    {
        var merged = new List<GameMakerLiveVariable>(primary.Variables);
        var seenAddrs = new HashSet<ulong>(merged.Select(v => v.RValueAddress));
        var seenNames = new HashSet<string>(merged.Select(v => v.Name), StringComparer.OrdinalIgnoreCase);

        bool primaryHasVital = merged.Any(v => IsCoreVitalFieldName(v.SourceName));
        int promotedVitals = 0;
        int promotedCurrencies = 0;

        for (int i = 1; i < ordered.Count; i++)
        {
            var other = ordered[i];

            // A) Unique singleton CInstance holding live positive HP/Health (e.g. obj_player / obj_base / obj_castle_wall)
            //    Skip combat unit/enemy/mob/projectile instances so single spawned units don't impersonate player/base HP.
            if (!primaryHasVital && promotedVitals < 2
                && !string.IsNullOrEmpty(other.RawClassName)
                && totalHeapClassCounts.GetValueOrDefault(other.RawClassName) == 1
                && !IsCombatUnitClassName(other.RawClassName))
            {
                string ownerShort = StripObjPrefix(other.RawClassName);
                foreach (var v in other.Variables)
                {
                    if (promotedVitals >= 2) break;
                    if (!IsCoreVitalFieldName(v.SourceName) || v.IsBoolean) continue;
                    if (v.InitialValue is <= 0 or >= 1_000_000_000) continue;
                    if (!seenAddrs.Add(v.RValueAddress)) continue;

                    string promotedName = $"{ownerShort}.{v.Name}";
                    if (!seenNames.Add(promotedName)) continue;

                    merged.Add(v with
                    {
                        Name = promotedName,
                        FieldScore = Math.Max(v.FieldScore, 62),
                        OwnerObjectAddress = v.OwnerObjectAddress != 0 ? v.OwnerObjectAddress : other.ObjectAddress,
                        OwnerExpectedVftable = v.OwnerExpectedVftable != 0 ? v.OwnerExpectedVftable : other.ExpectedVftable,
                        LabelPrefix = ownerShort
                    });
                    promotedVitals++;
                }
            }

            // B) Compact global currency/resource ds_map (e.g. global.META_RESOURCES / global.CURRENCIES)
            if (promotedCurrencies < 8
                && other.Identity.StartsWith("gm:dsmap:global:", StringComparison.Ordinal)
                && other.Variables.Count is >= 1 and <= 12
                && HasPriorityDsMapKeyword(other.DisplayName))
            {
                string mapShort = other.DisplayName.StartsWith("global.", StringComparison.OrdinalIgnoreCase)
                    ? other.DisplayName[7..] : other.DisplayName;
                foreach (var v in other.Variables)
                {
                    if (promotedCurrencies >= 8) break;
                    if (v.IsBoolean || !seenAddrs.Add(v.RValueAddress)) continue;
                    string promotedName = v.Name.StartsWith(mapShort + ".", StringComparison.OrdinalIgnoreCase)
                        ? v.Name
                        : $"{mapShort}.{v.Name}";
                    if (!seenNames.Add(promotedName)) continue;

                    merged.Add(v with
                    {
                        Name = promotedName,
                        FieldScore = Math.Max(v.FieldScore, 46),
                        OwnerObjectAddress = v.OwnerObjectAddress != 0 ? v.OwnerObjectAddress : other.ObjectAddress,
                        OwnerExpectedVftable = v.OwnerExpectedVftable != 0 ? v.OwnerExpectedVftable : other.ExpectedVftable,
                        LabelPrefix = v.LabelPrefix ?? mapShort
                    });
                    promotedCurrencies++;
                }
            }
        }

        if (promotedVitals == 0 && promotedCurrencies == 0)
            return primary;

        var finalVars = merged
            .OrderByDescending(v => v.FieldScore)
            .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxPrimaryObjectFields)
            .ToArray();

        return primary with { Variables = finalVars };
    }

    static bool IsCoreVitalFieldName(string name)
    {
        string low = name.ToLowerInvariant();
        return low is "hp" or "hp_max" or "max_hp" or "hpmax" or "maxhp" or "cur_hp" or "current_hp"
            or "health" or "health_max" or "max_health" or "current_health" or "life" or "max_life";
    }

    static bool IsCombatUnitClassName(string className)
    {
        string low = className.ToLowerInvariant();
        return low.Contains("_unit_", StringComparison.Ordinal) || low.StartsWith("obj_unit", StringComparison.Ordinal)
            || low.Contains("enemy", StringComparison.Ordinal) || low.Contains("mob", StringComparison.Ordinal)
            || low.Contains("monster", StringComparison.Ordinal) || low.Contains("minion", StringComparison.Ordinal)
            || low.Contains("goblin", StringComparison.Ordinal) || low.Contains("skeleton", StringComparison.Ordinal)
            || low.Contains("bullet", StringComparison.Ordinal) || low.Contains("projectile", StringComparison.Ordinal);
    }

    static string StripObjPrefix(string className)
    {
        if (className.StartsWith("obj_", StringComparison.OrdinalIgnoreCase) && className.Length > 4)
            return className[4..];
        if (className.StartsWith("o_", StringComparison.OrdinalIgnoreCase) && className.Length > 2)
            return className[2..];
        return className;
    }

    readonly record struct RawYYVar(string Name, int Kind, int RawKind, double DoubleVal, ulong RawQword, ulong RValueAddr);

    readonly record struct RawDsMapEntry(
        string Key,
        int Kind,
        int RawKind,
        double DoubleVal,
        ulong RawQword,
        ulong RValueAddr,
        ulong NodeKeyPtrAddr,
        ulong ExpectedKeyAddr);

    static bool TryExtractDsMapId(RawYYVar v, out int mapId)
    {
        mapId = -1;
        if (v.Kind != ValueRef) return false;
        uint refType = (uint)(v.RawQword >> 32);
        if (refType != RefTypeDsMap) return false;
        uint rawId = (uint)(v.RawQword & 0xFFFFFFFFUL);
        if (rawId > 200000u) return false;
        mapId = (int)rawId;
        return true;
    }

    static bool TryExtractLegacyDsMapId(RawYYVar v, int dsMapCapacity, out int mapId)
    {
        mapId = -1;
        if (dsMapCapacity <= 0) return false;
        if (v.Kind is not (ValueReal or ValueInt32 or ValueInt64)) return false;
        if (!LooksLikeDsMapContainerName(v.Name)) return false;

        long rawId;
        if (v.Kind == ValueReal)
        {
            if (!double.IsFinite(v.DoubleVal) || v.DoubleVal < 0d || v.DoubleVal >= dsMapCapacity)
                return false;
            double rounded = Math.Truncate(v.DoubleVal);
            if (Math.Abs(v.DoubleVal - rounded) > 1e-9) return false;
            rawId = (long)rounded;
        }
        else if (v.Kind == ValueInt32)
        {
            rawId = (int)(v.RawQword & 0xFFFFFFFFUL);
        }
        else
        {
            rawId = unchecked((long)v.RawQword);
        }

        if (rawId < 0 || rawId >= dsMapCapacity || rawId > 200000L)
            return false;
        mapId = (int)rawId;
        return true;
    }

    static bool LooksLikeDsMapContainerName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length < 3) return false;
        string low = name.ToLowerInvariant();
        // Never classify core scalar vitals or obvious scalar counters as ds_map handles
        if (IsCoreVitalFieldName(low) || low is "gold" or "coin" or "coins" or "money" or "cash"
            or "mana" or "mp" or "stamina" or "energy" or "shield" or "armor" or "score" or "level"
            or "lvl" or "exp" or "xp" or "ammo" or "damage" or "dmg" or "speed" or "wave" or "day"
            or "lives" or "count" or "amount" or "max" or "min" or "index" or "id" or "state")
            return false;
        foreach (string kw in LegacyDsMapContainerKeywords)
        {
            if (low.Contains(kw, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    static bool IsValidIdentifierKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length is < 2 or > 48) return false;
        if (!char.IsAsciiLetter(key[0]) && key[0] != '_') return false;
        for (int i = 1; i < key.Length; i++)
        {
            char c = key[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
        }
        return true;
    }

    internal static bool TryExtractNumericRValue(int kind, double dval, ulong qval, out double numericVal)
    {
        switch (kind)
        {
            case ValueReal:
                numericVal = dval;
                return double.IsFinite(dval);
            case ValueBool:
                if (!double.IsFinite(dval))
                {
                    numericVal = 0d;
                    return false;
                }
                numericVal = dval != 0d ? 1d : 0d;
                return true;
            case ValueInt32:
                numericVal = unchecked((int)(qval & 0xFFFFFFFFUL));
                return true;
            case ValueInt64:
                numericVal = unchecked((long)qval);
                return true;
            default:
                numericVal = 0d;
                return false;
        }
    }

    static bool TryDiscoverDsMapTable(
        IMemorySource source,
        byte[] img,
        List<(int Rva, int Size)> dataSections,
        HashSet<ulong> vftDsProxy,
        ref long readBytes,
        out ulong tablePtr,
        out int capacity)
    {
        tablePtr = 0;
        capacity = 0;
        byte[] entryHdr = new byte[24];
        byte[] innerHdr = new byte[16];
        byte[] proxyHdr = new byte[0x80];
        int requiredValidMaps = vftDsProxy.Count > 0 ? 3 : 2;

        foreach (var (rva, sz) in dataSections)
        {
            int end = Math.Min(rva + sz, img.Length);
            for (int off = rva; off <= end - 8; off += 8)
            {
                ulong ptr = BinaryPrimitives.ReadUInt64LittleEndian(img.AsSpan(off, 8));
                if (!IsPlausibleUserPtr(ptr)) continue;

                // GM2024/GMS2.3 global CArray/pool header places capacity immediately before (off - 8) or after (off + 8) the pointer
                int cap = 0;
                if (off >= rva + 8)
                {
                    ulong prevQ = BinaryPrimitives.ReadUInt64LittleEndian(img.AsSpan(off - 8, 8));
                    if (prevQ is >= 16 and <= 200000) cap = (int)prevQ;
                }
                if (cap == 0 && off + 16 <= end)
                {
                    int nextI = BinaryPrimitives.ReadInt32LittleEndian(img.AsSpan(off + 8, 4));
                    if (nextI is >= 16 and <= 200000) cap = nextI;
                }
                if (cap == 0) continue;

                int sampleCount = Math.Min(cap, 512);
                byte[] slots = new byte[sampleCount * 8];
                if (!source.Read(ptr, slots, slots.Length)) continue;
                readBytes += slots.Length;

                int validMaps = 0;
                int checkedEntries = 0;
                int proxyChecked = 0;
                // Sample across the whole pool (early slots may be freed or lack GCProxy)
                int stride = sampleCount > 128 ? 3 : 1;
                for (int i = 0; i < sampleCount && checkedEntries < 128 && validMaps < requiredValidMaps; i += stride)
                {
                    ulong entryPtr = BinaryPrimitives.ReadUInt64LittleEndian(slots.AsSpan(i * 8, 8));
                    if (!IsPlausibleUserPtr(entryPtr)) continue;
                    checkedEntries++;

                    if (!source.Read(entryPtr, entryHdr, entryHdr.Length)) continue;
                    readBytes += entryHdr.Length;

                    ulong innerPtr = BinaryPrimitives.ReadUInt64LittleEndian(entryHdr.AsSpan(0, 8));
                    ulong proxyPtr = BinaryPrimitives.ReadUInt64LittleEndian(entryHdr.AsSpan(16, 8));
                    if (!IsPlausibleUserPtr(innerPtr)) continue;

                    bool proxyVerified = false;
                    if (vftDsProxy.Count > 0)
                    {
                        if (!IsPlausibleUserPtr(proxyPtr)) continue;
                        if (proxyChecked++ >= 24) break;
                        if (!source.Read(proxyPtr, proxyHdr, proxyHdr.Length)) continue;
                        readBytes += proxyHdr.Length;

                        ulong pvft = BinaryPrimitives.ReadUInt64LittleEndian(proxyHdr.AsSpan(0, 8));
                        if (!vftDsProxy.Contains(pvft)) continue;
                        foreach (int typeOff in CandidateDsProxyTypeOffsets)
                        {
                            if (typeOff + 4 <= proxyHdr.Length
                                && BinaryPrimitives.ReadInt32LittleEndian(proxyHdr.AsSpan(typeOff, 4)) == DsTypeMap)
                            {
                                proxyVerified = true;
                                break;
                            }
                        }
                        if (!proxyVerified) continue;
                    }

                    if (!source.Read(innerPtr, innerHdr, innerHdr.Length)) continue;
                    readBytes += innerHdr.Length;

                    ulong bucketsPtr = BinaryPrimitives.ReadUInt64LittleEndian(innerHdr.AsSpan(0, 8));
                    int mask = BinaryPrimitives.ReadInt32LittleEndian(innerHdr.AsSpan(8, 4));
                    int count = BinaryPrimitives.ReadInt32LittleEndian(innerHdr.AsSpan(12, 4));
                    if (!IsPlausibleUserPtr(bucketsPtr) || mask is < 7 or > 65535
                        || ((mask + 1) & mask) != 0 || count is < 0 or > 50000)
                        continue;

                    if (!proxyVerified)
                    {
                        if (count <= 0) continue;
                        if (!VerifyAtLeastOneDsMapNode(source, bucketsPtr, mask, ref readBytes)) continue;
                    }

                    validMaps++;
                }

                if (validMaps >= requiredValidMaps)
                {
                    tablePtr = ptr;
                    capacity = cap;
                    return true;
                }
            }
        }
        return false;
    }

    static bool VerifyAtLeastOneDsMapNode(IMemorySource source, ulong bucketsPtr, int mask, ref long readBytes)
    {
        int checkBuckets = Math.Min(mask + 1, 256);
        byte[] bbuf = new byte[checkBuckets * 16];
        if (!source.Read(bucketsPtr, bbuf, bbuf.Length)) return false;
        readBytes += bbuf.Length;
        byte[] nbuf = new byte[64];
        for (int b = 0; b < checkBuckets; b++)
        {
            ulong head = BinaryPrimitives.ReadUInt64LittleEndian(bbuf.AsSpan(b * 16, 8));
            if (!IsPlausibleUserPtr(head)) continue;
            if (!source.Read(head, nbuf, nbuf.Length)) continue;
            readBytes += nbuf.Length;
            ulong pKey = BinaryPrimitives.ReadUInt64LittleEndian(nbuf.AsSpan(0x18, 8));
            if (pKey != head + 0x20UL) continue;
            int kKind = BinaryPrimitives.ReadInt32LittleEndian(nbuf.AsSpan(0x2C, 4)) & 0x1F;
            if (kKind == ValueString)
            {
                ulong kRaw = BinaryPrimitives.ReadUInt64LittleEndian(nbuf.AsSpan(0x20, 8));
                if (!IsPlausibleUserPtr(kRaw)) continue;
                ulong strPtr = ReadUInt64(source, kRaw, ref readBytes);
                if (IsPlausibleAddress(strPtr) && ReadAsciiCString(source, strPtr, 64, ref readBytes).Length >= 1)
                    return true;
            }
            else if (kKind is ValueReal or ValueInt32 or ValueInt64)
            {
                return true;
            }
        }
        return false;
    }

    static List<RawDsMapEntry> ReadDsMapEntries(
        IMemorySource source,
        ulong tablePtr,
        int capacity,
        int mapId,
        ref long readBytes)
    {
        if (mapId < 0 || mapId >= capacity) return [];
        ulong entryPtr = ReadUInt64(source, tablePtr + (ulong)mapId * 8UL, ref readBytes);
        if (!IsPlausibleUserPtr(entryPtr)) return [];

        ulong innerPtr = ReadUInt64(source, entryPtr, ref readBytes);
        if (!IsPlausibleUserPtr(innerPtr)) return [];

        byte[] innerHdr = new byte[16];
        if (!source.Read(innerPtr, innerHdr, innerHdr.Length)) return [];
        readBytes += innerHdr.Length;

        ulong bucketsPtr = BinaryPrimitives.ReadUInt64LittleEndian(innerHdr.AsSpan(0, 8));
        int mask = BinaryPrimitives.ReadInt32LittleEndian(innerHdr.AsSpan(8, 4));
        int count = BinaryPrimitives.ReadInt32LittleEndian(innerHdr.AsSpan(12, 4));
        if (!IsPlausibleUserPtr(bucketsPtr) || mask is < 7 or > 4095
            || ((mask + 1) & mask) != 0 || count is < 1 or > 512)
            return [];

        int numBuckets = mask + 1;
        byte[] bbuf = new byte[numBuckets * 16];
        if (!source.Read(bucketsPtr, bbuf, bbuf.Length)) return [];
        readBytes += bbuf.Length;

        var entries = new List<RawDsMapEntry>(Math.Min(count, 512));
        var visited = new HashSet<ulong>();
        byte[] nbuf = new byte[64];

        for (int b = 0; b < numBuckets && visited.Count < count + 32; b++)
        {
            ulong node = BinaryPrimitives.ReadUInt64LittleEndian(bbuf.AsSpan(b * 16, 8));
            int chainGuard = 0;
            while (IsPlausibleUserPtr(node) && chainGuard++ < 32 && visited.Add(node))
            {
                if (!source.Read(node, nbuf, nbuf.Length)) break;
                readBytes += nbuf.Length;

                ulong next = BinaryPrimitives.ReadUInt64LittleEndian(nbuf.AsSpan(0x00, 8));
                ulong pKey = BinaryPrimitives.ReadUInt64LittleEndian(nbuf.AsSpan(0x18, 8));
                if (pKey != node + 0x20UL) break;

                ulong kRaw = BinaryPrimitives.ReadUInt64LittleEndian(nbuf.AsSpan(0x20, 8));
                int kKind = BinaryPrimitives.ReadInt32LittleEndian(nbuf.AsSpan(0x2C, 4)) & 0x1F;
                if (kKind == ValueString && IsPlausibleUserPtr(kRaw))
                {
                    ulong strPtr = ReadUInt64(source, kRaw, ref readBytes);
                    string key = IsPlausibleAddress(strPtr) ? ReadAsciiCString(source, strPtr, 64, ref readBytes) : "";
                    if (key.Length is >= 1 and <= 64)
                    {
                        ulong vRaw = BinaryPrimitives.ReadUInt64LittleEndian(nbuf.AsSpan(0x30, 8));
                        double vDbl = BinaryPrimitives.ReadDoubleLittleEndian(nbuf.AsSpan(0x30, 8));
                        int vRawKind = BinaryPrimitives.ReadInt32LittleEndian(nbuf.AsSpan(0x3C, 4));
                        int vKind = vRawKind & 0x1F;
                        if (vKind is ValueReal or ValueBool or ValueInt32 or ValueInt64 or ValueObject)
                        {
                            entries.Add(new RawDsMapEntry(
                                Key: key,
                                Kind: vKind,
                                RawKind: vRawKind,
                                DoubleVal: vDbl,
                                RawQword: vRaw,
                                RValueAddr: node + 0x30UL,
                                NodeKeyPtrAddr: node + 0x18UL,
                                ExpectedKeyAddr: node + 0x20UL));
                        }
                    }
                }
                node = next;
            }
        }
        return entries;
    }

    static List<GameMakerLiveVariable> ExpandDsMapVariables(
        IMemorySource source,
        ulong tablePtr,
        int capacity,
        int mapId,
        string mapName,
        ulong ownerAddr,
        ulong ownerVft,
        HashSet<ulong> vftYySet,
        Dictionary<int, string> varNames,
        int preferredYYVarsOffset,
        bool includeStructValues,
        bool requireLegacyStrictValidation,
        ref long readBytes)
    {
        var entries = ReadDsMapEntries(source, tablePtr, capacity, mapId, ref readBytes);
        if (entries.Count == 0) return [];

        int scalarCount = entries.Count(e => e.Kind is ValueReal or ValueBool or ValueInt32 or ValueInt64);
        int objCount = entries.Count(e => e.Kind == ValueObject);

        if (requireLegacyStrictValidation)
        {
            // Strict false-positive guard for legacy GMS 2.3/2022 plain-integer ds_map handles:
            // require >= 2 valid ASCII identifier string keys with numeric (or valid struct) values,
            // and >= 75% identifier-key ratio across the map.
            int validIdentNumeric = entries.Count(e =>
                IsValidIdentifierKey(e.Key)
                && TryExtractNumericRValue(e.Kind, e.DoubleVal, e.RawQword, out _));
            int validIdentStruct = includeStructValues
                ? entries.Count(e => IsValidIdentifierKey(e.Key) && e.Kind == ValueObject && IsPlausibleUserPtr(e.RawQword))
                : 0;
            int validIdentTotal = entries.Count(e => IsValidIdentifierKey(e.Key));
            if (validIdentNumeric < 2 && validIdentStruct < 2)
                return [];
            if (validIdentTotal * 4 < entries.Count * 3)
                return [];
        }

        var vars = new List<GameMakerLiveVariable>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Case A: Direct scalar ds_map (e.g. resources -> water=50, wood=80, wheat=0, gold=0, ...)
        if (scalarCount >= 1 && scalarCount * 10 >= entries.Count * 6 && entries.Count <= 256)
        {
            bool priorityMap = HasPriorityDsMapKeyword(mapName) || requireLegacyStrictValidation;
            foreach (var e in entries)
            {
                if (!TryExtractNumericRValue(e.Kind, e.DoubleVal, e.RawQword, out double numVal)) continue;
                if (IsNoiseIdentifier(e.Key)) continue;
                if (requireLegacyStrictValidation && !IsValidIdentifierKey(e.Key)) continue;

                int score = ScoreDsMapScalarEntry(mapName, e.Key, numVal, e.Kind == ValueBool, priorityMap);
                if (score <= 0) continue;

                string fullName = $"{mapName}.{e.Key}";
                if (!seen.Add(fullName)) continue;

                vars.Add(new GameMakerLiveVariable(
                    Name: fullName,
                    SourceName: e.Key,
                    RValueAddress: e.RValueAddr,
                    ExpectedRawKind: e.RawKind,
                    IsBoolean: e.Kind == ValueBool,
                    InitialValue: numVal,
                    FieldScore: score,
                    OwnerObjectAddress: ownerAddr,
                    OwnerExpectedVftable: ownerVft,
                    DsMapNodeKeyPtrAddress: e.NodeKeyPtrAddr,
                    ExpectedDsMapKeyAddress: e.ExpectedKeyAddr,
                    LabelPrefix: mapName));
            }
            if (requireLegacyStrictValidation && vars.Count < 2)
                return [];
            return vars
                .OrderByDescending(v => v.FieldScore)
                .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Case B: Struct-valued ds_map (e.g. global.META_RESOURCES -> meta_crystal -> { amount: 12 }, star -> { amount: 16 })
        if (includeStructValues && objCount >= 1 && objCount <= 32 && HasPriorityDsMapKeyword(mapName))
        {
            foreach (var e in entries)
            {
                if (e.Kind != ValueObject || !IsPlausibleUserPtr(e.RawQword)) continue;
                if (IsNoiseIdentifier(e.Key)) continue;
                if (!VerifyObjectVftable(source, e.RawQword, vftYySet, ref readBytes, out ulong subVft)) continue;

                var subRaw = ReadYYVars(source, e.RawQword, varNames, preferredYYVarsOffset, ref readBytes, out _);
                foreach (var sv in subRaw)
                {
                    if (sv.Kind is not (ValueReal or ValueInt32 or ValueInt64)) continue;
                    if (!TryExtractNumericRValue(sv.Kind, sv.DoubleVal, sv.RawQword, out double subVal)) continue;
                    if (subVal == -4.0 || subVal == -1.0) continue;
                    if (IsNoiseIdentifier(sv.Name)) continue;
                    if (!IsCompactQuantityField(sv.Name)) continue;

                    string fullName = $"{e.Key}.{sv.Name}";
                    if (!seen.Add(fullName)) continue;

                    int score = 44 + (subVal > 0 ? 4 : 0);
                    vars.Add(new GameMakerLiveVariable(
                        Name: fullName,
                        SourceName: $"{e.Key}_{sv.Name}",
                        RValueAddress: sv.RValueAddr,
                        ExpectedRawKind: sv.RawKind,
                        IsBoolean: false,
                        InitialValue: subVal,
                        FieldScore: score,
                        OwnerObjectAddress: e.RawQword,
                        OwnerExpectedVftable: subVft,
                        LabelPrefix: mapName));
                }
            }
            if (requireLegacyStrictValidation && vars.Count < 2)
                return [];
            return vars
                .OrderByDescending(v => v.FieldScore)
                .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return [];
    }

    static bool LooksLikeGameplayArrayName(string name)
    {
        if (IsNoiseIdentifier(name)) return false;
        string low = name.ToLowerInvariant();
        foreach (string bad in NoiseArrayKeywords)
        {
            if (low.Contains(bad, StringComparison.Ordinal)) return false;
        }
        foreach (string good in GameplayArrayKeywords)
        {
            if (low.Contains(good, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    static bool TryReadDynamicArray(
        IMemorySource source,
        ulong arrayObjPtr,
        HashSet<ulong> vftArraySet,
        ref long readBytes,
        out ulong pArray,
        out int length,
        out ulong pArrayFieldAddr,
        out byte[] elemBytes)
    {
        pArray = 0;
        length = 0;
        pArrayFieldAddr = 0;
        elemBytes = [];

        // Try reading 0x98 bytes (covers YYObjectBase-derived GM2022–2024 RefDynamicArrayOfRValue);
        // fall back to 0x30 bytes for compact GMS 2.3 heap blocks near a region boundary.
        int hdrLen = 0x98;
        byte[] hdr = new byte[hdrLen];
        if (!source.Read(arrayObjPtr, hdr, hdrLen))
        {
            hdrLen = 0x30;
            hdr = new byte[hdrLen];
            if (!source.Read(arrayObjPtr, hdr, hdrLen)) return false;
        }
        readBytes += hdrLen;

        ulong firstQword = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(0, 8));
        bool hasKnownVft = vftArraySet.Contains(firstQword);

        // Ordered candidate (pArrayOffset, lengthOffset, refCountOffset, capacityOffset)
        ReadOnlySpan<(int PArr, int Len, int RefCnt, int Cap, bool RequiresVft)> layouts =
        [
            // GM 2022–2024 YYObjectBase-derived RefDynamicArrayOfRValue
            (0x60, 0x74, 0x58, -1, true),
            (0x68, 0x7C, 0x60, -1, true),
            (0x70, 0x84, 0x68, -1, true),
            (0x60, 0x68, 0x58, 0x6C, true),
            (0x68, 0x70, 0x60, 0x74, true),
            // Compact RefDynamicArrayOfRValue: { int refCount; int pad; RValue* pArray; int length; int capacity; }
            (0x08, 0x10, 0x00, 0x14, false),
            // GMS 2.3 YYToolkit RefDynamicArrayOfRValue: { YYObjectBase* gc; RValue* items; int64 cow; int refCount; int m1; int m2; int length; }
            (0x08, 0x24, 0x18, -1, false),
            // Direct DynamicArrayOfRValue: { RValue* pArray; int length; int capacity; }
            (0x00, 0x08, -1, 0x0C, false),
        ];

        foreach (var cand in layouts)
        {
            if (cand.RequiresVft && !hasKnownVft) continue;
            int need = Math.Max(cand.PArr + 8, Math.Max(cand.Len + 4, Math.Max(cand.RefCnt + 4, cand.Cap + 4)));
            if (need > hdrLen) continue;

            ulong pa = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(cand.PArr, 8));
            int len = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(cand.Len, 4));
            if (!IsPlausibleUserPtr(pa) || len is < 1 or > MaxArrayLengthToInspect) continue;

            if (cand.RefCnt >= 0)
            {
                int rc = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(cand.RefCnt, 4));
                if (rc is < 1 or > 1_000_000) continue;
            }
            if (cand.Cap >= 0)
            {
                int cap = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(cand.Cap, 4));
                if (cap != 0 && (cap < len || cap > 65536)) continue;
            }

            byte[] buf = new byte[len * 16];
            if (!source.Read(pa, buf, buf.Length)) continue;
            readBytes += buf.Length;

            if (!ValidateRValueArrayElements(buf, len)) continue;

            pArray = pa;
            length = len;
            pArrayFieldAddr = arrayObjPtr + (ulong)cand.PArr;
            elemBytes = buf;
            return true;
        }
        return false;
    }

    static bool ValidateRValueArrayElements(byte[] buf, int length)
    {
        int meaningful = 0;
        for (int i = 0; i < length; i++)
        {
            int off = i * 16;
            ulong rawQ = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));
            double dbl = BinaryPrimitives.ReadDoubleLittleEndian(buf.AsSpan(off, 8));
            int flags = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off + 8, 4));
            int rawKind = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off + 12, 4));

            if ((flags & ~0xFFFF) != 0) return false;
            if ((rawKind & ~0x00FFFFFF) != 0) return false;
            int kind = rawKind & 0x1F;
            if (kind > ValueRef) return false;

            if (kind == ValueReal)
            {
                if (!double.IsFinite(dbl)) return false;
                meaningful++;
            }
            else if (kind is ValueInt32 or ValueInt64 or ValueBool)
            {
                meaningful++;
            }
            else if (kind == ValueObject)
            {
                if (!IsPlausibleUserPtr(rawQ)) return false;
                meaningful++;
            }
        }
        return meaningful > 0;
    }

    static List<GameMakerLiveVariable> ExpandArrayVariables(
        IMemorySource source,
        ulong arrayObjPtr,
        string varName,
        string prefix,
        ulong ownerAddr,
        ulong ownerVft,
        HashSet<ulong> vftYySet,
        HashSet<ulong> vftArraySet,
        Dictionary<int, string> varNames,
        int preferredYYVarsOffset,
        HashSet<ulong> seenArrayAddresses,
        ref long readBytes)
    {
        if (!LooksLikeGameplayArrayName(varName)) return [];
        if (!seenArrayAddresses.Add(arrayObjPtr)) return [];

        if (!TryReadDynamicArray(source, arrayObjPtr, vftArraySet, ref readBytes,
            out ulong pArray, out int length, out ulong pArrayFieldAddr, out byte[] elemBytes))
            return [];

        int scalarElems = 0;
        int structElems = 0;
        for (int i = 0; i < length; i++)
        {
            int kind = BinaryPrimitives.ReadInt32LittleEndian(elemBytes.AsSpan(i * 16 + 12, 4)) & 0x1F;
            if (kind is ValueReal or ValueInt32 or ValueInt64 or ValueBool) scalarElems++;
            else if (kind == ValueObject) structElems++;
        }

        var output = new List<GameMakerLiveVariable>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenStructs = new HashSet<ulong>();

        // Case A: Numeric/bool element array (e.g. stats[0..N], ammo[0..N])
        if (scalarElems > 0 && scalarElems >= structElems)
        {
            int baseScore = Math.Max(ScoreFieldName(varName, 1d, false), 28);
            int limit = Math.Min(length, MaxArrayElementsExpanded);
            for (int i = 0; i < limit; i++)
            {
                int off = i * 16;
                ulong rawQ = BinaryPrimitives.ReadUInt64LittleEndian(elemBytes.AsSpan(off, 8));
                double dbl = BinaryPrimitives.ReadDoubleLittleEndian(elemBytes.AsSpan(off, 8));
                int rawKind = BinaryPrimitives.ReadInt32LittleEndian(elemBytes.AsSpan(off + 12, 4));
                int kind = rawKind & 0x1F;
                if (!TryExtractNumericRValue(kind, dbl, rawQ, out double numVal)) continue;

                string fullName = $"{prefix}{varName}[{i}]";
                if (!seenNames.Add(fullName)) continue;

                int score = baseScore + (kind != ValueBool && numVal is > 0 and < 1_000_000_000 ? 4 : 0);
                output.Add(new GameMakerLiveVariable(
                    Name: fullName,
                    SourceName: $"{varName}_{i}",
                    RValueAddress: pArray + (ulong)off,
                    ExpectedRawKind: rawKind,
                    IsBoolean: kind == ValueBool,
                    InitialValue: numVal,
                    FieldScore: score,
                    OwnerObjectAddress: ownerAddr,
                    OwnerExpectedVftable: ownerVft,
                    LabelPrefix: varName,
                    ArrayDataPtrAddress: pArrayFieldAddr,
                    ExpectedArrayDataPtr: pArray));
            }
            return output;
        }

        // Case B: Struct-element array (e.g. party[0].hp, party[1].hp)
        if (structElems > 0)
        {
            int expandedStructs = 0;
            for (int i = 0; i < length && expandedStructs < MaxArrayStructElementsExpanded; i++)
            {
                int off = i * 16;
                ulong elemObj = BinaryPrimitives.ReadUInt64LittleEndian(elemBytes.AsSpan(off, 8));
                int kind = BinaryPrimitives.ReadInt32LittleEndian(elemBytes.AsSpan(off + 12, 4)) & 0x1F;
                if (kind != ValueObject || !IsPlausibleUserPtr(elemObj) || !seenStructs.Add(elemObj)) continue;
                if (!VerifyObjectVftable(source, elemObj, vftYySet, ref readBytes, out ulong elemVft)) continue;

                var subRaw = ReadYYVars(source, elemObj, varNames, preferredYYVarsOffset, ref readBytes, out _);
                var subScalars = FilterAndScoreVariables(subRaw, prefix: "", ownerAddr: elemObj, ownerVft: elemVft, ownerObjectName: varName);
                if (subScalars.Count == 0) continue;

                expandedStructs++;
                foreach (var sv in subScalars.Take(8))
                {
                    string fullName = $"{prefix}{varName}[{i}].{sv.Name}";
                    if (!seenNames.Add(fullName)) continue;
                    output.Add(sv with
                    {
                        Name = fullName,
                        LabelPrefix = $"{varName}[{i}]",
                        ArrayDataPtrAddress = pArrayFieldAddr,
                        ExpectedArrayDataPtr = pArray
                    });
                }
            }
        }

        return output;
    }

    static bool IsCompactQuantityField(string name)
    {
        string low = name.ToLowerInvariant();
        return low is "amount" or "count" or "qty" or "quantity" or "value" or "val" or "num"
            or "current" or "max" or "hp" or "hp_max" or "level" or "points" or "stock";
    }

    static int ScoreDsMapScalarEntry(string mapName, string key, double value, bool isBool, bool priorityMap)
    {
        int baseScore = ScoreFieldName(key, value, isBool);
        if (priorityMap)
        {
            // Inside a dedicated resource/currency/inventory map, every finite non-noise scalar key is core gameplay state!
            int mapBoost = Math.Max(baseScore, 40);
            if (!isBool && value is > 0 and < 1_000_000_000) mapBoost += 14;
            else if (value == -1 || value == -4) mapBoost -= 24;
            return mapBoost;
        }
        return baseScore;
    }

    static int ScoreDsMapObject(string mapName, List<GameMakerLiveVariable> vars)
    {
        int score = Math.Min(30, vars.Count * 4);
        if (HasPriorityDsMapKeyword(mapName)) score += 30;
        if (vars.Count > 0) score += Math.Min(25, vars[0].FieldScore);
        return score;
    }

    static bool HasPriorityDsMapKeyword(string name)
    {
        string low = name.ToLowerInvariant();
        foreach (string kw in PriorityDsMapKeywords)
        {
            if (low.Contains(kw, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    static bool IsNoiseDsMapName(string name)
    {
        if (IsNoiseIdentifier(name)) return true;
        string low = name.ToLowerInvariant();
        foreach (string bad in NoiseDsMapKeywords)
        {
            if (low.Contains(bad, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    static bool TryReadYYVarsMapHeader(
        IMemorySource source,
        ulong objPtr,
        int preferredOffset,
        Dictionary<int, string>? varNames,
        ref long readBytes,
        out int resolvedOffset,
        out int curSize,
        out int numUsed,
        out ulong elemsPtr)
    {
        resolvedOffset = 0;
        curSize = 0;
        numUsed = 0;
        elemsPtr = 0;

        byte[] hdr = new byte[0x30];
        if (!source.Read(objPtr, hdr, hdr.Length)) return false;
        readBytes += hdr.Length;

        byte[] mh = new byte[24];
        Span<int> offsets = stackalloc int[CandidateYYVarsOffsets.Length + 1];
        int count = 0;
        if (preferredOffset is >= 0x08 and <= 0x28)
            offsets[count++] = preferredOffset;
        foreach (int cand in CandidateYYVarsOffsets)
        {
            if (cand != preferredOffset)
                offsets[count++] = cand;
        }

        for (int idx = 0; idx < count; idx++)
        {
            int off = offsets[idx];
            if (off + 8 > hdr.Length) continue;
            ulong mapPtr = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(off, 8));
            if (!IsPlausibleUserPtr(mapPtr)) continue;

            if (!source.Read(mapPtr, mh, mh.Length)) continue;
            readBytes += mh.Length;

            int cs = BinaryPrimitives.ReadInt32LittleEndian(mh.AsSpan(0, 4));
            int nu = BinaryPrimitives.ReadInt32LittleEndian(mh.AsSpan(4, 4));
            int cm = BinaryPrimitives.ReadInt32LittleEndian(mh.AsSpan(8, 4));
            ulong el = BinaryPrimitives.ReadUInt64LittleEndian(mh.AsSpan(16, 8));

            if (cs is < 4 or > 131072 || (cs & (cs - 1)) != 0 || cm != cs - 1
                || nu <= 0 || nu > cs || !IsPlausibleUserPtr(el))
                continue;

            // When probing a shifted (non-0x08) offset, verify at least one bucket matches a known variable ID.
            if (off != 0x08 && varNames is { Count: > 0 })
            {
                int probeSlots = Math.Min(cs, 64);
                byte[] pbuf = new byte[probeSlots * 16];
                if (!source.Read(el, pbuf, pbuf.Length)) continue;
                readBytes += pbuf.Length;
                bool matchedKey = false;
                for (int j = 0; j < probeSlots; j++)
                {
                    ulong rvPtr = BinaryPrimitives.ReadUInt64LittleEndian(pbuf.AsSpan(j * 16, 8));
                    int key = BinaryPrimitives.ReadInt32LittleEndian(pbuf.AsSpan(j * 16 + 8, 4));
                    uint hash = BinaryPrimitives.ReadUInt32LittleEndian(pbuf.AsSpan(j * 16 + 12, 4));
                    if (hash != 0 && IsPlausibleUserPtr(rvPtr) && varNames.ContainsKey(key))
                    {
                        matchedKey = true;
                        break;
                    }
                }
                if (!matchedKey) continue;
            }

            resolvedOffset = off;
            curSize = cs;
            numUsed = nu;
            elemsPtr = el;
            return true;
        }
        return false;
    }

    static List<RawYYVar> ReadYYVars(
        IMemorySource source,
        ulong objPtr,
        Dictionary<int, string> varNames,
        int preferredOffset,
        ref long readBytes,
        out int resolvedOffset)
    {
        if (!TryReadYYVarsMapHeader(source, objPtr, preferredOffset, varNames, ref readBytes,
            out resolvedOffset, out int curSize, out int numUsed, out ulong elemsPtr))
            return [];

        int bucketBytes = curSize * 16;
        byte[] mbuf = new byte[bucketBytes];
        if (!source.Read(elemsPtr, mbuf, mbuf.Length)) return [];
        readBytes += mbuf.Length;

        var results = new List<RawYYVar>(Math.Min(numUsed, 512));
        byte[] rv = new byte[16];
        for (int i = 0; i < curSize; i++)
        {
            int off = i * 16;
            ulong rvPtr = BinaryPrimitives.ReadUInt64LittleEndian(mbuf.AsSpan(off, 8));
            int key = BinaryPrimitives.ReadInt32LittleEndian(mbuf.AsSpan(off + 8, 4));
            uint hash = BinaryPrimitives.ReadUInt32LittleEndian(mbuf.AsSpan(off + 12, 4));
            if (hash == 0 || !IsPlausibleUserPtr(rvPtr)) continue;
            if (!varNames.TryGetValue(key, out string? name) || string.IsNullOrEmpty(name)) continue;

            if (!source.Read(rvPtr, rv, 16)) continue;
            readBytes += 16;

            double dval = BinaryPrimitives.ReadDoubleLittleEndian(rv.AsSpan(0, 8));
            ulong qval = BinaryPrimitives.ReadUInt64LittleEndian(rv.AsSpan(0, 8));
            int rawKind = BinaryPrimitives.ReadInt32LittleEndian(rv.AsSpan(12, 4));
            int kind = rawKind & 0x1F;
            if (kind is ValueReal or ValueBool or ValueInt32 or ValueInt64 or ValueObject or ValueRef or ValueArray)
                results.Add(new RawYYVar(name, kind, rawKind, dval, qval, rvPtr));
        }
        return results;
    }

    static Dictionary<int, string> DiscoverVariableNameMap(
        IMemorySource source,
        byte[] img,
        List<(int Rva, int Size)> dataSections,
        ref long readBytes)
    {
        byte[] mh = new byte[24];
        byte[] probeBuf = new byte[1024];

        ulong bestElems = 0;
        int bestSize = 0;
        int bestUsed = 0;

        foreach (var (rva, sz) in dataSections)
        {
            int end = Math.Min(rva + sz, img.Length);
            for (int off = rva; off <= end - 8; off += 8)
            {
                ulong ptr = BinaryPrimitives.ReadUInt64LittleEndian(img.AsSpan(off, 8));
                if (!IsPlausibleUserPtr(ptr)) continue;
                if (!source.Read(ptr, mh, 24)) continue;
                readBytes += 24;

                int cs = BinaryPrimitives.ReadInt32LittleEndian(mh.AsSpan(0, 4));
                int nu = BinaryPrimitives.ReadInt32LittleEndian(mh.AsSpan(4, 4));
                int cm = BinaryPrimitives.ReadInt32LittleEndian(mh.AsSpan(8, 4));
                ulong el = BinaryPrimitives.ReadUInt64LittleEndian(mh.AsSpan(16, 8));

                if (cs is < 1024 or > 262144 || (cs & (cs - 1)) != 0 || cm != cs - 1
                    || nu < 64 || nu > cs || !IsPlausibleUserPtr(el))
                    continue;
                if (nu <= bestUsed) continue;

                if (!source.Read(el, probeBuf, probeBuf.Length)) continue;
                readBytes += probeBuf.Length;

                int valid = 0;
                for (int j = 0; j < probeBuf.Length / 24 && valid < 4; j++)
                {
                    ulong valId = BinaryPrimitives.ReadUInt64LittleEndian(probeBuf.AsSpan(j * 24, 8));
                    ulong strPtr = BinaryPrimitives.ReadUInt64LittleEndian(probeBuf.AsSpan(j * 24 + 8, 8));
                    uint hv = BinaryPrimitives.ReadUInt32LittleEndian(probeBuf.AsSpan(j * 24 + 16, 4));
                    if (hv == 0 || valId is < 100000 or >= 600000 || !IsPlausibleAddress(strPtr)) continue;
                    string s = ReadAsciiCString(source, strPtr, 64, ref readBytes);
                    if (s.Length >= 2 && (char.IsAsciiLetter(s[0]) || s[0] == '_'))
                        valid++;
                }
                if (valid >= 3)
                {
                    bestElems = el;
                    bestSize = cs;
                    bestUsed = nu;
                }
            }
        }

        var map = new Dictionary<int, string>(Math.Max(16, bestUsed));
        if (bestElems == 0 || bestSize == 0) return map;

        int totalBytes = bestSize * 24;
        byte[] ebuf = new byte[totalBytes];
        if (!source.Read(bestElems, ebuf, totalBytes)) return map;
        readBytes += totalBytes;

        for (int i = 0; i < bestSize; i++)
        {
            int off = i * 24;
            ulong valId = BinaryPrimitives.ReadUInt64LittleEndian(ebuf.AsSpan(off, 8));
            ulong strPtr = BinaryPrimitives.ReadUInt64LittleEndian(ebuf.AsSpan(off + 8, 8));
            uint hv = BinaryPrimitives.ReadUInt32LittleEndian(ebuf.AsSpan(off + 16, 4));
            if (hv == 0 || valId is < 100000 or >= 600000 || !IsPlausibleAddress(strPtr)) continue;
            string s = ReadAsciiCString(source, strPtr, 64, ref readBytes);
            if (s.Length >= 1)
                map[(int)valId] = s;
        }
        return map;
    }

    static bool TryFindGlobalObject(
        IMemorySource source,
        byte[] img,
        List<(int Rva, int Size)> dataSections,
        HashSet<ulong> vftYySet,
        Dictionary<int, string> varNames,
        ref long readBytes,
        out ulong globalPtr,
        out ulong globalVft,
        out int resolvedVarsOffset)
    {
        globalPtr = 0;
        globalVft = 0;
        resolvedVarsOffset = 0x08;
        int bestUsed = 0;
        var seen = new HashSet<ulong>();
        byte[] vftBuf = new byte[8];

        foreach (var (rva, sz) in dataSections)
        {
            int end = Math.Min(rva + sz, img.Length);
            for (int off = rva; off <= end - 8; off += 8)
            {
                ulong ptr = BinaryPrimitives.ReadUInt64LittleEndian(img.AsSpan(off, 8));
                if (!IsPlausibleUserPtr(ptr) || !seen.Add(ptr)) continue;
                if (!source.Read(ptr, vftBuf, 8)) continue;
                readBytes += 8;

                ulong vt = BinaryPrimitives.ReadUInt64LittleEndian(vftBuf);
                if (!vftYySet.Contains(vt)) continue;

                if (!TryReadYYVarsMapHeader(source, ptr, 0x08, varNames, ref readBytes,
                    out int foundOff, out int cs, out int nu, out _))
                    continue;
                if (cs is >= 8 and <= 131072 && nu > bestUsed && nu <= cs)
                {
                    bestUsed = nu;
                    globalPtr = ptr;
                    globalVft = vt;
                    resolvedVarsOffset = foundOff;
                }
            }
        }
        return globalPtr != 0;
    }

    static List<ulong> ScanHeapForVftables(IMemorySource source, HashSet<ulong> vftSet, ulong anchorHint, ref long readBytes)
    {
        var hits = new List<ulong>();
        long scanned = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        const long TimeCapMs = 1500;
        const long MaxScan = 768L * 1024 * 1024;

        var regions = new List<MemoryRegion>();
        foreach (var r in source.Regions())
        {
            if (r.Length < 256) continue;
            if (regions.Count > 0)
            {
                var prev = regions[^1];
                if (prev.Address + (ulong)prev.Length == r.Address && (long)prev.Length + r.Length <= 2 * 1024 * 1024)
                {
                    regions[^1] = new MemoryRegion(prev.Address, prev.Length + r.Length);
                    continue;
                }
            }
            regions.Add(r);
        }
        if (anchorHint != 0)
        {
            regions.Sort((a, b) =>
            {
                ulong da = a.Address >= anchorHint ? a.Address - anchorHint : anchorHint - a.Address;
                ulong db = b.Address >= anchorHint ? b.Address - anchorHint : anchorHint - b.Address;
                return da.CompareTo(db);
            });
        }

        byte[] chunk = new byte[2 * 1024 * 1024];
        byte[] pageBuf = new byte[4096];
        foreach (var region in regions)
        {
            if (scanned >= MaxScan || hits.Count >= MaxCInstances || sw.ElapsedMilliseconds >= TimeCapMs) break;

            int regionRemaining = region.Length;
            ulong cursor = region.Address;
            while (regionRemaining > 0 && scanned < MaxScan && hits.Count < MaxCInstances && sw.ElapsedMilliseconds < TimeCapMs)
            {
                int toRead = Math.Min(chunk.Length, regionRemaining);
                if (source.Read(cursor, chunk, toRead))
                {
                    readBytes += toRead;
                    scanned += toRead;

                    for (int o = 0; o <= toRead - 8; o += 8)
                    {
                        ulong val = BinaryPrimitives.ReadUInt64LittleEndian(chunk.AsSpan(o, 8));
                        if (vftSet.Contains(val))
                        {
                            hits.Add(cursor + (ulong)o);
                            if (hits.Count >= MaxCInstances) break;
                        }
                    }
                }
                else
                {
                    // Fall back to 4 KiB pages so a single guard/noaccess page never drops a 2 MiB heap slice.
                    for (int pOff = 0; pOff < toRead && scanned < MaxScan && hits.Count < MaxCInstances && sw.ElapsedMilliseconds < TimeCapMs; pOff += 4096)
                    {
                        int pWant = Math.Min(4096, toRead - pOff);
                        ulong pAddr = cursor + (ulong)pOff;
                        if (!source.Read(pAddr, pageBuf, pWant)) continue;
                        readBytes += pWant;
                        scanned += pWant;
                        for (int o = 0; o <= pWant - 8; o += 8)
                        {
                            ulong val = BinaryPrimitives.ReadUInt64LittleEndian(pageBuf.AsSpan(o, 8));
                            if (vftSet.Contains(val))
                            {
                                hits.Add(pAddr + (ulong)o);
                                if (hits.Count >= MaxCInstances) break;
                            }
                        }
                    }
                }
                cursor += (ulong)toRead;
                regionRemaining -= toRead;
            }
        }
        return hits;
    }

    static (int ObjOffset, int NameOffset) ProbeCInstanceLayout(
        IMemorySource source,
        List<ulong> cinstAddrs,
        HashSet<string> objtNameSet,
        int expectedObjCount,
        ref long readBytes)
    {
        if (cinstAddrs.Count == 0) return (0x88, 0x00);

        int sampleLimit = Math.Min(cinstAddrs.Count, 32);
        var pairScores = new Dictionary<(int ObjOff, int NameOff), int>();
        byte[] raw = new byte[0x130];
        byte[] objGmHdr = new byte[0x18];
        int objIndexCap = Math.Max(expectedObjCount, 4096);

        for (int s = 0; s < sampleLimit; s++)
        {
            if (!source.Read(cinstAddrs[s], raw, raw.Length)) continue;
            readBytes += raw.Length;

            // Check whether CInstance carries plausible GML m_ID (>= 100000) and m_iObjectIndex (0..objIndexCap) nearby
            bool hasInstanceIdHint = false;
            bool hasObjectIndexHint = false;
            for (int io = 0x50; io <= 0x110; io += 4)
            {
                int iv = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(io, 4));
                if (iv is >= 100000 and < 10_000_000) hasInstanceIdHint = true;
                else if (iv is >= 0 and < 65536 && iv < objIndexCap) hasObjectIndexHint = true;
            }
            int structBonus = (hasInstanceIdHint && hasObjectIndexHint) ? 2 : 0;

            foreach (int objOff in CandidateCInstanceObjectOffsets)
            {
                if (objOff + 8 > raw.Length) continue;
                ulong objGmPtr = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(objOff, 8));
                if (!IsPlausibleUserPtr(objGmPtr)) continue;
                if (!source.Read(objGmPtr, objGmHdr, objGmHdr.Length)) continue;
                readBytes += objGmHdr.Length;

                foreach (int nameOff in CandidateCObjectNameOffsets)
                {
                    ulong namePtr = BinaryPrimitives.ReadUInt64LittleEndian(objGmHdr.AsSpan(nameOff, 8));
                    if (!IsPlausibleAddress(namePtr)) continue;
                    string candidateName = ReadAsciiCString(source, namePtr, 64, ref readBytes);
                    if (!IsValidObjectIdentifier(candidateName)) continue;

                    int pts = 3 + structBonus;
                    if (objtNameSet.Count > 0 && objtNameSet.Contains(candidateName))
                        pts += 25;
                    else if (candidateName.StartsWith("obj_", StringComparison.OrdinalIgnoreCase)
                        || candidateName.StartsWith("o_", StringComparison.OrdinalIgnoreCase))
                        pts += 8;
                    if (objOff == 0x88 && nameOff == 0x00)
                        pts += 1;

                    var key = (objOff, nameOff);
                    pairScores[key] = pairScores.GetValueOrDefault(key) + pts;
                }
            }
        }

        if (pairScores.Count == 0) return (0x88, 0x00);
        return pairScores
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key == (0x88, 0x00) ? 0 : 1)
            .First().Key;
    }

    static bool IsValidObjectIdentifier(string s) =>
        s.Length >= 3
        && (char.IsAsciiLetter(s[0]) || s[0] == '_')
        && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    static string ReadCInstanceObjectName(
        IMemorySource source,
        ulong cinstAddr,
        int preferredObjOffset,
        int preferredNameOffset,
        HashSet<string> objtNameSet,
        ref long readBytes,
        out ulong resolvedObjPtrAddr,
        out ulong resolvedObjPtr)
    {
        resolvedObjPtrAddr = 0;
        resolvedObjPtr = 0;
        byte[] raw = new byte[0x130];
        if (!source.Read(cinstAddr, raw, raw.Length)) return "";
        readBytes += raw.Length;

        string TryAt(int objOffset, int nameOffset, ref long rb, out ulong objPtrAddr, out ulong objPtr)
        {
            objPtrAddr = 0;
            objPtr = 0;
            if (objOffset < 0 || objOffset + 8 > raw.Length) return "";
            ulong objGmPtr = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(objOffset, 8));
            if (!IsPlausibleUserPtr(objGmPtr)) return "";
            ulong namePtr = ReadUInt64(source, objGmPtr + (ulong)nameOffset, ref rb);
            if (!IsPlausibleAddress(namePtr)) return "";
            string s = ReadAsciiCString(source, namePtr, 64, ref rb);
            if (!IsValidObjectIdentifier(s)) return "";
            objPtrAddr = cinstAddr + (ulong)objOffset;
            objPtr = objGmPtr;
            return s;
        }

        string primary = TryAt(preferredObjOffset, preferredNameOffset, ref readBytes, out resolvedObjPtrAddr, out resolvedObjPtr);
        if (primary.Length > 0) return primary;

        if (preferredObjOffset != 0x88 || preferredNameOffset != 0x00)
        {
            string canonical = TryAt(0x88, 0x00, ref readBytes, out resolvedObjPtrAddr, out resolvedObjPtr);
            if (canonical.Length > 0) return canonical;
        }

        foreach (int o in CandidateCInstanceObjectOffsets)
        {
            if (o == preferredObjOffset) continue;
            foreach (int no in CandidateCObjectNameOffsets)
            {
                string s = TryAt(o, no, ref readBytes, out ulong oAddr, out ulong oPtr);
                if (s.Length == 0) continue;
                if ((objtNameSet.Count > 0 && objtNameSet.Contains(s))
                    || s.StartsWith("obj_", StringComparison.OrdinalIgnoreCase)
                    || s.StartsWith("o_", StringComparison.OrdinalIgnoreCase))
                {
                    resolvedObjPtrAddr = oAddr;
                    resolvedObjPtr = oPtr;
                    return s;
                }
            }
        }
        return "";
    }

    static List<GameMakerLiveVariable> FilterAndScoreVariables(
        List<RawYYVar> rawVars,
        string prefix,
        ulong ownerAddr,
        ulong ownerVft,
        string? ownerObjectName = null,
        ulong ownerObjPtrAddr = 0,
        ulong expectedObjPtr = 0)
    {
        var output = new List<GameMakerLiveVariable>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stemsWithBase = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var v in rawVars)
        {
            if (v.Kind is not (ValueReal or ValueInt32 or ValueInt64)) continue;
            string low = v.Name.ToLowerInvariant();
            if (low.EndsWith("_base", StringComparison.Ordinal) && low.Length > 5)
                stemsWithBase.Add(low[..^5]);
            else if (low.StartsWith("base_", StringComparison.Ordinal) && low.Length > 5)
                stemsWithBase.Add(low[5..]);
        }

        foreach (var v in rawVars)
        {
            if (!TryExtractNumericRValue(v.Kind, v.DoubleVal, v.RawQword, out double numVal)) continue;
            if (IsNoiseIdentifier(v.Name)) continue;

            bool isBuiltinToggle = v.Kind == ValueBool
                && Unity.UnityMonoRuntimeDiscovery.IsBuiltinGameplayToggle(ownerObjectName, v.Name, "Bool");
            int score = isBuiltinToggle
                ? 46
                : ScoreFieldName(v.Name, numVal, v.Kind == ValueBool, stemsWithBase);
            if (score <= 0) continue;

            string fullName = prefix.Length > 0 ? prefix + v.Name : v.Name;
            if (!seen.Add(fullName)) continue;

            output.Add(new GameMakerLiveVariable(
                Name: fullName,
                SourceName: v.Name,
                RValueAddress: v.RValueAddr,
                ExpectedRawKind: v.RawKind,
                IsBoolean: v.Kind == ValueBool,
                InitialValue: numVal,
                FieldScore: score,
                OwnerObjectAddress: ownerAddr,
                OwnerExpectedVftable: ownerVft,
                OwnerObjectPtrAddress: ownerObjPtrAddr,
                ExpectedObjectPtr: expectedObjPtr));
        }

        return output
            .OrderByDescending(x => x.FieldScore)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    static int ScoreFieldName(string name, double value, bool isBool, HashSet<string>? stemsWithBase = null)
    {
        string low = name.ToLowerInvariant();
        foreach (string bad in NoiseFieldSuffixesOrContains)
        {
            if (low.Contains(bad, StringComparison.Ordinal)) return 0;
        }

        int score = 0;
        foreach (var (token, pts) in GameplayFieldKeywords)
        {
            if (low.Equals(token, StringComparison.Ordinal)) score += pts + 8;
            else if (low.Contains(token, StringComparison.Ordinal)) score += pts;
        }
        if (score == 0)
        {
            int priorBoost = RuntimePriorGuide.Default.ScoreFieldBoost("gamemaker", null, name);
            if (priorBoost >= 10) score = Math.Min(priorBoost, 24);
            else return 0;
        }

        // Cap multi-token modifier accumulation so 5-word config multipliers don't outrank core HP/resources
        score = Math.Min(score, 34);
        if (IsCoreVitalFieldName(low)) score = 48;
        if (!isBool && value is > 0 and < 1_000_000_000) score += 4;
        if (isBool) score -= 10;
        if (value == -1 || value == -4) score -= 10;

        // Prioritize directly writable sticky source fields over recalculated/virtual followers
        if (low.StartsWith("virtual_", StringComparison.Ordinal)
            || low.Contains("_cached", StringComparison.Ordinal)
            || low.Contains("_display", StringComparison.Ordinal)
            || low.Contains("_effective", StringComparison.Ordinal)
            || low.Contains("_smoothed", StringComparison.Ordinal)
            || low.EndsWith("_target", StringComparison.Ordinal))
        {
            score -= 12;
        }
        else if (stemsWithBase is { Count: > 0 } && !IsCoreVitalFieldName(low))
        {
            if ((low.EndsWith("_base", StringComparison.Ordinal) && stemsWithBase.Contains(low[..^5]))
                || (low.StartsWith("base_", StringComparison.Ordinal) && stemsWithBase.Contains(low[5..])))
                score += 10;
            else if (low.EndsWith("_current", StringComparison.Ordinal) && stemsWithBase.Contains(low[..^8]))
                score -= 10;
        }
        return score;
    }

    static int ScoreContainerCandidateName(string name, bool isDsMap)
    {
        string low = name.ToLowerInvariant();
        int score = 0;
        if (isDsMap && HasPriorityDsMapKeyword(low)) score += 60;
        foreach (string boost in GameplayObjectBoost)
        {
            if (low.Contains(boost, StringComparison.Ordinal)) { score += 35; break; }
        }
        foreach (string kw in GameplayArrayKeywords)
        {
            if (low.Contains(kw, StringComparison.Ordinal)) { score += 20; break; }
        }
        foreach (var (token, pts) in GameplayFieldKeywords)
        {
            if (low.Contains(token, StringComparison.Ordinal)) { score += pts; break; }
        }
        return score;
    }

    static int ScoreObjectName(string name, List<GameMakerLiveVariable> vars)
    {
        string low = name.ToLowerInvariant();
        int score = Math.Min(48, vars.Count * 3) + (vars.Count > 0 ? Math.Min(35, vars[0].FieldScore) : 0);
        foreach (string boost in GameplayObjectBoost)
        {
            if (low.Contains(boost, StringComparison.Ordinal)) score += 25;
        }
        if (low.StartsWith("obj_", StringComparison.Ordinal)) score += 6;
        bool hasBuiltinToggle = vars.Any(v => v.IsBoolean
            && Unity.UnityMonoRuntimeDiscovery.IsBuiltinGameplayToggle(name, v.SourceName, "Bool"));
        if (vars.Count(v => !v.IsBoolean) == 0 && !hasBuiltinToggle)
            score -= 120;
        return score;
    }

    static bool IsNoiseObjectName(string name)
    {
        string low = name.ToLowerInvariant();
        if (low.StartsWith("__", StringComparison.Ordinal)) return true;
        foreach (string bad in NoiseObjectKeywords)
        {
            if (low.Contains(bad, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    static bool IsNoiseIdentifier(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length is < 2 or > 64) return true;
        string low = name.ToLowerInvariant();
        if (low.StartsWith("__", StringComparison.Ordinal) || low.StartsWith("spr_", StringComparison.Ordinal)
            || low.StartsWith("snd_", StringComparison.Ordinal) || low.StartsWith("fnt_", StringComparison.Ordinal)
            || low.StartsWith("rm_", StringComparison.Ordinal) || low.StartsWith("sh_", StringComparison.Ordinal)
            || low.StartsWith("var_", StringComparison.Ordinal) || low.Contains("scribble", StringComparison.Ordinal)
            || low.Contains("input", StringComparison.Ordinal) || low.Contains("steam", StringComparison.Ordinal)
            || low.Contains("debug", StringComparison.Ordinal))
            return true;
        return false;
    }

    static List<ulong> FindX64RttiVftables(byte[] img, ulong moduleBase, string rttiName)
    {
        byte[] needle = Encoding.ASCII.GetBytes($".?AV{rttiName}@@\0");
        var vfts = new List<ulong>();
        var seenVfts = new HashSet<ulong>();
        var span = img.AsSpan();
        int searchStart = 0;
        while (searchStart <= img.Length - needle.Length)
        {
            int relTd = span[searchStart..].IndexOf(needle);
            if (relTd < 0) break;
            int pos = searchStart + relTd;
            searchStart = pos + 1;
            if (pos < 16) continue;
            uint tdRva = (uint)(pos - 16);

            byte[] colPat = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(colPat.AsSpan(0, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(colPat.AsSpan(4, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(colPat.AsSpan(8, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(colPat.AsSpan(12, 4), tdRva);

            int idx = 0;
            while (idx <= img.Length - 16)
            {
                int rel = span[idx..].IndexOf(colPat);
                if (rel < 0) break;
                int cpos = idx + rel;
                idx = cpos + 4;

                ulong colVa = moduleBase + (ulong)cpos;
                byte[] colBytes = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(colBytes, colVa);

                int vidx = 0;
                while (vidx <= img.Length - 8)
                {
                    int vrel = span[vidx..].IndexOf(colBytes);
                    if (vrel < 0) break;
                    int vpos = vidx + vrel;
                    vidx = vpos + 1;
                    if ((vpos & 7) != 0) continue;
                    ulong vft = moduleBase + (ulong)vpos + 8UL;
                    if (seenVfts.Add(vft))
                        vfts.Add(vft);
                }
            }
        }
        return vfts;
    }

    static List<(int Rva, int Size)> ParseWritableSections(byte[] img)
    {
        var list = new List<(int, int)>();
        if (img.Length < 0x100 || img[0] != (byte)'M' || img[1] != (byte)'Z') return list;
        uint eLfanewU = BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(0x3C, 4));
        if (eLfanewU > (uint)Math.Max(0, img.Length - 24)) return list;
        int eLfanew = (int)eLfanewU;
        if (BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(eLfanew, 4)) != 0x00004550u) return list;

        ushort numSec = BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan(eLfanew + 6, 2));
        ushort optSize = BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan(eLfanew + 20, 2));
        long secOff = (long)eLfanew + 24L + optSize;
        for (int i = 0; i < numSec; i++)
        {
            long sL = secOff + i * 40L;
            if (sL < 0 || sL + 40L > img.Length) break;
            int s = (int)sL;
            uint vsize = BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(s + 8, 4));
            uint vrva = BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(s + 12, 4));
            uint chars = BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(s + 36, 4));
            if ((chars & 0x80000000u) != 0 && vrva < (uint)img.Length && vsize > 0)
            {
                int boundedSize = (int)Math.Min(vsize, (uint)(img.Length - (int)vrva));
                list.Add(((int)vrva, boundedSize));
            }
        }
        return list;
    }

    static byte[] ReadModuleImage(IMemorySource source, ulong baseAddr, int size, out long readBytes)
    {
        byte[] img = new byte[size];
        byte[] chunk = new byte[1024 * 1024];
        byte[] pageBuf = new byte[4096];
        readBytes = 0;
        for (int off = 0; off < size; off += chunk.Length)
        {
            int want = Math.Min(chunk.Length, size - off);
            if (source.Read(baseAddr + (ulong)off, chunk, want))
            {
                Buffer.BlockCopy(chunk, 0, img, off, want);
                readBytes += want;
            }
            else
            {
                // Fall back to 4 KiB pages so a single guard/noaccess page never drops an entire 1 MiB slice.
                for (int pOff = 0; pOff < want; pOff += 4096)
                {
                    int pWant = Math.Min(4096, want - pOff);
                    if (source.Read(baseAddr + (ulong)(off + pOff), pageBuf, pWant))
                    {
                        Buffer.BlockCopy(pageBuf, 0, img, off + pOff, pWant);
                        readBytes += pWant;
                    }
                }
            }
        }
        return img;
    }

    static bool VerifyObjectVftable(IMemorySource source, ulong objPtr, HashSet<ulong> expected, ref long readBytes, out ulong vft)
    {
        vft = ReadUInt64(source, objPtr, ref readBytes);
        return expected.Contains(vft);
    }

    static ulong ReadUInt64(IMemorySource source, ulong addr, ref long readBytes)
    {
        byte[] b = new byte[8];
        if (!source.Read(addr, b, 8)) return 0;
        readBytes += 8;
        return BinaryPrimitives.ReadUInt64LittleEndian(b);
    }

    static string ReadAsciiCString(IMemorySource source, ulong addr, int maxLen, ref long readBytes)
    {
        if (maxLen <= 0) return "";
        byte[] b = new byte[maxLen];
        int actual = maxLen;
        if (!source.Read(addr, b, maxLen))
        {
            // Fall back to the remaining bytes in the current 4 KiB page so strings near page boundaries still decode.
            int pageRem = 4096 - (int)(addr & 4095UL);
            actual = Math.Min(maxLen, pageRem);
            if (actual <= 0 || !source.Read(addr, b, actual))
                return "";
        }
        readBytes += actual;
        int z = Array.IndexOf(b, (byte)0, 0, actual);
        int len = z >= 0 ? z : actual;
        if (len <= 0) return "";
        for (int i = 0; i < len; i++)
        {
            if (b[i] is < 32 or >= 127) return "";
        }
        return Encoding.ASCII.GetString(b, 0, len);
    }

    static bool IsPlausibleUserPtr(ulong ptr) => ptr is >= 0x10000UL and < 0x7FFFFFFFFFFFUL && (ptr & 7UL) == 0;

    static bool IsPlausibleAddress(ulong ptr) => ptr is >= 0x10000UL and < 0x7FFFFFFFFFFFUL;

    static string SanitizeId(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '_') sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "obj";
    }
}
