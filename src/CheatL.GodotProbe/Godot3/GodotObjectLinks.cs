// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;
namespace CheatL.GodotProbe;

public sealed partial class GodotReader
{
    internal sealed record ObjectLink(ulong Target, IReadOnlyList<Godot4MemoryGuard> Guards);
    // Godot 3 Variant::ObjData: Reference pointer or ObjectRC for Node/Object.
    // ObjectRC::_ptr is first; require a live ObjectDB identity separately.
    ulong ObjectPointer(byte[] variant)
    {
        if (U32(variant) != 17) return 0;
        ulong rc = U64(variant, 8), reference = U64(variant, 16);
        if (rc == 0) return Ptr(reference) ? reference : 0;
        if (reference != 0 || !Ptr(rc) || r.Raw(rc, 8) is not { } before) return 0;
        ulong obj = U64(before);
        return Ptr(obj) && r.Raw(rc, 8) is { } after && before.SequenceEqual(after) ? obj : 0;
    }

    public ulong ReferencedObject(ScriptRecord owner, string fieldName)
    {
        var current = Refresh(owner);
        var field = current?.Fields.SingleOrDefault(f => f.Name == fieldName && f.Type == 17);
        if (field == null || r.Raw(field.Address - 8, 24) is not { } before) return 0;
        ulong obj = ObjectPointer(before);
        var final = Refresh(owner);
        return obj != 0 && final?.Fields.Any(f => f.Name == fieldName && f.Address == field.Address && f.Type == 17) == true
            && r.Raw(field.Address - 8, 24) is { } after && before.SequenceEqual(after)
            && ObjectPointer(after) == obj ? obj : 0;
    }

    internal ObjectLink? ReadLink(ScriptRecord owner, string fieldName)
    {
        var current = Refresh(owner);
        var field = current?.Fields.SingleOrDefault(f => f.Name == fieldName && f.Type == 17);
        if (field == null || r.Raw(field.Address - 8, 24) is not { } before) return null;
        ulong target = ObjectPointer(before);
        if (target == 0 || ReferencedObject(owner, fieldName) != target
            || r.Raw(field.Address - 8, 24) is not { } after || !before.SequenceEqual(after)) return null;
        var guards = MemberGuards(owner, field);
        guards.Add(new(field.Address - 8, before));
        ulong rc = U64(before, 8);
        if (rc != 0) guards.Add(new(rc, BitConverter.GetBytes(target)));
        return new(target, guards);
    }

    internal ObjectLink? ReadSingleArrayLink(ScriptRecord owner, string fieldName)
    {
        var current = Refresh(owner);
        var field = current?.Fields.SingleOrDefault(f => f.Name == fieldName && f.Type == 19);
        if (field == null || ReadVariant(field) is not { } variant || U32(variant) != 19
            || ReferencedArray(current!, field, null) is not [var target] || arrayMembersOffset is not { } offset)
            return null;
        ulong array = U64(variant, 8);
        var header = r.Raw(array + (ulong)offset, 8);
        if (header == null || !Ptr(U64(header))) return null;
        ulong data = U64(header);
        var count = r.Raw(data - 4, 4);
        var element = r.Raw(data, 24);
        if (count == null || U32(count) != 1 || element == null || ObjectPointer(element) != target
            || ReadVariant(field) is not { } after || !after.SequenceEqual(variant)) return null;
        var guards = MemberGuards(owner, field);
        guards.Add(new(field.Address - 8, variant));
        guards.Add(new(array + (ulong)offset, header));
        guards.Add(new(data - 4, count));
        guards.Add(new(data, element));
        if (U64(element, 8) is > 0 and var rc) guards.Add(new(rc, BitConverter.GetBytes(target)));
        return new(target, guards);
    }

    internal static List<Godot4MemoryGuard> MemberGuards(ScriptRecord owner, Member field) =>
    [
        new(owner.Object + (ulong)owner.ScriptOffset, BitConverter.GetBytes(owner.Instance)),
        new(owner.Instance + 8, BitConverter.GetBytes(owner.Object).Concat(BitConverter.GetBytes(owner.Script)).ToArray()),
        new(owner.Instance + (ulong)owner.MembersOffset, BitConverter.GetBytes(field.Address - (ulong)field.Index * 24 - 8))
    ];

    // Locate requested referents through ObjectDB and their script metadata.
    public IReadOnlyList<ScriptRecord> DiscoverReferences(IReadOnlyList<ScriptRecord> owners, IEnumerable<ulong> references)
    {
        var wanted = references.Where(Ptr).Distinct().Take(17).ToHashSet();
        if (wanted.Count > 16) throw new InvalidDataException("关联对象超过读取上限。");
        if (wanted.Count == 0) return [];
        var result = new List<ScriptRecord>();
        foreach (ulong tableAddress in owners.Select(x => x.Table).Distinct())
        {
            if (r.Raw(tableAddress, 16) is not { } h || !Ptr(U64(h)) || h[8] < 3 || h[8] > 20 || U32(h, 12) > 500000) continue;
            var table = new ObjectTable(tableAddress, U64(h), h[8], U32(h, 12));
            foreach (var entry in Entries(table, (int)Math.Min(table.Count * 2, 100000)))
            {
                if (!wanted.Contains(entry.Object) || !Vtable(entry.Object)) continue;
                var candidates = new List<ScriptRecord>();
                foreach (int off in owners.Select(x => x.ScriptOffset).Distinct())
                {
                    if (r.Raw(entry.Object + (ulong)off, 8) is not { } ob) continue;
                    ulong instance = U64(ob);
                    if (!Vtable(instance) || r.Raw(instance, StandardInstanceHeaderSize) is not { } si || U64(si, 8) != entry.Object) continue;
                    ulong script = U64(si, 16);
                    if (!Vtable(script) || MemberMap(script) is not { } map) continue;
                    foreach (var (moff, members, _) in MemberStorageCandidates(instance, si, map.Count))
                    {
                        var stub = new ScriptRecord(entry.Object, entry.Id, entry.Hash, tableAddress, instance, script, off, moff,
                            map.Select(p => new Member(p.Value, p.Key, 0, "", members + (ulong)p.Key * 24 + 8)).ToArray());
                        if (Refresh(stub) is { } resolved) candidates.Add(resolved);
                    }
                }
                if (candidates.Count == 1) result.Add(candidates[0]);
            }
        }
        return result;
    }
}
