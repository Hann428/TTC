using System.Text;
using System.Windows;
using System.Windows.Input;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MemoryPreviewWindow : Window
{
    readonly Scanner scanner;
    MemoryContextSnapshot? lastSnapshot;

    public MemoryPreviewWindow(Scanner scanner, ulong initialAddress, bool focusDisasm = false)
    {
        this.scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        InitializeComponent();
        if (focusDisasm) ViewTabs.SelectedIndex = 1;
        if (initialAddress >= 0x10000UL)
        {
            AddressBox.Text = $"0x{initialAddress:X}";
            LoadAddress(initialAddress);
        }
    }

    void LoadAddress(ulong address)
    {
        try
        {
            if (!scanner.Memory.IsAlive)
            {
                SummaryText.Text = "目标进程已退出或已断开连接。";
                return;
            }
            lastSnapshot = MemoryContextInspector.Inspect(scanner.Memory, address);
            SummaryText.Text = lastSnapshot.Summary;
            HexGrid.ItemsSource = lastSnapshot.HexLines;
            DisasmGrid.ItemsSource = lastSnapshot.DisasmLines;
        }
        catch (ObjectDisposedException)
        {
            SummaryText.Text = "会话已关闭或已切换进程，请重新打开预览窗口。";
        }
        catch (InvalidOperationException ex)
        {
            SummaryText.Text = ex.Message;
        }
    }

    void RefreshFromInput()
    {
        string expr = AddressBox.Text.Trim();
        if (expr.Length == 0) return;
        try
        {
            var preview = scanner.ResolveManualAddress(expr, null, NumberKind.Byte);
            if (!preview.Valid)
            {
                SummaryText.Text = preview.Error;
                return;
            }
            LoadAddress(preview.ResolvedAddress);
        }
        catch (ObjectDisposedException)
        {
            SummaryText.Text = "会话已关闭或已切换进程，请重新打开预览窗口。";
        }
        catch (InvalidOperationException ex)
        {
            SummaryText.Text = ex.Message;
        }
    }

    void GoRefresh_Click(object sender, RoutedEventArgs e) => RefreshFromInput();

    void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) RefreshFromInput();
    }

    void CopyTab_Click(object sender, RoutedEventArgs e)
    {
        if (lastSnapshot == null) return;
        var sb = new StringBuilder();
        if (ViewTabs.SelectedIndex == 0)
        {
            foreach (var h in lastSnapshot.HexLines)
                sb.AppendLine($"{h.AddressHex}  {h.HexBytes,-48}  {h.Ascii}");
        }
        else
        {
            foreach (var d in lastSnapshot.DisasmLines)
                sb.AppendLine($"{d.AddressLabel,-26}  {d.BytesHex,-20}  {d.Instruction}");
        }
        if (sb.Length > 0)
        {
            try
            {
                Clipboard.SetText(sb.ToString());
                SummaryText.Text = lastSnapshot.Summary + "（已复制到剪贴板）";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                SummaryText.Text = lastSnapshot.Summary + "（剪贴板暂不可用，请稍后重试）";
            }
        }
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
