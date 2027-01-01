// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using CheatL.Core;

namespace CheatL.GodotProbe;

/// <summary>
/// Read-only-by-default generic native PE adapter exposing verified PE export global scalars and
/// MSVC x86/x64 RTTI vftable class instances, with strict identity/vptr/original-value write guards.
/// </summary>
internal sealed class NativeAdapterSession : IProbeAdapter, IProbeScalarAddressResolver
{
    const string EngineLabel = "原生 PE（代码结构反演 / RTTI / 导出）";
    const string Rule = "只读 PE 活体代码字符串反演、导出全局变量与 MSVC RTTI 虚表实例";
    const long AutoRebindCooldownMs = 3000;

    sealed record NativeFieldBinding(
        string Identity,
        string FieldName,
        ulong Address,
        NumberKind Kind,
        ulong? GuardVptrAddress,
        ulong? ExpectedVftable,
        int PointerWidthBytes,
        string DisplayLabel,
        string SourceName,
        bool IsBoolean = false,
        IReadOnlyList<NativeCVarSideEffect>? SideEffects = null,
        bool IsDynamicCompanion = false,
        ulong OwnerBaseAddress = 0,
        ulong ExpectedModuleBase = 0,
        int ExpectedModuleLength = 0,
        ulong GuardInlineAddress = 0,
        byte[]? ExpectedInlineGuardBytes = null);

    readonly Godot4LockSession locks;
    readonly WriteSnapbackTracker snapback = new();
    readonly List<EngineWriteObservation> observations = [];
    readonly Dictionary<(string Identity, string Field), NativeFieldBinding> bindings = [];
    NativePeDiscoveryResult? cached;
    NativeCodeStructAnalysis? cachedCode;
    NativeEcsDiscoveryResult? cachedEcs;
    IReadOnlyList<BoundBlueprintInstance>? cachedBaseBound;
    IReadOnlyList<BoundBlueprintInstance>? cachedBound;
    IReadOnlyList<NativeBlueprintInstanceFinder.SaveCorroboratedLiveScalar>? cachedSaveGlobals;
    bool? compatible;
    long lastAntiCheatInspectMs;
    const long AntiCheatPulseRecheckMs = 1_000;
    long lastAutoRebindTick;
    long lastEcsRefreshTick;
    const long EcsRefreshIntervalMs = 2_000;

    internal NativeAdapterSession()
    {
        locks = new(observeWrite: (request, result) => observations.Add(new(DateTimeOffset.UtcNow, request.Identity,
            request.Field, request.Type, request.ExpectedValue, request.NewValue, result)));
    }

    static string ExpectedStorageBinding(NativeFieldBinding b) =>
        $"0x{b.Address:X}:{(b.IsBoolean ? "Bool" : b.Kind.ToString())}";

    static bool MatchesStorageBinding(NativeFieldBinding b, string? storageBinding) =>
        string.IsNullOrEmpty(storageBinding)
        || string.Equals(ExpectedStorageBinding(b), storageBinding, StringComparison.OrdinalIgnoreCase);

    static bool VerifyOwningModule(IMemorySource source, NativeFieldBinding b)
    {
        if (b.ExpectedModuleBase == 0 || b.ExpectedModuleLength <= 0) return true;
        foreach (var m in source.Modules)
        {
            if (m.Address == b.ExpectedModuleBase && m.Length == b.ExpectedModuleLength)
                return true;
        }
        return false;
    }

    static (ulong Base, int Length) FindOwningModule(IMemorySource source, ulong address)
    {
        foreach (var m in source.Modules)
        {
            if (m.Length > 0 && address >= m.Address && address < m.Address + (ulong)m.Length)
                return (m.Address, m.Length);
        }
        return (0, 0);
    }

    public bool TryResolveScalarAddress(string identity, string fieldName, string? storageBinding, out ulong address, out int valueSize)
    {
        address = 0;
        valueSize = 4;
        NativeFieldBinding? b = null;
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
        address = b.Address;
        valueSize = Numbers.Size(b.Kind);
        return address >= 0x10000UL && valueSize is 1 or 2 or 4 or 8;
    }

    internal static bool MatchesSource(IMemorySource source) => NativePeRttiDiscovery.MatchesSource(source);

    public EngineSnapshot Handle(IMemorySource source, BoundedReader budget, EngineRequest request)
    {
        observations.Clear();
        long ticks = source.StartTicks;
        EngineLockStatus? lockReply = null;
        if (request.Lock is { Action: "disable" or "remove" } release)
            lockReply = locks.Handle(source, ticks, release, _ => null);
        if (request.Rediscover)
        {
            lockReply = locks.Stop("已重新识别原生 PE，锁定已解除。");
            cached = null;
            cachedCode = null;
            cachedEcs = null;
            cachedBaseBound = null;
            cachedBound = null;
            cachedSaveGlobals = null;
            lastAutoRebindTick = 0;
            bindings.Clear();
            snapback.Clear();
        }
        if (request.WatchOnly)
            lockReply = locks.Stop("仅观察，锁定已解除。");
        if (request.Write != null && request.Lock != null)
            return Snapshot(request, budget, ticks, "一次只能执行一种修改操作。", [], complete: false, lockReply: lockReply);

        bool initializedCache = false;
        cachedCode ??= NativeCodeStructAnalyzer.AnalyzeProcess(source);
        if (cached is null)
        {
            cached = NativePeRttiDiscovery.Discover(source, budget, cachedCode);
            initializedCache = true;
        }
        var currentRtti = cached;
        if (cachedEcs is null && cachedCode is not null)
        {
            cachedEcs = NativeEcsBlueprintBinder.Discover(source, currentRtti, cachedCode);
            lastEcsRefreshTick = Environment.TickCount64;
        }
        else if (!request.LockPulseOnly && request.Write == null && !request.WatchOnly && cachedCode is not null
            && cachedEcs is { Fields.Count: > 0 }
            && Environment.TickCount64 - lastEcsRefreshTick >= EcsRefreshIntervalMs)
        {
            var refreshedEcs = NativeEcsBlueprintBinder.Discover(source, currentRtti, cachedCode);
            if (refreshedEcs is { Fields.Count: > 0 })
                cachedEcs = refreshedEcs;
            lastEcsRefreshTick = Environment.TickCount64;
        }
        if (cachedBaseBound is null)
        {
            cachedBaseBound = BindCodeBlueprints(source, cachedCode, out var saveGlobals);
            cachedSaveGlobals = saveGlobals;
            initializedCache = true;
        }
        if (initializedCache)
            lastAutoRebindTick = Environment.TickCount64;
        // Re-enrich companion / active-weapon bindings on each refresh (< 0.5 ms) so weapon switches track live!
        cachedBound = cachedBaseBound.Count > 0 && cachedCode is not null
            ? NativeBlueprintInstanceFinder.EnrichWithCompanionObjects(source, cachedBaseBound, cachedCode)
            : cachedBaseBound;
        // Refresh dynamic bound-entity addresses in `bindings` BEFORE ApplyWrite and lock enable/pulse so
        // ResolveLockTarget always sees the latest live companion / active-weapon addresses!
        SyncBoundEntityBindings(source, cachedBound, cachedCode);
        long acNowMs = Environment.TickCount64;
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
            writeResult = request.WatchOnly
                ? new(false, false, "仅观察模式，未执行写入。")
                : ApplyWrite(source, write, compatible == true);

        if (request.Lock is { Action: "enable" or "pulse" } activeLock)
        {
            bool isPulse = activeLock.Action == "pulse";
            lockReply = compatible == true
                ? locks.HandlePinned(source, ticks, activeLock,
                    pin => ResolveLockTarget(source, pin.Identity, pin.Storage.Field.Name),
                    follow: (pin, _) =>
                    {
                        var next = ResolveLockTarget(source, pin.Identity, pin.Storage.Field.Name);
                        if (next is not null)
                        {
                            if (next.Storage.Address == pin.Storage.Address)
                                return new LockLocation(Target: next);
                            // Only permit address relocation for dynamic companion/active-weapon fields belonging to the SAME
                            // parent entity (matching OwnerBaseAddress in Fingerprint) with a verified guard;
                            // never silently migrate a static/positional blueprint slot onto a shifted sibling instance.
                            if (bindings.TryGetValue((pin.Identity, pin.Storage.Field.Name), out var liveBinding)
                                && liveBinding.IsDynamicCompanion
                                && next.Storage.GuardAddress != 0
                                && string.Equals(next.Fingerprint, pin.Fingerprint, StringComparison.Ordinal))
                                return new LockLocation(Target: next);
                            return null;
                        }
                        if (isPulse && pin.Identity.StartsWith("native:code-bp:", StringComparison.Ordinal)
                            && pin.Storage.GuardAddress != 0)
                            return new LockLocation(Waiting: true, Message: "等待当前激活装备恢复字段绑定");
                        return null;
                    })
                : locks.Stop("检测到反作弊组件，原生写入与锁定不可用。");
            if (compatible == true && observations.Count > 0)
                MirrorLockWriteSideEffects(source);
        }

        if (request.LockPulseOnly && request.Lock is { Action: "pulse" } && lockReply != null)
        {
            return Snapshot(request, budget, ticks, lockReply.Message, [], complete: true,
                lockReply: lockReply, singleTrial: compatible == true, lockPulseOnly: true);
        }

        if (!request.LockPulseOnly && request.Write == null && !request.Rediscover && !request.WatchOnly
            && (request.Lock == null || request.Lock.Action == "pulse")
            && Environment.TickCount64 - lastAutoRebindTick >= AutoRebindCooldownMs)
        {
            bool rttiStale = IsRttiCacheStale(source, cached);
            bool boundStale = IsBoundCacheStale(source, cachedBaseBound, cachedCode);
            bool incremental = request.IncrementalDiscovery;
            if (rttiStale || boundStale || incremental)
            {
                lastAutoRebindTick = Environment.TickCount64;
                if (rttiStale || incremental)
                    cached = NativePeRttiDiscovery.Discover(source, budget, cachedCode);
                if (cachedCode is not null)
                    cachedEcs = NativeEcsBlueprintBinder.Discover(source, cached, cachedCode);
                if ((boundStale || incremental) && cachedCode is not null)
                {
                    cachedBaseBound = BindCodeBlueprints(source, cachedCode, out var refreshedGlobals);
                    cachedSaveGlobals = refreshedGlobals;
                    cachedBound = cachedBaseBound.Count > 0
                        ? NativeBlueprintInstanceFinder.EnrichWithCompanionObjects(source, cachedBaseBound, cachedCode)
                        : cachedBaseBound;
                    SyncBoundEntityBindings(source, cachedBound, cachedCode);
                }
            }
        }

        var players = BuildPlayers(source, cached, cachedCode, cachedEcs, cachedBound, cachedSaveGlobals, compatible == true);
        bool hasAny = players.Any(p => p.Fields.Count > 0);
        long visited = Math.Max(1L, cached.FilteredNoiseClasses + cached.Instances.Count + cached.ExportGlobals.Count
            + (cachedCode?.Blueprints.Count ?? 0) + (cachedCode?.StaticGlobals.Count ?? 0) + (cachedBound?.Count ?? 0)
            + (cachedEcs?.Fields.Count ?? 0));
        var discovery = new EngineDiscoveryProgress(visited, visited, CompletedSweeps: 1, CollectedObjects: players.Count, Targeted: false);
        string codeNote = cachedCode is { Blueprints.Count: > 0 }
            ? $"；活体代码反演 {cachedCode.Blueprints.Count} 组结构体（{cachedCode.Blueprints.Sum(b => b.Fields.Count)} 字段）"
            : "";
        string ecsNote = cachedEcs is { Fields.Count: > 0 }
            ? $"、活体 ECS 玩家组件 {cachedEcs.PlayerComponentsFound + cachedEcs.EquippedComponentsFound} 个（{cachedEcs.Fields.Count} 项精准字段）"
            : "";
        string boundNote = cachedBound is { Count: > 0 }
            ? $"、活体实体定位 {cachedBound.Count} 个"
            : "";
        string cvarNote = cached.TemplatedCVars is { Count: > 0 }
            ? $"、{cached.TemplatedCVars.Count} 项控制台规则变量"
            : "";
        string invNote = cached.InventoryItems is { Count: > 0 }
            ? $"、{cached.InventoryItems.Count} 项背包与弹药"
            : "";
        string resNote = cached.NamedResources is { Count: > 0 }
            ? $"、{cached.NamedResources.Count} 项资源与货币"
            : "";
        string status = hasAny
            ? $"原生 PE 已发现 {cached.ExportGlobals.Count} 项导出全局、{cached.Instances.Count} 个 RTTI 实例{cvarNote}{resNote}{invNote}、{cachedCode?.StaticGlobals.Count ?? 0} 项代码静态全局{ecsNote}{boundNote}{codeNote}。"
            : $"未发现直接可绑定的 RTTI/静态全局{codeNote}；请转第 2 页「代码结构反演 / 多值联合」或第 3 页「游戏数据表」。";

        return Snapshot(request, budget, ticks, status, players, complete: true, writeResult: writeResult,
            lockReply: lockReply ?? locks.Status, singleTrial: hasAny && compatible == true, discovery: discovery);
    }

    public EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long ticks, Exception error)
    {
        var lockReply = locks.Stop("原生读取异常，已解除锁定。");
        cached = null;
        cachedCode = null;
        cachedEcs = null;
        cachedBaseBound = null;
        cachedBound = null;
        cachedSaveGlobals = null;
        lastAutoRebindTick = 0;
        compatible = null;
        lastAntiCheatInspectMs = 0;
        bindings.Clear();
        snapback.Clear();
        EngineWriteResult? failedWrite = request.Write != null
            ? new(false, false, $"原生读取异常（{error.Message}）；没有写入。")
            : null;
        return Snapshot(request, budget, ticks, error.Message, [], complete: false,
            writeResult: failedWrite, lockReply: lockReply);
    }

    public void Dispose()
    {
        locks.Stop("原生会话已释放。");
        locks.Dispose();
        cached = null;
        cachedCode = null;
        cachedEcs = null;
        cachedBaseBound = null;
        cachedBound = null;
        cachedSaveGlobals = null;
        bindings.Clear();
        snapback.Clear();
    }

    static IReadOnlyList<BoundBlueprintInstance> BindCodeBlueprints(
        IMemorySource source,
        NativeCodeStructAnalysis? code,
        out IReadOnlyList<NativeBlueprintInstanceFinder.SaveCorroboratedLiveScalar> saveGlobals)
    {
        saveGlobals = [];
        if (code is not { Blueprints.Count: > 0 }) return [];

        IReadOnlyList<BlueprintRecordFingerprint> saveFps = [];
        IReadOnlyList<byte[]> saveStreams = [];
        if (!string.IsNullOrWhiteSpace(source.ExecutablePath))
        {
            var corr = NativeBlueprintInstanceFinder.CorroborateLatestSaveDetailed(source, source.ExecutablePath);
            saveGlobals = corr.Globals;
            saveFps = corr.SaveFingerprints;
            saveStreams = corr.LargeStreams;
        }

        // Tier 1: Zero-input live character/player structural plausibility binding (with optional save-stream corroboration)
        var structural = NativeBlueprintInstanceFinder.BindByStructuralPlausibility(
            source, code.Blueprints, saveLargeStreams: saveStreams);

        // Tier 2: Data-table + structured save fingerprints (merged without overlapping addresses)
        var fps = new List<BlueprintRecordFingerprint>(saveFps);
        fps.AddRange(NativeBlueprintInstanceFinder.LoadFingerprintsFromInstallDir(source.ExecutablePath));
        var fromTables = fps.Count > 0
            ? NativeBlueprintInstanceFinder.BindByRecordFingerprints(source, code.Blueprints, fps)
            : [];

        if (structural.Count == 0) return fromTables;
        if (fromTables.Count == 0) return structural;

        var merged = new List<BoundBlueprintInstance>(structural);
        var seenBases = new HashSet<ulong>(structural.Select(s => s.BaseAddress));
        foreach (var t in fromTables)
        {
            if (seenBases.Add(t.BaseAddress))
                merged.Add(t);
        }
        return merged;
    }

    static bool IsInternalEngineEntityField(string fieldName)
    {
        string low = fieldName.ToLowerInvariant();
        if (low is "weaponmodel" or "viewmodel" or "weapons" or "model" or "modelindex" or "colormap"
            or "skin" or "body" or "effects" or "flags" or "spawnflags" or "fixangle" or "movetype"
            or "solid" or "takedamage" or "deadflag" or "framerate" or "pitch_speed" or "yaw_speed"
            or "idealpitch" or "idealyaw" or "sequence" or "gaitsequence" or "impulse" or "button"
            or "oldbuttons" or "waterlevel" or "watertype" or "dmg_take" or "dmg_save" or "dmgtime"
            or "air_finished" or "pain_finished" or "radsuit_finished" or "ltime" or "nextthink"
            or "animtime" or "frame" or "rendermode" or "renderamt" or "renderfx" or "ideal_yaw"
            or "ideal_pitch" or "light_level" or "gamestate" or "groupinfo" or "weaponanim"
            or "bInDuck" or "binduck" or "fltimesteepsound" or "flswimtime" or "flducktime"
            or "pushmsec" or "controller" or "blending" or "teleport_time" or "noise" or "noise1"
            or "noise2" or "noise3" or "fuser1" or "fuser2" or "fuser3" or "fuser4"
            or "iuser1" or "iuser2" or "iuser3" or "iuser4")
            return true;
        return low.StartsWith("iuser", StringComparison.Ordinal) || low.StartsWith("fuser", StringComparison.Ordinal);
    }

    static int ScoreEntityFieldPriority(BoundBlueprintField f)
    {
        string low = f.FieldName.ToLowerInvariant();
        if (low is "health" or "hp" or "max_health" or "max_hp" or "money" or "gold" or "armorvalue" or "armor" or "shield")
            return 100;
        if (low is "m_iclip" or "clip" || low.StartsWith("m_rgammo", StringComparison.Ordinal))
            return 95;
        if (low is "mp" or "max_mp" or "mana" or "stamina" or "level" or "exp" or "gravity" or "maxspeed" or "frags" or "score" or "speed")
            return 75;
        if (IsInternalEngineEntityField(f.FieldName)) return 5;
        return f.IsLikelyGameplay ? 40 : 15;
    }

    static string FriendlyEntityLabel(string fieldName)
    {
        string low = fieldName.ToLowerInvariant();
        if (low == "m_iclip") return "弹匣子弹 (m_iClip)";
        if (low == "m_rgammo" || low.StartsWith("m_rgammo[", StringComparison.Ordinal)) return $"备用子弹 ({fieldName})";
        if (low == "money") return "金钱 (Money)";
        if (low == "health") return "生命 (health)";
        if (low == "max_health") return "最大生命 (max_health)";
        if (low == "armorvalue") return "护甲 (armorvalue)";
        if (low == "gravity") return "重力 (gravity)";
        if (low == "frags") return "击杀/得分 (frags)";
        return fieldName;
    }

    static string ClassifyInventoryItemGroup(string containerClass, string itemId)
    {
        string low = itemId.ToLowerInvariant();
        string cLow = containerClass.ToLowerInvariant();
        if (low.Contains("bullet", StringComparison.Ordinal) || low.Contains("ammo", StringComparison.Ordinal)
            || low.Contains("arrow", StringComparison.Ordinal) || low.Contains("bolt", StringComparison.Ordinal))
            return "弹药与箭矢";
        if (low.Contains("lockpick", StringComparison.Ordinal) || low.Contains("craft", StringComparison.Ordinal)
            || low.Contains("upgrade", StringComparison.Ordinal) || low.Contains("component", StringComparison.Ordinal)
            || low.Contains("fuel", StringComparison.Ordinal) || low.Contains("medkit", StringComparison.Ordinal)
            || low.Contains("bandage", StringComparison.Ordinal) || low.Contains("potion", StringComparison.Ordinal)
            || low.Contains("consumable", StringComparison.Ordinal) || low.Contains("grenade", StringComparison.Ordinal)
            || low.Contains("molotov", StringComparison.Ordinal))
            return "制作材料与道具";
        if (cLow.Contains("ammo", StringComparison.Ordinal))
            return "弹药与箭矢";
        return "背包物品";
    }

    static int CoreSemanticDisplayOrder(string canonicalKey) => canonicalKey.ToLowerInvariant() switch
    {
        "health" => 1,
        "maxhealth" => 2,
        "stamina" => 3,
        "maxstamina" => 4,
        "money" => 5,
        "mana" => 6,
        "maxmana" => 7,
        "shield" => 8,
        "maxshield" => 9,
        "armor" => 10,
        "maxarmor" => 11,
        "fury" => 12,
        "maxfury" => 13,
        "oxygen" => 14,
        "maxoxygen" => 15,
        "immunity" => 16,
        "maximmunity" => 17,
        "hunger" => 18,
        "maxhunger" => 19,
        _ => 50
    };

    IReadOnlyList<EnginePlayer> BuildPlayers(IMemorySource source, NativePeDiscoveryResult discovery,
        NativeCodeStructAnalysis? codeAnalysis, NativeEcsDiscoveryResult? ecsDiscovery,
        IReadOnlyList<BoundBlueprintInstance>? boundBlueprints,
        IReadOnlyList<NativeBlueprintInstanceFinder.SaveCorroboratedLiveScalar>? saveGlobals, bool writeAllowed)
    {
        bindings.Clear();
        var activeLocks = locks.Status.Entries?.Where(e => e.Active).Select(e => e.Field)
            .ToHashSet(StringComparer.Ordinal);
        var players = new List<EnginePlayer>();
        int slot = 0;

        if (boundBlueprints is { Count: > 0 })
        {
            int bpNo = 0;
            foreach (var inst in boundBlueprints.Take(8))
            {
                bpNo++;
                string id = $"native:code-bp:{inst.BlueprintId}#{bpNo}";
                var fields = new List<EngineAttribute>();
                foreach (var f in inst.Fields.Where(x => !x.IsLikelyInternalNoise && !IsInternalEngineEntityField(x.FieldName))
                    .OrderByDescending(ScoreEntityFieldPriority)
                    .ThenBy(x => x.OffsetBytes)
                    .Take(24))
                {
                    if (!TryReadCurrent(source, f.Address, f.Kind, out string current)) continue;
                    string sourceName = f.FieldName.Contains('[') ? f.FieldName[..f.FieldName.IndexOf('[')] : f.FieldName;
                    string fieldName = f.DynamicResolver is { ArrayCount: > 0 } ? sourceName : f.FieldName;
                    if (bindings.ContainsKey((id, fieldName))) fieldName = $"{fieldName}+0x{f.OffsetBytes:X}";
                    string label = FriendlyEntityLabel(fieldName);
                    var (modBase, modLen) = f.GuardVptrAddress is null ? FindOwningModule(source, f.Address) : (0UL, 0);
                    bool isDynamicCompanion = f.DynamicResolver != null
                        || (f.GuardVptrAddress is ulong gv && gv != inst.BaseAddress);
                    bindings[(id, fieldName)] = new NativeFieldBinding(
                        id, fieldName, f.Address, f.Kind, f.GuardVptrAddress, f.ExpectedVftable,
                        codeAnalysis?.PointerWidthBytes ?? 4, label, sourceName,
                        IsDynamicCompanion: isDynamicCompanion,
                        OwnerBaseAddress: inst.BaseAddress,
                        ExpectedModuleBase: modBase, ExpectedModuleLength: modLen);
                    fields.Add(new EngineAttribute(
                        Name: fieldName,
                        Value: current,
                        Type: f.Kind.ToString(),
                        Label: label,
                        Note: $"活体代码/反射结构体定位（+0x{f.OffsetBytes:X} · {inst.Evidence}）；含义与游戏效果待核对",
                        CanTrialWrite: writeAllowed,
                        SourceName: sourceName,
                        Group: inst.InstanceLabel)
                    {
                        ShowInQuickPanel = true,
                        StorageBinding = $"0x{f.Address:X}:{f.Kind}",
                        Structure = new AttributeStructure(OwnerClassToken: inst.BlueprintId, Topology: "code_blueprint", StorageKind: f.Kind.ToString())
                    });
                }
                if (fields.Count > 0)
                {
                    players.Add(new EnginePlayer(id, slot++, snapback.Annotate(id, fields.ToArray()),
                        inst.InstanceLabel,
                        $"活体角色/实体实例（{fields.Count} 项字段 · {inst.Evidence}）"));
                }
            }
        }

        if (saveGlobals is { Count: > 0 })
        {
            const string id = "native:save-globals";
            var fields = new List<EngineAttribute>();
            foreach (var sg in saveGlobals.Take(12))
            {
                if (!TryReadCurrent(source, sg.Address, sg.Kind, out string current)) continue;
                string fieldName = $"save.{sg.Label}";
                if (bindings.ContainsKey((id, fieldName))) fieldName = $"save.0x{sg.Address:X}";
                var (sgModBase, sgModLen) = FindOwningModule(source, sg.Address);
                bindings[(id, fieldName)] = new NativeFieldBinding(
                    id, fieldName, sg.Address, sg.Kind, null, null, codeAnalysis?.PointerWidthBytes ?? 4,
                    sg.Label, "gold", ExpectedModuleBase: sgModBase, ExpectedModuleLength: sgModLen);
                fields.Add(new EngineAttribute(
                    Name: fieldName,
                    Value: current,
                    Type: sg.Kind.ToString(),
                    Label: sg.Label,
                    Note: sg.Evidence,
                    CanTrialWrite: writeAllowed,
                    SourceName: "gold",
                    Group: "存档印证全局")
                {
                    ShowInQuickPanel = true,
                    StorageBinding = $"0x{sg.Address:X}:{sg.Kind}",
                    Structure = new AttributeStructure(OwnerClassToken: "save_corroborated", Topology: "static_global", StorageKind: sg.Kind.ToString())
                });
            }
            if (fields.Count > 0)
                players.Add(new EnginePlayer(id, slot++, snapback.Annotate(id, fields.ToArray()), "存档双向印证全局", $"{fields.Count} 项已定位标量"));
        }

        // Synthesize Slot 0 "玩家实时状态与核心开关" from verified ECS blueprint fields (highest fidelity)
        // and/or verified live RTTI player/vital/wallet components + top boolean switches.
        var semanticCandidates = discovery.Instances
            .Where(i => i.SemanticFields is { Count: > 0 } && VerifyVptr(source, i.InstanceAddress, i.ClassInfo.VftableAddress, i.ClassInfo.PointerWidthBytes))
            .OrderByDescending(i => i.IsRootOwned)
            .ThenByDescending(i => i.SemanticFields!.Any(sf => sf.NumericValue >= 10.0))
            .ThenByDescending(i => i.ClassInfo.RelevanceScore)
            .ToArray();

        bool hasEcsCore = ecsDiscovery is { Fields.Count: > 0 };
        bool hasNamedResources = discovery.NamedResources is { Count: > 0 };
        if (hasEcsCore || semanticCandidates.Length > 0 || hasNamedResources)
        {
            const string coreId = "native:player-core";
            var coreFields = new List<EngineAttribute>();
            var usedCanonical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (hasNamedResources)
            {
                foreach (var res in discovery.NamedResources!)
                {
                    if (!VerifyInlineGuard(source, res.GuardNameAddress, res.ExpectedGuardNameBytes)) continue;
                    if (!TryReadCurrent(source, res.ValueAddress, res.Kind, out string current)) continue;
                    string fieldName = $"wallet.{res.ResourceName}";
                    if (bindings.ContainsKey((coreId, fieldName))) continue;
                    string displayLabel = res.ResourceName.Equals("torchlight", StringComparison.OrdinalIgnoreCase)
                        ? "火把亮度"
                        : $"资源 · {res.ResourceName}";
                    bindings[(coreId, fieldName)] = new NativeFieldBinding(
                        coreId, fieldName, res.ValueAddress, res.Kind, null, null,
                        discovery.PointerWidthBytes, displayLabel, res.ResourceName,
                        GuardInlineAddress: res.GuardNameAddress,
                        ExpectedInlineGuardBytes: res.ExpectedGuardNameBytes);
                    coreFields.Add(new EngineAttribute(
                        Name: fieldName,
                        Value: current,
                        Type: res.Kind.ToString(),
                        Label: displayLabel,
                        Note: $"静态根值类型资源数组（{res.SourceLabel} · 键名守卫）；修改后实际游戏效果待实机核对",
                        CanTrialWrite: writeAllowed,
                        SourceName: res.ResourceName,
                        Group: "资源与货币",
                        EvidenceRank: res.PriorityScore >= 95 ? 12 : 10,
                        CanLock: writeAllowed)
                    {
                        ShowInQuickPanel = true,
                        StorageBinding = $"0x{res.ValueAddress:X}:{res.Kind}",
                        Structure = new AttributeStructure(OwnerClassToken: "Wallet", Topology: "rtti_wallet", StorageKind: res.Kind.ToString())
                    });
                }
            }

            if (hasEcsCore)
            {
                foreach (var ef in ecsDiscovery!.Fields)
                {
                    if (!VerifyVptr(source, ef.InstanceAddress, ef.VftableAddress, ef.PointerWidthBytes)) continue;
                    if (!TryReadCurrent(source, ef.Address, ef.Kind, ef.IsBoolean, out string current)) continue;
                    string fieldName = $"ecs.{ef.ComponentClassName}.{ef.FieldName}";
                    if (bindings.ContainsKey((coreId, fieldName))) continue;
                    string typeText = ef.IsBoolean ? "Bool" : ef.Kind.ToString();
                    string provenance = $"{ef.ComponentClassName}+0x{ef.OffsetBytes:X}";
                    bindings[(coreId, fieldName)] = new NativeFieldBinding(
                        coreId, fieldName, ef.Address, ef.Kind, ef.InstanceAddress, ef.VftableAddress,
                        ef.PointerWidthBytes, ef.FieldName, ef.SourceName,
                        IsBoolean: ef.IsBoolean,
                        IsDynamicCompanion: ef.IsEquippedItem,
                        OwnerBaseAddress: ef.OwnerEntityAddress);
                    usedCanonical.Add(ef.SourceName);
                    if (ef.SourceName.Equals("hp", StringComparison.OrdinalIgnoreCase)) usedCanonical.Add("Health");
                    if (ef.SourceName.Equals("max_hp", StringComparison.OrdinalIgnoreCase)) usedCanonical.Add("MaxHealth");
                    if (ef.SourceName.Equals("money", StringComparison.OrdinalIgnoreCase)) usedCanonical.Add("Money");
                    if (ef.SourceName.Equals("mana", StringComparison.OrdinalIgnoreCase)) usedCanonical.Add("Mana");
                    if (ef.SourceName.Equals("mana_max", StringComparison.OrdinalIgnoreCase)) usedCanonical.Add("MaxMana");

                    int rank = ef.PriorityScore >= 100 ? 12 : ef.PriorityScore >= 85 ? 11 : ef.PriorityScore >= 70 ? 10 : 9;
                    string scaleNote = ef.EditScale != 1.0 ? $" · 已按界面倍率 ×{ef.EditScale:G} 换算" : "";
                    coreFields.Add(new EngineAttribute(
                        Name: fieldName,
                        Value: current,
                        Type: typeText,
                        Label: ef.FieldName,
                        Note: $"ECS 活体组件反射定位（{provenance} · 虚表守卫{scaleNote}）；实际游戏效果待实机核对",
                        CanTrialWrite: writeAllowed,
                        SourceName: ef.SourceName,
                        Group: ef.IsEquippedItem ? "当前装备状态" : "玩家实时状态",
                        EditScale: ef.EditScale,
                        EvidenceRank: rank,
                        CanLock: writeAllowed)
                    {
                        ShowInQuickPanel = true,
                        StorageBinding = $"0x{ef.Address:X}:{typeText}",
                        Structure = new AttributeStructure(OwnerClassToken: ef.ComponentClassName, Topology: "ecs_blueprint", StorageKind: typeText)
                    });
                }
            }

            if (!hasEcsCore)
            {
                // When active named party members (with live non-zero header fields like transform/HUD) exist,
                // keep Slot 0 focused on active party members (up to 4) rather than unspawned town/recruit pool slots!
                static bool IsActiveNamedInstance(NativeRttiInstance inst) =>
                    !string.IsNullOrEmpty(inst.InstanceDisplayName)
                    && inst.Fields.Count(f => double.TryParse(f.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) && Math.Abs(dv) > 0.01 && Math.Abs(dv) < 1_000_000) >= 3;
                bool anyActiveNamed = semanticCandidates.Any(IsActiveNamedInstance);
                var activeSlot0NamedSet = new HashSet<ulong>(
                    semanticCandidates
                        .Where(i => !string.IsNullOrEmpty(i.InstanceDisplayName) && (!anyActiveNamed || IsActiveNamedInstance(i)))
                        .Take(4)
                        .Select(i => i.InstanceAddress));

                var orderedSem = semanticCandidates
                    .Where(inst => string.IsNullOrEmpty(inst.InstanceDisplayName) || activeSlot0NamedSet.Contains(inst.InstanceAddress))
                    .SelectMany(inst => inst.SemanticFields!.Select(sf => (Inst: inst, Field: sf)))
                    .OrderByDescending(x => !string.IsNullOrEmpty(x.Inst.InstanceDisplayName))
                    .ThenBy(x => x.Inst.InstanceDisplayName ?? "", StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => CoreSemanticDisplayOrder(x.Field.CanonicalKey))
                    .ThenByDescending(x => x.Inst.IsRootOwned)
                    .ThenByDescending(x => x.Field.ConfidenceRank)
                    .ThenByDescending(x => string.Equals(x.Field.CanonicalKey, "Money", StringComparison.OrdinalIgnoreCase) ? x.Field.NumericValue : (x.Field.NumericValue >= 10.0 ? 1.0 : 0.0));

                foreach (var (inst, sf) in orderedSem)
                {
                    string? heroName = inst.InstanceDisplayName;
                    string dedupKey = string.IsNullOrEmpty(heroName) ? sf.CanonicalKey : $"{heroName}.{sf.CanonicalKey}";
                    if (!usedCanonical.Add(dedupKey)) continue;
                    if (!TryReadCurrent(source, sf.Address, sf.Kind, out string current)) continue;
                    string fieldName = string.IsNullOrEmpty(heroName) ? $"rtti.{sf.CanonicalKey}" : $"rtti.{heroName}.{sf.CanonicalKey}";
                    if (bindings.ContainsKey((coreId, fieldName))) continue;
                    string provenance = $"{inst.ClassInfo.ClassName}{sf.OffsetLabel}";
                    string label = string.IsNullOrEmpty(heroName)
                        ? provenance
                        : $"{heroName} · {FriendlyInlineStatZh(sf.CanonicalKey)}";
                    bindings[(coreId, fieldName)] = new NativeFieldBinding(
                        coreId, fieldName, sf.Address, sf.Kind, inst.InstanceAddress, inst.ClassInfo.VftableAddress,
                        inst.ClassInfo.PointerWidthBytes, label, sf.CanonicalKey);
                    coreFields.Add(new EngineAttribute(
                        Name: fieldName,
                        Value: current,
                        Type: sf.Kind.ToString(),
                        Label: label,
                        Note: $"MSVC RTTI 实时组件候选（{provenance} · 来源 {inst.Origin}，虚表守卫）；实际游戏效果待实机核对",
                        CanTrialWrite: writeAllowed,
                        SourceName: sf.CanonicalKey,
                        Group: string.IsNullOrEmpty(heroName) ? "玩家实时状态" : $"角色 · {heroName}",
                        EvidenceRank: sf.ConfidenceRank,
                        CanLock: writeAllowed)
                    {
                        ShowInQuickPanel = true,
                        StorageBinding = $"0x{sf.Address:X}:{sf.Kind}",
                        Structure = new AttributeStructure(OwnerClassToken: inst.ClassInfo.ClassName, Topology: "rtti_instance", StorageKind: sf.Kind.ToString())
                    });
                }
            }

            // Include top verified boolean cheat/rule switches (e.g. InfiniteStamina, InfiniteArrows, InfiniteOxygen, GodMode) right alongside live vitals
            if (discovery.TemplatedCVars is { Count: > 0 })
            {
                int addedSwitches = 0;
                foreach (var cv in discovery.TemplatedCVars.Where(c => c.IsBoolean && c.PriorityScore >= 60))
                {
                    if (addedSwitches >= 12) break;
                    if (!VerifyVptr(source, cv.ObjectAddress, cv.VftableAddress, cv.PointerWidthBytes)) continue;
                    if (!TryReadCurrent(source, cv.ValueAddress, cv.Kind, cv.IsBoolean, out string current)) continue;
                    string fieldName = $"cvar.{cv.Name}";
                    if (bindings.ContainsKey((coreId, fieldName))) continue;
                    bindings[(coreId, fieldName)] = new NativeFieldBinding(
                        coreId, fieldName, cv.ValueAddress, cv.Kind, cv.ObjectAddress, cv.VftableAddress,
                        cv.PointerWidthBytes, cv.Name, cv.Name, cv.IsBoolean, cv.SideEffects);
                    coreFields.Add(new EngineAttribute(
                        Name: fieldName,
                        Value: current,
                        Type: "Bool",
                        Label: cv.Name,
                        Note: $"MSVC RTTI 模板控制台开关（{cv.ModuleName} · {cv.TemplateFamily} · 虚表守卫）",
                        CanTrialWrite: writeAllowed,
                        SourceName: cv.Name,
                        Group: "核心游戏开关",
                        EditScope: "游戏开关",
                        EvidenceRank: Math.Clamp((int)Math.Round(cv.PriorityScore / 14.0), 6, 10),
                        CanLock: writeAllowed)
                    {
                        ShowInQuickPanel = true,
                        StorageBinding = $"0x{cv.ValueAddress:X}:Bool",
                        Structure = new AttributeStructure(OwnerClassToken: "native_cvar", Topology: "native_cvar", StorageKind: "Bool")
                    });
                    addedSwitches++;
                }
            }

            if (coreFields.Count > 0)
            {
                players.Add(new EnginePlayer(coreId, slot++, snapback.Annotate(coreId, coreFields.ToArray(), activeLocks),
                    "玩家实时状态与核心开关", $"{coreFields.Count} 项活体组件实时属性与开关（虚表守卫）"));
            }
        }

        // Slot 1: 100% generic C++ inventory container items (ECS child items/spells/weapons + RTTI container vectors)
        if ((ecsDiscovery?.InventoryItems is { Count: > 0 }) || (discovery.InventoryItems is { Count: > 0 }))
        {
            const string invId = "native:rtti-inventory";
            var invFields = new List<EngineAttribute>();
            var usedItemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (ecsDiscovery?.InventoryItems is { Count: > 0 } ecsInv)
            {
                foreach (var item in ecsInv)
                {
                    if (!VerifyVptr(source, item.InstanceAddress, item.VftableAddress, item.PointerWidthBytes))
                        continue;
                    if (!TryReadCurrent(source, item.Address, item.Kind, out string current))
                        continue;
                    string displayKey = item.ItemId + item.SuffixTag;
                    string fieldName = $"ecs_item.{displayKey}";
                    if (!usedItemNames.Add(fieldName))
                        fieldName = $"ecs_item.{displayKey}#0x{item.InstanceAddress & 0xFFFF:X}";
                    if (bindings.ContainsKey((invId, fieldName))) continue;
                    string typeText = item.Kind.ToString();
                    bindings[(invId, fieldName)] = new NativeFieldBinding(
                        invId, fieldName, item.Address, item.Kind, item.InstanceAddress, item.VftableAddress,
                        item.PointerWidthBytes, displayKey, displayKey,
                        IsDynamicCompanion: true,
                        OwnerBaseAddress: item.ItemEntityAddress);
                    int scaledRank = Math.Clamp((int)Math.Round(item.PriorityScore / 10.0), 4, 12);
                    invFields.Add(new EngineAttribute(
                        Name: fieldName,
                        Value: current,
                        Type: typeText,
                        Label: displayKey,
                        Note: $"ECS 玩家背包子实体定位（{item.ComponentClassName} · 虚表守卫）；修改后实际游戏效果待实机核对",
                        CanTrialWrite: writeAllowed,
                        SourceName: displayKey,
                        Group: item.GroupLabel,
                        EditScale: item.EditScale,
                        EvidenceRank: scaledRank,
                        CanLock: writeAllowed)
                    {
                        ShowInQuickPanel = true,
                        StorageBinding = $"0x{item.Address:X}:{typeText}",
                        Structure = new AttributeStructure(OwnerClassToken: item.ComponentClassName, Topology: "rtti_inventory", StorageKind: typeText)
                    });
                }
            }

            if (discovery.InventoryItems is { Count: > 0 })
            {
                foreach (var item in discovery.InventoryItems)
                {
                    if (!VerifyVptr(source, item.ItemAddress, item.ItemVftableAddress, item.PointerWidthBytes))
                        continue;
                    if (!TryReadCurrent(source, item.QuantityAddress, NumberKind.Int32, out string current))
                        continue;
                    string fieldName = $"item.{item.ItemId}";
                    if (!usedItemNames.Add(fieldName))
                        fieldName = $"item.{item.ItemId}#0x{item.ItemAddress & 0xFFFF:X}";
                    if (bindings.ContainsKey((invId, fieldName))) continue;
                    bindings[(invId, fieldName)] = new NativeFieldBinding(
                        invId, fieldName, item.QuantityAddress, NumberKind.Int32, item.ItemAddress, item.ItemVftableAddress,
                        item.PointerWidthBytes, item.ItemId, item.ItemId);
                    string grp = ClassifyInventoryItemGroup(item.ContainerClassName, item.ItemId);
                    int scaledRank = Math.Clamp((int)Math.Round(item.PriorityScore / 10.0), 4, 12);
                    invFields.Add(new EngineAttribute(
                        Name: fieldName,
                        Value: current,
                        Type: "Int32",
                        Label: item.ItemId,
                        Note: $"MSVC RTTI 背包容器展开（{item.ContainerClassName} · 物品对象虚表守卫）；修改后实际游戏效果待实机核对",
                        CanTrialWrite: writeAllowed,
                        SourceName: item.ItemId,
                        Group: grp,
                        EvidenceRank: scaledRank,
                        CanLock: writeAllowed)
                    {
                        ShowInQuickPanel = true,
                        StorageBinding = $"0x{item.QuantityAddress:X}:Int32",
                        Structure = new AttributeStructure(OwnerClassToken: item.ContainerClassName, Topology: "rtti_inventory", StorageKind: "Int32")
                    });
                }
            }
            if (invFields.Count > 0)
            {
                players.Add(new EnginePlayer(invId, slot++, snapback.Annotate(invId, invFields.ToArray(), activeLocks),
                    "背包物品与弹药数量", $"{invFields.Count} 项活体背包、道具与装备数值（虚表守卫）"));
            }
        }

        if (discovery.TemplatedCVars is { Count: > 0 })
        {
            const string id = "native:rtti-cvars";
            var fields = new List<EngineAttribute>();
            foreach (var cv in discovery.TemplatedCVars)
            {
                if (!VerifyVptr(source, cv.ObjectAddress, cv.VftableAddress, cv.PointerWidthBytes))
                    continue;
                if (!TryReadCurrent(source, cv.ValueAddress, cv.Kind, cv.IsBoolean, out string current))
                    continue;
                string fieldName = $"cvar.{cv.Name}";
                if (bindings.ContainsKey((id, fieldName))) continue;
                string typeText = cv.IsBoolean ? "Bool" : cv.Kind.ToString();
                bindings[(id, fieldName)] = new NativeFieldBinding(
                    id, fieldName, cv.ValueAddress, cv.Kind, cv.ObjectAddress, cv.VftableAddress,
                    cv.PointerWidthBytes, cv.Name, cv.Name, cv.IsBoolean, cv.SideEffects);
                int scaledRank = Math.Clamp((int)Math.Round(cv.PriorityScore / 12.0) + (cv.SideEffects is { Count: > 0 } ? 1 : 0), 4, 12);
                string cvarNoteText = cv.SideEffects is { Count: > 0 }
                    ? $"MSVC RTTI 模板控制台变量（{cv.ModuleName} · {cv.TemplateFamily} · 虚表与 {cv.SideEffects.Count} 项回调状态已核验，零注入即时联动）"
                    : cv.HasOpaqueCallback
                        ? $"MSVC RTTI 模板控制台变量（{cv.ModuleName} · {cv.TemplateFamily} · 含复杂回调，可能需要切图或重进关卡生效）"
                        : $"MSVC RTTI 模板控制台变量（{cv.ModuleName} · {cv.TemplateFamily} · 虚表已核验，零注入安全读写）";
                fields.Add(new EngineAttribute(
                    Name: fieldName,
                    Value: current,
                    Type: typeText,
                    Label: cv.Name,
                    Note: cvarNoteText,
                    CanTrialWrite: writeAllowed,
                    SourceName: cv.Name,
                    Group: "控制台规则变量",
                    EditScope: cv.IsBoolean ? "游戏开关" : "",
                    EvidenceRank: scaledRank,
                    CanLock: writeAllowed)
                {
                    ShowInQuickPanel = true,
                    StorageBinding = $"0x{cv.ValueAddress:X}:{typeText}",
                    Structure = new AttributeStructure(OwnerClassToken: "native_cvar", Topology: "native_cvar", StorageKind: typeText)
                });
            }
            if (fields.Count > 0)
            {
                players.Add(new EnginePlayer(id, slot++, snapback.Annotate(id, fields.ToArray()),
                    "游戏规则与控制台变量", $"{fields.Count} 项 RTTI 控制台开关与倍率（虚表守卫）"));
            }
        }

        EnginePlayer? deferredGenericCodeGlobals = null;
        if (codeAnalysis is { StaticGlobals.Count: > 0 })
        {
            const string id = "native:code-globals";
            var fields = new List<EngineAttribute>();
            int verifiedOrNonZeroGameplayCount = 0;
            foreach (var g in codeAnalysis.StaticGlobals.Take(32))
            {
                if (g.Category == "internal_noise" || NativePeRttiDiscovery.IsGraphicsExtensionNoiseSymbol(g.FieldName)) continue;
                if (!TryReadCurrent(source, g.Address, g.Kind, out string current)) continue;
                string fieldName = $"code.{g.FieldName}";
                if (bindings.ContainsKey((id, fieldName))) continue;
                bool isNonZero = !string.Equals(current, "0", StringComparison.Ordinal)
                    && !string.Equals(current, "0.0", StringComparison.Ordinal);
                if (g.IsVerifiedCvar || (!string.Equals(g.Category, "generic", StringComparison.OrdinalIgnoreCase) && isNonZero))
                    verifiedOrNonZeroGameplayCount++;
                bindings[(id, fieldName)] = new NativeFieldBinding(
                    id, fieldName, g.Address, g.Kind, null, null, codeAnalysis.PointerWidthBytes,
                    g.FieldName, g.FieldName);
                string kindNote = g.IsVerifiedCvar ? "已校验控制台变量 (cvar)" : "活体代码字符串反演静态全局";
                fields.Add(new EngineAttribute(
                    Name: fieldName,
                    Value: current,
                    Type: g.Kind.ToString(),
                    Label: g.FieldName,
                    Note: $"{kindNote}（0x{g.Address:X}）；含义与游戏效果待核对",
                    CanTrialWrite: writeAllowed,
                    SourceName: g.FieldName,
                    Group: g.IsVerifiedCvar ? "控制台规则变量" : "代码反演全局")
                {
                    ShowInQuickPanel = true,
                    StorageBinding = $"0x{g.Address:X}:{g.Kind}",
                    Structure = new AttributeStructure(OwnerClassToken: "native_code_global", Topology: "static_global", StorageKind: g.Kind.ToString())
                });
            }
            if (fields.Count > 0)
            {
                // Detect MSVC static-init guard false positives: when >= 8 non-verified globals almost all read as "1"
                int unverifiedCount = codeAnalysis.StaticGlobals.Take(32).Count(g => !g.IsVerifiedCvar);
                int onesCount = fields.Count(f => string.Equals(f.Value, "1", StringComparison.Ordinal));
                bool looksLikeInitGuards = unverifiedCount >= 8 && onesCount * 4 >= fields.Count * 3;
                var globalsPlayer = new EnginePlayer(id, slot++, snapback.Annotate(id, fields.ToArray()), "游戏全局与控制台变量", $"{fields.Count} 项已校验全局变量");
                if (verifiedOrNonZeroGameplayCount > 0 && !looksLikeInitGuards)
                    players.Add(globalsPlayer);
                else if (!looksLikeInitGuards)
                    deferredGenericCodeGlobals = globalsPlayer;
            }
        }

        int instNo = 0;
        foreach (var inst in discovery.Instances.OrderByDescending(i => i.ClassInfo.RelevanceScore).ThenBy(i => i.ClassInfo.ClassName, StringComparer.Ordinal))
        {
            instNo++;
            string id = $"native:rtti:{inst.ClassInfo.ClassName}#0x{inst.InstanceAddress:X}";
            var fields = new List<EngineAttribute>();
            if (!VerifyVptr(source, inst.InstanceAddress, inst.ClassInfo.VftableAddress, inst.ClassInfo.PointerWidthBytes))
                continue;

            var semByAddress = inst.SemanticFields is { Count: > 0 }
                ? inst.SemanticFields.GroupBy(sf => sf.Address).ToDictionary(g => g.Key, g => g.First())
                : null;
            foreach (var f in inst.Fields)
            {
                if (!TryReadCurrent(source, f.Address, f.Kind, out string current)) continue;
                string fieldName = $"{inst.ClassInfo.ClassName}{f.RelativeOffset}";
                NativeRttiSemanticField? matchedSem = semByAddress != null && semByAddress.TryGetValue(f.Address, out var sf) ? sf : null;
                string sourceName = matchedSem?.CanonicalKey ?? $"{inst.ClassInfo.ClassName}.{f.RelativeOffset}";
                bindings[(id, fieldName)] = new NativeFieldBinding(
                    id, fieldName, f.Address, f.Kind, inst.InstanceAddress, inst.ClassInfo.VftableAddress,
                    inst.ClassInfo.PointerWidthBytes, fieldName, sourceName);
                fields.Add(new EngineAttribute(
                    Name: fieldName,
                    Value: current,
                    Type: f.Kind.ToString(),
                    Label: fieldName,
                    Note: matchedSem is not null
                        ? $"MSVC RTTI 实时组件候选（来源 {inst.Origin}，虚表已核验）；实际游戏效果待实机核对"
                        : $"MSVC RTTI 实例成员（来源 {inst.Origin}，虚表已核验）；含义待核对",
                    CanTrialWrite: writeAllowed,
                    SourceName: sourceName,
                    Group: inst.ClassInfo.ClassName,
                    EvidenceRank: matchedSem?.ConfidenceRank ?? 0,
                    CanLock: writeAllowed)
                {
                    ShowInQuickPanel = true,
                    StorageBinding = $"0x{f.Address:X}:{f.Kind}",
                    Structure = new AttributeStructure(OwnerClassToken: inst.ClassInfo.ClassName, Topology: "rtti_instance", StorageKind: f.Kind.ToString())
                });
            }

            if (inst.SemanticFields is { Count: > 0 })
            {
                foreach (var sf in inst.SemanticFields)
                {
                    if (!TryReadCurrent(source, sf.Address, sf.Kind, out string sfCurrent)) continue;
                    string sfName = $"sem.{sf.CanonicalKey}";
                    if (bindings.ContainsKey((id, sfName))) continue;
                    string sfLabel = string.IsNullOrEmpty(inst.InstanceDisplayName)
                        ? FriendlyInlineStatZh(sf.CanonicalKey)
                        : $"{inst.InstanceDisplayName} · {FriendlyInlineStatZh(sf.CanonicalKey)}";
                    bindings[(id, sfName)] = new NativeFieldBinding(
                        id, sfName, sf.Address, sf.Kind, inst.InstanceAddress, inst.ClassInfo.VftableAddress,
                        inst.ClassInfo.PointerWidthBytes, sfLabel, sf.CanonicalKey);
                    fields.Add(new EngineAttribute(
                        Name: sfName,
                        Value: sfCurrent,
                        Type: sf.Kind.ToString(),
                        Label: sfLabel,
                        Note: $"MSVC RTTI 命名属性（{inst.ClassInfo.ClassName}{sf.OffsetLabel} · 虚表守卫）；实际游戏效果待实机核对",
                        CanTrialWrite: writeAllowed,
                        SourceName: sf.CanonicalKey,
                        Group: string.IsNullOrEmpty(inst.InstanceDisplayName) ? inst.ClassInfo.ClassName : inst.InstanceDisplayName,
                        EvidenceRank: sf.ConfidenceRank,
                        CanLock: writeAllowed)
                    {
                        ShowInQuickPanel = true,
                        StorageBinding = $"0x{sf.Address:X}:{sf.Kind}",
                        Structure = new AttributeStructure(OwnerClassToken: inst.ClassInfo.ClassName, Topology: "rtti_instance", StorageKind: sf.Kind.ToString())
                    });
                }
            }

            if (fields.Count > 0)
            {
                string instTitle = string.IsNullOrEmpty(inst.InstanceDisplayName)
                    ? $"{inst.ClassInfo.ClassName} #{instNo}"
                    : $"{inst.ClassInfo.ClassName} · {inst.InstanceDisplayName}";
                players.Add(new EnginePlayer(id, slot++, snapback.Annotate(id, fields.ToArray(), activeLocks),
                    instTitle,
                    $"MSVC RTTI 虚表实例（{inst.Origin} · {fields.Count} 项标量）"));
            }
        }

        if (discovery.ExportGlobals.Count > 0)
        {
            const string id = "native:exports";
            var fields = new List<EngineAttribute>();
            foreach (var exp in discovery.ExportGlobals)
            {
                if (!TryReadCurrent(source, exp.Address, exp.Kind, out string current)) continue;
                string fieldName = $"{exp.ModuleName}!{exp.SymbolName}";
                bindings[(id, fieldName)] = new NativeFieldBinding(
                    id, fieldName, exp.Address, exp.Kind, null, null, discovery.PointerWidthBytes,
                    exp.SymbolName, exp.SymbolName);
                fields.Add(new EngineAttribute(
                    Name: fieldName,
                    Value: current,
                    Type: exp.Kind.ToString(),
                    Label: exp.SymbolName,
                    Note: $"PE 导出全局数据符号（{exp.ModuleName}）；含义与游戏效果待核对",
                    CanTrialWrite: writeAllowed,
                    SourceName: exp.SymbolName,
                    Group: "PE导出全局")
                {
                    ShowInQuickPanel = true,
                    StorageBinding = $"0x{exp.Address:X}:{exp.Kind}",
                    Structure = new AttributeStructure(OwnerClassToken: "native_export", Topology: "static_global", StorageKind: exp.Kind.ToString())
                });
            }
            if (fields.Count > 0)
            {
                players.Add(new EnginePlayer(id, slot++, snapback.Annotate(id, fields.ToArray(), activeLocks), "PE 导出全局变量", $"{fields.Count} 项可写节区符号"));
            }
        }

        if (deferredGenericCodeGlobals != null && players.Count == 0)
            players.Add(deferredGenericCodeGlobals);

        return players;
    }

    EngineWriteResult ApplyWrite(IMemorySource source, EngineWriteRequest write, bool writeAllowed)
    {
        if (!writeAllowed)
            return new(false, false, "检测到反作弊证据，已阻止写入；没有写入。");
        if (source is NativeMemorySource && !write.UserInitiated && !write.GamePaused)
            return new(false, false, "没有显式手动操作授权；没有写入。");
        if (write.StartTicks != source.StartTicks)
            return new(false, false, "进程身份已变化，请重新识别；没有写入。");
        if (!bindings.TryGetValue((write.Identity, write.Field), out var binding))
            return new(false, false, "未找到已验证的原生字段绑定；请重新识别，没有写入。");
        string typeText = binding.IsBoolean ? "Bool" : binding.Kind.ToString();
        if (!string.Equals(write.Type, typeText, StringComparison.Ordinal))
            return new(false, false, "字段类型不匹配；没有写入。");
        string expectedBinding = $"0x{binding.Address:X}:{typeText}";
        if ((source is NativeMemorySource && string.IsNullOrEmpty(write.StorageBinding))
            || (write.StorageBinding != null && !string.Equals(write.StorageBinding, expectedBinding, StringComparison.Ordinal)))
            return new(false, false, "字段存储绑定缺失或已变化，请核对当前读数后重新应用；没有写入。");
        if (binding.GuardVptrAddress is ulong vptrAddr && binding.ExpectedVftable is ulong expectedVft
            && !VerifyVptr(source, vptrAddr, expectedVft, binding.PointerWidthBytes))
            return new(false, false, "对象虚表指针已失效或更换；没有写入。");
        if (binding.GuardInlineAddress != 0 && binding.ExpectedInlineGuardBytes is { Length: > 0 } expInline
            && !VerifyInlineGuard(source, binding.GuardInlineAddress, expInline))
            return new(false, false, "资源键名守卫已变化或对象已重建，请重新识别；没有写入。");
        if (ResolveLockTarget(source, write.Identity, write.Field) is { } currentTarget && locks.Conflicts(currentTarget))
            return new(false, false, "该字段正在锁定，请先解除锁定再应用；没有写入。");

        if (!TryReadCurrent(source, binding.Address, binding.Kind, binding.IsBoolean, out string live))
            return new(false, false, "目标地址当前不可读；没有写入。");
        if (!string.Equals(live, write.ExpectedValue, StringComparison.OrdinalIgnoreCase))
            return new(false, false, $"原值已变化（预期 {write.ExpectedValue}，实读 {live}）；没有写入。");

        byte[] encoded;
        string expectedAfter;
        if (binding.IsBoolean)
        {
            string trimmed = write.NewValue.Trim();
            if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) || trimmed == "1")
            {
                encoded = [1];
                expectedAfter = "true";
            }
            else if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase) || trimmed == "0")
            {
                encoded = [0];
                expectedAfter = "false";
            }
            else
            {
                return new(false, false, "开关请输入 true、false、1 或 0；没有写入。");
            }
        }
        else
        {
            if (!double.TryParse(write.NewValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) || !double.IsFinite(parsed))
                return new(false, false, "目标数值格式无效；没有写入。");
            try { encoded = Numbers.Encode(write.NewValue.Trim(), binding.Kind); }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                return new(false, false, "目标数值超出当前存储类型范围；没有写入。");
            }
            expectedAfter = Numbers.Format(encoded, binding.Kind);
        }
        List<(NativeCVarSideEffect Effect, ulong TargetValueAddress)>? resolvedEffects = null;
        if (binding.SideEffects is { Count: > 0 })
        {
            resolvedEffects = new List<(NativeCVarSideEffect, ulong)>(binding.SideEffects.Count);
            foreach (var se in binding.SideEffects)
            {
                if (!TryResolveSideEffectTarget(source, se, binding.PointerWidthBytes, encoded.Length, out ulong targetAddr))
                    return new(false, false, "回调联动对象虚表或目标地址已失效；请重新识别，没有写入。");
                resolvedEffects.Add((se, targetAddr));
            }
        }

        locks.BeginTrial(write);
        if (!VerifyOwningModule(source, binding))
            return new(false, false, "写前复核所属模块已卸载或重定位；没有写入。");
        if (binding.GuardVptrAddress is ulong preWriteVptrAddr && binding.ExpectedVftable is ulong preWriteVft
            && !VerifyVptr(source, preWriteVptrAddr, preWriteVft, binding.PointerWidthBytes))
            return new(false, false, "写前复核对象虚表指针已失效或更换；没有写入。");
        if (binding.GuardInlineAddress != 0 && binding.ExpectedInlineGuardBytes is { Length: > 0 } preExpInline
            && !VerifyInlineGuard(source, binding.GuardInlineAddress, preExpInline))
            return new(false, false, "写前复核资源键名守卫已变化；没有写入。");
        if (!source.Write(binding.Address, encoded))
            return new(true, false, "原生内存写入失败。");
        if (!TryReadCurrent(source, binding.Address, binding.Kind, binding.IsBoolean, out string after))
            return new(true, false, "已写入但回读失败。");

        int syncedEffects = 0;
        if (resolvedEffects is { Count: > 0 })
        {
            foreach (var (se, _) in resolvedEffects)
            {
                // Re-verify side-effect vftable & pointer chain right before writing in case the primary write mutated it.
                if (!TryResolveSideEffectTarget(source, se, binding.PointerWidthBytes, encoded.Length, out ulong liveTargetAddr))
                    continue;
                if (!source.Write(liveTargetAddr, encoded)) continue;
                if (se.DirtyFlagOffset >= 0)
                    source.Write(se.CapturedObjectAddress + (ulong)se.DirtyFlagOffset, [se.DirtyFlagValue]);
                if (TryReadCurrent(source, liveTargetAddr, binding.Kind, binding.IsBoolean, out string mirrored)
                    && string.Equals(mirrored, expectedAfter, StringComparison.Ordinal))
                    syncedEffects++;
            }
        }

        bool matches = string.Equals(after, expectedAfter, StringComparison.Ordinal);
        string msg = matches
            ? (syncedEffects > 0
                ? $"已写入并同步 {syncedEffects} 项回调状态，回读一致：{after}。"
                : $"已写入并回读一致：{after}。")
            : $"已写入，但回读为 {after}（目标 {expectedAfter}）。";
        var result = new EngineWriteResult(true, matches, msg, ObservedValue: after);
        observations.Add(new(DateTimeOffset.UtcNow, write.Identity, write.Field, typeText, write.ExpectedValue, expectedAfter, result));
        if (matches)
        {
            snapback.RecordApplied(write.Identity, write.Field, expectedBinding, write.ExpectedValue, expectedAfter, result);
            locks.RecordTrial(write, result, ResolveLockTarget(source, write.Identity, write.Field));
        }
        return result;
    }

    void SyncBoundEntityBindings(IMemorySource source, IReadOnlyList<BoundBlueprintInstance>? boundBlueprints, NativeCodeStructAnalysis? codeAnalysis)
    {
        if (boundBlueprints is null) return;
        foreach (var key in bindings.Keys.Where(k => k.Identity.StartsWith("native:code-bp:", StringComparison.Ordinal)).ToArray())
            bindings.Remove(key);
        int bpNo = 0;
        int ptrWidth = codeAnalysis?.PointerWidthBytes ?? 4;
        foreach (var inst in boundBlueprints.Take(8))
        {
            bpNo++;
            string id = $"native:code-bp:{inst.BlueprintId}#{bpNo}";
            foreach (var f in inst.Fields.Where(x => !x.IsLikelyInternalNoise && !IsInternalEngineEntityField(x.FieldName))
                .OrderByDescending(ScoreEntityFieldPriority)
                .ThenBy(x => x.OffsetBytes)
                .Take(24))
            {
                if (!TryReadCurrent(source, f.Address, f.Kind, out _)) continue;
                string sourceName = f.FieldName.Contains('[') ? f.FieldName[..f.FieldName.IndexOf('[')] : f.FieldName;
                string fieldName = f.DynamicResolver is { ArrayCount: > 0 } ? sourceName : f.FieldName;
                if (bindings.ContainsKey((id, fieldName))) fieldName = $"{fieldName}+0x{f.OffsetBytes:X}";
                string label = FriendlyEntityLabel(fieldName);
                var (modBase, modLen) = f.GuardVptrAddress is null ? FindOwningModule(source, f.Address) : (0UL, 0);
                bool isDynamicCompanion = f.DynamicResolver != null
                    || (f.GuardVptrAddress is ulong gv && gv != inst.BaseAddress);
                bindings[(id, fieldName)] = new NativeFieldBinding(
                    id, fieldName, f.Address, f.Kind, f.GuardVptrAddress, f.ExpectedVftable,
                    ptrWidth, label, sourceName,
                    IsDynamicCompanion: isDynamicCompanion,
                    OwnerBaseAddress: inst.BaseAddress,
                    ExpectedModuleBase: modBase, ExpectedModuleLength: modLen);
            }
        }
    }

    Godot4TrialTarget? ResolveLockTarget(IMemorySource source, string identity, string fieldName)
    {
        if (!bindings.TryGetValue((identity, fieldName), out var binding)) return null;
        if (!VerifyOwningModule(source, binding)) return null;
        int size = Numbers.Size(binding.Kind);
        var buf = new byte[size];
        if (!source.Read(binding.Address, buf, size)) return null;
        if (binding.GuardVptrAddress is ulong vptrAddr && binding.ExpectedVftable is ulong expectedVft
            && !VerifyVptr(source, vptrAddr, expectedVft, binding.PointerWidthBytes))
            return null;
        if (binding.GuardInlineAddress != 0 && binding.ExpectedInlineGuardBytes is { Length: > 0 } lockInlineGuard
            && !VerifyInlineGuard(source, binding.GuardInlineAddress, lockInlineGuard))
            return null;

        string current = binding.IsBoolean
            ? (buf[0] == 0 ? "false" : "true")
            : Numbers.Format(buf, binding.Kind);
        if (binding.IsBoolean && buf[0] > 1) return null;
        ulong guardAddr = binding.GuardVptrAddress ?? binding.GuardInlineAddress;
        byte[]? guardBytes = binding.GuardVptrAddress is not null
            ? (binding.PointerWidthBytes == 4
                ? BitConverter.GetBytes((uint)binding.ExpectedVftable!.Value)
                : BitConverter.GetBytes(binding.ExpectedVftable!.Value))
            : binding.ExpectedInlineGuardBytes;
        bool hasSnap = snapback.HasSnapback(identity, fieldName);
        string typeText = binding.IsBoolean ? "Bool" : binding.Kind.ToString();
        var field = new EngineAttribute(binding.FieldName, current, typeText, binding.DisplayLabel, CanTrialWrite: true)
        {
            StorageBinding = $"0x{binding.Address:X}:{typeText}",
            ObservedSnapback = hasSnap,
            RevertProne = hasSnap
        };
        var storage = new Godot4Storage(binding.Address, buf, field, guardAddr, guardBytes);
        bool intOnly = binding.IsBoolean || binding.Kind is not (NumberKind.Float32 or NumberKind.Float64);
        var (min, max) = binding.IsBoolean ? (0d, 1d) : binding.Kind switch
        {
            NumberKind.Byte => ((double)byte.MinValue, (double)byte.MaxValue),
            NumberKind.Int16 => ((double)short.MinValue, (double)short.MaxValue),
            NumberKind.UInt16 => ((double)ushort.MinValue, (double)ushort.MaxValue),
            NumberKind.Int32 => ((double)int.MinValue, (double)int.MaxValue),
            NumberKind.Int64 => ((double)long.MinValue, (double)long.MaxValue),
            NumberKind.Float32 => ((double)-float.MaxValue, (double)float.MaxValue),
            NumberKind.Float64 => (-double.MaxValue, double.MaxValue),
            _ => (-1_000_000_000d, 2_000_000_000d)
        };
        string fp = binding.OwnerBaseAddress != 0
            ? $"{binding.Identity}:{binding.FieldName}:0x{binding.OwnerBaseAddress:X}"
            : $"{binding.Identity}:{binding.FieldName}";
        return new Godot4TrialTarget(binding.Identity, fp, storage, min, max, intOnly);
    }

    static bool IsRttiCacheStale(IMemorySource source, NativePeDiscoveryResult? discovery)
    {
        if (discovery is not { Instances.Count: > 0 }) return false;
        foreach (var inst in discovery.Instances)
        {
            if (VerifyVptr(source, inst.InstanceAddress, inst.ClassInfo.VftableAddress, inst.ClassInfo.PointerWidthBytes))
                return false;
        }
        return true;
    }

    static bool IsBoundCacheStale(IMemorySource source, IReadOnlyList<BoundBlueprintInstance>? baseBound,
        NativeCodeStructAnalysis? codeAnalysis)
    {
        if (baseBound is not { Count: > 0 }) return false;
        int ptrWidth = codeAnalysis?.PointerWidthBytes ?? 4;
        bool hasGuardedField = false;
        foreach (var inst in baseBound)
        {
            foreach (var f in inst.Fields)
            {
                if (f.GuardVptrAddress is ulong vptrAddr && f.ExpectedVftable is ulong expectedVft)
                {
                    hasGuardedField = true;
                    if (VerifyVptr(source, vptrAddr, expectedVft, ptrWidth))
                        return false;
                }
            }
        }
        return hasGuardedField;
    }

    void MirrorLockWriteSideEffects(IMemorySource source)
    {
        foreach (var obs in observations)
        {
            if (!obs.Result.ReadBackMatches) continue;
            if (!bindings.TryGetValue((obs.Identity, obs.Field), out var binding)) continue;
            if (binding.SideEffects is not { Count: > 0 }) continue;

            byte[]? encoded = TryEncodeBindingValue(binding, obs.Target);
            if (encoded is null) continue;
            foreach (var se in binding.SideEffects)
            {
                if (!TryResolveSideEffectTarget(source, se, binding.PointerWidthBytes, encoded.Length, out ulong targetAddr))
                    continue;
                var cur = new byte[encoded.Length];
                bool alreadyEqual = source.Read(targetAddr, cur, cur.Length) && cur.AsSpan().SequenceEqual(encoded);
                if (!alreadyEqual)
                {
                    source.Write(targetAddr, encoded);
                    if (se.DirtyFlagOffset >= 0)
                        source.Write(se.CapturedObjectAddress + (ulong)se.DirtyFlagOffset, [se.DirtyFlagValue]);
                }
            }
        }
    }

    static byte[]? TryEncodeBindingValue(NativeFieldBinding binding, string value)
    {
        if (binding.IsBoolean)
        {
            string t = value.Trim();
            if (t.Equals("true", StringComparison.OrdinalIgnoreCase) || t == "1") return [1];
            if (t.Equals("false", StringComparison.OrdinalIgnoreCase) || t == "0") return [0];
            return null;
        }
        try { return Numbers.Encode(value.Trim(), binding.Kind); }
        catch (Exception ex) when (ex is FormatException or OverflowException) { return null; }
    }

    static bool TryResolveSideEffectTarget(
        IMemorySource source,
        NativeCVarSideEffect se,
        int ptrWidth,
        int valueSize,
        out ulong targetValueAddress)
    {
        targetValueAddress = 0;
        if (se.ValueOffset < 0 || valueSize <= 0 || valueSize > 16)
            return false;
        if (se.CapturedObjectAddress < 0x10000UL || (ptrWidth == 8 && se.CapturedObjectAddress >= 0x00007FFFFFFFFFFFUL))
            return false;
        if (se.CapturedObjectVftable != 0)
        {
            if (!VerifyVptr(source, se.CapturedObjectAddress, se.CapturedObjectVftable, ptrWidth))
                return false;
        }
        else if (FindOwningModule(source, se.CapturedObjectAddress).Base == 0)
        {
            return false;
        }

        ulong baseObj = se.CapturedObjectAddress;
        if (se.PointerHopOffset >= 0)
        {
            if (ulong.MaxValue - (ulong)se.PointerHopOffset < se.CapturedObjectAddress)
                return false;
            var ptrBuf = new byte[ptrWidth];
            if (!source.Read(se.CapturedObjectAddress + (ulong)se.PointerHopOffset, ptrBuf, ptrWidth))
                return false;
            baseObj = ptrWidth == 4 ? BitConverter.ToUInt32(ptrBuf, 0) : BitConverter.ToUInt64(ptrBuf, 0);
            if (baseObj < 0x10000UL || (ptrWidth == 8 && baseObj >= 0x00007FFFFFFFFFFFUL))
                return false;
        }

        if (ulong.MaxValue - (ulong)se.ValueOffset < baseObj)
            return false;
        ulong addr = baseObj + (ulong)se.ValueOffset;
        if (addr < 0x10000UL || (ptrWidth == 8 && addr >= 0x00007FFFFFFFFFFFUL))
            return false;
        var probe = new byte[valueSize];
        if (!source.Read(addr, probe, valueSize)) return false;
        if (se.DirtyFlagOffset >= 0)
        {
            if (ulong.MaxValue - (ulong)se.DirtyFlagOffset < se.CapturedObjectAddress)
                return false;
            var dirtyProbe = new byte[1];
            if (!source.Read(se.CapturedObjectAddress + (ulong)se.DirtyFlagOffset, dirtyProbe, 1))
                return false;
        }
        targetValueAddress = addr;
        return true;
    }

    static bool VerifyVptr(IMemorySource source, ulong instanceAddress, ulong expectedVftable, int ptrWidth)
    {
        var buf = new byte[ptrWidth];
        if (!source.Read(instanceAddress, buf, ptrWidth)) return false;
        ulong actual = ptrWidth == 4 ? BitConverter.ToUInt32(buf, 0) : BitConverter.ToUInt64(buf, 0);
        return actual == expectedVftable;
    }

    static bool VerifyInlineGuard(IMemorySource source, ulong guardAddress, byte[] expectedBytes)
    {
        if (guardAddress < 0x10000UL || expectedBytes.Length == 0 || expectedBytes.Length > 64) return false;
        var buf = new byte[expectedBytes.Length];
        if (!source.Read(guardAddress, buf, buf.Length)) return false;
        return buf.AsSpan().SequenceEqual(expectedBytes);
    }

    static string FriendlyInlineStatZh(string canonicalKey) => canonicalKey.ToLowerInvariant() switch
    {
        "health" => "当前生命",
        "maxhealth" or "max_hp" or "max_health" => "生命上限",
        "damage_low" or "min_damage" => "最低伤害",
        "damage_high" or "max_damage" => "最高伤害",
        "defense_rating" or "dodge" => "闪避",
        "protection_rating" or "armor" or "armour" => "防护",
        "speed_rating" or "speed" => "速度",
        "attack_rating" or "accuracy" => "命中",
        "crit_chance" or "crit_rate" => "暴击率",
        "stress" or "m_stress" => "压力",
        "resolvexp" or "resolve_xp" => "决心经验",
        "weapon_rank" or "weapon_level" => "武器等级",
        "armour_rank" or "armor_rank" or "armor_level" => "护甲等级",
        "torchlight" => "火把亮度",
        "stamina" => "耐力",
        "maxstamina" => "耐力上限",
        "mana" => "法力",
        "maxmana" => "法力上限",
        "shield" => "护盾",
        "maxshield" => "护盾上限",
        "money" => "金钱",
        _ => canonicalKey
    };

    static bool TryReadCurrent(IMemorySource source, ulong address, NumberKind kind, out string formatted)
        => TryReadCurrent(source, address, kind, isBoolean: false, out formatted);

    static bool TryReadCurrent(IMemorySource source, ulong address, NumberKind kind, bool isBoolean, out string formatted)
    {
        formatted = "";
        int size = Numbers.Size(kind);
        var buf = new byte[size];
        if (!source.Read(address, buf, size)) return false;
        if (isBoolean)
        {
            if (buf[0] > 1) return false;
            formatted = buf[0] == 1 ? "true" : "false";
            return true;
        }
        double decoded = Numbers.Decode(buf, kind);
        if (!double.IsFinite(decoded)) return false;
        formatted = Numbers.Format(buf, kind);
        return true;
    }

    EngineSnapshot Snapshot(EngineRequest request, BoundedReader budget, long ticks, string status,
        IReadOnlyList<EnginePlayer> players, bool complete, EngineWriteResult? writeResult = null,
        EngineLockStatus? lockReply = null, bool singleTrial = false, EngineDiscoveryProgress? discovery = null,
        bool lockPulseOnly = false) =>
        new(request.ProcessId, ticks, status, EngineLabel, Rule, players, budget.Bytes,
            budget.Watch.Elapsed.TotalMilliseconds, complete,
            WriteResult: writeResult,
            LockStatus: lockReply,
            WriteObservations: observations.Count > 0 ? observations.ToArray() : null,
            WatchOnly: request.WatchOnly,
            SingleTrialAvailable: singleTrial,
            ExperimentalLockAvailable: singleTrial || lockReply?.Active == true,
            Discovery: discovery,
            LockPulseOnly: lockPulseOnly);
}
