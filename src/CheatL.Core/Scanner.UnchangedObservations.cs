namespace CheatL.Core;

public sealed partial class Scanner
{
    public (string Status, bool Matched) FilterUnchangedObservations()
    {
        lock (gate)
        {
            if (exactHits != null || exactSearching)
                throw new InvalidOperationException("数值未变条件只用于变化观察；精确查找可以输入同一数值再缩窄。");

            double now = clock.Elapsed.TotalSeconds;
            var result = NarrowCurrent(candidate =>
            {
                if (candidate.History.At(now, 1) is not { } prior || prior.Time < trackingStarted)
                    return false;
                return candidate.LastRead > prior.Time && now - candidate.LastRead <= 1
                    && (candidate.LastChange == null || candidate.LastChange.After.Time <= prior.Time)
                    && Numbers.Format(candidate.LastBytes, candidate.Kind) == prior.Text;
            }, keepWatchingOnMiss: true);
            return (result.Status, result.Matched);
        }
    }
}
