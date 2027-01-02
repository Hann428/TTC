// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;
namespace CheatL.GodotProbe;

// Explicit experimental locks reuse desktop request pulses, never a helper timer.
// Readback is storage evidence only. No gameplay-effect approval is inferred.
internal sealed record LockLocation(Godot4TrialTarget? Target = null, bool Waiting = false, string Message = "",
    Func<Godot4TrialTarget?>? Recheck = null, Action? Bound = null);
internal enum LockReadGap { None, Field, Owner }

public sealed class Godot4LockSession(Func<long>? milliseconds=null,Action<EngineWriteRequest,EngineWriteResult>? observeWrite=null, int pulseIntervalMs = 1) : IDisposable
{
    const int Capacity=16;
    readonly int intervalMs = Math.Clamp(pulseIntervalMs, 1, 5000);
    readonly Func<long> now=milliseconds??(()=>Environment.TickCount64);
    internal long ClockNow() => now();
    sealed record LockGoal(byte[] Primary, byte[]? Effective)
    {
        public bool Matches(LockGoal other) => Primary.SequenceEqual(other.Primary)
            && (Effective == null ? other.Effective == null : other.Effective != null && Effective.SequenceEqual(other.Effective));

        public bool IsCurrent(Godot4TrialTarget target) => Primary.SequenceEqual(target.Storage.Bytes)
            && (Effective == null ? target.LinkedEffectiveValue == null
                : target.LinkedEffectiveValue is { } effective && Effective.SequenceEqual(effective.Bytes));
    }

    sealed class Item(Godot4TrialTarget pin,EngineWriteRequest request,LockGoal goal)
    {
        public Godot4TrialTarget Pin=pin;
        public EngineWriteRequest Request=request;
        public LockGoal Goal=goal;
        public string LockMode = LockModes.Normalize(request.LockMode);
        public double GainMultiplier = LockModes.Normalize(request.LockMode) == LockModes.GainMultiplier
            ? LockModes.ClampMultiplier(request.GainMultiplier) : 1.0;
        public byte[]? LastObservedPrimary;
        public bool Active;
        public bool Prepared = true;
        public bool Waiting;
        public bool RecoverOnReadFailure;
        public bool HadExternalOverwrite;
        public string Message="应用即时回读一致；可启用锁定，实际作用待验证";
        public long NextPulse;
        public readonly List<ulong> PinnedPatchAddresses = [];
        public readonly HashSet<ulong> AttemptedPatchRips = [];
        public bool NeedSecondaryWriterCapture;
        public bool ObserveWatchExhausted;
        public void Stop(string message){Active=false;Prepared=false;Waiting=false;RecoverOnReadFailure=false;HadExternalOverwrite=false;NeedSecondaryWriterCapture=false;ObserveWatchExhausted=false;LastObservedPrimary=null;Message=message;}
    }
    readonly Dictionary<(string Identity,string Field),Item> items=new();
    readonly VehWriteGuardClient hardwareGuard = new();
    readonly NativeCodePatchSession pinPatchEngine = new();
    readonly FastLockKeeper fastKeeper = new();
    const int MaxPinnedPatchesPerItem = 3;
    public EngineLockStatus Status {get;private set;}=new(false,"未启用实验锁定",Entries:[]);
    public EngineLockStatus Stop(string message="实验锁定已解除")
    {
        fastKeeper.Clear();
        hardwareGuard.DisarmAll();
        pinPatchEngine.RestoreAll();
        foreach(var i in items.Values)
        {
            i.PinnedPatchAddresses.Clear();
            i.AttemptedPatchRips.Clear();
            i.Stop(message);
        }
        items.Clear();return Publish(message);
    }

    public void Dispose()
    {
        Stop("会话已释放。");
        fastKeeper.Dispose();
        pinPatchEngine.Dispose();
        hardwareGuard.Dispose();
    }

    void RestoreItemPatches(Item item)
    {
        item.ObserveWatchExhausted = false;
        if (item.PinnedPatchAddresses.Count == 0) return;
        foreach (ulong addr in item.PinnedPatchAddresses)
            pinPatchEngine.RestorePatch(addr);
        item.PinnedPatchAddresses.Clear();
        item.AttemptedPatchRips.Clear();
        item.NeedSecondaryWriterCapture = false;
    }
    internal EngineLockStatus HoldForRead(string waitingMessage, string? commandFeedback = null)
    {
        fastKeeper.Clear();
        hardwareGuard.RefreshLease();
        foreach (var item in items.Values.Where(item => item.Active))
            Wait(item, waitingMessage);
        return Publish(commandFeedback ?? waitingMessage);
    }

    internal bool IsWaiting((string Identity, string Field) key)
        => items.TryGetValue(key, out var item) && item.Active && item.Waiting;
    public void BeginTrial(EngineWriteRequest request)
    {
        var key=(request.Identity,request.Field);
        fastKeeper.RemoveKey(key);
        if (items.Remove(key, out var oldItem)) RestoreItemPatches(oldItem);
        hardwareGuard.DisarmKey(key);
        Publish();
    }
    public void RecordTrial(EngineWriteRequest request,EngineWriteResult result,Godot4TrialTarget? pin)
    {
        var key=(request.Identity,request.Field);
        fastKeeper.RemoveKey(key);
        if (items.Remove(key, out var oldItem)) RestoreItemPatches(oldItem);
        if(result.ReadBackMatches && pin!=null && request.Identity==pin.Identity
            && request.Field==pin.Storage.Field.Name && request.Type==pin.Storage.Field.Type && request.StartTicks>0
            && EncodeGoal(pin,request.NewValue) is {} goal
            && (result.Attempted || (request.ExpectedValue==pin.Storage.Field.Value && goal.IsCurrent(pin) && result.ObservedValue==pin.Storage.Field.Value)))
        {
            if(items.Count>=Capacity){hardwareGuard.DisarmKey(key);Publish("锁定列表已满（最多16项），请移除不用的条目后重新应用");return;}
            // Retain the original location identity, not an address sent by the UI.
            items[key]=new(pin,request with {NewValue=result.ObservedValue??request.NewValue},goal);
        }
        else
        {
            hardwareGuard.DisarmKey(key);
        }
        Publish();
    }
    static bool SameLocation(Godot4TrialTarget pin,Godot4TrialTarget? current)=>current!=null
        && current.Identity==pin.Identity && current.Fingerprint==pin.Fingerprint
        && current.Minimum==pin.Minimum && current.Maximum==pin.Maximum && current.IntegerOnly==pin.IntegerOnly
        && SameStorageLocation(pin.Storage,current.Storage)
        && (pin.LinkedEffectiveValue == null ? current.LinkedEffectiveValue == null
            : current.LinkedEffectiveValue is { } effective && SameStorageLocation(pin.LinkedEffectiveValue,effective));

    static bool SameStorageLocation(Godot4Storage pin, Godot4Storage current)
        => current.Address == pin.Address && current.Field.Name == pin.Field.Name && current.Field.Type == pin.Field.Type
            && current.Bytes.Length == pin.Bytes.Length && current.PairedValue == pin.PairedValue
            && current.GuardAddress == pin.GuardAddress && (current.GuardBytes ?? []).SequenceEqual(pin.GuardBytes ?? [])
            && Godot4Trial.SameContext(pin,current);

    static bool Overlaps(Godot4Storage left, Godot4Storage right)
        => left.Address < right.Address + (ulong)right.Bytes.Length
            && right.Address < left.Address + (ulong)left.Bytes.Length;

    static bool Overlaps(Godot4Storage left, Godot4TrialTarget right) => Overlaps(left,right.Storage)
        || right.LinkedEffectiveValue is { } effective && Overlaps(left,effective)
        || right.Points is { } pts && (Overlaps(left, pts.Earned) || Overlaps(left, pts.Cap));

    static bool Overlaps(Godot4TrialTarget left, Godot4TrialTarget right) => Overlaps(left.Storage,right)
        || left.LinkedEffectiveValue is { } effective && Overlaps(effective,right)
        || left.Points is { } pts && (Overlaps(pts.Earned, right) || Overlaps(pts.Cap, right));

    public bool Conflicts(Godot4TrialTarget target)
        => items.Values.Any(item => item.Active && Overlaps(item.Pin, target));
    public EngineLockStatus Handle(IMemorySource source,long ticks,EngineLockRequest command,Func<string,Godot4TrialTarget?> resolve)
        => HandlePinned(source, ticks, command, pin => resolve(pin.Storage.Field.Name));
    internal EngineLockStatus HandlePinned(IMemorySource source,long ticks,EngineLockRequest command,
        Func<Godot4TrialTarget,Godot4TrialTarget?> resolve, Func<Godot4TrialTarget,bool,LockLocation?>? follow = null,
        Func<Godot4TrialTarget,LockReadGap>? postWriteGap = null,
        Func<Godot4TrialTarget,EngineWriteRequest,Func<Godot4TrialTarget?>,EngineWriteResult?>? customPulseWrite = null)
    {
        if(command.Action is "disable" or "remove")
        {
            if(command.Field.Length==0)return Stop();
            var key=(command.Identity,command.Field);
            hardwareGuard.DisarmKey(key);
            // Disabled entries do not keep a rearm authorization.
            if (!items.Remove(key, out var removedItem)) return Publish("该锁定条目已不存在。");
            RestoreItemPatches(removedItem);
            SyncFastKeeper(source);
            return Publish(command.Action == "remove" ? "已移除此项实验锁定。" : "已解除此项实验锁定。");
        }
        if(command.Action=="enable")
        {
            if (AntiCheatPreflight.HasLoadedModule(source.Modules))
                return Stop("检测到反作弊模块，已阻止并解除实验锁定。");
            var target=command.Target;
            if(target==null || !items.TryGetValue((target.Identity,target.Field),out var item))return Publish("请先对此项应用目标值并核对即时回读");
            if (item.Active)
                return Publish("该字段已处于锁定状态。");
            // A delayed enable must not borrow or remove another storage's verified application.
            if (!string.Equals(target.StorageBinding, item.Request.StorageBinding, StringComparison.Ordinal))
                return Publish("启锁请求对应的字段存储已变化，请核对当前字段后重新锁定。");
            try
            {
                var goal=EncodeGoal(item.Pin,target.NewValue);
                var location=follow?.Invoke(item.Pin, true);
                var current=location==null?resolve(item.Pin):location.Target;
                bool relocated = location != null && !location.Waiting && !SameLocation(item.Pin, current) && CanMove(item, current);
                if((!target.GamePaused && !target.UserInitiated) || item.Active || !source.IsAlive || source.StartTicks!=ticks || target.StartTicks!=ticks
                    || target.StartTicks!=item.Request.StartTicks || target.Type!=item.Request.Type || goal==null || !goal.Matches(item.Goal)
                    || !(location?.Waiting==true || SameLocation(item.Pin,current) || relocated)
                    || Conflicts(current ?? item.Pin))
                {
                    hardwareGuard.DisarmKey((target.Identity,target.Field));
                    items.Remove((target.Identity,target.Field));
                    return Publish("操作授权、应用目标、进程或成员关系变化，未启用锁定");
                }
                if (relocated)
                {
                    item.Pin = current!;
                    if (EncodeGoal(current!, item.Request.NewValue) is { } movedGoal)
                        item.Goal = movedGoal;
                    item.Request = item.Request with
                    {
                        Type = current!.Storage.Field.Type,
                        StorageBinding = current.Storage.Field.StorageBinding ?? item.Request.StorageBinding
                    };
                }
                string requestedMode = LockModes.Normalize(command.LockMode ?? target.LockMode ?? item.LockMode);
                double requestedMult = requestedMode == LockModes.GainMultiplier
                    ? LockModes.ClampMultiplier(command.GainMultiplier > 0 ? command.GainMultiplier
                        : target.GainMultiplier > 0 ? target.GainMultiplier : item.GainMultiplier)
                    : 1.0;
                item.LockMode = requestedMode;
                item.GainMultiplier = requestedMult;
                if (requestedMode == LockModes.ZeroClamp && EncodeGoal(item.Pin, "0") is { } zeroGoal)
                {
                    item.Goal = zeroGoal;
                    item.Request = item.Request with { NewValue = "0", LockMode = requestedMode, GainMultiplier = 0 };
                }
                else
                {
                    item.Request = item.Request with { LockMode = requestedMode, GainMultiplier = requestedMode == LockModes.GainMultiplier ? requestedMult : 0 };
                }
                if (requestedMode == LockModes.GainMultiplier)
                    item.LastObservedPrimary = [.. (current ?? item.Pin).Storage.Bytes];

                // Current value may already have been overwritten; purpose is experimental persistence.
                item.Active=true;item.Prepared=false;item.NextPulse=now();
                if (location?.Waiting==true) Wait(item, location.Message);
                else
                {
                    bool v8ZeroInject = item.Pin.Storage.V8SmiTagged
                        || item.Pin.Storage.Field.Name.StartsWith("v8.", StringComparison.Ordinal);
                    item.Message = requestedMode switch
                    {
                        LockModes.NonDecreasing => v8ZeroInject
                            ? "只增不减锁定已启用 · 纯外部 V8 守卫保护（零注入）"
                            : "只增不减锁定已启用 · 1 ms 高频底线守护（下降即拦、正常增长放行）",
                        LockModes.ZeroClamp => v8ZeroInject
                            ? "保持归零锁定已启用 · 1 ms 纯外部 V8 守卫归零（零注入）"
                            : "保持归零锁定已启用 · 1 ms 高频归零与硬件守卫启动中",
                        LockModes.GainMultiplier => $"获取倍率 ×{requestedMult:G4} 已启用 · 仅放大正向增长，消费/扣血不受影响",
                        _ => v8ZeroInject
                            ? "锁定已启用 · 1 ms 纯外部 V8 守卫锁定（零注入）"
                            : "锁定已启用 · 1 ms 高频锁定与硬件守卫启动中 · 实际作用待验证"
                    };
                    SyncFastKeeper(source);
                }
                return Publish(item.Message);
            }
            catch(Exception ex)
            {
                hardwareGuard.DisarmKey((target.Identity,target.Field));
                items.Remove((target.Identity,target.Field));
                return Publish("启用核对失败，没有写入："+ex.Message);
            }
        }
        if(command.Action!="pulse")return Stop("未知实验锁定指令，已停止");
        if (AntiCheatPreflight.HasLoadedModule(source.Modules))
            return Stop("检测到反作弊模块，已解除实验锁定。");
        hardwareGuard.RefreshLease();
        foreach(var item in items.Values.Where(i=>i.Active))
        {
            if(now()<item.NextPulse)continue;item.NextPulse=now()+intervalMs;
            try
            {
                if(!source.IsAlive || source.StartTicks!=ticks || ticks!=item.Request.StartTicks){StopItem(item,"进程变化，实验锁定已停止");continue;}
                var location=follow?.Invoke(item.Pin, true);
                if(location?.Waiting==true){Wait(item,location.Message);continue;}
                var current=location==null?resolve(item.Pin):location.Target;
                if(!SameLocation(item.Pin,current))
                {
                    if(location==null || !CanMove(item,current))
                    {
                        StopItem(item,"锁定已停止 · "+(location?.Message is {Length:>0} message?message:"对象、类型、存储或修正引用变化"));
                        continue;
                    }
                    hardwareGuard.DisarmKey((item.Request.Identity, item.Request.Field));
                    RestoreItemPatches(item);
                    item.Pin=current!;
                    if (item.LockMode == LockModes.GainMultiplier)
                    {
                        item.LastObservedPrimary = [.. current!.Storage.Bytes];
                    }
                    else if (EncodeGoal(current!, item.Request.NewValue) is { } movedGoal)
                    {
                        item.Goal = movedGoal;
                    }
                    item.Request=item.Request with
                    {
                        Type = current!.Storage.Field.Type,
                        StorageBinding = !string.IsNullOrEmpty(current.Storage.Field.StorageBinding)
                            ? current.Storage.Field.StorageBinding
                            : item.Request.StorageBinding
                    };
                }
                item.Waiting=false;
                item.RecoverOnReadFailure=false;
                if(current!.Storage.ValueChangedDuringRead || current.LinkedEffectiveValue?.ValueChangedDuringRead == true)
                    throw new Godot4ValueRaceException();

                var key = (item.Request.Identity, item.Request.Field);
                bool isCustomCodec = customPulseWrite != null && current.Storage.Field.Note.Contains("加密结构体", StringComparison.Ordinal);
                bool isV8ZeroInject = current.Storage.V8SmiTagged
                    || current.Storage.Field.Name.StartsWith("v8.", StringComparison.Ordinal);
                bool hasPinnedCodeLock = item.PinnedPatchAddresses.Count > 0;
                string lockMode = item.LockMode;
                string scalarType = current.Storage.Field.Type;
                // Sync any ratcheted floor / amplified baseline observed by the 1 ms keeper so pulse never double-multiplies or drags down gains.
                if (!isCustomCodec && !current.Storage.V8SmiTagged && current.Storage.Address >= 0x10000UL
                    && fastKeeper.TryGetSlotBytes(key, current.Storage.Address, ToKeeperMode(lockMode), out var keeperBytes)
                    && keeperBytes.Length == item.Goal.Primary.Length)
                {
                    if (lockMode == LockModes.NonDecreasing
                        && FastLockKeeper.CompareScalar(keeperBytes, item.Goal.Primary, scalarType) > 0)
                    {
                        item.Goal = new(keeperBytes, item.Goal.Effective);
                        if (FormatScalarBytes(keeperBytes, scalarType) is { Length: > 0 } formattedFloor)
                            item.Request = item.Request with { NewValue = formattedFloor };
                    }
                    else if (lockMode == LockModes.GainMultiplier)
                    {
                        item.LastObservedPrimary = keeperBytes;
                    }
                }

                // Arm DR0-DR3 hardware write-interception for Exact & ZeroClamp (restore mode),
                // and non-overwriting DR0 watch-only capture (TryObserveSlot) for NonDecreasing & GainMultiplier
                // so the very first live mutation captures LastWriterRip without clobbering gains and upgrades to zero-dip code lock.
                // Never inject VEH or JIT code caves into Chromium/V8 renderer processes.
                bool preferHardwareGuard = !isCustomCodec && !isV8ZeroInject && !current.Storage.PairedValue && current.LinkedEffectiveValue == null
                    && current.Storage.Address != 0 && scalarType != "Bool"
                    && lockMode is (LockModes.Exact or LockModes.ZeroClamp)
                    && item.Goal.Primary.Length is 1 or 2 or 4 or 8
                    && (!hasPinnedCodeLock || item.NeedSecondaryWriterCapture);
                bool gainCanUseIntegerTrampoline = lockMode != LockModes.GainMultiplier
                    || (Math.Abs(item.GainMultiplier - Math.Round(item.GainMultiplier)) < 1e-6
                        && (int)Math.Round(item.GainMultiplier) is >= 2 and <= 1000);
                bool preferObserveWatch = !preferHardwareGuard
                    && !isCustomCodec && !isV8ZeroInject && !current.Storage.PairedValue && current.LinkedEffectiveValue == null
                    && current.Storage.Address != 0 && scalarType != "Bool"
                    && lockMode is (LockModes.NonDecreasing or LockModes.GainMultiplier)
                    && gainCanUseIntegerTrampoline
                    && !item.ObserveWatchExhausted
                    && item.AttemptedPatchRips.Count < MaxPinnedPatchesPerItem
                    && item.Goal.Primary.Length is 4 or 8
                    && (!hasPinnedCodeLock || (lockMode == LockModes.NonDecreasing && item.NeedSecondaryWriterCapture));
                VehSlotStatus hwStatus = default;
                if (preferHardwareGuard)
                {
                    if (TryBuildHardwareGuards(current.Storage, out var hwGuards))
                    {
                        hwStatus = hardwareGuard.TrySyncSlot(source, key, current.Storage.Address, item.Goal.Primary, hwGuards);
                        if (hwStatus.DisarmedByGuard)
                        {
                            Wait(item, hwStatus.Reason);
                            continue;
                        }
                    }
                    else
                    {
                        hardwareGuard.DisarmKey(key);
                        hwStatus = new(false, false, 0, 0, "完整守卫超出硬件槽上限，自动退回全守卫外部锁定");
                    }
                }
                else if (preferObserveWatch)
                {
                    if (TryBuildHardwareGuards(current.Storage, out var hwGuards))
                    {
                        hwStatus = hardwareGuard.TryObserveSlot(source, key, current.Storage.Address, item.Goal.Primary.Length, hwGuards);
                        if (hwStatus.DisarmedByGuard)
                        {
                            Wait(item, hwStatus.Reason);
                            continue;
                        }
                    }
                    else
                    {
                        hardwareGuard.DisarmKey(key);
                    }
                }
                else
                {
                    hardwareGuard.DisarmKey(key);
                }

                // Auto-upgrade to zero-dip address-filtered pinned code lock once DR0 captures a detourable writer RIP.
                // Only our exact player field address (+ live object guard) is intercepted; enemies/other objects run untouched.
                if (hwStatus.Armed && hwStatus.LastWriterRip != 0
                    && item.PinnedPatchAddresses.Count < MaxPinnedPatchesPerItem
                    && item.Goal.Primary.Length is 4 or 8)
                {
                    if (!item.AttemptedPatchRips.Add(hwStatus.LastWriterRip))
                    {
                        if (preferObserveWatch)
                        {
                            // Same non-detourable writer RIP keeps firing: release DR0 immediately so slot isn't hogged.
                            item.ObserveWatchExhausted = true;
                            hardwareGuard.DisarmKey(key);
                        }
                    }
                    else
                    {
                        var captured = NativeX64WriteInstructionAnalyzer.AnalyzeAtPostWriteRip(source, hwStatus.LastWriterRip);
                        if (captured is not null && !pinPatchEngine.IsAddressPatched(captured.Address))
                        {
                            ulong primaryGuardAddr = 0;
                            byte[]? primaryGuardBytes = null;
                            if (current.Storage.GuardAddress >= 0x10000UL && current.Storage.GuardBytes is { Length: 4 or 8 } gb)
                            {
                                primaryGuardAddr = current.Storage.GuardAddress;
                                primaryGuardBytes = gb;
                            }
                            else if (current.Storage.ContextGuards is { Count: > 0 } cgs)
                            {
                                foreach (var cg in cgs)
                                {
                                    if (cg.Address >= 0x10000UL && cg.Bytes.Length is 4 or 8)
                                    {
                                        primaryGuardAddr = cg.Address;
                                        primaryGuardBytes = cg.Bytes;
                                        break;
                                    }
                                }
                            }

                            CodePatchResult? patchRes = null;
                            if (lockMode == LockModes.ZeroClamp && captured.CanFixedValueDetour)
                            {
                                patchRes = pinPatchEngine.ApplyPinnedZeroClampDetour(
                                    source, captured, current.Storage.Address, primaryGuardAddr, primaryGuardBytes);
                            }
                            else if (lockMode == LockModes.Exact && captured.CanFixedValueDetour)
                            {
                                patchRes = pinPatchEngine.ApplyPinnedTargetValueDetour(
                                    source, captured, current.Storage.Address, item.Goal.Primary,
                                    primaryGuardAddr, primaryGuardBytes, item.Request.NewValue);
                            }
                            else if (lockMode == LockModes.NonDecreasing
                                && captured.CanNonDecreasingDetour
                                && captured.Operand?.Kind is not (null or WriteOperandKind.None or WriteOperandKind.IntModifyMem))
                            {
                                patchRes = pinPatchEngine.ApplyPinnedNonDecreasingDetour(
                                    source, captured, current.Storage.Address, primaryGuardAddr, primaryGuardBytes);
                            }
                            else if (lockMode == LockModes.GainMultiplier
                                && NativeCodePatchSession.SupportsPinnedGainMultiplier(captured))
                            {
                                int multInt = (int)Math.Round(item.GainMultiplier);
                                if (Math.Abs(item.GainMultiplier - multInt) < 1e-6 && multInt is >= 2 and <= 1000)
                                {
                                    patchRes = pinPatchEngine.ApplyPinnedGainMultiplierDetour(
                                        source, captured, current.Storage.Address, multInt,
                                        primaryGuardAddr, primaryGuardBytes);
                                }
                            }

                            if (patchRes is { Applied: true, Verified: true })
                            {
                                item.PinnedPatchAddresses.Add(captured.Address);
                                item.NeedSecondaryWriterCapture = false;
                                hasPinnedCodeLock = true;
                                hardwareGuard.DisarmKey(key); // Free DR0 slot & avoid redundant traps from our own cave store
                                if (lockMode == LockModes.GainMultiplier)
                                {
                                    // Prevent double multiplication by external 1 ms keeper once in-instruction cave owns amplification.
                                    fastKeeper.RemoveKey(key);
                                    item.LastObservedPrimary = [.. current.Storage.Bytes];
                                }
                            }
                            else if (preferObserveWatch)
                            {
                                // Writer RIP is not safely detourable (e.g. live EFLAGS / atomic / unsupported op): release DR0 immediately.
                                item.ObserveWatchExhausted = true;
                                hardwareGuard.DisarmKey(key);
                            }
                        }
                        else if (preferObserveWatch)
                        {
                            item.ObserveWatchExhausted = true;
                            hardwareGuard.DisarmKey(key);
                        }
                    }
                }

                if (!isCustomCodec && lockMode == LockModes.NonDecreasing && current.Storage.Bytes.Length == item.Goal.Primary.Length)
                {
                    int cmp = FastLockKeeper.CompareScalar(current.Storage.Bytes, item.Goal.Primary, scalarType);
                    if (cmp > 0)
                    {
                        // Player gained HP/gold/ammo/DNA: ratchet floor upward and let gain stand!
                        byte[] raised = [.. current.Storage.Bytes];
                        byte[]? raisedEffective = item.Goal.Effective != null && current.LinkedEffectiveValue is { } eff
                            ? [.. eff.Bytes] : item.Goal.Effective;
                        item.Goal = new(raised, raisedEffective);
                        item.Request = item.Request with { NewValue = current.Storage.Field.Value };
                        location?.Bound?.Invoke();
                        item.Message = hasPinnedCodeLock
                            ? $"零延迟只增不减代码锁保护中（基准已升至 {current.Storage.Field.Value}）"
                            : $"只增不减保护中（基准已升至 {current.Storage.Field.Value}）";
                        continue;
                    }
                    if (cmp == 0 && (item.Goal.Effective == null || item.Goal.IsCurrent(current)))
                    {
                        location?.Bound?.Invoke();
                        item.Message = hasPinnedCodeLock
                            ? $"零延迟只增不减代码锁保护中（底线 {item.Request.NewValue}）"
                            : $"只增不减保护中（底线 {item.Request.NewValue}）";
                        continue;
                    }
                }
                else if (!isCustomCodec && lockMode == LockModes.GainMultiplier && current.Storage.Bytes.Length == item.Goal.Primary.Length)
                {
                    if (hasPinnedCodeLock)
                    {
                        // In-instruction pinned gain-multiplier cave already amplifies gains atomically; sync baseline only.
                        item.LastObservedPrimary = [.. current.Storage.Bytes];
                        location?.Bound?.Invoke();
                        item.Message = $"零延迟获取倍率 ×{item.GainMultiplier:G4} 代码锁生效中（仅放大正向增长）";
                        continue;
                    }
                    item.LastObservedPrimary ??= [.. current.Storage.Bytes];
                    if (current.Storage.V8SmiTagged && current.Storage.Bytes.Length == 4 && item.LastObservedPrimary.Length == 4)
                    {
                        int lastSmi = BitConverter.ToInt32(item.LastObservedPrimary, 0) >> 1;
                        int currSmi = BitConverter.ToInt32(current.Storage.Bytes, 0) >> 1;
                        if (currSmi <= lastSmi)
                        {
                            if (currSmi < lastSmi)
                                item.LastObservedPrimary = [.. current.Storage.Bytes];
                            location?.Bound?.Invoke();
                            item.Message = $"获取倍率 ×{item.GainMultiplier:G4} 生效中（仅放大正向增长）";
                            continue;
                        }
                        long amplifiedSmi = Math.Clamp(
                            lastSmi + (long)Math.Round((currSmi - (double)lastSmi) * item.GainMultiplier),
                            -(1L << 30), (1L << 30) - 1);
                        string smiText = amplifiedSmi.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        if (EncodeGoal(current, smiText) is not { } smiGoal)
                        {
                            item.LastObservedPrimary = [.. current.Storage.Bytes];
                            location?.Bound?.Invoke();
                            item.Message = $"获取倍率 ×{item.GainMultiplier:G4} 生效中";
                            continue;
                        }
                        item.Goal = smiGoal;
                        item.Request = item.Request with { NewValue = smiText };
                    }
                    else
                    {
                        int cmp = FastLockKeeper.CompareScalar(current.Storage.Bytes, item.LastObservedPrimary, scalarType);
                        if (cmp <= 0)
                        {
                            if (cmp < 0)
                                item.LastObservedPrimary = [.. current.Storage.Bytes];
                            location?.Bound?.Invoke();
                            item.Message = $"获取倍率 ×{item.GainMultiplier:G4} 生效中（仅放大正向增长）";
                            continue;
                        }
                        var amplifiedBytes = new byte[current.Storage.Bytes.Length];
                        if (!FastLockKeeper.TryComputeGainAmplified(item.LastObservedPrimary, current.Storage.Bytes, scalarType, item.GainMultiplier, amplifiedBytes)
                            || FormatScalarBytes(amplifiedBytes, scalarType) is not { Length: > 0 } amplifiedText
                            || EncodeGoal(current, amplifiedText) is not { } amplifiedGoal)
                        {
                            item.LastObservedPrimary = [.. current.Storage.Bytes];
                            location?.Bound?.Invoke();
                            item.Message = $"获取倍率 ×{item.GainMultiplier:G4} 生效中";
                            continue;
                        }
                        item.Goal = amplifiedGoal;
                        item.Request = item.Request with { NewValue = amplifiedText };
                    }
                    // Fall through to guarded ApplyArmedLock write below!
                }

                bool goalSatisfied = isCustomCodec
                    ? string.Equals(current.Storage.Field.Value.Trim(), item.Request.NewValue.Trim(), StringComparison.Ordinal)
                    : lockMode == LockModes.ZeroClamp
                        ? FastLockKeeper.IsTypedZero(current.Storage.Bytes, scalarType)
                            && (item.Goal.Effective == null || item.Goal.IsCurrent(current))
                        : lockMode == LockModes.GainMultiplier
                            ? false
                            : item.Goal.IsCurrent(current);
                if(goalSatisfied)
                {
                    location?.Bound?.Invoke();
                    item.Message = hasPinnedCodeLock && !item.NeedSecondaryWriterCapture
                        ? lockMode == LockModes.ZeroClamp
                            ? $"零延迟归零代码锁保护中（已锁定 {item.PinnedPatchAddresses.Count} 处写入点 · 仅对当前目标生效）"
                            : $"零延迟代码锁保护中（已锁定 {item.PinnedPatchAddresses.Count} 处写入点 · 仅对当前目标生效）"
                        : hwStatus.Armed ? hwStatus.Reason
                        : preferHardwareGuard && source is NativeMemorySource && hwStatus.Reason.Length > 0
                            ? $"锁定中（{hwStatus.Reason}）"
                            : lockMode == LockModes.ZeroClamp ? "保持归零锁定中 · 当前值已为 0" : "锁定中 · 当前值与目标一致";
                    continue;
                }
                if (hasPinnedCodeLock && item.PinnedPatchAddresses.Count < MaxPinnedPatchesPerItem)
                    item.NeedSecondaryWriterCapture = true;
                var request=item.Request with {ExpectedValue=current.Storage.Field.Value,GamePaused=false};
                bool freshUnavailable=false;
                Godot4TrialTarget? Fresh()
                {
                    Godot4TrialTarget? fresh;
                    if(location?.Recheck is {} recheck) fresh=recheck();
                    else
                    {
                        var sample=follow?.Invoke(item.Pin, false);
                        fresh=sample==null?resolve(item.Pin):sample.Target;
                    }
                    freshUnavailable=fresh==null;
                    if(!SameLocation(item.Pin,fresh))return null;
                    if(fresh!.Storage.ValueChangedDuringRead || fresh.LinkedEffectiveValue?.ValueChangedDuringRead == true)
                        throw new Godot4ValueRaceException();
                    return fresh;
                }
                LockReadGap gap = LockReadGap.None;
                bool WaitAfterWrite()
                {
                    if (freshUnavailable && postWriteGap != null) gap = postWriteGap(item.Pin);
                    return gap != LockReadGap.None;
                }
                string observedBefore = current.Storage.Field.Value;
                EngineWriteResult result;
                if (isCustomCodec && customPulseWrite?.Invoke(current, request with { PreparingLock = true }, Fresh) is { } customResult)
                {
                    result = customResult;
                }
                else
                {
                    result = Godot4Trial.ApplyArmedLock(source,ticks,current,request,Fresh,out observedBefore,
                        postWriteGap == null ? null : WaitAfterWrite);
                }
                if (gap == LockReadGap.Field)
                    result = result with { Message = "锁定写后即时原始回读一致，等待同一开关恢复余量读取。" };
                request=request with {ExpectedValue=observedBefore};
                observeWrite?.Invoke(request,result);
                if(gap != LockReadGap.None)
                {
                    Wait(item,result.Message);
                    item.RecoverOnReadFailure = true;
                    if (gap == LockReadGap.Owner) break;
                    continue;
                }
                if(!result.Attempted && result.TransientConflict){item.Message="实验锁定保持目标："+result.Message;continue;}
                if(!result.Attempted && !result.ReadBackMatches && location!=null && follow?.Invoke(item.Pin, false) is {} after
                    && (after.Waiting || !SameLocation(item.Pin,after.Target) && CanMove(item,after.Target)))
                {
                    Wait(item,after.Waiting?after.Message:"字段归属在写入前切换，等待下一次核对。");
                    continue;
                }
                if(!result.ReadBackMatches){StopItem(item,"实验锁定已停止："+result.Message);continue;}
                if (result.Attempted)
                {
                    item.HadExternalOverwrite = true;
                    if (lockMode == LockModes.GainMultiplier)
                        item.LastObservedPrimary = [.. item.Goal.Primary];
                }
                location?.Bound?.Invoke();
                item.Message = lockMode == LockModes.NonDecreasing
                    ? $"只增不减锁定：已拦截下降并恢复底线 {item.Request.NewValue}"
                    : lockMode == LockModes.ZeroClamp
                        ? "保持归零锁定：已归零并核对回读一致"
                        : lockMode == LockModes.GainMultiplier
                            ? $"获取倍率 ×{item.GainMultiplier:G4}：已放大正向增长至 {item.Request.NewValue}"
                            : hwStatus.Armed ? hwStatus.Reason
                            : preferHardwareGuard && source is NativeMemorySource && hwStatus.Reason.Length > 0
                                ? $"回写一致（{hwStatus.Reason}）"
                            : result.Attempted?"实验锁定：即时原始回读一致；稍后正常变化继续核对，实际作用待验证"
                            :"实验锁定：目标值已满足，未写入；保持既有目标继续核对，实际作用待验证";
            }
            catch(Godot4ValueRaceException)
            {
                item.Message="本次数值在字段定位时变化，未写入；保留已启用目标，下一脉冲重新核对。";
            }
            catch(Exception ex){StopItem(item,"核对或写入异常，实验锁定已停止："+ex.Message);}
        }
        SyncFastKeeper(source);
        return Publish();
    }

    static FastLockKeeper.KeeperMode ToKeeperMode(string lockMode) => lockMode switch
    {
        LockModes.NonDecreasing => FastLockKeeper.KeeperMode.NonDecreasing,
        LockModes.ZeroClamp => FastLockKeeper.KeeperMode.ZeroClamp,
        LockModes.GainMultiplier => FastLockKeeper.KeeperMode.GainMultiplier,
        _ => FastLockKeeper.KeeperMode.Exact
    };

    static string? FormatScalarBytes(ReadOnlySpan<byte> bytes, string scalarType) => scalarType switch
    {
        "Int32" when bytes.Length == 4 => BitConverter.ToInt32(bytes).ToString(System.Globalization.CultureInfo.InvariantCulture),
        "UInt32" when bytes.Length == 4 => BitConverter.ToUInt32(bytes).ToString(System.Globalization.CultureInfo.InvariantCulture),
        "Int64" when bytes.Length == 8 => BitConverter.ToInt64(bytes).ToString(System.Globalization.CultureInfo.InvariantCulture),
        "UInt64" when bytes.Length == 8 => BitConverter.ToUInt64(bytes).ToString(System.Globalization.CultureInfo.InvariantCulture),
        "Int16" when bytes.Length == 2 => BitConverter.ToInt16(bytes).ToString(System.Globalization.CultureInfo.InvariantCulture),
        "UInt16" when bytes.Length == 2 => BitConverter.ToUInt16(bytes).ToString(System.Globalization.CultureInfo.InvariantCulture),
        "Byte" when bytes.Length == 1 => bytes[0].ToString(System.Globalization.CultureInfo.InvariantCulture),
        "SByte" when bytes.Length == 1 => unchecked((sbyte)bytes[0]).ToString(System.Globalization.CultureInfo.InvariantCulture),
        "Float32" when bytes.Length == 4 => BitConverter.ToSingle(bytes).ToString("G9", System.Globalization.CultureInfo.InvariantCulture),
        "Float64" when bytes.Length == 8 => BitConverter.ToDouble(bytes).ToString("G17", System.Globalization.CultureInfo.InvariantCulture),
        _ => null
    };

    void SyncFastKeeper(IMemorySource source)
    {
        if (source is not NativeMemorySource || !source.IsAlive)
        {
            fastKeeper.Clear();
            return;
        }
        var active = new List<FastLockKeeper.Slot>(items.Count);
        foreach (var kv in items)
        {
            var item = kv.Value;
            if (!item.Active || item.Waiting) continue;
            if (item.LockMode == LockModes.GainMultiplier && item.PinnedPatchAddresses.Count > 0)
                continue; // In-instruction gain-multiplier cave owns amplification; never double-multiply externally!
            var storage = item.Pin.Storage;
            if (storage.Address < 0x10000UL || storage.PairedValue || item.Pin.LinkedEffectiveValue != null
                || item.Goal.Primary.Length is < 1 or > 8
                || storage.Field.Note.Contains("加密结构体", StringComparison.Ordinal)
                || (storage.V8SmiTagged && item.LockMode is not (LockModes.Exact or LockModes.ZeroClamp)))
                continue;
            if (!TryBuildAllGuardsForFastKeeper(storage, out var guards))
                continue;
            var mode = ToKeeperMode(item.LockMode);
            byte[] slotBytes = mode == FastLockKeeper.KeeperMode.GainMultiplier && item.LastObservedPrimary is { Length: > 0 } obs
                ? [.. obs]
                : [.. item.Goal.Primary];
            // Preserve live ratcheted floor / baseline already updated by the 1 ms keeper thread.
            if (mode is (FastLockKeeper.KeeperMode.NonDecreasing or FastLockKeeper.KeeperMode.GainMultiplier)
                && fastKeeper.TryGetSlotBytes(kv.Key, storage.Address, mode, out var existingBytes)
                && existingBytes.Length == slotBytes.Length)
            {
                if (mode == FastLockKeeper.KeeperMode.GainMultiplier
                    || FastLockKeeper.CompareScalar(existingBytes, slotBytes, storage.Field.Type) > 0)
                {
                    slotBytes = existingBytes;
                }
            }
            active.Add(new FastLockKeeper.Slot(
                kv.Key, storage.Address, slotBytes, guards,
                mode, storage.Field.Type, item.GainMultiplier));
        }
        if (active.Count == 0) fastKeeper.Clear();
        else fastKeeper.UpdateSlots(source, active);
    }

    static bool TryBuildAllGuardsForFastKeeper(Godot4Storage storage, out (ulong Address, byte[] Expected)[] guards)
    {
        var list = new List<(ulong Address, byte[] Expected)>(8);
        static bool AppendSlices(List<(ulong Address, byte[] Expected)> dst, ulong addr, byte[] bytes)
        {
            for (int off = 0; off < bytes.Length; off += 8)
            {
                ulong sliceAddr = addr + (ulong)off;
                int chunk = Math.Min(8, bytes.Length - off);
                var slice = new byte[chunk];
                Buffer.BlockCopy(bytes, off, slice, 0, chunk);
                bool dup = false;
                for (int k = 0; k < dst.Count; k++)
                {
                    if (dst[k].Address == sliceAddr)
                    {
                        if (!dst[k].Expected.AsSpan().SequenceEqual(slice)) return false;
                        dup = true;
                        break;
                    }
                }
                if (!dup) dst.Add((sliceAddr, slice));
            }
            return true;
        }
        if (storage.GuardBytes is { Length: > 0 })
        {
            if (storage.GuardAddress < 0x10000UL || !AppendSlices(list, storage.GuardAddress, storage.GuardBytes))
            {
                guards = [];
                return false;
            }
        }
        if (storage.ContextGuards != null)
        {
            foreach (var g in storage.ContextGuards)
            {
                if (g.Bytes.Length == 0) continue;
                if (g.Address < 0x10000UL || !AppendSlices(list, g.Address, g.Bytes))
                {
                    guards = [];
                    return false;
                }
            }
        }
        guards = [.. list];
        return true;
    }

    void StopItem(Item item, string message)
    {
        var key = (item.Request.Identity, item.Request.Field);
        item.Stop(message);
        fastKeeper.RemoveKey(key);
        RestoreItemPatches(item);
        hardwareGuard.DisarmKey(key);
    }

    bool CanMove(Item item, Godot4TrialTarget? next)
    {
        if (next == null || next.Identity != item.Request.Identity || next.Storage.Field.Name != item.Request.Field)
            return false;
        bool exactType = next.Storage.Field.Type == item.Request.Type;
        bool luaNumericSubtypeSwitch = !exactType
            && next.Storage.Field.Name.StartsWith("lua.", StringComparison.Ordinal)
            && item.Request.Type is ("Float64" or "Int64")
            && next.Storage.Field.Type is ("Float64" or "Int64");
        bool v8NumericSubtypeSwitch = !exactType
            && next.Storage.Field.Name.StartsWith("v8.", StringComparison.Ordinal)
            && item.Request.Type is ("Int32" or "Float64")
            && next.Storage.Field.Type is ("Int32" or "Float64");
        if (!exactType && !luaNumericSubtypeSwitch && !v8NumericSubtypeSwitch)
            return false;
        if (!CompatibleEffectiveSlot(item.Pin.LinkedEffectiveValue, next.LinkedEffectiveValue))
            return false;
        if (EncodeGoal(next, item.Request.NewValue) is not { } goal)
            return false;
        if (exactType && !goal.Matches(item.Goal))
            return false;
        return !items.Values.Any(other => other != item && other.Active && Overlaps(other.Pin, next));
    }

    static bool CompatibleEffectiveSlot(Godot4Storage? pin, Godot4Storage? next)
        => pin == null ? next == null
            : next != null && next.Field.Name == pin.Field.Name && next.Field.Type == pin.Field.Type
                && next.Bytes.Length == pin.Bytes.Length && next.PairedValue == pin.PairedValue
                && next.GuardBytes?.Length == pin.GuardBytes?.Length;

    static LockGoal? EncodeGoal(Godot4TrialTarget target, string value)
    {
        if (Godot4Trial.EncodeTarget(target,value) is not { } primary) return null;
        if (target.LinkedEffectiveValue == null) return new(primary,null);
        return target.Storage.Field.CanLock == true && LinkedPointApply.EncodeEffectiveTarget(target,value) is { } effective
            ? new(primary,effective) : null;
    }

    void Wait(Item item,string message)
    {
        var key = (item.Request.Identity, item.Request.Field);
        fastKeeper.RemoveKey(key);
        RestoreItemPatches(item);
        hardwareGuard.DisarmKey(key);
        item.Waiting=true;
        item.Message=message;
    }

    internal static bool TryBuildHardwareGuards(Godot4Storage storage, out IReadOnlyList<(ulong Address, byte[] Expected)> guards)
    {
        const int maxGuards = 8;
        var list = new List<(ulong Address, byte[] Expected)>(maxGuards);
        if (storage.GuardBytes is { Length: > 0 })
        {
            if (storage.GuardAddress < 0x10000UL
                || !TryAppendGuardSlices(list, storage.GuardAddress, storage.GuardBytes, maxGuards))
            {
                guards = [];
                return false;
            }
        }
        if (storage.ContextGuards != null)
        {
            foreach (var g in storage.ContextGuards)
            {
                if (g.Bytes.Length == 0) continue;
                if (g.Address < 0x10000UL
                    || !TryAppendGuardSlices(list, g.Address, g.Bytes, maxGuards))
                {
                    guards = [];
                    return false;
                }
            }
        }
        guards = list;
        return true;

        static bool TryAppendGuardSlices(List<(ulong Address, byte[] Expected)> dst, ulong address, byte[] bytes, int limit)
        {
            for (int off = 0; off < bytes.Length; off += 8)
            {
                ulong sliceAddr = address + (ulong)off;
                int chunk = Math.Min(8, bytes.Length - off);
                var slice = new byte[chunk];
                Buffer.BlockCopy(bytes, off, slice, 0, chunk);
                bool duplicate = false;
                for (int k = 0; k < dst.Count; k++)
                {
                    if (dst[k].Address == sliceAddr)
                    {
                        if (!dst[k].Expected.AsSpan().SequenceEqual(slice))
                            return false;
                        duplicate = true;
                        break;
                    }
                }
                if (duplicate) continue;
                if (dst.Count >= limit) return false;
                dst.Add((sliceAddr, slice));
            }
            return true;
        }
    }

    EngineLockStatus Publish(string? message=null)
    {
        var entries=items.Values.Select(i=>new EngineLockEntry(i.Request.Identity,i.Request.Field,i.Request.NewValue,i.Active,i.Message,i.Waiting,
                RecoverOnReadFailure: i.RecoverOnReadFailure)
            {
                Prepared = i.Prepared,
                StorageBinding = i.Pin.Storage.Field.StorageBinding,
                LockMode = i.LockMode == LockModes.Exact ? null : i.LockMode,
                GainMultiplier = i.LockMode == LockModes.GainMultiplier ? i.GainMultiplier : 0
            }).ToArray();
        int count=entries.Count(i=>i.Active);
        string waiting=string.Join("；",entries.Where(e=>e.Active && e.Waiting).Select(e=>e.Message).Distinct().Take(2));
        string stopped=string.Join("；",entries.Where(e=>!e.Active && e.Message.Contains("停止",StringComparison.Ordinal))
            .Take(2).Select(e=>e.Field+"："+e.Message));
        return Status=new(count>0,message??($"实验锁定{count}项 / 列表{entries.Length}项（最多16项）；实际作用待验证"
            +(waiting.Length>0?"；"+waiting:"")+(stopped.Length>0?"；"+stopped:"")),Entries:entries);
    }
}
