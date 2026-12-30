$ErrorActionPreference = "Stop"

Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$assetsDir = Join-Path $root "src\TrayCleaner\Assets"
New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null
$outPath = Join-Path $assetsDir "TrayCleaner.ico"

function New-RoundedRectPath {
    param(
        [float]$x, [float]$y, [float]$w, [float]$h, [float]$r
    )
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    if ($d -gt $w) { $d = $w }
    if ($d -gt $h) { $d = $h }
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Render-IconPng {
    param([int]$size)

    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [float]$size
    $margin = if ($size -le 16) { 0.5 } else { $s * 0.045 }
    $box = $s - 2.0 * $margin
    $radius = $box * 0.24

    # Rounded squircle background with clean blue linear gradient
    $bgPath = New-RoundedRectPath -x $margin -y $margin -w $box -h $box -r $radius
    $rect = New-Object System.Drawing.RectangleF($margin, $margin, $box, $box)
    $topLeft = [System.Drawing.Color]::FromArgb(255, 59, 130, 246)   # #3B82F6
    $botRight = [System.Drawing.Color]::FromArgb(255, 29, 78, 216)   # #1D4ED8
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($rect, $topLeft, $botRight, 45.0)
    $g.FillPath($bgBrush, $bgPath)

    # Subtle inner highlight border on larger icons
    if ($size -ge 24) {
        $borderWidth = [Math]::Max(1.0, $s * 0.018)
        $inset = $margin + $borderWidth * 0.5
        $innerPath = New-RoundedRectPath -x $inset -y $inset -w ($s - 2.0 * $inset) -h ($s - 2.0 * $inset) -r ($radius - $borderWidth * 0.5)
        $hiPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(56, 255, 255, 255), $borderWidth)
        $g.DrawPath($hiPen, $innerPath)
        $hiPen.Dispose()
        $innerPath.Dispose()
    }

    # Minimalist downward-tuck chevron (white, rounded caps/joins)
    $stroke = if ($size -le 16) { [float]2.0 } elseif ($size -le 24) { [float]2.6 } else { $s * 0.092 }
    $chevPen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, $stroke)
    $chevPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $chevPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $chevPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    $p1 = New-Object System.Drawing.PointF(($s * 0.305), ($s * 0.295))
    $p2 = New-Object System.Drawing.PointF(($s * 0.500), ($s * 0.475))
    $p3 = New-Object System.Drawing.PointF(($s * 0.695), ($s * 0.295))
    $g.DrawLines($chevPen, @($p1, $p2, $p3))

    # Minimalist bottom tray dock pill
    $dockX = $s * 0.19
    $dockW = $s * 0.62
    $dockY = if ($size -le 16) { $s * 0.62 } else { $s * 0.61 }
    $dockH = if ($size -le 16) { [Math]::Max(2.5, $s * 0.16) } else { $s * 0.165 }
    $dockR = $dockH * 0.5
    $dockPath = New-RoundedRectPath -x $dockX -y $dockY -w $dockW -h $dockH -r $dockR

    if ($size -le 16) {
        # Razor-sharp solid white pill at 16px
        $dockBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(245, 255, 255, 255))
        $g.FillPath($dockBrush, $dockPath)
        $dockBrush.Dispose()
    } else {
        # Crisp frosted white tray bar with solid white border + subtle tray dots on 32px+
        $dockFill = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(72, 255, 255, 255))
        $g.FillPath($dockFill, $dockPath)
        $dockFill.Dispose()

        $dockStrokeW = [Math]::Max(1.4, $s * 0.036)
        $dockPen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, $dockStrokeW)
        $g.DrawPath($dockPen, $dockPath)
        $dockPen.Dispose()

        if ($size -ge 32) {
            $dotD = $dockH * 0.44
            $dotY = $dockY + ($dockH - $dotD) * 0.5
            $dotBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
            # Two tiny clean tray icons/dots on right side + subtle bar on left
            $dot1X = $dockX + $dockW - $dockH * 0.52 - $dotD * 0.5
            $dot2X = $dot1X - $dotD * 1.45
            $g.FillEllipse($dotBrush, $dot1X, $dotY, $dotD, $dotD)
            $g.FillEllipse($dotBrush, $dot2X, $dotY, $dotD, $dotD)
            $dotBrush.Dispose()
        }
    }

    $dockPath.Dispose()
    $chevPen.Dispose()
    $bgBrush.Dispose()
    $bgPath.Dispose()
    $g.Dispose()

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()
    $ms.Dispose()
    $bmp.Dispose()
    return ,$bytes
}

$sizes = @(16, 24, 32, 48, 64, 256)
$frames = @()
foreach ($sz in $sizes) {
    $frames += ,@{ Size = $sz; Data = (Render-IconPng -size $sz) }
}

$fs = [System.IO.File]::Create($outPath)
$bw = New-Object System.IO.BinaryWriter($fs)

# ICONDIR header
$bw.Write([uint16]0)             # reserved
$bw.Write([uint16]1)             # type: 1 = icon
$bw.Write([uint16]$frames.Count) # count

# Calculate starting offset for image data
$offset = 6 + (16 * $frames.Count)
foreach ($f in $frames) {
    $szByte = if ($f.Size -ge 256) { [byte]0 } else { [byte]$f.Size }
    $bw.Write($szByte)                  # bWidth
    $bw.Write($szByte)                  # bHeight
    $bw.Write([byte]0)                  # bColorCount
    $bw.Write([byte]0)                  # bReserved
    $bw.Write([uint16]1)                # wPlanes
    $bw.Write([uint16]32)               # wBitCount
    $bw.Write([uint32]$f.Data.Length)   # dwBytesInRes
    $bw.Write([uint32]$offset)          # dwImageOffset
    $offset += $f.Data.Length
}

foreach ($f in $frames) {
    $bw.Write($f.Data)
}

$bw.Flush()
$bw.Dispose()
$fs.Dispose()

$fi = Get-Item $outPath
Write-Host "Generated ICO: $($fi.FullName) ($($fi.Length) bytes, $($frames.Count) frames)" -ForegroundColor Green
