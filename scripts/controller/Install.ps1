#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [ValidatePattern('^[0-9a-fA-F]{12}$')][string]$Device,
    [ValidateRange(1024,65535)][int]$Port = 52742,
    [string]$LanInterface,
    [switch]$Tailscale
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PairingShortcuts.ps1')
. (Join-Path $PSScriptRoot 'WebRtcFirewall.ps1')
$root = Join-Path $env:ProgramFiles 'CameraController'
$exe = Join-Path $root 'CameraController.Server.exe'
$secrets = Join-Path $root 'private'
$rule = 'CameraController-HTTPS'
$network = 'local'
$address = '127.0.0.1'
$selection = if ($Device) { $Device } else { 'auto' }
if ((Test-Path -LiteralPath $root) -or (Get-Service CameraController -ErrorAction SilentlyContinue) -or
    (Get-NetFirewallRule -Name $rule -ErrorAction SilentlyContinue)) { throw 'Existing CameraController installation or firewall rule. Remove it before reinstalling.' }
if (Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue) { throw 'Port already in use.' }
if ($LanInterface) {
    $profile = Get-NetConnectionProfile -InterfaceAlias $LanInterface
    if ($profile.NetworkCategory -ne 'Private' -or $profile.InterfaceAlias -ne $LanInterface) { throw 'Choose a private network interface by its exact name.' }
    $ips = @(Get-NetIPAddress -InterfaceAlias $LanInterface -AddressFamily IPv4 -AddressState Preferred | Where-Object { -not $_.SkipAsSource })
    if ($ips.Count -ne 1) { throw 'Expected a single preferred IPv4 address.' }
    $address = $ips[0].IPAddress
    $prefix = $ips[0].PrefixLength
    if ($prefix -lt 8 -or $prefix -gt 30) { throw 'Unexpected LAN subnet.' }
    $bytes = [Net.IPAddress]::Parse($address).GetAddressBytes()
    for ($i=0; $i -lt 4; $i++) {
        $bits = [Math]::Max(0,[Math]::Min(8,([int]$prefix - ($i*8))))
        $bytes[$i] = $bytes[$i] -band (255 -shl (8 - $bits))
    }
    $network = ($bytes -join '.') + '/' + $prefix
}
New-Item -ItemType Directory -Path $root | Out-Null
$created = $false
$opened = $false
try {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CameraController.Server.exe') -Destination $exe
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Camera.ps1') -Destination $root
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CameraController.Pair.exe') -Destination $root
    $create = Invoke-CimMethod -ClassName Win32_Service -MethodName Create -Arguments @{
        Name='CameraController'; DisplayName='Camera Controller'; PathName=('"'+$exe+'"')
        ServiceType=[byte]16; ErrorControl=[byte]1; StartMode='Automatic'
        DesktopInteract=$false; StartName='NT AUTHORITY\LocalService'
    }
    if ($create.ReturnValue -ne 0) { throw "Service creation failed ($($create.ReturnValue))." }
    $created = $true
    sc.exe sidtype CameraController unrestricted | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot configure the service SID.' }
    $data = Join-Path $root 'data'
    New-Item -ItemType Directory -Path $data | Out-Null
    icacls.exe $data /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' 'NT SERVICE\CameraController:(OI)(CI)M' | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot secure browser session and preset storage.' }
    sc.exe failure CameraController reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot configure service recovery.' }
    New-Item -ItemType Directory -Path $secrets | Out-Null
    icacls.exe $secrets /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' 'NT SERVICE\CameraController:(OI)(CI)RX' | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot restrict service credentials.' }
    & $exe --initialize $Port $selection $network $address
    if ($LASTEXITCODE) { throw 'Certificate provisioning failed.' }
    if (-not [Diagnostics.EventLog]::SourceExists('CameraController.Server')) {
        New-EventLog -LogName Application -Source 'CameraController.Server'
    }
    Start-Service CameraController
    $ready = $false
    for ($i=0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 500
        $service = Get-CimInstance Win32_Service -Filter "Name='CameraController'"
        if ($service.State -ne 'Running') { throw 'Service stopped. Check the Windows Application log.' }
        if (Get-NetTCPConnection -OwningProcess $service.ProcessId -State Listen -LocalPort $Port -ErrorAction SilentlyContinue) {
            $ready = $true
            break
        }
    }
    if (-not $ready) { throw 'Service did not open its listener.' }
    if ($LanInterface) {
        New-NetFirewallRule -Name $rule -DisplayName 'Camera Controller HTTPS' -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -LocalAddress $address -RemoteAddress $network -InterfaceAlias $LanInterface -Profile Private -Program $exe -Service CameraController | Out-Null
        $opened = $true
    }
    Set-PairingShortcuts -InstallFolder $root
    try { Enable-ControllerVideo -InstallFolder $root -Tailscale:$Tailscale }
    catch { Write-Warning "Could not configure WebRTC. MJPEG remains available. $_" }
    Write-Host "CameraController running at https://${address}:$Port/api/camera ($network)"
    Write-Host "Client credentials are restricted to administrators and the service in $secrets"
} catch {
    Set-PairingShortcuts -InstallFolder $root -Remove
    if ($opened) { Remove-NetFirewallRule -Name $rule }
    if ($created) {
        Stop-Service CameraController -ErrorAction SilentlyContinue
        sc.exe delete CameraController | Out-Null
    }
    foreach ($file in @('private\server.pfx','private\token.txt','private\settings.json','server.cer','Camera.ps1','CameraController.Pair.exe','CameraController.Server.exe')) {
        $path = Join-Path $root $file
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
    if ((Test-Path -LiteralPath $secrets) -and -not (Get-ChildItem -LiteralPath $secrets -Force)) { Remove-Item -LiteralPath $secrets }
    if ($data -and (Test-Path -LiteralPath $data) -and -not (Get-ChildItem -LiteralPath $data -Force)) { Remove-Item -LiteralPath $data }
    if (-not (Get-ChildItem -LiteralPath $root -Force)) { Remove-Item -LiteralPath $root }
    throw
}
