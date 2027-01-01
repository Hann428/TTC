// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;
using CheatL.GodotProbe.Unity;
using CheatL.GodotProbe.Unreal;

namespace CheatL.GodotProbe;

internal static class StaticEngineInspection
{
    internal static StaticEngineSummary Inspect(string path)
    {
        var unity = UnityInstallationInspector.Inspect(path);
        var unreal = UnrealInstallationInspector.Inspect(path);
        const int schema = StaticEngineProtocol.Schema;
        if (unity.Backend == UnityInstallationBackend.Ambiguous
            || (unity.Backend != UnityInstallationBackend.Unknown && unreal.IsUnreal))
            return new(schema, StaticEngineKind.Ambiguous);
        if (unity.Backend is UnityInstallationBackend.Mono or UnityInstallationBackend.Il2Cpp)
        {
            var kind = unity.Backend == UnityInstallationBackend.Mono ? StaticEngineKind.UnityMono : StaticEngineKind.UnityIl2Cpp;
            if (unity.Metadata is not { Status: UnityMetadataStatus.Parsed } metadata)
                return new(schema, kind);
            int candidates = UnityStaticCandidateRanker.Rank(metadata, StaticEngineProtocol.CandidateLimit).Count;
            return new(schema, kind, metadata.MetadataVersion, metadata.TypeCount, candidates);
        }
        if (unreal.IsUnreal)
            return new(schema, StaticEngineKind.Unreal, Major: unreal.MajorVersion, Minor: unreal.MinorVersion,
                Patch: unreal.PatchVersion, UsesIoStore: unreal.UsesIoStore,
                VersionConflict: unreal.Status == UnrealInstallationStatus.VersionConflict);
        var dotnet = DotNet.DotNetClrInstallationInspector.Inspect(path);
        if (dotnet.IsDotNet)
        {
            if (dotnet.IsGodot4DotNet)
                return new(schema, StaticEngineKind.Godot4DotNet, Major: dotnet.GodotMajor, Minor: dotnet.GodotMinor, Patch: dotnet.GodotPatch);
            return new(schema, dotnet.RuntimeKind == DotNet.DotNetRuntimeKind.CoreClr
                ? StaticEngineKind.DotNetCoreClr : StaticEngineKind.DotNetFramework);
        }
        return new(schema, StaticEngineKind.Unknown);
    }
}
