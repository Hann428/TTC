using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using Microsoft.Data.Sqlite;

namespace CheatL.Core.ThirdParty;

/// <summary>Game metadata supplied by the owner, keyed by source SHA-256. Not a verification result.</summary>
public sealed record TrainerTarget(string ExeName, string EngineFamily, string GameTitle,
    uint? TimeDateStamp=null, int? ImageSize=null);

public sealed record TrainerIndexRow(string Sha256, string RelativePath, string Format, TrainerTarget Target,
    uint? SourceTimeDateStamp, int? SourceImageSize, int Entries, string Risk, bool Packed, string Reason,
    bool OwnerMetadata);

public sealed class TrainerCatalogIndex
{
    public const string Schema="cheatl.trainer-catalog/1";
    const int Maximum=50000;
    sealed record Document(string Schema, string Sha256, TrainerIndexRow[] Rows);
    public IReadOnlyList<TrainerIndexRow> Rows { get; }
    readonly Dictionary<string, List<TrainerIndexRow>> names = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(uint,int),List<TrainerIndexRow>> versions = new();

    readonly Dictionary<(uint,int),List<TrainerIndexRow>> sourceVersions = new();

    public IEnumerable<TrainerIndexRow> FindSourcePe(uint stamp,int imageSize) =>
        sourceVersions.TryGetValue((stamp,imageSize),out var rows) ? rows.AsReadOnly() : [];

    TrainerCatalogIndex(TrainerIndexRow[] items)
    {
        if(items.Length>Maximum) throw new InvalidDataException("Too many sources.");
        Rows=Array.AsReadOnly(items);
        var hashes=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var row in items)
        {
            if(row==null || row.Target==null || row.Sha256 is not {Length:64} || !row.Sha256.All(char.IsAsciiHexDigit) ||
               !hashes.Add(row.Sha256) || !SafeRelative(row.RelativePath) || !paths.Add(row.RelativePath) ||
               row.Entries is <0 or >100000 || row.Format is not ("ct" or "pe") ||
               !row.RelativePath.EndsWith(row.Format=="ct"?".ct":".exe",StringComparison.OrdinalIgnoreCase) ||
               row.Risk is not ("reference" or "review" or "restricted" or "blocked") ||
               row.Reason is not ("" or "invalid-xml" or "invalid-pe" or "packed" or "unsupported" or "limit" or "no-entries") ||
               row.Packed!=(row.Reason=="packed") || (row.Risk=="blocked")!=(row.Reason.Length>0) ||
               (row.Entries==0)!=(row.Risk=="blocked"))
                throw new InvalidDataException("Invalid catalog row.");
            if(row.Format=="ct" && (row.Packed || row.SourceTimeDateStamp!=null || row.SourceImageSize!=null) ||
               row.SourceTimeDateStamp.HasValue!=row.SourceImageSize.HasValue || row.SourceImageSize<=0)
                throw new InvalidDataException("Invalid source metadata.");
            if(row is {SourceTimeDateStamp:uint sourceStamp, SourceImageSize:int sourceSize})
            {
                if(!sourceVersions.TryGetValue((sourceStamp,sourceSize),out var matches))
                    sourceVersions[(sourceStamp,sourceSize)]=matches=[];
                matches.Add(row);
            }
            var t=row.Target;
            if(!Caption(t.GameTitle) || !Caption(t.EngineFamily) || !Caption(t.ExeName) ||
               t.ExeName.Length!=0 && (!t.ExeName.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) || t.ExeName.Length<=4) ||
               t.TimeDateStamp.HasValue!=t.ImageSize.HasValue || t.ImageSize<=0)
                throw new InvalidDataException("Invalid target metadata.");
            foreach(var value in new[]{t.ExeName,t.EngineFamily,t.GameTitle}.Where(x=>x.Length>0).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if(!names.TryGetValue(value,out var list)) names[value]=list=[];
                list.Add(row);
            }
            if(t is {TimeDateStamp:uint stamp, ImageSize:int size})
            {
                if(!versions.TryGetValue((stamp,size),out var list)) versions[(stamp,size)]=list=[];
                list.Add(row);
            }
        }
    }

    static bool Caption(string? s) => s!=null && s.Length<=200 && s==s.Trim() && s.All(c=>
        char.IsLetterOrDigit(c) || " ._()-+&'".Contains(c));
    static bool SafeRelative(string? s) => s is {Length:>0 and <=1024} && !s.Contains('\\') &&
        s.Split('/').All(x=>x is not ("" or "." or "..") && x.TrimEnd(' ','.')==x &&
            !x.Any(ch=>char.IsControl(ch) || "<>:\"|?*".Contains(ch)));

    public IEnumerable<TrainerIndexRow> Find(string? exe=null,string? engine=null,string? title=null,
        uint? stamp=null,int? imageSize=null)
    {
        if(stamp.HasValue!=imageSize.HasValue) throw new ArgumentException("Supply both timestamp and image size.");
        IReadOnlyList<TrainerIndexRow> pool=Rows;
        if(stamp.HasValue) pool=versions.GetValueOrDefault((stamp.Value,imageSize!.Value)) ?? [];
        foreach(string? value in new[]{exe,engine,title})
            if(value!=null)
            {
                if(!names.TryGetValue(value,out var list)) return [];
                if(list.Count<pool.Count) pool=list;
            }
        static bool Match(string? query,string val) => query==null || query.Equals(val,StringComparison.OrdinalIgnoreCase);
        return pool.Where(r=>Match(exe,r.Target.ExeName) && Match(engine,r.Target.EngineFamily) && Match(title,r.Target.GameTitle));
    }

    public static IReadOnlyDictionary<string,TrainerTarget> ReadTargets(string path)
    {
        using var file=CatalogFiles.Open(path,16<<20);
        var map=JsonSerializer.Deserialize<Dictionary<string,TrainerTarget>>(file,CatalogFiles.Json);
        if(map==null || map.Count>Maximum || map.Any(kv=>kv.Key.Length!=64 ||
            !kv.Key.All(char.IsAsciiHexDigit) || kv.Value==null)) throw new InvalidDataException("Invalid target map.");
        return new Dictionary<string,TrainerTarget>(map,StringComparer.OrdinalIgnoreCase);
    }

    public static TrainerCatalogIndex Compile(string root,IReadOnlyDictionary<string,TrainerTarget>? targets=null)
    {
        root=CatalogFiles.Local(root);
        var rows=new List<TrainerIndexRow>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        long total=0;
        foreach(string path in CatalogFiles.Walk(root,".ct",".exe").Order(StringComparer.Ordinal))
        {
            var relative=Path.GetRelativePath(root,path).Replace('\\','/');
            if(!SafeRelative(relative)) throw new InvalidDataException("Invalid local filename.");
            using var stream=CatalogFiles.Open(path,256L<<20);
            if((total+=stream.Length)>(32L<<30)) throw new InvalidDataException("Catalog exceeds budget.");
            string hash=Convert.ToHexString(SHA256.HashData(stream));
            if(!seen.Add(hash)) continue;
            if(rows.Count>=Maximum) throw new InvalidDataException("Too many files.");
            var row=Inspect(path,relative,stream,hash,targets?.GetValueOrDefault(hash),out _);
            rows.Add(row);
        }
        return new(rows.ToArray());
    }

    // One read lease spans hashing, validation and the existing file-based importer.
    static TrainerIndexRow Inspect(string path,string relative,Stream stream,string hash,TrainerTarget? target,
        out ThirdPartyImportReport? preview)
    {
        bool pe=relative.EndsWith(".exe",StringComparison.OrdinalIgnoreCase);
        string title=Path.GetFileNameWithoutExtension(relative);
        var unknown=new TrainerTarget("","",Caption(title)?title:"");
        uint? stamp=null;
        int? image=null;
        preview=null;
        TrainerIndexRow Rejected(string why)=>new(hash,relative,pe?"pe":"ct",target??unknown,stamp,image,
            0,"blocked",why=="packed",why,target!=null);
        if(stream.Length>(pe?64L:16L)<<20) return Rejected("limit");
        stream.Position=0;
        bool script=false;
        try
        {
            if(pe)
            {
                using var reader=new PEReader(stream,PEStreamOptions.LeaveOpen);
                var headers=reader.PEHeaders;
                if(headers.PEHeader is not {SizeOfImage:>0} header || headers.SectionHeaders.Length==0 ||
                    headers.SectionHeaders.Any(s=>s.SizeOfRawData<0 || s.PointerToRawData<0 ||
                        (long)s.PointerToRawData+s.SizeOfRawData>stream.Length)) return Rejected("invalid-pe");
                stamp=unchecked((uint)headers.CoffHeader.TimeDateStamp);
                image=header.SizeOfImage;
            }
            else
            {
                using var xml=XmlReader.Create(stream,new XmlReaderSettings{
                    XmlResolver=null,DtdProcessing=DtdProcessing.Prohibit,MaxCharactersInDocument=16<<20});
                if(xml.MoveToContent()!=XmlNodeType.Element || xml.Name!="CheatTable") return Rejected("invalid-xml");
                int entries=0;
                while(xml.Read())
                {
                    if(xml.Depth>64 || xml.NodeType==XmlNodeType.Element && xml.Name=="CheatEntry" && ++entries>10000)
                        return Rejected("limit");
                    if(xml.Name is "LuaScript" or "AssemblerScript") script=true;
                }
            }
            // ImportUnpackedPeTrainer delegates unpacked data to FlingPeTrainerAnalyzer.
            var report=pe ? ThirdPartyTrainerImporter.ImportUnpackedPeTrainer(path) :
                            ThirdPartyTrainerImporter.ImportCheatTable(path);
            if(report.IsPackedOrProtected) return Rejected("packed");
            if(report.Entries.Count==0) return Rejected(pe?"unsupported":"no-entries");
            if(report.Entries.Count>100000) return Rejected("limit");
            var entriesUnique=report.Entries.DistinctBy(e=>JsonSerializer.Serialize(e with {Id=""})).ToArray();
            var modules=entriesUnique.Select(e=>e.ModuleName).Where(m=>Caption(m) && m.Length>4 &&
                m.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            var risk=pe || script || entriesUnique.Any(e=>e.Kind is ThirdPartyEntryKind.AutoAssemblerScript or
                ThirdPartyEntryKind.AobBytePatch or ThirdPartyEntryKind.CaveInputValue) ? "restricted" :
                entriesUnique.Any(e=>e.CanExecute) ? "review" : "reference";
            // A runtime family needs a specific module, never a guess based on a title.
            bool unity=entriesUnique.Any(e=>string.Equals(e.ModuleName,"UnityPlayer.dll",StringComparison.OrdinalIgnoreCase));
            preview=report with { Entries=entriesUnique };
            return new(hash,relative,pe?"pe":"ct",target??unknown with {ExeName=modules.Length==1?modules[0]:"",EngineFamily=unity?"Unity":""},
                stamp,image,entriesUnique.Length,risk,false,"",target!=null);
        }
        catch(Exception ex) when(ex is BadImageFormatException or IOException or XmlException or InvalidDataException or
            ArgumentException or OverflowException or FormatException or InvalidOperationException or IndexOutOfRangeException
            or System.Text.RegularExpressions.RegexMatchTimeoutException)
        { return Rejected(pe?"invalid-pe":"invalid-xml"); }
    }

    // Even a forged or stale index cannot supply a path outside the separately chosen root,
    // a ready-to-apply operation, or authorization. Reparse and return only a normal preview.
    public static ThirdPartyImportReport Preview(string root,TrainerIndexRow row)
    {
        if(!SafeRelative(row.RelativePath) || row.Risk=="blocked" || row.Packed) throw new InvalidDataException();
        var path=Path.Combine(CatalogFiles.Local(root),row.RelativePath);
        using var stream=CatalogFiles.Open(path,64L<<20);
        string hash=Convert.ToHexString(SHA256.HashData(stream));
        if(hash!=row.Sha256) throw new InvalidDataException("Source changed.");
        var actual=Inspect(path,row.RelativePath,stream,hash,row.OwnerMetadata?row.Target:null,out var report);
        if(actual!=row || report==null) throw new InvalidDataException("Index is stale.");
        return report;
    }

    static string Digest(TrainerIndexRow[] rows) =>
        CatalogFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(rows,CatalogFiles.Json));

    public void Write(string path)
    {
        var values=Rows.ToArray();
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(new Document(Schema,Digest(values),values),CatalogFiles.Json);
        if(bytes.Length>64<<20) throw new InvalidDataException();
        CatalogFiles.Create(path,s=>s.Write(bytes));
    }

    public static TrainerCatalogIndex Read(string path)
    {
        using var file=CatalogFiles.Open(path,64<<20);
        try
        {
            var doc=JsonSerializer.Deserialize<Document>(file,CatalogFiles.Json);
            if(doc?.Schema!=Schema || doc.Rows is not {Length:<=Maximum} || doc.Sha256!=Digest(doc.Rows))
                throw new InvalidDataException("Catalog checksum.");
            return new(doc.Rows);
        }
        catch(JsonException ex) { throw new InvalidDataException("Invalid catalog.",ex); }
    }

    // Optional, separate SQLite projection. Clients can query this copy in read-only mode.
    public void WriteSqlite(string path)
    {
        string dst=CatalogFiles.Local(path);
        string tmp=dst+"."+Guid.NewGuid().ToString("N")+".tmp";
        using(var lease=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) { }
        try
        {
            using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{
                DataSource=tmp,Pooling=false,Mode=SqliteOpenMode.ReadWrite }.ToString()))
            {
                db.Open();
                using var tx=db.BeginTransaction();
                using var cmd=db.CreateCommand();
                cmd.Transaction=tx;
                cmd.CommandText="""
                    CREATE TABLE meta(schema TEXT, sha256 TEXT);
                    INSERT INTO meta VALUES($schema,$digest);
                    CREATE TABLE trainers(sha256 TEXT PRIMARY KEY, relative_path TEXT UNIQUE, format TEXT,
                        exe_name TEXT COLLATE NOCASE, engine_family TEXT COLLATE NOCASE, game_title TEXT COLLATE NOCASE,
                        time_date_stamp INTEGER,image_size INTEGER,trainer_timestamp INTEGER,trainer_image_size INTEGER,
                        entries INTEGER,risk TEXT, packed INTEGER,reason TEXT,owner_metadata INTEGER);
                    CREATE INDEX by_exe ON trainers(exe_name);
                    CREATE INDEX by_engine ON trainers(engine_family);
                    CREATE INDEX by_title ON trainers(game_title);
                    CREATE INDEX by_source_pe ON trainers(trainer_timestamp,trainer_image_size);
                    CREATE INDEX by_pe ON trainers(time_date_stamp,image_size);
                    """;
                cmd.Parameters.AddWithValue("$schema",Schema);
                cmd.Parameters.AddWithValue("$digest",Digest(Rows.ToArray()));
                cmd.ExecuteNonQuery();
                cmd.Parameters.Clear();
                cmd.CommandText="INSERT INTO trainers VALUES("+string.Join(",",Enumerable.Range(0,15).Select(i=>"$v"+i))+")";
                foreach(var r in Rows)
                {
                    object?[] fields=[r.Sha256,r.RelativePath,r.Format,r.Target.ExeName,r.Target.EngineFamily,r.Target.GameTitle,
                        (long?)r.Target.TimeDateStamp,r.Target.ImageSize,(long?)r.SourceTimeDateStamp,r.SourceImageSize,
                        r.Entries,r.Risk,r.Packed,r.Reason,r.OwnerMetadata];
                    for(int i=0;i<fields.Length;i++) cmd.Parameters.AddWithValue("$v"+i,fields[i]??DBNull.Value);
                    cmd.ExecuteNonQuery();
                    cmd.Parameters.Clear();
                }
                tx.Commit();
            }
            File.Move(tmp,dst,false);
        }
        finally { File.Delete(tmp); }
    }
}
