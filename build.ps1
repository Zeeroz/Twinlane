# Compile Twinlane en un seul .exe autonome (aucune installation de .NET requise), puis l'installateur.
# Usage : powershell -ExecutionPolicy Bypass -File build.ps1 [-Version 0.1.0-preview.1] [-NoInstaller]
# Produit dist\Twinlane.exe, dist\Twinlane-<Version>-Setup-x64.exe et son .sha256
# (les deux derniers sont à joindre à une release GitHub).
param([string]$Version = "", [switch]$NoInstaller)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

$candidates = @(
    (Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"),
    (Get-Command dotnet -ErrorAction SilentlyContinue).Source
) | Where-Object { $_ -and (Test-Path $_) }
$dotnet = $null
foreach ($c in $candidates) {
    $sdks = & $c --list-sdks 2>$null
    if ($sdks) { $dotnet = $c; break }
}
if (-not $dotnet) {
    Write-Host "SDK .NET 10 introuvable. Installation locale (sans droits admin)..."
    $installer = Join-Path $env:TEMP "dotnet-install.ps1"
    Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile $installer -UseBasicParsing
    & $installer -Channel 10.0 -InstallDir (Join-Path $env:LOCALAPPDATA "Microsoft\dotnet") -NoPath
    $dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
$dist = Join-Path $root "dist"
$csproj = Join-Path $root "src\Twinlane\Twinlane.csproj"
$pluginSrc = Join-Path $root "src\Twinlane.ObsPlugin"
$pluginAssetDir = Join-Path $root "src\Twinlane\Assets\obs-plugin"
$pluginDll = Join-Path $pluginAssetDir "twinlane-obs.dll"
$nvencSrc = Join-Path $root "src\Twinlane.Nvenc\nvenc_wrapper.cpp"
$nvencAssetDir = Join-Path $root "src\Twinlane\Assets\native"
$nvencDll = Join-Path $nvencAssetDir "twinlane-nvenc.dll"
$vcamSrc = Join-Path $root "src\Twinlane.VirtualCam"
$vcamDll = Join-Path $nvencAssetDir "twinlane-cam.dll"

# 1. Compile les bibliothèques natives C++ (plugin OBS Zero-Copy + encodeur NVENC direct) si Zig est disponible.
$zig = (Get-Command zig -ErrorAction SilentlyContinue).Source
if (-not $zig) {
    foreach ($toolsDir in @("TwinlaneTools", "FenixLinkTools")) {
        $zig = Get-ChildItem (Join-Path $env:LOCALAPPDATA $toolsDir) -Filter "zig.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
        if ($zig) { break }
    }
}
if ($zig -and (Test-Path $pluginSrc)) {
    Write-Host "Compilation du plugin OBS natif (C++20 D3D11VA Zero-Copy)..."
    New-Item -ItemType Directory -Force -Path $pluginAssetDir | Out-Null
    & $zig c++ -target x86_64-windows-gnu -std=c++20 -O2 -s -shared `
        -DSIO_UDP_CONNRESET=0x9800000C `
        (Join-Path $pluginSrc "mf_d3d11_decoder.cpp") `
        (Join-Path $pluginSrc "twinlane_source.cpp") `
        -ld3d11 -ldxgi -lmfplat -lmfuuid -lole32 -lws2_32 -lgdi32 -luser32 `
        -o $pluginDll
    if ($LASTEXITCODE -ne 0) { throw "La compilation du plugin OBS a échoué." }
    Write-Host "OK -> $pluginDll ($([Math]::Round((Get-Item $pluginDll).Length / 1KB)) Ko)"
} elseif (-not (Test-Path $pluginDll)) {
    Write-Warning "Compilateur Zig introuvable et twinlane-obs.dll absent : le plugin OBS ne sera pas inclus."
}
if ($zig -and (Test-Path $nvencSrc)) {
    Write-Host "Compilation de l'encodeur NVENC direct (C++20 nvEncodeAPI)..."
    New-Item -ItemType Directory -Force -Path $nvencAssetDir | Out-Null
    & $zig c++ -target x86_64-windows-gnu -std=c++20 -O2 -s -shared `
        $nvencSrc -o $nvencDll
    if ($LASTEXITCODE -ne 0) { throw "La compilation de twinlane-nvenc.dll a échoué." }
    Write-Host "OK -> $nvencDll ($([Math]::Round((Get-Item $nvencDll).Length / 1KB)) Ko)"
}
if ($zig -and (Test-Path $vcamSrc)) {
    Write-Host "Compilation de la caméra virtuelle DirectShow (Twinlane Camera)..."
    New-Item -ItemType Directory -Force -Path $nvencAssetDir | Out-Null
    & $zig c++ -target x86_64-windows-gnu -std=c++20 -O2 -s -shared `
        -DSIO_UDP_CONNRESET=0x9800000C `
        (Join-Path $vcamSrc "nv12_decoder.cpp") `
        (Join-Path $vcamSrc "twinlane_cam.cpp") `
        (Join-Path $vcamSrc "twinlane_cam.def") `
        -ld3d11 -ldxgi -lmfplat -lmfuuid -lole32 -loleaut32 -luuid -lws2_32 -lgdi32 -luser32 -ladvapi32 `
        -o $vcamDll
    if ($LASTEXITCODE -ne 0) { throw "La compilation de twinlane-cam.dll a échoué." }
    Write-Host "OK -> $vcamDll ($([Math]::Round((Get-Item $vcamDll).Length / 1KB)) Ko)"
}

# 2. Tests du réassemblage réseau (pertes, désordre, paquets invalides) et du lissage audio : une erreur ici ferait planter OBS ou Discord.
if ($zig) {
    foreach ($test in @("frame_assembler_test", "audio_smoother_test")) {
        $testExe = Join-Path $env:TEMP "twinlane-$test.exe"
        & $zig c++ -target x86_64-windows-gnu -std=c++20 -O1 -Wall -fsanitize=undefined -fno-sanitize-recover=all `
            (Join-Path $root "tests\native\$test.cpp") -o $testExe
        if ($LASTEXITCODE -ne 0) { throw "La compilation des tests natifs a échoué ($test)." }
        & $testExe
        if ($LASTEXITCODE -ne 0) { throw "Les tests natifs ont échoué ($test)." }
    }
}

# Version : paramètre (ex. étiquette git v0.1.0-preview.1), sinon celle du .csproj.
$Version = $Version.TrimStart('v')
if (-not $Version) { $Version = ([xml](Get-Content $csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1 }
$NumericVersion = ($Version -split '[-+]')[0]
if ($NumericVersion -match '^\d+\.\d+\.\d+$') { $NumericVersion = "$NumericVersion.0" }

& $dotnet publish $csproj `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    "-p:Version=$Version" `
    -o $dist
if ($LASTEXITCODE -ne 0) { throw "La compilation a échoué." }

Get-ChildItem $dist -Exclude "Twinlane.exe" | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
if (Test-Path $pluginDll) {
    $distPluginDir = Join-Path $dist "obs-plugin"
    New-Item -ItemType Directory -Force -Path $distPluginDir | Out-Null
    Copy-Item $pluginDll (Join-Path $distPluginDir "twinlane-obs.dll") -Force
}
$exe = Join-Path $dist "Twinlane.exe"
Write-Host ""
Write-Host "OK -> $exe ($Version)"
if ($NoInstaller) { return }

# Installateur Inno Setup 6 (https://jrsoftware.org/isinfo.php, ou : winget install JRSoftware.InnoSetup).
$iscc = @(
    (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source,
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 introuvable (winget install JRSoftware.InnoSetup), ou relancer avec -NoInstaller." }

# Génère les visuels haute densité de l'installateur si absents.
$artScript = Join-Path $root "tools\New-InstallerArtwork.ps1"
if ((Test-Path $artScript) -and -not (Test-Path (Join-Path $root "installer\assets\welcome-dark.png"))) {
    & $artScript
}

& $iscc /Qp "/DAppVersion=$Version" "/DAppNumericVersion=$NumericVersion" (Join-Path $root "installer\Twinlane.iss")
if ($LASTEXITCODE -ne 0) { throw "La création de l'installateur a échoué." }

# Empreinte vérifiée par la mise à jour automatique avant de lancer l'installateur.
$setupName = "Twinlane-$Version-Setup-x64.exe"
$setup = Join-Path $dist $setupName
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$setup.sha256" -Value "$hash  $setupName" -Encoding ascii -NoNewline

Write-Host ""
Write-Host "OK -> $setup"
Write-Host "SHA-256 : $hash"
