[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release",
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$Version = $Version.Trim() -replace '^[vV]', ''
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?([\-+][0-9A-Za-z.-]+)?$') {
    throw "无效的版本号: '$Version'（示例: 1.0.0、1.2.3、1.2.3-beta.1）"
}

$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$artifactsDir = Join-Path $root "artifacts"
$publishDir = Join-Path $artifactsDir "publish\$Runtime"
$zipPath = Join-Path $artifactsDir "GitHubReleaseMonitor-v$Version-$Runtime.zip"
$hashPath = "$zipPath.sha256"

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null

dotnet publish "src\GitHubReleaseMonitor\GitHubReleaseMonitor.csproj" `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:WindowsPackageType=None `
    -p:WindowsAppSDKSelfContained=true `
    -p:Version=$Version `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败，退出码 $LASTEXITCODE" }

$exePath = Join-Path $publishDir "GitHubReleaseMonitor.exe"
if (-not (Test-Path $exePath)) { throw "发布目录缺少 GitHubReleaseMonitor.exe: $publishDir" }

if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
if (Test-Path $hashPath) { Remove-Item $hashPath -Force }
# 发布刚结束时文件可能仍被 Defender/索引器短暂扫描占用，压缩失败时重试
Add-Type -AssemblyName System.IO.Compression.FileSystem
$compressed = $false
for ($attempt = 1; $attempt -le 5; $attempt++) {
    try {
        [System.IO.Compression.ZipFile]::CreateFromDirectory($publishDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
        $compressed = $true
        break
    }
    catch {
        Write-Warning "压缩发布包失败（第 $attempt 次）: $($_.Exception.Message)"
        if (Test-Path $zipPath) { Remove-Item $zipPath -Force -ErrorAction SilentlyContinue }
        if ($attempt -lt 5) { Start-Sleep -Seconds (2 * $attempt) }
    }
}
if (-not $compressed) { throw "压缩发布包失败: $zipPath" }
$hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path $hashPath -Value "$hash  $(Split-Path $zipPath -Leaf)" -Encoding ASCII
Write-Host "发布完成: $zipPath"
Write-Host "SHA256: $hash"
