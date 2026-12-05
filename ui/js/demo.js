/* Demo backend: used only when no native shell bridge is present (plain browser preview).
 * It mimics the shell methods and the peer HTTP API with realistic, generated data.
 * Demo connection password: devcon123
 */
(function () {
  const NOW = Date.now();
  const MIN = 60e3, HOUR = 3600e3, DAY = 86400e3;
  const PASSWORD = 'devcon123';
  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
  const jitter = (a, b) => sleep(a + Math.random() * (b - a));
  function rng(seed) { let s = 0; for (const c of String(seed)) s = (s * 31 + c.charCodeAt(0)) >>> 0; s = s || 1; return () => ((s = (s * 1664525 + 1013904223) >>> 0) / 4294967296); }
  const pick = (r, a) => a[Math.floor(r() * a.length)];
  const err = (code, message, status, extra) => Object.assign(new window.DevConError(code, message, status, Object.assign({ code, error: message }, extra || {})), {});
  const svgUri = (s) => 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(s);

  /* ---------- generated imagery ---------- */
  const sceneCache = new Map();
  function scene(seed, w, h) {
    const key = seed + ':' + w + 'x' + h;
    if (sceneCache.has(key)) return sceneCache.get(key);
    const r = rng(seed);
    const kind = Math.floor(r() * 5);
    const H = Math.floor(r() * 360);
    const hsl = (hh, s, l) => 'hsl(' + ((hh % 360) + 360) % 360 + ' ' + s + '% ' + l + '%)';
    let body = '';
    const hill = (y, amp, col, n) => {
      let d = 'M0 ' + h + ' L0 ' + y;
      const seg = n || 5;
      for (let i = 1; i <= seg; i++) { const x = (w / seg) * i; d += ' Q' + (x - w / seg / 2) + ' ' + (y - amp * (0.4 + r())) + ' ' + x + ' ' + (y + amp * (r() - 0.5) * 0.6); }
      return '<path d="' + d + ' L' + w + ' ' + h + 'Z" fill="' + col + '"/>';
    };
    if (kind === 0 || kind === 3) { // mountains / hills at dusk or day
      const sky1 = kind === 0 ? hsl(H + 20, 70, 62) : hsl(205, 65, 70), sky2 = kind === 0 ? hsl(H - 30, 60, 30) : hsl(200, 70, 88);
      body += '<defs><linearGradient id="g" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="' + sky2 + '"/><stop offset="1" stop-color="' + sky1 + '"/></linearGradient></defs><rect width="100%" height="100%" fill="url(#g)"/>';
      body += '<circle cx="' + (w * (0.2 + r() * 0.6)) + '" cy="' + (h * (0.25 + r() * 0.2)) + '" r="' + (Math.min(w, h) * 0.09) + '" fill="' + (kind === 0 ? hsl(H + 40, 90, 80) : '#fffbe8') + '" opacity=".9"/>';
      const base = kind === 0 ? H - 40 : 110 + r() * 40;
      body += hill(h * 0.55, h * 0.25, hsl(base, kind === 0 ? 25 : 30, kind === 0 ? 38 : 55), 4);
      body += hill(h * 0.68, h * 0.18, hsl(base + 10, kind === 0 ? 30 : 40, kind === 0 ? 26 : 40), 6);
      body += hill(h * 0.82, h * 0.12, hsl(base + 20, kind === 0 ? 35 : 45, kind === 0 ? 15 : 28), 7);
    } else if (kind === 1) { // sea with sun
      body += '<defs><linearGradient id="g" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="' + hsl(H + 200, 50, 75) + '"/><stop offset=".55" stop-color="' + hsl(H + 20, 85, 78) + '"/><stop offset=".56" stop-color="' + hsl(205, 55, 42) + '"/><stop offset="1" stop-color="' + hsl(210, 60, 22) + '"/></linearGradient></defs><rect width="100%" height="100%" fill="url(#g)"/>';
      const sx = w * (0.3 + r() * 0.4);
      body += '<circle cx="' + sx + '" cy="' + h * 0.5 + '" r="' + Math.min(w, h) * 0.11 + '" fill="' + hsl(H + 30, 95, 85) + '"/>';
      body += '<rect y="' + h * 0.555 + '" width="100%" height="' + h * 0.45 + '" fill="' + hsl(208, 55, 32) + '" opacity=".92"/>';
      for (let i = 0; i < 7; i++) body += '<rect x="' + (sx - w * 0.08 + r() * w * 0.04) + '" y="' + (h * 0.58 + i * h * 0.05) + '" width="' + (w * 0.12 * (1 - i / 9)) + '" height="2" rx="1" fill="' + hsl(H + 30, 90, 80) + '" opacity="' + (0.7 - i * 0.08) + '"/>';
    } else if (kind === 2) { // city at night
      body += '<defs><linearGradient id="g" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="' + hsl(H + 230, 45, 12) + '"/><stop offset="1" stop-color="' + hsl(H + 270, 40, 30) + '"/></linearGradient></defs><rect width="100%" height="100%" fill="url(#g)"/>';
      let x = 0;
      while (x < w) {
        const bw = w * (0.06 + r() * 0.1), bh = h * (0.25 + r() * 0.5);
        body += '<rect x="' + x + '" y="' + (h - bh) + '" width="' + bw + '" height="' + bh + '" fill="' + hsl(H + 240, 20, 8 + r() * 8) + '"/>';
        for (let wy = h - bh + 8; wy < h - 6; wy += 9) for (let wx = x + 4; wx < x + bw - 4; wx += 7) if (r() < 0.35) body += '<rect x="' + wx + '" y="' + wy + '" width="3" height="4" fill="' + hsl(45, 90, 70) + '" opacity=".8"/>';
        x += bw + 2;
      }
    } else { // table top: plate + cup
      const tc = hsl(H, 25, 70);
      body += '<rect width="100%" height="100%" fill="' + tc + '"/>';
      for (let i = 0; i < 6; i++) body += '<rect y="' + (h / 6) * i + '" width="100%" height="1.5" fill="' + hsl(H, 25, 60) + '"/>';
      const cx = w * 0.45, cy = h * 0.52, pr = Math.min(w, h) * 0.32;
      body += '<circle cx="' + (cx + 6) + '" cy="' + (cy + 8) + '" r="' + pr + '" fill="#000" opacity=".12"/><circle cx="' + cx + '" cy="' + cy + '" r="' + pr + '" fill="#f7f5f0"/><circle cx="' + cx + '" cy="' + cy + '" r="' + pr * 0.72 + '" fill="#eeebe4"/>';
      for (let i = 0; i < 5; i++) body += '<circle cx="' + (cx + (r() - 0.5) * pr * 0.8) + '" cy="' + (cy + (r() - 0.5) * pr * 0.8) + '" r="' + pr * (0.12 + r() * 0.12) + '" fill="' + hsl(pick(r, [10, 30, 90, 120, 350]), 60, 45 + r() * 15) + '"/>';
      body += '<circle cx="' + (w * 0.86) + '" cy="' + (h * 0.22) + '" r="' + pr * 0.38 + '" fill="#fff"/><circle cx="' + (w * 0.86) + '" cy="' + (h * 0.22) + '" r="' + pr * 0.3 + '" fill="hsl(25 50% 28%)"/>';
    }
    const s = svgUri('<svg xmlns="http://www.w3.org/2000/svg" width="' + w + '" height="' + h + '" viewBox="0 0 ' + w + ' ' + h + '" preserveAspectRatio="xMidYMid slice">' + body + '</svg>');
    sceneCache.set(key, s);
    return s;
  }
  function appIcon(name, hue) {
    const r = rng(name);
    const h1 = hue != null ? hue : Math.floor(r() * 360);
    const glyph = name.replace(/[^A-Za-z0-9]/g, '').slice(0, 1).toUpperCase();
    return svgUri('<svg xmlns="http://www.w3.org/2000/svg" width="96" height="96" viewBox="0 0 96 96"><defs><linearGradient id="a" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="hsl(' + h1 + ' 75% 58%)"/><stop offset="1" stop-color="hsl(' + (h1 + 30) + ' 70% 42%)"/></linearGradient></defs><rect width="96" height="96" rx="24" fill="url(#a)"/><text x="48" y="62" text-anchor="middle" font-family="system-ui,Segoe UI,Roboto,sans-serif" font-size="44" font-weight="700" fill="#fff">' + glyph + '</text></svg>');
  }

  /* ---------- devices ---------- */
  const GALAXY = '0100000000000001', LAPTOP = '0100000000000002', PIXEL = '0100000000000003';
  const self = { id: 'd3c0de5e1f00a1b2', name: 'This browser (demo)', platform: 'windows' };
  const devices = [
    { id: GALAXY, name: 'Demo Android', platform: 'android', address: '192.0.2.10', port: 47100, online: true, direct: true, latencyMs: 6,
      model: 'Samsung SM-A175F', os: 'Android 15 · One UI 7', version: '1.0.0',
      capabilities: ['info', 'files', 'photos', 'sms', 'contacts', 'calls', 'notifications', 'location', 'apps', 'screen'],
      lastInfo: { battery: 78, charging: false, locked: true, network: { type: 'wifi', ssid: 'Heimnetz-5G' }, time: NOW - 40e3 } },
    { id: LAPTOP, name: 'DEMO-LAPTOP', platform: 'windows', address: '192.0.2.11', port: 47100, online: true, direct: false, latencyMs: 41,
      model: 'Lenovo IdeaPad Slim 5', os: 'Windows 11 Pro 24H2', version: '1.0.0',
      capabilities: ['info', 'files', 'screen', 'power', 'rdp'],
      lastInfo: { battery: 54, charging: true, locked: false, network: { type: 'ethernet' }, time: NOW - 90e3 } },
  ];
  const discoverable = [
    { address: '192.0.2.10', id: GALAXY, name: 'Demo Android', platform: 'android', hostname: 'demo-android', paired: true },
    { address: '192.0.2.11', id: LAPTOP, name: 'DEMO-LAPTOP', platform: 'windows', hostname: 'demo-laptop', paired: true },
    { address: '192.0.2.12', id: PIXEL, name: 'Spare Android', platform: 'android', hostname: 'spare-android', paired: false },
  ];
  const sessions = {};      // id -> {stepUpUntil}
  const fails = {};         // id -> {n, lockedUntil}

  /* ---------- host (this device) ---------- */
  const host = {
    sharing: true, passwordSet: true, address: '192.0.2.13', port: 47100,
    fingerprint: '9f2c4be71d0a3e56c8b1f7a4d2e9306b5c1a8f47e2d9b03c6a5f18e7d4c2b901',
    paired: [
      { id: GALAXY, name: 'Demo Android', platform: 'android', fingerprint: 'c41e…a07b', pairedAt: NOW - 21 * DAY },
      { id: 'e19a44c2d07b3f68', name: 'Demo iPad', platform: 'ios', fingerprint: '5be0…19dc', pairedAt: NOW - 9 * DAY },
    ],
    sessions: [{ clientId: 'e19a44c2d07b3f68', name: 'Demo iPad', address: '192.0.2.14', since: NOW - 12 * MIN, lastActive: NOW - 40e3 }],
    caps: { info: true, files: true, photos: true, power: true, rdp: true, screen: false, notifications: false },
  };
  const audit = [];
  (function () {
    const acts = [['GET', '/v1/info', 'ok'], ['GET', '/v1/fs/list?path=C:\\Users\\Demo\\Documents', 'ok'], ['GET', '/v1/fs/file?path=C:\\Users\\Demo\\Documents\\sample-profile.pdf', 'ok'],
      ['POST', '/v1/session', 'ok'], ['POST', '/v1/session', 'bad_password'], ['POST', '/v1/session/stepup', 'ok'], ['POST', '/v1/power lock', 'ok'], ['GET', '/v1/photos', 'ok']];
    let t = NOW - 2 * MIN;
    for (let i = 0; i < 40; i++) {
      const a = acts[(i * 7 + 3) % acts.length];
      audit.push({ time: t, client: i % 5 === 0 ? 'Demo Android' : 'Demo iPad', action: a[0], target: a[1], result: a[2] });
      t -= (3 + (i * 13) % 50) * MIN;
    }
  })();

  /* ---------- file systems ---------- */
  const fsTrees = {};
  function mime(name) {
    const e = (name.split('.').pop() || '').toLowerCase();
    return ({ jpg: 'image/jpeg', jpeg: 'image/jpeg', png: 'image/png', heic: 'image/heic', webp: 'image/webp', mp4: 'video/mp4', mov: 'video/quicktime', mkv: 'video/x-matroska', pdf: 'application/pdf',
      txt: 'text/plain', md: 'text/markdown', log: 'text/plain', json: 'application/json', csv: 'text/csv', mp3: 'audio/mpeg', m4a: 'audio/mp4', opus: 'audio/ogg', zip: 'application/zip', apk: 'application/vnd.android.package-archive',
      docx: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document', xlsx: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet', pptx: 'application/vnd.openxmlformats-officedocument.presentationml.presentation', exe: 'application/x-msdownload', py: 'text/x-python', ipynb: 'application/json' })[e] || 'application/octet-stream';
  }
  function build(id, sep, roots) {
    const map = new Map();
    const join = (a, b) => (a.endsWith(sep) ? a + b : a + sep + b);
    function add(path, node) {
      map.set(path, node);
      if (node.dir) node.kids = node.kids || [];
      (node.children || []).forEach((c) => { const p = join(path, c.name); c.path = p; node.kids.push(c); add(p, c); });
      delete node.children;
    }
    roots.forEach((rt) => { rt.node.path = rt.path; add(rt.path, rt.node); });
    fsTrees[id] = { sep, map, join, roots: roots.map((r) => ({ name: r.name, path: r.path, free: r.free, total: r.total })) };
  }
  const D = (name, children, mt) => ({ name, dir: true, size: 0, mtime: mt || NOW - Math.floor(Math.random() * 40) * DAY, children: children || [] });
  const F = (name, size, ago) => ({ name, dir: false, size, mtime: NOW - (ago || 0), mime: mime(name) });
  const many = (prefix, n, ext, size, start, step) => Array.from({ length: n }, (_, i) => F(prefix + (start + i) + '.' + ext, Math.round(size * (0.6 + ((i * 37) % 80) / 100)), i * step));
  build(GALAXY, '/', [
    { name: 'Internal storage', path: '/storage/emulated/0', free: 41.6e9, total: 128e9, node: D('Internal storage', [
      D('DCIM', [D('Camera', many('IMG_2026110', 9, 'jpg', 3.4e6, 1, 5 * HOUR).concat(many('VID_2026102', 3, 'mp4', 84e6, 7, 2 * DAY))), D('Screenshots', many('Screenshot_20261', 6, 'png', 820e3, 101, 9 * HOUR))]),
      D('Download', [F('Wohnungsgeberbestaetigung.pdf', 412e3, 3 * DAY), F('Semesterticket_WS26.pdf', 188e3, 30 * DAY), F('lab4_solution.ipynb', 96e3, 2 * DAY), F('boarding-pass.pdf', 240e3, 12 * DAY), F('clipvault-1.4.2.apk', 18.4e6, 6 * DAY), F('notes.txt', 2.1e3, 4 * HOUR)]),
      D('Documents', [F('sample-profile.pdf', 164e3, 15 * DAY), F('Mietvertrag.pdf', 2.4e6, 90 * DAY), F('grocery-list.md', 640, 1 * DAY), D('Uni', [F('Analysis_II_Blatt07.pdf', 520e3, 4 * DAY), F('Datenbanken_Notizen.md', 14e3, 6 * DAY)])]),
      D('Music', [F('Podcast_Ep112.mp3', 48e6, 8 * DAY), F('Voice note 2026-10-29.m4a', 1.2e6, 6 * DAY)]),
      D('Pictures', [D('WhatsApp Images', many('IMG-20261028-WA00', 8, 'jpg', 210e3, 10, 7 * HOUR))]),
      D('Recordings', [F('Lecture_2026-11-03.m4a', 64e6, 1 * DAY)]),
      D('Android', [D('data'), D('media'), D('obb')]),
    ]) },
    { name: 'SD card', path: '/storage/3A2F-11C8', free: 22.1e9, total: 64e9, node: D('SD card', [D('Backups', [F('contacts-2026-10.vcf', 84e3, 20 * DAY), F('sms-backup.zip', 7.6e6, 20 * DAY)]), D('Movies', [F('Trip_Alps_4K.mp4', 1.9e9, 60 * DAY)])]) },
  ]);
  build(LAPTOP, '\\', [
    { name: 'Windows (C:)', path: 'C:\\', free: 118e9, total: 475e9, node: D('Windows (C:)', [
      D('Users', [D('Demo', [
        D('Desktop', [F('DevCon-plan.md', 9.4e3, 2 * HOUR), F('Screenshot 2026-11-04 101522.png', 420e3, 3 * HOUR), F('todo.txt', 1.1e3, 5 * HOUR)]),
        D('Documents', [F('sample-profile.pdf', 164e3, 15 * DAY), F('Bewerbung_Werkstudent.docx', 48e3, 14 * DAY), F('Budget 2026.xlsx', 36e3, 3 * DAY), F('Vortrag_Netzwerke.pptx', 6.2e6, 10 * DAY), D('Uni', [F('Klausur_Vorbereitung.md', 22e3, 1 * DAY), F('Blatt08.pdf', 340e3, 2 * DAY)])]),
        D('Downloads', [F('tailscale-setup-1.92.exe', 31e6, 4 * DAY), F('dataset.csv', 4.2e6, 7 * DAY), F('IMG_0423.jpg', 2.9e6, 9 * DAY), F('archive.zip', 210e6, 11 * DAY), F('server.log', 88e3, 1 * DAY)]),
        D('Pictures', many('Wallpaper_', 6, 'jpg', 1.4e6, 1, 3 * DAY)),
        D('Videos', [F('screen-recording.mp4', 120e6, 5 * DAY)]),
        D('source', [D('devcon'), D('clipvault'), D('Lab-Test')]),
      ])]),
      D('Program Files'), D('Windows'),
    ]) },
    { name: 'Data (D:)', path: 'D:\\', free: 610e9, total: 931e9, node: D('Data (D:)', [D('Backups'), D('Photos 2025', many('DSC0', 10, 'jpg', 5.6e6, 4410, 30 * DAY)), D('ISOs', [F('ubuntu-26.04-desktop-amd64.iso', 6.1e9, 120 * DAY)])]) },
  ]);
  const TEXTS = {
    'notes.txt': 'Tailnet IPs\n  demo-android      192.0.2.10\n  laptop          192.0.2.11\n  ipad            192.0.2.14\n\nRemember: DevCon port 47100, pairing code shown on both screens.\n',
    'grocery-list.md': '# Einkauf\n\n- Hafermilch (2x)\n- Basmati\n- Paneer\n- Tomaten, Zwiebeln, Ingwer\n- Brot\n- Waschmittel\n',
    'todo.txt': '[x] pair iPad with laptop\n[ ] set connection password on phone\n[ ] try screen control over mobile data\n[ ] export audit log\n',
    'DevCon-plan.md': '# DevCon\n\nOne app, three devices, over Tailscale only.\n\n## Today\n- Shared UI in ui/\n- Android host: screen via scrcpy server\n- Windows host: TPM key, firewall rule 100.64.0.0/10\n',
    'server.log': Array.from({ length: 40 }, (_, i) => new Date(NOW - (40 - i) * 47e3).toISOString() + '  INFO  devcon.host  ' + pick(rng(i), ['session opened by Demo iPad', 'GET /v1/info 200 3ms', 'GET /v1/fs/list 200 11ms', 'ws subscribe notifications', 'GET /v1/photos 200 24ms'])).join('\n'),
    'Klausur_Vorbereitung.md': '# Klausur Netzwerke\n\n1. TCP Handshake & Zustandsautomat\n2. TLS 1.3: 1-RTT, PSK, 0-RTT Risiken\n3. NAT Traversal (STUN, DERP bei Tailscale)\n',
    'Datenbanken_Notizen.md': '# Datenbanken\n\n- 3NF vs BCNF\n- Transaktionen: ACID, Isolation Levels\n- B+-Baum Fan-out\n',
  };

  /* ---------- photos ---------- */
  const albums = [{ id: 'camera', name: 'Camera' }, { id: 'screenshots', name: 'Screenshots' }, { id: 'whatsapp', name: 'WhatsApp Images' }, { id: 'favorites', name: 'Favourites' }, { id: 'trip', name: 'Alps trip' }];
  const photos = [];
  (function () {
    const r = rng('photos');
    const dims = [[4000, 3000], [3000, 4000], [4000, 2252], [3000, 3000], [2252, 4000], [4000, 3000], [3000, 4000]];
    let t = NOW - 2 * HOUR;
    for (let i = 0; i < 168; i++) {
      const d = pick(r, dims), video = r() < 0.09, album = r() < 0.12 ? 'screenshots' : r() < 0.15 ? 'whatsapp' : r() < 0.12 ? 'trip' : 'camera';
      const sd = album === 'screenshots' ? [1080, 2340] : d;
      photos.push({ id: 'p' + (1000 + i), name: (video ? 'VID_' : album === 'screenshots' ? 'Screenshot_' : 'IMG_') + new Date(t).toISOString().slice(0, 10).replace(/-/g, '') + '_' + (1000 + i) + (video ? '.mp4' : '.jpg'),
        mime: video ? 'video/mp4' : 'image/jpeg', w: sd[0], h: sd[1], taken: t, size: video ? Math.round(20e6 + r() * 180e6) : Math.round(1.8e6 + r() * 3e6), video, duration: video ? Math.round(5e3 + r() * 85e3) : 0,
        album, fav: r() < 0.1 });
      t -= r() < 0.7 ? (2 + r() * 50) * MIN : (8 + r() * 40) * HOUR;
    }
  })();

  /* ---------- people ---------- */
  const people = [
    ['Demo contact 1', '+1 202 555 0100'],
    ['Demo contact 2', '+1 202 555 0101'],
    ['Demo contact 3', '+1 202 555 0102'],
    ['Demo contact 4', '+1 202 555 0103'],
    ['Demo contact 5', '+1 202 555 0104'],
    ['Demo contact 6', '+1 202 555 0105'],
    ['Demo contact 7', '+1 202 555 0106'],
    ['Demo contact 8', '+1 202 555 0107'],
    ['Demo contact 9', '+1 202 555 0108'],
    ['Demo contact 10', '+1 202 555 0109'],
    ['Demo contact 11', '+1 202 555 0110'],
    ['Demo contact 12', '+1 202 555 0111'],
    ['Demo contact 13', '+1 202 555 0112'],
    ['Demo contact 14', '+1 202 555 0113'],
    ['Demo contact 15', '+1 202 555 0114'],
    ['Demo contact 16', '+1 202 555 0115'],
    ['Demo contact 17', '+1 202 555 0116'],
    ['Demo contact 18', '+1 202 555 0117'],
    ['Demo contact 19', '+1 202 555 0118'],
    ['Demo contact 20', '+1 202 555 0119'],
  ];
  const contacts = people.map((p, i) => ({ id: 'c' + i, name: p[0], phones: [{ number: p[1], type: i % 4 === 0 ? 'home' : 'mobile' }], emails: i % 3 === 0 ? [p[0].split(' ')[0].toLowerCase().replace(/[^a-z]/g, '') + '@mail.example'] : [] }));
  const threadsSrc = [
    [2, [['in', 'Are you coming to the lab tomorrow?', 40], ['out', 'Yes, around 10. Need to finish the networking sheet first', 38], ['in', 'Perfect, bring the adapter pls 🙏', 35], ['out', 'Will do', 33]]],
    [0, [['in', 'Beta, did you eat?', 300], ['out', 'Yes Demo contact 1, made dal and rice', 290], ['in', 'Good. Call when free', 288], ['out', 'Tonight after 8 your time', 120], ['in', 'Ok ❤️', 118]]],
    [4, [['out', 'Hey, do you still have the Datenbanken notes from last week?', 900], ['in', 'Sure, sending them tonight', 860], ['in', 'Sent to your mail', 600], ['out', 'Thanks a lot!', 590]]],
    [null, [['in', 'Your parcel will be delivered today between 13:00 and 15:00. Track: pkg.example/7H2K', 180]], 'INFO-PKG'],
    [3, [['in', 'Bro the Tailscale thing works?', 2000], ['out', 'Yes! Phone and laptop see each other now, direct over Wi-Fi', 1990], ['in', 'Nice, show me Friday', 1980]]],
    [null, [['in', 'Your verification code is 482193. It expires in 10 minutes.', 1500]], '+1 202 555 0120'],
    [18, [['in', 'Guten Tag, the heating technician comes Thursday 9-12 Uhr. Please be at home.', 3000], ['out', 'Danke, I will be there.', 2950]]],
    [9, [['in', 'Football Sunday 11:00?', 5000], ['out', 'I am in', 4990]]],
    [13, [['in', 'Happy Diwali in advance!', 9000], ['out', 'Same to you and family 🪔', 8900]]],
  ];
  const threads = [], messages = {};
  threadsSrc.forEach((t, i) => {
    const person = t[0] != null ? people[t[0]] : null;
    const id = 't' + i;
    const msgs = t[1].map((m, j) => ({ id: id + 'm' + j, threadId: id, type: m[0], body: m[1], time: NOW - m[2] * MIN, read: true }));
    messages[id] = msgs;
    const last = msgs[msgs.length - 1];
    threads.push({ id, address: person ? person[1] : t[2], name: person ? person[0] : null, snippet: last.body, time: last.time, unread: i === 0 || i === 3 ? 1 : 0, count: msgs.length });
  });
  const calls = [];
  (function () {
    const r = rng('calls');
    let t = NOW - 25 * MIN;
    for (let i = 0; i < 44; i++) {
      const p = people[Math.floor(r() * people.length)];
      const type = pick(r, ['in', 'in', 'out', 'out', 'out', 'missed', 'missed', 'rejected']);
      calls.push({ number: p[1], name: r() < 0.9 ? p[0] : null, type, time: t, duration: type === 'missed' || type === 'rejected' ? 0 : Math.round(20 + r() * 1400) });
      t -= (0.5 + r() * 20) * HOUR;
    }
  })();
  const notifApps = { signal: ['Signal', 210], gmail: ['Gmail', 4], calendar: ['Calendar', 220], db: ['DB Navigator', 0], clock: ['Clock', 260], bank: ['Banking', 150], msgs: ['Messages', 200], spotify: ['Spotify', 140] };
  let notifications = [
    { key: 'n1', app: 'signal', title: 'Demo contact 4', text: 'Did you push the fix?', time: NOW - 3 * MIN },
    { key: 'n2', app: 'calendar', title: 'Analysis II Übung', text: '14:15 – 15:45 · Hörsaal 2', time: NOW - 18 * MIN },
    { key: 'n3', app: 'gmail', title: 'Demo contact 5', text: 'Datenbanken notes (attachment)', time: NOW - 52 * MIN },
    { key: 'n4', app: 'db', title: 'Airport train', text: 'Delay +6 min · new departure 17:42', time: NOW - 70 * MIN },
    { key: 'n5', app: 'bank', title: 'Card payment', text: '€ 12,40 at Bäckerei · balance updated', time: NOW - 2.4 * HOUR },
    { key: 'n6', app: 'spotify', title: 'Now playing', text: 'Lo-fi study mix', time: NOW - 3 * HOUR },
  ].map((n) => Object.assign(n, { appName: notifApps[n.app][0] }));
  const liveNotifs = [
    { app: 'signal', title: 'Demo contact 3', text: 'Lab tomorrow 10:00, room changed to 01.07' },
    { app: 'msgs', title: 'Demo contact 1', text: 'Call me when you are free' },
    { app: 'gmail', title: 'Prüfungsamt', text: 'Anmeldung zur Klausur bestätigt' },
    { app: 'clock', title: 'Alarm', text: 'Leave for the workshop' },
  ];

  /* ---------- location ---------- */
  const HOME = [0.1508, -30.5806], WORK = [0.2625, -30.6684], GYM = [0.1372, -30.5755], CAFE = [0.1311, -30.5698];
  const locHistory = [];
  (function () {
    const r = rng('loc');
    const startDay = new Date(NOW); startDay.setHours(0, 0, 0, 0);
    for (let d = 7; d >= 0; d--) {
      const day0 = startDay.getTime() - d * DAY;
      const stops = [[HOME, 0, 8 + r()], [WORK, 9 + r() * .4, 16 + r() * 2], [r() < .5 ? GYM : CAFE, 17.5 + r(), 19 + r()], [HOME, 20 + r() * .5, 24]];
      let prev = null;
      stops.forEach((s) => {
        const [pt, a, b] = s;
        if (prev) { // travel
          const t0 = day0 + prev[2] * HOUR, t1 = day0 + a * HOUR, n = 12;
          for (let i = 1; i < n; i++) {
            const f = i / n;
            locHistory.push({ lat: prev[0][0] + (pt[0] - prev[0][0]) * f + (r() - .5) * .004, lon: prev[0][1] + (pt[1] - prev[0][1]) * f + (r() - .5) * .006, acc: 15 + r() * 25, time: t0 + (t1 - t0) * f, moving: true });
          }
        }
        for (let t = day0 + a * HOUR; t < day0 + b * HOUR; t += 30 * MIN) locHistory.push({ lat: pt[0] + (r() - .5) * .0006, lon: pt[1] + (r() - .5) * .0008, acc: 8 + r() * 12, time: t });
        prev = s;
      });
    }
  })();
  const placeNames = new Map([[HOME.join(), 'Home · Schwabing'], [WORK.join(), 'TUM Campus Garching'], [GYM.join(), 'Marienplatz'], [CAFE.join(), 'Café, Glockenbach']]);

  /* ---------- apps ---------- */
  const appsSrc = [['WhatsApp', 'com.whatsapp', 142e6, 150], ['Signal', 'org.thoughtcrime.securesms', 88e6, 215], ['Gmail', 'com.google.android.gm', 61e6, 5], ['Chrome', 'com.android.chrome', 210e6, 45], ['Maps', 'com.google.android.apps.maps', 118e6, 125],
    ['Spotify', 'com.spotify.music', 96e6, 140], ['DB Navigator', 'de.hafas.android.db', 54e6, 0], ['Tailscale', 'com.tailscale.ipn', 38e6, 230], ['DevCon', 'org.selfhosted.devcon', 21e6, 228], ['Clipvault', 'org.selfhosted.clipvault', 14e6, 190],
    ['Camera', 'com.sec.android.app.camera', 33e6, 330], ['Gallery', 'com.sec.android.gallery3d', 48e6, 300], ['Calendar', 'com.samsung.android.calendar', 22e6, 210], ['Notes', 'com.samsung.android.app.notes', 64e6, 40],
    ['Banking', 'de.example.banking', 77e6, 165], ['Duolingo', 'com.duolingo', 92e6, 100], ['Telegram', 'org.telegram.messenger', 105e6, 200], ['YouTube', 'com.google.android.youtube', 180e6, 0], ['Settings', 'com.android.settings', 12e6, 220], ['Files', 'com.sec.android.app.myfiles', 18e6, 40]];
  const apps = appsSrc.map((a, i) => ({ id: a[1], name: a[0], version: (1 + (i % 9)) + '.' + ((i * 7) % 20) + '.' + ((i * 3) % 10), size: a[2], system: /samsung|sec\.|android\.settings/.test(a[1]), hue: a[3] }));

  /* ---------- routing ---------- */
  const STEPUP = [/^POST \/v1\/sms\/send/, /^DELETE \/v1\/fs\/file/, /^POST \/v1\/power/, /^POST \/v1\/rdp\/open/, /^POST \/v1\/calls\/dial/];
  function q(path) { const u = new URL('http://x' + path); return { p: u.pathname, s: u.searchParams }; }
  function fsList(id, path) {
    const t = fsTrees[id]; const n = t && t.map.get(path);
    if (!n || !n.dir) throw err('not_found', 'Folder not found', 404);
    return { path, entries: n.kids.map((k) => ({ name: k.name, dir: k.dir, size: k.size, mtime: k.mtime, mime: k.dir ? null : k.mime })) };
  }
  function parentOf(t, path) { const i = path.lastIndexOf(t.sep); return i <= 0 ? t.sep : (path.slice(0, i) || t.sep) + (path.slice(0, i).endsWith(':') ? t.sep : ''); }
  function fsRemove(t, path) {
    const node = t.map.get(path); if (!node) throw err('not_found', 'Not found', 404);
    const par = t.map.get(parentOf(t, path)); if (par) par.kids = par.kids.filter((k) => k !== node);
    for (const k of [...t.map.keys()]) if (k === path || k.startsWith(path + t.sep)) t.map.delete(k);
    return node;
  }
  function fsInsert(t, dirPath, node) {
    const par = t.map.get(dirPath); if (!par) throw err('not_found', 'Folder not found', 404);
    const p = t.join(dirPath, node.name); node.path = p; if (node.dir) node.kids = node.kids || [];
    par.kids = par.kids.filter((k) => k.name !== node.name); par.kids.push(node); t.map.set(p, node);
    const reindex = (n) => (n.kids || []).forEach((c) => { c.path = t.join(n.path, c.name); t.map.set(c.path, c); reindex(c); });
    reindex(node);
  }
  function infoFor(id) {
    const d = devices.find((x) => x.id === id);
    if (id === GALAXY) return { battery: 78, charging: false, locked: true, network: { type: 'wifi', ssid: 'Heimnetz-5G', signal: 3 }, uptime: 3 * DAY + 7 * HOUR + 12 * MIN, model: d.model, os: d.os, storage: fsTrees[id].roots.map((r) => ({ name: r.name, free: r.free, total: r.total })), ram: { free: 2.1e9, total: 6e9 } };
    return { battery: 54, charging: true, locked: false, network: { type: 'ethernet' }, uptime: 19 * HOUR + 44 * MIN, model: d.model, os: d.os, storage: fsTrees[id].roots.map((r) => ({ name: r.name, free: r.free, total: r.total })), ram: { free: 7.4e9, total: 16e9 }, cpu: 'AMD Ryzen 7 7730U' };
  }

  async function api(id, verb, path, body, opts) {
    await jitter(160, 520);
    const dev = devices.find((d) => d.id === id);
    if (!dev) throw err('not_paired', 'This device is not paired', 403);
    if (!sessions[id]) throw err('no_session', 'Enter the connection password to continue', 401);
    const key = verb + ' ' + path;
    if (STEPUP.some((re) => re.test(key)) || (verb === 'PUT' && /overwrite=1/.test(path))) {
      if (!(sessions[id].stepUpUntil > Date.now())) throw err('stepup_required', 'Confirm your password for this action', 403);
    }
    const { p, s } = q(path);
    let m;
    if (p === '/v1/info') return infoFor(id);
    if (p === '/v1/fs/roots') return fsTrees[id].roots;
    if (p === '/v1/fs/list') return fsList(id, s.get('path'));
    if (p === '/v1/fs/file' && verb === 'GET') {
      const name = (s.get('path') || '').split(/[\\/]/).pop();
      return TEXTS[name] || ('Preview of ' + name + '\n\n(demo content)\n');
    }
    if (p === '/v1/fs/file' && verb === 'DELETE') { fsRemove(fsTrees[id], s.get('path')); return null; }
    if (p === '/v1/fs/mkdir') { const t = fsTrees[id]; const parent = parentOf(t, body.path); fsInsert(t, parent, { name: body.path.split(t.sep).pop(), dir: true, size: 0, mtime: Date.now(), kids: [] }); return null; }
    if (p === '/v1/fs/rename') {
      const t = fsTrees[id]; const node = fsRemove(t, body.from); node.name = body.to.split(t.sep).pop(); fsInsert(t, parentOf(t, body.to), node); return null;
    }
    if (p === '/v1/photos/albums') {
      return albums.map((a) => { const list = photos.filter((ph) => a.id === 'favorites' ? ph.fav : ph.album === a.id); return { id: a.id, name: a.name, count: list.length, coverId: list[0] && list[0].id }; });
    }
    if (p === '/v1/photos') {
      const al = s.get('album'), before = +s.get('before') || Infinity, limit = +s.get('limit') || 200;
      return photos.filter((ph) => (!al || (al === 'favorites' ? ph.fav : ph.album === al)) && ph.taken < before).slice(0, limit).map((ph) => { const o = Object.assign({}, ph); delete o.album; delete o.fav; return o; });
    }
    if (p === '/v1/sms/threads') return threads.slice().sort((a, b) => b.time - a.time);
    if ((m = p.match(/^\/v1\/sms\/threads\/(.+)$/))) { const t = threads.find((x) => x.id === m[1]); if (t) t.unread = 0; return messages[m[1]] || []; }
    if (p === '/v1/sms/send') {
      let t = threads.find((x) => x.address === body.to);
      if (!t) { t = { id: 't' + threads.length, address: body.to, name: (people.find((pp) => pp[1] === body.to) || [])[0] || null, snippet: '', time: 0, unread: 0, count: 0 }; threads.push(t); messages[t.id] = []; }
      const msg = { id: t.id + 'm' + Date.now(), threadId: t.id, type: 'out', body: body.text, time: Date.now(), read: true };
      messages[t.id].push(msg); t.snippet = body.text; t.time = msg.time; t.count++;
      if (t.name) setTimeout(() => {
        const reply = { id: t.id + 'r' + Date.now(), threadId: t.id, type: 'in', body: pick(rng(Date.now()), ['👍', 'Ok, see you then', 'Haha yes', 'Thanks!', 'Got it']), time: Date.now(), read: false };
        messages[t.id].push(reply); t.snippet = reply.body; t.time = reply.time; t.count++;
        emit(id, 'sms', { event: 'received', message: reply });
      }, 4500);
      return { id: msg.id, threadId: t.id, time: msg.time };
    }
    if (p === '/v1/contacts') { const term = (s.get('q') || '').toLowerCase(); return contacts.filter((c) => !term || c.name.toLowerCase().includes(term) || c.phones.some((ph) => ph.number.replace(/\s/g, '').includes(term.replace(/\s/g, '')))); }
    if (p === '/v1/calls') { const before = +s.get('before') || Infinity, limit = +s.get('limit') || 100; return calls.filter((c) => c.time < before).slice(0, limit); }
    if (p === '/v1/calls/dial') return { ok: true };
    if (p === '/v1/notifications') return notifications.slice();
    if ((m = p.match(/^\/v1\/notifications\/(.+)\/dismiss$/))) { notifications = notifications.filter((n) => n.key !== m[1]); return null; }
    if (p === '/v1/location') { const last = locHistory[locHistory.length - 1]; return { lat: last.lat, lon: last.lon, acc: 11, time: Date.now() - 50e3, provider: 'fused' }; }
    if (p === '/v1/location/history') { const from = +s.get('from') || 0, to = +s.get('to') || Infinity; return locHistory.filter((pt) => pt.time >= from && pt.time < to).map((pt) => ({ lat: pt.lat, lon: pt.lon, acc: Math.round(pt.acc), time: Math.round(pt.time) })); }
    if (p === '/v1/apps') return apps.map((a) => ({ id: a.id, name: a.name, version: a.version, size: a.size, system: a.system }));
    if ((m = p.match(/^\/v1\/apps\/(.+)\/open$/))) return { ok: true };
    if (p === '/v1/power') return { ok: true, action: body.action };
    if (p === '/v1/rdp/open') return { port: 3389, until: Date.now() + 120e3 };
    if (p === '/v1/audit') return audit.slice(0, +s.get('limit') || 100);
    throw err('unsupported', 'Not available in the demo', 404);
  }

  function url(id, path) {
    const { p, s } = q(path);
    let m;
    if ((m = p.match(/^\/v1\/photos\/([^/]+)\/(thumb|file)$/))) {
      const ph = photos.find((x) => x.id === m[1]) || { w: 4, h: 3 };
      const big = m[2] === 'file' ? 1400 : (+s.get('size') || 320);
      const k = big / Math.max(ph.w, ph.h);
      return scene(m[1], Math.round(ph.w * k), Math.round(ph.h * k));
    }
    if ((m = p.match(/^\/v1\/apps\/([^/]+)\/icon$/))) { const a = apps.find((x) => x.id === decodeURIComponent(m[1])); return appIcon(a ? a.name : m[1], a ? a.hue : null); }
    if (p === '/v1/fs/thumb' || p === '/v1/fs/file') {
      const fp = s.get('path') || ''; const big = p === '/v1/fs/file' ? 1200 : (+s.get('size') || 256);
      const portrait = /Screenshot_/.test(fp); return scene(fp, portrait ? Math.round(big * 0.46) : big, portrait ? big : Math.round(big * 0.75));
    }
    return '';
  }

  /* ---------- live channel ---------- */
  const sockets = new Set();
  function emit(id, topic, data) { sockets.forEach((sk) => { if (sk._id === id && sk._subs.has(topic) && sk.onmessage) sk.onmessage({ data: JSON.stringify({ topic, data }) }); }); }
  function ws(id, path) {
    const sk = { _id: id, _subs: new Set(), readyState: 0, onopen: null, onmessage: null, onclose: null, onerror: null,
      send(t) { try { const m = JSON.parse(t); if (m.sub) m.sub.forEach((x) => sk._subs.add(x)); } catch (e) { /* */ } },
      close() { sk.readyState = 3; sockets.delete(sk); clearInterval(sk._t); if (sk.onclose) sk.onclose({ code: 1000 }); },
      addEventListener(ev, fn) { sk['on' + ev] = fn; } };
    sockets.add(sk);
    setTimeout(() => { sk.readyState = 1; if (sk.onopen) sk.onopen({}); }, 120);
    let i = 0;
    sk._t = setInterval(() => {
      if (!sessions[id]) return;
      if (sk._subs.has('notifications') && id === GALAXY) {
        const src = liveNotifs[i++ % liveNotifs.length];
        const item = Object.assign({ key: 'live' + Date.now(), appName: notifApps[src.app][0], time: Date.now() }, src);
        notifications.unshift(item);
        emit(id, 'notifications', { event: 'posted', item });
      }
    }, 14000);
    return sk;
  }

  async function upload(id, destPath, file, o) {
    const t = fsTrees[id]; const total = file.size || 1; let done = o.offset || 0;
    const rate = 6.5e6;
    while (done < total) {
      if (o.signal && o.signal.aborted) throw err('aborted', 'Cancelled');
      await sleep(120);
      done = Math.min(total, done + rate * 0.12 * (0.7 + Math.random() * 0.6));
      if (o.onProgress) o.onProgress(done);
      if (o.onOffset) o.onOffset(done);
    }
    const parent = parentOf(t, destPath);
    fsInsert(t, parent, { name: destPath.split(t.sep).pop(), dir: false, size: file.size, mtime: Date.now(), mime: file.type || mime(file.name) });
    return { done: true };
  }

  /* ---------- shell methods ---------- */
  let pairing = null;
  const transfers = {};
  async function call(method, pr) {
    await jitter(120, 380);
    switch (method) {
      case 'app.info': return { platform: self.platform, device: self, demo: true };
      case 'peers.list': return devices.map((d) => Object.assign({}, d, { session: !!sessions[d.id], stepUpUntil: sessions[d.id] ? sessions[d.id].stepUpUntil || 0 : 0 }));
      case 'peers.discover': await sleep(900); return discoverable.map((d) => Object.assign({}, d, { paired: devices.some((x) => x.id === d.id) }));
      case 'peers.pair': {
        const d = discoverable.find((x) => x.address === pr.address); if (!d) throw err('not_found', 'No DevCon host answered at ' + pr.address, 404);
        pairing = { address: pr.address, started: Date.now(), d }; return { state: 'pending', code: '482913', id: d.id, name: d.name, platform: d.platform };
      }
      case 'peers.pairWait': {
        await sleep(4200);
        if (!pairing) return { state: 'expired' };
        const d = pairing.d; pairing = null;
        if (!devices.some((x) => x.id === d.id)) devices.push({ id: d.id, name: d.name, platform: d.platform, address: d.address, port: 47100, online: true, direct: true, latencyMs: 9, model: 'Google Spare Android', os: 'Android 16', version: '1.0.0', capabilities: ['info', 'files', 'photos', 'notifications', 'location', 'apps', 'screen'], lastInfo: null });
        fsTrees[d.id] = fsTrees[GALAXY];
        return { state: 'accepted', device: d };
      }
      case 'peers.pairCancel': pairing = null; return { ok: true };
      case 'peers.unpair': { const i = devices.findIndex((d) => d.id === pr.id); if (i >= 0) devices.splice(i, 1); delete sessions[pr.id]; return { ok: true }; }
      case 'session.open':
      case 'session.stepup': {
        const f = fails[pr.id] = fails[pr.id] || { n: 0, lockedUntil: 0, first: 0 };
        if (f.lockedUntil > Date.now()) throw err('locked_out', 'Too many wrong passwords', 429, { until: f.lockedUntil });
        if (pr.password !== PASSWORD) {
          if (!f.n || Date.now() - f.first > 15 * MIN) { f.n = 0; f.first = Date.now(); }
          f.n++;
          if (f.n >= 5) { f.lockedUntil = Date.now() + 60e3; f.n = 0; throw err('locked_out', 'Too many wrong passwords', 429, { until: f.lockedUntil }); }
          throw err('bad_password', 'Wrong password', 401, { remaining: 5 - f.n });
        }
        f.n = 0;
        if (method === 'session.open') { sessions[pr.id] = { stepUpUntil: 0 }; const d = devices.find((x) => x.id === pr.id); return { expiresIn: 600, host: { id: d.id, name: d.name, platform: d.platform, capabilities: d.capabilities, version: d.version } }; }
        if (!sessions[pr.id]) throw err('no_session', 'Session ended', 401);
        sessions[pr.id].stepUpUntil = Date.now() + 5 * MIN; return { stepUpUntil: sessions[pr.id].stepUpUntil };
      }
      case 'session.close': delete sessions[pr.id]; return { ok: true };
      case 'host.status': return { sharing: host.sharing, listening: host.sharing, passwordSet: host.passwordSet, address: host.address, port: host.port, id: self.id, name: self.name, platform: self.platform, fingerprint: host.fingerprint, sessions: host.sessions.slice() };
      case 'host.setPassword': if (!pr.password || pr.password.length < 8) throw err('bad_request', 'Use at least 8 characters', 400); if (host.passwordSet && pr.current !== PASSWORD) throw err('bad_password', 'Current password is wrong', 401); host.passwordSet = true; return { ok: true };
      case 'host.setSharing': host.sharing = !!pr.on; if (!host.sharing) host.sessions = []; return { sharing: host.sharing };
      case 'host.pairedDevices': return host.paired.slice();
      case 'host.unpair': host.paired = host.paired.filter((p) => p.id !== pr.id); host.sessions = host.sessions.filter((s) => s.clientId !== pr.id); return { ok: true };
      case 'host.disconnect': host.sessions = host.sessions.filter((s) => s.clientId !== pr.clientId); return { ok: true };
      case 'host.audit': return audit.slice(0, pr.limit || 200);
      case 'host.capabilities': return Object.assign({}, host.caps);
      case 'host.setCapability': host.caps[pr.name] = !!pr.on; return Object.assign({}, host.caps);
      case 'files.saveAs': {
        const tid = pr.tid; const total = pr.size || 3e6; let done = 0;
        transfers[tid] = { cancelled: false };
        while (done < total) {
          await sleep(150);
          if (transfers[tid].cancelled) throw err('aborted', 'Cancelled');
          done = Math.min(total, done + 9e6 * 0.15 * (0.6 + Math.random() * 0.8));
          window.__devconEvent('transfer', { tid, done, total, state: 'running' });
        }
        return { savedTo: 'Downloads\\' + pr.name };
      }
      case 'files.cancel': if (transfers[pr.tid]) transfers[pr.tid].cancelled = true; return { ok: true };
      case 'files.dragOut': return { ok: true };
      case 'rdp.launch': return { ok: true, port: 3389 };
      case 'clipboard.read': return { text: 'Copied on this device at ' + new Date().toLocaleTimeString() };
      default: throw err('unsupported', 'Unknown method ' + method, 400);
    }
  }

  window.Demo = { call, api, url, ws, upload, scene, appIcon, PASSWORD, placeName: (lat, lon) => { for (const [k, v] of placeNames) { const [a, b] = k.split(',').map(Number); if (Math.abs(a - lat) < 0.003 && Math.abs(b - lon) < 0.004) return v; } return null; } };
})();
