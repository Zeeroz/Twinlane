# Compile FenixLink en un seul .exe autonome (aucune installation de .NET requise).
# Usage : powershell -ExecutionPolicy Bypass -File build.ps1 [-Version 1.2.0]
# Produit dist\FenixLink.exe et dist\FenixLink.exe.sha256 (les deux fichiers à joindre à une release GitHub).
param([string]$Version = "")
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

$extra = @()
if ($Version) { $extra += "-p:Version=$($Version.TrimStart('v'))" }

& $dotnet publish (Join-Path $root "src\FenixLink\FenixLink.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    @extra `
    -o $dist
if ($LASTEXITCODE -ne 0) { throw "La compilation a échoué." }

Get-ChildItem $dist -Exclude "FenixLink.exe" | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

# Empreinte vérifiée par la mise à jour automatique avant de remplacer l'exe.
$exe = Join-Path $dist "FenixLink.exe"
$hash = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$exe.sha256" -Value "$hash  FenixLink.exe" -Encoding ascii -NoNewline

Write-Host ""
Write-Host "OK -> $exe"
Write-Host "SHA-256 : $hash"
