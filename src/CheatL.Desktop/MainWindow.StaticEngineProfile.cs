using System.Globalization;
using System.IO;
using System.Windows;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    IMemorySource? staticEngineSource;
    StaticEngineSummary? staticEngineSummary;
    CancellationTokenSource? staticEngineCancellation;
    Task? staticEngineInspection;

    StaticEngineSummary? CurrentStaticEngine => !closing && scanner?.Memory is { } source
        && ReferenceEquals(staticEngineSource, source) ? staticEngineSummary : null;

    void ObserveStaticEngineProfile(IMemorySource? source,
        Func<string, CancellationToken, Task<StaticEngineSummary?>>? inspect = null)
    {
        if (ReferenceEquals(staticEngineSource, source)) return;
        ClearStaticEngineProfile();
        if (source == null) return;
        staticEngineSource = source;
        ProfileStaticEngine.Text = "引擎静态识别：正在核对本机文件";
        ProfileStaticEngine.Visibility = Visibility.Visible;
        var cancellation = new CancellationTokenSource();
        staticEngineCancellation = cancellation;
        staticEngineInspection = LoadStaticEngineProfile(source, cancellation, inspect ?? StaticEngineProbeClient.InspectAsync);
    }

    void ClearStaticEngineProfile()
    {
        staticEngineCancellation?.Cancel();
        staticEngineCancellation = null;
        staticEngineInspection = null;
        staticEngineSource = null;
        staticEngineSummary = null;
        ProfileStaticEngine.Text = "";
        ProfileStaticEngine.Visibility = Visibility.Collapsed;
    }

    async Task ReleaseStaticEngineProfile()
    {
        var pending = staticEngineInspection;
        ClearStaticEngineProfile();
        if (pending != null) await pending;
    }

    async Task LoadStaticEngineProfile(IMemorySource source, CancellationTokenSource cancellation,
        Func<string, CancellationToken, Task<StaticEngineSummary?>> inspect)
    {
        try
        {
            string path = source.ExecutablePath;
            var result = await Task.Run(() => inspect(path, cancellation.Token), cancellation.Token);
            Publish(result);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or System.Security.SecurityException)
        {
            Publish(null);
        }
        finally
        {
            if (ReferenceEquals(staticEngineCancellation, cancellation))
                staticEngineCancellation = null;
            cancellation.Dispose();
        }

        void Publish(StaticEngineSummary? value)
        {
            if (closing || cancellation.IsCancellationRequested || !ReferenceEquals(scanner?.Memory, source)
                || !ReferenceEquals(staticEngineCancellation, cancellation)) return;
            staticEngineSummary = value;
            ProfileStaticEngine.Text = FormatStaticEngine(value);
        }
    }

    static string FormatStaticEngine(StaticEngineSummary? value)
    {
        const string prefix = "引擎静态识别：";
        if (value == null) return prefix + "暂不可用";
        switch (value.Kind)
        {
            case StaticEngineKind.Ambiguous:
                return prefix + "安装证据冲突，暂停归类";
            case StaticEngineKind.UnityMono:
            case StaticEngineKind.UnityIl2Cpp:
                string engine = value.Kind == StaticEngineKind.UnityMono ? "Unity Mono (Assembly-CSharp)"
                    : value.MetadataVersion is int meta ? FormattableString.Invariant($"Unity IL2CPP (metadata v{meta})")
                    : "Unity IL2CPP";
                return prefix + engine + (value.TypeCount is int types && value.CandidateCount is int count
                    ? FormattableString.Invariant($" · 类型 {types} · 候选 {count}（上限 {StaticEngineProtocol.CandidateLimit}）")
                    : " · 元数据未核对");
            case StaticEngineKind.Unreal:
                string version = value.Major is int major && value.Minor is int minor
                    ? FormattableString.Invariant($" {major}.{minor}") +
                        (value.Patch is int patch ? "." + patch.ToString(CultureInfo.InvariantCulture) : "（补丁版本未知）")
                    : value.VersionConflict ? "（版本证据冲突）" : "（版本未知）";
                return prefix + "Unreal Engine" + version + (value.UsesIoStore ? " (IoStore)" : "");
            case StaticEngineKind.Godot4DotNet:
                string gdVer = value.Major is int gdMaj && value.Minor is int gdMin
                    ? FormattableString.Invariant($" {gdMaj}.{gdMin}") +
                        (value.Patch is int gdPatch ? "." + gdPatch.ToString(CultureInfo.InvariantCulture) : "")
                    : " 4";
                return prefix + "Godot" + gdVer + " (.NET / C#)";
            case StaticEngineKind.DotNetCoreClr:
                return prefix + ".NET Runtime (CoreCLR)";
            case StaticEngineKind.DotNetFramework:
                return prefix + ".NET Framework";
            default:
                return prefix + "未发现匹配的 Unity、Unreal 或 .NET 安装证据";
        }
    }
}
