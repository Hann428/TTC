// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;

namespace CheatL.GodotProbe;

#if CHEATL_DEVELOPMENT_ADAPTERS
public sealed class Godot4AdapterSession(bool useGameRules = true) : IProbeAdapter, IProbeObservationBatch
#else
public sealed class Godot4AdapterSession : IProbeAdapter, IProbeObservationBatch
#endif
{
    Godot4Session? session;
    EngineWriteResult? writeResult;
    readonly List<EngineWriteObservation> observations = [];
    readonly WriteSnapbackTracker snapback = new();
    bool? antiCheatClean;
    long lastAntiCheatInspectMs;
    const long AntiCheatRecheckIntervalMs = 1000;

    bool IsAntiCheatClean(IMemorySource source, bool forceInspect)
    {
        long now = Environment.TickCount64;
        if (AntiCheatPreflight.HasLoadedModule(source.Modules))
        {
            antiCheatClean = false;
            lastAntiCheatInspectMs = now;
            return false;
        }
        if (source is not NativeMemorySource)
            return true;
        if (antiCheatClean == null || forceInspect || now - lastAntiCheatInspectMs >= AntiCheatRecheckIntervalMs)
        {
            antiCheatClean = AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules).Level == AntiCheatEvidenceLevel.NotObserved;
            lastAntiCheatInspectMs = now;
        }
        return antiCheatClean == true;
    }

    public bool SupportsObservationBatch => session?.SupportsObservationBatch == true;

    public EngineObservationBatchResult ReadObservationBatch(IMemorySource source, BoundedReader budget,
        EngineObservationBatchRequest request)
        => session?.ReadObservationBatch(source, budget, request)
            ?? throw new InvalidDataException("请先完成结构读取，再采集对象变化。");

    void Observe(EngineWriteRequest request, EngineWriteResult result)
    {
        if (observations.Count < 16)
            observations.Add(new(DateTimeOffset.UtcNow, request.Identity, request.Field, request.Type,
                request.ExpectedValue, request.NewValue, result));
    }

    public EngineSnapshot Handle(IMemorySource source, BoundedReader budget, EngineRequest request)
    {
        writeResult = null;
        observations.Clear();
        if (request.ChangeItemQuantity != null)
            throw new InvalidDataException("这个游戏尚无道具动作适配；没有修改道具数量。");
        Godot4Session.RequireReadOnly(request with
        {
            Write = null,
            Lock = null
        });
        if (request.Write != null && request.Lock != null || request.FieldObservation != null && (request.Write != null || request.Lock != null))
            throw new InvalidDataException("单次请求只能执行一种修改操作。");
        if (session == null || request.Rediscover || session.Pid != request.ProcessId || session.StartTicks != source.StartTicks)
        {
            if (request.Write != null || request.Lock?.Action is "enable" or "pulse")
                throw new InvalidDataException("应用及锁定需要现有已展示会话；没有写入。");
            session?.StopLocks("重新识别，实验锁定已停止");
            session?.Dispose();
            session = null;
            snapback.Clear();
            antiCheatClean = null;
            lastAntiCheatInspectMs = 0;
            Console.Error.WriteLine("正在核对 Godot 4 版本与资源目录；随后分批发现脚本对象…");
            session = new(request.ProcessId, source.StartTicks, Godot4Profile.Load(source.ExecutablePath),
                observeWrite: Observe
#if CHEATL_DEVELOPMENT_ADAPTERS
                , useGameRules: useGameRules
#endif
            );
        }
        if (request.Write != null)
        {
            if (!IsAntiCheatClean(source, forceInspect: true))
                writeResult = new(false, false, "检测到反作弊组件，写入不可用。");
            else
                writeResult = session.Trial(source, budget, request, snapback.HasSnapback);
            Observe(request.Write, writeResult);
            if (!request.Write.PreparingLock)
                snapback.RecordApplied(request.Write.Identity, request.Write.Field, request.Write.StorageBinding,
                    request.Write.ExpectedValue, request.Write.NewValue, writeResult);
        }
        EngineLockStatus? lockStatus = null;
        if (request.Lock != null)
        {
            bool isEnableOrPulse = request.Lock.Action is "enable" or "pulse";
            if (isEnableOrPulse && !IsAntiCheatClean(source, forceInspect: request.Lock.Action == "enable" || !request.LockPulseOnly))
                lockStatus = session.StopLocks("检测到反作弊组件，写入与锁定不可用。");
            else
                lockStatus = session.HandleLock(source, budget, request, snapback.HasSnapback);
        }
        if (request.LockPulseOnly && request.Lock is { Action: "pulse" } && lockStatus != null)
        {
            return new(request.ProcessId, source.StartTicks, session.PulseStatusSummary, session.EngineLabel,
                "锁定快速脉冲", [], budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, true,
                LockStatus: lockStatus, WriteObservations: observations.ToArray(), GenericReadOnly: true,
                SingleTrialAvailable: session.CanTrialNow,
                ExperimentalLockAvailable: session.CanTrialNow || lockStatus.Active,
                LockRecoveryAvailable: lockStatus.Active, LockPulseOnly: true);
        }
        var snapshot = session.Read(source, budget, request with
        {
            Write = null,
            Lock = null
        }, allowRankedBackup: request.Write == null && request.Lock == null);
        if (snapshot.Players.Count > 0)
        {
            var lockedByIdentity = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            if (snapshot.LockStatus?.Entries != null)
            {
                foreach (var entry in snapshot.LockStatus.Entries)
                {
                    if (!entry.Active) continue;
                    if (!lockedByIdentity.TryGetValue(entry.Identity, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        lockedByIdentity[entry.Identity] = set;
                    }
                    set.Add(entry.Field);
                }
            }
            var players = snapshot.Players.Select(p =>
            {
                var arr = p.Fields as EngineAttribute[] ?? p.Fields.ToArray();
                lockedByIdentity.TryGetValue(p.Identity, out var locked);
                var annotated = snapback.Annotate(p.Identity, arr, locked);
                return ReferenceEquals(annotated, arr) ? p : p with { Fields = annotated };
            }).ToArray();
            snapshot = snapshot with { Players = players };
        }
        if (request.ReadInventory)
            snapshot = snapshot with
            {
                Inventory = new("", [], false, "这个游戏尚无已持有道具适配；属性读取和修改能力独立。")
            };
        return snapshot with
        {
            WriteResult = writeResult,
            WriteObservations = observations.ToArray()
        };
    }

    public EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long ticks, Exception error)
    {
        bool discovered = session != null;
        string engineLabel = session?.EngineLabel ?? "引擎读取适配";
        bool retryRead = discovered && error is (Godot4MetadataException or Godot4ObjectTableReadException)
            && request is {Write:null,Lock:null,WavePreset:null,ChangeItemQuantity:null,WatchOnly:false};
        var locks = session?.StopLocks("读取出错，实验锁定已停止：" + error.Message);
        session?.Dispose();
        session = null;
        return new(request.ProcessId, ticks, error.Message, engineLabel, "", [], budget.Bytes,
            budget.Watch.Elapsed.TotalMilliseconds, false,
            writeResult ?? (request.Write != null ? new(false, false, error.Message + "；没有写入。") : null),
            locks, observations.ToArray(), GenericReadOnly: discovered, ReadRetryAvailable:retryRead,
            ItemResult: request.ChangeItemQuantity is { } item ? new(item.RequestId, false, 0, null, false, error.Message) : null);
    }

    public void Dispose()
    {
        session?.StopLocks("适配会话已停止");
        session?.Dispose();
        session = null;
        observations.Clear();
        writeResult = null;
    }
}
