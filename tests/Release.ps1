#requires -Version 7.4
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../scripts/release/Release.ps1"

function Assert-Rejected([scriptblock]$Action, [string]$Expected) {
    try { & $Action }
    catch {
        if ($_.Exception.Message -notlike "*$Expected*") { throw }
        return
    }
    throw "Expected rejection matching $Expected"
}
foreach ($value in 'v1.2.3','1.02.3','1.0','0.0.1-rc.1','1.0.1+build','65535.1.2',"1.2.3`n",'') {
    Assert-Rejected { Get-StableVersion $value } 'stable'
}

$dir = [IO.Directory]::CreateTempSubdirectory()
$key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    $pub = [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo())
    $zip = Join-Path $dir.FullName 'CameraController-win-x64.zip'
    [IO.File]::WriteAllText($zip, 'test')
    Write-SignedRelease $dir.FullName '1.10.0' ('a' * 40) $key
    $verified = Read-VerifiedRelease $dir.FullName $pub '1.9.9'
    if ($verified.version -cne '1.10.0') { throw 'Unexpected version' }
    Assert-Rejected { Read-VerifiedRelease $dir.FullName $pub '1.10.0' } 'newer'
    Assert-Rejected { Read-VerifiedRelease $dir.FullName $pub '2.0.0' } 'newer'
    Assert-Rejected { & "$PSScriptRoot/../scripts/release/Verify-Release.ps1" $dir.FullName } 'signature'
    [IO.File]::WriteAllText($zip, 'edit')
    Assert-Rejected { Read-VerifiedRelease $dir.FullName $pub } 'SHA-256'
    [IO.File]::WriteAllText($zip, 'test')
    foreach ($name in 'manifest.sig','manifest.json') {
        $path = Join-Path $dir.FullName $name
        $original = [IO.File]::ReadAllBytes($path)
        [IO.File]::AppendAllText($path, ' ')
        Assert-Rejected { Read-VerifiedRelease $dir.FullName $pub } 'signature'
        [IO.File]::WriteAllBytes($path, $original)
    }
    Write-Host 'PASS stable versions, signatures, wrong key, replay, downgrade and tampering'
} finally {
    $key.Dispose()
    $dir.Delete($true)
}
