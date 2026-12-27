# Guest access pilot

After building the Windows package and the Go relay below, run
`node tests/GuestPilot/controller.mjs` from the repository root to test
the actual packaged controller in simulation mode. This is the CI test.
It uses a temporary signing key, loopback TURN and three Chromium pages.
The separate console pilot described below is for manual network trials.

This separate console application runs the existing simulated Rally, VP8 encoder and synthetic Zoom meeting. It has no hardware mode, pairing route, bearer login, production hub or Zoom desktop pipe. The Windows service installer and release workflow do not run it.

## Run the tests

From the repository root on Windows with .NET 11, Go 1.24+, pnpm and Chromium installed, run the following commands. Set `CHROMIUM_PATH` to a compatible Chromium executable if the pinned Playwright browser isn't installed.

```powershell
pnpm --dir src/web install --frozen-lockfile
dotnet build tests/GuestPilot
Push-Location tests/GuestPilot/relay
go build -o ../bin/relay.exe .
Pop-Location
node tests/GuestPilot/test.mjs
```

The test runs an authenticated, ephemeral loopback TURN server and signs synthetic Access assertions with a fresh key. The test proxy supplies the assertion on browser requests, including WebSocket upgrades. It checks denied origins and identities, three concurrent relay-only receivers, the capacity limit, refusal of private destinations, simulated meeting commands and active session expiry. The intentionally rejected destination triggers a SignalR error log. No part of this test requires Cloudflare credentials.

To exercise real TURN instead of the local relay, set `PILOT_TURN_ID` and `PILOT_TURN_SECRET` in the test process environment and run `node tests/GuestPilot/test.mjs --cloudflare-turn`. This consumes Realtime bandwidth. The test login remains synthetic. The two test modes use 127.0.0.1 port 52749 and cannot accept the public hostname.

## Start the external simulator

On the prepared development PC, as the original Windows user, run the following from the repository root. Only one pilot should run at a time.

```powershell
pwsh -NoProfile -File tests/GuestPilot/Start-Pilot.ps1 -Minutes 60
```

The launcher starts the simulator on 127.0.0.1 port 52748 and a dedicated cloudflared process. Both exit when the window expires, either process exits, or the foreground script is interrupted with Ctrl+C. To stop a background run early, verify the recorded process is the pilot before stopping it. The launcher will stop its other child.

```powershell
$folder = (Resolve-Path tests/GuestPilot).Path
$pilot = Get-Process -Id (Get-Content "$folder/private/server.pid")
if ($pilot.Path -eq "$folder/bin/Debug/net11.0-windows10.0.22621.0/win-x64/GuestPilot.exe") {
    Stop-Process -InputObject $pilot
}
```

The dedicated hostname must have a self-hosted Access application covering all paths, an exact email Allow rule, MFA and no bypass. The named tunnel must require the matching team and AUD, preserve Host, and forward to `http://127.0.0.1:52748` on the same computer. This pilot uses HTTP on loopback only. External HTTPS terminates at Cloudflare. The connector and application independently verify Access assertions. The app validates the configured identity, expiry, issuer, audience and signature. It never accepts a client-specified issuer or keys in external mode.

The launcher reads a private directory restricted to the Windows account. Its ignored config.json contains host, team (slug only), aud, email and turn_id. The files tunnel.txt and turn.txt contain the connector token and TURN API secret respectively, protected with Windows PowerShell's ConvertFrom-SecureString under that account. The verified Windows cloudflared binary is in bin. No credentials or account-specific files belong in source control. Rotating the tunnel token or TURN key requires updating these local inputs.

## External checklist

1. On mobile data with Tailscale off, sign in with the allowlisted email, complete Cloudflare MFA and tap **Connect**. Expect moving colour bars and **TURN verified at both ends**. The indicator requires both a decoded frame and a selected pair of relay candidates. There is no MJPEG fallback.
2. Start the simulated meeting and toggle its simulated microphone. Nothing should appear in the real Zoom app. Each browser has independent meeting state.
3. Check **Disconnect**, reconnect and session expiry. The pilot limits each connection to five minutes or the remaining Access token lifetime, whichever is shorter. Reconnect is intentional. Removing an Access rule alone does not tear down existing media. Stop the pilot to cut off all sessions immediately.
4. When retiring the pilot, stop the launcher, remove its published route and DNS record, delete its dedicated tunnel and TURN key, then remove the Access app and its dedicated policy. Remove local credentials. Leave unrelated tunnels, account plans and identity settings alone.

## Scope and limits

- Only one email identity is configured. No production invitations, grants, owner takeover, live room controls or immediate per-user revocation are implemented.
- The pilot limits peer candidates to an observed Australian subset of Cloudflare's allocation addresses. This is a local test constraint, not a published allocation guarantee. Another region may fail closed. The server uses IPv4 TURN over UDP. A production design must cover additional networks and enforce bounded credential issuance.
- A short-lived TURN credential is sent to the authenticated browser. It can be reused until it expires. The long-lived TURN secret stays on the server. Restrict the pilot to a trusted tester.
- The simulator host must remain awake. The time limit stops the local processes. The DNS record, Access policy, named tunnel and TURN key remain configured for reuse.
