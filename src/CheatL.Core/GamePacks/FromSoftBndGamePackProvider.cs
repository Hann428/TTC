// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using CheatL.Core.SaveFiles;
using ZstdSharp;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Clean-room strictly read-only provider for FromSoftware BND3, BND4, and DCX-wrapped
/// (Zlib DFLT / Zstd ZSTD) binder archives (.bnd, .msgbnd, .parambnd, .luabnd, .dcx).
/// Operates purely in memory with strict 16 MiB decompression caps and zero disk extraction.
/// </summary>
public sealed class FromSoftBndGamePackProvider : IGamePackProvider
{
    public const int MaxArchiveBytes = 16 * 1024 * 1024;
    const int MaxEntriesPerBinder = 8192;

    static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bnd", ".msgbnd", ".parambnd", ".luabnd", ".dcx"
    };

    static readonly HashSet<string> ExcludedDirs = new(StringComparer.OrdinalIgnoreCase)
        { "EasyAntiCheat", "BattlEye", "Saves", "Logs", ".git", "__pycache__" };

    public string ProviderId => "builtin.fromsoft.bnd";
    public string DisplayName => "FromSoftware BND3/BND4/DCX 资源包（只读）";
    public GamePackKind Kind => GamePackKind.Custom;
    public int Priority => 83;

    public bool CanHandle(string gameRootDirectory) =>
        DiscoverSources(gameRootDirectory, new GamePackIndexBudget(MaxPacks: 1)).Count > 0;

    public IReadOnlyList<string> DiscoverSources(
        string gameRootDirectory,
        GamePackIndexBudget budget,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        if (string.IsNullOrWhiteSpace(gameRootDirectory)) return [];
        string root = SavePaths.Normalize(gameRootDirectory);
        SavePaths.CheckLinks(root);
        if (!Directory.Exists(root)) return [];

        var found = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (queue.TryDequeue(out var item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(item.Dir)) continue;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(item.Dir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FileAttributes attr = File.GetAttributes(entry);
                    if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    string name = Path.GetFileName(entry);
                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        if (item.Depth < Math.Min(budget.MaxDirectoryDepth, 4) && !ExcludedDirs.Contains(name) && !name.StartsWith('.'))
                            queue.Enqueue((entry, item.Depth + 1));
                        continue;
                    }
                    string ext = Path.GetExtension(name);
                    if (!SupportedExtensions.Contains(ext)) continue;
                    var fi = new FileInfo(entry);
                    if (fi.Length >= 32 && fi.Length <= MaxArchiveBytes && HasBinderOrDcxMagic(entry))
                        found.Add(entry);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        return found
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(budget.MaxPacks)
            .ToArray();
    }

    public void CollectEntries(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(onEntry);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return;

        try
        {
            if ((File.GetAttributes(sourcePath) & FileAttributes.ReparsePoint) != 0) return;
            var fi = new FileInfo(sourcePath);
            if (fi.Length < 32 || fi.Length > MaxArchiveBytes) return;

            byte[] raw = File.ReadAllBytes(sourcePath);
            byte[] payload = raw;
            if (IsDcx(raw))
            {
                if (!TryDecompressDcx(raw, MaxArchiveBytes, out byte[]? unwrapped) || unwrapped == null)
                    return;
                payload = unwrapped;
            }

            List<BndRecord> records;
            if (payload.Length >= 64 && payload.AsSpan(0, 4).SequenceEqual("BND4"u8))
                records = ParseBnd4(payload, cancellationToken);
            else if (payload.Length >= 32 && payload.AsSpan(0, 4).SequenceEqual("BND3"u8))
                records = ParseBnd3(payload, cancellationToken);
            else
                return;

            int delivered = 0;
            foreach (var rec in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (delivered >= budget.MaxEntriesPerPack) break;

                string rel = NormalizeEntryPath(rec.Name, rec.Id);
                if (!ZipGamePackProvider.IsSafeArchiveEntryPath(rel)) continue;

                // If an individual binder member is DCX-wrapped, compute inner format using stripped name
                string logicalName = rel.EndsWith(".dcx", StringComparison.OrdinalIgnoreCase) ? rel[..^4] : rel;
                var format = GamePackFormatClassifier.ClassifyExtension(logicalName);
                if (format == GamePackEntryFormat.Unknown) continue;

                long expectedSize = rec.UncompressedSize > 0 ? rec.UncompressedSize : rec.DataLength;
                if (expectedSize <= 0 || expectedSize > budget.MaxEntryBytes) continue;

                int prio = GamePackFormatClassifier.ScoreEntryPath(logicalName, format, expectedSize);
                if (prio < 0) continue;

                var meta = new GamePackEntry(sourcePath, logicalName, expectedSize, format, prio);
                var capturedRec = rec;
                delivered++;
                if (!onEntry(meta, () => OpenRecordStream(payload, capturedRec, budget.MaxEntryBytes)))
                    break;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or ZstdException) { }
    }

    /// <summary>
    /// Extracts raw .fmg localization tables embedded inside a FromSoftware BND3/BND4/DCX binder in memory.
    /// Zero disk writes, strict size caps, fail-closed on unsupported codecs or malformed entries.
    /// </summary>
    public static void CollectFmgEntries(
        string sourcePath,
        int maxFmgFiles,
        int maxFmgBytes,
        Action<string, byte[]> onFmg,
        CancellationToken cancellationToken = default)
    {
        if (maxFmgFiles <= 0 || maxFmgBytes <= 0 || onFmg == null) return;
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return;

        try
        {
            if ((File.GetAttributes(sourcePath) & FileAttributes.ReparsePoint) != 0) return;
            var fi = new FileInfo(sourcePath);
            if (fi.Length < 32 || fi.Length > MaxArchiveBytes) return;

            byte[] raw = File.ReadAllBytes(sourcePath);
            byte[] payload = raw;
            if (IsDcx(raw))
            {
                if (!TryDecompressDcx(raw, MaxArchiveBytes, out byte[]? unwrapped) || unwrapped == null)
                    return;
                payload = unwrapped;
            }

            List<BndRecord> records;
            if (payload.Length >= 64 && payload.AsSpan(0, 4).SequenceEqual("BND4"u8))
                records = ParseBnd4(payload, cancellationToken);
            else if (payload.Length >= 32 && payload.AsSpan(0, 4).SequenceEqual("BND3"u8))
                records = ParseBnd3(payload, cancellationToken);
            else
                return;

            int delivered = 0;
            int cappedBytes = Math.Min(maxFmgBytes, FromSoftFmgParser.MaxFileBytes);
            foreach (var rec in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (delivered >= maxFmgFiles) break;

                string rel = NormalizeEntryPath(rec.Name, rec.Id);
                if (!ZipGamePackProvider.IsSafeArchiveEntryPath(rel)) continue;
                string logicalName = rel.EndsWith(".dcx", StringComparison.OrdinalIgnoreCase) ? rel[..^4] : rel;
                if (!logicalName.EndsWith(".fmg", StringComparison.OrdinalIgnoreCase)) continue;

                long expectedSize = rec.UncompressedSize > 0 ? rec.UncompressedSize : rec.DataLength;
                if (expectedSize < 28 || expectedSize > cappedBytes) continue;

                using var stream = OpenRecordStream(payload, rec, cappedBytes);
                using var ms = new MemoryStream((int)Math.Min(expectedSize, 65536));
                stream.CopyTo(ms);
                byte[] fmgBytes = ms.ToArray();
                if (fmgBytes.Length < 28) continue;

                delivered++;
                onFmg(logicalName, fmgBytes);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or ZstdException) { }
    }

    static bool HasBinderOrDcxMagic(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> magic = stackalloc byte[4];
            if (fs.Read(magic) != 4) return false;
            return magic.SequenceEqual("DCX\0"u8) || magic.SequenceEqual("BND4"u8) || magic.SequenceEqual("BND3"u8);
        }
        catch { return false; }
    }

    internal static bool IsDcx(ReadOnlySpan<byte> data) =>
        data.Length >= 48 && data.Slice(0, 4).SequenceEqual("DCX\0"u8);

    /// <summary>
    /// Clean-room in-memory DCX decompressor supporting Zlib (DFLT) and Zstd (ZSTD) methods.
    /// Fails closed on unknown codecs (e.g., KRAK/EDGE) or oversized streams.
    /// </summary>
    public static bool TryDecompressDcx(ReadOnlySpan<byte> raw, int maxUncompressedBytes, out byte[]? decompressed)
    {
        decompressed = null;
        if (maxUncompressedBytes <= 0 || !IsDcx(raw)) return false;

        uint dcsOffset = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice(0x08, 4));
        uint dcpOffset = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice(0x0C, 4));
        if (dcsOffset > raw.Length - 12 || dcpOffset > raw.Length - 8) return false;
        if (!raw.Slice((int)dcsOffset, 4).SequenceEqual("DCS\0"u8)) return false;
        if (!raw.Slice((int)dcpOffset, 4).SequenceEqual("DCP\0"u8)) return false;

        uint uncompSize = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice((int)dcsOffset + 4, 4));
        uint compSize = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice((int)dcsOffset + 8, 4));
        if (uncompSize == 0 || uncompSize > (uint)maxUncompressedBytes || compSize == 0 || compSize > (uint)raw.Length)
            return false;

        ReadOnlySpan<byte> codec = raw.Slice((int)dcpOffset + 4, 4);
        bool isDflt = codec.SequenceEqual("DFLT"u8);
        bool isZstd = codec.SequenceEqual("ZSTD"u8);
        if (!isDflt && !isZstd) return false;

        // Locate DCA\0 header within a bounded header window after DCP\0
        int searchStart = (int)dcpOffset + 8;
        int searchEnd = Math.Min(raw.Length - 8, searchStart + 128);
        int dcaPos = -1;
        for (int p = searchStart; p <= searchEnd; p++)
        {
            if (raw.Slice(p, 4).SequenceEqual("DCA\0"u8))
            {
                dcaPos = p;
                break;
            }
        }
        if (dcaPos < 0) return false;

        uint dcaHeaderSize = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice(dcaPos + 4, 4));
        if (dcaHeaderSize < 8 || dcaHeaderSize > 64) return false;
        long dataStart = (long)dcaPos + dcaHeaderSize;
        if (dataStart < 0 || dataStart + compSize > raw.Length) return false;

        ReadOnlySpan<byte> compressed = raw.Slice((int)dataStart, (int)compSize);
        try
        {
            if (isDflt)
            {
                using var src = new MemoryStream(compressed.ToArray(), writable: false);
                using var zlib = new ZLibStream(src, CompressionMode.Decompress);
                using var dst = new MemoryStream((int)Math.Min(uncompSize, 65536));
                byte[] buf = new byte[16384];
                int total = 0;
                int n;
                while ((n = zlib.Read(buf, 0, buf.Length)) > 0)
                {
                    if (total + n > maxUncompressedBytes) return false;
                    dst.Write(buf, 0, n);
                    total += n;
                }
                if (total == 0) return false;
                decompressed = dst.ToArray();
                return true;
            }
            else
            {
                using var zstd = new Decompressor();
                byte[] outBuf = new byte[uncompSize];
                int written = zstd.Unwrap(compressed, outBuf);
                if (written <= 0) return false;
                decompressed = written == outBuf.Length ? outBuf : outBuf[..written];
                return true;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ZstdException)
        {
            return false;
        }
    }

    sealed record BndRecord(int Id, string Name, int DataOffset, int DataLength, int UncompressedSize, bool CompressedFlag);

    static List<BndRecord> ParseBnd4(byte[] buf, CancellationToken ct)
    {
        var list = new List<BndRecord>();
        if (buf.Length < 0x40) return list;
        bool be = buf[0x09] != 0;
        int fileCount = ReadInt32(buf, 0x0C, be);
        long headerSize = ReadInt64(buf, 0x10, be);
        long entryHeaderSize = ReadInt64(buf, 0x20, be);
        bool unicode = buf[0x30] != 0;
        byte fmt = buf[0x31];

        if (fileCount <= 0 || fileCount > MaxEntriesPerBinder) return list;
        if (headerSize < 0x40 || headerSize >= buf.Length) return list;
        if (entryHeaderSize is < 16 or > 128) return list;
        if (headerSize + fileCount * entryHeaderSize > buf.Length) return list;

        bool hasIds = (fmt & 0x02) != 0;
        bool hasNames = (fmt & 0x0C) != 0;
        bool longOffsets = (fmt & 0x10) != 0;
        bool hasCompression = (fmt & 0x20) != 0;

        for (int i = 0; i < fileCount; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = (int)(headerSize + i * entryHeaderSize);
            int entryEnd = p + (int)entryHeaderSize;
            if (entryEnd > buf.Length) break;

            byte entryFlags = buf[p];
            p += 8; // flags (1) + pad (3) + sentinel (4)
            if (p + 8 > entryEnd) break;
            long compSize = ReadInt64(buf, p, be);
            p += 8;

            long uncompSize = compSize;
            if (hasCompression)
            {
                if (p + 8 > entryEnd) break;
                uncompSize = ReadInt64(buf, p, be);
                p += 8;
            }

            long dataOff;
            if (longOffsets)
            {
                if (p + 8 > entryEnd) break;
                dataOff = ReadInt64(buf, p, be);
                p += 8;
            }
            else
            {
                if (p + 4 > entryEnd) break;
                dataOff = ReadUInt32(buf, p, be);
                p += 4;
            }

            int id = i;
            if (hasIds && p + 4 <= entryEnd)
            {
                id = ReadInt32(buf, p, be);
                p += 4;
            }

            string name = "";
            if (hasNames && p + 4 <= entryEnd)
            {
                uint nameOff = ReadUInt32(buf, p, be);
                name = ReadNullTerminatedString(buf, nameOff, unicode, be);
            }

            if (compSize <= 0 || compSize > buf.Length || dataOff < 0 || dataOff > buf.Length - compSize) continue;
            if (uncompSize < 0 || uncompSize > MaxArchiveBytes) continue;
            bool compressedFlag = (entryFlags & 0x01) != 0 && hasCompression && uncompSize > compSize;
            list.Add(new BndRecord(id, name, (int)dataOff, (int)compSize, (int)uncompSize, compressedFlag));
        }

        return list;
    }

    static List<BndRecord> ParseBnd3(byte[] buf, CancellationToken ct)
    {
        var list = new List<BndRecord>();
        if (buf.Length < 0x20) return list;

        byte fmt = buf[0x0C];
        bool be = buf[0x0D] != 0 || buf[0x0E] != 0;
        int fileCount = ReadInt32(buf, 0x10, be);
        if (fileCount <= 0 || fileCount > MaxEntriesPerBinder) return list;

        bool hasIds = (fmt & 0x02) != 0;
        bool hasNames = (fmt & 0x0C) != 0;
        bool hasCompression = (fmt & 0x20) != 0;
        int entrySize = 12 + (hasIds ? 4 : 0) + (hasNames ? 4 : 0) + (hasCompression ? 4 : 0);
        if (0x20L + (long)fileCount * entrySize > buf.Length) return list;

        int pos = 0x20;
        for (int i = 0; i < fileCount; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            if (pos + entrySize > buf.Length) break;
            int p = pos;
            byte entryFlags = buf[p];
            p += 4;
            int compSize = ReadInt32(buf, p, be);
            p += 4;
            uint dataOff = ReadUInt32(buf, p, be);
            p += 4;

            int id = i;
            if (hasIds) { id = ReadInt32(buf, p, be); p += 4; }
            string name = "";
            if (hasNames)
            {
                uint nameOff = ReadUInt32(buf, p, be);
                p += 4;
                name = ReadNullTerminatedString(buf, nameOff, unicode: false, be);
            }
            int uncompSize = compSize;
            if (hasCompression) { uncompSize = ReadInt32(buf, p, be); }

            pos += entrySize;
            if (compSize <= 0 || (long)dataOff + compSize > buf.Length) continue;
            if (uncompSize < 0 || uncompSize > MaxArchiveBytes) continue;
            bool compressedFlag = (entryFlags & 0x01) != 0 && hasCompression && uncompSize > compSize;
            list.Add(new BndRecord(id, name, (int)dataOff, compSize, uncompSize, compressedFlag));
        }

        return list;
    }

    static Stream OpenRecordStream(byte[] binderBytes, BndRecord rec, int maxBytes)
    {
        ReadOnlySpan<byte> slice = binderBytes.AsSpan(rec.DataOffset, rec.DataLength);
        if (IsDcx(slice))
        {
            return TryDecompressDcx(slice, maxBytes, out byte[]? unwrapped) && unwrapped != null
                ? new MemoryStream(unwrapped, writable: false)
                : Stream.Null;
        }

        if (rec.CompressedFlag)
        {
            try
            {
                using var src = new MemoryStream(slice.ToArray(), writable: false);
                using var zlib = new ZLibStream(src, CompressionMode.Decompress);
                using var dst = new MemoryStream(Math.Min(rec.UncompressedSize, maxBytes));
                byte[] tmp = new byte[8192];
                int total = 0;
                int n;
                while ((n = zlib.Read(tmp, 0, tmp.Length)) > 0)
                {
                    if (n > maxBytes - total) return Stream.Null;
                    dst.Write(tmp, 0, n);
                    total += n;
                }
                return new MemoryStream(dst.ToArray(), writable: false);
            }
            catch
            {
                return Stream.Null;
            }
        }

        return new MemoryStream(binderBytes, rec.DataOffset, Math.Min(rec.DataLength, maxBytes), writable: false);
    }

    static string NormalizeEntryPath(string rawName, int id)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return $"entry_{id}.bin";
        string cleaned = rawName.Replace('\\', '/').Trim();
        // Strip Windows drive letter prefix commonly embedded in FromSoftware binder paths (e.g. "N:/GR/data/...")
        if (cleaned.Length >= 2 && char.IsLetter(cleaned[0]) && cleaned[1] == ':')
            cleaned = cleaned[2..];
        cleaned = cleaned.TrimStart('/');
        return cleaned.Length == 0 ? $"entry_{id}.bin" : cleaned;
    }

    static string ReadNullTerminatedString(byte[] buf, uint offset, bool unicode, bool bigEndian)
    {
        if (offset >= (uint)buf.Length) return "";
        int start = (int)offset;
        int maxBytes = Math.Min(512, buf.Length - start);
        if (unicode)
        {
            int end = start;
            while (end + 1 < start + maxBytes && !(buf[end] == 0 && buf[end + 1] == 0))
                end += 2;
            if (end <= start) return "";
            var enc = bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;
            return enc.GetString(buf, start, end - start);
        }
        else
        {
            int end = start;
            while (end < start + maxBytes && buf[end] != 0) end++;
            return end <= start ? "" : Encoding.UTF8.GetString(buf, start, end - start);
        }
    }

    static int ReadInt32(byte[] buf, int off, bool be) =>
        be ? BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off, 4)) : BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off, 4));

    static uint ReadUInt32(byte[] buf, int off, bool be) =>
        be ? BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(off, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off, 4));

    static long ReadInt64(byte[] buf, int off, bool be) =>
        be ? BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(off, 8)) : BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(off, 8));
}
