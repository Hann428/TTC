// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;

namespace CheatL.Core.RemoteControl;

/// <summary>
/// Compact, zero-dependency ISO/IEC 18004 QR Code Byte-mode encoder (Versions 1–6, ECC Level L, up to 134 UTF-8 bytes).
/// Uses standard GF(256) Reed-Solomon error correction (poly 0x11D), finder/timing/alignment/format patterns, and optimal mask selection.
/// </summary>
public static class MinimalQrMatrix
{
    // (Version, DataCodewords, EccCodewordsPerBlock, NumBlocks, AlignmentCenters)
    static readonly (int Version, int DataCw, int EccCw, int Blocks, int[] Align)[] Specs =
    [
        (1, 19, 7, 1, []),
        (2, 34, 10, 1, [6, 18]),
        (3, 55, 15, 1, [6, 22]),
        (4, 80, 20, 1, [6, 26]),
        (5, 108, 26, 1, [6, 30]),
        (6, 136, 18, 2, [6, 34])
    ];

    public static bool[,] Encode(string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text ?? "");
        int specIdx = -1;
        for (int i = 0; i < Specs.Length; i++)
        {
            // Byte mode header: 4 bits mode (0100) + 8 bits length + payload + 4 bits terminator
            if (payload.Length + 2 <= Specs[i].DataCw)
            {
                specIdx = i;
                break;
            }
        }
        if (specIdx < 0)
            throw new ArgumentException("QR 文本超出最大长度（134 字节）。", nameof(text));

        var spec = Specs[specIdx];
        int size = spec.Version * 4 + 17;

        // 1. Build bit stream & pad data codewords
        var bits = new List<int>(spec.DataCw * 8);
        AppendBits(bits, 0b0100, 4); // Byte mode
        AppendBits(bits, payload.Length, 8);
        foreach (byte b in payload) AppendBits(bits, b, 8);
        int maxDataBits = spec.DataCw * 8;
        int term = Math.Min(4, maxDataBits - bits.Count);
        AppendBits(bits, 0, term);
        while (bits.Count % 8 != 0) bits.Add(0);

        byte[] dataCw = new byte[spec.DataCw];
        int cwIdx = 0;
        for (int i = 0; i < bits.Count; i += 8)
        {
            byte val = 0;
            for (int b = 0; b < 8; b++) val = (byte)((val << 1) | bits[i + b]);
            dataCw[cwIdx++] = val;
        }
        byte[] padBytes = [0xEC, 0x11];
        for (int p = 0; cwIdx < spec.DataCw; p++)
            dataCw[cwIdx++] = padBytes[p & 1];

        // 2. Interleave data & Reed-Solomon ECC codewords across blocks
        int blockDataLen = spec.DataCw / spec.Blocks;
        var dataBlocks = new byte[spec.Blocks][];
        var eccBlocks = new byte[spec.Blocks][];
        for (int b = 0; b < spec.Blocks; b++)
        {
            dataBlocks[b] = dataCw[(b * blockDataLen)..((b + 1) * blockDataLen)];
            eccBlocks[b] = ComputeReedSolomon(dataBlocks[b], spec.EccCw);
        }
        var finalCodewords = new List<byte>(spec.DataCw + spec.EccCw * spec.Blocks);
        for (int i = 0; i < blockDataLen; i++)
            for (int b = 0; b < spec.Blocks; b++)
                finalCodewords.Add(dataBlocks[b][i]);
        for (int i = 0; i < spec.EccCw; i++)
            for (int b = 0; b < spec.Blocks; b++)
                finalCodewords.Add(eccBlocks[b][i]);

        // 3. Draw function patterns
        bool[,] isFunc = new bool[size, size];
        bool[,] baseMod = new bool[size, size];
        DrawFinder(baseMod, isFunc, 0, 0);
        DrawFinder(baseMod, isFunc, size - 7, 0);
        DrawFinder(baseMod, isFunc, 0, size - 7);

        // Timing patterns
        for (int i = 0; i < size; i++)
        {
            SetFunc(baseMod, isFunc, 6, i, (i & 1) == 0);
            SetFunc(baseMod, isFunc, i, 6, (i & 1) == 0);
        }
        // Alignment patterns
        int[] align = spec.Align;
        for (int i = 0; i < align.Length; i++)
        {
            for (int j = 0; j < align.Length; j++)
            {
                int cy = align[i], cx = align[j];
                if ((i == 0 && j == 0) || (i == 0 && j == align.Length - 1) || (i == align.Length - 1 && j == 0))
                    continue;
                DrawAlignment(baseMod, isFunc, cx, cy);
            }
        }
        // Reserve format areas + dark module
        ReserveFormat(baseMod, isFunc, size);

        // 4. Place data bits in zig-zag order
        int bitPos = 0;
        int totalBits = finalCodewords.Count * 8;
        bool upward = true;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                int y = upward ? size - 1 - vert : vert;
                for (int dx = 0; dx < 2; dx++)
                {
                    int x = right - dx;
                    if (isFunc[y, x]) continue;
                    bool dark = false;
                    if (bitPos < totalBits)
                    {
                        byte cw = finalCodewords[bitPos >> 3];
                        dark = ((cw >> (7 - (bitPos & 7))) & 1) != 0;
                        bitPos++;
                    }
                    baseMod[y, x] = dark;
                }
            }
            upward = !upward;
        }

        // 5. Evaluate masks 0..7 and pick lowest penalty
        bool[,]? best = null;
        int bestPenalty = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])baseMod.Clone();
            ApplyMask(candidate, isFunc, size, mask);
            DrawFormatBits(candidate, size, eccLevelBits: 0b01, mask); // Level L = 01
            int pen = ScorePenalty(candidate, size);
            if (pen < bestPenalty)
            {
                bestPenalty = pen;
                best = candidate;
            }
        }
        return best!;
    }

    static void AppendBits(List<int> dst, int value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            dst.Add((value >> i) & 1);
    }

    static void SetFunc(bool[,] mod, bool[,] isFunc, int x, int y, bool dark)
    {
        if (x < 0 || y < 0 || x >= mod.GetLength(1) || y >= mod.GetLength(0)) return;
        mod[y, x] = dark;
        isFunc[y, x] = true;
    }

    static void DrawFinder(bool[,] mod, bool[,] isFunc, int ox, int oy)
    {
        int size = mod.GetLength(0);
        for (int dy = -1; dy <= 7; dy++)
        {
            for (int dx = -1; dx <= 7; dx++)
            {
                int x = ox + dx, y = oy + dy;
                if (x < 0 || y < 0 || x >= size || y >= size) continue;
                int dist = Math.Max(Math.Abs(dx - 3), Math.Abs(dy - 3));
                bool dark = dist is 0 or 1 or 3;
                SetFunc(mod, isFunc, x, y, dark);
            }
        }
    }

    static void DrawAlignment(bool[,] mod, bool[,] isFunc, int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
                SetFunc(mod, isFunc, cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    static void ReserveFormat(bool[,] mod, bool[,] isFunc, int size)
    {
        for (int i = 0; i <= 8; i++)
        {
            if (i != 6) { isFunc[8, i] = true; isFunc[i, 8] = true; }
        }
        for (int i = 0; i < 8; i++) isFunc[8, size - 1 - i] = true;
        for (int i = 0; i < 7; i++) isFunc[size - 1 - i, 8] = true;
        SetFunc(mod, isFunc, 8, size - 8, true); // dark module
    }

    static void ApplyMask(bool[,] mod, bool[,] isFunc, int size, int mask)
    {
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (isFunc[y, x]) continue;
                bool inv = mask switch
                {
                    0 => ((x + y) & 1) == 0,
                    1 => (y & 1) == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (((y / 2) + (x / 3)) & 1) == 0,
                    5 => ((x * y) % 2) + ((x * y) % 3) == 0,
                    6 => ((((x * y) % 2) + ((x * y) % 3)) & 1) == 0,
                    _ => ((((x + y) % 2) + ((x * y) % 3)) & 1) == 0
                };
                if (inv) mod[y, x] = !mod[y, x];
            }
        }
    }

    static void DrawFormatBits(bool[,] mod, int size, int eccLevelBits, int mask)
    {
        int data = (eccLevelBits << 3) | mask;
        int rem = data;
        for (int i = 0; i < 10; i++)
            rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        // First copy around top-left
        for (int i = 0; i <= 5; i++) mod[8, i] = ((bits >> (14 - i)) & 1) != 0;
        mod[8, 7] = ((bits >> 8) & 1) != 0;
        mod[8, 8] = ((bits >> 7) & 1) != 0;
        mod[7, 8] = ((bits >> 6) & 1) != 0;
        for (int i = 9; i < 15; i++) mod[14 - i, 8] = ((bits >> (14 - i)) & 1) != 0;

        // Second copy along bottom-left and top-right
        for (int i = 0; i < 7; i++) mod[size - 1 - i, 8] = ((bits >> (14 - i)) & 1) != 0;
        for (int i = 7; i < 15; i++) mod[8, size - 15 + i] = ((bits >> (14 - i)) & 1) != 0;
    }

    static int ScorePenalty(bool[,] mod, int size)
    {
        int penalty = 0;
        for (int y = 0; y < size; y++)
        {
            int run = 1;
            for (int x = 1; x < size; x++)
            {
                if (mod[y, x] == mod[y, x - 1]) run++;
                else { if (run >= 5) penalty += 3 + (run - 5); run = 1; }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }
        for (int x = 0; x < size; x++)
        {
            int run = 1;
            for (int y = 1; y < size; y++)
            {
                if (mod[y, x] == mod[y - 1, x]) run++;
                else { if (run >= 5) penalty += 3 + (run - 5); run = 1; }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }
        for (int y = 0; y < size - 1; y++)
            for (int x = 0; x < size - 1; x++)
                if (mod[y, x] == mod[y, x + 1] && mod[y, x] == mod[y + 1, x] && mod[y, x] == mod[y + 1, x + 1])
                    penalty += 3;
        return penalty;
    }

    static byte[] ComputeReedSolomon(byte[] data, int degree)
    {
        byte[] gen = new byte[degree];
        gen[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                gen[j] = GfMul(gen[j], root);
                if (j + 1 < degree) gen[j] ^= gen[j + 1];
            }
            root = GfMul(root, 0x02);
        }

        byte[] rem = new byte[degree];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, degree - 1);
            rem[degree - 1] = 0;
            for (int j = 0; j < degree; j++)
                rem[j] ^= GfMul(gen[j], factor);
        }
        return rem;
    }

    static byte GfMul(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }
}
