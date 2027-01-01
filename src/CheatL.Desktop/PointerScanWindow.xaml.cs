using System.Globalization;
using System.IO;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class PointerScanWindow : Window
{
    sealed record PointerRow(PointerChainResult Chain)
    {
        public int Depth => Chain.Offsets.Length;
        public string BaseExpression => Chain.BaseExpression;
        public string OffsetChainText => Chain.OffsetChainText;
        public string FullExpression => Chain.FullExpression;
    }

    readonly Scanner scanner;
    readonly NumberKind defaultKind;
    readonly string defaultLabel;
    readonly Func<PointerChainResult, NumberKind, string, Task<(bool Ok, string Status)>> onAddChain;
    IReadOnlyList<PointerChainResult> currentChains = [];
    CancellationTokenSource? scanCts;
    bool windowClosed;
    bool scanBusy;

    public PointerScanWindow(
        Scanner scanner,
        ulong initialTargetAddress,
        NumberKind defaultKind,
        string defaultLabel,
        Func<PointerChainResult, NumberKind, string, Task<(bool Ok, string Status)>> onAddChain, Func<string?>? fingerprint = null)
    {
        this.fingerprint = fingerprint;
        this.scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        this.defaultKind = defaultKind;
        this.defaultLabel = defaultLabel;
        this.onAddChain = onAddChain ?? throw new ArgumentNullException(nameof(onAddChain));
        InitializeComponent();
        if (initialTargetAddress >= 0x10000UL)
            TargetAddrBox.Text = $"0x{initialTargetAddress:X}";
        Closed += (_, _) =>
        {
            windowClosed = true;
            scanCts?.Cancel();
            scanCts?.Dispose();
            scanCts = null;
        };
    }

    void SetStatus(string key, params object?[] values) =>
        PanelLanguage.Bind(StatusText, TextBlock.TextProperty, key, values);

    bool TryParseTargetAddress(out ulong addr)
    {
        string s = TargetAddrBox.Text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out addr) && addr >= 0x10000UL;
    }

    int SelectedMaxDepth() => (MaxDepthBox.SelectedItem as ComboBoxItem)?.Tag switch
    {
        "1" => 1,
        "2" => 2,
        _ => 3
    };

    int SelectedMaxOffset() => (MaxOffsetBox.SelectedItem as ComboBoxItem)?.Tag switch
    {
        "1024" => 0x400,
        "8192" => 0x2000,
        _ => 0x1000
    };

    async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (windowClosed || scanBusy || addingBusy) return;
        if (!TryParseTargetAddress(out ulong target))
        {
            SetStatus("Pin.Invalid");
            return;
        }
        scanCts?.Cancel();
        scanCts?.Dispose();
        scanCts = new CancellationTokenSource();
        var token = scanCts.Token;

        scanBusy = true;
        ScanButton.IsEnabled = false;
        RescanButton.IsEnabled = false;
        AddToTtcButton.IsEnabled = false;
        RefreshPackButtons();
        SetStatus("PtrScan.Scanning");

        var options = new PointerScanOptions(MaxDepth: SelectedMaxDepth(), MaxOffset: SelectedMaxOffset());
        try
        {
            if (!scanner.Memory.IsAlive)
            {
                SetStatus("Pin.Closed");
                return;
            }
            var found = await Task.Run(() => PointerScanner.Scan(scanner.Memory, target, options, cancellationToken: token), token);
            if (windowClosed) return;
            token.ThrowIfCancellationRequested();
            ResultsGrid.Items.SortDescriptions.Clear();
            imported = null;
            currentChains = found;
            ResultsGrid.ItemsSource = found.Select(c => new PointerRow(c)).ToArray();
            if (found.Count == 0) SetStatus("PtrScan.None");
            else SetStatus("PtrScan.Done", found.Count);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException)
        {
            if (!windowClosed) SetStatus("Pin.Closed");
        }
        catch (Exception)
        {
            if (!windowClosed) SetStatus("Pin.Recheck");
        }
        finally
        {
            scanBusy = false;
            if (!windowClosed)
            {
                ScanButton.IsEnabled = !addingBusy;
                RescanButton.IsEnabled = !addingBusy && currentChains.Count > 0;
                AddToTtcButton.IsEnabled = !addingBusy && ResultsGrid.SelectedItem is PointerRow;
                RefreshPackButtons();
            }
        }
    }

    async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (windowClosed || scanBusy || addingBusy || currentChains.Count == 0) return;
        if (!TryParseTargetAddress(out ulong newTarget))
        {
            SetStatus("Pin.Invalid");
            return;
        }
        int before = currentChains.Count;
        scanBusy = true;
        ScanButton.IsEnabled = false;
        RescanButton.IsEnabled = false;
        AddToTtcButton.IsEnabled = false;
        RefreshPackButtons();
        try
        {
            if (!scanner.Memory.IsAlive)
            {
                SetStatus("Pin.Closed");
                return;
            }
            var prev = currentChains;
            scanCts?.Cancel();
            scanCts?.Dispose();
            scanCts = new CancellationTokenSource();
            var token = scanCts.Token;
            var survivors = await Task.Run(() => PointerScanner.Rescan(scanner.Memory, prev, newTarget, token), token);
            if (windowClosed) return;
            token.ThrowIfCancellationRequested();
            ResultsGrid.Items.SortDescriptions.Clear();
            currentChains = survivors;
            ResultsGrid.ItemsSource = survivors.Select(c => new PointerRow(c)).ToArray();
            SetStatus("PtrScan.RescanDone", survivors.Count, before);
        }
        catch (OperationCanceledException)
        {
            if (!windowClosed) SetStatus("Pin.Cancel");
        }
        catch (ObjectDisposedException)
        {
            if (!windowClosed) SetStatus("Pin.Closed");
        }
        catch (Exception)
        {
            if (!windowClosed) SetStatus("Pin.Recheck");
        }
        finally
        {
            scanBusy = false;
            if (!windowClosed)
            {
                ScanButton.IsEnabled = !addingBusy;
                RescanButton.IsEnabled = !addingBusy && currentChains.Count > 0;
                AddToTtcButton.IsEnabled = !addingBusy && ResultsGrid.SelectedItem is PointerRow;
                RefreshPackButtons();
            }
        }
    }

    readonly Func<string?>? fingerprint;
    PointerRow? savedSelection;
    string? pinFingerprint;
    (NumberKind Kind, string Label, string Fingerprint)? imported;

    internal void PreviewPack(TtcPack pack)
    {
        if (windowClosed || scanBusy || addingBusy) throw new InvalidOperationException();
        var binding = QuickPointerPin.FromPack(pack, fingerprint?.Invoke());
        var chain = binding.Pin.Preview(scanner, binding.Kind);
        var value = scanner.ResolveManualAddress(chain.BaseExpression,chain.Offsets,binding.Kind);
        if (!value.Valid || value.ResolvedAddress != chain.ResolvedTarget) throw new InvalidDataException();
        imported = (binding.Kind, binding.Label, pack.Fingerprint);
        currentChains = [chain];
        ResultsGrid.ItemsSource = new[] {new PointerRow(chain)};
        ResultsGrid.SelectedIndex = 0;
        TargetAddrBox.Text = $"0x{chain.ResolvedTarget:X}";
        RescanButton.IsEnabled = true;
        SetStatus("Pin.Preview", value.CurrentValue);
    }

    internal TtcPack SelectedPack()
    {
        if (scanBusy || addingBusy || windowClosed || ResultsGrid.SelectedItem is not PointerRow row ||
            !ReferenceEquals(savedSelection,row) || pinFingerprint is not {Length:64} || pinFingerprint != fingerprint?.Invoke())
            throw new InvalidDataException();
        var pin = new QuickPointerPin(row.Chain.ModuleName,row.Chain.ModuleRva,row.Chain.Offsets);
        var kind = imported?.Kind ?? defaultKind;
        if (pin.Preview(scanner,kind).ResolvedTarget != row.Chain.ResolvedTarget) throw new InvalidDataException();
        return pin.ToPack(pinFingerprint,kind,PanelLanguage.Current["Pin.Value"]);
    }

    void Pack_Click(object sender,RoutedEventArgs e)
    {
        if (windowClosed || scanBusy || addingBusy) return;
        try
        {
            var filter = "TTC (*.ttc-pack)|*.ttc-pack";
            if (sender == LoadPin)
            {
                var open = new OpenFileDialog { Filter=filter,CheckFileExists=true };
                if (open.ShowDialog(this)==true) PreviewPack(TtcPack.Read(open.FileName));
            }
            else
            {
                var save = new SaveFileDialog { Filter=filter,DefaultExt=".ttc-pack",FileName="Quick.ttc-pack" };
                if (save.ShowDialog(this)!=true) return;
                SelectedPack().Write(save.FileName);
                SetStatus("Wave18.Done");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or
            ArgumentException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { SetStatus("Pin.BadPack"); }
    }

    void RefreshPackButtons()
    {
        if (LoadPin == null || SavePin == null) return;
        LoadPin.IsEnabled = !scanBusy && !addingBusy;
        SavePin.IsEnabled = LoadPin.IsEnabled && savedSelection != null &&
            ReferenceEquals(ResultsGrid.SelectedItem,savedSelection) && pinFingerprint is {Length:64};
    }

    bool addingBusy;

    void ResultsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AddToTtcButton.IsEnabled = !scanBusy && !addingBusy && ResultsGrid.SelectedItem is PointerRow;
        RefreshPackButtons();
    }

    void ResultsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (windowClosed || scanBusy || addingBusy) return;
        if (ResultsGrid.SelectedItem is PointerRow) _ = AddSelectedChainAsync();
    }

    void AddToTtc_Click(object sender, RoutedEventArgs e)
    {
        if (windowClosed || scanBusy || addingBusy) return;
        _ = AddSelectedChainAsync();
    }

    internal async Task AddSelectedChainAsync()
    {
        if (windowClosed || scanBusy || addingBusy || ResultsGrid.SelectedItem is not PointerRow row) return;
        addingBusy = true;
        ScanButton.IsEnabled = false;
        RescanButton.IsEnabled = false;
        AddToTtcButton.IsEnabled = false;
        RefreshPackButtons();
        try
        {
            string? version = fingerprint?.Invoke();
            if (imported is { } preview && version != preview.Fingerprint) throw new InvalidDataException();
            var label = imported?.Label ?? (string.IsNullOrWhiteSpace(defaultLabel) ? PanelLanguage.Current["Pin.Value"] : defaultLabel);
            var (ok,status) = await onAddChain(row.Chain, imported?.Kind ?? defaultKind, label);
            if (!windowClosed)
            {
                savedSelection = ok ? row : null;
                pinFingerprint = ok && fingerprint?.Invoke() == version ? version : null;
                SetStatus(string.IsNullOrWhiteSpace(status) ? (ok ? "Pin.Done" : "Pin.Recheck") : status);
            }
        }
        catch (Exception)
        {
            if (!windowClosed) SetStatus("Pin.Recheck");
        }
        finally
        {
            addingBusy = false;
            if (!windowClosed)
            {
                ScanButton.IsEnabled = !scanBusy;
                RescanButton.IsEnabled = !scanBusy && currentChains.Count > 0;
                AddToTtcButton.IsEnabled = !scanBusy && ResultsGrid.SelectedItem is PointerRow;
                RefreshPackButtons();
            }
        }
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
