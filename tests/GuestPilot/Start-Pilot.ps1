# Run under the Windows user who saved the credentials. No services or firewall rules.
#Requires -Version 7.2
param([ValidateRange(1,120)][int]$Minutes = 60)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$config = Get-Content private/config.json -Raw | ConvertFrom-Json
$simulator = (Resolve-Path bin/Debug/net11.0-windows10.0.22621.0/win-x64/GuestPilot.exe).Path
$connector = (Resolve-Path bin/cloudflared.exe).Path
function Read-PilotCredential($File) {
    Get-Content -LiteralPath $File | ConvertTo-SecureString | ConvertFrom-SecureString -AsPlainText
}
function Start-PilotProcess($Executable, $Arguments, $Name, $Variables) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable, $Arguments)
    $start.WorkingDirectory = $PSScriptRoot
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($key in $Variables.Keys) { $start.Environment[$key] = $Variables[$key] }
    $child = [Diagnostics.Process]::Start($start)
    $child.Id | Set-Content "private/$Name.pid"
    return $child
}
$server = $null
$tunnel = $null
try {
    $server = Start-PilotProcess $simulator '--cloudflare' 'server' @{
        PILOT_HOST=$config.host; PILOT_EMAIL=$config.email; PILOT_TEAM=$config.team
        PILOT_AUD=$config.aud; PILOT_TURN_ID=$config.turn_id
        PILOT_TURN_SECRET=(Read-PilotCredential 'private/turn.txt')
    }
    Start-Sleep -Seconds 2
    if ($server.HasExited) { throw 'Simulator failed to start.' }
    $tunnel = Start-PilotProcess $connector 'tunnel --no-autoupdate run' 'connector' @{
        TUNNEL_TOKEN=(Read-PilotCredential 'private/tunnel.txt')
    }
    $end = [DateTimeOffset]::Now.AddMinutes($Minutes)
    $end.ToString('o') | Set-Content private/until.txt
    while ([DateTimeOffset]::Now -lt $end -and !$server.HasExited -and !$tunnel.HasExited) {
        Start-Sleep -Seconds 2
    }
} finally {
    foreach ($child in @($tunnel,$server)) {
        if ($child -and !$child.HasExited) { $child.Kill() }
    }
}
