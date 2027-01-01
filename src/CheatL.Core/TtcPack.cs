using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CheatL.Core;

// A flat document: no archive entries, expression evaluator, executable or file references.
public sealed record FieldLinks(string Companion = "", string SaveKey = "",
    IReadOnlyDictionary<string,string>? Official = null);
public sealed record PackDefinition(string Field, string Label, string Type, double EditScale = 1,
    string EditUnit = "", FieldLinks? Links = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QuickPointerPin? Pin { get; init; }
}
public sealed record PackMerge(IReadOnlyList<CustomTableItem> Before, IReadOnlyList<CustomTableItem> After,
    int Added, int Changed, int Skipped)
{
    public IReadOnlyList<CustomTableItem> Rollback(IEnumerable<CustomTableItem> current) =>
        After.SequenceEqual(current) ? Before : throw new InvalidOperationException("内容已变化，请重新核对。");
}

public sealed record TtcPack(string Engine, string Fingerprint, IReadOnlyList<PackDefinition> Fields)
{
    public const string Schema = "cheatl.ttc-pack/2";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PanelPreference>? Layout { get; init; }

    const string Legacy = "cheatl.ttc-pack/1";
    const int Limit = CustomTablePack.MaximumBytes;
    static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth=8, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties=false,
        RespectNullableAnnotations=true, RespectRequiredConstructorParameters=true, PropertyNamingPolicy=JsonNamingPolicy.CamelCase
    };
    static readonly Regex Unsafe = new(
        @"0x[0-9a-f]+|\b[0-9a-f]{8,}\b|[0-9a-f]{12,}|\d{8,}|(?:^|[.\s])(?:script|eval|exec|powershell|javascript|cmd|function|require|loadstring|address|pointer)(?:$|[.(\s])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex Symbol = new(@"^[\p{L}_][\p{L}\p{M}\d_]*(?:\.[\p{L}_][\p{L}\p{M}\d_]*|\[\d{1,5}\])*\z",
        RegexOptions.NonBacktracking);
    static readonly Regex Caption = new(@"^[\p{L}\p{M}\p{N} _.,·+%％°（）()\-]+\z", RegexOptions.NonBacktracking);
    static InvalidDataException Bad() => new("文件内容不完整或含不支持的项目。");
    internal static bool Name(string? s) => s is {Length:>0 and <=240} && Symbol.IsMatch(s) && !Unsafe.IsMatch(s);
    internal static bool Text(string? s) => s is {Length:>0 and <=120} && s.Trim()==s && Caption.IsMatch(s)
        && !s.Contains("..",StringComparison.Ordinal) && !Unsafe.IsMatch(s);
    static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    public CustomTableGameHint Hint() => new("",Engine){VersionFingerprint=Fingerprint};
    static CustomTableEntry Row(PackDefinition f) =>
        new(Hash(f.Field+"|"+f.Type)[..32], f.Label, CustomTableBindingKind.EngineField,f.Type,"",EngineField:f.Field)
        {EditScale=f.EditScale, EditUnit=f.EditUnit, Links=f.Links};

    public static TtcPack FromReadbacks(CustomTablePack verified, IReadOnlyDictionary<string,FieldLinks>? links=null)
    {
        if (!verified.Shared || verified.Entries.Any(e=>e.SessionOnly || e.TargetValue.Length==0)) throw Bad();
        verified.Validate();
        return new TtcPack(verified.GameHint.EngineFamily,verified.GameHint.VersionFingerprint,
            verified.Entries.Select(e=>new PackDefinition(e.EngineField!,e.Label,e.ValueType,e.EditScale,e.EditUnit,
                links?.GetValueOrDefault(e.EngineField!) ?? e.Links)).ToArray()).Checked();
    }

    static void CheckGraph(IReadOnlyDictionary<string,string> edges)
    {
        foreach (var start in edges.Keys)
        {
            var id=start;
            for (int i=0;edges.TryGetValue(id,out var next) && next.Length>0;i++)
            {
                if (i>=edges.Count || !edges.ContainsKey(next)) throw Bad();
                id=next;
            }
        }
    }

    TtcPack Checked()
    {
        if (Fields is not {Count:>=1 and <=CustomTablePack.MaximumEntries} || Engine == null || Fingerprint == null)
            throw Bad();
        var edges=new Dictionary<string,string>(StringComparer.Ordinal);
        var normalized=new List<PackDefinition>();
        foreach (var f in Fields)
        {
            if (f==null || !Name(f.Field) || !Text(f.Label) || f.EditUnit!="" && !Text(f.EditUnit) ||
                f.EditScale is <1e-12 or >1e12 || !double.IsFinite(f.EditScale)) throw Bad();
            if (f.Pin is { } pin)
            {
                pin.Validate();
                if (Fields.Count != 1 || Engine != "generic" || Layout != null || f.Field != "Quick.Scalar" ||
                    Fingerprint.Length != 64 || !Fingerprint.All(char.IsAsciiHexDigit) ||
                    f.EditScale != 1 || f.EditUnit != "" || !Enum.GetNames<NumberKind>().Contains(f.Type) ||
                    f.Links is { } extra && (extra.Companion != "" || extra.SaveKey != "" || extra.Official?.Count > 0))
                    throw Bad();
            }
            var links=f.Links ?? new();
            if (!edges.TryAdd(f.Field,links.Companion) || links.Companion!="" && !Name(links.Companion)
                || links.SaveKey!="" && !Name(links.SaveKey)) throw Bad();
            var official=new SortedDictionary<string,string>(StringComparer.Ordinal);
            if (links.Official!=null)
                foreach (var (locale,value) in links.Official)
                    if (locale is not ("zh-CN" or "zh-TW" or "en-US" or "ja-JP" or "ko-KR" or "ru-RU" or "es-ES")
                        || !Text(value) || !official.TryAdd(locale,value)) throw Bad();
            normalized.Add(f with { Links=links with {Official=official.AsReadOnly()} });
        }
        CheckGraph(edges);
        new CustomTablePack("",DateTimeOffset.UnixEpoch,Hint(),normalized.Select(Row).ToArray()).Validate();
        var layout = Layout == null ? null : TrainerPanelLayout.Normalize(Layout);
        if (layout != null && (Fingerprint.Length != 64 || !Fingerprint.All(char.IsAsciiHexDigit) ||
            layout.Any(p => !normalized.Any(f => f.Field == p.Field && f.Type == p.Type)))) throw Bad();
        return this with {Fields=Array.AsReadOnly(normalized.OrderBy(x=>x.Field,StringComparer.Ordinal).ToArray()), Layout=layout};
    }

    sealed record Manifest(int Count, string FieldsSha256, string LayoutSha256);
    sealed record Envelope(string Schema,string Sha256,JsonElement Payload,Manifest? Manifest = null);
    Manifest Integrity() => new(Fields.Count, Hash(JsonSerializer.Serialize(Fields,Options)),
        Hash(JsonSerializer.Serialize(Layout,Options)));

    // Validated v1 and original v2 documents can be upgraded without importing any rows.
    public static byte[] Migrate(ReadOnlySpan<byte> original) => Decode(original).Encode();

    public byte[] Encode()
    {
        var clean=Checked();
        string payload=JsonSerializer.Serialize(clean,Options);
        string manifest = JsonSerializer.Serialize(clean.Integrity(),Options);
        var bytes=Encoding.UTF8.GetBytes("{\"schema\":\""+Schema+"\",\"sha256\":\""+Hash(Schema+"\n"+payload+"\n"+manifest)+"\",\"payload\":"+payload+",\"manifest\":"+manifest+"}");
        return bytes.Length<=Limit ? bytes : throw Bad();
    }

    public static TtcPack Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or >Limit) throw Bad();
        try
        {
            var doc=JsonSerializer.Deserialize<Envelope>(bytes,Options) ?? throw Bad();
            if (doc.Schema == Legacy && doc.Manifest != null) throw Bad();
            if (doc.Manifest != null && doc.Manifest.Count is < 1 or > CustomTablePack.MaximumEntries) throw Bad();
            if (doc.Schema is not (Schema or Legacy) || doc.Sha256!=Hash(doc.Schema+"\n"+doc.Payload.GetRawText()
                +(doc.Manifest == null ? "" : "\n"+JsonSerializer.Serialize(doc.Manifest,Options)))) throw Bad();
            // The first revision carried only field, label and type. Absent scale/unit migrate to 1 and "".
            if (doc.Schema==Legacy && (doc.Payload.ValueKind!=JsonValueKind.Object ||
                !doc.Payload.TryGetProperty("fields",out var fs) || fs.ValueKind!=JsonValueKind.Array ||
                fs.EnumerateArray().Any(f=>f.ValueKind!=JsonValueKind.Object ||
                    f.EnumerateObject().Any(p=>p.Name is not ("field" or "label" or "type"))))) throw Bad();
            if (doc.Payload.ValueKind != JsonValueKind.Object) throw Bad();
            bool includesLayout = doc.Payload.TryGetProperty("layout",out _);
            if (includesLayout && (doc.Schema == Legacy || doc.Manifest == null)) throw Bad();
            var clean = (doc.Payload.Deserialize<TtcPack>(Options) ?? throw Bad()).Checked();
            if (doc.Manifest == null && clean.Fields.Any(f => f.Pin != null)) throw Bad();
            if (doc.Manifest != null && clean.Integrity() != doc.Manifest) throw Bad();
            return clean;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or OverflowException)
        { throw Bad(); }
    }

    // The signer is supplied by the caller, never by the pack. Check the original
    // envelope (including legacy bytes) before normalization or migration.
    public static TtcPack DecodeSigned(ReadOnlySpan<byte> original, ReadOnlySpan<byte> signature, ECDsa trustedKey)
    {
        ArgumentNullException.ThrowIfNull(trustedKey);
        if (original.Length is 0 or >Limit || signature.Length != 2 * ((trustedKey.KeySize + 7) / 8))
            throw Bad();
        byte[] snapshot = original.ToArray();
        if (!trustedKey.VerifyData(snapshot, signature, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) throw Bad();
        return Decode(snapshot);
    }

    public static TtcPack ReadSigned(string path, ReadOnlySpan<byte> signature, ECDsa trustedKey) =>
        DecodeSigned(ReadEnvelope(path),signature,trustedKey);

    public static TtcPack Read(string path) => Decode(ReadEnvelope(path));

    static byte[] ReadEnvelope(string path)
    {
        using var file=File.OpenRead(ExportManifest.Target(path,false,reading:true,light:true));
        if (file.Length is <=0 or >Limit) throw Bad();
        var bytes=new byte[file.Length];
        file.ReadExactly(bytes);
        if (file.ReadByte()!=-1) throw Bad();
        return bytes;
    }

    public void Write(string path)
    {
        string dst=ExportManifest.Target(path,false,light:true);
        string tmp=Path.Combine(Path.GetDirectoryName(dst)!,Guid.NewGuid().ToString("N")+".ttc-pack");
        var data=Encode();
        using (var stream=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            try {stream.Write(data);stream.Flush(true);}
            catch {stream.Dispose();File.Delete(tmp);throw;}
        }
        try
        {
            if (!Read(tmp).Encode().SequenceEqual(data)) throw Bad();
            // Check both paths again after the I/O, including any reparse-point ancestors.
            ExportManifest.Target(tmp,false,reading:true,light:true);
            ExportManifest.Target(dst,false,light:true);
            File.Move(tmp,dst,true);
        }
        finally { File.Delete(tmp); }
    }

    // Detached display preview only. Even a valid file cannot authorize an edit, lock or application.
    public static string? PreviewCompanion(PackDefinition rule,EngineSnapshot baseline,
        EngineSnapshot current,string owner,string input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length>128 || baseline.ProcessId!=0 || current.ProcessId!=0 || !baseline.Complete || !current.Complete ||
            baseline.WatchOnly || current.WatchOnly || baseline.GenericReadOnly || current.GenericReadOnly ||
            baseline.StartTicks!=current.StartTicks || baseline.Engine!=current.Engine || baseline.Rule!=current.Rule ||
            string.IsNullOrWhiteSpace(owner) || rule.Links?.Companion is not {Length:>0} name || name==rule.Field ||
            baseline.Players.Where(p=>p.Identity==owner).Take(2).ToArray() is not [var before] ||
            current.Players.Where(p=>p.Identity==owner).Take(2).ToArray() is not [var after] || before.Slot!=after.Slot)
            return null;
        static EngineAttribute? Unique(EnginePlayer p,string key)=>p.Fields.Where(x=>x.Name==key).Take(2).ToArray() is [var x] &&
            x.CanTrialWrite && x.WriteUnavailableReason.Length==0 && !string.IsNullOrEmpty(x.StorageBinding) &&
            p.Fields.Count(y=>y.StorageBinding==x.StorageBinding)==1 ? x : null;
        if (Unique(before,rule.Field) is not { } a || Unique(before,name) is not { } b ||
            a!=Unique(after,rule.Field) || b!=Unique(after,name) || a.Type!=b.Type || a.Type!=rule.Type ||
            a.EditScale!=rule.EditScale || a.EditUnit!=rule.EditUnit || a.EditScale!=b.EditScale || a.EditUnit!=b.EditUnit ||
            string.IsNullOrEmpty(a.SourceObjectId) || a.SourceObjectId!=b.SourceObjectId) return null;
        var culture=System.Globalization.CultureInfo.InvariantCulture;
        static bool Number(string? value,out decimal n)=>decimal.TryParse(value,System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,out n);
        if (!Number(a.Value,out var x) || !Number(b.Value,out var y) ||
            !Number(EngineValueFormat.Raw(a,input),out var target)) return null;
        try
        {
            string value=(y+(target-x)).ToString(culture);
            return CustomTablePack.ValidValue(value,new("n","n",CustomTableBindingKind.EngineField,b.Type,""),
                allowEmpty:false) ? value : null;
        }
        catch(OverflowException) { return null; }
    }

    public PackMerge Preview(IReadOnlyList<CustomTableItem> local,TableMergePolicy policy)
    {
        if (Fields.Any(f => f?.Pin != null)) throw Bad(); // Never bind a relative location as an engine field.
        if (!Enum.IsDefined(policy) || local.Count>CustomTablePack.MaximumEntries) throw Bad();
        var copy=local.ToList();
        if (copy.Any(x => x?.Entry == null || x.Game == null || !double.IsFinite(x.Entry.EditScale) ||
            x.Entry.EditScale is < 1e-12 or > 1e12)) throw Bad();
        var indexes=new Dictionary<string,int>(StringComparer.Ordinal);
        for (int i=0;i<copy.Count;i++)
            if (copy[i].Entry.EngineField is { } k && !indexes.TryAdd(k,i)) throw Bad();
        int changed=0,skip=0;
        foreach (var f in Checked().Fields)
        {
            var incoming=Row(f);
            if (!indexes.TryGetValue(f.Field,out int n)) {copy.Add(new(incoming,Hint()));continue;}
            var (entry,game)=copy[n];
            if (game.EngineFamily!=Engine && Engine!="generic" && game.EngineFamily!="generic" ||
                game.VersionFingerprint.Length>0 && Fingerprint.Length>0 && game.VersionFingerprint!=Fingerprint) throw Bad();
            if (entry.ValueType != f.Type && policy == TableMergePolicy.OverwriteConflicts) throw Bad();
            if (policy==TableMergePolicy.AppendOnly) {skip++;continue;}
            if (policy==TableMergePolicy.KeepLocal)
            {
                if (entry.ValueType!=f.Type || entry.EditScale!=f.EditScale || entry.EditUnit!=f.EditUnit) {skip++;continue;}
                var prev=entry.Links ?? new();
                var names=new Dictionary<string,string>(f.Links!.Official!);
                if (prev.Official!=null) foreach(var kv in prev.Official) names[kv.Key]=kv.Value;
                var merged=new FieldLinks(prev.Companion=="" ? f.Links.Companion : prev.Companion,
                    prev.SaveKey=="" ? f.Links.SaveKey : prev.SaveKey,names.AsReadOnly());
                if (prev.Companion==merged.Companion && prev.SaveKey==merged.SaveKey &&
                    (prev.Official?.Count ?? 0)==names.Count) {skip++;continue;}
                copy[n]=new(entry with {Links=merged},game);
            }
            else
            {
                // A less specific pack cannot drop the local game's restriction.
                var scope=new CustomTableGameHint(game.ProcessName,Engine=="generic" ? game.EngineFamily : Engine)
                    {VersionFingerprint=Fingerprint.Length==0?game.VersionFingerprint:Fingerprint};
                copy[n]=new(incoming with {Id=entry.Id},scope);
            }
            changed++;
        }
        if (copy.Count>CustomTablePack.MaximumEntries || copy.Select(x=>x.Entry.Id).Distinct().Count()!=copy.Count) throw Bad();
        CheckGraph(copy.Where(x=>x.Entry.EngineField!=null).ToDictionary(x=>x.Entry.EngineField!,x=>x.Entry.Links?.Companion ?? ""));
        return new(Array.AsReadOnly(local.ToArray()),copy.AsReadOnly(),copy.Count-local.Count,changed,skip);
    }
}
