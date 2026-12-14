// OpenWeatherMap (free plan): current weather + 5-day / 3-hour forecast. Auth: `appid` query parameter.
// https://openweathermap.org/api/current, https://openweathermap.org/api/forecast5, codes: /weather-conditions
const { dailyCat } = require('../codes');
const http = require('../http');

const LABEL = 'OpenWeatherMap';
const num = v => (v == null || v === '' || Number.isNaN(Number(v)) ? null : Number(v));
const kmh = ms => (ms == null ? null : ms * 3.6);
const H = 3600e3;

// condition id → [category, detail]. Drizzle (3xx) is light rain, as the models' small-amount codes are (backtest #5).
function owmToCat(id) {
  const c = Number(id);
  if (!Number.isFinite(c)) return [null, null];
  if (c === 202 || c === 212) return ['thunder', 'heavyThunder'];
  if (c === 781) return ['thunder', 'tornado'];
  if (c >= 200 && c < 300) return ['thunder', null];
  if (c >= 300 && c < 400) return ['lightRain', null];
  if (c === 500) return ['lightRain', null];
  if (c === 501) return ['rain', null];
  if (c === 502) return ['heavyRain', null];
  if (c === 503) return ['storm', null];
  if (c === 504) return ['storm', 'extremeRain'];
  if (c === 511) return ['freezing', null];
  if (c === 520) return ['shower', 'lightShower'];
  if (c === 522) return ['shower', 'heavyShower'];
  if (c >= 520 && c < 600) return ['shower', null];
  if (c === 600) return ['lightSnow', null];
  if (c === 601) return ['snow', null];
  if (c === 602) return ['heavySnow', null];
  if (c === 613) return ['sleet', 'sleetShower'];
  if (c >= 611 && c <= 616) return ['sleet', null];
  if (c === 620) return ['lightSnow', 'snowShower'];
  if (c === 621) return ['snow', 'snowShower'];
  if (c === 622) return ['heavySnow', 'snowShower'];
  if (c === 701) return ['fog', 'mist'];
  if (c === 741) return ['fog', null];
  if (c === 711) return ['haze', 'smoke'];
  if (c === 721) return ['haze', null];
  if (c === 731 || c === 751) return ['dust', 'blowingSand'];
  if (c === 761) return ['dust', 'floatingDust'];
  if (c === 762) return ['dust', 'volcanicAsh'];
  if (c === 771) return ['overcast', 'squall'];
  if (c === 800) return ['clear', null];
  if (c === 801) return ['few', null];
  if (c === 802 || c === 803) return ['partly', null];
  if (c === 804) return ['overcast', null];
  return [null, null];
}

const amount = x => (x?.rain?.['3h'] ?? 0) + (x?.snow?.['3h'] ?? 0);

function parseCurrent(j) {
  if (!j || !j.main || num(j.main.temp) == null) return null;
  const [cat, detail] = owmToCat(j.weather?.[0]?.id);
  const t = num(j.dt) * 1000;
  return {
    time: t, temp: num(j.main.temp), feels: num(j.main.feels_like), humidity: num(j.main.humidity),
    wind: kmh(num(j.wind?.speed)), windDeg: num(j.wind?.deg), gust: kmh(num(j.wind?.gust)), pressure: num(j.main.pressure),
    precip: (j.rain?.['1h'] ?? 0) + (j.snow?.['1h'] ?? 0), visibility: j.visibility == null ? null : num(j.visibility) / 1000,
    cat, detail, isDay: j.sys?.sunrise && j.sys?.sunset ? t >= j.sys.sunrise * 1000 && t < j.sys.sunset * 1000 : null,
  };
}

// 3-hourly steps. Each step stands for the 3 hours around it when the day's category is worked out (dailyCat wants hours);
// a day is kept only when all 8 steps are there (today is partial and left to the other sources).
function parseForecast(j, tzOffset = null) {
  const off = tzOffset ?? num(j?.city?.timezone) ?? 0;
  const hourly = (j?.list || []).map(x => {
    const [cat, detail] = owmToCat(x.weather?.[0]?.id);
    return {
      t: num(x.dt) * 1000, temp: num(x.main?.temp), humidity: num(x.main?.humidity), feels: num(x.main?.feels_like),
      cat, detail, pop: x.pop == null ? null : num(x.pop) * 100, precip: amount(x) / 3, pressure: num(x.main?.pressure),
      wind: kmh(num(x.wind?.speed)), windDeg: num(x.wind?.deg), gust: kmh(num(x.wind?.gust)),
      isDay: x.sys?.pod ? x.sys.pod === 'd' : null,
    };
  }).filter(h => h.temp != null && Number.isFinite(h.t));
  const localDate = t => new Date(t + off * 1000).toISOString().slice(0, 10);
  const hours = hourly.flatMap(h => [-1, 0, 1].map(k => ({ t: h.t + k * H, cat: h.cat, precip: h.precip })));
  const byDate = new Map();
  for (const h of hourly) {
    const d = localDate(h.t);
    if (!byDate.has(d)) byDate.set(d, []);
    byDate.get(d).push(h);
  }
  const daily = [...byDate.entries()].filter(([, L]) => L.length >= 8).map(([date, L]) => ({
    date, max: Math.max(...L.map(h => h.temp)), min: Math.min(...L.map(h => h.temp)),
    cat: dailyCat(hours, date, off), pop: Math.max(...L.map(h => h.pop ?? 0)),
  }));
  return { hourly, daily, tzOffset: off };
}

class OwmError extends Error { constructor(msg, status) { super(msg); this.status = status; } }

async function call(key, path) {
  if (!key) throw new OwmError('未配置 OpenWeatherMap Key', 0);
  const r = await http.getJson(`https://api.openweathermap.org/data/2.5/${path}&units=metric&appid=${encodeURIComponent(key)}`,
    { timeoutMs: 12000 });
  if (!r.ok) throw new OwmError(`OpenWeatherMap 返回 HTTP ${r.status}`, r.status);
  return r.body;
}

async function fetchForecast(key, loc, tzOffset = null) {
  const q = `lat=${loc.lat.toFixed(4)}&lon=${loc.lon.toFixed(4)}`;
  const [cur, fc] = await Promise.all([call(key, `weather?${q}`), call(key, `forecast?${q}`)]);
  const { hourly, daily } = parseForecast(fc, tzOffset);
  return { source: 'owm', label: LABEL, upstream: 'owm', current: parseCurrent(cur), hourly, daily };
}

async function test(key) {
  const j = await call(key, 'weather?lat=51.51&lon=-0.13');
  return `51.51, -0.13 · ${num(j?.main?.temp)}°`;
}

module.exports = { owmToCat, parseCurrent, parseForecast, fetchForecast, test, LABEL, OwmError };
