# DevCon protocol v1

DevCon lets the owner's own devices (Android phone, Windows laptop, iPad) open each other over the
owner's Tailscale network. Every device that **shares** itself runs a **host**; every device that
**opens** another runs a **client**. Android and Windows are both; the iPad is client only.

Security is the top requirement: *nobody but the owner, from the owner's own paired devices, with the
connection password, may get in.*

## 1. Layers (all must pass)

1. **Tailscale only.** Hosts bind their listener to the device's Tailscale address (100.64.0.0/10, and
   fd7a:115c:a1e0::/48), never 0.0.0.0. If no Tailscale address exists, the host does not listen.
   Windows additionally gets a firewall rule allowing the port only from 100.64.0.0/10.
   Android: carriers use 100.64.0.0/10 for CGNAT too, so an address counts only if it belongs to a VPN network
   (`TRANSPORT_VPN`) on a `tun*` interface; accepted connections must arrive on that address and come from the
   tailnet ranges.
2. **Device identity.** Each device has one long-lived **ECDSA P-256** key pair and a self-signed X.509
   certificate (CN = device id). Keys live in hardware where the platform allows it:
   Android Keystore (StrongBox if present), Windows CNG "Microsoft Platform Crypto Provider" (TPM) with a
   fallback to a DPAPI-protected software key, iPad Secure Enclave/Keychain.
   **Device id** = first 16 hex chars of SHA-256(DER of the public key, SubjectPublicKeyInfo).
   **Fingerprint** = full SHA-256 of the certificate DER, lowercase hex.
3. **Mutual TLS 1.3.** Client and host both present their certificate. The host accepts any client
   certificate at the TLS layer, then authorises at the application layer by fingerprint (see 4).
   The client pins the host fingerprint from pairing; a mismatch aborts before any byte of HTTP.
4. **Pairing (first contact only).** An unpaired client may call **only** `POST /v1/pair` (and
   `GET /v1/hello`). Everything else returns 403 before looking at any password.
   - The host shows a dialog *on the host*: "<client name> wants to pair · code 123 456 · Accept / Decline".
     The client shows the same code. **Code** = decimal of the first 4 bytes of
     SHA-256(sorted(fpClient, fpHost) joined by ":") mod 1 000 000, zero-padded to 6 digits, shown as `123 456`.
   - Accept is possible only by a tap on the host itself. Requests time out after 120 s. Max 3 open
     requests; more than 10 requests per hour from one address → ignored for an hour.
   - Windows: Accept also needs the connection password typed in the dialog (if none is set yet, the owner sets
     one first); Decline needs nothing. The service talks only to the installed DevCon.exe over its local pipe
     (pipe client image path checked), and changing an existing password needs the current one.
   - On accept the host stores {fingerprint, device id, name, platform, pairedAt}; the client stores the
     host's {fingerprint, device id, name, platform, tailnet address, port}.
5. **Connection password.** Each host has its own password (set on the host, min 8 chars), stored as
   PBKDF2-HMAC-SHA256, 310 000 iterations, 16-byte salt. A paired client opens a session with
   `POST /v1/session {password}` → `{token, expiresIn}`. Token = 32 random bytes base64url, bound to the
   client fingerprint (a token presented over a different TLS client certificate is rejected).
   Idle timeout 10 min, absolute 12 h. 5 wrong passwords within 15 min → that client is locked out
   for 15 min and the host notifies the owner. One password check at a time per client (a concurrent one
   gets 429 `busy`); each attempt is counted before the check and cleared only on success, and the lockout
   state is kept on disk so a restart doesn't reset it. Same rules for step-up.
6. **Step-up.** Screen control, SMS send, file delete/overwrite/rename/move, and Windows power actions require
   `POST /v1/session/stepup {password}` within the last 5 min (token gets `stepUpUntil`).
7. **Visibility.** While any session is open the host shows a persistent indicator
   ("🔒 <client> connected · Disconnect"). Every request is written to an audit log (time, client,
   action, path/target, result), kept 30 days, viewable on the host and via `GET /v1/audit`.
8. **Kill switch / unpair.** Host: "Stop sharing" (closes the listener) and per-device Unpair.
   Unpairing deletes the record; existing sessions die immediately.
9. **Data never leaves the devices**: no relay server, no cloud copy. Tailscale chooses the direct LAN
   path automatically when both devices are on the same Wi-Fi.

## 2. Transport

- Port **47100/TCP**, HTTPS (HTTP/1.1) + WebSocket upgrade on the same port.
- Auth header for everything after pairing/session: `Authorization: Bearer <token>`.
- JSON bodies are UTF-8; times are Unix milliseconds; sizes bytes.
- Errors: HTTP status + `{"error": "<human message>", "code": "<machine_code>"}`.
  Codes: `not_paired`, `pair_pending`, `pair_declined`, `bad_password`, `locked_out`, `no_session`,
  `stepup_required`, `not_found`, `forbidden`, `unsupported`, `busy`.
- Large downloads support `Range`. Uploads: `PUT` with `Content-Length`; files > 64 MB are sent in
  pieces: `POST /v1/fs/upload {path,size}` → `{uid}`, `PUT /v1/fs/upload/<uid>` with `X-Offset`,
  `POST /v1/fs/upload/<uid>/done`.

## 3. Endpoints

Unauthenticated (TLS still mutual):

| Method | Path | Notes |
|---|---|---|
| GET | `/v1/hello` | `{id, name, platform, version, capabilities[], paired: bool}` — `paired` is about the calling client |
| POST | `/v1/pair` | body `{name, platform}` → 202 `{state:"pending", code}`; long-poll `GET /v1/pair` → `{state:"accepted"|"declined"|"pending"|"expired"}` |
| POST | `/v1/session` | paired only; `{password}` → `{token, expiresIn, host:{…}}` |

Session required:

| Method | Path | Capability | Notes |
|---|---|---|---|
| POST | `/v1/session/stepup` | – | `{password}` → `{stepUpUntil}` |
| DELETE | `/v1/session` | – | log out |
| GET | `/v1/info` | `info` | battery %, charging, storage free/total, network (wifi/cellular/ethernet, ssid if allowed), locked, uptime, model, os; Windows with `screen` on: `displays: [{index, name, width, height, left, top, primary}]` once known |
| GET | `/v1/fs/roots` | `files` | `[{name, path, free, total}]` |
| GET | `/v1/fs/list?path=` | `files` | `{path, entries:[{name, dir, size, mtime, mime}]}` |
| GET | `/v1/fs/file?path=` | `files` | raw bytes, `Range`, `Content-Disposition` with real name |
| GET | `/v1/fs/thumb?path=&size=256` | `files` | JPEG thumbnail for images/videos/PDF where possible |
| PUT | `/v1/fs/file?path=&overwrite=0` | `files` | upload; overwrite=1 needs step-up |
| POST | `/v1/fs/mkdir` `/v1/fs/rename` | `files` | `{path}` / `{from,to}`; rename/move needs step-up |
| DELETE | `/v1/fs/file?path=` | `files` | step-up |
| GET | `/v1/photos/albums` | `photos` | `[{id, name, count, coverId}]` |
| GET | `/v1/photos?album=&before=&limit=200` | `photos` | `[{id, name, mime, w, h, taken, size, video, duration}]` newest first |
| GET | `/v1/photos/<id>/thumb?size=` `/v1/photos/<id>/file` | `photos` | thumb JPEG / original (Range) |
| GET | `/v1/sms/threads` · `/v1/sms/threads/<id>?before=&limit=` | `sms` | conversations / messages |
| POST | `/v1/sms/send` | `sms` | `{to, text}`; step-up |
| GET | `/v1/contacts?q=` | `contacts` | `[{id, name, phones[], emails[], photo?}]` |
| GET | `/v1/calls?before=&limit=` | `calls` | `[{number, name, type:"in"|"out"|"missed"|"rejected", time, duration}]` |
| POST | `/v1/calls/dial` | `calls` | `{number}` starts a call on the phone; step-up |
| GET | `/v1/notifications` | `notifications` | current list; live via WS topic `notifications` |
| POST | `/v1/notifications/<key>/dismiss` | `notifications` | |
| GET | `/v1/location` | `location` | `{lat, lon, acc, time, provider}` |
| GET | `/v1/location/history?from=&to=` | `location` | points, kept 90 days on the host only |
| GET | `/v1/apps` | `apps` | `[{id, name, version, size, system}]`; `GET /v1/apps/<id>/icon` |
| POST | `/v1/apps/<id>/open` | `apps` | |
| POST | `/v1/power` | `power` (Windows) | `{action:"lock"|"sleep"|"restart"|"shutdown"}`; step-up |
| POST | `/v1/rdp/open` | `rdp` (Windows) | step-up; opens TCP 3389 for the caller's tailnet IP for 120 s → `{port:3389, until}` |
| GET | `/v1/audit?limit=` | – | host audit log |
| GET (WS) | `/v1/ws` | – | live channel (below) |
| GET (WS) | `/v1/screen` | `screen` | step-up; screen stream (below; Android and Windows hosts) |

Windows file paths are normalised and link-resolved (junctions, symlinks, 8.3 names) before any check. The service
runs as LocalSystem, so it refuses (403 `forbidden`): any access to DevCon's data folder (C:\ProgramData\DevCon) and
%WINDIR%\System32\config; writes, deletes and either end of a rename under %WINDIR%, Program Files (both), the
install folder, %ProgramData% (except a receive folder placed there), the Startup folders and every profile's
AppData; deleting or moving any folder that contains one of those. Reading ordinary files stays allowed.

## 4. Live channel `/v1/ws`

Text frames, JSON `{topic, data}`. Client sends `{"sub":["notifications","info","transfers"]}`.
Topics: `notifications` (`{event:"posted"|"removed", item}`), `info` (every 30 s), `session`
(`{event:"ending", reason}`), `sms` (`{event:"received", message}`).

## 5. Screen `/v1/screen` (Android host, option B; Windows host in 5.1)

The Android host self-pairs with its own adbd once (Wireless debugging pairing code entered in the
DevCon app), keeps that adb key in the Keystore, and runs the scrcpy server (v3.x, bundled jar)
on-device as the shell user; the stream is relayed only through this authenticated WebSocket.
No adb port is exposed to the network by DevCon. Wireless debugging is kept off: if the owner lets DevCon manage it,
the host switches it on when a screen session starts and off again when the last screen session ends (and at
service start when none runs); it is never switched off mid-session because the scrcpy stream runs over adb.

- Query: `?maxSize=1600&bitrate=8000000&fps=60[&app=<package>]`. Client "Auto" picks from the Tailscale link:
  same Wi-Fi → 1600/8 Mbps/60, direct over the internet → 1280/4 Mbps/45, relayed/unknown → 1024/2 Mbps/30
  ("High" 1920/8 Mbps/60, "Data saver" 960/1 Mbps/24); it may change live with a `config` message.
- Sessions: without `app` the main display is mirrored, one viewer at a time (a new one replaces the old one).
  With `app=<package>` the host starts a separate scrcpy session on a NEW virtual display (scrcpy `new_display=`,
  main display size/density, `display_ime_policy=local`) and launches the app there (scrcpy START_APP control
  message); one viewer per app, several apps side by side, at most 4 screen sessions in total (else
  `{error, code:"busy"}`). Each viewer's input goes to its own display. If the app can't be started (not installed,
  virtual display refused) the host sends `{error, code:"app_failed"}` and closes. Closing the viewer destroys the
  virtual display and the app's activities on it (scrcpy default `vd_destroy_content=true`). Android may keep
  secure/locked content (keyguard, FLAG_SECURE apps) off virtual displays: unlock the phone first; such apps show black.
- Latency: scrcpy runs with `video_codec_options=latency:int=1,priority:int=0,i-frame-interval:int=3` (retried once
  without them if the encoder produces no frame), TCP_NODELAY on the host socket, a small send queue that drops
  queued video and asks for a key frame when the link falls behind.
- Host → client binary frames: `[1 byte type][payload]`
  - type 0x01 **config**: JSON `{codec:"avc1.640028", width, height}` — (re)configure decoder.
  - type 0x02 **video**: `[8 bytes pts µs BE][1 byte flags: 1=key,2=config][H.264 Annex-B NAL units]`.
  - type 0x03 **clipboard**: UTF-8 text from the phone.
- Client → host text frames JSON (normalised coordinates 0..1):
  `{t:"touch", a:"down"|"move"|"up", x, y, id}`, `{t:"scroll", x, y, dx, dy}`,
  `{t:"key", code:"<Android keycode name>", a:"down"|"up"}`, `{t:"text", s}`,
  `{t:"back"}`, `{t:"home"}`, `{t:"recents"}`, `{t:"power"}`, `{t:"wake"}`, `{t:"rotate"}`,
  `{t:"clipboard", s, paste:bool}`, `{t:"config", maxSize, bitrate, fps}`, `{t:"keyframe"}` (decoder fell behind or
  failed: request a fresh key frame; the host rate-limits it to one per 500 ms).
- Clients decode with WebCodecs `VideoDecoder` (Chromium WebView2, Android WebView, WKWebView 17+).

### 5.1 Windows host

The real console session is shown (the desktop the owner sees, not a new Remote Desktop session), including the lock
screen, the sign-in screen and UAC prompts. No Microsoft Remote Desktop involved; `/v1/rdp/open` stays as a fallback.

- **Helper.** The service (session 0, LocalSystem) can't capture, so on `/v1/screen` it starts `DevCon.exe --capture <pipe>`
  as SYSTEM inside the active console session (`WTSGetActiveConsoleSessionId`; own token → `DuplicateTokenEx` →
  `TokenSessionId` → `CreateProcessAsUser`, desktop `winsta0\default`, no window). The helper attaches its capture and
  input threads to the current *input desktop* (`OpenInputDesktop` + `SetThreadDesktop`) and follows switches
  Default ↔ Winlogon (lock/sign-in screen, UAC), re-creating the duplication on `DXGI_ERROR_ACCESS_LOST`.
  If the console session changes (user switch, Remote Desktop took the console) the service starts a new helper;
  it stops the helper 5 s after the last viewer leaves. If the helper crashes it is restarted (max 3 per minute).
- **Pipe.** `\\.\pipe\DevConCapture-<random>`, created by the service before the helper starts, ACL SYSTEM only, and the
  connected client's process id must be the helper the service started. Frames: `[u32 length LE][type][payload]`;
  types 0x01/0x02/0x04 are exactly the WebSocket frames below and are relayed unchanged; 0x10 = JSON text for the
  viewer (`{error, code}`; `fatal:true` ends the stream), 0x11 = `{displays}`; 0x20 = control JSON service → helper.
- **Capture → encode.** DXGI Desktop Duplication of one monitor (`?display=N`, default the primary; index as in
  `/v1/info.displays`) → BGRA copy with the mouse pointer drawn in → `ID3D11VideoProcessor` (scale to `maxSize`,
  BGRA → NV12, BT.709 limited range) → Media Foundation H.264 encoder MFT: hardware first (async MFT, NV12 GPU textures via
  `IMFDXGIDeviceManager`, encoders of the capturing GPU's vendor first), the Microsoft software encoder as fallback.
  Low-latency mode, CBR at `bitrate`, Main profile (Baseline if refused), no B-frames, GOP 2 s, IDR on `keyframe`.
  Every key frame carries SPS/PPS in-band; the 0x01 config is sent before the first key frame of each encoder
  (`codec` from the SPS, e.g. `avc1.4d0028`) and also carries `{display, displays, encoder, hardware, desktop}`.
  A still screen is re-sent once a second. If capture or encoding can't work (no GPU duplication, no video processor,
  no H.264 encoder, Media Foundation missing on N editions) the host sends `{error, code:"unsupported"}` and closes;
  the service itself keeps running.
- **Host → client** additionally: type 0x04 **cursor**: JSON `{x, y, visible}` (pointer position, normalised to the
  shown display; ≤ 30/s, for the viewer's trackpad mode). No 0x03 clipboard from Windows.
- **Client → host** (Windows): `{t:"mouse", a:"down"|"up"|"move", x, y, button:"left"|"right"|"middle"}`;
  `{t:"touch", a, x, y, id}` (first finger = left button); `{t:"scroll", x, y, dx, dy}` (wheel notches, + = up/left
  content, i.e. `dy` = wheel, `-dx` = horizontal wheel; fractions accumulate); `{t:"key", code:"<DOM KeyboardEvent.code>",
  a:"down"|"up"}` (sent as PC scan codes, so the host's keyboard layout applies; media keys as virtual keys);
  `{t:"text", s}` (letters/digits/space as real key presses — PIN boxes — everything else as Unicode);
  `{t:"clipboard", s, paste}` (sets the host clipboard; `paste` presses Ctrl+V); `{t:"win"}`; `{t:"wake"}` (nudges the
  mouse to wake the display); `{t:"cad"}` = Ctrl+Alt+Del via `SendSAS` in the service (policy
  `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System` `SoftwareSASGeneration` = 1, set by the installer);
  `{t:"lock"}` (lock the PC); `{t:"display", index}`; `{t:"config", …}` and `{t:"keyframe"}` as above.
  Absolute positions go to `SendInput` with `MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK` mapped onto the shown
  display. When the viewer leaves, the helper releases every key and button it still holds.
- One main viewer at a time; a new one replaces the old (`{error:"The screen was opened on …", code:"busy"}` to the old one).
  The capability and step-up are checked before anything starts; a refusal is sent on the socket as `{error, code}`
  (`forbidden` / `stepup_required`) followed by a close. The owner gets a "<device> is viewing this screen" notification.

## 6. Shared UI and native shells

All three clients render the same web UI (`ui/`, plain HTML/CSS/JS, no framework, no CDN) inside a
native shell (WebView2 / Android WebView / WKWebView). The page never talks TLS itself: it calls the
shell, which holds the device key and does mutual TLS.

- Page → shell: `devcon.call(method, params) → Promise` over the platform bridge
  (`chrome.webview.postMessage` / `DevConNative.postMessage` / `webkit.messageHandlers.devcon`),
  replies via `window.__devconReply(id, ok, data)`.
- HTTP to a peer goes through the shell's local proxy so images/video/downloads work with normal
  URLs: `http://127.0.0.1:<port>/p/<deviceId>/<v1 path>` with `X-DevCon-Local: <per-launch secret>`
  (Windows/Android), or the custom scheme `devcon://p/<deviceId>/<v1 path>` (iPad). The shell adds the
  session token and pins the peer certificate. The local proxy binds 127.0.0.1 only and rejects
  requests without the per-launch secret (it is injected into the page at load; also accepted as
  `?k=` for `<img>`/`<video>` sources).
- Shell methods: `peers.list`, `peers.discover` (Tailscale peers answering `/v1/hello` on 47100),
  `peers.pair(address)`, `peers.unpair(id)`, `session.open(id, password)`, `session.stepup(id, password)`,
  `session.close(id)`, `host.status`, `host.setPassword`, `host.setSharing(on)`, `host.pairedDevices`,
  `host.unpair(id)`, `host.audit`, `host.capabilities` (+ toggles), `files.saveAs`, `files.dragOut`
  (Windows: native drag of a remote file into Explorer), `rdp.launch(id)` (Windows/Android/iPad client).
- Biometric unlock (Windows Hello, Android fingerprint, iPad Face ID/Touch ID): `bio.status` ->
  `{biometry: "windows-hello"|"fingerprint"|"faceID"|"touchID"|"opticID"|"none"}`; `session.open {id, password,
  remember}`: `remember: true` saves the password behind biometrics after a successful open; an empty password uses
  the saved one (biometric prompt; error `aborted` if cancelled, `bad_password` if none is saved or it stopped
  working, which also deletes it). Once unlocked, the shell keeps the password in memory for this app run, so later
  `session.open`/`session.stepup {id, password: ""}` are silent. `peers.list` items carry `passwordSaved`;
  `session.forgetPassword {id}` and `peers.unpair` delete it. Windows keeps it AES-GCM-wrapped by a Windows Hello
  key signature in `%LOCALAPPDATA%\DevCon\hello.json` (one entry per peer id).
- Windows only: `screen.popout {id, app?, label?, w?, h?}` opens a separate window with only the phone (or laptop) screen
  (`index.html#popout=screen&dev=<id>[&app=<pkg>][&label=<name>]`, same WebView2 environment, bridge and local proxy;
  80 % of the work area high, phone aspect kept while resizing); from that window `screen.aspect {w, h}` (video size
  changed), `window.topmost {on}`, `window.close`. Other shells show app screens as tabs in the screen view.

## 7. Versioning

`/v1/hello.version` = app version; breaking changes bump the path to `/v2`.
