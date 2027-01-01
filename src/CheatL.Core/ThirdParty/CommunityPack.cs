using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.ThirdParty;

internal static class CatalogFiles
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy=JsonNamingPolicy.CamelCase, MaxDepth=12, AllowDuplicateProperties=false,
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations=true, RespectRequiredConstructorParameters=true
    };
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static string Local(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\") || path.StartsWith("//") ||
            path.Split('/','\\').Contains("..")) throw new InvalidDataException("Local paths only.");
        string full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        if (full.StartsWith(@"\\") || full[root.Length..].Contains(':') ||
            new DriveInfo(root).DriveType == DriveType.Network) throw new InvalidDataException("Local paths only.");
        SavePaths.CheckLinks(full);
        return full;
    }

    internal static IEnumerable<string> Walk(string root, params string[] extensions)
    {
        var pending = new Stack<string>();
        pending.Push(Local(root));
        int visited = 0;
        while (pending.TryPop(out var dir))
        {
            SavePaths.CheckLinks(dir);
            foreach (var child in Directory.EnumerateFileSystemEntries(dir))
            {
                if (++visited>150_000) throw new InvalidDataException("Directory budget exceeded.");
                var flags=File.GetAttributes(child);
                if (flags.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Linked paths are excluded.");
                if (flags.HasFlag(FileAttributes.Directory)) pending.Push(child);
                else if (extensions.Contains(Path.GetExtension(child),StringComparer.OrdinalIgnoreCase)) yield return child;
            }
        }
    }

    internal static FileStream Open(string path,long limit)
    {
        var file = new FileStream(Local(path),FileMode.Open,FileAccess.Read,FileShare.Read);
        if (file.Length<=limit) return file;
        file.Dispose();
        throw new InvalidDataException("File exceeds budget.");
    }

    internal static byte[] Read(Stream stream,int length)
    {
        byte[] bytes=new byte[length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte()!=-1) throw new InvalidDataException("Size changed.");
        return bytes;
    }

    internal static void Create(string path,Action<Stream> save)
    {
        string output=Local(path);
        string temporary=output+"."+Guid.NewGuid().ToString("N")+".tmp";
        using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            try { save(file); file.Flush(true); }
            catch { file.Dispose(); File.Delete(temporary); throw; }
        }
        try { File.Move(temporary,output,false); }
        finally { File.Delete(temporary); }
    }
}

public sealed record CommunityItem(string Fingerprint,string Engine,string Path,int Fields,int Bytes,string Sha256);
public sealed record CommunityIndex(string Schema, CommunityItem[] Packs);

/// <summary>Optional community archive. Payloads are never extracted to disk.</summary>
public static class CommunityPack
{
    public const string Schema="cheatl.community-packs/1";
    const string Manifest="packs-manifest.json";
    const int MaxFiles=1024, MaxTotal=64<<20;
    static readonly DateTimeOffset Epoch = new(2000,1,1,0,0,0,TimeSpan.Zero);

    static TtcPack Validate(byte[] data)
    {
        var pack=TtcPack.Decode(data);
        using var doc=JsonDocument.Parse(data);
        if (doc.RootElement.GetProperty("schema").GetString()!=TtcPack.Schema ||
            !doc.RootElement.TryGetProperty("manifest",out var manifest) || manifest.ValueKind!=JsonValueKind.Object ||
            pack.Fingerprint.Length!=64 || !pack.Fingerprint.All(char.IsAsciiHexDigit) || pack.Fields.Any(f=>f.Pin!=null) ||
            pack.Layout?.Any(p=>p.Alias.Length>0 && !TtcPack.Text(p.Alias))==true)
            throw new InvalidDataException("Only fingerprinted declarative v2 packs with integrity manifests.");
        return pack;
    }

    static TtcPack Combine(IEnumerable<TtcPack> packs)
    {
        var first=packs.First();
        var fields=new Dictionary<string,PackDefinition>(StringComparer.Ordinal);
        var layout=new Dictionary<string,PanelPreference>(StringComparer.Ordinal);
        foreach (var p in packs)
        {
            if(p.Engine!=first.Engine) throw new InvalidDataException("Ambiguous engine for this fingerprint.");
            foreach(var f in p.Fields)
                if(!fields.TryAdd(f.Field,f) && JsonSerializer.Serialize(f)!=JsonSerializer.Serialize(fields[f.Field]))
                    throw new InvalidDataException("Field conflict.");
            if(p.Layout!=null)
                foreach(var pref in p.Layout)
                    if(!layout.TryAdd(pref.Field,pref) && pref!=layout[pref.Field]) throw new InvalidDataException("Layout conflict.");
        }
        return new(first.Engine,first.Fingerprint,fields.Values.OrderBy(x=>x.Field,StringComparer.Ordinal).ToArray())
        { Layout=layout.Count==0 ? null : layout.Values.OrderBy(p=>p.Order).ThenBy(p=>p.Field,StringComparer.Ordinal).ToArray() };
    }

    static void Add(ZipArchive zip,string name,byte[] data)
    {
        var item=zip.CreateEntry(name,CompressionLevel.NoCompression);
        item.LastWriteTime=Epoch;
        item.ExternalAttributes=0;
        using var stream=item.Open();
        stream.Write(data);
    }

    public static CommunityIndex Compile(string directory,string output)
    {
        var packs=new List<TtcPack>();
        long total=0;
        foreach(var path in CatalogFiles.Walk(directory,".ttc-pack").Order(StringComparer.Ordinal))
        {
            using var file=CatalogFiles.Open(path,CustomTablePack.MaximumBytes);
            if ((total+=file.Length)>MaxTotal || packs.Count>=MaxFiles) throw new InvalidDataException("Too many packs.");
            packs.Add(Validate(CatalogFiles.Read(file,(int)file.Length)));
        }
        if(packs.Count==0) throw new InvalidDataException("No packs.");
        var metadata=new List<CommunityItem>();
        CatalogFiles.Create(output, file=>
        {
            using var zip=new ZipArchive(file,ZipArchiveMode.Create,true);
            foreach(var group in packs.GroupBy(x=>x.Fingerprint,StringComparer.OrdinalIgnoreCase).OrderBy(g=>g.Key,StringComparer.Ordinal))
            {
                var merged=Combine(group);
                var bytes=merged.Encode();
                string path="packs/"+merged.Fingerprint+".ttc-pack";
                Add(zip,path,bytes);
                metadata.Add(new(merged.Fingerprint,merged.Engine,path,merged.Fields.Count,bytes.Length,CatalogFiles.Hash(bytes)));
            }
            Add(zip,Manifest,JsonSerializer.SerializeToUtf8Bytes(new CommunityIndex(Schema,metadata.ToArray()),CatalogFiles.Json));
        });
        return new(Schema,metadata.ToArray());
    }

    static byte[] Content(ZipArchiveEntry entry)
    {
        using var stream=entry.Open();
        return CatalogFiles.Read(stream,(int)entry.Length);
    }

    public static CommunityIndex Verify(string path) => Scan(path,null).Index;
    public static TtcPack Match(string path,string? fingerprint) =>
        Scan(path,fingerprint).Match ?? throw new InvalidDataException("No matching fingerprint.");

    static (CommunityIndex Index,TtcPack? Match) Scan(string path,string? fingerprint)
    {
        using var file=CatalogFiles.Open(path,MaxTotal+(2<<20));
        // Writer emits a single disk, no comment/ZIP64. Bound the directory before ZipArchive allocates it.
        if(file.Length<22) throw new InvalidDataException("Short archive.");
        file.Position=file.Length-22;
        Span<byte> end=stackalloc byte[22];
        file.ReadExactly(end);
        int count=BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        long bytes=BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        long offset=BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        if(BinaryPrimitives.ReadUInt32LittleEndian(end)!=0x06054b50 ||
           BinaryPrimitives.ReadUInt32LittleEndian(end[4..])!=0 || count is <2 or >MaxFiles+1 ||
           BinaryPrimitives.ReadUInt16LittleEndian(end[8..])!=count || bytes>count*160 ||
           bytes+offset!=file.Length-22 || end[20]!=0 || end[21]!=0)
            throw new InvalidDataException("Invalid directory.");
        file.Position=0;
        using var zip=new ZipArchive(file,ZipArchiveMode.Read);
        if(zip.Entries.Count!=count) throw new InvalidDataException("Incomplete archive.");
        var entries=new Dictionary<string,ZipArchiveEntry>(StringComparer.Ordinal);
        long total=0;
        foreach(var e in zip.Entries)
            if(e.Length is <=0 or >CustomTablePack.MaximumBytes || e.CompressedLength!=e.Length ||
               e.IsEncrypted || (e.ExternalAttributes & 0x400)!=0 || ((e.ExternalAttributes>>16)&0xf000)==0xa000 ||
               (total+=e.Length)>MaxTotal+CustomTablePack.MaximumBytes || entries.Count>MaxFiles ||
               !entries.TryAdd(e.FullName,e)) throw new InvalidDataException("Invalid entry.");
        if(!entries.Remove(Manifest,out var meta)) throw new InvalidDataException("Manifest missing.");
        CommunityIndex index;
        try { index=JsonSerializer.Deserialize<CommunityIndex>(Content(meta),CatalogFiles.Json) ?? throw new InvalidDataException(); }
        catch(JsonException ex) { throw new InvalidDataException("Invalid manifest.",ex); }
        if(index.Schema!=Schema || index.Packs is not {Length:>0} || entries.Count!=index.Packs.Length)
            throw new InvalidDataException("Incomplete archive.");
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        TtcPack? match=null;
        foreach(var row in index.Packs)
        {
            if(row==null || row.Fingerprint is not {Length:64} || !row.Fingerprint.All(char.IsAsciiHexDigit) ||
               !seen.Add(row.Fingerprint) || row.Path!="packs/"+row.Fingerprint+".ttc-pack" ||
               !entries.Remove(row.Path,out var e) || e.Length!=row.Bytes) throw new InvalidDataException("Unexpected file.");
            byte[] data=Content(e);
            if (CatalogFiles.Hash(data)!=row.Sha256) throw new InvalidDataException("Checksum mismatch.");
            var pack=Validate(data);
            if(pack.Fingerprint!=row.Fingerprint || pack.Engine!=row.Engine || pack.Fields.Count!=row.Fields ||
                !data.SequenceEqual(pack.Encode())) throw new InvalidDataException("Pack details do not match.");
            if(string.Equals(pack.Fingerprint,fingerprint,StringComparison.OrdinalIgnoreCase)) match=pack;
        }
        return (index,match);
    }
}
