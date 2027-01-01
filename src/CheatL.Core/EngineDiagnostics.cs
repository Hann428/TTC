using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CheatL.Core;

public sealed record EngineDiagnosticEvent(long Sequence, DateTimeOffset AtUtc, string Kind,
    string Identity, string Field, string Type, string? Before, string? Target, string? Observed, string Message,
    string Code = "", string NextStep = "", AttributeMeaning? Meaning = null, DiagnosticVerification? Verification = null,
    string OperationId = "")
{
    // Time the desktop received the snapshot, even when AtUtc describes an earlier write.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long ReceivedQpc { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Binding { get; init; }
}

public sealed record EngineDiagnosticContext(DateTimeOffset ReceivedAtUtc, bool Complete, bool WatchOnly,
    int PlayerCount, int FieldCount, long ReadBytes, double ElapsedMs, string Status);

public sealed record EngineDiagnosticResourceRule(string Identity, string Field, string Binding, bool Enabled,
    bool LockActive, bool Waiting, bool Verifying, bool? Target, EngineQuantitySample Quantity);

public sealed record EngineDiagnosticResourceFrame(long ReceivedQpc, bool Complete, bool WatchOnly, bool Rediscover,
    IReadOnlyList<EngineDiagnosticResourceRule> Rules);

public sealed record EngineDiagnosticTrainerRow(string Field, string Title, string Type, string? Binding,
    bool ApplyEnabled, bool LockEnabled);

public sealed record EngineDiagnosticTrainerView(long PresentedQpc, string Identity, bool DefaultView,
    IReadOnlyList<EngineDiagnosticTrainerRow> Rows)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long SampledQpc { get; init; }
}

public sealed record EngineDiagnosticReport(int SchemaVersion, int ProcessId, long StartTicks, string Engine,
    string Rule, long DroppedEvents, string Limitation, IReadOnlyList<EngineDiagnosticEvent> Events,
    string ApplicationVersion = "unknown", string ErrorCatalogVersion = "1", EngineDiagnosticContext? Context = null,
    string SharingNotice = "", string VocabularyVersion = "")
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApplicationBuildId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long QpcFrequency { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<EngineDiagnosticResourceFrame>? ResourceRuleFrames { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long DroppedResourceRuleFrames { get; init; }
    // Zero if any dropped response lacks a clock, so an export cannot certify where that gap occurred.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long DroppedResourceRuleFramesThroughQpc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EngineDiagnosticTrainerView? FirstTrainerView { get; init; }
}

// Passive and engine-neutral: no process access, timers, field-name guesses or identity remapping.
// Values describe observations, never the game's causal writer or a verified gameplay effect.
public sealed class EngineDiagnostics
{
    public const int Capacity = 128;
    public const int ResourceFrameCapacity = 512;
    public const int TrainerViewCapacity = 16;
    const int TrackedCapacity = 32, TextLimit = 256;
    const int PlayerCapacity = 4, FieldCapacity = 512, LockCapacity = 16;
    sealed record FollowUp(string Type, string Target, string? Observed, string Kind, QuantityComparison? Quantity = null,
        string? RuleBinding = null, bool AwaitingRuleResume = false);
    sealed record QuantityComparison(string Binding, EngineQuantitySample Sample, bool SawDecrease = false, bool SawIncrease = false);
    sealed record LockObservation(string Kind, string Target, string Message);
    readonly Queue<EngineDiagnosticEvent> events = new();
    readonly Queue<EngineDiagnosticResourceFrame> resourceFrames = new();
    readonly Dictionary<(string Identity, string Field), FollowUp> tracked = new();
    readonly Dictionary<(string Identity, string Field), LockObservation> locks = new();
    readonly Dictionary<(string Identity,string Field),AttributeMeaning> meanings=new();
    int pid;
    long start, sequence, dropped, droppedResourceFrames, droppedResourceFramesThroughQpc, sampledQpc;
    bool droppedUnclockedResourceFrame;
    string engine = "", rule = "", applicationStatus = "";
    string? incompleteStatus;
    EngineDiagnosticContext? context;
    EngineDiagnosticTrainerView? firstTrainerView;
    public bool HasFirstTrainerView => firstTrainerView != null;
    public IReadOnlyList<EngineDiagnosticEvent> Events => events.ToArray();
    public string Summary => events.LastOrDefault()?.Message ?? "暂无修改记录";

    // The current snapshot still refers to the comparison that observed a change while enabled.
    // The samples alone do not identify a cause or verify gameplay.
    public bool ObservedEnabledRuleQuantityChange(EngineSnapshot snapshot, string identity, EngineAttribute field, bool decreasesOnly = false)
    {
        if (!snapshot.Complete || snapshot.WatchOnly || snapshot.ProcessId != pid || snapshot.StartTicks != start || start <= 0
            || context is not { Complete: true, WatchOnly: false } || field.Value != "true" || ReadQuantity(field) is not { } current)
            return false;
        var key = (identity, field.Name);
        return tracked.TryGetValue(key, out var followUp)
            && followUp is { Target: "true", Observed: "true", Kind: "later_sample_matches", AwaitingRuleResume: false, Quantity: { } quantity }
            && (quantity.SawDecrease || !decreasesOnly && quantity.SawIncrease) && quantity.Binding == current.Binding && quantity.Sample == current.Sample
            && SampledField(snapshot, key) is { Value: "true" } sampled && ReadQuantity(sampled) == current;
    }

    static string Clip(string text) => text.Length <= TextLimit ? text : text[..TextLimit] + "…";
    static bool ValidKey(string identity, string field) => identity.Length <= TextLimit && field.Length <= TextLimit;

    public void Clear()
    {
        events.Clear(); resourceFrames.Clear(); tracked.Clear(); locks.Clear(); meanings.Clear();
        pid = 0; start = sequence = dropped = droppedResourceFrames = 0; engine = rule = applicationStatus = "";
        droppedResourceFramesThroughQpc = sampledQpc = 0;
        droppedUnclockedResourceFrame = false;
        incompleteStatus = null;
        context = null;
        ResetTrainerView();
    }

    public void ResetTrainerView() => firstTrainerView = null;

    public void RecordFirstTrainerView(EngineSnapshot sample, EngineDiagnosticTrainerView view)
    {
        if (firstTrainerView != null || !sample.Complete || sample.WatchOnly || context is not { Complete: true, WatchOnly: false }
            || sample.ProcessId != pid || sample.StartTicks != start || start <= 0 || view.PresentedQpc <= 0
            || sampledQpc > view.PresentedQpc
            || view.Rows.Count is 0 or > TrainerViewCapacity || string.IsNullOrEmpty(view.Identity)
            || view.Rows.Select(row => row.Field).Distinct(StringComparer.Ordinal).Count() != view.Rows.Count)
            return;
        foreach (var row in view.Rows)
        {
            if (!ValidKey(view.Identity, row.Field) || SampledField(sample, (view.Identity, row.Field)) is not { } field
                || field.Type != row.Type || field.StorageBinding != row.Binding)
                return;
        }
        firstTrainerView = view with { Rows = view.Rows.ToArray(), SampledQpc = sampledQpc };
    }

    void Add(DateTimeOffset time, string kind, string identity = "", string field = "", string type = "",
        string? before = null, string? target = null, string? observed = null, string message = "",
        AttributeMeaning? meaning = null, DiagnosticVerification? verification = null, string operationId = "",
        long receivedQpc = 0, string? binding = null)
    {
        if (events.Count == Capacity) { events.Dequeue(); dropped++; }
        events.Enqueue(new(++sequence, time, kind, Clip(identity), Clip(field), Clip(type),
            before == null ? null : Clip(before), target == null ? null : Clip(target),
            observed == null ? null : Clip(observed), Clip(message),
            Meaning:meaning!=null?FeatureVocabulary.Normalize(meaning):meanings.GetValueOrDefault((identity,field)),
            Verification:verification??DiagnosticEvidence.Event(kind),
            OperationId:Guid.TryParseExact(operationId,"N",out _)?operationId:"")
            { ReceivedQpc = Math.Max(0, receivedQpc), Binding = binding });
    }

    public void Notice(string message, DateTimeOffset time)
        => Add(time, "session_notice", message: message);

    public void Capture(EngineRequest request, EngineSnapshot snapshot, DateTimeOffset receivedAt)
        => Capture(request, snapshot, receivedAt, 0);

    public void Capture(EngineRequest request, EngineSnapshot snapshot, DateTimeOffset receivedAt, long receivedQpc)
    {
        if (snapshot.ProcessId != request.ProcessId) throw new ArgumentException("诊断结果进程不匹配");
        // Unknown identity on an error does not destroy the last known session's evidence.
        if (pid != snapshot.ProcessId || (snapshot.StartTicks != 0 && start != snapshot.StartTicks))
        { Clear(); pid = snapshot.ProcessId; start = snapshot.StartTicks; }
        if (request.Rediscover)
        {
            tracked.Clear(); locks.Clear(); meanings.Clear(); applicationStatus = "";
            incompleteStatus = null;
            Add(receivedAt, "rediscover", message: "重新识别：清除旧对象的后续比较关系", receivedQpc: receivedQpc);
        }
        // Only descriptive, bounded metadata is retained. It grants no write or
        // lock capability and is never remapped to a new owner with the same name.
        foreach(var player in snapshot.Players.Take(PlayerCapacity))foreach(var field in player.Fields.Take(FieldCapacity))
        {
            if(!ValidKey(player.Identity,field.Name)||(field.Meaning==null&&field.EditScope.Length==0))continue;
            var key=(player.Identity,field.Name);
            if(!meanings.ContainsKey(key)&&meanings.Count>=256)meanings.Remove(meanings.Keys.First());
            meanings[key]=FeatureVocabulary.Describe(field);
        }
        if(snapshot.Inventory is {Complete:true} held)foreach(var item in held.Items.Take(256))
        {
            string field="inventory."+item.ResourceId;
            if(!ValidKey(held.Identity,field))continue;
            var key=(held.Identity,field);
            if(!meanings.ContainsKey(key)&&meanings.Count>=256)meanings.Remove(meanings.Keys.First());
            meanings[key]=FeatureVocabulary.Normalize(item.Meaning??FeatureVocabulary.OwnedQuantity);
        }
        engine = Clip(snapshot.Engine); rule = Clip(snapshot.Rule);
        context = new(receivedAt, snapshot.Complete, snapshot.WatchOnly, snapshot.Players.Count,
            snapshot.Players.Sum(p => p.Fields.Count), snapshot.ReadBytes, snapshot.ElapsedMs, Clip(snapshot.Status));
        sampledQpc = Math.Max(0, receivedQpc);
        if(request.ChangeItemQuantity is {} itemAction)
        {
            var itemResult=ItemQuantityPolicy.MatchingResult(itemAction,snapshot.ItemResult);
            var verification=DiagnosticEvidence.Item(itemResult);
            string resource=snapshot.Inventory?.Items.FirstOrDefault(i=>i.Key==itemAction.ItemKey)?.ResourceId??(itemAction.ResourceId.Length>0?itemAction.ResourceId:"unknown");
            string kind=itemResult==null?"item_result_missing":verification.Execution=="not_started"?"item_rejected":verification.Storage=="matched"?"item_count_verified":"item_unconfirmed";
            var meaning=snapshot.Inventory?.Items.FirstOrDefault(i=>i.Key==itemAction.ItemKey)?.Meaning
                ??meanings.GetValueOrDefault((EngineIdentity.Player(itemAction.Identity),"inventory."+resource))??FeatureVocabulary.OwnedQuantity;
            Add(receivedAt,kind,EngineIdentity.Player(itemAction.Identity),"inventory."+resource,"ItemCount",
                itemAction.ExpectedQuantity.ToString(),itemAction.TargetQuantity.ToString(),itemResult?.ObservedQuantity?.ToString(),
                (itemAction.ExpectedGroupQuantity is {} groupBefore?$"同款合计目标 {groupBefore}→{groupBefore+(long)itemAction.TargetQuantity-itemAction.ExpectedQuantity}；资源数量单独核对。 ":"")
                +(itemResult?.Message??"本次请求缺少匹配的道具结果，不自动重试。")+$" 已确认数量变化{itemResult?.ConfirmedDelta??0:+0;-0;0}件；数量核对不代表游戏效果已验证。",
                meaning,verification,itemAction.RequestId);
        }
        var currentLocks = (snapshot.LockStatus?.Entries ?? []).Take(LockCapacity).ToArray();
        CaptureResourceFrame(request, snapshot, currentLocks, receivedQpc);
        var writeResults = new HashSet<(string, string)>();
        var observations = snapshot.WriteObservations;
        // Compatibility with an older adapter: preserve the result, never invent a readback value.
        if ((observations == null || observations.Count == 0) && request.Write is { } trial)
        {
            if (snapshot.WriteResult is { } trialResult)
                observations = [new(receivedAt, trial.Identity, trial.Field, trial.Type, trial.ExpectedValue, trial.NewValue, trialResult)];
            else
            {
                tracked.Remove((trial.Identity, trial.Field));
                Add(receivedAt, "write_result_missing", trial.Identity, trial.Field, trial.Type, trial.ExpectedValue, trial.NewValue,
                    message: "应用响应缺少结果，是否写入未知");
            }
        }
        foreach (var observation in (observations ?? []).Take(16))
        {
            var key = (observation.Identity, observation.Field);
            var result = observation.Result;
            bool skippedPulse = request.Lock?.Action == "pulse" && result is { Attempted: false, ReadBackMatches: false, TransientConflict: true }
                && currentLocks.Any(entry => entry.Active && entry.Identity == key.Identity && entry.Field == key.Field
                    && entry.Value == observation.Target);
            string kind = skippedPulse ? "lock_pulse_skipped" : result switch
            {
                { Attempted: false, ReadBackMatches: true } => "write_not_needed",
                { Attempted: false } => "write_rejected",
                { ReadBackMatches: true } => "readback_matches",
                _ => "write_unconfirmed"
            };
            Add(observation.AtUtc, kind, key.Identity, key.Field, observation.Type, observation.Before, observation.Target,
                result.ObservedValue, result.Message,verification:DiagnosticEvidence.Write(result), receivedQpc: receivedQpc,
                binding: ExplicitRuleBinding(request, snapshot, observation));
            writeResults.Add(key);
            // A skipped pulse retains the armed target and leaves its earlier readback evidence valid.
            if (skippedPulse) continue;
            // An armed rule can enter a read gap after a write with only raw readback.
            // Keep its old binding, but require a fresh baseline after ownership returns.
            if (request.Lock?.Action == "pulse"
                && result is { Attempted: true, ReadBackMatches: false, ObservedValue: "true" or "false" } && result.ObservedValue == observation.Target
                && tracked.TryGetValue(key, out var previousRule) && previousRule.RuleBinding != null && previousRule.Target == observation.Target
                && (snapshot.Complete ? SampledField(snapshot, key) == null : snapshot.LockRecoveryAvailable)
                && currentLocks.Any(entry => entry.Active && entry.Waiting && entry.RecoverOnReadFailure
                    && (entry.Identity, entry.Field) == key && entry.Value == observation.Target
                    && entry.StorageBinding == previousRule.RuleBinding))
            {
                tracked[key] = previousRule with
                {
                    Observed = null, Kind = "field_unavailable", Quantity = null, AwaitingRuleResume = true
                };
                continue;
            }
            // Never keep comparing against a superseded or rejected trial target.
            tracked.Remove(key);
            // The adapter's matching readback is canonical (e.g. +0091 -> 91).
            string comparisonTarget = result.ObservedValue ?? observation.Target;
            if (result.ReadBackMatches && ValidKey(key.Identity, key.Field)
                && comparisonTarget.Length <= TextLimit && observation.Type.Length <= TextLimit)
            {
                var sampled = snapshot.Complete && !snapshot.WatchOnly ? SampledField(snapshot, key) : null;
                string? ruleBinding = RuleBinding(sampled);
                if (sampled != null && TrainerCatalog.IsGameSwitch(sampled)
                    && (ruleBinding == null || request.Write is { StorageBinding: { } requested } edit
                        && edit.Identity == key.Identity && edit.Field == key.Field && requested != ruleBinding))
                    continue;
                if (tracked.Count == TrackedCapacity) tracked.Remove(tracked.Keys.First());
                var quantity = observation.RelatedQuantityReadBack is { } after
                    && sampled is { } field && field.Value == comparisonTarget
                    ? ReadQuantity(field with { RelatedQuantity = after })
                    : null;
                var followUp = new FollowUp(Clip(observation.Type), comparisonTarget,
                    result.ObservedValue == null ? null : Clip(result.ObservedValue), kind, quantity, ruleBinding);
                if (result is { Attempted: true, ObservedValue: not null } && observation.ObservedSubsequentValue is { Length: <= TextLimit } later
                    && later != comparisonTarget
                    && sampled is { } latest && latest.Type == observation.Type && latest.Value == later)
                {
                    Add(receivedAt, "later_sample_changed", key.Identity, key.Field, observation.Type,
                        comparisonTarget, comparisonTarget, later, "即时写入已回读。随后复核时数值已变化，原因未知。");
                    followUp = followUp with { Observed = later, Kind = "later_sample_changed", Quantity = null };
                }
                tracked[key] = followUp;
            }
        }
        // Adapter lifecycle evidence is independent of full attribute snapshots. Preserve
        // it during fast timer watches too; do not infer a writer, owner or fresh value.
        string nextApplicationStatus=Clip(snapshot.ApplicationStatus);
        if(nextApplicationStatus!=applicationStatus)
        {
            applicationStatus=nextApplicationStatus;
            if(applicationStatus.Length>0)Add(receivedAt,"application_status",message:applicationStatus);
        }
        // A watch-only response intentionally omits player attributes; absence
        // here is not evidence that previously observed fields disappeared.
        if (snapshot.WatchOnly) return;
        foreach (var key in tracked.Keys.ToArray())
        {
            if (writeResults.Contains(key)) continue; // Observe the target again on a separate response.
            var previous = tracked[key];
            var field = SampledField(snapshot, key);
            if (previous.AwaitingRuleResume)
            {
                var retained = currentLocks.FirstOrDefault(entry => (entry.Identity, entry.Field) == key);
                if (retained?.Active != true || retained.Value != previous.Target)
                {
                    tracked.Remove(key);
                    continue;
                }
                if (retained.Waiting || retained.Verifying) field = null;
            }
            if (previous.RuleBinding is { } pinned)
            {
                if (!snapshot.Complete) field = null;
                if (field?.Type == previous.Type)
                {
                    string? current = RuleBinding(field);
                    if (current == null) field = null;
                    else if (current != pinned)
                    {
                        Add(receivedAt, "field_binding_changed", key.Identity, key.Field, previous.Type,
                            previous.Observed, previous.Target, message: "开关存储已变化，结束对原操作的后续比较。", receivedQpc: receivedQpc);
                        tracked.Remove(key);
                        continue;
                    }
                }
            }
            else if (field != null && TrainerCatalog.IsGameSwitch(field))
            {
                // An older or incomplete write response did not establish this rule's storage.
                tracked.Remove(key);
                continue;
            }
            string? observed = field == null ? null : Clip(field.Value);
            string kind = field == null ? "field_unavailable" : field.Type != previous.Type ? "type_changed"
                : field.Value == previous.Target ? "later_sample_matches" : "later_sample_changed";
            if (kind != previous.Kind || observed != previous.Observed)
                Add(receivedAt, kind, key.Identity, key.Field, previous.Type, previous.Observed, previous.Target, observed,
                    kind switch {
                        "field_unavailable" => "原对象或字段未唯一确认；不把同名新对象当成原对象",
                        "type_changed" => "字段类型变化，结束此目标的后续比较",
                        "later_sample_matches" => "后续采样仍与目标一致；未证明游戏效果或采样间持续一致",
                        _ => "后续采样与目标不同；原因未知，可能是游戏变化或覆盖"
                    }, receivedQpc: receivedQpc);
            if (kind == "type_changed") tracked.Remove(key);
            else
            {
                var quantity = snapshot.Complete && kind == "later_sample_matches" && previous.Type == "Bool"
                    ? ObserveQuantity(receivedAt, key, field, previous.Quantity, receivedQpc)
                    : null;
                tracked[key] = previous with { Observed = observed, Kind = kind, Quantity = quantity,
                    AwaitingRuleResume = previous.AwaitingRuleResume && kind != "later_sample_matches" };
            }
        }
        foreach (var entry in currentLocks)
        {
            var key = (entry.Identity, entry.Field);
            if (!ValidKey(key.Identity, key.Field)) continue;
            string kind = entry.Active ? entry.Verifying ? "lock_verifying" : entry.Waiting ? "lock_waiting" : "lock_enabled"
                : entry.Prepared ? "lock_prepared" : "lock_stopped";
            var current = new LockObservation(kind, Clip(entry.Value), Clip(entry.Message));
            locks.TryGetValue(key, out var previous);
            if (current != previous)
            {
                bool resumed = snapshot.Complete && kind == "lock_enabled" && previous?.Kind is "lock_waiting" or "lock_verifying";
                string message = resumed ? "已续接锁定核对，实际作用待验证。" + entry.Message
                    : kind == "lock_enabled" ? "锁定已启用（不等于持续生效）；" + entry.Message : entry.Message;
                Add(receivedAt, resumed ? "lock_resumed" : kind, key.Identity, key.Field, target: entry.Value,
                    message: message, receivedQpc: receivedQpc);
            }
            locks[key] = current;
        }
        foreach (var key in locks.Keys.Where(k => !currentLocks.Any(e => e.Identity == k.Identity && e.Field == k.Field)).ToArray())
        {
            string message = snapshot.LockStatus is { Active: false, Message.Length: > 0 } status
                ? status.Message : "当前响应不再包含此锁定条目";
            string kind = locks[key].Kind == "lock_prepared" ? "lock_preparation_removed" : "lock_absent";
            if (kind == "lock_preparation_removed") message = "待启用目标已清除。" + message;
            Add(receivedAt, kind, key.Identity, key.Field, message: message, receivedQpc: receivedQpc);
            locks.Remove(key);
        }
        // The current context still records the newest response and its time.
        // Repeated copies of one wait must not evict the operation that caused it.
        string? nextIncomplete = snapshot.Complete ? null : context.Status;
        if (nextIncomplete != null && nextIncomplete != incompleteStatus)
            Add(receivedAt, "snapshot_incomplete", message: nextIncomplete, receivedQpc: receivedQpc);
        incompleteStatus = nextIncomplete;
    }

    void CaptureResourceFrame(EngineRequest request, EngineSnapshot snapshot,
        IReadOnlyList<EngineLockEntry> currentLocks, long receivedQpc)
    {
        if (receivedQpc <= 0)
        {
            if (resourceFrames.Count != 0)
            {
                droppedResourceFrames++;
                droppedUnclockedResourceFrame = true;
            }
            return;
        }

        List<EngineDiagnosticResourceRule>? rules = null;
        bool complete = snapshot.Complete && !snapshot.WatchOnly && snapshot.StartTicks > 0
            && snapshot.Players.Count <= PlayerCapacity && snapshot.LockStatus is { } lockStatus
            && !(lockStatus.Entries?.Count > LockCapacity) && lockStatus.Active == currentLocks.Any(entry => entry.Active);
        if (!snapshot.WatchOnly && snapshot.StartTicks > 0)
        {
            var players = snapshot.Players.Take(PlayerCapacity);
            foreach (var player in players)
            {
                if (player.Fields.Count > FieldCapacity) complete = false;
                var fields = player.Fields.Take(FieldCapacity);
                foreach (var field in fields.Where(field => field.RelatedQuantity != null && TrainerCatalog.IsGameSwitch(field)))
                {
                    var quantity = ReadQuantity(field);
                    if ((rules?.Count ?? 0) >= LockCapacity || quantity == null || string.IsNullOrWhiteSpace(quantity.Binding)
                        || !ValidKey(player.Identity, field.Name) || player.Identity.Length == 0 || field.Name.Length == 0
                        || players.Count(other => other.Identity == player.Identity) != 1
                        || fields.Count(other => other.Name == field.Name) != 1)
                    {
                        complete = false;
                        continue;
                    }
                    var matching = currentLocks.Where(entry => entry.Identity == player.Identity && entry.Field == field.Name).Take(2).ToArray();
                    var entry = matching.FirstOrDefault();
                    bool? target = entry?.Value switch { "true" => true, "false" => false, _ => null };
                    if (matching.Length > 1 || (entry != null && target == null)
                        || (entry?.Active == true && !string.Equals(entry.StorageBinding, quantity.Binding, StringComparison.Ordinal)))
                    {
                        complete = false;
                        continue;
                    }
                    (rules ??= []).Add(new(player.Identity, field.Name, quantity.Binding, field.Value == "true",
                        entry?.Active == true, entry?.Waiting == true, entry?.Verifying == true, target, quantity.Sample));
                }
            }
        }
        if (rules == null && resourceFrames.Count == 0) return;
        if (resourceFrames.Count == ResourceFrameCapacity)
        {
            droppedResourceFramesThroughQpc = Math.Max(droppedResourceFramesThroughQpc, resourceFrames.Dequeue().ReceivedQpc);
            droppedResourceFrames++;
        }
        resourceFrames.Enqueue(new(receivedQpc, complete && rules != null, snapshot.WatchOnly, request.Rediscover, rules?.ToArray() ?? []));
    }

    static EngineAttribute? SampledField(EngineSnapshot snapshot, (string Identity, string Field) key)
    {
        var owners = snapshot.Players.Where(player => player.Identity == key.Identity).Take(2).ToArray();
        if (owners is not [var owner]) return null;
        var fields = owner.Fields.Where(entry => entry.Name == key.Field).Take(2).ToArray();
        return fields is [var field] ? field : null;
    }

    static string? RuleBinding(EngineAttribute? field)
        => field is { StorageBinding: { Length: > 0 and <= TextLimit } binding }
            && TrainerCatalog.IsGameSwitch(field) ? binding : null;

    static string? ExplicitRuleBinding(EngineRequest request, EngineSnapshot snapshot, EngineWriteObservation observation)
    {
        if (request is not { Rediscover: false, Lock: null,
                Write: { UserInitiated: true, Type: "Bool", NewValue: "true" or "false", StorageBinding: { } requested } edit }
            || !snapshot.Complete || snapshot.WatchOnly || snapshot.StartTicks <= 0 || edit.StartTicks != snapshot.StartTicks
            || observation.Result is not { Attempted: true, ReadBackMatches: true }
            || (observation.Identity, observation.Field, observation.Type, observation.Before, observation.Target)
                != (edit.Identity, edit.Field, edit.Type, edit.ExpectedValue, edit.NewValue)
            || observation.Result.ObservedValue != edit.NewValue)
            return null;
        var field = SampledField(snapshot, (edit.Identity, edit.Field));
        return field is { RelatedQuantity: not null, Type: "Bool" } && RuleBinding(field) == requested ? requested : null;
    }

    static QuantityComparison? ReadQuantity(EngineAttribute? field)
    {
        if (field is not { Value: "true" or "false", RelatedQuantity: { } sample } || RuleBinding(field) is not { } binding
            || !double.IsFinite(sample.Amount) || sample.Amount < 0
            || !double.IsFinite(sample.Capacity) || sample.Capacity <= 0)
            return null;
        return new(binding, sample);
    }

    QuantityComparison? ObserveQuantity(DateTimeOffset time, (string Identity, string Field) key,
        EngineAttribute? field, QuantityComparison? prior, long receivedQpc)
    {
        var current = ReadQuantity(field);
        if (current == null || prior == null || prior.Binding != current.Binding
            || prior.Sample.Capacity != current.Sample.Capacity)
            return current;

        bool decreased = current.Sample.Amount < prior.Sample.Amount;
        bool increased = current.Sample.Amount > prior.Sample.Amount;
        if ((decreased && !prior.SawDecrease) || (increased && !prior.SawIncrease))
        {
            string state = field?.Value == "true" ? "开启" : "关闭";
            string direction = decreased ? "下降" : "上升";
            Add(time, "related_quantity_changed", key.Identity, key.Field, "Quantity",
                before: prior.Sample.Amount.ToString("R", CultureInfo.InvariantCulture),
                observed: current.Sample.Amount.ToString("R", CultureInfo.InvariantCulture),
                message: $"两次采样的开关均为{state}，关联余量{direction}。", receivedQpc: receivedQpc, binding: current.Binding);
        }
        return current with { SawDecrease = prior.SawDecrease || decreased, SawIncrease = prior.SawIncrease || increased };
    }

    // Export a shareable, bounded view. Keep the live journal unchanged for local comparisons;
    // never dump a process, all player fields, exception stacks or filesystem/environment data.
    public EngineDiagnosticReport Export(string applicationVersion = "unknown") => Export(applicationVersion, null);

    public EngineDiagnosticReport Export(string applicationVersion, string? applicationBuildId)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        string Owner(string identity)
        {
            if (identity.Length == 0) return "";
            if (!owners.TryGetValue(identity, out var alias)) owners[identity] = alias = "owner-" + (owners.Count + 1).ToString("D3");
            return alias;
        }
        var bindings = new Dictionary<(string Identity, string Field, string Binding), string>();
        string Binding(string identity, string field, string binding)
        {
            var key = (identity, field, binding);
            if (!bindings.TryGetValue(key, out var alias)) bindings[key] = alias = "binding-" + (bindings.Count + 1).ToString("D3");
            return alias;
        }
        var exported = Events.Select(e =>
        {
            var advice = Advice(e.Kind);
            return e with { Identity = Owner(e.Identity), Field = Safe(e.Field), Type = Safe(e.Type),
                Before = e.Before == null ? null : Safe(e.Before), Target = e.Target == null ? null : Safe(e.Target),
                Observed = e.Observed == null ? null : Safe(e.Observed), Message = Safe(e.Message),
                Binding = e.Binding == null ? null : Binding(e.Identity, e.Field, e.Binding),
                Code = advice.Code, NextStep = advice.NextStep,
                Meaning=e.Meaning==null?null:FeatureVocabulary.Normalize(e.Meaning) };
        }).ToArray();
        var frames = resourceFrames.Select(frame =>
        {
            var rules = frame.Rules.Select(rule => rule with
            {
                Identity = Owner(rule.Identity), Field = Safe(rule.Field), Binding = Binding(rule.Identity, rule.Field, rule.Binding)
            }).ToArray();
            bool uniqueFields = rules.Select(rule => (rule.Identity, rule.Field)).Distinct().Count() == rules.Length;
            return frame with { Complete = frame.Complete && uniqueFields, Rules = uniqueFields ? rules : [] };
        }).ToArray();
        var trainerView = firstTrainerView is { } view ? view with
        {
            Identity = Owner(view.Identity),
            Rows = view.Rows.Select(row => row with
            {
                Field = Safe(row.Field), Title = Safe(row.Title), Type = Safe(row.Type),
                Binding = row.Binding == null ? null : Binding(view.Identity, row.Field, row.Binding)
            }).ToArray()
        } : null;
        if (trainerView != null && trainerView.Rows.Select(row => row.Field).Distinct(StringComparer.Ordinal).Count() != trainerView.Rows.Count)
            trainerView = null;
        return new(3, pid, start, Safe(engine), Safe(rule), dropped,
            "只含工具写入结果及离散采样；不能证明游戏效果、覆盖来源或采样间未发生变化。UTC 时间为写入结果时间或响应接收时间。单调钟标记为桌面接收快照或读取界面布局的时刻。错误码描述观察状态，不是自动根因诊断。",
            exported, Safe(applicationVersion), "3", context == null ? null : context with { Status = Safe(context.Status) },
            "已替换对象标识并清洗常见路径、地址及凭据格式。可包含具名资源规则、有限的余量快照和已布局的首屏属性名称。未包含全量字段或原始内存。请发送前预览并补充游戏画面值和操作顺序。此文件不会自动上传。",FeatureVocabulary.Version)
        {
            ApplicationBuildId = applicationBuildId is { Length: 40 or 64 } && applicationBuildId.All(Uri.IsHexDigit)
                ? applicationBuildId.ToLowerInvariant() : null,
            QpcFrequency = frames.Length > 0 || trainerView != null || exported.Any(entry => entry.ReceivedQpc > 0) ? Stopwatch.Frequency : 0,
            ResourceRuleFrames = frames.Length > 0 ? frames : null,
            DroppedResourceRuleFrames = droppedResourceFrames,
            DroppedResourceRuleFramesThroughQpc = droppedUnclockedResourceFrame ? 0 : droppedResourceFramesThroughQpc,
            FirstTrainerView = trainerView
        };
    }

    static (string Code, string NextStep) Advice(string kind) => kind switch
    {
        "write_rejected" => ("CLD-001", "本次未写入；检查同一会话最新字段及拒绝说明，对象稳定后由用户重新应用。"),
        "write_unconfirmed" => ("CLD-002", "写入效果未确认，可能部分完成；先核对游戏及当前实读，不要盲目连续重试。"),
        "write_result_missing" => ("CLD-003", "是否写入未知；保留现场并读取当前值，向开发者提供此文件。"),
        "later_sample_changed" => ("CLD-004", "只证明后续采样变化；补充受伤、治疗、道具和换场景过程，不能据此认定被覆盖。"),
        "field_unavailable" => ("CLD-005", "原对象未唯一确认；检查是否处于商店或切场景，等待重新识别，不沿用旧地址。"),
        "type_changed" => ("CLD-006", "字段类型改变；重新识别并核对版本，不复用原输入或锁定。"),
        "lock_stopped" => ("CLD-007", "查看停止说明并保留现场；确认新对象和数值后，由用户重新启用锁定。"),
        "lock_waiting" or "lock_verifying" => ("CLD-008", "等待归属及对象核验；长时间未恢复时导出记录，不强行向旧对象写入。"),
        "snapshot_incomplete" => ("CLD-009", "读取不完整；核对游戏仍运行及所选进程，记录当时场景后重新识别。"),
        "application_status" => ("CLD-010", "这是适配器生命周期证据；结合此前应用和游戏画面核对，提示本身不证明具体函数来源。"),
        "readback_matches" => ("CLD-011", "即时存储回读一致；恢复游戏核对实际效果，必要时记录后续变化。"),
        "item_rejected" => ("CLD-012", "本次未执行道具动作；核对数量、场景及拒绝原因后由用户决定是否应用。"),
        "item_result_missing" or "item_unconfirmed" => ("CLD-013", "道具结果未知或只确认部分；先核对实际背包和效果，不自动重试、补足或恢复。"),
        "item_count_verified" => ("CLD-014", "只确认数量回读；另行核对道具效果与下一场景，不能据此认定永久生效。"),
        "lock_pulse_skipped" => ("CLD-015", "本次未写入。锁定保留目标，等待下一次自动复核。"),
        "write_not_needed" => ("CLD-016", "当前存储已与目标一致。无需写入，后续变化以独立采样为准。"),
        "related_quantity_changed" => ("CLD-017", "补充当时的消耗或补给操作。此回执比较两次余量采样，变化来源待核对。"),
        "field_binding_changed" => ("CLD-018", "原开关与当前存储不同。核对当前对象和资源，再开始新的应用与效果验收。"),
        "lock_prepared" => ("CLD-019", "已取得待启用目标，锁定启用和实际作用另行核对。"),
        "lock_resumed" => ("CLD-020", "锁定已退出等待或复核状态，实际作用仍需游戏内核对。"),
        _ => ("CLD-000", "结合相邻事件查看；此记录未自动判定根因。")
    };

    static string Safe(string text)
    {
        try
        {
            const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            var timeout = TimeSpan.FromMilliseconds(50);
            text = Regex.Replace(text, @"(?:[a-z]:[\\/]|\\\\|/(?:Users|home|tmp)/)[^\r\n;；""<>|]*", "[路径已隐藏]", flags, timeout);
            text = Regex.Replace(text, @"\b0x[0-9a-f]+\b", "[地址已隐藏]", flags, timeout);
            text = Regex.Replace(text, @"\b(?:Bearer\s+[^\s,;；]+|sk-[a-z0-9_-]{8,}|(?:password|passwd|token|secret|api[_-]?key)[""']?\s*[:=]\s*[""']?[^\s,;；]+)", "[凭据已隐藏]", flags, timeout);
            return Clip(text);
        }
        catch (RegexMatchTimeoutException) { return "[文本清洗超时，内容已隐藏]"; }
    }
}
