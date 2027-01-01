using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using CheatL.Core;

namespace CheatL.Desktop;

internal static class StaticEngineProbeClient
{
    public static async Task<StaticEngineSummary?> InspectAsync(string executablePath, CancellationToken cancellationToken)
    {
        if (!StaticEngineProtocol.IsExecutablePath(executablePath)) return null;
        string helper = Path.Combine(AppContext.BaseDirectory, "engine", "CheatL.GodotProbe.exe");
        if (!StaticEngineProtocol.IsExecutablePath(helper)
            || new DriveInfo(Path.GetPathRoot(helper)!).DriveType == DriveType.Network || !File.Exists(helper))
            return null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var start = new ProcessStartInfo(helper)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false, throwOnInvalidBytes: true)
        };
        start.ArgumentList.Add(StaticEngineProtocol.Command);
        start.ArgumentList.Add(executablePath);

        using var child = new Process { StartInfo = start };
        bool started = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!(started = child.Start())) return null;
            // Drain stderr asynchronously so >4 KiB error output can never deadlock the child pipe.
            child.ErrorDataReceived += static (_, _) => { };
            child.BeginErrorReadLine();
            // Windows anonymous stdout pipes are synchronous (non-overlapped), so ReadAsync blocks in ReadFile
            // even after deadline/caller cancellation. Killing the owned helper closes stdout and unblocks ReadFile.
            using var cancelKill = deadline.Token.Register(static state =>
            {
                try { ((Process)state!).Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException) { }
            }, child);
            // An older helper may not recognize the switch. It receives EOF instead of a live request.
            child.StandardInput.Close();
            string? reply = await ReadReply(child.StandardOutput, deadline.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (reply == null) return null;
            await child.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return child.ExitCode == 0 ? StaticEngineProtocol.Decode(reply) : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested
            && error is IOException or Win32Exception or InvalidOperationException
            or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested
            && error is IOException or Win32Exception or InvalidOperationException)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            if (started) await StopOwnedHelper(child).ConfigureAwait(false);
        }
    }

    static async Task<string?> ReadReply(StreamReader output, CancellationToken token)
    {
        var buffer = new char[StaticEngineProtocol.MaxReplyCharacters + 1];
        int used = 0;
        while (used < buffer.Length)
        {
            int count = await output.ReadAsync(buffer.AsMemory(used), token).ConfigureAwait(false);
            if (count == 0) return new string(buffer, 0, used);
            used += count;
        }
        return null;
    }

    static async Task StopOwnedHelper(Process child)
    {
        try
        {
            if (child.HasExited) return;
            child.Kill();
            using var grace = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
            await child.WaitForExitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or OperationCanceledException) { }
    }
}
