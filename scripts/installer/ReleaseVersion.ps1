#requires -Version 5.1
# Only read the trusted checkout's version source. Never evaluate MSBuild from a candidate.
function Get-ReleaseVersion {
    param([string]$Root, [string]$VersionPrefix, [string]$VersionSuffix)
    $props = [xml][IO.File]::ReadAllText((Join-Path $Root 'Directory.Build.props'))
    if (!$VersionPrefix) {
        $VersionPrefix = $props.SelectSingleNode('/Project/PropertyGroup/VersionPrefix').InnerText
        if (!$VersionSuffix) { $VersionSuffix = $props.SelectSingleNode('/Project/PropertyGroup/VersionSuffix').InnerText }
    }
    $id = '(0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)'
    if ($VersionPrefix -cnotmatch '^(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2}\z' -or
        ($VersionPrefix.Split('.') | Where-Object { [int]$_ -gt 65534 }) -or
        ($VersionSuffix -and ($VersionSuffix.Length -gt 80 -or $VersionSuffix -cnotmatch ("^$id(\.$id)*\z")))) {
        throw 'Invalid release version. Use three numeric components and an optional SemVer prerelease.'
    }
    $version = $VersionPrefix
    if ($VersionSuffix) { $version += "-$VersionSuffix" }
    [pscustomobject]@{
        Prefix = $VersionPrefix
        Suffix = $VersionSuffix
        Product = $version
        File = "$VersionPrefix.0"
        Arguments = @("-p:VersionPrefix=$VersionPrefix", "-p:VersionSuffix=$VersionSuffix",
            "-p:Version=$version", "-p:FileVersion=$VersionPrefix.0", '-p:AssemblyVersion=1.0.0.0',
            '-p:IncludeSourceRevisionInInformationalVersion=false')
    }
}

function Get-PinnedVersionProps([string]$Root, $Release) {
    $xml = [xml][IO.File]::ReadAllText((Join-Path $Root 'Directory.Build.props'))
    $xml.SelectSingleNode('/Project/PropertyGroup/VersionPrefix').InnerText = $Release.Prefix
    $xml.SelectSingleNode('/Project/PropertyGroup/VersionSuffix').InnerText = $Release.Suffix
    return $xml.OuterXml
}

function Test-ReleaseBinaryVersion([string]$Path, $Release) {
    $v = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    return ($v.ProductVersion -ceq $Release.Product -and $v.FileVersion -ceq $Release.File)
}
