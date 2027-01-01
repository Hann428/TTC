// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Clean-room, strictly read-only Bethesda Gamebryo / Creation Engine archive provider:
/// - BSA ("BSA\0", v103/v104 Oblivion/FO3/FNV/Skyrim LE Zlib, v105 Skyrim SE LZ4)
/// - BA2 ("BTDX", v1/v7/v8 GNRL Fallout 4 Zlib &amp; Starfield LZ4)
/// Purely in-memory streaming with zero disk extraction.
/// </summary>
public sealed class BsaBa2GamePackProvider : IGamePackProvider
{
    public const uint BsaMagic = 0x00415342u; // "BSA\0"
    public const uint Ba2Magic = 0x58445442u; // "BTDX"
    public const uint Ba2TypeGnrl = 0x4C524E47u; // "GNRL"

    const int MaxEntryPayloadBytes = 4 * 1024 * 1024;
    const uint BsaFlagIncludeDirectoryNames = 0x0001;
    const uint BsaFlagIncludeFileNames = 0x0002;
    const uint BsaFlagCompressedByDefault = 0x0004;
    const uint BsaFlagEmbedFileNames = 0x0100;

    sealed record ArchiveEntryMeta(
        string VirtualPath,
        long Offset,
        uint RawSize,
        uint UncompressedSize,
        bool IsCompressed,
        bool UsesLz4,
        bool EmbedsFileName);

    public string ProviderId => "builtin.bethesda.bsaba2";
    public string DisplayName => "Bethesda BSA / BA2 资源包（只读）";
    public GamePackKind Kind => GamePackKind.Custom;
    public int Priority => 85;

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
        var searchDirs = new List<string>();
        string dataDir = Path.Combine(root, "Data");
        if (Directory.Exists(dataDir) && (File.GetAttributes(dataDir) & FileAttributes.ReparsePoint) == 0)
            searchDirs.Add(dataDir);
        searchDirs.Add(root);

        foreach (string dir in searchDirs)
        {
            if (found.Count >= budget.MaxPacks) break;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.bsa", SearchOption.TopDirectoryOnly)
                    .Concat(Directory.EnumerateFiles(dir, "*.ba2", SearchOption.TopDirectoryOnly));
            }
            catch { continue; }

            foreach (string f in files.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (found.Count >= budget.MaxPacks) break;
                if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0) continue;
                if (SniffHeader(f))
                    found.Add(f);
            }
        }
        return found;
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
            using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var metas = ParseArchiveTable(fs, budget.MaxEntriesPerPack * 2, cancellationToken);
            var selected = new List<(ArchiveEntryMeta Meta, GamePackEntry Entry)>();

            foreach (var m in metas)
            {
                if (!ZipGamePackProvider.IsSafeArchiveEntryPath(m.VirtualPath)) continue;
                long estSize = m.UncompressedSize > 0 ? m.UncompressedSize : m.RawSize;
                if (estSize <= 0 || estSize > Math.Min(budget.MaxEntryBytes, MaxEntryPayloadBytes)) continue;

                var format = GamePackFormatClassifier.ClassifyExtension(m.VirtualPath);
                if (format == GamePackEntryFormat.Unknown) continue;
                int prio = GamePackFormatClassifier.ScoreEntryPath(m.VirtualPath, format, estSize);
                if (prio < 0) continue;

                selected.Add((m, new GamePackEntry(sourcePath, m.VirtualPath, estSize, format, prio)
                    { IsSizeEstimate = m.IsCompressed && m.UncompressedSize <= 0 }));
            }

            int delivered = 0;
            foreach (var item in selected
                .OrderByDescending(x => x.Entry.Priority)
                .ThenBy(x => x.Entry.UncompressedBytes)
                .ThenBy(x => x.Entry.EntryPath, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++delivered > budget.MaxEntriesPerPack) break;
                var captured = item.Meta;
                int maxEntryBytes = Math.Min(budget.MaxEntryBytes, MaxEntryPayloadBytes);
                if (!onEntry(item.Entry, () =>
                {
                    byte[]? data = ReadEntryData(fs, captured, maxEntryBytes);
                    return data != null ? new MemoryStream(data, writable: false) : Stream.Null;
                }))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException) { }
    }

    static bool SniffHeader(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 24) return false;
            Span<byte> hdr = stackalloc byte[12];
            if (fs.Read(hdr) < 12) return false;
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr[..4]);
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (magic == BsaMagic && version is >= 103 and <= 105) return true;
            if (magic == Ba2Magic && version is 1 or 7 or 8)
                return BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4)) == Ba2TypeGnrl;
            return false;
        }
        catch { return false; }
    }

    static List<ArchiveEntryMeta> ParseArchiveTable(Stream fs, int maxEntries, CancellationToken ct)
    {
        if (fs.Length < 24) return [];
        Span<byte> peek = stackalloc byte[8];
        fs.Position = 0;
        if (fs.Read(peek) < 8) return [];
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(peek[..4]);
        fs.Position = 0;
        if (magic == BsaMagic) return ParseBsa(fs, maxEntries, ct);
        if (magic == Ba2Magic) return ParseBa2(fs, maxEntries, ct);
        return [];
    }

    static List<ArchiveEntryMeta> ParseBsa(Stream fs, int maxEntries, CancellationToken ct)
    {
        if (fs.Length < 36) return [];
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

        uint magic = br.ReadUInt32();
        uint version = br.ReadUInt32();
        uint folderOffset = br.ReadUInt32();
        uint archiveFlags = br.ReadUInt32();
        uint folderCount = br.ReadUInt32();
        uint fileCount = br.ReadUInt32();
        _ = br.ReadUInt32(); // totalFolderNameLen
        uint totalFileNameLen = br.ReadUInt32();
        _ = br.ReadUInt32(); // fileFlags

        if (magic != BsaMagic || version is < 103 or > 105 || folderCount > 100_000 || fileCount > 500_000)
            return [];
        if ((archiveFlags & BsaFlagIncludeDirectoryNames) == 0 || (archiveFlags & BsaFlagIncludeFileNames) == 0)
            return [];
        if (totalFileNameLen > 32 * 1024 * 1024)
            return [];

        bool defaultCompressed = (archiveFlags & BsaFlagCompressedByDefault) != 0;
        bool embedsNames = version >= 104 && (archiveFlags & BsaFlagEmbedFileNames) != 0;
        bool isV105 = version == 105;

        if (folderOffset < 36 || folderOffset >= fs.Length)
            return [];
        long folderRecordSize = isV105 ? 24L : 16L;
        if ((long)folderCount * folderRecordSize > fs.Length - folderOffset)
            return [];

        fs.Position = folderOffset;
        var folderCounts = new uint[folderCount];
        ulong totalFolderFiles = 0;
        for (uint i = 0; i < folderCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            _ = br.ReadUInt64(); // nameHash
            uint cnt = br.ReadUInt32();
            totalFolderFiles += cnt;
            if (totalFolderFiles > fileCount) return [];
            folderCounts[i] = cnt;
            if (isV105) { _ = br.ReadUInt32(); _ = br.ReadUInt64(); }
            else { _ = br.ReadUInt32(); }
        }

        var rawRecords = new List<(string Folder, uint SizeField, uint Offset)>((int)Math.Min(fileCount, (uint)maxEntries));
        for (uint i = 0; i < folderCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (fs.Position >= fs.Length) return [];
            int nameLen = br.ReadByte();
            if (nameLen > fs.Length - fs.Position) return [];
            byte[] folderBytes = br.ReadBytes(nameLen);
            int trimmed = folderBytes.Length > 0 && folderBytes[^1] == 0 ? folderBytes.Length - 1 : folderBytes.Length;
            string folderName = Encoding.UTF8.GetString(folderBytes, 0, trimmed).Replace('\\', '/').Trim('/');

            uint count = folderCounts[i];
            if ((long)count * 16L > fs.Length - fs.Position) return [];
            for (uint j = 0; j < count; j++)
            {
                if ((j & 0x1FF) == 0) ct.ThrowIfCancellationRequested();
                _ = br.ReadUInt64();
                uint sizeField = br.ReadUInt32();
                uint dataOffset = br.ReadUInt32();
                if (rawRecords.Count < maxEntries)
                    rawRecords.Add((folderName, sizeField, dataOffset));
            }
        }

        if (fs.Position + totalFileNameLen > fs.Length) return [];
        byte[] fileNamesBuf = br.ReadBytes((int)totalFileNameLen);

        var results = new List<ArchiveEntryMeta>(rawRecords.Count);
        int namePos = 0;
        for (int i = 0; i < rawRecords.Count; i++)
        {
            int nul = Array.IndexOf(fileNamesBuf, (byte)0, namePos);
            if (nul < 0) break;
            string fname = Encoding.UTF8.GetString(fileNamesBuf, namePos, nul - namePos).Replace('\\', '/').TrimStart('/');
            namePos = nul + 1;

            var rec = rawRecords[i];
            bool toggleBit = (rec.SizeField & (1u << 30)) != 0;
            uint size = rec.SizeField & 0x3FFFFFFFu;
            bool compressed = toggleBit ? !defaultCompressed : defaultCompressed;
            string fullPath = string.IsNullOrEmpty(rec.Folder) ? fname : rec.Folder + "/" + fname;
            results.Add(new ArchiveEntryMeta(fullPath, rec.Offset, size, 0, compressed, isV105, embedsNames));
        }
        return results;
    }

    static List<ArchiveEntryMeta> ParseBa2(Stream fs, int maxEntries, CancellationToken ct)
    {
        if (fs.Length < 24) return [];
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

        uint magic = br.ReadUInt32();
        uint version = br.ReadUInt32();
        uint type = br.ReadUInt32();
        uint fileCount = br.ReadUInt32();
        ulong nameTableOffset = br.ReadUInt64();

        if (magic != Ba2Magic || version is not (1 or 7 or 8) || type != Ba2TypeGnrl || fileCount > 500_000)
            return [];
        if (nameTableOffset == 0 || nameTableOffset >= (ulong)fs.Length)
            return [];

        bool usesLz4 = false;
        if (version == 7) { _ = br.ReadUInt64(); usesLz4 = true; }
        else if (version == 8) { _ = br.ReadUInt64(); usesLz4 = br.ReadUInt32() != 0; }

        int take = (int)Math.Min(fileCount, (uint)maxEntries);
        var entries = new List<(ulong Offset, uint Packed, uint Real)>(take);
        for (uint i = 0; i < fileCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (fs.Position + 36 > fs.Length) break;
            _ = br.ReadUInt32(); _ = br.ReadUInt32(); _ = br.ReadUInt32(); _ = br.ReadUInt32();
            ulong offset = br.ReadUInt64();
            uint packedSize = br.ReadUInt32();
            uint realSize = br.ReadUInt32();
            _ = br.ReadUInt32();
            if (entries.Count < take)
                entries.Add((offset, packedSize, realSize));
        }

        fs.Position = (long)nameTableOffset;
        var results = new List<ArchiveEntryMeta>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (fs.Position + 2 > fs.Length) break;
            ushort len = br.ReadUInt16();
            if (len > 4096 || fs.Position + len > fs.Length) break;
            string vpath = Encoding.UTF8.GetString(br.ReadBytes(len)).Replace('\\', '/').TrimStart('/');
            var e = entries[i];
            bool isCompressed = e.Packed > 0;
            results.Add(new ArchiveEntryMeta(
                vpath, (long)e.Offset, isCompressed ? e.Packed : e.Real, e.Real,
                isCompressed, usesLz4, EmbedsFileName: false));
        }
        return results;
    }

    static byte[]? ReadEntryData(Stream fs, ArchiveEntryMeta target, int maxEntryBytes)
    {
        int limit = Math.Clamp(maxEntryBytes, 1, MaxEntryPayloadBytes);
        if (target.Offset < 0 || target.Offset >= fs.Length) return null;
        fs.Position = target.Offset;
        long remaining = target.RawSize;

        if (target.EmbedsFileName)
        {
            if (remaining < 1 || fs.Position >= fs.Length) return null;
            int bNameLen = fs.ReadByte();
            if (bNameLen < 0 || bNameLen + 1 > remaining) return null;
            fs.Position += bNameLen;
            remaining -= (1 + bNameLen);
        }

        if (!target.IsCompressed)
        {
            if (remaining < 0 || remaining > limit || fs.Position + remaining > fs.Length)
                return null;
            byte[] raw = new byte[remaining];
            return ReadFull(fs, raw) == raw.Length ? raw : null;
        }

        uint expectedUncomp = target.UncompressedSize;
        if (expectedUncomp == 0)
        {
            if (remaining < 4 || fs.Position + 4 > fs.Length) return null;
            Span<byte> lenBuf = stackalloc byte[4];
            if (fs.Read(lenBuf) != 4) return null;
            expectedUncomp = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
            remaining -= 4;
        }

        if (expectedUncomp > (uint)limit || remaining <= 0 || remaining > MaxEntryPayloadBytes || fs.Position + remaining > fs.Length)
            return null;

        byte[] compBuf = new byte[remaining];
        if (ReadFull(fs, compBuf) != compBuf.Length) return null;

        if (target.UsesLz4)
        {
            if (compBuf.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(compBuf) == 0x184D2204u)
                return TryDecompressLz4Frame(compBuf, (int)expectedUncomp, limit);
            return Lz4BlockDecompressor.Decompress(compBuf, (int)expectedUncomp);
        }

        using var ms = new MemoryStream(compBuf, writable: false);
        using var zs = new ZLibStream(ms, CompressionMode.Decompress);
        using var outMs = new MemoryStream((int)Math.Min(expectedUncomp, (uint)limit));
        byte[] tmp = new byte[8192];
        int total = 0;
        while (true)
        {
            int n = zs.Read(tmp, 0, tmp.Length);
            if (n <= 0) break;
            total += n;
            if (total > limit) return null;
            outMs.Write(tmp, 0, n);
        }
        return outMs.ToArray();
    }

    static byte[]? TryDecompressLz4Frame(byte[] frame, int expectedUncomp, int maxEntryBytes)
    {
        const int MaxLz4FrameBlocks = 4096;
        if (frame.Length < 11) return null;
        byte flg = frame[4];
        // Require LZ4 frame version 01, independent blocks (bit 5), and no external preset dictionary (bit 0).
        if ((flg >> 6) != 1 || (flg & 0x20) == 0 || (flg & 0x01) != 0) return null;
        bool hasBlockChecksum = (flg & 0x10) != 0;
        bool hasContentSize = (flg & 0x08) != 0;

        int pos = 6;
        if (hasContentSize) pos += 8;
        pos += 1; // HC byte
        if (pos > frame.Length) return null;

        int limit = Math.Clamp(maxEntryBytes, 1, MaxEntryPayloadBytes);
        int cap = Math.Clamp(expectedUncomp > 0 ? expectedUncomp : limit, 1, limit);
        byte[]? sharedBlockDst = null;
        int blocks = 0;
        using var outMs = new MemoryStream(Math.Min(cap, 65536));
        while (pos + 4 <= frame.Length)
        {
            uint blockSizeField = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(pos, 4));
            pos += 4;
            if (blockSizeField == 0) break;
            if (++blocks > MaxLz4FrameBlocks) return null;

            bool isUncompressed = (blockSizeField & 0x80000000u) != 0;
            int blockSize = (int)(blockSizeField & 0x7FFFFFFFu);
            if (blockSize <= 0 || blockSize > frame.Length - pos) return null;

            if (isUncompressed)
            {
                if (blockSize > limit - outMs.Length) return null;
                outMs.Write(frame, pos, blockSize);
            }
            else
            {
                int remainingOut = limit - (int)outMs.Length;
                if (remainingOut <= 0) return null;
                sharedBlockDst ??= new byte[cap];
                int dstLen = Math.Min(remainingOut, sharedBlockDst.Length);
                int written = Lz4BlockDecompressor.Decompress(frame.AsSpan(pos, blockSize), sharedBlockDst.AsSpan(0, dstLen));
                if (written <= 0 || written > remainingOut) return null;
                outMs.Write(sharedBlockDst, 0, written);
            }

            pos += blockSize;
            if (hasBlockChecksum)
            {
                if (pos + 4 > frame.Length) return null;
                pos += 4;
            }
        }
        return outMs.ToArray();
    }

    static int ReadFull(Stream s, byte[] buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf, total, buf.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
