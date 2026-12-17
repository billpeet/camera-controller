#Requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$Disable, [switch]$Remove)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'CameraController'
$work = Join-Path $root 'updates'
$exe = Join-Path $work 'CameraController.Updater.exe'
$name = 'CameraController Update'
$service = Get-CimInstance Win32_Service -Filter "Name='CameraController'"
if (-not $service -or $service.PathName -ne ('"' + (Join-Path $root 'CameraController.Server.exe') + '"')) {
    throw 'Expected the installed CameraController service.'
}
foreach ($path in @($root, $work)) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected updater directory link.'
    }
}
$task = Get-ScheduledTask -TaskPath '\' | Where-Object TaskName -eq $name
if ($task -and ($task.Actions.Count -ne 1 -or $task.Actions[0].Execute -ne $exe -or $task.Actions[0].Arguments -ne '--run')) {
    throw 'An unrelated scheduled task has the same name.'
}
if ($task -and $task.State -in 'Running','Queued') { throw 'Wait for the update check to finish.' }
if (-not ($Disable -or $Remove)) {
    $source = Join-Path $PSScriptRoot 'CameraController.Updater.exe'
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw 'Missing updater executable.' }
    $settings = Get-Content -LiteralPath (Join-Path $root 'private\settings.json') -Raw | ConvertFrom-Json
    $health = & (Join-Path $root 'Camera.ps1') -Server "https://127.0.0.1:$($settings.Port)" -Action health
    if (-not $health.running -or $health.simulation -or $null -eq $health.updateReady -or
        $health.version -cnotmatch '^\d+\.\d+\.\d+$') { throw 'Install a stable controller with update support first.' }
    if (-not (Test-Path -LiteralPath $work)) { New-Item -ItemType Directory -Path $work | Out-Null }
    icacls.exe $work /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' 'NT SERVICE\CameraController:(OI)(CI)RX' | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot protect the updater folder.' }
}

$guard = $null
if (Test-Path -LiteralPath $work) {
    $guard = [IO.File]::Open((Join-Path $work 'update.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
}
try {
    $state = Join-Path $work 'status.json'
    if ((Test-Path -LiteralPath $state) -and (Get-Content -LiteralPath $state -Raw | ConvertFrom-Json).pending) {
        throw 'An update is pending recovery. Run the existing task before reconfiguring.'
    }
    if ($Disable -or $Remove) {
        if ($task) { Unregister-ScheduledTask -TaskName $name -TaskPath '\' -Confirm:$false }
        if ($guard -and !$Remove) { Set-Content -LiteralPath (Join-Path $work 'schedule.txt') -Value 'disabled' -Encoding Ascii }
    } else {
        Copy-Item -LiteralPath $source -Destination "$exe.new" -Force
        Move-Item -LiteralPath "$exe.new" -Destination $exe -Force
        $action = New-ScheduledTaskAction -Execute $exe -Argument '--run' -WorkingDirectory $work
        $triggers = @(
            New-ScheduledTaskTrigger -AtStartup
            New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 15)
        )
        $options = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 15)
        Register-ScheduledTask -TaskName $name -TaskPath '\' -User 'SYSTEM' -RunLevel Highest -Action $action -Trigger $triggers -Settings $options -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $work 'schedule.txt') -Value 'enabled' -Encoding Ascii
    }
} finally {
    if ($guard) { $guard.Dispose() }
}
if ($Remove -and (Test-Path -LiteralPath $work)) {
    $expected = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'CameraController\updates'
    if ((Resolve-Path -LiteralPath $work).Path -ne $expected) { throw 'Unexpected updater location.' }
    Remove-Item -LiteralPath $work -Recurse -Force
}
