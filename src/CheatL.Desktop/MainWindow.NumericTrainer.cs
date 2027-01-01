using System.IO;
using System.Windows;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    Scanner? numericTrainer;
    Guid numericScanId;

    static bool IsPrimaryAdaptiveNumericField(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        // Keep max_health out of the top Primary group so live HP/Armor/Money/Ammo aren't crowded by static cap fields
        if (name.Contains("最大生命", StringComparison.Ordinal)
            || name.Contains("(max_health)", StringComparison.OrdinalIgnoreCase))
            return false;
        return name.Contains("金钱", StringComparison.Ordinal)
            || name.Contains("资金", StringComparison.Ordinal)
            || name.Contains("生命", StringComparison.Ordinal)
            || name.Contains("护甲", StringComparison.Ordinal)
            || name.Contains("弹药", StringComparison.Ordinal)
            || name.Contains("子弹", StringComparison.Ordinal)
            || name.Contains("弹匣", StringComparison.Ordinal)
            || name.Contains("备弹", StringComparison.Ordinal)
            || name.Contains("money", StringComparison.OrdinalIgnoreCase)
            || name.Contains("clip", StringComparison.OrdinalIgnoreCase)
            || name.Contains("ammo", StringComparison.OrdinalIgnoreCase)
            || name.Contains("gravity", StringComparison.OrdinalIgnoreCase)
            || name.Contains("cheats", StringComparison.OrdinalIgnoreCase)
            || name.Contains("(hp)", StringComparison.OrdinalIgnoreCase)
            || name.Contains("(health)", StringComparison.OrdinalIgnoreCase)
            || name.Contains("(max_hp)", StringComparison.OrdinalIgnoreCase)
            || name.Contains("(armorvalue)", StringComparison.OrdinalIgnoreCase)
            || name.Contains("(mp)", StringComparison.OrdinalIgnoreCase)
            || name.Contains("(max_mp)", StringComparison.OrdinalIgnoreCase)
            || name.Contains("(level)", StringComparison.OrdinalIgnoreCase)
            || name.Contains("(exp)", StringComparison.OrdinalIgnoreCase);
    }

    string NumericOwner(IMemorySource memory) => $"{memory.StartTicks}:numeric:{memory.ProcessId}:battle:{numericScanId:N}";

    void DetachNumericTrainer()
    {
        EndNativeBlueprintPass();
        EndHudObservation();
        numericTrainer?.Unlock();
        numericTrainer = null;
        quickGroupedMatches = [];
        quickGroupedOverflow = [];
        quickGroupedLabels = [];
        quickGroupedActiveIndex = 0;
        quickGroupedPromotedIds.Clear();
        quickGroupedConfirmedIds.Clear();
        quickGroupedExpandedOffsets.Clear();
        quickGroupedIdToSlotOffset.Clear();
        quickGroupedCustomLabels.Clear();
        quickGroupedBusy = false;
        trainer?.SetQuickGroupedState(visible: false, resetUserPin: true);
        ResetNamedLocateSession(clearUi: true);
        trainer?.HideObservedNumbers();
    }

    async Task StartNumericScan(Scanner connected, Func<Task> start, bool preserveCandidateSelection = false)
    {
        EndHudObservation();
        BeginTrainerStartup();
        try { await start(); }
        catch
        {
            EndTrainerStartup();
            if (!closing) RefreshTrainer();
            throw;
        }
        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive)
        {
            try { await connected.StopAsync(); } catch { }
            EndTrainerStartup();
            return;
        }
        numericTrainer = connected;
        numericScanId = Guid.NewGuid();
        if (!preserveCandidateSelection) ResetNumericCandidateDisplay();
    }

    void RefreshNumericTrainer(Scanner connected, bool autoOpen)
    {
        var memory = connected.Memory;
        string identity = NumericOwner(memory);
        bool mayAutoOpen = autoOpen && !trainerOffline && !closing && trainerAutoSession != identity;
        bool blueprintDefer = IsNativeBlueprintPassActive();
        if (blueprintDefer)
        {
            trainer?.SetStartupLoading(true);
            return;
        }
        if (trainer == null && !mayAutoOpen) return;
        var (ready, numbers) = connected.ReadConfirmedNumbers();
        if (trainerStartupStarted is { } started)
        {
            if (busy || (!ready && memory.IsAlive
                && System.Diagnostics.Stopwatch.GetElapsedTime(started) < TrainerStartupLimit))
            {
                trainer?.SetStartupLoading(true);
                return;
            }
            EndTrainerStartup();
        }
        // Confirmed rows still back foreground hotkeys while the quick window is minimized.
        bool hasConfirmed = numbers.Any(number => number.Value != "—");
        var observed = trainer?.WindowState == WindowState.Minimized ? null
            : connected.ReadObservedNumbers(trainer?.NumericCandidatePageFor(identity) ?? 0,
                includeRows: trainer?.ShowingNumericCandidates == true || !hasConfirmed,
                retainedCandidateIds: ready ? trainer?.HeldNumericCandidateIds(identity) : null, hud: CurrentHudFrame(connected));
        // Always auto-open the Quick Panel once initial scan readiness settles; when 0 confirmed fields
        // exist (e.g. classic 32-bit native games), Quick Panel shows a structure-based route guide to CE / Save / AI.
        if (mayAutoOpen && ready && !busy && !trainerStartupDismissed)
        {
            trainerAutoSession = identity;
            if (trainer == null)
            {
                OpenTrainer(activate: false);
                return;
            }
        }
        if (trainer == null) return;

        var fields = numbers.Select(number => new EngineAttribute(number.Id, number.Value, number.Kind.ToString(),
            number.Name, number.Evidence, number.CanApply,
            Group: quickGroupedPromotedIds.Contains(number.Id) || IsPrimaryAdaptiveNumericField(number.Name) ? "主要" : "",
            WriteUnavailableReason: !number.CanApply && number.Value != "—" ? "请在主窗重新确认" : "",
            CanConfirmEffect: number.CanConfirmEffect, CanLock: number.CanLock)
        { StorageBinding = number.StorageBinding, EditScale = number.EditScale }).ToArray();
        var player = AugmentPlayerWithThirdPartyEntries(new EnginePlayer(identity, 1, fields,
            $"通用数值 · {Path.GetFileNameWithoutExtension(memory.ExecutablePath)}"))!;
        var locks = numbers.Where(number => number.LockedValue != null)
            .Select(number => new EngineLockEntry(identity, number.Id, number.LockedValue!, true, "正在保持目标数值")).ToArray();
        var stats = connected.Stats;
        var snapshot = new EngineSnapshot(memory.ProcessId, memory.StartTicks, stats.Status, "通用数值",
            "", [player], stats.ReadBytes, 0, true, LockStatus: new(locks.Length > 0, "", Entries: locks),
            GenericReadOnly: true, SingleTrialAvailable: ready, ExperimentalLockAvailable: ready);
        trainer.SetGameplay(TrainerGameplay.General, "按本次扫描已确认的数值展示。");
        trainer.Refresh(snapshot, player, false, busy, null);
        if (observed != null)
        {
            trainer.ShowNumericScanStatus(ready, stats);
            var exact = connected.ExactState;
            trainer.ShowObservedNumbers(identity, observed, showByDefault: !hasConfirmed,
                observationReady: ready, exactMode: exact.Searching || exact.Complete, recentHud: RecentQuickHudAmount);
            trainer.ShowNumericFieldHints(ReferenceEquals(fieldNameHintConnection, connected)
                && fieldNameHintIdentity == (memory.ProcessId, memory.StartTicks) && memory.IsAlive
                ? quickFieldNameHints : []);
        }
        trainer.SetStartupLoading(false);
        UpdateTrainerGameRouteGuideForNumeric(connected, hasConfirmed, observed?.Count ?? 0);
    }

    void NumericTrainerAction(Scanner connected, TrainerAction action)
    {
        if (closing) return;
        if (action.Action == "disable-all")
        {
            connected.Unlock();
            TrainerSoundEffects.PlayLockOff();
            RefreshTrainer();
            trainer?.Say("已解除全部锁定。");
            return;
        }
        if (busy) return;

        var memory = connected.Memory;
        string owner = NumericOwner(memory);
        if (action.OwnerIdentity != owner)
        {
            trainer?.Say("连接已变化，请核对当前数值后再操作。");
            return;
        }
        if (action.Action == "numeric-candidate-page")
        {
            RefreshTrainer();
            return;
        }
        if (action.Action is "numeric-candidate-filter" or "numeric-candidate-search")
        {
            _ = Guard(async () =>
            {
                try
                {
                    if (action.Action == "numeric-candidate-search")
                    {
                        await StartNumericExact(action.Target, rounded: action.RoundUp);
                        if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return;
                        trainer?.Say(connected.Stats.Status);
                        Tell(connected.Stats.Status);
                        return;
                    }
                    var result = await FilterNumericCandidates(connected, action.Target, action.RoundUp);
                    if (closing || !ReferenceEquals(scanner, connected) || !connected.Memory.IsAlive) return;
                    if (result.ResetPage) trainer?.ResetNumericCandidatePage();
                    trainer?.Say(result.Status);
                    Tell(result.Status);
                }
                catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException)
                {
                    if (closing) return;
                    trainer?.Say(error.Message);
                    Tell(error.Message);
                }
            });
            return;
        }
        if (action.Action == "disable")
        {
            connected.Unlock(action.Field);
            TrainerSoundEffects.PlayLockOff();
            RefreshTrainer();
            trainer?.Say("已解除该项锁定。");
            return;
        }

        try
        {
            hudObservation?.Sequence.Interrupt();
            if (action.Action is "numeric-candidate-increase" or "numeric-candidate-decrease")
            {
                bool increased = action.Action == "numeric-candidate-increase";
                var direction = connected.MarkObservedDirection(
                    increased ? "数值增加" : "数值减少", increased, keepWatching: true);
                if (direction.Matched) trainer?.ResetNumericCandidatePage();
                RefreshView();
                trainer?.Say(connected.Stats.Status);
                return;
            }
            if (action.Action == "numeric-candidate-apply")
            {
                if (action.StorageBinding is null || action.DisplayedValue is null)
                    throw new InvalidOperationException("请选择当前实读的候选类型。");
                var applied = connected.ApplyObservedNumber(action.Field, action.StorageBinding,
                    action.DisplayedValue, action.Target);
                var observedReceipt = new EngineWriteRequest(memory.StartTicks, owner, applied.Id, applied.Kind.ToString(),
                    action.DisplayedValue, applied.Value, false, true) { StorageBinding = applied.StorageBinding };
                trainer?.RecordNumericApplication(observedReceipt, action.StorageBinding);
                RefreshTrainer();
                trainer?.AcceptReadback(observedReceipt);
                TrainerSoundEffects.PlayApply();
                trainer?.Say("已应用并回读。点「查看周边结构」看相邻属性，或点「到属性核对」锁定。");
                OpenMainNeighborhoodForField(applied.Id, activateMain: false);
                return;
            }
            var (ready, numbers) = connected.ReadConfirmedNumbers();
            var number = numbers.FirstOrDefault(field => field.Id == action.Field);
            if (!ready || number == null || action.DisplayedValue == null || number.Value == "—")
                throw new InvalidOperationException("请等到当前数值重新读出后再操作。");
            if (!number.CanApply || action.StorageBinding != number.StorageBinding)
                throw new InvalidOperationException("读数或确认状态已有变化，请重新核对再操作。");
            var field = new EngineAttribute(number.Id, number.Value, number.Kind.ToString()) { EditScale = number.EditScale };
            switch (action.Action)
            {
                case "apply":
                    if (number.LockedValue != null)
                        throw new InvalidOperationException("请先解除该项锁定。");
                    if (action.EditScale != number.EditScale)
                        throw new InvalidOperationException("显示倍率已变化，请核对当前数值后再操作。");
                    string raw = EngineValueFormat.Raw(field, action.Target) ?? throw new FormatException("请输入符合存储类型的数值。");
                    connected.WriteValue(number.Id, raw, action.DisplayedValue, number.StorageBinding!);
                    string applied = Numbers.Format(Numbers.Encode(raw, number.Kind), number.Kind);
                    NotifyNumericReadback(connected, number.Id, field.Type, number.StorageBinding, action.DisplayedValue, applied);
                    TrainerSoundEffects.PlayApply();
                    var afterApply = connected.ReadConfirmedNumbers().Fields.FirstOrDefault(f => f.Id == number.Id);
                    trainer?.Say(afterApply?.CanLock == true
                        ? "已应用并回读，可直接开启锁定。"
                        : "已应用并回读。请在游戏中核对实际效果，再点「效果正确」。");
                    if (quickGroupedPromotedIds.Contains(number.Id))
                        _ = VerifyQuickGroupedApplyEffectAsync(connected, number.Id, number.Kind, action.DisplayedValue, applied);
                    return;
                case "confirm-effect":
                    connected.Verify(action.Field);
                    break;
                case "lock":
                    if (!number.CanLock)
                        throw new InvalidOperationException("请先应用并核对实际效果。");
                    if (action.EditScale != number.EditScale)
                        throw new InvalidOperationException("显示倍率已变化，请核对当前数值后再操作。");
                    if (number.LockedValue != null || (!number.AdaptivePromoted && number.Value != action.DisplayedValue))
                        throw new InvalidOperationException("实读值或锁定状态已变化，请核对后再操作。");
                    string lockTarget = EngineValueFormat.Raw(field, action.Target) ?? throw new FormatException("请输入符合存储类型的数值。");
                    if (!number.AdaptivePromoted && lockTarget != number.Value)
                        throw new InvalidOperationException("请先应用目标值。锁定开关会固定当前实读值。");
                    connected.ToggleLock(number.Id, lockTarget, number.StorageBinding!);
                    TrainerSoundEffects.PlayLockOn();
                    break;
            }
            RefreshTrainer();
            trainer?.Say(action.Action == "confirm-effect" ? "已记录游戏效果。可开启锁定。" : "已锁定当前实读值。");
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException)
        {
            RefreshTrainer();
            trainer?.Say(error.Message);
        }
    }

    void NotifyNumericReadback(Scanner connected, string fieldId, string kind, string? storageBinding,
        string beforeValue, string appliedValue)
    {
        RefreshTrainer();
        var memory = connected.Memory;
        var receipt = new EngineWriteRequest(memory.StartTicks, NumericOwner(memory), fieldId, kind,
            beforeValue, appliedValue, false, true) { StorageBinding = storageBinding };
        trainer?.AcceptReadback(receipt);
    }
}
