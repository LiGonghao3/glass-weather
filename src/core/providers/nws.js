// US National Weather Service (NWS) API: hourly forecast + nearest station observation, no key.
const { CATEGORIES, dailyCat } = require('../codes');
const http = require('../http');

const UA = 'GlassWeather/0.2 (desktop weather widget)';
const HEADERS = { 'User-Agent': UA, Accept: 'application/geo+json' };
const H = 3600e3;
const DAY_LIMIT_MS = 2 * H;
const MAX_STATION_KM = 30;

const num = v => (v == null || v === '' || Number.isNaN(Number(v)) ? null : Number(v));

// points lookup is expensive and slow-changing: remember the forecast/station URLs per coordinate
const pointsCache = new Map();

function offsetSeconds(iso) {
  const m = /([+-])(\d{2}):?(\d{2})$/.exec(String(iso || ''));
  if (!m) return 0;
  return (m[1] === '-' ? -1 : 1) * (Number(m[2]) * 3600 + Number(m[3]) * 60);
}

const localDate = (t, tzOffset) => new Date(t + tzOffset * 1000).toISOString().slice(0, 10);

async function request(url, timeoutMs = 15000) {
  try {
    return await http.getJson(url, { headers: HEADERS, timeoutMs });
  } catch {
    throw new Error('美国国家气象局暂时无法连接');
  }
}

const COMPASS_DEG = {
  N: 0, NNE: 22.5, NE: 45, ENE: 67.5, E: 90, ESE: 112.5, SE: 135, SSE: 157.5,
  S: 180, SSW: 202.5, SW: 225, WSW: 247.5, W: 270, WNW: 292.5, NW: 315, NNW: 337.5,
};

function compassToDeg(text) {
  const k = String(text || '').trim().toUpperCase();
  return Object.prototype.hasOwnProperty.call(COMPASS_DEG, k) ? COMPASS_DEG[k] : null;
}

// '15 km/h' -> 15, '10 to 20 km/h' -> 15, 'Calm' -> 0
function parseWindSpeed(text) {
  const nums = String(text || '').match(/-?\d+(?:\.\d+)?/g);
  if (!nums || !nums.length) return /calm/i.test(String(text || '')) ? 0 : null;
  return nums.reduce((a, b) => a + Number(b), 0) / nums.length;
}

const FORECAST_CATS = [
  [/thunder/i, 'thunder'],
  [/blizzard/i, 'blizzard'],
  [/heavy snow/i, 'heavySnow'],
  [/snow/i, 'lightSnow'],
  [/sleet|freezing/i, 'freezing'],
  [/heavy rain/i, 'heavyRain'],
  [/showers/i, 'shower'],
  [/rain/i, 'rain'],
  [/drizzle/i, 'drizzle'],
  [/fog/i, 'fog'],
  [/haze|smoke|dust/i, 'haze'],
  [/overcast|mostly cloudy|cloudy/i, 'overcast'],
  [/partly/i, 'partly'],
  [/mostly sunny|mostly clear/i, 'few'],
  [/sunny|clear/i, 'clear'],
];

// the finer word in a forecast text (2026-12-14): tornado, hail, smoke, and wind words (Windy, Breezy, Blustery). It
// counts only when its category wins (fuse.js fuseDetail), so a detail beside an unrelated category is harmless.
function shortForecastToDetail(text) {
  const s = String(text || '');
  if (/tornado/i.test(s)) return 'tornado';
  if (/hail/i.test(s)) return /thunder/i.test(s) ? 'thunderHail' : 'hail';
  if (/smoke/i.test(s)) return 'smoke';
  if (/windy|breezy|blustery/i.test(s)) return 'windy';
  return null;
}

function shortForecastToCat(text) {
  const s = String(text || '');
  for (const [re, cat] of FORECAST_CATS) if (re.test(s)) return cat;
  return 'partly';
}

function parseHourly(j) {
  const periods = j?.properties?.periods || [];
  let tzOffset = null;
  const hourly = periods.map((p) => {
    const t = Date.parse(p.startTime);
    if (Number.isFinite(t) && tzOffset == null) tzOffset = offsetSeconds(p.startTime);
    return {
      t,
      temp: num(p.temperature),
      humidity: num(p.relativeHumidity?.value),
      feels: null,
      cat: shortForecastToCat(p.shortForecast),
      detail: shortForecastToDetail(p.shortForecast),
      pop: num(p.probabilityOfPrecipitation?.value),
      precip: null,
      pressure: null,
      wind: parseWindSpeed(p.windSpeed),
      windDeg: compassToDeg(p.windDirection),
      gust: parseWindSpeed(p.windGust),
      isDay: typeof p.isDaytime === 'boolean' ? p.isDaytime : null,
    };
  }).filter(h => h.temp != null && Number.isFinite(h.t));
  return { hourly, tzOffset: tzOffset ?? 0 };
}

// aggregate hourly into local days; incomplete days (a model/forecast starting mid-day) are dropped
function aggregateDaily(hourly, tzOffset) {
  const days = new Map();
  for (const h of hourly) {
    const date = localDate(h.t, tzOffset);
    let d = days.get(date);
    if (!d) { d = { date, n: 0, max: null, min: null, pop: null, cat: null }; days.set(date, d); }
    d.n++;
    if (h.temp != null) {
      d.max = d.max == null ? h.temp : Math.max(d.max, h.temp);
      d.min = d.min == null ? h.temp : Math.min(d.min, h.temp);
    }
    if (h.pop != null) d.pop = d.pop == null ? h.pop : Math.max(d.pop, h.pop);
    if (h.cat && CATEGORIES[h.cat] && (d.cat == null || CATEGORIES[h.cat].sev > CATEGORIES[d.cat].sev)) d.cat = h.cat;
  }
  return [...days.values()]
    .filter(d => d.n >= 20 && d.max != null)
    .sort((a, b) => a.date.localeCompare(b.date))
    // daytime median like the Open-Meteo models (codes.js dailyCat); the day's worst hour only when daytime hours are missing
    .map(d => ({ date: d.date, max: d.max, min: d.min, cat: dailyCat(hourly, d.date, tzOffset) ?? d.cat, pop: d.pop,
      sunrise: null, sunset: null, uv: null }));
}

function haversineKm(a, b) {
  const R = 6371;
  const rad = d => d * Math.PI / 180;
  const dLat = rad(b.lat - a.lat), dLon = rad(b.lon - a.lon);
  const s = Math.sin(dLat / 2) ** 2 + Math.cos(rad(a.lat)) * Math.cos(rad(b.lat)) * Math.sin(dLon / 2) ** 2;
  return 2 * R * Math.asin(Math.sqrt(s));
}

function parseStations(j) {
  const f = j?.features?.[0];
  const c = f?.geometry?.coordinates;
  if (!f || !Array.isArray(c) || c.length < 2) return null;
  return {
    id: f.properties?.stationIdentifier || String(f.id || '').split('/').pop(), lat: Number(c[1]), lon: Number(c[0]),
    elev: num(f.properties?.elevation?.value),
  };
}

function parseLatest(j, now = Date.now()) {
  const p = j?.properties;
  if (!p) return null;
  const ts = Date.parse(p.timestamp || '');
  const temp = num(p.temperature?.value);
  if (!Number.isFinite(ts) || temp == null || now - ts >= DAY_LIMIT_MS) return null;
  const pa = num(p.barometricPressure?.value);
  return {
    time: ts,
    temp,
    feels: null,
    humidity: num(p.relativeHumidity?.value),
    wind: num(p.windSpeed?.value),
    windDeg: num(p.windDirection?.value),
    gust: num(p.windGust?.value),
    pressure: pa == null ? null : pa / 100,
    precip: null,
    cat: shortForecastToCat(p.textDescription),
    detail: shortForecastToDetail(p.textDescription),
    isDay: null,
  };
}

function currentFromHourly(hourly, now) {
  const h = hourly.find(x => x.t >= now);
  if (!h) return null;
  return {
    time: h.t, temp: h.temp, feels: null, humidity: h.humidity, wind: h.wind,
    windDeg: h.windDeg, gust: h.gust, pressure: null, precip: h.precip, cat: h.cat, isDay: h.isDay,
  };
}

const na = () => ({
  source: 'nws', label: '美国国家气象局 NWS', upstream: 'nws', na: true, reason: '此地点不在 NWS 覆盖范围',
});

async function fetch(loc, { now = Date.now() } = {}) {
  const key = `${loc.lat.toFixed(4)},${loc.lon.toFixed(4)}`;
  let props = pointsCache.get(key);
  if (!props) {
    const r = await request(`https://api.weather.gov/points/${loc.lat.toFixed(4)},${loc.lon.toFixed(4)}`, 12000);
    if (r.status === 404) return na();
    if (!r.ok || !r.body?.properties) throw new Error(`美国国家气象局返回 HTTP ${r.status}`);
    props = r.body.properties;
    pointsCache.set(key, props);
  }

  const [hrRes, stRes] = await Promise.all([
    request(`${props.forecastHourly}?units=si`, 20000),
    props.observationStations ? request(props.observationStations, 12000).catch(() => null) : Promise.resolve(null),
  ]);
  if (!hrRes.ok) throw new Error(`美国国家气象局返回 HTTP ${hrRes.status}`);

  const { hourly, tzOffset } = parseHourly(hrRes.body || {});
  const daily = aggregateDaily(hourly, tzOffset);

  let current = null, observed = false;
  const station = stRes && stRes.ok ? parseStations(stRes.body) : null;
  if (station && haversineKm({ lat: loc.lat, lon: loc.lon }, station) <= MAX_STATION_KM) {
    try {
      const obs = await request(`https://api.weather.gov/stations/${encodeURIComponent(station.id)}/observations/latest`, 12000);
      if (obs.ok) {
        current = parseLatest(obs.body, now);
        if (current) observed = true;
      }
    } catch { /* observation unavailable: fall back to the hourly forecast */ }
  }
  if (!current) current = currentFromHourly(hourly, now);
  const obsInfo = observed ? { station: station.id, distKm: haversineKm({ lat: loc.lat, lon: loc.lon }, station), elev: station.elev } : null;

  return { source: 'nws', label: '美国国家气象局 NWS', upstream: 'nws', observed, obs: obsInfo, current, hourly, daily, tzOffset };
}

module.exports = {
  shortForecastToDetail,
  id: 'nws',
  label: '美国国家气象局 NWS',
  recommend: '美国（当地推荐）',
  coverageText: '美国（含阿拉斯加、夏威夷、波多黎各）',
  auth: 'none',
  homepage: 'https://www.weather.gov',
  bbox: [[24, 50, -125, -66], [51, 72, -170, -129], [18.5, 22.5, -161, -154], [17.5, 18.6, -67.5, -65]],
  fetch,
  parseHourly,
  aggregateDaily,
  parseStations,
  parseLatest,
  compassToDeg,
  parseWindSpeed,
  shortForecastToCat,
  haversineKm,
  offsetSeconds,
};
