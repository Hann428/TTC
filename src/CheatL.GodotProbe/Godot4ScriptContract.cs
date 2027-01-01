// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe;

// Package evidence selects a semantic family, not a player or a writable address.
// Native/Variant storage and live ownership still have to be proven independently.
public static class Godot4ScriptContract
{
    internal static byte[]? ReadEntry(Stream package, PackEntry entry, int maximumBytes)
    {
        if (entry.Encrypted || entry.Size == 0 || entry.Size > (ulong)maximumBytes
            || entry.Offset > (ulong)package.Length || entry.Size > (ulong)package.Length - entry.Offset) return null;
        package.Position = (long)entry.Offset;
        var bytes = new byte[(int)entry.Size];
        package.ReadExactly(bytes);
        return bytes;
    }

    // This only checks the selected script in the current disk package. The engine may load other packs.
    internal static string? CurrentResourceDigest(string executable, Godot4Profile profile, string resource)
    {
        if (!resource.StartsWith("res://", StringComparison.Ordinal)) return null;
        try
        {
            using var package = profile.OpenPackage(executable);
            var location = profile.Embedded ? GodotPackLocation.FindEmbedded(package) : null;
            if (profile.Embedded && location == null) return null;
            var index = GodotPackIndex.Read(package, new(), location);
            var expected = profile.Pack;
            if ((index.Format, index.Major, index.Minor, index.Patch) != (expected.Format, expected.Major, expected.Minor, expected.Patch))
                return null;
            PackEntry? Entry(string path) => index.Entries.FirstOrDefault(e => e.Path == path);
            var direct = Entry(resource);
            var remap = Entry(resource + ".remap");
            if (remap != null)
            {
                if (direct != null || !resource.EndsWith(".gd", StringComparison.Ordinal)) return null;
                var mapping = ReadEntry(package, remap, 4096);
                if (mapping == null) return null;
                string compiled = resource + "c";
                var lines = new UTF8Encoding(false, true).GetString(mapping).TrimStart('\uFEFF')
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (lines.Length != 2 || lines[0] != "[remap]" || Entry(compiled + ".remap") != null) return null;
                var assignment = lines[1].Split('=', 2, StringSplitOptions.TrimEntries);
                if (assignment.Length != 2 || assignment[0] != "path" || assignment[1] != $"\"{compiled}\"") return null;
                direct = Entry(compiled);
            }
            if (direct == null || !(direct.Path.EndsWith(".gd", StringComparison.Ordinal) || direct.Path.EndsWith(".gdc", StringComparison.Ordinal)))
                return null;
            var bytes = ReadEntry(package, direct, 1048576);
            return bytes == null ? null : Convert.ToHexString(SHA256.HashData(bytes));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    public static bool Matches(Stream package, PackIndex index, IReadOnlyDictionary<string, string> scripts)
    {
        if (!package.CanRead || !package.CanSeek || index.Major != 4 || index.Minor is not (3 or 4 or 5)
            || scripts.Count is 0 or > 16) return false;
        long original = package.Position;
        try
        {
            ulong total = 0;
            foreach (var pair in scripts)
            {
                if (!pair.Key.StartsWith("res://", StringComparison.Ordinal) || !pair.Key.EndsWith(".gdc", StringComparison.Ordinal)
                    || pair.Value.Length != 64 || !pair.Value.All(Uri.IsHexDigit)) return false;
                var entries = index.Entries.Where(e => e.Path == pair.Key).Take(2).ToArray();
                if (entries.Length != 1) return false;
                var entry = entries[0];
                if (entry.Size > 1048576 || (total += entry.Size) > 4 * 1048576) return false;
                var bytes = ReadEntry(package, entry, 1048576);
                if (bytes == null) return false;
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(pair.Value, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or ArgumentException or OverflowException) { return false; }
        finally { package.Position = original; }
    }
}

// Captured per session, never added to a global executable allow-list.
internal sealed record Godot4ContractBinding(string Path, string ExecutableSha, IReadOnlyDictionary<string, string> Scripts)
{
    public bool Revalidate(string path)
    {
        try
        {
            if (!System.IO.Path.GetFullPath(path).Equals(Path, StringComparison.OrdinalIgnoreCase)
                || Profiles.Hash(path) != ExecutableSha) return false;
            var profile = Godot4Profile.Load(path);
            using var package = profile.OpenPackage(path);
            return Godot4ScriptContract.Matches(package, profile.Pack, Scripts);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return false; }
    }
}
