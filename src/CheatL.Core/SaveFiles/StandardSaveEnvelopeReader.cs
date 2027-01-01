// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace CheatL.Core.SaveFiles;

public enum SaveCryptoScheme
{
    Auto,
    EasySave3,
    GodotGdec,
    GenericAes,
    EncryptedZip
}

public sealed record SaveDecryptionOptions(
    SaveCryptoScheme Scheme = SaveCryptoScheme.Auto,
    string Password = "",
    string? HexKey = null,
    string? HexIv = null,
    string CipherMode = "CBC",
    string KeyDerivation = "Auto",
    int Pbkdf2Iterations = 100)
{
    public bool HasSecret => !string.IsNullOrEmpty(Password) || !string.IsNullOrWhiteSpace(HexKey);
}

internal static class StandardSaveEnvelopeReader
{
    const int MaxChainDepth = 3;
    const int MaxRatio = 128;
    static readonly uint[] ZipCrcTable = BuildCrc32Table();

    internal static SaveLayout? TryParseStandardChain(string path, byte[] bytes, int depth = 0, bool usedCompression = false, bool usedBase64 = false)
    {
        if (depth >= MaxChainDepth || bytes.Length == 0 || bytes.Length > SaveFormatDetector.MaximumBytes)
            return null;

        string ext = Path.GetExtension(path).ToLowerInvariant();

        // 1. Explicit Brotli stream (.br/.brotli)
        if (!usedCompression && ext is ".br" or ".brotli"
            && TryDecompressBrotli(bytes, explicitExt: true, out byte[]? explicitBrotli) && explicitBrotli != null)
        {
            string innerName = Path.GetFileNameWithoutExtension(path);
            var parsed = ParseChainInner(innerName, explicitBrotli, depth + 1, usedCompression: true, usedBase64);
            if (parsed is { Slots.Count: > 0 })
                return WrapLayer(parsed, "Brotli", CompressBrotli, reparse: null, forceCompressedFormat: true);
        }

        // 2. ASCII Hex-encoded payload (RFC 4648 Base16)
        if (TryDecodeHex(bytes, out byte[]? hexDecoded, out bool upperHex, out string hexLead, out string hexTrail, out int hexLineWidth)
            && hexDecoded != null)
        {
            var parsed = ParseChainInner(path, hexDecoded, depth + 1, usedCompression, usedBase64);
            if (parsed is { Slots.Count: > 0 })
            {
                return WrapLayer(parsed, "Hex",
                    edited => EncodeHex(edited, upperHex, hexLead, hexTrail, hexLineWidth), reparse: null);
            }
        }

        // 3. RFC 3986 Percent/URL-encoded payload
        if (TryDecodeUrlEncoded(bytes, out byte[]? urlDecoded, out bool usePlusForSpace) && urlDecoded != null)
        {
            var parsed = ParseChainInner(path, urlDecoded, depth + 1, usedCompression, usedBase64);
            if (parsed is { Slots.Count: > 0 })
            {
                return WrapLayer(parsed, "URL",
                    edited => EncodeUrlEncoded(edited, usePlusForSpace), reparse: null);
            }
        }

        // 4. Universal LZ-String (Base64 and UTF-16 variants) beyond .rpgsave/.rmmzsave
        if (ext is not (".rpgsave" or ".rmmzsave") && TryDecodeUniversalLzString(bytes, out byte[]? lzDecoded, out bool lzUtf16, out bool lzUtf16Bom)
            && lzDecoded != null)
        {
            var parsed = ParseChainInner(path, lzDecoded, depth + 1, usedCompression, usedBase64);
            if (parsed is { Slots.Count: > 0 })
            {
                return WrapLayer(parsed, lzUtf16 ? "LZ-String(UTF16)" : "LZ-String",
                    edited => EncodeUniversalLzString(edited, lzUtf16, lzUtf16Bom), reparse: null);
            }
        }

        // 5. Multi-layer Base64 chain (e.g. Base64 -> Hex -> JSON, Base64 -> Brotli -> JSON, Base64 -> RawDeflate -> JSON)
        // Nested Base64-inside-Base64 is intentionally refused by contract.
        int b64Off = bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? SaveFormatDetector.Utf8Bom.Length : 0;
        while (b64Off < bytes.Length && bytes[b64Off] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') b64Off++;
        if (!usedBase64 && b64Off < bytes.Length && JsonSaveReader.TryDecodeBase64Raw(bytes, b64Off, out byte[]? b64Decoded, out int b64End, out bool b64LineBreaks)
            && b64Decoded != null && b64Decoded.Length > 0)
        {
            var chainParsed = ParseChainInner(path, b64Decoded, depth + 1, usedCompression, usedBase64: true);
            if (chainParsed is { Slots.Count: > 0 })
            {
                return WrapLayer(chainParsed, "Base64",
                    edited => WrapBase64Bytes(bytes, b64Off, b64End, edited, b64LineBreaks), reparse: null);
            }
            if (!usedCompression && TryInflateRawDeflate(b64Decoded, out byte[]? rawDeflated) && rawDeflated != null)
            {
                var defParsed = ParseChainInner(path, rawDeflated, depth + 1, usedCompression: true, usedBase64: true);
                if (defParsed is { Slots.Count: > 0 })
                {
                    return WrapLayer(defParsed, "Base64 · Deflate",
                        edited => WrapBase64Bytes(bytes, b64Off, b64End, CompressedSaveReader.Deflate(edited), b64LineBreaks),
                        reparse: null, forceCompressedFormat: true);
                }
            }
        }

        // 6. Heuristic Brotli stream (non-.br extension, e.g. Base64 -> Brotli -> JSON)
        if (!usedCompression && ext is not (".br" or ".brotli")
            && TryDecompressBrotli(bytes, explicitExt: false, out byte[]? heuristicBrotli) && heuristicBrotli != null)
        {
            var parsed = ParseChainInner(Path.GetFileName(path), heuristicBrotli, depth + 1, usedCompression: true, usedBase64);
            if (parsed is { Slots.Count: > 0 })
                return WrapLayer(parsed, "Brotli", CompressBrotli, reparse: null, forceCompressedFormat: true);
        }

        return null;
    }

    /// <summary>
    /// Called by CompressedSaveReader after inflating a single outer compression layer (GZip/Zlib/Deflate/Zstd/LZ4/ZIP)
    /// to unwrap keyless text encodings inside compressed archives (e.g. GZip -> Base64 -> JSON) without permitting nested compression bombs.
    /// </summary>
    internal static SaveLayout? TryUnwrapEncodingOnly(byte[] payload, string innerName) =>
        TryParseStandardChain(innerName, payload, depth: 1, usedCompression: true, usedBase64: false);

    static SaveLayout? ParseChainInner(string path, byte[] inner, int nextDepth, bool usedCompression, bool usedBase64)
    {
        // Guard against nested compression bombs (e.g. GZip inside GZip)
        if (usedCompression && CompressedSaveReader.Identify(inner, Path.GetExtension(path).ToLowerInvariant()))
            return null;

        var direct = TryParseStructuredDirect(path, inner, allowCompression: !usedCompression);
        if (direct is { Fields.Count: > 0 })
            return direct;

        if (nextDepth < MaxChainDepth)
            return TryParseStandardChain(path, inner, nextDepth, usedCompression, usedBase64);
        return null;
    }

    static SaveLayout? TryParseStructuredDirect(string path, byte[] inner, bool allowCompression)
    {
        if (inner.Length == 0 || inner.Length > SaveFormatDetector.MaximumBytes) return null;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (allowCompression && CompressedSaveReader.Identify(inner, ext))
        {
            try
            {
                var compressed = CompressedSaveReader.Read(inner, path);
                if (compressed.Fields.Count > 0 && compressed.Slots.Count > 0)
                    return compressed;
            }
            catch (Exception) { }
        }

        try
        {
            var plain = CompressedSaveReader.ParsePlain(inner, Path.GetFileName(path), allowEncodedInner: false);
            if (plain is { Fields.Count: > 0 } && (plain.Slots.Count > 0 || plain.Format != SaveFormat.Unknown))
                return plain;
        }
        catch (Exception) { }

        return null;
    }

    static SaveLayout WrapLayer(SaveLayout inner, string label, Func<byte[], byte[]> outerWrap,
        Func<byte[], SaveLayout>? reparse, bool forceCompressedFormat = false)
    {
        string innerLabel = string.IsNullOrWhiteSpace(inner.ClassName) ? inner.Format.ToString() : inner.ClassName;
        return inner with
        {
            Format = forceCompressedFormat ? SaveFormat.Compressed : inner.Format,
            ClassName = $"{label} · {innerLabel}",
            Wrap = edited => outerWrap(inner.Wrap(edited)),
            Rewrite = inner.Rewrite is { } rw ? edits => outerWrap(rw(edits)) : null,
            Reparse = reparse
        };
    }

    // ==================== Keyless Encoding Helpers ====================

    static bool TryDecompressBrotli(byte[] bytes, bool explicitExt, out byte[]? output)
    {
        output = null;
        if (bytes.Length < 4) return false;
        if (!explicitExt && (bytes[0] is (byte)'{' or (byte)'[' or (byte)'<')) return false;
        int maxOut = (int)Math.Min(SaveFormatDetector.MaximumBytes, Math.Max(65536L, (long)bytes.Length * MaxRatio));
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var br = new BrotliStream(ms, CompressionMode.Decompress, leaveOpen: true);
            using var dst = new MemoryStream();
            byte[] buf = new byte[16384];
            while (true)
            {
                int rem = maxOut - (int)dst.Length;
                int n = br.Read(buf, 0, Math.Min(buf.Length, rem + 1));
                if (n == 0) break;
                if (n > rem) return false;
                dst.Write(buf, 0, n);
            }
            if (dst.Length == 0 || ms.Position != bytes.Length) return false;
            output = dst.ToArray();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static byte[] CompressBrotli(byte[] payload)
    {
        using var dst = new MemoryStream();
        using (var br = new BrotliStream(dst, CompressionLevel.Optimal, leaveOpen: true))
            br.Write(payload, 0, payload.Length);
        return dst.ToArray();
    }

    static bool TryInflateRawDeflate(byte[] bytes, out byte[]? output)
    {
        output = null;
        if (bytes.Length < 4) return false;
        try
        {
            int limit = (int)Math.Min(SaveFormatDetector.MaximumBytes, Math.Max(65536L, (long)bytes.Length * MaxRatio));
            int verified = SaveDeflateFrames.Verify(bytes, limit);
            if (verified <= 0) return false;
            output = CompressedSaveReader.Inflate(bytes);
            return output.Length == verified;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static bool TryDecodeHex(byte[] bytes, out byte[]? decoded, out bool upperCase, out string leading, out string trailing, out int lineWidth)
    {
        decoded = null;
        upperCase = false;
        leading = "";
        trailing = "";
        lineWidth = 0;
        int start = bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
        int leadEnd = start;
        while (leadEnd < bytes.Length && bytes[leadEnd] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') leadEnd++;
        int trailStart = bytes.Length;
        while (trailStart > leadEnd && bytes[trailStart - 1] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') trailStart--;

        int hexCount = 0;
        int upperCount = 0;
        int lowerCount = 0;
        int firstLineLen = 0;
        bool sawNewline = false;
        for (int i = leadEnd; i < trailStart; i++)
        {
            byte b = bytes[i];
            if (b is (byte)'\r' or (byte)'\n')
            {
                if (!sawNewline && hexCount > 0) { firstLineLen = hexCount; sawNewline = true; }
                continue;
            }
            if (b is (byte)' ' or (byte)'\t') continue;
            if (b is >= (byte)'0' and <= (byte)'9') { hexCount++; continue; }
            if (b is >= (byte)'A' and <= (byte)'F') { hexCount++; upperCount++; continue; }
            if (b is >= (byte)'a' and <= (byte)'f') { hexCount++; lowerCount++; continue; }
            return false;
        }
        if (hexCount < 16 || (hexCount & 1) != 0) return false;

        byte[] result = new byte[hexCount / 2];
        int hi = -1, outIdx = 0;
        for (int i = leadEnd; i < trailStart; i++)
        {
            int v = HexValue(bytes[i]);
            if (v < 0) continue;
            if (hi < 0) hi = v;
            else { result[outIdx++] = (byte)((hi << 4) | v); hi = -1; }
        }
        decoded = result;
        upperCase = upperCount > lowerCount;
        leading = Encoding.ASCII.GetString(bytes, start, leadEnd - start);
        trailing = Encoding.ASCII.GetString(bytes, trailStart, bytes.Length - trailStart);
        lineWidth = sawNewline && firstLineLen >= 16 ? firstLineLen : 0;
        return true;
    }

    static byte[] EncodeHex(byte[] payload, bool upperCase, string leading, string trailing, int lineWidth)
    {
        string hex = upperCase ? Convert.ToHexString(payload) : Convert.ToHexStringLower(payload);
        var sb = new StringBuilder(hex.Length + leading.Length + trailing.Length + 64);
        sb.Append(leading);
        if (lineWidth > 0)
        {
            for (int i = 0; i < hex.Length; i += lineWidth)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(hex, i, Math.Min(lineWidth, hex.Length - i));
            }
        }
        else sb.Append(hex);
        sb.Append(trailing);
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        _ => -1
    };

    static bool TryDecodeUrlEncoded(byte[] bytes, out byte[]? decoded, out bool usePlus)
    {
        decoded = null;
        usePlus = false;
        if (bytes.Length < 6 || bytes.AsSpan().Contains((byte)0)) return false;
        int pctCount = 0;
        int plusCount = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (b == (byte)'%')
            {
                if (i + 2 >= bytes.Length || HexValue(bytes[i + 1]) < 0 || HexValue(bytes[i + 2]) < 0)
                    return false;
                pctCount++;
                i += 2;
            }
            else if (b == (byte)'+') plusCount++;
            else if (b < 0x20 && b is not ((byte)'\r' or (byte)'\n' or (byte)'\t')) return false;
        }
        if (pctCount < 2) return false;
        try
        {
            string raw = SaveFormatDetector.Utf8.GetString(bytes).Trim();
            usePlus = plusCount > 0 && !raw.Contains("%20", StringComparison.Ordinal);
            string unescaped = Uri.UnescapeDataString(usePlus ? raw.Replace('+', ' ') : raw);
            if (unescaped.Length == 0) return false;
            decoded = SaveFormatDetector.Utf8.GetBytes(unescaped);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static byte[] EncodeUrlEncoded(byte[] payload, bool usePlus)
    {
        string text = SaveFormatDetector.Utf8.GetString(payload);
        string escaped = Uri.EscapeDataString(text);
        if (usePlus) escaped = escaped.Replace("%20", "+", StringComparison.Ordinal);
        return Encoding.ASCII.GetBytes(escaped);
    }

    static bool TryDecodeUniversalLzString(byte[] bytes, out byte[]? decoded, out bool isUtf16, out bool hasBom)
    {
        decoded = null;
        isUtf16 = false;
        hasBom = false;
        if (bytes.Length < 8) return false;

        // Variant A: UTF-16 LE BOM LZ-String
        if (bytes is [0xFF, 0xFE, ..])
        {
            try
            {
                var unicode = new UnicodeEncoding(false, false, true);
                string text = unicode.GetString(bytes, 2, bytes.Length - 2);
                byte[] plain = RpgMakerLzString.DecodeUtf16(text);
                if (plain.Length >= 2)
                {
                    decoded = plain;
                    isUtf16 = true;
                    hasBom = true;
                    return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        // Variant B: Standard LZ-String Base64 (ASCII printable Base64 alphabet)
        bool asciiBase64 = true;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (b is (byte)'\r' or (byte)'\n' or (byte)' ' or (byte)'\t') continue;
            if (!((b is >= (byte)'A' and <= (byte)'Z') || (b is >= (byte)'a' and <= (byte)'z')
                || (b is >= (byte)'0' and <= (byte)'9') || b is (byte)'+' or (byte)'/' or (byte)'=' or (byte)'-' or (byte)'$' or (byte)'_'))
            {
                asciiBase64 = false;
                break;
            }
        }
        if (asciiBase64)
        {
            try
            {
                byte[] plain = RpgMakerLzString.Decode(bytes);
                if (plain.Length >= 2 && (plain[0] is (byte)'{' or (byte)'[' or (byte)'<' || !plain.AsSpan().Contains((byte)0)))
                {
                    decoded = plain;
                    isUtf16 = false;
                    return true;
                }
            }
            catch (Exception) { }
        }

        // Variant C: UTF-8 encoded LZ-String UTF16 (typically ends with space 0x20)
        if (bytes[^1] == (byte)' ' && !bytes.AsSpan().Contains((byte)0))
        {
            try
            {
                string text = SaveFormatDetector.Utf8.GetString(bytes);
                byte[] plain = RpgMakerLzString.DecodeUtf16(text);
                if (plain.Length >= 2)
                {
                    decoded = plain;
                    isUtf16 = true;
                    hasBom = false;
                    return true;
                }
            }
            catch (Exception) { }
        }
        return false;
    }

    static byte[] EncodeUniversalLzString(byte[] edited, bool isUtf16, bool hasBom)
    {
        if (!isUtf16) return RpgMakerLzString.Encode(edited, utf16: false);
        byte[] utf16Bytes = RpgMakerLzString.Encode(edited, utf16: true);
        if (hasBom) return [0xFF, 0xFE, .. utf16Bytes];
        var unicode = new UnicodeEncoding(false, false, true);
        return SaveFormatDetector.Utf8.GetBytes(unicode.GetString(utf16Bytes));
    }

    static byte[] WrapBase64Bytes(byte[] original, int start, int end, byte[] edited, bool lineBreaks)
    {
        string b64 = Convert.ToBase64String(edited, lineBreaks ? Base64FormattingOptions.InsertLineBreaks : Base64FormattingOptions.None);
        byte[] mid = Encoding.ASCII.GetBytes(b64);
        byte[] result = new byte[start + mid.Length + (original.Length - end)];
        original.AsSpan(0, start).CopyTo(result);
        mid.CopyTo(result.AsSpan(start));
        original.AsSpan(end).CopyTo(result.AsSpan(start + mid.Length));
        return result;
    }

    // ==================== User-Supplied-Key Standard Encrypted Containers ====================

    internal static SaveLayout OpenEncrypted(string path, byte[] bytes, SaveDecryptionOptions options)
    {
        if (!options.HasSecret)
            return SaveLayout.ReadOnly(SaveFormat.Unknown, "请提供标准加密存档的密码或密钥。");

        return options.Scheme switch
        {
            SaveCryptoScheme.EasySave3 => TryOpenEasySave3(path, bytes, options)
                ?? SaveLayout.ReadOnly(SaveFormat.Unknown, "Easy Save 3 解密失败：密码错误、迭代次数不匹配或载荷损坏。"),
            SaveCryptoScheme.GodotGdec => TryOpenGodotGdec(path, bytes, options)
                ?? SaveLayout.ReadOnly(SaveFormat.Unknown, "Godot GDEC 解密失败：密码/密钥错误或明文 MD5 校验不匹配。"),
            SaveCryptoScheme.EncryptedZip => TryOpenEncryptedZip(path, bytes, options)
                ?? SaveLayout.ReadOnly(SaveFormat.Unknown, "加密 ZIP 解密失败：密码错误、CRC 校验失败或使用了非 ZipCrypto 算法。"),
            SaveCryptoScheme.GenericAes => TryOpenGenericAes(path, bytes, options)
                ?? SaveLayout.ReadOnly(SaveFormat.Unknown, "通用 AES 解密失败：密钥、IV 或加密模式不匹配，未能还原有效结构。"),
            _ => TryOpenAutoEncrypted(path, bytes, options)
                ?? SaveLayout.ReadOnly(SaveFormat.Unknown, "未能用当前密码/密钥匹配到标准加密格式（已依次校验 GDEC / 加密 ZIP / Easy Save 3 / 标准 AES）。")
        };
    }

    static SaveLayout? TryOpenAutoEncrypted(string path, byte[] bytes, SaveDecryptionOptions options)
    {
        if (bytes.AsSpan().StartsWith("GDEC"u8))
            return TryOpenGodotGdec(path, bytes, options)
                ?? SaveLayout.ReadOnly(SaveFormat.Unknown, "Godot GDEC 解密失败：密码/密钥错误或明文 MD5 校验不匹配。");
        if (bytes is [0x50, 0x4B, 0x03, 0x04, ..] && bytes.Length >= 30 && (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2)) & 1) != 0)
            return TryOpenEncryptedZip(path, bytes, options)
                ?? SaveLayout.ReadOnly(SaveFormat.Unknown, "加密 ZIP 解密失败：密码错误、CRC 校验失败或使用了非 ZipCrypto 算法。");

        if (TryOpenEasySave3(path, bytes, options) is { } es3)
            return es3;
        if (TryOpenGenericAes(path, bytes, options) is { } aes)
            return aes;
        return null;
    }

    static SaveLayout? TryOpenEasySave3(string path, byte[] bytes, SaveDecryptionOptions options)
    {
        if (string.IsNullOrEmpty(options.Password)) return null;
        byte[] raw = bytes;
        bool wasBase64 = false;
        int b64Start = 0, b64End = 0;
        bool b64Breaks = false;
        if (!IsEs3LengthValid(bytes.Length))
        {
            int off = bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
            while (off < bytes.Length && bytes[off] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') off++;
            if (off < bytes.Length && JsonSaveReader.TryDecodeBase64Raw(bytes, off, out byte[]? dec, out b64End, out b64Breaks)
                && dec != null && IsEs3LengthValid(dec.Length))
            {
                raw = dec;
                wasBase64 = true;
                b64Start = off;
            }
            else return null;
        }

        byte[] iv = raw.AsSpan(0, 16).ToArray();
        int iterations = options.Pbkdf2Iterations > 0 ? options.Pbkdf2Iterations : 100;
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(options.Password), iv, iterations, HashAlgorithmName.SHA1, 16);
        byte[]? plain = TryAesDecrypt(raw.AsSpan(16), key, iv, CipherMode.CBC, PaddingMode.PKCS7);
        if (plain == null || plain.Length == 0) return null;

        var parsed = ParseDecryptedInner(path, plain);
        if (parsed == null) return null;

        byte[] ReEncrypt(byte[] edited)
        {
            byte[] cipher = AesEncrypt(edited, key, iv, CipherMode.CBC, PaddingMode.PKCS7);
            byte[] combined = new byte[16 + cipher.Length];
            iv.CopyTo(combined, 0);
            cipher.CopyTo(combined, 16);
            return wasBase64 ? WrapBase64Bytes(bytes, b64Start, b64End, combined, b64Breaks) : combined;
        }

        string label = wasBase64 ? "Base64 · ES3-AES" : "ES3-AES";
        return WrapLayer(parsed, label, ReEncrypt,
            replacement => OpenEncrypted(path, replacement, options with { Scheme = SaveCryptoScheme.EasySave3 }));
    }

    static bool IsEs3LengthValid(int len) => len >= 32 && ((len - 16) % 16) == 0;

    static SaveLayout? TryOpenGodotGdec(string path, byte[] bytes, SaveDecryptionOptions options)
    {
        if (bytes.Length < 48 || !bytes.AsSpan().StartsWith("GDEC"u8)) return null;
        uint mode = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        if (mode != 1) return null;
        ReadOnlySpan<byte> expectedMd5 = bytes.AsSpan(8, 16);
        ulong declaredLen = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(24, 8));
        if (declaredLen == 0 || declaredLen > SaveFormatDetector.MaximumBytes) return null;

        int plainLen = (int)declaredLen;
        int paddedLen = ((plainLen + 15) / 16) * 16;
        byte[]? key = DeriveGodotKey(options);
        if (key == null) return null;

        byte[]? plain = null;
        bool usesCfbIv = false;
        byte[]? cfbIv = null;

        // Godot 3/4 standard FileAccessEncrypted: header(32) || AES-256-ECB(zero-padded plaintext)
        if (bytes.Length == 32 + paddedLen)
        {
            byte[]? dec = TryAesDecrypt(bytes.AsSpan(32, paddedLen), key, new byte[16], CipherMode.ECB, PaddingMode.None);
            if (dec != null)
            {
                byte[] candidate = dec.AsSpan(0, plainLen).ToArray();
                if (MD5.HashData(candidate).AsSpan().SequenceEqual(expectedMd5))
                    plain = candidate;
            }
        }
        // Optional CFB variant: header(32) || iv(16) || AES-256-CFB(padded plaintext)
        if (plain == null && bytes.Length == 48 + paddedLen)
        {
            byte[] iv = bytes.AsSpan(32, 16).ToArray();
            byte[]? dec = TryAesDecrypt(bytes.AsSpan(48, paddedLen), key, iv, CipherMode.CFB, PaddingMode.None);
            if (dec != null)
            {
                byte[] candidate = dec.AsSpan(0, plainLen).ToArray();
                if (MD5.HashData(candidate).AsSpan().SequenceEqual(expectedMd5))
                {
                    plain = candidate;
                    usesCfbIv = true;
                    cfbIv = iv;
                }
            }
        }
        if (plain == null) return null;

        var parsed = ParseDecryptedInner(path, plain);
        if (parsed == null) return null;

        byte[] ReEncrypt(byte[] edited)
        {
            byte[] newMd5 = MD5.HashData(edited);
            int newPaddedLen = ((edited.Length + 15) / 16) * 16;
            byte[] padded = new byte[newPaddedLen];
            edited.CopyTo(padded, 0);
            byte[] cipher = usesCfbIv
                ? AesEncrypt(padded, key, cfbIv!, CipherMode.CFB, PaddingMode.None)
                : AesEncrypt(padded, key, new byte[16], CipherMode.ECB, PaddingMode.None);
            int headerSize = usesCfbIv ? 48 : 32;
            byte[] outBytes = new byte[headerSize + cipher.Length];
            "GDEC"u8.CopyTo(outBytes.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(4, 4), 1);
            newMd5.CopyTo(outBytes.AsSpan(8, 16));
            BinaryPrimitives.WriteUInt64LittleEndian(outBytes.AsSpan(24, 8), (ulong)edited.Length);
            if (usesCfbIv) cfbIv!.CopyTo(outBytes.AsSpan(32, 16));
            cipher.CopyTo(outBytes.AsSpan(headerSize));
            return outBytes;
        }

        return WrapLayer(parsed, usesCfbIv ? "Godot-GDEC(CFB)" : "Godot-GDEC", ReEncrypt,
            replacement => OpenEncrypted(path, replacement, options with { Scheme = SaveCryptoScheme.GodotGdec }));
    }

    static byte[]? DeriveGodotKey(SaveDecryptionOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.HexKey))
        {
            byte[]? raw = TryParseHexString(options.HexKey);
            if (raw is { Length: 32 }) return raw;
        }
        if (!string.IsNullOrEmpty(options.Password))
        {
            byte[] md5 = MD5.HashData(Encoding.UTF8.GetBytes(options.Password));
            return Encoding.ASCII.GetBytes(Convert.ToHexStringLower(md5));
        }
        return null;
    }

    static SaveLayout? TryOpenGenericAes(string path, byte[] bytes, SaveDecryptionOptions options)
    {
        byte[] raw = bytes;
        bool wasBase64 = false;
        int b64Start = 0, b64End = 0;
        bool b64Breaks = false;
        int off = bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
        while (off < bytes.Length && bytes[off] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') off++;
        if (off < bytes.Length && JsonSaveReader.TryDecodeBase64Raw(bytes, off, out byte[]? b64, out b64End, out b64Breaks)
            && b64 != null && b64.Length >= 16)
        {
            raw = b64;
            wasBase64 = true;
            b64Start = off;
        }

        byte[]? explicitIv = TryParseHexString(options.HexIv);
        var keyCandidates = BuildGenericKeyCandidates(options, raw);
        string requestedMode = (options.CipherMode ?? "CBC").Trim().ToUpperInvariant();
        string[] modesToTry = options.Scheme == SaveCryptoScheme.Auto
            ? ["CBC", "ECB", "GCM"]
            : [requestedMode];

        foreach (string mode in modesToTry)
        {
            if (mode == "GCM")
            {
                if (raw.Length < 29) continue;
                byte[] nonce = explicitIv is { Length: 12 } ? explicitIv : raw.AsSpan(0, 12).ToArray();
                bool prefixNonce = explicitIv == null;
                int ctOff = prefixNonce ? 12 : 0;
                int ctLen = raw.Length - ctOff - 16;
                if (ctLen <= 0) continue;
                ReadOnlySpan<byte> ct = raw.AsSpan(ctOff, ctLen);
                ReadOnlySpan<byte> tag = raw.AsSpan(raw.Length - 16, 16);
                foreach (var (key, kLabel) in keyCandidates)
                {
                    if (key.Length is not (16 or 24 or 32)) continue;
                    try
                    {
                        byte[] plain = new byte[ctLen];
                        using var gcm = new AesGcm(key, 16);
                        gcm.Decrypt(nonce, ct, tag, plain);
                        var parsed = ParseDecryptedInner(path, plain);
                        if (parsed == null) continue;
                        byte[] ReEncryptGcm(byte[] edited)
                        {
                            byte[] newCt = new byte[edited.Length];
                            byte[] newTag = new byte[16];
                            using var enc = new AesGcm(key, 16);
                            enc.Encrypt(nonce, edited, newCt, newTag);
                            byte[] combined = prefixNonce
                                ? [.. nonce, .. newCt, .. newTag]
                                : [.. newCt, .. newTag];
                            return wasBase64 ? WrapBase64Bytes(bytes, b64Start, b64End, combined, b64Breaks) : combined;
                        }
                        string lbl = wasBase64 ? $"Base64 · AES-GCM({kLabel})" : $"AES-GCM({kLabel})";
                        return WrapLayer(parsed, lbl, ReEncryptGcm,
                            replacement => OpenEncrypted(path, replacement, options with { Scheme = SaveCryptoScheme.GenericAes, CipherMode = "GCM" }));
                    }
                    catch (CryptographicException) { }
                }
                continue;
            }

            CipherMode cm = mode == "ECB" ? CipherMode.ECB : CipherMode.CBC;
            bool[] prefixChoices = cm == CipherMode.ECB
                ? [false]
                : explicitIv is { Length: 16 } ? [false] : [true, false];

            foreach (bool usePrefixIv in prefixChoices)
            {
                int ctOffset = usePrefixIv ? 16 : 0;
                int ctLen = raw.Length - ctOffset;
                if (ctLen < 16 || (ctLen % 16) != 0) continue;
                byte[] iv = cm == CipherMode.ECB
                    ? new byte[16]
                    : usePrefixIv ? raw.AsSpan(0, 16).ToArray() : (explicitIv ?? new byte[16]);

                foreach (var (key, kLabel) in keyCandidates)
                {
                    if (key.Length is not (16 or 24 or 32)) continue;
                    byte[]? plain = TryAesDecrypt(raw.AsSpan(ctOffset, ctLen), key, iv, cm, PaddingMode.PKCS7);
                    if (plain == null || plain.Length == 0) continue;
                    var parsed = ParseDecryptedInner(path, plain);
                    if (parsed == null) continue;

                    byte[] ReEncryptBlock(byte[] edited)
                    {
                        byte[] cipher = AesEncrypt(edited, key, iv, cm, PaddingMode.PKCS7);
                        byte[] combined = usePrefixIv ? [.. iv, .. cipher] : cipher;
                        return wasBase64 ? WrapBase64Bytes(bytes, b64Start, b64End, combined, b64Breaks) : combined;
                    }
                    string lbl = wasBase64 ? $"Base64 · AES-{mode}({kLabel})" : $"AES-{mode}({kLabel})";
                    return WrapLayer(parsed, lbl, ReEncryptBlock,
                        replacement => OpenEncrypted(path, replacement, options with { Scheme = SaveCryptoScheme.GenericAes, CipherMode = mode }));
                }
            }
        }
        return null;
    }

    static List<(byte[] Key, string Label)> BuildGenericKeyCandidates(SaveDecryptionOptions options, byte[] raw)
    {
        var list = new List<(byte[], string)>();
        string kdf = (options.KeyDerivation ?? "Auto").Trim();
        byte[]? hexKey = TryParseHexString(options.HexKey);
        if (hexKey is { Length: 16 or 24 or 32 } && kdf is "Auto" or "RawHex")
            list.Add((hexKey, "Hex"));

        if (!string.IsNullOrEmpty(options.Password))
        {
            byte[] pwBytes = Encoding.UTF8.GetBytes(options.Password);
            if (kdf is "Auto" or "RawUtf8" && pwBytes.Length is 16 or 24 or 32)
                list.Add((pwBytes, "Raw"));
            if (kdf is "Auto" or "SHA256")
                list.Add((SHA256.HashData(pwBytes), "SHA256"));
            if (raw.Length >= 32 && kdf is "Auto" or "PBKDF2-SHA256")
            {
                int iter = options.Pbkdf2Iterations > 0 ? options.Pbkdf2Iterations : 10000;
                list.Add((Rfc2898DeriveBytes.Pbkdf2(pwBytes, raw.AsSpan(0, 16), iter, HashAlgorithmName.SHA256, 32), "PBKDF2-SHA256"));
            }
            if (raw.Length >= 32 && kdf is "PBKDF2-SHA1")
            {
                int iter = options.Pbkdf2Iterations > 0 ? options.Pbkdf2Iterations : 100;
                list.Add((Rfc2898DeriveBytes.Pbkdf2(pwBytes, raw.AsSpan(0, 16), iter, HashAlgorithmName.SHA1, 16), "PBKDF2-SHA1"));
            }
        }
        return list;
    }

    static byte[]? TryAesDecrypt(ReadOnlySpan<byte> cipher, byte[] key, byte[] iv, CipherMode mode, PaddingMode padding)
    {
        try
        {
            using var aes = Aes.Create();
            aes.Key = key;
            aes.IV = iv;
            aes.Mode = mode;
            aes.Padding = padding;
            if (mode == CipherMode.CFB) aes.FeedbackSize = 128;
            using var dec = aes.CreateDecryptor();
            return dec.TransformFinalBlock(cipher.ToArray(), 0, cipher.Length);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    static byte[] AesEncrypt(byte[] plain, byte[] key, byte[] iv, CipherMode mode, PaddingMode padding)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = mode;
        aes.Padding = padding;
        if (mode == CipherMode.CFB) aes.FeedbackSize = 128;
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(plain, 0, plain.Length);
    }

    static SaveLayout? ParseDecryptedInner(string path, byte[] plain)
    {
        if (plain.Length == 0 || plain.Length > SaveFormatDetector.MaximumBytes) return null;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (CompressedSaveReader.Identify(plain, ""))
        {
            try
            {
                var comp = CompressedSaveReader.Read(plain, path);
                if (comp.Fields.Count > 0 && comp.Slots.Count > 0) return comp;
            }
            catch (Exception) { }
        }
        var direct = TryParseStructuredDirect(path, plain, allowCompression: false);
        if (direct is { Fields.Count: > 0 } && (direct.Slots.Count > 0 || direct.Format != SaveFormat.Unknown))
            return direct;
        // Also allow ES3 JSON regardless of extension (.sav/.es3)
        if (ext != ".es3")
        {
            try
            {
                var es3 = SaveFormatDetector.TypedSave(plain, ".es3");
                if (es3 is { Fields.Count: > 0, Slots.Count: > 0 }) return es3;
            }
            catch (Exception) { }
        }
        var chained = TryParseStandardChain(path, plain, depth: 1, usedCompression: false);
        if (chained is { Fields.Count: > 0, Slots.Count: > 0 })
            return chained;
        return null;
    }

    // ==================== Standard PKWARE ZipCrypto Single-Member ZIP ====================

    static SaveLayout? TryOpenEncryptedZip(string path, byte[] bytes, SaveDecryptionOptions options)
    {
        if (string.IsNullOrEmpty(options.Password)) return null;
        if (bytes.Length < 42 || bytes is not [0x50, 0x4B, 0x03, 0x04, ..]) return null;

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2));
        if ((flags & 0x0001) == 0) return null; // not encrypted
        ushort method = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8, 2));
        if (method is not (0 or 8)) return null; // standard Store or Deflate ZipCrypto only
        ushort modTime = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(10, 2));
        ushort modDate = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(12, 2));
        uint crc32 = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(14, 4));
        int compSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(18, 4));
        int uncompSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(22, 4));
        ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(26, 2));
        ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(28, 2));

        // If data descriptor bit is set, recover sizes & CRC from central directory.
        int dataOffset = 30 + nameLen + extraLen;
        if (dataOffset > bytes.Length) return null;
        string entryName = Encoding.UTF8.GetString(bytes, 30, nameLen);
        if (entryName.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(entryName)) return null;

        if ((flags & 0x0008) != 0)
        {
            int cdOffset = FindCentralDirectoryOffset(bytes);
            if (cdOffset < 0 || cdOffset + 46 > bytes.Length) return null;
            crc32 = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(cdOffset + 16, 4));
            compSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(cdOffset + 20, 4));
            uncompSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(cdOffset + 24, 4));
        }

        if (compSize < 12 || dataOffset + compSize > bytes.Length || uncompSize is <= 0 or > SaveFormatDetector.MaximumBytes)
            return null;

        byte[] pwBytes = Encoding.UTF8.GetBytes(options.Password);
        var state = new ZipCryptoState(pwBytes);
        byte[] header12 = new byte[12];
        for (int i = 0; i < 12; i++)
            header12[i] = state.Decrypt(bytes[dataOffset + i]);

        byte expectedCheck = (flags & 0x0008) != 0 ? (byte)(modTime >> 8) : (byte)(crc32 >> 24);
        if (header12[11] != expectedCheck) return null;

        byte[] decryptedPayload = new byte[compSize - 12];
        for (int i = 0; i < decryptedPayload.Length; i++)
            decryptedPayload[i] = state.Decrypt(bytes[dataOffset + 12 + i]);

        byte[] plain;
        try
        {
            plain = method == 0 ? decryptedPayload : CompressedSaveReader.Inflate(decryptedPayload);
        }
        catch (Exception)
        {
            return null;
        }
        if (plain.Length != uncompSize || ComputeCrc32(plain) != crc32) return null;

        var parsed = ParseDecryptedInner(entryName, plain);
        if (parsed == null) return null;

        byte[] originalSalt11 = header12.AsSpan(0, 11).ToArray();
        byte[] ReEncryptZip(byte[] edited)
        {
            uint newCrc = ComputeCrc32(edited);
            byte[] body = method == 0 ? edited : CompressedSaveReader.Deflate(edited);
            var encState = new ZipCryptoState(pwBytes);
            byte[] encBytes = new byte[12 + body.Length];
            for (int i = 0; i < 11; i++) encBytes[i] = encState.Encrypt(originalSalt11[i]);
            encBytes[11] = encState.Encrypt((byte)(newCrc >> 24));
            for (int i = 0; i < body.Length; i++) encBytes[12 + i] = encState.Encrypt(body[i]);
            return BuildSingleEncryptedZip(entryName, method, modTime, modDate, newCrc, encBytes, edited.Length);
        }

        return WrapLayer(parsed, "ZipCrypto", ReEncryptZip,
            replacement => OpenEncrypted(path, replacement, options with { Scheme = SaveCryptoScheme.EncryptedZip }),
            forceCompressedFormat: true);
    }

    static int FindCentralDirectoryOffset(byte[] bytes)
    {
        for (int i = bytes.Length - 22; i >= Math.Max(0, bytes.Length - 65557); i--)
        {
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x05 && bytes[i + 3] == 0x06)
                return (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i + 16, 4));
        }
        return -1;
    }

    static byte[] BuildSingleEncryptedZip(string name, ushort method, ushort modTime, ushort modDate, uint crc32, byte[] encryptedData, int uncompressedSize)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        // Local File Header (flag = 0x0001 encrypted | 0x0800 UTF-8)
        ushort flags = 0x0801;
        bw.Write(0x04034B50u);
        bw.Write((ushort)20);
        bw.Write(flags);
        bw.Write(method);
        bw.Write(modTime);
        bw.Write(modDate);
        bw.Write(crc32);
        bw.Write((uint)encryptedData.Length);
        bw.Write((uint)uncompressedSize);
        bw.Write((ushort)nameBytes.Length);
        bw.Write((ushort)0);
        bw.Write(nameBytes);
        bw.Write(encryptedData);
        uint cdOffset = (uint)ms.Position;
        // Central Directory Header
        bw.Write(0x02014B50u);
        bw.Write((ushort)20);
        bw.Write((ushort)20);
        bw.Write(flags);
        bw.Write(method);
        bw.Write(modTime);
        bw.Write(modDate);
        bw.Write(crc32);
        bw.Write((uint)encryptedData.Length);
        bw.Write((uint)uncompressedSize);
        bw.Write((ushort)nameBytes.Length);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(nameBytes);
        uint cdSize = (uint)ms.Position - cdOffset;
        // End of Central Directory
        bw.Write(0x06054B50u);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)1);
        bw.Write(cdSize);
        bw.Write(cdOffset);
        bw.Write((ushort)0);
        bw.Flush();
        return ms.ToArray();
    }

    struct ZipCryptoState
    {
        uint k0, k1, k2;
        public ZipCryptoState(ReadOnlySpan<byte> password)
        {
            k0 = 0x12345678u;
            k1 = 0x23456789u;
            k2 = 0x34567890u;
            foreach (byte b in password) Update(b);
        }
        byte KeyStreamByte()
        {
            uint temp = (k2 | 2u) & 0xFFFFu;
            return (byte)((temp * (temp ^ 1u)) >> 8);
        }
        void Update(byte c)
        {
            k0 = Crc32Byte(k0, c);
            k1 = (k1 + (k0 & 0xFFu)) * 134775813u + 1u;
            k2 = Crc32Byte(k2, (byte)(k1 >> 24));
        }
        public byte Decrypt(byte c)
        {
            byte plain = (byte)(c ^ KeyStreamByte());
            Update(plain);
            return plain;
        }
        public byte Encrypt(byte plain)
        {
            byte cipher = (byte)(plain ^ KeyStreamByte());
            Update(plain);
            return cipher;
        }
        static uint Crc32Byte(uint crc, byte b) => (crc >> 8) ^ ZipCrcTable[(crc ^ b) & 0xFF];
    }

    static uint[] BuildCrc32Table()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data) crc = (crc >> 8) ^ ZipCrcTable[(crc ^ b) & 0xFF];
        return crc ^ 0xFFFFFFFFu;
    }

    static byte[]? TryParseHexString(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        string cleaned = hex.Trim().Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) cleaned = cleaned[2..];
        if (cleaned.Length == 0 || (cleaned.Length & 1) != 0) return null;
        try { return Convert.FromHexString(cleaned); }
        catch (FormatException) { return null; }
    }

    // ==================== Redacted Format Fingerprint for Tab 4 AI Handoff ====================

    internal static double ComputeShannonEntropy(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return 0;
        int sampleLen = Math.Min(data.Length, 16384);
        Span<int> counts = stackalloc int[256];
        for (int i = 0; i < sampleLen; i++) counts[data[i]]++;
        double entropy = 0;
        double inv = 1.0 / sampleLen;
        for (int b = 0; b < 256; b++)
        {
            if (counts[b] == 0) continue;
            double p = counts[b] * inv;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    internal static string BuildRedactedFingerprint(string filePath, byte[] bytes, string readOnlyReason)
    {
        string fileName = Path.GetFileName(filePath);
        string ext = Path.GetExtension(fileName);
        double rawEntropy = ComputeShannonEntropy(bytes);
        var sb = new StringBuilder();
        sb.AppendLine($"File: {fileName} (ext: {(string.IsNullOrEmpty(ext) ? "(none)" : ext)})");
        sb.AppendLine($"Size: {bytes.Length} bytes (mod16={bytes.Length % 16})");
        sb.AppendLine($"Raw Shannon Entropy: {rawEntropy:F4} bits/byte");
        sb.AppendLine($"Head Hex (up to 64B): {Convert.ToHexString(bytes.AsSpan(0, Math.Min(64, bytes.Length)))}");

        if (bytes.AsSpan().StartsWith("GDEC"u8))
            sb.AppendLine("Container Hint: Godot FileAccessEncrypted (GDEC header detected)");
        else if (bytes is [0x50, 0x4B, 0x03, 0x04, ..] && bytes.Length >= 8 && (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2)) & 1) != 0)
            sb.AppendLine("Container Hint: Password-protected ZIP archive (bit 0 encrypted flag set)");

        int off = bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
        while (off < bytes.Length && bytes[off] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') off++;
        if (off < bytes.Length && JsonSaveReader.TryDecodeBase64Raw(bytes, off, out byte[]? b64, out _, out _) && b64 != null && b64.Length > 0)
        {
            double b64Entropy = ComputeShannonEntropy(b64);
            sb.AppendLine($"Base64 Payload: decoded {b64.Length} bytes (mod16={b64.Length % 16}), entropy={b64Entropy:F4} bits/byte");
            sb.AppendLine($"Base64 Decoded Head Hex (up to 64B): {Convert.ToHexString(b64.AsSpan(0, Math.Min(64, b64.Length)))}");
        }
        if (!string.IsNullOrWhiteSpace(readOnlyReason))
            sb.AppendLine($"Parser Status: {readOnlyReason}");
        return sb.ToString().TrimEnd();
    }
}
