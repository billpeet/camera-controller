<img src="assets/icon.svg" width="64" height="64" alt="">

# Camera Controller

Control a Logitech Rally camera from a browser on a phone or computer.
The Windows 11 service hosts the remote and works before anyone signs in.
Pan, tilt, zoom, save presets and watch live video while sharing the
camera with meeting apps. Video uses WebRTC with MJPEG fallback.

Version 1.3.0 adds an optional [Zoom Workplace remote](CONTROLLER.md#zoom-workplace)
beside the camera controls. Paired browsers can select a scheduled meeting,
control audio and video, switch between Speaking and Singing, and end a meeting.
Zoom control requires an unlocked Windows desktop. An administrator must enable
the helper separately, including after an automatic upgrade. Enabling it grants
Zoom access to all paired browsers and bearer token holders.

## Getting started

1. Download the [latest Windows x64 release](https://github.com/billpeet/camera-controller/releases/latest) and [verify the signed package](RELEASING.md#verify-a-download).
2. Follow the [installation guide](CONTROLLER.md#installation-and-maintenance) on the camera PC. Choose local-only access or a private LAN interface.
3. Open the remote, enter its code in **Camera Pairing** on the camera PC and choose **Activate**.

See the [controller guide](CONTROLLER.md) for optional Tailscale access,
camera sharing and API examples. Review the [WebRTC dependency notices](WebRTC-NOTICES.txt)
for redistribution and use restrictions.

## Automatic updates

Starting with v1.1.0, administrators can [enable unattended updates](CONTROLLER.md#automatic-updates)
from a verified release. The PC checks GitHub at startup and every 15 minutes.
Updates wait for five minutes of camera standby and a closed pairing app.
When the Zoom helper detects a meeting or preview, updates wait for it to finish.
The updater verifies the signed package and rolls back if startup checks fail.

Open **Device settings → Updates** in the paired remote to see the installed
version, latest known release, automatic update setting and last check.
[Refresh status](CONTROLLER.md#check-status-or-disable-updates) reads the latest report from the camera PC.

## Development

[Windows CI](https://github.com/billpeet/camera-controller/actions/workflows/ci.yml)
builds the service, desktop app, embedded SvelteKit remote and diagnostic tools.
It checks the package contents and tests the desktop and browser clients
with a simulated camera. Hardware testing remains a separate step.

Pull requests and ordinary pushes to `master` run tests. Successful development
builds on `master` keep a test ZIP for three days. Only explicit [versioned
releases](RELEASING.md) publish signed packages. CI has no access to camera PCs.

Build on Windows 11 x64 with the .NET 11 SDK from [global.json](global.json), PowerShell 7, pnpm 12 and Node 22.23.1 or later.

```powershell
.\scripts\Build-Controller.ps1
.\tests\Package.ps1
```

This runs hardware-independent checks, publishes a self-contained service and desktop pairing app,
exercises REST, MJPEG and SignalR against a simulated camera, and creates
`artifacts/CameraController-win-x64.zip`. For local development only, set
`CAMERA_TOKEN` to a random string of at least 32 characters and run
`CameraController.Server.exe --simulate`. Simulation listens on loopback
HTTP port 52743 and shows moving colour bars without opening a physical camera.
The Zoom tab uses a simulated calendar and meeting shared by all test browsers.
It never opens Zoom or contacts the installed desktop helper.

For UI development, run `pnpm dev` from `src/web` with the simulator running.
The dev server proxies API calls and WebSockets to the simulator. Run
`CameraController.Pair.exe --simulate 52743` and enter the code shown
in the browser. The simulator uses a separate Windows pipe for each port.
The installed Camera Pairing shortcut connects to the production service.
After a full build, use `pnpm exec playwright install chromium` and
`pnpm test` from `src/web` to run the two-browser test against the packaged
simulator. Set `CHROMIUM_PATH` to use an existing Chromium executable.
Run `./tests/Pairing.ps1` from the repo root in a Windows desktop session to
exercise the packaged WPF window and simulator together.

## RallyCheck diagnostics

RallyCheck tests whether a Logitech Rally connected through its extension kit
can be controlled and shared with a meeting app on Windows 11 x64. Run it
interactively first, then compare with a boot-time Windows service under
Local Service. Follow the [test guide](TEST-GUIDE.txt) on the camera PC.

The dashboard at `http://127.0.0.1:52741/` is restricted to loopback.
It uses an embedded HTML page and periodically requests a JPEG from memory.
This diagnostic build does not install a LAN web server or record video.
The service attempts shared capture for its first 90 seconds. The user
must explicitly send any movement or preset command.

## Build and verify

Use Windows 11 x64, the .NET 11 SDK and PowerShell 7. The smoke test also
uses Node.js to check the embedded JavaScript. The camera PC needs none of
these development tools.

```powershell
.\scripts\Build.ps1
.\tests\Smoke.ps1
```

The build runs the hardware-independent checks, publishes a self-contained
executable, and creates `artifacts/RallyCheck-win-x64.zip`. The smoke test
launches that packaged executable with a deliberately absent camera ID.
It does not install a service, move a camera or open a video stream.

## Implementation notes

- [DirectShow](src/CameraController.Hardware/DirectShow.cs) enumerates video input monikers
  and binds the selected device only for the duration of each command.
- [PTZ control](src/CameraController.Hardware/Ptz.cs) uses Windows IAMCameraControl and
  Logitech extension units through IKsControl. The protocol reference
  was [PTZControl](https://github.com/xMRi/PTZControl). No desktop helper is required.
- [Shared capture](src/RallyCheck/Preview.cs) uses a WinRT MediaFrameReader
  in SharedReadOnly mode and JPEG encoding on the camera PC.
- [Diagnostics](src/RallyCheck/Diagnostics.cs) records timestamped results,
  detects reconnects and serialises camera commands. A successful write
  indicates driver acceptance. Physical movement requires visual confirmation.

## Sharing test

With RallyCheck running, use the camera ID shown on the dashboard to run
the [second camera client](tests/RallyCheck.Peer/Program.cs) in a signed-in
desktop session. This requires the SDK if running from source.

```powershell
dotnet run --project tests/RallyCheck.Peer -c Release -- CAMERA_ID capture
```

Try starting the preview before the second client, then reverse the order.
The client requests MediaCapture ExclusiveControl and, when available,
1280×720. It counts frames for 20 seconds and returns a nonzero exit code
if any one-second interval had no frames. This isolates Windows camera
sharing from application-specific behaviour in Teams or Zoom.

Rally firmware can use different control widths than other Logitech PTZ
models. Query each extension selector's size before writing. A Rally tested
on Windows 11 reported one byte for the preset selector and two bytes for
the video-pipe zoom selector. The native Home command can restore all
three axes. A second zoom write can interfere with a move, so Home sends
only the preset selector. Allow several seconds before checking readback
and verify the result separately from the command acknowledgement.
