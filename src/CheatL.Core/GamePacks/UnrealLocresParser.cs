// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;

namespace CheatL.Core.GamePacks;

public sealed record UnrealLocresEntry(string Namespace, string Key, string Value);

/// <summary>
/// Clean-room strictly read-only binary parser for Unreal Engine 4 / 5 .locres localization tables
/// (FTextLocalizationResource versions 0 Legacy, 1 Compact, 2 Optimized, and 3 Optimized_CityHash64_UTF16).
/// Enforces strict byte, entry, and string length bounds and fails closed on corrupt/truncated inputs.
/// </summary>
public static class UnrealLocresParser
{
    public const int MaxFileBytes = 8 * 1024 * 1024;
    public const int MaxStringTableEntries = 250_000;
    public const int MaxNamespaceCount = 65_536;
    public const int MaxSingleStringChars = 4096;

    static readonly byte[] LocresMagic = Convert.FromHexString("0E147475674A03FC4A15909DC3377F1B");
    // Early TTC assets use a distinct signature. Only accept that exact compatibility header.
    static readonly byte[] CompatibilityMagic =
    [
        0x75, 0x74, 0x14, 0x0E, 0xFC, 0x8A, 0x4A, 0x43,
        0x92, 0x48, 0xB0, 0x38, 0x11, 0x8B, 0x76, 0x62
    ];

    public static IReadOnlyList<UnrealLocresEntry> ParseFile(string path, int maxEntries = 2000, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return [];
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return [];
            using var stream = File.OpenRead(path);
            if (stream.Length is < 4 or > MaxFileBytes) return [];
            byte[] data = new byte[stream.Length];
            stream.ReadExactly(data);
            if (stream.ReadByte() != -1) return [];
            return Parse(data, maxEntries, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return [];
        }
    }

    public static IReadOnlyList<UnrealLocresEntry> Parse(ReadOnlySpan<byte> data, int maxEntries = 2000, CancellationToken ct = default)
    {
        if (maxEntries <= 0 || data.Length is < 4 or > MaxFileBytes) return [];
        ct.ThrowIfCancellationRequested();
        try { return ReadTable(data, Math.Min(maxEntries, 50_000), ct); }
        catch (DecoderFallbackException) { return []; }
    }

    static IReadOnlyList<UnrealLocresEntry> ReadTable(ReadOnlySpan<byte> data, int limit, CancellationToken ct)
    {
        bool header = data.StartsWith(LocresMagic) || data.StartsWith(CompatibilityMagic);
        if (header && data.Length < 17) return [];
        int version = header ? data[16] : 0;
        if (version > 3) return [];
        int pos = header ? 17 : 0;
        string[] strings = [];
        int[] refs = [];
        if (version >= 1)
        {
            if (data.Length < 29) return [];
            long offset = BinaryPrimitives.ReadInt64LittleEndian(data[17..]);
            if (offset < 29 || offset > data.Length - 4) return [];
            pos = 25;
            int cursor = (int)offset;
            if (!TryReadInt32(data, ref cursor, out int n) || n is < 0 or > MaxStringTableEntries
                || n > (data.Length - cursor) / (version >= 2 ? 8 : 4)) return [];
            strings = new string[n];
            if (version >= 2) refs = new int[n];
            for (int i = 0; i < n; i++)
            {
                if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                if (!TryReadFString(data, ref cursor, out strings[i])) return [];
                if (version >= 2 && (!TryReadInt32(data, ref cursor, out refs[i]) || refs[i] < 0)) return [];
            }
            if (cursor != data.Length) return [];
            data = data[..(int)offset];
        }

        int declared = 0;
        if (version >= 2 && (!TryReadInt32(data, ref pos, out declared) || declared is < 0 or > MaxStringTableEntries))
            return [];
        if (!TryReadInt32(data, ref pos, out int groups) || groups is < 0 or > MaxNamespaceCount) return [];
        var results = new List<UnrealLocresEntry>(Math.Min(limit, 256));
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        int total = 0;
        for (int i = 0; i < groups; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (version >= 2 && !TryReadInt32(data, ref pos, out _)) return [];
            if (!TryReadFString(data, ref pos, out string ns) || !namespaces.Add(ns)
                || !TryReadInt32(data, ref pos, out int count) || count < 0 || count > MaxStringTableEntries - total)
                return [];
            total += count;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int j = 0; j < count; j++)
            {
                if ((j & 511) == 0) ct.ThrowIfCancellationRequested();
                if (version >= 2 && !TryReadInt32(data, ref pos, out _)) return [];
                if (!TryReadFString(data, ref pos, out string key) || key.Length == 0 || !keys.Add(key)
                    || !TryReadInt32(data, ref pos, out _)) return [];
                string value;
                if (version == 0)
                {
                    if (!TryReadFString(data, ref pos, out value)) return [];
                }
                else
                {
                    if (!TryReadInt32(data, ref pos, out int index) || (uint)index >= (uint)strings.Length) return [];
                    if (version >= 2 && --refs[index] < 0) return [];
                    value = strings[index];
                }
                // Validate the entire file even when the caller only wants a small prefix.
                if (results.Count < limit && value.Length != 0) results.Add(new(ns, key, value));
            }
        }
        if (pos != data.Length || (version >= 2 && (total != declared || refs.Any(x => x != 0)))) return [];
        return results;
    }

    // FTextLocalizationMetaDataResource, initial and compiled-culture layouts.
    // Return a virtual asset key only. Do not follow references on disk.
    internal static bool TryNativeTable(ReadOnlySpan<byte> data, out string culture, out string key)
    {
        culture = key = "";
        if (data.Length is < 25 or > 65536 ||
            !data.StartsWith(Convert.FromHexString("4FEE4CA1684855836C4C46BD70DA507C")) || data[16] > 1) return false;
        int pos = 17;
        static bool Tag(string s) => s.Length is >= 2 and <= 35 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
        if (!TryReadFString(data, ref pos, out culture) || !Tag(culture) ||
            !TryReadFString(data, ref pos, out key) || !ArchiveEntryPolicy.SafeName(key) ||
            !key.EndsWith(".locres", StringComparison.OrdinalIgnoreCase)) return false;
        if (data[16] == 1)
        {
            if (!TryReadInt32(data, ref pos, out int count) || count is < 0 or > 256) return false;
            for (int i = 0; i < count; i++)
                if (!TryReadFString(data, ref pos, out var other) || !Tag(other)) return false;
        }
        return pos == data.Length;
    }

    static bool TryReadInt32(ReadOnlySpan<byte> data, ref int pos, out int value)
    {
        if (pos < 0 || pos > data.Length - 4)
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
        pos += 4;
        return true;
    }

    static readonly Encoding Narrow = new UTF8Encoding(false, true);
    static readonly Encoding Wide = new UnicodeEncoding(false, false, true);

    static bool TryReadFString(ReadOnlySpan<byte> data, ref int pos, out string text)
    {
        text = "";
        if (!TryReadInt32(data, ref pos, out int len) || len is < -MaxSingleStringChars or > MaxSingleStringChars * 4)
            return false;
        if (len == 0) return true;
        int bytes = len < 0 ? -len * 2 : len;
        if (bytes > data.Length - pos) return false;
        var raw = data.Slice(pos, bytes);
        if (raw[^1] != 0 || (len < 0 && raw[^2] != 0)) return false;
        text = len < 0 ? Wide.GetString(raw[..^2]) : Narrow.GetString(raw[..^1]);
        pos += bytes;
        return text.Length <= MaxSingleStringChars && !text.Contains('\0');
    }
}
