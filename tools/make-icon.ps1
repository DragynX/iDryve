<#
.SYNOPSIS
  Draws the DiD icon (white "P:\" on a blue rounded square) and writes a multi-size .ico.
.DESCRIPTION
  Sizes 16-64 are stored as 32-bit DIBs and 256 as PNG, the layout every Windows icon reader accepts.
  This is the fixed icon for the exe, shortcut and installer. The tray icon is drawn at run time by
  DriveIcon.cs with the same design and the letter in use; keep the two in step.
  With -PreviewDir it also writes icon-256.png and icon-small-x8.png (16/20/24/32 read back from the
  .ico, enlarged 8x on dark and light taskbar colours).
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-icon.ps1
#>
param(
    [string]$Text = 'P:\',
    [string]$OutFile = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Assets\DiD.ico'),
    [string]$PreviewDir = ''
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$Sizes = 16, 20, 24, 32, 40, 48, 64, 256
$Background = [System.Drawing.Color]::FromArgb(255, 0, 95, 184)
$Foreground = [System.Drawing.Color]::White

function New-TextPath([string]$value) {
    # Glyphs are placed one by one with a tight gap so the text fills as much of a 16 px icon as possible.
    $family = New-Object System.Drawing.FontFamily('Segoe UI')
    $format = [System.Drawing.StringFormat]::GenericTypographic
    $em = [single]100
    $gap = $em * 0.06
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $x = 0.0
    foreach ($ch in $value.ToCharArray()) {
        $glyph = New-Object System.Drawing.Drawing2D.GraphicsPath
        $glyph.AddString([string]$ch, $family, [int][System.Drawing.FontStyle]::Bold, $em,
            (New-Object System.Drawing.PointF(0, 0)), $format)
        $bounds = $glyph.GetBounds()
        $move = New-Object System.Drawing.Drawing2D.Matrix
        $move.Translate($x - $bounds.X, 0)
        $glyph.Transform($move)
        $path.AddPath($glyph, $false)
        $x += $bounds.Width + $gap
        $move.Dispose()
        $glyph.Dispose()
    }
    $family.Dispose()
    $path
}

function New-RoundedRect([single]$size, [single]$radius) {
    $d = $radius * 2
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.AddArc(0, 0, $d, $d, 180, 90)
    $p.AddArc($size - $d, 0, $d, $d, 270, 90)
    $p.AddArc($size - $d, $size - $d, $d, $d, 0, 90)
    $p.AddArc(0, $size - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    $p
}

function New-IconBitmap([int]$size, $textPath) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $square = New-RoundedRect $size ([Math]::Max(2.0, $size * 0.2))
    $back = New-Object System.Drawing.SolidBrush($Background)
    $g.FillPath($back, $square)

    # Scale the text to fit inside a small margin, keeping its proportions, and centre it.
    $pad = [Math]::Max(1.0, $size * 0.07)
    $box = $size - 2 * $pad
    $b = $textPath.GetBounds()
    # The height cap (same as DriveIcon.cs) stops narrow letters such as I:\ growing taller than P:\.
    $scale = [Math]::Min($box / $b.Width, $box * 0.6 / $b.Height)
    $fit = New-Object System.Drawing.Drawing2D.Matrix
    $fit.Translate(($size - $b.Width * $scale) / 2, ($size - $b.Height * $scale) / 2)
    $fit.Scale($scale, $scale)
    $fit.Translate(-$b.X, -$b.Y)
    $glyphs = $textPath.Clone()
    $glyphs.Transform($fit)
    $fore = New-Object System.Drawing.SolidBrush($Foreground)
    $g.FillPath($fore, $glyphs)

    $fore.Dispose(); $glyphs.Dispose(); $fit.Dispose(); $back.Dispose(); $square.Dispose(); $g.Dispose()
    $bmp
}

function Get-PngBytes([System.Drawing.Bitmap]$bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    # The comma stops PowerShell unrolling the byte[] into an object[].
    return , $ms.ToArray()
}

function Get-DibBytes([System.Drawing.Bitmap]$bmp) {
    $w = $bmp.Width
    $h = $bmp.Height
    $rect = New-Object System.Drawing.Rectangle(0, 0, $w, $h)
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly,
        [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $stride = $data.Stride
    $pixels = New-Object byte[] ($stride * $h)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $pixels, 0, $pixels.Length)
    $bmp.UnlockBits($data)

    $maskStride = [int]([Math]::Floor(($w + 31) / 32) * 4)
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($ms)
    # BITMAPINFOHEADER. The height is doubled because the AND mask follows the colour rows.
    $bw.Write([int]40); $bw.Write([int]$w); $bw.Write([int]($h * 2))
    $bw.Write([int16]1); $bw.Write([int16]32); $bw.Write([int]0)
    $bw.Write([int]($w * 4 * $h + $maskStride * $h))
    $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0)
    # Colour rows, bottom-up, BGRA with straight alpha.
    for ($y = $h - 1; $y -ge 0; $y--) { $bw.Write($pixels, $y * $stride, $w * 4) }
    # AND mask, bottom-up: 1 = transparent, for readers that ignore alpha.
    $mask = New-Object byte[] $maskStride
    for ($y = $h - 1; $y -ge 0; $y--) {
        [Array]::Clear($mask, 0, $mask.Length)
        for ($x = 0; $x -lt $w; $x++) {
            if ($pixels[$y * $stride + $x * 4 + 3] -eq 0) {
                $mask[$x -shr 3] = [byte]($mask[$x -shr 3] -bor (0x80 -shr ($x -band 7)))
            }
        }
        $bw.Write($mask)
    }
    $bw.Flush()
    return , $ms.ToArray()
}

$textPath = New-TextPath $Text

$frames = @()
foreach ($s in $Sizes) {
    $bmp = New-IconBitmap $s $textPath
    if ($s -ge 256) { $bytes = Get-PngBytes $bmp } else { $bytes = Get-DibBytes $bmp }
    $bmp.Dispose()
    $frames += [pscustomobject]@{ Size = $s; Bytes = $bytes }
}

# ICONDIR, then one 16-byte ICONDIRENTRY per frame, then the frame data.
$out = New-Object System.IO.MemoryStream
$iw = New-Object System.IO.BinaryWriter($out)
$iw.Write([uint16]0); $iw.Write([uint16]1); $iw.Write([uint16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($f in $frames) {
    $dim = if ($f.Size -ge 256) { 0 } else { $f.Size }
    $iw.Write([byte]$dim); $iw.Write([byte]$dim); $iw.Write([byte]0); $iw.Write([byte]0)
    $iw.Write([uint16]1); $iw.Write([uint16]32)
    $iw.Write([uint32]$f.Bytes.Length); $iw.Write([uint32]$offset)
    $offset += $f.Bytes.Length
}
foreach ($f in $frames) { $iw.Write($f.Bytes) }
$iw.Flush()
[System.IO.File]::WriteAllBytes($OutFile, $out.ToArray())
Write-Host "Wrote $OutFile ($($out.Length) bytes, sizes $($Sizes -join ', '))"

if ($PreviewDir) {
    New-Item -ItemType Directory -Force -Path $PreviewDir | Out-Null

    $big = New-IconBitmap 256 $textPath
    $big.Save((Join-Path $PreviewDir 'icon-256.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    $big.Dispose()

    # Small sizes are read back from the .ico, which also proves the file parses.
    $zoom = 8
    $small = 16, 20, 24, 32
    $cell = 32 * $zoom + 16
    $sheet = New-Object System.Drawing.Bitmap(($cell * $small.Count), ($cell * 2))
    $g = [System.Drawing.Graphics]::FromImage($sheet)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::NearestNeighbor
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::Half
    $backs = [System.Drawing.Color]::FromArgb(32, 32, 32), [System.Drawing.Color]::FromArgb(243, 243, 243)
    for ($row = 0; $row -lt 2; $row++) {
        $brush = New-Object System.Drawing.SolidBrush($backs[$row])
        $g.FillRectangle($brush, 0, $row * $cell, $sheet.Width, $cell)
        $brush.Dispose()
        for ($i = 0; $i -lt $small.Count; $i++) {
            $s = $small[$i]
            $icon = New-Object System.Drawing.Icon($OutFile, $s, $s)
            if ($row -eq 0) { Write-Host "Read back ${s}px frame: $($icon.Width)x$($icon.Height)" }
            $frame = $icon.ToBitmap()
            $g.DrawImage($frame, $i * $cell + 8, $row * $cell + 8, $s * $zoom, $s * $zoom)
            $frame.Dispose()
            $icon.Dispose()
        }
    }
    $g.Dispose()
    $sheet.Save((Join-Path $PreviewDir 'icon-small-x8.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    $sheet.Dispose()
    Write-Host "Previews in $PreviewDir"
}
