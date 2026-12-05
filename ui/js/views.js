/* Device sections: overview, photos, files, messages, contacts, calls, notifications, location, apps.
   Each section is fn(ctx) with ctx = {el, scroll, dev, api(verb, path, body, opts), url(path), setTop, onCleanup, back}. */
(function () {
  const DC = window.DC;
  const { esc, fmt, $, toast } = DC;
  const sections = (DC.sections = DC.sections || {});
  const skRows = (n) => Array.from({ length: n }, (_, i) => '<div class="row-item"><span class="sk" style="width:36px;height:36px;border-radius:50%"></span><div class="grow"><div class="sk sk-line" style="width:' + (40 + (i * 17) % 40) + '%"></div><div class="sk sk-line" style="width:' + (25 + (i * 23) % 40) + '%"></div></div></div>').join('');
  const failed = (el, e, retry) => {
    if (e && e.code === 'cancelled') { el.innerHTML = '<div class="empty">' + icon('lock') + '<b>Locked</b><p>Unlock the device to see this section.</p><button class="btn primary" data-retry>Unlock</button></div>'; }
    else el.innerHTML = '<div class="empty">' + icon('alert') + '<b>Couldn’t load this</b><p>' + esc(e ? e.message : '') + '</p><button class="btn" data-retry>Try again</button></div>';
    const b = el.querySelector('[data-retry]'); if (b && retry) b.onclick = retry;
  };
  const q = encodeURIComponent;

  /* =================== Overview =================== */
  sections.overview = async function (ctx) {
    const { el, dev } = ctx;
    el.innerHTML = '<div class="ov-grid"><div class="panel ov-hero"><div class="sk" style="width:130px;height:130px;border-radius:24px"></div><div><div class="sk sk-line" style="width:40%;height:24px"></div><div class="sk sk-line" style="width:60%"></div><div class="sk sk-line" style="width:30%"></div></div></div>' +
      [1, 2, 3].map(() => '<div class="panel tile"><div class="sk sk-line" style="width:40%"></div><div class="sk" style="height:34px;width:60%;margin-top:14px"></div></div>').join('') + '</div>';
    let info;
    const load = async () => {
      try { info = await ctx.api('GET', '/v1/info'); dev.lastInfo = Object.assign({ time: Date.now() }, info); if (info && info.linkToYou) DC.state.peerLink[dev.id] = info.linkToYou; draw(); }
      catch (e) { failed(el, e, load); }
    };
    function draw() {
      const caps = dev.capabilities || [];
      const lvl = DC.battLevel(info), chg = DC.battCharging(info), net = DC.netLabel(info.network);
      const win = dev.platform === 'windows';
      let h = '<div class="ov-grid"><div class="panel ov-hero"><div class="art">' + DC.deviceArt(dev, info) + '</div><div style="min-width:0"><h2 class="name">' + esc(dev.name) + '</h2>' +
        '<div class="dev-chips">' + DC.linkChip(dev) + '<span class="chip accent">' + icon('lock') + 'Encrypted, paired</span></div>' +
        '<div class="facts"><span>' + icon('cpu', 'sm') + esc(info.model || dev.model || '') + '</span><span>' + icon(win ? 'monitor' : 'mobile', 'sm') + esc(info.os || dev.os || '') + '</span>' +
        '<span class="mono">' + icon('link', 'sm') + esc(dev.address || '') + '</span>' + (info.uptime != null ? '<span>' + icon('clock', 'sm') + 'Up ' + fmt.uptime(info.uptime) + '</span>' : '') + '</div><div class="acts">' +
        (caps.indexOf('rdp') >= 0 ? '<button class="btn primary" data-rdp>' + icon('monitor', 'sm') + 'Remote Desktop</button>' : '') +
        (caps.indexOf('screen') >= 0 ? '<button class="btn primary" data-screen>' + icon('cast', 'sm') + (win ? 'Screen' : 'Show screen') + '</button>' : '') +
        '<button class="btn" data-refresh>' + icon('refresh', 'sm') + 'Refresh</button><button class="btn ghost" data-disconnect>Disconnect</button></div></div></div>';
      // battery
      h += '<div class="panel tile"><div class="label">' + icon(chg ? 'bolt' : 'battery', 'sm') + 'Battery</div>' +
        (lvl != null ? '<div class="batt"><div class="big num">' + lvl + '<small>%</small></div><div class="batt-shell"><div class="batt-fill' + (lvl <= 15 ? ' low' : lvl <= 30 ? ' mid' : '') + (chg ? ' chg' : '') + '" style="width:' + lvl + '%"></div></div></div>' +
          '<div class="note">' + (chg ? icon('plug', 'sm') + 'Charging' : 'On battery') + '</div>' : '<div class="big">–</div><div class="note">No battery</div>') + '</div>';
      // network
      h += '<div class="panel tile"><div class="label">' + icon(net ? net.ic : 'globe', 'sm') + 'Network</div><div class="big" style="font-size:1.5rem;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">' + esc(net ? net.t : 'Unknown') + '</div>' +
        '<div class="note">' + (dev.direct ? icon('bolt', 'sm') + 'Direct path on your local network' : icon('globe', 'sm') + 'Routed over the internet, end-to-end encrypted') + (dev.latencyMs != null ? ' · <span class="num">' + dev.latencyMs + ' ms</span>' : '') + '</div></div>';
      // lock / memory
      h += '<div class="panel tile"><div class="label">' + icon(info.locked ? 'lock' : 'unlock', 'sm') + 'Screen</div><div class="big" style="font-size:1.5rem">' + (info.locked ? 'Locked' : 'In use') + '</div>' +
        (info.ram ? '<div class="note" style="flex-direction:column;align-items:stretch;gap:6px;margin-top:12px"><div style="display:flex;justify-content:space-between"><span>Memory</span><span class="num muted">' + fmt.bytes(info.ram.total - info.ram.free) + ' of ' + fmt.bytes(info.ram.total) + '</span></div><div class="bar"><i style="width:' + Math.round((1 - info.ram.free / info.ram.total) * 100) + '%"></i></div></div>' : '') + '</div>';
      // storage
      const st = Array.isArray(info.storage) ? info.storage : info.storage && info.storage.total ? [Object.assign({ name: 'Storage' }, info.storage)] : info.storageTotal ? [{ name: 'Storage', free: info.storageFree, total: info.storageTotal }] : [];
      h += '<div class="panel tile ' + (win ? 'w12' : 'w12') + '"><div class="label">' + icon('hdd', 'sm') + 'Storage</div>' + st.map((v) => {
        const used = v.total - v.free, pct = v.total ? Math.round((used / v.total) * 100) : 0;
        return '<div class="storage-row"><div class="top"><b style="font-weight:600">' + esc(v.name) + '</b><span class="num muted">' + fmt.bytes(v.free) + ' free of ' + fmt.bytes(v.total) + '</span></div><div class="bar' + (pct > 90 ? ' bad' : pct > 75 ? ' warn' : '') + '"><i style="width:' + pct + '%"></i></div></div>';
      }).join('') + '</div>';
      if (caps.indexOf('power') >= 0) {
        h += '<div class="panel tile w12"><div class="label">' + icon('power', 'sm') + 'Power</div><div class="power-row">' +
          [['lock', 'lock', 'Lock'], ['sleep', 'moon', 'Sleep'], ['restart', 'restart', 'Restart'], ['shutdown', 'power', 'Shut down']].map((p) => '<button class="power-btn' + (p[0] === 'shutdown' || p[0] === 'restart' ? ' danger' : '') + '" data-power="' + p[0] + '">' + icon(p[1]) + p[2] + '</button>').join('') + '</div></div>';
      }
      el.innerHTML = h + '</div>';
    }
    el.onclick = async (e) => {
      const b = e.target.closest('button'); if (!b) return;
      if (b.hasAttribute('data-refresh')) return load();
      if (b.hasAttribute('data-screen')) return DC.go({ section: 'screen' });
      if (b.hasAttribute('data-disconnect')) { await devcon.call('session.close', { id: dev.id }).catch(() => {}); DC.state.sessions[dev.id] = null; toast('Disconnected from ' + dev.name); return DC.go({ view: 'home', dev: null }); }
      if (b.dataset.power) {
        const a = b.dataset.power, label = { lock: 'Lock', sleep: 'Sleep', restart: 'Restart', shutdown: 'Shut down' }[a];
        if (a === 'restart' || a === 'shutdown') {
          if (!(await DC.confirmSheet({ title: label + ' ' + dev.name + '?', body: a === 'shutdown' ? 'You won’t be able to reach it again until someone turns it on.' : 'It will be unreachable for a minute or two while Windows restarts.', action: label, danger: true, icon: 'power' }))) return;
        }
        try { await ctx.api('POST', '/v1/power', { action: a }, { reason: label + ' needs your password.' }); toast(label + ' sent to ' + dev.name); } catch (x) { if (x.code !== 'cancelled') toast(x.message, 'bad'); }
      }
      if (b.hasAttribute('data-rdp')) {
        try {
          const r = await ctx.api('POST', '/v1/rdp/open', {}, { reason: 'Remote Desktop needs your password.' });
          const l = await devcon.call('rdp.launch', { id: dev.id, address: dev.address, port: r.port || 3389 });
          if (l && l.launched === false) { toast('Install Microsoft’s Windows App to open Remote Desktop', 'bad'); return; }
          toast('Remote Desktop opening · port open until ' + fmt.time(r.until));
        } catch (x) { if (x.code !== 'cancelled') toast(x.message, 'bad'); }
      }
    };
    await load();
    const off = DC.liveFor(dev).on('info', (d) => { info = Object.assign(info || {}, d); if (el.isConnected) draw(); });
    ctx.onCleanup(off);
  };

  /* =================== Photos =================== */
  sections.photos = async function (ctx) {
    const { el, dev } = ctx;
    const P = { album: null, items: [], done: false, loading: false, selecting: false, sel: new Set(), albums: [] };
    el.classList.add('full');
    el.innerHTML = '<div class="ph-albums" id="albums">' + Array.from({ length: 5 }, () => '<div class="album"><div class="cov sk"></div><div class="sk sk-line" style="width:70%"></div></div>').join('') + '</div><div class="toolbar" id="ph-tools"></div><div id="ph-grid"></div><div id="ph-more"></div>';
    const grid = $('#ph-grid', el), tools = $('#ph-tools', el);
    const narrow = () => el.clientWidth < 600;
    function drawTools() {
      tools.innerHTML = '<b style="font-weight:600">' + esc(P.album ? (P.albums.find((a) => a.id === P.album) || {}).name || 'Album' : 'All photos') + '</b><span class="muted num" style="font-size:var(--fs-sm)">' + P.items.length + (P.done ? '' : '+') + ' items</span><span class="spacer"></span>' +
        (P.selecting ? '<button class="btn sm" data-selall>' + icon('selectAll', 'sm') + 'Select all</button><button class="btn sm" data-selcancel>Cancel</button>' : '<button class="btn sm" data-select>' + icon('check', 'sm') + 'Select</button>');
    }
    function drawAlbums() {
      const cov = (id) => id ? '<img alt="" loading="lazy" src="' + esc(ctx.url('/v1/photos/' + q(id) + '/thumb?size=256')) + '">' : '';
      $('#albums', el).innerHTML = '<button class="album" data-album="" aria-pressed="' + !P.album + '"><div class="cov">' + cov(P.items[0] && P.items[0].id) + '</div><div class="n">All photos</div><div class="c">Newest first</div></button>' +
        P.albums.map((a) => '<button class="album" data-album="' + esc(a.id) + '" aria-pressed="' + (P.album === a.id) + '"><div class="cov">' + cov(a.coverId) + '</div><div class="n">' + esc(a.name) + '</div><div class="c num">' + a.count + '</div></button>').join('');
    }
    let lastW = 0;
    function layout() {
      const W = grid.clientWidth; if (!W) return; lastW = W;
      const target = narrow() ? 112 : 176, gap = 4;
      const dpr = window.devicePixelRatio || 1;
      const groups = [];
      P.items.forEach((p, i) => {
        const d = new Date(p.taken); const k = d.getFullYear() + '-' + d.getMonth() + '-' + d.getDate();
        let g = groups[groups.length - 1]; if (!g || g.k !== k) groups.push((g = { k, t: p.taken, list: [] }));
        g.list.push(i);
      });
      let h = '';
      groups.forEach((g) => {
        h += '<section class="day"><div class="day-h"><b>' + esc(fmt.day(g.t)) + '</b><span class="num">' + g.list.length + '</span><button class="btn ghost sm sel-day" data-selday="' + g.list.join(',') + '">Select</button></div>';
        let row = [], sum = 0;
        const flush = (last) => {
          if (!row.length) return;
          const rh = last ? Math.min(target, (W - gap * (row.length - 1)) / sum) : (W - gap * (row.length - 1)) / sum;
          const size = rh * dpr > 300 ? 512 : 256;
          h += '<div class="jrow">' + row.map((i) => {
            const p = P.items[i], ar = (p.w && p.h) ? p.w / p.h : 1;
            return '<div class="ph' + (P.sel.has(p.id) ? ' sel' : '') + '" data-i="' + i + '" style="width:' + (rh * ar).toFixed(1) + 'px;height:' + rh.toFixed(1) + 'px"><img alt="" loading="lazy" decoding="async" src="' + esc(ctx.url('/v1/photos/' + q(p.id) + '/thumb?size=' + size)) + '">' +
              '<span class="tick">' + icon('check') + '</span>' + (p.video ? '<span class="vid"><svg viewBox="0 0 24 24"><path d="M7 4l13 8-13 8z"/></svg>' + fmt.dur(p.duration || 0) + '</span>' : '') + '</div>';
          }).join('') + '</div>';
          row = []; sum = 0;
        };
        g.list.forEach((i) => {
          const p = P.items[i]; const ar = (p.w && p.h) ? p.w / p.h : 1;
          row.push(i); sum += ar;
          if (sum * target + gap * (row.length - 1) >= W) flush(false);
        });
        flush(true);
        h += '</section>';
      });
      grid.innerHTML = h || '<div class="empty">' + icon('image') + '<b>No photos here</b><p>Photos taken on ' + esc(dev.name) + ' show up here.</p></div>';
      grid.classList.toggle('selecting', P.selecting);
      drawSelbar();
    }
    function drawSelbar() {
      let bar = $('#selbar', el);
      if (!P.selecting || !P.sel.size) { if (bar) bar.remove(); return; }
      if (!bar) { bar = document.createElement('div'); bar.className = 'selbar'; bar.id = 'selbar'; el.appendChild(bar); }
      const size = P.items.filter((p) => P.sel.has(p.id)).reduce((a, p) => a + (p.size || 0), 0);
      bar.innerHTML = '<span class="num"><b>' + P.sel.size + '</b> selected · ' + fmt.bytes(size) + '</span><button class="btn sm primary" data-dl>' + icon('download', 'sm') + 'Download</button><button class="btn sm" data-selcancel>Done</button>';
    }
    async function loadMore() {
      if (P.loading || P.done) return; P.loading = true;
      $('#ph-more', el).innerHTML = '<div style="display:flex;justify-content:center;padding:20px"><span class="spinner"></span></div>';
      try {
        const before = P.items.length ? P.items[P.items.length - 1].taken : '';
        const list = await ctx.api('GET', '/v1/photos?limit=200' + (P.album ? '&album=' + q(P.album) : '') + (before ? '&before=' + before : ''));
        P.items = P.items.concat(list); if (list.length < 200) P.done = true;
        layout(); drawTools();
      } catch (e) { if (!P.items.length) failed(grid, e, () => { P.loading = false; loadMore(); }); }
      P.loading = false; $('#ph-more', el).innerHTML = '';
    }
    function setAlbum(id) { P.album = id || null; P.items = []; P.done = false; P.sel.clear(); grid.innerHTML = ''; drawAlbums(); drawTools(); loadMore(); }
    function toggle(i) { const id = P.items[i].id; P.sel.has(id) ? P.sel.delete(id) : P.sel.add(id); const n = grid.querySelector('.ph[data-i="' + i + '"]'); if (n) n.classList.toggle('sel', P.sel.has(id)); drawSelbar(); }
    let pressT = null, pressed = false;
    el.addEventListener('pointerdown', (e) => {
      const ph = e.target.closest('.ph'); if (!ph || e.pointerType === 'mouse') return;
      pressed = false; pressT = setTimeout(() => { pressed = true; if (!P.selecting) { P.selecting = true; grid.classList.add('selecting'); drawTools(); } toggle(+ph.dataset.i); if (navigator.vibrate) navigator.vibrate(10); }, 450);
    });
    ['pointerup', 'pointercancel', 'pointermove'].forEach((ev) => el.addEventListener(ev, (e) => { if (ev !== 'pointermove' || Math.abs(e.movementY) > 3) clearTimeout(pressT); }));
    el.onclick = (e) => {
      const a = e.target.closest('[data-album]'); if (a) return setAlbum(a.dataset.album);
      const ph = e.target.closest('.ph');
      if (ph) { if (pressed) { pressed = false; return; } if (P.selecting || e.shiftKey || e.ctrlKey || e.metaKey || e.target.closest('.tick')) { if (!P.selecting) { P.selecting = true; grid.classList.add('selecting'); drawTools(); } return toggle(+ph.dataset.i); } return viewer(ctx, P.items, +ph.dataset.i); }
      const b = e.target.closest('button'); if (!b) return;
      if (b.hasAttribute('data-select')) { P.selecting = true; grid.classList.add('selecting'); drawTools(); }
      if (b.hasAttribute('data-selcancel')) { P.selecting = false; P.sel.clear(); layout(); drawTools(); }
      if (b.hasAttribute('data-selall')) { P.items.forEach((p) => P.sel.add(p.id)); layout(); }
      if (b.dataset.selday) { P.selecting = true; drawTools(); b.dataset.selday.split(',').forEach((i) => P.sel.add(P.items[+i].id)); layout(); }
      if (b.hasAttribute('data-dl')) { P.items.filter((p) => P.sel.has(p.id)).forEach((p) => DC.startDownload(dev, '/v1/photos/' + q(p.id) + '/file', p.name, p.size)); P.selecting = false; P.sel.clear(); layout(); drawTools(); }
    };
    const onScroll = () => { const s = ctx.scroll; if (s.scrollTop + s.clientHeight > s.scrollHeight - 900) loadMore(); };
    ctx.scroll.addEventListener('scroll', onScroll, { passive: true });
    let ro = new ResizeObserver(() => { if (Math.abs(grid.clientWidth - lastW) > 2) requestAnimationFrame(layout); });
    ro.observe(grid);
    ctx.onCleanup(() => { ctx.scroll.removeEventListener('scroll', onScroll); ro.disconnect(); });
    drawTools();
    ctx.api('GET', '/v1/photos/albums').then((a) => { P.albums = a; drawAlbums(); }).catch(() => { $('#albums', el).innerHTML = ''; });
    await loadMore();
    drawAlbums();
  };

  function viewer(ctx, items, start) {
    const { dev } = ctx;
    let i = start, playT = null;
    const v = document.createElement('div');
    v.className = 'viewer'; v.setAttribute('role', 'dialog'); v.setAttribute('aria-label', 'Photo viewer'); v.tabIndex = -1;
    document.body.appendChild(v);
    function media(p) {
      if (p.video) {
        if (devcon.demo) return '<div class="fake-video"><img alt="" src="' + esc(ctx.url('/v1/photos/' + q(p.id) + '/file')) + '"><div class="play"><i><svg viewBox="0 0 24 24"><path d="M7 4l13 8-13 8z"/></svg></i></div><div class="prog"><i></i></div></div>';
        return '<video controls autoplay playsinline preload="metadata" poster="' + esc(ctx.url('/v1/photos/' + q(p.id) + '/thumb?size=1024')) + '" src="' + esc(ctx.url('/v1/photos/' + q(p.id) + '/file')) + '"></video>';
      }
      return '<img alt="' + esc(p.name) + '" src="' + esc(ctx.url('/v1/photos/' + q(p.id) + '/thumb?size=1024')) + '" data-full="' + esc(ctx.url('/v1/photos/' + q(p.id) + '/file')) + '">';
    }
    function draw(dir) {
      const p = items[i];
      clearInterval(playT);
      const lo = Math.max(0, i - 12), hi = Math.min(items.length, i + 13);
      v.innerHTML = '<div class="viewer-top"><button class="icon-btn" data-x aria-label="Close">' + icon('x') + '</button><div class="t"><b>' + esc(fmt.day(p.taken)) + ', ' + fmt.time(p.taken) + '</b><span class="num">' + esc(p.name) + ' · ' + (p.w ? p.w + ' × ' + p.h + ' · ' : '') + fmt.bytes(p.size) + ' · ' + (i + 1) + ' of ' + items.length + '</span></div>' +
        '<button class="icon-btn" data-dl aria-label="Download">' + icon('download') + '</button></div>' +
        '<div class="viewer-stage"><div class="viewer-track"><div class="viewer-slide">' + media(p) + '</div></div>' +
        (i > 0 ? '<button class="nav-arrow l" data-prev aria-label="Previous">' + icon('chevL') + '</button>' : '') + (i < items.length - 1 ? '<button class="nav-arrow r" data-next aria-label="Next">' + icon('chevR') + '</button>' : '') + '</div>' +
        '<div class="viewer-strip">' + items.slice(lo, hi).map((x, k) => '<button data-go="' + (lo + k) + '"' + (lo + k === i ? ' aria-current="true"' : '') + '><img alt="" src="' + esc(ctx.url('/v1/photos/' + q(x.id) + '/thumb?size=128')) + '"></button>').join('') + '</div>';
      const slide = v.querySelector('.viewer-slide');
      if (dir) slide.animate([{ transform: 'translateX(' + (dir * 40) + 'px)', opacity: 0 }, { transform: 'none', opacity: 1 }], { duration: 260, easing: 'cubic-bezier(.16,1,.3,1)' });
      const img = slide.querySelector('img[data-full]');
      if (img && !devcon.demo) { const full = new Image(); full.onload = () => { if (img.isConnected) img.src = full.src; }; full.src = img.dataset.full; }
      const cur = v.querySelector('.viewer-strip [aria-current]'); if (cur) cur.scrollIntoView({ inline: 'center', block: 'nearest' });
      const fv = slide.querySelector('.fake-video');
      if (fv) fv.onclick = () => { const bar = fv.querySelector('.prog i'); fv.querySelector('.play').hidden = true; let t = 0; clearInterval(playT); playT = setInterval(() => { t += 0.5; bar.style.width = Math.min(100, (t * 1000 / (p.duration || 10000)) * 100) + '%'; if (t * 1000 >= p.duration) { clearInterval(playT); fv.querySelector('.play').hidden = false; } }, 500); };
    }
    const goTo = (n) => { if (n < 0 || n >= items.length || n === i) return; const d = n > i ? 1 : -1; i = n; draw(d); };
    function close() { clearInterval(playT); document.removeEventListener('keydown', key, true); v.style.transition = 'opacity .18s'; v.style.opacity = '0'; setTimeout(() => v.remove(), 190); }
    function key(e) {
      if (e.key === 'Escape') { e.stopPropagation(); close(); }
      else if (e.key === 'ArrowRight') goTo(i + 1); else if (e.key === 'ArrowLeft') goTo(i - 1);
    }
    document.addEventListener('keydown', key, true);
    v.onclick = (e) => {
      if (e.target.closest('[data-x]')) close();
      else if (e.target.closest('[data-prev]')) goTo(i - 1);
      else if (e.target.closest('[data-next]')) goTo(i + 1);
      else if (e.target.closest('[data-dl]')) DC.startDownload(dev, '/v1/photos/' + q(items[i].id) + '/file', items[i].name, items[i].size);
      else { const g = e.target.closest('[data-go]'); if (g) goTo(+g.dataset.go); }
    };
    // swipe
    let sx = null, sy = 0, dx = 0;
    v.addEventListener('pointerdown', (e) => { if (!e.target.closest('.viewer-stage') || e.target.closest('button, video')) return; sx = e.clientX; sy = e.clientY; dx = 0; v.setPointerCapture(e.pointerId); });
    v.addEventListener('pointermove', (e) => { if (sx == null) return; dx = e.clientX - sx; const tr = v.querySelector('.viewer-track'); if (tr) tr.style.transform = 'translateX(' + dx + 'px)'; if (Math.abs(e.clientY - sy) > 120 && Math.abs(dx) < 60) { sx = null; close(); } });
    v.addEventListener('pointerup', () => {
      if (sx == null) return; sx = null;
      const tr = v.querySelector('.viewer-track');
      if (dx < -70 && i < items.length - 1) goTo(i + 1); else if (dx > 70 && i > 0) goTo(i - 1);
      else if (tr) { tr.style.transition = 'transform .25s cubic-bezier(.16,1,.3,1)'; tr.style.transform = ''; }
    });
    draw(0); v.focus();
  }
  DC.viewer = viewer;

  /* =================== Files =================== */
  function kindOf(e) {
    if (e.dir) return ['dir', 'folder'];
    const m = e.mime || '', n = e.name.toLowerCase();
    if (m.startsWith('image/')) return ['img', 'image'];
    if (m.startsWith('video/')) return ['vid', 'film'];
    if (m.startsWith('audio/')) return ['aud', 'music'];
    if (m === 'application/pdf') return ['pdf', 'fileText'];
    if (/zip|rar|7z|tar|gzip|iso/.test(m) || /\.(zip|rar|7z|iso|tar|gz)$/.test(n)) return ['zip', 'archive'];
    if (m.startsWith('text/') || /json|word|sheet|presentation/.test(m)) return ['doc', 'fileText'];
    return ['gen', 'file'];
  }
  const isText = (e) => (e.mime || '').startsWith('text/') || /\.(md|txt|log|json|csv|py|js|ts|ini|cfg|yaml|yml|xml|ipynb)$/i.test(e.name);
  sections.files = async function (ctx) {
    const { el, dev } = ctx;
    const pref = (() => { try { return JSON.parse(localStorage.getItem('devcon.files') || '{}'); } catch (e) { return {}; } })();
    const F = { roots: [], path: null, entries: [], view: pref.view || 'list', sort: pref.sort || 'name', asc: pref.asc !== false, filter: '', sel: null, sep: '/' };
    const save = () => { try { localStorage.setItem('devcon.files', JSON.stringify({ view: F.view, sort: F.sort, asc: F.asc })); } catch (e) { /* */ } };
    el.innerHTML = '<div class="roots" id="roots"></div><div class="toolbar" id="fs-tools"></div><div class="fs-wrap" id="fs"><div style="padding:12px">' + skRows(8) + '</div></div><input type="file" id="fs-pick" multiple hidden>';
    const fs = $('#fs', el), tools = $('#fs-tools', el), pick = $('#fs-pick', el);
    const join = (a, b) => (a.endsWith(F.sep) ? a + b : a + F.sep + b);
    const rootOf = (p) => F.roots.slice().sort((a, b) => b.path.length - a.path.length).find((r) => p.startsWith(r.path));
    function drawRoots() {
      const r = $('#roots', el);
      if (F.roots.length < 2) { r.innerHTML = ''; return; }
      r.innerHTML = F.roots.map((x) => { const pct = x.total ? Math.round(((x.total - x.free) / x.total) * 100) : 0; const cur = rootOf(F.path || '') === x;
        return '<button class="root-card" data-root="' + esc(x.path) + '" aria-pressed="' + cur + '"><span class="fs-ic dir" style="width:38px;height:38px;border-radius:11px">' + icon('hdd') + '</span><div class="grow"><b style="font-weight:600">' + esc(x.name) + '</b><div class="bar"><i style="width:' + pct + '%"></i></div><span class="s num">' + fmt.bytes(x.free) + ' free of ' + fmt.bytes(x.total) + '</span></div></button>'; }).join('');
    }
    function drawTools() {
      const root = rootOf(F.path) || { path: F.path, name: F.path };
      const rest = F.path.slice(root.path.length).split(F.sep).filter(Boolean);
      let acc = root.path;
      const crumbs = '<button data-crumb="' + esc(root.path) + '">' + esc(root.name) + '</button>' + rest.map((p) => { acc = join(acc, p); return '<span class="sep">' + icon('chevR', 'sm') + '</span><button data-crumb="' + esc(acc) + '">' + esc(p) + '</button>'; }).join('');
      tools.innerHTML = '<button class="icon-btn" data-up aria-label="Up one folder"' + (F.path === root.path ? ' disabled style="opacity:.35"' : '') + '>' + icon('arrowUp') + '</button><nav class="crumbs" aria-label="Folder path">' + crumbs + '</nav>' +
        '<div class="search" style="flex:0 1 220px"><input class="input" id="fs-q" placeholder="Search in folder" value="' + esc(F.filter) + '" aria-label="Search in folder">' + icon('search', 'sm') + '</div>' +
        '<div class="seg" role="group" aria-label="View"><button data-view="list" aria-pressed="' + (F.view === 'list') + '" aria-label="List">' + icon('list', 'sm') + '</button><button data-view="grid" aria-pressed="' + (F.view === 'grid') + '" aria-label="Grid">' + icon('tiles', 'sm') + '</button></div>' +
        '<button class="btn sm" data-sortmenu>' + icon('sort', 'sm') + ({ name: 'Name', mtime: 'Date', size: 'Size' })[F.sort] + '</button>' +
        '<button class="btn sm" data-mkdir>' + icon('folderPlus', 'sm') + '<span class="col-hide-sm">New folder</span></button><button class="btn sm primary" data-upload>' + icon('upload', 'sm') + 'Upload</button>';
      const qi = $('#fs-q', el); qi.oninput = () => { F.filter = qi.value; drawList(); };
    }
    function sorted() {
      const f = F.filter.toLowerCase();
      const l = F.entries.filter((e) => !f || e.name.toLowerCase().includes(f));
      const k = F.sort, dir = F.asc ? 1 : -1;
      return l.sort((a, b) => (b.dir - a.dir) || dir * (k === 'name' ? a.name.localeCompare(b.name, undefined, { numeric: true, sensitivity: 'base' }) : (a[k] || 0) - (b[k] || 0)));
    }
    function icoHtml(e, big) {
      const [cls, ic] = kindOf(e);
      if (cls === 'img' || cls === 'vid') return '<span class="fs-ic ' + cls + '"><img alt="" loading="lazy" src="' + esc(ctx.url('/v1/fs/thumb?path=' + q(join(F.path, e.name)) + '&size=' + (big ? 256 : 64))) + '" data-thumb></span>';
      return '<span class="fs-ic ' + cls + '">' + icon(ic, big ? '' : 'sm') + '</span>';
    }
    let list = [];
    function drawList() {
      list = sorted();
      const draggable = ' draggable="true"';
      let h;
      if (!list.length) h = '<div class="empty">' + icon(F.filter ? 'search' : 'folder') + '<b>' + (F.filter ? 'Nothing matches “' + esc(F.filter) + '”' : 'This folder is empty') + '</b><p>' + (F.filter ? 'Try another name.' : 'Drop files here or use Upload.') + '</p></div>';
      else if (F.view === 'grid') h = '<div class="fs-grid">' + list.map((e, i) => '<button class="fs-tile' + (F.sel === e.name ? ' sel' : '') + '" data-i="' + i + '"' + (e.dir ? '' : draggable) + '>' + icoHtml(e, true) + '<span title="' + esc(e.name) + '">' + esc(e.name) + '</span><small class="num">' + (e.dir ? fmt.short(e.mtime) : fmt.bytes(e.size)) + '</small></button>').join('') + '</div>';
      else {
        const th = (k, l, cls) => '<th class="' + (cls || '') + '"' + (k === 'size' ? ' style="text-align:right"' : '') + '><button data-sort="' + k + '">' + l + (F.sort === k ? icon(F.asc ? 'arrowUp' : 'arrowDown', 'sm') : '') + '</button></th>';
        h = '<table class="fs-list"><thead><tr>' + th('name', 'Name') + th('mtime', 'Modified', 'col-hide-sm') + th('size', 'Size') + '<th></th></tr></thead><tbody>' +
          list.map((e, i) => '<tr data-i="' + i + '" tabindex="0"' + (F.sel === e.name ? ' class="sel"' : '') + (e.dir ? '' : draggable) + '><td><div class="fs-name">' + icoHtml(e) + '<span title="' + esc(e.name) + '">' + esc(e.name) + '</span></div></td>' +
            '<td class="muted col-hide-sm num">' + fmt.short(e.mtime) + '</td><td class="muted num" style="text-align:right">' + (e.dir ? '' : fmt.bytes(e.size)) + '</td>' +
            '<td style="width:80px"><div class="row-acts">' + (e.dir ? '' : '<button class="icon-btn" data-dl="' + i + '" aria-label="Download" style="width:30px;height:30px">' + icon('download', 'sm') + '</button>') + '<button class="icon-btn" data-more="' + i + '" aria-label="More actions" style="width:30px;height:30px">' + icon('more', 'sm') + '</button></div></td></tr>').join('') + '</tbody></table>';
      }
      fs.innerHTML = h;
    }
    async function open(path) {
      F.path = path; F.sel = null; F.filter = '';
      drawRoots(); drawTools();
      fs.innerHTML = '<div style="padding:12px">' + skRows(6) + '</div>';
      try { const r = await ctx.api('GET', '/v1/fs/list?path=' + q(path)); if (F.path !== path) return; F.entries = r.entries; drawList(); }
      catch (e) { failed(fs, e, () => open(path)); }
    }
    const full = (e) => join(F.path, e.name);
    const fileUrl = (e) => '/v1/fs/file?path=' + q(full(e));
    function download(e) { if (!e.dir) DC.startDownload(dev, fileUrl(e), e.name, e.size); }
    async function rename(e) {
      const n = await DC.promptSheet({ title: 'Rename', label: 'New name', value: e.name, action: 'Rename', selectBase: !e.dir }); if (!n || n === e.name) return;
      try { await ctx.api('POST', '/v1/fs/rename', { from: full(e), to: join(F.path, n) }); toast('Renamed to ' + n); open(F.path); } catch (x) { if (x.code !== 'cancelled') toast(x.message, 'bad'); }
    }
    async function del(e) {
      if (!(await DC.confirmSheet({ title: 'Delete “' + e.name + '”?', body: (e.dir ? 'The folder and everything in it will be deleted from ' : 'The file will be deleted from ') + esc(dev.name) + '. This can’t be undone.', action: 'Delete', danger: true, icon: 'trash' }))) return;
      try { await ctx.api('DELETE', '/v1/fs/file?path=' + q(full(e)), null, { reason: 'Deleting needs your password.' }); toast('Deleted ' + e.name); open(F.path); } catch (x) { if (x.code !== 'cancelled') toast(x.message, 'bad'); }
    }
    function activate(e) { if (e.dir) open(full(e)); else preview(e); }
    function menu(e, x, y) {
      DC.ctxMenu(x, y, [{ icon: e.dir ? 'folder' : 'eye', label: 'Open', run: () => activate(e) }].concat(e.dir ? [] : [{ icon: 'download', label: 'Download', run: () => download(e) }])
        .concat(['-', { icon: 'edit', label: 'Rename', run: () => rename(e) }, { icon: 'trash', label: 'Delete', danger: true, run: () => del(e) }]));
    }
    async function preview(e) {
      const [cls] = kindOf(e);
      const p = document.createElement('div'); p.className = 'preview'; p.setAttribute('role', 'dialog');
      p.innerHTML = '<div class="topbar scrolled"><button class="icon-btn" data-x aria-label="Close">' + icon('x') + '</button><div style="flex:1;min-width:0"><h1 style="font-size:1.05rem">' + esc(e.name) + '</h1><div class="sub num">' + fmt.bytes(e.size) + ' · ' + fmt.day(e.mtime) + ' ' + fmt.time(e.mtime) + '</div></div>' +
        '<button class="btn sm" data-dl>' + icon('download', 'sm') + 'Download</button></div><div class="body"><span class="spinner"></span></div>';
      document.body.appendChild(p);
      const body = p.querySelector('.body');
      const close = () => { document.removeEventListener('keydown', k, true); p.remove(); };
      const k = (ev) => { if (ev.key === 'Escape') { ev.stopPropagation(); close(); } };
      document.addEventListener('keydown', k, true);
      p.onclick = (ev) => { if (ev.target.closest('[data-x]')) close(); if (ev.target.closest('[data-dl]')) download(e); };
      if (cls === 'img') body.innerHTML = '<img alt="" src="' + esc(ctx.url(fileUrl(e))) + '">';
      else if (cls === 'vid') body.innerHTML = devcon.demo ? '<img alt="" src="' + esc(ctx.url('/v1/fs/thumb?path=' + q(full(e)) + '&size=1024')) + '">' : '<video controls autoplay playsinline src="' + esc(ctx.url(fileUrl(e))) + '"></video>';
      else if (cls === 'aud') body.innerHTML = '<audio controls src="' + esc(ctx.url(fileUrl(e))) + '"></audio>';
      else if (cls === 'pdf') body.innerHTML = devcon.demo ? '<div class="empty">' + icon('fileText') + '<b>PDF preview</b><p>On your devices the PDF opens right here.</p></div>' : '<iframe title="' + esc(e.name) + '" src="' + esc(ctx.url(fileUrl(e))) + '"></iframe>';
      else if (isText(e) && e.size < 2e6) {
        try { const r = await ctx.api('GET', fileUrl(e), null, { raw: true }); const t = typeof r === 'string' ? r : await r.text(); body.innerHTML = '<pre></pre>'; body.firstChild.textContent = t; }
        catch (x) { body.innerHTML = '<div class="empty">' + icon('alert') + '<p>' + esc(x.message) + '</p></div>'; }
      } else body.innerHTML = '<div class="empty">' + icon('file') + '<b>No preview for this file</b><p>Download it to open it on this device.</p><button class="btn primary" data-dl>' + icon('download', 'sm') + 'Download</button></div>';
    }
    async function uploadFiles(files) {
      for (const f of files) {
        const exists = F.entries.some((e) => e.name === f.name && !e.dir);
        if (exists) {
          if (!(await DC.confirmSheet({ title: 'Replace “' + f.name + '”?', body: 'A file with this name already exists in this folder on ' + esc(dev.name) + '.', action: 'Replace', danger: true }))) continue;
          try { await DC.stepUp(dev, 'Replacing a file needs your password.'); } catch (x) { continue; }
        }
        const t = DC.startUpload(dev, join(F.path, f.name), f, { overwrite: exists });
        const here = F.path; t.onDone = () => { if (F.path === here && el.isConnected) open(here); };
      }
    }
    el.onclick = (e) => {
      const b = e.target.closest('button');
      const r = e.target.closest('[data-root]'); if (r) return open(r.dataset.root);
      const c = e.target.closest('[data-crumb]'); if (c) return open(c.dataset.crumb);
      if (b && b.hasAttribute('data-up')) { const i = F.path.lastIndexOf(F.sep, F.path.length - 2); const root = rootOf(F.path); return open(i < root.path.length ? root.path : F.path.slice(0, i) || F.sep); }
      if (b && b.dataset.view) { F.view = b.dataset.view; save(); drawTools(); return drawList(); }
      if (b && b.dataset.sort) { if (F.sort === b.dataset.sort) F.asc = !F.asc; else { F.sort = b.dataset.sort; F.asc = F.sort === 'name'; } save(); drawTools(); return drawList(); }
      if (b && b.hasAttribute('data-sortmenu')) { const rc = b.getBoundingClientRect(); const set = (k) => () => { if (F.sort === k) F.asc = !F.asc; else { F.sort = k; F.asc = k === 'name'; } save(); drawTools(); drawList(); };
        return DC.ctxMenu(rc.left, rc.bottom + 4, [{ icon: 'fileText', label: 'Name', run: set('name') }, { icon: 'clock', label: 'Date modified', run: set('mtime') }, { icon: 'hdd', label: 'Size', run: set('size') }]); }
      if (b && b.hasAttribute('data-upload')) return pick.click();
      if (b && b.hasAttribute('data-mkdir')) return (async () => { const n = await DC.promptSheet({ title: 'New folder', label: 'Folder name', value: 'New folder', action: 'Create' }); if (!n) return; try { await ctx.api('POST', '/v1/fs/mkdir', { path: join(F.path, n) }); toast('Created ' + n); open(F.path); } catch (x) { toast(x.message, 'bad'); } })();
      if (b && b.dataset.dl) return download(list[+b.dataset.dl]);
      if (b && b.dataset.more) { const rc = b.getBoundingClientRect(); return menu(list[+b.dataset.more], rc.left - 150, rc.bottom + 4); }
      const row = e.target.closest('[data-i]');
      if (row) {
        const it = list[+row.dataset.i];
        const touch = matchMedia('(hover: none)').matches;
        if (touch || F.view === 'grid' && e.detail === 0) return activate(it);
        F.sel = it.name; fs.querySelectorAll('.sel').forEach((n) => n.classList.remove('sel')); row.classList.add('sel');
      }
    };
    el.ondblclick = (e) => { const row = e.target.closest('[data-i]'); if (row) activate(list[+row.dataset.i]); };
    el.onkeydown = (e) => {
      const row = e.target.closest('[data-i]'); if (!row) return;
      const it = list[+row.dataset.i];
      if (e.key === 'Enter') activate(it);
      else if (e.key === 'Delete') del(it);
      else if (e.key === 'F2') rename(it);
      else if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); const n = row[e.key === 'ArrowDown' ? 'nextElementSibling' : 'previousElementSibling']; if (n) n.focus(); }
      else if (e.key === 'Backspace') { e.preventDefault(); const up = el.querySelector('[data-up]'); if (up && !up.disabled) up.click(); }
    };
    el.oncontextmenu = (e) => { const row = e.target.closest('[data-i]'); if (!row) return; e.preventDefault(); menu(list[+row.dataset.i], e.clientX, e.clientY); };
    pick.onchange = () => { uploadFiles(Array.from(pick.files)); pick.value = ''; };
    // drag in
    let depth = 0;
    const hasFiles = (e) => e.dataTransfer && Array.from(e.dataTransfer.types || []).indexOf('Files') >= 0;
    el.addEventListener('dragenter', (e) => { if (!hasFiles(e)) return; e.preventDefault(); if (depth++ === 0) { fs.classList.add('drop'); const o = document.createElement('div'); o.className = 'fs-drop'; o.innerHTML = '<div style="display:grid;place-items:center;gap:8px">' + icon('upload', 'lg') + 'Drop to upload to ' + esc(F.path.split(F.sep).filter(Boolean).pop() || F.path) + '</div>'; fs.appendChild(o); } });
    el.addEventListener('dragover', (e) => { if (hasFiles(e)) { e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; } });
    const endDrag = () => { depth = 0; fs.classList.remove('drop'); const o = fs.querySelector('.fs-drop'); if (o) o.remove(); };
    el.addEventListener('dragleave', (e) => { if (hasFiles(e) && --depth <= 0) endDrag(); });
    el.addEventListener('drop', (e) => {
      if (!hasFiles(e)) return; e.preventDefault(); endDrag();
      const files = Array.from(e.dataTransfer.files).filter((f, i) => { const it = e.dataTransfer.items && e.dataTransfer.items[i]; const en = it && it.webkitGetAsEntry && it.webkitGetAsEntry(); return !(en && en.isDirectory); });
      if (files.length) uploadFiles(files); else toast('Folders can’t be uploaded yet. Drop the files inside instead.', 'bad');
    });
    // drag out
    el.addEventListener('dragstart', (e) => {
      const row = e.target.closest('[data-i]'); if (!row) return;
      const it = list[+row.dataset.i];
      if (devcon.bridge === 'webview2') { e.preventDefault(); devcon.call('files.dragOut', { id: dev.id, path: full(it), name: it.name, size: it.size, mime: it.mime }).catch((x) => toast(x.message, 'bad')); return; }
      try { e.dataTransfer.setData('DownloadURL', (it.mime || 'application/octet-stream') + ':' + it.name + ':' + new URL(ctx.url(fileUrl(it)), location.href).href); e.dataTransfer.setData('text/plain', it.name); e.dataTransfer.effectAllowed = 'copy'; } catch (x) { /* */ }
    });
    try {
      F.roots = await ctx.api('GET', '/v1/fs/roots');
      F.sep = F.roots[0] && F.roots[0].path.indexOf('\\') >= 0 ? '\\' : '/';
      await open(F.roots[0].path);
    } catch (e) { failed(fs, e, () => sections.files(ctx)); }
  };

  /* =================== Messages =================== */
  sections.messages = async function (ctx) {
    const { el, dev } = ctx;
    el.className = 'page flush view-in';
    const M = { threads: [], cur: null, msgs: [], filter: '' };
    ctx.setTop({ title: 'Messages', sub: esc(dev.name), back: ctx.back, actions: '<button class="btn sm" data-top="new">' + icon('plus', 'sm') + '<span>New</span></button>', onAction: (a) => a === 'new' && newMsg() });
    el.innerHTML = '<div class="split" id="split"><div class="list-col"><div style="padding:12px 0 0"><div class="search"><input class="input" id="th-q" placeholder="Search conversations" aria-label="Search conversations">' + icon('search', 'sm') + '</div></div><div class="list-scroll" id="threads">' + skRows(8) + '</div></div>' +
      '<div class="detail-col" id="chat"><div class="empty" style="margin:auto">' + icon('chat') + '<b>Pick a conversation</b><p>Texts are read from ' + esc(dev.name) + ' and sent from its SIM.</p></div></div></div>';
    const split = $('#split', el), tl = $('#threads', el), chat = $('#chat', el);
    const nameOf = (t) => t.name || t.address;
    function drawThreads() {
      const f = M.filter.toLowerCase();
      const l = M.threads.filter((t) => !f || nameOf(t).toLowerCase().includes(f) || (t.snippet || '').toLowerCase().includes(f));
      tl.innerHTML = l.length ? l.map((t) => '<button class="thread' + (t.unread ? ' unread' : '') + '" data-t="' + esc(t.id) + '"' + (M.cur && M.cur.id === t.id ? ' aria-current="true"' : '') + '>' + DC.avatar(t.name || '#') +
        '<div class="grow"><div class="top"><span class="nm">' + esc(nameOf(t)) + '</span><span class="tm">' + fmt.short(t.time) + '</span></div><div class="sn">' + esc(t.snippet || '') + '</div></div></button>').join('') : '<div class="empty" style="padding:40px 10px">' + icon('search') + '<p>No conversations match.</p></div>';
    }
    function bubbles() {
      let h = '', lastDay = '', prev = null;
      M.msgs.forEach((m) => {
        const d = fmt.day(m.time); if (d !== lastDay) { h += '<div class="chat-day">' + esc(d) + '</div>'; lastDay = d; prev = null; }
        const cont = prev && prev.type === m.type && m.time - prev.time < 180e3;
        h += '<div class="bubble ' + (m.type === 'out' ? 'out' : 'in') + (cont ? ' cont' : '') + (m._sending ? ' sending' : '') + '" style="animation-delay:0ms">' + esc(m.body).replace(/\n/g, '<br>') + '<span class="bt">' + fmt.time(m.time) + (m._sending ? ' · Sending' : '') + '</span></div>';
        prev = m;
      });
      return h;
    }
    function drawChat() {
      const t = M.cur;
      chat.innerHTML = '<div class="chat-head"><button class="icon-btn" data-back aria-label="Back to conversations">' + icon('chevL') + '</button>' + DC.avatar(t.name || '#', 'sm') + '<div class="grow"><b>' + esc(nameOf(t)) + '</b><div class="s mono">' + esc(t.address) + '</div></div>' +
        ((dev.capabilities || []).indexOf('calls') >= 0 && t.name ? '<button class="icon-btn" data-call aria-label="Call">' + icon('phone') + '</button>' : '') + '</div>' +
        '<div class="chat-scroll" id="cs">' + bubbles() + '</div><form class="composer"><textarea id="msg-in" rows="1" placeholder="Text from ' + esc(dev.name) + '" aria-label="Message"></textarea><button class="send" aria-label="Send" disabled>' + icon('send') + '</button></form>';
      const cs = $('#cs', chat); cs.scrollTop = cs.scrollHeight;
      const ta = $('#msg-in', chat), send = chat.querySelector('.send');
      const backBtn = chat.querySelector('[data-back]'); backBtn.style.display = DC.narrowMq.matches || innerWidth <= 860 ? '' : 'none';
      ta.oninput = () => { ta.style.height = 'auto'; ta.style.height = Math.min(140, ta.scrollHeight) + 'px'; send.disabled = !ta.value.trim(); };
      ta.onkeydown = (e) => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); chat.querySelector('form').requestSubmit(); } };
      chat.querySelector('form').onsubmit = async (e) => {
        e.preventDefault(); const text = ta.value.trim(); if (!text) return;
        const m = { type: 'out', body: text, time: Date.now(), _sending: true }; M.msgs.push(m);
        ta.value = ''; ta.oninput(); $('#cs', chat).innerHTML = bubbles(); $('#cs', chat).scrollTop = 1e9;
        try { await ctx.api('POST', '/v1/sms/send', { to: t.address, text }, { reason: 'Sending a text needs your password.' }); m._sending = false; t.snippet = text; t.time = m.time; drawThreads(); }
        catch (x) { M.msgs = M.msgs.filter((y) => y !== m); ta.value = text; ta.oninput(); if (x.code !== 'cancelled') toast('Not sent: ' + x.message, 'bad'); }
        if (M.cur === t) { $('#cs', chat).innerHTML = bubbles(); $('#cs', chat).scrollTop = 1e9; }
      };
      if (!DC.narrowMq.matches) setTimeout(() => ta.focus(), 50);
    }
    async function openThread(t) {
      M.cur = t; t.unread = 0; split.classList.add('show-detail'); drawThreads();
      chat.innerHTML = '<div style="padding:24px">' + skRows(5) + '</div>';
      try { M.msgs = t.id ? (await ctx.api('GET', '/v1/sms/threads/' + q(t.id) + '?limit=100')).slice().sort((a, b) => a.time - b.time) : []; if (M.cur === t) drawChat(); }
      catch (e) { failed(chat, e, () => openThread(t)); }
    }
    async function newMsg() {
      const to = await DC.promptSheet({ title: 'New message', label: 'Phone number', value: '+49 ', action: 'Start' }); if (!to) return;
      const ex = M.threads.find((t) => t.address.replace(/\s/g, '') === to.replace(/\s/g, ''));
      openThread(ex || { id: null, address: to, name: null, snippet: '', time: Date.now() });
    }
    el.onclick = (e) => {
      const t = e.target.closest('[data-t]'); if (t) return openThread(M.threads.find((x) => x.id === t.dataset.t));
      if (e.target.closest('[data-back]')) { split.classList.remove('show-detail'); M.cur = null; drawThreads(); }
      if (e.target.closest('[data-call]')) dial(ctx, M.cur.address, nameOf(M.cur));
    };
    $('#th-q', el).oninput = (e) => { M.filter = e.target.value; drawThreads(); };
    const load = async () => { try { M.threads = await ctx.api('GET', '/v1/sms/threads'); drawThreads(); } catch (e) { failed(tl, e, load); } };
    await load();
    const off = DC.liveFor(dev).on('sms', async (d) => {
      if (!d || d.event !== 'received') return;
      const m = d.message;
      if (M.cur && (M.cur.id === m.threadId)) { M.msgs.push(m); const cs = $('#cs', chat); if (cs) { cs.innerHTML = bubbles(); cs.scrollTop = 1e9; } }
      try { M.threads = await ctx.api('GET', '/v1/sms/threads'); if (M.cur) { const c = M.threads.find((x) => x.id === M.cur.id); if (c) { c.unread = 0; M.cur = Object.assign(M.cur, c); } } drawThreads(); } catch (x) { /* */ }
    });
    ctx.onCleanup(off);
  };

  async function dial(ctx, number, name) {
    try { await ctx.api('POST', '/v1/calls/dial', { number }, { reason: 'Starting a call on ' + ctx.dev.name + ' needs your password.' }); toast('Calling ' + (name || number) + ' on ' + ctx.dev.name); }
    catch (x) { if (x.code !== 'cancelled') toast(x.message, 'bad'); }
  }

  /* =================== Contacts =================== */
  sections.contacts = async function (ctx) {
    const { el, dev } = ctx;
    el.className = 'page flush view-in';
    const C = { all: [], filter: '', cur: null };
    const canCall = (dev.capabilities || []).indexOf('calls') >= 0, canText = (dev.capabilities || []).indexOf('sms') >= 0;
    el.innerHTML = '<div class="split" id="split"><div class="list-col"><div style="padding:12px 0 0"><div class="search"><input class="input" id="ct-q" placeholder="Search name or number" aria-label="Search contacts">' + icon('search', 'sm') + '</div></div><div class="list-scroll" id="cl">' + skRows(10) + '</div></div>' +
      '<div class="detail-col" id="cd"><div class="empty" style="margin:auto">' + icon('user') + '<b>Pick a contact</b><p>Tap a number to call it from ' + esc(dev.name) + '.</p></div></div></div>';
    const split = $('#split', el), cl = $('#cl', el), cd = $('#cd', el);
    function drawList() {
      const f = C.filter.toLowerCase().replace(/\s/g, '');
      const l = C.all.filter((c) => !f || c.name.toLowerCase().replace(/\s/g, '').includes(f) || c.phones.some((p) => (p.number || p).replace(/\s/g, '').includes(f)));
      let h = '', letter = '';
      l.forEach((c) => {
        const L = (c.name[0] || '#').toUpperCase(); if (L !== letter) { h += '<div class="letter">' + esc(L) + '</div>'; letter = L; }
        h += '<button class="thread" data-c="' + esc(c.id) + '"' + (C.cur === c ? ' aria-current="true"' : '') + '>' + DC.avatar(c.name, 'sm') + '<div class="grow"><div class="nm" style="font-weight:550">' + esc(c.name) + '</div></div></button>';
      });
      cl.innerHTML = h || '<div class="empty" style="padding:40px 10px">' + icon('search') + '<p>No contacts match.</p></div>';
    }
    function drawDetail() {
      const c = C.cur;
      cd.innerHTML = '<div class="chat-head" style="border:0;background:transparent"><button class="icon-btn" data-back aria-label="Back">' + icon('chevL') + '</button></div><div class="contact-detail">' + DC.avatar(c.name, 'lg') + '<h2>' + esc(c.name) + '</h2>' +
        '<div class="panel rows" style="padding:4px 16px">' + c.phones.map((p) => { const n = p.number || p; return '<div class="row-item"><span class="ic">' + icon('phone', 'sm') + '</span><div class="grow"><div class="t mono">' + esc(n) + '</div><div class="s">' + esc(p.type || 'phone') + '</div></div>' +
          (canText ? '<button class="icon-btn" data-text="' + esc(n) + '" aria-label="Text">' + icon('chat', 'sm') + '</button>' : '') + (canCall ? '<button class="btn sm primary" data-dial="' + esc(n) + '">' + icon('phone', 'sm') + 'Call</button>' : '') + '</div>'; }).join('') +
        (c.emails || []).map((m) => '<div class="row-item"><span class="ic">' + icon('mail', 'sm') + '</span><div class="grow"><div class="t">' + esc(m) + '</div><div class="s">email</div></div></div>').join('') + '</div></div>';
      cd.querySelector('[data-back]').style.display = innerWidth <= 860 ? '' : 'none';
    }
    el.onclick = (e) => {
      const c = e.target.closest('[data-c]'); if (c) { C.cur = C.all.find((x) => x.id === c.dataset.c); split.classList.add('show-detail'); drawList(); return drawDetail(); }
      if (e.target.closest('[data-back]')) { split.classList.remove('show-detail'); C.cur = null; drawList(); }
      const d = e.target.closest('[data-dial]'); if (d) dial(ctx, d.dataset.dial, C.cur && C.cur.name);
      const t = e.target.closest('[data-text]'); if (t) DC.go({ section: 'messages' });
    };
    $('#ct-q', el).oninput = (e) => { C.filter = e.target.value; drawList(); };
    const load = async () => { try { C.all = (await ctx.api('GET', '/v1/contacts')).sort((a, b) => a.name.localeCompare(b.name)); drawList(); } catch (e) { failed(cl, e, load); } };
    await load();
  };

  /* =================== Calls =================== */
  sections.calls = async function (ctx) {
    const { el } = ctx;
    let all = [], mode = 'all';
    el.innerHTML = '<div class="toolbar"><div class="seg" role="group" aria-label="Filter"><button data-m="all" aria-pressed="true">All</button><button data-m="missed" aria-pressed="false">Missed</button></div></div><div class="panel call-list" id="calls">' + skRows(10) + '</div>';
    const box = $('#calls', el);
    const typeLabel = { in: 'Incoming', out: 'Outgoing', missed: 'Missed', rejected: 'Declined' };
    const typeIcon = { in: 'callIn', out: 'callOut', missed: 'callMissed', rejected: 'callMissed' };
    function draw() {
      const l = all.filter((c) => mode === 'all' || c.type === 'missed' || c.type === 'rejected');
      let h = '', day = '';
      l.forEach((c) => {
        const d = fmt.day(c.time); if (d !== day) { h += '<div class="group-h">' + esc(d) + '</div>'; day = d; }
        h += '<div class="row-item ' + c.type + '"><span class="call-ic ' + c.type + '">' + icon(typeIcon[c.type] || 'phone', 'sm') + '</span><div class="grow"><div class="t">' + esc(c.name || c.number) + '</div><div class="s">' + typeLabel[c.type] + (c.duration ? ' · ' + fmt.dur(c.duration * 1000) : '') + (c.name ? ' · <span class="mono">' + esc(c.number) + '</span>' : '') + '</div></div>' +
          '<span class="muted num" style="font-size:var(--fs-sm)">' + fmt.time(c.time) + '</span><button class="icon-btn" data-dial="' + esc(c.number) + '" data-name="' + esc(c.name || '') + '" aria-label="Call back">' + icon('phone', 'sm') + '</button></div>';
      });
      box.innerHTML = h || '<div class="empty">' + icon('phone') + '<b>No calls</b></div>';
    }
    el.onclick = (e) => {
      const m = e.target.closest('[data-m]'); if (m) { mode = m.dataset.m; el.querySelectorAll('[data-m]').forEach((b) => b.setAttribute('aria-pressed', b === m)); return draw(); }
      const d = e.target.closest('[data-dial]'); if (d) dial(ctx, d.dataset.dial, d.dataset.name);
    };
    const load = async () => { try { all = await ctx.api('GET', '/v1/calls?limit=200'); draw(); } catch (e) { failed(box, e, load); } };
    await load();
  };

  /* =================== Notifications =================== */
  sections.notifications = async function (ctx) {
    const { el, dev } = ctx;
    let items = [];
    const appMeta = (n) => { const h = DC.hueOf(n.app || n.appName || ''); return '<span class="app-ic" style="background:hsl(' + h + ' 55% 48%)">' + esc((n.appName || n.app || '?')[0].toUpperCase()) + '</span>'; };
    el.innerHTML = '<div class="toolbar"><span class="live"><i></i>Live from ' + esc(dev.name) + '</span><span class="spacer"></span><button class="btn sm" data-all>Dismiss all</button></div><div class="notif-list" id="nl">' +
      [1, 2, 3, 4].map(() => '<div class="notif"><span class="sk" style="width:40px;height:40px;border-radius:12px"></span><div><div class="sk sk-line" style="width:30%"></div><div class="sk sk-line" style="width:70%"></div></div><span></span></div>').join('') + '</div>';
    const nl = $('#nl', el);
    const card = (n, isNew) => '<div class="notif' + (isNew ? ' new' : '') + '" data-k="' + esc(n.key) + '">' + appMeta(n) + '<div style="min-width:0"><div class="hd"><b>' + esc(n.appName || n.app) + '</b><span>' + fmt.ago(n.time) + '</span></div><div class="ti">' + esc(n.title) + '</div><div class="tx">' + esc(n.text) + '</div></div>' +
      '<button class="icon-btn" data-dismiss="' + esc(n.key) + '" aria-label="Dismiss">' + icon('x', 'sm') + '</button></div>';
    const draw = () => { nl.innerHTML = items.length ? items.map((n) => card(n)).join('') : '<div class="empty">' + icon('bell') + '<b>All clear</b><p>New notifications from ' + esc(dev.name) + ' appear here as they arrive.</p></div>'; };
    async function dismiss(key) {
      const node = nl.querySelector('[data-k="' + CSS.escape(key) + '"]');
      if (node) { node.style.maxHeight = node.offsetHeight + 'px'; node.classList.add('gone'); }
      try { await ctx.api('POST', '/v1/notifications/' + q(key) + '/dismiss', {}); } catch (x) { toast(x.message, 'bad'); }
      items = items.filter((n) => n.key !== key);
      setTimeout(() => { if (node) node.remove(); if (!items.length) draw(); }, 300);
    }
    el.onclick = (e) => {
      const d = e.target.closest('[data-dismiss]'); if (d) return dismiss(d.dataset.dismiss);
      if (e.target.closest('[data-all]')) items.slice().forEach((n, i) => setTimeout(() => dismiss(n.key), i * 60));
    };
    const load = async () => { try { items = (await ctx.api('GET', '/v1/notifications')).sort((a, b) => b.time - a.time); draw(); } catch (e) { failed(nl, e, load); } };
    await load();
    const off = DC.liveFor(dev).on('notifications', (d) => {
      if (!d) return;
      if (d.event === 'posted') { items = items.filter((n) => n.key !== d.item.key); items.unshift(d.item); if (items.length === 1) nl.innerHTML = ''; nl.insertAdjacentHTML('afterbegin', card(d.item, true)); }
      if (d.event === 'removed') { const k = d.item && d.item.key; items = items.filter((n) => n.key !== k); const node = k && nl.querySelector('[data-k="' + CSS.escape(k) + '"]'); if (node) node.remove(); }
    });
    ctx.onCleanup(off);
  };

  /* =================== Location =================== */
  sections.location = async function (ctx) {
    const { el, dev } = ctx;
    const DAY = 86400e3;
    const today0 = new Date(); today0.setHours(0, 0, 0, 0);
    const L = { day: today0.getTime(), pts: [], cur: null, view: null, tiles: false };
    try { L.tiles = localStorage.getItem('devcon.osm') === '1'; } catch (e) { /* */ }
    el.innerHTML = '<div class="loc"><div><div class="map" id="map"><canvas></canvas><div class="map-ctl"><button class="icon-btn" data-z="1" aria-label="Zoom in">' + icon('zoomIn', 'sm') + '</button><button class="icon-btn" data-z="-1" aria-label="Zoom out">' + icon('zoomOut', 'sm') + '</button><button class="icon-btn" data-fit aria-label="Show all">' + icon('target', 'sm') + '</button><button class="icon-btn" data-tiles aria-pressed="' + L.tiles + '" aria-label="OpenStreetMap background" title="OpenStreetMap background (loads tiles from the internet)">' + icon('layers', 'sm') + '</button></div>' +
      '<div class="map-foot"><span class="scale num" id="scale"></span><span class="scale" id="attr" hidden>© OpenStreetMap contributors</span></div></div></div>' +
      '<div class="panel loc-card" id="lc"><div class="sk sk-line" style="width:50%;height:18px"></div><div class="sk sk-line"></div><div class="sk sk-line" style="width:70%"></div></div></div>';
    const map = $('#map', el), cv = map.querySelector('canvas'), g = cv.getContext('2d'), lc = $('#lc', el);
    const proj = (lat, lon) => { const s = Math.sin((lat * Math.PI) / 180); return [(lon + 180) / 360, 0.5 - Math.log((1 + s) / (1 - s)) / (4 * Math.PI)]; };
    const unproj = (x, y) => [(Math.atan(Math.sinh(Math.PI * (1 - 2 * y))) * 180) / Math.PI, x * 360 - 180];
    const tileCache = new Map();
    function fit() {
      const all = L.pts.concat(L.cur ? [L.cur] : []); if (!all.length) return;
      const xy = all.map((p) => proj(p.lat, p.lon));
      const xs = xy.map((p) => p[0]), ys = xy.map((p) => p[1]);
      const minx = Math.min(...xs), maxx = Math.max(...xs), miny = Math.min(...ys), maxy = Math.max(...ys);
      const w = cv.clientWidth, h = cv.clientHeight;
      const span = Math.max(maxx - minx, (maxy - miny) * (w / h), 0.00002);
      L.view = { cx: (minx + maxx) / 2, cy: (miny + maxy) / 2, scale: (w * 0.8) / span };
    }
    function css(v) { return getComputedStyle(el).getPropertyValue(v).trim(); }
    function draw() {
      const dpr = window.devicePixelRatio || 1, w = cv.clientWidth, h = cv.clientHeight;
      if (!w) return;
      if (cv.width !== Math.round(w * dpr)) { cv.width = Math.round(w * dpr); cv.height = Math.round(h * dpr); }
      g.setTransform(dpr, 0, 0, dpr, 0, 0);
      if (!L.view) fit(); if (!L.view) return;
      const V = L.view;
      const toS = (x, y) => [(x - V.cx) * V.scale + w / 2, (y - V.cy) * V.scale + h / 2];
      g.fillStyle = css('--map-land'); g.fillRect(0, 0, w, h);
      if (L.tiles) {
        const z = Math.max(0, Math.min(19, Math.round(Math.log2(V.scale / 256))));
        const n = 2 ** z, ts = V.scale / n;
        const x0 = Math.floor((V.cx - w / 2 / V.scale) * n), x1 = Math.floor((V.cx + w / 2 / V.scale) * n), y0 = Math.floor((V.cy - h / 2 / V.scale) * n), y1 = Math.floor((V.cy + h / 2 / V.scale) * n);
        for (let tx = x0; tx <= x1; tx++) for (let ty = y0; ty <= y1; ty++) {
          if (ty < 0 || ty >= n) continue;
          const key = z + '/' + ((tx % n) + n) % n + '/' + ty;
          let im = tileCache.get(key);
          if (!im) { im = new Image(); im.onload = () => requestAnimationFrame(draw); im.src = 'https://tile.openstreetmap.org/' + key + '.png'; tileCache.set(key, im); }
          const [sx, sy] = toS(tx / n, ty / n);
          if (im.complete && im.naturalWidth) g.drawImage(im, sx, sy, ts + 0.5, ts + 0.5);
        }
        if (isDarkTheme()) { g.fillStyle = 'rgba(10,14,22,.45)'; g.fillRect(0, 0, w, h); }
      } else {
        // graticule with nice steps
        const [latT, lonL] = unproj(V.cx - w / 2 / V.scale, V.cy - h / 2 / V.scale), [latB, lonR] = unproj(V.cx + w / 2 / V.scale, V.cy + h / 2 / V.scale);
        const nice = (span) => { const raw = span / 6; const p = 10 ** Math.floor(Math.log10(raw)); return [1, 2, 5, 10].map((m) => m * p).find((s) => s >= raw); };
        const sLon = nice(lonR - lonL), sLat = nice(latT - latB);
        g.strokeStyle = css('--map-grid'); g.lineWidth = 1; g.fillStyle = css('--ink-3'); g.font = '10.5px ' + css('--mono');
        const dec = (s) => Math.max(0, -Math.floor(Math.log10(s)));
        for (let lo = Math.ceil(lonL / sLon) * sLon; lo <= lonR; lo += sLon) { const [x] = toS(proj(0, lo)[0], 0); g.beginPath(); g.moveTo(x, 0); g.lineTo(x, h); g.stroke(); g.fillText(lo.toFixed(dec(sLon)) + '°E', x + 4, h - 34); }
        for (let la = Math.ceil(latB / sLat) * sLat; la <= latT; la += sLat) { const [, y] = toS(0, proj(la, 0)[1]); g.beginPath(); g.moveTo(0, y); g.lineTo(w, y); g.stroke(); g.fillText(la.toFixed(dec(sLat)) + '°N', 6, y - 4); }
      }
      // path
      const acc = css('--accent');
      if (L.pts.length) {
        g.lineJoin = 'round'; g.lineCap = 'round';
        g.strokeStyle = acc; g.globalAlpha = 0.85; g.lineWidth = 3; g.beginPath();
        L.pts.forEach((p, i) => { const [x, y] = toS(...proj(p.lat, p.lon)); i ? g.lineTo(x, y) : g.moveTo(x, y); }); g.stroke(); g.globalAlpha = 1;
        stays().forEach((s) => { const [x, y] = toS(...proj(s.lat, s.lon)); g.fillStyle = css('--surface'); g.beginPath(); g.arc(x, y, 6, 0, 7); g.fill(); g.strokeStyle = acc; g.lineWidth = 2.5; g.stroke(); });
      }
      if (L.cur && L.day === today0.getTime()) {
        const [x, y] = toS(...proj(L.cur.lat, L.cur.lon));
        const mPerPx = (40075016 * Math.cos((L.cur.lat * Math.PI) / 180)) / V.scale;
        const r = Math.max(10, (L.cur.acc || 10) / mPerPx);
        g.fillStyle = acc; g.globalAlpha = 0.14; g.beginPath(); g.arc(x, y, r, 0, 7); g.fill(); g.globalAlpha = 1;
        g.fillStyle = '#fff'; g.beginPath(); g.arc(x, y, 9, 0, 7); g.fill(); g.fillStyle = acc; g.beginPath(); g.arc(x, y, 6.5, 0, 7); g.fill();
      }
      // scale bar
      const lat = unproj(V.cx, V.cy)[0], mpp = (40075016 * Math.cos((lat * Math.PI) / 180)) / V.scale;
      const target = mpp * 90; const p10 = 10 ** Math.floor(Math.log10(target)); const nice = [1, 2, 5].map((m) => m * p10).filter((v) => v <= target).pop() || p10;
      $('#scale', el).textContent = (nice >= 1000 ? nice / 1000 + ' km' : nice + ' m') + ' ≈ ' + Math.round(nice / mpp) + ' px';
      $('#attr', el).hidden = !L.tiles;
    }
    function isDarkTheme() { const t = document.documentElement.getAttribute('data-theme'); return t ? t === 'dark' : matchMedia('(prefers-color-scheme: dark)').matches; }
    const dist = (a, b) => { const R = 6371e3, r = Math.PI / 180; const x = (b.lon - a.lon) * r * Math.cos(((a.lat + b.lat) / 2) * r), y = (b.lat - a.lat) * r; return Math.sqrt(x * x + y * y) * R; };
    let stayCache = null;
    function stays() {
      if (stayCache) return stayCache;
      const out = []; let cur = null;
      L.pts.forEach((p) => {
        if (cur && dist(cur, p) < 200) { cur.end = p.time; cur.n++; }
        else { if (cur && cur.end - cur.start >= 20 * 60e3) out.push(cur); cur = { lat: p.lat, lon: p.lon, start: p.time, end: p.time, n: 1 }; }
      });
      if (cur && cur.end - cur.start >= 20 * 60e3) out.push(cur);
      return (stayCache = out);
    }
    function drawCard() {
      const days = Array.from({ length: 8 }, (_, i) => today0.getTime() - (7 - i) * DAY);
      const c = L.cur;
      const st = stays();
      const placeName = (s) => (devcon.demo && window.Demo.placeName(s.lat, s.lon)) || s.lat.toFixed(4) + ', ' + s.lon.toFixed(4);
      lc.innerHTML = (c ? '<div class="label muted" style="font-size:var(--fs-sm);display:flex;gap:6px;align-items:center">' + icon('pin', 'sm') + 'Now · ' + fmt.ago(c.time) + '</div><div class="coord" style="margin:6px 0 2px">' + c.lat.toFixed(5) + ', ' + c.lon.toFixed(5) + '</div>' +
        '<div class="muted" style="font-size:var(--fs-sm)">Accurate to ' + Math.round(c.acc || 0) + ' m · ' + esc(c.provider || 'gps') + '</div>' +
        '<div style="display:flex;gap:8px;margin:14px 0 18px;flex-wrap:wrap"><a class="btn sm primary" target="_blank" rel="noopener" href="https://www.openstreetmap.org/?mlat=' + c.lat + '&mlon=' + c.lon + '#map=16/' + c.lat + '/' + c.lon + '">' + icon('external', 'sm') + 'Open in Maps</a><button class="btn sm" data-copy>' + icon('clipboard', 'sm') + 'Copy</button><button class="btn sm" data-locref>' + icon('refresh', 'sm') + 'Update</button></div>' : '') +
        '<div class="h3" style="margin-bottom:10px">History</div><div class="days">' + days.map((d) => { const dt = new Date(d); return '<button data-day="' + d + '" aria-pressed="' + (d === L.day) + '"><span>' + dt.toLocaleDateString([], { weekday: 'short' }) + '</span><b class="num">' + dt.getDate() + '</b></button>'; }).join('') + '</div>' +
        '<div class="timeline">' + (st.length ? st.map((s, i) => '<button class="tl-item stay" data-stay="' + i + '"><b>' + esc(placeName(s)) + '</b><span class="num">' + fmt.time(s.start) + ' – ' + fmt.time(s.end) + ' · ' + fmt.dur(s.end - s.start).replace(/:\d\d$/, ' h') + '</span></button>').join('') : '<div class="muted" style="font-size:var(--fs-sm)">No places recorded this day.</div>') + '</div>' +
        '<p class="muted" style="font-size:var(--fs-xs);margin:12px 0 0">History stays on ' + esc(dev.name) + ' for 90 days.</p>';
    }
    async function loadDay() {
      stayCache = null;
      try { L.pts = await ctx.api('GET', '/v1/location/history?from=' + L.day + '&to=' + (L.day + DAY)); } catch (e) { L.pts = []; }
      L.view = null; draw(); drawCard();
    }
    // interaction
    let drag = null; const pointers = new Map();
    map.addEventListener('pointerdown', (e) => { if (e.target.closest('button')) return; map.setPointerCapture(e.pointerId); pointers.set(e.pointerId, [e.clientX, e.clientY]); drag = { x: e.clientX, y: e.clientY }; map.style.cursor = 'grabbing'; });
    map.addEventListener('pointermove', (e) => {
      if (!pointers.has(e.pointerId) || !L.view) return;
      const prev = pointers.get(e.pointerId); pointers.set(e.pointerId, [e.clientX, e.clientY]);
      if (pointers.size === 2) { const [a, b] = [...pointers.values()]; const d1 = Math.hypot(a[0] - b[0], a[1] - b[1]); const other = [...pointers.entries()].find(([k]) => k !== e.pointerId)[1]; const d0 = Math.hypot(prev[0] - other[0], prev[1] - other[1]); if (d0) L.view.scale *= d1 / d0; }
      else { L.view.cx -= (e.clientX - prev[0]) / L.view.scale; L.view.cy -= (e.clientY - prev[1]) / L.view.scale; }
      requestAnimationFrame(draw);
    });
    const up = (e) => { pointers.delete(e.pointerId); if (!pointers.size) { drag = null; map.style.cursor = ''; } };
    map.addEventListener('pointerup', up); map.addEventListener('pointercancel', up);
    map.addEventListener('wheel', (e) => {
      e.preventDefault(); if (!L.view) return;
      const r = cv.getBoundingClientRect(), mx = e.clientX - r.left - r.width / 2, my = e.clientY - r.top - r.height / 2;
      const k = Math.exp(-e.deltaY * (e.ctrlKey ? 0.01 : 0.0018));
      L.view.cx += mx / L.view.scale - mx / (L.view.scale * k); L.view.cy += my / L.view.scale - my / (L.view.scale * k); L.view.scale *= k;
      requestAnimationFrame(draw);
    }, { passive: false });
    el.onclick = (e) => {
      const b = e.target.closest('button'); if (!b) return;
      if (b.dataset.z) { L.view.scale *= b.dataset.z === '1' ? 1.6 : 1 / 1.6; draw(); }
      if (b.hasAttribute('data-fit')) { L.view = null; draw(); }
      if (b.hasAttribute('data-tiles')) { L.tiles = !L.tiles; b.setAttribute('aria-pressed', L.tiles); try { localStorage.setItem('devcon.osm', L.tiles ? '1' : '0'); } catch (x) { /* */ } draw(); }
      if (b.dataset.day) { L.day = +b.dataset.day; loadDay(); }
      if (b.dataset.stay) { const s = stays()[+b.dataset.stay]; const [x, y] = proj(s.lat, s.lon); L.view.cx = x; L.view.cy = y; L.view.scale = Math.max(L.view.scale, 2 ** 24); draw(); }
      if (b.hasAttribute('data-copy')) { const t = L.cur.lat.toFixed(6) + ', ' + L.cur.lon.toFixed(6); (navigator.clipboard ? navigator.clipboard.writeText(t) : Promise.reject()).then(() => toast('Copied ' + t)).catch(() => toast(t)); }
      if (b.hasAttribute('data-locref')) loadCur().then(() => { draw(); drawCard(); });
    };
    const ro = new ResizeObserver(() => requestAnimationFrame(draw)); ro.observe(map);
    const mq = matchMedia('(prefers-color-scheme: dark)'); const re = () => draw(); mq.addEventListener('change', re);
    const mo = new MutationObserver(re); mo.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] });
    ctx.onCleanup(() => { ro.disconnect(); mq.removeEventListener('change', re); mo.disconnect(); });
    async function loadCur() { try { L.cur = await ctx.api('GET', '/v1/location'); } catch (e) { L.cur = null; } }
    await loadCur();
    await loadDay();
  };

  /* =================== Apps =================== */
  sections.apps = async function (ctx) {
    const { el, dev } = ctx;
    let all = [], f = '', sys = false;
    el.innerHTML = '<div class="toolbar"><div class="search" style="flex:1 1 240px;max-width:360px"><input class="input" id="ap-q" placeholder="Search apps" aria-label="Search apps">' + icon('search', 'sm') + '</div><span class="spacer"></span><label style="display:flex;gap:10px;align-items:center;font-size:var(--fs-sm)">System apps<span class="switch"><input type="checkbox" id="ap-sys"><span></span></span></label></div><div class="apps-grid" id="ag">' +
      Array.from({ length: 12 }, () => '<div class="app"><span class="sk" style="width:56px;height:56px;border-radius:15px"></span><span class="sk sk-line" style="width:70%"></span></div>').join('') + '</div>';
    const ag = $('#ag', el);
    function draw() {
      const l = all.filter((a) => (sys || !a.system) && (!f || a.name.toLowerCase().includes(f.toLowerCase())));
      const win = (dev.capabilities || []).includes('screen');
      ag.innerHTML = l.length ? l.map((a) => '<div class="app-cell"><button class="app" data-app="' + esc(a.id) + '" title="' + esc(a.name + ' ' + a.version) + '"><img alt="" loading="lazy" src="' + esc(ctx.url('/v1/apps/' + q(a.id) + '/icon')) + '"><span class="n">' + esc(a.name) + '</span><span class="z num">' + fmt.bytes(a.size) + '</span></button>' +
        (win ? '<button class="icon-btn app-win" data-win="' + esc(a.id) + '" aria-label="Open ' + esc(a.name) + ' in a new window" title="Open in new window">' + icon('external', 'sm') + '</button>' : '') + '</div>').join('') : '<div class="empty" style="grid-column:1/-1">' + icon('grid') + '<b>No apps match</b></div>';
    }
    $('#ap-q', el).oninput = (e) => { f = e.target.value; draw(); };
    $('#ap-sys', el).onchange = (e) => { sys = e.target.checked; draw(); };
    el.onclick = async (e) => {
      const w = e.target.closest('[data-win]');
      if (w) { const wa = all.find((x) => x.id === w.dataset.win); if (wa && DC.openAppWindow) DC.openAppWindow(dev, { id: wa.id, name: wa.name }); return; }
      const a = e.target.closest('[data-app]'); if (!a) return;
      const app = all.find((x) => x.id === a.dataset.app);
      try { await ctx.api('POST', '/v1/apps/' + q(app.id) + '/open', {}); toast('Opened ' + app.name + ' on ' + dev.name); if ((dev.capabilities || []).includes('screen')) DC.go({ section: 'screen' }); } catch (x) { if (x.code !== 'cancelled') toast(x.message, 'bad'); }
    };
    const load = async () => { try { all = (await ctx.api('GET', '/v1/apps')).sort((a, b) => a.name.localeCompare(b.name)); draw(); } catch (e) { failed(ag, e, load); } };
    await load();
  };
})();
