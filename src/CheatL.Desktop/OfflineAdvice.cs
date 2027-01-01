using CheatL.Core;
using System.Windows;
using System.Windows.Controls;

namespace CheatL.Desktop;

internal static class OfflineAdvice
{
    // Only locally translated keys can reach the screen. Never display raw notes from disk.
    internal static string? Key(string pattern) => DiscoveryGapDiagnostics.HintKey(pattern);

    internal static string Details(string slug, RuntimePriorGuide guide)
    {
        var demand = guide.QueryConceptDemand(slug);
        var tips = guide.QueryActivationHints(slug).Select(x => Key(x.TriggerPattern))
            .OfType<string>().Distinct().Take(6).Select(k => PanelLanguage.Current[k]);
        string text = string.Join("\n", tips);
        if (demand is { WandGames: >= 0, FlingGames: >= 0, XiuMasterGames: >= 0 })
            text = (text.Length > 0 ? text + "\n" : "") + PanelLanguage.Message("Advice.Sources",
                demand.WandGames, demand.FlingGames, demand.XiuMasterGames);
        return text.Length == 0 ? "" : PanelLanguage.Current["Advice.Offline"] + "\n" + text + "\n\n";
    }

    internal static void Bind(TextBlock target, IReadOnlyList<RuntimePriorGuide.ActivationHintEntry> hints)
    {
        var keys = hints.Select(h => Key(h.TriggerPattern)).OfType<string>().Distinct().Take(2).ToArray();
        target.Visibility = keys.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (keys.Length == 0) { target.Text = ""; return; }
        PanelLanguage.Bind(target, TextBlock.TextProperty, "Advice.Bar", new PanelLanguage.Fragment("Advice.Offline"),
            new PanelLanguage.Fragment(keys[0]), keys.Length == 2 ? new PanelLanguage.Fragment(keys[1]) : "");
    }
}
