// node test/config.test.js — config persistence must never lose user settings (no Electron needed)
const assert = require('node:assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { Config, SCHEMA_VERSION } = require('../src/config');

let passed = 0;
const t = (name, fn) => { fn(); passed++; console.log('ok -', name); };
const tmp = () => fs.mkdtempSync(path.join(os.tmpdir(), 'gw-config-'));
const file = (dir, name = 'config.json') => path.join(dir, name);
const write = (dir, obj, name) => fs.writeFileSync(file(dir, name), typeof obj === 'string' ? obj : JSON.stringify(obj));
const read = (dir, name) => JSON.parse(fs.readFileSync(file(dir, name), 'utf8'));
const loc = (id, lat = 39.90, lon = 116.40) => ({ id, name: id, lat, lon, region: 'CN', kind: 'coord' });

t('fresh dir: defaults, nothing written until a change', () => {
  const d = tmp(); const c = new Config({ dir: d });
  assert.deepEqual(c.get().locations, []); assert.equal(c.recovered, null);
  assert.ok(!fs.existsSync(file(d)));
  c.set({ locations: [loc('a')] });
  assert.equal(read(d).locations[0].id, 'a'); assert.equal(read(d).schemaVersion, SCHEMA_VERSION);
});

t('round trip and .bak rolls on the second save', () => {
  const d = tmp(); const c = new Config({ dir: d });
  c.set({ locations: [loc('a')] });
  assert.ok(!fs.existsSync(file(d, 'config.json.bak')));
  c.set({ homeId: 'a' });
  assert.equal(read(d, 'config.json.bak').homeId, null);
  assert.equal(new Config({ dir: d }).get().homeId, 'a');
  assert.ok(!fs.readdirSync(d).some((f) => f.includes('.tmp-')), 'no temp files left');
});

t('corrupt config.json: restored from .bak, broken file kept aside', () => {
  const d = tmp(); const c = new Config({ dir: d });
  c.set({ locations: [loc('a')] }); c.set({ homeId: 'a' });   // .bak now has location a
  write(d, '{"locations": [ {"id": "a", ');                    // simulate a half-written file
  const r = new Config({ dir: d });
  assert.equal(r.recovered, 'backup'); assert.equal(r.get().locations[0].id, 'a');
  assert.ok(fs.readdirSync(d).some((f) => f.startsWith('config.json.corrupt-')));
  assert.equal(read(d).locations[0].id, 'a', 'restored file written');
});

t('corrupt with no backup: defaults in memory, nothing overwritten', () => {
  const d = tmp(); write(d, 'garbage');
  const r = new Config({ dir: d });
  assert.equal(r.recovered, 'defaults'); assert.deepEqual(r.get().locations, []);
  assert.ok(!fs.existsSync(file(d)), 'no defaults written over anything');
  const kept = fs.readdirSync(d).find((f) => f.startsWith('config.json.corrupt-'));
  assert.equal(fs.readFileSync(path.join(d, kept), 'utf8'), 'garbage');
});

t('missing config.json but .bak present: restored', () => {
  const d = tmp(); write(d, { schemaVersion: 2, locations: [loc('b')], homeId: 'b' }, 'config.json.bak');
  const r = new Config({ dir: d });
  assert.equal(r.recovered, 'backup'); assert.equal(r.get().homeId, 'b');
});

t('v0.1 {home, cities} migrates to locations, original kept as .v1.bak', () => {
  const d = tmp();
  write(d, { home: { name: '家', lat: 39.90, lon: 116.40, region: 'CN', desc: '手动坐标' }, cities: [{ id: 'c1', name: '成都', lat: 30.66, lon: 104.06, region: 'CN' }], locked: true });
  const c = new Config({ dir: d });
  assert.deepEqual(c.get().locations.map((l) => [l.id, l.kind]), [['home', 'coord'], ['c1', 'search']]);
  assert.equal(c.get().homeId, 'home'); assert.equal(c.get().clickThrough, true, 'old lock = click-through');
  assert.equal(read(d).schemaVersion, SCHEMA_VERSION); assert.ok(!('home' in read(d))); assert.ok(!('locked' in read(d)));
  assert.ok(read(d, 'config.json.v1.bak').home);
});

t('file with locations but no schemaVersion is migrated to the current version, data unchanged', () => {
  const d = tmp(); write(d, { locations: [loc('a')], homeId: 'a' });
  const c = new Config({ dir: d });
  assert.equal(read(d).schemaVersion, SCHEMA_VERSION); assert.equal(c.get().homeId, 'a');
});

t('unknown keys and newer schema versions are preserved, not migrated', () => {
  const d = tmp(); write(d, { schemaVersion: 99, locations: [loc('a')], futureThing: { x: 1 } });
  const c = new Config({ dir: d }); c.set({ positionLocked: true });
  assert.equal(read(d).schemaVersion, 99); assert.deepEqual(read(d).futureThing, { x: 1 });
});

t('export has no key; import validates and keeps the existing key', () => {
  const d = tmp(); const c = new Config({ dir: d });
  c.set({ locations: [loc('a')], homeId: 'a' }); c.setQWeatherKey('secret-key');
  const ex = c.exportData();
  assert.ok(!('keyEnc' in ex.qweather)); assert.ok(!JSON.stringify(ex).includes('secret'));
  assert.equal(c.importData({ locations: 'x' }).ok, false);
  assert.equal(c.importData({ locations: [{ id: 'z', lat: 'north', lon: 1 }] }).ok, false);
  assert.equal(c.importData({ ...ex, locations: [loc('z', 35.7, 139.7)], homeId: 'z' }).ok, true);
  const r = new Config({ dir: d });
  assert.equal(r.get().homeId, 'z'); assert.equal(r.getQWeatherKey(), 'secret-key');
});

t('unreadable config.json (I/O error, not bad JSON): never overwritten, recovered later', () => {
  const d = tmp(); const c = new Config({ dir: d });
  c.set({ locations: [loc('a')], homeId: 'a' }); c.set({ locked: true });
  // make config.json unreadable: replace it by a directory (read fails with an I/O error)
  const good = fs.readFileSync(file(d), 'utf8');
  fs.rmSync(file(d)); fs.mkdirSync(file(d));
  const r = new Config({ dir: d });
  assert.ok(r.unreadable, 'flagged unreadable'); assert.equal(r.fresh, false);
  assert.equal(r.get().homeId, 'a', 'falls back to the backup in memory');
  r.set({ cityIndex: 1 });                                   // must not write while unreadable
  assert.ok(fs.statSync(file(d)).isDirectory(), 'nothing written over it');
  assert.equal(r.public().recovered, 'unreadable');
  assert.equal(r.retryLoad(), false);
  fs.rmdirSync(file(d)); fs.writeFileSync(file(d), good);     // the file becomes readable again
  assert.equal(r.retryLoad(), true);
  assert.equal(r.get().locked, true, 'real file content loaded');
  assert.equal(r.get().cityIndex, 1, 'change made meanwhile re-applied');
  assert.equal(read(d).cityIndex, 1, 'and saved');
});

t('fresh start is only when no config and no backup exist', () => {
  const d = tmp(); assert.equal(new Config({ dir: d }).fresh, true);
  write(d, { schemaVersion: 2, locations: [] }); assert.equal(new Config({ dir: d }).fresh, false);
});

t('v2 lock setting becomes click-through; position lock starts off', () => {
  const d = tmp(); write(d, { schemaVersion: 2, locations: [loc('a')], homeId: 'a', locked: true });
  const c = new Config({ dir: d });
  assert.equal(c.get().clickThrough, true); assert.equal(c.get().positionLocked, false); assert.ok(!('locked' in c.get()));
  assert.ok(fs.existsSync(file(d, 'config.json.v2.bak')));
});

t('a UTF-8 BOM (file edited in Notepad) is not treated as corruption', () => {
  const d = tmp(); fs.writeFileSync(file(d), '﻿' + JSON.stringify({ schemaVersion: 2, locations: [loc('a')], homeId: 'a', layer: 'top' }));
  const c = new Config({ dir: d });
  assert.equal(c.recovered, null); assert.equal(c.get().layer, 'top'); assert.equal(c.get().homeId, 'a');
});

console.log(`\n${passed} passed`);
