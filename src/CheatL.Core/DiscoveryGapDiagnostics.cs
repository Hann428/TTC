namespace CheatL.Core;

/// <summary>Recommendations from an existing snapshot. Never acquires a process or opens a save.</summary>
public static class DiscoveryGapDiagnostics
{
    public sealed record Card(string Action, string TextKey, string? NumberType = null);
    public sealed record Result(int Objects, int Fields, string State, IReadOnlyList<Card> Cards)
    {
        public bool RuntimeVerified => false;
    }

    public static Result Describe(EngineSnapshot? snapshot, bool editableSave, bool hasSaveCandidate,
        string? concept = null, RuntimePriorGuide? guide = null)
    {
        if (snapshot == null) return new(0, 0, "disconnected", []);
        int fields = snapshot.Players.Sum(p => p.Fields.Count);
        int objects = Math.Max(snapshot.Players.Count, snapshot.Discovery?.CollectedObjects ?? 0);
        bool waiting = !snapshot.Complete || snapshot.ReadRetryAvailable;
        if (!waiting && fields > 2 && string.IsNullOrEmpty(concept)) return new(objects, fields, "ready", []);
        string slug = RuntimePriorGuide.DemandSlug(concept) ?? concept ?? "general";
        string? hint = null;
        if (guide is not null && slug.Length <= 48)
            hint = guide.QueryActivationHints(slug).Select(x => HintKey(x.TriggerPattern)).FirstOrDefault(k => k != null);
        bool combat = slug is "health" or "stamina" or "shield" or "ammo";
        bool scene = snapshot.Engine.Contains("godot", StringComparison.OrdinalIgnoreCase) ||
                     snapshot.Engine.Contains("unity", StringComparison.OrdinalIgnoreCase);
        var cards = new List<Card> { new("try", hint ?? (combat ? "Advice.Play"
            : slug is "money" or "items_inventory" or "resources" ? "Advice.Change"
            : objects == 0 && scene ? "Gap.Scene" : objects == 0 ? "Advice.Play" : "Advice.Menu")) };
        if (editableSave || hasSaveCandidate)
            cards.Add(new("save", editableSave ? "Gap.Save" : "Gap.CheckSave"));
        cards.Add(new("scan", "Quick.Scan", slug is "money" or "items_inventory" or "ammo" ? "Int32" : "auto"));
        return new(objects, fields, waiting ? "waiting" : fields == 0 ? "empty" : fields <= 2 ? "sparse" : "requested",
            cards.AsReadOnly());
    }

    public static string? HintKey(string pattern) => pattern switch
    {
        "open_inventory_or_menu" => "Advice.Menu",
        "spend_or_gain_to_populate" => "Advice.Change",
        "enter_combat_or_hit_first" => "Advice.Play",
        "save_reload_refresh" => "Advice.Reload",
        "disable_in_cutscene_or_tutorial" => "Advice.Story",
        "display_value_vs_internal" => "Advice.Display",
        _ => null
    };
}
