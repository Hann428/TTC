using System.Diagnostics;
using System.Globalization;
using System.Windows;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    sealed class HudObservation(Scanner source)
    {
        internal Scanner Source { get; } = source;
        internal Guid RequestOwner { get; } = Guid.NewGuid();
        internal HudExactSequence Sequence { get; } = new();
        internal CancellationTokenSource Cancellation { get; } = new();
        internal HudNumericEvidence Frame { get; set; } = HudNumericEvidence.Empty;
        internal long LastFrame { get; set; }
        internal long LastPoll { get; set; } = Stopwatch.GetTimestamp();
        internal bool Sampling { get; set; }
        internal long LastPanelPoll { get; set; }
        internal long LastPanelObserved { get; set; }
        internal string LastAdaptivePanelKey { get; set; } = "";
        internal IReadOnlyList<StatusPanelReading> PanelReadings { get; set; } = [];
        internal Task? StartingSearch { get; set; }
    }

    static readonly TimeSpan HudPollInterval = TimeSpan.FromSeconds(2.6);
    static readonly TimeSpan HudFrameLifetime = TimeSpan.FromSeconds(8);
    readonly HudVisualAnchorService hudReader = new();
    Scanner? foregroundHudConnection;
    HudObservation? hudObservation;

    void BeginHudObservation(Scanner connected)
    {
        if (ReferenceEquals(connected, foregroundHudConnection) && UseForegroundHud.IsChecked == true && connected.CanSearchFromHud)
        {
            if (hudObservation != null) EndHudObservation();
            hudObservation = new(connected);
        }
    }

    HudObservation? EndHudObservation()
    {
        var old = hudObservation;
        hudObservation = null;
        hudReader.ResetSession();
        ShowStatusPanelReadings([]);
        ShowHudPanelDiagnostic(null);
        if (old != null)
        {
            old.Cancellation.Cancel();
            if (!old.Sampling) old.Cancellation.Dispose();
        }
        return old;
    }

    HudNumericEvidence? CurrentHudFrame(Scanner connected) => hudObservation is { LastFrame: not 0 } current
        && ReferenceEquals(current.Source, connected) && Stopwatch.GetElapsedTime(current.LastFrame) <= HudFrameLifetime
        ? current.Frame : null;

    VisualHudAnchor? RecentQuickHudAmount(string owner)
    {
        if (closing || UseForegroundHud.IsChecked != true || scanner is not { } connected
            || !ReferenceEquals(connected, numericTrainer) || !connected.Memory.IsAlive
            || owner != NumericOwner(connected.Memory)) return null;
        return CurrentHudFrame(connected)?.PrefillAmount();
    }

    IReadOnlyList<StatusPanelReading> CurrentPanelReadings() =>
        UseForegroundHud.IsChecked == true && hudObservation is { LastPanelObserved: not 0 } current
        && ReferenceEquals(scanner, current.Source) && ReferenceEquals(numericTrainer, current.Source)
        && Stopwatch.GetElapsedTime(current.LastPanelObserved) < TimeSpan.FromSeconds(15)
            ? current.PanelReadings : [];

    void ShowStatusPanelReadings(IReadOnlyList<StatusPanelReading> readings)
    {
        trainer?.ShowStatusReadings(readings);
        SaveEditor.BinaryHudValues.IsEnabled = readings.Select(r => r.Current)
            .Where(n => n == decimal.Truncate(n) && n >= long.MinValue && n <= long.MaxValue).Distinct().Take(2).Count() == 2;
    }

    void ShowHudPanelDiagnostic(HudPanelDiagnostic? diagnostic)
    {
        HudDiagnosticStatus.Text = diagnostic?.Hint ?? "";
        HudDiagnosticStatus.Visibility = diagnostic == null ? Visibility.Collapsed : Visibility.Visible;
        HudDiagnosticStatus.ToolTip = diagnostic == null ? null : $"{diagnostic.WindowTitle}\n{diagnostic.CapturedWidth}×{diagnostic.CapturedHeight} · OCR 语言：{string.Join(", ", diagnostic.OcrLanguages)}\n{diagnostic.Hint}\n{string.Join(" / ", diagnostic.RawLinePreview)}";
    }

    void PollForegroundHud()
    {
        if (hudObservation is { PanelReadings.Count: > 0 } cached && CurrentPanelReadings().Count == 0)
        {
            cached.PanelReadings = [];
            ShowStatusPanelReadings([]);
        }
        if (hudObservation is not { } current || current.Sampling || busy || closing || UseForegroundHud.IsChecked != true
            || !ReferenceEquals(current.Source, scanner) || !ReferenceEquals(current.Source, numericTrainer)
            || Stopwatch.GetElapsedTime(current.LastPoll) < HudPollInterval) return;
        current.LastPoll = Stopwatch.GetTimestamp();
        if (!current.Source.Memory.IsAlive)
        {
            EndHudObservation();
            return;
        }
        if (current.LastFrame != 0 && Stopwatch.GetElapsedTime(current.LastFrame) > HudFrameLifetime && current.Sequence.OwnsSearch)
            current.Sequence.Interrupt();
        if (HudVisualAnchorService.IsForegroundTarget(current.Source.Memory.ProcessId, current.Source.Memory.StartTicks))
            _ = ReadForegroundHud(current);
    }

    async Task ReadForegroundHud(HudObservation current)
    {
        current.Sampling = true;
        try
        {
            var memory = current.Source.Memory;
            var anchors = await hudReader.SampleAsync(memory.ProcessId, memory.StartTicks, current.Cancellation.Token);
            if (!ReferenceEquals(current, hudObservation) || closing
                || !HudVisualAnchorService.IsForegroundTarget(memory.ProcessId, memory.StartTicks)) return;
            bool hasConfirmedNow = current.Source.ReadConfirmedNumbers().Fields.Any(f => f.Value != "—");
            var panelInterval = hasConfirmedNow ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(5);
            if (current.LastPanelPoll == 0 || Stopwatch.GetElapsedTime(current.LastPanelPoll) >= panelInterval)
            {
                current.LastPanelPoll = Stopwatch.GetTimestamp();
                var panel = await hudReader.SampleStatusPanelAsync(memory.ProcessId, memory.StartTicks, current.Cancellation.Token);
                if (!ReferenceEquals(current, hudObservation) || closing || UseForegroundHud.IsChecked != true
                    || !HudVisualAnchorService.IsForegroundTarget(memory.ProcessId, memory.StartTicks)) return;
                current.PanelReadings = panel;
                current.LastPanelObserved = Stopwatch.GetTimestamp();
                ShowStatusPanelReadings(panel);
                ShowHudPanelDiagnostic(hudReader.LastPanelDiagnostic);
                if (panel.Count > 0 && !busy && !EditNumericSelectionInProgress())
                {
                    string panelKey = string.Join("|", panel.Select(p => $"{p.Label}={p.Current:G29}/{p.Maximum:G29}"));
                    if (!string.Equals(panelKey, current.LastAdaptivePanelKey, StringComparison.Ordinal))
                    {
                        current.LastAdaptivePanelKey = panelKey;
                        var activeScope = scope;
                        var discovery = await Task.Run(() =>
                            current.Source.RunHudAdaptiveDiscovery(panel, activeScope, current.Cancellation.Token),
                            current.Cancellation.Token);
                        if (!ReferenceEquals(current, hudObservation) || closing || UseForegroundHud.IsChecked != true
                            || !ReferenceEquals(current.Source, scanner) || !ReferenceEquals(current.Source, numericTrainer)
                            || !current.Source.Memory.IsAlive) return;
                        if (discovery.PromotedCount > 0)
                        {
                            lastStrideReport = discovery.DetectedStride ?? lastStrideReport;
                            trainer?.ShowItems(false);
                            RefreshView();
                            RefreshTrainer(true);
                            trainer?.Say(discovery.Summary);
                            Tell(discovery.Summary);
                            return;
                        }
                    }
                }
                else if (panel.Count == 0 && !busy && !EditNumericSelectionInProgress())
                {
                    // Fallback for retro/bitmap fonts where CJK labels are garbled but standalone large currency numbers (e.g. 89355299) are legible!
                    var highVals = hudReader.LastStandaloneHighValues;
                    if (highVals.Count > 0)
                    {
                        string highKey = "high:" + string.Join(",", highVals);
                        if (!string.Equals(highKey, current.LastAdaptivePanelKey, StringComparison.Ordinal))
                        {
                            current.LastAdaptivePanelKey = highKey;
                            var activeScope = scope;
                            int promotedHigh = await Task.Run(() =>
                            {
                                int count = 0;
                                foreach (long val in highVals)
                                {
                                    current.Cancellation.Token.ThrowIfCancellationRequested();
                                    var hits = NativeGroupedScanner.ScanUniqueHighValue(
                                        current.Source.Memory, val.ToString(CultureInfo.InvariantCulture),
                                        maxHits: 2, scope: activeScope, cancellation: current.Cancellation.Token);
                                    if (hits.Count is >= 1 and <= 2)
                                    {
                                        var chosen = hits.FirstOrDefault(h => h.Kind is NumberKind.Int32 or NumberKind.Int64);
                                        if (chosen.Address == 0) chosen = hits[0];
                                        try
                                        {
                                            current.Source.PromoteAdaptiveField(
                                                chosen.Address, chosen.Kind,
                                                $"金钱/大额数值 (gold · 画面实读 {val})",
                                                $"由前台画面读出大额整数 {val} 并唯一命中活体内存（{hits.Count} 处，只读）；应用并核对游戏效果后可锁定。");
                                            count++;
                                            break;
                                        }
                                        catch (InvalidOperationException) { }
                                    }
                                }
                                return count;
                            }, current.Cancellation.Token);
                            if (!ReferenceEquals(current, hudObservation) || closing || UseForegroundHud.IsChecked != true
                                || !ReferenceEquals(current.Source, scanner) || !ReferenceEquals(current.Source, numericTrainer)
                                || !current.Source.Memory.IsAlive) return;
                            if (promotedHigh > 0)
                            {
                                trainer?.ShowItems(false);
                                RefreshView();
                                RefreshTrainer(true);
                                Tell($"已从画面实读大额数值自动定位金钱并送入快捷窗「属性」页顶部。");
                                return;
                            }
                        }
                    }
                }
            }
            await ConsumeHudFrame(current, new(anchors));
        }
        catch (OperationCanceledException) when (current.Cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException)
        {
            if (ReferenceEquals(current, hudObservation))
            {
                current.Sequence.Interrupt();
                Tell("前台 HUD 辅助查找已暂停。" + error.Message);
            }
        }
        finally
        {
            current.Sampling = false;
            if (!ReferenceEquals(current, hudObservation)) current.Cancellation.Dispose();
        }
    }

    async Task ConsumeHudFrame(HudObservation current, HudNumericEvidence frame)
    {
        var source = current.Source;
        if (!ReferenceEquals(current, hudObservation) || UseForegroundHud.IsChecked != true || !ReferenceEquals(source, scanner)
            || !ReferenceEquals(source, numericTrainer) || !source.Memory.IsAlive || closing) return;
        current.Frame = frame;
        current.LastFrame = Stopwatch.GetTimestamp();
        if (busy || !source.CanSearchFromHud || EditNumericSelectionInProgress()) return;
        var query = current.Sequence.Next(frame, source.ExactState, anchor => source.HasObservedHudValue(frame, anchor.NumericValue));
        if (query == null) return;

        string raw = query.Anchor.NumericValue.ToString("G29", CultureInfo.InvariantCulture);
        current.Sequence.Started(query);
        current.StartingSearch = source.StartExactAsync(raw, refine: query.Refine, scope: scope,
            requestOwner: current.RequestOwner, startCancellation: current.Cancellation.Token);
        await current.StartingSearch;
        if (!ReferenceEquals(current, hudObservation) || closing || UseForegroundHud.IsChecked != true
            || !ReferenceEquals(source, scanner) || !ReferenceEquals(source, numericTrainer) || !source.Memory.IsAlive) return;
        if (!query.Refine)
        {
            numericScanId = Guid.NewGuid();
            ResetNumericCandidateDisplay();
        }
        trainer?.ResetNumericCandidatePage();
        string status = $"前台 HUD · {query.Anchor.DisplayToken} · {(query.Refine ? "按新读数缩小原结果" : "正在查找同值候选")}。";
        trainer?.Say(status);
        Tell(status);
    }

    bool EditNumericSelectionInProgress() => pressedCandidate != null || FilterValue.IsKeyboardFocusWithin
        || !string.IsNullOrWhiteSpace(FilterValue.Text) || CandidateEditDetails.IsKeyboardFocusWithin
        || CandidateGrid.IsKeyboardFocusWithin || trainer?.EditingNumericCandidate == true;

    async Task EndAutomaticHudSearch(Scanner connected, bool stopSearching)
    {
        var old = EndHudObservation();
        if (old == null || !ReferenceEquals(old.Source, connected) || !old.Sequence.OwnsSearch) return;
        if (old.StartingSearch != null)
        {
            try { await old.StartingSearch; }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or FormatException or OverflowException or ObjectDisposedException) { }
        }
        try
        {
            if (stopSearching && connected.ExactState.Searching) await connected.StopPendingExactAsync(old.RequestOwner);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) when (closing || !ReferenceEquals(connected, scanner)) { }
    }

    async void UseForegroundHud_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || closing || numericTrainer is not { } connected || !ReferenceEquals(connected, scanner)) return;
        try
        {
            if (UseForegroundHud.IsChecked == true)
            {
                if (hudObservation == null) BeginHudObservation(connected);
            }
            else await EndAutomaticHudSearch(connected, stopSearching: true);
        }
        catch (Exception) when (closing || !ReferenceEquals(connected, scanner)) { }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
    }
}
