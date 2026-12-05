/* Screen section (PROTOCOL.md §5): WebSocket /v1/screen → WebCodecs VideoDecoder → canvas.
   Input is sent back as normalised touch/scroll/key/text messages. In demo mode a simulated phone is drawn.
   - The canvas always fits inside its stage with the video's aspect ratio (letterbox); "Phone size" shows it at
     roughly the real phone's physical size. Pointer coordinates are normalised against the canvas box, so they stay exact.
   - `/v1/screen?app=<package>` shows one app on its own virtual display: on Windows in a pop-out window
     (shell method screen.popout), elsewhere as a tab strip inside this view.
   - #popout=screen&dev=<id>[&app=<pkg>] renders only the phone screen (DC.screenPopout, used by the Windows pop-out).
   - Windows hosts (dev.platform 'windows') use desktop semantics: mouse moves/clicks/drag, wheel, keyboard as DOM codes,
     a toolbar (Ctrl+Alt+Del, Win, Alt+Tab, Esc, type text, display picker), and on touch screens tap = click,
     long-press = right click, two-finger scroll, pinch-zoom/pan on the canvas and an optional trackpad mode. */
(function () {

  // Full screen: in the phone/iPad apps the screen covers the whole display edge to edge and the app hides the system
  // bars (app.immersive); in a desktop browser the Fullscreen API is used. Only a small floating button stays on top
  // (drag it anywhere); tapping it opens the tools, including "exit full screen".
  async function toggleFull(wrapHost) {
    const wrap = wrapHost.querySelector('.screen-wrap') || wrapHost;
    const mobileShell = devcon.platform === 'android' || devcon.platform === 'ios';
    if (!mobileShell && document.fullscreenEnabled) {
      try { document.fullscreenElement ? await document.exitFullscreen() : await wrap.requestFullscreen(); return; } catch (x) { /* fall back below */ }
    }
    const on = !document.body.classList.contains('immersive');
    // The section's entry animation ("view-in", fill-mode both) makes it a containing block for position: fixed in
    // WebKit, which kept the full-screen view inside the page area (sidebar and top bar still showing). Drop it.
    for (let n = wrap; n && n !== document.body; n = n.parentElement) n.classList.remove('view-in');
    document.body.classList.toggle('immersive', on);
    document.body.classList.remove('imm-bar');
    if (!on) document.body.classList.remove('imm-bar-low');
    let btn = wrap.querySelector('.imm-btn');
    if (on && !btn) btn = immButton(wrap, () => toggleFull(wrapHost));
    if (!on && btn) { btn.remove(); if (btn._off) btn._off(); }
    const fs = wrap.querySelector('[data-a="fs"]');
    if (fs) { const t = on ? 'Exit full screen' : 'Full screen'; fs.title = t; fs.setAttribute('aria-label', t); }
    devcon.call('app.immersive', { on }).catch(() => {});
    window.dispatchEvent(new Event('resize'));
    // the shell resizes the web view a moment later (system bars, safe area): lay out again once it has
    setTimeout(() => window.dispatchEvent(new Event('resize')), 350);
  }

  /** The floating full-screen button: tap = show/hide the tools, ✕ (shown with the tools) = exit, drag = move it. */
  function immButton(wrap, exit) {
    const KEY = 'devcon.immBtn';
    const el = document.createElement('div');
    el.className = 'imm-btn';
    el.innerHTML = '<button type="button" class="imm-handle" data-imm="bar" aria-label="Show tools" title="Tools">' + icon('more') + '</button>' +
      '<button type="button" class="imm-exit" data-imm="exit" aria-label="Exit full screen" title="Exit full screen">' + icon('x') + '</button>';
    wrap.appendChild(el);
    let pos = null;
    try { pos = JSON.parse(store.get(KEY, 'null')); } catch (x) { pos = null; }
    if (!pos || !(pos.x >= 0 && pos.x <= 1 && pos.y >= 0 && pos.y <= 1)) pos = { x: 1, y: 0 };
    const place = () => {
      const W = wrap.clientWidth, H = wrap.clientHeight, w = el.offsetWidth || 44, h = el.offsetHeight || 44, m = 6;
      el.style.left = Math.round(m + pos.x * Math.max(0, W - w - 2 * m)) + 'px';
      el.style.top = Math.round(m + pos.y * Math.max(0, H - h - 2 * m)) + 'px';
      el.classList.toggle('rev', pos.x > 0.5); // keep the handle on the outer side; ✕ opens towards the middle
      document.body.classList.toggle('imm-bar-low', pos.y < 0.35);
    };
    place();
    const onResize = () => { if (el.isConnected) place(); else window.removeEventListener('resize', onResize); };
    window.addEventListener('resize', onResize);
    el._off = () => { window.removeEventListener('resize', onResize); if (mo) mo.disconnect(); };
    let drag = null;
    el.addEventListener('pointerdown', (e) => {
      if (!e.target.closest('.imm-handle')) return;
      drag = { id: e.pointerId, sx: e.clientX, sy: e.clientY, l: el.offsetLeft, t: el.offsetTop, moved: false };
      try { el.setPointerCapture(e.pointerId); } catch (x) { /* */ }
      e.preventDefault();
    });
    el.addEventListener('pointermove', (e) => {
      if (!drag || e.pointerId !== drag.id) return;
      const dx = e.clientX - drag.sx, dy = e.clientY - drag.sy;
      if (!drag.moved && Math.hypot(dx, dy) < 8) return;
      drag.moved = true;
      const m = 6, W = wrap.clientWidth, H = wrap.clientHeight, w = el.offsetWidth, h = el.offsetHeight;
      const l = Math.min(Math.max(m, drag.l + dx), W - w - m), t = Math.min(Math.max(m, drag.t + dy), H - h - m);
      pos = { x: W - w - 2 * m > 0 ? (l - m) / (W - w - 2 * m) : 0, y: H - h - 2 * m > 0 ? (t - m) / (H - h - 2 * m) : 0 };
      place();
    });
    const up = (e) => {
      if (!drag || e.pointerId !== drag.id) return;
      const tap = !drag.moved; drag = null;
      if (tap) { document.body.classList.toggle('imm-bar'); place(); }
      else store.set(KEY, JSON.stringify(pos));
    };
    el.addEventListener('pointerup', up);
    el.addEventListener('pointercancel', (e) => { if (drag && e.pointerId === drag.id) drag = null; });
    el.addEventListener('click', (e) => { const b = e.target.closest('[data-imm="exit"]'); if (b) exit(); });
    const mo = new MutationObserver(() => { if (el.isConnected) place(); else mo.disconnect(); });
    mo.observe(document.body, { attributes: true, attributeFilter: ['class'] });
    ['touchstart', 'touchmove', 'dblclick', 'contextmenu', 'gesturestart'].forEach((t) => el.addEventListener(t, (e) => e.stopPropagation(), { passive: true }));
    return el;
  }
  const DC = window.DC;
  const { esc, toast, $ } = DC;
  // Auto quality follows the Tailscale link (linkOf in app.js): same Wi-Fi / direct over the internet / relayed or unknown.
  const LINK = {
    lan: { maxSize: 1600, bitrate: 8000000, fps: 60 },
    internet: { maxSize: 1280, bitrate: 4000000, fps: 45 },
    relay: { maxSize: 1024, bitrate: 2000000, fps: 30 },
  };
  const QUALITY = {
    high: { maxSize: 1920, bitrate: 8000000, fps: 60 },
    saver: { maxSize: 960, bitrate: 1000000, fps: 24 },
  };
  const linkOf = (dev) => (DC.linkOf ? DC.linkOf(dev) : null) || (dev.direct ? 'lan' : null);
  const autoParams = (dev) => LINK[linkOf(dev)] || LINK.relay;
  const paramsFor = (dev, q) => (q === 'auto' || !QUALITY[q] ? autoParams(dev) : QUALITY[q]);
  const autoLabel = (dev) => ({ lan: 'Auto: high quality on your Wi-Fi', internet: 'Auto: balanced, direct over the internet' })[linkOf(dev)] || 'Auto: light, for relayed or unknown links';
  // "Phone size": a 6.7" phone is about 7.0 cm wide. CSS pixels are assumed to be 96 per inch (the shell's display
  // scaling = devicePixelRatio already maps them to physical pixels), capped to the available area.
  const PHONE_SHORT_CSS = (7.0 / 2.54) * 96;
  const KEYMAP = {
    Enter: 'KEYCODE_ENTER', Backspace: 'KEYCODE_DEL', Delete: 'KEYCODE_FORWARD_DEL', Tab: 'KEYCODE_TAB', Escape: 'KEYCODE_BACK',
    ArrowUp: 'KEYCODE_DPAD_UP', ArrowDown: 'KEYCODE_DPAD_DOWN', ArrowLeft: 'KEYCODE_DPAD_LEFT', ArrowRight: 'KEYCODE_DPAD_RIGHT',
    Home: 'KEYCODE_MOVE_HOME', End: 'KEYCODE_MOVE_END', PageUp: 'KEYCODE_PAGE_UP', PageDown: 'KEYCODE_PAGE_DOWN',
    AudioVolumeUp: 'KEYCODE_VOLUME_UP', AudioVolumeDown: 'KEYCODE_VOLUME_DOWN', AudioVolumeMute: 'KEYCODE_VOLUME_MUTE',
    MediaPlayPause: 'KEYCODE_MEDIA_PLAY_PAUSE', MediaTrackNext: 'KEYCODE_MEDIA_NEXT', MediaTrackPrevious: 'KEYCODE_MEDIA_PREVIOUS',
    Shift: 'KEYCODE_SHIFT_LEFT', Control: 'KEYCODE_CTRL_LEFT', Alt: 'KEYCODE_ALT_LEFT', Meta: 'KEYCODE_META_LEFT',
  };
  const ctrlLetter = (e) => (e.ctrlKey || e.metaKey) && /^[a-z]$/i.test(e.key) ? 'KEYCODE_' + e.key.toUpperCase() : null;
  const store = {
    get(k, d) { try { return localStorage.getItem(k) || d; } catch (e) { return d; } },
    set(k, v) { try { localStorage.setItem(k, v); } catch (e) { /* */ } },
  };
  /** True inside the Windows tray app (WebView2), which can open native pop-out windows. */
  const canPopout = () => !devcon.demo && devcon.platform === 'windows';
  DC.canPopout = canPopout;
  const MAX_APP_TABS = 3; // + the main mirror = the host's limit of 4 screen sessions
  /** Windows hosts: desktop semantics (mouse + keyboard codes) instead of the phone's touch/keycode protocol. */
  const isDesk = (dev) => !!dev && dev.platform === 'windows';
  DC.isDeskScreen = isDesk;
  const clamp01 = (v) => Math.min(1, Math.max(0, v));
  // DOM KeyboardEvent.key → .code for soft keyboards that don't report codes
  const CODE_BY_KEY = {
    Enter: 'Enter', Backspace: 'Backspace', Tab: 'Tab', Escape: 'Escape', Delete: 'Delete', Insert: 'Insert',
    ArrowUp: 'ArrowUp', ArrowDown: 'ArrowDown', ArrowLeft: 'ArrowLeft', ArrowRight: 'ArrowRight',
    Home: 'Home', End: 'End', PageUp: 'PageUp', PageDown: 'PageDown', Shift: 'ShiftLeft', Control: 'ControlLeft', Alt: 'AltLeft', Meta: 'MetaLeft',
    F1: 'F1', F2: 'F2', F3: 'F3', F4: 'F4', F5: 'F5', F6: 'F6', F7: 'F7', F8: 'F8', F9: 'F9', F10: 'F10', F11: 'F11', F12: 'F12',
  };
  const seg = (attr, cur, items, label) => '<div class="seg" role="group" aria-label="' + label + '">' + items.map(([k, t, title]) => '<button data-' + attr + '="' + k + '" aria-pressed="' + (cur === k) + '"' + (title ? ' title="' + esc(title) + '"' : '') + '>' + t + '</button>').join('') + '</div>';

  /**
   * One screen stream (main mirror, or one app on a virtual display) drawn into a new stage inside `host`.
   * opts: { app, label, quality() → 'auto'|'high'|'saver', sizeMode() → 'fit'|'phone', bezel, onSize(w,h), onEnd(msg) }
   */
  function mountScreen(host, dev, opts) {
    opts = opts || {};
    const desk = isDesk(dev);
    const stage = document.createElement('div');
    stage.className = 'screen-stage' + (desk ? ' desk' : '');
    ['selectstart', 'dblclick', 'gesturestart', 'contextmenu'].forEach((t) => stage.addEventListener(t, (e) => e.preventDefault(), { passive: false }));
    stage.innerHTML = '<div class="phone-frame"><canvas tabindex="0" aria-label="' + esc(opts.app ? (opts.label || opts.app) + ' on ' + dev.name : desk ? dev.name + ' screen' : 'Phone screen') + '. Click to focus, then type."></canvas>' +
      (desk ? '<textarea class="kbd-sink" aria-label="Keyboard for ' + esc(dev.name) + '" autocomplete="off" autocorrect="off" autocapitalize="off" spellcheck="false" enterkeyhint="send"></textarea>' : '') + '</div>' +
      '<div class="screen-overlay"><span class="spinner"></span><span>' + esc(opts.app ? 'Opening ' + (opts.label || opts.app) + ' on ' + dev.name + '…' : 'Connecting to ' + dev.name + '…') + '</span></div>';
    host.appendChild(stage);
    const cv = $('canvas', stage), frame = $('.phone-frame', stage), ov = $('.screen-overlay', stage);
    const g = cv.getContext('2d', { alpha: false, desynchronized: true });
    let sock = null, decoder = null, cfgBuf = null, needKey = true, vw = 0, vh = 0, alive = true, lastErr = '', lastCfg = null;
    let hw = true, lastKeyAsk = 0, lastRecreate = 0, sim = null;
    const stats = { frames: 0, latSum: 0, latN: 0 };
    const recvAt = new Map();
    const quality = () => (opts.quality ? opts.quality() : 'auto');
    const send = (m) => { if (sock && sock.readyState === 1) sock.send(JSON.stringify(m)); else if (sim) sim.input(m); };
    const askKey = () => { const t = performance.now(); if (t - lastKeyAsk > 500) { lastKeyAsk = t; send({ t: 'keyframe' }); } };

    /* ---- layout: fit the canvas inside the stage with the video's aspect ratio (object-fit: contain) ---- */
    function layout() {
      const cs = getComputedStyle(stage);
      const fcs = getComputedStyle(frame);
      const bez = (parseFloat(fcs.paddingLeft) || 0) + (parseFloat(fcs.paddingRight) || 0);
      const bezV = (parseFloat(fcs.paddingTop) || 0) + (parseFloat(fcs.paddingBottom) || 0);
      const aw = stage.clientWidth - (parseFloat(cs.paddingLeft) || 0) - (parseFloat(cs.paddingRight) || 0) - bez;
      const ah = stage.clientHeight - (parseFloat(cs.paddingTop) || 0) - (parseFloat(cs.paddingBottom) || 0) - bezV;
      if (aw <= 0 || ah <= 0) return;
      const a = vw && vh ? vw / vh : desk ? 16 / 9 : 1080 / 2340;
      let w = Math.min(aw, ah * a), h = w / a;
      const mode = opts.sizeMode ? opts.sizeMode() : 'fit';
      if (mode === 'phone') {
        let pw, ph;
        if (a <= 1) { pw = PHONE_SHORT_CSS; ph = pw / a; } else { ph = PHONE_SHORT_CSS; pw = ph * a; }
        if (pw < w) { w = pw; h = ph; }
      }
      // desktop "Actual size": one video pixel per device pixel; the stage scrolls when it is bigger
      if (desk && mode === 'actual' && vw && vh) { const dpr = window.devicePixelRatio || 1; w = vw / dpr; h = vh / dpr; }
      if (desk) stage.classList.toggle('actual', mode === 'actual' && (w > aw + 1 || h > ah + 1));
      cv.style.width = Math.floor(w) + 'px';
      cv.style.height = Math.floor(h) + 'px';
      if (desk) applyZoom();
    }
    /* ---- client-side zoom/pan (desktop screens on touch devices): CSS transform on the canvas ---- */
    const zm = { z: 1, x: 0, y: 0 };
    function applyZoom() {
      const W = cv.offsetWidth, H = cv.offsetHeight;
      zm.z = Math.min(5, Math.max(1, zm.z || 1));
      if (zm.z < 1.03) { zm.z = 1; zm.x = 0; zm.y = 0; }
      zm.x = Math.min(0, Math.max(W - W * zm.z, zm.x));
      zm.y = Math.min(0, Math.max(H - H * zm.z, zm.y));
      cv.style.transform = zm.z === 1 ? '' : 'translate(' + zm.x.toFixed(1) + 'px,' + zm.y.toFixed(1) + 'px) scale(' + zm.z.toFixed(4) + ')';
      if (opts.onZoom) opts.onZoom(zm.z);
    }
    const ro = typeof ResizeObserver === 'function' ? new ResizeObserver(() => layout()) : null;
    if (ro) ro.observe(stage); else window.addEventListener('resize', layout);
    layout();

    function setSize(w, h) {
      const changed = w !== vw || h !== vh;
      vw = w; vh = h; cv.width = w; cv.height = h;
      layout();
      if (changed && opts.onSize) opts.onSize(w, h);
    }

    function ended(msg) {
      if (!alive) return;
      ov.hidden = false;
      ov.innerHTML = icon('cast') + '<b>' + (opts.app ? esc(opts.label || opts.app) + ' window ended' : 'Screen stream ended') + '</b><span class="muted">' + esc(msg || 'The connection closed.') + '</span><button class="btn primary" data-retry>Reconnect</button>';
      ov.querySelector('[data-retry]').onclick = () => { lastErr = ''; ov.innerHTML = '<span class="spinner"></span>'; start(); };
      if (opts.onEnd) opts.onEnd(msg);
    }

    /* ---- decoder ---- */
    function makeDecoder(c) {
      if (decoder && decoder.state !== 'closed') try { decoder.close(); } catch (e) { /* */ }
      lastCfg = c;
      decoder = new VideoDecoder({ output: onFrame, error: onDecoderError });
      const conf = { codec: c.codec || 'avc1.640028', codedWidth: c.width, codedHeight: c.height, optimizeForLatency: true };
      if (hw) conf.hardwareAcceleration = 'prefer-hardware';
      try { decoder.configure(conf); }
      catch (e) { if (!hw) throw e; hw = false; delete conf.hardwareAcceleration; decoder = new VideoDecoder({ output: onFrame, error: onDecoderError }); decoder.configure(conf); }
      needKey = true;
    }
    function onDecoderError(e) {
      console.warn('screen decoder', e);
      if (!alive || !lastCfg) return;
      // A failed decoder is closed: build a new one (software if hardware failed) and restart from a key frame.
      const t = performance.now();
      if (hw) hw = false; else if (t - lastRecreate < 1000) { setTimeout(() => onDecoderError(e), 1000); return; }
      lastRecreate = t;
      try { makeDecoder(lastCfg); askKey(); } catch (x) { lastErr = 'This device can’t decode the video (' + (x.message || x) + ').'; if (sock) try { sock.close(); } catch (y) { /* */ } }
    }
    function onFrame(f) {
      // drawn at once (no animation-frame backlog): only the newest picture is ever on screen
      if (!ov.hidden) ov.hidden = true;
      if (f.displayWidth !== vw || f.displayHeight !== vh) setSize(f.displayWidth, f.displayHeight);
      g.drawImage(f, 0, 0, vw, vh);
      const t0 = recvAt.get(f.timestamp); if (t0) { stats.latSum += performance.now() - t0; stats.latN++; recvAt.delete(f.timestamp); }
      if (recvAt.size > 120) recvAt.clear();
      stats.frames++; f.close();
    }

    /* ---- real stream ---- */
    async function start() {
      if (!('VideoDecoder' in window)) { ov.innerHTML = icon('alert') + '<b>This app version can’t show video</b><span class="muted">Screen view needs WebCodecs (WebView2, Android WebView, or iPadOS 17+).</span>'; return; }
      try { await DC.stepUp(dev, 'Screen control needs your password.'); }
      catch (e) { ov.innerHTML = icon('lock') + '<b>Screen control is locked</b><button class="btn primary" data-retry>Confirm password</button>'; ov.querySelector('[data-retry]').onclick = () => { ov.innerHTML = '<span class="spinner"></span>'; start(); }; return; }
      if (!alive) return;
      const p = paramsFor(dev, quality());
      const disp = opts.display ? opts.display() : -1;
      sock = devcon.ws(dev.id, '/v1/screen?maxSize=' + p.maxSize + '&bitrate=' + p.bitrate + '&fps=' + p.fps + (opts.app ? '&app=' + encodeURIComponent(opts.app) : '') + (desk && disp >= 0 ? '&display=' + disp : ''));
      sock.binaryType = 'arraybuffer';
      const my = sock;
      sock.onopen = () => { if (!opts.app) send({ t: 'wake' }); };
      sock.onclose = (e) => { if (my !== sock) return; ended(lastErr || e.reason); };
      sock.onmessage = (ev) => {
        if (typeof ev.data === 'string') { try { const m = JSON.parse(ev.data); if (m.error) { lastErr = m.error; toast(m.error, 'bad'); } } catch (x) { /* */ } return; }
        const buf = new Uint8Array(ev.data), type = buf[0];
        if (type === 0x01) {
          const c = JSON.parse(new TextDecoder().decode(buf.subarray(1)));
          makeDecoder(c); setSize(c.width, c.height); cfgBuf = null;
          if (opts.onConfig) opts.onConfig(c);
        } else if (type === 0x02 && decoder && decoder.state === 'configured') {
          const dv = new DataView(buf.buffer, buf.byteOffset + 1, 9);
          const pts = Number(dv.getBigUint64(0)), flags = dv.getUint8(8);
          let data = buf.subarray(10);
          if (flags & 2) { cfgBuf = data.slice(); return; }
          const key = !!(flags & 1);
          if (needKey && !key) return;
          // decoder falling behind: skip to the next key frame instead of building up delay
          if (!key && decoder.decodeQueueSize > 3) { needKey = true; askKey(); return; }
          if (key && cfgBuf) { const m = new Uint8Array(cfgBuf.length + data.length); m.set(cfgBuf); m.set(data, cfgBuf.length); data = m; }
          needKey = false;
          recvAt.set(pts, performance.now());
          try { decoder.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp: pts, data })); } catch (x) { needKey = true; askKey(); }
        } else if (type === 0x03) {
          const text = new TextDecoder().decode(buf.subarray(1));
          (navigator.clipboard ? navigator.clipboard.writeText(text) : Promise.reject()).then(() => toast('Copied from ' + dev.name)).catch(() => toast('Phone clipboard: ' + text.slice(0, 60)));
        } else if (type === 0x04 && desk) {
          // Windows host: pointer position (normalised) for trackpad mode
          try { const c = JSON.parse(new TextDecoder().decode(buf.subarray(1))); hostCursor(c); } catch (x) { /* */ }
        }
      };
    }

    /* ---- input ---- */
    const ids = new Map(); let nextId = 0;
    const norm = (e) => { const r = cv.getBoundingClientRect(); return { x: Math.min(1, Math.max(0, (e.clientX - r.left) / r.width)), y: Math.min(1, Math.max(0, (e.clientY - r.top) / r.height)) }; };
    if (!desk) {
    cv.addEventListener('pointerdown', (e) => {
      cv.focus();
      if (e.pointerType === 'mouse' && e.button === 2) { send({ t: 'back' }); return; }
      if (e.pointerType === 'mouse' && e.button === 1) { e.preventDefault(); send({ t: 'home' }); return; }
      cv.setPointerCapture(e.pointerId); ids.set(e.pointerId, nextId++ % 10);
      send(Object.assign({ t: 'touch', a: 'down', id: ids.get(e.pointerId) }, norm(e)));
    });
    cv.addEventListener('pointermove', (e) => {
      if (!ids.has(e.pointerId)) return;
      const evs = e.getCoalescedEvents ? e.getCoalescedEvents() : [e];
      const last = evs[evs.length - 1] || e;
      send(Object.assign({ t: 'touch', a: 'move', id: ids.get(e.pointerId) }, norm(last)));
    });
    const upH = (e) => { if (!ids.has(e.pointerId)) return; send(Object.assign({ t: 'touch', a: 'up', id: ids.get(e.pointerId) }, norm(e))); ids.delete(e.pointerId); };
    cv.addEventListener('pointerup', upH); cv.addEventListener('pointercancel', upH);
    }
    cv.addEventListener('contextmenu', (e) => e.preventDefault());
    let wheelAcc = { dx: 0, dy: 0 }, wheelRaf = 0, wheelPos = null;
    cv.addEventListener('wheel', (e) => {
      e.preventDefault();
      const k = e.deltaMode === 1 ? 1 / 3 : 1 / 100;
      wheelAcc.dx -= e.deltaX * k; wheelAcc.dy -= e.deltaY * k; wheelPos = norm(e);
      if (!wheelRaf) wheelRaf = requestAnimationFrame(() => { wheelRaf = 0; send({ t: 'scroll', x: wheelPos.x, y: wheelPos.y, dx: +wheelAcc.dx.toFixed(2), dy: +wheelAcc.dy.toFixed(2) }); wheelAcc = { dx: 0, dy: 0 }; });
    }, { passive: false });
    if (!desk) {
    cv.addEventListener('keydown', (e) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'v') return; // handled by paste
      if (e.key === 'F11') return;
      e.preventDefault();
      if (e.key.length === 1 && !e.ctrlKey && !e.metaKey && !e.altKey) return send({ t: 'text', s: e.key });
      const code = KEYMAP[e.key] || ctrlLetter(e); if (code) send({ t: 'key', code, a: 'down' });
    });
    cv.addEventListener('keyup', (e) => { const code = KEYMAP[e.key] || ctrlLetter(e); if (code && !(e.key.length === 1 && !e.ctrlKey && !e.metaKey)) send({ t: 'key', code, a: 'up' }); });
    }
    const onPaste = (e) => { const s = e.clipboardData && e.clipboardData.getData('text'); if (s) { e.preventDefault(); send({ t: 'clipboard', s, paste: true }); } };
    cv.addEventListener('paste', onPaste);

    /* ---- desktop input (Windows host) ---- */
    const sink = desk ? $('.kbd-sink', stage) : null;
    const pressed = new Set();
    const cursor = { x: 0.5, y: 0.5, local: 0 };
    let trackpad = !!opts.trackpad;
    let moveRaf = 0, movePos = null;
    function hostCursor(c) {
      // the host's pointer, unless the viewer just moved it here (avoids fighting with in-flight moves)
      if (c && typeof c.x === 'number' && performance.now() - cursor.local > 400) { cursor.x = clamp01(c.x); cursor.y = clamp01(c.y); }
    }
    const cancelMove = () => { if (moveRaf) { cancelAnimationFrame(moveRaf); moveRaf = 0; } movePos = null; };
    const sendMove = (p) => {
      movePos = p;
      if (!moveRaf) moveRaf = requestAnimationFrame(() => { moveRaf = 0; const q = movePos; movePos = null; if (q) send({ t: 'mouse', a: 'move', x: +q.x.toFixed(5), y: +q.y.toFixed(5) }); });
    };
    const mouse = (a, p, button) => { cancelMove(); send({ t: 'mouse', a, x: +p.x.toFixed(5), y: +p.y.toFixed(5), button: button || 'left' }); };
    const click = (p, button) => { mouse('down', p, button); mouse('up', p, button); };
    const tapKey = (code) => { send({ t: 'key', code, a: 'down' }); send({ t: 'key', code, a: 'up' }); };
    const normPt = (x, y) => { const r = cv.getBoundingClientRect(); return { x: clamp01((x - r.left) / r.width), y: clamp01((y - r.top) / r.height) }; };
    const releaseKeys = () => { pressed.forEach((code) => send({ t: 'key', code, a: 'up' })); pressed.clear(); };
    const appleCmd = devcon.platform === 'ios' || /Mac|iPad|iPhone/.test(navigator.platform || '');
    function keyCode(e) {
      let code = e.code && e.code !== 'Unidentified' ? e.code : CODE_BY_KEY[e.key] || null;
      if (code && appleCmd && (code === 'MetaLeft' || code === 'MetaRight')) code = code === 'MetaLeft' ? 'ControlLeft' : 'ControlRight';   // ⌘ shortcuts = Ctrl on Windows
      return code;
    }
    function deskKeyDown(e) {
      if (e.isComposing || e.keyCode === 229) return;                     // IME: text arrives through the input events
      if ((e.ctrlKey || e.metaKey) && !e.altKey && e.key && e.key.toLowerCase() === 'v') return;   // paste event sends this device's clipboard
      if (e.key === 'F11' && !e.ctrlKey && !e.altKey) return;
      const code = keyCode(e);
      if (!code) { if (e.key && e.key.length === 1) { e.preventDefault(); send({ t: 'text', s: e.key }); } return; }
      e.preventDefault();
      pressed.add(code);
      send({ t: 'key', code, a: 'down' });
    }
    function deskKeyUp(e) {
      const code = keyCode(e);
      if (!code || !pressed.has(code)) return;
      e.preventDefault();
      pressed.delete(code);
      send({ t: 'key', code, a: 'up' });
    }
    // touch: one finger = mouse (tap click, long-press right click, drag) or trackpad; two fingers = scroll or pinch-zoom/pan
    const tps = new Map();
    let gest = null, lastTap = 0, scrollRaf = 0;
    const mid = (a, b) => ({ x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 });
    const dist = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
    function keepCursorVisible() {
      if (zm.z <= 1) return;
      const W = cv.offsetWidth, H = cv.offsetHeight, m = 40;
      const X = cursor.x * W * zm.z + zm.x, Y = cursor.y * H * zm.z + zm.y;
      if (X < m) zm.x += m - X; else if (X > W - m) zm.x -= X - (W - m);
      if (Y < m) zm.y += m - Y; else if (Y > H - m) zm.y -= Y - (H - m);
      applyZoom();
    }
    function touchDown(e) {
      try { cv.setPointerCapture(e.pointerId); } catch (x) { /* */ }
      if (document.activeElement !== sink) cv.focus({ preventScroll: true });   // hardware keyboards (iPad) type into the canvas
      tps.set(e.pointerId, { x: e.clientX, y: e.clientY, x0: e.clientX, y0: e.clientY });
      if (tps.size === 1) {
        const now = performance.now();
        gest = { n: 1, mode: null, t0: now, start: norm(e), maxN: 1, armed: trackpad && now - lastTap < 300 };
        gest.timer = setTimeout(() => {
          if (!gest || gest.n !== 1 || gest.mode) return;
          gest.mode = 'press';
          click(trackpad ? cursor : gest.start, 'right');
          if (navigator.vibrate) try { navigator.vibrate(12); } catch (x) { /* */ }
        }, 550);
      } else if (tps.size === 2 && gest) {
        clearTimeout(gest.timer);
        if (gest.mode === 'drag' || gest.mode === 'tdrag') mouse('up', gest.mode === 'drag' ? gest.last || gest.start : cursor);
        const [a, b] = [...tps.values()];
        const r = cv.getBoundingClientRect();
        gest = { n: 2, mode: null, t0: gest.t0, maxN: 2, d0: dist(a, b), c0: mid(a, b), last: mid(a, b), z0: zm.z, x0: zm.x, y0: zm.y, bx: r.left - zm.x, by: r.top - zm.y, acc: { x: 0, y: 0 } };
      } else if (gest) { gest.maxN = Math.max(gest.maxN, tps.size); clearTimeout(gest.timer); }
    }
    function touchMove(e) {
      const t = tps.get(e.pointerId); if (!t || !gest) return;
      const px = t.x, py = t.y; t.x = e.clientX; t.y = e.clientY;
      if (gest.n === 1 && tps.size === 1) {
        if (!gest.mode && Math.hypot(t.x - t.x0, t.y - t.y0) > 10) {
          clearTimeout(gest.timer);
          gest.mode = trackpad ? (gest.armed ? 'tdrag' : 'move') : 'drag';
          if (gest.mode === 'drag') mouse('down', gest.start);
          if (gest.mode === 'tdrag') mouse('down', cursor);
        }
        if (gest.mode === 'drag') { gest.last = norm(e); sendMove(gest.last); }
        else if (gest.mode === 'move' || gest.mode === 'tdrag') {
          const r = cv.getBoundingClientRect(), k = 1.5;
          cursor.x = clamp01(cursor.x + (t.x - px) * k / r.width); cursor.y = clamp01(cursor.y + (t.y - py) * k / r.height); cursor.local = performance.now();
          sendMove({ x: cursor.x, y: cursor.y });
          keepCursorVisible();
        }
      } else if (gest.n === 2 && tps.size === 2) {
        const [a, b] = [...tps.values()]; const d = dist(a, b), c = mid(a, b);
        if (!gest.mode) { if (Math.abs(d - gest.d0) > 28) gest.mode = 'pinch'; else if (dist(c, gest.c0) > 10) gest.mode = 'scroll'; }
        if (gest.mode === 'pinch') {
          // the picture point under the fingers stays under them while zooming and panning
          const ux = (gest.c0.x - gest.bx - gest.x0) / gest.z0, uy = (gest.c0.y - gest.by - gest.y0) / gest.z0;
          zm.z = Math.min(5, Math.max(1, gest.z0 * d / gest.d0));
          zm.x = c.x - gest.bx - ux * zm.z; zm.y = c.y - gest.by - uy * zm.z;
          applyZoom();
        } else if (gest.mode === 'scroll') {
          gest.acc.x += c.x - gest.last.x; gest.acc.y += c.y - gest.last.y;
          const g = gest;
          if (!scrollRaf) scrollRaf = requestAnimationFrame(() => {
            scrollRaf = 0;
            const p = trackpad ? cursor : normPt(g.last.x, g.last.y);
            // natural scrolling: the content follows the fingers (~50 px per wheel notch)
            const dx = g.acc.x / 50, dy = g.acc.y / 50; g.acc = { x: 0, y: 0 };
            if (dx || dy) send({ t: 'scroll', x: +p.x.toFixed(5), y: +p.y.toFixed(5), dx: +dx.toFixed(3), dy: +dy.toFixed(3) });
          });
        }
        gest.last = c;
      }
    }
    function touchUp(e) {
      if (!tps.has(e.pointerId)) return;
      tps.delete(e.pointerId);
      if (!gest) return;
      if (gest.n === 1 && tps.size === 0) {
        clearTimeout(gest.timer);
        if (!gest.mode && e.type !== 'pointercancel') { click(trackpad ? cursor : norm(e)); lastTap = performance.now(); }
        else if (gest.mode === 'drag') mouse('up', norm(e));
        else if (gest.mode === 'tdrag') mouse('up', cursor);
        gest = null;
      } else if (gest.n === 2 && tps.size === 0) {
        if (!gest.mode && gest.maxN === 2 && e.type !== 'pointercancel' && performance.now() - gest.t0 < 400) click(trackpad ? cursor : normPt(gest.c0.x, gest.c0.y), 'right');
        gest = null;
      }
    }
    if (desk) {
      cv.addEventListener('pointerdown', (e) => {
        if (e.pointerType === 'mouse') {
          e.preventDefault(); cv.focus({ preventScroll: true });
          try { cv.setPointerCapture(e.pointerId); } catch (x) { /* */ }
          mouse('down', norm(e), ['left', 'middle', 'right'][e.button] || 'left');
          return;
        }
        touchDown(e);
      });
      cv.addEventListener('pointermove', (e) => {
        if (e.pointerType !== 'mouse') { touchMove(e); return; }
        const evs = e.getCoalescedEvents ? e.getCoalescedEvents() : [e];
        sendMove(norm(evs[evs.length - 1] || e));
      });
      const mouseUp = (e) => {
        if (e.pointerType !== 'mouse') { touchUp(e); return; }
        mouse('up', norm(e), ['left', 'middle', 'right'][e.button] || 'left');
      };
      cv.addEventListener('pointerup', mouseUp); cv.addEventListener('pointercancel', mouseUp);
      cv.addEventListener('auxclick', (e) => e.preventDefault());
      cv.addEventListener('keydown', deskKeyDown);
      cv.addEventListener('keyup', deskKeyUp);
      cv.addEventListener('blur', releaseKeys);
      // phone/iPad on-screen keyboard: a hidden text field; typed text is sent as text, deletes/enter as keys
      const SENTINEL = '  ';
      const resetSink = () => { sink.value = SENTINEL; try { sink.setSelectionRange(SENTINEL.length, SENTINEL.length); } catch (x) { /* */ } };
      resetSink();
      sink.addEventListener('keydown', deskKeyDown);
      sink.addEventListener('keyup', deskKeyUp);
      sink.addEventListener('blur', releaseKeys);
      sink.addEventListener('paste', onPaste);
      sink.addEventListener('compositionend', (e) => { if (e.data) send({ t: 'text', s: e.data }); resetSink(); });
      sink.addEventListener('input', (e) => {
        if (e.isComposing || e.inputType === 'insertCompositionText') return;
        const it = e.inputType || '';
        if (it === 'deleteContentBackward') tapKey('Backspace');
        else if (it === 'deleteContentForward') tapKey('Delete');
        else if (it === 'insertLineBreak' || it === 'insertParagraph') tapKey('Enter');
        else if (it.indexOf('insert') === 0 && e.data) send({ t: 'text', s: e.data });
        else if (!it) { const v = sink.value; if (v.length > SENTINEL.length) send({ t: 'text', s: v.slice(SENTINEL.length) }); else if (v.length < SENTINEL.length) tapKey('Backspace'); }
        resetSink();
      });
    }

    const api = {
      stage, canvas: cv, stats, send, layout, desk,
      get width() { return vw; }, get height() { return vh; },
      focus() { cv.focus({ preventScroll: true }); },
      applyQuality() { const p = paramsFor(dev, quality()); send({ t: 'config', maxSize: p.maxSize, bitrate: p.bitrate, fps: p.fps }); },
      /** Desktop: open the on-screen keyboard (touch devices) or focus the canvas for a hardware keyboard. */
      showKeyboard(soft) { if (sink && soft) { sink.focus({ preventScroll: true }); } else cv.focus({ preventScroll: true }); },
      /** Desktop: a key press by DOM code, or a chord (codes pressed in order, released in reverse). */
      keys(codes) { codes.forEach((c) => send({ t: 'key', code: c, a: 'down' })); codes.slice().reverse().forEach((c) => send({ t: 'key', code: c, a: 'up' })); },
      setTrackpad(on) { trackpad = !!on; },
      resetZoom() { zm.z = 1; zm.x = 0; zm.y = 0; applyZoom(); },
      /** Stops the stream; with `msg` the stage stays and shows it (with "Show here"), otherwise the stage is removed. */
      close(msg) {
        if (desk) releaseKeys();      // (the host also lets go of everything when the viewer leaves)
        const s = sock; sock = null;
        if (s) try { s.close(); } catch (e) { /* */ }
        if (decoder && decoder.state !== 'closed') try { decoder.close(); } catch (e) { /* */ }
        decoder = null;
        if (sim) { sim.stop(); sim = null; }
        if (msg) {
          ov.hidden = false;
          ov.innerHTML = icon('external') + '<b>' + esc(msg) + '</b><button class="btn" data-here>Show here</button>';
          ov.querySelector('[data-here]').onclick = () => { ov.innerHTML = '<span class="spinner"></span>'; api.restart(); };
          return;
        }
        alive = false;
        if (ro) ro.disconnect(); else window.removeEventListener('resize', layout);
        stage.remove();
      },
      restart() { if (!alive) return; if (devcon.demo) { startSim(); ov.hidden = true; } else start(); },
    };

    /* ---- demo simulator ---- */
    function startSim() {
      if (sim) sim.stop();
      sim = desk ? deskSimulator(cv, g, setSize, () => { stats.frames++; }, (ms) => { stats.latSum += ms; stats.latN++; }, hostCursor, opts.onConfig)
        : simulator(cv, g, setSize, () => { stats.frames++; }, (ms) => { stats.latSum += ms; stats.latN++; }, opts.app ? (opts.label || opts.app) : null);
    }
    if (devcon.demo) { startSim(); ov.hidden = true; } else start();
    return api;
  }
  DC.mountScreen = mountScreen;

  /** Apps picker: resolves {id, name} or null. */
  async function pickApp(dev, api) {
    return new Promise((resolve) => {
      let done = false;
      const s = DC.sheet('<h2>Open an app in its own window</h2><p class="lead">It runs on a separate virtual display of ' + esc(dev.name) + ', next to the normal screen.</p>' +
        '<div class="search" style="margin:8px 0 10px"><input class="input" id="pk-q" placeholder="Search apps" aria-label="Search apps" autofocus>' + icon('search', 'sm') + '</div>' +
        '<div class="nav" id="pk-l" style="max-height:50vh;overflow:auto"><div class="empty"><span class="spinner"></span></div></div>', { onClose: () => { if (!done) resolve(null); } });
      let all = [];
      const list = $('#pk-l', s.el);
      const draw = (f) => {
        const l = all.filter((a) => !a.system && (!f || a.name.toLowerCase().includes(f.toLowerCase()))).slice(0, 200);
        list.innerHTML = l.length ? l.map((a) => '<button class="nav-item" data-pk="' + esc(a.id) + '"><img alt="" loading="lazy" style="width:24px;height:24px;border-radius:7px" src="' + esc(devcon.url(dev.id, '/v1/apps/' + encodeURIComponent(a.id) + '/icon')) + '"><span class="grow">' + esc(a.name) + '</span></button>').join('') : '<div class="empty">' + icon('grid') + '<b>No apps match</b></div>';
      };
      $('#pk-q', s.el).oninput = (e) => draw(e.target.value);
      list.onclick = (e) => { const b = e.target.closest('[data-pk]'); if (!b) return; const a = all.find((x) => x.id === b.dataset.pk); done = true; s.close(); resolve(a ? { id: a.id, name: a.name } : null); };
      api('GET', '/v1/apps').then((r) => { all = (r || []).sort((a, b) => a.name.localeCompare(b.name)); draw(''); }).catch((e) => { list.innerHTML = '<div class="empty">' + icon('alert') + '<b>' + esc(e.message || 'Couldn’t load apps') + '</b></div>'; });
    });
  }

  /** Opens `app` ({id, name}) of `dev` in its own window: native pop-out on Windows, else a tab in the screen view. */
  DC.openAppWindow = async function (dev, app) {
    if (canPopout()) {
      try { await devcon.call('screen.popout', { id: dev.id, app: app.id, label: app.name }); } catch (e) { toast(e.message || 'Couldn’t open a window', 'bad'); }
      return;
    }
    DC.pendingScreenApp = { dev: dev.id, app };
    if (DC.state && DC.state.view === 'device' && DC.state.dev === dev.id && DC.state.section === 'screen' && DC.screenAddTab) DC.screenAddTab();
    else DC.go({ view: 'device', dev: dev.id, section: 'screen' });
  };

  const btn = (a, ic, label, extra) => '<button class="icon-btn" data-a="' + a + '" aria-label="' + label + '" title="' + label + '"' + (extra || '') + '>' + icon(ic) + '</button>';
  const navBtns = () => btn('back', 'back', 'Back') + btn('home', 'home', 'Home') + btn('recents', 'recents', 'Recent apps');

  /** Toolbar actions shared by the screen view and the pop-out. */
  async function act(a, v, dev) {
    if (!v) return;
    if (a === 'back' || a === 'home' || a === 'recents' || a === 'power' || a === 'rotate') { v.send({ t: a }); if (a !== 'rotate') v.focus(); }
    if (a === 'kbd') { v.focus(); toast('Type now. Keys go to ' + dev.name); }
    if (a === 'clip') {
      let s = null;
      try { s = await navigator.clipboard.readText(); } catch (x) { try { s = (await devcon.call('clipboard.read')).text; } catch (y) { /* */ } }
      if (s) { v.send({ t: 'clipboard', s, paste: false }); toast('Clipboard sent to ' + dev.name); } else toast('Couldn’t read this device’s clipboard. Press Ctrl+V on the screen instead.', 'bad');
    }
  }

  /* ---- Windows host: desktop toolbar actions (screen view and pop-out) ---- */
  const txtBtn = (a, label, title) => '<button class="btn sm key-btn" data-a="' + a + '" title="' + esc(title) + '" aria-label="' + esc(title) + '">' + label + '</button>';
  const deskKeys = () => txtBtn('cad', 'Ctrl+Alt+Del', 'Send Ctrl+Alt+Del (sign-in screen, lock options, Task Manager)') + txtBtn('win', 'Win', 'Windows key (Start)') +
    txtBtn('alttab', 'Alt+Tab', 'Switch to the previous window') + txtBtn('esc', 'Esc', 'Escape');
  function typeText(v, dev) {
    const s = DC.sheet('<h2>Type on ' + esc(dev.name) + '</h2><p class="lead">Typed as keystrokes into whatever has focus there, the Windows sign-in (PIN or password) included.</p>' +
      '<form class="stack"><div class="field"><label for="tt-s">Text</label><textarea id="tt-s" class="input" rows="3" style="resize:vertical;min-height:84px" autocomplete="off" autocorrect="off" autocapitalize="off" spellcheck="false"></textarea></div>' +
      '<label style="display:flex;gap:8px;align-items:center;font-size:var(--fs-sm)"><input type="checkbox" id="tt-enter"> Press Enter afterwards</label>' +
      '<div class="actions"><button type="button" class="btn" data-close>Cancel</button><button class="btn primary">Type it</button></div></form>');
    const ta = $('#tt-s', s.el);
    s.el.querySelector('form').onsubmit = (e) => {
      e.preventDefault();
      const t = ta.value;
      if (t) v.send({ t: 'text', s: t });
      if ($('#tt-enter', s.el).checked) v.keys(['Enter']);
      ta.value = '';
      s.close(); v.focus();
    };
  }
  async function deskAct(a, v, dev) {
    if (!v) return;
    if (a === 'cad') { v.send({ t: 'cad' }); toast('Ctrl+Alt+Del sent to ' + dev.name); v.focus(); }
    if (a === 'win') { v.send({ t: 'win' }); v.focus(); }
    if (a === 'alttab') { v.keys(['AltLeft', 'Tab']); v.focus(); }
    if (a === 'esc') { v.keys(['Escape']); v.focus(); }
    if (a === 'typetext') typeText(v, dev);
    if (a === 'kbd') { const soft = matchMedia('(pointer: coarse)').matches; v.showKeyboard(soft); if (!soft) toast('Type now. Keys go to ' + dev.name); }
    if (a === 'lockpc') { v.send({ t: 'lock' }); toast('Locking ' + dev.name); }
    if (a === 'clip') {
      let s = null;
      try { s = await navigator.clipboard.readText(); } catch (x) { try { s = (await devcon.call('clipboard.read')).text; } catch (y) { /* */ } }
      if (s) { v.send({ t: 'clipboard', s, paste: false }); toast('Clipboard sent to ' + dev.name + '. Press Ctrl+V there to paste.'); } else toast('Couldn’t read this device’s clipboard. Press Ctrl+V on the screen instead.', 'bad');
    }
  }
  const dispKey = (dev) => 'devcon.display.' + dev.id;
  function displaySeg(c) {
    const list = (c && c.displays) || [];
    if (list.length < 2) return '';
    return seg('disp', String(c.display), list.map((d) => [String(d.index), String(d.index + 1) + (d.primary ? ' ★' : ''), (d.name || 'Display ' + (d.index + 1)) + ' · ' + d.width + '×' + d.height]), 'Display');
  }

  async function deskSection(ctx) {
    const { el, dev } = ctx;
    el.className = 'page flush view-in';
    let quality = store.get('devcon.quality', 'auto');
    let sizeMode = store.get('devcon.deskSize', 'fit');
    let trackpad = store.get('devcon.trackpad', '0') === '1';
    let display = parseInt(store.get(dispKey(dev), '-1'), 10); if (!(display >= 0)) display = -1;
    const touchy = matchMedia('(pointer: coarse)').matches || (navigator.maxTouchPoints || 0) > 1;
    el.innerHTML = '<div class="screen-wrap"><div class="screen-bar">' + deskKeys() +
      btn('typetext', 'edit', 'Type text (PIN, password, anything)') + btn('kbd', 'keyboard', 'Keyboard') + btn('clip', 'clipboard', 'Send this device’s clipboard') + btn('lockpc', 'lock', 'Lock ' + dev.name) +
      '<span class="sep"></span>' +
      seg('q', quality, [['auto', 'Auto'], ['high', 'High'], ['saver', 'Data saver']], 'Quality') +
      seg('sz', sizeMode, [['fit', 'Fit', 'Fit the window'], ['actual', 'Actual size', 'One screen pixel per pixel (scroll to move around)']], 'Size') +
      '<span data-disp></span>' +
      (touchy ? btn('trackpad', 'drag', 'Trackpad mode: move the pointer like on a laptop touchpad', ' aria-pressed="' + trackpad + '"') : '') +
      btn('zoomreset', 'zoomOut', 'Reset zoom', ' hidden') +
      (canPopout() ? btn('popout', 'external', 'Pop out into its own window') : '') +
      btn('fs', 'expand', 'Full screen') + '<div class="stats" aria-live="off"><span><b data-st="fps">–</b> fps</span><span><b data-st="lat">–</b> ms</span><span data-st="res" class="col-hide-sm"></span></div></div>' +
      '<div class="screen-stages"></div></div>';
    const stages = $('.screen-stages', el);
    const st = (k) => $('[data-st="' + k + '"]', el);
    const zoomBtn = $('[data-a="zoomreset"]', el), dispEl = $('[data-disp]', el);
    let lastCfg = null, v = null;
    const showRes = () => { st('res').textContent = v && v.width ? v.width + '×' + v.height : ''; };
    v = mountScreen(stages, dev, {
      quality: () => quality, sizeMode: () => (document.body.classList.contains('immersive') ? 'fit' : sizeMode), display: () => display, trackpad,
      onSize: () => showRes(),
      onZoom: (z) => { zoomBtn.hidden = z <= 1; },
      onConfig: (c) => { lastCfg = c; dispEl.innerHTML = displaySeg(c); },
    });
    const statT = setInterval(() => {
      const s = v.stats;
      st('fps').textContent = s.frames; st('lat').textContent = s.latN ? Math.round(s.latSum / s.latN) : '–';
      s.frames = 0; s.latSum = 0; s.latN = 0;
    }, 1000);
    ctx.onCleanup(() => { if (document.body.classList.contains('immersive')) { document.body.classList.remove('immersive', 'imm-bar', 'imm-bar-low'); devcon.call('app.immersive', { on: false }).catch(() => {}); } clearInterval(statT); v.close(); });
    el.addEventListener('click', async (e) => {
      const b = e.target.closest('.screen-bar button'); if (!b) return;
      const a = b.dataset.a;
      if (a) await deskAct(a, v, dev);
      if (a === 'fs') { await toggleFull(el); }
      if (a === 'zoomreset') v.resetZoom();
      if (a === 'trackpad') {
        trackpad = !trackpad; store.set('devcon.trackpad', trackpad ? '1' : '0');
        b.setAttribute('aria-pressed', trackpad); v.setTrackpad(trackpad);
        toast(trackpad ? 'Trackpad mode: drag to move the pointer, tap to click, tap then drag to drag' : 'Touch mode: tap where you want to click');
      }
      if (a === 'popout') {
        // one viewer per screen: hand the stream over to the pop-out (closing here first avoids a "replaced" message)
        const w = v.width || undefined, h = v.height || undefined;
        v.close('Showing in a separate window');
        try { await devcon.call('screen.popout', { id: dev.id, label: 'Screen', w, h }); }
        catch (x) { toast(x.message || 'Couldn’t open a window', 'bad'); v.restart(); }
      }
      if (b.dataset.q) {
        quality = b.dataset.q; store.set('devcon.quality', quality);
        el.querySelectorAll('[data-q]').forEach((x) => x.setAttribute('aria-pressed', x === b));
        v.applyQuality();
        toast(({ auto: autoLabel(dev), high: 'High quality · up to 60 fps', saver: 'Data saver · lower resolution' })[quality]);
      }
      if (b.dataset.sz) {
        sizeMode = b.dataset.sz; store.set('devcon.deskSize', sizeMode);
        el.querySelectorAll('[data-sz]').forEach((x) => x.setAttribute('aria-pressed', x === b));
        v.layout();
      }
      if (b.dataset.disp) {
        display = parseInt(b.dataset.disp, 10); store.set(dispKey(dev), String(display));
        v.send({ t: 'display', index: display });
        if (lastCfg) { lastCfg.display = display; dispEl.innerHTML = displaySeg(lastCfg); }
      }
    });
    setTimeout(() => v.focus(), 300);
  }

  DC.sections.screen = async function (ctx) {
    if (isDesk(ctx.dev)) return deskSection(ctx);
    const { el, dev } = ctx;
    el.className = 'page flush view-in';
    let quality = store.get('devcon.quality', 'auto');
    let sizeMode = store.get('devcon.screenSize', 'fit');
    const seg = (attr, cur, items, label) => '<div class="seg" role="group" aria-label="' + label + '">' + items.map(([k, t, title]) => '<button data-' + attr + '="' + k + '" aria-pressed="' + (cur === k) + '"' + (title ? ' title="' + title + '"' : '') + '>' + t + '</button>').join('') + '</div>';
    el.innerHTML = '<div class="screen-wrap"><div class="screen-bar">' + navBtns() + '<span class="sep"></span>' +
      btn('power', 'power', 'Power button') + btn('rotate', 'rotate', 'Rotate') + btn('clip', 'clipboard', 'Send this device’s clipboard') + btn('kbd', 'keyboard', 'Type on the phone') + '<span class="sep"></span>' +
      seg('q', quality, [['auto', 'Auto'], ['high', 'High'], ['saver', 'Data saver']], 'Quality') +
      seg('sz', sizeMode, [['fit', 'Fit', 'Fit the window'], ['phone', 'Phone size', 'About the real size of the phone']], 'Size') +
      btn('apps', 'grid', 'Open an app in its own window') +
      (canPopout() ? btn('popout', 'external', 'Pop out into its own window') : '') +
      btn('fs', 'expand', 'Full screen') + '<div class="stats" aria-live="off"><span><b data-st="fps">–</b> fps</span><span><b data-st="lat">–</b> ms</span><span data-st="res" class="col-hide-sm"></span></div></div>' +
      '<div class="screen-tabs" hidden role="tablist" aria-label="Open screens"></div><div class="screen-stages"></div></div>';
    const stages = $('.screen-stages', el), tabsEl = $('.screen-tabs', el);
    const st = (k) => $('[data-st="' + k + '"]', el);
    const tabs = []; // {key, label, app, v}
    let active = null;
    const common = { quality: () => quality, sizeMode: () => sizeMode };

    function addTab(app) {
      const key = app ? app.id : '';
      const have = tabs.find((t) => t.key === key);
      if (have) return select(have);
      if (app && tabs.filter((t) => t.app).length >= MAX_APP_TABS) { toast('At most ' + MAX_APP_TABS + ' app windows at a time. Close one first.', 'bad'); return; }
      const t = { key, label: app ? app.name : 'Phone', app: app ? app.id : null };
      t.v = mountScreen(stages, dev, Object.assign({ app: t.app, label: t.label, onSize: () => { if (active === t) showRes(); } }, common));
      tabs.push(t);
      select(t);
    }
    function closeTab(t) {
      const i = tabs.indexOf(t); if (i < 0 || !t.app) return;
      tabs.splice(i, 1); t.v.close();
      if (active === t) select(tabs[Math.max(0, i - 1)]); else drawTabs();
    }
    function select(t) {
      active = t;
      tabs.forEach((x) => { x.v.stage.hidden = x !== t; });
      t.v.layout(); drawTabs(); showRes();
    }
    function drawTabs() {
      tabsEl.hidden = tabs.length < 2;
      tabsEl.innerHTML = tabs.map((t, i) => '<span class="tab" role="tab" data-tab="' + i + '" aria-pressed="' + (t === active) + '" tabindex="0">' + icon(t.app ? 'grid' : 'mobile', 'sm') + esc(t.label) +
        (t.app ? '<span class="x" data-tabx="' + i + '" role="button" aria-label="Close ' + esc(t.label) + '" title="Close">' + icon('x') + '</span>' : '<span style="width:6px"></span>') + '</span>').join('');
    }
    function showRes() { const v = active && active.v; st('res').textContent = v && v.width ? v.width + '×' + v.height : ''; }
    tabsEl.addEventListener('click', (e) => {
      const x = e.target.closest('[data-tabx]'); if (x) { closeTab(tabs[+x.dataset.tabx]); return; }
      const b = e.target.closest('[data-tab]'); if (b && tabs[+b.dataset.tab]) select(tabs[+b.dataset.tab]);
    });
    DC.screenAddTab = () => { const p = DC.pendingScreenApp; DC.pendingScreenApp = null; if (p && p.dev === dev.id) addTab(p.app); };

    const statT = setInterval(() => {
      const s = active && active.v.stats; if (!s) return;
      st('fps').textContent = s.frames; st('lat').textContent = s.latN ? Math.round(s.latSum / s.latN) : '–';
      tabs.forEach((t) => { t.v.stats.frames = 0; t.v.stats.latSum = 0; t.v.stats.latN = 0; });
    }, 1000);
    ctx.onCleanup(() => { if (document.body.classList.contains('immersive')) { document.body.classList.remove('immersive', 'imm-bar', 'imm-bar-low'); devcon.call('app.immersive', { on: false }).catch(() => {}); } clearInterval(statT); tabs.forEach((t) => t.v.close()); tabs.length = 0; if (DC.screenAddTab) DC.screenAddTab = null; });

    el.addEventListener('click', async (e) => {
      const b = e.target.closest('.screen-bar button'); if (!b) return;
      const a = b.dataset.a, v = active && active.v;
      if (a) await act(a, v, dev);
      if (a === 'fs') { await toggleFull(el); }
      if (a === 'apps') { const app = await pickApp(dev, ctx.api); if (app) DC.openAppWindow(dev, app); }
      if (a === 'popout' && active) {
        const t = active;
        try {
          await devcon.call('screen.popout', { id: dev.id, app: t.app || undefined, label: t.label === 'Phone' ? 'Screen' : t.label, w: t.v.width || undefined, h: t.v.height || undefined });
          // the pop-out takes over the stream (one viewer per display)
          if (t.app) closeTab(t); else t.v.close('Showing in a separate window');
        } catch (x) { toast(x.message || 'Couldn’t open a window', 'bad'); }
      }
      if (b.dataset.q) {
        quality = b.dataset.q; store.set('devcon.quality', quality);
        el.querySelectorAll('[data-q]').forEach((x) => x.setAttribute('aria-pressed', x === b));
        tabs.forEach((t) => t.v.applyQuality());
        toast(({ auto: autoLabel(dev), high: 'High quality · up to 60 fps', saver: 'Data saver · lower resolution' })[quality]);
      }
      if (b.dataset.sz) {
        sizeMode = b.dataset.sz; store.set('devcon.screenSize', sizeMode);
        el.querySelectorAll('[data-sz]').forEach((x) => x.setAttribute('aria-pressed', x === b));
        tabs.forEach((t) => t.v.layout());
      }
    });

    addTab(null);
    const p = DC.pendingScreenApp;
    if (p && p.dev === dev.id) DC.screenAddTab();
  };

  /** Pop-out page (#popout=screen&dev=…&app=…): only the phone screen; controls float at the bottom on hover. */
  DC.screenPopout = function (root, dev, o) {
    o = o || {};
    if (isDesk(dev)) return deskPopout(root, dev);
    let quality = store.get('devcon.quality', 'auto');
    let top = false;
    root.innerHTML = '<div class="po-bar" role="toolbar" aria-label="Phone controls">' + navBtns() + btn('rotate', 'rotate', 'Rotate') + btn('clip', 'clipboard', 'Send this device’s clipboard') +
      btn('kbd', 'keyboard', 'Type on the phone') + btn('top', 'pin', 'Keep on top', ' aria-pressed="false"') + '<span class="stats"><b data-st="fps">–</b> fps · <b data-st="lat">–</b> ms</span></div>';
    const v = mountScreen(root, dev, {
      app: o.app || null, label: o.label, quality: () => quality, sizeMode: () => 'fit',
      onSize: (w, h) => { devcon.call('screen.aspect', { w, h }).catch(() => {}); },
    });
    root.insertBefore(v.stage, root.firstChild);
    setInterval(() => {
      const s = v.stats; $('[data-st="fps"]', root).textContent = s.frames; $('[data-st="lat"]', root).textContent = s.latN ? Math.round(s.latSum / s.latN) : '–';
      s.frames = 0; s.latSum = 0; s.latN = 0;
    }, 1000);
    $('.po-bar', root).addEventListener('click', async (e) => {
      const b = e.target.closest('button'); if (!b) return;
      const a = b.dataset.a;
      if (a === 'top') {
        top = !top;
        try { const r = await devcon.call('window.topmost', { on: top }); top = !!(r && r.on); } catch (x) { top = false; }
        b.setAttribute('aria-pressed', top);
        return;
      }
      await act(a, v, dev);
    });
    setTimeout(() => v.focus(), 300);
    return v;
  };

  /** Pop-out window for a Windows host's screen: only the picture; desktop controls float at the bottom on hover. */
  function deskPopout(root, dev) {
    const quality = store.get('devcon.quality', 'auto');
    let display = parseInt(store.get(dispKey(dev), '-1'), 10); if (!(display >= 0)) display = -1;
    let top = false;
    root.innerHTML = '<div class="po-bar" role="toolbar" aria-label="Screen controls">' + deskKeys() + btn('typetext', 'edit', 'Type text') + btn('clip', 'clipboard', 'Send this device’s clipboard') +
      btn('top', 'pin', 'Keep on top', ' aria-pressed="false"') + '<span class="stats"><b data-st="fps">–</b> fps · <b data-st="lat">–</b> ms</span></div>';
    const v = mountScreen(root, dev, {
      quality: () => quality, sizeMode: () => 'fit', display: () => display,
      onSize: (w, h) => { devcon.call('screen.aspect', { w, h }).catch(() => {}); },
    });
    root.insertBefore(v.stage, root.firstChild);
    setInterval(() => {
      const s = v.stats; $('[data-st="fps"]', root).textContent = s.frames; $('[data-st="lat"]', root).textContent = s.latN ? Math.round(s.latSum / s.latN) : '–';
      s.frames = 0; s.latSum = 0; s.latN = 0;
    }, 1000);
    $('.po-bar', root).addEventListener('click', async (e) => {
      const b = e.target.closest('button'); if (!b) return;
      const a = b.dataset.a;
      if (a === 'top') {
        top = !top;
        try { const r = await devcon.call('window.topmost', { on: top }); top = !!(r && r.on); } catch (x) { top = false; }
        b.setAttribute('aria-pressed', top);
        return;
      }
      await deskAct(a, v, dev);
    });
    setTimeout(() => v.focus(), 300);
    return v;
  }

  /** Demo stand-in for a Windows desktop: wallpaper, taskbar, a Notepad window, lock screen; follows the mouse messages. */
  function deskSimulator(cv, g, setSize, onFrame, onLat, onCursor, onConfig) {
    const W = 1600, H = 900;
    let raf = 0, typed = '', locked = false, pin = '', mx = 0.5, my = 0.5, banner = null, start = false;
    const ripples = [];
    setSize(W, H);
    if (onConfig) setTimeout(() => onConfig({ codec: 'demo', width: W, height: H, display: 0, displays: [{ index: 0, name: 'Display 1 (main)', width: 2560, height: 1440, primary: true }, { index: 1, name: 'Display 2', width: 1920, height: 1080, primary: false }] }), 0);
    function rr(x, y, w, h, r) { g.beginPath(); g.moveTo(x + r, y); g.arcTo(x + w, y, x + w, y + h, r); g.arcTo(x + w, y + h, x, y + h, r); g.arcTo(x, y + h, x, y, r); g.arcTo(x, y, x + w, y, r); g.closePath(); }
    function draw(t) {
      const now = new Date();
      const gr = g.createLinearGradient(0, 0, W, H);
      gr.addColorStop(0, '#0b3d91'); gr.addColorStop(0.6, '#1f6fd1'); gr.addColorStop(1, '#7cc4ff');
      g.fillStyle = gr; g.fillRect(0, 0, W, H);
      g.textBaseline = 'middle';
      if (locked) {
        g.fillStyle = 'rgba(0,0,0,.25)'; g.fillRect(0, 0, W, H);
        g.fillStyle = '#fff'; g.textAlign = 'center'; g.font = '300 120px system-ui, sans-serif'; g.fillText(now.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }), W / 2, H * 0.3);
        g.font = '500 26px system-ui, sans-serif'; g.fillText('Demo', W / 2, H * 0.52);
        g.fillStyle = 'rgba(255,255,255,.9)'; rr(W / 2 - 160, H * 0.58, 320, 50, 6); g.fill();
        g.fillStyle = '#222'; g.font = '400 24px system-ui, sans-serif'; g.fillText(pin ? '•'.repeat(pin.length) : 'PIN', W / 2, H * 0.58 + 25);
        g.fillStyle = '#fff'; g.font = '400 18px system-ui, sans-serif'; g.fillText('Type any PIN and press Enter', W / 2, H * 0.58 + 85);
      } else {
        // Notepad window
        g.fillStyle = '#fff'; rr(220, 120, 760, 480, 8); g.fill();
        g.fillStyle = '#f3f3f3'; g.fillRect(220, 120, 760, 40);
        g.fillStyle = '#222'; g.textAlign = 'left'; g.font = '400 16px system-ui, sans-serif'; g.fillText('notes.txt - Notepad', 236, 140);
        g.font = '400 20px Consolas, monospace';
        (typed + ((t / 500) % 2 < 1 ? '|' : '')).split('\n').slice(-14).forEach((line, i) => g.fillText(line.slice(-60), 240, 186 + i * 28));
        // taskbar
        g.fillStyle = 'rgba(32,32,32,.86)'; g.fillRect(0, H - 52, W, 52);
        g.fillStyle = start ? '#4cc2ff' : '#fff'; for (let i = 0; i < 4; i++) g.fillRect(W / 2 - 150 + (i % 2) * 11, H - 36 + Math.floor(i / 2) * 11, 9, 9);
        g.fillStyle = '#fff'; g.font = '400 15px system-ui, sans-serif'; g.textAlign = 'right';
        g.fillText(now.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }), W - 18, H - 34); g.fillText(now.toLocaleDateString(), W - 18, H - 16);
        if (start) { g.fillStyle = 'rgba(40,40,40,.95)'; rr(W / 2 - 300, H - 52 - 520, 600, 500, 10); g.fill(); g.fillStyle = '#fff'; g.textAlign = 'left'; g.font = '600 20px system-ui, sans-serif'; g.fillText('Start', W / 2 - 270, H - 52 - 480); }
      }
      for (let i = ripples.length - 1; i >= 0; i--) {
        const r = ripples[i], age = (t - r.t) / 400; if (age > 1) { ripples.splice(i, 1); continue; }
        g.strokeStyle = r.c + (1 - age) + ')'; g.lineWidth = 3; g.beginPath(); g.arc(r.x * W, r.y * H, 10 + age * 26, 0, 7); g.stroke();
      }
      if (banner && t - banner.t < 1400) {
        g.globalAlpha = Math.min(1, (1400 - (t - banner.t)) / 300); g.fillStyle = 'rgba(20,20,20,.85)'; rr(W / 2 - 170, 40, 340, 56, 12); g.fill();
        g.fillStyle = '#fff'; g.textAlign = 'center'; g.font = '600 22px system-ui, sans-serif'; g.fillText(banner.s, W / 2, 68); g.globalAlpha = 1;
      }
      // pointer
      const px = mx * W, py = my * H;
      g.fillStyle = '#fff'; g.strokeStyle = '#000'; g.lineWidth = 1.5; g.beginPath(); g.moveTo(px, py); g.lineTo(px, py + 26); g.lineTo(px + 7, py + 20); g.lineTo(px + 18, py + 19); g.closePath(); g.fill(); g.stroke();
      g.textAlign = 'left';
      onFrame();
      if (Math.random() < 0.25) onLat(18 + Math.random() * 14);
      raf = requestAnimationFrame(draw);
    }
    raf = requestAnimationFrame(draw);
    const key = (code) => {
      if (locked) { if (code === 'Enter') { locked = false; pin = ''; banner = { s: 'Welcome back', t: performance.now() }; } else if (code === 'Backspace') pin = pin.slice(0, -1); return; }
      if (code === 'Enter') typed += '\n'; else if (code === 'Backspace') typed = typed.slice(0, -1);
      else if (/^Key[A-Z]$/.test(code)) typed += code.slice(3).toLowerCase(); else if (/^Digit\d$/.test(code)) typed += code.slice(5); else if (code === 'Space') typed += ' ';
    };
    return {
      stop() { cancelAnimationFrame(raf); },
      input(m) {
        const t = performance.now();
        if ((m.t === 'mouse' || m.t === 'scroll') && typeof m.x === 'number') { mx = m.x; my = m.y; onCursor({ x: mx, y: my }); }
        if (m.t === 'mouse' && m.a === 'down') { ripples.push({ x: mx, y: my, t, c: m.button === 'right' ? 'rgba(255,170,60,' : 'rgba(255,255,255,' }); if (my > 0.94 && Math.abs(mx - 0.41) < 0.03) start = !start; else start = false; }
        if (m.t === 'key' && m.a === 'down') key(m.code);
        if (m.t === 'text') { if (locked) pin += m.s; else typed += m.s; }
        if (m.t === 'clipboard' && m.paste) typed += m.s;
        if (m.t === 'cad') banner = { s: 'Ctrl+Alt+Del', t };
        if (m.t === 'win') start = !start;
        if (m.t === 'lock') { locked = true; pin = ''; }
        if (m.t === 'display') banner = { s: 'Display ' + (m.index + 1), t };
        if (m.t === 'config') banner = { s: (m.maxSize >= 1920 ? 'High' : m.maxSize >= 1280 ? 'Balanced' : 'Data saver') + ' · ' + m.fps + ' fps', t };
      },
    };
  }

  function simulator(cv, g, setSize, onFrame, onLat, label) {
    let land = false, W = 540, H = 1170, raf = 0, typed = '', page = 0, scrollX = 0, banner = label ? { s: label, t: performance.now() + 1500 } : null;
    const ripples = [];
    const apps = ['Signal', 'Gmail', 'Chrome', 'Maps', 'Spotify', 'Camera', 'Gallery', 'Calendar', 'Tailscale', 'DevCon', 'Clipvault', 'Notes', 'Settings', 'Files', 'YouTube', 'Telegram'];
    const imgs = apps.map((n) => { const im = new Image(); im.src = window.Demo.appIcon(n); return im; });
    const resize = () => { if (land) { W = 1170; H = 540; } else { W = 540; H = 1170; } setSize(W, H); };
    resize();
    function draw(t) {
      const gr = g.createLinearGradient(0, 0, W * 0.6, H);
      gr.addColorStop(0, '#1d2b6b'); gr.addColorStop(0.55, '#3a4fc7'); gr.addColorStop(1, '#8a5bd0');
      g.fillStyle = gr; g.fillRect(0, 0, W, H);
      g.fillStyle = 'rgba(255,255,255,.08)'; g.beginPath(); g.arc(W * 0.8, H * 0.25, W * 0.5, 0, 7); g.fill();
      const now = new Date();
      g.fillStyle = '#fff'; g.font = '600 22px system-ui, sans-serif'; g.textBaseline = 'middle';
      g.fillText(now.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }), 28, 30);
      g.textAlign = 'right'; g.fillText('78%', W - 28, 30); g.textAlign = 'left';
      const cx = land ? W * 0.22 : W / 2;
      g.textAlign = 'center'; g.font = '200 ' + (land ? 96 : 120) + 'px system-ui, sans-serif'; g.fillText(now.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }), cx, land ? H * 0.38 : H * 0.2);
      g.font = '500 24px system-ui, sans-serif'; g.globalAlpha = 0.85; g.fillText(now.toLocaleDateString([], { weekday: 'long', day: 'numeric', month: 'long' }), cx, land ? H * 0.38 + 80 : H * 0.2 + 90); g.globalAlpha = 1;
      // search pill shows typed text
      const sy = land ? H * 0.7 : H * 0.33, sw = land ? W * 0.36 : W - 80, sx = cx - sw / 2;
      g.fillStyle = 'rgba(255,255,255,.92)'; roundRect(sx, sy, sw, 62, 31); g.fill();
      g.fillStyle = typed ? '#1a1f2b' : '#7a8190'; g.font = '400 24px system-ui, sans-serif'; g.textAlign = 'left';
      g.fillText(typed ? typed.slice(-28) + ((t / 500) % 2 < 1 ? '|' : '') : 'Search', sx + 30, sy + 32);
      // icons grid
      const cols = land ? 6 : 4, gx0 = land ? W * 0.45 : 40, gw = land ? W * 0.5 : W - 80, gy0 = land ? 70 : H * 0.45, cell = gw / cols;
      g.save(); g.translate(scrollX, 0);
      apps.forEach((n, i) => {
        const pg = Math.floor(i / (cols * (land ? 2 : 3))); const k = i % (cols * (land ? 2 : 3));
        const x = gx0 + pg * W + (k % cols) * cell + cell / 2, y = gy0 + Math.floor(k / cols) * (cell + 34) + cell / 2;
        const s = cell * 0.62;
        if (imgs[i].complete) g.drawImage(imgs[i], x - s / 2, y - s / 2, s, s);
        g.fillStyle = '#fff'; g.font = '500 17px system-ui, sans-serif'; g.textAlign = 'center'; g.fillText(n, x, y + s / 2 + 22);
      });
      g.restore();
      scrollX += (-page * W - scrollX) * 0.18;
      // nav bar
      g.fillStyle = 'rgba(255,255,255,.7)'; roundRect(W / 2 - 70, H - 22, 140, 6, 3); g.fill();
      // ripples
      for (let i = ripples.length - 1; i >= 0; i--) {
        const r = ripples[i], age = (t - r.t) / 450; if (age > 1 && !r.held) { ripples.splice(i, 1); continue; }
        g.fillStyle = 'rgba(255,255,255,' + (r.held ? 0.35 : 0.35 * (1 - age)) + ')'; g.beginPath(); g.arc(r.x * W, r.y * H, 26 + Math.min(1, age) * 34, 0, 7); g.fill();
      }
      if (banner && t - banner.t < 1200) {
        const a = Math.min(1, (1200 - (t - banner.t)) / 300);
        g.globalAlpha = a; g.fillStyle = 'rgba(15,18,28,.8)'; roundRect(W / 2 - 110, H - 130, 220, 54, 27); g.fill();
        g.fillStyle = '#fff'; g.font = '600 22px system-ui, sans-serif'; g.textAlign = 'center'; g.fillText(banner.s, W / 2, H - 103); g.globalAlpha = 1;
      }
      g.textAlign = 'left';
      onFrame();
      if (Math.random() < 0.25) onLat(14 + Math.random() * 12);
      raf = requestAnimationFrame(draw);
    }
    function roundRect(x, y, w, h, r) { g.beginPath(); g.moveTo(x + r, y); g.arcTo(x + w, y, x + w, y + h, r); g.arcTo(x + w, y + h, x, y + h, r); g.arcTo(x, y + h, x, y, r); g.arcTo(x, y, x + w, y, r); g.closePath(); }
    raf = requestAnimationFrame(draw);
    let downX = null;
    return {
      stop() { cancelAnimationFrame(raf); },
      input(m) {
        const t = performance.now();
        if (m.t === 'touch') {
          if (m.a === 'down') { ripples.push({ x: m.x, y: m.y, t, held: true, id: m.id }); downX = m.x; }
          if (m.a === 'move') { const r = ripples.find((q) => q.id === m.id && q.held); if (r) { r.x = m.x; r.y = m.y; } }
          if (m.a === 'up') { ripples.forEach((r) => { if (r.id === m.id && r.held) { r.held = false; r.t = t; } }); if (downX != null && Math.abs(m.x - downX) > 0.15) page = Math.max(0, Math.min(1, page + (m.x < downX ? 1 : -1))); downX = null; }
        }
        if (m.t === 'scroll') { if (Math.abs(m.dx) > Math.abs(m.dy) ? m.dx < -0.5 : m.dy < -0.5) page = Math.min(1, page + 1); else if ((Math.abs(m.dx) > Math.abs(m.dy) ? m.dx : m.dy) > 0.5) page = Math.max(0, page - 1); }
        if (m.t === 'text') typed += m.s;
        if (m.t === 'key' && m.a === 'down' && m.code === 'KEYCODE_DEL') typed = typed.slice(0, -1);
        if (m.t === 'key' && m.a === 'down' && m.code === 'KEYCODE_ENTER') { banner = { s: 'Search: ' + typed.slice(0, 10), t }; typed = ''; }
        if (m.t === 'clipboard' && m.paste) typed += m.s;
        if (m.t === 'clipboard' && !m.paste) banner = { s: 'Clipboard received', t };
        if (m.t === 'back') { banner = { s: 'Back', t }; typed = typed ? '' : typed; }
        if (m.t === 'home') { banner = { s: 'Home', t }; page = 0; }
        if (m.t === 'recents') banner = { s: 'Recent apps', t };
        if (m.t === 'power') banner = { s: 'Power', t };
        if (m.t === 'rotate') { land = !land; resize(); }
        if (m.t === 'config') banner = { s: (m.maxSize >= 1920 ? 'High' : m.maxSize >= 1280 ? 'Balanced' : 'Data saver') + ' · ' + m.fps + ' fps', t };
      },
    };
  }
})();
