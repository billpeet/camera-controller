#requires -Version 7.4
param([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/Release.ps1"
$versionNumber = Get-StableVersion $Version
$tag = "v$Version"
$repo = $env:GITHUB_REPOSITORY
$head = gh api "repos/$repo/commits/master" --jq .sha
if ($env:GITHUB_REF -cne 'refs/heads/master' -or $env:GITHUB_SHA -cne $head) {
    throw 'Only the current master commit can be released'
}
$tags = gh api "repos/$repo/git/matching-refs/tags/$tag" --jq '.[].ref'
if ($tags -ccontains "refs/tags/$tag") {
    $target = gh api "repos/$repo/commits/$tag" --jq .sha
    if ($target -cne $head) { throw 'Tag points to another commit' }
}
foreach ($existing in (gh api "repos/$repo/releases" --paginate --jq '.[] | select(.draft == false and .prerelease == false) | .tag_name')) {
    if ($versionNumber -le (Get-StableVersion $existing.TrimStart('v'))) {
        throw "Release must be newer than $existing"
    }
}

$assets = @('CameraController-win-x64.zip','manifest.json','manifest.sig') | ForEach-Object { Join-Path $Directory $_ }
gh release create $tag @assets --draft --target $head --title "Camera Controller $tag" --notes "Windows x64. See [installation](https://github.com/$repo/blob/$tag/CONTROLLER.md) and [signature verification](https://github.com/$repo/blob/$tag/RELEASING.md#verify-a-download)."
# Verify the hosted bytes before making the release visible.
$check = Join-Path $env:RUNNER_TEMP 'release-check'
gh release download $tag --dir $check
$verified = & "$PSScriptRoot/Verify-Release.ps1" -Directory $check
if ($verified.version -cne $Version -or $verified.commit -cne $head) { throw 'Wrong release downloaded' }
gh release edit $tag --draft=false --latest
