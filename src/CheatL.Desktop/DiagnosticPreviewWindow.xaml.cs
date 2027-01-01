using System.Windows;
using System.Windows.Controls;
using CheatL.Core.Diagnostics;

namespace CheatL.Desktop;

public partial class DiagnosticPreviewWindow : Window
{
    internal DiagnosticPreviewWindow(DiagnosticBundlePreview preview, bool export)
    {
        InitializeComponent();
        ConfirmButton.Content = export ? "继续保存 ZIP" : "复制简版诊断";
        Members.ItemsSource = preview.Members;
        Members.SelectedIndex = 0;
    }

    void Member_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Members.SelectedItem is not DiagnosticPreviewMember member) return;
        MemberText.Text = member.Text;
        MemberText.Select(0, 0);
        MemberText.ScrollToHome();
        MemberDigest.Text = $"{member.ByteCount:N0} 字节 · SHA-256 {member.Sha256}";
    }

    void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
