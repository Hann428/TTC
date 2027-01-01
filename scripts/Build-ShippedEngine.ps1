#requires -Version 5.1
param(
    [string]$DotNet = 'dotnet',
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'publish'),
    [string]$OfflineFeed = '',
    [string]$VersionPrefix = '',
    [string]$VersionSuffix = ''
)

$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Choose a new output directory.' }
$root = if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'Directory.Build.props')) {
    $PSScriptRoot
} else { Split-Path -Parent $PSScriptRoot }
. "$root/scripts/installer/ReleaseVersion.ps1"
$release = Get-ReleaseVersion $root $VersionPrefix $VersionSuffix
$project = Join-Path $root 'src/CheatL.GodotProbe/CheatL.GodotProbe.csproj'
$arguments = @('publish',$project,'-c','Release','-o',$OutputDirectory,'--nologo','--disable-build-servers','-m:1',
    '-p:UseSharedCompilation=false','-p:CheatLDevelopmentAdapters=false',
    '-p:TreatWarningsAsErrors=true','-p:DebugType=none') + $release.Arguments
if ($OfflineFeed) {
    $feedPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OfflineFeed)
    if ($feedPath.StartsWith('\\') -or $feedPath -match '[;%\r\n]' -or
        ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($feedPath))).DriveType -eq [IO.DriveType]::Network -or
        -not [IO.Directory]::Exists($feedPath)) { throw 'OfflineFeed must be one existing local directory.' }
    $arguments += "-p:RestoreSources=$feedPath", '-p:NuGetAudit=false'
}
& $DotNet @arguments
if ($LASTEXITCODE) { exit $LASTEXITCODE }
foreach ($name in 'CheatL.Core.dll','CheatL.GodotProbe.dll') {
    $binary = (Resolve-Path -LiteralPath (Join-Path $OutputDirectory $name)).ProviderPath
    if (!(Test-ReleaseBinaryVersion $binary $release)) { throw "Rebuild version mismatch: $name" }
}
exit 0
