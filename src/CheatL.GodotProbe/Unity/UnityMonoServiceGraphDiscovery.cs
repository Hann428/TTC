// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using CheatL.Core;

namespace CheatL.GodotProbe.Unity;

internal static partial class UnityMonoRuntimeDiscovery
{
    static bool IsMonoServiceLocatorClass(string? clsName)
    {
        if (string.IsNullOrWhiteSpace(clsName)) return false;
        string low = clsName.ToLowerInvariant();
        return low.Contains("serviceprovider", StringComparison.Ordinal)
            || low.Contains("servicelocator", StringComparison.Ordinal)
            || low.Contains("serviceregistry", StringComparison.Ordinal)
            || low.Contains("dicontainer", StringComparison.Ordinal)
            || low.Contains("gameservices", StringComparison.Ordinal);
    }

    static bool IsMonoServiceCollectionField(string ownerClsName, string fieldName)
    {
        string fLow = fieldName.TrimStart('_').ToLowerInvariant();
        if (IsMonoServiceLocatorClass(ownerClsName))
            return fLow.Contains("service", StringComparison.Ordinal)
                || fLow.Contains("handler", StringComparison.Ordinal)
                || fLow.Contains("manager", StringComparison.Ordinal)
                || fLow.Contains("system", StringComparison.Ordinal);
        return fLow is "services" or "type2service" or "servicemap" or "handlers" or "gamehandlers";
    }

    internal static bool IsMonoUiViewBaseClassName(string? baseClsName)
    {
        if (string.IsNullOrWhiteSpace(baseClsName)) return false;
        string raw = baseClsName.Trim();
        int tick = raw.IndexOf('`');
        if (tick > 0) raw = raw[..tick];
        string low = raw.ToLowerInvariant();
        if (low is "object" or "monobehaviour" or "component" or "behaviour" or "scriptableobject" or "valuetype")
            return false;
        if (low is "uibehaviour" or "graphic" or "maskablegraphic" or "selectable" or "canvasgroup"
            or "uiform" or "uiformlogic" or "uilayer" or "uiroot" or "uibase" or "baseui"
            or "baseuiaction" or "uipanel" or "uiwindow" or "uiview" or "uidialog" or "uiscreen" or "uipopup")
            return true;
        if (low.StartsWith("baseui", StringComparison.Ordinal))
            return true;
        return low.EndsWith("uibase", StringComparison.Ordinal)
            || low.EndsWith("uiaction", StringComparison.Ordinal)
            || low.EndsWith("uipanel", StringComparison.Ordinal)
            || low.EndsWith("uiwindow", StringComparison.Ordinal)
            || low.EndsWith("uiview", StringComparison.Ordinal)
            || low.EndsWith("uidialog", StringComparison.Ordinal)
            || low.EndsWith("uiscreen", StringComparison.Ordinal)
            || low.EndsWith("uipopup", StringComparison.Ordinal)
            || low.EndsWith("uiwidget", StringComparison.Ordinal)
            || low.EndsWith("uicontroller", StringComparison.Ordinal)
            || low.EndsWith("windowbase", StringComparison.Ordinal)
            || low.EndsWith("panelbase", StringComparison.Ordinal)
            || low.EndsWith("dialogbase", StringComparison.Ordinal)
            || low.EndsWith("viewbase", StringComparison.Ordinal)
            || low.EndsWith("hudbase", StringComparison.Ordinal)
            || low.EndsWith("screenbase", StringComparison.Ordinal)
            || low.EndsWith("popupbase", StringComparison.Ordinal);
    }

    static bool IsMonoUiViewClass(BoundedReader reader, MonoLayout layout, ulong klassPtr, string? clsName)
    {
        if (layout.ClassParentOffset < 0 || !BoundedReader.Pointer(klassPtr)) return false;
        // Positive protection: never suppress dedicated gameplay core classes unless an ancestor is explicitly a UI framework base.
        ulong cur = klassPtr;
        for (int depth = 0; depth < 5; depth++)
        {
            if (!TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent)
                || !BoundedReader.Pointer(parent) || parent == cur)
                break;
            string? pName = ReadCString(reader,
                TryReadU64(reader, parent + (uint)layout.ClassNameOffset, out ulong pnp) ? pnp : 0, 128);
            if (IsMonoUiViewBaseClassName(pName))
                return true;
            cur = parent;
        }
        return false;
    }

    internal static bool IsMonoEntityListField(string fieldName)
    {
        string low = EngineFieldNames.StripMemberPrefixes(fieldName).ToLowerInvariant();
        return low is "cities" or "villages" or "towns" or "settlements" or "colonies"
            or "giants" or "titans" or "heroes" or "players" or "characters" or "parties"
            or "factions" or "nations" or "empires" or "kingdoms" or "clans" or "tribes" or "civilizations"
            or "teams" or "companies" or "corporations" or "fleets" or "ships" or "species"
            or "diseases" or "plagues" or "agents" or "actors"
            or "armies" or "units" or "squads"
            or "staff" or "members" or "partymembers" or "roles" or "roster"
            or "fighters" or "combatants" or "contestants" or "participants" or "allies" or "companions"
            or "champions" or "runners" or "drivers" or "pilots" or "avatars" or "mechs" or "mechas"
            or "wands" or "weapons" or "staves" or "staffs" or "guns" or "firearms"
            or "equippedweapons" or "activeweapons" or "loadout";
    }

    static bool IsSmallPrimaryActorListCandidate(string ownerClsName, string fieldName)
    {
        string oLow = ownerClsName.ToLowerInvariant();
        if (!(oLow.Contains("world", StringComparison.Ordinal) || oLow.Contains("game", StringComparison.Ordinal)
            || oLow.Contains("session", StringComparison.Ordinal) || oLow.Contains("simulation", StringComparison.Ordinal)
            || oLow.Contains("match", StringComparison.Ordinal) || oLow.Contains("battle", StringComparison.Ordinal)
            || oLow.Contains("combat", StringComparison.Ordinal) || oLow.Contains("turn", StringComparison.Ordinal)
            || oLow.Contains("party", StringComparison.Ordinal) || oLow.Contains("board", StringComparison.Ordinal)
            || oLow.Contains("stage", StringComparison.Ordinal) || oLow.Contains("mission", StringComparison.Ordinal)
            || oLow.Contains("campaign", StringComparison.Ordinal)))
            return false;
        if (oLow.Contains("screen", StringComparison.Ordinal) || oLow.Contains("ui", StringComparison.Ordinal)
            || oLow.Contains("view", StringComparison.Ordinal) || oLow.Contains("panel", StringComparison.Ordinal)
            || oLow.Contains("popup", StringComparison.Ordinal) || oLow.Contains("lobby", StringComparison.Ordinal))
            return false;
        string fLow = EngineFieldNames.StripMemberPrefixes(fieldName).ToLowerInvariant();
        if (fLow.Length < 3 || IsVisualOrAudioNoiseField(fieldName)) return false;
        if (fLow.Contains("news", StringComparison.Ordinal) || fLow.Contains("popup", StringComparison.Ordinal)
            || fLow.Contains("event", StringComparison.Ordinal) || fLow.Contains("log", StringComparison.Ordinal)
            || fLow.Contains("message", StringComparison.Ordinal) || fLow.Contains("achieve", StringComparison.Ordinal)
            || fLow.Contains("icon", StringComparison.Ordinal) || fLow.Contains("vehicle", StringComparison.Ordinal)
            || fLow.Contains("history", StringComparison.Ordinal) || fLow.Contains("chat", StringComparison.Ordinal)
            || fLow.Contains("prefab", StringComparison.Ordinal) || fLow.Contains("pool", StringComparison.Ordinal)
            || fLow.Contains("ui", StringComparison.Ordinal) || fLow.Contains("button", StringComparison.Ordinal)
            || fLow.Contains("gene", StringComparison.Ordinal) || fLow.Contains("tutorial", StringComparison.Ordinal)
            || fLow.Contains("replay", StringComparison.Ordinal) || fLow.Contains("endturn", StringComparison.Ordinal)
            || fLow.Contains("countr", StringComparison.Ordinal) || fLow.Contains("model", StringComparison.Ordinal)
            || fLow.Contains("effect", StringComparison.Ordinal) || fLow.Contains("arrow", StringComparison.Ordinal)
            || fLow.Contains("build", StringComparison.Ordinal) || fLow.Contains("grid", StringComparison.Ordinal))
            return false;
        return true;
    }

    internal static (int Score, int StatHits, bool HasOwnershipFlag) ScoreMonoActorElementOwnership(
        BoundedReader reader, MonoLayout layout, ulong elemPtr, ulong elemKlass)
    {
        int score = 0;
        int statHits = 0;
        bool hasOwnershipFlag = false;
        ulong cur = elemKlass;
        for (int depth = 0; depth < 4 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadMonoClassFieldCount(reader, layout, cur, out int fc) && fc is > 0 and <= 256
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase) && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fc; i++)
                {
                    ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != cur) break;
                    if (!TryReadU64(reader, fp, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
                    if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
                    if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff)
                        || fOff < MonoObjectHeaderBytes || fOff >= 0x4000) continue;
                    string fn = NormalizeFieldName(
                        ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
                    if (fn.Length == 0) continue;
                    string tok = EngineFieldNames.GameplayToken(fn);
                    if ((byte)tk == MonoTypeBoolean)
                    {
                        byte[]? b = reader.Raw(elemPtr + (uint)fOff, 1);
                        if (b == null || b.Length != 1) continue;
                        bool val = b[0] != 0;
                        if (tok is "self" or "isself" or "local" or "islocal" or "islocalplayer"
                            or "isplayer" or "ishuman" or "ismain" or "ismainplayer"
                            or "iscontrolled" or "isuser" or "usercontrolled" or "humancontrolled")
                        {
                            hasOwnershipFlag = true;
                            if (val) score += 500;
                        }
                        else if (tok is "useai" or "isai" or "ai" or "isbot" or "bot"
                            or "iscomputer" or "iscpu" or "isnpc" or "isenemy" or "isboss" or "boss"
                            or "isremote" or "isopponent")
                        {
                            hasOwnershipFlag = true;
                            if (val) score -= 250;
                        }
                    }
                    else if (MapScalarType((byte)tk) != null)
                    {
                        if (EngineFieldNames.IsMoney(tok) || EngineFieldNames.IsCurrentHealth(tok)
                            || EngineFieldNames.IsCurrentMana(tok)
                            || tok is "hp" or "maxhp" or "health" or "maxhealth" or "luck" or "level"
                                or "exp" or "score" or "energy" or "stamina" or "dicenum" or "nowdicenum"
                                or "maxcard" or "nowusecardnum" or "actionpoints" or "movepoints")
                        {
                            statHits++;
                        }
                    }
                }
            }
            if (layout.ClassParentOffset < 0
                || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong next)
                || next == cur)
                break;
            cur = next;
        }
        score += Math.Min(statHits * 15, 90);
        return (score, statHits, hasOwnershipFlag);
    }

    static void TryCollectMonoEntityArray(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string fieldName,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        ulong arraySlotAddr,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        int nestedDepth, HashSet<ulong> visitedObjects,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards,
        MonoParallelNameCatalog? nameCatalog)
    {
        if (specs.Count >= maxCount || nestedDepth > 2 || layout.ClassElementClassOffset < 0) return;
        bool isEntityCol = IsMonoEntityListField(fieldName);
        bool isSmallRootList = !isEntityCol && nestedDepth <= 1 && IsSmallPrimaryActorListCandidate(ownerClsName, fieldName);
        if (!isEntityCol && !isSmallRootList) return;

        if (!TryReadU64(reader, arraySlotAddr, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr)) return;
        if (!TryReadU64(reader, arrPtr, out ulong arrVt) || !BoundedReader.Pointer(arrVt)) return;
        if (!TryReadU64(reader, arrVt, out ulong arrKlass) || !BoundedReader.Pointer(arrKlass)) return;
        if (!TryReadU64(reader, arrPtr + ManagedArrayLengthOffset, out ulong arrLen)
            || arrLen == 0 || arrLen > (ulong)(isSmallRootList ? 8 : 16))
            return;
        if (!TryReadU64(reader, arrKlass + (uint)layout.ClassElementClassOffset, out ulong elemKlass)
            || !BoundedReader.Pointer(elemKlass))
            return;
        if (IsMonoValueTypeClass(reader, layout, elemKlass)) return;
        string? declElemName = ReadCString(reader,
            TryReadU64(reader, elemKlass + (uint)layout.ClassNameOffset, out ulong ecn) ? ecn : 0, 128);
        string declElemNs = ReadCString(reader,
            TryReadU64(reader, elemKlass + (uint)layout.ClassNamespaceOffset, out ulong ecns) ? ecns : 0, 128) ?? "";
        if (string.IsNullOrWhiteSpace(declElemName) || declElemName.EndsWith("*", StringComparison.Ordinal)
            || declElemName is "String" or "Object"
            || IsNoiseNamespace(declElemNs) || IsCompilerGeneratedNoise(declElemName)
            || InferUnityClassTopology(declElemName) == "tool"
            || IsMonoUiViewClass(reader, layout, elemKlass, declElemName))
            return;

        int limit = Math.Min((int)arrLen, 12);
        byte[]? rawPtrs = reader.Raw(arrPtr + ManagedArrayDataOffset, limit * 8);
        if (rawPtrs == null) return;

        var discovered = new List<(int OwnershipScore, int Index, ulong SlotAddr, ulong ElemPtr, ulong ElemVt, ulong ElemKlass, string ElemName, string ElemNs, List<Godot4MemoryGuard> Guards)>();
        for (int i = 0; i < limit; i++)
        {
            ulong eSlot = arrPtr + ManagedArrayDataOffset + (ulong)(i * 8);
            ulong ePtr = BinaryPrimitives.ReadUInt64LittleEndian(rawPtrs.AsSpan(i * 8, 8));
            if (!BoundedReader.Pointer(ePtr) || visitedObjects.Contains(ePtr)) continue;
            if (!TryReadU64(reader, ePtr, out ulong eVt) || !BoundedReader.Pointer(eVt)) continue;
            if (!TryReadU64(reader, eVt, out ulong eKlass) || !BoundedReader.Pointer(eKlass)) continue;
            string? eName = ReadCString(reader, TryReadU64(reader, eKlass + (uint)layout.ClassNameOffset, out ulong ren) ? ren : 0, 128);
            string eNs = ReadCString(reader, TryReadU64(reader, eKlass + (uint)layout.ClassNamespaceOffset, out ulong rens) ? rens : 0, 128) ?? "";
            if (string.IsNullOrWhiteSpace(eName) || IsNoiseNamespace(eNs) || IsCompilerGeneratedNoise(eName)
                || InferUnityClassTopology(eName) == "tool" || IsMonoUiViewClass(reader, layout, eKlass, eName))
                continue;

            var (ownScore, statHits, hasOwnFlag) = ScoreMonoActorElementOwnership(reader, layout, ePtr, eKlass);
            if (isSmallRootList && statHits == 0 && !hasOwnFlag)
                continue;

            var g = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 6);
            if (extraChainGuards != null) g.AddRange(extraChainGuards);
            if (staticSlotAddr != 0 && objPtr != 0) AddU64Guard(g, staticSlotAddr, objPtr);
            if (objPtr != 0 && objVtable != 0) AddU64Guard(g, objPtr, objVtable);
            AddU64Guard(g, arraySlotAddr, arrPtr);
            AddU64Guard(g, arrPtr, arrVt);
            AddU64Guard(g, arrPtr + ManagedArrayLengthOffset, arrLen);
            AddU64Guard(g, eSlot, ePtr);
            discovered.Add((ownScore, i, eSlot, ePtr, eVt, eKlass, eName, eNs, g));
        }
        if (discovered.Count == 0) return;

        bool hasExplicitLocalPlayer = discovered.Any(static d => d.OwnershipScore >= 400);
        var selected = hasExplicitLocalPlayer
            ? discovered.Where(static d => d.OwnershipScore >= 400).OrderByDescending(static d => d.OwnershipScore).ThenBy(static d => d.Index).Take(4).ToList()
            : discovered.Where(static d => d.OwnershipScore >= 0).OrderByDescending(static d => d.OwnershipScore).ThenBy(static d => d.Index).Take(4).ToList();

        int expanded = 0;
        foreach (var item in selected)
        {
            if (specs.Count >= maxCount) break;
            if (!visitedObjects.Add(item.ElemPtr)) continue;
            expanded++;
            string tag = expanded > 1 ? $"{fieldName}_{expanded}" : fieldName;
            CollectSingletonInstanceFields(
                reader, layout, imageName, ownerClsName, ownerClsNs, tag,
                item.SlotAddr, item.ElemPtr, item.ElemVt, item.ElemKlass, specs, maxCount,
                parentClassName ?? ownerClsName, staticSlotAddr, objPtr,
                nestedDepth + 1, visitedObjects, item.Guards, nameCatalog,
                isLocalPlayerEntity: hasExplicitLocalPlayer);
        }
    }

    static int ScoreMonoGameplayServiceClass(string? clsName, string clsNs)
    {
        if (string.IsNullOrWhiteSpace(clsName)) return 0;
        string low = clsName.ToLowerInvariant();
        string nsLow = clsNs.ToLowerInvariant();
        if (IsNoiseNamespace(clsNs) || IsCompilerGeneratedNoise(clsName) || InferUnityClassTopology(clsName) == "tool")
            return 0;
        if (nsLow.Contains(".ui", StringComparison.Ordinal) || nsLow.EndsWith("ui", StringComparison.Ordinal)
            || low.Contains("popup", StringComparison.Ordinal) || low.Contains("notification", StringComparison.Ordinal)
            || low.Contains("tutorial", StringComparison.Ordinal) || low.Contains("codex", StringComparison.Ordinal)
            || low.Contains("moment", StringComparison.Ordinal) || low.Contains("feedback", StringComparison.Ordinal)
            || low.Contains("audio", StringComparison.Ordinal) || low.Contains("music", StringComparison.Ordinal)
            || low.Contains("camera", StringComparison.Ordinal) || low.Contains("input", StringComparison.Ordinal)
            || low.Contains("visual", StringComparison.Ordinal) || low.Contains("shader", StringComparison.Ordinal)
            || low.Contains("random", StringComparison.Ordinal) || low.Contains("autosav", StringComparison.Ordinal)
            || low.Contains("steam", StringComparison.Ordinal) || low.Contains("platform", StringComparison.Ordinal)
            || low.Contains("analytic", StringComparison.Ordinal) || low.Contains("telemetry", StringComparison.Ordinal))
            return 0;

        int score = 0;
        if (low is "session" or "gamesession" or "planetsession" or "gameplaycontroller" or "humanity")
            score += 180;
        if (low.Contains("economy", StringComparison.Ordinal) || low.Contains("resource", StringComparison.Ordinal)
            || low.Contains("currency", StringComparison.Ordinal) || low.Contains("wallet", StringComparison.Ordinal))
            score += 140;
        if (low.Contains("player", StringComparison.Ordinal) || low.Contains("hero", StringComparison.Ordinal)
            || low.Contains("city", StringComparison.Ordinal) || low.Contains("giant", StringComparison.Ordinal)
            || low.Contains("worldstage", StringComparison.Ordinal) || low.Contains("world", StringComparison.Ordinal)
            || low.Contains("planet", StringComparison.Ordinal))
            score += 110;
        if (low.Contains("gameplay", StringComparison.Ordinal) || low.Contains("session", StringComparison.Ordinal)
            || low.Contains("stage", StringComparison.Ordinal) || low.Contains("era", StringComparison.Ordinal)
            || low.Contains("shop", StringComparison.Ordinal) || low.Contains("inventory", StringComparison.Ordinal)
            || low.Contains("experience", StringComparison.Ordinal) || low.Contains("prosperity", StringComparison.Ordinal))
            score += 90;
        if (low.EndsWith("controller", StringComparison.Ordinal) || low.EndsWith("manager", StringComparison.Ordinal)
            || low.EndsWith("system", StringComparison.Ordinal) || low.EndsWith("service", StringComparison.Ordinal))
            score += 20;
        return score;
    }

    static bool IsMonoObjectKeyDictField(string fieldName, string ownerCls)
    {
        string fLow = fieldName.TrimStart('_').ToLowerInvariant();
        string oLow = ownerCls.ToLowerInvariant();
        if (oLow.Contains("config", StringComparison.Ordinal) || oLow.Contains("setting", StringComparison.Ordinal)
            || oLow.Contains("preset", StringComparison.Ordinal) || oLow.Contains("template", StringComparison.Ordinal)
            || oLow.Contains("summary", StringComparison.Ordinal) || oLow.Contains("savefile", StringComparison.Ordinal))
            return false;
        if (fLow.Contains("cache", StringComparison.Ordinal) || fLow.Contains("spent", StringComparison.Ordinal)
            || fLow.Contains("locked", StringComparison.Ordinal) || fLow.Contains("random", StringComparison.Ordinal)
            || fLow.Contains("history", StringComparison.Ordinal) || fLow.Contains("listener", StringComparison.Ordinal)
            || fLow.Contains("translation", StringComparison.Ordinal) || fLow.Contains("indexbykey", StringComparison.Ordinal)
            || fLow.Contains("collision", StringComparison.Ordinal) || fLow.Contains("buycount", StringComparison.Ordinal)
            || fLow.Contains("favorism", StringComparison.Ordinal) || fLow.Contains("claimed", StringComparison.Ordinal)
            || fLow.Contains("mainquests", StringComparison.Ordinal) || fLow.Contains("stacks", StringComparison.Ordinal))
            return false;
        return fLow.Contains("resource", StringComparison.Ordinal) || fLow.Contains("point", StringComparison.Ordinal)
            || fLow.Contains("currency", StringComparison.Ordinal) || fLow.Contains("stat", StringComparison.Ordinal)
            || fLow.Contains("yield", StringComparison.Ordinal) || fLow.Contains("stock", StringComparison.Ordinal)
            || fLow.Contains("wallet", StringComparison.Ordinal) || fLow.Contains("amount", StringComparison.Ordinal)
            || fLow.Contains("draft", StringComparison.Ordinal) || fLow.Contains("inventory", StringComparison.Ordinal);
    }

    static bool TryUnwrapMonoInnerDictionary(
        BoundedReader reader, MonoLayout layout,
        ulong wrapperSlotAddr, ulong wrapperPtr, ulong wrapperVtable, ulong wrapperKlass, string wrapperClsName, string wrapperClsNs,
        out ulong dictSlotAddr, out ulong dictPtr, out ulong dictVtable, out ulong dictKlass,
        out List<Godot4MemoryGuard> unwrapGuards)
    {
        dictSlotAddr = wrapperSlotAddr;
        dictPtr = wrapperPtr;
        dictVtable = wrapperVtable;
        dictKlass = wrapperKlass;
        unwrapGuards = [];
        if (IsGenericDictionaryClass(wrapperClsName, wrapperClsNs))
            return true;

        string low = wrapperClsName.ToLowerInvariant();
        if (!low.Contains("dictionary", StringComparison.Ordinal) && !low.Contains("dict", StringComparison.Ordinal)
            && !low.Contains("map", StringComparison.Ordinal) && !low.Contains("table", StringComparison.Ordinal))
            return false;

        ulong cur = wrapperKlass;
        for (int hop = 0; hop < 3 && BoundedReader.Pointer(cur); hop++)
        {
            if (TryReadMonoClassFieldCount(reader, layout, cur, out int fc) && fc > 0 && fc <= 32
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase) && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fc; i++)
                {
                    ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong fpParent) || fpParent != cur) break;
                    if (!TryReadU64(reader, fp, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
                    if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs) || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadI8(reader, tp + (uint)layout.TypeKindOffset, out sbyte tk) || (byte)tk is not (MonoTypeClass or MonoTypeGenericInst)) continue;
                    if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < MonoObjectHeaderBytes || fOff > 0x100) continue;
                    string fn = NormalizeFieldName(ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
                    string fnLow = fn.TrimStart('_').ToLowerInvariant();
                    if (fnLow is not ("dict" or "dictionary" or "inner" or "mdictionary" or "backingdictionary" or "map"))
                        continue;

                    ulong innerSlot = wrapperPtr + (uint)fOff;
                    if (!TryReadU64(reader, innerSlot, out ulong innerPtr) || !BoundedReader.Pointer(innerPtr)) continue;
                    if (!TryReadU64(reader, innerPtr, out ulong innerVt) || !BoundedReader.Pointer(innerVt)) continue;
                    if (!TryReadU64(reader, innerVt, out ulong innerK) || !BoundedReader.Pointer(innerK)) continue;
                    string? innerName = ReadCString(reader, TryReadU64(reader, innerK + (uint)layout.ClassNameOffset, out ulong icn) ? icn : 0, 128);
                    string innerNs = ReadCString(reader, TryReadU64(reader, innerK + (uint)layout.ClassNamespaceOffset, out ulong icns) ? icns : 0, 128) ?? "";
                    if (!IsGenericDictionaryClass(innerName, innerNs)) continue;

                    AddU64Guard(unwrapGuards, wrapperSlotAddr, wrapperPtr);
                    AddU64Guard(unwrapGuards, wrapperPtr, wrapperVtable);
                    dictSlotAddr = innerSlot;
                    dictPtr = innerPtr;
                    dictVtable = innerVt;
                    dictKlass = innerK;
                    return true;
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent) || parent == cur)
                break;
            cur = parent;
        }
        return false;
    }

    static bool TryUnwrapMonoInnerList(
        BoundedReader reader, MonoLayout layout,
        ulong wrapperSlotAddr, ulong wrapperPtr, ulong wrapperVtable, ulong wrapperKlass, string wrapperClsName, string wrapperClsNs,
        out ulong listSlotAddr, out ulong listPtr, out ulong listVtable, out ulong listKlass,
        out List<Godot4MemoryGuard> unwrapGuards)
    {
        listSlotAddr = wrapperSlotAddr;
        listPtr = wrapperPtr;
        listVtable = wrapperVtable;
        listKlass = wrapperKlass;
        unwrapGuards = [];
        if (IsGenericListClass(wrapperClsName, wrapperClsNs))
            return true;

        string low = wrapperClsName.ToLowerInvariant();
        if (!low.Contains("list", StringComparison.Ordinal) && !low.Contains("collection", StringComparison.Ordinal))
            return false;

        ulong cur = wrapperKlass;
        for (int hop = 0; hop < 4 && BoundedReader.Pointer(cur); hop++)
        {
            if (TryReadMonoClassFieldCount(reader, layout, cur, out int fc) && fc > 0 && fc <= 32
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase) && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fc; i++)
                {
                    ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong fpParent) || fpParent != cur) break;
                    if (!TryReadU64(reader, fp, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
                    if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs) || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadI8(reader, tp + (uint)layout.TypeKindOffset, out sbyte tk) || (byte)tk is not (MonoTypeClass or MonoTypeGenericInst)) continue;
                    if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < MonoObjectHeaderBytes || fOff > 0x100) continue;
                    string fn = NormalizeFieldName(ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
                    string fnLow = fn.TrimStart('_').ToLowerInvariant();
                    if (fnLow is not ("items" or "list" or "inner" or "elements" or "values"))
                        continue;

                    ulong innerSlot = wrapperPtr + (uint)fOff;
                    if (!TryReadU64(reader, innerSlot, out ulong innerPtr) || !BoundedReader.Pointer(innerPtr)) continue;
                    if (!TryReadU64(reader, innerPtr, out ulong innerVt) || !BoundedReader.Pointer(innerVt)) continue;
                    if (!TryReadU64(reader, innerVt, out ulong innerK) || !BoundedReader.Pointer(innerK)) continue;
                    string? innerName = ReadCString(reader, TryReadU64(reader, innerK + (uint)layout.ClassNameOffset, out ulong icn) ? icn : 0, 128);
                    string innerNs = ReadCString(reader, TryReadU64(reader, innerK + (uint)layout.ClassNamespaceOffset, out ulong icns) ? icns : 0, 128) ?? "";
                    if (!IsGenericListClass(innerName, innerNs)) continue;

                    AddU64Guard(unwrapGuards, wrapperSlotAddr, wrapperPtr);
                    AddU64Guard(unwrapGuards, wrapperPtr, wrapperVtable);
                    listSlotAddr = innerSlot;
                    listPtr = innerPtr;
                    listVtable = innerVt;
                    listKlass = innerK;
                    return true;
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent) || parent == cur)
                break;
            cur = parent;
        }
        return false;
    }

    static bool TryReadMonoDictionaryRefEntries(
        BoundedReader reader, MonoLayout layout, ulong entriesArrKlass,
        out int stride, out int hashOff, out int nextOff, out int keyOff, out bool keyIsString,
        out int valOff, out byte valTk, out (string TargetType, double Min, double Max, bool IntOnly) valScalar,
        bool valueMustBeRefObject)
    {
        stride = 0; hashOff = -1; nextOff = -1; keyOff = -1; keyIsString = false;
        valOff = -1; valTk = 0; valScalar = default;
        if (layout.ClassElementClassOffset < 0) return false;
        if (!TryReadU64(reader, entriesArrKlass + (uint)layout.ClassElementClassOffset, out ulong entryKlass)
            || !BoundedReader.Pointer(entryKlass))
            return false;
        if (!TryReadMonoClassFieldCount(reader, layout, entryKlass, out int fc) || fc is < 3 or > 8) return false;
        if (!TryReadU64(reader, entryKlass + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase)) return false;

        int maxEnd = 0;
        for (int i = 0; i < fc; i++)
        {
            ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong fpParent) || fpParent != entryKlass) break;
            if (!TryReadU64(reader, fp, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
            if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs) || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI8(reader, tp + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
            if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int rawOff) || rawOff < MonoObjectHeaderBytes || rawOff > 0x100) continue;
            int uOff = rawOff - MonoObjectHeaderBytes;
            string fn = NormalizeFieldName(ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
            int fSz = 8;
            if (fn is "hashCode" or "_hashCode") { hashOff = uOff; fSz = 4; }
            else if (fn is "next" or "_next") { nextOff = uOff; fSz = 4; }
            else if (fn is "key" or "_key")
            {
                if ((byte)tk is not (MonoTypeClass or MonoTypeGenericInst or MonoTypeString)) return false;
                keyOff = uOff;
                keyIsString = (byte)tk == MonoTypeString;
                fSz = 8;
            }
            else if (fn is "value" or "_value")
            {
                if (valueMustBeRefObject)
                {
                    if ((byte)tk is not (MonoTypeClass or MonoTypeGenericInst)) return false;
                    valOff = uOff; valTk = (byte)tk; fSz = 8;
                }
                else
                {
                    if (MapScalarType((byte)tk) is not { } sc || sc.TargetType == "Bool") return false;
                    valOff = uOff; valTk = (byte)tk; valScalar = sc;
                    fSz = (byte)tk is MonoTypeI8 or MonoTypeU8 or MonoTypeR8 ? 8 : 4;
                }
            }
            if (uOff + fSz > maxEnd) maxEnd = uOff + fSz;
        }
        if (hashOff < 0 || nextOff < 0 || keyOff < 0 || valOff < 0) return false;
        stride = ComputeMonoValueTypeInlineSize(reader, layout, entryKlass);
        if (stride < maxEnd || stride > 160)
            stride = ((maxEnd + 7) / 8) * 8;
        return stride is >= 16 and <= 160;
    }

    // Removed entries can retain both the old hash and the old key.
    static bool IsLinkedEntry(int index, int count, int next) =>
        next >= -1 && next < count && next != index;

    static string? ResolveMonoKeyObjectLabel(BoundedReader reader, MonoLayout layout, ulong keyPtr, bool keyIsString)
    {
        if (!BoundedReader.Pointer(keyPtr)) return null;
        if (keyIsString)
            return NormalizeHarvestedSettingName(ReadMonoString(reader, keyPtr));

        if (!TryReadU64(reader, keyPtr, out ulong keyVt) || !BoundedReader.Pointer(keyVt)) return null;
        if (!TryReadU64(reader, keyVt, out ulong keyKlass) || !BoundedReader.Pointer(keyKlass)) return null;

        int strOff = FindMonoStringFieldOffset(reader, layout, keyKlass, "DisplayName", "VisualName", "Name", "Title", "Key", "Id");
        if (strOff >= MonoObjectHeaderBytes
            && TryReadU64(reader, keyPtr + (uint)strOff, out ulong sPtr)
            && NormalizeHarvestedSettingName(ReadMonoString(reader, sPtr)) is { Length: > 0 } strName)
            return strName;

        int cachedOff = -1;
        if (InheritsFromUnityObject(reader, layout, keyKlass, ref cachedOff) && cachedOff >= MonoObjectHeaderBytes)
        {
            if (NormalizeHarvestedSettingName(TryReadMonoUnityObjectNativeName(reader, keyPtr, cachedOff)) is { Length: > 0 } nativeName)
                return nativeName;
        }
        return null;
    }

    static bool TryCollectMonoObjectKeyPrimitiveDictionary(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string fieldName,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        ulong wrapperSlotAddr, ulong wrapperPtr, ulong wrapperVtable, ulong wrapperKlass, string wrapperClsName, string wrapperClsNs,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards)
    {
        if (specs.Count >= maxCount || !IsMonoObjectKeyDictField(fieldName, ownerClsName)) return false;
        if (!TryUnwrapMonoInnerDictionary(reader, layout, wrapperSlotAddr, wrapperPtr, wrapperVtable, wrapperKlass, wrapperClsName, wrapperClsNs,
                out ulong dictSlotAddr, out ulong dictPtr, out ulong dictVt, out ulong dictKlass, out var unwrapGuards))
            return false;

        if (!TryFindMonoInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return false;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int count) || count is <= 0 or > 64) return false;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr)) return false;
        if (!TryReadU64(reader, entriesPtr, out ulong entriesVt) || !BoundedReader.Pointer(entriesVt)) return false;
        if (!TryReadU64(reader, entriesVt, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass)) return false;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) || entriesLen < (ulong)count || entriesLen > 512) return false;

        if (!TryReadMonoDictionaryRefEntries(reader, layout, entriesKlass,
                out int stride, out int hashOff, out int nextOff, out int keyOff, out bool keyIsString,
                out int valOff, out byte valTk, out var valScalar, valueMustBeRefObject: false))
            return false;

        byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, count * stride);
        if (rawEntries == null) return false;

        var baseGuards = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + unwrapGuards.Count + 6);
        if (extraChainGuards != null) baseGuards.AddRange(extraChainGuards);
        baseGuards.AddRange(unwrapGuards);
        AddU64Guard(baseGuards, dictSlotAddr, dictPtr);
        AddU64Guard(baseGuards, dictPtr, dictVt);
        AddU64Guard(baseGuards, dictPtr + (uint)entriesOff, entriesPtr);
        AddI32Guard(baseGuards, dictPtr + (uint)countOff, count);
        AddU64Guard(baseGuards, entriesPtr, entriesVt);
        AddU64Guard(baseGuards, entriesPtr + ManagedArrayLengthOffset, entriesLen);

        int emitted = 0;
        for (int i = 0; i < count && specs.Count < maxCount && emitted < 32; i++)
        {
            int pos = i * stride;
            int hash = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(pos + hashOff, 4));
            int next = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(pos + nextOff, 4));
            if (hash < 0 || !IsLinkedEntry(i, count, next)) continue;
            ulong keyPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(pos + keyOff, 8));
            if (!BoundedReader.Pointer(keyPtr)) continue;
            string? keyLabel = ResolveMonoKeyObjectLabel(reader, layout, keyPtr, keyIsString);
            if (string.IsNullOrWhiteSpace(keyLabel)) continue;

            double val = valTk switch
            {
                MonoTypeI4 => BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(pos + valOff, 4)),
                MonoTypeU4 => BinaryPrimitives.ReadUInt32LittleEndian(rawEntries.AsSpan(pos + valOff, 4)),
                MonoTypeR4 => BinaryPrimitives.ReadSingleLittleEndian(rawEntries.AsSpan(pos + valOff, 4)),
                MonoTypeI8 => BinaryPrimitives.ReadInt64LittleEndian(rawEntries.AsSpan(pos + valOff, 8)),
                MonoTypeR8 => BinaryPrimitives.ReadDoubleLittleEndian(rawEntries.AsSpan(pos + valOff, 8)),
                _ => double.NaN
            };
            if (!double.IsFinite(val) || Math.Abs(val) > 1e9) continue;

            ulong entryBase = entriesPtr + ManagedArrayDataOffset + (ulong)pos;
            var entryGuards = new List<Godot4MemoryGuard>(baseGuards.Count + 3);
            entryGuards.AddRange(baseGuards);
            AddI32Guard(entryGuards, entryBase + (uint)hashOff, hash);
            AddI32Guard(entryGuards, entryBase + (uint)nextOff, next);
            AddU64Guard(entryGuards, entryBase + (uint)keyOff, keyPtr);

            string cleanKey = CleanIdentifierForField(keyLabel);
            var built = BuildSpec(
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, entryBase + (uint)valOff,
                imageName, ownerClsName, ownerClsNs, cleanKey, singletonMember,
                valTk, valScalar, parentClassName, parentStaticSlotAddr, parentObjAddr,
                entryGuards);
            specs.Add(built with
            {
                EvidenceRank = Math.Max(built.EvidenceRank, val != 0 ? 108 : 99),
                ArrayElementKey = cleanKey
            });
            emitted++;
        }
        return emitted > 0;
    }

    static void TryCollectMonoServiceOrEntityCollection(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string fieldName,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        ulong colSlotAddr, ulong colPtr, ulong colVtable, ulong colKlass, string colClsName, string colClsNs,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        int nestedDepth, HashSet<ulong> visitedObjects,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards,
        MonoParallelNameCatalog? nameCatalog)
    {
        if (specs.Count >= maxCount || nestedDepth >= 4) return;
        bool isServiceCol = IsMonoServiceCollectionField(ownerClsName, fieldName);
        bool isEntityCol = !isServiceCol && IsMonoEntityListField(fieldName);
        bool isSmallRootList = !isServiceCol && !isEntityCol && nestedDepth <= 1 && IsSmallPrimaryActorListCandidate(ownerClsName, fieldName);
        if (!isServiceCol && !isEntityCol && !isSmallRootList) return;

        var discovered = new List<(int Score, ulong SlotAddr, ulong ElemPtr, ulong ElemVt, ulong ElemKlass, string ElemName, string ElemNs, List<Godot4MemoryGuard> Guards)>();

        // Path A: List<T> or 1-hop List wrapper (e.g. ServiceProvider.services, Humanity.cities : PropertyChangedModelList<City>)
        if (TryUnwrapMonoInnerList(reader, layout, colSlotAddr, colPtr, colVtable, colKlass, colClsName, colClsNs,
                out ulong listSlotAddr, out ulong listPtr, out ulong listVt, out ulong listKlass, out var unwrapGuards)
            && TryFindMonoInstanceFieldOffsets(reader, layout, listKlass, out int itemsOff, out int sizeOff,
                "_items", "items", MonoTypeSzArray, "_size", "size")
            && TryReadI32(reader, listPtr + (uint)sizeOff, out int size) && size > 0 && size <= (isSmallRootList ? 4 : 256)
            && TryReadU64(reader, listPtr + (uint)itemsOff, out ulong itemsPtr) && BoundedReader.Pointer(itemsPtr)
            && TryReadU64(reader, itemsPtr, out ulong itemsVt) && BoundedReader.Pointer(itemsVt)
            && TryReadU64(reader, itemsPtr + ManagedArrayLengthOffset, out ulong itemsLen) && itemsLen >= (ulong)size && itemsLen <= 1024)
        {
            int limit = (isEntityCol || isSmallRootList) ? Math.Min(size, 8) : Math.Min(size, 64);
            byte[]? rawPtrs = reader.Raw(itemsPtr + ManagedArrayDataOffset, limit * 8);
            if (rawPtrs != null)
            {
                for (int i = 0; i < limit; i++)
                {
                    ulong eSlot = itemsPtr + ManagedArrayDataOffset + (ulong)(i * 8);
                    ulong ePtr = BinaryPrimitives.ReadUInt64LittleEndian(rawPtrs.AsSpan(i * 8, 8));
                    if (!BoundedReader.Pointer(ePtr) || visitedObjects.Contains(ePtr)) continue;
                    if (!TryReadU64(reader, ePtr, out ulong eVt) || !BoundedReader.Pointer(eVt)) continue;
                    if (!TryReadU64(reader, eVt, out ulong eKlass) || !BoundedReader.Pointer(eKlass)) continue;
                    string? eName = ReadCString(reader, TryReadU64(reader, eKlass + (uint)layout.ClassNameOffset, out ulong ecn) ? ecn : 0, 128);
                    string eNs = ReadCString(reader, TryReadU64(reader, eKlass + (uint)layout.ClassNamespaceOffset, out ulong ecns) ? ecns : 0, 128) ?? "";
                    if (isSmallRootList && (string.IsNullOrWhiteSpace(eName) || IsNoiseNamespace(eNs) || IsCompilerGeneratedNoise(eName) || InferUnityClassTopology(eName) == "tool" || IsVisualOrAudioNoiseField(eName) || IsMonoUiViewClass(reader, layout, eKlass, eName)))
                        continue;
                    int score;
                    if (isEntityCol || isSmallRootList)
                    {
                        var (ownScore, _, _) = ScoreMonoActorElementOwnership(reader, layout, ePtr, eKlass);
                        score = ownScore >= 400 ? 1000 + ownScore - i : ownScore < 0 ? 10 - i : 100 + ownScore - i;
                    }
                    else
                    {
                        score = ScoreMonoGameplayServiceClass(eName, eNs);
                    }
                    if (score <= 0 || string.IsNullOrWhiteSpace(eName)) continue;

                    var g = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + unwrapGuards.Count + 6);
                    if (extraChainGuards != null) g.AddRange(extraChainGuards);
                    g.AddRange(unwrapGuards);
                    AddU64Guard(g, listSlotAddr, listPtr);
                    AddU64Guard(g, listPtr, listVt);
                    AddU64Guard(g, listPtr + (uint)itemsOff, itemsPtr);
                    AddI32Guard(g, listPtr + (uint)sizeOff, size);
                    AddU64Guard(g, itemsPtr, itemsVt);
                    AddU64Guard(g, itemsPtr + ManagedArrayLengthOffset, itemsLen);
                    AddU64Guard(g, eSlot, ePtr);
                    discovered.Add((score, eSlot, ePtr, eVt, eKlass, eName, eNs, g));
                }
            }
        }
        // Path B: Dictionary<K, IService> (e.g. ServiceProvider.type2service)
        else if (isServiceCol && TryUnwrapMonoInnerDictionary(reader, layout, colSlotAddr, colPtr, colVtable, colKlass, colClsName, colClsNs,
                out ulong dictSlotAddr, out ulong dictPtr, out ulong dictVt, out ulong dictKlass, out var dictUnwrap)
            && TryFindMonoInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count")
            && TryReadI32(reader, dictPtr + (uint)countOff, out int count) && count is > 0 and <= 128
            && TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) && BoundedReader.Pointer(entriesPtr)
            && TryReadU64(reader, entriesPtr, out ulong entriesVt) && BoundedReader.Pointer(entriesVt)
            && TryReadU64(reader, entriesVt, out ulong entriesKlass) && BoundedReader.Pointer(entriesKlass)
            && TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) && entriesLen >= (ulong)count && entriesLen <= 512
            && TryReadMonoDictionaryRefEntries(reader, layout, entriesKlass,
                out int stride, out int hashOff, out int nextOff, out int keyOff, out _, out int valOff, out _, out _, valueMustBeRefObject: true))
        {
            byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, count * stride);
            if (rawEntries != null)
            {
                for (int i = 0; i < count; i++)
                {
                    int pos = i * stride;
                    int hash = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(pos + hashOff, 4));
                    int next = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(pos + nextOff, 4));
                    if (hash < 0 || !IsLinkedEntry(i, count, next)) continue;
                    ulong eSlot = entriesPtr + ManagedArrayDataOffset + (ulong)(pos + valOff);
                    ulong ePtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(pos + valOff, 8));
                    if (!BoundedReader.Pointer(ePtr) || visitedObjects.Contains(ePtr)) continue;
                    if (!TryReadU64(reader, ePtr, out ulong eVt) || !BoundedReader.Pointer(eVt)) continue;
                    if (!TryReadU64(reader, eVt, out ulong eKlass) || !BoundedReader.Pointer(eKlass)) continue;
                    string? eName = ReadCString(reader, TryReadU64(reader, eKlass + (uint)layout.ClassNameOffset, out ulong ecn) ? ecn : 0, 128);
                    string eNs = ReadCString(reader, TryReadU64(reader, eKlass + (uint)layout.ClassNamespaceOffset, out ulong ecns) ? ecns : 0, 128) ?? "";
                    int score = ScoreMonoGameplayServiceClass(eName, eNs);
                    if (score <= 0 || string.IsNullOrWhiteSpace(eName)) continue;

                    var g = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + dictUnwrap.Count + 6);
                    if (extraChainGuards != null) g.AddRange(extraChainGuards);
                    g.AddRange(dictUnwrap);
                    AddU64Guard(g, dictSlotAddr, dictPtr);
                    AddU64Guard(g, dictPtr, dictVt);
                    AddU64Guard(g, dictPtr + (uint)entriesOff, entriesPtr);
                    AddI32Guard(g, dictPtr + (uint)countOff, count);
                    AddU64Guard(g, entriesPtr, entriesVt);
                    AddU64Guard(g, entriesPtr + ManagedArrayLengthOffset, entriesLen);
                    ulong entry = entriesPtr + ManagedArrayDataOffset + (ulong)pos;
                    AddI32Guard(g, entry + (uint)hashOff, hash);
                    AddI32Guard(g, entry + (uint)nextOff, next);
                    AddU64Guard(g, entry + (uint)keyOff, BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(pos + keyOff, 8)));
                    AddU64Guard(g, eSlot, ePtr);
                    discovered.Add((score, eSlot, ePtr, eVt, eKlass, eName, eNs, g));
                }
            }
        }

        bool hasExplicitLocal = (isEntityCol || isSmallRootList) && discovered.Any(static d => d.Score >= 1400);
        int expandMax = isEntityCol ? 4 : 12;
        int expanded = 0;
        foreach (var item in discovered.OrderByDescending(static x => x.Score))
        {
            if (hasExplicitLocal && item.Score < 1400) break;
            if (expanded >= expandMax || specs.Count >= maxCount) break;
            if (!visitedObjects.Add(item.ElemPtr)) continue;
            expanded++;
            string tag = isEntityCol && expanded > 1 ? $"{fieldName}_{expanded}" : fieldName;
            CollectSingletonInstanceFields(
                reader, layout, imageName, ownerClsName, ownerClsNs, tag,
                item.SlotAddr, item.ElemPtr, item.ElemVt, item.ElemKlass, specs, maxCount,
                parentClassName ?? ownerClsName, staticSlotAddr, objPtr,
                isServiceCol ? Math.Max(0, nestedDepth) : nestedDepth + 1,
                visitedObjects, item.Guards, nameCatalog,
                isLocalPlayerEntity: hasExplicitLocal);
        }
    }

    const byte MonoTypeStringCode = 0x0E;
    const byte MonoTypeVarCode = 0x13;
    const byte MonoTypeObjectCode = 0x1C;

    /// <summary>
    /// Walks closed generic base classes (e.g. <c>class GameManager : Singleton&lt;GameManager&gt;</c>
    /// or <c>MonoSingleton&lt;T&gt;</c>) whose <c>static T Instance</c> lives on the generic parent's
    /// MonoVTable rather than the concrete subclass. Also registers null slots into <paramref name="watchedNullSlots"/>.
    /// </summary>
    static void TryCollectMonoClosedGenericParentSingletons(
        BoundedReader reader, MonoLayout layout, int domainId,
        string imageName, string derivedClsName, string derivedClsNs,
        ulong derivedKlass, bool isToolClass,
        HashSet<ulong> seenGenericParents,
        HashSet<(ulong Obj, ulong Klass)> visitedSingletons,
        List<ulong> watchedNullSlots,
        HashSet<ulong> seenNullSlots,
        List<FieldSpec> specs, int scanLimit,
        MonoParallelNameCatalog? nameCatalog)
    {
        if (specs.Count >= scanLimit || layout.ClassParentOffset < 0) return;
        ulong cur = derivedKlass;
        for (int hop = 0; hop < 2 && specs.Count < scanLimit; hop++)
        {
            if (!TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent)
                || !BoundedReader.Pointer(parent) || parent == cur)
                break;
            cur = parent;

            string? pName = ReadCString(reader,
                TryReadU64(reader, parent + (uint)layout.ClassNameOffset, out ulong pnPtr) ? pnPtr : 0, 128);
            if (string.IsNullOrWhiteSpace(pName) || !pName.Contains('`', StringComparison.Ordinal))
                continue;
            if (!seenGenericParents.Add(parent))
                continue;

            string pNs = ReadCString(reader,
                TryReadU64(reader, parent + (uint)layout.ClassNamespaceOffset, out ulong pnsPtr) ? pnsPtr : 0, 128) ?? "";
            if (IsNoiseNamespace(pNs))
                continue;

            if (!TryGetClassVTable(reader, layout, parent, domainId, out ulong parentVt))
                continue;
            if (!TryGetStaticFieldData(reader, layout, parent, parentVt, out ulong parentStaticData))
                continue;
            if (!TryReadMonoClassFieldCount(reader, layout, parent, out int fCount) || fCount <= 0 || fCount > 64)
                continue;
            if (!TryReadU64(reader, parent + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase))
                continue;

            for (int i = 0; i < fCount && specs.Count < scanLimit; i++)
            {
                ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != parent)
                    break;
                if (!TryReadU64(reader, fPtr, out ulong typePtr) || !BoundedReader.Pointer(typePtr))
                    continue;
                if (!TryReadU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs))
                    continue;
                if ((attrs & FieldAttrStatic) == 0 || (attrs & FieldAttrLiteral) != 0)
                    continue;
                if (!TryReadI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0)
                    continue;
                if ((byte)tk is not (MonoTypeClass or MonoTypeGenericInst or MonoTypeVarCode))
                    continue;
                if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 0 || fOff >= 0x10000)
                    continue;

                string fieldName = NormalizeFieldName(
                    ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96));
                if (string.IsNullOrEmpty(fieldName) || IsCompilerGeneratedNoise(fieldName))
                    continue;

                ulong slotAddr = parentStaticData + (uint)fOff;
                if (!TryReadU64(reader, slotAddr, out ulong objPtr) || !BoundedReader.Pointer(objPtr))
                {
                    if (!isToolClass && watchedNullSlots.Count < 128
                        && (fieldName.Length <= 2 || fieldName.Contains("instance", StringComparison.OrdinalIgnoreCase)
                            || fieldName.Contains("current", StringComparison.OrdinalIgnoreCase)
                            || fieldName.Equals("main", StringComparison.OrdinalIgnoreCase))
                        && seenNullSlots.Add(slotAddr))
                    {
                        watchedNullSlots.Add(slotAddr);
                    }
                    continue;
                }
                if (!TryReadU64(reader, objPtr, out ulong objVtable) || !BoundedReader.Pointer(objVtable))
                    continue;
                if (!TryReadU64(reader, objVtable, out ulong objKlass) || !BoundedReader.Pointer(objKlass))
                    continue;
                if (!IsAssignableOrSameClass(reader, layout, objKlass, derivedKlass, parent))
                    continue;
                if (!visitedSingletons.Add((objPtr, objKlass)))
                    continue;

                CollectSingletonInstanceFields(
                    reader, layout, imageName, derivedClsName, derivedClsNs, fieldName,
                    slotAddr, objPtr, objVtable, objKlass, specs, scanLimit,
                    nameCatalog: nameCatalog);
            }
        }
    }

    static bool IsMonoSmallContainerDictionaryField(string fieldName)
    {
        string low = fieldName.TrimStart('_').ToLowerInvariant();
        if (low.Contains("audio", StringComparison.Ordinal) || low.Contains("sound", StringComparison.Ordinal)
            || low.Contains("fx", StringComparison.Ordinal) || low.Contains("render", StringComparison.Ordinal)
            || low.Contains("material", StringComparison.Ordinal) || low.Contains("shader", StringComparison.Ordinal)
            || low.Contains("anim", StringComparison.Ordinal) || low.Contains("prefab", StringComparison.Ordinal)
            || low.Contains("pool", StringComparison.Ordinal) || low.Contains("skill", StringComparison.Ordinal)
            || low.Contains("effect", StringComparison.Ordinal) || low.Contains("status", StringComparison.Ordinal)
            || low.Contains("tutorial", StringComparison.Ordinal) || low.Contains("callback", StringComparison.Ordinal)
            || low.Contains("listener", StringComparison.Ordinal) || low.Contains("cache", StringComparison.Ordinal))
            return false;
        return low.Contains("stat", StringComparison.Ordinal) || low.Contains("player", StringComparison.Ordinal)
            || low.Contains("entity", StringComparison.Ordinal) || low.Contains("profile", StringComparison.Ordinal)
            || low.Contains("save", StringComparison.Ordinal) || low.Contains("container", StringComparison.Ordinal)
            || low.Contains("currency", StringComparison.Ordinal) || low.Contains("resource", StringComparison.Ordinal)
            || low.Contains("wallet", StringComparison.Ordinal) || low.Contains("inventory", StringComparison.Ordinal);
    }

    static bool IsMonoBoxedScalarDictionaryCandidate(string fieldName, string ownerCls)
    {
        string fLow = fieldName.TrimStart('_').ToLowerInvariant();
        string oLow = ownerCls.ToLowerInvariant();
        if (InferUnityClassTopology(ownerCls) == "tool") return false;
        if (oLow.Contains("settings", StringComparison.Ordinal) || oLow.Contains("config", StringComparison.Ordinal)
            || oLow.Contains("audio", StringComparison.Ordinal) || oLow.Contains("shader", StringComparison.Ordinal)
            || oLow.Contains("render", StringComparison.Ordinal) || oLow.Contains("localiz", StringComparison.Ordinal)
            || oLow.Contains("tutorial", StringComparison.Ordinal) || oLow.Contains("analytics", StringComparison.Ordinal))
            return false;
        if (fLow.Contains("settings", StringComparison.Ordinal) || fLow.Contains("tutorial", StringComparison.Ordinal)
            || fLow.Contains("audio", StringComparison.Ordinal) || fLow.Contains("visual", StringComparison.Ordinal)
            || fLow.Contains("serialized", StringComparison.Ordinal) || fLow.Contains("cache", StringComparison.Ordinal))
            return false;
        return fLow.Contains("dict", StringComparison.Ordinal) || fLow.Contains("stat", StringComparison.Ordinal)
            || fLow.Contains("data", StringComparison.Ordinal) || fLow.Contains("var", StringComparison.Ordinal)
            || fLow.Contains("prop", StringComparison.Ordinal) || fLow.Contains("currency", StringComparison.Ordinal)
            || fLow.Contains("resource", StringComparison.Ordinal) || fLow.Contains("value", StringComparison.Ordinal)
            || oLow.Contains("stat", StringComparison.Ordinal) || oLow.Contains("profile", StringComparison.Ordinal)
            || oLow.Contains("blackboard", StringComparison.Ordinal) || oLow.Contains("currency", StringComparison.Ordinal)
            || oLow.Contains("wallet", StringComparison.Ordinal);
    }

    static bool TryReadMonoGenericDictRefValueLayout(
        BoundedReader reader, MonoLayout layout, ulong entriesKlass,
        out int hashOff, out bool hashUnsigned, out int keyOff, out byte keyTk, out int valOff, out byte valTk, out int stride)
    {
        hashOff = -1; hashUnsigned = false; keyOff = -1; keyTk = 0; valOff = -1; valTk = 0; stride = 0;
        if (layout.ClassElementClassOffset < 0) return false;
        if (!TryReadU64(reader, entriesKlass + (uint)layout.ClassElementClassOffset, out ulong entryKlass)
            || !BoundedReader.Pointer(entryKlass))
            return false;
        if (!TryReadMonoClassFieldCount(reader, layout, entryKlass, out int fCount) || fCount < 3 || fCount > 12)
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
            if (!TryReadU64(reader, fp, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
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
        int headerSub = minOff >= MonoObjectHeaderBytes ? MonoObjectHeaderBytes : 0;
        int maxEnd = 0;
        foreach (var (fn, tk, fOff) in fields)
        {
            int uOff = fOff - headerSub;
            if (uOff < 0 || uOff > 96) return false;
            int sz = tk is MonoTypeI4 or MonoTypeU4 or MonoTypeR4 ? 4 : 8;
            if (fn is "hashCode" or "_hashCode") { hashOff = uOff; hashUnsigned = tk == MonoTypeU4; sz = 4; }
            else if (fn is "key" or "_key") { keyOff = uOff; keyTk = tk; }
            else if (fn is "value" or "_value")
            {
                if (tk is not (MonoTypeObjectCode or MonoTypeClass or MonoTypeGenericInst)) return false;
                valOff = uOff; valTk = tk; sz = 8;
            }
            if (uOff + sz > maxEnd) maxEnd = uOff + sz;
        }
        if (hashOff < 0 || keyOff < 0 || valOff < 0) return false;
        stride = ((maxEnd + 7) / 8) * 8;
        if (layout.ClassInstanceSizeOffset >= 0
            && TryReadI32(reader, entryKlass + (uint)layout.ClassInstanceSizeOffset, out int instSize)
            && instSize - MonoObjectHeaderBytes >= maxEnd && instSize - MonoObjectHeaderBytes <= 128)
            stride = ((instSize - MonoObjectHeaderBytes + 7) / 8) * 8;
        return stride is >= 16 and <= 128;
    }

    static void TryCollectMonoSmallContainerDictionaryValues(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? memberPath, string fieldName,
        ulong staticSlotAddr, ulong objPtr,
        ulong dictSlotAddr, ulong dictPtr, ulong dictVtable, ulong dictKlass,
        List<FieldSpec> specs, int maxCount, string? parentClassName, int nestedDepth,
        HashSet<ulong> visitedObjects, IReadOnlyList<Godot4MemoryGuard>? extraChainGuards,
        MonoParallelNameCatalog? nameCatalog)
    {
        if (specs.Count >= maxCount || nestedDepth > 2 || !IsMonoSmallContainerDictionaryField(fieldName)) return;
        if (!TryFindMonoInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int count) || count <= 0 || count > 32)
            return;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr, out ulong entriesVt) || !BoundedReader.Pointer(entriesVt))
            return;
        if (!TryReadU64(reader, entriesVt, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
            return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) || entriesLen == 0 || entriesLen > 256)
            return;
        if (!TryReadMonoGenericDictRefValueLayout(reader, layout, entriesKlass,
                out int hashOff, out bool hashUnsigned, out int keyOff, out byte keyTk, out int valOff, out byte valTk, out int stride))
            return;
        if (valTk == MonoTypeObjectCode) return;

        int readLimit = (int)Math.Min((ulong)count, entriesLen);
        byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, readLimit * stride);
        if (rawEntries == null) return;

        int emittedObjects = 0;
        int emittedWrappers = 0;
        for (int i = 0; i < readLimit && specs.Count < maxCount; i++)
        {
            int rowOff = i * stride;
            int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
            if (hashUnsigned ? hc == 0 : hc < 0) continue;
            ulong valPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + valOff, 8));
            if (!BoundedReader.Pointer(valPtr) || !visitedObjects.Add(valPtr)) continue;
            if (!TryReadU64(reader, valPtr, out ulong valVt) || !BoundedReader.Pointer(valVt)) continue;
            if (!TryReadU64(reader, valVt, out ulong valKlass) || !BoundedReader.Pointer(valKlass)) continue;
            string? valCls = ReadCString(reader, TryReadU64(reader, valKlass + (uint)layout.ClassNameOffset, out ulong vcn) ? vcn : 0, 128);
            string valNs = ReadCString(reader, TryReadU64(reader, valKlass + (uint)layout.ClassNamespaceOffset, out ulong vcns) ? vcns : 0, 128) ?? "";
            if (string.IsNullOrWhiteSpace(valCls) || valCls == "String" || IsCompilerGeneratedNoise(valCls)
                || IsNoiseNamespace(valNs) || InferUnityClassTopology(valCls) == "tool")
                continue;

            ulong entryBase = entriesPtr + ManagedArrayDataOffset + (ulong)rowOff;
            var g = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 6);
            if (extraChainGuards != null) g.AddRange(extraChainGuards);
            AddU64Guard(g, dictSlotAddr, dictPtr);
            AddU64Guard(g, dictPtr, dictVtable);
            AddU64Guard(g, dictPtr + (uint)entriesOff, entriesPtr);
            AddU64Guard(g, entriesPtr, entriesVt);
            AddU64Guard(g, entriesPtr + ManagedArrayLengthOffset, entriesLen);
            AddI32Guard(g, entryBase + (uint)hashOff, hc);

            // Fast-path: Dictionary<Key, CustomScalarWrapper> (e.g. Dictionary<ResourceType, RNumber/StatValue>)
            bool knownWrap = IsReactiveScalarWrapperClass(valCls);
            if ((knownWrap || IsPotentialCustomScalarWrapper(fieldName, valCls)) && emittedWrappers < 24)
            {
                string entryKeyLabel = $"[{i}]";
                if (keyTk == MonoTypeStringCode && keyOff >= 0 && rowOff + keyOff + 8 <= rawEntries.Length)
                {
                    ulong keyStrPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 8));
                    string? ks = ReadMonoString(reader, keyStrPtr);
                    if (!string.IsNullOrWhiteSpace(ks))
                        entryKeyLabel = $"[\"{ks.Trim()}\"]";
                }
                else if (keyTk == MonoTypeI4 && keyOff >= 0 && rowOff + keyOff + 4 <= rawEntries.Length)
                {
                    int ki = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 4));
                    entryKeyLabel = $"[{ki}]";
                }
                if (TryCollectMonoReactiveScalarWrapper(
                        reader, layout, imageName, ownerClsName, ownerClsNs, memberPath, $"{fieldName}{entryKeyLabel}",
                        dictKlass, dictVtable, dictSlotAddr, dictPtr, dictVtable,
                        entryBase + (uint)valOff, valPtr, valVt, valKlass,
                        specs, maxCount, parentClassName ?? ownerClsName, staticSlotAddr, objPtr,
                        g, requireStrictSingleValueWrapper: !knownWrap))
                {
                    emittedWrappers++;
                    continue;
                }
            }

            if (count > 4 || emittedObjects >= 2) continue;
            emittedObjects++;
            CollectSingletonInstanceFields(
                reader, layout, imageName, ownerClsName, ownerClsNs, i == 0 ? fieldName : $"{fieldName}_{i}",
                entryBase + (uint)valOff, valPtr, valVt, valKlass, specs, maxCount,
                parentClassName ?? ownerClsName, staticSlotAddr, objPtr,
                nestedDepth + 1, visitedObjects, g, nameCatalog);
        }
    }

    static void TryCollectMonoBoxedScalarDictionary(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? memberPath, string fieldName,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        ulong dictSlotAddr, ulong dictPtr, ulong dictVtable, ulong dictKlass,
        List<FieldSpec> specs, int maxCount, string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards)
    {
        if (specs.Count >= maxCount || !IsMonoBoxedScalarDictionaryCandidate(fieldName, ownerClsName)) return;
        if (!TryFindMonoInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int count) || count <= 0 || count > 64)
            return;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr, out ulong entriesVt) || !BoundedReader.Pointer(entriesVt))
            return;
        if (!TryReadU64(reader, entriesVt, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass))
            return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen) || entriesLen == 0 || entriesLen > 512)
            return;
        if (!TryReadMonoGenericDictRefValueLayout(reader, layout, entriesKlass,
                out int hashOff, out bool hashUnsigned, out int keyOff, out byte keyTk, out int valOff, out byte valTk, out int stride))
            return;
        if (valTk != MonoTypeObjectCode && valTk != MonoTypeClass) return;
        if (keyTk is not (MonoTypeStringCode or MonoTypeValueType or MonoTypeClass)) return;
        if (keyTk == MonoTypeValueType && (valOff - keyOff) is < 8 or > 32) return;

        int readLimit = (int)Math.Min((ulong)count, entriesLen);
        byte[]? rawEntries = reader.Raw(entriesPtr + ManagedArrayDataOffset, readLimit * stride);
        if (rawEntries == null) return;

        var dictGuards = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 6);
        if (extraChainGuards != null) dictGuards.AddRange(extraChainGuards);
        AddU64Guard(dictGuards, dictSlotAddr, dictPtr);
        AddU64Guard(dictGuards, dictPtr, dictVtable);
        AddU64Guard(dictGuards, dictPtr + (uint)entriesOff, entriesPtr);
        AddU64Guard(dictGuards, entriesPtr, entriesVt);
        AddU64Guard(dictGuards, entriesPtr + ManagedArrayLengthOffset, entriesLen);
        AddI32Guard(dictGuards, dictPtr + (uint)countOff, count);

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int emitted = 0;
        for (int i = 0; i < readLimit && emitted < 32 && specs.Count < maxCount; i++)
        {
            int rowOff = i * stride;
            int hc = BinaryPrimitives.ReadInt32LittleEndian(rawEntries.AsSpan(rowOff + hashOff, 4));
            if (hashUnsigned ? hc == 0 : hc < 0) continue;

            ulong keyStrPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + keyOff, 8));
            if (!BoundedReader.Pointer(keyStrPtr)) continue;
            if (!TryReadU64(reader, keyStrPtr, out ulong kVt) || !BoundedReader.Pointer(kVt)) continue;
            if (!TryReadU64(reader, kVt, out ulong kKlass) || !BoundedReader.Pointer(kKlass)) continue;
            string? kCls = ReadCString(reader, TryReadU64(reader, kKlass + (uint)layout.ClassNameOffset, out ulong kcn) ? kcn : 0, 32);
            if (!string.Equals(kCls, "String", StringComparison.Ordinal)) continue;
            string? rawKey = ReadMonoString(reader, keyStrPtr);
            if (string.IsNullOrWhiteSpace(rawKey) || rawKey.Length > 64) continue;
            string cleanKey = NormalizeFieldName(rawKey);
            if (string.IsNullOrEmpty(cleanKey) || cleanKey.Contains(' ', StringComparison.Ordinal) || !usedNames.Add(cleanKey)) continue;

            ulong boxedPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawEntries.AsSpan(rowOff + valOff, 8));
            if (!BoundedReader.Pointer(boxedPtr)) continue;
            if (!TryReadU64(reader, boxedPtr, out ulong boxedVt) || !BoundedReader.Pointer(boxedVt)) continue;
            if (!TryReadU64(reader, boxedVt, out ulong boxedKlass) || !BoundedReader.Pointer(boxedKlass)) continue;
            string? boxedNs = ReadCString(reader, TryReadU64(reader, boxedKlass + (uint)layout.ClassNamespaceOffset, out ulong bns) ? bns : 0, 32);
            if (!string.Equals(boxedNs, "System", StringComparison.Ordinal)) continue;
            string? boxedName = ReadCString(reader, TryReadU64(reader, boxedKlass + (uint)layout.ClassNameOffset, out ulong bcn) ? bcn : 0, 32);
            byte scalarMonoType = boxedName switch
            {
                "Int32" => MonoTypeI4,
                "UInt32" => MonoTypeU4,
                "Int64" => MonoTypeI8,
                "UInt64" => MonoTypeU8,
                "Single" => MonoTypeR4,
                "Double" => MonoTypeR8,
                "Boolean" when IsBuiltinGameplayToggle(ownerClsName, cleanKey, "Bool") => MonoTypeBoolean,
                _ => 0
            };
            if (scalarMonoType == 0 || MapScalarType(scalarMonoType) is not { } scalarInfo) continue;

            ulong entryBase = entriesPtr + ManagedArrayDataOffset + (ulong)rowOff;
            ulong payloadAddr = boxedPtr + MonoObjectHeaderBytes;
            var entryGuards = new List<Godot4MemoryGuard>(dictGuards.Count + 4);
            entryGuards.AddRange(dictGuards);
            AddI32Guard(entryGuards, entryBase + (uint)hashOff, hc);
            AddU64Guard(entryGuards, entryBase + (uint)keyOff, keyStrPtr);
            AddU64Guard(entryGuards, entryBase + (uint)valOff, boxedPtr);
            AddU64Guard(entryGuards, boxedPtr, boxedVt);

            specs.Add(BuildSpec(
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, payloadAddr,
                imageName, ownerClsName, ownerClsNs, cleanKey, memberPath,
                scalarMonoType, scalarInfo, parentClassName, parentStaticSlotAddr, parentObjAddr,
                entryGuards));
            emitted++;
        }
    }
}
