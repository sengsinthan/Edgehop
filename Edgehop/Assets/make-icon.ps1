<#
.SYNOPSIS
    Writes Edgehop.ico (exe, window, shortcut and installer icon) next to this script.

.DESCRIPTION
    Draws the tray icon's picture (UI\TrayIcon.cs, CreateIcon: two overlapping screens on a 32-unit grid)
    in the primary blue, at each size Windows asks for. Run it again after changing that drawing:
        powershell -ExecutionPolicy Bypass -File Edgehop\Assets\make-icon.ps1
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$color = [System.Drawing.Color]::FromArgb(0x19, 0x76, 0xD2) # primary blue, as TrayState.Remote
$output = Join-Path $PSScriptRoot 'Edgehop.ico'

function New-IconBitmap([int]$size) {
    $bitmap = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $fill = New-Object System.Drawing.SolidBrush($color)
    $screen = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $outline = New-Object System.Drawing.Pen($color, 3)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.Clear([System.Drawing.Color]::Transparent)
        $g.ScaleTransform($size / 32.0, $size / 32.0)

        # Same shapes as TrayIcon.CreateIcon: back screen (top left), front screen (bottom right) with its stand.
        $g.FillRectangle($fill, 1, 3, 19, 14)
        $g.FillRectangle($screen, 4, 6, 13, 8)
        $g.FillRectangle($fill, 10, 12, 21, 15)
        $g.FillRectangle($screen, 13, 15, 15, 9)
        $g.FillRectangle($fill, 18, 27, 5, 3)
        $g.DrawLine($outline, 14, 30.5, 27, 30.5)
    }
    finally {
        $outline.Dispose(); $screen.Dispose(); $fill.Dispose(); $g.Dispose()
    }
    return $bitmap
}

# An icon image in the classic format: BITMAPINFOHEADER, 32-bit BGRA rows bottom-up, then the 1-bit AND mask.
function Get-DibBytes([System.Drawing.Bitmap]$bitmap) {
    $w = $bitmap.Width
    $h = $bitmap.Height
    $data = $bitmap.LockBits((New-Object System.Drawing.Rectangle(0, 0, $w, $h)),
        [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $stride = $data.Stride
    $pixels = New-Object byte[] ($stride * $h)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $pixels, 0, $pixels.Length)
    $bitmap.UnlockBits($data)

    $maskStride = [int][Math]::Floor(($w + 31) / 32) * 4
    $mask = New-Object byte[] ($maskStride * $h)
    for ($y = 0; $y -lt $h; $y++) {
        $row = $h - 1 - $y
        for ($x = 0; $x -lt $w; $x++) {
            if ($pixels[$y * $stride + $x * 4 + 3] -eq 0) {
                $i = $row * $maskStride + ($x -shr 3)
                $mask[$i] = $mask[$i] -bor (0x80 -shr ($x -band 7))
            }
        }
    }

    $stream = New-Object System.IO.MemoryStream
    $writer = New-Object System.IO.BinaryWriter($stream)
    $writer.Write([int]40); $writer.Write([int]$w); $writer.Write([int]($h * 2)) # height covers image + mask
    $writer.Write([int16]1); $writer.Write([int16]32); $writer.Write([int]0)
    $writer.Write([int]($w * $h * 4 + $mask.Length))
    $writer.Write([int]0); $writer.Write([int]0); $writer.Write([int]0); $writer.Write([int]0)
    for ($y = $h - 1; $y -ge 0; $y--) { $writer.Write($pixels, $y * $stride, $w * 4) }
    $writer.Write($mask)
    $writer.Flush()
    return , $stream.ToArray()
}

$images = New-Object 'System.Collections.Generic.List[byte[]]'
foreach ($size in $sizes) {
    $bitmap = New-IconBitmap $size
    try {
        if ($size -ge 256) {
            $png = New-Object System.IO.MemoryStream # 256 px is stored as PNG, as Windows expects
            $bitmap.Save($png, [System.Drawing.Imaging.ImageFormat]::Png)
            $images.Add($png.ToArray())
        }
        else {
            $images.Add((Get-DibBytes $bitmap))
        }
    }
    finally {
        $bitmap.Dispose()
    }
}

# ICONDIR, one ICONDIRENTRY per size, then the images.
$file = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter($file)
$writer.Write([int16]0); $writer.Write([int16]1); $writer.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $size = $sizes[$i]
    $writer.Write([byte]($size % 256)) # 0 means 256
    $writer.Write([byte]($size % 256))
    $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([int16]1); $writer.Write([int16]32)
    $writer.Write([int]$images[$i].Length); $writer.Write([int]$offset)
    $offset += $images[$i].Length
}
foreach ($image in $images) { $writer.Write($image) }
$writer.Flush()
[System.IO.File]::WriteAllBytes($output, $file.ToArray())
Write-Host "Wrote $output ($($sizes -join ', ') px)"
