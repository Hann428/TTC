// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;

namespace CheatL.GodotProbe;

internal static class Unreal427OwnedFieldObservation
{
    const int MaximumFields = 384;
    const int MaximumNodes = 192;
    const int MaximumDepth = 4;
    const int MaximumMembersPerArray = 24;
    const int MaximumItemStackEntries = 96;
    const int MaximumEntriesPerMap = 64;
    const int MaximumGameplaySubsystems = 10;
    const int PropertiesPerTurn = 48;
    const long MaximumSampleBytes = 8 * 1024 * 1024;
    const double MaximumSampleMilliseconds = 1200;

    static readonly string[] EngineSubsystemPackagePrefixes =
    [
        "/Script/CoreUObject", "/Script/Engine", "/Script/Niagara", "/Script/Movie",
        "/Script/Audio", "/Script/Navigation", "/Script/AI", "/Script/Chaos",
        "/Script/Landscape", "/Script/Water", "/Script/PCG", "/Script/Mass",
        "/Script/UMG", "/Script/Slate", "/Script/EnhancedInput", "/Script/GeometryCollection",
        "/Script/TemplateSequence", "/Script/Dataflow", "/Script/Holdout",
        "/Script/GameplayDebugger", "/Script/SaveSystem", "/Script/ShaderLibrary",
        "/Script/PhysicsCore", "/Script/OnlineSubsystem"
    ];

    static readonly string[] NoiseSubsystemTerms =
    [
        "audio", "sound", "render", "shader", "camera", "subtitle", "dialogue",
        "bark", "voice", "movie", "sequence", "loading", "cursor", "newsfeed",
        "twitch", "online", "dlc", "debug", "visualiz", "tutorial", "uitext",
        "uiinput", "freeze", "save", "level", "scene", "achievement", "reminder",
        "affordance", "occlusion", "async", "dispatcher", "compatibility",
        "photomode", "telemetry", "analytics", "input", "widget", "hud", "menu",
        "blockade", "watching", "viewextension", "chapters", "start"
    ];

    static readonly string[] HighPrioritySubsystemTerms =
    [
        "resource", "inventory", "item", "economy", "currency", "storage", "wallet",
        "shop", "trade", "loot"
    ];

    static readonly string[] GameplaySubsystemTerms =
    [
        "stat", "status", "health", "vital", "shield", "radiation", "maintenance",
        "time", "difficulty", "research", "tech", "craft", "build", "work",
        "energy", "power", "fuel", "combat", "weapon", "skill", "ability",
        "upgrade", "progression", "crew", "colony", "party", "survival",
        "affliction", "anomaly", "water"
    ];

    static readonly HashSet<string> EngineInternalPlumbingProperties = new(StringComparer.Ordinal)
    {
        "DetailMode", "Mobility", "UCSSerializationIndex", "CustomDepthStencilValue",
        "TranslucencySortPriority", "BoundsScale", "MinDrawDistance", "LDMaxDrawDistance",
        "CachedMaxDrawDistance", "VirtualTextureLodBias", "VirtualTextureMinCoverage",
        "VirtualTextureCullMips", "AutoReceiveInput", "CompressedPing", "InitialLifeSpan",
        "InputPriority", "MinNetUpdateFrequency", "NetCullDistanceSquared", "NetDormancy",
        "NetPriority", "NetTag", "NetUpdateFrequency", "LastSpectatorStateSynchTime"
    };

    static readonly HashSet<string> GameInstanceSkippedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "LocalPlayers", "OnlineSession", "ReferencedObjects",
        "OnPawnControllerChangedDelegates", "WorldContext"
    };

    static readonly HashSet<string> ItemStackNameFields = new(StringComparer.Ordinal)
    {
        "item", "itemdata", "itemclass", "itemtype", "itemdef", "itemdefinition",
        "definition", "archetype", "resource", "resourcedata", "dataasset", "asset"
    };

    static readonly HashSet<string> ItemStackCountFields = new(StringComparer.Ordinal)
    {
        "count", "quantity", "amount", "stacksize", "stackcount", "num"
    };

    static readonly string[] NoiseEngineTypes =
    [
        "CameraComponent", "SpringArmComponent", "SkeletalMeshComponent", "StaticMeshComponent",
        "AudioComponent", "ParticleSystemComponent", "NiagaraComponent", "LightComponent",
        "WidgetComponent", "ShapeComponent", "DecalComponent", "BillboardComponent",
        "ArrowComponent", "SceneCaptureComponent", "PostProcessComponent", "SplineComponent",
        "NavigationInvokerComponent", "AnimInstance", "MaterialInterface", "SoundBase",
        "Texture", "StaticMesh", "SkeletalMesh", "LineBatchComponent", "TextRenderComponent"
    ];

    static readonly string[] PriorityPropertyTerms =
    [
        "charactermovement", "movementcomponent", "abilitysystem", "attributeset", "spawnedattributes",
        "attribute", "basevalue", "currentvalue",
        "inventory", "equipment", "resource", "health", "vital", "stat",
        "fuel", "battery", "charge", "durability", "wallet", "currency",
        "item", "weapon", "damage", "speed", "stamina", "radiation", "shield",
        "freeunlock", "freecraft", "allrecipes", "ignorecraft", "ignoreprereq", "nocost", "godmode",
        "ownedcomponents", "blueprintcreatedcomponents", "instancecomponents"
    ];

    readonly record struct PendingNode(ulong Address, Unreal427Object? Object, Unreal427Object Owner, ulong RootOwnerAddress,
        string Path, string OwnerToken, string Topology, int Depth, Unreal427Property[]? Properties = null,
        int NextProperty = 0, IReadOnlyList<Godot4MemoryGuard>? Guards = null);

    internal static IReadOnlyList<EngineAttribute> Read(Unreal427Reflection reflection, BoundedReader reader,
        Unreal427LocalPlayer owner, Unreal427VehicleOwner? vehicle, IEnumerable<string> knownFields)
        => ReadTargets(reflection, reader, owner, vehicle, "readonly", canEdit: false, knownFields, onlyField: null)
            .Select(target => target.Storage.Field with
            {
                CanTrialWrite = false,
                CanLock = false,
                StorageBinding = null,
                WriteUnavailableReason = "已读取所属对象的成员，实际写入路径待核对。"
            }).ToArray();

    internal static Godot4TrialTarget[] ReadTargets(Unreal427Reflection reflection, BoundedReader reader,
        Unreal427LocalPlayer owner, Unreal427VehicleOwner? vehicle, string identity, bool canEdit,
        IEnumerable<string> knownFields, string? onlyField = null)
    {
        var targets = new List<Godot4TrialTarget>();
        var pending = new Queue<PendingNode>();
        var scheduledObjects = new HashSet<ulong>();
        int scheduled = 0;
        var published = knownFields.ToHashSet(StringComparer.Ordinal);
        long startBytes = reader.Bytes;
        double startTime = reader.Watch.Elapsed.TotalMilliseconds;

        // Prioritize gameplay-critical roots: Pawn & Controller, GameInstance & World gameplay subsystems
        // (queued at depth 0 BEFORE Pawn's deep component subtrees so resources/items never get starved),
        // then Vehicle & VehicleManager, GameUserSettings, Currency/Inventory services & PlayerState.
        if (onlyField == null || onlyField.StartsWith("pawn.", StringComparison.Ordinal))
            Enqueue(owner.Pawn, "pawn", "pawn", "player_core", 0, owner.PawnGuards);
        if (owner.Standalone)
        {
            if (onlyField == null || onlyField.StartsWith("gameInstance.", StringComparison.Ordinal))
                Enqueue(owner.Instance, "gameInstance", "gameinstance", "player_core", 0, owner.Guards);
            if (onlyField == null || onlyField.StartsWith("world.sub.", StringComparison.Ordinal))
                EnqueueSubsystems(owner.World, "world.sub");
            if (onlyField == null || onlyField.StartsWith("gameInstance.sub.", StringComparison.Ordinal))
                EnqueueSubsystems(owner.Instance, "gameInstance.sub");
        }
        if (vehicle is { } driving && (onlyField == null || onlyField.StartsWith("vehicle.", StringComparison.Ordinal)))
        {
            if (driving.Manager is { } manager && (onlyField == null || onlyField.StartsWith("vehicle.manager.", StringComparison.Ordinal)))
                Enqueue(manager, "vehicle.manager", "vehiclemanager", "player_child", 0, driving.Guards);
            Enqueue(driving.Actor, "vehicle", "vehicle", "player_core", 0, driving.Guards);
        }
        if (onlyField == null || onlyField.StartsWith("controller.", StringComparison.Ordinal))
            Enqueue(owner.Controller, "controller", "playercontroller", "player_core", 0, owner.Guards);
        try
        {
            if (owner.Standalone && (onlyField == null || onlyField.StartsWith("settings.", StringComparison.Ordinal)))
            {
                var gsGuards = new List<Godot4MemoryGuard>();
                if (reflection.Reference(owner.Engine, "GameUserSettings", gsGuards) is > 0 and var gsAddress
                    && reflection.ReadObject(gsAddress, gsGuards) is { IsInstance: true } gameSettings)
                    Enqueue(gameSettings, "settings", "gameusersettings", "player_core", 0, gsGuards);
            }
            if (owner.Standalone && (onlyField == null || onlyField.StartsWith("inventory.", StringComparison.Ordinal)
                || onlyField.StartsWith("currency.", StringComparison.Ordinal)
                || onlyField.StartsWith("progression.", StringComparison.Ordinal)))
            {
                var svcGuards = new List<Godot4MemoryGuard>();
                if (Unreal427VehicleOwner.RegisteredServices(reflection, owner, svcGuards) is { } services)
                {
                    foreach (ulong serviceAddress in services.Distinct())
                    {
                        if (serviceAddress == 0 || scheduled >= MaximumNodes) continue;
                        var itemGuards = new List<Godot4MemoryGuard>(svcGuards);
                        if (reflection.ReadObject(serviceAddress, itemGuards) is not { IsInstance: true } service
                            || service.Outer != owner.Instance.Address
                            || reflection.ReadObject(service.Class) is not { } serviceClass)
                            continue;
                        string role = Unreal427VehicleOwner.ServiceRole(reflection.Name(serviceClass));
                        if (role is "inventorymanager" or "inventoryservice" or "inventorysubsystem" or "playerinventorymanager")
                            Enqueue(service, "inventory", "inventorymanager", "player_core", 0, itemGuards);
                        else if (role is "currencymanager" or "currencyservice" or "economymanager" or "economyservice" or "walletmanager")
                            Enqueue(service, "currency", "currencymanager", "player_core", 0, itemGuards);
                        else if (role is "progressionmanager" or "progressionservice" or "statmanager" or "statsmanager"
                            or "playerstatsmanager" or "upgrademanager")
                            Enqueue(service, "progression", "progressionmanager", "player_child", 0, itemGuards);
                    }
                }
            }
            if (onlyField == null || onlyField.StartsWith("playerState.", StringComparison.Ordinal))
            {
                var psGuards = new List<Godot4MemoryGuard>();
                if (reflection.Reference(owner.Controller, "PlayerState", psGuards) is > 0 and var playerStateAddress
                    && reflection.ReadObject(playerStateAddress, psGuards) is { IsInstance: true } playerState
                    && reflection.IsEngineType(playerState, "PlayerState")
                    && reflection.Reference(playerState, "Owner", psGuards) == owner.Controller.Address)
                    Enqueue(playerState, "playerState", "playerstate", "player_core", 0, psGuards);
            }

            while (WithinBudget() && pending.TryDequeue(out var entry))
            {
                if (!GuardsUnchanged(entry.Guards)) continue;
                var properties = entry.Properties ?? (entry.Object is { } instance
                    ? Sort(reflection.Properties(instance), settingsOnly: entry.Path == "settings") : null);
                if (properties == null) continue;

                // Give other verified objects a turn before a large class spends the whole sample.
                int index = entry.NextProperty;
                int end = Math.Min(properties.Length, index + PropertiesPerTurn);
                var observed = new List<Godot4TrialTarget>();
                for (; index < end && WithinBudget() && targets.Count + observed.Count < MaximumFields; index++)
                {
                    var property = properties[index];
                    if (property.Name.StartsWith("DEBUG_", StringComparison.OrdinalIgnoreCase)) continue;
                    if (entry.Path == "gameInstance" && GameInstanceSkippedProperties.Contains(property.Name)) continue;
                    if (onlyField == null && IsEnginePlumbingProperty(property.Name)) continue;
                    if (entry.Path == "settings" && !IsGameplaySettingName(property.Name)) continue;
                    string path = $"{entry.Path}.{property.Name}";
                    if (path.Length > 240) continue;
                    if (onlyField != null && !onlyField.StartsWith(path, StringComparison.Ordinal))
                        continue;
                    if (entry.Depth < MaximumDepth && scheduled < MaximumNodes)
                        EnqueueMembers(entry, property, path, observed);
                    if (published.Contains(path) || entry.Path == "vehicle.manager" && AlreadyExposedManagerField(property.Name)
                        || (onlyField != null && !string.Equals(path, onlyField, StringComparison.Ordinal)))
                        continue;
                    if (property.Type == "BoolProperty"
                        && (MatchRuleToggleLabel(property.Name) ?? (entry.Path == "settings" ? MatchSettingsBoolLabel(property.Name) : null)) is { Length: > 0 } toggleLabel)
                    {
                        var boolGuards = new List<Godot4MemoryGuard>(entry.Guards ?? []);
                        if (reflection.BoolStorage(entry.Address, property, boolGuards) is { } boolStorage)
                            observed.Add(BuildBoolToggleTarget(entry, path, boolStorage.Address,
                                property.Offset, boolStorage.Bytes, toggleLabel, boolGuards, boolStorage.BitMask));
                        continue;
                    }
                    if (reflection.Scalar(entry.Address, property, out _) is { } number && double.IsFinite(number.Value))
                    {
                        observed.Add(BuildTarget(entry, path, entry.Address + (uint)property.Offset, property.Offset,
                            number.Bytes, number.Kind, entry.Guards));
                        continue;
                    }
                    if (reflection.ExtendedUnsignedOrSignedScalar(entry.Address, property, out _) is { } extNum && double.IsFinite(extNum.Value))
                    {
                        observed.Add(BuildExtendedScalarTarget(entry, path, entry.Address + (uint)property.Offset, property.Offset,
                            extNum.Bytes, extNum.FieldType, extNum.Min, extNum.Max, entry.Guards));
                    }
                }

                if (!GuardsUnchanged(entry.Guards)) continue;
                foreach (var observation in observed)
                    if (published.Add(observation.Storage.Field.Name))
                    {
                        targets.Add(observation);
                        if (onlyField != null && observation.Storage.Field.Name == onlyField)
                            return targets.ToArray();
                    }
                if (index < properties.Length && WithinBudget())
                    pending.Enqueue(entry with { Properties = properties, NextProperty = index });
            }
        }
        catch (Exception error) when (error is TimeoutException or IOException or InvalidDataException)
        {
            // Optional observations never invalidate confirmed direct bindings or action results.
        }
        return targets.ToArray();

        Godot4TrialTarget BuildTarget(PendingNode entry, string path, ulong address, int offset,
            byte[] bytes, NumberKind kind, IReadOnlyList<Godot4MemoryGuard>? nodeGuards)
        {
            string normalizedLeaf = EngineFieldNames.Normalize(path[(path.LastIndexOf('.') + 1)..]);
            bool aggregateReadOnly = normalizedLeaf.StartsWith("aggregate", StringComparison.Ordinal)
                || entry.Path == "vehicle.manager" && normalizedLeaf.StartsWith("total", StringComparison.Ordinal);
            bool writable = canEdit && !aggregateReadOnly;
            bool isInt = kind is NumberKind.Int32 or NumberKind.Int64 or NumberKind.Int16 or NumberKind.UInt16 or NumberKind.Byte;
            bool isCurrencyEntry = (entry.Path is "inventory" or "currency" or "progression")
                && (path.Contains("Currency", StringComparison.OrdinalIgnoreCase)
                    || path.Contains("Gold", StringComparison.OrdinalIgnoreCase)
                    || path.Contains("Money", StringComparison.OrdinalIgnoreCase)
                    || path.Contains("Credit", StringComparison.OrdinalIgnoreCase));
            string? dictKey = isCurrencyEntry ? ExtractBracketKey(path) : null;
            string leafName = path[(path.LastIndexOf('.') + 1)..];
            string? settingsLabel = entry.Path == "settings" ? MatchSettingsScalarLabel(leafName) : null;
            bool isCoreSetting = settingsLabel != null;
            bool isPriorityConsumption = entry.Path == "settings"
                && EngineFieldNames.Normalize(leafName) is "fuelconsumptionscale" or "fuelusagescale"
                    or "batteryconsumptionscale" or "batteryusagescale";
            string label = dictKey is { Length: > 0 } ? $"推测：货币 · {TrimAssetPrefix(dictKey)}" : settingsLabel ?? "";
            double minVal = entry.Path == "settings" ? 0d : kind switch
            {
                NumberKind.Byte => byte.MinValue,
                NumberKind.UInt16 => ushort.MinValue,
                NumberKind.Int16 => short.MinValue,
                _ => -1_000_000_000d
            };
            double maxVal = kind switch
            {
                NumberKind.Byte => byte.MaxValue,
                NumberKind.Int16 => short.MaxValue,
                NumberKind.UInt16 => ushort.MaxValue,
                NumberKind.Int32 => int.MaxValue,
                NumberKind.Float32 => float.MaxValue,
                _ => 1_000_000_000_000d
            };
            bool isSelectedEntity = entry.Topology == "selected_object";
            bool isGasBaseValue = !aggregateReadOnly && kind == NumberKind.Float32
                && string.Equals(leafName, "BaseValue", StringComparison.Ordinal);
            bool isGasCurrentValue = !aggregateReadOnly && kind == NumberKind.Float32
                && string.Equals(leafName, "CurrentValue", StringComparison.Ordinal);
            string gasNote = isGasBaseValue
                ? "UE GAS 持久基础源值（BaseValue）：推荐优先修改此项，避免被 GameplayEffect 覆写 CurrentValue"
                : isGasCurrentValue
                    ? "UE GAS 当前计算值（CurrentValue）：有活跃 GameplayEffect/FAggregator 时易被重算回弹，建议优先改同名 BaseValue 或开启锁定"
                    : "";
            var field = new EngineAttribute(path, Numbers.Format(bytes, kind), kind.ToString(),
                Label: label,
                Note: aggregateReadOnly ? "整车或组件聚合计算值，只读" : isSelectedEntity ? "已定位到当前选中/悬停 UE 对象的实时存储（切换目标自动守卫失效）" : gasNote.Length > 0 ? gasNote : entry.Path == "settings" ? "已定位到 UE 游戏玩法设置对象（GameUserSettings）的实时存储" : "已定位到所属 UE 对象的真实存储",
                CanTrialWrite: writable, EditScope: writable ? (isGasBaseValue ? "GAS 基础源值" : isGasCurrentValue ? "GAS 派生当前值" : "直接成员") : "",
                EvidenceRank: isSelectedEntity ? 10 : isPriorityConsumption ? 10 : isCurrencyEntry || isCoreSetting || isGasBaseValue ? 9 : isGasCurrentValue ? 4 : EngineFieldNames.MetadataHintPriority(path) == 0 ? 5 : 2,
                CanLock: writable,
                WriteUnavailableReason: writable ? "" : aggregateReadOnly ? "聚合计算值，需定位底层部件存储。" : "单人归属或进程兼容性尚未确认。")
            {
                ShowInQuickPanel = true,
                LiveLockTarget = writable && !isInt,
                Group = isSelectedEntity ? "当前选中对象" : isCurrencyEntry || isCoreSetting || isGasBaseValue ? "核心状态" : "",
                Structure = new(entry.OwnerToken, isSelectedEntity ? "player_child" : entry.Topology,
                    aggregateReadOnly ? "readonly"
                    : (isGasBaseValue || isGasCurrentValue)
                        ? "FGameplayAttributeData"
                        : "runtime",
                    false, false)
            };
            bool worldOrInstanceScope = entry.Path.StartsWith("world.", StringComparison.Ordinal)
                || entry.Path.StartsWith("gameInstance.", StringComparison.Ordinal)
                || entry.Path == "gameInstance";
            Godot4MemoryGuard[] contextGuards = worldOrInstanceScope
                ? [.. owner.Guards, .. (nodeGuards ?? [])]
                : [.. owner.Guards, .. owner.PawnGuards, .. (vehicle?.Guards ?? []), .. (nodeGuards ?? [])];
            var storage = new Godot4Storage(address, bytes, field, ContextGuards: contextGuards);
            var trial = new Godot4TrialTarget(identity,
                FormattableString.Invariant($"ue427:owned:{entry.Owner.Class:X}:{offset}:{path}"),
                storage, minVal, maxVal, isInt);
            return trial with
            {
                Storage = storage with
                {
                    Field = field with { StorageBinding = writable ? Godot4Trial.StorageBinding(trial) : null }
                }
            };
        }

        Godot4TrialTarget BuildExtendedScalarTarget(PendingNode entry, string path, ulong address, int offset,
            byte[] bytes, string fieldType, double minVal, double maxVal, IReadOnlyList<Godot4MemoryGuard>? nodeGuards)
        {
            string normalizedLeaf = EngineFieldNames.Normalize(path[(path.LastIndexOf('.') + 1)..]);
            bool aggregateReadOnly = normalizedLeaf.StartsWith("aggregate", StringComparison.Ordinal)
                || entry.Path == "vehicle.manager" && normalizedLeaf.StartsWith("total", StringComparison.Ordinal);
            bool writable = canEdit && !aggregateReadOnly;
            string formatted = Godot4Trial.TryFormatScalarBytes(fieldType, bytes, out string f) ? f : "0";
            bool isSelectedEntity = entry.Topology == "selected_object";
            var field = new EngineAttribute(path, formatted, fieldType,
                Label: "",
                Note: aggregateReadOnly ? "整车或组件聚合计算值，只读" : isSelectedEntity ? "已定位到当前选中/悬停 UE 对象的实时存储（切换目标自动守卫失效）" : "已定位到所属 UE 对象的真实存储",
                CanTrialWrite: writable, EditScope: writable ? "直接成员" : "",
                EvidenceRank: isSelectedEntity ? 10 : EngineFieldNames.MetadataHintPriority(path) == 0 ? 5 : 2,
                CanLock: writable,
                WriteUnavailableReason: writable ? "" : "单人归属或进程兼容性尚未确认。")
            {
                ShowInQuickPanel = true,
                Group = isSelectedEntity ? "当前选中对象" : "",
                Structure = new(entry.OwnerToken, isSelectedEntity ? "player_child" : entry.Topology, aggregateReadOnly ? "readonly" : "runtime", false, false)
            };
            bool worldOrInstanceScope = entry.Path.StartsWith("world.", StringComparison.Ordinal)
                || entry.Path.StartsWith("gameInstance.", StringComparison.Ordinal)
                || entry.Path == "gameInstance";
            Godot4MemoryGuard[] contextGuards = worldOrInstanceScope
                ? [.. owner.Guards, .. (nodeGuards ?? [])]
                : [.. owner.Guards, .. owner.PawnGuards, .. (vehicle?.Guards ?? []), .. (nodeGuards ?? [])];
            var storage = new Godot4Storage(address, bytes, field, ContextGuards: contextGuards);
            var trial = new Godot4TrialTarget(identity,
                FormattableString.Invariant($"ue427:owned:{entry.Owner.Class:X}:{offset}:{path}"),
                storage, minVal, maxVal, IntegerOnly: true);
            return trial with
            {
                Storage = storage with
                {
                    Field = field with { StorageBinding = writable ? Godot4Trial.StorageBinding(trial) : null }
                }
            };
        }

        Godot4TrialTarget BuildBoolToggleTarget(PendingNode entry, string path, ulong address, int offset,
            byte[] bytes, string label, IReadOnlyList<Godot4MemoryGuard> nodeGuards, byte bitMask = 0)
        {
            bool bitValue = bitMask != 0 ? (bytes[0] & bitMask) != 0 : bytes[0] != 0;
            var field = new EngineAttribute(path, bitValue ? "true" : "false", "Bool",
                Label: label,
                Note: bitMask != 0
                    ? $"已定位到所属 UE 对象的单比特位域布尔开关（掩码 0x{bitMask:X2}，按位改写保留邻位）"
                    : "已定位到所属 UE 对象的完整字节布尔开关（非共享位域）",
                CanTrialWrite: canEdit, EditScope: canEdit ? "游戏开关" : "",
                EvidenceRank: entry.Path == "settings" ? 10 : 9, CanLock: canEdit,
                WriteUnavailableReason: canEdit ? "" : "单人归属或进程兼容性尚未确认。")
            {
                ShowInQuickPanel = true,
                Group = "核心状态",
                Structure = new(entry.OwnerToken, "player_core", "runtime", false, false)
            };
            bool worldOrInstanceScope = entry.Path.StartsWith("world.", StringComparison.Ordinal)
                || entry.Path.StartsWith("gameInstance.", StringComparison.Ordinal)
                || entry.Path == "gameInstance";
            Godot4MemoryGuard[] contextGuards = worldOrInstanceScope
                ? [.. owner.Guards, .. nodeGuards]
                : [.. owner.Guards, .. owner.PawnGuards, .. (vehicle?.Guards ?? []), .. nodeGuards];
            var storage = new Godot4Storage(address, bytes, field, ContextGuards: contextGuards) { BoolBitMask = bitMask };
            var trial = new Godot4TrialTarget(identity,
                FormattableString.Invariant($"ue427:bool:{entry.Owner.Class:X}:{offset}:{path}"),
                storage, 0, 1, IntegerOnly: false);
            return trial with
            {
                Storage = storage with
                {
                    Field = field with { StorageBinding = canEdit ? Godot4Trial.StorageBinding(trial) : null }
                }
            };
        }

        static string? MatchRuleToggleLabel(string propertyName)
        {
            string norm = EngineFieldNames.Normalize(propertyName);
            string stripped = norm;
            if (stripped.StartsWith("dev", StringComparison.Ordinal) && stripped.Length > 5)
                stripped = stripped[3..];
            else if (stripped.StartsWith("cheat", StringComparison.Ordinal) && stripped.Length > 7)
                stripped = stripped[5..];
            else if (stripped.StartsWith('b') && stripped.Length > 5 && char.IsAsciiLetter(stripped[1]))
                stripped = stripped[1..];
            return MatchExact(norm) ?? (stripped != norm ? MatchExact(stripped) : null);

            static string? MatchExact(string key) => key switch
            {
                "freeunlocks" or "freeunlock" => "推测：蓝图免费解锁开关",
                "freecrafting" or "freecraft" or "nocraftcost" or "zerocost" or "nocost" or "ignorecost" or "freebuild" => "推测：制作/建造 0 消耗开关",
                "allrecipesunlocked" or "unlockallrecipes" or "allblueprints" or "allblueprintsunlocked" => "推测：全配方解锁开关",
                "ignorecrafttier" or "ignorecraftingtier" => "推测：忽略制作等级开关",
                "ignoreprerequpgrades" or "ignoreprerequisites" or "ignorerequirements" => "推测：忽略前置条件开关",
                "godmode" or "invincible" or "invulnerable" or "immortal" => "推测：无敌开关",
                "infiniteammo" or "unlimitedammo" or "noammocost" => "推测：无限弹药开关",
                "infinitestamina" or "unlimitedstamina" => "推测：无限耐力开关",
                "nocooldown" or "zerocooldown" => "推测：无冷却开关",
                _ => null
            };
        }

        static bool IsGameplaySettingName(string name)
        {
            string norm = EngineFieldNames.Normalize(name);
            string[] noise =
            [
                "warning", "hud", "volume", "radio", "subtitle", "fov", "vignette", "camera",
                "sound", "audio", "music", "voice", "display", "screen", "resolution", "quality",
                "shadow", "vsync", "frame", "gamma", "brightness", "menu", "hint", "icon",
                "color", "tutorial", "nux", "fade", "distort", "postprocess", "assistive",
                "source", "interference", "cosmetic", "invisible", "parkrequired"
            ];
            if (noise.Any(n => norm.Contains(n, StringComparison.Ordinal))) return false;
            string[] gameplay =
            [
                "infinite", "damage", "death", "fuel", "gas", "battery", "energy", "cost",
                "craft", "recipe", "nobreak", "durab", "repair", "storm", "enginepower",
                "accel", "handling", "traction", "headlight", "consum", "stamina", "ammo",
                "oxygen", "hunger", "thirst", "shield", "invuln", "invinc", "god"
            ];
            return gameplay.Any(g => norm.Contains(g, StringComparison.Ordinal));
        }

        static string? MatchSettingsBoolLabel(string propertyName)
        {
            string norm = EngineFieldNames.Normalize(propertyName);
            return norm switch
            {
                "benableinfinitegas" or "enableinfinitegas" or "infinitegas" or "infinitefuel" or "benableinfinitefuel" => "推测：无限燃油开关",
                "benableinfinitebattery" or "enableinfinitebattery" or "infinitebattery" => "推测：无限电量开关",
                "benableplayerdamage" or "enableplayerdamage" => "推测：玩家受伤（关=无敌）",
                "benabledamage" or "enabledamage" => "推测：全局/车辆受伤（关=无敌）",
                "benableambientdamage" or "enableambientdamage" => "推测：环境伤害（关=免疫）",
                "benableplayerdeath" or "enableplayerdeath" => "推测：玩家死亡（关=不死）",
                "equippedcarpartsnobreak" or "partsnobreak" or "nobreak" or "nodurabilityloss" => "推测：装备部件不损坏开关",
                "bfreerepaironsuccessfulreturn" or "freerepair" => "推测：返程免费修理开关",
                "bdisableinstabilitystorms" or "disablestorms" => "推测：关闭不稳定风暴开关",
                "bdisablegatewaystorms" => "推测：关闭传送门风暴开关",
                "bheadlightsworkwithoutbattery" => "推测：无电时车灯仍亮",
                _ => null
            };
        }

        static string? MatchSettingsScalarLabel(string propertyName)
        {
            string norm = EngineFieldNames.Normalize(propertyName);
            return norm switch
            {
                "fuelconsumptionscale" or "fuelusagescale" => "推测：燃油消耗倍率（设0=不耗油）",
                "batteryconsumptionscale" or "batteryusagescale" => "推测：电池消耗倍率（设0=不耗电）",
                "craftingrecipemultiplier" => "推测：制造配方倍率",
                "toolcraftingcostscale" => "推测：工具制造成本倍率",
                "carpartcraftingcostscale" => "推测：车件制造成本倍率",
                "carmaintenanceitemscraftingcostscale" => "推测：维修品制造成本倍率",
                "garagestationcraftingcostscale" => "推测：车库设施制造成本倍率",
                "anchorenergyresearchcostscale" => "推测：研究能量消耗倍率",
                "carenginepowerscale" => "推测：引擎动力倍率",
                "caraccelerationscale" => "推测：车辆加速倍率",
                _ => null
            };
        }

        void EnqueueMembers(PendingNode parent, Unreal427Property field, string path, List<Godot4TrialTarget> observed)
        {
            int depth = parent.Depth + 1;
            if (field.Type == "ObjectProperty")
            {
                // On GameInstance inventory/currency services, keep focus on direct scalars & maps (e.g. CurrencyTable)
                // rather than traversing massive container/slot object subtrees.
                if (parent.Path is "inventory" or "currency" or "progression" or "settings") return;
                var refGuards = new List<Godot4MemoryGuard>(parent.Guards ?? []);
                if (reflection.Reference(parent.Address, field, refGuards) is > 0 and var address)
                {
                    if (IsSelectedOrHoveredPropertyName(field.Name))
                        EnqueueSelectedOrHoveredObject(address, path, depth, refGuards, parent.RootOwnerAddress);
                    else
                        EnqueueOwnedChild(parent.Owner, parent.RootOwnerAddress, address, path, depth, refGuards);
                }
            }
            else if (field.Type == "StructProperty" && Sort(reflection.StructMembers(field)) is { Length: > 0 } members)
                EnqueueInline(parent.Address + (uint)field.Offset, parent.Owner, parent.RootOwnerAddress, path, parent.OwnerToken,
                    parent.Topology, depth, members, parent.Guards);
            else if (field.Type == "ArrayProperty")
            {
                if (reflection.StructArray(parent.Address, field) is { } structs && Sort(structs.Fields) is { } structFields)
                {
                    Godot4MemoryGuard[] guards = [.. parent.Guards ?? [], structs.Header];
                    int limit = Math.Min(structs.Count, MaximumMembersPerArray);
                    for (int i = 0; i < limit && scheduled < MaximumNodes && WithinBudget(); i++)
                    {
                        string itemPath = Indexed(path, i);
                        if (onlyField == null || onlyField.StartsWith(itemPath, StringComparison.Ordinal))
                            EnqueueInline(structs.Data + (ulong)i * (uint)structs.Stride, parent.Owner, parent.RootOwnerAddress,
                                itemPath, parent.OwnerToken, parent.Topology, depth, structFields, guards);
                    }
                }
                else
                {
                    if (reflection.ObjectArrayWithDataAddress(parent.Address, field, 128) is { } arrInfo
                        && TryObserveItemStackArray(parent, path, arrInfo.DataAddress, arrInfo.Elements,
                            [.. parent.Guards ?? [], arrInfo.DataPointerGuard], observed))
                        return;
                    var guards = new List<Godot4MemoryGuard>(parent.Guards ?? []);
                    if (reflection.ObjectArray(parent.Address, field, 128, guards) is not { } objects) return;
                    int first = scheduled;
                    for (int i = 0; i < objects.Count && scheduled - first < MaximumMembersPerArray
                        && scheduled < MaximumNodes && WithinBudget(); i++)
                    {
                        string itemPath = Indexed(path, i);
                        if (onlyField == null || onlyField.StartsWith(itemPath, StringComparison.Ordinal))
                            EnqueueOwnedChild(parent.Owner, parent.RootOwnerAddress, objects[i], itemPath, depth, guards, allowTransient: true);
                    }
                }
            }
            else if (field.Type == "MapProperty"
                && reflection.Map(parent.Address, field, 128, MaximumEntriesPerMap) is { Entries.Count: > 0 } map)
            {
                Godot4MemoryGuard[] guards = [.. parent.Guards ?? [], .. map.Guards];
                if (map.ValueProperty.Type == "StructProperty"
                    && Sort(reflection.StructMembers(map.ValueProperty)) is { Length: > 0 } structFields)
                {
                    foreach (var item in map.Entries)
                    {
                        if (scheduled >= MaximumNodes || !WithinBudget()) break;
                        string itemPath = Keyed(path, item.Key);
                        if (itemPath.Length <= 240 && (onlyField == null || onlyField.StartsWith(itemPath, StringComparison.Ordinal)))
                        {
                            Godot4MemoryGuard[] entryGuards = item.KeyGuards is { Count: > 0 }
                                ? [.. guards, .. item.KeyGuards] : guards;
                            EnqueueInline(item.ValueAddress, parent.Owner, parent.RootOwnerAddress, itemPath, parent.OwnerToken,
                                parent.Topology, depth, structFields, entryGuards);
                        }
                    }
                }
                else if (map.ValueProperty.Type == "ObjectProperty")
                {
                    var nativeWrappers = new List<(Unreal427MapEntry Entry, Unreal427Object Child, List<Godot4MemoryGuard> EntryGuards)>();
                    bool targetingMapValue = onlyField != null && onlyField.StartsWith(path + "[", StringComparison.Ordinal);
                    foreach (var item in map.Entries)
                    {
                        if (!WithinBudget()) break;
                        string itemPath = Keyed(path, item.Key);
                        if (itemPath.Length > 240) continue;
                        bool matchesOnly = onlyField == null || onlyField.StartsWith(itemPath, StringComparison.Ordinal);
                        if (!matchesOnly && !targetingMapValue) continue;
                        var entryGuards = new List<Godot4MemoryGuard>(guards);
                        if (item.KeyGuards is { Count: > 0 }) entryGuards.AddRange(item.KeyGuards);
                        if (reflection.Reference(item.ValueAddress, map.ValueProperty, entryGuards) is not (> 0 and var childAddress))
                            continue;
                        if (reflection.ReadObject(childAddress, entryGuards) is not { } child
                            || !reflection.IsOwnedSubobject(parent.Owner, child, parent.RootOwnerAddress, allowTransient: true)
                            || IsNoiseComponent(reflection, child))
                            continue;
                        if (reflection.Properties(child) is { Count: 0 }
                            && child.Outer == parent.Owner.Address
                            && reflection.ClassPropertiesSize(child.Class) is int clsSize
                            && clsSize >= reflection.ObjectHeaderBytes + 4
                            && clsSize <= reflection.ObjectHeaderBytes + 32)
                        {
                            nativeWrappers.Add((item, child, entryGuards));
                        }
                        else if (matchesOnly && scheduled < MaximumNodes)
                        {
                            string ownerToken = ClassToken(reflection, child);
                            string topology = depth <= 1 ? "player_child" : "player_nested";
                            Enqueue(child, itemPath, ownerToken, topology, depth, entryGuards, parent.RootOwnerAddress);
                        }
                    }
                    if (nativeWrappers.Count > 0)
                        ObserveNativeWrapperMapEntries(parent, field.Name, path, nativeWrappers, observed);
                }
                else
                {
                    var mapObserved = new List<(Godot4TrialTarget Target, IReadOnlyList<Godot4MemoryGuard>? KeyGuards)>(map.Entries.Count);
                    foreach (var item in map.Entries)
                    {
                        if (!WithinBudget() || targets.Count + observed.Count + mapObserved.Count >= MaximumFields) break;
                        string itemPath = Keyed(path, item.Key);
                        if (itemPath.Length > 240 || published.Contains(itemPath)) continue;
                        if (onlyField != null && !string.Equals(itemPath, onlyField, StringComparison.Ordinal)) continue;
                        if (reflection.Scalar(item.ValueAddress, map.ValueProperty, out _) is { } scalar && double.IsFinite(scalar.Value))
                        {
                            Godot4MemoryGuard[] entryGuards = item.KeyGuards is { Count: > 0 }
                                ? [.. guards, .. item.KeyGuards] : guards;
                            mapObserved.Add((BuildTarget(parent, itemPath, item.ValueAddress + (uint)map.ValueProperty.Offset,
                                map.ValueProperty.Offset, scalar.Bytes, scalar.Kind, entryGuards), item.KeyGuards));
                        }
                    }
                    if (mapObserved.Count > 0 && GuardsUnchanged(guards))
                    {
                        foreach (var (target, keyGuards) in mapObserved)
                            if (keyGuards is not { Count: > 0 } || GuardsUnchanged(keyGuards))
                                observed.Add(target);
                    }
                }
            }
        }

        void EnqueueSubsystems(Unreal427Object root, string prefix)
        {
            var subsystems = reflection.ReadSubsystemCollection(root);
            if (subsystems.Count == 0) return;

            var ranked = new List<(int Rank, Unreal427SubsystemEntry Entry)>();
            foreach (var sub in subsystems)
            {
                string subPath = $"{prefix}.{sub.ClassName}";
                if (onlyField != null)
                {
                    if (onlyField.StartsWith(subPath + ".", StringComparison.Ordinal) || onlyField == subPath)
                        ranked.Add((0, sub));
                    continue;
                }
                if (IsEngineSubsystemPackage(sub.PackageName)) continue;
                int rank = SubsystemGameplayRank(sub.ClassName);
                if (rank < 0) continue;
                ranked.Add((rank, sub));
            }

            foreach (var (_, sub) in ranked.OrderBy(item => item.Rank)
                .ThenBy(item => item.Entry.ClassName, StringComparer.Ordinal)
                .Take(MaximumGameplaySubsystems))
            {
                if (scheduled >= MaximumNodes || !WithinBudget()) break;
                string subPath = $"{prefix}.{sub.ClassName}";
                string token = ClassToken(reflection, sub.Instance);
                Enqueue(sub.Instance, subPath, token, "player_core", 0, sub.Guards);
            }
        }

        // Generic UE inventory stack array: TArray<UItemStack*> where each element is an owned/transient data UObject
        // exposing a naming ObjectProperty/ClassProperty (Item/Definition/Archetype) and a scalar quantity (Count/Quantity/Amount).
        bool TryObserveItemStackArray(PendingNode parent, string path, ulong arrayDataAddress, IReadOnlyList<ulong> objects,
            IReadOnlyList<Godot4MemoryGuard> arrayBaseGuards, List<Godot4TrialTarget> observed)
        {
            Unreal427Property? nameProp = null;
            Unreal427Property? countProp = null;
            ulong matchedClass = 0;

            for (int probeIdx = 0; probeIdx < Math.Min(objects.Count, 8); probeIdx++)
            {
                ulong addr = objects[probeIdx];
                if (addr == 0) continue;
                if (reflection.ReadObject(addr) is not { } sample
                    || !reflection.IsOwnedSubobject(parent.Owner, sample, parent.RootOwnerAddress, allowTransient: true)
                    || reflection.Properties(sample) is not { Count: > 0 } props)
                    continue;
                nameProp = props.FirstOrDefault(p => p.Type is "ObjectProperty" or "ClassProperty"
                    && p.ElementSize == sizeof(ulong) && ItemStackNameFields.Contains(EngineFieldNames.Normalize(p.Name)));
                countProp = props.FirstOrDefault(p => p.Type is "IntProperty" or "Int64Property" or "Int16Property" or "UInt16Property" or "ByteProperty" or "FloatProperty"
                    && ItemStackCountFields.Contains(EngineFieldNames.Normalize(p.Name)));
                if (nameProp != null && countProp != null)
                {
                    matchedClass = sample.Class;
                    break;
                }
                return false;
            }
            if (nameProp == null || countProp == null || matchedClass == 0) return false;

            var usedKeys = new HashSet<string>(StringComparer.Ordinal);
            int limit = Math.Min(objects.Count, MaximumItemStackEntries);
            int emitted = 0;
            bool worldOrInstanceScope = parent.Path.StartsWith("world.", StringComparison.Ordinal)
                || parent.Path.StartsWith("gameInstance.", StringComparison.Ordinal);
            for (int i = 0; i < limit && WithinBudget() && targets.Count + observed.Count < MaximumFields; i++)
            {
                ulong stackAddr = objects[i];
                if (stackAddr == 0) continue;
                // Per-slot guard: protects this element's pointer + stack UObject + item definition pointer,
                // so unrelated additions/removals in other slots do not invalidate this item's StorageBinding.
                var itemGuards = new List<Godot4MemoryGuard>(arrayBaseGuards)
                {
                    new(arrayDataAddress + (ulong)i * sizeof(ulong), BitConverter.GetBytes(stackAddr))
                };
                if (reflection.ReadObject(stackAddr, itemGuards) is not { } stack
                    || stack.Class != matchedClass
                    || !reflection.IsOwnedSubobject(parent.Owner, stack, parent.RootOwnerAddress, allowTransient: true))
                    continue;

                if (reader.Read(stack.Address + (uint)nameProp.Offset, sizeof(ulong)) is not { Length: 8 } ptrBytes)
                    continue;
                ulong itemDefAddr = BoundedReader.U64(ptrBytes);
                if (!BoundedReader.Pointer(itemDefAddr)) continue;
                itemGuards.Add(new(stack.Address + (uint)nameProp.Offset, ptrBytes));
                if (reflection.ReadObject(itemDefAddr, itemGuards) is not { } itemDef
                    || reflection.Name(itemDef) is not { Length: > 0 } rawItemName)
                    continue;

                string key = rawItemName;
                if (!usedKeys.Add(key)) key = FormattableString.Invariant($"{key}#{i}");
                string itemPath = $"{Keyed(path, key)}.{countProp.Name}";
                if (itemPath.Length > 240 || published.Contains(itemPath)) continue;
                if (onlyField != null && !string.Equals(itemPath, onlyField, StringComparison.Ordinal)) continue;
                if (reflection.Scalar(stack, countProp, out _) is not { } scalar || !double.IsFinite(scalar.Value))
                    continue;

                bool isInt = scalar.Kind is NumberKind.Int32 or NumberKind.Int64 or NumberKind.Int16 or NumberKind.UInt16 or NumberKind.Byte;
                double maxVal = scalar.Kind switch
                {
                    NumberKind.Byte => byte.MaxValue,
                    NumberKind.Int16 => short.MaxValue,
                    NumberKind.UInt16 => ushort.MaxValue,
                    NumberKind.Int32 => int.MaxValue,
                    NumberKind.Float32 => float.MaxValue,
                    _ => 1_000_000_000_000d
                };
                string displayName = CleanAssetDisplayName(rawItemName);
                var attr = new EngineAttribute(itemPath, Numbers.Format(scalar.Bytes, scalar.Kind), scalar.Kind.ToString(),
                    Label: displayName,
                    Note: "已定位到所属 UE 物品堆叠对象的真实数量存储",
                    CanTrialWrite: canEdit, EditScope: canEdit ? "直接成员" : "",
                    EvidenceRank: scalar.Value > 0 ? 8 : 3,
                    CanLock: canEdit,
                    WriteUnavailableReason: canEdit ? "" : "单人归属或进程兼容性尚未确认。")
                {
                    ShowInQuickPanel = true,
                    SourceName = rawItemName,
                    Group = "背包",
                    Structure = new(parent.OwnerToken, "inventory_item", "runtime", false, false)
                };
                Godot4MemoryGuard[] contextGuards = worldOrInstanceScope
                    ? [.. owner.Guards, .. itemGuards]
                    : [.. owner.Guards, .. owner.PawnGuards, .. (vehicle?.Guards ?? []), .. itemGuards];
                var storage = new Godot4Storage(stack.Address + (uint)countProp.Offset, scalar.Bytes, attr,
                    ContextGuards: contextGuards);
                var trial = new Godot4TrialTarget(identity,
                    FormattableString.Invariant($"ue427:itemstack:{stack.Class:X}:{countProp.Offset}:{itemPath}"),
                    storage, 0, maxVal, isInt);
                observed.Add(trial with
                {
                    Storage = storage with
                    {
                        Field = attr with { StorageBinding = canEdit ? Godot4Trial.StorageBinding(trial) : null }
                    }
                });
                emitted++;
            }
            return emitted > 0;
        }

        // Generic UE native value-wrapper UObject map: TMap<Key, UWrapper*> where multiple owned values share
        // a tiny UClass (ObjectHeader+4..32B) with zero reflected FProperty descriptors and store a clean
        // Int32 or Float32 scalar immediately after the UObject header (+ObjectHeaderBytes).
        void ObserveNativeWrapperMapEntries(PendingNode parent, string mapFieldName, string mapPath,
            List<(Unreal427MapEntry Entry, Unreal427Object Child, List<Godot4MemoryGuard> EntryGuards)> wrappers,
            List<Godot4TrialTarget> observed)
        {
            int payloadOffset = reflection.ObjectHeaderBytes;
            string normMap = EngineFieldNames.Normalize(mapFieldName);
            bool isStorageMap = normMap.Contains("storage", StringComparison.Ordinal) || normMap.Contains("capacity", StringComparison.Ordinal);
            bool isResourceMap = isStorageMap
                || normMap.Contains("resource", StringComparison.Ordinal)
                || normMap.Contains("currency", StringComparison.Ordinal)
                || normMap.Contains("material", StringComparison.Ordinal)
                || normMap.Contains("supply", StringComparison.Ordinal)
                || normMap.Contains("stock", StringComparison.Ordinal)
                || normMap.Contains("money", StringComparison.Ordinal)
                || normMap.Contains("gold", StringComparison.Ordinal)
                || normMap.Contains("wallet", StringComparison.Ordinal);

            foreach (var group in wrappers.GroupBy(w => w.Child.Class))
            {
                var items = group.ToList();
                // Single-field refresh (onlyField) targets 1 entry; discovery requires >= 2 corroborated instances.
                if (onlyField == null && items.Count < 2) continue;

                var samples = new List<(Unreal427MapEntry Entry, Unreal427Object Child, List<Godot4MemoryGuard> Guards, byte[] Raw8)>(items.Count);
                bool allInt32 = true;
                bool allFloat32 = true;
                int nonZeroInt = 0;
                int nonZeroFloat = 0;
                var distinctInts = new HashSet<int>();

                foreach (var (entry, child, entryGuards) in items)
                {
                    if (reader.Read(child.Address + (uint)payloadOffset, 8) is not { Length: 8 } raw8)
                    {
                        allInt32 = false;
                        allFloat32 = false;
                        break;
                    }
                    int i32 = BitConverter.ToInt32(raw8, 0);
                    int hi32 = BitConverter.ToInt32(raw8, 4);
                    uint u32 = BitConverter.ToUInt32(raw8, 0);
                    float f32 = BitConverter.ToSingle(raw8, 0);

                    if (i32 < 0 || i32 > 10_000_000 || hi32 != 0)
                        allInt32 = false;
                    else
                    {
                        distinctInts.Add(i32);
                        if (i32 > 0) nonZeroInt++;
                    }

                    // IEEE-754 positive normal float in [0.0001f, 10_000_000f] starts at 0x38D1B717, disjoint from Int32 [1..10_000_000].
                    if (u32 != 0 && (u32 < 0x38D1B717u || !float.IsFinite(f32) || f32 < 0.0001f || f32 > 10_000_000f))
                        allFloat32 = false;
                    else if (u32 != 0)
                        nonZeroFloat++;

                    samples.Add((entry, child, entryGuards, raw8));
                }

                NumberKind? detectedKind = null;
                if (allInt32 && !allFloat32 && (onlyField != null || nonZeroInt >= 1))
                    detectedKind = NumberKind.Int32;
                else if (allFloat32 && !allInt32 && (onlyField != null || nonZeroFloat >= 1))
                    detectedKind = NumberKind.Float32;
                else if (allInt32 && allFloat32 && onlyField != null && nonZeroInt >= 1)
                    detectedKind = NumberKind.Int32;

                if (detectedKind is not { } kind) continue;
                bool isInt = kind == NumberKind.Int32;
                double maxVal = isInt ? int.MaxValue : float.MaxValue;

                foreach (var (entry, child, entryGuards, raw8) in samples)
                {
                    if (!WithinBudget() || targets.Count + observed.Count >= MaximumFields) break;
                    string itemPath = $"{Keyed(mapPath, entry.Key)}.Value";
                    if (itemPath.Length > 240 || published.Contains(itemPath)) continue;
                    if (onlyField != null && !string.Equals(itemPath, onlyField, StringComparison.Ordinal)) continue;

                    byte[] scalarBytes = raw8[..4];
                    double numericVal = isInt ? BitConverter.ToInt32(scalarBytes) : BitConverter.ToSingle(scalarBytes);
                    bool nonZero = numericVal > 0;
                    string cleanKey = CleanAssetDisplayName(entry.Key);
                    string normKey = EngineFieldNames.Normalize(cleanKey);
                    bool isPlaceholder = normKey.Contains("dummy", StringComparison.Ordinal)
                        || normKey.Contains("dumy", StringComparison.Ordinal)
                        || normKey.Contains("placeholder", StringComparison.Ordinal)
                        || normKey.Contains("unused", StringComparison.Ordinal)
                        || normKey.Contains("deprecated", StringComparison.Ordinal)
                        || normKey.Contains("mock", StringComparison.Ordinal);
                    string label = isStorageMap
                        ? (entry.Key.All(char.IsAsciiDigit) ? $"推测：储量上限 #{entry.Key}" : $"推测：储量 · {cleanKey}")
                        : isResourceMap
                            ? $"推测：资源 · {cleanKey}"
                            : $"推测：{cleanKey}";

                    var attr = new EngineAttribute(itemPath, Numbers.Format(scalarBytes, kind), kind.ToString(),
                        Label: label,
                        Note: "已定位到所属 UE 资源容器对象的真实原生标量存储",
                        CanTrialWrite: canEdit, EditScope: canEdit ? "直接成员" : "",
                        EvidenceRank: isPlaceholder && !nonZero ? 1 : isResourceMap ? (nonZero ? 9 : 4) : (nonZero ? 6 : 2),
                        CanLock: canEdit,
                        WriteUnavailableReason: canEdit ? "" : "单人归属或进程兼容性尚未确认。")
                    {
                        ShowInQuickPanel = true,
                        LiveLockTarget = canEdit && !isInt,
                        SourceName = entry.Key,
                        Group = !isPlaceholder && isResourceMap && nonZero ? "核心状态" : "",
                        Structure = new(parent.OwnerToken, "player_core", "runtime", false, false)
                    };
                    bool worldOrInstanceScope = parent.Path.StartsWith("world.", StringComparison.Ordinal)
                        || parent.Path.StartsWith("gameInstance.", StringComparison.Ordinal);
                    Godot4MemoryGuard[] contextGuards = worldOrInstanceScope
                        ? [.. owner.Guards, .. entryGuards]
                        : [.. owner.Guards, .. owner.PawnGuards, .. (vehicle?.Guards ?? []), .. entryGuards];
                    var storage = new Godot4Storage(child.Address + (uint)payloadOffset, scalarBytes, attr,
                        ContextGuards: contextGuards);
                    var trial = new Godot4TrialTarget(identity,
                        FormattableString.Invariant($"ue427:nativewrap:{child.Class:X}:{payloadOffset}:{itemPath}"),
                        storage, 0, maxVal, isInt);
                    observed.Add(trial with
                    {
                        Storage = storage with
                        {
                            Field = attr with { StorageBinding = canEdit ? Godot4Trial.StorageBinding(trial) : null }
                        }
                    });
                }
            }
        }

        static bool IsEngineSubsystemPackage(string packageName)
        {
            if (string.IsNullOrEmpty(packageName)) return false;
            foreach (string prefix in EngineSubsystemPackagePrefixes)
                if (packageName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        static int SubsystemGameplayRank(string className)
        {
            string norm = EngineFieldNames.Normalize(className);
            foreach (string noise in NoiseSubsystemTerms)
                if (norm.Contains(noise, StringComparison.Ordinal))
                    return -1;
            foreach (string high in HighPrioritySubsystemTerms)
                if (norm.Contains(high, StringComparison.Ordinal))
                    return 0;
            foreach (string gp in GameplaySubsystemTerms)
                if (norm.Contains(gp, StringComparison.Ordinal))
                    return 1;
            return -1;
        }

        static bool IsEnginePlumbingProperty(string name)
        {
            if (EngineInternalPlumbingProperties.Contains(name)) return true;
            // Blueprint Timeline auto-generated internal track variables end with _<32 hex chars>.
            if (name.Length > 34 && name[^33] == '_')
            {
                bool allHex = true;
                for (int i = name.Length - 32; i < name.Length; i++)
                {
                    char c = name[i];
                    if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f')))
                    {
                        allHex = false;
                        break;
                    }
                }
                if (allHex) return true;
            }
            return false;
        }

        static string CleanAssetDisplayName(string raw)
        {
            string s = raw;
            // Strip Unreal NewObject numeric instance suffix (e.g. BP_Item_Foo_C_2147479987 -> BP_Item_Foo_C).
            int lastUnderscore = s.LastIndexOf('_');
            if (lastUnderscore > 0 && lastUnderscore + 1 < s.Length)
            {
                var tail = s.AsSpan(lastUnderscore + 1);
                if (tail.Length >= 4 && tail.IndexOfAnyExceptInRange('0', '9') < 0)
                    s = s[..lastUnderscore];
            }
            if (s.StartsWith("BP_", StringComparison.OrdinalIgnoreCase)) s = s[3..];
            if (s.StartsWith("DA_", StringComparison.OrdinalIgnoreCase)) s = s[3..];
            if (s.StartsWith("Resource_", StringComparison.OrdinalIgnoreCase)) s = s[9..];
            else if (s.StartsWith("Item_", StringComparison.OrdinalIgnoreCase)) s = s[5..];
            if (s.EndsWith("_C", StringComparison.Ordinal) && s.Length > 2) s = s[..^2];
            return s.Length > 0 ? s : raw;
        }

        static bool IsSelectedOrHoveredPropertyName(string propertyName)
        {
            string norm = EngineFieldNames.Normalize(propertyName);
            return norm is ("selectedactor" or "hoveredactor" or "focusedactor" or "currenttarget"
                or "inspecteditem" or "hovereditem" or "selecteditem" or "selectedbuilding"
                or "selectedunit" or "activeweapon" or "equippedweapon" or "equippeditem"
                or "helditem" or "currenttool" or "focusedinteractable" or "hoveredobject");
        }

        void EnqueueSelectedOrHoveredObject(ulong address, string path, int depth,
            IReadOnlyList<Godot4MemoryGuard>? guards, ulong rootOwnerAddress)
        {
            if (scheduledObjects.Contains(address)) return;
            var childGuards = new List<Godot4MemoryGuard>(guards ?? []);
            if (reflection.ReadObject(address, childGuards) is not { IsInstance: true } child)
                return;
            if (IsNoiseComponent(reflection, child)) return;
            string ownerToken = ClassToken(reflection, child);
            Enqueue(child, path, ownerToken, "selected_object", depth, childGuards, rootOwnerAddress);
        }

        void EnqueueOwnedChild(Unreal427Object parent, ulong rootOwnerAddress, ulong address, string path, int depth,
            IReadOnlyList<Godot4MemoryGuard>? guards, bool allowTransient = false)
        {
            if (scheduledObjects.Contains(address)) return;
            var childGuards = new List<Godot4MemoryGuard>(guards ?? []);
            if (reflection.ReadObject(address, childGuards) is not { } child
                || !reflection.IsOwnedSubobject(parent, child, rootOwnerAddress, allowTransient))
                return;
            if (IsNoiseComponent(reflection, child)) return;
            string ownerToken = ClassToken(reflection, child);
            string topology = depth <= 1 ? "player_child" : "player_nested";
            Enqueue(child, path, ownerToken, topology, depth, childGuards, rootOwnerAddress);
        }

        void Enqueue(Unreal427Object value, string path, string ownerToken, string topology, int depth,
            IReadOnlyList<Godot4MemoryGuard>? guards = null, ulong rootOwnerAddress = 0)
        {
            if (scheduled < MaximumNodes && scheduledObjects.Add(value.Address))
            {
                pending.Enqueue(new(value.Address, value, value, rootOwnerAddress == 0 ? value.Address : rootOwnerAddress,
                    path, ownerToken, topology, depth, Guards: guards));
                scheduled++;
            }
        }

        void EnqueueInline(ulong address, Unreal427Object ownerObject, ulong rootOwnerAddress, string path, string ownerToken,
            string topology, int depth, Unreal427Property[] members, IReadOnlyList<Godot4MemoryGuard>? guards)
        {
            pending.Enqueue(new(address, null, ownerObject, rootOwnerAddress, path, ownerToken, topology, depth, members, Guards: guards));
            scheduled++;
        }

        bool GuardsUnchanged(IReadOnlyList<Godot4MemoryGuard>? guards) => guards == null || guards.All(reflection.Matches);

        bool AlreadyExposedManagerField(string name) => published.Contains($"vehicle.totals.{name}")
            || published.Contains($"vehicle.settings.{name}");

        static Unreal427Property[]? Sort(IReadOnlyList<Unreal427Property>? properties, bool settingsOnly = false)
        {
            if (properties == null) return null;
            IEnumerable<Unreal427Property> filtered = settingsOnly
                ? properties.Where(field => !field.Name.StartsWith("DEBUG_", StringComparison.OrdinalIgnoreCase)
                    && IsGameplaySettingName(field.Name))
                : properties;
            return filtered
                .OrderBy(field => settingsOnly && (MatchSettingsBoolLabel(field.Name) != null || MatchSettingsScalarLabel(field.Name) != null)
                    ? -4 : PropertyPriority(field))
                .ThenBy(field => field.Name, StringComparer.Ordinal).ToArray();
        }

        static int PropertyPriority(Unreal427Property field)
        {
            string normalized = EngineFieldNames.Normalize(field.Name);
            if (normalized == "basevalue") return -4;
            if (PriorityPropertyTerms.Any(term => normalized.Contains(term, StringComparison.Ordinal))) return -3;
            int priorBoost = RuntimePriorGuide.Default.ScoreFieldBoost("unreal", null, field.Name);
            if (priorBoost >= 18) return -2;
            if (priorBoost <= -15) return 50;
            if (field.Type is "ObjectProperty" or "MapProperty" or "StructProperty") return -1;
            return EngineFieldNames.MetadataHintPriority(field.Name);
        }

        static bool IsNoiseComponent(Unreal427Reflection reflection, Unreal427Object candidate)
        {
            foreach (string noiseType in NoiseEngineTypes)
                if (reflection.IsEngineType(candidate, noiseType)) return true;
            return false;
        }

        static string ClassToken(Unreal427Reflection reflection, Unreal427Object obj)
        {
            string? className = reflection.ReadObject(obj.Class) is { } cls ? reflection.Name(cls) : null;
            if (string.IsNullOrEmpty(className)) return "component";
            if (className.StartsWith("BP_", StringComparison.OrdinalIgnoreCase)) className = className[3..];
            if (className.EndsWith("_C", StringComparison.OrdinalIgnoreCase)) className = className[..^2];
            string token = EngineFieldNames.Normalize(className);
            return token.Length > 0 ? token : "component";
        }

        static string Indexed(string path, int index) => FormattableString.Invariant($"{path}[{index}]");
        static string Keyed(string path, string key) => FormattableString.Invariant($"{path}[{key}]");

        static string? ExtractBracketKey(string path)
        {
            int open = path.LastIndexOf('[');
            if (open < 0 || !path.EndsWith(']') || open + 1 >= path.Length - 1) return EngineFieldNames.DictionaryKey(path);
            return path[(open + 1)..^1];
        }

        static string TrimAssetPrefix(string key) =>
            key.Length > 3 && key[2] == '_' && char.IsAsciiLetterUpper(key[0]) && char.IsAsciiLetterUpper(key[1])
                ? key[3..] : key;

        bool WithinBudget() => targets.Count < MaximumFields && reader.Bytes - startBytes < MaximumSampleBytes
            && reader.Watch.Elapsed.TotalMilliseconds - startTime < MaximumSampleMilliseconds;
    }
}
