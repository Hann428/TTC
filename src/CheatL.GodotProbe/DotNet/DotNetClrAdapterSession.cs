// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using CheatL.Core;
using CheatL.Core.SaveFiles;

namespace CheatL.GodotProbe.DotNet;

/// <summary>
/// Unified zero-injection external .NET Runtime (CoreCLR &amp; .NET Framework x64) adapter.
/// Covers Godot 4 (.NET / C#) games, MonoGame / FNA titles, and standalone .NET x64 games via ClrMD
/// COW snapshot discovery + live pointer-chain re-dereferencing + MethodTable* Fail-Closed write/lock guards.
/// </summary>
internal sealed class DotNetClrAdapterSession : IProbeAdapter, IProbeScalarAddressResolver
{
    const string Rule = "纯外部只读 .NET (CoreCLR / Framework x64) ClrMD 快照反射与 MethodTable* 守卫";
    internal const string EngineTimeScaleFieldName = "engine.TimeScale";

    sealed record ClrFieldBinding(
        string Identity,
        string ObjectDisplayName,
        string TypeFullName,
        DotNetScalarCandidate Candidate,
        string DisplayLabel);

    readonly Godot4LockSession locks;
    readonly WriteSnapbackTracker snapback = new();
    readonly List<EngineWriteObservation> observations = [];
    readonly Dictionary<(string Identity, string Field), ClrFieldBinding> bindings = [];
    readonly Dictionary<(string Identity, string Field), DotNetInventoryItemCandidate> inventoryBindings = [];
    readonly Dictionary<(string Identity, string Field), ulong> liveAddresses = [];
    readonly Dictionary<(string Identity, string Field), long> lockWaitSinceMs = [];
    readonly Dictionary<string, int> watchedSlotRetries = new(StringComparer.Ordinal);
    readonly Func<IMemorySource, BoundedReader, DotNetClrDiscoveryResult> discover;
    readonly Func<long> clockMs;
    DotNetClrDiscoveryResult? cached;
    bool? compatible;
    bool everHadInventory;
    long lastAntiCheatInspectMs;
    const long AntiCheatPulseRecheckMs = 1_000;
    string? lastTopRichIdentity;
    int lastTopRichNumericCount;
    long lastAutoRediscoverMs;
    const long AutoRediscoverCooldownMs = 3_000;
    const long LockMigrationWaitGraceMs = 8_000;
    const int MaxWatchedSlotRetries = 2;

    // One-time cached Godot 4 native Engine.time_scale probe state (never run on non-Godot .NET games).
    bool nativeTimeScaleProbed;
    ModuleInfo? nativeTimeScaleModule;
    Godot4Table? nativeTimeScaleTable;
    Godot4Object? nativeTimeScaleEngine;
    Godot4Layout? nativeTimeScaleLayout;
    Godot4NativeCatalog? nativeTimeScaleCatalog;
    string? nativeTimeScaleOwnerIdentity;
    ulong nativeTimeScaleAddress;
    int nativeTimeScaleByteSize = 8;

    internal DotNetClrAdapterSession(
        Func<IMemorySource, BoundedReader, DotNetClrDiscoveryResult>? discoverOverride = null,
        Func<long>? clockMsOverride = null)
    {
        discover = discoverOverride ?? DotNetClrRuntimeDiscovery.Discover;
        clockMs = clockMsOverride ?? (() => Environment.TickCount64);
        locks = new(clockMs, observeWrite: (request, result) => observations.Add(new(DateTimeOffset.UtcNow, request.Identity,
            request.Field, request.Type, request.ExpectedValue, request.NewValue, result)));
    }

    internal static bool MatchesSource(IMemorySource source) => DotNetClrRuntimeDiscovery.MatchesSource(source);

    public bool TryResolveScalarAddress(string identity, string fieldName, string? storageBinding, out ulong address, out int valueSize)
    {
        address = 0;
        valueSize = 4;
        if (fieldName == EngineTimeScaleFieldName)
        {
            if (liveAddresses.TryGetValue((identity, EngineTimeScaleFieldName), out ulong liveScaleAddr) && liveScaleAddr >= 0x10000UL)
            {
                address = liveScaleAddr;
                valueSize = nativeTimeScaleByteSize;
                return true;
            }
            if (nativeTimeScaleAddress >= 0x10000UL
                && (string.IsNullOrEmpty(identity) || string.Equals(identity, nativeTimeScaleOwnerIdentity, StringComparison.Ordinal)))
            {
                address = nativeTimeScaleAddress;
                valueSize = nativeTimeScaleByteSize;
                return true;
            }
            return false;
        }
        ClrFieldBinding? b = null;
        if (!string.IsNullOrEmpty(identity))
        {
            bindings.TryGetValue((identity, fieldName), out b);
            if (b != null && !string.IsNullOrEmpty(storageBinding)
                && !string.Equals(StableStorageBinding(b.Candidate), storageBinding, StringComparison.Ordinal))
                return false;
        }
        else
        {
            // Empty-identity fallback: require a strictly unique match (honoring storageBinding when supplied).
            foreach (var candidate in bindings.Values)
            {
                if (!string.Equals(candidate.Candidate.Name, fieldName, StringComparison.Ordinal))
                    continue;
                if (!string.IsNullOrEmpty(storageBinding)
                    && !string.Equals(StableStorageBinding(candidate.Candidate), storageBinding, StringComparison.Ordinal))
                    continue;
                if (b != null) return false; // Ambiguous fallback — fail closed.
                b = candidate;
            }
        }
        if (b == null) return false;
        valueSize = b.Candidate.ByteSize;
        if (liveAddresses.TryGetValue((b.Identity, b.Candidate.Name), out ulong liveAddr) && liveAddr >= 0x10000UL)
        {
            address = liveAddr;
            return true;
        }
        if (b.Candidate.BindingKind == DotNetBindingKind.StaticScalar)
        {
            address = b.Candidate.StaticFieldAddress;
            return address >= 0x10000UL;
        }
        if (b.Candidate.BindingKind == DotNetBindingKind.DirectHeapObject)
        {
            address = b.Candidate.DirectObjectAddress + (ulong)b.Candidate.LeafFieldOffset;
            return address >= 0x10000UL;
        }
        return false;
    }

    public EngineSnapshot Handle(IMemorySource source, BoundedReader budget, EngineRequest request)
    {
        observations.Clear();
        long ticks = source.StartTicks;
        EngineLockStatus? lockReply = null;
        if (request.Lock is { Action: "disable" or "remove" } release)
        {
            if (string.IsNullOrEmpty(release.Identity) && string.IsNullOrEmpty(release.Field))
                lockWaitSinceMs.Clear();
            else
                lockWaitSinceMs.Remove((release.Identity, release.Field));
            lockReply = locks.Handle(source, ticks, release, _ => null);
        }

        if (request.Rediscover)
        {
            lockReply = locks.Stop("已重新识别 .NET 托管对象，锁定已解除。");
            cached = null;
            bindings.Clear();
            inventoryBindings.Clear();
            liveAddresses.Clear();
            lockWaitSinceMs.Clear();
            watchedSlotRetries.Clear();
            snapback.Clear();
            lastTopRichIdentity = "";
            lastTopRichNumericCount = 0;
            everHadInventory = false;
            ResetNativeTimeScaleProbe();
        }
        if (request.WatchOnly)
        {
            lockReply = locks.Stop("仅观察，锁定已解除。");
            lockWaitSinceMs.Clear();
        }
        if (request.Write != null && request.Lock != null)
            return Snapshot(request, budget, ticks, EngineLabel(cached?.InstallInfo), "一次只能执行一种修改操作。", [], complete: false,
                writeResult: new(false, false, "一次只能执行一种修改操作；没有写入。"), lockReply: lockReply);

        bool targetedHint = !string.IsNullOrWhiteSpace(request.TargetValueHint);
        bool justDiscovered = cached == null || targetedHint;
        if (justDiscovered)
        {
            if (targetedHint)
            {
                var targeted = discover == DotNetClrRuntimeDiscovery.Discover
                    ? DotNetClrRuntimeDiscovery.Discover(source, budget, request.TargetValueHint)
                    : discover(source, budget);
                var preservedBindings = CaptureActiveLockBindings();
                cached = targeted;
                bindings.Clear();
                inventoryBindings.Clear();
                liveAddresses.Clear();
                SyncBindings(source, cached);
                RestoreOrMigrateActiveLockBindings(source, preservedBindings);
            }
            else
            {
                cached = discover(source, budget);
            }
            lastAutoRediscoverMs = clockMs();
        }
        SyncBindings(source, cached!);
        EnsureNativeTimeScaleProbed(source, cached!.InstallInfo);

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
        {
            writeResult = request.Rediscover || justDiscovered
                ? new(false, false, "应用及锁定需要现有已展示会话；没有写入。")
                : ApplyWrite(source, write, compatible == true);
        }

        if (request.Lock is { Action: "enable" or "pulse" } activeLock)
        {
            if (activeLock.Action == "enable")
                lockWaitSinceMs.Remove((activeLock.Identity, activeLock.Field));
            lockReply = request.Rediscover || justDiscovered
                ? locks.Stop("应用及锁定需要现有已展示会话，锁定已解除。")
                : compatible == true
                    ? locks.HandlePinned(source, ticks, activeLock,
                        pin => ResolveLockTarget(source, pin.Identity, pin.Storage.Field.Name),
                        follow: (pin, allowRefresh) => FollowClrLock(source, pin, allowRefresh))
                    : locks.Stop("检测到反作弊组件，写入与锁定不可用。");
            if (compatible == true && activeLock.Action == "pulse" && lockReply is { Active: true, Entries.Count: > 0 })
                SyncLockedSiblingMirrors(source, lockReply.Entries);
        }

        string label = EngineLabel(cached!.InstallInfo);
        if (request.LockPulseOnly && request.Lock is { Action: "pulse" } && lockReply != null)
        {
            return Snapshot(request, budget, ticks, label, lockReply.Message, [], complete: true,
                lockReply: lockReply, singleTrial: compatible == true, lockPulseOnly: true);
        }

        var activeLocksByIdentity = CollectActiveLocksByIdentity(lockReply ?? locks.Status);
        var players = BuildPlayers(source, cached, compatible == true, activeLocksByIdentity);

        // Automatic debounced rediscovery on Main Menu -> Gameplay transition (no rich numeric objects yet),
        // when a previously live rich gameplay object disappears mid-game (scene/room/combat reload),
        // when any active lock is Waiting for scene migration, or when a watched null child slot activates.
        string? activatedWatchedSlotKey = null;
        if (!justDiscovered && !request.WatchOnly && !request.Rediscover && request.Write == null
            && (request.Lock == null || request.Lock.Action == "pulse")
            && string.IsNullOrEmpty(cached.Diagnostic)
            && (request.IncrementalDiscovery || ShouldAutoRediscover(players)
                || HasInventoryChanged(source, cached, players, request.ReadInventory)
                || TryFindActivatedWatchedNullSlot(source, cached, out activatedWatchedSlotKey)))
        {
            long nowMs = clockMs();
            if (nowMs - lastAutoRediscoverMs >= AutoRediscoverCooldownMs)
            {
                lastAutoRediscoverMs = nowMs;
                if (!string.IsNullOrEmpty(activatedWatchedSlotKey))
                    watchedSlotRetries[activatedWatchedSlotKey] = watchedSlotRetries.GetValueOrDefault(activatedWatchedSlotKey) + 1;
                var refreshed = discover(source, budget);
                if (refreshed.Objects.Count > 0 || (refreshed.InventoryItems?.Count ?? 0) > 0)
                {
                    var preservedBindings = CaptureActiveLockBindings();
                    cached = refreshed;
                    bindings.Clear();
                    inventoryBindings.Clear();
                    liveAddresses.Clear();
                    SyncBindings(source, cached);
                    RestoreOrMigrateActiveLockBindings(source, preservedBindings);
                    players = BuildPlayers(source, cached, compatible == true, activeLocksByIdentity);
                }
                lastTopRichIdentity = "";
                lastTopRichNumericCount = 0;
            }
        }
        UpdateTopRichTracking(players);
        bool hasAny = players.Any(p => p.Fields.Count > 0);
        long visited = Math.Max(1L, cached.ScannedStaticRoots + cached.ScannedHandles + cached.ScannedHeapObjects);
        var discovery = new EngineDiscoveryProgress(visited, visited, CompletedSweeps: 1, CollectedObjects: players.Count, Targeted: false);

        string verSuffix = !string.IsNullOrEmpty(cached.InstallInfo.RuntimeVersion)
            ? $" {cached.InstallInfo.RuntimeVersion}" : "";
        string snapMode = cached.UsedPssSnapshot ? "COW快照" : "只读附着";
        string status = !string.IsNullOrEmpty(cached.Diagnostic)
            ? cached.Diagnostic
            : hasAny
                ? $"{label}{verSuffix}（ClrMD {snapMode}）已实时识别 {players.Count} 个托管对象（扫描 {cached.ScannedModules} 个业务程序集、{cached.ScannedStaticRoots} 个静态根、{cached.ScannedHandles} 个 GCHandle）。"
                : $"{label}{verSuffix} 暂未发现活体玩法属性（可能仍在主菜单）；可进局后点击「重新识别」，或使用类 CE / 存档修改。";

        return Snapshot(request, budget, ticks, label, status, players, complete: true, writeResult: writeResult,
            lockReply: lockReply ?? locks.Status, singleTrial: hasAny && compatible == true, discovery: discovery);
    }

    public EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long ticks, Exception error)
    {
        var lockReply = locks.Stop(".NET 托管读取异常，已解除锁定。");
        string label = EngineLabel(cached?.InstallInfo);
        cached = null;
        bindings.Clear();
        inventoryBindings.Clear();
        liveAddresses.Clear();
        lockWaitSinceMs.Clear();
        watchedSlotRetries.Clear();
        snapback.Clear();
        lastTopRichIdentity = "";
        lastTopRichNumericCount = 0;
        everHadInventory = false;
        ResetNativeTimeScaleProbe();
        return Snapshot(request, budget, ticks, label, error.Message, [], complete: false,
            writeResult: request.Write != null ? new(false, false, error.Message + "；没有写入。") : null,
            lockReply: lockReply);
    }

    public void Dispose()
    {
        locks.Stop("会话已释放。");
        locks.Dispose();
        lockWaitSinceMs.Clear();
    }

    void SyncBindings(IMemorySource source, DotNetClrDiscoveryResult result)
    {
        if (bindings.Count > 0) return;
        foreach (var obj in result.Objects)
        {
            foreach (var f in obj.Fields)
            {
                string label = FriendlyLabel(f.SourceName, f.LabelPrefix);
                bindings[(obj.Identity, f.Name)] = new ClrFieldBinding(obj.Identity, obj.DisplayName, obj.TypeFullName, f, label);
            }
        }
        if (result.InventoryItems is { Count: > 0 } invItems)
        {
            string invIdentity = $"{source.StartTicks}:clr:inventory";
            foreach (var item in invItems)
            {
                bindings[(invIdentity, item.LogicalName)] = new ClrFieldBinding(
                    invIdentity, "托管背包/仓库", "ClrInventory", item.QuantityCandidate, item.DisplayName);
                inventoryBindings[(invIdentity, item.LogicalName)] = item;
            }
        }
    }

    Dictionary<(string Identity, string Field), ClrFieldBinding> CaptureActiveLockBindings()
    {
        var preserved = new Dictionary<(string Identity, string Field), ClrFieldBinding>();
        if (locks.Status.Entries is not { Count: > 0 } entries) return preserved;
        foreach (var entry in entries)
        {
            if (!entry.Active && !entry.Prepared) continue;
            var key = (entry.Identity, entry.Field);
            if (bindings.TryGetValue(key, out var existing))
                preserved[key] = existing;
        }
        return preserved;
    }

    void RestoreOrMigrateActiveLockBindings(
        IMemorySource source,
        Dictionary<(string Identity, string Field), ClrFieldBinding> preserved)
    {
        foreach (var (key, oldBinding) in preserved)
        {
            if (bindings.ContainsKey(key)) continue;
            if (oldBinding.Candidate.BindingKind == DotNetBindingKind.DirectHeapObject)
            {
                // Unrooted DirectHeapObject must never migrate onto another heap instance.
                bindings[key] = oldBinding;
                continue;
            }
            var replacement = FindReplacementBinding(source, oldBinding.TypeFullName, oldBinding.Candidate.Name);
            bindings[key] = replacement != null
                ? replacement with { Identity = key.Identity }
                : oldBinding;
        }
    }

    ClrFieldBinding? FindReplacementBinding(IMemorySource source, string typeFullName, string fieldName)
    {
        // First count ALL rooted candidates of the same (TypeFullName, FieldName), regardless of whether they currently resolve.
        // If >1 sibling exists in bindings, fail closed so an unresolvable original instance never migrates onto a surviving sibling.
        ClrFieldBinding? singleCandidate = null;
        foreach (var candidate in bindings.Values)
        {
            if (candidate.Candidate.BindingKind == DotNetBindingKind.DirectHeapObject) continue;
            if (!string.Equals(candidate.TypeFullName, typeFullName, StringComparison.Ordinal)) continue;
            if (!string.Equals(candidate.Candidate.Name, fieldName, StringComparison.Ordinal)) continue;
            if (singleCandidate != null)
                return null;
            singleCandidate = candidate;
        }
        if (singleCandidate == null) return null;
        return TryResolveFieldLive(source, singleCandidate.Candidate, out _, out _) ? singleCandidate : null;
    }

    LockLocation? FollowClrLock(IMemorySource source, Godot4TrialTarget pin, bool allowRefresh)
    {
        string fieldName = pin.Storage.Field.Name;
        if (fieldName == EngineTimeScaleFieldName)
        {
            var nextScale = TryResolveNativeTimeScaleTarget(source, pin.Identity, allowWrite: compatible == true);
            return nextScale != null ? new LockLocation(Target: nextScale) : null;
        }
        var key = (pin.Identity, fieldName);
        if (ResolveLockTarget(source, pin.Identity, fieldName) is { } next)
        {
            lockWaitSinceMs.Remove(key);
            return new LockLocation(Target: next);
        }

        if (!bindings.TryGetValue(key, out var prevBinding))
            return null;

        // Unrooted DirectHeapObject whose MethodTable* mutated must fail closed immediately BEFORE migration (GC reuse protection).
        if (prevBinding.Candidate.BindingKind == DotNetBindingKind.DirectHeapObject)
            return null;

        // Try re-resolving on updated bindings by (TypeFullName, FieldName) after a scene reload / object recreation
        // only when there is a strictly unique live rooted replacement.
        if (FindReplacementBinding(source, prevBinding.TypeFullName, prevBinding.Candidate.Name) is { } repl)
        {
            bindings[key] = repl with { Identity = pin.Identity };
            if (ResolveLockTarget(source, pin.Identity, fieldName) is { } migrated)
            {
                lockWaitSinceMs.Remove(key);
                return new LockLocation(
                    Target: migrated,
                    Recheck: () => ResolveLockTarget(source, pin.Identity, fieldName));
            }
        }

        if (!allowRefresh)
            return new LockLocation(Target: null);

        // Rooted GCHandle / static singleton temporarily null during scene reload: hold briefly in Waiting
        // instead of killing locks on 8ms pulses before auto-rediscovery completes.
        long nowMs = clockMs();
        if (!lockWaitSinceMs.TryGetValue(key, out long sinceMs))
        {
            lockWaitSinceMs[key] = nowMs;
            sinceMs = nowMs;
        }
        if (nowMs - sinceMs <= LockMigrationWaitGraceMs)
            return new LockLocation(Waiting: true, Message: "场景/对象切换中，等待 .NET 托管对象重建后自动恢复锁定…");

        lockWaitSinceMs.Remove(key);
        return null;
    }

    static Dictionary<string, HashSet<string>> CollectActiveLocksByIdentity(EngineLockStatus status)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (status.Entries is not { Count: > 0 } entries) return map;
        foreach (var entry in entries)
        {
            if (!entry.Active) continue;
            if (!map.TryGetValue(entry.Identity, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                map[entry.Identity] = set;
            }
            set.Add(entry.Field);
        }
        return map;
    }

    bool ShouldAutoRediscover(IReadOnlyList<EnginePlayer> livePlayers)
    {
        if (locks.Status.Entries?.Any(static e => e.Active && e.Waiting) == true)
            return true;
        int bestNumeric = livePlayers.Count == 0
            ? 0
            : livePlayers.Max(p => p.Fields.Count(f => f.Type != "Bool" && f.Name != EngineTimeScaleFieldName));
        if (bestNumeric < 4)
            return true;
        if (lastTopRichNumericCount < 4 || string.IsNullOrEmpty(lastTopRichIdentity))
            return false;
        var prevTop = livePlayers.FirstOrDefault(p => p.Identity == lastTopRichIdentity);
        if (prevTop == null) return true;
        int prevTopNumeric = prevTop.Fields.Count(f => f.Type != "Bool" && f.Name != EngineTimeScaleFieldName);
        if (prevTopNumeric < 2) return true;
        return false;
    }

    bool HasInventoryChanged(IMemorySource source, DotNetClrDiscoveryResult result, IReadOnlyList<EnginePlayer> livePlayers, bool readInventory)
    {
        if (result.WatchedInventoryCounters is { Count: > 0 } counters)
        {
            foreach (var counter in counters)
            {
                if (!TryResolveFieldLive(source, counter.CounterCandidate, out ulong cAddr, out _))
                    return true;
                if (!TryReadScalarText(source, cAddr, counter.CounterCandidate.ValueType, counter.CounterCandidate.ByteSize, out string cText, out _)
                    || !long.TryParse(cText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long liveVal)
                    || liveVal != counter.ExpectedValue)
                    return true;
            }
        }
        int expectedInv = result.InventoryItems?.Count ?? 0;
        int liveInv = livePlayers.FirstOrDefault(p => p.Identity.EndsWith(":inventory", StringComparison.Ordinal))?.Fields.Count ?? 0;
        if (expectedInv > 0 && liveInv < expectedInv)
            return true;
        if ((everHadInventory || readInventory) && liveInv == 0 && expectedInv == 0)
            return true;
        return false;
    }

    bool TryFindActivatedWatchedNullSlot(IMemorySource source, DotNetClrDiscoveryResult result, out string? slotKey)
    {
        slotKey = null;
        if (result.WatchedNullChildSlots is not { Count: > 0 } slots)
            return false;
        int checkedCount = 0;
        foreach (var slot in slots)
        {
            if (++checkedCount > DotNetClrRuntimeDiscovery.MaxWatchedNullSlots) break;
            if (watchedSlotRetries.GetValueOrDefault(slot.SlotKey) >= MaxWatchedSlotRetries)
                continue;
            if (TryReadWatchedNullSlotPointer(source, slot, out ulong livePtr)
                && DotNetClrRuntimeDiscovery.IsValidManagedPointer(livePtr))
            {
                slotKey = slot.SlotKey;
                return true;
            }
        }
        return false;
    }

    internal static bool TryReadWatchedNullSlotPointer(IMemorySource source, DotNetWatchedNullSlot slot, out ulong livePtr)
    {
        livePtr = 0;
        if (slot.BindingKind == DotNetBindingKind.StaticScalar)
        {
            return DotNetClrRuntimeDiscovery.IsValidManagedPointer(slot.RootSlotAddress)
                && DotNetClrRuntimeDiscovery.TryReadLiveU64(source, slot.RootSlotAddress, out livePtr);
        }

        if (slot.BindingKind == DotNetBindingKind.DirectHeapObject)
        {
            if (!DotNetClrRuntimeDiscovery.IsValidManagedPointer(slot.DirectObjectAddress)
                || slot.ExpectedMethodTable == 0 || slot.FieldOffset < 0)
                return false;
            if (!DotNetClrRuntimeDiscovery.TryReadLiveU64(source, slot.DirectObjectAddress, out ulong liveMt)
                || liveMt != slot.ExpectedMethodTable)
                return false;
            return DotNetClrRuntimeDiscovery.TryReadLiveU64(source, slot.DirectObjectAddress + (ulong)slot.FieldOffset, out livePtr);
        }

        if (!DotNetClrRuntimeDiscovery.IsValidManagedPointer(slot.RootSlotAddress) || slot.FieldOffset < 0)
            return false;
        if (!DotNetClrRuntimeDiscovery.TryReadLiveU64(source, slot.RootSlotAddress, out ulong curPtr)
            || !DotNetClrRuntimeDiscovery.IsValidManagedPointer(curPtr))
            return false;

        for (int i = 0; i < slot.ParentChain.Count; i++)
        {
            var hop = slot.ParentChain[i];
            if (!DotNetClrRuntimeDiscovery.TryReadLiveU64(source, curPtr, out ulong liveMt)
                || liveMt != hop.ExpectedMethodTable)
                return false;
            if (hop.MinArrayLength > 0)
            {
                byte[] lenBuf = new byte[4];
                if (!source.Read(curPtr + 8UL, lenBuf, 4)) return false;
                int liveLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                if (liveLen < hop.MinArrayLength) return false;
            }
            if (hop.NextFieldOffset >= 0)
            {
                if (!DotNetClrRuntimeDiscovery.TryReadLiveU64(source, curPtr + (ulong)hop.NextFieldOffset, out ulong nextPtr)
                    || !DotNetClrRuntimeDiscovery.IsValidManagedPointer(nextPtr))
                    return false;
                curPtr = nextPtr;
            }
        }

        if (slot.ExpectedMethodTable != 0)
        {
            if (!DotNetClrRuntimeDiscovery.TryReadLiveU64(source, curPtr, out ulong ownerMt)
                || ownerMt != slot.ExpectedMethodTable)
                return false;
        }

        return DotNetClrRuntimeDiscovery.TryReadLiveU64(source, curPtr + (ulong)slot.FieldOffset, out livePtr);
    }

    void UpdateTopRichTracking(IReadOnlyList<EnginePlayer> livePlayers)
    {
        var nonInv = livePlayers.Where(p => !p.Identity.EndsWith(":inventory", StringComparison.Ordinal)).ToArray();
        if (nonInv.Length == 0) return;
        var best = nonInv
            .Select(p => (Player: p, Numeric: p.Fields.Count(f => f.Type != "Bool" && f.Name != EngineTimeScaleFieldName)))
            .OrderByDescending(x => x.Numeric)
            .First();
        if (best.Numeric >= 4)
        {
            lastTopRichIdentity = best.Player.Identity;
            lastTopRichNumericCount = best.Numeric;
        }
    }

    void ResetNativeTimeScaleProbe()
    {
        nativeTimeScaleProbed = false;
        nativeTimeScaleModule = null;
        nativeTimeScaleTable = null;
        nativeTimeScaleEngine = null;
        nativeTimeScaleLayout = null;
        nativeTimeScaleCatalog = null;
        nativeTimeScaleOwnerIdentity = null;
        nativeTimeScaleAddress = 0;
        nativeTimeScaleByteSize = 8;
    }

    void EnsureNativeTimeScaleProbed(IMemorySource source, DotNetClrInstallInfo install)
    {
        if (nativeTimeScaleProbed) return;
        nativeTimeScaleProbed = true;

        // Strictly gate on Godot 4 (.NET): never probe Godot native ObjectDB on MonoGame/FNA or generic .NET games.
        if (!install.IsGodot4DotNet || install.IsMonoGameOrFna || source.Modules.Count == 0)
            return;

        try
        {
            var module = source.Modules[0];
            var probeBudget = new BoundedReader(source, maximumBytes: 32L * 1048576, maximumSeconds: 2.0);
            var layout = new Godot4Layout();
            var catalog = new Godot4NativeCatalog();
            var reader = new Godot4Reader(probeBudget, module, layout, catalog);
            var table = reader.FindTable();
            reader.DiscoverNativeClasses();

            uint maxScanSlots = Math.Min(table.Maximum, 8192u);
            Godot4Object? foundEngine = null;
            probeBudget.ReadWithin(4L * 1048576, 1.0, () =>
            {
                for (uint cursor = 0; cursor < maxScanSlots && foundEngine == null; cursor += 256u)
                {
                    uint block = Math.Min(256u, maxScanSlots - cursor);
                    foreach (var entry in reader.Slots(table, cursor, block))
                    {
                        var record = reader.Inspect(table, entry.Id, entry.Object);
                        if (record?.ScriptPath == "native://Engine")
                        {
                            foundEngine = record;
                            break;
                        }
                    }
                }
                return true;
            });

            if (foundEngine != null && reader.NativeEngineTimeScale(table, foundEngine, out _) != null)
            {
                nativeTimeScaleModule = module;
                nativeTimeScaleTable = table;
                nativeTimeScaleEngine = foundEngine;
                nativeTimeScaleLayout = layout;
                nativeTimeScaleCatalog = catalog;
            }
        }
        catch
        {
            // Fail-safe silent degradation: any native probe error must never disrupt ClrMD discovery.
            nativeTimeScaleModule = null;
            nativeTimeScaleTable = null;
            nativeTimeScaleEngine = null;
            nativeTimeScaleLayout = null;
            nativeTimeScaleCatalog = null;
        }
    }

    Godot4TrialTarget? TryResolveNativeTimeScaleTarget(IMemorySource source, string ownerIdentity, bool allowWrite)
    {
        if (nativeTimeScaleModule == null || nativeTimeScaleTable == null
            || nativeTimeScaleEngine == null || nativeTimeScaleCatalog == null)
            return null;

        try
        {
            var rb = new BoundedReader(source, maximumBytes: 1L * 1048576, maximumSeconds: 0.5);
            var reader = new Godot4Reader(rb, nativeTimeScaleModule, nativeTimeScaleLayout, nativeTimeScaleCatalog);
            var refreshedTable = reader.RefreshTable(nativeTimeScaleTable);
            nativeTimeScaleTable = refreshedTable;
            var freshEngine = reader.ById(refreshedTable, nativeTimeScaleEngine.Id);
            if (freshEngine == null || freshEngine.Id != nativeTimeScaleEngine.Id
                || freshEngine.Address != nativeTimeScaleEngine.Address
                || freshEngine.ScriptPath != "native://Engine")
                return null;

            if (reader.NativeEngineTimeScale(refreshedTable, freshEngine, out var guards) is not { } scaleStorage)
                return null;

            var guarded = scaleStorage with { ContextGuards = guards };
            var target = new Godot4TrialTarget(
                ownerIdentity,
                $"direct:engine_timescale:{freshEngine.Id}:{freshEngine.Address}:{scaleStorage.Field.Type}",
                guarded,
                0.001, 10000.0, false);
            bool hasSnap = snapback.HasSnapback(ownerIdentity, EngineTimeScaleFieldName);
            var field = scaleStorage.Field with
            {
                CanTrialWrite = allowWrite,
                CanLock = allowWrite,
                LiveLockTarget = true,
                ShowInQuickPanel = true,
                ObservedSnapback = hasSnap,
                RevertProne = hasSnap,
                StorageBinding = Godot4Trial.StorageBinding(target)
            };
            nativeTimeScaleOwnerIdentity = ownerIdentity;
            nativeTimeScaleAddress = target.Storage.Address;
            nativeTimeScaleByteSize = target.Storage.Bytes.Length;
            liveAddresses[(ownerIdentity, EngineTimeScaleFieldName)] = target.Storage.Address;
            return target with { Storage = guarded with { Field = field } };
        }
        catch
        {
            return null;
        }
    }

    IReadOnlyList<EnginePlayer> BuildPlayers(
        IMemorySource source,
        DotNetClrDiscoveryResult result,
        bool allowWrite,
        Dictionary<string, HashSet<string>> activeLocksByIdentity)
    {
        var ranked = new List<(EnginePlayer Player, int NumericCount, int ObjectScore)>(result.Objects.Count);

        foreach (var obj in result.Objects)
        {
            var fields = new List<EngineAttribute>(obj.Fields.Count);
            foreach (var c in obj.Fields)
            {
                if (!TryResolveFieldLive(source, c, out ulong fieldAddr, out _)) continue;
                liveAddresses[(obj.Identity, c.Name)] = fieldAddr;
                if (!TryReadScalarText(source, fieldAddr, c.ValueType, c.ByteSize, out string valueText, out _)) continue;

                string label = bindings.TryGetValue((obj.Identity, c.Name), out var b)
                    ? b.DisplayLabel : FriendlyLabel(c.SourceName, c.LabelPrefix);
                bool hasSnap = snapback.HasSnapback(obj.Identity, c.Name);
                string gcNote = c.BindingKind == DotNetBindingKind.DirectHeapObject
                    ? "MethodTable* 守卫" : "GC 重定位自动追踪";
                string stableBinding = StableStorageBinding(c);
                bool isBuiltInToggle = DotNetClrRuntimeDiscovery.IsBuiltInGameplayToggleField(c.SourceName, obj.TypeFullName, c.ValueType)
                    || DotNetClrRuntimeDiscovery.IsBuiltInGameplayToggleField(c.SourceName, c.LabelPrefix, c.ValueType);
                int rank = 0;
                if (isBuiltInToggle)
                    rank = Math.Max(rank, 18);

                bool isHoveredOrSelected = c.OriginTag.StartsWith("当前悬停/选中", StringComparison.Ordinal);
                bool isEnemyScoped = !isHoveredOrSelected && (c.Name.Contains(".Enemy.", StringComparison.OrdinalIgnoreCase)
                    || c.Name.Contains(".Enemies.", StringComparison.OrdinalIgnoreCase)
                    || c.Name.Contains(".Monster.", StringComparison.OrdinalIgnoreCase)
                    || c.Name.Contains(".Boss.", StringComparison.OrdinalIgnoreCase));
                string srcToken = EngineFieldNames.GameplayToken(c.SourceName);
                bool isCoreResource = !isEnemyScoped && (EngineFieldNames.ResourceClueForPath(c.Name) != null
                    || EngineFieldNames.ResourceClueForPath(c.SourceName) != null
                    || EngineFieldNames.IsCurrentHealth(srcToken)
                    || EngineFieldNames.IsMoney(srcToken)
                    || srcToken is ("timeofday" or "gametimeinterval" or "daytime" or "stress" or "radiation" or "suitenergy" or "fuel" or "carbattery" or "oxygen" or "torchlight"));
                fields.Add(new EngineAttribute(
                    Name: c.Name,
                    Value: valueText,
                    Type: c.ValueType,
                    Label: label,
                    Note: isBuiltInToggle
                        ? "推测：游戏内置开关（待实机确认）"
                        : $".NET {c.OriginTag} ({c.ValueType} · {gcNote}) · {obj.DisplayName}",
                    CanTrialWrite: allowWrite,
                    SourceName: c.SourceName,
                    Group: isHoveredOrSelected ? "当前选中对象" : isBuiltInToggle || isCoreResource ? "核心状态" : isEnemyScoped ? "次要" : c.FieldScore >= 20 ? "主要" : "",
                    EditScope: isBuiltInToggle ? "游戏开关" : "",
                    EvidenceRank: isHoveredOrSelected ? Math.Max(rank, 16) : rank,
                    CanLock: allowWrite)
                {
                    StorageBinding = stableBinding,
                    EditScale = c.EditScale,
                    LiveLockTarget = c.ValueType != "Bool",
                    ShowInQuickPanel = isBuiltInToggle || isHoveredOrSelected,
                    ObservedSnapback = hasSnap,
                    RevertProne = hasSnap
                });
            }

            if (fields.Count == 0) continue;
            int numericCount = fields.Count(f => f.Type != "Bool");
            string rootTag = obj.RootKind == DotNetBindingKind.DirectHeapObject ? "托管堆对象" : "托管根对象";
            activeLocksByIdentity.TryGetValue(obj.Identity, out var lockedFields);
            var ep = new EnginePlayer(obj.Identity, 0, snapback.Annotate(obj.Identity, fields.ToArray(), lockedFields),
                obj.DisplayName, $".NET {rootTag} · {fields.Count} 项活体属性");
            ranked.Add((ep, numericCount, obj.ObjectScore));
        }

        // Always keep live multi-numeric gameplay objects ahead of Bool-only flag bags.
        var ordered = ranked
            .OrderByDescending(x => x.NumericCount > 0 ? 1 : 0)
            .ThenByDescending(x => x.ObjectScore)
            .ThenByDescending(x => x.NumericCount)
            .Select((x, idx) => x.Player with { Slot = idx + 1 })
            .ToArray();

        if (ordered.Length > 0 && nativeTimeScaleEngine != null)
        {
            var primary = ordered[0];
            if (TryResolveNativeTimeScaleTarget(source, primary.Identity, allowWrite) is { } scaleTarget)
            {
                activeLocksByIdentity.TryGetValue(primary.Identity, out var primaryLocked);
                var annotatedScale = snapback.Annotate(primary.Identity, [scaleTarget.Storage.Field], primaryLocked);
                ordered[0] = primary with { Fields = [annotatedScale[0], .. primary.Fields] };
            }
        }
        // Enforce a hard total serialized field budget across returned objects so IPC replies stay well below 1 MiB.
        const int MaxTotalSerializedFields = 520;
        const int MaxSecondaryObjectFields = 48;
        int totalFieldsBudget = MaxTotalSerializedFields;
        var bounded = new List<EnginePlayer>(ordered.Length);
        for (int i = 0; i < ordered.Length && totalFieldsBudget > 0; i++)
        {
            var p = ordered[i];
            int cap = i == 0 ? Math.Min(DotNetClrRuntimeDiscovery.MaxFieldsPerObject + 1, totalFieldsBudget)
                : Math.Min(MaxSecondaryObjectFields, totalFieldsBudget);
            if (p.Fields.Count > cap)
                p = p with { Fields = p.Fields.Take(cap).ToArray() };
            bounded.Add(p);
            totalFieldsBudget -= p.Fields.Count;
        }

        if (result.InventoryItems is { Count: > 0 } invItems)
        {
            string invIdentity = $"{source.StartTicks}:clr:inventory";
            var invFields = new List<EngineAttribute>(invItems.Count);
            foreach (var item in invItems)
            {
                var c = item.QuantityCandidate;
                if (!TryResolveFieldLive(source, c, out ulong itemAddr, out _)) continue;
                liveAddresses[(invIdentity, item.LogicalName)] = itemAddr;
                if (!TryReadScalarText(source, itemAddr, c.ValueType, c.ByteSize, out string valText, out _)) continue;
                if (!double.TryParse(valText, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)
                    || !double.IsFinite(dv) || dv < 0d || dv > 999_999_999d)
                    continue;
                bool hasSnap = snapback.HasSnapback(invIdentity, item.LogicalName);
                string mirrorNote = item.SyncMirrorCandidates.Count > 0 ? " · 联动缓存同步" : "";
                invFields.Add(new EngineAttribute(
                    Name: item.LogicalName,
                    Value: valText,
                    Type: c.ValueType,
                    Label: item.DisplayName,
                    Note: $".NET 活体背包/仓库条目（{item.SourceDetail} · MethodTable* 与物品引用守卫{mirrorNote}）",
                    CanTrialWrite: allowWrite,
                    SourceName: item.DisplayName,
                    Group: item.GroupLabel,
                    EditScope: allowWrite ? "源头属性" : "",
                    EvidenceRank: item.EvidenceRank,
                    CanLock: allowWrite)
                {
                    StorageBinding = StableStorageBinding(c),
                    LiveLockTarget = allowWrite,
                    ShowInQuickPanel = true,
                    ObservedSnapback = hasSnap,
                    RevertProne = hasSnap,
                    Structure = new AttributeStructure(OwnerClassToken: "clrbag", Topology: "inventory_item", StorageKind: c.ValueType)
                });
            }
            if (invFields.Count > 0)
            {
                everHadInventory = true;
                activeLocksByIdentity.TryGetValue(invIdentity, out var invLocked);
                bounded.Add(new EnginePlayer(
                    invIdentity,
                    bounded.Count + 1,
                    snapback.Annotate(invIdentity, invFields.ToArray(), invLocked),
                    $"托管背包/仓库 ({invFields.Count} 项)",
                    $".NET 活体背包/仓库 · {invFields.Count} 件持有道具"));
            }
        }
        return bounded.ToArray();
    }

    EngineWriteResult ApplyWrite(IMemorySource source, EngineWriteRequest write, bool allowWrite)
    {
        if (!allowWrite)
            return new(false, false, "当前进程未通过安全预检，拒绝写入。");
        if (!write.UserInitiated && !write.GamePaused)
            return new(false, false, "缺少显式手动操作或暂停授权，拒绝写入。");
        if (!source.IsAlive || write.StartTicks <= 0 || write.StartTicks != source.StartTicks)
            return new(false, false, "目标进程会话已变化或已退出，拒绝写入。");
        if (write.Field == EngineTimeScaleFieldName)
            return ApplyNativeTimeScaleWrite(source, write);
        if (!bindings.TryGetValue((write.Identity, write.Field), out var binding))
            return new(false, false, "未找到该字段的 .NET 托管绑定，请重新识别。");

        var c = binding.Candidate;
        if (!string.Equals(write.Type, c.ValueType, StringComparison.Ordinal))
            return new(false, false, $"字段类型不匹配（请求 {write.Type}，实际 {c.ValueType}），拒绝写入。");
        string stableBinding = StableStorageBinding(c);
        if (!string.IsNullOrEmpty(write.StorageBinding) && !string.Equals(write.StorageBinding, stableBinding, StringComparison.Ordinal))
            return new(false, false, "字段存储绑定已变化，请核对当前读数后重新应用。");

        if (!TryResolveFieldLive(source, c, out ulong fieldAddr, out _))
            return new(false, false, "目标 .NET 托管对象已释放、被 GC 移动或 MethodTable* 校验失效，已出于安全拦截写入，请重新识别。");

        if (ResolveLockTarget(source, write.Identity, write.Field) is { } lockProbe && locks.Conflicts(lockProbe))
            return new(false, false, "请先解除重叠锁定，再应用目标值；没有写入。");

        if (!TryReadScalarText(source, fieldAddr, c.ValueType, c.ByteSize, out string currentText, out _))
            return new(false, false, "无法读取目标托管字段内存。");

        bool isBool = c.ValueType == "Bool";
        bool isFloat = c.ValueType is "Float32" or "Float64";
        bool allowLiveLockDrift = write.PreparingLock && write.UserInitiated;
        bool allowLiveTickDrift = write.UserInitiated && !isBool
            && Godot4Trial.IsLiveTickDrift(write.ExpectedValue, currentText);
        if (!allowLiveLockDrift && !allowLiveTickDrift && !ValuesMatch(currentText, write.ExpectedValue, isBool, isFloat))
            return new(false, false, $"当前实读值已变为 {currentText}（与预期 {write.ExpectedValue} 不符），已取消写入。", ObservedValue: currentText);

        if (!TryEncodeTarget(write.NewValue, c.ValueType, out byte[] toWrite, out double targetNum))
            return new(false, false, "请输入有效的数值。", ObservedValue: currentText);
        if (c.NonNegativeOnly && targetNum < 0)
            return new(false, false, "该十进制/定点字段仅允许写入非负数值，已安全拦截。", ObservedValue: currentText);
        if (c.ForbidInt32MinValue && c.ValueType == "Int32" && targetNum <= int.MinValue)
            return new(false, false, "该大整数内联字段不支持写入最小哨兵值，已安全拦截。", ObservedValue: currentText);

        locks.BeginTrial(write);

        // Final re-check of MethodTable* / root chain right before WPM to minimize GC race window.
        if (!TryResolveFieldLive(source, c, out ulong recheckedAddr, out ulong leafOwnerAddr, out _) || recheckedAddr != fieldAddr)
            return new(false, false, "写入瞬间目标托管对象发生 GC 移动或失效，已安全中止，请重试。");

        if (!source.Write(fieldAddr, toWrite))
            return new(true, false, "内存写入失败。", ObservedValue: currentText);

        int wrapperMirrorsSynced = SyncSiblingMirrors(source, leafOwnerAddr, c, toWrite);

        if (!TryReadScalarText(source, fieldAddr, c.ValueType, c.ByteSize, out string afterText, out byte[] afterBytes))
            return new(true, false, "写入后回读失败。");

        bool isIntegerType = c.ValueType is "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64";
        bool matches = isBool
            ? ValuesMatch(afterText, write.NewValue, isBool: true, isFloat: false)
            : isIntegerType
                ? afterBytes.AsSpan().SequenceEqual(toWrite)
                : TryExtractNumber(afterBytes, c.ValueType, out double afterNum)
                    && Math.Abs(afterNum - targetNum) <= 1e-5 * Math.Max(1d, Math.Abs(targetNum));

        // Mirror Godot4Trial.PrepareLiveLock: when preparing a lock on a fast-reverting numeric field,
        // accept if ownership / MethodTable* guards still pass on post-write verification.
        bool lockPrepAccepted = false;
        if (!matches && write.PreparingLock && write.UserInitiated && !isBool)
        {
            if (source.IsAlive && source.StartTicks == write.StartTicks
                && TryResolveFieldLive(source, c, out ulong postAddr, out _)
                && postAddr == fieldAddr)
            {
                matches = true;
                lockPrepAccepted = true;
            }
        }

        int syncedMirrors = 0;
        bool clearedPlaceholder = false;
        if (matches && !write.PreparingLock
            && inventoryBindings.TryGetValue((write.Identity, write.Field), out var invBinding)
            && long.TryParse(currentText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long beforeInt)
            && long.TryParse(write.NewValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long targetInt))
        {
            long delta = targetInt - beforeInt;
            foreach (var mirror in invBinding.SyncMirrorCandidates)
            {
                if (!TryResolveFieldLive(source, mirror, out ulong mAddr, out _)) continue;
                if (!TryReadScalarText(source, mAddr, mirror.ValueType, mirror.ByteSize, out string mBeforeText, out _)) continue;
                if (!long.TryParse(mBeforeText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long mBefore)) continue;
                if (mBefore < beforeInt) continue;
                long mTarget = Math.Max(0L, mBefore + delta);
                if (TryEncodeTarget(mTarget.ToString(CultureInfo.InvariantCulture), mirror.ValueType, out byte[] mBytes, out _)
                    && source.Write(mAddr, mBytes))
                {
                    syncedMirrors++;
                }
            }
            if (targetInt > 0 && invBinding.ClearBoolOnPositiveWrite is { } clearFlag
                && TryResolveFieldLive(source, clearFlag, out ulong flagAddr, out _))
            {
                byte[] flagRaw = new byte[1];
                if (source.Read(flagAddr, flagRaw, 1) && flagRaw[0] != 0 && source.Write(flagAddr, [0]))
                    clearedPlaceholder = true;
            }
        }

        liveAddresses[(write.Identity, write.Field)] = fieldAddr;
        string mirrorSuffix = (syncedMirrors > 0 || wrapperMirrorsSynced > 0, clearedPlaceholder) switch
        {
            (true, true) => "（已同步关联缓存并解除占位标记）",
            (true, false) => syncedMirrors > 0 ? "（已同步关联缓存数量）" : "（已同步包装目标值）",
            (false, true) => "（已解除占位标记）",
            _ => ""
        };
        string msg = lockPrepAccepted
            ? "锁定准备已写入并完成 MethodTable* 归属复核（数值随即被游戏重写，交由锁定持续接管）。"
            : matches
                ? $"已写入 .NET 托管字段并回读一致{mirrorSuffix}。"
                : $"已写入但回读为 {afterText}（可能被游戏逻辑重置，可尝试锁定）。";
        var result = new EngineWriteResult(true, matches, msg,
            ObservedValue: lockPrepAccepted ? write.NewValue : afterText);
        observations.Add(new(DateTimeOffset.UtcNow, write.Identity, write.Field, c.ValueType,
            currentText, write.NewValue, result));
        if (!write.PreparingLock)
            snapback.RecordApplied(write.Identity, write.Field, stableBinding, currentText, afterText, result);
        if (result.ReadBackMatches)
        {
            var pin = ResolveLockTarget(source, write.Identity, write.Field);
            if (pin != null)
            {
                var recordedRequest = write with
                {
                    Type = c.ValueType,
                    StorageBinding = pin.Storage.Field.StorageBinding ?? write.StorageBinding
                };
                locks.RecordTrial(recordedRequest, result, pin);
            }
        }
        return result;
    }

    EngineWriteResult ApplyNativeTimeScaleWrite(IMemorySource source, EngineWriteRequest write)
    {
        var shown = TryResolveNativeTimeScaleTarget(source, write.Identity, allowWrite: true);
        if (shown == null)
            return new(false, false, "未能定位 Godot 4 原生 Engine.time_scale 存储或对象校验失效，请重新识别。");
        if (locks.Conflicts(shown))
            return new(false, false, "请先解除重叠锁定，再应用目标值；没有写入。");

        locks.BeginTrial(write);
        Godot4TrialTarget? ResolveDirect() => TryResolveNativeTimeScaleTarget(source, write.Identity, allowWrite: true);
        Godot4TrialTarget? before;
        EngineWriteResult result;
        if (write.PreparingLock)
            result = Godot4Trial.PrepareLiveLock(source, source.StartTicks, shown, write, ResolveDirect, out before);
        else if (write.UserInitiated)
            result = Godot4Trial.ApplyLiveFloat(source, source.StartTicks, shown, write, ResolveDirect, out before);
        else
        {
            before = ResolveDirect() ?? shown;
            result = Godot4Trial.Apply(source, source.StartTicks, shown, write, ResolveDirect);
        }

        string beforeValue = before?.Storage.Field.Value ?? shown.Storage.Field.Value;
        observations.Add(new(DateTimeOffset.UtcNow, write.Identity, write.Field, shown.Storage.Field.Type,
            beforeValue, write.NewValue, result));
        if (!write.PreparingLock)
            snapback.RecordApplied(write.Identity, write.Field, shown.Storage.Field.StorageBinding ?? "",
                beforeValue, result.ObservedValue ?? "", result);
        if (result.ReadBackMatches)
        {
            var checkedEdit = (before == null ? write : write with { ExpectedValue = before.Storage.Field.Value }) with
            {
                Type = shown.Storage.Field.Type,
                StorageBinding = shown.Storage.Field.StorageBinding ?? write.StorageBinding
            };
            locks.RecordTrial(checkedEdit, result, before ?? shown);
        }
        return result;
    }

    Godot4TrialTarget? ResolveLockTarget(IMemorySource source, string identity, string fieldName)
    {
        if (fieldName == EngineTimeScaleFieldName)
            return TryResolveNativeTimeScaleTarget(source, identity, allowWrite: compatible == true);
        if (!bindings.TryGetValue((identity, fieldName), out var binding)) return null;
        var c = binding.Candidate;
        if (!TryResolveFieldLive(source, c, out ulong fieldAddr, out var guards)) return null;
        if (!TryReadScalarText(source, fieldAddr, c.ValueType, c.ByteSize, out string current, out byte[] rawBytes))
            return null;

        liveAddresses[(identity, fieldName)] = fieldAddr;
        bool hasSnap = snapback.HasSnapback(identity, fieldName);
        var field = new EngineAttribute(c.Name, current, c.ValueType, binding.DisplayLabel, CanTrialWrite: true, CanLock: true)
        {
            StorageBinding = StableStorageBinding(c),
            EditScale = c.EditScale,
            LiveLockTarget = c.ValueType != "Bool",
            ObservedSnapback = hasSnap,
            RevertProne = hasSnap
        };

        ulong guardAddr = guards.Count > 0 ? guards[0].Address : 0UL;
        byte[]? guardBytes = guards.Count > 0 ? guards[0].Bytes : null;
        IReadOnlyList<Godot4MemoryGuard>? extraGuards = guards.Count > 1 ? guards.Skip(1).ToArray() : null;

        var storage = new Godot4Storage(fieldAddr, rawBytes, field, guardAddr, guardBytes, ContextGuards: extraGuards);
        bool integerOnly = c.ValueType is "Bool" or "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64";
        (double min, double max) = BoundsForType(c.ValueType);
        if (c.NonNegativeOnly) min = Math.Max(min, 0.0);
        if (c.ForbidInt32MinValue && c.ValueType == "Int32") min = Math.Max(min, -2_147_483_647.0);
        return new Godot4TrialTarget(binding.Identity, $"{binding.Identity}:{c.Name}", storage, min, max, integerOnly);
    }

    static int SyncSiblingMirrors(IMemorySource source, ulong leafOwnerAddr, DotNetScalarCandidate c, byte[] encodedBytes)
    {
        if (c.SiblingMirrorOffsets is not { Count: > 0 } mirrors
            || !DotNetClrRuntimeDiscovery.IsValidManagedPointer(leafOwnerAddr))
            return 0;
        int synced = 0;
        for (int i = 0; i < mirrors.Count; i++)
        {
            int off = mirrors[i];
            if (off < 0 || off == c.LeafFieldOffset) continue;
            ulong mAddr = leafOwnerAddr + (ulong)off;
            if (!DotNetClrRuntimeDiscovery.IsValidManagedPointer(mAddr)) continue;
            if (source.Write(mAddr, encodedBytes))
                synced++;
        }
        return synced;
    }

    void SyncLockedSiblingMirrors(IMemorySource source, IReadOnlyList<EngineLockEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (!entry.Active || entry.Waiting || string.IsNullOrEmpty(entry.Value)) continue;
            if (!bindings.TryGetValue((entry.Identity, entry.Field), out var binding)) continue;
            var c = binding.Candidate;
            if (c.SiblingMirrorOffsets is not { Count: > 0 }) continue;
            if (!TryEncodeTarget(entry.Value, c.ValueType, out byte[] encoded, out _)) continue;
            if (TryResolveFieldLive(source, c, out _, out ulong leafOwnerAddr, out _))
                SyncSiblingMirrors(source, leafOwnerAddr, c, encoded);
        }
    }

    internal static bool TryResolveFieldLive(
        IMemorySource source,
        DotNetScalarCandidate c,
        out ulong fieldAddress,
        out List<Godot4MemoryGuard> guards)
        => TryResolveFieldLive(source, c, out fieldAddress, out _, out guards);

    internal static bool TryResolveFieldLive(
        IMemorySource source,
        DotNetScalarCandidate c,
        out ulong fieldAddress,
        out ulong leafOwnerAddress,
        out List<Godot4MemoryGuard> guards)
    {
        fieldAddress = 0;
        leafOwnerAddress = 0;
        guards = [];

        if (c.BindingKind == DotNetBindingKind.StaticScalar)
        {
            fieldAddress = c.StaticFieldAddress;
            return DotNetClrRuntimeDiscovery.IsValidManagedPointer(fieldAddress);
        }

        if (c.LeafFieldOffset < 0) return false;

        if (c.BindingKind == DotNetBindingKind.DirectHeapObject)
        {
            if (!DotNetClrRuntimeDiscovery.IsValidManagedPointer(c.DirectObjectAddress) || c.DirectExpectedMethodTable == 0) return false;
            if (!DotNetClrRuntimeDiscovery.TryReadLiveU64(source, c.DirectObjectAddress, out ulong liveMt)
                || liveMt != c.DirectExpectedMethodTable)
                return false;
            guards.Add(new Godot4MemoryGuard(c.DirectObjectAddress, BitConverter.GetBytes(c.DirectExpectedMethodTable)));
            if (!ValidateInlineGuards(source, c.DirectObjectAddress, c.InlineGuards, guards)) return false;
            leafOwnerAddress = c.DirectObjectAddress;
            fieldAddress = c.DirectObjectAddress + (ulong)c.LeafFieldOffset;
            return DotNetClrRuntimeDiscovery.IsValidManagedPointer(fieldAddress);
        }

        // RootedChain: walk live pointer chain from fixed StaticSlot / verified GCHandle slot,
        // validating MethodTable* at every hop so GC compaction relocation is seamlessly tracked!
        if (!DotNetClrRuntimeDiscovery.IsValidManagedPointer(c.RootSlotAddress) || c.Chain.Count == 0) return false;
        if (!DotNetClrRuntimeDiscovery.TryReadLiveU64(source, c.RootSlotAddress, out ulong curPtr)
            || !DotNetClrRuntimeDiscovery.IsValidManagedPointer(curPtr))
            return false;
        guards.Add(new Godot4MemoryGuard(c.RootSlotAddress, BitConverter.GetBytes(curPtr)));

        for (int i = 0; i < c.Chain.Count; i++)
        {
            var hop = c.Chain[i];
            if (!DotNetClrRuntimeDiscovery.TryReadLiveU64(source, curPtr, out ulong liveMt)
                || liveMt != hop.ExpectedMethodTable)
                return false;
            guards.Add(new Godot4MemoryGuard(curPtr, BitConverter.GetBytes(hop.ExpectedMethodTable)));

            if (hop.MinArrayLength > 0)
            {
                byte[] lenBuf = new byte[4];
                if (!source.Read(curPtr + 8UL, lenBuf, 4)) return false;
                int liveLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                if (liveLen < hop.MinArrayLength) return false;
                guards.Add(new Godot4MemoryGuard(curPtr + 8UL, lenBuf));
            }

            if (hop.ListSizeFieldOffset >= 0 && hop.MinListSize > 0)
            {
                byte[] sizeBuf = new byte[4];
                ulong sizeSlot = curPtr + (ulong)hop.ListSizeFieldOffset;
                if (!source.Read(sizeSlot, sizeBuf, 4)) return false;
                int liveSize = BinaryPrimitives.ReadInt32LittleEndian(sizeBuf);
                if (liveSize < hop.MinListSize || liveSize > 4096) return false;
                guards.Add(new Godot4MemoryGuard(sizeSlot, sizeBuf));
            }

            if (hop.EntryNextFieldOffset >= 0)
            {
                byte[] nextBuf = new byte[4];
                ulong nextSlot = curPtr + (ulong)hop.EntryNextFieldOffset;
                if (!source.Read(nextSlot, nextBuf, 4)) return false;
                int liveNext = BinaryPrimitives.ReadInt32LittleEndian(nextBuf);
                if (liveNext < -1) return false;
                guards.Add(new Godot4MemoryGuard(nextSlot, nextBuf));
            }

            if (hop.EntryKeyFieldOffset >= 0 && hop.EntryKeyByteSize is 4 or 8)
            {
                byte[] keyBuf = new byte[hop.EntryKeyByteSize];
                ulong keySlot = curPtr + (ulong)hop.EntryKeyFieldOffset;
                if (!source.Read(keySlot, keyBuf, hop.EntryKeyByteSize)) return false;
                ulong liveKey = hop.EntryKeyByteSize == 8
                    ? BinaryPrimitives.ReadUInt64LittleEndian(keyBuf)
                    : BinaryPrimitives.ReadUInt32LittleEndian(keyBuf);
                if (liveKey != hop.ExpectedEntryKeyU64) return false;
                guards.Add(new Godot4MemoryGuard(keySlot, keyBuf));
            }

            if (hop.NextFieldOffset >= 0)
            {
                ulong ptrSlot = curPtr + (ulong)hop.NextFieldOffset;
                if (!DotNetClrRuntimeDiscovery.TryReadLiveU64(source, ptrSlot, out ulong nextPtr)
                    || !DotNetClrRuntimeDiscovery.IsValidManagedPointer(nextPtr))
                    return false;
                guards.Add(new Godot4MemoryGuard(ptrSlot, BitConverter.GetBytes(nextPtr)));
                curPtr = nextPtr;
            }
        }

        if (!ValidateInlineGuards(source, curPtr, c.InlineGuards, guards)) return false;
        leafOwnerAddress = curPtr;
        fieldAddress = curPtr + (ulong)c.LeafFieldOffset;
        return DotNetClrRuntimeDiscovery.IsValidManagedPointer(fieldAddress);
    }

    static bool ValidateInlineGuards(
        IMemorySource source,
        ulong ownerAddress,
        IReadOnlyList<DotNetInlineGuard>? inlineGuards,
        List<Godot4MemoryGuard> outputGuards)
    {
        if (inlineGuards is null or { Count: 0 }) return true;
        for (int i = 0; i < inlineGuards.Count; i++)
        {
            var g = inlineGuards[i];
            if (g.OffsetFromOwner < 0 || g.ByteSize is not (4 or 8)) return false;
            ulong addr = ownerAddress + (ulong)g.OffsetFromOwner;
            byte[] buf = new byte[g.ByteSize];
            if (!source.Read(addr, buf, g.ByteSize)) return false;
            ulong actual = g.ByteSize == 8
                ? BinaryPrimitives.ReadUInt64LittleEndian(buf)
                : BinaryPrimitives.ReadUInt32LittleEndian(buf);
            if (actual != g.ExpectedValue) return false;
            outputGuards.Add(new Godot4MemoryGuard(addr, buf));
        }
        return true;
    }

    static bool TryReadScalarText(IMemorySource source, ulong addr, string type, int byteSize, out string text, out byte[] raw)
    {
        text = "";
        raw = new byte[byteSize];
        if (!source.Read(addr, raw, byteSize)) return false;

        switch (type)
        {
            case "Bool":
                text = raw[0] != 0 ? "true" : "false";
                return true;
            case "Byte":
                text = raw[0].ToString(CultureInfo.InvariantCulture);
                return true;
            case "SByte":
                text = unchecked((sbyte)raw[0]).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Int16":
                text = BinaryPrimitives.ReadInt16LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt16":
                text = BinaryPrimitives.ReadUInt16LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Int32":
                text = BinaryPrimitives.ReadInt32LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt32":
                text = BinaryPrimitives.ReadUInt32LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Int64":
                text = BinaryPrimitives.ReadInt64LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "UInt64":
                text = BinaryPrimitives.ReadUInt64LittleEndian(raw).ToString(CultureInfo.InvariantCulture);
                return true;
            case "Float32":
                float f = BinaryPrimitives.ReadSingleLittleEndian(raw);
                if (!float.IsFinite(f)) return false;
                text = f.ToString("G7", CultureInfo.InvariantCulture);
                return true;
            case "Float64":
                double d = BinaryPrimitives.ReadDoubleLittleEndian(raw);
                if (!double.IsFinite(d)) return false;
                text = d.ToString("G12", CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }

    static bool TryEncodeTarget(string text, string type, out byte[] bytes, out double targetNum)
    {
        bytes = [];
        targetNum = 0;
        if (type == "Bool")
        {
            switch (text.Trim().ToLowerInvariant())
            {
                case "true" or "1": bytes = [1]; targetNum = 1; return true;
                case "false" or "0": bytes = [0]; targetNum = 0; return true;
                default: return false;
            }
        }

        if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double n) || !double.IsFinite(n))
            return false;
        targetNum = n;

        (double minBound, double maxBound) = BoundsForType(type);
        if (n < minBound || n > maxBound)
            return false;

        switch (type)
        {
            case "Byte" when n is >= byte.MinValue and <= byte.MaxValue && Math.Truncate(n) == n:
                bytes = [(byte)n]; return true;
            case "SByte" when n is >= sbyte.MinValue and <= sbyte.MaxValue && Math.Truncate(n) == n:
                bytes = [unchecked((byte)(sbyte)n)]; return true;
            case "Int16" when n is >= short.MinValue and <= short.MaxValue && Math.Truncate(n) == n:
                bytes = BitConverter.GetBytes((short)n); return true;
            case "UInt16" when n is >= ushort.MinValue and <= ushort.MaxValue && Math.Truncate(n) == n:
                bytes = BitConverter.GetBytes((ushort)n); return true;
            case "Int32" when n is >= int.MinValue and <= int.MaxValue && Math.Truncate(n) == n:
                bytes = BitConverter.GetBytes((int)n); return true;
            case "UInt32" when uint.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint u):
                bytes = BitConverter.GetBytes(u); targetNum = u; return true;
            case "Int64" when long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long l):
                bytes = BitConverter.GetBytes(l); targetNum = l; return true;
            case "UInt64" when ulong.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong ul):
                bytes = BitConverter.GetBytes(ul); targetNum = ul; return true;
            case "Float32":
                float f = (float)n;
                if (!float.IsFinite(f)) return false;
                bytes = BitConverter.GetBytes(f); return true;
            case "Float64":
                bytes = BitConverter.GetBytes(n); return true;
            default:
                return false;
        }
    }

    static bool TryExtractNumber(byte[] raw, string type, out double value)
    {
        value = 0;
        switch (type)
        {
            case "Byte": value = raw[0]; return true;
            case "SByte": value = unchecked((sbyte)raw[0]); return true;
            case "Int16": value = BinaryPrimitives.ReadInt16LittleEndian(raw); return true;
            case "UInt16": value = BinaryPrimitives.ReadUInt16LittleEndian(raw); return true;
            case "Int32": value = BinaryPrimitives.ReadInt32LittleEndian(raw); return true;
            case "UInt32": value = BinaryPrimitives.ReadUInt32LittleEndian(raw); return true;
            case "Int64": value = BinaryPrimitives.ReadInt64LittleEndian(raw); return true;
            case "UInt64": value = BinaryPrimitives.ReadUInt64LittleEndian(raw); return true;
            case "Float32": value = BinaryPrimitives.ReadSingleLittleEndian(raw); return double.IsFinite(value);
            case "Float64": value = BinaryPrimitives.ReadDoubleLittleEndian(raw); return double.IsFinite(value);
            default: return false;
        }
    }

    internal static bool ValuesMatch(string a, string b, bool isBool, bool isFloat = false)
    {
        if (isBool)
        {
            static bool TryParseStrictBool(string s, out bool v)
            {
                switch (s.Trim().ToLowerInvariant())
                {
                    case "true" or "1": v = true; return true;
                    case "false" or "0": v = false; return true;
                    default: v = false; return false;
                }
            }
            return TryParseStrictBool(a, out bool ba) && TryParseStrictBool(b, out bool bb) && ba == bb;
        }
        if (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        if (!isFloat)
        {
            if (long.TryParse(a.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long la)
                && long.TryParse(b.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long lb))
                return la == lb;
            if (ulong.TryParse(a.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong ua)
                && ulong.TryParse(b.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong ub))
                return ua == ub;
            return false;
        }
        return double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double da)
            && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double db)
            && double.IsFinite(da) && double.IsFinite(db)
            && Math.Abs(da - db) <= 1e-5 * Math.Max(1d, Math.Abs(db));
    }

    static (double Min, double Max) BoundsForType(string type) => type switch
    {
        "Bool" => (0d, 1d),
        "Byte" => (0d, 255d),
        "SByte" => (sbyte.MinValue, sbyte.MaxValue),
        "Int16" => (short.MinValue, short.MaxValue),
        "UInt16" => (0d, ushort.MaxValue),
        "Int32" => (int.MinValue, int.MaxValue),
        "UInt32" => (0d, uint.MaxValue),
        "Int64" => (-1e15, 1e15),
        "UInt64" => (0d, 1e15),
        "Float32" => (-1e12, 1e12),
        "Float64" => (-1e15, 1e15),
        _ => (-1e12, 1e12)
    };

    static string StableStorageBinding(DotNetScalarCandidate c)
    {
        if (c.BindingKind == DotNetBindingKind.StaticScalar)
            return $"clr:static:0x{c.StaticFieldAddress:X}:{c.ValueType}";
        if (c.BindingKind == DotNetBindingKind.DirectHeapObject)
            return $"clr:obj:0x{c.DirectObjectAddress:X}+0x{c.LeafFieldOffset:X}:{c.ValueType}";
        // RootedChain: GC-invariant identity built from fixed root slot + chain MethodTables/offsets + leaf offset.
        // Never changes when .NET compacting GC relocates managed objects, so TrainerWindow.AcceptReadback & locks match cleanly!
        var sb = new System.Text.StringBuilder(64);
        sb.Append($"clr:chain:0x{c.RootSlotAddress:X}");
        for (int i = 0; i < c.Chain.Count; i++)
        {
            var h = c.Chain[i];
            sb.Append($">{h.ExpectedMethodTable:X}");
            if (h.NextFieldOffset >= 0) sb.Append($"+{h.NextFieldOffset:X}");
            if (h.EntryKeyFieldOffset >= 0) sb.Append($"@k{h.EntryKeyFieldOffset:X}");
        }
        sb.Append($"+0x{c.LeafFieldOffset:X}:{c.ValueType}");
        return sb.ToString();
    }

    static string FriendlyLabel(string sourceName, string labelPrefix)
    {
        string? fieldZh = SaveFieldTranslator.TranslateCompoundToken(sourceName);
        string immediateParent = ExtractImmediateParentToken(labelPrefix);
        string? prefixZh = string.IsNullOrWhiteSpace(immediateParent) ? null : SaveFieldTranslator.TranslateCompoundToken(immediateParent);
        if (!string.IsNullOrWhiteSpace(prefixZh) && !string.IsNullOrWhiteSpace(fieldZh)
            && !string.Equals(prefixZh, fieldZh, StringComparison.Ordinal))
        {
            if (fieldZh is "物品数量" or "数量" && (prefixZh.Contains("金", StringComparison.Ordinal)
                || prefixZh.Contains("币", StringComparison.Ordinal) || prefixZh.Contains("点", StringComparison.Ordinal)))
                return $"推测：{prefixZh}";
            return $"推测：{prefixZh} · {fieldZh}";
        }
        // Preserve distinct dictionary/list entity key names (e.g. GoldPieces, PrayerPoints, NormalLog, Flax)
        // when the leaf field is a generic scalar like quantity/current/level/xp so items never collapse into duplicate labels!
        string leafLow = (sourceName ?? "").ToLowerInvariant();
        bool genericLeaf = leafLow is "quantity" or "amount" or "count" or "current" or "value" or "level" or "xp" or "exp" or "points";
        if (genericLeaf && !string.IsNullOrWhiteSpace(immediateParent) && string.IsNullOrWhiteSpace(prefixZh)
            && !string.Equals(immediateParent, sourceName, StringComparison.OrdinalIgnoreCase))
        {
            string shortLeaf = fieldZh ?? sourceName ?? "";
            return $"推测：{immediateParent} · {shortLeaf}";
        }
        if (!string.IsNullOrWhiteSpace(fieldZh))
            return $"推测：{fieldZh}";
        if (!string.IsNullOrWhiteSpace(prefixZh))
            return $"推测：{prefixZh} · {sourceName}";
        return sourceName ?? "";
    }

    static string ExtractImmediateParentToken(string labelPrefix)
    {
        if (string.IsNullOrWhiteSpace(labelPrefix)) return "";
        string[] parts = labelPrefix.Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            string seg = parts[i];
            int br = seg.IndexOf('[');
            if (br > 0) seg = seg[..br];
            string lower = seg.ToLowerInvariant();
            if (lower is "instance" or "current" or "state" or "runstate" or "data" or "value" or "players" or "player"
                or "farmer" or "teamroot" or "hero" or "character" or "localplayer" or "mainplayer"
                or "experience" or "baseexperience" or "itemstacks" or "currencystacks" or "stacks" or "components"
                or "internalstate" or "game" or "main" or "selectedtab" or "inventorytabs" or "basewallet" or "baseinventory")
                continue;
            if (seg.Length > 0) return seg;
        }
        return "";
    }

    static string EngineLabel(DotNetClrInstallInfo? info)
    {
        if (info == null) return ".NET Runtime (CoreCLR)";
        if (info.IsGodot4DotNet) return "Godot 4 (.NET / C#)";
        if (info.IsMonoGameOrFna) return "MonoGame / .NET";
        return info.RuntimeKind == DotNetRuntimeKind.Framework ? ".NET Framework" : ".NET Runtime (CoreCLR)";
    }

    EngineSnapshot Snapshot(EngineRequest request, BoundedReader budget, long ticks, string engineLabel, string status,
        IReadOnlyList<EnginePlayer> players, bool complete, EngineWriteResult? writeResult = null,
        EngineLockStatus? lockReply = null, bool singleTrial = false, bool lockPulseOnly = false,
        EngineDiscoveryProgress? discovery = null) =>
        new(request.ProcessId, ticks, status, engineLabel, Rule, players, budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds,
            complete, WriteResult: writeResult, LockStatus: lockReply,
            SingleTrialAvailable: singleTrial, ExperimentalLockAvailable: singleTrial || (lockReply ?? locks.Status).Active, Discovery: discovery,
            WriteObservations: observations.Count == 0 ? null : observations.ToArray(),
            LockPulseOnly: lockPulseOnly);
}
