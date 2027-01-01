// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using CheatL.Core;
using static CheatL.GodotProbe.Unity.UnityMonoRuntimeDiscovery;

namespace CheatL.GodotProbe.Unity;

/// <summary>
/// Universal live selected/clicked object tracker for Unity Mono &amp; IL2CPP games.
/// Watches pointer slots on singleton managers and UI controllers (e.g. selectedUnit,
/// currSelectMonster, hoveredItem, inspectTarget) — even when initially null — and
/// reflects the clicked object's real gameplay scalars (&lt;2 ms) with 1-hop UI-wrapper
/// unwrapping (Slot/Card/View -&gt; Data/Model) and full pointer-chain guards.
/// </summary>
internal static class UnitySelectionTracker
{
    internal const string SelectedGroupName = "当前选中对象";
    const int MaxWatchedSlots = 64;
    const int MaxFieldsPerSelectedObject = 28;
    const int MaxTotalSelectedTargets = 40;

    internal sealed record WatchedSelectionSlot(
        string ImageName,
        string OwnerClassName,
        string FieldName,
        ulong SlotAddress,
        IReadOnlyList<Godot4MemoryGuard> ParentGuards);

    internal sealed record SelectedFieldSpec(
        string LogicalName,
        string OwnerClassName,
        string SlotFieldName,
        string DataClassName,
        string FieldName,
        string TargetType,
        byte MonoType,
        ulong FieldAddress,
        ulong DataObjectAddress,
        IReadOnlyList<Godot4MemoryGuard> Guards,
        double Minimum,
        double Maximum,
        bool IntegerOnly,
        int EvidenceRank);

    static readonly string[] SelectionFieldTokens =
    [
        "selected", "curselect", "currselect", "currentselect",
        "selectunit", "selecthero", "selectmonster", "selectchar", "selectrole",
        "selectpet", "selectitem", "selectcard", "selectslot", "selecttarget",
        "selectmember", "selectcompanion", "selectparty", "selectequip", "selectskill",
        "hovered", "hovertarget", "hoveritem", "hoverunit", "hovercard",
        "inspecttarget", "inspected", "inspectunit", "inspectitem", "inspectchar",
        "focusedunit", "focusedtarget", "focuseditem", "focustarget", "focusunit",
        "chosenunit", "chosenhero", "chosenmonster", "chosenitem", "chosentarget",
        "activeunit", "activehero", "activechar", "activecharacter", "activemonster",
        "detailtarget", "detailunit", "detailitem", "detailmonster",
        "showingunit", "showingmonster", "showingitem", "showingchar",
        "curhero", "currhero", "curunit", "currunit", "curmonster", "currmonster",
        "curcharacter", "currcharacter", "currole", "currrole"
    ];

    static readonly string[] SelectionExcludedTokens =
    [
        "index", "tab", "page", "toggle", "color", "sprite", "material",
        "audio", "sound", "music", "font", "shader", "texture", "animator",
        "prefab", "camera", "light", "cursor", "tooltip", "text", "label",
        "button", "btn", "icon", "rect", "transform", "canvas", "scroll",
        "slider", "dropdown", "inputfield", "layout", "mask", "state", "mode"
    ];

    static readonly string[] WrapperUnwrapFieldNames =
    [
        "data", "model", "entity", "target", "info", "content", "value", "entry",
        "itemdata", "monsterdata", "unitdata", "herodata", "characterdata", "chardata",
        "roledata", "petdata", "carddata", "equipdata", "skilldata", "actor", "unit",
        "hero", "monster", "character", "item", "role", "pet", "card", "companion",
        "member", "fighter", "pawn", "minion", "creature", "servant", "disciple"
    ];

    static readonly string[] UiWrapperClassTokens =
    [
        "slot", "card", "view", "cell", "node", "itemui", "uiitem", "panel",
        "widget", "row", "icon", "entry", "button", "btn", "display", "portrait",
        "holder", "frame", "tile", "badge", "bar", "hud", "popup", "window", "tip"
    ];

    internal static bool IsSelectionPointerField(string ownerClassName, string fieldName)
    {
        string f = fieldName.TrimStart('_').ToLowerInvariant();
        if (f.Length < 5) return false;
        foreach (string bad in SelectionExcludedTokens)
        {
            if (f.EndsWith(bad, StringComparison.Ordinal) || f.Contains("_" + bad, StringComparison.Ordinal))
                return false;
        }
        foreach (string tok in SelectionFieldTokens)
        {
            if (f.Contains(tok, StringComparison.Ordinal))
                return true;
        }
        string c = ownerClassName.ToLowerInvariant();
        if ((c.Contains("select", StringComparison.Ordinal) || c.Contains("inspect", StringComparison.Ordinal)
                || c.Contains("detail", StringComparison.Ordinal) || c.Contains("party", StringComparison.Ordinal)
                || c.Contains("bag", StringComparison.Ordinal) || c.Contains("inventory", StringComparison.Ordinal)
                || c.Contains("team", StringComparison.Ordinal) || c.Contains("roster", StringComparison.Ordinal))
            && f is ("current" or "curr" or "cur" or "target" or "focus" or "active" or "chosen" or "inspected"))
        {
            return true;
        }
        return false;
    }

    internal static bool IsWrapperDataUnwrapField(string fieldName)
    {
        string f = fieldName.TrimStart('_').ToLowerInvariant();
        if (f.Length < 3) return false;
        foreach (string kw in WrapperUnwrapFieldNames)
        {
            if (f == kw || f.EndsWith(kw, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static bool IsLikelyUiWrapperClass(string className)
    {
        string c = className.ToLowerInvariant();
        foreach (string tok in UiWrapperClassTokens)
        {
            if (c.Contains(tok, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static void TryRecordWatchedSlot(
        List<WatchedSelectionSlot>? slots,
        string imageName,
        string ownerClassName,
        string fieldName,
        ulong slotAddress,
        IReadOnlyList<Godot4MemoryGuard> parentGuards)
    {
        if (slots == null || slots.Count >= MaxWatchedSlots || slotAddress < 0x10000UL) return;
        if (!IsSelectionPointerField(ownerClassName, fieldName)) return;
        for (int i = 0; i < slots.Count; i++)
            if (slots[i].SlotAddress == slotAddress) return;
        slots.Add(new WatchedSelectionSlot(imageName, ownerClassName, fieldName, slotAddress, parentGuards));
    }

    internal static bool VerifyGuards(BoundedReader reader, IReadOnlyList<Godot4MemoryGuard> guards)
    {
        for (int i = 0; i < guards.Count; i++)
        {
            var g = guards[i];
            if (g.Address < 0x10000UL || g.Bytes.Length == 0) return false;
            if (reader.Raw(g.Address, g.Bytes.Length) is not { } live || !live.AsSpan().SequenceEqual(g.Bytes))
                return false;
        }
        return true;
    }

    static List<Godot4MemoryGuard> CloneWithU64Guard(IReadOnlyList<Godot4MemoryGuard> baseGuards, ulong addr, ulong val)
    {
        var list = new List<Godot4MemoryGuard>(baseGuards.Count + 2);
        list.AddRange(baseGuards);
        var b = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, val);
        for (int i = 0; i < list.Count; i++)
            if (list[i].Address == addr) return list;
        list.Add(new Godot4MemoryGuard(addr, b));
        return list;
    }

    internal static List<Godot4TrialTarget> PollMonoSelectionSlots(
        BoundedReader reader,
        MonoLayout layout,
        IReadOnlyList<WatchedSelectionSlot> slots,
        Dictionary<ulong, (ulong TargetPtr, List<SelectedFieldSpec> Specs)> cache,
        string identity,
        bool canEdit)
    {
        var results = new List<Godot4TrialTarget>();
        if (slots.Count == 0) return results;

        var seenFieldAddrs = new HashSet<ulong>();
        foreach (var slot in slots)
        {
            if (results.Count >= MaxTotalSelectedTargets) break;
            if (!VerifyGuards(reader, slot.ParentGuards))
            {
                cache.Remove(slot.SlotAddress);
                continue;
            }
            if (!TryReadRawU64(reader, slot.SlotAddress, out ulong livePtr) || !BoundedReader.Pointer(livePtr))
            {
                cache.Remove(slot.SlotAddress);
                continue;
            }

            if (!cache.TryGetValue(slot.SlotAddress, out var entry) || entry.TargetPtr != livePtr)
            {
                var reflected = ReflectMonoSelectedObject(reader, layout, slot, livePtr);
                entry = (livePtr, reflected);
                cache[slot.SlotAddress] = entry;
            }

            foreach (var spec in entry.Specs)
            {
                if (results.Count >= MaxTotalSelectedTargets) break;
                if (!seenFieldAddrs.Add(spec.FieldAddress)) continue;
                if (ReadCurrentSelected(reader, spec, identity, canEdit) is { } target)
                    results.Add(target);
            }
        }
        return results;
    }

    internal static List<Godot4TrialTarget> PollIl2CppSelectionSlots(
        BoundedReader reader,
        UnityIl2CppRuntimeDiscovery.Il2CppLayout layout,
        IReadOnlyList<WatchedSelectionSlot> slots,
        Dictionary<ulong, (ulong TargetPtr, List<SelectedFieldSpec> Specs)> cache,
        string identity,
        bool canEdit)
    {
        var results = new List<Godot4TrialTarget>();
        if (slots.Count == 0) return results;

        var seenFieldAddrs = new HashSet<ulong>();
        foreach (var slot in slots)
        {
            if (results.Count >= MaxTotalSelectedTargets) break;
            if (!VerifyGuards(reader, slot.ParentGuards))
            {
                cache.Remove(slot.SlotAddress);
                continue;
            }
            if (!TryReadRawU64(reader, slot.SlotAddress, out ulong livePtr) || !BoundedReader.Pointer(livePtr))
            {
                cache.Remove(slot.SlotAddress);
                continue;
            }

            if (!cache.TryGetValue(slot.SlotAddress, out var entry) || entry.TargetPtr != livePtr)
            {
                var reflected = ReflectIl2CppSelectedObject(reader, layout, slot, livePtr);
                entry = (livePtr, reflected);
                cache[slot.SlotAddress] = entry;
            }

            foreach (var spec in entry.Specs)
            {
                if (results.Count >= MaxTotalSelectedTargets) break;
                if (!seenFieldAddrs.Add(spec.FieldAddress)) continue;
                if (ReadCurrentSelected(reader, spec, identity, canEdit) is { } target)
                    results.Add(target);
            }
        }
        return results;
    }

    internal static List<SelectedFieldSpec> ReflectMonoSelectedObject(
        BoundedReader reader,
        MonoLayout layout,
        WatchedSelectionSlot slot,
        ulong rawObjPtr)
    {
        if (!TryReadRawU64(reader, rawObjPtr, out ulong vtable) || !BoundedReader.Pointer(vtable)
            || !TryReadRawU64(reader, vtable, out ulong klass) || !BoundedReader.Pointer(klass))
            return [];

        string? clsName = TryReadMonoClassName(reader, layout, klass, out string clsNs);
        if (string.IsNullOrWhiteSpace(clsName) || IsMonoNoiseNamespace(clsNs))
            return [];

        var guards = CloneWithU64Guard(slot.ParentGuards, slot.SlotAddress, rawObjPtr);
        guards = CloneWithU64Guard(guards, rawObjPtr, vtable);

        // 1-hop UI wrapper unwrap (e.g. UnitCardUI.unitData, BagMonsterItem.monsterData, ItemSlot.itemData)
        ulong dataPtr = rawObjPtr;
        ulong dataKlass = klass;
        string dataClsName = clsName;
        var directScalars = CollectMonoObjectScalars(reader, layout, slot, dataPtr, dataKlass, dataClsName, guards);
        if (IsLikelyUiWrapperClass(clsName) || directScalars.Count < 2)
        {
            if (TryFindMonoUnwrapChild(reader, layout, rawObjPtr, klass,
                out ulong childSlotAddr, out ulong childPtr, out ulong childVtable, out ulong childKlass, out string childClsName))
            {
                var unwrappedGuards = CloneWithU64Guard(guards, childSlotAddr, childPtr);
                unwrappedGuards = CloneWithU64Guard(unwrappedGuards, childPtr, childVtable);
                var unwrappedScalars = CollectMonoObjectScalars(reader, layout, slot, childPtr, childKlass, childClsName, unwrappedGuards);
                if (unwrappedScalars.Count > 0 && (IsLikelyUiWrapperClass(clsName) || unwrappedScalars.Count > directScalars.Count))
                    return unwrappedScalars;
            }
        }
        return directScalars;
    }

    internal static List<SelectedFieldSpec> ReflectIl2CppSelectedObject(
        BoundedReader reader,
        UnityIl2CppRuntimeDiscovery.Il2CppLayout layout,
        WatchedSelectionSlot slot,
        ulong rawObjPtr)
    {
        if (!TryReadRawU64(reader, rawObjPtr + (uint)layout.ObjectClassOffset, out ulong klass) || !BoundedReader.Pointer(klass))
            return [];

        string? clsName = TryReadIl2CppClassName(reader, layout, klass, out string clsNs);
        if (string.IsNullOrWhiteSpace(clsName) || IsMonoNoiseNamespace(clsNs))
            return [];

        var guards = CloneWithU64Guard(slot.ParentGuards, slot.SlotAddress, rawObjPtr);
        guards = CloneWithU64Guard(guards, rawObjPtr + (uint)layout.ObjectClassOffset, klass);

        var directScalars = CollectIl2CppObjectScalars(reader, layout, slot, rawObjPtr, klass, clsName, guards);
        if (IsLikelyUiWrapperClass(clsName) || directScalars.Count < 2)
        {
            if (TryFindIl2CppUnwrapChild(reader, layout, rawObjPtr, klass,
                out ulong childSlotAddr, out ulong childPtr, out ulong childKlass, out string childClsName))
            {
                var unwrappedGuards = CloneWithU64Guard(guards, childSlotAddr, childPtr);
                unwrappedGuards = CloneWithU64Guard(unwrappedGuards, childPtr + (uint)layout.ObjectClassOffset, childKlass);
                var unwrappedScalars = CollectIl2CppObjectScalars(reader, layout, slot, childPtr, childKlass, childClsName, unwrappedGuards);
                if (unwrappedScalars.Count > 0 && (IsLikelyUiWrapperClass(clsName) || unwrappedScalars.Count > directScalars.Count))
                    return unwrappedScalars;
            }
        }
        return directScalars;
    }

    static bool TryFindMonoUnwrapChild(
        BoundedReader reader, MonoLayout layout, ulong objPtr, ulong objKlass,
        out ulong childSlotAddr, out ulong childPtr, out ulong childVtable, out ulong childKlass, out string childClsName)
    {
        childSlotAddr = childPtr = childVtable = childKlass = 0;
        childClsName = "";
        ulong cur = objKlass;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadMonoFieldTable(reader, layout, cur, out int fCount, out ulong fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadRawU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur) break;
                    if (!TryReadRawU64(reader, fPtr, out ulong typePtr) || !BoundedReader.Pointer(typePtr)) continue;
                    if (!TryReadRawU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)) continue;
                    if ((attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadRawI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk)) continue;
                    if ((byte)tk is not (MonoTypeClass or MonoTypeGenericInst)) continue;
                    if (!TryReadRawI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 16 || fOff >= 0x4000) continue;
                    string fname = NormalizeMonoFieldName(TryReadCStringRaw(reader,
                        TryReadRawU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96));
                    if (!IsWrapperDataUnwrapField(fname)) continue;
                    ulong cSlot = objPtr + (uint)fOff;
                    if (!TryReadRawU64(reader, cSlot, out ulong cPtr) || !BoundedReader.Pointer(cPtr) || cPtr == objPtr) continue;
                    if (!TryReadRawU64(reader, cPtr, out ulong cVt) || !BoundedReader.Pointer(cVt)) continue;
                    if (!TryReadRawU64(reader, cVt, out ulong cCls) || !BoundedReader.Pointer(cCls)) continue;
                    string? cName = TryReadMonoClassName(reader, layout, cCls, out string cNs);
                    if (string.IsNullOrWhiteSpace(cName) || IsMonoNoiseNamespace(cNs)) continue;
                    childSlotAddr = cSlot; childPtr = cPtr; childVtable = cVt; childKlass = cCls; childClsName = cName;
                    return true;
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadRawU64(reader, cur + (uint)layout.ClassParentOffset, out cur)) break;
        }
        return false;
    }

    static bool TryFindIl2CppUnwrapChild(
        BoundedReader reader, UnityIl2CppRuntimeDiscovery.Il2CppLayout layout, ulong objPtr, ulong objKlass,
        out ulong childSlotAddr, out ulong childPtr, out ulong childKlass, out string childClsName)
    {
        childSlotAddr = childPtr = childKlass = 0;
        childClsName = "";
        ulong cur = objKlass;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadIl2CppFieldTable(reader, layout, cur, out int fCount, out ulong fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadRawU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur) break;
                    if (!TryReadRawU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong typePtr) || !BoundedReader.Pointer(typePtr)) continue;
                    if (!TryReadRawU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)) continue;
                    if ((attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadRawI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk)) continue;
                    if ((byte)tk is not (MonoTypeClass or MonoTypeGenericInst)) continue;
                    if (!TryReadRawI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 16 || fOff >= 0x4000) continue;
                    string fname = NormalizeMonoFieldName(TryReadCStringRaw(reader,
                        TryReadRawU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96));
                    if (!IsWrapperDataUnwrapField(fname)) continue;
                    ulong cSlot = objPtr + (uint)fOff;
                    if (!TryReadRawU64(reader, cSlot, out ulong cPtr) || !BoundedReader.Pointer(cPtr) || cPtr == objPtr) continue;
                    if (!TryReadRawU64(reader, cPtr + (uint)layout.ObjectClassOffset, out ulong cCls) || !BoundedReader.Pointer(cCls)) continue;
                    string? cName = TryReadIl2CppClassName(reader, layout, cCls, out string cNs);
                    if (string.IsNullOrWhiteSpace(cName) || IsMonoNoiseNamespace(cNs)) continue;
                    childSlotAddr = cSlot; childPtr = cPtr; childKlass = cCls; childClsName = cName;
                    return true;
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadRawU64(reader, cur + (uint)layout.ClassParentOffset, out cur)) break;
        }
        return false;
    }

    static List<SelectedFieldSpec> CollectMonoObjectScalars(
        BoundedReader reader, MonoLayout layout, WatchedSelectionSlot slot,
        ulong objPtr, ulong objKlass, string dataClsName, IReadOnlyList<Godot4MemoryGuard> guards)
    {
        var specs = new List<SelectedFieldSpec>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ulong cur = objKlass;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur) && specs.Count < MaxFieldsPerSelectedObject; depth++)
        {
            if (TryReadMonoFieldTable(reader, layout, cur, out int fCount, out ulong fBase))
            {
                for (int i = 0; i < fCount && specs.Count < MaxFieldsPerSelectedObject; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadRawU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur) break;
                    if (!TryReadRawU64(reader, fPtr, out ulong typePtr) || !BoundedReader.Pointer(typePtr)) continue;
                    if (!TryReadRawU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)) continue;
                    if ((attrs & (FieldAttrStatic | FieldAttrLiteral | FieldAttrInitOnly)) != 0) continue;
                    if (!TryReadRawI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
                    if (!TryReadRawI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 16 || fOff >= 0x4000) continue;
                    string fname = NormalizeMonoFieldName(TryReadCStringRaw(reader,
                        TryReadRawU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96));
                    if (string.IsNullOrEmpty(fname) || IsNoiseSelectedField(fname) || !seen.Add(fname)) continue;
                    if (TryMapSelectedScalar((byte)tk, out string targetType, out double min, out double max, out bool intOnly))
                    {
                        string logical = $"selected.{slot.FieldName}.{dataClsName}.{fname}";
                        specs.Add(new SelectedFieldSpec(
                            logical, slot.OwnerClassName, slot.FieldName, dataClsName, fname,
                            targetType, (byte)tk, objPtr + (uint)fOff, objPtr, guards,
                            min, max, intOnly, ScoreSelectedField(fname)));
                    }
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadRawU64(reader, cur + (uint)layout.ClassParentOffset, out cur)) break;
        }
        return [.. specs.OrderByDescending(static s => s.EvidenceRank).ThenBy(static s => s.FieldName.TrimStart('_'), StringComparer.OrdinalIgnoreCase)];
    }

    static List<SelectedFieldSpec> CollectIl2CppObjectScalars(
        BoundedReader reader, UnityIl2CppRuntimeDiscovery.Il2CppLayout layout, WatchedSelectionSlot slot,
        ulong objPtr, ulong objKlass, string dataClsName, IReadOnlyList<Godot4MemoryGuard> guards)
    {
        var specs = new List<SelectedFieldSpec>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ulong cur = objKlass;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur) && specs.Count < MaxFieldsPerSelectedObject; depth++)
        {
            if (TryReadIl2CppFieldTable(reader, layout, cur, out int fCount, out ulong fBase))
            {
                for (int i = 0; i < fCount && specs.Count < MaxFieldsPerSelectedObject; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadRawU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur) break;
                    if (!TryReadRawU64(reader, fPtr + (uint)layout.FieldTypeOffset, out ulong typePtr) || !BoundedReader.Pointer(typePtr)) continue;
                    if (!TryReadRawU16(reader, typePtr + (uint)layout.TypeAttrsOffset, out ushort attrs)) continue;
                    if ((attrs & (FieldAttrStatic | FieldAttrLiteral | FieldAttrInitOnly)) != 0) continue;
                    if (!TryReadRawI8(reader, typePtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
                    if (!TryReadRawI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < 16 || fOff >= 0x4000) continue;
                    string fname = NormalizeMonoFieldName(TryReadCStringRaw(reader,
                        TryReadRawU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnPtr) ? fnPtr : 0, 96));
                    if (string.IsNullOrEmpty(fname) || IsNoiseSelectedField(fname) || !seen.Add(fname)) continue;
                    if (TryMapSelectedScalar((byte)tk, out string targetType, out double min, out double max, out bool intOnly))
                    {
                        string logical = $"selected.{slot.FieldName}.{dataClsName}.{fname}";
                        specs.Add(new SelectedFieldSpec(
                            logical, slot.OwnerClassName, slot.FieldName, dataClsName, fname,
                            targetType, (byte)tk, objPtr + (uint)fOff, objPtr, guards,
                            min, max, intOnly, ScoreSelectedField(fname)));
                    }
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadRawU64(reader, cur + (uint)layout.ClassParentOffset, out cur)) break;
        }
        return [.. specs.OrderByDescending(static s => s.EvidenceRank).ThenBy(static s => s.FieldName.TrimStart('_'), StringComparer.OrdinalIgnoreCase)];
    }

    internal static Godot4TrialTarget? ReadCurrentSelected(
        BoundedReader reader,
        SelectedFieldSpec spec,
        string identity,
        bool canEdit)
    {
        if (!VerifyGuards(reader, spec.Guards))
            return null;

        int byteLen = spec.MonoType switch
        {
            MonoTypeBoolean => 1,
            MonoTypeI4 or MonoTypeU4 or MonoTypeR4 => 4,
            MonoTypeI8 or MonoTypeU8 or MonoTypeR8 => 8,
            _ => 0
        };
        if (byteLen == 0) return null;
        if (reader.Raw(spec.FieldAddress, byteLen) is not { } raw) return null;

        string? valueText = spec.MonoType switch
        {
            MonoTypeBoolean => raw[0] <= 1 ? (raw[0] != 0 ? "true" : "false") : null,
            MonoTypeI4 => BinaryPrimitives.ReadInt32LittleEndian(raw).ToString(CultureInfo.InvariantCulture),
            MonoTypeU4 => BinaryPrimitives.ReadUInt32LittleEndian(raw).ToString(CultureInfo.InvariantCulture),
            MonoTypeI8 => BinaryPrimitives.ReadInt64LittleEndian(raw).ToString(CultureInfo.InvariantCulture),
            MonoTypeU8 => BinaryPrimitives.ReadUInt64LittleEndian(raw).ToString(CultureInfo.InvariantCulture),
            MonoTypeR4 => FormatFiniteFloat(BinaryPrimitives.ReadSingleLittleEndian(raw)),
            MonoTypeR8 => FormatFiniteDouble(BinaryPrimitives.ReadDoubleLittleEndian(raw)),
            _ => null
        };
        if (valueText == null) return null;

        var attr = new EngineAttribute(
            spec.LogicalName,
            valueText,
            spec.TargetType,
            Label: "",
            Note: $"当前选中对象（{spec.OwnerClassName}.{spec.SlotFieldName} → {spec.DataClassName}）；随游戏内点击实时切换，写入带完整指针守卫",
            CanTrialWrite: canEdit,
            SourceName: $"{spec.DataClassName}.{spec.FieldName}",
            Group: SelectedGroupName,
            EvidenceRank: spec.EvidenceRank,
            CanLock: canEdit)
        {
            StorageBinding = $"sel:{spec.DataObjectAddress:X}:{spec.FieldAddress:X}:{spec.TargetType}",
            ShowInQuickPanel = true,
            Structure = new AttributeStructure(spec.DataClassName, "selected_object", "managed_selected")
        };

        var primaryGuard = spec.Guards.Count > 0 ? spec.Guards[0] : null;
        IReadOnlyList<Godot4MemoryGuard>? ctxGuards = spec.Guards.Count > 1 ? spec.Guards.Skip(1).ToArray() : null;
        var storage = new Godot4Storage(
            spec.FieldAddress, raw, attr,
            primaryGuard?.Address ?? 0, primaryGuard?.Bytes,
            ContextGuards: ctxGuards);
        return new Godot4TrialTarget(identity, $"sel:{spec.DataObjectAddress:X}:{spec.FieldName}", storage,
            spec.Minimum, spec.Maximum, spec.IntegerOnly);
    }

    static bool TryMapSelectedScalar(byte tk, out string targetType, out double min, out double max, out bool intOnly)
    {
        switch (tk)
        {
            case MonoTypeBoolean: targetType = "Bool"; min = 0; max = 1; intOnly = true; return true;
            case MonoTypeI4: targetType = "Int32"; min = -1_000_000_000; max = 1_000_000_000; intOnly = true; return true;
            case MonoTypeU4: targetType = "UInt32"; min = 0; max = 2_000_000_000; intOnly = true; return true;
            case MonoTypeI8: targetType = "Int64"; min = -1_000_000_000_000; max = 1_000_000_000_000; intOnly = true; return true;
            case MonoTypeU8: targetType = "UInt64"; min = 0; max = 1_000_000_000_000; intOnly = true; return true;
            case MonoTypeR4: targetType = "Float32"; min = -1e7; max = 1e7; intOnly = false; return true;
            case MonoTypeR8: targetType = "Float64"; min = -1e10; max = 1e10; intOnly = false; return true;
            default: targetType = ""; min = max = 0; intOnly = false; return false;
        }
    }

    static int ScoreSelectedField(string fieldName)
    {
        string f = fieldName.TrimStart('_').ToLowerInvariant();
        if (f.Contains("hp", StringComparison.Ordinal) || f.Contains("health", StringComparison.Ordinal)
            || f.Contains("atk", StringComparison.Ordinal) || f.Contains("attack", StringComparison.Ordinal)
            || f.Contains("def", StringComparison.Ordinal) || f.Contains("dmg", StringComparison.Ordinal)
            || f.Contains("damage", StringComparison.Ordinal) || f.Contains("exp", StringComparison.Ordinal)
            || f.Contains("level", StringComparison.Ordinal) || f is "lv" or "mp" or "mana" or "speed" or "spd"
            || f.Contains("count", StringComparison.Ordinal) || f.Contains("amount", StringComparison.Ordinal)
            || f.Contains("crit", StringComparison.Ordinal) || f.Contains("power", StringComparison.Ordinal)
            || f.Contains("stamina", StringComparison.Ordinal) || f.Contains("energy", StringComparison.Ordinal))
            return 122;
        return 112;
    }

    static bool IsNoiseSelectedField(string fieldName)
    {
        string f = fieldName.TrimStart('_').ToLowerInvariant();
        if (f.Length == 0 || f.StartsWith("k__", StringComparison.Ordinal) || f.Contains("backingfield", StringComparison.Ordinal))
            return true;
        if (f is "id" or "uid" or "guid" or "hash" or "hashcode" or "instanceid" or "index" or "slotindex" or "sortorder" or "layer")
            return true;
        return f.Contains("color", StringComparison.Ordinal) || f.Contains("alpha", StringComparison.Ordinal)
            || f.Contains("width", StringComparison.Ordinal) || f.Contains("height", StringComparison.Ordinal)
            || f.Contains("scale", StringComparison.Ordinal) && f.Contains("ui", StringComparison.Ordinal)
            || f.Contains("audio", StringComparison.Ordinal) || f.Contains("sound", StringComparison.Ordinal)
            || f.Contains("anim", StringComparison.Ordinal) || f.Contains("shader", StringComparison.Ordinal);
    }

    static bool IsMonoNoiseNamespace(string ns) =>
        ns.StartsWith("System", StringComparison.Ordinal)
        || ns.StartsWith("UnityEngine", StringComparison.Ordinal)
        || ns.StartsWith("Unity.", StringComparison.Ordinal)
        || ns.StartsWith("TMPro", StringComparison.Ordinal)
        || ns.StartsWith("Microsoft", StringComparison.Ordinal);

    static bool TryReadMonoFieldTable(BoundedReader reader, MonoLayout layout, ulong klass, out int fCount, out ulong fBase)
    {
        fCount = 0; fBase = 0;
        if (!TryReadRawI32(reader, klass + (uint)layout.ClassFieldCountOffset, out fCount)) return false;
        if (fCount <= 0 || fCount > 1024) return false;
        if (!TryReadRawU64(reader, klass + (uint)layout.ClassFieldsOffset, out fBase) || !BoundedReader.Pointer(fBase)) return false;
        return true;
    }

    static bool TryReadIl2CppFieldTable(BoundedReader reader, UnityIl2CppRuntimeDiscovery.Il2CppLayout layout, ulong klass, out int fCount, out ulong fBase)
    {
        fCount = 0; fBase = 0;
        if (layout.FieldCountIsU16)
        {
            if (!TryReadRawU16(reader, klass + (uint)layout.ClassFieldCountOffset, out ushort u16)) return false;
            fCount = u16;
        }
        else
        {
            if (!TryReadRawI32(reader, klass + (uint)layout.ClassFieldCountOffset, out fCount)) return false;
        }
        if (fCount <= 0 || fCount > 1024) return false;
        if (!TryReadRawU64(reader, klass + (uint)layout.ClassFieldsOffset, out fBase) || !BoundedReader.Pointer(fBase)) return false;
        return true;
    }

    static string? TryReadMonoClassName(BoundedReader reader, MonoLayout layout, ulong klass, out string ns)
    {
        ns = TryReadCStringRaw(reader, TryReadRawU64(reader, klass + (uint)layout.ClassNamespaceOffset, out ulong nsp) ? nsp : 0, 128) ?? "";
        return TryReadCStringRaw(reader, TryReadRawU64(reader, klass + (uint)layout.ClassNameOffset, out ulong np) ? np : 0, 128);
    }

    static string? TryReadIl2CppClassName(BoundedReader reader, UnityIl2CppRuntimeDiscovery.Il2CppLayout layout, ulong klass, out string ns)
    {
        ns = TryReadCStringRaw(reader, TryReadRawU64(reader, klass + (uint)layout.ClassNamespaceOffset, out ulong nsp) ? nsp : 0, 128) ?? "";
        return TryReadCStringRaw(reader, TryReadRawU64(reader, klass + (uint)layout.ClassNameOffset, out ulong np) ? np : 0, 128);
    }

    static string NormalizeMonoFieldName(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        if (raw.StartsWith('<'))
        {
            int gt = raw.IndexOf('>');
            if (gt > 1) return raw[1..gt];
        }
        return raw;
    }

    static bool TryReadRawU16(BoundedReader reader, ulong va, out ushort value)
    {
        value = 0;
        if (reader.Raw(va, 2) is not { } b) return false;
        value = BinaryPrimitives.ReadUInt16LittleEndian(b);
        return true;
    }

    static bool TryReadRawI8(BoundedReader reader, ulong va, out sbyte value)
    {
        value = 0;
        if (reader.Raw(va, 1) is not { } b) return false;
        value = unchecked((sbyte)b[0]);
        return true;
    }

    static string? TryReadCStringRaw(BoundedReader reader, ulong va, int maxLen)
    {
        if (!BoundedReader.Pointer(va)) return null;
        if (reader.Raw(va, maxLen) is not { } raw) return null;
        int end = Array.IndexOf(raw, (byte)0);
        if (end < 0) end = raw.Length;
        if (end == 0) return "";
        return System.Text.Encoding.UTF8.GetString(raw, 0, end);
    }

    static string? FormatFiniteFloat(float v) =>
        float.IsFinite(v) && Math.Abs(v) < 1e12f ? v.ToString("G7", CultureInfo.InvariantCulture) : null;

    static string? FormatFiniteDouble(double v) =>
        double.IsFinite(v) && Math.Abs(v) < 1e15d ? v.ToString("G10", CultureInfo.InvariantCulture) : null;
}
