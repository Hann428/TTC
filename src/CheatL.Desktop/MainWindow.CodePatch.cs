using System.Globalization;
using System.IO;
using System.Windows;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    sealed record ActiveCodePatchRow(ulong InstructionAddress, string DisplayLine);

    EngineProbeClient? codePatchClient;
    readonly SemaphoreSlim codePatchIoGate = new(1, 1);
    long codePatchSessionVersion;
    (int ProcessId, long StartTicks)? codePatchCapturedTarget;
    CancellationTokenSource? codePatchPollCts;
    EngineCodePatchStatus? lastCodePatchStatus;
    IReadOnlyList<EngineActiveCodePatchInfo> directActiveCodePatches = [];
    IReadOnlyList<EngineActiveCodePatchInfo> engineActiveCodePatches = [];
    readonly HashSet<ulong> directActivePatchAddresses = [];
    readonly HashSet<ulong> engineActivePatchAddresses = [];
    (ulong Address, int ValueSize, string Label)? codePatchDirectTarget;
    (string Identity, string FieldName, string StorageBinding, string Label)? codePatchEngineTarget;
    bool codePatchCapturedViaEngine;
    bool engineCodePatchObserving;
    bool directCodePatchObserving;
    TaskCompletionSource<EngineCodePatchStatus?>? engineRestoreAllTcs;
    bool codePatchBusy;

    async Task<EngineProbeClient> EnsureCodePatchClientAsync()
    {
        if (codePatchClient is { HasExited: false } alive) return alive;
        var dead = codePatchClient;
        codePatchClient = null;
        if (dead != null)
        {
            try { await dead.DisposeAsync(); } catch { }
        }
        var client = new EngineProbeClient(new Progress<string>(_ => { }));
        codePatchClient = client;
        return client;
    }

    async Task<EngineSnapshot> SendDirectCodePatchAsync(EngineProbeClient client, EngineRequest request, CancellationToken token)
    {
        await codePatchIoGate.WaitAsync(token);
        try
        {
            return await client.SendAsync(request, token);
        }
        finally
        {
            codePatchIoGate.Release();
        }
    }

    bool IsCodePatchSessionCurrent(Scanner connected, int pid, long ticks, long version, EngineProbeClient? expectedDirectClient = null, long snapStartTicks = 0)
    {
        if (closing || codePatchSessionVersion != version) return false;
        if (!ReferenceEquals(scanner, connected)) return false;
        if (connected.Memory.ProcessId != pid || connected.Memory.StartTicks != ticks) return false;
        if (snapStartTicks != 0 && snapStartTicks != ticks) return false;
        if (expectedDirectClient != null && !ReferenceEquals(codePatchClient, expectedDirectClient)) return false;
        return true;
    }

    internal void CompleteEngineRestoreAllSignal(EngineCodePatchStatus? status)
    {
        var tcs = Interlocked.Exchange(ref engineRestoreAllTcs, null);
        tcs?.TrySetResult(status);
    }

    internal async Task<bool> FlushEngineCodePatchesAsync()
    {
        bool hadEnginePatches = engineActiveCodePatches.Count > 0 || engineActivePatchAddresses.Count > 0;
        bool needsEngineCleanup = hadEnginePatches || engineCodePatchObserving || codePatchCapturedViaEngine;
        if (!needsEngineCleanup) return true;
        if (engineClient == null || scanner is not { Memory.IsAlive: true } live)
            return !hadEnginePatches;

        int waitMs = hadEnginePatches ? 4000 : 1500;
        if (engineLoop is { IsCompleted: false })
        {
            var tcs = new TaskCompletionSource<EngineCodePatchStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var prev = Interlocked.Exchange(ref engineRestoreAllTcs, tcs);
            prev?.TrySetResult(null);
            try
            {
                QueueEngineCodePatchRequest(new EngineCodePatchRequest("restore_all"));
                var completed = await Task.WhenAny(tcs.Task, Task.Delay(waitMs));
                if (completed == tcs.Task && await tcs.Task is { } st)
                {
                    engineCodePatchObserving = st.Observing;
                    return (st.ActivePatches?.Count ?? 0) == 0;
                }
            }
            catch { }
            finally
            {
                Interlocked.CompareExchange(ref engineRestoreAllTcs, null, tcs);
            }
            return engineActiveCodePatches.Count == 0 && engineActivePatchAddresses.Count == 0;
        }

        // Engine loop already terminated (e.g. read error) while engine client is still alive with active patches: restore directly.
        if (hadEnginePatches && !engineClient.HasExited)
        {
            try
            {
                using var cts = new CancellationTokenSource(waitMs);
                var snap = await engineClient.SendAsync(new EngineRequest(live.Memory.ProcessId,
                    CodePatch: new EngineCodePatchRequest("restore_all")), cts.Token);
                if (snap.CodePatchStatus is { } st)
                {
                    ApplyCodePatchStatus(st, fromEngine: true);
                    return (st.ActivePatches?.Count ?? 0) == 0;
                }
            }
            catch { }
        }
        return engineActiveCodePatches.Count == 0 && engineActivePatchAddresses.Count == 0;
    }

    async Task ReleaseCodePatchClientAsync()
    {
        codePatchSessionVersion++;
        CancelCodePatchPolling();
        bool engineConfirmed = await FlushEngineCodePatchesAsync();

        bool hadDirectPatches = directActiveCodePatches.Count > 0 || directActivePatchAddresses.Count > 0;
        bool directConfirmed = !hadDirectPatches;
        var client = codePatchClient;
        if (client != null)
        {
            bool needsDirectRpc = hadDirectPatches || directCodePatchObserving || !client.HasExited;
            if (needsDirectRpc && !client.HasExited && scanner is { Memory.IsAlive: true } live)
            {
                int timeoutMs = hadDirectPatches ? 5000 : 1500;
                bool entered = false;
                try
                {
                    entered = await codePatchIoGate.WaitAsync(timeoutMs);
                    if (entered && !client.HasExited)
                    {
                        using var cts = new CancellationTokenSource(timeoutMs);
                        var snap = await client.SendAsync(new EngineRequest(live.Memory.ProcessId,
                            CodePatch: new EngineCodePatchRequest("restore_all")), cts.Token);
                        if (snap.CodePatchStatus is { } st)
                        {
                            directActiveCodePatches = st.ActivePatches ?? [];
                            directActivePatchAddresses.Clear();
                            foreach (var p in directActiveCodePatches) directActivePatchAddresses.Add(p.InstructionAddress);
                            directCodePatchObserving = st.Observing;
                            directConfirmed = directActiveCodePatches.Count == 0;
                        }
                    }
                }
                catch { }
                finally
                {
                    if (entered) codePatchIoGate.Release();
                }
            }
            if (directConfirmed || closing || client.HasExited)
            {
                if (ReferenceEquals(codePatchClient, client)) codePatchClient = null;
                try { await client.DisposeAsync(); } catch { }
            }
        }

        if ((!directConfirmed || !engineConfirmed) && !closing)
        {
            var merged = new List<EngineActiveCodePatchInfo>(directActiveCodePatches.Count + engineActiveCodePatches.Count);
            merged.AddRange(directActiveCodePatches);
            merged.AddRange(engineActiveCodePatches);
            string warn = "警告：未能确认全部代码补丁已还原，已保留活动补丁记录，请重试「全部还原」。";
            lastCodePatchStatus = new EngineCodePatchStatus(false, warn, false, 0, null, merged);
            codePatchCapturedTarget = null;
            UpdateCodePatchUi();
            return;
        }

        lastCodePatchStatus = null;
        codePatchCapturedTarget = null;
        directActiveCodePatches = [];
        engineActiveCodePatches = [];
        directActivePatchAddresses.Clear();
        engineActivePatchAddresses.Clear();
        codePatchDirectTarget = null;
        codePatchEngineTarget = null;
        codePatchCapturedViaEngine = false;
        engineCodePatchObserving = false;
        directCodePatchObserving = false;
        UpdateCodePatchUi();
    }

    void CancelCodePatchPolling()
    {
        var cts = codePatchPollCts;
        codePatchPollCts = null;
        if (cts != null)
        {
            // Only cancel here; the owning polling task disposes its own CTS in finally to avoid ObjectDisposedException races.
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    bool TryResolveCodePatchTarget(
        out bool useEngineClient,
        out ulong directAddress,
        out int directSize,
        out string label,
        out (string Identity, string FieldName, string StorageBinding) engineRef)
    {
        useEngineClient = false;
        directAddress = 0;
        directSize = 4;
        label = "";
        engineRef = ("", "", "");

        if (scanner is not { Memory.IsAlive: true } connected)
            return false;

        if (!string.IsNullOrWhiteSpace(selectedId)
            && connected.TryGetCandidateTarget(selectedId, out ulong candAddr, out NumberKind candKind, out string candName))
        {
            directAddress = candAddr;
            directSize = Numbers.Size(candKind);
            label = string.IsNullOrWhiteSpace(candName) ? selectedId : candName;
            return true;
        }

        if (codePatchDirectTarget is { } direct)
        {
            directAddress = direct.Address;
            directSize = direct.ValueSize;
            label = direct.Label;
            return true;
        }

        if (codePatchEngineTarget is { } eng && engineClient != null)
        {
            useEngineClient = true;
            label = eng.Label;
            engineRef = (eng.Identity, eng.FieldName, eng.StorageBinding);
            return true;
        }

        return false;
    }

    internal void OpenCodePatchFromTrainer(string identity, string fieldIdentifier, string? storageBinding, string displayTitle, string typeName)
    {
        if (closing || scanner is not { Memory.IsAlive: true } connected)
        {
            Tell("请先连接目标游戏进程。");
            return;
        }
        ModeTabs.SelectedIndex = 1;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        CandidateEditDetails.IsExpanded = true;

        string cleanLabel = string.IsNullOrWhiteSpace(displayTitle) ? fieldIdentifier : displayTitle;
        if (connected.TryGetCandidateTarget(fieldIdentifier, out ulong addr, out NumberKind kind, out string name))
        {
            codePatchDirectTarget = (addr, Numbers.Size(kind), string.IsNullOrWhiteSpace(cleanLabel) ? name : cleanLabel);
            codePatchEngineTarget = null;
            if (CandidateGrid.ItemsSource is IReadOnlyList<CandidateView> rows
                && rows.FirstOrDefault(r => HasCandidateType(r, fieldIdentifier)) is { } match)
            {
                CandidateGrid.SelectedItem = match;
                CandidateGrid.ScrollIntoView(match);
                selectedId = fieldIdentifier;
            }
            _ = StartCodePatchObserveAsync();
            return;
        }

        if (engineClient != null && !string.IsNullOrWhiteSpace(fieldIdentifier))
        {
            selectedId = null;
            if (CandidateGrid != null) CandidateGrid.SelectedItem = null;
            codePatchDirectTarget = null;
            codePatchEngineTarget = (identity, fieldIdentifier, storageBinding ?? "", cleanLabel);
            _ = StartCodePatchObserveAsync();
            return;
        }

        CodePatchSummaryText.Text = $"「{cleanLabel}」尚未绑定到独立标量地址；请先在第 2 页扫描定位该数值，再点击「捕获写入指令」。";
        UpdateCodePatchUi();
    }

    async void CodePatchObserve_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (lastCodePatchStatus?.Observing == true)
            {
                await StopCodePatchObserveAsync();
                return;
            }
            await StartCodePatchObserveAsync(captureReadWrite: false);
        }
        catch (Exception ex) { HandleCodePatchUiException(ex); }
    }

    async void CodePatchAccess_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (lastCodePatchStatus?.Observing == true)
            {
                await StopCodePatchObserveAsync();
                return;
            }
            await StartCodePatchObserveAsync(captureReadWrite: true);
        }
        catch (Exception ex) { HandleCodePatchUiException(ex); }
    }

    async void CodePatchNop_Click(object sender, RoutedEventArgs e)
    {
        try { await ApplyCapturedCodePatchAsync("apply_nop"); }
        catch (Exception ex) { HandleCodePatchUiException(ex); }
    }

    async void CodePatchNonDec_Click(object sender, RoutedEventArgs e)
    {
        try { await ApplyCapturedCodePatchAsync("apply_non_decreasing"); }
        catch (Exception ex) { HandleCodePatchUiException(ex); }
    }

    async void CodePatchFixed_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string raw = (CodePatchFixedInput?.Text ?? "").Trim();
            if (raw.Length == 0) raw = (WriteValue?.Text ?? "").Trim();
            if (raw.Length == 0)
            {
                CodePatchSummaryText.Text = "请先在右侧输入框填写要固定写入的目标值（如 999 或 100.5）。";
                return;
            }
            await ApplyCapturedCodePatchAsync("apply_fixed_value", fixedValue: raw);
        }
        catch (Exception ex) { HandleCodePatchUiException(ex); }
    }

    async void CodePatchFactionOhk_Click(object sender, RoutedEventArgs e)
    {
        try { await ApplyCapturedCodePatchAsync("apply_faction_ohk"); }
        catch (Exception ex) { HandleCodePatchUiException(ex); }
    }

    async void CodePatchFactionDmg_Click(object sender, RoutedEventArgs e)
    {
        try { await ApplyCapturedCodePatchAsync("apply_faction_damage_mult"); }
        catch (Exception ex) { HandleCodePatchUiException(ex); }
    }

    async void CodePatchCostBranch_Click(object sender, RoutedEventArgs e)
    {
        try { await ApplyCapturedCodePatchAsync("apply_cost_branch_bypass"); }
        catch (Exception ex) { HandleCodePatchUiException(ex); }
    }

    async void CodePatchRestoreOne_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is System.Windows.Controls.Button { Tag: ulong addr })
                await RestoreSingleCodePatchAsync(addr);
        }
        catch (Exception ex) { HandleCodePatchUiException(ex); }
    }

    async void CodePatchRestore_Click(object sender, RoutedEventArgs e)
    {
        try { await RestoreAllCodePatchesAsync(); }
        catch (Exception ex) { HandleCodePatchUiException(ex); }
    }

    void HandleCodePatchUiException(Exception ex)
    {
        if (closing) return;
        if (CodePatchSummaryText != null)
            CodePatchSummaryText.Text = "代码补丁操作异常：" + ex.Message;
        UpdateCodePatchUi();
    }

    async Task StartCodePatchObserveAsync(bool captureReadWrite = false)
    {
        if (closing || codePatchBusy) return;
        if (!TryResolveCodePatchTarget(out bool useEngine, out ulong addr, out int size, out string label, out var eng))
        {
            CodePatchSummaryText.Text = "请先在第 2 页选中一个已定位的标量候选，或从快捷窗右键标量属性进入。";
            UpdateCodePatchUi();
            return;
        }
        var connected = scanner!;
        int pid = connected.Memory.ProcessId;
        long ticks = connected.Memory.StartTicks;
        long version = codePatchSessionVersion;
        CancelCodePatchPolling();

        string observeAction = captureReadWrite ? "observe_access" : "observe_writers";
        var req = useEngine
            ? new EngineCodePatchRequest(observeAction, TargetAddress: 0, ValueSize: 4, FieldLabel: label,
                Identity: eng.Identity, FieldName: eng.FieldName, StorageBinding: eng.StorageBinding)
            : new EngineCodePatchRequest(observeAction, TargetAddress: addr, ValueSize: size, FieldLabel: label);

        if (useEngine)
        {
            // Mutual exclusion: if direct channel was observing DR0, disarm it first before arming engine DR0.
            if (directCodePatchObserving && codePatchClient is { HasExited: false } prevDirect)
            {
                directCodePatchObserving = false;
                try
                {
                    using var stopCts = new CancellationTokenSource(1500);
                    await SendDirectCodePatchAsync(prevDirect,
                        new EngineRequest(pid, CodePatch: new EngineCodePatchRequest("stop_observe")), stopCts.Token);
                }
                catch { }
                if (!IsCodePatchSessionCurrent(connected, pid, ticks, version)) return;
            }
            codePatchCapturedViaEngine = true;
            engineCodePatchObserving = true;
            codePatchCapturedTarget = null;
            string pendingMsg = captureReadWrite
                ? $"正在通过引擎会话对「{label}」开启 DR0 读写访问观察（纯只读）…"
                : $"正在通过引擎会话对「{label}」开启 DR0 只读写入观察…";
            // Reset stale CapturedWriter / Success=false from prior captures before polling begins so tick 1 cannot short-circuit and leak DR0.
            lastCodePatchStatus = new EngineCodePatchStatus(
                Success: true,
                Message: pendingMsg,
                Observing: true,
                ObservedDataAddress: 0,
                CapturedWriter: null,
                ActivePatches: lastCodePatchStatus?.ActivePatches ?? []);
            QueueEngineCodePatchRequest(req);
            StartEngineCodePatchPollLoop(connected, pid, ticks, version);
            UpdateCodePatchUi();
            return;
        }

        // Mutual exclusion: if engine channel was observing DR0, stop it before arming direct DR0.
        if (engineCodePatchObserving && engineClient != null)
        {
            engineCodePatchObserving = false;
            QueueEngineCodePatchRequest(new EngineCodePatchRequest("stop_observe"));
        }

        codePatchCapturedViaEngine = false;
        codePatchBusy = true;
        UpdateCodePatchUi();
        try
        {
            var client = await EnsureCodePatchClientAsync();
            if (!IsCodePatchSessionCurrent(connected, pid, ticks, version, client)) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var snap = await SendDirectCodePatchAsync(client, new EngineRequest(pid, CodePatch: req), cts.Token);
            if (!IsCodePatchSessionCurrent(connected, pid, ticks, version, client, snap.StartTicks)) return;
            if (snap.CodePatchStatus is { } status)
                ApplyCodePatchStatus(status, fromEngine: false);
            if (lastCodePatchStatus?.Observing == true)
                StartDirectCodePatchPollLoop(connected, client, pid, ticks, version);
        }
        catch (Exception ex)
        {
            if (IsCodePatchSessionCurrent(connected, pid, ticks, version))
                CodePatchSummaryText.Text = "开启 DR0 观察失败：" + ex.Message;
        }
        finally
        {
            codePatchBusy = false;
            if (!closing) UpdateCodePatchUi();
        }
    }

    void StartDirectCodePatchPollLoop(Scanner connected, EngineProbeClient client, int pid, long ticks, long version)
    {
        CancelCodePatchPolling();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        codePatchPollCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                bool stillObserving = true;
                for (int i = 0; i < 48 && !token.IsCancellationRequested; i++)
                {
                    await Task.Delay(250, token);
                    if (token.IsCancellationRequested || closing || Dispatcher.HasShutdownStarted)
                    {
                        stillObserving = false;
                        break;
                    }
                    await codePatchIoGate.WaitAsync(token);
                    EngineSnapshot snap;
                    try
                    {
                        if (token.IsCancellationRequested || closing || codePatchSessionVersion != version
                            || !ReferenceEquals(codePatchClient, client) || client.HasExited
                            || !ReferenceEquals(scanner, connected) || connected.Memory.ProcessId != pid
                            || connected.Memory.StartTicks != ticks || !connected.Memory.IsAlive)
                        {
                            stillObserving = false;
                            break;
                        }
                        // Use a dedicated per-RPC timeout token (6s) instead of the poll cancellation token so cancelling polling never kills the probe mid-RPC.
                        using var rpcCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                        snap = await client.SendAsync(
                            new EngineRequest(pid, CodePatch: new EngineCodePatchRequest("poll_writers")),
                            rpcCts.Token);
                    }
                    finally
                    {
                        codePatchIoGate.Release();
                    }
                    bool keepGoing = false;
                    if (token.IsCancellationRequested || closing || Dispatcher.HasShutdownStarted) break;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested || !IsCodePatchSessionCurrent(connected, pid, ticks, version, client, snap.StartTicks))
                            return;
                        if (snap.CodePatchStatus is { } st)
                            ApplyCodePatchStatus(st, fromEngine: false);
                        keepGoing = lastCodePatchStatus?.Observing == true && lastCodePatchStatus.CapturedWriter == null;
                    });
                    stillObserving = keepGoing;
                    if (!keepGoing) break;
                }
                if (!token.IsCancellationRequested && stillObserving && !closing && !Dispatcher.HasShutdownStarted)
                {
                    await codePatchIoGate.WaitAsync(token);
                    EngineSnapshot? stopSnap = null;
                    try
                    {
                        if (!token.IsCancellationRequested && !closing && codePatchSessionVersion == version
                            && ReferenceEquals(codePatchClient, client) && !client.HasExited
                            && ReferenceEquals(scanner, connected) && connected.Memory.ProcessId == pid
                            && connected.Memory.StartTicks == ticks && connected.Memory.IsAlive)
                        {
                            using var stopCts = new CancellationTokenSource(2000);
                            stopSnap = await client.SendAsync(
                                new EngineRequest(pid, CodePatch: new EngineCodePatchRequest("stop_observe")), stopCts.Token);
                        }
                    }
                    finally
                    {
                        codePatchIoGate.Release();
                    }
                    if (stopSnap != null && !token.IsCancellationRequested && !closing && !Dispatcher.HasShutdownStarted)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (token.IsCancellationRequested || !IsCodePatchSessionCurrent(connected, pid, ticks, version, client, stopSnap.StartTicks))
                                return;
                            if (stopSnap.CodePatchStatus is { } st)
                                ApplyCodePatchStatus(st with { Message = "12 秒内未捕获到写入指令，已自动停止 DR0 观察。请确认游戏中该数值发生变化后重试。" }, fromEngine: false);
                        });
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (OperationCanceledException)
            {
                // Per-RPC timeout (rpcCts fired while poll token was still live): surface timeout & converge UI Observing=false.
                if (!closing && !Dispatcher.HasShutdownStarted)
                {
                    try
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (token.IsCancellationRequested || !IsCodePatchSessionCurrent(connected, pid, ticks, version)) return;
                            directCodePatchObserving = false;
                            if (lastCodePatchStatus is { } st)
                                lastCodePatchStatus = st with { Observing = false, Message = "DR0 轮询超时，已停止观察；若存在活动补丁请核对还原状态。" };
                            else if (CodePatchSummaryText != null)
                                CodePatchSummaryText.Text = "DR0 轮询超时，已停止观察；若存在活动补丁请核对还原状态。";
                            UpdateCodePatchUi();
                        });
                    }
                    catch (OperationCanceledException) { }
                }
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && !closing && !Dispatcher.HasShutdownStarted)
                {
                    try
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (token.IsCancellationRequested || !IsCodePatchSessionCurrent(connected, pid, ticks, version, client)) return;
                            if (CodePatchSummaryText != null) CodePatchSummaryText.Text = "DR0 轮询中止：" + ex.Message;
                            UpdateCodePatchUi();
                        });
                    }
                    catch (OperationCanceledException) { }
                }
            }
            finally
            {
                if (ReferenceEquals(codePatchPollCts, cts)) codePatchPollCts = null;
                cts.Dispose();
            }
        });
    }

    void StartEngineCodePatchPollLoop(Scanner connected, int pid, long ticks, long version)
    {
        CancelCodePatchPolling();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        codePatchPollCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                bool capturedOrStopped = false;
                for (int i = 0; i < 24 && !token.IsCancellationRequested; i++)
                {
                    await Task.Delay(500, token);
                    if (token.IsCancellationRequested || closing || codePatchSessionVersion != version
                        || engineClient == null || !ReferenceEquals(scanner, connected)
                        || connected.Memory.ProcessId != pid || connected.Memory.StartTicks != ticks || !connected.Memory.IsAlive)
                    {
                        capturedOrStopped = true;
                        break;
                    }
                    bool done = false;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested || !IsCodePatchSessionCurrent(connected, pid, ticks, version)
                            || engineClient == null || !connected.Memory.IsAlive)
                        {
                            done = true;
                            return;
                        }
                        if (lastCodePatchStatus?.CapturedWriter != null || lastCodePatchStatus?.Success == false)
                        {
                            done = true;
                            return;
                        }
                        if (pendingEngineCodePatches.Count == 0)
                            QueueEngineCodePatchRequest(new EngineCodePatchRequest("poll_writers"));
                    });
                    if (done)
                    {
                        capturedOrStopped = true;
                        break;
                    }
                }
                if (!capturedOrStopped && !token.IsCancellationRequested && !closing)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!token.IsCancellationRequested && IsCodePatchSessionCurrent(connected, pid, ticks, version)
                            && engineClient != null && connected.Memory.IsAlive && lastCodePatchStatus?.CapturedWriter == null)
                        {
                            QueueEngineCodePatchRequest(new EngineCodePatchRequest("stop_observe"));
                            if (lastCodePatchStatus is { Observing: true } st)
                                lastCodePatchStatus = st with { Observing = false, Message = "12 秒内未捕获到写入指令，已自动停止 DR0 观察。请确认游戏中该数值发生变化后重试。" };
                            else
                                CodePatchSummaryText.Text = "12 秒内未捕获到写入指令，已自动停止 DR0 观察。";
                            UpdateCodePatchUi();
                        }
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
            finally
            {
                if (ReferenceEquals(codePatchPollCts, cts)) codePatchPollCts = null;
                cts.Dispose();
            }
        });
    }

    async Task StopCodePatchObserveAsync()
    {
        if (closing || codePatchBusy) return;
        CancelCodePatchPolling();
        if (scanner is not { Memory.IsAlive: true } live) return;
        int pid = live.Memory.ProcessId;
        long ticks = live.Memory.StartTicks;
        long version = codePatchSessionVersion;
        var req = new EngineCodePatchRequest("stop_observe");
        if (codePatchCapturedViaEngine && engineClient != null)
        {
            QueueEngineCodePatchRequest(req);
            UpdateCodePatchUi();
            return;
        }
        var client = codePatchClient;
        if (client == null || client.HasExited) return;
        codePatchBusy = true;
        UpdateCodePatchUi();
        try
        {
            using var cts = new CancellationTokenSource(3000);
            var snap = await SendDirectCodePatchAsync(client, new EngineRequest(pid, CodePatch: req), cts.Token);
            if (!IsCodePatchSessionCurrent(live, pid, ticks, version, client, snap.StartTicks)) return;
            if (snap.CodePatchStatus is { } st) ApplyCodePatchStatus(st, fromEngine: false);
        }
        catch (Exception ex)
        {
            if (IsCodePatchSessionCurrent(live, pid, ticks, version, client))
                CodePatchSummaryText.Text = "停止观察失败：" + ex.Message;
        }
        finally
        {
            codePatchBusy = false;
            if (!closing) UpdateCodePatchUi();
        }
    }

    async Task<(bool Applied, string Message)> ApplyCapturedCodePatchAsync(string action, string fixedValue = "")
    {
        if (closing || codePatchBusy || scanner is not { Memory.IsAlive: true } live)
            return (false, "当前会话忙或进程未连接。");
        int pid = live.Memory.ProcessId;
        long ticks = live.Memory.StartTicks;
        long version = codePatchSessionVersion;
        var writer = lastCodePatchStatus?.CapturedWriter;
        if (writer == null)
        {
            CodePatchSummaryText.Text = "尚未捕获写入指令，请先点击「捕获写入指令」。";
            return (false, CodePatchSummaryText.Text);
        }
        if (codePatchCapturedTarget is { } cap && (cap.ProcessId != pid || cap.StartTicks != ticks))
        {
            CodePatchSummaryText.Text = "捕获的写入指令属于先前进程会话，已拒绝部署；请重新捕获写入指令。";
            UpdateCodePatchUi();
            return (false, CodePatchSummaryText.Text);
        }
        if (action == "apply_nop" && !writer.CanSafeNop)
        {
            CodePatchSummaryText.Text = "当前写入指令未通过安全 NOP 门槛，已拒绝部署。";
            return (false, CodePatchSummaryText.Text);
        }
        if (action == "apply_non_decreasing" && !writer.CanNonDecreasingDetour)
        {
            CodePatchSummaryText.Text = "当前写入指令不支持安全只增不减跳板，已拒绝部署。";
            return (false, CodePatchSummaryText.Text);
        }
        if (action == "apply_fixed_value" && !writer.CanFixedValueDetour)
        {
            CodePatchSummaryText.Text = "当前写入指令不支持固定值覆写跳板，已拒绝部署。";
            return (false, CodePatchSummaryText.Text);
        }
        if (action is ("apply_faction_ohk" or "apply_faction_damage_mult") && !writer.CanNonDecreasingDetour)
        {
            CodePatchSummaryText.Text = "当前血量写入指令不支持阵营区分反向伤害跳板，已拒绝部署。";
            return (false, CodePatchSummaryText.Text);
        }
        CancelCodePatchPolling();
        IReadOnlyList<ulong>? alliedAddresses = null;
        if (action is ("apply_faction_ohk" or "apply_faction_damage_mult"))
        {
            var allies = new List<ulong>(8);
            ulong primaryObs = lastCodePatchStatus?.ObservedDataAddress ?? 0;
            if (primaryObs >= 0x10000UL) allies.Add(primaryObs);
            if (engineSnapshot != null)
            {
                foreach (var pl in engineSnapshot.Players)
                {
                    foreach (var f in pl.Fields)
                    {
                        if (allies.Count >= 8) break;
                        if (f.Type == "Bool" || string.IsNullOrEmpty(f.StorageBinding)) continue;
                        string tok = EngineFieldNames.GameplayToken(EngineFieldNames.SemanticKey(f.Name));
                        if (!EngineFieldNames.IsCurrentHealth(tok)) continue;
                        string bind = f.StorageBinding;
                        int colon = bind.IndexOf(':');
                        string hexPart = colon > 0 ? bind[..colon] : bind;
                        if (hexPart.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hexPart = hexPart[2..];
                        if (ulong.TryParse(hexPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong addr)
                            && addr >= 0x10000UL && !allies.Contains(addr))
                        {
                            allies.Add(addr);
                        }
                    }
                    if (allies.Count >= 8) break;
                }
            }
            if (allies.Count > 0) alliedAddresses = allies;
        }
        var req = new EngineCodePatchRequest(action, TargetAddress: writer.InstructionAddress,
            OriginalHex: writer.OriginalHex, FixedValue: fixedValue,
            AlliedAddresses: alliedAddresses,
            Multiplier: action == "apply_faction_damage_mult" ? 5 : 0,
            ProtectAllies: action is ("apply_faction_ohk" or "apply_faction_damage_mult"));

        if (codePatchCapturedViaEngine && engineClient != null)
        {
            if (directActivePatchAddresses.Contains(writer.InstructionAddress))
            {
                CodePatchSummaryText.Text = "该指令地址已在直连通道存在活动补丁，请先还原后再部署。";
                return (false, CodePatchSummaryText.Text);
            }
            QueueEngineCodePatchRequest(req);
            CodePatchSummaryText.Text = action switch
            {
                "apply_non_decreasing" => "正在部署条件只增不减跳板…",
                "apply_fixed_value" => $"正在部署固定写入跳板（目标 {fixedValue}）…",
                "apply_faction_ohk" => "正在部署阵营一击必杀跳板（已保护己方地址）…",
                "apply_faction_damage_mult" => "正在部署阵营伤害 ×5 跳板（已保护己方地址）…",
                "apply_cost_branch_bypass" => "正在扫描并跳过扣减前资源校验分支…",
                _ => "正在部署 NOP 拦截补丁…"
            };
            return (true, CodePatchSummaryText.Text);
        }

        if (engineActivePatchAddresses.Contains(writer.InstructionAddress))
        {
            CodePatchSummaryText.Text = "该指令地址已在引擎通道存在活动补丁，请先还原后再部署。";
            return (false, CodePatchSummaryText.Text);
        }

        codePatchBusy = true;
        UpdateCodePatchUi();
        try
        {
            var client = await EnsureCodePatchClientAsync();
            if (!IsCodePatchSessionCurrent(live, pid, ticks, version, client))
                return (false, "目标会话已切换，已取消部署。");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var snap = await SendDirectCodePatchAsync(client, new EngineRequest(pid, CodePatch: req), cts.Token);
            if (!IsCodePatchSessionCurrent(live, pid, ticks, version, client, snap.StartTicks))
                return (false, "目标会话已切换，已丢弃过期补丁回执。");
            if (snap.CodePatchStatus is { } st)
            {
                ApplyCodePatchStatus(st, fromEngine: false);
                RecordAppliedCodePatchExperience(writer.Summary, action, st.Success);
                return (st.Success, st.Message ?? (st.Success ? "已部署代码补丁。" : "代码补丁未生效。"));
            }
            return (false, "探针未返回代码补丁状态。");
        }
        catch (Exception ex)
        {
            if (IsCodePatchSessionCurrent(live, pid, ticks, version))
                CodePatchSummaryText.Text = "部署代码补丁失败：" + ex.Message;
            return (false, "部署代码补丁失败：" + ex.Message);
        }
        finally
        {
            codePatchBusy = false;
            if (!closing) UpdateCodePatchUi();
        }
    }

    async Task RestoreSingleCodePatchAsync(ulong instructionAddress)
    {
        if (closing || codePatchBusy || scanner is not { Memory.IsAlive: true } live) return;
        int pid = live.Memory.ProcessId;
        long ticks = live.Memory.StartTicks;
        long version = codePatchSessionVersion;
        var req = new EngineCodePatchRequest("restore", TargetAddress: instructionAddress);
        bool inEngine = engineActivePatchAddresses.Contains(instructionAddress);
        bool inDirect = directActivePatchAddresses.Contains(instructionAddress);
        if (!inEngine && !inDirect)
        {
            inEngine = codePatchCapturedViaEngine;
            inDirect = !codePatchCapturedViaEngine;
        }
        if (inEngine && engineClient != null)
            QueueEngineCodePatchRequest(req);
        if (!inDirect) return;
        var client = codePatchClient;
        if (client == null || client.HasExited) return;
        codePatchBusy = true;
        UpdateCodePatchUi();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var snap = await SendDirectCodePatchAsync(client, new EngineRequest(pid, CodePatch: req), cts.Token);
            if (!IsCodePatchSessionCurrent(live, pid, ticks, version, client, snap.StartTicks)) return;
            if (snap.CodePatchStatus is { } st) ApplyCodePatchStatus(st, fromEngine: false);
        }
        catch (Exception ex)
        {
            if (IsCodePatchSessionCurrent(live, pid, ticks, version, client))
                CodePatchSummaryText.Text = "还原单条补丁失败：" + ex.Message;
        }
        finally
        {
            codePatchBusy = false;
            if (!closing) UpdateCodePatchUi();
        }
    }

    internal async Task RestoreAllCodePatchesAsync()
    {
        if (closing || codePatchBusy) return;
        CancelCodePatchPolling();
        if (scanner is not { Memory.IsAlive: true } live)
        {
            await ReleaseCodePatchClientAsync();
            return;
        }
        int pid = live.Memory.ProcessId;
        long ticks = live.Memory.StartTicks;
        long version = codePatchSessionVersion;
        var req = new EngineCodePatchRequest("restore_all");
        if ((codePatchCapturedViaEngine || codePatchEngineTarget != null || engineCodePatchObserving || engineActiveCodePatches.Count > 0 || engineActivePatchAddresses.Count > 0) && engineClient != null)
            QueueEngineCodePatchRequest(req);

        var client = codePatchClient;
        if (client != null && !client.HasExited)
        {
            codePatchBusy = true;
            UpdateCodePatchUi();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var snap = await SendDirectCodePatchAsync(client, new EngineRequest(pid, CodePatch: req), cts.Token);
                if (!IsCodePatchSessionCurrent(live, pid, ticks, version, client, snap.StartTicks)) return;
                if (snap.CodePatchStatus is { } st) ApplyCodePatchStatus(st, fromEngine: false);
            }
            catch (Exception ex)
            {
                if (IsCodePatchSessionCurrent(live, pid, ticks, version, client))
                    CodePatchSummaryText.Text = "还原代码补丁失败：" + ex.Message;
            }
            finally
            {
                codePatchBusy = false;
                if (!closing) UpdateCodePatchUi();
            }
        }
    }

    internal void ApplyCodePatchStatus(EngineCodePatchStatus status, bool fromEngine = true)
    {
        var incoming = status.ActivePatches ?? [];
        if (fromEngine)
        {
            engineActiveCodePatches = incoming;
            engineCodePatchObserving = status.Observing;
            engineActivePatchAddresses.Clear();
            foreach (var p in incoming) engineActivePatchAddresses.Add(p.InstructionAddress);
        }
        else
        {
            directActiveCodePatches = incoming;
            directCodePatchObserving = status.Observing;
            directActivePatchAddresses.Clear();
            foreach (var p in incoming) directActivePatchAddresses.Add(p.InstructionAddress);
        }

        var merged = new List<EngineActiveCodePatchInfo>(directActiveCodePatches.Count + engineActiveCodePatches.Count);
        var seen = new HashSet<ulong>();
        foreach (var p in directActiveCodePatches)
        {
            if (seen.Add(p.InstructionAddress))
                merged.Add(p);
        }
        foreach (var p in engineActiveCodePatches)
        {
            if (seen.Add(p.InstructionAddress))
                merged.Add(p);
        }

        bool ownsCurrentCapture = lastCodePatchStatus == null || fromEngine == codePatchCapturedViaEngine;
        if (ownsCurrentCapture)
        {
            lastCodePatchStatus = status with { ActivePatches = merged };
            if (status.CapturedWriter != null && scanner is { Memory.IsAlive: true } capLive)
                codePatchCapturedTarget = (capLive.Memory.ProcessId, capLive.Memory.StartTicks);
            else if (status.CapturedWriter == null)
                codePatchCapturedTarget = null;
            if (!status.Observing)
                CancelCodePatchPolling();
        }
        else
        {
            // Cross-channel update (e.g. engine snapshot arriving while direct DR0 capture is active):
            // keep the active channel's Observing/CapturedWriter intact and only merge active patches.
            lastCodePatchStatus = lastCodePatchStatus! with
            {
                ActivePatches = merged,
                Message = string.IsNullOrWhiteSpace(status.Message) ? lastCodePatchStatus.Message : status.Message
            };
        }
        UpdateCodePatchUi();
    }

    void UpdateCodePatchUi()
    {
        if (CodePatchObserveButton == null || CodePatchNopButton == null
            || CodePatchNonDecButton == null || CodePatchRestoreButton == null || CodePatchSummaryText == null)
            return;

        bool alive = scanner is { Memory.IsAlive: true };
        bool observing = lastCodePatchStatus?.Observing == true;
        var writer = lastCodePatchStatus?.CapturedWriter;
        int activeCount = lastCodePatchStatus?.ActivePatches?.Count ?? 0;

        CodePatchObserveButton.Content = observing ? "停止观察" : PanelLanguage.Current["Main.CaptureWriter"];
        CodePatchObserveButton.IsEnabled = alive && !codePatchBusy;
        if (ReverseDissectHostButton != null)
            ReverseDissectHostButton.IsEnabled = alive && !codePatchBusy;
        if (CodePatchAccessButton != null)
            CodePatchAccessButton.IsEnabled = alive && !codePatchBusy && !observing;
        CodePatchNopButton.IsEnabled = alive && !codePatchBusy && !observing && writer is { CanSafeNop: true };
        CodePatchNonDecButton.IsEnabled = alive && !codePatchBusy && !observing && writer is { CanNonDecreasingDetour: true };
        if (CodePatchFixedButton != null)
            CodePatchFixedButton.IsEnabled = alive && !codePatchBusy && !observing && writer is { CanFixedValueDetour: true };
        if (CodePatchFactionOhkButton != null)
            CodePatchFactionOhkButton.IsEnabled = alive && !codePatchBusy && !observing && writer is { CanNonDecreasingDetour: true };
        if (CodePatchFactionDmgButton != null)
            CodePatchFactionDmgButton.IsEnabled = alive && !codePatchBusy && !observing && writer is { CanNonDecreasingDetour: true };
        if (CodePatchCostBranchButton != null)
            CodePatchCostBranchButton.IsEnabled = alive && !codePatchBusy && !observing && writer != null;
        CodePatchRestoreButton.IsEnabled = alive && !codePatchBusy && activeCount > 0;

        if (CodePatchActiveList != null)
        {
            var patches = lastCodePatchStatus?.ActivePatches ?? [];
            CodePatchActiveList.ItemsSource = patches.Select(p =>
            {
                string modeLabel = p.Mode == "non_decreasing" ? "只增不减"
                    : p.Mode.StartsWith("fixed:", StringComparison.Ordinal) ? $"固定={p.Mode[6..]}"
                    : p.Mode == "nop" ? "NOP 拦截" : p.Mode;
                return new ActiveCodePatchRow(p.InstructionAddress,
                    $"● [{modeLabel}] {p.ModuleName}+0x{p.Rva:X} · {p.Summary}（原字节 {p.OriginalHex}）");
            }).ToArray();
            CodePatchActiveList.Visibility = patches.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        trainer?.ShowActiveCodePatches(lastCodePatchStatus?.ActivePatches ?? []);

        if (lastCodePatchStatus is { } st)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(st.Message)) parts.Add(st.Message);
            if (writer != null)
            {
                parts.Add($"指令：{writer.ModuleName}+0x{writer.Rva:X} · {writer.Summary} · 原字节 {writer.OriginalHex}（命中 {writer.HitCount} 次）");
                var plain = CheatL.Assistant.DisassemblyPlainAdvisor.Explain(
                    writer.Summary,
                    writer.CanSafeNop,
                    writer.CanNonDecreasingDetour,
                    writer.CanFixedValueDetour);
                parts.Add(CheatL.Assistant.DisassemblyPlainAdvisor.FormatOneLine(plain));
                if (GetLocalPatchSideEffectWarning(writer.Summary) is { } warn)
                    parts.Add(warn);
            }
            if (activeCount > 0)
                parts.Add($"活动补丁 {activeCount} 项（关闭/断开/重识别自动 100% 还原）");
            CodePatchSummaryText.Text = string.Join(" | ", parts);
        }
        else if (!alive)
        {
            CodePatchSummaryText.Text = "未连接进程 · 选中已定位标量后可捕获写入指令并部署可回滚 NOP / 只增不减跳板。";
        }
    }

    async void ReverseDissectHost_Click(object sender, RoutedEventArgs e)
    {
        if (closing || codePatchBusy || scanner is not { Memory.IsAlive: true } connected) return;
        if (!TryResolveCodePatchTarget(out _, out ulong directAddr, out int directSize, out string label, out _))
        {
            Tell("请先在通用变化扫描中选中一个已定位候选地址，再反推所属宿主对象。");
            return;
        }
        if (directAddr < 0x10000UL)
        {
            Tell("当前选中项尚无有效内存地址，请先选中通用扫描候选后再反推宿主对象。");
            return;
        }

        int pid = connected.Memory.ProcessId;
        long ticks = connected.Memory.StartTicks;
        long version = codePatchSessionVersion;
        codePatchBusy = true;
        UpdateCodePatchUi();
        try
        {
            var req = new EngineCodePatchRequest(
                "reverse_dissect_address",
                TargetAddress: directAddr,
                ValueSize: directSize,
                FieldLabel: label);

            if (engineClient != null && !engineClient.HasExited && engineLoop is { IsCompleted: false })
            {
                QueueEngineCodePatchRequest(req);
                Tell($"已提交 0x{directAddr:X} 宿主对象反推请求，正在拉取同对象兄弟属性…");
                return;
            }

            var client = await EnsureCodePatchClientAsync();
            using var cts = new CancellationTokenSource(8000);
            var snap = await SendDirectCodePatchAsync(client, new EngineRequest(pid, CodePatch: req), cts.Token);
            if (!IsCodePatchSessionCurrent(connected, pid, ticks, version, client, snap.StartTicks))
                return;
            if (snap.CodePatchStatus is { } status)
            {
                lastCodePatchStatus = status;
                Tell(status.Message);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or InvalidOperationException)
        {
            if (IsCodePatchSessionCurrent(connected, pid, ticks, version))
                Tell("反推宿主对象失败：" + ex.Message);
        }
        finally
        {
            codePatchBusy = false;
            if (!closing) UpdateCodePatchUi();
        }
    }
}
