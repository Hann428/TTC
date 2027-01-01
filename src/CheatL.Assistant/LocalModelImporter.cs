// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace CheatL.Assistant;

public sealed record GgufInspectionResult(
    bool IsValid,
    string ErrorCode,
    string FullPath,
    long FileSizeBytes,
    uint GgufVersion,
    LocalAiTier InferredTier,
    string Detail);

public sealed record LocalModelImportResult(
    bool Succeeded,
    string ModelTag,
    LocalAiTier Tier,
    string ErrorCode,
    string Detail);

public sealed record DiscoveredLocalGguf(
    string FullPath,
    string FileName,
    LocalAiTier Tier,
    long FileSizeBytes,
    bool IsOfficialFileName,
    DateTime LastWriteTimeUtc);

/// <summary>
/// Offline GGUF validator and local Ollama registration helper.
/// Validates GGUF header magic/version without loading model weights, writes a canonical
/// Qwen2.5 ChatML Modelfile, and runs <c>ollama create</c> strictly against loopback with
/// cloud/remote pull disabled.
/// </summary>
public static class LocalModelImporter
{
    public const string WingetInstallCommand = "winget install --id Ollama.Ollama -e";
    public const string OfficialDownloadUrl = "https://ollama.com/download/windows";
    public const string ModelScope3BUrl = "https://modelscope.cn/models/Han0428/TTC-Qwen2.5-3B-v10";
    public const string HuggingFace3BUrl = "https://huggingface.co/Han0428/TTC-Qwen2.5-3B-v10";
    public const string ModelScope7BUrl = "https://modelscope.cn/models/Han0428/TTC-Qwen2.5-7B-DPO-v10";
    public const string HuggingFace7BUrl = "https://huggingface.co/Han0428/TTC-Qwen2.5-7B-DPO-v10";
    public const string BaiduNetdiskUrl = "https://pan.baidu.com/s/1q_7uFqCNbrVaHHgw4MbcgQ?pwd=0428";
    public const string BaiduNetdiskCode = "0428";
    public const string QuarkNetdiskUrl = "https://pan.quark.cn/s/a55a9707bb59?pwd=pe8Z";
    public const string QuarkNetdiskCode = "pe8Z";

    public const string Official3BFileName = "cheatl-qwen25-3b-sftv100-q10-q4_K_M.gguf";
    public const long Official3BExpectedBytes = 1_929_902_624L;
    public const string Official7BFileName = "cheatl-qwen25-7b-sftv100-dpo-q28-q4_K_M.gguf";
    public const long Official7BExpectedBytes = 4_683_073_632L;

    public static string OfficialModelHubUrl(LocalAiTier tier, bool preferModelScope) => (tier, preferModelScope) switch
    {
        (LocalAiTier.Enhanced7B, true) => ModelScope7BUrl,
        (LocalAiTier.Enhanced7B, false) => HuggingFace7BUrl,
        (_, true) => ModelScope3BUrl,
        (_, false) => HuggingFace3BUrl
    };

    const long MinGgufBytes = 64;
    const long Tier7BThresholdBytes = 3_200_000_000L;
    static readonly byte[] GgufMagic = Encoding.ASCII.GetBytes("GGUF");

    const string QwenChatMlTemplate = """
{{- if .Messages }}
{{- if or .System .Tools }}<|im_start|>system
{{- if .System }}
{{ .System }}
{{- end }}
{{- if .Tools }}

# Tools

You may call one or more functions to assist with the user query.

You are provided with function signatures within <tools></tools> XML tags:
<tools>
{{- range .Tools }}
{"type": "function", "function": {{ .Function }}}
{{- end }}
</tools>

For each function call, return a json object with function name and arguments within <tool_call></tool_call> XML tags:
<tool_call>
{"name": <function-name>, "arguments": <args-json-object>}
</tool_call>
{{- end }}<|im_end|>
{{ end }}
{{- range $i, $_ := .Messages }}
{{- $last := eq (len (slice $.Messages $i)) 1 -}}
{{- if eq .Role "user" }}<|im_start|>user
{{ .Content }}<|im_end|>
{{ else if eq .Role "assistant" }}<|im_start|>assistant
{{ if .Content }}{{ .Content }}
{{- else if .ToolCalls }}<tool_call>
{{ range .ToolCalls }}{"name": "{{ .Function.Name }}", "arguments": {{ .Function.Arguments }}}
{{ end }}</tool_call>
{{- end }}{{ if not $last }}<|im_end|>
{{ end }}
{{- else if eq .Role "tool" }}<|im_start|>user
<tool_response>
{{ .Content }}
</tool_response><|im_end|>
{{ end }}
{{- if and (ne .Role "assistant") $last }}<|im_start|>assistant
{{ end }}
{{- end }}
{{- else }}
{{- if .System }}<|im_start|>system
{{ .System }}<|im_end|>
{{ end }}{{ if .Prompt }}<|im_start|>user
{{ .Prompt }}<|im_end|>
{{ end }}<|im_start|>assistant
{{ end }}{{ .Response }}{{ if .Response }}<|im_end|>{{ end }}
""";

    public static string CanonicalTagForTier(LocalAiTier tier) => tier switch
    {
        LocalAiTier.Light3B => LocalTrainerTranslator.Model,
        LocalAiTier.Enhanced7B => LocalTrainerTranslator.EnhancedModel,
        _ => throw new ArgumentOutOfRangeException(nameof(tier), "Only 3B and 7B tiers can be imported.")
    };

    public static GgufInspectionResult InspectGguf(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathFullyQualified(filePath))
            return Invalid("invalid_path", "Model path must be a local full path.");

        string full;
        try { full = Path.GetFullPath(filePath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Invalid("invalid_path", "Model path is invalid.");
        }

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return Invalid("network_path_rejected", "Network UNC paths are not supported for local GGUF import.");

        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || new DriveInfo(root).DriveType == DriveType.Network)
            return Invalid("network_path_rejected", "Model file must be on a local drive.");

        var fi = new FileInfo(full);
        if (!fi.Exists)
            return Invalid("file_not_found", "Selected GGUF file does not exist.");
        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            return Invalid("reparse_rejected", "Symlinks and reparse points are not allowed.");
        if (fi.Length < MinGgufBytes)
            return Invalid("file_too_small", "File is too small to be a valid GGUF model.");

        if (fi.Name.Equals(Official3BFileName, StringComparison.OrdinalIgnoreCase) && fi.Length != Official3BExpectedBytes)
            return Invalid("incomplete_download",
                $"Official 3B GGUF size mismatch ({fi.Length:N0} B vs expected {Official3BExpectedBytes:N0} B). The download may be incomplete.");
        if (fi.Name.Equals(Official7BFileName, StringComparison.OrdinalIgnoreCase) && fi.Length != Official7BExpectedBytes)
            return Invalid("incomplete_download",
                $"Official 7B GGUF size mismatch ({fi.Length:N0} B vs expected {Official7BExpectedBytes:N0} B). The download may be incomplete.");

        Span<byte> header = stackalloc byte[8];
        try
        {
            using var fs = File.OpenRead(full);
            if (fs.Read(header) < 8)
                return Invalid("header_unreadable", "Unable to read GGUF header.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Invalid("header_unreadable", ex.Message);
        }

        if (!header[..4].SequenceEqual(GgufMagic))
            return Invalid("invalid_magic", "File does not start with the GGUF magic header.");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
        if (version is not (2u or 3u))
            return Invalid("unsupported_version", $"Unsupported GGUF format version: {version}.");

        LocalAiTier inferred = InferTier(fi.Name, fi.Length);
        return new(true, "", full, fi.Length, version, inferred, $"Valid GGUF v{version} ({fi.Length / (1024d * 1024 * 1024):0.00} GiB)");
    }

    public static LocalAiTier InferTier(string fileName, long fileSizeBytes)
    {
        string lower = (fileName ?? "").ToLowerInvariant();
        if (lower.Contains("7b", StringComparison.Ordinal))
            return LocalAiTier.Enhanced7B;
        if (lower.Contains("3b", StringComparison.Ordinal))
            return LocalAiTier.Light3B;
        return fileSizeBytes >= Tier7BThresholdBytes ? LocalAiTier.Enhanced7B : LocalAiTier.Light3B;
    }

    public static (LocalAiTier EffectiveTier, bool AutoAdjusted) ResolveImportTier(GgufInspectionResult inspect, LocalAiTier requestedTier)
    {
        if (requestedTier is not (LocalAiTier.Light3B or LocalAiTier.Enhanced7B))
            requestedTier = inspect.InferredTier;
        string lower = Path.GetFileName(inspect.FullPath).ToLowerInvariant();
        bool strongSignal = lower.Contains("7b", StringComparison.Ordinal)
            || lower.Contains("3b", StringComparison.Ordinal)
            || inspect.FileSizeBytes >= Tier7BThresholdBytes
            || (inspect.FileSizeBytes >= 1_000_000_000L && inspect.FileSizeBytes < 2_500_000_000L);
        if (strongSignal && inspect.InferredTier != requestedTier)
            return (inspect.InferredTier, true);
        return (requestedTier, false);
    }

    public static bool IsOfficialModelFileName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName)
        && (fileName.Equals(Official3BFileName, StringComparison.OrdinalIgnoreCase)
            || fileName.Equals(Official7BFileName, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<DiscoveredLocalGguf> ScanLocalGgufCandidates(IEnumerable<string>? searchDirectories = null)
    {
        var roots = BuildLocalSearchRoots(searchDirectories);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<DiscoveredLocalGguf>();
        int inspectedCount = 0;

        foreach (string dir in roots)
        {
            if (inspectedCount >= 64) break;
            foreach (string file in EnumerateShallowLocalFiles(dir, "*.gguf", maxDepth: 2))
            {
                if (inspectedCount >= 64) break;
                if (!seenFiles.Add(file)) continue;
                inspectedCount++;
                var inspect = InspectGguf(file);
                if (!inspect.IsValid) continue;
                DateTime modified = DateTime.MinValue;
                try { modified = File.GetLastWriteTimeUtc(inspect.FullPath); } catch { }
                found.Add(new DiscoveredLocalGguf(
                    inspect.FullPath,
                    Path.GetFileName(inspect.FullPath),
                    inspect.InferredTier,
                    inspect.FileSizeBytes,
                    IsOfficialModelFileName(Path.GetFileName(inspect.FullPath)),
                    modified));
            }
        }

        return found
            .OrderByDescending(c => c.IsOfficialFileName ? 1 : 0)
            .ThenBy(c => c.Tier == LocalAiTier.Light3B ? 0 : 1)
            .ThenByDescending(c => c.LastWriteTimeUtc)
            .ThenBy(c => c.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<DiscoveredLocalGguf> SelectBestPerTier(IReadOnlyList<DiscoveredLocalGguf> candidates)
    {
        var result = new List<DiscoveredLocalGguf>(2);
        var seenTiers = new HashSet<LocalAiTier>();
        foreach (var item in candidates)
        {
            if (seenTiers.Add(item.Tier))
                result.Add(item);
        }
        return result;
    }

    public static IReadOnlyList<string> ScanLocalPriorsCandidates(IEnumerable<string>? searchDirectories = null)
    {
        var roots = BuildLocalSearchRoots(searchDirectories);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<(string Path, DateTime Modified)>();

        foreach (string dir in roots)
        {
            foreach (string file in EnumerateShallowLocalFiles(dir, "TTC-Optional-Priors-Pack-*.zip", maxDepth: 2))
            {
                if (!seen.Add(file)) continue;
                try
                {
                    var fi = new FileInfo(file);
                    if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.Length < 1024) continue;
                    found.Add((fi.FullName, fi.LastWriteTimeUtc));
                }
                catch { }
            }
        }

        return found
            .OrderByDescending(x => x.Modified)
            .Select(x => x.Path)
            .ToArray();
    }

    static List<string> BuildLocalSearchRoots(IEnumerable<string>? overrideDirectories)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddIfLocalDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                string full = Path.GetFullPath(path.Trim());
                if (full.StartsWith(@"\\", StringComparison.Ordinal)) return;
                string? driveRoot = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(driveRoot) || new DriveInfo(driveRoot).DriveType == DriveType.Network) return;
                var di = new DirectoryInfo(full);
                if (!di.Exists || (di.Attributes & FileAttributes.ReparsePoint) != 0) return;
                if (seen.Add(di.FullName)) roots.Add(di.FullName);
            }
            catch { }
        }

        if (overrideDirectories != null)
        {
            foreach (string dir in overrideDirectories)
                AddIfLocalDir(dir);
            return roots;
        }

        string appDir = AppContext.BaseDirectory;
        AddIfLocalDir(appDir);
        AddIfLocalDir(Path.Combine(appDir, "models"));
        try
        {
            var parent = Directory.GetParent(appDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (parent != null && parent.Parent != null) // avoid scanning a drive root directly
                AddIfLocalDir(parent.FullName);
        }
        catch { }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile))
        {
            AddIfLocalDir(Path.Combine(userProfile, "Downloads"));
            AddIfLocalDir(Path.Combine(userProfile, "Desktop"));
            AddIfLocalDir(Path.Combine(userProfile, "BaiduNetdiskDownload"));
            AddIfLocalDir(Path.Combine(userProfile, "QuarkCloudDrive"));
        }

        foreach (string drive in new[] { @"C:\", @"D:\", @"E:\", @"F:\" })
        {
            AddIfLocalDir(Path.Combine(drive, "BaiduNetdiskDownload"));
            AddIfLocalDir(Path.Combine(drive, "QuarkCloudDrive"));
            AddIfLocalDir(Path.Combine(drive, "QuarkDownload"));
        }
        return roots;
    }

    static IEnumerable<string> EnumerateShallowLocalFiles(string rootDir, string pattern, int maxDepth)
    {
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootDir, 0));
        int visitedDirs = 0;

        while (queue.Count > 0 && visitedDirs < 48)
        {
            var (current, depth) = queue.Dequeue();
            visitedDirs++;

            string[] files;
            try { files = Directory.GetFiles(current, pattern, SearchOption.TopDirectoryOnly); }
            catch { continue; }
            foreach (string f in files)
                yield return f;

            if (depth >= maxDepth) continue;
            string[] subDirs;
            try { subDirs = Directory.GetDirectories(current, "*", SearchOption.TopDirectoryOnly); }
            catch { continue; }

            foreach (string sub in subDirs)
            {
                try
                {
                    var di = new DirectoryInfo(sub);
                    if ((di.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    string name = di.Name;
                    if (depth == 0 || LooksLikeModelOrNetdiskFolder(name))
                    {
                        if (depth == 0 && IsLikelyHugeUnrelatedFolder(name)) continue;
                        queue.Enqueue((di.FullName, depth + 1));
                    }
                }
                catch { }
            }
        }
    }

    static bool LooksLikeModelOrNetdiskFolder(string name) =>
        name.Contains("ttc", StringComparison.OrdinalIgnoreCase)
        || name.Contains("cheatl", StringComparison.OrdinalIgnoreCase)
        || name.Contains("model", StringComparison.OrdinalIgnoreCase)
        || name.Contains("gguf", StringComparison.OrdinalIgnoreCase)
        || name.Contains("qwen", StringComparison.OrdinalIgnoreCase)
        || name.Contains("baidu", StringComparison.OrdinalIgnoreCase)
        || name.Contains("quark", StringComparison.OrdinalIgnoreCase)
        || name.Contains("模型", StringComparison.Ordinal)
        || name.Contains("修改器", StringComparison.Ordinal)
        || name.Contains("网盘", StringComparison.Ordinal)
        || name.Contains("舔舔", StringComparison.Ordinal);

    static bool IsLikelyHugeUnrelatedFolder(string name) =>
        name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".git", StringComparison.OrdinalIgnoreCase)
        || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
        || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Windows", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Program Files", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase)
        || name.Equals("SteamLibrary", StringComparison.OrdinalIgnoreCase)
        || name.Equals("steamapps", StringComparison.OrdinalIgnoreCase);

    public static string BuildCanonicalModelfile(string ggufFullPath, LocalAiTier tier)
    {
        if (tier is not (LocalAiTier.Light3B or LocalAiTier.Enhanced7B))
            throw new ArgumentOutOfRangeException(nameof(tier));
        if (string.IsNullOrWhiteSpace(ggufFullPath))
            throw new ArgumentException("GGUF path cannot be empty.", nameof(ggufFullPath));

        string normalized = Path.GetFullPath(ggufFullPath).Replace('\\', '/').Replace("\"", "\\\"", StringComparison.Ordinal);
        var sb = new StringBuilder(2048);
        sb.Append("FROM \"").Append(normalized).Append("\"\n");
        sb.Append("TEMPLATE \"\"\"").Append(QwenChatMlTemplate.Replace("\r\n", "\n", StringComparison.Ordinal)).Append("\"\"\"\n");
        sb.Append("SYSTEM \"\"\"You are Qwen, created by Alibaba Cloud. You are a helpful assistant.\"\"\"\n");
        sb.Append("PARAMETER stop \"<|im_end|>\"\n");
        sb.Append("PARAMETER stop \"<|endoftext|>\"\n");
        sb.Append("PARAMETER num_ctx 4096\n");
        return sb.ToString();
    }

    public static string? FindLocalOllamaExecutable()
    {
        string localApp = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Ollama", "ollama.exe");
        if (File.Exists(localApp)) return localApp;

        string programFiles = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Ollama", "ollama.exe");
        if (File.Exists(programFiles)) return programFiles;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidate = Path.Combine(entry.Trim('"'), "ollama.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }

    public static string? ResolveOllamaModelsDirectory()
    {
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            try
            {
                string? value = Environment.GetEnvironmentVariable("OLLAMA_MODELS", target)?.Trim();
                if (!string.IsNullOrEmpty(value) && Directory.Exists(value))
                    return value;
            }
            catch (System.Security.SecurityException) { }
        }
        return null;
    }

    public static bool HasConfiguredModelsDirectory()
    {
        string? dir = ResolveOllamaModelsDirectory();
        return !string.IsNullOrEmpty(dir)
            && (Directory.Exists(Path.Combine(dir, "manifests")) || Directory.Exists(Path.Combine(dir, "blobs")));
    }

    public static async Task<LocalModelImportResult> ImportGgufAsync(
        string ggufPath,
        LocalAiTier tier,
        string? ollamaExecutableOverride = null,
        string? ollamaHostOverride = null,
        string? modelsDirOverride = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (tier is not (LocalAiTier.Light3B or LocalAiTier.Enhanced7B))
            return new(false, "", tier, "invalid_tier", "Only 3B and 7B tiers can be imported.");

        var inspect = InspectGguf(ggufPath);
        if (!inspect.IsValid)
            return new(false, "", tier, inspect.ErrorCode, inspect.Detail);

        string? ollamaExe = !string.IsNullOrWhiteSpace(ollamaExecutableOverride)
            ? ollamaExecutableOverride
            : FindLocalOllamaExecutable();
        if (string.IsNullOrWhiteSpace(ollamaExe) || !File.Exists(ollamaExe))
            return new(false, "", tier, "ollama_missing", "Local Ollama executable was not found.");

        string tag = CanonicalTagForTier(tier);
        string host = string.IsNullOrWhiteSpace(ollamaHostOverride)
            ? $"{LocalOllamaRuntime.ActiveEndpoint.Host}:{LocalOllamaRuntime.ActiveEndpoint.Port}"
            : ollamaHostOverride.Trim();
        if (!Uri.TryCreate($"http://{host}/", UriKind.Absolute, out var hostUri) || !hostUri.IsLoopback)
            return new(false, tag, tier, "non_loopback_host", "Ollama import host must be loopback.");

        string tempModelfile = Path.Combine(Path.GetTempPath(), $"cheatl-{Guid.NewGuid():N}.Modelfile");
        try
        {
            string modelfileText = BuildCanonicalModelfile(inspect.FullPath, tier);
            await File.WriteAllTextAsync(tempModelfile, modelfileText, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

            var psi = new ProcessStartInfo(ollamaExe)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(inspect.FullPath) ?? Path.GetTempPath()
            };
            psi.ArgumentList.Add("create");
            psi.ArgumentList.Add(tag);
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(tempModelfile);
            psi.Environment["OLLAMA_HOST"] = host;
            psi.Environment["OLLAMA_NO_CLOUD"] = "1";
            psi.Environment["OLLAMA_CREATE_REMOTE"] = "0";
            psi.Environment["OLLAMA_NOPRUNE"] = "1";
            string? modelsDir = !string.IsNullOrWhiteSpace(modelsDirOverride) ? modelsDirOverride : ResolveOllamaModelsDirectory();
            if (!string.IsNullOrWhiteSpace(modelsDir))
                psi.Environment["OLLAMA_MODELS"] = modelsDir;

            using var proc = Process.Start(psi);
            if (proc is null)
                return new(false, tag, tier, "process_start_failed", "Unable to start ollama create.");

            var lastLines = new Queue<string>(8);
            void RecordLine(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                string cleaned = SanitizeProgressLine(raw);
                if (cleaned.Length == 0) return;
                lock (lastLines)
                {
                    if (lastLines.Count >= 8) lastLines.Dequeue();
                    lastLines.Enqueue(cleaned);
                }
                onProgress?.Invoke(cleaned);
            }

            Task readOut = ReadLinesAsync(proc.StandardOutput, RecordLine, cancellationToken);
            Task readErr = ReadLinesAsync(proc.StandardError, RecordLine, cancellationToken);

            try
            {
                await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                await Task.WhenAll(readOut, readErr).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return new(false, tag, tier, "cancelled", "Import cancelled.");
            }

            string tail;
            lock (lastLines) tail = string.Join(" | ", lastLines);

            return proc.ExitCode == 0
                ? new(true, tag, tier, "", string.IsNullOrEmpty(tail) ? $"Imported {tag}." : tail)
                : new(false, tag, tier, "ollama_create_failed", string.IsNullOrEmpty(tail) ? $"ollama create exited with code {proc.ExitCode}." : tail);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return new(false, tag, tier, "import_exception", ex.Message);
        }
        finally
        {
            try { if (File.Exists(tempModelfile)) File.Delete(tempModelfile); } catch { }
        }
    }

    static async Task ReadLinesAsync(StreamReader reader, Action<string?> onLine, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                onLine(line);
            }
        }
        catch (OperationCanceledException) { }
    }

    static string SanitizeProgressLine(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        bool inEscape = false;
        foreach (char c in raw)
        {
            if (c == '\u001b') { inEscape = true; continue; }
            if (inEscape)
            {
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) inEscape = false;
                continue;
            }
            if (!char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    static GgufInspectionResult Invalid(string code, string detail) =>
        new(false, code, "", 0, 0, LocalAiTier.ZeroModelT0, detail);
}
