# Requires the .NET 11 SDK, PowerShell 7 and Node 22+ on Windows.
param([string]$Version = '0.0.0-dev')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
Push-Location $root
try {
    Push-Location src/web
    try {
        pnpm install --frozen-lockfile
        if ($LASTEXITCODE) { throw 'Web dependencies failed' }
        pnpm check
        if ($LASTEXITCODE) { throw 'Svelte checks failed' }
        pnpm build
        if ($LASTEXITCODE) { throw 'Web build failed' }
    } finally { Pop-Location }
    dotnet run --project tests/RallyCheck.Tests -c Release
    if ($LASTEXITCODE) { throw 'Hardware checks failed' }
    dotnet run --project tests/CameraController.Tests -c Release
    if ($LASTEXITCODE) { throw 'Worker checks failed' }
    dotnet publish src/CameraController.Server -c Release "-p:Version=$Version" -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o artifacts/server-publish
    if ($LASTEXITCODE) { throw 'Publish failed' }
    dotnet publish src/CameraController.Pair -c Release "-p:Version=$Version" -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o artifacts/pair-publish
    if ($LASTEXITCODE) { throw 'Desktop app publish failed' }
    dotnet run --project tests/CameraController.Updater.Tests -c Release
    if ($LASTEXITCODE) { throw 'Updater checks failed' }
    dotnet publish src/CameraController.Updater -c Release "-p:Version=$Version" -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o artifacts/updater-publish
    if ($LASTEXITCODE) { throw 'Updater publish failed' }
    powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tests/ZoomDesktop.ps1
    if ($LASTEXITCODE) { throw 'Zoom helper checks failed' }
    node tests/controller.mjs $Version
    if ($LASTEXITCODE) { throw 'API checks failed' }
    $files = @('artifacts/server-publish/CameraController.Server.exe','artifacts/pair-publish/CameraController.Pair.exe',
        'artifacts/updater-publish/CameraController.Updater.exe','scripts/controller/Configure-Updates.ps1',
        'scripts/controller/Install.ps1','scripts/controller/Update.ps1','scripts/controller/Remove.ps1',
        'scripts/controller/Configure-Zoom.ps1','scripts/controller/ZoomDesktop.ps1','scripts/controller/GuestCloud.ps1',
        'scripts/controller/PairingShortcuts.ps1','scripts/controller/WebRtcFirewall.ps1',
        'scripts/controller/Camera.ps1','scripts/controller/Open-Tunnel.ps1','CONTROLLER.md','GUEST-ACCESS.md','WebRTC-NOTICES.txt')
    Compress-Archive -LiteralPath $files -DestinationPath artifacts/CameraController-win-x64.zip -CompressionLevel Fastest -Force
    Get-FileHash -LiteralPath artifacts/CameraController-win-x64.zip | Format-List
} finally { Pop-Location }
