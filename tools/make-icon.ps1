# Génère le logo FenixLink (.png + .ico multi-tailles).
# Usage : powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
#
# DA « Relais » : deux écrans qui se chevauchent (PC de jeu devant, PC de stream derrière),
# la zone partagée en orange. Deux couleurs à plat. Grille de 256 unités, rendu à 1024 px puis réduit.
param(
    [string]$OutDir = (Join-Path $PSScriptRoot "..\src\FenixLink\Assets"),
    [switch]$PreviewOnly
)

Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force $OutDir | Out-Null

$Orange = [System.Drawing.Color]::FromArgb(255, 255, 92, 40)    # #FF5C28
$Chalk  = [System.Drawing.Color]::FromArgb(255, 244, 241, 236)  # #F4F1EC
$Tile   = [System.Drawing.Color]::FromArgb(255, 22, 22, 27)     # #16161B

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-Master([float]$stroke) {
    $bmp = New-Object System.Drawing.Bitmap 1024, 1024, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.ScaleTransform(4, 4)

    $g.FillPath((New-Object System.Drawing.SolidBrush $Tile), (New-RoundRect 0 0 256 256 56))

    # Marque réduite à 72 % autour du centre de la tuile.
    $g.TranslateTransform(128, 128); $g.ScaleTransform(0.72, 0.72); $g.TranslateTransform(-128, -128)
    $g.FillRectangle((New-Object System.Drawing.SolidBrush $Orange), 92, 92, 72, 72)
    $pen = New-Object System.Drawing.Pen $Chalk, $stroke
    $g.DrawPath($pen, (New-RoundRect 92 44 120 120 24))
    $g.DrawPath($pen, (New-RoundRect 44 92 120 120 24))

    $g.Dispose()
    return $bmp
}

function Resize($src, [int]$size) {
    $out = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($out)
    $g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'; $g.SmoothingMode = 'AntiAlias'
    $g.DrawImage($src, 0, 0, $size, $size)
    $g.Dispose()
    return $out
}

# Trait plus épais pour les petites tailles, pour qu'il ne disparaisse pas.
$small = New-Master 28
$large = New-Master 22

if ($PreviewOnly) {
    $large.Save((Join-Path $OutDir "preview-1024.png"), [System.Drawing.Imaging.ImageFormat]::Png)
    foreach ($s in 16, 32, 48) { $b = Resize $small $s; $b.Save((Join-Path $OutDir "preview-$s.png"), [System.Drawing.Imaging.ImageFormat]::Png); $b.Dispose() }
    $small.Dispose(); $large.Dispose()
    return
}

function To-IcoDib([System.Drawing.Bitmap]$bmp) {
    $w = $bmp.Width; $h = $bmp.Height
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter $ms
    $maskStride = [int]([Math]::Ceiling($w / 32.0) * 4)
    $xorSize = $w * $h * 4
    $andSize = $maskStride * $h
    # BITMAPINFOHEADER (40 octets), hauteur doublée (XOR + AND)
    $bw.Write([UInt32]40); $bw.Write([Int32]$w); $bw.Write([Int32]($h * 2))
    $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]0)
    $bw.Write([UInt32]($xorSize + $andSize))
    $bw.Write([Int32]0); $bw.Write([Int32]0); $bw.Write([UInt32]0); $bw.Write([UInt32]0)
    # Pixels BGRA bottom-up
    for ($y = $h - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $w; $x++) {
            $c = $bmp.GetPixel($x, $y)
            $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A)
        }
    }
    # Masque AND (1 = transparent)
    $mask = New-Object byte[] $andSize
    for ($y = $h - 1; $y -ge 0; $y--) {
        $row = ($h - 1 - $y) * $maskStride
        for ($x = 0; $x -lt $w; $x++) {
            if ($bmp.GetPixel($x, $y).A -eq 0) {
                $mask[$row + ($x -shr 3)] = $mask[$row + ($x -shr 3)] -bor (0x80 -shr ($x -band 7))
            }
        }
    }
    $bw.Write($mask)
    $bw.Flush()
    return ,$ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$entries = @()
foreach ($s in $sizes) {
    $b = Resize ($(if ($s -le 48) { $small } else { $large })) $s
    if ($s -eq 256) { $b.Save((Join-Path $OutDir "fenixlink.png"), [System.Drawing.Imaging.ImageFormat]::Png) }
    if ($s -le 64) {
        $entries += , (To-IcoDib $b)
    } else {
        $ms = New-Object System.IO.MemoryStream
        $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $entries += , $ms.ToArray()
    }
    $b.Dispose()
}
$small.Dispose(); $large.Dispose()

$fs = [System.IO.File]::Create((Join-Path $OutDir "fenixlink.ico"))
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $d = $entries[$i]
    $dim = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]$d.Length); $w.Write([UInt32]$offset)
    $offset += $d.Length
}
foreach ($d in $entries) { $w.Write($d) }
$w.Close()
Write-Host "Icones generees dans $OutDir"
