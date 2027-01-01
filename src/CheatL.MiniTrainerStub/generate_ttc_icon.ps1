$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

# TTC official icon (v112 Uruguay deep crystal-amethyst ">_" + precious-metal platinum silver-white "TTC", 2026-12-09).
# Reproducibly packages src/CheatL.MiniTrainerStub/ttc_master.png into a borderless rounded 8-size PNG-ICO (16-256px).

$worktree   = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$masterPng  = Join-Path $PSScriptRoot 'ttc_master.png'
$stubIco    = Join-Path $PSScriptRoot 'ttc.ico'
$desktopIco = Join-Path $worktree 'src\CheatL.Desktop\Assets\ttc.ico'

if (-not (Test-Path $masterPng)) {
    throw "Missing master icon artwork: $masterPng"
}

function RR([double]$x, [double]$y, [double]$w, [double]$h, [double]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [Math]::Min($r * 2, [Math]::Min($w, $h))
    if ($d -lt 0.5) {
        $p.AddRectangle((New-Object System.Drawing.RectangleF([single]$x, [single]$y, [single]$w, [single]$h)))
        return $p
    }
    $p.AddArc([single]$x, [single]$y, [single]$d, [single]$d, 180, 90)
    $p.AddArc([single]($x + $w - $d), [single]$y, [single]$d, [single]$d, 270, 90)
    $p.AddArc([single]($x + $w - $d), [single]($y + $h - $d), [single]$d, [single]$d, 0, 90)
    $p.AddArc([single]$x, [single]($y + $h - $d), [single]$d, [single]$d, 90, 90)
    $p.CloseFigure()
    return $p
}

$srcImg = [System.Drawing.Image]::FromFile($masterPng)
try {
    function Render-RoundedTile([int]$size) {
        $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = 'AntiAlias'
        $g.InterpolationMode = 'HighQualityBicubic'
        $g.PixelOffsetMode = 'HighQuality'
        $g.Clear([System.Drawing.Color]::Transparent)
        $pad = [Math]::Round($size * 0.03)
        $inner = $size - 2 * $pad
        $clip = RR $pad $pad $inner $inner ($inner * 0.20)
        $g.SetClip($clip)
        $g.DrawImage($srcImg, [single]$pad, [single]$pad, [single]$inner, [single]$inner)
        $g.ResetClip()
        $clip.Dispose()
        $g.Dispose()
        return $bmp
    }

    $sizes = @(16, 20, 24, 32, 40, 48, 64, 256)
    $blobs = @()
    foreach ($sz in $sizes) {
        $bmp = Render-RoundedTile $sz
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        $blobs += ,@($sz, $ms.ToArray())
        $ms.Dispose()
    }

    $out = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($out)
    $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$blobs.Count)
    $offset = 6 + 16 * $blobs.Count
    foreach ($e in $blobs) {
        $dim = if ($e[0] -ge 256) { [byte]0 } else { [byte]$e[0] }
        $bw.Write($dim); $bw.Write($dim); $bw.Write([byte]0); $bw.Write([byte]0)
        $bw.Write([uint16]1); $bw.Write([uint16]32)
        $bw.Write([uint32]$e[1].Length); $bw.Write([uint32]$offset)
        $offset += $e[1].Length
    }
    foreach ($e in $blobs) { $bw.Write([byte[]]$e[1]) }
    $bw.Flush()
    [System.IO.File]::WriteAllBytes($stubIco, $out.ToArray())
    Copy-Item $stubIco $desktopIco -Force
    $bw.Dispose(); $out.Dispose()
}
finally {
    $srcImg.Dispose()
}

Write-Host ("GENERATED v112 Uruguay deep crystal-amethyst + platinum silver-white >_TTC ttc.ico ({0:N0} bytes)" -f (Get-Item $stubIco).Length)
