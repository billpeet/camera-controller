#Requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$Tailscale)
. (Join-Path $PSScriptRoot 'WebRtcFirewall.ps1')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PairingShortcuts.ps1')
$root = Join-Path $env:ProgramFiles 'CameraController'
$service = Get-CimInstance Win32_Service -Filter "Name='CameraController'"
if (-not $service -or $service.PathName -ne ('"' + (Join-Path $root 'CameraController.Server.exe') + '"')) {
    throw 'Expected an existing CameraController installation.'
}
if (Get-ScheduledTask -TaskPath '\' | Where-Object TaskName -eq 'CameraController Update') {
    throw 'Run Configure-Updates.ps1 -Disable before a manual update.'
}
$files = @('CameraController.Server.exe','Camera.ps1','CameraController.Pair.exe')
if (Get-Process -Name 'CameraController.Pair' -ErrorAction SilentlyContinue) { throw 'Close Camera Pairing before updating.' }
foreach ($file in $files) {
    if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot $file) -PathType Leaf)) { throw "Missing $file" }
}
$settings = Get-Content -LiteralPath (Join-Path $root 'private\settings.json') -Raw | ConvertFrom-Json
$data = Join-Path $root 'data'
if (-not (Test-Path -LiteralPath $data)) { New-Item -ItemType Directory -Path $data | Out-Null }
if ((Get-Item -LiteralPath $data -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected data directory link.' }
icacls.exe $data /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' 'NT SERVICE\CameraController:(OI)(CI)M' | Out-Null
if ($LASTEXITCODE) { throw 'Cannot restrict application data.' }

$backup = Join-Path $root ('backup-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $backup | Out-Null
$existing = @($files | Where-Object { Test-Path -LiteralPath (Join-Path $root $_) })
foreach ($file in $existing) { Copy-Item -LiteralPath (Join-Path $root $file) -Destination $backup }
Stop-Service -Name CameraController
try {
    foreach ($file in $files) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $root -Force }
    Start-Service CameraController
    $origin = 'https://127.0.0.1:' + $settings.Port
    $web = $false
    for ($i=0; $i -lt 15; $i++) {
        Start-Sleep -Milliseconds 600
        $http = curl.exe -sk --noproxy '*' --max-time 3 -o NUL -w '%{http_code}' "$origin/"
        if ($http -eq '200') { $web = $true; break }
    }
    if (-not $web) { throw 'Remote did not start' }
    $health = & (Join-Path $root 'Camera.ps1') -Server $origin -Action health
    if (-not $health.running -or $health.simulation) { throw 'Invalid health check' }
    Set-PairingShortcuts -InstallFolder $root
    try { Enable-ControllerVideo -InstallFolder $root -Tailscale:$Tailscale }
    catch { Write-Warning "Could not configure WebRTC. MJPEG remains available. $_" }
    Write-Host "Camera Controller updated. Camera connected = $($health.connected)"
} catch {
    Stop-Service -Name CameraController -ErrorAction SilentlyContinue
    foreach ($file in $existing) { Copy-Item -LiteralPath (Join-Path $backup $file) -Destination $root -Force }
    if ($existing -notcontains 'CameraController.Pair.exe') {
        Set-PairingShortcuts -InstallFolder $root -Remove
        Remove-Item -LiteralPath (Join-Path $root 'CameraController.Pair.exe') -ErrorAction SilentlyContinue
    }
    Start-Service CameraController
    throw
}
foreach ($file in $existing) { Remove-Item -LiteralPath (Join-Path $backup $file) }
if (-not (Get-ChildItem -LiteralPath $backup -Force)) { Remove-Item -LiteralPath $backup }
