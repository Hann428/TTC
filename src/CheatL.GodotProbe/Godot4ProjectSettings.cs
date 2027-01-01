// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;

namespace CheatL.GodotProbe;

internal static class Godot4ProjectSettings
{
    static readonly UTF8Encoding Utf8 = new(false, true);

    internal static (IReadOnlySet<string> Scripts, IReadOnlySet<string> SceneRoots) Autoloads(Stream package, PackIndex pack)
    {
        var scripts = new HashSet<string>(StringComparer.Ordinal);
        var roots = new HashSet<string>(StringComparer.Ordinal);
        var entry = pack.Entries.FirstOrDefault(e => e.Path == "res://project.binary");
        if (entry == null) return (scripts, roots);
        try
        {
            var data = Godot4ScriptContract.ReadEntry(package, entry, 256 * 1024);
            if (data != null) scripts = ReadResources(data);
        }
        catch (Exception error) when (error is IOException or DecoderFallbackException)
        {
            return (scripts, roots);
        }
        var scenes = scripts.Where(path => path.EndsWith(".tscn", StringComparison.Ordinal)
            || path.EndsWith(".scn", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        scripts.RemoveWhere(path => !path.EndsWith(".gd", StringComparison.Ordinal));
        if (scenes.Length == 0) return (scripts, roots);

        var entries = pack.Entries.ToDictionary(item => item.Path, StringComparer.Ordinal);
        int remaining = 2 * 1024 * 1024;
        foreach (string scene in scenes)
        {
            if (remaining == 0) break;
            try
            {
                if (ReadSceneRoot(scene) is { } script) roots.Add(script);
            }
            catch (Exception error) when (error is IOException or DecoderFallbackException) { }
        }
        return (scripts, roots);

        string? ReadSceneRoot(string scene)
        {
            if (!IsResourcePath(scene)) return null;
            if (scene.EndsWith(".tscn", StringComparison.Ordinal))
            {
                if (entries.ContainsKey(scene) || Read(scene + ".remap", 4096) is not { } mapping) return null;
                var lines = Utf8.GetString(mapping).TrimStart('\uFEFF')
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (lines.Length != 2 || lines[0] != "[remap]") return null;
                var assignment = lines[1].Split('=', 2, StringSplitOptions.TrimEntries);
                if (assignment.Length != 2 || assignment[0] != "path" || assignment[1].Length < 2
                    || assignment[1][0] != '"' || assignment[1][^1] != '"') return null;
                scene = assignment[1][1..^1];
            }
            if (!IsResourcePath(scene) || !scene.EndsWith(".scn", StringComparison.Ordinal)
                || entries.ContainsKey(scene + ".remap") || Read(scene, 128 * 1024) is not { } bytes)
                return null;
            return Godot4PackedScene.RootScript(bytes);
        }

        byte[]? Read(string path, int limit)
        {
            if (!entries.TryGetValue(path, out var item) || item.Encrypted || item.Size == 0
                || item.Size > (ulong)Math.Min(remaining, limit)) return null;
            remaining -= (int)item.Size;
            return Godot4ScriptContract.ReadEntry(package, item, limit);
        }
    }

    // Godot's exported ECFG settings carry length-prefixed keys and serialized Variants.
    // The star marks a global singleton. No Variant objects are constructed here.
    internal static IReadOnlySet<string> ReadAutoloads(ReadOnlySpan<byte> data) => ReadResources(data)
        .Where(path => path.EndsWith(".gd", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);

    static HashSet<string> ReadResources(ReadOnlySpan<byte> data)
    {
        var scripts = new HashSet<string>(StringComparer.Ordinal);
        if (data.Length < 8 || !data[..4].SequenceEqual("ECFG"u8)) return scripts;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (count > 4096) return scripts;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        data = data[8..];
        for (uint i = 0; i < count; i++)
        {
            if (!Take(ref data, out var key) || !Take(ref data, out var value))
                return new HashSet<string>(StringComparer.Ordinal);
            if (!key.StartsWith("autoload/"u8)) continue;
            if (!keys.Add(Utf8.GetString(key)) || keys.Count > 128)
                return new HashSet<string>(StringComparer.Ordinal);
            if (value.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(value) != 4) continue;
            var payload = value[4..];
            if (!Take(ref payload, out var text) || payload.Length != (4 - text.Length % 4) % 4
                || text.Length > 512 || !text.StartsWith("*res://"u8)) continue;
            bool script = text.EndsWith(".gd"u8);
            if (!script && !text.EndsWith(".tscn"u8) && !text.EndsWith(".scn"u8)) continue;
            try
            {
                string path = Utf8.GetString(text[1..]);
                if (!path.Any(char.IsControl)) scripts.Add(path);
            }
            catch (DecoderFallbackException) when (!script) { }
        }
        return data.IsEmpty ? scripts : new HashSet<string>(StringComparer.Ordinal);
    }

    internal static bool IsResourcePath(string path) => path.Length <= 512
        && path.StartsWith("res://", StringComparison.Ordinal)
        && !path.Any(char.IsControl) && !path.AsSpan(6).ContainsAny('\\', ':', '"')
        && !path[6..].Split('/').Any(part => part is "" or "." or "..");

    static bool Take(ref ReadOnlySpan<byte> data, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (data.Length < 4) return false;
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (length > data.Length - 4) return false;
        int end = 4 + (int)length;
        value = data[4..end];
        data = data[end..];
        return true;
    }
}
