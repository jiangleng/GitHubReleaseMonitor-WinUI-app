param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$publishDir = Join-Path $root "artifacts\publish\$Runtime"
$zipPath = Join-Path $root "artifacts\GitHubReleaseMonitor-v$Version-$Runtime.zip"

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Split-Path $publishDir) | Out-Null

dotnet publish "src\GitHubReleaseMonitor\GitHubReleaseMonitor.csproj" `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:WindowsPackageType=None `
    -p:WindowsAppSDKSelfContained=true `
    -p:Version=$Version `
    -o $publishDir

if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
$hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$zipPath.sha256" -Value "$hash  $(Split-Path $zipPath -Leaf)" -Encoding ASCII
Write-Host "发布完成: $zipPath"
Write-Host "SHA256: $hash"
