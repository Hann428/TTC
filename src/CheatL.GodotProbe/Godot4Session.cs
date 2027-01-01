// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;
using static CheatL.GodotProbe.AdaptationHints;
namespace CheatL.GodotProbe;

#if CHEATL_DEVELOPMENT_ADAPTERS
public sealed partial class Godot4Session(int pid, long ticks, Godot4Profile profile, AdaptationHints? caseHints = null,
    Action<EngineWriteRequest, EngineWriteResult>? observeWrite = null, bool useGameRules = true) : IDisposable
#else
public sealed partial class Godot4Session(int pid, long ticks, Godot4Profile profile,
    Action<EngineWriteRequest, EngineWriteResult>? observeWrite = null) : IDisposable
#endif
{
    public int Pid { get; } = pid;
    public long StartTicks { get; } = ticks;
    internal Godot4DiscoveryPlan DiscoveryPlan { get; init; } = Godot4DiscoveryPlan.Current;
    Godot4Table? table;
    uint cursor;
    int sweeps;
    string inventoryFilter = "";
    Dictionary<ulong, Godot4Object> objects = new();
    Godot4Object? engineSingleton;
    (Dictionary<ulong, Godot4Object> Objects, uint Cursor, int Sweeps)? savedOverview;
    readonly record struct LiveReference(string Name, ulong Target);
    sealed record WalletOwner(Godot4Object Singleton, LiveReference Reference, Godot4Object Profile, IReadOnlyList<Godot4MemoryGuard> Guards);
    sealed record FieldSample(Godot4Object Owner, LiveClues Clues, LiveReference[] References, bool Readable,
        HashSet<string> HealthPairs, Dictionary<string, Godot4FieldEvidence.Number> Numbers, Dictionary<string, int> Changed, int ObservedAt)
    {
        public bool ScopedHealthPair => HealthPairs.Any(name => name.Contains('['));
    }
    readonly Dictionary<ulong, FieldSample> liveSamples = new();
    readonly Godot4FieldEvidence fieldEvidence = new();
    readonly Dictionary<string, Godot4TrialTarget> displayedScalars = new(StringComparer.Ordinal);
    int rankPass;
    readonly Dictionary<string, string?> scriptEvidence = new(StringComparer.Ordinal);
    readonly Godot4Layout layout = new();
    readonly Godot4NativeCatalog native = new();
#if CHEATL_DEVELOPMENT_ADAPTERS
    readonly AdaptationHints hints = useGameRules
        ? caseHints ?? AdaptationHints.Load(profile.Version, executableSha256: profile.ExecutableSha256)
        : new([], profile.Version);
    readonly bool developmentRulesEnabled = useGameRules;
    bool HasDevelopmentActor => hot != null;
    bool DirectLocksEnabled => !developmentRulesEnabled;
#else
    readonly AdaptationHints hints = new([], profile.Version);
    static bool HasDevelopmentActor => false;
    static bool DirectLocksEnabled => true;
#endif
    partial void PrepareDevelopmentRules(string executable);
    partial void ObserveDevelopmentObject(Godot4Object record);
    partial void RankDevelopmentObject(Godot4Object record, ref int priority);
    partial void DescribeDevelopmentObject(Godot4Reader reader, Godot4Object owner, bool canRead, ref IReadOnlyList<EngineAttribute> fields);
    partial void ReadDevelopmentActor(Godot4Reader reader, bool overview, ref EnginePlayer? actor);
    partial void AdjustDevelopmentField(ref EngineAttribute field, ref bool handled, bool writable, bool specializedWrite);
    partial void ApplyDevelopmentField(IMemorySource source, Godot4Reader reader, EngineRequest request, ref EngineWriteResult? result);
    partial void ResolveDevelopmentLock(IMemorySource source, Godot4Reader reader, string field, ref Godot4TrialTarget? target);
    partial void DescribeDevelopmentMode(ref string status);
    readonly Godot4LockSession experimentLocks=new(observeWrite:observeWrite);
    Godot4VariantInfo? detectedDotNetVariant;
    public EngineLockStatus LockStatus=>experimentLocks.Status;
    internal bool IsDotNet => profile.IsDotNet || detectedDotNetVariant?.Variant == Godot4RuntimeVariant.DotNet;
    internal string EngineLabel => IsDotNet ? $"Godot 4 (.NET / C#) · {profile.Version}" : "Godot " + profile.Version;
    internal string PulseStatusSummary => $"{EngineLabel} · 已发现 {objects.Count} 个脚本对象 · 已完成 {sweeps} 轮";
    internal bool CanTrialNow => displayedScalars.Count > 0;
    public EngineLockStatus StopLocks(string message)=>experimentLocks.Stop(message);
    public void Dispose() => experimentLocks.Dispose();
    public static void RequireReadOnly(EngineRequest request)
    {
        if (request.Write != null || request.Lock != null || request.WavePreset != null || request.WatchOnly)
            throw new InvalidDataException("读取请求不能携带应用、锁定或预设操作；没有写入");
    }
    public EngineSnapshot Read(IMemorySource source, BoundedReader budget, EngineRequest request)
        => Read(source, budget, request, allowRankedBackup: true);

    internal EngineSnapshot Read(IMemorySource source, BoundedReader budget, EngineRequest request, bool allowRankedBackup)
    {
        RequireReadOnly(request);
        if (source.ProcessId != Pid || source.StartTicks != StartTicks) throw new InvalidDataException("Godot 4 进程身份变化，请重新识别");
        PrepareDevelopmentRules(source.ExecutablePath);
        string query = request.ObjectFilter.Trim(); if (query.Length > 128) query = query[..128];
        if (query != inventoryFilter)
        {
            experimentLocks.Stop("对象查询变化，实验锁定已停止");
            // Save the observation inventory, not field values or action bindings.
            // The normal validation below runs again after returning.
            if (inventoryFilter.Length == 0) savedOverview = (objects, cursor, sweeps);
            if (query.Length == 0 && savedOverview is { } previous)
            {
                (objects, cursor, sweeps) = previous;
                savedOverview = null;
            }
            else { objects = new(); cursor = 0; sweeps = 0; }
            liveSamples.Clear();
            fieldEvidence.Clear();
            rankPass = 0;
            inventoryFilter = query;
        }
        displayedScalars.Clear();
        bool rankLive = !HasDevelopmentActor && query.Length == 0;
        (int Hint, int Evidence) InventoryPriority(Godot4Object o)
        {
            int hint = hints.Score(o.ScriptPath);
            if (!rankLive) return (hint, 0);
            int evidence = OverviewPriority(o) + AutoloadPriority(o) + (HasActorName(o.ScriptPath) ? 2 : 0);
            if (liveSamples.TryGetValue(o.Id, out var sample))
            {
                int candidate = CandidateScore(o);
                if (candidate > 0) evidence += 4 + candidate;
                else if (sample.Numbers.Count == 0) evidence -= sample.References.Length == 0 ? 2 : 1;
            }
            return (hint, evidence);
        }
        bool Matches(Godot4Object o) => query.Length == 0 || o.ScriptPath.Contains(query, StringComparison.OrdinalIgnoreCase)
            || o.Id.ToString().Contains(query, StringComparison.Ordinal);
        var reader = new Godot4Reader(budget, source.Modules[0], layout, native);
        Godot4VariantInfo? dotNetVariant = ResolveDotNetVariant(source);
        bool isDotNet = dotNetVariant?.Variant == Godot4RuntimeVariant.DotNet;
        try
        {
            table = table == null ? reader.FindTable() : reader.RefreshTable(table);
        }
        catch (InvalidDataException ex) when (isDotNet)
        {
            string evidenceText = dotNetVariant!.Evidence.Count > 0
                ? string.Join(", ", dotNetVariant.Evidence.Take(4))
                : "CoreCLR / GodotSharp";
            string dotNetStatus = $"Godot 4 (.NET / C#) · 检测到 .NET/C# 运行时（{evidenceText}）；游戏脚本位于 CoreCLR 托管堆而非 GDScriptInstance（{ex.Message}）";
            return new(Pid, StartTicks, dotNetStatus, EngineLabel,
                "Godot 4 (.NET / C#) 运行时诊断", [],
                budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, true,
                LockStatus: experimentLocks.Status, GenericReadOnly: true);
        }
        if (cursor >= table.Maximum) cursor = 0;
        string Identity(ulong id) => $"{StartTicks}:godot4:{id}";
        // Bounded inventory, replace stale objects before adding new ones. No persistent page cache.
        foreach (var old in objects.Values.Take(1024).ToArray())
            if (!reader.Live(table, old.Id, old.Address)) objects.Remove(old.Id);
        if (engineSingleton != null && !reader.Live(table, engineSingleton.Id, engineSingleton.Address))
            engineSingleton = null;
        // Unfiltered discovery is an overview, not a complete instance list.
        // Repeated resources must not consume the entire inventory before later
        // scripts are visited. Narrow queries and exact IDs remain unrestricted
        // by this per-script overview limit (still bounded by the global cap).
        var scriptCounts = objects.Values.GroupBy(o => o.ScriptPath, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        // Rejected candidates do not change the inventory. Reuse its least
        // preferred entry and each script's tail within this discovery pass.
        var newestByPath = new Dictionary<string, Godot4Object>(StringComparer.Ordinal);
        Godot4Object? leastPreferred = null;
        void RemoveRetained(Godot4Object item)
        {
            objects.Remove(item.Id);
            scriptCounts[item.ScriptPath]--;
            newestByPath.Remove(item.ScriptPath);
            leastPreferred = null;
        }
        bool exactObject = ulong.TryParse(query, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong requestedId);
        bool exactLive = false;
        if (exactObject)
        {
            uint slot = (uint)(requestedId & 0xffffff);
            if (slot < table.Maximum)
            {
                var entry = reader.Slots(table, slot, 1).SingleOrDefault();
                exactLive = entry.Id == requestedId && reader.Live(table, entry.Id, entry.Object);
                var record = entry.Id == requestedId ? reader.Inspect(table, entry.Id, entry.Object) : null;
                if (record != null) objects[record.Id] = record;
            }
        }
        // Metadata acquisition has its own module-section limit. Keep its one-time
        // traversal outside the short ObjectDB slot scan budget.
        if (!exactObject) reader.DiscoverNativeClasses();
        var parentLayout = rankLive ? GetParentLayout(reader, budget) : null;
        if (rankLive && parentLayout == null) directChildren.Clear();
        else if (parentLayout != null) actorChildren.Clear();
        bool incrementChildren = parentLayout != null && directChildren.CanObserve(table, parentLayout);
        var scan = DiscoveryPlan.Budget(sweeps == 0);
        long startBytes = budget.Bytes;
        double startTime = budget.Watch.Elapsed.TotalSeconds;
        bool WithinDiscoveryBudget() => budget.Bytes - startBytes < scan.Bytes
            && budget.Watch.Elapsed.TotalSeconds - startTime < scan.Seconds;
        int calibrationTries = 0;
        int initialSweep = sweeps;
        int? initialStride = layout.Stride;
        if (!exactObject)
        {
            uint scanEnd = cursor + Math.Min(scan.Slots, table.Maximum - cursor);
            try
            {
                budget.ReadWithin(scan.Bytes, scan.Seconds, () =>
                {
                    while (cursor < scanEnd && WithinDiscoveryBudget())
                    {
                        uint blockEnd = cursor + Math.Min(scan.Block, scanEnd - cursor);
                        foreach (var entry in reader.Slots(table, cursor, blockEnd - cursor))
                        {
                            // Retain the first unfinished slot when the scoped time or read budget expires.
                            cursor = (uint)(entry.Id & 0xffffff);
                            ConsiderSlot(entry);
                            cursor++;
                        }
                        cursor = blockEnd;
                    }
                    return true;
                });
            }
            catch (TimeoutException)
            {
                // Resume discovery from this cursor on the next poll.
            }
            if (cursor >= table.Maximum)
            {
                cursor = 0;
                sweeps++;
            }
        }
        void ConsiderSlot((ulong Id, ulong Object) entry)
        {
            if (incrementChildren) directChildren.Observe(reader, entry, CouldBeNode);
            if (objects.TryGetValue(entry.Id, out var known))
            {
                if (known.ScriptPath == "native://Engine") engineSingleton ??= known;
                if (rankLive && parentLayout == null) ObserveActorCandidate(known);
                return;
            }
            if (query.Length > 0 && objects.Count >= 1024) return;
            var record = reader.Inspect(table, entry.Id, entry.Object);
            if (record == null) return;
            if (record.ScriptPath == "native://Engine") engineSingleton ??= record;
            ObserveDevelopmentObject(record);
            if (rankLive && parentLayout == null) ObserveActorCandidate(record);
            if (record.InstanceOffset >= 0 && layout.Stride == null && calibrationTries++ < 16) reader.Fields(table, record);
            if (!Matches(record)) return;

            int instances = scriptCounts.GetValueOrDefault(record.ScriptPath);
            if (query.Length == 0 && instances >= 4)
            {
                // Keep a bounded oldest-ID sample even when earlier slots are reused.
                if (!newestByPath.TryGetValue(record.ScriptPath, out var newest))
                    newestByPath[record.ScriptPath] = newest = objects.Values
                        .Where(o => o.ScriptPath == record.ScriptPath).MaxBy(o => o.Id)!;
                if (record.Id >= newest.Id) return;
                RemoveRetained(newest);
            }
            if (objects.Count >= 1024)
            {
                var low = leastPreferred ??= objects.Values.MinBy(o => (InventoryPriority(o), ulong.MaxValue - o.Id))!;
                if (InventoryPriority(record).CompareTo(InventoryPriority(low)) <= 0) return;
                RemoveRetained(low);
            }
            objects[record.Id] = record;
            scriptCounts[record.ScriptPath] = scriptCounts.GetValueOrDefault(record.ScriptPath) + 1;
            newestByPath.Remove(record.ScriptPath);
            leastPreferred = null;
        }
        Dictionary<ulong, int> linked = [];
        (ulong Scene, ulong Actor) scene = default;
        IReadOnlyList<Godot4MemoryGuard>? sceneGuards = null;
        WalletOwner? wallet = null;
        rankPass++;
        if (query.Length == 0 && (rankLive || !experimentLocks.Status.Active))
        {
            foreach (var (id, sample) in liveSamples.ToArray())
                if (!objects.ContainsKey(id) || (!sample.Readable && (sweeps != initialSweep || layout.Stride != initialStride)))
                    liveSamples.Remove(id);
            SampleLiveRanks(reader, table, budget);
            linked = LinkedScores();
            if (rankLive)
            {
                scene = ReadSceneContext(reader, table, budget, out sceneGuards);
                wallet = ReadWalletOwner(reader, table);
                if (wallet is { } active && !liveSamples.ContainsKey(active.Profile.Id))
                    RecordLiveSample(active.Profile, reader.Fields(table, active.Profile, observeLayout: false));
            }
        }
        fieldEvidence.Prune(context => (context.Scene, context.Actor) == scene
            && (context.Owner == null || objects.GetValueOrDefault(context.Owner.Id) == context.Owner));
        string ContextClue(ulong id) => liveSamples.TryGetValue(id, out var sample) ? SceneClue(scene, id, sample.Clues) : "";
        int DevelopmentPriority(Godot4Object owner)
        {
            int priority = 0;
            if (rankLive) RankDevelopmentObject(owner, ref priority);
            return priority;
        }
        var matches = objects.Values.Where(Matches)
            .OrderByDescending(DevelopmentPriority)
            .ThenByDescending(o => rankLive && o.Id == scene.Scene && ContextClue(o.Id).Length > 0)
            .ThenByDescending(o => rankLive ? CandidateScore(o) + linked.GetValueOrDefault(o.Id)
                + (ContextClue(o.Id).Length > 0 ? 2 : 0) + (WalletClue(o.Id) ? 3 : 0) : 0)
            .ThenByDescending(o => rankLive && liveSamples.TryGetValue(o.Id, out var sample) && sample.Numbers.Count > 0)
            .ThenByDescending(o => rankLive && HasRecentChange(liveSamples.GetValueOrDefault(o.Id)))
            .ThenByDescending(o=>hints.Score(o.ScriptPath)).ThenByDescending(o=>rankLive ? OverviewPriority(o) : 0)
            .ThenBy(o => o.ScriptPath, StringComparer.Ordinal).ThenBy(o => o.Id).ToArray();
        var requested = request.ObjectIdentity.Length > 0 ? matches.FirstOrDefault(o => Identity(o.Id) == request.ObjectIdentity) : null;
        bool requestedUnverified = request.ObjectIdentity.Length > 0 && requested == null;
        var selected = requested ?? matches.FirstOrDefault();
        var selectedSample = selected != null ? ReadSelected(selected)
            : (Owner: null, Fields: Array.Empty<EngineAttribute>(), Direct: null, CoverageLimited: false);
        bool usedRankedBackup = false;
        if (allowRankedBackup && rankLive && request.ObjectIdentity.Length == 0 && selected != null
            && selectedSample.Fields.Count == 0 && !experimentLocks.Status.Active && fieldEvidence.Status?.Armed != true
            && request is { Rediscover: false, FieldObservation: null, ObservationBatch: null, ReadInventory: false, ChangeItemQuantity: null }
            && WithinDiscoveryBudget())
        {
            var backup = matches.FirstOrDefault(record => record.Id != selected.Id
                && liveSamples.TryGetValue(record.Id, out var sample) && sample.Owner == record && sample.Clues != LiveClues.None);
            if (backup != null)
            {
                // The rank only nominates one alternative. Expand its current fields and bind any editable cells afresh.
                try
                {
                    var fresh = ReadSelected(backup);
                    if (fresh.Owner != null && ReadLiveClues(fresh.Fields) != LiveClues.None)
                    {
                        selected = backup;
                        selectedSample = fresh;
                        usedRankedBackup = true;
                    }
                }
                catch (TimeoutException)
                {
                    // The completed primary read still describes an unavailable lead when there is no budget for another read.
                }
            }
        }
        (Godot4Object? Owner, IReadOnlyList<EngineAttribute> Fields, Dictionary<string, Godot4Storage>? Direct,
            bool CoverageLimited) ReadSelected(Godot4Object record)
        {
            var current = reader.Inspect(table, record.Id, record.Address);
            if (current == null)
            {
                if (record == requested) requestedUnverified = true;
                objects.Remove(record.Id);
                return (null, [], null, false);
            }
            objects[record.Id] = current;
            Dictionary<string, Godot4Storage>? direct = requestedUnverified ? null : new(StringComparer.Ordinal);
            bool coverageLimited = false;
            var fields = direct != null
                ? reader.ObservationFields(table, current, direct, out coverageLimited, observeLayout: true)
                : reader.Fields(table, current, expandDictionaries: true, directScalars: direct);
            RecordLiveSample(current, fields);
            return (current, fields, direct, coverageLimited);
        }
        // Show distinct script paths first; otherwise even a bounded inventory
        // can leave all later paths outside the 96-entry menu.
        var representatives = query.Length == 0
            ? matches.GroupBy(o => o.ScriptPath, StringComparer.Ordinal).Select(g => g.First()).ToArray()
            : [];
        var representedIds = representatives.Select(o => o.Id).ToHashSet();
        var visible = representatives.Concat(matches.Where(o => !representedIds.Contains(o.Id))).Take(96).ToList();
        if (usedRankedBackup && selected is {} backupSelection)
        {
            visible.Remove(backupSelection);
            visible.Insert(0, backupSelection);
            if (visible.Count > 96) visible.RemoveAt(96);
        }
        else if (selected != null && !visible.Contains(selected)) visible[^1] = selected;
        var players = new List<EnginePlayer>();
        foreach (var record in visible)
        {
            if (!objects.TryGetValue(record.Id, out var current)) continue;
            bool chosen = record == selected;
            // Candidate ranking answers what a value might mean. A verified
            // live scalar on the selected owner is independently editable.
            var direct = chosen ? selectedSample.Direct : null;
            IReadOnlyList<EngineAttribute> fields = chosen ? selectedSample.Fields : [];
            if (chosen && !requestedUnverified)
                fields = hints.DescribeFields(current.ScriptPath, fields, () => ReadScriptEvidence(source.ExecutablePath, current.ScriptPath));
            if (direct != null)
                foreach (var storage in direct.Values)
                    displayedScalars.Add(storage.Field.Name, DirectTarget(Identity(current.Id), current, storage,
                        wallet?.Profile == current && IsWalletScalar(storage.Field) ? wallet : null,
                        OwnsDirectScalar(scene, current) ? scene : default, sceneGuards));
            if (chosen && !requestedUnverified)
                DescribeDevelopmentObject(reader, current, rankLive && sweeps > 0, ref fields);
            string path = current.ScriptPath.Length > 160 ? current.ScriptPath[..157] + "…" : current.ScriptPath;
            string evidence = current.InstanceOffset==-1 ? "ObjectDB 身份、MSVC RTTI与ClassDB类别已核对；玩家归属待确认"
                : "ObjectDB 身份及脚本 owner 反向引用已核对；玩家归属待确认";
            if (rankLive && !requestedUnverified && liveSamples.TryGetValue(current.Id, out var sample)
                && DescribeLiveClues(sample.Clues) is { Length: > 0 } clues)
            {
                evidence += (chosen ? "；当前数值字段线索：" : "；轮巡数值字段线索：") + clues;
                if (sample.ScopedHealthPair) evidence += "；同一字典键前缀包含当前与最大生命线索";
                if (HasActorClue(current, sample)) evidence += "；脚本路径含玩家角色命名线索";
                if (ContextClue(current.Id) is { Length: > 0 } context) evidence += "；" + context;
                if (HasRecentChange(sample)) evidence += "；同对象同名同类型候选近期实读变化，触发事件待核对";
            }
            if (WalletClue(current.Id)) evidence += "；项目自动加载的单例指向当前玩家档案，余额候选";
            if (chosen && matches.Any(other => other.Id != current.Id && other.ScriptPath == current.ScriptPath))
                evidence += "；同一路径有多个对象，请在选定对象上核对对应变化";
            if (chosen && fields.Count == 0) evidence += "；成员布局尚未通过完整校验，未展示猜测值";
            IReadOnlyList<EngineCandidateField>? candidatePreview = null;
            if (!chosen && !requestedUnverified && liveSamples.TryGetValue(current.Id, out var previewSample)
                && previewSample.Numbers.Count > 0)
            {
                candidatePreview = previewSample.Numbers
                    .OrderByDescending(pair => ReadLiveClue(new(pair.Key, pair.Value.Raw, pair.Value.Type)) != LiveClues.None)
                    .ThenByDescending(pair => previewSample.Changed.ContainsKey(pair.Key))
                    .ThenByDescending(pair => pair.Value.Integer != 0 || pair.Value.Real != 0)
                    .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Take(8)
                    .Select(pair => new EngineCandidateField(pair.Key, pair.Value.Type, pair.Value.Raw))
                    .ToArray();
            }
            players.Add(new(Identity(record.Id), (int)(record.Id & 0xffffff), fields, $"{path} · 对象 {record.Id}", evidence, candidatePreview));
        }
        string status = $"Godot 4 属性发现：{objects.Count}/1024 个脚本/原生对象 · 本轮槽位 {cursor}/{table.Maximum} · 已轮巡 {sweeps} 次";
        if (!exactObject)
            status += $" · {DiscoveryPlan.Label} · {(initialSweep == 0 ? "首扫" : "后台巡检")}（{scan.Slots} 槽/轮，{scan.Block} 槽/块）";
        status += layout.Stride is {} stride ? $" · Variant {stride} 字节（跨脚本校验）" : " · Variant 布局逐对象核对中";
        if (query.Length == 0) status += " · 概览每脚本最多4个实例；菜单优先不同脚本，更多实例请缩小查询";
        status += " · " + native.Status;
        status += " · " + hints.Status;
        DescribeDevelopmentMode(ref status);
        if (requestedUnverified) status += " · 原选对象当前未通过核对；请重新选定对象后核对字段含义";
        if (usedRankedBackup) status += " · 首选复读未通过，已复读下一候选";
        if (objects.Count == 1024) status += " · 对象库存已达上限";
        if (matches.Length > 96) status += $" · 当前显示 96/{matches.Length} 项，请按脚本路径或对象编号筛选";
        if (rankLive && selected != null && request.ObjectIdentity.Length == 0)
            status += players.FirstOrDefault(p => p.Identity == Identity(selected.Id))?.Fields is { } sampled
                && ReadLiveClues(sampled) != LiveClues.None
                ? " · 当前首选有数值线索，归属待核对"
                : " · 当前首选尚未确认核心数值线索，仍可浏览原始字段";
        if (players.Count == 0) status += query.Length > 0 ? " · 尚无匹配对象" : " · 暂未发现支持的脚本/原生对象";
        if (exactObject && players.Count == 0) status += exactLive
            ? " · 对象仍存活，但脚本/原生布局尚未支持；不是对象不存在"
            : " · 对象身份未通过当前 ObjectDB 校验，可能已释放或编号失效";
        if (!exactObject && players.Count == 0 && sweeps == 0) status += " · 发现尚未轮巡完毕，不能判定目标不存在";
        if (exactObject) status += " · 仅核对指定对象，未遍历全部对象";
        EnginePlayer? related = null;
        ReadDevelopmentActor(reader, query.Length == 0 && sweeps > 0, ref related);
        if(related!=null){players.Insert(0,related);status+=$" · 同根角色汇总：{related.Fields.Count(f=>f.CanTrialWrite)} 项可应用";}
        else
        {
            if (HasDevelopmentActor) status += " · 关联角色汇总暂不可用，可查看或应用所选对象的直接成员";
            if (!DirectLocksEnabled && experimentLocks.Status.Active)
                experimentLocks.Stop("关联角色无法再次确认，实验锁定已停止");
        }
        string activeIdentity = request.ObjectIdentity.Length > 0 ? request.ObjectIdentity
            : related?.Identity ?? (selected == null ? "" : Identity(selected.Id));
        fieldEvidence.Select(activeIdentity);
        if (related == null) fieldEvidence.Prune(context => context.Owner != null);
        else fieldEvidence.Prune(context => context.Owner != null || context.Identity == related.Identity);
        if (request.FieldObservation is {} observation && observation.Identity != activeIdentity)
            fieldEvidence.Observe(observation, null, []);
        for (int i = 0; i < players.Count; i++)
        {
            var player = players[i];
            if (player.Fields.Count == 0) continue;
            bool raw = player != related;
            var owner = raw && selected != null ? objects.GetValueOrDefault(selected.Id) : null;
            var context = new Godot4FieldEvidence.Context(player.Identity, owner, scene.Scene, scene.Actor);
            var command = player.Identity == activeIdentity && request.FieldObservation?.Identity == activeIdentity
                ? request.FieldObservation : null;
            IReadOnlyDictionary<string, string>? bindings = null;
            if (raw && (command != null || fieldEvidence.HasHistory(context)))
                bindings = owner != null && selectedSample.Direct is {} direct
                    ? direct.ToDictionary(pair => pair.Key, pair => ObservationBinding(owner, pair.Value), StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);
            bool coverageLimited = raw && selectedSample.CoverageLimited;
            fieldEvidence.Refresh(context, player.Fields, bindings, coverageLimited);
            if (command != null)
            {
                if (experimentLocks.Status.Active) fieldEvidence.InvalidatePending("请先解除锁定，再记录游玩变化。");
                else fieldEvidence.Observe(command, context, player.Fields, coverageLimited, bindings);
            }
            players[i] = player with {Fields = RankFields(player.Fields, context, raw && owner != null
                ? liveSamples.GetValueOrDefault(owner.Id) : null, raw, bindings)};
        }
        if (request.FieldObservation is {} unavailable && !players.Any(p => p.Identity == unavailable.Identity && p.Fields.Count > 0))
            fieldEvidence.Observe(unavailable, null, []);
        if (rankLive && !requestedUnverified
            && request is { FieldObservation: null, ObservationBatch: null }
            && selectedSample.Owner is { } overviewOwner)
        {
            int index = players.FindIndex(player => player.Identity == Identity(overviewOwner.Id));
            if (index >= 0)
            {
                var player = players[index];
                var vitals = ReadLinkedPlayerFields(reader, table, budget, overviewOwner, player.Fields, scene, sceneGuards,
                    parentLayout, out string progress);
                if (progress.Length > 0) status += " · " + progress;
                if (vitals.Count > 0)
                    players[index] = player with { Fields = [.. vitals, .. player.Fields] };
            }
        }
        if (query.Length == 0 && !requestedUnverified
            && request is { FieldObservation: null, ObservationBatch: null }
            && engineSingleton is { } liveEngine
            && selectedSample.Owner is { } activeOwner
            && !displayedScalars.ContainsKey("engine.TimeScale"))
        {
            int index = players.FindIndex(player => player.Identity == Identity(activeOwner.Id));
            if (index >= 0 && reader.NativeEngineTimeScale(table, liveEngine, out var engineGuards) is { } scaleStorage)
            {
                var player = players[index];
                var scaleTarget = EngineTimeScaleTarget(player.Identity, liveEngine, scaleStorage, engineGuards);
                displayedScalars["engine.TimeScale"] = scaleTarget;
                players[index] = player with { Fields = [scaleTarget.Storage.Field, .. player.Fields] };
            }
        }
        if (isDotNet)
        {
            string evidenceText = dotNetVariant!.Evidence.Count > 0
                ? string.Join(", ", dotNetVariant.Evidence.Take(4))
                : "CoreCLR / GodotSharp";
            status += $" · Godot 4 (.NET / C#) 运行时（{evidenceText}）；C# 游戏状态位于 CoreCLR 托管堆而非 GDScriptInstance";
        }
        if (query.Length == 0)
            status += $" · 已抽样 {liveSamples.Count}/{objects.Count} 个对象、{liveSamples.Values.Sum(sample=>sample.Numbers.Count)} 个数值；当前列表展示所选对象";
        return new(Pid, StartTicks, status, EngineLabel,
            "ObjectDB 对象、字段及现场变化逐项核对", players,
            budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, true, LockStatus:experimentLocks.Status, GenericReadOnly: true,
            SingleTrialAvailable:related!=null || displayedScalars.Count>0 || players.Any(p => p.Fields.Any(f => f.CanTrialWrite)),
            ExperimentalLockAvailable:related!=null || DirectLocksEnabled
                && (displayedScalars.Values.Any(IsDirect) || experimentLocks.Status.Active),
            Discovery:new(cursor,table.Maximum,sweeps,objects.Count,exactObject), FieldObservation:fieldEvidence.Status);

        bool WalletClue(ulong id) => wallet?.Profile.Id == id && liveSamples.TryGetValue(id, out var sample)
            && sample.Clues.HasFlag(LiveClues.Money);
    }

    Godot4VariantInfo? ResolveDotNetVariant(IMemorySource source)
    {
        if (detectedDotNetVariant != null) return detectedDotNetVariant;
        var moduleNames = source.Modules.Select(m => m.Name);
        var detected = Godot4Profile.DetectVariant(source.ExecutablePath, moduleNames, profile.Pack);
        if (detected.Variant == Godot4RuntimeVariant.DotNet)
        {
            detectedDotNetVariant = detected;
            return detected;
        }
        if (profile.IsDotNet)
        {
            detectedDotNetVariant = profile.VariantInfo ?? new(Godot4RuntimeVariant.DotNet, "Godot 4 (.NET / C#)", []);
            return detectedDotNetVariant;
        }
        return null;
    }

    int OverviewPriority(Godot4Object record)
        => record.InstanceOffset >= 0 ? 2 : native.IsNode(record.ScriptPath["native://".Length..]) ? 1 : 0;

    int AutoloadPriority(Godot4Object record) => profile.AutoloadScripts.Contains(record.ScriptPath)
        || profile.AutoloadSceneRoots.Contains(record.ScriptPath) ? 3 : 0;

    int CandidateScore(Godot4Object record)
    {
        if (!liveSamples.TryGetValue(record.Id, out var sample)) return 0;
        int score = LiveScore(sample.Clues) + (sample.ScopedHealthPair ? 1 : 0);
        return score + (HasActorClue(record, sample) ? 1 : 0);
    }

    static bool HasActorClue(Godot4Object record, FieldSample sample)
        => (sample.Clues & (LiveClues.Health | LiveClues.Movement)) != 0 && HasActorName(record.ScriptPath);

    bool HasRecentChange(FieldSample? sample)
        => sample != null && sample.Changed.Any(pair => sample.Numbers.TryGetValue(pair.Key, out var value)
            && rankPass - pair.Value <= 2 && ReadLiveClue(new(pair.Key, value.Raw, value.Type)) != LiveClues.None);

    void SampleLiveRanks(Godot4Reader reader, Godot4Table currentTable, BoundedReader budget)
    {
        var sceneLeads = liveSamples.Values.SelectMany(sample => sample.References)
            .Where(reference => reference.Target != 0 && IsActiveScene(reference))
            .Select(reference => reference.Target).ToHashSet();
        var pending = objects.Values.Where(record => !liveSamples.ContainsKey(record.Id))
            .GroupBy(record => record.ScriptPath, StringComparer.Ordinal)
            .SelectMany(group => group.OrderBy(o => o.Id).Select((record, index) => (record, index)))
            .OrderBy(item => item.index).ThenByDescending(item => sceneLeads.Contains(item.record.Id))
            .ThenByDescending(item => InventoryRank(item.record))
            .ThenBy(item => item.record.Id).Select(item => item.record).ToArray();
        int InventoryRank(Godot4Object record) => hints.Score(record.ScriptPath) * 4 + OverviewPriority(record)
            + AutoloadPriority(record);
        var sampledPaths = liveSamples.Values.Select(sample => sample.Owner.ScriptPath).ToHashSet(StringComparer.Ordinal);
        var representatives = pending.Where(record => sampledPaths.Add(record.ScriptPath)).ToArray();
        var representativeIds = representatives.Select(record => record.Id).ToHashSet();
        Godot4Object[] stale = sweeps == 0 ? [] : objects.Values
            .Where(record => liveSamples.TryGetValue(record.Id, out var sample)
                && (sample.Numbers.Count > 0 || sample.References.Any(reference => IsSceneReference(reference) || IsActorReference(reference)))
                && sample.ObservedAt < rankPass)
            .OrderBy(record => liveSamples[record.Id].ObservedAt).ThenByDescending(CandidateScore)
            .ThenBy(record => record.Id).ToArray();
        var sceneAnchor = stale.FirstOrDefault(record => liveSamples[record.Id].References.Any(IsSceneReference));
        var refresh = (sceneAnchor == null ? stale.AsEnumerable() : stale.Prepend(sceneAnchor).DistinctBy(record => record.Id)).Take(2);
        var limits = DiscoveryPlan.RankBudget(representatives.Length > 0);
        long startBytes = budget.Bytes;
        double startTime = budget.Watch.Elapsed.TotalSeconds;
        try
        {
            budget.ReadWithin(limits.Bytes, limits.Seconds, () =>
            {
                // Give new script paths one sample each before spending the budget on duplicate instances.
                foreach (var record in representatives.Concat(refresh)
                    .Concat(pending.Where(record => !representativeIds.Contains(record.Id))).Take(limits.Samples))
                {
                    if (budget.Bytes - startBytes >= limits.Bytes
                        || budget.Watch.Elapsed.TotalSeconds - startTime >= limits.Seconds) break;
                    RecordLiveSample(record, reader.Fields(currentTable, record, observeLayout: false, expandDictionaries: true));
                }
                return true;
            });
        }
        catch (TimeoutException)
        {
            // Results recorded earlier in this pass are still usable. Try the first interrupted object next time.
        }
    }

    void RecordLiveSample(Godot4Object owner, IReadOnlyList<EngineAttribute> fields)
    {
        ulong objectId = owner.Id;
        var references = ReadReferences(owner, fields);
        var numbers = Godot4FieldEvidence.Read(fields);
        var changed = new Dictionary<string, int>(StringComparer.Ordinal);
        if (liveSamples.TryGetValue(objectId, out var prior) && prior.Owner == owner)
        {
            foreach (var (name, value) in numbers)
            {
                if (!prior.Numbers.TryGetValue(name, out var old) || old.Type != value.Type) continue;
                if (old.Raw != value.Raw) changed[name] = rankPass;
                else if (prior.Changed.TryGetValue(name, out int when) && rankPass - when <= 3) changed[name] = when;
            }
        }
        liveSamples[objectId] = new(owner, ReadLiveClues(fields), references, fields.Count > 0,
            ReadHealthPairs(fields), numbers, changed, rankPass);
    }

    Dictionary<ulong, int> LinkedScores()
    {
        var scores = new Dictionary<ulong, int>();
        foreach (var (id, sample) in liveSamples)
        {
            if (sample.Clues == LiveClues.None) continue;
            foreach (var (_, reference) in sample.References)
            {
                if (!liveSamples.TryGetValue(reference, out var other) || other.Clues == LiveClues.None) continue;
                var combined = sample.Clues | other.Clues;
                if (combined == sample.Clues || combined == other.Clues) continue;
                // A sampled reference connects complementary signals. It cannot confirm ownership.
                scores[id] = 1;
                scores[reference] = 1;
            }
        }
        return scores;
    }

    static LiveReference Reference(EngineAttribute field)
        => new(field.Name.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant(),
            ulong.TryParse(field.ReferenceObjectId, out ulong id) ? id : 0);

    static LiveReference[] ReadReferences(Godot4Object owner, IReadOnlyList<EngineAttribute> fields)
        => fields.Where(f => f.Type is "Object" or "Nil")
            .Select(Reference)
            .Where(reference => reference.Target != owner.Id && (reference.Target != 0 || IsSceneReference(reference)
                || IsActorReference(reference))).Distinct().ToArray();

    static LiveReference[] ReadGuardedReferences(Godot4Reader reader, Godot4Table table, Godot4Object owner,
        Func<LiveReference, bool> match, List<Godot4MemoryGuard> guards)
    {
        bool Matches(EngineAttribute field) => field.Type is ("Object" or "Nil") && match(Reference(field));
        var cells = new Dictionary<string, Godot4MemoryGuard>(StringComparer.Ordinal);
        var ownerGuards = new List<Godot4MemoryGuard>();
        var fields = reader.FieldsWithReferenceGuards(table, owner, Matches, cells, ownerGuards);
        var candidates = fields.Where(Matches).ToArray();
        if (candidates.Length == 0 || candidates.Any(field => !cells.ContainsKey(field.Name))) return [];
        guards.AddRange(ownerGuards);
        guards.AddRange(candidates.Select(field => cells[field.Name]));
        return ReadReferences(owner, candidates);
    }

    static bool IsActiveScene(LiveReference reference) => reference.Name is "currentscene" or "activescene" or "currentworld" or "activeworld";
    static bool IsSceneReference(LiveReference reference) => IsActiveScene(reference) || reference.Name == "world";
    static bool IsActorReference(LiveReference reference) => reference.Name is "player" or "localplayer" or "playercharacter" or "controlledcharacter";

    static bool IsProfileReference(LiveReference reference) => reference.Name is "playersave" or "playerprofile" or "playerdata"
        or "currentplayersave" or "currentplayerprofile" or "currentplayerdata" or "activeplayerprofile"
        or "playerwallet" or "wallet" or "currentwallet" or "activewallet";

    WalletOwner? ReadWalletOwner(Godot4Reader reader, Godot4Table currentTable)
    {
        if (sweeps == 0 || profile.AutoloadScripts.Count == 0) return null;
        var anchors = liveSamples.Values.Where(sample => profile.AutoloadScripts.Contains(sample.Owner.ScriptPath)
            && sample.References.Any(IsProfileReference)).OrderBy(sample => sample.Owner.Id).Take(9).ToArray();
        if (anchors.Length is 0 or > 8) return null;
        var guards = new List<Godot4MemoryGuard>();
        WalletOwner? result = null;
        foreach (var anchor in anchors)
        {
            var singleton = anchor.Owner;
            if (objects.Values.Count(o => o.ScriptPath == singleton.ScriptPath) != 1
                || reader.ById(currentTable, singleton.Id) != singleton) return null;
            var references = ReadGuardedReferences(reader, currentTable, singleton, IsProfileReference, guards);
            if (references.Length != 1) return null;
            var reference = references[0];
            var wallet = reader.ById(currentTable, reference.Target);
            if (wallet == null || wallet.InstanceOffset < 0 || (result != null && result.Profile != wallet)) return null;
            result ??= new(singleton, reference, wallet, guards);
        }
        if (result != null && (objects.ContainsKey(result.Profile.Id) || objects.Count < 1024))
        {
            objects[result.Profile.Id] = result.Profile;
            return result;
        }
        return null;
    }

    (ulong Scene, ulong Actor) ReadSceneContext(Godot4Reader reader, Godot4Table currentTable, BoundedReader budget,
        out IReadOnlyList<Godot4MemoryGuard>? sceneGuards)
    {
        sceneGuards = null;
        var anchors = liveSamples.Values.Where(sample => sample.References.Any(reference => reference.Target != 0
            && IsActiveScene(reference))).OrderBy(sample => sample.Owner.Id).Take(5).ToArray();
        if (anchors.Length is 0 or > 4) return default;
        var targets = anchors.SelectMany(sample => sample.References.Where(IsActiveScene))
            .Select(reference => reference.Target).Distinct().Take(2).ToArray();
        if (targets.Length != 1 || !liveSamples.TryGetValue(targets[0], out var world)) return default;
        ulong scene = targets[0];
        var actorCandidates = world.References.Where(IsActorReference).Select(reference => reference.Target).Distinct().Take(2).ToArray();
        if (actorCandidates.Length != 1 || !objects.ContainsKey(actorCandidates[0])) return default;
        ulong actor = actorCandidates[0];
        var authority = anchors.Where(sample => sample.Owner.Id != actor).MinBy(sample => sample.Owner.Id);
        if (authority == null) return default;
        var corroborator = liveSamples.Values.Where(sample => sample.Owner.Id != authority.Owner.Id
            && sample.Owner.Id != scene && sample.Owner.Id != actor
            && sample.References.Any(reference => IsSceneReference(reference) && reference.Target == scene))
            .MinBy(sample => sample.Owner.Id);
        if (corroborator == null) return default;
        long beforeBytes = budget.Bytes;
        double beforeMs = budget.Watch.Elapsed.TotalMilliseconds;
        var guards = new List<Godot4MemoryGuard>();
        bool PointsTo(FieldSample sample, Func<LiveReference, bool> match, ulong target) =>
            budget.Bytes - beforeBytes < 128 * 1024 && budget.Watch.Elapsed.TotalMilliseconds - beforeMs < 60
            && objects.GetValueOrDefault(sample.Owner.Id) == sample.Owner
            && ReadGuardedReferences(reader, currentTable, sample.Owner, match, guards)
                .Select(reference => reference.Target).Distinct().SequenceEqual([target]);
        if (!anchors.All(sample => PointsTo(sample, IsActiveScene, scene))
            || !PointsTo(corroborator, IsSceneReference, scene)
            || !PointsTo(world, IsActorReference, actor))
            return default;
        var liveActor = objects[actor];
        if (!reader.Live(currentTable, actor, liveActor.Address)) return default;
        sceneGuards = guards;
        return (scene, actor);
    }

    static string SceneClue((ulong Scene, ulong Actor) context, ulong id, LiveClues clues)
        => id == context.Scene && (clues & (LiveClues.Money | LiveClues.Inventory)) != 0 ? "两处已读引用指向当前场景，场景内余额候选"
        : id == context.Actor && (clues & (LiveClues.Health | LiveClues.Maximum | LiveClues.Movement)) != 0
            ? "当前场景的角色引用已复读，角色属性候选" : "";

    IReadOnlyList<EngineAttribute> RankFields(IReadOnlyList<EngineAttribute> fields, Godot4FieldEvidence.Context context,
        FieldSample? sample, bool raw, IReadOnlyDictionary<string, string>? bindings)
    {
        var healthPairs = sample?.HealthPairs ?? ReadHealthPairs(fields);
        return fields.Select(field =>
        {
            if (field.Type is not ("Int32" or "Int64" or "Float32" or "Float64" or "Bool")) return field;
            var pin = raw ? displayedScalars.GetValueOrDefault(field.Name) : null;
            bool writable = pin != null && pin.Identity == context.Identity;
            bool specializedWrite = writable && !IsDirect(pin!);
            if (specializedWrite) field = pin!.Storage.Field;
            var clue = ReadLiveClue(field);
            var (count, guess) = fieldEvidence.Match(context, field, Godot4FieldEvidence.BindingFor(bindings, field.Name));
            const string UnknownKeyPrefix = "待判断 · ";
            bool placeholder = field.Label == "待判断" || field.Label.StartsWith(UnknownKeyPrefix, StringComparison.Ordinal);
            bool hasLabel = !string.IsNullOrWhiteSpace(field.Label) && !placeholder && field.Label != field.Name;
            string keySuffix = field.Label.StartsWith(UnknownKeyPrefix, StringComparison.Ordinal) ? field.Label["待判断".Length..] : "";
            bool owned = context.Owner != null && OwnsDirectScalar((context.Scene, context.Actor), context.Owner);
            bool paired = healthPairs.Contains(field.Name);
            bool changed = sample != null && sample.Changed.TryGetValue(field.Name, out int when) && rankPass - when <= 2;
            int rank = 1 + (changed ? 1 : 0) + (clue != LiveClues.None ? 3 : 0) + (paired ? 2 : 0)
                + (owned ? 2 : 0) + (count == 1 ? 1 : count >= 2 ? 7 : 0) + (!raw && hasLabel ? 14 : 0);
            var evidence = new List<string>();
            if (writable && !specializedWrite) evidence.Add(IsWalletTarget(pin!)
                ? "当前玩家档案引用与余额存储已核对 · 可应用"
                : "当前对象、字段类型与实际存储已核对 · 可应用");
            if (field.Note.Length > 0) evidence.Add(field.Note);
            if (clue != LiveClues.None) evidence.Add("字段名线索：" + DescribeLiveClues(clue));
            if (paired) evidence.Add("同一字段范围有当前／最大生命线索");
            if (owned && !writable) evidence.Add("对象属于当前角色／场景，字段存储待核对");
            if (changed) evidence.Add("近期实读变化");
            if (count > 0) evidence.Add($"{count} 次标记事件与此字段的变化方向相符");
            string label = !raw && hasLabel ? field.Label : count >= 2 ? "推测：" + guess + keySuffix
                : hasLabel ? field.Label : clue != LiveClues.None ? "推测：" + DescribeLiveClues(clue) + keySuffix : field.Label;
            bool handled = false;
            AdjustDevelopmentField(ref field, ref handled, writable, specializedWrite);
            if (handled) return field;
            if (raw && writable && !specializedWrite && context.Owner is { InstanceOffset: >= 0 }
                && field.Type != "Bool" && !field.Name.Contains('[') && ReadLiveNumber(field) is >= 0)
            {
                var description = Godot4LinkedFieldNames.Describe(field.Name);
                if (description.Group == "核心状态")
                {
                    field = field with { Group = description.Group };
                    label = clue == LiveClues.None && !hasLabel && count < 2 ? description.Label(null) : label;
                }
            }
            return field with {EvidenceRank = Math.Max(rank, field.EvidenceRank), Label = label, Note = string.Join(" · ", evidence),
                CanTrialWrite = field.CanTrialWrite || writable, EditScope = writable && !specializedWrite ? "直接成员" : field.EditScope,
                StorageBinding = writable ? Godot4Trial.StorageBinding(pin!) : null,
                WriteUnavailableReason = writable ? "" : raw && field.WriteUnavailableReason.Length == 0 && !field.CanTrialWrite
                    ? "当前未能唯一定位存储" : field.WriteUnavailableReason};
        }).OrderByDescending(f => f.EvidenceRank).ToArray();
    }

    static bool OwnsDirectScalar((ulong Scene, ulong Actor) scene, Godot4Object owner)
        => owner.InstanceOffset >= 0 && scene.Scene != 0 && scene.Actor != 0
            && (owner.Id == scene.Actor || owner.Id == scene.Scene);

    static bool IsLiveTimerField(EngineAttribute field) =>
        field.Name.Contains("time", StringComparison.OrdinalIgnoreCase)
        || field.Name.Contains("timer", StringComparison.OrdinalIgnoreCase)
        || field.Name.Contains("cooldown", StringComparison.OrdinalIgnoreCase)
        || field.Name.Contains("duration", StringComparison.OrdinalIgnoreCase);

    static bool IsDirect(Godot4TrialTarget target) => target.Fingerprint.StartsWith("direct:", StringComparison.Ordinal);
    static bool IsWalletTarget(Godot4TrialTarget target) => target.Fingerprint.StartsWith("direct:wallet:", StringComparison.Ordinal);
    static bool IsSceneTarget(Godot4TrialTarget target) => target.Fingerprint.StartsWith("direct:scene:", StringComparison.Ordinal);
    static bool IsWalletScalar(EngineAttribute field) => !field.Name.Contains('[') && ReadLiveClue(field) == LiveClues.Money;

    static bool SameStorageOwner(Godot4Object owner, Godot4Object? fresh) => fresh != null && fresh.Id == owner.Id
        && fresh.Address == owner.Address && fresh.InstanceOffset == owner.InstanceOffset && fresh.ScriptId == owner.ScriptId
        && (owner.InstanceOffset >= 0 || owner.ScriptPath == fresh.ScriptPath);

    static Godot4TrialTarget DirectTarget(string identity, Godot4Object owner, Godot4Storage storage, WalletOwner? wallet = null,
        (ulong Scene, ulong Actor) scene = default, IReadOnlyList<Godot4MemoryGuard>? sceneGuards = null)
    {
        var (min, max) = storage.Field.Type switch
        {
            "Bool" => (0d, 1d),
            "Int32" => ((double)int.MinValue, int.MaxValue),
            "Int64" => ((double)long.MinValue, long.MaxValue),
            "Float32" => ((double)-float.MaxValue, float.MaxValue),
            _ => (-double.MaxValue, double.MaxValue)
        };
        string cls = owner.InstanceOffset < 0 ? owner.ScriptPath : "";
        var root = wallet != null ? $"wallet:{wallet.Singleton.Id}:{wallet.Singleton.Address}:{wallet.Singleton.ScriptId}:{wallet.Reference.Name}:"
            : scene.Scene != 0 ? $"scene:{scene.Scene}:{scene.Actor}:" : "";
        var guards = wallet?.Guards ?? (scene.Scene != 0 ? sceneGuards : null);
        if (guards != null)
            storage = storage with { ContextGuards = [..storage.ContextGuards ?? [], ..guards] };
        var target = new Godot4TrialTarget(identity, $"direct:{root}{owner.Id}:{owner.Address}:{owner.InstanceOffset}:{owner.ScriptId}:{cls}",
            storage, min, max, storage.Field.Type is "Int32" or "Int64");
        return target with
        {
            Storage = storage with { Field = storage.Field with { StorageBinding = Godot4Trial.StorageBinding(target) } }
        };
    }

    string? ReadScriptEvidence(string executable, string path)
    {
        if (scriptEvidence.TryGetValue(path, out var prior) && prior == null) return null;
        var observed = Godot4ScriptContract.CurrentResourceDigest(executable, profile, path);
        if (prior != null && prior != observed) observed = null;
        // Once an observed script drifts, require a new probe session before using disk evidence again.
        if (prior != null || observed != null) scriptEvidence[path] = observed;
        return observed;
    }
    public EngineWriteResult Trial(IMemorySource source, BoundedReader budget, EngineRequest request)
        => Trial(source, budget, request, null);

    internal EngineWriteResult Trial(IMemorySource source, BoundedReader budget, EngineRequest request,
        Func<string, string, bool>? isSnapback)
    {
        RequireReadOnly(request with {Write=null});
        fieldEvidence.InvalidatePending("本次包含修改操作，已取消游玩变化对照。");
        if(request.Write==null || !request.Write.UserInitiated || request.Rediscover || table==null
            || request.ObjectFilter.Trim() != inventoryFilter || source.ProcessId!=Pid || source.StartTicks!=StartTicks)
            return new(false,false,"当前操作、进程或展示范围已变化；没有写入。");
        if (AntiCheatPreflight.HasLoadedModule(source.Modules)
            || (source is NativeMemorySource && AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules).Level != AntiCheatEvidenceLevel.NotObserved))
            return new(false, false, "检测到反作弊组件，写入不可用。");
        var reader=new Godot4Reader(budget,source.Modules[0],layout,native);table=reader.RefreshTable(table);
        var edit = request.Write;
        var shown = displayedScalars.GetValueOrDefault(edit.Field);
        if (shown?.Identity == edit.Identity && IsDirect(shown))
        {
            if (request.ObjectIdentity.Length > 0 && request.ObjectIdentity != edit.Identity)
                return new(false, false, "展示的对象已变化；没有写入。");
            if (experimentLocks.Conflicts(shown))
                return new(false, false, "请先解除重叠锁定，再应用目标值；没有写入。");
            experimentLocks.BeginTrial(edit);
            bool hasSnap = isSnapback?.Invoke(edit.Identity, edit.Field) == true;
            if (hasSnap)
            {
                shown = shown with
                {
                    Storage = shown.Storage with
                    {
                        Field = shown.Storage.Field with { LiveLockTarget = true, ObservedSnapback = true, RevertProne = true }
                    }
                };
            }
            Godot4TrialTarget? ResolveDirect() => ResolveDirectField(reader, budget, shown, isSnapback: isSnapback);
            Godot4TrialTarget? before;
            EngineWriteResult result;
            if (shown.Storage.Field.LiveLockTarget || (edit.PreparingLock && hasSnap))
            {
                result = edit.PreparingLock
                    ? Godot4Trial.PrepareLiveLock(source, StartTicks, shown, edit, ResolveDirect, out before)
                    : Godot4Trial.ApplyLiveFloat(source, StartTicks, shown, edit, ResolveDirect, out before);
            }
            else if (!edit.PreparingLock
                && (shown.Storage.Field.Type is "Float32" or "Float64" || IsLiveTimerField(shown.Storage.Field))
                && ResolveDirect() is { } fresh
                && !string.Equals(edit.ExpectedValue, fresh.Storage.Field.Value, StringComparison.Ordinal)
                && Godot4Trial.IsLiveTickDrift(edit.ExpectedValue, fresh.Storage.Field.Value, IsLiveTimerField(shown.Storage.Field)))
            {
                // Live script timers/floats (such as time_left) keep ticking while the user types;
                // verify ownership and guards, then take the freshest raw read before writing.
                var liveShown = shown with { Storage = shown.Storage with { Field = shown.Storage.Field with { LiveLockTarget = true } } };
                result = Godot4Trial.ApplyLiveFloat(source, StartTicks, liveShown, edit, ResolveDirect, out before);
            }
            else
            {
                before = ResolveDirect() ?? shown;
                result = Godot4Trial.Apply(source, StartTicks, shown, edit, ResolveDirect);
            }
            var checkedEdit = before == null ? edit : edit with { ExpectedValue = before.Storage.Field.Value };
            if (DirectLocksEnabled) experimentLocks.RecordTrial(checkedEdit, result, before ?? shown);
            return result;
        }
        EngineWriteResult? development = null;
        ApplyDevelopmentField(source, reader, request, ref development);
        return development ?? new(false, false, "请从已核对的对象字段手动应用；没有写入。");
    }

    bool TryFindDirectOwner(string identity, out Godot4Object owner)
    {
        owner = default!;
        return ulong.TryParse(identity.Split(':').Last(), out ulong id) && identity == $"{StartTicks}:godot4:{id}"
            && objects.TryGetValue(id, out owner!);
    }

    static Godot4TrialTarget EngineTimeScaleTarget(string identity, Godot4Object engine, Godot4Storage storage,
        IReadOnlyList<Godot4MemoryGuard> guards)
    {
        var guarded = storage with { ContextGuards = guards };
        var target = new Godot4TrialTarget(identity,
            $"direct:engine_timescale:{engine.Id}:{engine.Address}:{storage.Field.Type}",
            guarded, 0.001, 10000.0, false);
        return target with
        {
            Storage = guarded with
            {
                Field = storage.Field with { StorageBinding = Godot4Trial.StorageBinding(target) }
            }
        };
    }

    Godot4TrialTarget? ResolveDirectField(Godot4Reader reader, BoundedReader budget, Godot4TrialTarget pin, bool armed = false,
        Func<string, string, bool>? isSnapback = null)
    {
        if (table == null) return null;
        Godot4TrialTarget? WithSnapback(Godot4TrialTarget? target) =>
            target != null && isSnapback?.Invoke(pin.Identity, target.Storage.Field.Name) == true
                ? target with { Storage = target.Storage with { Field = target.Storage.Field with { LiveLockTarget = true, ObservedSnapback = true, RevertProne = true } } }
                : target;
        if (pin.Fingerprint.StartsWith("direct:engine_timescale:", StringComparison.Ordinal))
        {
            if (engineSingleton is not { } engine) return null;
            var freshEngine = reader.ById(table, engine.Id);
            if (!SameStorageOwner(engine, freshEngine)) return null;
            return reader.NativeEngineTimeScale(table, freshEngine!, out var guards) is { } scaleStorage
                ? WithSnapback(EngineTimeScaleTarget(pin.Identity, freshEngine!, scaleStorage, guards))
                : null;
        }
        if (pin.LinkedField is { } linked) return WithSnapback(ResolveLinkedField(reader, table, budget, pin, linked));
        if (!TryFindDirectOwner(pin.Identity, out var owner)) return null;
        var fresh = reader.ById(table, owner.Id);
        if (!SameStorageOwner(owner, fresh)) return null;
        var wallet = IsWalletTarget(pin) ? ReadWalletOwner(reader, table) : null;
        if (IsWalletTarget(pin) && !SameStorageOwner(owner, wallet?.Profile)) return null;
        IReadOnlyList<Godot4MemoryGuard>? sceneGuards = null;
        var scene = IsSceneTarget(pin) ? ReadSceneContext(reader, table, budget, out sceneGuards) : default;
        if (IsSceneTarget(pin) && !OwnsDirectScalar(scene, fresh!)) return null;
        string field = pin.Storage.Field.Name;
        var scalars = new Dictionary<string, Godot4Storage>(StringComparer.Ordinal);
        bool dictionary = field.Contains('[');
        if (armed && dictionary) reader.ReadArmedDictionaryFields(table, fresh!, scalars, pin.Storage);
        else reader.Fields(table, fresh!, observeLayout: false, expandDictionaries: dictionary, directScalars: scalars);
        return scalars.TryGetValue(field, out var storage)
            ? WithSnapback(DirectTarget(pin.Identity, fresh!, storage, wallet, scene, sceneGuards))
            : null;
    }
    public EngineLockStatus HandleLock(IMemorySource source,BoundedReader budget,EngineRequest request)
        => HandleLock(source, budget, request, null);

    internal EngineLockStatus HandleLock(IMemorySource source, BoundedReader budget, EngineRequest request,
        Func<string, string, bool>? isSnapback)
    {
        RequireReadOnly(request with {Lock=null});
        if(request.Lock==null)return experimentLocks.Status;
        if(request.Lock.Action is "enable" or "pulse")fieldEvidence.InvalidatePending("锁定期间的变化不计入游玩证据。");
        if(request.Lock.Action is "disable" or "remove")
            return experimentLocks.Handle(source,StartTicks,request.Lock,_=>null);
        if (request.Rediscover || table == null || request.ObjectFilter.Trim() != inventoryFilter
            || source.ProcessId != Pid || source.StartTicks != StartTicks)
            return experimentLocks.Stop("会话、版本或展示范围变化，未继续实验锁定");
        var reader=new Godot4Reader(budget,source.Modules[0],layout,native);table=reader.RefreshTable(table);
        return experimentLocks.HandlePinned(source, StartTicks, request.Lock, pin =>
        {
            if (IsDirect(pin)) return ResolveDirectField(reader, budget, pin, armed: request.Lock.Action == "pulse", isSnapback);
            Godot4TrialTarget? target = null;
            ResolveDevelopmentLock(source, reader, pin.Storage.Field.Name, ref target);
            return target;
        });
    }
}
