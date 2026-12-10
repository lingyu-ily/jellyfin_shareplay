param(
    [string]$Version = "",
    [string]$Owner = "lingyu-ily",
    [string]$Repo = "jellyfin_shareplay",
    [string]$Branch = "main",
    [string]$Changelog = "Initial release of SharePlay plugin for Jellyfin 12.4.",
    [string]$TargetAbi = "12.4.0.0",
    [switch]$SkipBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$pluginProject = Join-Path $repoRoot "src\Jellyfin.Plugin.SharePlay\Jellyfin.Plugin.SharePlay.csproj"
$metaPath = Join-Path $repoRoot "src\Jellyfin.Plugin.SharePlay\meta.json"
$distDir = Join-Path $repoRoot "dist\SharePlay"
$releasesDir = Join-Path $repoRoot "releases"
$manifestPath = Join-Path $repoRoot "manifest.json"

if (-not (Test-Path $pluginProject)) {
    throw "Plugin project not found: $pluginProject"
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csproj = Get-Content -Raw -Encoding UTF8 $pluginProject
    $Version = ($csproj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $Version = "1.0.0.0"
    }
}

if (-not $SkipBuild) {
    $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    $dotnetExe = if ($dotnetCmd) { $dotnetCmd.Source } else { "C:\Program Files\dotnet\dotnet.exe" }
    if (-not (Test-Path $dotnetExe)) {
        throw "dotnet CLI not found. Please install .NET 10 SDK."
    }

    Write-Host "Building Jellyfin.Plugin.SharePlay (Release)..." -ForegroundColor Cyan
    & $dotnetExe build $pluginProject -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE"
    }
}

$dllPath = Join-Path $distDir "Jellyfin.Plugin.SharePlay.dll"
$stagedMetaPath = Join-Path $distDir "meta.json"
if (-not (Test-Path $dllPath) -or -not (Test-Path $stagedMetaPath)) {
    throw "Expected packaged files in $distDir. Run without -SkipBuild first."
}

$meta = Get-Content -Raw -Encoding UTF8 $metaPath | ConvertFrom-Json

if (-not (Test-Path $releasesDir)) {
    New-Item -ItemType Directory -Path $releasesDir -Force | Out-Null
}

$zipFileName = "jellyfin-shareplay_$Version.zip"
$zipPath = Join-Path $releasesDir $zipFileName

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$fileStream = New-Object System.IO.FileStream($zipPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write)
try {
    $archive = New-Object System.IO.Compression.ZipArchive($fileStream, [System.IO.Compression.ZipArchiveMode]::Create, $false)
    try {
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $dllPath, "Jellyfin.Plugin.SharePlay.dll", [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $stagedMetaPath, "meta.json", [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
    finally {
        $archive.Dispose()
    }
}
finally {
    $fileStream.Dispose()
}

$md5Hash = (Get-FileHash -Path $zipPath -Algorithm MD5).Hash.ToLowerInvariant()
$timestamp = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
$sourceUrl = "https://raw.githubusercontent.com/$Owner/$Repo/$Branch/releases/$zipFileName"
$manifestUrl = "https://raw.githubusercontent.com/$Owner/$Repo/$Branch/manifest.json"

$newVersionEntry = [ordered]@{
    version   = $Version
    changelog = $Changelog
    targetAbi = $TargetAbi
    sourceUrl = $sourceUrl
    checksum  = $md5Hash
    timestamp = $timestamp
}

$existingVersions = @()
if (Test-Path $manifestPath) {
    $existingManifest = Get-Content -Raw -Encoding UTF8 $manifestPath | ConvertFrom-Json
    if ($existingManifest -and $existingManifest.Count -gt 0 -and $existingManifest[0].versions) {
        $existingVersions = @($existingManifest[0].versions | Where-Object { $_.version -ne $Version })
    }
}

$allVersions = @($newVersionEntry) + $existingVersions

$manifestObj = @(
    [ordered]@{
        guid        = $meta.guid
        name        = $meta.name
        description = $meta.description
        overview    = $meta.overview
        owner       = $Owner
        category    = $meta.category
        versions    = $allVersions
    }
)

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$jsonContent = ConvertTo-Json -InputObject $manifestObj -Depth 10
[System.IO.File]::WriteAllText($manifestPath, $jsonContent + "`n", $utf8NoBom)

Write-Host ""
Write-Host "Release package created successfully!" -ForegroundColor Green
Write-Host "  ZIP file     : $zipPath"
Write-Host "  MD5 checksum : $md5Hash"
Write-Host "  Manifest     : $manifestPath"
Write-Host "  Repo URL     : $manifestUrl"
