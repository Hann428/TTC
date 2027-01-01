// SPDX-License-Identifier: GPL-3.0-or-later
// Godot 4.3 ClassDB/MethodBind layouts; RTTI research informed by Zolt bc0f93c.
// External reads only: no calls, injection, instruction execution or writes.
using System.Globalization;
using System.Text;
using CheatL.Core;
using static CheatL.GodotProbe.BoundedReader;
namespace CheatL.GodotProbe;

// Allows a fresh read-only discovery, never replay of a write or lock request.
public sealed class Godot4MetadataException(string message) : IOException(message);

public sealed partial class Godot4NativeCatalog
{
    sealed record ClassEntry(string Name, string Parent, ulong Node, ulong NameData);
    readonly Dictionary<string, ClassEntry> classes = new(StringComparer.Ordinal);
    ulong mapAddress, mapHead, mapTail;
    uint mapCount;
    bool attempted;
    public string Status { get; private set; } = "原生类别尚未核对";
    public int ClassCount => classes.Count;
    internal bool DiscoveryPending => !attempted;
    internal bool IsNode(string className) => IsA(className, "Node");

    internal bool IsA(string className, string baseClass)
    {
        for (int depth = 0; depth < 16 && classes.TryGetValue(className, out var entry); depth++)
        {
            if (entry.Name == baseClass) return true;
            className = entry.Parent;
        }
        return false;
    }
    static bool InModule(ModuleInfo m, ulong p, int length = 1) => p >= m.Address && length > 0 && m.Length >= length && p - m.Address <= (ulong)m.Length - (ulong)length;
    static bool Identifier(string? s) => s is { Length: > 0 and <= 128 } && s.All(c => char.IsLetterOrDigit(c) || c == '_');
    static bool ClassMap(byte[] b, int o) => U32(b,o+44) is >= 16 and <= 4096 && U32(b,o+40) is >= 3 and <= 28
        && Pointer(U64(b,o+8)) && Pointer(U64(b,o+16)) && Pointer(U64(b,o+24)) && Pointer(U64(b,o+32));
    public void Discover(BoundedReader r, ModuleInfo module, IReadOnlyList<Section> sections, Func<ulong,string?> name)
    {
        if (attempted) return;
        var candidates = new List<(ulong Address, ulong Head, ulong Tail, uint Count, Dictionary<string,ClassEntry> Classes)>();
        long scanned = 0;
        foreach (var section in sections.Where(s => (s.Flags & 0x80000000) != 0 && (s.Flags & 0x20000000) == 0))
        {
            if ((scanned += section.Size) > 16 * 1048576) break;
            for (uint start = 0; start < section.Size; start += 65536)
            {
                var block = r.Raw(section.Address+start,(int)Math.Min(65536UL+48,section.Size-start));
                if (block == null) continue;
                for (int o=0;o+48<=block.Length && o<65536;o+=8)
                {
                    if (!ClassMap(block,o)) continue;
                    uint count=U32(block,o+44);ulong head=U64(block,o+24),tail=U64(block,o+32),node=head,previous=0;
                    var found=new Dictionary<string,ClassEntry>(StringComparer.Ordinal);var seen=new HashSet<ulong>();
                    for (int i=0;i<count && Pointer(node) && seen.Add(node);i++)
                    {
                        // Supported official 4.3 release ClassInfo: name +384,
                        // inherits +376. Cross-check key equality for every class.
                        var e=r.Raw(node,440);if(e==null || U64(e,8)!=previous || U32(e,24)>4 || U64(e,16)!=U64(e,408)) break;
                        string? n=name(U64(e,16)),parent=U64(e,400)==0?"":name(U64(e,400));
                        if(!Identifier(n) || parent==null || (parent.Length>0 && !Identifier(parent)) || !found.TryAdd(n!,new(n!,parent,node,U64(e,16)))) break;
                        previous=node;node=U64(e);
                    }
                    if(node!=0 || previous!=tail || found.Count!=count) continue;
                    bool inheritance=true;
                    foreach(var c in found.Values)
                    {
                        var b=r.Raw(c.Node+24,16);if(b==null){inheritance=false;break;}
                        ulong p=U64(b,8);
                        if(c.Parent.Length==0 ? p!=0 : !found.TryGetValue(c.Parent,out var parent) || p!=parent.Node+24) {inheritance=false;break;}
                    }
                    if(inheritance && found.Values.Count(c=>c.Parent.Length==0)==1)
                        candidates.Add((section.Address+start+(ulong)o,head,tail,count,found));
                }
            }
        }
        attempted = true;
        if(candidates.Count!=1) {Status=candidates.Count==0?"ClassDB布局未通过校验，原生属性未支持":"ClassDB候选有歧义，停止原生解析";return;}
        var selected=candidates[0];mapAddress=selected.Address;mapHead=selected.Head;mapTail=selected.Tail;mapCount=selected.Count;
        foreach(var pair in selected.Classes) classes.Add(pair.Key,pair.Value);
        Status=$"ClassDB {classes.Count}类已核对（4.3 release / MSVC RTTI）";
    }
    public bool Current(BoundedReader r) => Current(r, null);

    internal bool Current(BoundedReader r, Func<ulong, string?>? name)
    {
        if(classes.Count==0)return false;
        var map=r.Raw(mapAddress,48);
        if(map==null)throw new Godot4MetadataException("ClassDB元数据暂不可读，需重新发现；未沿用旧原生元数据");
        if(ClassMap(map,0) && U64(map,24)==mapHead && U64(map,32)==mapTail && U32(map,44)==mapCount)
            return true;
        if(name!=null && TryAbsorbAppendedClasses(r,map,name))
            return true;
        throw new Godot4MetadataException("ClassDB结构校验不一致，需重新发现；未沿用旧原生元数据");
    }

    internal void RefreshIfAppended(BoundedReader r, Func<ulong, string?> name)
    {
        if (classes.Count == 0) return;
        Current(r, name);
    }

    bool TryAbsorbAppendedClasses(BoundedReader r, byte[] map, Func<ulong, string?> name)
    {
        if (!ClassMap(map, 0) || U64(map, 24) != mapHead) return false;
        uint newCount = U32(map, 44);
        ulong newTail = U64(map, 32);
        if (newCount <= mapCount || newCount > 4096 || newTail == mapTail || !Pointer(newTail)) return false;
        uint expectedAdded = newCount - mapCount;
        if (expectedAdded > 128) return false;

        var oldTailBytes = r.Raw(mapTail, 440);
        if (oldTailBytes == null || U32(oldTailBytes, 24) > 4 || U64(oldTailBytes, 16) != U64(oldTailBytes, 408))
            return false;
        string? oldTailName = name(U64(oldTailBytes, 16));
        if (oldTailName == null || !classes.TryGetValue(oldTailName, out var existingTail) || existingTail.Node != mapTail)
            return false;

        var added = new Dictionary<string, ClassEntry>(StringComparer.Ordinal);
        var seen = new HashSet<ulong> { mapTail };
        ulong node = U64(oldTailBytes);
        ulong previous = mapTail;
        for (uint i = 0; i < expectedAdded && Pointer(node) && seen.Add(node); i++)
        {
            var e = r.Raw(node, 440);
            if (e == null || U64(e, 8) != previous || U32(e, 24) > 4 || U64(e, 16) != U64(e, 408)) return false;
            string? n = name(U64(e, 16)), parent = U64(e, 400) == 0 ? "" : name(U64(e, 400));
            if (!Identifier(n) || parent == null || (parent.Length > 0 && !Identifier(parent))
                || classes.ContainsKey(n!) || !added.TryAdd(n!, new(n!, parent, node, U64(e, 16)))) return false;
            previous = node;
            node = U64(e);
        }
        if (node != 0 || previous != newTail || added.Count != expectedAdded) return false;

        foreach (var c in added.Values)
        {
            var b = r.Raw(c.Node + 24, 16);
            if (b == null) return false;
            ulong p = U64(b, 8);
            if (c.Parent.Length == 0) return false;
            ClassEntry? parentEntry = classes.GetValueOrDefault(c.Parent) ?? added.GetValueOrDefault(c.Parent);
            if (parentEntry == null || p != parentEntry.Node + 24) return false;
        }

        var afterMap = r.Raw(mapAddress, 48);
        if (afterMap == null || !ClassMap(afterMap, 0) || U64(afterMap, 24) != mapHead
            || U64(afterMap, 32) != newTail || U32(afterMap, 44) != newCount) return false;

        foreach (var pair in added) classes.Add(pair.Key, pair.Value);
        mapTail = newTail;
        mapCount = newCount;
        Status = $"ClassDB {classes.Count}类已核对（4.3 release / MSVC RTTI）";
        return true;
    }

    public string? ClassName(BoundedReader r,ModuleInfo module,ulong address) => ClassName(r, module, address, null);

    internal string? ClassName(BoundedReader r,ModuleInfo module,ulong address,Func<ulong,string?>? name)
    {
        if(!Current(r, name))return null;
        var h=r.Raw(address,8);if(h==null)return null;
        ulong vt=U64(h);if(!InModule(module,vt-8,16))return null;
        var v=r.Raw(vt-8,16);if(v==null || !InModule(module,U64(v),24) || !InModule(module,U64(v,8)))return null;
        var col=r.Raw(U64(v),24);if(col==null || U32(col)!=1 || U32(col,4)!=0 || U32(col,8)!=0 || module.Address+U32(col,20)!=U64(v))return null;
        ulong type=module.Address+U32(col,12),hierarchy=module.Address+U32(col,16);
        if(!InModule(module,type,144) || !InModule(module,hierarchy,16))return null;
        var t=r.Raw(type+16,128);if(t==null)return null;int end=Array.IndexOf(t,(byte)0);
        if(end<7)return null;
        string decorated=Encoding.ASCII.GetString(t,0,end);
        // Only unqualified global classes: don't collapse different namespaces.
        if(!decorated.StartsWith(".?AV",StringComparison.Ordinal) || !decorated.EndsWith("@@",StringComparison.Ordinal))return null;
        string n=decorated[4..^2];return Identifier(n) && classes.ContainsKey(n)?n:null;
    }
    public IReadOnlyList<EngineAttribute> Fields(BoundedReader r,ModuleInfo module,string className,ulong obj,
        Func<ulong,string?> name,Func<ulong,ulong,bool> live,Godot4Table table,IDictionary<string,Godot4Storage>? locations=null)
        => Fields(r, module, className, obj, name, live, table, locations, null);

    internal IReadOnlyList<EngineAttribute> Fields(BoundedReader r, ModuleInfo module, string className, ulong obj,
        Func<ulong, string?> name, Func<ulong, ulong, bool> live, Godot4Table table, IDictionary<string, Godot4Storage>? locations,
        Action<EngineAttribute, Godot4MemoryGuard, IReadOnlyList<Godot4MemoryGuard>>? captureReference,
        Func<string, string, bool>? includeProperty = null)
    {
        if(!Current(r, name) || !classes.TryGetValue(className,out var entry))return [];
        var fields=new List<EngineAttribute>();var names=new HashSet<string>(StringComparer.Ordinal);var seen=new HashSet<string>();
        while(seen.Count<16 && seen.Add(entry.Name))
        {
            var info=r.Raw(entry.Node,440);
            if(info==null || U64(info,16)!=entry.NameData || U64(info,408)!=entry.NameData) return [];
            // ClassInfo.property_setget at +328, its HashMap starts +24 in node.
            int map=352;uint count=U32(info,map+44);ulong node=U64(info,map+24),tail=U64(info,map+32),previous=0;
            if(count>256)return [];
            var bindings=new List<(string Name,string Getter,uint Type,int Index,ulong Method)>();var nodes=new HashSet<ulong>();
            for(int i=0;i<count && Pointer(node) && nodes.Add(node);i++)
            {
                var b=r.Raw(node,72);if(b==null || U64(b,8)!=previous)return [];
                string? property=name(U64(b,16)),getter=U64(b,40)==0?"":name(U64(b,40));uint kind=U32(b,64);
                if(string.IsNullOrEmpty(property) || getter==null || kind>=39)return [];
                bindings.Add((property,getter,kind,unchecked((int)U32(b,24)),U64(b,56)));
                previous=node;node=U64(b);
            }
            if(bindings.Count!=count || node!=0 || (count>0 && previous!=tail))return [];
            foreach(var p in bindings)
            {
                if(!names.Add(p.Name))continue;
                if (includeProperty != null && !includeProperty(entry.Name, p.Name)) continue;
                EngineAttribute? value=p.Index==-1 ? ReadLeaf(r,module,obj,entry,p.Name,p.Getter,p.Type,p.Method,name,live,table,locations,captureReference):null;
                fields.Add(value ?? new(p.Name,"getter未执行；当前无法安全直接读取",$"NativeVariant({p.Type})","待判断",
                    $"ClassDB {entry.Name} 属性声明 · getter={p.Getter} · 无法直接定位存储"));
                if(fields.Count>=256)break;
            }
            var afterInfo=r.Raw(entry.Node,440);
            if(afterInfo==null || U64(afterInfo,16)!=entry.NameData || U64(afterInfo,408)!=entry.NameData
                || !info.AsSpan(map,48).SequenceEqual(afterInfo.AsSpan(map,48)))return [];
            if(fields.Count>=256)return fields;
            if(entry.Parent.Length==0)break;
            if(!classes.TryGetValue(entry.Parent,out entry!))return [];
        }
        if (includeProperty != null) return fields;
        // Bound zero-argument numeric leaf methods can exist without properties.
        // They are external samples, never calls; expose the distinction explicitly.
        foreach(var method in Methods(r,className,name).Where(m=>m.Args==0 && m.Type is 2 or 3))
        {
            if(fields.Count>=256)break;
            var property="method:"+method.Name;
            if(!names.Add(property))continue;
            var value=ReadLeaf(r,module,obj,classes[className],property,method.Name,method.Type,method.Address,name,live,table,locations);
            if(value!=null)fields.Add(value);
        }
        return fields;
    }
    EngineAttribute? ReadLeaf(BoundedReader r,ModuleInfo module,ulong obj,ClassEntry owner,string property,string getter,uint type,ulong method,
        Func<ulong,string?> name,Func<ulong,ulong,bool> live,Godot4Table table,IDictionary<string,Godot4Storage>? locations,
        Action<EngineAttribute, Godot4MemoryGuard, IReadOnlyList<Godot4MemoryGuard>>? captureReference = null)
    {
        if(!Pointer(method) || getter.Length==0 || type is not (1 or 2 or 3 or 24))return null;
        var b=r.Raw(method,80);if(b==null || !InModule(module,U64(b)) || name(U64(b,16))!=getter || name(U64(b,24))!=owner.Name
            || U32(b,48)!=0 || U32(b,52)!=0 || b[56]!=0 || b[58]!=1 || b[57]>1 || b[59]>1 || (type==24 && b[59]!=1))return null;
        var rt=r.Raw(U64(b,64),4);ulong fn=U64(b,72);
        if(rt==null || U32(rt)!=type || !InModule(module,fn,16))return null;
        var code=r.Raw(fn,16);if(code==null)return null;
        var access=DecodeLeaf(code,type);if(access==null)return null;
        ulong address = obj + (ulong)access.Value.Offset;
        var data=r.Raw(address,access.Value.Size);var after=r.Raw(method,80);var afterCode=r.Raw(fn,16);
        if(data==null || after==null || !b.SequenceEqual(after) || afterCode==null || !code.SequenceEqual(afterCode))return null;
        string value,kind,reference="";
        switch(type)
        {
            case 1:if(data[0]>1)return null;kind="Bool";value=data[0]==0?"false":"true";break;
            case 2:kind=access.Value.Size==4?"Int32":"Int64";value=(access.Value.Size==4?BitConverter.ToInt32(data):BitConverter.ToInt64(data)).ToString(CultureInfo.InvariantCulture);break;
            case 3:double d=access.Value.Size==4?BitConverter.ToSingle(data):BitConverter.ToDouble(data);if(!double.IsFinite(d))return null;
                kind=access.Value.Size==4?"Float32":"Float64";value=d.ToString("G17",CultureInfo.InvariantCulture);break;
            default:
                kind="Object";ulong target=U64(data);value="空对象";
                if(target!=0)
                {
                    var id=r.Raw(target+(ulong)table.IdOffset,8);if(id==null || !live(U64(id),target))return null;
                    reference=U64(id).ToString(CultureInfo.InvariantCulture);value=$"对象编号 {reference}";
                }
                break;
        }
        var field = new EngineAttribute(property,value,kind,"待判断",$"ClassDB {owner.Name} · 直接成员采样，未执行 getter",ReferenceObjectId:reference);
        Godot4MemoryGuard[] LeafGuards() => [new(method, b), new(fn, code), new(U64(b, 64), rt)];
        if (type == 24 && captureReference != null)
            captureReference(field, new(address, data), LeafGuards());
        if (type != 24 && locations != null)
            locations.Add(property, new(address, data, field, ContextGuards: LeafGuards()));
        return field;
    }
    // Accept the entire function prefix through RET, never a byte pattern found
    // inside arbitrary instructions. No branches, arithmetic, indirect calls or
    // pointer adjustments. A computed/side-effecting getter remains unsupported.
    public static (int Offset,int Size)? DecodeLeaf(byte[] code,uint type)
    {
        int prefix,size;
        if(type==1 && code.Length>=8 && code[0]==0x0f && code[1]==0xb6 && code[2]==0x81){prefix=3;size=1;}
        else if(type==2 && code.Length>=7 && code[0]==0x8b && code[1]==0x81){prefix=2;size=4;}
        else if(type is 2 or 24 && code.Length>=8 && code[0]==0x48 && code[1]==0x8b && code[2]==0x81){prefix=3;size=8;}
        else if(type==3 && code.Length>=9 && code[0] is 0xf2 or 0xf3 && code[1]==0x0f && code[2]==0x10 && code[3]==0x81){prefix=4;size=code[0]==0xf3?4:8;}
        else return null;
        int offset=BitConverter.ToInt32(code,prefix);
        return code[prefix+4]==0xc3 && offset is >= 128 and <= 8192 ? (offset,size):null;
    }
}
