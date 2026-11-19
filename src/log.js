// Small persistent diagnostics log: %APPDATA%\glass-weather\main.log (rotated at 512 KB to main.log.1).
// Startup steps, config load problems, crashes and renderer errors end up here, so a problem that only shows up
// at boot (autostart) can still be diagnosed afterwards. Never log secrets (API keys) or coordinates.
const fs = require('fs');
const path = require('path');

let file = null;
const MAX = 512 * 1024;

function init(dir) {
  file = path.join(dir, 'main.log');
  try {
    if (fs.existsSync(file) && fs.statSync(file).size > MAX) fs.renameSync(file, file + '.1');
  } catch {}
}

function fmt(a) {
  if (a instanceof Error) return a.stack || a.message;
  if (typeof a === 'object') { try { return JSON.stringify(a); } catch { return String(a); } }
  return String(a);
}

function log(...args) {
  const line = `${new Date().toISOString()} ${args.map(fmt).join(' ')}\n`;
  if (process.env.GW_LOG_STDOUT) process.stdout.write(line);
  if (!file) return;
  try { fs.appendFileSync(file, line); } catch {}
}

module.exports = { init, log };
