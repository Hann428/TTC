// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;

namespace CheatL.GodotProbe;

internal static class EngineObservationBinding
{
    static readonly byte[] key = RandomNumberGenerator.GetBytes(32);

    public static string Create(string material)
        => Create(Encoding.UTF8.GetBytes(material));

    public static string Create(ReadOnlySpan<byte> material)
    {
        Span<byte> digest = stackalloc byte[32];
        HMACSHA256.HashData(key, material, digest);
        return Convert.ToHexString(digest);
    }
}
