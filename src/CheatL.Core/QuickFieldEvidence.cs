using System.Globalization;

namespace CheatL.Core;

// Display evidence only. Never used to authorize a write, lock or rebind.
public enum QuickEvidence { Unverified, Candidate, Official, Core, Readback, Verified }

public static class QuickFieldEvidence
{
    public static bool Strong(QuickEvidence value) =>
        value is QuickEvidence.Verified or QuickEvidence.Readback or QuickEvidence.Core;

    public static QuickEvidence Classify(EngineAttribute field, bool live, bool canEdit, bool core,
        bool official, bool confirmed, bool? readback)
    {
        if (!live || !TrainerCatalog.HasScalarReading(field) || field.ObservedSnapback ||
            field.Structure?.SupersededByPair == true || readback == false)
            return QuickEvidence.Unverified;
        bool numeric = double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                       && double.IsFinite(value);
        if (!numeric && !(field.Type == "Bool" && bool.TryParse(field.Value, out _)))
            return QuickEvidence.Unverified;
        bool bound = canEdit && field.CanTrialWrite && !string.IsNullOrWhiteSpace(field.StorageBinding);
        if (bound && confirmed) return QuickEvidence.Verified;
        if (bound && readback == true) return QuickEvidence.Readback;
        if (bound && core && (!numeric || value != 0)) return QuickEvidence.Core;
        if (official) return QuickEvidence.Official;
        return bound && (!numeric || value != 0) ? QuickEvidence.Candidate : QuickEvidence.Unverified;
    }
}
