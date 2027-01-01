// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

/// <summary>
/// A bounded, read-only candidate key-value anchor decoded from an opaque or decompressed binary save stream.
/// </summary>
public sealed record BinarySaveFieldCandidate(
    string Identifier,
    string EncodingName,
    int TextOffset,
    int ValueOffset,
    string ScalarSummary,
    string ScalarType,
    string PrimaryNumericText,
    double? PrimaryNumericValue,
    bool IsGameplayKey,
    int PriorityScore);

public static class BinarySaveCandidateFields
{
    const string Candidate = "只读推测：文本、值宽或记录步长仅有结构证据，字段语义待确认。";
    const int MaxScanBytes = 8 * 1024 * 1024;
    const int MaxEmittedAnchors = 48;
    const int MaxPerIdentifier = 2;

    static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);
    static readonly Encoding Utf16Be = new UnicodeEncoding(true, false, true);
    static readonly (int CodePage, Encoding Encoding)[] Legacy = new[] { 936, 950, 932 }
        .Select(cp => (cp, CodePagesEncodingProvider.Instance.GetEncoding(cp, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!))
        .ToArray();

    static readonly string[] AssetExtensions =
    [
        ".ent", ".mesh", ".dds", ".png", ".jpg", ".tga", ".lua", ".wav", ".ogg", ".mp3", ".mp4",
        ".campaign", ".mission", ".gui", ".material", ".skeleton", ".terrain", ".scene", ".tile",
        ".logic", ".bindings", ".pu", ".nxs", ".ess", ".prefab", ".asset", ".shader", ".bin", ".xml", ".json"
    ];

    static readonly HashSet<string> NoiseIdentifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "true", "false", "null", "none", "default", "empty", "unknown", "invalid", "undefined",
        "material", "mesh", "texture", "shader", "sound", "audio", "music", "voice", "color", "alpha",
        "position", "rotation", "scale", "transform", "matrix", "vector", "quaternion", "bounds",
        "width", "height", "depth", "padding", "margin", "font", "layer", "version", "format", "header",
        "enabled", "disabled", "visible", "hidden", "active", "inactive", "locked", "unlocked",
        "string", "object", "array", "table", "class", "struct", "node", "root", "parent", "child",
        "name", "type", "guid", "uuid", "hash", "checksum", "crc", "path", "file", "dir", "folder"
    };

    readonly record struct DecodedScalar(
        int ValueRelOffset,
        string TypeLabel,
        string Summary,
        string PrimaryText,
        double? PrimaryValue,
        int QualityScore);

    /// <summary>
    /// Extracts prioritized, noise-filtered clean text-to-scalar candidates from a binary region
    /// (supports null-terminated UTF-8/ASCII/UTF-16/legacy CJK and length-prefixed LE/BE ASCII/UTF-8
    /// paired with adjacent UInt16/Int32/Float32/Float64 LE/BE scalars).
    /// </summary>
    public static IReadOnlyList<BinarySaveFieldCandidate> ExtractCandidates(ReadOnlySpan<byte> region, int origin = 0, int maxResults = MaxEmittedAnchors)
    {
        if (region.Length < 6 || maxResults <= 0) return [];
        int scanLen = Math.Min(region.Length, MaxScanBytes);
        var data = region[..scanLen];

        var raw = new List<BinarySaveFieldCandidate>();
        int maxRawCollect = Math.Max(maxResults * 12, 256);

        // Pass 1: Length-prefixed ASCII/UTF-8 identifiers (u64/u32/u16 BE & LE, plus bounded u8)
        // followed by adjacent Float32 / Float64 / Int32 (LE or BE) scalars (direct or after a short 1..6 B type tag).
        ScanLengthPrefixed(data, origin, raw, maxRawCollect);

        // Pass 2: Null-terminated strings (clean ASCII/UTF-8, wide ASCII UTF-16, and noise-filtered CJK).
        // Scan first 64 KiB thoroughly to preserve short-header & legacy CJK compatibility without garbled flooding.
        ScanNullTerminated(data[..Math.Min(data.Length, 65536)], origin, raw, maxRawCollect);

        if (raw.Count == 0) return [];

        bool hasCleanAsciiOrUtf8 = raw.Any(c => c.EncodingName is "us-ascii" or "utf-8" && c.PriorityScore >= 40);

        // Filter out weak legacy/UTF-16 fallback guesses when clean ASCII/UTF-8 identifiers are already abundant.
        var filtered = raw.Where(c =>
            !hasCleanAsciiOrUtf8
            || c.EncodingName is "us-ascii" or "utf-8" or "utf-16" or "utf-16BE"
            || c.PriorityScore >= 60).ToList();

        // Deduplicate by (identifier, value) and cap occurrences per identifier so one repeated key never floods the list.
        var ordered = filtered
            .OrderByDescending(c => c.PriorityScore)
            .ThenBy(c => c.TextOffset)
            .ToList();

        var selected = new List<BinarySaveFieldCandidate>(Math.Min(maxResults, ordered.Count));
        var seenPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var countByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var cand in ordered)
        {
            if (selected.Count >= maxResults) break;
            string key = cand.Identifier.Trim();
            string pairKey = key + "=" + cand.PrimaryNumericText;
            if (!seenPairs.Add(pairKey)) continue;
            int count = countByKey.GetValueOrDefault(key);
            if (count >= MaxPerIdentifier) continue;
            countByKey[key] = count + 1;
            selected.Add(cand);
        }

        return selected;
    }

    internal static void Append(SaveTree tree, List<SaveFieldNode> rows, string path, ReadOnlySpan<byte> region, int origin)
    {
        var candidates = ExtractCandidates(region, origin, MaxEmittedAnchors);
        foreach (var cand in candidates)
        {
            int relOffset = Math.Max(0, cand.TextOffset - origin);
            string nodePath = $"{path}/text-{relOffset}";
            string label = $"{cand.Identifier} ({cand.EncodingName})";
            string location = $"文本 +0x{cand.TextOffset:X} → 数值 +0x{cand.ValueOffset:X}";
            rows.Add(tree.Leaf(nodePath, label, "相邻数值候选", location + " · " + cand.ScalarSummary, reason: Candidate));
        }

        // Count-prefix & repeated-stride table heuristics remain bounded to the first 32 KiB.
        var data = region[..Math.Min(region.Length, 32768)];

        // A count prefix plus an exact byte-length division supplies a second, independent stride hypothesis.
        if (data.Length == region.Length && data.Length >= 16)
        {
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
            if (count is >= 3 and <= 64 && (data.Length - 4) % count == 0)
            {
                int stride = (data.Length - 4) / (int)count;
                if (stride is >= 4 and <= 128 && stride % 4 == 0)
                {
                    var column = new HashSet<int>();
                    bool plausible = true;
                    for (int p = 4; p < data.Length; p += 4)
                    {
                        int value = BinaryPrimitives.ReadInt32LittleEndian(data[p..]);
                        if (value is < -1000000 or > 1000000) { plausible = false; break; }
                        if ((p - 4) % stride == 0) column.Add(value);
                    }
                    if (plausible && column.Count >= 3)
                        rows.Add(tree.Leaf(path + "/counted", $"计数前缀 · 步长 {stride} B", "重复记录候选",
                            $"首行 +0x{origin + 4:X} · 声明 {count} 条，长度整除，首列可区分", reason: Candidate));
                }
            }
        }

        // Repeated stable discriminator and changing adjacent small scalars; never claim an entity or semantic type.
        int tables = 0;
        for (int off = 0; off + 24 <= Math.Min(data.Length, 4096) && tables < 6; off += 2)
        {
            uint marker = BinaryPrimitives.ReadUInt32LittleEndian(data[off..]);
            if (marker == uint.MaxValue) continue;
            for (int stride = 8; stride <= 128 && off + 2 * stride + 8 <= data.Length; stride += 2)
            {
                int count = 0;
                var values = new List<int>();
                for (int p = off; p <= data.Length - 8 && count < 64; p += stride)
                {
                    if (BinaryPrimitives.ReadUInt32LittleEndian(data[p..]) != marker) break;
                    int v = BinaryPrimitives.ReadInt32LittleEndian(data[(p + 4)..]);
                    if (v is < -1000000 or > 1000000) break;
                    if (values.Count < 8) values.Add(v);
                    count++;
                }
                if (count < (marker == 0 ? 4 : 3) || values.Distinct().Count() < 3) continue;
                rows.Add(tree.Leaf(path + "/stride-" + off, $"步长 {stride} B · +0x{origin + off:X}", "重复记录候选",
                    $"连续观察 {count} 条 · +4 Int32 LE：{string.Join(", ", values)}", reason: Candidate));
                tables++;
                off += (count - 1) * stride;
                break;
            }
        }
    }

    static void ScanLengthPrefixed(ReadOnlySpan<byte> data, int origin, List<BinarySaveFieldCandidate> output, int maxCollect)
    {
        // Track seen (identifier, value) inside pass 1 so repeated keys in a 4 MiB stream don't exhaust maxCollect!
        var seenPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var perKeyCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int p = 2; p < data.Length - 6 && output.Count < maxCollect; p++)
        {
            byte first = data[p];
            if (!IsAsciiLetter(first)) continue;

            // Check if a clean length prefix (u32 BE, u32 LE, u16 BE, u16 LE) sits immediately before p.
            int declaredLen = MatchLengthPrefix(data, p, out bool isBigEndian, out int prefixWidth);
            if (declaredLen is < 3 or > 48 || p + declaredLen > data.Length - 4) continue;

            // Avoid slicing mid-word if the byte right before the length prefix is nothing unusual;
            // verify the full declared string span is clean ASCII or clean UTF-8 identifier.
            var textSpan = data.Slice(p, declaredLen);
            if (!TryDecodeCleanLengthPrefixedIdentifier(textSpan, out string identifier, out string encodingName))
                continue;

            // Do not slice into a longer ASCII token (e.g. if byte immediately after declaredLen is an ASCII letter/underscore
            // when prefixWidth == 2, it might be a coincidental u16 inside a longer text).
            int after = p + declaredLen;
            if (prefixWidth == 2 && after < data.Length && (IsAsciiLetter(data[after]) || data[after] == (byte)'_'))
                continue;

            // Skip asset paths / extensions that aren't scalar gameplay keys.
            if (IsAssetOrPathLike(identifier))
            {
                p = after - 1;
                continue;
            }

            // Skip optional single NUL byte right after length-prefixed string if present (Pascal/UE FString convention).
            int scalarBase = after;
            if (scalarBase < data.Length && data[scalarBase] == 0 && scalarBase + 1 < data.Length && data[scalarBase + 1] != 0)
            {
                // Keep scalarBase = after so +0 and +1 both get inspected cleanly!
            }

            var tail = data[scalarBase..Math.Min(data.Length, scalarBase + 20)];
            if (!TryDecodeBestAdjacentScalar(tail, preferBigEndian: isBigEndian, allowTaggedOffset: true, out var scalar))
            {
                p = after - 1;
                continue;
            }

            bool gameplay = IsGameplayIdentifier(identifier);
            int score = ScoreCandidate(identifier, encodingName, scalar, gameplay, isLengthPrefixed: true, prefixWidth);
            if (score < 35)
            {
                p = after - 1;
                continue;
            }

            string pairKey = identifier + "=" + scalar.PrimaryText;
            int existingCount = perKeyCount.GetValueOrDefault(identifier);
            if (seenPairs.Add(pairKey) && existingCount < MaxPerIdentifier * 2)
            {
                perKeyCount[identifier] = existingCount + 1;
                output.Add(new BinarySaveFieldCandidate(
                    identifier,
                    encodingName,
                    origin + p,
                    origin + scalarBase + scalar.ValueRelOffset,
                    scalar.Summary,
                    scalar.TypeLabel,
                    scalar.PrimaryText,
                    scalar.PrimaryValue,
                    gameplay,
                    score));
            }
            p = after - 1;
        }
    }

    static void ScanNullTerminated(ReadOnlySpan<byte> data, int origin, List<BinarySaveFieldCandidate> output, int maxCollect)
    {
        int found = 0;
        for (int p = 0; p < data.Length - 5 && found < 64 && output.Count < maxCollect; p++)
        {
            if (p != 0 && data[p - 1] != 0) continue;
            var tail = data[p..];
            if (tail[0] == 0 && tail[1] == 0) continue;

            string? chosenText = null;
            string chosenEncoding = "";
            int after = 0;

            // 1. Check narrow NUL-terminated string FIRST (prefer clean ASCII / UTF-8 over UTF-16 reinterpretation).
            int end = tail[..Math.Min(tail.Length - 2, 65)].IndexOf((byte)0);
            if (end >= 2 && end <= 64)
            {
                var slice = tail[..end];
                bool allAscii = true;
                for (int i = 0; i < slice.Length; i++)
                {
                    if (slice[i] >= 128) { allAscii = false; break; }
                }

                if (allAscii)
                {
                    if (end >= 3 && TryDecodeCleanAscii(slice, out string asciiWord))
                    {
                        chosenText = asciiWord;
                        chosenEncoding = "us-ascii";
                        after = end + 1;
                    }
                }
                else
                {
                    if (TryDecodeCleanUtf8(slice, out string utf8Word))
                    {
                        chosenText = utf8Word;
                        chosenEncoding = "utf-8";
                        after = end + 1;
                    }
                    else
                    {
                        // Strict legacy CJK fallback: only accept valid, non-garbled CJK/Fullwidth-Kana tokens!
                        var legacyChoices = new List<(string Text, string WebName)>();
                        foreach (var (cp, encoding) in Legacy)
                        {
                            if (TryDecodeStrictLegacyCjk(slice, cp, encoding, out string cjkWord))
                                legacyChoices.Add((cjkWord, encoding.WebName));
                        }
                        if (legacyChoices.Count > 0)
                        {
                            // Preserve multi-codepage disambiguation when multiple CJK codepages cleanly decode.
                            chosenText = legacyChoices.Count == 1
                                ? legacyChoices[0].Text
                                : string.Join(" / ", legacyChoices.Select(c => $"{c.Text} ({c.WebName})"));
                            chosenEncoding = legacyChoices.Count == 1 ? legacyChoices[0].WebName : "cjk";
                            after = end + 1;
                        }
                    }
                }
            }

            // 2. If no clean narrow label, try UTF-16 LE/BE wide ASCII (>=3 chars) or multi-char CJK (>=3 chars).
            if (after == 0)
            {
                foreach (var encoding in new[] { Utf16, Utf16Be })
                {
                    for (int i = 0; i + 3 < Math.Min(tail.Length, 66); i += 2)
                    {
                        if (tail[i] != 0 || tail[i + 1] != 0) continue;
                        if (i >= 6 && HasWideAscii(tail[..i], encoding == Utf16) && TryDecodeWideAscii(tail[..i], encoding, out string wideWord))
                        {
                            chosenText = wideWord;
                            chosenEncoding = encoding.WebName;
                            after = i + 2;
                        }
                        else if (i >= 6 && TryDecodeStrictWideCjk(tail[..i], encoding, out string wideCjk))
                        {
                            chosenText = wideCjk;
                            chosenEncoding = encoding.WebName;
                            after = i + 2;
                        }
                        break;
                    }
                    if (after != 0) break;
                }
            }

            if (after == 0 || chosenText == null || after > tail.Length - 2) continue;
            if (IsAssetOrPathLike(chosenText))
            {
                p += after - 1;
                continue;
            }

            var numbers = tail[after..];
            ushort shortValue = BinaryPrimitives.ReadUInt16LittleEndian(numbers);
            string valueText = $"UInt16 LE={shortValue}";
            string primaryType = "UInt16 LE";
            string primaryText = shortValue.ToString(CultureInfo.InvariantCulture);
            double? primaryVal = shortValue;

            if (numbers.Length >= 4)
            {
                int i32le = BinaryPrimitives.ReadInt32LittleEndian(numbers);
                valueText += $" / Int32 LE={i32le}";
                if (i32le is >= -10_000_000 and <= 10_000_000)
                {
                    primaryType = "Int32 LE";
                    primaryText = i32le.ToString(CultureInfo.InvariantCulture);
                    primaryVal = i32le;
                }
            }

            // Append clean Float32 / Float64 / Int32 BE readings if present directly at +0!
            if (TryDecodeBestAdjacentScalar(numbers[..Math.Min(numbers.Length, 16)], preferBigEndian: false, allowTaggedOffset: false, out var rich))
            {
                if (!valueText.Contains(rich.TypeLabel, StringComparison.Ordinal))
                    valueText += $" / {rich.Summary}";
                if (rich.TypeLabel.StartsWith("Float", StringComparison.Ordinal) && rich.QualityScore >= 30)
                {
                    primaryType = rich.TypeLabel;
                    primaryText = rich.PrimaryText;
                    primaryVal = rich.PrimaryValue;
                }
            }

            bool gameplay = IsGameplayIdentifier(chosenText);
            int score = chosenEncoding is "us-ascii" or "utf-8" ? 55 : chosenEncoding is "utf-16" or "utf-16BE" ? 45 : 30;
            if (gameplay) score += 35;
            if (primaryVal is { } pv && Math.Abs(pv) is >= 2 and <= 10_000_000) score += 10;
            if (NoiseIdentifiers.Contains(chosenText)) score -= 25;

            output.Add(new BinarySaveFieldCandidate(
                chosenText,
                chosenEncoding,
                origin + p,
                origin + p + after,
                valueText,
                primaryType,
                primaryText,
                primaryVal,
                gameplay,
                score));

            p += after - 1;
            found++;
        }
    }

    static int MatchLengthPrefix(ReadOnlySpan<byte> data, int p, out bool isBigEndian, out int prefixWidth)
    {
        isBigEndian = false;
        prefixWidth = 0;

        // Check 4-byte Big-Endian length prefix (also covers 8-byte BE where upper 4 bytes are 00 00 00 00, e.g. BINSER!)
        if (p >= 4)
        {
            uint be32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(p - 4, 4));
            if (be32 is >= 3 and <= 48 && p + (int)be32 <= data.Length)
            {
                isBigEndian = true;
                prefixWidth = p >= 8 && BinaryPrimitives.ReadUInt32BigEndian(data.Slice(p - 8, 4)) == 0 ? 8 : 4;
                return (int)be32;
            }
            uint le32 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(p - 4, 4));
            if (le32 is >= 3 and <= 48 && p + (int)le32 <= data.Length)
            {
                isBigEndian = false;
                prefixWidth = p >= 8 && BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(p - 8, 4)) == 0 ? 8 : 4;
                return (int)le32;
            }
        }

        // Check 2-byte Big-Endian / Little-Endian length prefix
        if (p >= 2)
        {
            ushort be16 = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(p - 2, 2));
            if (be16 is >= 3 and <= 48 && p + be16 <= data.Length)
            {
                isBigEndian = true;
                prefixWidth = 2;
                return be16;
            }
            ushort le16 = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(p - 2, 2));
            if (le16 is >= 3 and <= 48 && p + le16 <= data.Length)
            {
                isBigEndian = false;
                prefixWidth = 2;
                return le16;
            }
        }

        return 0;
    }

    static bool TryDecodeBestAdjacentScalar(ReadOnlySpan<byte> tail, bool preferBigEndian, bool allowTaggedOffset, out DecodedScalar best)
    {
        best = default;
        if (tail.Length < 4) return false;

        int maxOffset = allowTaggedOffset ? Math.Min(6, tail.Length - 4) : 0;
        int bestScore = -1;

        for (int off = 0; off <= maxOffset; off++)
        {
            var slice = tail[off..];
            bool direct = off == 0;
            // When scanning past a small tag header (+1..+6), verify none of the skipped tag bytes look like another ASCII word.
            if (!direct && LooksLikeAsciiText(tail[..off])) continue;

            // 1. Float64 (BE / LE)
            if (slice.Length >= 8)
            {
                foreach (bool be in preferBigEndian ? new[] { true, false } : new[] { false, true })
                {
                    var bytes8 = slice[..8];
                    double d = be ? BinaryPrimitives.ReadDoubleBigEndian(bytes8) : BinaryPrimitives.ReadDoubleLittleEndian(bytes8);
                    if (!IsPlausibleGameplayDouble(d, bytes8, be, strictMantissa: !direct, out int q)) continue;
                    int score = q + (direct ? 18 : 8) + (be == preferBigEndian ? 6 : 0);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        string label = be ? "Float64 BE" : "Float64 LE";
                        string fmt = FormatScalarDouble(d);
                        best = new(off, label, $"{label}={fmt}", fmt, d, score);
                    }
                }
            }

            // 2. Float32 (BE / LE)
            if (slice.Length >= 4)
            {
                foreach (bool be in preferBigEndian ? new[] { true, false } : new[] { false, true })
                {
                    var bytes4 = slice[..4];
                    float f = be ? BinaryPrimitives.ReadSingleBigEndian(bytes4) : BinaryPrimitives.ReadSingleLittleEndian(bytes4);
                    if (!IsPlausibleGameplayFloat(f, bytes4, be, strictMantissa: !direct, out int q)) continue;
                    int score = q + (direct ? 16 : 6) + (be == preferBigEndian ? 6 : 0);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        string label = be ? "Float32 BE" : "Float32 LE";
                        string fmt = FormatScalarDouble(f);
                        best = new(off, label, $"{label}={fmt}", fmt, f, score);
                    }
                }
            }

            // 3. Int32 (BE / LE)
            if (slice.Length >= 4 && (direct || (off <= 4 && tail[off - 1] <= 0x1F)))
            {
                foreach (bool be in preferBigEndian ? new[] { true, false } : new[] { false, true })
                {
                    int v = be ? BinaryPrimitives.ReadInt32BigEndian(slice[..4]) : BinaryPrimitives.ReadInt32LittleEndian(slice[..4]);
                    if (!IsPlausibleGameplayInt32(v, direct, out int q)) continue;
                    int score = q + (direct ? 16 : 2) + (be == preferBigEndian ? 5 : 0);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        string label = be ? "Int32 BE" : "Int32 LE";
                        string fmt = v.ToString(CultureInfo.InvariantCulture);
                        best = new(off, label, $"{label}={fmt}", fmt, v, score);
                    }
                }
            }
        }

        return bestScore >= 20;
    }

    static bool IsPlausibleGameplayDouble(double d, ReadOnlySpan<byte> raw8, bool bigEndian, bool strictMantissa, out int quality)
    {
        quality = 0;
        if (!double.IsFinite(d)) return false;
        double abs = Math.Abs(d);
        if (abs < 0.01 || abs > 10_000_000d) return false;
        // Reject tiny subnormals or accidental float encodings with crazy exponents.
        ulong bits = bigEndian ? BinaryPrimitives.ReadUInt64BigEndian(raw8) : BinaryPrimitives.ReadUInt64LittleEndian(raw8);
        int trailingZeroBits = System.Numerics.BitOperations.TrailingZeroCount(bits);
        bool nearInt = Math.Abs(d - Math.Round(d)) < 1e-6;
        if (strictMantissa && !nearInt && trailingZeroBits < 16)
            return false;

        quality = 24;
        if (nearInt) quality += 16;
        else if (trailingZeroBits >= 20) quality += 10;
        if (d > 0 && abs is >= 2 and <= 1_000_000) quality += 8;
        return true;
    }

    static bool IsPlausibleGameplayFloat(float f, ReadOnlySpan<byte> raw4, bool bigEndian, bool strictMantissa, out int quality)
    {
        quality = 0;
        if (!float.IsFinite(f)) return false;
        float abs = Math.Abs(f);
        if (abs < 0.01f || abs > 10_000_000f) return false;
        uint bits = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(raw4) : BinaryPrimitives.ReadUInt32LittleEndian(raw4);
        int trailingZeroBits = System.Numerics.BitOperations.TrailingZeroCount(bits);
        bool nearInt = Math.Abs(f - MathF.Round(f)) < 1e-4f;
        if (strictMantissa && !nearInt && trailingZeroBits < 10)
            return false;

        quality = 22;
        if (nearInt) quality += 14;
        else if (trailingZeroBits >= 12) quality += 8;
        if (f > 0 && abs is >= 2 and <= 1_000_000) quality += 8;
        return true;
    }

    static bool IsPlausibleGameplayInt32(int v, bool direct, out int quality)
    {
        quality = 0;
        if (direct)
        {
            if (v is < -1_000_000 or > 10_000_000) return false;
            quality = v == 0 ? 18 : Math.Abs(v) is >= 2 and <= 1_000_000 ? 32 : 24;
            return true;
        }
        // Tagged non-direct Int32 requires stricter sanity bounds to avoid decoding tag/offset bytes as small ints.
        if (v is < 2 or > 1_000_000 || (v & 0xFFFF) == 0) return false;
        quality = 22;
        return true;
    }

    static bool LooksLikeAsciiText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2) return false;
        int letters = 0;
        foreach (byte b in bytes)
            if (IsAsciiLetter(b)) letters++;
        return letters >= 2 && letters * 2 >= bytes.Length;
    }

    static string FormatScalarDouble(double value)
    {
        double rounded = Math.Round(value);
        if (Math.Abs(value - rounded) < 1e-5 && Math.Abs(rounded) <= 9_000_000_000_000_000d)
            return ((long)rounded).ToString(CultureInfo.InvariantCulture);
        return Math.Round(value, 4).ToString("G6", CultureInfo.InvariantCulture);
    }

    static int ScoreCandidate(string identifier, string encodingName, DecodedScalar scalar, bool gameplay, bool isLengthPrefixed, int prefixWidth)
    {
        int score = scalar.QualityScore;
        if (encodingName is "us-ascii" or "utf-8") score += 20;
        if (isLengthPrefixed && prefixWidth >= 4) score += 14;
        if (gameplay) score += 35;
        if (NoiseIdentifiers.Contains(identifier)) score -= 30;
        if (identifier.Length is >= 4 and <= 24) score += 6;
        if (identifier.All(c => char.IsAsciiLetterLower(c) || c == '_')) score += 6;
        if (scalar.PrimaryValue is { } v && v > 0 && Math.Abs(v) is >= 2 and <= 1_000_000) score += 8;
        return score;
    }

    static bool IsGameplayIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || NoiseIdentifiers.Contains(identifier)) return false;
        string token = EngineFieldNames.GameplayToken(identifier);
        if (token.Length == 0) return false;
        return EngineFieldNames.ResourceClue(token) != null
            || EngineFieldNames.IsCurrentHealth(token)
            || EngineFieldNames.IsMaximumHealth(token)
            || EngineFieldNames.IsMoney(token)
            || EngineFieldNames.IsInventoryQuantity(identifier)
            || TrainerCatalog.IsRecognizedGameplayKey(token)
            || token is "carbonium" or "ironium" or "titanium" or "cobalt" or "uranium" or "palladium"
                or "steel" or "iron" or "copper" or "coal" or "water" or "oil" or "plasma" or "biomass"
                or "ore" or "wood" or "stone" or "food" or "fuel" or "power" or "electricity" or "research"
                or "science" or "crystal" or "crystals" or "shard" or "shards" or "essence" or "souls"
                or "metal" or "scrap" or "ammo" or "energy" or "shield" or "armor" or "stamina" or "mana";
    }

    static bool IsAssetOrPathLike(string value)
    {
        if (value.Contains('/') || value.Contains('\\') || value.Contains("://", StringComparison.Ordinal))
            return true;
        foreach (string ext in AssetExtensions)
            if (value.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static bool TryDecodeCleanLengthPrefixedIdentifier(ReadOnlySpan<byte> bytes, out string identifier, out string encodingName)
    {
        identifier = "";
        encodingName = "";
        bool allAscii = true;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] >= 128) { allAscii = false; break; }
        }
        if (allAscii)
        {
            if (TryDecodeCleanAscii(bytes, out identifier))
            {
                encodingName = "us-ascii";
                return true;
            }
            return false;
        }
        if (TryDecodeCleanUtf8(bytes, out identifier))
        {
            encodingName = "utf-8";
            return true;
        }
        return false;
    }

    static bool TryDecodeCleanAscii(ReadOnlySpan<byte> bytes, out string word)
    {
        word = "";
        if (bytes.Length is < 3 or > 48 || !IsAsciiLetter(bytes[0])) return false;
        int letters = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (IsAsciiLetter(b)) { letters++; continue; }
            if (b is (>= (byte)'0' and <= (byte)'9') or (byte)'_' or (byte)'-' or (byte)'.' or (byte)' ') continue;
            return false;
        }
        if (letters < 2) return false;
        // Reject leading/trailing spaces or consecutive dots/spaces.
        if (bytes[^1] == (byte)' ' || bytes[^1] == (byte)'.') return false;
        string s = Encoding.ASCII.GetString(bytes);
        if (s.All(c => char.IsAsciiHexDigit(c)) && s.Length >= 8) return false;
        word = s;
        return true;
    }

    static bool TryDecodeCleanUtf8(ReadOnlySpan<byte> bytes, out string word)
    {
        word = "";
        try
        {
            string s = Utf8.GetString(bytes);
            if (s.Length is < 2 or > 32) return false;
            if (!IsCleanUnicodeIdentifier(s, allowMixedAscii: true)) return false;
            if (!Utf8.GetBytes(s).AsSpan().SequenceEqual(bytes)) return false;
            word = s;
            return true;
        }
        catch (DecoderFallbackException) { return false; }
        catch (EncoderFallbackException) { return false; }
    }

    static bool TryDecodeStrictLegacyCjk(ReadOnlySpan<byte> bytes, int codePage, Encoding encoding, out string word)
    {
        word = "";
        // Reject odd-length byte runs or any ASCII / Shift-JIS halfwidth katakana soup (e.g. "cﾋ" = 0x63 0xCB).
        if (bytes.Length < 4 || bytes.Length > 32 || (bytes.Length & 1) != 0) return false;
        for (int i = 0; i < bytes.Length; i += 2)
        {
            byte lead = bytes[i];
            byte trail = bytes[i + 1];
            bool validPair = codePage switch
            {
                // GBK / GB2312 Level-1 common Hanzi + punctuation/kana block
                936 => lead is >= 0xA1 and <= 0xF7 && trail is >= 0xA1 and <= 0xFE,
                // Big5 common CJK block
                950 => lead is >= 0xA4 and <= 0xC6 && (trail is >= 0x40 and <= 0x7E or >= 0xA1 and <= 0xFE),
                // Shift-JIS double-byte fullwidth Kana / JIS Level-1 Kanji (strictly excludes 0xA1..0xDF halfwidth noise!)
                932 => (lead is >= 0x81 and <= 0x9F or >= 0xE0 and <= 0xEA)
                       && (trail is >= 0x40 and <= 0xFC && trail != 0x7F),
                _ => false
            };
            if (!validPair) return false;
        }
        try
        {
            string s = encoding.GetString(bytes);
            if (s.Length is < 2 or > 16) return false;
            // Require every character to be CJK / Hiragana / Fullwidth Katakana (or Japanese prolonged sound mark 'ー' \u30FC).
            if (!s.All(IsCleanCjkOrKana)) return false;
            if (!encoding.GetBytes(s).AsSpan().SequenceEqual(bytes)) return false;
            word = s;
            return true;
        }
        catch (DecoderFallbackException) { return false; }
        catch (EncoderFallbackException) { return false; }
    }

    static bool TryDecodeWideAscii(ReadOnlySpan<byte> bytes, Encoding encoding, out string word)
    {
        word = "";
        try
        {
            string s = encoding.GetString(bytes);
            if (s.Length is < 3 or > 32 || !char.IsAsciiLetter(s[0])) return false;
            if (!s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ' ') || s.Count(char.IsAsciiLetter) < 2)
                return false;
            word = s;
            return true;
        }
        catch (DecoderFallbackException) { return false; }
    }

    static bool TryDecodeStrictWideCjk(ReadOnlySpan<byte> bytes, Encoding encoding, out string word)
    {
        word = "";
        // Require >= 3 UTF-16 CJK characters (>= 6 bytes) to eliminate random 4-byte binary words landing in U+4E00..U+9FFF (e.g. "簁仝").
        if (bytes.Length < 6) return false;
        try
        {
            string s = encoding.GetString(bytes);
            if (s.Length is < 3 or > 16 || !s.All(IsCleanCjkOrKana)) return false;
            word = s;
            return true;
        }
        catch (DecoderFallbackException) { return false; }
    }

    static bool IsCleanUnicodeIdentifier(string word, bool allowMixedAscii)
    {
        if (word.Length is < 2 or > 32) return false;
        bool hasCjk = false, hasAscii = false;
        int letters = 0;
        for (int i = 0; i < word.Length; i++)
        {
            char c = word[i];
            if (c is >= '\uFF61' and <= '\uFF9F') return false; // Never admit halfwidth katakana noise
            if (IsCleanCjkOrKana(c)) { hasCjk = true; letters++; continue; }
            if (char.IsAsciiLetter(c)) { hasAscii = true; letters++; continue; }
            if (char.IsAsciiDigit(c) || c is '_' or '-' or ' ') continue;
            return false;
        }
        if (letters < 2) return false;
        if (!allowMixedAscii && hasCjk && hasAscii) return false;
        if (hasCjk && hasAscii && word.Length <= 3) return false; // Reject 2-3 char mixed soup like "cﾋ"
        return char.IsAsciiLetter(word[0]) || IsCleanCjkOrKana(word[0]);
    }

    static bool IsCleanCjkOrKana(char c) =>
        c is (>= '\u3041' and <= '\u3096')
            or (>= '\u30A1' and <= '\u30FA')
            or '\u30FC'
            or (>= '\u4E00' and <= '\u9FFF');

    static bool IsAsciiLetter(byte b) => b is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z');

    static bool HasWideAscii(ReadOnlySpan<byte> bytes, bool little)
    {
        for (int i = little ? 1 : 0; i < bytes.Length; i += 2) if (bytes[i] != 0) return false;
        return true;
    }
}
