$ErrorActionPreference = 'Stop'
$worktree = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$src = Join-Path $PSScriptRoot 'mini_trainer_stub.cpp'
$rcFile = Join-Path $PSScriptRoot 'mini_trainer_stub.rc'
$resFile = Join-Path $PSScriptRoot 'mini_trainer_stub.res'
$outDir = Join-Path $worktree 'src\CheatL.Core\Resources'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$outExe = Join-Path $outDir 'CheatL.MiniTrainerStub.exe'
$objFile = Join-Path $PSScriptRoot 'mini_trainer_stub.obj'
$vcvarsCandidates = @(
    $env:VCVARS64,
    (Join-Path $worktree '.tools\vsbuildtools\VC\Auxiliary\Build\vcvars64.bat'),
    'C:\Program Files\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat',
    'C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat',
    'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat'
) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
$vcvars = $vcvarsCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $vcvars) { throw 'Missing vcvars64.bat. Set VCVARS64 env var or install Visual Studio C++ Build Tools.' }

$cmd = "call `"$vcvars`" && rc.exe /nologo /fo `"$resFile`" `"$rcFile`" && cl.exe /nologo /std:c++17 /utf-8 /O2 /MT /EHsc /W4 /WX /DNOMINMAX `"$src`" /Fo`"$objFile`" /Fe`"$outExe`" /link /SUBSYSTEM:WINDOWS `"$resFile`" user32.lib gdi32.lib gdiplus.lib dwmapi.lib comctl32.lib shell32.lib"
cmd.exe /c $cmd
if ($LASTEXITCODE -ne 0) { throw "MSVC compile failed with exit code $LASTEXITCODE" }
if (Test-Path $objFile) { Remove-Item $objFile -Force }
if (Test-Path $resFile) { Remove-Item $resFile -Force }
$item = Get-Item $outExe
Write-Host ("BUILT {0} ({1:N0} bytes / {2:F1} KiB)" -f $item.FullName, $item.Length, ($item.Length / 1024.0))
