// node test/providers.test.js — offline checks for local providers + selection (no network, no Electron)
const assert = require('node:assert');
const fs = require('fs');
const path = require('path');
const { CATEGORIES, dailyCat, fromWmo } = require('../src/core/codes');
const hko = require('../src/core/providers/hko');
const nws = require('../src/core/providers/nws');
const brightsky = require('../src/core/providers/brightsky');
const registry = require('../src/core/providers/registry');
const metar = require('../src/core/providers/metar');
const om = require('../src/core/providers/openmeteo');
const owm = require('../src/core/providers/owm');
const tomorrow = require('../src/core/providers/tomorrow');
const weatherapi = require('../src/core/providers/weatherapi');

let passed = 0;
const t = (name, fn) => { fn(); passed++; console.log('ok -', name); };

const fixture = (name) => JSON.parse(fs.readFileSync(path.join(__dirname, 'fixtures', name), 'utf8'));
const validCat = (cat) => assert.ok(cat == null || Object.prototype.hasOwnProperty.call(CATEGORIES, cat), `invalid cat ${cat}`);
const H = 3600e3;

function checkCurrent(c) {
  assert.ok(c, 'current exists');
  for (const k of ['time', 'temp', 'feels', 'humidity', 'wind', 'windDeg', 'gust', 'pressure', 'precip', 'cat', 'isDay']) {
    assert.ok(k in c, `current.${k}`);
  }
  validCat(c.cat);
}

function checkHourly(h) {
  for (const k of ['t', 'temp', 'humidity', 'feels', 'cat', 'pop', 'precip', 'pressure', 'wind', 'windDeg', 'gust', 'isDay']) {
    assert.ok(k in h, `hourly.${k}`);
  }
  assert.ok(Number.isFinite(h.t), 'hourly t is epoch ms');
  validCat(h.cat);
}

// ------------------------------------------------------------------ HKO
const rhr = fixture('hko-rhrread.json');
const fnd = fixture('hko-fnd.json');

t('HKO current: shapes, °C, % and icon -> cat', () => {
  const c = hko.parseRhrread(rhr);
  checkCurrent(c);
  assert.equal(c.temp, 20);
  assert.equal(c.humidity, 73);
  assert.equal(c.cat, 'overcast'); // icon 60
  assert.ok(Number.isFinite(c.time));
});

t('HKO current: Observatory station preferred, median fallback', () => {
  const j = {
    temperature: { data: [{ place: '甲', value: 10 }, { place: '香港天文台', value: 21 }, { place: '乙', value: 30 }] },
    humidity: { data: [{ place: '甲', value: 50 }, { place: '乙', value: 70 }, { place: '丙', value: 90 }] },
    icon: [50], updateTime: '2026-11-19T14:00:00+08:00',
  };
  const c = hko.parseRhrread(j);
  assert.equal(c.temp, 21);
  assert.equal(c.humidity, 70);
  assert.equal(c.cat, 'clear');
  const only = hko.parseRhrread({
    temperature: { data: [{ place: '甲', value: 10 }, { place: '乙', value: 20 }, { place: '丙', value: 30 }] },
    humidity: { data: [] }, icon: [64], updateTime: '2026-11-19T14:00:00+08:00',
  });
  assert.equal(only.temp, 20, 'median of all temperatures');
  assert.equal(only.humidity, null);
  assert.equal(only.cat, 'heavyRain');
});

t('HKO icon codes and PSR -> pop', () => {
  const map = { 50: 'clear', 51: 'few', 52: 'partly', 53: 'shower', 54: 'shower', 60: 'overcast', 61: 'overcast',
    62: 'lightRain', 63: 'rain', 64: 'heavyRain', 65: 'thunder', 70: 'clear', 77: 'clear', 80: null,
    81: null, 82: null, 83: 'fog', 84: 'fog', 85: 'haze', 90: null, 91: null, 92: null,
    93: null, 99: 'overcast' };   // 80–82, 90–93: wind, humidity, temperature notes, no vote on the sky
  for (const [code, cat] of Object.entries(map)) assert.equal(hko.hkoIconToCat(Number(code)), cat, `icon ${code}`);
  assert.equal(hko.psrToPop('高'), 80);
  assert.equal(hko.psrToPop('中高'), 60);
  assert.equal(hko.psrToPop('中'), 45);
  assert.equal(hko.psrToPop('中低'), 25);
  assert.equal(hko.psrToPop('低'), 10);
  assert.equal(hko.psrToPop('未知'), null);
});

t('HKO daily forecast: local dates, max/min, cat, pop, no hourly', () => {
  const days = hko.parseFnd(fnd);
  assert.equal(days.length, fnd.weatherForecast.length);
  for (const d of days) {
    assert.match(d.date, /^\d{4}-\d{2}-\d{2}$/);
    assert.ok(Number.isFinite(d.max) && Number.isFinite(d.min));
    assert.ok(d.max >= d.min);
    validCat(d.cat);
    assert.ok(d.pop == null || (d.pop >= 0 && d.pop <= 100));
    assert.equal(d.sunrise, null); assert.equal(d.uv, null);
  }
  assert.equal(days[0].date, '2026-11-20');
  assert.equal(days[0].pop, 10); // PSR 低
});

// ------------------------------------------------------------------ NWS
const nwsHourly = fixture('nws-hourly.json');
const nwsStations = fixture('nws-stations.json');
const nwsLatest = fixture('nws-latest.json');

t('NWS compass -> degrees and wind speed parsing', () => {
  assert.equal(nws.compassToDeg('N'), 0);
  assert.equal(nws.compassToDeg('NNE'), 22.5);
  assert.equal(nws.compassToDeg('W'), 270);
  assert.equal(nws.compassToDeg('ESE'), 112.5);
  assert.equal(nws.compassToDeg('nw'), 315);
  assert.equal(nws.compassToDeg('VRB'), null);
  assert.equal(nws.parseWindSpeed('15 km/h'), 15);
  assert.equal(nws.parseWindSpeed('10 to 20 km/h'), 15);
  assert.equal(nws.parseWindSpeed('5 to 15 km/h'), 10);
  assert.equal(nws.parseWindSpeed('Calm'), 0);
  assert.equal(nws.parseWindSpeed(''), null);
});

t('NWS shortForecast keywords (first match wins)', () => {
  assert.equal(nws.shortForecastToCat('Thunderstorms Likely'), 'thunder');
  assert.equal(nws.shortForecastToCat('Blizzard'), 'blizzard');
  assert.equal(nws.shortForecastToCat('Heavy Snow'), 'heavySnow');
  assert.equal(nws.shortForecastToCat('Snow Showers'), 'lightSnow');
  assert.equal(nws.shortForecastToCat('Sleet And Freezing Rain'), 'freezing');
  assert.equal(nws.shortForecastToCat('Heavy Rain'), 'heavyRain');
  assert.equal(nws.shortForecastToCat('Rain Showers'), 'shower');
  assert.equal(nws.shortForecastToCat('Rain'), 'rain');
  assert.equal(nws.shortForecastToCat('Drizzle'), 'drizzle');
  assert.equal(nws.shortForecastToCat('Fog'), 'fog');
  assert.equal(nws.shortForecastToCat('Haze'), 'haze');
  assert.equal(nws.shortForecastToCat('Mostly Cloudy'), 'overcast');
  assert.equal(nws.shortForecastToCat('Cloudy'), 'overcast');
  assert.equal(nws.shortForecastToCat('Partly Sunny'), 'partly');
  assert.equal(nws.shortForecastToCat('Mostly Sunny'), 'few');
  assert.equal(nws.shortForecastToCat('Sunny'), 'clear');
  assert.equal(nws.shortForecastToCat('Breezy'), 'partly');
});

t('NWS hourly: shapes, °C, km/h, %, tz offset, cat', () => {
  const { hourly, tzOffset } = nws.parseHourly(nwsHourly);
  assert.equal(hourly.length, 72);
  assert.equal(tzOffset, -5 * 3600);
  for (const h of hourly) checkHourly(h);
  assert.equal(hourly[0].temp, 10);
  assert.equal(hourly[0].wind, 11);
  assert.equal(hourly[0].windDeg, 270);
  assert.equal(hourly[0].cat, 'clear');
  assert.equal(hourly[0].isDay, false);
  assert.ok(hourly[0].humidity >= 0 && hourly[0].humidity <= 100);
});

t('NWS daily: derived from hourly, only dates with >= 20 hours, any precipitation hour wins (else daytime median)', () => {
  const { hourly, tzOffset } = nws.parseHourly(nwsHourly);
  const days = nws.aggregateDaily(hourly, tzOffset);
  assert.ok(days.length >= 2);
  for (const d of days) {
    assert.match(d.date, /^\d{4}-\d{2}-\d{2}$/);
    assert.ok(d.max >= d.min);
    validCat(d.cat);
    const n = hourly.filter((h) => new Date(h.t + tzOffset * 1000).toISOString().slice(0, 10) === d.date).length;
    assert.ok(n >= 20, `${d.date} has ${n} hourly values`);
  }
  // 19 hours on one day -> dropped; 24 hours on the next -> kept; a single thunder hour makes the day thunder
  const t0 = Date.parse('2026-11-19T00:00:00-05:00');
  const synthetic = [];
  for (let i = 0; i < 19; i++) synthetic.push({ t: t0 + i * H, temp: 10, pop: 0, cat: 'clear' });
  for (let i = 24; i < 48; i++) synthetic.push({ t: t0 + i * H, temp: 10, pop: 15, cat: i === 30 ? 'thunder' : 'clear' });
  const agg = nws.aggregateDaily(synthetic, -5 * 3600);
  assert.deepEqual(agg.map((d) => d.date), ['2026-11-20']);
  assert.equal(agg[0].cat, 'thunder');
});

t('NWS latest observation: °C, km/h, Pa -> hPa, < 2 h freshness', () => {
  const ts = Date.parse(nwsLatest.properties.timestamp);
  const c = nws.parseLatest(nwsLatest, ts + 30 * 60e3);
  checkCurrent(c);
  assert.equal(c.temp, 11.7);
  assert.ok(Math.abs(c.wind - 5.4) < 1e-9);
  assert.ok(c.pressure > 850 && c.pressure < 1100, `pressure ${c.pressure} hPa`);
  assert.ok(Math.abs(c.pressure - 1031.2) < 1e-9);
  assert.equal(c.cat, 'clear');
  assert.equal(nws.parseLatest(nwsLatest, ts + 3 * H), null, 'older than 2 h is not used');
});

t('NWS station parse + haversine distance', () => {
  const st = nws.parseStations(nwsStations);
  assert.equal(st.id, 'KNYC');
  assert.ok(Math.abs(st.lat - 40.78333) < 1e-5 && Math.abs(st.lon + 73.96667) < 1e-5);
  const km = nws.haversineKm({ lat: 40.71, lon: -74 }, st);
  assert.ok(km > 5 && km < 12, `distance ${km} km`);
});

// ------------------------------------------------------------------ Bright Sky / DWD
const bsCurrent = fixture('brightsky-current.json');
const bsWeather = fixture('brightsky-weather.json');

t('Bright Sky current: shapes, °C, km/h, hPa, icon -> cat', () => {
  const c = brightsky.parseCurrent(bsCurrent);
  checkCurrent(c);
  assert.equal(c.temp, 5.9);
  assert.equal(c.humidity, 88);
  assert.ok(Math.abs(c.wind - 5.8) < 1e-9);
  assert.equal(c.windDeg, 180);
  assert.ok(c.pressure > 850 && c.pressure < 1100, `pressure ${c.pressure} hPa`);
  assert.equal(c.pressure, 990.9);
  assert.equal(c.cat, 'overcast'); // icon cloudy
  assert.equal(brightsky.parseCurrent({ ...bsCurrent, sources: [{ distance: 31000 }] }), null);
});

t('Bright Sky icon/condition -> cat', () => {
  const map = {
    'clear-day': 'clear', 'clear-night': 'clear', 'partly-cloudy-day': 'partly',
    'partly-cloudy-night': 'partly', cloudy: 'overcast', fog: 'fog', wind: 'partly',
    rain: 'rain', sleet: 'sleet', snow: 'lightSnow', hail: 'thunder', thunderstorm: 'thunder',
  };
  for (const [icon, cat] of Object.entries(map)) assert.equal(brightsky.brightskyIconToCat(icon, null), cat, icon);
  assert.equal(brightsky.brightskyIconToCat(null, 'dry'), 'partly');
  assert.equal(brightsky.brightskyIconToCat(null, 'fog'), 'fog');
  assert.equal(brightsky.brightskyIconToCat(null, 'rain'), 'rain');
  assert.equal(brightsky.brightskyIconToCat(null, 'sleet'), 'sleet');
  assert.equal(brightsky.brightskyIconToCat(null, 'snow'), 'lightSnow');
  assert.equal(brightsky.brightskyIconToCat(null, 'hail'), 'thunder');
  assert.equal(brightsky.brightskyIconToCat(null, 'thunderstorm'), 'thunder');
});

t('Bright Sky hourly/daily: shapes, local dates, >= 20 hours', () => {
  const { hourly, tzOffset } = brightsky.parseWeather(bsWeather);
  assert.equal(hourly.length, 72);
  assert.equal(tzOffset, 3600);
  for (const h of hourly) checkHourly(h);
  assert.equal(hourly[0].temp, 8.9);
  assert.ok(hourly[0].pressure > 850 && hourly[0].pressure < 1100);
  const days = brightsky.aggregateDaily(hourly, tzOffset);
  assert.ok(days.length >= 2);
  for (const d of days) {
    assert.match(d.date, /^\d{4}-\d{2}-\d{2}$/);
    assert.ok(d.max >= d.min);
    validCat(d.cat);
    const n = hourly.filter((h) => new Date(h.t + tzOffset * 1000).toISOString().slice(0, 10) === d.date).length;
    assert.ok(n >= 20, `${d.date} has ${n} hourly values`);
  }
});

// ------------------------------------------------------------------ registry
const hk = { lat: 22.30, lon: 114.17 };
const ny = { lat: 40.71, lon: -74.00 };
const berlin = { lat: 52.52, lon: 13.40 };
const ids = (r) => r.use.map((p) => p.id);
const naFor = (r, id) => r.na.find((x) => x.source === id);

t('OpenWeatherMap: current and 3-hour forecast, m/s -> km/h, pop 0-1 -> %, only whole local days', () => {
  const c = owm.parseCurrent(fixture('owm-current.json'));
  checkCurrent(c);
  assert.strictEqual(c.temp, 7.35);
  assert.ok(Math.abs(c.wind - 4.12 * 3.6) < 1e-9);
  assert.deepStrictEqual([c.cat, c.detail], ['partly', null]);
  const f = owm.parseForecast(fixture('owm-forecast.json'), 0);
  assert.strictEqual(f.hourly.length, 40);
  for (const h of f.hourly) { checkHourly(h); assert.ok(h.pop >= 0 && h.pop <= 100); }
  assert.ok(f.daily.length >= 3 && f.daily.every(d => d.date > '2026-11-19'), 'today (partial) is left out');
  for (const d of f.daily) { validCat(d.cat); assert.ok(d.max >= d.min); }
  assert.deepStrictEqual([...owm.owmToCat(502)], ['heavyRain', null]);
  assert.deepStrictEqual([...owm.owmToCat(300)], ['lightRain', null]);
  assert.deepStrictEqual([...owm.owmToCat(522)], ['shower', 'heavyShower']);
  assert.deepStrictEqual([...owm.owmToCat(761)], ['dust', 'floatingDust']);
  assert.deepStrictEqual([...owm.owmToCat(999)], [null, null]);
});

t('Tomorrow.io: hourly + daily from one request, "now" read from the hours, local dates', () => {
  const j = fixture('tomorrow-forecast.json');
  const first = Date.parse(j.timelines.hourly[0].time);
  const f = tomorrow.parseForecast(j, -5 * 3600, first + 20 * 60e3);
  assert.ok(f.hourly.length >= 100);
  for (const h of f.hourly) { checkHourly(h); validCat(h.cat); }
  assert.ok(f.current && f.current.temp != null, 'current interpolated from the hours');
  assert.strictEqual(f.daily[0].date, '2025-02-08');
  for (const d of f.daily) { validCat(d.cat); assert.ok(d.max >= d.min); }
  assert.ok(f.hourly.some(h => h.isDay === true) && f.hourly.some(h => h.isDay === false));
  assert.deepStrictEqual([...tomorrow.tomorrowToCat(1101)], ['partly', null]);
  assert.deepStrictEqual([...tomorrow.tomorrowToCat(6000)], ['freezing', 'freezingDrizzle']);
  assert.deepStrictEqual([...tomorrow.tomorrowToCat(0)], [null, null]);
});

t('WeatherAPI.com: current, hourly, 3 days, UTC offset from localtime, AM/PM sunrise', () => {
  const f = weatherapi.parseForecast(fixture('weatherapi-forecast.json'));
  assert.strictEqual(f.tzOffset, 9 * 3600);
  checkCurrent(f.current);
  assert.deepStrictEqual([f.current.cat, f.current.temp], ['partly', 15.2]);
  assert.strictEqual(f.hourly.length, 72);
  for (const h of f.hourly) checkHourly(h);
  assert.strictEqual(f.daily.length, 3);
  assert.strictEqual(f.daily[0].sunrise, Date.parse('2026-11-18T21:18:00Z'));
  assert.strictEqual(f.daily[0].sunset, Date.parse('2026-11-19T07:31:00Z'));
  for (const d of f.daily) validCat(d.cat);
  const unpadded = weatherapi.parseForecast({ location: { localtime: '2026-11-19 9:05', localtime_epoch: Date.parse('2026-11-19T00:05:00Z') / 1000 } });
  assert.strictEqual(unpadded.tzOffset, 9 * 3600);
  assert.deepStrictEqual([...weatherapi.weatherApiToCat(1246)], ['storm', 'heavyShower']);
  assert.deepStrictEqual([...weatherapi.weatherApiToCat(1030)], ['fog', 'mist']);
  assert.deepStrictEqual([...weatherapi.weatherApiToCat(1)], [null, null]);
});

t('registry: Hong Kong -> HKO (+ worldwide airport METAR), NWS/DWD not applicable', () => {
  const r = registry.localProvidersFor(hk, {});
  assert.deepEqual(ids(r), ['hko', 'metar']);
  assert.equal(naFor(r, 'nws').na, true);
  assert.equal(naFor(r, 'nws').reason, `仅覆盖${registry.LOCAL_PROVIDERS.find((p) => p.id === 'nws').coverageText}`);
  assert.equal(naFor(r, 'dwd').reason, '仅覆盖德国');
});

t('registry: New York -> NWS, Berlin -> DWD', () => {
  assert.deepEqual(ids(registry.localProvidersFor(ny, {})), ['nws', 'metar']);
  assert.deepEqual(ids(registry.localProvidersFor(berlin, {})), ['dwd', 'metar']);
});

t('registry: disabled provider is not used and says why', () => {
  const r = registry.localProvidersFor(hk, { hko: { enabled: false } });
  assert.deepEqual(ids(r), ['metar']);
  assert.equal(naFor(r, 'hko').na, true);
  assert.equal(naFor(r, 'hko').reason, '已在设置中停用');
  const all = registry.localProvidersFor(ny, { hko: { enabled: false }, nws: { enabled: false }, dwd: { enabled: false }, metar: { enabled: false } });
  assert.deepEqual(all.use, []);
  assert.equal(all.na.filter((x) => x.reason === '已在设置中停用').length, 4);
});

t('registry: provider interface + publicInfo enables by default', () => {
  assert.equal(registry.LOCAL_PROVIDERS.length, 4);
  for (const p of registry.LOCAL_PROVIDERS) {
    assert.ok(p.id && p.label && p.recommend && p.coverageText);
    assert.equal(p.auth, 'none');
    assert.match(p.homepage, /^https:\/\//);
    assert.ok(Array.isArray(p.bbox) && p.bbox.length && p.bbox.every((b) => b.length === 4));
    assert.equal(typeof p.fetch, 'function');
  }
  const info = registry.publicInfo({ dwd: { enabled: false } });
  assert.deepEqual(info.map((x) => x.id), ['hko', 'nws', 'dwd', 'metar']);
  assert.equal(info.find((x) => x.id === 'dwd').enabled, false);
  assert.equal(info.find((x) => x.id === 'hko').enabled, true);
  for (const x of info) assert.ok(Array.isArray(x.bbox));
});

t('openmeteo: GRAPES is requested everywhere, models with a bbox stay inside it', () => {
  const { keys, na } = om.modelsFor({ lat: 40, lon: -100 });
  assert.ok(keys.includes('om_cma'), 'om_cma requested outside China');
  const knmi = na.find((x) => x.source === 'om_knmi');
  assert.equal(knmi.na, true);
  assert.equal(knmi.reason, '此地点不在该区域模型的覆盖范围');
});

t('metar: nearest airports from station info, report parsed to the shared shape', () => {
  const stations = fixture('metar-stationinfo.json');
  assert.ok(stations.some((s) => s.icaoId === 'ZGGG'));
  const reports = fixture('metar-latest.json');
  assert.ok(reports.length >= 2);
  for (const m of reports) {
    const now = Number(m.obsTime) * 1000 + 10 * 60e3;
    const c = metar.parseMetar(m, now);
    checkCurrent(c);
    assert.equal(c.temp, m.temp);
    assert.ok(c.humidity > 0 && c.humidity <= 100);
    assert.ok(Math.abs(c.wind - m.wspd * 1.852) < 1e-9);
    assert.equal(metar.parseMetar(m, now + 4 * H), null, 'older than 3 h is not "current"');
  }
});

t('metar: weather groups and cloud cover map to categories; nearby (VC) weather is ignored', () => {
  const c = metar.metarToCat;
  assert.equal(c('TSRA', 'BKN'), 'thunder');
  assert.equal(c('-RA', 'OVC'), 'lightRain');
  assert.equal(c('+SHRA', 'BKN'), 'heavyRain');
  assert.equal(c('SHRA', 'SCT'), 'shower');
  assert.equal(c('-SN', 'OVC'), 'lightSnow');
  assert.equal(c('RASN', 'OVC'), 'sleet');
  assert.equal(c('FZRA', 'OVC'), 'freezing');
  assert.equal(c('BR', 'SCT'), 'fog');
  assert.equal(c('HZ', 'FEW'), 'haze');
  assert.equal(c('VCSH', 'FEW'), 'few');
  assert.equal(c('', 'CAVOK'), 'clear');
  assert.equal(c(null, 'OVC'), 'overcast');
  assert.ok(Math.abs(metar.rhFrom(20, 20) - 100) < 1e-9);
  assert.ok(Math.abs(metar.rhFrom(20, 10) - 52.6) < 0.5);
});

t('dailyCat: a day is its daytime median sky, rain/snow from any hour (backtest #4 rule ea)', () => {
  const H = 3600e3;
  const tz = 8 * 3600;                                   // local = UTC+8
  const day0 = Date.UTC(2026, 10, 20) - tz * 1000;        // 2026-11-20 00:00 local
  const at = (h) => day0 + h * H;
  // a full local day of hourly categories: cats[h] for local hour h
  const series = (cats) => cats.map((cat, h) => ({ t: at(h), cat }));
  const day = (fill, over = {}) => series(Array.from({ length: 24 }, (_, h) => (h in over ? over[h] : fill)));
  // (i) 10 of the 11 daytime hours clear, one overcast → clear (the old worst-hour rule said overcast)
  assert.equal(dailyCat(day('clear', { 13: 'overcast' }), '2026-11-20', tz), 'clear');
  // (ii) 0.2 mm at 03:00 at night, daytime all clear → still a rain day
  assert.equal(dailyCat(day('clear', { 3: 'lightRain' }), '2026-11-20', tz), 'lightRain');
  // the most severe precipitation of the day wins, whatever the order
  assert.equal(dailyCat(day('clear', { 3: 'heavyRain', 20: 'drizzle' }), '2026-11-20', tz), 'heavyRain');
  // (iii) 5 daytime hours few, 6 partly → partly (median of 11)
  const mix = {};
  for (let h = 8; h <= 12; h++) mix[h] = 'few';
  for (let h = 13; h <= 18; h++) mix[h] = 'partly';
  assert.equal(dailyCat(day('overcast', mix), '2026-11-20', tz), 'partly', 'night hours do not count');
  // (iv) only 8 valid daytime hours → null (caller falls back)
  const sparse = day('clear');
  for (const h of [8, 9, 10]) sparse[h].cat = null;
  assert.equal(dailyCat(sparse, '2026-11-20', tz), null);
  // exactly 9 valid daytime hours is enough
  const nine = day('clear');
  for (const h of [8, 9]) nine[h].cat = null;
  assert.equal(dailyCat(nine, '2026-11-20', tz), 'clear');
  // an even count takes the lower (clearer) middle: 5 clear, 5 overcast → clear
  const even = day('fog');
  even[18].cat = null;
  for (let h = 8; h <= 12; h++) even[h].cat = 'clear';
  for (let h = 13; h <= 17; h++) even[h].cat = 'overcast';
  assert.equal(dailyCat(even, '2026-11-20', tz), 'clear');
  // fog, haze and dust count as overcast
  assert.equal(dailyCat(day('fog'), '2026-11-20', tz), 'overcast');
  assert.equal(dailyCat(day('haze', { 8: 'clear', 9: 'clear' }), '2026-11-20', tz), 'overcast');
  // only hours of that local date count; another date or no hours → null
  assert.equal(dailyCat(day('clear'), '2026-11-21', tz), null);
  assert.equal(dailyCat([], '2026-11-20', tz), null);
  assert.equal(dailyCat(null, '2026-11-20', tz), null);
  // unknown categories and missing times are ignored
  assert.equal(dailyCat(day('clear', { 14: 'notACategory' }).concat([{ t: null, cat: 'rain' }]), '2026-11-20', tz), 'clear');
});

t('dailyCat with amounts: a source day is wet only from 0.2 mm in total (backtest #5)', () => {
  const H = 3600e3;
  const tz = 8 * 3600;
  const day0 = Date.UTC(2026, 10, 20) - tz * 1000;
  // a full local day: every hour has an amount; `over` sets {cat, precip} for some hours
  const day = (cat, over = {}) => Array.from({ length: 24 }, (_, h) => ({ t: day0 + h * H, cat, precip: 0, ...(over[h] || {}) }));
  const D = '2026-11-20';
  // (5) 0.1 mm at 03:00 (drizzle), daytime few → few (it was a drizzle day)
  assert.equal(dailyCat(day('few', { 3: { cat: 'drizzle', precip: 0.1 } }), D, tz), 'few');
  // (6) 0.1 mm at 03:00 and at 15:00 → 0.2 mm → wet, the hours' own category
  assert.equal(dailyCat(day('few', { 3: { cat: 'drizzle', precip: 0.1 }, 15: { cat: 'drizzle', precip: 0.1 } }), D, tz), 'drizzle');
  // the most severe precipitation hour names the day
  assert.equal(dailyCat(day('few', { 3: { cat: 'drizzle', precip: 0.1 }, 15: { cat: 'heavyRain', precip: 5 } }), D, tz), 'heavyRain');
  // (7) 0.3 mm in hours whose category is not precipitation (ICON's own codes) → fromWmo(51), shown as light rain
  assert.equal(dailyCat(day('partly', { 6: { precip: 0.1 }, 7: { precip: 0.1 }, 8: { precip: 0.1 } }), D, tz), fromWmo(51));
  assert.equal(fromWmo(51), 'lightRain');
  // (8) 0.1 mm at 12:00 in an otherwise clear daytime → the rain hour counts as overcast in the median → clear
  assert.equal(dailyCat(day('clear', { 12: { cat: 'lightRain', precip: 0.1 } }), D, tz), 'clear');
  // (9) only 18 hours with an amount → the old rule: any precipitation hour makes the day wet
  const partial = day('clear', { 3: { cat: 'lightRain', precip: 0.1 } });
  for (const h of [0, 1, 2, 20, 21, 22]) delete partial[h].precip;
  assert.equal(dailyCat(partial, D, tz), 'lightRain');
});

t('dailyCat: the level of a snow day is its 24-hour amount, not its most severe hour (backtest #8)', () => {
  const H = 3600e3;
  const tz = 8 * 3600;
  const day0 = Date.UTC(2026, 11, 22) - tz * 1000;
  const D = '2026-12-22';
  // hours 0..n-1 have {cat, precip}, the rest are dry and overcast
  const day = (n, cat, precip) => Array.from({ length: 24 }, (_, h) =>
    ({ t: day0 + h * H, cat: h < n ? cat : 'overcast', precip: h < n ? precip : 0 }));
  // steady snow adds up: 12 h x 0.7 mm = 8.4 mm, whatever the hours are called
  assert.equal(dailyCat(day(12, 'snow', 0.7), D, tz), 'heavySnow');
  assert.equal(dailyCat(day(12, 'lightSnow', 0.7), D, tz), 'heavySnow');
  // one moderate hour does not make a moderate day
  assert.equal(dailyCat(day(1, 'snow', 0.6), D, tz), 'lightSnow');
  // the limits belong to the higher level: 2.5, 5 and 10 mm (sums of tenths must not fall short)
  assert.equal(dailyCat(day(24, 'lightSnow', 0.1), D, tz), 'lightSnow');
  assert.equal(dailyCat(day(5, 'lightSnow', 0.5), D, tz), 'snow');
  assert.equal(dailyCat(day(10, 'lightSnow', 0.5), D, tz), 'heavySnow');
  assert.equal(dailyCat(day(20, 'lightSnow', 0.5), D, tz), 'blizzard');
  // rain that fell before the snow does not count towards the snow level
  const mixed = day(3, 'lightRain', 2);
  for (const h of [20, 21]) Object.assign(mixed[h], { cat: 'snow', precip: 0.5 });
  assert.equal(dailyCat(mixed, D, tz), 'lightSnow');
  // rain keeps its most severe hour; sleet is no snow level
  assert.equal(dailyCat(day(12, 'lightRain', 3), D, tz), 'lightRain');
  assert.equal(dailyCat(day(12, 'sleet', 1), D, tz), 'sleet');
  // too few amounts → the most severe hour, as before
  const partial = day(12, 'snow', 0.7);
  for (let h = 0; h < 6; h++) delete partial[h].precip;
  assert.equal(dailyCat(partial, D, tz), 'snow');
});

t('fromWmo: the small-amount codes 51/53/55 are light rain, not drizzle (backtest #5 section 5)', () => {
  for (const c of [51, 53, 55]) assert.equal(fromWmo(c), 'lightRain', `code ${c}`);
  assert.equal(fromWmo(56), 'freezing');
  assert.equal(fromWmo(61), 'lightRain');
  assert.equal(fromWmo(63), 'rain');
});

t('metar: wet/dry truth (backtest-3 section 2); precipitation, RE groups and p01i are wet, VC/TS/BL/DR/IC and trends dry', () => {
  const wet = metar.metarWet;
  // wet: present weather with any intensity/descriptor
  assert.equal(wet({ wxString: '-RA' }), true, 'light rain');
  assert.equal(wet({ wxString: '+SHRA' }), true, 'heavy rain shower');
  assert.equal(wet({ wxString: 'TSRA' }), true, 'thunderstorm with rain');
  assert.equal(wet({ wxString: '-FZDZ' }), true, 'freezing drizzle');
  assert.equal(wet({ wxString: 'SN' }), true, 'snow');
  assert.equal(wet({ wxString: 'SHGS' }), true, 'snow pellets shower');
  assert.equal(wet({ wxString: 'RASN' }), true, 'rain and snow');
  assert.equal(wet({ wxString: '+TSRAGR' }), true, 'thunderstorm with rain and hail');
  assert.equal(wet({ wxString: 'UP' }), true, 'unknown precipitation');
  assert.equal(wet({ wxString: 'BR -DZ' }), true, 'mist with drizzle');
  // wet: recent weather in the body (RERA, RESHRA)
  assert.equal(wet({ rawOb: 'KABC 011200Z 00000KT 10SM FEW030 20/10 A3000 RERA' }), true, 'RERA in the raw report');
  assert.equal(wet({ rawOb: 'KABC 011200Z 00000KT 10SM FEW030 20/10 A3000 RESHRA' }), true, 'RESHRA in the raw report');
  // wet: hourly precipitation amount above 0 (a trace counts, also as a string)
  assert.equal(wet({ precip: 0.0001 }), true, 'a trace of precip');
  assert.equal(wet({ precip: '0.02' }), true, 'precip as a string');

  // dry
  assert.equal(wet({}), false, 'empty report');
  assert.equal(wet(null), false, 'null report');
  assert.equal(wet({ wxString: '' }), false, 'empty weather string');
  assert.equal(wet({ wxString: 'VCSH' }), false, 'VC shower (nearby, 8-16 km)');
  assert.equal(wet({ wxString: 'VCTS' }), false, 'VC thunderstorm');
  assert.equal(wet({ wxString: 'TS' }), false, 'thunder heard, no precipitation');
  assert.equal(wet({ wxString: 'BLSN' }), false, 'blowing snow');
  assert.equal(wet({ wxString: 'DRSN' }), false, 'drifting snow');
  assert.equal(wet({ wxString: 'IC' }), false, 'ice crystals');
  assert.equal(wet({ wxString: 'BR' }), false, 'mist only');
  assert.equal(wet({ wxString: 'FZFG' }), false, 'freezing fog only');
  assert.equal(wet({ wxString: 'HZ' }), false, 'haze only');
  assert.equal(wet({ precip: 0 }), false, 'zero precip');
  assert.equal(wet({ precip: null }), false, 'null precip');
  assert.equal(wet({ rawOb: 'EGLL 011150Z 24010KT 9999 SCT030 15/08 Q1015 TEMPO SHRA' }), false, 'rain only in TEMPO');
  assert.equal(wet({ rawOb: 'EGLL 011150Z 24010KT 9999 SCT030 15/08 Q1015 BECMG RA' }), false, 'rain only in BECMG');
  assert.equal(wet({ rawOb: 'KABC 011200Z 00000KT 10SM FEW030 20/10 A3000 RMK RERA' }), false, 'recent rain only after RMK');
});

t('details without a category of their own: tornado, hail, smoke, squall, volcanic ash, wind (2026-12-14)', () => {
  assert.equal(nws.shortForecastToDetail('Chance Showers And Thunderstorms With Hail'), 'thunderHail');
  assert.equal(nws.shortForecastToDetail('Hail'), 'hail');
  assert.equal(nws.shortForecastToDetail('Tornado Watch'), 'tornado');
  assert.equal(nws.shortForecastToDetail('Areas Of Smoke'), 'smoke');
  assert.equal(nws.shortForecastToDetail('Sunny And Breezy'), 'windy');
  assert.equal(nws.shortForecastToDetail('Partly Cloudy'), null);
  assert.equal(metar.metarToDetail('+TSRAGR'), 'thunderHail');
  assert.equal(metar.metarToDetail('GR'), 'hail');
  assert.equal(metar.metarToDetail('FC'), 'tornado');
  assert.equal(metar.metarToDetail('FU'), 'smoke');
  assert.equal(metar.metarToDetail('HZ FU'), null, 'smoke under haze stays haze');
  assert.equal(metar.metarToDetail('VA'), 'volcanicAsh');
  assert.equal(metar.metarToDetail('SQ'), 'squall');
  assert.equal(metar.metarToDetail('VCFC'), null, 'in the vicinity: not here');
  assert.equal(metar.metarToCat('FC', 'BKN'), 'thunder');
  assert.equal(metar.metarToCat('VA', 'OVC'), 'dust');
  assert.deepEqual(owm.owmToCat(781), ['thunder', 'tornado']);
  assert.deepEqual(owm.owmToCat(711), ['haze', 'smoke']);
  assert.deepEqual(owm.owmToCat(762), ['dust', 'volcanicAsh']);
  assert.deepEqual(owm.owmToCat(771), ['overcast', 'squall']);
  assert.equal(brightsky.brightskyDetail('wind', 'dry'), 'windy');
  assert.equal(brightsky.brightskyDetail('hail', 'hail'), 'hail');
  assert.equal(brightsky.brightskyDetail('rain', 'rain'), null);
  const { fromQWeather } = require('../src/core/codes');
  assert.equal(fromQWeather(900, '热'), null, 'hot is not a sky');
  assert.equal(fromQWeather(901, '冷'), null, 'cold is not a sky');
});

console.log(`
${passed} passed`);
