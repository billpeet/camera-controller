$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$publish = Join-Path $root 'artifacts\publish'
$package = Join-Path $root 'artifacts\RallyCheck-win-x64'
$zip = "$package.zip"
dotnet run --project "$root\tests\RallyCheck.Tests" -c Release
if ($LASTEXITCODE) { throw 'Tests failed' }
dotnet publish "$root\src\RallyCheck" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o $publish
if ($LASTEXITCODE) { throw 'Publish failed' }
New-Item -ItemType Directory -Path $package -Force | Out-Null
$files = @("$publish\RallyCheck.exe", "$PSScriptRoot\Install-Service.ps1", "$PSScriptRoot\Remove-Service.ps1", "$root\TEST-GUIDE.txt")
Copy-Item -LiteralPath $files -Destination $package -Force
$contents = $files | ForEach-Object { Join-Path $package (Split-Path $_ -Leaf) }
Compress-Archive -LiteralPath $contents -CompressionLevel Fastest -DestinationPath $zip -Force
Get-FileHash -LiteralPath $zip -Algorithm SHA256 | Format-List
