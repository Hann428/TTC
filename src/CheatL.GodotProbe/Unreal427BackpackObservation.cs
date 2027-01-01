// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using CheatL.Core;

namespace CheatL.GodotProbe;

internal static class Unreal427BackpackObservation
{
    internal static IReadOnlyList<EngineAttribute> Read(Unreal427Reflection reflection, BoundedReader budget,
        Unreal427LocalPlayer player)
    {
        if (!player.Standalone) return [];
        long beginBytes = budget.Bytes;
        double beginTime = budget.Watch.Elapsed.TotalMilliseconds;
        var guards = new List<Godot4MemoryGuard>();
        if (Unreal427VehicleOwner.RegisteredServices(reflection, player, guards) is not { } services)
            return [];

        Unreal427Object? managerOwner = null;
        IReadOnlyList<Unreal427Property>? managerFields = null;
        Unreal427Object? backpack = null;
        foreach (ulong address in services.Distinct())
        {
            if (address == 0 || reflection.ReadObject(address, guards) is not { IsInstance: true } manager
                || manager.Outer != player.Instance.Address || reflection.ReadObject(manager.Class) is not { } type
                || Unreal427VehicleOwner.ServiceRole(reflection.Name(type)) is not ("inventorymanager" or "inventoryservice"
                    or "inventorysubsystem" or "playerinventorymanager")
                || reflection.Properties(manager) is not { } fields)
                continue;
            var links = fields.Where(field => field.Type == "ObjectProperty"
                && EngineFieldNames.Normalize(field.Name) is "inventoryplayer" or "playerinventory"
                    or "playerbackpack" or "backpackplayer").Take(2).ToArray();
            if (links.Length == 0) continue;
            if (backpack != null || links is not [var link]
                || reflection.Reference(manager, link, guards) is not (> 0 and var target)
                || reflection.ReadObject(target, guards) is not { IsInstance: true } candidate
                || candidate.Outer != manager.Address)
                return [];
            managerOwner = manager;
            managerFields = fields;
            backpack = candidate;
        }

        if (backpack == null || managerOwner == null || managerFields == null)
            return [];

        // Structural sibling discovery: once one verified container class (Slots -> Items -> Archetype) is located,
        // inspect co-located sibling ObjectProperty containers of the exact same UClass on the same InventoryManager.
        var containers = new List<(string Prefix, string LabelSuffix, Unreal427Object Container)>
        {
            ("player.backpack", "背包件数", backpack)
        };
        var seenContainers = new HashSet<ulong> { backpack.Address };
        foreach (var field in managerFields.Where(f => f.Type == "ObjectProperty"))
        {
            if (containers.Count >= 6 || !WithinBudget()) break;
            if (field.Name.StartsWith("DEBUG_", StringComparison.OrdinalIgnoreCase)) continue;
            if (reflection.Reference(managerOwner, field, guards) is not (> 0 and var siblingAddr)
                || !seenContainers.Add(siblingAddr)
                || reflection.ReadObject(siblingAddr, guards) is not { IsInstance: true } sibling
                || sibling.Class != backpack.Class
                || sibling.Outer != managerOwner.Address)
                continue;
            containers.Add(($"player.inventory.{field.Name}", $"件数（{field.Name}）", sibling));
        }

        var results = new List<EngineAttribute>();
        foreach (var (prefix, labelSuffix, container) in containers)
        {
            if (!WithinBudget()) break;
            if (reflection.Property(container, "Slots") is not { } slotList
                || reflection.ObjectArray(container, slotList, 128, guards) is not { } slots)
                continue;

            var counted = new HashSet<ulong>();
            var archetypes = new Dictionary<ulong, (string Name, int Count)>();
            bool valid = true;
            foreach (ulong address in slots.Distinct())
            {
                if (address == 0) continue;
                if (!WithinBudget() || reflection.ReadObject(address, guards) is not { IsInstance: true } slot
                    || slot.Outer != container.Address || reflection.Property(slot, "Items") is not { } itemList
                    || reflection.ObjectArray(slot, itemList, 128, guards) is not { } items)
                {
                    valid = false;
                    break;
                }
                foreach (ulong itemAddress in items)
                {
                    // Some grid layouts reference a multi-cell item more than once.
                    if (itemAddress == 0 || !counted.Add(itemAddress)) continue;
                    if (!WithinBudget() || counted.Count > 512
                        || reflection.ReadObject(itemAddress, guards) is not { IsInstance: true } item
                        || reflection.Reference(item, "Archetype", guards) is not (> 0 and var archetypeAddress))
                    {
                        valid = false;
                        break;
                    }
                    if (archetypes.TryGetValue(archetypeAddress, out var group))
                    {
                        archetypes[archetypeAddress] = (group.Name, group.Count + 1);
                        continue;
                    }
                    if (reflection.ReadObject(archetypeAddress, guards) is not { IsInstance: true } archetype
                        || reflection.Name(archetype) is not { Length: > 0 and <= 120 } name
                        || !name.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
                    {
                        valid = false;
                        break;
                    }
                    archetypes.Add(archetypeAddress, (name, 1));
                }
                if (!valid) break;
            }

            if (!valid || archetypes.Count == 0 || !WithinBudget()) continue;
            foreach (var group in archetypes.Values.GroupBy(g => g.Name, StringComparer.Ordinal)
                .Where(g => g.Count() == 1).Select(g => g.Single())
                .OrderByDescending(g => g.Count).ThenBy(g => g.Name, StringComparer.Ordinal))
            {
                results.Add(new EngineAttribute($"{prefix}.{group.Name}.Instances",
                    group.Count.ToString(CultureInfo.InvariantCulture), "Int32", Label: $"{group.Name} {labelSuffix}",
                    Note: "按同类型容器槽位中的独立物品实例归类计数（非标量堆叠字段）", EvidenceRank: 3,
                    WriteUnavailableReason: "件数由容器中独立物品对象实例统计，无直接标量堆叠字段。", CanLock: false)
                { ShowInQuickPanel = true });
            }
        }

        if (results.Count == 0 || !guards.All(reflection.Matches))
            return [];
        return results;

        bool WithinBudget() => budget.Bytes - beginBytes < 512 * 1024
            && budget.Watch.Elapsed.TotalMilliseconds - beginTime < 80;
    }
}
