namespace CheatL.Core.Diagnostics;

// Only finite state codes may reach the short copy path. A missing file cannot
// establish quarantine, nor can installed components prove a runtime block.
public enum SupportFinding
{
    FilesPresent, FilesMissing, FilesUnknown,
    PriorsAbsent, PriorsPartial, PriorsReady, PriorsUnknown,
    OllamaPresent, OllamaMissing, OllamaUnknown,
    ProtectionObserved, ProtectionNotObserved, ProtectionUnknown
}

public sealed record OfflineSupportChecks
{
    public SupportFinding Files { get; }
    public SupportFinding Priors { get; }
    public SupportFinding Ollama { get; }
    public SupportFinding Protection { get; }

    public OfflineSupportChecks(bool? engineFilePresent, int? installedCatalogs, bool completePack,
        bool? ollamaFilePresent, AntiCheatEvidenceLevel protection)
    {
        Files = engineFilePresent switch { true => SupportFinding.FilesPresent, false => SupportFinding.FilesMissing,
            _ => SupportFinding.FilesUnknown };
        Priors = installedCatalogs switch
        {
            0 when !completePack => SupportFinding.PriorsAbsent,
            4 when completePack => SupportFinding.PriorsReady,
            >= 1 and <= 4 when !completePack => SupportFinding.PriorsPartial,
            _ => SupportFinding.PriorsUnknown
        };
        Ollama = ollamaFilePresent switch { true => SupportFinding.OllamaPresent, false => SupportFinding.OllamaMissing,
            _ => SupportFinding.OllamaUnknown };
        Protection = protection switch
        {
            AntiCheatEvidenceLevel.LoadedModule or AntiCheatEvidenceLevel.ComponentsPresent => SupportFinding.ProtectionObserved,
            AntiCheatEvidenceLevel.NotObserved => SupportFinding.ProtectionNotObserved,
            _ => SupportFinding.ProtectionUnknown
        };
    }

    public IReadOnlyList<SupportFinding> Results => [Files, Priors, Ollama, Protection];

    public object PublicEvidence() => new
    {
        schema = "cheatl.offline-support/1", runtime_verified = false,
        installation = Files.ToString(), optional_priors = Priors.ToString(),
        local_ollama = Ollama.ToString(), anti_cheat = Protection.ToString()
    };
}
