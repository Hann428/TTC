using System.Security.Cryptography;
using System.Text.Json;
using CheatL.Core.SaveFiles;

namespace CheatL.Core;

// Returned to the caller, never silently placed alongside a user's export.
// User-provided titles stay verbatim. Only the format captions are localized.
public sealed record ExportLocale(string Locale, string FormatName, string Title, string Note);
public sealed record ExportManifest(string Format, int Entries, long Length, string Sha256, string ContentSha256,
    IReadOnlyList<ExportLocale> Metadata)
{
    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this);

    public bool Matches(string path)
    {
        SavePaths.CheckLinks(path);
        using var file = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        return file.Length == Length && Convert.ToHexString(SHA256.HashData(file)) == Sha256;
    }

    internal static ExportManifest Measure(string fileName, bool standalone, int entries,
        string title, string note, ReadOnlySpan<byte> content)
    {
        using var file = new FileStream(fileName,FileMode.Open,FileAccess.Read,FileShare.Read);
        string digest = Convert.ToHexString(SHA256.HashData(file));
        string spec = Convert.ToHexString(SHA256.HashData(content));
        if (!standalone && digest != spec) throw new InvalidDataException("导出摘要与写入内容不符。");
        return new(standalone ? "cheatl.standalone/2" : CustomTablePack.Schema,entries,file.Length,digest,spec,
            Describe(standalone, title, note));
    }

    internal static IReadOnlyList<ExportLocale> Describe(bool standalone, string title, string note)
    {
        ExportLocale Label(string locale, string exe, string table) =>
            new(locale, standalone ? exe : table, title, note);
        ExportLocale[] labels =
        [
            Label("zh-CN","独立修改器","修改表"), Label("zh-TW","獨立修改器","修改表"),
            Label("en-US","Standalone trainer","Trainer table"), Label("ja-JP","単体トレーナー","設定テーブル"),
            Label("ko-KR","독립 실행 트레이너","트레이너 테이블"),
            Label("ru-RU","Автономный трейнер","Таблица трейнера"), Label("es-ES","Entrenador independiente","Tabla del entrenador")
        ];
        return Array.AsReadOnly(labels);
    }

    internal static string Target(string path, bool exe,bool reading=false,bool light=false)
    {
        static InvalidDataException Bad() => new("导出目标须为有效的本地文件，不能包含相对跳转、设备、链接或只读目标。");
        if (string.IsNullOrWhiteSpace(path) || path.Length > 30000 || path.StartsWith('\\') || path.StartsWith("//")
            || (light ? !path.EndsWith(".ttc-pack", StringComparison.OrdinalIgnoreCase) : exe ? !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                : !path.EndsWith(".ttc.json",StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".ttc",StringComparison.OrdinalIgnoreCase)
                && !(reading && path.EndsWith(".clpack.json",StringComparison.OrdinalIgnoreCase))))
            throw Bad();
        if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path)) throw Bad();
        string relative = path[(Path.GetPathRoot(path)?.Length ?? 0)..];
        foreach (var part in relative.Split('/','\\'))
        {
            if (part.Length is 0 or > 255 || part.EndsWith('.') || part.EndsWith(' ') || part.Any(char.IsControl)
                || part.IndexOfAny(['<','>',':','"','|','?','*']) >= 0) throw Bad();
            var device = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (device is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$"
                || device.Length == 4 && device[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(device[3])) throw Bad();
        }
        string full = Path.GetFullPath(path);
        SavePaths.CheckLinks(full);
        if (reading)
        {
            if (!File.Exists(full)) throw new InvalidDataException("请选择本地存在的表文件。");
            return full;
        }
        if (Directory.Exists(full) || File.Exists(full) && File.GetAttributes(full).HasFlag(FileAttributes.ReadOnly)) throw Bad();
        string? dir = Path.GetDirectoryName(full);
        while (dir != null && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
        if (dir == null || File.GetAttributes(dir).HasFlag(FileAttributes.ReadOnly)) throw Bad();
        return full;
    }
}
