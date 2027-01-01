// SPDX-License-Identifier: GPL-3.0-or-later
namespace CheatL.GodotProbe.Unity;

public enum UnityInstallationBackend
{
    Unknown,
    Mono,
    Il2Cpp,
    Ambiguous,
}

public sealed record UnityInstallationSummary(UnityInstallationBackend Backend, string Diagnostic,
    string? MetadataPath = null, UnityMetadataSummary? Metadata = null);

public static class UnityInstallationInspector
{
    public static UnityInstallationSummary Inspect(string executablePath)
    {
        try
        {
            string exe = UnityStaticMetadata.LocalFullPath(executablePath);
            if (!Path.GetExtension(exe).Equals(".exe", StringComparison.OrdinalIgnoreCase) || !UnityStaticMetadata.IsExistingPlainFile(exe))
                return new(UnityInstallationBackend.Unknown, "指定路径没有可核对的本地 .exe 文件。");
            string directory = Path.GetDirectoryName(exe)!;
            string dataDirectory = Path.Combine(directory, Path.GetFileNameWithoutExtension(exe) + "_Data");
            if (!Directory.Exists(dataDirectory))
            {
                try
                {
                    if (Directory.GetDirectories(directory, "*_Data") is [var uniqueData])
                        dataDirectory = uniqueData;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            string managed = Path.Combine(dataDirectory, "Managed", "Assembly-CSharp.dll");
            string il2CppMetadata = Path.Combine(dataDirectory, "il2cpp_data", "Metadata", "global-metadata.dat");
            bool hasManaged = UnityStaticMetadata.IsExistingPlainFile(managed);
            bool hasMetadata = UnityStaticMetadata.IsExistingPlainFile(il2CppMetadata);
            bool hasGameAssembly = UnityStaticMetadata.IsExistingPlainFile(Path.Combine(directory, "GameAssembly.dll"));

            if (hasManaged && hasMetadata && hasGameAssembly)
                return new(UnityInstallationBackend.Ambiguous, "同一安装路径具备两种后端标志，未选择元数据来源。");
            if (hasMetadata && hasGameAssembly)
            {
                var metadata = UnityIl2CppMetadataReader.Read(il2CppMetadata);
                return new(UnityInstallationBackend.Il2Cpp, "已找到 IL2CPP 安装目录标志。" + metadata.Diagnostic,
                    il2CppMetadata, metadata);
            }
            if (hasManaged)
            {
                var metadata = UnityMonoAssemblyInspector.Inspect(managed);
                return new(UnityInstallationBackend.Mono, "已找到 Mono 安装目录标志。" + metadata.Diagnostic, managed, metadata);
            }
            return new(UnityInstallationBackend.Unknown, hasGameAssembly || hasMetadata
                ? "IL2CPP 目录标志不完整，需要 GameAssembly.dll 和 global-metadata.dat。"
                : "没有找到约定路径的 Unity 静态元数据。");
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or UnauthorizedAccessException or IOException)
        {
            return new(UnityInstallationBackend.Unknown, "无法核对指定的本地安装路径。");
        }
    }
}
