// SPDX-License-Identifier: GPL-3.0-or-later
// Godot 4.3 official ObjectDB/GDScript/HashMap/CowData layouts; dynamic offset
// discovery informed by Zolt-Dump-Archive bc0f93c (GPL-3.0). See source notice.
using System.Globalization;
using System.Text;
using CheatL.Core;
using static CheatL.GodotProbe.BoundedReader;
namespace CheatL.GodotProbe;

public sealed record Godot4Table(ulong Variable, ulong Slots, ulong MaximumAddress, uint Maximum, int IdOffset);
public sealed record Godot4Object(ulong Id, ulong Address, int InstanceOffset, ulong ScriptId, string ScriptPath);
internal sealed class Godot4ObjectTableReadException() : IOException("Godot 4 对象表暂不可读，需重新发现");
// A scalar changed between validated reads. This is not an ownership failure;
// an already armed lock may skip this pulse without writing or changing targets.
public sealed class Godot4ValueRaceException() : IOException("标量在字段定位期间变化");
public sealed class Godot4Layout
{
    readonly Dictionary<int, HashSet<ulong>> evidence = new();
    public int? Stride { get; private set; }
    public void Observe(ulong scriptId, int stride)
    {
        if (stride is not (24 or 40)) throw new InvalidDataException("未知 Variant 布局");
        if (evidence.Keys.Any(k => k != stride)) throw new InvalidDataException("不同脚本的 Variant 布局证据矛盾，停止读取");
        if (!evidence.TryGetValue(stride, out var scripts)) evidence[stride] = scripts = [];
        scripts.Add(scriptId);
        if (scripts.Count >= 2) Stride = stride;
    }
}
public sealed partial class Godot4Reader(BoundedReader r, ModuleInfo module, Godot4Layout? layout = null, Godot4NativeCatalog? native = null)
{
    readonly List<Section> sections = [];
    readonly Dictionary<ulong, string> scriptPaths = new();
    readonly byte[] liveGuard = new byte[16];
    static readonly int[] CandidateInstanceMemberOffsets = [0x20, 0x28, 0x30, 0x38, 0x40, 0x48, 0x50, 0x58];
    sealed record NamedMember(string Name, uint? Type);
    static readonly UTF32Encoding Utf32 = new(false, false, true);
    public IReadOnlyList<Section> Headers()
    {
        var b = r.Raw(module.Address, 4096) ?? throw new InvalidDataException("无法读取模块头");
        int pe = (int)U32(b, 0x3c);
        if (b[0] != 'M' || b[1] != 'Z' || pe < 64 || pe > 3500 || U32(b, pe) != 0x4550
            || BitConverter.ToUInt16(b, pe + 4) != 0x8664 || BitConverter.ToUInt16(b, pe + 24) != 0x20b)
            throw new InvalidDataException("Godot 4 适配器要求 x64 PE 模块");
        uint size = U32(b, pe + 80); int count = BitConverter.ToUInt16(b, pe + 6), start = pe + 24 + BitConverter.ToUInt16(b, pe + 20);
        if (count is 0 or > 32 || start + count * 40 > b.Length || size > module.Length) throw new InvalidDataException("模块节表无效");
        sections.Clear();
        for (int i = 0; i < count; i++)
        {
            int o = start + i * 40; uint n = U32(b, o + 8), offset = U32(b, o + 12);
            if ((ulong)offset + n > size) throw new InvalidDataException("模块节越界");
            sections.Add(new(Encoding.ASCII.GetString(b, o, 8).TrimEnd('\0'), module.Address + offset, n, U32(b, o + 36)));
        }
        return sections;
    }
    bool InModule(ulong p) => p >= module.Address && p - module.Address < (ulong)module.Length;
    bool Vtable(ulong p) => Pointer(p) && r.RawInto(p, liveGuard, 8) && InModule(U64(liveGuard));
    static ulong SlotId(ulong bits, uint slot) => ((bits & ((1UL << 39) - 1)) << 24) | slot | (bits & (1UL << 63));
    public Godot4Table FindTable()
    {
        if (sections.Count == 0) Headers();
        var matches = new List<Godot4Table>(); long scanned = 0;
        foreach (var section in sections.Where(s => (s.Flags & 0x80000000) != 0 && (s.Flags & 0x20000000) == 0))
        {
            if ((scanned += section.Size) > 16 * 1048576) throw new InvalidDataException("对象表发现超过 16 MiB 模块数据节预算");
            for (uint offset = 0; offset < section.Size; offset += 65536)
            {
                uint start = offset >= 16 ? offset - 16 : 0;
                uint end = (uint)Math.Min(section.Size, (ulong)offset + 65536 + 24);
                var block = r.Raw(section.Address + start, (int)(end - start)); if (block == null) continue;
                for (int k = (int)(offset - start); k + 8 <= block.Length && k < offset - start + 65536; k += 8)
                {
                    ulong slots = U64(block, k); if (!Pointer(slots) || InModule(slots)) continue;
                    // Only consider plausible neighbouring slot_max counters. No unbounded heap scan.
                    foreach (int delta in new[] {-4, -8, -12, -16, 8, 12, 16})
                    {
                        if (k + delta < 0 || k + delta + 4 > block.Length) continue;
                        uint max = U32(block, k + delta);
                        if (max < 8 || max > 1048576 || (max & (max - 1)) != 0) continue;
                        var head = r.Raw(slots, (int)Math.Min(max, 128) * 16); if (head == null) continue;
                        int valid = 0; int? idOffset = null; bool bad = false;
                        for (uint s = 0; s < head.Length / 16; s++)
                        {
                            ulong bits = U64(head, (int)s * 16), obj = U64(head, (int)s * 16 + 8);
                            if (obj == 0) continue;
                            if ((bits & ((1UL << 39) - 1)) == 0 || !Vtable(obj)) { bad = true; break; }
                            var header = r.Raw(obj, 128); if (header == null) { bad = true; break; }
                            ulong id = SlotId(bits, s);
                            var offsets = Enumerable.Range(1, 15).Select(x => x * 8).Where(o => U64(header, o) == id).ToArray();
                            if (offsets.Length != 1 || (idOffset.HasValue && idOffset != offsets[0])) { bad = true; break; }
                            idOffset = offsets[0]; valid++;
                        }
                        if (!bad && valid >= 4 && idOffset.HasValue)
                            matches.Add(new(section.Address + start + (ulong)k, slots, section.Address + start + (ulong)(k + delta), max, idOffset.Value));
                    }
                }
            }
        }
        var distinct = matches.Distinct().ToArray();
        if (distinct.Length != 1) throw new InvalidDataException(distinct.Length == 0 ? "Godot 4 对象表未通过身份校验；未进行全进程数值扫描" : "Godot 4 对象表证据有歧义，暂停解析");
        return distinct[0];
    }
    public Godot4Table RefreshTable(Godot4Table table)
    {
        var pointer = r.Raw(table.Variable, 8); var maximum = r.Raw(table.MaximumAddress, 4);
        // The bounded reader throws on budget exhaustion. Only missing bytes at the known table may be transient.
        if (pointer == null || maximum == null) throw new Godot4ObjectTableReadException();
        if (!Pointer(U64(pointer))) throw new InvalidDataException("Godot 4 对象表失效，请重新识别");
        uint n = U32(maximum);
        if (n < 8 || n > 1048576 || (n & (n - 1)) != 0) throw new InvalidDataException("Godot 4 对象槽数量无效");
        return table with { Slots = U64(pointer), Maximum = n };
    }
    public bool Live(Godot4Table table, ulong id, ulong obj)
    {
        uint slot = (uint)(id & 0xffffff);
        if (slot >= table.Maximum || !Pointer(obj)) return false;
        bool tableMatches = r.RawInto(table.Variable, liveGuard, 8) && U64(liveGuard) == table.Slots;
        bool slotMatches = r.RawInto(table.Slots + slot * 16, liveGuard, 16)
            && U64(liveGuard, 8) == obj && SlotId(U64(liveGuard), slot) == id;
        bool objectMatches = r.RawInto(obj + (ulong)table.IdOffset, liveGuard, 8) && U64(liveGuard) == id;
        return tableMatches && slotMatches && objectMatches && Vtable(obj);
    }
    internal bool CaptureLiveGuards(Godot4Table table, Godot4Object record, List<Godot4MemoryGuard> guards)
    {
        if(!CaptureObject(record.Id,record.Address))return false;
        if(record.InstanceOffset<0)return true;
        ulong linkAddress=record.Address+(ulong)record.InstanceOffset;
        var link=r.Raw(linkAddress,8);
        if(link==null || !Pointer(U64(link)))return false;
        ulong instance=U64(link);
        var header=r.Raw(instance,32);
        if(header==null || !InModule(U64(header)) || U64(header,8)!=record.Id || U64(header,16)!=record.Address
            || !CaptureObject(record.ScriptId,U64(header,24)))return false;
        guards.AddRange([new(linkAddress,link),new(instance,header)]);
        return true;

        bool CaptureObject(ulong objectId,ulong address)
        {
            uint slot=(uint)(objectId & 0xffffff);
            if(slot>=table.Maximum || !Pointer(address))return false;
            ulong slotAddress=table.Slots+slot*16UL, idAddress=address+(ulong)table.IdOffset;
            var slots=r.Raw(table.Variable,8);
            var cell=r.Raw(slotAddress,16);
            var id=r.Raw(idAddress,8);
            var vtable=r.Raw(address,8);
            if(slots==null || U64(slots)!=table.Slots || cell==null || SlotId(U64(cell),slot)!=objectId
                || U64(cell,8)!=address || id==null || U64(id)!=objectId || vtable==null || !InModule(U64(vtable)))
                return false;
            guards.AddRange([new(table.Variable,slots),new(slotAddress,cell),new(idAddress,id),new(address,vtable)]);
            return true;
        }
    }
    public IEnumerable<(ulong Id, ulong Object)> Slots(Godot4Table table, uint first, uint count)
        => Slots(table, first, count, null);

    internal IEnumerable<(ulong Id, ulong Object)> Slots(Godot4Table table, uint first, uint count,
        Action? unreadable)
    {
        if (first >= table.Maximum || count == 0) yield break;
        count = Math.Min(count, table.Maximum - first);
        var b = r.Raw(table.Slots + first * 16, (int)count * 16);
        if (b == null)
        {
            // A wider span can cross a temporarily unreadable page. Preserve
            // the old smaller-span behavior for the readable remainder.
            if (count <= 32) unreadable?.Invoke();
            for (uint offset = 0; count > 32 && offset < count; offset += 32)
                foreach (var entry in Slots(table, first + offset, Math.Min(32u, count - offset), unreadable))
                    yield return entry;
            yield break;
        }
        for (uint i = 0; i < count; i++)
        {
            ulong bits = U64(b, (int)i * 16), obj = U64(b, (int)i * 16 + 8);
            if (Pointer(obj) && (bits & ((1UL << 39) - 1)) != 0) yield return (SlotId(bits, first + i), obj);
        }
    }
    internal void DiscoverNativeClasses()
    {
        if (native == null) return;
        if (!native.DiscoveryPending)
        {
            native.RefreshIfAppended(r, Name);
            return;
        }
        if (sections.Count == 0) Headers();
        native.Discover(r, module, sections, Name);
    }
    public Godot4Object? Inspect(Godot4Table table, ulong id, ulong obj)
    {
        if (!Live(table, id, obj)) return null;
        var h = r.Raw(obj, 512); if (h == null) return null;
        var candidates = new List<Godot4Object>();
        for (int o = 8; o < h.Length; o += 8)
        {
            ulong instance = U64(h, o); if (!Pointer(instance) || InModule(instance)) continue;
            var b = r.Raw(instance, 32);
            if (b == null || !InModule(U64(b)) || U64(b, 8) != id || U64(b, 16) != obj) continue;
            ulong script = U64(b, 24); var sh = Pointer(script) ? r.Raw(script + (ulong)table.IdOffset, 8) : null;
            if (sh == null || !Live(table, U64(sh), script)) continue;
            candidates.Add(new(id, obj, o, U64(sh), ScriptPath(table, script)));
        }
        if(candidates.Count==1 && Live(table,id,obj))return candidates[0];
        if(candidates.Count!=0 || native==null)return null;
        DiscoverNativeClasses();
        string? className=native.ClassName(r,module,obj,Name);
        return className!=null && Live(table,id,obj)?new(id,obj,-1,0,$"native://{className}"):null;
    }
    byte[]? ScriptHeader(Godot4Table table, ulong script)
    {
        var h = r.Raw(script, 2048); if (h == null) return null;
        // Allocator slabs place several GDScript objects next to each other. A
        // bounded read still must not mistake the neighbour's metadata for ours.
        for (int o = 128; o + table.IdOffset + 8 <= h.Length; o += 8)
            if (InModule(U64(h, o)) && Live(table, U64(h, o + table.IdOffset), script + (ulong)o))
                return h[..o];
        return h;
    }
    string ScriptPath(Godot4Table table, ulong script)
    {
        if (scriptPaths.TryGetValue(script, out var cached)) return cached;
        var h = ScriptHeader(table, script); if (h == null) return "脚本路径未确认";
        var found = new HashSet<string>();
        for (int o = 64; o + 8 <= h.Length; o += 8)
        {
            string? value = Text(U64(h, o), 512);
            if (IsSupportedScriptPath(value)) found.Add(value!);
        }
        return scriptPaths[script] = found.Count == 1 ? found.Single() : "脚本路径未确认";
    }

    internal static bool IsSupportedScriptPath(string? value)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith("res://", StringComparison.Ordinal))
            return false;
        if (value.EndsWith(".gd", StringComparison.Ordinal) || value.EndsWith(".gdc", StringComparison.Ordinal))
            return true;
        int sep = value.IndexOf("::GDScript_", StringComparison.Ordinal);
        if (sep <= "res://".Length) return false;
        string scene = value[..sep];
        string subId = value[(sep + "::GDScript_".Length)..];
        return (scene.EndsWith(".tscn", StringComparison.Ordinal) || scene.EndsWith(".scn", StringComparison.Ordinal))
            && subId.Length > 0 && !subId.Contains("::", StringComparison.Ordinal);
    }
    string? Text(ulong pointer, int maximum)
    {
        if (pointer == 0) return "";
        if (!Pointer(pointer)) return null;
        var size = r.Raw(pointer - 8, 8); if (size == null || U64(size) is 0 || U64(size) > (ulong)maximum + 1) return null;
        int n = (int)U64(size); var b = r.Raw(pointer, n * 4);
        if (b == null || U32(b, b.Length - 4) != 0) return null;
        try { string s = Utf32.GetString(b, 0, b.Length - 4); return s.Any(char.IsControl) ? null : s; } catch (DecoderFallbackException) { return null; }
    }
    string? Name(ulong data)
    {
        if (!Pointer(data)) return null;
        var b = r.Raw(data, 24); if (b == null) return null;
        string? name;
        if (U64(b, 8) == 0) name = Text(U64(b, 16), 128);
        else
        {
            ulong p = U64(b, 8);
            if (p < 0x10000UL || p >= 0x00008000_0000_0000UL) return null;
            var chars = new List<byte>();
            bool terminated = false;
            for (int i = 0; i < 129;)
            {
                // Static UTF-8 StringNames are common in ClassDB. Read bounded
                // blocks instead of a kernel read per character, retaining the
                // byte fallback when a name ends next to an unreadable page.
                var chunk = r.Raw(p + (ulong)i, Math.Min(32,129-i)) ?? r.Raw(p + (ulong)i,1);
                if(chunk==null)return null;
                int end=Array.IndexOf(chunk,(byte)0);
                chars.AddRange(end<0?chunk:chunk.AsSpan(0,end).ToArray());
                i+=chunk.Length;
                if(end>=0){terminated=true;break;}
            }
            if (!terminated) return null;
            try { name = new UTF8Encoding(false, true).GetString(chars.ToArray()); } catch (DecoderFallbackException) { return null; }
        }
        // StringName is not limited to source-language identifiers. GDScript
        // inserts export group markers such as @group_N_Caption into member maps.
        return string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(char.IsControl) ? null : name;
    }
    // Require a complete, unique map with the same cardinality as the live member vector.
    Dictionary<int, NamedMember>? MemberMap(Godot4Table table, ulong script, int count)
    {
        var h = ScriptHeader(table, script); if (h == null) return null;
        var candidates = new List<Dictionary<int, NamedMember>>();
        for (int o = 64; o + 48 <= h.Length; o += 8)
        {
            if (U32(h, o + 44) != count || U32(h, o + 40) is < 2 or > 28 || !Pointer(U64(h, o + 8)) || !Pointer(U64(h, o + 16))) continue;
            ulong head = U64(h, o + 24), tail = U64(h, o + 32), node = head, previous = 0;
            var seen = new HashSet<ulong>(); var map = new Dictionary<int, NamedMember>(); var names = new HashSet<string>();
            for (int i = 0; i < count && Pointer(node) && seen.Add(node); i++)
            {
                var e = r.Raw(node, 80); if (e == null || U64(e, 8) != previous) break;
                int index = (int)U32(e, 24); string? name = Name(U64(e, 16));
                uint kind = U32(e, 64), builtin = U32(e, 72);
                if (kind > 4 || e[68] > 1 || builtin > 38) break;
                uint? declared = e[68] == 1 ? kind == 1 ? builtin : kind >= 2 ? 24u : null : null;
                if (index < 0 || index >= count || name == null || !map.TryAdd(index, new(name, declared)) || !names.Add(name)) break;
                previous = node; node = U64(e);
            }
            if (node == 0 && previous == tail && map.Count == count) candidates.Add(map);
        }
        return candidates.Count == 1 ? candidates[0] : null;
    }
    EngineAttribute? Value(Godot4Table table, string name, byte[] b, int offset)
    {
        uint type = U32(b, offset); ulong value = U64(b, offset + 8);
        if (type >= 39) return null;
        string text, label, reference = "";
        switch (type)
        {
            case 0: label = "Nil"; text = "空"; break;
            case 1: if (value > 1) return null; label = "Bool"; text = value == 0 ? "false" : "true"; break;
            case 2: label = "Int64"; text = unchecked((long)value).ToString(CultureInfo.InvariantCulture); break;
            case 3: double d = BitConverter.Int64BitsToDouble((long)value); if (!double.IsFinite(d)) return null; label = "Float64"; text = d.ToString("G17", CultureInfo.InvariantCulture); break;
            case 4: label = "String"; text = Text(value, 256) ?? "字符串超限或读取未确认"; break;
            case 21: label = "StringName"; text = value == 0 ? "" : Name(value) ?? "字符串未确认"; break;
            case 24:
                label = "Object"; ulong obj = U64(b, offset + 16);
                if (value != 0 && Live(table, value, obj)) reference = value.ToString(CultureInfo.InvariantCulture);
                text = value == 0 && obj == 0 ? "空对象" : reference.Length > 0 ? $"对象编号 {reference}" : "对象引用未确认"; break;
            case 27: label = "Dictionary"; text = "字典（未展开）"; break;
            case 28: label = "Array"; text = "数组（未展开）"; break;
            default: label = $"Variant({type})"; text = "此类型未展开"; break;
        }
        return new(name, text, label, "待判断", "Godot 4 脚本字段 · 游戏含义待确认", ReferenceObjectId: reference);
    }
    public IReadOnlyList<EngineAttribute> Fields(Godot4Table table, Godot4Object record, bool observeLayout = true,
        bool expandDictionaries = false, IDictionary<string, Godot4Storage>? directScalars = null)
        => ReadFields(table, record, observeLayout, expandDictionaries, directScalars, null);

    internal IReadOnlyList<EngineAttribute> LinkedFields(Godot4Table table, Godot4Object record,
        IDictionary<string, Godot4Storage> directScalars)
        => ReadFields(table, record, false, false, directScalars, null,
            includeNativeProperty: Godot4LinkedFieldNames.IncludeNativeProperty);

    internal void ReadArmedDictionaryFields(Godot4Table table, Godot4Object owner,
        IDictionary<string, Godot4Storage> locations, Godot4Storage pin)
        => ReadFields(table, owner, false, true, locations, null, armedDictionaryPin: pin);

    sealed class NumericCoverage
    {
        public bool Limited { get; set; }
    }

    internal IReadOnlyList<EngineAttribute> ObservationFields(Godot4Table table, Godot4Object owner,
        IDictionary<string, Godot4Storage> locations, out bool coverageLimited, bool observeLayout = false)
    {
        var coverage = new NumericCoverage();
        var fields = ReadFields(table, owner, observeLayout, true, locations, null, coverage: coverage);
        coverageLimited = coverage.Limited;
        return fields;
    }

    internal IReadOnlyList<EngineAttribute> FieldsWithReferenceGuards(Godot4Table table, Godot4Object owner,
        Func<EngineAttribute, bool> matches, IDictionary<string, Godot4MemoryGuard> referenceCells,
        List<Godot4MemoryGuard> ownerGuards)
        => ReadFields(table, owner, false, false, null, null, matches, referenceCells, ownerGuards);

    internal IReadOnlyDictionary<string, Godot4Storage> DictionaryLocations(Godot4Table table, Godot4Object owner,
        string member, IReadOnlySet<string>? keys, string? childNumber = null)
    {
        var capture = new DictionaryCapture(member, keys, childNumber, CaptureLocations: true);
        ReadFields(table, owner, false, false, null, capture);
        return capture.Locations;
    }

    internal IReadOnlyList<EngineAttribute>? DictionaryNumbers(Godot4Table table, Godot4Object owner,
        string member, string? childNumber = null)
    {
        var capture = new DictionaryCapture(member, null, childNumber);
        ReadFields(table, owner, false, false, null, capture);
        return capture.Numbers;
    }

    IReadOnlyList<EngineAttribute> ReadFields(Godot4Table table, Godot4Object record, bool observeLayout,
        bool expandDictionaries, IDictionary<string, Godot4Storage>? directScalars, DictionaryCapture? capture,
        Func<EngineAttribute, bool>? matchesReference = null, IDictionary<string, Godot4MemoryGuard>? referenceCells = null,
        List<Godot4MemoryGuard>? referenceOwnerGuards = null, NumericCoverage? coverage = null,
        Godot4Storage? armedDictionaryPin = null, Func<string, string, bool>? includeNativeProperty = null)
    {
        if (!Live(table, record.Id, record.Address)) return [];
        if(record.InstanceOffset==-1 && native!=null)
        {
            string? className=native.ClassName(r,module,record.Address,Name);
            if(record.ScriptPath!=$"native://{className}" || className==null)return [];
            Dictionary<string, Godot4Storage>? locations = directScalars != null ? new(StringComparer.Ordinal) : null;
            Dictionary<string, (Godot4MemoryGuard Cell, IReadOnlyList<Godot4MemoryGuard> Metadata)>? references =
                matchesReference != null ? new(StringComparer.Ordinal) : null;
            void CaptureReference(EngineAttribute field, Godot4MemoryGuard cell, IReadOnlyList<Godot4MemoryGuard> metadata)
            {
                if (matchesReference!(field)) references!.Add(field.Name, (cell, metadata));
            }
            var fields=native.Fields(r,module,className,record.Address,Name,(id,obj)=>Live(table,id,obj),table,locations,
                references != null ? CaptureReference : null, includeNativeProperty);
            if (!Live(table,record.Id,record.Address) || native.ClassName(r,module,record.Address,Name)!=className) return [];
            if (coverage != null && fields.Any(field => field.Type is "NativeVariant(27)" or "NativeVariant(28)"))
                coverage.Limited = true;
            if (locations != null)
                foreach (var field in fields)
                    if (locations.TryGetValue(field.Name, out var storage)) directScalars!.Add(field.Name, storage);
            if (references != null)
                foreach (var field in fields)
                    if (references.TryGetValue(field.Name, out var reference))
                    {
                        referenceCells!.Add(field.Name, reference.Cell);
                        referenceOwnerGuards!.AddRange(reference.Metadata);
                    }
            return fields;
        }
        var p = r.Raw(record.Address + (ulong)record.InstanceOffset, 8); if (p == null || !Pointer(U64(p))) return [];
        ulong instance = U64(p); var h = r.Raw(instance, 96);
        if (h == null || !InModule(U64(h)) || U64(h, 8) != record.Id || U64(h, 16) != record.Address || !Live(table, record.ScriptId, U64(h, 24))) return [];
        var results = new List<(int Stride, ulong Members, int MemberOffset, byte[] Values, EngineAttribute[] Fields)>();
        // Official release and DEBUG_ENABLED layouts across Godot 4.3/4.4: Vector::write / CowData.
        foreach (int memberOffset in CandidateInstanceMemberOffsets)
        {
            ulong members = U64(h, memberOffset); if (!Pointer(members)) continue;
            var size = r.Raw(members - 8, 8); if (size == null || U64(size) is 0 or > 256) continue;
            int n = (int)U64(size); var names = MemberMap(table, U64(h, 24), n); if (names == null) continue;
            foreach (int stride in new[] { 24, 40 })
            {
                var values = r.Raw(members, n * stride); if (values == null) continue;
                var fields = new List<EngineAttribute>();
                for (int i = 0; i < n; i++)
                {
                    uint actual = U32(values, i * stride);
                    if (names[i].Type is {} expected && actual != expected && !(expected == 24 && actual == 0)) break;
                    var field = Value(table, names[i].Name, values, i * stride); if (field == null) break; fields.Add(field);
                }
                if (fields.Count == n) results.Add((stride, members, memberOffset, values, fields.ToArray()));
            }
            var afterSize = r.Raw(members - 8, 8); var after = r.Raw(instance, 32);
            var afterMembers = r.Raw(instance + (ulong)memberOffset, 8);
            if (after == null || !after.AsSpan().SequenceEqual(h.AsSpan(0,32)) || afterMembers == null || U64(afterMembers) != members
                || afterSize == null || !afterSize.SequenceEqual(size)) return [];
        }
        if (!Live(table, record.Id, record.Address) || !Live(table, record.ScriptId, U64(h, 24))) return [];
        var strides = results.Select(a => a.Stride).Distinct().ToArray();
        if (observeLayout && strides.Length == 1) layout?.Observe(record.ScriptId, strides[0]);
        if (layout?.Stride is {} confirmed) results = results.Where(a => a.Stride == confirmed).ToList();
        // All valid interpretations must agree. A one-field vector need not guess a stride.
        if (results.Count == 0 || results.Any(a => !a.Fields.SequenceEqual(results[0].Fields))) return [];
        var result = results[0];
        bool captureDictionary = capture != null && results.Count == 1 && layout?.Stride == result.Stride;
        bool hasDictionaries = result.Fields.Any(f => f.Type == "Dictionary");
        bool expand = (expandDictionaries || captureDictionary) && results.Count == 1 && hasDictionaries;
        if (coverage != null && (hasDictionaries && !expand || result.Fields.Any(field => field.Type == "Array")))
            coverage.Limited = true;
        // An unambiguous cell is enough even when its stride is unknown (e.g.
        // the first slot). Never infer an address from agreement on values alone.
        bool resolveStorage = directScalars != null;
        Dictionary<string, Godot4Storage>? dictionaryScalars = resolveStorage && expand ? new(StringComparer.Ordinal) : null;
        if (!expand && !resolveStorage && matchesReference == null) return result.Fields;
        var expanded = expand ? ExpandDictionaries(table, result.Fields, result.Members, result.Values, result.Stride,
            captureDictionary ? capture : null, dictionaryScalars, coverage, armedDictionaryPin) : result.Fields;
        // Container addresses came from this instance's member vector. Recheck its
        // link and ownership after the additional reads before exposing any child.
        var instanceAgain = r.Raw(record.Address + (ulong)record.InstanceOffset, 8);
        var ownerAgain = r.Raw(instance, 32);
        var vectorAgain = r.Raw(instance + (ulong)result.MemberOffset, 8);
        var countAgain = r.Raw(result.Members - 8, 8);
        bool current = instanceAgain != null && U64(instanceAgain) == instance
            && ownerAgain != null && ownerAgain.AsSpan().SequenceEqual(h.AsSpan(0, 32))
            && vectorAgain != null && U64(vectorAgain) == result.Members
            && countAgain != null && U64(countAgain) == (ulong)result.Fields.Length
            && Live(table, record.Id, record.Address) && Live(table, record.ScriptId, U64(h, 24));
        if (!current)
        {
            capture?.Locations.Clear();
            if (capture != null) capture.Numbers = null;
            return [];
        }
        if (captureDictionary && capture!.Locations.Count > 0)
        {
            var instanceGuard = new Godot4MemoryGuard(record.Address + (ulong)record.InstanceOffset, instanceAgain!);
            var vectorGuard = new Godot4MemoryGuard(instance + (ulong)result.MemberOffset, vectorAgain!);
            foreach (var (key, storage) in capture!.Locations.ToArray())
                capture.Locations[key] = storage with {ContextGuards = [..storage.ContextGuards!, instanceGuard, vectorGuard]};
        }
        if (resolveStorage || matchesReference != null)
        {
            Godot4MemoryGuard[] ownerGuards = [
                new(record.Address + (ulong)record.InstanceOffset, instanceAgain!),
                new(instance, ownerAgain!),
                new(instance + (ulong)result.MemberOffset, vectorAgain!),
                new(result.Members - 8, countAgain!)
            ];
            for (int i = 0; i < result.Fields.Length; i++)
            {
                var field = result.Fields[i];
                int offset = i * result.Stride;
                uint tag = U32(result.Values, offset);
                bool scalar = resolveStorage && tag is (1 or 2 or 3);
                bool reference = tag is (0 or 24) && matchesReference?.Invoke(field) == true;
                if ((!scalar && !reference) || results.Any(candidate => candidate.Members != result.Members
                    || i * candidate.Stride != offset)) continue;
                ulong address = result.Members + (ulong)offset;
                if (reference)
                    referenceCells!.Add(field.Name, new(address, result.Values.AsSpan(offset, tag == 24 ? 24 : sizeof(uint)).ToArray()));
                if (scalar)
                    directScalars!.Add(field.Name, new(address + 8, result.Values.AsSpan(offset + 8, tag == 1 ? 1 : 8).ToArray(),
                        field, address, result.Values.AsSpan(offset, 8).ToArray(), ContextGuards: ownerGuards));
            }
            referenceOwnerGuards?.AddRange(ownerGuards);
            if (dictionaryScalars != null)
                foreach (var field in expanded)
                    if (dictionaryScalars.TryGetValue(field.Name, out var storage))
                        directScalars!.Add(field.Name, storage with {ContextGuards = [..storage.ContextGuards!, ..ownerGuards]});
        }
        return expanded;
    }
    public Godot4Object? ById(Godot4Table table,ulong id)
    {
        uint slot=(uint)(id&0xffffff);if(slot>=table.Maximum)return null;
        var b=r.Raw(table.Slots+slot*16UL,16);return b==null?null:Inspect(table,id,U64(b,8));
    }
    public Godot4Object? ByAddress(Godot4Table table,ulong address)
    {
        if(!Pointer(address))return null;var id=r.Raw(address+(ulong)table.IdOffset,8);return id==null?null:Inspect(table,U64(id),address);
    }
    internal Godot4ParentLayout? ReadParentLayout()
        => native != null && native.TryGetParentOffset(r, module, Name, out int offset, out var guards)
            ? new(offset, guards) : null;

    internal bool ParentLayoutIsCurrent(Godot4ParentLayout layout)
    {
        var fresh = ReadParentLayout();
        if (fresh == null || fresh.Offset != layout.Offset || fresh.Guards.Length != layout.Guards.Length)
            return false;
        for (int index = 0; index < layout.Guards.Length; index++)
        {
            var expected = layout.Guards[index];
            var actual = fresh.Guards[index];
            if (expected.Address != actual.Address || !expected.Bytes.AsSpan().SequenceEqual(actual.Bytes)) return false;
        }
        return true;
    }

    // A quick read only screens a candidate. Callers still resolve the
    // object's live slot, native Node class and parent under the usual guards.
    internal bool MatchesParentAddress(ulong childAddress, int parentOffset, ulong actorAddress)
        => Pointer(actorAddress) && ReadParentAddress(childAddress, parentOffset) == actorAddress;

    internal ulong ReadParentAddress(ulong childAddress, int parentOffset)
        => parentOffset is >= 128 and <= 8192 && (parentOffset & 7) == 0 && Pointer(childAddress)
            && r.RawInto(childAddress + (ulong)parentOffset, liveGuard, 8) ? U64(liveGuard) : 0;

    internal bool GuardsStillMatch(IEnumerable<Godot4MemoryGuard> guards)
        => guards.All(guard => r.Raw(guard.Address, guard.Bytes.Length) is { } current
            && current.AsSpan().SequenceEqual(guard.Bytes));

    internal bool IsPropertyObject(Godot4Table table, Godot4Object item)
        => native != null && Live(table, item.Id, item.Address)
            && native.ClassName(r, module, item.Address, Name) is { } nativeClass
            && native.IsA(nativeClass, "RefCounted");

    public Godot4Object? Parent(Godot4Table table,Godot4Object record)
        => native==null || !Live(table,record.Id,record.Address)?null:ByAddress(table,native.Parent(r,module,record.Address,Name));
    internal Godot4Object? Parent(Godot4Table table,Godot4Object record,out IReadOnlyList<Godot4MemoryGuard> guards)
    {
        guards=[];
        if(native==null || !Live(table,record.Id,record.Address))return null;
        var vtable=r.Raw(record.Address,8);
        string? nodeClass=native.ClassName(r,module,record.Address,Name);
        if(vtable==null || nodeClass==null || !native.IsNode(nodeClass))return null;
        ulong pointer=native.Parent(r,module,record.Address,Name,out var parentGuards);
        if(parentGuards.Length==0 || r.Raw(record.Address,8) is not { } finalVtable || !finalVtable.SequenceEqual(vtable))
            return null;
        guards=[new(record.Address,vtable),..parentGuards];
        return ByAddress(table,pointer);
    }
    public Godot4Object? RefProperty(Godot4Table table,Godot4Object record,string method)
    {
        if(native==null || record.InstanceOffset!=-1 || !Live(table,record.Id,record.Address))return null;
        string cls=record.ScriptPath[9..];return ByAddress(table,native.RefProperty(r,module,cls,record.Address,method,Name));
    }
    internal Godot4Object? RefProperty(Godot4Table table,Godot4Object record,string method,
        out IReadOnlyList<Godot4MemoryGuard> guards)
    {
        guards=[];
        if(native==null || record.InstanceOffset!=-1 || !record.ScriptPath.StartsWith("native://",StringComparison.Ordinal)
            || !Live(table,record.Id,record.Address))return null;
        string cls=record.ScriptPath[9..];
        var vtable=r.Raw(record.Address,8);
        if(vtable==null || native.ClassName(r,module,record.Address,Name)!=cls)return null;
        ulong address=native.RefProperty(r,module,cls,record.Address,method,Name,out var reference);
        var wrapper=ByAddress(table,address);
        if(wrapper==null || reference.Length==0 || r.Raw(record.Address,8) is not { } finalVtable
            || !finalVtable.SequenceEqual(vtable))return null;
        var live=new List<Godot4MemoryGuard> { new(record.Address,vtable) };
        live.AddRange(reference);
        if(!CaptureLiveGuards(table,wrapper,live))return null;
        guards=live;
        return wrapper;
    }
    // Polling can reuse a previously decoded numeric layout after re-reading
    // the metadata and this object's bytes. Explicit writes and lock pulses
    // still resolve the complete linked route and original wrapper contract.
    internal Godot4Storage? RefreshProjectedWrapper(Godot4Table table, Godot4Object wrapper, Godot4Storage saved)
    {
        if (saved.ContextGuards is not { Count: > 0 } metadata || !GuardsStillMatch(metadata)
            || !Live(table, wrapper.Id, wrapper.Address)
            || r.Raw(saved.Address, saved.PairedValue ? 8 : 4) is not { } bytes
            || !GuardsStillMatch(metadata) || !Live(table, wrapper.Id, wrapper.Address))
            return null;

        uint type = saved.Field.Type == "Float32" ? 3u : 2u;
        var raw = Godot4NativeCatalog.Storage(saved.Address, bytes[..4], saved.Field.Name, type);
        if (raw == null || raw.Field.Type != saved.Field.Type) return null;
        if (!saved.PairedValue) return saved with { Bytes = bytes, Field = raw.Field };
        var total = Godot4NativeCatalog.Storage(saved.Address + 4, bytes[4..], "CachedValue", type);
        return total == null ? null : saved with
        {
            Bytes = bytes,
            Field = raw.Field with { ObservedTotalValue = total.Field.Value }
        };
    }

    public Godot4Storage? ModifiedPair(Godot4Table table,Godot4Object record) => ModifiedPair(table,record,false);

    internal Godot4Storage? ModifiedPair(Godot4Table table,Godot4Object record,bool captureGuards)
    {
        if(native==null || record.ScriptPath is not("native://ModifiedFloatValue" or "native://ModifiedIntValue")
            || !Live(table,record.Id,record.Address))return null;
        var baseline=native.NumericMethod(r,module,record.ScriptPath[9..],record.Address,"BaseValue",Name,captureGuards);
        var cache=CachedCandidate(table,record,captureGuards);
        if(baseline==null || cache==null || baseline.Bytes.Length!=4 || cache.Bytes.Length!=4
            || baseline.Field.Type!=cache.Field.Type || cache.Address!=baseline.Address+4)return null;
        var pair=r.Raw(baseline.Address,8);
        if(pair==null || !pair.AsSpan(0,4).SequenceEqual(baseline.Bytes) || !pair.AsSpan(4,4).SequenceEqual(cache.Bytes)
            || !Live(table,record.Id,record.Address))return null;
        return baseline with {Bytes=pair,PairedValue=true,Field=baseline.Field with {Name="BaseAndTotal",ObservedTotalValue=cache.Field.Value},
            ContextGuards=captureGuards ? [..baseline.ContextGuards ?? [],..cache.ContextGuards ?? []] : baseline.ContextGuards};
    }
    internal Godot4Storage? NativeEngineTimeScale(Godot4Table table, Godot4Object engine,
        out IReadOnlyList<Godot4MemoryGuard> guards)
    {
        guards = [];
        if (native == null || engine.InstanceOffset != -1 || engine.ScriptPath != "native://Engine"
            || !Live(table, engine.Id, engine.Address))
            return null;
        var vtable = r.Raw(engine.Address, 8);
        if (vtable == null || native.ClassName(r, module, engine.Address, Name) != "Engine")
            return null;
        var storage = native.PropertyLocation(r, module, "Engine", engine.Address, "time_scale", Name, captureGuards: true)
            ?? native.NumericMethod(r, module, "Engine", engine.Address, "get_time_scale", Name, captureGuards: true);
        if (storage == null || storage.Field.Type is not ("Float32" or "Float64")
            || storage.ContextGuards is not { Count: > 0 } methodGuards
            || !double.TryParse(storage.Field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || !double.IsFinite(value) || value is < 0.0001 or > 100000.0)
            return null;
        var live = new List<Godot4MemoryGuard> { new(engine.Address, vtable) };
        live.AddRange(methodGuards);
        if (!CaptureLiveGuards(table, engine, live)
            || r.Raw(engine.Address, 8) is not { } finalVtable || !finalVtable.SequenceEqual(vtable))
            return null;
        guards = live;
        var field = storage.Field with
        {
            Name = "engine.TimeScale",
            Label = "全局游戏倍速",
            Group = "核心状态",
            EditScope = "全局世界",
            EditUnit = "x",
            Meaning = new("M-TIME-SCALE", "current_state", "current_object", ["attributes"], "adapter_contract"),
            EvidenceRank = 24,
            CanTrialWrite = true,
            CanLock = true,
            LiveLockTarget = true,
            ShowInQuickPanel = true,
            Note = "已核对 Godot Engine.time_scale 原生浮点存储（0.001x–10000x）· 可应用与锁定"
        };
        return storage with { Field = field, ContextGuards = live };
    }

    public Godot4Storage? CachedCandidate(Godot4Table table,Godot4Object record) => CachedCandidate(table,record,false);

    internal Godot4Storage? CachedCandidate(Godot4Table table,Godot4Object record,bool captureGuards)
    {
        if(native==null || record.InstanceOffset!=-1 || !Live(table,record.Id,record.Address))return null;
        var value=native.CachedCandidate(r,module,record.ScriptPath[9..],record.Address,Name,captureGuards);
        return Live(table,record.Id,record.Address)?value:null;
    }
    public Godot4Storage? Location(Godot4Table table,Godot4Object record,string field,bool reportNativeValueRace=false)
    {
        var fields=Fields(table,record);var actual=fields.SingleOrDefault(f=>f.Name==field);
        if(actual==null || actual.Type is not("Int32" or "Int64" or "Float32" or "Float64"))return null;
        if(record.InstanceOffset==-1 && native!=null)
        {
            string cls=record.ScriptPath[9..];var location=field.StartsWith("method:",StringComparison.Ordinal)
                ? native.NumericMethod(r,module,cls,record.Address,field[7..],Name)
                : native.PropertyLocation(r,module,cls,record.Address,field,Name);
            if(location==null || location.Field.Type!=actual.Type || !Live(table,record.Id,record.Address))return null;
            if(location.Field.Value!=actual.Value)
            {
                if(reportNativeValueRace)throw new Godot4ValueRaceException();
                return null;
            }
            return location with {Field=actual};
        }
        ulong instanceLinkAddr = record.Address + (ulong)record.InstanceOffset;
        var p = r.Raw(instanceLinkAddr, 8);
        if (p == null || !Pointer(U64(p))) return null;
        ulong instance = U64(p);
        var h = r.Raw(instance, 96);
        if (h == null || !InModule(U64(h)) || U64(h, 8) != record.Id || U64(h, 16) != record.Address || !Live(table, record.ScriptId, U64(h, 24)))
            return null;
        var found = new List<Godot4Storage>();
        foreach (int memberOffset in CandidateInstanceMemberOffsets)
        {
            ulong members = U64(h, memberOffset);
            var size = Pointer(members) ? r.Raw(members - 8, 8) : null;
            if (size == null || U64(size) is 0 or > 256) continue;
            var names = MemberMap(table, U64(h, 24), (int)U64(size));
            if (names == null) continue;
            Godot4MemoryGuard[] ownerGuards =
            [
                new(instanceLinkAddr, p),
                new(instance, h.AsSpan(0, 32).ToArray()),
                new(instance + (ulong)memberOffset, h.AsSpan(memberOffset, 8).ToArray()),
                new(members - 8, size)
            ];
            foreach (int stride in layout?.Stride is { } known ? new[] { known } : new[] { 24, 40 })
            {
                var index = names.SingleOrDefault(x => x.Value.Name == field);
                if (index.Value == null) continue;
                ulong address = members + (ulong)(stride * index.Key);
                var b = r.Raw(address, 24);
                if (b == null) continue;
                var candidate = Value(table, field, b, 0);
                if (candidate?.Value != actual.Value || candidate.Type != actual.Type) continue;
                var loc = Godot4NativeCatalog.Storage(address + 8, b.AsSpan(8, 8).ToArray(), field, U32(b));
                if (loc != null) found.Add(loc with { Field = actual, GuardAddress = address, GuardBytes = b.AsSpan(0, 8).ToArray(), ContextGuards = ownerGuards });
            }
        }
        var unique = found.GroupBy(x => x.Address).ToArray();
        return unique.Length == 1 && Live(table, record.Id, record.Address) ? unique[0].First() : null;
    }
}
