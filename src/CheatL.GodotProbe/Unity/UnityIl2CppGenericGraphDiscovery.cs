// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using CheatL.Core;
using static CheatL.GodotProbe.Unity.UnityMonoRuntimeDiscovery;

namespace CheatL.GodotProbe.Unity;

internal static partial class UnityIl2CppRuntimeDiscovery
{
    const byte MonoTypeVar = 0x13;

    /// <summary>
    /// Ranks child object references on live singletons and player entities so core survival,
    /// stat, currency, and inventory modules always expand ahead of peripheral AI/social/visual
    /// sub-modules when bounded per-node expansion budgets apply.
    /// </summary>
    internal static int ScoreIl2CppChildPriority(string fieldName, string childClsName)
    {
        string fLow = fieldName.TrimStart('_').ToLowerInvariant();
        string cLow = childClsName.ToLowerInvariant();
        string both = fLow + " " + cLow;

        if (both.Contains("cutscene", StringComparison.Ordinal) || both.Contains("social", StringComparison.Ordinal)
            || both.Contains("crime", StringComparison.Ordinal) || both.Contains("cognition", StringComparison.Ordinal)
            || both.Contains("routine", StringComparison.Ordinal) || both.Contains("dialogue", StringComparison.Ordinal)
            || both.Contains("skeleton", StringComparison.Ordinal) || both.Contains("animat", StringComparison.Ordinal)
            || both.Contains("perception", StringComparison.Ordinal) || both.Contains("terrain", StringComparison.Ordinal)
            || both.Contains("firefly", StringComparison.Ordinal) || both.Contains("instrument", StringComparison.Ordinal)
            || both.Contains("torch", StringComparison.Ordinal) || both.Contains("teleport", StringComparison.Ordinal)
            || both.Contains("loader", StringComparison.Ordinal) || both.Contains("callback", StringComparison.Ordinal)
            || both.Contains("event", StringComparison.Ordinal) || both.Contains("prefab", StringComparison.Ordinal)
            || both.Contains("gizmo", StringComparison.Ordinal) || both.Contains("look", StringComparison.Ordinal)
            || both.Contains("collider", StringComparison.Ordinal) || both.Contains("rigidbody", StringComparison.Ordinal)
            || both.Contains("render", StringComparison.Ordinal) || both.Contains("visual", StringComparison.Ordinal)
            || both.Contains("audio", StringComparison.Ordinal) || both.Contains("sound", StringComparison.Ordinal)
            || both.Contains("camera", StringComparison.Ordinal)
            || both.Contains("objectpool", StringComparison.Ordinal) || both.Contains("poolmanager", StringComparison.Ordinal)
            || both.Contains("poolmgr", StringComparison.Ordinal) || both.Contains("bulletpool", StringComparison.Ordinal)
            || both.Contains("enemypool", StringComparison.Ordinal) || both.Contains("fxpool", StringComparison.Ordinal)
            || both.Contains("vfxpool", StringComparison.Ordinal) || both.Contains("particlepool", StringComparison.Ordinal)
            || both.Contains("audiopool", StringComparison.Ordinal) || both.Contains("prefabpool", StringComparison.Ordinal)
            || both.Contains("spawnpool", StringComparison.Ordinal) || both.Contains("memorypool", StringComparison.Ordinal)
            || both.Contains("gui", StringComparison.Ordinal) || both.Contains("aimodule", StringComparison.Ordinal)
            || both.Contains("aiactor", StringComparison.Ordinal) || both.Contains("interaction", StringComparison.Ordinal)
            || both.Contains("alignment", StringComparison.Ordinal) || fLow.Contains("request", StringComparison.Ordinal)
            || cLow.Contains("fpscounter", StringComparison.Ordinal) || cLow.Contains("framecounter", StringComparison.Ordinal)
            || cLow.Contains("eventparams", StringComparison.Ordinal) || cLow.Contains("abilityparams", StringComparison.Ordinal)
            || cLow.Contains("buffparams", StringComparison.Ordinal) || cLow.Contains("effectparams", StringComparison.Ordinal)
            || cLow.EndsWith("setting", StringComparison.Ordinal) || cLow.EndsWith("settings", StringComparison.Ordinal)
            || cLow.Contains("moneybar", StringComparison.Ordinal) || cLow.Contains("ticktext", StringComparison.Ordinal)
            || (childClsName.Length >= 4 && childClsName.EndsWith("SO", StringComparison.Ordinal)
                && !cLow.Contains("save", StringComparison.Ordinal) && !cLow.Contains("runtime", StringComparison.Ordinal)
                && !cLow.Contains("state", StringComparison.Ordinal) && !cLow.Contains("player", StringComparison.Ordinal))
            || cLow.StartsWith("pui_", StringComparison.Ordinal) || cLow.StartsWith("hud_", StringComparison.Ordinal)
            || cLow.StartsWith("gui_", StringComparison.Ordinal)
            || cLow.Contains("playerbot", StringComparison.Ordinal) || cLow.Contains("botagent", StringComparison.Ordinal)
            || cLow.Contains("remoteplayer", StringComparison.Ordinal) || cLow.Contains("enemy", StringComparison.Ordinal)
            || cLow.EndsWith("view", StringComparison.Ordinal) || cLow.EndsWith("window", StringComparison.Ordinal)
            || cLow.EndsWith("popup", StringComparison.Ordinal) || cLow.Contains("swiper", StringComparison.Ordinal))
            return 0;

        int guidedBoost = GuidedDiscoveryHints.ScoreClassBoost(childClsName)
            + GuidedDiscoveryHints.ScoreFieldBoost(fieldName);
        if (guidedBoost > 0)
            return Math.Max(115, 80 + guidedBoost);

        // Demote non-active transition weapon/item slots (e.g. m_nextItemToWield, prevWeapon, holstered)
        // so active wielded/equipped slots ALWAYS expand first and claim visitedObjects.
        if (fLow.Contains("nextitem", StringComparison.Ordinal) || fLow.Contains("nextweapon", StringComparison.Ordinal)
            || fLow.Contains("previtem", StringComparison.Ordinal) || fLow.Contains("previousitem", StringComparison.Ordinal)
            || fLow.Contains("lastitem", StringComparison.Ordinal) || fLow.Contains("lastweapon", StringComparison.Ordinal)
            || fLow.Contains("pendingitem", StringComparison.Ordinal) || fLow.Contains("queueditem", StringComparison.Ordinal))
            return 25;

        bool isLocalPlayerClass = both.Contains("localplayer", StringComparison.Ordinal)
            || (cLow.EndsWith("local", StringComparison.Ordinal)
                && (cLow.Contains("player", StringComparison.Ordinal) || cLow.Contains("damage", StringComparison.Ordinal)
                    || cLow.Contains("inventory", StringComparison.Ordinal) || cLow.Contains("agent", StringComparison.Ordinal)
                    || cLow.Contains("character", StringComparison.Ordinal)));
        if (isLocalPlayerClass)
            return 130;

        if (fLow.Contains("player", StringComparison.Ordinal) || cLow.Contains("playerattribute", StringComparison.Ordinal)
            || cLow.Contains("playerstats", StringComparison.Ordinal) || cLow.Contains("playerdata", StringComparison.Ordinal)
            || fLow is "hero" or "heroes" or "side" or "sides" || cLow is "hero" or "heroes" or "side" or "sides")
            return 120;
        bool isDamageVitalModule = both.Contains("damage", StringComparison.Ordinal)
            && !both.Contains("damagetext", StringComparison.Ordinal)
            && !both.Contains("damagepopup", StringComparison.Ordinal)
            && !both.Contains("damageeffect", StringComparison.Ordinal)
            && !both.Contains("damageindicator", StringComparison.Ordinal)
            && !both.Contains("damageoverlay", StringComparison.Ordinal)
            && !both.Contains("damagenumber", StringComparison.Ordinal);
        if (isDamageVitalModule
            || both.Contains("health", StringComparison.Ordinal) || both.Contains("stamina", StringComparison.Ordinal)
            || both.Contains("mana", StringComparison.Ordinal) || both.Contains("flow", StringComparison.Ordinal)
            || both.Contains("focus", StringComparison.Ordinal) || both.Contains("poise", StringComparison.Ordinal)
            || both.Contains("energy", StringComparison.Ordinal) || both.Contains("vital", StringComparison.Ordinal)
            || both.Contains("tower", StringComparison.Ordinal) || both.Contains("fortress", StringComparison.Ordinal)
            || both.Contains("castle", StringComparison.Ordinal) || both.Contains("citadel", StringComparison.Ordinal))
            return 112;
        if (both.Contains("inventory", StringComparison.Ordinal) || both.Contains("bag", StringComparison.Ordinal)
            || both.Contains("backpack", StringComparison.Ordinal) || both.Contains("wallet", StringComparison.Ordinal)
            || both.Contains("currency", StringComparison.Ordinal) || both.Contains("gold", StringComparison.Ordinal)
            || both.Contains("money", StringComparison.Ordinal)
            || fLow is "shop" or "store" or "market" or "merchant" or "bank" or "treasury" or "economy"
                or "ingame" or "ingamesave" or "gamedata" or "ranch" or "farm" or "town" or "village"
            || cLow is "shop" or "store" or "ingamesave" or "gamedata" or "ranchmanager"
            || both.Contains("party", StringComparison.Ordinal) || both.Contains("army", StringComparison.Ordinal)
            || both.Contains("squad", StringComparison.Ordinal) || both.Contains("troop", StringComparison.Ordinal)
            || both.Contains("resource", StringComparison.Ordinal) || fLow is "res" or "units" or "unit" or "roster" or "garrison" or "entity" or "model"
            || fLow is "wood" or "ore" or "gemstones" or "crystals" or "mercury" or "dust" or "gems" or "stone" or "food")
            return 105;
        if (fLow.Contains("wield", StringComparison.Ordinal) || fLow.Contains("equipped", StringComparison.Ordinal)
            || fLow.Contains("activeweapon", StringComparison.Ordinal) || fLow.Contains("currentweapon", StringComparison.Ordinal)
            || fLow.Contains("helditem", StringComparison.Ordinal) || both.Contains("ammostorage", StringComparison.Ordinal)
            || both.Contains("ammopool", StringComparison.Ordinal) || both.Contains("magazine", StringComparison.Ordinal))
            return 102;
        if (both.Contains("stat", StringComparison.Ordinal) || both.Contains("attr", StringComparison.Ordinal)
            || both.Contains("exp", StringComparison.Ordinal) || both.Contains("level", StringComparison.Ordinal)
            || both.Contains("magic", StringComparison.Ordinal) || both.Contains("spell", StringComparison.Ordinal)
            || both.Contains("ability", StringComparison.Ordinal) || both.Contains("abilities", StringComparison.Ordinal)
            || both.Contains("cooldown", StringComparison.Ordinal)
            || fLow is "map" or "world" || cLow is "mapentity" or "worldentity" or "levelentity")
            return 95;
        if (both.Contains("movement", StringComparison.Ordinal) || both.Contains("speed", StringComparison.Ordinal)
            || both.Contains("equip", StringComparison.Ordinal) || both.Contains("weapon", StringComparison.Ordinal)
            || both.Contains("ammo", StringComparison.Ordinal) || both.Contains("combat", StringComparison.Ordinal)
            || both.Contains("dodge", StringComparison.Ordinal) || both.Contains("talent", StringComparison.Ordinal)
            || both.Contains("skill", StringComparison.Ordinal) || both.Contains("cheat", StringComparison.Ordinal))
            return 80;
        int baseScore = IsPriorityChildFieldName(fieldName) || IsPriorityChildFieldName(childClsName) ? 50 : 0;
        int priorBoost = Math.Max(
            RuntimePriorGuide.Default.ScoreOwnerTopologyBoost("unity_il2cpp", fieldName),
            RuntimePriorGuide.Default.ScoreOwnerTopologyBoost("unity_il2cpp", childClsName));
        return Math.Max(0, baseScore + priorBoost);
    }

    /// <summary>
    /// Walks closed generic base classes (e.g. <c>class GameManager : Singleton&lt;GameManager&gt;</c>,
    /// <c>ASingleton&lt;T&gt;</c>, <c>AResourceScriptableSingleton&lt;T&gt;</c>) whose closed
    /// <c>Il2CppClass*</c> is not present in <c>s_TypeInfoDefinitionTable</c> and therefore holds
    /// its static singleton instance in <c>klassPtr-&gt;parent-&gt;static_fields</c>.
    /// </summary>
    static void TryCollectClosedGenericParentSingletons(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr,
        string imageName, string clsName, string clsNs,
        ulong typeSlotAddr, ulong klassPtr, bool isToolClass,
        HashSet<ulong> seenGenericParents, HashSet<(ulong Obj, ulong Klass)> visitedSingletons,
        List<FieldSpec> specs, int scanLimit, Il2CppInventoryCollector invCollector)
    {
        if (isToolClass || layout.ClassParentOffset < 0 || specs.Count >= scanLimit)
            return;

        ulong cur = klassPtr;
        var parentChain = new List<(ulong SlotAddr, ulong ParentKlass)>(4);
        for (int depth = 1; depth <= 4 && BoundedReader.Pointer(cur); depth++)
        {
            ulong parentSlotAddr = cur + (uint)layout.ClassParentOffset;
            if (!TryReadU64(reader, parentSlotAddr, out ulong parentKlass)
                || !BoundedReader.Pointer(parentKlass) || parentKlass == cur)
                break;
            parentChain.Add((parentSlotAddr, parentKlass));
            cur = parentKlass;

            string? parentClsName = ReadCString(reader,
                TryReadU64(reader, parentKlass + (uint)layout.ClassNameOffset, out ulong pcn) ? pcn : 0, 128);
            if (string.IsNullOrWhiteSpace(parentClsName) || !parentClsName.Contains('`'))
                continue;
            string parentClsNs = ReadCString(reader,
                TryReadU64(reader, parentKlass + (uint)layout.ClassNamespaceOffset, out ulong pcns) ? pcns : 0, 128) ?? "";
            if (IsNoiseNamespace(parentClsNs))
                continue;
            if (!seenGenericParents.Add(parentKlass))
                continue;

            if (!TryReadU64(reader, parentKlass + (uint)layout.ClassStaticFieldsOffset, out ulong parentStaticData)
                || !BoundedReader.Pointer(parentStaticData))
                continue;
            if (!TryReadFieldCount(reader, parentKlass, layout, out int pFieldCount)
                || pFieldCount <= 0 || pFieldCount > 64)
                continue;
            if (!TryReadU64(reader, parentKlass + (uint)layout.ClassFieldsOffset, out ulong pFieldsPtr)
                || !BoundedReader.Pointer(pFieldsPtr))
                continue;

            var parentGuards = new List<Godot4MemoryGuard>(parentChain.Count + 2);
            AddU64Guard(parentGuards, typeSlotAddr, klassPtr);
            foreach (var (pSlot, pKlass) in parentChain)
                AddU64Guard(parentGuards, pSlot, pKlass);
            AddU64Guard(parentGuards, parentKlass + (uint)layout.ClassStaticFieldsOffset, parentStaticData);

            for (int i = 0; i < pFieldCount && specs.Count < scanLimit; i++)
            {
                ulong fPtr = pFieldsPtr + (ulong)(i * layout.FieldStructSize);
                if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != parentKlass)
                    break;
                if (!TryReadU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                    continue;
                if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                    || (attrs & FieldAttrStatic) == 0 || (attrs & FieldAttrLiteral) != 0)
                    continue;
                if (!TryReadI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                    continue;
                if ((byte)tk is not (MonoTypeClass or MonoTypeVar or MonoTypeGenericInst))
                    continue;
                if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 0 || fOff >= 0x10000)
                    continue;

                string fieldName = NormalizeFieldName(
                    ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96));
                if (string.IsNullOrEmpty(fieldName) || IsCompilerGeneratedNoise(fieldName))
                    continue;

                ulong slotAddr = parentStaticData + (uint)fOff;
                if (!TryReadU64(reader, slotAddr, out ulong objPtr) || !BoundedReader.Pointer(objPtr))
                    continue;
                if (!TryReadU64(reader, objPtr + (uint)layout.ObjectClassOffset, out ulong objKlass)
                    || !BoundedReader.Pointer(objKlass))
                    continue;
                if (!IsAssignableOrSameClass(reader, layout, objKlass, klassPtr, 0))
                    continue;
                if (!TryCheckUnityObjectLiveness(reader, layout, objPtr, objKlass, out ulong cachedPtrSlot, out ulong liveNativePtr))
                    continue;
                if (!visitedSingletons.Add((objPtr, objKlass)))
                    continue;

                CollectSingletonInstanceFields(
                    reader, layout, typeInfoTablePtr, imageName, clsName, clsNs, fieldName,
                    typeSlotAddr, parentStaticData, slotAddr, objPtr, objKlass, specs, scanLimit,
                    cachedPtrSlotAddr: cachedPtrSlot, expectedCachedPtr: liveNativePtr,
                    extraChainGuards: parentGuards, invCollector: invCollector);
            }
        }
    }

    static bool IsEntityCollectionFieldName(string fieldName, string ownerCls)
    {
        string low = fieldName.TrimStart('_').ToLowerInvariant();
        string ownerLow = ownerCls.ToLowerInvariant();
        if (low.Contains("prefab", StringComparison.Ordinal) || low.Contains("pool", StringComparison.Ordinal)
            || low.Contains("audio", StringComparison.Ordinal) || low.Contains("sound", StringComparison.Ordinal)
            || low.Contains("render", StringComparison.Ordinal) || low.Contains("camera", StringComparison.Ordinal)
            || low.Contains("marker", StringComparison.Ordinal) || low.Contains("view", StringComparison.Ordinal)
            || low.Contains("window", StringComparison.Ordinal) || low.Contains("ui", StringComparison.Ordinal)
            || low.Contains("enemy", StringComparison.Ordinal) || low.Contains("monster", StringComparison.Ordinal)
            || low.Contains("banned", StringComparison.Ordinal) || low.Contains("ai", StringComparison.Ordinal))
            return false;
        if (low is "heroes" or "players" or "sides" or "factions" or "party" or "parties" or "commanders"
            or "diseases" or "plagues" or "empires" or "kingdoms" or "clans" or "tribes" or "civilizations"
            or "teams" or "companies" or "corporations" or "fleets" or "ships" or "species" or "agents" or "actors"
            or "wands" or "weapons" or "staves" or "staffs" or "guns" or "firearms"
            or "equippedweapons" or "activeweapons" or "loadout")
            return true;
        if ((low is "list" or "array" or "items" or "entries" or "all")
            && (ownerLow.Contains("hero", StringComparison.Ordinal) || ownerLow.Contains("player", StringComparison.Ordinal)
                || ownerLow.Contains("side", StringComparison.Ordinal) || ownerLow.Contains("faction", StringComparison.Ordinal)
                || ownerLow.Contains("party", StringComparison.Ordinal)))
            return true;
        return false;
    }

    static void TryCollectEntityArrayFirstElements(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr,
        string imageName, string ownerCls, string fieldName,
        ulong typeSlotAddr, ulong staticDataPtr, ulong arrSlotAddr,
        IReadOnlyList<Godot4MemoryGuard> ownerGuards, HashSet<ulong> visitedObjects,
        List<FieldSpec> specs, int scanLimit, int nestedDepth, Il2CppInventoryCollector? invCollector)
    {
        if (specs.Count >= scanLimit || nestedDepth > 2) return;
        if (!TryReadU64(reader, arrSlotAddr, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr)) return;
        if (!TryReadU64(reader, arrPtr + (uint)layout.ObjectClassOffset, out ulong arrKlass) || !BoundedReader.Pointer(arrKlass)) return;
        string? arrClsName = ReadCString(reader, TryReadU64(reader, arrKlass + (uint)layout.ClassNameOffset, out ulong acn) ? acn : 0, 96);
        if (string.IsNullOrEmpty(arrClsName) || !arrClsName.EndsWith("[]", StringComparison.Ordinal)
            || TryMapPrimitiveArrayElement(arrClsName, out _, out _, out _)
            || arrClsName is "String[]" or "Object[]" or "Byte[]" or "Char[]" or "Boolean[]")
            return;
        if (layout.ClassElementSizeOffset >= 0
            && TryReadI32(reader, arrKlass + (uint)layout.ClassElementSizeOffset, out int elemSz) && elemSz != 8)
            return;
        if (!TryReadU64(reader, arrPtr + ManagedArrayLengthOffset, out ulong arrLen) || arrLen == 0 || arrLen > 256)
            return;

        int take = 1;
        byte[]? rawPtrs = reader.Raw(arrPtr + ManagedArrayDataOffset, (int)Math.Min(arrLen, 4UL) * 8);
        if (rawPtrs == null) return;

        var arrGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 3);
        arrGuards.AddRange(ownerGuards);
        AddU64Guard(arrGuards, arrSlotAddr, arrPtr);
        AddU64Guard(arrGuards, arrPtr + (uint)layout.ObjectClassOffset, arrKlass);
        AddU64Guard(arrGuards, arrPtr + ManagedArrayLengthOffset, arrLen);

        int emitted = 0;
        int scanCap = rawPtrs.Length / 8;
        for (int i = 0; i < scanCap && emitted < take && specs.Count < scanLimit; i++)
        {
            ulong elemPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawPtrs.AsSpan(i * 8, 8));
            if (!BoundedReader.Pointer(elemPtr) || !visitedObjects.Add(elemPtr)) continue;
            if (!TryReadU64(reader, elemPtr + (uint)layout.ObjectClassOffset, out ulong elemKlass) || !BoundedReader.Pointer(elemKlass)) continue;
            string? elemCls = ReadCString(reader, TryReadU64(reader, elemKlass + (uint)layout.ClassNameOffset, out ulong ecn) ? ecn : 0, 128);
            string elemNs = ReadCString(reader, TryReadU64(reader, elemKlass + (uint)layout.ClassNamespaceOffset, out ulong ecns) ? ecns : 0, 128) ?? "";
            if (string.IsNullOrWhiteSpace(elemCls) || IsCompilerGeneratedNoise(elemCls) || IsNoiseNamespace(elemNs)
                || InferUnityClassTopology(elemCls) == "tool")
                continue;
            if (!TryCheckUnityObjectLiveness(reader, layout, elemPtr, elemKlass, out ulong cachedSlot, out ulong cachedPtr))
                continue;
            emitted++;
            ulong elemSlot = arrPtr + ManagedArrayDataOffset + (ulong)(i * 8);
            CollectSingletonInstanceFields(
                reader, layout, typeInfoTablePtr, imageName, elemCls, elemNs, i == 0 ? fieldName : $"{fieldName}_{i}",
                typeSlotAddr, staticDataPtr, elemSlot, elemPtr, elemKlass, specs, scanLimit,
                parentClassName: ownerCls, parentStaticSlotAddr: 0, parentObjAddr: 0, nestedDepth: nestedDepth + 1,
                cachedPtrSlotAddr: cachedSlot, expectedCachedPtr: cachedPtr,
                visitedObjects: visitedObjects, extraChainGuards: arrGuards, invCollector: invCollector);
        }
    }

    static bool IsSmallIl2CppPrimaryActorListCandidate(string fieldName, string ownerCls)
    {
        string low = fieldName.TrimStart('_').ToLowerInvariant();
        if (low.Length < 3 || IsVisualOrAudioNoiseField(fieldName) || InferUnityClassTopology(ownerCls) == "tool")
            return false;
        if (low.Contains("prefab", StringComparison.Ordinal) || low.Contains("pool", StringComparison.Ordinal)
            || low.Contains("audio", StringComparison.Ordinal) || low.Contains("sound", StringComparison.Ordinal)
            || low.Contains("render", StringComparison.Ordinal) || low.Contains("camera", StringComparison.Ordinal)
            || low.Contains("marker", StringComparison.Ordinal) || low.Contains("view", StringComparison.Ordinal)
            || low.Contains("window", StringComparison.Ordinal) || low.Contains("ui", StringComparison.Ordinal)
            || low.Contains("popup", StringComparison.Ordinal) || low.Contains("panel", StringComparison.Ordinal)
            || low.Contains("button", StringComparison.Ordinal) || low.Contains("icon", StringComparison.Ordinal)
            || low.Contains("text", StringComparison.Ordinal) || low.Contains("label", StringComparison.Ordinal)
            || low.Contains("enemy", StringComparison.Ordinal) || low.Contains("monster", StringComparison.Ordinal)
            || low.Contains("callback", StringComparison.Ordinal) || low.Contains("listener", StringComparison.Ordinal)
            || low.Contains("event", StringComparison.Ordinal) || low.Contains("config", StringComparison.Ordinal)
            || low.Contains("template", StringComparison.Ordinal) || low.Contains("history", StringComparison.Ordinal)
            || low.Contains("log", StringComparison.Ordinal) || low.Contains("debug", StringComparison.Ordinal))
            return false;
        return true;
    }

    static void TryCollectEntityListFirstElements(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr,
        string imageName, string ownerCls, string fieldName,
        ulong typeSlotAddr, ulong staticDataPtr, ulong listSlotAddr, ulong listPtr, ulong listKlass,
        IReadOnlyList<Godot4MemoryGuard> ownerGuards, HashSet<ulong> visitedObjects,
        List<FieldSpec> specs, int scanLimit, int nestedDepth, Il2CppInventoryCollector? invCollector,
        int maxListSize = 256)
    {
        if (specs.Count >= scanLimit || nestedDepth > 2) return;
        if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, listKlass, out int itemsOff, out int sizeOff,
                "_items", "items", MonoTypeSzArray, "_size", "size"))
            return;
        if (!TryReadI32(reader, listPtr + (uint)sizeOff, out int size) || size <= 0 || size > maxListSize)
            return;
        if (!TryReadU64(reader, listPtr + (uint)itemsOff, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr))
            return;
        if (!TryReadU64(reader, arrPtr + (uint)layout.ObjectClassOffset, out ulong arrKlass) || !BoundedReader.Pointer(arrKlass))
            return;
        if (!TryReadU64(reader, arrPtr + ManagedArrayLengthOffset, out ulong arrLen) || arrLen < (ulong)size || arrLen > 1024)
            return;

        int take = 1;
        byte[]? rawPtrs = reader.Raw(arrPtr + ManagedArrayDataOffset, Math.Min(size, 4) * 8);
        if (rawPtrs == null) return;

        var listGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 4);
        listGuards.AddRange(ownerGuards);
        AddU64Guard(listGuards, listSlotAddr, listPtr);
        AddU64Guard(listGuards, listPtr + (uint)layout.ObjectClassOffset, listKlass);
        AddU64Guard(listGuards, listPtr + (uint)itemsOff, arrPtr);
        AddU64Guard(listGuards, arrPtr + (uint)layout.ObjectClassOffset, arrKlass);

        int emitted = 0;
        int scanCap = rawPtrs.Length / 8;
        for (int i = 0; i < scanCap && emitted < take && specs.Count < scanLimit; i++)
        {
            ulong elemPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawPtrs.AsSpan(i * 8, 8));
            if (!BoundedReader.Pointer(elemPtr) || !visitedObjects.Add(elemPtr)) continue;
            if (!TryReadU64(reader, elemPtr + (uint)layout.ObjectClassOffset, out ulong elemKlass) || !BoundedReader.Pointer(elemKlass)) continue;
            string? elemCls = ReadCString(reader, TryReadU64(reader, elemKlass + (uint)layout.ClassNameOffset, out ulong ecn) ? ecn : 0, 128);
            string elemNs = ReadCString(reader, TryReadU64(reader, elemKlass + (uint)layout.ClassNamespaceOffset, out ulong ecns) ? ecns : 0, 128) ?? "";
            if (string.IsNullOrWhiteSpace(elemCls) || IsCompilerGeneratedNoise(elemCls) || IsNoiseNamespace(elemNs)
                || InferUnityClassTopology(elemCls) == "tool")
                continue;
            if (!TryCheckUnityObjectLiveness(reader, layout, elemPtr, elemKlass, out ulong cachedSlot, out ulong cachedPtr))
                continue;
            emitted++;
            ulong elemSlot = arrPtr + ManagedArrayDataOffset + (ulong)(i * 8);
            CollectSingletonInstanceFields(
                reader, layout, typeInfoTablePtr, imageName, elemCls, elemNs, i == 0 ? fieldName : $"{fieldName}_{i}",
                typeSlotAddr, staticDataPtr, elemSlot, elemPtr, elemKlass, specs, scanLimit,
                parentClassName: ownerCls, parentStaticSlotAddr: 0, parentObjAddr: 0, nestedDepth: nestedDepth + 1,
                cachedPtrSlotAddr: cachedSlot, expectedCachedPtr: cachedPtr,
                visitedObjects: visitedObjects, extraChainGuards: listGuards, invCollector: invCollector);
        }
    }

    static bool IsServiceRegistryFieldName(string fieldName)
    {
        string low = fieldName.TrimStart('_').ToLowerInvariant();
        if (low.Contains("prefab", StringComparison.Ordinal) || low.Contains("pool", StringComparison.Ordinal)
            || low.Contains("audio", StringComparison.Ordinal) || low.Contains("sound", StringComparison.Ordinal)
            || low.Contains("render", StringComparison.Ordinal) || low.Contains("camera", StringComparison.Ordinal)
            || low.Contains("marker", StringComparison.Ordinal) || low.Contains("analytic", StringComparison.Ordinal)
            || low.Contains("crash", StringComparison.Ordinal) || low.Contains("event", StringComparison.Ordinal)
            || low.Contains("callback", StringComparison.Ordinal) || low.Contains("update", StringComparison.Ordinal)
            || low.Contains("gizmo", StringComparison.Ordinal) || low.Contains("loading", StringComparison.Ordinal))
            return false;

        return low.Contains("handler", StringComparison.Ordinal) || low.Contains("service", StringComparison.Ordinal)
            || low.Contains("manager", StringComparison.Ordinal) || low.Contains("system", StringComparison.Ordinal)
            || low.Contains("controller", StringComparison.Ordinal) || low.Contains("module", StringComparison.Ordinal)
            || low.Contains("registry", StringComparison.Ordinal) || low.Contains("locator", StringComparison.Ordinal);
    }

    static bool IsNoiseRegistryElementClass(string clsName)
    {
        string low = clsName.ToLowerInvariant();
        if (InferUnityClassTopology(clsName) == "tool") return true;
        return low.Contains("audio", StringComparison.Ordinal) || low.Contains("sound", StringComparison.Ordinal)
            || low.Contains("camera", StringComparison.Ordinal) || low.Contains("crash", StringComparison.Ordinal)
            || low.Contains("analytic", StringComparison.Ordinal) || low.Contains("pool", StringComparison.Ordinal)
            || low.Contains("tutorial", StringComparison.Ordinal) || low.Contains("dialogue", StringComparison.Ordinal)
            || low.Contains("achievement", StringComparison.Ordinal) || low.Contains("weather", StringComparison.Ordinal)
            || low.Contains("loading", StringComparison.Ordinal) || low.Contains("octree", StringComparison.Ordinal)
            || low.Contains("lazy", StringComparison.Ordinal) || low.Contains("render", StringComparison.Ordinal)
            || low.Contains("gui", StringComparison.Ordinal) || low.Contains("ui_", StringComparison.Ordinal)
            || low.Contains("hud", StringComparison.Ordinal) || low.Contains("menu", StringComparison.Ordinal)
            || low.Contains("map", StringComparison.Ordinal) || low.Contains("factory", StringComparison.Ordinal)
            || low.Contains("scene", StringComparison.Ordinal) || low.Contains("asset", StringComparison.Ordinal)
            || low.Contains("input", StringComparison.Ordinal) || low.Contains("localization", StringComparison.Ordinal);
    }

    static int ScoreRegistryElementClass(string clsName)
    {
        string low = clsName.ToLowerInvariant();
        if (low.Contains("player", StringComparison.Ordinal) || low.Contains("hero", StringComparison.Ordinal)) return 100;
        if (low.Contains("entity", StringComparison.Ordinal) || low.Contains("actor", StringComparison.Ordinal)
            || low.Contains("character", StringComparison.Ordinal)) return 90;
        if (low.Contains("stat", StringComparison.Ordinal) || low.Contains("health", StringComparison.Ordinal)
            || low.Contains("combat", StringComparison.Ordinal) || low.Contains("inventory", StringComparison.Ordinal)
            || low.Contains("cheat", StringComparison.Ordinal)) return 80;
        if (low.Contains("gameplay", StringComparison.Ordinal) || low.Contains("save", StringComparison.Ordinal)
            || low.Contains("quest", StringComparison.Ordinal) || low.Contains("world", StringComparison.Ordinal)) return 60;
        return 30;
    }

    /// <summary>
    /// Expands reference-type gameplay managers/handlers inside a top-level singleton's
    /// <c>List&lt;IGameHandler&gt;</c> service registry with full pointer &amp; class memory guards.
    /// </summary>
    static void TryCollectServiceRegistryList(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr,
        string imageName, string ownerCls, string fieldName,
        ulong typeSlotAddr, ulong staticDataPtr, ulong listSlotAddr, ulong listPtr, ulong listKlass,
        IReadOnlyList<Godot4MemoryGuard> ownerGuards, HashSet<ulong> visitedObjects,
        List<FieldSpec> specs, int scanLimit, Il2CppInventoryCollector? invCollector)
    {
        if (specs.Count >= scanLimit) return;
        if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, listKlass, out int itemsOff, out int sizeOff,
                "_items", "items", MonoTypeSzArray, "_size", "size"))
            return;
        if (!TryReadI32(reader, listPtr + (uint)sizeOff, out int size) || size <= 0 || size > 64)
            return;
        if (!TryReadU64(reader, listPtr + (uint)itemsOff, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr))
            return;
        if (!TryReadU64(reader, arrPtr + (uint)layout.ObjectClassOffset, out ulong arrKlass) || !BoundedReader.Pointer(arrKlass))
            return;
        if (!TryReadU64(reader, arrPtr + ManagedArrayLengthOffset, out ulong arrLen) || arrLen < (ulong)size || arrLen > 256)
            return;

        byte[]? rawPtrs = reader.Raw(arrPtr + ManagedArrayDataOffset, size * 8);
        if (rawPtrs == null) return;

        var candidates = new List<(int Score, int Index, ulong ElemSlot, ulong ElemPtr, ulong ElemKlass, string ElemCls, string ElemNs, ulong CachedSlot, ulong CachedPtr)>();
        for (int i = 0; i < size; i++)
        {
            ulong elemPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawPtrs.AsSpan(i * 8, 8));
            if (!BoundedReader.Pointer(elemPtr) || visitedObjects.Contains(elemPtr)) continue;
            if (!TryReadU64(reader, elemPtr + (uint)layout.ObjectClassOffset, out ulong elemKlass) || !BoundedReader.Pointer(elemKlass)) continue;
            string? elemCls = ReadCString(reader, TryReadU64(reader, elemKlass + (uint)layout.ClassNameOffset, out ulong ecn) ? ecn : 0, 128);
            string elemNs = ReadCString(reader, TryReadU64(reader, elemKlass + (uint)layout.ClassNamespaceOffset, out ulong ecns) ? ecns : 0, 128) ?? "";
            if (string.IsNullOrWhiteSpace(elemCls) || IsCompilerGeneratedNoise(elemCls) || IsNoiseNamespace(elemNs) || IsNoiseRegistryElementClass(elemCls))
                continue;
            if (!TryCheckUnityObjectLiveness(reader, layout, elemPtr, elemKlass, out ulong cachedSlot, out ulong cachedPtr))
                continue;
            ulong elemSlot = arrPtr + ManagedArrayDataOffset + (ulong)(i * 8);
            candidates.Add((ScoreRegistryElementClass(elemCls), i, elemSlot, elemPtr, elemKlass, elemCls, elemNs, cachedSlot, cachedPtr));
        }

        if (candidates.Count == 0) return;

        var listGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 4);
        listGuards.AddRange(ownerGuards);
        AddU64Guard(listGuards, listSlotAddr, listPtr);
        AddU64Guard(listGuards, listPtr + (uint)layout.ObjectClassOffset, listKlass);
        AddU64Guard(listGuards, listPtr + (uint)itemsOff, arrPtr);
        AddU64Guard(listGuards, arrPtr + (uint)layout.ObjectClassOffset, arrKlass);

        int expanded = 0;
        foreach (var cand in candidates.OrderByDescending(static c => c.Score).ThenBy(static c => c.Index))
        {
            if (expanded >= 12 || specs.Count >= scanLimit) break;
            if (!visitedObjects.Add(cand.ElemPtr)) continue;
            expanded++;
            CollectSingletonInstanceFields(
                reader, layout, typeInfoTablePtr, imageName, cand.ElemCls, cand.ElemNs, $"{fieldName}[{cand.Index}]",
                typeSlotAddr, staticDataPtr, cand.ElemSlot, cand.ElemPtr, cand.ElemKlass, specs, scanLimit,
                parentClassName: ownerCls, parentStaticSlotAddr: 0, parentObjAddr: 0, nestedDepth: 1,
                cachedPtrSlotAddr: cand.CachedSlot, expectedCachedPtr: cand.CachedPtr,
                visitedObjects: visitedObjects, extraChainGuards: listGuards, invCollector: invCollector);
        }
    }

    /// <summary>
    /// Expands reference-type gameplay managers/handlers inside a top-level singleton's
    /// <c>Dictionary&lt;K, IService&gt;</c> service locator with full pointer &amp; class memory guards.
    /// </summary>
    static void TryCollectServiceRegistryDictionary(
        BoundedReader reader, Il2CppLayout layout, ulong typeInfoTablePtr,
        string imageName, string ownerCls, string fieldName,
        ulong typeSlotAddr, ulong staticDataPtr, ulong dictSlotAddr, ulong dictPtr, ulong dictKlass,
        IReadOnlyList<Godot4MemoryGuard> ownerGuards, HashSet<ulong> visitedObjects,
        List<FieldSpec> specs, int scanLimit, Il2CppInventoryCollector? invCollector)
    {
        if (specs.Count >= scanLimit || layout.ClassElementClassOffset < 0) return;
        if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int count) || count <= 0 || count > 64)
            return;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr + (uint)layout.ObjectClassOffset, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
            return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) || entriesLen < (ulong)count || entriesLen > 256)
            return;
        if (!TryReadRefDictEntryLayout(reader, layout, entriesKlass, out int hashOff, out bool hashUnsigned, out _, out int valOff, out int stride))
            return;

        int readLimit = Math.Min((int)entriesLen, 128);
        byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, readLimit * stride);
        if (rawEntries == null) return;

        var candidates = new List<(int Score, int Index, ulong ValSlot, ulong ValPtr, ulong ValKlass, string ValCls, string ValNs, ulong CachedSlot, ulong CachedPtr)>();
        for (int i = 0; i < readLimit; i++)
        {
            int rowOff = i * stride;
            int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
            if (hashUnsigned ? hc == 0 : hc < 0) continue;
            ulong valPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + valOff, 8));
            if (!BoundedReader.Pointer(valPtr) || visitedObjects.Contains(valPtr)) continue;
            if (!TryReadU64(reader, valPtr + (uint)layout.ObjectClassOffset, out ulong valKlass) || !BoundedReader.Pointer(valKlass)) continue;
            string? valCls = ReadCString(reader, TryReadU64(reader, valKlass + (uint)layout.ClassNameOffset, out ulong vcn) ? vcn : 0, 128);
            string valNs = ReadCString(reader, TryReadU64(reader, valKlass + (uint)layout.ClassNamespaceOffset, out ulong vcns) ? vcns : 0, 128) ?? "";
            if (string.IsNullOrWhiteSpace(valCls) || IsCompilerGeneratedNoise(valCls) || IsNoiseNamespace(valNs) || IsNoiseRegistryElementClass(valCls))
                continue;
            if (!TryCheckUnityObjectLiveness(reader, layout, valPtr, valKlass, out ulong cachedSlot, out ulong cachedPtr))
                continue;
            ulong valSlot = entriesPtr + ManagedArrayDataOffset + (ulong)(rowOff + valOff);
            candidates.Add((ScoreRegistryElementClass(valCls), i, valSlot, valPtr, valKlass, valCls, valNs, cachedSlot, cachedPtr));
        }

        if (candidates.Count == 0) return;

        var dictGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 4);
        dictGuards.AddRange(ownerGuards);
        AddU64Guard(dictGuards, dictSlotAddr, dictPtr);
        AddU64Guard(dictGuards, dictPtr + (uint)layout.ObjectClassOffset, dictKlass);
        AddU64Guard(dictGuards, dictPtr + (uint)entriesOff, entriesPtr);
        AddU64Guard(dictGuards, entriesPtr + (uint)layout.ObjectClassOffset, entriesKlass);

        int expanded = 0;
        foreach (var cand in candidates.OrderByDescending(static c => c.Score).ThenBy(static c => c.Index))
        {
            if (expanded >= 12 || specs.Count >= scanLimit) break;
            if (!visitedObjects.Add(cand.ValPtr)) continue;
            expanded++;
            CollectSingletonInstanceFields(
                reader, layout, typeInfoTablePtr, imageName, cand.ValCls, cand.ValNs, $"{fieldName}[{cand.Index}]",
                typeSlotAddr, staticDataPtr, cand.ValSlot, cand.ValPtr, cand.ValKlass, specs, scanLimit,
                parentClassName: ownerCls, parentStaticSlotAddr: 0, parentObjAddr: 0, nestedDepth: 1,
                cachedPtrSlotAddr: cand.CachedSlot, expectedCachedPtr: cand.CachedPtr,
                visitedObjects: visitedObjects, extraChainGuards: dictGuards, invCollector: invCollector);
        }
    }

    static bool IsStatObjectDictionaryField(string fieldName, string ownerCls)
    {
        string low = fieldName.TrimStart('_').ToLowerInvariant();
        if (low.Contains("prefab", StringComparison.Ordinal) || low.Contains("cache", StringComparison.Ordinal)
            || low.Contains("icon", StringComparison.Ordinal) || low.Contains("guid", StringComparison.Ordinal)
            || low.Contains("preload", StringComparison.Ordinal) || low.Contains("delegat", StringComparison.Ordinal)
            || low.Contains("asset", StringComparison.Ordinal) || low.Contains("entity", StringComparison.Ordinal)
            || low.Contains("actor", StringComparison.Ordinal) || low.Contains("event", StringComparison.Ordinal))
            return false;
        return low.Contains("stat", StringComparison.Ordinal) || low.Contains("attr", StringComparison.Ordinal)
            || (ownerCls.Contains("Stat", StringComparison.OrdinalIgnoreCase) && low.Contains("map", StringComparison.Ordinal));
    }

    /// <summary>
    /// Extracts guarded scalar stats from <c>Dictionary&lt;StatDescriptorObject, StatObject&gt;</c>
    /// (supporting direct value fields or 1-hop <c>ModifiableFloat</c>/<c>StatValue</c> wrappers)
    /// and resolves human-readable stat names from 1-2 hops of key string fields.
    /// </summary>
    static void TryCollectObjectStatDictionary(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string ownerCls, string ownerNs, string memberPath, string fieldName,
        ulong typeSlotAddr, ulong staticDataPtr, ulong dictSlotAddr, ulong dictPtr, ulong dictKlass,
        IReadOnlyList<Godot4MemoryGuard> ownerGuards, List<FieldSpec> specs, int scanLimit)
    {
        if (specs.Count >= scanLimit || layout.ClassElementClassOffset < 0) return;
        if (!TryFindIl2CppInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int count) || count <= 0 || count > 64)
            return;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr + (uint)layout.ObjectClassOffset, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
            return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) || entriesLen < (ulong)count || entriesLen > 256)
            return;
        if (!TryReadRefDictEntryLayout(reader, layout, entriesKlass, out int hashOff, out bool hashUnsigned, out int keyOff, out int valOff, out int stride))
            return;
        if (keyOff < 0) return;

        int readLimit = Math.Min((int)entriesLen, 96);
        byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, readLimit * stride);
        if (rawEntries == null) return;

        var dictGuards = new List<Godot4MemoryGuard>(ownerGuards.Count + 4);
        dictGuards.AddRange(ownerGuards);
        AddU64Guard(dictGuards, dictSlotAddr, dictPtr);
        AddU64Guard(dictGuards, dictPtr + (uint)layout.ObjectClassOffset, dictKlass);
        AddU64Guard(dictGuards, dictPtr + (uint)entriesOff, entriesPtr);
        AddU64Guard(dictGuards, entriesPtr + (uint)layout.ObjectClassOffset, entriesKlass);

        int emitted = 0;
        var usedStatNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < readLimit && emitted < 48 && specs.Count < scanLimit; i++)
        {
            int rowOff = i * stride;
            int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
            if (hashUnsigned ? hc == 0 : hc < 0) continue;
            ulong keyPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 8));
            ulong valPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + valOff, 8));
            if (!BoundedReader.Pointer(keyPtr) || !BoundedReader.Pointer(valPtr)) continue;
            if (!TryReadU64(reader, valPtr + (uint)layout.ObjectClassOffset, out ulong valKlass) || !BoundedReader.Pointer(valKlass)) continue;

            string? statName = TryExtractStatKeyName(reader, layout, keyPtr, depth: 0)
                ?? TryReadUnityObjectNativeName(reader, layout, keyPtr);
            if (string.IsNullOrEmpty(statName)) continue;
            statName = NormalizeResourceKeyName(statName);
            if (string.IsNullOrEmpty(statName) || !usedStatNames.Add(statName)) continue;

            ulong entryBase = entriesPtr + ManagedArrayDataOffset + (ulong)rowOff;
            ulong valSlot = entryBase + (uint)valOff;

            var entryGuards = new List<Godot4MemoryGuard>(dictGuards.Count + 2);
            entryGuards.AddRange(dictGuards);
            AddU64Guard(entryGuards, entryBase + (uint)keyOff, keyPtr);
            AddU64Guard(entryGuards, valSlot, valPtr);

            // Inspect direct numeric fields on valPtr or 1-hop stat-value wrapper (e.g., ModifiableFloat).
            if (!TryEmitStatValueObjectFields(reader, layout, imageName, ownerCls, ownerNs, memberPath, statName,
                    typeSlotAddr, staticDataPtr, valSlot, valPtr, valKlass, entryGuards, specs, scanLimit, allowWrapperHop: true))
                continue;
            emitted++;
        }
    }

    static bool TryEmitStatValueObjectFields(
        BoundedReader reader, Il2CppLayout layout,
        string imageName, string ownerCls, string ownerNs, string memberPath, string statName,
        ulong typeSlotAddr, ulong staticDataPtr, ulong valSlot, ulong valPtr, ulong valKlass,
        IReadOnlyList<Godot4MemoryGuard> baseGuards, List<FieldSpec> specs, int scanLimit, bool allowWrapperHop)
    {
        var scalarCandidates = new List<(string FieldName, byte Tk, int Offset, (string TargetType, double Min, double Max, bool IntOnly) Scalar)>();
        (string FieldName, int Offset)? wrapperRef = null;

        ulong cur = valKlass;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur); depth++)
        {
            if (!TryReadFieldCount(reader, cur, layout, out int fCount) || fCount <= 0 || fCount > 64) break;
            if (!TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase)) break;
            for (int i = 0; i < fCount; i++)
            {
                ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
                if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != cur) break;
                if (!TryReadU64(reader, fp + (uint)layout.FieldTypeOffset, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
                if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                    || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
                if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff)
                    || fOff < Il2CppObjectHeaderBytes || fOff > 0x200) continue;
                string? fn = ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64);
                if (string.IsNullOrWhiteSpace(fn)) continue;
                string clean = CleanBackingFieldName(fn);
                string low = clean.TrimStart('_').ToLowerInvariant();

                if (MapScalarType((byte)tk) is { } scalarInfo && scalarInfo.TargetType != "Bool")
                {
                    if (low is "basevalue" or "finalvalue" or "curvalue" or "currentvalue" or "value" or "modifiedvalue" or "totalvalue")
                        scalarCandidates.Add((clean, (byte)tk, fOff, scalarInfo));
                }
                else if (allowWrapperHop && wrapperRef == null && (byte)tk is MonoTypeClass or MonoTypeGenericInst)
                {
                    if (low.Contains("float", StringComparison.Ordinal) || low.Contains("value", StringComparison.Ordinal)
                        || low.Contains("stat", StringComparison.Ordinal) || low.Contains("modifi", StringComparison.Ordinal))
                        wrapperRef = (clean, fOff);
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong nextP) || nextP == cur) break;
            cur = nextP;
        }

        if (scalarCandidates.Count > 0)
        {
            foreach (var (fn, tk, fOff, scalarInfo) in scalarCandidates)
            {
                if (specs.Count >= scanLimit) break;
                string low = fn.TrimStart('_').ToLowerInvariant();
                string fieldLabel = scalarCandidates.Count == 1
                    ? statName
                    : low.Contains("base", StringComparison.Ordinal) ? $"{statName}_base"
                    : low.Contains("final", StringComparison.Ordinal) || low.Contains("total", StringComparison.Ordinal) ? $"{statName}_final"
                    : $"{statName}_{fn.TrimStart('_')}";
                specs.Add(BuildSpec(
                    typeSlotAddr, valKlass, staticDataPtr, valSlot, valPtr, valKlass, valPtr + (uint)fOff,
                    imageName, ownerCls, ownerNs, fieldLabel, singletonMember: null,
                    tk, scalarInfo, parentClassName: ownerCls, extraChainGuards: baseGuards));
            }
            return true;
        }

        if (allowWrapperHop && wrapperRef is { } wrap)
        {
            ulong wrapSlot = valPtr + (uint)wrap.Offset;
            if (!TryReadU64(reader, wrapSlot, out ulong wrapPtr) || !BoundedReader.Pointer(wrapPtr)) return false;
            if (!TryReadU64(reader, wrapPtr + (uint)layout.ObjectClassOffset, out ulong wrapKlass) || !BoundedReader.Pointer(wrapKlass)) return false;
            var wrapGuards = new List<Godot4MemoryGuard>(baseGuards.Count + 1);
            wrapGuards.AddRange(baseGuards);
            AddU64Guard(wrapGuards, valPtr + (uint)layout.ObjectClassOffset, valKlass);
            return TryEmitStatValueObjectFields(reader, layout, imageName, ownerCls, ownerNs, memberPath, statName,
                typeSlotAddr, staticDataPtr, wrapSlot, wrapPtr, wrapKlass, wrapGuards, specs, scanLimit, allowWrapperHop: false);
        }
        return false;
    }

    static string? TryExtractStatKeyName(BoundedReader reader, Il2CppLayout layout, ulong objPtr, int depth)
    {
        if (depth > 2 || !BoundedReader.Pointer(objPtr)) return null;
        if (!TryReadU64(reader, objPtr + (uint)layout.ObjectClassOffset, out ulong klass) || !BoundedReader.Pointer(klass)) return null;

        string? bestDirect = null;
        int bestScore = 0;
        var subRefs = new List<ulong>(3);

        ulong cur = klass;
        for (int p = 0; p < 3 && BoundedReader.Pointer(cur); p++)
        {
            if (!TryReadFieldCount(reader, cur, layout, out int fCount) || fCount <= 0 || fCount > 64) break;
            if (!TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase)) break;
            for (int i = 0; i < fCount; i++)
            {
                ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
                if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != cur) break;
                if (!TryReadU64(reader, fp + (uint)layout.FieldTypeOffset, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
                if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                    || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
                if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff)
                    || fOff < Il2CppObjectHeaderBytes || fOff > 0x200) continue;
                string? fn = ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64);
                if (string.IsNullOrWhiteSpace(fn)) continue;
                string low = CleanBackingFieldName(fn).TrimStart('_').ToLowerInvariant();
                if (low.Contains("guid", StringComparison.Ordinal) || low.Contains("path", StringComparison.Ordinal)
                    || low.Contains("icon", StringComparison.Ordinal) || low.Contains("desc", StringComparison.Ordinal))
                    continue;

                if ((byte)tk == MonoTypeString)
                {
                    int score = low is "name" or "statname" or "displayname" or "readableid" ? 100
                        : low is "key" or "locakey" or "id" or "title" ? 80
                        : 0;
                    if (score > bestScore && TryReadU64(reader, objPtr + (uint)fOff, out ulong strPtr))
                    {
                        string? s = ReadIl2CppString(reader, strPtr);
                        if (!string.IsNullOrWhiteSpace(s) && s.Length is >= 2 and <= 48)
                        {
                            bestScore = score;
                            bestDirect = s;
                        }
                    }
                }
                else if (depth < 2 && subRefs.Count < 3 && (byte)tk == MonoTypeClass
                    && (low.Contains("loca", StringComparison.Ordinal) || low.Contains("name", StringComparison.Ordinal)
                        || low.Contains("text", StringComparison.Ordinal) || low.Contains("label", StringComparison.Ordinal)))
                {
                    if (TryReadU64(reader, objPtr + (uint)fOff, out ulong subPtr) && BoundedReader.Pointer(subPtr))
                        subRefs.Add(subPtr);
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong nextP) || nextP == cur) break;
            cur = nextP;
        }

        if (!string.IsNullOrEmpty(bestDirect)) return bestDirect;
        foreach (ulong sub in subRefs)
        {
            if (TryExtractStatKeyName(reader, layout, sub, depth + 1) is { Length: > 0 } nested)
                return nested;
        }
        return null;
    }

    static string NormalizeStatKeyName(string raw)
    {
        string s = raw.Trim();
        foreach (string prefix in new[] { "Name_", "Stat_", "Attr_", "GUI_", "Stats_", "Label_" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && s.Length > prefix.Length + 1)
                s = s[prefix.Length..];
        }
        var chars = s.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray();
        return chars.Length is >= 2 and <= 40 ? new string(chars) : "";
    }

    static bool TryReadRefDictEntryLayout(
        BoundedReader reader, Il2CppLayout layout, ulong entriesKlass,
        out int hashOff, out bool hashUnsigned, out int keyOff, out int valOff, out int stride)
    {
        hashOff = -1; hashUnsigned = false; keyOff = -1; valOff = -1; stride = 0;
        if (!TryReadU64(reader, entriesKlass + (uint)layout.ClassElementClassOffset, out ulong entryKlass)
            || !BoundedReader.Pointer(entryKlass))
            return false;
        if (!TryReadFieldCount(reader, entryKlass, layout, out int fCount) || fCount < 3 || fCount > 12)
            return false;
        if (!TryReadU64(reader, entryKlass + (uint)layout.ClassFieldsOffset, out ulong fPtr)
            || !BoundedReader.Pointer(fPtr))
            return false;

        var fields = new List<(string Name, byte Tk, int Offset)>(fCount);
        int minOff = int.MaxValue;
        for (int i = 0; i < fCount; i++)
        {
            ulong fp = fPtr + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != entryKlass) break;
            if (!TryReadU64(reader, fp + (uint)layout.FieldTypeOffset, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
            if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
            if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 0 || fOff > 0x100) continue;
            string? fn = ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 64);
            if (string.IsNullOrEmpty(fn)) continue;
            fields.Add((fn, (byte)tk, fOff));
            if (fOff < minOff) minOff = fOff;
        }
        if (fields.Count < 3) return false;
        int headerSub = minOff >= Il2CppObjectHeaderBytes ? Il2CppObjectHeaderBytes : 0;
        int maxEnd = 0;
        foreach (var (fn, tk, fOff) in fields)
        {
            int uOff = fOff - headerSub;
            if (uOff < 0 || uOff > 64) return false;
            int sz = EstimateFieldByteSize(tk);
            if (fn is "hashCode" or "_hashCode") { hashOff = uOff; hashUnsigned = tk == MonoTypeU4; sz = 4; }
            else if (fn is "key" or "_key")
            {
                if (tk is MonoTypeClass or MonoTypeGenericInst or MonoTypeString) { keyOff = uOff; sz = 8; }
            }
            else if (fn is "value" or "_value")
            {
                if (tk is not (MonoTypeClass or MonoTypeGenericInst)) return false;
                valOff = uOff;
                sz = 8;
            }
            if (sz <= 0) sz = 8;
            if (uOff + sz > maxEnd) maxEnd = uOff + sz;
        }
        if (hashOff < 0 || valOff < 0) return false;
        stride = ((maxEnd + 7) / 8) * 8;
        if (layout.ClassElementSizeOffset >= 0
            && TryReadI32(reader, entriesKlass + (uint)layout.ClassElementSizeOffset, out int exactStride)
            && exactStride >= maxEnd && exactStride <= 128)
            stride = exactStride;
        return stride is >= 16 and <= 128;
    }
}
