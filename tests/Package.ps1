# Check the exact archive that CI will publish, including the installer dependencies.
param([string]$Version = '0.0.0-dev')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$path = Join-Path $root 'artifacts/CameraController-win-x64.zip'
$expected = @{
    'CameraController.Server.exe' = 'artifacts/server-publish/CameraController.Server.exe'
    'CameraController.Pair.exe' = 'artifacts/pair-publish/CameraController.Pair.exe'
    'CameraController.Updater.exe' = 'artifacts/updater-publish/CameraController.Updater.exe'
    'Configure-Updates.ps1' = 'scripts/controller/Configure-Updates.ps1'
    'CONTROLLER.md' = 'CONTROLLER.md'
    'GUEST-ACCESS.md' = 'GUEST-ACCESS.md'
    'GuestCloud.ps1' = 'scripts/controller/GuestCloud.ps1'
    'WebRTC-NOTICES.txt' = 'WebRTC-NOTICES.txt'
}
foreach ($file in 'Install','Update','Remove','PairingShortcuts','WebRtcFirewall','Camera','Open-Tunnel','Configure-Zoom','ZoomDesktop') {
    $expected["$file.ps1"] = "scripts/controller/$file.ps1"
}

$zip = [IO.Compression.ZipFile]::OpenRead($path)
try {
    foreach ($entry in $zip.Entries) {
        $name = $entry.FullName
        if (!$expected.ContainsKey($name)) { throw "Unexpected or duplicate ZIP entry $name" }
        $source = Join-Path $root $expected[$name]
        $expected.Remove($name)
        if ($name.EndsWith('.exe')) {
            $product = [Diagnostics.FileVersionInfo]::GetVersionInfo($source).ProductVersion
            if (($product -split '\+')[0] -cne $Version) { throw "$name has version $product, expected $Version" }
        }
        $stream = $entry.Open()
        try { $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
        finally { $stream.Dispose() }
        if ($entry.Length -eq 0 -or $hash -ne (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash) {
            throw "ZIP content mismatch for $name"
        }
        if ($name.EndsWith('.ps1')) {
            $errors = $null
            $null = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$null, [ref]$errors)
            if ($errors.Count) { throw "Cannot parse $name. $errors" }
        }
    }
    if ($expected.Count) { throw "Missing ZIP entries $($expected.Keys -join ', ')" }
    Write-Host "PASS verified all $($zip.Entries.Count) controller package files"
} finally { $zip.Dispose() }

$hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
if ($env:GITHUB_STEP_SUMMARY) {
    "CameraController-win-x64.zip SHA-256 `n`n    $hash" | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
}
Write-Host "SHA-256 $hash"
