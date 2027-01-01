using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CheatL.Core.SaveFiles;

public enum SaveScalarType { Int16, Int32, Int64, Float32 }
public enum SaveByteOrder { Little, Big }
public sealed record SaveByteChange(int FileOffset, string Before, string After);
public sealed record SaveDiffEvidence(int BytesA, int BytesB, string ShaA, string ShaB, string HeaderA, string HeaderB,
    string Status, int? ChangedBytes, int? ChangedTailBytes, IReadOnlyList<SaveByteChange> Changes, bool Truncated);

/// <summary>Observes aligned scalars in two bounded, immutable, local file snapshots.</summary>
public static class SaveFileBinaryDiff
{
    public const int MaximumMatches = 256;
    static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    static readonly Regex VisibleTerms = new(@"[A-Za-z][A-Za-z0-9_]{0,63}", RegexOptions.CultureInvariant);
    static readonly HashSet<string> StructuralWords = new(StringComparer.OrdinalIgnoreCase)
        { "health", "mana", "energy", "inventory", "gold", "level", "player", "version", "save", "count", "money", "score" };

    static string Header(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0x1f, 0x8b, 8 })) return "gzip";
        if (bytes.Length >= 2 && (bytes[0] & 15) == 8 && (bytes[0] >> 4) <= 7 && (bytes[0] * 256 + bytes[1]) % 31 == 0)
            return "zlib";
        return "unknown";
    }

    public static string Describe(SaveDocument document)
    {
        var bytes = document.Snapshot.Bytes;
        // Only a fixed vocabulary leaves the local preview. Arbitrary strings can contain account names or keys.
        string sample = System.Text.Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 2048));
        string[] words = VisibleTerms.Matches(sample).Select(m => m.Value).Where(StructuralWords.Contains)
            .Select(s => s.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal).ToArray();
        string extension = Path.GetExtension(document.FilePath).ToLowerInvariant();
        if (!Regex.IsMatch(extension, @"^\.[a-z0-9]{1,8}$", RegexOptions.CultureInvariant)) extension = "未知";
        return $"扩展名 {extension}，{bytes.Length} 字节，压缩头 {Header(bytes)}。前 2 KiB 出现的结构词："
            + (words.Length == 0 ? "无" : string.Join("、", words)) + "。字段含义和校验规则待核。";
    }

    public static string LocalHeaderHex(SaveDocument document) =>
        Convert.ToHexString(document.Snapshot.Bytes.AsSpan(0, Math.Min(16, document.Snapshot.Bytes.Length)));

    // Structural paths come from the format readers, never inferred from byte offsets.
    public static IReadOnlyList<SaveFieldChange> CompareFields(SaveDocument before, string secondFile)
    {
        if (!before.Snapshot.Matches(SaveFormatDetector.ReadSnapshot(before.FilePath)))
            throw new IOException("前档已变化，请重新打开后比较。");
        var after = SaveFormatDetector.Open(secondFile);
        if (before.Format != after.Format || before.Format == SaveFormat.Unknown)
            throw new InvalidDataException("需要两个相同结构格式的存档。");
        static IEnumerable<SaveFieldNode> Leaves(IEnumerable<SaveFieldNode> nodes)
        {
            foreach (var node in nodes)
                if (node.Children.Count == 0) yield return node;
                else foreach (var child in Leaves(node.Children)) yield return child;
        }
        static Dictionary<string, SaveFieldNode> Unique(SaveDocument doc) =>
            Leaves(doc.Fields).GroupBy(n => n.Path, StringComparer.Ordinal).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal);
        var left = Unique(before);
        var right = Unique(after);
        var found = new List<(int Rank, SaveFieldChange Change)>();
        foreach (var (path, node) in left)
        {
            if (!right.TryGetValue(path, out var next) || node.RawValue == next.RawValue) continue;
            bool numeric = double.TryParse(node.RawValue, NumberStyles.Float, Culture, out var a)
                && double.TryParse(next.RawValue, NumberStyles.Float, Culture, out var b)
                && double.IsFinite(a) && double.IsFinite(b) && a != b;
            int rank = SaveFieldTranslator.ComputePriorityScore(node, SaveFieldTranslator.TranslateField(node));
            if (numeric) rank += 100;
            if (SaveFieldTranslator.IsMetadata(path)) rank -= 400;
            found.Add((rank, new(path, node.RawValue, next.RawValue)));
        }
        return found.OrderByDescending(c => c.Rank).ThenBy(c => c.Change.Path, StringComparer.Ordinal)
            .Select(c => c.Change).ToArray();
    }

    public static SaveDiffEvidence Compare(SaveDocument before, string secondFile, SaveScalarType type,
        SaveByteOrder order, string? beforeFilter = null, string? afterFilter = null)
    {
        var current = SaveFormatDetector.ReadSnapshot(before.FilePath);
        if (!before.Snapshot.Matches(current)) throw new IOException("前档已变化，请重新打开后比较。");
        string normalizedSecond = SavePaths.Normalize(secondFile);
        var second = SaveFormatDetector.ReadSnapshot(normalizedSecond);
        // When both saves are verified whole-file compressed binary archives (e.g. GZip/Zlib/Zstd/LZ4),
        // compare their verified decompressed payloads so offsets map directly to editable inner fields.
        if (BinarySaveSchema.TryGetVerifiedCompressedPayload(before, out byte[] innerA, out _, out string tagA))
        {
            try
            {
                var parsedB = SaveFormatDetector.Parse(normalizedSecond, second.Bytes);
                if (parsedB.Format == SaveFormat.Compressed
                    && parsedB.VerifiedEnvelopeWrap != null
                    && parsedB.BinaryInspection is { Streams.Count: 1 }
                    && parsedB.BinaryInspection.Streams[0].Payload is { Length: > 0 } innerB)
                {
                    string tagB = string.IsNullOrWhiteSpace(parsedB.BinaryInspection.Streams[0].Tag)
                        ? "compressed"
                        : parsedB.BinaryInspection.Streams[0].Tag.ToLowerInvariant();
                    return CompareBytes(innerA, innerB, current.Sha256, second.Sha256,
                        tagA.ToLowerInvariant(), tagB, allowCompressedHeader: true, type, order, beforeFilter, afterFilter);
                }
            }
            catch (InvalidDataException) { }
        }
        return Compare(current, second, type, order, beforeFilter, afterFilter);
    }

    static SaveDiffEvidence Compare(SaveFileSnapshot first, SaveFileSnapshot second, SaveScalarType type,
        SaveByteOrder order, string? beforeFilter, string? afterFilter) =>
        CompareBytes(first.Bytes, second.Bytes, first.Sha256, second.Sha256,
            Header(first.Bytes), Header(second.Bytes), allowCompressedHeader: false, type, order, beforeFilter, afterFilter);

    static SaveDiffEvidence CompareBytes(byte[] a, byte[] b, string shaA, string shaB,
        string headerA, string headerB, bool allowCompressedHeader, SaveScalarType type,
        SaveByteOrder order, string? beforeFilter, string? afterFilter)
    {
        int width = type switch { SaveScalarType.Int16 => 2, SaveScalarType.Int64 => 8,
            SaveScalarType.Int32 or SaveScalarType.Float32 => 4, _ => throw new ArgumentOutOfRangeException(nameof(type)) };
        if (!Enum.IsDefined(order)) throw new ArgumentOutOfRangeException(nameof(order));
        long? beforeBits = ReadFilter(beforeFilter, type), afterBits = ReadFilter(afterFilter, type);
        var samples = new List<SaveByteChange>();
        int changed = 0, tail = 0;
        bool truncated = false;
        SaveDiffEvidence Result(string status) => new(a.Length, b.Length, shaA, shaB,
            headerA, headerB, status, status == "length_mismatch" ? null : changed,
            status == "length_mismatch" ? null : tail, samples, truncated);
        if (a.Length != b.Length) return Result("length_mismatch");
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) { changed++; if (i >= a.Length - 4) tail++; }
        if (!allowCompressedHeader && (headerA != "unknown" || headerB != "unknown")) return Result("compressed_header");
        if (changed == 0) return Result("identical");
        bool little = order == SaveByteOrder.Little;
        var buckets = new[] { new List<SaveByteChange>(), new(), new() };
        int matches = 0;
        for (int i = 0; i <= a.Length - width; i += width)
        {
            var left = a.AsSpan(i, width);
            var right = b.AsSpan(i, width);
            if (left.SequenceEqual(right)) continue;
            long old = Bits(left, little), updated = Bits(right, little);
            if (type == SaveScalarType.Float32)
            {
                float oldValue = AsFloat(old), newValue = AsFloat(updated);
                if (!float.IsFinite(oldValue) || !float.IsFinite(newValue) || oldValue == newValue
                    || beforeBits.HasValue && oldValue != AsFloat(beforeBits.Value)
                    || afterBits.HasValue && newValue != AsFloat(afterBits.Value)) continue;
            }
            else if (beforeBits.HasValue && beforeBits.Value != old || afterBits.HasValue && afterBits.Value != updated) continue;
            // A dense header must not crowd late, plausible changes out of the 256-row preview.
            double from = type == SaveScalarType.Float32 ? AsFloat(old) : (double)old;
            double to = type == SaveScalarType.Float32 ? AsFloat(updated) : (double)updated;
            double magnitude = Math.Max(Math.Abs(from), Math.Abs(to));
            bool metadata = magnitude is >= 946684800 and <= 4102444800
                or >= 946684800000 and <= 4102444800000 || magnitude > 1e13 || magnitude < 1e-8;
            int bucket = metadata ? 2 : Math.Abs(to - from) <= 100000 && magnitude <= 1e8 ? 0 : 1;
            matches++;
            if (buckets[bucket].Count < MaximumMatches)
                buckets[bucket].Add(new(i, Format(old, type), Format(updated, type)));
        }
        samples.AddRange(buckets.SelectMany(b => b).Take(MaximumMatches));
        truncated = matches > MaximumMatches;
        return Result("aligned");
    }

    static long Bits(ReadOnlySpan<byte> span, bool little) => span.Length switch
    {
        2 => little ? BinaryPrimitives.ReadInt16LittleEndian(span) : BinaryPrimitives.ReadInt16BigEndian(span),
        4 => little ? BinaryPrimitives.ReadInt32LittleEndian(span) : BinaryPrimitives.ReadInt32BigEndian(span),
        _ => little ? BinaryPrimitives.ReadInt64LittleEndian(span) : BinaryPrimitives.ReadInt64BigEndian(span)
    };

    static float AsFloat(long bits) => BitConverter.Int32BitsToSingle((int)bits);
    static string Format(long bits, SaveScalarType type) => type == SaveScalarType.Float32
        ? AsFloat(bits).ToString("R", Culture) : bits.ToString(Culture);

    static long? ReadFilter(string? text, SaveScalarType type)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (type == SaveScalarType.Float32 && float.TryParse(text, NumberStyles.Float, Culture, out var f) && float.IsFinite(f))
            return BitConverter.SingleToInt32Bits(f);
        if (type != SaveScalarType.Float32 && long.TryParse(text, NumberStyles.Integer, Culture, out long i)
            && (type != SaveScalarType.Int16 || i is >= short.MinValue and <= short.MaxValue)
            && (type != SaveScalarType.Int32 || i is >= int.MinValue and <= int.MaxValue)) return i;
        throw new InvalidDataException($"请输入 {type} 范围内的有限数值，或留空。");
    }
}
