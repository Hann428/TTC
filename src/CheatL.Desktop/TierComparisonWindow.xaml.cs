using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CheatL.Assistant;

namespace CheatL.Desktop;

public partial class TierComparisonWindow : Window
{
    static readonly LocalAiTier[] Tiers = [LocalAiTier.ZeroModelT0, LocalAiTier.Light3B, LocalAiTier.Enhanced7B];
    static readonly string[] Rows = ["Quick", "Scan", "Save", "Chat", "Resources"];

    internal TierComparisonWindow(LocalTierPresentation snapshot)
    {
        InitializeComponent();
        // Keep the footer accessible on small work areas. Only the table scrolls.
        MaxWidth = Math.Max(MinWidth, SystemParameters.WorkArea.Width - 24);
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);
        RenderSnapshot(snapshot);
    }

    internal void RenderSnapshot(LocalTierPresentation snapshot)
    {
        Matrix.Children.Clear();
        Cell(0, 0, "Tier.Area");
        for (int r = 0; r < Rows.Length; r++) Cell(r + 1, 0, "Tier." + Rows[r]);
        for (int c = 1; c <= Tiers.Length; c++)
        {
            var tier = Tiers[c - 1];
            bool current = snapshot.Active == tier;
            string title = LocalTierPresentation.Title(tier);
            Cell(0, c, title, current, snapshot.Status(tier));
            for (int r = 0; r < Rows.Length; r++)
            {
                string key = "Tier." + Rows[r];
                string variant = c == 1 ? "T0" : Rows[r] is "Quick" or "Scan" or "Resources" ? (c == 2 ? "3" : "7") : "Model";
                Cell(r + 1, c, key + variant, current);
            }
        }
    }

    void Cell(int row, int column, string key, bool active = false, string? status = null)
    {
        bool header = row == 0;
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var cell = new Border
        {
            Child = panel, Padding = new Thickness(9, 5, 9, 5), Margin = new Thickness(1), MinHeight = 58,
            CornerRadius = new CornerRadius(header ? 6 : 3),
            BorderThickness = new Thickness(active && !header ? 3 : 0, 0, 0, 0)
        };
        cell.SetResourceReference(Border.BackgroundProperty, active && header ? "ThemeAccent" :
            active || column == 0 ? "ThemeSurface" : "ThemeRaised");
        cell.SetResourceReference(Border.BorderBrushProperty, "ThemeAccent");
        Grid.SetRow(cell, row);
        Grid.SetColumn(cell, column);
        Matrix.Children.Add(cell);

        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = header ? 15 : 13,
            FontWeight = header || column == 0 ? FontWeights.SemiBold : FontWeights.Normal
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, active && header ? "ThemeCanvas" : "ThemeText");
        if (active && header)
            PanelLanguage.Bind(text, TextBlock.TextProperty, "Tier.Current", new PanelLanguage.Fragment(key));
        else
            PanelLanguage.Bind(text, TextBlock.TextProperty, key);
        if (!header && column > 0)
            PanelLanguage.Bind(text, AutomationProperties.NameProperty, "Tier.Cell",
                new PanelLanguage.Fragment("Tier." + Rows[row - 1]),
                new PanelLanguage.Fragment(LocalTierPresentation.Title(Tiers[column - 1])),
                new PanelLanguage.Fragment(key));
        panel.Children.Add(text);
        if (status == null) return;
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 4, 0, 0) };
        detail.SetResourceReference(TextBlock.ForegroundProperty, active ? "ThemeCanvas" : "ThemeMuted");
        PanelLanguage.Bind(detail, TextBlock.TextProperty, status);
        panel.Children.Add(detail);
    }
}
