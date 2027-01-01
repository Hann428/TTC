using System.Buffers.Binary;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe;

internal sealed record NativeEcsBoundField(
    string ComponentClassName,
    string FieldName,
    string SourceName,
    int OffsetBytes,
    ulong Address,
    NumberKind Kind,
    bool IsBoolean,
    ulong InstanceAddress,
    ulong VftableAddress,
    int PointerWidthBytes,
    ulong OwnerEntityAddress,
    bool IsEquippedItem,
    int PriorityScore,
    string GroupLabel,
    double EditScale = 1.0);

internal sealed record NativeEcsInventoryItem(
    string ComponentClassName,
    string ItemId,
    string SuffixTag,
    ulong Address,
    NumberKind Kind,
    ulong InstanceAddress,
    ulong VftableAddress,
    int PointerWidthBytes,
    ulong ItemEntityAddress,
    int PriorityScore,
    string GroupLabel,
    double EditScale = 1.0,
    int BarTier = 2,
    int PrimarySlotY = 0,
    int PrimarySlotX = 0,
    int SubOrder = 0,
    int ChildSlotY = 0,
    int ChildSlotX = 0);

internal sealed record NativeEcsDiscoveryResult(
    ulong EntityManagerAddress,
    ulong PlayerEntityAddress,
    int MatchedBlueprints,
    int PlayerComponentsFound,
    int EquippedComponentsFound,
    IReadOnlyList<NativeEcsBoundField> Fields,
    IReadOnlyList<NativeEcsInventoryItem>? InventoryItems = null);

/// <summary>
/// 100% cross-game generic C++ ECS + reflection blueprint binder.
/// Links MSVC RTTI vftables to NativeCodeStructAnalyzer struct blueprints via virtual-method code addresses,
/// then walks generic sparse-set EntityManager -> ComponentManager parallel (Entity*, Component*) vectors
/// to bind live player-owned and active-equipped-item fields with exact official names and storage types.
/// </summary>
internal static class NativeEcsBlueprintBinder
{
    const int MaxVtableSlots = 24;
    const ulong MaxDirectSlotDelta = 0x600UL;
    const ulong MaxBracketSpan = 0x40000UL;
    const int MaxEntityListScan = 4096;
    const int MaxComponentManagers = 512;
    const int MaxComponentObjBytes = 0x800;

    static readonly string[] NonScalarFieldSuffixes =
    [
        "_file", "_path", "_str", "_string", "_name", "_names", "_tags", "_tag",
        "_list", "_vec", "_vec2", "_vec3", "_pos", "_position", "_offset", "_color",
        "_material", "_materials", "_actions", "_action", "_function", "_func",
        "_entity", "_entities", "_sprite", "_sprites", "_sound", "_sounds", "_audio",
        "_particle", "_particles", "_ragdoll", "_message", "_messages", "_xml",
        "_script", "_lua", "_gfx", "_anim", "_animation", "_emitter", "_texture",
        "_bank", "_event", "_tooltip", "_description", "_desc", "_proxy", "_uid"
    ];

    static readonly string[] FloatNameTokens =
    [
        "hp", "health", "mana", "energy", "stamina", "shield", "armor", "oxygen", "air",
        "fly", "flying", "speed", "spd", "vel", "velocity", "jump", "gravity", "time",
        "recharge", "regen", "rate", "mult", "multiplier", "coeff", "scale", "radius",
        "damage", "dmg", "resistance", "recoil", "cap", "force", "height", "mass", "weight"
    ];

    static readonly string[] IntNameTokens =
    [
        "money", "gold", "coin", "cash", "currency", "spent", "count", "frames", "frame",
        "level", "tier", "slot", "slots", "index", "id", "ammo", "charges", "charge",
        "uses", "uses_remaining", "score", "xp", "exp", "kill", "kills", "death", "seed"
    ];

    static readonly string[] BoolNamePrefixes =
    [
        "is_", "can_", "has_", "never_", "should_", "allow_", "enable_", "disable_",
        "use_", "drop_", "click_", "throw_", "simulate_", "wait_", "ui_", "requires_",
        "generates_", "affect_", "destroy_", "shooting_", "rotate_"
    ];

    static readonly string[] BoolNameExactOrSuffix =
    [
        "falling_damages", "materials_damage", "physics_objects_damage",
        "flying_needs_recharge", "air_needed", "on_fire", "mHasReachedInf",
        "mAirDoWeHave", "mFallIsOnGround"
    ];

    internal static bool IsProcessorOrSystemClass(string className)
    {
        if (string.IsNullOrWhiteSpace(className)) return true;
        int sep = className.LastIndexOf("::", StringComparison.Ordinal);
        string leaf = (sep >= 0 ? className[(sep + 2)..] : className).ToLowerInvariant();
        return leaf.EndsWith("system", StringComparison.Ordinal)
            || leaf.EndsWith("manager", StringComparison.Ordinal)
            || leaf.EndsWith("processor", StringComparison.Ordinal)
            || leaf.EndsWith("dispatcher", StringComparison.Ordinal)
            || leaf.EndsWith("registry", StringComparison.Ordinal)
            || leaf.EndsWith("factory", StringComparison.Ordinal)
            || leaf.EndsWith("loader", StringComparison.Ordinal)
            || leaf.EndsWith("serializer", StringComparison.Ordinal)
            || leaf.EndsWith("creator", StringComparison.Ordinal);
    }

    internal static NativeEcsDiscoveryResult? Discover(
        IMemorySource source,
        NativePeDiscoveryResult? rtti,
        NativeCodeStructAnalysis? code)
    {
        if (rtti is null || code is null || rtti.GameplayClasses.Count == 0 || code.Blueprints.Count == 0 || !source.IsAlive)
            return null;

        int ptrSize = rtti.PointerWidthBytes is 4 or 8 ? rtti.PointerWidthBytes : code.PointerWidthBytes;
        ulong addrLimit = ptrSize == 4 ? 0x7FFF0000UL : 0x00007FFFFFFFFFFFUL;

        var byVftable = new Dictionary<ulong, NativeRttiClassInfo>(rtti.GameplayClasses.Count);
        foreach (var c in rtti.GameplayClasses)
            byVftable.TryAdd(c.VftableAddress, c);

        var (textStart, textEnd) = ResolveCodeAddressBounds(source, code);
        var classBlueprints = MatchBlueprintsToRttiClasses(source, rtti.GameplayClasses, code.Blueprints, ptrSize, textStart, textEnd);
        if (classBlueprints.Count == 0)
            return null;

        // Locate live EntityManager / EcsWorld root instances
        var rootCandidates = rtti.Instances
            .Where(i => IsEcsRootManagerClass(i.ClassInfo.ClassName)
                && VerifyVptr(source, i.InstanceAddress, i.ClassInfo.VftableAddress, ptrSize))
            .OrderByDescending(i => i.ClassInfo.ClassName.Contains("EntityManager", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(i => i.IsRootOwned)
            .ToList();

        foreach (var root in rootCandidates)
        {
            var result = TryDiscoverFromEcsRoot(source, root.InstanceAddress, ptrSize, addrLimit, code, byVftable, classBlueprints);
            if (result is { Fields.Count: > 0 })
                return result;
        }

        return null;
    }

    static bool IsEcsRootManagerClass(string className)
    {
        int sep = className.LastIndexOf("::", StringComparison.Ordinal);
        string leaf = (sep >= 0 ? className[(sep + 2)..] : className).ToLowerInvariant();
        return leaf.Contains("entitymanager", StringComparison.Ordinal)
            || leaf.Contains("entityworld", StringComparison.Ordinal)
            || leaf.Contains("ecsworld", StringComparison.Ordinal)
            || leaf.Contains("componentregistry", StringComparison.Ordinal)
            || leaf.Contains("entityregistry", StringComparison.Ordinal)
            || leaf.Equals("world", StringComparison.Ordinal);
    }

    static (ulong Start, ulong End) ResolveCodeAddressBounds(IMemorySource source, NativeCodeStructAnalysis code)
    {
        ulong baseAddr = code.ModuleBase;
        ulong size = (ulong)Math.Max(code.ScannedCodeBytes + 0x200000, 0x2000000);
        foreach (var mod in source.Modules)
        {
            if (mod.Address == baseAddr || string.Equals(mod.Name, code.ModuleName, StringComparison.OrdinalIgnoreCase))
            {
                baseAddr = mod.Address;
                size = (ulong)Math.Max(mod.Length, 0x100000);
                break;
            }
        }
        return (baseAddr + 0x1000UL, baseAddr + size);
    }

    internal static Dictionary<ulong, NativeStructBlueprint> MatchBlueprintsToRttiClasses(
        IMemorySource source,
        IReadOnlyList<NativeRttiClassInfo> classes,
        IReadOnlyList<NativeStructBlueprint> blueprints,
        int ptrSize,
        ulong textStart,
        ulong textEnd)
    {
        var classSlots = new List<(NativeRttiClassInfo Cls, ulong[] Slots, ulong MinSlot, ulong MaxSlot)>();
        var buf = new byte[MaxVtableSlots * ptrSize];
        foreach (var c in classes)
        {
            if (IsProcessorOrSystemClass(c.ClassName)) continue;
            if (!source.Read(c.VftableAddress, buf, buf.Length)) continue;
            var slots = new List<ulong>(MaxVtableSlots);
            for (int i = 0; i < MaxVtableSlots; i++)
            {
                ulong p = ReadPtr(buf, i * ptrSize, ptrSize);
                if (p >= textStart && p < textEnd)
                    slots.Add(p);
            }
            if (slots.Count == 0) continue;
            ulong minS = slots[0], maxS = slots[0];
            for (int i = 1; i < slots.Count; i++)
            {
                if (slots[i] < minS) minS = slots[i];
                if (slots[i] > maxS) maxS = slots[i];
            }
            classSlots.Add((c, slots.ToArray(), minS, maxS));
        }

        var result = new Dictionary<ulong, NativeStructBlueprint>();
        var bestScore = new Dictionary<ulong, (int Priority, int Gameplay, int Total)>();

        foreach (var bp in blueprints)
        {
            if (bp.Fields.Count < 2) continue;

            NativeRttiClassInfo? directWinner = null;
            ulong bestDelta = ulong.MaxValue;
            foreach (var cs in classSlots)
            {
                foreach (ulong s in cs.Slots)
                {
                    if (bp.FunctionRegionStart >= s)
                    {
                        ulong delta = bp.FunctionRegionStart - s;
                        if (delta <= MaxDirectSlotDelta && delta < bestDelta)
                        {
                            bestDelta = delta;
                            directWinner = cs.Cls;
                        }
                    }
                }
            }

            NativeRttiClassInfo? winner = directWinner;
            int matchPriority = directWinner is not null ? 2 : 1;

            if (winner is null)
            {
                ulong bestSpan = ulong.MaxValue;
                foreach (var cs in classSlots)
                {
                    ulong span = cs.MaxSlot - cs.MinSlot;
                    if (span <= MaxBracketSpan && bp.FunctionRegionStart >= cs.MinSlot && bp.FunctionRegionEnd <= cs.MaxSlot)
                    {
                        if (span < bestSpan)
                        {
                            bestSpan = span;
                            winner = cs.Cls;
                        }
                    }
                }
            }

            if (winner is null) continue;
            var candScore = (matchPriority, bp.GameplayFieldCount, bp.Fields.Count);
            if (!bestScore.TryGetValue(winner.VftableAddress, out var cur) || candScore.CompareTo(cur) > 0)
            {
                bestScore[winner.VftableAddress] = candScore;
                result[winner.VftableAddress] = bp;
            }
        }

        return result;
    }

    sealed record ParsedComponentPool(
        ulong ManagerAddr,
        NativeRttiClassInfo ComponentClass,
        ulong[] Owners,
        ulong[] Components,
        int ActiveCount);

    static NativeEcsDiscoveryResult? TryDiscoverFromEcsRoot(
        IMemorySource source,
        ulong emAddr,
        int ptrSize,
        ulong addrLimit,
        NativeCodeStructAnalysis code,
        Dictionary<ulong, NativeRttiClassInfo> byVftable,
        Dictionary<ulong, NativeStructBlueprint> classBlueprints)
    {
        var emBuf = new byte[0x120];
        if (!source.Read(emAddr, emBuf, emBuf.Length)) return null;

        List<ParsedComponentPool>? bestPools = null;
        var entityIdToPtr = new Dictionary<uint, ulong>();
        var entityPtrSet = new HashSet<ulong>();

        // Scan std::vector<T*> fields inside EntityManager
        for (int off = ptrSize; off <= emBuf.Length - ptrSize * 2; off += ptrSize)
        {
            ulong beg = ReadPtr(emBuf, off, ptrSize);
            ulong end = ReadPtr(emBuf, off + ptrSize, ptrSize);
            if (!IsValidVectorRange(beg, end, ptrSize, addrLimit, minItems: 4, maxItems: MaxEntityListScan))
                continue;

            int count = (int)((end - beg) / (ulong)ptrSize);
            var vecBuf = new byte[count * ptrSize];
            if (!source.Read(beg, vecBuf, vecBuf.Length)) continue;

            // Check if this vector is a ComponentManager table (count 16..512, entries hold parallel (Entity*, Component*) vectors)
            if (count is >= 16 and <= MaxComponentManagers && bestPools is null)
            {
                var pools = TryParseComponentManagerTable(source, vecBuf, count, ptrSize, addrLimit, byVftable);
                if (pools.Count >= 4)
                {
                    bestPools = pools;
                    continue;
                }
            }

            // Otherwise check if this vector is the live Entity* list (heap pointers starting with small monotonic uint32 entity IDs)
            if (entityPtrSet.Count == 0 && count >= 4)
            {
                TryCollectEntityList(source, vecBuf, count, ptrSize, addrLimit, byVftable, entityIdToPtr, entityPtrSet);
            }
        }

        if (bestPools is not { Count: > 0 })
            return null;

        // Identify the Primary Player Entity pointer via dual corroboration:
        // (1) Singleton/near-singleton Player/Wallet/Inventory component owners
        // (2) Entity string hint ("player" / "hero" / "protagonist")
        var votes = new Dictionary<ulong, int>();
        foreach (var pool in bestPools)
        {
            string low = pool.ComponentClass.ClassName.ToLowerInvariant();
            int weight = 0;
            if (pool.ActiveCount is >= 1 and <= 3)
            {
                if (low.Contains("player", StringComparison.Ordinal)
                    || low.Contains("hero", StringComparison.Ordinal)
                    || low.Contains("avatar", StringComparison.Ordinal)
                    || low.Contains("protagonist", StringComparison.Ordinal))
                    weight = 5;
                else if (low.Contains("wallet", StringComparison.Ordinal)
                    || low.Contains("inventory", StringComparison.Ordinal))
                    weight = 4;
            }
            else if (pool.ActiveCount is >= 1 and <= 6 && low.Contains("player", StringComparison.Ordinal))
            {
                weight = 2;
            }

            if (weight == 0) continue;
            int n = Math.Min(pool.Owners.Length, pool.Components.Length);
            for (int i = 0; i < n; i++)
            {
                if (pool.Components[i] != 0 && IsHeapPtr(pool.Owners[i], ptrSize, addrLimit))
                    votes[pool.Owners[i]] = votes.GetValueOrDefault(pool.Owners[i]) + weight;
            }
        }

        // Add entity-name string corroboration for all voted candidates (and entity list entries)
        var candidateEnts = new HashSet<ulong>(votes.Keys);
        foreach (var kv in entityIdToPtr.Take(512))
            candidateEnts.Add(kv.Value);

        foreach (ulong entPtr in candidateEnts)
        {
            int strScore = ScoreEntityPlayerString(source, entPtr, ptrSize, addrLimit);
            if (strScore != 0)
                votes[entPtr] = votes.GetValueOrDefault(entPtr) + strScore;
        }

        if (votes.Count == 0) return null;
        var winnerEnt = votes.OrderByDescending(kv => kv.Value).First();
        if (winnerEnt.Value < 4) return null;
        ulong playerEntPtr = winnerEnt.Key;

        // Collect all live components owned by the Player Entity
        var playerComps = CollectComponentsForEntity(bestPools, playerEntPtr);
        if (playerComps.Count == 0) return null;

        var boundFields = new List<NativeEcsBoundField>();
        var equippedEntityIds = new HashSet<uint>();

        foreach (var (cls, compAddr) in playerComps)
        {
            if (!classBlueprints.TryGetValue(cls.VftableAddress, out var bp)) continue;
            DecodeBlueprintFields(source, cls, compAddr, bp, ptrSize, playerEntPtr, isEquippedItem: false, boundFields, equippedEntityIds);
        }

        // 1-hop active equipped item / weapon entity resolution (e.g. Inventory.mActualActiveItem -> Active Wand AbilityComponent)
        int equippedCompCount = 0;
        var seenEquippedEnts = new HashSet<ulong> { playerEntPtr };
        foreach (uint eqId in equippedEntityIds.Take(4))
        {
            if (!entityIdToPtr.TryGetValue(eqId, out ulong eqEntPtr)) continue;
            if (!seenEquippedEnts.Add(eqEntPtr)) continue;
            var eqComps = CollectComponentsForEntity(bestPools, eqEntPtr);
            equippedCompCount += eqComps.Count;
            foreach (var (cls, compAddr) in eqComps)
            {
                if (!classBlueprints.TryGetValue(cls.VftableAddress, out var bp)) continue;
                DecodeBlueprintFields(source, cls, compAddr, bp, ptrSize, eqEntPtr, isEquippedItem: true, boundFields, equippedIdsOut: null);
            }
        }

        // Order fields: highest priority gameplay fields first, deduplicating (ComponentClass, FieldName)
        var deduped = boundFields
            .OrderByDescending(f => f.PriorityScore)
            .ThenBy(f => f.IsEquippedItem ? 1 : 0)
            .ThenBy(f => f.OffsetBytes)
            .GroupBy(f => $"{f.ComponentClassName}.{f.FieldName}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(48)
            .ToList();

        // Generic HUD display-scale auto-detection for small floating-point vital pairs (e.g. hp=4.0 * 25.0 -> 100)
        ApplyDetectedDisplayScales(source, code, ptrSize, deduped);

        // Generic parent-child ECS inventory discovery (player -> inventory/bag/quick/full -> held weapons/spells/consumables)
        var inventoryItems = DiscoverEcsInventoryItems(source, playerEntPtr, entityPtrSet, bestPools, classBlueprints, ptrSize, addrLimit);

        return new NativeEcsDiscoveryResult(
            emAddr,
            playerEntPtr,
            classBlueprints.Count,
            playerComps.Count,
            equippedCompCount,
            deduped,
            inventoryItems);
    }

    static IReadOnlyList<NativeEcsInventoryItem> DiscoverEcsInventoryItems(
        IMemorySource source,
        ulong playerEntPtr,
        HashSet<ulong> entityPtrSet,
        List<ParsedComponentPool> pools,
        Dictionary<ulong, NativeStructBlueprint> classBlueprints,
        int ptrSize,
        ulong addrLimit)
    {
        if (entityPtrSet.Count < 2) return [];

        // Step 1: Auto-detect consensus parent-entity pointer offset across live entities (0x04..0xC0)
        var offsetTotalHits = new Dictionary<int, int>();
        var offsetPlayerHits = new Dictionary<int, int>();
        var entityHeaders = new Dictionary<ulong, byte[]>(Math.Min(entityPtrSet.Count, 1024));
        const int maxEntHeader = 0xC0;

        foreach (ulong ep in entityPtrSet.Take(1024))
        {
            var buf = new byte[maxEntHeader];
            if (!source.Read(ep, buf, buf.Length)) continue;
            entityHeaders[ep] = buf;
            for (int off = ptrSize; off <= maxEntHeader - ptrSize; off += ptrSize)
            {
                ulong target = ReadPtr(buf, off, ptrSize);
                if (target != ep && target != 0 && entityPtrSet.Contains(target))
                {
                    offsetTotalHits[off] = offsetTotalHits.GetValueOrDefault(off) + 1;
                    if (target == playerEntPtr)
                        offsetPlayerHits[off] = offsetPlayerHits.GetValueOrDefault(off) + 1;
                }
            }
        }

        int parentOff = -1;
        int bestScore = 0;
        foreach (var (off, pHits) in offsetPlayerHits)
        {
            if (pHits < 1) continue;
            int total = offsetTotalHits.GetValueOrDefault(off);
            int score = pHits * 10 + total;
            if (score > bestScore)
            {
                bestScore = score;
                parentOff = off;
            }
        }
        if (parentOff < 0) return [];

        // Step 2: Build parent -> children map and BFS up to depth 3 from playerEntPtr
        var childrenMap = new Dictionary<ulong, List<ulong>>();
        foreach (var (ep, buf) in entityHeaders)
        {
            ulong parent = ReadPtr(buf, parentOff, ptrSize);
            if (parent != ep && parent != 0 && entityPtrSet.Contains(parent))
            {
                if (!childrenMap.TryGetValue(parent, out var list))
                {
                    list = [];
                    childrenMap[parent] = list;
                }
                list.Add(ep);
            }
        }

        var descendants = new List<(ulong EntPtr, int Depth)>();
        var parentOf = new Dictionary<ulong, ulong>();
        var visited = new HashSet<ulong> { playerEntPtr };
        var queue = new Queue<(ulong EntPtr, int Depth)>();
        queue.Enqueue((playerEntPtr, 0));
        while (queue.Count > 0 && descendants.Count < 128)
        {
            var (cur, depth) = queue.Dequeue();
            if (depth >= 3) continue;
            if (!childrenMap.TryGetValue(cur, out var kids)) continue;
            foreach (ulong kid in kids)
            {
                if (visited.Add(kid))
                {
                    parentOf[kid] = cur;
                    descendants.Add((kid, depth + 1));
                    queue.Enqueue((kid, depth + 1));
                }
            }
        }
        if (descendants.Count == 0) return [];

        // Step 3A: Pre-scan each descendant entity's components, identity, weapon/container role, and generic slot coordinates
        var entityData = new List<(
            ulong EntPtr,
            int Depth,
            List<(NativeRttiClassInfo Cls, ulong CompAddr)> Comps,
            List<(NativeRttiClassInfo Cls, ulong CompAddr, NativeStructBlueprint Bp, byte[] Obj)> LoadedComps,
            string? BestItemId,
            bool IsPotionOrFlask,
            bool HasWeaponOrGun,
            int PreferredInventory,
            bool HasSlot,
            int SlotX,
            int SlotY)>(descendants.Count);
        var metaByEnt = new Dictionary<ulong, (bool HasWeaponOrGun, bool IsItem, int PreferredInventory, bool HasSlot, int SlotX, int SlotY, int ContainerTier)>();

        foreach (var (entPtr, depth) in descendants)
        {
            int containerTier = DetectContainerTierFromHeader(entityHeaders.GetValueOrDefault(entPtr), source, ptrSize, addrLimit);
            var comps = CollectComponentsForEntity(pools, entPtr);
            if (comps.Count == 0)
            {
                metaByEnt[entPtr] = (false, false, -1, false, 0, 0, containerTier);
                continue;
            }

            string? bestItemId = null;
            int bestNamePriority = 0;
            bool isPotionOrFlask = false;
            bool hasWeaponOrGun = false;
            int preferredInventory = -1;
            bool hasSlot = false;
            int slotX = 0;
            int slotY = 0;

            var loadedComps = new List<(NativeRttiClassInfo Cls, ulong CompAddr, NativeStructBlueprint Bp, byte[] Obj)>();

            foreach (var (cls, compAddr) in comps)
            {
                string compLow = cls.ClassName.ToLowerInvariant();
                if (compLow.Contains("potion", StringComparison.Ordinal) || compLow.Contains("flask", StringComparison.Ordinal))
                    isPotionOrFlask = true;
                if (compLow.Contains("gun", StringComparison.Ordinal) || compLow.Contains("weapon", StringComparison.Ordinal) || compLow.Contains("wand", StringComparison.Ordinal))
                    hasWeaponOrGun = true;

                if (classBlueprints.TryGetValue(cls.VftableAddress, out var bp))
                {
                    int maxOff = bp.Fields.Count > 0 ? bp.Fields.Max(f => f.OffsetBytes) + 32 : 0x140;
                    int readLen = Math.Min(MaxComponentObjBytes, Math.Max(0x140, maxOff));
                    var obj = new byte[readLen];
                    if (source.Read(compAddr, obj, obj.Length))
                    {
                        loadedComps.Add((cls, compAddr, bp, obj));
                        foreach (var f in bp.Fields)
                        {
                            string fl = f.FieldName.ToLowerInvariant();

                            // Generic in-game slot coordinate extraction (e.g. inventory_slot vec2i, slot_index, hotbar_slot)
                            if (!hasSlot && fl is "inventory_slot" or "slot_pos" or "grid_pos" or "slot_index" or "hotbar_slot" or "slot" or "mslot")
                            {
                                bool isVec2 = fl is "inventory_slot" or "slot_pos" or "grid_pos";
                                if (TryReadSlotCoordinates(obj, f.OffsetBytes, isVec2, out int sx, out int sy))
                                {
                                    hasSlot = true;
                                    slotX = sx;
                                    slotY = sy;
                                }
                            }

                            // Generic container preference (0 = quick/hotbar, 1 = full/backpack)
                            if (preferredInventory < 0 && fl is "preferred_inventory" or "inventory_type" or "bar_type")
                            {
                                if (TryReadSmallEnumInt(obj, f.OffsetBytes, 0, 3, out int pref))
                                    preferredInventory = pref;
                            }

                            int namePrio = fl switch
                            {
                                "action_id" or "spell_id" or "skill_id" => 100,
                                "ui_name" or "display_name" => 88,
                                "item_id" or "item_name" => 80,
                                "name" => 50,
                                _ => 0
                            };
                            if (namePrio <= bestNamePriority) continue;
                            string? str = TryReadMsvcStdString(source, obj, f.OffsetBytes, ptrSize, addrLimit);
                            if (IsCleanItemNameToken(str))
                            {
                                int effPrio = namePrio;
                                if (str!.StartsWith('$') && (str.Contains("_with_", StringComparison.OrdinalIgnoreCase)
                                    || str.Contains("_format", StringComparison.OrdinalIgnoreCase)
                                    || str.Contains("_template", StringComparison.OrdinalIgnoreCase)))
                                    effPrio = Math.Min(effPrio, 40);
                                if (effPrio > bestNamePriority)
                                {
                                    bestItemId = str;
                                    bestNamePriority = effPrio;
                                }
                            }
                        }
                    }
                }

                // Fallback for single-field identity components (e.g. ItemActionComponent with `std::string action_id` at +0x48)
                // when either no blueprint existed or its blueprint didn't yield a clean identifier string.
                if (bestNamePriority < 95 && (compLow.Contains("action", StringComparison.Ordinal)
                    || compLow.Contains("spell", StringComparison.Ordinal)
                    || compLow.Contains("skill", StringComparison.Ordinal)))
                {
                    var probeBuf = new byte[0x80];
                    if (source.Read(compAddr, probeBuf, probeBuf.Length))
                    {
                        for (int so = 0x40; so <= 0x60; so += ptrSize)
                        {
                            string? rawId = TryReadMsvcStdString(source, probeBuf, so, ptrSize, addrLimit);
                            if (IsCleanItemNameToken(rawId) && rawId!.Length >= 3 && rawId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or '-'))
                            {
                                bestItemId = rawId;
                                bestNamePriority = 95;
                                break;
                            }
                        }
                    }
                }
            }

            if (!hasWeaponOrGun && !isPotionOrFlask && bestItemId is not null
                && (bestItemId.Contains("wand", StringComparison.OrdinalIgnoreCase) || bestItemId.Contains("staff", StringComparison.OrdinalIgnoreCase)))
                hasWeaponOrGun = true;

            metaByEnt[entPtr] = (hasWeaponOrGun, !string.IsNullOrWhiteSpace(bestItemId), preferredInventory, hasSlot, slotX, slotY, containerTier);
            if (!string.IsNullOrWhiteSpace(bestItemId))
                entityData.Add((entPtr, depth, comps, loadedComps, bestItemId, isPotionOrFlask, hasWeaponOrGun, preferredInventory, hasSlot, slotX, slotY));
        }

        // Step 3B: For each item entity, resolve its in-game bar tier, slot coordinates, and editable scalar
        var results = new List<NativeEcsInventoryItem>();
        var seenAddrs = new HashSet<ulong>();

        foreach (var ed in entityData)
        {
            ulong entPtr = ed.EntPtr;
            string bestItemId = ed.BestItemId!;
            bool isPotionOrFlask = ed.IsPotionOrFlask;
            bool hasWeaponOrGun = ed.HasWeaponOrGun;
            var comps = ed.Comps;
            var loadedComps = ed.LoadedComps;

            var (barTier, priY, priX, subOrder, chY, chX, slotGroupLabel) = ResolveItemBarAndSlot(
                entPtr, parentOf, metaByEnt, hasWeaponOrGun, isPotionOrFlask, ed.PreferredInventory, ed.HasSlot, ed.SlotX, ed.SlotY);

            // Pass 2A: Look for finite uses / count / stack / charges / ammo (Priority 1)
            bool foundFiniteCount = false;
            foreach (var (cls, compAddr, bp, obj) in loadedComps)
            {
                var sorted = bp.Fields.GroupBy(f => f.OffsetBytes).Select(g => g.First()).OrderBy(f => f.OffsetBytes).ToList();
                for (int i = 0; i < sorted.Count; i++)
                {
                    var f = sorted[i];
                    string fl = f.FieldName.ToLowerInvariant();
                    if (fl is not ("uses_remaining" or "uses" or "count" or "amount" or "quantity" or "stack" or "stacks" or "charges" or "ammo" or "mammoleft"))
                        continue;
                    int fieldOff = f.OffsetBytes;
                    int gap = i + 1 < sorted.Count ? sorted[i + 1].OffsetBytes - fieldOff : 4;
                    if (!TryInventoryCount(f.FieldName, obj, ref fieldOff, gap, out var kind)) continue;
                    ulong addr = compAddr + (ulong)fieldOff;
                    if (!seenAddrs.Add(addr)) continue;
                    string leaf = cls.ClassName.Contains("::", StringComparison.Ordinal) ? cls.ClassName[(cls.ClassName.LastIndexOf("::", StringComparison.Ordinal) + 2)..] : cls.ClassName;
                    results.Add(new NativeEcsInventoryItem(
                        ComponentClassName: leaf,
                        ItemId: bestItemId,
                        SuffixTag: "",
                        Address: addr,
                        Kind: kind,
                        InstanceAddress: compAddr,
                        VftableAddress: cls.VftableAddress,
                        PointerWidthBytes: ptrSize,
                        ItemEntityAddress: entPtr,
                        PriorityScore: 100,
                        GroupLabel: slotGroupLabel,
                        EditScale: 1.0,
                        BarTier: barTier,
                        PrimarySlotY: priY,
                        PrimarySlotX: priX,
                        SubOrder: subOrder,
                        ChildSlotY: chY,
                        ChildSlotX: chX));
                    foundFiniteCount = true;
                    break;
                }
                if (foundFiniteCount) break;
            }

            if (foundFiniteCount) continue;

            // Pass 2B: Held weapon/wand/staff mana or charge capacity (skipping default unused potion mana)
            if (!isPotionOrFlask && hasWeaponOrGun)
            {
                foreach (var (cls, compAddr, bp, obj) in loadedComps)
                {
                    var sorted = bp.Fields.GroupBy(f => f.OffsetBytes).Select(g => g.First()).OrderBy(f => f.OffsetBytes).ToList();
                    for (int i = 0; i < sorted.Count; i++)
                    {
                        var f = sorted[i];
                        if (!f.FieldName.Equals("mana", StringComparison.OrdinalIgnoreCase)) continue;
                        int gap = i + 1 < sorted.Count ? sorted[i + 1].OffsetBytes - f.OffsetBytes : 4;
                        if (!TryInferScalarType(f.FieldName, obj, f.OffsetBytes, gap, out var kind, out bool isBool, out double val))
                            continue;
                        if (isBool || val <= 0 || val > 100_000) continue;
                        ulong addr = compAddr + (ulong)f.OffsetBytes;
                        if (!seenAddrs.Add(addr)) continue;
                        string leaf = cls.ClassName.Contains("::", StringComparison.Ordinal) ? cls.ClassName[(cls.ClassName.LastIndexOf("::", StringComparison.Ordinal) + 2)..] : cls.ClassName;
                        results.Add(new NativeEcsInventoryItem(
                            ComponentClassName: leaf,
                            ItemId: bestItemId,
                            SuffixTag: " · 法力",
                            Address: addr,
                            Kind: kind,
                            InstanceAddress: compAddr,
                            VftableAddress: cls.VftableAddress,
                            PointerWidthBytes: ptrSize,
                            ItemEntityAddress: entPtr,
                            PriorityScore: 80,
                            GroupLabel: slotGroupLabel,
                            EditScale: 1.0,
                            BarTier: barTier,
                            PrimarySlotY: priY,
                            PrimarySlotX: priX,
                            SubOrder: subOrder,
                            ChildSlotY: chY,
                            ChildSlotX: chX));
                        break;
                    }
                }
                continue;
            }

            // Pass 2C: Container / Potion / Flask liquid-volume vector (e.g. MaterialInventoryComponent std::vector<double> count_per_material_type)
            if (isPotionOrFlask || comps.Any(c => c.Cls.ClassName.Contains("MaterialInventory", StringComparison.OrdinalIgnoreCase)))
            {
                // Check sibling capacity field (e.g. MaterialSuckerComponent.barrel_size = 1000) for percentage display scaling (1000 -> 100%)
                double containerCap = 0;
                foreach (var (_, _, bp, obj) in loadedComps)
                {
                    foreach (var f in bp.Fields)
                    {
                        string fl = f.FieldName.ToLowerInvariant();
                        if (fl is not ("barrel_size" or "capacity" or "max_capacity" or "max_volume" or "max_amount")) continue;
                        if (f.OffsetBytes + 4 <= obj.Length)
                        {
                            int cv = BinaryPrimitives.ReadInt32LittleEndian(obj.AsSpan(f.OffsetBytes, 4));
                            if (cv is >= 10 and <= 1_000_000) { containerCap = cv; break; }
                        }
                    }
                    if (containerCap > 0) break;
                }

                foreach (var (cls, compAddr) in comps)
                {
                    if (!cls.ClassName.Contains("MaterialInventory", StringComparison.OrdinalIgnoreCase)
                        && !cls.ClassName.Contains("Fluid", StringComparison.OrdinalIgnoreCase)
                        && !cls.ClassName.Contains("Liquid", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var mbuf = new byte[0x120];
                    if (!source.Read(compAddr, mbuf, mbuf.Length)) continue;

                    ulong bestElemAddr = 0;
                    double bestElemVal = 0;
                    for (int off = 0x40; off <= mbuf.Length - ptrSize * 2; off += ptrSize)
                    {
                        ulong beg = ReadPtr(mbuf, off, ptrSize);
                        ulong end = ReadPtr(mbuf, off + ptrSize, ptrSize);
                        if (!IsHeapPtr(beg, ptrSize, addrLimit) || end <= beg || end >= addrLimit) continue;
                        ulong span = end - beg;
                        if (span % 8 != 0) continue;
                        int dCount = (int)(span / 8);
                        if (dCount is < 8 or > 2048) continue;
                        var vbuf = new byte[dCount * 8];
                        if (!source.Read(beg, vbuf, vbuf.Length)) continue;
                        int nonZeroCount = 0;
                        double localBestVal = 0;
                        ulong localBestAddr = 0;
                        for (int idx = 0; idx < dCount; idx++)
                        {
                            double dv = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(vbuf.AsSpan(idx * 8, 8)));
                            if (!double.IsFinite(dv) || dv < 0 || dv > 1_000_000) { nonZeroCount = -1; break; }
                            if (dv >= 0.5)
                            {
                                nonZeroCount++;
                                if (dv > localBestVal)
                                {
                                    localBestVal = dv;
                                    localBestAddr = beg + (ulong)(idx * 8);
                                }
                            }
                        }
                        if (nonZeroCount is >= 1 and <= 12 && localBestVal > bestElemVal)
                        {
                            bestElemVal = localBestVal;
                            bestElemAddr = localBestAddr;
                        }
                    }

                    if (bestElemAddr != 0 && seenAddrs.Add(bestElemAddr))
                    {
                        double scale = ContainerScale(containerCap, bestElemVal);
                        string suffix = scale != 1.0 ? " · 装填度(%)" : " · 余量";
                        string leaf = cls.ClassName.Contains("::", StringComparison.Ordinal) ? cls.ClassName[(cls.ClassName.LastIndexOf("::", StringComparison.Ordinal) + 2)..] : cls.ClassName;
                        results.Add(new NativeEcsInventoryItem(
                            ComponentClassName: leaf,
                            ItemId: bestItemId,
                            SuffixTag: suffix,
                            Address: bestElemAddr,
                            Kind: NumberKind.Float64,
                            InstanceAddress: compAddr,
                            VftableAddress: cls.VftableAddress,
                            PointerWidthBytes: ptrSize,
                            ItemEntityAddress: entPtr,
                            PriorityScore: 90,
                            GroupLabel: slotGroupLabel,
                            EditScale: scale,
                            BarTier: barTier,
                            PrimarySlotY: priY,
                            PrimarySlotX: priX,
                            SubOrder: subOrder,
                            ChildSlotY: chY,
                            ChildSlotX: chX));
                        break;
                    }
                }
            }
        }

        // Order strictly by in-game bar & slot order (weapons/wands slots 1..N with mounted spells/ammo right beneath parent weapon,
        // then quick-bar items/potions 1..N, then backpack/spell-bar slots, then storage)
        return InSlotOrder(results);
    }

    internal static List<NativeEcsInventoryItem> InSlotOrder(IEnumerable<NativeEcsInventoryItem> results)
    {
        var ordered = results
            .OrderBy(r => r.BarTier)
            .ThenBy(r => r.PrimarySlotY)
            .ThenBy(r => r.PrimarySlotX)
            .ThenBy(r => r.SubOrder)
            .ThenBy(r => r.ChildSlotY)
            .ThenBy(r => r.ChildSlotX)
            .ThenByDescending(r => r.PriorityScore)
            .Take(48)
            .ToList();

        // Disambiguate duplicate item names with " · 槽位 N"
        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ordered)
        {
            string k = item.ItemId + item.SuffixTag;
            nameCounts[k] = nameCounts.GetValueOrDefault(k) + 1;
        }
        var nameSeen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ordered.Count; i++)
        {
            var it = ordered[i];
            string k = it.ItemId + it.SuffixTag;
            if (nameCounts[k] > 1)
            {
                int slotIdx = nameSeen.GetValueOrDefault(k) + 1;
                nameSeen[k] = slotIdx;
                ordered[i] = it with { SuffixTag = $"{it.SuffixTag} · 槽位 {slotIdx}" };
            }
        }

        return ordered;
    }

    internal static double ContainerScale(double capacity, double value) =>
        capacity >= 10.0 && value <= capacity * 2.0
            ? 100.0 / capacity
            : (Math.Abs(value - 1000.0) < 1.0 ? 0.1 : 1.0);

    internal static bool TryInventoryCount(string name, byte[] obj, ref int offset, int gap, out NumberKind kind)
    {
        kind = NumberKind.Int32;
        if (offset < 0 || offset > obj.Length - 4) return false;
        bool decoded = TryInferScalarType(name, obj, offset, gap, out kind, out bool flag, out double value);
        // The leading word may represent a boolean plus three padding bytes.
        // Never reinterpret the unlimited sentinel as a finite count.
        if (name.Equals("uses_remaining", StringComparison.OrdinalIgnoreCase) && offset <= obj.Length - 8
            && (!decoded || flag || value is 0 or 1) && obj[offset] <= 1)
        {
            int aligned = BinaryPrimitives.ReadInt32LittleEndian(obj.AsSpan(offset + 4, 4));
            if (aligned == -1) return false;
            if (aligned is >= 1 and <= 1_000_000)
            {
                offset += 4;
                kind = NumberKind.Int32;
                return true;
            }
        }
        return decoded && !flag && (kind is NumberKind.Int32 or NumberKind.Int64 or NumberKind.Float32)
            && value is >= 1 and <= 1_000_000;
    }

    internal static bool TryReadSlotCoordinates(byte[] obj, int baseOff, bool isVec2, out int x, out int y)
    {
        x = 0; y = 0;
        if (baseOff < 0 || baseOff > obj.Length - (isVec2 ? 8 : 4)) return false;
        for (int shift = 0; shift <= 4; shift += 4)
        {
            int off = baseOff + shift;
            if (isVec2)
            {
                if (off + 8 > obj.Length) continue;
                int vx = BinaryPrimitives.ReadInt32LittleEndian(obj.AsSpan(off, 4));
                int vy = BinaryPrimitives.ReadInt32LittleEndian(obj.AsSpan(off + 4, 4));
                if (vx is >= 0 and <= 64 && vy is >= 0 and <= 32)
                {
                    x = vx; y = vy;
                    return true;
                }
            }
            else
            {
                if (off + 4 > obj.Length) continue;
                int vx = BinaryPrimitives.ReadInt32LittleEndian(obj.AsSpan(off, 4));
                if (vx is >= 0 and <= 256)
                {
                    x = vx; y = 0;
                    return true;
                }
            }
        }
        return false;
    }

    static bool TryReadSmallEnumInt(byte[] obj, int baseOff, int minVal, int maxVal, out int value)
    {
        value = -1;
        for (int shift = 0; shift <= 4; shift += 4)
        {
            int off = baseOff + shift;
            if (off + 4 > obj.Length) continue;
            int v = BinaryPrimitives.ReadInt32LittleEndian(obj.AsSpan(off, 4));
            if (v >= minVal && v <= maxVal)
            {
                value = v;
                return true;
            }
        }
        return false;
    }

    static int DetectContainerTierFromHeader(byte[]? header, IMemorySource source, int ptrSize, ulong addrLimit)
    {
        if (header is null || header.Length < ptrSize * 2) return -1;
        for (int off = ptrSize; off <= header.Length - 24; off += ptrSize)
        {
            string? s = TryReadMsvcStdString(source, header, off, ptrSize, addrLimit);
            if (string.IsNullOrWhiteSpace(s) || s.Length < 4) continue;
            string low = s.ToLowerInvariant();
            if (low.Contains("quick", StringComparison.Ordinal) || low.Contains("hotbar", StringComparison.Ordinal) || low.Contains("belt", StringComparison.Ordinal))
                return 0;
            if (low.Contains("storage", StringComparison.Ordinal) || low.Contains("stash", StringComparison.Ordinal) || low.Contains("warehouse", StringComparison.Ordinal))
                return 3;
            if (low.Contains("full", StringComparison.Ordinal) || low.Contains("backpack", StringComparison.Ordinal) || low.Contains("bag", StringComparison.Ordinal))
                return 2;
        }
        return -1;
    }

    internal static (int BarTier, int PriY, int PriX, int SubOrder, int ChY, int ChX, string GroupLabel) ResolveItemBarAndSlot(
        ulong entPtr,
        Dictionary<ulong, ulong> parentOf,
        Dictionary<ulong, (bool HasWeaponOrGun, bool IsItem, int PreferredInventory, bool HasSlot, int SlotX, int SlotY, int ContainerTier)> metaByEnt,
        bool hasWeaponOrGun,
        bool isPotionOrFlask,
        int preferredInventory,
        bool hasSlot,
        int slotX,
        int slotY)
    {
        ulong parentPtr = parentOf.GetValueOrDefault(entPtr);
        if (parentPtr != 0 && metaByEnt.TryGetValue(parentPtr, out var pMeta) && (pMeta.HasWeaponOrGun || pMeta.IsItem))
        {
            // Child spell / attachment / ammo mounted inside a weapon or parent item
            int parentBar = pMeta.HasWeaponOrGun ? 0 : 1;
            int pX = pMeta.HasSlot ? pMeta.SlotX : 0;
            int pY = pMeta.HasSlot ? pMeta.SlotY : 0;
            string label = pMeta.HasWeaponOrGun
                ? (pMeta.HasSlot
                    ? $"装备武器栏 · 第 {pX + 1} 格内嵌 · 槽位 {slotX + 1}"
                    : $"装备武器内嵌 · 槽位 {slotX + 1}")
                : $"随身物品内嵌 · 槽位 {slotX + 1}";
            return (parentBar, pY, pX, 1, slotY, slotX, label);
        }

        // Check ancestor container tier (quick=0, full=2, storage=3)
        int ancestorContainer = -1;
        ulong cur = parentPtr;
        for (int hop = 0; hop < 3 && cur != 0; hop++)
        {
            if (metaByEnt.TryGetValue(cur, out var anc) && anc.ContainerTier >= 0)
            {
                ancestorContainer = anc.ContainerTier;
                break;
            }
            cur = parentOf.GetValueOrDefault(cur);
        }

        if (hasWeaponOrGun)
        {
            string label = hasSlot ? $"装备武器栏 · 第 {slotX + 1} 格" : "装备武器栏";
            return (0, slotY, slotX, 0, 0, 0, label);
        }

        if (ancestorContainer == 3)
        {
            string label = hasSlot ? $"仓库 · 第 {slotX + 1} 格" : "仓库";
            return (3, slotY, slotX, 0, 0, 0, label);
        }

        bool isQuickBar = ancestorContainer == 0 || (ancestorContainer < 0 && (preferredInventory == 0 || isPotionOrFlask));
        if (isQuickBar)
        {
            string label = hasSlot ? $"快捷物品栏 · 第 {slotX + 1} 格" : "快捷物品栏";
            return (1, slotY, slotX, 0, 0, 0, label);
        }

        string bagLabel = hasSlot
            ? (slotY > 0 ? $"背包 / 法术栏 · 第 {slotY + 1} 行第 {slotX + 1} 格" : $"背包 / 法术栏 · 第 {slotX + 1} 格")
            : "背包 / 法术栏";
        return (2, slotY, slotX, 0, 0, 0, bagLabel);
    }

    static string? TryReadMsvcStdString(IMemorySource source, byte[] obj, int off, int ptrSize, ulong addrLimit)
    {
        int ssoBytes = 16;
        int strSize = ptrSize == 4 ? 24 : 32;
        if (off < 0 || off + strSize > obj.Length) return null;

        ulong sz = ReadPtr(obj, off + ssoBytes, ptrSize);
        ulong cap = ReadPtr(obj, off + ssoBytes + ptrSize, ptrSize);
        if (sz is >= 2 and <= 96 && cap is >= 15 and <= 4096 && sz <= cap)
        {
            byte[] raw;
            if (cap <= 15)
            {
                raw = obj.AsSpan(off, (int)sz).ToArray();
            }
            else
            {
                ulong ptr = ReadPtr(obj, off, ptrSize);
                if (!IsHeapPtr(ptr, ptrSize, addrLimit)) return null;
                raw = new byte[(int)sz];
                if (!source.Read(ptr, raw, raw.Length)) return null;
            }
            if (raw.All(b => b is >= 32 and <= 126))
                return Encoding.ASCII.GetString(raw);
        }
        return null;
    }

    static bool IsCleanItemNameToken(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length is < 2 or > 64) return false;
        if (s.Contains('/') || s.Contains('\\') || s.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong ModBase, int CurOff, int MaxOff), double> DisplayScaleCache = new();

    static void ApplyDetectedDisplayScales(
        IMemorySource source,
        NativeCodeStructAnalysis code,
        int ptrSize,
        List<NativeEcsBoundField> fields)
    {
        // Identify floating-point vital pairs (cur, max) on the same component with small internal storage (<= 20.0)
        var pairSpecs = new (string[] Cur, string[] Max, string[] Related)[]
        {
            (["hp", "health"], ["max_hp", "max_health"], ["max_hp_cap"]),
            (["mana", "mp"], ["mana_max", "max_mana", "max_mp"], []),
            (["stamina"], ["max_stamina", "stamina_max"], []),
            (["shield"], ["max_shield", "shield_max"], []),
        };

        byte[]? textBuf = null;
        ulong textStart = 0;
        ulong modStart = 0;
        ulong modEnd = 0;

        foreach (var (curNames, maxNames, relatedNames) in pairSpecs)
        {
            var cur = fields.FirstOrDefault(f => !f.IsBoolean && f.Kind is NumberKind.Float32 or NumberKind.Float64
                && curNames.Contains(f.SourceName, StringComparer.OrdinalIgnoreCase));
            if (cur is null) continue;
            var max = fields.FirstOrDefault(f => !f.IsBoolean && f.Kind is NumberKind.Float32 or NumberKind.Float64
                && f.InstanceAddress == cur.InstanceAddress
                && maxNames.Contains(f.SourceName, StringComparer.OrdinalIgnoreCase));
            if (max is null) continue;

            // Read live max value; skip if already stored at standard HUD scale (> 20)
            int sz = Numbers.Size(max.Kind);
            var valBuf = new byte[sz];
            if (!source.Read(max.Address, valBuf, sz)) continue;
            double maxVal = Numbers.Decode(valBuf, max.Kind);
            if (!double.IsFinite(maxVal) || maxVal <= 0.0 || maxVal > 20.0) continue;

            var cacheKey = (code.ModuleBase, cur.OffsetBytes, max.OffsetBytes);
            if (!DisplayScaleCache.TryGetValue(cacheKey, out double detectedScale))
            {
                if (textBuf is null)
                {
                    (modStart, modEnd) = ResolveCodeAddressBounds(source, code);
                    modStart = code.ModuleBase;
                    textStart = code.ModuleBase + 0x1000UL;
                    int readBytes = (int)Math.Min(16L * 1024 * 1024, Math.Max(0L, (long)(modEnd - textStart)));
                    textBuf = readBytes > 0 ? ReadSectionBestEffort(source, textStart, readBytes) : [];
                }

                detectedScale = textBuf.Length >= 32
                    ? DetectPairedDisplayMultiplier(source, textBuf, textStart, modStart, modEnd, ptrSize,
                        cur.OffsetBytes, max.OffsetBytes, maxVal, fieldIsDouble: cur.Kind == NumberKind.Float64)
                    : 1.0;
                DisplayScaleCache.TryAdd(cacheKey, detectedScale);
            }

            if (detectedScale >= 2.0 && detectedScale <= 1000.0)
            {
                for (int i = 0; i < fields.Count; i++)
                {
                    var f = fields[i];
                    if (f.InstanceAddress != cur.InstanceAddress) continue;
                    if (f.OffsetBytes == cur.OffsetBytes || f.OffsetBytes == max.OffsetBytes
                        || relatedNames.Contains(f.SourceName, StringComparer.OrdinalIgnoreCase))
                    {
                        fields[i] = f with { EditScale = detectedScale };
                    }
                }
            }
        }
    }

    static byte[] ReadSectionBestEffort(IMemorySource source, ulong startAddr, int totalBytes)
    {
        var result = new byte[totalBytes];
        const int chunk = 65536;
        var tmp = new byte[chunk];
        for (int off = 0; off < totalBytes; off += chunk)
        {
            int len = Math.Min(chunk, totalBytes - off);
            if (source.Read(startAddr + (ulong)off, tmp, len))
                Buffer.BlockCopy(tmp, 0, result, off, len);
        }
        return result;
    }

    /// <summary>
    /// Scans compiled x86/x64 .text bytes for a constant floating-point multiplier K (2..1000, integer-valued)
    /// applied to BOTH [reg + curOffset] and [reg + maxOffset] within 512 bytes of each other.
    /// Zero game-specific hardcodes: requires strict dual-offset pair consensus in compiled HUD/formatting code.
    /// </summary>
    internal static double DetectPairedDisplayMultiplier(
        IMemorySource source,
        byte[] text,
        ulong textStart,
        ulong modStart,
        ulong modEnd,
        int ptrSize,
        int curOffset,
        int maxOffset,
        double liveMaxValue,
        bool fieldIsDouble = true)
    {
        var hits = new List<(int CodeOff, int FieldOff, int ScaleInt)>();
        var constCache = new Dictionary<(ulong Addr, bool IsDouble), double>();
        var cbuf = new byte[8];

        bool TryReadCleanScale(ulong addr, bool isDouble, out int scaleInt)
        {
            scaleInt = 0;
            if (addr < modStart || addr + (ulong)(isDouble ? 8 : 4) > modEnd) return false;
            var key = (addr, isDouble);
            if (!constCache.TryGetValue(key, out double val))
            {
                int sz = isDouble ? 8 : 4;
                if (!source.Read(addr, cbuf, sz))
                {
                    constCache[key] = double.NaN;
                    return false;
                }
                val = isDouble
                    ? BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(cbuf.AsSpan(0, 8)))
                    : BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(cbuf.AsSpan(0, 4)));
                constCache[key] = val;
            }
            if (!double.IsFinite(val) || val < 2.0 || val > 1000.0) return false;
            double rounded = Math.Round(val);
            if (Math.Abs(val - rounded) > 1e-4) return false;
            double displayedMax = liveMaxValue * rounded;
            if (displayedMax < 10.0 || displayedMax > 100_000.0) return false;
            scaleInt = (int)rounded;
            return true;
        }

        static bool TryMatchSseGlobalOp(byte[] buf, int idx, ulong textStart, int ptrSize, byte expectedOp, out ulong targetAddr, out bool isDouble, out int insnLen)
        {
            targetAddr = 0;
            isDouble = false;
            insnLen = 0;
            if (idx + 9 >= buf.Length) return false;
            byte pfx = buf[idx];
            if (pfx is not (0xF2 or 0xF3)) return false;
            isDouble = pfx == 0xF2;
            int p = idx + 1;
            if (ptrSize == 8 && (buf[p] & 0xF0) == 0x40) p++; // optional REX prefix on x64
            if (buf[p] != 0x0F || buf[p + 1] != expectedOp) return false;
            byte modrm = buf[p + 2];
            if ((modrm & 0xC7) != 0x05) return false; // [abs32] on x86, [rip+disp32] on x64
            int dispOff = p + 3;
            insnLen = (dispOff + 4) - idx;
            if (ptrSize == 4)
            {
                targetAddr = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(dispOff, 4));
            }
            else
            {
                int rel = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(dispOff, 4));
                long nextRip = (long)(textStart + (ulong)(idx + insnLen)) + rel;
                if (nextRip <= 0) return false;
                targetAddr = (ulong)nextRip;
            }
            return true;
        }

        static bool TryMatchSseFieldOp(byte[] buf, int idx, int ptrSize, byte expectedPfx, byte expectedOp, int curOff, int maxOff, out int matchedFieldOff, out int insnLen)
        {
            matchedFieldOff = -1;
            insnLen = 0;
            if (idx + 8 >= buf.Length) return false;
            if (buf[idx] != expectedPfx) return false;
            int p = idx + 1;
            if (ptrSize == 8 && (buf[p] & 0xF0) == 0x40) p++;
            if (buf[p] != 0x0F || buf[p + 1] != expectedOp) return false;
            byte modrm = buf[p + 2];
            int mod = modrm & 0xC0;
            int rm = modrm & 0x07;
            int dispPos = p + 3 + (rm == 4 ? 1 : 0); // skip SIB byte if rm == 4
            if (mod == 0x40)
            {
                if (dispPos >= buf.Length) return false;
                int disp = (sbyte)buf[dispPos];
                if (disp == curOff || disp == maxOff)
                {
                    matchedFieldOff = disp;
                    insnLen = (dispPos + 1) - idx;
                    return true;
                }
            }
            else if (mod == 0x80)
            {
                if (dispPos + 4 > buf.Length) return false;
                int disp = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(dispPos, 4));
                if (disp == curOff || disp == maxOff)
                {
                    matchedFieldOff = disp;
                    insnLen = (dispPos + 4) - idx;
                    return true;
                }
            }
            return false;
        }

        byte fieldPfx = fieldIsDouble ? (byte)0xF2 : (byte)0xF3;
        int limit = text.Length - 12;
        for (int i = 0; i < limit; i++)
        {
            byte b = text[i];
            if (b is not (0xF2 or 0xF3)) continue;

            // Pattern A: movss/movsd xmm, [const]  ...within 24 bytes...  mulss/mulsd xmm, [reg + off]
            if (TryMatchSseGlobalOp(text, i, textStart, ptrSize, 0x10, out ulong cAddr, out bool isDbl, out int lenA))
            {
                int scanEnd = Math.Min(limit, i + lenA + 24);
                for (int j = i + lenA; j < scanEnd; j++)
                {
                    if (TryMatchSseFieldOp(text, j, ptrSize, fieldPfx, 0x59, curOffset, maxOffset, out int fOff, out _))
                    {
                        if (TryReadCleanScale(cAddr, isDbl, out int k))
                            hits.Add((i, fOff, k));
                        break;
                    }
                }
                continue;
            }

            // Pattern B: movss/movsd xmm, [reg + off]  ...within 24 bytes...  mulss/mulsd xmm, [const]
            if (TryMatchSseFieldOp(text, i, ptrSize, fieldPfx, 0x10, curOffset, maxOffset, out int fOffB, out int lenB))
            {
                int scanEnd = Math.Min(limit, i + lenB + 24);
                for (int j = i + lenB; j < scanEnd; j++)
                {
                    if (TryMatchSseGlobalOp(text, j, textStart, ptrSize, 0x59, out ulong cAddrB, out bool isDblB, out _))
                    {
                        if (TryReadCleanScale(cAddrB, isDblB, out int k))
                            hits.Add((i, fOffB, k));
                        break;
                    }
                }
            }
        }

        if (hits.Count < 2) return 1.0;

        // Require strict pair consensus: BOTH curOffset and maxOffset multiplied by the EXACT same constant K within 512 bytes!
        var pairedVotes = new Dictionary<int, int>();
        var totalVotes = new Dictionary<int, int>();
        foreach (var h in hits)
            totalVotes[h.ScaleInt] = totalVotes.GetValueOrDefault(h.ScaleInt) + 1;

        for (int a = 0; a < hits.Count; a++)
        {
            if (hits[a].FieldOff != curOffset) continue;
            for (int b = 0; b < hits.Count; b++)
            {
                if (hits[b].FieldOff != maxOffset || hits[b].ScaleInt != hits[a].ScaleInt) continue;
                if (Math.Abs(hits[a].CodeOff - hits[b].CodeOff) <= 512)
                    pairedVotes[hits[a].ScaleInt] = pairedVotes.GetValueOrDefault(hits[a].ScaleInt) + 1;
            }
        }

        if (pairedVotes.Count == 0) return 1.0;

        int winnerK = pairedVotes
            .OrderByDescending(kv => kv.Value)
            .ThenByDescending(kv => totalVotes.GetValueOrDefault(kv.Key))
            .ThenBy(kv => Math.Abs(liveMaxValue * kv.Key - 100.0))
            .First()
            .Key;
        return winnerK;
    }

    static List<(NativeRttiClassInfo Cls, ulong CompAddr)> CollectComponentsForEntity(
        List<ParsedComponentPool> pools,
        ulong entityPtr)
    {
        var list = new List<(NativeRttiClassInfo, ulong)>();
        var seenAddrs = new HashSet<ulong>();
        foreach (var pool in pools)
        {
            int n = Math.Min(pool.Owners.Length, pool.Components.Length);
            for (int i = 0; i < n; i++)
            {
                if (pool.Owners[i] == entityPtr && pool.Components[i] != 0 && seenAddrs.Add(pool.Components[i]))
                    list.Add((pool.ComponentClass, pool.Components[i]));
            }
        }
        return list;
    }

    static List<ParsedComponentPool> TryParseComponentManagerTable(
        IMemorySource source,
        byte[] tableBuf,
        int count,
        int ptrSize,
        ulong addrLimit,
        Dictionary<ulong, NativeRttiClassInfo> byVftable)
    {
        var pools = new List<ParsedComponentPool>();
        var mgrBuf = new byte[0x80];
        var vptrBuf = new byte[8];
        int checkedNonNull = 0;

        for (int i = 0; i < count; i++)
        {
            ulong mgrPtr = ReadPtr(tableBuf, i * ptrSize, ptrSize);
            if (!IsHeapPtr(mgrPtr, ptrSize, addrLimit)) continue;
            checkedNonNull++;
            if (checkedNonNull > 24 && pools.Count == 0) break; // Fail fast if not a ComponentManager table

            if (!source.Read(mgrPtr, mgrBuf, mgrBuf.Length)) continue;

            // Collect all valid vector<(ptr)> candidates inside this ComponentManager
            var vecs = new List<(int Off, ulong Beg, int Len)>();
            for (int off = ptrSize; off <= mgrBuf.Length - ptrSize * 2; off += ptrSize)
            {
                ulong beg = ReadPtr(mgrBuf, off, ptrSize);
                ulong end = ReadPtr(mgrBuf, off + ptrSize, ptrSize);
                if (!IsValidVectorRange(beg, end, ptrSize, addrLimit, minItems: 1, maxItems: MaxEntityListScan))
                    continue;
                int len = (int)((end - beg) / (ulong)ptrSize);
                vecs.Add((off, beg, len));
            }
            if (vecs.Count < 2) continue;

            // Find the component-pointer vector (non-null elements start with a known RTTI vftable)
            (int Off, ulong[] Ptrs, NativeRttiClassInfo Cls, int Active)? compVec = null;
            foreach (var v in vecs)
            {
                var buf = new byte[v.Len * ptrSize];
                if (!source.Read(v.Beg, buf, buf.Length)) continue;
                var ptrs = new ulong[v.Len];
                NativeRttiClassInfo? matchedCls = null;
                int active = 0;
                int validRtti = 0;
                int nonNullSampled = 0;

                for (int k = 0; k < v.Len; k++)
                {
                    ulong p = ReadPtr(buf, k * ptrSize, ptrSize);
                    if (p == 0) continue;
                    if (!IsHeapPtr(p, ptrSize, addrLimit)) { nonNullSampled++; continue; }
                    ptrs[k] = p;
                    active++;
                    if (nonNullSampled < 6)
                    {
                        nonNullSampled++;
                        if (source.Read(p, vptrBuf, ptrSize))
                        {
                            ulong vp = ReadPtr(vptrBuf, 0, ptrSize);
                            if (byVftable.TryGetValue(vp, out var cls) && !IsProcessorOrSystemClass(cls.ClassName))
                            {
                                matchedCls ??= cls;
                                validRtti++;
                            }
                        }
                    }
                }

                if (matchedCls is not null && validRtti > 0 && validRtti * 2 >= nonNullSampled)
                {
                    compVec = (v.Off, ptrs, matchedCls, active);
                    break;
                }
            }

            if (compVec is null) continue;

            // Find the parallel owner Entity* vector: same active alignment (owners[k] is a valid non-component heap pointer wherever comps[k] != 0)
            ulong[]? bestOwners = null;
            int bestAligned = 0;
            foreach (var v in vecs)
            {
                if (v.Off == compVec.Value.Off) continue;
                if (v.Len < compVec.Value.Ptrs.Length) continue;
                if (v.Len > compVec.Value.Ptrs.Length * 4 + 16) continue;

                var buf = new byte[v.Len * ptrSize];
                if (!source.Read(v.Beg, buf, buf.Length)) continue;
                var owners = new ulong[v.Len];
                int aligned = 0;
                int mismatch = 0;
                int n = Math.Min(v.Len, compVec.Value.Ptrs.Length);
                for (int k = 0; k < n; k++)
                {
                    ulong o = ReadPtr(buf, k * ptrSize, ptrSize);
                    owners[k] = o;
                    if (compVec.Value.Ptrs[k] != 0)
                    {
                        if (IsHeapPtr(o, ptrSize, addrLimit) && o != compVec.Value.Ptrs[k])
                            aligned++;
                        else
                            mismatch++;
                    }
                }
                if (aligned > 0 && mismatch == 0 && aligned > bestAligned)
                {
                    // Confirm at least one owner is NOT a component vtable
                    ulong sampleOwner = 0;
                    for (int k = 0; k < n; k++)
                    {
                        if (compVec.Value.Ptrs[k] != 0 && owners[k] != 0) { sampleOwner = owners[k]; break; }
                    }
                    if (sampleOwner != 0 && source.Read(sampleOwner, vptrBuf, ptrSize))
                    {
                        ulong ovp = ReadPtr(vptrBuf, 0, ptrSize);
                        if (!byVftable.ContainsKey(ovp))
                        {
                            bestAligned = aligned;
                            bestOwners = owners;
                        }
                    }
                }
            }

            if (bestOwners is not null)
            {
                pools.Add(new ParsedComponentPool(mgrPtr, compVec.Value.Cls, bestOwners, compVec.Value.Ptrs, compVec.Value.Active));
            }
        }

        return pools;
    }

    static void TryCollectEntityList(
        IMemorySource source,
        byte[] vecBuf,
        int count,
        int ptrSize,
        ulong addrLimit,
        Dictionary<ulong, NativeRttiClassInfo> byVftable,
        Dictionary<uint, ulong> entityIdToPtr,
        HashSet<ulong> entityPtrSet)
    {
        var hdr = new byte[16];
        int valid = 0;
        int checkedCount = 0;
        uint prevId = 0;
        int monotonic = 0;

        for (int i = 0; i < Math.Min(count, 16); i++)
        {
            ulong p = ReadPtr(vecBuf, i * ptrSize, ptrSize);
            if (!IsHeapPtr(p, ptrSize, addrLimit)) continue;
            checkedCount++;
            if (!source.Read(p, hdr, hdr.Length)) continue;
            ulong firstWord = ReadPtr(hdr, 0, ptrSize);
            if (byVftable.ContainsKey(firstWord)) return; // Component list, not plain Entity list
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0, 4));
            if (id is >= 1 and <= 1_000_000)
            {
                valid++;
                if (id > prevId) monotonic++;
                prevId = id;
            }
        }

        if (checkedCount < 3 || valid * 2 < checkedCount || monotonic < 2) return;

        for (int i = 0; i < count; i++)
        {
            ulong p = ReadPtr(vecBuf, i * ptrSize, ptrSize);
            if (!IsHeapPtr(p, ptrSize, addrLimit)) continue;
            if (!source.Read(p, hdr, 8)) continue;
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0, 4));
            if (id is >= 1 and <= 10_000_000)
            {
                entityIdToPtr.TryAdd(id, p);
                entityPtrSet.Add(p);
            }
        }
    }

    static int ScoreEntityPlayerString(IMemorySource source, ulong entPtr, int ptrSize, ulong addrLimit)
    {
        var buf = new byte[0x80];
        if (!source.Read(entPtr, buf, buf.Length)) return 0;

        int score = ScoreStringBytes(buf);
        // Check 1-level char* pointers inside the entity header (e.g. std::string heap pointer at +0x14)
        var sbuf = new byte[64];
        for (int off = 4; off <= buf.Length - ptrSize; off += ptrSize)
        {
            ulong p = ReadPtr(buf, off, ptrSize);
            if (!IsHeapPtr(p, ptrSize, addrLimit)) continue;
            if (!source.Read(p, sbuf, sbuf.Length)) continue;
            int nul = Array.IndexOf(sbuf, (byte)0);
            int len = nul >= 0 ? nul : sbuf.Length;
            if (len is < 4 or > 60) continue;
            bool ascii = true;
            for (int k = 0; k < len; k++)
            {
                if (sbuf[k] is < 32 or > 126) { ascii = false; break; }
            }
            if (!ascii) continue;
            string s = Encoding.ASCII.GetString(sbuf, 0, len);
            score = Math.Max(score, ScoreEntityNameText(s));
        }

        return score;
    }

    static int ScoreStringBytes(byte[] buf)
    {
        int best = 0;
        int start = -1;
        for (int i = 0; i <= buf.Length; i++)
        {
            bool printable = i < buf.Length && buf[i] is >= 32 and <= 126;
            if (printable)
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                int len = i - start;
                if (len >= 5)
                {
                    string s = Encoding.ASCII.GetString(buf, start, len);
                    best = Math.Max(best, ScoreEntityNameText(s));
                }
                start = -1;
            }
        }
        return best;
    }

    static int ScoreEntityNameText(string text)
    {
        string low = text.ToLowerInvariant();
        if (!low.Contains("player", StringComparison.Ordinal)
            && !low.Contains("hero", StringComparison.Ordinal)
            && !low.Contains("protagonist", StringComparison.Ordinal))
            return 0;
        if (low.Contains("stats", StringComparison.Ordinal)
            || low.Contains("spawner", StringComparison.Ordinal)
            || low.Contains("camera", StringComparison.Ordinal)
            || low.Contains("ghost", StringComparison.Ordinal)
            || low.Contains("corpse", StringComparison.Ordinal)
            || low.Contains("dummy", StringComparison.Ordinal))
            return -4;
        if (low.Equals("player", StringComparison.Ordinal)
            || low.EndsWith(":player", StringComparison.Ordinal)
            || low.EndsWith("/player", StringComparison.Ordinal)
            || low.Contains("player_unit", StringComparison.Ordinal))
            return 6;
        return 3;
    }

    static void DecodeBlueprintFields(
        IMemorySource source,
        NativeRttiClassInfo cls,
        ulong instAddr,
        NativeStructBlueprint bp,
        int ptrSize,
        ulong ownerEntAddr,
        bool isEquippedItem,
        List<NativeEcsBoundField> output,
        HashSet<uint>? equippedIdsOut)
    {
        if (!VerifyVptr(source, instAddr, cls.VftableAddress, ptrSize)) return;

        var sorted = bp.Fields
            .GroupBy(f => f.OffsetBytes)
            .Select(g => g.OrderByDescending(x => x.IsLikelyGameplay).First())
            .OrderBy(f => f.OffsetBytes)
            .ToList();
        if (sorted.Count == 0) return;

        int readLen = Math.Min(MaxComponentObjBytes, Math.Max(0x80, sorted[^1].OffsetBytes + 16));
        var obj = new byte[readLen];
        if (!source.Read(instAddr, obj, obj.Length)) return;

        string leafComp = cls.ClassName;
        int sep = leafComp.LastIndexOf("::", StringComparison.Ordinal);
        if (sep >= 0) leafComp = leafComp[(sep + 2)..];

        // Extract active equipped item entity ID if present (e.g. mActualActiveItem)
        if (equippedIdsOut is not null)
        {
            foreach (var f in sorted)
            {
                if (f.OffsetBytes + 4 > obj.Length) continue;
                string low = f.FieldName.ToLowerInvariant();
                if (low.Contains("activeitem", StringComparison.Ordinal)
                    || low.Contains("equippeditem", StringComparison.Ordinal)
                    || low.Contains("selecteditem", StringComparison.Ordinal)
                    || low.Contains("activeweapon", StringComparison.Ordinal)
                    || low.Contains("currentweapon", StringComparison.Ordinal)
                    || low.Contains("helditem", StringComparison.Ordinal))
                {
                    uint eid = BinaryPrimitives.ReadUInt32LittleEndian(obj.AsSpan(f.OffsetBytes, 4));
                    if (eid is >= 1 and <= 10_000_000)
                        equippedIdsOut.Add(eid);
                }
            }
        }

        for (int i = 0; i < sorted.Count; i++)
        {
            var f = sorted[i];
            if (f.OffsetBytes < ptrSize || f.OffsetBytes + 1 > obj.Length) continue;
            if (f.IsLikelyInternalNoise || IsNonScalarFieldName(f.FieldName)) continue;

            int gap = i + 1 < sorted.Count ? sorted[i + 1].OffsetBytes - f.OffsetBytes : 4;
            if (gap <= 0) continue;

            if (!TryInferScalarType(f.FieldName, obj, f.OffsetBytes, gap, out var kind, out bool isBool, out double numericVal))
                continue;

            int priority = ScoreEcsFieldPriority(leafComp, f.FieldName, isEquippedItem, f.IsLikelyGameplay, numericVal);
            if (priority <= 0) continue;

            string group = isEquippedItem ? $"当前装备 · {leafComp}" : leafComp;
            output.Add(new NativeEcsBoundField(
                ComponentClassName: leafComp,
                FieldName: f.FieldName,
                SourceName: NormalizeSourceName(f.FieldName),
                OffsetBytes: f.OffsetBytes,
                Address: instAddr + (ulong)f.OffsetBytes,
                Kind: kind,
                IsBoolean: isBool,
                InstanceAddress: instAddr,
                VftableAddress: cls.VftableAddress,
                PointerWidthBytes: ptrSize,
                OwnerEntityAddress: ownerEntAddr,
                IsEquippedItem: isEquippedItem,
                PriorityScore: priority,
                GroupLabel: group));
        }
    }

    internal static bool TryInferScalarType(
        string fieldName,
        byte[] obj,
        int offset,
        int gap,
        out NumberKind kind,
        out bool isBoolean,
        out double numericValue)
    {
        kind = NumberKind.Int32;
        isBoolean = false;
        numericValue = 0;

        if (offset < 0 || offset >= obj.Length) return false;
        string low = fieldName.ToLowerInvariant();
        bool boolHint = HasBoolNameHint(fieldName, low);

        // 1-byte bool or padded bool with clear boolean name
        if (gap == 1 || (boolHint && gap is >= 1 and <= 8))
        {
            byte b = obj[offset];
            if (b > 1)
            {
                if (gap == 1) return false;
            }
            else if (gap == 1 || (offset + 4 <= obj.Length && obj[offset + 1] == 0 && obj[offset + 2] == 0 && obj[offset + 3] == 0))
            {
                kind = NumberKind.Byte;
                isBoolean = true;
                numericValue = b;
                return true;
            }
            else if (boolHint && gap >= 4 && offset + 4 <= obj.Length)
            {
                // Padded struct bool (e.g. `bool never_reload; /* 7 bytes uninitialized padding */`)
                kind = NumberKind.Byte;
                isBoolean = true;
                numericValue = b;
                return true;
            }
        }

        // Skip obvious std::string / std::vector / embedded structs (gap >= 24)
        if (gap >= 24)
        {
            // Only allow if strongly named core scalar AND live bytes clearly decode as clean finite float/double
            if (!IsHighPriorityCoreName(low)) return false;
        }

        bool floatHint = HasFloatNameHint(low);
        bool intHint = HasIntNameHint(low);

        // 8-byte Float64 / Int64
        if (gap == 8 && offset + 8 <= obj.Length)
        {
            long lv = BinaryPrimitives.ReadInt64LittleEndian(obj.AsSpan(offset, 8));
            double dv = BitConverter.Int64BitsToDouble(lv);
            bool looksDouble = double.IsFinite(dv) && dv != 0
                && Math.Abs(dv) >= 1e-5 && Math.Abs(dv) <= 1e9
                && Math.Abs(lv) > 100_000L;
            if (looksDouble || (lv == 0 && floatHint && !intHint))
            {
                kind = NumberKind.Float64;
                numericValue = dv;
                return true;
            }
            if (Math.Abs(lv) <= 10_000_000_000L && !looksDouble)
            {
                kind = NumberKind.Int64;
                numericValue = lv;
                return true;
            }
            // Fall through to 4-byte probe if the 8-byte gap is a 4-byte field + 4-byte padding/unrelated field
        }

        if (offset + 4 > obj.Length) return false;

        int iv = BinaryPrimitives.ReadInt32LittleEndian(obj.AsSpan(offset, 4));
        float fv = BitConverter.Int32BitsToSingle(iv);

        bool looksFloat = float.IsFinite(fv) && fv != 0
            && Math.Abs(fv) >= 1e-4f && Math.Abs(fv) <= 1e7f
            && Math.Abs(iv) > 100_000;

        if (looksFloat)
        {
            kind = NumberKind.Float32;
            numericValue = fv;
            return true;
        }

        if (iv == 0 && floatHint && !intHint)
        {
            kind = NumberKind.Float32;
            numericValue = 0;
            return true;
        }

        if (Math.Abs(iv) <= 50_000_000)
        {
            kind = NumberKind.Int32;
            numericValue = iv;
            return true;
        }

        return false;
    }

    static bool IsNonScalarFieldName(string fieldName)
    {
        string low = fieldName.ToLowerInvariant();
        if (low.Length < 2) return true;
        foreach (string sfx in NonScalarFieldSuffixes)
        {
            if (low.EndsWith(sfx, StringComparison.Ordinal)) return true;
        }
        if (low.Contains("ragdoll", StringComparison.Ordinal)
            || low.Contains("particle", StringComparison.Ordinal)
            || low.Contains("sprite", StringComparison.Ordinal)
            || low.Contains("audio", StringComparison.Ordinal)
            || low.Contains("sound", StringComparison.Ordinal)
            || low.Contains("shader", StringComparison.Ordinal)
            || low.Contains("texture", StringComparison.Ordinal)
            || low.Contains("prev", StringComparison.Ordinal)
            || low.Contains("_old", StringComparison.Ordinal)
            || low.Contains("buffered", StringComparison.Ordinal)
            || low.Contains("smoothed", StringComparison.Ordinal)
            || low.Contains("lerp", StringComparison.Ordinal)
            || low.Contains("cam", StringComparison.Ordinal)
            || low.Contains("drunken", StringComparison.Ordinal)
            || low.Contains("stoned", StringComparison.Ordinal)
            || low.Contains("eating_area", StringComparison.Ordinal)
            || low.Contains("liquids", StringComparison.Ordinal)
            || low.Contains("telekinesis", StringComparison.Ordinal)
            || low.Contains("frames_not_in", StringComparison.Ordinal)
            || low.Contains("mframesonground", StringComparison.Ordinal)
            || low.Contains("lastmaxhpchange", StringComparison.Ordinal)
            || low.Contains("hpbeforelast", StringComparison.Ordinal))
            return true;
        return false;
    }

    static bool HasBoolNameHint(string fieldName, string low)
    {
        foreach (string exact in BoolNameExactOrSuffix)
        {
            if (fieldName.Equals(exact, StringComparison.OrdinalIgnoreCase)
                || low.EndsWith(exact.ToLowerInvariant(), StringComparison.Ordinal))
                return true;
        }
        foreach (string p in BoolNamePrefixes)
        {
            if (low.StartsWith(p, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    static bool HasFloatNameHint(string low)
    {
        foreach (string tok in FloatNameTokens)
        {
            if (low.Equals(tok, StringComparison.Ordinal)
                || low.StartsWith(tok + "_", StringComparison.Ordinal)
                || low.EndsWith("_" + tok, StringComparison.Ordinal)
                || low.Contains("_" + tok + "_", StringComparison.Ordinal)
                || low.Contains(tok, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    static bool HasIntNameHint(string low)
    {
        foreach (string tok in IntNameTokens)
        {
            if (low.Equals(tok, StringComparison.Ordinal)
                || low.EndsWith("_" + tok, StringComparison.Ordinal)
                || low.StartsWith(tok + "_", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    static bool IsHighPriorityCoreName(string low)
        => low is "hp" or "max_hp" or "health" or "max_health" or "money" or "gold"
            or "mana" or "mana_max" or "mana_charge_speed"
            or "mflyingtimeleft" or "fly_time_max" or "air_in_lungs" or "air_in_lungs_max";

    static string NormalizeSourceName(string fieldName)
    {
        // Strip leading Hungarian `m` prefix on camelCase member names (e.g. `mFlyingTimeLeft` -> `flyingTimeLeft`)
        if (fieldName.Length >= 3 && fieldName[0] == 'm' && char.IsAsciiLetterUpper(fieldName[1]))
            return char.ToLowerInvariant(fieldName[1]) + fieldName[2..];
        return fieldName;
    }

    static int ScoreEcsFieldPriority(string compLeaf, string fieldName, bool isEquippedItem, bool isLikelyGameplay, double value)
    {
        string low = fieldName.ToLowerInvariant();
        string norm = NormalizeSourceName(fieldName).ToLowerInvariant();
        string compLow = compLeaf.ToLowerInvariant();

        // Filter out non-gameplay plumbing components
        if (compLow.Contains("audio", StringComparison.Ordinal)
            || compLow.Contains("sprite", StringComparison.Ordinal)
            || compLow.Contains("particle", StringComparison.Ordinal)
            || compLow.Contains("hitbox", StringComparison.Ordinal)
            || compLow.Contains("hotspot", StringComparison.Ordinal)
            || compLow.Contains("light", StringComparison.Ordinal)
            || compLow.Contains("verlet", StringComparison.Ordinal)
            || compLow.Contains("physics", StringComparison.Ordinal)
            || compLow.Contains("collision", StringComparison.Ordinal)
            || compLow.Contains("streaming", StringComparison.Ordinal)
            || compLow.Contains("tracker", StringComparison.Ordinal)
            || compLow.Contains("log", StringComparison.Ordinal)
            || compLow.Contains("gui", StringComparison.Ordinal)
            || compLow.Contains("uiinfo", StringComparison.Ordinal)
            || compLow.Contains("transform", StringComparison.Ordinal)
            || compLow.Contains("controls", StringComparison.Ordinal)
            || compLow.Contains("genome", StringComparison.Ordinal)
            || compLow.Contains("lua", StringComparison.Ordinal)
            || compLow.Contains("liquiddisplacer", StringComparison.Ordinal)
            || compLow.Contains("materialareachecker", StringComparison.Ordinal)
            || compLow.Contains("materialsucker", StringComparison.Ordinal))
            return 0;

        if (norm is "hp" or "health") return 120;
        if (norm is "max_hp" or "max_health") return 115;
        if (norm is "money" or "gold" or "cash" or "coins" or "currency") return 112;
        if (norm is "mana") return 110;
        if (norm is "mana_max" or "max_mana") return 105;
        if (norm is "flyingtimeleft" or "fly_time_left") return 108;
        if (norm is "fly_time_max" or "max_fly_time") return 102;
        if (norm is "mana_charge_speed") return 98;
        if (norm is "air_in_lungs" or "oxygen") return 95;
        if (norm is "air_in_lungs_max" or "max_oxygen") return 92;
        if (norm is "fly_recharge_spd" or "fly_recharge_spd_ground" or "flying_needs_recharge") return 88;
        if (norm is "never_reload" or "cooldown_frames" or "reload_frames_left" or "mreloadframesleft") return 86;
        if (norm is "invincibility_frames" or "falling_damages" or "materials_damage" or "critical_damage_resistance") return 84;
        if (norm is "fly_speed_max_up" or "fly_speed_mult" or "velocity_max_x" or "jump_velocity_y" or "run_velocity") return 80;
        if (norm is "money_spent" or "max_hp_cap" or "gun_level" or "ammo_left" or "mammoleft") return 72;

        if (isEquippedItem && !isLikelyGameplay) return 0;
        if (isLikelyGameplay && value != 0) return 50;
        if (isLikelyGameplay) return 35;
        return 0;
    }

    static bool IsValidVectorRange(ulong beg, ulong end, int ptrSize, ulong addrLimit, int minItems, int maxItems)
    {
        if (!IsHeapPtr(beg, ptrSize, addrLimit) || end <= beg || end >= addrLimit) return false;
        ulong bytes = end - beg;
        if (bytes % (ulong)ptrSize != 0) return false;
        ulong count = bytes / (ulong)ptrSize;
        return count >= (ulong)minItems && count <= (ulong)maxItems;
    }

    static bool IsHeapPtr(ulong ptr, int ptrSize, ulong addrLimit)
        => ptr >= 0x10000UL && ptr < addrLimit && (ptr % (ulong)ptrSize) == 0;

    static ulong ReadPtr(byte[] buf, int offset, int ptrSize)
        => ptrSize == 4
            ? BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(offset, 4))
            : BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(offset, 8));

    static bool VerifyVptr(IMemorySource source, ulong instanceAddress, ulong expectedVftable, int ptrWidth)
    {
        var buf = new byte[ptrWidth];
        if (!source.Read(instanceAddress, buf, ptrWidth)) return false;
        return ReadPtr(buf, 0, ptrWidth) == expectedVftable;
    }
}
