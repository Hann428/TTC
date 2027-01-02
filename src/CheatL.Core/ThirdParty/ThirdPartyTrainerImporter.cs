using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace CheatL.Core.ThirdParty;

/// <summary>
/// Strictly read-only static importer for third-party cheat tables (.CT), Cheat L profiles (.cheatl.json),
/// and unpacked third-party Windows trainer executables (e.g., FLiNG plaintext-AOB PE files).
/// NEVER executes or injects any third-party binary.
/// </summary>
public static class ThirdPartyTrainerImporter
{
    static readonly string[] KnownPackerSections =
    [
        ".vmp", "vmp0", "vmp1", "vmp2", ".themida", ".enigma", "enigma",
        "upx0", "upx1", "upx2", ".aspack", ".adata", ".petite", ".mpress",
        ".obsidium", ".nsp0", ".nsp1", ".yP", ".perplex", ".winlice"
    ];

    static readonly Regex AobStringRx = new(@"(?:[0-9A-Fa-f]{2}|\?{1,2})(?:\s+(?:[0-9A-Fa-f]{2}|\?{1,2})){5,48}", RegexOptions.Compiled);
    static readonly Regex TrainerOptionLabelRx = new(@"^(?:Num\s*[0-9/\*\-\+\.]|F[1-9]|F1[0-2]|Ctrl\+|Alt\+|Shift\+|数字键\s*[0-9/\*\-\+\.])\s*[-–—:：]\s*.{2,160}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex InlineHtmlTagRx = new(@"<[^>]+>", RegexOptions.Compiled);

    public static ThirdPartyImportReport ImportPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("路径不能为空。", nameof(path));

        if (Directory.Exists(path))
            return ImportDirectory(path);

        if (!File.Exists(path))
            throw new FileNotFoundException("找不到指定文件或目录。", path);
        CheatL.Core.SaveFiles.SavePaths.CheckLinks(path);

        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".ct") return ImportCheatTable(path);
        if (path.EndsWith(".cheatl.json", StringComparison.OrdinalIgnoreCase) || ext == ".json")
            return ImportCheatLJson(path);
        if (ext == ".exe") return ImportUnpackedPeTrainer(path);

        return new ThirdPartyImportReport(
            path,
            "未知格式",
            false,
            "",
            [],
            $"不支持的文件格式：{Path.GetFileName(path)}（支持 .CT、.exe 静态解析、.cheatl.json 或目录）。");
    }

    public static ThirdPartyImportReport ImportDirectory(string directoryPath)
    {
        var allEntries = new List<ThirdPartyTrainerEntry>();
        var notes = new List<string>();
        int ctCount = 0, exeCount = 0, packedCount = 0, jsonCount = 0;

        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };
        var files = Directory.EnumerateFiles(directoryPath, "*.*", enumOpts)
            .Where(f =>
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is ".ct" or ".exe") return true;
                return f.EndsWith(".cheatl.json", StringComparison.OrdinalIgnoreCase);
            })
            .Take(64)
            .ToArray();

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            string nameLow = Path.GetFileName(file).ToLowerInvariant();
            if (nameLow.Contains("unins") || nameLow.Contains("setup") || nameLow.Contains("redist"))
                continue;

            try
            {
                var sub = ImportPath(file);
                if (sub.IsPackedOrProtected)
                {
                    packedCount++;
                    notes.Add($"{Path.GetFileName(file)}: {sub.ProtectionReason}");
                }
                else if (sub.Entries.Count > 0)
                {
                    foreach (var ent in sub.Entries)
                    {
                        string uniqueId = ent.Id;
                        int dup = 2;
                        while (!seenIds.Add(uniqueId))
                            uniqueId = $"{ent.Id}#{dup++}";
                        allEntries.Add(uniqueId == ent.Id ? ent : ent with { Id = uniqueId });
                    }
                    if (sub.DetectedFormat == "CT") ctCount++;
                    else if (sub.DetectedFormat == "FLiNG/PE") exeCount++;
                    else jsonCount++;
                }
            }
            catch
            {
                // Skip unreadable/corrupt third-party files gracefully
            }
        }

        int executableCount = allEntries.Count(e => e.CanExecute);
        string packedNote = packedCount > 0 ? $"；另有 {packedCount} 个加壳/受保护程序已跳过（未执行）" : "";
        string summary = allEntries.Count > 0
            ? $"从目录导入 {allEntries.Count} 项（可实机启用 {executableCount} 项 · CT:{ctCount} / PE:{exeCount} / JSON:{jsonCount}{packedNote}）"
            : packedCount > 0
                ? $"目录中检测到 {packedCount} 个加壳/受保护修改器，不支持静态解析（未执行任何外部程序）。"
                : "目录中未找到可静态解析的 .CT / 非加壳修改器 .exe / .cheatl.json 条目。";

        return new ThirdPartyImportReport(
            directoryPath,
            "Directory",
            allEntries.Count == 0 && packedCount > 0,
            string.Join(" | ", notes.Take(3)),
            allEntries,
            summary);
    }

    const long MaxImportCtBytes = 16 * 1024 * 1024;

    public static ThirdPartyImportReport ImportCheatTable(string ctPath)
    {
        string fileName = Path.GetFileName(ctPath);
        XDocument doc;
        try
        {
            CheatL.Core.SaveFiles.SavePaths.CheckLinks(ctPath);
            var info = new FileInfo(ctPath);
            if (!info.Exists || info.Length == 0)
                return new(ctPath, "CT", false, "", [], $"{fileName} 不存在或为空。");
            if (info.Length > MaxImportCtBytes)
                return new(ctPath, "CT", false, "", [], $"{fileName} 超过只读 CT 上限（16 MiB），已拒绝载入。");
            // Reject non-XML packed/protected CT headers (e.g. CHEA trainer wrappers) cleanly before XML parsing.
            using (var probeFs = new FileStream(ctPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                byte[] magic = new byte[8];
                int got = probeFs.Read(magic, 0, magic.Length);
                if (got >= 4 && magic[0] == (byte)'C' && magic[1] == (byte)'H' && magic[2] == (byte)'E' && magic[3] == (byte)'A')
                {
                    return new(ctPath, "CT", true, "封装/加密 .CT（CHEA 头），已拒绝解包。", [],
                        $"{fileName} 为封装/加密 .CT 格式（CHEA 头），按安全策略已拒绝解包。");
                }
            }
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 32 * 1024 * 1024,
                MaxCharactersFromEntities = 1024,
                CheckCharacters = false
            };
            using var fs = new FileStream(ctPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = XmlReader.Create(fs, settings);
            doc = XDocument.Load(reader);
        }
        catch (Exception ex)
        {
            return new ThirdPartyImportReport(
                ctPath,
                "CT",
                false,
                "",
                [],
                $"{fileName} 不是有效的 Cheat Engine XML 表或包含禁止的 DTD 实体（{ex.Message}）。");
        }

        if (doc.Root == null || !doc.Root.Name.LocalName.Equals("CheatTable", StringComparison.Ordinal))
        {
            return new ThirdPartyImportReport(ctPath, "CT", false, "", [],
                $"{fileName} 根元素不是 CheatTable，已拒绝载入。");
        }

        bool hasTableLua = !string.IsNullOrWhiteSpace(doc.Root.Element("LuaScript")?.Value);
        bool hasEmbeddedFiles = doc.Root.Element("Files")?.HasElements == true;

        // Pass 1: index all DropDownList definitions by description so DropDownListLink can resolve unambiguously.
        var dropDownByDesc = new Dictionary<string, IReadOnlyList<CtDropDownOption>?>(StringComparer.OrdinalIgnoreCase);
        void IndexDropDowns(XElement? parent, int depth)
        {
            if (parent == null || depth > 32) return;
            foreach (var ce in parent.Elements("CheatEntry"))
            {
                string d = (ce.Element("Description")?.Value ?? "").Trim().Trim('"');
                var ddl = ce.Element("DropDownList");
                if (ddl != null && !string.IsNullOrWhiteSpace(d))
                {
                    var parsedOpts = ParseCtDropDownList(ddl.Value);
                    if (parsedOpts.Count > 0)
                    {
                        if (!dropDownByDesc.TryAdd(d, parsedOpts))
                            dropDownByDesc[d] = null; // Ambiguous duplicate description -> drop safely per CE spec
                    }
                }
                IndexDropDowns(ce.Element("CheatEntries"), depth + 1);
            }
        }
        IndexDropDowns(doc.Root.Element("CheatEntries"), 0);

        var entries = new List<ThirdPartyTrainerEntry>();
        int seq = 0;

        void Walk(XElement? parent, string groupName, int depth, string parentMod, ulong parentStaticOff, bool hasParentBase)
        {
            if (parent == null || depth > 32 || entries.Count >= 50_000) return;
            foreach (var ce in parent.Elements("CheatEntry"))
            {
                if (entries.Count >= 50_000) break;
                string desc = (ce.Element("Description")?.Value ?? "").Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(desc)) desc = $"CT条目 #{seq + 1}";

                string varType = (ce.Element("VariableType")?.Value ?? "").Trim();
                string addressText = (ce.Element("Address")?.Value ?? "").Trim();
                string scriptText = ce.Element("AssemblerScript")?.Value ?? "";
                var childEntries = ce.Element("CheatEntries");

                bool isGroupHeader = ce.Element("GroupHeader")?.Value?.Trim() == "1"
                    || (string.IsNullOrEmpty(varType) && string.IsNullOrEmpty(addressText) && string.IsNullOrEmpty(scriptText) && childEntries != null);

                string nextParentMod = parentMod;
                ulong nextParentOff = parentStaticOff;
                bool nextHasParentBase = hasParentBase;
                if (!string.IsNullOrWhiteSpace(addressText) && TryParseAddressExpression(addressText, out string grpMod, out ulong grpOff))
                {
                    nextParentMod = grpMod;
                    nextParentOff = grpOff;
                    nextHasParentBase = true;
                }

                if (isGroupHeader)
                {
                    Walk(childEntries, desc, depth + 1, nextParentMod, nextParentOff, nextHasParentBase);
                    continue;
                }

                string group = string.IsNullOrWhiteSpace(groupName) ? "三方载入 · CT" : $"三方 · {groupName}";
                string id = $"tp:ct:{fileName}:{++seq}";

                IReadOnlyList<CtDropDownOption>? dropDown = null;
                if (ce.Element("DropDownList") is { } ddlEl)
                {
                    var opts = ParseCtDropDownList(ddlEl.Value);
                    if (opts.Count > 0) dropDown = opts;
                }
                else if (ce.Element("DropDownListLink") is { } linkEl)
                {
                    string linkTarget = linkEl.Value.Trim().Trim('"');
                    if (dropDownByDesc.TryGetValue(linkTarget, out var linked) && linked != null)
                        dropDown = linked;
                }

                if (varType.Equals("Auto Assembler Script", StringComparison.OrdinalIgnoreCase)
                    || !string.IsNullOrWhiteSpace(scriptText))
                {
                    var parsed = AutoAssemblerCompiler.ParseScript(scriptText);
                    entries.Add(new ThirdPartyTrainerEntry(
                        Id: id,
                        Name: desc,
                        Group: group,
                        Kind: parsed.IsSupported ? ThirdPartyEntryKind.AutoAssemblerScript : ThirdPartyEntryKind.ReadOnlyReference,
                        SourceFile: ctPath,
                        SourceFormat: "CT",
                        ModuleName: parsed.AobModule ?? "",
                        AobPattern: parsed.AobPattern ?? "",
                        PatchOffset: parsed.PatchOffset,
                        PatchBytes: parsed.PureInPlaceEnableBytes,
                        ExpectedOriginalBytes: parsed.DisableRestoreBytes,
                        AssemblerScript: scriptText,
                        CanExecute: parsed.IsSupported,
                        StatusNote: parsed.Reason,
                        Tier: parsed.Tier,
                        DropDownOptions: dropDown));
                }
                else if (!string.IsNullOrWhiteSpace(addressText))
                {
                    bool typeSupported = TryParseCtNumberKind(varType, out var kind);
                    bool hasLocator = TryParseAddressExpression(addressText, out string modName, out ulong staticOff);
                    if (!hasLocator && hasParentBase && (addressText.StartsWith('+') || addressText.StartsWith('-'))
                        && TryParseHexLong(addressText, out long relDelta))
                    {
                        long combined = unchecked((long)parentStaticOff + relDelta);
                        if (combined >= 0)
                        {
                            modName = parentMod;
                            staticOff = (ulong)combined;
                            hasLocator = true;
                        }
                    }
                    var offsetsElem = ce.Element("Offsets");
                    long[]? ptrOffsets = null;
                    bool offsetsValid = true;
                    if (offsetsElem != null)
                    {
                        // CE XML stores multi-level offsets from innermost (last deref) to outermost (first deref) — reverse them!
                        // Non-hex offsets are evaluated as Lua expressions by CE -> strictly reject to Tier 3!
                        var parsedOffs = new List<long>();
                        foreach (var o in offsetsElem.Elements("Offset"))
                        {
                            if (!TryParseHexLong(o.Value.Trim(), out long v))
                            {
                                offsetsValid = false;
                                break;
                            }
                            parsedOffs.Add(v);
                        }
                        if (offsetsValid && parsedOffs.Count > 0)
                        {
                            parsedOffs.Reverse();
                            ptrOffsets = parsedOffs.ToArray();
                        }
                    }

                    bool canExec = hasLocator && typeSupported && offsetsValid;
                    CtImportTier tier = canExec ? CtImportTier.Tier1Static : CtImportTier.Tier3Blocked;
                    string ddNote = dropDown is { Count: > 0 } ? $" · 含 {dropDown.Count} 项下拉枚举" : "";
                    string note = !typeSupported
                        ? $"变量类型 {varType} 暂不支持直接标量读写（Tier 3）"
                        : !offsetsValid
                            ? "指针偏移含非十六进制/潜在 Lua 表达式，已拦截（Tier 3）"
                            : !hasLocator
                                ? "地址表达式暂不支持静态解析（Tier 3）"
                                : (ptrOffsets is { Length: > 0 } ? $"Tier 1 静态指针链 ({ptrOffsets.Length} 级偏移){ddNote}" : $"Tier 1 静态地址偏移{ddNote}");
                    entries.Add(new ThirdPartyTrainerEntry(
                        Id: id,
                        Name: desc,
                        Group: group,
                        Kind: canExec ? ThirdPartyEntryKind.PointerValue : ThirdPartyEntryKind.ReadOnlyReference,
                        SourceFile: ctPath,
                        SourceFormat: "CT",
                        ModuleName: hasLocator ? modName : "",
                        StaticOffset: hasLocator ? staticOff : 0,
                        PointerOffsets: canExec ? ptrOffsets : null,
                        ValueKind: kind,
                        CanExecute: canExec,
                        StatusNote: note,
                        Tier: tier,
                        DropDownOptions: dropDown));
                }

                if (childEntries != null)
                    Walk(childEntries, desc, depth + 1, nextParentMod, nextParentOff, nextHasParentBase);
            }
        }

        try
        {
            Walk(doc.Root.Element("CheatEntries"), "", 0, "", 0, false);
        }
        catch (Exception ex)
        {
            return new ThirdPartyImportReport(
                ctPath,
                "CT",
                false,
                "",
                entries,
                $"{fileName} 解析条目时出现异常（{ex.Message}），已返回已解析的 {entries.Count} 项。");
        }
        int exec = entries.Count(e => e.CanExecute);
        int t1 = entries.Count(e => e.Tier == CtImportTier.Tier1Static);
        int t2 = entries.Count(e => e.Tier == CtImportTier.Tier2InPlacePatch);
        string secNote = (hasTableLua, hasEmbeddedFiles) switch
        {
            (true, true) => " · 已忽略表级 LuaScript 与内嵌文件（绝不执行）",
            (true, false) => " · 已忽略表级 LuaScript（绝不执行）",
            (false, true) => " · 已忽略内嵌文件（绝不解包）",
            _ => ""
        };
        return new ThirdPartyImportReport(
            ctPath,
            "CT",
            false,
            "",
            entries,
            $"已解析 {fileName}：共 {entries.Count} 项（可实机启用 {exec} 项 · Tier1 静态 {t1} / Tier2 原地补丁 {t2}{secNote}）。");
    }

    static IReadOnlyList<CtDropDownOption> ParseCtDropDownList(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var list = new List<CtDropDownOption>();
        foreach (string line in raw.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            int colon = trimmed.IndexOf(':');
            if (colon <= 0 || colon >= trimmed.Length - 1) continue;
            string val = trimmed[..colon].Trim();
            string desc = trimmed[(colon + 1)..].Trim();
            if (val.Length > 0 && desc.Length > 0 && list.Count < 1024)
                list.Add(new CtDropDownOption(val, desc));
        }
        return list;
    }

    const long MaxImportJsonBytes = 16 * 1024 * 1024;
    const long MaxImportPeBytes = 64 * 1024 * 1024;

    public static ThirdPartyImportReport ImportCheatLJson(string jsonPath)
    {
        var entries = new List<ThirdPartyTrainerEntry>();
        string fileName = Path.GetFileName(jsonPath);
        try
        {
            CheatL.Core.SaveFiles.SavePaths.CheckLinks(jsonPath);
            var info = new FileInfo(jsonPath);
            if (!info.Exists || info.Length == 0)
                return new(jsonPath, "CheatL", false, "", [], $"{fileName} 不存在或为空。");
            if (info.Length > MaxImportJsonBytes)
                return new(jsonPath, "CheatL", false, "", [], $"{fileName} 超过只读 JSON 上限（16 MiB），已拒绝载入。");
            using var doc = System.Text.Json.JsonDocument.Parse(
                File.ReadAllText(jsonPath, Encoding.UTF8),
                new System.Text.Json.JsonDocumentOptions { MaxDepth = 32 });
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("entries", out var arr)
                && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                int seq = 0;
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                    string name = item.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String
                        ? (n.GetString() ?? $"条目 #{seq + 1}") : $"条目 #{seq + 1}";
                    string mod = item.TryGetProperty("module", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String
                        ? (m.GetString() ?? "") : "";
                    ulong off = item.TryGetProperty("offset", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.Number
                        && o.TryGetUInt64(out ulong uv) ? uv : 0;
                    string kindStr = item.TryGetProperty("kind", out var k) && k.ValueKind == System.Text.Json.JsonValueKind.String
                        ? (k.GetString() ?? "Int32") : "Int32";
                    if (!Enum.TryParse<NumberKind>(kindStr, true, out var nk) || !Enum.IsDefined(nk)) nk = NumberKind.Int32;
                    bool hasStaticModOffset = !string.IsNullOrWhiteSpace(mod) && off > 0;
                    entries.Add(new ThirdPartyTrainerEntry(
                        Id: $"tp:json:{fileName}:{++seq}",
                        Name: name,
                        Group: "三方载入 · 方案",
                        Kind: ThirdPartyEntryKind.PointerValue,
                        SourceFile: jsonPath,
                        SourceFormat: "CheatL",
                        ModuleName: mod,
                        StaticOffset: off,
                        ValueKind: nk,
                        CanExecute: hasStaticModOffset,
                        StatusNote: hasStaticModOffset ? "静态模块偏移" : "仅会话地址"));
                }
            }
        }
        catch (Exception ex)
        {
            return new(jsonPath, "CheatL", false, "", [], $"JSON 解析失败：{ex.Message}");
        }

        return new(jsonPath, "CheatL", false, "", entries, $"已载入 {fileName}：{entries.Count} 项。");
    }

    /// <summary>
    /// Strictly read-only static inspection of a Windows PE third-party trainer executable.
    /// Detects VMP/Themida/UPX/high-entropy packers and fails closed without ever running the binary.
    /// For unpacked trainers (e.g., FLiNG), extracts plaintext option labels, AOB patterns, and any embedded AA/patch bytes.
    /// </summary>
    public static ThirdPartyImportReport ImportUnpackedPeTrainer(string exePath)
    {
        string fileName = Path.GetFileName(exePath);
        try { CheatL.Core.SaveFiles.SavePaths.CheckLinks(exePath); }
        catch (Exception ex) { return new(exePath, "PE", false, "", [], $"{fileName} 路径校验未通过：{ex.Message}"); }
        var info = new FileInfo(exePath);
        if (!info.Exists || info.Length < 0x100)
            return new(exePath, "PE", false, "", [], $"{fileName} 不是有效的 Windows PE 可执行文件。");
        if (info.Length > MaxImportPeBytes)
            return new(exePath, "PE", false, "", [], $"{fileName} 超过静态 PE 解析上限（64 MiB），未读入也未执行。");

        byte[] raw = File.ReadAllBytes(exePath);
        if (raw.Length < 0x100 || raw[0] != (byte)'M' || raw[1] != (byte)'Z')
            return new(exePath, "PE", false, "", [], $"{fileName} 不是有效的 Windows PE 可执行文件。");

        using var ms = new MemoryStream(raw, writable: false);
        using var pe = new PEReader(ms);
        System.Collections.Immutable.ImmutableArray<SectionHeader> sections;
        try
        {
            sections = pe.PEHeaders.SectionHeaders;
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidDataException or IOException)
        {
            return new(exePath, "PE", false, "", [], $"{fileName} 的 PE 文件头已损坏或格式不受支持（{ex.Message}）。");
        }

        // 1. Packer / protector check (fail-closed)
        foreach (var sec in sections)
        {
            string sName = sec.Name.TrimEnd('\0').ToLowerInvariant();
            foreach (string bad in KnownPackerSections)
            {
                if (sName.Contains(bad, StringComparison.Ordinal))
                {
                    string reason = $"检测到保护/加壳区段 {sec.Name.TrimEnd('\0')}，不支持静态解析（未执行该程序）。";
                    return new(exePath, "FLiNG/PE", true, reason, [], $"{fileName}: {reason}");
                }
            }
            if ((sec.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0
                && sec.SizeOfRawData >= 4096
                && sec.PointerToRawData > 0
                && (long)sec.PointerToRawData + sec.SizeOfRawData <= raw.Length)
            {
                double entropy = ComputeShannonEntropy(raw.AsSpan(sec.PointerToRawData, Math.Min(sec.SizeOfRawData, 262144)));
                if (entropy > 7.35)
                {
                    string reason = $"代码段 {sec.Name.TrimEnd('\0')} 熵值 {entropy:F2}（疑似加壳/加密），不支持静态解析（未执行该程序）。";
                    return new(exePath, "FLiNG/PE", true, reason, [], $"{fileName}: {reason}");
                }
            }
        }

        // 1b. FLiNG / structured multi-line UTF-16LE + .text option-dispatch analyzer (1-to-1 clean options)
        try
        {
            if (FlingPeTrainerAnalyzer.TryAnalyze(raw, pe, exePath, fileName) is { } flingReport)
                return flingReport;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidDataException or BadImageFormatException or OverflowException)
        {
            // Fall through safely to generic string/AOB extraction on malformed PE tables
        }

        // 2. Generic fallback: scan read-only data / resource sections for plaintext strings (ASCII + UTF-16LE)
        var foundStrings = new List<(int FileOffset, string Text)>();
        foreach (var sec in sections)
        {
            if (sec.SizeOfRawData <= 0 || sec.PointerToRawData <= 0 || (long)sec.PointerToRawData + sec.SizeOfRawData > raw.Length)
                continue;
            // Inspect .rdata, .data, .rsrc, or non-executable sections (plus small .text pools if needed)
            var slice = raw.AsSpan(sec.PointerToRawData, sec.SizeOfRawData);
            ExtractAsciiStrings(slice, sec.PointerToRawData, foundStrings);
            ExtractUtf16Strings(slice, sec.PointerToRawData, foundStrings);
        }

        foundStrings.Sort(static (a, b) => a.FileOffset.CompareTo(b.FileOffset));

        var labels = new List<(int StartOffset, int EndOffset, string Label)>();
        var aobs = new List<(int Offset, string Pattern, string FullLine)>();
        var aaScripts = new List<(int Offset, string Script)>();
        var seenAobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (off, text) in foundStrings)
        {
            if (text.Contains("[ENABLE]", StringComparison.OrdinalIgnoreCase)
                && (text.Contains("aobscan", StringComparison.OrdinalIgnoreCase) || text.Contains("db ", StringComparison.OrdinalIgnoreCase)))
            {
                aaScripts.Add((off, text));
                continue;
            }

            if (TrainerOptionLabelRx.IsMatch(text))
            {
                labels.Add((off, off + text.Length, text.Trim()));
                continue;
            }

            var aobMatch = AobStringRx.Match(text);
            if (aobMatch.Success)
            {
                string pat = NormalizeAobString(aobMatch.Value);
                if (AutoAssemblerCompiler.TryParseAobPattern(pat, out var parsed)
                    && parsed!.Bytes.Length >= 6
                    && seenAobs.Add(pat))
                {
                    aobs.Add((off, pat, text));
                }
            }
        }

        var entries = new List<ThirdPartyTrainerEntry>();
        int seq = 0;

        // First emit any embedded full AA scripts found verbatim in resources/.rdata
        foreach (var (off, script) in aaScripts)
        {
            var parsed = AutoAssemblerCompiler.ParseScript(script);
            string rawLabel = FindNearestLabel(labels, off) ?? $"内嵌 AA 脚本 #{seq + 1}";
            var (label, authorNote) = CleanTrainerOptionLabel(rawLabel);
            string note = string.IsNullOrEmpty(authorNote) ? parsed.Reason : $"{parsed.Reason} · {authorNote}";
            entries.Add(new ThirdPartyTrainerEntry(
                Id: $"tp:pe:{fileName}:{++seq}",
                Name: label,
                Group: $"三方载入 · {Path.GetFileNameWithoutExtension(fileName)}",
                Kind: parsed.IsSupported ? ThirdPartyEntryKind.AutoAssemblerScript : ThirdPartyEntryKind.ReadOnlyReference,
                SourceFile: exePath,
                SourceFormat: "FLiNG/PE",
                ModuleName: parsed.AobModule ?? "",
                AobPattern: parsed.AobPattern ?? "",
                PatchOffset: parsed.PatchOffset,
                ExpectedOriginalBytes: parsed.DisableRestoreBytes,
                AssemblerScript: script,
                CanExecute: parsed.IsSupported,
                StatusNote: note));
        }

        // Next emit extracted plaintext AOB signatures paired with nearby option labels or inline patch directives
        var usedLabelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (off, pat, fullLine) in aobs)
        {
            string? rawLabel = FindNearestLabel(labels, off);
            string cleanLabel;
            string authorNote = "";
            if (rawLabel != null)
            {
                (cleanLabel, authorNote) = CleanTrainerOptionLabel(rawLabel);
                int count = usedLabelCounts.GetValueOrDefault(cleanLabel) + 1;
                usedLabelCounts[cleanLabel] = count;
                if (count > 1) cleanLabel = $"{cleanLabel} (#{count})";
            }
            else
            {
                cleanLabel = $"静态特征码 #{seq + 1}";
            }
            byte[]? explicitPatch = TryExtractInlinePatchBytes(fullLine, pat);
            string baseNote = explicitPatch != null
                ? $"静态解析 AOB + 补丁字节 ({explicitPatch.Length}B)，待目标进程唯一命中验证"
                : "静态提取 AOB 定位点（命中后自动反汇编并应用无损 NOP/拦截补丁）";
            entries.Add(new ThirdPartyTrainerEntry(
                Id: $"tp:pe:{fileName}:{++seq}",
                Name: cleanLabel,
                Group: $"三方载入 · {Path.GetFileNameWithoutExtension(fileName)}",
                Kind: ThirdPartyEntryKind.AobBytePatch,
                SourceFile: exePath,
                SourceFormat: "FLiNG/PE",
                AobPattern: pat,
                PatchBytes: explicitPatch,
                CanExecute: true,
                StatusNote: string.IsNullOrEmpty(authorNote) ? baseNote : $"{baseNote} · {authorNote}"));
        }

        // Emit remaining unmatched option labels honestly as read-only references
        foreach (var (_, _, rawLbl) in labels)
        {
            var (lbl, authorNote) = CleanTrainerOptionLabel(rawLbl);
            if (entries.Any(e => e.Name.Equals(lbl, StringComparison.OrdinalIgnoreCase)))
                continue;
            string note = "仅检出菜单文案，其修改逻辑在宿主编译代码中（待核对/不可静态复刻）";
            if (!string.IsNullOrEmpty(authorNote)) note += $" · {authorNote}";
            entries.Add(new ThirdPartyTrainerEntry(
                Id: $"tp:pe:{fileName}:{++seq}",
                Name: lbl,
                Group: $"三方载入 · {Path.GetFileNameWithoutExtension(fileName)}",
                Kind: ThirdPartyEntryKind.ReadOnlyReference,
                SourceFile: exePath,
                SourceFormat: "FLiNG/PE",
                CanExecute: false,
                StatusNote: note));
        }

        int exec = entries.Count(e => e.CanExecute);
        string summary = entries.Count > 0
            ? $"静态只读解析 {fileName}：检出 {entries.Count} 项（含特征码/脚本 {exec} 项，仅参考 {entries.Count - exec} 项；未执行原程序）。"
            : $"静态只读检查 {fileName} 未发现明文 AOB 或选项字符串（可能是自定义混淆或脚本打包，未执行）。";

        return new ThirdPartyImportReport(exePath, "FLiNG/PE", false, "", entries, summary);
    }

    static (string Title, string AuthorNote) CleanTrainerOptionLabel(string raw)
    {
        string s = InlineHtmlTagRx.Replace(raw, "").Trim();
        string note = "";
        int starIdx = s.IndexOf("**", StringComparison.Ordinal);
        if (starIdx >= 0)
        {
            note = s[(starIdx + 2)..].Trim();
            s = s[..starIdx].Trim();
        }
        int flagIdx = s.IndexOf(" --", StringComparison.Ordinal);
        if (flagIdx >= 0)
            s = s[..flagIdx].Trim();
        return (s.Length > 0 ? s : raw.Trim(), note);
    }

    static string? FindNearestLabel(List<(int StartOffset, int EndOffset, string Label)> labels, int targetOffset)
    {
        string? best = null;
        int bestDist = 65536;
        foreach (var (start, end, lbl) in labels)
        {
            int d = targetOffset >= end ? targetOffset - end
                : targetOffset < start ? start - targetOffset
                : 0;
            // Slightly prefer preceding label when distances are very close
            int score = targetOffset >= start ? d : d + 16;
            if (score < bestDist)
            {
                bestDist = score;
                best = lbl;
            }
        }
        return best;
    }

    static byte[]? TryExtractInlinePatchBytes(string fullLine, string aobPattern)
    {
        // Support conventions like "AOB -> 90 90 90" or "PATCH: 90 90"
        int arrow = fullLine.IndexOf("->", StringComparison.Ordinal);
        if (arrow < 0) arrow = fullLine.IndexOf("PATCH:", StringComparison.OrdinalIgnoreCase);
        if (arrow < 0) return null;
        string tail = fullLine[(arrow + (fullLine[arrow] == '-' ? 2 : 6))..].Trim();
        var tokens = tail.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
        var bytes = new List<byte>();
        foreach (string tok in tokens)
        {
            if (tok.Length == 2 && byte.TryParse(tok, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                bytes.Add(b);
            else break;
        }
        return bytes.Count > 0 ? bytes.ToArray() : null;
    }

    static string NormalizeAobString(string s) =>
        string.Join(' ', s.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(t => t == "?" ? "??" : t.ToUpperInvariant()));

    static void ExtractAsciiStrings(ReadOnlySpan<byte> data, int baseOffset, List<(int Offset, string Text)> output)
    {
        int start = -1;
        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            bool ok = (b >= 0x20 && b <= 0x7E) || b == '\r' || b == '\n' || b == '\t';
            if (ok)
            {
                if (start < 0) start = i;
            }
            else
            {
                if (start >= 0 && i - start >= 8 && i - start <= 4096)
                {
                    string s = Encoding.ASCII.GetString(data.Slice(start, i - start)).Trim();
                    if (s.Length >= 8) output.Add((baseOffset + start, s));
                }
                start = -1;
            }
        }
        if (start >= 0 && data.Length - start >= 8 && data.Length - start <= 4096)
        {
            string s = Encoding.ASCII.GetString(data[start..]).Trim();
            if (s.Length >= 8) output.Add((baseOffset + start, s));
        }
    }

    static void ExtractUtf16Strings(ReadOnlySpan<byte> data, int baseOffset, List<(int Offset, string Text)> output)
    {
        int start = -1;
        int chars = 0;
        for (int i = 0; i + 1 < data.Length; i += 2)
        {
            ushort ch = BitConverter.ToUInt16(data.Slice(i, 2));
            bool ok = (ch >= 0x20 && ch <= 0x7E) || (ch >= 0x4E00 && ch <= 0x9FFF) || ch is '\r' or '\n' or '\t' or 0xFF1A or 0x2013 or 0x2014;
            if (ok)
            {
                if (start < 0) { start = i; chars = 0; }
                chars++;
            }
            else
            {
                if (start >= 0 && chars >= 5 && chars <= 2048)
                {
                    string s = Encoding.Unicode.GetString(data.Slice(start, chars * 2)).Trim();
                    if (s.Length >= 5) output.Add((baseOffset + start, s));
                }
                start = -1;
                chars = 0;
            }
        }
        if (start >= 0 && chars >= 5 && chars <= 2048)
        {
            string s = Encoding.Unicode.GetString(data.Slice(start, chars * 2)).Trim();
            if (s.Length >= 5) output.Add((baseOffset + start, s));
        }
    }

    static double ComputeShannonEntropy(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return 0;
        Span<int> counts = stackalloc int[256];
        foreach (byte b in data) counts[b]++;
        double len = data.Length;
        double entropy = 0;
        for (int i = 0; i < 256; i++)
        {
            if (counts[i] == 0) continue;
            double p = counts[i] / len;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    static bool TryParseCtNumberKind(string varType, out NumberKind kind)
    {
        switch (varType.Trim().ToLowerInvariant())
        {
            case "byte": kind = NumberKind.Byte; return true;
            case "2 bytes": kind = NumberKind.Int16; return true;
            case "" or "4 bytes": kind = NumberKind.Int32; return true;
            case "8 bytes": kind = NumberKind.Int64; return true;
            case "float": kind = NumberKind.Float32; return true;
            case "double": kind = NumberKind.Float64; return true;
            default: kind = NumberKind.Int32; return false;
        }
    }

    static bool TryParseAddressExpression(string expr, out string moduleName, out ulong offset)
    {
        moduleName = "";
        offset = 0;
        string s = expr.Trim();
        int plus;
        if (s.StartsWith('"'))
        {
            int endQuote = s.IndexOf('"', 1);
            if (endQuote <= 1) return false;
            plus = s.IndexOf('+', endQuote + 1);
        }
        else
        {
            plus = s.IndexOf('+');
        }
        if (plus >= 0)
        {
            if (plus == 0) return false;
            string mod = s[..plus].Trim().Trim('"');
            string offPart = s[(plus + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(mod) || !TryParseHexUlong(offPart, out ulong offVal))
                return false;
            moduleName = mod;
            offset = offVal;
            return true;
        }
        if (TryParseHexUlong(s, out ulong direct) && direct != 0)
        {
            offset = direct;
            return true;
        }
        return false;
    }

    static bool TryParseHexUlong(string s, out ulong val)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val);
    }

    static bool TryParseHexLong(string s, out long val)
    {
        val = 0;
        s = s.Trim();
        bool neg = s.StartsWith('-');
        if (neg || s.StartsWith('+')) s = s[1..].Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (s.Length == 0 || s.Length > 16) return false;
        if (!ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong mag)) return false;
        if (neg)
        {
            if (mag == 0x8000_0000_0000_0000UL) { val = long.MinValue; return true; }
            if (mag > (ulong)long.MaxValue) return false;
            val = -(long)mag;
            return true;
        }
        if (mag > (ulong)long.MaxValue) return false;
        val = (long)mag;
        return true;
    }
}
