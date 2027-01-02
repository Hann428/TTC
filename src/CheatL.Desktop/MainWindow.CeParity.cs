using System.Windows;
using System.Windows.Controls;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    NumberKind? SelectedExactNumberKind() => (ExactNumberType?.SelectedItem as ComboBoxItem)?.Tag switch
    {
        "Int32" => NumberKind.Int32,
        "Int64" => NumberKind.Int64,
        "Float32" => NumberKind.Float32,
        "Float64" => NumberKind.Float64,
        "Int16" => NumberKind.Int16,
        "UInt16" => NumberKind.UInt16,
        "Byte" => NumberKind.Byte,
        _ => null
    };

    ScanCompareMode SelectedScanCompareMode() => (ScanCompareChoice?.SelectedItem as ComboBoxItem)?.Tag switch
    {
        "Between" => ScanCompareMode.Between,
        "GreaterThan" => ScanCompareMode.GreaterThan,
        "LessThan" => ScanCompareMode.LessThan,
        "IncreasedBy" => ScanCompareMode.IncreasedBy,
        "DecreasedBy" => ScanCompareMode.DecreasedBy,
        "Changed" => ScanCompareMode.Changed,
        _ => ScanCompareMode.Exact
    };

    FloatMatchMode SelectedFloatMatchMode() => (FloatRoundingChoice?.SelectedItem as ComboBoxItem)?.Tag switch
    {
        "Rounded" => FloatMatchMode.Rounded,
        "Truncated" => FloatMatchMode.Truncated,
        _ => FloatMatchMode.Exact
    };

    int? SelectedScanAlignment() => (ScanAlignmentChoice?.SelectedItem as ComboBoxItem)?.Tag switch
    {
        "1" => 1,
        "8" => 8,
        _ => null
    };

    bool IsHexScanInput() => ScanHexInput?.IsChecked == true;

    void ScanCompareChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FilterValueMax == null) return;
        FilterValueMax.Visibility = SelectedScanCompareMode() == ScanCompareMode.Between
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    ScalarLockMode SelectedScalarLockMode() => (ScalarLockModeChoice?.SelectedItem as ComboBoxItem)?.Tag switch
    {
        "AllowIncrease" => ScalarLockMode.AllowIncrease,
        "AllowDecrease" => ScalarLockMode.AllowDecrease,
        _ => ScalarLockMode.Fixed
    };

    void UpdateCeParityControls()
    {
        if (UndoScanButton != null)
            UndoScanButton.IsEnabled = !busy && scanner is { CanUndoScanStep: true };
    }

    async void UnknownInitial_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var connected = Connected();
        await EndAutomaticHudSearch(connected, stopSearching: true);
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return;
        await StopEngine();
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return;
        if (practice != null || scope != null)
        {
            offset = 0;
            await BeginNumericObservation(connected, "已开始通用变化观察。");
            return;
        }
        ModeTabs.SelectedIndex = 1;
        ShowOther.IsChecked = true;
        noticeUntil = DateTime.MinValue;
        var kind = SelectedExactNumberKind() ?? NumberKind.Int32;
        await StartNumericScan(connected, () => connected.StartUnknownInitialScanAsync(kind, scope));
        if (closing || !ReferenceEquals(scanner, connected) || !ReferenceEquals(numericTrainer, connected) || !connected.Memory.IsAlive) return;
        Tell($"已启动全进程未知初值扫描（{kind}）；就绪后切回游戏让数值变化，再点变大 ↑ / 变小 ↓ / 未变 = 缩窄。");
    });

    void UndoScan_Click(object sender, RoutedEventArgs e) => Action(() =>
    {
        var connected = Connected();
        if (!connected.UndoLastScan())
            throw new InvalidOperationException("没有可撤销的上一步扫描。");
        Tell(connected.Stats.Status);
        RefreshView();
    });

    string NormalizeNewScanInput(string raw)
    {
        string trimmed = raw.Trim();
        var mode = SelectedScanCompareMode();
        if (mode == ScanCompareMode.GreaterThan && trimmed.Length > 0 && !trimmed.StartsWith('>'))
            return ">" + trimmed;
        if (mode == ScanCompareMode.LessThan && trimmed.Length > 0 && !trimmed.StartsWith('<'))
            return "<" + trimmed;
        if (mode != ScanCompareMode.Between || trimmed.Length == 0)
            return trimmed;
        string maxPart = (FilterValueMax?.Text ?? "").Trim();
        if (maxPart.Length > 0 && !trimmed.Contains("..", StringComparison.Ordinal) && !trimmed.Contains('~') && !trimmed.Contains('～'))
            return $"{trimmed}..{maxPart}";
        if (trimmed.Contains("..", StringComparison.Ordinal) || trimmed.Contains('~') || trimmed.Contains('～'))
            return trimmed;
        var parts = trimmed.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 2 ? $"{parts[0]}..{parts[1]}" : trimmed;
    }

    async Task<(bool Handled, string Status, bool ResetPage)> TryFilterByCompareModeAsync(Scanner connected, string rawValue)
    {
        var mode = SelectedScanCompareMode();
        bool needsCompareRefine = mode != ScanCompareMode.Exact || connected.HasUnknownInitialSnapshot;
        if (!needsCompareRefine) return (false, "", false);

        if (!connected.HasActiveScanForCompareRefine)
            throw new InvalidOperationException("请先执行一次「新建查找」或「先记初值（未知数值）」，再按比较条件缩窄。");

        string? arg1 = null, arg2 = null;
        if (mode == ScanCompareMode.Between)
        {
            string maxPart = (FilterValueMax?.Text ?? "").Trim();
            if (maxPart.Length > 0)
            {
                arg1 = rawValue.Trim();
                arg2 = maxPart;
            }
            else
            {
                arg1 = NormalizeNewScanInput(rawValue);
            }
        }
        else if (mode is ScanCompareMode.Exact or ScanCompareMode.GreaterThan or ScanCompareMode.LessThan or ScanCompareMode.IncreasedBy or ScanCompareMode.DecreasedBy)
        {
            arg1 = rawValue.Trim();
        }

        await EndAutomaticHudSearch(connected, stopSearching: false);
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return (true, "", false);
        await StopEngine();
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return (true, "", false);
        ModeTabs.SelectedIndex = 1;
        noticeUntil = DateTime.MinValue;
        await StartNumericScan(connected, () => connected.RefineByCompareAsync(mode, arg1, arg2), preserveCandidateSelection: true);
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return (true, "", false);
        return (true, connected.Stats.Status, true);
    }

    async Task HandleDirectionalRefineAsync(ScanCompareMode mode, string legacyTag, bool legacyIncreased, bool isUnchanged = false)
    {
        var connected = Connected();
        if (connected.HasActiveScanForCompareRefine)
        {
            await EndAutomaticHudSearch(connected, stopSearching: false);
            if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return;
            await StopEngine();
            if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return;
            ModeTabs.SelectedIndex = 1;
            noticeUntil = DateTime.MinValue;
            await StartNumericScan(connected, () => connected.RefineByCompareAsync(mode), preserveCandidateSelection: true);
            if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return;
            Tell(connected.Stats.Status);
            return;
        }

        if (isUnchanged)
        {
            var result = connected.FilterUnchangedObservations();
            Tell(result.Matched ? result.Status : "暂未采到足够的稳定读数，保留已有候选。");
            return;
        }

        connected.MarkEvent(legacyTag, legacyIncreased);
        Tell(connected.Stats.Status);
    }

    async void OpenAddManualAddressDialog() => await Guard(async () =>
    {
        var connected = Connected();
        var dialog = new AddManualAddressWindow(connected) { Owner = this };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.CreatedCandidateId))
            return;
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive)
            return;

        await connected.EnsureConfirmedTrackingAsync();
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive)
            return;
        if (!ReferenceEquals(numericTrainer, connected))
        {
            numericTrainer = connected;
            numericScanId = Guid.NewGuid();
        }

        string field = dialog.CreatedCandidateId;
        var (_, numbers) = connected.ReadConfirmedNumbers();
        var number = numbers.FirstOrDefault(n => n.Id == field)
            ?? throw new InvalidOperationException("手动地址已加入跟踪，请稍候点击「同步当前读数」刷新。");

        var existing = FindNumericTableRow(connected, field);
        if (existing == null && customTableRows.Count >= CustomTablePack.MaximumEntries)
            throw new InvalidOperationException("修改项列表已满，请先移除一项。");

        var row = existing ?? NewCustomTableRow(new(Guid.NewGuid().ToString("N"),
            string.IsNullOrWhiteSpace(dialog.CreatedLabel) ? number.Name : dialog.CreatedLabel,
            CustomTableBindingKind.SessionAddress, number.Kind.ToString(), number.Value, LastObserved: number.Value), new());
        row.NumericLink = new(connected, field, number.StorageBinding);
        if (existing == null)
        {
            RecordTableEdit();
            customTableRows.Add(row);
        }
        customTablePanel.CustomTableGrid.SelectedItem = row;
        RefreshCustomTable();
        RefreshView();
        TellTable($"已添加手动地址「{row.Label}」（实读 {number.Value}）。");
    });

    async Task<bool> TryStartPatternOrStringScanAsync()
    {
        string? tag = (ExactNumberType?.SelectedItem as ComboBoxItem)?.Tag as string;
        if (tag is not ("Aob" or "Utf8" or "Utf16")) return false;

        var connected = Connected();
        string query = FilterValue.Text;
        await EndAutomaticHudSearch(connected, stopSearching: true);
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return true;
        await StopEngine();
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return true;
        ModeTabs.SelectedIndex = 1;
        ShowOther.IsChecked = true;
        noticeUntil = DateTime.MinValue;

        if (tag == "Aob")
            await StartNumericScan(connected, () => connected.StartAobScanAsync(query, scope));
        else if (tag == "Utf8")
            await StartNumericScan(connected, () => connected.StartStringScanAsync(query, utf16: false, ignoreCase: false, scope: scope));
        else
            await StartNumericScan(connected, () => connected.StartStringScanAsync(query, utf16: true, ignoreCase: false, scope: scope));
        return true;
    }

    void OpenPointerScan_Click(object sender, RoutedEventArgs e) => Action(() =>
    {
        var connected = Connected();
        ulong targetAddr = 0;
        NumberKind targetKind = NumberKind.Int32;
        string targetLabel = "";
        if (!string.IsNullOrWhiteSpace(selectedId)
            && connected.TryGetCandidateTarget(selectedId, out ulong addr, out NumberKind kind, out string name))
        {
            targetAddr = addr;
            targetKind = kind;
            targetLabel = name;
        }
        OpenPointerScanForTarget(targetAddr, targetKind, targetLabel);
    });

    void OpenPointerScanForTarget(ulong targetAddr, NumberKind targetKind, string targetLabel)
    {
        var connected = Connected();
        var win = new PointerScanWindow(
            () => !closing && scanner is { } live && live.Memory.IsAlive ? live : null,
            targetAddr,
            targetKind,
            targetLabel,
            (liveScanner, chain, kindChoice, label) => AddPointerChainToCustomTableAsync(liveScanner, chain, kindChoice, label),
            () => !closing && scanner is { } live && live.Memory.IsAlive ? currentGameFingerprintId : null)
        {
            Owner = this
        };
        win.Show();
    }

    async Task<(bool Ok, string Status)> AddPointerChainToCustomTableAsync(Scanner connected, PointerChainResult chain, NumberKind kind, string label)
    {
        var words = PanelLanguage.Current;
        bool Current() => !closing && !busy && !handlingProcessExit && ReferenceEquals(scanner,connected) &&
            connected.Memory.IsAlive && engineSnapshot?.WatchOnly != true;
        try
        {
            if (!Current()) return (false,"Pin.Closed");
            if (customTableRows.Count >= CustomTablePack.MaximumEntries &&
                FindNumericTableRow(connected,Scanner.Key(chain.ResolvedTarget,kind)) == null)
                return (false,"Pin.Full");
            await connected.EnsureConfirmedTrackingAsync();
            if (!Current()) return (false,"Pin.Closed");
            string field = connected.PinConfirmedChain(chain,kind,label);
            var (ready,numbers) = connected.ReadConfirmedNumbers();
            if (!ready || numbers.SingleOrDefault(x=>x.Id==field) is not
                { CanApply:true, StorageBinding:{ Length:>0 } } number || !Current())
                return (false,"Pin.Recheck");
            if (!ReferenceEquals(numericTrainer, connected))
            {
                numericTrainer = connected;
                numericScanId = Guid.NewGuid();
            }
            var existing = FindNumericTableRow(connected, field);
            var row = existing ?? NewCustomTableRow(new(Guid.NewGuid().ToString("N"),
                label, CustomTableBindingKind.SessionAddress, number.Kind.ToString(), number.Value, LastObserved: number.Value), new());
            row.NumericLink = new(connected,field,number.StorageBinding);
            if (existing == null)
            {
                RecordTableEdit();
                customTableRows.Add(row);
            }
            customTablePanel.CustomTableGrid.SelectedItem = row;
            RefreshCustomTable();
            OpenTrainer(activate:false);
            bool pinned = Current() && trainer?.PinNumericResult(connected.Memory.ProcessId, connected.Memory.StartTicks,
                NumericOwner(connected.Memory),number) == true;
            string message = pinned ? "Pin.Done" : "Pin.TableOnly";
            TellTable(words[message]);
            return (pinned,message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException or
            System.IO.InvalidDataException or System.IO.IOException or OverflowException)
        {
            return (false,"Pin.Recheck");
        }
    }

    void OpenMemoryPreview_Click(object sender, RoutedEventArgs e) => Action(() =>
    {
        var connected = Connected();
        ulong addr = 0;
        if (!string.IsNullOrWhiteSpace(selectedId)
            && connected.TryGetCandidateTarget(selectedId, out ulong candAddr, out _, out _))
        {
            addr = candAddr;
        }
        var win = new MemoryPreviewWindow(() => !closing && scanner is { } live && live.Memory.IsAlive ? live : null, addr, focusDisasm: false) { Owner = this };
        win.Show();
    });

    void OpenCapturedInstructionPreview_Click(object sender, RoutedEventArgs e) => Action(() =>
    {
        _ = Connected();
        if (lastCodePatchStatus?.CapturedWriter is not { InstructionAddress: >= 0x10000UL } writer)
            throw new InvalidOperationException("尚未捕获到写入/访问指令；请先执行「捕获是谁改写」或「查找谁访问」。");
        var win = new MemoryPreviewWindow(() => !closing && scanner is { } live && live.Memory.IsAlive ? live : null, writer.InstructionAddress, focusDisasm: true) { Owner = this };
        win.Show();
    });
}
