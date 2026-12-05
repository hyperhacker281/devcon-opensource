/* devcon client: talks to the native shell (PROTOCOL.md §6) or, with no shell, to the demo backend.
 *
 *   devcon.call(method, params)        -> Promise  (shell bridge; reply via window.__devconReply)
 *   devcon.url(deviceId, v1Path)       -> string   (for <img>/<video>/<iframe> src; carries ?k= on loopback shells)
 *   devcon.api(deviceId, verb, v1Path, body, opts) -> Promise<json|Response>
 *   devcon.ws(deviceId, v1Path)        -> WebSocket-like (real WebSocket, iOS native-socket wrapper, or demo stand-in)
 *   devcon.upload(deviceId, v1Path, file, {onProgress, signal, offset}) -> Promise
 *   devcon.saveAs(deviceId, v1Path, {name, size, tid}) -> Promise<{savedTo?}>  (native download; progress as 'transfer')
 *   devcon.on(event, fn)                (shell pushes events via window.__devconEvent(name, data))
 *
 * The three shells differ in details; this file papers over them so the rest of the UI sees one contract:
 *   Android  window.DEVCON_SHELL {platform, deviceId, name, proxyBase, secret}; DevConNative.postMessage(JSON string);
 *            loopback proxy http://127.0.0.1:<port>/p/<id>/v1/… (X-DevCon-Local header or ?k=), real WebSockets.
 *   Windows  window.__devcon {proxyBase, secret, platform, device}; chrome.webview.postMessage(object); same proxy form.
 *   iOS      window.__devcon {platform:"ios", scheme:"devcon", base:"devcon://p/", id, device:"iPad"};
 *            webkit.messageHandlers.devcon.postMessage(object); same-origin devcon://p/<id>/v1/… (no secret);
 *            no loopback, so WebSockets go through ws.open/ws.send/ws.close + window.__devconWs(wsId, type, data).
 *
 * Errors are DevConError {code, message, status, data}; codes follow PROTOCOL.md §2.
 */
(function () {
  class DevConError extends Error {
    constructor(code, message, status, data) { super(message || code); this.code = code; this.status = status || 0; this.data = data || {}; }
  }

  /* ---- environment (normalised; read lazily because old Android WebViews inject it after page start) ---- */
  function readEnv() {
    const a = window.DEVCON_SHELL || window.__devconShell || null;   // Android
    const b = window.__devcon || null;                                 // Windows / iOS
    if (!a && !b) return null;
    const raw = Object.assign({}, a || {}, b || {});
    const platform = raw.platform || null;
    let dev = raw.device;
    if (!dev || typeof dev !== 'object') dev = { id: raw.deviceId || raw.id || null, name: raw.name || (typeof dev === 'string' ? dev : null), platform };
    return {
      platform,
      version: raw.version || null,
      proxyBase: raw.proxyBase || raw.proxy || null,
      secret: raw.secret || null,
      wsBase: raw.wsBase || null,
      scheme: raw.scheme || (platform === 'ios' ? 'devcon' : null),
      base: raw.base || null,
      device: Object.assign({ platform }, dev),
    };
  }
  let envCache = null;
  const env = () => (envCache && envCache.platform ? envCache : (envCache = readEnv()));

  function detectBridge() {
    try {
      if (window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === 'function')
        return { kind: 'webview2', post: (m) => window.chrome.webview.postMessage(m) };
      if (window.DevConNative && typeof window.DevConNative.postMessage === 'function')
        return { kind: 'android', post: (m) => window.DevConNative.postMessage(JSON.stringify(m)) };
      if (window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.devcon)
        return { kind: 'wkwebview', post: (m) => window.webkit.messageHandlers.devcon.postMessage(m) };
    } catch (e) { /* ignore */ }
    return null;
  }
  const bridge = detectBridge();
  const demo = !bridge;
  const kind = bridge ? bridge.kind : 'demo';

  /* ---- shell RPC ---- */
  let seq = 0;
  const pending = new Map();
  window.__devconReply = function (id, ok, data) {
    const p = pending.get(String(id));
    if (!p) return;
    pending.delete(String(id));
    if (typeof data === 'string') { try { data = JSON.parse(data); } catch (e) { /* plain string */ } }
    if (ok) p.resolve(data);
    else {
      const d = data && typeof data === 'object' ? data : { error: String(data) };
      p.reject(new DevConError(d.code || 'error', d.error || d.message || 'Request failed', d.status, d));
    }
  };
  // WebView2 may also deliver replies/events as web messages ({__devconReply, id, ok, data} / {__devconEvent, name, data})
  if (kind === 'webview2') {
    window.chrome.webview.addEventListener('message', (e) => {
      let m = e.data;
      if (typeof m === 'string') { try { m = JSON.parse(m); } catch (x) { return; } }
      if (m && m.__devconReply) window.__devconReply(m.id, m.ok, m.data);
      else if (m && m.__devconEvent) window.__devconEvent(m.name || m.type, m.data);
    });
  }

  const listeners = {};
  function fire(name, data) {
    (listeners[name] || []).slice().forEach((fn) => { try { fn(data); } catch (e) { console.error(e); } });
    (listeners['*'] || []).slice().forEach((fn) => { try { fn(name, data); } catch (e) { console.error(e); } });
  }
  // Android also dispatches a window 'devcon' CustomEvent per event; we only use __devconEvent (so no duplicates).
  window.__devconEvent = function (name, data) {
    if (typeof data === 'string') { try { data = JSON.parse(data); } catch (e) { /* keep */ } }
    fire(name, data);
    // aliases: the shells name the same things differently
    if (name === 'peers') fire('peers.changed', data);                                        // Windows
    if (name === 'pair' && data && data.state === 'accepted') fire('peers.changed', data);   // all
    if (name === 'session' && data && data.open === false) fire('session.ended', data);      // Windows
    if (name === 'download' && data && data.path != null) {                                 // iOS {path, received, total, done?}
      const tid = dlByKey.get(String(data.path)) || (dlByKey.size === 1 ? dlByKey.values().next().value : null);
      if (tid) fire('transfer', { tid, done: data.received, total: data.total > 0 ? data.total : undefined, state: data.done ? 'done' : 'running' });
    }
  };
  function on(name, fn) { (listeners[name] = listeners[name] || []).push(fn); return () => off(name, fn); }
  function off(name, fn) { listeners[name] = (listeners[name] || []).filter((f) => f !== fn); }

  function rawCall(method, params) {
    const id = String(++seq);
    return new Promise((resolve, reject) => {
      pending.set(id, { resolve, reject });
      try { bridge.post({ id, method, params: params || {} }); }
      catch (e) { pending.delete(id); reject(new DevConError('bridge', e.message)); }
    });
  }

  /* ---- per-shell compatibility: method names, params and result shapes ---- */
  const ALIAS = { android: { 'app.info': 'shell.info' } };
  const sessOpen = (s) => s === true || !!(s && typeof s === 'object' && s.open);
  const capLabels = {};
  function capsMap(c) {                       // Android: [{id,label,explain,enabled,…}]  Windows/demo: {name: bool}
    if (!Array.isArray(c)) return c || {};
    const m = {};
    c.forEach((x) => { if (x && x.id) { m[x.id] = !!(x.enabled != null ? x.enabled : x.on); if (x.label) capLabels[x.id] = [x.label, x.explain || '']; } });
    return m;
  }
  const errText = (e) => (e == null ? undefined : typeof e === 'object' ? (e.error || e.message || e.code) : String(e));
  const NORMALISE = {
    'app.info': (r) => {
      r = Object.assign({}, r || {});
      if (!r.device || typeof r.device !== 'object') r.device = { id: r.deviceId || r.id || null, name: r.name || (typeof r.device === 'string' ? r.device : null), platform: r.platform };
      return r;
    },
    'peers.list': (list) => (list || []).map((d) => {   // session: bool (Android/Windows) or {open, stepUpUntil…} (iOS)
      const s = d.session;
      const o = Object.assign({}, d, { session: sessOpen(s) });
      if (s && typeof s === 'object' && s.stepUpUntil && !o.stepUpUntil) o.stepUpUntil = s.stepUpUntil;
      return o;
    }),
    'peers.discover': (r) => {                          // paired (Windows) / known (Android, iOS); iOS lists offline peers too
      const list = Array.isArray(r) ? r : r ? [r] : [];
      return list.filter((d) => d && d.online !== false).map((d) => Object.assign({}, d, { paired: !!(d.paired || d.known), name: d.name || d.hostname || d.address }));
    },
    'peers.pair': (r) => Object.assign({}, r, { error: errText(r && r.error) }),
    'peers.pairWait': (r) => {                          // {state, peer|device, error: string|{error,code}}
      r = Object.assign({}, r || {});
      r.error = errText(r.error);
      r.peer = r.peer || r.device || null;
      if (r.state === 'none') r.state = 'expired';
      return r;
    },
    'host.status': (st) => {                            // Android: addresses[], sessions [{client, since}]
      st = Object.assign({}, st || {});
      if (!st.address && Array.isArray(st.addresses)) st.address = st.addresses[0] || '';
      st.sessions = (st.sessions || []).map((x) => Object.assign({}, x, { name: x.name || x.client || x.clientName || 'Device', since: x.since || x.created }));
      return st;
    },
    'host.capabilities': capsMap,
    'host.setCapability': capsMap,
    'files.saveAs': (r) => Object.assign({}, r || {}, { savedTo: (r && (r.savedTo || r.folder)) || undefined }),
  };
  const PARAMS = {
    'host.setCapability': (p) => Object.assign({ id: p.name, name: p.id }, p),   // Android {id,on} · Windows {name,on}
    'host.unpair': (p) => Object.assign({ fingerprint: p.id }, p),
    'host.disconnect': (p) => Object.assign({ id: p.clientId }, p),
  };
  function call(method, params) {
    if (demo) return window.Demo.call(method, params || {});
    let p = params || {};
    if (PARAMS[method]) p = PARAMS[method](p);
    const m = (ALIAS[kind] && ALIAS[kind][method]) || method;
    const r = rawCall(m, p);
    return NORMALISE[method] ? r.then(NORMALISE[method]) : r;
  }

  /* ---- peer URLs (§6) ---- */
  const isScheme = () => { const e = env(); return !!(e && (e.platform === 'ios' || e.scheme === 'devcon')) || (!e && kind === 'wkwebview'); };
  function base(id) {
    const e = env();
    if (isScheme()) return ((e && e.base) || 'devcon://p/').replace(/\/?$/, '/') + encodeURIComponent(id);
    return (e && e.proxyBase ? e.proxyBase.replace(/\/$/, '') : '') + '/p/' + encodeURIComponent(id);
  }
  function withK(u) {
    const e = env();
    if (!isScheme() && e && e.secret) u += (u.indexOf('?') >= 0 ? '&' : '?') + 'k=' + encodeURIComponent(e.secret);
    return u;
  }
  function url(id, path) {
    if (demo) return window.Demo.url(id, path);
    return withK(base(id) + path);
  }
  function headers(extra) {
    const h = Object.assign({}, extra || {});
    const e = env();
    if (!isScheme() && e && e.secret) h['X-DevCon-Local'] = e.secret;
    return h;
  }
  async function errorFrom(res) {
    let d = {};
    try { d = await res.json(); } catch (e) { /* not json */ }
    return new DevConError(d.code || ('http_' + res.status), d.error || res.statusText || 'Request failed', res.status, d);
  }
  async function api(id, verb, path, body, opts) {
    opts = opts || {};
    if (demo) return window.Demo.api(id, verb, path, body, opts);
    const init = { method: verb, headers: headers(opts.headers), signal: opts.signal };
    if (body !== undefined && body !== null) {
      if (body instanceof Blob) init.body = isScheme() ? await toArrayBuffer(body) : body;   // scheme handlers may drop Blob bodies
      else if (body instanceof ArrayBuffer || ArrayBuffer.isView(body)) init.body = body;
      else { init.body = JSON.stringify(body); init.headers['Content-Type'] = 'application/json'; }
    }
    let res;
    try { res = await fetch(base(id) + path, init); }
    catch (e) {
      if (e && e.name === 'AbortError') throw new DevConError('aborted', 'Cancelled');
      throw new DevConError('unreachable', 'Device not reachable');
    }
    if (!res.ok) throw await errorFrom(res);
    if (opts.raw) return res;
    if (res.status === 204) return null;
    const ct = res.headers.get('content-type') || '';
    return ct.indexOf('json') >= 0 ? res.json() : res.text();
  }

  /* ---- WebSockets ---- */
  function wsUrl(id, path) {
    const e = env();
    let b;
    if (e && e.wsBase) b = e.wsBase.replace(/\/$/, '');
    else b = (e && e.proxyBase ? e.proxyBase : '').replace(/^http/, 'ws').replace(/\/$/, '');
    return withK(b + '/p/' + encodeURIComponent(id) + path);   // loopback proxies take the secret as ?k= on upgrades
  }

  function toArrayBuffer(blob) {
    if (typeof blob.arrayBuffer === 'function') return blob.arrayBuffer();
    return new Promise((res, rej) => { const r = new FileReader(); r.onload = () => res(r.result); r.onerror = () => rej(r.error); r.readAsArrayBuffer(blob); });
  }
  function b64ToBuf(s) {
    const bin = atob(s || ''); const n = bin.length; const u = new Uint8Array(n);
    for (let i = 0; i < n; i++) u[i] = bin.charCodeAt(i);
    return u.buffer;
  }
  function bufToB64(buf) {
    const u = buf instanceof ArrayBuffer ? new Uint8Array(buf) : new Uint8Array(buf.buffer, buf.byteOffset, buf.byteLength);
    let s = ''; const CH = 0x8000;
    for (let i = 0; i < u.length; i += CH) s += String.fromCharCode.apply(null, u.subarray(i, i + CH));
    return btoa(s);
  }

  /* iOS: a WebSocket-shaped object over the shell's native sockets (ws.open / ws.send / ws.close + __devconWs). */
  const shellSockets = new Map();   // wsId -> ShellSocket
  const early = new Map();          // wsId -> [[type, data]] that arrived before the ws.open reply
  window.__devconWs = function (wsId, type, data) {
    const k = String(wsId);
    const s = shellSockets.get(k);
    if (s) return s._event(type, data);
    if (!early.has(k)) { early.set(k, []); setTimeout(() => early.delete(k), 15000); }
    early.get(k).push([type, data]);
  };
  class ShellSocket {
    constructor(id, path) {
      this.readyState = 0; this.binaryType = 'blob'; this.url = base(id) + path; this.protocol = ''; this.extensions = ''; this.bufferedAmount = 0;
      this.onopen = null; this.onmessage = null; this.onclose = null; this.onerror = null;
      this._l = {}; this._q = []; this._wsId = null; this._closeReq = null;
      rawCall('ws.open', { id, path }).then((r) => {
        const wsId = String(r && typeof r === 'object' ? (r.wsId || r.id) : r);
        this._wsId = wsId;
        if (this._closeReq) {      // closed before the shell answered
          early.delete(wsId);
          rawCall('ws.close', { wsId }).catch(() => {}).then(() => this._finish('close', { code: 1000, reason: '' }));
          return;
        }
        shellSockets.set(wsId, this);
        const q = early.get(wsId) || []; early.delete(wsId);
        q.forEach(([t, d]) => this._event(t, d));
      }, (e) => this._finish('error', { error: e.message, code: e.code, status: e.status }));
    }
    addEventListener(t, fn) { (this._l[t] = this._l[t] || []).push(fn); }
    removeEventListener(t, fn) { this._l[t] = (this._l[t] || []).filter((f) => f !== fn); }
    dispatchEvent(ev) {
      const h = this['on' + ev.type];
      if (typeof h === 'function') { try { h.call(this, ev); } catch (e) { console.error(e); } }
      (this._l[ev.type] || []).slice().forEach((f) => { try { f.call(this, ev); } catch (e) { console.error(e); } });
      return true;
    }
    send(data) {
      if (this.readyState === 0) { this._q.push(data); return; }
      if (this.readyState !== 1) return;
      if (typeof Blob !== 'undefined' && data instanceof Blob) { toArrayBuffer(data).then((b) => this.send(b)); return; }
      const p = typeof data === 'string' ? { wsId: this._wsId, text: data } : { wsId: this._wsId, base64: bufToB64(data) };
      rawCall('ws.send', p).catch(() => {});
    }
    close(code, reason) {
      if (this.readyState >= 2) return;
      this.readyState = 2;
      if (!this._wsId) { this._closeReq = [code, reason]; return; }
      const p = { wsId: this._wsId }; if (code != null) p.code = code; if (reason != null) p.reason = reason;
      // the shell reports its own 'close' via __devconWs; the fallback covers a shell that doesn't
      rawCall('ws.close', p).catch(() => {}).then(() => setTimeout(() => this._finish('close', { code: code || 1000, reason: reason || '' }), 0));
    }
    _event(type, data) {
      if (typeof data === 'string' && (type === 'close' || type === 'error')) { try { data = JSON.parse(data); } catch (e) { /* */ } }
      if (type === 'open') {
        if (this.readyState !== 0) return;
        this.readyState = 1;
        this.dispatchEvent({ type: 'open', target: this });
        const q = this._q; this._q = []; q.forEach((d) => this.send(d));
      } else if (type === 'text') {
        this.dispatchEvent({ type: 'message', data: String(data), target: this });
      } else if (type === 'binary') {
        const buf = b64ToBuf(data);
        this.dispatchEvent({ type: 'message', data: this.binaryType === 'arraybuffer' ? buf : new Blob([buf]), target: this });
      } else if (type === 'close' || type === 'error') this._finish(type, data || {});
    }
    _finish(type, d) {
      if (this.readyState === 3) return;
      this.readyState = 3;
      if (this._wsId) shellSockets.delete(this._wsId);
      d = d || {};
      if (type === 'error') this.dispatchEvent({ type: 'error', message: d.error, code: d.code, target: this });
      const code = type === 'error' ? 1006 : (typeof d.code === 'number' ? d.code : 1000);
      this.dispatchEvent({ type: 'close', code, reason: d.reason || d.error || '', wasClean: type !== 'error', target: this });
    }
  }
  ShellSocket.prototype.CONNECTING = 0; ShellSocket.prototype.OPEN = 1; ShellSocket.prototype.CLOSING = 2; ShellSocket.prototype.CLOSED = 3;

  function ws(id, path) {
    if (demo) return window.Demo.ws(id, path);
    const s = isScheme() ? new ShellSocket(id, path) : new WebSocket(wsUrl(id, path));
    s.binaryType = 'arraybuffer';
    return s;
  }

  /* ---- uploads: single PUT or chunked (§2) with progress + resume ---- */
  const CHUNK_LIMIT = 64 * 1024 * 1024;
  const CHUNK = 8 * 1024 * 1024;
  const SCHEME_CHUNK = 4 * 1024 * 1024;   // iOS: ArrayBuffer pieces; progress per piece
  function httpErr(status, text, fallback) {
    let d = {}; try { d = JSON.parse(text); } catch (e) { /* */ }
    return new DevConError(d.code || 'http_' + status, d.error || fallback, status, d);
  }
  function xhrPut(u, blob, hdrs, onProgress, signal) {
    return new Promise((resolve, reject) => {
      if (signal && signal.aborted) return reject(new DevConError('aborted', 'Cancelled'));
      const x = new XMLHttpRequest();
      x.open('PUT', u);
      Object.entries(hdrs).forEach(([k, v]) => x.setRequestHeader(k, v));
      x.upload.onprogress = (e) => onProgress && onProgress(e.loaded);
      x.onload = () => { if (x.status >= 200 && x.status < 300) resolve(x.responseText); else reject(httpErr(x.status, x.responseText, 'Upload failed')); };
      x.onerror = () => reject(new DevConError('network', 'Connection lost'));
      x.onabort = () => reject(new DevConError('aborted', 'Cancelled'));
      if (signal) signal.addEventListener('abort', () => x.abort());
      x.send(blob);
    });
  }
  // iOS: a WKURLSchemeHandler only reliably receives ArrayBuffer bodies (ios/BRIDGE.md).
  async function fetchPut(u, blob, hdrs, onProgress, signal) {
    const body = await toArrayBuffer(blob);
    let res;
    try { res = await fetch(u, { method: 'PUT', headers: hdrs, body, signal }); }
    catch (e) { if (signal && signal.aborted) throw new DevConError('aborted', 'Cancelled'); throw new DevConError('network', 'Connection lost'); }
    const text = await res.text();
    if (!res.ok) throw httpErr(res.status, text, 'Upload failed');
    if (onProgress) onProgress(blob.size);
    return text;
  }
  async function upload(id, destPath, file, o) {
    o = o || {};
    if (demo) return window.Demo.upload(id, destPath, file, o);
    const scheme = isScheme();
    const put = scheme ? fetchPut : xhrPut;
    const chunk = scheme ? SCHEME_CHUNK : CHUNK;
    if (file.size <= (scheme ? SCHEME_CHUNK : CHUNK_LIMIT) && !o.uid) {
      const q = '/v1/fs/file?path=' + encodeURIComponent(destPath) + '&overwrite=' + (o.overwrite ? 1 : 0);
      await put(base(id) + q, file, headers({ 'Content-Type': 'application/octet-stream' }), o.onProgress, o.signal);
      return { done: true };
    }
    let uid = o.uid;
    if (!uid) uid = (await api(id, 'POST', '/v1/fs/upload', { path: destPath, size: file.size, overwrite: !!o.overwrite })).uid;
    if (o.onUid) o.onUid(uid);
    let off = o.offset || 0;
    while (off < file.size) {
      const end = Math.min(off + chunk, file.size);
      const startOff = off;
      await put(base(id) + '/v1/fs/upload/' + uid, file.slice(off, end), headers({ 'X-Offset': String(off), 'Content-Type': 'application/octet-stream' }),
        (n) => o.onProgress && o.onProgress(startOff + n), o.signal);
      off = end;
      if (o.onOffset) o.onOffset(off);
    }
    await api(id, 'POST', '/v1/fs/upload/' + uid + '/done', {});
    return { done: true };
  }

  /* ---- downloads: native save through the shell ---- */
  const dlByKey = new Map();   // iOS 'download' events carry the remote path, not our tid
  function fsPathOf(v1) {
    const m = /^\/v1\/fs\/file\?(.*)$/.exec(v1 || '');
    if (!m) return null;
    try { return new URLSearchParams(m[1]).get('path'); } catch (e) { return null; }
  }
  /** v1 is a peer path such as /v1/fs/file?path=… or /v1/photos/<id>/file. */
  async function saveAs(id, v1, o) {
    o = o || {};
    const fsPath = fsPathOf(v1);
    if (demo) return call('files.saveAs', { id, path: v1, name: o.name, size: o.size, tid: o.tid, resumeFrom: o.resumeFrom });
    // Every shell saves natively: Android and Windows take {v1} (Windows prefers {path} for files), iOS {url} or {path}.
    const p = { id, name: o.name, size: o.size, tid: o.tid, v1 };
    if (fsPath != null) p.path = fsPath;
    if (isScheme()) p.url = base(id) + v1;
    const key = fsPath != null ? fsPath : v1;
    if (isScheme()) dlByKey.set(key, o.tid);
    try { return await call('files.saveAs', p); }
    finally { if (dlByKey.get(key) === o.tid) dlByKey.delete(key); }
  }

  window.DevConError = DevConError;
  window.devcon = {
    demo, bridge: kind,
    get env() { return env(); },
    platform: (env() && env().platform) || (demo ? 'web' : kind === 'wkwebview' ? 'ios' : kind === 'webview2' ? 'windows' : kind === 'android' ? 'android' : 'unknown'),
    capLabels,
    call, url, api, ws, upload, saveAs, on, off, DevConError,
    _ShellSocket: ShellSocket,
  };
})();
