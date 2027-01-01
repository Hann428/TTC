using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CheatL.Core;

namespace CheatL.Desktop;
public partial class MainWindow
{
    EngineProbeClient? engineClient;
    CancellationTokenSource? engineCancellation;
    Task? engineLoop;
    EngineSnapshot? engineSnapshot;
    readonly AttributeHistory engineHistory = new();
    readonly EngineFieldHistory engineFieldHistory = new();
    DateTimeOffset engineSampleTime;
    bool updatingPlayers;
    (string Identity, string ObjectFilter)? manualEngineObject;
    readonly List<(string Filter, string Identity)> engineObjectBack = [];
    string requestedObjectIdentity = "";
    bool updatingFields, engineWriting;
    EngineWriteRequest? pendingEngineWrite;
    readonly Queue<EngineCodePatchRequest> pendingEngineCodePatches = new();
    FieldObservationRequest? pendingFieldObservation;
    ItemQuantityRequest? pendingItemQuantity;
    bool readOwnedInventory;
    WavePresetRequest? pendingWavePreset;
    EngineWriteRequest? lastSuccessfulEngineWrite;
    EngineWriteRequest? lockVerifiedWrite;
    EngineLockRequest? pendingEngineLock;
    readonly Queue<EngineLockRequest> queuedEngineLockStops = new();
    bool engineLockActive, engineLockRequested, engineLockBusy;
    bool engineContinuousScan, continuousScanImmediateRequested;
    string? pendingTargetValueHint;
    TaskCompletionSource<EngineSnapshot?>? pendingTargetValueHintTcs;
    TaskCompletionSource<bool>? engineSleepWakeTcs;
    IReadOnlyList<EngineLockEntry> engineLocks = [];
    const string AwaitingLockRelease = "解除请求已排队，等待探针回执。";
    sealed record LockRow(string Identity, string Field, string Label, string Value, string Current, bool Active, string Message,
        bool Waiting = false, bool Verifying = false, bool Prepared = false)
    {
        public string ShownValue { get; init; } = Value;
        public string ShownCurrent { get; init; } = Current;
        public string State => Active ? Verifying ? "只读核对中" : Waiting ? "等待续接" : "已启用 / 周期核对" : Prepared ? "待启用" : "已停止 / 待确认"; }
    bool SelectedLocked => EngineFields.SelectedItem is EngineFieldRow row && engineLocks.Any(x=>x.Active && x.Identity==displayedIdentity && x.Field==row.Name);
    string? displayedIdentity;
    static bool CanKeepWaitingForObject(EngineSnapshot snapshot)
        => !snapshot.GenericReadOnly && (snapshot.ApplicationRecoveryAvailable
            || snapshot.LockRecoveryAvailable && snapshot.LockStatus is { Active: true, Entries: {} entries }
                && entries.Any(e => e is { Active: true, Waiting: true, RecoverOnReadFailure: true }));
    internal static bool CanRecoverRead(EngineSnapshot snapshot, int failures, int pid, long ticks)
        => !snapshot.Complete && snapshot.ReadRetryAvailable && (failures < 3 || CanKeepWaitingForObject(snapshot))
            && snapshot.ProcessId == pid && snapshot.StartTicks == ticks;
    internal static bool RetainsArmedLock(EngineSnapshot snapshot, int failures, int pid, long ticks)
        => CanRecoverRead(snapshot,failures,pid,ticks) && snapshot.LockRecoveryAvailable
            && snapshot.LockStatus?.Active==true && snapshot.LockStatus.Entries?.Any(e=>e.Active && e.Waiting)==true;
    sealed record PlayerChoice(string Identity, int Slot, string DisplayName = "") { public string Label => DisplayName.Length > 0 ? DisplayName : $"玩家 {Slot}"; }

    async Task StopEngine(string status = "结构读取已暂停。")
    {
        await FlushEngineCodePatchesAsync();
        CancelFirstTrainerViewCapture();
        ClearFieldNameHints();
        AiPanel.Stop();
        StopGameConfigDiscovery();
        trainerLockIntent = null;
        trainerAwaitingLock = null;
        var cancel = engineCancellation; engineCancellation = null;
        if (cancel != null) { engineDiagnostics.Notice("读取停止；已发出请求的最后结果可能未知。", DateTimeOffset.UtcNow); DisplayDiagnostics(); }
        if (cancel != null) { try { cancel.Cancel(); } catch (ObjectDisposedException) { } }
        pendingEngineWrite = null;
        pendingEngineCodePatches.Clear();
        pendingFieldObservation = null;
        ClearBatchObservation();
        pendingItemQuantity = null;
        pendingWavePreset = null;
        lastSuccessfulEngineWrite = null;
        lastEngineProbe = null;
        pendingEngineLock = null; queuedEngineLockStops.Clear(); engineLockRequested = false;
        pendingGuidedDiscoveryHints = null;
        pendingTargetValueHint = null;
        pendingTargetValueHintTcs?.TrySetResult(null);
        pendingTargetValueHintTcs = null;
        engineSleepWakeTcs?.TrySetResult(true);
        engineSleepWakeTcs = null;
        GuidedDiscoveryHints.Clear();
        if (engineLoop != null) { try { await engineLoop; } catch (OperationCanceledException) { } engineLoop = null; }
        if (engineClient != null) { await engineClient.DisposeAsync(); engineClient = null; }
        cancel?.Dispose(); engineSnapshot = null; engineHistory.Clear();
        EndTrainerStartup();
        engineObjectBack.Clear(); requestedObjectIdentity = "";
        manualEngineObject = null;
        ResetEngineCards(); EngineStatus.Text = status;StopEngineDiscovery(status);
        EngineWriteStatus.Text = "读取已停止；应用若已发出，请在游戏中核对结果。";
        RefreshTrainer();
    }
    void ClearEngineFieldView(bool clearObjects = false)
    {
        engineFieldHistory.Clear();
        HealthCurrent.Text = MoneyCurrent.Text = "—";
        HealthMaximum.Text = "";
        EngineHealthCard.IsEnabled = EngineMoneyCard.IsEnabled = false;
        HealthActionHint.Text = MoneyActionHint.Text = "等待读取";
        HealthHistory.Text = MoneyHistory.Text = "约 3 秒前 —   ·   约 1 秒前 —";
        HealthType.Text = MoneyType.Text = "等待读取";
        EngineEvidence.Text = "通过对象表、成员名和玩家引用关系识别；未知属性不填猜测值。";
        EngineHeading.Text = "引擎属性 · 未读取";
        EngineHeading.ToolTip = null;
        if (clearObjects)
        {
            updatingPlayers = true; EnginePlayers.ItemsSource = null; updatingPlayers = false;
        }
        updatingFields = true; EngineFields.ItemsSource = null; updatingFields = false;
        EngineReadOnlyEvidence.Text = "";
        EngineReadOnlyEvidence.Visibility = Visibility.Collapsed;
        displayedIdentity = null;
        if (saveBridgeReceipt != null) RememberSaveBridge(null);
        AiPanel.ObserveTarget(AssistantTarget());
        EnginePaused.IsChecked = false; EngineTrial.IsEnabled = false;
        UpdateFieldObservation();
        EngineReference.IsEnabled = false; EngineObjectBack.IsEnabled = engineObjectBack.Count > 0;
        EngineValue.Text = "";
        lastSuccessfulEngineWrite = null;
        lockVerifiedWrite = null;
    }
    void ResetEngineCards(bool refreshTrainer = true, bool keepQueuedLockStops = false)
    {
        ClearEngineFieldView(clearObjects: true);
        trainer?.SetReadRecovery(null);
        engineWriting = false;
        pendingWavePreset = null; WavePresetCurrent.Text = "未识别";
        WavePresetState.Text = "未预设 · 下一波只尝试一次，不锁定";
        WavePresetArm.IsEnabled = WavePresetCancel.IsEnabled = false;
        if (!keepQueuedLockStops)
        {
            pendingEngineLock = null;
            queuedEngineLockStops.Clear();
        }
        engineLockActive = engineLockRequested = engineLockBusy = false;
        engineLocks = []; EngineLocks.ItemsSource = null; EngineLocksHeader.Text = "锁定列表 (0)";
        EngineLockButton.IsEnabled = false; EngineLockButton.Content = "效果正确，加入锁定";
        EngineLockStateText.Text = "未锁定 · 先应用并核对游戏效果，再锁定固定值";
        trainerLockIntent = null;
        trainerAwaitingLock = null;
        if (refreshTrainer) RefreshTrainer();
    }

    internal void QueueEngineCodePatchRequest(EngineCodePatchRequest request)
    {
        if (request.Action == "restore_all")
            pendingEngineCodePatches.Clear();
        pendingEngineCodePatches.Enqueue(request);
    }

    void ScheduleNumericFallback(Scanner target, string fallbackMsg, bool switchTab, CancellationToken token)
    {
        _ = Dispatcher.InvokeAsync(async () =>
        {
            for (int i = 0; i < 50 && busy; i++)
            {
                if (closing || handlingProcessExit || token.IsCancellationRequested || !ReferenceEquals(scanner, target) || !target.Memory.IsAlive)
                    return;
                try { await Task.Delay(60, token); }
                catch (OperationCanceledException) { return; }
            }
            if (closing || handlingProcessExit || token.IsCancellationRequested || !ReferenceEquals(scanner, target) || !target.Memory.IsAlive)
                return;
            if (busy)
            {
                Tell("当前有其他操作占用界面，未能自动切入通用变化观察；请稍候在「通用变化扫描」页手动开始。");
                return;
            }
            await Guard(async () =>
            {
                if (token.IsCancellationRequested || closing || !ReferenceEquals(scanner, target) || !target.Memory.IsAlive)
                    return;
                await BeginNumericObservation(target, fallbackMsg, switchTab: switchTab);
            });
        });
    }

    void QueueEngineLockStop(EngineLockRequest stop)
    {
        // Several recovery switches can be used while a read is in flight.
        if (stop.Field.Length == 0)
        {
            queuedEngineLockStops.Clear();
            pendingEngineLock = stop;
            engineLockRequested = false;
        }
        else if (pendingEngineLock is not { Action: "disable" or "remove" } pending)
        {
            if (pendingEngineLock is { Action: "enable", Target: { } enabling } && trainerAwaitingLock == enabling)
                trainerAwaitingLock = null;
            pendingEngineLock = stop;
        }
        else if (pending.Field.Length > 0 && pending != stop && !queuedEngineLockStops.Contains(stop))
            queuedEngineLockStops.Enqueue(stop);
        engineLockBusy = true;
    }

    void CancelUnsentEngineChanges(string cause)
    {
        bool enabling = pendingEngineLock is { Action: "enable" };
        if (!enabling && pendingEngineWrite == null && pendingItemQuantity == null) return;
        pendingEngineWrite = null;
        pendingItemQuantity = null;
        trainerLockIntent = null;
        engineWriting = false;
        if (enabling)
        {
            pendingEngineLock = null;
            trainerAwaitingLock = null;
            engineLockBusy = false;
            engineLockRequested = engineLockActive;
        }
        ReportUnsentEngineCancellation(cause);
    }

    void CancelStaleFieldActions(EngineSnapshot snapshot)
    {
        EngineAttribute? CurrentField(EngineWriteRequest request)
        {
            if (request.StartTicks != snapshot.StartTicks) return null;
            var owner = snapshot.Players.FirstOrDefault(player => player.Identity == request.Identity);
            return owner?.Fields.FirstOrDefault(request.MatchesField);
        }

        bool canceled = false;
        if (pendingEngineWrite is { } write)
        {
            var matched = CurrentField(write);
            if (matched == null || !TrainerCatalog.CanApply(snapshot, matched))
            {
                // If the user explicitly clicked Lock on a live scalar whose pointer/binding rebound
                // in-place while an earlier snapshot was in flight, rebind cleanly instead of dropping the click.
                var rebound = write.PreparingLock && write.UserInitiated && write.StartTicks == snapshot.StartTicks
                    ? snapshot.Players.FirstOrDefault(p => p.Identity == write.Identity)?.Fields.FirstOrDefault(f =>
                        f.Name == write.Field && f.Type == write.Type && f.LiveLockTarget
                        && !string.IsNullOrEmpty(f.StorageBinding)
                        && TrainerCatalog.CanApply(snapshot, f) && TrainerCatalog.CanLock(snapshot, f)
                        && (write.DisplayScale == null || (write.DisplayScale == f.EditScale && write.DisplayUnit == f.EditUnit)))
                    : null;
                if (rebound != null)
                {
                    var updatedWrite = write with { StorageBinding = rebound.StorageBinding, ExpectedValue = rebound.Value };
                    pendingEngineWrite = updatedWrite;
                    if (trainerLockIntent == write) trainerLockIntent = updatedWrite;
                }
                else
                {
                    pendingEngineWrite = null;
                    if (trainerLockIntent == write) trainerLockIntent = null;
                    engineWriting = pendingItemQuantity != null;
                    var diagOwner = snapshot.Players.FirstOrDefault(p => p.Identity == write.Identity);
                    var diagSameName = diagOwner?.Fields.FirstOrDefault(f => f.Name == write.Field);
                    string diagWhy = write.StartTicks != snapshot.StartTicks ? "startTicks_changed"
                        : diagOwner == null ? "owner_changed"
                        : diagSameName == null ? $"field_dropped(total={diagOwner.Fields.Count})"
                        : diagSameName.StorageBinding != write.StorageBinding ? "binding_changed"
                        : !TrainerCatalog.CanApply(snapshot, diagSameName) ? "canApply_false"
                        : "type_or_scale_changed";
                    engineDiagnostics.Notice($"取消未发送应用 {write.Field}：{diagWhy}", DateTimeOffset.UtcNow);
                    canceled = true;
                }
            }
        }
        if (pendingEngineLock is { Action: "enable", Target: { } target }
            && (CurrentField(target) is not { } lockField || !TrainerCatalog.CanLock(snapshot, lockField)))
        {
            pendingEngineLock = null;
            if (trainerAwaitingLock == target) trainerAwaitingLock = null;
            if (lockVerifiedWrite == target) lockVerifiedWrite = null;
            engineLockBusy = false;
            engineLockRequested = engineLockActive;
            EngineLockStateText.Text = "目标字段已变化。尚未发送的锁定已取消。";
            canceled = true;
        }
        if (canceled) ReportUnsentEngineCancellation("当前字段缺失、存储已变化或应用条件失效");
    }

    void ReportUnsentEngineCancellation(string cause)
    {
        string feedback = cause + "。尚未发送的操作已取消。";
        EngineWriteStatus.Text = feedback;
        Tell(feedback);
        trainer?.Say(feedback);
        engineDiagnostics.Notice(feedback, DateTimeOffset.UtcNow);
        DisplayDiagnostics();
    }

    static EngineSnapshot WithoutEngineFieldView(EngineSnapshot snapshot, string status) => snapshot with
    {
        Status = status, Players = [], Discovery = null, FieldObservation = null, Inventory = null,
        SingleTrialAvailable = false
    };
    Task StartEngine() => StartEngine(Connected(), automatic: false);

    async Task StartEngine(Scanner connected, bool automatic)
    {
        DetachNumericTrainer();
        await StopEngine("正在检查引擎读取条件…");
        ResetTrainerRunBaseline();
        trainerAutoSession=""; // Every explicit new scan may surface its completed result once.
        await connected.StopAsync(); // shared resource budget: do not scan numbers simultaneously
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return;
        EngineObjectFilter.Text = "";
        int pid = connected.Memory.ProcessId; long ticks = connected.Memory.StartTicks;
        var cancel = new CancellationTokenSource();
        EngineProbeClient client;
        try
        {
            client = new(new Progress<string>(s => { if (engineCancellation == cancel && !cancel.IsCancellationRequested) { EngineStatus.Text = s; if(engineSnapshot?.Discovery==null)BeginEngineDiscovery("正在发现脚本与属性",s); } }));
        }
        catch (Exception error)
        {
            cancel.Dispose();
            if (!automatic || error is not (FileNotFoundException or Win32Exception)
                || ModeTabs.SelectedIndex is not (0 or 1) || closing || !ReferenceEquals(scanner, connected)
                || !connected.Memory.IsAlive)
                throw;

            engineDiagnostics.Notice("引擎探针未启动：" + error.Message, DateTimeOffset.UtcNow);
            DisplayDiagnostics();
            EngineStatus.Text = error.Message;
            StopEngineDiscovery(error.Message);
            await BeginNumericObservation(connected,
                $"引擎探针未启动：{error.Message} 已转到通用变化观察，可通过游玩变化或按当前值查找。");
            return;
        }

        engineCancellation = cancel;
        engineClient = client;
        localModelAutoWarmAttempted = false;
        BeginTrainerStartup();
        EngineStatus.Text = "正在识别具名属性；无需先受伤或填写当前值…";
        BeginEngineDiscovery("正在准备属性识别","检查引擎与脚本信息；总量确认后显示真实扫描进度。");
        if (automatic) Tell("已连接，正在核对引擎版本并读取具名字段。");
        engineLoop = ReadEngineLoop(client, pid, ticks, cancel.Token);
    }
    async Task ReadEngineLoop(EngineProbeClient client, int pid, long ticks, CancellationToken token)
    {
        var originalConnection = scanner;
        bool first = true, discoveredScalarFields = false; int readFailures = 0;
        const int LegacyEmptyReadLimit = 3;
        int legacyEmptyReads = 0, lockPulseTick = 0;
        string? automaticLegacySelection = null;
        long lastLockPulseUiTick = 0;
        long lastIncrementalScanTick = System.Diagnostics.Stopwatch.GetTimestamp();
        EngineRequest? awaitingResponse = null;
        // A user can change the search or queue an operation while the probe is still reading.
        bool IsInitialDefaultRead(EngineRequest request) =>
            !discoveredScalarFields && manualEngineObject == null
            && (requestedObjectIdentity.Length == 0 || (requestedObjectIdentity == automaticLegacySelection
                && request.ObjectIdentity == automaticLegacySelection))
            && request.ObjectFilter.Length == 0 && EngineObjectFilter.Text.Length == 0
            && request.FieldObservation == null && !EngineProbeClient.HasAction(request)
            && pendingFieldObservation == null && pendingWavePreset == null && pendingItemQuantity == null
            && pendingEngineWrite == null && pendingEngineLock == null;

        try
        {
            while (!token.IsCancellationRequested)
            {
                long cycleStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                var codePatchCommand = pendingEngineCodePatches.TryDequeue(out var nextPatch) ? nextPatch : null;
                var write = codePatchCommand == null ? pendingEngineWrite : null;
                if (write != null) pendingEngineWrite = null;
                var itemCommand=codePatchCommand==null && write==null&&pendingEngineLock==null&&pendingWavePreset==null?pendingItemQuantity:null;
                if(itemCommand!=null)pendingItemQuantity=null;
                var timerCommand = codePatchCommand==null && write == null && itemCommand==null && pendingEngineLock == null ? pendingWavePreset : null;
                if (timerCommand != null) pendingWavePreset = null;
                var lockCommand = codePatchCommand==null && write == null && itemCommand==null && timerCommand == null ? pendingEngineLock : null;
                if (lockCommand != null && lockCommand.Action != "pulse")
                    pendingEngineLock = queuedEngineLockStops.TryDequeue(out var nextStop) ? nextStop : null;
                if (codePatchCommand==null && write == null && itemCommand==null && timerCommand == null && lockCommand == null && engineLockRequested && engineLockActive) lockCommand = new("pulse");
                var fieldObservation = codePatchCommand==null && write == null && lockCommand == null && timerCommand == null && itemCommand == null
                    ? pendingFieldObservation : null;
                if (fieldObservation != null) pendingFieldObservation = null;
                if (write != null || itemCommand != null || timerCommand != null || lockCommand != null)
                    InterruptBatchObservation("应用或锁定已介入，请重新记录前值。");
                var batch = !first && codePatchCommand == null && fieldObservation == null ? engineBatchObservation : null;
                var batchRequest = batch?.Request;
                bool guidedHintsDue = !first && pendingGuidedDiscoveryHints != null;
                bool incrementalDue = !first && (guidedHintsDue || (engineContinuousScan
                    && (continuousScanImmediateRequested
                        || System.Diagnostics.Stopwatch.GetElapsedTime(lastIncrementalScanTick).TotalSeconds >= 6.0)));
                bool sendLockPulseOnly = codePatchCommand == null && lockCommand is { Action: "pulse" }
                    && engineSnapshot is { Complete: true, WavePreset.Armed: not true, Players.Count: > 0 }
                    && pendingFieldObservation == null && batchRequest == null && trainerStartupStarted == null
                    && !incrementalDue && string.IsNullOrWhiteSpace(pendingTargetValueHint)
                    && (lockPulseTick++ % 150) != 0;
                if (lockCommand == null || lockCommand.Action != "pulse") lockPulseTick = 0;
                bool watchOnly = !first && codePatchCommand == null && engineSnapshot?.WavePreset?.Armed == true && write == null && lockCommand == null
                    && itemCommand==null && !readOwnedInventory && !engineLockRequested && !engineLockActive && (timerCommand?.Action is null or "cancel");
                bool incrementalDiscovery = incrementalDue && !sendLockPulseOnly && !watchOnly
                    && codePatchCommand == null && batchRequest == null && write == null && itemCommand == null
                    && timerCommand == null && fieldObservation == null
                    && (lockCommand == null || lockCommand.Action == "pulse");
                if (incrementalDiscovery)
                {
                    continuousScanImmediateRequested = false;
                    lastIncrementalScanTick = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                string objectFilter = EngineObjectFilter.Text;
                if (manualEngineObject is {} choice && choice.ObjectFilter != objectFilter) manualEngineObject = null;
                string objectIdentity = requestedObjectIdentity.Length > 0 ? requestedObjectIdentity
                    : engineSnapshot?.GenericReadOnly == true ? manualEngineObject?.Identity ?? ""
                    : (EnginePlayers.SelectedItem as PlayerChoice)?.Identity ?? "";
                var guidedHints = pendingGuidedDiscoveryHints;
                if (guidedHints != null && codePatchCommand == null && batchRequest == null)
                    pendingGuidedDiscoveryHints = null;
                string? targetValueHint = null;
                TaskCompletionSource<EngineSnapshot?>? activeHintTcs = null;
                if (!string.IsNullOrWhiteSpace(pendingTargetValueHint) && codePatchCommand == null && batchRequest == null)
                {
                    targetValueHint = pendingTargetValueHint;
                    pendingTargetValueHint = null;
                    activeHintTcs = pendingTargetValueHintTcs;
                    pendingTargetValueHintTcs = null;
                }
                var request = codePatchCommand != null ? new EngineRequest(pid, CodePatch: codePatchCommand)
                    : batchRequest != null ? new EngineRequest(pid, ObservationBatch: batchRequest)
                    : new EngineRequest(pid, first, write, lockCommand, timerCommand, watchOnly,
                    objectIdentity, objectFilter, readOwnedInventory, itemCommand, fieldObservation,
                    LockPulseOnly: sendLockPulseOnly,
                    IncrementalDiscovery: incrementalDiscovery,
                    GuidedHints: guidedHints,
                    TargetValueHint: targetValueHint);
                awaitingResponse = request;
                EngineSnapshot snapshot;
                try { snapshot = await client.SendAsync(request, token); }
                catch (Exception error) when (error is IOException or JsonException or TimeoutException)
                {
                    // Response identity errors are deliberately outside this transport-only catch.
                    if (!first || !IsInitialDefaultRead(request) || request.ObjectIdentity.Length != 0
                        || readOwnedInventory || request.ReadInventory || engineLockActive || engineLockRequested
                        || token.IsCancellationRequested || ModeTabs.SelectedIndex is not (0 or 1)
                        || !ReferenceEquals(engineClient, client) || engineCancellation?.Token != token
                        || originalConnection is not { } defaultConnection || !ReferenceEquals(scanner, defaultConnection)
                        || defaultConnection.Memory.ProcessId != pid || defaultConnection.Memory.StartTicks != ticks
                        || !defaultConnection.Memory.IsAlive)
                        throw;
                    awaitingResponse = null;
                    engineDiagnostics.Notice("读取或响应中断：" + error.Message, DateTimeOffset.UtcNow);
                    DisplayDiagnostics();
                    EngineStatus.Text = error.Message;
                    StopEngineDiscovery(error.Message);
                    string fallbackMsg = $"{error.Message} 已转到通用变化观察，可通过游玩变化或按当前值查找。";
                    ScheduleNumericFallback(defaultConnection, fallbackMsg, switchTab: true, token);
                    return;
                }
                first = false;
                if (token.IsCancellationRequested || scanner?.Memory.ProcessId != pid || scanner.Memory.StartTicks != ticks) return;
                if (snapshot.StartTicks != ticks) throw new InvalidDataException("游戏进程已变化，请重新连接。");
                awaitingResponse = null;
                if (codePatchCommand != null)
                {
                    if (snapshot.CodePatchStatus is { } cpStatus)
                        ApplyCodePatchStatus(cpStatus);
                    if (string.Equals(codePatchCommand.Action, "restore_all", StringComparison.OrdinalIgnoreCase))
                        CompleteEngineRestoreAllSignal(snapshot.CodePatchStatus);
                    await Task.Delay(120, token);
                    continue;
                }
                if (batchRequest != null)
                {
                    if (!snapshot.Complete && !scanner.Memory.IsAlive)
                        throw new IOException(snapshot.Status);
                    CompleteBatchObservation(batch!, snapshot);
                    if (!snapshot.Complete)
                    {
                        // A batch reply is not a sample of the main field or lock state.
                        engineDiagnostics.Notice("多对象批观察中止：" + snapshot.Status, DateTimeOffset.UtcNow);
                        DisplayDiagnostics();
                        await Task.Delay(750, token);
                    }
                    continue;
                }
                if (BatchInterference(snapshot))
                    InterruptBatchObservation("读取期间有应用、锁定或预设介入，请重新记录前值。");
                // Discard an old search view, but still settle actions that already crossed the pipe.
                bool currentView = !snapshot.GenericReadOnly || request.ObjectFilter == EngineObjectFilter.Text;
                if (!currentView && snapshot.Complete && !EngineProbeClient.HasAction(request))
                {
                    CancelUnsentEngineChanges("对象查询已变化");
                    legacyEmptyReads = 0;
                    continue;
                }
                discoveredScalarFields |= currentView && snapshot.Complete && snapshot.Players.Any(player => player.Fields.Any(TrainerCatalog.IsScalarField));
                bool initialDefaultRead = currentView && IsInitialDefaultRead(request);
                legacyEmptyReads = initialDefaultRead && snapshot is { Complete: true, Discovery: null }
                    ? Math.Min(legacyEmptyReads + 1, LegacyEmptyReadLimit) : 0;
                engineDiagnostics.Capture(request, snapshot, DateTimeOffset.UtcNow, System.Diagnostics.Stopwatch.GetTimestamp());
                DisplayDiagnostics();
                if (snapshot.WatchOnly)
                {
                    if (engineSnapshot != null) engineSnapshot = engineSnapshot with {
                        WavePreset = snapshot.WavePreset, ApplicationStatus = snapshot.ApplicationStatus };
                    RefreshTrainer(); // Forward lifecycle feedback without inventing a full fresh sample.
                    UpdateWavePreset();
                    UpdateEngineEditor(false);
                    WavePresetCurrent.Text = snapshot.WavePreset?.Armed == true
                        ? "快速监视新波中（其它属性暂缓刷新）" : "监视结束，正在恢复属性读取";
                    await Task.Delay(snapshot.WavePreset?.Armed == true ? 100 : 50, token);
                    continue;
                }
                if (snapshot.LockPulseOnly && snapshot.Complete && engineSnapshot != null)
                {
                    var previousSnapshot = engineSnapshot;
                    bool pulseStateChanged = !SameLockPulseState(previousSnapshot, snapshot);
                    bool prevLockBusy = engineLockBusy;
                    engineSnapshot = previousSnapshot with
                    {
                        LockStatus = snapshot.LockStatus,
                        ApplicationStatus = snapshot.ApplicationStatus,
                        WriteObservations = snapshot.WriteObservations
                    };
                    engineLockActive = snapshot.LockStatus?.Active == true;
                    engineLocks = snapshot.LockStatus?.Entries ?? [];
                    if (lockCommand != null)
                    {
                        engineLockBusy = pendingEngineLock != null;
                        if (pendingEngineLock is not { Action: "disable", Field.Length: 0 }) engineLockRequested = engineLockActive;
                        if (!engineLockActive && pendingEngineLock?.Action != "enable") engineLockRequested = false;
                        EngineLockStateText.Text = pendingEngineLock is { Action: "disable" or "remove" }
                            ? AwaitingLockRelease : snapshot.LockStatus?.Message ?? "模块未返回锁定状态，锁定已停止";
                        CompleteTrainerLock(lockCommand, engineSnapshot);
                    }
                    long nowTick = System.Diagnostics.Stopwatch.GetTimestamp();
                    bool refreshDue = pulseStateChanged || prevLockBusy != engineLockBusy || lastLockPulseUiTick == 0
                        || System.Diagnostics.Stopwatch.GetElapsedTime(lastLockPulseUiTick, nowTick).TotalMilliseconds >= 250;
                    if (refreshDue)
                    {
                        DisplayEngineLocks();
                        RefreshTrainer(true);
                        lastLockPulseUiTick = nowTick;
                    }
                    int fastElapsed = (int)System.Diagnostics.Stopwatch.GetElapsedTime(cycleStarted).TotalMilliseconds;
                    await Task.Delay(Math.Max(4, 6 - fastElapsed), token);
                    continue;
                }
                if (originalConnection is { } hintConnection)
                    ShowFieldNameHints(snapshot, hintConnection);
                engineSnapshot = currentView || !snapshot.Complete ? snapshot
                    : WithoutEngineFieldView(snapshot, "对象查询已变化，正在更新字段列表。");
                if (!snapshot.Complete || !snapshot.SupportsObservationBatch)
                    InterruptBatchObservation("读取中断，请重新记录前值。");
                engineLockActive = snapshot.LockStatus?.Active == true;
                engineLocks = snapshot.LockStatus?.Entries ?? [];
                // The steady path publishes once below. Action receipts still need the updated rows first.
                bool deferStableTrainerRefresh = currentView && trainer is { IsVisible: true }
                    && trainerStartupStarted == null && !engineWriting && !engineLockBusy
                    && fieldObservation == null && snapshot.WavePreset?.Armed != true && !EngineProbeClient.HasAction(request);
                bool autoSelectFromEmptyList = legacyEmptyReads > 0 && requestedObjectIdentity.Length == 0;
                ApplyEngineSnapshot(engineSnapshot, deferStableTrainerRefresh, currentView ? request.ObjectIdentity : null);
                // Only an automatic selection made by the list above belongs to the same empty-read sequence.
                // A manual selection or new filter still prevents a fallback.
                automaticLegacySelection = autoSelectFromEmptyList && requestedObjectIdentity.Length > 0
                    ? requestedObjectIdentity : null;
                if(currentView && snapshot.Complete && snapshot.Players.Count>0)ObserveGameConfigTarget(scanner.Memory.ExecutablePath);
                if(itemCommand!=null)
                {
                    engineWriting=false;
                    var itemResult=ItemQuantityPolicy.MatchingResult(itemCommand,snapshot.ItemResult);
                    if (itemResult?.Verified == true) TrainerSoundEffects.PlayApply();
                    trainer?.AcceptItemResult(itemCommand,itemResult);
                    engineDiagnostics.Notice("修改已有道具数量："+(itemResult?.Message??"结果未知，不自动重试。"),DateTimeOffset.UtcNow);
                    DisplayDiagnostics();
                }
                if (timerCommand != null) UpdateWavePreset();
                if (lockCommand != null)
                {
                    engineLockBusy = pendingEngineLock != null;
                    if (pendingEngineLock is not {Action: "disable", Field.Length: 0}) engineLockRequested = engineLockActive;
                    if (!engineLockActive && pendingEngineLock?.Action != "enable") engineLockRequested = false;
                    EngineLockStateText.Text = pendingEngineLock is { Action: "disable" or "remove" }
                        ? AwaitingLockRelease : snapshot.LockStatus?.Message ?? "模块未返回锁定状态，锁定已停止";
                    if (lockCommand.Action != "pulse") lockVerifiedWrite = null;
                    UpdateEngineEditor(false);
                    CompleteTrainerLock(lockCommand,snapshot);
                    if (EngineWritePanel.Visibility != Visibility.Visible && lockCommand.Action is "disable" or "remove")
                        Tell(snapshot.LockStatus?.Message ?? "解除回执缺失。当前状态待核对。");
                }
                if (write != null)
                {
                    CompleteEngineWrite(write, snapshot);
                    if (EngineWritePanel.Visibility != Visibility.Visible) Tell(EngineWriteStatus.Text);
                }
                RefreshTrainer(true);
                activeHintTcs?.TrySetResult(engineSnapshot);
                lastLockPulseUiTick = System.Diagnostics.Stopwatch.GetTimestamp();
                bool emptySweepComplete = snapshot.Complete && (snapshot.Discovery is { Targeted: false, CompletedSweeps: > 0 }
                    || legacyEmptyReads == LegacyEmptyReadLimit);
                bool terminalReadFailure = !snapshot.Complete && !CanRecoverRead(snapshot, readFailures, pid, ticks);
                if (!snapshot.Complete)
                {
                    pendingEngineWrite = null; pendingItemQuantity=null; trainerLockIntent = null; pendingWavePreset = null;
                    if(pendingEngineLock?.Action is not ("disable" or "remove"))pendingEngineLock=null;
                    engineWriting = false;
                    engineLockBusy = pendingEngineLock != null;
                    engineLockActive = RetainsArmedLock(snapshot,readFailures,pid,ticks);
                    engineLockRequested = engineLockActive && pendingEngineLock is not {Action:"disable",Field.Length:0};
                }
                if (initialDefaultRead && (emptySweepComplete || terminalReadFailure)
                    && snapshot.LockStatus?.Active != true && snapshot.WavePreset?.Armed != true
                    && !snapshot.LockRecoveryAvailable && !snapshot.ApplicationRecoveryAvailable
                    && !token.IsCancellationRequested
                    && scanner is { } connected && connected.Memory.IsAlive)
                {
                    if (requestedObjectIdentity == automaticLegacySelection) requestedObjectIdentity = "";
                    string reason = emptySweepComplete ? "未读到可显示在快捷窗的具名数值或开关" : snapshot.Status;
                    engineSnapshot = null;
                    engineHistory.Clear();
                    ResetEngineCards(refreshTrainer: false);
                    StopEngineDiscovery(reason + "。已转到通用变化观察。");
                    EngineStatus.Text = reason;
                    bool shouldSwitchTab = ModeTabs.SelectedIndex is 0 or 1;
                    string fallbackMsg = $"{reason}。已转到通用变化观察，可通过游玩变化或按当前值查找。";
                    ScheduleNumericFallback(connected, fallbackMsg, switchTab: shouldSwitchTab, token);
                    return;
                }
                if (!snapshot.Complete)
                {
                    if (terminalReadFailure)
                    {
                        pendingEngineLock = null;
                        queuedEngineLockStops.Clear();
                        engineLockBusy = false;
                        engineSnapshot = snapshot with { ReadRetryAvailable = false,LockRecoveryAvailable=false,ApplicationRecoveryAvailable=false,
                            LockStatus=new(false,"重新定位次数耗尽，停止锁定",Entries:(snapshot.LockStatus?.Entries??[])
                                .Select(e=>e with {Active=false,Waiting=false,Message="重新定位次数耗尽，停止锁定"}).ToArray()) };
                        engineLocks=engineSnapshot.LockStatus!.Entries!;DisplayEngineLocks();
                        RefreshTrainer();
                        trainer?.SetReadRecovery($"读取未恢复。{snapshot.Status} 请在主窗口点击「识别 / 重新识别」。");
                        return;
                    }
                    bool waitingForObject = CanKeepWaitingForObject(snapshot);
                    readFailures = Math.Min(readFailures + 1, 3);
                    trainerAutoSession=""; // A recovered discovery is a new result, not an ordinary sample refresh.
                    string recovery = waitingForObject ? "等待本局对象" : $"只读重新定位 {readFailures}/3";
                    EngineStatus.Text = $"{recovery} · {snapshot.Status}";
                    trainer?.SetReadRecovery(engineLockActive ? $"{recovery}，已保留锁定目标。"
                        : snapshot.ApplicationRecoveryAvailable ? snapshot.ApplicationStatus : $"{recovery}，等待实读恢复。");
                    await Task.Delay(waitingForObject ? 750 : 750 * readFailures, token); continue;
                }
                readFailures = 0;
                trainer?.SetReadRecovery(null);
                // Leave a small margin over the helper's 500 ms floor so transport jitter does
                // not routinely skip every other pulse when request duration is subtracted.
                int interval = engineLockRequested || engineLockActive || pendingEngineLock != null ? 12
                    : snapshot.WavePreset?.Armed == true ? 50 : 1000;
                int elapsed = (int)System.Diagnostics.Stopwatch.GetElapsedTime(cycleStarted).TotalMilliseconds;
                int sleepMs = Math.Max(4, interval - elapsed);
                if (sleepMs > 60 && string.IsNullOrWhiteSpace(pendingTargetValueHint))
                {
                    var wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    engineSleepWakeTcs = wake;
                    try
                    {
                        await Task.WhenAny(Task.Delay(sleepMs, token), wake.Task);
                    }
                    finally
                    {
                        if (ReferenceEquals(engineSleepWakeTcs, wake))
                            engineSleepWakeTcs = null;
                    }
                    token.ThrowIfCancellationRequested();
                }
                else
                {
                    await Task.Delay(string.IsNullOrWhiteSpace(pendingTargetValueHint) ? sleepMs : 4, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ClearFieldNameHints();
            string message = ex.Message;
            if (awaitingResponse != null && EngineProbeClient.HasAction(awaitingResponse)
                && !message.Contains("结果未知", StringComparison.Ordinal))
                message += "；本次操作结果未知，请在游戏中核对，未自动重试。";
            engineDiagnostics.Notice("读取或响应中断：" + message, DateTimeOffset.UtcNow);
            DisplayDiagnostics();
            engineSnapshot = null;
            engineHistory.Clear();
            pendingEngineWrite = null;
            pendingTargetValueHint = null;
            pendingTargetValueHintTcs?.TrySetResult(null);
            pendingTargetValueHintTcs = null;
            ClearBatchObservation();
            pendingItemQuantity = null;
            lastSuccessfulEngineWrite = null;
            ResetEngineCards();
            EngineStatus.Text = EngineWriteStatus.Text = message;
            trainer?.Say(message);
            StopEngineDiscovery(message);
        }
        finally
        {
            CompleteEngineRestoreAllSignal(null);
            CancellationTokenSource? owner = null;
            if (ReferenceEquals(engineClient, client) && engineCancellation is { } current && current.Token == token)
            {
                owner = current;
                engineCancellation = null; // Retire queued progress callbacks before waiting for exit.
            }
            try { await client.DisposeAsync(); }
            catch (Exception cleanupError)
            {
                engineDiagnostics.Notice("读取模块清理失败：" + cleanupError.Message, DateTimeOffset.UtcNow);
                DisplayDiagnostics();
            }
            finally
            {
                if (ReferenceEquals(engineClient, client)) engineClient = null;
                owner?.Dispose();
                if (owner != null && numericTrainer == null && trainerStartupStarted != null)
                {
                    EndTrainerStartup();
                    RefreshTrainer();
                }
            }
        }
    }
    static bool SameLockPulseState(EngineSnapshot previous, EngineSnapshot current)
    {
        if (previous.ApplicationStatus != current.ApplicationStatus) return false;
        var prevLock = previous.LockStatus;
        var currLock = current.LockStatus;
        if (prevLock?.Active != currLock?.Active || prevLock?.Message != currLock?.Message
            || prevLock?.Field != currLock?.Field || prevLock?.Value != currLock?.Value)
            return false;
        var prevEntries = prevLock?.Entries ?? [];
        var currEntries = currLock?.Entries ?? [];
        if (prevEntries.Count != currEntries.Count) return false;
        for (int i = 0; i < prevEntries.Count; i++)
            if (prevEntries[i] != currEntries[i]) return false;
        var prevObs = previous.WriteObservations ?? [];
        var currObs = current.WriteObservations ?? [];
        if (prevObs.Count != currObs.Count) return false;
        for (int i = 0; i < prevObs.Count; i++)
            if (prevObs[i] != currObs[i]) return false;
        return true;
    }

    void ApplyEngineSnapshot(EngineSnapshot snapshot, bool deferStableTrainerRefresh = false, string? requestedIdentityForSnapshot = null)
    {
        engineSampleTime = DateTimeOffset.UtcNow;
        EngineStatus.Text = snapshot.Status;
        if (ModeTabs.SelectedIndex == 0) StatusText.Text = snapshot.Status;
        UpdateEngineDiscovery(snapshot);
        if (!snapshot.Complete || snapshot.Players.Count == 0)
        {
            if (snapshot.Complete && requestedObjectIdentity.Length > 0 && requestedIdentityForSnapshot == requestedObjectIdentity)
                requestedObjectIdentity = "";
            CancelUnsentEngineChanges("当前字段视图已失效");
            // An empty field view may coexist with live locks in the same probe session.
            bool retainLocks = snapshot.LockStatus?.Active == true && (snapshot.Complete || snapshot.LockRecoveryAvailable);
            bool retainPulses = retainLocks && engineLockRequested;
            var pendingStop = retainLocks && pendingEngineLock is { Action: "disable" or "remove" }
                ? pendingEngineLock : null;
            engineHistory.Clear(); ResetEngineCards(refreshTrainer: false, keepQueuedLockStops: pendingStop != null);
            engineLockBusy = pendingStop != null;
            engineLockRequested = retainPulses;
            WavePresetState.Text = snapshot.WavePreset?.Message ?? "读取失效；下一波预设已停止。";
            // Retain stopped entries as evidence; resetting the cards must not erase the failure reason.
            engineLocks = (snapshot.LockStatus?.Entries ?? []).Select(e=>retainLocks ? e
                : e with {Active=false,Waiting=false,Verifying=false}).ToArray();
            engineLockActive = engineLocks.Any(e => e.Active);
            DisplayEngineLocks();
            EngineLockStateText.Text = pendingStop != null ? AwaitingLockRelease : snapshot.LockStatus?.Message ?? snapshot.Status;
            ConfigureEngineMode(snapshot.GenericReadOnly, experimentLock: engineLockActive);
            if (snapshot.GenericReadOnly) EngineEvidence.Text = "字段枚举未确认 · 玩家归属未确认 · 游戏效果未验证 · 只读";
            RefreshTrainer();
            return;
        }
        string? previousIdentity = displayedIdentity;
        CancelStaleFieldActions(snapshot);
        ConfigureEngineMode(snapshot.GenericReadOnly,snapshot.SingleTrialAvailable,snapshot.ExperimentalLockAvailable);
        if (displayedIdentity == null) ProcessDetails.IsExpanded = false;
        string? manualIdentity = snapshot.GenericReadOnly && manualEngineObject is {} choice
            && choice.ObjectFilter == EngineObjectFilter.Text ? choice.Identity : null;
        var orderedPlayers = snapshot.GenericReadOnly && snapshot.Players.Count > 1
            ? OrderGenericPlayers(snapshot, (s, p) => EvaluateAttributesReadOnly(s, p, CandidateAttributesForPlayer(p)))
            : snapshot.Players;
        bool autoPickBestGeneric = snapshot.GenericReadOnly && orderedPlayers.Count > 1
            && requestedObjectIdentity.Length == 0 && manualIdentity == null
            && !engineLockActive
            && !engineWriting && !engineLockBusy
            && trainerLockIntent == null && trainerAwaitingLock == null
            && pendingEngineWrite == null && pendingEngineLock == null
            && trainer?.HasModifiedRows != true;
        var selected = requestedObjectIdentity.Length > 0 ? requestedObjectIdentity
            : autoPickBestGeneric ? orderedPlayers[0].Identity
            : snapshot.GenericReadOnly ? manualIdentity ?? orderedPlayers.FirstOrDefault(p => p.Fields.Count > 0)?.Identity
            : (EnginePlayers.SelectedItem as PlayerChoice)?.Identity;
        bool autoRequestedInThisCall = false;
        if (autoPickBestGeneric && orderedPlayers[0].Fields.Count == 0)
        {
            requestedObjectIdentity = orderedPlayers[0].Identity;
            autoRequestedInThisCall = true;
        }
        var choices = ReuseEqualEngineRows(EnginePlayers, orderedPlayers.Select(player => new PlayerChoice(player.Identity, player.Slot,
            player.CandidatePreview is { Count: > 0 } preview
                ? $"{player.DisplayName} · 预览 {string.Join(" / ", preview.Take(3).Select(field => $"{field.Name}={field.Value}"))}"
                : player.DisplayName)).ToArray());
        var exact = choices.FirstOrDefault(x => x.Identity == selected);
        var currentChoice = exact ?? (manualIdentity != null ? null
            : choices.FirstOrDefault(x => selected != null && EngineIdentity.Player(x.Identity) == EngineIdentity.Player(selected)) ?? choices[0]);
        updatingPlayers = true;
        if (!ReferenceEquals(EnginePlayers.ItemsSource, choices)) EnginePlayers.ItemsSource = choices;
        if (!ReferenceEquals(EnginePlayers.SelectedItem, currentChoice)) EnginePlayers.SelectedItem = currentChoice;
        updatingPlayers = false;
        if (requestedObjectIdentity.Length > 0 && !autoRequestedInThisCall
            && (requestedIdentityForSnapshot == requestedObjectIdentity
                || orderedPlayers.Any(p => p.Identity == requestedObjectIdentity && p.Fields.Count > 0)))
            requestedObjectIdentity = "";
        if (EnginePlayers.SelectedItem == null)
        {
            CancelUnsentEngineChanges("当前选择的对象未读到字段");
            ClearEngineFieldView();
            ConfigureEngineMode(snapshot.GenericReadOnly, experimentLock: engineLockActive);
            EngineStatus.Text += " · 所选对象当前未核对。可等待它恢复，或手动选择其他候选。";
        }
        else DisplayEnginePlayer(true);
        DisplayEngineLocks();
        if (!deferStableTrainerRefresh || displayedIdentity == null || displayedIdentity != previousIdentity)
            RefreshTrainer();
    }
    void ConfigureEngineMode(bool generic,bool singleTrial=false,bool experimentLock=false)
    {
        EngineHeading.Text = generic ? experimentLock ? "对象属性 · 应用与锁定" : singleTrial ? "对象属性 · 可应用" : "对象属性 · 定位中" : "玩家属性";
        if (!generic) EngineHeading.ToolTip = null;
        EnginePlayers.Width = generic ? 520 : 120;
        EngineObjectSearch.Visibility = generic ? Visibility.Visible : Visibility.Collapsed;
        EngineObservationPanel.Visibility = generic ? Visibility.Visible : Visibility.Collapsed;
        EngineCards.Visibility = generic ? Visibility.Collapsed : Visibility.Visible;
        EngineWritePanel.Visibility = !generic || singleTrial ? Visibility.Visible : Visibility.Collapsed;
        WavePresetPanel.Visibility = !generic && engineSnapshot?.WavePreset != null ? Visibility.Visible : Visibility.Collapsed;
        ((TabItem)EngineViewTabs.Items[1]).Visibility = generic && !experimentLock ? Visibility.Collapsed : Visibility.Visible;
        EngineGroup.IsEnabled = !generic;
        if (generic) { EngineGroup.SelectedIndex = 0; if (!experimentLock && EngineViewTabs.SelectedIndex == 1) EngineViewTabs.SelectedIndex = 0; }
        if(experimentLock && !engineLockBusy && !engineWriting && !engineLockActive && engineLocks.Count==0)
            EngineLockStateText.Text="未锁定 · 先应用取得即时回读一致，再手动实验锁定以验证实际作用";
        EngineLimits.Text = experimentLock ? "可应用字段直接写入。锁定支持的字段可持续固定目标值。"
            : generic && singleTrial ? "能定位实际存储的字段可直接应用；字段含义仍可在游戏中核对"
            : generic
            ? "可浏览已读字段和证据；仅在归属与存储通过核对时开放应用"
            : "按字段显示可用的应用和锁定操作。回读后可在游戏中核对效果。";
    }
    void DisplayEngineLocks()
    {
        var rows = engineLocks.Select(item => {
            var field = engineSnapshot?.Players.FirstOrDefault(p=>p.Identity==item.Identity)?.Fields.FirstOrDefault(f=>f.Name==item.Field);
            return new LockRow(item.Identity,item.Field,string.IsNullOrEmpty(field?.Label) ? item.Field : field.Label,
                item.Value,field?.Value ?? "—",item.Active,item.Message,item.Waiting,item.Verifying,item.Prepared)
                { ShownValue = field==null ? item.Value : EngineValueFormat.Display(field,item.Value),
                  ShownCurrent = field==null ? "—" : EngineValueFormat.Display(field,field.Value) };
        }).ToArray();
        rows = ReuseEqualEngineRows(EngineLocks, rows);
        if (!ReferenceEquals(EngineLocks.ItemsSource, rows)) EngineLocks.ItemsSource = rows;
        EngineLocksHeader.Text = $"锁定列表 ({engineLocks.Count(x=>x.Active)}/{engineLocks.Count})";
        EngineLocks.IsEnabled = !engineWriting && !engineLockBusy;
    }
    void DisplayEnginePlayer(bool sample)
    {
        if (engineSnapshot == null || EnginePlayers.SelectedItem is not PlayerChoice choice) return;
        var player = engineSnapshot.Players.FirstOrDefault(x => x.Identity == choice.Identity);
        if (player == null) return;
        bool sameOwner = displayedIdentity == player.Identity;
        if (!sameOwner)
        {
            if (!engineSnapshot.GenericReadOnly && (engineLockRequested || engineLockActive) && displayedIdentity != null
                && EngineIdentity.Player(displayedIdentity) != EngineIdentity.Player(player.Identity))
            {
                QueueEngineLockStop(new("disable"));
                EngineLockStateText.Text = "局内玩家变化，正在解除锁定…";
            }
            lockVerifiedWrite = null;
            displayedIdentity = player.Identity;
            if (saveBridgeReceipt != null) RememberSaveBridge(null);
            AiPanel.ObserveTarget(AssistantTarget());
            EnginePaused.IsChecked = false;
            EngineValue.Text = "";
            if (pendingEngineWrite != null) { pendingEngineWrite = null; engineWriting = pendingItemQuantity != null; }
            lastSuccessfulEngineWrite = null;
            EngineWriteStatus.Text = engineSnapshot.SingleTrialAvailable
                ? engineSnapshot.ExperimentalLockAvailable ? "手动应用。即时回读一致后可锁定目标值，并在游戏中核对效果。"
                : "已核对的字段可直接应用，请在游戏中核对效果。"
                : "应用和锁定以当前对象的字段能力为准。";
        }
        if (lastSuccessfulEngineWrite is { } previous && player.Identity == previous.Identity
            && player.Fields.FirstOrDefault(f => f.Name == previous.Field) is { } later)
        {
            if (!previous.MatchesField(later))
            {
                EngineWriteStatus.Text = (previous.DisplayScale ?? 1)!=1 || later.EditScale!=1
                    ? PanelLanguage.Current["Scale.Changed"] : $"上次对原存储 {previous.Field} = {previous.NewValue} 的应用回读一致。当前存储或类型已变化，请核对新读数。";
                lastSuccessfulEngineWrite = null;
                if (lockVerifiedWrite == previous) lockVerifiedWrite = null;
            }
            else if (!MatchesTrainerReading(later, previous.NewValue))
            {
                EngineWriteStatus.Text = later.EditScale!=1 ? PanelLanguage.Message("Scale.Moved",EngineValueFormat.Display(later,previous.NewValue),EngineValueFormat.Display(later,later.Value)) : $"上次应用 {previous.Field} = {previous.NewValue} 即时回读一致；随后已变为 {later.Value}。可能是游戏变化或覆盖，未证明效果。";
                if (later.Type == "Bool") trainer?.Say(EngineWriteStatus.Text);
                lastSuccessfulEngineWrite = null;
            }
            else
            {
                EngineWriteStatus.Text = later.EditScale!=1 ? PanelLanguage.Message("Scale.Match",EngineValueFormat.Display(later,later.Value)) : $"上次应用 {previous.Field} = {previous.NewValue} 存储持续保持一致；若游戏画面尚未变化，可能需要触发一次变动或切屏刷新 HUD。";
            }
        }
        if (engineSnapshot.GenericReadOnly)
        {
            var coverage = TrainerCatalog.ScalarCoverage(engineSnapshot, player);
            bool noReadingAfterDiscovery = coverage.Read == 0 && DiscoveryReady(engineSnapshot);
            EngineHeading.Text = coverage.Read > 0 ? $"对象属性 · 可应用 {coverage.Writable}/{coverage.Read}"
                : noReadingAfterDiscovery ? "对象属性 · 暂无实读数值" : "对象属性 · 定位中";
            EngineHeading.ToolTip = noReadingAfterDiscovery
                ? "可等待读取恢复，或在主窗口的「通用变化扫描（类CE）」页点击「重开查找」。"
                : null;
            engineFieldHistory.Sample(player.Identity, player.Fields, engineSampleTime);
            EngineEvidence.Text = $"{engineSnapshot.Engine} · {player.Evidence} · 本次 {engineSnapshot.ReadBytes / 1024.0:F1} KiB / {engineSnapshot.ElapsedMs:F0} ms";
            if (coverage.Writable == 0)
                EngineWriteStatus.Text = TrainerCatalog.ApplyUnavailableReason(player.Fields.FirstOrDefault(f => f.WriteUnavailableReason.Length > 0));
            DisplayEngineFields(player, sameOwner);
            if(!engineSnapshot.ExperimentalLockAvailable)EngineLockButton.IsEnabled = false;
            return;
        }
        var (hp, maxHealth, gold) = EngineSummaryFields(player);
        HealthCurrent.Text = hp?.Value ?? "—"; MoneyCurrent.Text = gold?.Value ?? "—";
        HealthMaximum.Text = hp != null && maxHealth != null ? " / " + maxHealth.Value : "";
        EngineHealthCard.Tag = hp?.Name;
        EngineMoneyCard.Tag = gold?.Name;
        EngineHealthCard.IsEnabled = hp != null && TrainerCatalog.CanApply(engineSnapshot, hp);
        EngineMoneyCard.IsEnabled = gold != null && TrainerCatalog.CanApply(engineSnapshot, gold);
        HealthActionHint.Text = EngineHealthCard.IsEnabled ? "点击应用" : "应用待确认";
        MoneyActionHint.Text = EngineMoneyCard.IsEnabled ? "点击应用" : "应用待确认";
        EngineHealthCard.ToolTip = hp?.Note ?? "当前没有已识别的生命字段";
        HealthLabel.Text = hp?.Label is { Length: > 0 } label ? label : "生命";
        HealthType.Text = $"{hp?.Type ?? "未知类型"} · {hp?.Name ?? "未确认"}";
        MoneyType.Text = $"{gold?.Type ?? "未知类型"} · {gold?.Name ?? "未确认"}";
        var now = DateTimeOffset.UtcNow;
        engineFieldHistory.Sample(player.Identity, player.Fields, engineSampleTime);
        if (sample || engineHistory.Identity != player.Identity) engineHistory.Add(player.Identity, now, HealthCurrent.Text, MoneyCurrent.Text);
        var three = engineHistory.At(now, 3); var one = engineHistory.At(now, 1);
        HealthHistory.Text = $"约 3 秒前 {three.Health}   ·   约 1 秒前 {one.Health}";
        MoneyHistory.Text = $"约 3 秒前 {three.Money}   ·   约 1 秒前 {one.Money}";
        EngineEvidence.Text = $"{engineSnapshot.Engine} · 玩家 {player.Slot} · {player.Evidence} · 本次 {engineSnapshot.ReadBytes / 1024.0:F1} KiB / {engineSnapshot.ElapsedMs:F0} ms";
        UpdateWavePreset();
        DisplayEngineFields(player, sameOwner);
    }
    static (EngineAttribute? Health, EngineAttribute? Maximum, EngineAttribute? Money) EngineSummaryFields(EnginePlayer player)
    {
        var health = player.Fields.FirstOrDefault(field => field.Meaning is { ConceptId: "M-0003" or "M-0232", CalculationRole: "current_state" })
            ?? player.Fields.FirstOrDefault(field => field.Label is "战斗当前生命" or "当前生命")
            ?? player.Fields.FirstOrDefault(field => field.Meaning is { ConceptId: "M-0003" or "M-0232", CalculationRole: "run_record" }
                || field.Name is "current_health" or "hp");
        var maximum = player.Fields.FirstOrDefault(IsMaximumHealth);
        var money = player.Fields.FirstOrDefault(field => field.Meaning is { ConceptId: "M-0065" or "M-0066", CalculationRole: "current_state" }
            || field.Name is "gold" or "coin" or "money");
        return (health, maximum, money);
    }
    static bool IsMaximumHealth(EngineAttribute field)
        => field.Meaning?.ConceptId == "M-0233"
            || field.Label.EndsWith("最大生命", StringComparison.Ordinal) || field.Name is "max_health" or "max_hp";
    void UpdateWavePreset()
    {
        var player = engineSnapshot?.Players.FirstOrDefault(p => p.Identity == (EnginePlayers.SelectedItem as PlayerChoice)?.Identity);
        var status = engineSnapshot?.WavePreset;
        var timer = player?.Fields.FirstOrDefault(f => f.Name == status?.TimerField);
        WavePresetCurrent.Text = timer == null ? "当前无运行中倒计时（商店也可预设）" : $"本波剩余 {timer.Value} 秒";
        WavePresetState.Text = status?.Message ?? "未预设 · 等待识别游戏版本";
        WavePresetState.ToolTip = WavePresetState.Text;
        bool ready = engineCancellation?.IsCancellationRequested == false && engineSnapshot?.Complete == true
            && status?.Available == true && player?.Fields.Any(f => f.Name == status.CounterField) == true;
        WavePresetArm.IsEnabled = ready && !status!.Armed && pendingWavePreset == null && !engineWriting && !engineLockBusy
            && !engineLockRequested && !engineLockActive && pendingEngineLock == null;
        WavePresetCancel.IsEnabled = status?.Armed == true || pendingWavePreset?.Action == "arm";
    }
    void WavePresetArm_Click(object sender, RoutedEventArgs e)
    {
        var player = engineSnapshot?.Players.FirstOrDefault(p => p.Identity == (EnginePlayers.SelectedItem as PlayerChoice)?.Identity);
        var wave = player?.Fields.FirstOrDefault(f => f.Name == engineSnapshot?.WavePreset?.CounterField);
        if (engineSnapshot?.WavePreset?.Available != true || wave == null || player == null
            || !long.TryParse(wave.Value, out long baseline)
            || !double.TryParse(WavePresetValue.Text.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double seconds)
            || !double.IsFinite(seconds) || seconds < 1 || seconds > 120 || engineWriting || engineLockBusy
            || engineLockRequested || engineLockActive || pendingEngineLock != null)
        { WavePresetState.Text = "需识别已验证版本及当前波次，并输入 1～120 秒；没有预设。"; return; }
        pendingWavePreset = new("arm", engineSnapshot.StartTicks, player.Identity, baseline, seconds);
        WavePresetArm.IsEnabled = false; WavePresetCancel.IsEnabled = true;
        WavePresetState.Text = "正在核对运行记录和玩家身份；尚未写入。";
        UpdateEngineEditor(false);
    }
    void WavePresetCancel_Click(object sender, RoutedEventArgs e)
    {
        if (engineSnapshot == null) return;
        pendingWavePreset = new("cancel", engineSnapshot.StartTicks);
        WavePresetCancel.IsEnabled = false;
        WavePresetState.Text = "正在取消预设；可能已有在途请求，请核对返回状态。";
    }
    void DisplayEngineFields(EnginePlayer player, bool sameOwner = true)
    {
        var selected = (EngineFields.SelectedItem as EngineFieldRow)?.Field;
        var previousOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        if (sameOwner && EngineFields.ItemsSource is EngineFieldRow[] previous)
            for (int index = 0; index < previous.Length; index++)
                previousOrder.TryAdd(previous[index].Name, index);
        string filter = TrainerCatalog.NormalizeSearch(EngineFilter.Text);
        var now = DateTimeOffset.UtcNow;
        var visible = player.Fields.Select(f => engineFieldHistory.Row(f, now))
            .Where(f => EngineGroup.SelectedIndex switch { 1=>f.Field.Group=="主要", 2=>f.Field.Group=="次要", 3=>f.Field.Group=="", _=>true });
        if (filter.Length > 0)
        {
            var numbered = filter.All(char.IsAsciiDigit)
                ? visible.FirstOrDefault(f => f.Number > 0 && f.DisplayNumber == filter) : null;
            visible = numbered != null ? [numbered]
                : visible.Where(f => f.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || f.Guess.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }
        var rows = visible
            .OrderByDescending(f => f.Field.EvidenceRank)
            .ThenByDescending(f => f.Field.CanTrialWrite)
            .ThenByDescending(f => f.Field.EditScope=="基础及总计")
            .ThenByDescending(f => f.Field.EditScope=="来源值")
            .ThenByDescending(f => IsMaximumHealth(f.Field))
            .ThenByDescending(f => f.Guess != "待判断")
            .ThenByDescending(f => f.Field.Group.Length > 0)
            .ThenByDescending(f => f.Field.SourceName.Length > 0)
            .ThenBy(f => previousOrder.GetValueOrDefault(f.Name, int.MaxValue)).ToArray();
        rows = ReuseEqualEngineRows(EngineFields, rows);
        var current = rows.FirstOrDefault(f => f.Name == selected?.Name);
        updatingFields = true;
        if (!ReferenceEquals(EngineFields.ItemsSource, rows)) EngineFields.ItemsSource = rows;
        if (!ReferenceEquals(EngineFields.SelectedItem, current)) EngineFields.SelectedItem = current;
        updatingFields = false; UpdateEngineEditor(false);
        if (rows.Length > 0) RevealUnsatisfiedButtonsAfterReadout(isEngineReadout: true);
        if (selected != null && (current == null || selected.Type != current.Field.Type
            || !TrainerRow.SameInputBinding(selected,current.Field)))
        {
            EngineValue.Text = "";
            EngineValue.ToolTip = current == null ? "请在字段重新读出后核对并输入目标值。"
                : PanelLanguage.Current["Scale.Changed"];
        }
        UpdateFieldObservation();
    }
    static T[] ReuseEqualEngineRows<T>(ItemsControl control, T[] rows)
        => control.ItemsSource is T[] existing && existing.SequenceEqual(rows) ? existing : rows;
    void UpdateFieldObservation()
    {
        if (engineSnapshot?.GenericReadOnly != true)
        {
            EngineObservationMultiple.Visibility = Visibility.Collapsed;
            EngineObservationEvent.IsEnabled = false;
            EngineObservationAction.IsEnabled = false;
            EngineObservationCancel.Visibility = Visibility.Collapsed;
            EngineObservationText.Text = "等待读取。";
            return;
        }
        var player = EnginePlayers.SelectedItem as PlayerChoice;
        var state = engineSnapshot.FieldObservation;
        bool same = state != null && state.Identity == player?.Identity;
        bool armed = same && state?.Armed == true;
        EngineObservationMultiple.Visibility = engineSnapshot.SupportsObservationBatch ? Visibility.Visible : Visibility.Collapsed;
        EngineObservationMultiple.IsEnabled = !armed && pendingFieldObservation == null && engineBatchObservation == null;
        if (engineSnapshot.SupportsObservationBatch && EngineObservationMultiple.IsChecked == true)
        {
            UpdateBatchObservation();
            return;
        }
        bool ready = engineSnapshot.Complete && !engineWriting && !engineLockBusy && !engineLockActive
            && pendingFieldObservation == null && player != null
            && engineSnapshot.Players.Any(p => p.Identity == player.Identity && p.Fields.Count > 0);
        EngineObservationEvent.IsEnabled = ready && !armed;
        EngineObservationAction.IsEnabled = ready;
        EngineObservationAction.Content = armed ? "核对变化" : "记录前值";
        EngineObservationCancel.Visibility = armed ? Visibility.Visible : Visibility.Collapsed;
        EngineObservationCancel.IsEnabled = ready;
        EngineObservationText.Text = same ? state!.Message : "只读对照所选对象；记录后，在游戏里做一次所选操作。";
    }
    void EngineObservation_Click(object sender, RoutedEventArgs e)
    {
        if (IsBatchObservationSelected) QueueBatchObservation();
        else QueueFieldObservation(false);
    }
    void EngineObservationCancel_Click(object sender, RoutedEventArgs e)
    {
        if (IsBatchObservationSelected) InterruptBatchObservation("已取消多对象观察。");
        else QueueFieldObservation(true);
    }
    void QueueFieldObservation(bool cancel)
    {
        if (!EngineObservationAction.IsEnabled || engineSnapshot?.GenericReadOnly != true
            || EnginePlayers.SelectedItem is not PlayerChoice player
            || EngineObservationEvent.SelectedItem is not ComboBoxItem {Tag: string kind}) return;
        bool armed = engineSnapshot.FieldObservation is {Armed:true} status && status.Identity == player.Identity;
        pendingFieldObservation = new(player.Identity, cancel ? "cancel" : armed ? "compare" : "begin", kind);
        UpdateFieldObservation();
        EngineObservationText.Text = "正在读取所选对象…";
    }
    void UpdateEngineEditor(bool fill)
    {
        var row = EngineFields.SelectedItem as EngineFieldRow;
        var field = row?.Field;
        UpdateCustomTableEngineButton();
        bool showReadOnlyEvidence = engineSnapshot?.GenericReadOnly == true
            && field != null && !string.IsNullOrWhiteSpace(field.Note);
        EngineReadOnlyEvidence.ToolTip = showReadOnlyEvidence ? PlayerCopy.Field(row!,"detail") : null;
        EngineReadOnlyEvidence.Text = showReadOnlyEvidence
            ? PlayerCopy.Field(row!,"name")+" · "+PlayerCopy.Clean(field!.Note,"Trainer.ReadOnly") : "";
        EngineReadOnlyEvidence.Visibility = showReadOnlyEvidence ? Visibility.Visible : Visibility.Collapsed;
        EngineReference.IsEnabled = engineSnapshot?.GenericReadOnly == true && TryGetEngineReference(field, out _);
        EngineReference.Content = field?.SourceObjectId != null ? "定位来源" : "查看引用对象";
        EngineObjectBack.IsEnabled = engineSnapshot?.Complete == true && engineObjectBack.Count > 0;
        bool waveBusy = (engineSnapshot?.GenericReadOnly == true && !engineSnapshot.SingleTrialAvailable) || engineSnapshot?.WavePreset?.Armed == true || pendingWavePreset != null;
        EngineValue.ToolTip = string.IsNullOrWhiteSpace(field?.Note) ? "选择可修改属性后，自行填写目标值" : field.Note;
        if (field?.EditScope.Length > 0)
        {
            string scope = field.EditScope == "探索试改" ? "原始值" : field.EditScope;
            EngineValue.ToolTip = $"{scope} · 输入{field.EditUnit}目标值；{field.Note}";
        }
        if (field!=null && field.EditScale!=1) EngineValue.ToolTip = PanelLanguage.Current["Scale.Hint"];
        var editorPolicy = engineSnapshot != null && field != null
            ? TrainerCatalog.ResolveActionPolicy(engineSnapshot, field)
            : AttributeActionPolicy.ReadOnly;
        bool canApply = editorPolicy is AttributeActionPolicy.ApplyAndLock or AttributeActionPolicy.ApplyOnly;
        EngineTrial.IsEnabled = canApply && !waveBusy && !engineWriting && !SelectedLocked && !engineLockBusy
            && engineCancellation?.IsCancellationRequested == false;
        EngineLockButton.Content = SelectedLocked ? "解除此项锁定"
            : editorPolicy == AttributeActionPolicy.LockOnly ? "仅锁定（填目标后点此锁定）"
            : engineSnapshot?.ExperimentalLockAvailable==true ? "实验锁定（待验效）" : "效果正确，加入锁定";
        EngineLockButton.IsEnabled = (engineSnapshot?.GenericReadOnly != true || engineSnapshot.ExperimentalLockAvailable) && !waveBusy && !engineLockBusy && !engineWriting && (SelectedLocked
            || (editorPolicy == AttributeActionPolicy.LockOnly && field != null && engineCancellation?.IsCancellationRequested == false)
            || (lockVerifiedWrite is { } verified && (EnginePlayers.SelectedItem as PlayerChoice)?.Identity == verified.Identity
            && field != null && verified.MatchesField(field)
            && engineSnapshot!=null && TrainerCatalog.CanLock(engineSnapshot,field)
            && (engineSnapshot?.ExperimentalLockAvailable==true || EngineValueFormat.SameReading(field,field.Value,verified.NewValue)) && engineCancellation?.IsCancellationRequested == false));
        if (EngineLocks != null) EngineLocks.IsEnabled = !engineWriting && !engineLockBusy;
        if (fill) EngineValue.Text = editorPolicy != AttributeActionPolicy.ReadOnly ? EngineValueFormat.Input(field!) : "";
        if (row==null || field==null)
        {
            PanelLanguage.Bind(EngineSelected,TextBlock.TextProperty,"Main.SelectAttrHint");
            EngineSelected.ToolTip=null;
        }
        else
        {
            string tip=editorPolicy==AttributeActionPolicy.ReadOnly ? "Trainer.ReadOnly" :
                SelectedLocked ? "Quick.Hold" : EngineTrial.IsEnabled ? "Quick.Use" :
                EngineLockButton.IsEnabled && editorPolicy==AttributeActionPolicy.LockOnly ? "Quick.Hold" : "Quick.Conditions";
            PanelLanguage.Bind(EngineSelected,TextBlock.TextProperty,"Quick.Selected",row.DisplayNumber,
                PlayerCopy.Field(row,"guess"),new PanelLanguage.Fragment(tip));
            EngineSelected.ToolTip=PlayerCopy.Field(row,"detail")+"\n"+FeatureVocabulary.Details(FeatureVocabulary.Describe(field));
        }
        UpdateEngineProbeState();
    }
    void EngineField_Changed(object sender, SelectionChangedEventArgs e) { if (!updatingFields) UpdateEngineEditor(true); }
    void EngineReference_Click(object sender, RoutedEventArgs e)
    {
        if (engineSnapshot?.GenericReadOnly != true || EngineFields.SelectedItem is not EngineFieldRow row
            || !TryGetEngineReference(row.Field, out var id)) return;
        OpenEngineReference(id);
    }
    static bool TryGetEngineReference(EngineAttribute? field, out ulong id)
        => ulong.TryParse(field?.SourceObjectId ?? (field?.Type == "Object" ? field.ReferenceObjectId : null), out id)
            && id != 0;

    void OpenEngineReference(ulong id)
    {
        if (engineSnapshot?.GenericReadOnly != true) return;
        if (EnginePlayers.SelectedItem is PlayerChoice choice)
        {
            if (engineObjectBack.Count == 32) engineObjectBack.RemoveAt(0);
            engineObjectBack.Add((EngineObjectFilter.Text, choice.Identity));
        }
        NavigateEngineObject(id.ToString(System.Globalization.CultureInfo.InvariantCulture), $"{engineSnapshot.StartTicks}:godot4:{id}");
    }
    bool CanReturnToEngineObject => engineSnapshot?.Complete == true && engineObjectBack.Count > 0;

    void EngineObjectBack_Click(object sender, RoutedEventArgs e) => ReturnToEngineObject();

    void ReturnToEngineObject()
    {
        if (!CanReturnToEngineObject) return;
        var previous = engineObjectBack[^1]; engineObjectBack.RemoveAt(engineObjectBack.Count - 1);
        if (engineSnapshot is { Complete: true }
            && previous.Filter == EngineObjectFilter.Text
            && engineSnapshot.Players.Any(p => p.Identity == previous.Identity))
        {
            manualEngineObject = (previous.Identity, previous.Filter);
            requestedObjectIdentity = previous.Identity;
            if (EnginePlayers.ItemsSource is IEnumerable<PlayerChoice> items
                && items.FirstOrDefault(p => p.Identity == previous.Identity) is { } prevChoice)
            {
                updatingPlayers = true;
                EnginePlayers.SelectedItem = prevChoice;
                updatingPlayers = false;
                DisplayEnginePlayer(false);
            }
            EngineObjectBack.IsEnabled = CanReturnToEngineObject;
            RefreshTrainer();
            return;
        }
        NavigateEngineObject(previous.Filter, previous.Identity);
    }
    void NavigateEngineObject(string filter, string identity)
    {
        CancelUnsentEngineChanges("引用目标已变化");
        pendingFieldObservation = null;
        manualEngineObject = string.IsNullOrEmpty(identity) ? null : (identity, filter);
        requestedObjectIdentity = identity; EngineObjectFilter.Text = filter; EngineFilter.Text = "";
        const string status = "正在重新核对目标对象身份与脚本字段；引用关系不等于玩家归属。";
        if (engineSnapshot is {} previous) engineSnapshot = WithoutEngineFieldView(previous, status);
        engineHistory.Clear();
        ClearEngineFieldView(clearObjects: true);
        ConfigureEngineMode(generic: engineSnapshot?.GenericReadOnly == true, experimentLock: engineLockActive);
        DisplayEngineLocks();
        RefreshTrainer();
        EngineStatus.Text = status;
        EngineEvidence.Text = "只读 · 不自动递归展开 · 返回记录最多 32 条";
    }
    void EngineQuickEdit_Click(object sender, RoutedEventArgs e)
    {
        if (engineWriting) { EngineWriteStatus.Text = "上一条应用正在处理，请等待结果。"; return; }
        if (sender is not Button { Tag: string name } || engineSnapshot == null
            || EnginePlayers.SelectedItem is not PlayerChoice choice) return;
        var field = engineSnapshot.Players.FirstOrDefault(p => p.Identity == choice.Identity)?.Fields.FirstOrDefault(f => f.Name == name);
        if (field == null || !TrainerCatalog.CanApply(engineSnapshot, field))
        { EngineWriteStatus.Text = TrainerCatalog.ApplyUnavailableReason(field); return; }
        EngineGroup.SelectedIndex = 0; EngineFilter.Text = "";
        var row = (EngineFields.ItemsSource as IEnumerable<EngineFieldRow>)?.FirstOrDefault(r => r.Name == name);
        if (row == null) return;
        EngineFields.SelectedItem = row;
        EngineViewTabs.SelectedIndex = 0;
        EngineFields.ScrollIntoView(row);
        UpdateEngineEditor(true);
        EngineValue.Focus(); EngineValue.SelectAll();
        EngineWriteStatus.Text = "已选中属性；输入目标值后点击“应用”。对象或原值变化时本次拒绝写入。";
    }
    void EngineFilter_Changed(object sender, TextChangedEventArgs e) { if (EngineFields != null) DisplayEnginePlayer(false); }
    void EngineGroup_Changed(object sender, SelectionChangedEventArgs e) { if (EngineFields != null) DisplayEnginePlayer(false); }
    void EnginePaused_Changed(object sender, RoutedEventArgs e) { if (EngineTrial != null) { UpdateEngineEditor(false); RefreshTrainer(); } }
    void EngineLock_Click(object sender, RoutedEventArgs e)
    {
        if (engineSnapshot?.WavePreset?.Armed == true || pendingWavePreset != null)
        { EngineLockStateText.Text = "下一波预设监视中，请先取消预设；没有修改锁定。"; return; }
        if (engineLockBusy) return;
        if (SelectedLocked && EngineFields.SelectedItem is EngineFieldRow lockedRow)
        {
            QueueEngineLockStop(new("disable", Identity: displayedIdentity!, Field: lockedRow.Name));
            EngineLockStateText.Text = "正在解除此项；其他锁定保留。当前已发出的单次请求可能尚在结束。";
        }
        else if (EngineFields.SelectedItem is EngineFieldRow selectedRow
            && engineSnapshot != null
            && TrainerCatalog.ResolveActionPolicy(engineSnapshot, selectedRow.Field) == AttributeActionPolicy.LockOnly)
        {
            QueueEngineWrite((EnginePlayers.SelectedItem as PlayerChoice)?.Identity, selectedRow.Field,
                string.IsNullOrWhiteSpace(EngineValue.Text) ? EngineValueFormat.Input(selectedRow.Field) : EngineValue.Text, prepareLock: true);
        }
        else if (!QueueVerifiedEngineLock((EnginePlayers.SelectedItem as PlayerChoice)?.Identity,
            (EngineFields.SelectedItem as EngineFieldRow)?.Field))
        {
            EngineLockStateText.Text = "请先应用取得回读一致，再手动启用锁定；实际作用仍需在游戏核对。";
            return;
        }
        UpdateEngineEditor(false);
    }

    bool CanQueueVerifiedEngineLock(string? identity, EngineAttribute? field)
        => !engineWriting && !engineLockBusy && pendingWavePreset == null
            && engineSnapshot is { } snapshot && snapshot.WavePreset?.Armed != true
            && engineLoop?.IsCompleted == false && engineCancellation?.IsCancellationRequested == false
            && field != null && lockVerifiedWrite is { } verified && verified.Identity == identity
            && verified.StartTicks == snapshot.StartTicks && verified.MatchesField(field)
            && TrainerCatalog.CanLock(snapshot, field) && (snapshot.ExperimentalLockAvailable || EngineValueFormat.SameReading(field,field.Value,verified.NewValue));

    bool QueueVerifiedEngineLock(string? identity, EngineAttribute? field)
    {
        if (!CanQueueVerifiedEngineLock(identity, field) || lockVerifiedWrite is not { } verified) return false;
        pendingEngineLock = new("enable", verified with { UserInitiated = true });
        engineLockRequested = engineLockBusy = true;
        lastSuccessfulEngineWrite = null;
        EngineLockStateText.Text = field!.EditScale!=1 ? PanelLanguage.Message("Scale.Lock",EngineValueFormat.Display(field,verified.NewValue)) : $"正在核对{(engineSnapshot?.ExperimentalLockAvailable==true?"实验锁定（实际作用待验证）":"固定锁定")} {verified.Field} = {verified.NewValue}…";
        return true;
    }
    void EngineLockRow_Click(object sender, RoutedEventArgs e)
    {
        if (engineSnapshot?.WavePreset?.Armed == true || pendingWavePreset != null)
        { EngineLockStateText.Text = "下一波预设监视中，请先取消预设。"; return; }
        if (engineWriting || engineLockBusy || sender is not Button {DataContext: LockRow row, Tag: string action}) return;
        QueueEngineLockStop(new(action == "remove" ? "remove" : "disable", Identity:row.Identity, Field:row.Field));
        if (action == "edit")
        {
            var player = (EnginePlayers.ItemsSource as IEnumerable<PlayerChoice>)?.FirstOrDefault(p=>p.Identity==row.Identity);
            if (player != null)
            {
                EnginePlayers.SelectedItem = player;
                EngineGroup.SelectedIndex = 0;
                EngineFilter.Text = "";
                var editRow = (EngineFields.ItemsSource as IEnumerable<EngineFieldRow>)?.FirstOrDefault(f => f.Name == row.Field);
                EngineFields.SelectedItem = editRow;
                EngineViewTabs.SelectedIndex = 0;
                EngineValue.Text = editRow == null ? "" : EngineValueFormat.Input(editRow.Field with { Value = row.Value });
                EngineValue.Focus(); EngineValue.SelectAll();
            }
        }
        EngineLockStateText.Text = action == "edit" ? engineSnapshot?.ExperimentalLockAvailable==true
            ? "正在解除此项；暂停后输入新目标并应用，再手动实验锁定。实际作用待验证；其他项保留。"
            : "正在解除此项；暂停后输入新目标并应用，确认效果后重新加入。其他锁定保留。" : "正在处理此项；其他锁定保留。";
        UpdateEngineEditor(false);
    }
    void EngineTrial_Click(object sender, RoutedEventArgs e) =>
        QueueEngineWrite((EnginePlayers.SelectedItem as PlayerChoice)?.Identity,
            (EngineFields.SelectedItem as EngineFieldRow)?.Field, EngineValue.Text);

    void QueueEngineWrite(string? identity, EngineAttribute? field, string input, bool prepareLock = false, bool alreadyRaw = false,
        string? lockMode = null, double gainMultiplier = 0)
    {
        if (engineSnapshot?.WavePreset?.Armed == true || pendingWavePreset != null)
        { EngineWriteStatus.Text = "下一波预设监视中，请先取消预设再应用；没有写入。"; return; }
        if (engineLockBusy) { EngineWriteStatus.Text = "上一项锁定操作正在处理，请等待结果。"; return; }
        if (engineWriting) { EngineWriteStatus.Text = "上一条应用正在处理，请等待结果。"; return; }
        if (engineSnapshot == null || engineCancellation?.IsCancellationRequested != false || engineLoop?.IsCompleted != false)
        { EngineWriteStatus.Text = "读取会话已停止，请先点击识别 / 重新识别；没有写入。"; return; }
        if (identity == null || field == null)
        { EngineWriteStatus.Text = "请选中要应用的属性。"; return; }
        if (!prepareLock && TrainerCatalog.ResolveActionPolicy(engineSnapshot, field) == AttributeActionPolicy.LockOnly)
        { EngineWriteStatus.Text = TrainerCatalog.DescribeActionPolicy(engineSnapshot, field).Reason; return; }
        if (!TrainerCatalog.CanApply(engineSnapshot, field))
        { EngineWriteStatus.Text = TrainerCatalog.ApplyUnavailableReason(field); return; }
        var raw = EngineValueFormat.Raw(alreadyRaw ? field with { EditScale = 1, EditUnit = "" } : field, input);
        if(raw==null){EngineWriteStatus.Text=PanelLanguage.Current["Scale.Invalid"];return;}
        if (engineLocks.Any(entry => entry.Active && entry.Identity == identity && entry.Field == field.Name)
            && !(TrainerCatalog.IsGameSwitch(field) && raw == "false"))
        { EngineWriteStatus.Text = "请先解除此项锁定，再应用新值。"; return; }
        var request = new EngineWriteRequest(engineSnapshot.StartTicks, identity, field.Name, field.Type, field.Value,
            raw, EnginePaused.IsChecked == true, UserInitiated: true, PreparingLock: prepareLock)
        {
            StorageBinding = field.StorageBinding,
            DisplayScale = field.EditScale,
            DisplayUnit = field.EditUnit,
            LockMode = prepareLock ? lockMode : null,
            GainMultiplier = prepareLock ? gainMultiplier : 0
        };
        pendingEngineWrite = request;
        if (prepareLock) trainerLockIntent = request;
        engineWriting = true; EngineTrial.IsEnabled = false;
        EngineWriteStatus.Text = "正在复核对象归属、存储类型和原值…";
        engineDiagnostics.Notice($"{(prepareLock ? "应用并锁定" : "应用")}已排队。{field.Name} 目标 {raw}。", DateTimeOffset.UtcNow);
        DisplayDiagnostics();
    }
    void EnginePlayers_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (updatingPlayers || EnginePlayers.SelectedItem is not PlayerChoice choice) return;
        manualEngineObject = (choice.Identity, EngineObjectFilter.Text);
        requestedObjectIdentity = "";
        DisplayEnginePlayer(false);
        RefreshTrainer();
    }
    async void EngineStart_Click(object sender, RoutedEventArgs e) => await Guard(StartEngine);
    async void EngineStop_Click(object sender, RoutedEventArgs e) => await Guard(() => StopEngine());
    void EngineContinuousScan_Changed(object sender, RoutedEventArgs e)
    {
        bool enabled = EngineContinuousScan.IsChecked == true;
        engineContinuousScan = enabled;
        if (enabled) continuousScanImmediateRequested = true;
        trainer?.SetContinuousScan(enabled);
    }
    internal void SetContinuousScanEnabled(bool enabled)
    {
        engineContinuousScan = enabled;
        if (enabled) continuousScanImmediateRequested = true;
        if (EngineContinuousScan != null && EngineContinuousScan.IsChecked != enabled)
            EngineContinuousScan.IsChecked = enabled;
        trainer?.SetContinuousScan(enabled);
    }
    async Task EngineSmokeTest(int pid, string output)
    {
        var log = new List<string>();
        void Check(bool condition, string name) { if (!condition) throw new InvalidOperationException(name); log.Add("PASS " + name); File.WriteAllLines(output + ".log", log); }
        await ConnectProcess(pid);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        EngineSnapshot current;
        EnginePlayer selected;
        while (true)
        {
            if (engineSnapshot is { Complete: true } sample
                && (sample.Discovery is not {} progress || progress.Targeted || progress.CompletedSweeps > 0)
                && sample.Players.FirstOrDefault(candidate => candidate.Identity == displayedIdentity && candidate.Fields.Count > 0) is {} player
                && (!player.Fields.Any(field => TrainerCatalog.CanShowInQuickPanel(sample, field)) || trainer?.IsVisible == true))
            { current = sample; selected = player; break; }
            if (watch.Elapsed.TotalSeconds > 30) throw new TimeoutException(EngineStatus.Text);
            await Task.Delay(100);
        }
        Check(current.Complete, "game engine fields resolved without numeric input");
        if (!selected.Fields.Any(field => TrainerCatalog.CanShowInQuickPanel(current, field)))
        {
            Check(trainer?.IsVisible != true, "a result without a displayable field does not automatically open Quick");
            OpenTrainer(activate: false);
            Check(trainer?.IsVisible == true && trainer.Rows.Count == 0, "manual Quick omits diagnostic-only attributes");
        }
        else
            Check(trainer?.Rows.Any(row => row.ShowApply) == true, "the quick window opened automatically with applicable fields");
        var (health, _, money) = EngineSummaryFields(selected);
        if (!current.GenericReadOnly)
        {
            Check(HealthCurrent.Text == (health?.Value ?? "—"), "health card is bound to resolved field");
            Check(MoneyCurrent.Text == (money?.Value ?? "—"), "money card is bound to resolved field");
        }
        await Task.Delay(4500);
        Check(engineSnapshot is { Complete: true } && trainer is { IsVisible: true },
            "verified fields and quick window are still current after polling");
        if (!current.GenericReadOnly)
            Check(!HealthHistory.Text.Contains("秒前 —"), "actual one and three second history displayed");
        Check(scanner?.Stats.ReadBytes == 0, "numeric scanner is idle while engine reader runs");
        File.WriteAllText(output + ".json", System.Text.Json.JsonSerializer.Serialize(engineSnapshot));
        var ranking = (trainer?.Features.Items.OfType<TrainerRow>() ?? []).Select((row, index) => new
        {
            Rank = index + 1, Id = row.Mode.Field.Name, Label = row.Title, Value = row.Current
        });
        File.WriteAllText(output + ".ranking.json", System.Text.Json.JsonSerializer.Serialize(ranking));
        Capture(this, output);
        if (trainer is { IsVisible: true } quick) Capture(quick, Path.ChangeExtension(output, ".quick.png"));
        await StopEngine();
        Check(HealthCurrent.Text == "—" && engineClient == null && engineLoop == null, "pause clears stale cards and disposes child process");
        // Cancel a new discovery promptly; a later response must not populate old cards.
        await StartEngine(); await Task.Delay(100); await StopEngine();
        Check(engineSnapshot == null && HealthCurrent.Text == "—", "cancelled discovery cannot update cards");
        log.Add("COMPLETE " + DateTimeOffset.Now.ToString("O")); File.WriteAllLines(output + ".log", log);

        static void Capture(Window window, string path)
        {
            window.UpdateLayout();
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight,
                96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var stream = File.Create(path);
            encoder.Save(stream);
        }
    }
}
