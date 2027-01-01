using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using ZstdSharp;

namespace CheatL.Core.SaveFiles;

internal static class CompressedSaveReader
{
    const int MaxRatio = 128;
    const int MaxGzipHeader = 65536;
    static readonly uint[] CrcTable = MakeCrcTable();

    internal static bool Identify(byte[] bytes, string extension) => KindOf(bytes, extension) != Envelope.None;

    enum Envelope { None, Gzip, Zlib, Deflate, Zip, Zstd, PrefixedZstd, Lz4Frame, Lz4Block, Lz4Pickler, FastLz }

    internal static bool IsZstdMagic(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 4 && bytes[0] == 0x28 && bytes[1] == 0xB5 && bytes[2] == 0x2F && bytes[3] == 0xFD;

    internal static bool IsLz4FrameMagic(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 7 && bytes[0] == 0x04 && bytes[1] == 0x22 && bytes[2] == 0x4D && bytes[3] == 0x18;

    internal static int FindShortZstdPrefixOffset(ReadOnlySpan<byte> bytes)
    {
        int maxPrefix = Math.Min(32, bytes.Length - 4);
        for (int off = 1; off <= maxPrefix; off++)
        {
            if (IsZstdMagic(bytes[off..]))
                return off;
        }
        return -1;
    }

    internal static bool IsHeuristicZlibOnly(ReadOnlySpan<byte> bytes, string extension)
    {
        if (bytes is [0x1F, 0x8B, ..]) return false;
        if (bytes is [0x50, 0x4B, 0x03, 0x04, ..] or [0x50, 0x4B, 0x05, 0x06, ..] or [0x50, 0x4B, 0x07, 0x08, ..])
            return false;
        if (IsZstdMagic(bytes) || IsLz4FrameMagic(bytes) || FindShortZstdPrefixOffset(bytes) > 0)
            return false;
        if (extension is ".gz" or ".gzip" or ".zlib" or ".zz" or ".deflate" or ".zip" or ".zst" or ".zstd" or ".lz4" or ".lz4b")
            return false;
        return KindOf(bytes, extension) == Envelope.Zlib;
    }

    static Envelope KindOf(ReadOnlySpan<byte> bytes, string extension)
    {
        if (FastLzEnvelope.Matches(bytes)) return Envelope.FastLz;
        if (bytes is [0x1F, 0x8B, ..]) return Envelope.Gzip;
        if (bytes is [0x50, 0x4B, 0x03, 0x04, ..] or [0x50, 0x4B, 0x05, 0x06, ..] or [0x50, 0x4B, 0x07, 0x08, ..])
            return Envelope.Zip;
        if (IsZstdMagic(bytes)) return Envelope.Zstd;
        if (IsLz4FrameMagic(bytes)) return Envelope.Lz4Frame;
        if (extension is ".lz4" or ".lz4b") return Envelope.Lz4Block;
        if (FindShortZstdPrefixOffset(bytes) > 0) return Envelope.PrefixedZstd;
        // Zlib has a validated RFC 1950 header. Raw RFC 1951 Deflate has no magic.
        if (bytes.Length >= 2 && (bytes[0] & 15) == 8 && (bytes[0] >> 4) <= 7
            && (bytes[0] * 256 + bytes[1]) % 31 == 0
            && (extension is ".zlib" or ".zz" || !HasTextAssignmentPrefix(bytes))) return Envelope.Zlib;
        return extension switch
        {
            ".gz" or ".gzip" => Envelope.Gzip,
            ".zlib" or ".zz" => Envelope.Zlib,
            ".deflate" => Envelope.Deflate,
            ".zip" => Envelope.Zip,
            ".zst" or ".zstd" => Envelope.Zstd,
            _ => Envelope.None,
        };
    }

    static bool HasTextAssignmentPrefix(ReadOnlySpan<byte> data)
    {
        // In particular, printable "x " and "x^" also satisfy zlib's two-byte check.
        // Preserve existing text saves such as "x = 7" when no zlib suffix disambiguates them.
        foreach (byte next in data[..Math.Min(256, data.Length)])
        {
            if (next == '=') return true;
            if (next is not (9 or >= 32 and <= 126)) break;
        }
        return false;
    }

    // A zipped pure data member may itself carry a zlib frame. Decode just this
    // extra layer, with the same checksum and output budget. Never recurse here.
    internal static SaveLayout? ZlibPickle(byte[] input, ref long total)
    {
        if (KindOf(input, "") != Envelope.Zlib) return null;
        byte[] raw = ReadZlib(input);
        total += raw.Length;
        if (total > SaveFormatDetector.MaximumBytes) throw Invalid("ZIP 内层解压超出预算。");
        if (!PickleSaveReader.Matches(raw, "")) return null;
        var layout = new PickleSaveReader(raw).Read();
        return layout with { Rewrite = edits => RewrapZlib(layout.Rewrite!(edits),input) };
    }

    static byte[] ReadZlib(byte[] bytes)
    {
        if (bytes.Length < 8 || (bytes[0] & 15) != 8 || bytes[0] >> 4 > 7 || (bytes[0] * 256 + bytes[1]) % 31 != 0)
            throw Invalid("Zlib 头无效或截断。");
        if ((bytes[1] & 32) != 0) throw Invalid("Zlib 预置字典不受支持。");
        var inner = Inflate(bytes.AsSpan(2, bytes.Length - 6), 1 << ((bytes[0] >> 4) + 8));
        if (BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(bytes.Length - 4)) != Adler32(inner))
            throw Invalid("Zlib Adler-32 校验失败。");
        return inner;
    }

    // Do not recurse into the general detector. Exactly three validated end formats may
    // use two compression layers. A headerless stream alone is never sufficient evidence.
    internal static SaveLayout? UnityLayers(byte[] bytes,string path)
    {
        if (bytes.Length<3) return null;
        string name=Path.GetFileName(path);
        string ext=Path.GetExtension(name).ToLowerInvariant();
        if (ext is not (".es3" or ".odin" or ".odin8" or ".msgpack" or ".mpack" or ".mpk"
            or ".sav" or ".save" or ".dat" or ".bin" or ".bytes" or "" or ".gz" or ".gzip" or ".deflate" or ".lz4"))
            return null;
        if (SavePaths.IsProtectedName(name)) return null;
        // Bound cumulative expansion relative to the original, in addition to the
        // per-frame CRC, exact-consumption, expansion and block-size checks.
        long budget=Math.Min(24L*1024*1024,Math.Max(65536L,bytes.Length*256L));
        return Unwrap(bytes,name,2,budget);

        static SaveLayout? Unwrap(byte[] src,string name,int remaining,long budget)
        {
            if (src.Length<2 || remaining==0 || budget<=0) return null;
            string suffix=Path.GetExtension(name).ToLowerInvariant();
            bool gzip=src is [31,139,..];
            if (suffix is ".gz" or ".gzip" && !gzip) return null;
            bool explicitDeflate=suffix==".deflate";
            bool explicitPickler=suffix==".lz4";
            if (suffix is ".gz" or ".gzip" or ".deflate" or ".lz4")
                name=Path.GetFileNameWithoutExtension(name);
            if (SavePaths.IsProtectedName(name)) return null;
            SaveLayout? Accept(byte[] inner,Envelope kind,Func<byte[],byte[]> wrap)
            {
                if (inner.Length<2 || inner.Length>budget) return null;
                string ext=Path.GetExtension(name).ToLowerInvariant();
                SaveLayout? leaf=null;
                if (ext is not (".gz" or ".gzip" or ".deflate" or ".lz4"))
                {
                    if (ext is not (".odin" or ".odin8" or ".msgpack" or ".mpk" or ".mpack")
                        && inner.AsSpan().IndexOf("\"__type\""u8)>=0)
                    {
                        try { leaf=Es3SaveReader.Read(inner); }
                        catch (Exception e) when (e is InvalidDataException or JsonException or ArgumentException) { }
                    }
                    if (ext!=".es3" && leaf is not {Payload.Length:>0})
                        leaf=BinaryTreeReader.Detect(inner,ext);
                }
                if (leaf is not {Format:SaveFormat.EasySave3 or SaveFormat.OdinBinary or SaveFormat.MessagePack,Payload.Length:>0})
                    leaf=Unwrap(inner,name,remaining-1,budget-inner.Length);
                return leaf==null ? null : Wrapped(leaf,kind,wrap);
            }
            try
            {
                if (gzip)
                {
                    int header=GzipHeaderSize(src);
                    var inner=Inflate(src.AsSpan(header,src.Length-header-8));
                    if (U32(src,src.Length-8)!=Crc32(inner) || U32(src,src.Length-4)!=inner.Length) return null;
                    return Accept(inner,Envelope.Gzip,data=>MakeGzip(src.AsSpan(0,header),data));
                }
                if (!explicitDeflate && Lz4SaveBlock.TryUnpackPickler(src,out var raw) && raw!=null &&
                    Accept(raw,Envelope.Lz4Pickler,data=>Lz4SaveBlock.EncodePickler(data)) is { } packed)
                    return packed;
                if (explicitPickler || (src[0]&6)==6) return null;
                return Accept(Inflate(src),Envelope.Deflate,Deflate);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException or OverflowException or JsonException)
            {
                return null;
            }
        }
    }

    // Raw DEFLATE has no magic. Require an exact frame (including final block)
    // and a recognised, editable text payload. Never offer speculative byte edits.
    internal static SaveLayout? TextDeflate(byte[] input, string name)
    {
        if (input.Length < 3 || (input[0] & 6) == 6 || Identify(input, "")) return null;
        byte[] inner;
        try { inner = Inflate(input); }
        catch (InvalidDataException) { return null; }
        var parsed = ParsePlain(inner, name, allowEncodedInner: false);
        return parsed is { Slots.Count: > 0, Format: SaveFormat.Json or SaveFormat.Xml or
            SaveFormat.EasySave3 or SaveFormat.Yaml or SaveFormat.UnityYaml or SaveFormat.Ini or SaveFormat.GodotText }
            ? Wrapped(parsed, Envelope.Deflate, Deflate) : null;
    }

    internal static SaveLayout Read(byte[] bytes, string path) => ReadLayer(bytes,path,0);

    static SaveLayout ReadLayer(byte[] bytes,string path,int expanded)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        string innerName = extension is ".gz" or ".gzip" or ".zlib" or ".zz" or ".deflate" or ".zip" or ".zst" or ".zstd" or ".lz4" or ".lz4b" or ".flz" or ".fastlz" or ".6pk"
            ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
        var kind = KindOf(bytes, extension);
        byte[] inner;
        Func<byte[], byte[]> wrap;
        switch (kind)
        {
            case Envelope.FastLz:
            {
                var container = new FastLzEnvelope(bytes,innerName);
                var plain = container.Bytes;
                // Do not guess unsupported binary payloads, nested wrappers or encrypted files.
                if (Identify(plain,Path.GetExtension(container.Name).ToLowerInvariant()) ||
                    SqliteSaveReader.HasMagic(plain) || plain.AsSpan().StartsWith("GDEC"u8))
                    throw Invalid("暂时无法安全打开里面的内容，请保留原档。");
                var layout = ParsePlain(plain,container.Name,allowEncodedInner:false);
                if (layout == null || layout.Format is SaveFormat.Unknown or SaveFormat.Compressed)
                    throw Invalid("未找到可识别的存档内容，请保留原档。");
                return Wrapped(layout,kind,container.Repack);
            }
            case Envelope.Gzip:
                int header = GzipHeaderSize(bytes);
                inner = Inflate(bytes.AsSpan(header, bytes.Length - header - 8));
                if (U32(bytes, bytes.Length - 8) != Crc32(inner) || U32(bytes, bytes.Length - 4) != inner.Length)
                    throw Invalid("GZip 校验和或原始长度不匹配。");
                wrap = edited => MakeGzip(bytes.AsSpan(0, header), edited);
                break;
            case Envelope.Zlib:
                inner = ReadZlib(bytes);
                wrap = edited => RewrapZlib(edited, bytes);
                break;
            case Envelope.Deflate:
                inner = Inflate(bytes);
                wrap = Deflate;
                break;
            case Envelope.Zip:
                if (MultiSaveZip.Multiple(bytes)) return new MultiSaveZip(bytes).Read();
                var archive = SingleSaveZip.Read(bytes);
                inner = archive.Unpack();
                innerName = archive.Name;
                wrap = archive.Pack;
                break;
            case Envelope.Zstd:
                inner = DecompressZstdChecked(bytes, 0, requireExactEnd: true);
                wrap = edited => RewrapZstd(edited, bytes[4]);
                break;
            case Envelope.PrefixedZstd:
                int zstdOff = FindShortZstdPrefixOffset(bytes);
                if (zstdOff <= 0) throw Invalid("未找到有效的 Zstd 帧起始魔数。");
                inner = DecompressZstdChecked(bytes, zstdOff, requireExactEnd: false);
                wrap = _ => throw Invalid("带自定义前缀头的 Zstd 存档当前仅支持只读解析，避免旧头/校验和失效导致损坏。");
                break;
            case Envelope.Lz4Block:
                if (!Lz4SaveBlock.TryUnpack(bytes, out var raw) || raw == null)
                    throw Invalid("LZ4 块长度或内容不完整。");
                return BlockLayout(raw,innerName);
            case Envelope.Lz4Frame:
                int lz4Budget = (int)Math.Min(16 * 1024 * 1024L, Math.Max(65536L, (long)bytes.Length * 256));
                if (!TryDecompressLz4Frame(bytes, lz4Budget, out byte[]? lz4Out, out int end) || lz4Out is null || end != bytes.Length)
                    throw Invalid("LZ4 帧解压失败、超限或损坏。");
                inner = lz4Out;
                wrap = edited => RewrapLz4(edited, bytes[4], bytes[5]);
                break;
            default:
                throw Invalid("未识别压缩封装。");
        }
        // A second declared layer must open as a complete, supported document.
        if ((long)expanded+inner.Length>16*1024*1024) throw Invalid("展开后的文件太大。");
        if (kind is Envelope.Gzip or Envelope.Zstd or Envelope.Deflate or Envelope.Zlib &&
            Path.GetExtension(innerName).ToLowerInvariant() is ".gz" or ".gzip" or ".zst" or ".zstd" or ".zlib" or ".deflate")
        {
            if (expanded!=0 || inner.Length==0) throw Invalid("存档嵌套过多。");
            var nested=ReadLayer(inner,innerName,inner.Length);
            if (nested.Slots.Count==0 || nested.ReadOnlyReason.Length!=0 || nested.Format!=SaveFormat.Compressed)
                throw Invalid("内部存档无法安全修改。");
            return Wrapped(nested,kind,wrap);
        }
        long total = inner.Length;
        var parsed = kind == Envelope.Zip && ZlibPickle(inner, ref total) is { } member ? member :
            kind is Envelope.Gzip or Envelope.Zlib or Envelope.Deflate
                && inner.AsSpan().StartsWith("PK\x03\x04"u8) && MultiSaveZip.Multiple(inner)
            ? new MultiSaveZip(inner).Read() : ParsePlain(inner, innerName);
        bool canSafeRewrap = kind is Envelope.Gzip or Envelope.Zlib or Envelope.Deflate or Envelope.Zip or Envelope.Zstd
            || (kind == Envelope.Lz4Frame && (bytes[4] & 4) != 0);
        if (parsed == null)
            return BinarySaveStreamInspector.VerifiedEnvelope(bytes, inner, kind.ToString(), canSafeRewrap ? wrap : null);
        if (kind == Envelope.PrefixedZstd)
        {
            const string roReason = "只读：该 Zstd 存档含自定义前缀头或尾部校验，直接回写可能导致头校验失效。";
            return parsed with
            {
                Format = SaveFormat.Compressed,
                ClassName = $"{kind} · {parsed.Format}",
                ReadOnlyReason = roReason,
                Fields = MakeReadOnlyNodes(parsed.Fields, roReason),
                Slots = new Dictionary<string, SaveSlot>(),
                Wrap = wrap,
            };
        }
        return Wrapped(parsed,kind,wrap);
    }

    internal static SaveLayout BlockLayout(byte[] raw, string innerName)
    {
        var parsed = ParsePlain(raw,innerName) ?? throw Invalid("LZ4 块缺少可验证的内层结构。");
        return Wrapped(parsed,Envelope.Lz4Block,edited => Lz4SaveBlock.Encode(edited,true));
    }

    internal static SaveLayout? TryPicklerLayout(byte[] bytes, string innerName)
    {
        if (!Lz4SaveBlock.TryUnpackPickler(bytes, out var raw) || raw == null)
            return null;
        try
        {
            var parsed = ParsePlain(raw, innerName);
            if (parsed == null || parsed.Payload.Length == 0)
                return null;
            return Wrapped(parsed, Envelope.Lz4Pickler, edited => Lz4SaveBlock.EncodePickler(edited));
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException or JsonException or System.Text.DecoderFallbackException)
        {
            return null;
        }
    }

    static SaveLayout Wrapped(SaveLayout parsed, Envelope kind, Func<byte[],byte[]> wrap) =>
        parsed with
        {
            Format = SaveFormat.Compressed,
            ClassName = $"{kind} · {(string.IsNullOrWhiteSpace(parsed.ClassName) ? parsed.Format.ToString() : parsed.ClassName)}",
            Wrap = edited => wrap(parsed.Wrap(edited)),
            Rewrite = parsed.Rewrite is { } innerRewrite ? edits => wrap(innerRewrite(edits)) : null,
            Reparse = null,
        };

    static IReadOnlyList<SaveFieldNode> MakeReadOnlyNodes(IReadOnlyList<SaveFieldNode> nodes, string reason) =>
        nodes.Select(n => n with
        {
            CanEdit = false,
            ReadOnlyReason = n.Children.Count == 0 ? reason : n.ReadOnlyReason,
            Children = n.Children.Count == 0 ? [] : MakeReadOnlyNodes(n.Children, reason)
        }).ToArray();

    internal static SaveLayout? ParsePlain(byte[] payload, string name, bool allowEncodedInner = true)
    {
        string extension = Path.GetExtension(name).ToLowerInvariant();
        if (name.Split('/', '\\').Any(SavePaths.IsProtectedName)) throw Invalid("不支持 Steam 元数据。");
        if (payload.AsSpan().StartsWith("RSCC"u8)) throw Invalid("此压缩资源只能查看。");
        if (SaveFormatDetector.TypedSave(payload,extension) is { } typed) return typed;
        if (payload.AsSpan().StartsWith("bplist00"u8)) return new BinaryPlistSaveReader(payload).Read();
        if (SaveFormatDetector.HasUtf16Bom(payload) && extension is not (".xml" or ".plist"))
            return SaveFormatDetector.ReadUtf16(payload, extension);
        if (extension is not (".pickle" or ".pkl") && LengthPrefixedJsonSaveReader.TryRead(payload) is { } embeddedJson)
            return embeddedJson;
        if (PickleSaveReader.Matches(payload, extension)) return new PickleSaveReader(payload).Read();
        if (extension == ".properties") return PropertiesSaveReader.Read(payload);
        if (PhpSerializeSaveReader.Matches(payload,extension)) return new PhpSerializeSaveReader(payload).Read();
        if (extension is ".yaml" or ".yml" && UnityYamlSaveReader.HasSequence(payload))
            return new UnityYamlSaveReader(payload, plain: true).Read();
        if (extension is ".toml" or ".yaml" or ".yml" or ".csv" or ".tsv") return ConfigTableSaveReader.Read(payload,name);
        if (SqliteSaveReader.HasMagic(payload)) return SqliteSaveReader.Read(payload);
        if (BinaryTreeReader.Detect(payload, extension) is { } tree) return tree;
        if (extension is ".odin" or ".odin8" or ".cbor" or ".bson" or ".res" or ".scn" or ".nrbf" or ".mpk" or ".mpack" or ".msgpack")
            throw Invalid("二进制存档的载荷不完整。");
        if (Identify(payload, extension))
            throw Invalid("禁止嵌套压缩封装。");
        if (payload.AsSpan().StartsWith("GVAS"u8))
        {
            try { return GvasSaveReader.Read(payload); }
            catch (InvalidDataException) { return null; }
        }
        if (SgdBinarySaveReader.Identify(payload))
        {
            try { return SgdBinarySaveReader.Read(payload); }
            catch (InvalidDataException) { return null; }
        }
        if (extension is ".rvdata" or ".rvdata2" or ".rxdata") throw Invalid("Ruby Marshal 文件不完整。");
        if (LuaTableSaveReader.Detect(payload,extension) is { } lua) return lua;
        if (BraceSaveReader.Detect(payload, Path.GetFileName(name)) is { } braces) return braces;
        if (XmlSaveReader.Identify(payload, extension) is { } format)
            return XmlSaveReader.Read(payload, format);
        if (extension == ".cfg") return TextSaveReader.Read(payload, TextSaveReader.ConfigFormat(payload));
        if (extension == ".ini" && !payload.AsSpan().TrimStart((byte)' ').StartsWith("{"u8))
            return TextSaveReader.Read(payload, SaveFormat.Ini);
        if (extension is ".tres" or ".tscn") return TextSaveReader.Resource(payload,extension);
        if (extension == ".godot") return TextSaveReader.Read(payload, SaveFormat.GodotText);
        var text = payload.AsSpan();
        if (text.StartsWith(SaveFormatDetector.Utf8Bom)) text = text[3..];
        int start = 0;
        while (start < text.Length && text[start] is 9 or 10 or 13 or 32) start++;
        if (extension == ".json" || start < text.Length && text[start] is (byte)'{' or (byte)'[')
        {
            try { return JsonSaveReader.Read(payload); }
            catch (Exception error) when (extension != ".json" && error is JsonException or InvalidDataException)
            {
                if (SaveFormatDetector.Relaxed(payload,extension) is { } relaxed) return relaxed;
                if (start < text.Length && text[start] == '{')
                    return JsonSaveReader.ReadLines(payload);
            }
        }
        if (start<text.Length && text[start]=='/' && SaveFormatDetector.Relaxed(payload,extension) is { } commented)
            return commented;
        if (text.Contains((byte)0)) return null;
        if (allowEncodedInner && StandardSaveEnvelopeReader.TryUnwrapEncodingOnly(payload, name) is { } encodedInner)
            return encodedInner;
        if (extension == ".save" && text.IndexOf((byte)'=') < 0) return TextSaveReader.Read(payload, SaveFormat.GodotText);
        if (text.IndexOf((byte)'=') >= 0) return TextSaveReader.Read(payload, SaveFormat.Ini);
        return null;
    }

    static byte[] DecompressZstdChecked(byte[] bytes, int offset, bool requireExactEnd = true)
    {
        int limit = (int)Math.Min(16 * 1024 * 1024L, Math.Max(65536L, (long)(bytes.Length - offset) * MaxRatio));
        if (!TryDecompressZstd(bytes.AsSpan(offset), limit, out byte[]? result, out int consumedBytes) || result is null)
            throw Invalid("Zstd 解压失败、数据损坏或超出安全展开预算。");
        if (requireExactEnd && consumedBytes != bytes.Length - offset)
            throw Invalid("Zstd 帧尾含未解析附加字节或校验尾，已拒绝改写以防损坏。");
        return result;
    }

    internal static bool TryDecompressZstd(ReadOnlySpan<byte> compressed, int maxOutputBytes, out byte[]? output, out int consumedBytes)
    {
        output = null;
        consumedBytes = 0;
        if (!IsZstdMagic(compressed) || maxOutputBytes <= 0) return false;
        try
        {
            if (!TryFindZstdFrameCompressedSize(compressed, out int frameSize) || frameSize < 4 || frameSize > compressed.Length)
                return false;

            ReadOnlySpan<byte> singleFrame = compressed[..frameSize];
            // The decoder allocates its history window before the first output chunk.
            // A small content size alone cannot bound that allocation.
            if (singleFrame.Length < 6 || (singleFrame[4] & 0x1f) is not (0 or 4)) return false;
            if ((singleFrame[4] & 0x20) == 0)
            {
                byte descriptor = singleFrame[5];
                long window = 1L << (10 + (descriptor >> 3));
                window += (window / 8) * (descriptor & 7);
                if (window > 16 * 1024 * 1024) return false;
            }
            ulong frameContentSize = Decompressor.GetDecompressedSize(singleFrame);
            if (frameContentSize != 0 && frameContentSize != ulong.MaxValue && frameContentSize != ulong.MaxValue - 1
                && frameContentSize > (ulong)maxOutputBytes)
                return false;

            using var src = new MemoryStream(singleFrame.ToArray(), writable: false);
            using var zstd = new DecompressionStream(src);
            int initialCapacity = frameContentSize is > 0 and <= 65_536 ? (int)frameContentSize : 4096;
            using var dst = new MemoryStream(initialCapacity);
            var chunk = new byte[16384];
            int total = 0;
            int read;
            while ((read = zstd.Read(chunk, 0, chunk.Length)) > 0)
            {
                total += read;
                if (total > maxOutputBytes) return false;
                dst.Write(chunk, 0, read);
            }
            if (total == 0) return false;
            output = dst.ToArray();
            consumedBytes = frameSize;
            return true;
        }
        catch (Exception ex) when (ex is ZstdException or InvalidDataException or EndOfStreamException or ArgumentException)
        {
            return false;
        }
    }

    static unsafe bool TryFindZstdFrameCompressedSize(ReadOnlySpan<byte> compressed, out int frameSize)
    {
        frameSize = 0;
        if (compressed.Length < 4) return false;
        fixed (byte* ptr = compressed)
        {
            nuint size = ZstdSharp.Unsafe.Methods.ZSTD_findFrameCompressedSize(ptr, (nuint)compressed.Length);
            if (ZstdSharp.Unsafe.Methods.ZSTD_isError(size) || size == 0 || size > (nuint)compressed.Length)
                return false;
            frameSize = (int)size;
            return true;
        }
    }

    // RFC 1950 advertises a maximum backward distance. Stored blocks also work for smaller windows.
    internal static byte[] RewrapZlib(byte[] payload, byte[] header)
    {
        using var output = new MemoryStream();
        output.Write(header, 0, 2);
        var level = (header[0] >> 4) < 7 ? CompressionLevel.NoCompression : (header[1] >> 6) switch
        {
            0 or 1 => CompressionLevel.Fastest,
            3 => CompressionLevel.SmallestSize,
            _ => CompressionLevel.Optimal
        };
        using (var z = new DeflateStream(output, level, leaveOpen: true)) z.Write(payload);
        Span<byte> checksum = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(checksum, Adler32(payload));
        output.Write(checksum);
        return output.ToArray();
    }

    static byte[] RewrapZstd(byte[] data, byte descriptor)
    {
        using var compressor = new Compressor(3);
        compressor.SetParameter(ZstdSharp.Unsafe.ZSTD_cParameter.ZSTD_c_checksumFlag, (descriptor >> 2) & 1);
        bool hasSize = (descriptor & 0xE0) != 0;
        compressor.SetParameter(ZstdSharp.Unsafe.ZSTD_cParameter.ZSTD_c_contentSizeFlag, hasSize ? 1 : 0);
        return compressor.Wrap(data).ToArray();
    }

    // Emit independent blocks even for a linked frame. Keep the original flags and size code.
    internal static byte[] RewrapLz4(byte[] data, byte flags, byte bd)
    {
        int max = 1 << (8 + 2 * (bd >> 4));
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(0x184D2204u);
        writer.Write(flags);
        writer.Write(bd);
        if ((flags & 8) != 0) writer.Write((ulong)data.Length);
        writer.Write((byte)((Xxh32(output.GetBuffer().AsSpan(4, (int)output.Length - 4)) >> 8) & 255));
        for (int i = 0; i < data.Length; i += max)
        {
            var block = data.AsSpan(i, Math.Min(data.Length - i, max));
            byte[] compressed = Lz4SaveBlock.Encode(block);
            bool literal = compressed.Length >= block.Length;
            ReadOnlySpan<byte> encoded = literal ? block : compressed;
            writer.Write((literal ? 0x80000000u : 0u) | (uint)encoded.Length);
            writer.Write(encoded);
            if ((flags & 16) != 0) writer.Write(Xxh32(encoded));
        }
        writer.Write(0u);
        if ((flags & 4) != 0) writer.Write(Xxh32(data));
        return output.ToArray();
    }

    // Seed-zero XXH32 used by LZ4 frame headers, encoded blocks and decoded content.
    internal static uint Xxh32(ReadOnlySpan<byte> data)
    {
        const uint p1 = 2654435761, p2 = 2246822519, p3 = 3266489917, p4 = 668265263, p5 = 374761393;
        static uint Round(uint x, uint word) => unchecked(BitOperations.RotateLeft(x + word * p2, 13) * p1);
        unchecked
        {
            uint h = p5;
            int i = 0;
            if (data.Length >= 16)
            {
                uint a = p1 + p2, b = p2, c = 0, d = 0u - p1;
                for (; i <= data.Length - 16; i += 16)
                {
                    a = Round(a, U32(data, i));
                    b = Round(b, U32(data, i + 4));
                    c = Round(c, U32(data, i + 8));
                    d = Round(d, U32(data, i + 12));
                }
                h = BitOperations.RotateLeft(a, 1) + BitOperations.RotateLeft(b, 7)
                    + BitOperations.RotateLeft(c, 12) + BitOperations.RotateLeft(d, 18);
            }
            h += (uint)data.Length;
            for (; i <= data.Length - 4; i += 4) h = BitOperations.RotateLeft(h + U32(data, i) * p3, 17) * p4;
            for (; i < data.Length; i++) h = BitOperations.RotateLeft(h + data[i] * p5, 11) * p1;
            h = (h ^ (h >> 15)) * p2;
            h = (h ^ (h >> 13)) * p3;
            return h ^ (h >> 16);
        }
    }

    internal static byte[] CompressZstd(byte[] payload)
    {
        using var compressor = new Compressor(3);
        return compressor.Wrap(payload).ToArray();
    }

    /// <summary>
    /// Bounded, pure-managed LZ4 standard frame decoder (magic 04 22 4D 18, RFC/LZ4 Frame Format 1.6.4).
    /// Supports linked and independent blocks. External dictionaries are not supported.
    /// </summary>
    internal static bool TryDecompressLz4Frame(ReadOnlySpan<byte> data, int maxOutputBytes, out byte[]? output, out int consumedBytes)
    {
        output = null;
        consumedBytes = 0;
        if (!IsLz4FrameMagic(data) || maxOutputBytes <= 0) return false;
        byte flg = data[4];
        if ((flg >> 6) != 1) return false; // version must be 01
        bool blockIndep = (flg & 0x20) != 0;
        bool blockChecksum = (flg & 0x10) != 0;
        bool hasContentSize = (flg & 0x08) != 0;
        bool hasContentChecksum = (flg & 0x04) != 0;
        bool hasDictId = (flg & 0x01) != 0;
        if (hasDictId || (flg & 2) != 0 || (data[5] & 0x8f) != 0 || data[5] < 0x40) return false;
        int blockLimit = 1 << (8 + 2 * (data[5] >> 4));

        int pos = 6; // magic(4) + FLG(1) + BD(1)
        ulong declaredContentSize = 0;
        if (hasContentSize)
        {
            if (pos + 8 > data.Length) return false;
            declaredContentSize = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, 8));
            if (declaredContentSize > (ulong)maxOutputBytes) return false;
            pos += 8;
        }
        if (pos + 1 > data.Length) return false;
        if (data[pos] != ((Xxh32(data[4..pos]) >> 8) & 255)) return false;
        pos++;

        using var dst = new MemoryStream();
        while (pos + 4 <= data.Length)
        {
            uint blockHeader = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            pos += 4;
            if (blockHeader == 0) // EndMark
            {
                if (hasContentChecksum)
                {
                    if (pos + 4 > data.Length || U32(data, pos) != Xxh32(dst.GetBuffer().AsSpan(0, (int)dst.Length))) return false;
                    pos += 4;
                }
                if (dst.Length == 0 || (hasContentSize && (ulong)dst.Length != declaredContentSize)) return false;
                output = dst.ToArray();
                consumedBytes = pos;
                return true;
            }
            bool uncompressed = (blockHeader & 0x8000_0000U) != 0;
            int blockSize = (int)(blockHeader & 0x7FFF_FFFFU);
            if (blockSize <= 0 || blockSize > blockLimit || blockSize > data.Length - pos) return false;
            var block = data.Slice(pos, blockSize);
            pos += blockSize;
            if (blockChecksum)
            {
                if (pos + 4 > data.Length || U32(data, pos) != Xxh32(block)) return false;
                pos += 4;
            }
            if (uncompressed)
            {
                if (dst.Length + blockSize > maxOutputBytes) return false;
                dst.Write(block);
            }
            else
            {
                if (!Lz4SaveBlock.Decode(block, dst, Math.Min(maxOutputBytes, (int)dst.Length + blockLimit), !blockIndep)) return false;
            }
        }
        return false;
    }

    internal static byte[] Inflate(ReadOnlySpan<byte> compressed, int window = 32768)
    {
        int limit = (int)Math.Min(SaveFormatDetector.MaximumBytes, (long)compressed.Length * MaxRatio);
        int length = SaveDeflateFrames.Verify(compressed, limit, window);
        using var source = new MemoryStream(compressed.ToArray(), writable: false);
        using var inflater = new DeflateStream(source, CompressionMode.Decompress);
        var result = new byte[length];
        try
        {
            inflater.ReadExactly(result);
            if (inflater.ReadByte() != -1) throw Invalid("Deflate 解压长度与已验证数据块不一致。");
        }
        catch (EndOfStreamException) { throw Invalid("Deflate 内容提前结束。"); }
        return result;
    }

    internal static byte[] Deflate(byte[] payload)
    {
        using var output = new MemoryStream();
        using (var compressor = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true)) compressor.Write(payload);
        return output.ToArray();
    }

    internal static int GzipHeaderSize(ReadOnlySpan<byte> file)
    {
        if (file.Length < 20 || file[0] != 0x1F || file[1] != 0x8B || file[2] != 8 || (file[3] & 0xE0) != 0)
            throw Invalid("GZip 头无效或截断。");
        int flags = file[3], position = 10, end = Math.Min(file.Length - 8, MaxGzipHeader);
        if ((flags & 4) != 0)
        {
            if (end - position < 2) throw Invalid("GZip 扩展头损坏。");
            position += 2 + U16(file, position);
            if (position > end) throw Invalid("GZip 扩展头超限。");
        }
        if ((flags & 8) != 0) position = AfterGzipString(file, position, end);
        if ((flags & 16) != 0) position = AfterGzipString(file, position, end);
        if ((flags & 2) != 0)
        {
            if (end - position < 2 || U16(file, position) != (Crc32(file[..position]) & 0xFFFF))
                throw Invalid("GZip 头校验失败。");
            position += 2;
        }
        return position;
    }

    static int AfterGzipString(ReadOnlySpan<byte> file, int start, int end)
    {
        int zero = file[start..end].IndexOf((byte)0);
        return zero < 0 ? throw Invalid("GZip 可选名称或注释未结束。") : start + zero + 1;
    }

    internal static byte[] MakeGzip(ReadOnlySpan<byte> header, byte[] payload)
    {
        var compressed = Deflate(payload);
        var output = new byte[header.Length + compressed.Length + 8];
        header.CopyTo(output);
        compressed.CopyTo(output, header.Length);
        WriteU32(output, output.Length - 8, Crc32(payload));
        WriteU32(output, output.Length - 4, (uint)payload.Length);
        return output;
    }

    // RFC 1950 Adler-32 and RFC 1952/ZIP CRC32 cover uncompressed bytes.
    internal static uint Adler32(ReadOnlySpan<byte> source)
    {
        uint first = 1, second = 0;
        foreach (byte value in source)
        {
            first += value;
            if (first >= 65521) first -= 65521;
            second += first;
            if (second >= 65521) second -= 65521;
        }
        return (second << 16) | first;
    }

    internal static uint Crc32(ReadOnlySpan<byte> source)
    {
        uint value = uint.MaxValue;
        foreach (byte next in source) value = CrcTable[(value ^ next) & 255] ^ (value >> 8);
        return ~value;
    }

    static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int j = 0; j < 8; j++) value = (value & 1) == 0 ? value >> 1 : 0xEDB88320 ^ (value >> 1);
            table[i] = value;
        }
        return table;
    }

    internal static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    internal static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    internal static void WriteU32(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);
    internal static InvalidDataException Invalid(string detail) => new($"只读（{detail}）");
}
