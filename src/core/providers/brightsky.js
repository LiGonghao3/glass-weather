// German Weather Service (DWD) observations/forecasts via Bright Sky, no key.
const { CATEGORIES, dailyCat } = require('../codes');
const http = require('../http');

const UA = 'GlassWeather/0.2 (desktop weather widget)';
const MAX_STATION_M = 30000;

const num = v => (v == null || v === '' || Number.isNaN(Number(v)) ? null : Number(v));

function offsetSeconds(iso) {
  const m = /([+-])(\d{2}):?(\d{2})$/.exec(String(iso || ''));
  if (!m) return 0;
  return (m[1] === '-' ? -1 : 1) * (Number(m[2]) * 3600 + Number(m[3]) * 60);
}

const localDate = (t, tzOffset) => new Date(t + tzOffset * 1000).toISOString().slice(0, 10);

async function request(url, timeoutMs = 15000) {
  try {
    return await http.getJson(url, { headers: { 'User-Agent': UA }, timeoutMs });
  } catch {
    throw new Error('Bright Sky 暂时无法连接');
  }
}

const ICON_CATS = {
  'clear-day': 'clear', 'clear-night': 'clear',
  'partly-cloudy-day': 'partly', 'partly-cloudy-night': 'partly',
  cloudy: 'overcast', fog: 'fog', wind: 'partly',   // wind: the detail says windy (brightskyDetail)
  rain: 'rain', sleet: 'sleet', snow: 'lightSnow',
  hail: 'thunder', thunderstorm: 'thunder',
};
const CONDITION_CATS = {
  dry: 'partly', fog: 'fog', rain: 'rain', sleet: 'sleet',
  snow: 'lightSnow', hail: 'thunder', thunderstorm: 'thunder',
};

function brightskyIconToCat(icon, condition) {
  if (icon && ICON_CATS[icon]) return ICON_CATS[icon];
  const cond = String(condition || '').trim().toLowerCase();
  return CONDITION_CATS[cond] || 'overcast';
}

// the finer word Bright Sky gives: wind (on its sky category) and hail (on thunder)
function brightskyDetail(icon, condition) {
  if (icon === 'wind') return 'windy';
  if (icon === 'hail' || (!ICON_CATS[icon] && String(condition || '').trim().toLowerCase() === 'hail')) return 'hail';
  return null;
}

function isDayFromIcon(icon) {
  if (!icon) return null;
  if (/night/i.test(icon)) return false;
  if (/day/i.test(icon)) return true;
  return null;
}

function parseCurrent(j) {
  const w = j?.weather;
  if (!w || w.temperature == null) return null;
  const dist = num(j?.sources?.[0]?.distance);
  if (dist != null && dist > MAX_STATION_M) return null;
  const ts = Date.parse(w.timestamp || '');
  return {
    time: Number.isFinite(ts) ? ts : Date.now(),
    temp: num(w.temperature),
    feels: null,
    humidity: num(w.relative_humidity),
    wind: num(w.wind_speed_10),
    windDeg: num(w.wind_direction_10),
    gust: num(w.wind_gust_speed_10),
    pressure: num(w.pressure_msl),
    precip: num(w.precipitation_10),
    cat: brightskyIconToCat(w.icon, w.condition), detail: brightskyDetail(w.icon, w.condition),
    isDay: isDayFromIcon(w.icon),
  };
}

function parseWeather(j) {
  const rows = j?.weather || [];
  let tzOffset = null;
  const hourly = rows.map((w) => {
    const t = Date.parse(w.timestamp || '');
    if (Number.isFinite(t) && tzOffset == null) tzOffset = offsetSeconds(w.timestamp);
    return {
      t,
      temp: num(w.temperature),
      humidity: num(w.relative_humidity),
      feels: null,
      cat: brightskyIconToCat(w.icon, w.condition), detail: brightskyDetail(w.icon, w.condition),
      pop: num(w.precipitation_probability),
      precip: num(w.precipitation),
      pressure: num(w.pressure_msl),
      wind: num(w.wind_speed),
      windDeg: num(w.wind_direction),
      gust: num(w.wind_gust_speed),
      isDay: isDayFromIcon(w.icon),
    };
  }).filter(h => h.temp != null && Number.isFinite(h.t));
  return { hourly, tzOffset: tzOffset ?? 3600 };
}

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

function berlinToday(now) {
  return new Intl.DateTimeFormat('en-CA', {
    timeZone: 'Europe/Berlin', year: 'numeric', month: '2-digit', day: '2-digit',
  }).format(new Date(now));
}

const na = () => ({
  source: 'dwd', label: '德国气象局 DWD（Bright Sky）', upstream: 'dwd', na: true, reason: '此地点不在 DWD 覆盖范围',
});

async function fetch(loc, { now = Date.now() } = {}) {
  const today = berlinToday(now);
  const lastDay = new Date(`${today}T00:00:00Z`);
  lastDay.setUTCDate(lastDay.getUTCDate() + 7);
  const coords = new URLSearchParams({ lat: loc.lat.toFixed(4), lon: loc.lon.toFixed(4) });
  const wxQuery = new URLSearchParams({
    lat: loc.lat.toFixed(4), lon: loc.lon.toFixed(4),
    date: today, last_date: lastDay.toISOString().slice(0, 10), tz: 'Europe/Berlin',
  });

  const [cur, wx] = await Promise.all([
    request(`https://api.brightsky.dev/current_weather?${coords}`, 12000),
    request(`https://api.brightsky.dev/weather?${wxQuery}`, 20000),
  ]);
  if (cur.status === 404 || wx.status === 404) return na();
  if (!cur.ok) throw new Error(`Bright Sky 返回 HTTP ${cur.status}`);
  if (!wx.ok) throw new Error(`Bright Sky 返回 HTTP ${wx.status}`);

  const current = parseCurrent(cur.body || {});
  const { hourly, tzOffset } = parseWeather(wx.body || {});
  const daily = aggregateDaily(hourly, tzOffset);
  const st = cur.body?.sources?.[0];
  return {
    source: 'dwd',
    label: '德国气象局 DWD（Bright Sky）',
    upstream: 'dwd',
    observed: current != null,
    // station position, so fusion can weigh the observation by distance and height difference
    obs: current && st ? { station: st.station_name || null, distKm: num(st.distance) / 1000, elev: num(st.height) } : null,
    current,
    hourly,
    daily,
    tzOffset,
  };
}

module.exports = {
  brightskyDetail,
  id: 'dwd',
  label: '德国气象局 DWD（Bright Sky）',
  recommend: '德国（当地推荐）',
  coverageText: '德国',
  auth: 'none',
  homepage: 'https://brightsky.dev',
  bbox: [[47.2, 55.1, 5.8, 15.1]],
  fetch,
  parseCurrent,
  parseWeather,
  aggregateDaily,
  brightskyIconToCat,
  offsetSeconds,
  berlinToday,
};
