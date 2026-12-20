# Camera Controller

The Windows service controls one Logitech Rally and hosts the SvelteKit remote, WebRTC and MJPEG previews, REST API and SignalR hub.

## Install Room Controller as a web app

Open the remote in a regular browser window using a trusted HTTPS address. The
Tailscale Serve URL is a good choice if configured. On the LAN the certificate
must be trusted and match the address. Bypassing a certificate warning can
prevent installation.

Choose **Install app** on the pairing screen or under **Device settings** (…)
if already paired. When the browser offers an install prompt, confirm it.
You can also install directly from the browser.

- **Android** — In Chrome, select **⋮ → Add to Home screen → Install**.
- **iPhone or iPad** — In Safari, select **Share → Add to Home Screen**. Leave **Open as Web App** on if shown, then tap **Add**.
- **Windows or Linux** — In Chrome or Edge, select the install icon in the address bar.
- **Mac** — Use Chrome or Edge as above, or select **File → Add to Dock** in Safari.

Launch **Room Controller** from the new icon. If the app has separate browser
storage, pair it using the code shown inside the app. The icon opens the same
address each time, so keep Tailscale connected when using a Tailscale URL.
If the PC is unreachable after a successful first visit, the app offers **Try
again**. The service worker never saves camera feeds, meeting details or pairing
codes and never queues commands. Reopen the app to load a controller update.

## Pair a browser

1. Open `https://<camera-ip>:52742/` on the private LAN or the HTTPS address shown by `tailscale serve status` if configured. For the self-signed LAN certificate, verify its SHA-256 fingerprint against `Get-FileHash 'C:\Program Files\CameraController\server.cer'` on the camera PC before trusting it. Pair separately for each hostname.
2. Leave the page open. It shows a six-digit code that expires in five minutes. Choose **Remember this device for 30 days** before approval if desired.
3. On the camera PC, open **Camera Pairing** from the desktop or Start menu. Type the digits and select **Pair device**. The browser connects automatically. Use **Pair another device** to approve another browser, or close the app.
4. Choose **Activate** to view and control the camera. Tap an arrow for a small adjustment or hold it to move continuously. **Stop** ends manual motion. **Standby** releases the shared camera session for everyone.

Only approve codes you see on a browser you trust. Anyone signed in interactively to the camera PC can approve a device without elevation. The app uses a local Windows named pipe that denies network logons. The service keeps working when the app closes and before Windows sign-in. Previously paired devices keep their existing sessions when you update.

If the code expires, select **Get a new code**. Refreshing the page starts a separate request. If the service restarts, pending requests expire. The optional `Open-Tunnel.ps1 -Destination user@host` script can open a temporary SSH tunnel. Pairing follows the same steps over that tunnel.

**Edit** lets you name a slot independently of saving a position. Names are shared between browsers and stored under the installation's data folder. To replace a physical preset, activate the camera, frame the shot, choose **Edit**, select a slot, choose **Save current camera position** and confirm the overwrite. Recall by selecting the preset with Edit off. Keyboard controls are arrows, +/−, H, 1–8, Escape and ? for help.

Pairing grants access to live video and camera control, including overwriting presets. The cookie is HttpOnly and SameSite Strict. The session lasts up to 12 hours by default, or 30 days if remembered. Choose **Unpair this device** under device settings to sign out on this browser. Neither the browser nor Camera Pairing needs the administrator token.

## Zoom Workplace

Zoom control is optional and disabled by default. **Every paired browser, including previously
approved devices, and every bearer token holder gains access to the agenda, audio, video and
meeting controls when you enable it.** A user signed in to the PC can approve more devices.
Only enable this feature if all those users and devices should be able to start and end meetings.

The camera service still works before Windows sign-in. Zoom control needs a signed-in,
unlocked Windows desktop running the English Zoom Workplace client. The helper uses
Windows accessibility controls from Zoom Workplace 7.2.5 and the 12-hour English agenda.
It does not store Zoom credentials or require Zoom Rooms. Client updates, prompts,
minimised windows and alternate layouts can make controls unavailable.

### Enable or disable the helper

Install or update the service from a package containing both Zoom scripts. From that
extracted package, run the following in an elevated PowerShell window with the
intended Zoom user signed in to the console.

```powershell
.\Configure-Zoom.ps1
```

Use `-User 'DOMAIN\username'` to explicitly select a different account. The script installs
a limited, interactive **CameraController Zoom** task at logon and starts it immediately.
It runs Windows PowerShell 5.1 as the selected user. A local named pipe connects the
helper to the service. No additional network ports are opened. Sign in to Zoom on the PC.

Run `.\Configure-Zoom.ps1 -Disable` from the package to remove the task and helper.
This leaves Zoom and the camera service running. Automatic updates preserve the helper.
Re-run the configuration script from a newer verified package to upgrade the helper.

### Operate a meeting

1. Choose **Zoom** in the paired remote. This pauses the camera preview on this browser.
   **Camera** returns to the existing controls. Camera standby and Zoom video are independent.
2. Select **Load meetings** to open the Meetings tab on the PC and read its loaded agenda.
   Review the title and time in the PC’s time zone. Select **Start** or **Join**, then confirm.
   The helper rechecks the calendar row and event card before pressing the button.
   **New meeting** appears when Zoom exposes that action on its Home tab.
3. **Zoom may start cloud recording automatically.** Zoom settings can also enable audio
   and video immediately. When Zoom shows a preview, **Continue muted** checks that
   the microphone and video are off before accepting it. Handle any other prompts on the PC.
4. Use the microphone and video buttons to change the local participant’s media.
   **Speaking** selects Noise removal. **Singing** selects Original sound for musicians.
   Enable that option in Zoom audio settings first. Switch back to Speaking afterwards.
   While muted, Zoom may hide the active mode. Use the refresh button to check the audio
   menu. A last verified mode is historical and may have changed on the desktop.
5. Hosts can choose **End** and confirm **End for everyone**. If a command is unconfirmed,
   check the PC before retrying. Closing a browser leaves the meeting running.

This integration is experimental. Validate it with a private test meeting before use.
A live test with Zoom Workplace 7.2.5 verified a scheduled meeting with only the host
present. The controller opened the meeting preview, joined muted with video off, switched
both media devices on and off, changed microphone modes in both directions and ended
the meeting. Recurring meetings, external hosts and ending a group meeting remain untested.

Only meetings with an enabled Start or Join button are listed. If Zoom hides that button
in an upcoming agenda row, the helper briefly opens the event details on the PC to check
the title, time and available action. Loading the list never starts or joins a meeting.
The helper rejects ambiguous or changed cards. Other paired operators see status changes
within a few seconds while their Zoom tab is visible. The microphone and video may
briefly show as unknown while Zoom loads
the meeting toolbar. The remote does not control cloud recording. Check recording status
in Zoom on the PC.

### Zoom API

Authenticated `GET /api/zoom` returns the desktop or meeting state. Send JSON to
`POST /api/zoom` with an `action` and the fields below. Use the latest response identifiers.
They refer to observed Zoom windows or calendar entries and are unrelated to Zoom invite IDs.

| Action | Required fields |
| --- | --- |
| `open`, `agenda` | None |
| `startScheduled` | `target` from the agenda row’s `key`, `confirm: true` |
| `startInstant`, `confirmStart`, `end` | `target` from the current `session`, `confirm: true` |
| `mute`, `unmute`, `videoOn`, `videoOff`, `speaking`, `singing`, `readMode` | `target` from the meeting’s `session` |

Check the returned state before assuming success. HTTP 409 indicates a busy helper,
a stale target or an action that Zoom did not confirm. Never automatically retry a start or end.

## Live preview

**Activate** makes live video available to every paired browser and authorised API client. The **Live** badge appears after the browser decodes a frame. The lower-left label shows the transport and resolution. The full image fits inside the preview, including when another application changes the camera format.

WebRTC sends encrypted VP8 video directly to up to four browsers, targeting 20 frames per second at up to 1280 × 720. The camera or a meeting app determines the available source resolution. If a viewer cannot establish WebRTC, receives no frames for 4.5 seconds or arrives when the four ports are occupied, the remote switches to MJPEG over HTTPS at up to 10 frames per second and 960 pixels wide. Hide and show the preview to try WebRTC again.

Use the eye button to hide or show video on this browser. Background tabs stop requesting frames. **Standby** ends the controller's feed for everyone. The controller also returns to standby after about 60 seconds without a control command, even while someone is watching. Choose **Activate** to start again.

The service opens one shared read-only camera session and encodes each format only when viewers need it. Another app can keep the Rally running independently. There is no audio capture, recording, public STUN server or TURN relay.

### Sharing the Rally with Zoom on Windows

If the remote works before a meeting but cannot activate while Zoom video is on,
search Zoom Workplace settings for **Video capturing method** and select **Media
Foundation**. Leave the rendering and screen capture settings unchanged.

When a brief interruption is acceptable, stop your video in Zoom, choose **Activate**
on the remote's Camera tab, wait for **Live**, then start video in Zoom again. This
lets the controller open a shared Windows stream first. You can also activate the
remote before starting Zoom video at the beginning of a meeting.

Windows can report `0xC00D3704` when it lacks resources for a second stream.
Earlier controller builds may show `0x8013153B` after waiting for a frame that
never arrives. The controller never stops Zoom video automatically to resolve this.

If the Windows Application log shows `OutputFormatNotSupported`, Windows refused
the requested preview format. Older releases display this as `Driver rejected
activate (0x80131509)`. The controller retries using the shared stream’s native
format. When another app has selected MJPEG, Windows may provide compressed
frames only. The controller decodes them in memory without changing the other
app’s stream. If the format is still unusable, the remote stays connected so
you can retry using the sequence above.

## Using the installed service

Open administrator PowerShell on the camera PC. The helper reads the token from the protected installation folder and checks the exact server certificate. These examples use the default HTTPS port 52742.

```powershell
$camera = "$env:ProgramFiles\CameraController\Camera.ps1"
& $camera -Action health
& $camera -Action updates
& $camera
& $camera -Action activate
try {
    & $camera -Action nudge -Pan 1 -Tilt 0
    & $camera -Action zoom -Value 170
    Start-Sleep -Seconds 2
    & $camera | ConvertTo-Json -Depth 5
    & $camera -Action home
    Start-Sleep -Seconds 11
    & $camera | ConvertTo-Json -Depth 5
} finally {
    & $camera -Action release
}
```

If script execution is restricted, use the following form for individual commands after reviewing the script.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\CameraController\Camera.ps1" -Action state
```

**Activation opens the camera and may light its indicator.** Idle Rally cameras can accept commands without changing position. Activate explicitly before controlling the camera. Release it when finished. A service restart or physical reconnection requires fresh activation and never moves the camera automatically.

The reported angles can reflect the parked position or take several seconds to settle. A command acknowledgement confirms driver acceptance. Compare the measured position after the move. After Home, the service monitors the axes for five seconds and retries once if all readings are unchanged. A new PTZ command, Stop, release or disconnection of the physical device cancels a pending retry. An unchanged position can also mean the camera was already home.

## Tailscale administration

For remote access before Windows sign-in, configure Tailscale in unattended mode. Tailscale Serve handles HTTPS on port 443 for permitted tailnet devices and forwards to the controller's self-signed HTTPS listener on loopback. The controller still requires pairing or a bearer token. The existing LAN firewall rule and tailnet access policy remain in effect.

Serve persists independently of the Windows service. Run `tailscale serve status` on the camera PC to inspect it. To set up the route, first verify that port 443 has no other Serve handler and that the controller owns port 52742, then run the following command.

```powershell
tailscale serve --bg --https=443 https+insecure://127.0.0.1:52742
```

Before uninstalling the controller or reusing its port, remove this route with `tailscale serve --https=443 off`. The proxy skips certificate verification only for its connection to the local self-signed service.

### WebRTC networking

The browser negotiates video over the paired SignalR connection. It initiates encrypted media over UDP to one address on the camera PC. LAN clients use the local address that received HTTPS. For a Tailscale Serve hostname ending in `.ts.net`, the server advertises the Tailscale IPv4 address. The Serve proxy still carries controls and MJPEG. Tailscale access policy must allow the viewing device to reach the camera PC on the media ports.

The installer and updater add a private-profile UDP rule for ports 52750, 52752, 52754 and 52756 scoped to the controller service, executable and existing LAN interface and subnet. Add `-Tailscale` on install or update to also add a private-profile rule on the Tailscale interface for peers in `100.64.0.0/10`. It does not configure Serve itself or change any tailnet grants. No port forwarding is needed. The removal script removes both UDP rules.

## LAN clients

The server uses HTTPS with a unique self-signed certificate and a random 256-bit bearer token. Use a trusted administrative channel to copy **only** these three files from the installed service to an access-controlled directory on the client. Never send the token in chat or copy the private PFX. Anyone with the token and network access can view live video, move the camera and overwrite presets.

| Source under Program Files\\CameraController | Client destination |
| --- | --- |
| Camera.ps1 | Camera.ps1 |
| server.cer | server.cer |
| private\\token.txt | private\\token.txt |

From the client directory, set the server to the camera PC's private IPv4 address. Replace the example address below.

```powershell
$server = 'https://192.0.2.10:52742'
.\Camera.ps1 -Server $server -Action health
.\Camera.ps1 -Server $server -Action activate
.\Camera.ps1 -Server $server -Action recall -Slot 1
Start-Sleep 5
.\Camera.ps1 -Server $server
.\Camera.ps1 -Server $server -Action release
```

The PowerShell client pins the certificate without changing the system trust store. For another HTTP client, configure server certificate trust or pinning first. Browsers will not automatically trust the self-signed certificate. Requests must include `Authorization: Bearer <token>`. Cross-origin browser requests are denied. Only a SignalR WebSocket upgrade may pass `access_token` as a query parameter. Do not log upgrade URLs.

## HTTP API

The remote assets and same-origin pairing requests are available within the allowed network. Camera data, health and controls require authentication. Control requests are POSTs with JSON bodies. Empty requests can use `{}`. The API addresses the single configured camera.

| Method | Route | Body or result |
| --- | --- | --- |
| GET | /health | Process health, version, simulation flag, connection status and camera readiness for updates |
| GET | /api/updates | Running version, latest known stable version, last check in UTC, automatic update setting, status and quarantined version |
| POST | /api/pair/start | A six-digit code, private random ticket and lifetime. Keep the ticket in page memory. |
| POST | /api/pair/poll | `{"ticket":"<ticket>","remember":false}` returns 202 while waiting, 204 with a session cookie after desktop approval, or 410 for an expired or used ticket. |
| GET | /api/presets | Eight shared preset names, empty for default labels |
| PUT | /api/presets/1 | `{"id":"<camera ID>","label":"Lectern"}`, up to 32 characters |
| GET | /api/camera | Last measured snapshot |
| GET | /api/camera/preview | Authenticated MJPEG stream (`multipart/x-mixed-replace` with per-frame `Content-Length`). Returns 409 in standby. |
| POST | /api/camera/activate | Open or renew the shared camera session |
| POST | /api/camera/release | Release the session |
| POST | /api/camera/nudge | `{"pan":1,"tilt":0}` for a 100 ms pulse |
| POST | /api/camera/stop | Stop manual movement on both axes, cancel Home retry |
| POST | /api/camera/zoom | `{"value":170}` in the driver range and step |
| POST | /api/camera/home | Native Logitech Home |
| POST | /api/camera/presets/1/recall | Recall hardware slot 1–8 |
| POST | /api/camera/presets/1/save | `{"confirmSlot":1}` overwrites the indicated hardware slot |

Pan −1 means left and 1 means right. Tilt −1 means down and 1 means up. Zero disables one axis. Both cannot be zero in a movement command. The PowerShell save form is `-Action save -Slot 1 -ConfirmSlot 1`. It permanently replaces the existing preset.

State includes `revision`, `id`, `name`, `connected`, `active`, `position` (pan, tilt, zoom, range and preset support), `measuredAt`, `moving`, `homeStatus` and `error`. Movement indicates an active manual command. Firmware-driven preset travel can continue after acknowledgement. Home status can be null, observing, retrying, changed or unchanged. Changed means an axis changed, not that the target was reached. Revisions restart with the service.

Expect HTTP 200 for accepted commands, 400 for invalid input, 401 for failed authentication, 403 for blocked network or origin, 409 for inactive, busy or stale actions, 422 for unavailable preset support, 502 for a driver failure and 503 while disconnected. Reconnect polling runs every three seconds and faster after controls. Never blindly retry preset writes.

## SignalR

Connect to `/hubs/camera` using WebSockets and the JSON protocol. Send the same token via the client's accessTokenFactory. Listen for `StateChanged(snapshot)` and call `GetState()` on initial connection and reconnection. Revisions can skip when a client is slow.

- `Activate()`, `Release()`, `Nudge(pan, tilt)`, `SetZoom(value)`, `GoHome()`, `RecallPreset(slot)`, `SavePreset(slot, confirmSlot)` return a status and message.
- `StartPreview({ufrag,password,fingerprint,payload})` supplies the local ICE credentials, SHA-256 DTLS fingerprint and VP8 payload ID from a browser offer with a single receive-only video transceiver. It returns an SDP answer or null. Do not log these fields. `StopPreview()` ends only this connection's stream. Standby ends every stream.
- `StartMove(pan, tilt)` holds the requested direction. Wait for status 200 before starting heartbeats. Only one connection may own a move.
- Invoke `KeepAlive()` every 150 ms while pressed. A false result means ownership ended. SignalR transport pings do not renew movement.
- Invoke `StopMove()` immediately on release, pointer cancellation or loss of focus. Any authorised controller can stop the current move. The service stops on disconnect, shutdown or after 500 ms without a heartbeat from the owner. Reconnection never restarts movement. Driver or USB faults can delay physical stops.

## Installation and maintenance

For an existing service, extract the full package and run `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Update.ps1` as administrator. Use `-Tailscale` for tailnet WebRTC. This restarts the service and preserves credentials, camera ID and the HTTPS rule. The native VP8 encoder needs the Microsoft Visual C++ x64 runtime. If it is unavailable the controller can still serve MJPEG. Back up any preset name files before uninstalling. Removal deletes browser session keys and names, but leaves hardware presets alone.

Extract the Windows x64 package. In administrator Windows PowerShell 5.1, choose either a local-only install or a private network interface. No .NET runtime install is required. Do not install twice.

```powershell
# Local only
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1
# LAN example for a PC with a private Ethernet interface and a single Rally
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 -LanInterface Ethernet
```

Optional `-Device` takes the 12-character ID from RallyCheck. Without one, the process pins the only Rally found for the duration of the run. Use the same USB port. Specify `-Port` to change the default and pass the corresponding origin to the client. The installer creates an automatic Local Service, a restricted credential directory, restart actions and an Application event log source. The LAN rule restricts the service and executable to the chosen private interface, local address, IPv4 subnet and TCP port. Reserve the PC's IPv4 address. A network change requires updating the rule and settings and reissuing the certificate.

The self-signed certificate lasts one year. To rotate the credentials, reinstall and distribute the new client token and public certificate. To remove the service, rule and credentials, use the package's removal script from administrator PowerShell.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Remove.ps1
```

Use `Get-Service CameraController` and the Windows Application event log for diagnostics. Do not run RallyCheck concurrently during ordinary use.

## Automatic updates

Updates are optional. First [verify a stable package](https://github.com/billpeet/camera-controller/blob/master/RELEASING.md#verify-a-download)
and install the controller or upgrade an older installation manually to v1.1.0 or later.
In an administrator Windows PowerShell window, run the following from the extracted package.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Configure-Updates.ps1
```

The **CameraController Update** task runs as SYSTEM at startup and every 15 minutes,
starting about a minute after registration. It needs outbound HTTPS access to GitHub
release downloads. No sign-in, GitHub token or inbound management connection is required.
The task verifies the stable manifest with its embedded key. Only a higher version can
be installed. The updater checks the ZIP size and SHA-256 before extracting any files.

The service must have been in standby without commands for five minutes, and Camera
Pairing must be closed. An available, unlocked helper also defers the update when
it detects an active Zoom meeting or preview. Meetings in other apps, on a locked
desktop or without a working helper may go undetected. A final reservation blocks
camera and Zoom commands until the restart or for
up to 45 seconds if the updater exits early. Credentials, certificates, pairing keys,
preset labels, firewall rules and network settings stay in place.

Only the service executable, Camera Pairing and Camera.ps1 are replaced. The updater
checks the service version over pinned local HTTPS and loads the remote. A previously
connected camera must reconnect. On failure, the task restores the previous files
and skips that release until a newer one is available. It retains two previous versions.
If interrupted during installation, the next run restores the backup before checking GitHub.

### Check status or disable updates

Open **Device settings → Updates** in a paired browser. The view shows the
version running on the camera PC and the most recent report from its updater.
The check time uses the browser’s local time zone. The view refreshes while
open. **Refresh status** reads the report immediately without contacting
GitHub, starting the scheduled task or waking the camera.

**Automatic updates** reflects the last setting saved by the configuration
script. Installations configured with v1.1.0 can show **Unconfirmed** until
an administrator runs the current configuration script to enable or disable
the task. If checks stop for more than 45 minutes, check Task Scheduler on
the camera PC. Detailed errors and recovery information stay on that PC.

To inspect the task, read its full report or request an immediate check,
use administrator PowerShell on the camera PC.

```powershell
Get-ScheduledTaskInfo -TaskName 'CameraController Update'
Get-Content "$env:ProgramFiles\CameraController\updates\status.json" -Raw | ConvertFrom-Json
Start-ScheduledTask -TaskName 'CameraController Update'
```

Starting the task requests an immediate check and can install an eligible release.
For a read-only signature check, run `CameraController.Updater.exe --check` from
the verified package. If status shows `RecoveryRequired`, close Camera Pairing,
check free space and file locks, and retry the task. Keep the backup and status files.

Before a manual update, unregister the task with the following command. This keeps
backups and quarantine state.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Configure-Updates.ps1 -Disable
```

Run the original enable command from a newly verified package to replace the privileged
updater or re-enable checks. The updater never replaces itself or runs downloaded
installer scripts. Removing the service with the current removal script also removes
the task, its executable, local status and backups.
