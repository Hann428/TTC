using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CheatL.Core.SaveFiles;

namespace CheatL.Core;

// Identity and display only. Do not persist a process id, address, value, binding, hotkey or lock state.
public sealed record PanelPreference(string Field, string Type, bool Pinned, bool Hidden, int Order, string Alias);

public sealed class TrainerPanelLayout
{
    const int MaxBytes = 1024 * 1024;
    const int MaxItems = 4096;
    readonly string file;
    readonly string fingerprint;
    sealed record Stored(string Fingerprint, PanelPreference[] Items, string Digest);
    static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false, MaxDepth = 5, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true
    };

    public TrainerPanelLayout(string directory, string fingerprint)
    {
        if (fingerprint is not { Length: 64 } || !fingerprint.All(char.IsAsciiHexDigit))
            throw new InvalidDataException();
        this.fingerprint = fingerprint.ToLowerInvariant();
        file = Path.Combine(Path.GetFullPath(directory), this.fingerprint + ".json");
    }

    public static bool Valid(PanelPreference p) => p != null && TtcPack.Name(p.Field)
        && p.Order is >= -1 and < MaxItems && p.Alias is { Length: <=48 }
        && (p.Alias.Length == 0 || TtcPack.Text(p.Alias))
        && p.Type is "Bool" or "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32"
            or "Int64" or "UInt64" or "Float32" or "Float64";

    internal static PanelPreference[] Normalize(IEnumerable<PanelPreference> preferences)
    {
        var items = preferences.Take(MaxItems + 1).ToArray();
        if (items.Length > MaxItems || items.Any(p => !Valid(p))
            || items.Select(p=>p.Field).Distinct(StringComparer.Ordinal).Count() != items.Length)
            throw new InvalidDataException();
        return items.OrderBy(p=>p.Field,StringComparer.Ordinal).ToArray();
    }

    public static PanelPreference[] Merge(IEnumerable<PanelPreference> local, IEnumerable<PanelPreference> incoming,
        TableMergePolicy policy)
    {
        if (!Enum.IsDefined(policy)) throw new InvalidDataException();
        var rows=Normalize(local).ToDictionary(p=>p.Field, StringComparer.Ordinal);
        foreach (var p in Normalize(incoming))
        {
            if (rows.TryAdd(p.Field, p)) continue;
            var old = rows[p.Field];
            if (old.Type != p.Type) throw new InvalidDataException();
            if (policy == TableMergePolicy.OverwriteConflicts) rows[p.Field]=p;
            else if (policy == TableMergePolicy.KeepLocal && old.Alias.Length == 0)
                rows[p.Field]=old with { Alias=p.Alias };
        }
        return Normalize(rows.Values);
    }

    string Digest(PanelPreference[] items) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { fingerprint, items },Options)));

    PanelPreference[] Read(string path)
    {
        SavePaths.CheckLinks(path);
        using var stream = File.OpenRead(path);
        if (stream.Length is <=0 or >MaxBytes) throw new InvalidDataException();
        byte[] raw = new byte[stream.Length];
        stream.ReadExactly(raw);
        if (stream.ReadByte()!=-1) throw new InvalidDataException();
        var data=JsonSerializer.Deserialize<Stored>(raw,Options) ?? throw new InvalidDataException();
        if (data.Fingerprint!=fingerprint || data.Items==null || data.Digest!=Digest(data.Items))
            throw new InvalidDataException();
        return Normalize(data.Items);
    }

    public PanelPreference[] Load(out bool recovered)
    {
        recovered = false;
        try { return Read(file); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            recovered=File.Exists(file) || File.Exists(file+".bak");
            if (recovered)
                try { return Read(file+".bak"); }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
            return [];
        }
    }

    public void Save(IEnumerable<PanelPreference> preferences)
    {
        var items=Normalize(preferences);
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(new Stored(fingerprint,items,Digest(items)), Options);
        if (bytes.Length > MaxBytes) throw new InvalidDataException();
        SavePaths.CheckLinks(file);
        SavePaths.CheckLinks(file+".bak");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string staged=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using (var output = new FileStream(staged,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            { output.Write(bytes); output.Flush(true); }
            if (!Read(staged).SequenceEqual(items)) throw new InvalidDataException();
            if (File.Exists(file))
            {
                bool healthy=true;
                try { Read(file); }
                catch (Exception e) when (e is JsonException or InvalidDataException) { healthy=false; }
                File.Replace(staged,file,healthy ? file+".bak" : null);
            }
            else File.Move(staged,file);
        }
        finally { File.Delete(staged); }
    }
}
