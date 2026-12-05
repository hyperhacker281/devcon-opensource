// Rasterises the DevCon app icon (1024 px, opaque) without dependencies.
// Teal -> indigo gradient with a "linked devices" mark: a tablet outline, a phone overlapping it, and
// a link dot pair between them. Signed-distance shapes, 4x4 supersampling. Run: node ios/tools/make-icon.js
const fs = require('fs'), zlib = require('zlib'), path = require('path');
function crc32(b) { let c, t = []; for (let n = 0; n < 256; n++) { c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; t[n] = c >>> 0; }
  let crc = -1; for (const x of b) crc = (crc >>> 8) ^ t[(crc ^ x) & 255]; return (crc ^ -1) >>> 0; }
function chunk(type, data) { const l = Buffer.alloc(4); l.writeUInt32BE(data.length); const td = Buffer.concat([Buffer.from(type), data]); const c = Buffer.alloc(4); c.writeUInt32BE(crc32(td)); return Buffer.concat([l, td, c]); }
const rr = (x, y, cx, cy, w, h, r) => { const qx = Math.abs(x - cx) - w / 2 + r, qy = Math.abs(y - cy) - h / 2 + r; return Math.hypot(Math.max(qx, 0), Math.max(qy, 0)) + Math.min(Math.max(qx, qy), 0) - r; };
const seg = (x, y, ax, ay, bx, by) => { const px = x - ax, py = y - ay, dx = bx - ax, dy = by - ay; const h = Math.max(0, Math.min(1, (px * dx + py * dy) / (dx * dx + dy * dy))); return Math.hypot(px - dx * h, py - dy * h); };
const WHITE = [255, 255, 255];
function shade(x, y) { // 512 space -> [r,g,b]
  const t = Math.max(0, Math.min(1, (x * 0.55 + y * 0.45) / 512));
  const bg = [20 + (79 - 20) * t, 184 + (70 - 184) * t, 166 + (229 - 166) * t]; // teal-500 -> indigo-600
  const phone = rr(x, y, 352, 300, 128, 206, 26);
  if (phone <= 0) {
    if (phone > -16) return WHITE;                                  // phone outline
    if (Math.hypot(x - 352, y - 374) <= 9) return WHITE;            // phone home dot
    return bg;
  }
  if (phone < 16) return bg;                                       // gap around the phone
  const tablet = Math.abs(rr(x, y, 196, 196, 262, 192, 26)) - 8;   // tablet outline (16 px)
  if (tablet <= 0) return WHITE;
  // link: a bar under the tablet running to the phone, with a dot at each end
  const link = Math.min(seg(x, y, 136, 352, 236, 352) - 7, Math.hypot(x - 136, y - 352) - 15, Math.hypot(x - 236, y - 352) - 15);
  if (link <= 0) return WHITE;
  return bg;
}
function png(size) {
  const S = 4, raw = Buffer.alloc((size * 3 + 1) * size);
  for (let y = 0; y < size; y++) { raw[y * (size * 3 + 1)] = 0;
    for (let x = 0; x < size; x++) { const acc = [0, 0, 0];
      for (let sy = 0; sy < S; sy++) for (let sx = 0; sx < S; sx++) {
        const p = shade((x + (sx + .5) / S) * 512 / size, (y + (sy + .5) / S) * 512 / size);
        acc[0] += p[0]; acc[1] += p[1]; acc[2] += p[2]; }
      const o = y * (size * 3 + 1) + 1 + x * 3;
      raw[o] = acc[0] / (S * S); raw[o + 1] = acc[1] / (S * S); raw[o + 2] = acc[2] / (S * S); } }
  const ih = Buffer.alloc(13); ih.writeUInt32BE(size, 0); ih.writeUInt32BE(size, 4); ih[8] = 8; ih[9] = 2; // RGB, no alpha
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', ih), chunk('IDAT', zlib.deflateSync(raw)), chunk('IEND', Buffer.alloc(0))]);
}
const out = path.join(__dirname, '..', 'App', 'Assets.xcassets', 'AppIcon.appiconset', 'icon-1024.png');
fs.writeFileSync(out, png(1024));
console.log('wrote', out);
