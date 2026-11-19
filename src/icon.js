// Procedural app/tray icon (sun peeking behind a cloud), rendered into a BGRA bitmap.
const { nativeImage } = require('electron');

function render(size) {
  const buf = Buffer.alloc(size * size * 4);
  const s = size / 32;
  const circles = [[13, 19, 6.5], [19, 16, 8], [25, 20.5, 5.5]];
  const cloudSdf = (x, y) => {
    let d = Infinity;
    for (const [cx, cy, r] of circles) d = Math.min(d, Math.hypot(x - cx * s, y - cy * s) - r * s);
    const bx = Math.max(Math.abs(x - 19 * s) - 10 * s, Math.abs(y - 23 * s) - 3 * s); // flat bottom bar
    return Math.min(d, bx);
  };
  for (let py = 0; py < size; py++) for (let px = 0; px < size; px++) {
    const x = px + 0.5, y = py + 0.5;
    const sun = Math.hypot(x - 11 * s, y - 11 * s) - 7 * s;
    const cl = cloudSdf(x, y);
    const aSun = Math.min(1, Math.max(0, 0.5 - sun));
    const aCl = Math.min(1, Math.max(0, 0.5 - cl));
    // sun: warm yellow gradient; cloud: white over it
    let r = 255, g = 196 + 30 * (1 - y / size), b = 60, a = aSun;
    const cr = 248, cg = 250, cb = 255;
    r = r * (1 - aCl) + cr * aCl; g = g * (1 - aCl) + cg * aCl; b = b * (1 - aCl) + cb * aCl;
    a = aCl + a * (1 - aCl);
    // subtle cloud underside shade
    if (aCl > 0) { const sh = Math.max(0, (y / s - 18) / 10) * 40; r -= sh; g -= sh * 0.8; b -= sh * 0.4; }
    const i = (py * size + px) * 4;
    buf[i] = Math.round(b * a); buf[i + 1] = Math.round(g * a); buf[i + 2] = Math.round(r * a); buf[i + 3] = Math.round(a * 255);
  }
  return buf;
}

function appIcon(size = 32) {
  const img = nativeImage.createFromBitmap(render(size), { width: size, height: size });
  return img;
}

// Multi-size .ico (PNG-compressed entries, supported since Windows Vista) for shortcuts.
function writeIco(file, sizes = [16, 24, 32, 48, 64, 128, 256]) {
  const fs = require('fs');
  const pngs = sizes.map((n) => nativeImage.createFromBitmap(render(n), { width: n, height: n }).toPNG());
  const header = Buffer.alloc(6 + 16 * sizes.length);
  header.writeUInt16LE(0, 0); header.writeUInt16LE(1, 2); header.writeUInt16LE(sizes.length, 4);
  let offset = header.length;
  sizes.forEach((n, i) => {
    const e = 6 + i * 16;
    header.writeUInt8(n >= 256 ? 0 : n, e); header.writeUInt8(n >= 256 ? 0 : n, e + 1);
    header.writeUInt8(0, e + 2); header.writeUInt8(0, e + 3);
    header.writeUInt16LE(1, e + 4); header.writeUInt16LE(32, e + 6);
    header.writeUInt32LE(pngs[i].length, e + 8); header.writeUInt32LE(offset, e + 12);
    offset += pngs[i].length;
  });
  fs.writeFileSync(file, Buffer.concat([header, ...pngs]));
  return file;
}

module.exports = { appIcon, writeIco };
