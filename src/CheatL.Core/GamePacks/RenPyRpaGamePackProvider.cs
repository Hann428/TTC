// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Bounded, strictly read-only, zero-execution provider for Ren'Py .rpa (RPA-2.0 and RPA-3.0) archives.
/// Decompresses the zlib index through a hard byte cap (8 MiB) and parses the pickled index via a
/// strict data-only opcode allowlist (NEVER invokes arbitrary Python/pickle object constructors).
/// </summary>
public sealed class RenPyRpaGamePackProvider : IGamePackProvider
{
    const int MaxHeaderLineBytes = 128;
    const int MaxCompressedIndexBytes = 4 * 1024 * 1024;
    const int MaxDecompressedIndexBytes = 8 * 1024 * 1024;
    const int MaxEntriesPerArchive = 100_000;
    const int MaxPickleOps = 1_500_000;
    const int MaxPickleStackDepth = 64;

    public sealed record RpaArchiveEntry(string Path, long Offset, long Length, byte[] Prefix);

    public string ProviderId => "builtin.renpy.rpa";
    public string DisplayName => "Ren'Py RPA 资源包（安全白名单只读）";
    public GamePackKind Kind => GamePackKind.Custom;
    public int Priority => 91;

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
        foreach (string dir in new[] { Path.Combine(root, "game"), root })
        {
            if (!Directory.Exists(dir) || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                continue;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.rpa").Order(StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                    if (TryReadHeader(file, out _, out _, out _))
                        found.Add(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return found.Distinct(StringComparer.OrdinalIgnoreCase).Take(budget.MaxPacks).ToArray();
    }

    public void CollectEntries(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(onEntry);
        var entries = ListRpaEntries(sourcePath, Math.Min(MaxEntriesPerArchive, budget.MaxEntriesPerPack * 8));
        int yielded = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (yielded >= budget.MaxEntriesPerPack) break;
            long totalLen = entry.Prefix.Length + entry.Length;
            if (totalLen <= 0 || totalLen > budget.MaxEntryBytes) continue;
            var fmt = GamePackFormatClassifier.ClassifyExtension(entry.Path);
            if (fmt == GamePackEntryFormat.Unknown) continue;
            int prio = GamePackFormatClassifier.ScoreEntryPath(entry.Path, fmt, totalLen);
            if (prio < 0) continue;

            var meta = new GamePackEntry(sourcePath, entry.Path, totalLen, fmt, prio);
            yielded++;
            var captured = entry;
            bool cont = onEntry(meta, () => new MemoryStream(ReadRpaEntryBytes(sourcePath, captured, budget.MaxEntryBytes), writable: false));
            if (!cont) return;
        }
    }

    public static IReadOnlyList<RpaArchiveEntry> ListRpaEntries(string archivePath, int maxEntries = MaxEntriesPerArchive)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath)) return [];
        try
        {
            if (!TryReadHeader(archivePath, out int version, out long indexOffset, out ulong xorKey))
                return [];
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (indexOffset <= 0 || indexOffset >= fs.Length) return [];
            long compLen = fs.Length - indexOffset;
            if (compLen <= 2 || compLen > MaxCompressedIndexBytes) return [];

            fs.Position = indexOffset;
            byte[] comp = new byte[compLen];
            if (ReadAll(fs, comp) != comp.Length) return [];

            byte[] pickled = DecompressZlibBounded(comp, MaxDecompressedIndexBytes);
            object? rootObj = ParseSafePickle(pickled);
            if (rootObj is not Dictionary<string, object?> dict)
                return [];

            const int MaxSinglePrefixBytes = 4096;
            const long MaxCumulativePrefixBytes = 8L * 1024 * 1024;
            var prefixStringCache = new Dictionary<string, byte[]>(ReferenceEqualityComparer.Instance);
            long allocatedPrefixBytes = 0;

            var entries = new List<RpaArchiveEntry>(Math.Min(dict.Count, maxEntries));
            foreach (var (rawPath, val) in dict)
            {
                if (entries.Count >= maxEntries) break;
                string cleanPath = NormalizeSafePath(rawPath);
                if (cleanPath.Length == 0) continue;
                if (val is not List<object?> segments || segments.Count == 0) continue;
                if (segments[0] is not object?[] tuple || tuple.Length < 2) continue;
                if (!TryAsLong(tuple[0], out long rawOff) || !TryAsLong(tuple[1], out long rawLen)) continue;

                long offset = version == 3 ? (long)((ulong)rawOff ^ xorKey) : rawOff;
                long length = version == 3 ? (long)((ulong)rawLen ^ xorKey) : rawLen;
                if (!TryExtractPrefixBytesBounded(tuple.Length >= 3 ? tuple[2] : null,
                        prefixStringCache, MaxSinglePrefixBytes, MaxCumulativePrefixBytes,
                        ref allocatedPrefixBytes, out byte[] prefix))
                    continue;
                if (offset < 0 || length < 0 || offset > fs.Length || length > fs.Length - offset) continue;
                entries.Add(new RpaArchiveEntry(cleanPath, offset, length, prefix));
            }
            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return [];
        }
    }

    public static byte[] ReadRpaEntryBytes(string archivePath, RpaArchiveEntry entry, int maxBytes)
    {
        if (maxBytes <= 0) return [];
        int prefixCopy = Math.Min(entry.Prefix.Length, maxBytes);
        int bodyCopy = (int)Math.Min(entry.Length, Math.Max(0, maxBytes - prefixCopy));
        byte[] result = new byte[prefixCopy + bodyCopy];
        if (prefixCopy > 0)
            Buffer.BlockCopy(entry.Prefix, 0, result, 0, prefixCopy);
        if (bodyCopy > 0)
        {
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (entry.Offset >= 0 && entry.Offset <= fs.Length && bodyCopy <= fs.Length - entry.Offset)
            {
                fs.Position = entry.Offset;
                int got = ReadAll(fs, result.AsSpan(prefixCopy, bodyCopy));
                if (got < bodyCopy) Array.Resize(ref result, prefixCopy + got);
            }
            else
            {
                Array.Resize(ref result, prefixCopy);
            }
        }
        return result;
    }

    static bool TryReadHeader(string path, out int version, out long indexOffset, out ulong xorKey)
    {
        version = 0; indexOffset = 0; xorKey = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int readLen = (int)Math.Min(fs.Length, MaxHeaderLineBytes);
            if (readLen < 24) return false;
            byte[] buf = new byte[readLen];
            if (fs.Read(buf, 0, readLen) < 24) return false;
            int nl = Array.IndexOf(buf, (byte)'\n');
            if (nl < 16) return false;
            string line = Encoding.ASCII.GetString(buf, 0, nl).TrimEnd('\r');
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3 && parts[0] == "RPA-3.0")
            {
                if (!long.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out indexOffset)) return false;
                if (!ulong.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out xorKey)) return false;
                version = 3;
                return indexOffset > nl && indexOffset < fs.Length;
            }
            if (parts.Length == 2 && parts[0] == "RPA-2.0")
            {
                if (!long.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out indexOffset)) return false;
                version = 2;
                return indexOffset > nl && indexOffset < fs.Length;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    static byte[] DecompressZlibBounded(byte[] compressed, int maxBytes)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var z = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] chunk = new byte[16384];
        int total = 0;
        while (true)
        {
            int n = z.Read(chunk, 0, chunk.Length);
            if (n <= 0) break;
            total += n;
            if (total > maxBytes)
                throw new InvalidDataException("RPA 压缩索引超过安全解压上限（8 MiB）。");
            output.Write(chunk, 0, n);
        }
        return output.ToArray();
    }

    /// <summary>
    /// Strict data-only Python Pickle protocol 2..5 parser for RPA index dictionaries.
    /// Rejects GLOBAL / STACK_GLOBAL / REDUCE / BUILD / INST / OBJ / NEWOBJ / EXT opcodes fail-closed.
    /// </summary>
    internal static object? ParseSafePickle(byte[] data)
    {
        var stack = new List<object?>(64);
        var marks = new Stack<int>();
        var memo = new Dictionary<int, object?>();
        int pos = 0;
        int ops = 0;

        byte ReadByte()
        {
            if (pos >= data.Length) throw new InvalidDataException("Truncated pickle stream.");
            return data[pos++];
        }
        ReadOnlySpan<byte> ReadBytes(int count)
        {
            if (count < 0 || pos + count > data.Length) throw new InvalidDataException("Truncated pickle payload.");
            var slice = data.AsSpan(pos, count);
            pos += count;
            return slice;
        }
        int PopMark()
        {
            if (marks.Count == 0) throw new InvalidDataException("Unmatched pickle MARK.");
            return marks.Pop();
        }
        object? Pop()
        {
            if (stack.Count == 0) throw new InvalidDataException("Pickle stack underflow.");
            object? v = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            return v;
        }

        while (pos < data.Length)
        {
            if (++ops > MaxPickleOps) throw new InvalidDataException("Pickle opcode budget exceeded.");
            if (marks.Count > MaxPickleStackDepth) throw new InvalidDataException("Pickle nesting depth exceeded.");
            byte op = ReadByte();
            switch (op)
            {
                case 0x80: // PROTO
                    if (ReadByte() is < 2 or > 5) throw new InvalidDataException();
                    break;
                case 0x95: // FRAME (protocol 4+)
                    ulong size = BinaryPrimitives.ReadUInt64LittleEndian(ReadBytes(8));
                    if (size > (ulong)(data.Length - pos)) throw new InvalidDataException();
                    break;
                case (byte)'.': // STOP
                    if (stack.Count != 1 || marks.Count != 0 || pos != data.Length) throw new InvalidDataException();
                    return stack[0];
                case (byte)'(': // MARK
                    marks.Push(stack.Count);
                    break;
                case (byte)'}': // EMPTY_DICT
                    stack.Add(new Dictionary<string, object?>(StringComparer.Ordinal));
                    break;
                case (byte)']': // EMPTY_LIST
                    stack.Add(new List<object?>());
                    break;
                case (byte)')': // EMPTY_TUPLE
                    stack.Add(Array.Empty<object?>());
                    break;
                case (byte)'N': // NONE
                    stack.Add(null);
                    break;
                case 0x88: // NEWTRUE
                    stack.Add(true);
                    break;
                case 0x89: // NEWFALSE
                    stack.Add(false);
                    break;
                case (byte)'K': // BININT1
                    stack.Add((long)ReadByte());
                    break;
                case (byte)'M': // BININT2
                    stack.Add((long)BinaryPrimitives.ReadUInt16LittleEndian(ReadBytes(2)));
                    break;
                case (byte)'J': // BININT
                    stack.Add((long)BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(4)));
                    break;
                case 0x8A: // LONG1
                {
                    int n = ReadByte();
                    stack.Add(ReadSignedLittleEndianLong(ReadBytes(n)));
                    break;
                }
                case 0x8B: // LONG4
                {
                    int n = BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(4));
                    if (n < 0 || n > 16) throw new InvalidDataException("Oversized pickle LONG4.");
                    stack.Add(ReadSignedLittleEndianLong(ReadBytes(n)));
                    break;
                }
                case (byte)'U': // SHORT_BINSTRING
                {
                    int n = ReadByte();
                    stack.Add(GamePackIndexer.StrictUtf8.GetString(ReadBytes(n)));
                    break;
                }
                case (byte)'T': // BINSTRING
                {
                    int n = BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(4));
                    if (n < 0 || n > 65536) throw new InvalidDataException("Oversized pickle BINSTRING.");
                    stack.Add(GamePackIndexer.StrictUtf8.GetString(ReadBytes(n)));
                    break;
                }
                case 0x8C: // SHORT_BINUNICODE
                {
                    int n = ReadByte();
                    stack.Add(GamePackIndexer.StrictUtf8.GetString(ReadBytes(n)));
                    break;
                }
                case (byte)'X': // BINUNICODE
                {
                    int n = BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(4));
                    if (n < 0 || n > 65536) throw new InvalidDataException("Oversized pickle BINUNICODE.");
                    stack.Add(GamePackIndexer.StrictUtf8.GetString(ReadBytes(n)));
                    break;
                }
                case 0x8D: // BINUNICODE8
                {
                    long n = BinaryPrimitives.ReadInt64LittleEndian(ReadBytes(8));
                    if (n < 0 || n > 65536) throw new InvalidDataException("Oversized pickle BINUNICODE8.");
                    stack.Add(GamePackIndexer.StrictUtf8.GetString(ReadBytes((int)n)));
                    break;
                }
                case (byte)'C': // SHORT_BINBYTES
                {
                    int n = ReadByte();
                    stack.Add(ReadBytes(n).ToArray());
                    break;
                }
                case (byte)'B': // BINBYTES
                {
                    int n = BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(4));
                    if (n < 0 || n > 65536) throw new InvalidDataException("Oversized pickle BINBYTES.");
                    stack.Add(ReadBytes(n).ToArray());
                    break;
                }
                case 0x8E: // BINBYTES8
                {
                    long n = BinaryPrimitives.ReadInt64LittleEndian(ReadBytes(8));
                    if (n < 0 || n > 65536) throw new InvalidDataException("Oversized pickle BINBYTES8.");
                    stack.Add(ReadBytes((int)n).ToArray());
                    break;
                }
                case 0x85: // TUPLE1
                {
                    var a = Pop();
                    stack.Add(new[] { a });
                    break;
                }
                case 0x86: // TUPLE2
                {
                    var b = Pop(); var a = Pop();
                    stack.Add(new[] { a, b });
                    break;
                }
                case 0x87: // TUPLE3
                {
                    var c = Pop(); var b = Pop(); var a = Pop();
                    stack.Add(new[] { a, b, c });
                    break;
                }
                case (byte)'t': // TUPLE
                {
                    int mark = PopMark();
                    if (mark > stack.Count) throw new InvalidDataException("Pickle TUPLE mark exceeds stack size.");
                    int cnt = stack.Count - mark;
                    var arr = new object?[cnt];
                    for (int i = 0; i < cnt; i++) arr[i] = stack[mark + i];
                    stack.RemoveRange(mark, cnt);
                    stack.Add(arr);
                    break;
                }
                case (byte)'a': // APPEND
                {
                    var val = Pop();
                    if (stack.Count == 0 || stack[^1] is not List<object?> list)
                        throw new InvalidDataException("Pickle APPEND target is not a list.");
                    list.Add(val);
                    break;
                }
                case (byte)'e': // APPENDS
                {
                    int mark = PopMark();
                    if (mark == 0 || mark > stack.Count || stack[mark - 1] is not List<object?> list)
                        throw new InvalidDataException("Pickle APPENDS target is not a list.");
                    for (int i = mark; i < stack.Count; i++) list.Add(stack[i]);
                    stack.RemoveRange(mark, stack.Count - mark);
                    break;
                }
                case (byte)'s': // SETITEM
                {
                    var val = Pop();
                    var key = Pop();
                    if (stack.Count == 0 || stack[^1] is not Dictionary<string, object?> dict)
                        throw new InvalidDataException("Pickle SETITEM target is not a dict.");
                    if (key is not string ks || !dict.TryAdd(ks,val)) throw new InvalidDataException();
                    break;
                }
                case (byte)'u': // SETITEMS
                {
                    int mark = PopMark();
                    if (mark == 0 || mark > stack.Count || stack[mark - 1] is not Dictionary<string, object?> dict)
                        throw new InvalidDataException("Pickle SETITEMS target is not a dict.");
                    if ((stack.Count - mark) % 2 != 0) throw new InvalidDataException();
                    for (int i = mark; i < stack.Count; i += 2)
                        if (stack[i] is not string ks || !dict.TryAdd(ks, stack[i+1])) throw new InvalidDataException();
                    stack.RemoveRange(mark, stack.Count - mark);
                    break;
                }
                case (byte)'q': // BINPUT
                {
                    int idx = ReadByte();
                    if (stack.Count == 0) throw new InvalidDataException("Pickle BINPUT on empty stack.");
                    memo[idx] = stack[^1];
                    break;
                }
                case (byte)'r': // LONG_BINPUT
                {
                    int idx = BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(4));
                    if (stack.Count == 0) throw new InvalidDataException("Pickle LONG_BINPUT on empty stack.");
                    memo[idx] = stack[^1];
                    break;
                }
                case 0x94: // MEMOIZE
                {
                    if (stack.Count == 0) throw new InvalidDataException("Pickle MEMOIZE on empty stack.");
                    memo[memo.Count] = stack[^1];
                    break;
                }
                case (byte)'h': // BINGET
                {
                    int idx = ReadByte();
                    if (!memo.TryGetValue(idx, out var mv)) throw new InvalidDataException("Invalid pickle BINGET.");
                    stack.Add(mv);
                    break;
                }
                case (byte)'j': // LONG_BINGET
                {
                    int idx = BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(4));
                    if (!memo.TryGetValue(idx, out var mv)) throw new InvalidDataException("Invalid pickle LONG_BINGET.");
                    stack.Add(mv);
                    break;
                }
                default:
                    // Explicitly rejects GLOBAL('c'), STACK_GLOBAL(0x93), REDUCE('R'), BUILD('b'), INST('i'), OBJ('o'), NEWOBJ(0x81), etc.
                    throw new InvalidDataException($"Rejected disallowed or unsupported pickle opcode 0x{op:X2}.");
            }
        }
        throw new InvalidDataException("Pickle stream terminated without STOP opcode.");
    }

    static long ReadSignedLittleEndianLong(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return 0;
        // Python pickle encodes positive unsigned 64-bit values >= 2^63 (common with 64-bit RPA-3.0 XOR keys)
        // as 9-byte LONG1 with a trailing 0x00 sign byte.
        if (bytes.Length == 9 && bytes[8] == 0)
            bytes = bytes[..8];
        else if (bytes.Length > 8)
            throw new InvalidDataException("Pickle integer exceeds 64-bit range.");
        ulong acc = 0;
        for (int i = 0; i < bytes.Length; i++)
            acc |= (ulong)bytes[i] << (i * 8);
        bool negative = (bytes[^1] & 0x80) != 0;
        if (negative && bytes.Length < 8)
            acc |= ulong.MaxValue << (bytes.Length * 8);
        return unchecked((long)acc);
    }

    static bool TryAsLong(object? v, out long result)
    {
        if (v is long l) { result = l; return true; }
        result = 0;
        return false;
    }

    static bool TryExtractPrefixBytesBounded(
        object? v,
        Dictionary<string, byte[]> stringCache,
        int maxSingleBytes,
        long maxCumulativeBytes,
        ref long allocatedBytes,
        out byte[] prefix)
    {
        prefix = [];
        if (v is null) return true;
        if (v is byte[] b)
        {
            if (b.Length > maxSingleBytes) return false;
            prefix = b;
            return true;
        }
        if (v is string s)
        {
            if (s.Length == 0) return true;
            if (s.Length > maxSingleBytes) return false;
            if (stringCache.TryGetValue(s, out var cached))
            {
                prefix = cached;
                return true;
            }
            if (allocatedBytes + s.Length > maxCumulativeBytes) return false;
            byte[] encoded = Encoding.Latin1.GetBytes(s);
            allocatedBytes += encoded.Length;
            stringCache[s] = encoded;
            prefix = encoded;
            return true;
        }
        return true;
    }

    static string NormalizeSafePath(string raw)
    {
        string p = raw.Trim().Replace('\\', '/');
        if (p.Length == 0 || p.StartsWith('/') || p.Contains("..", StringComparison.Ordinal) || p.Contains(':'))
            return "";
        return p;
    }

    static int ReadAll(Stream s, Span<byte> dst)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int n = s.Read(dst[total..]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
