// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

public sealed record GodotPckHeaderInfo(
    uint FormatVersion,
    uint EngineMajor,
    uint EngineMinor,
    uint EnginePatch,
    bool IsDirectoryEncrypted,
    bool HasRelativeFileBase,
    bool IsEmbeddedInExecutable);

/// <summary>
/// Bounded, strictly read-only provider for Godot 3/4 PCK archives (standalone .pck and embedded-PCK .exe).
/// Parses the GDPC v1/v2/v3 directory header without extracting files to disk, streaming only selected
/// text/script/resource entries (.gd, .tres, .cfg, .json, .ini, .csv) on demand. Encrypted packs fail closed cleanly.
/// </summary>
public sealed class GodotPckGamePackProvider : IGamePackProvider
{
    const uint GdpcMagic = 0x43504447u; // "GDPC"
    const uint DirEncryptedFlag = 1u;
    const uint RelFileBaseFlag = 2u;
    const uint FileEncryptedFlag = 1u;
    const uint FileRemovalFlag = 2u;
    const int MaxPckFileCount = 128_000;

    public static GodotPckHeaderInfo? InspectHeader(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return null;
        try
        {
            using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!TryLocatePckBounds(fs, out long pckStart, out long pckEnd) || pckEnd - pckStart < 28)
                return null;
            fs.Position = pckStart;
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
            if (br.ReadUInt32() != GdpcMagic) return null;
            uint fmt = br.ReadUInt32();
            if (fmt is < 1u or > 4u) return null;
            uint major = br.ReadUInt32();
            uint minor = br.ReadUInt32();
            uint patch = br.ReadUInt32();
            bool encDir = false;
            bool relBase = fmt >= 3u;
            if (fmt >= 2u && fs.Position + 4 <= pckEnd)
            {
                uint flags = br.ReadUInt32();
                encDir = (flags & DirEncryptedFlag) != 0;
                relBase = relBase || (flags & RelFileBaseFlag) != 0;
            }
            return new GodotPckHeaderInfo(fmt, major, minor, patch, encDir, relBase, pckStart > 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public string ProviderId => "builtin.godot.pck";
    public string DisplayName => "Godot PCK 资源包（只读）";
    public GamePackKind Kind => GamePackKind.GodotPck;
    public int Priority => 95;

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

        var found = new List<(string Path, int Score)>();
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileAttributes attr = File.GetAttributes(entry);
                if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Directory)) != 0)
                    continue;
                string ext = Path.GetExtension(entry);
                if (ext.Equals(".pck", StringComparison.OrdinalIgnoreCase))
                {
                    if (HasGdpcHeader(entry))
                        found.Add((entry, 100));
                }
                else if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (HasEmbeddedGdpcFooter(entry))
                        found.Add((entry, 80));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }

        return found
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .Take(budget.MaxPacks)
            .Select(x => x.Path)
            .ToArray();
    }

    public static void CollectBinaryRsrcEntries(
        string pckPath,
        int maxFiles,
        int maxEntryBytes,
        Action<string, byte[]> onRsrc,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pckPath) || !File.Exists(pckPath) || onRsrc == null) return;
        maxFiles = Math.Clamp(maxFiles, 1, 32);
        maxEntryBytes = Math.Clamp(maxEntryBytes, 1024, GodotRsrcStringReader.MaxReadBytes);
        var budget = new GamePackIndexBudget(MaxPacks: 1, MaxEntriesPerPack: maxFiles, MaxEntryBytes: maxEntryBytes);
        int delivered = 0;
        try
        {
            CollectEntriesCore(pckPath, budget, (entry, openStream) =>
            {
                if (delivered >= maxFiles) return false;
                using var stream = openStream();
                using var ms = new MemoryStream((int)Math.Min(entry.UncompressedBytes, maxEntryBytes));
                byte[] buf = new byte[16384];
                int total = 0;
                int n;
                while (total < maxEntryBytes && (n = stream.Read(buf, 0, Math.Min(buf.Length, maxEntryBytes - total))) > 0)
                {
                    ms.Write(buf, 0, n);
                    total += n;
                }
                if (total >= 32)
                {
                    delivered++;
                    onRsrc(entry.EntryPath, ms.ToArray());
                }
                return delivered < maxFiles;
            }, cancellationToken, filterMode: 1);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException) { }
    }

    public static void CollectScriptEntries(
        string pckPath,
        int maxFiles,
        int maxEntryBytes,
        Action<string, byte[]> onScript,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pckPath) || !File.Exists(pckPath) || onScript == null) return;
        maxFiles = Math.Clamp(maxFiles, 1, 48);
        maxEntryBytes = Math.Clamp(maxEntryBytes, 1024, GodotGdscBytecodeReader.MaxReadBytes);
        var budget = new GamePackIndexBudget(MaxPacks: 1, MaxEntriesPerPack: maxFiles, MaxEntryBytes: maxEntryBytes);
        int delivered = 0;
        try
        {
            CollectEntriesCore(pckPath, budget, (entry, openStream) =>
            {
                if (delivered >= maxFiles) return false;
                using var stream = openStream();
                using var ms = new MemoryStream((int)Math.Min(entry.UncompressedBytes, maxEntryBytes));
                byte[] buf = new byte[16384];
                int total = 0;
                int n;
                while (total < maxEntryBytes && (n = stream.Read(buf, 0, Math.Min(buf.Length, maxEntryBytes - total))) > 0)
                {
                    ms.Write(buf, 0, n);
                    total += n;
                }
                if (total >= 8)
                {
                    delivered++;
                    onScript(entry.EntryPath, ms.ToArray());
                }
                return delivered < maxFiles;
            }, cancellationToken, filterMode: 2);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException) { }
    }

    public void CollectEntries(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken = default)
    {
        CollectEntriesCore(sourcePath, budget, onEntry, cancellationToken, filterMode: 0);
    }

    internal static void CollectLocalization(string path, GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> visit, CancellationToken cancellation) =>
        CollectEntriesCore(path, budget, visit, cancellation, filterMode: 3);

    static void CollectEntriesCore(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken,
        int filterMode)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(onEntry);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return;

        using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!TryLocatePckBounds(fs, out long pckStart, out long pckEnd)) return;

        fs.Position = pckStart;
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
        if (pckEnd - pckStart < 88) return;

        uint magic = br.ReadUInt32();
        if (magic != GdpcMagic) return;
        uint formatVersion = br.ReadUInt32();
        if (formatVersion is < 1u or > 4u) return;
        _ = br.ReadUInt32(); // major
        _ = br.ReadUInt32(); // minor
        _ = br.ReadUInt32(); // patch

        bool separateDirectory = formatVersion >= 3u;
        ulong effectiveBase = 0;
        ulong directoryOffset = 0;
        if (formatVersion >= 2u)
        {
            if (fs.Position + 12 > pckEnd) return;
            uint flags = br.ReadUInt32();
            if ((flags & ~RelFileBaseFlag) != 0) return; // fail closed on encrypted directory, sparse bundle, or unknown flags
            ulong fileBase = br.ReadUInt64();
            bool relativeBase = separateDirectory || (flags & RelFileBaseFlag) != 0;
            if (relativeBase)
            {
                if (fileBase > (ulong)(pckEnd - pckStart)) return;
                effectiveBase = (ulong)pckStart + fileBase;
            }
            else
            {
                if (fileBase > (ulong)pckEnd) return;
                effectiveBase = fileBase;
            }
            if (separateDirectory)
            {
                if (fs.Position + 8 > pckEnd) return;
                ulong relDir = br.ReadUInt64();
                if (relDir > (ulong)(pckEnd - pckStart)) return;
                directoryOffset = (ulong)pckStart + relDir;
            }
        }

        // Skip 16 reserved uint32s (64 bytes)
        if (fs.Position + 64 > pckEnd) return;
        fs.Position += 64;
        ulong headerEnd = (ulong)fs.Position;
        if (separateDirectory)
        {
            if (effectiveBase < headerEnd || directoryOffset < headerEnd || directoryOffset + 4 > (ulong)pckEnd)
                return;
            fs.Position = (long)directoryOffset;
        }
        if (fs.Position + 4 > pckEnd) return;
        uint fileCount = br.ReadUInt32();
        if (fileCount == 0 || fileCount > MaxPckFileCount || filterMode == 3 && fileCount > 32768) return;
        long directoryStart = fs.Position;
        var names = filterMode == 3 ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;

        int fixedEntryBytes = formatVersion >= 2u ? 36 : 32;
        var selected = new List<(long Offset, long Size, GamePackEntry Meta)>();
        for (uint i = 0; i < fileCount; i++)
        {
            if ((i & 511) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (filterMode == 3 && (fs.Position + 4 > pckEnd || fs.Position-directoryStart > 4 * 1024 * 1024)) return;
            if (fs.Position + 4 > pckEnd) break;
            uint pathLen = br.ReadUInt32();
            if (pathLen == 0 || pathLen > 1024 || fs.Position + pathLen + fixedEntryBytes > pckEnd)
            {
                if (filterMode == 3) return;
                break;
            }
            byte[] pathBytes = br.ReadBytes((int)pathLen);
            int actualLen = pathBytes.Length;
            while (actualLen > 0 && pathBytes[actualLen - 1] == 0) actualLen--;
            if (pathBytes.Length != pathLen || pathBytes.AsSpan(0,actualLen).Contains((byte)0)) return;
            string rawPath;
            try { rawPath = GamePackIndexer.StrictUtf8.GetString(pathBytes, 0, actualLen); }
            catch (DecoderFallbackException) { return; }

            ulong relOffset = br.ReadUInt64();
            ulong size = br.ReadUInt64();
            fs.Position += 16; // MD5
            uint entryFlags = formatVersion >= 2u ? br.ReadUInt32() : 0u;
            if ((entryFlags & (FileEncryptedFlag | FileRemovalFlag)) != 0) continue;

            if (rawPath.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
                rawPath = rawPath[6..];
            if (!ZipGamePackProvider.IsSafeArchiveEntryPath(rawPath)) continue;
            if (size == 0 || size > (ulong)budget.MaxEntryBytes) continue;

            if (relOffset > ulong.MaxValue - effectiveBase) continue;
            ulong absOffsetU = effectiveBase + relOffset;
            if (absOffsetU > (ulong)pckEnd || size > (ulong)pckEnd - absOffsetU) continue;

            GamePackEntryFormat format;
            int prio;
            if (filterMode == 3)
            {
                string ext = Path.GetExtension(rawPath).ToLowerInvariant();
                if (ext is not (".csv" or ".translation" or ".po" or ".mo") || entryFlags != 0 || rawPath.Contains('\uFFFD')) continue;
                if (!names!.Add(rawPath)) return;
                format = GamePackEntryFormat.Unknown;
                prio = ext is ".translation" or ".po" or ".mo" ? 2 : 1;
            }
            else if (filterMode == 1)
            {
                if (!rawPath.EndsWith(".scn", StringComparison.OrdinalIgnoreCase)
                    && !rawPath.EndsWith(".res", StringComparison.OrdinalIgnoreCase))
                    continue;
                format = GamePackEntryFormat.Unknown;
                prio = rawPath.Contains("player", StringComparison.OrdinalIgnoreCase)
                    || rawPath.Contains("stat", StringComparison.OrdinalIgnoreCase)
                    || rawPath.Contains("char", StringComparison.OrdinalIgnoreCase)
                    || rawPath.Contains("item", StringComparison.OrdinalIgnoreCase)
                    || rawPath.Contains("hero", StringComparison.OrdinalIgnoreCase)
                    ? 120 : 80;
            }
            else if (filterMode == 2)
            {
                bool isScript = rawPath.EndsWith(".gdc", StringComparison.OrdinalIgnoreCase)
                    || rawPath.EndsWith(".gd", StringComparison.OrdinalIgnoreCase);
                bool isTextRes = rawPath.EndsWith(".tscn", StringComparison.OrdinalIgnoreCase)
                    || rawPath.EndsWith(".tres", StringComparison.OrdinalIgnoreCase);
                if (!isScript && !isTextRes)
                    continue;
                format = GamePackEntryFormat.Unknown;
                bool highSignalName = rawPath.Contains("player", StringComparison.OrdinalIgnoreCase)
                    || rawPath.Contains("stat", StringComparison.OrdinalIgnoreCase)
                    || rawPath.Contains("hero", StringComparison.OrdinalIgnoreCase)
                    || rawPath.Contains("combat", StringComparison.OrdinalIgnoreCase)
                    || rawPath.Contains("save", StringComparison.OrdinalIgnoreCase)
                    || rawPath.Contains("inventory", StringComparison.OrdinalIgnoreCase)
                    || rawPath.Contains("weapon", StringComparison.OrdinalIgnoreCase)
                    || rawPath.Contains("character", StringComparison.OrdinalIgnoreCase);
                prio = isScript
                    ? (highSignalName ? 130 : 95)
                    : (highSignalName ? 115 : 75);
            }
            else
            {
                format = GamePackFormatClassifier.ClassifyExtension(rawPath);
                if (format == GamePackEntryFormat.Unknown) continue;
                prio = GamePackFormatClassifier.ScoreEntryPath(rawPath, format, (long)size);
                if (prio < 0) continue;
            }

            selected.Add(((long)absOffsetU, (long)size, new GamePackEntry(sourcePath, rawPath, (long)size, format, prio)));
        }

        if (filterMode == 3 && (fs.Position - directoryStart > 4 * 1024 * 1024 ||
            selected.Any(x => x.Offset < (long)headerEnd || x.Offset < fs.Position && x.Offset+x.Size > directoryStart-4)))
            return;
        int delivered = 0;
        foreach (var item in selected
            .OrderByDescending(x => x.Meta.Priority)
            .ThenBy(x => x.Meta.UncompressedBytes)
            .ThenBy(x => x.Meta.EntryPath, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++delivered > budget.MaxEntriesPerPack) break;
            long off = item.Offset;
            long sz = item.Size;
            if (!onEntry(item.Meta, () => ReadSlice(fs, off, sz))) break;
        }
    }

    static Stream ReadSlice(FileStream fs, long offset, long size)
    {
        var buf = new byte[size];
        fs.Position = offset;
        int total = 0;
        while (total < buf.Length)
        {
            int n = fs.Read(buf, total, buf.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return new MemoryStream(buf, 0, total, writable: false);
    }

    static bool HasGdpcHeader(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> head = stackalloc byte[4];
            return fs.Read(head) == 4 && BinaryPrimitives.ReadUInt32LittleEndian(head) == GdpcMagic;
        }
        catch { return false; }
    }

    static bool HasEmbeddedGdpcFooter(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return TryLocatePckBounds(fs, out long pckStart, out _) && pckStart > 0;
        }
        catch { return false; }
    }

    static bool TryLocatePckBounds(FileStream fs, out long pckStart, out long pckEnd)
    {
        pckStart = 0;
        pckEnd = fs.Length;
        if (fs.Length < 88) return false;
        Span<byte> buf = stackalloc byte[12];
        fs.Position = 0;
        if (fs.Read(buf[..4]) == 4 && BinaryPrimitives.ReadUInt32LittleEndian(buf[..4]) == GdpcMagic)
            return true;

        if (GodotPackLocation.FindEmbedded(fs) is { } embedded && embedded.End - embedded.Start >= 88)
        {
            pckStart = embedded.Start;
            pckEnd = embedded.End;
            return true;
        }

        fs.Position = fs.Length - 12;
        if (fs.Read(buf) != 12) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(buf[8..12]) != GdpcMagic) return false;
        ulong pckSize = BinaryPrimitives.ReadUInt64LittleEndian(buf[..8]);
        if (pckSize < 88 || pckSize > (ulong)(fs.Length - 12)) return false;
        long candidate = fs.Length - 12 - (long)pckSize;
        fs.Position = candidate;
        if (fs.Read(buf[..4]) != 4 || BinaryPrimitives.ReadUInt32LittleEndian(buf[..4]) != GdpcMagic)
            return false;
        pckStart = candidate;
        pckEnd = fs.Length - 12;
        return true;
    }
}
