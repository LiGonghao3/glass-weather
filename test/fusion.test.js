// node test/fusion.test.js — robustness checks for the fusion engine (no network, no Electron)
const assert = require('node:assert');
const { fuse, fuseNumber, staleFactor } = require('../src/core/fusion/fuse');
const { applyNowcast } = require('../src/core/fusion/nowcast');

let passed = 0;
const t = (name, fn) => { fn(); passed++; console.log('ok -', name); };

// QWeather dominates the CN current weights; the others are models around 21°
const models = [['om_best', 21.3], ['om_cma', 20.0], ['om_ecmwf', 21.3], ['om_gfs', 22.3], ['om_icon', 19.5], ['om_jma', 21.4]];
const src = (source, temp, extra = {}) => ({ source, label: source, current: { temp, humidity: 70, wind: 10, windDeg: 90, cat: 'cloudy' }, hourly: [], daily: [], ...extra });
const run = (qw, opts = {}) => fuse([...models.map(([s, v]) => src(s, v)), ...(qw === undefined ? [] : [src('qw', qw, opts.qwExtra)])], { region: 'CN', now: Date.UTC(2026, 10, 19, 6), tzOffset: 8 * 3600 });

t('normal: QWeather close to models is kept and pulls the result', () => {
  const r = run(20.4);
  assert.ok(Math.abs(r.current.temp - 20.75) < 0.5, r.current.temp);
  assert.equal(r.sources.find(s => s.source === 'qw').status, 'ok');
});

t('broken dominant source (35°) is rejected, result stays near the models', () => {
  const r = run(35);
  assert.ok(r.current.temp > 20 && r.current.temp < 22, `got ${r.current.temp}`);
  assert.equal(r.sources.find(s => s.source === 'qw').status, 'rejected');
});

t('two models agreeing with each other are a real second opinion, not outliers', () => {
  const r = fuseNumber([['om_cma', 4.3], ['om_ecmwf', 4.9], ['om_gfs', 4.6], ['om_best', 4.9], ['om_icon', 0.5], ['om_jma', 0.6]].map(([s, v]) => ({ v, w: 1, s })), 'temp');
  assert.deepEqual(r.rejected, []); assert.equal(r.n, 6); assert.ok(r.spread > 1.5, `spread ${r.spread}`);
});

t('impossible value (999°) is rejected by the sanity range even with only 2 sources', () => {
  const r = fuseNumber([{ v: 999, w: 6, s: 'qw' }, { v: 21, w: 1, s: 'om_best' }], 'temp');
  assert.equal(r.value, 21); assert.deepEqual(r.rejected, ['qw']);
});

t('missing dominant source: result barely moves', () => {
  const a = run(20.4).current.temp, b = run(undefined).current.temp;
  assert.ok(Math.abs(a - b) < 0.6, `${a} vs ${b}`);
});

t('failed source is reported as failed, not-applicable as na', () => {
  const r = fuse([src('om_best', 21), src('om_gfs', 22), { source: 'qw', label: '和风', error: 'HTTP 500' }, { source: 'om_cma', label: 'CMA', na: true, reason: 'x' }], { region: 'OTHER' });
  assert.equal(r.sources.find(s => s.source === 'qw').status, 'failed');
  assert.equal(r.sources.find(s => s.source === 'om_cma').status, 'na');
});

t('stale source weight decays with age and is reported as stale', () => {
  assert.equal(staleFactor(0, 'current'), 1);
  assert.ok(Math.abs(staleFactor(45 * 60e3, 'current') - 0.5) < 1e-9);
  assert.equal(staleFactor(3 * 3600e3, 'current'), 0);
  const r = run(20.4, { qwExtra: { staleAgeMs: 45 * 60e3 } });
  const q = r.sources.find(s => s.source === 'qw');
  assert.equal(q.status, 'stale'); assert.equal(q.weight, 1.5); assert.equal(q.ageMin, 45);
});

t('sources of one model family split one vote', () => {
  const S = [src('om_ecmwf', 20, { upstream: 'ecmwf' }), src('om_knmi', 23, { upstream: 'harmonie' }), src('om_dmi', 23, { upstream: 'harmonie' }), src('om_metno', 23, { upstream: 'harmonie' })];
  const r = fuse(S, { region: 'OTHER' });
  assert.ok(Math.abs(r.current.temp - 21.5) < 1e-9, `got ${r.current.temp}`);   // 1 vote ECMWF + 1 vote HARMONIE
  assert.ok(Math.abs(r.sources.find(s => s.source === 'om_ecmwf').share - 0.5) < 1e-9);
});

t('report is sorted by share, shares of kept sources sum to 1', () => {
  const r = run(20.4);
  const shares = r.sources.map(s => s.share);
  assert.deepEqual(shares, [...shares].sort((a, b) => b - a));
  assert.ok(Math.abs(shares.reduce((a, b) => a + b, 0) - 1) < 1e-9);
  assert.equal(r.sources[0].source, 'qw');
});

t('nowcast: rain falling now overrides a dry condition, not a wet one', () => {
  const now = Date.UTC(2026, 10, 19, 6);
  const mins = (arr) => ({ items: arr.map(([dt, precip, type]) => ({ t: now + dt * 60e3, precip, type })) });
  const sunny = { temp: 3, cat: 'clear', catZh: '晴' };
  assert.equal(applyNowcast(sunny, mins([[0, 0], [5, 0], [10, 0]]), now), sunny);
  assert.equal(applyNowcast(sunny, mins([[0, 0.05, 'snow'], [5, 0.1, 'snow']]), now).cat, 'lightSnow');
  assert.equal(applyNowcast({ temp: 15, cat: 'partly' }, mins([[0, 0.3, 'rain']]), now).cat, 'rain');
  assert.equal(applyNowcast({ temp: 15, cat: 'partly' }, mins([[40, 0.3, 'rain']]), now).cat, 'partly');
  const wet = { temp: 15, cat: 'thunder' };
  assert.equal(applyNowcast(wet, mins([[0, 0.1, 'rain']]), now), wet);
});

t('per-horizon shares: a short-range model drops out of days 3–7', () => {
  const now = Date.UTC(2026, 10, 19, 0);
  const hours = (n) => Array.from({ length: n }, (_, i) => ({ t: now + i * 3600e3, temp: 10 }));
  const days = (n) => Array.from({ length: n }, (_, i) => ({ date: new Date(now + i * 864e5).toISOString().slice(0, 10), max: 12, min: 5 }));
  const S = [
    { source: 'om_ecmwf', label: 'E', upstream: 'ecmwf', current: { temp: 10 }, hourly: hours(168), daily: days(7) },
    { source: 'om_knmi', label: 'K', upstream: 'harmonie', current: { temp: 10 }, hourly: hours(60), daily: days(2) },
  ];
  const r = fuse(S, { region: 'OTHER', now, tzOffset: 0 });
  const k = r.sources.find(s => s.source === 'om_knmi');
  assert.ok(Math.abs(k.shares.h48 - 0.5) < 1e-9, k.shares.h48);
  assert.equal(k.shares.d37, 0);
  assert.equal(r.sources.find(s => s.source === 'om_ecmwf').shares.d37, 1);
});

console.log(`\n${passed} passed`);
