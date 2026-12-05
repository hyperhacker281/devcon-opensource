/* DevCon app core: state, navigation, shell chrome, sheets, unlock/step-up, transfers, home + host views.
   Device sections live in views.js (DC.sections), the screen viewer in screen.js. */
(function () {
  const DC = (window.DC = window.DC || {});
  const $ = (s, r) => (r || document).querySelector(s);
  const $$ = (s, r) => Array.from((r || document).querySelectorAll(s));
  const esc = (s) => String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
  const reduced = matchMedia('(prefers-reduced-motion: reduce)');
  const narrowMq = matchMedia('(max-width: 760px)');

  /* ---------- formatting ---------- */
  const fmt = {
    bytes(n) {
      if (n == null || isNaN(n)) return '–';
      const u = ['B', 'KB', 'MB', 'GB', 'TB']; let i = 0; n = +n;
      while (n >= 1000 && i < u.length - 1) { n /= 1000; i++; }
      return (i === 0 ? n : n < 10 ? n.toFixed(1) : Math.round(n)) + ' ' + u[i];
    },
    speed(bps) { return fmt.bytes(bps) + '/s'; },
    time(t) { return new Date(t).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }); },
    day(t) {
      const d = new Date(t), now = new Date(); const t0 = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
      if (t >= t0) return 'Today'; if (t >= t0 - 86400e3) return 'Yesterday';
      if (t >= t0 - 6 * 86400e3) return d.toLocaleDateString([], { weekday: 'long' });
      return d.toLocaleDateString([], { weekday: 'short', day: 'numeric', month: 'long', year: d.getFullYear() === now.getFullYear() ? undefined : 'numeric' });
    },
    short(t) {
      const d = new Date(t), now = new Date(); const t0 = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
      if (t >= t0) return fmt.time(t); if (t >= t0 - 86400e3) return 'Yesterday';
      if (t >= t0 - 6 * 86400e3) return d.toLocaleDateString([], { weekday: 'short' });
      return d.toLocaleDateString([], { day: 'numeric', month: 'short' });
    },
    ago(t) {
      const s = (Date.now() - t) / 1000;
      if (s < 45) return 'just now'; if (s < 3600) return Math.round(s / 60) + ' min ago'; if (s < 86400) return Math.round(s / 3600) + ' h ago';
      return fmt.short(t);
    },
    dur(ms) {
      let s = Math.round(ms / 1000); const h = Math.floor(s / 3600); s -= h * 3600; const m = Math.floor(s / 60); s -= m * 60;
      return h ? h + ':' + String(m).padStart(2, '0') + ':' + String(s).padStart(2, '0') : m + ':' + String(s).padStart(2, '0');
    },
    uptime(ms) { const d = Math.floor(ms / 86400e3), h = Math.floor((ms % 86400e3) / 3600e3), m = Math.floor((ms % 3600e3) / 60e3); return (d ? d + ' d ' : '') + (h ? h + ' h ' : '') + (d ? '' : m + ' min'); },
    code(c) { c = String(c).padStart(6, '0'); return c.slice(0, 3) + ' ' + c.slice(3); },
  };
  const PLATFORM = { android: 'Android', windows: 'Windows', ios: 'iPadOS', web: 'Browser' };
  function hueOf(s) { let h = 0; for (const c of String(s)) h = (h * 31 + c.charCodeAt(0)) % 360; return h; }
  function avatar(name, cls) {
    const n = (name || '#').replace(/\(.*?\)/g, '').trim();
    const parts = n.split(/\s+/).filter((p) => /\p{L}/u.test(p));
    const ini = parts.length ? (parts[0][0] + (parts.length > 1 ? parts[parts.length - 1][0] : '')).toUpperCase() : '#';
    return '<span class="avatar' + (cls ? ' ' + cls : '') + '" style="background:hsl(' + hueOf(n) + ' 45% 46%)">' + esc(ini) + '</span>';
  }

  /* ---------- state ---------- */
  const S = DC.state = { devices: [], view: 'home', dev: null, section: 'overview', sessions: {}, transfers: [], drawer: false, cleanup: [], self: null, peerLink: {} };
  const devById = (id) => S.devices.find((d) => d.id === id);

  /* ---------- theme ---------- */
  function getTheme() { try { return localStorage.getItem('devcon.theme'); } catch (e) { return null; } }
  function applyTheme(t) {
    if (t) document.documentElement.setAttribute('data-theme', t); else document.documentElement.removeAttribute('data-theme');
    try { t ? localStorage.setItem('devcon.theme', t) : localStorage.removeItem('devcon.theme'); } catch (e) { /* */ }
  }
  function isDark() { const t = document.documentElement.getAttribute('data-theme'); return t ? t === 'dark' : matchMedia('(prefers-color-scheme: dark)').matches; }
  function toggleTheme() { const next = isDark() ? 'light' : 'dark'; const sys = matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light'; applyTheme(next === sys ? null : next); renderSide(); renderTopTheme(); }
  applyTheme(getTheme());

  /* ---------- toasts ---------- */
  function toast(msg, kind) {
    const box = $('#toasts');
    const t = document.createElement('div');
    t.className = 'toast' + (kind ? ' ' + kind : '');
    t.innerHTML = icon(kind === 'bad' ? 'alert' : 'check', 'sm') + '<span>' + esc(msg) + '</span>';
    box.appendChild(t);
    setTimeout(() => { t.classList.add('out'); setTimeout(() => t.remove(), 260); }, kind === 'bad' ? 4200 : 2600);
  }

  /* ---------- sheets ---------- */
  function sheet(html, o) {
    o = o || {};
    const layer = document.createElement('div');
    layer.className = 'layer';
    layer.innerHTML = '<div class="scrim"></div><div class="sheet' + (o.wide ? ' wide' : '') + '" role="dialog" aria-modal="true">' +
      (o.noClose ? '' : '<button class="icon-btn x" data-close aria-label="Close">' + icon('x') + '</button>') + html + '</div>';
    $('#layers').appendChild(layer);
    const prevFocus = document.activeElement;
    let closed = false;
    const api = {
      el: layer.querySelector('.sheet'),
      close(v) {
        if (closed) return; closed = true;
        document.removeEventListener('keydown', onKey, true);
        layer.style.transition = 'opacity .16s'; layer.style.opacity = '0';
        setTimeout(() => layer.remove(), 170);
        if (prevFocus && prevFocus.focus) try { prevFocus.focus(); } catch (e) { /* */ }
        if (o.onClose) o.onClose(v);
      },
      set(h) { api.el.innerHTML = (o.noClose ? '' : '<button class="icon-btn x" data-close aria-label="Close">' + icon('x') + '</button>') + h; focusFirst(); },
    };
    function onKey(e) { if (e.key === 'Escape' && !o.noClose) { e.stopPropagation(); api.close(); } }
    function focusFirst() { const f = api.el.querySelector('[autofocus], input, textarea, .btn.primary'); if (f) setTimeout(() => f.focus(), 30); }
    document.addEventListener('keydown', onKey, true);
    layer.addEventListener('click', (e) => { if (e.target.classList.contains('scrim') && !o.noClose) api.close(); if (e.target.closest('[data-close]')) api.close(); });
    focusFirst();
    return api;
  }
  function confirmSheet(o) {
    return new Promise((resolve) => {
      const s = sheet('<div class="sheet-icon ' + (o.danger ? 'bad' : '') + '">' + icon(o.icon || (o.danger ? 'alert' : 'info'), 'lg') + '</div><h2>' + esc(o.title) + '</h2>' +
        (o.body ? '<p class="lead">' + o.body + '</p>' : '') +
        '<div class="actions"><button class="btn" data-close>Cancel</button><button class="btn ' + (o.danger ? 'danger solid' : 'primary') + '" data-ok>' + esc(o.action) + '</button></div>', { onClose: (v) => resolve(!!v) });
      s.el.querySelector('[data-ok]').onclick = () => s.close(true);
    });
  }
  function promptSheet(o) {
    return new Promise((resolve) => {
      const s = sheet('<h2>' + esc(o.title) + '</h2>' + (o.lead ? '<p class="lead">' + esc(o.lead) + '</p>' : '') +
        '<form class="stack"><div class="field"><label for="prompt-in">' + esc(o.label) + '</label><input id="prompt-in" class="input" autocomplete="off" value="' + esc(o.value || '') + '"></div>' +
        '<div class="actions"><button type="button" class="btn" data-close>Cancel</button><button class="btn primary">' + esc(o.action) + '</button></div></form>', { onClose: (v) => resolve(v || null) });
      const inp = s.el.querySelector('input');
      setTimeout(() => { inp.focus(); if (o.selectBase) { const i = inp.value.lastIndexOf('.'); inp.setSelectionRange(0, i > 0 ? i : inp.value.length); } else inp.select(); }, 40);
      s.el.querySelector('form').onsubmit = (e) => { e.preventDefault(); const v = inp.value.trim(); if (v) s.close(v); };
    });
  }

  /* ---------- unlock & step-up ---------- */
  // The owner types a device's password once per app run: it is kept in memory only (gone when DevCon closes)
  // and used silently to reopen expired sessions and for the host's re-checks (screen, delete, SMS…).
  const PW = {};
  // Biometric unlock (Windows Hello / fingerprint / Face ID): the shell keeps the password encrypted behind biometrics
  // (`passwordSaved` on peers.list) and, once unlocked, in its own memory for this run. The page never sees it.
  let BIO = 'none';
  const BIO_OK = {};       // devices unlocked by biometrics this run: the shell answers password '' silently now
  const inflight = {};     // one auth call per device and kind at a time (parallel step-ups made the host answer 429 busy)
  async function loadBio() { try { const r = await devcon.call('bio.status'); BIO = (r && r.biometry) || 'none'; } catch (e) { BIO = 'none'; } }
  function bioLabel() { return { 'windows-hello': 'Windows Hello', fingerprint: 'fingerprint', faceID: 'Face ID', touchID: 'Touch ID', opticID: 'Optic ID' }[BIO] || null; }
  function once(key, fn) {
    if (inflight[key]) return inflight[key];
    const p = Promise.resolve().then(fn).finally(() => { if (inflight[key] === p) delete inflight[key]; });
    inflight[key] = p;
    return p;
  }
  function applyAuth(dev, isStep, r) {
    const ss = S.sessions[dev.id] = S.sessions[dev.id] || {};
    if (isStep) ss.stepUpUntil = r.stepUpUntil || Date.now() + 5 * 60e3;
    else { ss.open = true; ss.host = r.host; ss.stepUpUntil = 0; if (r.host && r.host.capabilities) dev.capabilities = r.host.capabilities; }
  }
  // Without the sheet: the password typed earlier this run, else the shell's saved one (password ''), which may show a
  // biometric prompt — only allowed when `prompt` is set or biometrics already unlocked it this run (then it's silent).
  function silentAuth(dev, isStep, prompt) {
    return once(dev.id + (isStep ? '|step' : '|open'), async () => {
      const pw = PW[dev.id];
      const saved = !pw && dev.passwordSaved && (prompt || BIO_OK[dev.id]);
      if (!pw && !saved) return false;
      try {
        applyAuth(dev, isStep, await devcon.call(isStep ? 'session.stepup' : 'session.open', { id: dev.id, password: pw || '' }));
        if (saved) BIO_OK[dev.id] = true;
        return true;
      } catch (e) {
        if (e.code === 'bad_password' || e.code === 'locked_out') {
          if (pw) delete PW[dev.id];
          else { delete BIO_OK[dev.id]; if (e.code === 'bad_password') dev.passwordSaved = false; }
        }
        return false;
      }
    });
  }
  function cancelled() { return new DevConError('cancelled', 'Cancelled'); }
  function passwordSheet(dev, mode, reason) {
    return new Promise((resolve, reject) => {
      let done = false, timer = null, remember = true;
      const isStep = mode === 'stepup';
      const bio = !isStep && bioLabel();
      const s = sheet('', { onClose: () => { clearInterval(timer); if (!done) reject(cancelled()); } });
      function form(msg) {
        s.set('<div class="sheet-icon' + (isStep ? ' warn' : '') + '">' + icon(isStep ? 'shieldCheck' : 'lock', 'lg') + '</div>' +
          '<h2>' + (isStep ? 'Confirm it’s you' : 'Unlock ' + esc(dev.name)) + '</h2>' +
          '<p class="lead">' + (isStep ? esc(reason || 'This action needs your connection password.') + ' You won’t be asked again until you close DevCon.' : 'Enter the connection password set on ' + esc(dev.name) + '.') + '</p>' +
          '<form class="stack" autocomplete="off"><div class="field"><label for="pw-in">Connection password</label>' +
          '<div class="search"><input id="pw-in" class="input" type="password" minlength="1" autocomplete="current-password" autofocus style="padding-right:44px">' +
          '<button type="button" class="icon-btn" data-eye aria-label="Show password" style="position:absolute;right:2px;width:36px;height:36px">' + icon('eye', 'sm') + '</button></div></div>' +
          (bio ? '<label style="display:flex;gap:8px;align-items:center;font-size:var(--fs-sm);cursor:pointer"><input type="checkbox" id="pw-rem"' + (remember ? ' checked' : '') + '>Unlock with ' + esc(bio) + ' next time</label>' : '') +
          '<div class="err-msg" role="alert">' + (msg || '') + '</div>' +
          (devcon.demo ? '<div class="muted" style="font-size:var(--fs-sm)">Demo password: <span class="mono">' + window.Demo.PASSWORD + '</span></div>' : '') +
          '<div class="actions" style="margin-top:6px"><button type="button" class="btn" data-close>Cancel</button><button class="btn primary" data-go>' + (isStep ? 'Confirm' : 'Unlock') + '</button></div></form>');
        const f = s.el.querySelector('form'), inp = s.el.querySelector('#pw-in'), go = s.el.querySelector('[data-go]');
        s.el.querySelector('[data-eye]').onclick = (e) => { const show = inp.type === 'password'; inp.type = show ? 'text' : 'password'; e.currentTarget.innerHTML = icon(show ? 'eyeOff' : 'eye', 'sm'); inp.focus(); };
        f.onsubmit = async (e) => {
          e.preventDefault();
          if (!inp.value) { inp.classList.add('err'); return; }
          const remEl = s.el.querySelector('#pw-rem');
          if (remEl) remember = remEl.checked;
          const rem = !!(bio && remember);
          go.disabled = true; go.innerHTML = '<span class="spinner" style="width:14px;height:14px"></span>' + (isStep ? 'Checking' : 'Unlocking');
          try {
            const r = await devcon.call(isStep ? 'session.stepup' : 'session.open', isStep ? { id: dev.id, password: inp.value } : { id: dev.id, password: inp.value, remember: rem });
            done = true;
            PW[dev.id] = inp.value;
            if (rem) dev.passwordSaved = true;
            applyAuth(dev, isStep, r);
            if (!isStep) await silentAuth(dev, true);   // so screen/delete/SMS don't ask again
            s.close(); resolve(r);
          } catch (err) {
            go.disabled = false; go.textContent = isStep ? 'Confirm' : 'Unlock';
            if (err.code === 'locked_out') return lockout(err.data.until || Date.now() + 15 * 60e3);
            const left = err.data && err.data.remaining;
            const m = err.code === 'bad_password' ? 'Wrong password.' + (left != null ? ' ' + left + (left === 1 ? ' try' : ' tries') + ' left before a 15-minute lockout.' : '') : esc(err.message);
            s.el.querySelector('.err-msg').innerHTML = icon('alert', 'sm') + m;
            inp.classList.add('err'); inp.select();
            const sh = s.el; sh.classList.remove('shake'); void sh.offsetWidth; sh.classList.add('shake');
          }
        };
        inp.oninput = () => inp.classList.remove('err');
      }
      function lockout(until) {
        s.set('<div class="sheet-icon bad">' + icon('lock', 'lg') + '</div><h2>Locked for now</h2><p class="lead">Too many wrong passwords for ' + esc(dev.name) + '. Its owner has been notified. You can try again when the timer ends.</p>' +
          '<div class="lockout"><div class="clock" id="lo-clock">--:--</div></div><div class="actions"><button class="btn" data-close>Close</button></div>');
        const tick = () => {
          const ms = until - Date.now();
          if (ms <= 0) { clearInterval(timer); form(); return; }
          const c = s.el.querySelector('#lo-clock'); if (c) c.textContent = fmt.dur(ms);
        };
        tick(); timer = setInterval(tick, 500);
      }
      form();
    });
  }
  // A device with a saved password asks for biometrics first; cancel or failure falls back to the password sheet.
  function unlock(dev) {
    return once(dev.id + '|unlock', async () => {
      if (await silentAuth(dev, false, true)) { await silentAuth(dev, true, false); return; }
      return passwordSheet(dev, 'open');
    });
  }
  function stepUp(dev, reason) {
    const ss = S.sessions[dev.id];
    if (ss && ss.stepUpUntil > Date.now() + 5000) return Promise.resolve();
    return once(dev.id + '|stepUp', async () => {
      if (await silentAuth(dev, true, true)) return;
      await passwordSheet(dev, 'stepup', reason);
    });
  }
  /* Peer API with automatic unlock / step-up recovery */
  async function papi(dev, verb, path, body, opts) {
    try { return await devcon.api(dev.id, verb, path, body, opts); }
    catch (e) {
      if (e.code === 'stepup_required') { await stepUp(dev, (opts && opts.reason) || null); return devcon.api(dev.id, verb, path, body, opts); }
      if (e.code === 'no_session') {
        if (S.sessions[dev.id]) S.sessions[dev.id].open = false;
        await unlock(dev); return papi(dev, verb, path, body, opts);
      }
      throw e;
    }
  }

  /* ---------- transfers ---------- */
  let tseq = 0, xferRaf = 0;
  function xferChanged() { if (!xferRaf) xferRaf = requestAnimationFrame(() => { xferRaf = 0; renderDrawer(); renderXferBadges(); }); }
  function xferTick(t, done) {
    const now = performance.now();
    if (t._lt) { const dt = (now - t._lt) / 1000; if (dt > 0.2) { const inst = (done - t._ld) / dt; t.speed = t.speed ? t.speed * 0.6 + inst * 0.4 : inst; t._lt = now; t._ld = done; } }
    else { t._lt = now; t._ld = done; }
    t.done = done; xferChanged();
  }
  function startUpload(dev, destPath, file, opts) {
    const t = { tid: 'u' + (++tseq), dir: 'up', name: file.name, total: file.size, done: 0, state: 'running', dev, destPath, file, offset: 0, uid: null, overwrite: !!(opts && opts.overwrite) };
    S.transfers.unshift(t); runUpload(t); xferChanged();
    if (!S.drawer && !narrowMq.matches) { S.drawer = true; renderDrawer(); }
    return t;
  }
  async function runUpload(t) {
    t.ctl = new AbortController(); t.state = 'running'; t._lt = 0; t.speed = 0; xferChanged();
    try {
      await devcon.upload(t.dev.id, t.destPath, t.file, { signal: t.ctl.signal, overwrite: t.overwrite, offset: t.offset, uid: t.uid, onUid: (u) => (t.uid = u), onOffset: (o) => (t.offset = o), onProgress: (n) => xferTick(t, n) });
      t.state = 'done'; t.done = t.total; xferChanged();
      toast('Uploaded ' + t.name);
      if (t.onDone) t.onDone(); document.dispatchEvent(new CustomEvent('dc:uploaded', { detail: { dev: t.dev.id, path: t.destPath } }));
    } catch (e) {
      if (t.state === 'paused' || t.state === 'cancelled') return;
      if (e.code === 'no_session' || e.code === 'stepup_required') {
        try { e.code === 'no_session' ? await unlock(t.dev) : await stepUp(t.dev, 'Replacing a file needs your password.'); return runUpload(t); } catch (x) { /* fallthrough */ }
      }
      t.state = 'failed'; t.error = e.message; xferChanged();
    }
  }
  function startDownload(dev, path, name, size) {
    const t = { tid: 'd' + (++tseq), dir: 'down', name, total: size || 0, done: 0, state: 'running', dev, path };
    S.transfers.unshift(t); runDownload(t); xferChanged();
    if (!S.drawer && !narrowMq.matches) { S.drawer = true; renderDrawer(); }
    return t;
  }
  async function runDownload(t) {
    t.state = 'running'; t._lt = 0; xferChanged();
    try {
      const r = await devcon.saveAs(t.dev.id, t.path, { name: t.name, size: t.total, tid: t.tid, resumeFrom: t.done || 0 });
      t.state = 'done'; t.done = t.total || t.done; t.savedTo = r && r.savedTo; xferChanged();
      toast('Saved ' + t.name);
    } catch (e) {
      if (t.state === 'paused' || t.state === 'cancelled') return;
      t.state = e.code === 'aborted' ? 'cancelled' : 'failed'; t.error = e.message; xferChanged();
    }
  }
  devcon.on('transfer', (d) => {
    const t = S.transfers.find((x) => x.tid === d.tid); if (!t) return;
    if (d.total) t.total = d.total;
    if (d.done != null) xferTick(t, d.done);
    if (d.state === 'failed' || d.state === 'error') { t.state = 'failed'; t.error = d.error; xferChanged(); }
  });
  function xferAct(tid, act) {
    const t = S.transfers.find((x) => x.tid === tid); if (!t) return;
    if (act === 'cancel') {
      t.state = 'cancelled';
      if (t.dir === 'up') t.ctl && t.ctl.abort(); else devcon.call('files.cancel', { tid: t.tid }).catch(() => {});
    } else if (act === 'pause') {
      t.state = 'paused';
      if (t.dir === 'up') { if (!t.uid) t.offset = 0; t.ctl && t.ctl.abort(); } else devcon.call('files.cancel', { tid: t.tid }).catch(() => {});
    } else if (act === 'resume' || act === 'retry') {
      t.dir === 'up' ? runUpload(t) : runDownload(t);
    } else if (act === 'remove') { S.transfers = S.transfers.filter((x) => x !== t); }
    xferChanged();
  }
  const activeXfers = () => S.transfers.filter((t) => t.state === 'running' || t.state === 'paused').length;
  function renderXferBadges() {
    const n = activeXfers();
    $$('[data-xfer-badge]').forEach((b) => { b.textContent = n; b.hidden = !n; });
  }
  function renderDrawer() {
    let d = $('#drawer');
    if (!S.drawer) { if (d) d.remove(); return; }
    if (!d) { d = document.createElement('section'); d.id = 'drawer'; d.className = 'drawer'; d.setAttribute('aria-label', 'Transfers'); document.body.appendChild(d); d.onclick = onDrawerClick; }
    const list = S.transfers;
    const anyDone = list.some((t) => t.state === 'done' || t.state === 'cancelled');
    d.innerHTML = '<div class="drawer-h">' + icon('arrowDown', 'sm') + '<b>Transfers</b>' + (anyDone ? '<button class="btn ghost sm" data-clear>Clear finished</button>' : '') +
      '<button class="icon-btn" data-x aria-label="Close transfers">' + icon('x') + '</button></div><div class="drawer-b">' +
      (list.length ? list.map(xferRow).join('') : '<div class="empty" style="padding:36px 8px">' + icon('arrowDown') + '<p>Uploads and downloads show up here.</p></div>') + '</div>';
  }
  function xferRow(t) {
    const pct = t.total ? Math.min(100, (t.done / t.total) * 100) : 0;
    const left = t.speed > 0 && t.total ? Math.max(0, (t.total - t.done) / t.speed) * 1000 : 0;
    const st = t.state === 'running' ? fmt.bytes(t.done) + ' of ' + fmt.bytes(t.total) + '</span><span>' + (t.speed ? fmt.speed(t.speed) + (left ? ' · ' + fmt.dur(left) + ' left' : '') : 'Starting…')
      : t.state === 'paused' ? 'Paused at ' + fmt.bytes(t.done) + '</span><span>' + Math.round(pct) + '%'
      : t.state === 'done' ? (t.dir === 'up' ? 'Uploaded to ' + esc(t.dev.name) : 'Saved' + (t.savedTo ? ' to ' + esc(t.savedTo) : '')) + '</span><span>' + fmt.bytes(t.total)
      : t.state === 'cancelled' ? 'Cancelled</span><span>' : esc(t.error || 'Failed') + '</span><span>';
    const btn = (a, ic, l) => '<button class="icon-btn" data-xa="' + a + '" data-tid="' + t.tid + '" aria-label="' + l + '">' + icon(ic, 'sm') + '</button>';
    const acts = t.state === 'running' ? btn('pause', 'pause', 'Pause') + btn('cancel', 'x', 'Cancel')
      : t.state === 'paused' ? btn('resume', 'play', 'Resume') + btn('cancel', 'x', 'Cancel')
      : t.state === 'failed' ? btn('retry', 'refresh', 'Retry') + btn('remove', 'x', 'Remove') : btn('remove', 'x', 'Remove');
    return '<div class="xfer ' + t.state + '"><span class="fs-ic ' + (t.dir === 'up' ? 'doc' : 'aud') + '" style="width:30px;height:30px">' + icon(t.dir === 'up' ? 'arrowUp' : 'arrowDown', 'sm') + '</span>' +
      '<div class="nm" title="' + esc(t.name) + '">' + esc(t.name) + '</div><div class="acts">' + acts + '</div>' +
      '<div class="bar"><i style="width:' + (t.state === 'done' ? 100 : pct) + '%"></i></div><div class="st"><span>' + st + '</span></div></div>';
  }
  function onDrawerClick(e) {
    if (e.target.closest('[data-x]')) { S.drawer = false; renderDrawer(); renderSide(); return; }
    if (e.target.closest('[data-clear]')) { S.transfers = S.transfers.filter((t) => t.state !== 'done' && t.state !== 'cancelled'); renderDrawer(); return; }
    const b = e.target.closest('[data-xa]'); if (b) xferAct(b.dataset.tid, b.dataset.xa);
  }
  function toggleDrawer() { S.drawer = !S.drawer; renderDrawer(); renderSide(); }

  /* ---------- device art ---------- */
  function deviceArt(d, info) {
    const on = d.online !== false;
    const lvl = info && info.battery != null ? Math.max(0, Math.min(100, typeof info.battery === 'object' ? info.battery.level : info.battery)) : null;
    const locked = info && info.locked;
    const charging = info && (info.charging || (info.battery && info.battery.charging));
    const lvlCol = lvl == null ? 'var(--surface-3)' : lvl <= 15 ? 'var(--bad)' : lvl <= 30 ? 'var(--warn)' : 'var(--ok)';
    let sx, sy, sw, sh, body;
    if (d.platform === 'windows') {
      sx = 16; sy = 22; sw = 88; sh = 58;
      body = '<rect x="11" y="17" width="98" height="68" rx="7" style="fill:var(--surface);stroke:var(--line-2);stroke-width:2"/>' +
        '<path d="M4 90h112l-6 9H10z" style="fill:var(--surface-3);stroke:var(--line-2);stroke-width:2;stroke-linejoin:round"/><path d="M50 90h20" style="stroke:var(--line-2);stroke-width:2"/>';
    } else if (d.platform === 'ios') {
      sx = 24; sy = 14; sw = 72; sh = 92;
      body = '<rect x="19" y="9" width="82" height="102" rx="10" style="fill:var(--surface);stroke:var(--line-2);stroke-width:2"/>';
    } else {
      sx = 40; sy = 12; sw = 40; sh = 96;
      body = '<rect x="35" y="6" width="50" height="108" rx="11" style="fill:var(--surface);stroke:var(--line-2);stroke-width:2"/><rect x="54" y="9" width="12" height="2.5" rx="1.25" style="fill:var(--line-2)"/>';
    }
    const fillH = lvl == null ? 0 : (sh * lvl) / 100;
    const cx = sx + sw / 2, cy = sy + sh / 2;
    const glyph = !on ? '<path d="M' + (cx - 7) + ' ' + (cy - 7) + 'l14 14M' + (cx + 7) + ' ' + (cy - 7) + 'l-14 14" style="stroke:var(--ink-3);stroke-width:2;stroke-linecap:round"/>'
      : charging ? '<path d="M' + (cx + 2) + ' ' + (cy - 11) + 'l-9 13h7l-2 9 9-13h-7z" style="fill:var(--ink);opacity:.75"/>'
      : locked ? '<g transform="translate(' + (cx - 8) + ' ' + (cy - 10) + ')" style="fill:none;stroke:var(--ink);stroke-width:2;opacity:.7;stroke-linecap:round"><rect x="1" y="8" width="14" height="11" rx="2.5"/><path d="M4 8V5a4 4 0 0 1 8 0v3"/></g>'
      : lvl != null ? '<text x="' + cx + '" y="' + (cy + 5) + '" text-anchor="middle" style="fill:var(--ink);font:600 14px var(--font);opacity:.8">' + lvl + '%</text>' : '';
    return '<svg viewBox="0 0 120 120" aria-hidden="true">' + body +
      '<clipPath id="clip-' + d.id + '"><rect x="' + sx + '" y="' + sy + '" width="' + sw + '" height="' + sh + '" rx="' + (d.platform === 'android' ? 7 : 4) + '"/></clipPath>' +
      '<g clip-path="url(#clip-' + d.id + ')"><rect class="art-screen" x="' + sx + '" y="' + sy + '" width="' + sw + '" height="' + sh + '" style="fill:' + (on ? 'var(--surface-2)' : 'var(--surface-3)') + '"/>' +
      '<rect class="art-level" x="' + sx + '" y="' + (sy + sh - fillH) + '" width="' + sw + '" height="' + fillH + '" style="fill:' + lvlCol + ';opacity:.22"/>' +
      '<rect x="' + sx + '" y="' + (sy + sh - fillH) + '" width="' + sw + '" height="' + (fillH ? 2 : 0) + '" style="fill:' + lvlCol + ';opacity:.7"/></g>' + glyph + '</svg>';
  }
  // How Tailscale reaches the device, as Tailscale itself reports it: the Windows app reads "tailscale status";
  // the phone/iPad get it from the Windows host (/v1/info linkToYou). Unknown → no guess.
  function linkOf(d) { return d.link || (d.lastInfo && d.lastInfo.linkToYou) || S.peerLink[d.id] || null; }
  function linkChip(d) {
    if (d.online === false) return '<span class="chip">' + icon('x') + 'Offline</span>';
    const ms = d.latencyMs != null ? ' · ' + d.latencyMs + ' ms' : '';
    const l = linkOf(d);
    if (l === 'lan') return '<span class="chip ok" title="Tailscale connects straight over your local network">' + icon('bolt') + 'Same Wi-Fi (direct)' + ms + '</span>';
    if (l === 'internet') return '<span class="chip net" title="Tailscale connects directly between the two networks over the internet, end-to-end encrypted">' + icon('globe') + 'Direct over internet' + ms + '</span>';
    if (l === 'relay') return '<span class="chip net" title="Tailscale relays the encrypted traffic (no direct path found)">' + icon('globe') + 'Relayed' + ms + '</span>';
    return '<span class="chip" title="Connected through Tailscale">' + icon('globe') + 'Tailscale' + ms + '</span>';
  }

  function netLabel(n) {
    if (!n) return null;
    if (n.type === 'wifi') return { ic: 'wifi', t: n.ssid ? n.ssid : 'Wi-Fi' };
    if (n.type === 'cellular') return { ic: 'cell', t: n.carrier || 'Mobile data' };
    if (n.type === 'ethernet') return { ic: 'ethernet', t: 'Ethernet' };
    return { ic: 'globe', t: n.type };
  }
  function battLevel(info) { if (!info || info.battery == null) return null; return typeof info.battery === 'object' ? info.battery.level : info.battery; }
  function battCharging(info) { return !!(info && (info.charging || (info.battery && info.battery.charging))); }

  /* ---------- sections ---------- */
  const SECTIONS = [
    { id: 'overview', label: 'Overview', icon: 'gauge', cap: null },
    { id: 'screen', label: 'Screen', icon: 'cast', cap: 'screen' },
    { id: 'photos', label: 'Photos', icon: 'image', cap: 'photos' },
    { id: 'files', label: 'Files', icon: 'folder', cap: 'files' },
    { id: 'messages', label: 'Messages', icon: 'chat', cap: 'sms' },
    { id: 'contacts', label: 'Contacts', icon: 'user', cap: 'contacts' },
    { id: 'calls', label: 'Calls', icon: 'phone', cap: 'calls' },
    { id: 'notifications', label: 'Notifications', icon: 'bell', cap: 'notifications' },
    { id: 'location', label: 'Location', icon: 'pin', cap: 'location' },
    { id: 'apps', label: 'Apps', icon: 'grid', cap: 'apps' },
  ];
  const sectionsFor = (d) => SECTIONS.filter((s) => !s.cap || (d.capabilities || []).indexOf(s.cap) >= 0);

  /* ---------- shell render ---------- */
  function renderFrame() {
    $('#app').innerHTML =
      '<aside class="side" aria-label="Navigation"></aside>' +
      '<div class="main"><header class="topbar" id="topbar"></header><div class="scroll" id="scroll"></div><nav class="tabs-bottom" id="tabs" aria-label="Sections"></nav></div>';
    $('#scroll').addEventListener('scroll', (e) => $('#topbar').classList.toggle('scrolled', e.target.scrollTop > 4), { passive: true });
    $('.side').addEventListener('click', onNavClick);
    $('#tabs').addEventListener('click', onNavClick);
  }
  function onNavClick(e) {
    const b = e.target.closest('[data-nav]'); if (!b) return;
    const v = b.dataset.nav;
    if (v === 'theme') return toggleTheme();
    if (v === 'transfers') return toggleDrawer();
    if (v === 'more') return moreSheet();
    if (v === 'home') return go({ view: 'home', dev: null });
    if (v === 'host') return go({ view: 'host', dev: null });
    if (v === 'dev') return openDevice(b.dataset.id, b.dataset.sec);
  }
  function renderSide() {
    const side = $('.side'); if (!side) return;
    const cur = (v, extra) => (S.view === v && (extra === undefined || extra) ? ' aria-current="true"' : '');
    let h = '<div class="brand"><span class="brand-mark">' + icon('link') + '</span><b>DevCon</b>' + (devcon.demo ? '<span class="demo-tag">Demo</span>' : '') + '</div><div class="side-scroll"><nav class="nav">' +
      '<button class="nav-item" data-nav="home"' + cur('home') + '>' + icon('devices') + '<span class="grow">Devices</span><span class="count num">' + S.devices.length + '</span></button></nav>' +
      '<div class="side-group">Paired devices</div><nav class="nav">';
    S.devices.forEach((d) => {
      const open = S.view === 'device' && S.dev === d.id;
      h += '<button class="nav-item" data-nav="dev" data-id="' + d.id + '"' + (open && S.section === 'overview' ? ' aria-current="true"' : '') + '>' +
        icon(d.platform === 'windows' ? 'laptop' : d.platform === 'ios' ? 'tablet' : 'mobile') + '<span class="grow">' + esc(d.name) + '</span><span class="dot' + (d.online !== false ? ' on' : '') + '"></span></button>';
      if (open) {
        h += '<div class="nav-sub">' + sectionsFor(d).filter((s) => s.id !== 'overview').map((s) =>
          '<button class="nav-item" data-nav="dev" data-id="' + d.id + '" data-sec="' + s.id + '"' + (S.section === s.id ? ' aria-current="true"' : '') + '>' + icon(s.icon, 'sm') + '<span class="grow">' + s.label + '</span></button>').join('') + '</div>';
      }
    });
    h += '</nav></div><div class="side-foot">' +
      '<button class="nav-item" data-nav="host"' + cur('host') + '>' + icon('shield') + '<span class="grow">This device</span></button>' +
      '<button class="nav-item" data-nav="transfers"' + (S.drawer ? ' aria-current="true"' : '') + '>' + icon('arrowDown') + '<span class="grow">Transfers</span><span class="badge-n num" data-xfer-badge hidden></span></button>' +
      '<button class="nav-item" data-nav="theme">' + icon(isDark() ? 'sun' : 'moon') + '<span class="grow">' + (isDark() ? 'Light theme' : 'Dark theme') + '</span></button></div>';
    side.innerHTML = h;
    renderXferBadges();
  }
  function renderTabs() {
    const nav = $('#tabs'); if (!nav) return;
    const tab = (v, ic, label, curr, extra) => '<button data-nav="' + v + '"' + (extra || '') + (curr ? ' aria-current="true"' : '') + '>' + icon(ic) + '<span>' + label + '</span>' + (v === 'transfers' ? '<span class="badge-n" data-xfer-badge hidden></span>' : '') + '</button>';
    let h = '';
    if (S.view === 'device' && devById(S.dev)) {
      const d = devById(S.dev); const secs = sectionsFor(d);
      const show = secs.length <= 5 ? secs : secs.slice(0, 4);
      if (secs.length > 5 && show.every((s) => s.id !== S.section)) show[3] = secs.find((s) => s.id === S.section);
      h = show.map((s) => tab('dev', s.icon, s.label, S.section === s.id, ' data-id="' + d.id + '" data-sec="' + s.id + '"')).join('');
      if (secs.length > 5) h += tab('more', 'more', 'More', false);
    } else {
      h = tab('home', 'devices', 'Devices', S.view === 'home') + tab('host', 'shield', 'This device', S.view === 'host') + tab('transfers', 'arrowDown', 'Transfers', S.drawer);
    }
    nav.innerHTML = h;
    $('.main').classList.add('has-tabs');
    renderXferBadges();
  }
  function moreSheet() {
    const d = devById(S.dev); if (!d) return;
    const s = sheet('<h2>' + esc(d.name) + '</h2><p class="lead">Choose a section</p><div class="nav">' + sectionsFor(d).map((x) =>
      '<button class="nav-item" data-sec="' + x.id + '"' + (S.section === x.id ? ' aria-current="true"' : '') + '>' + icon(x.icon) + '<span class="grow">' + x.label + '</span></button>').join('') +
      '<button class="nav-item" data-home>' + icon('devices') + '<span class="grow">All devices</span></button></div>');
    s.el.addEventListener('click', (e) => {
      const b = e.target.closest('[data-sec]'); if (b) { s.close(); openDevice(d.id, b.dataset.sec); }
      if (e.target.closest('[data-home]')) { s.close(); go({ view: 'home', dev: null }); }
    });
  }
  let topActions = null;
  function setTop(o) {
    const tb = $('#topbar');
    topActions = o.onAction || null;
    tb.innerHTML = (o.back ? '<button class="icon-btn top-back" data-top="back" aria-label="Back">' + icon('chevL') + '</button>' : '') +
      '<div style="flex:1;min-width:0"><h1>' + esc(o.title) + '</h1>' + (o.sub ? '<div class="sub">' + o.sub + '</div>' : '') + '</div>' +
      (o.actions || '') + '<button class="icon-btn top-theme" data-top="theme" aria-label="Toggle theme" style="' + (narrowMq.matches ? '' : 'display:none') + '">' + icon(isDark() ? 'sun' : 'moon') + '</button>';
    tb.onclick = (e) => {
      const b = e.target.closest('[data-top]'); if (!b) return;
      if (b.dataset.top === 'back') return o.back();
      if (b.dataset.top === 'theme') return toggleTheme();
      if (topActions) topActions(b.dataset.top, b, e);
    };
  }
  function renderTopTheme() { const b = $('.top-theme'); if (b) b.innerHTML = icon(isDark() ? 'sun' : 'moon'); }

  /* ---------- navigation ---------- */
  function go(next, opts) {
    const run = () => { Object.assign(S, next); renderAll(); };
    if (document.startViewTransition && !reduced.matches && !(opts && opts.instant)) document.startViewTransition(run); else run();
  }
  async function openDevice(id, sec) {
    const d = devById(id); if (!d) return;
    const section = sec || (S.dev === id ? S.section : 'overview');
    if (!(S.sessions[id] && S.sessions[id].open)) {
      if (d.online === false) { toast(d.name + ' is offline. Make sure Tailscale is running on it.', 'bad'); return; }
      try { await unlock(d); } catch (e) { return; }
    }
    devcon.api(id, 'GET', '/v1/info').then((i) => { if (i && i.linkToYou) { S.peerLink[id] = i.linkToYou; renderSide(); } }).catch(() => {});
    go({ view: 'device', dev: id, section });
  }
  function renderAll() {
    S.cleanup.forEach((f) => { try { f(); } catch (e) { /* */ } }); S.cleanup = [];
    renderSide(); renderTabs();
    const sc = $('#scroll'); sc.scrollTop = 0; $('#topbar').classList.remove('scrolled');
    const page = document.createElement('div');
    page.className = 'page view-in';
    sc.replaceChildren(page);
    const ctx = { el: page, scroll: sc, setTop, onCleanup: (f) => S.cleanup.push(f) };
    if (S.view === 'host') return hostView(ctx);
    if (S.view === 'device') {
      const d = devById(S.dev); if (!d) return go({ view: 'home' }, { instant: true });
      ctx.dev = d;
      ctx.api = (verb, path, body, o) => papi(d, verb, path, body, o);
      ctx.url = (path) => devcon.url(d.id, path);
      const back = () => go({ view: 'home', dev: null });
      const sec = SECTIONS.find((s) => s.id === S.section) || SECTIONS[0];
      ctx.back = back;
      setTop({ title: sec.id === 'overview' ? d.name : sec.label, sub: sec.id === 'overview' ? '' : esc(d.name), back });
      const fn = DC.sections && DC.sections[sec.id];
      if (fn) return fn(ctx);
      page.innerHTML = '<div class="empty">' + icon('info') + '<b>Not available</b></div>';
      return;
    }
    return homeView(ctx);
  }

  /* ---------- home ---------- */
  // Forget a device on THIS device (it stays paired on the other side until unpaired there too).
  async function removeDevice(id) {
    const d = devById(id); if (!d) return;
    const ok = await confirmSheet({ title: 'Remove ' + d.name + '?', body: 'It disappears from your devices here and its pairing is deleted on this device. To use it again, pair it again with a new code. (On ' + d.name + ' itself you can also unpair this device under This device → Paired devices.)', action: 'Remove', danger: true });
    if (!ok) return;
    try {
      await devcon.call('session.close', { id }).catch(() => {});
      await devcon.call('peers.unpair', { id });
      delete S.sessions[id]; delete PW[id]; delete BIO_OK[id]; delete S.peerLink[id];
      if (S.dev === id) go({ view: 'home', dev: null });
      await refreshDevices();
      toast('Removed ' + d.name);
    } catch (e) { toast(e.message || 'Could not remove ' + d.name, 'bad'); }
  }
  async function refreshDevices() {
    try {
      const list = await devcon.call('peers.list');
      list.forEach((d) => { const old = devById(d.id); if (old && old.capabilities && !d.capabilities) d.capabilities = old.capabilities; });
      S.devices = list;
      list.forEach((d) => { if (d.session && !S.sessions[d.id]) S.sessions[d.id] = { open: true, stepUpUntil: d.stepUpUntil || 0 }; });
    } catch (e) { toast('Couldn’t load devices: ' + e.message, 'bad'); }
  }
  function homeView(ctx) {
    setTop({ title: 'Devices', actions: '<button class="btn primary" data-top="add">' + icon('plus', 'sm') + '<span>Add device</span></button>', onAction: (a) => a === 'add' && addDeviceFlow() });
    const el = ctx.el;
    const draw = () => {
      let h = devcon.demo ? '<div class="demo-banner">' + icon('info', 'sm') + '<span>Preview with sample data. Connection password for every device: <b class="mono">' + window.Demo.PASSWORD + '</b></span></div>' : '';
      h += '<div class="home-intro"><p>Open a device to use its files, photos, messages and screen. Everything travels over your tailnet, straight between your own devices.</p></div>';
      h += '<div class="dev-grid">';
      S.devices.forEach((d) => {
        const info = d.lastInfo || null; const lvl = battLevel(info); const net = netLabel(info && info.network);
        const unlocked = S.sessions[d.id] && S.sessions[d.id].open;
        h += '<button class="dev-card' + (d.online === false ? ' off' : '') + '" data-open="' + d.id + '"><span class="dev-remove" role="button" tabindex="0" title="Remove this device" aria-label="Remove ' + esc(d.name) + '" data-remove="' + d.id + '">' + icon('trash', 'sm') + '</span><div class="dev-art">' + deviceArt(d, info) + '</div><div class="dev-body">' +
          '<div class="dev-name">' + esc(d.name) + '</div>' +
          '<div class="dev-meta"><span>' + esc(d.os || PLATFORM[d.platform] || d.platform) + '</span><span class="mono">' + esc(d.address || '') + '</span></div>' +
          '<div class="dev-chips">' + linkChip(d) + '</div>' +
          '<div class="dev-chips">' +
          (lvl != null ? '<span class="chip' + (lvl <= 15 ? ' bad' : '') + '">' + icon(battCharging(info) ? 'bolt' : 'battery') + lvl + '%' + (battCharging(info) ? ' charging' : '') + '</span>' : '') +
          (info && info.locked != null ? '<span class="chip">' + icon(info.locked ? 'lock' : 'unlock') + (info.locked ? 'Screen locked' : 'In use') + '</span>' : '') +
          (net ? '<span class="chip">' + icon(net.ic) + esc(net.t) + '</span>' : '') +
          (unlocked ? '<span class="chip accent">' + icon('check') + 'Connected</span>' : '') +
          '</div>' + (info && info.time ? '<div class="muted" style="font-size:var(--fs-xs)">Status ' + fmt.ago(info.time) + '</div>' : '') + '</div></button>';
      });
      h += '<button class="dev-add" data-add>' + icon('plus') + '<div><b>Add a device</b><div class="muted" style="font-size:var(--fs-sm)">Find DevCon on your tailnet and pair with a code</div></div></button></div>';
      h += '<div class="panel host-strip" id="host-strip"><div class="row"><span class="sk" style="width:40px;height:40px;border-radius:12px"></span><div style="flex:1"><div class="sk sk-line" style="width:40%"></div><div class="sk sk-line" style="width:60%"></div></div></div></div>';
      el.innerHTML = h;
      loadHostStrip();
    };
    async function loadHostStrip() {
      if (devcon.platform === 'ios') { const hs = $('#host-strip'); if (hs) hs.remove(); return; }
      try {
        const st = await devcon.call('host.status');
        const hs = $('#host-strip'); if (!hs) return;
        const n = (st.sessions || []).length;
        hs.innerHTML = '<div class="row"><span class="fs-ic ' + (st.sharing ? 'aud' : 'gen') + '" style="width:40px;height:40px;border-radius:12px">' + icon('shield') + '</span><div style="min-width:0"><div class="t">' +
          (st.sharing ? 'This device is shared' : 'Sharing is off') + '</div><div class="s">' + (st.sharing ? (n ? n + ' device' + (n > 1 ? 's' : '') + ' connected now: ' + st.sessions.map((s) => esc(s.name)).join(', ') : 'No one is connected') : 'Paired devices can’t open this device') + '</div></div></div>' +
          '<button class="btn" data-host>Manage</button>';
      } catch (e) { const hs = $('#host-strip'); if (hs) hs.remove(); }
    }
    el.onclick = (e) => {
      const r = e.target.closest('[data-remove]'); if (r) { e.stopPropagation(); return removeDevice(r.dataset.remove); }
      const o = e.target.closest('[data-open]'); if (o) return openDevice(o.dataset.open);
      if (e.target.closest('[data-add]')) return addDeviceFlow();
      if (e.target.closest('[data-host]')) return go({ view: 'host' });
    };
    if (!S.devices.length) el.innerHTML = '<div class="dev-grid">' + [1, 2].map(() => '<div class="dev-card"><div class="sk" style="width:100px;height:100px;border-radius:20px"></div><div><div class="sk sk-line" style="width:60%;height:16px"></div><div class="sk sk-line" style="width:80%"></div><div class="sk sk-line" style="width:40%"></div></div></div>').join('') + '</div>';
    refreshDevices().then(() => { if (S.view === 'home') { draw(); renderSide(); } });
    if (S.devices.length) draw();
    const t = setInterval(() => refreshDevices().then(() => { if (S.view === 'home' && !document.querySelector('.layer')) draw(); }), 30000);
    ctx.onCleanup(() => clearInterval(t));
  }

  /* ---------- add device ---------- */
  function addDeviceFlow() {
    const s = sheet('', { wide: true, onClose: () => { if (state === 'pending' && pairing) devcon.call('peers.pairCancel', { address: pairing.address, port: pairing.port }).catch(() => {}); clearInterval(ringT); } });
    let state = 'discover', ringT = null, pairing = null;
    function discover() {
      state = 'discover';
      s.set('<div class="sheet-icon">' + icon('devices', 'lg') + '</div><h2>Add a device</h2><p class="lead">Devices on your tailnet that run DevCon with sharing turned on.</p>' +
        '<div class="pair-list" id="pl">' + [1, 2, 3].map(() => '<div class="pair-row"><span class="sk" style="width:38px;height:38px;border-radius:11px"></span><div class="grow"><div class="sk sk-line" style="width:50%"></div><div class="sk sk-line" style="width:30%"></div></div></div>').join('') + '</div>' +
        '<form class="field" id="manual" style="margin-top:16px"><label for="addr-in">Or enter a tailnet address</label><div style="display:flex;gap:8px"><input id="addr-in" class="input mono" placeholder="100.x.y.z or hostname" autocomplete="off"><button class="btn">Pair</button></div></form>');
      s.el.querySelector('#manual').onsubmit = (e) => { e.preventDefault(); const v = s.el.querySelector('#addr-in').value.trim(); if (v) pair({ address: v, name: v }); };
      devcon.call('peers.discover').then((list) => {
        const pl = s.el.querySelector('#pl'); if (!pl) return;
        if (!list.length) { pl.innerHTML = '<div class="empty" style="padding:24px">' + icon('search') + '<p>No DevCon devices found. Open DevCon on the other device and turn on sharing.</p></div>'; return; }
        pl.innerHTML = list.map((d, i) => '<button class="pair-row" data-i="' + i + '"' + (d.paired ? ' disabled' : '') + '><span class="ic">' + icon(d.platform === 'windows' ? 'laptop' : d.platform === 'ios' ? 'tablet' : 'mobile') + '</span>' +
          '<div class="grow"><div style="font-weight:600">' + esc(d.name) + '</div><div class="muted mono" style="font-size:var(--fs-xs)">' + esc(d.address) + (d.hostname ? ' · ' + esc(d.hostname) : '') + '</div></div>' +
          (d.paired ? '<span class="chip ok">' + icon('check') + 'Paired</span>' : '<span class="btn sm primary">Pair</span>') + '</button>').join('') +
          '<button class="btn ghost sm" data-rescan style="align-self:flex-start;margin:6px 8px 0">' + icon('refresh', 'sm') + 'Scan again</button>';
        pl.onclick = (e) => { const b = e.target.closest('[data-i]'); if (b) pair(list[+b.dataset.i]); if (e.target.closest('[data-rescan]')) discover(); };
      }).catch((e) => { const pl = s.el.querySelector('#pl'); if (pl) pl.innerHTML = '<div class="err-msg">' + icon('alert', 'sm') + esc(e.message) + '</div>'; });
    }
    async function pair(d) {
      state = 'starting';
      s.set('<h2>Pairing with ' + esc(d.name) + '</h2><div class="pair-state"><span class="spinner"></span>Contacting ' + esc(d.address) + '…</div>');
      let r;
      pairing = d;
      try { r = await devcon.call('peers.pair', { address: d.address, port: d.port }); }
      catch (e) { return result('error', d, e.message); }
      const name = r.name || d.name;
      state = 'pending';
      const code = fmt.code(r.code);
      s.set('<h2>Confirm the code on ' + esc(name) + '</h2><p class="lead">Check that ' + esc(name) + ' shows the same code, then tap Accept on it.</p>' +
        '<div class="pair-code"><div class="code num" aria-label="Pairing code ' + esc(r.code) + '">' + code.split('').map((c, i) => '<span style="animation-delay:' + i * 45 + 'ms">' + (c === ' ' ? '&nbsp;' : c) + '</span>').join('') + '</div>' +
        '<svg class="ring" viewBox="0 0 64 64"><circle cx="32" cy="32" r="28" style="stroke:var(--surface-3)"/><circle id="ring" cx="32" cy="32" r="28" style="stroke:var(--accent);stroke-linecap:round;transform:rotate(-90deg);transform-origin:center" stroke-dasharray="176" stroke-dashoffset="0"/>' +
        '<text id="ring-t" x="32" y="37" text-anchor="middle" style="fill:var(--ink-2);font:600 13px var(--font)">120</text></svg>' +
        '<div class="pair-state"><span class="spinner"></span>Waiting for ' + esc(name) + '</div></div><div class="actions"><button class="btn" data-close>Cancel</button></div>');
      const t0 = Date.now();
      ringT = setInterval(() => {
        const left = Math.max(0, 120 - (Date.now() - t0) / 1000);
        const ring = s.el.querySelector('#ring'), tt = s.el.querySelector('#ring-t');
        if (ring) ring.setAttribute('stroke-dashoffset', String(176 * (1 - left / 120)));
        if (tt) tt.textContent = Math.ceil(left);
      }, 250);
      let st;
      try {
        do { st = await devcon.call('peers.pairWait', { address: r.address || d.address, port: r.port || d.port, id: r.id }); } while (st.state === 'pending' && state === 'pending');
      } catch (e) { st = { state: 'error', error: e.message }; }
      clearInterval(ringT);
      if (state !== 'pending') return;
      result(st.state, Object.assign({}, d, { name, id: r.id || (st.peer && st.peer.id) || d.id }), st.error);
    }
    function result(kind, d, msg) {
      state = kind;
      const ok = kind === 'accepted';
      const txt = { accepted: [d.name + ' is paired', 'Set or check the connection password on ' + d.name + ', then open it from your devices.'],
        declined: [d.name + ' declined', 'The request was declined on ' + d.name + '. Start again if that was a mistake.'],
        expired: ['The request timed out', 'Nobody accepted on ' + d.name + ' within 2 minutes. Try again and keep that device at hand.'],
        error: ['Couldn’t pair', msg || 'The device didn’t answer. Check that DevCon is open and sharing is on.'] }[kind] || ['Couldn’t pair', msg || ''];
      s.set('<div class="sheet-icon ' + (ok ? '' : 'bad') + '" style="' + (ok ? 'background:var(--ok-soft);color:var(--ok)' : '') + '">' + icon(ok ? 'check' : 'x', 'lg') + '</div><h2>' + esc(txt[0]) + '</h2><p class="lead">' + esc(txt[1]) + '</p>' +
        '<div class="actions">' + (ok ? '<button class="btn" data-close>Done</button><button class="btn primary" data-openit>Open ' + esc(d.name) + '</button>' : '<button class="btn" data-close>Close</button><button class="btn primary" data-again>Try again</button>') + '</div>');
      if (ok) refreshDevices().then(() => { if (S.view === 'home') renderAll(); else renderSide(); });
      s.el.onclick = (e) => {
        if (e.target.closest('[data-again]')) discover();
        if (e.target.closest('[data-openit]')) { s.close(); openDevice(d.id); }
      };
    }
    discover();
  }

  /* ---------- host (this device) ---------- */
  const CAP_INFO = {
    info: ['Status', 'Battery, storage, network and device model'], files: ['Files', 'Browse, download and upload files'], photos: ['Photos', 'Gallery, albums and videos'],
    sms: ['Messages', 'Read conversations and send texts'], contacts: ['Contacts', 'Names, numbers and emails'], calls: ['Call history', 'Calls log and starting calls'],
    notifications: ['Notifications', 'Live notifications and dismissing them'], location: ['Location', 'Current position and 90-day history'], apps: ['Apps', 'Installed apps and opening them'],
    screen: ['Screen control', 'See and control the screen'], power: ['Power', 'Lock, sleep, restart and shut down'], rdp: ['Remote Desktop', 'Open Windows Remote Desktop for a paired device'],
  };
  // This device → Saved passwords: the devices whose connection password the shell keeps behind biometrics.
  function savedPwPanel() {
    const lbl = bioLabel(), saved = S.devices.filter((d) => d.passwordSaved);
    if (!lbl && !saved.length) return '';
    return '<div class="panel sec"><div class="sec-head">' + icon('key') + '<h3 class="h3">Saved passwords</h3></div><p class="muted" style="margin:0 0 12px;font-size:var(--fs-sm)">' +
      (lbl ? 'Connection passwords this device unlocks with ' + esc(lbl) + '.' : 'Biometric unlock isn’t available on this device right now.') + '</p><div class="rows">' +
      (saved.length ? saved.map((d) => '<div class="row-item"><span class="ic">' + icon('lock', 'sm') + '</span><div class="grow"><div class="t">' + esc(d.name) + '</div></div><button class="btn sm" data-forget="' + esc(d.id) + '" data-name="' + esc(d.name) + '">Forget</button></div>').join('')
        : '<div class="muted" style="padding:6px 0">None yet. Tick “Unlock with ' + esc(lbl) + ' next time” when you unlock a device.</div>') + '</div></div>';
  }
  async function forgetPassword(id, name) {
    try { await devcon.call('session.forgetPassword', { id }); } catch (x) { toast(x.message, 'bad'); return; }
    const d = devById(id); if (d) d.passwordSaved = false;
    delete BIO_OK[id];
    toast('Forgot the saved password for ' + (name || 'this device'));
  }
  function hostView(ctx) {
    setTop({ title: 'This device', back: () => go({ view: 'home' }) });
    const el = ctx.el;
    if (devcon.platform === 'ios') {
      el.innerHTML = '<div class="empty">' + icon('tablet') + '<b>This iPad opens your other devices</b><p>iPadOS doesn’t allow DevCon to share this device. Your phone and laptop can still be opened from here.</p></div>' +
        '<div class="host-grid">' + savedPwPanel() + '</div>';
      el.onclick = async (e) => { const b = e.target.closest('[data-forget]'); if (b) { await forgetPassword(b.dataset.forget, b.dataset.name); hostView(ctx); } };
      return;
    }
    el.innerHTML = '<div class="host-grid"><div class="panel span"><div class="share-hero"><span class="sk" style="width:56px;height:56px;border-radius:16px"></span><div class="txt"><div class="sk sk-line" style="width:30%;height:16px"></div><div class="sk sk-line" style="width:60%"></div></div></div></div>' +
      [1, 2, 3, 4].map(() => '<div class="panel sec"><div class="sk sk-line" style="width:40%;height:16px"></div><div class="sk sk-line"></div><div class="sk sk-line" style="width:70%"></div></div>').join('') + '</div>';
    let st, paired, caps, auditRows;
    async function load() {
      [st, paired, caps, auditRows] = await Promise.all([devcon.call('host.status'), devcon.call('host.pairedDevices'), devcon.call('host.capabilities'), devcon.call('host.audit', { limit: 60 })]);
      draw();
    }
    function draw() {
      const sess = st.sessions || [];
      const capKeys = Object.keys(caps);
      el.innerHTML = '<div class="host-grid">' +
        '<div class="panel span"><div class="share-hero' + (st.sharing ? ' on' : '') + '"><span class="glyph">' + icon('shield', 'lg') + '</span><div class="txt"><div class="t">' + (st.sharing ? 'Sharing is on' : 'Sharing is off') + '</div>' +
        '<div class="s">' + (st.sharing ? 'Paired devices can connect to <span class="mono">' + esc(st.address) + ':' + esc(st.port) + '</span> with the connection password.' : 'Nothing listens on this device. Paired devices can’t connect.') + '</div>' +
        '<div class="s" style="margin-top:4px">Fingerprint <span class="mono" title="' + esc(st.fingerprint) + '">' + esc((st.fingerprint || '').replace(/(.{4})/g, '$1 ').slice(0, 39)) + '…</span></div></div>' +
        '<label class="switch" title="Sharing"><input type="checkbox" id="share-sw" ' + (st.sharing ? 'checked' : '') + ' aria-label="Share this device"><span></span></label></div></div>' +

        '<div class="panel sec"><div class="sec-head">' + icon('users') + '<h3 class="h3">Connected now</h3><span class="chip' + (sess.length ? ' ok' : '') + '">' + sess.length + '</span></div><div class="rows">' +
        (sess.length ? sess.map((x) => '<div class="row-item"><span class="ic">' + icon('link', 'sm') + '</span><div class="grow"><div class="t">' + esc(x.name) + '</div><div class="s">Since ' + fmt.time(x.since) + ' · <span class="mono">' + esc(x.address || '') + '</span></div></div>' + (x.clientId ? '<button class="btn sm danger" data-disc="' + esc(x.clientId) + '">Disconnect</button>' : '') + '</div>').join('') +
          (sess.some((x) => !x.clientId) ? '<button class="btn sm danger" data-disc-all style="align-self:flex-start;margin-top:8px">Disconnect everyone</button>' : '')
          : '<div class="muted" style="padding:6px 0">No one is connected.</div>') + '</div></div>' +

        (devcon.platform === 'android' ? '<div class="panel sec"><div class="sec-head">' + icon('cast') + '<h3 class="h3">Phone setup &amp; screen control</h3></div><p class="muted" style="margin:0 0 12px;font-size:var(--fs-sm)">Permissions, what paired devices may use, and the Wireless debugging pairing that screen control needs.</p><button class="btn primary" data-setup>Open phone setup</button></div>' : '') +
        '<div class="panel sec"><div class="sec-head">' + icon('key') + '<h3 class="h3">Connection password</h3></div><p class="muted" style="margin:0 0 12px;font-size:var(--fs-sm)">' +
        (st.passwordSet ? 'Set. Paired devices need it to connect, and again for sensitive actions like deleting files or controlling the screen.' : 'Not set yet. Paired devices can’t connect until you set one.') + '</p>' +
        '<button class="btn' + (st.passwordSet ? '' : ' primary') + '" data-pw>' + (st.passwordSet ? 'Change password' : 'Set password') + '</button></div>' +

        savedPwPanel() +
        '<div class="panel sec"><div class="sec-head">' + icon('devices') + '<h3 class="h3">Paired devices</h3></div><div class="rows">' +
        (paired.length ? paired.map((p) => '<div class="row-item"><span class="ic">' + icon(p.platform === 'windows' ? 'laptop' : p.platform === 'ios' ? 'tablet' : 'mobile', 'sm') + '</span><div class="grow"><div class="t">' + esc(p.name) + '</div><div class="s">Paired ' + fmt.short(p.pairedAt) + ' · <span class="mono">' + esc(p.fingerprint || p.id) + '</span></div></div><button class="btn sm" data-unpair="' + esc(p.id) + '" data-name="' + esc(p.name) + '">Unpair</button></div>').join('')
          : '<div class="muted" style="padding:6px 0">No paired devices. Pair from another device’s “Add device”.</div>') + '</div></div>' +

        '<div class="panel sec"><div class="sec-head">' + icon('sliders') + '<h3 class="h3">What paired devices can use</h3></div><div class="rows">' +
        capKeys.map((k) => { const ci = CAP_INFO[k] || devcon.capLabels[k] || [k, '']; return '<div class="row-item"><div class="grow"><div class="t">' + esc(ci[0]) + '</div><div class="s">' + esc(ci[1]) + '</div></div><label class="switch"><input type="checkbox" data-cap="' + esc(k) + '" ' + (caps[k] ? 'checked' : '') + ' aria-label="' + esc(ci[0]) + '"><span></span></label></div>'; }).join('') + '</div></div>' +

        '<div class="panel sec span"><div class="sec-head">' + icon('log') + '<h3 class="h3">Activity log</h3><span class="muted" style="font-size:var(--fs-xs)">Kept 30 days</span><button class="icon-btn" data-audit-refresh aria-label="Refresh">' + icon('refresh', 'sm') + '</button></div>' +
        '<div class="table-wrap"><table class="audit"><thead><tr><th>Time</th><th>Device</th><th>Action</th><th>Target</th><th>Result</th></tr></thead><tbody>' +
        auditRows.map((a) => '<tr><td class="num" style="white-space:nowrap">' + fmt.short(a.time) + (fmt.short(a.time).indexOf(':') < 0 ? ' ' + fmt.time(a.time) : '') + '</td><td style="white-space:nowrap">' + esc(a.client) + '</td><td class="mono">' + esc(a.action) + '</td><td class="mono" style="word-break:break-all">' + esc(a.target) + '</td><td class="' + (a.result === 'ok' ? 'res-ok' : 'res-bad') + '">' + esc(a.result === 'ok' ? 'Allowed' : a.result.replace(/_/g, ' ')) + '</td></tr>').join('') +
        '</tbody></table></div></div></div>';
    }
    el.onchange = async (e) => {
      const t = e.target;
      if (t.id === 'share-sw') {
        if (!t.checked && !(await confirmSheet({ title: 'Stop sharing this device?', body: 'Every open connection ends now and paired devices can’t reconnect until you turn sharing back on.', action: 'Stop sharing', danger: true }))) { t.checked = true; return; }
        try { const r = await devcon.call('host.setSharing', { on: t.checked }); st.sharing = r.sharing; if (!r.sharing) st.sessions = []; draw(); toast(st.sharing ? 'Sharing is on' : 'Sharing stopped'); } catch (x) { t.checked = !t.checked; toast(x.message, 'bad'); }
      }
      if (t.dataset.cap) {
        try { caps = await devcon.call('host.setCapability', { name: t.dataset.cap, on: t.checked }); } catch (x) { t.checked = !t.checked; toast(x.message, 'bad'); }
      }
    };
    el.onclick = async (e) => {
      if (e.target.closest('[data-setup]')) { devcon.call('host.openSetup').catch((x) => toast(x.message, 'bad')); return; }
      const b = e.target.closest('button'); if (!b) return;
      if (b.dataset.forget) { await forgetPassword(b.dataset.forget, b.dataset.name); draw(); return; }
      if (b.dataset.disc) { try { await devcon.call('host.disconnect', { clientId: b.dataset.disc }); } catch (x) { return toast(x.message, 'bad'); } st = await devcon.call('host.status'); draw(); toast('Disconnected'); }
      if (b.hasAttribute('data-disc-all')) { try { await devcon.call('host.disconnectAll'); } catch (x) { return toast(x.message, 'bad'); } st = await devcon.call('host.status'); draw(); toast('Disconnected everyone'); }
      if (b.dataset.unpair) {
        if (await confirmSheet({ title: 'Unpair ' + b.dataset.name + '?', body: 'Its connection ends now. To connect again it has to pair with a new code.', action: 'Unpair', danger: true })) {
          await devcon.call('host.unpair', { id: b.dataset.unpair }); paired = await devcon.call('host.pairedDevices'); st = await devcon.call('host.status'); draw(); toast('Unpaired ' + b.dataset.name);
        }
      }
      if (b.hasAttribute('data-pw')) passwordChangeSheet(st, () => { st.passwordSet = true; draw(); });
      if (b.hasAttribute('data-audit-refresh')) { auditRows = await devcon.call('host.audit', { limit: 60 }); draw(); }
    };
    load().catch((x) => { el.innerHTML = '<div class="empty">' + icon('alert') + '<b>Couldn’t read this device’s settings</b><p>' + esc(x.message) + '</p></div>'; });
  }
  function passwordChangeSheet(st, done) {
    const s = sheet('<div class="sheet-icon">' + icon('key', 'lg') + '</div><h2>' + (st.passwordSet ? 'Change connection password' : 'Set connection password') + '</h2>' +
      '<p class="lead">Use at least 8 characters. Paired devices type this to connect.</p><form class="stack" autocomplete="off">' +
      (st.passwordSet ? '<div class="field"><label for="pw-cur">Current password</label><input id="pw-cur" class="input" type="password" autocomplete="current-password"></div>' : '') +
      '<div class="field"><label for="pw-new">New password</label><input id="pw-new" class="input" type="password" minlength="8" autocomplete="new-password"></div>' +
      '<div class="field"><label for="pw-rep">Repeat new password</label><input id="pw-rep" class="input" type="password" autocomplete="new-password"></div>' +
      '<div class="err-msg" role="alert"></div><div class="actions" style="margin-top:0"><button type="button" class="btn" data-close>Cancel</button><button class="btn primary">Save password</button></div></form>');
    s.el.querySelector('form').onsubmit = async (e) => {
      e.preventDefault();
      const cur = s.el.querySelector('#pw-cur'), nw = s.el.querySelector('#pw-new').value, rep = s.el.querySelector('#pw-rep').value, er = s.el.querySelector('.err-msg');
      if (nw.length < 8) { er.innerHTML = icon('alert', 'sm') + 'Use at least 8 characters.'; return; }
      if (nw !== rep) { er.innerHTML = icon('alert', 'sm') + 'The two passwords don’t match.'; return; }
      try { await devcon.call('host.setPassword', { current: cur ? cur.value : undefined, password: nw }); s.close(); toast('Password saved'); done(); }
      catch (x) { er.innerHTML = icon('alert', 'sm') + esc(x.code === 'bad_password' ? 'The current password is wrong.' : x.message); }
    };
  }

  /* ---------- context menu ---------- */
  function ctxMenu(x, y, items) {
    closeCtx();
    const m = document.createElement('div'); m.className = 'ctx'; m.id = 'ctx'; m.setAttribute('role', 'menu');
    m.innerHTML = items.map((it, i) => it === '-' ? '<hr>' : '<button role="menuitem" data-i="' + i + '" class="' + (it.danger ? 'danger' : '') + '">' + icon(it.icon, 'sm') + esc(it.label) + '</button>').join('');
    document.body.appendChild(m);
    const r = m.getBoundingClientRect();
    m.style.left = Math.max(8, Math.min(x, innerWidth - r.width - 8)) + 'px';
    m.style.top = Math.max(8, Math.min(y, innerHeight - r.height - 8)) + 'px';
    m.onclick = (e) => { const b = e.target.closest('[data-i]'); if (b) { closeCtx(); items[+b.dataset.i].run(); } };
    setTimeout(() => { document.addEventListener('pointerdown', outside, true); document.addEventListener('keydown', escCtx, true); }, 0);
    const f = m.querySelector('button'); if (f) f.focus();
  }
  function outside(e) { if (!e.target.closest('#ctx')) closeCtx(); }
  function escCtx(e) { if (e.key === 'Escape') closeCtx(); }
  function closeCtx() { const m = $('#ctx'); if (m) m.remove(); document.removeEventListener('pointerdown', outside, true); document.removeEventListener('keydown', escCtx, true); }

  /* ---------- live channel per device ---------- */
  // Reconnects with backoff (2 s → 60 s) only while that device's view is open and its session can be had: a socket
  // that closes without opening usually means the session idled out (401), so it re-authenticates silently first.
  const live = {};
  function liveFor(dev) {
    if (live[dev.id]) return live[dev.id];
    const L = { subs: {}, sock: null, timer: null, delay: 2000, opened: false, ended: false };
    const wanted = () => live[dev.id] === L && !L.ended && S.view === 'device' && S.dev === dev.id && Object.keys(L.subs).some((k) => L.subs[k].length);
    const schedule = () => {
      if (L.timer || !wanted()) return;
      L.timer = setTimeout(retry, L.delay);
      L.delay = Math.min(L.delay * 2, 60000);
    };
    const retry = async () => {
      L.timer = null;
      if (L.sock || !wanted()) return;
      const ss = S.sessions[dev.id];
      if (!L.opened || !(ss && ss.open)) {
        if (ss) ss.open = false;
        if (!(await silentAuth(dev, false, false))) return;   // no session to be had silently: stop until the view asks again
        if (L.sock || !wanted()) return;
      }
      connect();
    };
    const connect = () => {
      L.opened = false;
      try { L.sock = devcon.ws(dev.id, '/v1/ws'); } catch (e) { L.sock = null; schedule(); return; }
      const sock = L.sock;
      sock.onopen = () => { L.opened = true; L.delay = 2000; sock.send(JSON.stringify({ sub: ['notifications', 'info', 'transfers', 'session', 'sms'] })); };
      sock.onmessage = (ev) => {
        let m; try { m = JSON.parse(ev.data); } catch (e) { return; }
        if (m.topic === 'session' && m.data && m.data.event === 'ending') {
          if (S.sessions[dev.id]) S.sessions[dev.id].open = false;
          if (m.data.reason !== 'expired') L.ended = true;   // ended by the host's owner: don't reopen behind their back
          toast('Connection to ' + dev.name + ' ended' + (m.data.reason ? ': ' + m.data.reason : ''), 'bad');
        }
        (L.subs[m.topic] || []).forEach((f) => f(m.data));
      };
      sock.onclose = () => { if (L.sock === sock) L.sock = null; if (live[dev.id] === L) schedule(); };
    };
    L.on = (topic, fn) => {
      (L.subs[topic] = L.subs[topic] || []).push(fn);
      if (!L.sock && !L.timer) { L.ended = false; L.delay = 2000; L.opened = true; retry(); }
      return () => { L.subs[topic] = L.subs[topic].filter((f) => f !== fn); };
    };
    live[dev.id] = L;
    return L;
  }

  /* ---------- keyboard ---------- */
  document.addEventListener('keydown', (e) => {
    if (e.target.closest('input, textarea, [contenteditable]') || document.querySelector('.layer, .viewer, .preview')) return;
    if (e.key === 'Escape' && S.drawer) { S.drawer = false; renderDrawer(); renderSide(); }
    if ((e.altKey && e.key === 'ArrowLeft') && S.view !== 'home') go({ view: 'home', dev: null });
    if (S.view === 'device' && e.altKey && /^[1-9]$/.test(e.key)) { const d = devById(S.dev); const s = sectionsFor(d)[+e.key - 1]; if (s) go({ section: s.id }); }
  });
  narrowMq.addEventListener('change', () => { renderTabs(); const b = $('.top-theme'); if (b) b.style.display = narrowMq.matches ? '' : 'none'; });

  Object.assign(DC, { $, $$, esc, fmt, avatar, hueOf, toast, sheet, confirmSheet, promptSheet, unlock, stepUp, papi, startUpload, startDownload, ctxMenu, closeCtx, liveFor, deviceArt, linkChip, netLabel, battLevel, battCharging, go, openDevice, PLATFORM, devById, renderSide, narrowMq, linkOf });

  /* lazy thumbnails: fade in when loaded, drop broken file thumbnails (no inline handlers, CSP-safe) */
  document.addEventListener('load', (e) => { const t = e.target; if (t.tagName === 'IMG' && t.parentNode && t.parentNode.classList && t.parentNode.classList.contains('ph')) t.classList.add('ld'); }, true);
  document.addEventListener('error', (e) => { const t = e.target; if (t.tagName === 'IMG' && t.hasAttribute('data-thumb')) t.remove(); }, true);

  /* ---------- boot ---------- */
  // Pop-out window (Windows shell, screen.popout): index.html#popout=screen&dev=<id>[&app=<pkg>][&label=<name>]
  function popoutParams() {
    const h = location.hash || '';
    if (h.indexOf('#popout=') !== 0) return null;
    const o = {};
    h.slice(1).split('&').forEach((kv) => { const i = kv.indexOf('='); if (i > 0) { try { o[kv.slice(0, i)] = decodeURIComponent(kv.slice(i + 1)); } catch (e) { /* */ } } });
    return o.popout === 'screen' && o.dev ? o : null;
  }
  async function bootPopout(po) {
    document.documentElement.classList.add('popout');
    $('#app').innerHTML = '<div class="popout-root" id="po"><div class="screen-overlay"><span class="spinner"></span></div></div>';
    const root = $('#po');
    const fail = (title, msg) => { root.innerHTML = '<div class="screen-overlay">' + icon('alert') + '<b>' + esc(title) + '</b>' + (msg ? '<span class="muted">' + esc(msg) + '</span>' : '') + '</div>'; };
    try { const i = await devcon.call('app.info'); S.self = i && i.device; if (i && i.platform && (devcon.platform === 'web' || devcon.platform === 'unknown')) devcon.platform = i.platform; } catch (e) { /* optional */ }
    await loadBio();
    await refreshDevices();
    const d = devById(po.dev);
    if (!d) return fail('This device is no longer paired');
    if (!(S.sessions[d.id] && S.sessions[d.id].open)) {
      try { await unlock(d); } catch (e) { return fail('Locked', 'Open ' + d.name + ' in the DevCon window first.'); }
    }
    devcon.on('session.ended', (x) => { if (x && S.sessions[x.id]) S.sessions[x.id].open = false; });
    root.innerHTML = '';
    DC.screenPopout(root, d, { app: po.app || null, label: po.label || null });
  }
  async function boot() {
    const po = popoutParams();
    if (po) return bootPopout(po);
    renderFrame();
    try { const i = await devcon.call('app.info'); S.self = i && i.device; if (i && i.platform && (devcon.platform === 'web' || devcon.platform === 'unknown')) devcon.platform = i.platform; } catch (e) { /* optional */ }
    await loadBio();
    await refreshDevices();
    renderAll();
    devcon.on('peers.changed', () => refreshDevices().then(() => { renderSide(); if (S.view === 'home') renderAll(); }));
    devcon.on('session.ended', (d) => { if (d && S.sessions[d.id]) S.sessions[d.id].open = false; });
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot); else boot();
})();
