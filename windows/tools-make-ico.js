// Builds windows/devcon.ico (PNG-compressed entries 16-256 px) from the shared DevCon icon drawing
// in ios/tools/make-icon.js. Run: node windows/tools-make-ico.js
const fs = require('fs'), path = require('path');
const src = fs.readFileSync(path.join(__dirname, '..', 'ios', 'tools', 'make-icon.js'), 'utf8').split('\nconst out =')[0];
const png = new Function('require', src + '\nreturn png;')(require);
const sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
const imgs = sizes.map((s) => png(s));
const head = Buffer.alloc(6); head.writeUInt16LE(0, 0); head.writeUInt16LE(1, 2); head.writeUInt16LE(sizes.length, 4);
let offset = 6 + 16 * sizes.length;
const dir = sizes.map((s, i) => {
  const e = Buffer.alloc(16);
  e[0] = s >= 256 ? 0 : s; e[1] = s >= 256 ? 0 : s; e.writeUInt16LE(1, 4); e.writeUInt16LE(24, 6);
  e.writeUInt32LE(imgs[i].length, 8); e.writeUInt32LE(offset, 12); offset += imgs[i].length; return e;
});
fs.writeFileSync(path.join(__dirname, 'devcon.ico'), Buffer.concat([head, ...dir, ...imgs]));
console.log('devcon.ico', sizes.join(','));
