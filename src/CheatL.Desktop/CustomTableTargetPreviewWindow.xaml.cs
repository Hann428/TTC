using System.Windows;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class CustomTableTargetPreviewWindow : Window
{
    internal CustomTableTargetPreviewWindow(CustomTableTargetPreview preview)
    {
        InitializeComponent();
        PreviewStatus.Text = PanelLanguage.Message("TargetPrev.Summary", preview.Changes.Count, preview.Ambiguous, preview.Skipped);
        TargetChanges.ItemsSource = preview.Changes;
    }

    void Update_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
