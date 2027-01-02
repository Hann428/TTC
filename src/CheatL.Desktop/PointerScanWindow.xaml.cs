using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class PointerScanWindow : Window
{
    sealed record PointerRow(PointerChainResult Chain, string LiveValue)
    {
        public int Depth => Chain.Offsets.Length;
        public string BaseExpression => Chain.BaseExpression;
        public string OffsetChainText => Chain.OffsetChainText;
        public string FullExpression => Chain.FullExpression;
    }

    sealed record SavedPtrsFile(int Version, string Kind, PointerChainResult[] Chains);

    readonly Func<Scanner?> getScanner;
    readonly NumberKind defaultKind;
    readonly string defaultLabel;
    readonly Func<Scanner, PointerChainResult, NumberKind, string, Task<(bool Ok, string Status)>> onAddChain;
    readonly Func<string?>? fingerprint;
    IReadOnlyList<PointerChainResult> currentChains = [];
    CancellationTokenSource? scanCts;
    bool windowClosed;
    bool scanBusy;
    bool addingBusy;
    PointerRow? savedSelection;
    string? pinFingerprint;
    (NumberKind Kind, string Label, string Fingerprint)? imported;

    // Legacy overload preserved for existing test harness callers
    public PointerScanWindow(
        Scanner scanner,
        ulong initialTargetAddress,
        NumberKind defaultKind,
        string defaultLabel,
        Func<PointerChainResult, NumberKind, string, Task<(bool Ok, string Status)>> onAddChain,
        Func<string?>? fingerprint = null)
        : this(
            () => scanner,
            initialTargetAddress,
            defaultKind,
            defaultLabel,
            (_, chain, kind, label) => onAddChain(chain, kind, label),
            fingerprint)
    {
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(onAddChain);
    }

    public PointerScanWindow(
        Func<Scanner?> getScanner,
        ulong initialTargetAddress,
        NumberKind defaultKind,
        string defaultLabel,
        Func<Scanner, PointerChainResult, NumberKind, string, Task<(bool Ok, string Status)>> onAddChain,
        Func<string?>? fingerprint = null)
    {
        this.fingerprint = fingerprint;
        this.getScanner = getScanner ?? throw new ArgumentNullException(nameof(getScanner));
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

    Scanner? LiveScanner()
    {
        var sc = getScanner();
        return sc != null && sc.Memory.IsAlive ? sc : null;
    }

    string FormatChainValue(Scanner? sc, PointerChainResult chain)
    {
        if (sc == null || !sc.Memory.IsAlive) return "—";
        try
        {
            var kind = imported?.Kind ?? defaultKind;
            var res = sc.ResolveManualAddress(chain.BaseExpression, chain.Offsets, kind);
            return res.Valid ? res.CurrentValue : "—";
        }
        catch { return "—"; }
    }

    PointerRow[] BuildRows(Scanner? sc, IReadOnlyList<PointerChainResult> chains)
    {
        int liveSampleLimit = Math.Min(chains.Count, 256);
        var rows = new PointerRow[chains.Count];
        for (int i = 0; i < chains.Count; i++)
            rows[i] = new PointerRow(chains[i], i < liveSampleLimit ? FormatChainValue(sc, chains[i]) : "—");
        return rows;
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
        "4" => 4,
        "5" => 5,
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
        var sc = LiveScanner();
        if (sc == null)
        {
            SetStatus("Pin.Closed");
            return;
        }
        scanCts?.Cancel();
        scanCts?.Dispose();
        scanCts = new CancellationTokenSource();
        var token = scanCts.Token;

        scanBusy = true;
        savedSelection = null;
        pinFingerprint = null;
        ScanButton.IsEnabled = false;
        RescanButton.IsEnabled = false;
        AddToTtcButton.IsEnabled = false;
        RefreshPackButtons();
        SetStatus("PtrScan.Scanning");

        var options = new PointerScanOptions(MaxDepth: SelectedMaxDepth(), MaxOffset: SelectedMaxOffset());
        try
        {
            var found = await Task.Run(() => PointerScanner.Scan(sc.Memory, target, options, cancellationToken: token), token);
            if (windowClosed) return;
            token.ThrowIfCancellationRequested();
            ResultsGrid.Items.SortDescriptions.Clear();
            imported = null;
            currentChains = found;
            ResultsGrid.ItemsSource = BuildRows(sc, found);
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
        var sc = LiveScanner();
        if (sc == null)
        {
            SetStatus("Pin.Closed");
            return;
        }
        int before = currentChains.Count;
        scanBusy = true;
        savedSelection = null;
        pinFingerprint = null;
        ScanButton.IsEnabled = false;
        RescanButton.IsEnabled = false;
        AddToTtcButton.IsEnabled = false;
        RefreshPackButtons();
        try
        {
            var prev = currentChains;
            scanCts?.Cancel();
            scanCts?.Dispose();
            scanCts = new CancellationTokenSource();
            var token = scanCts.Token;
            var survivors = await Task.Run(() => PointerScanner.Rescan(sc.Memory, prev, newTarget, token), token);
            if (windowClosed) return;
            token.ThrowIfCancellationRequested();
            ResultsGrid.Items.SortDescriptions.Clear();
            currentChains = survivors;
            ResultsGrid.ItemsSource = BuildRows(sc, survivors);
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

    void SavePtrs_Click(object sender, RoutedEventArgs e)
    {
        if (windowClosed || scanBusy || addingBusy || currentChains.Count == 0) return;
        try
        {
            var dialog = new SaveFileDialog
            {
                Filter = "Pointer Scan (*.ptrs)|*.ptrs",
                DefaultExt = ".ptrs",
                FileName = "pointers.ptrs"
            };
            if (dialog.ShowDialog(this) != true) return;
            var payload = new SavedPtrsFile(1, (imported?.Kind ?? defaultKind).ToString(), currentChains.ToArray());
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(payload));
            StatusText.Text = $"已保存 {currentChains.Count:N0} 条指针链至 {Path.GetFileName(dialog.FileName)}（重启游戏重新连接后可载入并复筛）。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "保存 .ptrs 失败：" + ex.Message;
        }
    }

    void LoadPtrs_Click(object sender, RoutedEventArgs e)
    {
        if (windowClosed || scanBusy || addingBusy) return;
        try
        {
            var dialog = new OpenFileDialog
            {
                Filter = "Pointer Scan (*.ptrs)|*.ptrs",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) != true) return;
            var loaded = JsonSerializer.Deserialize<SavedPtrsFile>(File.ReadAllText(dialog.FileName));
            if (loaded?.Chains is not { Length: > 0 })
            {
                StatusText.Text = "所选 .ptrs 文件不含有效指针链。";
                return;
            }
            imported = null;
            savedSelection = null;
            pinFingerprint = null;
            currentChains = loaded.Chains;
            ResultsGrid.Items.SortDescriptions.Clear();
            ResultsGrid.ItemsSource = BuildRows(LiveScanner(), currentChains);
            RescanButton.IsEnabled = currentChains.Count > 0;
            RefreshPackButtons();
            StatusText.Text = $"已载入 {currentChains.Count:N0} 条指针链；请填入当前目标地址并点击「复筛」。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            StatusText.Text = "载入 .ptrs 失败：" + ex.Message;
        }
    }

    internal void PreviewPack(TtcPack pack)
    {
        if (windowClosed || scanBusy || addingBusy) throw new InvalidOperationException();
        var sc = LiveScanner() ?? throw new InvalidOperationException();
        var binding = QuickPointerPin.FromPack(pack, fingerprint?.Invoke());
        var chain = binding.Pin.Preview(sc, binding.Kind);
        var value = sc.ResolveManualAddress(chain.BaseExpression, chain.Offsets, binding.Kind);
        if (!value.Valid || value.ResolvedAddress != chain.ResolvedTarget) throw new InvalidDataException();
        imported = (binding.Kind, binding.Label, pack.Fingerprint);
        currentChains = [chain];
        ResultsGrid.ItemsSource = new[] { new PointerRow(chain, value.CurrentValue) };
        ResultsGrid.SelectedIndex = 0;
        TargetAddrBox.Text = $"0x{chain.ResolvedTarget:X}";
        RescanButton.IsEnabled = true;
        RefreshPackButtons();
        SetStatus("Pin.Preview", value.CurrentValue);
    }

    internal TtcPack SelectedPack()
    {
        var sc = LiveScanner();
        if (sc == null || scanBusy || addingBusy || windowClosed || ResultsGrid.SelectedItem is not PointerRow row ||
            !ReferenceEquals(savedSelection, row) || pinFingerprint is not { Length: 64 } || pinFingerprint != fingerprint?.Invoke())
            throw new InvalidDataException();
        var pin = new QuickPointerPin(row.Chain.ModuleName, row.Chain.ModuleRva, row.Chain.Offsets);
        var kind = imported?.Kind ?? defaultKind;
        if (pin.Preview(sc, kind).ResolvedTarget != row.Chain.ResolvedTarget) throw new InvalidDataException();
        return pin.ToPack(pinFingerprint, kind, PanelLanguage.Current["Pin.Value"]);
    }

    void Pack_Click(object sender, RoutedEventArgs e)
    {
        if (windowClosed || scanBusy || addingBusy) return;
        try
        {
            var filter = "TTC (*.ttc-pack)|*.ttc-pack";
            if (sender == LoadPin)
            {
                var open = new OpenFileDialog { Filter = filter, CheckFileExists = true };
                if (open.ShowDialog(this) == true) PreviewPack(TtcPack.Read(open.FileName));
            }
            else
            {
                var save = new SaveFileDialog { Filter = filter, DefaultExt = ".ttc-pack", FileName = "Quick.ttc-pack" };
                if (save.ShowDialog(this) != true) return;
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
            ReferenceEquals(ResultsGrid.SelectedItem, savedSelection) && pinFingerprint is { Length: 64 };
        if (SavePtrsButton != null)
            SavePtrsButton.IsEnabled = !scanBusy && !addingBusy && currentChains.Count > 0;
        if (LoadPtrsButton != null)
            LoadPtrsButton.IsEnabled = !scanBusy && !addingBusy;
    }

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
        var sc = LiveScanner();
        if (sc == null)
        {
            SetStatus("Pin.Closed");
            return;
        }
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
            var (ok, status) = await onAddChain(sc, row.Chain, imported?.Kind ?? defaultKind, label);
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
