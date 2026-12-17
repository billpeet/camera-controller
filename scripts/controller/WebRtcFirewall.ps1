# SRTP and RTCP use one even UDP port per viewer. Only create a rule
# for an existing controller LAN or an explicitly selected tailnet.
function Enable-ControllerVideo {
    param([string]$InstallFolder, [switch]$Tailscale)
    $options = @{
        Direction = 'Inbound'
        Action = 'Allow'
        Protocol = 'UDP'
        LocalPort = @('52750','52752','52754','52756')
        Program = Join-Path $InstallFolder 'CameraController.Server.exe'
        Service = 'CameraController'
        Profile = 'Private'
    }
    $lan = Get-NetFirewallRule -Name 'CameraController-HTTPS' -ErrorAction SilentlyContinue
    if ($lan -and $lan.Enabled -eq 'True' -and !(Get-NetFirewallRule -Name 'CameraController-WebRTC-LAN' -ErrorAction SilentlyContinue)) {
        $address = $lan | Get-NetFirewallAddressFilter
        $interface = ($lan | Get-NetFirewallInterfaceFilter).InterfaceAlias
        if (!$interface -or $interface -contains 'Any' -or $address.LocalAddress -contains 'Any' -or $address.RemoteAddress -contains 'Any') {
            throw 'Expected a restricted Camera Controller LAN rule.'
        }
        New-NetFirewallRule @options -Name 'CameraController-WebRTC-LAN' -DisplayName 'Camera Controller WebRTC (LAN)' -InterfaceAlias $interface -LocalAddress $address.LocalAddress -RemoteAddress $address.RemoteAddress | Out-Null
    }
    if ($Tailscale -and !(Get-NetFirewallRule -Name 'CameraController-WebRTC-Tailscale' -ErrorAction SilentlyContinue)) {
        $ip = @(Get-NetIPAddress -InterfaceAlias Tailscale -AddressFamily IPv4 -AddressState Preferred)
        if ($ip.Count -ne 1 -or $ip[0].IPAddress -notmatch '^100\.(6[4-9]|[7-9]\d|1[01]\d|12[0-7])\.') { throw 'Expected a Tailscale IPv4 address.' }
        New-NetFirewallRule @options -Name 'CameraController-WebRTC-Tailscale' -DisplayName 'Camera Controller WebRTC (Tailscale)' -InterfaceAlias Tailscale -LocalAddress $ip[0].IPAddress -RemoteAddress '100.64.0.0/10' | Out-Null
    }
}
