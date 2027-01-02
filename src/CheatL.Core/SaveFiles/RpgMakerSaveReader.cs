using System.Buffers.Binary;
using System.IO.Compression;

namespace CheatL.Core.SaveFiles;

internal static class RpgMakerSaveReader
{
    const int Limit = SaveFormatDetector.MaximumBytes;

    internal static SaveLayout Read(byte[] bytes, SaveFormat format)
    {
        if (bytes.Length > Limit) throw new InvalidDataException("RPG Maker 存档超过 32 MiB 读取上限。");
        var layout = format switch
        {
            SaveFormat.RpgMakerMv => ReadMv(bytes),
            SaveFormat.RpgMakerMz => ReadMz(bytes),
            _ => throw new ArgumentException("不是 RPG Maker 文件格式。", nameof(format))
        };

        // JsonEx uses these keys for constructors, arrays, reference anchors and back-references.
        var slots = new Dictionary<string, SaveSlot>(layout.Slots, StringComparer.Ordinal);
        var fields = layout.Fields.Select(RemoveJsonExSlots).ToArray();
        return layout with
        {
            Fields = Array.AsReadOnly(fields),
            Slots = slots,
            ReadOnlyReason = slots.Count != 0 ? "" : "存档没有可安全编辑的 JSON 标量。"
        };

        SaveFieldNode RemoveJsonExSlots(SaveFieldNode node)
        {
            // MV encodes the array itself under @a. Its children still contain actual save data.
            if (node.DisplayKey is "@" or "@c" or "@r" || node.DisplayKey == "@a" && node.ValueType != "Array")
            {
                RemoveSlots(node);
                return node with { CanEdit = false, ReadOnlyReason = "JsonEx 序列化标记只读。", Children = [] };
            }
            if (node.Children.Count == 0) return node;
            return node with { Children = Array.AsReadOnly(node.Children.Select(RemoveJsonExSlots).ToArray()) };
        }

        void RemoveSlots(SaveFieldNode node)
        {
            slots.Remove(node.Path);
            foreach (var child in node.Children) RemoveSlots(child);
        }
    }

    static SaveLayout ReadMv(byte[] bytes)
    {
        bool littleEndian = bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe });
        if (!littleEndian && bytes is not [.., 32])
            return JsonSaveReader.Read(RpgMakerLzString.Decode(bytes), SaveFormat.RpgMakerMv, RpgMakerLzString.Encode);
        var unicode = new System.Text.UnicodeEncoding(false, false, true);
        string text = littleEndian ? unicode.GetString(bytes, 2, bytes.Length - 2) : SaveFormatDetector.Utf8.GetString(bytes);
        return JsonSaveReader.Read(RpgMakerLzString.DecodeUtf16(text), SaveFormat.RpgMakerMv, edited =>
        {
            byte[] updated = RpgMakerLzString.Encode(edited, true);
            return littleEndian ? [0xff, 0xfe, .. updated] : SaveFormatDetector.Utf8.GetBytes(unicode.GetString(updated));
        });
    }

    static SaveLayout ReadMz(byte[] bytes)
    {
        byte[]? remapped = UnmapPakoByteString(bytes);
        InvalidDataException? rawFailure = null;
        if (HasZLibHeader(bytes))
        {
            try
            {
                var raw = InflateMz(bytes);
                if (bytes.AsSpan().IndexOfAnyInRange((byte)128, byte.MaxValue) < 0)
                    return SaveLayout.ReadOnly(SaveFormat.RpgMakerMz, "只读（无法确定 RPG Maker MZ 原始字节与 UTF-8 字节串封装）。");
                return JsonSaveReader.Read(raw, SaveFormat.RpgMakerMz, changed => DeflateMz(changed, bytes, byteString: false));
            }
            catch (InvalidDataException error) { rawFailure = error; }
        }
        if (remapped == null || !HasZLibHeader(remapped))
            throw rawFailure ?? new InvalidDataException("RPG Maker MZ 存档未包含受支持的 zlib 数据。");
        return JsonSaveReader.Read(InflateMz(remapped), SaveFormat.RpgMakerMz, changed => DeflateMz(changed, remapped, byteString: true));
    }

    // Pako 1's deflate({ to: "string" }) emits a byte string. Writing that JavaScript
    // string with fs.writeFileSync's default UTF-8 produces these exact two-byte sequences.
    static byte[]? UnmapPakoByteString(byte[] bytes)
    {
        int firstWide = bytes.AsSpan().IndexOfAnyInRange((byte)128, byte.MaxValue);
        if (firstWide < 0) return null;
        var unpacked = new byte[bytes.Length];
        bytes.AsSpan(0, firstWide).CopyTo(unpacked);
        int written = firstWide;
        for (int i = firstWide; i < bytes.Length; i++)
        {
            byte token = bytes[i];
            if (token < 128) { unpacked[written++] = token; continue; }
            if (token is not (0xC2 or 0xC3) || ++i == bytes.Length || bytes[i] is < 0x80 or > 0xBF)
                return null;
            unpacked[written++] = (byte)((token & 0x1F) << 6 | bytes[i] & 0x3F);
        }
        return unpacked.AsSpan(0, written).ToArray();
    }

    static bool HasZLibHeader(ReadOnlySpan<byte> bytes) => bytes.Length >= 6
        && (bytes[0] & 15) == 8 && (bytes[0] >> 4) <= 7 && (bytes[1] & 0x20) == 0
        && ((bytes[0] << 8) | bytes[1]) % 31 == 0;

    static byte[] InflateMz(byte[] packed)
    {
        if (packed.Length < 8) throw new InvalidDataException("RPG Maker MZ 压缩帧不完整。");
        using var input = new CompleteZLibInput(packed);
        using var unzip = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        while (true)
        {
            int remaining = Limit - (int)output.Length;
            int count = unzip.Read(buffer, 0, Math.Min(buffer.Length, remaining + 1));
            if (count == 0) break;
            if (count > remaining) throw new InvalidDataException("RPG Maker MZ 解压数据超过 32 MiB 上限。");
            output.Write(buffer, 0, count);
        }
        int verified = SaveDeflateFrames.Verify(packed.AsSpan(2, packed.Length - 6), Limit, 1 << (8 + (packed[0] >> 4)));
        if (verified != output.Length || input.Position != input.Length || Adler32(output.GetBuffer().AsSpan(0, (int)output.Length))
            != BinaryPrimitives.ReadUInt32BigEndian(packed.AsSpan(packed.Length - 4)))
            throw new InvalidDataException("RPG Maker MZ 存档的 zlib 校验值或结尾无效。");
        return output.ToArray();
    }

    static byte[] DeflateMz(byte[] payload, byte[] source, bool byteString)
    {
        if (payload.Length > Limit) throw new InvalidDataException("RPG Maker MZ 解压数据超过 32 MiB 上限。");
        byte[] packed = CompressedSaveReader.RewrapZlib(payload, source);
        int size = packed.Length;
        if (byteString)
            foreach (byte token in packed) if (token >= 128) size++;
        if (size > Limit) throw new InvalidDataException("RPG Maker MZ 压缩结果超过 32 MiB 上限。");
        if (!byteString) return packed;

        byte[] encoded = new byte[size];
        int written = 0;
        foreach (byte token in packed)
        {
            if (token < 128) encoded[written++] = token;
            else
            {
                encoded[written++] = (byte)(0xC0 | token >> 6);
                encoded[written++] = (byte)(0x80 | token & 0x3F);
            }
        }
        return encoded;
    }

    static uint Adler32(ReadOnlySpan<byte> payload)
    {
        const uint modulus = 65521;
        uint low = 1, high = 0;
        foreach (byte value in payload)
        {
            low = (low + value) % modulus;
            high = (high + low) % modulus;
        }
        return high << 16 | low;
    }

    // No read-ahead into trailing data. Reaching physical EOF before the inflater reports success is an error.
    sealed class CompleteZLibInput(byte[] data) : MemoryStream(data, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            int value = base.ReadByte();
            if (value < 0) throw new InvalidDataException("RPG Maker MZ 存档的 zlib 数据截断。");
            buffer[0] = (byte)value;
            return 1;
        }
    }
}
