// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using CheatL.Core;

namespace CheatL.GodotProbe;

// Cross-game UE 4.27 pure-reflection batch enemy 1-HP / one-hit-kill toggle (zero .text hooks).
// Discovers living enemy actor classes via GUObjectArray + FProperty reflection, strictly excludes
// the local player pawn, controller, vehicle, allies, CDOs, and already-dead (HP <= 0) targets,
// clamps living enemy HP > 1 down to 1 on toggle ON, and restores only still-living 1-HP enemies on toggle OFF.
internal sealed class Unreal427EnemyOneHitKill
{
    internal const string FieldName = "world.rules.EnemyOneHitKill";
    const int MaximumEnemyClasses = 16;
    const int MaximumEnemies = 128;
    const double MaxReasonableHp = 10_000_000.0;
    static readonly TimeSpan RescanInterval = TimeSpan.FromSeconds(5);

    static readonly string[] EnemyClassTerms =
    [
        "enemy", "monster", "hostile", "mob", "boss", "bandit", "zombie", "skeleton",
        "slime", "minion", "creep", "raider", "goblin", "orc", "demon", "mutant",
        "ghoul", "golem", "dragon", "spider", "alien", "aienemy"
    ];

    static readonly string[] ExcludedClassTerms =
    [
        "player", "hero", "ally", "friendly", "companion", "summon", "pet", "npc",
        "vendor", "merchant", "vehicle", "car", "widget", "userwidget", "hud", "tooltip",
        "menu", "icon", "anim", "sound", "audio", "particle", "vfx", "material", "texture",
        "mesh", "controller", "gamemode", "gamestate", "gameinstance", "dataasset",
        "datatable", "recipe", "spawner", "manager", "subsystem"
    ];

    static readonly string[] HealthLeafTerms =
    [
        "health", "currenthealth", "curhealth", "hp", "currenthp", "curhp",
        "hitpoints", "currenthitpoints", "life", "currentlife"
    ];

    static readonly string[] StructHealthTerms =
    [
        "health", "hp", "vital", "life", "hitpoints"
    ];

    static readonly string[] StructCurrentMemberTerms =
    [
        "current", "value", "currenthealth", "curhealth", "currenthp", "curhp", "hp", "health"
    ];

    sealed record HealthPath(Unreal427Property? ContainerStruct, Unreal427Property ScalarProperty);
    sealed record EnemyLayout(ulong ClassAddress, IReadOnlyList<HealthPath> Paths);
    sealed record EnemyEntry(ulong Address, ulong ObjectAddress, int ObjectIndex, int ObjectSerial,
        NumberKind Kind, byte[] OriginalBytes);

    ulong cachedWorld;
    ulong cachedInstance;
    DateTimeOffset lastScanUtc = DateTimeOffset.MinValue;
    List<EnemyLayout> layouts = [];
    int liveEnemyCount;
    bool active;
    readonly List<EnemyEntry> saved = [];

    internal bool IsActive => active;

    internal void Reset()
    {
        cachedWorld = 0;
        cachedInstance = 0;
        lastScanUtc = DateTimeOffset.MinValue;
        layouts = [];
        liveEnemyCount = 0;
        active = false;
        saved.Clear();
    }

    internal Godot4TrialTarget? ReadTarget(Unreal427Reflection reflection, BoundedReader budget,
        Unreal427LocalPlayer owner, Unreal427VehicleOwner? vehicle, string identity, bool canEdit,
        bool forceScan = false)
    {
        if (!owner.Standalone) return null;
        bool worldChanged = cachedWorld != owner.World.Address || cachedInstance != owner.Instance.Address;
        var now = DateTimeOffset.UtcNow;
        var interval = layouts.Count == 0 && reflection.ObjectCountTotal > 131_072
            ? TimeSpan.FromSeconds(30) : RescanInterval;
        if (!active && (worldChanged || forceScan || (now - lastScanUtc) >= interval))
            Discover(reflection, budget, owner, vehicle, now);

        if (!active && (layouts.Count == 0 || liveEnemyCount == 0))
            return null;

        string note = active
            ? $"已将 {saved.Count} 个存活敌方目标生命压至 1；关闭将仅还原仍存活的 1 血目标（不复活已击杀敌人）"
            : $"已定位 {liveEnemyCount} 个存活敌方目标的生命存储（严格排除玩家与友方，纯反射批改）";

        var field = new EngineAttribute(FieldName, active ? "true" : "false", "Bool",
            Label: "推测：敌方残血（一击必杀）",
            Note: note,
            CanTrialWrite: canEdit,
            EditScope: canEdit ? "游戏开关" : "",
            EvidenceRank: 10,
            CanLock: false,
            WriteUnavailableReason: canEdit ? "" : "单人归属或进程兼容性尚未确认。")
        {
            ShowInQuickPanel = true,
            Group = "核心状态",
            Structure = new("enemycombat", "player_core", "runtime", false, false)
        };
        Godot4MemoryGuard[] contextGuards = [.. owner.Guards, .. (vehicle?.Guards ?? [])];
        var storage = new Godot4Storage(owner.Instance.Address, [active ? (byte)1 : (byte)0], field,
            ContextGuards: contextGuards);
        string sig = string.Join(",", layouts.Select(l => l.ClassAddress.ToString("X", CultureInfo.InvariantCulture)));
        var trial = new Godot4TrialTarget(identity, $"ue427:enemy-1hp:{sig}", storage, 0, 1, IntegerOnly: false);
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

        var current = ReadTarget(reflection, budget, owner, vehicle, identity, canEdit: true, forceScan: true);
        if (current == null || string.IsNullOrEmpty(request.StorageBinding)
            || !string.Equals(request.StorageBinding, current.Storage.Field.StorageBinding, StringComparison.Ordinal))
            return new(false, false, "敌方目标绑定已变化，请刷新后重试；没有写入。");

        string normalized = request.NewValue.Trim().ToLowerInvariant();
        bool wantOn = normalized is "true" or "1";
        bool wantOff = normalized is "false" or "0";
        if (!wantOn && !wantOff)
            return new(false, false, "开关请输入 true 或 false；没有写入。");

        return wantOff
            ? Restore(source, reflection)
            : ClampAll(source, reflection, budget, owner, vehicle);
    }

    internal EngineWriteResult Restore(IMemorySource source, Unreal427Reflection reflection)
    {
        if (!active || saved.Count == 0)
        {
            active = false;
            saved.Clear();
            return new(false, true, "敌方残血开关当前未开启。", ObservedValue: "false");
        }
        int restored = 0;
        int skippedDead = 0;
        int total = saved.Count;
        foreach (var entry in saved)
        {
            if (reflection.ReadObject(entry.ObjectAddress) is not { IsInstance: true } live
                || live.Index != entry.ObjectIndex || live.Serial != entry.ObjectSerial)
            {
                skippedDead++;
                continue;
            }
            var currentBytes = new byte[entry.OriginalBytes.Length];
            if (!source.Read(entry.Address, currentBytes, currentBytes.Length))
            {
                skippedDead++;
                continue;
            }
            // Never resurrect dead or already-damaged enemies: only restore if still at clamped ~1 HP.
            double currentValue = DecodeNumeric(currentBytes, entry.Kind);
            if (!double.IsFinite(currentValue) || Math.Abs(currentValue - 1.0) > 0.05)
            {
                skippedDead++;
                continue;
            }
            if (source.Write(entry.Address, entry.OriginalBytes))
                restored++;
        }
        saved.Clear();
        active = false;
        string extra = skippedDead > 0 ? $"（已跳过 {skippedDead} 个已死亡或状态变化的敌方目标）" : "";
        return new(true, true, $"已还原 {restored}/{total} 个仍存活敌方目标的原始生命值{extra}。", ObservedValue: "false");
    }

    EngineWriteResult ClampAll(IMemorySource source, Unreal427Reflection reflection, BoundedReader budget,
        Unreal427LocalPlayer owner, Unreal427VehicleOwner? vehicle)
    {
        if (active)
            return new(false, true, "敌方残血开关已开启。", ObservedValue: "true");
        if (layouts.Count == 0)
            return new(false, false, "当前场景未定位到存活敌方生命存储；没有写入。");

        var protectedSet = BuildProtectedSet(owner, vehicle);
        var classMap = layouts.ToDictionary(l => l.ClassAddress);
        var instances = reflection.FindInstancesByClasses(classMap.Keys.ToHashSet(), MaximumEnemies, budget, maxMs: 140);
        int touchedEnemies = 0;
        int written = 0;
        saved.Clear();

        foreach (var obj in instances)
        {
            if (touchedEnemies >= MaximumEnemies) break;
            if (IsProtectedObject(reflection, obj, protectedSet)) continue;
            if (!classMap.TryGetValue(obj.Class, out var layout)) continue;

            bool enemyClamped = false;
            foreach (var entry in EnumerateLivingHpEntries(reflection, obj, layout))
            {
                byte[] one = EncodeOne(entry.Kind);
                var readback = new byte[one.Length];
                if (!source.Write(entry.Address, one)) continue;
                if (!source.Read(entry.Address, readback, readback.Length) || !readback.SequenceEqual(one)) continue;
                saved.Add(entry);
                written++;
                enemyClamped = true;
            }
            if (enemyClamped) touchedEnemies++;
        }

        if (written == 0)
            return new(false, false, "当前没有生命值大于 1 的存活敌方目标可压血；没有写入。");

        active = true;
        liveEnemyCount = Math.Max(liveEnemyCount, touchedEnemies);
        return new(true, true, $"已将 {touchedEnemies} 个存活敌方目标的生命压至 1（已跳过玩家、友方与死亡目标）。", ObservedValue: "true");
    }

    void Discover(Unreal427Reflection reflection, BoundedReader budget, Unreal427LocalPlayer owner,
        Unreal427VehicleOwner? vehicle, DateTimeOffset now)
    {
        cachedWorld = owner.World.Address;
        cachedInstance = owner.Instance.Address;
        lastScanUtc = now;
        if (!active)
        {
            layouts = [];
            liveEnemyCount = 0;
        }

        try
        {
            var protectedSet = BuildProtectedSet(owner, vehicle);
            var candidates = reflection.FindClassNameMatches(IsEnemyClassName, maxClasses: MaximumEnemyClasses,
                maxInstances: MaximumEnemies, budget, maxMs: 100);
            if (candidates.Count == 0) return;

            var discoveredLayouts = new List<EnemyLayout>();
            int living = 0;
            foreach (var group in candidates.GroupBy(obj => obj.Class))
            {
                var sample = group.First();
                if (InspectLayout(reflection, sample) is not { } layout) continue;
                int matched = 0;
                foreach (var obj in group)
                {
                    if (IsProtectedObject(reflection, obj, protectedSet)) continue;
                    if (EnumerateLivingHpEntries(reflection, obj, layout).Count > 0)
                        matched++;
                }
                if (matched > 0)
                {
                    discoveredLayouts.Add(layout);
                    living += matched;
                }
            }
            if (discoveredLayouts.Count > 0)
            {
                layouts = discoveredLayouts;
                liveEnemyCount = living;
            }
        }
        catch (Exception error) when (error is TimeoutException or IOException or InvalidDataException)
        {
            // Optional enemy combat discovery never blocks regular player/vehicle attributes.
        }
    }

    static HashSet<ulong> BuildProtectedSet(Unreal427LocalPlayer owner, Unreal427VehicleOwner? vehicle)
    {
        var set = new HashSet<ulong>
        {
            owner.Pawn.Address,
            owner.Controller.Address,
            owner.Player.Address,
            owner.World.Address,
            owner.Instance.Address
        };
        if (vehicle != null)
        {
            set.Add(vehicle.Actor.Address);
            if (vehicle.Manager != null) set.Add(vehicle.Manager.Address);
        }
        set.Remove(0);
        return set;
    }

    static bool IsProtectedObject(Unreal427Reflection reflection, Unreal427Object obj, HashSet<ulong> protectedSet)
    {
        if (protectedSet.Contains(obj.Address)) return true;
        if (reflection.Name(obj) is { } objName && objName.StartsWith("Default__", StringComparison.Ordinal))
            return true;
        ulong outer = obj.Outer;
        for (int depth = 0; depth < 8 && outer != 0; depth++)
        {
            if (protectedSet.Contains(outer)) return true;
            if (reflection.ReadObject(outer) is not { } parent) break;
            if (reflection.ReadObject(parent.Class) is { } parentClass
                && reflection.Name(parentClass) is { Length: > 0 } cls && ContainsExcludedTerm(cls))
                return true;
            outer = parent.Outer;
        }
        return false;
    }

    static EnemyLayout? InspectLayout(Unreal427Reflection reflection, Unreal427Object sample)
    {
        if (reflection.Properties(sample) is not { } props) return null;
        var paths = new List<HealthPath>();

        foreach (var prop in props)
        {
            if (prop.Type is "FloatProperty" or "DoubleProperty" or "IntProperty"
                && IsHealthLeafName(prop.Name))
            {
                paths.Add(new(null, prop));
                continue;
            }
            if (prop.Type == "StructProperty" && IsHealthStructName(prop.Name)
                && reflection.StructMembers(prop) is { Count: > 0 } members)
            {
                foreach (var member in members)
                {
                    if (member.Type is "FloatProperty" or "DoubleProperty" or "IntProperty"
                        && IsStructCurrentName(member.Name))
                        paths.Add(new(prop, member));
                }
            }
        }
        return paths.Count == 0 ? null : new(sample.Class, paths);
    }

    static List<EnemyEntry> EnumerateLivingHpEntries(Unreal427Reflection reflection, Unreal427Object obj,
        EnemyLayout layout)
    {
        var result = new List<EnemyEntry>();
        foreach (var path in layout.Paths)
        {
            ulong containerAddr = obj.Address + (uint)(path.ContainerStruct?.Offset ?? 0);
            if (reflection.Scalar(containerAddr, path.ScalarProperty, out _) is not
                { Kind: NumberKind.Float32 or NumberKind.Float64 or NumberKind.Int32 } reading)
                continue;
            // Strictly living enemies with HP > 1; never touch dead (<= 0) or already-1-HP targets.
            if (!double.IsFinite(reading.Value) || reading.Value <= 1.0 || reading.Value > MaxReasonableHp)
                continue;
            ulong address = containerAddr + (uint)path.ScalarProperty.Offset;
            result.Add(new(address, obj.Address, obj.Index, obj.Serial, reading.Kind, reading.Bytes));
        }
        return result;
    }

    static byte[] EncodeOne(NumberKind kind) => kind switch
    {
        NumberKind.Float32 => BitConverter.GetBytes(1.0f),
        NumberKind.Float64 => BitConverter.GetBytes(1.0d),
        NumberKind.Int32 => BitConverter.GetBytes(1),
        _ => throw new InvalidOperationException("Unsupported enemy HP scalar kind.")
    };

    static double DecodeNumeric(byte[] bytes, NumberKind kind) => kind switch
    {
        NumberKind.Float32 when bytes.Length == 4 => BitConverter.ToSingle(bytes),
        NumberKind.Float64 when bytes.Length == 8 => BitConverter.ToDouble(bytes),
        NumberKind.Int32 when bytes.Length == 4 => BitConverter.ToInt32(bytes),
        _ => double.NaN
    };

    internal static bool IsEnemyClassName(string className)
    {
        if (string.IsNullOrWhiteSpace(className)) return false;
        if (ContainsExcludedTerm(className)) return false;
        string norm = EngineFieldNames.Normalize(className);
        foreach (string term in EnemyClassTerms)
            if (norm.Contains(term, StringComparison.Ordinal))
                return true;
        return false;
    }

    static bool ContainsExcludedTerm(string className)
    {
        string norm = EngineFieldNames.Normalize(className);
        foreach (string excluded in ExcludedClassTerms)
            if (norm.Contains(excluded, StringComparison.Ordinal))
                return true;
        return false;
    }

    static bool IsHealthLeafName(string name)
    {
        string norm = EngineFieldNames.Normalize(name);
        if (norm.Contains("max", StringComparison.Ordinal) || norm.Contains("base", StringComparison.Ordinal)
            || norm.Contains("regen", StringComparison.Ordinal) || norm.Contains("damage", StringComparison.Ordinal)
            || norm.Contains("scale", StringComparison.Ordinal) || norm.Contains("mult", StringComparison.Ordinal)
            || norm.Contains("rate", StringComparison.Ordinal) || norm.Contains("percent", StringComparison.Ordinal)
            || norm.Contains("ratio", StringComparison.Ordinal))
            return false;
        return HealthLeafTerms.Contains(norm);
    }

    static bool IsHealthStructName(string name)
    {
        string norm = EngineFieldNames.Normalize(name);
        foreach (string term in StructHealthTerms)
            if (norm.Contains(term, StringComparison.Ordinal))
                return true;
        return false;
    }

    static bool IsStructCurrentName(string name)
    {
        string norm = EngineFieldNames.Normalize(name);
        return StructCurrentMemberTerms.Contains(norm);
    }
}
