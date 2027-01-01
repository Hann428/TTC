// SPDX-License-Identifier: GPL-3.0-or-later
// Adapted from the project's Python read-only probe. Layout research: bbfox0703,
// Zolt-Dump-Archive bc0f93cfd64559328bd214b6a2a44bbc43c22cd4 (GPL-3.0-or-later).
// Godot HashMap load rules cross-checked with Godot 3.6-stable core/hash_map.h.
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CheatL.Core;

namespace CheatL.GodotProbe;

public sealed record ObjectTable(ulong Address, ulong Buckets, int Power, uint Count);
public sealed record Entry(ulong Address, uint Hash, ulong Id, ulong Object);
public sealed record Member(string Name, int Index, uint Type, string Value, ulong Address);
public sealed record ScriptRecord(ulong Object, ulong Id, uint Hash, ulong Table, ulong Instance,
    ulong Script, int ScriptOffset, int MembersOffset, IReadOnlyList<Member> Fields);
public sealed record Discovery(int Pid, long StartTicks, string Engine, IReadOnlyList<ScriptRecord> Records);
public sealed record GodotScriptLayout(int ScriptOffset, int MembersOffset, string[] Members)
{
    public bool Matches(ScriptRecord record) => record.ScriptOffset == ScriptOffset && record.MembersOffset == MembersOffset
        && record.Fields.OrderBy(field => field.Index).Select(field => field.Name).SequenceEqual(Members);
}

public sealed partial class GodotReader
{
    readonly BoundedReader r;
    readonly ulong moduleBase;
    uint moduleSize;
    readonly List<Section> sections = [];
    readonly Dictionary<ulong, Dictionary<int, string>?> maps = new();
    readonly Dictionary<ulong, string> strings = new();
    readonly Dictionary<int, int> offsetVotes = new();
    int? arrayMembersOffset;
    internal int? CalibratedArrayMembersOffset { get => arrayMembersOffset; set => arrayMembersOffset = value; }
    readonly Action<string> progress;
    public GodotReader(BoundedReader reader, ulong baseAddress, Action<string>? onProgress = null)
    { r = reader; moduleBase = baseAddress; progress = onProgress ?? (_ => { }); }
    public byte[]? ReadNative(ulong obj, ulong offset, int count)
        => Ptr(obj) && offset <= 0x1000 && count is > 0 and <= 16
            ? r.Raw(obj + offset, count) : null;
    internal byte[]? ReadVariant(Member field) => r.Raw(field.Address - 8, 24);
    internal static string ScalarDisplay(byte[] variant, uint type) => Decode(variant, 0, type);
    public Entry? FindNativeObject(ScriptRecord owner, ulong obj)
    {
        var h = r.Raw(owner.Table, 16);
        if (!Ptr(obj) || h == null || !Ptr(U64(h)) || h[8] is < 3 or > 20 || U32(h, 12) > 500000) return null;
        var table = new ObjectTable(owner.Table, U64(h), h[8], U32(h, 12));
        var matches = Entries(table, (int)Math.Min(table.Count * 2, 100000)).Where(x => x.Object == obj).Take(2).ToArray();
        return matches.Length == 1 && Vtable(obj) && LiveNativeObject(owner.Table, matches[0]) ? matches[0] : null;
    }
    public bool LiveNativeObject(ulong tableAddress, Entry entry)
    {
        var h = r.Raw(tableAddress, 16);
        if (h == null || !Ptr(U64(h)) || h[8] is < 3 or > 20) return false;
        ulong bucket = U64(h) + (entry.Hash & ((1UL << h[8]) - 1)) * 8;
        var b = r.Raw(bucket, 8); ulong node = b == null ? 0 : U64(b);
        var seen = new HashSet<ulong>();
        for (int i = 0; i < 256 && Ptr(node) && seen.Add(node); i++)
        {
            var e = r.Raw(node, 32); if (e == null) return false;
            if (U64(e, 16) == entry.Id)
                return U64(e, 24) == entry.Object && U32(e) == entry.Hash && Vtable(entry.Object);
            node = U64(e, 8);
        }
        return false;
    }
    static uint U32(byte[] b, int o = 0) => BoundedReader.U32(b, o);
    static ulong U64(byte[] b, int o = 0) => BoundedReader.U64(b, o);
    static bool Ptr(ulong p) => BoundedReader.Pointer(p);
    public void Headers()
    {
        var b = r.Raw(moduleBase, 4096);
        if (b == null || b[0] != 'M' || b[1] != 'Z') throw new InvalidDataException("无法读取游戏模块。");
        int pe = checked((int)U32(b, 0x3c));
        if (pe < 0 || pe > 3500 || U32(b, pe) != 0x4550 || BitConverter.ToUInt16(b, pe + 4) != 0x8664)
            throw new InvalidDataException("当前解析器仅支持 x64 游戏。");
        moduleSize = U32(b, pe + 24 + 56);
        int count = BitConverter.ToUInt16(b, pe + 6), start = pe + 24 + BitConverter.ToUInt16(b, pe + 20);
        if (count > 32 || start + count * 40 > b.Length) throw new InvalidDataException("模块节表无效。");
        for (int i = 0; i < count; i++)
        {
            int o = start + i * 40; uint size = U32(b, o + 8), relative = U32(b, o + 12);
            if ((ulong)relative + size > moduleSize) throw new InvalidDataException("模块节范围无效。");
            sections.Add(new(Encoding.ASCII.GetString(b, o, 8).TrimEnd('\0'), moduleBase + relative, size, U32(b, o + 36)));
        }
    }
    public static string EngineEvidence(string executable, GodotPackVersion? pack = null)
    {
        using var stream = File.OpenRead(executable);
        long length = (pack?.Embedded == true ? GodotPackLocation.FindEmbedded(stream)?.Start : null) ?? stream.Length;
        if (length > 128L * 1048576) throw new InvalidDataException("版本检查超出预算。");
        stream.Position = 0;
        var block = new byte[65536]; string carry = "";
        var found = new HashSet<string>();
        while (stream.Position < length)
        {
            int count = (int)Math.Min(block.Length, length - stream.Position);
            stream.ReadExactly(block.AsSpan(0, count));
            string text = carry + Encoding.Latin1.GetString(block, 0, count);
            foreach (Match m in Regex.Matches(text, @"\b[34]\.[0-9]+\.(?:[0-9]+\.)?(?:stable|dev|rc)[A-Za-z0-9_.-]*", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                found.Add(m.Value);
            carry = text[^Math.Min(text.Length, 256)..];
        }
        string prefix = pack is { } expected ? $"{expected.Major}.{expected.Minor}." : "3.";
        return found.Where(x => x.StartsWith(prefix, StringComparison.Ordinal)).MaxBy(x => x.Length)
            ?? throw new InvalidDataException("没有找到与 Godot 3 资源包一致的 EXE 版本证据。");
    }
    bool Vtable(ulong obj)
    {
        if (!Ptr(obj)) return false;
        // Most objects are visited only once during a cold discovery. Reading a
        // whole 4 KiB cache page for each 8-byte vtable quickly exhausts the
        // request budget in later waves with thousands of live objects.
        var header = r.Raw(obj, 8);
        if (header == null) return false;
        ulong v = U64(header);
        return sections.Any(s => v >= s.Address && v < s.Address + s.Size && (s.Flags & 0x80000000) == 0);
    }
    public IEnumerable<Entry> Entries(ObjectTable t, int limit, int firstBucket = 0, int endBucket = int.MaxValue)
    {
        int count = Math.Min(1 << t.Power, endBucket); var seen = new HashSet<ulong>();
        for (int start = firstBucket; start < count; start += 4096)
        {
            var b = r.Read(t.Buckets + (ulong)start * 8, Math.Min(4096, count - start) * 8);
            if (b == null) continue;
            for (int o = 0; o < b.Length; o += 8)
            {
                ulong node = U64(b, o); int depth = 0;
                while (Ptr(node) && seen.Add(node) && depth++ < 256)
                {
                    // Object-table nodes are likewise visited once in a scan.
                    var e = r.Raw(node, 32); if (e == null) break;
                    yield return new(node, U32(e), U64(e, 16), U64(e, 24));
                    if (seen.Count >= limit) yield break;
                    node = U64(e, 8);
                }
            }
        }
    }
    public IReadOnlyList<ObjectTable> FindTables()
    {
        var result = new List<ObjectTable>();
        foreach (var section in sections.Where(x => (x.Flags & 0x80000000) != 0 && x.Size <= 16 * 1048576))
        {
            progress($"检查引擎数据区 {section.Name}（{section.Size / 1024} KiB）");
            for (uint start = 0; start < section.Size; start += 65536)
            {
                var b = r.Read(section.Address + start, (int)Math.Min(65536, section.Size - start));
                if (b == null) continue;
                for (int o = 0; o + 16 <= b.Length; o += 8)
                {
                    ulong ptr = U64(b, o); int power = b[o + 8]; uint count = U32(b, o + 12);
                    if (!Ptr(ptr) || (ptr >= moduleBase && ptr < moduleBase + moduleSize) || power < 3 || power > 20 || count < 10 || count > 500000) continue;
                    if (count > 8 * (1 << power) || (power >= 10 && count * 4 < (1 << power))) continue;
                    var table = new ObjectTable(section.Address + start + (ulong)o, ptr, power, count);
                    var sample = Entries(table, 32).ToArray();
                    int valid = sample.Count(e => e.Id > 0 && e.Id < 0x100000000 && Vtable(e.Object));
                    if (valid < 8 || valid < sample.Length * .8) continue;
                    result.Add(table);
                    if (result.Count > 8) throw new InvalidDataException("对象表存在过多歧义，未选择其中任意一项。");
                }
            }
        }
        return result;
    }
    string StringName(ulong data)
    {
        if (strings.TryGetValue(data, out var known)) return known;
        string value = ""; var b = Ptr(data) ? r.Read(data, 24) : null;
        if (b != null)
        {
            ulong cp = U64(b, 8), wp = U64(b, 16);
            // _Data.cname is a char buffer, not an aligned Godot object pointer.
            // StaticCString may start at any byte address; Raw/Read retain range and budget checks.
            if (cp >= 0x10000 && cp < 0x800000000000)
            {
                int firstLen = Math.Min(128, 4096 - (int)(cp & 4095UL));
                byte[]? ascii = r.Read(cp, firstLen);
                if (ascii != null)
                {
                    int end = Array.IndexOf(ascii, (byte)0);
                    if (end < 0 && firstLen < 128 && r.Read(cp + (ulong)firstLen, 128 - firstLen) is { } rest)
                    {
                        byte[] combined = new byte[ascii.Length + rest.Length];
                        Buffer.BlockCopy(ascii, 0, combined, 0, ascii.Length);
                        Buffer.BlockCopy(rest, 0, combined, ascii.Length, rest.Length);
                        ascii = combined;
                        end = Array.IndexOf(ascii, (byte)0);
                    }
                    if (end >= 2 && end <= 96)
                    {
                        var text = Encoding.ASCII.GetString(ascii, 0, end);
                        if (ValidName(text)) value = text;
                    }
                }
            }
            if (value.Length == 0 && Ptr(wp) && r.Read(wp - 4, 4) is { } h)
            {
                uint n = U32(h);
                if (n >= 2 && n <= 96 && r.Read(wp, (int)n * 2) is { } utf)
                {
                    string text = Encoding.Unicode.GetString(utf).TrimEnd('\0');
                    if (ValidName(text)) value = text;
                }
            }
        }
        if (strings.Count < 20000) strings[data] = value;
        return value;
    }
    static bool ValidName(string value) => Regex.IsMatch(value, @"^[A-Za-z_][A-Za-z_0-9]*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    public Dictionary<int, string>? MemberMap(ulong script)
    {
        if (maps.TryGetValue(script, out var cached)) return cached;
        maps[script] = null;
        var b = r.Read(script, 0x620); if (b == null) return null;
        for (int offset = 0x40; offset < 0x600; offset += 8)
        {
            ulong root = U64(b, offset), nil = U64(b, offset + 8); uint count = U32(b, offset + 16);
            if (!Ptr(root) || !Ptr(nil) || root == nil || count < 2 || count > 256) continue;
            foreach (var (left, right, key, val) in new[] { (16, 8, 48, 56), (0, 8, 40, 48), (0, 8, 48, 56), (8, 16, 48, 56) })
            {
                var stack = new Stack<ulong>(); stack.Push(root);
                var seen = new HashSet<ulong>(); var fields = new Dictionary<int, string>(); bool invalid = false;
                while (stack.Count > 0 && seen.Count <= count + 2)
                {
                    ulong node = stack.Pop(); if (node == nil || !Ptr(node) || !seen.Add(node)) continue;
                    var e = r.Read(node, 72); if (e == null) { invalid = true; break; }
                    uint index = U32(e, val); string name = StringName(U64(e, key));
                    if (name.Length > 0 && index < count)
                    {
                        if (fields.TryGetValue((int)index, out var previous) && previous != name) { invalid = true; break; }
                        fields[(int)index] = name;
                    }
                    stack.Push(U64(e, left)); stack.Push(U64(e, right));
                }
                if (!invalid && fields.Count == count && fields.Values.Distinct().Count() == count)
                    return maps[script] = fields;
            }
        }
        return null;
    }
    static string Decode(byte[] data, int index, uint type) => type switch
    {
        1 => data[index * 24 + 8] != 0 ? "true" : "false",
        2 => BitConverter.ToInt64(data, index * 24 + 8).ToString(CultureInfo.InvariantCulture),
        3 => double.IsFinite(BitConverter.ToDouble(data, index * 24 + 8)) ? BitConverter.ToDouble(data, index * 24 + 8).ToString("G17", CultureInfo.InvariantCulture) : "—",
        _ => "—"
    };
    public IReadOnlyList<ScriptRecord> Discover(Func<IEnumerable<string>, bool> relevant)
        => Discover(relevant, FindTables(), null, null);

    // Reuse only discovery hints from this process session. Re-read the table header and
    // script metadata; old object/member addresses are never copied to a new instance.
    public IReadOnlyList<ScriptRecord> DiscoverKnownScripts(IReadOnlyList<ScriptRecord> previous)
    {
        var tables = new List<ObjectTable>();
        foreach (ulong address in previous.Select(x=>x.Table).Distinct().Take(8))
        {
            var h = r.Raw(address, 16);
            if (h == null || !Ptr(U64(h)) || h[8] < 3 || h[8] > 20 || U32(h,12) > 500000) continue;
            tables.Add(new(address, U64(h), h[8], U32(h,12)));
        }
        return Discover(_=>true, tables, previous.Select(x=>x.Script).ToHashSet(), previous.Select(x=>x.ScriptOffset).Distinct().ToArray());
    }

    internal ObjectTable? RefreshTable(ulong address)
    {
        var header = r.Raw(address, 16);
        return header != null && Ptr(U64(header)) && header[8] is >= 3 and <= 20 && U32(header, 12) <= 500000
            ? new(address, U64(header), header[8], U32(header, 12)) : null;
    }

    internal ScriptRecord? ReadScript(ObjectTable table, Entry entry, Func<IEnumerable<string>, bool>? relevant = null)
        => ReadScript(table, entry, relevant ?? (_ => true), null, null, null);

    IReadOnlyList<ScriptRecord> Discover(Func<IEnumerable<string>, bool> relevant, IReadOnlyList<ObjectTable> tables,
        ISet<ulong>? knownScripts, int[]? knownOffsets, IReadOnlyList<GodotScriptLayout>? layouts = null)
    {
        var records = new List<ScriptRecord>();
        foreach (var table in tables)
        {
            int inspected = 0;
            foreach (var entry in Entries(table, (int)Math.Min(table.Count * 2, 100000)))
            {
                if (++inspected % 2000 == 0) progress($"解析对象 {inspected} / {table.Count}");
                if (ReadScript(table, entry, relevant, knownScripts, knownOffsets, layouts) is not { } record) continue;
                records.Add(record);
                if (records.Count > 64) throw new InvalidDataException("相关实例过多，无法完成可靠识别。");
            }
        }
        return records;
    }

    const int StandardInstanceHeaderSize = 40;
    const int DebugIndexMapSize = 24;
    static readonly int[] memberOffsets = [24, 32, 24 + DebugIndexMapSize, 32 + DebugIndexMapSize];
    static readonly int[] candidateScriptOffsets = Enumerable.Range(1, 30).Select(index => index * 8).ToArray();
    ScriptRecord? ReadScript(ObjectTable table, Entry entry, Func<IEnumerable<string>, bool> relevant,
        ISet<ulong>? knownScripts, int[]? knownOffsets, IReadOnlyList<GodotScriptLayout>? layouts)
    {
        if (!Ptr(entry.Object)) return null;
        byte[]? obj = null;
        bool broadSearch = knownScripts == null && layouts == null;
        if (broadSearch)
        {
            if (!Vtable(entry.Object) || r.Raw(entry.Object, 256) is not { } fullObject) return null;
            obj = fullObject;
        }
        var voted = offsetVotes.Where(x => x.Value >= 5).Select(x => x.Key).ToArray();
        foreach (int off in knownOffsets ?? (voted.Length > 0 ? voted : candidateScriptOffsets))
        {
            // Avoid pulling a 4 KiB page for every unrelated object on the fast path.
            var pointer = obj == null ? r.Raw(entry.Object + (ulong)off, 8) : null;
            ulong instance = obj != null ? U64(obj, off) : pointer != null ? U64(pointer) : 0;
            if (!Ptr(instance)) continue;
            var si = broadSearch ? r.Read(instance, StandardInstanceHeaderSize) : r.Raw(instance, StandardInstanceHeaderSize);
            if (si == null || U64(si, 8) != entry.Object) continue;
            ulong script = U64(si, 16);
            if (knownScripts != null && !knownScripts.Contains(script)) continue;
            if (obj == null && !Vtable(entry.Object) || !Vtable(instance) || !Vtable(script) || MemberMap(script) is not { } mapping) continue;
            offsetVotes[off] = offsetVotes.GetValueOrDefault(off) + 1;
            if (!relevant(mapping.Values)) continue;
            if (layouts != null && !layouts.Any(layout => layout.ScriptOffset == off && layout.Members.Length == mapping.Count
                && mapping.OrderBy(x => x.Key).Select(x => x.Value).SequenceEqual(layout.Members))) continue;
            var candidates = MemberStorageCandidates(instance, si, mapping.Count);
            if (candidates.Count != 1) continue;
            var found = candidates[0];
            var fields = mapping.Select(pair =>
            {
                uint type = U32(found.Bytes, pair.Key * 24);
                return new Member(pair.Value, pair.Key, type, Decode(found.Bytes, pair.Key, type), found.Members + (ulong)pair.Key * 24 + 8);
            }).ToArray();
            var record = new ScriptRecord(entry.Object, entry.Id, entry.Hash, table.Address, instance, script, off, found.Offset, fields);
            if (layouts != null && !layouts.Any(layout => layout.Matches(record))) continue;
            if (Refresh(record) is { } fresh) return fresh;
        }
        return null;
    }

    List<(int Offset, ulong Members, byte[] Bytes)> MemberStorageCandidates(ulong instance, byte[] header, int count)
    {
        // Godot 3 debug exports insert the hot-reload index map before the member vector.
        if (Ptr(U64(header, 24)) && Ptr(U64(header, 32)) && U64(header, 24) != U64(header, 32)
            && r.Read(instance, memberOffsets[^1] + sizeof(ulong)) is { } debugHeader
            && debugHeader.AsSpan(0, header.Length).SequenceEqual(header)
            && U32(debugHeader, 40) == count)
            header = debugHeader;

        var candidates = new List<(int, ulong, byte[])>();
        foreach (int offset in memberOffsets)
        {
            if (offset + sizeof(ulong) > header.Length) continue;
            ulong members = U64(header, offset);
            if (!Ptr(members) || r.Read(members - 4, 4) is not { } length || U32(length) != count) continue;
            var bytes = r.Read(members, count * 24);
            if (bytes != null && Enumerable.Range(0, count).All(i => U32(bytes, i * 24) <= 26))
                candidates.Add((offset, members, bytes));
        }
        return candidates;
    }

    public bool LiveIdentity(ScriptRecord rec)
    {
        var h = r.Raw(rec.Table, 16); if (h == null) return false;
        ulong table = U64(h); int power = h[8];
        if (!Ptr(table) || power < 3 || power > 20) return false;
        var b = r.Raw(table + (rec.Hash & ((1UL << power) - 1)) * 8, 8);
        ulong node = b == null ? 0 : U64(b); var seen = new HashSet<ulong>();
        for (int i = 0; i < 256 && Ptr(node) && seen.Add(node); i++)
        {
            var e = r.Raw(node, 32); if (e == null) return false;
            if (U64(e, 16) == rec.Id) return U64(e, 24) == rec.Object && U32(e) == rec.Hash;
            node = U64(e, 8);
        }
        return false;
    }
    public ScriptRecord? Refresh(ScriptRecord rec)
    {
        if (!LiveIdentity(rec)) return null;
        int headerSize = Math.Max(StandardInstanceHeaderSize, rec.MembersOffset + sizeof(ulong));
        var obj = r.Raw(rec.Object + (ulong)rec.ScriptOffset, 8); var si = r.Raw(rec.Instance, headerSize);
        if (obj == null || U64(obj) != rec.Instance || si == null || U64(si, 8) != rec.Object || U64(si, 16) != rec.Script) return null;
        ulong members = U64(si, rec.MembersOffset); int count = rec.Fields.Count;
        var h = r.Raw(members - 4, 4);
        var bytes = h != null && U32(h) == count ? r.Raw(members, count * 24) : null;
        if (bytes == null || rec.Fields.Any(x => U32(bytes, x.Index * 24) > 26)) return null;
        // GDScript is dynamic: a legitimate field can change Nil -> Object, Int -> Real,
        // etc. Re-read its type instead of re-running discovery for the entire player.
        // Write policy independently requires the expected type immediately before writing.
        var fields = rec.Fields.Select(x => {
            uint type = U32(bytes, x.Index * 24);
            return x with { Type = type, Value = Decode(bytes, x.Index, type), Address = members + (ulong)x.Index * 24 + 8 };
        }).ToArray();
        var after = r.Raw(rec.Instance, headerSize);
        if (after == null || !after.SequenceEqual(si) || !LiveIdentity(rec)) return null;
        return rec with { Fields = fields };
    }
    public IReadOnlyList<ulong> ReferencedArray(ScriptRecord owner, Member field, ISet<ulong>? known)
    {
        if (field.Type != 19) return [];
        var b = r.Raw(field.Address, 8); ulong ap = b == null ? 0 : U64(b);
        var h = Ptr(ap) ? r.Raw(ap, 24) : null; if (h == null) return [];
        var matches = new List<(int Offset, ulong[] References)>();
        foreach (int off in new[] { 8, 16 })
        {
            ulong a = U64(h, off); var nh = Ptr(a) ? r.Raw(a - 4, 4) : null; uint n = nh == null ? 0 : U32(nh);
            if (n < 1 || n > 16 || r.Raw(a, (int)n * 24) is not { } bytes) continue;
            var refs = Enumerable.Range(0, (int)n).Select(i => ObjectPointer(bytes.AsSpan(i * 24, 24).ToArray())).ToArray();
            // A locator may obtain candidate references before their objects have been resolved.
            // Such candidates must subsequently pass ObjectDB and script/ownership validation.
            if (refs.Any(p => !Ptr(p) || known != null && !known.Contains(p))) continue;
            // A second array read rejects a changing owner list during the sample.
            if (r.Raw(a, (int)n * 24) is not { } again || !again.SequenceEqual(bytes)) continue;
            if (!Enumerable.Range(0, (int)n).Select(i => ObjectPointer(again.AsSpan(i * 24, 24).ToArray())).SequenceEqual(refs)) continue;
            matches.Add((off, refs));
        }
        if (matches.Count != 1 || r.Raw(ap, 24) is not { } ah || !ah.SequenceEqual(h) || r.Raw(field.Address, 8) is not { } af || !af.SequenceEqual(b!) || !LiveIdentity(owner)) return [];
        var refreshedOwner = Refresh(owner);
        if (refreshedOwner == null || !refreshedOwner.Fields.Any(f => f.Name == field.Name && f.Address == field.Address && f.Type == field.Type)) return [];
        arrayMembersOffset = matches[0].Offset;
        return matches[0].References;
    }
}
