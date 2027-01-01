using System.IO;
using System.Text;
using System.Text.Json;

namespace CheatL.Desktop;

/// <summary>Read the current text preference or a legacy single-value JSON record.</summary>
internal static class PreferenceText
{
    internal static string? Read(string path, string field)
    {
        if (!File.Exists(path))
        {
            path = Path.ChangeExtension(path, ".json");
            if (!File.Exists(path)) return null;
        }
        if (new FileInfo(path).Length > 4096 || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            return null;
        var bytes = File.ReadAllBytes(path);
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF').Trim();
            if (!(text.StartsWith('{') || text.StartsWith('[') || text.StartsWith('"')
                || Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))) return text;
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.String) return root.GetString();
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            string? value = null;
            foreach (var item in root.EnumerateObject())
            {
                if (item.Name.Equals("version", StringComparison.OrdinalIgnoreCase) &&
                    (item.Value.ValueKind != JsonValueKind.Number || !item.Value.TryGetInt32(out int ver) || ver != 1))
                    return null;
                if (!item.Name.Equals(field, StringComparison.OrdinalIgnoreCase)) continue;
                if (value != null || item.Value.ValueKind != JsonValueKind.String) throw new JsonException();
                value = item.Value.GetString();
            }
            return value;
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            if (File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                File.Move(path, path + ".corrupt-" + Guid.NewGuid().ToString("N") + ".bak");
            return null;
        }
    }

    internal static void Save(string path, string value)
    {
        string full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Invalid preference path.");
        string temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(Encoding.UTF8.GetBytes(value));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, full, overwrite: true);
            created = false;
        }
        finally { if (created) File.Delete(temporary); }
    }
}
