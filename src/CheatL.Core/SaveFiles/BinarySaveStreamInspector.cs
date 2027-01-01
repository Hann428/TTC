// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace CheatL.Core.SaveFiles;

public sealed record BinarySaveStream(int Number, string Tag, int FileOffset, int StoredBytes,
    int ExpandedBytes, string Verification)
{
    internal byte[] Payload { get; init; } = [];
}

public sealed record BinarySaveInspection(IReadOnlyList<BinarySaveStream> Streams, int ChunkCount,
    bool LimitReached, IReadOnlyList<string> ChecksumMatches);

/// <summary>Inspects a bounded file snapshot. Every offset is local to the file or a named inflated stream.</summary>
public static class BinarySaveStreamInspector
{
    public const int MaximumStreamBytes = 4 << 20;
    public const int MaximumTotalBytes = 16 << 20;
    public const int MaximumStreams = 128;
    const int MaximumChunks = 256;
    const int MaximumAttempts = 512;
    const string ReadOnly = "只读：外层重封装及校验范围未证实，推测字段不能安全回写。";

    sealed record Chunk(int Start, string Tag, int Data, int Length, int? Expanded, bool HasTrailingPad = false);
    sealed record Frame(byte[] Bytes, int Length, string Verification);
    sealed record RepackableStream(int Number, string Tag, int ChunkStart, int DataOffset,
        int StoredBytes, int ExpandedBytes, string Verification, byte[] OriginalFrame, byte[] Payload,
        bool UsesEvenPad = false, bool HasTrailingPad = false);
    enum BinaryEditKind { Int32Le, ByteCount }
    sealed record BinaryEditTarget(int StreamNumber, int Offset, BinaryEditKind Kind,
        int? SyncAsciiStream = null, int? SyncAsciiStart = null, int? SyncAsciiEnd = null);

    internal static SaveLayout Read(byte[] file) => Read(file, null, null, null);

    internal static SaveLayout VerifiedEnvelope(byte[] file, byte[] payload, string envelope, Func<byte[], byte[]>? wrap = null)
    {
        if (payload.Length > MaximumTotalBytes)
            return SaveLayout.ReadOnly(SaveFormat.Compressed, "只读（透明封装的二进制子流超过 16 MiB 结构分析预算）。");
        return Read(file, payload, envelope, null) with
        {
            Format = SaveFormat.Compressed,
            VerifiedEnvelopeWrap = wrap,
        };
    }

    static SaveLayout Read(byte[] file, byte[]? verified, string? envelope, int? anchoredInventoryStreamNumber)
    {
        if (file.Length < 8) return SaveLayout.ReadOnly(SaveFormat.Unknown, "只读（数据太短，无法识别结构）。");
        string readOnlyReason = verified == null ? ReadOnly : "只读：完整压缩封装已核验，内部二进制字段的类型及编码规则待确认。";
        var sums = Checksums(file);
        List<Chunk> chunks = verified == null ? ReadChunks(file, file.Length) : [];
        if (verified == null && sums.Any(s => s.StartsWith("尾 ", StringComparison.Ordinal)))
        {
            var withoutFooter = ReadChunks(file, file.Length - 4);
            if (withoutFooter.Count > chunks.Count) chunks = withoutFooter;
        }
        var streams = new List<BinarySaveStream>();
        var repackable = new Dictionary<int, RepackableStream>();
        var spans = new List<(int Start, int End)>();
        var diagnostics = new List<string>();
        var tree = new SaveTree(SaveFormat.Unknown, file);
        var fields = new List<SaveFieldNode>();
        int expanded = 0, attempts = 0;
        bool limited = chunks.Count == MaximumChunks;
        int Budget() => Math.Min(MaximumStreamBytes, MaximumTotalBytes - expanded);
        bool CanInspect() => streams.Count < MaximumStreams && Budget() > 0 && attempts < MaximumAttempts;
        int lastChunkEnd = chunks.Count > 0 ? chunks[^1].Data + chunks[^1].Length + (chunks[^1].HasTrailingPad ? 1 : 0) : 0;
        bool containerRepackSafe = verified == null && chunks.Count >= 2 && sums.Count == 0 && !limited
            && lastChunkEnd == file.Length
            && !HasHeaderSizeOrOffsetReference(file, chunks)
            && !SaveChecksumPatcher.TryDetectUnambiguous(file, out _);
        bool containerUsesEvenPad = chunks.Any(c => c.HasTrailingPad);

        BinarySaveStream Accept(int offset, string tag, Frame frame)
        {
            expanded += frame.Bytes.Length;
            var entry = new BinarySaveStream(streams.Count + 1, tag, offset, frame.Length, frame.Bytes.Length,
                frame.Verification) { Payload = frame.Bytes };
            streams.Add(entry);
            return entry;
        }

        if (verified != null)
        {
            Accept(0, envelope!, new Frame(verified, file.Length, envelope + " · 完整封装核验"));
            spans.Add((0, file.Length));
        }
        foreach (var chunk in chunks)
        {
            if (chunk.Expanded == null)
            {
                // In a TLV whose single length is the stored length, require an exact RFC 1951 end.
                var data = file.AsSpan(chunk.Data, chunk.Length);
                if (data.Length < 3 || Header(data) || (data[0] & 6) == 6) continue;
                if (!CanInspect()) { limited = true; continue; }
                attempts++;
                try
                {
                    if (SaveDeflateFrames.Verify(data, Budget()) > 0)
                    {
                        byte[] raw = CompressedSaveReader.Inflate(data);
                        Accept(chunk.Data, chunk.Tag, new(raw, data.Length, "raw-deflate · TLV 长度与帧边界"));
                        spans.Add((chunk.Data, chunk.Data + chunk.Length));
                    }
                }
                catch (InvalidDataException) { }
                continue;
            }
            spans.Add((chunk.Data, chunk.Data + chunk.Length));
            if (!CanInspect() || chunk.Expanded > Budget()) { limited = true; continue; }
            attempts++;
            Frame? framed = LengthFrame(file.AsSpan(chunk.Data, chunk.Length), chunk.Expanded.Value, Budget());
            if (framed == null) diagnostics.Add($"{chunk.Tag} @0x{chunk.Start:X}：帧结束、声明长度或校验未吻合。");
            else
            {
                var accepted = Accept(chunk.Data, chunk.Tag, framed);
                if (containerRepackSafe && CanRepackVerification(framed.Verification)
                    && chunk.Data == chunk.Start + 12 && chunk.Length == framed.Length)
                {
                    repackable[accepted.Number] = new RepackableStream(
                        accepted.Number, chunk.Tag, chunk.Start, chunk.Data, chunk.Length,
                        framed.Bytes.Length, framed.Verification,
                        file.AsSpan(chunk.Data, chunk.Length).ToArray(), framed.Bytes,
                        containerUsesEvenPad, chunk.HasTrailingPad);
                }
            }
        }

        // A length pair also occurs without a FourCC. A plausible prefix alone never admits a stream.
        // Look only in unclaimed space and require exact output and frame lengths.
        int chunkAt = 0;
        for (int p = 0; verified == null && p <= file.Length - 10; p++)
        {
            if (chunkAt < chunks.Count && p >= chunks[chunkAt].Start)
            {
                var chunk = chunks[chunkAt++];
                p = chunk.Data + chunk.Length - 1;
                continue;
            }
            int boundary = chunkAt < chunks.Count ? chunks[chunkAt].Start : file.Length;
            if (p > boundary - 10) continue;
            uint expected = U32(file.AsSpan(p)), stored = U32(file.AsSpan(p + 4));
            if (expected is 0 or > MaximumStreamBytes || stored < 2 || stored > boundary - p - 8
                || expected > stored * 128L || expected > Budget()) continue;
            if (!CanInspect() || attempts >= MaximumAttempts * 3 / 4) { limited = true; break; }
            attempts++;
            var frame = LengthFrame(file.AsSpan(p + 8, (int)stored), (int)expected, Budget());
            if (frame == null) continue;
            Accept(p + 8, "长度前缀", frame);
            spans.Add((p + 8, p + 8 + frame.Length));
            p += 7 + frame.Length;
        }
        spans.Sort((a, b) => a.Start.CompareTo(b.Start));

        // Skip declared compressed regions, including rejected frames. Do not rediscover their interiors.
        int nextSpan = 0;
        for (int p = 0; p < file.Length - 7; p++)
        {
            if (nextSpan < spans.Count && p >= spans[nextSpan].Start)
            {
                p = spans[nextSpan++].End - 1;
                continue;
            }
            if (!Header(file.AsSpan(p))) continue;
            if (!CanInspect()) { limited = true; break; }
            attempts++;
            int end = nextSpan < spans.Count ? spans[nextSpan].Start : file.Length;
            var enclosing = chunks.FirstOrDefault(c => c.Expanded == null && p >= c.Data && p < c.Data + c.Length);
            if (enclosing != null) end = Math.Min(end, enclosing.Data + enclosing.Length);
            var frame = StandardFrame(file.AsSpan(p, end - p), Budget());
            if (frame == null) continue;
            Accept(p, enclosing?.Tag ?? "独立", frame);
            p += frame.Length - 1;
        }

        var meta = new List<SaveFieldNode>();
        void Meta(string key, string value) =>
            meta.Add(tree.Leaf("/info/" + meta.Count, key, "静态观察", value, reason: readOnlyReason));
        Meta("文件长度", $"{file.Length} B");
        int segment = Math.Min(file.Length, 4096);
        foreach (int start in new[] { 0, (file.Length - segment) / 2, file.Length - segment }.Distinct())
            Meta($"熵 @0x{start:X}", $"{Entropy(file.AsSpan(start, segment)):F3} bit/B · {segment} B");
        Meta("头尾校验候选", sums.Count == 0 ? "CRC32、Adler32、累加和均未匹配；其他校验未知" : string.Join(" / ", sums));
        if (limited) Meta("检查范围", "已达数量、尝试次数或展开字节预算，部分内容待核。");
        foreach (string message in diagnostics) Meta("未核实的帧", message);

        // Build human-readable top summary + editable verified slots (currency, inventory counts, compact globals)
        // FIRST so opening a binary save immediately shows meaningful, directly editable values!
        var editTargets = new Dictionary<string, BinaryEditTarget>(StringComparer.Ordinal);
        var (summaryRows, inventoryRows, globalRows) = BuildReadableAndEditableSections(
            tree, streams, repackable, editTargets, readOnlyReason, anchoredInventoryStreamNumber);
        if (summaryRows.Count > 0)
            fields.Add(tree.Branch("/summary", "存档可读摘要与关键数值", "自动解析", summaryRows));
        if (inventoryRows.Count > 0)
            fields.Add(tree.Branch("/inventory", "存档背包物品数量（可直接改数量或新增）", "可编辑数组", inventoryRows));
        if (globalRows.Count > 0)
            fields.Add(tree.Branch("/globals", "存档全局数值槽位", "可编辑标量", globalRows));

        var occupied = streams.Select(s => (Start: s.FileOffset, End: s.FileOffset + s.StoredBytes))
            .OrderBy(x => x.Start).ToArray();
        void AddPlainParts(List<SaveFieldNode> rows, string path, int begin, int end)
        {
            int cursor = begin;
            foreach (var range in occupied)
            {
                if (range.End <= cursor || range.Start >= end) continue;
                if (cursor < range.Start)
                    BinarySaveCandidateFields.Append(tree, rows, path + "/" + cursor, file.AsSpan(cursor, range.Start - cursor), cursor);
                cursor = Math.Min(end, range.End);
            }
            if (cursor < end)
                BinarySaveCandidateFields.Append(tree, rows, path + "/" + cursor, file.AsSpan(cursor, end - cursor), cursor);
        }
        foreach (var stream in streams)
        {
            string path = $"/streams/{stream.Number}";
            var rows = new List<SaveFieldNode> { tree.Leaf(path + "/frame", $"内嵌流 #{stream.Number} ({stream.Tag}) 帧核验", "静态观察",
                $"文件 +0x{stream.FileOffset:X} · {stream.StoredBytes} B → {stream.ExpandedBytes} B · {stream.Verification}", reason: readOnlyReason) };
            BinarySaveCandidateFields.Append(tree, rows, path, stream.Payload, 0);
            fields.Add(tree.Branch(path, $"内嵌流 #{stream.Number} ({stream.Tag})", "展开坐标", rows));
        }
        foreach (var chunk in chunks)
        {
            string path = $"/chunks/{chunk.Start:X}";
            var rows = new List<SaveFieldNode> { tree.Leaf(path + "/length", $"分块 {chunk.Tag} 落盘范围", "字节",
                $"文件 +0x{chunk.Data:X} · {chunk.Length} B", reason: readOnlyReason) };
            if (chunk.Expanded == null) AddPlainParts(rows, path, chunk.Data, chunk.Data + chunk.Length);
            fields.Add(tree.Branch(path, $"{chunk.Tag} · 文件 +0x{chunk.Start:X}", "分块", rows));
        }
        var outside = new List<SaveFieldNode>();
        int last = 0;
        foreach (var chunk in chunks)
        {
            if (last < chunk.Start) AddPlainParts(outside, "/raw", last, chunk.Start);
            last = chunk.Data + chunk.Length;
        }
        if (last < file.Length) AddPlainParts(outside, "/raw", last, file.Length);
        if (outside.Count > 0) fields.Add(tree.Branch("/raw", "原始字节候选", "文件坐标", outside));
        // Keep low-level file length/entropy/checksum diagnostics at the bottom so readable fields appear first.
        fields.Add(tree.Branch("/info", "文件结构与校验", "静态观察", meta));

        bool hasVerifiedRepackEdits = editTargets.Count > 0 && repackable.Count > 0;
        int? detectedInventoryStreamNumber = editTargets.TryGetValue("/inventory/slot_1", out var invFirst)
            ? invFirst.StreamNumber
            : anchoredInventoryStreamNumber;
        var inspection = new BinarySaveInspection(streams.AsReadOnly(), chunks.Count, limited, sums);
        if (hasVerifiedRepackEdits)
        {
            return tree.Finish(fields, "可重封装二进制存档") with
            {
                Format = SaveFormat.Compressed,
                ReadOnlyReason = "",
                Rewrite = edits => RepackBinaryContainer(file, repackable, editTargets, edits),
                Reparse = repackedBytes => Read(repackedBytes, null, null, detectedInventoryStreamNumber),
                BinaryInspection = inspection
            };
        }
        return tree.Finish(fields, "二进制只读结构") with
        {
            ReadOnlyReason = readOnlyReason,
            BinaryInspection = inspection
        };
    }

    static bool CanRepackVerification(string verification) =>
        verification is "zlib · Adler32" or "gzip · CRC32 + ISIZE"
            or "raw-deflate · 声明长度 + Adler32" or "raw-deflate · 声明长度与帧边界";

    static (List<SaveFieldNode> Summary, List<SaveFieldNode> Inventory, List<SaveFieldNode> Globals)
        BuildReadableAndEditableSections(
            SaveTree tree,
            IReadOnlyList<BinarySaveStream> streams,
            Dictionary<int, RepackableStream> repackable,
            Dictionary<string, BinaryEditTarget> editTargets,
            string readOnlyReason,
            int? anchoredInventoryStreamNumber = null)
    {
        var summaryRows = new List<SaveFieldNode>();
        var inventoryRows = new List<SaveFieldNode>();
        var globalRows = new List<SaveFieldNode>();

        // Harvest ASCII decimal numbers AND their exact byte spans in compact summary streams (<= 2048 B)
        var asciiSpans = new Dictionary<long, (int StreamNumber, int FieldStart, int FieldEnd)>();
        foreach (var s in streams)
        {
            if (s.ExpandedBytes is < 4 or > 2048 || s.Payload.Length < 4) continue;
            ExtractAsciiIntSpans(s.Number, s.Payload, asciiSpans);
        }

        // 1. Cross-stream corroborated currency / global scalar (appears both as binary Int32 and as ASCII text in summary stream)
        var seenVals = new HashSet<long>();
        var usedCurrencyPaths = new HashSet<string>(StringComparer.Ordinal);
        var claimedOffsets = new HashSet<(int StreamNumber, int Offset)>();
        bool hasCurrencyAnchor = false;
        foreach (var s in streams)
        {
            if (s.ExpandedBytes is < 4 or > 2048 || s.Payload.Length < 4) continue;
            for (int off = 0; off <= s.Payload.Length - 4; off += 4)
            {
                int v = BinaryPrimitives.ReadInt32LittleEndian(s.Payload.AsSpan(off, 4));
                if (v is < 1000 or > 999_999_999 || v % 65536 == 0) continue;
                if (!asciiSpans.TryGetValue(v, out var span) || !seenVals.Add(v)) continue;

                hasCurrencyAnchor = true;
                string path = $"/summary/currency/{s.Tag}_0x{off:X}";
                if (!usedCurrencyPaths.Add(path))
                {
                    path = $"/summary/currency/{s.Tag}_s{s.Number}_0x{off:X}";
                    if (!usedCurrencyPaths.Add(path)) continue;
                }
                string label = $"推测：队伍金钱 / 全局数值 ({s.Tag}+0x{off:X})";
                string rawVal = v.ToString(CultureInfo.InvariantCulture);
                bool canEditCurrency = repackable.ContainsKey(s.Number) && repackable.ContainsKey(span.StreamNumber);
                if (canEditCurrency)
                {
                    int fieldWidth = span.FieldEnd - span.FieldStart;
                    claimedOffsets.Add((s.Number, off));
                    editTargets[path] = new BinaryEditTarget(
                        s.Number, off, BinaryEditKind.Int32Le,
                        span.StreamNumber, span.FieldStart, span.FieldEnd);
                    summaryRows.Add(tree.Leaf(path, label, "Int32 · 可改写", rawVal,
                        encode: input => EncodeCorroboratedCurrency(input, fieldWidth)));
                }
                else
                {
                    summaryRows.Add(tree.Leaf(path, label, "Int32 · 双向印证", rawVal, reason: readOnlyReason));
                }
            }
        }

        // 2. Inventory-count byte array detection (generic: repackable 64..2048 B stream, all bytes 0..99, >= 4 held items, sparse <= 45%)
        // When reparsing after an edit, honor anchoredInventoryStreamNumber as long as every byte remains a valid 0..99 count.
        BinarySaveStream? inventoryStream = null;
        if (anchoredInventoryStreamNumber is int anchoredNum)
        {
            foreach (var s in streams)
            {
                if (s.Number == anchoredNum && repackable.ContainsKey(s.Number)
                    && s.Payload.Length is >= 64 and <= 2048
                    && s.Payload.All(b => b <= 99))
                {
                    inventoryStream = s;
                    break;
                }
            }
        }
        if (inventoryStream == null)
        {
            foreach (var s in streams)
            {
                if (!repackable.ContainsKey(s.Number)) continue;
                if (s.Payload.Length is < 64 or > 2048) continue;
                if (LooksLikeInventoryCountArray(s.Payload))
                {
                    inventoryStream = s;
                    break;
                }
            }
        }

        if (inventoryStream != null)
        {
            // Emit ALL slots 1..N-1 (held items > 0 FIRST for instant visibility, then empty 0 slots so
            // any item can be added directly AND Slots.Count remains 100% invariant across round-trip verification!)
            var heldIndices = new List<int>();
            var emptyIndices = new List<int>();
            for (int i = 1; i < inventoryStream.Payload.Length; i++)
            {
                if (inventoryStream.Payload[i] > 0) heldIndices.Add(i);
                else emptyIndices.Add(i);
            }
            foreach (int slotIdx in heldIndices.Concat(emptyIndices))
            {
                string path = $"/inventory/slot_{slotIdx}";
                byte current = inventoryStream.Payload[slotIdx];
                editTargets[path] = new BinaryEditTarget(inventoryStream.Number, slotIdx, BinaryEditKind.ByteCount);
                inventoryRows.Add(tree.Leaf(
                    path,
                    $"背包物品 #{slotIdx} 数量 ({inventoryStream.Tag}+0x{slotIdx:X})",
                    "Byte (0-99)",
                    current.ToString(CultureInfo.InvariantCulture),
                    encode: EncodeInventoryByte));
            }
        }

        // 3. Compact fixed global Int32 streams (8..64 B, e.g. DATA) — only unlocked when container has verified semantic anchors
        if (hasCurrencyAnchor || inventoryStream != null)
        {
            foreach (var s in streams)
            {
                if (!repackable.ContainsKey(s.Number)) continue;
                if (inventoryStream != null && s.Number == inventoryStream.Number) continue;
                if (s.Payload.Length is < 8 or > 64 || s.Payload.Length % 4 != 0) continue;
                for (int off = 0; off <= s.Payload.Length - 4; off += 4)
                {
                    if (claimedOffsets.Contains((s.Number, off))) continue;
                    int v = BinaryPrimitives.ReadInt32LittleEndian(s.Payload.AsSpan(off, 4));
                    string path = $"/globals/{s.Tag}_0x{off:X}";
                    if (editTargets.ContainsKey(path)) continue;
                    editTargets[path] = new BinaryEditTarget(s.Number, off, BinaryEditKind.Int32Le);
                    globalRows.Add(tree.Leaf(
                        path,
                        $"全局槽位 {s.Tag} +0x{off:X}",
                        "Int32",
                        v.ToString(CultureInfo.InvariantCulture),
                        encode: EncodeAnyInt32));
                }
            }
        }

        // 4. Readable text snippets from compact header/info streams (<= 2048 B)
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        int textCount = 0;
        foreach (var s in streams)
        {
            if (textCount >= 4 || s.ExpandedBytes is < 16 or > 2048 || s.Payload.Length < 16) continue;
            string excerpt = ExtractReadableExcerpt(s.Payload);
            if (excerpt.Length >= 8)
            {
                summaryRows.Add(tree.Leaf($"/summary/text/{s.Number}_{s.Tag}",
                    $"存档摘要文本 ({s.Tag} · {s.ExpandedBytes} B)", "可读文本", excerpt, reason: readOnlyReason));
                textCount++;
            }
        }

        return (summaryRows, inventoryRows, globalRows);
    }

    static bool LooksLikeInventoryCountArray(byte[] payload)
    {
        int nonZero = 0;
        for (int i = 0; i < payload.Length; i++)
        {
            byte b = payload[i];
            if (b > 99) return false;
            if (b > 0) nonZero++;
        }
        return nonZero >= 4 && nonZero * 100 <= payload.Length * 45;
    }

    static (string Normalized, byte[] Bytes) EncodeCorroboratedCurrency(string input, int maxAsciiDigits)
    {
        if (!int.TryParse(input.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            || value < 1000 || value > 999_999_999 || value % 65536 == 0)
            throw new ArgumentException("请输入 1000 ～ 999999999 之间的整数（不能是 65536 的整数倍）。");
        string text = value.ToString(CultureInfo.InvariantCulture);
        if (text.Length > maxAsciiDigits)
            throw new ArgumentException($"当前存档摘要栏最多容纳 {maxAsciiDigits} 位数字。");
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return (text, bytes);
    }

    static (string Normalized, byte[] Bytes) EncodeInventoryByte(string input)
    {
        if (!int.TryParse(input.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            || value is < 0 or > 99)
            throw new ArgumentException("背包物品数量须为 0 ～ 99 之间的整数。");
        return (value.ToString(CultureInfo.InvariantCulture), [(byte)value]);
    }

    static (string Normalized, byte[] Bytes) EncodeAnyInt32(string input)
    {
        if (!int.TryParse(input.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            throw new ArgumentException("请输入有效的 32 位整数。");
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return (value.ToString(CultureInfo.InvariantCulture), bytes);
    }

    static byte[] RepackBinaryContainer(
        byte[] originalFile,
        Dictionary<int, RepackableStream> repackable,
        Dictionary<string, BinaryEditTarget> editTargets,
        IReadOnlyList<SaveEdit> edits)
    {
        var modifiedPayloads = new Dictionary<int, byte[]>();
        byte[] GetPayload(int streamNum)
        {
            if (!modifiedPayloads.TryGetValue(streamNum, out var buf))
            {
                buf = repackable[streamNum].Payload.ToArray();
                modifiedPayloads[streamNum] = buf;
            }
            return buf;
        }

        foreach (var edit in edits)
        {
            if (!editTargets.TryGetValue(edit.Path, out var target))
                throw new InvalidDataException($"未知可编辑二进制槽位：{edit.Path}");
            byte[] payload = GetPayload(target.StreamNumber);
            if (target.Offset < 0 || target.Offset + edit.Replacement.Length > payload.Length)
                throw new InvalidDataException($"待改偏移超出内嵌流范围：{edit.Path}");
            edit.Replacement.CopyTo(payload.AsSpan(target.Offset));

            if (target.SyncAsciiStream is int asciiStream && target.SyncAsciiStart is int aStart && target.SyncAsciiEnd is int aEnd)
            {
                byte[] summaryBuf = GetPayload(asciiStream);
                int fieldWidth = aEnd - aStart;
                byte[] digits = Encoding.ASCII.GetBytes(edit.After);
                if (digits.Length > fieldWidth || aStart < 0 || aEnd > summaryBuf.Length)
                    throw new InvalidDataException("修改后的数字位数超出存档摘要栏宽度。");
                // Right-align with spaces in the exact original numeric field span so the game's load-slot preview stays aligned
                int pad = fieldWidth - digits.Length;
                for (int k = 0; k < pad; k++) summaryBuf[aStart + k] = (byte)' ';
                digits.CopyTo(summaryBuf.AsSpan(aStart + pad));
            }
        }

        // Recompress modified chunks in file order using each stream's exact original framing
        var orderedModified = modifiedPayloads
            .Select(kvp => (Meta: repackable[kvp.Key], Payload: kvp.Value))
            .OrderBy(item => item.Meta.ChunkStart)
            .ToArray();

        using var output = new MemoryStream(originalFile.Length + 256);
        int cursor = 0;
        foreach (var (meta, newPayload) in orderedModified)
        {
            if (meta.ChunkStart < cursor) throw new InvalidDataException("重封装分块范围重叠。");
            if (meta.ChunkStart > cursor) output.Write(originalFile, cursor, meta.ChunkStart - cursor);
            byte[] repackedFrame = CompressWithMatchingEnvelope(newPayload, meta.Verification, meta.OriginalFrame);
            bool needPad = meta.UsesEvenPad && (((output.Position + 12 + repackedFrame.Length) & 1L) != 0);
            byte[] rebuiltChunk = new byte[12 + repackedFrame.Length + (needPad ? 1 : 0)];
            Encoding.ASCII.GetBytes(meta.Tag).CopyTo(rebuiltChunk.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(rebuiltChunk.AsSpan(4, 4), (uint)newPayload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(rebuiltChunk.AsSpan(8, 4), (uint)repackedFrame.Length);
            repackedFrame.CopyTo(rebuiltChunk.AsSpan(12));
            output.Write(rebuiltChunk, 0, rebuiltChunk.Length);
            cursor = meta.DataOffset + meta.StoredBytes + (meta.HasTrailingPad ? 1 : 0);
        }
        if (cursor < originalFile.Length)
            output.Write(originalFile, cursor, originalFile.Length - cursor);
        byte[] result = output.ToArray();
        if (result.Length > SaveFormatDetector.MaximumBytes)
            throw new InvalidDataException("重封装后存档超过 8 MiB 上限。");
        return result;
    }

    static byte[] CompressWithMatchingEnvelope(byte[] payload, string verification, byte[] originalFrame)
    {
        using var ms = new MemoryStream();
        switch (verification)
        {
            case "zlib · Adler32":
                using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                    z.Write(payload, 0, payload.Length);
                return ms.ToArray();
            case "gzip · CRC32 + ISIZE":
                if (originalFrame.Length >= 20)
                {
                    int hdrLen = CompressedSaveReader.GzipHeaderSize(originalFrame);
                    return CompressedSaveReader.MakeGzip(originalFrame.AsSpan(0, hdrLen), payload);
                }
                using (var g = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                    g.Write(payload, 0, payload.Length);
                return ms.ToArray();
            case "raw-deflate · 声明长度 + Adler32":
                if (originalFrame.Length < 2) throw new InvalidDataException("缺少私有压缩前缀。");
                ms.WriteByte(originalFrame[0]);
                ms.WriteByte(originalFrame[1]);
                using (var d = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                    d.Write(payload, 0, payload.Length);
                Span<byte> adler = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(adler, CompressedSaveReader.Adler32(payload));
                ms.Write(adler);
                return ms.ToArray();
            case "raw-deflate · 声明长度与帧边界":
                using (var d = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                    d.Write(payload, 0, payload.Length);
                return ms.ToArray();
            default:
                throw new InvalidDataException($"不支持重封装此帧格式：{verification}");
        }
    }

    static void ExtractAsciiIntSpans(int streamNumber, ReadOnlySpan<byte> payload,
        Dictionary<long, (int StreamNumber, int FieldStart, int FieldEnd)> output)
    {
        int i = 0;
        while (i < payload.Length)
        {
            if (payload[i] is >= (byte)'0' and <= (byte)'9')
            {
                int start = i;
                long val = 0;
                int digits = 0;
                while (i < payload.Length && payload[i] is >= (byte)'0' and <= (byte)'9')
                {
                    if (digits < 10) val = val * 10 + (payload[i] - '0');
                    digits++;
                    i++;
                }
                if (digits is >= 4 and <= 9 && val is >= 1000 and <= 999_999_999)
                {
                    bool leftSep = start == 0 || payload[start - 1] is (byte)' ' or (byte)'\t' or (byte)'\0' or (byte)':' or (byte)'=' or (byte)',';
                    bool rightSep = i >= payload.Length || payload[i] is (byte)' ' or (byte)'\t' or (byte)'\0' or (byte)',' or (byte)'\r' or (byte)'\n';
                    if (leftSep && rightSep)
                    {
                        // Expand left across leading spaces (e.g. "   89362859") so larger numbers can grow cleanly inside the display field,
                        // while preserving one mandatory space separator if preceded by an identifier character (e.g. "GOLD  5000").
                        int fieldStart = start;
                        while (fieldStart > 0 && payload[fieldStart - 1] == (byte)' ' && (i - fieldStart) < 12)
                            fieldStart--;
                        if (fieldStart > 0 && fieldStart < start
                            && payload[fieldStart - 1] is not ((byte)' ' or (byte)'\t' or (byte)'\0' or (byte)':' or (byte)'=' or (byte)','))
                            fieldStart++;
                        output.TryAdd(val, (streamNumber, fieldStart, i));
                    }
                }
            }
            else i++;
        }
    }

    static string ExtractReadableExcerpt(byte[] payload)
    {
        // Try UTF-8 first; if high bytes are invalid UTF-8 (common in East Asian legacy saves), try Big5/GB18030
        static string CleanTokens(string decoded)
        {
            var sb = new StringBuilder();
            bool prevSpace = true;
            int printable = 0;
            foreach (char ch in decoded)
            {
                bool ok = (ch is >= ' ' and <= '~' && ch != '?')
                    || ch is >= '\u3400' and <= '\u9fff'
                    || ch is >= '\u3040' and <= '\u30ff';
                if (ok)
                {
                    if (ch == ' ')
                    {
                        if (!prevSpace) { sb.Append(' '); prevSpace = true; }
                    }
                    else
                    {
                        sb.Append(ch);
                        prevSpace = false;
                        printable++;
                    }
                    if (sb.Length >= 140) break;
                }
                else if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            return printable >= 6 ? sb.ToString().Trim() : "";
        }

        try
        {
            string utf8 = new UTF8Encoding(false, true).GetString(payload);
            string cleaned = CleanTokens(utf8);
            if (cleaned.Length >= 8) return cleaned;
        }
        catch (DecoderFallbackException) { }

        foreach (int cp in new[] { 950, 936 })
        {
            try
            {
                string decoded = Encoding.GetEncoding(cp).GetString(payload);
                string cleaned = CleanTokens(decoded);
                if (cleaned.Length >= 8) return cleaned;
            }
            catch (Exception) { }
        }
        return "";
    }

    static List<Chunk> ReadChunks(byte[] bytes, int limit)
    {
        var result = new List<Chunk>();
        for (int start = 0; start < Math.Min(limit - 7, 4096); start++)
        {
            if (!TagAt(bytes, start)) continue;
            int p = start;
            while (result.Count < MaximumChunks && p <= limit - 8 && TagAt(bytes, p))
            {
                uint first = U32(bytes.AsSpan(p + 4));
                int pos = p + 8;
                string tag = Encoding.ASCII.GetString(bytes, p, 4);
                if (pos <= limit - 4)
                {
                    uint stored = U32(bytes.AsSpan(pos));
                    int endRaw = pos + 4 + (int)stored;
                    int nextPos = first is > 0 and <= int.MaxValue && stored >= 2 && stored <= limit - pos - 4
                        ? Next(bytes, endRaw, limit) : -1;
                    if (nextPos >= 0)
                    {
                        result.Add(new(p, tag, pos + 4, (int)stored, (int)first, nextPos == endRaw + 1));
                        p = nextPos;
                        continue;
                    }
                }
                int singleEnd = pos + (int)first;
                int singleNext = first <= limit - pos ? Next(bytes, singleEnd, limit) : -1;
                if (singleNext < 0) break;
                result.Add(new(p, tag, pos, (int)first, null, singleNext == singleEnd + 1));
                p = singleNext;
            }
            if (result.Count >= 2 || result.Count == 1 && (start == 0 || p == limit)) return result;
            result.Clear();
        }
        return result;
    }

    static int Next(byte[] data, int p, int limit) => p == limit || p <= limit - 8 && TagAt(data, p) ? p :
        (p % 2 != 0 && data[p] == 0 && (p + 1 == limit || p + 1 <= limit - 8 && TagAt(data, p + 1)) ? p + 1 : -1);

    static bool TagAt(byte[] data, int p)
    {
        if (p < 0 || p > data.Length - 8) return false;
        bool letter = false;
        foreach (byte value in data.AsSpan(p, 4))
        {
            if (value is < 32 or > 126) return false;
            letter |= value is >= 65 and <= 90 or >= 97 and <= 122;
        }
        return letter;
    }

    static bool Header(ReadOnlySpan<byte> b) => b.Length >= 3 &&
        (CompressedSaveReader.IsZstdMagic(b)
        || CompressedSaveReader.IsLz4FrameMagic(b)
        || b[0] == 31 && b[1] == 139 && b[2] == 8
        || (b[0] & 15) == 8 && (b[0] >> 4) <= 7
        && ((b[0] << 8) + b[1]) % 31 == 0 && (b[1] & 32) == 0);

    static Frame? StandardFrame(ReadOnlySpan<byte> data, int budget)
    {
        if (!Header(data)) return null;
        if (CompressedSaveReader.IsZstdMagic(data))
        {
            return CompressedSaveReader.TryDecompressZstd(data, budget, out byte[]? zraw, out int zused) && zraw is not null
                ? new Frame(zraw, zused, "zstd · 完整帧核验")
                : null;
        }
        if (CompressedSaveReader.IsLz4FrameMagic(data))
        {
            return CompressedSaveReader.TryDecompressLz4Frame(data, budget, out byte[]? lraw, out int lused) && lraw is not null
                ? new Frame(lraw, lused, "lz4 · 完整帧核验")
                : null;
        }
        try
        {
            bool gzip = data[0] == 31;
            int head = gzip ? CompressedSaveReader.GzipHeaderSize(data) : 2;
            int window = gzip ? 32768 : 1 << (8 + (data[0] >> 4));
            int length = SaveDeflateFrames.Measure(data[head..], budget, out int used, window);
            int end = head + used, footer = gzip ? 8 : 4;
            if (end > data.Length - footer || length > (long)used * 128) return null;
            byte[] raw = CompressedSaveReader.Inflate(data.Slice(head, used), window);
            if (gzip ? U32(data[end..]) != CompressedSaveReader.Crc32(raw) || U32(data[(end + 4)..]) != raw.Length :
                BinaryPrimitives.ReadUInt32BigEndian(data[end..]) != CompressedSaveReader.Adler32(raw)) return null;
            return new(raw, end + footer, gzip ? "gzip · CRC32 + ISIZE" : "zlib · Adler32");
        }
        catch (InvalidDataException) { return null; }
    }

    static Frame? LengthFrame(ReadOnlySpan<byte> data, int declared, int budget)
    {
        if (declared > budget || declared > (long)data.Length * 128) return null;
        if (Header(data))
        {
            var standard = StandardFrame(data, budget);
            return standard?.Length == data.Length && standard.Bytes.Length == declared ? standard : null;
        }
        // Try the exact payload first. A private prefix is accepted only with an independently matched trailer.
        foreach (bool wrapped in new[] { false, true })
        {
            if (wrapped && data.Length < 8) continue;
            var body = wrapped ? data[2..^4] : data;
            try
            {
                if (SaveDeflateFrames.Verify(body, declared) != declared) continue;
                byte[] raw = CompressedSaveReader.Inflate(body);
                if (wrapped && BinaryPrimitives.ReadUInt32BigEndian(data[^4..]) != CompressedSaveReader.Adler32(raw)) continue;
                return new(raw, data.Length, wrapped ? "raw-deflate · 声明长度 + Adler32" : "raw-deflate · 声明长度与帧边界");
            }
            catch (InvalidDataException) { }
        }
        return null;
    }

    static bool HasHeaderSizeOrOffsetReference(byte[] file, List<Chunk> chunks)
    {
        if (chunks.Count == 0 || chunks[0].Start <= 0) return false;
        int headerLen = chunks[0].Start;
        var sensitive = new HashSet<uint>
        {
            (uint)file.Length,
            (uint)Math.Max(0, file.Length - 4),
            (uint)Math.Max(0, file.Length - 8),
            (uint)Math.Max(0, file.Length - 12),
            (uint)(file.Length - headerLen)
        };
        if (headerLen >= 8) sensitive.Add((uint)headerLen);
        for (int i = 1; i < chunks.Count; i++)
        {
            sensitive.Add((uint)chunks[i].Start);
            if (chunks[i].Start > headerLen) sensitive.Add((uint)(chunks[i].Start - headerLen));
        }
        sensitive.Remove(0);
        for (int pos = 0; pos <= headerLen - 4; pos++)
        {
            uint le = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(pos, 4));
            uint be = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos, 4));
            if (sensitive.Contains(le) || sensitive.Contains(be)) return true;
        }
        return false;
    }

    static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);

    static List<string> Checksums(byte[] data)
    {
        var matches = new List<string>();
        foreach (bool head in new[] { true, false })
        {
            var stored = head ? data.AsSpan(0, 4) : data.AsSpan(data.Length - 4);
            var body = head ? data.AsSpan(4) : data.AsSpan(0, data.Length - 4);
            uint sum = 0;
            foreach (byte value in body) sum += value;
            foreach (var (name, value) in new[] { ("CRC32", CompressedSaveReader.Crc32(body)),
                ("Adler32", CompressedSaveReader.Adler32(body)), ("Sum32", sum) })
            {
                if (value == U32(stored)) matches.Add($"{(head ? "头" : "尾")} {name} LE");
                if (value == BinaryPrimitives.ReadUInt32BigEndian(stored)) matches.Add($"{(head ? "头" : "尾")} {name} BE");
            }
        }
        return matches;
    }

    static double Entropy(ReadOnlySpan<byte> bytes)
    {
        Span<int> counts = stackalloc int[256];
        counts.Clear();
        foreach (byte value in bytes) counts[value]++;
        double entropy = 0;
        foreach (int count in counts)
            if (count != 0) { double p = (double)count / bytes.Length; entropy -= p * Math.Log2(p); }
        return entropy;
    }
}
