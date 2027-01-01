using System.Globalization;

namespace CheatL.Core;

/// <summary>Review typed field evidence. Replay operates on immutable, disconnected snapshots only.</summary>
public sealed class EngineScalarReview
{
    static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
    public EngineAttribute Field { get; }
    public EngineAttribute? Companion { get; }
    public string DisplayValue { get; }
    readonly long generation;
    readonly string engine, owner, rule;
    readonly int slot;
    readonly bool sum, readOnly;

    EngineScalarReview(EngineSnapshot snapshot, EnginePlayer player, EngineAttribute field,
        EngineAttribute? companion, bool sum, string value)
    {
        generation=snapshot.StartTicks;
        rule=snapshot.Rule;
        readOnly=snapshot.WatchOnly || snapshot.GenericReadOnly;
        owner=player.Identity;
        slot=player.Slot;
        engine=snapshot.Engine;
        Field=field;
        Companion=companion;
        this.sum=sum;
        DisplayValue=value;
    }

    internal static bool AnonymousWorld(EngineAttribute f)
        => f.Structure?.Topology is "world" or "world_object" or "anonymous_world" &&
            (string.IsNullOrWhiteSpace(f.SourceObjectId) || Guid.TryParse(f.SourceObjectId,out _));

    // Reorder only matched positions. Comparing names pairwise inside a sort can produce
    // a non-transitive order. Preserve existing priorities and order for unrelated rows.
    internal static IReadOnlyList<TrainerFeature> Order(TrainerFeature[] features)
    {
        if (features.Length<2) return features;
        if (features.Any(x=>AnonymousWorld(x.Modes[0])))
            features=features.OrderBy(f=>AnonymousWorld(f.Modes[0])).ToArray();
        Dictionary<(string?,string?,string), (List<int> positions,List<TrainerFeature> current,List<TrainerFeature> max)>? groups=null;
        for (int i=0;i<features.Length;i++)
        {
            var f=features[i].Modes[0];
            var path=f.Name.AsSpan();
            bool compound=path.EndsWith(".CurrentValue",StringComparison.Ordinal)
                && f.Structure?.StorageKind=="FGameplayAttributeData";
            if (compound) path=path[..^".CurrentValue".Length];
            int start=path.LastIndexOf('.')+1;
            var member=path[start..];
            bool current=member.StartsWith("Current",StringComparison.OrdinalIgnoreCase);
            if (!current && !member.StartsWith("Max",StringComparison.OrdinalIgnoreCase)) continue;
            var stem=member[(current?7:3)..];
            if (stem.IsEmpty || stem[0] is '#' or '@') continue;
            bool unreal=compound || f.Structure?.StorageKind=="UnrealScalar";
            // UE supplies an explicit attribute set. Keep all its currents ahead of all
            // capacities. For other adapters only match identical property stems.
            var key=(f.SourceObjectId,f.Structure?.OwnerClassToken,
                unreal ? "ue:"+path[..start].ToString() : string.Concat(path[..start],stem));
            groups??=new();
            if (!groups.TryGetValue(key,out var group)) groups.Add(key,group=([],[],[]));
            group.positions.Add(i);
            (current?group.current:group.max).Add(features[i]);
        }
        if (groups!=null)
            foreach(var group in groups.Values)
            {
                if (group.current.Count==0 || group.max.Count==0) continue;
                int index=0;
                foreach(var f in group.current.Concat(group.max)) features[group.positions[index++]]=f;
            }
        return features;
    }

    // Only explicit adapter evidence may designate a pair. Name proximity alone is insufficient.
    static bool Valid(EngineAttribute f) => f.Structure is { StorageKind.Length:>0, SupersededByPair:false }
        && !string.IsNullOrWhiteSpace(f.SourceObjectId) && !string.IsNullOrWhiteSpace(f.StorageBinding)
        && f.Name is {Length:>0 and <=1024} && !f.Name.Any(char.IsControl)
        && TrainerCatalog.HasScalarReading(f) && f.Value.Length<=96
        && Number(f.Type,f.Value,out _);

    static bool Number(string type,string raw,out string canonical)
    {
        canonical="";
        if (string.IsNullOrWhiteSpace(raw) || raw.Length>96 || raw.Any(char.IsControl) || raw.Trim()!=raw) return false;
        if (type=="Bool")
        {
            if (!bool.TryParse(raw,out bool flag)) return false;
            canonical=flag?"true":"false";
            return true;
        }
        if (type is "Float32" or "Float64")
        {
            if (!double.TryParse(raw,NumberStyles.Float,Inv,out var d) || !double.IsFinite(d)) return false;
            if (d==0 && raw.TakeWhile(c=>c is not ('e' or 'E')).Any(c=>c is >= '1' and <= '9')) return false;
            if (type=="Float32" && (!float.IsFinite((float)d) || (float)d==0 && d!=0)) return false;
            canonical=type=="Float32" ? ((float)d).ToString("R",Inv) : d.ToString("R",Inv);
            return true;
        }
        if (type is "UInt32" or "UInt64" && raw[0]=='-') return false;
        if (!decimal.TryParse(raw,NumberStyles.AllowLeadingSign,Inv,out var value)) return false;
        bool valid=type switch
        {
            "UInt32"=>value is >=0 and <=uint.MaxValue,
            "UInt64"=>value is >=0 and <=ulong.MaxValue,
            "Int32"=>value is >=int.MinValue and <=int.MaxValue,
            "Int64"=>value is >=long.MinValue and <=long.MaxValue,
            _=>false
        };
        if (valid) canonical=value.ToString(Inv);
        return valid;
    }

    public static IReadOnlyList<EngineScalarReview> Discover(EngineSnapshot snapshot,string identity)
    {
        if (snapshot.ProcessId!=0 || !snapshot.Complete || string.IsNullOrWhiteSpace(identity) ||
            snapshot.Players.Where(p=>p.Identity==identity).Take(2).ToArray() is not [var player] ||
            player.Fields.Count>100000) return [];
        var fields=player.Fields.ToLookup(f=>f.Name,StringComparer.Ordinal);
        var bindings=player.Fields.ToLookup(f=>f.StorageBinding,StringComparer.Ordinal);
        bool Single(EngineAttribute f) => Valid(f) && fields[f.Name].Count()==1 && bindings[f.StorageBinding].Count()==1;
        var reviews=new List<EngineScalarReview>();
        foreach(var field in player.Fields)
        {
            if (!Single(field)) continue;
            string kind=field.Structure!.StorageKind;
            string display=field.Value;
            bool total=kind=="BaseBonus";
            EngineAttribute? companion=null;
            if (total || kind=="FGameplayAttributeData")
            {
                if (total ? snapshot.Engine!="Native PE" || field.Type is not ("Int32" or "Int64" or "UInt32" or "UInt64")
                    : snapshot.Engine is not ("Unreal 4" or "Unreal 5") || field.Type!="Float32") continue;
                var suffix=total?".Base":".CurrentValue";
                if (!field.Name.EndsWith(suffix,StringComparison.Ordinal) || field.Name.Length<=suffix.Length) continue;
                var other=field.Name[..^suffix.Length]+(total?".Bonus":".BaseValue");
                if (fields[other].Take(2).ToArray() is not [var sibling] || !Single(sibling) ||
                    field.SourceObjectId!=sibling.SourceObjectId || field.Structure!=sibling.Structure ||
                    !double.IsFinite(field.EditScale) || field.EditScale<=0 ||
                    field.EditScale!=sibling.EditScale || field.EditUnit!=sibling.EditUnit ||
                    field.Type!=sibling.Type || field.ReferenceObjectId!=sibling.ReferenceObjectId) continue;
                companion=sibling;
                if (total && !Number(field.Type,(decimal.Parse(field.Value,Inv)+decimal.Parse(sibling.Value,Inv))
                    .ToString(Inv),out display)) continue;
            }
            else if (snapshot.Engine is "Godot 3" or "Godot 4")
            {
                if (field.Type is not ("Int64" or "Float64" or "Bool") ||
                    kind!="Dictionary:"+field.Type && kind!="Resource:"+field.Type ||
                    EngineFieldNames.SemanticPath(field.Name) is not {Length:>0} key ||
                    key.Split('.').Any(k=>k.Length==0 || k.Any(c=>!char.IsLetterOrDigit(c) && c!='_'))) continue;
            }
            else if (snapshot.Engine is "Unreal 4" or "Unreal 5")
            {
                if (kind!="UnrealScalar") continue;
            }
            else if (snapshot.Engine!="Native PE" || kind is not ("RTTI" or "Global")) continue;
            reviews.Add(new(snapshot,player,field,companion,total,display));
        }
        var byName=reviews.ToDictionary(r=>r.Field.Name,StringComparer.Ordinal);
        return Order(reviews.Select(r=>new TrainerFeature(r.Field.Name,"",0,[r.Field])).ToArray())
            .Select(f=>byName[f.Key]).ToArray();
    }

    // Model an explicit edit in managed memory. No process access, pointers or live write callbacks.
    // Copy both members, then rediscover and verify before publishing the replacement.
    public bool TryReplay(EngineSnapshot current, string target, out EngineSnapshot updated)
    {
        updated=current;
        if (readOnly || current.ProcessId!=0 || current.StartTicks!=generation ||
            current.Engine!=engine || current.Rule!=rule ||
            !current.Complete || current.WatchOnly || current.GenericReadOnly ||
            !Number(Field.Type,target,out var value)) return false;
        var fresh=Discover(current,owner).SingleOrDefault(r=>r.Field.Name==Field.Name);
        if (fresh==null || fresh.slot!=slot || fresh.Field!=Field || fresh.Companion!=Companion ||
            !TrainerCatalog.CanApply(current,Field) || Field.WriteUnavailableReason.Length>0 ||
            !sum && Companion!=null && (!TrainerCatalog.CanApply(current,Companion) || Companion.WriteUnavailableReason.Length>0))
            return false;
        string first=value;
        if (sum && !Number(Field.Type,(decimal.Parse(value,Inv)-decimal.Parse(Companion!.Value,Inv))
            .ToString(Inv),out first)) return false;
        var players=current.Players.ToArray();
        int at=Array.FindIndex(players,p=>p.Identity==owner);
        var fields=players[at].Fields.ToArray();
        for (int i=0;i<fields.Length;i++)
        {
            if (fields[i]==Field) fields[i]=fields[i] with {Value=first};
            else if (!sum && fields[i]==Companion) fields[i]=fields[i] with {Value=value};
        }
        players[at]=players[at] with {Fields=Array.AsReadOnly(fields)};
        var next=current with {Players=Array.AsReadOnly(players)};
        var read=Discover(next,owner).SingleOrDefault(r=>r.Field.Name==Field.Name);
        if (read==null || read.DisplayValue!=value ||
            (sum ? read.Companion!=Companion : Companion!=null && read.Companion?.Value!=value)) return false;
        updated=next;
        return true;
    }
}
