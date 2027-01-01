// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Bounded, strictly read-only provider for Electron/Chromium .asar archives (e.g. resources/app.asar).
/// Reads only the Chromium Pickle JSON directory header and streams selected config/table entries on demand.
/// </summary>
public sealed class ElectronAsarGamePackProvider : IGamePackProvider
{
    const int MaxHeaderJsonBytes = 16 * 1024 * 1024;
    const int MaxTreeDepth = 16;
    const int MaxVisitedNodes = 64_000;

    public string ProviderId => "builtin.electron.asar";
    public string DisplayName => "Electron ASAR 资源包（只读）";
    public GamePackKind Kind => GamePackKind.Custom;
    public int Priority => 90;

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
        var dirs = new[] { root, Path.Combine(root, "resources") };
        foreach (string dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.asar"))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    if (new FileInfo(file).Length >= 24)
                        found.Add(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        return found
            .Distinct(StringComparer.OrdinalIgnoreCase)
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

        using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length < 24) return;

        Span<byte> hdr = stackalloc byte[16];
        if (fs.Read(hdr) != 16) return;
        uint outerSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[..4]);
        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
        uint jsonLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);
        if (outerSize != 4u || headerSize < 8u || jsonLen < 2u || jsonLen > MaxHeaderJsonBytes)
            return;
        long dataBaseOffset = 8L + headerSize;
        if (16L + jsonLen > fs.Length || dataBaseOffset > fs.Length)
            return;

        byte[] jsonBytes = new byte[jsonLen];
        int totalRead = 0;
        while (totalRead < jsonBytes.Length)
        {
            int n = fs.Read(jsonBytes, totalRead, jsonBytes.Length - totalRead);
            if (n <= 0) return;
            totalRead += n;
        }

        var selected = new List<(long Offset, long Size, GamePackEntry Meta)>();
        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            int visited = 0;
            WalkAsarNode(doc.RootElement, "", 0, ref visited, sourcePath, dataBaseOffset, fs.Length, budget, selected, cancellationToken);
        }
        catch (JsonException)
        {
            return;
        }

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

    static void WalkAsarNode(
        JsonElement node,
        string prefix,
        int depth,
        ref int visited,
        string sourcePath,
        long dataBaseOffset,
        long fileLength,
        GamePackIndexBudget budget,
        List<(long Offset, long Size, GamePackEntry Meta)> selected,
        CancellationToken ct)
    {
        if (depth > MaxTreeDepth || visited >= MaxVisitedNodes || node.ValueKind != JsonValueKind.Object)
            return;
        if (!node.TryGetProperty("files", out JsonElement files) || files.ValueKind != JsonValueKind.Object)
            return;

        foreach (var prop in files.EnumerateObject())
        {
            if ((++visited & 511) == 0) ct.ThrowIfCancellationRequested();
            if (visited > MaxVisitedNodes) return;

            string name = prop.Name;
            if (name is "node_modules" or ".git" or "locales") continue;
            string relPath = prefix.Length == 0 ? name : $"{prefix}/{name}";
            var val = prop.Value;
            if (val.ValueKind != JsonValueKind.Object) continue;

            if (val.TryGetProperty("files", out _))
            {
                WalkAsarNode(val, relPath, depth + 1, ref visited, sourcePath, dataBaseOffset, fileLength, budget, selected, ct);
                continue;
            }
            if (val.TryGetProperty("unpacked", out var unp) && unp.ValueKind == JsonValueKind.True)
                continue;
            if (!val.TryGetProperty("size", out var szEl) || szEl.ValueKind != JsonValueKind.Number || !szEl.TryGetInt64(out long size))
                continue;
            if (size <= 0 || size > budget.MaxEntryBytes) continue;
            if (!val.TryGetProperty("offset", out var offEl)) continue;

            long relOffset;
            if (offEl.ValueKind == JsonValueKind.String)
            {
                if (!long.TryParse(offEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out relOffset))
                    continue;
            }
            else if (offEl.ValueKind != JsonValueKind.Number || !offEl.TryGetInt64(out relOffset))
            {
                continue;
            }
            if (relOffset < 0 || relOffset > fileLength - dataBaseOffset || size > fileLength - dataBaseOffset - relOffset) continue;

            long absOffset = dataBaseOffset + relOffset;
            if (!ZipGamePackProvider.IsSafeArchiveEntryPath(relPath)) continue;

            var format = GamePackFormatClassifier.ClassifyExtension(relPath);
            if (format == GamePackEntryFormat.Unknown) continue;
            int prio = GamePackFormatClassifier.ScoreEntryPath(relPath, format, size);
            if (prio < 0) continue;

            selected.Add((absOffset, size, new GamePackEntry(sourcePath, relPath, size, format, prio)));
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
}
