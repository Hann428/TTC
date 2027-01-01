// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Read-only metadata summary of an Unreal Engine 4.26–5.5 IoStore (.utoc) container.
/// Strictly read-only: never writes or extracts files and never claims to decrypt encrypted containers.
/// </summary>
public sealed record UnrealIoStoreSummary(
    string FileName,
    byte TocVersion,
    uint EntryCount,
    uint CompressedBlockCount,
    bool IsCompressed,
    bool IsEncrypted,
    bool IsSigned,
    bool IsIndexed,
    IReadOnlyList<string> CompressionMethods,
    string MountPoint,
    int IndexedFileCount,
    IReadOnlyList<string> SamplePaths);

/// <summary>
/// Clean-room, strictly read-only Unreal Engine IoStore (.utoc) header &amp; unencrypted DirectoryIndex inspector.
/// </summary>
public static class UnrealIoStoreInspector
{
    static readonly byte[] TocMagic = Encoding.ASCII.GetBytes("-==--==--==--==-");
    const int ExpectedHeaderSize = 144;
    const uint MaxEntryCount = 2_000_000;
    const uint MaxBlockCount = 4_000_000;
    const uint MaxDirectoryIndexBytes = 8 * 1024 * 1024;
    const int MaxDirDepth = 24;

    const byte FlagCompressed = 1 << 0;
    const byte FlagEncrypted = 1 << 1;
    const byte FlagSigned = 1 << 2;
    const byte FlagIndexed = 1 << 3;

    public static IReadOnlyList<string> DiscoverUtocFiles(string gameRoot, int maxFiles = 8, CancellationToken ct = default)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(gameRoot) || !Directory.Exists(gameRoot)) return found;

        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((gameRoot, 0));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (queue.TryDequeue(out var item) && found.Count < maxFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (!visited.Add(item.Dir)) continue;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(item.Dir))
                {
                    ct.ThrowIfCancellationRequested();
                    if (found.Count >= maxFiles) break;
                    FileAttributes attr;
                    try { attr = File.GetAttributes(entry); }
                    catch { continue; }
                    if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        string dirName = Path.GetFileName(entry);
                        if (item.Depth < 4 && !dirName.StartsWith('.')
                            && !dirName.Equals("Saved", StringComparison.OrdinalIgnoreCase)
                            && !dirName.Equals("Logs", StringComparison.OrdinalIgnoreCase))
                        {
                            queue.Enqueue((entry, item.Depth + 1));
                        }
                        continue;
                    }
                    if (entry.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase))
                        found.Add(entry);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return found;
    }

    public static UnrealIoStoreSummary? InspectFile(string utocPath, int maxSamplePaths = 48, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(utocPath) || !File.Exists(utocPath)) return null;
        try
        {
            string norm = SavePaths.Normalize(utocPath);
            SavePaths.CheckLinks(norm);
            using var fs = new FileStream(norm, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return InspectStream(fs, Path.GetFileName(norm), maxSamplePaths, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    public static UnrealIoStoreSummary? InspectStream(Stream stream, string fileName, int maxSamplePaths = 48, CancellationToken ct = default)
    {
        if (stream == null || !stream.CanRead || !stream.CanSeek || stream.Length < ExpectedHeaderSize)
            return null;

        stream.Position = 0;
        byte[] hdr = new byte[ExpectedHeaderSize];
        if (ReadFull(stream, hdr) != ExpectedHeaderSize) return null;
        if (!hdr.AsSpan(0, 16).SequenceEqual(TocMagic)) return null;

        byte version = hdr[0x10];
        if (version is < 1 or > 10) return null;
        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x14, 4));
        if (headerSize < ExpectedHeaderSize || headerSize > 512) return null;

        uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x18, 4));
        uint blockCount = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x1C, 4));
        uint blockEntrySize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x20, 4));
        uint compMethodCount = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x24, 4));
        uint compMethodNameLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x28, 4));
        uint dirIndexSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x30, 4));
        byte flags = hdr[0x50];
        uint perfectHashSeedsCount = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x54, 4));
        uint chunksWithoutHashCount = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x60, 4));

        if (entryCount > MaxEntryCount || blockCount > MaxBlockCount) return null;
        if (blockEntrySize is < 8 or > 64) return null;
        if (compMethodCount > 16 || (compMethodCount > 0 && compMethodNameLen is < 4 or > 128)) return null;

        bool isCompressed = (flags & FlagCompressed) != 0;
        bool isEncrypted = (flags & FlagEncrypted) != 0;
        bool isSigned = (flags & FlagSigned) != 0;
        bool isIndexed = (flags & FlagIndexed) != 0;

        // Compute table offsets safely with 64-bit checked/bounded math
        long pos = headerSize;
        long chunkIdsBytes = (long)entryCount * 12L;
        long offsetLengthsBytes = (long)entryCount * 10L;
        long perfectHashBytes = version >= 4 ? (long)perfectHashSeedsCount * 4L : 0L;
        long withoutHashBytes = version >= 5 ? (long)chunksWithoutHashCount * 4L : 0L;
        long compBlocksBytes = (long)blockCount * blockEntrySize;
        long compMethodsBytes = (long)compMethodCount * compMethodNameLen;

        if (!TryAdvance(ref pos, chunkIdsBytes, stream.Length)
            || !TryAdvance(ref pos, offsetLengthsBytes, stream.Length)
            || !TryAdvance(ref pos, perfectHashBytes, stream.Length)
            || !TryAdvance(ref pos, withoutHashBytes, stream.Length)
            || !TryAdvance(ref pos, compBlocksBytes, stream.Length))
        {
            return new UnrealIoStoreSummary(fileName, version, entryCount, blockCount,
                isCompressed, isEncrypted, isSigned, isIndexed, [], "", 0, []);
        }

        // Read compression method names
        var methods = new List<string>();
        if (compMethodsBytes > 0 && compMethodsBytes <= stream.Length - pos)
        {
            byte[] methodBuf = new byte[compMethodsBytes];
            stream.Position = pos;
            if (ReadFull(stream, methodBuf) == methodBuf.Length)
            {
                for (uint i = 0; i < compMethodCount; i++)
                {
                    int off = (int)(i * compMethodNameLen);
                    var slice = methodBuf.AsSpan(off, (int)compMethodNameLen);
                    int nul = slice.IndexOf((byte)0);
                    if (nul >= 0) slice = slice[..nul];
                    string name = Encoding.ASCII.GetString(slice).Trim();
                    if (name.Length > 0 && name.All(c => c is >= ' ' and <= '~'))
                        methods.Add(name);
                }
            }
            pos += compMethodsBytes;
        }
        else if (compMethodsBytes > 0)
        {
            return new UnrealIoStoreSummary(fileName, version, entryCount, blockCount,
                isCompressed, isEncrypted, isSigned, isIndexed, methods, "", 0, []);
        }

        // Skip optional signature block if Signed flag is set
        if (isSigned)
        {
            if (pos + 4 > stream.Length)
            {
                return new UnrealIoStoreSummary(fileName, version, entryCount, blockCount,
                    isCompressed, isEncrypted, isSigned, isIndexed, methods, "", 0, []);
            }
            stream.Position = pos;
            byte[] hashSzBuf = new byte[4];
            if (ReadFull(stream, hashSzBuf) != 4)
                return new UnrealIoStoreSummary(fileName, version, entryCount, blockCount,
                    isCompressed, isEncrypted, isSigned, isIndexed, methods, "", 0, []);
            int hashSize = BinaryPrimitives.ReadInt32LittleEndian(hashSzBuf);
            pos += 4;
            if (hashSize < 0 || hashSize > 1024 * 1024
                || !TryAdvance(ref pos, (long)hashSize * 2L, stream.Length)
                || !TryAdvance(ref pos, (long)blockCount * 20L, stream.Length))
            {
                return new UnrealIoStoreSummary(fileName, version, entryCount, blockCount,
                    isCompressed, isEncrypted, isSigned, isIndexed, methods, "", 0, []);
            }
        }

        string mountPoint = "";
        int indexedFiles = 0;
        var samplePaths = new List<string>();

        if (isIndexed && !isEncrypted && dirIndexSize >= 16 && dirIndexSize <= MaxDirectoryIndexBytes
            && dirIndexSize <= stream.Length - pos)
        {
            byte[] dirBuf = new byte[dirIndexSize];
            stream.Position = pos;
            if (ReadFull(stream, dirBuf) == dirBuf.Length)
            {
                TryParseDirectoryIndex(dirBuf, Math.Clamp(maxSamplePaths, 0, 256),
                    out mountPoint, out indexedFiles, samplePaths, ct);
            }
        }

        return new UnrealIoStoreSummary(
            fileName, version, entryCount, blockCount,
            isCompressed, isEncrypted, isSigned, isIndexed,
            methods, mountPoint, indexedFiles, samplePaths);
    }

    static bool TryParseDirectoryIndex(
        byte[] buf,
        int maxSamplePaths,
        out string mountPoint,
        out int totalFiles,
        List<string> samplePaths,
        CancellationToken ct)
    {
        mountPoint = "";
        totalFiles = 0;
        int pos = 0;

        if (!TryReadFString(buf, ref pos, out mountPoint)) return false;

        if (pos + 4 > buf.Length) return false;
        int dirCount = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(pos, 4));
        pos += 4;
        if (dirCount < 0 || dirCount > 250_000 || (long)dirCount * 16L > buf.Length - pos) return false;

        var dirs = new (uint Name, uint FirstChild, uint NextSibling, uint FirstFile)[dirCount];
        for (int i = 0; i < dirCount; i++)
        {
            if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
            dirs[i] = (
                BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 4, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 8, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 12, 4)));
            pos += 16;
        }

        if (pos + 4 > buf.Length) return false;
        int fileCount = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(pos, 4));
        pos += 4;
        if (fileCount < 0 || fileCount > 500_000 || (long)fileCount * 12L > buf.Length - pos) return false;

        var files = new (uint Name, uint NextFile, uint UserData)[fileCount];
        for (int i = 0; i < fileCount; i++)
        {
            if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
            files[i] = (
                BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 4, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 8, 4)));
            pos += 12;
        }

        if (pos + 4 > buf.Length) return false;
        int strCount = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(pos, 4));
        pos += 4;
        if (strCount < 0 || strCount > 500_000) return false;

        var strings = new string[strCount];
        for (int i = 0; i < strCount; i++)
        {
            if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
            if (!TryReadFString(buf, ref pos, out strings[i])) return false;
        }

        totalFiles = fileCount;
        if (dirCount == 0 || maxSamplePaths <= 0) return true;

        // Iterative DFS from root directory 0 with cycle protection
        var visitedDirs = new bool[dirCount];
        var visitedFiles = new bool[fileCount];
        var stack = new Stack<(uint DirIdx, string Prefix, int Depth)>();
        var prioritized = new List<(int Score, string Path)>();
        const uint None = 0xFFFFFFFFu;

        stack.Push((0u, "", 0));
        int traversed = 0;
        while (stack.Count > 0 && traversed < 200_000)
        {
            ct.ThrowIfCancellationRequested();
            var (dirIdx, prefix, depth) = stack.Pop();
            if (dirIdx >= (uint)dirCount || visitedDirs[dirIdx] || depth > MaxDirDepth) continue;
            visitedDirs[dirIdx] = true;
            traversed++;

            var d = dirs[dirIdx];
            string seg = d.Name < (uint)strCount ? strings[d.Name] : "";
            string curPrefix = dirIdx == 0 ? "" : (prefix.Length == 0 ? seg : $"{prefix}/{seg}");

            // Walk files in this directory
            uint fIdx = d.FirstFile;
            int fileSteps = 0;
            while (fIdx != None && fIdx < (uint)fileCount && !visitedFiles[fIdx] && ++fileSteps < 50_000)
            {
                visitedFiles[fIdx] = true;
                var f = files[fIdx];
                string fname = f.Name < (uint)strCount ? strings[f.Name] : "";
                if (fname.Length > 0)
                {
                    string full = curPrefix.Length == 0 ? fname : $"{curPrefix}/{fname}";
                    int score = ScorePathForRecon(full);
                    if (prioritized.Count < maxSamplePaths * 4 || score >= 10)
                        prioritized.Add((score, full));
                }
                fIdx = f.NextFile;
            }

            // Push sibling first, then first child so DFS visits in order
            if (d.NextSibling != None && d.NextSibling < (uint)dirCount && !visitedDirs[d.NextSibling])
                stack.Push((d.NextSibling, prefix, depth));
            if (d.FirstChild != None && d.FirstChild < (uint)dirCount && !visitedDirs[d.FirstChild])
                stack.Push((d.FirstChild, curPrefix, depth + 1));
        }

        foreach (var item in prioritized
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .Take(maxSamplePaths))
        {
            samplePaths.Add(item.Path);
        }
        return true;
    }

    static int ScorePathForRecon(string path)
    {
        string low = path.ToLowerInvariant();
        if (low.EndsWith(".ini", StringComparison.Ordinal) || low.EndsWith(".json", StringComparison.Ordinal)
            || low.EndsWith(".locres", StringComparison.Ordinal) || low.EndsWith(".csv", StringComparison.Ordinal))
            return 30;
        if (low.Contains("datatable", StringComparison.Ordinal) || low.Contains("item", StringComparison.Ordinal)
            || low.Contains("weapon", StringComparison.Ordinal) || low.Contains("stat", StringComparison.Ordinal)
            || low.Contains("config/", StringComparison.Ordinal) || low.Contains("localization/", StringComparison.Ordinal))
            return 20;
        if (low.Contains("player", StringComparison.Ordinal) || low.Contains("character", StringComparison.Ordinal)
            || low.Contains("recipe", StringComparison.Ordinal) || low.Contains("inventory", StringComparison.Ordinal))
            return 15;
        return 1;
    }

    static bool TryReadFString(byte[] buf, ref int pos, out string value)
    {
        value = "";
        if (pos + 4 > buf.Length) return false;
        int len = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(pos, 4));
        pos += 4;
        if (len == 0) return true;
        if (len > 0)
        {
            if (len > 4096 || len > buf.Length - pos) return false;
            int textLen = buf[pos + len - 1] == 0 ? len - 1 : len;
            value = Encoding.UTF8.GetString(buf, pos, textLen);
            pos += len;
            return true;
        }
        long charCount = -(long)len;
        if (charCount > 4096 || charCount * 2L > buf.Length - pos) return false;
        int byteLen = (int)(charCount * 2);
        int trimmed = byteLen >= 2 && buf[pos + byteLen - 2] == 0 && buf[pos + byteLen - 1] == 0 ? byteLen - 2 : byteLen;
        value = Encoding.Unicode.GetString(buf, pos, trimmed);
        pos += byteLen;
        return true;
    }

    static bool TryAdvance(ref long pos, long delta, long limit)
    {
        if (delta < 0 || delta > limit - pos) return false;
        pos += delta;
        return true;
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
