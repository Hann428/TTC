// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using CheatL.Core;
using CheatL.Core.SaveFiles;

namespace CheatL.GodotProbe;

/// <summary>
/// Read-only-by-default generic GameMaker Studio 2 / GM2024 live runtime adapter (VM &amp; YYC).
/// Exposes live RValue(Float64/Bool) variables on CInstance, g_pGlobal, and nested YYObjectBase structs
/// with strict RValue.kind + object vftable + original-value write guards.
/// </summary>
internal sealed class GameMakerAdapterSession : IProbeAdapter, IProbeScalarAddressResolver
{
    const string EngineLabel = "GameMaker（实时反射 · RValue Float64）";
    const string Rule = "纯外部只读 GameMaker YYObjectBase / CInstance / global 变量表反射";

    sealed record GmFieldBinding(
        string Identity,
        string FieldName,
        string SourceName,
        ulong RValueAddress,
        int ExpectedRawKind,
        bool IsBoolean,
        ulong ObjectAddress,
        ulong ExpectedVftable,
        ulong DsMapNodeKeyPtrAddress,
        ulong ExpectedDsMapKeyAddress,
        string DisplayLabel,
        ulong ArrayDataPtrAddress = 0,
        ulong ExpectedArrayDataPtr = 0,
        string? RawClassName = null,
        ulong OwnerObjectPtrAddress = 0,
        ulong ExpectedObjectPtr = 0);

    readonly Godot4LockSession locks;
    readonly WriteSnapbackTracker snapback = new();
    readonly List<EngineWriteObservation> observations = [];
    readonly Dictionary<(string Identity, string Field), GmFieldBinding> bindings = [];
    readonly Dictionary<(string Identity, string Field), long> lockWaitSinceMs = [];
    readonly Func<IMemorySource, BoundedReader, GameMakerDiscoveryResult> discover;
    readonly Func<long> clockMs;
    GameMakerDiscoveryResult? cached;
    bool? compatible;
    string? lastTopRichCInstanceIdentity;
    int lastTopRichNumericCount;
    long lastAutoRediscoverMs;
    long lastAntiCheatInspectMs;
    const long AutoRediscoverCooldownMs = 3_000;
    const long LockMigrationWaitGraceMs = 8_000;
    const long AntiCheatPulseRecheckMs = 1_000;

    internal GameMakerAdapterSession(
        Func<IMemorySource, BoundedReader, GameMakerDiscoveryResult>? discoverOverride = null,
        Func<long>? clockMsOverride = null)
    {
        discover = discoverOverride ?? GameMakerRuntimeDiscovery.Discover;
        clockMs = clockMsOverride ?? (() => Environment.TickCount64);
        locks = new(clockMs, observeWrite: (request, result) => observations.Add(new(DateTimeOffset.UtcNow, request.Identity,
            request.Field, request.Type, request.ExpectedValue, request.NewValue, result)));
    }

    internal static bool MatchesSource(IMemorySource source) => GameMakerRuntimeDiscovery.MatchesSource(source);

    static bool MatchesStorageBinding(GmFieldBinding b, string? storageBinding)
    {
        if (string.IsNullOrWhiteSpace(storageBinding)) return true;
        int colon = storageBinding.IndexOf(':');
        string addrPart = colon > 0 ? storageBinding[..colon] : storageBinding;
        return string.Equals(addrPart, $"0x{b.RValueAddress:X}", StringComparison.OrdinalIgnoreCase);
    }

    public bool TryResolveScalarAddress(string identity, string fieldName, string? storageBinding, out ulong address, out int valueSize)
    {
        address = 0;
        valueSize = 8;
        GmFieldBinding? b = null;
        if (!string.IsNullOrEmpty(identity))
        {
            if (bindings.TryGetValue((identity, fieldName), out var exact) && MatchesStorageBinding(exact, storageBinding))
                b = exact;
        }
        else
        {
            foreach (var candidate in bindings.Values)
            {
                if (!string.Equals(candidate.FieldName, fieldName, StringComparison.Ordinal)) continue;
                if (!MatchesStorageBinding(candidate, storageBinding)) continue;
                if (b != null) return false; // Ambiguous empty-identity fallback — fail closed.
                b = candidate;
            }
        }
        if (b == null) return false;
        address = b.RValueAddress;
        valueSize = RValuePayloadByteSize(b.ExpectedRawKind);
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
            if (string.IsNullOrEmpty(release.Field))
                lockWaitSinceMs.Clear();
            else
                lockWaitSinceMs.Remove((release.Identity ?? "", release.Field));
        }

        if (request.Rediscover)
        {
            lockReply = locks.Stop("已重新识别 GameMaker 对象，锁定已解除。");
            cached = null;
            bindings.Clear();
            lockWaitSinceMs.Clear();
            snapback.Clear();
            lastTopRichCInstanceIdentity = "";
            lastTopRichNumericCount = 0;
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
                lockWaitSinceMs.Remove((activeLock.Identity ?? "", activeLock.Field ?? ""));
            lockReply = compatible == true
                ? locks.HandlePinned(source, ticks, activeLock,
                    pin => ResolveLockTarget(source, pin.Identity, pin.Storage.Field.Name),
                    follow: (pin, allowRefresh) => FollowGmLock(source, pin, allowRefresh))
                : locks.Stop("检测到反作弊组件，写入与锁定不可用。");
        }

        if (request.LockPulseOnly && request.Lock is { Action: "pulse" } && lockReply != null)
        {
            return Snapshot(request, budget, ticks, lockReply.Message, [], complete: true,
                lockReply: lockReply, singleTrial: compatible == true, lockPulseOnly: true);
        }

        var activeLocksByIdentity = CollectActiveLocksByIdentity(lockReply ?? locks.Status);
        var current = cached!;
        var players = BuildPlayers(source, current, compatible == true, activeLocksByIdentity);

        // Automatic debounced rediscovery on Main Menu -> Gameplay (bestNumeric < 3) or mid-game room/run reload
        // when previously live rich CInstance objects die (VerifyVftable fails).
        if (!justDiscovered && !request.WatchOnly && !request.Rediscover && request.Write == null
            && (request.Lock == null || request.Lock.Action == "pulse")
            && string.IsNullOrEmpty(current.Diagnostic)
            && (request.IncrementalDiscovery || ShouldAutoRediscover(source, players)))
        {
            long nowMs = clockMs();
            if (nowMs - lastAutoRediscoverMs >= AutoRediscoverCooldownMs)
            {
                lastAutoRediscoverMs = nowMs;
                var refreshed = discover(source, budget);
                if (refreshed.Objects.Count > 0)
                {
                    var preservedBindings = CaptureActiveLockBindings();
                    cached = refreshed;
                    current = refreshed;
                    bindings.Clear();
                    SyncBindings(current);
                    RestoreOrMigrateActiveLockBindings(source, preservedBindings);
                    players = BuildPlayers(source, current, compatible == true, activeLocksByIdentity);
                }
                lastTopRichCInstanceIdentity = "";
                lastTopRichNumericCount = 0;
            }
        }
        UpdateTopRichTracking(players);
        bool hasAny = players.Any(p => p.Fields.Count > 0);
        long visited = Math.Max(1L, current.VariableNameCount + current.ScannedInstances);
        var discovery = new EngineDiscoveryProgress(visited, visited, CompletedSweeps: 1, CollectedObjects: players.Count, Targeted: false);

        string dsSuffix = current.ExpandedDsMaps > 0 ? $"、{current.ExpandedDsMaps} 张 ds_map" : "";
        string arrSuffix = current.ExpandedArrays > 0 ? $"、{current.ExpandedArrays} 个数组" : "";
        string genPrefix = !string.IsNullOrEmpty(current.Generation) && current.Generation != "Unknown"
            ? $"{current.Generation} · " : "";
        string status = !string.IsNullOrEmpty(current.Diagnostic)
            ? current.Diagnostic
            : hasAny
                ? $"GameMaker ({genPrefix}{current.RuntimeKind} · Bytecode {current.BytecodeVersion}) 已实时识别 {players.Count} 个活体对象（解析 {current.VariableNameCount} 个 GML 变量名、{current.ScannedInstances} 个实例{dsSuffix}{arrSuffix}）。"
                : $"GameMaker ({genPrefix}{current.RuntimeKind} · Bytecode {current.BytecodeVersion}) 暂未发现活体玩法属性（可能仍在主菜单）；可进局后重新识别，或用类 CE（Float64）/ 存档修改。";

        return Snapshot(request, budget, ticks, status, players, complete: true, writeResult: writeResult,
            lockReply: lockReply ?? locks.Status, singleTrial: hasAny && compatible == true, discovery: discovery);
    }

    public EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long ticks, Exception error)
    {
        locks.Stop("GameMaker 读取异常，已解除锁定。");
        lockWaitSinceMs.Clear();
        lastTopRichCInstanceIdentity = "";
        lastTopRichNumericCount = 0;
        return Snapshot(request, budget, ticks, error.Message, [], complete: false);
    }

    public void Dispose()
    {
        locks.Stop("会话已释放。");
        locks.Dispose();
        lockWaitSinceMs.Clear();
    }

    void SyncBindings(GameMakerDiscoveryResult result)
    {
        if (bindings.Count > 0) return;
        foreach (var obj in result.Objects)
        {
            foreach (var v in obj.Variables)
            {
                ulong ownerAddr = v.OwnerObjectAddress != 0 ? v.OwnerObjectAddress : obj.ObjectAddress;
                ulong ownerVft = v.OwnerExpectedVftable != 0 ? v.OwnerExpectedVftable : obj.ExpectedVftable;
                string label = FriendlyLabel(v.SourceName, v.LabelPrefix);
                ulong ownerObjPtrAddr = v.OwnerObjectPtrAddress != 0 ? v.OwnerObjectPtrAddress : obj.ObjectPtrAddress;
                ulong expectedObjPtr = v.OwnerObjectPtrAddress != 0 ? v.ExpectedObjectPtr : obj.ExpectedObjectPtr;
                bindings[(obj.Identity, v.Name)] = new GmFieldBinding(
                    obj.Identity, v.Name, v.SourceName, v.RValueAddress, v.ExpectedRawKind,
                    v.IsBoolean, ownerAddr, ownerVft, v.DsMapNodeKeyPtrAddress, v.ExpectedDsMapKeyAddress, label,
                    v.ArrayDataPtrAddress, v.ExpectedArrayDataPtr, obj.RawClassName,
                    ownerObjPtrAddr, expectedObjPtr);
            }
        }
    }

    bool ShouldAutoRediscover(IMemorySource source, IReadOnlyList<EnginePlayer> livePlayers)
    {
        if (locks.Status.Entries?.Any(e => e.Active && e.Waiting) == true)
            return true;
        int bestNumeric = livePlayers.Count == 0
            ? 0
            : livePlayers.Max(p => p.Fields.Count(f => f.Type != "Bool"));
        if (bestNumeric < 3)
            return true;

        if (!string.IsNullOrEmpty(lastTopRichCInstanceIdentity) && lastTopRichNumericCount >= 3)
        {
            var cachedObj = cached?.Objects.FirstOrDefault(o => o.Identity == lastTopRichCInstanceIdentity);
            if (cachedObj != null && !VerifyVftable(source, cachedObj.ObjectAddress, cachedObj.ExpectedVftable))
                return true;
            var liveTop = livePlayers.FirstOrDefault(p => p.Identity == lastTopRichCInstanceIdentity);
            if (liveTop == null || liveTop.Fields.Count(f => f.Type != "Bool") < 2)
                return true;
        }
        return false;
    }

    void UpdateTopRichTracking(IReadOnlyList<EnginePlayer> livePlayers)
    {
        var bestCInst = livePlayers
            .Where(p => p.Identity.StartsWith("gm:inst:", StringComparison.Ordinal))
            .Select(p => (Player: p, Numeric: p.Fields.Count(f => f.Type != "Bool")))
            .OrderByDescending(x => x.Numeric)
            .FirstOrDefault();
        if (bestCInst.Player != null && bestCInst.Numeric >= 3)
        {
            lastTopRichCInstanceIdentity = bestCInst.Player.Identity;
            lastTopRichNumericCount = bestCInst.Numeric;
        }
    }

    Dictionary<(string Identity, string Field), GmFieldBinding> CaptureActiveLockBindings()
    {
        var preserved = new Dictionary<(string Identity, string Field), GmFieldBinding>();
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
        Dictionary<(string Identity, string Field), GmFieldBinding> preserved)
    {
        foreach (var (key, oldBinding) in preserved)
        {
            if (bindings.ContainsKey(key)) continue;
            if (!string.IsNullOrEmpty(oldBinding.RawClassName)
                && FindReplacementCInstanceBinding(source, oldBinding.RawClassName, oldBinding.FieldName) is { } repl)
            {
                bindings[key] = repl with { Identity = key.Identity };
            }
            else
            {
                // Retain active global or pending CInstance bindings so FollowGmLock can continue or rebind.
                bindings[key] = oldBinding;
            }
        }
    }

    GmFieldBinding? FindReplacementCInstanceBinding(IMemorySource source, string rawClassName, string fieldName)
    {
        // Count ALL same-class/field candidates BEFORE live validation so a multi-instance class never
        // migrates to a sibling CInstance just because the original instance temporarily failed validation.
        GmFieldBinding? soleCandidate = null;
        foreach (var candidate in bindings.Values)
        {
            if (string.IsNullOrEmpty(candidate.RawClassName)) continue;
            if (!string.Equals(candidate.RawClassName, rawClassName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(candidate.FieldName, fieldName, StringComparison.Ordinal)) continue;
            if (soleCandidate != null && (soleCandidate.ObjectAddress != candidate.ObjectAddress || soleCandidate.RValueAddress != candidate.RValueAddress))
                return null; // Ambiguous multi-instance class — fail closed instead of hijacking another actor.
            soleCandidate = candidate;
        }
        if (soleCandidate == null) return null;
        if (!VerifyVftable(source, soleCandidate.ObjectAddress, soleCandidate.ExpectedVftable)) return null;
        if (!VerifyPointerGuard(source, soleCandidate.OwnerObjectPtrAddress, soleCandidate.ExpectedObjectPtr)) return null;
        if (!VerifyPointerGuard(source, soleCandidate.DsMapNodeKeyPtrAddress, soleCandidate.ExpectedDsMapKeyAddress)) return null;
        if (!VerifyPointerGuard(source, soleCandidate.ArrayDataPtrAddress, soleCandidate.ExpectedArrayDataPtr)) return null;
        byte[] rv = new byte[16];
        if (!source.Read(soleCandidate.RValueAddress, rv, 16)) return null;
        if (BinaryPrimitives.ReadInt32LittleEndian(rv.AsSpan(12, 4)) != soleCandidate.ExpectedRawKind) return null;
        return soleCandidate;
    }

    LockLocation? FollowGmLock(IMemorySource source, Godot4TrialTarget pin, bool allowRefresh)
    {
        string fieldName = pin.Storage.Field.Name;
        var key = (pin.Identity, fieldName);
        if (ResolveLockTarget(source, pin.Identity, fieldName) is { } next)
        {
            lockWaitSinceMs.Remove(key);
            return new LockLocation(Target: next);
        }

        if (!bindings.TryGetValue(key, out var prevBinding) || string.IsNullOrEmpty(prevBinding.RawClassName))
            return null;

        if (FindReplacementCInstanceBinding(source, prevBinding.RawClassName, prevBinding.FieldName) is { } repl)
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

        // Hold briefly in Waiting when the CInstance was destroyed or recycled to another CObjectGM class on room reload,
        // failing closed immediately if RValue.kind or container guards mutated on a live matching object.
        if (!VerifyVftable(source, prevBinding.ObjectAddress, prevBinding.ExpectedVftable)
            || !VerifyPointerGuard(source, prevBinding.OwnerObjectPtrAddress, prevBinding.ExpectedObjectPtr))
        {
            long nowMs = clockMs();
            if (!lockWaitSinceMs.TryGetValue(key, out long sinceMs))
            {
                lockWaitSinceMs[key] = nowMs;
                sinceMs = nowMs;
            }
            if (nowMs - sinceMs <= LockMigrationWaitGraceMs)
                return new LockLocation(Waiting: true, Message: "房间/场景切换中，等待 GameMaker 实例重建后自动恢复锁定…");
            lockWaitSinceMs.Remove(key);
        }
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

    IReadOnlyList<EnginePlayer> BuildPlayers(
        IMemorySource source,
        GameMakerDiscoveryResult result,
        bool allowWrite,
        Dictionary<string, HashSet<string>> activeLocksByIdentity)
    {
        var ranked = new List<(EnginePlayer Player, int NumericCount, int Order)>(result.Objects.Count);
        byte[] rv = new byte[16];
        int order = 0;

        foreach (var obj in result.Objects)
        {
            if (!VerifyVftable(source, obj.ObjectAddress, obj.ExpectedVftable)) continue;
            if (!VerifyPointerGuard(source, obj.ObjectPtrAddress, obj.ExpectedObjectPtr)) continue;
            var fields = new List<EngineAttribute>(obj.Variables.Count);
            foreach (var v in obj.Variables)
            {
                ulong ownerAddr = v.OwnerObjectAddress != 0 ? v.OwnerObjectAddress : obj.ObjectAddress;
                ulong ownerVft = v.OwnerExpectedVftable != 0 ? v.OwnerExpectedVftable : obj.ExpectedVftable;
                if (ownerAddr != obj.ObjectAddress && !VerifyVftable(source, ownerAddr, ownerVft)) continue;
                if (!VerifyPointerGuard(source, v.OwnerObjectPtrAddress, v.ExpectedObjectPtr)) continue;
                if (!VerifyPointerGuard(source, v.DsMapNodeKeyPtrAddress, v.ExpectedDsMapKeyAddress)) continue;
                if (!VerifyPointerGuard(source, v.ArrayDataPtrAddress, v.ExpectedArrayDataPtr)) continue;

                if (!source.Read(v.RValueAddress, rv, 16)) continue;
                int rawKind = BinaryPrimitives.ReadInt32LittleEndian(rv.AsSpan(12, 4));
                if (rawKind != v.ExpectedRawKind) continue;

                if (!TryFormatRValue(rv, v.ExpectedRawKind, v.IsBoolean, out string valueText, out string typeText))
                    continue;

                bool isBuiltinToggle = v.IsBoolean
                    && Unity.UnityMonoRuntimeDiscovery.IsBuiltinGameplayToggle(obj.RawClassName ?? obj.DisplayName, v.SourceName, typeText);
                string label = bindings.TryGetValue((obj.Identity, v.Name), out var b)
                    ? b.DisplayLabel : FriendlyLabel(v.SourceName, v.LabelPrefix);
                bool hasSnap = snapback.HasSnapback(obj.Identity, v.Name);
                string originTag = v.DsMapNodeKeyPtrAddress != 0 ? "ds_map RValue"
                    : v.ArrayDataPtrAddress != 0 ? "array RValue"
                    : "RValue";

                fields.Add(new EngineAttribute(
                    Name: v.Name,
                    Value: valueText,
                    Type: typeText,
                    Label: label,
                    Note: isBuiltinToggle
                        ? $"推测：游戏内置开关（待实机确认） · GameMaker {originTag} · {obj.DisplayName}"
                        : $"GameMaker {originTag} ({typeText}) · {obj.DisplayName}",
                    CanTrialWrite: allowWrite,
                    SourceName: v.SourceName,
                    Group: isBuiltinToggle || v.FieldScore >= 40 ? "核心状态" : v.FieldScore >= 16 ? "主要" : "",
                    EditScope: isBuiltinToggle ? "游戏开关" : "",
                    EvidenceRank: isBuiltinToggle ? 18 : 0,
                    CanLock: allowWrite)
                {
                    ShowInQuickPanel = isBuiltinToggle,
                    StorageBinding = $"0x{v.RValueAddress:X}:{typeText}",
                    LiveLockTarget = !v.IsBoolean,
                    ObservedSnapback = hasSnap,
                    RevertProne = hasSnap
                });
            }
            if (fields.Count == 0) continue;
            int numericCount = fields.Count(f => f.Type != "Bool" || f.EditScope == "游戏开关");
            activeLocksByIdentity.TryGetValue(obj.Identity, out var lockedFields);
            var player = new EnginePlayer(obj.Identity, 0, snapback.Annotate(obj.Identity, fields.ToArray(), lockedFields), obj.DisplayName,
                $"GameMaker {result.RuntimeKind} · {fields.Count} 项活体属性");
            ranked.Add((player, numericCount, order++));
        }

        // Sort live numeric objects ahead of Bool-only flag objects while preserving discovery rank order.
        return ranked
            .OrderByDescending(x => x.NumericCount > 0 ? 1 : 0)
            .ThenBy(x => x.Order)
            .Select((x, idx) => x.Player with { Slot = idx + 1 })
            .ToArray();
    }

    EngineWriteResult ApplyWrite(IMemorySource source, EngineWriteRequest write, bool allowWrite)
    {
        if (!allowWrite)
            return new(false, false, "当前进程未通过安全预检，拒绝写入。");
        if (source is NativeMemorySource && !write.UserInitiated && !write.GamePaused)
            return new(false, false, "缺少显式手动操作或暂停授权，拒绝写入。");
        if (write.StartTicks != source.StartTicks)
            return new(false, false, "目标进程会话已变化，拒绝写入。");
        if (!bindings.TryGetValue((write.Identity, write.Field), out var binding))
            return new(false, false, "未找到该字段的 GameMaker 实时绑定，请重新识别。");

        string expectedTypeText = RValueTypeText(binding.ExpectedRawKind, binding.IsBoolean);
        string expectedBinding = $"0x{binding.RValueAddress:X}:{expectedTypeText}";
        if (!string.IsNullOrEmpty(write.StorageBinding) && !string.Equals(write.StorageBinding, expectedBinding, StringComparison.Ordinal))
            return new(false, false, "字段存储绑定已变化，请核对当前读数后重新应用。");

        if (!VerifyVftable(source, binding.ObjectAddress, binding.ExpectedVftable)
            || !VerifyPointerGuard(source, binding.OwnerObjectPtrAddress, binding.ExpectedObjectPtr)
            || !VerifyPointerGuard(source, binding.DsMapNodeKeyPtrAddress, binding.ExpectedDsMapKeyAddress)
            || !VerifyPointerGuard(source, binding.ArrayDataPtrAddress, binding.ExpectedArrayDataPtr))
            return new(false, false, "目标 GameMaker 对象、ds_map 节点或数组已失效/已切换场景，请重新识别。");

        byte[] rv = new byte[16];
        if (!source.Read(binding.RValueAddress, rv, 16))
            return new(false, false, "无法读取目标 RValue 内存。");
        int rawKind = BinaryPrimitives.ReadInt32LittleEndian(rv.AsSpan(12, 4));
        if (rawKind != binding.ExpectedRawKind)
            return new(false, false, "目标 RValue 类型已变化，出于安全拦截写入。");

        if (!TryFormatRValue(rv, binding.ExpectedRawKind, binding.IsBoolean, out string currentText, out string typeText))
            return new(false, false, "无法解析当前 RValue 数值。");

        bool allowLiveLockDrift = write.PreparingLock && write.UserInitiated;
        bool allowLiveTickDrift = write.UserInitiated && !binding.IsBoolean
            && Godot4Trial.IsLiveTickDrift(write.ExpectedValue, currentText);
        if (!allowLiveLockDrift && !allowLiveTickDrift && !ValuesMatch(currentText, write.ExpectedValue, binding.IsBoolean))
            return new(false, false, $"当前实读值已变为 {currentText}（与预期 {write.ExpectedValue} 不符），已取消写入。", ObservedValue: currentText);

        if (!TryEncodeTargetRValue(write.NewValue, binding.ExpectedRawKind, binding.IsBoolean, out byte[] toWrite, out double targetNum))
            return new(false, false, "请输入有效的数值。", ObservedValue: currentText);

        var livePin = ResolveLockTarget(source, write.Identity, write.Field);
        if (livePin != null && locks.Conflicts(livePin))
            return new(false, false, "目标存储地址已被另一条锁定项占用，请先解除冲突锁定后再修改。", ObservedValue: currentText);

        locks.BeginTrial(write);

        if (!source.Write(binding.RValueAddress, toWrite))
            return new(true, false, "内存写入失败。", ObservedValue: currentText);

        byte[] readBack = new byte[16];
        if (!source.Read(binding.RValueAddress, readBack, 16))
            return new(true, false, "写入后回读失败。");

        if (!TryFormatRValue(readBack, binding.ExpectedRawKind, binding.IsBoolean, out string afterText, out _))
            return new(true, false, "写入后回读解析失败。");

        bool matches = TryExtractComparableNumber(readBack, binding.ExpectedRawKind, binding.IsBoolean, out double afterNum)
            && Math.Abs(afterNum - targetNum) <= 1e-6 * Math.Max(1d, Math.Abs(targetNum));

        bool lockPrepAccepted = false;
        if (!matches && write.PreparingLock && write.UserInitiated && !binding.IsBoolean)
        {
            int postKind = BinaryPrimitives.ReadInt32LittleEndian(readBack.AsSpan(12, 4));
            if (source.IsAlive && source.StartTicks == write.StartTicks
                && postKind == binding.ExpectedRawKind
                && VerifyVftable(source, binding.ObjectAddress, binding.ExpectedVftable)
                && VerifyPointerGuard(source, binding.OwnerObjectPtrAddress, binding.ExpectedObjectPtr)
                && VerifyPointerGuard(source, binding.DsMapNodeKeyPtrAddress, binding.ExpectedDsMapKeyAddress)
                && VerifyPointerGuard(source, binding.ArrayDataPtrAddress, binding.ExpectedArrayDataPtr))
            {
                matches = true;
                lockPrepAccepted = true;
            }
        }

        string msg = lockPrepAccepted
            ? "锁定准备已写入并完成 RValue 归属复核（数值随即被游戏重写，交由锁定持续接管）。"
            : matches
                ? "已写入 GameMaker RValue 并回读一致。"
                : $"已写入但回读为 {afterText}（可能被游戏逻辑重置，可尝试锁定或 DR0 补丁）。";
        var result = new EngineWriteResult(true, matches, msg,
            ObservedValue: lockPrepAccepted ? write.NewValue : afterText);
        observations.Add(new(DateTimeOffset.UtcNow, write.Identity, write.Field, typeText,
            currentText, write.NewValue, result));
        if (!write.PreparingLock)
            snapback.RecordApplied(write.Identity, write.Field, $"0x{binding.RValueAddress:X}:{typeText}", currentText, afterText, result);
        if (result.ReadBackMatches)
        {
            var pin = ResolveLockTarget(source, write.Identity, write.Field);
            if (pin != null)
            {
                var recordedRequest = write with
                {
                    Type = typeText,
                    StorageBinding = pin.Storage.Field.StorageBinding ?? write.StorageBinding
                };
                locks.RecordTrial(recordedRequest, result, pin);
            }
        }
        return result;
    }

    Godot4TrialTarget? ResolveLockTarget(IMemorySource source, string identity, string fieldName)
    {
        if (!bindings.TryGetValue((identity, fieldName), out var binding)) return null;
        if (!VerifyVftable(source, binding.ObjectAddress, binding.ExpectedVftable)) return null;
        if (!VerifyPointerGuard(source, binding.OwnerObjectPtrAddress, binding.ExpectedObjectPtr)) return null;
        if (!VerifyPointerGuard(source, binding.DsMapNodeKeyPtrAddress, binding.ExpectedDsMapKeyAddress)) return null;
        if (!VerifyPointerGuard(source, binding.ArrayDataPtrAddress, binding.ExpectedArrayDataPtr)) return null;

        byte[] rv = new byte[16];
        if (!source.Read(binding.RValueAddress, rv, 16)) return null;
        if (BinaryPrimitives.ReadInt32LittleEndian(rv.AsSpan(12, 4)) != binding.ExpectedRawKind) return null;

        if (!TryFormatRValue(rv, binding.ExpectedRawKind, binding.IsBoolean, out string current, out string typeText))
            return null;

        bool hasSnap = snapback.HasSnapback(identity, fieldName);
        var field = new EngineAttribute(binding.FieldName, current, typeText, binding.DisplayLabel, CanTrialWrite: true, CanLock: true)
        {
            StorageBinding = $"0x{binding.RValueAddress:X}:{typeText}",
            LiveLockTarget = !binding.IsBoolean,
            ObservedSnapback = hasSnap,
            RevertProne = hasSnap
        };
        // Guard bytes verify RValue.kind (+0x0C), owner vftable, CInstance.m_pObject, and optional DSMapNode.m_pKey / RefDynamicArrayOfRValue.pArray before every lock pulse!
        int payloadSize = RValuePayloadByteSize(binding.ExpectedRawKind);
        byte[] valBytes = rv[..payloadSize];
        byte[] kindGuard = BitConverter.GetBytes(binding.ExpectedRawKind);
        var contextGuards = new List<Godot4MemoryGuard>(4)
        {
            new(binding.ObjectAddress, BitConverter.GetBytes(binding.ExpectedVftable))
        };
        if (binding.OwnerObjectPtrAddress != 0)
            contextGuards.Add(new(binding.OwnerObjectPtrAddress, BitConverter.GetBytes(binding.ExpectedObjectPtr)));
        if (binding.DsMapNodeKeyPtrAddress != 0)
            contextGuards.Add(new(binding.DsMapNodeKeyPtrAddress, BitConverter.GetBytes(binding.ExpectedDsMapKeyAddress)));
        if (binding.ArrayDataPtrAddress != 0)
            contextGuards.Add(new(binding.ArrayDataPtrAddress, BitConverter.GetBytes(binding.ExpectedArrayDataPtr)));
        var storage = new Godot4Storage(binding.RValueAddress, valBytes, field, binding.RValueAddress + 12UL, kindGuard, ContextGuards: contextGuards);
        int kind = binding.ExpectedRawKind & 0x1F;
        bool integerOnly = binding.IsBoolean || kind is GameMakerRuntimeDiscovery.ValueInt32 or GameMakerRuntimeDiscovery.ValueInt64;
        (double min, double max) = binding.IsBoolean ? (0d, 1d)
            : kind == GameMakerRuntimeDiscovery.ValueInt32 ? (int.MinValue, int.MaxValue)
            : (-1e15, 1e15);
        return new Godot4TrialTarget(binding.Identity, $"{binding.Identity}:{binding.FieldName}", storage, min, max, integerOnly);
    }

    static string RValueTypeText(int expectedRawKind, bool isBool)
    {
        int kind = expectedRawKind & 0x1F;
        if (isBool || kind == GameMakerRuntimeDiscovery.ValueBool) return "Bool";
        if (kind == GameMakerRuntimeDiscovery.ValueInt32) return "Int32";
        if (kind == GameMakerRuntimeDiscovery.ValueInt64) return "Int64";
        return "Float64";
    }

    static bool VerifyVftable(IMemorySource source, ulong objAddr, ulong expectedVft)
    {
        if (objAddr < 0x10000UL || expectedVft == 0) return false;
        byte[] b = new byte[8];
        return source.Read(objAddr, b, 8) && BinaryPrimitives.ReadUInt64LittleEndian(b) == expectedVft;
    }

    static bool VerifyPointerGuard(IMemorySource source, ulong guardPtrAddr, ulong expectedVal)
    {
        if (guardPtrAddr == 0) return true;
        byte[] b = new byte[8];
        return source.Read(guardPtrAddr, b, 8) && BinaryPrimitives.ReadUInt64LittleEndian(b) == expectedVal;
    }

    static int RValuePayloadByteSize(int expectedRawKind) => (expectedRawKind & 0x1F) switch
    {
        GameMakerRuntimeDiscovery.ValueInt32 => 4,
        _ => 8
    };

    static bool TryFormatRValue(byte[] rv, int expectedRawKind, bool isBool, out string valueText, out string typeText)
    {
        valueText = "";
        int kind = expectedRawKind & 0x1F;
        if (isBool || kind == GameMakerRuntimeDiscovery.ValueBool)
        {
            double dval = BinaryPrimitives.ReadDoubleLittleEndian(rv.AsSpan(0, 8));
            if (!double.IsFinite(dval))
            {
                typeText = "Bool";
                return false;
            }
            valueText = dval != 0d ? "true" : "false";
            typeText = "Bool";
            return true;
        }
        if (kind == GameMakerRuntimeDiscovery.ValueInt32)
        {
            int iv = BinaryPrimitives.ReadInt32LittleEndian(rv.AsSpan(0, 4));
            valueText = iv.ToString(CultureInfo.InvariantCulture);
            typeText = "Int32";
            return true;
        }
        if (kind == GameMakerRuntimeDiscovery.ValueInt64)
        {
            long lv = BinaryPrimitives.ReadInt64LittleEndian(rv.AsSpan(0, 8));
            valueText = lv.ToString(CultureInfo.InvariantCulture);
            typeText = "Int64";
            return true;
        }
        double d = BinaryPrimitives.ReadDoubleLittleEndian(rv.AsSpan(0, 8));
        if (!double.IsFinite(d))
        {
            typeText = "Float64";
            return false;
        }
        valueText = FormatFloat64(d);
        typeText = "Float64";
        return true;
    }

    static bool TryExtractComparableNumber(byte[] rv, int expectedRawKind, bool isBool, out double num)
    {
        int kind = expectedRawKind & 0x1F;
        double dval = BinaryPrimitives.ReadDoubleLittleEndian(rv.AsSpan(0, 8));
        ulong qval = BinaryPrimitives.ReadUInt64LittleEndian(rv.AsSpan(0, 8));
        if (isBool || kind == GameMakerRuntimeDiscovery.ValueBool)
        {
            if (!double.IsFinite(dval))
            {
                num = 0d;
                return false;
            }
            num = dval != 0d ? 1d : 0d;
            return true;
        }
        return GameMakerRuntimeDiscovery.TryExtractNumericRValue(kind, dval, qval, out num);
    }

    static bool TryEncodeTargetRValue(string raw, int expectedRawKind, bool isBool, out byte[] bytes, out double targetNum)
    {
        bytes = [];
        targetNum = 0d;
        int kind = expectedRawKind & 0x1F;
        if (!TryParseTargetDouble(raw, isBool || kind == GameMakerRuntimeDiscovery.ValueBool, out double val))
            return false;

        if (kind == GameMakerRuntimeDiscovery.ValueInt32)
        {
            if (val is < int.MinValue or > int.MaxValue || Math.Truncate(val) != val) return false;
            int iv = (int)val;
            bytes = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, iv);
            targetNum = iv;
            return true;
        }
        if (kind == GameMakerRuntimeDiscovery.ValueInt64)
        {
            if (!long.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long lv))
                return false;
            if (lv is < -1_000_000_000_000_000L or > 1_000_000_000_000_000L) return false;
            bytes = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, lv);
            targetNum = lv;
            return true;
        }
        if (!isBool && kind != GameMakerRuntimeDiscovery.ValueBool && val is < -1e15 or > 1e15)
            return false;
        bytes = new byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(bytes, val);
        targetNum = val;
        return true;
    }

    static string FriendlyLabel(string sourceName, string? labelPrefix)
    {
        string? fieldZh = SaveFieldTranslator.TranslateCompoundToken(sourceName);
        string? prefixZh = string.IsNullOrWhiteSpace(labelPrefix) ? null : SaveFieldTranslator.TranslateCompoundToken(labelPrefix);
        if (!string.IsNullOrWhiteSpace(prefixZh) && !string.IsNullOrWhiteSpace(fieldZh))
            return $"推测：{prefixZh} · {fieldZh}";
        if (!string.IsNullOrWhiteSpace(fieldZh))
            return $"推测：{fieldZh}";
        if (!string.IsNullOrWhiteSpace(prefixZh))
            return $"推测：{prefixZh} · {sourceName}";
        return sourceName;
    }

    static string FormatFloat64(double value)
    {
        if (Math.Abs(value) < 1e-9) return "0";
        if (Math.Abs(value - Math.Round(value)) < 1e-6 && Math.Abs(value) < 1e15)
            return Math.Round(value).ToString("0", CultureInfo.InvariantCulture);
        return value.ToString("G9", CultureInfo.InvariantCulture);
    }

    static bool ValuesMatch(string current, string expected, bool isBool)
    {
        if (string.Equals(current.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        if (!isBool && double.TryParse(current, NumberStyles.Float, CultureInfo.InvariantCulture, out double a)
            && double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out double b)
            && double.IsFinite(a) && double.IsFinite(b))
            return Math.Abs(a - b) <= 1e-4 * Math.Max(1d, Math.Abs(b));
        return false;
    }

    static bool TryParseTargetDouble(string raw, bool isBool, out double value)
    {
        value = 0;
        string s = raw.Trim();
        if (isBool)
        {
            if (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1") { value = 1d; return true; }
            if (s.Equals("false", StringComparison.OrdinalIgnoreCase) || s == "0") { value = 0d; return true; }
            return false;
        }
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    EngineSnapshot Snapshot(EngineRequest request, BoundedReader budget, long ticks, string status,
        IReadOnlyList<EnginePlayer> players, bool complete, EngineWriteResult? writeResult = null,
        EngineLockStatus? lockReply = null, bool singleTrial = false, EngineDiscoveryProgress? discovery = null,
        bool lockPulseOnly = false)
    {
        return new EngineSnapshot(
            request.ProcessId, ticks, status, EngineLabel, Rule, players,
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, complete,
            WriteResult: writeResult, LockStatus: lockReply,
            WriteObservations: observations.Count == 0 ? null : observations.ToArray(),
            SingleTrialAvailable: singleTrial,
            ExperimentalLockAvailable: singleTrial || (lockReply ?? locks.Status).Active,
            Discovery: discovery, LockPulseOnly: lockPulseOnly);
    }
}
