// SPDX-License-Identifier: GPL-3.0-or-later
using static CheatL.Core.ActionDeltaVerifier;

namespace CheatL.Core;

public sealed record NeighborSuggestion(EngineAttribute Field, int Score, decimal RelativeScale);

/// <summary>Compares existing rows only. A matching number cannot prove that a field controls the game.</summary>
public static class SnapbackNeighborAdvisor
{
    static readonly decimal[] Factors = [1,10,25,100];

    static string Container(string name)
    {
        int split = name.LastIndexOfAny(['.',':','/','\\','+']);
        return split<=0 ? "" : name[..split];
    }

    static bool SameGroup(EngineAttribute source,EngineAttribute other,out bool adjacent)
    {
        string left=Container(source.Name);
        string right=Container(other.Name);
        adjacent=left.Length!=0 && left==right;
        if (source.SourceObjectId!=other.SourceObjectId || source.ReferenceObjectId!=other.ReferenceObjectId)
            return false;
        // Never bridge two indexed entities merely because both have the same owning player.
        if (!adjacent && (left.Contains('[') || right.Contains('['))) return false;
        return adjacent || !string.IsNullOrWhiteSpace(source.SourceObjectId)
            || !string.IsNullOrWhiteSpace(source.ReferenceObjectId);
    }

    static decimal Ratio(decimal before, decimal present)
    {
        if (before==present) return 1;
        if (before==0 || present==0) return 0;
        foreach (var factor in Factors)
        {
            if (before*factor==present) return factor;
            if (present*factor==before) return 1/factor;
        }
        return 0;
    }

    public static IReadOnlyList<NeighborSuggestion> Suggest(ActionSample prior, EngineAttribute applied,
        ActionSample now, bool markedIneffective=false)
    {
        if (!prior.SameOwner(now) || !prior.Unique().TryGetValue(applied.Name, out var original) ||
            original!=applied || !Eligible(applied,out decimal before)) return [];
        var fields = now.Unique();
        if (!fields.TryGetValue(applied.Name,out var source) ||
            !(source.ObservedSnapback || markedIneffective) || !Eligible(source,out _) ||
            !SameField(applied with {EditScope=source.ObservedSnapback ? source.EditScope : applied.EditScope},source))
            return [];
        var role=Role(source);
        if (role.Length==0 || role!=Role(applied)) return [];
        var found = new List<NeighborSuggestion>();
        foreach (var f in fields.Values)
        {
            if (f.StorageBinding==source.StorageBinding || f.ObservedSnapback || f.RevertProne ||
                f.EditScope=="派生缓存" || f.Meaning?.CalculationRole=="total_cache" ||
                !Eligible(f,out decimal value) || !SameGroup(source,f,out bool adjacent) || Role(f)!=role ||
                (source.EditUnit.Length>0 && f.EditUnit.Length>0 && source.EditUnit!=f.EditUnit)) continue;
            // Keep copper, wood and generic resources separate. Weak generic names require adjacent scope.
            if (role=="resource" && !adjacent) continue;
            decimal ratio=Ratio(before,value);
            if (ratio==0) continue;
            int score=60+(adjacent?12:0)+(ratio==1?15:7)+(f.Meaning?.CalculationRole=="source"?8:0);
            found.Add(new(f,score,ratio));
        }
        return found.OrderByDescending(x=>x.Score).ThenBy(x=>x.Field.Name,StringComparer.Ordinal)
            .DistinctBy(x=>x.Field.StorageBinding).Take(3).ToArray();
    }
}
