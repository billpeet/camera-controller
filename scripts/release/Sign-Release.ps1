#requires -Version 7.4
param([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Release.ps1"
$key = [Security.Cryptography.ECDsa]::Create()
try {
    $key.ImportPkcs8PrivateKey([Convert]::FromBase64String($env:RELEASE_SIGNING_KEY), [ref]$null)
    Remove-Item Env:RELEASE_SIGNING_KEY
    Write-SignedRelease (Resolve-Path -LiteralPath $Directory).Path $Version $env:GITHUB_SHA $key
} finally { $key.Dispose() }
& "$PSScriptRoot/Verify-Release.ps1" -Directory $Directory
