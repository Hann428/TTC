using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;
using Iced.Intel;

namespace CheatL.Core.ThirdParty;

/// <summary>
/// Strictly read-only, cross-game generic static PE analyzer for FLiNG-style unpacked x64 trainers.
/// Extracts the real multi-line UTF-16LE option menu (preferring Chinese when both CN/EN exist),
/// traces .text RIP-relative LEA xrefs inside option dispatch branches, and pairs each real menu option
/// with its exact version-fallback (PatchTemplate, OriginalTemplate, AobTemplate) triples without ever
/// executing the binary or conflating code-cave shellcode with AOB scan patterns.
/// </summary>
internal static class FlingPeTrainerAnalyzer
{
    static readonly Regex OptionLineRx = new(
        @"^(?<key>(?:Ctrl\+|Alt\+|Shift\+)?(?:数字键\s*[0-9/\*\-\+\.]|Num\s*[0-9/\*\-\+\.]|F1[0-2]|F[1-9]))\s*[-–—:：]\s*(?<rest>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex SlugFlagRx = new(@"\s--(?<slug>[A-Za-z0-9_\-]+)\b", RegexOptions.Compiled);
    static readonly Regex InlineHtmlTagRx = new(@"<[^>]+>", RegexOptions.Compiled);
    static readonly Regex InputDefaultRx = new(@"<input\b[^>]*\bdefault\s*=\s*[""']?(?<val>[^""'\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));
    static readonly Regex OptionIdTokenRx = new(@"^(?:[0-9]{1,2}(?:\.[0-9]{1,2})?|[CAF][0-9]{1,2}|--?[A-Za-z][A-Za-z0-9_\-]{1,40})$", RegexOptions.Compiled);
    static readonly Regex CaveNameRx = new(@"^_{0,5}i[A-Z][A-Za-z0-9_]{2,48}$", RegexOptions.Compiled);

    sealed record MenuOption(
        int Ordinal,
        string CanonicalKey,
        string? Slug,
        string CleanTitle,
        string AuthorNote,
        bool IsInputEditor,
        string InputDefaultValue,
        bool IsChinese);

    sealed record DispatchBranch(
        string OptionKey,
        int BodyStartRva,
        int BodyEndRva);

    public static ThirdPartyImportReport? TryAnalyze(byte[] raw, PEReader pe, string exePath, string fileName)
    {
        var sections = pe.PEHeaders.SectionHeaders;
        SectionHeader rdataSec = default, textSec = default, pdataSec = default;
        bool hasRdata = false, hasText = false, hasPdata = false;

        foreach (var sec in sections)
        {
            string name = sec.Name.TrimEnd('\0');
            if (name.Equals(".rdata", StringComparison.OrdinalIgnoreCase)) { rdataSec = sec; hasRdata = true; }
            else if (name.Equals(".text", StringComparison.OrdinalIgnoreCase)) { textSec = sec; hasText = true; }
            else if (name.Equals(".pdata", StringComparison.OrdinalIgnoreCase)) { pdataSec = sec; hasPdata = true; }
        }
        if (!hasRdata || rdataSec.SizeOfRawData <= 0 || rdataSec.PointerToRawData <= 0 || (long)rdataSec.PointerToRawData + rdataSec.SizeOfRawData > raw.Length)
            return null;

        // 1. Extract FLiNG multi-line UTF-16LE option menu (preferring Chinese over English)
        var menuOptions = ExtractFlingMenuOptions(raw, sections);
        if (menuOptions.Count == 0)
            return null;

        // 2. Map .rdata null-terminated ASCII strings by RVA and extract .text option branch triples + chained-cave inputs
        var rdataStrings = IndexRdataAsciiStrings(raw, rdataSec);
        var patchesByParentKey = new Dictionary<string, List<ThirdPartyAobVariant>>(StringComparer.OrdinalIgnoreCase);
        var caveInputsByKey = new Dictionary<string, List<FlingCaveChainSpec>>(StringComparer.OrdinalIgnoreCase);

        if (hasText && textSec.SizeOfRawData > 0 && textSec.PointerToRawData > 0 && (long)textSec.PointerToRawData + textSec.SizeOfRawData <= raw.Length)
        {
            var funcRanges = hasPdata ? ParsePdataFunctions(raw, pdataSec) : [];
            var branches = ExtractDispatchBranches(raw, textSec, rdataStrings, funcRanges);
            foreach (var branch in branches)
            {
                var (parentKey, subGroup) = SplitParentAndSubGroup(branch.OptionKey);
                var refs = CollectRdataStringsInRange(raw, textSec, branch.BodyStartRva, branch.BodyEndRva, rdataStrings);
                var variants = ExtractExecutableTriples(refs, subGroup);
                if (variants.Count == 0) continue;

                if (!patchesByParentKey.TryGetValue(parentKey, out var list))
                {
                    list = [];
                    patchesByParentKey[parentKey] = list;
                }
                foreach (var v in variants)
                {
                    if (!list.Any(e => e.SubGroup == v.SubGroup && e.AobTemplate.Equals(v.AobTemplate, StringComparison.OrdinalIgnoreCase)))
                        list.Add(v);
                }
            }

            if (funcRanges.Count > 0)
                ExtractChainedCaveInputBindings(raw, textSec, rdataStrings, funcRanges, caveInputsByKey);
        }

        // 3. Pair each real menu option 1-to-1 with its extracted variants or chained-cave input spec (NEVER duplicate options!)
        var entries = new List<ThirdPartyTrainerEntry>(menuOptions.Count);
        string groupName = $"三方载入 · {Path.GetFileNameWithoutExtension(fileName)}";
        int seq = 0;

        foreach (var opt in menuOptions)
        {
            List<ThirdPartyAobVariant>? matched = null;
            if (!string.IsNullOrEmpty(opt.Slug) && patchesByParentKey.TryGetValue(opt.Slug, out var bySlug))
                matched = bySlug;
            else if (patchesByParentKey.TryGetValue(opt.CanonicalKey, out var byKey))
                matched = byKey;

            List<FlingCaveChainSpec>? matchedCaveChains = null;
            if (!string.IsNullOrEmpty(opt.Slug) && caveInputsByKey.TryGetValue(opt.Slug, out var caveBySlug))
                matchedCaveChains = caveBySlug;
            else if (caveInputsByKey.TryGetValue(opt.CanonicalKey, out var caveByKey))
                matchedCaveChains = caveByKey;

            if (matched is { Count: > 0 })
            {
                int subGroups = matched.Select(v => v.SubGroup).Distinct().Count();
                int caveCount = matched.Count(v => v.IsCodeCave);
                int inlineCount = matched.Count - caveCount;
                string modeDesc = caveCount > 0 && inlineCount > 0 ? "内联+跳板"
                    : caveCount > 0 ? "独立跳板" : "内联补丁";
                string note = $"FLiNG 静态解析（{modeDesc} · {subGroups} 处 / {matched.Count} 组版本特征码，命中自动无损还原）";
                if (!string.IsNullOrEmpty(opt.AuthorNote)) note += $" · {opt.AuthorNote}";

                var primary = matched[0];
                entries.Add(new ThirdPartyTrainerEntry(
                    Id: $"tp:fling:{fileName}:{++seq}",
                    Name: opt.CleanTitle,
                    Group: groupName,
                    Kind: ThirdPartyEntryKind.AobBytePatch,
                    SourceFile: exePath,
                    SourceFormat: "FLiNG/PE",
                    AobPattern: NormalizeTemplateForDisplay(primary.AobTemplate),
                    PatchOffset: primary.PatchOffsetInAob,
                    CanExecute: true,
                    StatusNote: note,
                    Variants: matched));
            }
            else if (matchedCaveChains is { Count: > 0 })
            {
                var primaryChain = matchedCaveChains[0];
                string defVal = !string.IsNullOrWhiteSpace(opt.InputDefaultValue) ? opt.InputDefaultValue : "1000";
                string chainWord = primaryChain.Nodes.Count == 1
                    ? "单洞数值槽"
                    : $"{primaryChain.Nodes.Count} 级联锁代码洞重定位";
                string fallbackWord = matchedCaveChains.Count > 1 ? $" · {matchedCaveChains.Count} 套版本链回退" : "";
                string note = $"FLiNG 数值编辑（{chainWord}{fallbackWord} · 槽位 +0x{primaryChain.SlotOffset:X}，支持自定义输入与 100% 无损还原）";
                if (!string.IsNullOrEmpty(opt.AuthorNote)) note += $" · {opt.AuthorNote}";

                var ownerNode = primaryChain.Nodes.FirstOrDefault(n => n.CaveName.Equals(primaryChain.OwnerCaveName, StringComparison.OrdinalIgnoreCase))
                    ?? primaryChain.Nodes[0];
                string primaryAob = ownerNode.Variants.Count > 0 ? NormalizeTemplateForDisplay(ownerNode.Variants[0].AobTemplate) : "";

                entries.Add(new ThirdPartyTrainerEntry(
                    Id: $"tp:fling:{fileName}:{++seq}",
                    Name: opt.CleanTitle,
                    Group: groupName,
                    Kind: ThirdPartyEntryKind.CaveInputValue,
                    SourceFile: exePath,
                    SourceFormat: "FLiNG/PE",
                    ValueKind: primaryChain.ValueKind,
                    DefaultValue: defVal,
                    AobPattern: primaryAob,
                    CanExecute: true,
                    StatusNote: note,
                    CaveInput: new FlingCaveInputSpec(matchedCaveChains, primaryChain.ValueKind, defVal)));
            }
            else
            {
                string reason = opt.IsInputEditor
                    ? "仅参考：此项为 FLiNG 宿主动态指针数值编辑器（未提取到明文代码洞链，建议直接用 TTC 推荐修改或类 CE 扫值）"
                    : opt.CleanTitle.Contains("速度", StringComparison.Ordinal) || opt.CleanTitle.Contains("Speed", StringComparison.OrdinalIgnoreCase)
                        ? "仅参考：此项依赖 FLiNG 宿主变速钩子，不支持静态补丁复刻"
                        : "仅参考：此项依赖宿主复合状态/外部符号定位，暂不支持静态一键复刻";
                if (!string.IsNullOrEmpty(opt.AuthorNote)) reason += $" · {opt.AuthorNote}";

                entries.Add(new ThirdPartyTrainerEntry(
                    Id: $"tp:fling:{fileName}:{++seq}",
                    Name: opt.CleanTitle,
                    Group: groupName,
                    Kind: ThirdPartyEntryKind.ReadOnlyReference,
                    SourceFile: exePath,
                    SourceFormat: "FLiNG/PE",
                    CanExecute: false,
                    StatusNote: reason));
            }
        }

        int execCount = entries.Count(e => e.CanExecute);
        string summary = $"FLiNG 静态只读解析 {fileName}：检出 {entries.Count} 项真实菜单选项（可直接启用 {execCount} 项，仅参考 {entries.Count - execCount} 项；未执行原程序）。";
        return new ThirdPartyImportReport(exePath, "FLiNG/PE", false, "", entries, summary);
    }

    static List<MenuOption> ExtractFlingMenuOptions(byte[] raw, System.Collections.Immutable.ImmutableArray<SectionHeader> sections)
    {
        var blocks = new List<List<MenuOption>>();

        foreach (var sec in sections)
        {
            string name = sec.Name.TrimEnd('\0');
            if (!name.Equals(".rdata", StringComparison.OrdinalIgnoreCase)
                && !name.Equals(".rsrc", StringComparison.OrdinalIgnoreCase))
                continue;
            if (sec.SizeOfRawData <= 0 || sec.PointerToRawData <= 0 || (long)sec.PointerToRawData + sec.SizeOfRawData > raw.Length)
                continue;

            var slice = raw.AsSpan(sec.PointerToRawData, sec.SizeOfRawData);
            // Scan UTF-16LE null-terminated strings (2-byte aligned)
            int i = 0;
            while (i + 2 <= slice.Length)
            {
                int start = i;
                while (i + 2 <= slice.Length && (slice[i] != 0 || slice[i + 1] != 0))
                    i += 2;
                int byteLen = i - start;
                i += 2;

                if (byteLen < 24 || byteLen > 32768) continue;
                string text = Encoding.Unicode.GetString(slice.Slice(start, byteLen));
                if (!text.Contains('\n') || (!text.Contains("数字键", StringComparison.Ordinal) && !text.Contains("Num ", StringComparison.OrdinalIgnoreCase)))
                    continue;

                var parsed = ParseMenuBlock(text);
                if (parsed.Count >= 3)
                    blocks.Add(parsed);
            }
        }

        if (blocks.Count == 0)
            return [];

        // Prefer the Chinese option block with the highest option count; otherwise the largest English block
        var best = blocks
            .OrderByDescending(b => b.Any(o => o.IsChinese) ? 1 : 0)
            .ThenByDescending(b => b.Count)
            .First();
        return best;
    }

    static List<MenuOption> ParseMenuBlock(string text)
    {
        var result = new List<MenuOption>();
        var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int ord = 0;

        foreach (string rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length < 6) continue;
            var m = OptionLineRx.Match(line);
            if (!m.Success) continue;

            string keyRaw = m.Groups["key"].Value.Trim();
            string rest = m.Groups["rest"].Value.Trim();
            bool isInput = rest.Contains("<input", StringComparison.OrdinalIgnoreCase);
            string inputDefault = "";
            if (isInput)
            {
                var defMatch = InputDefaultRx.Match(rest);
                if (defMatch.Success)
                    inputDefault = defMatch.Groups["val"].Value.Trim();
            }

            string? slug = null;
            var slugMatch = SlugFlagRx.Match(rest);
            if (slugMatch.Success)
                slug = slugMatch.Groups["slug"].Value.Trim();

            string authorNote = "";
            int starIdx = rest.IndexOf("**", StringComparison.Ordinal);
            if (starIdx >= 0)
            {
                authorNote = rest[(starIdx + 2)..].Replace("\\n", " ", StringComparison.Ordinal).Trim();
                rest = rest[..starIdx].Trim();
            }
            if (slugMatch.Success)
                rest = SlugFlagRx.Replace(rest, "").Trim();
            rest = InlineHtmlTagRx.Replace(rest, "").Trim();
            if (rest.Length == 0) continue;

            string canonicalKey = NormalizeCanonicalOptionKey(keyRaw);
            string title = $"{keyRaw} - {rest}";
            if (!seenTitles.Add(title)) continue;

            bool isZh = keyRaw.Contains("数字键", StringComparison.Ordinal) || rest.Any(c => c >= 0x4E00 && c <= 0x9FFF);
            result.Add(new MenuOption(++ord, canonicalKey, slug, title, authorNote, isInput, inputDefault, isZh));
        }

        return result;
    }

    static string NormalizeCanonicalOptionKey(string keyRaw)
    {
        string s = keyRaw.Trim();
        string prefix = "";
        if (s.StartsWith("Ctrl+", StringComparison.OrdinalIgnoreCase)) { prefix = "C"; s = s[5..].Trim(); }
        else if (s.StartsWith("Alt+", StringComparison.OrdinalIgnoreCase)) { prefix = "A"; s = s[4..].Trim(); }
        else if (s.StartsWith("Shift+", StringComparison.OrdinalIgnoreCase)) { prefix = "S"; s = s[6..].Trim(); }

        if (s.StartsWith("数字键", StringComparison.Ordinal)) s = s[3..].Trim();
        else if (s.StartsWith("Num", StringComparison.OrdinalIgnoreCase)) s = s[3..].Trim();

        return (prefix + s).ToUpperInvariant();
    }

    static Dictionary<int, string> IndexRdataAsciiStrings(byte[] raw, SectionHeader rdataSec)
    {
        var map = new Dictionary<int, string>(4096);
        int baseRaw = rdataSec.PointerToRawData;
        int baseRva = rdataSec.VirtualAddress;
        int len = rdataSec.SizeOfRawData;
        int start = -1;

        for (int i = 0; i < len; i++)
        {
            byte b = raw[baseRaw + i];
            if (b >= 0x20 && b <= 0x7E)
            {
                if (start < 0) start = i;
            }
            else
            {
                if (b == 0 && start >= 0 && i - start >= 1 && i - start <= 4096)
                {
                    map[baseRva + start] = Encoding.ASCII.GetString(raw, baseRaw + start, i - start);
                }
                start = -1;
            }
        }
        return map;
    }

    static List<(int StartRva, int EndRva)> ParsePdataFunctions(byte[] raw, SectionHeader pdataSec)
    {
        var list = new List<(int, int)>();
        int start = pdataSec.PointerToRawData;
        int minBytes = Math.Min(pdataSec.SizeOfRawData, pdataSec.VirtualSize);
        int count = minBytes / 12;
        if (start <= 0 || count <= 0 || (long)start + (long)count * 12L > raw.Length) return list;

        for (int i = 0; i < count; i++)
        {
            int o = start + i * 12;
            int b = BitConverter.ToInt32(raw, o);
            int e = BitConverter.ToInt32(raw, o + 4);
            if (b > 0 && e > b)
                list.Add((b, e));
        }
        list.Sort(static (a, b) => a.Item1.CompareTo(b.Item1));
        return list;
    }

    static List<DispatchBranch> ExtractDispatchBranches(
        byte[] raw,
        SectionHeader textSec,
        Dictionary<int, string> rdataStrings,
        List<(int StartRva, int EndRva)> funcs)
    {
        int tRaw = textSec.PointerToRawData;
        int tRva = textSec.VirtualAddress;
        int tLen = textSec.SizeOfRawData;

        // First find the function(s) that reference the most hex strings (FLiNG option dispatcher(s))
        var funcHexCounts = new Dictionary<int, int>();
        var rawBranches = new List<(int FuncIdx, string Key, int BodyStart, int JmpTarget)>();

        int FindFuncIndex(int rva)
        {
            int lo = 0, hi = funcs.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (rva < funcs[mid].StartRva) hi = mid - 1;
                else if (rva >= funcs[mid].EndRva) lo = mid + 1;
                else return mid;
            }
            return -1;
        }

        for (int p = 0; p + 24 < tLen; p++)
        {
            int curRva = tRva + p;
            byte b0 = raw[tRaw + p];
            byte b1 = raw[tRaw + p + 1];

            // Track hex-string xrefs per function so we only trust dispatch branches in actual patch functions
            if ((b0 == 0x48 || b0 == 0x4C) && b1 == 0x8D && (raw[tRaw + p + 2] & 0xC7) == 0x05)
            {
                int disp = BitConverter.ToInt32(raw, tRaw + p + 3);
                int tgt = curRva + 7 + disp;
                if (rdataStrings.TryGetValue(tgt, out string? s) && IsFlingHexSequence(s))
                {
                    int fi = FindFuncIndex(curRva);
                    if (fi >= 0) funcHexCounts[fi] = funcHexCounts.GetValueOrDefault(fi) + 1;
                }
            }

            // Pattern A: 0F B6 08 B8 <ascii_digit> 00 00 00 3B C8 0F 85 <rel32>
            if (b0 == 0x0F && b1 == 0xB6 && raw[tRaw + p + 2] == 0x08 && raw[tRaw + p + 3] == 0xB8
                && raw[tRaw + p + 4] is >= (byte)'0' and <= (byte)'9'
                && raw[tRaw + p + 5] == 0 && raw[tRaw + p + 6] == 0 && raw[tRaw + p + 7] == 0
                && raw[tRaw + p + 8] == 0x3B && raw[tRaw + p + 9] == 0xC8
                && raw[tRaw + p + 10] == 0x0F && raw[tRaw + p + 11] == 0x85)
            {
                int rel = BitConverter.ToInt32(raw, tRaw + p + 12);
                int bodyStart = curRva + 16;
                rawBranches.Add((FindFuncIndex(curRva), ((char)raw[tRaw + p + 4]).ToString(), bodyStart, bodyStart + rel));
                continue;
            }

            // Pattern B: 80 38 <ascii_digit> 0F 85 <rel32>
            if (b0 == 0x80 && b1 == 0x38 && raw[tRaw + p + 2] is >= (byte)'0' and <= (byte)'9'
                && raw[tRaw + p + 3] == 0x0F && raw[tRaw + p + 4] == 0x85)
            {
                int rel = BitConverter.ToInt32(raw, tRaw + p + 5);
                int bodyStart = curRva + 9;
                rawBranches.Add((FindFuncIndex(curRva), ((char)raw[tRaw + p + 2]).ToString(), bodyStart, bodyStart + rel));
                continue;
            }

            // Pattern C: lea rdx, [rip+disp32] (option id string) + ... + call + test al, al + je rel32/rel8
            if (b0 == 0x48 && b1 == 0x8D && raw[tRaw + p + 2] == 0x15)
            {
                int disp = BitConverter.ToInt32(raw, tRaw + p + 3);
                int tgt = curRva + 7 + disp;
                if (!rdataStrings.TryGetValue(tgt, out string? keyStr) || !OptionIdTokenRx.IsMatch(keyStr))
                    continue;

                // Look ahead up to 16 bytes for E8 <call> followed by 84 C0 (test al, al) + 0F 84 <rel32> (je)
                for (int q = p + 7; q <= p + 18 && q + 13 < tLen; q++)
                {
                    if (raw[tRaw + q] == 0xE8 && raw[tRaw + q + 5] == 0x84 && raw[tRaw + q + 6] == 0xC0)
                    {
                        if (raw[tRaw + q + 7] == 0x0F && raw[tRaw + q + 8] == 0x84)
                        {
                            int rel = BitConverter.ToInt32(raw, tRaw + q + 9);
                            int bodyStart = tRva + q + 13;
                            rawBranches.Add((FindFuncIndex(curRva), keyStr.TrimStart('-'), bodyStart, bodyStart + rel));
                            break;
                        }
                        if (raw[tRaw + q + 7] == 0x74)
                        {
                            sbyte rel = unchecked((sbyte)raw[tRaw + q + 8]);
                            int bodyStart = tRva + q + 9;
                            rawBranches.Add((FindFuncIndex(curRva), keyStr.TrimStart('-'), bodyStart, bodyStart + rel));
                            break;
                        }
                    }
                }
            }
        }

        // Keep only branches belonging to function(s) that actually reference >= 3 hex strings
        var valid = new List<DispatchBranch>();
        var byFunc = rawBranches
            .Where(b => b.FuncIdx >= 0 && funcHexCounts.GetValueOrDefault(b.FuncIdx) >= 3)
            .GroupBy(b => b.FuncIdx);

        foreach (var grp in byFunc)
        {
            var ordered = grp.OrderBy(b => b.BodyStart).ToArray();
            int funcEnd = funcs[grp.Key].EndRva;
            for (int i = 0; i < ordered.Length; i++)
            {
                var b = ordered[i];
                int nextBranchStart = i + 1 < ordered.Length ? ordered[i + 1].BodyStart : funcEnd;
                int bodyEnd = b.JmpTarget > b.BodyStart && b.JmpTarget <= funcEnd
                    ? Math.Min(b.JmpTarget, nextBranchStart)
                    : nextBranchStart;
                if (bodyEnd > b.BodyStart)
                    valid.Add(new DispatchBranch(b.Key, b.BodyStart, bodyEnd));
            }
        }

        return valid;
    }

    static List<string> CollectRdataStringsInRange(
        byte[] raw,
        SectionHeader textSec,
        int startRva,
        int endRva,
        Dictionary<int, string> rdataStrings)
    {
        var result = new List<string>();
        int tRaw = textSec.PointerToRawData;
        int tRva = textSec.VirtualAddress;
        int s = Math.Max(0, startRva - tRva);
        int e = Math.Min(textSec.SizeOfRawData - 7, endRva - tRva);

        for (int p = s; p < e; p++)
        {
            byte b0 = raw[tRaw + p];
            if ((b0 == 0x48 || b0 == 0x4C) && raw[tRaw + p + 1] == 0x8D && (raw[tRaw + p + 2] & 0xC7) == 0x05)
            {
                int disp = BitConverter.ToInt32(raw, tRaw + p + 3);
                int tgt = tRva + p + 7 + disp;
                if (rdataStrings.TryGetValue(tgt, out string? str))
                    result.Add(str);
            }
        }
        return result;
    }

    static List<ThirdPartyAobVariant> ExtractExecutableTriples(List<string> refs, int subGroup)
    {
        var variants = new List<ThirdPartyAobVariant>();

        // If the branch references an unresolved host external symbol (e.g. aobammoreturnfunction), mark unsafe
        bool branchUsesExternalSymbol = refs.Any(r =>
            r.Contains("aobammoreturnfunction", StringComparison.OrdinalIgnoreCase)
            || r.Contains("operator_minus_equal", StringComparison.OrdinalIgnoreCase));

        // Walk referenced hex strings looking for FLiNG's exact 3-string pattern: (PatchHex, OrigHex, AobPattern)
        // Note: filter to hex-like strings (including s1/s2/*) while keeping order.
        var hexRefs = refs.Where(IsFlingHexSequence).ToArray();
        for (int i = 0; i + 2 < hexRefs.Length; i++)
        {
            string patchStr = hexRefs[i];
            string origStr = hexRefs[i + 1];
            string aobStr = hexRefs[i + 2];

            if (!TryValidateFlingTriple(patchStr, origStr, aobStr, branchUsesExternalSymbol, out int offsetInAob, out bool isCave, out int capWidth))
                continue;

            variants.Add(new ThirdPartyAobVariant(
                AobTemplate: NormalizeTemplate(aobStr),
                OriginalTemplate: NormalizeTemplate(origStr),
                PatchTemplate: NormalizeTemplate(patchStr),
                PatchOffsetInAob: offsetInAob,
                IsCodeCave: isCave,
                SubGroup: subGroup,
                CaptureByteWidth: capWidth));

            i += 2; // consume this triple cleanly
        }

        return variants;
    }

    internal static bool TryValidateFlingTriple(
        string patchStr,
        string origStr,
        string aobStr,
        bool branchUsesExternalSymbol,
        out int offsetInAob,
        out bool isCodeCave) =>
        TryValidateFlingTriple(patchStr, origStr, aobStr, branchUsesExternalSymbol, out offsetInAob, out isCodeCave, out _);

    internal static bool TryValidateFlingTriple(
        string patchStr,
        string origStr,
        string aobStr,
        bool branchUsesExternalSymbol,
        out int offsetInAob,
        out bool isCodeCave,
        out int captureByteWidth)
    {
        offsetInAob = -1;
        isCodeCave = false;
        captureByteWidth = 1;

        var patchToks = SplitTokens(patchStr);
        var origToks = SplitTokens(origStr);
        var aobToks = SplitTokens(aobStr);

        if (origToks.Length < 2 || aobToks.Length < Math.Max(6, origToks.Length))
            return false;
        if (origToks.Any(IsWildcardToken) || patchToks.Any(IsWildcardToken))
            return false;
        if (aobToks.Count(IsHexByteToken) < 5)
            return false;

        int tokenOffsetInAob = FindSubsequenceOffset(aobToks, origToks);
        if (tokenOffsetInAob < 0)
            return false;

        var aobCaps = aobToks.Where(IsCaptureToken).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (patchToks.Where(IsCaptureToken).Any(c => !aobCaps.Contains(c)))
            return false;
        if (origToks.Where(IsCaptureToken).Any(c => !aobCaps.Contains(c)))
            return false;

        if (patchToks.Length == origToks.Length
            && patchToks.Zip(origToks, (a, b) => a.Equals(b, StringComparison.OrdinalIgnoreCase)).All(eq => eq))
            return false;

        bool hasCaptures = origToks.Any(IsCaptureToken) || patchToks.Any(IsCaptureToken);
        int[] candidateWidths = hasCaptures ? [1, 2] : [1];

        foreach (int width in candidateWidths)
        {
            byte[] origExpanded = ExpandTemplateWithDummy(origToks, width);
            byte[] patchExpanded = ExpandTemplateWithDummy(patchToks, width);

            // Compute exact byte offset in AOB when earlier tokens contain capture placeholders
            int byteOff = 0;
            for (int i = 0; i < tokenOffsetInAob; i++)
                byteOff += IsCaptureToken(aobToks[i]) ? width : 1;

            // Case 1: In-place byte patch (same expanded byte length)
            if (patchExpanded.Length == origExpanded.Length)
            {
                if (hasCaptures && !DecodesCleanlyWithIced(origExpanded, allowControlFlow: true))
                    continue;
                offsetInAob = byteOff;
                isCodeCave = false;
                captureByteWidth = width;
                return true;
            }

            // Case 2: Self-contained code cave (expanded patch longer than orig, orig >= 5 bytes)
            if (branchUsesExternalSymbol || patchExpanded.Length < origExpanded.Length || origExpanded.Length < 5)
                continue;

            string normPatch = NormalizeTemplate(patchStr);
            if (normPatch.Contains("7F 00 00", StringComparison.OrdinalIgnoreCase)
                || normPatch.Contains("83 3D", StringComparison.OrdinalIgnoreCase)
                || normPatch.Contains("48 89 3D", StringComparison.OrdinalIgnoreCase)
                || normPatch.Contains("48 89 1D", StringComparison.OrdinalIgnoreCase)
                || normPatch.Contains("48 89 0D", StringComparison.OrdinalIgnoreCase))
                return false;

            if (DecodesCleanlyWithIced(origExpanded, allowControlFlow: true)
                && DecodesCleanlyWithIced(patchExpanded, allowControlFlow: false))
            {
                offsetInAob = byteOff;
                isCodeCave = true;
                captureByteWidth = width;
                return true;
            }
        }

        return false;
    }

    static byte[] ExpandTemplateWithDummy(string[] toks, int captureWidth, byte dummyFirst = 0x10)
    {
        var list = new List<byte>(toks.Length + 4);
        foreach (string tok in toks)
        {
            if (IsHexByteToken(tok))
                list.Add(byte.Parse(tok, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            else
            {
                list.Add(dummyFirst);
                for (int k = 1; k < captureWidth; k++)
                    list.Add(0x01);
            }
        }
        return list.ToArray();
    }

    static bool DecodesCleanlyWithIced(byte[] bytes, bool allowControlFlow)
    {
        if (bytes.Length == 0 || bytes.Length > 256) return false;
        const ulong BaseIp = 0x140000000UL;
        var reader = new ByteArrayCodeReader(bytes);
        var decoder = Iced.Intel.Decoder.Create(64, reader, BaseIp);
        int count = 0;
        while (reader.CanReadByte)
        {
            decoder.Decode(out var instr);
            if (instr.IsInvalid) return false;
            if (!allowControlFlow)
            {
                if (instr.IsIPRelativeMemoryOperand
                    || instr.FlowControl is FlowControl.Call or FlowControl.IndirectCall
                        or FlowControl.IndirectBranch or FlowControl.Return
                        or FlowControl.Interrupt or FlowControl.Exception)
                    return false;
                if (instr.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch)
                {
                    if (instr.Op0Kind is not (OpKind.NearBranch64 or OpKind.NearBranch32 or OpKind.NearBranch16))
                        return false;
                    long targetOff = (long)instr.NearBranchTarget - (long)BaseIp;
                    if (targetOff < 0 || targetOff > bytes.Length) return false;
                }
            }
            count++;
        }
        return count > 0;
    }

    static (string ParentKey, int SubGroup) SplitParentAndSubGroup(string key)
    {
        int dot = key.IndexOf('.');
        if (dot > 0 && int.TryParse(key[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int sub))
            return (key[..dot], sub);
        return (key, 0);
    }

    internal static bool IsFlingHexSequence(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length < 5) return false;
        var toks = SplitTokens(s);
        if (toks.Length < 2 || toks.Length > 1536) return false;
        int hexCount = 0;
        foreach (string tok in toks)
        {
            if (IsHexByteToken(tok)) hexCount++;
            else if (!IsWildcardToken(tok) && !IsCaptureToken(tok)) return false;
        }
        return hexCount >= 2;
    }

    enum CaveEventKind { RdataString, PlaceholderImm64, OffsetImm, InlineKeyImm, SlotType }
    sealed record CaveFuncEvent(ulong Ip, CaveEventKind Kind, string? Text = null, ulong Num = 0);

    sealed record ExtractedCaveFunc(
        int FuncRva,
        string CaveName,
        string? RelocationParentName,
        List<ThirdPartyAobVariant> Variants,
        List<FlingCaveHelperPayload> Helpers,
        List<(string OptionKey, int SlotOffset, NumberKind ValueKind)> SlotBindings);

    static void ExtractChainedCaveInputBindings(
        byte[] raw,
        SectionHeader textSec,
        Dictionary<int, string> rdataStrings,
        List<(int StartRva, int EndRva)> funcs,
        Dictionary<string, List<FlingCaveChainSpec>> outputByKey)
    {
        var extracted = new List<ExtractedCaveFunc>();
        int tRaw = textSec.PointerToRawData;
        int tRva = textSec.VirtualAddress;
        int tLen = textSec.SizeOfRawData;
        if (tRaw < 0 || tRva < 0 || tLen <= 0 || (long)tRaw + tLen > raw.Length) return;

        foreach (var (fb, fe) in funcs)
        {
            long sizeL = (long)fe - fb;
            if (sizeL < 0x40 || sizeL > int.MaxValue || fb < tRva || (long)(fb - tRva) + sizeL > tLen) continue;
            int size = (int)sizeL;
            long fileOffL = (long)tRaw + (fb - tRva);
            if (fileOffL < 0 || fileOffL + sizeL > raw.Length) continue;

            var events = ScanCaveFunctionEvents(raw, (int)fileOffL, fb, size, rdataStrings);
            if (events.Count < 4) continue;

            // Identify cave setup functions: must reference at least 1 ^_{0,5}i[A-Z]... cave name and >= 3 hex sequences
            string? ownCaveName = null;
            int hexCount = 0;
            foreach (var ev in events)
            {
                if (ev.Kind == CaveEventKind.RdataString && ev.Text is { } s)
                {
                    if (ownCaveName == null && CaveNameRx.IsMatch(s))
                        ownCaveName = s;
                    if (IsFlingHexSequence(s))
                        hexCount++;
                }
            }
            if (ownCaveName == null || hexCount < 3) continue;

            var node = ParseExtractedCaveFunc(fb, ownCaveName, events);
            if (node != null && node.Variants.Count > 0)
                extracted.Add(node);
        }

        if (extracted.Count == 0) return;

        var byName = new Dictionary<string, ExtractedCaveFunc>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in extracted)
            byName.TryAdd(f.CaveName, f);

        // Determine family root for each cave node by walking RelocationParentName
        string ResolveRoot(string caveName)
        {
            string cur = caveName;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cur };
            while (byName.TryGetValue(cur, out var node)
                && !string.IsNullOrEmpty(node.RelocationParentName)
                && byName.ContainsKey(node.RelocationParentName)
                && visited.Add(node.RelocationParentName))
            {
                cur = node.RelocationParentName;
            }
            return cur;
        }

        // Group nodes by family root and sort topologically (root -> anchors -> helpers -> owner -> sibling caves)
        var families = extracted
            .GroupBy(f => ResolveRoot(f.CaveName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var owner in extracted)
        {
            if (owner.SlotBindings.Count == 0) continue;
            string rootName = ResolveRoot(owner.CaveName);
            if (!families.TryGetValue(rootName, out var familyFuncs)) continue;

            var orderedFuncs = SortCaveFamilyTopologically(rootName, familyFuncs);
            int ownerDepth = CountLeadingUnderscores(owner.CaveName);
            var anchorNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in orderedFuncs)
                foreach (var v in f.Variants)
                    if (!string.IsNullOrEmpty(v.AnchorCaveName))
                        anchorNames.Add(v.AnchorCaveName);

            var nodeSpecs = orderedFuncs.Select(f =>
            {
                bool isOptionalSibling = !f.CaveName.Equals(rootName, StringComparison.OrdinalIgnoreCase)
                    && !f.CaveName.Equals(owner.CaveName, StringComparison.OrdinalIgnoreCase)
                    && !anchorNames.Contains(f.CaveName)
                    && f.Helpers.Count == 0
                    && CountLeadingUnderscores(f.CaveName) > ownerDepth;

                return new FlingCaveNodeSpec(
                    CaveName: f.CaveName,
                    RelocationParentCaveName: f.RelocationParentName,
                    Variants: f.Variants,
                    Helpers: f.Helpers.Count > 0 ? f.Helpers : null,
                    IsOptionalSibling: isOptionalSibling);
            }).ToArray();

            foreach (var (optKey, slotOff, valKind) in owner.SlotBindings)
            {
                if (!outputByKey.TryGetValue(optKey, out var chainList))
                {
                    chainList = [];
                    outputByKey[optKey] = chainList;
                }
                var chain = new FlingCaveChainSpec(rootName, nodeSpecs, owner.CaveName, slotOff, valKind);
                if (!chainList.Any(c => c.FamilyRootName.Equals(rootName, StringComparison.OrdinalIgnoreCase)
                    && c.OwnerCaveName.Equals(owner.CaveName, StringComparison.OrdinalIgnoreCase)
                    && c.SlotOffset == slotOff))
                {
                    chainList.Add(chain);
                }
            }
        }
    }

    static List<CaveFuncEvent> ScanCaveFunctionEvents(
        byte[] raw,
        int fileOffset,
        int funcRva,
        int size,
        Dictionary<int, string> rdataStrings)
    {
        var events = new List<CaveFuncEvent>(64);
        var reader = new ByteArrayCodeReader(raw.AsSpan(fileOffset, size).ToArray());
        var decoder = Iced.Intel.Decoder.Create(64, reader, (ulong)funcRva);
        Register imageBaseReg = Register.None;

        while (reader.CanReadByte)
        {
            decoder.Decode(out var ins);
            if (ins.IsInvalid) continue;

            if (ins.Mnemonic == Mnemonic.Lea && ins.IsIPRelativeMemoryOperand && ins.IPRelativeMemoryAddress == 0)
            {
                imageBaseReg = ins.Op0Register;
                continue;
            }

            // 1. .rdata string reference via RIP-relative OR [imageBaseReg + disp32]
            int? targetRva = null;
            if (ins.IsIPRelativeMemoryOperand)
                targetRva = (int)ins.IPRelativeMemoryAddress;
            else if (imageBaseReg != Register.None && ins.MemoryBase == imageBaseReg && ins.MemoryIndex == Register.None && ins.MemoryDisplacement32 > 0)
                targetRva = (int)ins.MemoryDisplacement32;

            if (targetRva is { } rva && rdataStrings.TryGetValue(rva, out string? str) && str.Length >= 1)
            {
                events.Add(new CaveFuncEvent(ins.IP, CaveEventKind.RdataString, Text: str));
                continue;
            }

            // 2. 64-bit usermode placeholder address (0x00007F0000000000 .. 0x00007FFFFFFFFFFF)
            if (ins.Mnemonic == Mnemonic.Mov && ins.Op1Kind == OpKind.Immediate64)
            {
                ulong imm = ins.Immediate64;
                if (imm >= 0x00007F0000000000UL && imm < 0x0000800000000000UL)
                {
                    events.Add(new CaveFuncEvent(ins.IP, CaveEventKind.PlaceholderImm64, Num: imm));
                    continue;
                }
            }

            // 3. Offset immediate: add reg, 0x80..0x4000 or lea reg, [reg + 0x80..0x4000]
            if ((ins.Mnemonic == Mnemonic.Add || ins.Mnemonic == Mnemonic.Lea) && !ins.IsIPRelativeMemoryOperand)
            {
                ulong off = 0;
                if (ins.Mnemonic == Mnemonic.Add && ins.Op0Kind == OpKind.Register && ins.Op0Register != Register.RSP)
                {
                    if (ins.Op1Kind == OpKind.Immediate32to64 && ins.Immediate32to64 >= 0x80 && ins.Immediate32to64 <= 0x4000)
                        off = (ulong)ins.Immediate32to64;
                    else if (ins.Op1Kind == OpKind.Immediate32 && ins.Immediate32 >= 0x80 && ins.Immediate32 <= 0x4000)
                        off = ins.Immediate32;
                }
                else if (ins.Mnemonic == Mnemonic.Lea && ins.Op1Kind == OpKind.Memory
                    && ins.MemoryBase != Register.RSP && ins.MemoryBase != Register.RBP
                    && ins.MemoryBase != Register.None && ins.MemoryIndex == Register.None
                    && ins.MemoryDisplacement64 >= 0x80 && ins.MemoryDisplacement64 <= 0x4000)
                {
                    off = ins.MemoryDisplacement64;
                }

                if (off != 0)
                {
                    events.Add(new CaveFuncEvent(ins.IP, CaveEventKind.OffsetImm, Num: off));
                    continue;
                }
            }

            // 4. Inline 2-char uppercase option key: mov eax/edx/ecx, 0x3143 ("C1"), 0x3141 ("A1"), 0x3146 ("F1")
            // Deliberately exclude single-byte immediates like 0x30 (48-byte struct allocation size) to prevent false positives.
            if (ins.Mnemonic == Mnemonic.Mov && ins.Op0Kind == OpKind.Register && ins.Op1Kind == OpKind.Immediate32)
            {
                uint v = ins.Immediate32;
                if (v >= 0x3041 && v <= 0x5A5A)
                {
                    byte c0 = (byte)(v & 0xFF);
                    byte c1 = (byte)((v >> 8) & 0xFF);
                    byte c2 = (byte)((v >> 16) & 0xFF);
                    byte c3 = (byte)((v >> 24) & 0xFF);
                    if (c2 == 0 && c3 == 0
                        && (c0 is (byte)'C' or (byte)'A' or (byte)'F' or (byte)'S')
                        && (c1 is >= (byte)'0' and <= (byte)'9'))
                    {
                        events.Add(new CaveFuncEvent(ins.IP, CaveEventKind.InlineKeyImm, Text: $"{(char)c0}{(char)c1}"));
                        continue;
                    }
                }
            }

            // 5. Option slot value type: mov dword ptr [reg + 8], 1..4
            if (ins.Mnemonic == Mnemonic.Mov && ins.Op0Kind == OpKind.Memory
                && ins.MemoryBase != Register.RSP && ins.MemoryBase != Register.RBP
                && ins.MemoryIndex == Register.None && ins.MemoryDisplacement64 == 8
                && ins.Op1Kind == OpKind.Immediate32 && ins.Immediate32 is >= 1 and <= 4)
            {
                events.Add(new CaveFuncEvent(ins.IP, CaveEventKind.SlotType, Num: ins.Immediate32));
            }
        }

        return events;
    }

    static ExtractedCaveFunc? ParseExtractedCaveFunc(int funcRva, string ownCaveName, List<CaveFuncEvent> events)
    {
        var variants = new List<ThirdPartyAobVariant>();
        var helpers = new List<FlingCaveHelperPayload>();
        var slotBindings = new List<(string OptionKey, int SlotOffset, NumberKind ValueKind)>();
        var anchorCaves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var otherCaveRefs = new List<string>();
        var consumedHexEventIndices = new HashSet<int>();

        // Index all RdataString events that are hex sequences
        var hexIndices = new List<int>();
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i].Kind == CaveEventKind.RdataString && events[i].Text is { } s && IsFlingHexSequence(s))
                hexIndices.Add(i);
        }

        // 1. Extract (Patch, Orig, Aob) cave triples in order, attaching nearby anchor window & placeholder pages
        int lastVariantEventIndex = -1;
        for (int h = 0; h + 2 < hexIndices.Count; h++)
        {
            int idxPatch = hexIndices[h];
            int idxOrig = hexIndices[h + 1];
            int idxAob = hexIndices[h + 2];

            string patchStr = events[idxPatch].Text!;
            string origStr = events[idxOrig].Text!;
            string aobStr = events[idxAob].Text!;

            if (!TryValidateCaveNodeTriple(patchStr, origStr, aobStr, out int offsetInAob, out int capWidth, out var embeddedPages))
                continue;

            consumedHexEventIndices.Add(idxPatch);
            consumedHexEventIndices.Add(idxOrig);
            consumedHexEventIndices.Add(idxAob);

            // Inspect events between idxAob and the next hex triple (stopping once slot bindings begin)
            int nextBoundary = h + 3 < hexIndices.Count ? hexIndices[h + 3] : events.Count;
            string? anchorCave = null;
            int anchorWindow = 0;
            var pageSet = new HashSet<ulong>(embeddedPages);
            bool sawPlaceholderInVariant = false;

            for (int k = idxAob + 1; k < nextBoundary; k++)
            {
                var ev = events[k];
                if (ev.Kind == CaveEventKind.InlineKeyImm || ev.Kind == CaveEventKind.SlotType)
                    break;
                if (ev.Kind == CaveEventKind.PlaceholderImm64)
                {
                    pageSet.Add(ev.Num & ~0xFFFUL);
                    sawPlaceholderInVariant = true;
                }
                else if (ev.Kind == CaveEventKind.RdataString && ev.Text is { } cname
                    && CaveNameRx.IsMatch(cname)
                    && !cname.Equals(ownCaveName, StringComparison.OrdinalIgnoreCase))
                {
                    // An anchor cave search-range restriction appears BEFORE relocation placeholder and is IMMEDIATELY followed by add reg, 0x100/0x200/... (256-byte aligned window, never struct field offset like +0xF8)
                    bool isAnchor = !sawPlaceholderInVariant
                        && k + 1 < nextBoundary
                        && events[k + 1].Kind == CaveEventKind.OffsetImm
                        && events[k + 1].Num is >= 0x100 and <= 0x4000
                        && (events[k + 1].Num & 0xFFUL) == 0;
                    if (isAnchor)
                    {
                        anchorCave = cname;
                        anchorWindow = (int)events[k + 1].Num;
                        anchorCaves.Add(cname);
                    }
                    else
                    {
                        otherCaveRefs.Add(cname);
                    }
                }
            }

            variants.Add(new ThirdPartyAobVariant(
                AobTemplate: NormalizeTemplate(aobStr),
                OriginalTemplate: NormalizeTemplate(origStr),
                PatchTemplate: NormalizeTemplate(patchStr),
                PatchOffsetInAob: offsetInAob,
                IsCodeCave: true,
                SubGroup: 0,
                CaptureByteWidth: capWidth,
                AnchorCaveName: anchorCave,
                AnchorWindowBytes: anchorWindow,
                PlaceholderPageBases: pageSet.Count > 0 ? pageSet.ToArray() : null));

            lastVariantEventIndex = idxAob;
            h += 2;
        }

        if (variants.Count == 0) return null;

        // 2. Look for standalone helper payloads (unconsumed pure-hex strings >= 64 bytes followed by OffsetImm like +0x300)
        for (int i = 0; i < events.Count; i++)
        {
            if (consumedHexEventIndices.Contains(i)) continue;
            if (events[i].Kind != CaveEventKind.RdataString || events[i].Text is not { } s) continue;
            if (!IsFlingHexSequence(s)) continue;

            var toks = SplitTokens(s);
            if (toks.Length < 64 || !toks.All(IsHexByteToken)) continue;

            for (int k = i + 1; k < Math.Min(events.Count, i + 6); k++)
            {
                if (events[k].Kind == CaveEventKind.OffsetImm && events[k].Num is >= 0x100 and <= 0xE00)
                {
                    byte[] helperBytes = toks.Select(t => byte.Parse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
                    int off = (int)events[k].Num;
                    if (!helpers.Any(x => x.CaveOffset == off))
                        helpers.Add(new FlingCaveHelperPayload(off, helperBytes));
                    break;
                }
            }
        }

        // 3. Determine RelocationParentCaveName (other cave ref NOT only used as anchor, typically last referenced before slots)
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i].Kind == CaveEventKind.RdataString && events[i].Text is { } cname
                && CaveNameRx.IsMatch(cname)
                && !cname.Equals(ownCaveName, StringComparison.OrdinalIgnoreCase)
                && !anchorCaves.Contains(cname))
            {
                otherCaveRefs.Add(cname);
            }
        }
        string? relocParent = otherCaveRefs.Count > 0 ? otherCaveRefs[^1] : null;

        // Back-propagate any trailing PlaceholderImm64 to variants that need relocation if none were caught per-variant
        var trailingPages = events
            .Where(e => e.Kind == CaveEventKind.PlaceholderImm64)
            .Select(e => e.Num & ~0xFFFUL)
            .Distinct()
            .ToArray();
        if (trailingPages.Length > 0)
        {
            for (int i = 0; i < variants.Count; i++)
            {
                if (variants[i].PlaceholderPageBases is not { Count: > 0 })
                {
                    var fromPatch = ExtractPlaceholderPageBases(ExpandTemplateWithDummy(SplitTokens(variants[i].PatchTemplate), variants[i].CaptureByteWidth));
                    var merged = fromPatch.Concat(trailingPages).Distinct().ToArray();
                    if (merged.Length > 0)
                        variants[i] = variants[i] with { PlaceholderPageBases = merged };
                }
            }
        }

        // 4. Extract OptionKey -> (SlotOffset, NumberKind) bindings after the last variant triple
        int scanStart = Math.Max(0, lastVariantEventIndex + 1);
        for (int i = scanStart; i < events.Count; i++)
        {
            string? key = null;
            if (events[i].Kind == CaveEventKind.InlineKeyImm)
            {
                key = events[i].Text;
            }
            else if (events[i].Kind == CaveEventKind.RdataString && events[i].Text is { } s
                && OptionIdTokenRx.IsMatch(s)
                && !CaveNameRx.IsMatch(s)
                && !IsCaptureToken(s))
            {
                key = s.TrimStart('-').ToUpperInvariant();
            }

            if (string.IsNullOrEmpty(key)) continue;

            int slotOff = -1;
            NumberKind valKind = NumberKind.Int32;
            bool sawType = false;
            for (int k = i + 1; k < Math.Min(events.Count, i + 10); k++)
            {
                var ev = events[k];
                if (ev.Kind == CaveEventKind.InlineKeyImm) break;
                if (ev.Kind == CaveEventKind.RdataString && ev.Text is { } nextS
                    && OptionIdTokenRx.IsMatch(nextS) && !CaveNameRx.IsMatch(nextS) && !IsCaptureToken(nextS))
                    break;

                if (slotOff < 0 && ev.Kind == CaveEventKind.OffsetImm && ev.Num is >= 0x100 and <= 0xE00)
                {
                    slotOff = (int)ev.Num;
                }
                else if (ev.Kind == CaveEventKind.SlotType)
                {
                    sawType = true;
                    valKind = ev.Num switch
                    {
                        2 => NumberKind.Float32,
                        3 => NumberKind.Float64,
                        4 => NumberKind.Int64,
                        _ => NumberKind.Int32
                    };
                    if (slotOff >= 0) break;
                }
            }

            if (slotOff >= 0 && sawType && !slotBindings.Any(b => b.OptionKey.Equals(key, StringComparison.OrdinalIgnoreCase)))
                slotBindings.Add((key, slotOff, valKind));
        }

        return new ExtractedCaveFunc(funcRva, ownCaveName, relocParent, variants, helpers, slotBindings);
    }

    internal static bool TryValidateCaveNodeTriple(
        string patchStr,
        string origStr,
        string aobStr,
        out int offsetInAob,
        out int captureByteWidth,
        out ulong[] embeddedPlaceholderPages)
    {
        offsetInAob = -1;
        captureByteWidth = 1;
        embeddedPlaceholderPages = [];

        var patchToks = SplitTokens(patchStr);
        var origToks = SplitTokens(origStr);
        var aobToks = SplitTokens(aobStr);

        if (origToks.Length < 4 || aobToks.Length < Math.Max(6, origToks.Length))
            return false;
        if (origToks.Any(IsWildcardToken) || patchToks.Any(IsWildcardToken))
            return false;
        if (aobToks.Count(IsHexByteToken) < 5)
            return false;

        int tokenOffsetInAob = FindSubsequenceOffset(aobToks, origToks);
        if (tokenOffsetInAob < 0)
            return false;

        var aobCaps = aobToks.Where(IsCaptureToken).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (patchToks.Where(IsCaptureToken).Any(c => !aobCaps.Contains(c)))
            return false;
        if (origToks.Where(IsCaptureToken).Any(c => !aobCaps.Contains(c)))
            return false;

        bool hasCaptures = origToks.Any(IsCaptureToken) || patchToks.Any(IsCaptureToken);
        int[] candidateWidths = hasCaptures ? [1, 2] : [1];
        byte[] dummyFirstBytes = hasCaptures ? [0x10, 0x40] : [0x10];

        foreach (int width in candidateWidths)
        {
            foreach (byte dummyFirst in dummyFirstBytes)
            {
                byte[] origExpanded = ExpandTemplateWithDummy(origToks, width, dummyFirst);
                byte[] patchExpanded = ExpandTemplateWithDummy(patchToks, width, dummyFirst);
                if (origExpanded.Length < 5 || patchExpanded.Length <= origExpanded.Length || patchExpanded.Length > 512)
                    continue;

                int byteOff = 0;
                for (int i = 0; i < tokenOffsetInAob; i++)
                    byteOff += IsCaptureToken(aobToks[i]) ? width : 1;

                if (!DecodesCleanlyWithIced(origExpanded, allowControlFlow: true))
                    continue;
                if (!DecodesCaveShellcodeWithIced(patchExpanded))
                    continue;

                offsetInAob = byteOff;
                captureByteWidth = width;
                embeddedPlaceholderPages = ExtractPlaceholderPageBases(patchExpanded);
                return true;
            }
        }

        return false;
    }

    static bool DecodesCaveShellcodeWithIced(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > 512) return false;
        const ulong BaseIp = 0x140000000UL;
        var reader = new ByteArrayCodeReader(bytes);
        var decoder = Iced.Intel.Decoder.Create(64, reader, BaseIp);
        int count = 0;
        while (reader.CanReadByte)
        {
            decoder.Decode(out var instr);
            if (instr.IsInvalid) return false;
            if (instr.FlowControl is FlowControl.Return or FlowControl.IndirectCall or FlowControl.IndirectBranch
                or FlowControl.Interrupt or FlowControl.Exception)
                return false;
            if (instr.IsIPRelativeMemoryOperand)
            {
                long delta = (long)instr.IPRelativeMemoryAddress - (long)BaseIp;
                if (delta < 0 || delta >= 0x1000) return false;
            }
            if (instr.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch)
            {
                if (instr.Op0Kind is not (OpKind.NearBranch64 or OpKind.NearBranch32 or OpKind.NearBranch16))
                    return false;
                long targetOff = (long)instr.NearBranchTarget - (long)BaseIp;
                if (targetOff < 0 || targetOff > bytes.Length) return false;
            }
            if (instr.FlowControl == FlowControl.Call)
            {
                if (instr.Op0Kind is not (OpKind.NearBranch64 or OpKind.NearBranch32))
                    return false;
                long targetOff = (long)instr.NearBranchTarget - (long)BaseIp;
                if (targetOff < 0 || targetOff >= 0x1000) return false;
            }
            count++;
        }
        return count > 0;
    }

    internal static ulong[] ExtractPlaceholderPageBases(ReadOnlySpan<byte> bytes)
    {
        var pages = new HashSet<ulong>();
        for (int i = 0; i + 8 <= bytes.Length; i++)
        {
            ulong v = BitConverter.ToUInt64(bytes.Slice(i, 8));
            if (v >= 0x00007F0000000000UL && v < 0x0000800000000000UL && (v & 0xFFFUL) >= 0x100UL)
                pages.Add(v & ~0xFFFUL);
        }
        return pages.ToArray();
    }

    static List<ExtractedCaveFunc> SortCaveFamilyTopologically(string rootName, List<ExtractedCaveFunc> family)
    {
        var remaining = family
            .OrderBy(f => f.CaveName.Equals(rootName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(f => CountLeadingUnderscores(f.CaveName))
            .ThenBy(f => f.FuncRva)
            .ToList();
        var ordered = new List<ExtractedCaveFunc>(remaining.Count);
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (remaining.Count > 0)
        {
            int pick = -1;
            for (int i = 0; i < remaining.Count; i++)
            {
                var f = remaining[i];
                bool parentOk = string.IsNullOrEmpty(f.RelocationParentName)
                    || !remaining.Any(r => r.CaveName.Equals(f.RelocationParentName, StringComparison.OrdinalIgnoreCase));
                bool anchorsOk = f.Variants.All(v => string.IsNullOrEmpty(v.AnchorCaveName)
                    || !remaining.Any(r => r.CaveName.Equals(v.AnchorCaveName, StringComparison.OrdinalIgnoreCase)));
                if (parentOk && anchorsOk)
                {
                    pick = i;
                    break;
                }
            }
            if (pick < 0) pick = 0;
            var chosen = remaining[pick];
            remaining.RemoveAt(pick);
            ordered.Add(chosen);
            placed.Add(chosen.CaveName);
        }
        return ordered;
    }

    static int CountLeadingUnderscores(string s)
    {
        int n = 0;
        while (n < s.Length && s[n] == '_') n++;
        return n;
    }

    internal static string[] SplitTokens(string s) =>
        s.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

    internal static bool IsHexByteToken(string tok) =>
        tok.Length == 2 && byte.TryParse(tok, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _);

    internal static bool IsWildcardToken(string tok) =>
        tok is "*" or "**" or "?" or "??";

    internal static bool IsCaptureToken(string tok) =>
        tok.Length == 2 && (tok[0] is 's' or 'S' or 'x' or 'X') && char.IsAsciiDigit(tok[1]);

    static int FindSubsequenceOffset(string[] haystack, string[] needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (!haystack[i + j].Equals(needle[j], StringComparison.OrdinalIgnoreCase))
                {
                    ok = false;
                    break;
                }
            }
            if (ok) return i;
        }
        return -1;
    }

    static string NormalizeTemplate(string s) =>
        string.Join(' ', SplitTokens(s).Select(t => IsWildcardToken(t) ? "??" : IsCaptureToken(t) ? t.ToLowerInvariant() : t.ToUpperInvariant()));

    static string NormalizeTemplateForDisplay(string template) =>
        string.Join(' ', SplitTokens(template).Select(t => IsWildcardToken(t) || IsCaptureToken(t) ? "??" : t.ToUpperInvariant()));
}
