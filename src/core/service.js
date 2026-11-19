const fs = require('fs');
const path = require('path');
const { writeFileAtomic } = require('./fsx');
const { EventEmitter } = require('events');
const om = require('./providers/openmeteo');
const qw = require('./providers/qweather');
const registry = require('./providers/registry');
const geocode = require('./geo/geocode');
const { fuse } = require('./fusion/fuse');
const { applyNowcast } = require('./fusion/nowcast');
const { aqiCategory } = require('./codes');

const MIN = 60e3;
const STALE_KEEP = 6 * 60 * MIN;   // a source's last good result may stand in for up to 6 h (with decaying weight)

class WeatherService extends EventEmitter {
  constructor({ getConfig, getQWeather, cachePath }) {
    super();
    this.getConfig = getConfig;
    this.getQWeather = getQWeather; // () => {host, key} | null
    this.cachePath = cachePath;
    this.results = {};   // id -> result
    this.inflight = new Set();
    try { this.results = JSON.parse(fs.readFileSync(cachePath, 'utf8')) || {}; } catch { this.results = {}; }
    // results cached by an older version lack per-source status: keep showing them, but refresh right away
    for (const r of Object.values(this.results)) {
      if (r && Array.isArray(r.sources) && !r.sources.every((s) => 'status' in s)) r.updatedAt = 0;
    }
    // last good raw result per location per source: {locId: {source: {data, at, lat, lon}}}
    this.rawPath = path.join(path.dirname(cachePath), 'sources-cache.json');
    try { this.raw = JSON.parse(fs.readFileSync(this.rawPath, 'utf8')) || {}; } catch { this.raw = {}; }
  }

  locations() {
    const c = this.getConfig();
    const list = c.locations || [];
    const homeId = list.some((l) => l.id === c.homeId) ? c.homeId : list[0]?.id;
    return list.map((l) => ({ ...l, isHome: l.id === homeId }));
  }

  state() {
    return this.locations().map(l => ({ ...l, result: this.results[l.id] || null, loading: this.inflight.has(l.id) }));
  }

  saveCache() {
    const write = (file, data) => {
      try { writeFileAtomic(file, JSON.stringify(data)); } catch (e) { console.error('cache save failed', e.message); }
    };
    // drop cached data of locations the user has removed
    const ids = new Set(this.locations().map((l) => l.id));
    for (const k of Object.keys(this.results)) if (!ids.has(k)) delete this.results[k];
    for (const k of Object.keys(this.raw)) if (!ids.has(k)) delete this.raw[k];
    write(this.cachePath, this.results);
    write(this.rawPath, this.raw);
  }

  // Replace failed sources by their last good result (if recent and for the same coordinates); remember good ones.
  withFallback(loc, sources, now) {
    const mem = (this.raw[loc.id] ||= {});
    return sources.map((s) => {
      if (s.na) return s;
      if (!s.error) {
        mem[s.source] = { data: s, at: now, lat: loc.lat, lon: loc.lon };
        return s;
      }
      const last = mem[s.source];
      const age = last ? now - last.at : Infinity;
      if (!last || age > STALE_KEEP || last.lat !== loc.lat || last.lon !== loc.lon) return s;
      const d = last.data;
      // model "now" can be re-read from the stored hourly series; an observation can't, so it just ages
      const current = s.source.startsWith('om_') ? om.currentFromHourly(d.hourly || [], now) : d.current;
      return { ...d, current, staleAgeMs: age, staleError: s.error };
    });
  }

  async fetchOne(loc) {
    const qcfg = this.getQWeather();
    const region = loc.region || 'OTHER';
    const now = Date.now();
    const { keys: modelKeys, na } = om.modelsFor(loc, region);
    const wrap = (key, label, p) => p.catch(e => ({ source: key, label, error: String(e.message || e) }));
    const omResults = await om.fetchModels(modelKeys, loc, now)
      .catch(e => modelKeys.map(k => ({ source: k, label: om.MODELS[k].label, error: String(e.message || e) })));
    const tzOffset = omResults.find(r => !r.error)?.tzOffset ?? this.results[loc.id]?.tzOffset ?? 8 * 3600;

    const sources = [...omResults, ...na];
    let air = null, minutely = null;
    const errors = [];
    if (qcfg) {
      const [f, a, m] = await Promise.all([
        wrap('qw', '和风天气', qw.fetchForecast(qcfg, loc, tzOffset)),
        qw.fetchAir(qcfg, loc, region).catch(e => { errors.push('和风空气质量: ' + e.message); return null; }),
        region === 'CN'
          ? qw.fetchMinutely(qcfg, loc).catch(e => { errors.push('和风分钟降水: ' + e.message); return null; })
          : Promise.resolve(null),
      ]);
      sources.push(f); air = a; minutely = m;
    }
    if (!air) {
      air = await om.fetchAir(loc).catch(() => null);
      if (air) air.category = aqiCategory(air.aqi);
    }
    const { use, na: localNa } = registry.localProvidersFor(loc, this.getConfig().providers);
    const localResults = await Promise.all(use.map(p => p.fetch(loc, { now })
      .catch(e => ({ source: p.id, label: p.label, upstream: p.id, error: String(e.message || e) }))));
    sources.push(...localResults, ...localNa);
    const used = this.withFallback(loc, sources, now);
    const okCount = used.filter(s => !s.error && !s.na).length;
    if (!okCount) throw new Error(sources.filter(s => s.error).map(s => `${s.label}: ${s.error}`).join('; '));
    const elevation = omResults.find(r => !r.error && r.elevation != null)?.elevation ?? null;
    const fused = fuse(used, { region, userWeights: this.getConfig().weights, tzOffset, now, loc, elevation });
    fused.current = applyNowcast(fused.current, minutely, now);
    return { ...fused, air, minutely, errors, updatedAt: Date.now() };
  }

  async refresh(id, force = false) {
    const loc = this.locations().find(l => l.id === id);
    if (!loc || this.inflight.has(id)) return;
    const prev = this.results[id];
    const interval = (loc.isHome ? this.getConfig().refreshMinutes || 15 : 60) * MIN;
    if (!force && prev && !prev.failed && prev.updatedAt && Date.now() - prev.updatedAt < interval
        && prev.lat === loc.lat && prev.lon === loc.lon) return;
    this.inflight.add(id);
    this.emit('update', this.state());
    try {
      const r = await this.fetchOne(loc);
      this.results[id] = { ...r, lat: loc.lat, lon: loc.lon, failed: false };
    } catch (e) {
      this.results[id] = { ...(prev || {}), failed: true, lastError: String(e.message || e), failedAt: Date.now() };
    } finally {
      this.inflight.delete(id);
      this.saveCache();
      this.emit('update', this.state());
    }
  }

  // called when the user switches to a location on the card
  refreshIfStale(id, maxAgeMin = 15) {
    const r = this.results[id];
    if (!r || r.failed || !r.updatedAt || Date.now() - r.updatedAt > maxAgeMin * MIN) return this.refresh(id, true);
  }

  async refreshAll(force = false) {
    await Promise.all(this.locations().map(l => this.refresh(l.id, force)));
  }

  start() {
    this.refreshAll(false);
    clearInterval(this.timer);
    this.timer = setInterval(() => {
      // failed fetches retry after 3 minutes; otherwise refresh() checks staleness itself
      for (const l of this.locations()) {
        const r = this.results[l.id];
        if (r && r.failed && Date.now() - (r.failedAt || 0) > 3 * MIN) this.refresh(l.id, true);
        else this.refresh(l.id, false);
      }
    }, MIN);
  }

  stop() { clearInterval(this.timer); }

  // QWeather GeoAPI (city/district level, needs key) + OpenStreetMap (streets, POIs); Open-Meteo as last resort.
  async search(q) {
    const qcfg = this.getQWeather();
    const [qwRes, osmRes] = await Promise.all([
      qcfg ? qw.search(qcfg, q).then((r) => r.map((x) => ({ ...x, source: '和风' }))).catch(() => []) : Promise.resolve([]),
      geocode.searchOsm(q).catch(() => []),
    ]);
    let list = geocode.dedupe([...qwRes, ...osmRes]);
    if (!list.length) list = (await om.search(q).catch(() => [])).map((x) => ({ ...x, source: 'Open-Meteo' }));
    if (!list.length && !qcfg && !osmRes.length) throw new Error('搜索服务暂时连不上，请检查网络，或直接输入经纬度');
    return list.slice(0, 12);
  }
}

module.exports = { WeatherService };
