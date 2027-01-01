// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe;

/// <summary>Read-only identifier candidates from a Godot 3 pack. Ambiguous hashes cannot resolve.</summary>
public sealed class Godot3HashIndex
{
    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".tres", ".tscn", ".gd", ".cfg", ".json" };

    readonly object gate = new();
    readonly Dictionary<uint, string> reverse = new();
    readonly HashSet<uint> conflicts = new();

    public Godot3HashIndex(IEnumerable<string> identifiers)
    {
        foreach (string name in identifiers)
            if (IsIdentifier(name))
                Add(Hash(name), name);
    }

    public int Count { get { lock (gate) return reverse.Count; } }
    public int ConflictCount { get { lock (gate) return conflicts.Count; } }

    public static uint Hash(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        uint hash = 5381;
        foreach (char c in text)
            hash = unchecked(((hash << 5) + hash) + c);
        return hash;
    }

    public bool TryResolve(uint hash, out string identifier)
    {
        lock (gate)
        {
            if (reverse.TryGetValue(hash, out var name))
            {
                identifier = name;
                return true;
            }
            identifier = string.Empty;
            return false;
        }
    }

    public void MergeReverseMap(IEnumerable<(uint Hash, string Name)> pairs)
    {
        lock (gate)
        {
            foreach (var (hash, name) in pairs)
                if (IsIdentifier(name) && Hash(name) == hash)
                    Add(hash, name);
        }
    }

    void Add(uint hash, string name)
    {
        if (conflicts.Contains(hash)) return;
        if (!reverse.TryGetValue(hash, out var existing))
            reverse.Add(hash, name);
        else if (existing != name)
        {
            reverse.Remove(hash);
            conflicts.Add(hash);
        }
    }

    /// <summary>Index only UTF-8 text entries. A failed read or exhausted budget discards all candidates.</summary>
    /// <remarks>The byte limit covers the located pack's directory and selected payloads.</remarks>
    public static Godot3HashIndex LoadFromExecutable(string executablePath, int maxBytes = 4 * 1024 * 1024, int maxFiles = 2048)
    {
        if (maxBytes <= 0 || maxFiles <= 0) return new([]);
        try
        {
            string executable = Path.GetFullPath(executablePath);
            using var image = File.OpenRead(executable);
            var located = GodotPackLocation.LocatePackage(executable, image);
            if (located is not { Version: { Format: 1, Major: 3 } } source) return new([]);
            using var sidecar = source.Embedded.HasValue ? null : File.OpenRead(source.Path);
            var pack = sidecar ?? image;
            return ReadPack(pack, source.Embedded ?? new(0, pack.Length), maxBytes, maxFiles);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or CryptographicException or System.Security.SecurityException)
        {
            return new([]);
        }
    }

    static Godot3HashIndex ReadPack(Stream pack, GodotPackLocation location, int maxBytes, int maxFiles)
    {
        // The v1 directory and payload offsets are absolute in the opened file, even in an EXE.
        // Unlike the standalone GodotPack reader, this also starts the directory at the embedded header.
        var sharedBudget = new PackReadBudget(maxBytes);
        int remaining = maxBytes;
        void Charge(int count)
        {
            if (count > remaining || pack.Position < location.Start || pack.Position > location.End - count)
                throw new InvalidDataException("Godot 3 pack read exceeds the budget or package boundary.");
            sharedBudget.Charge(count);
            remaining -= count;
        }
        void Read(Span<byte> target)
        {
            Charge(target.Length);
            pack.ReadExactly(target);
        }
        uint ReadUInt()
        {
            Span<byte> bytes = stackalloc byte[sizeof(uint)];
            Read(bytes);
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        }
        ulong ReadULong()
        {
            Span<byte> bytes = stackalloc byte[sizeof(ulong)];
            Read(bytes);
            return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        }

        pack.Position = location.Start;
        if (ReadUInt() != GodotPackLocation.Magic || ReadUInt() != 1 || ReadUInt() != 3)
            throw new InvalidDataException("The Godot 3 pack header does not match the locator.");
        Read(stackalloc byte[72]); // minor, patch, and 16 reserved words
        uint count = ReadUInt();
        if (count > 50_000) throw new InvalidDataException("Godot 3 pack directory is too large.");

        var paths = new HashSet<string>(StringComparer.Ordinal);
        var texts = new List<(long Offset, int Size, byte[] Digest)>();
        ulong firstPayload = (ulong)location.End;
        long textBytes = 0;
        Span<byte> pathBuffer = stackalloc byte[1024];
        Span<byte> digest = stackalloc byte[16];
        for (uint i = 0; i < count; i++)
        {
            uint length = ReadUInt();
            if (length is 0 or > 1024) throw new InvalidDataException("Invalid Godot 3 resource path length.");
            var pathBytes = pathBuffer[..(int)length];
            Read(pathBytes);
            string path = StrictUtf8.GetString(pathBytes).TrimEnd('\0');
            if (!path.StartsWith("res://", StringComparison.Ordinal) || path.Length <= "res://".Length
                || path.Any(char.IsControl) || !paths.Add(path))
                throw new InvalidDataException("Invalid or duplicate Godot 3 resource path.");
            ulong offset = ReadULong();
            ulong size = ReadULong();
            Read(digest);
            if (offset < (ulong)location.Start || offset > (ulong)location.End || size > (ulong)location.End - offset)
                throw new InvalidDataException("Godot 3 resource lies outside the pack.");
            firstPayload = Math.Min(firstPayload, offset);
            if (pack.Position - location.Start > 4 * 1024 * 1024 || (ulong)pack.Position > firstPayload)
                throw new InvalidDataException("Godot 3 resource directory exceeds its bound or overlaps a payload.");
            if (!TextExtensions.Contains(Path.GetExtension(path))) continue;
            if (texts.Count >= maxFiles || size > (ulong)remaining) throw new InvalidDataException("Godot 3 text exceeds its read budget.");
            textBytes += (long)size;
            if (textBytes > remaining) throw new InvalidDataException("Godot 3 text exceeds its combined read budget.");
            texts.Add(((long)offset, (int)size, digest.ToArray()));
        }
        if (textBytes > remaining) throw new InvalidDataException("Godot 3 text exceeds its combined read budget.");

        var index = new Godot3HashIndex([]);
        Span<byte> actualDigest = stackalloc byte[16];
        foreach (var (offset, size, expectedDigest) in texts)
        {
            pack.Position = offset;
            Charge(size);
            var bytes = new byte[size];
            pack.ReadExactly(bytes);
            if (expectedDigest.AsSpan().ContainsAnyExcept((byte)0))
            {
                MD5.HashData(bytes, actualDigest);
                if (!expectedDigest.AsSpan().SequenceEqual(actualDigest))
                    throw new InvalidDataException("Godot 3 text does not match its declared checksum.");
            }
            index.IndexText(StrictUtf8.GetString(bytes));
        }
        return index;
    }

    void IndexText(string text)
    {
        // A quoted "key" and an unquoted key have the same lexical token. Read the full
        // token before checking its alphabet so mixed-case words cannot yield a suffix match.
        for (int i = 0; i < text.Length;)
        {
            if (!IsWordCharacter(text[i]))
            {
                i++;
                continue;
            }
            int start = i++;
            while (i < text.Length && IsWordCharacter(text[i])) i++;
            var name = text.AsSpan(start, i - start);
            if (IsIdentifier(name))
            {
                string candidate = name.ToString();
                Add(Hash(candidate), candidate);
            }
        }
    }

    static bool IsWordCharacter(char c) => char.IsLetterOrDigit(c) || c == '_' || char.IsSurrogate(c);

    static bool IsIdentifier(ReadOnlySpan<char> name)
    {
        if (name.Length is < 3 or > 49 || !char.IsAsciiLetterLower(name[0])) return false;
        foreach (char c in name[1..])
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_') return false;
        return true;
    }
}
