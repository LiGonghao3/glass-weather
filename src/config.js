// User configuration: locations, weights, glass settings, QWeather host + encrypted key.
// Stored in %APPDATA%\glass-weather\config.json — outside the program folder, so updates / moving the app keep it.
// Safety: atomic writes, one rolling .bak, corrupt files are kept aside (never overwritten), versioned migrations.
const fs = require('fs');
const path = require('path');
const { writeFileAtomic: writeAtomic } = require('./core/fsx');

const SCHEMA_VERSION = 3;

const DEFAULTS = {
  schemaVersion: SCHEMA_VERSION,
  locations: [],              // [{id, name, lat, lon, region: 'CN'|'OTHER', desc, kind: 'search'|'coord'}] in display order
  homeId: null,               // the starred location: refreshed most often, shown on startup
  qweather: { host: '', keyEnc: '' },
  weights: { qw: 1, om_best: 1, om_cma: 1, om_ecmwf: 1, om_gfs: 1, om_icon: 1, om_jma: 1 },
  glass: { blur: 4, refraction: 1, dispersion: 0.14, tint: 0.07, dark: 0.35, fadeLocked: true },
  providers: {},
  refreshMinutes: 15,
  positionLocked: false,      // prevent accidental dragging (like Rainmeter's "Draggable" off)
  clickThrough: false,        // mouse passes through the card; only used on the "always on top" layer
  expanded: false,
  cityIndex: 0,
  position: null,             // {x, y} window position (DIP)
  autostart: false,
  layer: 'desktop',           // 'desktop' | 'normal' | 'top'
  trayHintShown: false,       // first-run balloon "the icon is in the ^ overflow" shown once
};

// fromVersion -> fn(data) returning data at fromVersion + 1. A file without schemaVersion is version 1.
const MIGRATIONS = {
  1: (d) => {
    // v0.1 {home, cities} -> {locations, homeId}
    if (!d.locations && ('home' in d || 'cities' in d)) {
      d.locations = [];
      if (d.home) { d.locations.push({ ...d.home, id: 'home', kind: d.home.desc === '手动坐标' ? 'coord' : 'search' }); d.homeId = 'home'; }
      for (const c of d.cities || []) d.locations.push({ ...c, kind: 'search' });
    }
    delete d.home; delete d.cities;
    return d;
  },
  // v2 -> v3: the card's lock button (= click-through) became two separate settings
  2: (d) => {
    if ('locked' in d) { d.clickThrough = !!d.locked; delete d.locked; }
    return d;
  },
};

const lazyElectron = () => { try { return require('electron'); } catch { return {}; } };
const isObj = (v) => v && typeof v === 'object' && !Array.isArray(v);

function readJson(file) {
  return JSON.parse(fs.readFileSync(file, 'utf8'));
}

const sleepSync = (ms) => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
const TRANSIENT = new Set(['EBUSY', 'EPERM', 'EACCES', 'EAGAIN', 'EMFILE', 'ENFILE', 'UNKNOWN']);

// Reading can fail for two very different reasons: the file is broken (bad JSON) or the file is temporarily not
// readable (antivirus / indexer holding it right after boot, permissions). Only the first one is "corrupt".
// -> { ok: true, data } | { ok: false, kind: 'missing' | 'io' | 'corrupt', error }
function readJsonSafe(file, tries = 12) {
  let text, lastErr;
  for (let i = 0; i < tries; i++) {
    try { text = fs.readFileSync(file, 'utf8'); lastErr = null; break; }
    catch (e) {
      lastErr = e;
      if (e.code === 'ENOENT') return { ok: false, kind: 'missing', error: e };
      if (!TRANSIENT.has(e.code)) break;
      sleepSync(Math.min(100 * (i + 1), 400));
    }
  }
  if (lastErr) return { ok: false, kind: 'io', error: lastErr };
  try {
    // tolerate a UTF-8 BOM (Notepad / PowerShell add one when the file is edited by hand)
    const data = JSON.parse(text.charCodeAt(0) === 0xfeff ? text.slice(1) : text);
    return isObj(data) ? { ok: true, data } : { ok: false, kind: 'corrupt', error: new Error('not an object') };
  } catch (e) { return { ok: false, kind: 'corrupt', error: e }; }
}

function cleanTemps(dir) {
  try { for (const f of fs.readdirSync(dir)) if (/^config\.json\.tmp-/.test(f)) fs.unlinkSync(path.join(dir, f)); } catch {}
}

function migrate(d) {
  let v = Number.isInteger(d.schemaVersion) ? d.schemaVersion : 1;
  const from = v;
  while (v < SCHEMA_VERSION && MIGRATIONS[v]) { d = MIGRATIONS[v](d); v++; }
  d.schemaVersion = Math.max(v, d.schemaVersion || 0);
  return { data: d, from, migrated: from < SCHEMA_VERSION };
}

class Config {
  constructor({ dir } = {}) {
    this.dir = dir || lazyElectron().app.getPath('userData');
    this.file = path.join(this.dir, 'config.json');
    this.recovered = null;      // null | 'backup' | 'defaults'
    this.fresh = false;         // no config existed at all (first run)
    this.unreadable = null;     // error code while config.json exists but can't be read → never write over it
    this.pending = [];          // changes made while unreadable, re-applied once the file can be read
    this.loadLog = [];          // what happened during load (for main.log)
    cleanTemps(this.dir);
    this.data = this.build(this.load());
  }

  load() {
    const main = readJsonSafe(this.file);
    if (main.ok) return main.data;
    this.loadLog.push(`config.json: ${main.kind} (${main.error && (main.error.code || main.error.message)})`);
    if (main.kind === 'corrupt') {
      // keep the broken file for inspection/recovery; never write over it
      try { fs.renameSync(this.file, `${this.file}.corrupt-${Date.now()}`); } catch {}
    }
    if (main.kind === 'io') this.unreadable = main.error.code || 'io';
    const bak = readJsonSafe(this.file + '.bak');
    if (bak.ok) { this.recovered = 'backup'; return bak.data; }
    if (bak.kind !== 'missing') this.loadLog.push(`config.json.bak: ${bak.kind}`);
    if (main.kind === 'missing' && bak.kind === 'missing') { this.fresh = true; return {}; }
    this.recovered = 'defaults';
    return {};
  }

  build(saved) {
    const loadedSomething = Object.keys(saved).length > 0;
    const m = migrate(saved);
    if (m.migrated && !this.unreadable && fs.existsSync(this.file)) {
      try { fs.copyFileSync(this.file, `${this.file}.v${m.from}.bak`); } catch {}
    }
    saved = m.data;
    const data = {
      ...DEFAULTS, ...saved,
      qweather: { ...DEFAULTS.qweather, ...(saved.qweather || {}) },
      weights: { ...DEFAULTS.weights, ...(saved.weights || {}) },
      glass: { ...DEFAULTS.glass, ...(saved.glass || {}) },
      providers: { ...DEFAULTS.providers, ...(saved.providers || {}) },
    };
    this.data = data;
    // persist a migration or a restore right away; a fresh start or a defaults-recovery waits for the first real change
    if (!this.unreadable && ((m.migrated && loadedSomething) || this.recovered === 'backup')) this.save();
    return data;
  }

  // While config.json exists but couldn't be read, call this periodically. Returns true once it loaded.
  retryLoad() {
    if (!this.unreadable) return true;
    const main = readJsonSafe(this.file, 3);
    if (!main.ok) return false;
    this.unreadable = null; this.recovered = null;
    const pending = this.pending; this.pending = [];
    this.build(main.data);
    for (const p of pending) this.set(p);
    this.loadLog.push(`config.json readable again, ${pending.length} pending change(s) applied`);
    return true;
  }

  get() { return this.data; }

  set(patch) {
    if (this.unreadable) this.pending.push(JSON.parse(JSON.stringify(patch)));
    for (const [k, v] of Object.entries(patch)) {
      if (isObj(v) && isObj(DEFAULTS[k])) this.data[k] = { ...this.data[k], ...v };
      else this.data[k] = v;
    }
    this.save();
  }

  save() {
    if (this.unreadable) return;   // never replace a config file we could not read
    try {
      fs.mkdirSync(this.dir, { recursive: true });
      // roll the previous good file into .bak before replacing it
      if (fs.existsSync(this.file)) {
        try { readJson(this.file); fs.copyFileSync(this.file, this.file + '.bak'); } catch {}
      }
      writeAtomic(this.file, JSON.stringify(this.data, null, 2));
      this.dirty = false;
    } catch (e) { console.error('config save failed', e); }
  }

  // API key is stored encrypted with Windows DPAPI via safeStorage (tied to this Windows account).
  setQWeatherKey(key) {
    let enc = '';
    if (key) {
      const ss = lazyElectron().safeStorage;
      enc = ss && ss.isEncryptionAvailable()
        ? 'dpapi:' + ss.encryptString(key).toString('base64')
        : 'plain:' + Buffer.from(key).toString('base64');
    }
    this.data.qweather = { ...this.data.qweather, keyEnc: enc };
    this.save();
  }

  getQWeatherKey() {
    const e = this.data.qweather.keyEnc || '';
    try {
      if (e.startsWith('dpapi:')) return lazyElectron().safeStorage.decryptString(Buffer.from(e.slice(6), 'base64'));
      if (e.startsWith('plain:')) return Buffer.from(e.slice(6), 'base64').toString();
    } catch {}
    return '';
  }

  qweather() {
    const host = this.data.qweather.host, key = this.getQWeatherKey();
    return host && key ? { host, key } : null;
  }

  // what renderers may see (never the key itself)
  public() {
    const d = JSON.parse(JSON.stringify(this.data));
    d.qweather = { host: d.qweather.host, hasKey: !!d.qweather.keyEnc };
    d.recovered = this.unreadable ? 'unreadable' : this.recovered;
    return d;
  }

  // settings export: everything except the encrypted key (it only decrypts on this Windows account anyway)
  exportData() {
    const d = JSON.parse(JSON.stringify(this.data));
    delete d.qweather.keyEnc;
    delete d.position;
    return { ...d, schemaVersion: SCHEMA_VERSION, exportedAt: new Date().toISOString(), app: 'glass-weather' };
  }

  importData(obj) {
    if (!isObj(obj) || !Array.isArray(obj.locations)) return { ok: false, error: '不是有效的配置文件' };
    const bad = obj.locations.find((l) => !isObj(l) || !Number.isFinite(l.lat) || !Number.isFinite(l.lon) || Math.abs(l.lat) > 90 || Math.abs(l.lon) > 180);
    if (bad) return { ok: false, error: '地点数据有误（经纬度无效）' };
    if (Number.isInteger(obj.schemaVersion) && obj.schemaVersion > SCHEMA_VERSION) return { ok: false, error: '配置来自更新版本的程序，请先升级' };
    const { data } = migrate(JSON.parse(JSON.stringify(obj)));
    delete data.exportedAt; delete data.app; delete data.position;
    const keyEnc = this.data.qweather.keyEnc;
    this.set(data);
    this.data.qweather = { ...this.data.qweather, keyEnc };
    this.save();
    return { ok: true };
  }
}

module.exports = { Config, DEFAULTS, SCHEMA_VERSION, MIGRATIONS };
