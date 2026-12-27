# Inviting guests

Guest access is optional. A normal Windows installation has no guest listener.
Keep the existing private URL for pairing, settings and recovery.

1. On a trusted browser, use the private controller. If already paired as an
   operator, unpair this browser first. In Camera Pairing on the room PC,
   tick **Owner device** when approving its new code. Only do this for a
   device you trust to invite other people.
2. Open **Device settings → Guest access → Invite guest**. Enter the exact
   email address. Choose **Viewer** or **Room operator** and set the time
   window. The default is two hours. Scheduled times use your browser's
   local time. An ongoing invitation survives restarts until revoked.
3. Save, copy the guest link and send it privately. The controller sends
   no invitation email. Cloudflare emails a one-time code when the guest
   signs in. A valid Cloudflare session may skip this prompt. The server
   checks the signed email and invitation on every new connection.
4. Up to three guest tabs can connect. Viewers see the active camera.
   One invited operator at a time can take control, activate the camera,
   recall presets, move the camera and control the room's Zoom microphone,
   video and audio profile. The activating operator can keep the camera
   awake by continuing to watch. A viewer cannot wake it or keep it awake.
   The preview is silent. Join Zoom separately for audio and shared screens.
5. Grant agenda access only to people who can see the entire room calendar
   and start or join listed meetings. Instant meetings, ending a meeting
   for everyone and camera standby are separate permissions. Zoom requires
   the desktop helper, an unlocked Windows session and an open Zoom client.

**Lock guest controls** leaves viewing available. **Revoke** ends that
invitation and disconnects its sessions. **Revoke all and disconnect**
also removes future invitations. None of these stops a Zoom meeting or
turns off a live microphone. Check the room's media controls separately.
Tell people in the room before enabling remote access.

## Administrator setup

- Create a Cloudflare Access self-hosted application covering the entire
  guest hostname. Require email PIN sign-in, with no bypass. Set a two-hour
  session. When the policy allows the PIN login method, anyone can request
  a code. Only a verified address on the controller's current invitation
  list can see the page or use the room. To restrict code delivery too,
  maintain an additional exact-email allowlist in Access. Without MFA,
  anyone who controls an invited mailbox can sign in.
- Create a dedicated Cloudflare Realtime TURN key. On the room PC place
  the following JSON in `private\guests.json` under the installed controller.
  Keep the existing restricted ACL. Never put a tunnel token or TURN secret
  in a public folder, client script or command line.

```json
{
  "host": "room.example.org",
  "team": "your-team-slug",
  "aud": "64 lowercase hex characters from the Access application",
  "turnId": "TURN key ID",
  "turnSecret": "TURN API token",
  "port": 52748
}
```

- Restart CameraController when idle. Use a separate named cloudflared
  connector on the same PC. Protect the token file and use a startup task
  or service. Publish only the guest hostname to `http://127.0.0.1:52748`.
  Preserve Host. Enable **Protect with Access** with the matching team and
  audience. Keep the private controller port off this route. No inbound
  firewall change is needed. Test an unauthenticated browser and an
  uninvited identity before issuing invitations.
- Preview requires outbound HTTPS and IPv4 UDP TURN on the server. The
  client can also use TURN over TLS. Media requires relay candidates on
  both sides. This version accepts the observed Australian allocation
  range 104.30.144.0/20 only. Other regions or changed pools may have
  controls without video. Monitor TURN usage and costs. Short-lived TURN
  credentials can still be used until expiry after a guest disconnects.
- Invitations and a rotating guest action log live in the restricted
  data directory. Treat both as personal information. The log records
  authorized requests, not proof of physical camera or Zoom outcomes.
- For rollback, revoke all invitations, stop the dedicated connector,
  disable the route and revoke Access sessions. Remove the guest JSON and
  restart the controller when idle. Retire the connector task and tokens
  separately when decommissioning. Never publish the private controller
  to restore a failed connection.

### Optional Windows account for Cloudflare HTTPS

If the service account cannot reach Cloudflare, use an account approved
for the Access signing keys and Realtime credential API. Keep the camera
service under Local Service. The optional `GuestCloud.ps1` helper has no
TCP listener. Its local pipe allows the controller service SID and the
helper user. The server checks the pipe owner SID before requesting keys
or a time-limited TURN credential. JWT validation stays in the server.

Place the helper in a separate protected folder with a `cloud.json`
containing just `team`, `turnId` and `turnSecret`. Grant the task account
read and execute access and reserve writes for Administrators and SYSTEM.
Remove the two TURN fields from `private\guests.json` and set `brokerSid`
to the account's Windows SID. Use the same team in both files. Run the
helper at startup with Windows PowerShell 5.1, no profile, S4U and limited
privileges. Disable the execution time limit and restart on failure.
Check the helper is running before enabling the route. Stop the task
and retire its private file when removing this configuration.
