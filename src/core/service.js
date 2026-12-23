const fs = require('fs');
const path = require('path');
const { writeFileAtomic } = require('./fsx');
const { EventEmitter } = require('events');
const om = require('./providers/openmeteo');
const qw = require('./providers/qweather');
const owm = require('./providers/owm');
const tomorrow = require('./providers/tomorrow');
const weatherapi = require('./providers/weatherapi');
const metar = require('./providers/metar');
const registry = require('./providers/registry');
const geocode = require('./geo/geocode');
const bias = require('./fusion/bias');
const popcal = require('./fusion/popcal');
const P = require('./fusion/priors.json');
const { fuse } = require('./fusion/fuse');
const { applyNowcast } = require('./fusion/nowcast');
const { restOfToday } = require('./fusion/today');
const { aqiCategory } = require('./codes');

const MIN = 60e3;
const H = 3600e3;
const STALE_KEEP = 6 * 60 * MIN;   // a source's last good result may stand in for up to 6 h (with decaying weight)
const MINUTELY_NA_KEEP = 30 * 24 * 60 * MIN;   // a location without minutely data is not asked again for 30 days
const MINUTELY_ERR_KEEP = 24 * 60 * MIN;       // after an error, wait a day (an outage must not lock it out for a month)

// height difference of an airport and a spot, null when either is unknown
const heightDiff = (a, b) => (Number.isFinite(a) && Number.isFinite(b) ? a - b : null);

class WeatherService extends EventEmitter {
  constructor({ getConfig, getQWeather, getApiKeys = () => ({}), cachePath }) {
    super();
    this.getConfig = getConfig;
    this.getQWeather = getQWeather; // () => {host, key} | null
    this.getApiKeys = getApiKeys;   // () => {owm, tio, wapi} (keys of the other API platforms; missing = not used)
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
    // "no minutely data here" markers: {"<lat>,<lon>": untilMs}
    this.minutelyNaPath = path.join(path.dirname(cachePath), 'minutely-na.json');
    try { this.minutelyNa = JSON.parse(fs.readFileSync(this.minutelyNaPath, 'utf8')) || {}; } catch { this.minutelyNa = {}; }
    for (const [k, until] of Object.entries(this.minutelyNa)) if (!(until > Date.now())) delete this.minutelyNa[k];
    // learned bias store: one plain-data state per learning airport, loaded lazily
    this.biasDir = path.join(path.dirname(cachePath), 'bias');
    this.biasStates = new Map();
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

  write(file, data) {
    try { writeFileAtomic(file, JSON.stringify(data)); } catch (e) { console.error('cache save failed', e.message); }
  }

  saveCache() {
    // drop cached data of locations the user has removed
    const ids = new Set(this.locations().map((l) => l.id));
    for (const k of Object.keys(this.results)) if (!ids.has(k)) delete this.results[k];
    for (const k of Object.keys(this.raw)) if (!ids.has(k)) delete this.raw[k];
    this.write(this.cachePath, this.results);
    this.write(this.rawPath, this.raw);
    this.write(this.minutelyNaPath, this.minutelyNa);
  }

  biasPath(id) {
    return path.join(this.biasDir, `${id}.json`);
  }

  loadBias(station) {
    const cached = this.biasStates.get(station.id);
    if (cached) return cached;
    let state = null;
    try { state = JSON.parse(fs.readFileSync(this.biasPath(station.id), 'utf8')); } catch {}
    if (!state || typeof state !== 'object' || !state.station || !state.table
      || !state.obs || !Array.isArray(state.pending) || !state.gate) {
      state = bias.createState({ id: station.id, lat: station.lat, lon: station.lon, elev: station.elev });
    }
    bias.migrate(state);
    this.biasStates.set(station.id, state);
    return state;
  }

  saveBias(state, keepIds = []) {
    try {
      fs.mkdirSync(this.biasDir, { recursive: true });
      this.write(this.biasPath(state.station.id), state);
    } catch (e) {
      console.error('bias save failed', e.message);
    }
    this.trimBiasDir(keepIds);
  }

  // keep the store small: over 20 MB, drop least recently modified stations until under 15 MB
  trimBiasDir(keepIds = []) {
    const LIMIT = 20 * 1024 * 1024, TARGET = 15 * 1024 * 1024;
    try {
      const files = fs.readdirSync(this.biasDir)
        .filter((f) => f.endsWith('.json'))
        .map((f) => {
          const file = path.join(this.biasDir, f);
          const st = fs.statSync(file);
          return { file, id: f.slice(0, -5), size: st.size, mtime: st.mtimeMs };
        });
      let total = files.reduce((a, f) => a + f.size, 0);
      if (total <= LIMIT) return;
      const keep = new Set(keepIds);
      files.sort((a, b) => a.mtime - b.mtime);
      for (const f of files) {
        if (total <= TARGET) break;
        if (keep.has(f.id)) continue;
        try {
          fs.unlinkSync(f.file);
          total -= f.size;
          this.biasStates.delete(f.id);
        } catch {}
      }
    } catch (e) {
      console.error('bias trim failed', e.message);
    }
  }

  // for a future "clear learning data" button
  clearLearning() {
    try { fs.rmSync(this.biasDir, { recursive: true, force: true }); } catch (e) { console.error('bias clear failed', e.message); }
    this.biasStates.clear();
  }

  // Replace failed sources by their last good result (if recent and for the same coordinates); remember good ones.
  withFallback(loc, sources, now) {
    const mem = (this.raw[loc.id] ||= {});
    return sources.map((s) => {
      if (s.na) return s;
      if (!s.error) {
        if (!s.cachedAt) mem[s.source] = { data: s, at: now, lat: loc.lat, lon: loc.lon };
        return s;
      }
      const last = mem[s.source];
      const age = last ? now - last.at : Infinity;
      if (!last || age > STALE_KEEP || last.lat !== loc.lat || last.lon !== loc.lon) return s;
      const d = last.data;
      // model "now" can be re-read from the stored hourly series; an observation can't, so it just ages
      const current = s.source.startsWith('om_') || s.source === 'tio' ? om.currentFromHourly(d.hourly || [], now) : d.current;
      return { ...d, current, staleAgeMs: age, staleError: s.error };
    });
  }

  // The other API platforms (one model-like vote each). Tomorrow.io's free quota (25 calls an hour) allows one call per
  // location every 30 minutes; in between its last answer is reused, "now" read again from its hours.
  apiForecasts(loc, tzOffset, now, wrap) {
    const keys = this.getApiKeys() || {};
    const jobs = [];
    if (keys.owm) jobs.push(wrap('owm', owm.LABEL, owm.fetchForecast(keys.owm, loc, tzOffset)));
    if (keys.wapi) jobs.push(wrap('wapi', weatherapi.LABEL, weatherapi.fetchForecast(keys.wapi, loc)));
    if (keys.tio) {
      const last = this.raw[loc.id]?.tio;
      if (last && now - last.at < tomorrow.MIN_INTERVAL_MIN * MIN && last.lat === loc.lat && last.lon === loc.lon) {
        jobs.push(Promise.resolve({ ...last.data, current: om.currentFromHourly(last.data.hourly || [], now), cachedAt: last.at }));
      } else jobs.push(wrap('tio', tomorrow.LABEL, tomorrow.fetchForecast(keys.tio, loc, tzOffset, now)));
    }
    return jobs;
  }

  async fetchOne(loc) {
    const qcfg = this.getQWeather();
    const now = Date.now();
    const { keys: modelKeys, na } = om.modelsFor(loc);
    const wrap = (key, label, p) => p.catch(e => ({ source: key, label, error: String(e.message || e) }));
    const omResults = await om.fetchModels(modelKeys, loc, now)
      .catch(e => modelKeys.map(k => ({ source: k, label: om.MODELS[k].label, error: String(e.message || e) })));
    const tzOffset = omResults.find(r => !r.error)?.tzOffset ?? this.results[loc.id]?.tzOffset ?? 8 * 3600;
    // The location's elevation is needed both by fuse() and by the bias shrink factor. Nobody is asked for it: it comes with
    // every Open-Meteo answer (90 m elevation model) and never changes, so the last one known for these coordinates stands
    // in when a request fails. Unknown stays unknown (null), it is never taken as 0 m.
    const prev = this.results[loc.id];
    const samePlace = prev && prev.lat === loc.lat && prev.lon === loc.lon;
    const elevation = omResults.find(r => !r.error && r.elevation != null)?.elevation ?? (samePlace ? prev.elevation : null) ?? null;

    const sources = [...omResults, ...na];
    let air = null, minutely = null;
    const errors = [];
    if (qcfg) {
      const mKey = `${loc.lat.toFixed(2)},${loc.lon.toFixed(2)}`;
      const fetchMinutely = async () => {
        if ((this.minutelyNa[mKey] || 0) > now) return null;
        try {
          const m = await qw.fetchMinutely(qcfg, loc);
          if (!m || !m.items.length) { this.minutelyNa[mKey] = now + MINUTELY_NA_KEEP; return null; }
          return m;
        } catch (e) {
          errors.push('和风分钟降水: ' + e.message);
          this.minutelyNa[mKey] = now + MINUTELY_ERR_KEEP;
          return null;
        }
      };
      const [f, a, m] = await Promise.all([
        wrap('qw', '和风天气', qw.fetchForecast(qcfg, loc, tzOffset)),
        qw.fetchAir(qcfg, loc).catch(e => { errors.push('和风空气质量: ' + e.message); return null; }),
        fetchMinutely(),
      ]);
      sources.push(f); air = a; minutely = m;
    }
    sources.push(...await Promise.all(this.apiForecasts(loc, tzOffset, now, wrap)));
    if (!air) {
      air = await om.fetchAir(loc).catch(() => null);
      if (air) air.category = aqiCategory(air.aqi);
    }
    const { use, na: localNa } = registry.localProvidersFor(loc, this.getConfig().providers);
    const localResults = await Promise.all(use.map(p => p.fetch(loc, { now })
      .catch(e => ({ source: p.id, label: p.label, upstream: p.id, error: String(e.message || e) }))));
    sources.push(...localResults, ...localNa);
    const used = restOfToday(this.withFallback(loc, sources, now), { now, tzOffset });
    const okCount = used.filter(s => !s.error && !s.na).length;
    if (!okCount) throw new Error(sources.filter(s => s.error).map(s => `${s.label}: ${s.error}`).join('; '));

    // Local bias correction: learn at the nearby airports, then subtract at this location. Nothing here may make
    // a refresh fail; on any error we report it and fuse the uncorrected sources.
    let corrected = used;
    try {
      const stations = await metar.nearbyStations(loc, now, { maxKm: P.bias.maxStationKm, limit: P.bias.maxStations });
      if (!stations.length) {
        corrected = used.map((s) => (s && !s.error && !s.na && !(s.observed && s.obs)
          ? { ...s, bias: { status: 'none' } } : s));
      } else {
        const states = new Map();
        for (const st of stations) states.set(st.id, this.loadBias(st));

        // b. observations: one history call for the stations without a report in the last 3 hours
        const changed = new Set();   // stations whose store must be written again
        const need = stations.filter((st) => {
          const obs = states.get(st.id).obs || {};
          const latest = Object.keys(obs).reduce((m, k) => Math.max(m, Number(k) || 0), 0);
          return latest < now - 3 * H;
        });
        if (need.length) {
          const ids = need.map((st) => st.id);
          // fetch back to the oldest gap (a sleeping PC can miss a day), at most 72 h
          const latestOf = st => Object.keys(states.get(st.id).obs || {}).reduce((m, k) => Math.max(m, Number(k) || 0), 0);
          const oldest = Math.min(...need.map(latestOf));
          const hours = oldest ? Math.min(72, Math.ceil((now - oldest) / H) + 1) : 72;
          const rows = await metar.history(ids, hours);
          for (const id of ids) changed.add(id);
          for (const row of rows) {
            const state = states.get(row.station);
            if (!state) continue;
            bias.addObs(state, { t: row.t, temp: row.temp });
            popcal.addReports(state, [{ t: row.t, wet: row.wet }]);   // wet/dry truth for the pop calibration
          }
        }

        // c. forecasts at each station's position, at most once every 3 hours per station
        for (const st of stations) {
          const state = states.get(st.id);
          if (now - (state.lastFcAt || 0) < 3 * H) continue;
          const stLoc = { lat: st.lat, lon: st.lon, elev: st.elev };
          const got = [];
          const jobs = [om.fetchModels(om.modelsFor(stLoc).keys, stLoc, now)
            .then((r) => got.push(...r)).catch(() => {})];
          if (qcfg) jobs.push(qw.fetchForecast(qcfg, stLoc, tzOffset).then((r) => got.push(r)).catch(() => {}));
          // the API platforms learn too, except Tomorrow.io (its hourly quota is kept for the locations)
          const keys = this.getApiKeys() || {};
          if (keys.owm) jobs.push(owm.fetchForecast(keys.owm, stLoc, tzOffset).then((r) => got.push(r)).catch(() => {}));
          if (keys.wapi) jobs.push(weatherapi.fetchForecast(keys.wapi, stLoc).then((r) => got.push(r)).catch(() => {}));
          for (const p of registry.localProvidersFor(stLoc, this.getConfig().providers).use) {
            if (p.id === 'metar') continue;
            jobs.push(p.fetch(stLoc, { now }).then((r) => got.push(r)).catch(() => {}));
          }
          await Promise.all(jobs);
          bias.record(state, got, now);
          popcal.record(state, got, now);
          state.lastFcAt = now;
          // an airport without a published height: the elevation model's height at its position
          state.station.elev ??= got.find(s => s && !s.error && s.elevation != null)?.elevation ?? null;
          changed.add(st.id);
        }

        // d. score what can be scored, keep the stores small, save
        const keepIds = stations.map((st) => st.id);
        for (const st of stations) {
          const state = states.get(st.id);
          const scored = [bias.update(state), popcal.update(state)].some(Boolean);
          bias.prune(state, now);
          popcal.prune(state, now);
          if (scored || changed.has(st.id)) this.saveBias(state, keepIds);
        }

        // e/f. distance/height-shrunk correction at this location
        const learn = stations.map((st) => ({
          state: states.get(st.id),
          k: bias.shrink(st.km, heightDiff(st.elev ?? states.get(st.id).station.elev, elevation)),
          distKm: st.km,
        }));
        corrected = bias.applyToSources(used, learn, { now, lon: loc.lon, tzOffset });
        // hourly precipitation probability: calibrated with its own transfer factor (no distance/height decay)
        const learnPop = stations.map((st) => ({ state: states.get(st.id), k: popcal.shrink(st.km), distKm: st.km }));
        corrected = popcal.applyToSources(corrected, learnPop, { now });
      }
    } catch (e) {
      errors.push('本地订正: ' + String(e.message || e));
      corrected = used;
    }

    const fused = fuse(corrected, { userWeights: this.getConfig().weights, tzOffset, now, loc, elevation });
    fused.current = applyNowcast(fused.current, minutely, now);
    return { ...fused, air, minutely, errors, elevation, updatedAt: Date.now() };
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
