// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using CheatL.Core;

namespace CheatL.GodotProbe;

// Cross-game UE 4.27 global game speed via standard built-in UWorld -> PersistentLevel -> WorldSettings -> TimeDilation.
internal static class Unreal427TimeDilation
{
    internal const string FieldName = "world.TimeDilation";
    const double MinScale = 0.001;
    const double MaxScale = 10000.0;

    internal static Godot4TrialTarget? ReadTarget(Unreal427Reflection reflection, Unreal427LocalPlayer owner,
        string identity, Unreal427VehicleOwner? vehicle, bool canEdit)
    {
        var guards = new List<Godot4MemoryGuard>();
        Unreal427Object? level = null;
        if (reflection.Reference(owner.World, "PersistentLevel", guards) is > 0 and var persistentAddr
            && reflection.ReadObject(persistentAddr, guards) is { IsInstance: true } persistent
            && reflection.IsEngineType(persistent, "Level"))
        {
            level = persistent;
        }
        else if (owner.Pawn.Outer > 0
            && reflection.ReadObject(owner.Pawn.Outer, guards) is { IsInstance: true } pawnLevel
            && reflection.IsEngineType(pawnLevel, "Level"))
        {
            level = pawnLevel;
        }

        if (level == null
            || reflection.Reference(level, "WorldSettings", guards) is not (> 0 and var settingsAddr)
            || reflection.ReadObject(settingsAddr, guards) is not { IsInstance: true } worldSettings
            || reflection.Property(worldSettings, "TimeDilation") is not { } prop
            || reflection.Scalar(worldSettings, prop, out _) is not { Kind: NumberKind.Float32 or NumberKind.Float64 } scalar
            || !double.IsFinite(scalar.Value) || scalar.Value <= 0 || scalar.Value > 100000)
        {
            return null;
        }

        string formatted = scalar.Kind == NumberKind.Float32
            ? ((float)scalar.Value).ToString("R", CultureInfo.InvariantCulture)
            : scalar.Value.ToString("R", CultureInfo.InvariantCulture);
        var field = new EngineAttribute(FieldName, formatted, scalar.Kind.ToString(),
            Label: "全局游戏倍速",
            Note: "UE 引擎内置 WorldSettings.TimeDilation（纯数据倍速，范围 0.001x–10000x，无注入）",
            CanTrialWrite: canEdit,
            EditUnit: "x",
            EditScope: canEdit ? "直接成员" : "",
            Meaning: new("M-TIME-SCALE", "current_state", "current_object", ["attributes"], "adapter_contract"),
            EvidenceRank: 10,
            CanLock: canEdit,
            WriteUnavailableReason: canEdit ? "" : "单人归属或进程兼容性尚未确认。")
        {
            ShowInQuickPanel = true,
            LiveLockTarget = canEdit,
            Group = "核心状态",
            Structure = new("worldsettings", "player_core", "runtime", false, false)
        };

        Godot4MemoryGuard[] contextGuards =
        [
            .. owner.Guards,
            .. (vehicle?.Guards ?? []),
            .. guards
        ];
        var storage = new Godot4Storage(worldSettings.Address + (uint)prop.Offset, scalar.Bytes, field,
            ContextGuards: contextGuards);
        var trial = new Godot4TrialTarget(identity,
            FormattableString.Invariant($"ue427:time:{worldSettings.Class:X}:{prop.Offset}:{FieldName}"),
            storage, MinScale, MaxScale, IntegerOnly: false);
        return trial with
        {
            Storage = storage with
            {
                Field = field with { StorageBinding = canEdit ? Godot4Trial.StorageBinding(trial) : null }
            }
        };
    }
}
