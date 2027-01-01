using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CheatL.Assistant;

namespace CheatL.Desktop;

public partial class LocalAiMenu : ContextMenu
{
    internal LocalAiMenu(LocalTierPresentation snapshot, HardwareTierRecommendation advice, bool adaptive, int? port)
    {
        InitializeComponent();
        MaxHeight = Math.Max(220, SystemParameters.WorkArea.Height - 32);
        var text = PanelLanguage.Current;
        var hw = advice.Hardware;
        string adapter = hw.HasDiscreteGpu && !string.IsNullOrWhiteSpace(hw.PrimaryGpuName)
            ? hw.PrimaryGpuName : text["Tier.NoGpu"];
        Hardware.Header = PanelLanguage.Message("Tier.Hardware", adapter, Math.Round(hw.TotalRamMb / 1024d), hw.LogicalCores);
        if (port.HasValue) Hardware.Tag = PanelLanguage.Message("Tier.Port", port);
        string recommendation = PanelLanguage.Message("Tier.Suggest", text[LocalTierPresentation.Title(advice.RecommendedTier)]);
        Hardware.ToolTip = recommendation;
        Auto.Tag = recommendation;
        Auto.IsChecked = adaptive;

        Configure(Light, LocalAiTier.Light3B, "Tier.Resources3", "Tier.Scan3");
        Configure(Enhanced, LocalAiTier.Enhanced7B, "Tier.Resources7", "Tier.Scan7");
        Off.Header = text["Tier.Off"];
        Off.IsChecked = snapshot.Active == LocalAiTier.ZeroModelT0;
        if (snapshot.Warning is { } warning)
        {
            Setup.Tag = text[warning];
            Setup.ToolTip = text["Health.Repair"];
        }
        if (Off.IsChecked) Off.Tag = PanelLanguage.Message("Tier.Current", text["Tier.Original"]);
        foreach (var item in Items.OfType<MenuItem>())
        {
            AutomationProperties.SetName(item, item.Tag is string subtitle
                ? $"{item.Header} · {subtitle}" : item.Header.ToString()!);
            if (item.ToolTip is string hint) AutomationProperties.SetHelpText(item, hint);
        }

        void Configure(MenuItem item, LocalAiTier tier, string resource, string scan)
        {
            string title = text[LocalTierPresentation.Title(tier)];
            item.IsChecked = tier == snapshot.Active;
            item.Header = item.IsChecked ? PanelLanguage.Message("Tier.Running", title) : title;
            string state = snapshot.Status(tier);
            var notes = new List<string> { text[state] };
            if (tier == advice.RecommendedTier) notes.Add(text["Tier.Recommended"]);
            if (state is "Tier.Installed" or "Tier.Missing" or "Tier.Unknown"
                && LocalHardwareAdvisor.ShouldForcePureCpuForTier(tier, hw))
                notes.Add(text["Tier.Cpu"]);
            item.Tag = string.Join(" · ", notes);
            item.ToolTip = string.Join(Environment.NewLine, text[resource], text["Tier.Memory"], text[scan]);
        }
    }
}
