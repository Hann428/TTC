using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using CheatL.Core;

namespace CheatL.Desktop;

// The desktop exchanges a small JSON protocol with the independently packaged probe.
// Only this child process is cancelled; writes require an explicit guarded request.
sealed class EngineProbeClient : IAsyncDisposable
{
    const int MaxReplyCharacters = 1048576;
    readonly Process process;
    readonly Task stderr;
    readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    readonly object disposeGate = new();
    readonly char[] replyBuffer = new char[4096];
    int replyOffset;
    int replyCount;
    Task? disposal;

    public EngineProbeClient(IProgress<string> progress) : this(ProbeStartInfo(), progress) { }

    static ProcessStartInfo ProbeStartInfo()
    {
        string file = Path.Combine(AppContext.BaseDirectory, "engine", "CheatL.GodotProbe.exe");
        if (!File.Exists(file)) throw new FileNotFoundException("缺少引擎模块，请使用完整的程序目录。", file);
        return new(file);
    }

    internal EngineProbeClient(ProcessStartInfo start, IProgress<string> progress)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardInputEncoding = new System.Text.UTF8Encoding(false);
        start.StandardOutputEncoding = start.StandardErrorEncoding = System.Text.Encoding.UTF8;
        process = new Process { StartInfo = start };
        try { process.Start(); } catch { process.Dispose(); throw; }
        stderr = Task.Run(async () =>
        {
            try { while (await process.StandardError.ReadLineAsync() is { } line) progress.Report(line); }
            catch (IOException) { } catch (ObjectDisposedException) { }
        });
    }
    internal int ProcessId => process.Id;
    internal bool HasExited { get { try { return process.HasExited; } catch { return true; } } }
    public Task<EngineSnapshot> ReadAsync(int pid, bool rediscover, CancellationToken token) => SendAsync(new(pid, rediscover), token);
    public async Task<EngineSnapshot> SendAsync(EngineRequest request, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        // Windows anonymous stdout pipes are synchronous; killing the child on cancellation/timeout unblocks ReadFile.
        using var cancelKill = deadline.Token.Register(KillOwnedProcess);
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, json).AsMemory(), deadline.Token);
            await process.StandardInput.FlushAsync(deadline.Token);
            string line = await ReadReply(deadline.Token);
            var snapshot = JsonSerializer.Deserialize<EngineSnapshot>(line, json) ?? throw new JsonException("引擎输出为空。");
            if (snapshot.ProcessId != request.ProcessId) throw new InvalidDataException("引擎结果属于其他进程，已丢弃。");
            return snapshot;
        }
        catch (Exception ex) when (ex is OperationCanceledException || (deadline.IsCancellationRequested && ex is IOException or ObjectDisposedException))
        {
            KillOwnedProcess();
            if (!token.IsCancellationRequested) throw new TimeoutException(HasAction(request)
                ? "修改响应超时，模块已停止；最后一次操作结果未知，请检查游戏，不自动重试。"
                : "结构识别超时，已停止读取模块。可点击重新识别。");
            throw new OperationCanceledException(token);
        }
    }

    async Task<string> ReadReply(CancellationToken token)
    {
        StringBuilder? line = null;
        while (true)
        {
            if (replyOffset == replyCount)
            {
                replyCount = await process.StandardOutput.ReadAsync(replyBuffer.AsMemory(), token);
                replyOffset = 0;
                if (replyCount == 0)
                    throw new IOException(line == null ? "引擎读取模块已退出。" : "引擎回包不完整。");
            }
            int newline = Array.IndexOf(replyBuffer, '\n', replyOffset, replyCount - replyOffset);
            int segmentEnd = newline < 0 ? replyCount : newline;
            int length = segmentEnd - replyOffset;
            int combined = (line?.Length ?? 0) + length;
            bool trailingReturn = length > 0 ? replyBuffer[segmentEnd - 1] == '\r' : line is { Length: > 0 } && line[^1] == '\r';
            if (combined - (trailingReturn ? 1 : 0) > MaxReplyCharacters)
            {
                KillOwnedProcess();
                throw new IOException("引擎输出超出 1 MiB 上限。");
            }

            if (newline >= 0 && line == null)
            {
                string reply = new(replyBuffer, replyOffset, length - (trailingReturn ? 1 : 0));
                replyOffset = newline + 1;
                return reply;
            }
            line ??= new StringBuilder();
            line.Append(replyBuffer, replyOffset, length);
            replyOffset = newline < 0 ? segmentEnd : newline + 1;
            if (newline < 0) continue;
            if (trailingReturn) line.Length--;
            return line.ToString();
        }
    }
    internal static bool HasAction(EngineRequest request) =>
        request.Write != null || request.Lock != null || request.WavePreset != null
        || request.ChangeItemQuantity != null || request.CodePatch != null;

    void KillOwnedProcess()
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public ValueTask DisposeAsync()
    {
        lock (disposeGate) return new(disposal ??= DisposeProcessAsync());
    }

    async Task DisposeProcessAsync()
    {
        try
        {
            if (!HasExited)
            {
                try { process.StandardInput.Close(); }
                catch (IOException) { } // The child can close its read end before exiting.
                catch (ObjectDisposedException) { }
                using var deadline = new CancellationTokenSource(600);
                try { await process.WaitForExitAsync(deadline.Token); }
                catch (OperationCanceledException)
                {
                    KillOwnedProcess();
                    using var killDeadline = new CancellationTokenSource(1500);
                    try { await process.WaitForExitAsync(killDeadline.Token); }
                    catch (OperationCanceledException) { }
                }
            }
            await stderr;
        }
        finally { process.Dispose(); }
    }
}
