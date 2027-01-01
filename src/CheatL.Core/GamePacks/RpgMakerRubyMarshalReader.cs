// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Clean-room, strictly read-only Ruby Marshal 4.8 decoder for RPG Maker XP / VX / VX Ace
/// binary database files (Data/Items|Weapons|Armors|Skills|Actors.{rxdata,rvdata,rvdata2}).
/// Zero code execution, bounded memory &amp; recursion, extracts only (id -> display name) dictionaries.
/// </summary>
public static class RpgMakerRubyMarshalReader
{
    public const int MaxFileBytes = 8 * 1024 * 1024;
    const int MaxDepth = 24;
    const int MaxTableEntries = 131_072;
    const int MaxStringBytes = 1024 * 1024;
    const int MaxContainerItems = 65_536;

    sealed class RubyObject
    {
        public string ClassName { get; set; } = "";
        public int? Id { get; set; }
        public string? Name { get; set; }
    }

    public static IReadOnlyDictionary<int, string> TryExtractIdNamesFromFile(string path, int maxItems = 4096, CancellationToken ct = default)
    {
        var empty = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return empty;
        try
        {
            string norm = SavePaths.Normalize(path);
            SavePaths.CheckLinks(norm);
            var fi = new FileInfo(norm);
            if (!fi.Exists || fi.Length < 4 || fi.Length > MaxFileBytes) return empty;
            byte[] bytes = File.ReadAllBytes(norm);
            return TryExtractIdNames(bytes, maxItems, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return empty;
        }
    }

    public static IReadOnlyDictionary<int, string> TryExtractIdNames(ReadOnlySpan<byte> data, int maxItems = 4096, CancellationToken ct = default)
    {
        var map = new Dictionary<int, string>();
        if (data.Length < 4 || data.Length > MaxFileBytes) return map;
        if (data[0] != 4 || data[1] != 8) return map; // Ruby Marshal 4.8 magic

        var reader = new MarshalCursor(data.ToArray(), ct);
        object? root;
        try
        {
            root = reader.ReadValue(0);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return map;
        }

        if (root is not List<object?> list) return map;
        int added = 0;
        foreach (object? item in list)
        {
            if (added >= maxItems) break;
            if (item is RubyObject { Id: > 0 } obj && !string.IsNullOrWhiteSpace(obj.Name))
            {
                string clean = SanitizeName(obj.Name);
                if (clean.Length > 0 && clean.Length <= 96)
                {
                    map[obj.Id.Value] = clean;
                    added++;
                }
            }
        }
        return map;
    }

    static string SanitizeName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (!char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    sealed class MarshalCursor(byte[] buf, CancellationToken ct)
    {
        int pos = 2; // after 0x04 0x08 header
        readonly List<string> symbols = [];
        readonly List<object?> objects = [];
        int steps;

        byte ReadByte()
        {
            if (pos >= buf.Length) throw new InvalidDataException("Unexpected EOF in Ruby Marshal stream.");
            return buf[pos++];
        }

        int ReadFixnum()
        {
            sbyte c = unchecked((sbyte)ReadByte());
            if (c == 0) return 0;
            if (c > 4) return c - 5;
            if (c < -4) return c + 5;
            if (c > 0)
            {
                int val = 0;
                for (int i = 0; i < c; i++)
                    val |= ReadByte() << (8 * i);
                return val;
            }
            else
            {
                int count = -c;
                int val = -1;
                for (int i = 0; i < count; i++)
                {
                    val &= ~(0xFF << (8 * i));
                    val |= ReadByte() << (8 * i);
                }
                return val;
            }
        }

        byte[] ReadBytes(int len)
        {
            if (len < 0 || len > MaxStringBytes || len > buf.Length - pos)
                throw new InvalidDataException("Invalid Ruby Marshal byte length.");
            byte[] slice = new byte[len];
            Buffer.BlockCopy(buf, pos, slice, 0, len);
            pos += len;
            return slice;
        }

        void SkipBytes(int len)
        {
            if (len < 0 || len > MaxStringBytes || len > buf.Length - pos)
                throw new InvalidDataException("Invalid Ruby Marshal skip length.");
            pos += len;
        }

        string ReadSymbolOrLink()
        {
            byte tag = ReadByte();
            if (tag == (byte)':')
            {
                int len = ReadFixnum();
                string sym = Encoding.UTF8.GetString(ReadBytes(len));
                if (symbols.Count >= MaxTableEntries) throw new InvalidDataException("Marshal symbol limit exceeded.");
                symbols.Add(sym);
                return sym;
            }
            if (tag == (byte)';')
            {
                int idx = ReadFixnum();
                if (idx < 0 || idx >= symbols.Count) throw new InvalidDataException("Invalid Marshal symlink.");
                return symbols[idx];
            }
            throw new InvalidDataException($"Expected symbol in Marshal stream, got 0x{tag:X2}.");
        }

        int RegisterObject(object? obj)
        {
            if (objects.Count >= MaxTableEntries) throw new InvalidDataException("Marshal object limit exceeded.");
            int idx = objects.Count;
            objects.Add(obj);
            return idx;
        }

        public object? ReadValue(int depth)
        {
            if (depth > MaxDepth) throw new InvalidDataException("Marshal recursion depth exceeded.");
            if ((++steps & 1023) == 0) ct.ThrowIfCancellationRequested();

            byte tag = ReadByte();
            switch (tag)
            {
                case (byte)'0': return null;
                case (byte)'T': return true;
                case (byte)'F': return false;
                case (byte)'i': return ReadFixnum();
                case (byte)':':
                {
                    int len = ReadFixnum();
                    string sym = Encoding.UTF8.GetString(ReadBytes(len));
                    if (symbols.Count >= MaxTableEntries) throw new InvalidDataException("Marshal symbol limit exceeded.");
                    symbols.Add(sym);
                    return sym;
                }
                case (byte)';':
                {
                    int idx = ReadFixnum();
                    if (idx < 0 || idx >= symbols.Count) throw new InvalidDataException("Invalid Marshal symlink.");
                    return symbols[idx];
                }
                case (byte)'@':
                {
                    int idx = ReadFixnum();
                    if (idx < 0 || idx >= objects.Count) throw new InvalidDataException("Invalid Marshal object link.");
                    return objects[idx];
                }
                case (byte)'"':
                {
                    int len = ReadFixnum();
                    byte[] raw = ReadBytes(len);
                    RegisterObject(raw);
                    return raw;
                }
                case (byte)'I':
                {
                    // Instance-variable wrapper (commonly wraps raw string with :E => true or :encoding => "Shift_JIS")
                    int objIndexBefore = objects.Count;
                    object? inner = ReadValue(depth + 1);
                    int ivarCount = ReadFixnum();
                    if (ivarCount < 0 || ivarCount > MaxContainerItems) throw new InvalidDataException("Invalid ivar count.");
                    string? encodingName = null;
                    bool utf8Flag = false;
                    for (int i = 0; i < ivarCount; i++)
                    {
                        string k = ReadSymbolOrLink();
                        object? v = ReadValue(depth + 1);
                        if (k == "E" && v is bool b) utf8Flag = b;
                        else if (k == "encoding" && v is byte[] encRaw)
                            encodingName = Encoding.ASCII.GetString(encRaw);
                        else if (k == "encoding" && v is string encStr)
                            encodingName = encStr;
                    }
                    if (inner is byte[] strBytes)
                    {
                        string decoded = DecodeRubyString(strBytes, utf8Flag, encodingName);
                        if (objIndexBefore < objects.Count)
                            objects[objIndexBefore] = decoded;
                        return decoded;
                    }
                    return inner;
                }
                case (byte)'[':
                {
                    int len = ReadFixnum();
                    if (len < 0 || len > MaxContainerItems) throw new InvalidDataException("Invalid Marshal array length.");
                    var list = new List<object?>(Math.Min(len, 1024));
                    RegisterObject(list);
                    for (int i = 0; i < len; i++)
                        list.Add(ReadValue(depth + 1));
                    return list;
                }
                case (byte)'{':
                case (byte)'}':
                {
                    int len = ReadFixnum();
                    if (len < 0 || len > MaxContainerItems) throw new InvalidDataException("Invalid Marshal hash length.");
                    RegisterObject(null);
                    for (int i = 0; i < len; i++)
                    {
                        _ = ReadValue(depth + 1);
                        _ = ReadValue(depth + 1);
                    }
                    if (tag == (byte)'}') _ = ReadValue(depth + 1); // default value
                    return null;
                }
                case (byte)'o':
                {
                    var obj = new RubyObject();
                    RegisterObject(obj);
                    obj.ClassName = ReadSymbolOrLink();
                    int ivarCount = ReadFixnum();
                    if (ivarCount < 0 || ivarCount > MaxContainerItems) throw new InvalidDataException("Invalid Marshal object ivar count.");
                    for (int i = 0; i < ivarCount; i++)
                    {
                        string k = ReadSymbolOrLink();
                        object? v = ReadValue(depth + 1);
                        if (k == "@id" && v is int idVal)
                            obj.Id = idVal;
                        else if (k == "@name")
                        {
                            if (v is string s) obj.Name = s;
                            else if (v is byte[] rawName) obj.Name = DecodeRubyString(rawName, utf8Flag: true, encodingName: null);
                        }
                    }
                    return obj;
                }
                case (byte)'S':
                {
                    var obj = new RubyObject();
                    RegisterObject(obj);
                    obj.ClassName = ReadSymbolOrLink();
                    int memberCount = ReadFixnum();
                    if (memberCount < 0 || memberCount > MaxContainerItems) throw new InvalidDataException("Invalid Marshal struct member count.");
                    for (int i = 0; i < memberCount; i++)
                    {
                        string k = ReadSymbolOrLink();
                        object? v = ReadValue(depth + 1);
                        if (k == "id" && v is int idVal) obj.Id = idVal;
                        else if (k == "name" && v is string s) obj.Name = s;
                    }
                    return obj;
                }
                case (byte)'u':
                {
                    RegisterObject(null);
                    _ = ReadSymbolOrLink();
                    int len = ReadFixnum();
                    SkipBytes(len);
                    return null;
                }
                case (byte)'U':
                {
                    RegisterObject(null);
                    _ = ReadSymbolOrLink();
                    _ = ReadValue(depth + 1);
                    return null;
                }
                case (byte)'f':
                {
                    RegisterObject(null);
                    int len = ReadFixnum();
                    SkipBytes(len);
                    return null;
                }
                case (byte)'l':
                {
                    RegisterObject(null);
                    _ = ReadByte(); // '+' or '-'
                    int shortCount = ReadFixnum();
                    if (shortCount < 0 || shortCount > MaxStringBytes / 2) throw new InvalidDataException("Invalid Marshal bignum.");
                    SkipBytes(shortCount * 2);
                    return null;
                }
                case (byte)'/':
                {
                    RegisterObject(null);
                    int len = ReadFixnum();
                    SkipBytes(len);
                    _ = ReadByte(); // regexp options
                    return null;
                }
                case (byte)'c':
                case (byte)'m':
                case (byte)'M':
                {
                    RegisterObject(null);
                    int len = ReadFixnum();
                    SkipBytes(len);
                    return null;
                }
                case (byte)'e':
                case (byte)'C':
                {
                    _ = ReadSymbolOrLink();
                    return ReadValue(depth + 1);
                }
                default:
                    throw new InvalidDataException($"Unsupported Ruby Marshal tag 0x{tag:X2}.");
            }
        }

        static string DecodeRubyString(byte[] bytes, bool utf8Flag, string? encodingName)
        {
            if (bytes.Length == 0) return "";
            if (!string.IsNullOrWhiteSpace(encodingName))
            {
                try
                {
                    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                    return Encoding.GetEncoding(encodingName).GetString(bytes);
                }
                catch { }
            }
            if (utf8Flag)
                return Encoding.UTF8.GetString(bytes);
            // RPG Maker XP/VX often stores UTF-8 without :E tag; try strict UTF-8 first, fall back to Shift_JIS/GBK
            try
            {
                var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                return strictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                try
                {
                    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                    return Encoding.GetEncoding(932).GetString(bytes); // Shift_JIS fallback
                }
                catch
                {
                    return Encoding.UTF8.GetString(bytes);
                }
            }
        }
    }
}
