// SPDX-License-Identifier: GPL-3.0-or-later
namespace CheatL.GodotProbe;

internal readonly record struct Godot4DiscoveryPlan(string Label, uint InitialSlots, uint InitialBlock,
    long InitialBytes, double InitialSeconds, uint SteadySlots,
    int InitialRankSamples, long InitialRankBytes, double InitialRankSeconds)
{
    const long MiB = 1024 * 1024;
    const long GiB = 1024 * MiB;

    internal static Godot4DiscoveryPlan Current { get; } =
        ForHardware(Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    internal static Godot4DiscoveryPlan ForHardware(int logicalCores, long availableMemory) =>
        logicalCores <= 4 || availableMemory < 10 * GiB
            ? new("轻量扫描", 8192, 256, 12 * MiB, .8, 4096, 16, 512 * 1024, .25)
            : logicalCores >= 16 && availableMemory >= 24 * GiB
                ? new("高配快扫", 131072, 1024, 48 * MiB, 1.5, 8192, 128, 3 * MiB, .45)
                : new("标准扫描", 32768, 512, 24 * MiB, 1.2, 6144, 48, 1536 * 1024, .35);

    internal (uint Slots, uint Block, long Bytes, double Seconds) Budget(bool firstSweep) =>
        firstSweep ? (InitialSlots, InitialBlock, InitialBytes, InitialSeconds)
            : (SteadySlots, 256, 4 * MiB, .8);

    internal (int Samples, long Bytes, double Seconds) RankBudget(bool unseenPath) =>
        unseenPath ? (InitialRankSamples, InitialRankBytes, InitialRankSeconds) : (8, 512 * 1024, .25);

    internal (long Bytes, double Seconds) ProjectionBudget() => InitialSlots switch
    {
        >= 131072 => (4 * MiB, 1.2),
        >= 32768 => (2 * MiB, .6),
        _ => (MiB, .4)
    };
}
