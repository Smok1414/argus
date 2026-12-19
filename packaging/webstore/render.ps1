<#
.SYNOPSIS
  Photographs packaging\webstore\shots.html with headless Chrome into packaging\webstore\img\.
.DESCRIPTION
  Needs the repository root served over HTTP (python -m http.server 8765 from the root). Uses a throwaway browser
  profile, so the user's own Chrome profile is never touched.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File packaging\webstore\render.ps1 -Base http://localhost:8765
#>
param([string]$Base = 'http://localhost:8765', [string]$Chrome)
$ErrorActionPreference = 'Stop'
if (-not $Chrome) {
  $Chrome = @("$env:ProgramFiles\Google\Chrome\Application\chrome.exe", "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe") |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $Chrome) { throw 'Chrome or Edge not found: pass -Chrome.' }
$img = Join-Path $PSScriptRoot 'img'
New-Item -ItemType Directory -Path $img -Force | Out-Null
$profileDir = Join-Path ([IO.Path]::GetTempPath()) ("argus-webstore-" + [guid]::NewGuid().ToString('N'))
$jobs = @(
  @{ v = 'working';  file = 'shot-1-working.png';  w = 1280; h = 800 },
  @{ v = 'approval'; file = 'shot-2-approval.png'; w = 1280; h = 800 },
  @{ v = 'control';  file = 'shot-3-control.png';  w = 1280; h = 800 },
  @{ v = 'small';    file = 'promo-small.png';     w = 440;  h = 280 },
  @{ v = 'marquee';  file = 'promo-marquee.png';   w = 1400; h = 560 }
)
try {
  foreach ($j in $jobs) {
    $out = Join-Path $img $j.file
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Force }
    $ErrorActionPreference = 'Continue' # Chrome logs harmless errors to stderr; Windows PowerShell would stop on them
    & $Chrome --headless=new --disable-gpu --hide-scrollbars --force-device-scale-factor=1 --lang=en-US --accept-lang=en-US --user-data-dir="$profileDir" `
      --virtual-time-budget=4000 --window-size="$($j.w),$($j.h)" --screenshot="$out" "$Base/packaging/webstore/shots.html?v=$($j.v)" 2>$null | Out-Null
    if (-not (Test-Path -LiteralPath $out)) { throw "No screenshot for $($j.v)." }
    Write-Host "  $($j.file)"
  }
} finally {
  Start-Sleep -Milliseconds 500
  if (Test-Path -LiteralPath $profileDir) { Remove-Item -LiteralPath $profileDir -Recurse -Force -ErrorAction SilentlyContinue }
}
