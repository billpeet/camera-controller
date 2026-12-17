#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$folder = Join-Path $env:ProgramFiles 'RallyCheck'
$exe = Join-Path $folder 'RallyCheck.exe'
$service = Get-CimInstance Win32_Service -Filter "Name='RallyCheck'"
if (-not $service) { Write-Host 'RallyCheck is not installed.'; return }
if ($service.PathName -notmatch ('^"' + [regex]::Escape($exe) + '"( --device [a-fA-F0-9]{12})?$')) {
    throw 'Unexpected service path. No changes made.'
}
Stop-Service -Name RallyCheck
$result = Invoke-CimMethod -InputObject $service -MethodName Delete
if ($result.ReturnValue -ne 0) { throw "Service removal failed with code $($result.ReturnValue)" }
if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe }
if ((Test-Path -LiteralPath $folder) -and -not (Get-ChildItem -LiteralPath $folder -Force)) {
    Remove-Item -LiteralPath $folder
}
Write-Host "RallyCheck removed. Logs retained in $env:ProgramData\RallyCheck\Logs"
