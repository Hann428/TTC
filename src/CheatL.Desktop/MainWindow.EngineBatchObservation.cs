using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    sealed record BatchCandidate(ulong ObjectId, string Label);
    sealed record BatchObservation(int ProcessId, long StartTicks, string EventKind, string EventLabel, BatchCandidate[] Candidates,
        int VisibleCount, EngineObservationBatchRequest? Request, EngineObservationBatchResult? Before = null);
    sealed record BatchChange(string Object, string Field, string Storage, string Before, string After, string Status);
    enum BatchSampleStatus { Missing, ReadFailed, NoNumbers, InvalidFields, HasNumbers }
    const string ObservedChange = "实读值变化";

    // These values are compared within one storage type. Keep Int64 out of the floating-point representation.
    readonly record struct BatchNumber(long Integer, double Real)
    {
        public bool IsNonNegative => Integer >= 0 && Real >= 0;
        public bool IsWhole => Real == Math.Truncate(Real);
        public int CompareTo(BatchNumber other) => Integer != other.Integer
            ? Integer.CompareTo(other.Integer) : Real.CompareTo(other.Real);
    }

    static BatchNumber? ParseBatchNumber(string? storage, string? raw)
    {
        if (raw == null || raw.Contains('\0')) return null;
        var culture = CultureInfo.InvariantCulture;
        return storage switch
        {
            "Int32" when int.TryParse(raw, NumberStyles.Integer, culture, out int narrowInteger) => new(narrowInteger, 0),
            "Int64" when long.TryParse(raw, NumberStyles.Integer, culture, out long wideInteger) => new(wideInteger, 0),
            "Float32" when float.TryParse(raw, NumberStyles.Float, culture, out float single) && float.IsFinite(single) => new(0, single),
            "Float64" when double.TryParse(raw, NumberStyles.Float, culture, out double wideReal) && double.IsFinite(wideReal) => new(0, wideReal),
            _ => null
        };
    }

    BatchObservation? engineBatchObservation;
    string engineBatchNotice = "";

    bool IsBatchObservationSelected =>
        engineSnapshot?.SupportsObservationBatch == true && EngineObservationMultiple.IsChecked == true;

    void EngineObservationMultiple_Click(object sender, RoutedEventArgs e) => UpdateFieldObservation();

    bool BatchReadAvailable => engineSnapshot is { Complete: true, SupportsObservationBatch: true }
        && !engineWriting && !engineLockBusy && !engineLockActive && !engineLockRequested
        && pendingEngineWrite == null && pendingItemQuantity == null && pendingEngineLock == null
        && pendingWavePreset == null && engineSnapshot.WavePreset?.Armed != true
        && pendingFieldObservation == null;

    static BatchCandidate[] VisibleBatchCandidates(EngineSnapshot snapshot, string? selectedIdentity)
    {
        string prefix = snapshot.StartTicks.ToString(CultureInfo.InvariantCulture) + ":godot";
        var candidates = new List<BatchCandidate>();
        var seen = new HashSet<ulong>();
        foreach (var player in snapshot.Players.OrderByDescending(player => player.Identity == selectedIdentity))
        {
            if (!player.Identity.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var suffix = player.Identity.AsSpan(prefix.Length);
            if (!(suffix.StartsWith("3:", StringComparison.Ordinal) || suffix.StartsWith("4:", StringComparison.Ordinal))
                || !ulong.TryParse(suffix[2..], NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                || id == 0 || !seen.Add(id)) continue;
            candidates.Add(new(id, string.IsNullOrEmpty(player.DisplayName) ? $"对象 {id}" : player.DisplayName));
        }
        return candidates.ToArray();
    }

    void UpdateBatchObservation()
    {
        var observation = engineBatchObservation;
        int visibleCount = observation?.VisibleCount
            ?? VisibleBatchCandidates(engineSnapshot!, (EnginePlayers.SelectedItem as PlayerChoice)?.Identity).Length;
        int count = observation?.Candidates.Length ?? Math.Min(visibleCount, EngineObservationBatchRequest.MaximumObjects);
        string scope = $"{count}/{visibleCount} 个对象";
        bool ready = BatchReadAvailable && count >= 2 && observation?.Request == null;
        EngineObservationEvent.IsEnabled = ready && observation == null;
        EngineObservationAction.IsEnabled = ready;
        EngineObservationAction.Content = observation?.Before != null ? "核对变化" : "记录前值";
        EngineObservationCancel.Visibility = observation != null ? Visibility.Visible : Visibility.Collapsed;
        EngineObservationCancel.IsEnabled = observation != null;
        if (engineBatchNotice.Length > 0)
            EngineObservationText.Text = engineBatchNotice;
        else if (count < 2)
            EngineObservationText.Text = "至少需要两个可见对象。";
        else if (!BatchReadAvailable && observation == null)
            EngineObservationText.Text = "等待读取就绪。";
        else
            EngineObservationText.Text = $"采样范围 {scope}。先记录前值，再在游戏中做一次所选操作。";
    }

    void QueueBatchObservation()
    {
        if (!EngineObservationAction.IsEnabled || !BatchReadAvailable || engineSnapshot is not { } snapshot) return;

        if (engineBatchObservation is not { } observation)
        {
            if (EngineObservationEvent.SelectedItem is not ComboBoxItem { Tag: string eventKind, Content: string eventLabel }) return;
            var visible = VisibleBatchCandidates(snapshot, (EnginePlayers.SelectedItem as PlayerChoice)?.Identity);
            var candidates = visible.Take(EngineObservationBatchRequest.MaximumObjects).ToArray();
            if (candidates.Length < 2) return;
            observation = new(snapshot.ProcessId, snapshot.StartTicks, eventKind, eventLabel, candidates, visible.Length, null);
            HideBatchResults();
        }
        if (observation.Request != null || observation.ProcessId != snapshot.ProcessId || observation.StartTicks != snapshot.StartTicks)
            return;
        var request = new EngineObservationBatchRequest(Guid.NewGuid().ToString("N"),
            observation.Candidates.Select(candidate => candidate.ObjectId).ToArray(), observation.StartTicks);
        engineBatchObservation = observation with { Request = request };
        engineBatchNotice = $"正在读取 {(observation.Before == null ? "前值" : "后值")} · {observation.Candidates.Length}/{observation.VisibleCount} 个对象。";
        UpdateFieldObservation();
    }

    static bool IsMatchingBatch(EngineObservationBatchRequest request, EngineObservationBatchResult result)
    {
        if (result.Id != request.Id || result.StartedAt == default || result.CompletedAt < result.StartedAt
            || result.Samples == null || result.Samples.Count > request.ObjectIds.Count) return false;
        var seen = new HashSet<ulong>();
        return result.Samples.All(sample => sample != null && request.ObjectIds.Contains(sample.ObjectId)
            && seen.Add(sample.ObjectId));
    }

    static BatchSampleStatus SampleStatus(EngineObservationBatchSample? sample)
    {
        if (sample == null) return BatchSampleStatus.Missing;
        if (!sample.ReadSucceeded) return BatchSampleStatus.ReadFailed;
        if (string.IsNullOrWhiteSpace(sample.ScriptIdentity) || sample.Fields == null
            || sample.Fields.Count > EngineObservationBatchRequest.MaximumFieldsPerObject
            || sample.Fields.Any(field => field == null || string.IsNullOrWhiteSpace(field.Name)
                || string.IsNullOrWhiteSpace(field.Binding) || ParseBatchNumber(field.Storage, field.Value) == null)
            || sample.Fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != sample.Fields.Count)
            return BatchSampleStatus.InvalidFields;
        return sample.Fields.Count == 0 ? BatchSampleStatus.NoNumbers : BatchSampleStatus.HasNumbers;
    }

    static string SampleCoverage(EngineObservationBatchResult result, int count)
    {
        var statuses = result.Samples.Select(sample => (Status: SampleStatus(sample),
            Limited: sample?.NumericCoverageLimited == true)).ToArray();
        int numeric = statuses.Count(item => item is { Status: BatchSampleStatus.HasNumbers, Limited: false });
        int empty = statuses.Count(item => item is { Status: BatchSampleStatus.NoNumbers, Limited: false });
        int partial = statuses.Count(item => item.Limited
            && item.Status is BatchSampleStatus.HasNumbers or BatchSampleStatus.NoNumbers);
        string partialText = partial > 0 ? $" · 部分覆盖 {partial}" : "";
        return $"有数值 {numeric}/{count} · 无数值 {empty}{partialText} · 待证 {count - numeric - empty - partial}";
    }

    static string SampleIssue(BatchSampleStatus status, string phase, EngineObservationBatchSample? sample) => status switch
    {
        BatchSampleStatus.HasNumbers or BatchSampleStatus.NoNumbers when sample?.NumericCoverageLimited == true
            => $"{phase}字段范围未读齐",
        BatchSampleStatus.Missing => $"{phase}未返回",
        BatchSampleStatus.ReadFailed => $"{phase}对象读取失败",
        BatchSampleStatus.NoNumbers => $"{phase}无可比较数值",
        BatchSampleStatus.InvalidFields => $"{phase}字段数据无效",
        _ => "",
    };

    static bool BatchInterference(EngineSnapshot snapshot) => snapshot.LockStatus?.Active == true
        || snapshot.WavePreset?.Armed == true || snapshot.WriteResult != null
        || snapshot.WriteObservations is { Count: > 0 } || snapshot.ItemResult != null;

    void CompleteBatchObservation(BatchObservation observation, EngineSnapshot snapshot)
    {
        if (!ReferenceEquals(engineBatchObservation, observation)) return;
        if (!BatchReadAvailable || BatchInterference(snapshot))
        {
            InterruptBatchObservation("读取期间有应用、锁定或预设介入，请重新记录前值。");
            return;
        }
        if (!snapshot.Complete)
        {
            InterruptBatchObservation(snapshot.Status + " 请重新记录前值。");
            return;
        }
        if (observation.Request is not { } request || observation.ProcessId != snapshot.ProcessId
            || observation.StartTicks != snapshot.StartTicks
            || snapshot.ObservationBatch is not { } result || !IsMatchingBatch(request, result)
            || observation.Before is { } front && result.StartedAt < front.CompletedAt)
        {
            InterruptBatchObservation("批次回包缺失或无法核对，请重新记录前值。");
            return;
        }
        if (observation.Before == null)
        {
            bool hasBaseline = result.Samples.Any(sample => SampleStatus(sample) == BatchSampleStatus.HasNumbers);
            engineBatchObservation = hasBaseline ? observation with { Request = null, Before = result } : null;
            engineBatchNotice = $"前读{SampleCoverage(result, observation.Candidates.Length)}。"
                + (hasBaseline ? $"在游戏中做一次「{observation.EventLabel}」，再点核对变化。" : "请先选中一个有数值的对象，再记录前值。");
        }
        else
        {
            ShowBatchComparison(observation, observation.Before, result);
            engineBatchObservation = null;
        }
        UpdateFieldObservation();
    }

    void ShowBatchComparison(BatchObservation observation, EngineObservationBatchResult before, EngineObservationBatchResult after)
    {
        var rows = new List<BatchChange>();
        int complete = 0, noNumbers = 0;
        foreach (var candidate in observation.Candidates)
        {
            var older = before.Samples.FirstOrDefault(sample => sample.ObjectId == candidate.ObjectId);
            var newer = after.Samples.FirstOrDefault(sample => sample.ObjectId == candidate.ObjectId);
            var oldStatus = SampleStatus(older);
            var newStatus = SampleStatus(newer);
            bool partial = older?.NumericCoverageLimited == true || newer?.NumericCoverageLimited == true;
            if ((oldStatus is BatchSampleStatus.HasNumbers or BatchSampleStatus.NoNumbers)
                && (newStatus is BatchSampleStatus.HasNumbers or BatchSampleStatus.NoNumbers)
                && older!.ScriptIdentity != newer!.ScriptIdentity)
            {
                rows.Add(new(candidate.Label, "—", "—", "—", "—", "对象脚本已变化"));
                continue;
            }
            if (oldStatus == BatchSampleStatus.NoNumbers && newStatus == BatchSampleStatus.NoNumbers && !partial)
            {
                noNumbers++;
                rows.Add(new(candidate.Label, "—", "—", "—", "—", "无可比较数值"));
                continue;
            }
            if (oldStatus != BatchSampleStatus.HasNumbers || newStatus != BatchSampleStatus.HasNumbers)
            {
                string issues = string.Join(" · ", new[] { SampleIssue(oldStatus, "前值", older), SampleIssue(newStatus, "后值", newer) }
                    .Where(issue => issue.Length != 0));
                rows.Add(new(candidate.Label, "—", "—", "—", "—", issues));
                continue;
            }
            var earlierFields = older!.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
            var laterFields = newer!.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
            bool matched = true;
            foreach (var field in earlierFields.Values)
            {
                if (!laterFields.Remove(field.Name, out var later))
                {
                    rows.Add(new(candidate.Label, field.Name, field.Storage, field.Value, "—", "后值未读齐"));
                    matched = false;
                }
                else if (later.Storage != field.Storage || later.Binding != field.Binding)
                {
                    rows.Add(new(candidate.Label, field.Name, field.Storage, field.Value, "—", "字段类型或绑定已变化"));
                    matched = false;
                }
                else if (ParseBatchNumber(field.Storage, field.Value) != ParseBatchNumber(later.Storage, later.Value))
                    rows.Add(new(candidate.Label, field.Name, field.Storage, field.Value, later.Value, ObservedChange));
            }
            foreach (var field in laterFields.Values)
                rows.Add(new(candidate.Label, field.Name, field.Storage, "—", field.Value, "无前值"));
            if (partial)
            {
                string coverage = string.Join(" · ", new[] { SampleIssue(oldStatus, "前值", older), SampleIssue(newStatus, "后值", newer) }
                    .Where(issue => issue.Length != 0));
                rows.Add(new(candidate.Label, "—", "—", "—", "—", coverage));
            }
            else if (matched && laterFields.Count == 0) complete++;
        }
        int changes = rows.Count(row => row.Status == ObservedChange);
        EngineBatchChanges.ItemsSource = rows.OrderByDescending(row => BatchChangePriority(row, observation.EventKind)).ToList();
        int count = observation.Candidates.Length;
        EngineBatchResults.ToolTip = $"前读 {before.StartedAt.ToLocalTime():HH:mm:ss.fff}–{before.CompletedAt.ToLocalTime():HH:mm:ss.fff} · {SampleCoverage(before, count)}"
            + $"\n后读 {after.StartedAt.ToLocalTime():HH:mm:ss.fff}–{after.CompletedAt.ToLocalTime():HH:mm:ss.fff} · {SampleCoverage(after, count)}"
            + "\n名称和数值方向与所选操作吻合的字段优先显示，字段归属仍需核对。";
        engineBatchNotice = $"前后完整 {complete}/{count} 个对象 · {changes} 个字段变化 · 无数值 {noNumbers} · 待证 {count - complete - noNumbers}。"
            + "观察结果仅记录采样间的读值。";
        EngineBatchSummary.Text = engineBatchNotice;
        EngineBatchResults.Visibility = Visibility.Visible;
        if (EngineViewTabs.SelectedIndex == 0)
        {
            EngineBatchResults.IsSelected = true;
            Dispatcher.InvokeAsync(() =>
            {
                if (EngineBatchResults.IsSelected && EngineViewTabs.IsVisible) EngineViewTabs.BringIntoView();
            }, DispatcherPriority.Loaded);
        }
    }

    static int BatchChangePriority(BatchChange row, string eventKind)
    {
        if (row.Status != ObservedChange) return 0;
        if (ParseBatchNumber(row.Storage, row.Before) is not { IsNonNegative: true } before
            || ParseBatchNumber(row.Storage, row.After) is not { IsNonNegative: true } after)
            return 1;
        int movement = after.CompareTo(before);
        if (eventKind == "gain" ? movement <= 0 : movement >= 0) return 1;

        var key = EngineFieldNames.DictionaryKey(row.Field);
        string path = key == null ? row.Field : row.Field[..row.Field.IndexOf('[')] + "." + key;
        string[] parts = path.Split('.');
        if (parts.Any(part => part.Length == 0 || !part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
            return 1;
        foreach (string scope in parts.SkipLast(1))
            if (EngineFieldNames.IsNonLiveScope(scope) || EngineFieldNames.Normalize(scope) is
                "max" or "maximum" or "maxstats" or "maximumstats" or "total" or "cumulative" or "lifetime" or "bonus" or "reward")
                return 1;
        string name = EngineFieldNames.Normalize(parts[^1]);
        bool likely = eventKind switch
        {
            "gain" or "spend" => EngineFieldNames.IsMoney(name) || name is "balance" or "wallet"
                || before.IsWhole && after.IsWhole && EngineFieldNames.IsInventoryQuantity(row.Field),
            "damage" => EngineFieldNames.IsCurrentHealth(name),
            _ => false
        };
        return likely ? 2 : 1;
    }

    void InterruptBatchObservation(string notice)
    {
        if (engineBatchObservation == null) return;
        engineBatchObservation = null;
        engineBatchNotice = notice;
        UpdateFieldObservation();
    }

    void ClearBatchObservation()
    {
        engineBatchObservation = null;
        engineBatchNotice = "";
        EngineObservationMultiple.IsChecked = false;
        HideBatchResults();
    }

    void HideBatchResults()
    {
        if (EngineBatchResults.IsSelected) EngineViewTabs.SelectedIndex = 0;
        EngineBatchChanges.ItemsSource = null;
        EngineBatchSummary.Text = "";
        EngineBatchResults.Visibility = Visibility.Collapsed;
        EngineBatchResults.ToolTip = null;
    }
}
