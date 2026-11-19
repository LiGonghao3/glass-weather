// QWeather (和风天气) client: v1 weather + air quality, v7 minutely precipitation, v2 GeoAPI.
// Auth: per-developer API Host + `X-QW-Api-Key` header.
const { fromQWeather } = require('../codes');
const http = require('../http');

const num = v => (v == null || v === '' || Number.isNaN(Number(v)) ? null : Number(v));
const val = o => (o && typeof o === 'object' ? num(o.value) : num(o));
const kmh = o => {
  const v = val(o);
  if (v == null) return null;
  return /m\/s|mps/i.test(o?.unit || '') ? v * 3.6 : v;
};
const pct = v => (v == null ? null : (v <= 1 ? v * 100 : v));

function normHost(h) {
  return String(h || '').trim().replace(/^https?:\/\//i, '').split(/[/?#\s]/)[0];
}

class QWeatherError extends Error {
  constructor(msg, status) { super(msg); this.status = status; }
}

async function call(cfg, path, timeoutMs = 12000) {
  const host = normHost(cfg.host);
  if (!host || !cfg.key) throw new QWeatherError('未配置和风天气 API Host / Key', 0);
  const r = await http.getJson(`https://${host}${path}`, { headers: { 'X-QW-Api-Key': cfg.key }, timeoutMs });
  const body = r.body;
  if (!r.ok) {
    const e = body?.error;
    throw new QWeatherError(e ? `${e.title || e.type || 'Error'}${e.detail ? ': ' + e.detail : ''}` : `HTTP ${r.status}`, r.status);
  }
  if (body && body.code && body.code !== '200') throw new QWeatherError(`code ${body.code}`, Number(body.code));
  return body;
}

const ll = loc => `${loc.lat.toFixed(2)}/${loc.lon.toFixed(2)}`;
const lonlat = loc => encodeURIComponent(`${loc.lon.toFixed(2)},${loc.lat.toFixed(2)}`);

async function fetchForecast(cfg, loc, tzOffset = 0) {
  const [cur, hr, dy] = await Promise.all([
    call(cfg, `/weather/v1/current/${ll(loc)}?lang=zh`),
    call(cfg, `/weather/v1/hourly/${ll(loc)}?hours=48&lang=zh`),
    call(cfg, `/weather/v1/daily/${ll(loc)}?days=7&lang=zh`),
  ]);
  const localDate = s => new Date(Date.parse(s) + tzOffset * 1000).toISOString().slice(0, 10);
  const current = cur && cur.temperature ? {
    time: cur.validTime ? Date.parse(cur.validTime) : Date.now(),
    temp: val(cur.temperature), feels: val(cur.feelsLike), humidity: pct(num(cur.humidity)),
    wind: kmh(cur.wind?.speed), windDeg: num(cur.wind?.direction?.degree), windScale: num(cur.wind?.scale),
    gust: kmh(cur.windGust), pressure: val(cur.pressure), precip: val(cur.precipitation?.amount),
    visibility: val(cur.visibility), uv: num(cur.uvIndex),
    cat: fromQWeather(cur.condition?.code, cur.condition?.text), text: cur.condition?.text || null,
  } : null;
  const hourly = (hr?.hours || []).map(h => ({
    t: Date.parse(h.forecastTime), temp: val(h.temperature),
    cat: fromQWeather(h.condition?.code, h.condition?.text),
    pop: pct(num(h.precipitation?.probability)), precip: val(h.precipitation?.amount),
  })).filter(x => x.temp != null && Number.isFinite(x.t));
  const daily = (dy?.days || []).map(d => {
    const day = d.daytime || {}, night = d.nighttime || {};
    const pops = [num(day.precipitation?.probability), num(night.precipitation?.probability)].filter(v => v != null);
    return {
      date: localDate(d.forecastStartTime), max: val(d.temperatureMax), min: val(d.temperatureMin),
      cat: fromQWeather(day.condition?.code, day.condition?.text), text: day.condition?.text || null,
      pop: pops.length ? pct(Math.max(...pops)) : null,
      sunrise: d.astro?.sunrise ? Date.parse(d.astro.sunrise) : null,
      sunset: d.astro?.sunset ? Date.parse(d.astro.sunset) : null,
      uv: num(d.uvIndexMax),
    };
  }).filter(x => x.max != null);
  // QWeather "now" is station-based (an observation), but the station's position isn't published:
  // fusion uses an assumed distance for it (priors.js ASSUMED_OBS)
  return { source: 'qw', label: '和风天气', observed: current != null, current, hourly, daily };
}

async function fetchMinutely(cfg, loc) {
  const j = await call(cfg, `/v7/minutely/5m?location=${lonlat(loc)}&lang=zh`);
  return {
    summary: j.summary || '',
    updateTime: j.updateTime ? Date.parse(j.updateTime) : Date.now(),
    items: (j.minutely || []).map(m => ({ t: Date.parse(m.fxTime), precip: num(m.precip) || 0, type: m.type })),
  };
}

async function fetchAir(cfg, loc, region) {
  const j = await call(cfg, `/airquality/v1/current/${ll(loc)}?lang=zh`);
  const idx = j?.indexes || [];
  if (!idx.length) return null;
  const pick = (region === 'CN' && idx.find(i => /^cn/i.test(i.code)))
    || idx.find(i => i.code !== 'qaqi' && i.code !== 'us-epa') || idx.find(i => i.code === 'us-epa') || idx[0];
  const pm = code => num(j.pollutants?.find(p => p.code === code)?.concentration?.value);
  return {
    aqi: num(pick.aqi), display: pick.aqiDisplay, category: pick.category, standard: pick.code,
    primary: pick.primaryPollutant?.name || null, pm25: pm('pm2p5'), pm10: pm('pm10'),
    advice: pick.health?.advice?.generalPopulation || null, source: '和风天气',
  };
}

async function search(cfg, name) {
  const j = await call(cfg, `/geo/v2/city/lookup?location=${encodeURIComponent(name)}&number=10&lang=zh`);
  return (j.location || []).map(l => ({
    name: l.name, lat: Number(l.lat), lon: Number(l.lon),
    desc: [l.adm2 !== l.name ? l.adm2 : null, l.adm1, l.country].filter(Boolean).join(' · '),
    region: l.country === '中国' && !/香港|澳门|台湾/.test(l.adm1 || '') ? 'CN' : 'OTHER',
  }));
}

// Lightweight connectivity test used by the settings page.
async function test(cfg) {
  const j = await call(cfg, `/weather/v1/current/39.90/116.40?lang=zh`);
  return { ok: true, sample: `北京 ${val(j.temperature)}° ${j.condition?.text || ''}` };
}

module.exports = { fetchForecast, fetchMinutely, fetchAir, search, test, normHost, QWeatherError };
