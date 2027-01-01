namespace CheatL.Assistant;

public sealed record DecisionLayerTelemetrySnapshot(
    long ExperienceQueries,
    long ExperienceHits,
    long MotifQueries,
    long MotifHits,
    long HighRiskWarningsShown,
    long NeighborQueries,
    long NeighborHits,
    long DiscoveryQueries,
    long DiscoveryHits,
    DateTimeOffset SessionStartedUtc)
{
    public long TotalQueries => ExperienceQueries + MotifQueries + NeighborQueries + DiscoveryQueries;
    public long TotalHits => ExperienceHits + MotifHits + NeighborHits + DiscoveryHits;
    public double OverallHitRate => TotalQueries > 0 ? (double)TotalHits / TotalQueries : 0.0;
}

/// <summary>
/// Process-lifetime, in-memory, lock-free telemetry counters for the decision layer.
/// Never touches disk or records game names / memory values.
/// </summary>
public sealed class DecisionLayerTelemetry
{
    long experienceQueries;
    long experienceHits;
    long motifQueries;
    long motifHits;
    long highRiskWarnings;
    long neighborQueries;
    long neighborHits;
    long discoveryQueries;
    long discoveryHits;
    readonly DateTimeOffset startedUtc = DateTimeOffset.UtcNow;

    public void RecordExperienceQuery(bool hit)
    {
        Interlocked.Increment(ref experienceQueries);
        if (hit) Interlocked.Increment(ref experienceHits);
    }

    public void RecordMotifQuery(bool hit, bool highRiskWarning = false)
    {
        Interlocked.Increment(ref motifQueries);
        if (hit) Interlocked.Increment(ref motifHits);
        if (highRiskWarning) Interlocked.Increment(ref highRiskWarnings);
    }

    public void RecordNeighborQuery(bool hit)
    {
        Interlocked.Increment(ref neighborQueries);
        if (hit) Interlocked.Increment(ref neighborHits);
    }

    public void RecordDiscoveryQuery(bool hit)
    {
        Interlocked.Increment(ref discoveryQueries);
        if (hit) Interlocked.Increment(ref discoveryHits);
    }

    public DecisionLayerTelemetrySnapshot Snapshot() => new(
        Interlocked.Read(ref experienceQueries),
        Interlocked.Read(ref experienceHits),
        Interlocked.Read(ref motifQueries),
        Interlocked.Read(ref motifHits),
        Interlocked.Read(ref highRiskWarnings),
        Interlocked.Read(ref neighborQueries),
        Interlocked.Read(ref neighborHits),
        Interlocked.Read(ref discoveryQueries),
        Interlocked.Read(ref discoveryHits),
        startedUtc);
}
