<#
.SYNOPSIS
  Installs Argus for the current user and configures supported MCP clients.
.DESCRIPTION
  Copies argus.exe (and the browser extension folder) to %LOCALAPPDATA%\Programs\Argus, then registers it:
    * Claude Code:  claude mcp add argus --scope user -- <exe>
    * opencode:     prints a local-server configuration to add manually
  Other clients: the script prints the JSON entry to paste.
  The install folder is added to your user PATH, so `argus` works in a new terminal (-NoPath skips this).
  No administrator rights needed. Run it again to update; -Uninstall removes everything it added.
  The new files are staged next to the installation and swapped in only when complete; if anything fails
  before the swap finishes, the previous installation is put back.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File install.ps1
  powershell -ExecutionPolicy Bypass -File install.ps1 -Uninstall
#>
param(
  [switch]$Uninstall,
  [switch]$NoClaude,
  [switch]$NoOpencode,
  # Do not register the Chrome/Edge native-messaging bridge (per-user registry) for this copy.
  [switch]$NoBrowser,
  # Do not add the install folder to the user PATH (it is added so that `argus` works in a terminal).
  [switch]$NoPath,
  [string]$Source = (Join-Path $PSScriptRoot 'argus.exe')
)
$ErrorActionPreference = 'Stop'
$Source = [IO.Path]::GetFullPath($Source)
$sourceDir = Split-Path $Source -Parent
$extSource = Join-Path $sourceDir 'extension'
$programsDir = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs'))
$dir = [IO.Path]::GetFullPath((Join-Path $programsDir 'Argus'))
$exe = Join-Path $dir 'argus.exe'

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

function Has($cmd) { [bool](Get-Command $cmd -ErrorAction SilentlyContinue) }
function Quiet([scriptblock]$b) { try { & $b 2>&1 | Out-Null } catch { } }

function Get-UserPath { [Environment]::GetEnvironmentVariable('Path', 'User') }
function Set-UserPath([string]$value) { [Environment]::SetEnvironmentVariable('Path', $value, 'User') }  # also tells running Explorer, so new terminals see it
function Split-PathList([string]$list) { @($list -split ';' | Where-Object { $_.Trim() }) }
function Same-Dir([string]$a, [string]$b) { $a.Trim().TrimEnd('\') -ieq $b.Trim().TrimEnd('\') }

function Stop-Running {
  # A connected client keeps argus.exe open; the file cannot be replaced while it runs.
  $running = Get-Process argus -ErrorAction SilentlyContinue | Where-Object { $_.Path -and ($_.Path -ieq $exe) }
  if ($running) {
    Write-Host "Stopping $($running.Count) running Argus server(s) - reconnect it in your client afterwards (Claude Code: /mcp)."
    $running | Stop-Process -Force
    Start-Sleep -Milliseconds 500
  }
}

if ($Uninstall) {
  $dir = Assert-SafePath $dir $programsDir -Tree
  if (-not $NoClaude -and (Has 'claude')) { Quiet { claude mcp remove argus --scope user }; Write-Host 'Removed from Claude Code.' }
  if (-not $NoOpencode -and (Has 'opencode')) { Write-Host 'opencode: remove the "argus" entry from your opencode config by hand (opencode has no remove command).' }
  if (-not $NoPath) {
    $entries = Split-PathList (Get-UserPath)
    $kept = @($entries | Where-Object { -not (Same-Dir $_ $dir) })
    if ($kept.Count -ne $entries.Count) { Set-UserPath ($kept -join ';'); Write-Host 'Removed from your PATH.' }
  }
  Stop-Running
  if (-not $NoBrowser -and (Test-Path $exe)) { Quiet { & $exe --unregister-browser }; Write-Host 'Browser bridge unregistered.' }
  if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force; Write-Host "Deleted $dir" }
  foreach ($left in @('Argus.new', 'Argus.previous')) {
    $leftDir = Assert-SafePath (Join-Path $programsDir $left) $programsDir -Tree
    if (Test-Path -LiteralPath $leftDir) { Remove-Item -LiteralPath $leftDir -Recurse -Force }
  }
  Write-Host 'Logs and the audit journal are kept in %LOCALAPPDATA%\Argus - delete that folder too if you want them gone.'
  return
}

if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) { throw "argus.exe not found ($Source). Run install.ps1 from a successfully published release folder." }
if ($Source.StartsWith($dir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Release files must be outside the installation directory.' }
$dir = Assert-SafePath $dir $programsDir
$exe = Assert-SafePath $exe $dir
$staging = Assert-SafePath (Join-Path $programsDir 'Argus.new') $programsDir -Tree
$backup = Assert-SafePath (Join-Path $programsDir 'Argus.previous') $programsDir -Tree
if ($Source.StartsWith($staging + '\', [StringComparison]::OrdinalIgnoreCase) -or $Source.StartsWith($backup + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Release files must be outside the installation directories.' }
foreach ($left in @($staging, $backup)) { if (Test-Path -LiteralPath $left) { Remove-Item -LiteralPath $left -Recurse -Force } }

# 1. Stage the complete new installation next to the current one.
New-Item -ItemType Directory -Force -Path $staging | Out-Null
$stagedExe = Join-Path $staging 'argus.exe'
Copy-Item -LiteralPath $Source -Destination $stagedExe -Force
Unblock-File $stagedExe -ErrorAction SilentlyContinue   # files from the internet carry a "downloaded" mark; this is the copy you chose to install
if (Test-Path (Join-Path $extSource 'manifest.json')) {
  $extSource = Assert-SafePath $extSource $sourceDir -Tree
  Copy-Item -LiteralPath $extSource -Destination (Join-Path $staging 'extension') -Recurse
  Get-ChildItem (Join-Path $staging 'extension') -Recurse -File | Unblock-File -ErrorAction SilentlyContinue
}
foreach ($docDir in @('site', 'img')) {
  $docSource = Join-Path $sourceDir "docs\$docDir"
  if (Test-Path -LiteralPath $docSource -PathType Container) {
    $docSource = Assert-SafePath $docSource $sourceDir -Tree
    New-Item -ItemType Directory -Force -Path (Join-Path $staging "docs\$docDir") | Out-Null
    Get-ChildItem -LiteralPath $docSource -Force | Copy-Item -Destination (Join-Path $staging "docs\$docDir") -Recurse -Force
  }
}
foreach ($doc in @('README.md', 'CHANGELOG.md', 'ARCHITECTURE.md')) {
  $docSource = Join-Path $sourceDir $doc
  if (Test-Path -LiteralPath $docSource -PathType Leaf) {
    $docSource = Assert-SafePath $docSource $sourceDir
    Copy-Item -LiteralPath $docSource -Destination (Join-Path $staging $doc) -Force
  }
}
try { $version = (& $stagedExe --version) 2>$null; $started = ($LASTEXITCODE -eq 0) } catch { $version = $null; $started = $false }
if (-not $started -or -not $version) {
  Remove-Item -LiteralPath $staging -Recurse -Force
  throw "The new argus.exe does not start ($Source); nothing was changed."
}

# 2. Swap it in. A failure here puts the previous installation back.
Stop-Running
$movedOld = $false
try {
  if (Test-Path -LiteralPath $dir) { Move-Item -LiteralPath $dir -Destination $backup; $movedOld = $true }
  if ($env:ARGUS_INSTALL_TEST_FAIL_SWAP -eq '1') { throw 'Simulated failure during the swap (installer test).' }
  Move-Item -LiteralPath $staging -Destination $dir
} catch {
  $err = $_
  if ($movedOld) {
    # Only a directory this run created is removed; the previous installation is moved back.
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    Move-Item -LiteralPath $backup -Destination $dir
    Write-Warning 'Installation failed; the previous installation was restored.'
  }
  if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
  throw $err
}
if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
$extDir = Join-Path $dir 'extension'
$siteDir = Join-Path $dir 'docs\site'
Write-Host "Installed $version -> $exe"
# The browser starts argus.exe as the extension's bridge (native messaging), registered per user.
if (-not $NoBrowser) {
  & $exe --register-browser | Out-Null
  if ($LASTEXITCODE -eq 0) { Write-Host 'Browser bridge registered.' } else { Write-Warning 'Browser bridge registration failed; run: argus.exe --register-browser' }
}

if (-not $NoPath) {
  $entries = Split-PathList (Get-UserPath)
  $others = @($entries | Where-Object { -not (Same-Dir $_ $dir) })
  if ($entries.Count -eq 0 -or -not (Same-Dir $entries[0] $dir)) {
    Set-UserPath ((@($dir) + $others) -join ';')
    Write-Host "Added $dir to the start of your PATH: open a new terminal and type  argus doctor"
  }
}

$registered = @()
if (-not $NoClaude -and (Has 'claude')) {
  Quiet { claude mcp remove argus --scope user }
  claude mcp add argus --scope user -- $exe | Out-Null
  if ($LASTEXITCODE -eq 0) { $registered += 'Claude Code' } else { Write-Warning 'Claude Code registration failed; add it by hand (see below).' }
}
if (-not $NoOpencode -and (Has 'opencode')) {
  $opencodeJson = @{ mcp = @{ argus = @{ type = 'local'; command = @($exe); enabled = $true } } } | ConvertTo-Json -Depth 5
  Write-Host "`nopencode: add this entry to your opencode configuration:`n$opencodeJson"
}

if ($registered.Count) { Write-Host ("Connected to: " + ($registered -join ', ') + '. Start a new session (or reconnect the server) to use it.') }
elseif (-not $NoClaude) { Write-Host "`nClaude Code (when installed): claude mcp add argus --scope user -- `"$exe`"" }
$json = @{ mcpServers = @{ argus = @{ command = $exe } } } | ConvertTo-Json -Depth 4
Write-Host "`nOther MCP clients (Claude Desktop, Cursor, ...): add this to their config:`n$json"
# Install links with this machine's path: VS Code (https://code.visualstudio.com/api/extension-guides/ai/mcp) and
# Cursor (cursor://anysphere.cursor-deeplink/mcp/install?name=...&config=<base64 of the server entry>).
$vscodeLink = 'vscode:mcp/install?' + [Uri]::EscapeDataString((@{ name = 'argus'; type = 'stdio'; command = $exe } | ConvertTo-Json -Compress))
$cursorConfig = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes((@{ command = $exe } | ConvertTo-Json -Compress)))
$cursorLink = 'cursor://anysphere.cursor-deeplink/mcp/install?name=argus&config=' + [Uri]::EscapeDataString($cursorConfig)
Write-Host "`nOne-click setup (each command opens the app and asks you to confirm):"
Write-Host ("  VS Code: Start-Process '{0}'" -f $vscodeLink.Replace("'", "''"))
Write-Host ("  Cursor:  Start-Process '{0}'" -f $cursorLink.Replace("'", "''"))
if (Test-Path $extDir) {
  Write-Host "`nOptional - let the agent work in your own Chrome / Edge tabs (with your logins):"
  Write-Host "  open chrome://extensions (or edge://extensions), switch on Developer mode, Load unpacked -> $extDir"
  Write-Host "  Already loaded it? Press Reload on its card so the browser picks up the new version."
  Write-Host "  The extension's side panel has an on/off switch; the browser shows a 'debugging' bar on every tab Argus controls."
}
if (Test-Path -LiteralPath (Join-Path $siteDir 'index.html')) { Write-Host "Local product guide: $(Join-Path $siteDir 'index.html')" }
Write-Host "`nStop the agent at any time: press Esc twice, or Ctrl+Alt+Shift+K, or click Stop on the island at the top of the screen."
