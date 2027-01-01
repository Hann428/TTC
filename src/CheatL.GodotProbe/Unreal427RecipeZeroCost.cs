// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using CheatL.Core;

namespace CheatL.GodotProbe;

// Cross-game UE 4.27 pure-reflection batch recipe zero-cost toggle (zero .text code hooks, fully reversible).
// Discovers UObject recipe assets in GUObjectArray with reflected TArray<StructProperty> ingredient/cost arrays
// containing integer/float quantity fields and optional crafting-tier gates.
internal sealed class Unreal427RecipeZeroCost
{
    internal const string FieldName = "world.rules.ZeroRecipeCost";
    const int MinimumRecipes = 3;
    const int MaximumRecipes = 512;
    const int MaximumEntriesPerRecipe = 32;
    const int MaximumTotalMutations = 4096;

    static readonly string[] NoiseClassTerms =
    [
        "widget", "tooltip", "hud", "menu", "icon", "slot", "button", "anim", "sound",
        "audio", "particle", "vfx", "material", "texture", "mesh", "preview", "debug", "test", "node"
    ];

    static readonly string[] IngredientArrayTerms =
    [
        "components", "unlockcomponents", "ingredients", "unlockingredients",
        "requirements", "materials", "costs", "cost", "craftitems", "requireditems"
    ];

    static readonly string[] QuantityLeafTerms =
    [
        "quantity", "count", "amount", "cost", "required", "requiredamount", "num", "energy", "energycost"
    ];

    static readonly string[] TierLeafTerms =
    [
        "craftingtier", "requiredtier", "unlocktier", "requiredlevel", "minlevel", "tier"
    ];

    sealed record RecipeLayout(ulong ClassAddress, IReadOnlyList<IngredientPath> Arrays, IReadOnlyList<ScalarPath> Tiers);
    sealed record IngredientPath(Unreal427Property? ContainerStruct, Unreal427Property ArrayProperty,
        IReadOnlyList<Unreal427Property> QuantityMembers);
    sealed record ScalarPath(Unreal427Property? ContainerStruct, Unreal427Property ScalarProperty);
    sealed record SavedEntry(ulong Address, ulong ObjectAddress, int ObjectIndex, int ObjectSerial, byte[] OriginalBytes,
        Godot4MemoryGuard? ArrayHeaderGuard = null);

    ulong cachedWorld;
    ulong cachedInstance;
    bool scanned;
    List<RecipeLayout> layouts = [];
    int recipeCount;
    int entryCount;
    bool active;
    readonly List<SavedEntry> saved = [];

    internal bool IsActive => active;

    internal void Reset()
    {
        cachedWorld = 0;
        cachedInstance = 0;
        scanned = false;
        layouts = [];
        recipeCount = 0;
        entryCount = 0;
        active = false;
        saved.Clear();
    }

    internal void ResetDiscovery()
    {
        cachedWorld = 0;
        cachedInstance = 0;
        scanned = false;
        layouts = [];
        entryCount = 0;
    }

    internal Godot4TrialTarget? ReadTarget(Unreal427Reflection reflection, BoundedReader budget,
        Unreal427LocalPlayer owner, Unreal427VehicleOwner? vehicle, string identity, bool canEdit)
    {
        if (!owner.Standalone) return null;
        if (!active && (!scanned || cachedWorld != owner.World.Address || cachedInstance != owner.Instance.Address))
            Discover(reflection, budget, owner);
        if (!active && (layouts.Count == 0 || recipeCount < MinimumRecipes || entryCount < MinimumRecipes))
            return null;
        if (active && saved.Count == 0 && (layouts.Count == 0 || recipeCount < MinimumRecipes || entryCount < MinimumRecipes))
            return null;

        string note = active
            ? $"已将 {recipeCount} 份配方中 {saved.Count} 项原料/门槛置 0；关闭开关将按原值快照还原"
            : $"已定位 {recipeCount} 份配方资产中 {entryCount} 项原料/门槛存储（纯反射批改，关闭自动还原原值）";
        var field = new EngineAttribute(FieldName, active ? "true" : "false", "Bool",
            Label: "推测：制作/升级 0 消耗开关",
            Note: note,
            CanTrialWrite: canEdit,
            EditScope: canEdit ? "游戏开关" : "",
            EvidenceRank: 10,
            CanLock: false,
            WriteUnavailableReason: canEdit ? "" : "单人归属或进程兼容性尚未确认。")
        {
            ShowInQuickPanel = true,
            Group = "核心状态",
            Structure = new("recipeassets", "player_core", "runtime", false, false)
        };
        Godot4MemoryGuard[] contextGuards = [.. owner.Guards, .. (vehicle?.Guards ?? [])];
        var storage = new Godot4Storage(owner.Instance.Address, [active ? (byte)1 : (byte)0], field,
            ContextGuards: contextGuards);
        string sig = string.Join(",", layouts.Select(l => l.ClassAddress.ToString("X", CultureInfo.InvariantCulture)));
        var trial = new Godot4TrialTarget(identity, $"ue427:recipe-zero:{sig}", storage, 0, 1, IntegerOnly: false);
        return trial with
        {
            Storage = storage with
            {
                Field = field with { StorageBinding = canEdit ? Godot4Trial.StorageBinding(trial) : null }
            }
        };
    }

    internal EngineWriteResult Apply(IMemorySource source, long ticks, Unreal427Reflection reflection,
        BoundedReader budget, Unreal427LocalPlayer owner, Unreal427VehicleOwner? vehicle, string identity,
        EngineWriteRequest request)
    {
        if (!request.UserInitiated)
            return new(false, false, "没有显式手动操作授权；没有写入。");
        if (!source.IsAlive || source.StartTicks != ticks || request.StartTicks != ticks
            || request.Identity != identity || request.Field != FieldName || request.Type != "Bool")
            return new(false, false, "进程、归属或字段类型不匹配；没有写入。");
        var current = ReadTarget(reflection, budget, owner, vehicle, identity, canEdit: true);
        if (current == null || string.IsNullOrEmpty(request.StorageBinding)
            || !string.Equals(request.StorageBinding, current.Storage.Field.StorageBinding, StringComparison.Ordinal))
            return new(false, false, "配方资产绑定已变化，请刷新后重试；没有写入。");

        string normalized = request.NewValue.Trim().ToLowerInvariant();
        bool wantOn = normalized is "true" or "1";
        bool wantOff = normalized is "false" or "0";
        if (!wantOn && !wantOff)
            return new(false, false, "开关请输入 true 或 false；没有写入。");

        if (wantOff)
            return Restore(source, reflection);
        return ZeroAll(source, reflection, budget);
    }

    internal EngineWriteResult Restore(IMemorySource source, Unreal427Reflection reflection)
    {
        if (!active || saved.Count == 0)
        {
            active = false;
            saved.Clear();
            return new(false, true, "制作/升级 0 消耗开关当前未开启。", ObservedValue: "false");
        }
        int restored = 0;
        int total = saved.Count;
        var zero = new byte[4];
        foreach (var entry in saved)
        {
            if (reflection.ReadObject(entry.ObjectAddress) is not { IsInstance: true } live
                || live.Index != entry.ObjectIndex || live.Serial != entry.ObjectSerial)
                continue;
            if (entry.ArrayHeaderGuard is { } headerGuard)
            {
                var liveHeader = new byte[headerGuard.Bytes.Length];
                if (!source.Read(headerGuard.Address, liveHeader, liveHeader.Length)
                    || !liveHeader.SequenceEqual(headerGuard.Bytes))
                    continue;
            }
            var currentBytes = new byte[entry.OriginalBytes.Length];
            if (!source.Read(entry.Address, currentBytes, currentBytes.Length))
                continue;
            if (!currentBytes.SequenceEqual(zero))
                continue;
            if (source.Write(entry.Address, entry.OriginalBytes))
                restored++;
        }
        saved.Clear();
        active = false;
        scanned = false;
        return new(true, restored > 0 || total == 0, $"已按原值快照还原 {restored}/{total} 项配方原料与门槛需求。", ObservedValue: "false");
    }

    EngineWriteResult ZeroAll(IMemorySource source, Unreal427Reflection reflection, BoundedReader budget)
    {
        if (active)
            return new(false, true, "制作/升级 0 消耗开关已开启。", ObservedValue: "true");
        if (layouts.Count == 0)
            return new(false, false, "未定位到可批改的配方资产；没有写入。");

        var classMap = layouts.ToDictionary(l => l.ClassAddress);
        var instances = reflection.FindInstancesByClasses(classMap.Keys.ToHashSet(), MaximumRecipes, budget, maxMs: 180);
        var zero = new byte[4];
        var readback = new byte[4];
        int touchedRecipes = 0;
        int written = 0;
        saved.Clear();

        foreach (var obj in instances)
        {
            if (written >= MaximumTotalMutations) break;
            if (!classMap.TryGetValue(obj.Class, out var layout)) continue;
            bool recipeModified = false;
            foreach (var entry in EnumeratePositiveEntries(reflection, obj, layout))
            {
                if (written >= MaximumTotalMutations) break;
                if (!source.Write(entry.Address, zero)) continue;
                if (!source.Read(entry.Address, readback, 4) || !readback.SequenceEqual(zero)) continue;
                saved.Add(entry);
                written++;
                recipeModified = true;
            }
            if (recipeModified) touchedRecipes++;
        }

        if (written == 0)
            return new(false, false, "当前配方资产中没有可清零的正数原料或门槛；没有写入。");

        active = true;
        recipeCount = Math.Max(recipeCount, touchedRecipes);
        return new(true, true, $"已将 {touchedRecipes} 份配方中的 {written} 项原料/门槛需求清零；关闭开关可还原原值。", ObservedValue: "true");
    }

    void Discover(Unreal427Reflection reflection, BoundedReader budget, Unreal427LocalPlayer owner)
    {
        cachedWorld = owner.World.Address;
        cachedInstance = owner.Instance.Address;
        scanned = true;
        layouts = [];
        recipeCount = 0;
        entryCount = 0;

        try
        {
            var candidates = reflection.FindClassNameMatches(IsRecipeClassName, maxClasses: 16,
                maxInstances: MaximumRecipes, budget, maxMs: 140);
            if (candidates.Count < MinimumRecipes) return;

            var byClass = candidates.GroupBy(obj => obj.Class);
            foreach (var group in byClass)
            {
                var sample = group.First();
                if (InspectLayout(reflection, sample) is not { } layout) continue;
                int matchedRecipes = 0;
                int matchedEntries = 0;
                foreach (var obj in group)
                {
                    int count = EnumeratePositiveEntries(reflection, obj, layout).Count;
                    if (count <= 0) continue;
                    matchedRecipes++;
                    matchedEntries += count;
                    if (matchedEntries >= MaximumTotalMutations) break;
                }
                if (matchedRecipes > 0)
                {
                    layouts.Add(layout);
                    recipeCount += matchedRecipes;
                    entryCount += matchedEntries;
                }
            }
        }
        catch (Exception error) when (error is TimeoutException or IOException or InvalidDataException)
        {
            // Optional recipe discovery never blocks regular player/vehicle attributes.
        }
    }

    static RecipeLayout? InspectLayout(Unreal427Reflection reflection, Unreal427Object sample)
    {
        if (reflection.Properties(sample) is not { } props) return null;
        var arrays = new List<IngredientPath>();
        var tiers = new List<ScalarPath>();

        CollectFromProperties(reflection, null, props, arrays, tiers);
        foreach (var prop in props.Where(p => p.Type == "StructProperty"))
        {
            string norm = EngineFieldNames.Normalize(prop.Name);
            if (!norm.Contains("recipe", StringComparison.Ordinal) && !norm.Contains("unlock", StringComparison.Ordinal)
                && !norm.Contains("craft", StringComparison.Ordinal))
                continue;
            if (reflection.StructMembers(prop) is { Count: > 0 } members)
                CollectFromProperties(reflection, prop, members, arrays, tiers);
        }

        return arrays.Count > 0 ? new(sample.Class, arrays, tiers) : null;
    }

    static void CollectFromProperties(Unreal427Reflection reflection, Unreal427Property? container,
        IReadOnlyList<Unreal427Property> props, List<IngredientPath> arrays, List<ScalarPath> tiers)
    {
        foreach (var prop in props)
        {
            string norm = EngineFieldNames.Normalize(prop.Name);
            if (prop.Type == "ArrayProperty" && IngredientArrayTerms.Any(term => norm.Contains(term, StringComparison.Ordinal)))
            {
                if (reflection.StructArraySchema(prop) is { Count: > 0 } structMembers)
                {
                    var qtyMembers = structMembers.Where(m =>
                        m.Type is "IntProperty" or "FloatProperty"
                        && QuantityLeafTerms.Any(term => EngineFieldNames.Normalize(m.Name).Contains(term, StringComparison.Ordinal)))
                        .ToArray();
                    if (qtyMembers.Length > 0)
                        arrays.Add(new(container, prop, qtyMembers));
                }
            }
            else if (prop.Type == "IntProperty" && TierLeafTerms.Contains(norm))
            {
                tiers.Add(new(container, prop));
            }
        }
    }

    static List<SavedEntry> EnumeratePositiveEntries(Unreal427Reflection reflection, Unreal427Object obj, RecipeLayout layout)
    {
        var entries = new List<SavedEntry>();
        foreach (var arrayPath in layout.Arrays)
        {
            ulong containerAddr = obj.Address + (uint)(arrayPath.ContainerStruct?.Offset ?? 0);
            if (reflection.StructArray(containerAddr, arrayPath.ArrayProperty) is not { Count: > 0 } array)
                continue;
            int limit = Math.Min(array.Count, MaximumEntriesPerRecipe);
            for (int i = 0; i < limit; i++)
            {
                ulong elemAddr = array.Data + (ulong)i * (uint)array.Stride;
                foreach (var qty in arrayPath.QuantityMembers)
                {
                    if (reflection.Scalar(elemAddr, qty, out _) is not { Kind: NumberKind.Int32 or NumberKind.Float32 } sc)
                        continue;
                    if (!double.IsFinite(sc.Value) || sc.Value <= 0 || sc.Value > 99_999) continue;
                    entries.Add(new(elemAddr + (uint)qty.Offset, obj.Address, obj.Index, obj.Serial, sc.Bytes, array.Header));
                }
            }
        }
        foreach (var tierPath in layout.Tiers)
        {
            ulong containerAddr = obj.Address + (uint)(tierPath.ContainerStruct?.Offset ?? 0);
            if (reflection.Scalar(containerAddr, tierPath.ScalarProperty, out _) is { Kind: NumberKind.Int32 } sc
                && sc.Value is > 0 and <= 100)
                entries.Add(new(containerAddr + (uint)tierPath.ScalarProperty.Offset, obj.Address, obj.Index, obj.Serial, sc.Bytes));
        }
        return entries;
    }

    static bool IsRecipeClassName(string className)
    {
        string norm = EngineFieldNames.Normalize(className);
        if (!norm.Contains("recipe", StringComparison.Ordinal)) return false;
        return !NoiseClassTerms.Any(term => norm.Contains(term, StringComparison.Ordinal));
    }
}
