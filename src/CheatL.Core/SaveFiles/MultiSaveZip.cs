using static CheatL.Core.SaveFiles.CompressedSaveReader;

namespace CheatL.Core.SaveFiles;

// Archive entries never become filesystem paths. Validate each member using the
// existing single-file codec, then retain its verbatim local record unless edited.
internal sealed class MultiSaveZip(byte[] source)
{
    sealed record Member(string Name, int Local, int End, int Central, int CentralSize,
        SingleSaveZip? Archive, SaveLayout? Layout);
    readonly List<Member> members = [];
    readonly Dictionary<string,(int Member,string Local)> slots = new(StringComparer.Ordinal);
    readonly SaveTree tree = new(SaveFormat.Compressed, source);
    int end;
    static InvalidDataException Bad() => Invalid("ZIP 目录、路径、成员或解压预算无效。");
    static void Check(bool valid) { if (!valid) throw Bad(); }

    internal static bool Multiple(byte[] data) => U16(data,SingleSaveZip.FindEndRecord(data)+10)>1;

    internal SaveLayout Read()
    {
        end=SingleSaveZip.FindEndRecord(source);
        int n=U16(source,end+10);
        Check(n is >=2 and <=512 && U16(source,end+4)==0 && U16(source,end+6)==0 && U16(source,end+8)==n);
        int central=checked((int)U32(source,end+16));
        Check(central>=30 && central<end && U32(source,end+12)==end-central);
        members.EnsureCapacity(n);
        var directory=new List<(int At,int Local,int Length)>(n);
        int p=central;
        long total=0;
        for (int i=0;i<n;i++)
        {
            Check(p<=end-46 && U32(source,p)==0x02014b50);
            int length=46+U16(source,p+28)+U16(source,p+30)+U16(source,p+32);
            int local=checked((int)U32(source,p+42));
            Check(length<=end-p && local<=central-30);
            total+=U32(source,p+24);
            Check(total<=SaveFormatDetector.MaximumBytes);
            directory.Add((p,local,length));
            p+=length;
        }
        Check(p==end);
        int[] positions=directory.Select(x=>x.Local).Order().Append(central).ToArray();
        Check(positions[0]==0 && positions.Distinct().Count()==n+1);
        var files=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fields=new List<SaveFieldNode>(n);
        foreach (var (at,local,length) in directory)
        {
            int stop=positions[Array.BinarySearch(positions,local)+1];
            int body=stop-local;
            Check(body>=30);
            var single=new byte[body+length+22];
            source.AsSpan(local,body).CopyTo(single);
            source.AsSpan(at,length).CopyTo(single.AsSpan(body));
            WriteU32(single,body+42,0);
            int e=body+length;
            WriteU32(single,e,0x06054b50);
            single[e+8]=single[e+10]=1;
            WriteU32(single,e+12,(uint)length);
            WriteU32(single,e+16,(uint)body);
            var archive=SingleSaveZip.Read(single,allowFolders:true);
            string name=archive.Name;
            Check(ArchiveEntryPolicy.SafeName(name, name.EndsWith('/')));
            if (Path.GetFileName(name).Equals("signatures",StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".sig",StringComparison.OrdinalIgnoreCase))
                throw Invalid("这份存档带有签名，只能查看。请保留原件。");
            string canonical=name.TrimEnd('/').Normalize();
            Check(paths.Add(canonical));
            for (int i=canonical.IndexOf('/');i>=0;i=canonical.IndexOf('/',i+1))
            {
                string parent=canonical[..i];
                Check(!files.Contains(parent));
                folders.Add(parent);
            }
            if (name.EndsWith('/')) folders.Add(canonical);
            else Check(!folders.Contains(canonical) && files.Add(canonical));
            byte[] plain=archive.Unpack();
            SaveLayout? layout=null;
            string ext=Path.GetExtension(name).ToLowerInvariant();
            bool declared=ext is ".json" or ".xml" or ".ini" or ".lua" or ".mpk" or ".mpack" or ".msgpack"
                or ".bson" or ".kv" or ".kv1" or ".vdf" or ".toml" or ".yaml" or ".yml" or ".csv" or ".tsv"
                or ".ser" or ".serialized" or ".pkl" or ".pickle" or ".properties" or ".plist" or ".es3" or ".sol"
                or ".gamestate" or ".asset" or ".prefab" or ".unity"
                or ".jsonl" or ".ndjson" or ".sjson" or ".jsonc" or ".res" or ".scn" or ".nrbf" or ".cbor" or ".odin" or ".odin8";
            if (!name.EndsWith('/') && (declared || ext is ".cfg" or ".sav" or ".dat" or ".save" or ""))
            {
                Check(!declared || plain.Length>0);
                Check(!plain.AsSpan().StartsWith("PK\x03\x04"u8) && !plain.AsSpan().StartsWith("RSCC"u8));
                if (SaveFormatDetector.UnsupportedArchive(plain)!=null)
                    throw Invalid("存档里还有不支持的压缩包，只能查看。");
                try
                {
                    if (!Identify(plain,ext))
                        layout=ParsePlain(plain,name);
                    else if (ext is "" or ".pickle" or ".pkl")
                    {
                        layout=ZlibPickle(plain,ref total);
                    }
                }
                catch (InvalidDataException) when (!declared && !Path.GetFileName(name).Equals("log", StringComparison.OrdinalIgnoreCase))
                {
                    layout = null;
                }
                if (Path.GetFileName(name).Equals("log",StringComparison.OrdinalIgnoreCase) && layout?.Format!=SaveFormat.Pickle)
                    throw Invalid("无法核对进度内容，已保留原件。");
                Check(!declared || (layout != null && layout.Slots.Count>0));
                if (layout != null && layout.Slots.Count>0)
                {
                    var prefix="/"+name;
                    var children=MountAll(layout.Fields,layout,prefix,members.Count);
                    fields.Add(tree.Branch(prefix,name,layout.Format.ToString(),children));
                }
            }
            members.Add(new(name,local,stop,at,length,layout == null ? null : archive,layout));
        }
        Check(slots.Count>0);
        return tree.Finish(fields,"Zip · "+members.Count) with { Rewrite=Rewrite };
    }

    List<SaveFieldNode> MountAll(IReadOnlyList<SaveFieldNode> nodes, SaveLayout layout, string prefix, int member)
    {
        var mounted = new List<SaveFieldNode>(nodes.Count);
        for (int i=0;i<nodes.Count;i++) mounted.Add(Mount(nodes[i],layout,prefix,member));
        return mounted;
    }

    SaveFieldNode Mount(SaveFieldNode node, SaveLayout layout, string prefix, int member)
    {
        string path=prefix+node.Path;
        if (node.Children.Count>0)
            return tree.Branch(path,node.DisplayKey,node.ValueType,
                MountAll(node.Children,layout,prefix,member));
        if (!layout.Slots.TryGetValue(node.Path,out var slot))
            return tree.Leaf(path,node.DisplayKey,node.ValueType,node.RawValue,reason:node.ReadOnlyReason);
        Check(slots.TryAdd(path,(member,node.Path)));
        return tree.Leaf(path,node.DisplayKey,node.ValueType,node.RawValue,slot.Encode,slot.Offset,slot.Length);
    }

    byte[] Rewrite(IReadOnlyList<SaveEdit> edits)
    {
        var changed=new Dictionary<int,byte[]>();
        foreach (var group in edits.GroupBy(e=>slots[e.Path].Member))
        {
            var entry=members[group.Key];
            var layout=entry.Layout!;
            var local=group.Select(e=>e with {Path=slots[e.Path].Local}).ToList();
            byte[] data=layout.Rewrite?.Invoke(local) ??
                SaveBackupManager.ReplaceFields(layout,layout.Format,layout.Payload,local,out _);
            Check(data.Length<=SaveFormatDetector.MaximumBytes);
            changed.Add(group.Key,entry.Archive!.Pack(data));
        }
        using var buffer=new MemoryStream(source.Length);
        var offsets=new uint[members.Count];
        foreach (int i in Enumerable.Range(0,members.Count).OrderBy(i=>members[i].Local))
        {
            var member=members[i];
            offsets[i]=(uint)buffer.Length;
            if (changed.TryGetValue(i,out var single))
                buffer.Write(single.AsSpan(0,single.Length-member.CentralSize-22));
            else buffer.Write(source.AsSpan(member.Local,member.End-member.Local));
            Check(buffer.Length<=SaveFormatDetector.MaximumBytes);
        }
        int central=(int)buffer.Length;
        for(int i=0;i<members.Count;i++)
        {
            var member=members[i];
            var record=changed.TryGetValue(i,out var single)
                ? single.AsSpan(single.Length-member.CentralSize-22,member.CentralSize).ToArray()
                : source.AsSpan(member.Central,member.CentralSize).ToArray();
            WriteU32(record,42,offsets[i]);
            buffer.Write(record);
        }
        var trailer=source[end..];
        WriteU32(trailer,16,(uint)central);
        buffer.Write(trailer);
        Check(buffer.Length<=SaveFormatDetector.MaximumBytes);
        return buffer.ToArray();
    }
}
