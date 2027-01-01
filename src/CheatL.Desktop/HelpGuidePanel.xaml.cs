using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;

namespace CheatL.Desktop;

public partial class HelpGuidePanel : UserControl
{
    bool compactCards;

    public event EventHandler? CopyRequested;
    public event EventHandler? ExportRequested;
    public event RoutedEventHandler? TutorialRequested;

    public event RoutedEventHandler? CompareTiersRequested;

    void CompareTiers_Click(object sender, RoutedEventArgs e) => CompareTiersRequested?.Invoke(this, e);

    public HelpGuidePanel() => InitializeComponent();

    public void SetDiagnosticStatus(string message) => DiagnosticStatus.Text = message;

    void GuideCards_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 680;
        if (!e.WidthChanged || compact == compactCards) return;
        compactCards = compact;
        StartCards.Columns = compact ? 1 : 2;

        // Actionable tutorials stay at the top (QuickStart -> ApiGuide -> Table + Feedback);
        // descriptive reference cards (QuickPanelCard, SaveCard) always sit at the bottom.
        if (compact)
        {
            SetCard(ApiGuideCard, 1, 0, 2);
            SetCard(TableCard, 2, 0, 2);
            SetCard(FeedbackCard, 3, 0, 2);
            SetCard(QuickPanelCard, 4, 0, 2);
            SetCard(SaveCard, 5, 0, 2);
        }
        else
        {
            SetCard(ApiGuideCard, 1, 0, 2);
            SetCard(TableCard, 2, 0, 1);
            SetCard(FeedbackCard, 2, 1, 1);
            SetCard(QuickPanelCard, 3, 0, 1);
            SetCard(SaveCard, 3, 1, 1);
        }
    }

    static void SetCard(FrameworkElement card, int row, int col, int span)
    {
        Grid.SetRow(card, row);
        Grid.SetColumn(card, col);
        Grid.SetColumnSpan(card, span);
        card.Margin = span == 2
            ? new Thickness(0, 0, 0, 8)
            : new Thickness(col == 1 ? 4 : 0, 0, col == 0 ? 4 : 0, 8);
    }

    void ExternalLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            if (e.Uri != null && (e.Uri.Scheme == Uri.UriSchemeHttps || e.Uri.Scheme == Uri.UriSchemeHttp))
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
        e.Handled = true;
    }

    void CopyDiagnostic_Click(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(this, EventArgs.Empty);
    void ExportDiagnostic_Click(object sender, RoutedEventArgs e) => ExportRequested?.Invoke(this, EventArgs.Empty);
    void OpenTutorial_Click(object sender, RoutedEventArgs e) => TutorialRequested?.Invoke(this, e);
}
