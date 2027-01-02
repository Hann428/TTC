using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MemoryPreviewWindow : Window
{
    readonly Func<Scanner?> getScanner;
    MemoryContextSnapshot? lastSnapshot;
    ulong currentAddress;

    public MemoryPreviewWindow(Scanner scanner, ulong initialAddress, bool focusDisasm = false)
        : this(() => scanner, initialAddress, focusDisasm)
    {
        ArgumentNullException.ThrowIfNull(scanner);
    }

    public MemoryPreviewWindow(Func<Scanner?> getScanner, ulong initialAddress, bool focusDisasm = false)
    {
        this.getScanner = getScanner ?? throw new ArgumentNullException(nameof(getScanner));
        InitializeComponent();
        if (focusDisasm) ViewTabs.SelectedIndex = 1;
        if (initialAddress >= 0x10000UL)
        {
            AddressBox.Text = $"0x{initialAddress:X}";
            LoadAddress(initialAddress);
        }
    }

    void ClearSnapshot(string message)
    {
        lastSnapshot = null;
        HexGrid.ItemsSource = null;
        DisasmGrid.ItemsSource = null;
        CopyTabButton.IsEnabled = false;
        DecodeBarText.Text = PanelLanguage.Current["MemView.DecodeHint"];
        SummaryText.Text = message;
    }

    void LoadAddress(ulong address)
    {
        try
        {
            var scanner = getScanner();
            if (scanner == null || !scanner.Memory.IsAlive)
            {
                ClearSnapshot("目标进程已退出或已断开连接，已清空旧预览。");
                return;
            }
            var snapshot = MemoryContextInspector.Inspect(scanner.Memory, address);
            if (!snapshot.Readable)
            {
                ClearSnapshot(snapshot.Summary);
                return;
            }
            currentAddress = address;
            lastSnapshot = snapshot;
            SummaryText.Text = snapshot.Summary;
            HexGrid.ItemsSource = snapshot.HexLines;
            DisasmGrid.ItemsSource = snapshot.DisasmLines;
            CopyTabButton.IsEnabled = true;
            var targetRow = snapshot.HexLines.FirstOrDefault(h => h.IsTargetRow) ?? snapshot.HexLines.FirstOrDefault();
            if (targetRow != null)
                UpdateDecodeBar(targetRow);
        }
        catch (ObjectDisposedException)
        {
            ClearSnapshot("会话已关闭或已切换进程，请重新连接后刷新。");
        }
        catch (InvalidOperationException ex)
        {
            ClearSnapshot(ex.Message);
        }
    }

    void RefreshFromInput()
    {
        string expr = AddressBox.Text.Trim();
        if (expr.Length == 0)
        {
            ClearSnapshot("请输入要查看的地址或 模块+偏移 表达式。");
            return;
        }
        try
        {
            var scanner = getScanner();
            if (scanner == null || !scanner.Memory.IsAlive)
            {
                ClearSnapshot("目标进程已退出或已断开连接，已清空旧预览。");
                return;
            }
            var preview = scanner.ResolveManualAddress(expr, null, NumberKind.Byte);
            if (!preview.Valid)
            {
                ClearSnapshot(preview.Error);
                return;
            }
            LoadAddress(preview.ResolvedAddress);
        }
        catch (ObjectDisposedException)
        {
            ClearSnapshot("会话已关闭或已切换进程，请重新连接后刷新。");
        }
        catch (InvalidOperationException ex)
        {
            ClearSnapshot(ex.Message);
        }
    }

    void StepPage(long delta)
    {
        if (currentAddress < 0x10000UL)
        {
            RefreshFromInput();
            return;
        }
        ulong next = delta < 0
            ? (currentAddress > (ulong)(-delta) + 0x10000UL ? currentAddress - (ulong)(-delta) : 0x10000UL)
            : currentAddress + (ulong)delta;
        AddressBox.Text = $"0x{next:X}";
        LoadAddress(next);
    }

    void PrevPage_Click(object sender, RoutedEventArgs e) => StepPage(-0x100);
    void NextPage_Click(object sender, RoutedEventArgs e) => StepPage(0x100);

    void HexGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HexGrid.SelectedItem is MemoryHexLine row)
            UpdateDecodeBar(row);
    }

    void UpdateDecodeBar(MemoryHexLine row)
    {
        var bytes = ParseHexRowBytes(row.HexBytes);
        if (bytes.Length == 0)
        {
            DecodeBarText.Text = PanelLanguage.Current["MemView.DecodeHint"];
            return;
        }
        var parts = new List<string>(8) { $"@ {row.AddressHex}" };
        parts.Add($"Byte={bytes[0]}");
        if (bytes.Length >= 2)
            parts.Add($"Int16={BinaryPrimitives.ReadInt16LittleEndian(bytes)} / UInt16={BinaryPrimitives.ReadUInt16LittleEndian(bytes)}");
        if (bytes.Length >= 4)
        {
            int i32 = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            float f32 = BinaryPrimitives.ReadSingleLittleEndian(bytes);
            parts.Add($"Int32={i32}");
            parts.Add(float.IsFinite(f32) ? $"Float={f32:G7}" : "Float=NaN/Inf");
        }
        if (bytes.Length >= 8)
        {
            long i64 = BinaryPrimitives.ReadInt64LittleEndian(bytes);
            double f64 = BinaryPrimitives.ReadDoubleLittleEndian(bytes);
            parts.Add($"Int64={i64}");
            parts.Add(double.IsFinite(f64) ? $"Double={f64:G10}" : "Double=NaN/Inf");
        }
        DecodeBarText.Text = string.Join("  |  ", parts);
    }

    static byte[] ParseHexRowBytes(string hexLine)
    {
        if (string.IsNullOrWhiteSpace(hexLine)) return [];
        var tokens = hexLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var result = new List<byte>(tokens.Length);
        foreach (string token in tokens)
        {
            if (token.Length == 2 && byte.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                result.Add(b);
        }
        return result.ToArray();
    }

    void GoRefresh_Click(object sender, RoutedEventArgs e) => RefreshFromInput();

    void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) RefreshFromInput();
    }

    void CopyTab_Click(object sender, RoutedEventArgs e)
    {
        if (lastSnapshot is not { Readable: true }) return;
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
