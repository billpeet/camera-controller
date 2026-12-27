#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PairingShortcuts.ps1')
$root = Join-Path $env:ProgramFiles 'CameraController'
$service = Get-CimInstance Win32_Service -Filter "Name='CameraController'"
if (-not $service) { Write-Host 'CameraController is not installed.'; return }
if ($service.PathName -ne ('"' + (Join-Path $root 'CameraController.Server.exe') + '"')) { throw 'Unexpected service binary. No changes made.' }
$private = Join-Path $root 'private'
$data = Join-Path $root 'data'
if ((Test-Path -LiteralPath $data) -and ((Get-Item -LiteralPath $data -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected data link.' }
foreach ($path in @($root,$private)) {
    if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected directory link.' }
}
if ((Test-Path -LiteralPath "$root\ZoomDesktop.ps1") -or (Test-Path -LiteralPath "$private\zoom.sid")) {
    & (Join-Path $PSScriptRoot 'Configure-Zoom.ps1') -Disable
}
& (Join-Path $PSScriptRoot 'Configure-Updates.ps1') -Remove
Get-NetFirewallRule -Name 'CameraController-HTTPS','CameraController-WebRTC-LAN','CameraController-WebRTC-Tailscale' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
Stop-Service -Name CameraController
sc.exe delete CameraController
if ($LASTEXITCODE) { throw 'Service removal failed.' }
Set-PairingShortcuts -InstallFolder $root -Remove
foreach ($file in @('private\server.pfx','private\token.txt','private\settings.json','private\guests.json','server.cer','Camera.ps1','CameraController.Pair.exe','CameraController.Server.exe')) {
    $path = Join-Path $root $file
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
}
if (Test-Path -LiteralPath $data) {
    Get-ChildItem -LiteralPath $data -File | Where-Object Name -Match '^(key-[0-9a-f-]+\.xml|presets-[0-9a-f]{12}\.json(\.tmp)?|invitations\.json(\.tmp)?|guest-audit\.jsonl(\.previous)?)$' |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName }
    if (-not (Get-ChildItem -LiteralPath $data -Force)) { Remove-Item -LiteralPath $data }
}
foreach ($path in @($private,$root)) {
    if (-not (Get-ChildItem -LiteralPath $path -Force)) { Remove-Item -LiteralPath $path }
}
Write-Host 'Service, rule and credentials removed.'
