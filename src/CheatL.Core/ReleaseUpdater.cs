using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace CheatL.Core;

public readonly record struct SemanticVersion(int Major, int Minor, int Patch, string PreRelease = "") : IComparable<SemanticVersion>
{
    public static bool TryParse(string? raw, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        int space = s.IndexOf(' ');
        if (space >= 0) s = s[..space];

        string pre = "";
        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = s[(dash + 1)..].Trim();
            s = s[..dash];
        }

        string[] parts = s.Split('.');
        if (parts.Length is < 2 or > 4) return false;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major)) return false;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minor)) return false;
        int patch = 0;
        if (parts.Length >= 3 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch)) return false;
        version = new SemanticVersion(major, minor, patch, pre);
        return true;
    }

    public int CompareTo(SemanticVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        bool aEmpty = string.IsNullOrEmpty(PreRelease);
        bool bEmpty = string.IsNullOrEmpty(other.PreRelease);
        if (aEmpty && bEmpty) return 0;
        if (aEmpty) return 1;  // 0.1.0 > 0.1.0-rc.1
        if (bEmpty) return -1;

        string[] aParts = PreRelease.Split('.');
        string[] bParts = other.PreRelease.Split('.');
        int len = Math.Min(aParts.Length, bParts.Length);
        for (int i = 0; i < len; i++)
        {
            bool aNum = int.TryParse(aParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int ai);
            bool bNum = int.TryParse(bParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int bi);
            if (aNum && bNum)
            {
                c = ai.CompareTo(bi);
                if (c != 0) return c;
            }
            else if (aNum != bNum)
            {
                return aNum ? -1 : 1; // SemVer 2.0: numeric identifiers have lower precedence than non-numeric
            }
            else
            {
                c = StringComparer.OrdinalIgnoreCase.Compare(aParts[i], bParts[i]);
                if (c != 0) return c;
            }
        }
        return aParts.Length.CompareTo(bParts.Length);
    }

    public bool IsNewerThan(SemanticVersion other) => CompareTo(other) > 0;

    public override string ToString() =>
        string.IsNullOrEmpty(PreRelease) ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{PreRelease}";
}

public sealed record ReleaseAssetInfo(string Name, string DownloadUrl, long SizeBytes, string ContentType);

public sealed record GitHubReleaseInfo(
    string TagName,
    SemanticVersion Version,
    string Title,
    string HtmlUrl,
    string ReleaseNotes,
    DateTimeOffset? PublishedAt,
    bool IsPreRelease,
    ReleaseAssetInfo? PreferredAsset,
    ReleaseAssetInfo? Sha256SumsAsset);

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    NotPublished,
    RateLimited,
    NetworkError,
    InvalidResponse
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    GitHubReleaseInfo? LatestRelease,
    string FallbackReleaseUrl,
    string? ErrorMessage = null);

public readonly record struct UpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    double? Percent,
    double BytesPerSecond,
    bool IsStalled,
    TimeSpan StallDuration,
    string StageKey);

public sealed record UpdateDownloadResult(
    bool Succeeded,
    string? LocalFilePath,
    bool VerifiedSha256,
    string? ActualSha256,
    bool WasStalled,
    bool Cancelled,
    string FallbackReleaseUrl,
    string? ErrorMessage = null);

public static class ReleaseUpdater
{
    public const string DefaultRepository = "Hann428/TTC";
    public static readonly TimeSpan DefaultCheckTimeout = TimeSpan.FromSeconds(12);
    public static readonly TimeSpan DefaultStallThreshold = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan DefaultHardStallTimeout = TimeSpan.FromSeconds(45);
    public const long MaxAssetBytes = 512L * 1024 * 1024; // 512 MiB safety ceiling
    public const long MaxChecksumsBytes = 256 * 1024;     // 256 KiB safety ceiling

    static readonly string[] TrustedHosts =
    [
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "codeload.github.com"
    ];

    public static string ResolveRepository(string? overrideSlug = null)
    {
        string? candidate = string.IsNullOrWhiteSpace(overrideSlug)
            ? Environment.GetEnvironmentVariable("CHEATL_UPDATE_REPO")
            : overrideSlug;
        return IsValidRepositorySlug(candidate) ? candidate!.Trim() : DefaultRepository;
    }

    public static bool IsValidRepositorySlug(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return false;
        string s = slug.Trim();
        int slash = s.IndexOf('/');
        if (slash <= 0 || slash != s.LastIndexOf('/') || slash == s.Length - 1) return false;
        static bool ValidPart(ReadOnlySpan<char> part)
        {
            if (part.IsEmpty || part.Length > 100 || part.SequenceEqual(".") || part.SequenceEqual("..")) return false;
            foreach (char c in part)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                    return false;
            }
            return true;
        }
        return ValidPart(s.AsSpan(0, slash)) && ValidPart(s.AsSpan(slash + 1));
    }

    public static string LatestReleasePageUrl(string? repoSlug = null) =>
        $"https://github.com/{ResolveRepository(repoSlug)}/releases";

    public static string LatestReleaseApiUrl(string? repoSlug = null) =>
        $"https://api.github.com/repos/{ResolveRepository(repoSlug)}/releases/latest";

    public static string ReleasesListApiUrl(string? repoSlug = null) =>
        $"https://api.github.com/repos/{ResolveRepository(repoSlug)}/releases?per_page=30";

    static readonly string[] AdaptiveTagPrefixes =
    [
        "ttc-",
        "cheatl-",
        "cheat-l-",
        "adaptive-"
    ];

    public static bool TryParseAdaptiveTagVersion(string? tag, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(tag)) return false;
        string s = tag.Trim();
        foreach (string prefix in AdaptiveTagPrefixes)
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[prefix.Length..];
                break;
            }
        }
        return SemanticVersion.TryParse(s, out version);
    }

    public static bool IsAdaptiveTrainerAsset(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        string lower = fileName.Trim().ToLowerInvariant();
        if (!(lower.EndsWith(".exe", StringComparison.Ordinal) || lower.EndsWith(".zip", StringComparison.Ordinal)))
            return false;
        bool hasPrefix = lower.StartsWith("cheatl-", StringComparison.Ordinal)
            || lower.StartsWith("ttc-", StringComparison.Ordinal);
        bool hasPackageKind = lower.Contains("setup", StringComparison.Ordinal)
            || lower.Contains("installer", StringComparison.Ordinal)
            || lower.Contains("portable", StringComparison.Ordinal)
            || lower.Contains("win-x64", StringComparison.Ordinal);
        return hasPrefix && hasPackageKind;
    }

    public static bool IsAdaptiveTrainerRelease(string? tag, IReadOnlyList<ReleaseAssetInfo> assets)
    {
        foreach (var asset in assets)
        {
            if (IsAdaptiveTrainerAsset(asset.Name))
                return true;
        }
        if (assets.Count == 0 && !string.IsNullOrWhiteSpace(tag))
        {
            string trimmed = tag.Trim();
            foreach (string prefix in AdaptiveTagPrefixes)
            {
                if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    public static bool IsTrustedReleaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        string host = uri.Host;
        foreach (string allowed in TrustedHosts)
        {
            if (host.Equals(allowed, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static ReleaseAssetInfo? SelectPreferredAsset(IReadOnlyList<ReleaseAssetInfo> assets, bool adaptiveOnly = false)
    {
        if (assets.Count == 0) return null;
        ReleaseAssetInfo? best = null;
        int bestScore = int.MinValue;
        foreach (var asset in assets)
        {
            if (string.IsNullOrWhiteSpace(asset.Name) || !IsTrustedReleaseUrl(asset.DownloadUrl))
                continue;
            if (adaptiveOnly && !IsAdaptiveTrainerAsset(asset.Name))
                continue;
            string lower = asset.Name.ToLowerInvariant();
            if (lower.EndsWith(".txt", StringComparison.Ordinal)
                || lower.EndsWith(".sha256", StringComparison.Ordinal)
                || lower.EndsWith(".sig", StringComparison.Ordinal)
                || lower.EndsWith(".json", StringComparison.Ordinal))
                continue;

            int score = 0;
            bool isExe = lower.EndsWith(".exe", StringComparison.Ordinal);
            bool isZip = lower.EndsWith(".zip", StringComparison.Ordinal);
            if (!isExe && !isZip) continue;

            if (isExe) score += 100;
            else if (isZip) score += 60;

            if (lower.Contains("win-x64", StringComparison.Ordinal) || lower.Contains("x64", StringComparison.Ordinal))
                score += 40;
            if (lower.Contains("setup", StringComparison.Ordinal) || lower.Contains("installer", StringComparison.Ordinal))
                score += 30;
            if (lower.Contains("portable", StringComparison.Ordinal))
                score += 15;
            if (lower.Contains("cheatl", StringComparison.Ordinal) || lower.Contains("ttc", StringComparison.Ordinal))
                score += 10;

            if (score > bestScore)
            {
                bestScore = score;
                best = asset;
            }
        }
        return best;
    }

    public static ReleaseAssetInfo? FindSha256SumsAsset(IReadOnlyList<ReleaseAssetInfo> assets)
    {
        foreach (var asset in assets)
        {
            if (string.IsNullOrWhiteSpace(asset.Name) || !IsTrustedReleaseUrl(asset.DownloadUrl))
                continue;
            string lower = asset.Name.ToLowerInvariant();
            if (lower is "sha256sums.txt" or "sha256sums" or "checksums.txt")
                return asset;
        }
        return null;
    }

    public static Dictionary<string, string> ParseSha256Sums(string content)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(content)) return map;
        foreach (string rawLine in content.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length < 66 || line.StartsWith('#')) continue;
            int split = line.IndexOfAny([' ', '\t']);
            if (split != 64) continue;
            string hex = line[..64];
            bool validHex = true;
            foreach (char c in hex)
            {
                if (!Uri.IsHexDigit(c)) { validHex = false; break; }
            }
            if (!validHex) continue;
            string filePart = line[64..].Trim().TrimStart('*');
            if (filePart.StartsWith("./", StringComparison.Ordinal) || filePart.StartsWith(".\\", StringComparison.Ordinal))
                filePart = filePart[2..];
            string fileName = Path.GetFileName(filePart);
            if (!string.IsNullOrWhiteSpace(fileName))
                map[fileName] = hex.ToLowerInvariant();
        }
        return map;
    }

    static GitHubReleaseInfo? ParseReleaseElement(JsonElement root, string? repoSlug, bool requireAdaptiveFilter)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
            return null;

        string tag = root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
            ? tagProp.GetString()?.Trim() ?? ""
            : "";
        if (!TryParseAdaptiveTagVersion(tag, out var parsedVersion))
            return null;

        string title = root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? nameProp.GetString()?.Trim() ?? ""
            : "";
        if (string.IsNullOrEmpty(title)) title = tag;

        string htmlUrl = root.TryGetProperty("html_url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String
            ? urlProp.GetString()?.Trim() ?? ""
            : "";
        if (!IsTrustedReleaseUrl(htmlUrl))
            htmlUrl = LatestReleasePageUrl(repoSlug);

        string body = root.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String
            ? bodyProp.GetString()?.Trim() ?? ""
            : "";

        DateTimeOffset? publishedAt = null;
        if (root.TryGetProperty("published_at", out var pubProp) && pubProp.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(pubProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            publishedAt = dto;
        }

        bool isPre = root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True;

        var assets = new List<ReleaseAssetInfo>();
        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string assetName = item.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String
                    ? an.GetString()?.Trim() ?? "" : "";
                string downloadUrl = item.TryGetProperty("browser_download_url", out var au) && au.ValueKind == JsonValueKind.String
                    ? au.GetString()?.Trim() ?? "" : "";
                long size = item.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetInt64(out long s)
                    ? s : 0;
                string contentType = item.TryGetProperty("content_type", out var ct) && ct.ValueKind == JsonValueKind.String
                    ? ct.GetString()?.Trim() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(assetName) && IsTrustedReleaseUrl(downloadUrl))
                    assets.Add(new ReleaseAssetInfo(assetName, downloadUrl, size, contentType));
            }
        }

        if (requireAdaptiveFilter && !IsAdaptiveTrainerRelease(tag, assets))
            return null;

        var preferred = SelectPreferredAsset(assets, adaptiveOnly: requireAdaptiveFilter);
        var sums = FindSha256SumsAsset(assets);
        return new GitHubReleaseInfo(tag, parsedVersion, title, htmlUrl, body, publishedAt, isPre, preferred, sums);
    }

    public static GitHubReleaseInfo? ParseReleaseJson(string json, string? repoSlug = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                return ParseReleaseElement(doc.RootElement, repoSlug, requireAdaptiveFilter: false);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                return ParseLatestAdaptiveReleaseFromArray(doc.RootElement, repoSlug);
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static GitHubReleaseInfo? ParseLatestAdaptiveReleaseFromArray(JsonElement array, string? repoSlug)
    {
        GitHubReleaseInfo? best = null;
        foreach (var element in array.EnumerateArray())
        {
            var candidate = ParseReleaseElement(element, repoSlug, requireAdaptiveFilter: true);
            if (candidate == null || candidate.IsPreRelease) continue;
            if (best == null)
            {
                best = candidate;
                continue;
            }
            int cmp = candidate.Version.CompareTo(best.Version);
            if (cmp > 0 || (cmp == 0 && (candidate.PublishedAt ?? DateTimeOffset.MinValue) > (best.PublishedAt ?? DateTimeOffset.MinValue)))
                best = candidate;
        }
        return best;
    }

    public static (bool ValidJson, GitHubReleaseInfo? Release) ParseAdaptiveReleasePayload(string json, string? repoSlug = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return (false, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                return (true, ParseLatestAdaptiveReleaseFromArray(doc.RootElement, repoSlug));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                return (true, ParseReleaseElement(doc.RootElement, repoSlug, requireAdaptiveFilter: true));
            return (false, null);
        }
        catch (JsonException)
        {
            return (false, null);
        }
    }

    public static string SanitizeFileName(string name)
    {
        string leaf = Path.GetFileName(name ?? "").Trim();
        char[] invalid = Path.GetInvalidFileNameChars();
        char[] cleaned = new char[leaf.Length];
        int len = 0;
        foreach (char c in leaf)
        {
            if (c == '/' || c == '\\' || Array.IndexOf(invalid, c) >= 0) continue;
            cleaned[len++] = c;
        }
        string result = new string(cleaned, 0, len).Trim('.');
        return string.IsNullOrWhiteSpace(result) ? "CheatL-update.bin" : result;
    }

    static HttpClient CreateHttpClient(string currentVersion, HttpMessageHandler? customHandler, bool allowAutoRedirect)
    {
        HttpMessageHandler handler = customHandler ?? new SocketsHttpHandler
        {
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = DefaultCheckTimeout,
            AllowAutoRedirect = allowAutoRedirect,
            MaxAutomaticRedirections = 5
        };
        var client = new HttpClient(handler, disposeHandler: customHandler == null)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CheatL-TTC", string.IsNullOrWhiteSpace(currentVersion) ? "0.1.0" : currentVersion.Split(' ')[0]));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    static async Task<HttpResponseMessage> SendWithTrustedRedirectsAsync(
        HttpClient client,
        string initialUrl,
        HttpCompletionOption completion,
        CancellationToken ct)
    {
        string currentUrl = initialUrl;
        for (int hops = 0; hops < 6; hops++)
        {
            if (!IsTrustedReleaseUrl(currentUrl))
                throw new InvalidOperationException($"Untrusted release URL blocked: {currentUrl}");

            using var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
            var resp = await client.SendAsync(req, completion, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
            {
                Uri next = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(new Uri(currentUrl), resp.Headers.Location);
                resp.Dispose();
                currentUrl = next.AbsoluteUri;
                continue;
            }
            return resp;
        }
        throw new InvalidOperationException("Too many redirects while fetching release.");
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        string currentVersion,
        string? repoSlug = null,
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        string repo = ResolveRepository(repoSlug);
        string fallbackUrl = LatestReleasePageUrl(repo);
        string apiUrl = ReleasesListApiUrl(repo);
        if (!SemanticVersion.TryParse(currentVersion, out var localVer))
            localVer = new SemanticVersion(0, 1, 0);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? DefaultCheckTimeout);

        try
        {
            using var client = CreateHttpClient(localVer.ToString(), handler, allowAutoRedirect: false);
            using var resp = await SendWithTrustedRedirectsAsync(client, apiUrl, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.NotFound)
                return new UpdateCheckResult(UpdateCheckStatus.NotPublished, localVer.ToString(), null, fallbackUrl, "HTTP 404");
            if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                return new UpdateCheckResult(UpdateCheckStatus.RateLimited, localVer.ToString(), null, fallbackUrl, $"HTTP {(int)resp.StatusCode}");
            if (!resp.IsSuccessStatusCode)
                return new UpdateCheckResult(UpdateCheckStatus.NetworkError, localVer.ToString(), null, fallbackUrl, $"HTTP {(int)resp.StatusCode}");

            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var (validJson, release) = ParseAdaptiveReleasePayload(body, repo);
            if (!validJson)
                return new UpdateCheckResult(UpdateCheckStatus.InvalidResponse, localVer.ToString(), null, fallbackUrl, "Invalid GitHub release payload");
            if (release == null)
                return new UpdateCheckResult(UpdateCheckStatus.NotPublished, localVer.ToString(), null, fallbackUrl, "No adaptive TTC release published yet");

            bool newer = release.Version.IsNewerThan(localVer);
            return new UpdateCheckResult(
                newer ? UpdateCheckStatus.UpdateAvailable : UpdateCheckStatus.UpToDate,
                localVer.ToString(),
                release,
                release.HtmlUrl,
                null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(UpdateCheckStatus.NetworkError, localVer.ToString(), null, fallbackUrl, ex.Message);
        }
    }

    public static async Task<UpdateDownloadResult> DownloadReleaseAsync(
        GitHubReleaseInfo release,
        string destinationDirectory,
        IProgress<UpdateDownloadProgress>? progress = null,
        TimeSpan? stallThreshold = null,
        TimeSpan? hardStallTimeout = null,
        HttpMessageHandler? handler = null,
        CancellationToken ct = default)
    {
        string fallbackUrl = IsTrustedReleaseUrl(release.HtmlUrl) ? release.HtmlUrl : LatestReleasePageUrl();
        if (release.PreferredAsset is not { } asset || !IsTrustedReleaseUrl(asset.DownloadUrl))
        {
            return new UpdateDownloadResult(false, null, false, null, false, false, fallbackUrl,
                "No downloadable Windows x64 package asset found in this release.");
        }

        if (asset.SizeBytes > MaxAssetBytes)
        {
            return new UpdateDownloadResult(false, null, false, null, false, false, fallbackUrl,
                $"Asset exceeds safety size limit ({asset.SizeBytes} bytes).");
        }

        string safeName = SanitizeFileName(asset.Name);
        string verFolder = SanitizeFileName(release.Version.ToString());
        string targetDir = Path.Combine(destinationDirectory, verFolder);
        Directory.CreateDirectory(targetDir);
        string finalPath = Path.Combine(targetDir, safeName);
        string partPath = finalPath + ".part";

        TimeSpan warnStall = stallThreshold ?? DefaultStallThreshold;
        TimeSpan abortStall = hardStallTimeout ?? DefaultHardStallTimeout;
        if (abortStall < warnStall) abortStall = warnStall + TimeSpan.FromSeconds(5);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long received = 0;
        long? totalBytes = asset.SizeBytes > 0 ? asset.SizeBytes : null;
        long startTicks = Stopwatch.GetTimestamp();
        long lastProgressTicks = startTicks;
        bool stalledFlag = false;
        bool hardStalled = false;

        void Emit(string stage, bool isStalled, TimeSpan stallDur)
        {
            long bytes = Volatile.Read(ref received);
            double elapsedSec = Math.Max(0.05, Stopwatch.GetElapsedTime(startTicks).TotalSeconds);
            double bps = bytes / elapsedSec;
            double? pct = totalBytes is > 0 ? Math.Clamp(bytes * 100.0 / totalBytes.Value, 0.0, 100.0) : null;
            progress?.Report(new UpdateDownloadProgress(bytes, totalBytes, pct, bps, isStalled, stallDur, stage));
        }

        Emit("connecting", false, TimeSpan.Zero);

        using var watchdogStop = new CancellationTokenSource();
        Task watchdog = Task.Run(async () =>
        {
            try
            {
                while (!watchdogStop.Token.IsCancellationRequested && !linkedCts.Token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), watchdogStop.Token).ConfigureAwait(false);
                    long lastTicks = Volatile.Read(ref lastProgressTicks);
                    TimeSpan since = Stopwatch.GetElapsedTime(lastTicks);
                    if (since >= abortStall)
                    {
                        hardStalled = true;
                        stalledFlag = true;
                        Emit("stalled", true, since);
                        linkedCts.Cancel();
                        return;
                    }
                    if (since >= warnStall)
                    {
                        stalledFlag = true;
                        Emit("stalled", true, since);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        try
        {
            using var client = CreateHttpClient(release.Version.ToString(), handler, allowAutoRedirect: false);
            using var resp = await SendWithTrustedRedirectsAsync(client, asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateDownloadResult(false, null, false, null, stalledFlag, false, fallbackUrl,
                    $"HTTP {(int)resp.StatusCode} while downloading {safeName}");
            }

            if (resp.Content.Headers.ContentLength is > 0 and <= MaxAssetBytes)
                totalBytes = resp.Content.Headers.ContentLength.Value;

            Volatile.Write(ref lastProgressTicks, Stopwatch.GetTimestamp());
            Emit("downloading", false, TimeSpan.Zero);

            using (var remoteStream = await resp.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false))
            using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] buffer = new byte[65536];
                long lastEmitTicks = Stopwatch.GetTimestamp();
                while (true)
                {
                    int read = await remoteStream.ReadAsync(buffer.AsMemory(), linkedCts.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    long nextTotal = Interlocked.Add(ref received, read);
                    if (nextTotal > MaxAssetBytes)
                        throw new InvalidOperationException("Downloaded asset exceeded maximum allowed size.");
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), linkedCts.Token).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);

                    long now = Stopwatch.GetTimestamp();
                    Volatile.Write(ref lastProgressTicks, now);
                    if (stalledFlag || Stopwatch.GetElapsedTime(lastEmitTicks).TotalMilliseconds >= 120)
                    {
                        stalledFlag = false;
                        lastEmitTicks = now;
                        Emit("downloading", false, TimeSpan.Zero);
                    }
                }
                await fileStream.FlushAsync(linkedCts.Token).ConfigureAwait(false);

                await watchdogStop.CancelAsync().ConfigureAwait(false);
                await watchdog.ConfigureAwait(false);

                Emit("verifying", false, TimeSpan.Zero);
                string actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                bool verifiedSha = false;

                if (release.Sha256SumsAsset is { } sumsAsset && IsTrustedReleaseUrl(sumsAsset.DownloadUrl))
                {
                    using var sumTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    sumTimeout.CancelAfter(DefaultCheckTimeout);
                    using var sumResp = await SendWithTrustedRedirectsAsync(client, sumsAsset.DownloadUrl, HttpCompletionOption.ResponseContentRead, sumTimeout.Token).ConfigureAwait(false);
                    if (sumResp.IsSuccessStatusCode)
                    {
                        byte[] rawSums = await sumResp.Content.ReadAsByteArrayAsync(sumTimeout.Token).ConfigureAwait(false);
                        if (rawSums.Length <= MaxChecksumsBytes)
                        {
                            var expectedMap = ParseSha256Sums(System.Text.Encoding.UTF8.GetString(rawSums));
                            if (expectedMap.TryGetValue(asset.Name, out string? expectedHex)
                                || expectedMap.TryGetValue(safeName, out expectedHex))
                            {
                                if (!string.Equals(actualSha, expectedHex, StringComparison.OrdinalIgnoreCase))
                                {
                                    fileStream.Close();
                                    TryDelete(partPath);
                                    return new UpdateDownloadResult(false, null, false, actualSha, false, false, fallbackUrl,
                                        $"SHA-256 mismatch: expected {expectedHex[..12]}..., got {actualSha[..12]}...");
                                }
                                verifiedSha = true;
                            }
                        }
                    }
                }

                fileStream.Close();
                File.Move(partPath, finalPath, overwrite: true);
                Emit("completed", false, TimeSpan.Zero);
                return new UpdateDownloadResult(true, finalPath, verifiedSha, actualSha, false, false, fallbackUrl, null);
            }
        }
        catch (OperationCanceledException) when (hardStalled)
        {
            TryDelete(partPath);
            return new UpdateDownloadResult(false, null, false, null, true, false, fallbackUrl,
                "Download stalled with no progress.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(partPath);
            return new UpdateDownloadResult(false, null, false, null, stalledFlag, true, fallbackUrl, null);
        }
        catch (Exception ex)
        {
            TryDelete(partPath);
            return new UpdateDownloadResult(false, null, false, null, stalledFlag, false, fallbackUrl, ex.Message);
        }
        finally
        {
            try { await watchdogStop.CancelAsync().ConfigureAwait(false); } catch { }
            try { await watchdog.ConfigureAwait(false); } catch { }
        }
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
