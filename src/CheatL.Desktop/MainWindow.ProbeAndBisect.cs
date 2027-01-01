using System.Globalization;
using System.Windows;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    sealed record EngineProbeRecord(int ProcessId, long StartTicks, string Identity, string FieldName, string OriginalValue, string ProbeValue, string DisplayOriginalValue);
    sealed record ScanProbeRecord(Scanner Owner, string CandidateId, string OriginalValue, string ProbeValue);

    BinaryFreezeSession? bisectSession;
    Scanner? bisectOwner;
    EngineProbeRecord? lastEngineProbe;
    ScanProbeRecord? lastScanProbe;

    static string LocText(string key) => PanelLanguage.Current[key];
    static string LocFormat(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentUICulture, PanelLanguage.Current[key], args);

    static bool TryParseCandidateKind(string candidateId, out NumberKind kind)
    {
        kind = default;
        if (string.IsNullOrWhiteSpace(candidateId)) return false;
        int colon = candidateId.LastIndexOf(':');
        if (colon < 0 || colon + 1 >= candidateId.Length) return false;
        return Enum.TryParse(candidateId[(colon + 1)..], ignoreCase: true, out kind);
    }

    void UpdateEngineProbeState()
    {
        if (EngineProbeWriteButton == null || EngineProbeRevertButton == null) return;
        var row = EngineFields.SelectedItem as EngineFieldRow;
        var field = row?.Field;
        bool canProbe = EngineTrial.IsEnabled
            && field != null
            && ProbeWritePlanner.TryComputeEngineProbeValue(field.Type, field.Value, out _);
        EngineProbeWriteButton.IsEnabled = canProbe;

        bool canRevert = lastEngineProbe != null
            && engineSnapshot != null
            && engineSnapshot.ProcessId == lastEngineProbe.ProcessId
            && engineSnapshot.StartTicks == lastEngineProbe.StartTicks
            && !engineWriting
            && !engineLockBusy
            && (EnginePlayers.SelectedItem as PlayerChoice)?.Identity == lastEngineProbe.Identity
            && field?.Name == lastEngineProbe.FieldName;
        EngineProbeRevertButton.Visibility = canRevert ? Visibility.Visible : Visibility.Collapsed;
        EngineProbeRevertButton.IsEnabled = canRevert;
        if (canRevert && lastEngineProbe != null)
            EngineProbeRevertButton.Content = LocFormat("Probe.RevertValue", lastEngineProbe.DisplayOriginalValue);
    }

    void EngineProbeWrite_Click(object sender, RoutedEventArgs e)
    {
        var identity = (EnginePlayers.SelectedItem as PlayerChoice)?.Identity;
        var field = (EngineFields.SelectedItem as EngineFieldRow)?.Field;
        if (identity == null || field == null)
        {
            EngineWriteStatus.Text = LocText("Probe.SelectField");
            return;
        }
        if (engineSnapshot == null)
        {
            EngineWriteStatus.Text = LocText("Probe.SelectField");
            return;
        }
        if (!ProbeWritePlanner.TryComputeEngineProbeValue(field.Type, field.Value, out string probeValue))
        {
            EngineWriteStatus.Text = LocText("Probe.UnsupportedType");
            return;
        }
        string original = field.Value;
        string displayOriginal = EngineValueFormat.Display(field, original);
        string displayProbe = EngineValueFormat.Display(field, probeValue);
        QueueEngineWrite(identity, field, probeValue, prepareLock: false, alreadyRaw: true);
        if (engineWriting)
        {
            lastEngineProbe = new(engineSnapshot.ProcessId, engineSnapshot.StartTicks, identity, field.Name, original, probeValue, displayOriginal);
            EngineWriteStatus.Text = LocFormat("Probe.EngineQueued", displayOriginal, displayProbe);
            UpdateEngineProbeState();
        }
    }

    void EngineProbeRevert_Click(object sender, RoutedEventArgs e)
    {
        if (lastEngineProbe is not { } rec) return;
        var identity = (EnginePlayers.SelectedItem as PlayerChoice)?.Identity;
        var field = (EngineFields.SelectedItem as EngineFieldRow)?.Field;
        if (engineSnapshot == null
            || engineSnapshot.ProcessId != rec.ProcessId
            || engineSnapshot.StartTicks != rec.StartTicks
            || identity != rec.Identity
            || field?.Name != rec.FieldName)
        {
            lastEngineProbe = null;
            UpdateEngineProbeState();
            return;
        }
        QueueEngineWrite(rec.Identity, field, rec.OriginalValue, prepareLock: false, alreadyRaw: true);
        if (engineWriting)
        {
            EngineWriteStatus.Text = LocFormat("Probe.EngineRevertQueued", rec.DisplayOriginalValue);
            lastEngineProbe = null;
            UpdateEngineProbeState();
        }
    }

    void ScanProbeWrite_Click(object sender, RoutedEventArgs e) => Action(() =>
    {
        string id = Selected();
        if (CandidateGrid.SelectedItem is not CandidateView shown || shown.Id != id)
            throw new InvalidOperationException(LocText("Probe.SelectCandidate"));
        if (!TryParseCandidateKind(id, out var kind)
            || !ProbeWritePlanner.TryComputeProbeValue(kind, shown.Current, out string probeValue))
            throw new InvalidOperationException(LocText("Probe.UnsupportedType"));

        var connected = Connected();
        var outcome = connected.ProbeWriteCandidate(id, probeValue);
        lastScanProbe = new(connected, id, outcome.OriginalValue, outcome.TargetValue);
        UpdateScanProbeRevertButton();
        Tell(outcome.Summary);
        RefreshView();
    });

    void ScanProbeRevert_Click(object sender, RoutedEventArgs e) => Action(() =>
    {
        if (lastScanProbe is not { } rec)
        {
            UpdateScanProbeRevertButton();
            return;
        }
        if (!ReferenceEquals(rec.Owner, scanner))
        {
            lastScanProbe = null;
            UpdateScanProbeRevertButton();
            throw new InvalidOperationException(LocText("Probe.SessionChanged"));
        }
        var outcome = rec.Owner.RevertCandidateProbe(rec.CandidateId, rec.OriginalValue);
        lastScanProbe = null;
        UpdateScanProbeRevertButton();
        Tell(outcome.Summary);
        RefreshView();
    });

    void UpdateScanProbeRevertButton()
    {
        if (ScanProbeRevertButton == null) return;
        bool active = lastScanProbe != null && ReferenceEquals(lastScanProbe.Owner, scanner);
        ScanProbeRevertButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        ScanProbeRevertButton.IsEnabled = active;
        if (active && lastScanProbe != null)
            ScanProbeRevertButton.Content = LocFormat("Probe.RevertValue", lastScanProbe.OriginalValue);
    }

    void BisectFreezeToggle_Click(object sender, RoutedEventArgs e) => Action(() =>
    {
        if (bisectSession != null && BisectFreezeBar.Visibility == Visibility.Visible)
        {
            StopBisectSession(clearUi: true);
            Tell(LocText("Bisect.Stopped"));
            return;
        }

        var connected = Connected();
        var picked = CandidateGrid.SelectedItems
            .OfType<CandidateView>()
            .Select(c => c.Id)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (picked.Count < 2)
        {
            picked = CandidateGrid.Items
                .OfType<CandidateView>()
                .Take(BinaryFreezeSession.MaxBatchSize)
                .Select(c => c.Id)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        if (picked.Count < 2)
            throw new InvalidOperationException(LocText("Bisect.NeedTwo"));

        connected.ClearBisectFreeze();
        bisectOwner = connected;
        bisectSession = new BinaryFreezeSession(picked);
        BisectFreezeBar.Visibility = Visibility.Visible;
        UpdateBisectBarUi();
        Tell(LocFormat("Bisect.ReadyStatus", bisectSession.ActiveCount, bisectSession.EstimatedStepsRemaining));
    });

    void BisectFreezeFirst_Click(object sender, RoutedEventArgs e) => ApplyBisectHalf(BisectHalf.First);

    void BisectFreezeSecond_Click(object sender, RoutedEventArgs e) => ApplyBisectHalf(BisectHalf.Second);

    void ApplyBisectHalf(BisectHalf half) => Action(() =>
    {
        if (bisectSession == null || bisectOwner == null || !ReferenceEquals(bisectOwner, scanner))
        {
            StopBisectSession(clearUi: true);
            throw new InvalidOperationException(LocText("Bisect.SessionExpired"));
        }
        var targets = bisectSession.SelectFreezeHalf(half);
        int frozen;
        try
        {
            frozen = bisectOwner.SetBisectFreeze(targets);
        }
        catch
        {
            bisectSession.SelectFreezeHalf(BisectHalf.None);
            UpdateBisectBarUi();
            throw;
        }
        if (frozen == 0)
        {
            bisectSession.SelectFreezeHalf(BisectHalf.None);
            UpdateBisectBarUi();
            Tell(LocText("Bisect.SessionExpired"));
            return;
        }
        UpdateBisectBarUi();
        string halfName = half == BisectHalf.First ? LocText("Bisect.FirstHalfName") : LocText("Bisect.SecondHalfName");
        Tell(LocFormat("Bisect.FrozenStatus", halfName, frozen));
    });

    void BisectHasEffect_Click(object sender, RoutedEventArgs e) => ApplyBisectDecision(effectInFrozenHalf: true);

    void BisectNoEffect_Click(object sender, RoutedEventArgs e) => ApplyBisectDecision(effectInFrozenHalf: false);

    void ApplyBisectDecision(bool effectInFrozenHalf) => Action(() =>
    {
        if (bisectSession == null || bisectOwner == null || !ReferenceEquals(bisectOwner, scanner))
        {
            StopBisectSession(clearUi: true);
            throw new InvalidOperationException(LocText("Bisect.SessionExpired"));
        }
        bisectOwner.ClearBisectFreeze();
        bisectSession.MarkEffectObserved(effectInFrozenHalf);
        UpdateBisectBarUi();
        if (bisectSession.IsResolved && bisectSession.ResolvedCandidateId is { } winnerId)
        {
            SelectBisectWinnerInGrid(winnerId);
            Tell(LocFormat("Bisect.ResolvedStatus", winnerId));
        }
        else
        {
            Tell(LocFormat("Bisect.NarrowedStatus", bisectSession.ActiveCount, bisectSession.EstimatedStepsRemaining));
        }
    });

    void BisectUndo_Click(object sender, RoutedEventArgs e) => Action(() =>
    {
        if (bisectSession == null || bisectOwner == null) return;
        if (!ReferenceEquals(bisectOwner, scanner) || !bisectOwner.Memory.IsAlive)
        {
            StopBisectSession(clearUi: true);
            return;
        }
        bisectOwner.ClearBisectFreeze();
        bisectSession.Undo();
        UpdateBisectBarUi();
        Tell(LocFormat("Bisect.NarrowedStatus", bisectSession.ActiveCount, bisectSession.EstimatedStepsRemaining));
    });

    void BisectSelectWinner_Click(object sender, RoutedEventArgs e)
    {
        if (bisectSession?.ResolvedCandidateId is { } winnerId)
            SelectBisectWinnerInGrid(winnerId);
    }

    void BisectClose_Click(object sender, RoutedEventArgs e)
    {
        StopBisectSession(clearUi: true);
        Tell(LocText("Bisect.Stopped"));
    }

    void SelectBisectWinnerInGrid(string winnerId)
    {
        var match = CandidateGrid.Items.OfType<CandidateView>().FirstOrDefault(c => c.Id == winnerId);
        if (match == null) return;
        selectedId = winnerId;
        CandidateGrid.SelectedItems.Clear();
        CandidateGrid.SelectedItem = match;
        CandidateGrid.ScrollIntoView(match);
        CandidateEditDetails.IsExpanded = true;
    }

    void UpdateBisectBarUi()
    {
        if (BisectFreezeBar == null) return;
        if (bisectSession == null)
        {
            BisectFreezeBar.Visibility = Visibility.Collapsed;
            return;
        }

        int firstCount = bisectSession.FirstHalfIds.Count;
        int secondCount = bisectSession.SecondHalfIds.Count;
        bool hasFrozen = bisectSession.FrozenHalf != BisectHalf.None;
        bool resolved = bisectSession.IsResolved;

        BisectFreezeFirstButton.Content = LocFormat("Bisect.FreezeFirst", firstCount);
        BisectFreezeSecondButton.Content = LocFormat("Bisect.FreezeSecond", secondCount);
        BisectFreezeFirstButton.IsEnabled = !resolved && firstCount > 0;
        BisectFreezeSecondButton.IsEnabled = !resolved && secondCount > 0;
        BisectHasEffectButton.IsEnabled = !resolved && hasFrozen;
        BisectNoEffectButton.IsEnabled = !resolved && hasFrozen;
        BisectUndoButton.IsEnabled = bisectSession.CanUndo;
        BisectSelectWinnerButton.Visibility = resolved ? Visibility.Visible : Visibility.Collapsed;

        if (resolved && bisectSession.ResolvedCandidateId is { } winId)
        {
            var view = CandidateGrid.Items.OfType<CandidateView>().FirstOrDefault(c => c.Id == winId);
            string label = view != null ? $"{view.DisplayName} ({view.Storage})" : winId;
            BisectStatusText.Text = LocFormat("Bisect.BarResolved", label);
        }
        else if (hasFrozen)
        {
            string halfName = bisectSession.FrozenHalf == BisectHalf.First
                ? LocText("Bisect.FirstHalfName")
                : LocText("Bisect.SecondHalfName");
            BisectStatusText.Text = LocFormat("Bisect.BarFrozen",
                bisectSession.StepCount + 1, halfName, bisectOwner?.BisectFrozenCount ?? bisectSession.CurrentlyFrozenIds.Count);
        }
        else
        {
            BisectStatusText.Text = LocFormat("Bisect.BarActive",
                bisectSession.StepCount + 1, bisectSession.ActiveCount, bisectSession.EstimatedStepsRemaining);
        }
    }

    void StopBisectSession(bool clearUi)
    {
        try { bisectOwner?.ClearBisectFreeze(); } catch { /* best-effort cleanup */ }
        try { scanner?.ClearBisectFreeze(); } catch { /* best-effort cleanup */ }
        bisectSession = null;
        bisectOwner = null;
        lastScanProbe = null;
        lastEngineProbe = null;
        if (clearUi)
        {
            if (BisectFreezeBar != null) BisectFreezeBar.Visibility = Visibility.Collapsed;
            UpdateScanProbeRevertButton();
            UpdateEngineProbeState();
        }
    }
}
