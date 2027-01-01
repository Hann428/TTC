using System.Net.Http.Json;
using System.Text.Json;

namespace CheatL.Assistant;

public enum LocalModelStatus { Offline, ModelMissing, ColdInstalled, ResidentReady }

public enum LocalAiTier { Light3B, Enhanced7B, ZeroModelT0 }

public sealed record LocalAiModelProfile(
    LocalAiTier Tier,
    string ModelTag,
    string ShortName,
    string MenuLabel,
    string VramHint,
    string FileSizeHint,
    string CapabilityNote);

public enum LocalModelDevice { Unknown, Cpu, Gpu }

public readonly record struct LocalModelPlacement(LocalModelDevice Device, DateTimeOffset? ExpiresAt);

public sealed record LocalAiInventory(
    bool Online,
    IReadOnlySet<string> InstalledTags,
    IReadOnlySet<string> ResidentTags,
    Uri? ActiveEndpoint = null)
{
    // Snapshot of the existing inventory response. A hardware recommendation is not a placement.
    public IReadOnlyDictionary<string, LocalModelPlacement> Placements { get; init; }
        = new Dictionary<string, LocalModelPlacement>(StringComparer.Ordinal);

    public bool IsInstalled(string modelTag) => InstalledTags.Contains(modelTag);
    public bool IsResident(string modelTag) => ResidentTags.Contains(modelTag);
}

public static class LocalAiModels
{
    public static readonly LocalAiModelProfile Light3B = new(
        LocalAiTier.Light3B,
        LocalTrainerTranslator.Model,
        "3B",
        "3B 轻量版（实测 2.01 GiB 显存 / 纯 CPU 2.02 GiB 内存）",
        "实测约 2.01 GiB 显存/内存",
        "1.90 GB",
        "运行期对齐实测：引导发现 58.6%、整页行准 74.1%、R04 0 不安全、门控排序 MRR 0.9333 / Top5 100%");

    public static readonly LocalAiModelProfile Enhanced7B = new(
        LocalAiTier.Enhanced7B,
        LocalTrainerTranslator.EnhancedModel,
        "7B",
        "7B 增强版（实测 4.42 GiB 显存 · ≥8 GB 独显推荐）",
        "实测约 4.42 GiB 显存",
        "4.70 GB",
        "运行期对齐实测：引导发现 50.0%、整页通过 60.0%（行准 86.5%）、策略 F1 0.8123、R04 0 不安全");

    public static readonly IReadOnlyList<LocalAiModelProfile> All = [Enhanced7B, Light3B];

    public static LocalAiModelProfile ForTier(LocalAiTier tier) => tier switch
    {
        LocalAiTier.Enhanced7B => Enhanced7B,
        _ => Light3B
    };

    public static LocalAiModelProfile? FindByTag(string? modelTag)
    {
        if (string.IsNullOrWhiteSpace(modelTag)) return null;
        var direct = All.FirstOrDefault(p => string.Equals(p.ModelTag, modelTag, StringComparison.Ordinal));
        if (direct != null) return direct;
        return LocalOllamaRuntime.InferTierFromTag(modelTag) is { } inferred ? ForTier(inferred) : null;
    }
}

/// <summary>Probes, switches, warms, and unloads the loopback 11435 Ollama endpoint for Cheat L local 3B/7B models.</summary>
public sealed class LocalModelEndpoint : IDisposable
{
    public const int DefaultPort = 11435;
    static readonly Uri DefaultEndpoint = new($"http://127.0.0.1:{DefaultPort}/");
    static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1.5);
    static readonly TimeSpan WarmupTimeout = TimeSpan.FromSeconds(35);
    const int ResponseLimit = 256 * 1024;

    readonly HttpClient client;
    readonly TimeProvider clock;
    readonly bool autoDiscoverLoopbackPort;
    readonly Uri? pinnedEndpoint;
    readonly CancellationTokenSource shutdown = new();
    readonly CancellationToken stopping;
    int disposed;

    public LocalModelEndpoint(Uri? endpoint = null, HttpMessageHandler? handler = null, TimeProvider? clock = null)
    {
        autoDiscoverLoopbackPort = endpoint == null && handler == null;
        if (endpoint != null) ValidateLoopback(endpoint);
        pinnedEndpoint = endpoint;
        Uri baseAddr = endpoint ?? LocalOllamaRuntime.ActiveEndpoint;
        this.clock = clock ?? TimeProvider.System;
        stopping = shutdown.Token;
        client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectCallback = AssistantClient.ConnectLoopbackAsync
        })
        {
            BaseAddress = baseAddr,
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    Uri CurrentBaseUri() => pinnedEndpoint ?? LocalOllamaRuntime.ActiveEndpoint;

    internal static void ValidateLoopback(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https")
            || endpoint.Host.ToLowerInvariant() is not ("127.0.0.1" or "localhost" or "[::1]" or "::1")
            || endpoint.UserInfo.Length > 0 || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0
            || endpoint.AbsolutePath != "/")
            throw new ArgumentException("Local model endpoint requires a loopback origin.", nameof(endpoint));
    }

    public Task<LocalModelStatus> ProbeStatusAsync(CancellationToken cancellationToken = default) =>
        ProbeStatusAsync(null, cancellationToken);

    public async Task<LocalModelStatus> ProbeStatusAsync(string? modelTag, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref disposed) != 0) return LocalModelStatus.Offline;
        string target = string.IsNullOrWhiteSpace(modelTag) ? LocalTrainerTranslator.ActiveModel : modelTag;
        var inv = await ProbeInventoryAsync(cancellationToken).ConfigureAwait(false);
        if (!inv.Online) return LocalModelStatus.Offline;
        if (inv.IsResident(target)) return LocalModelStatus.ResidentReady;
        if (inv.IsInstalled(target)) return LocalModelStatus.ColdInstalled;
        if (autoDiscoverLoopbackPort && inv.ActiveEndpoint?.Port == LocalOllamaRuntime.StandardPortEndpoint.Port
            && LocalModelImporter.HasConfiguredModelsDirectory())
            return LocalModelStatus.ColdInstalled;
        return LocalModelStatus.ModelMissing;
    }

    public async Task<LocalAiInventory> ProbeInventoryAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref disposed) != 0) return new(false, new HashSet<string>(), new HashSet<string>());
        Uri primary = CurrentBaseUri();
        var first = await TryProbeOriginAsync(primary, cancellationToken).ConfigureAwait(false);
        if (first.Online && (!autoDiscoverLoopbackPort || first.InstalledTags.Count > 0))
            return first;

        if (autoDiscoverLoopbackPort)
        {
            Uri alternate = primary.Port == DefaultPort
                ? LocalOllamaRuntime.StandardPortEndpoint
                : LocalOllamaRuntime.ManagedPortEndpoint;
            var second = await TryProbeOriginAsync(alternate, cancellationToken).ConfigureAwait(false);
            if (second.Online && (!first.Online || second.InstalledTags.Count > first.InstalledTags.Count))
            {
                LocalOllamaRuntime.ActiveEndpoint = alternate;
                return second;
            }
        }
        return first.Online ? first : new(false, new HashSet<string>(), new HashSet<string>());
    }

    async Task<LocalAiInventory> TryProbeOriginAsync(Uri origin, CancellationToken cancellationToken)
    {
        try
        {
            using var ps = await GetJsonAsync(new Uri(origin, "/api/ps"), ProbeTimeout, cancellationToken).ConfigureAwait(false);
            using var tags = await GetJsonAsync(new Uri(origin, "/api/tags"), ProbeTimeout, cancellationToken).ConfigureAwait(false);
            var placements = new Dictionary<string, LocalModelPlacement>(StringComparer.Ordinal);
            var resident = ExtractModelNames(ps.RootElement, placements);
            var installed = ExtractModelNames(tags.RootElement);
            return new(true, installed, resident, origin) { Placements = placements };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            or OperationCanceledException or ObjectDisposedException)
        {
            return new(false, new HashSet<string>(), new HashSet<string>());
        }
    }

    public Task<LocalModelStatus> WarmupAsync(CancellationToken cancellationToken = default) =>
        WarmupAsync(null, cancellationToken);

    public async Task<LocalModelStatus> WarmupAsync(string? modelTag, CancellationToken cancellationToken = default)
    {
        string target = string.IsNullOrWhiteSpace(modelTag) ? LocalTrainerTranslator.ActiveModel : modelTag;
        var current = await ProbeStatusAsync(target, cancellationToken).ConfigureAwait(false);
        if (current != LocalModelStatus.ColdInstalled) return current;
        try
        {
            using var chat = new HttpRequestMessage(HttpMethod.Post, new Uri(CurrentBaseUri(), "/api/chat"))
            {
                Content = JsonContent.Create(new
                {
                    model = target,
                    stream = false,
                    keep_alive = "15m",
                    messages = new[] { new { role = "user", content = "ok" } },
                    options = LocalOllamaRuntime.BuildChatOptions(numPredict: 1)
                })
            };
            using var _ = await ReadJsonAsync(chat, WarmupTimeout, cancellationToken).ConfigureAwait(false);
            return await ProbeStatusAsync(target, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            or OperationCanceledException or ObjectDisposedException)
        {
            return LocalModelStatus.Offline;
        }
    }

    /// <summary>Unloads any other resident Cheat L tier first to avoid double VRAM occupation, then warms the requested model.</summary>
    public async Task<LocalModelStatus> SwitchModelAsync(string targetModelTag, CancellationToken cancellationToken = default)
    {
        var inv = await ProbeInventoryAsync(cancellationToken).ConfigureAwait(false);
        if (!inv.Online) return LocalModelStatus.Offline;
        if (!inv.IsInstalled(targetModelTag)) return LocalModelStatus.ModelMissing;
        foreach (string resident in inv.ResidentTags)
        {
            if (!string.Equals(resident, targetModelTag, StringComparison.Ordinal))
                await UnloadAsync(resident, cancellationToken).ConfigureAwait(false);
        }
        return await WarmupAsync(targetModelTag, cancellationToken).ConfigureAwait(false);
    }

    public Task<LocalModelStatus> UnloadAsync(CancellationToken cancellationToken = default) =>
        UnloadAsync(null, cancellationToken);

    public async Task<LocalModelStatus> UnloadAsync(string? modelTag, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref disposed) != 0) return LocalModelStatus.Offline;
        string target = string.IsNullOrWhiteSpace(modelTag) ? LocalTrainerTranslator.ActiveModel : modelTag;
        try
        {
            using var chat = new HttpRequestMessage(HttpMethod.Post, new Uri(CurrentBaseUri(), "/api/chat"))
            {
                Content = JsonContent.Create(new
                {
                    model = target,
                    stream = false,
                    keep_alive = 0,
                    messages = Array.Empty<object>()
                })
            };
            using var _ = await ReadJsonAsync(chat, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            return await ProbeStatusAsync(target, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            or OperationCanceledException or ObjectDisposedException)
        {
            return await ProbeStatusAsync(target, cancellationToken).ConfigureAwait(false);
        }
    }

    async Task<JsonDocument> GetJsonAsync(Uri uri, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        return await ReadJsonAsync(request, timeout, cancellationToken).ConfigureAwait(false);
    }

    async Task<JsonDocument> ReadJsonAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, cancellationToken);
        linked.CancelAfter(timeout);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > ResponseLimit)
            throw new HttpRequestException("Local endpoint unavailable.");

        using var body = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
        using var bounded = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            int count = await body.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
            if (count == 0) break;
            if (bounded.Length + count > ResponseLimit)
                throw new JsonException("Local endpoint response exceeds size limit.");
            bounded.Write(buffer, 0, count);
        }
        linked.Token.ThrowIfCancellationRequested();
        bounded.Position = 0;
        return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 16 }, linked.Token).ConfigureAwait(false);
    }

    HashSet<string> ExtractModelNames(JsonElement root, Dictionary<string, LocalModelPlacement>? placements = null)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            return names;
        foreach (var entry in models.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            string? name = entry.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()
                : entry.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            if (string.IsNullOrEmpty(name)) continue;
            DateTimeOffset? end = null;
            if (placements != null && entry.TryGetProperty("expires_at", out var expiry))
            {
                if (expiry.ValueKind != JsonValueKind.String || !expiry.TryGetDateTimeOffset(out var expiresAt)
                    || (expiresAt.UtcDateTime.Year > 1 && expiresAt - clock.GetUtcNow() <= TimeSpan.FromSeconds(8)))
                    continue;
                if (expiresAt.UtcDateTime.Year > 1) end = expiresAt;
            }
            if (placements != null)
            {
                var device = LocalModelDevice.Unknown;
                if (entry.TryGetProperty("size_vram", out var size) && size.ValueKind == JsonValueKind.Number &&
                    size.TryGetInt64(out long bytes) && bytes >= 0)
                    device = bytes == 0 ? LocalModelDevice.Cpu : LocalModelDevice.Gpu;
                placements[name] = new(device, end);
            }
            names.Add(name);
        }
        return names;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        shutdown.Cancel();
        client.Dispose();
        shutdown.Dispose();
    }
}
