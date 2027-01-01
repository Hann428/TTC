// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;
using System.Globalization;
using static CheatL.GodotProbe.AdaptationHints;

namespace CheatL.GodotProbe;

internal sealed partial class Godot3AdapterSession : IProbeAdapter, IProbeObservationBatch
{
    const int MaximumObjects = 512;
    const int InstancesPerScript = 4;
    const int VisibleObjectLimit = 96;
    const int InventoryCandidateLimit = 8;
    const int MaximumContainerFieldsPerObject = 128;
    const int MaximumSmallArrayLength = 4;
    static readonly string[] NoiseDictionaryTerms =
    [
        "dummy", "cache", "saved", "snapshot", "backup", "history", "mapping", "tracked", "debug", "log"
    ];
    static readonly string[] NoiseArrayTerms =
    [
        "sound", "audio", "cache", "args", "node", "path", "item", "weapon", "appearance", "spawn", "dlc", "killed", "challenge", "upgrade", "banned", "effect", "mutat", "dirty", "step", "egg", "charmed", "focus", "press"
    ];
    static readonly string[] RootGameplayTerms =
    [
        "invulnerable", "godmode", "instantwave", "currentwave", "nbofwave", "maxwave", "totalwave",
        "currentdifficulty", "difficulty", "bonusgold", "totalbonusgold", "retries", "endless",
        "banmode", "livingenem", "reroll", "accessibility", "gamespeed", "timescale"
    ];
    static readonly HashSet<string> UtilityScriptTerms = new(StringComparer.OrdinalIgnoreCase)
    {
        "camera", "cam", "audio", "sound", "sfx", "music", "bgm", "ui", "hud", "menu", "panel", "button",
        "label", "dialog", "dialogue", "tooltip", "input", "controls", "debug", "log", "logger", "console",
        "anim", "animation", "animator", "sprite", "mesh", "shader", "effect", "vfx", "particle", "particles",
        "light", "shadow", "trail", "cursor", "indicator", "preview", "icon", "portrait", "minimap",
        "spawn", "spawner", "factory", "pool", "helper", "util", "utility", "utils", "test", "mock"
    };
    static bool IsUtilityScript(string path) => path.Split('/', '_', '-', '.', ':')
        .Any(part => part.Length > 0 && UtilityScriptTerms.Contains(part));
    sealed record Candidate(ScriptRecord Object, string Path, LiveClues Clues)
    {
        public bool IsUtility => IsUtilityScript(Path);
        public bool HasNumericField => Object.Fields.Any(f => f.Type is 2 or 3 && f.Value != "—");
        public bool HasStatEvidence => Clues != LiveClues.None || ReadStatLinks(Object).Length > 0;
        public bool Actor => !IsUtility && (HasActorName(Path) || Stem(Path).StartsWith("player_", StringComparison.OrdinalIgnoreCase))
            && (HasStatEvidence || HasNumericField);
        public bool Other => Path.Split('/', '_', '.').Any(word => word is "enemy" or "enemies" or "npc" or "monster" or "monsters");
        public int Score => LiveScore(Clues)
            + (Actor ? (HasStatEvidence ? 12 : 2) : 0)
            + (Object.Fields.Any(IsPlayerReference) ? 6 : 0)
            - (Other ? 12 : 0);
        public bool HasInventoryQuantity => Object.Fields.Any(IsInventoryId) && Object.Fields.Any(IsInventoryCount);
    }
    sealed record Reference(ScriptRecord Owner, Member Member, ulong Target);
    sealed record OwnedObject(Candidate Candidate, Reference Reference);
    sealed record FieldSource(ScriptRecord Owner, Member Member, IReadOnlyList<Reference> References, string? ContainerPath = null);
    sealed record Displayed(FieldSource Source, Godot4TrialTarget Target);
    readonly Dictionary<ulong, Candidate> objects = [];
    readonly Dictionary<string, Displayed> displayed = new(StringComparer.Ordinal);
    readonly Dictionary<(string Identity, string Field), FieldSource> lockSources = [];
    readonly Godot4LockSession locks;
    int? calibratedArrayMembersOffset;
    readonly Godot4FieldEvidence fieldEvidence = new();
    readonly WriteSnapbackTracker snapback = new();
    readonly List<EngineWriteObservation> observations = [];
    Godot3HashIndex? hashIndex;
    EngineWriteResult? writeResult;
    ObjectTable? table;
    string version = "";
    int cursor, sweeps;
    int graphSweeps = -1;
    OwnedObject? currentActor, currentWallet;
    FollowSource? overviewHealth;
    long ticks;
    string Overview => $"{ticks}:godot3:overview";

    public Godot3AdapterSession() : this(null) { }
    internal Godot3AdapterSession(Func<long>? clock) => locks = new(clock, Observe);

    public bool SupportsObservationBatch => table != null && objects.Count > 0;

    public EngineObservationBatchResult ReadObservationBatch(IMemorySource source, BoundedReader budget, EngineObservationBatchRequest request)
    {
        var started = DateTimeOffset.UtcNow;
        var main = source.Modules.FirstOrDefault() ?? throw new InvalidDataException("无法读取进程主模块。");
        var reader = new GodotReader(budget, main.Address)
        {
            CalibratedArrayMembersOffset = calibratedArrayMembersOffset
        };
        try
        {
            reader.Headers();
        var samples = new List<EngineObservationBatchSample>(request.ObjectIds.Count);
        foreach (var id in request.ObjectIds)
        {
            var candidate = objects.GetValueOrDefault(id);
            string path = candidate?.Path is { Length: > 0 } knownPath ? knownPath : "GDScript";
            if (candidate == null || reader.MemberMap(candidate.Object.Script) is not { } mapping
                || mapping.Count != candidate.Object.Fields.Count
                || candidate.Object.Fields.Any(member => mapping.GetValueOrDefault(member.Index) != member.Name)
                || reader.Refresh(candidate.Object) is not { } fresh)
            {
                samples.Add(new(id, path, [], ReadSucceeded: false));
                continue;
            }
            var numeric = fresh.Fields.Where(member => member.Type is 2 or 3 && member.Value != "—").ToArray();
            if (numeric.Length > EngineObservationBatchRequest.MaximumFieldsPerObject)
            {
                samples.Add(new(id, path, [], ReadSucceeded: false));
                continue;
            }
            var fields = numeric.Select(member => new EngineObservationBatchField(member.Name, GodotReader.TypeName(member.Type),
                EngineObservationBinding.Create(FormattableString.Invariant(
                    $"godot3:{ticks}:{id}:{fresh.Table}:{fresh.Object}:{fresh.Instance}:{fresh.Script}:{member.Index}:{member.Address}:{member.Type}")),
                member.Value)).ToArray();
            bool coverageLimited = fresh.Fields.Any(member => member.Type is 18 or 19)
                || numeric.Length != fresh.Fields.Count(member => member.Type is 2 or 3);
            samples.Add(new(id, path, fields, NumericCoverageLimited: coverageLimited));
        }
        return new(request.Id, started, DateTimeOffset.UtcNow, samples);
        }
        finally
        {
            if (reader.CalibratedArrayMembersOffset is { } off)
                calibratedArrayMembersOffset = off;
        }
    }

    public EngineSnapshot Handle(IMemorySource source, BoundedReader budget, EngineRequest request)
    {
        observations.Clear();
        writeResult = null;
        if (request.Rediscover) ResetState(disposeLocks: false);
        if (request.ChangeItemQuantity != null || request.WavePreset != null || request.WatchOnly)
            throw new InvalidDataException("当前结构读取器支持属性应用和锁定；此请求需要另外的操作定位。");
        if (request.Write != null && request.Lock != null)
            throw new InvalidDataException("单次请求只能执行一种修改操作。");
        if (table == null && (request.Write != null || request.Lock?.Action is "enable" or "pulse"))
            throw new InvalidDataException("应用及锁定需要现有已展示会话；没有写入。");

        // Removal (and rejection of unknown commands) requires no live storage.
        string? lockFeedback = null;
        if (request.Lock is { Action: not ("enable" or "pulse") } release)
        {
            var status = locks.HandlePinned(source, ticks, release, static _ => null);
            lockFeedback = status.Message;
            PruneLockSources(status);
        }

        var main = source.Modules.FirstOrDefault() ?? throw new InvalidDataException("无法读取进程主模块。");
        var reader = new GodotReader(budget, main.Address)
        {
            CalibratedArrayMembersOffset = calibratedArrayMembersOffset
        };
        try
        {
            reader.Headers();
        bool establishedTable = table != null;
        if (table == null)
        {
            var pack = GodotPackLocation.ReadVersion(source.ExecutablePath);
            if (pack is not { Major: 3, Format: 1 })
                throw new InvalidDataException("未确认 Godot 3 v1 资源包。");
            version = "Godot " + GodotReader.EngineEvidence(source.ExecutablePath, pack);
            ticks = source.StartTicks;
            hashIndex ??= Godot3HashIndex.LoadFromExecutable(source.ExecutablePath, maxBytes: 32 * 1024 * 1024, maxFiles: 20_000);
            Console.Error.WriteLine("正在定位 Godot 3 对象表与脚本成员…");
            table = reader.FindTables().OrderByDescending(candidate => candidate.Count).FirstOrDefault()
                ?? throw new InvalidDataException("Godot 3 对象表布局未定位。");
        }

        const string tableUnavailable = "Godot 3 对象表读取中断";
        var latest = reader.RefreshTable(table.Address);
        if (latest == null)
        {
            if (!establishedTable)
                throw new InvalidDataException(tableUnavailable + "。");
            displayed.Clear();
            fieldEvidence.InvalidatePending("读取中断，请重新记录游玩前值。");
            string waiting = tableUnavailable + "，等待重新核对对象表；本轮没有写入。";
            var held = locks.HoldForRead(waiting, lockFeedback);
            return new(request.ProcessId, ticks, waiting, version, "", [], budget.Bytes,
                budget.Watch.Elapsed.TotalMilliseconds, false,
                WriteResult: request.Write != null ? new(false, false, waiting + " 请在重新读到字段后再次应用。") : null,
                LockStatus: held, WriteObservations: [], GenericReadOnly: true, ReadRetryAvailable: true,
                LockRecoveryAvailable: held.Active, ApplicationRecoveryAvailable: healthApplication != null,
                ApplicationStatus: healthApplication != null ? "等待重新核对对象表 · 保留本局生命续接" : "",
                FieldObservation: fieldEvidence.Status);
        }
        if (table.Buckets != latest.Buckets || table.Power != latest.Power) cursor = 0;
        table = latest;

        if (request.Write is { } edit)
        {
            fieldEvidence.InvalidatePending("应用改变了数值，请重新记录游玩前值。");
            if (!IsAntiCheatClean(source, forceInspect: true))
            {
                writeResult = new(false, false, "检测到反作弊组件，写入不可用。");
                healthApplication = null;
                applicationStatus = "";
            }
            else
            {
                writeResult = Apply(source, reader, request, edit, out var health);
                if (health != null && !edit.PreparingLock && (writeResult.Attempted || writeResult.ReadBackMatches))
                    StartHealthApplication(source, reader, health, displayed[edit.Field].Target, writeResult);
            }
            Observe(edit, writeResult);
            if (!edit.PreparingLock && edit.Type != "Bool")
                snapback.RecordApplied(edit.Identity, edit.Field, edit.StorageBinding, edit.ExpectedValue, edit.NewValue, writeResult);
        }
        if (request.Lock is { Action: "enable" or "pulse" } command)
        {
            fieldEvidence.InvalidatePending("锁定期间的变化不计入游玩证据。");
            if (!IsAntiCheatClean(source, forceInspect: command.Action == "enable" || !request.LockPulseOnly))
            {
                locks.Stop("检测到反作弊组件，写入与锁定不可用。");
                healthApplication = null;
                applicationStatus = "";
            }
            else
            {
                var status = locks.HandlePinned(source, ticks, command,
                    pin => lockSources.TryGetValue((pin.Identity, pin.Storage.Field.Name), out var location)
                        ? WithSnapbackFlag(ResolveTarget(reader, location, pin)) : null,
                    (pin, allowDiscovery) => FollowLock(reader, pin,
                        allowDiscovery && (!request.LockPulseOnly || locks.IsWaiting((pin.Identity, pin.Storage.Field.Name)))));
                PruneLockSources(status);
            }
        }
        if (IsAntiCheatClean(source, forceInspect: false))
            ContinueHealthApplication(source, reader);
        else if (healthApplication != null)
        {
            healthApplication = null;
            applicationStatus = "检测到反作弊组件，已停止生命续接。";
        }
        if (request.LockPulseOnly && request.Lock is { Action: "pulse" })
        {
            return new(source.ProcessId, ticks, $"{version} · 已发现 {objects.Count} 个脚本对象 · 已完成 {sweeps} 轮",
                version, "锁定快速脉冲", [], budget.Bytes,
                budget.Watch.Elapsed.TotalMilliseconds, true, LockStatus: locks.Status,
                WriteObservations: observations.ToArray(), GenericReadOnly: true,
                SingleTrialAvailable: displayed.Count > 0, ExperimentalLockAvailable: displayed.Count > 0 || locks.Status.Active,
                LockRecoveryAvailable: locks.Status.Active,
                ApplicationStatus: applicationStatus, LockPulseOnly: true);
        }

        Scan(reader, budget, table, locks.Status.Active);
        var ranked = objects.Values.OrderByDescending(o => o.Score).ThenBy(o => o.Object.Id).ToArray();
        if (sweeps >= 1 && ranked.Length == 0)
            throw new InvalidDataException("Godot 3 对象表可读，当前布局未读到脚本成员。");

        var query = request.ObjectFilter.Trim();
        var selected = ranked.FirstOrDefault(o => Identity(o.Object) == request.ObjectIdentity && Matches(o, query));
        displayed.Clear();
        var overviewFields = query.Length == 0 && selected == null ? OverviewFields(reader, ranked) : [];
        var (visible, inventory) = VisibleCandidates(ranked, query);
        if (selected != null && !visible.Contains(selected)) visible.Add(selected);
        selected ??= query.Length == 0 ? null : visible.FirstOrDefault();

        var players = new List<EnginePlayer>(visible.Count + 1);
        if (query.Length == 0)
            players.Add(new(Overview, 0, overviewFields, "关键属性候选", "由字段名、脚本和对象关系排序"));
        foreach (var candidate in visible)
        {
            var record = candidate.Object;
            var fields = candidate == selected && reader.Refresh(record) is { } fresh
                ? ShowFields(reader, Identity(record), candidate with { Object = fresh }, "") : [];
            string path = candidate.Path.Length > 0 ? candidate.Path : "GDScript";
            EngineCandidateField[]? preview = candidate != selected && inventory.Contains(candidate)
                ? [Preview(record.Fields.First(IsInventoryId)), Preview(record.Fields.First(IsInventoryCount))] : null;
            players.Add(new(Identity(record), 0, fields, $"{path} · 对象 {record.Id}", DescribeLiveClues(candidate.Clues), preview));
        }
        var progress = new EngineDiscoveryProgress(cursor, 1 << table.Power, sweeps, objects.Count);
        string activeIdentity = selected != null ? Identity(selected.Object) : Overview;
        fieldEvidence.Select(activeIdentity);
        int selectedIndex = players.FindIndex(player => player.Identity == activeIdentity);
        if (selectedIndex >= 0)
        {
            var player = players[selectedIndex];
            Godot4FieldEvidence.Context context = new(activeIdentity, null, 0, 0);
            fieldEvidence.Refresh(context, player.Fields);
            if (request.FieldObservation is { } observation)
            {
                if (locks.Status.Active) fieldEvidence.InvalidatePending("请先解除锁定，再记录游玩变化。");
                else fieldEvidence.Observe(observation, context, player.Fields);
            }
            var activeLocks = locks.Status.Entries?
                .Where(e => e.Active && string.Equals(e.Identity, activeIdentity, StringComparison.Ordinal))
                .Select(e => e.Field)
                .ToHashSet(StringComparer.Ordinal);
            var rankedFields = player.Fields.Select(field =>
            {
                var (count, guess) = fieldEvidence.Match(context, field);
                return count == 0 ? field : field with
                {
                    EvidenceRank = field.EvidenceRank + (count == 1 ? 1 : 8),
                    Note = $"{field.Note} · {count} 次事件变化相符",
                    Label = count >= 2 && field.Label.Length == 0 ? $"推测：{guess} · {field.SourceName}" : field.Label
                };
            }).OrderByDescending(field => field.EvidenceRank).ToArray();
            players[selectedIndex] = player with { Fields = snapback.Annotate(activeIdentity, rankedFields, activeLocks) };
        }
        else if (request.FieldObservation is { } observation)
            fieldEvidence.Observe(observation, null, []);
        return new(source.ProcessId, ticks, $"{version} · 已发现 {objects.Count} 个脚本对象 · 已完成 {sweeps} 轮",
            version, "对象表、脚本成员及实际存储逐项核对", players, budget.Bytes,
            budget.Watch.Elapsed.TotalMilliseconds, true, WriteResult: writeResult, LockStatus: locks.Status,
            WriteObservations: observations.ToArray(), GenericReadOnly: true,
            SingleTrialAvailable: displayed.Count > 0, ExperimentalLockAvailable: displayed.Count > 0 || locks.Status.Active,
            Discovery: progress, FieldObservation: fieldEvidence.Status, ApplicationStatus: applicationStatus,
            Inventory: request.ReadInventory ? new("", [], false, "尚未定位已持有道具容器。") : null);
        }
        finally
        {
            if (reader.CalibratedArrayMembersOffset is { } off)
                calibratedArrayMembersOffset = off;
        }
    }

    void PruneLockSources(EngineLockStatus status)
    {
        foreach (var key in lockSources.Keys.Where(key => status.Entries?.Any(e => e.Identity == key.Identity
            && e.Field == key.Field) != true).ToArray())
            lockSources.Remove(key);
        foreach (var key in followSources.Keys.Where(key => !lockSources.ContainsKey(key)).ToArray())
            followSources.Remove(key);
    }

    static bool IsInventoryId(Member member) => member.Type == 2 && Token(member.Name) is "id" or "itemid";
    static bool IsInventoryCount(Member member) => member.Type == 2 && Token(member.Name) is "quantity" or "count" or "stackcount";
    static EngineCandidateField Preview(Member member) => new(member.Name, GodotReader.TypeName(member.Type), member.Value);

    (List<Candidate> Visible, Candidate[] Inventory) VisibleCandidates(Candidate[] ranked, string query)
    {
        var scripts = ranked.Where(candidate => Matches(candidate, query)).GroupBy(candidate => candidate.Object.Script).ToArray();
        if (query.Length > 0)
            return (scripts.SelectMany(script => script.Take(InstancesPerScript)).Take(VisibleObjectLimit).ToList(), []);

        var representatives = scripts.Select(script => script.First()).ToArray();
        if (currentWallet != null)
            return (representatives.Take(VisibleObjectLimit).ToList(), []);

        // Prices, balances and item stacks can all use a generic quantity field. Keep
        // peer instances eligible for inspection without treating their amounts as money.
        var inventory = scripts.Where(script => script.Skip(1).Any())
            .SelectMany(script => script.Where(candidate => candidate.HasInventoryQuantity))
            .Take(InventoryCandidateLimit).ToArray();
        var visible = representatives.Where(candidate => candidate.Score > 0).Concat(inventory).Concat(representatives)
            .DistinctBy(candidate => candidate.Object.Id).Take(VisibleObjectLimit).ToList();
        return (visible, inventory);
    }

    void Scan(GodotReader reader, BoundedReader budget, ObjectTable current, bool locked)
    {
        int size = 1 << current.Power;
        int end = Math.Min(size, cursor + (sweeps == 0 ? 32768 : 4096));
        long beforeBytes = budget.Bytes;
        long byteBudget = sweeps == 0 ? Math.Min(40 * 1048576, 46 * 1048576 - beforeBytes) : (locked ? 1 : 4) * 1048576;
        var cohorts = objects.Values.GroupBy(o => o.Object.Script).ToDictionary(g => g.Key, g => g.ToList());
        while (cursor < end && budget.Bytes - beforeBytes < byteBudget && budget.Watch.Elapsed.TotalSeconds < (sweeps == 0 ? 6.0 : 1.0))
        {
            int next = Math.Min(end, cursor + (locked ? 16 : 128));
            foreach (var entry in reader.Entries(current, 32768, cursor, next))
            {
                if (objects.TryGetValue(entry.Id, out var existing) && existing.Object.Object == entry.Object) continue;
                if (reader.ReadScript(current, entry) is not { } item) continue;
                if (!cohorts.TryGetValue(item.Script, out var group)) cohorts.Add(item.Script, group = []);
                if (group.Count >= InstancesPerScript && group.Max(o => o.Object.Id) <= item.Id) continue;
                var candidate = Describe(reader, item, group.Count == 0 ? null : group[0].Path);
                if (group.Count >= InstancesPerScript)
                {
                    var newest = group.MaxBy(o => o.Object.Id)!;
                    group.Remove(newest);
                    objects.Remove(newest.Object.Id);
                }
                if (objects.Count >= MaximumObjects)
                {
                    var last = objects.Values.MinBy(o => (o.Score, ulong.MaxValue - o.Object.Id))!;
                    if (last.Score >= candidate.Score) continue;
                    objects.Remove(last.Object.Id);
                    cohorts[last.Object.Script].Remove(last);
                }
                foreach (var stale in objects.Values.Where(o => o.Object.Object == item.Object && o.Object.Id != item.Id).ToArray())
                {
                    objects.Remove(stale.Object.Id);
                    if (cohorts.TryGetValue(stale.Object.Script, out var staleGroup)) staleGroup.Remove(stale);
                }
                group.Add(candidate);
                objects[item.Id] = candidate;
            }
            cursor = next;
        }
        if (cursor < size) return;
        cursor = 0;
        sweeps++;
        foreach (var item in objects.Values.ToArray())
        {
            if (reader.Refresh(item.Object) is { } fresh) objects[fresh.Id] = Describe(reader, fresh, item.Path);
            else objects.Remove(item.Object.Id);
        }
    }

    EngineAttribute[] OverviewFields(GodotReader reader, Candidate[] ranked)
    {
        if (!RefreshOverviewActor(reader) && sweeps > 0
            && (graphSweeps != sweeps || !StillOwned(reader, currentActor) || !StillOwned(reader, currentWallet)))
        {
            graphSweeps = sweeps;
            (currentActor, currentWallet) = FindCurrentOwners(reader, ranked);
        }
        var wave = currentWallet == null ? null : ReadWave(reader, currentWallet.Reference.Owner);
        var liveActor = wave is { Fighting: false } ? null : currentActor;
        var primary = liveActor?.Candidate ?? currentWallet?.Candidate
            ?? ranked.FirstOrDefault(o => !o.Other && (o.Clues != LiveClues.None || o.Actor));
        primary ??= ranked.FirstOrDefault();
        if (primary == null) return [];
        var fields = new List<EngineAttribute>();
        if (reader.Refresh(primary.Object) is { } actor)
        {
            bool walletPrimary = currentWallet?.Candidate == primary;
            Reference[] origin = (liveActor ?? currentWallet) is { } owned ? [owned.Reference] : [];
            var links = ReadStatLinks(actor).Select(field => ReadReference(reader, actor, field)).OfType<Reference>().ToArray();
            bool hasHealthPair = links.Any(link => IsCurrentStats(link.Member.Name))
                && links.Any(link => IsMaximumStats(link.Member.Name));
            bool hasDerivedMaxStats = hasHealthPair && (links.Any(link => !IsCurrentStats(link.Member.Name) && !IsMaximumStats(link.Member.Name))
                || currentWallet != null);
            var referents = new Dictionary<ulong, ScriptRecord>();
            foreach (var o in ranked.Where(o => links.Any(link => link.Target == o.Object.Object)).OrderByDescending(o => o.Object.Id))
                referents.TryAdd(o.Object.Object, o.Object);
            foreach (var record in reader.DiscoverReferences([actor], links.Select(link => link.Target).Where(address => !referents.ContainsKey(address))))
                referents[record.Object] = record;
            foreach (var link in links)
                if (referents.TryGetValue(link.Target, out var target) && reader.Refresh(target) is { } linked)
                    fields.AddRange(ShowFields(reader, Overview, new(linked, primary.Path, LiveClues.None),
                        link.Member.Name + ".", [..origin, link],
                        baseCandidate: hasHealthPair && !IsCurrentStats(link.Member.Name) && !IsMaximumStats(link.Member.Name),
                        derivedCache: hasDerivedMaxStats && IsMaximumStats(link.Member.Name)));
            fields.AddRange(ShowFields(reader, Overview, primary with { Object = actor }, "", origin, wallet: walletPrimary));
        }
        bool hasPrimaryHealth = fields.Any(f => ReadLiveClue(f with { Name = Leaf(f.SourceName) }) == LiveClues.Health);
        var wallet = currentWallet?.Candidate ?? (!fields.Any(f => ReadLiveClue(f with { Name = Leaf(f.SourceName) }) == LiveClues.Money)
            ? ranked.FirstOrDefault(o => !o.Other && o.Clues.HasFlag(LiveClues.Money)) : null);
        if (wallet != null && wallet != primary && reader.Refresh(wallet.Object) is { } live)
            fields.AddRange(ShowFields(reader, Overview, wallet with { Object = live }, "余额.",
                currentWallet != null ? [currentWallet.Reference] : [],
                moneyOnly: currentWallet == null, wallet: currentWallet != null, skipHealth: hasPrimaryHealth));
        var runRoot = currentWallet?.Reference.Owner ?? liveActor?.Reference.Owner;
        if (runRoot != null && runRoot.Object != primary.Object.Object && runRoot.Object != wallet?.Object.Object
            && reader.Refresh(runRoot) is { } freshRoot)
            fields.AddRange(ShowFields(reader, Overview, Describe(reader, freshRoot), "", [], rootFilter: true));
        return fields.OrderByDescending(field => field.EvidenceRank).ToArray();
    }

    // Revisit a proven scene script as soon as its run advances. Incremental
    // enumeration can take several more polls, especially with another field locked.
    bool RefreshOverviewActor(GodotReader reader)
    {
        if (overviewHealth is not { } prior) return false;
        if (!StillOwned(reader, prior.Wallet) || reader.Refresh(prior.Wallet.Reference.Owner) is not { } run
            || SceneEnded(run) || ReadWave(run) is not { } wave
            || wave.Wave < prior.Wave || wave.Wave - prior.Wave > 1)
        {
            overviewHealth = null;
            currentActor = currentWallet = null;
            graphSweeps = -1;
            return false;
        }
        currentWallet = prior.Wallet;
        if (!wave.Fighting)
        {
            overviewHealth = prior with { SawIntermission = true };
            currentActor = null;
        }
        else if (wave.Wave == prior.Wave && !prior.SawIntermission && StillOwned(reader, currentActor)
            && currentActor != null) return true;
        else if ((wave.Wave != prior.Wave || !prior.SawIntermission)
            && FollowActor(reader, prior, wave.Wave != prior.Wave, allowDiscovery: true) is { } next
            && !SceneEnded(next.Item2))
            currentActor = new(Describe(reader, next.Item2), next.Item1);
        else currentActor = null;
        return true;
    }

    static Candidate Describe(GodotReader reader, ScriptRecord record, string? path = null)
        => new(record, path ?? reader.ReadScriptPath(record), ReadLiveClues(record.Fields
            .Select(f => new EngineAttribute(f.Name, f.Value, GodotReader.TypeName(f.Type))).ToArray()));

    static bool IsPlayerReference(Member member)
        => member.Type is 17 or 19 && Token(member.Name) is "players" or "player" or "localplayer"
            or "currentplayer" or "controlledcharacter" or "playersdata" or "playerdata" or "playerprofile" or "playersave";

    static bool IsWalletReference(Member member)
        => Token(member.Name) is "playersdata" or "playerdata" or "playerprofile" or "playersave";

    static Reference? ReadReference(GodotReader reader, ScriptRecord owner, Member member)
        => (member.Type == 19 ? reader.ReadSingleArrayLink(owner, member.Name) : reader.ReadLink(owner, member.Name)) is { } link
            ? new(owner, member, link.Target) : null;

    static bool StillOwned(GodotReader reader, OwnedObject? owned) => owned == null
        || reader.LiveIdentity(owned.Candidate.Object)
            && ReadReference(reader, owned.Reference.Owner, owned.Reference.Member)?.Target == owned.Reference.Target;

    static (OwnedObject? Actor, OwnedObject? Wallet) FindCurrentOwners(GodotReader reader, Candidate[] ranked)
    {
        var roots = ranked.Where(candidate => !candidate.Other && candidate.Object.Fields.Any(IsPlayerReference))
            .OrderByDescending(candidate => candidate.Object.Fields.Any(field => Token(field.Name) is "currentwave" or "currentlevel"
                or "activescene" or "currentscene" or "runinprogress" or "waveinprogress")).ThenBy(candidate => candidate.Object.Id).Take(16);
        var references = roots.Select(root => reader.Refresh(root.Object)).OfType<ScriptRecord>()
            .Where(root => !SceneEnded(root)).SelectMany(root => root.Fields.Where(IsPlayerReference)
                .Select(member => ReadReference(reader, root, member)))
            .OfType<Reference>().DistinctBy(reference => (reference.Target, IsWalletReference(reference.Member))).Take(16).ToArray();
        var found = new Dictionary<ulong, Candidate>();
        foreach (var candidate in ranked.OrderByDescending(c => c.Object.Id))
            found.TryAdd(candidate.Object.Object, candidate);
        foreach (var record in reader.DiscoverReferences(references.Select(reference => reference.Owner).ToArray(),
            references.Select(reference => reference.Target).Where(address => !found.ContainsKey(address))))
            found.TryAdd(record.Object, Describe(reader, record));
        var linked = references.Where(reference => found.ContainsKey(reference.Target))
            .Select(reference => new OwnedObject(found[reference.Target], reference)).ToArray();
        var wallets = linked.Where(item => IsWalletReference(item.Reference.Member) && item.Candidate.Clues.HasFlag(LiveClues.Money)).ToArray();
        var actors = linked.Where(item => !IsWalletReference(item.Reference.Member)
            && (ReadStatLinks(item.Candidate.Object).Length > 0 || item.Candidate.Clues.HasFlag(LiveClues.Health))).ToArray();
        return (actors.Length == 1 ? actors[0] : null, wallets.Length == 1 ? wallets[0] : null);
    }

    static Member[] ReadStatLinks(ScriptRecord record) => record.Fields
        .Where(field => field.Type == 17 && Token(field.Name) is "currentstats" or "maxstats" or "maximumstats"
            or "stats" or "attributes" or "currentattributes" or "maxattributes").Take(8).ToArray();
    static bool IsCurrentStats(string name) => Token(name) is "currentstats" or "currentattributes";
    static bool IsMaximumStats(string name) => Token(name) is "maxstats" or "maxattributes" or "maximumstats";

    EngineAttribute[] ShowFields(GodotReader reader, string identity, Candidate candidate, string prefix,
        IReadOnlyList<Reference>? references = null, bool moneyOnly = false, bool baseCandidate = false,
        bool wallet = false, bool skipHealth = false, bool rootFilter = false, bool derivedCache = false)
    {
        references ??= [];
        var referenceGuards = ReadReferenceGuards(reader, references);
        if (referenceGuards == null) return [];
        var rows = new List<EngineAttribute>();
        foreach (var member in candidate.Object.Fields.Where(f => f.Type is 1 or 2 or 3 && f.Value != "—"))
        {
            if (rootFilter && !IsRootGameplayMember(member.Name)) continue;
            var raw = new EngineAttribute(member.Name, member.Value, GodotReader.TypeName(member.Type));
            var clue = ReadLiveClue(raw);
            if (moneyOnly && clue != LiveClues.Money) continue;
            if (skipHealth && clue == LiveClues.Health) continue;
            bool linked = references.Count > 0;
            if (clue == LiveClues.Health && IsMaximumStats(prefix.TrimEnd('.')))
                clue = LiveClues.Maximum;
            var label = DescribeLiveClues(clue);
            if (clue == LiveClues.Health && baseCandidate) label = "基础生命";
            if (clue == LiveClues.Health && wallet) label = "当前生命（局内记录）";
            if (label.Length == 0)
                label = Token(member.Name) switch
                {
                    "currentxp" or "xp" or "experience" => "经验",
                    "currentlevel" or "level" => "等级",
                    "timeleft" or "remainingtime" => "剩余时间",
                    "remainingbantoken" or "bantoken" or "banishes" => "剩余禁用次数",
                    "invulnerable" or "godmode" => "无敌开关",
                    "instantwaves" => "瞬间过波开关",
                    "currentwave" => "当前波次",
                    "nbofwaves" or "maxwaves" or "totalwaves" => "总波数",
                    "currentdifficulty" => "当前难度",
                    "bonusgold" or "totalbonusgold" => "奖励金币",
                    "retries" => "重试次数",
                    "isendlessrun" => "无尽模式开关",
                    "usesban" or "isbanmodeactive" => "禁用功能开关",
                    _ => ""
                };
            string effectivePrefix = wallet && prefix == "余额." && clue != LiveClues.Money ? "" : prefix;
            string memberToken = Token(member.Name);
            bool isRuleSwitch = member.Type == 1 && memberToken is "invulnerable" or "godmode" or "instantwaves" or "isendlessrun" or "usesban" or "isbanmodeactive";
            bool isSecondarySwitch = memberToken is "usesban" or "isbanmodeactive" or "isendlessrun";
            bool isCoreHealth = clue == LiveClues.Health && !baseCandidate && !derivedCache;
            int rank = derivedCache ? 3 : baseCandidate ? 2 : isCoreHealth ? 11 : (clue switch
            {
                LiveClues.Health => 9,
                LiveClues.Maximum => 8,
                LiveClues.Money => 7,
                LiveClues.None => isRuleSwitch ? (isSecondarySwitch ? 4 : 8) : label.Length > 0 ? 5 : 1,
                _ => 5
            }) + (linked && clue != LiveClues.None ? 4 : 0);
            var location = new FieldSource(candidate.Object, member, references);
            var follow = identity == Overview ? FindFollowSource(reader, location) : null;
            string name = follow is { CurrentHealth: true } ? $"{effectivePrefix}{member.Name}@{follow.Wallet.Candidate.Object.Id}"
                : identity == Overview ? $"{(wallet ? "" : effectivePrefix)}{member.Name}#{candidate.Object.Id}" : member.Name;
            bool isCoreSwitch = member.Type == 1 && memberToken is "invulnerable" or "godmode";
            var field = raw with
            {
                Name = name,
                SourceName = effectivePrefix + member.Name,
                Label = label.Length > 0 ? $"推测：{label} · {effectivePrefix}{member.Name}" : "",
                Note = derivedCache
                    ? $"派生缓存（常由基础属性与词条重算，应用易回弹）· 建议改同域源头或开启锁定 · {(candidate.Path.Length > 0 ? candidate.Path : "脚本对象")} #{candidate.Object.Id}"
                    : $"可应用 · {(candidate.Path.Length > 0 ? candidate.Path : "脚本对象")} #{candidate.Object.Id}"
                        + (follow?.CurrentHealth == true ? " · 同局换波会重新定位"
                            : wallet && clue == LiveClues.Health ? " · 商店/间歇期局内生命源"
                            : clue == LiveClues.Health && !wallet && !baseCandidate ? " · 锁定范围为当前对象" : ""),
                CanTrialWrite = true,
                EditScope = derivedCache ? "派生缓存" : isRuleSwitch ? "游戏开关" : "直接成员",
                EvidenceRank = rank,
                Group = (isCoreSwitch || isCoreHealth) ? "核心状态" : ""
            } with
            {
                LiveLockTarget = !isRuleSwitch && (derivedCache || isCoreHealth),
                RevertProne = derivedCache || isCoreHealth,
                ActionPolicyReason = derivedCache
                    ? "派生缓存易被游戏每帧重算覆盖，仅保留锁定开关"
                    : isCoreHealth ? "当前生命易受回血钳位或扣减影响，仅保留锁定开关" : null
            };
            var target = ReadTarget(reader, location, identity, field, referenceGuards);
            if (target != null && displayed.TryAdd(field.Name, new(location, target)))
            {
                if (follow?.CurrentHealth == true) overviewHealth = follow;
                rows.Add(target.Storage.Field with { StorageBinding = Godot4Trial.StorageBinding(target) });
            }
        }
        if (!moneyOnly && !baseCandidate)
            AddContainerFields(reader, identity, candidate, wallet ? "" : prefix, references, referenceGuards, rootFilter, rows);
        return rows.OrderByDescending(field => field.EvidenceRank).ToArray();
    }

    void AddContainerFields(GodotReader reader, string identity, Candidate candidate, string prefix,
        IReadOnlyList<Reference> references, IReadOnlyList<Godot4MemoryGuard> referenceGuards,
        bool rootFilter, List<EngineAttribute> rows)
    {
        int added = 0;
        foreach (var member in candidate.Object.Fields.Where(f => f.Type is 18 or 19))
        {
            if (added >= MaximumContainerFieldsPerObject) break;
            if (rootFilter && !IsRootGameplayMember(member.Name)) continue;
            string normMember = Token(member.Name);
            if (member.Type == 18 && NoiseDictionaryTerms.Any(term => normMember.Contains(term, StringComparison.Ordinal)))
                continue;
            if (member.Type == 19 && NoiseArrayTerms.Any(term => normMember.Contains(term, StringComparison.Ordinal)))
                continue;

            var inspected = reader.Inspect(candidate.Object, member.Name, maxDepth: 1,
                extendedDictionary: member.Type == 18 ? member.Name : null);
            if (inspected.Count <= 1) continue;
            var entries = inspected.Skip(1).ToArray();
            if (member.Type == 19)
            {
                if (entries.Length is 0 or > MaximumSmallArrayLength
                    || !entries.All(e => e.Type is "Int64" or "Float64" or "Bool" && e.Value is not ("—" or "读取失效")))
                    continue;
            }

            var scalarEntries = entries
                .Where(e => e.Type is "Int64" or "Float64" or "Bool" && e.Value is not ("—" or "读取失效"))
                .Select(e =>
                {
                    var (displayPath, decodedKey, resolved) = FormatContainerPath(member.Name, e.Name);
                    bool nonZero = e.Value is not ("0" or "false");
                    return (Entry: e, DisplayPath: displayPath, DecodedKey: decodedKey, Resolved: resolved, NonZero: nonZero);
                })
                .Where(x => x.Resolved || x.NonZero)
                .OrderByDescending(x => x.Resolved && x.NonZero)
                .ThenByDescending(x => x.NonZero)
                .ThenByDescending(x => x.Resolved)
                .Take(MaximumContainerFieldsPerObject - added);

            bool isSettingsContainer = normMember.Contains("setting", StringComparison.Ordinal)
                || normMember.Contains("accessibility", StringComparison.Ordinal)
                || normMember.Contains("config", StringComparison.Ordinal)
                || normMember.Contains("option", StringComparison.Ordinal);
            foreach (var item in scalarEntries)
            {
                var location = new FieldSource(candidate.Object, member, references, ContainerPath: item.Entry.Name);
                string fullSource = prefix + item.DisplayPath;
                string fieldName = identity == Overview ? $"{fullSource}#{candidate.Object.Id}" : item.DisplayPath;
                string keyForClue = item.DecodedKey.Length > 0 ? item.DecodedKey : member.Name;
                var clue = isSettingsContainer ? LiveClues.None : ReadLiveClue(new(keyForClue, item.Entry.Value, item.Entry.Type));
                string keyToken = Token(keyForClue);
                bool isMaxHealthSource = !isSettingsContainer && keyToken is "statmaxhp" or "maxhp" or "maxhealth";
                int rank = isSettingsContainer ? 2
                    : isMaxHealthSource ? 8
                    : (clue != LiveClues.None ? 6 : item.Resolved && item.NonZero ? 5 : item.Resolved ? 3 : 2);
                var attr = new EngineAttribute(fieldName, item.Entry.Value, item.Entry.Type,
                    Label: isMaxHealthSource ? $"推测：最大生命（源头） · {fullSource}" : "",
                    Note: isMaxHealthSource
                        ? $"源头词条（驱动最大生命计算，修改后即时生效）· {(candidate.Path.Length > 0 ? candidate.Path : "脚本对象")} #{candidate.Object.Id}"
                        : $"可应用 · {(candidate.Path.Length > 0 ? candidate.Path : "脚本对象")} #{candidate.Object.Id} · 容器成员",
                    CanTrialWrite: true,
                    EditScope: isSettingsContainer ? "配置（高级）" : isMaxHealthSource ? "来源值" : "直接成员",
                    EvidenceRank: rank)
                {
                    SourceName = fullSource,
                    Group = isMaxHealthSource ? "核心状态" : ""
                };
                var target = ReadTarget(reader, location, identity, attr, referenceGuards);
                if (target != null && displayed.TryAdd(fieldName, new(location, target)))
                {
                    rows.Add(target.Storage.Field with { StorageBinding = Godot4Trial.StorageBinding(target) });
                    added++;
                }
            }
        }
    }

    (string DisplayPath, string DecodedKey, bool Resolved) FormatContainerPath(string memberName, string rawPath)
    {
        int open = rawPath.IndexOf('[');
        int close = rawPath.LastIndexOf(']');
        if (open < 0 || close <= open + 1) return (rawPath, "", false);
        string inner = rawPath[(open + 1)..close];
        if (inner.Length >= 2 && inner[0] == '"' && inner[^1] == '"')
        {
            string unquoted = inner[1..^1];
            return ($"{memberName}[{unquoted}]", unquoted, true);
        }
        if (uint.TryParse(inner, NumberStyles.None, CultureInfo.InvariantCulture, out uint hash))
        {
            if (hashIndex != null && hashIndex.TryResolve(hash, out string decoded))
                return ($"{memberName}[{decoded}]", decoded, true);
            return (rawPath, "", false);
        }
        return (rawPath, inner, true);
    }

    static bool IsRootGameplayMember(string name)
    {
        if (name.StartsWith('_')) return false;
        string norm = Token(name);
        return RootGameplayTerms.Any(term => norm.Contains(term, StringComparison.Ordinal));
    }

    static Godot4TrialTarget? ReadTarget(GodotReader reader, FieldSource location, string identity, EngineAttribute field,
        IReadOnlyList<Godot4MemoryGuard> referenceGuards)
    {
        var (owner, member, _, containerPath) = location;
        if (containerPath != null)
        {
            if (reader.ResolveScalar(owner, containerPath, extendedDictionary: member.Type == 18 ? member.Name : null) is not { } storage
                || storage.Value is "—" or "读取失效")
                return null;
            int cSize = storage.Type == 1 ? 1 : 8;
            var cBytes = storage.Variant.AsSpan(8, cSize).ToArray();
            if (storage.Type == 1 && cBytes[0] > 1) return null;
            var cField = field with { Value = storage.Value, Type = GodotReader.TypeName(storage.Type) };
            var cGuards = GodotReader.MemberGuards(owner, member);
            if (storage.ContainerGuards != null) cGuards.AddRange(storage.ContainerGuards);
            cGuards.AddRange(referenceGuards);
            string cFingerprint = $"{owner.Id}:{owner.Object:X}:{owner.Script:X}:{owner.Instance:X}:{member.Index}:{storage.PathIdentity}";
            var cStorage = new Godot4Storage(storage.Address, cBytes, cField, storage.Address - 8, storage.Variant[..4], ContextGuards: cGuards);
            var cTarget = new Godot4TrialTarget(identity, cFingerprint, cStorage, double.MinValue, double.MaxValue, storage.Type == 2);
            return cTarget with { Storage = cStorage with { Field = cField with { StorageBinding = Godot4Trial.StorageBinding(cTarget) } } };
        }
        if (reader.ReadVariant(member) is not { } variant
            || BitConverter.ToUInt32(variant) != member.Type) return null;
        int size = member.Type == 1 ? 1 : 8;
        var bytes = variant.AsSpan(8, size).ToArray();
        if (member.Type == 1 && bytes[0] > 1) return null;
        string value = GodotReader.ScalarDisplay(variant, member.Type);
        if (value == "—") return null;
        field = field with { Value = value };
        var guards = GodotReader.MemberGuards(owner, member);
        guards.AddRange(referenceGuards);
        string fingerprint = $"{owner.Id}:{owner.Object:X}:{owner.Script:X}:{owner.Instance:X}:{member.Index}";
        var directStorage = new Godot4Storage(member.Address, bytes, field, member.Address - 8, variant[..4], ContextGuards: guards);
        var directTarget = new Godot4TrialTarget(identity, fingerprint, directStorage, double.MinValue, double.MaxValue, member.Type == 2);
        return directTarget with { Storage = directStorage with { Field = field with { StorageBinding = Godot4Trial.StorageBinding(directTarget) } } };
    }

    static List<Godot4MemoryGuard>? ReadReferenceGuards(GodotReader reader, IReadOnlyList<Reference> references)
    {
        var guards = new List<Godot4MemoryGuard>();
        foreach (var reference in references)
        {
            var link = reference.Member.Type == 19 ? reader.ReadSingleArrayLink(reference.Owner, reference.Member.Name)
                : reader.ReadLink(reference.Owner, reference.Member.Name);
            if (link == null || link.Target != reference.Target) return null;
            guards.AddRange(link.Guards);
        }
        return guards;
    }

    static Godot4TrialTarget? ResolveTarget(GodotReader reader, FieldSource location, Godot4TrialTarget prior)
    {
        var fresh = reader.Refresh(location.Owner);
        var member = fresh?.Fields.SingleOrDefault(field => field.Name == location.Member.Name && field.Index == location.Member.Index
            && field.Type == location.Member.Type && field.Address == location.Member.Address);
        if (member == null || reader.MemberMap(fresh!.Script)?.GetValueOrDefault(member.Index) != member.Name
            || ReadReferenceGuards(reader, location.References) is not { } referenceGuards) return null;
        return ReadTarget(reader, location with { Owner = fresh, Member = member }, prior.Identity,
            prior.Storage.Field, referenceGuards);
    }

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

    Godot4TrialTarget? WithSnapbackFlag(Godot4TrialTarget? target) =>
        target != null && snapback.HasSnapback(target.Identity, target.Storage.Field.Name)
            ? target with { Storage = target.Storage with { Field = target.Storage.Field with { LiveLockTarget = true, ObservedSnapback = true, RevertProne = true } } }
            : target;

    EngineWriteResult Apply(IMemorySource source, GodotReader reader, EngineRequest request, EngineWriteRequest edit,
        out FollowSource? health)
    {
        health = null;
        if (!edit.UserInitiated || !displayed.TryGetValue(edit.Field, out var row) || row.Target.Identity != edit.Identity
            || request.ObjectIdentity.Length > 0 && request.ObjectIdentity != edit.Identity)
            return new(false, false, "所选字段未在当前对象定位。");
        if (locks.Conflicts(row.Target)) return new(false, false, "请先解除此项锁定，再应用新值。");
        var key = (edit.Identity, edit.Field);
        locks.BeginTrial(edit);
        lockSources.Remove(key);
        followSources.Remove(key);
        var follow = FindFollowSource(reader, row.Source);
        if (follow?.CurrentHealth == true) health = follow;
        bool hasSnap = snapback.HasSnapback(edit.Identity, edit.Field);
        Godot4TrialTarget effectiveRowTarget = hasSnap ? WithSnapbackFlag(row.Target)! : row.Target;
        Godot4TrialTarget trialPin = effectiveRowTarget;
        EngineWriteResult result;
        if (edit.PreparingLock && (effectiveRowTarget.Storage.Field.LiveLockTarget || hasSnap))
        {
            result = Godot4Trial.PrepareLiveLock(source, ticks, effectiveRowTarget, edit,
                () => WithSnapbackFlag(ResolveTarget(reader, row.Source, effectiveRowTarget)), out var checkedBefore);
            if (checkedBefore != null) trialPin = checkedBefore;
        }
        else
        {
            result = Godot4Trial.Apply(source, ticks, row.Target, edit, () => ResolveTarget(reader, row.Source, row.Target));
        }
        var checkedEdit = trialPin == effectiveRowTarget ? edit : edit with { ExpectedValue = trialPin.Storage.Field.Value };
        locks.RecordTrial(checkedEdit, result, trialPin);
        if (result.ReadBackMatches && locks.Status.Entries?.Any(e => e.Identity == key.Identity && e.Field == key.Field) == true)
        {
            lockSources[key] = row.Source;
            if (follow != null) followSources[key] = follow;
        }
        return result;
    }

    public EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long startTicks, Exception error)
    {
        ResetState(disposeLocks: false);
        return new(request.ProcessId, startTicks, error.Message, version.Length > 0 ? version : "Godot 3", "", [],
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, false,
            WriteResult: writeResult ?? (request.Write != null ? new(false, false, error.Message + "；没有写入。") : null),
            LockStatus: locks.Status, WriteObservations: observations.ToArray());
    }

    public void Dispose() => ResetState(disposeLocks: true);

    void ResetState(bool disposeLocks)
    {
        if (disposeLocks) locks.Dispose();
        else locks.Stop();
        objects.Clear();
        displayed.Clear();
        lockSources.Clear();
        followSources.Clear();
        fieldEvidence.Clear();
        snapback.Clear();
        antiCheatClean = null;
        lastAntiCheatInspectMs = 0;
        hashIndex = null;
        table = null;
        cursor = sweeps = 0;
        graphSweeps = -1;
        currentActor = currentWallet = null;
        overviewHealth = null;
        healthApplication = null;
        applicationStatus = "";
    }

    string Identity(ScriptRecord record) => $"{ticks}:godot3:{record.Id}";
    static string Stem(string path) => Path.GetFileNameWithoutExtension(path);
    static string Token(string name) => name.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
    static string Leaf(string name) => name[(name.LastIndexOf('.') + 1)..];
    static bool Matches(Candidate candidate, string query) => query.Length == 0
        || candidate.Path.Contains(query, StringComparison.OrdinalIgnoreCase)
        || candidate.Object.Id.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal)
        || candidate.Object.Fields.Any(field => field.Name.Contains(query, StringComparison.OrdinalIgnoreCase));

    void Observe(EngineWriteRequest edit, EngineWriteResult result)
    {
        if (observations.Count < 16)
            observations.Add(new(DateTimeOffset.UtcNow, edit.Identity, edit.Field, edit.Type, edit.ExpectedValue, edit.NewValue, result));
    }
}
