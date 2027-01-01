// SPDX-License-Identifier: GPL-3.0-or-later
// Layouts checked against Godot 3.6 core/{array, dictionary}.cpp,
// ordered_hash_map.h, list.h, vector.h, variant.h. Bounded traversal.
using System.Text;
using System.Text.Json;
using CheatL.Core;
namespace CheatL.GodotProbe;

public sealed partial class GodotReader
{
    const int MaxEntries = 256, MaxRows = 768, MaxDepth = 2;
    const int MaxExtendedDictionaryEntries = 512;
    public const int MaxOwnedItemSlots = 16384;
    public static string TypeName(uint type) => type switch {
        0 => "Nil", 1 => "Bool", 2 => "Int64", 3 => "Float64", 4 => "String",
        17 => "Object", 18 => "Dictionary", 19 => "Array", _ => $"Variant({type})" };

    string? VariantString(ulong chars)
    {
        if (chars == 0) return "";
        if (!Ptr(chars) || r.Raw(chars - 4, 4) is not { } h) return null;
        uint n = U32(h);
        if (n < 1 || n > 257 || r.Raw(chars, (int)n * 2) is not { } bytes || bytes[^1] != 0 || bytes[^2] != 0) return null;
        var text = Encoding.Unicode.GetString(bytes, 0, bytes.Length - 2);
        return text.Any(char.IsControl) ? null : text;
    }

    internal string ReadScriptPath(ScriptRecord record)
    {
        // Resource paths are optional. Keep a unique res:// script path
        // only as a ranking clue, independently of scalar ownership.
        var header = r.Raw(record.Script, 0x380);
        if (header == null) return "";
        var paths = new HashSet<string>(StringComparer.Ordinal);
        for (int offset = 8; offset < header.Length; offset += 8)
        {
            ulong pointer = U64(header, offset);
            if (!Ptr(pointer) || r.Raw(pointer, 12) is not { } prefix
                || !prefix.AsSpan().SequenceEqual(scriptPathPrefix)) continue;
            if (VariantString(pointer) is { } path
                && (path.EndsWith(".gd", StringComparison.Ordinal) || path.EndsWith(".gdc", StringComparison.Ordinal)))
                paths.Add(path);
        }
        return paths.Count == 1 ? paths.Single() : "";
    }
    static readonly byte[] scriptPathPrefix = Encoding.Unicode.GetBytes("res://");
    string Scalar(byte[] bytes, uint type) => type switch {
        0 => "空", 1 or 2 or 3 => Decode(bytes, 0, type),
        4 => VariantString(U64(bytes, 8)) ?? "字符串未解析",
        17 => U64(bytes, 8) == 0 && U64(bytes, 16) == 0 ? "空引用" : "对象引用（未展开）", _ => "未展开" };

    // Every result represents all validated entries, or failure; never report a truncated
    // container as empty. No pointer addresses are included in the public result.
    List<(string Key, byte[] Value, ulong ValueAddress, IReadOnlyList<Godot4MemoryGuard> Guards)>? ArrayEntries(ulong p,int maximumEntries=MaxEntries)
    {
        if (!Ptr(p) || r.Raw(p, 24) is not { } header) return null;
        if (arrayMembersOffset == null)
        {
            var matched = new List<(int Offset, List<(string Key, byte[] Value, ulong ValueAddress, IReadOnlyList<Godot4MemoryGuard> Guards)> Items)>();
            foreach (int candOff in new[] { 8, 16 })
            {
                if (TryReadArrayAt(p, header, candOff, maximumEntries, out var candItems, throwOnBudget: false))
                    matched.Add((candOff, candItems));
            }
            if (matched.Count == 1)
            {
                arrayMembersOffset = matched[0].Offset;
                return matched[0].Items;
            }
            return null;
        }
        return TryReadArrayAt(p, header, arrayMembersOffset.Value, maximumEntries, out var entries, throwOnBudget: true)
            ? entries : null;

        bool TryReadArrayAt(ulong arrPtr, byte[] arrHeader, int membersOff, int limit,
            out List<(string Key, byte[] Value, ulong ValueAddress, IReadOnlyList<Godot4MemoryGuard> Guards)> entries, bool throwOnBudget)
        {
            entries = [];
            ulong a = U64(arrHeader, membersOff);
            byte[]? bytes = null, countHeader = null;
            if (a != 0)
            {
                if (!Ptr(a) || (countHeader = r.Raw(a - 4, 4)) == null) return false;
                uint n = U32(countHeader);
                if (throwOnBudget && n > limit && limit > MaxEntries)
                    throw new InvalidDataException($"背包共{n}个道具副本，超出单次完整核对预算{limit}；未返回空背包。");
                if (n < 1 || n > limit || (bytes = r.Raw(a, checked((int)n * 24))) == null) return false;
                Godot4MemoryGuard[] arrGuards =
                [
                    new(arrPtr + (ulong)membersOff, arrHeader.AsSpan(membersOff, 8).ToArray()),
                    new(a - 4, countHeader)
                ];
                for (int i = 0; i < n; i++)
                {
                    var v = bytes.AsSpan(i * 24, 24).ToArray(); if (U32(v) > 26) return false;
                    entries.Add(($"[{i}]", v, a + (ulong)i * 24 + 8, arrGuards));
                }
            }
            if (r.Raw(arrPtr, 24) is not { } after || !after.SequenceEqual(arrHeader)) return false;
            if (bytes != null && (r.Raw(a - 4, 4) is not { } nh || !nh.SequenceEqual(countHeader!) || r.Raw(a, bytes.Length) is not { } copy || !copy.SequenceEqual(bytes)))
                return false;
            return true;
        }
    }
    List<(string Key, byte[] Value, ulong ValueAddress, IReadOnlyList<Godot4MemoryGuard> Guards)>? DictionaryEntries(ulong p, int maximumEntries = MaxEntries)
    {
        if (!Ptr(p) || r.Raw(p, 32) is not { } header) return null;
        // Refcount + OrderedHashMap { List::_Data*, HashMap header }.
        ulong list = U64(header, 8); uint mapCount = U32(header, 28);
        if (mapCount > maximumEntries) return null;
        if (list == 0)
            return mapCount == 0 && r.Raw(p, 32) is { } emptyAgain && emptyAgain.SequenceEqual(header) ? [] : null;
        if (!Ptr(list) || r.Raw(list, 24) is not { } lh || U32(lh, 16) != mapCount) return null;
        ulong node = U64(lh), last = U64(lh, 8), previous = 0;
        var seen = new HashSet<ulong>(); var keys = new HashSet<string>();
        var checks = new List<(ulong Address, byte[] Bytes)>();
        var result = new List<(string, byte[], ulong, IReadOnlyList<Godot4MemoryGuard>)>();
        var listPtrGuard = new Godot4MemoryGuard(p + 8, header.AsSpan(8, 8).ToArray());
        var listHeaderGuard = new Godot4MemoryGuard(list, lh);
        for (int i = 0; i < mapCount; i++)
        {
            if (!Ptr(node) || !seen.Add(node) || r.Raw(node, 56) is not { } item || U64(item, 40) != previous || U64(item, 48) != list) return null;
            ulong key = U64(item);
            if (!Ptr(key) || r.Raw(key, 24) is not { } kb || U32(item, 8) > 26) return null;
            string? name = U32(kb) switch {
                4 => VariantString(U64(kb, 8)) is { } s ? "[" + JsonSerializer.Serialize(s) + "]" : null,
                2 => "[" + Decode(kb, 0, 2) + "]", _ => null };
            if (name == null || !keys.Add(name)) return null;
            checks.Add((key, kb)); checks.Add((node, item));
            Godot4MemoryGuard[] entryGuards =
            [
                listPtrGuard,
                listHeaderGuard,
                new(node, item.AsSpan(0, 8).ToArray()),
                new(node + 48, item.AsSpan(48, 8).ToArray()),
                new(key, kb)
            ];
            result.Add((name, item.AsSpan(8, 24).ToArray(), node + 16, entryGuards)); previous = node; node = U64(item, 32);
        }
        if (node != 0 || previous != last) return null;
        foreach (var c in checks)
            if (r.Raw(c.Address, c.Bytes.Length) is not { } again || !again.SequenceEqual(c.Bytes)) return null;
        if (r.Raw(p, 32) is not { } ph || !ph.SequenceEqual(header) || r.Raw(list, 24) is not { } ch || !ch.SequenceEqual(lh)) return null;
        return result;
    }
    internal sealed record ScalarStorage(ScriptRecord Owner, ulong Address, uint Type, string Value, byte[] Variant, string PathIdentity,
        IReadOnlyList<Godot4MemoryGuard>? ContainerGuards = null);
    // Re-resolve a displayed scalar path using the same bounded container traversal as Inspect.
    // No caller-supplied address or semantic field-name whitelist participates in resolution.
    internal ScalarStorage? ResolveScalar(ScriptRecord owner, string target, string? extendedDictionary = null)
    {
        var freshOwner = Refresh(owner);
        if (freshOwner == null || target.Length > 2048) return null;
        owner = freshOwner;
        var anchors = new List<(ulong Address, byte[] Bytes)>();
        var visited = new HashSet<ulong>();
        ScalarStorage? found = null;
        int count = 0;
        void Visit(string name, byte[] bytes, ulong address, int depth, string identity, List<Godot4MemoryGuard> pathGuards)
        {
            if (++count > MaxRows || !(target == name || target.StartsWith(name + "[", StringComparison.Ordinal))) return;
            uint type = U32(bytes); identity += $"/{address:X}:{type}";
            anchors.Add((address - 8, bytes));
            if (target == name)
            {
                if (type is 1 or 2 or 3) found = new(owner, address, type, Scalar(bytes, type), bytes, identity, pathGuards.ToArray());
                return;
            }
            if (type is not (18 or 19) || depth >= MaxDepth) return;
            ulong pointer = U64(bytes, 8);
            if (!visited.Add(pointer)) return;
            var entries = type == 19 ? ArrayEntries(pointer)
                : DictionaryEntries(pointer, depth == 0 && name == extendedDictionary ? MaxExtendedDictionaryEntries : MaxEntries);
            if (entries == null) return;
            var containerVariantGuard = new Godot4MemoryGuard(address - 8, bytes.AsSpan(0, 16).ToArray());
            foreach (var e in entries)
            {
                var nextGuards = new List<Godot4MemoryGuard>(pathGuards.Count + 1 + e.Guards.Count);
                nextGuards.AddRange(pathGuards);
                nextGuards.Add(containerVariantGuard);
                nextGuards.AddRange(e.Guards);
                Visit(name + e.Key, e.Value, e.ValueAddress, depth + 1, identity + $"@{pointer:X}", nextGuards);
            }
        }
        foreach (var member in owner.Fields)
        {
            if (target != member.Name && !target.StartsWith(member.Name + "[", StringComparison.Ordinal)) continue;
            var bytes = r.Raw(member.Address - 8, 24);
            if (bytes != null && U32(bytes) == member.Type) Visit(member.Name, bytes, member.Address, 0, "", []);
        }
        var current = Refresh(owner);
        if (found == null || current == null || current.Instance != owner.Instance || current.Script != owner.Script
            || current.Fields.Where((f,i) => f.Address != owner.Fields[i].Address).Any()) return null;
        foreach (var a in anchors)
            if (r.Raw(a.Address,24) is not {} again || !again.SequenceEqual(a.Bytes)) return null;
        return found;
    }
    public static EngineAttribute Exploration(EngineAttribute field) => field.Type is "Int64" or "Float64" or "Bool"
        && field.Value is not ("—" or "读取失效") ? field with {CanTrialWrite=true, EditScope="探索试改",
            Note="手动单次应用原始值 · 含义及游戏效果待验证；按实际存储类型写入，可能被游戏重算覆盖"} : field;
    public IReadOnlyList<EngineAttribute> Inspect(ScriptRecord owner, string? memberName = null, int maxDepth = MaxDepth,
        string? extendedDictionary = null)
    {
        // One additional read-only level supports nested relation metadata. Default UI
        // enumeration and scalar write depth remain unchanged; row/entry budgets still apply.
        if(maxDepth<0 || maxDepth>3)throw new ArgumentOutOfRangeException(nameof(maxDepth));
        var rows = new List<EngineAttribute>(); var path = new HashSet<ulong>();
        var roots = new List<(ulong Address, byte[] Bytes)>();
        void Visit(string name, byte[] bytes, int depth)
        {
            if (rows.Count >= MaxRows) return;
            uint type = U32(bytes); string typeName = TypeName(type);
            if (type is not (18 or 19))
            { rows.Add(new(name, Scalar(bytes, type), typeName)); return; }
            ulong p = U64(bytes, 8);
            if (depth >= maxDepth || path.Contains(p))
            { rows.Add(new(name, "未展开", typeName, Note: "只读 · 深度上限或循环引用")); return; }
            int limit = type == 18 && depth == 0 && name == extendedDictionary ? MaxExtendedDictionaryEntries : MaxEntries;
            var entries = type == 19 ? ArrayEntries(p) : DictionaryEntries(p, limit);
            if (entries == null)
            { rows.Add(new(name, "未解析", typeName, Note: $"只读 · 布局待验证、读取中变化或超过 {limit} 项")); return; }
            rows.Add(new(name, $"{entries.Count} 项", typeName, Note: "只读容器 · 非道具堆叠数量"));
            path.Add(p);
            foreach (var e in entries) Visit(name + e.Key, e.Value, depth + 1);
            path.Remove(p);
        }
        foreach (var f in owner.Fields.Where(f=>memberName==null || f.Name==memberName).OrderBy(f => f.Index))
        {
            if (rows.Count >= MaxRows) break;
            if (r.Raw(f.Address - 8, 24) is not { } v || U32(v) != f.Type)
                rows.Add(new(f.Name, "读取失效", TypeName(f.Type)));
            else { if (f.Type is 18 or 19) roots.Add((f.Address - 8, v)); Visit(f.Name, v, 0); }
        }
        if (rows.Count >= MaxRows) rows.Add(new("…", "最多展示 768 项", "Limit", Note: "内容未全部展开"));
        var current = Refresh(owner);
        foreach (var root in roots)
            if (r.Raw(root.Address, 24) is not { } again || !again.SequenceEqual(root.Bytes)) return [];
        // Member storage and container roots must still belong to the same instance.
        if (current == null || current.Fields.Where((f, i) => f.Address != owner.Fields[i].Address).Any()) return [];
        return rows;
    }
}
