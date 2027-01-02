// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;
using System.Globalization;
using static CheatL.GodotProbe.BoundedReader;
namespace CheatL.GodotProbe;

// Internal-only locations. Addresses and code never cross the UI protocol.
public sealed record Godot4MemoryGuard(ulong Address, byte[] Bytes);
internal sealed record Godot4ParentLayout(int Offset, Godot4MemoryGuard[] Guards);
public sealed record Godot4Storage(ulong Address, byte[] Bytes, EngineAttribute Field, ulong GuardAddress=0, byte[]? GuardBytes=null,
    bool PairedValue=false, IReadOnlyList<Godot4MemoryGuard>? ContextGuards=null)
{
    internal bool ValueChangedDuringRead { get; init; }
    internal ulong DictionaryMemberAddress { get; init; }
    internal byte BoolBitMask { get; init; }
    internal byte[]? CustomBoolTrueBytes { get; init; }
    internal byte[]? CustomBoolFalseBytes { get; init; }
    internal bool V8SmiTagged { get; init; }
}
public sealed partial class Godot4NativeCatalog
{
    sealed record BoundMethod(string Name,ulong Address,uint Type,uint Args);
    IReadOnlyList<BoundMethod> Methods(BoundedReader r,string cls,Func<ulong,string?> name)
    {
        if(!Current(r, name) || !classes.TryGetValue(cls,out var entry))return [];
        var h=r.Raw(entry.Node,104);if(h==null)return [];
        uint count=U32(h,100);ulong node=U64(h,80),tail=U64(h,88),previous=0;
        if(count>512)return [];
        var result=new List<BoundMethod>();var seen=new HashSet<ulong>();var names=new HashSet<string>();
        for(int i=0;i<count && Pointer(node) && seen.Add(node);i++)
        {
            var b=r.Raw(node,32);if(b==null || U64(b,8)!=previous)return [];
            string? key=name(U64(b,16));ulong ptr=U64(b,24);var mb=r.Raw(ptr,80);
            if(key==null || !names.Add(key) || mb==null || name(U64(mb,16))!=key || name(U64(mb,24))!=cls)return [];
            var type=r.Raw(U64(mb,64),4);if(type==null || U32(type)>=39)return [];
            result.Add(new(key,ptr,U32(type),U32(mb,52)));previous=node;node=U64(b);
        }
        var after=r.Raw(entry.Node,104);
        return result.Count==count && node==0 && (count==0 || previous==tail) && after!=null && h.AsSpan(56,48).SequenceEqual(after.AsSpan(56,48)) ? result:[];
    }
    byte[]? MethodCode(BoundedReader r,ModuleInfo module,string cls,string method,Func<ulong,string?> name,int length,out uint type)
        => MethodCode(r, module, cls, method, name, length, out type, false, out _);

    byte[]? MethodCode(BoundedReader r,ModuleInfo module,string cls,string method,Func<ulong,string?> name,
        int length,out uint type,bool captureGuards,out Godot4MemoryGuard[] guards)
    {
        type=0;guards=[];var m=Methods(r,cls,name).SingleOrDefault(x=>x.Name==method && x.Args==0);
        if(m==null)return null;var b=r.Raw(m.Address,80);
        if(b==null || U32(b,48)!=0 || b[56]!=0 || b[58]!=1 || b[57]>1 || b[59]>1)return null;
        ulong fn=U64(b,72);if(!InModule(module,fn,length))return null;
        var code=r.Raw(fn,length);var after=r.Raw(m.Address,80);
        if(code==null || after==null || !b.SequenceEqual(after))return null;
        if(captureGuards)
        {
            ulong typeAddress=U64(b,64);
            var typeBytes=r.Raw(typeAddress,4);
            if(typeBytes==null || U32(typeBytes)!=m.Type)return null;
            guards=[new(m.Address,b),new(fn,code),new(typeAddress,typeBytes)];
        }
        type=m.Type;return code;
    }
    public Godot4Storage? NumericMethod(BoundedReader r,ModuleInfo module,string cls,ulong obj,string method,Func<ulong,string?> name)
        => NumericMethod(r,module,cls,obj,method,name,false);

    internal Godot4Storage? NumericMethod(BoundedReader r,ModuleInfo module,string cls,ulong obj,string method,
        Func<ulong,string?> name,bool captureGuards)
    {
        var code=MethodCode(r,module,cls,method,name,16,out uint type,false,out _);
        if(code==null || type is not(2 or 3))return null;
        var access=DecodeLeaf(code,type);if(access==null)return null;
        var bytes=r.Raw(obj+(ulong)access.Value.Offset,access.Value.Size);
        var after=MethodCode(r,module,cls,method,name,16,out uint afterType,captureGuards,out var guards);
        if(bytes==null || after==null || type!=afterType || !code.SequenceEqual(after))return null;
        var storage=Storage(obj+(ulong)access.Value.Offset,bytes,"method:"+method,type);
        return captureGuards && storage!=null ? storage with { ContextGuards=guards } : storage;
    }
    public static Godot4Storage? Storage(ulong address,byte[] bytes,string field,uint type)
    {
        string kind,value;
        if(type==2 && bytes.Length is 4 or 8){kind=bytes.Length==4?"Int32":"Int64";value=(bytes.Length==4?BitConverter.ToInt32(bytes):BitConverter.ToInt64(bytes)).ToString(CultureInfo.InvariantCulture);}
        else if(type==3 && bytes.Length is 4 or 8){double d=bytes.Length==4?BitConverter.ToSingle(bytes):BitConverter.ToDouble(bytes);if(!double.IsFinite(d))return null;kind=bytes.Length==4?"Float32":"Float64";value=d.ToString("G17",CultureInfo.InvariantCulture);}
        else return null;
        return new(address,bytes,new(field,value,kind));
    }
    public Godot4Storage? PropertyLocation(BoundedReader r,ModuleInfo module,string cls,ulong obj,string property,Func<ulong,string?> name)
        => PropertyLocation(r, module, cls, obj, property, name, false);

    internal Godot4Storage? PropertyLocation(BoundedReader r,ModuleInfo module,string cls,ulong obj,string property,Func<ulong,string?> name,bool captureGuards)
    {
        if(!classes.TryGetValue(cls,out var entry))return null;
        var h=r.Raw(entry.Node,440);if(h==null)return null;
        ulong node=U64(h,376);uint n=U32(h,396);if(n>256)return null;
        // Fields validates the entire property map before this resolver is used.
        for(int i=0;i<n && Pointer(node);i++)
        {
            var b=r.Raw(node,72);if(b==null)return null;
            if(name(U64(b,16))==property && unchecked((int)U32(b,24))==-1)
            {
                string? getter=name(U64(b,40));return getter==null?null:NumericMethod(r,module,cls,obj,getter,name,captureGuards);
            }
            node=U64(b);
        }
        return null;
    }
    public ulong Parent(BoundedReader r,ModuleInfo module,ulong obj,Func<ulong,string?> name)
        => ReadPointerProperty(r,module,"Node",obj,"get_parent",name,false,false,out _);

    internal ulong Parent(BoundedReader r,ModuleInfo module,ulong obj,Func<ulong,string?> name,out Godot4MemoryGuard[] guards)
        => ReadPointerProperty(r,module,"Node",obj,"get_parent",name,false,true,out guards);

    internal bool TryGetParentOffset(BoundedReader r, ModuleInfo module, Func<ulong, string?> name,
        out int parentOffset, out Godot4MemoryGuard[] guards)
    {
        parentOffset = 0;
        guards = [];
        var code = MethodCode(r, module, "Node", "get_parent", name, 16, out uint type,
            captureGuards: true, out var methodGuards);
        if (type != 24 || code == null || DecodeLeaf(code, type) is not (int offset, 8) || (offset & 7) != 0
            || !Current(r, name)) return false;
        parentOffset = offset;
        guards = methodGuards;
        return true;
    }

    ulong ReadPointerProperty(BoundedReader r,ModuleInfo module,string cls,ulong obj,string method,Func<ulong,string?> name,
        bool refCopy,bool captureGuards,out Godot4MemoryGuard[] guards)
    {
        guards=[];
        // Official Node::get_parent returns Node*, not Ref<>. The full leaf
        // body plus ClassDB method signature must agree, even when raw_ptr flag
        // is false (Godot sets it only for exactly Object*, not derived Node*).
        int length=refCopy?48:16;
        var code=MethodCode(r,module,cls,method,name,length,out uint type);
        if(code==null || type!=24)return 0;
        int? offset=refCopy?DecodeRefCopy(code):DecodeLeaf(code,24)?.Offset;
        if(offset==null)return 0;
        ulong address=obj+(ulong)offset.Value;
        var bytes=r.Raw(address,8);
        var after=MethodCode(r,module,cls,method,name,length,out uint afterType,captureGuards,out var metadata);
        if(bytes==null || after==null || afterType!=type || !code.SequenceEqual(after))return 0;
        if(captureGuards)
        {
            var current=r.Raw(address,8);
            if(current==null || !current.SequenceEqual(bytes))return 0;
            guards=[..metadata,new(address,current)];
        }
        return U64(bytes);
    }
    // Recognize an entire MSVC Ref-return copy wrapper, including RET. We do
    // not execute its refcount call; only read the stored pointee and validate
    // its ObjectDB generation independently in Godot4Reader.
    public static int? DecodeRefCopy(byte[] c)
    {
        byte[] start=[0x40,0x53,0x48,0x83,0xec,0x20,0x48,0x8b,0x89];
        byte[] middle=[0x48,0x8b,0xda,0x48,0xc7,0x02,0,0,0,0,0x48,0x85,0xc9,0x74,0x08,0x48,0x89,0x0a,0xe8];
        byte[] end=[0x48,0x8b,0xc3,0x48,0x83,0xc4,0x20,0x5b,0xc3];
        if(c.Length<45 || !c.AsSpan(0,9).SequenceEqual(start) || !c.AsSpan(13,19).SequenceEqual(middle) || !c.AsSpan(36,9).SequenceEqual(end))return null;
        int offset=BitConverter.ToInt32(c,9);return offset is >=128 and <=8192?offset:null;
    }
    public ulong RefProperty(BoundedReader r,ModuleInfo module,string cls,ulong obj,string method,Func<ulong,string?> name)
        => ReadPointerProperty(r,module,cls,obj,method,name,true,false,out _);

    internal ulong RefProperty(BoundedReader r,ModuleInfo module,string cls,ulong obj,string method,
        Func<ulong,string?> name,out Godot4MemoryGuard[] guards)
        => ReadPointerProperty(r,module,cls,obj,method,name,true,true,out guards);
    // This is NOT an equivalent evaluation of Value(). It exposes only its
    // explicitly identified cached branch as a candidate; the approved game
    // adapter requires a reviewed semantic contract and live per-field evidence,
    // and retains that limitation. A match does not prove setter/event semantics.
    public static int? DecodeCachedBranch(byte[] c,uint type,int baseOffset)
    {
        if(c.Length<64 || type is not(2 or 3))return null;
        // Two measured MSVC shapes only: stack size, saved this register and
        // cached-load base register must describe the same complete prefix.
        bool rbx=c[9]==(type==3?0x60:0x50) && c[27]==0xd9;
        bool rdi=c[9]==(type==3?0x70:0x60) && c[27]==0xf9;
        if(!rbx && !rdi)return null;
        byte cacheBase=(byte)(rdi?0x87:0x83);
        byte[] head=[0x48,0x89,0x5c,0x24,0x10,0x57,0x48,0x83,0xec];
        byte[] saved=[0x48,0x33,0xc4,0x48,0x89,0x44,0x24,0x40,0x48,0x8b,(byte)(rdi?0xf9:0xd9),0x48,0x8d,0x15];
        if(!c.AsSpan(0,9).SequenceEqual(head)
            || !c.AsSpan(10,3).SequenceEqual(new byte[]{0x48,0x8b,0x05}) || !c.AsSpan(17,14).SequenceEqual(saved)
            || !c.AsSpan(35,3).SequenceEqual(new byte[]{0x48,0x81,0xc1}) || c[42]!=0xe8
            || c[47]!=0x84 || c[48]!=0xc0 || c[49]!=0x74)return null;
        int offset;
        if(type==3 && c[50]==13 && c.AsSpan(51,4).SequenceEqual(new byte[]{0xf3,0x0f,0x10,cacheBase}) && c[59]==0xe9)offset=BitConverter.ToInt32(c,55);
        else if(type==2 && c[50]==11 && c[51]==0x8b && c[52]==cacheBase && c[57]==0xe9)offset=BitConverter.ToInt32(c,53);
        else return null;
        return offset==baseOffset+4 && baseOffset is >=128 and <=8188 ? offset:null;
    }
    public Godot4Storage? CachedCandidate(BoundedReader r,ModuleInfo module,string cls,ulong obj,Func<ulong,string?> name)
        => CachedCandidate(r,module,cls,obj,name,false);

    internal Godot4Storage? CachedCandidate(BoundedReader r,ModuleInfo module,string cls,ulong obj,Func<ulong,string?> name,bool captureGuards)
    {
        var baseline=NumericMethod(r,module,cls,obj,"BaseValue",name,captureGuards);if(baseline==null || baseline.Bytes.Length!=4)return null;
        var code=MethodCode(r,module,cls,"Value",name,64,out uint type);
        int? offset=code==null?null:DecodeCachedBranch(code,type,checked((int)(baseline.Address-obj)));
        var bytes=offset==null?null:r.Raw(obj+(ulong)offset.Value,4);
        var after=MethodCode(r,module,cls,"Value",name,64,out uint afterType,captureGuards,out var guards);
        if(bytes==null || after==null || afterType!=type || !code!.SequenceEqual(after))return null;
        var storage=Storage(obj+(ulong)offset!.Value,bytes,"CachedValue",type);
        return captureGuards && storage!=null
            ? storage with { ContextGuards=[..baseline.ContextGuards ?? [],..guards] } : storage;
    }
}
