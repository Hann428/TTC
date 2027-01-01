// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Bounded, strictly read-only provider for RPG Maker archives and data tables:
/// - RPG Maker MV / MZ: loose JSON data tables under data/ or www/data/ (Actors, Items, Weapons, Armors, Skills, Enemies, System).
/// - RPG Maker XP / VX / VX Ace: RGSSAD (v1), RGSS2A (v2), RGSS3A (v3) rolling-XOR archives (clean-room MIT spec).
/// Never writes to disk and never executes scripts or Ruby Marshal payloads.
/// </summary>
public sealed class RpgMakerGamePackProvider : IGamePackProvider
{
    const int MaxRgssEntries = 65_536;
    const int MaxEntryNameBytes = 512;
    const uint RgssV1InitialKey = 0xDEADCAFEu;

    static readonly string[] MvMzDatabaseFiles =
    [
        "Actors.json", "Items.json", "Weapons.json", "Armors.json",
        "Skills.json", "Enemies.json", "Classes.json", "States.json", "System.json"
    ];

    static readonly string[] RgssArchiveNames = ["Game.rgss3a", "Game.rgss2a", "Game.rgssad"];

    public sealed record RgssArchiveEntry(string Path, long Offset, uint Length, uint FileKey);

    public string ProviderId => "builtin.rpgmaker";
    public string DisplayName => "RPG Maker 数据库与 RGSS 资源包（只读）";
    public GamePackKind Kind => GamePackKind.Custom;
    public int Priority => 92;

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

        var sources = new List<string>();
        try
        {
            // 1. RGSSAD / RGSS2A / RGSS3A archives in root
            foreach (string name in RgssArchiveNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string p = Path.Combine(root, name);
                if (IsSafeFile(p) && TryReadRgssVersion(p, out _))
                    sources.Add(p);
            }
            foreach (string entry in Directory.EnumerateFiles(root, "*.rgss*").Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (sources.Contains(entry, StringComparer.OrdinalIgnoreCase)) continue;
                string ext = Path.GetExtension(entry).ToLowerInvariant();
                if (ext is ".rgssad" or ".rgss2a" or ".rgss3a" && IsSafeFile(entry) && TryReadRgssVersion(entry, out _))
                    sources.Add(entry);
            }

            // 2. RPG Maker MV/MZ data directories (www/data or data containing System.json + Actors/Items)
            foreach (string sub in new[] { Path.Combine(root, "www", "data"), Path.Combine(root, "data") })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Directory.Exists(sub) || (File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                    continue;
                string sysJson = Path.Combine(sub, "System.json");
                string actorsJson = Path.Combine(sub, "Actors.json");
                string itemsJson = Path.Combine(sub, "Items.json");
                if (IsSafeFile(sysJson) && (IsSafeFile(actorsJson) || IsSafeFile(itemsJson)))
                    sources.Add(sub);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }

        return sources.Take(budget.MaxPacks).ToArray();
    }

    public void CollectEntries(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(onEntry);
        if (string.IsNullOrWhiteSpace(sourcePath)) return;

        if (Directory.Exists(sourcePath))
        {
            CollectMvMzJsonDirectory(sourcePath, budget, onEntry, cancellationToken);
            return;
        }
        if (File.Exists(sourcePath))
        {
            CollectRgssArchive(sourcePath, budget, onEntry, cancellationToken);
        }
    }

    /// <summary>
    /// Lists all entries inside an RGSSAD / RGSS2A / RGSS3A archive without extracting to disk.
    /// </summary>
    public static IReadOnlyList<RgssArchiveEntry> ListRgssEntries(string archivePath, int maxEntries = MaxRgssEntries)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath)) return [];
        try
        {
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return ParseRgssTable(fs, Math.Clamp(maxEntries, 1, MaxRgssEntries));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return [];
        }
    }

    /// <summary>
    /// Decrypts a bounded byte slice of a single RGSS entry in memory using the rolling (key * 7 + 3) XOR cipher.
    /// </summary>
    public static byte[] ReadRgssEntryBytes(string archivePath, RgssArchiveEntry entry, int maxBytes)
    {
        if (entry.Length == 0 || maxBytes <= 0) return [];
        int toRead = (int)Math.Min(entry.Length, (uint)maxBytes);
        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (entry.Offset < 0 || entry.Offset > fs.Length || toRead > fs.Length - entry.Offset) return [];
        fs.Position = entry.Offset;
        byte[] buf = new byte[toRead];
        int read = ReadExactOrAvailable(fs, buf);
        if (read < toRead) Array.Resize(ref buf, read);
        DecryptRollingXor(buf, entry.FileKey);
        return buf;
    }

    /// <summary>
    /// Extracts an ID -> display name dictionary from an RPG Maker MV/MZ JSON array table (Items/Weapons/Armors/Actors/Skills).
    /// </summary>
    public static IReadOnlyDictionary<int, string> TryExtractMvMzIdNames(string jsonText, int maxItems = 4096) =>
        TryExtractIdNames64(jsonText,maxItems).Where(kv => kv.Key <= int.MaxValue)
            .ToDictionary(kv => (int)kv.Key, kv => kv.Value);

    public static IReadOnlyDictionary<ulong,string> TryExtractIdNames64(string jsonText, int maxItems = 4096)
    {
        if (string.IsNullOrWhiteSpace(jsonText) || jsonText.Length > 8 * 1024 * 1024 || maxItems <= 0)
            return new Dictionary<ulong,string>();
        try
        {
            using var doc = JsonDocument.Parse(jsonText,new JsonDocumentOptions { MaxDepth=32, AllowDuplicateProperties=false });
            if (doc.RootElement.ValueKind == JsonValueKind.Array) return ReadIdNames(doc.RootElement,maxItems);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or InvalidDataException) { }
        return new Dictionary<ulong,string>();
    }

    internal static Dictionary<ulong,string> ReadIdNames(JsonElement array, int maxItems)
    {
        var map = new Dictionary<ulong,string>();
        if (array.GetArrayLength() > 65536) return map;
        var seen = new HashSet<ulong>();
        int count = 0;
        foreach (var item in array.EnumerateArray())
        {
            count++;
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id",out var key)
                || key.ValueKind != JsonValueKind.Number || !key.TryGetUInt64(out var id) || id == 0) continue;
            // Conflicting records must never be resolved by enumeration order, even after the visible limit.
            if (!seen.Add(id)) { map.Remove(id); continue; }
            if (count > maxItems || !item.TryGetProperty("name",out var display) || display.ValueKind != JsonValueKind.String) continue;
            var name = display.GetString()?.Trim();
            if (name is { Length: >0 and <=96 } && !name.Any(char.IsControl) && !name.Contains('\uFFFD')) map.Add(id,name);
        }
        return map;
    }

    static void CollectMvMzJsonDirectory(
        string dataDir,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken)
    {
        int yielded = 0;
        foreach (string fileName in MvMzDatabaseFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (yielded >= budget.MaxEntriesPerPack) break;
            try
            {
                string full = Path.Combine(dataDir, fileName);
                if (!IsSafeFile(full)) continue;
                var info = new FileInfo(full);
                if (info.Length <= 0 || info.Length > budget.MaxEntryBytes) continue;
                var meta = new GamePackEntry(dataDir, "data/" + fileName, info.Length, GamePackEntryFormat.Json, Priority: 90);
                yielded++;
                bool cont = onEntry(meta, () => new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                if (!cont) return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException) { }
        }
    }

    static void CollectRgssArchive(
        string archivePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken)
    {
        try
        {
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var entries = ParseRgssTable(fs, Math.Min(MaxRgssEntries, budget.MaxEntriesPerPack * 8));
            int yielded = 0;
            foreach (var e in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (yielded >= budget.MaxEntriesPerPack) break;
                if (e.Length == 0 || e.Length > budget.MaxEntryBytes) continue;
                var fmt = GamePackFormatClassifier.ClassifyExtension(e.Path);
                if (fmt == GamePackEntryFormat.Unknown) continue;
                int prio = GamePackFormatClassifier.ScoreEntryPath(e.Path, fmt, e.Length);
                if (prio < 0) continue;
                var meta = new GamePackEntry(archivePath, e.Path, e.Length, fmt, prio);
                yielded++;
                var captured = e;
                bool cont = onEntry(meta, () =>
                {
                    byte[] bytes = ReadRgssEntryBytes(archivePath, captured, budget.MaxEntryBytes);
                    return new MemoryStream(bytes, writable: false);
                });
                if (!cont) return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    static List<RgssArchiveEntry> ParseRgssTable(FileStream fs, int maxEntries)
    {
        var results = new List<RgssArchiveEntry>();
        if (fs.Length < 12) return results;
        fs.Position = 0;
        Span<byte> hdr = stackalloc byte[8];
        if (fs.Read(hdr) != 8) return results;
        if (!hdr[..7].SequenceEqual("RGSSAD\0"u8)) return results;
        byte version = hdr[7];

        if (version is 1 or 2)
        {
            uint magic = RgssV1InitialKey;
            Span<byte> u32 = stackalloc byte[4];
            while (fs.Position + 4 <= fs.Length && results.Count < maxEntries)
            {
                if (fs.Read(u32) != 4) break;
                uint nameLen = BinaryPrimitives.ReadUInt32LittleEndian(u32) ^ magic;
                magic = unchecked(magic * 7u + 3u);
                if (nameLen == 0 || nameLen > MaxEntryNameBytes || fs.Position + nameLen + 4 > fs.Length) break;

                byte[] nameBytes = new byte[nameLen];
                if (fs.Read(nameBytes, 0, nameBytes.Length) != nameBytes.Length) break;
                for (int i = 0; i < nameBytes.Length; i++)
                {
                    nameBytes[i] ^= (byte)(magic & 0xFF);
                    magic = unchecked(magic * 7u + 3u);
                }

                if (fs.Read(u32) != 4) break;
                uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(u32) ^ magic;
                magic = unchecked(magic * 7u + 3u);
                long dataOffset = fs.Position;
                if (dataOffset + dataLen > fs.Length) break;

                string path = NormalizeSafeEntryPath(GamePackIndexer.StrictUtf8.GetString(nameBytes));
                if (path.Length > 0)
                    results.Add(new RgssArchiveEntry(path, dataOffset, dataLen, magic));
                fs.Position = dataOffset + dataLen;
            }
        }
        else if (version == 3)
        {
            Span<byte> u32 = stackalloc byte[4];
            if (fs.Read(u32) != 4) return results;
            uint rawKey = BinaryPrimitives.ReadUInt32LittleEndian(u32);
            uint tableKey = unchecked(rawKey * 9u + 3u);

            Span<byte> rec = stackalloc byte[16];
            while (fs.Position + 16 <= fs.Length && results.Count < maxEntries)
            {
                if (fs.Read(rec) != 16) break;
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(rec[0..4]) ^ tableKey;
                if (offset == 0) break; // End of RGSS3A table
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(rec[4..8]) ^ tableKey;
                uint fileKey = BinaryPrimitives.ReadUInt32LittleEndian(rec[8..12]) ^ tableKey;
                uint nameLen = BinaryPrimitives.ReadUInt32LittleEndian(rec[12..16]) ^ tableKey;
                if (nameLen == 0 || nameLen > MaxEntryNameBytes || fs.Position + nameLen > fs.Length) break;

                byte[] nameBytes = new byte[nameLen];
                if (fs.Read(nameBytes, 0, nameBytes.Length) != nameBytes.Length) break;
                DecryptFixed4ByteXor(nameBytes, tableKey);

                if (offset + (long)size > fs.Length) continue;
                string path = NormalizeSafeEntryPath(GamePackIndexer.StrictUtf8.GetString(nameBytes));
                if (path.Length > 0)
                    results.Add(new RgssArchiveEntry(path, offset, size, fileKey));
            }
        }
        return results;
    }

    static bool TryReadRgssVersion(string path, out byte version)
    {
        version = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 12) return false;
            Span<byte> hdr = stackalloc byte[8];
            if (fs.Read(hdr) != 8) return false;
            if (!hdr[..7].SequenceEqual("RGSSAD\0"u8)) return false;
            version = hdr[7];
            return version is 1 or 2 or 3;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static void DecryptFixed4ByteXor(Span<byte> data, uint key)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] ^= (byte)((key >> ((i & 3) * 8)) & 0xFF);
    }

    internal static void DecryptRollingXor(Span<byte> data, uint magicKey)
    {
        uint k = magicKey;
        for (int i = 0; i < data.Length; i += 4)
        {
            uint cur = k;
            int lim = Math.Min(4, data.Length - i);
            for (int j = 0; j < lim; j++)
            {
                data[i + j] ^= (byte)(cur & 0xFF);
                cur >>= 8;
            }
            k = unchecked(k * 7u + 3u);
        }
    }

    static string NormalizeSafeEntryPath(string raw)
    {
        string p = raw.Replace('\0', ' ').Trim().Replace('\\', '/');
        if (p.Length == 0 || p.StartsWith('/') || p.Contains("..", StringComparison.Ordinal) || p.Contains(':'))
            return "";
        return p;
    }

    static bool IsSafeFile(string path) =>
        File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    static int ReadExactOrAvailable(Stream s, byte[] buf)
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
