// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;
using CheatL.GodotProbe.LuaJit;
using CheatL.GodotProbe.Unity;

namespace CheatL.GodotProbe;

public interface IProbeAdapter : IDisposable
{
    EngineSnapshot Handle(IMemorySource source, BoundedReader budget, EngineRequest request);
    EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long ticks, Exception error);
}

public interface IProbeObservationBatch
{
    bool SupportsObservationBatch { get; }
    EngineObservationBatchResult ReadObservationBatch(IMemorySource source, BoundedReader budget, EngineObservationBatchRequest request);
}

internal interface IProbeScalarAddressResolver
{
    bool TryResolveScalarAddress(string identity, string fieldName, string? storageBinding, out ulong address, out int valueSize);
}

public sealed record ProbeAdapterRegistration(string Id, Func<string, bool> MatchesExecutable, Func<IProbeAdapter> Create,
    Func<IMemorySource, bool>? MatchesSource = null);

// Routing never grants write permission. Each adapter retains its own identity and version guards.
public sealed class ProbeSession(IReadOnlyList<ProbeAdapterRegistration>? registrations = null) : IDisposable
{
    internal static readonly ProbeAdapterRegistration Godot3 = new("godot3",
        path => GodotPackLocation.ReadVersion(path) is { Major: 3 }, () => new Godot3AdapterSession(),
        source => GodotPackLocation.ReadVersion(source.ExecutablePath) is { Major: 3 }
            && !source.Modules.Any(static m =>
                Unity.UnityMonoRuntimeDiscovery.MonoRuntimeModules.Any(r => m.Name.Equals(r, StringComparison.OrdinalIgnoreCase))));
    // Runtime module evidence takes priority over an unrelated adjacent package, as in EngineDetector.
    internal static readonly ProbeAdapterRegistration UnityIl2Cpp = new("unity-il2cpp", _ => false,
        () => new Il2CppWalletAdapterSession(),
        source => Il2CppWalletAdapterSession.MatchesSource(source) && Il2CppWalletAdapterSession.HasVerifiedLayout(source));
    internal static readonly ProbeAdapterRegistration UnityGeneric = new("unity", _ => false,
        () => new UnityAdapterSession(), UnityAdapterSession.MatchesSource);
    internal static readonly ProbeAdapterRegistration EmbeddedLua546 = new("embedded-lua-546", _ => false,
        () => new Lua546AdapterSession(), Lua546AdapterSession.MatchesSource);
    internal static readonly ProbeAdapterRegistration LuaJit = new("luajit", _ => false,
        () => new LuaJitAdapterSession(), LuaJitAdapterSession.MatchesSource);
    internal static readonly ProbeAdapterRegistration Unreal427 = new("unreal-427", _ => false,
        () => new Unreal427AdapterSession(), Unreal427AdapterSession.MatchesSource);
    internal static readonly ProbeAdapterRegistration GameMaker = new("gamemaker", _ => false,
        () => new GameMakerAdapterSession(), GameMakerAdapterSession.MatchesSource);
    internal static readonly ProbeAdapterRegistration DotNetClr = new("dotnet-clr", _ => false,
        () => new DotNet.DotNetClrAdapterSession(), DotNet.DotNetClrAdapterSession.MatchesSource);
    internal static readonly ProbeAdapterRegistration ChromiumV8 = new("chromium-v8", _ => false,
        () => new V8.V8AdapterSession(), V8.V8AdapterSession.MatchesSource);
    internal static readonly ProbeAdapterRegistration NativePe = new("native-pe", _ => false,
        () => new NativeAdapterSession(), NativeAdapterSession.MatchesSource);
    readonly IReadOnlyList<ProbeAdapterRegistration> adapters = registrations ??
#if CHEATL_DEVELOPMENT_ADAPTERS
        DevelopmentProbeAdapters.Registrations;
#else
        [UnityIl2Cpp, UnityGeneric, Godot3, EmbeddedLua546, LuaJit, Unreal427, GameMaker, DotNetClr, ChromiumV8, NativePe, new("godot4", _ => true, () => new Godot4AdapterSession())];
#endif
    readonly object sessionGate = new();
    // Strict lock hierarchy: always acquire sessionGate -> codePatchGate (never reverse).
    // Allows StopBestEffort to emergency-restore native code patches even if a slow scan holds sessionGate.
    readonly object codePatchGate = new();
    IProbeAdapter? active;
    (int Pid, long Ticks, string Executable)? identity;
    VehWriteGuardClient? codePatchObserver;
    readonly NativeCodePatchSession codePatches = new();
    int codePatchPid;
    long codePatchStartTicks;
    ulong observedDataAddress;
    int observedValueSize;
    bool observingWriters;
    bool observingAccessRw;
    CapturedWriteInstruction? capturedWriter;
    long capturedWriterHits;
    DissectedStructResult? dissectedStruct;
    readonly Godot4LockSession dissectedLocks = new();

    public EngineSnapshot Handle(IMemorySource source, EngineRequest request)
    {
        lock (sessionGate)
        {
            return HandleCore(source, request);
        }
    }

    EngineSnapshot HandleCore(IMemorySource source, EngineRequest request)
    {
        if (request.CodePatch is { } codePatch) return HandleCodePatch(source, request, codePatch);
        if (request.ObservationBatch is { } batch) return HandleObservationBatch(source, request, batch);
        var budget = new BoundedReader(source);
        bool enteredAdapter = false;
        try
        {
            if (source.ProcessId != request.ProcessId || !source.IsAlive)
                throw new InvalidDataException("进程身份变化，未执行请求。");
            var next = (source.ProcessId, source.StartTicks, source.ExecutablePath);
            if (identity != next)
            {
                bool samePendingCodePatchProc = identity == null
                    && codePatchPid == source.ProcessId
                    && codePatchStartTicks == source.StartTicks;
                if (!samePendingCodePatchProc)
                    Stop();
                GuidedDiscoveryHints.Clear();
                var registration = adapters.FirstOrDefault(a => a.MatchesSource?.Invoke(source) ?? a.MatchesExecutable(source.ExecutablePath))
                    ?? throw new InvalidDataException("当前没有匹配的读取适配器。");
                active = registration.Create();
                identity = next;
            }
            if (request.GuidedHints != null)
                GuidedDiscoveryHints.Set(request.GuidedHints);
            else if (request.Rediscover)
            {
                bool needsReset;
                lock (codePatchGate)
                    needsReset = codePatches.ActiveCount > 0 || observingWriters || capturedWriter != null || codePatchObserver != null;
                if (needsReset)
                    ResetCodePatches();
            }
            enteredAdapter = true;
            string? dissectedId = null;
            DissectedStructResult? activeDissected;
            lock (codePatchGate)
            {
                activeDissected = dissectedStruct;
                if (activeDissected != null)
                    dissectedId = activeDissected.PlayerIdentity(source.StartTicks);
            }

            // Route explicit Write / Lock targeting the auto-dissected struct player directly with full guards
            if (activeDissected != null && dissectedId != null)
            {
                if (request.Write is { } dw && string.Equals(dw.Identity, dissectedId, StringComparison.Ordinal))
                {
                    return HandleDissectedStructWrite(source, budget, request, activeDissected, dw);
                }
                if (request.Lock is { } dl
                    && (string.Equals(dl.Identity, dissectedId, StringComparison.Ordinal)
                        || string.Equals(dl.Target?.Identity, dissectedId, StringComparison.Ordinal)))
                {
                    return HandleDissectedStructLock(source, budget, request, activeDissected, dl);
                }
            }

            var snapshot = active!.Handle(source, budget, request);
            EngineCodePatchStatus? patchStatus;
            lock (codePatchGate)
            {
                patchStatus = codePatches.ActiveCount > 0 || observingWriters || capturedWriter != null
                    ? BuildCodePatchStatus(true, "")
                    : null;
            }
            if (activeDissected != null)
                snapshot = AttachDissectedStruct(source, request, snapshot, activeDissected);
            return snapshot with
            {
                SupportsObservationBatch = active is IProbeObservationBatch { SupportsObservationBatch: true },
                CodePatchStatus = patchStatus
            };
        }
        catch (Exception error)
        {
            if (!enteredAdapter || active == null)
            {
                // No current adapter action began. Never reuse the previous request's successful result.
                Stop();
                return new(request.ProcessId, source.StartTicks, error.Message, "引擎读取适配", "", [],
                    budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, false,
                    WriteResult: request.Write != null ? new(false, false, error.Message + "；没有写入。") : null,
                    ItemResult: request.ChangeItemQuantity is { } item ? new(item.RequestId, false, 0, null, false, error.Message) : null);
            }
            var recovered = active.Recover(request, budget, source.StartTicks, error);
            DissectedStructResult? activeDissectedOnRecover;
            lock (codePatchGate) activeDissectedOnRecover = dissectedStruct;
            if (activeDissectedOnRecover != null)
                recovered = AttachDissectedStruct(source, request, recovered, activeDissectedOnRecover);
            return recovered;
        }
    }

    EngineSnapshot HandleObservationBatch(IMemorySource source, EngineRequest request, EngineObservationBatchRequest batch)
    {
        // This command never enters normal polling, which can renew locks or a sustained application.
        var budget = new BoundedReader(source, maximumBytes: 4 * 1048576, maximumSeconds: 3);
        try
        {
            if (batch.StartTicks <= 0 || source.ProcessId != request.ProcessId || source.StartTicks != batch.StartTicks
                || identity != (source.ProcessId, source.StartTicks, source.ExecutablePath) || !source.IsAlive)
                throw new InvalidDataException("采样进程或会话已变化。");
            if (request is not { Rediscover: false, Write: null, Lock: null, WavePreset: null, WatchOnly: false,
                ObjectIdentity: "", ObjectFilter: "", ReadInventory: false, ChangeItemQuantity: null, FieldObservation: null })
                throw new InvalidDataException("批次采集需要独立请求，没有执行其它操作。");
            if (!Guid.TryParseExact(batch.Id, "N", out _) || batch.ObjectIds is not { Count: >= 1 and <= EngineObservationBatchRequest.MaximumObjects }
                || batch.ObjectIds.Contains(0UL) || batch.ObjectIds.Distinct().Count() != batch.ObjectIds.Count)
                throw new InvalidDataException("采样标识或候选对象无效。");
            if (active is not IProbeObservationBatch { SupportsObservationBatch: true } adapter)
                throw new InvalidDataException("当前探针会话尚未就绪或不支持批次采集。");
            var result = adapter.ReadObservationBatch(source, budget, batch);
            if (!source.IsAlive) throw new InvalidDataException("采样期间进程已退出。");
            return new(request.ProcessId, source.StartTicks, "已返回本次采样。", "引擎读取适配", "", [], budget.Bytes,
                budget.Watch.Elapsed.TotalMilliseconds, true, ObservationBatch: result, SupportsObservationBatch: true);
        }
        catch (Exception error)
        {
            return new(request.ProcessId, source.StartTicks, error.Message, "引擎读取适配", "", [], budget.Bytes,
                budget.Watch.Elapsed.TotalMilliseconds, false,
                WriteResult: request.Write != null ? new(false, false, error.Message + "没有写入。") : null);
        }
    }

    EngineSnapshot HandleCodePatch(IMemorySource source, EngineRequest request, EngineCodePatchRequest patch)
    {
        lock (codePatchGate)
        {
            return HandleCodePatchLocked(source, request, patch);
        }
    }

    EngineSnapshot HandleCodePatchLocked(IMemorySource source, EngineRequest request, EngineCodePatchRequest patch)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (source.ProcessId != request.ProcessId || !source.IsAlive)
            {
                ResetCodePatches();
                return WrapCodePatchSnapshot(request.ProcessId, source.StartTicks, watch.Elapsed.TotalMilliseconds,
                    BuildCodePatchStatus(false, "目标进程已退出或身份变化，已清理代码补丁状态。"));
            }

            if (codePatchPid != 0 && (codePatchPid != source.ProcessId || codePatchStartTicks != source.StartTicks))
                ResetCodePatches();

            string action = (patch.Action ?? "").Trim().ToLowerInvariant();
            EngineCodePatchStatus status;
            switch (action)
            {
                case "observe_writers":
                    status = StartObserveWriters(source, patch, captureReadWrite: false);
                    break;
                case "observe_access":
                    status = StartObserveWriters(source, patch, captureReadWrite: true);
                    break;
                case "poll_writers":
                    status = PollObserveWriters(source);
                    break;
                case "stop_observe":
                    StopObserveWritersOnly();
                    status = BuildCodePatchStatus(true, "已停止 DR0 写入观察。");
                    break;
                case "apply_nop":
                    StopObserveWritersOnly();
                    status = ApplyPatchAction(source, patch, mode: "nop");
                    break;
                case "apply_non_decreasing":
                    StopObserveWritersOnly();
                    status = ApplyPatchAction(source, patch, mode: "non_decreasing");
                    break;
                case "apply_fixed_value":
                    StopObserveWritersOnly();
                    status = ApplyPatchAction(source, patch, mode: "fixed_value");
                    break;
                case "apply_faction_ohk":
                    StopObserveWritersOnly();
                    status = ApplyPatchAction(source, patch, mode: "faction_ohk");
                    break;
                case "apply_faction_damage_mult":
                    StopObserveWritersOnly();
                    status = ApplyPatchAction(source, patch, mode: "faction_damage_mult");
                    break;
                case "apply_cost_branch_bypass":
                    StopObserveWritersOnly();
                    status = ApplyPatchAction(source, patch, mode: "cost_branch_bypass");
                    break;
                case "restore":
                    status = RestoreSinglePatch(patch);
                    break;
                case "restore_all":
                    StopObserveWritersOnly();
                    codePatches.RestoreAll();
                    bool allRestored = codePatches.ActiveCount == 0;
                    status = BuildCodePatchStatus(allRestored, allRestored
                        ? "已无损还原全部代码补丁并释放跳板。"
                        : $"仍有 {codePatches.ActiveCount} 项代码补丁未能确认还原，已保留记录以供重试。");
                    break;
                case "status":
                    status = BuildCodePatchStatus(true, "已同步代码补丁状态。");
                    break;
                case "dissect_struct":
                    status = DissectCapturedStruct(source, patch);
                    break;
                case "reverse_dissect_address":
                    status = ReverseDissectAddress(source, patch);
                    break;
                default:
                    status = BuildCodePatchStatus(false, $"未知的代码补丁操作：{patch.Action}");
                    break;
            }
            return WrapCodePatchSnapshot(request.ProcessId, source.StartTicks, watch.Elapsed.TotalMilliseconds, status);
        }
        catch (Exception ex)
        {
            return WrapCodePatchSnapshot(request.ProcessId, source.StartTicks, watch.Elapsed.TotalMilliseconds,
                BuildCodePatchStatus(false, $"代码补丁请求失败：{ex.Message}"));
        }
    }

    EngineCodePatchStatus StartObserveWriters(IMemorySource source, EngineCodePatchRequest patch, bool captureReadWrite = false)
    {
        ulong targetAddr = patch.TargetAddress;
        int size = patch.ValueSize is 1 or 2 or 4 or 8 ? patch.ValueSize : 4;
        if (targetAddr == 0
            && identity == (source.ProcessId, source.StartTicks, source.ExecutablePath)
            && active is IProbeScalarAddressResolver resolver
            && !string.IsNullOrWhiteSpace(patch.FieldName)
            && resolver.TryResolveScalarAddress(patch.Identity, patch.FieldName, patch.StorageBinding, out ulong resolvedAddr, out int resolvedSize))
        {
            targetAddr = resolvedAddr;
            if (resolvedSize is 1 or 2 or 4 or 8) size = resolvedSize;
        }
        if (targetAddr < 0x10000UL || targetAddr >= 0x00007FFFFFFFFFFFUL)
            return BuildCodePatchStatus(false, "目标数据地址无效或尚未定位实际标量存储，无法开启观察。");
        var ac = AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules);
        if (ac.Level != AntiCheatEvidenceLevel.NotObserved)
            return BuildCodePatchStatus(false, $"检测到反作弊或检查未通过（{ac.Summary}），已阻止 DR0 硬件观察。");

        codePatchPid = source.ProcessId;
        codePatchStartTicks = source.StartTicks;
        observedDataAddress = targetAddr;
        observedValueSize = size;
        observingAccessRw = captureReadWrite;
        capturedWriter = null;
        capturedWriterHits = 0;

        codePatchObserver ??= new VehWriteGuardClient();
        var slot = codePatchObserver.TryObserveSlot(source, ("codepatch", "observe"), observedDataAddress, observedValueSize, captureReadWrite: captureReadWrite);
        if (!slot.Armed)
        {
            StopObserveWritersOnly();
            return BuildCodePatchStatus(false, slot.Reason);
        }

        observingWriters = true;
        return BuildCodePatchStatus(true, captureReadWrite
            ? $"已对 0x{observedDataAddress:X} 开启 DR0 读写访问观察（只读不改内存），请在游戏中让界面显示或操作该数值…"
            : $"已对 0x{observedDataAddress:X} 开启 DR0 只读写入观察，请在游戏中触发一次数值变化…");
    }

    EngineCodePatchStatus PollObserveWriters(IMemorySource source)
    {
        if (!observingWriters || codePatchObserver == null || observedDataAddress == 0)
            return BuildCodePatchStatus(true, capturedWriter != null ? "已捕获访问指令。" : "当前未处于 DR0 观察状态。");

        var slot = codePatchObserver.TryObserveSlot(source, ("codepatch", "observe"), observedDataAddress, observedValueSize, captureReadWrite: observingAccessRw);
        if (slot.InterceptCount > 0 && slot.LastWriterRip != 0)
        {
            var analyzed = observingAccessRw
                ? NativeX64WriteInstructionAnalyzer.AnalyzeAccessAtPostRip(source, slot.LastWriterRip)
                : NativeX64WriteInstructionAnalyzer.AnalyzeAtPostWriteRip(source, slot.LastWriterRip);
            if (analyzed != null)
            {
                bool wasRw = observingAccessRw;
                capturedWriter = analyzed;
                capturedWriterHits = slot.InterceptCount;
                dissectedStruct = NativeStructNeighborDissector.TryDissect(source, observedDataAddress, analyzed);
                StopObserveWritersOnly();
                string kindTag = wasRw && !analyzed.CanSafeNop ? "读写访问指令" : "写入指令";
                string dissectNote = dissectedStruct is { Fields.Count: > 1 } ds
                    ? $"；已自动剖析同结构体 {ds.DisplayClassName} 共 {ds.Fields.Count} 项字段"
                    : "";
                return BuildCodePatchStatus(true,
                    $"已捕获{kindTag}：{analyzed.ModuleName}+0x{analyzed.Rva:X} · {analyzed.Summary}（原字节 {Convert.ToHexString(analyzed.OriginalBytes)}）{dissectNote}");
            }
            return BuildCodePatchStatus(true,
                $"已命中访问（RIP=0x{slot.LastWriterRip:X}，累计 {slot.InterceptCount} 次），继续观察中…");
        }
        if (!slot.Armed)
        {
            StopObserveWritersOnly();
            return BuildCodePatchStatus(false, slot.Reason);
        }
        return BuildCodePatchStatus(true, observingAccessRw
            ? $"DR0 读写访问观察中（0x{observedDataAddress:X}），等待指令读取或写入该地址…"
            : $"DR0 只读观察中（0x{observedDataAddress:X}），等待目标地址发生写入…");
    }

    EngineCodePatchStatus ApplyPatchAction(IMemorySource source, EngineCodePatchRequest patch, string mode)
    {
        var target = capturedWriter;
        if (target == null || (patch.TargetAddress != 0 && target.Address != patch.TargetAddress))
            return BuildCodePatchStatus(false, "尚未捕获匹配的写入指令，请先点击「捕获写入指令」。");
        if (!string.IsNullOrWhiteSpace(patch.OriginalHex)
            && !Convert.ToHexString(target.OriginalBytes).Equals(patch.OriginalHex.Trim(), StringComparison.OrdinalIgnoreCase))
            return BuildCodePatchStatus(false, "捕获指令原字节与请求不一致，已安全取消。");

        CodePatchResult res;
        if (mode == "fixed_value")
        {
            if (!TryEncodeFixedPatchValue(target, patch.FixedValue, out byte[] valueBytes, out string err))
                return BuildCodePatchStatus(false, err);
            res = codePatches.ApplyFixedValueDetour(source, target, valueBytes, patch.FixedValue.Trim());
        }
        else if (mode == "non_decreasing")
        {
            res = codePatches.ApplyNonDecreasingDetour(source, target);
        }
        else if (mode is "faction_ohk" or "faction_damage_mult")
        {
            var allies = patch.AlliedAddresses is { Count: > 0 } explicitAllies
                ? explicitAllies
                : observedDataAddress >= 0x10000UL ? [observedDataAddress] : Array.Empty<ulong>();
            if (allies.Count == 0)
                return BuildCodePatchStatus(false, "缺少己方安全地址列表，为防止误伤己方，已取消部署阵营反向伤害跳板。");
            int mult = mode == "faction_ohk" ? 1 : Math.Clamp(patch.Multiplier > 1 ? patch.Multiplier : 5, 2, 1000);
            res = codePatches.ApplyFactionReverseDamageDetour(source, target, allies, mult,
                oneHitKill: mode == "faction_ohk", protectAllies: patch.ProtectAllies);
        }
        else if (mode == "cost_branch_bypass")
        {
            var branch = NativeX64WriteInstructionAnalyzer.AnalyzePrecedingCostCheckBranch(source, target.Address);
            if (branch == null)
                return BuildCodePatchStatus(false, "未在当前扣减指令前 48 字节内识别到安全的资源校验条件跳转分支（cmp/ucomiss + jb/jl/jae/jge）。");
            res = codePatches.ApplyGuardedBranchBypassPatch(source, branch);
        }
        else
        {
            res = codePatches.ApplyNopPatch(source, target);
        }
        return BuildCodePatchStatus(res.Applied && res.Verified, res.Message);
    }

    internal static bool TryEncodeFixedPatchValue(CapturedWriteInstruction target, string raw, out byte[] bytes, out string error)
    {
        bytes = [];
        error = "";
        string text = (raw ?? "").Trim();
        if (text.Length == 0)
        {
            error = "请输入固定写入目标值（如 999 或 100.5）。";
            return false;
        }
        bool isFloat = target.Kind == NativeWriteInstructionKind.FloatStore;
        bool isWide = NativeCodePatchSession.IsDoubleWidthWrite(target);
        if (isFloat)
        {
            if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d)
                || !double.IsFinite(d))
            {
                error = $"无法将「{text}」解析为有效浮点数。";
                return false;
            }
            if (!isWide)
            {
                float f = (float)d;
                if (!float.IsFinite(f))
                {
                    error = $"浮点数「{text}」超出 32 位 float 范围。";
                    return false;
                }
                bytes = BitConverter.GetBytes(f);
            }
            else
            {
                bytes = BitConverter.GetBytes(d);
            }
            return true;
        }
        if (!long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long v))
        {
            error = $"无法将「{text}」解析为有效整数。";
            return false;
        }
        if (!isWide && (v < int.MinValue || v > int.MaxValue))
        {
            error = $"整数「{text}」超出 32 位范围。";
            return false;
        }
        bytes = isWide ? BitConverter.GetBytes(v) : BitConverter.GetBytes((int)v);
        return true;
    }

    EngineCodePatchStatus RestoreSinglePatch(EngineCodePatchRequest patch)
    {
        ulong addr = patch.TargetAddress != 0 ? patch.TargetAddress : (capturedWriter?.Address ?? 0);
        if (addr == 0)
            return BuildCodePatchStatus(false, "未指定要还原的指令地址。");
        var res = codePatches.RestorePatch(addr);
        return BuildCodePatchStatus(res.Applied && res.Verified, res.Message);
    }

    void StopObserveWritersOnly()
    {
        lock (codePatchGate)
        {
            observingWriters = false;
            observingAccessRw = false;
            var observer = codePatchObserver;
            codePatchObserver = null;
            if (observer != null)
            {
                try { observer.DisarmKey(("codepatch", "observe")); } catch { }
                try { observer.Dispose(); } catch { }
            }
        }
    }

    void ResetCodePatches()
    {
        lock (codePatchGate)
        {
            observingWriters = false;
            observingAccessRw = false;
            codePatches.RestoreAll();
            try { codePatchObserver?.Dispose(); } catch { }
            codePatchObserver = null;
            if (codePatches.ActiveCount == 0)
            {
                codePatchPid = 0;
                codePatchStartTicks = 0;
            }
            observedDataAddress = 0;
            observedValueSize = 0;
            capturedWriter = null;
            capturedWriterHits = 0;
            dissectedStruct = null;
            dissectedLocks.Stop("代码补丁会话已重置。");
        }
    }

    EngineCodePatchStatus DissectCapturedStruct(IMemorySource source, EngineCodePatchRequest patch)
    {
        ulong dataAddr = patch.TargetAddress != 0 ? patch.TargetAddress : observedDataAddress;
        var writer = capturedWriter;
        if (writer == null && !string.IsNullOrWhiteSpace(patch.OriginalHex) && dataAddr != 0)
        {
            // Allow caller to specify a known instruction VA in FixedValue ("0x...") for offline/deterministic dissection
            string ripText = (patch.FixedValue ?? "").Trim();
            if (ripText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && ulong.TryParse(ripText[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ulong postRip))
            {
                writer = NativeX64WriteInstructionAnalyzer.AnalyzeAccessAtPostRip(source, postRip);
                if (writer != null)
                {
                    capturedWriter = writer;
                    observedDataAddress = dataAddr;
                }
            }
        }
        if (writer == null || dataAddr == 0)
            return BuildCodePatchStatus(false, "请先捕获访问/写入指令后再执行同结构体自动剖析。");

        dissectedStruct = NativeStructNeighborDissector.TryDissect(source, dataAddr, writer);
        if (dissectedStruct == null)
            return BuildCodePatchStatus(false, "当前指令未使用 [基址寄存器+偏移] 结构成员寻址，暂无法自动剖析同结构体。");
        return BuildCodePatchStatus(true,
            $"已剖析 {dissectedStruct.DisplayClassName}（基址 0x{dissectedStruct.ObjectBase:X}，共 {dissectedStruct.Fields.Count} 项同结构体字段）。");
    }

    EngineCodePatchStatus ReverseDissectAddress(IMemorySource source, EngineCodePatchRequest patch)
    {
        ulong dataAddr = patch.TargetAddress != 0 ? patch.TargetAddress : observedDataAddress;
        if (dataAddr < 0x10000UL || dataAddr >= 0x00007FFFFFFFFFFFUL)
            return BuildCodePatchStatus(false, "请先在通用扫描中选中有效候选地址，再反推所属宿主对象。");

        int size = patch.ValueSize is 1 or 2 or 4 or 8 ? patch.ValueSize : 4;
        var unity = active as UnityAdapterSession;
        var result = ReverseHostObjectResolver.TryDissectFromAddress(
            source,
            dataAddr,
            size,
            valueTypeHint: null,
            anchorConcept: patch.FieldLabel,
            monoLayout: unity?.ActiveMonoLayout,
            il2cppLayout: unity?.ActiveIl2CppLayout);
        if (result == null || result.Fields.Count == 0)
            return BuildCodePatchStatus(false, $"未在 0x{dataAddr:X} 附近识别到可验证的 Mono/IL2CPP 对象或原生结构体。");

        codePatchPid = source.ProcessId;
        codePatchStartTicks = source.StartTicks;
        dissectedStruct = result;
        observedDataAddress = dataAddr;
        observedValueSize = size;
        return BuildCodePatchStatus(true,
            $"已通过{result.ModuleName}反推 {result.DisplayClassName}（基址 0x{result.ObjectBase:X}，锚点 +0x{result.AnchorOffset:X}，共拉出 {result.Fields.Count} 项兄弟属性）。");
    }

    EngineSnapshot AttachDissectedStruct(IMemorySource source, EngineRequest request, EngineSnapshot snapshot, DissectedStructResult activeDissected)
    {
        if (request.WatchOnly)
            dissectedLocks.Stop("仅观察，结构剖析锁定已解除。");
        else if (request.Lock is { Action: "pulse" } pulse && dissectedLocks.Status.Active)
            dissectedLocks.Handle(source, source.StartTicks, pulse, fn => ResolveDissectedField(source, activeDissected, fn, true));

        bool canEditDissected = !request.WatchOnly && !AntiCheatPreflight.HasLoadedModule(source.Modules);
        var freshBudget = new BoundedReader(source, 4 * 1048576, 3);
        var dTargets = NativeStructNeighborDissector.ReadCurrentTargets(source, freshBudget, activeDissected, source.StartTicks, canEditDissected);
        if (dTargets.Count == 0)
            return snapshot;

        var dPlayer = new EnginePlayer(
            activeDissected.PlayerIdentity(source.StartTicks),
            snapshot.Players.Count,
            dTargets.Select(static t => t.Storage.Field).ToArray(),
            $"结构同源剖析 · {activeDissected.DisplayClassName}",
            $"{dTargets.Count} 项同结构体字段（由 {activeDissected.ModuleName}+0x{activeDissected.ModuleRva:X} 自动反推）");
        return snapshot with
        {
            Players = [.. snapshot.Players, dPlayer],
            SingleTrialAvailable = snapshot.SingleTrialAvailable || canEditDissected,
            ExperimentalLockAvailable = snapshot.ExperimentalLockAvailable || canEditDissected || dissectedLocks.Status.Active
        };
    }

    Godot4TrialTarget? ResolveDissectedField(IMemorySource source, DissectedStructResult dissected, string fieldName, bool canEdit)
    {
        var reader = new BoundedReader(source, 2 * 1048576, 2);
        return NativeStructNeighborDissector.ReadCurrentTargets(source, reader, dissected, source.StartTicks, canEdit)
            .FirstOrDefault(t => string.Equals(t.Storage.Field.Name, fieldName, StringComparison.Ordinal));
    }

    EngineSnapshot HandleDissectedStructWrite(
        IMemorySource source, BoundedReader budget, EngineRequest request, DissectedStructResult dissected, EngineWriteRequest edit)
    {
        bool canEdit = !request.WatchOnly && !AntiCheatPreflight.HasLoadedModule(source.Modules);
        var target = ResolveDissectedField(source, dissected, edit.Field, canEdit);
        EngineWriteResult writeRes;
        if (!canEdit || !edit.UserInitiated || target == null
            || string.IsNullOrEmpty(edit.StorageBinding)
            || edit.StorageBinding != target.Storage.Field.StorageBinding)
        {
            writeRes = new(false, false, "结构剖析字段绑定或守卫校验未通过，没有写入。");
        }
        else if (dissectedLocks.Conflicts(target))
        {
            writeRes = new(false, false, "请先解除重叠锁定，再应用目标值；没有写入。");
        }
        else
        {
            dissectedLocks.BeginTrial(edit);
            writeRes = Godot4Trial.Apply(source, source.StartTicks, target, edit,
                () => ResolveDissectedField(source, dissected, edit.Field, true));
            dissectedLocks.RecordTrial(edit, writeRes, target);
        }
        var liveTargets = NativeStructNeighborDissector.ReadCurrentTargets(source, budget, dissected, source.StartTicks, canEdit);
        EnginePlayer[] players = liveTargets.Count > 0
            ? [new(dissected.PlayerIdentity(source.StartTicks), 0, liveTargets.Select(static t => t.Storage.Field).ToArray(),
                $"结构同源剖析 · {dissected.DisplayClassName}", $"{liveTargets.Count} 项同结构体字段")]
            : [];
        return new(request.ProcessId, source.StartTicks, writeRes.Message, "原生结构剖析", "", players,
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, true,
            WriteResult: writeRes, LockStatus: dissectedLocks.Status,
            SingleTrialAvailable: canEdit, ExperimentalLockAvailable: canEdit || dissectedLocks.Status.Active);
    }

    EngineSnapshot HandleDissectedStructLock(
        IMemorySource source, BoundedReader budget, EngineRequest request, DissectedStructResult dissected, EngineLockRequest lockReq)
    {
        bool canEdit = !request.WatchOnly && !AntiCheatPreflight.HasLoadedModule(source.Modules);
        var lockStatus = canEdit
            ? dissectedLocks.Handle(source, source.StartTicks, lockReq, fn => ResolveDissectedField(source, dissected, fn, true))
            : dissectedLocks.Stop("检测到反作弊或仅观察模式，结构剖析锁定已解除。");
        var liveTargets = NativeStructNeighborDissector.ReadCurrentTargets(source, budget, dissected, source.StartTicks, canEdit);
        EnginePlayer[] players = liveTargets.Count > 0
            ? [new(dissected.PlayerIdentity(source.StartTicks), 0, liveTargets.Select(static t => t.Storage.Field).ToArray(),
                $"结构同源剖析 · {dissected.DisplayClassName}", $"{liveTargets.Count} 项同结构体字段")]
            : [];
        return new(request.ProcessId, source.StartTicks, lockStatus.Message, "原生结构剖析", "", players,
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, true,
            LockStatus: lockStatus,
            SingleTrialAvailable: canEdit, ExperimentalLockAvailable: canEdit || lockStatus.Active);
    }

    EngineCodePatchStatus BuildCodePatchStatus(bool success, string message) =>
        new(success, message, observingWriters, observedDataAddress,
            capturedWriter is { } w
                ? new EngineCapturedWriterInfo(
                    w.ModuleName, w.Rva, w.Address, Convert.ToHexString(w.OriginalBytes),
                    w.Kind.ToString(), w.Summary, w.CanSafeNop, w.CanNonDecreasingDetour, capturedWriterHits,
                    w.CanFixedValueDetour, w.Kind == NativeWriteInstructionKind.FloatStore)
                : null,
            codePatches.ListActivePatches());

    static EngineSnapshot WrapCodePatchSnapshot(int pid, long startTicks, double elapsedMs, EngineCodePatchStatus status) =>
        new(pid, startTicks, status.Message, "代码补丁引擎", "", [], 0, elapsedMs, true, CodePatchStatus: status);

    public void Stop()
    {
        lock (sessionGate)
        {
            StopUnlocked();
        }
    }

    internal bool StopBestEffort(int timeoutMs = 400)
    {
        bool taken = false;
        try
        {
            Monitor.TryEnter(sessionGate, timeoutMs, ref taken);
            if (taken)
            {
                StopUnlocked();
                return codePatches.ActiveCount == 0;
            }
        }
        finally
        {
            if (taken) Monitor.Exit(sessionGate);
        }

        // sessionGate is held by a slow/blocked read during process exit; still emergency-restore active code patches and DR0.
        bool patchTaken = false;
        try
        {
            Monitor.TryEnter(codePatchGate, timeoutMs, ref patchTaken);
            if (!patchTaken) return false;
            ResetCodePatches();
            return codePatches.ActiveCount == 0;
        }
        finally
        {
            if (patchTaken) Monitor.Exit(codePatchGate);
        }
    }

    void StopUnlocked()
    {
        ResetCodePatches();
        var previous = active;
        active = null;
        identity = null;
        previous?.Dispose();
    }

    public void Dispose() => Stop();
}
