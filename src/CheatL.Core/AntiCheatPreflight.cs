namespace CheatL.Core;

public enum AntiCheatEvidenceLevel { NotObserved, ComponentsPresent, LoadedModule, Unavailable }
public sealed record AntiCheatEvidence(string Product, string Kind, string Location);
public sealed record OfflineLaunchHint(string Game, string Instruction, string Source, string Authority);
public sealed record AntiCheatReport(AntiCheatEvidenceLevel Level, IReadOnlyList<AntiCheatEvidence> Evidence,
    IReadOnlyList<OfflineLaunchHint> Hints, IReadOnlyList<string> Limitations)
{
    public string Summary => Level switch {
        AntiCheatEvidenceLevel.LoadedModule => "发现已加载的反作弊模块；当前保护/离线状态未确认",
        AntiCheatEvidenceLevel.ComponentsPresent => "发现反作弊组件；是否正在保护此进程未确认",
        AntiCheatEvidenceLevel.Unavailable => "启动兼容检查不完整；不能判断反作弊状态",
        _ => "检查范围内未发现反作弊组件；不等于已关闭反作弊" };
}

// Read-only, bounded checks on the selected executable's folders and supplied module inventory.
// A component on disk is never evidence that this process is protected or that access failed because of anti-cheat.
public static partial class AntiCheatPreflight
{
    static partial void AddDevelopmentHints(string executable, string[] scopes, List<OfflineLaunchHint> hints);
    static readonly (string Path, string Product)[] Components = [
        ("EasyAntiCheat", "Easy Anti-Cheat"), ("EasyAntiCheat_EOS", "Easy Anti-Cheat"),
        ("EasyAntiCheat_Setup.exe", "Easy Anti-Cheat"), ("EasyAntiCheat_EOS_Setup.exe", "Easy Anti-Cheat"),
        ("start_protected_game.exe", "受保护启动器（推测 EAC）"),
        ("BattlEye", "BattlEye"), ("BEClient.dll", "BattlEye"), ("BEClient_x64.dll", "BattlEye"),
        ("BEService.exe", "BattlEye"), ("BEService_x64.exe", "BattlEye"),
        ("EasyAntiCheat/EasyAntiCheat_x64.dll", "Easy Anti-Cheat"),
        ("EasyAntiCheat_EOS/EasyAntiCheat_EOS_Setup.exe", "Easy Anti-Cheat"),
        ("BattlEye/BEClient_x64.dll", "BattlEye"), ("BattlEye/BEService_x64.exe", "BattlEye"),
        ("BEClient_x86.dll", "BattlEye"), ("BattlEye/BEClient_x86.dll", "BattlEye"),
        ("EasyAntiCheat/EasyAntiCheat_x86.dll", "Easy Anti-Cheat") ];

    static string? ModuleProduct(string name) => name.ToLowerInvariant() switch {
        "easyanticheat.dll" or "easyanticheat_x64.dll" or "easyanticheat_x86.dll" or "easyanticheat_eos.dll"
            or "easyanticheat_eos_x64.dll" or "easyanticheat_eos_x86.dll" => "Easy Anti-Cheat",
        "beclient.dll" or "beclient_x64.dll" or "beclient_x86.dll" => "BattlEye", _ => null };

    /// <summary>
    /// Fast zero-I/O in-memory module check suitable for high-frequency lock pulse fast paths.
    /// Scans all supplied modules without silently truncating past 512 entries.
    /// </summary>
    public static bool HasLoadedModule(IEnumerable<ModuleInfo>? modules)
    {
        if (modules == null) return false;
        foreach (var module in modules)
            if (ModuleProduct(Path.GetFileName(module.Name)) != null)
                return true;
        return false;
    }

    public static AntiCheatReport Inspect(string executable, IEnumerable<ModuleInfo>? modules = null, string? moduleError = null)
    {
        var evidence = new List<AntiCheatEvidence>(); var limits = new List<string>();
        var hints = new List<OfflineLaunchHint>();
        if (moduleError != null) limits.Add("进程模块未完整读取：" + moduleError + "；不能把读取失败归因于反作弊。");
        if (modules == null) limits.Add("未检查进程模块；仅检查限定目录。");
        int scannedModules = 0;
        const int MaxModuleScan = 4096;
        bool moduleCapExceeded = false;
        foreach (var module in modules ?? [])
        {
            if (scannedModules >= MaxModuleScan)
            {
                moduleCapExceeded = true;
                break;
            }
            scannedModules++;
            if (ModuleProduct(Path.GetFileName(module.Name)) is {} product)
                evidence.Add(new(product, "进程已加载模块", module.Path));
        }
        if (moduleCapExceeded)
            limits.Add($"进程模块未完整读取：超过 {MaxModuleScan} 个模块上限，已保守升级为不可判定。");
        string[] scopes = [];
        try
        {
            if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable))
                throw new ArgumentException("没有可核对的绝对可执行路径");
            var folder = Path.GetDirectoryName(Path.GetFullPath(executable))!;
            var list = new List<string> { folder };
            // Known executable layouts only, never walk the Steam library or all ancestor folders.
            if (Path.GetFileName(folder).Equals("Game", StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(folder) is { Length: > 0 } gameParent)
                list.Add(gameParent);
            if ((Path.GetFileName(folder).Equals("Win64",StringComparison.OrdinalIgnoreCase) || Path.GetFileName(folder).Equals("Win32",StringComparison.OrdinalIgnoreCase))
                && string.Equals(Path.GetFileName(Path.GetDirectoryName(folder)),"Binaries", StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(Path.GetDirectoryName(folder)) is { Length: > 0 } project)
            {
                list.Add(project);
                if (Path.GetDirectoryName(project) is { Length: > 0 } projectParent)
                    list.Add(projectParent);
            }
            scopes = list.Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
            foreach (var scope in scopes)
            {
                _ = File.GetAttributes(scope); // Unlike File.Exists, permission failures remain visible.
                foreach (var component in Components)
                {
                    var path = Path.Combine(scope, component.Path.Replace('/', Path.DirectorySeparatorChar));
                    try { _ = File.GetAttributes(path); evidence.Add(new(component.Product, "安装目录组件", path)); }
                    catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { limits.Add("无法检查：" + path); }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { limits.Add("目录检查未完成：" + ex.Message); }

        AddDevelopmentHints(executable, scopes, hints);
        if (evidence.Count > 0 && hints.Count == 0)
            limits.Add("尚无此游戏经核对的单机启动方案；应查该游戏官方说明，不套用其它游戏的启动参数或文件替换。");
        limits.Add($"范围：最多 4 个关联目录、每目录 {Components.Length} 个固定路径、最多 {MaxModuleScan} 个已提供模块；未枚举系统服务/驱动，不证明联网状态或绕过成功。");
        var unique = evidence.Distinct().ToArray();
        var level = unique.Any(e => e.Kind == "进程已加载模块") ? AntiCheatEvidenceLevel.LoadedModule
            : unique.Length > 0 ? AntiCheatEvidenceLevel.ComponentsPresent
            : limits.Any(l => l.StartsWith("目录检查未完成") || l.StartsWith("无法检查") || l.StartsWith("进程模块未完整"))
                ? AntiCheatEvidenceLevel.Unavailable : AntiCheatEvidenceLevel.NotObserved;
        return new(level, unique, hints, limits.Distinct().ToArray());
    }
}
