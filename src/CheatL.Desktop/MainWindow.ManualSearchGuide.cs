using System.Windows;
using System.Windows.Controls;

namespace CheatL.Desktop;

public partial class MainWindow
{
    ManualSearchGuideWindow? manualSearchGuide;

    void ScanWorkbenchLayout_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ModeTabs))
            UpdateWorkbenchExtent();
    }

    async void Unchanged_Click(object sender, RoutedEventArgs e) => await Guard(() =>
        HandleDirectionalRefineAsync(CheatL.Core.ScanCompareMode.Unchanged, "数值未变", legacyIncreased: false, isUnchanged: true));

    void ManualSearchGuide_Click(object sender, RoutedEventArgs e)
    {
        if (manualSearchGuide is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var guide = new ManualSearchGuideWindow { Owner = this };
        manualSearchGuide = guide;
        guide.Closed += (_, _) => manualSearchGuide = null;
        guide.Show();
    }
}
