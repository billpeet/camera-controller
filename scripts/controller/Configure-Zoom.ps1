#Requires -RunAsAdministrator
# This opt-in grants every paired remote access to the selected user's Zoom session.
[CmdletBinding()]
param([string]$User, [switch]$Disable)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'CameraController'
$helper = Join-Path $root 'ZoomDesktop.ps1'
$marker = Join-Path $root 'private\zoom.sid'
$name = 'CameraController Zoom'
$service = Get-CimInstance Win32_Service -Filter "Name='CameraController'"
if (!$service -or $service.PathName -ne ('"' + (Join-Path $root 'CameraController.Server.exe') + '"')) {
    throw 'Install the Camera Controller service first.'
}
foreach ($path in @($root, (Join-Path $root 'private'), $helper, $marker)) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected installation link.'
    }
}
$exe = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
$arguments = '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -STA -File "' + $helper + '"'
$existing = Get-ScheduledTask -TaskPath '\' | Where-Object TaskName -eq $name
if ($existing -and ($existing.Actions.Count -ne 1 -or $existing.Actions[0].Execute -ne $exe -or
    $existing.Actions[0].Arguments -ne $arguments)) { throw 'Unrelated task has the same name.' }
if (!$Disable) {
    if (!$User) { $User = (Get-CimInstance Win32_ComputerSystem).UserName }
    if (!$User) { throw 'Specify the Zoom user with -User DOMAIN\username.' }
    $sid = [Security.Principal.NTAccount]::new($User).Translate([Security.Principal.SecurityIdentifier])
    if ($sid.Value -in 'S-1-5-18','S-1-5-19','S-1-5-20') { throw 'Select an interactive user.' }
    $source = Join-Path $PSScriptRoot 'ZoomDesktop.ps1'
    if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw 'Missing desktop helper.' }
}
if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }
if ($existing) {
    Stop-ScheduledTask -TaskName $name -TaskPath '\'
    Unregister-ScheduledTask -TaskName $name -TaskPath '\' -Confirm:$false
}
if ($Disable) {
    if (Test-Path -LiteralPath $helper) { Remove-Item -LiteralPath $helper }
    return
}

Copy-Item -LiteralPath $source -Destination $helper -Force
$action = New-ScheduledTaskAction -Execute $exe -Argument $arguments -WorkingDirectory $root
$principal = New-ScheduledTaskPrincipal -UserId $sid.Value -LogonType Interactive -RunLevel Limited
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $User
$options = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName $name -TaskPath '\' -Action $action -Trigger $trigger -Principal $principal -Settings $options | Out-Null
Set-Content -LiteralPath $marker -Value $sid.Value -Encoding Ascii
Start-ScheduledTask -TaskName $name -TaskPath '\'
Write-Host "Zoom control enabled for $User. All paired browsers can now control meetings."
