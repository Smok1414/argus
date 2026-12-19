<#
.SYNOPSIS
  Packages a self-contained Windows executable and the local product guide.
.DESCRIPTION
  Produces in release\:
    argus-<version>-<runtime>.zip   argus.exe, installer, extension, docs
    argus-<version>-<runtime>.exe   the same argus.exe on its own (for launchers that download only the server)
    argus-<version>-<runtime>.mcpb  MCP Bundle (packaging\mcpb\manifest.json, server\argus.exe, icon.png)
    SHA256SUMS                       SHA-256 of all three, in sha256sum format
  With -SignCertThumbprint, argus.exe is Authenticode-signed with signtool before it is packaged, and the
  signature is verified. Without it the release is unsigned; nothing pretends otherwise.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File release.ps1
  powershell -ExecutionPolicy Bypass -File release.ps1 -SignCertThumbprint <SHA1 thumbprint> -TimestampUrl http://timestamp.digicert.com
#>
param(
  [string]$Runtime = 'win-x64',
  # SHA-1 thumbprint of a code-signing certificate in the current user's (or machine's) certificate store.
  [string]$SignCertThumbprint,
  # RFC 3161 timestamp server; required when signing so the signature outlives the certificate.
  [string]$TimestampUrl,
  # signtool.exe from the Windows SDK; found on PATH or in the default SDK folder when omitted.
  [string]$SignTool
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($PSScriptRoot)
$releaseDir = [IO.Path]::GetFullPath((Join-Path $root 'release'))

function Assert-SafePath([string]$Path, [string]$Parent, [switch]$Tree) {
  $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
  $base = [IO.Path]::GetFullPath($Parent).TrimEnd('\')
  if (-not $full.StartsWith($base + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "Path must be inside ${base}: $full"
  }
  $part = $full
  while ($part) {
    $item = Get-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
    if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Reparse point refused: $part" }
    $next = [IO.Path]::GetDirectoryName($part)
    if (-not $next -or $next -eq $part) { break }
    $part = $next
  }
  if ($Tree -and (Test-Path -LiteralPath $full -PathType Container)) {
    Get-ChildItem -LiteralPath $full -Force -Recurse | ForEach-Object {
      if ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point refused: $($_.FullName)" }
    }
  }
  return $full
}

if ($Runtime -notmatch '^win-[A-Za-z0-9-]+$') { throw 'Runtime must be a Windows runtime identifier.' }
[xml]$proj = Get-Content -LiteralPath (Join-Path $root 'src\Argus\Argus.csproj') -Raw
$version = $proj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version -or $version -notmatch '^[A-Za-z0-9][A-Za-z0-9.+-]*$') { throw 'Invalid project version.' }
foreach ($versioned in @('extension\manifest.json', 'packaging\mcpb\manifest.json')) {
  $manifest = Get-Content -LiteralPath (Join-Path $root $versioned) -Raw | ConvertFrom-Json
  if ($manifest.version -ne $version) { throw "Version mismatch: Argus.csproj says $version, $versioned says $($manifest.version)." }
}
if ($SignCertThumbprint -and -not $TimestampUrl) { throw 'Signing needs -TimestampUrl as well (an untimestamped signature expires with the certificate).' }
if ($SignCertThumbprint -and $SignCertThumbprint -notmatch '^[0-9A-Fa-f]{40}$') { throw 'SignCertThumbprint must be a 40-character SHA-1 thumbprint.' }
$name = "argus-$version-$Runtime"
$out = Assert-SafePath (Join-Path $releaseDir $name) $releaseDir -Tree
$zip = Assert-SafePath (Join-Path $releaseDir "$name.zip") $releaseDir
$standalone = Assert-SafePath (Join-Path $releaseDir "$name.exe") $releaseDir
$bundle = Assert-SafePath (Join-Path $releaseDir "$name.mcpb") $releaseDir
$bundleDir = Assert-SafePath (Join-Path $releaseDir "$name-mcpb") $releaseDir -Tree
$sums = Assert-SafePath (Join-Path $releaseDir 'SHA256SUMS') $releaseDir
foreach ($oldDir in @($out, $bundleDir)) { if (Test-Path -LiteralPath $oldDir) { Remove-Item -LiteralPath $oldDir -Recurse -Force } }
foreach ($old in @($zip, $standalone, $bundle, $sums)) { if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Force } }
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
Write-Host "Publishing $name ..."
dotnet publish (Join-Path $root 'src\Argus\Argus.csproj') -c Release -r $Runtime --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none -o $out --nologo -v q
if ($LASTEXITCODE -ne 0) {
  $publishExit = $LASTEXITCODE
  $out = Assert-SafePath $out $releaseDir -Tree
  if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
  throw "dotnet publish failed ($publishExit); no release was created."
}
$exe = Get-Item -LiteralPath (Join-Path $out 'argus.exe') -ErrorAction Stop
if ($exe.PSIsContainer -or $exe.Length -eq 0) { throw 'Publish did not produce a valid argus.exe.' }
$built = (& $exe.FullName --version) 2>$null
if ($built -ne "argus $version") { throw "The published exe reports '$built', expected 'argus $version'." }
if ($SignCertThumbprint) {
  if (-not $SignTool) {
    $SignTool = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
    if (-not $SignTool) {
      $SignTool = Get-ChildItem -LiteralPath "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
  }
  if (-not $SignTool -or -not (Test-Path -LiteralPath $SignTool -PathType Leaf)) { throw 'signtool.exe not found: install the Windows SDK or pass -SignTool.' }
  & $SignTool sign /fd SHA256 /sha1 $SignCertThumbprint /tr $TimestampUrl /td SHA256 $exe.FullName
  if ($LASTEXITCODE -ne 0) { throw "signtool sign failed ($LASTEXITCODE); no release was created." }
  & $SignTool verify /pa $exe.FullName
  if ($LASTEXITCODE -ne 0) { throw "signtool verify failed ($LASTEXITCODE); no release was created." }
  Write-Host 'argus.exe signed and verified.'
} else {
  Write-Warning 'argus.exe is NOT code-signed (no -SignCertThumbprint). SmartScreen will warn on first run.'
}
Copy-Item -LiteralPath (Join-Path $root 'install.ps1'), (Join-Path $root 'install.cmd'), (Join-Path $root 'README.md'), (Join-Path $root 'CHANGELOG.md'), (Assert-SafePath (Join-Path $root 'ARCHITECTURE.md') $root) -Destination $out
Copy-Item -LiteralPath (Join-Path $root 'extension') -Destination (Join-Path $out 'extension') -Recurse
New-Item -ItemType Directory -Path (Join-Path $out 'docs') | Out-Null
foreach ($docDir in @('site', 'img')) {
  $docSource = Assert-SafePath (Join-Path $root "docs\$docDir") $root -Tree
  Copy-Item -LiteralPath $docSource -Destination (Join-Path $out "docs\$docDir") -Recurse
}
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip
Copy-Item -LiteralPath $exe.FullName -Destination $standalone
# An MCP Bundle is a zip archive with manifest.json at its root (https://github.com/modelcontextprotocol/mcpb).
New-Item -ItemType Directory -Path (Join-Path $bundleDir 'server') -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'packaging\mcpb\manifest.json') -Destination (Join-Path $bundleDir 'manifest.json')
Copy-Item -LiteralPath (Join-Path $root 'extension\icons\128.png') -Destination (Join-Path $bundleDir 'icon.png')
Copy-Item -LiteralPath $exe.FullName -Destination (Join-Path $bundleDir 'server\argus.exe')
$bundleZip = Assert-SafePath (Join-Path $releaseDir "$name-mcpb.zip") $releaseDir
if (Test-Path -LiteralPath $bundleZip) { Remove-Item -LiteralPath $bundleZip -Force }
Compress-Archive -Path (Join-Path $bundleDir '*') -DestinationPath $bundleZip  # Compress-Archive only writes .zip names
Move-Item -LiteralPath $bundleZip -Destination $bundle
Remove-Item -LiteralPath $bundleDir -Recurse -Force
$lines = foreach ($file in @($zip, $standalone, $bundle)) {
  '{0}  {1}' -f (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant(), (Split-Path $file -Leaf)
}
[IO.File]::WriteAllText($sums, (($lines -join "`n") + "`n"), (New-Object Text.UTF8Encoding $false))
Write-Host ("argus.exe {0:N1} MB, zip {1:N1} MB -> {2}" -f ($exe.Length / 1MB), ((Get-Item -LiteralPath $zip).Length / 1MB), $zip)
Write-Host "Checksums -> $sums"
Get-Content -LiteralPath $sums | ForEach-Object { Write-Host "  $_" }
