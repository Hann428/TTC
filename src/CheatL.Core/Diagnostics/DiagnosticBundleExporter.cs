using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CheatL.Core.Diagnostics;

public sealed record DiagnosticBundleInput(string ProductVersion, string OperatingSystem, string EngineSummary,
    string PriorVersion, string PriorStatus, IReadOnlyList<string> RecentWarnings, string ProbeDiagnosticsJson = "{}")
{
    public OfflineSupportChecks? Support { get; init; }
    public string SupportGuidance { get; init; } = "";
}

public sealed record DiagnosticPreviewMember(string Name, string Text, int ByteCount, string Sha256);

public sealed class DiagnosticBundlePreview
{
    internal DiagnosticBundlePreview(DiagnosticPreviewMember[] members) => Members = Array.AsReadOnly(members.ToArray());

    public IReadOnlyList<DiagnosticPreviewMember> Members { get; }
    public string Summary => Members[0].Text;
}

public sealed class DiagnosticBundleExporter(PrivacyRedactor redactor)
{
    const int MaximumLogs = 15;
    const int MaximumProbeBytes = 512 * 1024;
    const int MaximumNodes = 4096;
    const int MaximumLineLength = 4096;
    public const int MaximumBundleBytes = 2 * 1024 * 1024;
    static readonly UTF8Encoding Utf8 = new(false, true);
    static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 24 };
    static readonly JsonSerializerOptions OutputOptions = new() { WriteIndented = true };

    sealed record Report(string Version, string Os, string Engine, string PriorVersion, string PriorStatus, string[] Logs);
    sealed record Member(string Name, byte[] Bytes, bool Json = false);

    public string CreateSummary(DiagnosticBundleInput input) => CreatePreview(input).Summary;

    public byte[] ExportZip(DiagnosticBundleInput input) => ExportPreviewZip(CreatePreview(input));

    public DiagnosticBundlePreview CreatePreview(DiagnosticBundleInput input)
    {
        var report = Prepare(input);
        string summary = RenderSummary(report);
        if (input.Support != null && input.SupportGuidance.Length > 0)
            summary += "\n\n" + string.Join('\n', input.SupportGuidance.Split('\n').Select(s => SanitizeLine(s, 4096)));
        var members = new List<Member>
        {
            new("summary.txt", CheckPlaintext(summary)),
            new("environment.json", PrepareJson(JsonSerializer.Serialize(new
            {
                product = "Cheat L",
                ttc_version = report.Version,
                operating_system = report.Os,
                engine = report.Engine,
                l0_version = report.PriorVersion,
                l0_status = report.PriorStatus,
                offline_checks = input.Support?.PublicEvidence()
            }), limit: MaximumProbeBytes), true),
            new("probe-diagnostics.json", PrepareJson(input.ProbeDiagnosticsJson, limit: MaximumProbeBytes), true),
            new("recent-logs.txt", CheckPlaintext(string.Join('\n', report.Logs)), false)
        };
        var manifest = JsonSerializer.Serialize(new
        {
            schema = "cheatl.diagnostics/1",
            payloads = members.Select(member => new
            {
                name = member.Name,
                bytes = member.Bytes.Length,
                sha256 = Convert.ToHexString(SHA256.HashData(member.Bytes))
            })
        });
        members.Add(new("manifest.json", PrepareJson(manifest, limit: MaximumProbeBytes), true));
        if (members.Sum(member => member.Bytes.Length) > MaximumBundleBytes)
            throw new InvalidDataException("诊断包解压内容超过 2 MiB。");

        VerifyManifest(members[^1].Bytes, members);
        return new(members.Select(member => new DiagnosticPreviewMember(member.Name, Utf8.GetString(member.Bytes),
            member.Bytes.Length, Convert.ToHexString(SHA256.HashData(member.Bytes)))).ToArray());
    }

    public byte[] ExportPreviewZip(DiagnosticBundlePreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        string[] names = ["summary.txt", "environment.json", "probe-diagnostics.json", "recent-logs.txt", "manifest.json"];
        if (!preview.Members.Select(member => member.Name).SequenceEqual(names))
            throw new InvalidDataException("预览文件清单不一致。");
        var members = new List<Member>(names.Length);
        foreach (var member in preview.Members)
        {
            byte[] bytes = Utf8.GetBytes(member.Text);
            if (member.ByteCount != bytes.Length || member.Sha256 != Convert.ToHexString(SHA256.HashData(bytes)))
                throw new InvalidDataException("预览文件长度或摘要不一致。");
            members.Add(new(member.Name, bytes, member.Name.EndsWith(".json", StringComparison.Ordinal)));
        }
        if (members.Sum(member => member.Bytes.Length) > MaximumBundleBytes)
            throw new InvalidDataException("诊断包解压内容超过 2 MiB。");

        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var member in members)
            {
                var entry = archive.CreateEntry(member.Name, CompressionLevel.Optimal);
                entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var entryStream = entry.Open();
                entryStream.Write(member.Bytes);
            }
        }
        if (stream.Length > MaximumBundleBytes) throw new InvalidDataException("诊断包超过 2 MiB。");
        stream.Position = 0;
        VerifyFinalArchive(stream, members);
        return stream.ToArray();
    }

    Report Prepare(DiagnosticBundleInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.RecentWarnings == null) throw new InvalidDataException("诊断告警列表无效。");
        int count = input.RecentWarnings.Count;
        var logs = new string[Math.Min(count, MaximumLogs)];
        int first = count - logs.Length;
        bool redactNext = first > 0 && Pending(input.RecentWarnings[first-1]);
        for (int index = 0; index < logs.Length; index++)
        {
            string entry = input.RecentWarnings[first+index] ?? throw new InvalidDataException("日志条目为空。");
            logs[index] = redactNext ? PrivacyRedactor.Mask : SanitizeLog(entry);
            redactNext = Pending(entry) || (redactNext && string.IsNullOrWhiteSpace(entry));
        }

        static bool Pending(string? value) => value == null || value.Length > 65536 || PrivacyRedactor.NeedsContinuationMask(value);
        RejectJoinedSecrets(logs);
        return new(SanitizeLine(input.ProductVersion, 160), SanitizeLine(input.OperatingSystem, 512),
            SanitizeLine(input.EngineSummary, 2048), SanitizeLine(input.PriorVersion, 160),
            SanitizeLine(input.PriorStatus, 1024), logs);
    }

    static string RenderSummary(Report report)
    {
        var lines = new List<string>
        {
            "# Cheat L 诊断摘要",
            "",
            "## 运行概况",
            $"TTC 版本 = {report.Version}",
            $"操作系统 = {report.Os}",
            $"探测引擎 = {report.Engine}",
            $"L0 词表版本 = {report.PriorVersion}",
            $"L0 词表状态 = {report.PriorStatus}",
            "",
            "## 本次记录",
            $"告警与错误条数 = {report.Logs.Length}",
            $"滚动摘要上限 = {MaximumLogs}",
            "顺序 = 较早到较近",
            "内容范围 = 运行摘要、引擎状态及程序告警",
            "脱敏状态 = 已复检",
            "",
            "## 最近 15 条警告与错误"
        };
        for (int index = 0; index < MaximumLogs; index++)
            lines.Add($"{index + 1:00}. {(index < report.Logs.Length ? report.Logs[index] : "未记录")}");
        return string.Join('\n', lines);
    }

    const string Truncated = "…[已截断]";
    string SanitizeLog(string input)
    {
        // Never feed an unredacted prefix to a second parser. Oversize entries
        // outside the scanner budget are omitted in full, including the prefix.
        if (input.Length > 65536) return PrivacyRedactor.Mask + Truncated;
        var line = SanitizeLine(input, 65536);
        if (line.Length <= MaximumLineLength) return line;
        int n = MaximumLineLength - Truncated.Length;
        if (char.IsHighSurrogate(line[n-1])) n--;
        int open = line.LastIndexOf('<', n-1);
        if (open >= 0 && line.AsSpan(open).StartsWith(PrivacyRedactor.Mask) && open + PrivacyRedactor.Mask.Length > n)
            n = open;
        string safe = line[..n] + Truncated;
        RejectSecrets(safe);
        return safe;
    }

    string SanitizeLine(string input, int limit)
    {
        if (input == null || input.Length > limit)
            throw new InvalidDataException("单项诊断超过允许长度。");
        string value = RedactAndCompareRepresentations(input);
        RejectSecrets(value);
        string single = string.Join(" ", value.Split(['\r', '\n', '\t', '\u2028', '\u2029'], StringSplitOptions.RemoveEmptyEntries))
            .Trim();
        return single.Length == 0 ? "未提供" : single;
    }

    byte[] PrepareJson(string json, int limit)
    {
        try
        {
            if (json == null || json.Length > limit || Utf8.GetByteCount(json) > limit)
                throw new InvalidDataException("诊断 JSON 超过输入上限。");
            using var source = JsonDocument.Parse(json, JsonOptions);
            if (source.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("诊断 JSON 根节点须为对象。");
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                int nodes = 0;
                WriteRedacted(source.RootElement, writer, ref nodes);
            }
            if (buffer.Length > MaximumBundleBytes) throw new InvalidDataException("诊断 JSON 超过导出上限。");
            var bytes = buffer.ToArray();
            CheckJson(bytes);
            return bytes;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or EncoderFallbackException)
        {
            throw new InvalidDataException("诊断 JSON 的结构或文字编码无效。", error);
        }
    }

    void WriteRedacted(JsonElement value, Utf8JsonWriter writer, ref int nodes)
    {
        if (++nodes > MaximumNodes) throw new InvalidDataException("诊断 JSON 超过节点上限。");
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var sourceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var outputKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var child in value.EnumerateObject())
                {
                    string key = RedactAndCompareRepresentations(child.Name);
                    if (child.Name.Length > 256 || !sourceKeys.Add(child.Name)
                        || key.Length == 0 || !outputKeys.Add(key) || key.Any(char.IsControl))
                        throw new InvalidDataException("诊断 JSON 存在重复键、超长键或脱敏后键冲突。");
                    writer.WritePropertyName(key);
                    if (PrivacyRedactor.IsSensitiveKey(child.Name) || PrivacyRedactor.IsSensitiveKey(key))
                        writer.WriteStringValue(PrivacyRedactor.Mask);
                    else
                        WriteRedacted(child.Value, writer, ref nodes);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var child in value.EnumerateArray()) WriteRedacted(child, writer, ref nodes);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(RedactAndCompareRepresentations(value.GetString()!));
                break;
            case JsonValueKind.Number:
                string raw = value.GetRawText();
                string sanitized = PrivacyRedactor.IsSensitiveNumber(raw) ? PrivacyRedactor.Mask : redactor.Redact(raw);
                if (raw != sanitized) writer.WriteStringValue(sanitized);
                else value.WriteTo(writer);
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    void CheckJson(byte[] bytes)
    {
        using var parsed = JsonDocument.Parse(bytes, JsonOptions);
        var valueFragments = new List<string>();
        ReadVerifiedJson(parsed.RootElement, valueFragments);
        RejectJoinedSecrets(valueFragments);
    }

    void ReadVerifiedJson(JsonElement value, List<string> valueFragments)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var child in value.EnumerateObject())
                {
                    RejectSecrets(child.Name);
                    if (PrivacyRedactor.IsSensitiveKey(child.Name)
                        && (child.Value.ValueKind != JsonValueKind.String || child.Value.GetString() != PrivacyRedactor.Mask))
                        throw new InvalidDataException("诊断 JSON 的敏感键值未通过二次检查。");
                    ReadVerifiedJson(child.Value, valueFragments);
                }
                break;
            case JsonValueKind.Array:
                foreach (var child in value.EnumerateArray()) ReadVerifiedJson(child, valueFragments);
                break;
            case JsonValueKind.String:
            case JsonValueKind.Number:
                string raw = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
                if (value.ValueKind == JsonValueKind.Number && PrivacyRedactor.IsSensitiveNumber(raw))
                    throw new InvalidDataException("诊断 JSON 的敏感数字未通过二次检查。");
                RejectSecrets(raw);
                if (value.ValueKind == JsonValueKind.String)
                    valueFragments.Add(raw);
                break;
        }
    }

    void RejectJoinedSecrets(IReadOnlyList<string> fragments)
    {
        // Detect identifiers broken between adjacent JSON strings or separate log lines.
        // Reset the window at a canonical mask, which denotes a deliberately removed value.
        var window = new StringBuilder(512);
        foreach (string fragment in fragments)
        {
            string[] pieces = fragment.Split(PrivacyRedactor.Mask, StringSplitOptions.None);
            for (int index = 0; index < pieces.Length; index++)
            {
                if (index > 0) window.Clear();
                string piece = pieces[index].Trim();
                if (window.Length > 0)
                {
                    window.Append(piece.AsSpan(0, Math.Min(piece.Length, 256)));
                    RejectSecrets(window.ToString());
                    if (piece.Length > 256) window.Clear();
                }
                if (window.Length == 0) window.Append(piece.AsSpan(Math.Max(0, piece.Length - 256)));
                else if (window.Length > 256) window.Remove(0, window.Length - 256);
            }
        }
    }

    byte[] CheckPlaintext(string text)
    {
        RejectSecrets(text);
        try
        {
            var bytes = Utf8.GetBytes(text);
            if (bytes.Length > MaximumBundleBytes) throw new InvalidDataException("诊断文本超过导出上限。");
            return bytes;
        }
        catch (EncoderFallbackException error) { throw new InvalidDataException("诊断文字编码无效。", error); }
    }

    void RejectSecrets(string text)
    {
        if (redactor.ContainsSensitive(text))
            throw new InvalidDataException("诊断二次检查发现疑似未脱敏内容，导出已阻断。");
    }

    string RedactAndCompareRepresentations(string original)
    {
        string result = redactor.Redact(original);
        if (redactor.ChangesAcrossEscapedForms(original, result))
            throw new InvalidDataException("诊断内容的不同编码表示无法一致脱敏，导出已阻断。");
        return result;
    }

    void VerifyFinalArchive(Stream stream, List<Member> expected)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count != expected.Count)
            throw new InvalidDataException("最终诊断包文件清单不一致。");
        for (int i = 0; i < expected.Count; i++)
        {
            var member = expected[i];
            var entry = archive.Entries[i];
            if (entry.FullName != member.Name || entry.Length != member.Bytes.Length)
                throw new InvalidDataException("最终诊断包成员名或长度不一致。");
            using var contents = entry.Open();
            var bytes = new byte[member.Bytes.Length];
            contents.ReadExactly(bytes);
            if (contents.ReadByte() >= 0 || !bytes.AsSpan().SequenceEqual(member.Bytes))
                throw new InvalidDataException("最终诊断包成员内容不一致。");
            if (member.Json) CheckJson(bytes);
            else RejectSecrets(Utf8.GetString(bytes));
            if (member.Name == "manifest.json") VerifyManifest(bytes, expected);
        }
    }

    static void VerifyManifest(byte[] bytes, List<Member> expected)
    {
        using var document = JsonDocument.Parse(bytes, JsonOptions);
        var root = document.RootElement;
        if (!root.TryGetProperty("schema", out var schema) || schema.GetString() != "cheatl.diagnostics/1"
            || !root.TryGetProperty("payloads", out var rows) || rows.GetArrayLength() != expected.Count - 1)
            throw new InvalidDataException("脱敏后的诊断清单结构不一致。");
        int index = 0;
        foreach (var row in rows.EnumerateArray())
        {
            var member = expected[index++];
            if (!row.TryGetProperty("name", out var name) || name.GetString() != member.Name
                || !row.TryGetProperty("bytes", out var length) || !length.TryGetInt32(out int size) || size != member.Bytes.Length
                || !row.TryGetProperty("sha256", out var hash) || hash.GetString() != Convert.ToHexString(SHA256.HashData(member.Bytes)))
                throw new InvalidDataException("脱敏后的诊断清单成员名或摘要不一致。");
        }
    }
}
