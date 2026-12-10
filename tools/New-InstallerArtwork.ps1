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
    $pen = New-Object System.Drawing.Pen $strokeColor, ([float](1.95 * $scale))

    $r1 = New-RoundRect ($ox + 7.0 * $scale) ($oy + 2.0 * $scale) (11.0 * $scale) (11.0 * $scale) (2.8 * $scale)
    $r2 = New-RoundRect ($ox + 2.0 * $scale) ($oy + 7.0 * $scale) (11.0 * $scale) (11.0 * $scale) (2.8 * $scale)
    $mid = New-RoundRect ($ox + 7.3 * $scale) ($oy + 7.3 * $scale) (5.4 * $scale) (5.4 * $scale) (1.1 * $scale)

    $g.FillPath($orange, $mid)
    $g.DrawPath($pen, $r1)
    $g.DrawPath($pen, $r2)

    $orange.Dispose(); $pen.Dispose(); $r1.Dispose(); $r2.Dispose(); $mid.Dispose()
}

function Draw-HorizontalLockup($g, [float]$cx, [float]$cy, [float]$markSize, [float]$fontSize, [System.Drawing.Color]$textColor) {
    $font = New-Object System.Drawing.Font('Segoe UI Semibold', $fontSize, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
    $brush = New-Object System.Drawing.SolidBrush $textColor
    $textSize = $g.MeasureString('Twinlane', $font)
    $gap = $markSize * 0.32
    $totalW = $markSize + $gap + $textSize.Width
    $startX = $cx - $totalW / 2.0

    Draw-TwinlaneMark $g ($startX + $markSize / 2.0) $cy $markSize $textColor
    $g.DrawString('Twinlane', $font, $brush, [float]($startX + $markSize + $gap - 3), [float]($cy - $textSize.Height / 2.0))

    $font.Dispose(); $brush.Dispose()
}

function New-WelcomeImage([string]$path, [bool]$dark) {
    # 328x628 (2x de 164x314) : fond uni identique à la page d'accueil (aucune coupure visuelle)
    $w = 328; $h = 628
    $bmp = New-Object System.Drawing.Bitmap $w, $h, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.TextRenderingHint = 'AntiAliasGridFit'

    $bgColor     = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#202020') } else { [System.Drawing.ColorTranslator]::FromHtml('#F3F3F3') }
    $textPrimary = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#FFFFFF') } else { [System.Drawing.ColorTranslator]::FromHtml('#1A1A1A') }
    $accent      = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#FF6A3D') } else { [System.Drawing.ColorTranslator]::FromHtml('#C93D0C') }

    $g.Clear($bgColor)

    # Grand symbole Twinlane centré (façon Temhalo)
    Draw-TwinlaneMark $g ($w / 2.0) 206.0 132.0 $textPrimary

    # Lockup horizontal [symbole] Twinlane
    Draw-HorizontalLockup $g ($w / 2.0) 368.0 34.0 34.0 $textPrimary

    # Trait d'accent orange épuré sous le logo
    $accPen = New-Object System.Drawing.Pen $accent, 4
    $accPen.StartCap = 'Round'; $accPen.EndCap = 'Round'
    $g.DrawLine($accPen, ($w / 2.0) - 42, 434, ($w / 2.0) + 42, 434)
    $accPen.Dispose()

    $g.Dispose()
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

function New-HeaderImage([string]$path, [bool]$dark) {
    # 276x110 (large, lockup horizontal [symbole] Twinlane comme l'en-tête Temhalo)
    $w = 276; $h = 110
    $bmp = New-Object System.Drawing.Bitmap $w, $h, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.TextRenderingHint = 'AntiAliasGridFit'

    $bgColor     = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#202020') } else { [System.Drawing.ColorTranslator]::FromHtml('#F3F3F3') }
    $textPrimary = if ($dark) { [System.Drawing.ColorTranslator]::FromHtml('#FFFFFF') } else { [System.Drawing.ColorTranslator]::FromHtml('#1A1A1A') }

    $g.Clear($bgColor)
    Draw-HorizontalLockup $g ($w / 2.0) ($h / 2.0) 40.0 36.0 $textPrimary

    $g.Dispose()
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

New-WelcomeImage (Join-Path $OutDir 'welcome-dark.png')  $true
New-WelcomeImage (Join-Path $OutDir 'welcome-light.png') $false
New-HeaderImage  (Join-Path $OutDir 'header-dark.png')   $true
New-HeaderImage  (Join-Path $OutDir 'header-light.png')  $false
Write-Host "Visuels installateur generes dans $OutDir"
