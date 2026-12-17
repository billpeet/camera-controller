#requires -Version 7.4
param([Parameter(Mandatory)][string]$Directory, [string]$InstalledVersion)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Release.ps1"
$publicKey = Get-Content -Raw -LiteralPath "$PSScriptRoot/public-key.txt"
Read-VerifiedRelease (Resolve-Path -LiteralPath $Directory).Path $publicKey $InstalledVersion
