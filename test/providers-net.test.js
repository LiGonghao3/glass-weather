// node test/providers-net.test.js — provider network wrappers with a mocked http.getJson (kept out of the golden
// oracle: these are async and test request URLs, not engine results)
const assert = require('node:assert');
const metar = require('../src/core/providers/metar');
const om = require('../src/core/providers/openmeteo');

let passed = 0;
const H = 3600e3;

async function tAsync(name, fn) {
  await fn();
  passed++;
  console.log('ok -', name);
}

async function asyncTests() {
  const http = require('../src/core/http');

  await tAsync('metar: nearbyStations options use their own cache key, default stays 60 km / 3', async () => {
    const real = http.getJson;
    const hits = [];
    const loc = { lat: 12.34, lon: 56.78 };
    const rows = [
      { icaoId: 'AAAA', site: 'Near', siteType: ['METAR'], lat: loc.lat + 0.01, lon: loc.lon, elev: 10 },
      { icaoId: 'BBBB', site: 'Mid', siteType: ['METAR'], lat: loc.lat + 0.45, lon: loc.lon, elev: 20 },
      { icaoId: 'CCCC', site: 'Far', siteType: ['METAR'], lat: loc.lat + 1.2, lon: loc.lon, elev: 30 },
    ];
    http.getJson = async (url) => { hits.push(url); return { ok: true, status: 200, body: rows }; };
    try {
      const now = Date.now();
      const near = await metar.nearbyStations(loc, now);
      assert.equal(near.length, 2, 'default 60 km keeps only the two near airports');
      assert.ok(near.every((s) => s.km <= metar.MAX_KM));
      const far = await metar.nearbyStations(loc, now, { maxKm: 200, limit: 1 });
      assert.equal(far.length, 1, 'limit 1');
      assert.ok(far[0].km <= 200, 'maxKm 200');
      assert.equal(hits.length, 2, 'different options -> different cache key');
      const again = await metar.nearbyStations(loc, now, { maxKm: 200, limit: 1 });
      assert.deepEqual(again, far);
      assert.equal(hits.length, 2, 'same options -> cache hit');
    } finally {
      http.getJson = real;
    }
  });

  await tAsync('openmeteo: a finite airport elevation is sent to the forecast API', async () => {
    const real = http.getJson;
    let url = '';
    http.getJson = async (u) => {
      url = u;
      return { ok: true, status: 200, body: { hourly: { time: [] }, daily: { time: [] } } };
    };
    try {
      await om.fetchModels(['om_ecmwf'], { lat: 1, lon: 2, elev: 123 }, 0);
      assert.match(url, /[?&]elevation=123(?:&|$)/);
      await om.fetchModels(['om_ecmwf'], { lat: 1, lon: 2 }, 0);
      assert.ok(!/[?&]elevation=/.test(url), 'no elevation when loc.elev is not a number');
    } finally {
      http.getJson = real;
    }
  });

  await tAsync('metar: history fetches hours, parses with the report time and skips bad rows', async () => {
    const real = http.getJson;
    const url = [];
    const t1 = Date.UTC(2026, 10, 17, 6);
    const rows = [
      { icaoId: 'ZGGG', obsTime: t1 / 1000, temp: 18, dewp: 9, wspd: 10, cover: 'CAVOK' },
      { icaoId: 'ZGSZ', obsTime: (t1 + H) / 1000, temp: 19, dewp: 10, wspd: 12 },
      { icaoId: 'ZGSZ', reportTime: '2026-11-17T08:00:00.000Z', temp: 20, dewp: 11, wspd: 8 },
      { icaoId: 'ZGGG', obsTime: (t1 + 2 * H) / 1000, temp: null, wxString: '-SHRA' },
      { icaoId: 'ZGGG', reportTime: 'not a date', temp: 21 },
    ];
    http.getJson = async (u) => { url.push(u); return { ok: true, status: 200, body: rows }; };
    try {
      const out = await metar.history(['ZGGG', 'ZGSZ'], 72);
      assert.equal(url[0], 'https://aviationweather.gov/api/data/metar?ids=ZGGG,ZGSZ&format=json&hours=72');
      // every dated report is kept (a report without temperature still says whether it rained); bad dates are skipped
      assert.equal(out.length, 4, 'three good obsTime rows + one good reportTime row');
      assert.deepEqual(Object.keys(out[0]).sort(), ['dewpoint', 'station', 't', 'temp', 'wet', 'wind']);
      assert.equal(out[0].wet, false);
      assert.equal(out[0].station, 'ZGGG');
      assert.equal(out[0].t, t1);
      assert.equal(out[0].temp, 18);
      assert.equal(out[0].dewpoint, 9);
      assert.ok(Math.abs(out[0].wind - 10 * 1.852) < 1e-9);
      assert.equal(out[1].station, 'ZGSZ');
      assert.equal(out[2].t, Date.parse('2026-11-17T08:00:00.000Z'));
      assert.deepEqual(out[3], { station: 'ZGGG', t: t1 + 2 * H, temp: null, dewpoint: null, wind: null, wet: true });
    } finally {
      http.getJson = real;
    }
  });
}

asyncTests()
  .then(() => console.log(`\n${passed} passed`))
  .catch((e) => { console.error(e); process.exit(1); });
