// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.IO.Compression;

namespace CheatL.Core.SaveFiles;

/// <summary>
/// Recognizes and safely unwraps Unreal Engine 5 outer save containers:
/// - <c>PlZ</c> (and optional <c>CNK</c> prefix): Palworld-style single (0x31) or double (0x32) zlib-wrapped GVAS saves (MIT reference: palworld-save-tools).
/// - <c>PlM</c>: Oodle-compressed UE save container (classified clearly as read-only without bundling proprietary/GPL Oodle decoders).
/// - <c>PBZS</c>: AES-256-GCM sealed container (classified clearly as encrypted read-only).
/// </summary>
internal static class UePlzSaveEnvelope
{
    const int MaxUncompressedBytes = SaveFormatDetector.MaximumBytes;

    internal static SaveLayout? TryRead(byte[] bytes)
    {
        if (bytes.Length < 12) return null;

        // PBZS v3 AES-256-GCM sealed container (e.g. Phantom Blade Zero)
        if (bytes.AsSpan().StartsWith("PBZS"u8))
        {
            return SaveLayout.ReadOnly(SaveFormat.Unknown,
                "只读（PBZS 加密密封存档容器 / AES-256-GCM，暂不支持直接改写，请保留原档或使用快捷窗实时修改内存）。")
                with { ClassName = "PBZS · Encrypted" };
        }

        // Handle optional 12-byte CNK outer header preceding PlZ/PlM
        int headerOffset = 0;
        if (bytes.Length >= 24 && bytes.AsSpan(0, 3).SequenceEqual("CNK"u8))
            headerOffset = 12;

        if (bytes.Length < headerOffset + 12) return null;
        var magic = bytes.AsSpan(headerOffset + 8, 3);

        // PlM (Oodle compressed UE container)
        if (magic.SequenceEqual("PlM"u8))
        {
            return SaveLayout.ReadOnly(SaveFormat.Compressed,
                "只读（Unreal PlM / Oodle 压缩容器，因许可边界未内置闭源 Oodle 解压器，请保留原档或改用实时内存修改）。")
                with { ClassName = "UE PlM · Oodle" };
        }

        // PlZ (0x31 = single zlib, 0x32 = double zlib wrapping GVAS)
        if (!magic.SequenceEqual("PlZ"u8)) return null;

        byte saveType = bytes[headerOffset + 11];
        if (saveType is not (0x31 or 0x32))
        {
            return SaveLayout.ReadOnly(SaveFormat.Compressed,
                $"只读（未支持的 UE PlZ 容器版本 0x{saveType:X2}，请保留原档）。")
                with { ClassName = $"UE PlZ (0x{saveType:X2})" };
        }

        int declaredUncompressed = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(headerOffset, 4));
        int declaredCompressed = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(headerOffset + 4, 4));
        int payloadStart = headerOffset + 12;
        if (declaredUncompressed is <= 0 or > MaxUncompressedBytes
            || declaredCompressed is <= 0 or > MaxUncompressedBytes
            || payloadStart >= bytes.Length)
        {
            return SaveLayout.ReadOnly(SaveFormat.Compressed, "只读（UE PlZ 存档头长度无效或超过 32 MiB 上限）。")
                with { ClassName = "UE PlZ" };
        }

        try
        {
            byte[] layer1 = DecompressZlibBounded(bytes.AsSpan(payloadStart), MaxUncompressedBytes);
            byte[] gvasPayload = saveType == 0x32
                ? DecompressZlibBounded(layer1, MaxUncompressedBytes)
                : layer1;

            if (gvasPayload.Length != declaredUncompressed || !gvasPayload.AsSpan().StartsWith("GVAS"u8))
            {
                return SaveLayout.ReadOnly(SaveFormat.Compressed,
                    "只读（UE PlZ 内层解压结果长度或 GVAS 魔数校验不匹配，已保留原档）。")
                    with { ClassName = "UE PlZ" };
            }

            byte[] cnkPrefix = headerOffset > 0 ? bytes[..headerOffset] : [];
            var inner = GvasSaveReader.Read(gvasPayload);
            return inner with
            {
                Format = SaveFormat.Compressed,
                ClassName = $"UE PlZ (0x{saveType:X2}) · {inner.ClassName}",
                Wrap = edited => WrapPlz(edited, saveType, cnkPrefix),
                Rewrite = inner.Rewrite is { } rw ? edits => WrapPlz(rw(edits), saveType, cnkPrefix) : null
            };
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException or ArgumentException)
        {
            return SaveLayout.ReadOnly(SaveFormat.Compressed, $"只读（UE PlZ 容器解压失败：{ex.Message}）。")
                with { ClassName = "UE PlZ" };
        }
    }

    static byte[] DecompressZlibBounded(ReadOnlySpan<byte> compressed, int maxBytes)
    {
        using var input = new MemoryStream(compressed.ToArray(), writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buf = new byte[16 * 1024];
        while (true)
        {
            int remaining = maxBytes - (int)output.Length;
            int read = zlib.Read(buf, 0, Math.Min(buf.Length, remaining + 1));
            if (read == 0) break;
            if (read > remaining)
                throw new InvalidDataException("UE PlZ 解压体积超过 32 MiB 安全上限。");
            output.Write(buf, 0, read);
        }
        return output.ToArray();
    }

    static byte[] CompressZlib(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(data, 0, data.Length);
        return output.ToArray();
    }

    static byte[] WrapPlz(byte[] gvasBytes, byte saveType, byte[] cnkPrefix)
    {
        if (gvasBytes.Length > MaxUncompressedBytes)
            throw new InvalidDataException("修改后的 UE PlZ 载荷超过 32 MiB 上限。");
        byte[] z1 = CompressZlib(gvasBytes);
        byte[] body = saveType == 0x32 ? CompressZlib(z1) : z1;
        int compressedLen = saveType == 0x32 ? z1.Length : body.Length;

        var result = new byte[cnkPrefix.Length + 12 + body.Length];
        if (cnkPrefix.Length > 0)
            cnkPrefix.CopyTo(result, 0);
        int off = cnkPrefix.Length;
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(off, 4), gvasBytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(off + 4, 4), compressedLen);
        result[off + 8] = (byte)'P';
        result[off + 9] = (byte)'l';
        result[off + 10] = (byte)'Z';
        result[off + 11] = saveType;
        body.CopyTo(result, off + 12);
        return result;
    }
}
