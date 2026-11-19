// HTTP helper. Inside Electron we use net.fetch (Chromium network stack), which honours the
// system proxy settings; Node's built-in fetch ignores them. Falls back to global fetch in plain Node (tests).
let electronNet = null;
try {
  const e = require('electron');
  if (e && typeof e === 'object' && e.net && typeof e.net.fetch === 'function') electronNet = e.net;
} catch {}

function httpFetch(url, opts = {}) {
  if (electronNet) {
    const { app } = require('electron');
    if (app.isReady()) return electronNet.fetch(url, opts);
  }
  return fetch(url, opts);
}

async function getJson(url, { headers = {}, timeoutMs = 10000 } = {}) {
  const ctl = new AbortController();
  const t = setTimeout(() => ctl.abort(), timeoutMs);
  try {
    const r = await httpFetch(url, { headers, signal: ctl.signal });
    const body = await r.json().catch(() => null);
    return { ok: r.ok, status: r.status, body };
  } catch (e) {
    if (e.name === 'AbortError') throw new Error('请求超时');
    throw e;
  } finally { clearTimeout(t); }
}

module.exports = { httpFetch, getJson };
