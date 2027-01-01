// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using CheatL.Core;
using static CheatL.GodotProbe.AdaptationHints;
using static CheatL.Core.EngineFieldNames;

namespace CheatL.GodotProbe;

public sealed partial class Godot4Session
{
    const int MaximumExpandedComponents = 48;
    const int MaximumSceneManagers = 8;
    const int MaximumComponentReferences = 16;
    const int MaximumReferenceAttempts = 48;
    const int MaximumPropertyObjectsPerComponent = 8;
    const int MaximumWrappersPerComponent = 64;
    const int MaximumCachedWrappers = (MaximumExpandedComponents + MaximumSceneManagers + 1) * MaximumWrappersPerComponent;
    readonly Godot4ActorChildren actorChildren = new();
    readonly Dictionary<(ulong ComponentId, string Member), (Godot4Object Object, Godot4Storage Storage)> projectedWrappers = [];
    (Godot4Table Table, Godot4Object Scene, Godot4Object Actor)? projectionBinding;

    sealed record LinkedReading(LinkedOwner Owner, string RawField, EngineAttribute Field,
        Godot4Storage? Storage, IReadOnlyList<Godot4MemoryGuard> Guards, LinkedWrapper? Wrapper = null, string? PropertyReference = null);
    sealed record LinkedWrapperDeclarations(LinkedOwner Owner, EngineAttribute[] Fields, IReadOnlyList<Godot4MemoryGuard> Guards);

    bool CouldBeNode(Godot4Object candidate)
        => candidate.InstanceOffset >= 0 || candidate.ScriptPath.StartsWith("native://", StringComparison.Ordinal)
            && native.IsNode(candidate.ScriptPath["native://".Length..]);

    void ObserveActorCandidate(Godot4Object record)
    {
        if (CouldBeNode(record)) actorChildren.Observe(record);
    }

    IReadOnlyList<EngineAttribute> ReadLinkedPlayerFields(Godot4Reader reader, Godot4Table table, BoundedReader budget,
        Godot4Object selected, IReadOnlyList<EngineAttribute> selectedFields, (ulong Scene, ulong Actor) context,
        IReadOnlyList<Godot4MemoryGuard>? sceneGuards, Godot4ParentLayout? parentLayout, out string progress)
    {
        progress = "";
        bool activeScene = context.Scene == selected.Id;
        if (context.Scene != 0 && !activeScene || !activeScene && (ReadLiveClues(selectedFields) & LiveClues.Experience) == 0)
            return [];

        var readings = new List<LinkedReading>();
        bool limited = false;
        bool componentCap = false;
        string progressText = "";
        try
        {
            var (projectionBytes, projectionSeconds) = DiscoveryPlan.ProjectionBudget();
            var actorReferenceGuards = new List<Godot4MemoryGuard>();
            var actor = budget.ReadWithin(projectionBytes, projectionSeconds, () =>
            {
                ulong actorId;
                if (activeScene)
                {
                    if (sceneGuards is not { Count: > 0 }) return null;
                    actorReferenceGuards.AddRange(sceneGuards);
                    actorId = context.Actor; // ReadSceneContext already captured the actor reference.
                }
                else
                    actorId = SingleReference(ReadGuardedReferences(reader, table, selected, IsActorReference,
                        actorReferenceGuards), IsActorReference);
                return actorId != 0 && reader.ById(table, actorId) is { } record && CouldBeNode(record)
                    && reader.CaptureLiveGuards(table, selected, actorReferenceGuards)
                    && reader.CaptureLiveGuards(table, record, actorReferenceGuards) ? record : null;
            });
            if (actor == null) return [];
            var currentBinding = (table, selected, actor);
            if (projectionBinding != currentBinding)
            {
                projectionBinding = currentBinding;
                projectedWrappers.Clear();
            }

            IReadOnlyList<Godot4Object> links;
            IReadOnlyList<NestedComponent> descendants = [];
            IReadOnlyList<Godot4Object> sceneChildren = [];
            if (parentLayout != null)
            {
                if (reader.ParentLayoutIsCurrent(parentLayout))
                    links = directChildren.Find(reader, table, budget, actor, selected, activeScene, parentLayout, DiscoveryPlan,
                        CouldBeNode, out progressText, out descendants, out sceneChildren);
                else
                {
                    directChildren.Clear();
                    progressText = "玩家组件：父指针元数据已变化，等待重新核对";
                    links = [];
                }
            }
            else
            {
                progressText = "玩家组件：直接父指针偏移未确认，沿用有界成员核对";
                links = budget.ReadWithin(128 * 1024, .08, () =>
                {
                    var verified = actorChildren.Find(actor.Id,
                        candidate => reader.Parent(table, candidate) is { } parent ? parent.Id
                            : reader.Live(table, candidate.Id, candidate.Address) ? 0UL : null,
                        budget.HasReadBudget);
                    limited = !budget.HasReadBudget();
                    return verified;
                });
            }

            // Idle queued nodes can exhaust exploration time. Start a dedicated
            // bounded projection window for the components verified this poll.
            budget.ReadWithin(projectionBytes, projectionSeconds, () =>
            {
                if (!reader.GuardsStillMatch(actorReferenceGuards)) return false;
                var owners = new List<LinkedOwner> { new(selected, actor, actor, LinkedRoute.Actor, null, activeScene) };
                owners.AddRange(links.Select(component => new LinkedOwner(selected, actor, component, LinkedRoute.Parent, null, activeScene)));
                owners.AddRange(descendants.Select(descendant => new LinkedOwner(selected, actor, descendant.Child,
                    LinkedRoute.Nested, null, activeScene, descendant.Parent)));
                if (activeScene)
                {
                    owners.AddRange(sceneChildren.Select(manager => new LinkedOwner(selected, actor, manager,
                        LinkedRoute.SceneParent, null, true)));
                    foreach (var reference in CandidateReferences(selected, selectedFields, IsSceneManagerName).Take(MaximumSceneManagers))
                        if (reference.Target != actor.Id && reader.ById(table, reference.Target) is { } manager
                            && CouldBeNode(manager) && !IsUtilityComponent(manager))
                            owners.Add(new(selected, actor, manager, LinkedRoute.SceneReference, reference.Name, true));
                }

                var uniqueOwners = owners.DistinctBy(owner => owner.Component.Id).ToArray();
                var scriptCounts = uniqueOwners.GroupBy(owner => owner.Component.ScriptPath, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
                // Always project distinct/singleton gameplay components first (health, weapons,
                // mover, main modifier, pickup, spawner) before repeated buff/effect swarms so
                // dozens of stacked buff children can never starve core components or wipe them
                // out on subsequent polls.
                var scheduled = uniqueOwners
                    .OrderBy(owner => scriptCounts[owner.Component.ScriptPath] > 2 ? 1 : 0)
                    .ThenBy(owner => LinkedComponentPriority(owner.Component))
                    .ThenBy(owner => owner.Component.Id).ToArray();
                var visited = new HashSet<ulong> { selected.Id };
                var expandedByScript = new Dictionary<string, int>(StringComparer.Ordinal);
                int expanded = 0, expandedManagers = 0, references = 0, referenceAttempts = 0;
                foreach (var owner in scheduled)
                {
                    if (!budget.HasReadBudget())
                    {
                        limited = true;
                        return false;
                    }
                    if (visited.Contains(owner.Component.Id)) continue;
                    if (owner.IsSceneManager ? expandedManagers >= MaximumSceneManagers
                        : owner.Route != LinkedRoute.Actor && expanded >= MaximumExpandedComponents)
                    {
                        componentCap = true;
                        continue;
                    }
                    string scriptPath = owner.Component.ScriptPath;
                    if (!owner.IsSceneManager && owner.Route != LinkedRoute.Actor
                        && scriptCounts.GetValueOrDefault(scriptPath) > 2
                        && expandedByScript.GetValueOrDefault(scriptPath) >= 2)
                        continue;
                    var storage = new Dictionary<string, Godot4Storage>(StringComparer.Ordinal);
                    var fields = reader.LinkedFields(table, owner.Component, storage);
                    if (CollectLinkedComponent(reader, table, budget, owner, actorReferenceGuards, readings, fields, storage))
                    {
                        visited.Add(owner.Component.Id);
                        if (owner.IsSceneManager) expandedManagers++;
                        else if (owner.Route != LinkedRoute.Actor)
                        {
                            expanded++;
                            expandedByScript[scriptPath] = expandedByScript.GetValueOrDefault(scriptPath) + 1;
                        }
                    }
                    if (owner.Route == LinkedRoute.Actor || owner.Route == LinkedRoute.Parent && owner.Component.InstanceOffset >= 0)
                        ExpandReferences(owner, fields);
                }

                void ExpandReferences(LinkedOwner origin, IReadOnlyList<EngineAttribute> fields)
                {
                    foreach (var reference in CandidateReferences(origin.Component, fields, IsComponentReference))
                    {
                        if (references >= MaximumComponentReferences || referenceAttempts >= MaximumReferenceAttempts
                            || expanded >= MaximumExpandedComponents) break;
                        if (reference.Target == actor.Id || visited.Contains(reference.Target)) continue;
                        referenceAttempts++;
                        if (reader.ById(table, reference.Target) is not { } child || !CouldBeNode(child)
                            || IsUtilityComponent(child)) continue;
                        bool fromActor = origin.Route == LinkedRoute.Actor;
                        var observedParent = reader.Parent(table, child);
                        bool ownedByActor = SameStorageOwner(actor, observedParent);
                        bool ownedByOrigin = SameStorageOwner(origin.Component, observedParent);
                        if (fromActor)
                        {
                            if (observedParent != null && !ownedByActor) continue;
                        }
                        else if (!ownedByOrigin && !ownedByActor) continue;
                        var link = ownedByActor ? LinkedRoute.Parent
                            : fromActor ? LinkedRoute.Reference : LinkedRoute.ChildReference;
                        var owner = new LinkedOwner(selected, actor, child, link,
                            link == LinkedRoute.Parent ? null : reference.Name, activeScene,
                            link == LinkedRoute.ChildReference ? origin.Component : null);
                        var storage = new Dictionary<string, Godot4Storage>(StringComparer.Ordinal);
                        var current = reader.LinkedFields(table, child, storage);
                        if (CollectLinkedComponent(reader, table, budget, owner, actorReferenceGuards, readings, current, storage))
                        {
                            visited.Add(child.Id);
                            references++;
                            expanded++;
                        }
                    }
                }

                if (readings.Count == 0)
                    progressText += (progressText.Length == 0 ? "玩家组件：" : " · ") + "尚无通过归属核对的标量";
                return true;
            });
        }
        catch (TimeoutException) { limited = true; }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            progressText = "玩家组件：部分对象暂未通过读取核对";
        }

        if (limited) progressText += (progressText.Length == 0 ? "玩家组件：" : " · ") + "本轮达到读取上限，后续轮询继续";
        if (componentCap) progressText += (progressText.Length == 0 ? "玩家组件：" : " · ") + "达到关联组件枚举上限";
        progress = progressText;
        return PublishLinkedReadings(readings, selectedFields);
    }

    bool CollectLinkedComponent(Godot4Reader reader, Godot4Table table, BoundedReader budget, LinkedOwner owner,
        IReadOnlyList<Godot4MemoryGuard> samePollActorGuards, List<LinkedReading> readings,
        IReadOnlyList<EngineAttribute> fields, Dictionary<string, Godot4Storage> direct)
    {
        bool scripted = owner.Component.InstanceOffset >= 0;
        EngineAttribute[] declarations = fields
            .Where(field => scripted ? IsScriptedWrapperReference(field) : field.Type == "NativeVariant(24)")
            .OrderByDescending(field => Godot4LinkedFieldNames.Describe(field.Name).Rank)
            .Take(MaximumWrappersPerComponent).ToArray();
        if (declarations.Length == 0 && !fields.Any(IsProjectedScalar)
            || ReadLinkedGuards(reader, table, budget, owner, samePollActorGuards) is not { } guards)
            return false;

        int b = readings.Count;
        foreach (var field in fields.Where(IsProjectedScalar))
            readings.Add(new(owner, field.Name, field, direct.GetValueOrDefault(field.Name), guards));
        if (declarations.Length > 0) ReadWrappedScalars(reader, table, new(owner, declarations, guards), readings);
        return readings.Count > b || declarations.Length > 0;
    }

    void ReadWrappedScalars(Godot4Reader reader, Godot4Table table, LinkedWrapperDeclarations declarations,
        List<LinkedReading> readings)
    {
        var component = declarations.Owner.Component;
        var propertyObjects = new HashSet<ulong>();
        int propertyAttempts = 0;
        if (component.InstanceOffset >= 0)
        {
            var original = declarations.Fields.ToDictionary(field => field.Name, field => field.ReferenceObjectId,
                StringComparer.Ordinal);
            var cells = new Dictionary<string, Godot4MemoryGuard>(StringComparer.Ordinal);
            var ownerGuards = new List<Godot4MemoryGuard>();
            var current = reader.FieldsWithReferenceGuards(table, component, field =>
                IsScriptedWrapperReference(field) && original.TryGetValue(field.Name, out string? observedId)
                && observedId == field.ReferenceObjectId, cells, ownerGuards)
                .Where(field => cells.ContainsKey(field.Name))
                .ToDictionary(field => field.Name, StringComparer.Ordinal);
            foreach (var sampled in declarations.Fields)
            {
                if (!current.TryGetValue(sampled.Name, out var field)) continue;
                var wrapper = GuardReferencedObject(reader, table, field, cells, ownerGuards, out var wrapperGuards);
                AddObjectFields(field.Name, wrapper, null, wrapperGuards);
            }
            return;
        }

        // Native wrappers are decoded from existing property metadata without executing a getter.
        foreach (var field in declarations.Fields)
        {
            string member = field.Name.TrimStart('_');
            if (member.Length == 0 || !char.IsAsciiLetter(member[0])
                || !member.All(character => char.IsAsciiLetterOrDigit(character) || character == '_')) continue;
            string getter = "get_" + char.ToUpperInvariant(member[0]) + member[1..];
            var wrapper = reader.RefProperty(table, component, getter, out var wrapperGuards);
            AddObjectFields(field.Name, wrapper, getter, wrapperGuards);
        }

        void AddObjectFields(string member, Godot4Object? obj, string? getter, IReadOnlyList<Godot4MemoryGuard> referenceGuards)
        {
            if (obj == null) return;
            if (IsNativeValueWrapper(obj))
            {
                AddWrappedScalar(member, obj, getter, referenceGuards);
                return;
            }
            if (propertyAttempts >= MaximumPropertyObjectsPerComponent || obj.Id == component.Id
                || obj.Id == declarations.Owner.Actor.Id || obj.Id == declarations.Owner.Overview.Id
                || !propertyObjects.Add(obj.Id)) return;
            propertyAttempts++;
            if (!reader.IsPropertyObject(table, obj)) return;

            // Reference reachability proves a source for observation, not exclusive ownership.
            // Do not expose storage, enable locking, or recursively follow any resource reference.
            var fields = reader.Fields(table, obj, observeLayout: false)
                .Where(IsProjectedScalar).ToArray();
            if (fields.Length == 0 || !reader.GuardsStillMatch(referenceGuards)
                || !reader.GuardsStillMatch(declarations.Guards) || !reader.Live(table, obj.Id, obj.Address)) return;
            var baseline = fields.SingleOrDefault(field => Normalize(field.Name) == "basevalue");
            var cache = fields.SingleOrDefault(field => Normalize(field.Name) == "cachedvalue");
            if (baseline != null && cache != null && baseline.Type == cache.Type && baseline.Type != "Bool")
            {
                var display = baseline with { Name = $"{member}.BaseAndTotal", ObservedTotalValue = cache.Value };
                readings.Add(new(declarations.Owner, member, display, null, [], PropertyReference: member));
            }
            foreach (var field in fields)
            {
                if (baseline != null && cache != null && baseline.Type == cache.Type && baseline.Type != "Bool"
                    && (field == baseline || field == cache)) continue;
                readings.Add(new(declarations.Owner, field.Name, field with { Name = $"{member}.{field.Name}" }, null, [],
                    PropertyReference: member));
            }
        }

        void AddWrappedScalar(string member, Godot4Object? wrapper, string? getter,
            IReadOnlyList<Godot4MemoryGuard> wrapperGuards)
        {
            if (!IsNativeValueWrapper(wrapper)) return;
            var key = (component.Id, member);
            Godot4Storage? storage = null;
            if (projectedWrappers.TryGetValue(key, out var prior) && SameStorageOwner(prior.Object, wrapper))
                storage = reader.RefreshProjectedWrapper(table, wrapper!, prior.Storage);
            if (storage == null)
            {
                projectedWrappers.Remove(key);
                storage = reader.ModifiedPair(table, wrapper!, captureGuards: true)
                    ?? reader.CachedCandidate(table, wrapper!, captureGuards: true);
            }
            if (storage == null) return;
            if (projectedWrappers.Count < MaximumCachedWrappers || projectedWrappers.ContainsKey(key))
                projectedWrappers[key] = (wrapper!, storage);
            string suffix = storage.PairedValue ? ".BaseAndTotal" : ".CachedValue";
            readings.Add(new(declarations.Owner, member, storage.Field with { Name = member + suffix }, storage,
                [..declarations.Guards, ..wrapperGuards], new LinkedWrapper(wrapper!, getter, storage.PairedValue)));
        }
    }

    IReadOnlyList<EngineAttribute> PublishLinkedReadings(List<LinkedReading> readings, IReadOnlyList<EngineAttribute> selectedFields)
    {
        var pairedFields = readings.Where(reading => reading.Wrapper?.Paired == true)
            .Select(reading => (reading.Owner.Component.Id,
                Godot4LinkedFieldNames.SemanticKey(reading.RawField, reading.Owner.Component.ScriptPath)))
            .ToHashSet();
        var named = readings.Select(reading =>
            {
                var description = Godot4LinkedFieldNames.Describe(reading.RawField, reading.Owner.Component.ScriptPath);
                int storageOrder = LinkedStorageOrder(reading);
                bool pairedSibling = pairedFields.Contains((reading.Owner.Component.Id,
                    Godot4LinkedFieldNames.SemanticKey(reading.RawField, reading.Owner.Component.ScriptPath)));
                return (Reading: reading, Clue: LinkedHealthClue(reading, description), Description: description,
                    StorageOrder: storageOrder, PairedSibling: pairedSibling);
            })
            .OrderByDescending(row => row.Description.Rank)
            .ThenBy(row => row.StorageOrder)
            .ThenBy(row => row.Reading.Storage == null)
            .ThenBy(row => !IsHealthComponentName(row.Reading.Owner.Component.ScriptPath))
            .ThenBy(row => row.Reading.Owner.Component.Id)
            .ThenBy(row => row.Reading.Field.Name, StringComparer.Ordinal).ToArray();
        var aliases = named.Where(row => row.Clue is LiveClues.Health or LiveClues.Maximum)
            .GroupBy(row => row.Clue).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Reading);

        var components = readings.Select(row => row.Owner.Component).DistinctBy(component => component.Id);
        var slugs = new Dictionary<ulong, string>();
        foreach (var group in components.GroupBy(ComponentSlug, StringComparer.Ordinal))
        {
            var owners = group.OrderBy(component => component.Id).ToArray();
            for (int index = 0; index < owners.Length; index++)
                slugs.Add(owners[index].Id, owners.Length == 1 ? group.Key : $"{group.Key}~{index + 1}");
        }

        var occupied = selectedFields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
        var projected = new List<EngineAttribute>(named.Length);
        foreach (var (reading, clue, description, storageOrder, pairedSibling) in named)
        {
            var component = reading.Owner.Component;
            string member = reading.Field.Name;
            string root = reading.Owner.IsSceneManager ? "scene" : "player";
            string qualified = $"{root}.{slugs[component.Id]}.{member}";
            string name = aliases.GetValueOrDefault(clue) == reading && !occupied.Contains("player." + member)
                ? "player." + member : qualified;
            for (int index = 2; !occupied.Add(name); index++)
                name = $"{qualified}~{index}";
            bool propertyReadOnly = reading.PropertyReference != null;
            bool superseded = storageOrder == 3 && pairedSibling;
            string scope = superseded ? "初始化配置（已被基础及总计覆盖）"
                : propertyReadOnly ? "属性对象 · 只读"
                : reading.Wrapper == null ? "直接成员"
                : reading.Wrapper.Paired ? "基础及总计" : "仅总计缓存，可能被重算覆盖";
            string ownership = reading.Owner.IsSceneManager ? "当前场景与管理器归属已复读"
                : reading.Owner.Route is LinkedRoute.Nested or LinkedRoute.ChildReference ? "玩家引用与两跳归属已复读"
                : "玩家引用与组件归属已复读";
            string evidence = $"{component.ScriptPath} · {ownership} · {scope}";
            string? wrapperScope = storageOrder == 0 ? "基础及总计" : storageOrder == 2 ? "总计缓存" : null;
            string topology = propertyReadOnly ? "resource" : reading.Owner.Route switch
            {
                LinkedRoute.Actor => "player_core",
                LinkedRoute.Nested or LinkedRoute.ChildReference => "player_nested",
                LinkedRoute.SceneParent or LinkedRoute.SceneReference => "scene_manager",
                _ => "player_child"
            };
            string storageKind = storageOrder switch { 0 => "paired", 2 => "cache", 3 => "initial", _ => "runtime" };
            var display = reading.Field with
            {
                Name = name, SourceName = reading.RawField, Label = description.Label(wrapperScope),
                Note = evidence, Group = superseded ? "待判断" : description.Group, ShowInQuickPanel = !superseded,
                CanTrialWrite = false, CanLock = false, StorageBinding = null,
                Structure = new(ComponentSlug(component), topology, storageKind, superseded, pairedSibling),
                EvidenceRank = description.Rank > 0 ? description.Rank : 9,
                WriteUnavailableReason = propertyReadOnly ? "属性对象的独占归属未确认" : "当前未能唯一定位存储",
                SourceObjectId = clue == LiveClues.Health && reading.Wrapper == null
                    ? component.Id.ToString(CultureInfo.InvariantCulture) : null,
                Meaning = clue switch
                {
                    LiveClues.Health => new("M-0232", "current_state", "current_object", ["attributes"], "adapter_contract"),
                    LiveClues.Maximum => new("M-0233", reading.Wrapper?.Paired == true ? "base_and_total" : "total_cache",
                        "current_object", ["attributes"], "adapter_contract"),
                    _ => reading.Field.Meaning
                }
            };
            if (reading.Storage is { } storage)
            {
                display = display with
                {
                    CanTrialWrite = true, CanLock = DirectLocksEnabled, EditScope = scope,
                    WriteUnavailableReason = "", SourceObjectId = null
                };
                var pin = LinkedTarget(reading.Owner, reading.RawField, storage with { Field = display }, reading.Guards, reading.Wrapper);
                if (!displayedScalars.TryAdd(name, pin)) continue;
                display = display with { StorageBinding = Godot4Trial.StorageBinding(pin) };
            }
            projected.Add(display);
        }
        return projected;
    }

    static bool IsProjectedScalar(EngineAttribute field)
        => field.Type is "Int32" or "Int64" or "Float32" or "Float64" or "Bool"
            && !field.Name.StartsWith("method:", StringComparison.Ordinal);

    static LiveClues LinkedHealthClue(LinkedReading reading, Godot4LinkedFieldNames.Description description)
    {
        if (reading.Owner.IsSceneManager || reading.PropertyReference != null) return LiveClues.None;
        string? name = description.Rank switch
        {
            Godot4LinkedFieldNames.CurrentHealthRank => "currenthealth",
            Godot4LinkedFieldNames.MaximumHealthRank => "maxhealth",
            _ => null
        };
        return name == null ? LiveClues.None : ReadLiveClue(reading.Field with
        {
            Name = name,
            Value = reading.Field.ObservedTotalValue.Length > 0 ? reading.Field.ObservedTotalValue : reading.Field.Value
        });
    }

    static string ComponentSlug(Godot4Object component)
    {
        string stem = ComponentName(component.ScriptPath);
        string slug = new(stem.Where(character => char.IsAsciiLetterOrDigit(character) || character == '_')
            .Take(32).Select(char.ToLowerInvariant).ToArray());
        return slug.Length == 0 ? "component" : slug;
    }

    static int LinkedStorageOrder(LinkedReading reading) =>
        reading.Wrapper?.Paired == true || reading.PropertyReference != null && reading.Field.ObservedTotalValue.Length > 0 ? 0
            : reading.Wrapper != null ? 2 : Godot4LinkedFieldNames.IsInitial(reading.RawField) ? 3 : 1;

    static IEnumerable<LiveReference> CandidateReferences(Godot4Object owner, IReadOnlyList<EngineAttribute> fields,
        Func<string, bool> include) => ReadReferences(owner, fields)
        .Where(reference => reference.Target != 0 && include(reference.Name))
        .GroupBy(reference => reference.Name, StringComparer.Ordinal)
        .Where(group => group.Count() == 1)
        .Select(group => group.Single())
        .OrderBy(reference => !IsHealthComponentName(reference.Name))
        .ThenBy(reference => reference.Name, StringComparer.Ordinal);

    static bool IsUtilityComponent(Godot4Object component) => component.InstanceOffset < 0
        && component.ScriptPath.StartsWith("native://", StringComparison.Ordinal)
        && Godot4LinkedFieldNames.IsUtilityClass(component.ScriptPath["native://".Length..]);

    static bool IsSceneManager(Godot4Object component) => IsSceneManagerName(Normalize(ComponentName(component.ScriptPath)));

    static bool IsSceneManagerName(string name) => SceneManagerTerms.Any(term => name.Contains(term, StringComparison.Ordinal))
        && !IsActorReference(new(name, 0));

    static readonly string[] SceneManagerTerms = ["spawner", "director", "wave", "rules", "economy", "difficulty", "stats"];

    static bool IsComponentReference(string name) => IsHealthComponentName(name)
        || name.EndsWith("component", StringComparison.Ordinal)
        || ComponentReferenceTerms.Any(term => name.Contains(term, StringComparison.Ordinal));

    static readonly string[] ComponentReferenceTerms = ["weapon", "ability", "skill", "emitter", "stat", "modifier",
        "pickup", "magnet", "inventory", "equipment", "wallet", "buff", "controller", "manager", "provider",
        "spawner", "director", "wave", "mover", "movement", "directionsetter"];

    static int LinkedComponentPriority(Godot4Object component)
    {
        string name = Normalize(ComponentName(component.ScriptPath));
        for (int group = 0; group < LinkedPriorityTerms.Length; group++)
            if (LinkedPriorityTerms[group].Any(term => name.Contains(term, StringComparison.Ordinal))) return group;
        return LinkedPriorityTerms.Length;
    }

    static readonly string[][] LinkedPriorityTerms =
    [
        ["health", "vital", "hitpoint"],
        ["weapon", "emitter", "ability", "skill", "attack", "melee", "ranged", "projectile", "gun"],
        ["mover", "movement"],
        ["playermodifier", "stat", "attribute", "modifier"],
        ["pickup", "magnet", "collector", "inventory", "wallet", "experience", "exp"],
        ["spawner", "director", "wave", "difficulty", "rules"],
        ["input", "control"]
    ];

    static ulong SingleReference(LiveReference[] references, Func<LiveReference, bool> predicate)
        => references.Where(predicate).Select(reference => reference.Target).Distinct().Take(2).ToArray()
            is [var id] ? id : 0;

    static string ComponentName(string path)
    {
        string name = path[(path.LastIndexOf('/') + 1)..];
        int extension = name.LastIndexOf('.');
        return extension >= 0 ? name[..extension] : name;
    }

    static bool IsHealthComponentName(string path) => IsHealthComponentNameCore(path);
    internal static bool IsHealthComponentNameCore(string path)
        => Normalize(ComponentName(path)) is "health" or "healthcomponent" or "healthstats" or "vitals" or "hitpoints";
}

// A bounded queue independent of the regular overview's per-script retention.
// Scripted and custom components go ahead of ordinary engine nodes. Keep
// rechecking recorded links so that reparenting cannot leave stale evidence.
internal sealed class Godot4ActorChildren
{
    const int Capacity = 2048;
    const int ChecksPerPoll = 256;
    const int RechecksWhilePending = 4;
    const int LinkedCapacity = 64;
    readonly LinkedList<Godot4Object> health = new();
    readonly LinkedList<Godot4Object> custom = new();
    readonly LinkedList<Godot4Object> pending = new();
    readonly LinkedList<Godot4Object> previouslyChecked = new();
    readonly Dictionary<ulong, LinkedListNode<Godot4Object>> known = [];
    readonly Dictionary<ulong, Godot4Object> linked = [];
    ulong actor;

    internal void Clear()
    {
        health.Clear();
        custom.Clear();
        pending.Clear();
        previouslyChecked.Clear();
        known.Clear();
        linked.Clear();
        actor = 0;
    }

    internal void Observe(Godot4Object item)
    {
        var queue = QueueFor(item);
        if (known.TryGetValue(item.Id, out var current))
        {
            if (current.Value == item) return;
            current.List!.Remove(current);
            linked.Remove(item.Id);
            if (queue == null) known.Remove(item.Id);
            else
            {
                current.Value = item;
                queue.AddLast(current);
            }
            return;
        }
        if (queue == null) return;
        if (known.Count >= Capacity)
        {
            var expired = previouslyChecked.First;
            if (expired == null && queue != pending) expired = pending.Last;
            if (expired == null && queue == health) expired = custom.Last;
            if (expired == null) return;
            expired.List!.Remove(expired);
            known.Remove(expired.Value.Id);
            linked.Remove(expired.Value.Id);
        }
        known.Add(item.Id, queue.AddLast(item));
    }

    LinkedList<Godot4Object>? QueueFor(Godot4Object item)
    {
        const string prefix = "native://";
        if (Godot4Session.IsHealthComponentNameCore(item.ScriptPath)) return health;
        if (item.InstanceOffset >= 0) return custom;
        if (!item.ScriptPath.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string className = item.ScriptPath[prefix.Length..];
        if (Godot4LinkedFieldNames.IsUtilityClass(className)) return null;
        return Godot4LinkedFieldNames.IsEngineBaseClass(className) ? pending : custom;
    }

    internal IReadOnlyList<Godot4Object> Find(ulong actorId, Func<Godot4Object, ulong?> readParent, Func<bool> withinBudget)
    {
        if (actor != actorId)
        {
            linked.Clear();
            actor = actorId;
        }
        int remaining = ChecksPerPoll;
        var verified = new Dictionary<ulong, Godot4Object>();
        foreach (var child in OrderedChildren(linked.Values))
        {
            if (!TryParent(child, out ulong? parent)) break;
            if (parent == actorId) verified.Add(child.Id, child);
            else linked.Remove(child.Id);
        }

        int pendingChecks = health.Count + custom.Count + pending.Count;
        int priorChecks = Math.Min(previouslyChecked.Count,
            Math.Max(RechecksWhilePending, remaining - pendingChecks));
        Examine(previouslyChecked, priorChecks);
        Examine(health, health.Count);
        Examine(custom, custom.Count);
        Examine(pending, pending.Count);
        return OrderedChildren(verified.Values);

        bool TryParent(Godot4Object child, out ulong? parent)
        {
            parent = null;
            if (remaining <= 0 || !withinBudget())
            {
                remaining = 0;
                return false;
            }
            remaining--;
            try
            {
                parent = readParent(child);
                return true;
            }
            catch (TimeoutException)
            {
                remaining = 0;
                return false;
            }
        }

        void Examine(LinkedList<Godot4Object> queue, int count)
        {
            for (int index = 0; index < count && queue.First is { } candidate; index++)
            {
                var record = candidate.Value;
                ulong? parent = actorId;
                if (!verified.ContainsKey(record.Id) && !TryParent(record, out parent)) break;
                queue.RemoveFirst();
                if (parent == null)
                {
                    known.Remove(record.Id);
                    linked.Remove(record.Id);
                    continue;
                }
                previouslyChecked.AddLast(candidate);
                if (parent != actorId || record.Id == actorId) continue;
                if (linked.Count >= LinkedCapacity && !linked.ContainsKey(record.Id))
                {
                    int priority = Priority(record);
                    if (priority == 2) continue;
                    var lowest = linked.Values.MaxBy(item => (Priority(item), item.Id))!;
                    if (priority >= Priority(lowest)) continue;
                    linked.Remove(lowest.Id);
                    verified.Remove(lowest.Id);
                }
                linked[record.Id] = record;
                verified[record.Id] = record;
            }
        }
    }

    int Priority(Godot4Object item)
    {
        var queue = QueueFor(item);
        return queue == health ? 0 : queue == custom ? 1 : 2;
    }

    Godot4Object[] OrderedChildren(IEnumerable<Godot4Object> objects)
        => objects.OrderBy(Priority).ThenBy(item => item.Id).ToArray();
}
