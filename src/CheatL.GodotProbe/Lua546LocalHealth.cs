// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;

namespace CheatL.GodotProbe;

// Name families guide traversal. A local controller and current scene must independently refer to the same actor.
internal static class Lua546LocalHealth
{
    static readonly string[] ScopeNames = ["game", "session", "simulation", "runtime", "campaign", "expedition", "match", "dungeon"];
    static readonly string[] SceneNames = ["scene", "world", "room", "sector", "level"];
    static readonly string[] ControlNames = ["input", "console", "control", "controller", "controllers", "users", "local", "pilot"];
    static readonly string[] MembershipNames = ["entities", "ents", "actors", "residents", "sceneentities"];
    static readonly string[] JoinedPlayerNames = ["allplayers", "activeplayers", "sceneplayers", "joinedplayers"];
    static readonly string[] ActorNames = ["userplayer", "localplayer", "controlledactor", "controlledpawn", "avatar", "pawn"];
    static readonly string[] DeviceNames = ["userdevice", "inputdevice", "device"];
    static readonly string[] HealthNames = ["health", "life", "hitpoints", "hp"];
    static readonly string[] ComponentNames = ["components", "stats", "attributes"];
    static readonly string[] BacklinkNames = ["owner", "inst", "instance", "actor", "entity", "self"];
    static readonly string[] IdNames = ["GUID", "guid", "id", "ID", "key"];
    static readonly string[] SceneVersionNames = ["room_generation", "sceneGeneration", "scene_epoch", "stamp"];
    static readonly string[] CurrentNames = ["current_health", "currentHealth", "current_hp", "currentHp", "current", "current_value"];
    static readonly string[] MaximumNames = ["effectiveMaxHealth", "effective_max_health", "effective_maximum_health",
        "effectiveMaximum", "effective_max", "effective_cap", "effectiveCapacity"];
    static readonly string[] RejectedActorFlags = ["_netinlimbo", "_entity_remove_state", "is_spectating", "is_removed", "is_destroying"];
    const int MaximumScopes = 16, MaximumControllerTables = 96, MaximumControlDepth = 4;

    internal static LocalHealthReading? Read(Lua546MemoryReader lua, ulong globals)
    {
        var matches = new HashSet<LocalHealthReading>();
        var root = lua.NamedTables(globals, 8192);
        var scopes = new[] { globals }.Concat(Tables(root, ScopeNames)).Distinct().Take(MaximumScopes + 1).ToArray();
        if (scopes.Length > MaximumScopes) return null;
        foreach (ulong scope in scopes)
        {
            var links = scope == globals ? root : lua.NamedTables(scope, 512);
            ulong[] scenes = Tables(links, SceneNames).Distinct().Take(3).ToArray();
            ulong[] controls = Tables(links, ControlNames).Distinct().Take(5).ToArray();
            if (scenes is not [var scene] || controls.Length is 0 or > 4) continue;
            if (Truthy(lua.Field(scene, "is_destroying"))) continue;
            var controlled = FindControlled(lua, controls);
            if (controlled is not { } local) continue;
            var actorStatus = lua.Fields(local.Actor, RejectedActorFlags);
            if (actorStatus.Values.Any(Truthy)) continue;
            if (!TryInteger(lua, local.Actor, IdNames, out long? id) || id is null
                || !ControllerIdentityAgrees(lua, local.Controller, local.Actor))
                continue;

            var sceneTables = lua.NamedTables(scene, 512);
            ulong[] joined = Tables(links, JoinedPlayerNames).Distinct().Take(2).ToArray();
            if (joined.Length == 0)
                joined = Tables(sceneTables, JoinedPlayerNames).Distinct().Take(2).ToArray();
            IReadOnlyList<ulong> activeActors = [];
            if (joined is [var activePlayers])
            {
                try { activeActors = lua.IndexedTables(activePlayers, 64); }
                catch (InvalidDataException) { }
            }
            ulong[] inScene = Tables(sceneTables, MembershipNames).Distinct().Take(2).ToArray();
            if (inScene is not [var members])
            {
                if (inScene.Length != 0) continue;
                ulong[] registries = Tables(links, MembershipNames).Distinct().Take(2).ToArray();
                if (registries is not [var registry] || !TryInteger(lua, scene, IdNames, out long? activeId)
                    || activeId is not long sceneId
                    || lua.IntegerEntry(registry, sceneId) != new Lua546MemoryReader.Value(Lua546MemoryReader.TableTag, scene))
                    continue;
                if (activeActors.Count(actor => actor == local.Actor) != 1
                    || !HasIndependentSceneReference(lua, links, scene))
                    continue;
                members = registry;
            }
            if (lua.IntegerEntry(members, id.Value) != new Lua546MemoryReader.Value(Lua546MemoryReader.TableTag, local.Actor))
                continue;
            if (!TryInteger(lua, scene, SceneVersionNames, out long? generation)
                || !TryInteger(lua, local.Actor, SceneVersionNames, out long? actorGeneration)
                || (generation is not null && actorGeneration != generation))
                continue;

            var actorTables = lua.NamedTables(local.Actor, 512);
            ulong[] componentGroups = Tables(actorTables, ComponentNames).Distinct().Take(5).ToArray();
            if (componentGroups.Length > 4) continue;
            var healthTables = Tables(actorTables, HealthNames)
                .Concat(componentGroups
                    .SelectMany(table => Tables(lua.NamedTables(table, 512), HealthNames)))
                .Distinct().Take(2).ToArray();
            if (healthTables is not [var health]
                || Tables(lua.NamedTables(health, 256), BacklinkNames).Distinct().Take(2).ToArray() is not [var owner]
                || owner != local.Actor)
                continue;
            var current = lua.Fields(health, CurrentNames).Where(field => !field.Value.IsNil).Take(2).ToArray();
            if (current is not [var field] || field.Value.Tag is not (Lua546MemoryReader.IntegerTag or Lua546MemoryReader.FloatTag))
                continue;
            var value = field.Value;
            var numberKind = value.Tag == Lua546MemoryReader.IntegerTag ? NumberKind.Int64 : NumberKind.Float64;
            if (EngineFieldNames.HealthRoleClue("health." + field.Key, numberKind) != HealthNameClue.Current
                || !double.IsFinite(value.Number()) || value.Number() < 0)
                continue;
            var maximum = ReadMaximum(lua, health, value.Number());
            bool singlePlayer = activeActors.Count == 1 && activeActors[0] == local.Actor;
            var run = singlePlayer ? ReadRun(lua, scope, links, scene, local) : default;
            matches.Add(new(scene, generation, local.Controller, local.Actor, health, field.Key, value, maximum,
                singlePlayer, run.Binding, run.State));
        }
        return matches.Count == 1 ? matches.Single() : null;
    }

    static MaximumReading? ReadMaximum(Lua546MemoryReader lua, ulong health, double current)
    {
        var fields = lua.Fields(health, MaximumNames).Where(field => !field.Value.IsNil).Take(2).ToArray();
        if (fields is not [var field] || field.Value.Tag is not (Lua546MemoryReader.IntegerTag or Lua546MemoryReader.FloatTag))
            return null;
        var kind = field.Value.Tag == Lua546MemoryReader.IntegerTag ? NumberKind.Int64 : NumberKind.Float64;
        double value = field.Value.Number();
        return EngineFieldNames.HealthRoleClue("health." + field.Key, kind) == HealthNameClue.EffectiveMaximum
            && double.IsFinite(value) && value > 0 && value >= current ? new(field.Key, field.Value) : null;
    }

    static (ulong Controller, ulong Actor)? FindControlled(Lua546MemoryReader lua, ulong[] roots)
    {
        var queue = new Queue<(ulong Table, int Depth)>(roots.Select(root => (root, 0)));
        var visited = new HashSet<ulong>();
        var players = new HashSet<(ulong Controller, ulong Actor)>();
        while (queue.TryDequeue(out var item))
        {
            if (!visited.Add(item.Table)) continue;
            if (visited.Count > MaximumControllerTables) return null;
            var links = lua.NamedTables(item.Table, 512);
            if (Tables(links, ActorNames).Distinct().Take(2).ToArray() is [var actor])
            {
                if (Tables(links, DeviceNames).Distinct().Take(2).ToArray() is [_])
                    players.Add((item.Table, actor));
            }
            ulong[] nextTables = Tables(links, ControlNames).Concat(lua.IndexedTables(item.Table, 512))
                .Distinct().Where(table => !visited.Contains(table)).ToArray();
            if (item.Depth == MaximumControlDepth && nextTables.Length > 0) return null;
            foreach (ulong next in nextTables)
                queue.Enqueue((next, item.Depth + 1));
        }
        return players.Count == 1 ? players.Single() : null;
    }

    static bool Truthy(Lua546MemoryReader.Value value) => !value.IsNil && value.Tag != 1;

    static bool ControllerIdentityAgrees(Lua546MemoryReader lua, ulong controller, ulong actor)
    {
        var local = lua.Fields(controller, IdNames);
        var player = lua.Fields(actor, IdNames);
        foreach (string name in IdNames)
        {
            var localId = local[name];
            var playerId = player[name];
            if (!localId.IsNil && !playerId.IsNil
                && (localId.Tag != Lua546MemoryReader.IntegerTag || localId != playerId))
                return false;
        }
        return true;
    }

    static bool HasIndependentSceneReference(Lua546MemoryReader lua, IReadOnlyList<(string Name, ulong Table)> links, ulong scene)
    {
        ulong[] containers = Tables(links, ScopeNames).Where(table => table != scene).Distinct().Take(MaximumScopes + 1).ToArray();
        return containers.Length <= MaximumScopes
            && containers.Any(container => Tables(lua.NamedTables(container, 512), SceneNames).Contains(scene));
    }

    static RunReading ReadRun(Lua546MemoryReader lua, ulong root, IReadOnlyList<(string Name, ulong Table)> links, ulong scene,
        (ulong Controller, ulong Actor) player)
    {
        ulong[] scopes = Tables(links, ScopeNames).Prepend(root).Distinct().Take(MaximumScopes + 2).ToArray();
        if (scopes.Length > MaximumScopes + 1) return default;
        try
        {
            var owner = lua.Fields(player.Controller, "user_id", "id", "inst");
            var user = owner["user_id"].IsNil ? owner["id"] : owner["user_id"];
            if (user.Tag != Lua546MemoryReader.IntegerTag || user.Integer() < 0) return default;
            var instance = owner["inst"];
            bool hasOwner = instance.Tag == Lua546MemoryReader.TableTag
                && lua.Field(instance.Payload, "user") == new Lua546MemoryReader.Value(Lua546MemoryReader.TableTag, player.Controller);
            if (!hasOwner && lua.Field(player.Actor, "user_id") != user) return default;

            var runs = new HashSet<RunBinding>();
            bool ended = false;
            var sceneLink = new Lua546MemoryReader.Value(Lua546MemoryReader.TableTag, scene);
            foreach (ulong scope in scopes)
            {
                var container = lua.Fields(scope, "active_run", "room", "components", "progression");
                if (container["active_run"] is { Tag: Lua546MemoryReader.TableTag, Payload: var active })
                {
                    var run = lua.Fields(active, "run_token", "scene", "transitioning", "ended");
                    if (run["scene"] == sceneLink
                        && run["run_token"] is { Tag: Lua546MemoryReader.IntegerTag, Payload: not 0 } token)
                    {
                        if (Truthy(run["transitioning"])) return new(null, RunState.Transitioning);
                        if (Truthy(run["ended"])) ended = true;
                        else runs.Add(new(scope, active, token.Integer(), user.Integer(), hasOwner ? instance.Payload : 0));
                    }
                }

                if (!hasOwner || container["room"] != sceneLink
                    || Member(lua, container["components"], "worldmap") is not { Tag: Lua546MemoryReader.TableTag, Payload: var map })
                    continue;
                var mapFields = lua.Fields(map, "inst", "traveling_cardinal", "data", "mgrun");
                if (mapFields["inst"] != new Lua546MemoryReader.Value(Lua546MemoryReader.TableTag, scope))
                    continue;
                if (Truthy(mapFields["traveling_cardinal"])) return new(null, RunState.Transitioning);
                var trek = ReadTrek(lua, container["progression"], sceneLink);
                var mapData = mapFields["data"];
                var mapped = ReadMappedRun(lua, mapData, mapFields["mgrun"]);
                if (mapped != null || trek != null && IsRunRestRoom(lua, mapData))
                {
                    // A surviving map owner can reload both data tables on room travel.
                    // Use their verified run token with the owner, not either table's address.
                    runs.Add(new(scope, map, (trek ?? mapped)!.Value, user.Integer(), instance.Payload, trek.HasValue));
                }
                else if (Member(lua, mapData, "mother_seed").IsNil
                    && Member(lua, Member(lua, mapFields["mgrun"], "data"), "mother_seed").IsNil
                    && lua.String(Member(lua, Member(lua, mapData, "default_room"), "roomtype"), "empty".Length) == "empty")
                    ended = true;
            }
            return runs.Count == 1 && !ended ? new(runs.Single(), RunState.Active)
                : runs.Count == 0 && ended ? new(null, RunState.Ended) : default;
        }
        catch (InvalidDataException)
        {
            // A missing continuation record does not invalidate the proven room and player.
            return default;
        }
    }

    static long? ReadMappedRun(Lua546MemoryReader lua,
        Lua546MemoryReader.Value data, Lua546MemoryReader.Value generator)
    {
        if (data is not { Tag: Lua546MemoryReader.TableTag, Payload: var mapData }
            || Member(lua, generator, "data") is not { Tag: Lua546MemoryReader.TableTag, Payload: var runData })
            return null;
        var run = lua.Fields(runData, "current", "mother_seed", "disabled");
        if (Truthy(run["disabled"])
            || run["mother_seed"] is not { Tag: Lua546MemoryReader.IntegerTag, Payload: not 0 } token
            || run["current"] is not { Tag: Lua546MemoryReader.TableTag, Payload: var room })
            return null;
        var descriptor = lua.Fields(room, "index", "roomseed");
        var active = lua.Fields(mapData, "mother_seed", "current", "current_room_seed");
        return active["mother_seed"] == token
            && descriptor["index"].Tag == Lua546MemoryReader.IntegerTag && active["current"] == descriptor["index"]
            && descriptor["roomseed"].Tag == Lua546MemoryReader.IntegerTag && active["current_room_seed"] == descriptor["roomseed"]
            ? token.Integer() : null;
    }

    static bool IsRunRestRoom(Lua546MemoryReader lua, Lua546MemoryReader.Value data)
        => Member(lua, data, "seed").Tag == Lua546MemoryReader.IntegerTag
            && lua.String(Member(lua, Member(lua, data, "default_room"), "roomtype"), "restroom".Length) == "restroom";

    static long? ReadTrek(Lua546MemoryReader lua,
        Lua546MemoryReader.Value progression, Lua546MemoryReader.Value scene)
    {
        if (Member(lua, progression, "world") != scene) return null;
        var components = Member(lua, progression, "components");
        var manager = Member(lua, components, "trekmanager");
        var config = Member(lua, Member(lua, manager, "data"), "cfg");
        var data = Member(lua, config, "data");
        return Member(lua, data, "master_rng_seed") is { Tag: Lua546MemoryReader.IntegerTag, Payload: not 0 } token
            ? token.Integer() : null;
    }

    static Lua546MemoryReader.Value Member(Lua546MemoryReader lua, Lua546MemoryReader.Value owner, string field)
        => owner.Tag == Lua546MemoryReader.TableTag ? lua.Field(owner.Payload, field) : default;

    static bool TryInteger(Lua546MemoryReader lua, ulong table, string[] names, out long? number)
    {
        var values = lua.Fields(table, names).Values.Where(value => !value.IsNil).Distinct().Take(2).ToArray();
        number = values is [{ Tag: Lua546MemoryReader.IntegerTag } value] ? value.Integer() : null;
        return values.Length == 0 || number.HasValue;
    }

    static IEnumerable<ulong> Tables(IReadOnlyList<(string Name, ulong Table)> links, string[] names)
    {
        foreach (var (name, table) in links)
        {
            string token = EngineFieldNames.Normalize(name);
            if (names.Contains(token, StringComparer.Ordinal)
                || token.StartsWith("the", StringComparison.Ordinal) && names.Contains(token[3..], StringComparer.Ordinal))
                yield return table;
        }
    }

    internal readonly record struct LocalHealthReading(ulong Scene, long? Generation, ulong Controller,
        ulong Actor, ulong Component, string FieldName, Lua546MemoryReader.Value Current, MaximumReading? Maximum,
        bool SinglePlayer, RunBinding? Run, RunState RunState)
    {
        internal bool Transitioning => RunState == RunState.Transitioning;
    }
    internal enum RunState { Unknown, Active, Transitioning, Ended }
    readonly record struct RunReading(RunBinding? Binding, RunState State);
    internal readonly record struct RunBinding(ulong Scope, ulong Record, long Token, long User, ulong UserInstance,
        bool ExpeditionToken = false);
    internal readonly record struct MaximumReading(string FieldName, Lua546MemoryReader.Value Value);
}
