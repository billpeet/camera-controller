# Use an SSH host or user@host with an authorised key.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_][A-Za-z0-9_.@-]*$')][string]$Destination,
    [ValidateRange(1024,65535)][int]$Port = 52746
)
$ErrorActionPreference = 'Stop'
if (Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue) {
    throw "Local port $Port is in use. Choose another with -Port."
}
$tunnel = Start-Process -FilePath ssh.exe -ArgumentList "-o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=30 -N -L 127.0.0.1:${Port}:127.0.0.1:52742 $Destination" -WindowStyle Hidden -PassThru
try {
    $online = $false
    for ($i=0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 500
        if ($tunnel.HasExited) { throw 'Check the SSH destination and key.' }
        if (Get-NetTCPConnection -State Listen -LocalPort $Port -OwningProcess $tunnel.Id -ErrorAction SilentlyContinue) { $online=$true; break }
    }
    if (-not $online) { throw 'SSH tunnel did not start.' }
    $url = "https://127.0.0.1:$Port/"
    Write-Host "Remote at $url"
    Start-Process -FilePath $url
    Write-Host 'For a new device, enter the browser code in Camera Pairing on the camera PC.'
    Read-Host 'Press Enter to close the tunnel' | Out-Null
} finally {
    if (-not $tunnel.HasExited) { Stop-Process -InputObject $tunnel }
}
