// User configuration: locations, weights, glass settings, QWeather host + encrypted key.
// Stored in %APPDATA%\glass-weather\config.json — outside the program folder, so updates / moving the app keep it.
// Safety: atomic writes, one rolling .bak, corrupt files are kept aside (never overwritten), versioned migrations.
const fs = require('fs');
const path = require('path');
const { writeFileAtomic: writeAtomic } = require('./core/fsx');

const SCHEMA_VERSION = 2;

const DEFAULTS = {
  schemaVersion: SCHEMA_VERSION,
  locations: [],              // [{id, name, lat, lon, region: 'CN'|'OTHER', desc, kind: 'search'|'coord'}] in display order
  homeId: null,               // the starred location: refreshed most often, shown on startup
  qweather: { host: '', keyEnc: '' },
  weights: { qw: 1, om_best: 1, om_cma: 1, om_ecmwf: 1, om_gfs: 1, om_icon: 1, om_jma: 1 },
  glass: { blur: 4, refraction: 1, dispersion: 0.14, tint: 0.07, dark: 0.35, fadeLocked: true },
  providers: {},
  refreshMinutes: 15,
  locked: false,
  expanded: false,
  cityIndex: 0,
  position: null,             // {x, y} window position (DIP)
  autostart: false,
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
};

const lazyElectron = () => { try { return require('electron'); } catch { return {}; } };
const isObj = (v) => v && typeof v === 'object' && !Array.isArray(v);

function readJson(file) {
  return JSON.parse(fs.readFileSync(file, 'utf8'));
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
    this.dirty = false;         // true once something should be written
    let saved = {};
    cleanTemps(this.dir);

    if (fs.existsSync(this.file)) {
      try { saved = readJson(this.file); if (!isObj(saved)) throw new Error('not an object'); }
      catch {
        // keep the broken file for inspection/recovery; never write over it
        try { fs.renameSync(this.file, `${this.file}.corrupt-${Date.now()}`); } catch {}
        saved = this.loadBackup();
      }
    } else if (fs.existsSync(this.file + '.bak')) {
      saved = this.loadBackup();
    }

    const loadedSomething = Object.keys(saved).length > 0;
    const m = migrate(saved);
    if (m.migrated && fs.existsSync(this.file)) {
      try { fs.copyFileSync(this.file, `${this.file}.v${m.from}.bak`); } catch {}
    }
    saved = m.data;

    this.data = {
      ...DEFAULTS, ...saved,
      qweather: { ...DEFAULTS.qweather, ...(saved.qweather || {}) },
      weights: { ...DEFAULTS.weights, ...(saved.weights || {}) },
      glass: { ...DEFAULTS.glass, ...(saved.glass || {}) },
      providers: { ...DEFAULTS.providers, ...(saved.providers || {}) },
    };
    // persist a migration or a restore right away; a fresh start or a defaults-recovery waits for the first real change
    if ((m.migrated && loadedSomething) || this.recovered === 'backup') this.save();
  }

  loadBackup() {
    try {
      const b = readJson(this.file + '.bak');
      if (!isObj(b)) throw new Error('not an object');
      this.recovered = 'backup';
      return b;
    } catch {
      this.recovered = 'defaults';
      return {};
    }
  }

  get() { return this.data; }

  set(patch) {
    for (const [k, v] of Object.entries(patch)) {
      if (isObj(v) && isObj(DEFAULTS[k])) this.data[k] = { ...this.data[k], ...v };
      else this.data[k] = v;
    }
    this.save();
  }

  save() {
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
    d.recovered = this.recovered;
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
