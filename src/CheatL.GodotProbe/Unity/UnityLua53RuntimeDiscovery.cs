// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using CheatL.Core;
using static CheatL.GodotProbe.Unity.UnityMonoRuntimeDiscovery;

namespace CheatL.GodotProbe.Unity;

/// <summary>
/// Cross-game zero-injection external discovery for Lua 5.3 VMs embedded inside Unity games
/// (e.g., xLua, toLua, sLua, or standard PUC-Rio Lua 5.3 DLLs).
/// Locates the live LG (lua_State + contiguous global_State) via structural invariants,
/// walks _G, package.loaded, and 1-hop LClosure upvalues, and binds strictly memory-guarded
/// scalar and inventory targets without touching GC mark bits or game-specific symbols.
/// </summary>
internal static class UnityLua53RuntimeDiscovery
{
    const byte LuaTTBoolean = 0x01;
    const byte LuaTTNumFlt = 0x03;
    const byte LuaTTNumInt = 0x13;
    const byte LuaTTStringMask = 0x04;
    const byte LuaTTShortStr = 0x04;
    const byte LuaTTLongStr = 0x14;
    const byte LuaTTTable = 0x05;
    const byte LuaTTFunction = 0x06;
    const byte LuaTTLClosure = 0x06;
    const byte LuaTTThread = 0x08;
    const uint LuaTTTableCollectable = 0x45;
    const uint LuaTTThreadCollectable = 0x48;

    const int TableHeaderSize = 0x38;
    const int TableSizeArrayOffset = 0x0C;
    const int TableArrayPtrOffset = 0x10;
    const int TableNodePtrOffset = 0x18;
    const int ArraySlotStride = 16;
    const int NodeSlotStride = 32;
    const int LClosureUpvalsOffset = 0x20;
    const int TStringCharsOffset = 0x18;

    static readonly string[] LuaModuleNames =
    [
        "xlua.dll", "tolua.dll", "slua.dll", "lua53.dll", "lua5.3.dll", "lua535.dll", "lua.dll", "liblua.dll"
    ];

    static readonly HashSet<string> StdLibSkipKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "_G", "_VERSION", "package", "math", "string", "table", "io", "os", "coroutine",
        "debug", "utf8", "bit32", "bit", "jit", "ffi", "xlua", "CS", "typeof", "base",
        "__index", "__newindex", "__metatable", "metatable", "super", "class", "_class",
        "__cname", "__ctype", "loaded", "preload", "searchers", "loaders", "config", "path", "cpath",
        "belongEntity", "entity", "_entity", "world", "parent", "go", "animator", "transform",
        "gameObject", "luaScript", "cs_playerControl", "sourceLogTable", "onlineBugCache",
        "indices", "systems", "entitiesToChange"
    };

    static readonly string[] StateRootKeywords =
    [
        "cache", "role", "player", "hero", "char", "actor", "unit", "bag", "inv", "inventory",
        "warehouse", "storage", "res", "currency", "money", "gold", "coin", "silver", "wallet",
        "attr", "stat", "data", "ecs", "mgr", "manager", "system", "comp", "entity", "model",
        "save", "game", "skill", "talent", "soul", "equip", "pet", "mount", "item", "profile"
    ];

    static readonly string[] InventoryContainerKeywords =
    [
        "bag", "inv", "inventory", "warehouse", "stash", "backpack", "pouch", "knapsack", "pack",
        "consumable", "material", "herb", "potion", "scroll", "charm", "talisman", "relic", "depot", "storehouse"
    ];

    static readonly string[] AttributeWrapperFieldPriority =
    [
        "baseValue", "base", "result", "finalValue", "value", "curValue", "current", "maxValue", "max", "addValue", "pctAdd"
    ];

    static readonly string[] ItemIdFieldNames = ["id", "itemId", "item_id", "cfgId", "cfg_id", "configId", "templateId", "tid"];
    static readonly string[] ItemCountFieldNames = ["count", "num", "amount", "quantity", "qty", "stack", "stackCount"];

    internal sealed record Lua53VmLayout(
        string ModuleName,
        ulong LuaStateAddress,
        ulong GlobalStateAddress,
        ulong RegistryTableAddress,
        ulong GlobalsTableAddress);

    internal sealed record LuaMirroredCacheSlot(
        ulong TableAddress,
        bool IsArraySlot,
        uint ExpectedArraySize,
        byte ExpectedLSizeNode,
        ulong BackingPointer,
        ulong ValueAddress,
        ulong ExpectedKeyValue,
        uint ExpectedKeyTypeTag,
        bool TracksBaseValue);

    internal sealed record LuaScalarSpec(
        string LogicalName,
        string DisplayLabel,
        string OwnerName,
        string FieldName,
        string SourcePath,
        string GroupLabel,
        ulong TableAddress,
        bool IsArraySlot,
        uint ExpectedArraySize,
        byte ExpectedLSizeNode,
        ulong BackingPointer,
        ulong ValueAddress,
        uint ExpectedValueTypeTag,
        ulong ExpectedKeyValue,
        uint ExpectedKeyTypeTag,
        byte MonoType,
        string TargetType,
        double Minimum,
        double Maximum,
        bool IntegerOnly,
        int EvidenceRank,
        bool IsInventoryItem = false,
        bool IsDerivedCache = false,
        string? ItemIdText = null,
        bool IsCacheSnapshot = false,
        ulong CompanionValueAddress = 0,
        uint CompanionValueTypeTag = 0,
        string? WrapperAttrKey = null,
        int ConfigMaxStack = 0,
        ulong CompanionAddAddress = 0,
        uint CompanionAddTypeTag = 0,
        double ObservedBaseValue = double.NaN,
        double ObservedResultValue = double.NaN,
        IReadOnlyList<LuaMirroredCacheSlot>? MirroredCacheSlots = null);

    internal sealed record DiscoveryResult(
        Lua53VmLayout Vm,
        IReadOnlyList<LuaScalarSpec> Specs,
        IReadOnlyList<Godot4TrialTarget> Targets,
        IReadOnlyList<LuaScalarSpec> InventorySpecs,
        IReadOnlyList<Godot4TrialTarget> InventoryTargets,
        string Summary);

    internal static ModuleInfo? FindLua53Module(IMemorySource source)
    {
        foreach (var mod in source.Modules)
        {
            if (string.IsNullOrWhiteSpace(mod.Name)) continue;
            foreach (string candidate in LuaModuleNames)
            {
                if (mod.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                    return mod;
            }
            if (mod.Name.Contains("xlua", StringComparison.OrdinalIgnoreCase)
                || mod.Name.Contains("tolua", StringComparison.OrdinalIgnoreCase)
                || mod.Name.Contains("lua53", StringComparison.OrdinalIgnoreCase))
            {
                return mod;
            }
        }
        return null;
    }

    internal static Lua53VmLayout? TryLocateVm(IMemorySource source, BoundedReader reader, ModuleInfo luaMod)
    {
        const long MaxScanBytes = 3072L * 1024 * 1024;
        const int ChunkSize = 4 * 1024 * 1024;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long scanned = 0;
        byte[] chunkBuf = new byte[ChunkSize];

        IEnumerable<MemoryRegion> regions = source is NativeMemorySource nativeSource
            ? nativeSource.PrivateWritableRegions(ChunkSize)
            : CoalesceRegions(source.Regions(), ChunkSize);

        foreach (var region in regions)
        {
            if (scanned >= MaxScanBytes || sw.Elapsed.TotalSeconds >= 4.5)
                break;
            if (region.Length < 0x200 || region.Length > ChunkSize)
                continue;
            if (region.Address < 0x10000UL || region.Address > 0x7FFFFFFFFFFFUL)
                continue;

            int offset = 0;
            while (offset < region.Length && scanned < MaxScanBytes && sw.Elapsed.TotalSeconds < 4.5)
            {
                int toRead = Math.Min(ChunkSize, region.Length - offset);
                if (toRead < 0x200) break;
                ulong chunkBase = region.Address + (ulong)offset;
                if (!source.Read(chunkBase, chunkBuf, toRead))
                {
                    offset += toRead;
                    continue;
                }
                scanned += toRead;

                int limit = toRead - 0x200;
                for (int i = 0; i <= limit; i += 8)
                {
                    // Lua 5.3 lua_State: +0x08 tt == LUA_TTHREAD (8), +0x18 global_State *l_G
                    if (chunkBuf[i + 8] != LuaTTThread) continue;
                    ulong lAddr = chunkBase + (ulong)i;
                    ulong lG = BinaryPrimitives.ReadUInt64LittleEndian(chunkBuf.AsSpan(i + 0x18, 8));
                    if (lG <= lAddr) continue;
                    ulong delta = lG - lAddr;
                    if (delta < 0x80UL || delta > 0x180UL) continue;

                    int gOff = i + (int)delta;
                    if (gOff + 0x180 > toRead) continue;

                    bool hasMainThread = false;
                    for (int mtOff = 0; mtOff < 0x180; mtOff += 8)
                    {
                        if (BinaryPrimitives.ReadUInt64LittleEndian(chunkBuf.AsSpan(gOff + mtOff, 8)) == lAddr)
                        {
                            hasMainThread = true;
                            break;
                        }
                    }
                    if (!hasMainThread) continue;

                    // Locate global_State.l_registry (TValue with tt == 0x45 pointing to Table whose array[0]==L and array[1]==_G)
                    for (int rOff = 0; rOff < 0x180; rOff += 8)
                    {
                        uint tt = BinaryPrimitives.ReadUInt32LittleEndian(chunkBuf.AsSpan(gOff + rOff + 8, 4));
                        if (tt != LuaTTTableCollectable) continue;
                        ulong regPtr = BinaryPrimitives.ReadUInt64LittleEndian(chunkBuf.AsSpan(gOff + rOff, 8));
                        if (!BoundedReader.Pointer(regPtr)) continue;

                        if (TryValidateRegistryAndGlobals(reader, lAddr, regPtr, out ulong globalsPtr))
                        {
                            return new Lua53VmLayout(luaMod.Name, lAddr, lG, regPtr, globalsPtr);
                        }
                    }
                }

                // Overlap 0x200 bytes so an LG struct straddling a chunk boundary is never missed.
                offset += toRead > 0x200 ? toRead - 0x200 : toRead;
            }
        }
        return null;
    }

    static IEnumerable<MemoryRegion> CoalesceRegions(IEnumerable<MemoryRegion> raw, int maxChunkBytes)
    {
        ulong runStart = 0;
        int runLen = 0;
        foreach (var r in raw)
        {
            if (r.Length <= 0) continue;
            if (runLen > 0 && runStart + (ulong)runLen == r.Address && runLen + r.Length <= maxChunkBytes)
            {
                runLen += r.Length;
            }
            else
            {
                if (runLen > 0)
                    yield return new MemoryRegion(runStart, runLen);
                runStart = r.Address;
                runLen = r.Length;
            }
        }
        if (runLen > 0)
            yield return new MemoryRegion(runStart, runLen);
    }

    static bool TryValidateRegistryAndGlobals(BoundedReader reader, ulong lAddr, ulong regPtr, out ulong globalsPtr)
    {
        globalsPtr = 0;
        byte[]? tHdr = reader.Raw(regPtr, TableHeaderSize);
        if (tHdr == null || (tHdr[8] & 0x0F) != LuaTTTable)
            return false;
        uint sizeArray = BinaryPrimitives.ReadUInt32LittleEndian(tHdr.AsSpan(12, 4));
        ulong arrPtr = BinaryPrimitives.ReadUInt64LittleEndian(tHdr.AsSpan(TableArrayPtrOffset, 8));
        if (sizeArray < 2 || sizeArray > 65536 || !BoundedReader.Pointer(arrPtr))
            return false;

        byte[]? arr = reader.Raw(arrPtr, 32);
        if (arr == null) return false;
        ulong v0 = BinaryPrimitives.ReadUInt64LittleEndian(arr.AsSpan(0, 8));
        uint tt0 = BinaryPrimitives.ReadUInt32LittleEndian(arr.AsSpan(8, 4));
        ulong v1 = BinaryPrimitives.ReadUInt64LittleEndian(arr.AsSpan(16, 8));
        uint tt1 = BinaryPrimitives.ReadUInt32LittleEndian(arr.AsSpan(24, 4));
        if (v0 != lAddr || (tt0 & 0x0F) != LuaTTThread || tt1 != LuaTTTableCollectable || !BoundedReader.Pointer(v1))
            return false;

        // Verify _G is a valid Lua table containing standard keys like "_G", "package", "math", or "string".
        var gTable = ReadTable(reader, v1, maxArray: 16, maxNodes: 8192);
        if (gTable == null || gTable.Entries.Count < 4)
            return false;
        bool hasStdKey = gTable.Entries.Any(e => e.StringKey is "_G" or "package" or "string" or "table" or "math");
        if (!hasStdKey)
            return false;

        globalsPtr = v1;
        return true;
    }

    internal static DiscoveryResult Discover(
        BoundedReader reader,
        Lua53VmLayout vm,
        string identity,
        bool canEdit,
        int maxTargets = 240,
        int maxInventoryItems = 128)
    {
        var gTable = ReadTable(reader, vm.GlobalsTableAddress, maxArray: 32, maxNodes: 4096);
        if (gTable == null)
            return new DiscoveryResult(vm, [], [], [], [], "Lua 5.3 全局表 _G 当前不可读。");

        // Locate package.loaded if available
        LuaTableView? loadedTable = null;
        var pkgEntry = gTable.FindString("package");
        if (pkgEntry is { ValueTypeLow: LuaTTTable } && BoundedReader.Pointer(pkgEntry.ValueRaw))
        {
            var pkgTbl = ReadTable(reader, pkgEntry.ValueRaw, maxArray: 8, maxNodes: 64);
            var loadedEntry = pkgTbl?.FindString("loaded");
            if (loadedEntry is { ValueTypeLow: LuaTTTable } && BoundedReader.Pointer(loadedEntry.ValueRaw))
                loadedTable = ReadTable(reader, loadedEntry.ValueRaw, maxArray: 16, maxNodes: 4096);
        }

        // Build optional generic lookup maps (item id -> display name & config maxStack, resource id -> display name, i18n key -> text)
        var itemMaxStackMap = new Dictionary<long, int>();
        var itemNameMap = BuildGenericConfigNameMap(reader, loadedTable, ["item"], itemMaxStackMap);
        var resNameMap = BuildGenericConfigNameMap(reader, loadedTable, ["res", "currency", "money", "resource"]);
        ResolveGenericLocalizationInPlace(reader, loadedTable, itemNameMap, resNameMap);

        var rootTables = new List<(string Name, ulong TableAddr, int Priority)>();
        var seenRoots = new HashSet<ulong> { vm.GlobalsTableAddress, vm.RegistryTableAddress };
        if (loadedTable != null) seenRoots.Add(loadedTable.TableAddress);

        void AddRoot(string name, ulong tblAddr, int priority)
        {
            if (!BoundedReader.Pointer(tblAddr) || !seenRoots.Add(tblAddr)) return;
            rootTables.Add((name, tblAddr, priority));
        }

        // 1) Inspect _G entries + 1-hop LClosure upvalues for live module singletons (e.g. local cacheDict, local systems)
        foreach (var entry in gTable.Entries)
        {
            if (string.IsNullOrEmpty(entry.StringKey) || StdLibSkipKeys.Contains(entry.StringKey))
                continue;
            if (IsStaticConfigTableName(entry.StringKey))
                continue;
            if (entry.ValueTypeLow != LuaTTTable || !BoundedReader.Pointer(entry.ValueRaw))
                continue;

            int pri = ScoreRootName(entry.StringKey);
            if (pri <= 0) continue;

            AddRoot(entry.StringKey, entry.ValueRaw, pri);
            CollectModuleClosureUpvalueTables(reader, entry.StringKey, entry.ValueRaw, vm.GlobalsTableAddress,
                (upName, upTbl) => AddRoot(upName, upTbl, pri + 12));
        }

        // 2) Inspect package.loaded runtime modules (excluding static config/dict modules) + their 1-hop LClosure upvalues
        if (loadedTable != null)
        {
            foreach (var entry in loadedTable.Entries)
            {
                if (string.IsNullOrEmpty(entry.StringKey) || IsStaticConfigTableName(entry.StringKey))
                    continue;
                if (entry.ValueTypeLow != LuaTTTable || !BoundedReader.Pointer(entry.ValueRaw))
                    continue;

                string shortMod = ShortModuleName(entry.StringKey);
                int pri = ScoreRootName(shortMod);
                if (pri <= 0) continue;

                AddRoot(shortMod, entry.ValueRaw, pri);
                CollectModuleClosureUpvalueTables(reader, shortMod, entry.ValueRaw, vm.GlobalsTableAddress,
                    (upName, upTbl) => AddRoot(upName, upTbl, pri + 12));
            }
        }

        var scalarSpecs = new List<LuaScalarSpec>();
        var inventorySpecs = new List<LuaScalarSpec>();
        var visitedTableDepth = new Dictionary<ulong, int>
        {
            [vm.GlobalsTableAddress] = 0,
            [vm.RegistryTableAddress] = 0
        };
        if (loadedTable != null) visitedTableDepth[loadedTable.TableAddress] = 0;

        int visitedBudget = 2000;
        foreach (var root in rootTables.OrderByDescending(static r => r.Priority).ThenBy(static r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (visitedBudget <= 0 || scalarSpecs.Count >= 1600) break;
            WalkStateTable(
                reader, root.Name, root.Name, root.TableAddr, depth: 0,
                visitedTableDepth, ref visitedBudget,
                scalarSpecs, inventorySpecs, itemNameMap, itemMaxStackMap, resNameMap, maxInventoryItems);
        }

        // Deduplicate by ValueAddress keeping highest EvidenceRank
        var dedupScalars = new Dictionary<ulong, LuaScalarSpec>();
        foreach (var sp in scalarSpecs)
        {
            if (!dedupScalars.TryGetValue(sp.ValueAddress, out var prev) || sp.EvidenceRank > prev.EvidenceRank)
                dedupScalars[sp.ValueAddress] = sp;
        }

        // Cross-game generic authority rule: when a Lua VM exposes live structured attribute wrapper
        // components ({ baseValue, result, ... }) for a stat (e.g. HP, MP, ATK, DEF), demote any flat
        // non-wrapper copies of that same stat (e.g. PlayerDataComp.data.HP / RoleCache.selfData.HP)
        // so the live combat entity component always ranks #1 and users never lock a stale data snapshot.
        var liveWrapperByAttr = new Dictionary<string, List<ulong>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (addr, sp) in dedupScalars)
        {
            if (string.IsNullOrEmpty(sp.WrapperAttrKey)) continue;
            if (!liveWrapperByAttr.TryGetValue(sp.WrapperAttrKey, out var list))
                liveWrapperByAttr[sp.WrapperAttrKey] = list = [];
            list.Add(addr);
        }
        if (liveWrapperByAttr.Count > 0)
        {
            var mirrorsByWrapperAddr = new Dictionary<ulong, List<LuaMirroredCacheSlot>>();
            foreach (ulong addr in dedupScalars.Keys.ToArray())
            {
                var sp = dedupScalars[addr];
                if (!string.IsNullOrEmpty(sp.WrapperAttrKey)) continue;
                string normKey = sp.FieldName.Trim();
                if (normKey.StartsWith("currPlayer", StringComparison.OrdinalIgnoreCase))
                    normKey = normKey[10..];
                else if (normKey.StartsWith("cur", StringComparison.OrdinalIgnoreCase) && normKey.Length >= 5)
                    normKey = normKey[3..];
                if (!liveWrapperByAttr.TryGetValue(normKey, out var wrapperAddrs)) continue;
                dedupScalars[addr] = sp with
                {
                    GroupLabel = "Lua 5.3 字段",
                    EvidenceRank = Math.Min(sp.EvidenceRank, 52),
                    IsCacheSnapshot = true
                };

                // Pair guarded player/self save-profile cache copies with the authoritative live wrapper
                // so explicit edits & locks stay consistent with what the game serializes on save/restart.
                if (sp.ExpectedValueTypeTag is not (LuaTTNumFlt or LuaTTNumInt)
                    || !IsPlayerSaveCachePath(sp.SourcePath))
                    continue;
                byte[]? cacheValBytes = reader.Raw(sp.ValueAddress, 8);
                double cacheVal = cacheValBytes == null ? double.NaN
                    : sp.ExpectedValueTypeTag == LuaTTNumInt
                        ? BinaryPrimitives.ReadInt64LittleEndian(cacheValBytes)
                        : BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(cacheValBytes));
                foreach (ulong wAddr in wrapperAddrs)
                {
                    var wsp = dedupScalars[wAddr];
                    if (wsp.IsDerivedCache) continue;
                    if (!mirrorsByWrapperAddr.TryGetValue(wAddr, out var mList))
                        mirrorsByWrapperAddr[wAddr] = mList = [];
                    if (mList.Count >= 4 || mList.Any(m => m.ValueAddress == sp.ValueAddress)) continue;
                    bool tracksBase = wsp.CompanionAddAddress != 0
                        && double.IsFinite(cacheVal)
                        && double.IsFinite(wsp.ObservedBaseValue)
                        && double.IsFinite(wsp.ObservedResultValue)
                        && Math.Abs(wsp.ObservedBaseValue - wsp.ObservedResultValue) > 1e-3
                        && Math.Abs(cacheVal - wsp.ObservedBaseValue) < Math.Abs(cacheVal - wsp.ObservedResultValue);
                    mList.Add(new LuaMirroredCacheSlot(
                        TableAddress: sp.TableAddress,
                        IsArraySlot: sp.IsArraySlot,
                        ExpectedArraySize: sp.ExpectedArraySize,
                        ExpectedLSizeNode: sp.ExpectedLSizeNode,
                        BackingPointer: sp.BackingPointer,
                        ValueAddress: sp.ValueAddress,
                        ExpectedKeyValue: sp.ExpectedKeyValue,
                        ExpectedKeyTypeTag: sp.ExpectedKeyTypeTag,
                        TracksBaseValue: tracksBase));
                }
            }
            foreach (var (wAddr, mList) in mirrorsByWrapperAddr)
            {
                if (mList.Count > 0 && dedupScalars.TryGetValue(wAddr, out var wsp))
                    dedupScalars[wAddr] = wsp with { MirroredCacheSlots = mList };
            }
        }

        // Deduplicate logical names so every field has a unique key
        var orderedScalars = new List<LuaScalarSpec>(Math.Min(dedupScalars.Count, maxTargets));
        var usedLogicalNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sp in dedupScalars.Values
            .OrderByDescending(static s => s.EvidenceRank)
            .ThenBy(static s => s.OwnerName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static s => s.FieldName, StringComparer.OrdinalIgnoreCase))
        {
            if (orderedScalars.Count >= maxTargets) break;
            string name = sp.LogicalName;
            if (!usedLogicalNames.Add(name))
                name = $"{name}#0x{sp.ValueAddress & 0xFFFF:X}";
            orderedScalars.Add(name == sp.LogicalName ? sp : sp with { LogicalName = name });
        }

        var targets = new List<Godot4TrialTarget>(orderedScalars.Count);
        foreach (var sp in orderedScalars)
        {
            if (ReadCurrent(reader, sp, identity, canEdit) is { } target)
                targets.Add(target);
        }

        // Deduplicate inventory items by ValueAddress
        var dedupInv = new Dictionary<ulong, LuaScalarSpec>();
        foreach (var inv in inventorySpecs)
            dedupInv.TryAdd(inv.ValueAddress, inv);

        var orderedInv = new List<LuaScalarSpec>(Math.Min(dedupInv.Count, maxInventoryItems));
        var usedInvNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var inv in dedupInv.Values
            .OrderByDescending(static s => s.EvidenceRank)
            .ThenBy(static s => s.DisplayLabel, StringComparer.OrdinalIgnoreCase))
        {
            if (orderedInv.Count >= maxInventoryItems) break;
            string name = inv.LogicalName;
            if (!usedInvNames.Add(name))
                name = $"{name}#0x{inv.ValueAddress & 0xFFFF:X}";
            orderedInv.Add(name == inv.LogicalName ? inv : inv with { LogicalName = name });
        }

        string invIdentity = $"{identity}:inventory";
        var invTargets = new List<Godot4TrialTarget>(orderedInv.Count);
        foreach (var inv in orderedInv)
        {
            if (ReadCurrent(reader, inv, invIdentity, canEdit) is { } invTarget)
                invTargets.Add(invTarget);
        }

        string summary = targets.Count > 0 || invTargets.Count > 0
            ? $"已通过嵌入式 Lua 5.3 外部探针（{vm.ModuleName} · 零注入）发现 {targets.Count} 项活体属性" +
              (invTargets.Count > 0 ? $"与 {invTargets.Count} 项背包道具。" : "。")
            : $"已定位嵌入式 Lua 5.3 虚拟机（{vm.ModuleName}），暂未发现可绑定的活体游戏数值。";

        return new DiscoveryResult(vm, orderedScalars, targets, orderedInv, invTargets, summary);
    }

    internal static Godot4TrialTarget? ReadCurrent(
        BoundedReader reader,
        LuaScalarSpec spec,
        string identity,
        bool canEdit)
    {
        var guards = new List<Godot4MemoryGuard>(4);

        // Guard 1 & 2: Table backing layout (avoid GCObject.marked at +0x09 so Lua GC sweeps never invalidate!)
        if (spec.IsArraySlot)
        {
            byte[]? sizeArrBytes = reader.Raw(spec.TableAddress + 12, 4);
            byte[]? arrPtrBytes = reader.Raw(spec.TableAddress + TableArrayPtrOffset, 8);
            if (sizeArrBytes == null || arrPtrBytes == null) return null;
            uint liveSize = BinaryPrimitives.ReadUInt32LittleEndian(sizeArrBytes);
            ulong liveArr = BinaryPrimitives.ReadUInt64LittleEndian(arrPtrBytes);
            if (liveSize != spec.ExpectedArraySize || liveArr != spec.BackingPointer) return null;
            guards.Add(new Godot4MemoryGuard(spec.TableAddress + 12, sizeArrBytes));
            guards.Add(new Godot4MemoryGuard(spec.TableAddress + TableArrayPtrOffset, arrPtrBytes));
        }
        else
        {
            byte[]? lsizeByte = reader.Raw(spec.TableAddress + 11, 1);
            byte[]? nodePtrBytes = reader.Raw(spec.TableAddress + TableNodePtrOffset, 8);
            if (lsizeByte == null || nodePtrBytes == null) return null;
            ulong liveNode = BinaryPrimitives.ReadUInt64LittleEndian(nodePtrBytes);
            if (lsizeByte[0] != spec.ExpectedLSizeNode || liveNode != spec.BackingPointer) return null;
            guards.Add(new Godot4MemoryGuard(spec.TableAddress + 11, lsizeByte));
            guards.Add(new Godot4MemoryGuard(spec.TableAddress + TableNodePtrOffset, nodePtrBytes));

            // Guard 3: Exact TKey (12 bytes: value_ 8B + tt_ 4B at Node+0x10)
            byte[]? keyBytes = reader.Raw(spec.ValueAddress + 16, 12);
            if (keyBytes == null) return null;
            ulong liveKVal = BinaryPrimitives.ReadUInt64LittleEndian(keyBytes.AsSpan(0, 8));
            uint liveKTt = BinaryPrimitives.ReadUInt32LittleEndian(keyBytes.AsSpan(8, 4));
            if (liveKVal != spec.ExpectedKeyValue || liveKTt != spec.ExpectedKeyTypeTag)
                return null;
            guards.Add(new Godot4MemoryGuard(spec.ValueAddress + 16, keyBytes));
        }

        // Guard 4: Exact TValue.tt_ tag at ValueAddress + 8 (prevents writing float into nil/table/string slot!).
        // In Lua 5.3, a numeric slot dynamically switches between LUA_TNUMINT (0x13) and LUA_TNUMFLT (0x03)
        // on arithmetic/stat-up assignments; accept either numeric subtype and guard the exact live tag.
        byte[]? ttBytes = reader.Raw(spec.ValueAddress + 8, 4);
        if (ttBytes == null) return null;
        uint liveTt = BinaryPrimitives.ReadUInt32LittleEndian(ttBytes);
        bool expectedNumeric = spec.ExpectedValueTypeTag is (LuaTTNumFlt or LuaTTNumInt);
        bool liveNumeric = liveTt is (LuaTTNumFlt or LuaTTNumInt);
        if (expectedNumeric ? !liveNumeric : liveTt != spec.ExpectedValueTypeTag)
            return null;
        guards.Add(new Godot4MemoryGuard(spec.ValueAddress + 8, ttBytes));

        byte liveMonoType = spec.MonoType;
        string liveTargetType = spec.TargetType;
        double liveMin = spec.Minimum;
        double liveMax = spec.Maximum;
        bool liveIntOnly = spec.IntegerOnly;
        if (expectedNumeric && liveTt != spec.ExpectedValueTypeTag)
        {
            (liveMonoType, liveTargetType, liveMin, liveMax, liveIntOnly) = MapLuaScalar(liveTt);
        }

        // For Lua 5.3 bool (4-byte int at ValueAddress), verify upper 3 bytes are 0 so 1-byte Bool write is safe.
        if (spec.TargetType == "Bool")
        {
            byte[]? b4 = reader.Raw(spec.ValueAddress, 4);
            if (b4 == null || b4[1] != 0 || b4[2] != 0 || b4[3] != 0 || b4[0] > 1)
                return null;
        }

        if (spec.IsInventoryItem)
        {
            byte[]? raw8 = reader.Raw(spec.ValueAddress, 8);
            if (raw8 == null) return null;
            long countVal = liveTt == LuaTTNumInt
                ? BinaryPrimitives.ReadInt64LittleEndian(raw8)
                : (long)Math.Round(BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(raw8)));
            if (countVal < 0 || countVal > 1_000_000_000L)
                return null;

            string formatted = countVal.ToString(CultureInfo.InvariantCulture);
            string fp = FormattableString.Invariant($"unity:lua53:inv:{spec.TableAddress:X}:{spec.ValueAddress:X}:{liveTargetType}");
            var field = new EngineAttribute(
                Name: spec.LogicalName,
                Value: formatted,
                Type: liveTargetType,
                Label: spec.DisplayLabel,
                Note: $"嵌入式 Lua 5.3 背包条目（{spec.SourcePath} · 表结构与键类型守卫，零注入）",
                CanTrialWrite: canEdit,
                SourceName: spec.DisplayLabel,
                Group: spec.GroupLabel,
                ReferenceObjectId: $"0x{spec.TableAddress:X}",
                EditScope: canEdit ? "源头属性" : "",
                ObservedTotalValue: spec.ConfigMaxStack > 0 ? spec.ConfigMaxStack.ToString(CultureInfo.InvariantCulture) : "",
                EvidenceRank: Math.Clamp(spec.EvidenceRank / 9, 4, 12),
                WriteUnavailableReason: "",
                CanLock: canEdit)
            {
                ShowInQuickPanel = true,
                LiveLockTarget = canEdit,
                Structure = new AttributeStructure(OwnerClassToken: "luabag", Topology: "inventory_item", StorageKind: spec.TargetType)
            };
            var storage = new Godot4Storage(spec.ValueAddress, raw8, field, ContextGuards: guards);
            var invTarget = new Godot4TrialTarget(identity, fp, storage, 0, int.MaxValue, liveIntOnly);
            string? invBinding = canEdit ? Godot4Trial.StorageBinding(invTarget) : null;
            return invTarget with { Storage = storage with { Field = field with { StorageBinding = invBinding } } };
        }

        string scalarFp = FormattableString.Invariant($"unity:lua53:{spec.TableAddress:X}:{spec.ValueAddress:X}:{liveTargetType}");
        var target = BuildManagedScalarTarget(
            reader, identity, guards,
            spec.ValueAddress, liveMonoType, liveTargetType,
            liveMin, liveMax, liveIntOnly,
            "Lua 5.3", spec.LogicalName, spec.FieldName, spec.SourcePath,
            spec.GroupLabel, "Lua 5.3", spec.TableAddress,
            spec.EvidenceRank, scalarFp, canEdit,
            ownerClassName: spec.OwnerName,
            cleanSourcePath: spec.SourcePath);
        if (target == null) return null;

        // Preserve clean localized/semantic label, cache-snapshot demotion & derived-cache hint when supplied
        var f = target.Storage.Field;
        bool showQuick = canEdit && !spec.IsCacheSnapshot && (spec.EvidenceRank >= 54 || f.ShowInQuickPanel);
        string updatedNote = spec.CompanionValueAddress != 0
            ? (spec.MirroredCacheSlots is { Count: > 0 }
                ? f.Note + " · 已联动同步基础值、实时结果与存档缓存"
                : f.Note + " · 已联动同步基础值与实时结果")
            : spec.MirroredCacheSlots is { Count: > 0 }
                ? f.Note + " · 已联动同步存档缓存"
            : spec.IsCacheSnapshot
                ? f.Note + " · 存档/数据缓存副本（战斗受击时可能不实时变化，优先修改上方实体活体属性）"
                : f.Note;
        var updatedStructure = spec.IsCacheSnapshot
            ? (f.Structure ?? new AttributeStructure()) with { StorageKind = "cache", SupersededByPair = true }
            : f.Structure;
        var updatedField = f with
        {
            Label = !string.IsNullOrWhiteSpace(spec.DisplayLabel) ? spec.DisplayLabel : f.Label,
            Group = spec.GroupLabel,
            EditScope = spec.IsCacheSnapshot ? "派生缓存" : f.EditScope,
            Note = updatedNote,
            ShowInQuickPanel = showQuick,
            Structure = updatedStructure,
            RevertProne = canEdit && (spec.IsDerivedCache || f.RevertProne),
            ActionPolicyReason = canEdit && spec.IsDerivedCache
                ? "Lua 5.3 派生计算结果（易被游戏重算，建议改 baseValue 源头或开启锁定）"
                : f.ActionPolicyReason
        };
        return target with { Storage = target.Storage with { Field = updatedField } };
    }

    static bool IsPlayerSaveCachePath(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return false;
        string low = sourcePath.ToLowerInvariant();
        if (low.Contains("enemy", StringComparison.Ordinal)
            || low.Contains("monster", StringComparison.Ordinal)
            || low.Contains("boss", StringComparison.Ordinal)
            || low.Contains("npc", StringComparison.Ordinal)
            || low.Contains("pet", StringComparison.Ordinal)
            || low.Contains("partner", StringComparison.Ordinal)
            || low.Contains("servant", StringComparison.Ordinal)
            || low.Contains("companion", StringComparison.Ordinal)
            || low.Contains("arraymethodcache", StringComparison.Ordinal))
            return false;
        return low.Contains("selfdata", StringComparison.Ordinal)
            || low.Contains("rolecache", StringComparison.Ordinal)
            || low.Contains("playerdata", StringComparison.Ordinal)
            || low.Contains("savedata", StringComparison.Ordinal)
            || low.Contains("profile", StringComparison.Ordinal);
    }

    static bool IsMutableVitalWrapperAttr(string attrName)
    {
        string low = attrName.Trim().ToLowerInvariant();
        return low is "hp" or "curhp" or "currhp" or "health" or "curhealth" or "life"
            or "mp" or "curmp" or "currmp" or "mana" or "sp" or "stamina" or "energy"
            or "shield" or "armor" or "soul" or "rage" or "fury" or "oxygen" or "hunger" or "thirst" or "sanity";
    }

    static bool TryWriteGuardedLuaNumericSlot(
        IMemorySource source,
        ulong tableAddr,
        bool isArraySlot,
        uint expectedArraySize,
        byte expectedLSizeNode,
        ulong backingPtr,
        ulong valueAddr,
        ulong expectedKeyVal,
        uint expectedKeyTt,
        double targetVal)
    {
        var hdr = new byte[TableHeaderSize];
        if (!source.Read(tableAddr, hdr, hdr.Length) || (hdr[8] & 0x0F) != LuaTTTable)
            return false;
        if (isArraySlot)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(TableSizeArrayOffset, 4)) != expectedArraySize
                || BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(TableArrayPtrOffset, 8)) != backingPtr)
                return false;
        }
        else
        {
            if (hdr[11] != expectedLSizeNode
                || BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(TableNodePtrOffset, 8)) != backingPtr)
                return false;
            var keyBuf = new byte[12];
            if (!source.Read(valueAddr + 16, keyBuf, 12)
                || BinaryPrimitives.ReadUInt64LittleEndian(keyBuf.AsSpan(0, 8)) != expectedKeyVal
                || BinaryPrimitives.ReadUInt32LittleEndian(keyBuf.AsSpan(8, 4)) != expectedKeyTt)
                return false;
        }

        var ttBuf = new byte[4];
        if (!source.Read(valueAddr + 8, ttBuf, 4))
            return false;
        uint liveTt = BinaryPrimitives.ReadUInt32LittleEndian(ttBuf);
        if (liveTt is not (LuaTTNumFlt or LuaTTNumInt))
            return false;

        byte[] desired = liveTt == LuaTTNumInt
            ? BitConverter.GetBytes((long)Math.Round(targetVal))
            : BitConverter.GetBytes(targetVal);
        var current = new byte[8];
        if (source.Read(valueAddr, current, 8) && current.AsSpan().SequenceEqual(desired))
            return true;
        return source.Write(valueAddr, desired);
    }

    /// <summary>
    /// Atomically syncs the companion baseValue slot (for additive live wrappers) and any guarded
    /// player save-profile cache copies after the primary live write/lock succeeds, strictly verifying
    /// table backing guards, keys, and live numeric TValue tags first.
    /// </summary>
    internal static bool TrySyncCompanion(IMemorySource source, LuaScalarSpec spec, string targetText)
    {
        if (!source.IsAlive || !double.TryParse(targetText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            || !double.IsFinite(parsed))
            return false;

        bool anySynced = false;
        double desiredBaseVal = parsed;

        if (spec.CompanionValueAddress != 0 && spec.CompanionValueTypeTag is (LuaTTNumFlt or LuaTTNumInt))
        {
            var hdr = new byte[TableHeaderSize];
            if (source.Read(spec.TableAddress, hdr, hdr.Length) && (hdr[8] & 0x0F) == LuaTTTable)
            {
                bool headerOk = spec.IsArraySlot
                    ? BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(TableSizeArrayOffset, 4)) == spec.ExpectedArraySize
                      && BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(TableArrayPtrOffset, 8)) == spec.BackingPointer
                    : hdr[11] == spec.ExpectedLSizeNode
                      && BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(TableNodePtrOffset, 8)) == spec.BackingPointer;

                if (headerOk)
                {
                    var ttBuf = new byte[4];
                    if (source.Read(spec.CompanionValueAddress + 8, ttBuf, 4))
                    {
                        uint liveCompTt = BinaryPrimitives.ReadUInt32LittleEndian(ttBuf);
                        if (liveCompTt is (LuaTTNumFlt or LuaTTNumInt))
                        {
                            double liveAdd = 0.0;
                            bool addOk = true;
                            if (spec.CompanionAddAddress != 0 && spec.CompanionAddTypeTag is (LuaTTNumFlt or LuaTTNumInt))
                            {
                                var addTtBuf = new byte[4];
                                var addValBuf = new byte[8];
                                if (source.Read(spec.CompanionAddAddress + 8, addTtBuf, 4)
                                    && source.Read(spec.CompanionAddAddress, addValBuf, 8))
                                {
                                    uint liveAddTt = BinaryPrimitives.ReadUInt32LittleEndian(addTtBuf);
                                    if (liveAddTt is (LuaTTNumFlt or LuaTTNumInt))
                                    {
                                        liveAdd = liveAddTt == LuaTTNumInt
                                            ? BinaryPrimitives.ReadInt64LittleEndian(addValBuf)
                                            : BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(addValBuf));
                                        if (!double.IsFinite(liveAdd)) addOk = false;
                                    }
                                    else addOk = false;
                                }
                                else addOk = false;
                            }

                            if (addOk)
                            {
                                desiredBaseVal = spec.CompanionAddAddress != 0 ? Math.Max(0.0, parsed - liveAdd) : parsed;
                                byte[] desired = liveCompTt == LuaTTNumInt
                                    ? BitConverter.GetBytes((long)Math.Round(desiredBaseVal))
                                    : BitConverter.GetBytes(desiredBaseVal);
                                var current = new byte[8];
                                if (source.Read(spec.CompanionValueAddress, current, 8) && current.AsSpan().SequenceEqual(desired))
                                    anySynced = true;
                                else if (source.Write(spec.CompanionValueAddress, desired))
                                    anySynced = true;
                            }
                        }
                    }
                }
            }
        }

        if (spec.MirroredCacheSlots is { Count: > 0 } mirrors)
        {
            foreach (var slot in mirrors)
            {
                double mirrorVal = slot.TracksBaseValue ? desiredBaseVal : parsed;
                if (TryWriteGuardedLuaNumericSlot(
                    source, slot.TableAddress, slot.IsArraySlot, slot.ExpectedArraySize,
                    slot.ExpectedLSizeNode, slot.BackingPointer, slot.ValueAddress,
                    slot.ExpectedKeyValue, slot.ExpectedKeyTypeTag, mirrorVal))
                {
                    anySynced = true;
                }
            }
        }

        return anySynced;
    }

    static void WalkStateTable(
        BoundedReader reader,
        string rootName,
        string path,
        ulong tableAddr,
        int depth,
        Dictionary<ulong, int> visitedTableDepth,
        ref int visitedBudget,
        List<LuaScalarSpec> scalarSpecs,
        List<LuaScalarSpec> inventorySpecs,
        Dictionary<long, string> itemNameMap,
        Dictionary<long, int> itemMaxStackMap,
        Dictionary<long, string> resNameMap,
        int maxInventoryItems)
    {
        if (depth > 5 || visitedBudget <= 0 || scalarSpecs.Count >= 1600)
            return;
        // Depth-aware cycle guard: if a shared entity table was only touched via a deep back-pointer (e.g. depth 5),
        // allow a primary root arriving at a shallower depth (e.g. depth 0..1) to descend into its child components.
        if (visitedTableDepth.TryGetValue(tableAddr, out int previousDepth) && previousDepth <= depth)
            return;
        visitedTableDepth[tableAddr] = depth;
        visitedBudget--;

        bool isInventoryBranch = ContainsAnyKeyword(path, InventoryContainerKeywords);
        bool isResourceBranch = ContainsAnyKeyword(path, ["restype", "currency", "money", "wallet", "resource"]);
        bool isAttrContainer = ContainsAnyKeyword(path, ["attr", "numeric", "stat", "prop", "param", "_children", "children", "_comps", "components"]);
        var tbl = ReadTable(reader, tableAddr, maxArray: isAttrContainer ? 128 : (depth <= 1 ? 64 : 32), maxNodes: isInventoryBranch || isAttrContainer ? 256 : 512);
        if (tbl == null || tbl.Entries.Count == 0)
            return;

        // Pattern 3: Check if this table is itself a live inventory item record ({ id, count }) or wrapper ({ guid, data = { id, count } })
        if (isInventoryBranch && inventorySpecs.Count < maxInventoryItems
            && TryExtractInventoryItem(reader, path, tbl, itemNameMap, itemMaxStackMap, out var invSpec))
        {
            inventorySpecs.Add(invSpec);
            return;
        }

        // Pattern 2: Check if this table is a structured attribute object ({ baseValue, result, ... })
        if (depth >= 2 && TryExtractAttributeWrapper(reader, path, rootName, tbl, scalarSpecs))
            return;

        // Avoid exploding into huge non-inventory lookup tables
        if (!isInventoryBranch && tbl.Entries.Count > 256)
            return;

        var childTables = new List<(string Key, ulong Addr, int Priority)>();
        foreach (var e in tbl.Entries)
        {
            if (e.ValueTypeLow == LuaTTFunction) continue;
            if (!string.IsNullOrEmpty(e.StringKey))
            {
                if (StdLibSkipKeys.Contains(e.StringKey) || IsStaticConfigTableName(e.StringKey))
                    continue;
            }

            string keyLabel = e.DisplayKey;
            if (e.ValueTypeLow == LuaTTTable && BoundedReader.Pointer(e.ValueRaw))
            {
                int childPri = ScoreChildBranch(keyLabel, path, depth);
                if (childPri >= 0)
                    childTables.Add((keyLabel, e.ValueRaw, childPri));
                continue;
            }

            if (depth == 0) continue; // Skip bare globals at depth 0 unless inside a structured state table

            // Pattern 1: Direct scalar leaf (Float64 / Int64 / Bool)
            if (e.ValueTypeTag is not (LuaTTNumFlt or LuaTTNumInt or LuaTTBoolean))
                continue;

            if (TryBuildScalarSpec(rootName, path, tbl, e, isResourceBranch, resNameMap, out var scalarSpec))
                scalarSpecs.Add(scalarSpec);
        }

        // Recurse into highest-priority child tables first
        int maxChildren = isInventoryBranch || isAttrContainer ? 128 : (depth <= 1 ? 48 : 36);
        int walked = 0;
        foreach (var child in childTables.OrderByDescending(static c => c.Priority).ThenBy(static c => c.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (++walked > maxChildren || visitedBudget <= 0 || scalarSpecs.Count >= 1600)
                break;
            string childPath = $"{path}.{child.Key}";
            WalkStateTable(
                reader, rootName, childPath, child.Addr, depth + 1,
                visitedTableDepth, ref visitedBudget,
                scalarSpecs, inventorySpecs, itemNameMap, itemMaxStackMap, resNameMap, maxInventoryItems);
        }
    }

    static bool TryExtractAttributeWrapper(
        BoundedReader reader,
        string path,
        string rootName,
        LuaTableView tbl,
        List<LuaScalarSpec> scalarSpecs)
    {
        if (tbl.Entries.Count > 24) return false;
        var baseEntry = tbl.FindString("baseValue") ?? tbl.FindString("base");
        var resultEntry = tbl.FindString("result") ?? tbl.FindString("finalValue");
        var valEntry = tbl.FindString("value") ?? tbl.FindString("curValue") ?? tbl.FindString("current");
        if (baseEntry == null && resultEntry == null && valEntry == null)
            return false;
        // Must have at least two wrapper-style numeric fields (e.g. baseValue+result or baseValue+pctAdd) so normal player structs aren't mistaken
        int wrapperHits = 0;
        foreach (string wf in AttributeWrapperFieldPriority)
        {
            if (tbl.FindString(wf) is { ValueTypeTag: LuaTTNumFlt or LuaTTNumInt })
                wrapperHits++;
        }
        if (wrapperHits < 2)
            return false;

        // Recover attribute name from path segment or, for ECS component arrays (_children[4]), from the table's own name/attrType field
        string attrName = LastSegment(path);
        bool fromComponentArray = IsNumericOrBracketed(attrName);
        if (fromComponentArray || string.IsNullOrWhiteSpace(attrName))
        {
            var selfNameEntry = tbl.FindString("name") ?? tbl.FindString("attrType")
                ?? tbl.FindString("statName") ?? tbl.FindString("typeName") ?? tbl.FindString("key");
            if (selfNameEntry is { ValueTypeLow: LuaTTStringMask }
                && ReadLuaString(reader, selfNameEntry.ValueRaw) is { Length: > 0 } resolvedAttr)
            {
                attrName = resolvedAttr.Trim();
            }
        }
        if (string.IsNullOrWhiteSpace(attrName) || IsNumericOrBracketed(attrName) || IsNoiseAttrName(attrName))
            return true; // Consume wrapper so raw internal sub-fields (add/pctAdd/finalAdd) never leak as bare scalars

        int baseScore = ScoreGameplayAttributeName(attrName, path);
        if (baseScore < 35) return true; // Consume low-priority modifier wrappers (e.g. *_PCTADD) cleanly

        static double ReadLuaNum(LuaTableEntry e) =>
            e.ValueTypeTag == LuaTTNumInt ? (long)e.ValueRaw : BitConverter.Int64BitsToDouble((long)e.ValueRaw);

        bool zeroPctAndFinal = true;
        foreach (string modKey in new[] { "pctAdd", "finalAdd", "finalPctAdd" })
        {
            if (tbl.FindString(modKey) is { ValueTypeTag: LuaTTNumFlt or LuaTTNumInt } me
                && Math.Abs(ReadLuaNum(me)) > 1e-6)
            {
                zeroPctAndFinal = false;
                break;
            }
        }
        var addEntry = tbl.FindString("add");
        double addVal = addEntry is { ValueTypeTag: LuaTTNumFlt or LuaTTNumInt } ? ReadLuaNum(addEntry) : 0.0;
        bool provenAdditivePool = baseEntry != null && resultEntry != null
            && baseEntry.ValueTypeTag is (LuaTTNumFlt or LuaTTNumInt)
            && resultEntry.ValueTypeTag is (LuaTTNumFlt or LuaTTNumInt)
            && zeroPctAndFinal
            && Math.Abs((ReadLuaNum(baseEntry) + addVal) - ReadLuaNum(resultEntry)) < 1e-3;

        double obsBase = baseEntry is { ValueTypeTag: LuaTTNumFlt or LuaTTNumInt } ? ReadLuaNum(baseEntry) : double.NaN;
        double obsResult = resultEntry is { ValueTypeTag: LuaTTNumFlt or LuaTTNumInt } ? ReadLuaNum(resultEntry) : double.NaN;
        bool stableMutableVital = resultEntry != null
            && resultEntry.ValueTypeTag is (LuaTTNumFlt or LuaTTNumInt)
            && IsMutableVitalWrapperAttr(attrName);

        void Emit(LuaTableEntry entry, string suffix, bool isDerived, int bonus,
            ulong companionAddr = 0, uint companionTt = 0, ulong addAddr = 0, uint addTt = 0)
        {
            if (entry.ValueTypeTag is not (LuaTTNumFlt or LuaTTNumInt)) return;
            var (monoType, targetType, min, max, intOnly) = MapLuaScalar(entry.ValueTypeTag);
            string parentPath = path.LastIndexOf('.') is int dot and > 0 ? path[..dot] : path;
            string cleanParent = SanitizePath(parentPath);
            string owner = fromComponentArray ? rootName : SecondLastSegment(path, rootName);
            string fieldName = suffix.Length == 0 ? attrName : $"{attrName}_{suffix}";
            string logical = $"lua.{cleanParent}.{fieldName}";
            string cleanSource = suffix.Length == 0 ? $"{cleanParent}.{attrName}" : $"{cleanParent}.{attrName}.{entry.DisplayKey}";
            string group = !isDerived && baseScore >= 85 ? "核心状态"
                : baseScore >= 65 ? "主要" : "Lua 5.3 属性";
            scalarSpecs.Add(new LuaScalarSpec(
                LogicalName: logical,
                DisplayLabel: fieldName,
                OwnerName: owner,
                FieldName: fieldName,
                SourcePath: cleanSource,
                GroupLabel: group,
                TableAddress: tbl.TableAddress,
                IsArraySlot: entry.IsArraySlot,
                ExpectedArraySize: tbl.SizeArray,
                ExpectedLSizeNode: tbl.LSizeNode,
                BackingPointer: entry.IsArraySlot ? tbl.ArrayPtr : tbl.NodePtr,
                ValueAddress: entry.ValueAddress,
                ExpectedValueTypeTag: entry.ValueTypeTag,
                ExpectedKeyValue: entry.KeyRaw,
                ExpectedKeyTypeTag: entry.KeyTypeTag,
                MonoType: monoType,
                TargetType: targetType,
                Minimum: min,
                Maximum: max,
                IntegerOnly: intOnly,
                EvidenceRank: Math.Min(115, baseScore + bonus),
                IsDerivedCache: isDerived,
                CompanionValueAddress: companionAddr,
                CompanionValueTypeTag: companionTt,
                WrapperAttrKey: attrName,
                CompanionAddAddress: addAddr,
                CompanionAddTypeTag: addTt,
                ObservedBaseValue: obsBase,
                ObservedResultValue: obsResult));
        }

        if (provenAdditivePool || stableMutableVital)
        {
            // Proven additive live stat wrapper (baseValue + add == result, pctAdd == 0) or core mutable vital pool
            // (HP/MP/Stamina/etc.): keep one stable logical field name (lua.<Owner>.<Attr>) so stat-up recalculations
            // never rename the field or drop active locks, and sync companion baseValue when additive.
            bool hasLiveBase = baseEntry is { ValueTypeTag: LuaTTNumFlt or LuaTTNumInt };
            bool hasLiveAdd = provenAdditivePool && addEntry is { ValueTypeTag: LuaTTNumFlt or LuaTTNumInt };
            Emit(resultEntry!, "", isDerived: false, bonus: 22,
                companionAddr: hasLiveBase && (provenAdditivePool || zeroPctAndFinal) ? baseEntry!.ValueAddress : 0,
                companionTt: hasLiveBase && (provenAdditivePool || zeroPctAndFinal) ? baseEntry!.ValueTypeTag : 0,
                addAddr: hasLiveAdd ? addEntry!.ValueAddress : 0,
                addTt: hasLiveAdd ? addEntry!.ValueTypeTag : 0);
        }
        else
        {
            if (baseEntry != null) Emit(baseEntry, "base", isDerived: false, bonus: 14);
            if (resultEntry != null) Emit(resultEntry, "result", isDerived: true, bonus: 8);
            if (valEntry != null && baseEntry == null) Emit(valEntry, "", isDerived: false, bonus: 12);
        }
        return true;
    }

    static bool TryExtractInventoryItem(
        BoundedReader reader,
        string path,
        LuaTableView tbl,
        Dictionary<long, string> itemNameMap,
        Dictionary<long, int> itemMaxStackMap,
        out LuaScalarSpec spec)
    {
        spec = null!;
        if (tbl.Entries.Count > 32) return false;

        LuaTableView targetTbl = tbl;
        string targetPath = path;
        if (FindAnyEntry(tbl, ItemCountFieldNames) == null
            && tbl.FindString("data") is { ValueTypeLow: LuaTTTable } nestedData
            && BoundedReader.Pointer(nestedData.ValueRaw))
        {
            var inner = ReadTable(reader, nestedData.ValueRaw, maxArray: 8, maxNodes: 64);
            if (inner != null && FindAnyEntry(inner, ItemCountFieldNames) != null)
            {
                targetTbl = inner;
                targetPath = $"{path}.data";
            }
        }

        var idEntry = FindAnyEntry(targetTbl, ItemIdFieldNames);
        var countEntry = FindAnyEntry(targetTbl, ItemCountFieldNames);
        if (idEntry == null || countEntry == null)
            return false;
        if (idEntry.ValueTypeTag is not (LuaTTNumInt or LuaTTNumFlt)
            || countEntry.ValueTypeTag is not (LuaTTNumInt or LuaTTNumFlt))
            return false;

        long itemId = ReadLuaInt(idEntry.ValueRaw, idEntry.ValueTypeTag);
        long countVal = ReadLuaInt(countEntry.ValueRaw, countEntry.ValueTypeTag);
        if (itemId <= 0 || countVal < 0 || countVal > 1_000_000_000L)
            return false;

        string? resolvedName = itemNameMap.TryGetValue(itemId, out string? n) ? n : null;
        string display = !string.IsNullOrWhiteSpace(resolvedName)
            ? $"{resolvedName} (#{itemId})"
            : $"Item #{itemId}";
        var (monoType, targetType, _, _, intOnly) = MapLuaScalar(countEntry.ValueTypeTag);
        itemMaxStackMap.TryGetValue(itemId, out int cfgMaxStack);
        spec = new LuaScalarSpec(
            LogicalName: $"lua.item.{itemId}",
            DisplayLabel: display,
            OwnerName: "LuaBag",
            FieldName: countEntry.DisplayKey,
            SourcePath: $"{targetPath}.{countEntry.DisplayKey}",
            GroupLabel: "背包道具",
            TableAddress: targetTbl.TableAddress,
            IsArraySlot: countEntry.IsArraySlot,
            ExpectedArraySize: targetTbl.SizeArray,
            ExpectedLSizeNode: targetTbl.LSizeNode,
            BackingPointer: countEntry.IsArraySlot ? targetTbl.ArrayPtr : targetTbl.NodePtr,
            ValueAddress: countEntry.ValueAddress,
            ExpectedValueTypeTag: countEntry.ValueTypeTag,
            ExpectedKeyValue: countEntry.KeyRaw,
            ExpectedKeyTypeTag: countEntry.KeyTypeTag,
            MonoType: monoType,
            TargetType: targetType,
            Minimum: 0,
            Maximum: int.MaxValue,
            IntegerOnly: intOnly,
            EvidenceRank: countVal > 1 ? 85 : 65,
            IsInventoryItem: true,
            ItemIdText: itemId.ToString(CultureInfo.InvariantCulture),
            ConfigMaxStack: cfgMaxStack);
        return true;
    }

    static bool TryBuildScalarSpec(
        string rootName,
        string path,
        LuaTableView tbl,
        LuaTableEntry entry,
        bool isResourceBranch,
        Dictionary<long, string> resNameMap,
        out LuaScalarSpec spec)
    {
        spec = null!;
        string key = entry.DisplayKey;
        if (string.IsNullOrWhiteSpace(key)) return false;

        // Skip internal IDs, timestamps, handles, and UI/visual noise
        if (entry.StringKey != null)
        {
            string low = entry.StringKey.ToLowerInvariant();
            if (low is "id" or "instanceid" or "index" or "modified" or "active" or "enable" or "isdisposed"
                or "playergender" or "playertype" or "playercareer" or "playerid" or "playalltime" or "playteamtime"
                or "gametime" or "mountguididx" or "layerweightcount" or "romancgender" or "romancegender")
                return false;
            if (IsVisualOrAudioNoiseField(entry.StringKey) || IsNoiseAttrName(entry.StringKey))
                return false;
            if (entry.ValueTypeTag == LuaTTBoolean && !IsInterestingLuaBool(low))
                return false;
        }
        else
        {
            // Numeric key: only surface inside resource/currency maps (e.g. RestypeCache.data[2] = 926135)
            if (!isResourceBranch || entry.ValueTypeTag is not (LuaTTNumInt or LuaTTNumFlt))
                return false;
        }

        int score;
        string displayLabel;
        string fieldName;
        if (entry.StringKey == null && isResourceBranch && long.TryParse(key, out long resId))
        {
            score = 98;
            fieldName = $"res_{resId}";
            displayLabel = resNameMap.TryGetValue(resId, out string? rn)
                && !string.IsNullOrWhiteSpace(rn)
                && !rn.StartsWith("res_", StringComparison.OrdinalIgnoreCase)
                ? $"{rn} (资源 #{resId})"
                : $"资源 / 货币 #{resId}";
        }
        else
        {
            fieldName = key;
            displayLabel = key;
            score = ScoreGameplayAttributeName(key, path);
            if (score < 40) return false;
        }

        // Validate finite numeric values
        if (entry.ValueTypeTag == LuaTTNumFlt)
        {
            double d = BitConverter.Int64BitsToDouble((long)entry.ValueRaw);
            if (!double.IsFinite(d) || Math.Abs(d) > 1e12) return false;
        }
        else if (entry.ValueTypeTag == LuaTTNumInt)
        {
            long iv = (long)entry.ValueRaw;
            if (Math.Abs(iv) > 1_000_000_000_000L) return false;
        }

        var (monoType, targetType, min, max, intOnly) = MapLuaScalar(entry.ValueTypeTag);
        string owner = LastSegment(path);
        string pathLow = path.ToLowerInvariant();
        bool isCacheCopy = !IsLiveEntityComponentPath(pathLow) && IsCacheSnapshotPath(pathLow)
            && IsCombatVitalOrStat(fieldName.ToLowerInvariant());
        string group = isCacheCopy ? "Lua 5.3 字段" : score >= 85 ? "核心状态" : score >= 65 ? "主要" : "Lua 5.3 字段";
        spec = new LuaScalarSpec(
            LogicalName: $"lua.{SanitizePath(path)}.{fieldName}",
            DisplayLabel: displayLabel,
            OwnerName: string.IsNullOrWhiteSpace(owner) ? rootName : owner,
            FieldName: fieldName,
            SourcePath: $"{path}.{key}",
            GroupLabel: group,
            TableAddress: tbl.TableAddress,
            IsArraySlot: entry.IsArraySlot,
            ExpectedArraySize: tbl.SizeArray,
            ExpectedLSizeNode: tbl.LSizeNode,
            BackingPointer: entry.IsArraySlot ? tbl.ArrayPtr : tbl.NodePtr,
            ValueAddress: entry.ValueAddress,
            ExpectedValueTypeTag: entry.ValueTypeTag,
            ExpectedKeyValue: entry.KeyRaw,
            ExpectedKeyTypeTag: entry.KeyTypeTag,
            MonoType: monoType,
            TargetType: targetType,
            Minimum: min,
            Maximum: max,
            IntegerOnly: intOnly,
            EvidenceRank: Math.Min(115, score),
            IsCacheSnapshot: isCacheCopy);
        return true;
    }

    static void CollectModuleClosureUpvalueTables(
        BoundedReader reader,
        string moduleName,
        ulong moduleTableAddr,
        ulong globalsAddr,
        Action<string, ulong> onTable)
    {
        var tbl = ReadTable(reader, moduleTableAddr, maxArray: 4, maxNodes: 128);
        if (tbl == null) return;

        int inspectedClosures = 0;
        var seen = new HashSet<ulong> { moduleTableAddr, globalsAddr };
        foreach (var entry in tbl.Entries)
        {
            if (inspectedClosures >= 24) break;
            if ((entry.ValueTypeTag & 0x3F) != LuaTTLClosure || !BoundedReader.Pointer(entry.ValueRaw))
                continue;
            inspectedClosures++;

            byte[]? hdr = reader.Raw(entry.ValueRaw, LClosureUpvalsOffset);
            if (hdr == null) continue;
            int nup = hdr[10];
            if (nup <= 0 || nup > 24) continue;

            byte[]? uvPtrs = reader.Raw(entry.ValueRaw + LClosureUpvalsOffset, nup * 8);
            if (uvPtrs == null) continue;
            for (int i = 0; i < nup; i++)
            {
                ulong uvAddr = BinaryPrimitives.ReadUInt64LittleEndian(uvPtrs.AsSpan(i * 8, 8));
                if (!BoundedReader.Pointer(uvAddr)) continue;
                byte[]? vPtrBuf = reader.Raw(uvAddr, 8);
                if (vPtrBuf == null) continue;
                ulong vAddr = BinaryPrimitives.ReadUInt64LittleEndian(vPtrBuf);
                if (!BoundedReader.Pointer(vAddr)) continue;
                byte[]? tv = reader.Raw(vAddr, 16);
                if (tv == null) continue;
                ulong val = BinaryPrimitives.ReadUInt64LittleEndian(tv.AsSpan(0, 8));
                uint tt = BinaryPrimitives.ReadUInt32LittleEndian(tv.AsSpan(8, 4));
                if ((tt & 0x0F) == LuaTTTable && BoundedReader.Pointer(val) && seen.Add(val))
                {
                    onTable($"{moduleName}.upval", val);
                }
            }
        }
    }

    static void ResolveGenericLocalizationInPlace(
        BoundedReader reader,
        LuaTableView? loaded,
        Dictionary<long, string> itemNameMap,
        Dictionary<long, string> resNameMap)
    {
        if (loaded == null || (itemNameMap.Count == 0 && resNameMap.Count == 0)) return;
        var neededKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string v in itemNameMap.Values)
            if (LooksLikeLocalizationKey(v)) neededKeys.Add(v);
        foreach (string v in resNameMap.Values)
            if (LooksLikeLocalizationKey(v)) neededKeys.Add(v);
        if (neededKeys.Count == 0) return;

        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in loaded.Entries)
        {
            if (resolved.Count >= neededKeys.Count) break;
            if (string.IsNullOrEmpty(e.StringKey) || e.ValueTypeLow != LuaTTTable || !BoundedReader.Pointer(e.ValueRaw))
                continue;
            string low = e.StringKey.ToLowerInvariant();
            if (!(low.Contains("lang", StringComparison.Ordinal) || low.Contains("i18n", StringComparison.Ordinal)
                || low.Contains("localiz", StringComparison.Ordinal) || low.Contains("strtable", StringComparison.Ordinal)
                || low.Contains("textcfg", StringComparison.Ordinal) || low.Contains("versioncn", StringComparison.Ordinal)
                || low.EndsWith("_cn", StringComparison.Ordinal) || low.Contains("zh_cn", StringComparison.Ordinal)
                || low.Contains("zhcn", StringComparison.Ordinal)))
                continue;
            if (low.Contains("story", StringComparison.Ordinal) || low.Contains("dialog", StringComparison.Ordinal))
                continue;

            // Scan hash nodes of the localization table selectively matching ONLY neededKeys (fast, bounded).
            ScanLocalizationTableForKeys(reader, e.ValueRaw, neededKeys, resolved);
        }

        if (resolved.Count == 0) return;
        foreach (long k in itemNameMap.Keys.ToArray())
        {
            if (resolved.TryGetValue(itemNameMap[k], out string? loc) && !string.IsNullOrWhiteSpace(loc))
                itemNameMap[k] = loc;
        }
        foreach (long k in resNameMap.Keys.ToArray())
        {
            if (resolved.TryGetValue(resNameMap[k], out string? loc) && !string.IsNullOrWhiteSpace(loc))
                resNameMap[k] = loc;
        }
    }

    static bool LooksLikeLocalizationKey(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length > 64) return false;
        foreach (char c in s)
        {
            if (c > 127) return false; // Already contains non-ASCII (e.g. CJK) text
        }
        return s.Contains('_', StringComparison.Ordinal) || s.Contains('.', StringComparison.Ordinal);
    }

    static void ScanLocalizationTableForKeys(
        BoundedReader reader,
        ulong tableAddr,
        HashSet<string> neededKeys,
        Dictionary<string, string> resolved)
    {
        byte[]? hdr = reader.Raw(tableAddr, TableHeaderSize);
        if (hdr == null || (hdr[8] & 0x0F) != LuaTTTable) return;
        byte lSizeNode = hdr[11];
        ulong nodePtr = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(TableNodePtrOffset, 8));
        if (lSizeNode > 17 || !BoundedReader.Pointer(nodePtr)) return;

        int nSize = Math.Min(1 << lSizeNode, 65536);
        const int BatchNodes = 2048;
        for (int start = 0; start < nSize && resolved.Count < neededKeys.Count; start += BatchNodes)
        {
            int count = Math.Min(BatchNodes, nSize - start);
            byte[]? nbuf = reader.Raw(nodePtr + (ulong)(start * NodeSlotStride), count * NodeSlotStride);
            if (nbuf == null) break;
            for (int i = 0; i < count && resolved.Count < neededKeys.Count; i++)
            {
                int off = i * NodeSlotStride;
                uint vtt = BinaryPrimitives.ReadUInt32LittleEndian(nbuf.AsSpan(off + 8, 4));
                if (vtt == 0) continue;
                uint ktt = BinaryPrimitives.ReadUInt32LittleEndian(nbuf.AsSpan(off + 24, 4));
                if ((ktt & 0x0F) != LuaTTStringMask) continue;
                ulong kval = BinaryPrimitives.ReadUInt64LittleEndian(nbuf.AsSpan(off + 16, 8));
                string? ks = ReadLuaString(reader, kval);
                if (string.IsNullOrEmpty(ks) || !neededKeys.Contains(ks) || resolved.ContainsKey(ks))
                    continue;
                ulong val = BinaryPrimitives.ReadUInt64LittleEndian(nbuf.AsSpan(off, 8));
                byte vLow = (byte)(vtt & 0x0F);
                if (vLow == LuaTTStringMask && ReadLuaString(reader, val) is { Length: > 0 } str)
                {
                    resolved[ks] = str;
                }
                else if (vLow == LuaTTTable && BoundedReader.Pointer(val))
                {
                    var row = ReadTable(reader, val, maxArray: 4, maxNodes: 16);
                    var textEntry = row?.FindString("cn") ?? row?.FindString("zh") ?? row?.FindString("zh_cn")
                        ?? row?.FindString("chinese") ?? row?.FindString("text") ?? row?.FindString("value") ?? row?.FindString("content");
                    if (textEntry is { ValueTypeLow: LuaTTStringMask } && ReadLuaString(reader, textEntry.ValueRaw) is { Length: > 0 } s2)
                        resolved[ks] = s2;
                }
            }
        }
    }

    static readonly string[] ItemStackLimitFieldNames =
        ["maxStack", "stackLimit", "maxNum", "maxCount", "maxOverlap", "overlap", "pileLimit", "stackMax", "overlay", "overlayNum", "limitNum", "maxOverlay"];

    static Dictionary<long, string> BuildGenericConfigNameMap(
        BoundedReader reader,
        LuaTableView? loaded,
        string[] keywords,
        Dictionary<long, int>? maxStackOut = null)
    {
        var map = new Dictionary<long, string>();
        if (loaded == null) return map;
        foreach (var e in loaded.Entries)
        {
            if (string.IsNullOrEmpty(e.StringKey) || e.ValueTypeLow != LuaTTTable || !BoundedReader.Pointer(e.ValueRaw))
                continue;
            string low = e.StringKey.ToLowerInvariant();
            bool isCfg = low.Contains("dict", StringComparison.Ordinal) || low.Contains("cfg", StringComparison.Ordinal)
                || low.Contains("config", StringComparison.Ordinal) || low.Contains("sheet", StringComparison.Ordinal);
            if (!isCfg || !keywords.Any(k => low.Contains(k, StringComparison.Ordinal)))
                continue;

            var tbl = ReadTable(reader, e.ValueRaw, maxArray: 64, maxNodes: 2048);
            if (tbl == null) continue;
            foreach (var rowEntry in tbl.Entries)
            {
                if (map.Count >= 4000) break;
                if (rowEntry.ValueTypeLow != LuaTTTable || !BoundedReader.Pointer(rowEntry.ValueRaw))
                    continue;
                if (!long.TryParse(rowEntry.DisplayKey, out long id) || id <= 0)
                    continue;
                var row = ReadTable(reader, rowEntry.ValueRaw, maxArray: 4, maxNodes: 48);
                if (row == null) continue;
                if (maxStackOut != null && !maxStackOut.ContainsKey(id))
                {
                    var stackEntry = FindAnyEntry(row, ItemStackLimitFieldNames);
                    if (stackEntry is { ValueTypeTag: LuaTTNumInt or LuaTTNumFlt })
                    {
                        long lim = ReadLuaInt(stackEntry.ValueRaw, stackEntry.ValueTypeTag);
                        if (lim is >= 1 and <= 100_000_000L)
                            maxStackOut[id] = (int)lim;
                    }
                }
                var nameEntry = row.FindString("name") ?? row.FindString("Name") ?? row.FindString("title") ?? row.FindString("strName");
                if (nameEntry is not { ValueTypeLow: LuaTTStringMask }) continue;
                string? rawName = ReadLuaString(reader, nameEntry.ValueRaw);
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                map.TryAdd(id, rawName);
            }
        }
        return map;
    }

    static (byte MonoType, string TargetType, double Min, double Max, bool IntOnly) MapLuaScalar(uint tt) => tt switch
    {
        LuaTTNumFlt => (MonoTypeR8, "Float64", -1_000_000_000_000.0, 1_000_000_000_000.0, false),
        LuaTTNumInt => (MonoTypeI8, "Int64", -1_000_000_000_000.0, 1_000_000_000_000.0, true),
        LuaTTBoolean => (MonoTypeBoolean, "Bool", 0, 1, true),
        _ => (MonoTypeI8, "Int64", -1_000_000_000_000.0, 1_000_000_000_000.0, true)
    };

    static long ReadLuaInt(ulong raw, uint tt) =>
        tt == LuaTTNumInt ? (long)raw : (long)Math.Round(BitConverter.Int64BitsToDouble((long)raw));

    static int ScoreRootName(string name)
    {
        string low = name.ToLowerInvariant();
        if (low.Contains("audio", StringComparison.Ordinal) || low.Contains("sound", StringComparison.Ordinal)
            || low.Contains("ui", StringComparison.Ordinal) || low.Contains("camera", StringComparison.Ordinal)
            || low.Contains("network", StringComparison.Ordinal) || low.Contains("log", StringComparison.Ordinal)
            || low.Contains("weather", StringComparison.Ordinal) || low.Contains("tutorial", StringComparison.Ordinal)
            || low.Contains("guide", StringComparison.Ordinal) || low.Contains("redpoint", StringComparison.Ordinal)
            || low.Contains("rumor", StringComparison.Ordinal) || low.Contains("input", StringComparison.Ordinal)
            || low.Contains("time", StringComparison.Ordinal) && !low.Contains("cd", StringComparison.Ordinal)
            || low.Contains("steam", StringComparison.Ordinal) || low.Contains("talk", StringComparison.Ordinal))
            return 0;

        int score = 0;
        if (low.Contains("player", StringComparison.Ordinal) || low.Contains("role", StringComparison.Ordinal)
            || low.Contains("hero", StringComparison.Ordinal) || low.Contains("gamecache", StringComparison.Ordinal))
            score += 40;
        if (low.Contains("ecs", StringComparison.Ordinal) || low.Contains("attr", StringComparison.Ordinal)
            || low.Contains("bag", StringComparison.Ordinal) || low.Contains("inv", StringComparison.Ordinal)
            || low.Contains("res", StringComparison.Ordinal) || low.Contains("stat", StringComparison.Ordinal))
            score += 30;
        if (score == 0 && StateRootKeywords.Any(k => low.Contains(k, StringComparison.Ordinal)))
            score = 15;
        return score;
    }

    static int ScoreChildBranch(string key, string parentPath, int depth)
    {
        string low = key.ToLowerInvariant();
        if (low is "parent" or "_parent" or "super" or "class" or "__index" or "__newindex" or "metatable" or "__metatable")
            return -1;
        if (low.Contains("audio", StringComparison.Ordinal) || low.Contains("sound", StringComparison.Ordinal)
            || low.Contains("fog", StringComparison.Ordinal) || low.Contains("animation", StringComparison.Ordinal)
            || low.Contains("weather", StringComparison.Ordinal) || low.Contains("guide", StringComparison.Ordinal)
            || low.Contains("achievement", StringComparison.Ordinal) || low.Contains("story", StringComparison.Ordinal)
            || low.Contains("mappos", StringComparison.Ordinal) || low.Contains("npc", StringComparison.Ordinal)
            || low.Contains("monster", StringComparison.Ordinal) || low.Contains("trigger", StringComparison.Ordinal)
            || low.Contains("formula", StringComparison.Ordinal) || low.Contains("revivepoint", StringComparison.Ordinal))
            return -1;
        if (low is "selfdata" or "attrnumerics" or "playerdatacomps" or "playerdatacomp" or "attributecomp"
            or "playerendurancevaluecomp" or "rolecache" or "restypecache" or "bagcache" or "playerdatasystem"
            or "_comps" or "_children" or "children" or "components" or "entities" or "data" or "player" or "stats" or "attributes" or "inventory" or "items")
            return 100;
        if (low.EndsWith("_pctadd", StringComparison.Ordinal) || low.StartsWith("enhance_", StringComparison.Ordinal))
            return 2;
        if (ScoreGameplayAttributeName(key, parentPath) >= 75)
            return 95;
        if (low.Contains("player", StringComparison.Ordinal) || low.Contains("role", StringComparison.Ordinal)
            || low.Contains("attr", StringComparison.Ordinal) || low.Contains("stat", StringComparison.Ordinal)
            || low.Contains("bag", StringComparison.Ordinal) || low.Contains("res", StringComparison.Ordinal)
            || low.Contains("soul", StringComparison.Ordinal) || low.Contains("endurance", StringComparison.Ordinal))
            return 70;
        if (IsNumericOrBracketed(key))
            return depth <= 3 ? 60 : 10;
        return depth <= 2 ? 25 : 5;
    }

    static bool IsCacheSnapshotPath(string pathLow) =>
        (pathLow.Contains("cache", StringComparison.Ordinal)
            || pathLow.Contains("savedata", StringComparison.Ordinal)
            || pathLow.Contains("archivedata", StringComparison.Ordinal))
        && !pathLow.Contains("restype", StringComparison.Ordinal)
        && !pathLow.Contains("currency", StringComparison.Ordinal)
        && !pathLow.Contains("money", StringComparison.Ordinal)
        && !pathLow.Contains("bag", StringComparison.Ordinal)
        && !pathLow.Contains("inv", StringComparison.Ordinal);

    static bool IsLiveEntityComponentPath(string pathLow) =>
        pathLow.Contains("attrnumeric", StringComparison.Ordinal)
        || pathLow.Contains("attributecomp", StringComparison.Ordinal)
        || pathLow.Contains("attrcomp", StringComparison.Ordinal)
        || pathLow.Contains("statscomp", StringComparison.Ordinal)
        || pathLow.Contains("_children", StringComparison.Ordinal)
        || pathLow.Contains("combatentity", StringComparison.Ordinal)
        || pathLow.Contains("playermgr", StringComparison.Ordinal);

    static bool IsCombatVitalOrStat(string low) =>
        low is "hp" or "currplayerhp" or "curhp" or "health" or "maxhp" or "maxhealth"
            or "mp" or "currplayermp" or "curmp" or "mana" or "maxmp" or "maxmana"
            or "atk" or "attack" or "spell" or "matk" or "patk" or "damage"
            or "pdef" or "mdef" or "def" or "defense" or "armor"
            or "cri" or "crit" or "hit" or "eva" or "dodge"
            or "stamina" or "endurance" or "endurancevalue" or "maxendurancevalue" or "energy" or "sp"
            or "maxmovespeed" or "movespeed" or "speed" or "r_spd" or "h_spd" or "s_spd"
            or "soul" or "maxsoul";

    static int ScoreGameplayAttributeName(string fieldName, string path)
    {
        string low = fieldName.ToLowerInvariant();
        string pathLow = path.ToLowerInvariant();
        // Demote attributes belonging to individual warehouse/equip/bag items, gems, NPCs, or pets so
        // the player's own live attributes always stay at the very top of Quick Panel.
        if (pathLow.Contains("warehouse", StringComparison.Ordinal) || pathLow.Contains("equipcache", StringComparison.Ordinal)
            || pathLow.Contains("bagcache", StringComparison.Ordinal) || pathLow.Contains("growup", StringComparison.Ordinal)
            || pathLow.Contains("gem", StringComparison.Ordinal) || pathLow.Contains("talisman", StringComparison.Ordinal)
            || pathLow.Contains("petcache", StringComparison.Ordinal) || pathLow.Contains("npccache", StringComparison.Ordinal))
            return 25;
        bool isPlayerScope = pathLow.Contains("player", StringComparison.Ordinal)
            || pathLow.Contains("role", StringComparison.Ordinal)
            || pathLow.Contains("self", StringComparison.Ordinal)
            || pathLow.Contains("hero", StringComparison.Ordinal)
            || pathLow.Contains("attr", StringComparison.Ordinal)
            || pathLow.Contains("res", StringComparison.Ordinal);
        bool isLiveEntity = IsLiveEntityComponentPath(pathLow);
        bool isCacheCombatCopy = !isLiveEntity && IsCacheSnapshotPath(pathLow) && IsCombatVitalOrStat(low);
        int bonus = (isPlayerScope ? 15 : 0) + (isLiveEntity ? 14 : 0) - (isCacheCombatCopy ? 32 : 0);

        if (low is "hp" or "currplayerhp" or "curhp" or "health" or "maxhp" or "maxhealth"
            or "mp" or "currplayermp" or "curmp" or "mana" or "maxmp" or "maxmana"
            or "stamina" or "endurance" or "endurancevalue" or "maxendurancevalue" or "energy" or "sp")
            return Math.Clamp(95 + bonus, 45, 115);
        if (low is "exp" or "playerexp" or "oldexp" or "xp" or "lv" or "level" or "playerlv" or "oldlevel"
            or "gold" or "money" or "coin" or "coins" or "silver" or "cash" or "currency"
            or "skillpoint" or "skillpoints" or "attrpoint" or "statpoints" or "soul" or "maxsoul")
            return Math.Clamp(90 + bonus, 45, 115);
        if (low is "atk" or "attack" or "spell" or "matk" or "patk" or "damage" or "pdef" or "mdef" or "def" or "defense" or "armor"
            or "str" or "dex" or "int" or "con" or "vit" or "agi" or "luk" or "fate" or "cri" or "crit" or "hit" or "eva" or "dodge"
            or "maxmovespeed" or "movespeed" or "speed" or "addspeed" or "r_spd" or "h_spd" or "s_spd"
            or "hp_res" or "mp_res" or "cri_atk" or "skillcd" or "justiceandevil" or "sanity" or "mood" or "difficult")
            return Math.Clamp(80 + bonus, 45, 115);
        if (low.EndsWith("_pctadd", StringComparison.Ordinal) || low.StartsWith("enhance_", StringComparison.Ordinal))
            return 30;
        if (low.Contains("hp", StringComparison.Ordinal) || low.Contains("mp", StringComparison.Ordinal)
            || low.Contains("health", StringComparison.Ordinal) || low.Contains("mana", StringComparison.Ordinal)
            || low.Contains("exp", StringComparison.Ordinal) || low.Contains("atk", StringComparison.Ordinal)
            || low.Contains("def", StringComparison.Ordinal) || low.Contains("speed", StringComparison.Ordinal)
            || low.Contains("gold", StringComparison.Ordinal) || low.Contains("money", StringComparison.Ordinal)
            || low.Contains("stamina", StringComparison.Ordinal) || low.Contains("endurance", StringComparison.Ordinal)
            || low.Contains("soul", StringComparison.Ordinal) || low.Contains("point", StringComparison.Ordinal)
            || low.Contains("crit", StringComparison.Ordinal) || low.Contains("damage", StringComparison.Ordinal)
            || low.Contains("cd", StringComparison.Ordinal))
            return Math.Clamp(60 + bonus, 35, 110);

        return isPlayerScope ? 42 : 20;
    }

    static bool IsInterestingLuaBool(string low) =>
        low.Contains("god", StringComparison.Ordinal) || low.Contains("invinc", StringComparison.Ordinal)
        || low.Contains("cheat", StringComparison.Ordinal) || low.Contains("infinite", StringComparison.Ordinal)
        || low.Contains("unlock", StringComparison.Ordinal) || low.Contains("auto", StringComparison.Ordinal);

    static bool IsStaticConfigTableName(string name)
    {
        if (name.EndsWith("Cfg", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Config", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("sheet_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Dict.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("GameCfg.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Config.", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    static bool IsNoiseAttrName(string name)
    {
        string low = name.ToLowerInvariant();
        return low.Contains("path", StringComparison.Ordinal) || low.Contains("icon", StringComparison.Ordinal)
            || low.Contains("guid", StringComparison.Ordinal) || low.Contains("uid", StringComparison.Ordinal)
            || low.Contains("timestamp", StringComparison.Ordinal) || low.Contains("pos", StringComparison.Ordinal)
            || low.Contains("rot", StringComparison.Ordinal) || low.Contains("color", StringComparison.Ordinal);
    }

    static bool ContainsAnyKeyword(string text, string[] keywords)
    {
        foreach (string k in keywords)
        {
            if (text.Contains(k, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static string ShortModuleName(string mod)
    {
        int dot = mod.LastIndexOf('.');
        return dot >= 0 && dot + 1 < mod.Length ? mod[(dot + 1)..] : mod;
    }

    static string LastSegment(string path)
    {
        int dot = path.LastIndexOf('.');
        return dot >= 0 && dot + 1 < path.Length ? path[(dot + 1)..] : path;
    }

    static string SecondLastSegment(string path, string fallback)
    {
        int last = path.LastIndexOf('.');
        if (last <= 0) return fallback;
        int prev = path.LastIndexOf('.', last - 1);
        return prev >= 0 ? path[(prev + 1)..last] : path[..last];
    }

    static string SanitizePath(string path) =>
        path.Replace(".upval.", ".", StringComparison.Ordinal)
            .Replace("._comps.", ".", StringComparison.Ordinal)
            .Replace("._children", ".live", StringComparison.Ordinal);

    static bool IsNumericOnly(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (char c in s)
        {
            if (c is < '0' or > '9') return false;
        }
        return true;
    }

    static bool IsNumericOrBracketed(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        if (s.Length >= 3 && s[0] == '[' && s[^1] == ']')
            return IsNumericOnly(s[1..^1]);
        return IsNumericOnly(s);
    }

    static LuaTableEntry? FindAnyEntry(LuaTableView tbl, string[] names)
    {
        foreach (string n in names)
        {
            if (tbl.FindString(n) is { } e)
                return e;
        }
        return null;
    }

    #region Low-Level Lua 5.3 Table & String Readers

    sealed record LuaTableEntry(
        string? StringKey,
        string DisplayKey,
        bool IsArraySlot,
        ulong KeyRaw,
        uint KeyTypeTag,
        ulong ValueRaw,
        uint ValueTypeTag,
        ulong ValueAddress)
    {
        public byte ValueTypeLow => (byte)(ValueTypeTag & 0x0F);
    }

    sealed class LuaTableView(
        ulong tableAddress,
        byte lSizeNode,
        uint sizeArray,
        ulong arrayPtr,
        ulong nodePtr,
        List<LuaTableEntry> entries)
    {
        public ulong TableAddress { get; } = tableAddress;
        public byte LSizeNode { get; } = lSizeNode;
        public uint SizeArray { get; } = sizeArray;
        public ulong ArrayPtr { get; } = arrayPtr;
        public ulong NodePtr { get; } = nodePtr;
        public List<LuaTableEntry> Entries { get; } = entries;

        public LuaTableEntry? FindString(string key)
        {
            foreach (var e in Entries)
            {
                if (e.StringKey != null && string.Equals(e.StringKey, key, StringComparison.Ordinal))
                    return e;
            }
            return null;
        }
    }

    static string? ReadLuaString(BoundedReader reader, ulong addr)
    {
        if (!BoundedReader.Pointer(addr)) return null;
        byte[]? hdr = reader.Raw(addr, TStringCharsOffset);
        if (hdr == null) return null;
        byte tt = (byte)(hdr[8] & 0x3F);
        int len;
        if (tt == LuaTTShortStr)
            len = hdr[11];
        else if (tt == LuaTTLongStr)
        {
            ulong rawLen = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(16, 8));
            if (rawLen > 256) return null;
            len = (int)rawLen;
        }
        else
            return null;

        if (len <= 0) return "";
        byte[]? bytes = reader.Raw(addr + TStringCharsOffset, len);
        return bytes != null ? Encoding.UTF8.GetString(bytes) : null;
    }

    static LuaTableView? ReadTable(BoundedReader reader, ulong tableAddr, int maxArray = 64, int maxNodes = 512)
    {
        if (!BoundedReader.Pointer(tableAddr)) return null;
        byte[]? hdr = reader.Raw(tableAddr, TableHeaderSize);
        if (hdr == null || (hdr[8] & 0x0F) != LuaTTTable)
            return null;

        byte lSizeNode = hdr[11];
        uint sizeArray = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(12, 4));
        ulong arrayPtr = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(TableArrayPtrOffset, 8));
        ulong nodePtr = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(TableNodePtrOffset, 8));

        var entries = new List<LuaTableEntry>();

        if (sizeArray > 0 && sizeArray <= 65536 && BoundedReader.Pointer(arrayPtr))
        {
            int count = (int)Math.Min(sizeArray, (uint)maxArray);
            byte[]? abuf = reader.Raw(arrayPtr, count * ArraySlotStride);
            if (abuf != null)
            {
                for (int i = 0; i < count; i++)
                {
                    int off = i * ArraySlotStride;
                    ulong val = BinaryPrimitives.ReadUInt64LittleEndian(abuf.AsSpan(off, 8));
                    uint vtt = BinaryPrimitives.ReadUInt32LittleEndian(abuf.AsSpan(off + 8, 4));
                    if (vtt == 0) continue;
                    string idxKey = (i + 1).ToString(CultureInfo.InvariantCulture);
                    entries.Add(new LuaTableEntry(null, idxKey, true, (ulong)(i + 1), LuaTTNumInt, val, vtt, arrayPtr + (ulong)off));
                }
            }
        }

        if (lSizeNode <= 14 && BoundedReader.Pointer(nodePtr))
        {
            int nSize = 1 << lSizeNode;
            int readNodes = Math.Min(nSize, maxNodes);
            if (readNodes > 0)
            {
                byte[]? nbuf = reader.Raw(nodePtr, readNodes * NodeSlotStride);
                if (nbuf != null)
                {
                    for (int i = 0; i < readNodes; i++)
                    {
                        int off = i * NodeSlotStride;
                        ulong val = BinaryPrimitives.ReadUInt64LittleEndian(nbuf.AsSpan(off, 8));
                        uint vtt = BinaryPrimitives.ReadUInt32LittleEndian(nbuf.AsSpan(off + 8, 4));
                        if (vtt == 0) continue;
                        ulong kval = BinaryPrimitives.ReadUInt64LittleEndian(nbuf.AsSpan(off + 16, 8));
                        uint ktt = BinaryPrimitives.ReadUInt32LittleEndian(nbuf.AsSpan(off + 24, 4));
                        byte kLow = (byte)(ktt & 0x0F);
                        if (kLow == LuaTTStringMask)
                        {
                            string? ks = ReadLuaString(reader, kval);
                            if (!string.IsNullOrEmpty(ks))
                                entries.Add(new LuaTableEntry(ks, ks, false, kval, ktt, val, vtt, nodePtr + (ulong)off));
                        }
                        else if (kLow == 0x03) // number key
                        {
                            string dk = ktt == LuaTTNumInt
                                ? ((long)kval).ToString(CultureInfo.InvariantCulture)
                                : BitConverter.Int64BitsToDouble((long)kval).ToString("G", CultureInfo.InvariantCulture);
                            entries.Add(new LuaTableEntry(null, dk, false, kval, ktt, val, vtt, nodePtr + (ulong)off));
                        }
                    }
                }
            }
        }

        return new LuaTableView(tableAddr, lSizeNode, sizeArray, arrayPtr, nodePtr, entries);
    }

    #endregion
}
