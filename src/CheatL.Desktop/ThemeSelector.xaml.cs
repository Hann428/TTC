using System.Windows;
using System.Windows.Controls;

namespace CheatL.Desktop;

public partial class ThemeSelector : UserControl
{
    private bool syncingSelection;

    public ThemeSelector()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            WorkbenchTheme.Changed += SyncSelection;
            SyncSelection();
        };
        Unloaded += (_, _) => WorkbenchTheme.Changed -= SyncSelection;
    }

    private void SyncSelection()
    {
        syncingSelection = true;
        try
        {
            bool day = WorkbenchTheme.Current == WorkbenchAppearance.Day;
            DayOption.IsChecked = day;
            NightOption.IsChecked = !day;
        }
        finally
        {
            syncingSelection = false;
        }
    }

    private void Appearance_Checked(object sender, RoutedEventArgs e)
    {
        if (syncingSelection)
            return;

        var appearance = ReferenceEquals(sender, DayOption)
            ? WorkbenchAppearance.Day
            : WorkbenchAppearance.Night;
        WorkbenchTheme.Apply(appearance);
        (Application.Current as App)?.SaveAppearancePreference(appearance);
    }
}
