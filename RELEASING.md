# Stable Windows releases

## Verify a download

Use PowerShell 7.4 or later and a trusted checkout containing the verification
scripts and public key. Download all three assets into an empty directory.
The verifier reads the key from the checkout. Never accept a replacement
key supplied by a download server.

```powershell
$base = 'https://github.com/billpeet/camera-controller/releases/latest/download'
$dir = New-Item -ItemType Directory -Path ./download
foreach ($name in 'manifest.json','manifest.sig','CameraController-win-x64.zip') {
    Invoke-WebRequest "$base/$name" -OutFile (Join-Path $dir.FullName $name)
}
./scripts/release/Verify-Release.ps1 -Directory $dir.FullName
```

Check the returned version and commit before extracting. For an upgrade,
pass `-InstalledVersion X.Y.Z` to reject older or identical versions.
If a release changed during download, retry with a fresh directory.
For a fixed version use `releases/download/vX.Y.Z` in place of
`releases/latest/download`. No GitHub API access or account is needed.

The detached signature covers the exact UTF-8 bytes of `manifest.json`.
It uses ECDSA P-256 with SHA-256 and a raw 64-byte IEEE P1363 signature.
The schema 1 manifest identifies the stable Windows x64 product, version,
source commit, UTC creation time, ZIP name, byte count and SHA-256.
Verification checks the signature before parsing the manifest and hashes
the ZIP before extraction. This signs the package via its manifest.
The individual executables have no Authenticode signature.

## Cut a release

Open [Windows CI](https://github.com/billpeet/camera-controller/actions/workflows/ci.yml),
choose **Run workflow** on `master` and enter a new version such as
`1.2.3`. An empty version runs development CI. Alternatively, push a
`vX.Y.Z` tag at the current tip of `master`. The tag workflow dispatches
the same build on `master`. Use one method per release.

Each component must be a decimal integer from 0 through 65534 with no
leading zeroes. Prerelease suffixes and build metadata are rejected.
All three executables and the authenticated health endpoint report the
requested version. Development packages report `0.0.0-dev`.

After the Windows suite passes, a separate job downloads the tested ZIP,
signs the manifest and checks it against the pinned key. Publication
requires the current tip of `master`, a matching tag if one exists and
a higher version than all published stable releases. GitHub creates the
tag on publication if needed. The job downloads and verifies the draft
assets before marking the release latest. Inspect failed runs for an
unpublished draft before retrying. Never replace a published version.
Versioned builds test service installation, scheduled task registration and
offline recovery on a disposable Windows runner. After publication, enrolled
PCs can install the signed version automatically when idle.

## Signing key administration

Restrict the GitHub `release` environment to the `master` branch.
Only the signing step needs its `RELEASE_SIGNING_KEY` secret, a base64
PKCS#8 private key. The trusted public key in
[`public-key.txt`](scripts/release/public-key.txt) is base64 DER SubjectPublicKeyInfo.
Review workflow and signing code changes as carefully as changes to the
key itself. Restrict repository write access to trusted maintainers.

For planned rotation, generate a fresh pair, distribute the new public
key through a trusted update signed by the old key, then switch the
environment secret and signing verifier. Keep old public keys for
historical packages. If the signing secret is lost or compromised,
suspend releases and distribute a new trust anchor independently.
