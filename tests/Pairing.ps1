# Run after Build-Controller.ps1 in a Windows desktop session with PowerShell 7.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$serverExe = Join-Path $root 'artifacts\server-publish\CameraController.Server.exe'
$exe = Join-Path $root 'artifacts\pair-publish\CameraController.Pair.exe'
$base = 'http://127.0.0.1:52747'
if (Get-NetTCPConnection -LocalPort 52747 -State Listen -ErrorAction SilentlyContinue) { throw 'Test port already in use' }
$previous = $env:CAMERA_TOKEN
try {
    $env:CAMERA_TOKEN = [Guid]::NewGuid().ToString('N')
    $server = Start-Process -FilePath $serverExe -ArgumentList '--simulate','52747' -WindowStyle Hidden -PassThru
} finally { $env:CAMERA_TOKEN = $previous }
try {
    $deadline = (Get-Date).AddSeconds(15)
    do {
        if ($server.HasExited) { throw 'Simulator stopped' }
        try {
            $challenge = Invoke-RestMethod -Uri "$base/api/pair/start" -Method Post -Headers @{Origin=$base}
            break
        } catch {
            if ((Get-Date) -ge $deadline) { throw }
            Start-Sleep -Milliseconds 200
        }
    } while ($true)
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
    $app=Start-Process -FilePath $exe -WindowStyle Hidden -ArgumentList '--simulate','52747' -PassThru
    try {
        $deadline=(Get-Date).AddSeconds(12)
        do {
            Start-Sleep -Milliseconds 180
            $app.Refresh()
            if ($app.HasExited) { throw "Camera Pairing exited with $($app.ExitCode)" }
        } while ($app.MainWindowHandle -eq [IntPtr]::Zero -and (Get-Date) -lt $deadline)
        if($app.MainWindowHandle -eq [IntPtr]::Zero){throw 'No app window'}
        $window=[Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
        $search=[Windows.Automation.TreeScope]::Descendants
        function Find-PairingElement([string]$id) {
            $window.FindFirst($search,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$id))
        }
        $text=Find-PairingElement 'Code'
        $button=Find-PairingElement 'Approve'
        if(!$text -or !$button){throw 'Missing fields'}
        $text.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($challenge.code)
        $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $deadline = (Get-Date).AddSeconds(8)
        do {
            Start-Sleep -Milliseconds 150
            $status = $window.FindFirst($search,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'Device approved'))
        } while (!$status -and (Get-Date) -lt $deadline)
        if (!$status) { throw 'No success message' }
        $body = @{ticket=$challenge.ticket; remember=$false} | ConvertTo-Json
        $response = Invoke-WebRequest -Uri "$base/api/pair/poll" -Method Post -Headers @{Origin=$base} -ContentType 'application/json' -Body $body
        if ($response.StatusCode -ne 204) { throw 'Ticket was not approved' }
        Write-Host 'PASS packaged WPF window, code entry, confirmation and browser sign-in'
    } finally {
        if (!$app.HasExited) { Stop-Process -Id $app.Id }
    }
} finally {
    if (!$server.HasExited) { Stop-Process -Id $server.Id }
}
