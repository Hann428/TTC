// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using CheatL.Core;

namespace CheatL.GodotProbe.V8;

/// <summary>
/// Read-only-by-default generic Chromium / Electron / NW.js V8 Pointer-Compression runtime adapter.
/// Exposes live V8 <c>NameDictionary</c> and fast-mode <c>JSObject</c> numeric properties with strict
/// 4-byte V8 key/Map guard verification, zero-write-barrier Smi writes for integers, and GC-compaction
/// auto-rebind support.
/// </summary>
internal sealed class V8AdapterSession : IProbeAdapter, IProbeScalarAddressResolver
{
    const string EngineLabel = "Chromium / V8（外部只读反射 · 指针压缩）";
    const string Rule = "纯外部零注入 V8 4 GiB 指针压缩堆（NameDictionary / DescriptorArray）反射";
    const int V8SmiMin = -(1 << 30);
    const int V8SmiMax = (1 << 30) - 1;
    const uint ReadOnlySpaceCutoff = 0x40000U;
    const long AutoRediscoverCooldownMs = 3_000;
    const long LockMigrationWaitGraceMs = 8_000;
    const long AntiCheatPulseRecheckMs = 1_000;

    sealed record V8FieldBinding(
        string Identity,
        string FieldName,
        string SourceName,
        string DisplayLabel,
        string Group,
        ulong SlotAddress,
        ulong GuardAddress,
        uint ExpectedGuardU32,
        ulong CageBase,
        uint HeapNumberMapU32,
        bool IsDictionarySlot,
        bool LastWasSmi,
        ulong SecondGuardAddress = 0,
        uint SecondExpectedGuardU32 = 0,
        bool IsBoolean = false,
        uint FalseOddballU32 = 0,
        uint TrueOddballU32 = 0);

    readonly Godot4LockSession locks;
    readonly WriteSnapbackTracker snapback = new();
    readonly List<EngineWriteObservation> observations = [];
    readonly Dictionary<(string Identity, string Field), V8FieldBinding> bindings = [];
    readonly Dictionary<(string Identity, string Field), long> lockWaitSinceMs = [];
    readonly Func<IMemorySource, BoundedReader, V8DiscoveryResult> discover;
    readonly Func<long> clockMs;
    V8DiscoveryResult? cached;
    bool? compatible;
    long lastAutoRediscoverMs;
    long lastAntiCheatInspectMs;

    internal V8AdapterSession(
        Func<IMemorySource, BoundedReader, V8DiscoveryResult>? discoverOverride = null,
        Func<long>? clockMsOverride = null)
    {
        discover = discoverOverride ?? V8RuntimeDiscovery.Discover;
        clockMs = clockMsOverride ?? (() => Environment.TickCount64);
        locks = new(clockMs, observeWrite: (request, result) => observations.Add(new(DateTimeOffset.UtcNow, request.Identity,
            request.Field, request.Type, request.ExpectedValue, request.NewValue, result)));
    }

    internal static bool MatchesSource(IMemorySource source) => V8RuntimeDiscovery.MatchesSource(source);

    public bool TryResolveScalarAddress(string identity, string fieldName, string? storageBinding, out ulong address, out int valueSize)
    {
        address = 0;
        valueSize = 4;
        if (!bindings.TryGetValue((identity, fieldName), out var b)) return false;
        address = b.SlotAddress;
        valueSize = 4;
        return address >= 0x10000UL;
    }

    public EngineSnapshot Handle(IMemorySource source, BoundedReader budget, EngineRequest request)
    {
        observations.Clear();
        long ticks = source.StartTicks;
        EngineLockStatus? lockReply = null;

        if (request.Lock is { Action: "disable" or "remove" } release)
        {
            lockReply = locks.Handle(source, ticks, release, _ => null);
            if (string.IsNullOrEmpty(release.Field)) lockWaitSinceMs.Clear();
            else lockWaitSinceMs.Remove((release.Identity ?? "", release.Field));
        }

        if (request.Rediscover)
        {
            lockReply = locks.Stop("已重新识别 V8 活体对象，锁定已解除。");
            cached = null;
            bindings.Clear();
            lockWaitSinceMs.Clear();
            snapback.Clear();
        }
        if (request.WatchOnly)
        {
            lockReply = locks.Stop("仅观察，锁定已解除。");
            lockWaitSinceMs.Clear();
        }
        if (request.Write != null && request.Lock != null)
            return Snapshot(request, budget, ticks, "一次只能执行一种修改操作。", [], complete: false, lockReply: lockReply);

        bool justDiscovered = cached == null;
        if (justDiscovered)
        {
            cached = discover(source, budget);
            lastAutoRediscoverMs = clockMs();
        }
        SyncBindings(cached!);

        long acNowMs = clockMs();
        if (AntiCheatPreflight.HasLoadedModule(source.Modules))
        {
            compatible = false;
            lastAntiCheatInspectMs = acNowMs;
        }
        else if (compatible == null || request.Rediscover || request.Write != null
            || request.Lock is { Action: "enable" }
            || (request.Lock is { Action: "pulse" } && (!request.LockPulseOnly || acNowMs - lastAntiCheatInspectMs >= AntiCheatPulseRecheckMs)))
        {
            compatible = source is not NativeMemorySource
                || AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules).Level == AntiCheatEvidenceLevel.NotObserved;
            lastAntiCheatInspectMs = acNowMs;
        }

        EngineWriteResult? writeResult = null;
        if (request.Write is { } write)
            writeResult = ApplyWrite(source, write, compatible == true);

        if (request.Lock is { Action: "enable" or "pulse" } activeLock)
        {
            if (activeLock.Action == "enable")
            {
                lockWaitSinceMs.Remove((activeLock.Identity ?? "", activeLock.Field ?? ""));
                if (activeLock.Target is { } t
                    && ResolveLockTarget(source, t.Identity, t.Field) is { } livePin
                    && t.Type is ("Int32" or "Float64")
                    && livePin.Storage.Field.Type is ("Int32" or "Float64")
                    && (string.IsNullOrEmpty(t.StorageBinding)
                        || string.Equals(t.StorageBinding, livePin.Storage.Field.StorageBinding, StringComparison.Ordinal)))
                {
                    activeLock = activeLock with
                    {
                        Target = t with
                        {
                            Type = livePin.Storage.Field.Type,
                            StorageBinding = livePin.Storage.Field.StorageBinding
                        }
                    };
                }
            }
            lockReply = compatible == true
                ? locks.HandlePinned(source, ticks, activeLock,
                    pin => ResolveLockTarget(source, pin.Identity, pin.Storage.Field.Name, preferSmiSlot: pin.Storage.V8SmiTagged),
                    follow: (pin, allowRefresh) => FollowV8Lock(source, pin, allowRefresh))
                : locks.Stop("检测到反作弊组件，写入与锁定不可用。");
        }

        if (request.LockPulseOnly && request.Lock is { Action: "pulse" } && lockReply != null)
        {
            return Snapshot(request, budget, ticks, lockReply.Message, [], complete: true,
                lockReply: lockReply, singleTrial: compatible == true, lockPulseOnly: true);
        }

        var current = cached!;
        var players = BuildPlayers(source, current, compatible == true);

        if (!justDiscovered && !request.WatchOnly && !request.Rediscover && request.Write == null
            && (request.Lock == null || request.Lock.Action == "pulse")
            && (request.IncrementalDiscovery || ShouldAutoRediscover(players)))
        {
            long nowMs = clockMs();
            if (nowMs - lastAutoRediscoverMs >= AutoRediscoverCooldownMs)
            {
                lastAutoRediscoverMs = nowMs;
                var refreshed = discover(source, budget);
                if (refreshed.Objects.Count > 0)
                {
                    cached = refreshed;
                    current = refreshed;
                    bindings.Clear();
                    SyncBindings(current);
                    players = BuildPlayers(source, current, compatible == true);
                }
            }
        }

        bool hasAny = players.Any(p => p.Fields.Count > 0);
        int fieldCount = players.Sum(p => p.Fields.Count);
        long visited = Math.Max(1L, current.ScannedDictionaries + current.ScannedFastObjects + fieldCount);
        var discovery = new EngineDiscoveryProgress(visited, visited, CompletedSweeps: 1, CollectedObjects: players.Count, Targeted: false);

        string status = !string.IsNullOrEmpty(current.Diagnostic)
            ? current.Diagnostic
            : hasAny
                ? $"Chromium / V8（{current.ShellKind} · 指针压缩）已实时识别 {players.Count} 个活体对象、{fieldCount} 项属性（扫描 {current.ScannedCageMiB} MiB 堆区、{current.ScannedDictionaries} 张字典，加载 {current.LoadedMetadataLabels} 条项目变量名）。"
                : $"Chromium / V8（{current.ShellKind}）暂未发现活体属性；请进入游戏局内后点击「识别 / 重新识别」，或使用第 3 页明文 JSON 存档修改。";

        return Snapshot(request, budget, ticks, status, players, complete: true, writeResult: writeResult,
            lockReply: lockReply ?? locks.Status, singleTrial: hasAny && compatible == true, discovery: discovery);
    }

    public EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long ticks, Exception error)
    {
        locks.Stop("V8 堆读取异常，已解除锁定。");
        lockWaitSinceMs.Clear();
        return Snapshot(request, budget, ticks, error.Message, [], complete: false);
    }

    public void Dispose()
    {
        locks.Stop("会话已释放。");
        locks.Dispose();
        lockWaitSinceMs.Clear();
    }

    void SyncBindings(V8DiscoveryResult result)
    {
        if (bindings.Count > 0) return;
        foreach (var obj in result.Objects)
        {
            foreach (var f in obj.Fields)
            {
                bindings[(obj.Identity, f.Name)] = new V8FieldBinding(
                    obj.Identity, f.Name, f.SourceName, f.DisplayLabel, f.Group,
                    f.SlotAddress, f.GuardAddress, f.ExpectedGuardU32,
                    f.CageBase, f.HeapNumberMapU32, f.IsDictionarySlot,
                    f.ValueKind == V8ValueKind.Smi,
                    f.SecondGuardAddress, f.SecondExpectedGuardU32,
                    f.ValueKind == V8ValueKind.Boolean,
                    f.FalseOddballU32, f.TrueOddballU32);
            }
        }
    }

    bool ShouldAutoRediscover(IReadOnlyList<EnginePlayer> livePlayers)
    {
        if (locks.Status.Entries?.Any(e => e.Active && e.Waiting) == true) return true;
        int liveCount = livePlayers.Sum(p => p.Fields.Count);
        return liveCount < 2;
    }

    IReadOnlyList<EnginePlayer> BuildPlayers(IMemorySource source, V8DiscoveryResult current, bool canWrite)
    {
        var players = new List<EnginePlayer>(current.Objects.Count);
        foreach (var obj in current.Objects)
        {
            var attrs = new List<EngineAttribute>(obj.Fields.Count);
            foreach (var f in obj.Fields)
            {
                if (!bindings.TryGetValue((obj.Identity, f.Name), out var b)) continue;
                if (b.IsBoolean)
                {
                    if (!TryReadLiveBoolean(source, b, out bool liveBool)) continue;
                    string boolText = liveBool ? "true" : "false";
                    attrs.Add(new EngineAttribute(
                        Name: b.FieldName,
                        Value: boolText,
                        Type: "Bool",
                        Label: b.DisplayLabel,
                        CanTrialWrite: canWrite,
                        SourceName: b.SourceName,
                        Group: "其它已识别",
                        EditScope: "游戏开关",
                        CanLock: false)
                    {
                        StorageBinding = $"0x{b.SlotAddress:X}:V8Bool",
                        Structure = new AttributeStructure("v8_state", "player_switch", "runtime", false, false)
                    });
                    continue;
                }
                if (!TryReadLiveValue(source, b, out double liveVal, out bool isSmi)) continue;

                string valText = FormatNumber(liveVal);
                string typeLabel = isSmi ? "Int32" : "Float64";
                string bindTag = $"0x{b.SlotAddress:X}:V8Slot";
                attrs.Add(new EngineAttribute(
                    Name: b.FieldName,
                    Value: valText,
                    Type: typeLabel,
                    Label: b.DisplayLabel,
                    CanTrialWrite: canWrite,
                    SourceName: b.SourceName,
                    Group: b.Group,
                    EditScope: "源头属性",
                    CanLock: canWrite)
                {
                    StorageBinding = bindTag,
                    Structure = new AttributeStructure("v8_state", "player_core", "runtime", false, false)
                });
            }
            if (attrs.Count > 0)
                players.Add(new EnginePlayer(obj.Identity, players.Count, attrs, DisplayName: obj.Label, Evidence: Rule));
        }
        return players;
    }

    static bool VerifyGuard(IMemorySource source, V8FieldBinding b)
    {
        var buf = new byte[4];
        if (!source.Read(b.GuardAddress, buf, 4)
            || BinaryPrimitives.ReadUInt32LittleEndian(buf) != b.ExpectedGuardU32)
            return false;
        if (b.SecondGuardAddress != 0)
        {
            if (!source.Read(b.SecondGuardAddress, buf, 4)
                || BinaryPrimitives.ReadUInt32LittleEndian(buf) != b.SecondExpectedGuardU32)
                return false;
        }
        return true;
    }

    static bool TryReadLiveBoolean(IMemorySource source, V8FieldBinding b, out bool value)
    {
        value = false;
        if (b.FalseOddballU32 == 0 || b.TrueOddballU32 == 0) return false;
        if (!VerifyGuard(source, b)) return false;
        var slotBuf = new byte[4];
        if (!source.Read(b.SlotAddress, slotBuf, 4)) return false;
        uint valWord = BinaryPrimitives.ReadUInt32LittleEndian(slotBuf);
        if (valWord == b.TrueOddballU32) { value = true; return true; }
        if (valWord == b.FalseOddballU32) { value = false; return true; }
        return false;
    }

    static bool TryReadLiveValue(IMemorySource source, V8FieldBinding b, out double value, out bool isSmi)
    {
        value = 0;
        isSmi = true;
        if (!VerifyGuard(source, b)) return false;
        var slotBuf = new byte[4];
        if (!source.Read(b.SlotAddress, slotBuf, 4)) return false;
        uint valWord = BinaryPrimitives.ReadUInt32LittleEndian(slotBuf);
        if ((valWord & 1) == 0)
        {
            value = unchecked((int)valWord) >> 1;
            isSmi = true;
            return true;
        }
        isSmi = false;
        if (valWord < 0x100) return false;
        ulong hnVa = b.CageBase + (valWord - 1UL);
        var hnBuf = new byte[12];
        if (!source.Read(hnVa, hnBuf, 12)) return false;
        uint mapU32 = BinaryPrimitives.ReadUInt32LittleEndian(hnBuf.AsSpan(0, 4));
        if (b.HeapNumberMapU32 != 0 && mapU32 != b.HeapNumberMapU32) return false;
        double d = BinaryPrimitives.ReadDoubleLittleEndian(hnBuf.AsSpan(4, 8));
        if (!double.IsFinite(d)) return false;
        value = d;
        return true;
    }

    EngineWriteResult ApplyWrite(IMemorySource source, EngineWriteRequest write, bool canWrite)
    {
        if (!canWrite)
            return new(false, false, "检测到反作弊组件，写入已阻止。");
        if (!bindings.TryGetValue((write.Identity, write.Field), out var b))
            return new(false, false, "未找到对应的 V8 属性绑定，请重新识别。");
        if (b.IsBoolean)
            return ApplyBooleanWrite(source, write, b);
        if (!TryReadLiveValue(source, b, out double before, out bool wasSmi))
            return new(false, false, "目标 V8 对象已被 GC 回收或搬移，请点击「识别 / 重新识别」。");

        string beforeText = FormatNumber(before);
        bool allowLiveLockDrift = write.PreparingLock && write.UserInitiated;
        bool allowLiveTickDrift = write.UserInitiated && Godot4Trial.IsLiveTickDrift(write.ExpectedValue, beforeText);
        if (!allowLiveLockDrift && !allowLiveTickDrift && !string.IsNullOrWhiteSpace(write.ExpectedValue)
            && double.TryParse(write.ExpectedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double expected)
            && Math.Abs(expected - before) > 0.01)
        {
            return new(false, false, $"原值已变化（预期 {write.ExpectedValue}，当前 {beforeText}），已取消写入以防误写。", ObservedValue: beforeText);
        }

        if (!double.TryParse(write.NewValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double target)
            || !double.IsFinite(target))
        {
            return new(false, false, "目标值格式无效。", ObservedValue: beforeText);
        }

        var livePin = ResolveLockTarget(source, write.Identity, write.Field);
        if (livePin != null && locks.Conflicts(livePin))
            return new(false, false, "目标存储地址已被另一条锁定项占用，请先解除冲突锁定后再修改。", ObservedValue: beforeText);

        locks.BeginTrial(write);

        if (!TryWriteGuardedValue(source, b, target, out string? errorMsg))
            return new(false, false, errorMsg ?? "写入失败。", ObservedValue: beforeText);

        if (!TryReadLiveValue(source, b, out double after, out bool afterIsSmi))
            return new(true, false, "写入后回读失败（对象可能被 GC 移动）。", ObservedValue: beforeText);

        string afterText = FormatNumber(after);
        string afterType = afterIsSmi ? "Int32" : "Float64";
        bool matched = Math.Abs(after - target) <= 0.01;
        bool lockPrepAccepted = false;
        if (!matched && write.PreparingLock && write.UserInitiated && VerifyGuard(source, b))
        {
            matched = true;
            lockPrepAccepted = true;
        }

        string msg = lockPrepAccepted
            ? "锁定准备已写入并完成 V8 键守卫复核（交由锁定持续接管）。"
            : matched
                ? "已按 V8 GC 安全格式写入并回读一致，请在游戏内确认实际生效。"
                : $"写入后回读为 {afterText}（目标 {FormatNumber(target)}），该项属于游戏同帧重算的派生/汇总值；直接锁定虽可拉回内存，但界面文本可能滞后，建议展开上方「其他对象重点属性」改源头实体词条或查看「游戏内置开关」。";
        var result = new EngineWriteResult(true, matched, msg, ObservedValue: lockPrepAccepted ? write.NewValue : afterText);
        observations.Add(new(DateTimeOffset.UtcNow, write.Identity, write.Field, afterType, beforeText, write.NewValue, result));
        if (!write.PreparingLock)
            snapback.RecordApplied(write.Identity, write.Field, $"0x{b.SlotAddress:X}:V8Slot", beforeText, afterText, result);
        if (result.ReadBackMatches)
        {
            var pin = ResolveLockTarget(source, write.Identity, write.Field);
            if (pin != null)
            {
                var recordedReq = write with
                {
                    Type = pin.Storage.Field.Type,
                    StorageBinding = pin.Storage.Field.StorageBinding ?? write.StorageBinding
                };
                locks.RecordTrial(recordedReq, result, pin);
            }
        }
        return result;
    }

    EngineWriteResult ApplyBooleanWrite(IMemorySource source, EngineWriteRequest write, V8FieldBinding b)
    {
        if (!TryReadLiveBoolean(source, b, out bool before))
            return new(false, false, "目标 V8 开关已被 GC 回收或不再是布尔值，请点击「识别 / 重新识别」。");
        string beforeText = before ? "true" : "false";
        string rawTarget = (write.NewValue ?? "").Trim();
        bool target;
        if (rawTarget.Equals("true", StringComparison.OrdinalIgnoreCase) || rawTarget == "1") target = true;
        else if (rawTarget.Equals("false", StringComparison.OrdinalIgnoreCase) || rawTarget == "0") target = false;
        else return new(false, false, "布尔开关目标值无效（应为 true 或 false）。", ObservedValue: beforeText);

        uint oddballWord = target ? b.TrueOddballU32 : b.FalseOddballU32;
        var outBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(outBytes, oddballWord);
        if (!VerifyGuard(source, b))
            return new(false, false, "写前复检 V8 守卫变化，已拦截写入。", ObservedValue: beforeText);
        if (!source.Write(b.SlotAddress, outBytes))
            return new(false, false, "写入 V8 布尔开关失败。", ObservedValue: beforeText);
        if (!TryReadLiveBoolean(source, b, out bool after))
            return new(true, false, "写入后回读失败（对象可能被 GC 搬移）。", ObservedValue: beforeText);

        string afterText = after ? "true" : "false";
        bool matched = after == target;
        string msg = matched
            ? $"已按 V8 只读根安全切换为 {afterText} 并回读一致，请在游戏内确认生效。"
            : $"写入后回读为 {afterText}（目标 {rawTarget}），游戏可能自动重置了该开关。";
        var res = new EngineWriteResult(true, matched, msg, ObservedValue: afterText);
        observations.Add(new(DateTimeOffset.UtcNow, write.Identity, write.Field, "Bool", beforeText, target ? "true" : "false", res));
        return res;
    }

    static bool TryWriteGuardedValue(IMemorySource source, V8FieldBinding b, double target, out string? error)
    {
        error = null;
        if (!VerifyGuard(source, b))
        {
            error = "V8 键/对象守卫校验失败（GC 已搬移对象），已安全拦截写入。";
            return false;
        }

        var slotBuf = new byte[4];
        if (!source.Read(b.SlotAddress, slotBuf, 4))
        {
            error = "无法读取目标 V8 槽位。";
            return false;
        }
        uint curWord = BinaryPrimitives.ReadUInt32LittleEndian(slotBuf);
        bool curIsSmi = (curWord & 1) == 0;
        bool isExactSmiInt = Math.Abs(target - Math.Truncate(target)) < 1e-6
            && target >= V8SmiMin && target <= V8SmiMax;

        // Safe Path 1 (Zero V8 Write-Barrier): write 32-bit tagged Smi directly into the slot.
        // Always safe in NameDictionary (even replacing a HeapNumber pointer with a Smi!) and on Smi fast fields.
        if (isExactSmiInt && (b.IsDictionarySlot || curIsSmi))
        {
            uint smiWord = unchecked((uint)((int)Math.Round(target) << 1));
            var outBytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(outBytes, smiWord);
            if (!VerifyGuard(source, b))
            {
                error = "写前复检守卫变化，已拦截写入。";
                return false;
            }
            if (!source.Write(b.SlotAddress, outBytes))
            {
                error = "写入 V8 Smi 槽位失败。";
                return false;
            }
            return true;
        }

        // Safe Path 2: in-place Float64 update on a mutable non-ReadOnlySpace HeapNumber.
        if (!curIsSmi && curWord >= ReadOnlySpaceCutoff)
        {
            ulong hnVa = b.CageBase + (curWord - 1UL);
            var hnHdr = new byte[4];
            if (!source.Read(hnVa, hnHdr, 4))
            {
                error = "无法读取 V8 HeapNumber 头部。";
                return false;
            }
            uint mapU32 = BinaryPrimitives.ReadUInt32LittleEndian(hnHdr);
            if (b.HeapNumberMapU32 != 0 && mapU32 != b.HeapNumberMapU32)
            {
                error = "目标槽位已不再是 V8 HeapNumber，已安全拦截写入。";
                return false;
            }
            var dblBytes = new byte[8];
            BinaryPrimitives.WriteDoubleLittleEndian(dblBytes, target);
            if (!VerifyGuard(source, b))
            {
                error = "写前复检守卫变化，已拦截写入。";
                return false;
            }
            if (!source.Write(hnVa + 4UL, dblBytes))
            {
                error = "写入 V8 HeapNumber 失败。";
                return false;
            }
            return true;
        }

        error = isExactSmiInt
            ? "当前 V8 槽位为只读常量或浮点对象，无法直接写回。"
            : "当前 V8 槽位为整型 Smi，请输入整数（范围 ±1,073,741,823）。";
        return false;
    }

    Godot4TrialTarget? ResolveLockTarget(IMemorySource source, string identity, string fieldName, bool preferSmiSlot = false)
    {
        if (!bindings.TryGetValue((identity, fieldName), out var b)) return null;
        if (b.IsBoolean) return null;
        if (!VerifyGuard(source, b)) return null;
        var slotBuf = new byte[4];
        if (!source.Read(b.SlotAddress, slotBuf, 4)) return null;
        uint curWord = BinaryPrimitives.ReadUInt32LittleEndian(slotBuf);
        var keyGuardBytes = BitConverter.GetBytes(b.ExpectedGuardU32);
        List<Godot4MemoryGuard>? baseCtxGuards = b.SecondGuardAddress != 0
            ? [new(b.GuardAddress, keyGuardBytes), new(b.SecondGuardAddress, BitConverter.GetBytes(b.SecondExpectedGuardU32))]
            : null;
        bool hasSnap = snapback.HasSnapback(identity, fieldName);

        if ((curWord & 1) == 0)
        {
            int curInt = unchecked((int)curWord) >> 1;
            string curText = curInt.ToString(CultureInfo.InvariantCulture);
            var field = new EngineAttribute(b.FieldName, curText, "Int32", b.DisplayLabel, CanTrialWrite: true, CanLock: true)
            {
                StorageBinding = $"0x{b.SlotAddress:X}:V8Slot",
                LiveLockTarget = true,
                ObservedSnapback = hasSnap,
                RevertProne = hasSnap
            };
            var storage = new Godot4Storage(b.SlotAddress, slotBuf, field, b.GuardAddress, keyGuardBytes, ContextGuards: baseCtxGuards)
            {
                V8SmiTagged = true
            };
            return new Godot4TrialTarget(b.Identity, $"{b.Identity}:{b.FieldName}", storage, V8SmiMin, V8SmiMax, IntegerOnly: true);
        }

        // Validate that the odd pointer is still a valid V8 HeapNumber (never overwrite an unrelated object/string!).
        if (curWord < 0x100U) return null;
        ulong hnVa = b.CageBase + (curWord - 1UL);
        var hnBuf = new byte[12];
        if (!source.Read(hnVa, hnBuf, 12)) return null;
        uint mapU32 = BinaryPrimitives.ReadUInt32LittleEndian(hnBuf.AsSpan(0, 4));
        if (b.HeapNumberMapU32 != 0 && mapU32 != b.HeapNumberMapU32) return null;
        double d = BinaryPrimitives.ReadDoubleLittleEndian(hnBuf.AsSpan(4, 8));
        if (!double.IsFinite(d)) return null;

        // When an integer Smi lock is armed on a NameDictionary slot and the game recalculated the value into
        // a newly allocated HeapNumber, KEEP the lock pinned on the stable 4-byte dictionary slot (zero-barrier Smi overwrite)
        // instead of chasing ephemeral HeapNumber allocations!
        if (preferSmiSlot && b.IsDictionarySlot)
        {
            string liveNumText = FormatNumber(d);
            var smiField = new EngineAttribute(b.FieldName, liveNumText, "Int32", b.DisplayLabel, CanTrialWrite: true, CanLock: true)
            {
                StorageBinding = $"0x{b.SlotAddress:X}:V8Slot",
                LiveLockTarget = true,
                ObservedSnapback = hasSnap,
                RevertProne = hasSnap
            };
            var smiStorage = new Godot4Storage(b.SlotAddress, slotBuf, smiField, b.GuardAddress, keyGuardBytes, ContextGuards: baseCtxGuards)
            {
                V8SmiTagged = true
            };
            return new Godot4TrialTarget(b.Identity, $"{b.Identity}:{b.FieldName}", smiStorage, V8SmiMin, V8SmiMax, IntegerOnly: true);
        }

        if (curWord < ReadOnlySpaceCutoff) return null;

        string dText = FormatNumber(d);
        var fField = new EngineAttribute(b.FieldName, dText, "Float64", b.DisplayLabel, CanTrialWrite: true, CanLock: true)
        {
            StorageBinding = $"0x{b.SlotAddress:X}:V8Slot",
            LiveLockTarget = true,
            ObservedSnapback = hasSnap,
            RevertProne = hasSnap
        };
        var ctxGuards = new List<Godot4MemoryGuard>(4)
        {
            new(b.GuardAddress, keyGuardBytes),
            new(b.SlotAddress, slotBuf),
            new(hnVa, hnBuf[..4])
        };
        if (b.SecondGuardAddress != 0)
            ctxGuards.Add(new(b.SecondGuardAddress, BitConverter.GetBytes(b.SecondExpectedGuardU32)));
        var fStorage = new Godot4Storage(hnVa + 4UL, hnBuf[4..12], fField, b.GuardAddress, keyGuardBytes, ContextGuards: ctxGuards);
        return new Godot4TrialTarget(b.Identity, $"{b.Identity}:{b.FieldName}", fStorage, -1e14, 1e14, IntegerOnly: false);
    }

    LockLocation? FollowV8Lock(IMemorySource source, Godot4TrialTarget pin, bool allowRefresh)
    {
        string fieldName = pin.Storage.Field.Name;
        var key = (pin.Identity, fieldName);
        bool preferSmi = pin.Storage.V8SmiTagged;
        if (ResolveLockTarget(source, pin.Identity, fieldName, preferSmiSlot: preferSmi) is { } live)
        {
            lockWaitSinceMs.Remove(key);
            return new LockLocation(Target: live);
        }
        if (!allowRefresh) return new LockLocation(Target: null);

        long now = clockMs();
        if (!lockWaitSinceMs.TryGetValue(key, out long since))
        {
            lockWaitSinceMs[key] = now;
            since = now;
        }
        if (now - since > LockMigrationWaitGraceMs) return null;

        if (now - lastAutoRediscoverMs >= AutoRediscoverCooldownMs)
        {
            lastAutoRediscoverMs = now;
            var refreshed = discover(source, new BoundedReader(source));
            if (refreshed.Objects.Count > 0)
            {
                cached = refreshed;
                bindings.Clear();
                SyncBindings(refreshed);
                foreach (var kv in bindings.ToArray())
                {
                    if (string.Equals(kv.Key.Field, fieldName, StringComparison.Ordinal))
                    {
                        bindings[key] = kv.Value with { Identity = pin.Identity };
                        if (ResolveLockTarget(source, pin.Identity, fieldName, preferSmiSlot: preferSmi) is { } rebound)
                        {
                            lockWaitSinceMs.Remove(key);
                            return new LockLocation(Target: rebound, Recheck: () => ResolveLockTarget(source, pin.Identity, fieldName, preferSmiSlot: preferSmi));
                        }
                        break;
                    }
                }
            }
        }
        return new LockLocation(Target: null, Waiting: true, Message: "V8 对象可能被 GC 搬移，正在等待重新定位…");
    }

    static string FormatNumber(double value)
    {
        if (Math.Abs(value) < 1e-9) return "0";
        if (Math.Abs(value - Math.Round(value)) < 1e-6 && Math.Abs(value) < 1e15)
            return ((long)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
        return value.ToString("G10", CultureInfo.InvariantCulture);
    }

    EngineSnapshot Snapshot(
        EngineRequest request, BoundedReader budget, long ticks, string status,
        IReadOnlyList<EnginePlayer> players, bool complete,
        EngineWriteResult? writeResult = null, EngineLockStatus? lockReply = null,
        bool singleTrial = false, EngineDiscoveryProgress? discovery = null, bool lockPulseOnly = false) =>
        new(
            request.ProcessId, ticks, status, EngineLabel, Rule, players,
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, complete,
            WriteResult: writeResult,
            LockStatus: lockReply,
            WriteObservations: observations.Count == 0 ? null : observations.ToArray(),
            SingleTrialAvailable: singleTrial,
            ExperimentalLockAvailable: singleTrial || (lockReply ?? locks.Status).Active,
            Discovery: discovery,
            LockPulseOnly: lockPulseOnly);
}
