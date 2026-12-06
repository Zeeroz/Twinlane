# Compile FenixLink en un seul .exe autonome (aucune installation de .NET requise), puis l'installateur.
# Usage : powershell -ExecutionPolicy Bypass -File build.ps1 [-Version 1.2.0] [-NoInstaller]
# Produit dist\FenixLink.exe, dist\FenixLink-Setup.exe et dist\FenixLink-Setup.exe.sha256
# (les deux derniers sont à joindre à une release GitHub).
param([string]$Version = "", [switch]$NoInstaller)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe" }
if (-not (Test-Path $dotnet)) {
    Write-Host "SDK .NET 10 introuvable. Installation locale (sans droits admin)..."
    $installer = Join-Path $env:TEMP "dotnet-install.ps1"
    Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile $installer -UseBasicParsing
    & $installer -Channel 10.0 -InstallDir (Join-Path $env:LOCALAPPDATA "Microsoft\dotnet") -NoPath
    $dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
$dist = Join-Path $root "dist"
$csproj = Join-Path $root "src\FenixLink\FenixLink.csproj"

# Version : paramètre (ex. étiquette git v1.2.0), sinon celle du .csproj.
$Version = $Version.TrimStart('v')
if (-not $Version) { $Version = ([xml](Get-Content $csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1 }

& $dotnet publish $csproj `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    "-p:Version=$Version" `
    -o $dist
if ($LASTEXITCODE -ne 0) { throw "La compilation a échoué." }

Get-ChildItem $dist -Exclude "FenixLink.exe" | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
$exe = Join-Path $dist "FenixLink.exe"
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

& $iscc /Qp "/DAppVersion=$Version" (Join-Path $root "installer\FenixLink.iss")
if ($LASTEXITCODE -ne 0) { throw "La création de l'installateur a échoué." }

# Empreinte vérifiée par la mise à jour automatique avant de lancer l'installateur.
$setup = Join-Path $dist "FenixLink-Setup.exe"
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$setup.sha256" -Value "$hash  FenixLink-Setup.exe" -Encoding ascii -NoNewline

Write-Host ""
Write-Host "OK -> $setup"
Write-Host "SHA-256 : $hash"
