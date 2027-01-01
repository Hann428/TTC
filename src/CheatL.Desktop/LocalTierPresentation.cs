using CheatL.Assistant;

namespace CheatL.Desktop;

// One read-only projection for the dropdown, comparison and question drawer.
// No probe, model switch or hardware detection when opening the comparison.
internal sealed record LocalTierPresentation(LocalAiTier Active, string LightStatus, string EnhancedStatus)
{
    internal string? Warning { get; init; }

    internal static string? WarningKey(LocalAiTier tier, LocalModelStatus status, string? failure,
        bool cooling, bool residentConfirmed)
    {
        if (tier == LocalAiTier.ZeroModelT0) return null;
        if (failure == "Tier.Timeout") return "Health.Timeout";
        if (status == LocalModelStatus.ModelMissing) return "Health.Missing";
        if (status == LocalModelStatus.Offline) return "Health.Offline";
        if (cooling || failure != null) return "Health.Fallback";
        return status == LocalModelStatus.ResidentReady && residentConfirmed ? null : "Health.Cold";
    }

    internal static string Title(LocalAiTier tier) => tier switch
    {
        LocalAiTier.Light3B => "Tier.Light",
        LocalAiTier.Enhanced7B => "Tier.Enhanced",
        _ => "Tier.Original"
    };

    internal string Status(LocalAiTier tier) => tier switch
    {
        LocalAiTier.Light3B => LightStatus,
        LocalAiTier.Enhanced7B => EnhancedStatus,
        _ => "Tier.Included"
    };

    internal static LocalTierPresentation From(LocalModelStatus status, LocalAiTier selected,
        string activeTag, LocalAiInventory? inventory, DateTimeOffset now)
    {
        LocalAiTier active = LocalAiTier.ZeroModelT0;
        string Read(LocalAiTier tier)
        {
            if (inventory is not { Online: true }) return "Tier.Unknown";
            bool Current(string tag) => inventory.IsResident(tag) &&
                (!inventory.Placements.TryGetValue(tag, out var placement) ||
                 placement.ExpiresAt is not { } end || end > now);
            string? resident = LocalOllamaRuntime.ResolveInstalledModel(tier, inventory.ResidentTags, false).ModelTag;
            if (status == LocalModelStatus.ResidentReady && selected == tier && Current(activeTag) &&
                LocalAiModels.FindByTag(activeTag)?.Tier == tier)
            {
                active = tier;
                resident = activeTag;
            }
            if (resident != null && Current(resident))
            {
                return inventory.Placements.GetValueOrDefault(resident).Device switch
                {
                    LocalModelDevice.Cpu => "Tier.LoadedCpu",
                    LocalModelDevice.Gpu => "Tier.LoadedGpu",
                    _ => "Tier.Loaded"
                };
            }
            return LocalOllamaRuntime.ResolveInstalledModel(tier, inventory.InstalledTags, false).ModelTag == null
                ? "Tier.Missing" : "Tier.Installed";
        }

        string light = Read(LocalAiTier.Light3B);
        string enhanced = Read(LocalAiTier.Enhanced7B);
        return new(active, light, enhanced);
    }
}
