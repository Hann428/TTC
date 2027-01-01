// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;

namespace CheatL.GodotProbe;

internal sealed record Unreal427LocalPlayer(Unreal427Object Engine, Unreal427Object Viewport, Unreal427Object World,
    Unreal427Object Instance, Unreal427Object Player, Unreal427Object Controller, Unreal427Object Pawn, bool Standalone,
    IReadOnlyList<Godot4MemoryGuard> Guards, IReadOnlyList<Godot4MemoryGuard> PawnGuards)
{
    internal static Unreal427LocalPlayer? Discover(Unreal427Reflection reflection, out Unreal427Object? engineRoot)
    {
        engineRoot = null;
        // Large UE4/UE5 worlds (130k–1M+ UObjects) would exhaust the read budget scanning the entire GUObjectArray
        // just to confirm a single UGameEngine. Check .data global pointers (GEngine) first, then scan chunk-by-chunk.
        if (reflection.ObjectCountTotal > 131_072)
        {
            if (reflection.FindGlobalEngineInstances("GameEngine", maximum: 4) is { Count: > 0 } globalEngines)
            {
                if (TrySelectUniquePlayer(reflection, globalEngines, out engineRoot, out var fromGlobal))
                    return fromGlobal;
                if (globalEngines.Count > 1) return null;
            }

            const int chunkSize = 65536;
            int total = reflection.ObjectCountTotal;
            for (int start = 0; start < total; start += chunkSize)
            {
                int end = Math.Min(total, start + chunkSize);
                if (reflection.FindEngineInstancesInRange("GameEngine", maximum: 4, start, end) is not { Count: > 0 } chunkEngines)
                    continue;
                if (TrySelectUniquePlayer(reflection, chunkEngines, out engineRoot, out var fromChunk))
                    return fromChunk;
                if (chunkEngines.Count > 1) return null;
            }
            return null;
        }

        if (reflection.FindEngineInstances("GameEngine", maximum: 4) is not { } engines) return null;
        TrySelectUniquePlayer(reflection, engines, out engineRoot, out var current);
        return current;
    }

    static bool TrySelectUniquePlayer(Unreal427Reflection reflection, IReadOnlyList<Unreal427Object> engines,
        out Unreal427Object? engineRoot, out Unreal427LocalPlayer? current)
    {
        engineRoot = engines is [var soleEngine] ? soleEngine : null;
        current = null;
        foreach (var engine in engines)
        {
            if (Read(reflection, engine) is not { } player) continue;
            if (current != null)
            {
                current = null;
                engineRoot = null;
                return false;
            }
            current = player;
        }
        engineRoot ??= current?.Engine;
        return current != null;
    }

    internal static Unreal427LocalPlayer? Read(Unreal427Reflection reflection, Unreal427Object originalEngine)
    {
        var guards = new List<Godot4MemoryGuard>();
        if (reflection.ReadObject(originalEngine.Address, guards) != originalEngine || !originalEngine.IsInstance
            || Follow(originalEngine, "GameViewport", "GameViewportClient") is not { } viewport
            || Follow(viewport, "World", "World") is not { } world
            || Follow(viewport, "GameInstance", "GameInstance") is not { } instance
            || reflection.Reference(world, "OwningGameInstance", guards) != instance.Address
            || reflection.SingleObjectArray(instance, "LocalPlayers", guards) is not { } local
            || As(local, "LocalPlayer", guards) is not { } player
            || Follow(player, "PlayerController", "PlayerController") is not { } controller
            || reflection.Reference(controller, "Player", guards) != player.Address
            || !InWorld(controller, world, guards))
            return null;

        bool standalone = reflection.Reference(world, "NetDriver", guards) == 0
            && reflection.Reference(world, "DemoNetDriver", guards) == 0
            && reflection.Reference(controller, "NetConnection", guards) == 0;
        var pawnGuards = new List<Godot4MemoryGuard>();
        if (Follow(controller, "Pawn", "Pawn", pawnGuards) is not { } pawn
            || reflection.Reference(pawn, "Controller", pawnGuards) != controller.Address
            || !InWorld(pawn, world, pawnGuards)) return null;
        return new(originalEngine, viewport, world, instance, player, controller, pawn, standalone, guards, pawnGuards);

        Unreal427Object? As(ulong address, string type, List<Godot4MemoryGuard> context) =>
            reflection.ReadObject(address, context) is { IsInstance: true } value && reflection.IsEngineType(value, type)
                ? value : null;
        Unreal427Object? Follow(Unreal427Object value, string field, string type, List<Godot4MemoryGuard>? context = null)
        {
            var path = context ?? guards;
            return reflection.Reference(value, field, path) is { } address ? As(address, type, path) : null;
        }
        bool InWorld(Unreal427Object actor, Unreal427Object expectedWorld, List<Godot4MemoryGuard> context) =>
            As(actor.Outer, "Level", context) is { } level && reflection.Reference(level, "OwningWorld", context) == expectedWorld.Address;
    }
}

internal sealed record Unreal427VehicleScalar(Unreal427Object Store, Unreal427Property Field, NumberKind Kind, byte[] Bytes,
    double Value);
internal sealed record Unreal427VehicleResource(string Link, Unreal427VehicleScalar Amount, Unreal427VehicleScalar? Capacity,
    IReadOnlyList<Godot4MemoryGuard> Guards, Unreal427Boolean? Control = null);
internal sealed record Unreal427UnreadableVehicleRule(Unreal427Object Store, Unreal427Boolean Control,
    IReadOnlyList<Godot4MemoryGuard> Guards);
internal sealed record Unreal427VehicleOwner(Unreal427Object Actor, Unreal427Object? Manager,
    IReadOnlyList<Godot4MemoryGuard> Guards)
{
    internal static Unreal427VehicleOwner? Managed(Unreal427Reflection reflection, Unreal427LocalPlayer player)
    {
        var rootGuards = new List<Godot4MemoryGuard>();
        if (RegisteredServices(reflection, player, rootGuards) is not { } managers)
            return null;

        Unreal427VehicleOwner? current = null;
        foreach (ulong address in managers.Distinct())
        {
            if (address == 0) continue;
            var guards = new List<Godot4MemoryGuard>(rootGuards);
            if (reflection.ReadObject(address, guards) is not { IsInstance: true } manager
                || manager.Outer != player.Instance.Address
                || reflection.ReadObject(manager.Class) is not { } type
                || ServiceRole(reflection.Name(type)) is not ("vehiclemanager" or "carmanager" or "vehicleservice"
                    or "carservice" or "vehiclesubsystem" or "carsubsystem")
                || reflection.Properties(manager) is not { } fields)
                continue;

            foreach (var link in fields.Where(field => field.Type == "ObjectProperty" && IsCurrentVehicleLink(field.Name)))
            {
                var linkGuards = new List<Godot4MemoryGuard>(guards);
                if (reflection.Reference(manager, link, linkGuards) is not (> 0 and var actorAddress)
                    || reflection.ReadObject(actorAddress, linkGuards) is not { IsInstance: true } actor
                    || !reflection.IsEngineType(actor, "Actor")
                    || reflection.ReadObject(actor.Outer, linkGuards) is not { IsInstance: true } level
                    || !reflection.IsEngineType(level, "Level")
                    || reflection.Reference(level, "OwningWorld", linkGuards) != player.World.Address)
                    continue;
                if (current != null) return null;
                current = new(actor, manager, linkGuards);
            }
        }
        return current;
    }


    internal static IReadOnlyList<ulong>? RegisteredServices(Unreal427Reflection reflection, Unreal427LocalPlayer player,
        List<Godot4MemoryGuard>? guards = null)
    {
        if (reflection.Properties(player.Instance) is not { } properties) return null;
        var roots = properties.Where(field => field.Type == "ArrayProperty"
            && EngineFieldNames.Normalize(field.Name) is "activemanagers" or "activeservices" or "activesubsystems"
                or "vehiclemanagers" or "vehicleservices").Take(2).ToArray();
        return roots is [var registry] ? reflection.ObjectArray(player.Instance, registry, 64, guards) : null;
    }

    internal static string ServiceRole(string? type)
    {
        if (type == null) return "";
        if (type.StartsWith("BP_", StringComparison.OrdinalIgnoreCase)) type = type[3..];
        if (type.EndsWith("_C", StringComparison.OrdinalIgnoreCase)) type = type[..^2];
        return EngineFieldNames.Normalize(type);
    }

    static bool IsCurrentVehicleLink(string name)
    {
        string role = EngineFieldNames.Normalize(name);
        if (role.EndsWith("actor", StringComparison.Ordinal)) role = role[..^5];
        else if (role.EndsWith("pawn", StringComparison.Ordinal)) role = role[..^4];
        return role is "currentvehicle" or "activevehicle" or "playervehicle" or "ownedvehicle" or "newvehicle"
            or "currentcar" or "activecar" or "playercar" or "ownedcar" or "newcar";
    }
}

internal static class Unreal427PlayerHealthObservation
{
    internal static EngineAttribute[] Read(Unreal427Reflection reflection, Unreal427LocalPlayer player)
        => ReadTargets(reflection, player, "readonly", null, canEdit: false)
            .Select(target => target.Storage.Field with { CanTrialWrite = false, CanLock = false, StorageBinding = null })
            .ToArray();

    internal static Godot4TrialTarget[] ReadTargets(Unreal427Reflection reflection, Unreal427LocalPlayer player,
        string identity, Unreal427VehicleOwner? vehicle, bool canEdit)
    {
        var rootGuards = new List<Godot4MemoryGuard>();
        if (!player.Standalone || Unreal427VehicleOwner.RegisteredServices(reflection, player, rootGuards) is not { } managers)
            return [];

        var targets = new List<Godot4TrialTarget>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (ulong address in managers.Distinct())
        {
            var managerGuards = new List<Godot4MemoryGuard>(rootGuards);
            if (address == 0 || reflection.ReadObject(address, managerGuards) is not { IsInstance: true } manager
                || manager.Outer != player.Instance.Address || reflection.ReadObject(manager.Class) is not { } type
                || Unreal427VehicleOwner.ServiceRole(reflection.Name(type)) is not ("resourcemanager" or "resourceservice"
                    or "resourcesubsystem" or "playerresourcemanager")
                || reflection.Properties(manager) is not { } fields)
                continue;
            foreach (var link in fields.Where(field => field.Type == "ObjectProperty"))
            {
                string linkRole = EngineFieldNames.Normalize(link.Name);
                bool isHealth = linkRole is "playerhealth" or "characterhealth" or "avatarhealth" or "pawnhealth";
                var resourceGuards = new List<Godot4MemoryGuard>(managerGuards);
                if (reflection.Reference(manager, link, resourceGuards) is not (> 0 and var targetAddr)
                    || reflection.ReadObject(targetAddr, resourceGuards) is not { IsInstance: true } resource
                    || resource.Outer != manager.Address
                    || reflection.Properties(resource) is not { } members)
                    continue;

                var amounts = members.Where(field => EngineFieldNames.Normalize(field.Name) is "current" or "currentvalue").Take(2).ToArray();
                var limits = members.Where(field => EngineFieldNames.Normalize(field.Name) is "maximum" or "max" or "capacity").Take(2).ToArray();
                if (amounts is not [var amount] || reflection.Scalar(resource, amount, out _) is not { Value: >= 0 } current
                    || !double.IsFinite(current.Value))
                    continue;

                string basePath = $"player.resources.{link.Name}";
                string ownerToken = linkRole.Length > 0 ? linkRole : "resource";
                string genericBase = ResourceDisplayName(linkRole);
                bool isCoreResource = isHealth || linkRole is "fuel" or "carfuel" or "vehiclefuel"
                    or "battery" or "carbattery" or "vehiclebattery" or "charge" or "carcharge" or "carlim" or "lim"
                    or "carhealth" or "vehiclehealth" or "shield" or "playershield" or "stamina" or "playerstamina";
                if (isHealth)
                {
                    AddResourceTarget($"{basePath}.{amount.Name}", amount, current.Bytes, current.Kind, "当前生命",
                        new("M-0232", "current_state", "current_object", ["attributes"], "adapter_contract"), 10, "player_core", "核心状态");
                }
                else
                {
                    string curTitle = genericBase.Length > 0 ? $"推测：{genericBase}（当前）" : "";
                    bool promoteCore = isCoreResource && current.Value > 0;
                    AddResourceTarget($"{basePath}.{amount.Name}", amount, current.Bytes, current.Kind, curTitle,
                        null, promoteCore ? 9 : genericBase.Length > 0 ? 8 : 7,
                        promoteCore ? "player_core" : "player_child", promoteCore ? "核心状态" : "");
                }

                if (limits is [var limit] && reflection.Scalar(resource, limit, out _) is { Value: > 0 } maximum
                    && double.IsFinite(maximum.Value) && maximum.Kind == current.Kind)
                {
                    if (isHealth)
                    {
                        AddResourceTarget($"{basePath}.{limit.Name}", limit, maximum.Bytes, maximum.Kind, "最大生命",
                            new("M-0233", "current_state", "current_object", ["attributes"], "adapter_contract"), 9, "player_core", "核心状态");
                    }
                    else
                    {
                        string maxTitle = genericBase.Length > 0 ? $"推测：{genericBase}（上限）" : "";
                        AddResourceTarget($"{basePath}.{limit.Name}", limit, maximum.Bytes, maximum.Kind, maxTitle,
                            null, isCoreResource ? 8 : genericBase.Length > 0 ? 7 : 6,
                            isCoreResource ? "player_core" : "player_child", "");
                    }
                }

                void AddResourceTarget(string fieldPath, Unreal427Property member, byte[] data, NumberKind kind,
                    string title, AttributeMeaning? meaning, int rank, string topology, string group)
                {
                    if (!seenNames.Add(fieldPath)) return;
                    double maxVal = kind switch
                    {
                        NumberKind.Int32 => int.MaxValue,
                        NumberKind.Int64 => 1_000_000_000_000d,
                        NumberKind.Float32 => float.MaxValue,
                        _ => double.MaxValue
                    };
                    var field = new EngineAttribute(fieldPath, Numbers.Format(data, kind), kind.ToString(),
                        Label: title, Note: "当前单人会话中所属资源对象的实时存储",
                        CanTrialWrite: canEdit, EditScope: "直接成员", Meaning: meaning,
                        EvidenceRank: rank, CanLock: canEdit,
                        WriteUnavailableReason: canEdit ? "" : "单人归属或进程兼容性尚未确认。")
                    {
                        ShowInQuickPanel = true,
                        LiveLockTarget = canEdit,
                        Group = group,
                        Structure = new(ownerToken, topology, "runtime", false, false)
                    };
                    Godot4MemoryGuard[] contextGuards =
                    [
                        .. player.Guards,
                        .. (vehicle?.Guards ?? []),
                        .. resourceGuards
                    ];
                    var storage = new Godot4Storage(resource.Address + (uint)member.Offset, data, field,
                        ContextGuards: contextGuards);
                    var trial = new Godot4TrialTarget(identity,
                        FormattableString.Invariant($"ue427:res:{resource.Class:X}:{member.Offset}:{fieldPath}"),
                        storage, 0, maxVal, kind is NumberKind.Int32 or NumberKind.Int64);
                    targets.Add(trial with
                    {
                        Storage = storage with { Field = field with { StorageBinding = Godot4Trial.StorageBinding(trial) } }
                    });
                }
            }
        }
        return targets.ToArray();
    }

    static string ResourceDisplayName(string role) => role switch
    {
        "fuel" or "carfuel" or "vehiclefuel" => "燃油量",
        "battery" or "carbattery" or "vehiclebattery" or "charge" or "carcharge" or "carlim" or "lim" => "电池电量",
        "carhealth" or "vehiclehealth" => "车辆耐久",
        "playerhealthrate" => "生命回复速率",
        "carhealthrate" or "vehiclehealthrate" => "车辆回复速率",
        "shield" or "playershield" => "护盾",
        "stamina" or "playerstamina" => "耐力",
        "oxygen" or "playeroxygen" => "氧气",
        "radiation" or "playerradiation" => "辐射值",
        "hunger" => "饥饿度",
        "thirst" => "口渴度",
        _ => ""
    };
}

internal sealed record Unreal427VehicleObservation(Unreal427VehicleOwner Vehicle, Unreal427VehicleResource? Fuel,
    Unreal427VehicleResource? Charge, Unreal427VehicleResource? FuelTotal, Unreal427VehicleResource? ChargeTotal,
    IReadOnlyList<Unreal427UnreadableVehicleRule> UnreadableRules)
{
    static readonly string[] FuelLinks = ["fuel", "fuelcomponent", "fueltank", "fueltankcomponent"];
    static readonly string[] BatteryLinks = ["battery", "batterycomponent", "batterychargecomponent"];
    static readonly string[] FuelAmounts = ["fuelliters", "fuellitres", "fuelvolume", "fuelamount", "currentfuel", "fuellevel"];
    static readonly string[] FuelCapacities = ["capacityliters", "capacitylitres", "fuelcapacity", "maximumfuel", "maxfuel"];
    static readonly string[] BatteryAmounts = ["batterycharge", "currentcharge", "chargeamount", "charge"];
    static readonly string[] BatteryCapacities = ["batterycapacity", "chargecapacity", "maxcharge", "maximumcharge"];
    static readonly string[] TotalFuelAmounts = ["aggregatefuelcurrent", "totalcurrentfuel", "totalfuelamount"];
    static readonly string[] TotalFuelCapacities = ["aggregatefuelmax", "totalfuelcapacity", "totalmaximumfuel"];
    static readonly string[] TotalBatteryAmounts = ["aggregatebatterycurrent", "totalcurrentcharge", "totalbatterycharge"];
    static readonly string[] TotalBatteryCapacities = ["aggregatebatterymax", "totalchargecapacity", "totalbatterycapacity"];
    static readonly HashSet<string> InfiniteFuelSetters =
        ["setinfinitefuel", "setinfinitegas", "setscriptinfinitefuel", "setscriptinfinitegas"];
    static readonly HashSet<string> InfiniteBatterySetters =
        ["setinfinitebattery", "setinfinitecharge", "setscriptinfinitebattery", "setscriptinfinitecharge"];

    internal static Unreal427VehicleObservation? Read(Unreal427Reflection reflection, Unreal427LocalPlayer owner,
        bool exerciseExperimentalResourceSwitches = false)
    {
        var possessed = Read(reflection, new Unreal427VehicleOwner(owner.Pawn, null, []), exerciseExperimentalResourceSwitches);
        return possessed ?? (owner.Standalone && Unreal427VehicleOwner.Managed(reflection, owner) is { } managed
            ? Read(reflection, managed, exerciseExperimentalResourceSwitches) : null);
    }

    static Unreal427VehicleObservation? Read(Unreal427Reflection reflection, Unreal427VehicleOwner vehicle,
        bool exerciseExperimentalResourceSwitches)
    {
        if (reflection.Properties(vehicle.Actor) is not { } fields) return null;
        var fuel = FindStore(FuelLinks, FuelAmounts, FuelCapacities);
        var battery = FindStore(BatteryLinks, BatteryAmounts, BatteryCapacities);
        List<Unreal427UnreadableVehicleRule>? unreadableRules = null;
        if (fuel != null && fuel.Amount.Store == battery?.Amount.Store)
            return null;
        Unreal427VehicleResource? fuelTotal = null, chargeTotal = null;
        if ((fuel == null || battery == null) && vehicle.Manager is { } manager
            && reflection.Properties(manager) is { } managerFields)
        {
            if (fuel == null)
                fuel = FindManagedResource(manager, managerFields, TotalFuelAmounts, TotalFuelCapacities, InfiniteFuelSetters, out fuelTotal);
            if (battery == null)
                battery = FindManagedResource(manager, managerFields, TotalBatteryAmounts, TotalBatteryCapacities, InfiniteBatterySetters, out chargeTotal);
        }
        if (fuel == null && battery == null && fuelTotal == null && chargeTotal == null
            || fuel?.Control is { } fuelControl
            && fuelControl.Field.Offset == battery?.Control?.Field.Offset
            || unreadableRules?.Any(rule => rule.Control.Field.Offset == fuel?.Control?.Field.Offset
                || rule.Control.Field.Offset == battery?.Control?.Field.Offset) == true)
            return null;
        return new(vehicle, fuel, battery, fuelTotal, chargeTotal, unreadableRules ?? []);

        Unreal427VehicleResource? FindStore(string[] links, string[] amounts, string[] capacities)
        {
            var candidates = fields.Where(field => field.Type == "ObjectProperty"
                && links.Contains(EngineFieldNames.Normalize(field.Name))).Take(2).ToArray();
            var guards = new List<Godot4MemoryGuard>();
            if (candidates is not [var link] || reflection.Reference(vehicle.Actor, link, guards) is not { } address
                || reflection.ReadObject(address, guards) is not { IsInstance: true } store || store.Outer != vehicle.Actor.Address
                || !reflection.IsEngineType(store, "ActorComponent") || reflection.Properties(store) is not { } properties
                || FindScalar(store, properties, amounts, out _) is not { } amount)
                return null;
            var capacity = FindScalar(store, properties, capacities, out _);
            if (capacity is { Value: <= 0 }) return null;
            if (capacity != null)
                guards.Add(new(store.Address + (uint)capacity.Field.Offset, capacity.Bytes));
            return new(link.Name, amount, capacity, guards);
        }

        Unreal427VehicleResource? FindManagedResource(Unreal427Object manager, IReadOnlyList<Unreal427Property> properties,
            string[] currentNames, string[] maximumNames, IReadOnlySet<string> setters, out Unreal427VehicleResource? total)
        {
            var current = FindScalar(manager, properties, currentNames, out bool currentUnreadable);
            var capacity = FindScalar(manager, properties, maximumNames, out bool capacityUnreadable);
            total = current != null && capacity is { Value: > 0 } ? new("totals", current, capacity, []) : null;
            // A setter that assigns a flag establishes storage, not a verified resource effect.
            if (!exerciseExperimentalResourceSwitches) return null;
            if (current == null && !currentUnreadable || capacity is not { Value: > 0 } && !capacityUnreadable)
                return null;

            var guards = new List<Godot4MemoryGuard>();
            if (reflection.DirectBooleanSetter(manager, properties, setters, guards) is not { } control) return null;
            if (current != null && capacity != null) return new("controls", current, capacity, guards, control);
            (unreadableRules ??= []).Add(new(manager, control, guards));
            return null;
        }

        Unreal427VehicleScalar? FindScalar(Unreal427Object store, IReadOnlyList<Unreal427Property> properties, string[] names,
            out bool unreadable)
        {
            unreadable = false;
            var matches = properties.Where(field => names.Contains(EngineFieldNames.Normalize(field.Name))).Take(2).ToArray();
            return matches is [var field] && reflection.Scalar(store, field, out unreadable) is { Value: >= 0 } scalar
                ? new(store, field, scalar.Kind, scalar.Bytes, scalar.Value) : null;
        }
    }
}
