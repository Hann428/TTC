// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;

namespace CheatL.Core;

public enum PlayerAction
{
    Damage, Heal, Spend, Earn, Consume, Gain, UseSkill, Fire, Move, Accelerate
}

// The only identity available here is the one the existing snapshot has already published.
public sealed record ActionSample(int ProcessId, long StartTicks, string Engine, string Owner, int Slot,
    IReadOnlyList<EngineAttribute> Fields)
{
    public static ActionSample? Capture(EngineSnapshot? snapshot, IReadOnlySet<string>? history = null)
    {
        if (snapshot is not { Complete:true, WatchOnly:false, GenericReadOnly:false, Players:[var p] }
            || snapshot.StartTicks <= 0 || string.IsNullOrWhiteSpace(p.Identity) || snapshot.LockPulseOnly ||
            snapshot.WriteResult != null || snapshot.LockStatus?.Active == true || snapshot.WriteObservations?.Count > 0)
            return null;
        return new(snapshot.ProcessId,snapshot.StartTicks,snapshot.Engine,p.Identity,p.Slot,
            p.Fields.Where(f => history?.Contains(f.Name) != true).ToArray());
    }

    public bool SameOwner(ActionSample other) => StartTicks > 0 && !string.IsNullOrWhiteSpace(Owner)
        && ProcessId == other.ProcessId && StartTicks == other.StartTicks && Engine == other.Engine
        && Owner == other.Owner && Slot == other.Slot;

    internal Dictionary<string,EngineAttribute> Unique()
    {
        var index = new Dictionary<string,EngineAttribute>(StringComparer.Ordinal);
        var duplicate = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in Fields)
            if (!index.TryAdd(f.Name,f)) duplicate.Add(f.Name);
        foreach (var key in duplicate) index.Remove(key);
        return index;
    }
}

public sealed record ActionDelta(EngineAttribute Field, string Before, decimal Change, int Score);
public sealed record ActionComparison(IReadOnlyList<ActionDelta> Candidates, IReadOnlyList<EngineAttribute> Unchanged);

public static class ActionDeltaVerifier
{
    internal static bool SameField(EngineAttribute a, EngineAttribute b) =>
        a.Name == b.Name && a.Type == b.Type && a.StorageBinding == b.StorageBinding &&
        !string.IsNullOrWhiteSpace(a.StorageBinding) && a.ReferenceObjectId == b.ReferenceObjectId &&
        a.SourceObjectId == b.SourceObjectId && a.Structure == b.Structure &&
        a.EditScale == b.EditScale && a.EditUnit == b.EditUnit && a.EditScope == b.EditScope &&
        a.Meaning?.ConceptId == b.Meaning?.ConceptId && a.Meaning?.CalculationRole == b.Meaning?.CalculationRole;

    internal static bool Number(string raw, string type, out decimal n)
    {
        if (!decimal.TryParse(raw,NumberStyles.Float,CultureInfo.InvariantCulture,out n) || n < 0 ||
            n > 1_000_000_000_000_000_000m) return false;
        if (type is "Float32" or "Float64" or "Double" or "Single" or "Decimal") return true;
        if (decimal.Truncate(n)!=n) return false;
        return type switch
        {
            "Byte" => n <= byte.MaxValue, "SByte" => n <= sbyte.MaxValue,
            "UInt16" => n <= ushort.MaxValue, "Int16" => n <= short.MaxValue,
            "UInt32" => n <= uint.MaxValue, "Int32" => n <= int.MaxValue,
            "Int64" or "UInt64" => true, _ => false
        };
    }

    internal static bool Eligible(EngineAttribute field, out decimal number)
    {
        number = 0;
        if (!field.CanTrialWrite || !string.IsNullOrEmpty(field.WriteUnavailableReason) ||
            string.IsNullOrWhiteSpace(field.StorageBinding) || field.Name.Length is 0 or > 512 ||
            field.Structure?.SupersededByPair == true || !double.IsFinite(field.EditScale) || field.EditScale <= 0 ||
            field.Meaning?.CalculationRole is "timer" or "configuration" or "run_record" ||
            field.EditScope is "配置（高级）" or "游戏开关" || EngineFieldNames.IsPresentationHintNoise(field.Name) ||
            !Number(field.Value,field.Type,out number)) return false;
        foreach (string part in field.Name.Split('.',':','/','\\','+'))
        {
            string word = EngineFieldNames.GameplayToken(part);
            if (EngineFieldNames.IsNonLiveScope(part) || EngineFieldNames.IsActivity(word)
                || word is "x" or "y" or "z" or "time" or "tick" or "ticks" or "rotation" or "transform"
                || word.StartsWith("max", StringComparison.Ordinal) || word.EndsWith("max", StringComparison.Ordinal)
                || word.Contains("position") || word.Contains("timestamp") || word.Contains("coordinate")
                || word.StartsWith("animat") || word is "anim" or "animator" || word.Contains("cooldown") || word.Contains("frame")
                || word.Contains("regen") || word.Contains("capacity") || word.StartsWith("enemy")
                || word.StartsWith("npc") || word.StartsWith("monster")) return false;
        }
        return true;
    }

    static bool Cache(EngineAttribute f) => f.EditScope=="派生缓存" || f.Meaning?.CalculationRole=="total_cache"
        || EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(f.Name)).EndsWith("cache",StringComparison.Ordinal);

    // Qualified names are reduced only after filtering out limits, timers and presentation scopes.
    internal static string Role(EngineAttribute f)
    {
        string key = EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(f.Name));
        if (key.Length>5 && key.EndsWith("cache",StringComparison.Ordinal)) key=key[..^5];
        if (key is "" or "startmoney" or "mpstartmoney") return "";
        if (EngineFieldNames.ResourceClueForPath(f.Name) is { } clue)
        {
            if (clue.IsCapacity || f.Meaning is {Basis:"adapter_contract",ConceptId.Length:>0} meaning &&
                !clue.MatchesConcept(meaning.ConceptId)) return "";
            return clue.GenreTerm;
        }
        if (EngineFieldNames.ResourceClue(key) is {IsCapacity:false} alias) return alias.GenreTerm;
        if (key is "balance" or "wallet" or "currentmoney" or "currentgold" or "cash") return "currency";
        if (key is "movespeed" or "movementspeed" or "currentspeed" or "runspeed" or "walkspeed" or "speed")
            return "speed";
        if (key is "acceleration" or "currentacceleration") return "acceleration";
        if (key is "skillcharges" or "skilluses" or "abilitycharges") return "charges";
        if (key is "resource" or "resources" or "resourceamount" or "freeresourceamount" or "futureresourceamount"
            or "quantity" or "itemcount" or "materials" or "supplies") return "resource";
        if (key is "shields" or "shieldpoints") return "shield";
        if (key is "ammocount" or "bullets") return "ammo";
        if (key is "price" or "id" or "index") return "";
        if (f.Meaning is {Basis:"adapter_contract"} m)
            return m.ConceptId switch
            {
                "M-0003" or "M-0232" => "health", "M-0064" => "currency", "M-0235" => "shield",
                "M-0008" => "mana", "M-0009" => "ammo", "M-0065" or "M-0045" => "resource", _ => ""
            };
        return "";
    }

    static bool Fits(PlayerAction action, string role) => action switch
    {
        PlayerAction.Damage or PlayerAction.Heal => role is "health" or "shield",
        PlayerAction.Spend or PlayerAction.Earn => role == "currency",
        PlayerAction.Consume or PlayerAction.Gain => role is "resource" or "stamina" or "energy" or "moves" ||
            EngineFieldNames.ResourceClue(role)?.ConceptId == "M-0065",
        PlayerAction.UseSkill => role is "mana" or "charges" or "stamina" or "energy",
        PlayerAction.Fire => role == "ammo",
        PlayerAction.Move => role == "speed",
        PlayerAction.Accelerate => role is "speed" or "acceleration",
        _ => false
    };

    public static ActionComparison Compare(ActionSample before, ActionSample after, PlayerAction action)
    {
        if (!before.SameOwner(after)) return new([],[]);
        var prior = before.Unique();
        var changed = new List<ActionDelta>();
        var flat = new List<(string Role,EngineAttribute Field)>();
        var supported = new HashSet<string>();
        bool increase = action is PlayerAction.Heal or PlayerAction.Earn or PlayerAction.Gain
            or PlayerAction.Move or PlayerAction.Accelerate;
        foreach (var (key,current) in after.Unique())
        {
            if (!prior.TryGetValue(key,out var old) || !SameField(old,current) ||
                !Eligible(old,out decimal a) || !Eligible(current,out decimal b)) continue;
            string role = Role(current);
            if (!Fits(action,role) || Role(old)!=role) continue;
            if (a == b) { flat.Add((role,current)); continue; }
            decimal delta = b-a;
            if (increase != (delta>0) || Math.Abs(delta) < .000001m) continue;
            decimal limit = role switch
            {
                "speed" or "acceleration" => 100_000, "ammo" or "charges" => 1_000_000,
                "health" or "shield" or "mana" => 1_000_000_000, _ => 1_000_000_000_000_000_000m
            };
            if (Math.Max(a,b)>limit || Cache(current) || current.ObservedSnapback) continue;
            int score = 72 + (current.Meaning?.CalculationRole is "current_state" or "quantity" ? 10 : 0)
                + (current.Meaning?.Basis=="adapter_contract" ? 7 : 0) + (!current.RevertProne ? 5 : 0)
                + (role is "health" or "ammo" or "currency" or "mana" ? 5 : 0);
            changed.Add(new(current,old.Value,delta,score));
            supported.Add(role);
        }
        return new(changed.OrderByDescending(c=>c.Score).ThenBy(c=>c.Field.Name,StringComparer.Ordinal).ToArray(),
            flat.Where(x=>supported.Contains(x.Role)).Select(x=>x.Field).OrderBy(f=>f.Name,StringComparer.Ordinal).ToArray());
    }
}

// Local presentation only. Confirming a delta never grants editing rights or writes feedback to disk.
public sealed class ActionEvidenceSession
{
    readonly Dictionary<string,(EngineAttribute Field,int Weight)> evidence = new(StringComparer.Ordinal);
    ActionSample? owner;
    public bool HasEvidence => evidence.Count>0;
    public void Clear() { evidence.Clear(); owner=null; }
    public void Observe(ActionSample? current)
    {
        if (current==null || owner==null || !owner.SameOwner(current)) { Clear(); return; }
        if (evidence.Count==0) return;
        var index = current.Unique();
        foreach (var (name,item) in evidence.ToArray())
            if (!index.TryGetValue(name,out var field) || !ActionDeltaVerifier.SameField(item.Field,field) ||
                !ActionDeltaVerifier.Eligible(field,out _) || field.ObservedSnapback) evidence.Remove(name);
    }

    public bool Confirm(ActionSample before,ActionSample after,PlayerAction action,EngineAttribute selected,ActionSample latest)
    {
        Observe(latest);
        if (!after.SameOwner(latest)) return false;
        var result=ActionDeltaVerifier.Compare(before,after,action);
        if (!result.Candidates.Any(c=>c.Field==selected) || !latest.Unique().TryGetValue(selected.Name,out var field)
            || !ActionDeltaVerifier.SameField(selected,field) || !ActionDeltaVerifier.Eligible(field,out _)
            || field.ObservedSnapback) return false;
        owner=latest with { Fields=[] };
        foreach (var f in result.Unchanged)
            if (ActionDeltaVerifier.Role(f)==ActionDeltaVerifier.Role(field) && Weight(f)<=0) evidence[f.Name]=(f,-1);
        evidence[field.Name]=(field,1);
        Observe(latest);
        return true;
    }

    public int Weight(EngineAttribute field) =>
        evidence.TryGetValue(field.Name,out var e) && ActionDeltaVerifier.SameField(e.Field,field) ? e.Weight : 0;
}
