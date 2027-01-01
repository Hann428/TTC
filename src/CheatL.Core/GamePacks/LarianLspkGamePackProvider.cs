// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Clean-room, strictly read-only Larian Studios LSPK (.pak) provider covering
/// Divinity: Original Sin 2 (v13) and Baldur's Gate 3 (v15/v16/v18).
/// Uses built-in Zlib and clean-room Lz4BlockDecompressor purely in memory (zero disk extraction).
/// </summary>
public sealed class LarianLspkGamePackProvider : IGamePackProvider
{
    public const uint LspkMagic = 0x4B50534Cu; // "LSPK"
    const int MaxFileListBytes = 32 * 1024 * 1024;
    const int MaxEntryPayloadBytes = 4 * 1024 * 1024;

    sealed record LspkEntryMeta(
        string VirtualPath,
        ulong Offset,
        uint CompressedSize,
        uint UncompressedSize,
        byte CompressionMethod, // 0=None, 1=Zlib, 2=LZ4
        byte ArchivePart);

    public string ProviderId => "builtin.larian.lspk";
    public string DisplayName => "Larian LSPK 资源包（DOS2/BG3·只读）";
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
        string defEdData = Path.Combine(root, "DefEd", "Data");
        if (Directory.Exists(defEdData) && (File.GetAttributes(defEdData) & FileAttributes.ReparsePoint) == 0)
            searchDirs.Add(defEdData);
        searchDirs.Add(root);

        foreach (string dir in searchDirs)
        {
            if (found.Count >= budget.MaxPacks) break;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.pak", SearchOption.TopDirectoryOnly); }
            catch { continue; }

            foreach (string f in files.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (found.Count >= budget.MaxPacks) break;
                if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0) continue;
                if (SniffLspk(f))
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
            var metas = ParseFileList(fs, budget.MaxEntriesPerPack * 2, cancellationToken);
            var selected = new List<(LspkEntryMeta Meta, GamePackEntry Entry)>();

            foreach (var m in metas)
            {
                if (m.ArchivePart != 0) continue;
                if (!ZipGamePackProvider.IsSafeArchiveEntryPath(m.VirtualPath)) continue;
                long sz = m.UncompressedSize > 0 ? m.UncompressedSize : m.CompressedSize;
                if (sz <= 0 || sz > Math.Min(budget.MaxEntryBytes, MaxEntryPayloadBytes)) continue;

                var format = GamePackFormatClassifier.ClassifyExtension(m.VirtualPath);
                if (format == GamePackEntryFormat.Unknown) continue;
                int prio = GamePackFormatClassifier.ScoreEntryPath(m.VirtualPath, format, sz);
                if (prio < 0) continue;

                selected.Add((m, new GamePackEntry(sourcePath, m.VirtualPath, sz, format, prio)));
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
                if (!onEntry(item.Entry, () =>
                {
                    byte[]? data = ReadPayload(fs, captured);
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

    static bool SniffLspk(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 40) return false;
            Span<byte> hdr = stackalloc byte[8];
            if (fs.Read(hdr) != 8) return false;
            return BinaryPrimitives.ReadUInt32LittleEndian(hdr[..4]) == LspkMagic &&
                   BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4)) is >= 13 and <= 18;
        }
        catch { return false; }
    }

    static List<LspkEntryMeta> ParseFileList(Stream fs, int maxEntries, CancellationToken ct)
    {
        if (fs.Length < 40) return [];
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

        uint magic = br.ReadUInt32();
        uint version = br.ReadUInt32();
        if (magic != LspkMagic || version is < 13 or > 18) return [];

        ulong fileListOffset = br.ReadUInt64();
        uint fileListSize = br.ReadUInt32();
        if (fileListOffset >= (ulong)fs.Length || fileListSize < 8 || fileListSize > MaxFileListBytes) return [];

        fs.Position = (long)fileListOffset;
        if (fs.Position + 8 > fs.Length) return [];
        uint numFiles = br.ReadUInt32();
        uint compressedListSize = br.ReadUInt32();
        if (numFiles == 0 || numFiles > 500_000 || compressedListSize == 0 || compressedListSize > MaxFileListBytes) return [];
        if (fs.Position + compressedListSize > fs.Length) return [];

        int entrySize = version switch
        {
            >= 18 => 272,
            >= 15 => 296,
            _ => 280
        };

        long expectedUncomp = (long)numFiles * entrySize;
        if (expectedUncomp > MaxFileListBytes) return [];

        byte[] compList = br.ReadBytes((int)compressedListSize);
        byte[] rawList = Lz4BlockDecompressor.Decompress(compList, (int)expectedUncomp);

        int take = (int)Math.Min(numFiles, (uint)maxEntries);
        var results = new List<LspkEntryMeta>(take);
        for (int i = 0; i < take; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rec = rawList.AsSpan(i * entrySize, entrySize);
            int nul = rec[..256].IndexOf((byte)0);
            string name = Encoding.UTF8.GetString(nul >= 0 ? rec[..nul] : rec[..256]).Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(name)) continue;

            if (version >= 18)
            {
                uint offLo = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(256, 4));
                ushort offHi = BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(260, 2));
                ulong offset = offLo | ((ulong)offHi << 32);
                byte part = rec[262];
                byte flags = rec[263];
                uint compSize = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(264, 4));
                uint uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(268, 4));
                results.Add(new LspkEntryMeta(name, offset, compSize, uncompSize, (byte)(flags & 0x0F), part));
            }
            else if (version >= 15)
            {
                ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(rec.Slice(256, 8));
                ulong rawComp = BinaryPrimitives.ReadUInt64LittleEndian(rec.Slice(264, 8));
                ulong rawUncomp = BinaryPrimitives.ReadUInt64LittleEndian(rec.Slice(272, 8));
                if (rawComp > uint.MaxValue || rawUncomp > uint.MaxValue) continue;
                uint compSize = (uint)rawComp;
                uint uncompSize = (uint)rawUncomp;
                byte part = (byte)BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(280, 4));
                byte flags = (byte)(BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(284, 4)) & 0x0F);
                results.Add(new LspkEntryMeta(name, offset, compSize, uncompSize, flags, part));
            }
            else
            {
                ulong offset = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(256, 4));
                uint compSize = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(260, 4));
                uint uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(264, 4));
                byte part = (byte)BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(268, 4));
                byte flags = (byte)(BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(272, 4)) & 0x0F);
                results.Add(new LspkEntryMeta(name, offset, compSize, uncompSize, flags, part));
            }
        }
        return results;
    }

    static byte[]? ReadPayload(Stream fs, LspkEntryMeta target)
    {
        long payloadLen = target.CompressionMethod == 0
            ? (target.UncompressedSize > 0 ? target.UncompressedSize : target.CompressedSize)
            : target.CompressedSize;
        if (payloadLen < 0 || payloadLen > MaxEntryPayloadBytes
            || target.Offset > (ulong)fs.Length
            || (ulong)payloadLen > (ulong)fs.Length - target.Offset)
            return null;

        byte[] raw = new byte[payloadLen];
        fs.Position = (long)target.Offset;
        if (ReadFull(fs, raw) != raw.Length) return null;

        if (target.CompressionMethod == 0)
            return raw;

        if (target.CompressionMethod == 1)
        {
            using var ms = new MemoryStream(raw, writable: false);
            using var zs = new ZLibStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream((int)Math.Min(target.UncompressedSize, MaxEntryPayloadBytes));
            byte[] buf = new byte[8192];
            int total = 0;
            while (true)
            {
                int n = zs.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                total += n;
                if (total > MaxEntryPayloadBytes) return null;
                outMs.Write(buf, 0, n);
            }
            return outMs.ToArray();
        }

        if (target.CompressionMethod == 2)
        {
            if (target.UncompressedSize > MaxEntryPayloadBytes) return null;
            return Lz4BlockDecompressor.Decompress(raw, (int)target.UncompressedSize);
        }

        return null;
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
