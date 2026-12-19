<#
.SYNOPSIS
  Packs extension\ into the zip the Chrome Web Store accepts: release\argus-extension-<version>-webstore.zip.
.DESCRIPTION
  The store refuses a manifest with "key" (it assigns the item's id itself), so the key line is dropped from the
  copy that goes into the zip; the unpacked extension keeps it, and with it its fixed id for side-loading.
  Entry names use forward slashes (Compress-Archive in Windows PowerShell writes backslashes, which the store
  and Chrome read as part of the file name).
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File packaging\webstore\pack.ps1
#>
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$src = Join-Path $root 'extension'
$manifestText = [IO.File]::ReadAllText((Join-Path $src 'manifest.json'))
$manifest = $manifestText | ConvertFrom-Json
$version = $manifest.version
if ($manifest.description.Length -gt 132) { throw "manifest description is $($manifest.description.Length) characters; the store allows 132." }

$storeManifest = [Text.RegularExpressions.Regex]::Replace($manifestText, '(?m)^\s*"key"\s*:\s*"[^"]*",\r?\n', '')
if (($storeManifest | ConvertFrom-Json).PSObject.Properties.Name -contains 'key') { throw 'Could not drop "key" from the manifest.' }

$releaseDir = Join-Path $root 'release'
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
$zipPath = Join-Path $releaseDir "argus-extension-$version-webstore.zip"
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
try {
  $files = Get-ChildItem -LiteralPath $src -File -Recurse | Where-Object { $_.Name -notmatch '^\.' }
  foreach ($f in $files) {
    $rel = $f.FullName.Substring($src.Length + 1).Replace('\', '/')
    $entry = $zip.CreateEntry($rel, [IO.Compression.CompressionLevel]::Optimal)
    $stream = $entry.Open()
    try {
      if ($rel -eq 'manifest.json') { $bytes = (New-Object Text.UTF8Encoding $false).GetBytes($storeManifest) }
      else { $bytes = [IO.File]::ReadAllBytes($f.FullName) }
      $stream.Write($bytes, 0, $bytes.Length)
    } finally { $stream.Dispose() }
    Write-Host "  $rel"
  }
} finally { $zip.Dispose() }
Write-Host ("Web Store package {0} ({1:N0} KB) -> {2}" -f $version, ((Get-Item -LiteralPath $zipPath).Length / 1KB), $zipPath)
