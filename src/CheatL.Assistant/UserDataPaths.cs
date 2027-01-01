using System.Text;
using System.Text.Json;

namespace CheatL.Assistant;

/// <summary>Location for application-owned state. An empty shell folder must never become a relative path.</summary>
public static class UserDataPaths
{
    static readonly Lazy<string> Default = new(() => Resolve(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify),
        AppContext.BaseDirectory, Path.GetTempPath()));
    public static string Root => Default.Value;

    internal static string Resolve(string local, string profile, string installation, string temp)
    {
        string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installation));
        foreach (var candidate in new[] { local, Path.Combine(profile, "AppData", "Local"), temp })
        {
            if (!Path.IsPathFullyQualified(candidate)) continue;
            string root = Path.GetFullPath(Path.Combine(candidate, "CheatL"));
            if (root.Equals(install, StringComparison.OrdinalIgnoreCase) ||
                root.StartsWith(install + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            // Do not share a fallback cache or credentials across unrelated temporary sessions.
            return candidate == temp ? Path.Combine(root, Guid.NewGuid().ToString("N")) : root;
        }
        throw new IOException("No user data directory outside the installation.");
    }

    // Only the explicit application startup path calls recovery. Normal reads never change files.
    internal static bool RecoverJson(string path, int latest, Action validate)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 262144 ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            byte[] original = File.ReadAllBytes(path);
            try
            {
                using var doc = JsonDocument.Parse(StrictText(original));
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in root.EnumerateObject())
                        if (key.Name.Equals("Version", StringComparison.OrdinalIgnoreCase) &&
                            (key.Value.ValueKind != JsonValueKind.Number || !key.Value.TryGetInt32(out int v)
                             || v > latest || v < 1)) return false;
                }
                validate();
                return false;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or DecoderFallbackException)
            {
                if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(original)) return false;
                // Rename atomically instead of overwriting unreadable state with guessed defaults.
                File.Move(path, path + ".corrupt-" + Guid.NewGuid().ToString("N") + ".bak");
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static string StrictText(byte[] bytes) =>
        new UTF8Encoding(false, true).GetString(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes.AsSpan(3) : bytes);
}
