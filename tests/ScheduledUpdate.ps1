#Requires -RunAsAdministrator
# Only on a disposable GitHub-hosted Windows release runner.
$ErrorActionPreference = 'Stop'
if ($env:TEST_RUNNER -ne 'github-hosted' -or !$env:VERSION) { throw 'Disposable release runner required.' }
$root = Join-Path $env:ProgramFiles 'CameraController'
$name = 'CameraController Update'
if ((Test-Path -LiteralPath $root) -or (Get-Service CameraController -ErrorAction SilentlyContinue) -or
    (Get-ScheduledTask -TaskPath '\' | Where-Object TaskName -eq $name)) { throw 'Existing controller or task.' }

$package = Join-Path $env:RUNNER_TEMP 'controller-package'
Expand-Archive -LiteralPath "$PSScriptRoot\..\artifacts\CameraController-win-x64.zip" -DestinationPath $package
$work = Join-Path $root 'updates'
$state = Join-Path $work 'status.json'
function Invoke-UpdateTask([string]$Expected) {
    $last = (Get-ScheduledTaskInfo -TaskName $name).LastRunTime
    Start-ScheduledTask -TaskName $name
    for ($i=0; $i -lt 120; $i++) {
        Start-Sleep -Milliseconds 1000
        if ((Get-ScheduledTask -TaskName $name).State -ne 'Ready') { continue }
        $info = Get-ScheduledTaskInfo -TaskName $name
        # State and result are separate snapshots. SCHED_S_TASK_RUNNING can
        # still be visible briefly while Task Scheduler publishes the exit code.
        if ($info.LastRunTime -gt $last -and $info.LastTaskResult -ne 0x41301) {
            if ($info.LastTaskResult -ne 0) { throw "Scheduled updater failed ($($info.LastTaskResult))." }
            $result = Get-Content -LiteralPath $state -Raw | ConvertFrom-Json
            if ($result.status -ne $Expected -or $result.installed -ne $env:VERSION -or $result.pending) {
                throw "Unexpected updater state $($result.status)"
            }
            return
        }
    }
    throw 'Timed out waiting for updater.'
}

& "$package\Install.ps1"
try {
    & "$package\Configure-Updates.ps1"
    $task = Get-ScheduledTask -TaskName $name
    if ($task.Triggers.Count -ne 2 -or 'PT15M' -notin $task.Triggers.Repetition.Interval -or
        $task.Principal.UserId -notin 'SYSTEM','S-1-5-18','NT AUTHORITY\SYSTEM') { throw 'Task registration mismatch.' }
    Invoke-UpdateTask Current
    $report = & "$root\Camera.ps1" -Action updates
    if (!$report.automatic -or $report.status -ne 'Current' -or $report.installed -ne $env:VERSION -or
        !$report.checkedUtc -or !$report.latest) { throw 'The service did not report the SYSTEM update check.' }
    Write-Host 'PASS SYSTEM task, signed release check and installed version'

    # Simulate loss of power during a swap with no usable service.
    $backup = New-Item -ItemType Directory -Path "$work\backups\$env:VERSION" -Force
    foreach ($file in 'CameraController.Server.exe','CameraController.Pair.exe','Camera.ps1') {
        Copy-Item -LiteralPath "$root\$file" -Destination $backup.FullName
    }
    $before = (Get-FileHash "$root\Camera.ps1").Hash
    Stop-Service CameraController
    @{ status='Installing'; pending=@{ previous=$env:VERSION; target='65534.0.0' } } |
        ConvertTo-Json | Set-Content -LiteralPath $state -Encoding Ascii
    Set-Content -LiteralPath "$root\Camera.ps1" -Value '# Simulated partial update'
    Invoke-UpdateTask RolledBack
    if ((Get-Service CameraController).Status -ne 'Running' -or (Get-FileHash "$root\Camera.ps1").Hash -ne $before) {
        throw 'Failed to restore the service.'
    }
    Write-Host 'PASS scheduled task restored files, restarted the service and verified HTTPS health'
    $report = & "$root\Camera.ps1" -Action updates
    if ($report.status -ne 'RolledBack' -or $report.quarantined -ne '65534.0.0' -or
        $report.PSObject.Properties['error'] -or $report.PSObject.Properties['pending']) { throw 'Unexpected rollback report.' }
    & "$package\Configure-Updates.ps1" -Disable
    $report = & "$root\Camera.ps1" -Action updates
    if ($report.status -ne 'Disabled' -or $report.automatic -ne $false) { throw 'Disabled task reported as enabled.' }
    Write-Host 'PASS authenticated update reports while enabled, rolled back and disabled'
} finally {
    & "$package\Remove.ps1"
}
if ((Test-Path -LiteralPath $work) -or (Get-ScheduledTask -TaskPath '\' | Where-Object TaskName -eq $name)) {
    throw 'Update task or work directory survived uninstall.'
}
Write-Host 'PASS updater cleanup'
