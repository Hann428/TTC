// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;

namespace CheatL.GodotProbe.LuaJit;

/// <summary>
/// Cross-game generic external LuaJIT 2.0/2.1 &amp; LÖVE2D probe adapter (zero injection,
/// GC-safe table/node/key/string guards, inventory-table routing, full write + live lock + scene auto-refresh).
/// </summary>
internal sealed class LuaJitAdapterSession : IProbeAdapter, IProbeScalarAddressResolver
{
    const string Rule = "LuaJIT / LÖVE2D 外部只读运行时探针（零注入、表/键全守卫）";
    readonly List<EngineWriteObservation> observations = [];
    readonly Godot4LockSession locks;
    readonly WriteSnapbackTracker snapback = new();
    ModuleInfo? loadedLuaModule;
    LuaJitRuntimeDiscovery.LuaJitVmLayout? vmLayout;
    bool vmLocateAttempted;
    List<LuaJitRuntimeDiscovery.LuaJitScalarSpec> specs = [];
    List<LuaJitRuntimeDiscovery.LuaJitScalarSpec> inventorySpecs = [];
    readonly HashSet<ulong> observedZeroAddrs = [];
    Dictionary<string, Godot4TrialTarget> lastTargets = new(StringComparer.Ordinal);
    string lastSummary = "";
    long lastRediscoverMs;
    long lastDiscoverDurationMs;
    int unchangedSyncCount;
    bool? compatible;
    long lastAntiCheatMs;
    const long RediscoverCooldownMs = 2500;
    const long AntiCheatRecheckMs = 1000;

    public LuaJitAdapterSession() : this(null) { }

    internal LuaJitAdapterSession(Func<long>? milliseconds)
    {
        locks = new(milliseconds, (write, result) =>
            observations.Add(new(DateTimeOffset.UtcNow, write.Identity, write.Field, write.Type,
                write.ExpectedValue, write.NewValue, result)));
    }

    internal static bool MatchesSource(IMemorySource source) =>
        LuaJitRuntimeDiscovery.FindLuaJitModule(source) != null;

    public bool TryResolveScalarAddress(string identity, string fieldName, string? storageBinding, out ulong address, out int valueSize)
    {
        address = 0;
        valueSize = 8;
        if (lastTargets.TryGetValue(fieldName, out var target)
            && (string.IsNullOrEmpty(storageBinding) || string.Equals(target.Storage.Field.StorageBinding, storageBinding, StringComparison.Ordinal)))
        {
            address = target.Storage.Address;
            valueSize = target.Storage.Bytes.Length;
            return address >= 0x10000UL && valueSize is 4 or 8;
        }
        return false;
    }

    public EngineSnapshot Handle(IMemorySource source, BoundedReader budget, EngineRequest request)
    {
        observations.Clear();
        long ticks = source.StartTicks;
        string engineLabel = source.Modules.Any(m => m.Name.Equals("love.dll", StringComparison.OrdinalIgnoreCase))
            ? "LÖVE2D / LuaJIT"
            : "LuaJIT 2.x";
        EngineLockStatus? lockReply = null;
        if (request.Lock is { Action: "disable" or "remove" } release)
            lockReply = locks.Handle(source, ticks, release, _ => null);

        if (request.Rediscover)
        {
            lockReply = locks.Stop("已重新识别 LuaJIT 运行时，锁定已解除。");
            loadedLuaModule = null;
            vmLayout = null;
            vmLocateAttempted = false;
            specs.Clear();
            inventorySpecs.Clear();
            observedZeroAddrs.Clear();
            lastTargets.Clear();
            lastSummary = "";
            lastDiscoverDurationMs = 0;
            unchangedSyncCount = 0;
            snapback.Clear();
        }
        if (request.WatchOnly)
            lockReply = locks.Stop("仅观察，锁定已解除。");
        if (request.Write != null && request.Lock != null)
            return Failed(request, budget, ticks, engineLabel, "一次只能执行一种修改操作。");

        var luaMod = LuaJitRuntimeDiscovery.FindLuaJitModule(source);
        if (luaMod == null)
            return Failed(request, budget, ticks, engineLabel, "LuaJIT 运行时模块身份未能核对。");

        if (loadedLuaModule != luaMod)
        {
            if (locks.Status.Entries?.Count > 0)
                lockReply = locks.Stop("LuaJIT 模块或进程会话变化，已解除锁定。");
            loadedLuaModule = luaMod;
            vmLayout = null;
            vmLocateAttempted = false;
            specs.Clear();
            inventorySpecs.Clear();
            observedZeroAddrs.Clear();
            lastTargets.Clear();
            lastDiscoverDurationMs = 0;
            unchangedSyncCount = 0;
            snapback.Clear();
        }

        long nowMs = locks.ClockNow();
        if (AntiCheatPreflight.HasLoadedModule(source.Modules))
        {
            compatible = false;
            lastAntiCheatMs = nowMs;
        }
        else if (compatible == null || (nowMs - lastAntiCheatMs) >= AntiCheatRecheckMs)
        {
            compatible = source is not NativeMemorySource
                || AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules).Level == AntiCheatEvidenceLevel.NotObserved;
            lastAntiCheatMs = nowMs;
        }
        bool canEdit = compatible == true && !request.WatchOnly;
        string identity = $"{ticks}:luajit:global";
        string invIdentity = $"{identity}:inventory";

        bool targetedHint = !string.IsNullOrWhiteSpace(request.TargetValueHint);

        if (request.LockPulseOnly && request.Lock is { Action: "pulse" } fastPulse
            && request.Write == null && !request.Rediscover && !request.WatchOnly && !targetedHint
            && (specs.Count > 0 || inventorySpecs.Count > 0))
        {
            var fastReply = canEdit
                ? locks.Handle(source, ticks, fastPulse, fn => ResolveField(source, fn, identity, invIdentity, true))
                : locks.Stop("检测到反作弊组件，写入与锁定不可用。");
            return new(request.ProcessId, ticks, "LuaJIT 锁定脉冲", engineLabel, Rule, [],
                budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, true,
                LockStatus: fastReply, WriteObservations: observations.ToArray(),
                WatchOnly: request.WatchOnly, GenericReadOnly: true,
                SingleTrialAvailable: canEdit, ExperimentalLockAvailable: canEdit || fastReply.Active,
                LockPulseOnly: true);
        }

        if (vmLayout == null && (!vmLocateAttempted || request.Rediscover || (nowMs - lastRediscoverMs) >= RediscoverCooldownMs))
        {
            vmLocateAttempted = true;
            vmLayout = LuaJitRuntimeDiscovery.TryLocateVm(source, budget, luaMod);
            lastRediscoverMs = nowMs;
        }

        var targets = new List<Godot4TrialTarget>();
        var invTargets = new List<Godot4TrialTarget>();
        if (vmLayout is { } liveVm)
        {
            if ((specs.Count == 0 && inventorySpecs.Count == 0) || request.Rediscover || targetedHint)
            {
                long t0 = budget.Watch.ElapsedMilliseconds;
                var disc = LuaJitRuntimeDiscovery.Discover(budget, liveVm, identity, canEdit, targetValueHint: request.TargetValueHint);
                lastDiscoverDurationMs = Math.Max(1, budget.Watch.ElapsedMilliseconds - t0);
                specs = [.. disc.Specs];
                inventorySpecs = disc.InventorySpecs is { Count: > 0 } isList ? [.. isList] : [];
                targets.AddRange(disc.Targets);
                if (disc.InventoryTargets is { Count: > 0 } itList) invTargets.AddRange(itList);
                RecordZeroValueObservations(disc.Targets);
                lastSummary = disc.Summary;
                lastRediscoverMs = nowMs;
                unchangedSyncCount = 0;
            }
            else
            {
                bool anyPromoted = false;
                for (int i = 0; i < specs.Count; i++)
                {
                    var s = specs[i];
                    if (LuaJitRuntimeDiscovery.ReadCurrent(budget, s, identity, canEdit) is { } t)
                    {
                        if (!s.IsBoolean && observedZeroAddrs.Contains(s.ValueAddress) && IsNonZeroNumericText(t.Storage.Field.Value))
                        {
                            observedZeroAddrs.Remove(s.ValueAddress);
                            if (s.EvidenceRank < 12 || !s.IsNonZero)
                            {
                                var promoted = s with { EvidenceRank = 12, IsNonZero = true };
                                specs[i] = promoted;
                                t = LuaJitRuntimeDiscovery.ReadCurrent(budget, promoted, identity, canEdit) ?? t;
                                anyPromoted = true;
                            }
                        }
                        else if (!s.IsBoolean && !IsNonZeroNumericText(t.Storage.Field.Value))
                        {
                            observedZeroAddrs.Add(s.ValueAddress);
                        }
                        targets.Add(t);
                    }
                }
                foreach (var s in inventorySpecs)
                {
                    if (LuaJitRuntimeDiscovery.ReadCurrent(budget, s, invIdentity, canEdit) is { } it)
                        invTargets.Add(it);
                }

                // Trigger fast auto-refresh whenever ANY field drops (e.g. Battle <-> World Map scene transition)
                // or adaptive periodic sync (8s -> up to 24s when unchanged, always <1% duty cycle) so new scene/save tables appear cleanly!
                bool anyDropped = targets.Count < specs.Count || invTargets.Count < inventorySpecs.Count || (targets.Count == 0 && invTargets.Count == 0);
                bool cooldownReady = (nowMs - lastRediscoverMs) >= RediscoverCooldownMs;
                long adaptiveSyncMs = Math.Clamp(Math.Max(8000, lastDiscoverDurationMs * 10) + Math.Min(unchangedSyncCount, 4) * 4000L, 8000, 24000);
                bool periodicSceneSync = !request.WatchOnly
                    && ((nowMs - lastRediscoverMs) >= adaptiveSyncMs
                        || ((nowMs - lastRediscoverMs) >= 4500 && (request.IncrementalDiscovery || targets.Count < 16)));
                if (((anyDropped && cooldownReady) || periodicSceneSync)
                    && request.Write == null && (request.Lock == null || request.Lock.Action == "pulse"))
                {
                    int prevCount = specs.Count + inventorySpecs.Count;
                    long t0 = budget.Watch.ElapsedMilliseconds;
                    if (!LuaJitRuntimeDiscovery.IsVmAlive(budget, liveVm))
                        vmLayout = LuaJitRuntimeDiscovery.TryLocateVm(source, budget, luaMod);
                    if (vmLayout is { } refreshedVm)
                    {
                        var disc = LuaJitRuntimeDiscovery.Discover(budget, refreshedVm, identity, canEdit);
                        lastDiscoverDurationMs = Math.Max(1, budget.Watch.ElapsedMilliseconds - t0);
                        if (disc.Specs.Count > 0 || (disc.InventorySpecs?.Count ?? 0) > 0 || anyDropped)
                        {
                            specs = [.. disc.Specs];
                            inventorySpecs = disc.InventorySpecs is { Count: > 0 } isList ? [.. isList] : [];
                            targets.Clear();
                            targets.AddRange(disc.Targets);
                            invTargets.Clear();
                            if (disc.InventoryTargets is { Count: > 0 } itList) invTargets.AddRange(itList);
                            RecordZeroValueObservations(disc.Targets);
                            lastSummary = disc.Summary;
                        }
                    }
                    int newCount = specs.Count + inventorySpecs.Count;
                    unchangedSyncCount = (!anyDropped && !anyPromoted && newCount == prevCount)
                        ? Math.Min(unchangedSyncCount + 1, 8)
                        : 0;
                    lastRediscoverMs = nowMs;
                }
            }
        }

        var targetByField = new Dictionary<string, Godot4TrialTarget>(StringComparer.Ordinal);
        foreach (var t in targets)
            targetByField[t.Storage.Field.Name] = t;
        foreach (var t in invTargets)
            targetByField[t.Storage.Field.Name] = t;
        lastTargets = targetByField;

        EngineWriteResult? writeResult = null;
        if (request.Write is { } edit)
        {
            if (!edit.UserInitiated || request.Rediscover || !canEdit
                || !targetByField.TryGetValue(edit.Field, out var target)
                || string.IsNullOrEmpty(edit.StorageBinding)
                || edit.StorageBinding != target.Storage.Field.StorageBinding
                || (!target.Storage.Field.CanTrialWrite && !(edit.PreparingLock && target.Storage.Field.CanLock == true)))
            {
                writeResult = new(false, false, "当前 LuaJIT 字段绑定、守卫或修改授权未通过核对，没有写入。");
            }
            else if (locks.Conflicts(target))
            {
                writeResult = new(false, false, "请先解除重叠锁定，再应用目标值；没有写入。");
            }
            else
            {
                locks.BeginTrial(edit);
                Godot4TrialTarget? ResolveFresh() => ResolveField(source, edit.Field, identity, invIdentity, true);
                var before = ResolveFresh() ?? target;
                writeResult = edit.PreparingLock
                    ? Godot4Trial.PrepareLiveLock(source, ticks, target, edit, ResolveFresh, out before)
                    : Godot4Trial.Apply(source, ticks, target, edit, ResolveFresh);
                var checkedEdit = before == null ? edit : edit with { ExpectedValue = before.Storage.Field.Value };
                locks.RecordTrial(checkedEdit, writeResult, before ?? target);
                observations.Add(new(DateTimeOffset.UtcNow, edit.Identity, edit.Field, edit.Type,
                    checkedEdit.ExpectedValue, edit.NewValue, writeResult));
                if (!edit.PreparingLock)
                    snapback.RecordApplied(edit.Identity, edit.Field, edit.StorageBinding, checkedEdit.ExpectedValue, edit.NewValue, writeResult);

                if (ResolveFresh() is { } updated)
                {
                    int idx = targets.FindIndex(x => x.Storage.Field.Name == edit.Field);
                    if (idx >= 0) targets[idx] = updated;
                    int invIdx = invTargets.FindIndex(x => x.Storage.Field.Name == edit.Field);
                    if (invIdx >= 0) invTargets[invIdx] = updated;
                    targetByField[edit.Field] = updated;
                }
            }
        }

        if (request.Lock is { Action: "enable" or "pulse" } command)
        {
            lockReply = canEdit
                ? locks.Handle(source, ticks, command, fn => ResolveField(source, fn, identity, invIdentity, canEdit))
                : locks.Stop("检测到反作弊组件，写入与锁定不可用。");
        }

        var fields = targets.Select(static t => t.Storage.Field).ToArray();
        var activeLocks = (lockReply ?? locks.Status).Entries?.Where(e => e.Active).Select(e => e.Field)
            .ToHashSet(StringComparer.Ordinal);
        fields = snapback.Annotate(identity, fields, activeLocks);

        var playerList = new List<EnginePlayer>(2);
        if (fields.Length > 0)
            playerList.Add(new(identity, 0, fields, $"{engineLabel} 活体状态", $"{fields.Length} 项活体脚本字段（零注入表/键守卫）"));
        if (invTargets.Count > 0)
        {
            var invFields = snapback.Annotate(invIdentity, invTargets.Select(static t => t.Storage.Field).ToArray(), activeLocks);
            playerList.Add(new(invIdentity, 1, invFields, $"背包道具数量（{engineLabel}）", $"{invFields.Length} 项活体背包道具（表/键守卫）"));
        }

        string summary = !string.IsNullOrEmpty(lastSummary)
            ? lastSummary
            : "已识别 LuaJIT 进程，尚未定位到活跃主状态（可进入关卡后点「识别 / 重新识别」）。";
        return new(request.ProcessId, ticks, summary, engineLabel, Rule, playerList.ToArray(),
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, vmLayout != null,
            WriteResult: writeResult,
            LockStatus: lockReply ?? locks.Status,
            WriteObservations: observations.ToArray(),
            WatchOnly: request.WatchOnly,
            GenericReadOnly: true,
            SingleTrialAvailable: (targets.Any(t => t.Storage.Field.CanTrialWrite) || invTargets.Any(t => t.Storage.Field.CanTrialWrite)) && canEdit,
            ExperimentalLockAvailable: ((targets.Any(t => t.Storage.Field.CanLock == true) || invTargets.Any(t => t.Storage.Field.CanLock == true)) && canEdit) || locks.Status.Active,
            ReadRetryAvailable: targets.Count == 0 && invTargets.Count == 0);
    }

    Godot4TrialTarget? ResolveField(IMemorySource source, string fieldName, string identity, string invIdentity, bool canEdit)
    {
        var spec = specs.FirstOrDefault(s => string.Equals(s.LogicalName, fieldName, StringComparison.Ordinal));
        if (spec != null)
            return LuaJitRuntimeDiscovery.ReadCurrent(new BoundedReader(source, 2 * 1048576, 2), spec, identity, canEdit);
        var invSpec = inventorySpecs.FirstOrDefault(s => string.Equals(s.LogicalName, fieldName, StringComparison.Ordinal));
        if (invSpec != null)
            return LuaJitRuntimeDiscovery.ReadCurrent(new BoundedReader(source, 2 * 1048576, 2), invSpec, invIdentity, canEdit);
        return null;
    }

    public EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long ticks, Exception error)
    {
        var stop = locks.Stop("LuaJIT 读取异常，已解除锁定。");
        return new(request.ProcessId, ticks, $"LuaJIT 读取失败：{error.Message}", "LuaJIT 2.x", Rule, [],
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, false, LockStatus: stop);
    }

    EngineSnapshot Failed(EngineRequest request, BoundedReader budget, long ticks, string engine, string message) =>
        new(request.ProcessId, ticks, message, engine, Rule, [],
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, false, LockStatus: locks.Status);

    void RecordZeroValueObservations(IReadOnlyList<Godot4TrialTarget> targets)
    {
        foreach (var t in targets)
        {
            if (t.Storage.Field.Type != "Bool" && !IsNonZeroNumericText(t.Storage.Field.Value))
                observedZeroAddrs.Add(t.Storage.Address);
        }
    }

    static bool IsNonZeroNumericText(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
        && Math.Abs(v) > 1e-9;

    public void Dispose() => locks.Dispose();
}
