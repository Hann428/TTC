using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CheatL.Core;

public sealed record ProfileEntry(string Name, NumberKind Kind, string Locator, ulong Address,
    int ProcessId, long StartTicks, string? ModuleName = null, string? ModuleHash = null);
public sealed record ProfileDocument(int SchemaVersion, string ExecutableHash, List<ProfileEntry> Entries);

public static class Profiles
{
    static readonly JsonSerializerOptions json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    public static string Hash(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
    internal static Func<string, string> CreateHashLookup()
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        return path =>
        {
            if (!hashes.TryGetValue(path, out var hash))
                hashes[path] = hash = Hash(path);
            return hash;
        };
    }

    public static ProfileEntry CreateEntry(IMemorySource source, Candidate c) => CreateEntry(source, c.Name, c.Kind, c.Address, Hash);
    internal static ProfileEntry CreateEntry(IMemorySource source, string name, NumberKind kind, ulong address, Func<string, string> hash)
    {
        var modules = source.Modules;
        int size = Numbers.Size(kind);
        var module = modules.FirstOrDefault(m => address >= m.Address && ContainsRva(m, address - m.Address, size));
        if (module != null && ReadModuleHash(module, hash) is { } digest)
        {
            ulong offset = address - module.Address;
            bool cannotDisambiguate = modules.Any(m => m != module && SameModuleName(m, module.Name)
                && ContainsRva(m, offset, size) && (ReadModuleHash(m, hash) is not { } competingDigest
                    || m.Address != module.Address && string.Equals(competingDigest, digest, StringComparison.OrdinalIgnoreCase)));
            if (!cannotDisambiguate)
                return new(name, kind, "module", offset, 0, 0, module.Name, digest);
        }
        return new(name, kind, "session", address, source.ProcessId, source.StartTicks);
    }

    static bool SameModuleName(ModuleInfo module, string? name) => string.Equals(module.Name, name, StringComparison.OrdinalIgnoreCase);
    static bool ContainsRva(ModuleInfo module, ulong offset, int size)
        => module.Length >= size && offset <= (ulong)(module.Length - size)
            && offset + (ulong)(size - 1) <= ulong.MaxValue - module.Address;

    static string? ReadModuleHash(ModuleInfo module, Func<string, string> hash)
    {
        if (string.IsNullOrWhiteSpace(module.Path)) return null;
        try { return hash(module.Path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public static ulong Resolve(IMemorySource source, ProfileEntry entry) => Resolve(source, entry, Hash);
    internal static ulong Resolve(IMemorySource source, ProfileEntry entry, Func<string, string> hash)
    {
        if (string.IsNullOrWhiteSpace(entry.Name) || entry.Name.Length > 120 || !Enum.IsDefined(entry.Kind)) throw new InvalidDataException("条目名称或数据类型无效。");
        if (entry.Locator == "session")
        {
            if (entry.ProcessId != source.ProcessId || entry.StartTicks != source.StartTicks) throw new InvalidDataException("这是本次进程地址，游戏重启或换电脑后不能复用；需要稳定定位方案。");
            return entry.Address;
        }
        if (entry.Locator != "module") throw new InvalidDataException("不支持的定位方式；本工具不会执行方案中的脚本。");
        var named = source.Modules.Where(m => SameModuleName(m, entry.ModuleName)).ToArray();
        if (named.Length == 0) throw new InvalidDataException("没有找到对应模块。");
        int size = Numbers.Size(entry.Kind);
        var inRange = named.Where(m => ContainsRva(m, entry.Address, size)).ToArray();
        if (inRange.Length == 0) throw new InvalidDataException("模块偏移越界。");
        string VerifiedModuleHash(ModuleInfo module) => ReadModuleHash(module, hash)
            ?? throw new InvalidDataException($"无法读取模块「{module.Name}」的文件指纹，不能唯一定位。");
        var locations = inRange.Where(m => string.Equals(VerifiedModuleHash(m), entry.ModuleHash, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Address + entry.Address).Distinct().Take(2).ToArray();
        if (locations.Length == 0) throw new InvalidDataException("模块文件已变化，不能套用旧方案。");
        if (locations.Length > 1) throw new InvalidDataException("同名模块的文件指纹匹配多个地址，无法唯一定位。");
        return locations[0];
    }
    public static void Save(string path, IMemorySource source, List<ProfileEntry> entries)
    {
        if (entries.Count is < 1 or > 128) throw new InvalidDataException("请先验证至少一项实际修改效果；一次最多保存128项。");
        var document = new ProfileDocument(1, Hash(source.ExecutablePath), entries);
        var bak = path + ".bak";
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("方案目标文件为符号链接，已拒绝覆盖。");
        if (File.Exists(bak) && (File.GetAttributes(bak) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("方案备份文件为符号链接，已拒绝覆盖。");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(document, json));
            if (File.Exists(path)) File.Copy(path, bak, true);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public static List<ProfileEntry> Load(string path, IMemorySource source)
    {
        ProfileDocument document;
        using (var file = File.OpenRead(path))
        {
            if (file.Length > 1024 * 1024) throw new InvalidDataException("方案文件不能大于1 MiB。");
            using var reader = new StreamReader(file);
            document = JsonSerializer.Deserialize<ProfileDocument>(reader.ReadToEnd(), json) ?? throw new InvalidDataException("方案为空。");
        }
        if (document.SchemaVersion != 1 || document.Entries is null || document.Entries.Count is < 1 or > 128) throw new InvalidDataException("方案版本或条目数量无效。");
        var hash = CreateHashLookup();
        if (!string.Equals(hash(source.ExecutablePath), document.ExecutableHash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("游戏可执行文件版本不匹配。");
        // Resolve every entry before importing any. Loading a scheme never writes game memory.
        foreach (var entry in document.Entries) { if (entry is null) throw new InvalidDataException("空条目。"); Resolve(source, entry, hash); }
        return document.Entries;
    }
}
