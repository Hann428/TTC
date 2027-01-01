// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe.LuaJit;

/// <summary>
/// Cross-game generic, zero-injection external runtime walker for LuaJIT 2.0/2.1 x64 processes
/// (including LÖVE2D games loading <c>love.dll</c> + <c>lua51.dll</c> and standalone <c>luajit.dll</c>/<c>lua51.dll</c>).
/// Supports BOTH non-GC64 (32-bit GCRef/MRef) AND GC64 (64-bit GCRef/MRef), string + integer Lua table keys,
/// deep save-slot/profile caches, automatic inventory-table routing, and GC-safe table/node/key/string guards.
/// </summary>
internal static class LuaJitRuntimeDiscovery
{
    internal const byte LjTString = 4;
    internal const byte LjTUpval = 5;
    internal const byte LjTThread = 6;
    internal const byte LjTFunc = 8;
    internal const byte LjTTable = 11;

    // Non-GC64 (32-bit upper tag inside 64-bit TValue)
    internal const uint Tag32Nil = 0xFFFFFFFFu;
    internal const uint Tag32False = 0xFFFFFFFEu;
    internal const uint Tag32True = 0xFFFFFFFDu;
    internal const uint Tag32Str = 0xFFFFFFFBu;
    internal const uint Tag32Func = 0xFFFFFFF7u;
    internal const uint Tag32Tab = 0xFFFFFFF4u;
    internal const uint Tag32Int = 0xFFFFFFF2u;
    internal const uint Tag32IsNum = 0xFFFEFFFFu;

    // GC64 (17-bit inverted type tag in bits 47..63 of 64-bit TValue)
    internal const ulong Tag64Shift = 47;
    internal const ulong Tag64Mask = 0x00007FFFFFFFFFFFUL;
    internal const uint Tag64Nil = 0x1FFFFu;
    internal const uint Tag64False = 0x1FFFEu;
    internal const uint Tag64True = 0x1FFFDu;
    internal const uint Tag64Str = 0x1FFFBu;
    internal const uint Tag64Func = 0x1FFF7u;
    internal const uint Tag64Tab = 0x1FFF4u;
    internal const uint Tag64Int = 0x1FFF2u;
    internal const uint Tag64IsNum = 0x1FFFEu;

    internal sealed record LuaJitVmLayout(
        string ModuleName,
        ulong ModuleAddress,
        bool IsGc64,
        ulong MainStateAddress,
        ulong GlobalStateAddress,
        ulong GlobalsTableAddress,
        int MainThreadRefOffset);

    internal sealed record LuaJitScalarSpec(
        string LogicalName,
        string LeafKey,
        string OwnerPath,
        ulong TableAddress,
        ulong NodeArrayAddress,
        uint HMask,
        ulong KeySlotAddress,
        ulong ExpectedKeyTValue,
        ulong KeyStringAddress,
        byte[] KeyUtf8Bytes,
        ulong ValueAddress,
        bool IsBoolean,
        int EvidenceRank,
        bool IsGc64,
        bool IsInventoryItem = false,
        bool IsNonZero = false);

    internal sealed record DiscoveryResult(
        LuaJitVmLayout? Vm,
        IReadOnlyList<LuaJitScalarSpec> Specs,
        IReadOnlyList<Godot4TrialTarget> Targets,
        string Summary,
        IReadOnlyList<LuaJitScalarSpec>? InventorySpecs = null,
        IReadOnlyList<Godot4TrialTarget>? InventoryTargets = null);

    static readonly HashSet<string> LuaStdlibGlobals = new(StringComparer.Ordinal)
    {
        "_G", "_VERSION", "package", "string", "table", "math", "io", "os", "debug",
        "bit", "jit", "ffi", "coroutine", "love", "arg", "utf8"
    };

    static readonly string[] NoiseTableSubstrings =
    [
        "view", "gui", "button", "font", "color", "sound", "music", "audio", "sfx", "bgm", "source_uses",
        "texture", "sprite", "atlas", "shader", "image", "quad", "anim", "animation",
        "render", "camera", "window", "locale", "i18n", "utf8", "tween", "log",
        "marketing", "achievement", "encyclopedia", "credits", "comics", "tutorial_text",
        "particle", "fx", "vfx", "shadow", "icon", "cursor", "tooltip", "input",
        "keyboard", "mouse", "joystick", "touch", "video", "filesystem", "network",
        "http", "analytics", "telemetry", "profile_ui", "notification", "alert",
        "seen", "next_item_args", "item_props", "unlock_data", "required_", "signal_handlers",
        "chained_scripts", "chained_templates", "nil_handler", "entity_db", "path_db",
        "grid_db", "kui_db", "font_db", "image_db", "shader_db", "animation_db", "write_queue", "cache_str",
        "_before_ov", "safe_frame", "visible_coords", "pending_removals"
    ];

    static readonly HashSet<string> NoiseScalarKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "dt", "ts", "to", "tick", "tick_ts", "tick_length", "last_wave_ts", "time", "elapsed", "timestamp",
        "ref_w", "ref_h", "ref_res", "screen_w", "screen_h", "width", "height", "w", "h", "sw", "sh",
        "x", "y", "z", "vx", "vy", "dx", "dy", "rx", "ry", "ox", "oy", "sx", "sy",
        "max_fps", "limit_fps", "fps", "dpi_scale", "screen_scale", "game_scale", "scale",
        "alpha", "opacity", "rotation", "angle", "zoom", "pan", "scroll", "margin", "padding",
        "index", "idx", "id", "uid", "guid", "hash", "seed", "version", "major", "minor", "patch",
        "seen_dirty", "step", "paused", "level_init_finished", "queued_item_first_draw",
        "scissor_enabled", "_common_notifications", "level_terrain_type", "entity_count", "entity_max",
        "level_idx", "level_mode", "level_difficulty", "difficulty", "icon_idx", "available_at_stage",
        "starting_level", "star_count_before", "show_stars_level", "new_level"
    };

    static readonly string[] HighPriorityGameplayTokens =
    [
        "gold", "coin", "money", "cash", "gem", "gems", "crystal", "diamond", "soul", "souls",
        "star", "stars", "credit", "currency", "resource", "wood", "stone", "food", "iron", "ore",
        "life", "lives", "health", "hp", "max_hp", "maxhp", "shield", "armor", "armour",
        "mana", "mp", "stamina", "energy", "ammo", "bullet", "clip", "magazine", "charge", "cooldown", "cd",
        "damage", "dmg", "attack", "atk", "power", "crit", "speed", "move_speed", "range",
        "score", "points", "xp", "exp", "level", "lvl", "wave", "round", "ante", "hand", "hands",
        "discard", "discards", "joker", "mult", "chips", "dollar", "dollars", "reward",
        "upgrade", "skill", "talent", "perk", "relic", "potion", "bomb", "item", "slot", "bag",
        "evo", "dna", "reiki", "endurance", "charm", "talisman", "herb", "scroll", "material", "elixir",
        "sanity", "hunger", "thirst", "oxygen", "morale",
        "god", "invincible", "infinite", "cheat", "free", "cost"
    ];

    internal static ModuleInfo? FindLuaJitModule(IMemorySource source)
    {
        ModuleInfo? luaMod = null;
        bool hasLove = false;
        foreach (var m in source.Modules)
        {
            if (m.Name.Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase)
                || m.Name.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase)
                || m.Name.StartsWith("mono-2.0", StringComparison.OrdinalIgnoreCase))
                return null;
            if (m.Name.Equals("love.dll", StringComparison.OrdinalIgnoreCase))
                hasLove = true;
            if (m.Name.Equals("lua51.dll", StringComparison.OrdinalIgnoreCase)
                || m.Name.Equals("luajit.dll", StringComparison.OrdinalIgnoreCase)
                || m.Name.Equals("lua51_64.dll", StringComparison.OrdinalIgnoreCase))
                luaMod = m;
        }
        if (luaMod != null) return luaMod;
        return hasLove ? source.Modules.FirstOrDefault(m => m.Name.Equals("love.dll", StringComparison.OrdinalIgnoreCase)) : null;
    }

    internal static bool DetectGc64Mode(BoundedReader reader, ModuleInfo luaMod)
    {
        var exports = Unity.UnityMonoRuntimeDiscovery.ReadPeExports(reader, luaMod);
        if (exports != null && exports.TryGetValue("lua_tonumber", out uint rva))
        {
            byte[]? code = reader.Raw(luaMod.Address + rva, 48);
            if (code != null)
            {
                for (int i = 0; i <= code.Length - 4; i++)
                {
                    if (code[i] == 0xFF && code[i + 1] == 0xFF && code[i + 2] == 0xFE && code[i + 3] == 0xFF)
                        return false;
                }
                for (int i = 0; i <= code.Length - 3; i++)
                {
                    if (code[i] == 0xC1 && (code[i + 1] & 0xF8) == 0xE8 && code[i + 2] == 0x2F)
                        return true;
                }
            }
        }
        return false;
    }

    internal static LuaJitVmLayout? TryLocateVm(IMemorySource source, BoundedReader reader, ModuleInfo luaMod)
    {
        bool preferGc64 = DetectGc64Mode(reader, luaMod);
        return preferGc64
            ? TryLocateVmGc64(source, reader, luaMod) ?? TryLocateVmNonGc64(source, reader, luaMod)
            : TryLocateVmNonGc64(source, reader, luaMod) ?? TryLocateVmGc64(source, reader, luaMod);
    }

    static IEnumerable<MemoryRegion> EnumerateCandidateRegions(IMemorySource source, bool low4GbOnly)
    {
        IEnumerable<MemoryRegion> raw = source is NativeMemorySource native
            ? native.PrivateWritableRegions(4 * 1048576)
            : source.Regions();
        foreach (var r in raw)
        {
            if (r.Length < 0x100 || r.Length > 64 * 1048576) continue;
            if (low4GbOnly && r.Address >= 0x100000000UL) continue;
            yield return r;
        }
    }

    static LuaJitVmLayout? TryLocateVmNonGc64(IMemorySource source, BoundedReader reader, ModuleInfo luaMod)
    {
        long budgetBytes = 256L * 1048576;
        long scanned = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        foreach (var reg in EnumerateCandidateRegions(source, low4GbOnly: true))
        {
            if (scanned >= budgetBytes || sw.ElapsedMilliseconds > 2500) break;
            int len = (int)Math.Min(reg.Length, budgetBytes - scanned);
            byte[] buf = new byte[len];
            if (!source.Read(reg.Address, buf, len)) continue;
            scanned += len;

            for (int off = 0; off <= len - 0x40; off += 8)
            {
                if (buf[off + 5] != LjTThread) continue;
                ulong L = reg.Address + (ulong)off;
                if (L >= 0x100000000UL) break;
                uint glref = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 8, 4));
                if (glref < L + 0x38 || glref > L + 0x100) continue;

                ulong lbase = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off + 0x10, 8));
                ulong ltop = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off + 0x18, 8));
                if (lbase < 0x10000UL || ltop < lbase || ltop >= 0x100000000UL) continue;
                ulong stackDiff = ltop - lbase;
                if (stackDiff > 0x100000UL || (stackDiff & 7UL) != 0) continue;

                uint env = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 0x2C, 4));
                if (env < 0x10000u) continue;
                byte[]? tabHdr = reader.Raw(env, 0x20);
                if (tabHdr == null || tabHdr[5] != LjTTable) continue;

                byte[]? gBytes = reader.Raw(glref, 0x120);
                if (gBytes == null) continue;
                int mainRefOff = FindU32Offset(gBytes, (uint)L);
                if (mainRefOff < 0) continue;

                return new LuaJitVmLayout(luaMod.Name, luaMod.Address, IsGc64: false, L, glref, env, mainRefOff);
            }
        }
        return null;
    }

    static LuaJitVmLayout? TryLocateVmGc64(IMemorySource source, BoundedReader reader, ModuleInfo luaMod)
    {
        long budgetBytes = 512L * 1048576;
        long scanned = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        foreach (var reg in EnumerateCandidateRegions(source, low4GbOnly: false))
        {
            if (scanned >= budgetBytes || sw.ElapsedMilliseconds > 2500) break;
            int len = (int)Math.Min(reg.Length, budgetBytes - scanned);
            byte[] buf = new byte[len];
            if (!source.Read(reg.Address, buf, len)) continue;
            scanned += len;

            for (int off = 0; off <= len - 0x60; off += 8)
            {
                if (buf[off + 9] != LjTThread) continue;
                ulong L = reg.Address + (ulong)off;
                ulong glref = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off + 0x10, 8));
                if (glref < L + 0x50 || glref > L + 0x160) continue;

                ulong lbase = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off + 0x20, 8));
                ulong ltop = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off + 0x28, 8));
                if (!BoundedReader.Pointer(lbase) || ltop < lbase || ltop - lbase > 0x100000UL || ((ltop - lbase) & 7UL) != 0)
                    continue;

                ulong env = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off + 0x48, 8));
                if (!BoundedReader.Pointer(env)) continue;
                byte[]? tabHdr = reader.Raw(env, 0x38);
                if (tabHdr == null || tabHdr[9] != LjTTable) continue;

                byte[]? gBytes = reader.Raw(glref, 0x180);
                if (gBytes == null) continue;
                int mainRefOff = FindU64Offset(gBytes, L);
                if (mainRefOff < 0) continue;

                return new LuaJitVmLayout(luaMod.Name, luaMod.Address, IsGc64: true, L, glref, env, mainRefOff);
            }
        }
        return null;
    }

    internal static bool IsVmAlive(BoundedReader reader, LuaJitVmLayout vm)
    {
        if (!vm.IsGc64)
        {
            byte[]? lHdr = reader.Raw(vm.MainStateAddress, 0x30);
            if (lHdr == null || lHdr[5] != LjTThread) return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(lHdr.AsSpan(8, 4)) != (uint)vm.GlobalStateAddress) return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(lHdr.AsSpan(0x2C, 4)) != (uint)vm.GlobalsTableAddress) return false;
            byte[]? mainRef = reader.Raw(vm.GlobalStateAddress + (uint)vm.MainThreadRefOffset, 4);
            return mainRef != null && BinaryPrimitives.ReadUInt32LittleEndian(mainRef) == (uint)vm.MainStateAddress;
        }
        else
        {
            byte[]? lHdr = reader.Raw(vm.MainStateAddress, 0x50);
            if (lHdr == null || lHdr[9] != LjTThread) return false;
            if (BinaryPrimitives.ReadUInt64LittleEndian(lHdr.AsSpan(0x10, 8)) != vm.GlobalStateAddress) return false;
            if (BinaryPrimitives.ReadUInt64LittleEndian(lHdr.AsSpan(0x48, 8)) != vm.GlobalsTableAddress) return false;
            byte[]? mainRef = reader.Raw(vm.GlobalStateAddress + (uint)vm.MainThreadRefOffset, 8);
            return mainRef != null && BinaryPrimitives.ReadUInt64LittleEndian(mainRef) == vm.MainStateAddress;
        }
    }

    internal static DiscoveryResult Discover(BoundedReader reader, LuaJitVmLayout vm, string identity, bool canEdit, int maxTargets = 256, string? targetValueHint = null)
    {
        if (!IsVmAlive(reader, vm))
            return new(vm, [], [], "LuaJIT 虚拟机主状态已失效，请重新识别。");

        var byValueAddr = new Dictionary<ulong, LuaJitScalarSpec>();
        var invByValueAddr = new Dictionary<ulong, LuaJitScalarSpec>();
        var visitedTables = new HashSet<ulong> { vm.GlobalsTableAddress };
        var visitedFuncs = new HashSet<ulong>();
        var queue = new PriorityQueue<(ulong TableAddr, string Path, int Depth, int RootBoost, bool DeepStatePath), int>();
        void EnqueueTable(ulong tAddr, string path, int depth, int boost, bool deepState)
        {
            if (visitedTables.Add(tAddr))
            {
                int prio = -(boost * 10 + (deepState ? 15 : 0) - depth * 2);
                queue.Enqueue((tAddr, path, depth, boost, deepState), prio);
            }
        }

        // 1. Seed priority BFS from _G tables, package.loaded gameplay modules, and Lua closure upvalues (LÖVE2D local state)
        var gEntries = ReadTableEntries(reader, vm.GlobalsTableAddress, vm.IsGc64, maxNodes: 2048);
        ulong packageLoadedTable = 0;
        ulong loveTable = 0;

        foreach (var e in gEntries)
        {
            if (e.Key == "package" && e.Kind == EntryKind.Table)
            {
                var pkgEntries = ReadTableEntries(reader, e.TablePtr, vm.IsGc64, maxNodes: 128);
                var loaded = pkgEntries.FirstOrDefault(x => x.Key == "loaded" && x.Kind == EntryKind.Table);
                if (loaded != null) packageLoadedTable = loaded.TablePtr;
                continue;
            }
            if (e.Key == "love" && e.Kind == EntryKind.Table)
            {
                loveTable = e.TablePtr;
                continue;
            }
            if (LuaStdlibGlobals.Contains(e.Key) || IsAllCapsConstant(e.Key))
                continue;
            if (e.Kind == EntryKind.Table)
            {
                if (IsNoiseTableName(e.Key)) continue;
                int boost = ScoreRootTableName(e.Key);
                if (boost < 0) continue;
                EnqueueTable(e.TablePtr, e.Key, 1, boost, IsDeepStateSegment(e.Key));
            }
            else if (e.Kind == EntryKind.Function)
            {
                HarvestClosureUpvalueTables(reader, e.TablePtr, e.Key, vm.IsGc64, visitedFuncs, EnqueueTable);
            }
            else if (e.Kind is EntryKind.Number or EntryKind.Bool)
            {
                ConsiderScalar(e, ownerPath: "_G", rootBoost: 0, vm.IsGc64, byValueAddr);
            }
        }

        if (loveTable != 0)
        {
            var loveEntries = ReadTableEntries(reader, loveTable, vm.IsGc64, maxNodes: 128);
            foreach (var le in loveEntries)
            {
                if (le.Kind == EntryKind.Function
                    && le.Key is ("update" or "draw" or "load" or "keypressed" or "mousepressed" or "fixedupdate" or "run"))
                {
                    HarvestClosureUpvalueTables(reader, le.TablePtr, "love_" + le.Key, vm.IsGc64, visitedFuncs, EnqueueTable);
                }
            }
        }

        if (packageLoadedTable != 0)
        {
            var loadedEntries = ReadTableEntries(reader, packageLoadedTable, vm.IsGc64, maxNodes: 512);
            foreach (var mod in loadedEntries)
            {
                if (IsNoiseModuleName(mod.Key)) continue;
                string cleanMod = CleanModulePath(mod.Key);
                if (mod.Kind == EntryKind.Function)
                {
                    HarvestClosureUpvalueTables(reader, mod.TablePtr, cleanMod, vm.IsGc64, visitedFuncs, EnqueueTable);
                    continue;
                }
                if (mod.Kind != EntryKind.Table) continue;
                int boost = ScoreModuleTableName(mod.Key);
                if (boost <= 0) continue;
                EnqueueTable(mod.TablePtr, cleanMod, 1, boost, IsDeepStateSegment(cleanMod));
            }
        }

        // 2. Priority-depth BFS across live gameplay & save-slot state tables (up to depth 7 on state/save trees!)
        int tablesWalked = 0;
        while (queue.Count > 0 && tablesWalked < 1200 && byValueAddr.Count < 1536)
        {
            var (tAddr, path, depth, boost, deepState) = queue.Dequeue();
            tablesWalked++;
            var entries = ReadTableEntries(reader, tAddr, vm.IsGc64, maxNodes: 512);

            // Detect pure string -> non-negative number inventory/bag/consumables tables -> route to Inventory tab!
            if (IsInventoryCountTablePath(path) && TryCollectLuaInventoryTable(entries, path, vm.IsGc64, invByValueAddr))
                continue;

            int maxDepthForBranch = deepState ? 7 : 4;
            foreach (var e in entries)
            {
                if (IsAllCapsConstant(e.Key)) continue;
                if (e.Kind is EntryKind.Number or EntryKind.Bool)
                {
                    ConsiderScalar(e, path, boost, vm.IsGc64, byValueAddr);
                }
                else if (e.Kind == EntryKind.Table && depth < maxDepthForBranch && !IsNoiseTableName(e.Key))
                {
                    if (IsStaticCatalogSubtableName(e.Key))
                        continue; // Skip static game_data / hero_data / tower_data / item_data catalogs!
                    bool nextDeep = deepState || IsDeepStateSegment(e.Key);
                    int childBoost = boost + ScoreChildTableName(e.Key);
                    string nextPath = e.IsNumericKey ? $"{path}{e.Key}" : $"{path}.{e.Key}";
                    EnqueueTable(e.TablePtr, nextPath, depth + 1, childBoost, nextDeep);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(targetValueHint))
        {
            var hintQueries = NamedValueLocate.Parse(targetValueHint);
            if (hintQueries.Count > 0)
            {
                var stemSets = hintQueries.Select(static q => NamedValueLocate.ExpandSemanticStems(q.Label)).ToArray();
                foreach (var kv in byValueAddr.ToArray())
                {
                    var s = kv.Value;
                    if (s.IsBoolean) continue;
                    byte[]? valRaw = reader.Raw(s.ValueAddress, 8);
                    if (valRaw == null || !TryDecodeNumber(valRaw, vm.IsGc64, out double liveVal, out _))
                        continue;

                    int bestBoost = 0;
                    for (int qi = 0; qi < hintQueries.Count; qi++)
                    {
                        var (matched, valScore, _) = NamedValueLocate.MatchValue(hintQueries[qi], liveVal);
                        if (!matched) continue;
                        bool nameHit = stemSets[qi].Count > 0
                            && stemSets[qi].Any(stem => stem.Length >= 2 && s.LogicalName.Contains(stem, StringComparison.OrdinalIgnoreCase));
                        if (valScore < 90 && !nameHit) continue;
                        bestBoost = Math.Max(bestBoost, nameHit ? 245 : 215);
                    }
                    if (bestBoost > s.EvidenceRank)
                        byValueAddr[kv.Key] = s with { EvidenceRank = bestBoost, IsNonZero = Math.Abs(liveVal) > 1e-9 };
                }
            }
        }

        var orderedSpecs = byValueAddr.Values
            .OrderByDescending(static s => s.EvidenceRank)
            .ThenByDescending(static s => s.IsNonZero ? 1 : 0)
            .ThenBy(static s => s.IsBoolean ? 1 : 0)
            .ThenBy(static s => s.LogicalName.Length)
            .ThenBy(static s => s.LogicalName, StringComparer.OrdinalIgnoreCase)
            .Take(maxTargets)
            .ToList();

        var targets = new List<Godot4TrialTarget>(orderedSpecs.Count);
        foreach (var spec in orderedSpecs)
        {
            if (ReadCurrent(reader, spec, identity, canEdit) is { } target)
                targets.Add(target);
        }

        var invSpecs = invByValueAddr.Values
            .OrderBy(static s => s.LeafKey, StringComparer.OrdinalIgnoreCase)
            .Take(128)
            .ToList();
        var invTargets = new List<Godot4TrialTarget>(invSpecs.Count);
        string invIdentity = $"{identity}:inventory";
        foreach (var ispec in invSpecs)
        {
            if (ReadCurrent(reader, ispec, invIdentity, canEdit) is { } it)
                invTargets.Add(it);
        }

        string modeTag = vm.IsGc64 ? "LuaJIT GC64" : "LuaJIT 2.x";
        string invNote = invTargets.Count > 0 ? $"与 {invTargets.Count} 项背包道具" : "";
        string summary = targets.Count > 0 || invTargets.Count > 0
            ? $"已通过 {modeTag} 外部探针发现 {targets.Count} 项活体脚本字段{invNote}（零注入，覆盖 _G、模块状态表与存档槽，全链键/表守卫）。"
            : $"已定位 {modeTag} 虚拟机（_G=0x{vm.GlobalsTableAddress:X}），当前尚未发现活跃玩法数值；进入关卡后可点「识别 / 重新识别」。";
        return new DiscoveryResult(vm, orderedSpecs, targets, summary, invSpecs, invTargets);
    }

    internal static Godot4TrialTarget? ReadCurrent(BoundedReader reader, LuaJitScalarSpec spec, string identity, bool canEdit)
    {
        var guards = new List<Godot4MemoryGuard>(5);

        // 1. Guard GCtab.gct == LJ_TTAB (1 byte — ignores `marked` GC sweep bits!)
        int gctOff = spec.IsGc64 ? 9 : 5;
        byte[]? gctByte = reader.Raw(spec.TableAddress + (uint)gctOff, 1);
        if (gctByte == null || gctByte[0] != LjTTable) return null;
        guards.Add(new Godot4MemoryGuard(spec.TableAddress + (uint)gctOff, gctByte));

        // 2. Guard GCtab.node & GCtab.hmask
        int nodeOff = spec.IsGc64 ? 40 : 20;
        int nodePtrWidth = spec.IsGc64 ? 8 : 4;
        int hmaskOff = spec.IsGc64 ? 52 : 28;
        byte[]? nodeRaw = reader.Raw(spec.TableAddress + (uint)nodeOff, nodePtrWidth);
        byte[]? hmaskRaw = reader.Raw(spec.TableAddress + (uint)hmaskOff, 4);
        if (nodeRaw == null || hmaskRaw == null) return null;
        ulong liveNode = spec.IsGc64
            ? BinaryPrimitives.ReadUInt64LittleEndian(nodeRaw)
            : BinaryPrimitives.ReadUInt32LittleEndian(nodeRaw);
        uint liveHmask = BinaryPrimitives.ReadUInt32LittleEndian(hmaskRaw);
        if (liveNode != spec.NodeArrayAddress || liveHmask != spec.HMask) return null;
        guards.Add(new Godot4MemoryGuard(spec.TableAddress + (uint)nodeOff, nodeRaw));
        guards.Add(new Godot4MemoryGuard(spec.TableAddress + (uint)hmaskOff, hmaskRaw));

        // 3. Guard Node.key TValue (exact GCstr* + LJ_TSTR tag, OR exact numeric double key!)
        byte[]? keyTvRaw = reader.Raw(spec.KeySlotAddress, 8);
        if (keyTvRaw == null || BinaryPrimitives.ReadUInt64LittleEndian(keyTvRaw) != spec.ExpectedKeyTValue)
            return null;
        guards.Add(new Godot4MemoryGuard(spec.KeySlotAddress, keyTvRaw));

        // 4. Guard GCstr payload bytes (when string key)
        if (spec.KeyStringAddress != 0 && spec.KeyUtf8Bytes.Length > 0)
        {
            int strDataOff = spec.IsGc64 ? 24 : 16;
            byte[]? keyStrRaw = reader.Raw(spec.KeyStringAddress + (uint)strDataOff, spec.KeyUtf8Bytes.Length);
            if (keyStrRaw == null || !keyStrRaw.AsSpan().SequenceEqual(spec.KeyUtf8Bytes))
                return null;
            guards.Add(new Godot4MemoryGuard(spec.KeyStringAddress + (uint)strDataOff, keyStrRaw));
        }

        // 5. Read live TValue (8 bytes)
        byte[]? valRaw = reader.Raw(spec.ValueAddress, 8);
        if (valRaw == null) return null;

        string targetType;
        string formatted;
        double min, max;
        bool intOnly;
        bool writable;
        byte[] storageBytes = valRaw;
        ulong inlineGuardAddr = 0;
        byte[]? inlineGuardBytes = null;
        byte[]? customBoolTrue = null;
        byte[]? customBoolFalse = null;
        if (spec.IsBoolean)
        {
            if (!TryDecodeBool(valRaw, spec.IsGc64, out bool bv))
                return null;
            targetType = "Bool";
            formatted = bv ? "true" : "false";
            min = 0; max = 1; intOnly = true;
            writable = canEdit;
            if (!spec.IsGc64)
            {
                customBoolTrue = valRaw.ToArray();
                customBoolFalse = valRaw.ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(customBoolTrue.AsSpan(4, 4), Tag32True);
                BinaryPrimitives.WriteUInt32LittleEndian(customBoolFalse.AsSpan(4, 4), Tag32False);
            }
            else
            {
                customBoolTrue = BitConverter.GetBytes((ulong)Tag64True << (int)Tag64Shift);
                customBoolFalse = BitConverter.GetBytes((ulong)Tag64False << (int)Tag64Shift);
            }
        }
        else
        {
            if (!TryDecodeNumber(valRaw, spec.IsGc64, out double dv, out bool isDualNumInt))
                return null;
            if (isDualNumInt)
            {
                targetType = "Int32";
                formatted = FormatLuaNumber(dv);
                min = spec.IsInventoryItem ? 0d : int.MinValue;
                max = int.MaxValue;
                intOnly = true;
                writable = canEdit;
                storageBytes = valRaw[..4];
                inlineGuardAddr = spec.ValueAddress + 4;
                inlineGuardBytes = valRaw[4..8];
            }
            else
            {
                targetType = "Float64";
                formatted = FormatLuaNumber(dv);
                min = spec.IsInventoryItem ? 0d : -1_000_000_000_000d;
                max = 1_000_000_000_000d;
                intOnly = false;
                writable = canEdit;
            }
        }

        int scaledRank = Math.Clamp(spec.EvidenceRank, 1, 12);
        string group = spec.IsInventoryItem ? "背包道具"
            : scaledRank >= 10 && !spec.IsBoolean ? "核心状态"
            : scaledRank >= 8 ? "主要" : "LuaJIT 状态";
        string ownerToken = new string(spec.OwnerPath.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).Take(48).ToArray());
        var structure = ownerToken.Length > 0 ? new AttributeStructure(ownerToken, "player_core", "runtime", false, false) : null;
        string cleanLabel = BuildFriendlyLabel(spec);

        var attr = new EngineAttribute(
            spec.LogicalName,
            formatted,
            targetType,
            Label: cleanLabel,
            Note: spec.IsInventoryItem
                ? $"LuaJIT 背包道具（{spec.OwnerPath}.{spec.LeafKey} · 零注入表/键守卫）"
                : $"LuaJIT 活体表字段（{spec.OwnerPath}.{spec.LeafKey} · 零注入表/键守卫）",
            CanTrialWrite: writable,
            SourceName: $"{spec.OwnerPath}.{spec.LeafKey}",
            Group: group,
            ReferenceObjectId: FormattableString.Invariant($"0x{spec.TableAddress:X}"),
            EditScope: spec.IsInventoryItem ? "背包道具" : (writable ? "源头属性" : ""),
            EvidenceRank: scaledRank,
            WriteUnavailableReason: "",
            CanLock: writable)
        {
            Structure = structure,
            ShowInQuickPanel = !spec.IsInventoryItem && writable && scaledRank >= 8,
            LiveLockTarget = writable
        };

        string fp = FormattableString.Invariant($"luajit:{spec.TableAddress:X}:{spec.ValueAddress:X}:{targetType}");
        var storage = new Godot4Storage(spec.ValueAddress, storageBytes, attr,
            GuardAddress: inlineGuardAddr, GuardBytes: inlineGuardBytes, ContextGuards: guards)
        {
            CustomBoolTrueBytes = customBoolTrue,
            CustomBoolFalseBytes = customBoolFalse
        };
        var trial = new Godot4TrialTarget(identity, fp, storage, min, max, intOnly);
        return trial with
        {
            Storage = storage with
            {
                Field = attr with { StorageBinding = writable ? Godot4Trial.StorageBinding(trial) : null }
            }
        };
    }

    static string BuildFriendlyLabel(LuaJitScalarSpec spec)
    {
        if (spec.IsInventoryItem) return spec.LeafKey;
        // Include parent entity tag for hero XP / hero skills / stage stars so users distinguish `hero_vesper.xp` vs `hero_raelyn.xp`
        string ownerLow = spec.OwnerPath.ToLowerInvariant();
        if (spec.LeafKey.Equals("xp", StringComparison.OrdinalIgnoreCase)
            || spec.LeafKey.Equals("stars", StringComparison.OrdinalIgnoreCase)
            || ownerLow.EndsWith(".skills", StringComparison.Ordinal))
        {
            int lastDot = spec.OwnerPath.LastIndexOf('.');
            string parentSeg = lastDot >= 0 ? spec.OwnerPath[(lastDot + 1)..] : spec.OwnerPath;
            if (parentSeg.Equals("skills", StringComparison.OrdinalIgnoreCase) && lastDot > 0)
            {
                int prevDot = spec.OwnerPath.LastIndexOf('.', lastDot - 1);
                string heroSeg = prevDot >= 0 ? spec.OwnerPath[(prevDot + 1)..lastDot] : spec.OwnerPath[..lastDot];
                return $"{heroSeg}.{spec.LeafKey}";
            }
            if (!string.IsNullOrWhiteSpace(parentSeg))
                return $"{parentSeg}.{spec.LeafKey}";
        }
        return spec.LeafKey;
    }

    enum EntryKind { Other, Number, Bool, Table, Function }

    sealed record TableEntry(
        string Key,
        bool IsNumericKey,
        byte[] KeyUtf8,
        ulong KeyStringAddr,
        ulong KeySlotAddr,
        ulong KeyTValue,
        ulong TableAddr,
        ulong NodeArrayAddr,
        uint HMask,
        ulong ValueAddr,
        EntryKind Kind,
        double NumValue,
        bool BoolValue,
        ulong TablePtr);

    static List<TableEntry> ReadTableEntries(BoundedReader reader, ulong tableAddr, bool isGc64, int maxNodes)
    {
        var list = new List<TableEntry>();
        int hdrSize = isGc64 ? 56 : 32;
        byte[]? hdr = reader.Raw(tableAddr, hdrSize);
        if (hdr == null) return list;

        int gctOff = isGc64 ? 9 : 5;
        if (hdr[gctOff] != LjTTable) return list;

        ulong arrayPtr = isGc64
            ? BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(24, 8))
            : BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(12, 4));
        ulong nodePtr = isGc64
            ? BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(40, 8))
            : BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(20, 4));
        uint asize = isGc64
            ? BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(48, 4))
            : BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(24, 4));
        uint hmask = isGc64
            ? BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(52, 4))
            : BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(28, 4));

        // Traverse array-part child tables (1..64, e.g. levels[1], players[1], slots[1]) so LuaJIT games storing indexed tables in GCtab.array work seamlessly
        if (arrayPtr >= 0x10000UL && (!isGc64 || BoundedReader.Pointer(arrayPtr)) && asize > 1 && asize <= 128)
        {
            int arrCount = (int)Math.Min(asize, 65u);
            byte[]? arrRaw = reader.Raw(arrayPtr, arrCount * 8);
            if (arrRaw != null)
            {
                for (int i = 1; i < arrCount; i++)
                {
                    ulong valTv = BinaryPrimitives.ReadUInt64LittleEndian(arrRaw.AsSpan(i * 8, 8));
                    if (TryExtractTablePtr(valTv, isGc64, out ulong childTab))
                    {
                        string kStr = FormattableString.Invariant($"[{i}]");
                        list.Add(new TableEntry(kStr, true, [], 0, 0, 0, tableAddr, nodePtr, hmask, arrayPtr + (ulong)(i * 8),
                            EntryKind.Table, 0, false, childTab));
                    }
                }
            }
        }

        if (nodePtr < 0x10000UL || hmask == 0 || hmask > 65535u)
            return list;
        if (isGc64 && !BoundedReader.Pointer(nodePtr))
            return list;

        int count = (int)Math.Min(hmask + 1u, (uint)maxNodes);
        const int nodeStride = 24;
        byte[]? raw = reader.Raw(nodePtr, count * nodeStride);
        if (raw == null) return list;

        for (int i = 0; i < count; i++)
        {
            int vo = i * nodeStride;
            ulong valTv = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(vo, 8));
            ulong keyTv = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(vo + 8, 8));

            string keyStr;
            byte[] keyUtf8 = [];
            ulong strPtr = 0;
            bool isNumKey = false;
            if (TryExtractStringPtr(keyTv, isGc64, out strPtr))
            {
                if (!TryReadGcStr(reader, strPtr, isGc64, out keyStr, out keyUtf8)) continue;
            }
            else if (TryDecodeNumber(raw.AsSpan(vo + 8, 8), isGc64, out double numKey)
                && numKey >= 1.0 && numKey <= 64.0 && Math.Abs(numKey - Math.Round(numKey)) < 1e-9)
            {
                isNumKey = true;
                keyStr = FormattableString.Invariant($"[{(int)Math.Round(numKey)}]");
            }
            else
            {
                continue;
            }

            ulong valAddr = nodePtr + (ulong)vo;
            ulong keySlotAddr = valAddr + 8;

            if (TryDecodeNumber(raw.AsSpan(vo, 8), isGc64, out double dv))
            {
                // Skip raw numeric-key scalar entries (like levels[1][1] = 3 difficulty shadow) unless string-keyed
                if (isNumKey) continue;
                list.Add(new TableEntry(keyStr, false, keyUtf8, strPtr, keySlotAddr, keyTv, tableAddr, nodePtr, hmask, valAddr,
                    EntryKind.Number, dv, false, 0));
            }
            else if (!isNumKey && TryDecodeBool(raw.AsSpan(vo, 8), isGc64, out bool bv))
            {
                list.Add(new TableEntry(keyStr, false, keyUtf8, strPtr, keySlotAddr, keyTv, tableAddr, nodePtr, hmask, valAddr,
                    EntryKind.Bool, 0, bv, 0));
            }
            else if (TryExtractTablePtr(valTv, isGc64, out ulong childTab))
            {
                list.Add(new TableEntry(keyStr, isNumKey, keyUtf8, strPtr, keySlotAddr, keyTv, tableAddr, nodePtr, hmask, valAddr,
                    EntryKind.Table, 0, false, childTab));
            }
            else if (!isNumKey && TryExtractFuncPtr(valTv, isGc64, out ulong childFunc))
            {
                list.Add(new TableEntry(keyStr, false, keyUtf8, strPtr, keySlotAddr, keyTv, tableAddr, nodePtr, hmask, valAddr,
                    EntryKind.Function, 0, false, childFunc));
            }
        }
        return list;
    }

    internal static bool IsInventoryCountTablePath(string path)
    {
        string low = path.ToLowerInvariant();
        if (low.Contains("cost", StringComparison.Ordinal) || low.Contains("price", StringComparison.Ordinal)
            || low.Contains("settings", StringComparison.Ordinal) || low.Contains("order", StringComparison.Ordinal)
            || low.Contains("item_data", StringComparison.Ordinal) || low.Contains("hero_data", StringComparison.Ordinal)
            || low.Contains("tower_data", StringComparison.Ordinal))
            return false;
        return low.EndsWith(".items.status", StringComparison.Ordinal)
            || low.EndsWith(".items", StringComparison.Ordinal)
            || low.EndsWith(".bag", StringComparison.Ordinal)
            || low.EndsWith(".inventory", StringComparison.Ordinal)
            || low.EndsWith(".consumables", StringComparison.Ordinal)
            || low.EndsWith(".backpack", StringComparison.Ordinal)
            || low.EndsWith(".potions", StringComparison.Ordinal)
            || low.EndsWith(".materials", StringComparison.Ordinal)
            || low.EndsWith(".resources", StringComparison.Ordinal)
            || low.EndsWith(".relics", StringComparison.Ordinal)
            || low.EndsWith(".cards", StringComparison.Ordinal)
            || low.EndsWith(".herbs", StringComparison.Ordinal)
            || low.EndsWith(".scrolls", StringComparison.Ordinal)
            || low.EndsWith(".ammo", StringComparison.Ordinal)
            || low.EndsWith(".charms", StringComparison.Ordinal)
            || low.EndsWith(".talismans", StringComparison.Ordinal)
            || low.EndsWith(".stash", StringComparison.Ordinal)
            || low.EndsWith(".pouch", StringComparison.Ordinal)
            || low.EndsWith(".warehouse", StringComparison.Ordinal);
    }

    static bool TryCollectLuaInventoryTable(
        List<TableEntry> entries,
        string ownerPath,
        bool isGc64,
        Dictionary<ulong, LuaJitScalarSpec> invMap)
    {
        if (entries.Count < 2 || entries.Count > 128) return false;
        int numCount = 0;
        foreach (var e in entries)
        {
            if (e.Kind != EntryKind.Number || e.IsNumericKey) continue;
            if (e.NumValue >= 0 && e.NumValue <= 999999 && Math.Abs(e.NumValue - Math.Round(e.NumValue)) < 1e-9)
                numCount++;
        }
        if (numCount < 2 || numCount * 2 < entries.Count) return false;

        foreach (var e in entries)
        {
            if (e.Kind != EntryKind.Number || e.IsNumericKey || IsAllCapsConstant(e.Key)) continue;
            if (e.NumValue < 0 || e.NumValue > 999999) continue;
            string logical = $"luajit.inv.{ownerPath}.{e.Key}";
            invMap[e.ValueAddr] = new LuaJitScalarSpec(
                logical, e.Key, ownerPath,
                e.TableAddr, e.NodeArrayAddr, e.HMask,
                e.KeySlotAddr, e.KeyTValue, e.KeyStringAddr, e.KeyUtf8,
                e.ValueAddr, IsBoolean: false, EvidenceRank: 11, isGc64, IsInventoryItem: true);
        }
        return true;
    }

    static bool TryExtractStringPtr(ulong keyTv, bool isGc64, out ulong ptr)
    {
        ptr = 0;
        if (!isGc64)
        {
            uint hi = (uint)(keyTv >> 32);
            if (hi != Tag32Str) return false;
            ptr = (uint)keyTv;
            return ptr >= 0x10000UL;
        }
        uint tag = (uint)(keyTv >> (int)Tag64Shift);
        if (tag != Tag64Str) return false;
        ptr = keyTv & Tag64Mask;
        return BoundedReader.Pointer(ptr);
    }

    static bool TryExtractTablePtr(ulong valTv, bool isGc64, out ulong ptr)
    {
        ptr = 0;
        if (!isGc64)
        {
            uint hi = (uint)(valTv >> 32);
            if (hi != Tag32Tab) return false;
            ptr = (uint)valTv;
            return ptr >= 0x10000UL;
        }
        uint tag = (uint)(valTv >> (int)Tag64Shift);
        if (tag != Tag64Tab) return false;
        ptr = valTv & Tag64Mask;
        return BoundedReader.Pointer(ptr);
    }

    static bool TryExtractFuncPtr(ulong valTv, bool isGc64, out ulong ptr)
    {
        ptr = 0;
        if (!isGc64)
        {
            uint hi = (uint)(valTv >> 32);
            if (hi != Tag32Func) return false;
            ptr = (uint)valTv;
            return ptr >= 0x10000UL;
        }
        uint tag = (uint)(valTv >> (int)Tag64Shift);
        if (tag != Tag64Func) return false;
        ptr = valTv & Tag64Mask;
        return BoundedReader.Pointer(ptr);
    }

    /// <summary>
    /// Walks LuaJIT <c>GCfuncL</c> closure upvalues (<c>uvptr[] -&gt; GCupval.v -&gt; TValue</c>) to surface
    /// file-scoped <c>local state = {}</c> / <c>local game = {}</c> tables invisible from <c>_G</c>
    /// (common in LÖVE2D and modern LuaJIT indie games). Strictly validates <c>gct</c> tags at every hop.
    /// </summary>
    static void HarvestClosureUpvalueTables(
        BoundedReader reader,
        ulong funcAddr,
        string funcPath,
        bool isGc64,
        HashSet<ulong> visitedFuncs,
        Action<ulong, string, int, int, bool> enqueueTable)
    {
        if (funcAddr < 0x10000UL || visitedFuncs.Count >= 64 || !visitedFuncs.Add(funcAddr))
            return;

        int hdrLen = isGc64 ? 0x28 : 0x14;
        byte[]? hdr = reader.Raw(funcAddr, hdrLen);
        if (hdr == null) return;

        int gctOff = isGc64 ? 9 : 5;
        int ffidOff = isGc64 ? 10 : 6;
        int nupOff = isGc64 ? 11 : 7;
        if (hdr[gctOff] != LjTFunc || hdr[ffidOff] != 0) // Must be a Lua closure (GCfuncL, ffid == 0)
            return;

        int nup = Math.Min((int)hdr[nupOff], 24);
        if (nup <= 0) return;

        int ptrWidth = isGc64 ? 8 : 4;
        byte[]? uvPtrs = reader.Raw(funcAddr + (uint)hdrLen, nup * ptrWidth);
        if (uvPtrs == null) return;

        int uvHdrLen = isGc64 ? 0x28 : 0x14;
        int uvValPtrOff = isGc64 ? 0x20 : 0x10;
        for (int i = 0; i < nup; i++)
        {
            ulong uvAddr = isGc64
                ? BinaryPrimitives.ReadUInt64LittleEndian(uvPtrs.AsSpan(i * 8, 8))
                : BinaryPrimitives.ReadUInt32LittleEndian(uvPtrs.AsSpan(i * 4, 4));
            if (uvAddr < 0x10000UL || (isGc64 && !BoundedReader.Pointer(uvAddr))) continue;

            byte[]? uvHdr = reader.Raw(uvAddr, uvHdrLen);
            if (uvHdr == null || uvHdr[gctOff] != LjTUpval) continue;

            ulong tvPtr = isGc64
                ? BinaryPrimitives.ReadUInt64LittleEndian(uvHdr.AsSpan(uvValPtrOff, 8))
                : BinaryPrimitives.ReadUInt32LittleEndian(uvHdr.AsSpan(uvValPtrOff, 4));
            if (tvPtr < 0x10000UL || (isGc64 && !BoundedReader.Pointer(tvPtr))) continue;

            byte[]? tvRaw = reader.Raw(tvPtr, 8);
            if (tvRaw == null) continue;
            ulong tv = BinaryPrimitives.ReadUInt64LittleEndian(tvRaw);
            if (TryExtractTablePtr(tv, isGc64, out ulong tabPtr))
            {
                byte[]? tabHdr = reader.Raw(tabPtr, isGc64 ? 12 : 8);
                if (tabHdr != null && tabHdr[gctOff] == LjTTable)
                    enqueueTable(tabPtr, $"{funcPath}.upv{i}", 1, 3, true);
            }
        }
    }

    internal static bool TryDecodeNumber(ReadOnlySpan<byte> tv, bool isGc64, out double value)
        => TryDecodeNumber(tv, isGc64, out value, out _);

    internal static bool TryDecodeNumber(ReadOnlySpan<byte> tv, bool isGc64, out double value, out bool isDualNumInt)
    {
        value = 0;
        isDualNumInt = false;
        if (!isGc64)
        {
            uint hi = BinaryPrimitives.ReadUInt32LittleEndian(tv.Slice(4, 4));
            if (hi == Tag32Int)
            {
                value = BinaryPrimitives.ReadInt32LittleEndian(tv.Slice(0, 4));
                isDualNumInt = true;
                return true;
            }
            if (hi > Tag32IsNum) return false;
        }
        else
        {
            ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(tv);
            uint tag = (uint)(raw >> (int)Tag64Shift);
            if (tag == Tag64Int)
            {
                value = unchecked((int)(raw & 0xFFFFFFFFUL));
                isDualNumInt = true;
                return true;
            }
            if (tag >= Tag64IsNum) return false;
        }
        double d = BinaryPrimitives.ReadDoubleLittleEndian(tv);
        if (!double.IsFinite(d) || Math.Abs(d) > 1e13d) return false;
        value = d;
        return true;
    }

    static bool TryDecodeBool(ReadOnlySpan<byte> tv, bool isGc64, out bool value)
    {
        value = false;
        if (!isGc64)
        {
            uint hi = BinaryPrimitives.ReadUInt32LittleEndian(tv.Slice(4, 4));
            if (hi == Tag32True) { value = true; return true; }
            if (hi == Tag32False) { value = false; return true; }
            return false;
        }
        uint tag = (uint)(BinaryPrimitives.ReadUInt64LittleEndian(tv) >> (int)Tag64Shift);
        if (tag == Tag64True) { value = true; return true; }
        if (tag == Tag64False) { value = false; return true; }
        return false;
    }

    static bool TryReadGcStr(BoundedReader reader, ulong ptr, bool isGc64, out string text, out byte[] utf8)
    {
        text = "";
        utf8 = [];
        int hdrLen = isGc64 ? 24 : 16;
        byte[]? hdr = reader.Raw(ptr, hdrLen);
        if (hdr == null) return false;
        int gctOff = isGc64 ? 9 : 5;
        int lenOff = isGc64 ? 20 : 12;
        if (hdr[gctOff] != LjTString) return false;
        uint slen = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(lenOff, 4));
        if (slen == 0 || slen > 96) return false;
        byte[]? data = reader.Raw(ptr + (uint)hdrLen, (int)slen);
        if (data == null) return false;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] < 0x20 || data[i] > 0x7E) return false;
        }
        utf8 = data;
        text = Encoding.ASCII.GetString(data);
        return true;
    }

    static void ConsiderScalar(TableEntry e, string ownerPath, int rootBoost, bool isGc64, Dictionary<ulong, LuaJitScalarSpec> map)
    {
        if (NoiseScalarKeys.Contains(e.Key) || e.Key.StartsWith("__", StringComparison.Ordinal))
            return;
        int rank = ScoreScalar(ownerPath, e.Key, e.Kind == EntryKind.Bool, e.NumValue, rootBoost);
        if (rank <= 0) return;

        string logicalName = $"luajit.{ownerPath}.{e.Key}";
        bool isNonZero = e.Kind == EntryKind.Number && Math.Abs(e.NumValue) > 1e-9;
        var cand = new LuaJitScalarSpec(
            logicalName, e.Key, ownerPath,
            e.TableAddr, e.NodeArrayAddr, e.HMask,
            e.KeySlotAddr, e.KeyTValue, e.KeyStringAddr, e.KeyUtf8,
            e.ValueAddr, e.Kind == EntryKind.Bool, rank, isGc64,
            IsInventoryItem: false, IsNonZero: isNonZero);

        if (!map.TryGetValue(e.ValueAddr, out var prev)
            || cand.EvidenceRank > prev.EvidenceRank
            || (cand.EvidenceRank == prev.EvidenceRank && cand.LogicalName.Length < prev.LogicalName.Length))
        {
            map[e.ValueAddr] = cand;
        }
    }

    internal static bool IsMediaOrAssetFileKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        string low = key.ToLowerInvariant();
        return low.EndsWith(".ogg", StringComparison.Ordinal) || low.EndsWith(".wav", StringComparison.Ordinal)
            || low.EndsWith(".mp3", StringComparison.Ordinal) || low.EndsWith(".flac", StringComparison.Ordinal)
            || low.EndsWith(".png", StringComparison.Ordinal) || low.EndsWith(".jpg", StringComparison.Ordinal)
            || low.EndsWith(".jpeg", StringComparison.Ordinal) || low.EndsWith(".dds", StringComparison.Ordinal)
            || low.EndsWith(".tga", StringComparison.Ordinal) || low.EndsWith(".ttf", StringComparison.Ordinal)
            || low.EndsWith(".otf", StringComparison.Ordinal) || low.EndsWith(".glsl", StringComparison.Ordinal)
            || low.EndsWith(".shader", StringComparison.Ordinal) || low.EndsWith(".atlas", StringComparison.Ordinal)
            || low.EndsWith(".plist", StringComparison.Ordinal) || low.EndsWith(".fnt", StringComparison.Ordinal)
            || low.Contains("_sfx_", StringComparison.Ordinal) || low.StartsWith("sound_", StringComparison.Ordinal);
    }

    static int ScoreScalar(string ownerPath, string key, bool isBool, double numVal, int rootBoost)
    {
        string low = key.ToLowerInvariant();
        if (IsMediaOrAssetFileKey(key)
            || low.EndsWith("_w", StringComparison.Ordinal) || low.EndsWith("_h", StringComparison.Ordinal)
            || low.EndsWith("_ts", StringComparison.Ordinal) || low.EndsWith("_fps", StringComparison.Ordinal)
            || low.EndsWith("_scale", StringComparison.Ordinal) || low.Contains("screen_", StringComparison.Ordinal)
            || low.Contains("color", StringComparison.Ordinal) || low.Contains("font", StringComparison.Ordinal)
            || low is "ts_counter" or "last_hit_standoff_time" or "dead_lifetime"
            || low.EndsWith("_counter", StringComparison.Ordinal) || low.EndsWith("_standoff_time", StringComparison.Ordinal))
            return 0;

        string pathLow = ownerPath.ToLowerInvariant();
        bool isSkillEntry = pathLow.EndsWith(".skills", StringComparison.Ordinal);

        int score = 4 + Math.Clamp(rootBoost, 0, 4);
        bool highMatch = false;
        foreach (string tok in HighPriorityGameplayTokens)
        {
            if (low == tok || low.StartsWith(tok + "_", StringComparison.Ordinal) || low.EndsWith("_" + tok, StringComparison.Ordinal)
                || low.Contains(tok, StringComparison.Ordinal))
            {
                highMatch = true;
                break;
            }
        }
        if (!highMatch)
        {
            int priorBoost = RuntimePriorGuide.Default.ScoreFieldBoost("lua", ownerPath, key);
            if (priorBoost <= -15) return 0;
            if (priorBoost >= 10) highMatch = true;
        }
        if (highMatch) score += isBool ? 3 : 6;
        else if (isSkillEntry && !isBool) score += 3;
        else if (isBool) return 0;

        if (pathLow.Contains("settings", StringComparison.Ordinal) || pathLow.Contains("config", StringComparison.Ordinal)
            || pathLow.Contains("preset", StringComparison.Ordinal) || pathLow.Contains("template", StringComparison.Ordinal))
        {
            return 2;
        }
        if (isBool)
            return highMatch ? 7 : 0;

        bool isRegenSubtable = pathLow.EndsWith(".regen", StringComparison.Ordinal)
            || pathLow.EndsWith(".regeneration", StringComparison.Ordinal)
            || pathLow.EndsWith(".recovery", StringComparison.Ordinal);
        bool isCoreResource = low is "gems" or "gold" or "player_gold" or "money" or "coins" or "dollars" or "cash"
            or "lives" or "life" or "mana" or "mp" or "stamina" or "energy"
            or "total_stars" or "stars" or "xp" or "exp" or "points" or "upgrade_points" or "skill_points"
            or "hero_points" or "chips" or "mult" or "hands" or "discards" or "gems_collected"
            || (!isRegenSubtable && low is "hp" or "health");

        bool inLiveState = pathLow.Contains("store", StringComparison.Ordinal) || pathLow.Contains("player", StringComparison.Ordinal)
            || pathLow.Contains("slot_", StringComparison.Ordinal) || pathLow.Contains("state", StringComparison.Ordinal)
            || pathLow.Contains("run", StringComparison.Ordinal) || pathLow.Contains("screen_map", StringComparison.Ordinal);

        if (isCoreResource && inLiveState)
            return Math.Abs(numVal) > 1e-9 ? 12 : 9;
        if (highMatch && inLiveState)
            return Math.Abs(numVal) > 1e-9 ? 11 : 9;
        if (isSkillEntry)
            return Math.Abs(numVal) > 1e-9 ? 10 : 8;

        if (inLiveState) score += 2;
        if (Math.Abs(numVal) <= 1e-9) score -= 2;
        return Math.Clamp(score, 1, 10);
    }

    static bool IsAllCapsConstant(string key)
    {
        if (key.Length <= 1) return false;
        bool hasUpper = false;
        foreach (char c in key)
        {
            if (char.IsLower(c)) return false;
            if (char.IsUpper(c)) hasUpper = true;
        }
        return hasUpper;
    }

    static bool IsNoiseTableName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith("__", StringComparison.Ordinal))
            return true;
        string low = name.ToLowerInvariant();
        foreach (string n in NoiseTableSubstrings)
        {
            if (low.Contains(n, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    static bool IsStaticCatalogSubtableName(string key)
    {
        string low = key.ToLowerInvariant();
        return low.EndsWith("_data", StringComparison.Ordinal) && low != "cache_data" && low != "user_data"
            || low.EndsWith("_order", StringComparison.Ordinal)
            || low.EndsWith("_template", StringComparison.Ordinal);
    }

    static bool IsDeepStateSegment(string key)
    {
        string low = key.ToLowerInvariant();
        return low.Contains("storage", StringComparison.Ordinal) || low.Contains("cache_data", StringComparison.Ordinal)
            || low.StartsWith("slot_", StringComparison.Ordinal) || low.Contains("save", StringComparison.Ordinal)
            || low.Contains("profile", StringComparison.Ordinal) || low.Contains("user_data", StringComparison.Ordinal)
            || low is "heroes" or "hero" or "status" or "skills" or "items" or "bag" or "inventory"
                or "levels" or "upgrades" or "store" or "player" or "team" or "party" or "selected_team_status";
    }

    internal static int ScoreRootTableName(string key)
    {
        if (key == "G") return 4;
        string low = key.ToLowerInvariant();
        if (low is "game" or "director" or "store" or "state" or "player" or "world" or "run" or "session"
            or "simulation" or "storage" or "save" or "savedata" or "profile" or "economy" or "inventory"
            or "hero" or "party" or "battle" or "shop" or "combat" or "manager" or "gamestate" or "gamemanager"
            or "screen_map")
            return 4;
        return 1;
    }

    static int ScoreChildTableName(string key)
    {
        string low = key.ToLowerInvariant();
        if (low is "store" or "active_item" or "active_slot" or "player" or "stats" or "resources"
            or "economy" or "bag" or "inventory" or "wallet" or "currency" or "heroes" or "items" or "levels"
            or "upgrades" or "party" or "game" or "state" or "run" or "cache_data" or "user_data" or "status"
            or "battle" or "shop" or "combat" or "hero" or "tower" or "wave"
            || low.StartsWith("slot_", StringComparison.Ordinal))
            return 2;
        return 0;
    }

    static bool IsNoiseModuleName(string name)
    {
        string low = name.ToLowerInvariant();
        if (LuaStdlibGlobals.Contains(name)) return true;
        if (low.StartsWith("love.", StringComparison.Ordinal) || low.StartsWith("klove.", StringComparison.Ordinal)
            || low.StartsWith("klua.", StringComparison.Ordinal) || low.StartsWith("hump.", StringComparison.Ordinal)
            || low.StartsWith("jit.", StringComparison.Ordinal) || low.StartsWith("data.", StringComparison.Ordinal)
            || low.StartsWith("scripts_", StringComparison.Ordinal)
            || low.EndsWith("_db", StringComparison.Ordinal) || low.EndsWith("_data", StringComparison.Ordinal)
            || low.EndsWith("_gui", StringComparison.Ordinal) || low.EndsWith("_view", StringComparison.Ordinal)
            || low.EndsWith("_utils", StringComparison.Ordinal))
            return true;
        return IsNoiseTableName(name);
    }

    internal static int ScoreModuleTableName(string name)
    {
        string low = name.ToLowerInvariant();
        if (low is "game" or "director" or "storage" or "player" or "save" or "state" or "economy" or "inventory"
            or "store" or "battle" or "world" or "hero" or "shop" or "run" or "upgrade" or "upgrades"
            or "simulation" or "tower" or "wave" or "level" or "campaign" or "currency" or "stats"
            or "profile" or "combat" or "character" or "session" or "resources")
            return 3;
        if (low.Contains("storage", StringComparison.Ordinal) || low.Contains("player", StringComparison.Ordinal)
            || low.Contains("save", StringComparison.Ordinal) || low.Contains("game", StringComparison.Ordinal)
            || low.Contains("battle", StringComparison.Ordinal) || low.Contains("hero", StringComparison.Ordinal)
            || low.Contains("state", StringComparison.Ordinal) || low.Contains("inventory", StringComparison.Ordinal)
            || low.Contains("currency", StringComparison.Ordinal) || low.Contains("resource", StringComparison.Ordinal)
            || low.Contains("upgrade", StringComparison.Ordinal) || low.Contains("shop", StringComparison.Ordinal)
            || low.Contains("profile", StringComparison.Ordinal) || low.Contains("combat", StringComparison.Ordinal))
            return 3;
        return 0;
    }

    static string CleanModulePath(string name) => name.Replace('.', '_').Replace('/', '_');

    static string FormatLuaNumber(double d)
    {
        if (Math.Abs(d - Math.Round(d)) < 1e-9 && Math.Abs(d) <= 9_007_199_254_740_991d)
            return ((long)Math.Round(d)).ToString(CultureInfo.InvariantCulture);
        return d.ToString("G12", CultureInfo.InvariantCulture);
    }

    static int FindU32Offset(byte[] buf, uint target)
    {
        for (int i = 0; i <= buf.Length - 4; i += 4)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i, 4)) == target)
                return i;
        }
        return -1;
    }

    static int FindU64Offset(byte[] buf, ulong target)
    {
        for (int i = 0; i <= buf.Length - 8; i += 8)
        {
            if (BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(i, 8)) == target)
                return i;
        }
        return -1;
    }
}
