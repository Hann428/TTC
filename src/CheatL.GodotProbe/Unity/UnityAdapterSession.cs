// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;
using static CheatL.GodotProbe.BoundedReader;

namespace CheatL.GodotProbe.Unity;

internal sealed class UnityAdapterSession : IProbeAdapter, IProbeScalarAddressResolver
{
    const string Rule = "Unity 探针（进程内运行时反射优先，外部只读自动回退）";
    readonly List<EngineWriteObservation> observations = [];
    readonly Godot4LockSession locks;
    readonly Dictionary<(string Identity, string Field), long> managedWaitStartedMs = new();
    readonly WriteSnapbackTracker snapback = new();
    ModuleInfo? loadedUnityPlayer;
    UnityTimeScaleDiscovery.Result? timeScaleLocation;
    bool timeScaleDiscoveryAttempted;
    ModuleInfo? loadedMonoModule;
    UnityMonoRuntimeDiscovery.MonoLayout? monoLayout;
    bool monoLayoutAttempted;
    List<UnityMonoRuntimeDiscovery.FieldSpec> monoSpecs = [];
    List<UnityMonoRuntimeDiscovery.FieldSpec> monoDormantSpecs = [];
    List<UnityMonoRuntimeDiscovery.MonoInventoryItemSpec> monoInventorySpecs = [];
    List<UnitySelectionTracker.WatchedSelectionSlot> monoSelectionSlots = [];
    readonly Dictionary<ulong, (ulong TargetPtr, List<UnitySelectionTracker.SelectedFieldSpec> Specs)> monoSelectedCache = new();
    bool everHadMonoInventory;
    List<ulong> monoWatchedNullSlots = [];
    readonly HashSet<ulong> monoNotifiedDeadRoots = [];
    List<(ulong CountAddress, int Count)> monoWatchedContainerCounts = [];
    readonly HashSet<ulong> monoObservedZeroFields = [];
    string monoSummary = "";
    long lastMonoDiscoveryMs;
    long lastMonoAutoRediscoverMs;
    long lastMonoDiscoveryDurationMs;
    int monoUnchangedSweeps;
    ModuleInfo? loadedIl2CppModule;
    UnityIl2CppRuntimeDiscovery.Il2CppLayout? il2cppLayout;
    bool il2cppLayoutAttempted;
    List<UnityIl2CppRuntimeDiscovery.FieldSpec> il2cppSpecs = [];
    List<UnityIl2CppRuntimeDiscovery.FieldSpec> il2cppDormantSpecs = [];
    List<UnityIl2CppRuntimeDiscovery.InventoryItemSpec> il2cppInventorySpecs = [];
    List<UnitySelectionTracker.WatchedSelectionSlot> il2cppSelectionSlots = [];
    readonly Dictionary<ulong, (ulong TargetPtr, List<UnitySelectionTracker.SelectedFieldSpec> Specs)> il2cppSelectedCache = new();
    bool everHadIl2CppInventory;
    List<ulong> il2cppWatchedNullSlots = [];
    readonly HashSet<ulong> il2cppNotifiedDeadRoots = [];
    List<(ulong CountAddress, int Count)> il2cppWatchedInventoryCounts = [];
    readonly HashSet<ulong> il2cppObservedZeroFields = [];
    long lastIl2CppAutoRediscoverMs;
    long lastIl2CppDiscoveryDurationMs;
    int il2cppUnchangedSweeps;
    string il2cppSummary = "";
    ModuleInfo? loadedLua53Module;
    UnityLua53RuntimeDiscovery.Lua53VmLayout? lua53Vm;
    bool lua53LocateAttempted;
    List<UnityLua53RuntimeDiscovery.LuaScalarSpec> lua53Specs = [];
    List<UnityLua53RuntimeDiscovery.LuaScalarSpec> lua53InventorySpecs = [];
    long lastLua53DiscoveryMs;
    string lua53Summary = "";
    bool inProcAttempted;
    List<UnityInProcFieldSpec> inProcSpecs = [];
    UnityInProcRuntimeKind inProcRuntimeKind;
    string inProcSummary = "";
    long lastInProcDiscoveryMs;
    Dictionary<string, Godot4TrialTarget> lastResolvedTargets = new(StringComparer.Ordinal);
    readonly Dictionary<UnityAdditiveCurrencyBridge.PairKey, bool> additiveCurrencyVerdicts = new();
    UnityAdditiveCurrencyBridge.PairKey? activeAdditiveCurrencyKey;
    long? activeAdditiveLockDisplayTotal;
    string staticExecutable = "";
    EngineFieldNameHint[] staticHints = [];
    bool? compatible;
    long lastAntiCheatInspectMs;
    const long AntiCheatPulseRecheckMs = 1_000;
    const long IncrementalDiscoveryCooldownMs = 4_500;

    internal UnityMonoRuntimeDiscovery.MonoLayout? ActiveMonoLayout => monoLayout;
    internal UnityIl2CppRuntimeDiscovery.Il2CppLayout? ActiveIl2CppLayout => il2cppLayout;

    public bool TryResolveScalarAddress(string identity, string fieldName, string? storageBinding, out ulong address, out int valueSize)
    {
        address = 0;
        valueSize = 4;
        if (lastResolvedTargets.TryGetValue(fieldName, out var target)
            && (string.IsNullOrEmpty(storageBinding) || string.Equals(target.Storage.Field.StorageBinding, storageBinding, StringComparison.Ordinal)))
        {
            address = target.Storage.Address;
            valueSize = target.Storage.Bytes.Length;
            return address >= 0x10000UL && valueSize is 1 or 2 or 4 or 8;
        }
        return false;
    }

    public UnityAdapterSession() : this(null) { }

    internal UnityAdapterSession(Func<long>? milliseconds)
    {
        locks = new(milliseconds, (write, result) =>
            observations.Add(new(DateTimeOffset.UtcNow, write.Identity, write.Field, write.Type,
                write.ExpectedValue, write.NewValue, result)));
    }

    internal static bool MatchesSource(IMemorySource source) =>
        source.Modules.Any(m => m.Name.Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase))
        || UnityMonoRuntimeDiscovery.FindMonoModule(source) != null
        || UnityIl2CppRuntimeDiscovery.FindGameAssembly(source) != null;

    internal static bool IsX86UnityProcess(IMemorySource source)
    {
        byte[] pePeek = new byte[0x200];
        if (source.Modules.Count > 0 && source.Read(source.Modules[0].Address, pePeek, pePeek.Length))
        {
            string mainArch = GameMakerDataWinInspector.DetectPeArchitectureFromHeader(pePeek);
            if (mainArch.Equals("x86", StringComparison.OrdinalIgnoreCase)) return true;
            if (mainArch.Equals("x64", StringComparison.OrdinalIgnoreCase)) return false;
        }
        ModuleInfo? unityPlayer = source.Modules.FirstOrDefault(static m =>
            m.Name.Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase));
        if (unityPlayer != null && source.Read(unityPlayer.Address, pePeek, pePeek.Length))
        {
            string playerArch = GameMakerDataWinInspector.DetectPeArchitectureFromHeader(pePeek);
            if (playerArch.Equals("x86", StringComparison.OrdinalIgnoreCase)) return true;
            if (playerArch.Equals("x64", StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (source is NativeMemorySource && !string.IsNullOrWhiteSpace(source.ExecutablePath))
        {
            string diskArch = DotNet.DotNetClrInstallationInspector.DetectPeArchitecture(source.ExecutablePath);
            if (diskArch.Equals("x86", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public EngineSnapshot Handle(IMemorySource source, BoundedReader budget, EngineRequest request)
    {
        observations.Clear();
        long ticks = source.StartTicks;
        string engine = DetectEngineLabel(source);
        EngineLockStatus? lockReply = null;
        if (request.Lock is { Action: "disable" or "remove" } release)
            lockReply = locks.Handle(source, ticks, release, _ => null);

        if (request.Rediscover)
        {
            lockReply = locks.Stop("已重新识别，锁定已解除。");
            loadedUnityPlayer = null;
            timeScaleLocation = null;
            timeScaleDiscoveryAttempted = false;
            loadedMonoModule = null;
            monoLayout = null;
            monoLayoutAttempted = false;
            monoSpecs.Clear();
            monoDormantSpecs.Clear();
            monoInventorySpecs.Clear();
            monoSelectionSlots.Clear();
            monoSelectedCache.Clear();
            everHadMonoInventory = false;
            monoWatchedNullSlots.Clear();
            monoNotifiedDeadRoots.Clear();
            monoWatchedContainerCounts.Clear();
            monoObservedZeroFields.Clear();
            monoSummary = "";
            lastMonoAutoRediscoverMs = 0;
            lastMonoDiscoveryDurationMs = 0;
            monoUnchangedSweeps = 0;
            loadedIl2CppModule = null;
            il2cppLayout = null;
            il2cppLayoutAttempted = false;
            il2cppSpecs.Clear();
            il2cppDormantSpecs.Clear();
            il2cppInventorySpecs.Clear();
            il2cppSelectionSlots.Clear();
            il2cppSelectedCache.Clear();
            everHadIl2CppInventory = false;
            il2cppWatchedNullSlots.Clear();
            il2cppNotifiedDeadRoots.Clear();
            il2cppWatchedInventoryCounts.Clear();
            il2cppObservedZeroFields.Clear();
            lastIl2CppAutoRediscoverMs = 0;
            lastIl2CppDiscoveryDurationMs = 0;
            il2cppUnchangedSweeps = 0;
            il2cppSummary = "";
            loadedLua53Module = null;
            lua53Vm = null;
            lua53LocateAttempted = false;
            lua53Specs.Clear();
            lua53InventorySpecs.Clear();
            lastLua53DiscoveryMs = 0;
            lua53Summary = "";
            inProcAttempted = false;
            inProcSpecs.Clear();
            inProcRuntimeKind = UnityInProcRuntimeKind.None;
            inProcSummary = "";
            lastResolvedTargets.Clear();
            snapback.Clear();
        }
        if (request.WatchOnly)
            lockReply = locks.Stop("仅观察，锁定已解除。");
        if (request.Write != null && request.Lock != null)
            return FailedSnapshot(request, budget, ticks, engine, "一次只能执行一种修改操作。", complete: false);

        var playerCandidates = source.Modules
            .Where(m => m.Name.Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToArray();
        ModuleInfo? unityPlayer = playerCandidates is [var singlePlayer] && Pointer(singlePlayer.Address)
            ? singlePlayer
            : null;
        ModuleInfo? monoModule = UnityMonoRuntimeDiscovery.FindMonoModule(source);
        ModuleInfo? il2cppModule = monoModule == null ? UnityIl2CppRuntimeDiscovery.FindGameAssembly(source) : null;
        ModuleInfo? lua53Module = UnityLua53RuntimeDiscovery.FindLua53Module(source);

        if (unityPlayer == null && monoModule == null && il2cppModule == null)
        {
            return FailedSnapshot(request, budget, ticks, engine, "UnityPlayer.dll、Mono 或 IL2CPP 运行时模块身份未能核对。", complete: false);
        }

        if (IsX86UnityProcess(source))
        {
            return FailedSnapshot(request, budget, ticks, engine + " (x86)",
                "检测到 32 位 (x86) Unity 进程：当前 64 位 (x64) 实时反射探针仅支持 64 位 Unity 游戏；请改用第 2 页类 CE 扫描或第 3 页存档修改。",
                complete: true);
        }

        if (loadedUnityPlayer != unityPlayer)
        {
            if (locks.Status.Entries?.Count > 0)
                lockReply = locks.Stop("UnityPlayer 模块或进程会话变化，已解除锁定。");
            loadedUnityPlayer = unityPlayer;
            timeScaleLocation = null;
            timeScaleDiscoveryAttempted = false;
            snapback.Clear();
        }
        if (loadedMonoModule != monoModule)
        {
            if (locks.Status.Entries?.Count > 0)
                lockReply = locks.Stop("Mono 运行时模块或进程会话变化，已解除锁定。");
            loadedMonoModule = monoModule;
            monoLayout = null;
            monoLayoutAttempted = false;
            monoSpecs.Clear();
            monoDormantSpecs.Clear();
            monoInventorySpecs.Clear();
            monoSelectionSlots.Clear();
            monoSelectedCache.Clear();
            everHadMonoInventory = false;
            monoWatchedNullSlots.Clear();
            monoNotifiedDeadRoots.Clear();
            monoWatchedContainerCounts.Clear();
            monoObservedZeroFields.Clear();
            monoSummary = "";
            lastMonoAutoRediscoverMs = 0;
            lastMonoDiscoveryDurationMs = 0;
            monoUnchangedSweeps = 0;
            inProcAttempted = false;
            inProcSpecs.Clear();
            inProcRuntimeKind = UnityInProcRuntimeKind.None;
            inProcSummary = "";
            additiveCurrencyVerdicts.Clear();
            activeAdditiveCurrencyKey = null;
            activeAdditiveLockDisplayTotal = null;
            snapback.Clear();
        }
        if (loadedIl2CppModule != il2cppModule)
        {
            if (locks.Status.Entries?.Count > 0)
                lockReply = locks.Stop("IL2CPP 运行时模块或进程会话变化，已解除锁定。");
            loadedIl2CppModule = il2cppModule;
            il2cppLayout = null;
            il2cppLayoutAttempted = false;
            il2cppSpecs.Clear();
            il2cppDormantSpecs.Clear();
            il2cppInventorySpecs.Clear();
            il2cppSelectionSlots.Clear();
            il2cppSelectedCache.Clear();
            everHadIl2CppInventory = false;
            il2cppWatchedNullSlots.Clear();
            il2cppNotifiedDeadRoots.Clear();
            il2cppWatchedInventoryCounts.Clear();
            il2cppObservedZeroFields.Clear();
            lastIl2CppAutoRediscoverMs = 0;
            lastIl2CppDiscoveryDurationMs = 0;
            il2cppUnchangedSweeps = 0;
            il2cppSummary = "";
            inProcAttempted = false;
            inProcSpecs.Clear();
            inProcRuntimeKind = UnityInProcRuntimeKind.None;
            inProcSummary = "";
            additiveCurrencyVerdicts.Clear();
            activeAdditiveCurrencyKey = null;
            activeAdditiveLockDisplayTotal = null;
            snapback.Clear();
        }
        if (loadedLua53Module != lua53Module)
        {
            if (locks.Status.Entries?.Count > 0)
                lockReply = locks.Stop("Lua 5.3 运行时模块或进程会话变化，已解除锁定。");
            loadedLua53Module = lua53Module;
            lua53Vm = null;
            lua53LocateAttempted = false;
            lua53Specs.Clear();
            lua53InventorySpecs.Clear();
            lastLua53DiscoveryMs = 0;
            lua53Summary = "";
            snapback.Clear();
        }
        LoadStaticHintsOnce(source.ExecutablePath);

        long acNowMs = locks.ClockNow();
        if (AntiCheatPreflight.HasLoadedModule(source.Modules))
        {
            compatible = false;
            lastAntiCheatInspectMs = acNowMs;
        }
        else if (compatible == null || request.Rediscover || request.Write != null
            || (request.Lock is { Action: "enable" or "pulse" } && (!request.LockPulseOnly || acNowMs - lastAntiCheatInspectMs >= AntiCheatPulseRecheckMs)))
        {
            compatible = source is not NativeMemorySource
                || AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules).Level == AntiCheatEvidenceLevel.NotObserved;
            lastAntiCheatInspectMs = acNowMs;
        }
        bool canEdit = compatible == true && !request.WatchOnly;

        if (unityPlayer != null && !timeScaleDiscoveryAttempted)
        {
            timeScaleDiscoveryAttempted = true;
            try
            {
                timeScaleLocation = budget.ReadWithin(16 * 1048576, 4.0, () => UnityTimeScaleDiscovery.Discover(budget, unityPlayer));
            }
            catch (TimeoutException)
            {
                timeScaleLocation = null;
            }
        }

        string identity = $"{ticks}:unity:global";
        long nowMs = locks.ClockNow();

        EngineWriteResult? TryPulseObscuredWrite(Godot4TrialTarget current, EngineWriteRequest req, Func<Godot4TrialTarget?> resolveFresh)
        {
            foreach (var ilOb in il2cppSpecs)
            {
                if (ilOb.Obscured is { } b1 && UnityIl2CppRuntimeDiscovery.LogicalFieldName(ilOb) == req.Field)
                    return UnityObscuredCodec.ExecuteObscuredWrite(source, b1, current, req, resolveFresh);
            }
            foreach (var moOb in monoSpecs)
            {
                if (moOb.Obscured is { } b2 && UnityMonoRuntimeDiscovery.LogicalFieldName(moOb) == req.Field)
                    return UnityObscuredCodec.ExecuteObscuredWrite(source, b2, current, req, resolveFresh);
            }
            return null;
        }

        bool targetedHint = !string.IsNullOrWhiteSpace(request.TargetValueHint);

        // Fast path for high-frequency LockPulseOnly ticks: skip scanning all 99+ unrelated fields every 12ms,
        // while still allowing FollowLock to seamlessly migrate Mono locks across scene/level reloads.
        if (request.LockPulseOnly && request.Lock is { Action: "pulse" } fastPulse
            && request.Write == null && !request.Rediscover && !request.WatchOnly && !targetedHint
            && (timeScaleLocation != null || inProcSpecs.Count > 0 || monoSpecs.Count > 0 || il2cppSpecs.Count > 0 || lua53Specs.Count > 0 || lua53InventorySpecs.Count > 0))
        {
            var fastLockReply = canEdit
                ? locks.HandlePinned(source, ticks, fastPulse,
                    pin => (pin.Identity == identity || pin.Identity == $"{identity}:inventory")
                        ? ResolveCachedTargetByName(pin.Storage.Field.Name, source, unityPlayer, monoModule, il2cppModule, identity, canEdit, pin.Storage.Address)
                        : null,
                    (pin, allowRefresh) => FollowManagedLock(pin, allowRefresh, source, unityPlayer, monoModule, il2cppModule, identity, canEdit),
                    customPulseWrite: TryPulseObscuredWrite)
                : locks.Stop("检测到反作弊组件，写入与锁定不可用。");
            if (canEdit)
            {
                SyncActiveLuaCompanions(source, fastLockReply);
                SyncActiveMonoCompanions(source, fastLockReply, 0);
            }
            string fastEngine = inProcRuntimeKind == UnityInProcRuntimeKind.Mono || monoSpecs.Count > 0 ? "Unity Mono"
                : inProcRuntimeKind == UnityInProcRuntimeKind.Il2Cpp || il2cppSpecs.Count > 0 ? "Unity IL2CPP" : engine;
            return new(request.ProcessId, ticks, "Unity 锁定脉冲", fastEngine, Rule, [],
                budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, true,
                LockStatus: fastLockReply,
                WriteObservations: observations.ToArray(),
                WatchOnly: request.WatchOnly,
                GenericReadOnly: true,
                SingleTrialAvailable: canEdit,
                ExperimentalLockAvailable: canEdit || fastLockReply.Active,
                LockRecoveryAvailable: fastLockReply.Active,
                LockPulseOnly: true);
        }

        Godot4TrialTarget? timeTarget = unityPlayer != null && timeScaleLocation is { } resolved
            ? UnityTimeScaleDiscovery.ReadCurrent(budget, unityPlayer, resolved, identity, canEdit)
            : null;

        if (monoModule != null && !monoLayoutAttempted)
        {
            monoLayoutAttempted = true;
            monoLayout = UnityMonoRuntimeDiscovery.TryDecodeLayout(budget, monoModule);
        }

        var monoTargets = new List<Godot4TrialTarget>();
        var monoInvTargets = new List<Godot4TrialTarget>();
        if (monoModule != null && monoLayout is { } layout)
        {
            if ((monoSpecs.Count == 0 && monoInventorySpecs.Count == 0) || request.Rediscover || targetedHint)
            {
                long t0 = budget.Watch.ElapsedMilliseconds;
                var monoResult = UnityMonoRuntimeDiscovery.Discover(budget, layout, identity, canEdit, targetValueHint: request.TargetValueHint);
                lastMonoDiscoveryDurationMs = Math.Max(1, budget.Watch.ElapsedMilliseconds - t0);
                monoSpecs = [.. monoResult.Specs];
                monoDormantSpecs = monoResult.DormantZeroSpecs is { Count: > 0 } ds ? [.. ds] : [];
                monoInventorySpecs = monoResult.InventorySpecs is { Count: > 0 } mInv ? [.. mInv] : [];
                monoSelectionSlots = monoResult.SelectionSlots is { Count: > 0 } mSel ? [.. mSel] : [];
                monoSelectedCache.Clear();
                if (monoInventorySpecs.Count > 0) everHadMonoInventory = true;
                monoWatchedNullSlots = monoResult.WatchedNullSingletonSlots is { Count: > 0 } wn ? [.. wn] : [];
                monoWatchedContainerCounts = monoResult.WatchedContainerCounts is { Count: > 0 } wc ? [.. wc] : [];
                monoTargets.AddRange(monoResult.Targets);
                if (monoResult.InventoryTargets is { Count: > 0 } mInvT) monoInvTargets.AddRange(mInvT);
                RecordObservedZeroFields(monoObservedZeroFields, monoResult.Targets);
                monoSummary = monoResult.Summary;
                lastMonoDiscoveryMs = nowMs;
                monoUnchangedSweeps = 0;
            }
            else
            {
                int expectedHeap = 0;
                int aliveHeap = 0;
                int expectedSingletons = 0;
                int aliveSingletons = 0;
                bool anyLivePromoted = false;
                var monoRootStats = new Dictionary<ulong, (int Total, int Alive, int MaxRank)>();
                for (int i = 0; i < monoSpecs.Count; i++)
                {
                    var spec = monoSpecs[i];
                    bool isSingleton = !spec.IsHeapInstance && spec.StaticSlotAddress != 0;
                    ulong rootSlot = spec.ParentStaticSlotAddress != 0 ? spec.ParentStaticSlotAddress : spec.StaticSlotAddress;
                    if (spec.IsHeapInstance) expectedHeap++;
                    else if (isSingleton)
                    {
                        expectedSingletons++;
                        var st = monoRootStats.GetValueOrDefault(rootSlot);
                        monoRootStats[rootSlot] = (st.Total + 1, st.Alive, Math.Max(st.MaxRank, spec.EvidenceRank));
                    }
                    if (UnityMonoRuntimeDiscovery.ReadCurrent(budget, layout, monoModule, spec, identity, canEdit) is { } mt)
                    {
                        if (spec.TargetType != "Bool")
                        {
                            bool isNonZero = IsNonZeroNumericValue(mt.Storage.Field.Value);
                            if (isNonZero && monoObservedZeroFields.Remove(mt.Storage.Address))
                            {
                                if (spec.EvidenceRank < 115)
                                {
                                    var promoted = spec with { EvidenceRank = 115 };
                                    monoSpecs[i] = promoted;
                                    mt = UnityMonoRuntimeDiscovery.ReadCurrent(budget, layout, monoModule, promoted, identity, canEdit) ?? mt;
                                    anyLivePromoted = true;
                                }
                            }
                            else if (!isNonZero)
                            {
                                monoObservedZeroFields.Add(mt.Storage.Address);
                            }
                        }
                        monoTargets.Add(mt);
                        if (spec.IsHeapInstance) aliveHeap++;
                        else if (isSingleton)
                        {
                            aliveSingletons++;
                            var st = monoRootStats[rootSlot];
                            monoRootStats[rootSlot] = (st.Total, st.Alive + 1, st.MaxRank);
                            monoNotifiedDeadRoots.Remove(rootSlot);
                        }
                    }
                }
                foreach (var (rootSlot, st) in monoRootStats)
                {
                    if (st.Alive == 0 && rootSlot != 0
                        && budget.Raw(rootSlot, 8) is { } rawRoot
                        && System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(rawRoot) == 0UL)
                    {
                        monoNotifiedDeadRoots.Add(rootSlot);
                        if (monoWatchedNullSlots.Count < 128 && !monoWatchedNullSlots.Contains(rootSlot))
                            monoWatchedNullSlots.Add(rootSlot);
                    }
                }

                // O(1) wake-up of dormant zero-value named/resource specs on 0 -> >0 transition (no full re-scan!)
                if (monoDormantSpecs.Count > 0)
                {
                    for (int i = monoDormantSpecs.Count - 1; i >= 0; i--)
                    {
                        var dSpec = monoDormantSpecs[i];
                        if (UnityMonoRuntimeDiscovery.ReadCurrent(budget, layout, monoModule, dSpec, identity, canEdit) is { } dt
                            && IsNonZeroNumericValue(dt.Storage.Field.Value))
                        {
                            monoDormantSpecs.RemoveAt(i);
                            var promoted = dSpec with { EvidenceRank = Math.Max(dSpec.EvidenceRank, 115) };
                            monoSpecs.Add(promoted);
                            dt = UnityMonoRuntimeDiscovery.ReadCurrent(budget, layout, monoModule, promoted, identity, canEdit) ?? dt;
                            monoTargets.Add(dt);
                            anyLivePromoted = true;
                        }
                    }
                }

                string monoInvId = $"{identity}:inventory";
                foreach (var invSpec in monoInventorySpecs)
                {
                    if (UnityMonoRuntimeDiscovery.ReadCurrentInventory(budget, invSpec, monoInvId, canEdit) is { } mit)
                        monoInvTargets.Add(mit);
                }

                bool autoCooldownReady = lastMonoAutoRediscoverMs == 0 || (nowMs - lastMonoAutoRediscoverMs) >= 2000;
                bool monoInventoryLost = (monoInventorySpecs.Count > 0
                        && (monoInvTargets.Count == 0 || monoInvTargets.Count < monoInventorySpecs.Count))
                    || ((everHadMonoInventory || request.ReadInventory) && monoInvTargets.Count == 0);
                bool heapObjectDestroyed = expectedHeap > 0 && aliveHeap < expectedHeap && autoCooldownReady;
                bool singletonDropped = (expectedSingletons > 0 && aliveSingletons < expectedSingletons && autoCooldownReady)
                    || (monoInventoryLost && autoCooldownReady);
                bool waitingForSceneObjects = monoTargets.Count == 0 && (nowMs - lastMonoDiscoveryMs) >= 3000;

                bool monoContainerCountChanged = false;
                if (autoCooldownReady && monoWatchedContainerCounts.Count > 0)
                {
                    foreach (var (countAddr, oldCount) in monoWatchedContainerCounts)
                    {
                        if (budget.Raw(countAddr, 4) is { } rawCnt
                            && System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(rawCnt) != oldCount)
                        {
                            monoContainerCountChanged = true;
                            break;
                        }
                    }
                }

                bool monoNewSingletonActivated = false;
                if (!singletonDropped && !monoContainerCountChanged && autoCooldownReady && monoWatchedNullSlots.Count > 0)
                {
                    foreach (ulong slotAddr in monoWatchedNullSlots)
                    {
                        if (budget.Raw(slotAddr, 8) is { } rawSlot
                            && BoundedReader.Pointer(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(rawSlot)))
                        {
                            monoNewSingletonActivated = true;
                            break;
                        }
                    }
                }

                bool eventTriggered = (monoTargets.Count == 0 && autoCooldownReady)
                    || heapObjectDestroyed || singletonDropped || waitingForSceneObjects
                    || monoContainerCountChanged || monoNewSingletonActivated;
                long adaptiveMonoCooldownMs = ComputeAdaptiveIncrementalCooldownMs(lastMonoDiscoveryDurationMs, monoUnchangedSweeps);
                bool guidedMono = request.GuidedHints != null && !request.WatchOnly;
                bool incrementalMono = (guidedMono || (request.IncrementalDiscovery && !request.WatchOnly
                    && (nowMs - lastMonoDiscoveryMs) >= adaptiveMonoCooldownMs
                    && (nowMs - lastMonoAutoRediscoverMs) >= adaptiveMonoCooldownMs));
                bool lockAllowsMonoRefresh = request.Lock == null || request.Lock.Action == "pulse";

                if ((eventTriggered || incrementalMono) && request.Write == null && lockAllowsMonoRefresh)
                {
                    int prevCount = monoSpecs.Count;
                    long t0 = budget.Watch.ElapsedMilliseconds;
                    var refreshed = UnityMonoRuntimeDiscovery.Discover(budget, layout, identity, canEdit);
                    lastMonoDiscoveryDurationMs = Math.Max(1, budget.Watch.ElapsedMilliseconds - t0);
                    if (refreshed.Specs.Count > 0 || (refreshed.InventorySpecs?.Count ?? 0) > 0 || !incrementalMono)
                    {
                        monoSpecs = [.. refreshed.Specs];
                        monoDormantSpecs = refreshed.DormantZeroSpecs is { Count: > 0 } ds ? [.. ds] : [];
                        monoInventorySpecs = refreshed.InventorySpecs is { Count: > 0 } mInv ? [.. mInv] : [];
                        monoSelectionSlots = refreshed.SelectionSlots is { Count: > 0 } mSel ? [.. mSel] : [];
                        monoSelectedCache.Clear();
                        if (monoInventorySpecs.Count > 0) everHadMonoInventory = true;
                        monoWatchedNullSlots = refreshed.WatchedNullSingletonSlots is { Count: > 0 } wn ? [.. wn] : [];
                        foreach (ulong deadRoot in monoNotifiedDeadRoots)
                        {
                            if (monoWatchedNullSlots.Count < 128 && !monoWatchedNullSlots.Contains(deadRoot)
                                && budget.Raw(deadRoot, 8) is { } rawDead
                                && System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(rawDead) == 0UL)
                                monoWatchedNullSlots.Add(deadRoot);
                        }
                        monoWatchedContainerCounts = refreshed.WatchedContainerCounts is { Count: > 0 } wc ? [.. wc] : [];
                        monoTargets.Clear();
                        monoTargets.AddRange(refreshed.Targets);
                        monoInvTargets.Clear();
                        if (refreshed.InventoryTargets is { Count: > 0 } mInvT) monoInvTargets.AddRange(mInvT);
                        RecordObservedZeroFields(monoObservedZeroFields, refreshed.Targets);
                        monoSummary = (heapObjectDestroyed || singletonDropped || monoNewSingletonActivated) && refreshed.Targets.Count > 0
                            ? "检测到新局或场景切换，已自动重新识别 · " + refreshed.Summary
                            : refreshed.Summary;
                    }
                    monoUnchangedSweeps = (!eventTriggered && !anyLivePromoted && monoSpecs.Count == prevCount)
                        ? Math.Min(monoUnchangedSweeps + 1, 6)
                        : 0;
                    lastMonoDiscoveryMs = nowMs;
                    lastMonoAutoRediscoverMs = nowMs;
                }
                else if (anyLivePromoted)
                {
                    monoUnchangedSweeps = 0;
                }
            }
            if (monoSelectionSlots.Count > 0)
            {
                var liveSelectedMono = UnitySelectionTracker.PollMonoSelectionSlots(
                    budget, layout, monoSelectionSlots, monoSelectedCache, identity, canEdit);
                if (liveSelectedMono.Count > 0) monoTargets.AddRange(liveSelectedMono);
            }
        }

        if (il2cppModule != null && !il2cppLayoutAttempted)
        {
            il2cppLayoutAttempted = true;
            il2cppLayout = UnityIl2CppRuntimeDiscovery.TryDecodeLayout(budget, il2cppModule, out string failMsg);
            if (il2cppLayout == null)
                il2cppSummary = failMsg;
        }

        var il2cppTargets = new List<Godot4TrialTarget>();
        var il2cppInvTargets = new List<Godot4TrialTarget>();
        if (il2cppModule != null && il2cppLayout is { } ilLayout)
        {
            if ((il2cppSpecs.Count == 0 && il2cppInventorySpecs.Count == 0) || request.Rediscover || targetedHint)
            {
                long t0 = budget.Watch.ElapsedMilliseconds;
                var ilResult = UnityIl2CppRuntimeDiscovery.Discover(budget, ilLayout, identity, canEdit, targetValueHint: request.TargetValueHint);
                lastIl2CppDiscoveryDurationMs = Math.Max(1, budget.Watch.ElapsedMilliseconds - t0);
                il2cppSpecs = [.. ilResult.Specs];
                il2cppDormantSpecs = ilResult.DormantZeroSpecs is { Count: > 0 } ds ? [.. ds] : [];
                il2cppInventorySpecs = ilResult.InventorySpecs is { Count: > 0 } invS ? [.. invS] : [];
                il2cppSelectionSlots = ilResult.SelectionSlots is { Count: > 0 } iSel ? [.. iSel] : [];
                il2cppSelectedCache.Clear();
                if (il2cppInventorySpecs.Count > 0) everHadIl2CppInventory = true;
                il2cppWatchedNullSlots = ilResult.WatchedNullSingletonSlots is { Count: > 0 } w ? [.. w] : [];
                il2cppWatchedInventoryCounts = ilResult.WatchedInventoryCounts is { Count: > 0 } wc ? [.. wc] : [];
                il2cppTargets.AddRange(ilResult.Targets);
                RecordObservedZeroFields(il2cppObservedZeroFields, ilResult.Targets);
                if (ilResult.InventoryTargets is { Count: > 0 } invT) il2cppInvTargets.AddRange(invT);
                il2cppSummary = ilResult.Summary;
                lastIl2CppAutoRediscoverMs = nowMs;
                il2cppUnchangedSweeps = 0;
            }
            else
            {
                int expectedSingletons = 0;
                int aliveSingletons = 0;
                int expectedCoreSpecs = 0;
                int droppedCoreSpecs = 0;
                bool anyIl2CppPromoted = false;
                var ilRootStats = new Dictionary<ulong, (int Total, int Alive, int MaxRank, ulong OldObj)>();
                for (int i = 0; i < il2cppSpecs.Count; i++)
                {
                    var spec = il2cppSpecs[i];
                    bool isSingleton = spec.StaticSlotAddress != 0;
                    ulong rootSlot = spec.ParentStaticSlotAddress != 0 ? spec.ParentStaticSlotAddress : spec.StaticSlotAddress;
                    ulong rootOldObj = spec.ParentStaticSlotAddress != 0 ? spec.ParentObjectAddress : spec.ObjectAddress;
                    if (isSingleton)
                    {
                        expectedSingletons++;
                        var st = ilRootStats.GetValueOrDefault(rootSlot);
                        ilRootStats[rootSlot] = (st.Total + 1, st.Alive, Math.Max(st.MaxRank, spec.EvidenceRank), st.OldObj != 0 ? st.OldObj : rootOldObj);
                    }
                    bool isCoreSpec = spec.EvidenceRank >= 80;
                    if (isCoreSpec) expectedCoreSpecs++;
                    var it = UnityIl2CppRuntimeDiscovery.ReadCurrent(budget, ilLayout, il2cppModule, spec, identity, canEdit);
                    if (it == null && isSingleton)
                    {
                        it = TryRebindIl2CppSingletonSpec(i, source, il2cppModule, ilLayout, identity, canEdit);
                        if (it != null) spec = il2cppSpecs[i];
                    }
                    if (it != null)
                    {
                        if (spec.TargetType != "Bool")
                        {
                            bool isNonZero = IsNonZeroNumericValue(it.Storage.Field.Value);
                            if (isNonZero && il2cppObservedZeroFields.Remove(it.Storage.Address))
                            {
                                if (spec.EvidenceRank < 115)
                                {
                                    var promoted = spec with { EvidenceRank = 115 };
                                    il2cppSpecs[i] = promoted;
                                    it = UnityIl2CppRuntimeDiscovery.ReadCurrent(budget, ilLayout, il2cppModule, promoted, identity, canEdit) ?? it;
                                    anyIl2CppPromoted = true;
                                }
                            }
                            else if (!isNonZero)
                            {
                                il2cppObservedZeroFields.Add(it.Storage.Address);
                            }
                        }
                        il2cppTargets.Add(it);
                        if (isSingleton)
                        {
                            aliveSingletons++;
                            var st = ilRootStats[rootSlot];
                            ilRootStats[rootSlot] = (st.Total, st.Alive + 1, st.MaxRank, st.OldObj);
                            il2cppNotifiedDeadRoots.Remove(rootSlot);
                        }
                    }
                    else if (isCoreSpec)
                    {
                        droppedCoreSpecs++;
                    }
                }
                if (il2cppDormantSpecs.Count > 0)
                {
                    for (int i = il2cppDormantSpecs.Count - 1; i >= 0; i--)
                    {
                        var dSpec = il2cppDormantSpecs[i];
                        if (UnityIl2CppRuntimeDiscovery.ReadCurrent(budget, ilLayout, il2cppModule, dSpec, identity, canEdit) is { } dt
                            && IsNonZeroNumericValue(dt.Storage.Field.Value))
                        {
                            il2cppDormantSpecs.RemoveAt(i);
                            var promoted = dSpec with { EvidenceRank = Math.Max(dSpec.EvidenceRank, 115) };
                            il2cppSpecs.Add(promoted);
                            dt = UnityIl2CppRuntimeDiscovery.ReadCurrent(budget, ilLayout, il2cppModule, promoted, identity, canEdit) ?? dt;
                            il2cppTargets.Add(dt);
                            anyIl2CppPromoted = true;
                        }
                    }
                }
                string ilInvId = $"{identity}:inventory";
                foreach (var invSpec in il2cppInventorySpecs)
                {
                    if (UnityIl2CppRuntimeDiscovery.ReadCurrentInventory(budget, ilLayout, invSpec, ilInvId, canEdit) is { } iit)
                        il2cppInvTargets.Add(iit);
                }
                bool autoCooldownReady = lastIl2CppAutoRediscoverMs == 0 || (nowMs - lastIl2CppAutoRediscoverMs) >= 3000;
                bool inventoryCountChanged = false;
                if (autoCooldownReady && il2cppWatchedInventoryCounts.Count > 0)
                {
                    foreach (var (countAddr, oldCount) in il2cppWatchedInventoryCounts)
                    {
                        if (budget.Raw(countAddr, 4) is { } rawCnt
                            && System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(rawCnt) != oldCount)
                        {
                            inventoryCountChanged = true;
                            break;
                        }
                    }
                }
                bool inventoryLost = (il2cppInventorySpecs.Count > 0
                        && (il2cppInvTargets.Count == 0 || il2cppInvTargets.Count < il2cppInventorySpecs.Count))
                    || ((everHadIl2CppInventory || request.ReadInventory) && il2cppInvTargets.Count == 0)
                    || inventoryCountChanged;
                // Detect new-run / scene transitions even when hundreds of app-level singletons stay alive:
                // 1) A high-priority gameplay singleton root lost all live fields (menu transition or object destruction).
                // 2) A dead gameplay singleton root already points to a BRAND-NEW live object (direct new-run swap).
                // 3) >=20% of high-rank gameplay fields dropped simultaneously.
                var newlyDeadCoreRoots = new List<ulong>();
                bool newRunRootReplaced = false;
                foreach (var (rootSlot, st) in ilRootStats)
                {
                    if (st.Alive > 0 || rootSlot == 0) continue;
                    bool isGameplayRoot = st.MaxRank >= 85 && (st.Total >= 2 || st.MaxRank >= 95);
                    if (budget.Raw(rootSlot, 8) is { } rawRoot)
                    {
                        ulong livePtr = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(rawRoot);
                        if (livePtr == 0UL)
                        {
                            if (il2cppWatchedNullSlots.Count < 128 && !il2cppWatchedNullSlots.Contains(rootSlot))
                                il2cppWatchedNullSlots.Add(rootSlot);
                        }
                        else if (BoundedReader.Pointer(livePtr) && st.OldObj != 0 && livePtr != st.OldObj && isGameplayRoot)
                        {
                            newRunRootReplaced = true;
                        }
                    }
                    if (isGameplayRoot && !il2cppNotifiedDeadRoots.Contains(rootSlot))
                        newlyDeadCoreRoots.Add(rootSlot);
                }
                bool coreDropTrigger = expectedCoreSpecs >= 6 && droppedCoreSpecs >= 4 && droppedCoreSpecs * 5 >= expectedCoreSpecs;
                bool majorSingletonDrop = expectedSingletons > 0
                    && (aliveSingletons == 0
                        || (expectedSingletons <= 4 && aliveSingletons < expectedSingletons)
                        || aliveSingletons * 2 < expectedSingletons);
                bool runTransitionDetected = autoCooldownReady && (newlyDeadCoreRoots.Count > 0 || newRunRootReplaced || coreDropTrigger);
                bool singletonDropped = (majorSingletonDrop && autoCooldownReady)
                    || runTransitionDetected
                    || (inventoryLost && autoCooldownReady);
                bool newSingletonActivated = false;
                if (!singletonDropped && autoCooldownReady && il2cppWatchedNullSlots.Count > 0)
                {
                    foreach (ulong slotAddr in il2cppWatchedNullSlots)
                    {
                        if (budget.Raw(slotAddr, 8) is { } rawSlot
                            && BoundedReader.Pointer(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(rawSlot)))
                        {
                            newSingletonActivated = true;
                            break;
                        }
                    }
                }
                bool eventTriggered = (il2cppTargets.Count == 0 && il2cppInvTargets.Count == 0 && autoCooldownReady)
                    || singletonDropped || newSingletonActivated;
                long adaptiveIl2CppCooldownMs = ComputeAdaptiveIncrementalCooldownMs(lastIl2CppDiscoveryDurationMs, il2cppUnchangedSweeps);
                bool guidedIl2Cpp = request.GuidedHints != null && !request.WatchOnly;
                bool incrementalIl2Cpp = (guidedIl2Cpp || (request.IncrementalDiscovery && !request.WatchOnly
                    && (nowMs - lastIl2CppAutoRediscoverMs) >= adaptiveIl2CppCooldownMs));
                bool lockAllowsRefresh = request.Lock == null || request.Lock.Action == "pulse";
                if ((eventTriggered || incrementalIl2Cpp) && request.Write == null && lockAllowsRefresh)
                {
                    foreach (ulong deadRoot in newlyDeadCoreRoots)
                        il2cppNotifiedDeadRoots.Add(deadRoot);
                    int prevCount = il2cppSpecs.Count + il2cppInventorySpecs.Count;
                    long t0 = budget.Watch.ElapsedMilliseconds;
                    var refreshed = UnityIl2CppRuntimeDiscovery.Discover(budget, ilLayout, identity, canEdit);
                    lastIl2CppDiscoveryDurationMs = Math.Max(1, budget.Watch.ElapsedMilliseconds - t0);
                    if (refreshed.Specs.Count > 0 || (refreshed.InventorySpecs?.Count ?? 0) > 0 || !incrementalIl2Cpp)
                    {
                        il2cppSpecs = [.. refreshed.Specs];
                        il2cppDormantSpecs = refreshed.DormantZeroSpecs is { Count: > 0 } ds ? [.. ds] : [];
                        il2cppInventorySpecs = refreshed.InventorySpecs is { Count: > 0 } invS ? [.. invS] : [];
                        il2cppSelectionSlots = refreshed.SelectionSlots is { Count: > 0 } iSel ? [.. iSel] : [];
                        il2cppSelectedCache.Clear();
                        if (il2cppInventorySpecs.Count > 0) everHadIl2CppInventory = true;
                        il2cppWatchedNullSlots = refreshed.WatchedNullSingletonSlots is { Count: > 0 } w ? [.. w] : [];
                        // Retain still-null run-scoped singleton slots so re-entering a new run from menu auto-triggers immediately.
                        foreach (ulong deadRoot in il2cppNotifiedDeadRoots)
                        {
                            if (il2cppWatchedNullSlots.Count < 128 && !il2cppWatchedNullSlots.Contains(deadRoot)
                                && budget.Raw(deadRoot, 8) is { } rawDead
                                && System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(rawDead) == 0UL)
                                il2cppWatchedNullSlots.Add(deadRoot);
                        }
                        il2cppWatchedInventoryCounts = refreshed.WatchedInventoryCounts is { Count: > 0 } wc ? [.. wc] : [];
                        il2cppTargets.Clear();
                        il2cppTargets.AddRange(refreshed.Targets);
                        RecordObservedZeroFields(il2cppObservedZeroFields, refreshed.Targets);
                        il2cppInvTargets.Clear();
                        if (refreshed.InventoryTargets is { Count: > 0 } invT) il2cppInvTargets.AddRange(invT);
                        il2cppSummary = (runTransitionDetected || newSingletonActivated) && refreshed.Targets.Count > 0
                            ? "检测到新局或场景切换，已自动重新识别 · " + refreshed.Summary
                            : refreshed.Summary;
                    }
                    int newCount = il2cppSpecs.Count + il2cppInventorySpecs.Count;
                    il2cppUnchangedSweeps = (!eventTriggered && !anyIl2CppPromoted && newCount == prevCount)
                        ? Math.Min(il2cppUnchangedSweeps + 1, 6)
                        : 0;
                    lastIl2CppAutoRediscoverMs = nowMs;
                }
                else if (anyIl2CppPromoted)
                {
                    il2cppUnchangedSweeps = 0;
                }
            }
            if (il2cppSelectionSlots.Count > 0)
            {
                var liveSelectedIl = UnitySelectionTracker.PollIl2CppSelectionSlots(
                    budget, ilLayout, il2cppSelectionSlots, il2cppSelectedCache, identity, canEdit);
                if (liveSelectedIl.Count > 0) il2cppTargets.AddRange(liveSelectedIl);
            }
        }

        // Embedded Lua 5.3 runtime discovery (xLua / toLua / sLua / lua53) when present alongside Unity IL2CPP/Mono.
        if (lua53Module != null && (!lua53LocateAttempted
            || (lua53Vm == null && request.IncrementalDiscovery && !request.WatchOnly
                && (nowMs - lastLua53DiscoveryMs) >= IncrementalDiscoveryCooldownMs)))
        {
            lua53LocateAttempted = true;
            lastLua53DiscoveryMs = nowMs;
            try
            {
                lua53Vm = budget.ReadWithin(16 * 1048576, 5.0, () => UnityLua53RuntimeDiscovery.TryLocateVm(source, budget, lua53Module));
            }
            catch (TimeoutException)
            {
                lua53Vm = null;
            }
        }

        var lua53Targets = new List<Godot4TrialTarget>();
        var lua53InvTargets = new List<Godot4TrialTarget>();
        if (lua53Module != null && lua53Vm is { } liveLuaVm)
        {
            if ((lua53Specs.Count == 0 && lua53InventorySpecs.Count == 0) || request.Rediscover)
            {
                var luaResult = UnityLua53RuntimeDiscovery.Discover(budget, liveLuaVm, identity, canEdit);
                lua53Specs = [.. luaResult.Specs];
                lua53InventorySpecs = [.. luaResult.InventorySpecs];
                lua53Targets.AddRange(luaResult.Targets);
                lua53InvTargets.AddRange(luaResult.InventoryTargets);
                lua53Summary = luaResult.Summary;
                lastLua53DiscoveryMs = nowMs;
            }
            else
            {
                string luaInvIdentity = $"{identity}:inventory";
                foreach (var spec in lua53Specs)
                {
                    if (UnityLua53RuntimeDiscovery.ReadCurrent(budget, spec, identity, canEdit) is { } lt)
                        lua53Targets.Add(lt);
                }
                foreach (var invSpec in lua53InventorySpecs)
                {
                    if (UnityLua53RuntimeDiscovery.ReadCurrent(budget, invSpec, luaInvIdentity, canEdit) is { } lit)
                        lua53InvTargets.Add(lit);
                }
                bool luaStale = (lua53Specs.Count > 0 && lua53Targets.Count < lua53Specs.Count / 2)
                    || (lua53Targets.Count == 0 && lua53InvTargets.Count == 0);
                bool incrementalLua = request.IncrementalDiscovery && !request.WatchOnly
                    && (nowMs - lastLua53DiscoveryMs) >= IncrementalDiscoveryCooldownMs;
                if ((luaStale && (nowMs - lastLua53DiscoveryMs) >= 3000 && request.Write == null && request.Lock == null)
                    || (incrementalLua && request.Write == null && (request.Lock == null || request.Lock.Action == "pulse")))
                {
                    var refreshedLua = UnityLua53RuntimeDiscovery.Discover(budget, liveLuaVm, identity, canEdit);
                    if (refreshedLua.Specs.Count > 0 || refreshedLua.InventorySpecs.Count > 0 || !incrementalLua)
                    {
                        lua53Specs = [.. refreshedLua.Specs];
                        lua53InventorySpecs = [.. refreshedLua.InventorySpecs];
                        lua53Targets.Clear();
                        lua53Targets.AddRange(refreshedLua.Targets);
                        lua53InvTargets.Clear();
                        lua53InvTargets.AddRange(refreshedLua.InventoryTargets);
                        lua53Summary = refreshedLua.Summary;
                    }
                    lastLua53DiscoveryMs = nowMs;
                }
            }
        }

        // A missing Mono layout is not permission to load the legacy in-process probe.
        bool externalLayoutAvailable = (monoModule != null && monoLayout != null)
            || (il2cppModule != null && il2cppLayout != null)
            || lua53Targets.Count > 0
            || lua53InvTargets.Count > 0;
        var inProcTargets = new List<Godot4TrialTarget>();
        if (monoModule == null && il2cppModule != null && source is NativeMemorySource && canEdit
            && !UnityInProcReflectionClient.BlockFallback(source.Modules, request.WatchOnly, externalLayoutAvailable))
        {
            if (!inProcAttempted || request.Rediscover)
            {
                inProcAttempted = true;
                var inProcResult = UnityInProcReflectionClient.TryDiscover(source, budget, identity, canEdit);
                if (inProcResult != null)
                {
                    inProcSpecs = [.. inProcResult.Specs];
                    inProcTargets.AddRange(inProcResult.Targets);
                    inProcRuntimeKind = inProcResult.RuntimeKind;
                    inProcSummary = inProcResult.Summary;
                    lastInProcDiscoveryMs = nowMs;
                }
            }
            else if (inProcSpecs.Count > 0)
            {
                foreach (var spec in inProcSpecs)
                {
                    if (UnityInProcReflectionClient.ReadCurrent(budget, spec, identity, canEdit) is { } ipTarget)
                        inProcTargets.Add(ipTarget);
                }
                if (inProcTargets.Count == 0 && (nowMs - lastInProcDiscoveryMs) >= 3000
                    && request.Write == null && request.Lock == null)
                {
                    var refreshedInProc = UnityInProcReflectionClient.TryDiscover(source, budget, identity, canEdit);
                    if (refreshedInProc != null)
                    {
                        inProcSpecs = [.. refreshedInProc.Specs];
                        inProcTargets.AddRange(refreshedInProc.Targets);
                        inProcRuntimeKind = refreshedInProc.RuntimeKind;
                        inProcSummary = refreshedInProc.Summary;
                        lastInProcDiscoveryMs = nowMs;
                    }
                }
            }
        }

        var allTargets = new List<Godot4TrialTarget>(1 + lua53Targets.Count + inProcTargets.Count + monoTargets.Count + il2cppTargets.Count);
        var seenAddrType = new HashSet<(ulong, string)>();
        var targetByField = new Dictionary<string, Godot4TrialTarget>(StringComparer.Ordinal);
        var inProcSpecByFieldName = new Dictionary<string, UnityInProcFieldSpec>(StringComparer.Ordinal);
        var monoSpecByFieldName = new Dictionary<string, UnityMonoRuntimeDiscovery.FieldSpec>(StringComparer.Ordinal);
        var monoInvSpecByFieldName = new Dictionary<string, UnityMonoRuntimeDiscovery.MonoInventoryItemSpec>(StringComparer.Ordinal);
        var il2cppSpecByFieldName = new Dictionary<string, UnityIl2CppRuntimeDiscovery.FieldSpec>(StringComparer.Ordinal);
        var il2cppInvSpecByFieldName = new Dictionary<string, UnityIl2CppRuntimeDiscovery.InventoryItemSpec>(StringComparer.Ordinal);
        var lua53SpecByFieldName = new Dictionary<string, UnityLua53RuntimeDiscovery.LuaScalarSpec>(StringComparer.Ordinal);

        if (timeTarget != null)
        {
            allTargets.Add(timeTarget);
            targetByField[timeTarget.Storage.Field.Name] = timeTarget;
            seenAddrType.Add((timeTarget.Storage.Address, timeTarget.Storage.Field.Type));
        }
        // Embedded Lua 5.3 gameplay state takes priority when present (C# side in Unity+Lua games is mostly engine glue).
        foreach (var t in lua53Targets)
        {
            if (targetByField.ContainsKey(t.Storage.Field.Name) || !seenAddrType.Add((t.Storage.Address, t.Storage.Field.Type)))
                continue;
            allTargets.Add(t);
            targetByField[t.Storage.Field.Name] = t;
            var matchingSpec = lua53Specs.FirstOrDefault(s =>
                string.Equals(s.LogicalName, t.Storage.Field.Name, StringComparison.Ordinal));
            if (matchingSpec != null)
                lua53SpecByFieldName[t.Storage.Field.Name] = matchingSpec;
        }
        foreach (var t in lua53InvTargets)
        {
            if (targetByField.ContainsKey(t.Storage.Field.Name))
                continue;
            targetByField[t.Storage.Field.Name] = t;
            var matchingInv = lua53InventorySpecs.FirstOrDefault(s =>
                string.Equals(s.LogicalName, t.Storage.Field.Name, StringComparison.Ordinal));
            if (matchingInv != null)
                lua53SpecByFieldName[t.Storage.Field.Name] = matchingInv;
        }
        // External reflection scans the full assembly with SZARRAY expansion & full topology scoring;
        // add external targets first so truncated in-proc entries never shadow richer external bindings.
        foreach (var t in monoTargets)
        {
            if (targetByField.ContainsKey(t.Storage.Field.Name) || !seenAddrType.Add((t.Storage.Address, t.Storage.Field.Type)))
                continue;
            allTargets.Add(t);
            targetByField[t.Storage.Field.Name] = t;
            var matchingSpec = monoSpecs.FirstOrDefault(s =>
                string.Equals(MonoLogicalFieldName(s), t.Storage.Field.Name, StringComparison.Ordinal)
                && t.Storage.Field.Type == s.TargetType)
                ?? monoSpecs.FirstOrDefault(s =>
                    t.Storage.Address == s.FieldAddress && t.Storage.Field.Type == s.TargetType);
            if (matchingSpec != null)
                monoSpecByFieldName[t.Storage.Field.Name] = matchingSpec;
        }
        foreach (var t in monoInvTargets)
        {
            if (targetByField.ContainsKey(t.Storage.Field.Name))
                continue;
            targetByField[t.Storage.Field.Name] = t;
            var matchingInv = monoInventorySpecs.FirstOrDefault(s =>
                string.Equals(s.LogicalName, t.Storage.Field.Name, StringComparison.Ordinal));
            if (matchingInv != null)
                monoInvSpecByFieldName[t.Storage.Field.Name] = matchingInv;
        }
        foreach (var t in il2cppTargets)
        {
            if (targetByField.ContainsKey(t.Storage.Field.Name) || !seenAddrType.Add((t.Storage.Address, t.Storage.Field.Type)))
                continue;
            allTargets.Add(t);
            targetByField[t.Storage.Field.Name] = t;
            var matchingSpec = il2cppSpecs.FirstOrDefault(s =>
                string.Equals(Il2CppLogicalFieldName(s), t.Storage.Field.Name, StringComparison.Ordinal)
                && t.Storage.Field.Type == s.TargetType)
                ?? il2cppSpecs.FirstOrDefault(s =>
                    t.Storage.Address == s.FieldAddress && t.Storage.Field.Type == s.TargetType);
            if (matchingSpec != null)
                il2cppSpecByFieldName[t.Storage.Field.Name] = matchingSpec;
        }
        foreach (var t in il2cppInvTargets)
        {
            if (targetByField.ContainsKey(t.Storage.Field.Name))
                continue;
            targetByField[t.Storage.Field.Name] = t;
            var matchingInv = il2cppInventorySpecs.FirstOrDefault(s =>
                string.Equals(s.LogicalName, t.Storage.Field.Name, StringComparison.Ordinal));
            if (matchingInv != null)
                il2cppInvSpecByFieldName[t.Storage.Field.Name] = matchingInv;
        }
        bool hasRichExternal = il2cppTargets.Count >= 64 || monoTargets.Count >= 64;
        foreach (var t in inProcTargets)
        {
            if (hasRichExternal && t.Storage.Field.EvidenceRank < 10)
                continue;
            if (targetByField.ContainsKey(t.Storage.Field.Name) || !seenAddrType.Add((t.Storage.Address, t.Storage.Field.Type)))
                continue;
            allTargets.Add(t);
            targetByField[t.Storage.Field.Name] = t;
            var matchingSpec = inProcSpecs.FirstOrDefault(s =>
                s.LogicalName == t.Storage.Field.Name && s.FieldAddress == t.Storage.Address);
            if (matchingSpec != null)
                inProcSpecByFieldName[t.Storage.Field.Name] = matchingSpec;
        }
        lastResolvedTargets = new Dictionary<string, Godot4TrialTarget>(targetByField, StringComparer.Ordinal);

        UnityAdditiveCurrencyBridge.ActivePair? activeAdditivePair = null;
        if (UnityAdditiveCurrencyBridge.FindCandidatePair(allTargets) is { } candPair)
        {
            var pairKey = new UnityAdditiveCurrencyBridge.PairKey(
                candPair.Primary.Storage.Field.Name,
                candPair.Companion.Storage.Field.Name,
                candPair.Primary.Storage.Address,
                candPair.Companion.Storage.Address);
            bool verified = false;
            if (additiveCurrencyVerdicts.TryGetValue(pairKey, out bool cachedVerdict))
            {
                verified = cachedVerdict;
            }
            else if (candPair.ValA > 0 && candPair.ValB > 0)
            {
                verified = UnityAdditiveCurrencyBridge.VerifyAdditiveHudConsensus(
                    source, candPair.Primary.Storage.Address, candPair.ValA, candPair.ValB);
                additiveCurrencyVerdicts[pairKey] = verified;
            }
            if (verified)
            {
                activeAdditiveCurrencyKey = pairKey;
                activeAdditivePair = new(pairKey, candPair.Primary, candPair.Companion, candPair.ValA, candPair.ValB);
                var projectedPrimary = UnityAdditiveCurrencyBridge.ProjectPrimaryDisplay(activeAdditivePair);
                var supersededCompanion = UnityAdditiveCurrencyBridge.MarkCompanionSuperseded(candPair.Companion);
                int pIdx = allTargets.FindIndex(x => x.Storage.Field.Name == pairKey.PrimaryFieldName);
                if (pIdx >= 0) allTargets[pIdx] = projectedPrimary;
                targetByField[pairKey.PrimaryFieldName] = projectedPrimary;
                int cIdx = allTargets.FindIndex(x => x.Storage.Field.Name == pairKey.CompanionFieldName);
                if (cIdx >= 0) allTargets[cIdx] = supersededCompanion;
                targetByField[pairKey.CompanionFieldName] = supersededCompanion;
            }
        }

        Godot4TrialTarget? ResolveTargetByName(string fieldName, IMemorySource memSource, bool editAllowed) =>
            ResolveManagedTargetByName(fieldName, memSource, identity, editAllowed,
                unityPlayer, timeScaleLocation, monoModule, monoLayout, il2cppModule, il2cppLayout,
                lua53SpecByFieldName, monoSpecByFieldName, monoInvSpecByFieldName,
                il2cppSpecByFieldName, il2cppInvSpecByFieldName, inProcSpecByFieldName);

        EngineWriteResult? writeResult = null;
        if (request.Write is { } edit)
        {
            if (!edit.UserInitiated || request.Rediscover || !canEdit
                || !targetByField.TryGetValue(edit.Field, out var target)
                || string.IsNullOrEmpty(edit.StorageBinding)
                || edit.StorageBinding != target.Storage.Field.StorageBinding
                || (!target.Storage.Field.CanTrialWrite && !(edit.PreparingLock && target.Storage.Field.CanLock == true)))
            {
                writeResult = new(false, false, "当前字段绑定、写入范围或修改授权未通过核对，没有写入。");
            }
            else if (locks.Conflicts(target))
            {
                writeResult = new(false, false, "请先解除重叠锁定，再应用目标值；没有写入。");
            }
            else
            {
                locks.BeginTrial(edit);
                Godot4TrialTarget? ResolveFresh() => ResolveTargetByName(edit.Field, source, editAllowed: true);
                Godot4TrialTarget? before;
                EngineWriteRequest? lockRecordEditOverride = null;
                Godot4TrialTarget? lockRecordTargetOverride = null;
                if (il2cppLayout is { } ilForSlotWrite
                    && il2cppInvSpecByFieldName.TryGetValue(edit.Field, out var slotSpec)
                    && slotSpec.SlotCount != null)
                {
                    before = ResolveFresh() ?? target;
                    writeResult = UnityIl2CppRuntimeDiscovery.ExecuteSlotCountWrite(source, ilForSlotWrite, slotSpec, edit);
                }
                else if (activeAdditivePair is { } addPair && edit.Field == addPair.Key.PrimaryFieldName)
                {
                    before = target;
                    if (edit.PreparingLock && long.TryParse(edit.NewValue.Trim(), System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out long lockTotal))
                        activeAdditiveLockDisplayTotal = lockTotal;
                    writeResult = UnityAdditiveCurrencyBridge.ExecuteAdditiveWrite(
                        source, ticks, addPair, edit,
                        () => ResolveTargetByName(addPair.Key.PrimaryFieldName, source, editAllowed: true),
                        () => ResolveTargetByName(addPair.Key.CompanionFieldName, source, editAllowed: true),
                        out _, out _, out long appliedRawA);
                    lockRecordEditOverride = edit with
                    {
                        ExpectedValue = addPair.PrimaryRaw.Storage.Field.Value,
                        NewValue = appliedRawA.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    };
                    lockRecordTargetOverride = addPair.PrimaryRaw;
                }
                else if ((il2cppSpecByFieldName.TryGetValue(edit.Field, out var obIlSpec) && obIlSpec.Obscured is not null)
                    || (monoSpecByFieldName.TryGetValue(edit.Field, out var obMonoSpec) && obMonoSpec.Obscured is not null))
                {
                    var obBinding = il2cppSpecByFieldName.TryGetValue(edit.Field, out var ilOb) && ilOb.Obscured is { } b1
                        ? b1
                        : monoSpecByFieldName[edit.Field].Obscured!;
                    before = ResolveFresh() ?? target;
                    writeResult = UnityObscuredCodec.ExecuteObscuredWrite(source, obBinding, target, edit, ResolveFresh);
                }
                else if (target.Storage.Field.LiveLockTarget)
                {
                    writeResult = edit.PreparingLock
                        ? Godot4Trial.PrepareLiveLock(source, ticks, target, edit, ResolveFresh, out before)
                        : Godot4Trial.ApplyLiveFloat(source, ticks, target, edit, ResolveFresh, out before);
                }
                else
                {
                    before = ResolveFresh() ?? target;
                    writeResult = Godot4Trial.Apply(source, ticks, target, edit, ResolveFresh);
                }
                var checkedEdit = before == null ? edit : edit with { ExpectedValue = before.Storage.Field.Value };
                locks.RecordTrial(lockRecordEditOverride ?? checkedEdit, writeResult, lockRecordTargetOverride ?? before ?? target);
                observations.Add(new(DateTimeOffset.UtcNow, edit.Identity, edit.Field, edit.Type,
                    checkedEdit.ExpectedValue, edit.NewValue, writeResult));
                if (!edit.PreparingLock)
                    snapback.RecordApplied(edit.Identity, edit.Field, edit.StorageBinding, checkedEdit.ExpectedValue, edit.NewValue, writeResult);

                if (writeResult.ReadBackMatches && lua53SpecByFieldName.TryGetValue(edit.Field, out var writtenLuaSpec)
                    && (writtenLuaSpec.CompanionValueAddress != 0 || writtenLuaSpec.MirroredCacheSlots is { Count: > 0 }))
                {
                    UnityLua53RuntimeDiscovery.TrySyncCompanion(source, writtenLuaSpec, edit.NewValue);
                }
                if (writeResult is { Attempted: true, ReadBackMatches: true })
                    SyncMonoCompanion(source, checkedEdit.Identity, checkedEdit.Field, checkedEdit.StorageBinding,
                        checkedEdit.ExpectedValue, checkedEdit.NewValue);
                if (ResolveFresh() is { } updated)
                {
                    if (edit.Field == "engine.TimeScale")
                        timeTarget = updated;
                    var finalTarget = updated;
                    if (activeAdditivePair is { } postAdd && edit.Field == postAdd.Key.PrimaryFieldName
                        && ResolveTargetByName(postAdd.Key.CompanionFieldName, source, editAllowed: true) is { } freshComp
                        && long.TryParse(updated.Storage.Field.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long postA)
                        && long.TryParse(freshComp.Storage.Field.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long postB))
                    {
                        activeAdditivePair = new(postAdd.Key, updated, freshComp, postA, postB);
                        finalTarget = UnityAdditiveCurrencyBridge.ProjectPrimaryDisplay(activeAdditivePair);
                    }
                    int idx = allTargets.FindIndex(x => x.Storage.Field.Name == edit.Field);
                    if (idx >= 0) allTargets[idx] = finalTarget;
                    int invIdx = lua53InvTargets.FindIndex(x => x.Storage.Field.Name == edit.Field);
                    if (invIdx >= 0) lua53InvTargets[invIdx] = finalTarget;
                    int monoInvIdx = monoInvTargets.FindIndex(x => x.Storage.Field.Name == edit.Field);
                    if (monoInvIdx >= 0) monoInvTargets[monoInvIdx] = finalTarget;
                    int ilInvIdx = il2cppInvTargets.FindIndex(x => x.Storage.Field.Name == edit.Field);
                    if (ilInvIdx >= 0) il2cppInvTargets[ilInvIdx] = finalTarget;
                    lastResolvedTargets[edit.Field] = finalTarget;
                }
            }
        }

        if (request.Lock is { Action: "enable" or "pulse" } command)
        {
            if (!canEdit)
            {
                lockReply = locks.Stop("检测到反作弊组件，写入与锁定不可用。");
            }
            else
            {
            int startOfPulse = observations.Count;
            lockReply = locks.HandlePinned(source, ticks, command,
                pin => (pin.Identity == identity || pin.Identity == $"{identity}:inventory")
                    ? ResolveTargetByName(pin.Storage.Field.Name, source, canEdit)
                    : null,
                (pin, allowRefresh) => FollowManagedLock(pin, allowRefresh, source, unityPlayer, monoModule, il2cppModule, identity, canEdit),
                customPulseWrite: TryPulseObscuredWrite);
            SyncActiveLuaCompanions(source, lockReply);
            SyncActiveMonoCompanions(source, lockReply, startOfPulse);
            // Sync post-lock memory readback into allTargets immediately so full-refresh ticks never display stale pre-restore readings.
            if (observations.Count > startOfPulse)
            {
                for (int oi = startOfPulse; oi < observations.Count; oi++)
                {
                    var obs = observations[oi];
                    if (!obs.Result.ReadBackMatches) continue;
                    if (ResolveTargetByName(obs.Field, source, canEdit) is { } postLockTarget)
                    {
                        int idx = allTargets.FindIndex(x => x.Storage.Field.Name == obs.Field);
                        if (idx >= 0) allTargets[idx] = postLockTarget;
                        int mInvIdx = monoInvTargets.FindIndex(x => x.Storage.Field.Name == obs.Field);
                        if (mInvIdx >= 0) monoInvTargets[mInvIdx] = postLockTarget;
                        lastResolvedTargets[obs.Field] = postLockTarget;
                    }
                }
            }
            if (activeAdditivePair is { } lockedAdd && activeAdditiveLockDisplayTotal is { } lockDisplayTotal
                && lockReply.Entries?.Any(e => e.Active && e.Field == lockedAdd.Key.PrimaryFieldName) == true)
            {
                UnityAdditiveCurrencyBridge.SyncActiveLock(
                    source, ticks, lockedAdd, lockDisplayTotal,
                    () => ResolveTargetByName(lockedAdd.Key.PrimaryFieldName, source, canEdit),
                    () => ResolveTargetByName(lockedAdd.Key.CompanionFieldName, source, canEdit));
            }
            if (monoModule != null && monoLayout is { } refreshedLayout && monoSpecs.Count > 0 && monoTargets.Count == 0)
            {
                foreach (var spec in monoSpecs)
                {
                    if (UnityMonoRuntimeDiscovery.ReadCurrent(budget, refreshedLayout, monoModule, spec, identity, canEdit) is { } mt)
                        monoTargets.Add(mt);
                }
                allTargets.Clear();
                seenAddrType.Clear();
                targetByField.Clear();
                if (timeTarget != null)
                {
                    allTargets.Add(timeTarget);
                    targetByField[timeTarget.Storage.Field.Name] = timeTarget;
                    seenAddrType.Add((timeTarget.Storage.Address, timeTarget.Storage.Field.Type));
                }
                foreach (var t in monoTargets)
                {
                    if (targetByField.ContainsKey(t.Storage.Field.Name) || !seenAddrType.Add((t.Storage.Address, t.Storage.Field.Type)))
                        continue;
                    allTargets.Add(t);
                    targetByField[t.Storage.Field.Name] = t;
                }
                foreach (var t in monoInvTargets)
        {
            if (targetByField.ContainsKey(t.Storage.Field.Name))
                continue;
            targetByField[t.Storage.Field.Name] = t;
            var matchingInv = monoInventorySpecs.FirstOrDefault(s =>
                string.Equals(s.LogicalName, t.Storage.Field.Name, StringComparison.Ordinal));
            if (matchingInv != null)
                monoInvSpecByFieldName[t.Storage.Field.Name] = matchingInv;
        }
        foreach (var t in il2cppTargets)
                {
                    if (targetByField.ContainsKey(t.Storage.Field.Name) || !seenAddrType.Add((t.Storage.Address, t.Storage.Field.Type)))
                        continue;
                    allTargets.Add(t);
                    targetByField[t.Storage.Field.Name] = t;
                }
                bool hasRichExternalAfterLock = il2cppTargets.Count >= 64 || monoTargets.Count >= 64;
                foreach (var t in inProcTargets)
                {
                    if (hasRichExternalAfterLock && t.Storage.Field.EvidenceRank < 10)
                        continue;
                    if (targetByField.ContainsKey(t.Storage.Field.Name) || !seenAddrType.Add((t.Storage.Address, t.Storage.Field.Type)))
                        continue;
                    allTargets.Add(t);
                    targetByField[t.Storage.Field.Name] = t;
                }
                lastResolvedTargets = new Dictionary<string, Godot4TrialTarget>(targetByField, StringComparer.Ordinal);
            }
            }
        }

        var fields = allTargets.Select(static t => t.Storage.Field).ToArray();
        var activeLocks = (lockReply ?? locks.Status).Entries?.Where(e => e.Active).Select(e => e.Field)
            .ToHashSet(StringComparer.Ordinal);
        fields = snapback.Annotate(identity, fields, activeLocks);

        int totalManaged = lua53Targets.Count + lua53InvTargets.Count + inProcTargets.Count + monoTargets.Count + monoInvTargets.Count + il2cppTargets.Count + il2cppInvTargets.Count;
        string managedSummary = lua53Targets.Count > 0 || lua53InvTargets.Count > 0 ? lua53Summary
            : inProcTargets.Count > 0 ? inProcSummary
            : monoTargets.Count > 0 || monoInvTargets.Count > 0 ? monoSummary
            : il2cppTargets.Count > 0 || il2cppInvTargets.Count > 0 ? il2cppSummary
            : !string.IsNullOrEmpty(lua53Summary) ? lua53Summary
            : !string.IsNullOrEmpty(inProcSummary) ? inProcSummary
            : !string.IsNullOrEmpty(monoSummary) ? monoSummary
            : il2cppSummary;
        bool hasManagedTargets = totalManaged > 0;
        bool isLuaActive = lua53Targets.Count > 0 || lua53InvTargets.Count > 0;
        bool isIl2CppActive = inProcRuntimeKind == UnityInProcRuntimeKind.Il2Cpp || il2cppTargets.Count > 0;
        bool isMonoActive = inProcRuntimeKind == UnityInProcRuntimeKind.Mono || monoTargets.Count > 0;
        string summary = (timeTarget != null, hasManagedTargets) switch
        {
            (true, true) when isLuaActive =>
                $"已定位 Time.timeScale 及 {lua53Targets.Count} 项嵌入式 Lua 5.3 活体属性" +
                (lua53InvTargets.Count > 0 ? $"、{lua53InvTargets.Count} 项背包道具" : "") + "（零注入，支持安全试改与锁定）。",
            (true, true) when inProcTargets.Count > 0 =>
                $"已定位 Time.timeScale 及 {allTargets.Count - 1} 项 {(isIl2CppActive ? "IL2CPP" : "Mono")} 托管字段（进程内反射回退，支持安全试改与锁定）。",
            (true, true) => isIl2CppActive
                ? $"已定位 Time.timeScale 及 {il2cppTargets.Count} 项 IL2CPP 托管字段（零注入外部反射，支持静态与单例字段安全试改/锁定）。"
                : $"已定位 Time.timeScale 及 {monoTargets.Count} 项 Mono 托管字段（零注入外部反射，支持静态、单例与活跃实例安全试改/锁定）。",
            (false, true) => managedSummary,
            (true, false) => string.IsNullOrEmpty(managedSummary)
                ? "已定位 Unity TimeManager::m_TimeScale（支持全局游戏倍速 0.001x–10000x）"
                : $"已定位 Unity TimeManager::m_TimeScale；{managedSummary}",
            (false, false) => string.IsNullOrEmpty(managedSummary)
                ? "Unity 静态线索已读取；暂未定位当前版本的 TimeManager::m_TimeScale"
                : managedSummary
        };

        string engineLabel = isLuaActive && isIl2CppActive ? "Unity IL2CPP + Lua 5.3"
            : isLuaActive && isMonoActive ? "Unity Mono + Lua 5.3"
            : isMonoActive ? "Unity Mono"
            : isIl2CppActive ? "Unity IL2CPP"
            : engine;
        string groupTitle = isLuaActive ? "Unity + 嵌入式 Lua 5.3 活体探针"
            : isMonoActive ? "UnityPlayer + Mono 托管探针"
            : isIl2CppActive ? "UnityPlayer + IL2CPP 托管探针"
            : "UnityPlayer.dll 原生结构核对";
        var playerList = new List<EnginePlayer>(2)
        {
            new(identity, 0, fields, isLuaActive ? "Unity + Lua 5.3 活体属性" : "Unity 核心与托管字段", groupTitle)
        };
        if (lua53InvTargets.Count > 0 || il2cppInvTargets.Count > 0 || monoInvTargets.Count > 0)
        {
            string invId = $"{identity}:inventory";
            var combinedInv = lua53InvTargets.Count > 0
                ? lua53InvTargets
                : il2cppInvTargets.Count > 0
                    ? il2cppInvTargets
                    : monoInvTargets;
            var invFields = snapback.Annotate(invId, combinedInv.Select(static t => t.Storage.Field).ToArray(), activeLocks);
            string invTitle = lua53InvTargets.Count > 0
                ? "背包道具数量（Lua 5.3）"
                : il2cppInvTargets.Count > 0
                    ? "背包道具数量（Unity IL2CPP）"
                    : "背包道具数量（Unity Mono）";
            string invGroup = lua53InvTargets.Count > 0
                ? $"{invFields.Length} 项活体背包道具（表键类型守卫）"
                : $"{invFields.Length} 项活体背包道具（托管对象链守卫）";
            playerList.Add(new(invId, 1, invFields, invTitle, invGroup));
        }
        var players = playerList.ToArray();
        return new(request.ProcessId, ticks, summary, engineLabel, Rule, players,
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, timeTarget != null || hasManagedTargets,
            WriteResult: writeResult,
            LockStatus: lockReply ?? locks.Status,
            WriteObservations: observations.ToArray(),
            WatchOnly: request.WatchOnly,
            GenericReadOnly: true,
            SingleTrialAvailable: allTargets.Any(t => t.Storage.Field.CanTrialWrite) && canEdit,
            ExperimentalLockAvailable: (allTargets.Any(t => t.Storage.Field.CanLock == true) && canEdit) || locks.Status.Active,
            ReadRetryAvailable: allTargets.Count == 0,
            FieldNameHints: staticHints);
    }

    static string MonoLogicalFieldName(UnityMonoRuntimeDiscovery.FieldSpec spec)
    {
        string? leafMember = spec.SingletonMemberName is { Length: > 0 } sm
            ? (sm.LastIndexOf('.') is int dot and >= 0 ? sm[(dot + 1)..] : sm)
            : null;
        return spec.ParentClassName is { Length: > 0 } parentCls
            ? (spec.IncludeMemberInNestedName && leafMember != null
                ? $"mono.{parentCls}.{leafMember}.{spec.ClassName}.{spec.FieldName}"
                : $"mono.{parentCls}.{spec.ClassName}.{spec.FieldName}")
            : spec.SingletonMemberName is { Length: > 0 } singleton
                ? $"mono.{spec.ClassName}.{singleton}.{spec.FieldName}"
                : $"mono.{spec.ClassName}.{spec.FieldName}";
    }

    static string Il2CppLogicalFieldName(UnityIl2CppRuntimeDiscovery.FieldSpec spec) =>
        UnityIl2CppRuntimeDiscovery.LogicalFieldName(spec);

    void SyncActiveLuaCompanions(IMemorySource memSource, EngineLockStatus? status)
    {
        if (status?.Entries is not { Count: > 0 } || lua53Specs.Count == 0)
            return;
        foreach (var entry in status.Entries)
        {
            if (!entry.Active || string.IsNullOrWhiteSpace(entry.Field) || string.IsNullOrWhiteSpace(entry.Value))
                continue;
            var spec = lua53Specs.FirstOrDefault(s =>
                (s.CompanionValueAddress != 0 || s.MirroredCacheSlots is { Count: > 0 })
                && string.Equals(s.LogicalName, entry.Field, StringComparison.Ordinal));
            if (spec != null)
                UnityLua53RuntimeDiscovery.TrySyncCompanion(memSource, spec, entry.Value);
        }
    }

    void SyncActiveMonoCompanions(IMemorySource source, EngineLockStatus? status, int firstObservation)
    {
        if (monoSpecs.Count == 0 || status?.Entries is not { Count: > 0 } entries) return;
        // An active lock is not evidence of a write. Ignore trials earlier in this request.
        for (int i = firstObservation; i < observations.Count; i++)
        {
            var change = observations[i];
            if (change.Result is not { Attempted: true, ReadBackMatches: true }) continue;
            var entry = entries.FirstOrDefault(e => e.Active && !e.Waiting && e.Identity == change.Identity
                && e.Field == change.Field && e.Value == change.Target);
            if (entry != null)
                SyncMonoCompanion(source, entry.Identity, entry.Field, entry.StorageBinding, change.Before, change.Target);
        }
    }

    void SyncMonoCompanion(IMemorySource source, string identity, string field, string? binding, string before, string after)
    {
        if (monoSpecs.Count == 0 || monoLayout == null || string.IsNullOrEmpty(binding)) return;
        var match = monoSpecs.FirstOrDefault(s => s.CompanionFieldAddress != 0
            && UnityMonoRuntimeDiscovery.LogicalFieldName(s) == field);
        if (match == null) return;
        var current = UnityMonoRuntimeDiscovery.ReadCurrent(new BoundedReader(source), monoLayout,
            loadedMonoModule, match, identity, true);
        if (current?.Storage.Field.StorageBinding != binding) return;
        UnityMonoRuntimeDiscovery.TrySyncMonoCompanion(source, match, before, after);
    }

    internal static Godot4TrialTarget? ResolveManagedTargetByName(
        string fieldName,
        IMemorySource memSource,
        string identity,
        bool editAllowed,
        ModuleInfo? unityPlayer,
        UnityTimeScaleDiscovery.Result? timeScaleLocation,
        ModuleInfo? monoModule,
        UnityMonoRuntimeDiscovery.MonoLayout? monoLayout,
        ModuleInfo? il2cppModule,
        UnityIl2CppRuntimeDiscovery.Il2CppLayout? il2cppLayout,
        IReadOnlyDictionary<string, UnityLua53RuntimeDiscovery.LuaScalarSpec> lua53SpecByFieldName,
        IReadOnlyDictionary<string, UnityMonoRuntimeDiscovery.FieldSpec> monoSpecByFieldName,
        IReadOnlyDictionary<string, UnityMonoRuntimeDiscovery.MonoInventoryItemSpec> monoInvSpecByFieldName,
        IReadOnlyDictionary<string, UnityIl2CppRuntimeDiscovery.FieldSpec> il2cppSpecByFieldName,
        IReadOnlyDictionary<string, UnityIl2CppRuntimeDiscovery.InventoryItemSpec> il2cppInvSpecByFieldName,
        IReadOnlyDictionary<string, UnityInProcFieldSpec> inProcSpecByFieldName)
    {
        var freshBudget = new BoundedReader(memSource, 4 * 1048576, 3);
        if (fieldName == "engine.TimeScale" && unityPlayer != null && timeScaleLocation is { } r)
            return UnityTimeScaleDiscovery.ReadCurrent(freshBudget, unityPlayer, r, identity, editAllowed);
        if (lua53SpecByFieldName.TryGetValue(fieldName, out var ls))
            return UnityLua53RuntimeDiscovery.ReadCurrent(freshBudget, ls, ls.IsInventoryItem ? $"{identity}:inventory" : identity, editAllowed);
        if (monoModule != null && monoLayout is { } ml && monoSpecByFieldName.TryGetValue(fieldName, out var ms))
            return UnityMonoRuntimeDiscovery.ReadCurrent(freshBudget, ml, monoModule, ms, identity, editAllowed);
        if (monoInvSpecByFieldName.TryGetValue(fieldName, out var monoInv))
            return UnityMonoRuntimeDiscovery.ReadCurrentInventory(freshBudget, monoInv, $"{identity}:inventory", editAllowed);
        if (il2cppModule != null && il2cppLayout is { } il && il2cppSpecByFieldName.TryGetValue(fieldName, out var ils))
            return UnityIl2CppRuntimeDiscovery.ReadCurrent(freshBudget, il, il2cppModule, ils, identity, editAllowed);
        if (il2cppLayout is { } ilForInv && il2cppInvSpecByFieldName.TryGetValue(fieldName, out var ilInv))
            return UnityIl2CppRuntimeDiscovery.ReadCurrentInventory(freshBudget, ilForInv, ilInv, $"{identity}:inventory", editAllowed);
        if (inProcSpecByFieldName.TryGetValue(fieldName, out var ips))
            return UnityInProcReflectionClient.ReadCurrent(freshBudget, ips, identity, editAllowed);
        return null;
    }

    Godot4TrialTarget? ResolveCachedTargetByName(
        string fieldName, IMemorySource memSource,
        ModuleInfo? unityPlayer, ModuleInfo? monoModule, ModuleInfo? il2cppModule,
        string identity, bool editAllowed, ulong expectedAddress = 0)
    {
        var freshBudget = new BoundedReader(memSource, 4 * 1048576, 3);
        if (fieldName == "engine.TimeScale" && unityPlayer != null && timeScaleLocation is { } r)
            return UnityTimeScaleDiscovery.ReadCurrent(freshBudget, unityPlayer, r, identity, editAllowed);
        Godot4TrialTarget? fallback = null;
        foreach (var spec in lua53Specs)
        {
            if (!string.Equals(spec.LogicalName, fieldName, StringComparison.Ordinal)) continue;
            var candidate = UnityLua53RuntimeDiscovery.ReadCurrent(freshBudget, spec, identity, editAllowed);
            if (candidate == null) continue;
            if (expectedAddress == 0 || candidate.Storage.Address == expectedAddress) return candidate;
            fallback ??= candidate;
        }
        foreach (var spec in lua53InventorySpecs)
        {
            if (!string.Equals(spec.LogicalName, fieldName, StringComparison.Ordinal)) continue;
            var candidate = UnityLua53RuntimeDiscovery.ReadCurrent(freshBudget, spec, $"{identity}:inventory", editAllowed);
            if (candidate == null) continue;
            if (expectedAddress == 0 || candidate.Storage.Address == expectedAddress) return candidate;
            fallback ??= candidate;
        }
        if (monoModule != null && monoLayout is { } ml)
        {
            foreach (var spec in monoInventorySpecs)
            {
                if (!string.Equals(spec.LogicalName, fieldName, StringComparison.Ordinal)) continue;
                var candidate = UnityMonoRuntimeDiscovery.ReadCurrentInventory(freshBudget, spec, $"{identity}:inventory", editAllowed);
                if (candidate == null) continue;
                if (expectedAddress == 0 || candidate.Storage.Address == expectedAddress) return candidate;
                fallback ??= candidate;
            }
            foreach (var spec in monoSpecs)
            {
                if (!string.Equals(MonoLogicalFieldName(spec), fieldName, StringComparison.Ordinal)) continue;
                var candidate = UnityMonoRuntimeDiscovery.ReadCurrent(freshBudget, ml, monoModule, spec, identity, editAllowed);
                if (candidate == null) continue;
                if (expectedAddress == 0 || candidate.Storage.Address == expectedAddress) return candidate;
                fallback ??= candidate;
            }
            foreach (var entry in monoSelectedCache.Values)
            {
                foreach (var sSpec in entry.Specs)
                {
                    if (!string.Equals(sSpec.LogicalName, fieldName, StringComparison.Ordinal)) continue;
                    var candidate = UnitySelectionTracker.ReadCurrentSelected(freshBudget, sSpec, identity, editAllowed);
                    if (candidate == null) continue;
                    if (expectedAddress == 0 || candidate.Storage.Address == expectedAddress) return candidate;
                    fallback ??= candidate;
                }
            }
        }
        if (il2cppModule != null && il2cppLayout is { } il)
        {
            foreach (var spec in il2cppSpecs)
            {
                if (!string.Equals(Il2CppLogicalFieldName(spec), fieldName, StringComparison.Ordinal)) continue;
                var candidate = UnityIl2CppRuntimeDiscovery.ReadCurrent(freshBudget, il, il2cppModule, spec, identity, editAllowed);
                if (candidate == null) continue;
                if (expectedAddress == 0 || candidate.Storage.Address == expectedAddress) return candidate;
                fallback ??= candidate;
            }
            foreach (var spec in il2cppInventorySpecs)
            {
                if (!string.Equals(spec.LogicalName, fieldName, StringComparison.Ordinal)) continue;
                var candidate = UnityIl2CppRuntimeDiscovery.ReadCurrentInventory(freshBudget, il, spec, $"{identity}:inventory", editAllowed);
                if (candidate == null) continue;
                if (expectedAddress == 0 || candidate.Storage.Address == expectedAddress) return candidate;
                fallback ??= candidate;
            }
            foreach (var entry in il2cppSelectedCache.Values)
            {
                foreach (var sSpec in entry.Specs)
                {
                    if (!string.Equals(sSpec.LogicalName, fieldName, StringComparison.Ordinal)) continue;
                    var candidate = UnitySelectionTracker.ReadCurrentSelected(freshBudget, sSpec, identity, editAllowed);
                    if (candidate == null) continue;
                    if (expectedAddress == 0 || candidate.Storage.Address == expectedAddress) return candidate;
                    fallback ??= candidate;
                }
            }
        }
        foreach (var spec in inProcSpecs)
        {
            if (!string.Equals(spec.LogicalName, fieldName, StringComparison.Ordinal)) continue;
            var candidate = UnityInProcReflectionClient.ReadCurrent(freshBudget, spec, identity, editAllowed);
            if (candidate == null) continue;
            if (expectedAddress == 0 || candidate.Storage.Address == expectedAddress) return candidate;
            fallback ??= candidate;
        }
        return fallback;
    }

    Godot4TrialTarget? TryRebindMonoSingletonSpec(
        string fieldName, IMemorySource memSource, ModuleInfo monoModule,
        UnityMonoRuntimeDiscovery.MonoLayout layout, string identity, bool editAllowed)
    {
        int idx = monoSpecs.FindIndex(s => !s.IsHeapInstance && s.StaticSlotAddress != 0
            && string.Equals(MonoLogicalFieldName(s), fieldName, StringComparison.Ordinal));
        if (idx < 0) return null;

        var spec = monoSpecs[idx];
        bool isDots = spec.DotsBinding != null;
        bool isContainer = spec.Container != null;
        bool isArray = spec.ArraySlotAddress != 0;
        ulong fieldOffset = 0;
        ulong slotOffsetInObj = 0;
        if (isDots)
        {
            // DOTS component address is resolved dynamically from liveObj + EntityMgrOffset / EntityOffset in ReadCurrent.
        }
        else if (isContainer)
        {
            if (spec.Container!.ContainerSlotAddress < spec.ObjectAddress) return null;
            slotOffsetInObj = spec.Container.ContainerSlotAddress - spec.ObjectAddress;
            if (slotOffsetInObj >= 0x10000UL) return null;
        }
        else if (isArray)
        {
            if (spec.ArraySlotAddress < spec.ObjectAddress) return null;
            slotOffsetInObj = spec.ArraySlotAddress - spec.ObjectAddress;
            if (slotOffsetInObj >= 0x10000UL) return null;
        }
        else
        {
            if (spec.FieldAddress < spec.ObjectAddress) return null;
            fieldOffset = spec.FieldAddress - spec.ObjectAddress;
            if (fieldOffset >= 0x10000UL) return null;
        }

        var freshBudget = new BoundedReader(memSource, 4 * 1048576, 3);
        ulong newParentObj = spec.ParentObjectAddress;
        ulong newChildSlot = spec.StaticSlotAddress;

        if (spec.ParentStaticSlotAddress != 0 && spec.ParentObjectAddress != 0)
        {
            if (spec.StaticSlotAddress < spec.ParentObjectAddress) return null;
            ulong childRefOffset = spec.StaticSlotAddress - spec.ParentObjectAddress;
            if (childRefOffset >= 0x10000UL) return null;
            if (!UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, spec.ParentStaticSlotAddress, out ulong liveParent)
                || !Pointer(liveParent))
                return null;
            newParentObj = liveParent;
            newChildSlot = liveParent + childRefOffset;
        }

        if (!UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, newChildSlot, out ulong liveObj)
            || !Pointer(liveObj))
            return null;

        if (!UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, liveObj, out ulong liveVtable)
            || liveVtable != spec.ObjectVTableAddress)
            return null;

        UnityMonoRuntimeDiscovery.FieldSpec updatedSpec;
        if (isDots)
        {
            updatedSpec = spec with
            {
                ParentObjectAddress = newParentObj,
                StaticSlotAddress = newChildSlot,
                ObjectAddress = liveObj
            };
        }
        else if (isContainer)
        {
            updatedSpec = spec with
            {
                ParentObjectAddress = newParentObj,
                StaticSlotAddress = newChildSlot,
                ObjectAddress = liveObj,
                Container = spec.Container! with { ContainerSlotAddress = liveObj + slotOffsetInObj }
            };
        }
        else if (isArray)
        {
            ulong newArrSlot = liveObj + slotOffsetInObj;
            if (!UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, newArrSlot, out ulong liveArr)
                || !Pointer(liveArr)
                || !UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, liveArr, out ulong liveArrVt)
                || liveArrVt != spec.ArrayVTableAddress
                || !UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, liveArr + UnityMonoRuntimeDiscovery.ManagedArrayLengthOffset, out ulong liveArrLen)
                || liveArrLen != spec.ArrayLength
                || spec.FieldAddress < spec.ArrayAddress)
                return null;
            ulong elemOffset = spec.FieldAddress - spec.ArrayAddress;
            updatedSpec = spec with
            {
                ParentObjectAddress = newParentObj,
                StaticSlotAddress = newChildSlot,
                ObjectAddress = liveObj,
                ArraySlotAddress = newArrSlot,
                ArrayAddress = liveArr,
                FieldAddress = liveArr + elemOffset
            };
        }
        else
        {
            updatedSpec = spec with
            {
                ParentObjectAddress = newParentObj,
                StaticSlotAddress = newChildSlot,
                ObjectAddress = liveObj,
                FieldAddress = liveObj + fieldOffset
            };
        }
        var target = UnityMonoRuntimeDiscovery.ReadCurrent(freshBudget, layout, monoModule, updatedSpec, identity, editAllowed);
        if (target == null) return null;

        monoSpecs[idx] = updatedSpec;
        return target;
    }

    Godot4TrialTarget? TryRebindIl2CppSingletonSpec(
        string fieldName, IMemorySource memSource, ModuleInfo il2cppModule,
        UnityIl2CppRuntimeDiscovery.Il2CppLayout layout, string identity, bool editAllowed)
    {
        for (int i = 0; i < il2cppSpecs.Count; i++)
        {
            if (UnityIl2CppRuntimeDiscovery.LogicalFieldName(il2cppSpecs[i]) != fieldName) continue;
            if (TryRebindIl2CppSingletonSpec(i, memSource, il2cppModule, layout, identity, editAllowed) is { } rebound)
                return rebound;
        }
        return null;
    }

    Godot4TrialTarget? TryRebindIl2CppSingletonSpec(
        int idx, IMemorySource memSource, ModuleInfo il2cppModule,
        UnityIl2CppRuntimeDiscovery.Il2CppLayout layout, string identity, bool editAllowed)
    {
        var spec = il2cppSpecs[idx];
        if (spec.StaticSlotAddress == 0 || spec.ObjectAddress == 0 || spec.ObjectClassAddress == 0
            || spec.Obscured != null || spec.GcHandleSlotAddress != 0)
            return null;

        // Allow inline in-object ExtraChainGuards (e.g. BigInteger._bits == 0 / Decimal flags==hi==mid==0)
        // by relocating each guard offset relative to the new liveObj; reject multi-hop external chain guards.
        ulong[]? inlineGuardOffsets = null;
        if (spec.ExtraChainGuards is { Count: > 0 } existingGuards)
        {
            inlineGuardOffsets = new ulong[existingGuards.Count];
            for (int g = 0; g < existingGuards.Count; g++)
            {
                ulong ga = existingGuards[g].Address;
                if (ga < spec.ObjectAddress || ga - spec.ObjectAddress >= 0x10000UL)
                    return null;
                inlineGuardOffsets[g] = ga - spec.ObjectAddress;
            }
        }

        bool isContainer = spec.Container != null;
        bool isArray = !isContainer && spec.ArraySlotAddress != 0 && spec.ArrayAddress != 0;
        ulong fieldOffset = 0;
        ulong slotOffsetInObj = 0;
        if (isContainer)
        {
            if (spec.Container!.ContainerSlotAddress < spec.ObjectAddress) return null;
            slotOffsetInObj = spec.Container.ContainerSlotAddress - spec.ObjectAddress;
            if (slotOffsetInObj >= 0x10000UL) return null;
        }
        else if (isArray)
        {
            if (spec.ArraySlotAddress < spec.ObjectAddress) return null;
            slotOffsetInObj = spec.ArraySlotAddress - spec.ObjectAddress;
            if (slotOffsetInObj >= 0x10000UL) return null;
        }
        else
        {
            if (spec.FieldAddress < spec.ObjectAddress) return null;
            fieldOffset = spec.FieldAddress - spec.ObjectAddress;
            if (fieldOffset >= 0x10000UL) return null;
        }

        var freshBudget = new BoundedReader(memSource, 512 * 1024, 1);
        ulong newParentObj = spec.ParentObjectAddress;
        ulong newChildSlot = spec.StaticSlotAddress;
        ulong newParentCachedSlot = spec.ParentCachedPtrSlotAddress;
        ulong newExpectedParentCached = spec.ExpectedParentCachedPtr;

        if (spec.ParentStaticSlotAddress != 0 && spec.ParentObjectAddress != 0)
        {
            if (spec.StaticSlotAddress < spec.ParentObjectAddress) return null;
            ulong childRefOffset = spec.StaticSlotAddress - spec.ParentObjectAddress;
            if (childRefOffset >= 0x10000UL) return null;
            if (!UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, spec.ParentStaticSlotAddress, out ulong liveParent)
                || !Pointer(liveParent))
                return null;
            newParentObj = liveParent;
            newChildSlot = liveParent + childRefOffset;
            if (spec.ParentCachedPtrSlotAddress != 0 && spec.ParentCachedPtrSlotAddress >= spec.ParentObjectAddress)
            {
                ulong pCachedOff = spec.ParentCachedPtrSlotAddress - spec.ParentObjectAddress;
                if (pCachedOff >= 0x10000UL) return null;
                newParentCachedSlot = liveParent + pCachedOff;
                if (!UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, newParentCachedSlot, out ulong liveParentNative)
                    || !Pointer(liveParentNative))
                    return null;
                newExpectedParentCached = liveParentNative;
            }
        }

        if (!UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, newChildSlot, out ulong liveObj)
            || !Pointer(liveObj))
            return null;

        if (!UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, liveObj + (uint)layout.ObjectClassOffset, out ulong liveKlass)
            || !Pointer(liveKlass))
            return null;

        if (liveKlass != spec.ObjectClassAddress
            && !InheritsFromIl2CppClass(freshBudget, layout, liveKlass, spec.ObjectClassAddress))
            return null;

        ulong newCachedSlot = spec.CachedPtrSlotAddress;
        ulong newExpectedCached = spec.ExpectedCachedPtr;
        if (spec.CachedPtrSlotAddress != 0 && spec.CachedPtrSlotAddress >= spec.ObjectAddress)
        {
            ulong cOff = spec.CachedPtrSlotAddress - spec.ObjectAddress;
            if (cOff >= 0x10000UL) return null;
            newCachedSlot = liveObj + cOff;
            if (!UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, newCachedSlot, out ulong liveNative)
                || !Pointer(liveNative))
                return null;
            newExpectedCached = liveNative;
        }

        IReadOnlyList<Godot4MemoryGuard>? shiftedGuards = spec.ExtraChainGuards;
        if (inlineGuardOffsets != null && spec.ExtraChainGuards is { Count: > 0 } origGuards)
        {
            var relocated = new Godot4MemoryGuard[origGuards.Count];
            for (int g = 0; g < origGuards.Count; g++)
                relocated[g] = new Godot4MemoryGuard(liveObj + inlineGuardOffsets[g], origGuards[g].Bytes);
            shiftedGuards = relocated;
        }

        UnityIl2CppRuntimeDiscovery.FieldSpec updatedSpec;
        if (isContainer)
        {
            updatedSpec = spec with
            {
                ParentObjectAddress = newParentObj,
                StaticSlotAddress = newChildSlot,
                ObjectAddress = liveObj,
                ObjectClassAddress = liveKlass,
                CachedPtrSlotAddress = newCachedSlot,
                ExpectedCachedPtr = newExpectedCached,
                ParentCachedPtrSlotAddress = newParentCachedSlot,
                ExpectedParentCachedPtr = newExpectedParentCached,
                ExtraChainGuards = shiftedGuards,
                Container = spec.Container! with { ContainerSlotAddress = liveObj + slotOffsetInObj }
            };
        }
        else if (isArray)
        {
            ulong newArrSlot = liveObj + slotOffsetInObj;
            if (!UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, newArrSlot, out ulong liveArr)
                || !Pointer(liveArr)
                || !UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, liveArr + (uint)layout.ObjectClassOffset, out ulong liveArrKlass)
                || liveArrKlass != spec.ArrayClassAddress
                || !UnityMonoRuntimeDiscovery.TryReadRawU64(freshBudget, liveArr + UnityMonoRuntimeDiscovery.ManagedArrayLengthOffset, out ulong liveArrLen)
                || liveArrLen != spec.ArrayLength
                || spec.FieldAddress < spec.ArrayAddress)
                return null;
            ulong elemOffset = spec.FieldAddress - spec.ArrayAddress;
            updatedSpec = spec with
            {
                ParentObjectAddress = newParentObj,
                StaticSlotAddress = newChildSlot,
                ObjectAddress = liveObj,
                ObjectClassAddress = liveKlass,
                CachedPtrSlotAddress = newCachedSlot,
                ExpectedCachedPtr = newExpectedCached,
                ParentCachedPtrSlotAddress = newParentCachedSlot,
                ExpectedParentCachedPtr = newExpectedParentCached,
                ExtraChainGuards = shiftedGuards,
                ArraySlotAddress = newArrSlot,
                ArrayAddress = liveArr,
                FieldAddress = liveArr + elemOffset
            };
        }
        else
        {
            updatedSpec = spec with
            {
                ParentObjectAddress = newParentObj,
                StaticSlotAddress = newChildSlot,
                ObjectAddress = liveObj,
                ObjectClassAddress = liveKlass,
                FieldAddress = liveObj + fieldOffset,
                CachedPtrSlotAddress = newCachedSlot,
                ExpectedCachedPtr = newExpectedCached,
                ParentCachedPtrSlotAddress = newParentCachedSlot,
                ExpectedParentCachedPtr = newExpectedParentCached,
                ExtraChainGuards = shiftedGuards
            };
        }

        var target = UnityIl2CppRuntimeDiscovery.ReadCurrent(freshBudget, layout, il2cppModule, updatedSpec, identity, editAllowed);
        if (target == null) return null;

        il2cppSpecs[idx] = updatedSpec;
        return target;
    }

    static bool InheritsFromIl2CppClass(BoundedReader reader, UnityIl2CppRuntimeDiscovery.Il2CppLayout layout, ulong derivedKlass, ulong baseKlass)
    {
        if (layout.ClassParentOffset < 0 || derivedKlass == 0 || baseKlass == 0) return false;
        ulong cur = derivedKlass;
        for (int depth = 0; depth < 8; depth++)
        {
            if (!UnityMonoRuntimeDiscovery.TryReadRawU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent)
                || !Pointer(parent) || parent == cur)
                return false;
            if (parent == baseKlass) return true;
            cur = parent;
        }
        return false;
    }

    LockLocation? FollowManagedLock(
        Godot4TrialTarget pin, bool allowRefresh, IMemorySource memSource,
        ModuleInfo? unityPlayer, ModuleInfo? monoModule, ModuleInfo? il2cppModule,
        string identity, bool editAllowed)
    {
        if (pin.Identity != identity && pin.Identity != $"{identity}:inventory")
            return null;
        string fieldName = pin.Storage.Field.Name;
        var lockKey = (pin.Identity, fieldName);
        var current = ResolveCachedTargetByName(fieldName, memSource, unityPlayer, monoModule, il2cppModule, identity, editAllowed, pin.Storage.Address);
        if (current != null)
        {
            managedWaitStartedMs.Remove(lockKey);
            return new LockLocation(
                Target: current,
                Recheck: () => ResolveCachedTargetByName(fieldName, memSource, unityPlayer, monoModule, il2cppModule, identity, editAllowed, pin.Storage.Address));
        }

        const long CrossMapWaitGraceMs = 3500;
        bool CanContinueWaiting(long nowMs, bool unlimited = false)
        {
            if (unlimited) return true;
            if (!managedWaitStartedMs.TryGetValue(lockKey, out long started))
            {
                managedWaitStartedMs[lockKey] = nowMs;
                return true;
            }
            if (nowMs - started < CrossMapWaitGraceMs)
                return true;
            managedWaitStartedMs.Remove(lockKey);
            return false;
        }

        if (fieldName.StartsWith("mono.", StringComparison.Ordinal) && monoModule != null && monoLayout is { } monoMl)
        {
            if (TryRebindMonoSingletonSpec(fieldName, memSource, monoModule, monoMl, identity, editAllowed) is { } reboundSingleton)
            {
                managedWaitStartedMs.Remove(lockKey);
                return new LockLocation(
                    Target: reboundSingleton,
                    Recheck: () => ResolveCachedTargetByName(fieldName, memSource, unityPlayer, monoModule, il2cppModule, identity, editAllowed, reboundSingleton.Storage.Address));
            }
            if (!allowRefresh)
                return null;
            long nowMsMono = locks.ClockNow();
            bool isHeapBehavior = string.Equals(pin.Storage.Field.Group, "Mono 活跃实例", StringComparison.Ordinal);
            // DOTS entities resolve in O(1) via EntityStore/ChunkStore on each pulse; wait seamlessly through loading screens.
            if (monoSpecs.Any(s => s.DotsBinding != null && string.Equals(MonoLogicalFieldName(s), fieldName, StringComparison.Ordinal)))
            {
                return CanContinueWaiting(nowMsMono)
                    ? new LockLocation(Waiting: true, Message: "跨图/场景切换中，等待实体重建后自动恢复锁定…")
                    : null;
            }
            // Universal cross-map auto-rediscovery & waiting recovery for ALL Mono locks (singletons, nested objects,
            // List<T>/Dictionary<K,V> elements, active MonoBehaviours, and inventory items)!
            bool waitingMono = locks.IsWaiting(lockKey);
            if (!waitingMono || nowMsMono - lastMonoDiscoveryMs >= 250 || monoSpecs.Count == 0)
            {
                try
                {
                    var rediscoverBudget = new BoundedReader(memSource, 24 * 1048576, 6);
                    var refreshed = UnityMonoRuntimeDiscovery.Discover(rediscoverBudget, monoMl, identity, editAllowed);
                    if (refreshed.Specs.Count > 0 || refreshed.InventorySpecs is { Count: > 0 })
                    {
                        monoSpecs = [.. refreshed.Specs];
                        monoWatchedNullSlots = refreshed.WatchedNullSingletonSlots is { Count: > 0 } w ? [.. w] : [];
                        monoWatchedContainerCounts = refreshed.WatchedContainerCounts is { Count: > 0 } wc ? [.. wc] : [];
                        monoDormantSpecs = refreshed.DormantZeroSpecs is { Count: > 0 } dz ? [.. dz] : [];
                        monoInventorySpecs = refreshed.InventorySpecs is { Count: > 0 } inv ? [.. inv] : [];
                        monoSummary = refreshed.Summary;
                    }
                    lastMonoDiscoveryMs = nowMsMono;
                    var migrated = refreshed.Targets.Concat(refreshed.InventoryTargets ?? []).FirstOrDefault(t =>
                        string.Equals(t.Storage.Field.Name, fieldName, StringComparison.Ordinal)
                        && string.Equals(t.Storage.Field.Type, pin.Storage.Field.Type, StringComparison.Ordinal));
                    if (migrated != null)
                    {
                        managedWaitStartedMs.Remove(lockKey);
                        return new LockLocation(
                            Target: migrated,
                            Recheck: () => ResolveCachedTargetByName(fieldName, memSource, unityPlayer, monoModule, il2cppModule, identity, editAllowed, migrated.Storage.Address));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
                {
                    lastMonoDiscoveryMs = nowMsMono;
                }
            }
            else
            {
                var retry = ResolveCachedTargetByName(fieldName, memSource, unityPlayer, monoModule, il2cppModule, identity, editAllowed);
                if (retry != null)
                {
                    managedWaitStartedMs.Remove(lockKey);
                    return new LockLocation(
                        Target: retry,
                        Recheck: () => ResolveCachedTargetByName(fieldName, memSource, unityPlayer, monoModule, il2cppModule, identity, editAllowed, retry.Storage.Address));
                }
            }
            return CanContinueWaiting(nowMsMono, unlimited: isHeapBehavior)
                ? new LockLocation(Waiting: true, Message: "跨图/场景切换中，等待对象重建后自动恢复锁定…")
                : null;
        }

        if (fieldName.StartsWith("lua.", StringComparison.Ordinal) && loadedLua53Module != null && lua53Vm is { } liveLua && allowRefresh)
        {
            long nowMsLua = locks.ClockNow();
            bool waitingLua = locks.IsWaiting(lockKey);
            if (!waitingLua || nowMsLua - lastLua53DiscoveryMs >= 500)
            {
                var rediscoverBudget = new BoundedReader(memSource, 8 * 1048576, 4);
                var refreshed = UnityLua53RuntimeDiscovery.Discover(rediscoverBudget, liveLua, identity, editAllowed);
                lua53Specs = [.. refreshed.Specs];
                lua53InventorySpecs = [.. refreshed.InventorySpecs];
                lua53Summary = refreshed.Summary;
                lastLua53DiscoveryMs = nowMsLua;
                var migrated = refreshed.Targets.Concat(refreshed.InventoryTargets).FirstOrDefault(t =>
                    string.Equals(t.Storage.Field.Name, fieldName, StringComparison.Ordinal)
                    && (string.Equals(t.Storage.Field.Type, pin.Storage.Field.Type, StringComparison.Ordinal)
                        || (t.Storage.Field.Type is ("Float64" or "Int64") && pin.Storage.Field.Type is ("Float64" or "Int64"))));
                if (migrated != null)
                {
                    managedWaitStartedMs.Remove(lockKey);
                    return new LockLocation(
                        Target: migrated,
                        Recheck: () => ResolveCachedTargetByName(fieldName, memSource, unityPlayer, monoModule, il2cppModule, identity, editAllowed, migrated.Storage.Address));
                }
            }
            return CanContinueWaiting(nowMsLua)
                ? new LockLocation(Waiting: true, Message: "跨图/场景切换中，等待脚本对象重建后自动恢复锁定…")
                : null;
        }

        if (fieldName.StartsWith("il2cpp.", StringComparison.Ordinal) && il2cppModule != null && il2cppLayout is { } ilMl)
        {
            if (TryRebindIl2CppSingletonSpec(fieldName, memSource, il2cppModule, ilMl, identity, editAllowed) is { } reboundIl)
            {
                managedWaitStartedMs.Remove(lockKey);
                return new LockLocation(
                    Target: reboundIl,
                    Recheck: () => ResolveCachedTargetByName(fieldName, memSource, unityPlayer, monoModule, il2cppModule, identity, editAllowed, reboundIl.Storage.Address));
            }
            if (!allowRefresh)
                return null;
            long nowMsIl = locks.ClockNow();
            bool waitingIl = locks.IsWaiting(lockKey);
            if (!waitingIl || nowMsIl - lastIl2CppAutoRediscoverMs >= 1000)
            {
                try
                {
                    var rediscoverBudget = new BoundedReader(memSource, 32 * 1048576, 10);
                    var refreshed = UnityIl2CppRuntimeDiscovery.Discover(rediscoverBudget, ilMl, identity, editAllowed);
                    if (refreshed.Specs.Count > 0 || refreshed.InventorySpecs is { Count: > 0 })
                    {
                        il2cppSpecs = [.. refreshed.Specs];
                        il2cppWatchedNullSlots = refreshed.WatchedNullSingletonSlots is { Count: > 0 } w ? [.. w] : [];
                        il2cppInventorySpecs = refreshed.InventorySpecs is { Count: > 0 } inv ? [.. inv] : [];
                        il2cppSummary = refreshed.Summary;
                    }
                    lastIl2CppAutoRediscoverMs = nowMsIl;
                    var migrated = refreshed.Targets.Concat(refreshed.InventoryTargets ?? []).FirstOrDefault(t =>
                        string.Equals(t.Storage.Field.Name, fieldName, StringComparison.Ordinal)
                        && string.Equals(t.Storage.Field.Type, pin.Storage.Field.Type, StringComparison.Ordinal));
                    if (migrated != null)
                    {
                        managedWaitStartedMs.Remove(lockKey);
                        return new LockLocation(
                            Target: migrated,
                            Recheck: () => ResolveCachedTargetByName(fieldName, memSource, unityPlayer, monoModule, il2cppModule, identity, editAllowed, migrated.Storage.Address));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
                {
                    lastIl2CppAutoRediscoverMs = nowMsIl;
                }
            }
            return CanContinueWaiting(nowMsIl)
                ? new LockLocation(Waiting: true, Message: "跨图/场景切换中，等待对象重建后自动恢复锁定…")
                : null;
        }

        return null;
    }

    public EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long ticks, Exception error)
    {
        ResetState();
        return FailedSnapshot(request, budget, ticks, "Unity", error.Message, complete: false);
    }

    public void Dispose()
    {
        ResetState();
        locks.Dispose();
    }

    void ResetState()
    {
        locks.Stop();
        managedWaitStartedMs.Clear();
        loadedUnityPlayer = null;
        timeScaleLocation = null;
        timeScaleDiscoveryAttempted = false;
        loadedMonoModule = null;
        monoLayout = null;
        monoLayoutAttempted = false;
        monoSpecs.Clear();
        monoDormantSpecs.Clear();
        monoInventorySpecs.Clear();
        everHadMonoInventory = false;
        monoSummary = "";
        lastMonoAutoRediscoverMs = 0;
        loadedIl2CppModule = null;
        il2cppLayout = null;
        il2cppLayoutAttempted = false;
        il2cppSpecs.Clear();
        il2cppInventorySpecs.Clear();
        everHadIl2CppInventory = false;
        il2cppWatchedNullSlots.Clear();
        lastIl2CppAutoRediscoverMs = 0;
        il2cppSummary = "";
        loadedLua53Module = null;
        lua53Vm = null;
        lua53LocateAttempted = false;
        lua53Specs.Clear();
        lua53InventorySpecs.Clear();
        lastLua53DiscoveryMs = 0;
        lua53Summary = "";
        inProcAttempted = false;
        inProcSpecs.Clear();
        inProcRuntimeKind = UnityInProcRuntimeKind.None;
        inProcSummary = "";
        lastResolvedTargets.Clear();
        snapback.Clear();
    }

    void LoadStaticHintsOnce(string executablePath)
    {
        if (staticExecutable == executablePath) return;
        staticExecutable = executablePath;
        staticHints = [];
        try
        {
            var summary = UnityInstallationInspector.Inspect(executablePath);
            if (summary.Metadata is not { Status: UnityMetadataStatus.Parsed } meta) return;
            var ranked = UnityStaticCandidateRanker.Rank(meta, topN: 24);
            staticHints = ranked.Select(c => new EngineFieldNameHint(
                $"{c.OwnerType}::{c.FieldName}",
                c.SuggestedLabel,
                $"静态元数据候选（{c.ScalarType ?? "未解类型"}，尚未绑定运行时存储）"))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            staticHints = [];
        }
    }

    internal static long ComputeAdaptiveIncrementalCooldownMs(long lastDiscoveryDurationMs, int unchangedSweeps)
    {
        if (lastDiscoveryDurationMs < 250)
            return IncrementalDiscoveryCooldownMs;
        long baseMs = Math.Clamp(lastDiscoveryDurationMs * 8L, 12_000L, 45_000L);
        long backoffMs = Math.Min(Math.Max(unchangedSweeps, 0), 4) * 10_000L;
        return Math.Min(baseMs + backoffMs, 60_000L);
    }

    static void RecordObservedZeroFields(HashSet<ulong> zeroSet, IReadOnlyList<Godot4TrialTarget> targets)
    {
        foreach (var t in targets)
        {
            if (t.Storage.Field.Type != "Bool" && !IsNonZeroNumericValue(t.Storage.Field.Value))
                zeroSet.Add(t.Storage.Address);
        }
    }

    static bool IsNonZeroNumericValue(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
        && Math.Abs(v) > 1e-9;

    static string DetectEngineLabel(IMemorySource source)
    {
        string raw = EngineDetector.Detect(source.ExecutablePath,
            source.Modules.Select(m => string.IsNullOrWhiteSpace(m.Path) ? m.Name : m.Path));
        int idx = raw.IndexOf('（');
        return idx > 0 ? raw[..idx].Trim() : raw;
    }

    EngineSnapshot FailedSnapshot(EngineRequest request, BoundedReader budget, long ticks, string engine, string summary,
        bool complete)
    {
        return new(request.ProcessId, ticks, summary, engine, Rule, [],
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, complete,
            WriteResult: writeResultFallback(request, summary),
            LockStatus: locks.Status,
            WriteObservations: observations.ToArray(),
            WatchOnly: request.WatchOnly,
            GenericReadOnly: true,
            ReadRetryAvailable: !complete,
            FieldNameHints: staticHints);

        static EngineWriteResult? writeResultFallback(EngineRequest req, string msg)
            => req.Write != null ? new(false, false, msg + "；没有写入。") : null;
    }
}
