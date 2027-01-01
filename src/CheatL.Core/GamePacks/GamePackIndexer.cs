// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Buffers;
using System.Text;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Cross-game read-only game pack indexer coordinating registered <see cref="IGamePackProvider"/> implementations.
/// Extracts bounded resource/item IDs, entity templates, and numeric config keys without executing scripts or modifying files.
/// </summary>
public sealed class GamePackIndexer
{
    static readonly HashSet<string> BinarySubfolders = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "binaries", "win64", "win32", "x64", "x86", "release", "shipping", "retail" };

    static readonly HashSet<string> NoiseFieldKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "x", "y", "z", "w", "r", "g", "b", "a", "u", "v", "id", "index", "order", "layer", "version",
        "width", "height", "depth", "size", "scale", "offset", "padding", "margin", "spacing", "align",
        "rotation", "angle", "pitch", "yaw", "roll", "fov", "alpha", "opacity", "color", "tint",
        "font", "fontsize", "lineheight", "visible", "enabled", "disabled", "hidden", "locked",
        "min", "max", "value", "count", "type", "mode", "flag", "flags", "mask", "state", "status",
        "highlight_grid", "sellable", "mission_mode", "disableable", "allow_overflow", "hud_visible",
        "is_shortcut_bindable", "difficulty_cost_apply", "hide_treasures", "min_radius", "limit",
        "lod", "mip", "shadow", "shadows", "cast_shadow", "receive_shadow", "sort_order", "z_index",
        "priority", "channel", "volume", "gain", "pan", "loop", "autoplay", "fade", "duration", "delay",
        "amount", "initial_amount", "random_rotation", "is_unique", "idle", "wait", "silence", "infinity",
        "is_manual", "update_health_uniform", "destroy_comp_delay", "can_spawn_when_visible", "dominance_group"
    };

    readonly IReadOnlyList<IGamePackProvider> providers;

    public GamePackIndexer(IEnumerable<IGamePackProvider>? customProviders = null)
    {
        providers = (customProviders ?? CreateDefaultProviders())
            .OrderByDescending(p => p.Priority)
            .ThenBy(p => p.ProviderId, StringComparer.Ordinal)
            .ToArray();
    }

    public static IReadOnlyList<IGamePackProvider> CreateDefaultProviders() =>
    [
        new ZipGamePackProvider(),
        new GodotPckGamePackProvider(),
        new RpgMakerGamePackProvider(),
        new RenPyRpaGamePackProvider(),
        new ElectronAsarGamePackProvider(),
        new ValveVpkGamePackProvider(),
        new UnrealPakGamePackProvider(),
        new UnityAssetsGamePackProvider(),
        new BsaBa2GamePackProvider(),
        new LarianLspkGamePackProvider(),
        new FromSoftBndGamePackProvider(),
        new LooseDirectoryGamePackProvider()
    ];

    public IReadOnlyList<IGamePackProvider> Providers => providers;

    /// <summary>
    /// Penetrates conventional binary subfolders (e.g. bin/, Binaries/Win64/) to resolve the game's installation root.
    /// </summary>
    public static string? ResolveGameRootFromExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath))
            return null;
        string fullExe;
        try { fullExe = Path.GetFullPath(executablePath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        string? dir = Path.GetDirectoryName(fullExe);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
        if (SteamSaveRoots.TryExtractSteamInstallContext(fullExe, out _, out _, out string steamInstallFolder)
            && Directory.Exists(steamInstallFolder))
            return steamInstallFolder;
        string current = dir;
        string? driveRoot = Path.GetPathRoot(current);
        for (int up = 0; up < 4; up++)
        {
            string leaf = Path.GetFileName(current);
            if (string.IsNullOrEmpty(leaf) || !BinarySubfolders.Contains(leaf)) break;
            string? parent = Directory.GetParent(current)?.FullName;
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent)) break;
            // Never escalate a binary subfolder climb onto a filesystem/drive root (e.g. C:\Bin\Game.exe -> C:\).
            if (!string.IsNullOrEmpty(driveRoot) && string.Equals(parent, driveRoot, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }
        return current;
    }

    public GamePackIndex IndexGameDirectory(
        string gameRootDirectory,
        GamePackIndexBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        budget ??= GamePackIndexBudget.Default;
        var clock = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(gameRootDirectory))
            return EmptyIndex("", clock.Elapsed);

        string root = SavePaths.Normalize(gameRootDirectory);
        SavePaths.CheckLinks(root);
        if (!Directory.Exists(root))
            return EmptyIndex(root, clock.Elapsed);

        var usedProviders = new List<string>();
        var indexedPacks = new List<string>();
        var templates = new List<GamePackEntityTemplate>();
        var agg = new Dictionary<string, FieldAccumulator>(StringComparer.OrdinalIgnoreCase);
        var tableNames = new Dictionary<(string,string,ulong),string>();
        var resourceIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var numericHints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        int examinedEntries = 0;
        int parsedEntries = 0;
        long bytesRead = 0;
        bool limitReached = false;

        foreach (var provider in providers)
        {
            if (cancellationToken.IsCancellationRequested || clock.ElapsedMilliseconds >= budget.MaxTimeMs
                || parsedEntries >= budget.MaxParsedEntries || bytesRead >= budget.MaxTotalReadBytes)
            {
                limitReached = true;
                break;
            }

            IReadOnlyList<string> sources;
            try
            {
                if (!provider.CanHandle(root)) continue;
                sources = provider.DiscoverSources(root, budget, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or NotSupportedException)
            {
                continue;
            }

            if (sources.Count == 0) continue;
            usedProviders.Add(provider.ProviderId);

            int perSourceCap = sources.Count <= 1
                ? budget.MaxParsedEntries
                : Math.Max(48, budget.MaxParsedEntries / Math.Min(sources.Count, 5));

            foreach (string source in sources)
            {
                if (cancellationToken.IsCancellationRequested || clock.ElapsedMilliseconds >= budget.MaxTimeMs
                    || parsedEntries >= budget.MaxParsedEntries || bytesRead >= budget.MaxTotalReadBytes)
                {
                    limitReached = true;
                    break;
                }

                indexedPacks.Add(source);
                int parsedInSource = 0;
                try
                {
                    provider.CollectEntries(source, budget, (entry, openStream) =>
                    {
                        if (cancellationToken.IsCancellationRequested || clock.ElapsedMilliseconds >= budget.MaxTimeMs
                            || parsedEntries >= budget.MaxParsedEntries || bytesRead >= budget.MaxTotalReadBytes)
                        {
                            limitReached = true;
                            return false;
                        }
                        if (parsedInSource >= perSourceCap)
                            return false;

                        examinedEntries++;
                        if (entry.UncompressedBytes <= 0 || entry.UncompressedBytes > budget.MaxEntryBytes)
                            return true;

                        long remaining = budget.MaxTotalReadBytes - bytesRead;
                        if (entry.UncompressedBytes > remaining)
                        {
                            limitReached = true;
                            return true; // A later, smaller entry may still fit.
                        }
                        int readLimit = (int)Math.Min(budget.MaxEntryBytes, remaining);
                        string? text = ReadBoundedText(openStream, readLimit, out int readCount);
                        bytesRead += readCount;
                        if ((!entry.IsSizeEstimate && readCount != entry.UncompressedBytes) || string.IsNullOrWhiteSpace(text)) return true;

                        parsedEntries++;
                        parsedInSource++;
                        var extracted = GamePackConfigParsers.Parse(entry, text);
                        foreach (var (id, name) in extracted.IdNames)
                        {
                            if (tableNames.Count >= 65536) break;
                            tableNames.TryAdd((entry.PackPath,entry.EntryPath,id),name);
                        }
                        foreach (var (rawKey, val, category, locKey) in extracted.Fields)
                        {
                            if (NoiseFieldKeys.Contains(rawKey)) continue;
                            string norm = EngineFieldNames.Normalize(rawKey);
                            if (norm.Length < 2 || NoiseFieldKeys.Contains(norm)) continue;

                            if (!agg.TryGetValue(norm, out var acc))
                            {
                                acc = new FieldAccumulator(norm, rawKey, category, val, entry.EntryPath, locKey);
                                agg[norm] = acc;
                            }
                            else
                            {
                                acc.Record(category, val, locKey);
                            }

                            if (category == "resource")
                            {
                                resourceIds.TryAdd(rawKey, locKey ?? entry.EntryPath);
                                if (!norm.Equals(rawKey, StringComparison.OrdinalIgnoreCase))
                                    resourceIds.TryAdd(norm, locKey ?? entry.EntryPath);
                            }
                            else if (category == "stat_key")
                            {
                                numericHints.TryAdd(rawKey, val);
                            }
                        }

                        foreach (var tpl in extracted.Templates)
                        {
                            if (templates.Count < 256) templates.Add(tpl);
                        }

                        return true;
                    }, cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or NotSupportedException)
                {
                    // Skip unreadable/corrupt archive without aborting the remaining packs.
                }
            }
        }

        var priors = agg.Values
            .Select(a => a.ToRecord())
            .OrderByDescending(p => p.Category == "resource" ? 3 : p.Category == "item" ? 2 : 1)
            .ThenByDescending(p => p.OccurrenceCount)
            .ThenBy(p => p.RawKey, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.RawKey, StringComparer.Ordinal)
            .Take(1024)
            .ToArray();

        return new GamePackIndex(
            root,
            usedProviders.AsReadOnly(),
            indexedPacks.AsReadOnly(),
            examinedEntries,
            parsedEntries,
            bytesRead,
            limitReached,
            clock.Elapsed,
            priors,
            templates.AsReadOnly(),
            resourceIds,
            numericHints) { TableNames=tableNames.AsReadOnly() };
    }

    internal static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    static readonly Encoding Utf16Le = new UnicodeEncoding(false, false, true);
    static readonly Encoding Utf16Be = new UnicodeEncoding(true, false, true);

    static string? ReadBoundedText(Func<Stream> openStream, int maxBytes, out int readBytes)
    {
        readBytes = 0;
        if (maxBytes <= 0) return null;
        byte[] raw = ArrayPool<byte>.Shared.Rent(Math.Min(maxBytes,4096));
        try
        {
            using var stream = openStream();
            while (readBytes < maxBytes)
            {
                if (readBytes == raw.Length)
                {
                    var next = ArrayPool<byte>.Shared.Rent((int)Math.Min(maxBytes,2L * raw.Length));
                    raw.AsSpan(0,readBytes).CopyTo(next);
                    ArrayPool<byte>.Shared.Return(raw,clearArray:true);
                    raw = next;
                }
                int read = stream.Read(raw,readBytes,Math.Min(maxBytes,raw.Length)-readBytes);
                if (read == 0) break;
                readBytes += read;
            }
            if (readBytes == 0 || readBytes == maxBytes && stream.ReadByte() != -1) return null;
            int len = readBytes;
            if (ContainsBinaryNulls(raw.AsSpan(0, len))) return null;
            if (len >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
                return Utf16Le.GetString(raw, 2, len - 2);
            if (len >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
                return Utf16Be.GetString(raw, 2, len - 2);
            if (len >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
                return StrictUtf8.GetString(raw, 3, len - 3);
            return StrictUtf8.GetString(raw, 0, len);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }
        finally { ArrayPool<byte>.Shared.Return(raw,clearArray:true); }
    }

    static bool ContainsBinaryNulls(ReadOnlySpan<byte> sample)
    {
        // Allow UTF-16 BOM, reject raw NUL bytes in binary files.
        if (sample.Length >= 2 && ((sample[0] == 0xFF && sample[1] == 0xFE) || (sample[0] == 0xFE && sample[1] == 0xFF)))
            return false;
        return sample.IndexOf((byte)0) >= 0;
    }

    static GamePackIndex EmptyIndex(string root, TimeSpan elapsed) =>
        new(root, [], [], 0, 0, 0, false, elapsed, [], [],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    sealed class FieldAccumulator(string normalizedKey, string rawKey, string category, string sampleValue, string sampleSource, string? locKey)
    {
        public string NormalizedKey { get; } = normalizedKey;
        public string RawKey { get; private set; } = rawKey;
        public string Category { get; private set; } = category;
        public int Count { get; private set; } = 1;
        public string SampleValue { get; } = sampleValue;
        public string SampleSource { get; } = sampleSource;
        public string? LocalizationKey { get; private set; } = locKey;

        public void Record(string category, string val, string? locKey)
        {
            Count++;
            // Resource declarations outrank generic stat_key occurrences.
            if (category == "resource" && Category != "resource") Category = "resource";
            else if (category == "item" && Category == "stat_key") Category = "item";
            if (LocalizationKey == null && !string.IsNullOrWhiteSpace(locKey)) LocalizationKey = locKey;
        }

        public GamePackFieldPrior ToRecord()
        {
            string? hint = Category switch
            {
                "resource" => "资源包资源ID",
                "item" => "资源包道具ID",
                _ => null
            };
            return new GamePackFieldPrior(NormalizedKey, RawKey, Category, Count, SampleValue, SampleSource, LocalizationKey, hint);
        }
    }
}

/// <summary>
/// Non-invasive bridge connecting read-only <see cref="GamePackIndex"/> priors into generic attribute ranking
/// and local translation context without ever granting write permission or introducing game-specific rules.
/// </summary>
public static class GamePackPriorHelper
{
    /// <summary>
    /// Computes a bounded non-invasive ranking boost (0..8) when a discovered field matches a verified
    /// resource ID or recurring numeric stat key indexed from the game's own packs.
    /// </summary>
    public static int ComputeRankingBoost(GamePackIndex? index, string fieldName, string fieldToken, out string? explanation)
    {
        explanation = null;
        if (index == null || index.FieldPriors.Count == 0) return 0;

        GamePackFieldPrior? prior = null;
        if (!index.TryGetFieldPrior(fieldToken, out prior))
        {
            string leaf = EngineFieldNames.SemanticKey(fieldName);
            if (leaf.Length > 0) index.TryGetFieldPrior(leaf, out prior);
        }
        if (prior == null) return 0;

        if (prior.Category == "resource")
        {
            explanation = $"资源包索引印证资源「{prior.RawKey}」";
            return 8;
        }
        if (prior.Category == "item" && prior.OccurrenceCount >= 2)
        {
            explanation = $"资源包索引印证道具「{prior.RawKey}」";
            return 4;
        }
        if (prior.Category == "stat_key" && prior.OccurrenceCount >= 2)
        {
            explanation = $"资源包索引数值键「{prior.RawKey}」（出现 {prior.OccurrenceCount} 次）";
            return 4;
        }
        return 0;
    }

    /// <summary>
    /// Produces a compact, sanitized ASCII term list (e.g. "carbonium,steel,cobalt,uranium,energy")
    /// suitable for optional injection into local AI translation system prompts.
    /// </summary>
    public static string BuildTranslationContext(GamePackIndex? index, int maxTerms = 16, int maxChars = 128)
    {
        if (index == null || index.FieldPriors.Count == 0 || maxTerms <= 0 || maxChars <= 0)
            return "";
        var terms = index.TopContextTerms(maxTerms);
        if (terms.Count == 0) return "";
        var sb = new StringBuilder(maxChars);
        foreach (string t in terms)
        {
            int needed = sb.Length == 0 ? t.Length : t.Length + 1;
            if (sb.Length + needed > maxChars) break;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(t);
        }
        return sb.ToString();
    }
}
