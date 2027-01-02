// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CheatL.Core.RemoteControl;

public sealed record RemoteFieldState(
    string FieldId,
    string Title,
    string Group,
    string CurrentValue,
    bool CanApply,
    bool CanLock,
    bool IsLocked,
    string LockTarget);

public sealed record RemoteTrainerState(
    string GameName,
    string EngineName,
    bool Connected,
    string StatusText,
    IReadOnlyList<RemoteFieldState> Fields);

public sealed record RemoteActionReply(bool Ok, string Message);

public interface IRemoteTrainerBridge
{
    Task<RemoteTrainerState> GetStateAsync(CancellationToken ct);
    Task<RemoteActionReply> ApplyValueAsync(string fieldId, string targetValue, CancellationToken ct);
    Task<RemoteActionReply> SetLockAsync(string fieldId, bool enable, string? targetValue, CancellationToken ct);
}

/// <summary>
/// Pure .NET TcpListener local-LAN phone/tablet browser remote control server (zero injection, zero DX hook,
/// zero HttpListener/urlacl admin privilege requirement).
/// Security invariants:
/// 1) Default OFF; explicit Start/Stop; revokes all sessions on Stop/Dispose.
/// 2) Strict RFC 1918 + loopback + IPv6 ULA client source filter (unmapping IPv4-mapped IPv6).
/// 3) Short-lived (2 min), single-use cryptographic pairing code with 5-attempt lockout -> 256-bit session token.
/// 4) Cross-site POST rejection (Sec-Fetch-Site / Origin check) + explicit X-TTC-Session header requirement.
/// </summary>
public sealed class LanRemoteControlServer : IDisposable
{
    public const int MaxPairAttempts = 5;
    public static readonly TimeSpan PairingCodeTtl = TimeSpan.FromMinutes(2);
    const int MaxRequestBytes = 32 * 1024;
    const int MaxActiveSessions = 8;

    static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    readonly IRemoteTrainerBridge bridge;
    readonly IPAddress bindAddress;
    readonly object authGate = new();
    readonly ConcurrentDictionary<string, DateTimeOffset> sessions = new(StringComparer.Ordinal);

    TcpListener? listener;
    CancellationTokenSource? cts;
    Task? acceptLoop;
    string currentPairCode = "";
    DateTimeOffset pairExpiresUtc = DateTimeOffset.MinValue;
    int failedPairAttempts;
    bool disposed;

    public LanRemoteControlServer(IRemoteTrainerBridge bridge, IPAddress? bindAddress = null)
    {
        this.bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        this.bindAddress = bindAddress ?? IPAddress.Any;
    }

    public bool IsRunning => listener != null && cts != null && !cts.IsCancellationRequested;
    public int Port { get; private set; }
    public int ConnectedClientCount => sessions.Count;
    public event Action? StateChanged;

    public (string Code, DateTimeOffset ExpiresUtc) GetPairingCodeInfo()
    {
        lock (authGate)
        {
            if (string.IsNullOrEmpty(currentPairCode) || DateTimeOffset.UtcNow >= pairExpiresUtc)
                RotatePairingCodeLocked();
            return (currentPairCode, pairExpiresUtc);
        }
    }

    public (string Code, DateTimeOffset ExpiresUtc) RotatePairingCode()
    {
        lock (authGate)
        {
            RotatePairingCodeLocked();
            var info = (currentPairCode, pairExpiresUtc);
            StateChanged?.Invoke();
            return info;
        }
    }

    public void DisconnectAllClients()
    {
        sessions.Clear();
        StateChanged?.Invoke();
    }

    public void Start(int preferredPort = 0)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (IsRunning) return;

        var tcp = new TcpListener(bindAddress, preferredPort);
        tcp.Start(16);
        Port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        listener = tcp;
        cts = new CancellationTokenSource();
        lock (authGate) RotatePairingCodeLocked();
        acceptLoop = Task.Run(() => AcceptLoopAsync(tcp, cts.Token));
        StateChanged?.Invoke();
    }

    public void Stop()
    {
        var oldCts = cts;
        var oldListener = listener;
        cts = null;
        listener = null;
        Port = 0;
        sessions.Clear();
        lock (authGate)
        {
            currentPairCode = "";
            pairExpiresUtc = DateTimeOffset.MinValue;
            failedPairAttempts = 0;
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldListener?.Stop(); } catch { }
        try { oldCts?.Dispose(); } catch { }
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
    }

    void RotatePairingCodeLocked()
    {
        const string alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        Span<byte> rnd = stackalloc byte[8];
        RandomNumberGenerator.Fill(rnd);
        Span<char> chars = stackalloc char[8];
        for (int i = 0; i < 8; i++) chars[i] = alphabet[rnd[i] % alphabet.Length];
        currentPairCode = new string(chars);
        pairExpiresUtc = DateTimeOffset.UtcNow.Add(PairingCodeTtl);
        failedPairAttempts = 0;
    }

    public static bool IsAllowedLanClient(IPAddress? remote)
    {
        if (remote == null) return false;
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (IPAddress.IsLoopback(remote)) return true;

        byte[] bytes = remote.GetAddressBytes();
        if (remote.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
        {
            // RFC 1918: 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16
            if (bytes[0] == 10) return true;
            if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            return false;
        }
        if (remote.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
        {
            // IPv6 Unique Local Address fc00::/7 or Link-Local fe80::/10
            if ((bytes[0] & 0xFE) == 0xFC) return true;
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return true;
            return false;
        }
        return false;
    }

    public static IReadOnlyList<string> DetectLocalLanIpv4Addresses()
    {
        var preferred = new List<(int Rank, string Ip)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                string desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
                bool virtualNic = desc.Contains("virtual", StringComparison.Ordinal)
                    || desc.Contains("vmware", StringComparison.Ordinal)
                    || desc.Contains("hyper-v", StringComparison.Ordinal)
                    || desc.Contains("wsl", StringComparison.Ordinal)
                    || desc.Contains("docker", StringComparison.Ordinal)
                    || desc.Contains("tailscale", StringComparison.Ordinal)
                    || desc.Contains("wintun", StringComparison.Ordinal)
                    || desc.Contains("clash", StringComparison.Ordinal)
                    || desc.Contains("mihomo", StringComparison.Ordinal);

                var props = nic.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (!IsAllowedLanClient(uni.Address) || IPAddress.IsLoopback(uni.Address)) continue;
                    int rank = (virtualNic ? 20 : 0) + (hasGateway ? 0 : 10)
                        + (nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet ? 0 : 5);
                    preferred.Add((rank, uni.Address.ToString()));
                }
            }
        }
        catch { }
        return preferred.OrderBy(x => x.Rank).ThenBy(x => x.Ip, StringComparer.Ordinal).Select(x => x.Ip).Distinct().ToArray();
    }

    async Task AcceptLoopAsync(TcpListener tcp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await tcp.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }
            catch { continue; }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            if (!IsAllowedLanClient(remoteIp))
            {
                try
                {
                    await WriteResponseAsync(client.GetStream(), 403, "Forbidden", "text/plain; charset=utf-8",
                        "Forbidden: LAN/RFC1918 clients only."u8.ToArray(), ct).ConfigureAwait(false);
                }
                catch { }
                return;
            }

            try
            {
                using var stream = client.GetStream();
                var req = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
                if (req == null) return;
                await RouteRequestAsync(stream, req, ct).ConfigureAwait(false);
            }
            catch { }
        }
    }

    sealed record ParsedHttpRequest(string Method, string Path, string Query, Dictionary<string, string> Headers, string Body);

    static async Task<ParsedHttpRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int headerEnd = -1;
        while (ms.Length < MaxRequestBytes)
        {
            int read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (read <= 0) break;
            ms.Write(buf, 0, read);
            headerEnd = IndexOfHeaderEnd(ms.GetBuffer().AsSpan(0, (int)ms.Length));
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null;

        string headerText = Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEnd);
        string[] lines = headerText.Split("\r\n");
        if (lines.Length == 0) return null;
        string[] reqLine = lines[0].Split(' ', 3);
        if (reqLine.Length < 2) return null;

        string method = reqLine[0].Trim().ToUpperInvariant();
        string rawTarget = reqLine[1].Trim();
        int qIdx = rawTarget.IndexOf('?');
        string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        string query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : "";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? clStr) && int.TryParse(clStr, out int parsedCl))
            contentLength = Math.Clamp(parsedCl, 0, MaxRequestBytes);

        int bodyStart = headerEnd + 4;
        while ((int)ms.Length - bodyStart < contentLength && ms.Length < MaxRequestBytes)
        {
            int read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (read <= 0) break;
            ms.Write(buf, 0, read);
        }
        int availBody = Math.Max(0, Math.Min(contentLength, (int)ms.Length - bodyStart));
        string body = availBody > 0 ? Encoding.UTF8.GetString(ms.GetBuffer(), bodyStart, availBody) : "";
        return new ParsedHttpRequest(method, path, query, headers, body);
    }

    static int IndexOfHeaderEnd(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i + 3 < data.Length; i++)
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        return -1;
    }

    async Task RouteRequestAsync(NetworkStream stream, ParsedHttpRequest req, CancellationToken ct)
    {
        if (req.Method == "GET" && req.Path is "/" or "/pair")
        {
            await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8",
                Encoding.UTF8.GetBytes(MobileRemoteHtml), ct).ConfigureAwait(false);
            return;
        }

        // Cross-site request guard for all POST API calls
        if (req.Method == "POST")
        {
            if (req.Headers.TryGetValue("Sec-Fetch-Site", out string? sfs)
                && !string.IsNullOrEmpty(sfs)
                && !sfs.Equals("same-origin", StringComparison.OrdinalIgnoreCase)
                && !sfs.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(stream, 403, "Forbidden", new { ok = false, message = "Cross-site request blocked." }, ct).ConfigureAwait(false);
                return;
            }
            if (req.Headers.TryGetValue("Origin", out string? origin) && req.Headers.TryGetValue("Host", out string? host)
                && Uri.TryCreate(origin, UriKind.Absolute, out var origUri))
            {
                string origHost = origUri.IsDefaultPort ? origUri.Host : $"{origUri.Host}:{origUri.Port}";
                if (!origHost.Equals(host, StringComparison.OrdinalIgnoreCase))
                {
                    await WriteJsonAsync(stream, 403, "Forbidden", new { ok = false, message = "Origin mismatch blocked." }, ct).ConfigureAwait(false);
                    return;
                }
            }
        }

        if (req.Method == "POST" && req.Path == "/api/pair")
        {
            string code = "";
            try
            {
                using var doc = JsonDocument.Parse(req.Body);
                if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                    code = (c.GetString() ?? "").Trim().ToUpperInvariant();
            }
            catch { }

            var (ok, token, msg) = TryConsumePairingCode(code);
            if (!ok)
            {
                await WriteJsonAsync(stream, 401, "Unauthorized", new { ok = false, message = msg }, ct).ConfigureAwait(false);
                return;
            }
            await WriteJsonAsync(stream, 200, "OK", new { ok = true, token, message = "配对成功" }, ct).ConfigureAwait(false);
            return;
        }

        // All other /api/* routes require an active paired session token
        if (!TryValidateSession(req))
        {
            await WriteJsonAsync(stream, 401, "Unauthorized", new { ok = false, message = "未配对或会话已断开，请在电脑上重新扫码配对。" }, ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "GET" && req.Path == "/api/state")
        {
            var state = await bridge.GetStateAsync(ct).ConfigureAwait(false);
            await WriteJsonAsync(stream, 200, "OK", state, ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "POST" && req.Path == "/api/apply")
        {
            string fieldId = "", value = "";
            try
            {
                using var doc = JsonDocument.Parse(req.Body);
                fieldId = doc.RootElement.TryGetProperty("fieldId", out var f) ? (f.GetString() ?? "") : "";
                value = doc.RootElement.TryGetProperty("value", out var v) ? (v.GetString() ?? "") : "";
            }
            catch
            {
                await WriteJsonAsync(stream, 400, "Bad Request", new RemoteActionReply(false, "无效的 JSON 请求。"), ct).ConfigureAwait(false);
                return;
            }
            if (string.IsNullOrWhiteSpace(fieldId) || string.IsNullOrWhiteSpace(value))
            {
                await WriteJsonAsync(stream, 400, "Bad Request", new RemoteActionReply(false, "缺少字段标识或目标数值。"), ct).ConfigureAwait(false);
                return;
            }
            var reply = await bridge.ApplyValueAsync(fieldId, value.Trim(), ct).ConfigureAwait(false);
            await WriteJsonAsync(stream, reply.Ok ? 200 : 400, reply.Ok ? "OK" : "Bad Request", reply, ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "POST" && req.Path == "/api/lock")
        {
            string fieldId = "";
            string? value = null;
            bool enable = false;
            try
            {
                using var doc = JsonDocument.Parse(req.Body);
                fieldId = doc.RootElement.TryGetProperty("fieldId", out var f) ? (f.GetString() ?? "") : "";
                enable = doc.RootElement.TryGetProperty("enable", out var e) && e.ValueKind == JsonValueKind.True;
                if (doc.RootElement.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                    value = v.GetString();
            }
            catch
            {
                await WriteJsonAsync(stream, 400, "Bad Request", new RemoteActionReply(false, "无效的 JSON 请求。"), ct).ConfigureAwait(false);
                return;
            }
            if (string.IsNullOrWhiteSpace(fieldId))
            {
                await WriteJsonAsync(stream, 400, "Bad Request", new RemoteActionReply(false, "缺少字段标识。"), ct).ConfigureAwait(false);
                return;
            }
            var reply = await bridge.SetLockAsync(fieldId, enable, value, ct).ConfigureAwait(false);
            await WriteJsonAsync(stream, reply.Ok ? 200 : 400, reply.Ok ? "OK" : "Bad Request", reply, ct).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(stream, 404, "Not Found", new { ok = false, message = "Not Found" }, ct).ConfigureAwait(false);
    }

    (bool Ok, string Token, string Message) TryConsumePairingCode(string candidate)
    {
        lock (authGate)
        {
            if (string.IsNullOrEmpty(currentPairCode) || DateTimeOffset.UtcNow >= pairExpiresUtc)
                return (false, "", "配对码已过期，请在电脑端点击刷新配对码。");

            if (string.IsNullOrEmpty(candidate) || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(candidate), Encoding.ASCII.GetBytes(currentPairCode)))
            {
                failedPairAttempts++;
                if (failedPairAttempts >= MaxPairAttempts)
                {
                    currentPairCode = "";
                    pairExpiresUtc = DateTimeOffset.MinValue;
                    StateChanged?.Invoke();
                    return (false, "", "输错次数过多，当前配对码已作废，请在电脑端重新生成。");
                }
                return (false, "", $"配对码不正确（剩余 {MaxPairAttempts - failedPairAttempts} 次机会）。");
            }

            // Single-use pairing code: immediately burn it and issue a fresh 256-bit session token!
            currentPairCode = "";
            pairExpiresUtc = DateTimeOffset.MinValue;
            failedPairAttempts = 0;

            if (sessions.Count >= MaxActiveSessions)
            {
                var oldest = sessions.OrderBy(kv => kv.Value).FirstOrDefault().Key;
                if (oldest != null) sessions.TryRemove(oldest, out _);
            }
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            sessions[token] = DateTimeOffset.UtcNow;
            StateChanged?.Invoke();
            return (true, token, "OK");
        }
    }

    bool TryValidateSession(ParsedHttpRequest req)
    {
        if (!req.Headers.TryGetValue("X-TTC-Session", out string? token) || string.IsNullOrWhiteSpace(token))
            return false;
        if (!sessions.ContainsKey(token.Trim())) return false;
        sessions[token.Trim()] = DateTimeOffset.UtcNow;
        return true;
    }

    static Task WriteJsonAsync(NetworkStream stream, int code, string reason, object payload, CancellationToken ct) =>
        WriteResponseAsync(stream, code, reason, "application/json; charset=utf-8",
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts)), ct);

    static async Task WriteResponseAsync(NetworkStream stream, int statusCode, string reason, string contentType, byte[] body, CancellationToken ct)
    {
        string hdr = $"HTTP/1.1 {statusCode} {reason}\r\n" +
                     $"Content-Type: {contentType}\r\n" +
                     $"Content-Length: {body.Length}\r\n" +
                     "Cache-Control: no-store\r\n" +
                     "X-Content-Type-Options: nosniff\r\n" +
                     "Connection: close\r\n\r\n";
        byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);
        await stream.WriteAsync(hdrBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    const string MobileRemoteHtml = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1">
<title>TTC 手机遥控面板</title>
<style>
:root{--bg:#131716;--card:#1d2422;--line:#2d3834;--txt:#e8f0ec;--mut:#9ab0a7;--acc:#7c5cff;--acc2:#6344e6;--ok:#36b37e;--warn:#f0a830}
*{box-sizing:border-box;font-family:-apple-system,BlinkMacSystemFont,"Microsoft YaHei UI",sans-serif}
body{margin:0;background:var(--bg);color:var(--txt);padding:14px;max-width:680px;margin-inline:auto}
header{display:flex;justify-content:space-between;align-items:center;margin-bottom:12px}
h1{font-size:18px;margin:0}
.badge{font-size:12px;padding:3px 8px;border-radius:99px;background:var(--card);border:1px solid var(--line);color:var(--mut)}
.card{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:12px;margin-bottom:10px}
input[type=text],input[type=search]{width:100%;padding:10px;border-radius:8px;border:1px solid var(--line);background:#101413;color:var(--txt);font-size:15px}
button{border:0;border-radius:8px;padding:9px 14px;font-size:14px;font-weight:600;cursor:pointer;background:var(--acc);color:#fff}
button.sec{background:#28322f;color:var(--txt)}
button.lockon{background:var(--ok);color:#081610}
button:disabled{opacity:.45}
.row{display:flex;flex-direction:column;gap:8px;padding:10px 0;border-bottom:1px solid var(--line)}
.row:last-child{border-bottom:0}
.row-top{display:flex;justify-content:space-between;align-items:baseline;gap:8px}
.title{font-weight:600;font-size:15px}
.cur{font-family:Consolas,monospace;font-size:16px;color:#b8f0d8}
.ctrl{display:flex;gap:8px;align-items:center}
.ctrl input{flex:1;min-width:90px}
#toast{position:fixed;left:14px;right:14px;bottom:14px;max-width:652px;margin:auto;padding:10px 14px;border-radius:10px;background:#222c28;border:1px solid var(--acc);display:none;font-size:13px}
</style>
</head>
<body>
<header><h1>TTC · 局域网遥控</h1><span id="meta" class="badge">未配对</span></header>
<div id="pairBox" class="card">
  <div style="font-size:13px;color:var(--mut);margin-bottom:8px">输入电脑端一次性 8 位配对码（扫码会自动填充）：</div>
  <div class="ctrl">
    <input id="codeInput" type="text" placeholder="8 位配对码" autocapitalize="characters">
    <button onclick="doPair()">配对连接</button>
  </div>
</div>
<div id="mainBox" style="display:none">
  <div class="card" style="padding:10px">
    <input id="searchBox" type="search" placeholder="筛选属性名或数值…" oninput="render()">
    <div id="statusLine" style="font-size:12px;color:var(--mut);margin-top:6px">正在读取快捷面板…</div>
  </div>
  <div id="list" class="card"></div>
</div>
<div id="toast"></div>
<script>
let token = sessionStorage.getItem('ttc_tok') || '';
let lastState = null;
const drafts = {};
function toast(m){const t=document.getElementById('toast');t.textContent=m;t.style.display='block';clearTimeout(window._tt);window._tt=setTimeout(()=>t.style.display='none',2800);}
async function doPair(autoCode){
  const c=(autoCode||document.getElementById('codeInput').value||'').trim().toUpperCase();
  if(!c)return;
  const r=await fetch('/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({code:c})});
  const d=await r.json();
  if(d.ok&&d.token){token=d.token;sessionStorage.setItem('ttc_tok',token);history.replaceState({},'','/');showMain();poll();}
  else toast(d.message||'配对失败');
}
function showMain(){document.getElementById('pairBox').style.display='none';document.getElementById('mainBox').style.display='block';}
async function poll(){
  if(!token)return;
  try{
    const r=await fetch('/api/state',{headers:{'X-TTC-Session':token}});
    if(r.status===401){token='';sessionStorage.removeItem('ttc_tok');document.getElementById('pairBox').style.display='block';document.getElementById('mainBox').style.display='none';document.getElementById('meta').textContent='已断开';toast('会话已断开，请重新扫码');return;}
    lastState=await r.json();render();
  }catch{document.getElementById('meta').textContent='重连中…';}
}
function render(){
  if(!lastState)return;
  document.getElementById('meta').textContent=lastState.connected?(lastState.gameName||'已连接'):'未连接游戏';
  document.getElementById('statusLine').textContent=lastState.statusText||'';
  const q=(document.getElementById('searchBox').value||'').trim().toLowerCase();
  const rows=(lastState.fields||[]).filter(f=>!q||f.title.toLowerCase().includes(q)||f.currentValue.toLowerCase().includes(q));
  const list=document.getElementById('list');
  if(!rows.length){list.innerHTML='<div style="color:var(--mut);font-size:13px">暂无匹配属性，请先在电脑端连接游戏并识别属性。</div>';return;}
  list.innerHTML=rows.map(f=>{
    const id=encodeURIComponent(f.fieldId);
    const val=drafts[f.fieldId]!==undefined?drafts[f.fieldId]:'';
    return `<div class="row"><div class="row-top"><span class="title">${esc(f.title)}</span><span class="cur">实读 ${esc(f.currentValue)}</span></div>`+
      `<div class="ctrl"><input type="text" value="${esc(val)}" placeholder="目标数值" oninput="drafts[decodeURIComponent('${id}')]=this.value">`+
      `<button ${f.canApply?'':'disabled'} onclick="applyField('${id}')">应用</button>`+
      `<button class="${f.isLocked?'lockon':'sec'}" ${f.canLock?'':'disabled'} onclick="toggleLock('${id}',${!f.isLocked})">${f.isLocked?'已锁定':'锁定'}</button></div></div>`;
  }).join('');
}
function esc(s){return String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));}
async function applyField(encId){
  const fid=decodeURIComponent(encId);const val=(drafts[fid]||'').trim();if(!val){toast('请先输入目标数值');return;}
  const r=await fetch('/api/apply',{method:'POST',headers:{'Content-Type':'application/json','X-TTC-Session':token},body:JSON.stringify({fieldId:fid,value:val})});
  const d=await r.json();toast(d.message||(d.ok?'已发送应用':'失败'));if(d.ok)delete drafts[fid];poll();
}
async function toggleLock(encId,en){
  const fid=decodeURIComponent(encId);const val=(drafts[fid]||'').trim()||null;
  const r=await fetch('/api/lock',{method:'POST',headers:{'Content-Type':'application/json','X-TTC-Session':token},body:JSON.stringify({fieldId:fid,enable:en,value:val})});
  const d=await r.json();toast(d.message||(d.ok?'已切换锁定':'失败'));poll();
}
const p=new URLSearchParams(location.search).get('code');
if(p){document.getElementById('codeInput').value=p;doPair(p);}else if(token){showMain();poll();}
setInterval(poll,1000);
</script>
</body>
</html>
""";
}
