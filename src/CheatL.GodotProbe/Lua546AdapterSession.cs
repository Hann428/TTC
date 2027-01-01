// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using CheatL.Core;

namespace CheatL.GodotProbe;

internal sealed class Lua546AdapterSession : IProbeAdapter
{
    const string Engine = EmbeddedLua546Evidence.EnginePrefix;
    const string WriteUnavailable = "该字段的应用尚未接入";
    const string CurrentHealth = "health.current";
    const double MaximumExactCount = 9_007_199_254_740_991d;
    const long RunRecheckMilliseconds = 15_000;
    static readonly Lua546DiscoveryLimits Limits = new(MaximumBytes: 2 * 1048576, MaximumSeconds: 1.2,
        MaximumRootSlots: 262144, MaximumPointers: 8192, NativeObjectPrefixBytes: 192, MaximumStateChecks: 128);
    readonly string instance = Guid.NewGuid().ToString("N");
    readonly Godot4LockSession locks;
    readonly Func<long> now;
    readonly List<EngineWriteObservation> observations = [];
    Lua546ImageLayout? layout;
    Lua546Candidate? runtime;
    Lua546PlayerFields.InventoryWindow? inventoryWindow;
    string inventoryOwner = "";
    bool inspectedImage;
    long? runRecheckStarted;

    internal Lua546AdapterSession(Func<long>? milliseconds = null)
    {
        now = milliseconds ?? (() => Environment.TickCount64);
        locks = new(now, Observe);
    }

    internal static bool MatchesSource(IMemorySource source) =>
        EmbeddedLua546Evidence.MatchesExecutable(source.ExecutablePath)
        && EngineDetector.Detect(source.ExecutablePath,
            source.Modules.Select(module => string.IsNullOrEmpty(module.Path) ? module.Name : module.Path))
            .StartsWith(Engine, StringComparison.Ordinal);

    public EngineSnapshot Handle(IMemorySource source, BoundedReader budget, EngineRequest request)
    {
        observations.Clear();
        if (request.Write != null && request.Lock != null)
            return Result(request, source.StartTicks, budget, 0, "单次请求只能执行一种修改操作。");
        if (request.WavePreset != null
            || request.ChangeItemQuantity != null || request.ReadInventory || request.FieldObservation != null)
            return Result(request, source.StartTicks, budget, 0, WriteUnavailable);

        long ticks = source.StartTicks;
        EngineLockStatus? lockReply = request.Lock is { Action: not ("enable" or "pulse") } release
            ? locks.Handle(source, ticks, release, _ => null) : null;
        if (request.WatchOnly && locks.Status.Entries?.Count > 0)
            lockReply = locks.Stop("仅观察，锁定已解除。");
        if (!HasRunLock()) runRecheckStarted = null;
        if (!inspectedImage)
        {
            var images = source.Modules.Where(module => string.Equals(module.Path, source.ExecutablePath,
                StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            layout = images is [var image] ? Lua546ImageLayout.ReadCandidate(image) : null;
            inspectedImage = true;
        }
        if (layout == null)
            return Result(request, ticks, budget, 0, "无法核对嵌入式 Lua 程序区段。", lockReply: lockReply);

        var sample = new BoundedReader(source, 512 * 1024, .5);
        long discoveryBytes = 0;
        if (request.Rediscover || runtime?.IsRooted(sample) != true)
        {
            var previous = runtime;
            if (request.Rediscover && locks.Status.Entries?.Count > 0)
                lockReply = locks.Stop("已重新识别运行时，已解除属性锁定。");
            inventoryWindow = null;
            inventoryOwner = "";
            var discovered = Lua546CandidateDiscovery.Discover(source, layout.RootSlots, layout.NativeVtables,
                Limits, layout.NativeCodeSpans);
            discoveryBytes = discovered.ReadBytes;
            if (discovered.Unique is not { } found)
            {
                if (HasRunLock() && discovered.Status != Lua546DiscoveryStatus.Ambiguous)
                    return Result(request, ticks, budget, discoveryBytes + sample.Bytes,
                        "等待重新核对原运行时。", lockReply: lockReply ?? HoldLock());
                runtime = null;
                if (locks.Status.Entries?.Count > 0)
                    lockReply = locks.Stop(discovered.Status == Lua546DiscoveryStatus.Ambiguous
                        ? "运行时不再唯一，已解除属性锁定。" : "原运行时无法核对，已解除属性锁定。");
                return Result(request, ticks, budget, discoveryBytes + sample.Bytes,
                    discovered.Status == Lua546DiscoveryStatus.Ambiguous
                        ? "检测到多个 Lua 主状态，当前会话归属待确认。" : "尚未确认唯一的活跃 Lua 主状态。", lockReply: lockReply);
            }
            runtime = found;
            if (previous != null && (found.MainState != previous.MainState || found.Globals != previous.Globals)
                && locks.Status.Entries?.Count > 0)
                lockReply = locks.Stop("运行时已更换，已解除属性锁定。");
        }

        var state = runtime;
        var extra = new BoundedReader(source, 128 * 1024, .25);
        try
        {
            string? requestedField = request.Write?.Field ?? request.Lock?.Target?.Field;
            var lockedFields = locks.Status.Entries?.Where(entry => entry.Active).Select(entry => entry.Field).ToArray();
            var first = ReadFrame(state, sample, extra, targetField: requestedField, lockedFields: lockedFields);
            var second = ReadFrame(state, sample, extra, first?.Inventory, requestedField, lockedFields: lockedFields);
            if (!source.IsAlive || first is null || second is null || !SamePlayer(first.Health, second.Health))
                return Result(request, ticks, budget, discoveryBytes + sample.Bytes + extra.Bytes,
                    "等待读取当前场景及玩家。", lockReply: lockReply ?? HoldLock());

            var reading = second.Health;
            if (reading.Transitioning || HasRunLock() && reading.SinglePlayer && reading.RunState == Lua546LocalHealth.RunState.Unknown)
                return Result(request, ticks, budget, discoveryBytes + sample.Bytes + extra.Bytes,
                    "等待局次、当前房间和玩家归属一致。", lockReply: lockReply ?? HoldLock());
            runRecheckStarted = null;
            string identity = second.Identity;
            if (reading.RunState == Lua546LocalHealth.RunState.Ended && HasRunLock())
                lockReply = locks.Stop("本局已结束，已解除属性锁定。");
            else if (locks.Status.Entries?.Any(entry => entry.Identity != identity || !reading.SinglePlayer) == true)
                lockReply = locks.Stop("局次或玩家归属已变化，已解除属性锁定。");
            else if (locks.Status.Active && reading.Current.Number() <= 0)
                lockReply = locks.Stop("玩家生命已归零，已解除属性锁定。");
            var fields = new List<EngineAttribute>();
            var applications = new Dictionary<string, Godot4TrialTarget>(StringComparer.Ordinal);
            // A moving number can still belong to the same independently verified slot.
            // The explicit application separately checks its exact original value.
            if (first.Health.Current == reading.Current || ConfirmedTarget(CurrentHealth) != null)
                AddConfirmed(CurrentHealthField(reading));
            if (reading.Maximum is { } maximum && first.Health.Maximum == maximum)
                fields.Add(Field("health.maximum", "最大生命", "有效上限双读", maximum.FieldName, maximum.Value,
                    new("M-0233", "total_cache", Basis: "adapter_contract"), 10));
            var confirmed = first.Extra.Select(entry => (entry.Table, entry.Path, entry.Name, entry.Value)).ToHashSet();
            var observed = second.Extra.Where(entry => confirmed.Contains((entry.Table, entry.Path, entry.Name, entry.Value))
                || ConfirmedTarget("player." + entry.FieldPath) != null).ToArray();
            if (first.Inventory is { } window && second.Inventory != null)
            {
                var visiblePaths = observed.Where(entry => entry.OwnedStack).Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);
                inventoryWindow = window with { Selected = window.Selected.Where(visiblePaths.Contains).ToArray() };
                inventoryOwner = second.SceneFingerprint;
            }
            foreach (var entry in observed)
                AddConfirmed(ExtraField(entry));
            long applicationReadBytes = 0;
            bool? compatible = null;
            EngineWriteResult? applied = null;
            if (request.Write is { } write)
            {
                if (!write.UserInitiated || request.WatchOnly
                    || !applications.TryGetValue(write.Field, out var target)
                    || write.PreparingLock && target.Storage.Field.CanLock != true
                    || string.IsNullOrEmpty(write.StorageBinding) || write.StorageBinding != target.Storage.Field.StorageBinding)
                    applied = new(false, false, "当前字段、存储绑定或显式应用授权未通过核对。");
                else if (locks.Conflicts(target))
                    applied = new(false, false, "该字段正在锁定。请先解除锁定。");
                else if (!CanModify())
                    applied = new(false, false, "当前进程的兼容性检查未通过。");
                else
                {
                    if (target.Storage.Field.CanLock == true) locks.BeginTrial(write);
                    applied = target switch
                    {
                        { Points: not null } => LinkedPointApply.Apply(source, ticks, target, write, () => ResolveFresh(write.Field)),
                        { LinkedEffectiveValue: not null } => LinkedPointApply.ApplyEffective(source, ticks, target, write,
                            () => ResolveFresh(write.Field)),
                        _ => Godot4Trial.Apply(source, ticks, target, write, () => ResolveFresh(write.Field))
                    };
                    Observe(write, applied);
                    if (target.Storage.Field.CanLock == true) locks.RecordTrial(write, applied, target);
                    if (applied is { ReadBackMatches: true, ObservedValue: { } value })
                    {
                        if (target.Points == null && target.LinkedEffectiveValue == null) UpdateField(target.Storage.Field, value);
                        else if (ResolveFresh(write.Field) is { } refreshed)
                            UpdateField(refreshed.Storage.Field, refreshed.Storage.Field.Value);
                        else fields.RemoveAll(field => field.Name == write.Field);
                    }
                }
            }
            if (request.Lock is { Action: "enable" or "pulse" } command && lockReply == null)
            {
                var current = command.Target is { } requested ? ConfirmedTarget(requested.Field) : null;
                if (!CanModify())
                    lockReply = locks.Stop("检测到反作弊或进程兼容性变化，已解除属性锁定。");
                else if (request.WatchOnly || command.Action == "enable" && (command.Target is not { UserInitiated: true } enable
                    || current?.Storage.Field.CanLock != true || enable.StorageBinding != current.Storage.Field.StorageBinding))
                    lockReply = locks.Status with { Message = "锁定授权、当前字段存储或进程未通过核对。" };
                else
                {
                    var sampled = new HashSet<string>(StringComparer.Ordinal);
                    lockReply = locks.HandlePinned(source, ticks, command, pin =>
                    {
                        string field = pin.Storage.Field.Name;
                        var target = sampled.Add(field) ? ConfirmedTarget(field) : ResolveFresh(field);
                        return target?.Storage.Field.CanLock == true ? target : null;
                    }, command.Action == "pulse" && reading.Run != null ? FollowRunField : null);
                    foreach (var observation in observations)
                        if (observation.Result is { ReadBackMatches: true, ObservedValue: { } locked }
                            && applications.TryGetValue(observation.Field, out var lockedTarget))
                            UpdateField(lockedTarget.Storage.Field, locked);
                }
            }
            var player = new EnginePlayer(identity, 1, fields, "当前玩家",
                "本地输入、在场实体及字段归属均已复读");
            string status = fields.Count == 1 && fields[0].Name == CurrentHealth
                ? "已确认当前玩家生命。" : $"已实读当前玩家的 {fields.Count} 项属性。";
            return Result(request, ticks, budget, discoveryBytes + sample.Bytes + extra.Bytes + applicationReadBytes,
                status, [player], applied: applied, lockReply: lockReply);

            void AddConfirmed(EngineAttribute field)
            {
                if (ConfirmedTarget(field.Name) is { } target)
                {
                    applications.Add(field.Name, target);
                    field = target.Storage.Field;
                }
                fields.Add(field);
            }

            Godot4TrialTarget? ConfirmedTarget(string field)
                => first.Applications.TryGetValue(field, out var before)
                    && second.Applications.TryGetValue(field, out var after)
                    && before.Storage.Field.StorageBinding == after.Storage.Field.StorageBinding ? after : null;

            void UpdateField(EngineAttribute field, string value)
            {
                int index = fields.FindIndex(entry => entry.Name == field.Name);
                string displayed = field.Type == nameof(NumberKind.Float64)
                    && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double scalar)
                    ? scalar.ToString("R", CultureInfo.InvariantCulture) : value;
                var updated = field with { Value = displayed };
                if (index >= 0) fields[index] = updated;
                else fields.Insert(0, updated);
            }

            bool CanModify() => !AntiCheatPreflight.HasLoadedModule(source.Modules)
                && (compatible ??= source is not NativeMemorySource
                    || AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules).Level == AntiCheatEvidenceLevel.NotObserved);

            LockLocation FollowRunField(Godot4TrialTarget pin, bool allowDiscovery)
            {
                // CanMove still checks the armed target, type, range and storage overlap.
                // Each fresh resolver independently checks the run, room, player and slot.
                string field = pin.Storage.Field.Name;
                var current = allowDiscovery ? ConfirmedTarget(field) : FreshLockTarget();
                if (current?.Storage.Field.CanLock != true)
                    return new(Waiting: true, Message: field == CurrentHealth ? "等待当前房间的生命存储复读。"
                        : "等待当前房间的属性存储可安全锁定。");
                if (current.Identity != pin.Identity)
                    return new(Message: "局次或玩家归属已变化。");
                return new(current, Recheck: FreshLockTarget);

                Godot4TrialTarget? FreshLockTarget()
                {
                    var target = ResolveFresh(field);
                    return target?.Storage.Field.CanLock == true ? target : null;
                }
            }

            Godot4TrialTarget? ResolveFresh(string field)
            {
                if (!CanModify()) return null;
                var verify = new BoundedReader(source, 192 * 1024, .25);
                var more = new BoundedReader(source, 96 * 1024, .25);
                try { return ReadFrame(state, verify, more, targetField: field, verifyOnly: true)?.Applications.GetValueOrDefault(field); }
                catch (Exception error) when (error is InvalidDataException or TimeoutException) { return null; }
                finally { applicationReadBytes += verify.Bytes + more.Bytes; }
            }
        }
        catch (Exception error) when (error is InvalidDataException or TimeoutException)
        {
            return Result(request, ticks, budget, discoveryBytes + sample.Bytes + extra.Bytes,
                "当前 Lua 对象读取不完整，等待复读。", lockReply: lockReply ?? HoldLock());
        }
    }

    sealed record Frame(Lua546LocalHealth.LocalHealthReading Health, string Identity, string SceneFingerprint,
        IReadOnlyList<Lua546PlayerFields.Entry> Extra,
        Dictionary<string, Godot4TrialTarget> Applications, Lua546PlayerFields.InventoryWindow? Inventory);

    // A changing health value does not invalidate an independently confirmed field on the same player.
    internal static bool SamePlayer(Lua546LocalHealth.LocalHealthReading before, Lua546LocalHealth.LocalHealthReading after)
        => before with { Current = after.Current, Maximum = after.Maximum } == after;

    Frame? ReadFrame(Lua546Candidate state, BoundedReader reader, BoundedReader extra,
        Lua546PlayerFields.InventoryWindow? frozen = null, string? targetField = null, bool verifyOnly = false,
        IReadOnlyList<string>? lockedFields = null)
    {
        var lua = new Lua546MemoryReader(reader);
        if (!state.IsRooted(reader) || lua.Globals(state.MainState) != state.Globals) return null;
        if (Lua546LocalHealth.Read(lua, state.Globals) is not { } health) return null;
        string fingerprint = SceneFingerprint(health, state);
        string identity = PlayerIdentity(health, state, fingerprint);
        IReadOnlyList<Lua546PlayerFields.Entry> properties = [];
        Lua546PlayerFields.InventoryWindow? inventory = null;
        var applications = new Dictionary<string, Godot4TrialTarget>(StringComparer.Ordinal);
        if (health.Transitioning)
            return new(health, identity, fingerprint, properties, applications, null);
        if (health.SinglePlayer && health.Current.Number() > 0 && (!verifyOnly || targetField == CurrentHealth))
        {
            var field = CurrentHealthField(health) with
            {
                CanTrialWrite = true, CanLock = true, WriteUnavailableReason = "",
                Note = "当前生命来源值 · 血条随游戏内生命事件刷新"
            };
            double minimum = health.Current.Tag == Lua546MemoryReader.IntegerTag ? 1 : double.Epsilon;
            double maximum = health.Maximum?.Value.Number() ?? MaximumExactCount;
            if (ResolveApplicationTarget(state, identity, fingerprint, lua, health.Component, health.FieldName, health.Current,
                field, minimum, maximum, integerOnly: false) is { } target)
                applications.Add(field.Name, target);
        }
        if (verifyOnly && targetField == CurrentHealth)
            return state.IsRooted(reader) ? new(health, identity, fingerprint, properties, applications, null) : null;
        try
        {
            var actorLua = new Lua546MemoryReader(extra);
            if (actorLua.Globals(state.MainState) == state.Globals)
            {
                var previous = inventoryWindow != null && inventoryOwner == fingerprint ? inventoryWindow : null;
                var sampled = Lua546PlayerFields.Read(actorLua, health, previous, frozen, targetField, verifyOnly, lockedFields);
                properties = sampled.Entries;
                inventory = sampled.Inventory;
                if (health.SinglePlayer)
                {
                    bool living = health.Current.Number() > 0;
                    bool uniqueOutgoing = properties.Where(entry => entry.Multiplier != null || IsOutgoingDamageSource(entry))
                        .Take(2).Count() == 1;
                    foreach (var entry in properties)
                        if ((!verifyOnly || targetField == "player." + entry.FieldPath)
                            && ResolveApplicationField(state, identity, fingerprint, actorLua, entry, uniqueOutgoing,
                                allowDirectLock: living, allowRunLock: living && health.Run != null) is { } target)
                            applications.TryAdd(target.Storage.Field.Name, target);
                }
            }
        }
        catch (Exception error) when (error is InvalidDataException or TimeoutException)
        {
            // A partial optional read cannot retire independently confirmed health.
        }
        return state.IsRooted(reader) ? new(health, identity, fingerprint, properties, applications, inventory) : null;
    }

    static Godot4TrialTarget? ResolveApplicationField(Lua546Candidate state, string identity, string fingerprint,
        Lua546MemoryReader lua, Lua546PlayerFields.Entry entry, bool uniqueOutgoing, bool allowDirectLock, bool allowRunLock)
    {
        if (entry.Multiplier is { } multiplier)
        {
            if (!uniqueOutgoing) return null;
            bool integerOnly = entry.Value.Tag == Lua546MemoryReader.IntegerTag
                || multiplier.Effective.Tag == Lua546MemoryReader.IntegerTag;
            var multiplierField = ExtraField(entry) with
            {
                CanTrialWrite = true, CanLock = allowRunLock, WriteUnavailableReason = "",
                EditScope = "来源值",
                Note = integerOnly ? "同时应用倍率基值与生效值 · 当前存储接受整数倍率"
                    : "同时应用倍率基值与生效值"
            };
            if (ResolveScalarStorage(state, lua, entry.Table, entry.Name, entry.Value, multiplierField,
                    multiplier.Guards) is not { } basisStorage
                || ResolveScalarStorage(state, lua, entry.Table, "val", multiplier.Effective,
                    Field("val", "", "", "val", multiplier.Effective, null, 0), multiplier.Guards) is not { } effectiveStorage)
                return null;
            var linked = new Godot4TrialTarget(identity, fingerprint, basisStorage,
                integerOnly ? 1 : double.Epsilon, integerOnly ? MaximumExactCount : double.MaxValue, integerOnly)
            {
                LinkedEffectiveValue = effectiveStorage
            };
            return linked with { Storage = basisStorage with { Field = multiplierField with
                { StorageBinding = LinkedPointApply.EffectiveStorageBinding(linked) } } };
        }

        if (entry.Points is { } balance)
        {
            var available = ExtraField(entry) with
            {
                CanTrialWrite = true, WriteUnavailableReason = "",
                Note = "单次应用会联动累计获得点数，并保留已消费点数"
            };
            var earned = balance.Earned;
            var cap = balance.Cap;
            if (ResolveScalarStorage(state, lua, entry.Table, earned.Name, earned.Value,
                    Field(earned.Name, "", "", earned.Name, earned.Value, null, 0)) is not { } earnedStorage
                || ResolveScalarStorage(state, lua, entry.Table, cap.Name, cap.Value,
                    Field(cap.Name, "", "", cap.Name, cap.Value, null, 0)) is not { } capStorage
                || ResolveApplicationTarget(state, identity, fingerprint, lua, entry.Table, entry.Name, entry.Value,
                    available, 0, balance.MaximumAvailable, integerOnly: true) is not { } target)
                return null;
            target = target with { Points = new(earnedStorage, capStorage) };
            return target with
            {
                Storage = target.Storage with { Field = available with { StorageBinding = LinkedPointApply.StorageBinding(target) } }
            };
        }

        bool component = entry.Path.StartsWith("components.", StringComparison.OrdinalIgnoreCase)
            && entry.Path.Count(c => c == '.') == 1;
        bool movement = component && entry.Clue.Meaning is { ConceptId: "M-0126", CalculationRole: "source" };
        bool luck = component && entry.Clue.Meaning is { ConceptId: "M-0029", CalculationRole: "source" }
            && EngineFieldNames.Normalize(entry.Name) == "baseluck" && entry.Value.Number() is >= 0 and <= 1;
        bool stack = entry.OwnedStack && entry.Value.Number() is >= 1 and <= MaximumExactCount;
        bool outgoing = uniqueOutgoing && IsOutgoingDamageSource(entry);
        if (!movement && !luck && !stack && !outgoing) return null;
        var field = ExtraField(entry) with
        {
            CanTrialWrite = true, CanLock = allowDirectLock, WriteUnavailableReason = "",
            EditScope = outgoing ? "来源值" : "",
            Note = stack ? "已有堆叠数量 · 重新打开背包或制作页面核对"
                : luck ? "基础幸运概率 · 与游戏内修饰值合算"
                : outgoing ? "出手伤害倍率来源值 · 用下一次普通攻击核对扣血"
                : "基础移动速度来源值 · 停步再跑可核对效果"
        };
        double minimum = stack || outgoing && entry.Value.Tag == Lua546MemoryReader.IntegerTag ? 1
            : outgoing ? double.Epsilon : 0;
        return ResolveApplicationTarget(state, identity, fingerprint, lua, entry.Table, entry.Name, entry.Value, field,
            minimum, stack ? MaximumExactCount : luck ? 1 : double.MaxValue, integerOnly: stack);
    }

    static bool IsOutgoingDamageSource(Lua546PlayerFields.Entry entry)
        => entry.Clue.Meaning is { ConceptId: "M-0012", CalculationRole: "source" }
            && LuaPlayerFieldClues.IsDirectOutgoingDamageMultiplier(entry.Path, entry.Name);

    static Godot4TrialTarget? ResolveApplicationTarget(Lua546Candidate state, string identity, string fingerprint,
        Lua546MemoryReader lua, ulong table, string name, Lua546MemoryReader.Value value, EngineAttribute field,
        double minimum, double maximum, bool integerOnly)
    {
        if (ResolveScalarStorage(state, lua, table, name, value, field) is not { } storage) return null;
        var target = new Godot4TrialTarget(identity, fingerprint, storage, minimum, maximum, IntegerOnly: integerOnly);
        return target with { Storage = storage with { Field = field with { StorageBinding = Godot4Trial.StorageBinding(target) } } };
    }

    static Godot4Storage? ResolveScalarStorage(Lua546Candidate state, Lua546MemoryReader lua, ulong table,
        string name, Lua546MemoryReader.Value value, EngineAttribute field,
        IReadOnlyList<Godot4MemoryGuard>? additionalGuards = null)
    {
        if (lua.FindNumericStorage(table, name) is not { } slot || slot.Value != value) return null;
        Godot4MemoryGuard[] context =
        [
            ..state.RootPath.Select(link => new Godot4MemoryGuard(link.Slot, BitConverter.GetBytes(link.Value))),
            new(table + Lua546MemoryReader.TableNode, BitConverter.GetBytes(slot.NodeArray)),
            .. additionalGuards ?? []
        ];
        return new Godot4Storage(slot.Address, slot.NodeBytes[..sizeof(ulong)], field,
            slot.Address + sizeof(ulong), slot.NodeBytes[sizeof(ulong)..], ContextGuards: context);
    }

    static EngineAttribute CurrentHealthField(Lua546LocalHealth.LocalHealthReading reading)
        => Field(CurrentHealth, "当前生命", "当前玩家双读", reading.FieldName, reading.Current,
            new("M-0232", "current_state", Basis: "adapter_contract"), 10);

    static EngineAttribute ExtraField(Lua546PlayerFields.Entry entry) =>
        Field("player." + entry.FieldPath, entry.Clue.Label,
            entry.Clue.IsTentative ? "当前玩家实读 · 字段含义待核对" : "当前玩家双读",
            entry.FieldPath, entry.Value, entry.Clue.Meaning, entry.Clue.IsTentative ? 1 : 6);

    string SceneFingerprint(Lua546LocalHealth.LocalHealthReading reading, Lua546Candidate state)
        => Digest(string.Create(CultureInfo.InvariantCulture,
            $"{instance}:{state.MainState}:{reading.Scene}:{reading.Generation}:{reading.Controller}:{reading.Actor}:{reading.Component}"));

    string PlayerIdentity(Lua546LocalHealth.LocalHealthReading reading, Lua546Candidate state, string room)
    {
        if (reading.Run is not { } run) return "lua:" + room;
        // The controller and user ID survive ordinary travel. Its input entity
        // can be rebuilt; its current backlink is revalidated in ReadRun.
        return "lua:run:" + Digest(string.Create(CultureInfo.InvariantCulture,
            $"{instance}:{state.MainState}:{run.Scope}:{run.Record}:{run.Token}:{run.ExpeditionToken}:{reading.Controller}:{run.User}"));
    }

    static string Digest(string key) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));

    static EngineAttribute Field(string name, string label, string note, string source,
        Lua546MemoryReader.Value value, AttributeMeaning? meaning, int evidenceRank)
    {
        var isInteger = value.Tag == Lua546MemoryReader.IntegerTag;
        string text = isInteger ? value.Integer().ToString(CultureInfo.InvariantCulture)
            : value.Number().ToString("R", CultureInfo.InvariantCulture);
        return new(name, text, isInteger ? nameof(NumberKind.Int64) : nameof(NumberKind.Float64),
            label, note, SourceName: source, Meaning: meaning,
            EvidenceRank: evidenceRank, WriteUnavailableReason: WriteUnavailable, CanLock: false);
    }

    EngineSnapshot Result(EngineRequest request, long ticks, BoundedReader budget,
        long readBytes, string message, IReadOnlyList<EnginePlayer>? players = null, bool complete = true,
        EngineWriteResult? applied = null, EngineLockStatus? lockReply = null)
        => new(request.ProcessId, ticks, message, Engine, "当前玩家双读", players ?? [],
            readBytes, budget.Watch.Elapsed.TotalMilliseconds, complete,
            WriteResult: request.Write == null ? null : applied ?? new(false, false, WriteUnavailable),
            LockStatus: lockReply ?? (request.Lock != null || locks.Status.Entries?.Count > 0 ? locks.Status : null),
            WriteObservations: observations.Count == 0 ? null : observations.ToArray(),
            GenericReadOnly: true, SingleTrialAvailable: players?.Any(player => player.Fields.Any(field => field.CanTrialWrite)) == true,
            ExperimentalLockAvailable: locks.Status.Active || players?.Any(player => player.Fields.Any(field => field.CanLock == true)) == true,
            GameplayHint: TrainerGameplay.Combat);

    bool HasRunLock() => locks.Status.Entries?.Any(entry => entry.Active
        && entry.Identity.StartsWith("lua:run:", StringComparison.Ordinal)) == true;

    EngineLockStatus? HoldLock()
    {
        if (!locks.Status.Active) return null;
        if (HasRunLock())
        {
            long time = now();
            runRecheckStarted ??= time;
            if (time - runRecheckStarted.Value >= RunRecheckMilliseconds)
                return locks.Stop("等待同局玩家重新核对超时，已解除属性锁定。");
        }
        return locks.HoldForRead("等待当前玩家和房间重新核对。");
    }

    void Observe(EngineWriteRequest request, EngineWriteResult result)
        => observations.Add(new(DateTimeOffset.UtcNow, request.Identity, request.Field, request.Type,
            request.ExpectedValue, request.NewValue, result));

    public EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long ticks, Exception error)
        => Result(request, ticks, budget, budget.Bytes, "Lua 会话读取中断，请重新识别。", complete: false,
            lockReply: locks.Stop("读取中断，已解除属性锁定。"));

    public void Dispose() => locks.Dispose();
}
