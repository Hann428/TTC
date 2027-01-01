// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;

namespace CheatL.Core.SaveFiles;

public sealed record SaveClusterValue(long Value, int RelativeOffset, string Type, int Width);

public sealed record SaveClusterMatch(
    int FileOffset,
    int SpanBytes,
    IReadOnlyList<SaveClusterValue> Values,
    string ContextHex,
    bool UniformWidth)
{
    public int StreamNumber { get; init; }
    public string StreamTag { get; init; } = "";
    public string Location => StreamNumber == 0 ? $"文件 +0x{FileOffset:X}" : $"内嵌流 #{StreamNumber} ({StreamTag}) +0x{FileOffset:X}";
}

public sealed record SaveMemoryMatch(
    ulong Address,
    bool Exact,
    int MatchedBytes,
    int TotalBytes);

/// <summary>
/// A high-salience numeric value extracted from an unpacked save file (including Zstd/LZ4 binary streams)
/// for one-click Page 2 multi-value live-memory anchoring.
/// </summary>
public sealed record SaveAnchorValue(
    string Key,
    string ValueText,
    double NumericValue,
    string ScalarType,
    string Location,
    int Priority);

/// <summary>
/// Bounded, strictly read-only bidirectional save-file and process-memory cross-referencer.
/// Locates multi-value numeric clusters (2-byte Int16/UInt16 and 4-byte Int32/Float32) in binary
/// save snapshots and cross-matches their byte layouts against live process memory without writing.
/// </summary>
public static class SaveMemoryCrossReferencer
{
    public const int MaxSaveBytes = 32 * 1024 * 1024;
    public const int MaxWindowBytes = 4096;
    public const int MaxResults = 256;
    const int ChunkBytes = 64 * 1024;
    const int MaxRawHits = 250_000;

    static readonly char[] TokenSeparators = [',', '，', ';', '；', ' ', '\t', '/'];

    readonly record struct RawHit(int Offset, int ValueIndex, string Type, int Width);

    public static IReadOnlyList<long> ParseQueryValues(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var parts = raw.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var values = new List<long>(parts.Length);
        foreach (string part in parts)
        {
            if (!long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
                throw new FormatException($"无法解析数值「{part}」，请输入以逗号或空格分隔的整数。");
            values.Add(v);
        }
        return values;
    }

    /// <summary>
    /// Extracts up to <paramref name="maxValues"/> distinct, high-salience numeric anchors from an opened
    /// save document (including unpacked Zstd/PrefixedZstd/LZ4 binary streams and structured compressed saves)
    /// for one-click Page 2 multi-value live-memory anchoring. Strictly read-only.
    /// </summary>
    public static IReadOnlyList<SaveAnchorValue> ExtractAnchorValuesFromSave(
        SaveDocument document,
        int maxValues = 6)
    {
        ArgumentNullException.ThrowIfNull(document);
        int limit = Math.Clamp(maxValues, 1, NativeGroupedScanner.MaxValues);
        var pool = new List<SaveAnchorValue>();

        // 1. Decoded binary streams (Zstd / PrefixedZstd / LZ4 / Gzip / Zlib / raw binary)
        if (document.BinaryInspection is { Streams.Count: > 0 } inspection)
        {
            foreach (var stream in inspection.Streams)
            {
                var candidates = BinarySaveCandidateFields.ExtractCandidates(stream.Payload, origin: 0, maxResults: 48);
                foreach (var c in candidates)
                {
                    if (c.PrimaryNumericValue is not { } num || !double.IsFinite(num)) continue;
                    double abs = Math.Abs(num);
                    if (abs < 2 || abs > 10_000_000d) continue;
                    int score = c.PriorityScore + (c.IsGameplayKey ? 30 : 0) + (abs >= 10 ? 8 : 0);
                    string loc = $"内嵌流 #{stream.Number} ({stream.Tag}) +0x{c.ValueOffset:X}";
                    pool.Add(new SaveAnchorValue(c.Identifier, c.PrimaryNumericText, num, c.ScalarType, loc, score));
                }
            }
        }
        else if (document.Format == SaveFormat.Unknown && document.Snapshot.Bytes.Length >= 8)
        {
            var candidates = BinarySaveCandidateFields.ExtractCandidates(document.Snapshot.Bytes, origin: 0, maxResults: 48);
            foreach (var c in candidates)
            {
                if (c.PrimaryNumericValue is not { } num || !double.IsFinite(num)) continue;
                double abs = Math.Abs(num);
                if (abs < 2 || abs > 10_000_000d) continue;
                int score = c.PriorityScore + (c.IsGameplayKey ? 30 : 0) + (abs >= 10 ? 8 : 0);
                pool.Add(new SaveAnchorValue(c.Identifier, c.PrimaryNumericText, num, c.ScalarType, $"文件 +0x{c.ValueOffset:X}", score));
            }
        }

        // 2. Structured save fields (e.g. Zstd/LZ4-compressed JSON/XML/INI, GVAS, SQLite, or editable binary summary slots)
        CollectStructuredAnchors(document.Fields, pool);

        if (pool.Count == 0) return [];

        // If the save already yields >= 2 recognized gameplay keys, avoid polluting the multi-value
        // memory anchor query with non-gameplay header/metadata strings (e.g. file magic at +0x0).
        string? first = null;
        bool gameplayOnly = false;
        foreach (var item in pool)
        {
            if (item.Priority < 100) continue;
            first ??= item.ValueText;
            if (!StringComparer.OrdinalIgnoreCase.Equals(first,item.ValueText)) { gameplayOnly=true; break; }
        }
        if (gameplayOnly) pool.RemoveAll(x => x.Priority < 100);
        var ranked = pool.OrderByDescending(x=>x.Priority).ThenByDescending(x=>Math.Abs(x.NumericValue));
        List<SaveAnchorValue>? fallback = null;
        var result = new List<SaveAnchorValue>(limit);
        var seenValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in ranked)
        {
            if (result.Count >= limit) break;
            if (seenValues.Contains(item.ValueText)) continue;
            // Prefer distinct field names first so multi-value anchoring spans multiple gameplay stats.
            if (!seenKeys.Add(item.Key))
            {
                // A fallback only matters while all selected rows share one field.
                // Keep at most limit-1 alternatives, without exhausting the value for another field.
                if (result.Count == 1 && (fallback?.Count ?? 0) < limit-1)
                {
                    fallback ??= new(limit-1);
                    bool duplicate = false;
                    foreach (var other in fallback)
                        if (StringComparer.OrdinalIgnoreCase.Equals(other.ValueText,item.ValueText)) { duplicate=true; break; }
                    if (!duplicate) fallback.Add(item);
                }
                continue;
            }
            seenValues.Add(item.ValueText);
            result.Add(item);
        }

        // If fewer than 2 distinct keys were found, allow distinct values from the same key family.
        if (result.Count == 1 && fallback != null) result.AddRange(fallback);
        return result;
    }

    static void CollectStructuredAnchors(IReadOnlyList<SaveFieldNode> nodes, List<SaveAnchorValue> pool)
    {
        foreach (var node in nodes)
        {
            if (node.Children is { Count: > 0 })
            {
                CollectStructuredAnchors(node.Children, pool);
                continue;
            }
            if (node.ValueType is "静态观察" or "相邻数值候选" or "重复记录候选" or "可读文本" or "字节")
                continue;
            if (!double.TryParse(node.RawValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double num)
                || !double.IsFinite(num))
                continue;
            double abs = Math.Abs(num);
            if (abs < 2 || abs > 10_000_000d) continue;
            // Skip Unix timestamps or version-like keys
            string key = EngineFieldNames.SemanticKey(node.DisplayKey);
            if (key.Length == 0) key = node.DisplayKey;
            string token = EngineFieldNames.GameplayToken(key);
            if (token.Contains("time", StringComparison.Ordinal) && abs > 1_000_000) continue;
            if (token is "version" or "build" or "appid" or "seed" or "uid" or "uuid" or "id" or "index") continue;

            bool gameplay = EngineFieldNames.ResourceClue(token) != null
                || EngineFieldNames.IsCurrentHealth(token)
                || EngineFieldNames.IsMoney(token)
                || TrainerCatalog.IsRecognizedGameplayKey(token)
                || EngineFieldNames.IsInventoryQuantity(node.Path);

            int score = (gameplay ? 85 : 40) + (abs is >= 10 and <= 1_000_000 ? 10 : 0);
            string formatted = Math.Abs(num - Math.Round(num)) < 1e-5
                ? ((long)Math.Round(num)).ToString(CultureInfo.InvariantCulture)
                : Math.Round(num, 4).ToString("G6", CultureInfo.InvariantCulture);
            pool.Add(new SaveAnchorValue(key, formatted, num, node.ValueType, node.Path, score));
        }
    }

    public static IReadOnlyList<SaveClusterMatch> FindValueClusterInSave(
        SaveDocument document,
        IReadOnlyList<long> values,
        int maxWindowBytes = 128,
        bool include16Bit = true,
        bool include32Bit = true)
    {
        ArgumentNullException.ThrowIfNull(document);
        var fileMatches = FindValueClusterInSave(document.Snapshot.Bytes, values, maxWindowBytes, include16Bit, include32Bit);
        if (document.BinaryInspection is not { Streams.Count: > 0 } inspection) return fileMatches;
        var matches = fileMatches.ToList();
        foreach (var stream in inspection.Streams)
            matches.AddRange(FindValueClusterInSave(stream.Payload, values, maxWindowBytes, include16Bit, include32Bit)
                .Select(match => match with { StreamNumber = stream.Number, StreamTag = stream.Tag }));
        return matches.OrderByDescending(m => m.UniformWidth).ThenBy(m => m.SpanBytes)
            .ThenBy(m => m.StreamNumber).ThenBy(m => m.FileOffset).Take(MaxResults).ToArray();
    }

    public static IReadOnlyList<SaveMemoryMatch> CrossMatchSaveClusterToMemory(
        IMemorySource memory,
        SaveDocument document,
        int saveOffset,
        int clusterSpanBytes,
        int maxReadBytes = 64 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(document);
        return CrossMatchSaveClusterToMemory(memory, document.Snapshot.Bytes, saveOffset, clusterSpanBytes, maxReadBytes);
    }

    public static IReadOnlyList<SaveMemoryMatch> CrossMatchSaveClusterToMemory(
        IMemorySource memory,
        SaveDocument document,
        SaveClusterMatch cluster,
        int maxReadBytes = 64 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(cluster);
        byte[] sourceBytes;
        if (cluster.StreamNumber == 0)
        {
            sourceBytes = document.Snapshot.Bytes;
        }
        else
        {
            var stream = document.BinaryInspection?.Streams.FirstOrDefault(s => s.Number == cluster.StreamNumber)
                ?? throw new InvalidOperationException($"未找到内嵌流 #{cluster.StreamNumber} 的已解压载荷。");
            sourceBytes = stream.Payload;
        }
        int span = Math.Max(4, cluster.SpanBytes);
        if (cluster.FileOffset < 0 || cluster.FileOffset > sourceBytes.Length - span)
            return [];
        return CrossMatchSaveClusterToMemory(memory, sourceBytes, cluster.FileOffset, span, maxReadBytes);
    }

    public static IReadOnlyList<SaveClusterMatch> FindValueClusterInSave(
        byte[] saveBytes,
        IReadOnlyList<long> values,
        int maxWindowBytes = 128,
        bool include16Bit = true,
        bool include32Bit = true)
    {
        ArgumentNullException.ThrowIfNull(saveBytes);
        ArgumentNullException.ThrowIfNull(values);
        if (saveBytes.Length > MaxSaveBytes
            || values.Count is < 2 or > 16
            || maxWindowBytes is < 2 or > MaxWindowBytes
            || (!include16Bit && !include32Bit))
            throw new ArgumentOutOfRangeException(nameof(values), "数值数量（需 2–16 项）、文件大小或窗口超出限制。");

        var hits = new List<RawHit>();
        for (int p = 0; p < saveBytes.Length; p++)
        {
            for (int i = 0; i < values.Count; i++)
            {
                long v = values[i];
                if (include32Bit && p <= saveBytes.Length - 4)
                {
                    int raw32 = BinaryPrimitives.ReadInt32LittleEndian(saveBytes.AsSpan(p, 4));
                    if (v is >= int.MinValue and <= int.MaxValue && raw32 == v)
                    {
                        hits.Add(new(p, i, "Int32", 4));
                    }
                    else
                    {
                        float f = BitConverter.Int32BitsToSingle(raw32);
                        if (float.IsFinite(f)
                            && (v != 0 || raw32 == 0)
                            && Math.Abs(v) <= (1L << 24)
                            && (double)f == (double)v)
                            hits.Add(new(p, i, "Float32", 4));
                    }
                }
                if (include16Bit && p <= saveBytes.Length - 2)
                {
                    ushort raw16 = BinaryPrimitives.ReadUInt16LittleEndian(saveBytes.AsSpan(p, 2));
                    if (v is >= short.MinValue and <= short.MaxValue)
                    {
                        if (unchecked((short)raw16) == v) hits.Add(new(p, i, "Int16", 2));
                    }
                    else if (v is > short.MaxValue and <= ushort.MaxValue && raw16 == v)
                    {
                        hits.Add(new(p, i, "UInt16", 2));
                    }
                }
                if (hits.Count > MaxRawHits)
                    throw new InvalidOperationException("匹配过多，请选择更有区分度的数值（避免 0 或 1）。");
            }
        }

        var byOffset = new Dictionary<int, SaveClusterMatch>();
        for (int start = 0; start < hits.Count && byOffset.Count < MaxResults * 2; start++)
        {
            var first = hits[start];
            // Try matching preferring the same width as the anchor hit first, then mixed widths.
            if (!TryAssembleCluster(hits, start, first, values.Count, maxWindowBytes, preferWidth: first.Width, out var found)
                && !TryAssembleCluster(hits, start, first, values.Count, maxWindowBytes, preferWidth: 0, out found))
                continue;

            int end = found.Max(x => x.Offset + x.Width);
            int span = end - first.Offset;
            bool uniform = found.All(x => x.Width == found[0].Width);
            int contextStart = Math.Max(0, first.Offset - 16);
            int contextEnd = Math.Min(saveBytes.Length, end + 16);
            var candidate = new SaveClusterMatch(
                first.Offset,
                span,
                found.OrderBy(x => x.Offset)
                    .Select(x => new SaveClusterValue(values[x.ValueIndex], x.Offset - first.Offset, x.Type, x.Width))
                    .ToArray(),
                Convert.ToHexString(saveBytes.AsSpan(contextStart, contextEnd - contextStart)),
                uniform);

            if (!byOffset.TryGetValue(candidate.FileOffset, out var existing) || IsBetterCluster(candidate, existing))
                byOffset[candidate.FileOffset] = candidate;
        }

        return byOffset.Values
            .OrderByDescending(x => x.UniformWidth)
            .ThenBy(x => x.SpanBytes)
            .ThenBy(x => x.FileOffset)
            .Take(MaxResults)
            .ToArray();
    }

    static bool IsBetterCluster(SaveClusterMatch candidate, SaveClusterMatch existing)
    {
        if (candidate.UniformWidth != existing.UniformWidth) return candidate.UniformWidth;
        if (candidate.UniformWidth && candidate.Values[0].Width != existing.Values[0].Width)
            return candidate.Values[0].Width > existing.Values[0].Width; // Prefer uniform Int32 over uniform Int16 at same offset
        return candidate.SpanBytes < existing.SpanBytes;
    }

    static bool TryAssembleCluster(
        List<RawHit> hits,
        int start,
        RawHit first,
        int valueCount,
        int maxWindowBytes,
        int preferWidth,
        out RawHit[] found)
    {
        var chosen = new RawHit?[valueCount];
        chosen[first.ValueIndex] = first;
        int filled = 1;
        for (int j = start + 1; j < hits.Count; j++)
        {
            var h = hits[j];
            if (h.Offset - first.Offset > maxWindowBytes) break;
            if (h.Offset + h.Width - first.Offset > maxWindowBytes) continue;
            if (preferWidth > 0 && h.Width != preferWidth) continue;
            if (chosen[h.ValueIndex].HasValue) continue;
            bool overlaps = false;
            for (int k = 0; k < valueCount; k++)
            {
                if (chosen[k] is { } existing && h.Offset < existing.Offset + existing.Width && existing.Offset < h.Offset + h.Width)
                {
                    overlaps = true;
                    break;
                }
            }
            if (overlaps) continue;
            chosen[h.ValueIndex] = h;
            filled++;
            if (filled == valueCount)
            {
                found = new RawHit[valueCount];
                for (int k = 0; k < valueCount; k++) found[k] = chosen[k]!.Value;
                return true;
            }
        }
        found = [];
        return false;
    }

    public static IReadOnlyList<SaveMemoryMatch> CrossMatchSaveClusterToMemory(
        IMemorySource memory,
        byte[] saveBytes,
        int saveOffset,
        int clusterSpanBytes,
        int maxReadBytes = 64 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(saveBytes);
        if (saveBytes.Length > MaxSaveBytes
            || saveOffset < 0
            || clusterSpanBytes is < 4 or > MaxWindowBytes
            || saveOffset > saveBytes.Length - clusterSpanBytes
            || maxReadBytes is < 1 or > 256 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(clusterSpanBytes));

        byte[] pattern = saveBytes.AsSpan(saveOffset, clusterSpanBytes).ToArray();
        // Require at least 2 distinct non-zero byte positions so trivial all-zero blocks cannot flood results.
        var nonzeroPositions = new List<int>(pattern.Length);
        for (int i = 0; i < pattern.Length; i++)
            if (pattern[i] != 0) nonzeroPositions.Add(i);
        if (nonzeroPositions.Count < 2) return [];

        // Pick two well-separated non-zero anchor bytes for fast prefiltering.
        int anchorA = nonzeroPositions[0];
        int anchorB = nonzeroPositions[^1];
        if (anchorB - anchorA < 2 && nonzeroPositions.Count >= 2)
            anchorB = nonzeroPositions[1];
        byte byteA = pattern[anchorA], byteB = pattern[anchorB];
        int minNonzeroMatches = Math.Max(2, (int)Math.Ceiling(nonzeroPositions.Count * 0.75));
        int minTotalMatches = Math.Max(pattern.Length - 2, (int)Math.Ceiling(pattern.Length * 0.75));

        var matches = new List<SaveMemoryMatch>();
        var seenAddresses = new HashSet<ulong>();
        long remaining = maxReadBytes;
        foreach (var region in memory.Regions())
        {
            if (remaining <= 0 || matches.Count >= MaxResults) break;
            int limit = (int)Math.Min(Math.Max(0, region.Length), remaining);
            int offset = 0;
            while (offset < limit && matches.Count < MaxResults && remaining > 0)
            {
                int count = (int)Math.Min(ChunkBytes, Math.Min(limit - offset, remaining));
                if (count < pattern.Length) break;
                if (region.Address > ulong.MaxValue - (ulong)offset
                    || region.Address + (ulong)offset > ulong.MaxValue - (ulong)count)
                    break;
                var data = new byte[count];
                if (memory.Read(region.Address + (ulong)offset, data, count))
                {
                    int stop = count - pattern.Length;
                    for (int i = 0; i <= stop && matches.Count < MaxResults; i++)
                    {
                        if (data[i + anchorA] != byteA || data[i + anchorB] != byteB) continue;
                        int matchedBytes = 0;
                        int matchedNonzero = 0;
                        for (int k = 0; k < pattern.Length; k++)
                        {
                            if (data[i + k] == pattern[k])
                            {
                                matchedBytes++;
                                if (pattern[k] != 0) matchedNonzero++;
                            }
                        }
                        if (matchedBytes < minTotalMatches || matchedNonzero < minNonzeroMatches) continue;
                        ulong addr = region.Address + (ulong)offset + (ulong)i;
                        if (seenAddresses.Add(addr))
                            matches.Add(new(addr, matchedBytes == pattern.Length, matchedBytes, pattern.Length));
                    }
                }
                remaining -= count;
                if (offset + count >= limit || remaining <= 0) break;
                offset += Math.Max(1, count - pattern.Length + 1);
            }
        }

        return matches
            .OrderByDescending(m => m.Exact)
            .ThenByDescending(m => m.MatchedBytes)
            .ThenBy(m => m.Address)
            .ToArray();
    }

    public static IReadOnlyList<int> CrossMatchMemoryToSave(
        IMemorySource memory,
        ulong memoryAddress,
        int spanBytes,
        byte[] saveBytes)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(saveBytes);
        if (saveBytes.Length > MaxSaveBytes
            || spanBytes is < 4 or > MaxWindowBytes
            || memoryAddress > ulong.MaxValue - (ulong)spanBytes)
            throw new ArgumentOutOfRangeException(nameof(spanBytes));

        var pattern = new byte[spanBytes];
        if (!memory.Read(memoryAddress, pattern, spanBytes)) return [];
        int nonzeroCount = 0;
        for (int i = 0; i < pattern.Length; i++)
            if (pattern[i] != 0) nonzeroCount++;
        if (nonzeroCount < 2) return [];

        var result = new List<int>();
        for (int i = 0; i <= saveBytes.Length - spanBytes && result.Count < MaxResults; i++)
            if (saveBytes.AsSpan(i, spanBytes).SequenceEqual(pattern)) result.Add(i);
        return result;
    }
}
