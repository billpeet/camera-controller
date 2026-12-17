$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$exe = Join-Path $root 'artifacts\RallyCheck-win-x64\RallyCheck.exe'
$base = 'http://127.0.0.1:52741'
$headers = @{ 'X-RallyCheck' = '1' }
function Assert-Check($expected, $actual, $test) {
    if ($expected -ne $actual) { throw "$test expected $expected, got $actual" }
    Write-Host "PASS $test"
}
function Test-Endpoint($method, $path, $expected, $requestHeaders=$headers) {
    $response = Invoke-WebRequest -Method $method -Uri "$base/$path" -Headers $requestHeaders -SkipHttpErrorCheck
    Assert-Check $expected ([int]$response.StatusCode) "$method $path"
}
if (Get-Process -Name RallyCheck -ErrorAction SilentlyContinue) { throw 'Close RallyCheck before the smoke test.' }
# A deliberately absent device keeps this test independent of local cameras.
$proc = Start-Process -FilePath $exe -ArgumentList '--no-browser --device 000000000000' -PassThru -WindowStyle Hidden
try {
    for ($i=0; $i -lt 30; $i++) {
        if ($proc.HasExited) { throw 'RallyCheck exited early.' }
        try { $page = Invoke-WebRequest "$base/" -TimeoutSec 2; break } catch { Start-Sleep -Milliseconds 300 }
    }
    Assert-Check $true ($page.Content -match '<title>RallyCheck') 'Embedded dashboard'
    [regex]::Match($page.Content, '(?s)<script>(.*?)</script>').Groups[1].Value | node --check
    Assert-Check 0 $LASTEXITCODE 'Dashboard JavaScript parses'
    $state = Invoke-RestMethod "$base/state" -Headers $headers
    Assert-Check 'Interactive' $state.mode 'Interactive mode'
    Assert-Check $null $state.id 'No device selected'
    Test-Endpoint GET state 403 @{}
    Test-Endpoint POST preview/start 403 @{ 'X-RallyCheck'='1'; 'Origin'='https://example.org' }
    Test-Endpoint POST preview/start 200
    Test-Endpoint POST preview/renew 200
    Test-Endpoint GET frame 204
    Test-Endpoint POST preview/stop 200
    Test-Endpoint POST camera/000000000000/save/1 400
    Test-Endpoint POST camera/000000000000/recall/9 400
    Test-Endpoint POST camera/000000000000/wrong/0 400
    Test-Endpoint POST camera/000000000000/probe/0 409
    Test-Endpoint POST mark/both-live 200
    $report = Invoke-WebRequest "$base/report" -Headers $headers
    Assert-Check $true ($report.Content -match 'both-live') 'Report includes observation'
    foreach ($script in 'Install-Service.ps1','Remove-Service.ps1') {
        $errors = $null
        $null = [Management.Automation.Language.Parser]::ParseFile((Join-Path (Split-Path $exe) $script), [ref]$null, [ref]$errors)
        Assert-Check 0 $errors.Count "$script parses"
    }
} finally {
    if (-not $proc.HasExited) { Stop-Process -InputObject $proc }
}
