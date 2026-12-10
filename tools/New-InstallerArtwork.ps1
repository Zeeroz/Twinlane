# Génère les visuels haute densité (clair + sombre) pour l'installateur Twinlane (Inno Setup 6.7).
# Usage : powershell -ExecutionPolicy Bypass -File tools\New-InstallerArtwork.ps1
param(
    [string]$OutDir = (Join-Path $PSScriptRoot "..\installer\assets")
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force $OutDir | Out-Null

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Draw-TwinlaneMark($g, [float]$cx, [float]$cy, [float]$size, [System.Drawing.Color]$strokeColor) {
    $scale = $size / 20.0
    $ox = $cx - $size / 2.0
    $oy = $cy - $size / 2.0

    $orange = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 255, 92, 40)) # #FF5C28
    $pen = New-Object System.Drawing.Pen $strokeColor, ([float](1.9 * $scale))

    $r1 = New-RoundRect ($ox + 7.0 * $scale) ($oy + 2.0 * $scale) (11.0 * $scale) (11.0 * $scale) (2.8 * $scale)
    $r2 = New-RoundRect ($ox + 2.0 * $scale) ($oy + 7.0 * $scale) (11.0 * $scale) (11.0 * $scale) (2.8 * $scale)
    $mid = New-RoundRect ($ox + 7.3 * $scale) ($oy + 7.3 * $scale) (5.4 * $scale) (5.4 * $scale) (1.1 * $scale)

    $g.FillPath($orange, $mid)
    $g.DrawPath($pen, $r1)
    $g.DrawPath($pen, $r2)

    $orange.Dispose(); $pen.Dispose(); $r1.Dispose(); $r2.Dispose(); $mid.Dispose()
}

function New-WelcomeImage([string]$path, [bool]$dark) {
    # 328x628 (2x de 164x314) pour un rendu net en 100-200 % DPI
    $w = 328; $h = 628
    $bmp = New-Object System.Drawing.Bitmap $w, $h, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.TextRenderingHint = 'AntiAliasGridFit'

    $bgColor     = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#18181B') } else { [System.Drawing.ColorTranslator]::FromHtml('#EBEBEF') }
    $borderColor = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#2E2E34') } else { [System.Drawing.ColorTranslator]::FromHtml('#D8D8DF') }
    $tileBg      = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#232328') } else { [System.Drawing.ColorTranslator]::FromHtml('#FFFFFF') }
    $tileBorder  = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#34343B') } else { [System.Drawing.ColorTranslator]::FromHtml('#DCDCE2') }
    $textPrimary = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#FFFFFF') } else { [System.Drawing.ColorTranslator]::FromHtml('#1A1A1A') }
    $textMuted   = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#A0A0A8') } else { [System.Drawing.ColorTranslator]::FromHtml('#5A5A64') }
    $accent      = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#FF6A3D') } else { [System.Drawing.ColorTranslator]::FromHtml('#C93D0C') }

    $g.Clear($bgColor)

    # Bordure droite fine séparant le panneau latéral du contenu
    $sepPen = New-Object System.Drawing.Pen $borderColor, 2
    $g.DrawLine($sepPen, $w - 1, 0, $w - 1, $h)
    $sepPen.Dispose()

    # Tuile du logo centrée
    $tileSize = 112
    $tileX = ($w - $tileSize) / 2.0
    $tileY = 128.0
    $tilePath = New-RoundRect $tileX $tileY $tileSize $tileSize 24
    $tb = New-Object System.Drawing.SolidBrush $tileBg
    $tp = New-Object System.Drawing.Pen $tileBorder, 2
    $g.FillPath($tb, $tilePath)
    $g.DrawPath($tp, $tilePath)
    $tb.Dispose(); $tp.Dispose(); $tilePath.Dispose()

    Draw-TwinlaneMark $g ($w / 2.0) ($tileY + $tileSize / 2.0) 64 $textPrimary

    # Nom du produit
    $sf = New-Object System.Drawing.StringFormat
    $sf.Alignment = 'Center'
    $titleFont = New-Object System.Drawing.Font('Segoe UI', 34, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    $titleBrush = New-Object System.Drawing.SolidBrush $textPrimary
    $g.DrawString('Twinlane', $titleFont, $titleBrush, [float]($w / 2.0), 266.0, $sf)
    $titleFont.Dispose(); $titleBrush.Dispose()

    # Trait d'accent orange (signature sobre)
    $accPen = New-Object System.Drawing.Pen $accent, 4
    $accPen.StartCap = 'Round'; $accPen.EndCap = 'Round'
    $g.DrawLine($accPen, ($w / 2.0) - 34, 326, ($w / 2.0) + 34, 326)
    $accPen.Dispose()

    # Sous-titre concis
    $subFont = New-Object System.Drawing.Font('Segoe UI', 17, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
    $subBrush = New-Object System.Drawing.SolidBrush $textMuted
    $g.DrawString("Deux PC. Un seul lien.", $subFont, $subBrush, [float]($w / 2.0), 348.0, $sf)

    # Mention technique discrète en bas
    $footFont = New-Object System.Drawing.Font('Segoe UI', 14, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
    $g.DrawString("Direct GPU · ~3 ms", $footFont, $subBrush, [float]($w / 2.0), 564.0, $sf)

    $subFont.Dispose(); $footFont.Dispose(); $subBrush.Dispose(); $sf.Dispose()
    $g.Dispose()
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

function New-HeaderImage([string]$path, [bool]$dark) {
    # 110x110 (2x de 55x55) pour l'icône d'en-tête à droite, fond identique à la fenêtre
    $s = 110
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $pageBg = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#202020') } else { [System.Drawing.ColorTranslator]::FromHtml('#F3F3F3') }
    $g.Clear($pageBg)

    $tileBg     = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#2B2B2B') } else { [System.Drawing.ColorTranslator]::FromHtml('#FFFFFF') }
    $tileBorder = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#3D3D42') } else { [System.Drawing.ColorTranslator]::FromHtml('#DCDCE2') }
    $stroke     = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#FFFFFF') } else { [System.Drawing.ColorTranslator]::FromHtml('#1A1A1A') }

    $pad = 10
    $tile = New-RoundRect $pad $pad ($s - $pad * 2) ($s - $pad * 2) 20
    $tb = New-Object System.Drawing.SolidBrush $tileBg
    $tp = New-Object System.Drawing.Pen $tileBorder, 2
    $g.FillPath($tb, $tile)
    $g.DrawPath($tp, $tile)
    $tb.Dispose(); $tp.Dispose(); $tile.Dispose()

    Draw-TwinlaneMark $g ($s / 2.0) ($s / 2.0) 52 $stroke

    $g.Dispose()
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

New-WelcomeImage (Join-Path $OutDir 'welcome-dark.png')  $true
New-WelcomeImage (Join-Path $OutDir 'welcome-light.png') $false
New-HeaderImage  (Join-Path $OutDir 'header-dark.png')   $true
New-HeaderImage  (Join-Path $OutDir 'header-light.png')  $false
Write-Host "Visuels installateur generes dans $OutDir"
