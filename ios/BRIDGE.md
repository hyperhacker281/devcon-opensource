# DevCon iPad shell ↔ UI contract

The page is served from **`devcon://p/`** (`devcon://p/index.html` = bundled `ui/index.html`; relative asset
URLs work). Peer HTTP is **same-origin**: `devcon://p/<deviceId>/v1/<path>?<query>` (the `/v1` is added if
missing). The shell adds `Authorization: Bearer …`, pins the peer certificate, passes `Range`/`206` through and
streams responses, so `<img>`, `<video>` (seeking), `fetch` all use these URLs directly. No `?k=` secret on iOS.
Errors from the shell itself come back as JSON `{error, code}` (404 `not_paired`, 502 `unreachable`/`pin_mismatch`).

**Uploads**: send `fetch(url, {method:"PUT", body: await blob.slice(a,b).arrayBuffer()})`. ArrayBuffer bodies
reliably reach a WKURLSchemeHandler; File/Blob/stream bodies may arrive empty. Use the chunked upload
(`POST /v1/fs/upload` → `PUT /v1/fs/upload/<uid>` with `X-Offset`, pieces of ≤ 8 MB) for anything big.
Drag & drop from Files into the page and `<input type=file>` work natively (DataTransfer.files / input.files).

Injected at document start:
```js
window.__devcon = { platform:"ios", device:"iPad", scheme:"devcon", base:"devcon://p/", version, id, host:false,
                    post(m) /* = webkit.messageHandlers.devcon.postMessage */ }
```

## Calls
Page → `window.webkit.messageHandlers.devcon.postMessage({id, method, params})` (object or JSON string).
Shell → `window.__devconReply(id, ok, data)`; on failure `data = {error, code, message, status}`.
`params` may be an object (names below) or a positional array in the same order.

| method | params | result |
|---|---|---|
| `app.info` | – | `{platform,device,version,id,fingerprint,name,tailscale,biometry,host:false}` |
| `app.setName` | `name` | app.info (name sent when pairing; default "iPad") |
| `app.openExternal` | `url` (http/https/mailto/tel) | bool |
| `clipboard.write` | `text` | true |
| `net.status` | – | `{tailscale}` |
| `bio.status` | – | `{biometry:"faceID"\|"touchID"\|"opticID"\|"none"}` |
| `peers.list` | – | `[peer]`, peer = `{id,name,platform,address,port,fingerprint,pairedAt,capabilities,version,session:{open,…},passwordSaved}` |
| `peers.discover` | `address?` | with address: hello + `{address,port,online,fingerprint,known,idMatchesCertificate}`; without: same for every paired peer (iPadOS cannot enumerate the tailnet — the owner types a name or 100.x address) |
| `peers.pair` | `address` | immediately `{state:"pending",code:"123 456",hostCode?,address,port,id,name,platform,fingerprint}`; outcome via event `pair` and `peers.pairWait` |
| `peers.pairWait` | `address` | `{state:"accepted"\|"declined"\|"expired"\|"error", peer?, error?}` |
| `peers.unpair` | `id` | `{ok}` — local only (protocol has no client unpair; also unpair on the host) |
| `peers.rename` | `id, name` | peer |
| `session.open` | `id, password?, remember?` | `{open,openedAt,expiresIn,host,passwordSaved}`. No password → Face ID unlocks the saved one (`bad_password` if none). `remember:true` saves it behind Face ID (off by default). |
| `session.stepup` | `id, password?` | `{stepUpUntil}` (Face ID fallback as above) |
| `session.close` | `id` | `{open:false}` (also closes that peer's sockets) |
| `session.status` | `id` | `{open, …}` |
| `session.savePassword` / `session.forgetPassword` | `id, password` / `id` | `{saved}` |
| `files.saveAs` | `id, path, name?` or `{url:"devcon://p/<id>/v1/…"}` | `{name,savedTo,size}`; streamed to Files › DevCon › Downloads, then share sheet |
| `rdp.launch` | `id` | `POST /v1/rdp/open` (needs step-up → `stepup_required`), then opens `rdp://full%20address=s:<addr>:3389` in Microsoft's Windows App, else its App Store page: `{launched, …}` |
| `ws.open` | `id, path` (e.g. `/v1/ws`, `/v1/screen?maxSize=1920&…`) | `wsId` (string) |
| `ws.send` | `wsId, text` or `wsId, base64` | true |
| `ws.close` | `wsId, code?, reason?` | true |
| `host.*`, `files.dragOut` | – | rejects `unsupported` (iPad is client only) |

## Events
`window.__devconEvent(name, data)`: `pair` (pairing dict as above), `download` `{path,received,total,done?}`,
`net` `{tailscale}`, `app` `{state:"active"|"background"}`.

`window.__devconWs(wsId, type, data)`:
`open` (null) · `text` (string) · `binary` (base64 string of the whole frame, e.g. screen `[type][payload]`) ·
`close` `{code, reason}` · `error` `{error, code, status}`. After `close`/`error` the wsId is dead.

