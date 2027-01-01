// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using CheatL.Core;

namespace CheatL.GodotProbe;

internal sealed class Unreal427AdapterSession : IProbeAdapter
{
    const string DefaultEngine = "Unreal 4.27";
    const string Rule = "主视口单人玩家与反射属性";
    readonly List<EngineWriteObservation> observations = [];
    readonly Dictionary<ulong, Unreal427FunctionIndex> functionIndex = [];
    readonly Dictionary<ulong, Unreal427PropertyIndex> propertyIndex = [];
    readonly Godot4LockSession locks;
    readonly Unreal427RecipeZeroCost recipeZeroCost = new();
    readonly Unreal427EnemyOneHitKill enemyOneHitKill = new();
    readonly WriteSnapbackTracker snapback = new();
    Unreal427Runtime? runtime;
    Unreal427Object? engine;
    UnrealPropertyLayout? propertyLayout;
    string? engineName;
    bool? compatible;
    bool hasConfirmedVehicle;
    bool hasConfirmedPlayer;

    readonly bool exerciseExperimentalResourceSwitches;

    internal Unreal427AdapterSession(bool exerciseExperimentalResourceSwitches = false)
    {
        this.exerciseExperimentalResourceSwitches = exerciseExperimentalResourceSwitches;
        locks = new(observeWrite: (request, result) => observations.Add(new(DateTimeOffset.UtcNow, request.Identity,
            request.Field, request.Type, request.ExpectedValue, request.NewValue, result)));
    }

    internal static bool MatchesSource(IMemorySource source) =>
        EngineDetector.SupportsUnrealReflection(EngineDetector.Detect(source.ExecutablePath,
            source.Modules.Select(module => module.Name)));

    static string ResolveEngineDisplay(IMemorySource source)
    {
        string evidence = EngineDetector.Detect(source.ExecutablePath, source.Modules.Select(module => module.Name));
        if (evidence.StartsWith("推测 Unreal 5.", StringComparison.Ordinal)) return "Unreal 5";
        if (evidence.StartsWith("推测 Unreal 4.25.", StringComparison.Ordinal)
            || evidence.StartsWith("推测 Unreal 4.26.", StringComparison.Ordinal))
            return "Unreal 4";
        if (evidence.StartsWith("推测 Unreal（", StringComparison.Ordinal)) return "Unreal";
        return DefaultEngine;
    }

    public EngineSnapshot Handle(IMemorySource source, BoundedReader budget, EngineRequest request)
    {
        observations.Clear();
        long ticks = source.StartTicks;
        engineName ??= ResolveEngineDisplay(source);
        EngineLockStatus? lockReply = null;
        if (request.Lock is { Action: "disable" or "remove" } release)
            lockReply = locks.Handle(source, ticks, release, _ => null);
        if (request.Rediscover)
        {
            lockReply = locks.Stop("已重新识别，锁定已解除。");
            engine = null;
            runtime = null;
            propertyLayout = null;
            hasConfirmedVehicle = false;
            hasConfirmedPlayer = false;
            functionIndex.Clear();
            propertyIndex.Clear();
            if (recipeZeroCost.IsActive)
                recipeZeroCost.ResetDiscovery();
            else
                recipeZeroCost.Reset();
            enemyOneHitKill.Reset();
            snapback.Clear();
        }
        if (request.WatchOnly) lockReply = locks.Stop("仅观察，锁定已解除。");
        if (request.Write != null && request.Lock != null)
            return Rejected(request, budget, ticks, "一次只能执行一种修改操作。", complete: false);

        runtime ??= Unreal427Runtime.Discover(source, budget);
        if (runtime is not { } resolved)
            return Rejected(request, budget, ticks, "当前 Win64 对象注册表未能唯一确认。", complete: false);
        if (compatible == null || request.Rediscover || request.Write != null || request.Lock is { Action: "enable" or "pulse" })
            compatible = source is not NativeMemorySource
                || AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules).Level == AntiCheatEvidenceLevel.NotObserved;

        (string Identity, Godot4TrialTarget[] Fields, EngineAttribute[] Totals, HashSet<string>? UnreadableRules)? state;
        string? readFailure = null;
        Unreal427LocalPlayer? displayOwner = null;
        Unreal427VehicleOwner? displayVehicle = null;
        Unreal427Reflection? displayReflection = null;
        try { state = ReadCurrent(allowDiscovery: true); }
        catch (Exception error) when ((hasConfirmedVehicle || hasConfirmedPlayer) && error is InvalidDataException or IOException or TimeoutException)
        {
            // No action has reached its write path yet. Verify the vehicle or player again on the next sample.
            state = null;
            readFailure = error.Message;
        }
        if (state == null) return WaitingForVehicle(readFailure);
        hasConfirmedVehicle |= displayVehicle != null;
        hasConfirmedPlayer |= displayOwner != null;
        var (identity, fields, totals, unreadableRules) = state.Value;
        bool writable = fields.Any(target => target.Storage.Field.CanTrialWrite);
        if (locks.Status.Entries is { Count: > 0 } entries
            && (!writable || entries.Any(entry => entry.Identity != identity)))
            lockReply = locks.Stop(hasConfirmedVehicle
                ? "当前车辆归属或可应用状态已变化，已解除锁定。"
                : "当前受控对象归属或可应用状态已变化，已解除锁定。");

        EngineWriteResult? writeReply = null;
        Dictionary<string, EngineAttribute>? actionReadbacks = null;
        bool freshVehicleUnavailable = false;
        HashSet<string>? freshUnreadableRules = null;
        HashSet<string>? unavailableAfterWrite = null;
        if (request.Write is { } edit)
        {
            // Re-verify the exact edited field without property-index caching so active edits never depend on
            // cached declaring metadata and never get truncated out of a 384-field sample budget.
            bool useTargetedFresh = edit.Field != Unreal427RecipeZeroCost.FieldName
                && edit.Field != Unreal427EnemyOneHitKill.FieldName
                && engine != null;
            var target = useTargetedFresh ? Fresh(edit.Field) : Find(fields, edit.Field);
            if (!edit.UserInitiated || request.Rediscover || target?.Storage.Field.CanTrialWrite != true
                || string.IsNullOrEmpty(edit.StorageBinding) || edit.StorageBinding != target.Storage.Field.StorageBinding)
                writeReply = new(false, false, "当前玩家、字段绑定或显式应用授权未通过核对。");
            else if (edit.Field == Unreal427RecipeZeroCost.FieldName && displayReflection != null && displayOwner != null)
            {
                if (locks.Conflicts(target))
                    writeReply = new(false, false, "该字段正在锁定，请先解除再应用。");
                else
                {
                    writeReply = recipeZeroCost.Apply(source, ticks, displayReflection, budget, displayOwner, displayVehicle,
                        identity, edit);
                    observations.Add(new(DateTimeOffset.UtcNow, edit.Identity, edit.Field, edit.Type,
                        edit.ExpectedValue, edit.NewValue, writeReply));
                }
            }
            else if (edit.Field == Unreal427EnemyOneHitKill.FieldName && displayReflection != null && displayOwner != null)
            {
                if (locks.Conflicts(target))
                    writeReply = new(false, false, "该字段正在锁定，请先解除再应用。");
                else
                {
                    writeReply = enemyOneHitKill.Apply(source, ticks, displayReflection, budget, displayOwner, displayVehicle,
                        identity, edit);
                    observations.Add(new(DateTimeOffset.UtcNow, edit.Identity, edit.Field, edit.Type,
                        edit.ExpectedValue, edit.NewValue, writeReply));
                }
            }
            else
            {
                var field = target.Storage.Field;
                bool gameSwitch = TrainerCatalog.IsGameSwitch(field);
                bool switchOff = gameSwitch && edit is { Type: "Bool", NewValue: "false", PreparingLock: false }
                    && edit.Identity == identity && edit.StartTicks == ticks && edit.ExpectedValue == field.Value;
                bool released = switchOff && locks.Conflicts(target);
                if (released)
                    locks.Handle(source, ticks, new("disable", Identity: identity, Field: edit.Field), _ => null);

                if (locks.Conflicts(target))
                    writeReply = new(false, false, "该字段正在锁定，请先解除再应用。");
                else
                {
                    locks.BeginTrial(edit);
                    LockReadGap gap = LockReadGap.None;
                    Godot4TrialTarget? checkedBefore = null;
                    if (gameSwitch && field.RelatedQuantity != null)
                        writeReply = Godot4Trial.ApplyGameSwitch(source, ticks, target, edit, () => ReadActionField(edit.Field),
                            () => (gap = PostWriteGap(target)) != LockReadGap.None);
                    else if (edit.PreparingLock && field.LiveLockTarget)
                        writeReply = Godot4Trial.PrepareLiveLock(source, ticks, target, edit,
                            () => ReadActionField(edit.Field), out checkedBefore);
                    else if (field.LiveLockTarget && Godot4Trial.IsLiveTickDrift(edit.ExpectedValue, field.Value))
                        writeReply = Godot4Trial.ApplyLiveFloat(source, ticks, target, edit,
                            () => ReadActionField(edit.Field), out checkedBefore);
                    else
                        writeReply = Godot4Trial.Apply(source, ticks, target, edit, () => ReadActionField(edit.Field));
                    var checkedEdit = checkedBefore == null ? edit : edit with { ExpectedValue = checkedBefore.Storage.Field.Value };
                    if (gap == LockReadGap.Field)
                        writeReply = writeReply with { Message = "开关应用的即时原始回读一致，等待恢复同一开关的余量读取。" };
                    if (!switchOff) locks.RecordTrial(checkedEdit, writeReply, checkedBefore ?? target);
                    else if (writeReply.ReadBackMatches) writeReply = writeReply with { Message = "开关关闭的即时回读一致。" };
                    else if (released) writeReply = writeReply with { Message = "已解除本项锁定。关闭结果：" + writeReply.Message };
                    observations.Add(new(DateTimeOffset.UtcNow, edit.Identity, edit.Field, edit.Type,
                        checkedEdit.ExpectedValue, edit.NewValue, writeReply));
                    if (!edit.PreparingLock && edit.Type != "Bool")
                        snapback.RecordApplied(identity, edit.Field, edit.StorageBinding, checkedEdit.ExpectedValue,
                            edit.NewValue, writeReply);
                    if (writeReply.ReadBackMatches)
                        TrySyncGasAttributeSibling(source, fields, checkedBefore ?? target, edit.NewValue, ReadActionField);
                    if (gap == LockReadGap.Owner)
                        return WaitingForVehicle(writeReply.Message, writeReply);
                }
                if (released) lockReply = locks.Status;
            }
        }
        else if (request.Lock is { Action: "enable" or "pulse" } command && lockReply == null)
        {
            if (command.Action == "enable" && (command.Target is not { UserInitiated: true } target
                || Find(fields, target.Field)?.Storage.Field is not { CanLock: true } field
                || target.StorageBinding != field.StorageBinding))
                lockReply = locks.Status with { Message = "启锁授权或字段绑定已变化。" };
            else
            {
                var sampled = new HashSet<string>(StringComparer.Ordinal);
                bool lostPostWriteOwner = false;
                lockReply = locks.HandlePinned(source, ticks, command, pin =>
                {
                    string field = pin.Storage.Field.Name;
                    return sampled.Add(field) ? Find(fields, field) : ReadActionField(field);
                }, follow: (pin, _) => pin.Storage.Field.StorageBinding is { } binding
                    && unreadableRules?.Contains(binding) == true
                    ? new(Waiting: true, Message: "当前开关的余量暂时读不到，已保留锁定目标。")
                    : null,
                    postWriteGap: pin =>
                    {
                        var gap = PostWriteGap(pin);
                        lostPostWriteOwner |= gap == LockReadGap.Owner;
                        return gap;
                    });
                if (lostPostWriteOwner)
                    return WaitingForVehicle("锁定回写已有即时原始读数，等待复核原归属。");
                if (lockReply.Entries is { Count: > 0 } lockedEntries)
                {
                    foreach (var locked in lockedEntries)
                    {
                        if (!locked.Active || string.IsNullOrEmpty(locked.Value)) continue;
                        if (Find(fields, locked.Field) is { } lockedTarget)
                            TrySyncGasAttributeSibling(source, fields, lockedTarget, locked.Value, ReadActionField);
                    }
                }
            }
        }

        var values = totals.Concat(fields.Select(target => target.Storage.Field))
            .Where(field => field.StorageBinding is not { } binding || unavailableAfterWrite?.Contains(binding) != true)
            .ToArray();
        for (int observationIndex = 0; observationIndex < observations.Count; observationIndex++)
        {
            var observation = observations[observationIndex];
            if (observation.Result is not { ReadBackMatches: true, ObservedValue: { } actual }) continue;
            int index = Array.FindIndex(values, field => field.Name == observation.Field);
            if (index < 0) continue;

            // A matching write confirmed the last resolver's object. Share that resource reading with the row.
            var confirmed = actionReadbacks?.GetValueOrDefault(observation.Field);
            if (observation.Result.Attempted && confirmed is { RelatedQuantity: { } quantity }
                && confirmed.StorageBinding == values[index].StorageBinding)
            {
                values[index] = confirmed;
                observations[observationIndex] = confirmed.Value == actual
                    ? observation with { RelatedQuantityReadBack = quantity }
                    : observation with { ObservedSubsequentValue = confirmed.Value };
            }
            else
                values[index] = values[index] with { Value = actual };
        }

        if (displayReflection != null && displayOwner != null)
        {
            try
            {
                values = [.. values, .. Unreal427BackpackObservation.Read(displayReflection, budget, displayOwner)];
            }
            catch (Exception error) when (error is TimeoutException or IOException or InvalidDataException)
            {
                // Optional resource observations do not invalidate a confirmed action or lock.
            }
        }
        var activeLocks = (lockReply ?? locks.Status).Entries?.Where(entry => entry.Active)
            .Select(entry => entry.Field).ToHashSet(StringComparer.Ordinal);
        values = snapback.Annotate(identity, values, activeLocks);
        if (displayVehicle == null && values.Length == 0) return WaitingForVehicle(readFailure);

        string scope = displayVehicle == null ? "当前玩家" : "当前车辆和玩家";
        string evidence = displayVehicle == null ? "主视口、控制器和受控对象的归属已核对" : "主视口、控制器和在场车辆的归属已核对";
        return new(request.ProcessId, ticks, $"已读到{scope}的 {values.Length} 项属性。", engineName ?? DefaultEngine, Rule,
            [new(identity, 1, values, "当前玩家", evidence)],
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, true, WriteResult: writeReply,
            LockStatus: lockReply ?? locks.Status, WriteObservations: observations.ToArray(),
            SingleTrialAvailable: writable, ExperimentalLockAvailable: writable,
            GameplayHint: displayVehicle == null ? TrainerGameplay.General : TrainerGameplay.DrivingSurvival);

        EngineSnapshot WaitingForVehicle(string? detail, EngineWriteResult? attemptedWrite = null)
        {
            bool hasConfirmedTarget = hasConfirmedVehicle || hasConfirmedPlayer;
            string waiting = hasConfirmedVehicle
                ? "等待重新核对当前车辆或受控对象。"
                : hasConfirmedPlayer
                    ? "等待重新核对当前受控对象。"
                    : "等待定位当前受控对象（角色或车辆）。";
            bool retainLock = hasConfirmedTarget && compatible == true && locks.Status.Active;
            if (retainLock)
            {
                var held = locks.HoldForRead(waiting + "已保留锁定目标。", lockReply?.Message);
                lockReply = held with
                {
                    Entries = held.Entries?.Select(entry => entry with { RecoverOnReadFailure = entry.Active && entry.Waiting }).ToArray()
                };
            }
            else if (locks.Status.Active)
                lockReply = locks.Stop("应用条件已变化，已解除锁定。");
            var rejected = Rejected(request, budget, ticks, detail == null ? waiting : waiting + " " + detail, complete: engine == null);
            return rejected with
            {
                WriteResult = attemptedWrite ?? rejected.WriteResult,
                LockStatus = lockReply ?? locks.Status,
                LockRecoveryAvailable = retainLock,
                ApplicationRecoveryAvailable = hasConfirmedTarget,
                ApplicationStatus = hasConfirmedTarget ? waiting : "",
                WriteObservations = observations.Count > 0 ? observations.ToArray() : null
            };
        }

        (string Identity, Godot4TrialTarget[] Fields, EngineAttribute[] Totals, HashSet<string>? UnreadableRules)? ReadCurrent(
            bool allowDiscovery, string? onlyField = null)
        {
            if (resolved.Names.Refresh(budget) is not { } names) return null;
            // Targeted action reads (Fresh / Write / Lock) reread full declaring metadata without cache;
            // full snapshot polls reuse propertyIndex so large UE5 worlds never thrash between polls.
            var cache = onlyField == null && request.Lock == null ? propertyIndex : null;
            var reflection = new Unreal427Reflection(resolved with { Names = names }, budget, functionIndex, cache, propertyLayout);
            try
            {
                var owner = engine == null
                    ? allowDiscovery ? Unreal427LocalPlayer.Discover(reflection, out engine) : null
                    : Unreal427LocalPlayer.Read(reflection, engine);
                if (owner == null) return null;
                engine = owner.Engine;
                var reading = Unreal427VehicleObservation.Read(reflection, owner, exerciseExperimentalResourceSwitches);
                if (allowDiscovery)
                {
                    displayOwner = owner;
                    displayVehicle = reading?.Vehicle;
                    displayReflection = reflection;
                }
                bool canEdit = owner.Standalone && compatible == true && !request.WatchOnly;
                if (reading == null)
                {
                    string actorIdentity = EngineObservationBinding.Create(FormattableString.Invariant(
                        $"ue427-pawn:{ticks}:{owner.World.Address:X}:{owner.Instance.Address:X}:{owner.Controller.Index}:{owner.Controller.Serial}:{owner.Pawn.Index}:{owner.Pawn.Serial}"));
                    // Preserve vehicle lock recovery when a vehicle-scoped lock is active, without blocking pawn-scoped locks.
                    if (hasConfirmedVehicle && locks.Status.Active
                        && (locks.Status.Entries == null || locks.Status.Entries.Any(entry => entry.Identity != actorIdentity)))
                        return null;
                    if (!allowDiscovery && onlyField == null) return null;
                    var pawnTargets = new List<Godot4TrialTarget>();
                    AddPlayerAndOwnedTargets(reflection, owner, null, actorIdentity, canEdit, pawnTargets, [], onlyField);
                    return (actorIdentity, pawnTargets.ToArray(), [], null);
                }
                var vehicle = reading.Vehicle;
                string id = EngineObservationBinding.Create(FormattableString.Invariant(
                    $"ue427-player:{ticks}:{owner.World.Address:X}:{owner.Instance.Address:X}:{owner.Player.Index}:{owner.Player.Serial}:{owner.Controller.Address:X}:{owner.Controller.Index}:{owner.Controller.Serial}:{vehicle.Actor.Address:X}:{vehicle.Actor.Index}:{vehicle.Actor.Serial}"));
                var targets = new List<Godot4TrialTarget>(4);
                var totals = new List<EngineAttribute>(2);
                if (reading.FuelTotal is { } fuelTotal) totals.Add(Total(fuelTotal, electric: false));
                if (reading.ChargeTotal is { } chargeTotal) totals.Add(Total(chargeTotal, electric: true));
                if (reading.Fuel is { } fuel) targets.Add(Target(id, owner, vehicle, fuel, false, canEdit));
                if (reading.Charge is { } charge) targets.Add(Target(id, owner, vehicle, charge, true, canEdit));
                if (vehicle.Manager is { } manager && reflection.Properties(manager) is { } managerFields)
                {
                    if (allowDiscovery) totals.AddRange(ConditionSummaries(reflection, manager, managerFields));
                    AddMultiplier(["enginefuelmultiplier", "fuelconsumptionscale", "fuelusagemultiplier"], "引擎燃油倍率");
                    AddMultiplier(["enginelimmultiplier", "enginebatterymultiplier", "batteryconsumptionscale"], "引擎 LIM 倍率");

                    void AddMultiplier(string[] roles, string label)
                    {
                        var matches = managerFields.Where(field => roles.Contains(EngineFieldNames.Normalize(field.Name))).Take(2).ToArray();
                        if (matches is not [var property]
                            || reflection.Scalar(manager, property, out _) is not { Kind: NumberKind.Float32 or NumberKind.Float64, Value: >= 0 } scalar
                            || !double.IsFinite(scalar.Value))
                            return;
                        var field = new EngineAttribute($"vehicle.settings.{property.Name}",
                            scalar.Kind == NumberKind.Float32
                                ? ((float)scalar.Value).ToString("R", CultureInfo.InvariantCulture)
                                : scalar.Value.ToString("R", CultureInfo.InvariantCulture),
                            scalar.Kind.ToString(), label, "当前车辆管理器的独立数值字段", CanTrialWrite: canEdit,
                            EditScope: "直接成员", EvidenceRank: 9, CanLock: canEdit)
                        {
                            LiveLockTarget = canEdit,
                            Group = "核心状态",
                            Structure = new("vehiclemanager", "player_core", "runtime", false, false)
                        };
                        targets.Add(Bind(id, owner, vehicle, manager, property.Offset, field, scalar.Bytes, [],
                            scalar.Kind == NumberKind.Float32 ? float.MaxValue : double.MaxValue,
                            integerOnly: false, includePawn: false));
                    }
                }
                AddPlayerAndOwnedTargets(reflection, owner, vehicle, id, canEdit, targets, totals, onlyField);
                HashSet<string>? waiting = null;
                if (canEdit && reading.UnreadableRules.Count > 0)
                {
                    waiting = new(StringComparer.Ordinal);
                    foreach (var rule in reading.UnreadableRules)
                    {
                        var control = rule.Control;
                        var field = new EngineAttribute($"vehicle.controls.{control.Field.Name}",
                            control.Bytes[0] == 0 ? "false" : "true", "Bool");
                        var pin = Bind(id, owner, vehicle, rule.Store, control.Field.Offset, field, control.Bytes,
                            rule.Guards, 1, integerOnly: false, includePawn: false);
                        waiting.Add(pin.Storage.Field.StorageBinding!);
                    }
                }
                return (id, targets.ToArray(), totals.ToArray(), waiting);
            }
            finally
            {
                propertyLayout = reflection.CalibratedLayout ?? propertyLayout;
            }
        }

        void AddPlayerAndOwnedTargets(Unreal427Reflection reflection, Unreal427LocalPlayer owner,
            Unreal427VehicleOwner? vehicle, string id, bool canEdit, List<Godot4TrialTarget> targets,
            List<EngineAttribute> totals, string? onlyField)
        {
            if (onlyField == null || onlyField == Unreal427TimeDilation.FieldName)
            {
                try
                {
                    if (Unreal427TimeDilation.ReadTarget(reflection, owner, id, vehicle, canEdit) is { } timeTarget)
                        targets.Add(timeTarget);
                }
                catch (Exception error) when (error is TimeoutException or IOException or InvalidDataException)
                {
                    // Optional time-dilation observation never blocks player/vehicle bindings.
                }
            }
            if (onlyField == null || onlyField.StartsWith("player.resources.", StringComparison.Ordinal))
            {
                try
                {
                    foreach (var target in Unreal427PlayerHealthObservation.ReadTargets(reflection, owner, id, vehicle, canEdit))
                        if (onlyField == null || target.Storage.Field.Name == onlyField)
                            targets.Add(target);
                }
                catch (Exception error) when (error is TimeoutException or IOException or InvalidDataException)
                {
                    // Optional resource observations do not invalidate confirmed vehicle bindings.
                }
            }
            if (onlyField == null || !onlyField.StartsWith("player.resources.", StringComparison.Ordinal)
                && !onlyField.StartsWith("vehicle.totals.", StringComparison.Ordinal)
                && !onlyField.StartsWith("vehicle.settings.", StringComparison.Ordinal)
                && !onlyField.StartsWith("vehicle.controls.", StringComparison.Ordinal)
                && onlyField != Unreal427TimeDilation.FieldName
                && onlyField != Unreal427RecipeZeroCost.FieldName
                && onlyField != Unreal427EnemyOneHitKill.FieldName)
            {
                var known = totals.Select(item => item.Name).Concat(targets.Select(item => item.Storage.Field.Name));
                foreach (var target in Unreal427OwnedFieldObservation.ReadTargets(reflection, budget, owner, vehicle,
                    id, canEdit, known, onlyField))
                    targets.Add(target);
            }
            // Optional full-GUObjectArray scanners run after direct player/subsystem observation and respect remaining budget.
            if (onlyField == Unreal427RecipeZeroCost.FieldName || (onlyField == null && budget.Bytes < 40L * 1024 * 1024))
            {
                try
                {
                    if (recipeZeroCost.ReadTarget(reflection, budget, owner, vehicle, id, canEdit) is { } recipeTarget)
                        targets.Add(recipeTarget);
                }
                catch (Exception error) when (error is TimeoutException or IOException or InvalidDataException)
                {
                    // Optional recipe batch primitive never blocks player/vehicle bindings.
                }
            }
            if (onlyField == Unreal427EnemyOneHitKill.FieldName || (onlyField == null && budget.Bytes < 40L * 1024 * 1024))
            {
                try
                {
                    if (enemyOneHitKill.ReadTarget(reflection, budget, owner, vehicle, id, canEdit,
                        forceScan: onlyField == Unreal427EnemyOneHitKill.FieldName) is { } enemyTarget)
                        targets.Add(enemyTarget);
                }
                catch (Exception error) when (error is TimeoutException or IOException or InvalidDataException)
                {
                    // Optional enemy combat primitive never blocks player/vehicle bindings.
                }
            }
        }

        Godot4TrialTarget? ReadActionField(string name)
        {
            var field = Fresh(name);
            if (field?.Storage.Field is { RelatedQuantity: not null } resource)
                (actionReadbacks ??= new(StringComparer.Ordinal))[name] = resource;
            else
                actionReadbacks?.Remove(name);
            return field;
        }

        LockReadGap PostWriteGap(Godot4TrialTarget target)
        {
            var field = target.Storage.Field;
            if (field is not { Type: "Bool", RelatedQuantity: not null, StorageBinding: { } binding }
                || !TrainerCatalog.IsGameSwitch(field))
                return LockReadGap.None;
            if (freshVehicleUnavailable) return LockReadGap.Owner;
            if (freshUnreadableRules?.Contains(binding) != true) return LockReadGap.None;
            (unavailableAfterWrite ??= new(StringComparer.Ordinal)).Add(binding);
            return LockReadGap.Field;
        }

        Godot4TrialTarget? Fresh(string name)
        {
            freshVehicleUnavailable = false;
            freshUnreadableRules = null;
            try
            {
                budget.ClearCache();
                var current = ReadCurrent(allowDiscovery: false, onlyField: name);
                freshVehicleUnavailable = current == null;
                if (current is not { } vehicle) return null;
                freshUnreadableRules = vehicle.UnreadableRules;
                return Find(vehicle.Fields, name);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or TimeoutException)
            {
                freshVehicleUnavailable = true;
                return null;
            }
        }
    }

    static Godot4TrialTarget? Find(Godot4TrialTarget[] fields, string name) =>
        fields.FirstOrDefault(target => target.Storage.Field.Name == name && target.Storage.Field.CanTrialWrite);

    static Godot4TrialTarget Target(string identity, Unreal427LocalPlayer owner, Unreal427VehicleOwner vehicle, Unreal427VehicleResource resource,
        bool electric, bool canEdit)
    {
        var amount = resource.Amount;
        var control = resource.Control;
        var member = control?.Field ?? amount.Field;
        string value = control == null ? Format(amount) : control.Bytes[0] == 0 ? "false" : "true";
        string unit = control == null && EngineFieldNames.Normalize(member.Name) is ("fuelliters" or "fuellitres") ? "升" : "";
        string label = control == null ? electric ? "电池电量" : "燃油量" : electric ? "无限电量" : "无限燃油";
        string note = control != null && resource.Capacity is { } total
            ? $"当前{(electric ? "电量" : "燃油")} {Format(amount)} / {Format(total)} · 游戏开关"
            : resource.Capacity is { } capacity ? $"当前车辆实际部件 · 容量 {Format(capacity)}" : "当前车辆实际部件";
        string reason = canEdit ? "" : "单人归属或进程兼容性尚未确认。";
        var field = new EngineAttribute($"vehicle.{resource.Link}.{member.Name}", value, control == null ? amount.Kind.ToString() : "Bool",
            label, note, CanTrialWrite: canEdit, EditUnit: unit, EditScope: control == null ? "直接成员" : "游戏开关",
            Meaning: new(electric ? "M-0051" : "M-0194", "current_state", "current_object",
                control == null ? ["attributes"] : ["rules"], "adapter_contract"),
            EvidenceRank: 10, WriteUnavailableReason: reason, CanLock: canEdit)
        {
            LiveLockTarget = control == null && canEdit,
            RelatedQuantity = control != null && resource.Capacity is { } relatedCapacity
                ? new(amount.Value, relatedCapacity.Value)
                : null
        };
        double maximum = amount.Kind switch
        {
            NumberKind.Int32 => int.MaxValue,
            NumberKind.Float32 => float.MaxValue,
            _ => double.MaxValue
        };
        if (control != null) maximum = 1;
        else if (resource.Capacity is { } bound) maximum = Math.Min(maximum, bound.Value);
        return Bind(identity, owner, vehicle, amount.Store, member.Offset, field, control?.Bytes ?? amount.Bytes,
            resource.Guards, maximum, control == null && amount.Kind == NumberKind.Int32, includePawn: control == null);
    }

    static EngineAttribute Total(Unreal427VehicleResource resource, bool electric)
    {
        var amount = resource.Amount;
        var capacity = resource.Capacity!;
        return new($"vehicle.{resource.Link}.{amount.Field.Name}", Format(amount), amount.Kind.ToString(),
            electric ? "电池电量" : "燃油量", $"当前车辆实际读数 · 容量 {Format(capacity)}",
            EditScope: TrainerCatalog.VehicleResourceTotalScope,
            Meaning: new(electric ? "M-0051" : "M-0194", "current_state", "current_object", ["attributes"], "adapter_contract"),
            EvidenceRank: 10, CanLock: false, WriteUnavailableReason: "已读到整车余量，实际扣减的存储待定位。")
        {
            RelatedQuantity = new(amount.Value, capacity.Value)
        };
    }

    static string Format(Unreal427VehicleScalar value) => value.Kind == NumberKind.Float32
        ? ((float)value.Value).ToString("R", CultureInfo.InvariantCulture)
        : value.Value.ToString("R", CultureInfo.InvariantCulture);

    static IEnumerable<EngineAttribute> ConditionSummaries(Unreal427Reflection reflection, Unreal427Object manager,
        IReadOnlyList<Unreal427Property> fields)
    {
        const string suffix = "currenthealth";
        var names = fields.ToLookup(field => EngineFieldNames.Normalize(field.Name), StringComparer.Ordinal);
        foreach (var amount in fields)
        {
            string key = EngineFieldNames.Normalize(amount.Name);
            if (!key.EndsWith(suffix, StringComparison.Ordinal) || names[key].Skip(1).Any()) continue;
            string scope = key[..^suffix.Length];
            string label = scope.EndsWith("nonstructural", StringComparison.Ordinal) ? "车辆非结构件状况"
                : scope.EndsWith("structural", StringComparison.Ordinal) ? "车辆结构件状况" : "";
            if (label.Length == 0 || names[scope + "maxhealth"].ToArray() is not [var limit]
                || reflection.Scalar(manager, amount, out _) is not { Value: >= 0 } current
                || reflection.Scalar(manager, limit, out _) is not { Value: > 0 } maximum
                || current.Kind != maximum.Kind)
                continue;
            yield return new($"vehicle.manager.{amount.Name}", Numbers.Format(current.Bytes, current.Kind), current.Kind.ToString(),
                Label: label, Note: "当前车辆中同类部件的状况汇总", EvidenceRank: 5,
                WriteUnavailableReason: "已读到部件状况汇总，单件的实际耐久存储待定位。", CanLock: false)
            {
                ShowInQuickPanel = true,
                RelatedQuantity = new(current.Value, maximum.Value)
            };
        }
    }

    static Godot4TrialTarget Bind(string identity, Unreal427LocalPlayer owner, Unreal427VehicleOwner vehicle,
        Unreal427Object store, int offset, EngineAttribute field, byte[] bytes, IReadOnlyList<Godot4MemoryGuard> resourceGuards,
        double maximum, bool integerOnly, bool includePawn)
    {
        // A manager-owned rule follows the verified vehicle and controller through possession changes.
        var storage = new Godot4Storage(store.Address + (uint)offset, bytes, field,
            ContextGuards: [.. owner.Guards, .. (includePawn ? owner.PawnGuards : []), .. vehicle.Guards, .. resourceGuards]);
        var target = new Godot4TrialTarget(identity, FormattableString.Invariant($"ue427:{store.Class:X}:{offset}"),
            storage, 0, maximum, integerOnly);
        return target with { Storage = storage with { Field = field with { StorageBinding = Godot4Trial.StorageBinding(target) } } };
    }

    EngineSnapshot Rejected(EngineRequest request, BoundedReader budget, long ticks, string message, bool complete) =>
        new(request.ProcessId, ticks, message, engineName ?? DefaultEngine, Rule, [], budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, complete,
            WriteResult: request.Write != null ? new(false, false, message + " 没有写入。") : null,
            LockStatus: locks.Status, ReadRetryAvailable: !complete && engine != null);

    public EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long ticks, Exception error)
    {
        locks.Stop("读取中断，锁定已解除。");
        return Rejected(request, budget, ticks, error.Message, complete: false);
    }

    internal static bool TrySyncGasAttributeSibling(
        IMemorySource source,
        IReadOnlyList<Godot4TrialTarget> targets,
        Godot4TrialTarget writtenTarget,
        string newValueText,
        Func<string, Godot4TrialTarget?>? resolveByName = null)
    {
        if (!string.Equals(writtenTarget.Storage.Field.Type, "Float32", StringComparison.Ordinal))
            return false;
        string name = writtenTarget.Storage.Field.Name;
        string? siblingName = name.EndsWith(".CurrentValue", StringComparison.Ordinal)
            ? name[..^".CurrentValue".Length] + ".BaseValue"
            : name.EndsWith(".BaseValue", StringComparison.Ordinal)
                ? name[..^".BaseValue".Length] + ".CurrentValue"
                : null;
        if (siblingName == null)
            return false;
        if (!float.TryParse(newValueText.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float desired) || !float.IsFinite(desired))
            return false;

        var sibling = targets.FirstOrDefault(t => string.Equals(t.Storage.Field.Name, siblingName, StringComparison.Ordinal))
            ?? resolveByName?.Invoke(siblingName);
        if (sibling == null || !string.Equals(sibling.Storage.Field.Type, "Float32", StringComparison.Ordinal))
            return false;

        // Unreal FGameplayAttributeData lays out BaseValue and CurrentValue 4 bytes apart inside the same struct.
        long delta = unchecked((long)sibling.Storage.Address - (long)writtenTarget.Storage.Address);
        if (Math.Abs(delta) != 4)
            return false;
        if (sibling.Storage.ContextGuards is { Count: > 0 } guards)
        {
            byte[] buf = new byte[16];
            foreach (var g in guards)
            {
                if (g.Bytes.Length == 0 || g.Bytes.Length > buf.Length) continue;
                if (!source.Read(g.Address, buf, g.Bytes.Length) || !buf.AsSpan(0, g.Bytes.Length).SequenceEqual(g.Bytes))
                    return false;
            }
        }
        byte[] raw = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(raw, desired);
        return source.Write(sibling.Storage.Address, raw);
    }

    public void Dispose() => locks.Dispose();
}
