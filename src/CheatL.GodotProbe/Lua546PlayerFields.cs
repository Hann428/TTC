// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;

namespace CheatL.GodotProbe;

internal static class Lua546PlayerFields
{
    static readonly string[] Groups =
        ["components", "stats", "attributes", "vitals", "combat", "resources", "wallet", "currencies", "inventory", "progression"];
    static readonly string[] SimpleNestedGroups = ["stats", "attributes", "vitals", "resources", "wallet", "currencies"];
    static readonly string[] InventoryCollections = ["inventory", "items", "contents", "materials", "stackables", "stacks"];
    static readonly string[] OwnerFields = ["owner", "inst", "instance", "actor", "entity", "self"];
    static readonly string[] ExcludedScopes =
        ["config", "configuration", "template", "default", "baseconfig", "settings", "cache", "mirror", "display", "hud", "ui", "render", "debug", "preview", "definition"];
    const int MaximumTables = 48;
    const int MaximumComponentTables = 28;
    const int MaximumRows = 48;
    const int MinimumLeafReads = 8;
    const int MaximumLeafReads = 32;
    const int StableLeafReads = 18;
    const int RotatingLeafReads = 4;

    internal readonly record struct PointMember(string Name, Lua546MemoryReader.Value Value);
    internal sealed record PointBalance(PointMember Earned, PointMember Cap, long MaximumAvailable);
    internal sealed record EffectiveMultiplier(Lua546MemoryReader.Value Effective, IReadOnlyList<Godot4MemoryGuard> Guards);

    internal readonly record struct Entry(ulong Table, string Path, string Name, Lua546MemoryReader.Value Value,
        LuaPlayerFieldClue Clue, bool OwnedStack = false, PointBalance? Points = null, EffectiveMultiplier? Multiplier = null)
    {
        internal string FieldPath => Path.Length == 0 ? Name : Path + "." + Name;
    }

    internal sealed record InventoryWindow(IReadOnlySet<string> Available, IReadOnlyList<string> Selected, int Next);
    internal sealed record Sample(IReadOnlyList<Entry> Entries, InventoryWindow? Inventory = null);

    internal static Sample Read(Lua546MemoryReader lua, Lua546LocalHealth.LocalHealthReading player,
        InventoryWindow? previous, InventoryWindow? frozen, string? targetField, bool verifyOnly,
        IReadOnlyList<string>? lockedFields = null)
    {
        var fields = new List<Entry>();
        var visited = new HashSet<ulong>();
        var inventories = new List<(ulong Table, string Path, bool OwnerVerified)>();
        var leaves = new Dictionary<string, (ulong Table, bool OwnerVerified)>(StringComparer.Ordinal);
        int tableLimit = MaximumComponentTables;
        var root = ReadTable(player.Actor, 512);
        AddScalars(player.Actor, "", root);

        // The health table already passed the component back-reference check.
        AddScalars(player.Component, "health", ReadTable(player.Component, 256), player.FieldName, player.Maximum?.FieldName);

        if (root is null) return new(fields);
        var groups = Children(root).Where(item => Groups.Contains(Token(item.Name), StringComparer.Ordinal))
            .OrderBy(item => Token(item.Name) == "components" ? 1 : 0)
            .ThenBy(item => item.Name, StringComparer.Ordinal).ToArray();
        foreach (var (name, address) in groups)
        {
            if (Token(name) != "components")
            {
                ReadGroup(name, address, requireOwner: false);
                continue;
            }

            var components = ReadTable(address, 256);
            if (components is null) continue;
            foreach (var child in Children(components).OrderBy(item => ComponentPriority(item.Name))
                .ThenBy(item => item.Name, StringComparer.Ordinal))
                ReadGroup(name + "." + child.Name, child.Address, requireOwner: true);
        }
        tableLimit = MaximumTables;
        foreach (var (table, path, ownerVerified) in inventories)
            ReadInventory(table, path, 0, ownerVerified);
        // Both samples independently resolve the current parent and stack identity.
        // Only inspected paths, never values or addresses, survive between polls.
        // Inventory categories share the byte and time limits, but cannot consume every item visit.
        int leafReads = Math.Clamp(tableLimit - visited.Count, MinimumLeafReads, MaximumLeafReads);
        tableLimit = visited.Count + leafReads;
        var window = SelectInventory(leaves.Keys.ToArray(), leafReads,
            previous, frozen, targetField, verifyOnly, lockedFields);
        foreach (string path in window.Selected)
            if (leaves.TryGetValue(path, out var leaf))
                ReadInventory(leaf.Table, path, 2, leaf.OwnerVerified);
        return new(fields.OrderBy(field => field.Clue.Priority).ThenBy(field => field.FieldPath, StringComparer.Ordinal)
            .Take(MaximumRows).ToArray(), window);

        void ReadGroup(string path, ulong table, bool requireOwner)
        {
            if (visited.Contains(table) || !OwnerAgrees(table, requireOwner)) return;
            var entries = ReadTable(table, 256);
            if (entries is null) return;
            AddScalars(table, path, entries, ownedComponent: requireOwner);
            string group = Token(path[(path.LastIndexOf('.') + 1)..]);
            if (requireOwner && group is ("combat" or "combatstats"))
                ReadOutgoingMultiplier(path, table, entries);
            bool inventory = group.Contains("inventory", StringComparison.Ordinal) || group is "bag" or "wallet";
            foreach (var next in Children(entries).OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                string child = Token(next.Name);
                if (SimpleNestedGroups.Contains(child, StringComparer.Ordinal) && OwnerAgrees(next.Address, required: false))
                    AddScalars(next.Address, path + "." + next.Name, ReadTable(next.Address, 128));
                if (inventory && InventoryCollections.Contains(child, StringComparer.Ordinal))
                    inventories.Add((next.Address, path + "." + next.Name, requireOwner));
                if (inventory && child == "data" && OwnerAgrees(next.Address, required: false))
                    FindInventoryCollections(next.Address, path + "." + next.Name, requireOwner);
            }
        }

        void ReadOutgoingMultiplier(string path, ulong combat,
            IReadOnlyList<(string Name, Lua546MemoryReader.Value Value)> entries)
        {
            var matches = Children(entries).Where(child => Token(child.Name) is
                "damagedealtmult" or "damagedealtmultiplier" or "outgoingdamagemult" or "outgoingdamagemultiplier").Take(2).ToArray();
            if (matches is not [var child]) return;
            string fieldPath = path + "." + child.Name;
            bool verifyingThisField = verifyOnly && targetField == "player." + fieldPath + ".baseval";
            if (!OwnerAgrees(child.Address, required: true)) return;
            try
            {
                var members = lua.Fields(child.Address, "baseval", "val", "modifiers");
                var basis = members["baseval"];
                var effective = members["val"];
                var modifiers = members["modifiers"];
                if (basis.Tag is not (Lua546MemoryReader.IntegerTag or Lua546MemoryReader.FloatTag)
                    || effective.Tag is not (Lua546MemoryReader.IntegerTag or Lua546MemoryReader.FloatTag)
                    || !double.IsFinite(basis.Number()) || !double.IsFinite(effective.Number())
                    || basis.Number() <= 0 || effective.Number() <= 0
                    || !verifyingThisField && basis.Number() != effective.Number()
                    || modifiers.Tag != Lua546MemoryReader.TableTag)
                    return;
                ulong sources = modifiers.TableAddress();
                if (lua.TableLinkGuard(combat, child.Name, child.Address) is not { } combatLink
                    || lua.TableLinkGuard(child.Address, "modifiers", sources) is not { } sourceLink
                    || lua.EmptyTableGuards(sources, maximumSlots: 16) is not { } empty)
                    return;
                fields.Add(new(child.Address, fieldPath, "baseval", basis,
                    new("出手伤害倍率", 24, new("M-0012", "source", "current_object", Basis: "adapter_contract")),
                    Multiplier: new(effective, [combatLink, sourceLink, .. empty])));
            }
            catch (InvalidDataException) { }
        }

        void FindInventoryCollections(ulong data, string path, bool ownerVerified)
        {
            try
            {
                var collection = lua.Fields(data, InventoryCollections);
                foreach (string key in InventoryCollections)
                    if (collection[key] is { Tag: Lua546MemoryReader.TableTag } nested)
                        inventories.Add((nested.TableAddress(), path + "." + key, ownerVerified));
            }
            catch (InvalidDataException) { }
        }

        void ReadInventory(ulong table, string path, int depth, bool ownerVerified)
        {
            if (visited.Contains(table) || !OwnerAgrees(table, required: false)) return;
            var entries = ReadTable(table, 128);
            if (entries is null) return;
            bool stack = ownerVerified && depth > 0
                && entries.Count(entry => LuaPlayerFieldClues.IsStackCountKey(entry.Name)) == 1
                && StackIdentityMatches(table, path);
            AddScalars(table, path, entries, ownedInventoryEntry: stack);
            if (depth < 2)
                foreach (var next in Children(entries).OrderBy(item => InventoryPriority(item.Name))
                    .ThenBy(item => LuaPlayerFieldClues.InventoryKeyPriority(item.Name))
                    .ThenBy(item => item.Name, StringComparer.Ordinal))
                {
                    string childPath = path + "." + next.Name;
                    if (depth == 1) leaves.TryAdd(childPath, (next.Address, ownerVerified));
                    else ReadInventory(next.Address, childPath, depth + 1, ownerVerified);
                }
        }

        bool StackIdentityMatches(ulong table, string path)
        {
            var parts = path.Split('.');
            string category = parts[^2], key = parts[^1];
            try
            {
                var identity = lua.Fields(table, "id", "slot", "is_consumable");
                return identity["is_consumable"].Tag == Lua546MemoryReader.TrueTag
                    && lua.String(identity["id"], System.Text.Encoding.UTF8.GetByteCount(key)) == key
                    && lua.String(identity["slot"], System.Text.Encoding.UTF8.GetByteCount(category)) == category;
            }
            catch (InvalidDataException) { return false; }
        }

        IReadOnlyList<(string Name, Lua546MemoryReader.Value Value)>? ReadTable(ulong table, int bound)
        {
            if (visited.Count >= tableLimit || !visited.Add(table)) return null;
            try { return lua.NamedEntries(table, bound); }
            catch (InvalidDataException) { return null; }
        }

        bool OwnerAgrees(ulong table, bool required)
        {
            if (visited.Count >= tableLimit) return false;
            try
            {
                var links = lua.Fields(table, OwnerFields).Values.Where(value => !value.IsNil).Distinct().Take(2).ToArray();
                return links is [{ Tag: Lua546MemoryReader.TableTag } owner] && owner.Payload == player.Actor
                    || !required && links.Length == 0;
            }
            catch (InvalidDataException) { return false; }
        }

        void AddScalars(ulong table, string path, IReadOnlyList<(string Name, Lua546MemoryReader.Value Value)>? entries,
            string? skip1 = null, string? skip2 = null, bool ownedInventoryEntry = false, bool ownedComponent = false)
        {
            if (entries is null) return;
            foreach (var (name, value) in entries)
                if (SafeName(name) && name != skip1 && name != skip2
                    && value.Tag is Lua546MemoryReader.IntegerTag or Lua546MemoryReader.FloatTag
                    && LuaPlayerFieldClues.Classify(path, name, value) is { } clue)
                    fields.Add(new(table, path, name, value, clue, ownedInventoryEntry
                        && clue.Meaning is { ConceptId: "M-0045", CalculationRole: "quantity" }
                        && LuaPlayerFieldClues.IsStackCountKey(name),
                        ownedComponent && clue.Meaning is { ConceptId: "M-0033" }
                            ? ReadPointBalance(path, name, value, entries) : null));
        }
    }

    static PointBalance? ReadPointBalance(string path, string availableName, Lua546MemoryReader.Value available,
        IReadOnlyList<(string Name, Lua546MemoryReader.Value Value)> entries)
    {
        const long maximumExactInteger = 9_007_199_254_740_991;
        string name = Token(availableName);
        string family = name.StartsWith("available", StringComparison.Ordinal) ? name["available".Length..]
            : name.StartsWith("unspent", StringComparison.Ordinal) ? name["unspent".Length..] : "";
        string component = Token(path[(path.LastIndexOf('.') + 1)..]);
        if (family is not ("talentpoints" or "skillpoints" or "attributepoints")
            || (component != family && component != "progression")
            || available.Tag != Lua546MemoryReader.IntegerTag
            || entries.Count(entry => Token(entry.Name) == "available" + family || Token(entry.Name) == "unspent" + family) != 1)
            return null;

        var earned = entries.Where(entry => Token(entry.Name) == "totalearned" + family).Take(2).ToArray();
        var cap = entries.Where(entry => Token(entry.Name) == "max" + family || Token(entry.Name) == "maximum" + family)
            .Take(2).ToArray();
        if (earned is not [var total] || cap is not [var limit]
            || total.Value.Tag != Lua546MemoryReader.IntegerTag || limit.Value.Tag != Lua546MemoryReader.IntegerTag)
            return null;

        long unspent = available.Integer(), cumulative = total.Value.Integer(), maximum = limit.Value.Integer();
        if (unspent < 0 || cumulative < unspent || maximum < cumulative || maximum > maximumExactInteger)
            return null;
        return new(new(total.Name, total.Value), new(limit.Name, limit.Value), maximum - (cumulative - unspent));
    }

    static InventoryWindow SelectInventory(string[] paths, int limit, InventoryWindow? previous,
        InventoryWindow? frozen, string? targetField, bool verifyOnly, IReadOnlyList<string>? lockedFields)
    {
        var available = paths.ToHashSet(StringComparer.Ordinal);
        if (frozen != null) return frozen with { Available = available };

        var selected = new List<string>(limit);
        var included = new HashSet<string>(StringComparer.Ordinal);
        if (targetField != null) AddField(targetField);
        // A post-write verification needs the requested leaf only.
        if (verifyOnly) return new(available, selected, previous?.Next ?? 0);
        if (lockedFields != null)
            foreach (var field in lockedFields) AddField(field);
        if (paths.Length <= limit)
        {
            foreach (string path in paths) Add(path);
            return new(available, selected, 0);
        }

        foreach (string path in paths.Take(Math.Min(limit - RotatingLeafReads, StableLeafReads))) Add(path);
        if (previous != null)
        {
            foreach (string path in paths.Where(path => !previous.Available.Contains(path) && !included.Contains(path)).Take(RotatingLeafReads))
                Add(path);
            foreach (string path in previous.Selected)
            {
                if (selected.Count >= limit - RotatingLeafReads) break;
                Add(path);
            }
        }

        int next = (previous?.Next ?? 0) % paths.Length;
        for (int visited = 0; visited < paths.Length && selected.Count < limit; visited++)
        {
            Add(paths[next]);
            next = (next + 1) % paths.Length;
        }
        return new(available, selected, next);

        void Add(string path)
        {
            if (selected.Count < limit && available.Contains(path) && included.Add(path))
                selected.Add(path);
        }

        void AddField(string field)
        {
            const string prefix = "player.";
            int separator = field.LastIndexOf('.');
            if (separator > prefix.Length && field.StartsWith(prefix, StringComparison.Ordinal))
                Add(field[prefix.Length..separator]);
        }
    }

    static IEnumerable<(string Name, ulong Address)> Children(IReadOnlyList<(string Name, Lua546MemoryReader.Value Value)> table) =>
        table.Where(item => item.Value.Tag == Lua546MemoryReader.TableTag && SafeName(item.Name) && item.Name[0] != '_'
                && !OwnerFields.Contains(item.Name, StringComparer.OrdinalIgnoreCase)
                && !ExcludedScopes.Any(scope => Token(item.Name).StartsWith(scope, StringComparison.Ordinal)))
            .Select(item => (item.Name, item.Value.TableAddress()));

    static string Token(string name) => EngineFieldNames.Normalize(name);
    static int ComponentPriority(string name)
    {
        var token = Token(name);
        if (token.Contains("inventory", StringComparison.Ordinal) || token is "bag" or "wallet" or "currencies")
            return 0;
        return token is "stamina" or "mana" or "revive" or "reviver" or "combat" or "combatstats"
            or "talentpoints" or "skillpoints" or "attributepoints" or "locomotor" or "lucky"
            or "experience" or "progression" or "vitals" or "resources" or "attributes" or "stats" ? 1 : 2;
    }
    static int InventoryPriority(string name) => Token(name) is "currency" or "currencies" or "material" or "materials"
        or "resource" or "resources" ? 0 : 1;
    static bool SafeName(string name) => name is { Length: > 0 and <= 64 }
        && name.Any(char.IsLetter) && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '-');
}
