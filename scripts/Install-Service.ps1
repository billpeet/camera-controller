#Requires -RunAsAdministrator
[CmdletBinding()]
param([ValidatePattern('^[A-Fa-f0-9]{12}$')][string]$Device)
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'RallyCheck.exe'
if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw 'Extract the complete RallyCheck zip before installing.' }
if (Get-Service -Name RallyCheck -ErrorAction SilentlyContinue) { throw 'RallyCheck already exists. Run Remove-Service.ps1 first.' }
if (Get-Process -Name RallyCheck -ErrorAction SilentlyContinue) { throw 'Close the interactive RallyCheck console first.' }
$folder = Join-Path $env:ProgramFiles 'RallyCheck'
$exe = Join-Path $folder 'RallyCheck.exe'
if (Test-Path -LiteralPath $folder) { throw "Installation folder already exists. Check $folder before installing." }
$logs = Join-Path $env:ProgramData 'RallyCheck\Logs'
foreach ($path in @((Join-Path $env:ProgramData 'RallyCheck'), $logs)) {
    if (Test-Path -LiteralPath $path) {
        if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link at $path" }
    } else { New-Item -ItemType Directory -Path $path | Out-Null }
}
# The service needs write access only to its log directory.
icacls.exe $logs /grant '*S-1-5-19:(OI)(CI)M' | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not grant Local Service access to logs.' }
New-Item -ItemType Directory -Path $folder | Out-Null
Copy-Item -LiteralPath $source -Destination $exe
$command = '"' + $exe + '"'
if ($Device) { $command += ' --device ' + $Device }
$result = Invoke-CimMethod -ClassName Win32_Service -MethodName Create -Arguments @{
    Name = 'RallyCheck'
    DisplayName = 'RallyCheck camera diagnostics'
    PathName = $command
    ServiceType = [byte]16
    ErrorControl = [byte]1
    StartMode = 'Automatic'
    DesktopInteract = $false
    StartName = 'NT AUTHORITY\LocalService'
}
if ($result.ReturnValue -ne 0) {
    Remove-Item -LiteralPath $exe
    Remove-Item -LiteralPath $folder
    throw "Service creation failed with code $($result.ReturnValue)"
}
Start-Service -Name RallyCheck
Write-Host 'RallyCheck installed. Open http://127.0.0.1:52741/ on this PC.'
Write-Host "Shared video will be tested for 90 seconds on each service start. Reports in $logs"
