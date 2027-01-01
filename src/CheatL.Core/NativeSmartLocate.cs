// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CheatL.Core;

public sealed record OcrWordBox(string Text, double X, double Y, double Width, double Height);

public sealed record OcrGroupedExtraction(
    string QueryText,
    IReadOnlyList<string> Values,
    IReadOnlyList<string> Labels,
    IReadOnlyList<OcrWordBox> SelectedBoxes,
    string Summary);

public sealed record RatioPairMatch(
    ulong CurAddress,
    ulong MaxAddress,
    NumberKind Kind,
    double CurrentValue,
    double MaxValue,
    double Ratio,
    int HostVftScore);

public sealed record RatioScanResult(
    double TargetRatio,
    double Tolerance,
    long ScannedBytes,
    IReadOnlyList<RatioPairMatch> Matches,
    string Summary);

public sealed record SelectedPointerSlot(
    ulong SlotAddress,
    ulong PointerA,
    ulong PointerB,
    ulong PointedVftable);

public sealed record SelectedPointerStepResult(
    int Step,
    int CandidateCount,
    long ScannedBytes,
    IReadOnlyList<SelectedPointerSlot> Slots,
    string Summary);

/// <summary>
/// Cross-game generic smart-locate primitives complementing <see cref="NativeGroupedScanner"/>:
/// 1) Spatial OCR number-cluster extraction for one-click HUD fill;
/// 2) No-number bar ratio scan (adjacent cur/max Float32/Int32 pairs);
/// 3) Three-step A->B->A selected-object pointer capture for dynamic unit/item tracking.
/// Strictly read-only (zero target memory writes).
/// </summary>
public static class NativeSmartLocate
{
    const int ChunkSize = 2 * 1024 * 1024;
    const long DefaultMaxScanBytes = 4096L * 1024 * 1024;
    static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(10);

    static IReadOnlyList<MemoryRegion> ResolveRegions(IMemorySource memory, IReadOnlyList<MemoryRegion>? scope) =>
        scope ?? (memory is NativeMemorySource native ? native.FastPrivateAndGameImageWritableRegions(ChunkSize) : memory.Regions().ToArray());

    static readonly Regex PureNumberRegexInstance = new(@"^\d{1,3}(?:,\d{3})+(?:\.\d{1,2})?$|^\d{1,7}(?:\.\d{1,2})?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex ClockRegexInstance = new(@"^\d{1,2}:\d{2}(?::\d{2})?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex VersionRegexInstance = new(@"^v?\d+\.\d+\.\d+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static Regex PureNumberRegex() => PureNumberRegexInstance;
    static Regex ClockRegex() => ClockRegexInstance;
    static Regex VersionRegex() => VersionRegexInstance;

    /// <summary>
    /// Extracts the strongest spatially aligned cluster of 2..6 HUD numbers (e.g. a vertical RTS resource column
    /// or horizontal RPG stat row) from raw OCR word boxes, filtering out clocks, version strings, and tiny noise.
    /// </summary>
    public static OcrGroupedExtraction ExtractOcrNumberClusters(IReadOnlyList<OcrWordBox> words)
    {
        if (words == null || words.Count == 0)
            return new("", [], [], [], "画面未识别到可用数字。");

        var numericTokens = new List<(OcrWordBox Box, double Numeric, string CleanText, string Label)>();
        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            string raw = w.Text.Trim();
            // Only strip balanced enclosing brackets like "(120)" or "[250]", never strip a stray leading "(" from icon artifacts like "(25".
            if ((raw.StartsWith('(') && raw.EndsWith(')')) || (raw.StartsWith('[') && raw.EndsWith(']')))
                raw = raw[1..^1].Trim();
            if (raw.Length == 0 || ClockRegex().IsMatch(raw) || VersionRegex().IsMatch(raw)) continue;
            if (raw.Contains('%') || raw.Contains('×') || raw.Contains('x', StringComparison.OrdinalIgnoreCase)) continue;
            // Check immediate left/above neighbor for a short non-numeric label (e.g. "HP", "食物", "Gold").
            string label = FindNearbyLabel(words, w);
            if (!TryExtractOcrHudNumber(raw, label.Length > 0, out double val, out string clean)) continue;

            numericTokens.Add((w, val, clean, label));
        }

        if (numericTokens.Count < 2)
            return new("", [], [], [], $"画面仅识别到 {numericTokens.Count} 个独立数字，不足以组成多值结构体查询（至少需要 2 个）。");

        // Build candidate spatial groups: (a) vertical aligned columns (same X within 55px, dy <= 95px),
        // (b) horizontal aligned rows (same Y within 28px, dx <= 180px).
        List<(List<int> Indices, double Score)> groups = [];

        // Vertical column clusters (common in RTS/SLG/City-builder resource lists)
        var byY = Enumerable.Range(0, numericTokens.Count).OrderBy(i => numericTokens[i].Box.Y).ThenBy(i => numericTokens[i].Box.X).ToArray();
        foreach (int seed in byY)
        {
            var col = new List<int> { seed };
            double sx = numericTokens[seed].Box.X;
            double lastY = numericTokens[seed].Box.Y;
            foreach (int cand in byY)
            {
                if (cand == seed) continue;
                var b = numericTokens[cand].Box;
                if (b.Y <= lastY + 4) continue;
                if (Math.Abs(b.X - sx) <= 55 && b.Y - lastY <= 95)
                {
                    col.Add(cand);
                    lastY = b.Y;
                    if (col.Count >= 6) break;
                }
            }
            if (col.Count >= 2)
                groups.Add((col, ScoreOcrCluster(col, numericTokens)));
        }

        // Horizontal row clusters (common in RPG/FPS top/bottom HUD bars)
        var byX = Enumerable.Range(0, numericTokens.Count).OrderBy(i => numericTokens[i].Box.X).ThenBy(i => numericTokens[i].Box.Y).ToArray();
        foreach (int seed in byX)
        {
            var row = new List<int> { seed };
            double sy = numericTokens[seed].Box.Y;
            double lastX = numericTokens[seed].Box.X + numericTokens[seed].Box.Width;
            foreach (int cand in byX)
            {
                if (cand == seed) continue;
                var b = numericTokens[cand].Box;
                if (b.X <= lastX - 4) continue;
                if (Math.Abs(b.Y - sy) <= 28 && b.X - lastX <= 180)
                {
                    row.Add(cand);
                    lastX = b.X + b.Width;
                    if (row.Count >= 6) break;
                }
            }
            if (row.Count >= 2)
                groups.Add((row, ScoreOcrCluster(row, numericTokens)));
        }

        if (groups.Count == 0)
            return new("", [], [], [], "画面数字过于分散，未形成同排/同列资源群；请手动输入 2～4 个数值。");

        var best = groups.OrderByDescending(g => g.Score).First().Indices;
        // Prefer up to 4 most informative tokens (avoid appending trailing 0s if we already have 3+ strong non-zero numbers).
        var selected = best.Select(i => numericTokens[i]).ToList();
        if (selected.Count > 3 && selected.Count(s => s.Numeric >= 10) >= 3)
        {
            var nonZero = selected.Where(s => s.Numeric > 0).Take(4).ToList();
            if (nonZero.Count >= 3) selected = nonZero;
        }
        else if (selected.Count > 5)
        {
            selected = selected.Take(5).ToList();
        }

        var values = selected.Select(s => s.CleanText).ToArray();
        var labels = selected.Select(s => s.Label).ToArray();
        var boxes = selected.Select(s => s.Box).ToArray();
        string queryText = string.Join(" ", selected.Select(s => s.Label.Length > 0 ? $"{s.Label}={s.CleanText}" : s.CleanText));
        string summary = $"已从游戏画面识图提取 {values.Length} 项同排数值（{queryText}）。";
        return new(queryText, values, labels, boxes, summary);
    }

    static bool TryExtractOcrHudNumber(string raw, bool hasNearbyLabel, out double value, out string cleanText)
    {
        value = 0;
        cleanText = "";
        string s = raw.Trim();
        if (s.Length == 0) return false;

        // Handle HUD cur/max pairs (e.g. "HP 85/120", "MP 45/80", "100/100"): extract the live current value on the left,
        // requiring either an adjacent stat label or max >= 20 so unlabeled RTS housing/slot caps ("7/10") and dates ("2026/12") stay excluded.
        int slash = s.IndexOf('/');
        if (slash >= 0)
        {
            if (slash == 0 || slash == s.Length - 1 || s.IndexOf('/', slash + 1) >= 0) return false;
            string left = s[..slash].Trim().TrimStart('$', '¥', '￥', '€', '£');
            string right = s[(slash + 1)..].Trim().TrimStart('$', '¥', '￥', '€', '£');
            if (!PureNumberRegex().IsMatch(left) || !PureNumberRegex().IsMatch(right)) return false;
            string leftClean = left.Replace(",", "");
            string rightClean = right.Replace(",", "");
            if (!double.TryParse(leftClean, NumberStyles.Float, CultureInfo.InvariantCulture, out double cur)
                || !double.TryParse(rightClean, NumberStyles.Float, CultureInfo.InvariantCulture, out double max)
                || !double.IsFinite(cur) || !double.IsFinite(max))
                return false;
            if (max < (hasNearbyLabel ? 5 : 20) || cur < 0 || cur > max * 1.5 || max > 9_999_999) return false;
            if (cur is >= 1900 and <= 2100 && max <= 12) return false; // calendar year/month
            value = cur;
            cleanText = leftClean;
            return true;
        }

        string noSym = s.TrimStart('$', '¥', '￥', '€', '£');
        if (PureNumberRegex().IsMatch(noSym))
        {
            string c = noSym.Replace(",", "");
            if (double.TryParse(c, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                && double.IsFinite(v) && v >= 0 && v <= 9_999_999)
            {
                value = v;
                cleanText = c;
                return true;
            }
            return false;
        }

        // Scaled HUD display tokens (e.g. "229千", "12.5k", "4.5万", "1.2M").
        if (NamedValueLocate.TryParseNumericToken(s, out double scaled, out bool isPct, out double? mult)
            && !isPct && mult.HasValue && double.IsFinite(scaled) && scaled >= 0 && scaled <= 999_999_999)
        {
            value = scaled;
            cleanText = Math.Abs(scaled - Math.Round(scaled)) < 1e-6
                ? ((long)Math.Round(scaled)).ToString(CultureInfo.InvariantCulture)
                : scaled.ToString("0.##", CultureInfo.InvariantCulture);
            return true;
        }
        return false;
    }

    static double ScoreOcrCluster(List<int> indices, List<(OcrWordBox Box, double Numeric, string CleanText, string Label)> tokens)
    {
        int nonZeroBig = indices.Count(i => tokens[i].Numeric >= 10);
        int nonZero = indices.Count(i => tokens[i].Numeric > 0);
        int labeled = indices.Count(i => tokens[i].Label.Length > 0);
        double distinct = indices.Select(i => tokens[i].CleanText).Distinct(StringComparer.Ordinal).Count();
        // Strongly prefer clusters with >=2 non-zero resource-magnitude values (>=10) over worker-count columns (0, 1, 2, 3).
        if (nonZeroBig < 2) return nonZero * 2.0 + distinct;
        return nonZeroBig * 20.0 + Math.Min(indices.Count, 4) * 8.0 + labeled * 6.0 + distinct * 3.0;
    }

    static string FindNearbyLabel(IReadOnlyList<OcrWordBox> allWords, OcrWordBox numBox)
    {
        string best = "";
        double bestDist = double.MaxValue;
        foreach (var w in allWords)
        {
            if (ReferenceEquals(w, numBox)) continue;
            string t = w.Text.Trim().TrimEnd(':', '：', '=');
            if (t.Length is < 1 or > 10) continue;
            if (t.Any(char.IsDigit)) continue;
            if (!t.Any(char.IsLetter)) continue;
            // Reject single ASCII letters (commonly OCR-misread HUD resource icons like "e" next to Gold "100"),
            // while allowing 1-char CJK labels ("血", "钱", "肉") and 2+-char Latin labels ("HP", "MP", "Gold").
            if (t.Length == 1 && t[0] <= 0x7F) continue;
            // Same horizontal line immediately to the left
            double dy = Math.Abs((w.Y + w.Height / 2) - (numBox.Y + numBox.Height / 2));
            double dx = numBox.X - (w.X + w.Width);
            if (dy <= Math.Max(18, numBox.Height * 0.9) && dx is >= -4 and <= 75)
            {
                if (dx < bestDist) { bestDist = dx; best = t; }
            }
        }
        return best;
    }

    /// <summary>
    /// Parses a user-supplied ratio string ("60%", "0.6", "60") into a normalized ratio in (0.02, 0.99).
    /// </summary>
    public static bool TryParseRatioInput(string raw, out double ratio)
    {
        ratio = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        bool pct = s.EndsWith('%');
        if (pct) s = s[..^1].Trim();
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
            return false;
        if (pct || v > 1.0) v /= 100.0;
        if (v is < 0.02 or > 0.99) return false;
        ratio = v;
        return true;
    }

    /// <summary>
    /// Pure read-only scan for adjacent (cur, max) Float32/Int32 bar pairs whose ratio cur/max lies within
    /// targetRatio +/- tolerance (designed for no-number health/stamina/posture bars).
    /// </summary>
    public static RatioScanResult ScanRatioPairs(
        IMemorySource memory,
        double targetRatio,
        double tolerance = 0.08,
        int maxMatches = 64,
        long maxScanBytes = DefaultMaxScanBytes,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出，无法执行血条比例扫描。");
        targetRatio = Math.Clamp(targetRatio, 0.02, 0.99);
        tolerance = Math.Clamp(tolerance, 0.01, 0.25);
        maxMatches = Math.Clamp(maxMatches, 1, 256);

        double loRatio = Math.Max(0.005, targetRatio - tolerance);
        double hiRatio = Math.Min(0.999, targetRatio + tolerance);
        var hits = new List<RatioPairMatch>(256);
        var seen = new HashSet<ulong>();
        var buffer = new byte[ChunkSize + 16];
        long scanned = 0;
        int rawCap = Math.Max(maxMatches * 16, 1024);
        var deadline = System.Diagnostics.Stopwatch.StartNew();

        foreach (var region in ResolveRegions(memory, scope))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!memory.IsAlive || scanned >= maxScanBytes || hits.Count >= rawCap || deadline.Elapsed >= DefaultBudget) break;
            ulong cursor = region.Address;
            int remaining = region.Length;
            while (remaining > 0 && scanned < maxScanBytes && hits.Count < rawCap && deadline.Elapsed < DefaultBudget)
            {
                cancellation.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(ChunkSize, Math.Min(remaining, maxScanBytes - scanned));
                if (toRead < 8) break;
                if (memory.Read(cursor, buffer, toRead))
                {
                    scanned += toRead;
                    var span = buffer.AsSpan(0, toRead);
                    int align = (int)((4 - (int)(cursor % 4UL)) % 4);
                    for (int off = align; off <= span.Length - 8; off += 4)
                    {
                        if ((off & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                        // Check Float32 adjacent pair (cur, max) or (max, cur)
                        float fa = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off, 4));
                        float fb = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 4, 4));
                        if (TryEvaluateRatioPair(fa, fb, loRatio, hiRatio, out double fCur, out double fMax, out bool fSwapped))
                        {
                            ulong curAddr = cursor + (ulong)(fSwapped ? off + 4 : off);
                            ulong maxAddr = cursor + (ulong)(fSwapped ? off : off + 4);
                            if (seen.Add(curAddr))
                            {
                                hits.Add(new(curAddr, maxAddr, NumberKind.Float32, fCur, fMax, fCur / fMax, 0));
                                if (hits.Count >= rawCap) break;
                            }
                            continue;
                        }
                        // Check Int32 adjacent pair (cur, max) or (max, cur)
                        int ia = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(off, 4));
                        int ib = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(off + 4, 4));
                        if (TryEvaluateRatioPair(ia, ib, loRatio, hiRatio, out double iCur, out double iMax, out bool iSwapped))
                        {
                            ulong curAddr = cursor + (ulong)(iSwapped ? off + 4 : off);
                            ulong maxAddr = cursor + (ulong)(iSwapped ? off : off + 4);
                            if (seen.Add(curAddr))
                            {
                                hits.Add(new(curAddr, maxAddr, NumberKind.Int32, iCur, iMax, iCur / iMax, 0));
                                if (hits.Count >= rawCap) break;
                            }
                            continue;
                        }
                        // Check 8-byte aligned Float64 adjacent pair (cur, max) or (max, cur) for UE5 LWC / Godot 4 / LuaJIT / GameMaker bars.
                        if (((cursor + (ulong)off) & 7UL) == 0 && off <= span.Length - 16)
                        {
                            double da = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(off, 8));
                            double db = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(off + 8, 8));
                            if (TryEvaluateRatioPair(da, db, loRatio, hiRatio, out double dCur, out double dMax, out bool dSwapped))
                            {
                                ulong curAddr = cursor + (ulong)(dSwapped ? off + 8 : off);
                                ulong maxAddr = cursor + (ulong)(dSwapped ? off : off + 8);
                                if (seen.Add(curAddr))
                                {
                                    hits.Add(new(curAddr, maxAddr, NumberKind.Float64, dCur, dMax, dCur / dMax, 0));
                                    if (hits.Count >= rawCap) break;
                                }
                            }
                        }
                    }
                }
                if (toRead >= remaining) break;
                int advance = Math.Max(toRead - 16, 8);
                cursor += (ulong)advance;
                remaining -= advance;
            }
        }

        var ranked = RankRatioMatches(memory, hits, targetRatio, maxMatches);
        string summary = ranked.Length > 0
            ? $"血条比例扫描（{targetRatio:P0}±{tolerance:P0}）命中 {ranked.Length} 对紧邻 (当前/上限) 槽位（扫描 {scanned / 1048576.0:F1} MiB，零写入）；请挨一刀或回血后输入新比例点「用新比例再筛」。"
            : $"未找到满足 {targetRatio:P0}±{tolerance:P0} 的紧邻 (当前/上限) 对（已扫 {scanned / 1048576.0:F1} MiB）。";
        return new(targetRatio, tolerance, scanned, ranked, summary);
    }

    public static RatioScanResult NarrowRatioPairs(
        IMemorySource memory,
        IReadOnlyList<RatioPairMatch> previous,
        double newRatio,
        double tolerance = 0.08,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(previous);
        if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出，无法复筛血条比例。");
        newRatio = Math.Clamp(newRatio, 0.02, 1.0);
        tolerance = Math.Clamp(tolerance, 0.01, 0.25);

        double lo = Math.Max(0.005, newRatio - tolerance);
        double hi = Math.Min(1.001, newRatio + tolerance);
        var kept = new List<RatioPairMatch>(previous.Count);
        var bufA = new byte[8];
        var bufB = new byte[8];
        long scanned = 0;

        foreach (var prev in previous)
        {
            cancellation.ThrowIfCancellationRequested();
            int w = Numbers.Size(prev.Kind);
            if (!memory.Read(prev.CurAddress, bufA, w) || !memory.Read(prev.MaxAddress, bufB, w)) continue;
            scanned += w * 2;
            double cur = Numbers.Decode(bufA.AsSpan(0, w), prev.Kind);
            double max = Numbers.Decode(bufB.AsSpan(0, w), prev.Kind);
            if (!double.IsFinite(cur) || !double.IsFinite(max) || max < 10 || cur <= 0 || cur > max) continue;
            // Real HP/stamina bars keep the same Max while Cur moves in the expected direction!
            if (Math.Abs(max - prev.MaxValue) > Math.Max(1.0, prev.MaxValue * 0.02)) continue;
            double r = cur / max;
            if (r < lo || r > hi) continue;
            kept.Add(prev with { CurrentValue = cur, MaxValue = max, Ratio = r });
        }

        var ranked = RankRatioMatches(memory, kept, newRatio, Math.Max(kept.Count, 1));
        string summary = ranked.Length > 0
            ? $"血条比例复筛剩余 {ranked.Length} 对（原 {previous.Count} 对，仅复读 {scanned} B，零写入）。"
            : $"原 {previous.Count} 对候选均未匹配新比例 {newRatio:P0}，请点「重扫」。";
        return new(newRatio, tolerance, scanned, ranked, summary);
    }

    static bool TryEvaluateRatioPair(double a, double b, double loRatio, double hiRatio, out double cur, out double max, out bool swapped)
    {
        cur = max = 0;
        swapped = false;
        if (!double.IsFinite(a) || !double.IsFinite(b) || a <= 0 || b <= 0) return false;
        if (b >= 10 && b <= 100_000 && a < b)
        {
            double r = a / b;
            if (r >= loRatio && r <= hiRatio && IsPlausibleBarMax(b))
            {
                cur = a; max = b; swapped = false;
                return true;
            }
        }
        if (a >= 10 && a <= 100_000 && b < a)
        {
            double r = b / a;
            if (r >= loRatio && r <= hiRatio && IsPlausibleBarMax(a))
            {
                cur = b; max = a; swapped = true;
                return true;
            }
        }
        return false;
    }

    static bool IsPlausibleBarMax(double max)
    {
        // Reject noisy non-integer random floats like 47.38192 as MaxHP; gameplay MaxHP/MaxMP are almost always integer or .5.
        double frac = Math.Abs(max - Math.Round(max));
        return frac <= 0.001;
    }

    static RatioPairMatch[] RankRatioMatches(IMemorySource memory, List<RatioPairMatch> hits, double targetRatio, int maxMatches)
    {
        if (hits.Count == 0) return [];
        var pseudo = hits.Take(512).Select(h => new GroupedScanMatch(Math.Min(h.CurAddress, h.MaxAddress), 8, true, [])).ToArray();
        var (scores, _, _) = NativeGroupedScanner.ProbeVftableHosts(memory, pseudo);
        return hits
            .Select(h => h with { HostVftScore = scores.GetValueOrDefault(Math.Min(h.CurAddress, h.MaxAddress), 0) })
            .OrderByDescending(h => h.HostVftScore > 0)
            .ThenByDescending(h => h.MaxValue is 100 or 200 or 250 or 300 or 500 or 1000 || ((int)Math.Round(h.MaxValue) % 10 == 0))
            .ThenBy(h => Math.Abs(h.Ratio - targetRatio))
            .ThenBy(h => h.CurAddress)
            .Take(maxMatches)
            .ToArray();
    }

    /// <summary>
    /// Step 1 of 3-step A->B->A selected-object pointer capture: snapshots aligned 8-byte pointers whose target
    /// starts with a verified C++ vftable (read-only, zero target writes).
    /// </summary>
    public static SelectedPointerStepResult CaptureSelectedPointerStepA(
        IMemorySource memory,
        int maxSlots = 300_000,
        long maxScanBytes = DefaultMaxScanBytes,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出，无法记录选中对象指针。");

        var rawRegions = ResolveRegions(memory, scope);
        if (rawRegions.Count == 0)
            return new(1, 0, 0, [], "未找到可扫描内存区域。");

        // Prioritize game-module writable .data/.bss regions FIRST (where static/singleton SelectedEntity* pointers
        // typically live and take < 20ms with zero truncation!), then heap regions.
        var gameRanges = memory.Modules
            .Where(m => m.Address != 0 && m.Length > 0)
            .Select(m => (Start: m.Address, End: m.Address + (ulong)m.Length))
            .ToArray();
        bool InGameModule(ulong p)
        {
            for (int i = 0; i < gameRanges.Length; i++)
                if (p >= gameRanges[i].Start && p < gameRanges[i].End) return true;
            return false;
        }
        var regions = rawRegions
            .OrderByDescending(r => InGameModule(r.Address))
            .ThenBy(r => r.Address)
            .ToArray();

        // Build sorted region interval table for O(log R) heap-pointer membership test.
        var sortedRegions = rawRegions.OrderBy(r => r.Address).ToArray();

        bool InHeap(ulong p)
        {
            if ((p & 7UL) != 0 || p < 0x10000UL) return false;
            int lo = 0, hi = sortedRegions.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                var r = sortedRegions[mid];
                if (p < r.Address) hi = mid - 1;
                else if (p >= r.Address + (ulong)r.Length) lo = mid + 1;
                else return true;
            }
            return false;
        }

        var vftCache = new Dictionary<ulong, ulong>(8192);
        var ptrBuf = new byte[8];
        ulong TryReadTargetVft(ulong objAddr)
        {
            if (vftCache.TryGetValue(objAddr, out ulong cached)) return cached;
            ulong vft = 0;
            if (memory.Read(objAddr, ptrBuf, 8))
            {
                ulong cand = BinaryPrimitives.ReadUInt64LittleEndian(ptrBuf);
                if ((cand & 7UL) == 0 && InGameModule(cand))
                    vft = cand;
            }
            if (vftCache.Count < 32768) vftCache[objAddr] = vft;
            return vft;
        }

        var slots = new List<SelectedPointerSlot>(Math.Min(maxSlots, 8192));
        var buffer = new byte[ChunkSize];
        long scanned = 0;
        var deadline = System.Diagnostics.Stopwatch.StartNew();

        foreach (var region in regions)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!memory.IsAlive || scanned >= maxScanBytes || slots.Count >= maxSlots || deadline.Elapsed >= DefaultBudget) break;
            bool isModuleData = InGameModule(region.Address);
            ulong cursor = region.Address;
            int remaining = region.Length;
            while (remaining > 0 && scanned < maxScanBytes && slots.Count < maxSlots && deadline.Elapsed < DefaultBudget)
            {
                cancellation.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(ChunkSize, Math.Min(remaining, maxScanBytes - scanned));
                if (toRead < 8) break;
                if (memory.Read(cursor, buffer, toRead))
                {
                    scanned += toRead;
                    var span = buffer.AsSpan(0, toRead);
                    int align = (int)((8 - (int)(cursor % 8UL)) % 8);
                    for (int off = align; off <= span.Length - 8; off += 8)
                    {
                        if ((off & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                        ulong ptr = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(off, 8));
                        if (!InHeap(ptr)) continue;
                        ulong slotAddr = cursor + (ulong)off;
                        // In general heap regions (outside .data), skip tight intra-page linked-list self-pointers
                        // unless the slot is very small synthetic memory (< 256 KiB total regions).
                        if (!isModuleData && sortedRegions.Length > 1)
                        {
                            ulong dist = ptr > slotAddr ? ptr - slotAddr : slotAddr - ptr;
                            if (dist < 0x1000UL) continue;
                        }
                        ulong vft = TryReadTargetVft(ptr);
                        if (vft == 0) continue;
                        slots.Add(new(slotAddr, ptr, 0, vft));
                        if (slots.Count >= maxSlots) break;
                    }
                }
                cursor += (ulong)toRead;
                remaining -= toRead;
            }
        }

        string summary = $"步骤 1/3 完成：已快照 {slots.Count} 个指向 C++ 活体对象的指针（扫描 {scanned / 1048576.0:F1} MiB）。请在游戏内改选另一个单位/物品 B，然后点「步骤 2：已换选 B」。";
        return new(1, slots.Count, scanned, slots, summary);
    }

    /// <summary>
    /// Step 2 of A->B->A: retains only pointer slots that changed to a different valid object B (preferring same vftable class).
    /// </summary>
    public static SelectedPointerStepResult FilterSelectedPointerStepB(
        IMemorySource memory,
        IReadOnlyList<SelectedPointerSlot> stepA,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(stepA);
        if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");

        var gameRanges = memory.Modules
            .Where(m => m.Address != 0 && m.Length > 0)
            .Select(m => (Start: m.Address, End: m.Address + (ulong)m.Length))
            .ToArray();
        bool InGameModule(ulong p)
        {
            for (int i = 0; i < gameRanges.Length; i++)
                if (p >= gameRanges[i].Start && p < gameRanges[i].End) return true;
            return false;
        }

        var keptSameVft = new List<SelectedPointerSlot>(256);
        var keptAnyVft = new List<SelectedPointerSlot>(256);
        var buf = new byte[8];
        var vbuf = new byte[8];
        long scanned = 0;

        foreach (var s in stepA)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!memory.Read(s.SlotAddress, buf, 8)) continue;
            scanned += 8;
            ulong cur = BinaryPrimitives.ReadUInt64LittleEndian(buf);
            if (cur == s.PointerA || cur < 0x10000UL || (cur & 7UL) != 0) continue;
            if (!memory.Read(cur, vbuf, 8)) continue;
            ulong vftB = BinaryPrimitives.ReadUInt64LittleEndian(vbuf);
            if ((vftB & 7UL) != 0 || !InGameModule(vftB)) continue;
            var updated = s with { PointerB = cur };
            if (vftB == s.PointedVftable) keptSameVft.Add(updated);
            else keptAnyVft.Add(updated);
        }

        var kept = keptSameVft.Count > 0 ? keptSameVft : keptAnyVft;
        string summary = kept.Count > 0
            ? $"步骤 2/3 完成：剩余 {kept.Count} 个随换选同步跳变的选中指针。请在游戏内切回原来的单位/物品 A，然后点「步骤 3：已切回 A」。"
            : "步骤 2/3 未检测到同步跳变的同类对象指针，请确认游戏内确实切换了选定目标后点「重来」。";
        return new(2, kept.Count, scanned, kept, summary);
    }

    /// <summary>
    /// Step 3 of A->B->A: retains only pointer slots that returned EXACTLY to PointerA!
    /// </summary>
    public static SelectedPointerStepResult FilterSelectedPointerStepBackA(
        IMemorySource memory,
        IReadOnlyList<SelectedPointerSlot> stepB,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(stepB);
        if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");

        var kept = new List<SelectedPointerSlot>(16);
        var buf = new byte[8];
        long scanned = 0;
        foreach (var s in stepB)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!memory.Read(s.SlotAddress, buf, 8)) continue;
            scanned += 8;
            ulong cur = BinaryPrimitives.ReadUInt64LittleEndian(buf);
            if (cur == s.PointerA)
                kept.Add(s);
        }

        string summary = kept.Count > 0
            ? $"步骤 3/3 锁定成功：命中 {kept.Count} 处全局选中指针（主址 0x{kept[0].SlotAddress:X}），已展开当前选中对象属性——以后点谁自动改谁！"
            : "步骤 3/3 未找到切回原对象 A 的指针，请点「重来」重新采样。";
        return new(3, kept.Count, scanned, kept, summary);
    }

    /// <summary>
    /// Pure read-only extraction of sane Float32/Int32 gameplay scalar slots inside a C++ object pointed to by a
    /// captured Selected* pointer, returning (offset, kind, formattedValue) pairs for dynamic promotion.
    /// </summary>
    public static IReadOnlyList<(int OffsetBytes, NumberKind Kind, string Value)> InspectPointedObjectScalars(
        IMemorySource memory,
        ulong objectBase,
        int scanBytes = 0x200,
        int maxSlots = 12)
    {
        if (!memory.IsAlive || objectBase < 0x10000UL || scanBytes < 16) return [];
        scanBytes = Math.Clamp(scanBytes, 16, 0x400);
        var buf = new byte[scanBytes];
        if (!memory.Read(objectBase, buf, scanBytes)) return [];

        var result = new List<(int OffsetBytes, NumberKind Kind, string Value)>(maxSlots);
        // Skip offset 0..7 (C++ vftable pointer)
        for (int off = 8; off <= scanBytes - 4 && result.Count < maxSlots; off += 4)
        {
            float fv = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(off, 4));
            if (float.IsFinite(fv) && fv >= 1f && fv <= 1_000_000f && Math.Abs(fv - Math.Round(fv)) <= 0.01f)
            {
                result.Add((off, NumberKind.Float32, Numbers.Format(buf.AsSpan(off, 4), NumberKind.Float32)));
                continue;
            }
            int iv = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off, 4));
            if (iv is >= 1 and <= 100_000)
            {
                // Avoid misinterpreting the low 32 bits of a 64-bit pointer (high dword looks like 0x00000184 or 0x00007FF7).
                if (off + 8 <= scanBytes)
                {
                    int hi = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off + 4, 4));
                    if (hi is >= 0x100 and <= 0x7FFF) continue;
                }
                result.Add((off, NumberKind.Int32, Numbers.Format(buf.AsSpan(off, 4), NumberKind.Int32)));
            }
        }
        return result;
    }
}
