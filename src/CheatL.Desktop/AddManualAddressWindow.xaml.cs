using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class AddManualAddressWindow : Window
{
    readonly Scanner scanner;

    public string? CreatedCandidateId { get; private set; }
    public string CreatedLabel { get; private set; } = "";

    public AddManualAddressWindow(Scanner scanner)
    {
        this.scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        InitializeComponent();
        Loaded += (_, _) => ExprBox.Focus();
    }

    NumberKind SelectedKind() => (TypeBox.SelectedItem as ComboBoxItem)?.Tag switch
    {
        "Float32" => NumberKind.Float32,
        "Float64" => NumberKind.Float64,
        "Int64" => NumberKind.Int64,
        "Int16" => NumberKind.Int16,
        "UInt16" => NumberKind.UInt16,
        "Byte" => NumberKind.Byte,
        _ => NumberKind.Int32
    };

    bool TryPreview(out List<long> offsets, out ManualAddressPreview preview)
    {
        offsets = [];
        preview = new(false, 0, "", "", "");
        if (!Scanner.TryParsePointerOffsetList(OffsetsBox.Text, out offsets, out string offsetErr))
        {
            ShowError(offsetErr);
            return false;
        }
        preview = scanner.ResolveManualAddress(ExprBox.Text, offsets, SelectedKind());
        if (!preview.Valid)
        {
            ShowError(preview.Error);
            return false;
        }
        PreviewText.Foreground = (Brush?)TryFindResource("ThemeGood") ?? Brushes.SeaGreen;
        PreviewText.Text = string.Format(PanelLanguage.Current["ManualAddr.PreviewOk"], preview.Summary, preview.CurrentValue);
        return true;
    }

    void ShowError(string message)
    {
        PreviewText.Foreground = (Brush?)TryFindResource("ThemeWarn") ?? Brushes.OrangeRed;
        PreviewText.Text = message;
    }

    void TestRead_Click(object sender, RoutedEventArgs e)
    {
        TryPreview(out _, out _);
    }

    void AddConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (!TryPreview(out var offsets, out _)) return;
        try
        {
            string label = NameBox.Text.Trim();
            CreatedCandidateId = scanner.AddManualAddressCandidate(ExprBox.Text, offsets, SelectedKind(), label);
            CreatedLabel = label;
            DialogResult = true;
            Close();
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
        {
            ShowError(ex.Message);
        }
    }
}
