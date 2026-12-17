#requires -Version 7.4
# Stable versions must also fit the Windows assembly version fields.
function Get-StableVersion([string]$Value) {
    if ($Value -cnotmatch '\A(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\z' -or
        [Math]::Max([int]$Matches[1], [Math]::Max([int]$Matches[2], [int]$Matches[3])) -gt 65534) {
        throw "Expected a stable X.Y.Z version with components between 0 and 65534"
    }
    return [version]$Value
}

function Write-SignedRelease([string]$Directory, [string]$Version, [string]$Commit, [Security.Cryptography.ECDsa]$Key) {
    $null = Get-StableVersion $Version
    if ($Commit -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Invalid commit' }
    $file = Get-Item -LiteralPath (Join-Path $Directory 'CameraController-win-x64.zip')
    $manifest = [ordered]@{
        schema = 1
        product = 'CameraController'
        channel = 'stable'
        runtime = 'win-x64'
        version = $Version
        commit = $Commit
        createdUtc = [datetime]::UtcNow.ToString('o')
        file = $file.Name
        size = $file.Length
        sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Compress))
    $signature = $Key.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256)
    [IO.File]::WriteAllBytes((Join-Path $Directory 'manifest.json'), $bytes)
    [IO.File]::WriteAllBytes((Join-Path $Directory 'manifest.sig'), $signature)
}

function Read-VerifiedRelease([string]$Directory, [string]$PublicKey, [string]$InstalledVersion) {
    $bytes = [IO.File]::ReadAllBytes((Join-Path $Directory 'manifest.json'))
    $signature = [IO.File]::ReadAllBytes((Join-Path $Directory 'manifest.sig'))
    $key = [Security.Cryptography.ECDsa]::Create()
    try {
        $key.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($PublicKey), [ref]$null)
        if (!$key.VerifyData($bytes, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256)) {
            throw 'Invalid release signature'
        }
    } finally { $key.Dispose() }

    $manifest = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
    if ($manifest.schema -ne 1 -or $manifest.product -cne 'CameraController' -or
        $manifest.channel -cne 'stable' -or $manifest.runtime -cne 'win-x64' -or
        $manifest.file -cne 'CameraController-win-x64.zip' -or
        $manifest.commit -cnotmatch '\A[0-9a-f]{40}\z' -or $manifest.sha256 -cnotmatch '\A[0-9a-f]{64}\z') {
        throw 'Unexpected release metadata'
    }
    $version = Get-StableVersion $manifest.version
    if ($InstalledVersion -and $version -le (Get-StableVersion $InstalledVersion)) {
        throw 'Release must be newer than the installed version'
    }
    $file = Get-Item -LiteralPath (Join-Path $Directory 'CameraController-win-x64.zip') -ErrorAction Stop
    if ($file.Length -le 0 -or $file.Length -ne $manifest.size -or
        (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne $manifest.sha256) {
        throw 'Release package size or SHA-256 mismatch'
    }
    return $manifest
}
