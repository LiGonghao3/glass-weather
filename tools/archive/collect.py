#!/usr/bin/env python3
"""Forecast/observation archiver for weight training (A0 in docs/weight-training-plan.md).

Stores RAW responses (no parsing) so they can be re-parsed later. Standard library only.
Run hourly from cron; each run decides which sources are due from the current UTC hour.

Layout under GW_ROOT (default ~/glass-weather):
  app/tools/archive/{collect.py,sites.csv}   code (this file)
  data/archive/<src>/<YYYY>/<MM>/<YYYY-MM-DD>.jsonl.gz   one JSON record per line, UTC fetch date
  data/state/        caches, quota counters, lock
  data/health/       daily health reports
  logs/              collect-YYYY-MM.log
  secrets/qweather.env   QWEATHER_HOST=..., QWEATHER_KEY=...  (chmod 600; qweather is skipped without it)
"""
import argparse, csv, fcntl, gzip, io, json, math, os, shutil, sys, time, urllib.error, urllib.parse, urllib.request
from datetime import datetime, timedelta, timezone

ROOT = os.path.expanduser(os.environ.get('GW_ROOT', '~/glass-weather'))
APP = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.join(ROOT, 'data')
STATE = os.path.join(DATA, 'state')
LOGS = os.path.join(ROOT, 'logs')
SECRETS = os.path.join(ROOT, 'secrets', 'qweather.env')
UA = 'glass-weather-archive/0.1 (research)'

MIN_FREE_GB = float(os.environ.get('GW_MIN_FREE_GB', '3'))     # never fill the shared disk below this
MAX_DATA_GB = float(os.environ.get('GW_MAX_DATA_GB', '8'))     # our own hard cap
QW_MONTHLY_CAP = int(os.environ.get('GW_QW_MONTHLY_CAP', '30000'))  # leave room for the widget itself (free tier: 50k)

# ---------- schedule (UTC hour) ----------
# hourly: observations; every 3 h: short forecasts + air quality; every 6/12 h: full forecasts.
def due(src, h):
    every = {
        'metar': 1, 'hko_obs': 1, 'nws_obs': 1, 'dwd_obs': 1, 'jma_obs': 1, 'nea_obs': 1,
        'hko_fcst': 3, 'nws_fcst': 3, 'dwd_fcst': 3, 'qw_now': 3, 'om_aq': 6,
        'qw_fcst': 6, 'jma_fcst': 6, 'nea_fcst': 6, 'om': 12,
    }[src]
    return h % every == 2 % every

ALL_SOURCES = ['metar', 'hko_obs', 'hko_fcst', 'nws_obs', 'nws_fcst', 'dwd_obs', 'dwd_fcst', 'jma_obs', 'jma_fcst',
               'nea_obs', 'nea_fcst', 'qw_now', 'qw_fcst', 'om', 'om_aq']

# ---------- Open-Meteo model set (mirrors src/core/providers/openmeteo.js) ----------
OM_GLOBAL = ['best_match', 'ecmwf_ifs', 'gfs_seamless', 'icon_seamless', 'jma_seamless', 'ukmo_seamless',
             'meteofrance_seamless', 'gem_seamless']
OM_REGIONAL = {  # model: boxes [latMin, latMax, lonMin, lonMax]
    'knmi_harmonie_arome_europe': [[35, 72, -15, 35]],
    'dmi_harmonie_arome_europe': [[35, 75, -30, 45]],
    'metno_nordic': [[52, 73, -2, 35]],
    'meteoswiss_icon_ch2': [[42, 50, 0, 17]],
    'italia_meteo_arpae_icon_2i': [[33, 50, 2, 22]],
}
OM_HOURLY = ('temperature_2m,dew_point_2m,relative_humidity_2m,apparent_temperature,weather_code,'
             'precipitation_probability,precipitation,pressure_msl,wind_speed_10m,wind_direction_10m,'
             'wind_gusts_10m,cloud_cover,uv_index')
OM_DAILY = 'weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max,precipitation_sum,uv_index_max'
OM_AQ_HOURLY = 'pm2_5,pm10,ozone,nitrogen_dioxide,sulphur_dioxide,carbon_monoxide,us_aqi,european_aqi'

def om_models(site):
    m = list(OM_GLOBAL)
    if site['service_region'] in ('CN', 'HK', 'MO'):
        m.append('cma_grapes_global')
    for name, boxes in OM_REGIONAL.items():
        if any(b[0] <= site['lat'] <= b[1] and b[2] <= site['lon'] <= b[3] for b in boxes):
            m.append(name)
    return m

# ---------- infra ----------
def now_utc():
    return datetime.now(timezone.utc)

def log(msg):
    os.makedirs(LOGS, exist_ok=True)
    line = f"{now_utc().strftime('%Y-%m-%dT%H:%M:%SZ')} {msg}"
    with open(os.path.join(LOGS, f"collect-{now_utc():%Y-%m}.log"), 'a', encoding='utf-8') as f:
        f.write(line + '\n')
    print(line, flush=True)

def dir_size_gb(path):
    total = 0
    for dp, _, files in os.walk(path):
        for fn in files:
            try:
                total += os.path.getsize(os.path.join(dp, fn))
            except OSError:
                pass
    return total / 1e9

def disk_ok():
    free = shutil.disk_usage(ROOT).free / 1e9
    if free < MIN_FREE_GB:
        log(f'ERROR disk guard: only {free:.1f} GB free (< {MIN_FREE_GB}); not writing')
        return False
    used = dir_size_gb(os.path.join(DATA, 'archive')) if os.path.isdir(os.path.join(DATA, 'archive')) else 0
    if used > MAX_DATA_GB:
        log(f'ERROR size cap: archive is {used:.2f} GB (> {MAX_DATA_GB}); not writing')
        return False
    return True

def http_get(url, headers=None, timeout=30, tries=3):
    """Returns (status, body_bytes, ms, error). Retries on network errors, 429 and 5xx."""
    h = {'User-Agent': UA, 'Accept-Encoding': 'gzip'}
    h.update(headers or {})
    err = None
    for i in range(tries):
        t0 = time.time()
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers=h), timeout=timeout) as r:
                b = r.read()
                if r.headers.get('Content-Encoding') == 'gzip' or b[:2] == b'\x1f\x8b':
                    b = gzip.decompress(b)
                return r.status, b, int((time.time() - t0) * 1000), None
        except urllib.error.HTTPError as e:
            b = e.read() or b''
            if b[:2] == b'\x1f\x8b':
                try:
                    b = gzip.decompress(b)
                except OSError:
                    pass
            err, status = f'HTTP {e.code}', e.code
            if e.code != 429 and e.code < 500:
                return status, b, int((time.time() - t0) * 1000), err
        except Exception as e:  # timeouts, DNS, resets
            err, status, b = f'{type(e).__name__}: {e}', 0, b''
        if i < tries - 1:
            time.sleep(5 * (i + 1) ** 2)
    return status, b, 0, err

class Writer:
    """Appends records to data/archive/<src>/<YYYY>/<MM>/<date>.jsonl.gz (one gzip member per append)."""
    def __init__(self):
        self.stats = {}
        self.retry = []   # (src, site, kind, url, headers, log_url) that failed with a transient error

    def put(self, src, site, kind, url, status, body, ms, err):
        t = now_utc()
        try:
            parsed = json.loads(body.decode('utf-8')) if body else None
        except (ValueError, UnicodeDecodeError):
            parsed = body.decode('utf-8', 'replace') if body else None
        rec = {'t_fetch': t.strftime('%Y-%m-%dT%H:%M:%SZ'), 'src': src, 'site': site, 'kind': kind,
               'url': url, 'status': status, 'ms': ms, 'err': err, 'body': parsed}
        d = os.path.join(DATA, 'archive', src, f'{t:%Y}', f'{t:%m}')
        os.makedirs(d, exist_ok=True)
        with gzip.open(os.path.join(d, f'{t:%Y-%m-%d}.jsonl.gz'), 'at', encoding='utf-8') as f:
            f.write(json.dumps(rec, ensure_ascii=False, separators=(',', ':')) + '\n')
        ok = status == 200 and err is None
        s = self.stats.setdefault(src, [0, 0])
        s[0 if ok else 1] += 1
        if not ok:
            log(f'WARN {src} {site or "-"} {kind}: {err or status}')

def fetch(w, src, site, kind, url, headers=None, log_url=None, pause=0.5):
    status, body, ms, err = http_get(url, headers)
    w.put(src, site, kind, log_url or url, status, body, ms, err)
    if err and (status == 0 or status == 429 or status >= 500):  # transient: try once more at the end of the run
        w.retry.append((src, site, kind, url, headers, log_url))
    time.sleep(pause)
    return status, body

def load_json(path, default):
    try:
        with open(path, encoding='utf-8') as f:
            return json.load(f)
    except (OSError, ValueError):
        return default

def save_json(path, obj):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = path + '.tmp'
    with open(tmp, 'w', encoding='utf-8') as f:
        json.dump(obj, f, ensure_ascii=False, indent=1)
    os.replace(tmp, path)

def haversine(a, b, c, d):
    r = math.radians
    x = math.sin(r(c - a) / 2) ** 2 + math.cos(r(a)) * math.cos(r(c)) * math.sin(r(d - b) / 2) ** 2
    return 2 * 6371 * math.asin(math.sqrt(x))

def load_sites():
    """sites.csv (rule-based, build_sites.py) + sites-extra.csv (hand-picked, each row says why)."""
    rows = []
    for name in ('sites.csv', 'sites-extra.csv'):
        p = os.path.join(APP, name)
        if os.path.exists(p):
            with open(p, encoding='utf-8') as f:
                rows += list(csv.DictReader(f))
    for r in rows:
        r['lat'], r['lon'] = float(r['lat']), float(r['lon'])
        r['src'] = set(r['sources'].split(';'))
        # QWeather is archived everywhere: in full where CMA's station network is behind it, and as a light
        # sample elsewhere, so training can learn how its quality falls off with distance from that network
        if 'qweather' not in r['src']:
            r['src'].add('qweather_lite')
    return rows

def load_qweather():
    if not os.path.exists(SECRETS):
        return None
    kv = {}
    with open(SECRETS, encoding='utf-8') as f:
        for line in f:
            if '=' in line and not line.lstrip().startswith('#'):
                k, v = line.split('=', 1)
                kv[k.strip()] = v.strip().strip('"\'')
    host = kv.get('QWEATHER_HOST', '').replace('https://', '').replace('http://', '').strip('/')
    return (host, kv['QWEATHER_KEY']) if host and kv.get('QWEATHER_KEY') else None

# ---------- sources ----------
def do_metar(w, sites):
    ids = ','.join(s['icao'].upper() for s in sites if 'metar' in s['src'])
    fetch(w, 'metar', None, 'obs', f'https://aviationweather.gov/api/data/metar?ids={ids}&format=json&hours=2')

def do_om(w, sites):
    for s in sites:
        q = urllib.parse.urlencode({'latitude': f"{s['lat']:.4f}", 'longitude': f"{s['lon']:.4f}",
                                    'hourly': OM_HOURLY, 'daily': OM_DAILY, 'models': ','.join(om_models(s)),
                                    'forecast_days': 7, 'timezone': 'GMT', 'wind_speed_unit': 'ms'})
        fetch(w, 'om', s['site_id'], 'forecast', f'https://api.open-meteo.com/v1/forecast?{q}', pause=1.0)

def do_om_aq(w, sites):
    for s in sites:
        q = urllib.parse.urlencode({'latitude': f"{s['lat']:.4f}", 'longitude': f"{s['lon']:.4f}",
                                    'hourly': OM_AQ_HOURLY, 'current': OM_AQ_HOURLY,
                                    'forecast_days': 5, 'timezone': 'GMT'})
        fetch(w, 'om_aq', s['site_id'], 'forecast', f'https://air-quality-api.open-meteo.com/v1/air-quality?{q}', pause=1.0)

HKO = 'https://data.weather.gov.hk/weatherAPI/opendata/weather.php?lang=en&dataType='

def do_hko_obs(w, sites):
    fetch(w, 'hko_obs', None, 'obs', HKO + 'rhrread')

def do_hko_fcst(w, sites):
    fetch(w, 'hko_fcst', None, 'forecast', HKO + 'fnd')

def nws_points(s):
    cache = os.path.join(STATE, 'nws_points.json')
    pts = load_json(cache, {})
    if s['site_id'] not in pts:
        st, b, _, err = http_get(f"https://api.weather.gov/points/{s['lat']:.4f},{s['lon']:.4f}",
                                 {'Accept': 'application/geo+json'})
        if st != 200:
            log(f"WARN nws points {s['site_id']}: {err or st}")
            return None
        pts[s['site_id']] = json.loads(b)['properties']['forecastHourly']
        save_json(cache, pts)
    return pts[s['site_id']]

def do_nws_obs(w, sites):
    for s in (x for x in sites if 'nws' in x['src']):
        fetch(w, 'nws_obs', s['site_id'], 'obs',
              f"https://api.weather.gov/stations/{s['icao'].upper()}/observations/latest",
              {'Accept': 'application/geo+json'})

def do_nws_fcst(w, sites):
    for s in (x for x in sites if 'nws' in x['src']):
        url = nws_points(s)
        if url:
            fetch(w, 'nws_fcst', s['site_id'], 'forecast', url, {'Accept': 'application/geo+json'})

def do_dwd_obs(w, sites):
    for s in (x for x in sites if 'dwd' in x['src']):
        fetch(w, 'dwd_obs', s['site_id'], 'obs',
              f"https://api.brightsky.dev/current_weather?lat={s['lat']:.4f}&lon={s['lon']:.4f}")

def do_dwd_fcst(w, sites):
    d0 = now_utc().date()
    for s in (x for x in sites if 'dwd' in x['src']):
        fetch(w, 'dwd_fcst', s['site_id'], 'forecast',
              f"https://api.brightsky.dev/weather?lat={s['lat']:.4f}&lon={s['lon']:.4f}"
              f"&date={d0}&last_date={d0 + timedelta(days=8)}&tz=Etc/UTC")

JMA = 'https://www.jma.go.jp/bosai'

def jma_nearby_amedas(sites, km=20):
    """AMeDAS station ids within `km` of any JP site; station table cached for a week."""
    cache = os.path.join(STATE, 'jma_amedastable.json')
    tab = load_json(cache, None)
    if not tab or time.time() - os.path.getmtime(cache) > 7 * 86400:
        st, b, _, err = http_get(f'{JMA}/amedas/const/amedastable.json')
        if st != 200:
            log(f'WARN jma amedastable: {err or st}')
            return {}
        tab = json.loads(b)
        save_json(cache, tab)
    deg = lambda v: v[0] + v[1] / 60
    out = {}
    for s in (x for x in sites if 'jma' in x['src']):
        for sid, m in tab.items():
            if haversine(s['lat'], s['lon'], deg(m['lat']), deg(m['lon'])) <= km:
                out.setdefault(s['site_id'], []).append(sid)
    return out

def do_jma_obs(w, sites):
    near = jma_nearby_amedas(sites)
    if not near:
        return
    st, b, _, err = http_get(f'{JMA}/amedas/data/latest_time.txt')
    if st != 200:
        w.put('jma_obs', None, 'obs', f'{JMA}/amedas/data/latest_time.txt', st, b, 0, err)
        return
    stamp = datetime.fromisoformat(b.decode().strip()).strftime('%Y%m%d%H%M%S')
    url = f'{JMA}/amedas/data/map/{stamp}.json'
    st, b, ms, err = http_get(url)
    if st != 200:
        w.put('jma_obs', None, 'obs', url, st, b, ms, err)
        return
    allobs = json.loads(b)
    for site, ids in near.items():  # keep only stations near our sites
        sub = {i: allobs[i] for i in ids if i in allobs}
        w.put('jma_obs', site, 'obs', url, 200, json.dumps(sub).encode(), ms, None)

def do_jma_fcst(w, sites):
    if not any('jma' in s['src'] for s in sites):
        return
    cache = os.path.join(STATE, 'jma_offices.json')
    offices = load_json(cache, None)
    if not offices:
        st, b, _, err = http_get(f'{JMA}/common/const/area.json')
        if st != 200:
            log(f'WARN jma area.json: {err or st}')
            return
        offices = sorted(json.loads(b)['offices'].keys())
        save_json(cache, offices)
    gone = []
    for code in offices:  # all forecast offices: small files, and avoids a fragile site→office mapping
        st, _ = fetch(w, 'jma_fcst', code, 'forecast', f'{JMA}/forecast/data/forecast/{code}.json', pause=1.0)
        if st == 404:  # some offices publish under another office's file; stop asking for them
            gone.append(code)
    if gone:
        save_json(cache, [c for c in offices if c not in gone])
        log(f'INFO jma_fcst dropped offices without a forecast file: {",".join(gone)}')

NEA = 'https://api-open.data.gov.sg/v2/real-time/api/'

def do_nea_obs(w, sites):
    if any('nea' in s['src'] for s in sites):
        for ep in ('air-temperature', 'relative-humidity', 'wind-speed', 'wind-direction', 'rainfall'):
            fetch(w, 'nea_obs', ep, 'obs', NEA + ep)

def do_nea_fcst(w, sites):
    if any('nea' in s['src'] for s in sites):
        for ep in ('twenty-four-hr-forecast', 'four-day-outlook'):
            fetch(w, 'nea_fcst', ep, 'forecast', NEA + ep)

def qw_budget(n):
    path = os.path.join(STATE, 'qweather_usage.json')
    use = load_json(path, {})
    month = f'{now_utc():%Y-%m}'
    if use.get(month, 0) + n > QW_MONTHLY_CAP:
        log(f'WARN qweather monthly cap reached ({use.get(month, 0)}/{QW_MONTHLY_CAP}); skipping')
        return False
    use[month] = use.get(month, 0) + n
    save_json(path, use)
    return True

def do_qw(w, sites, kind):
    cred = load_qweather()
    if not cred:
        return  # not configured yet: silently skip (documented in README)
    host, key = cred
    full = (['/weather/v1/current/{}?lang=zh', '/airquality/v1/current/{}?lang=zh'] if kind == 'now'
            else ['/weather/v1/hourly/{}?hours=48&lang=zh', '/weather/v1/daily/{}?days=7&lang=zh'])
    # light sample: current conditions every 3 h (no air quality), forecasts every 12 h instead of 6 h
    lite = full[:1] if kind == 'now' else (full if now_utc().hour % 12 == 2 else [])
    plan = [(s, full) for s in sites if 'qweather' in s['src']] + \
           [(s, lite) for s in sites if 'qweather_lite' in s['src'] and 'qweather' not in s['src']]
    n = sum(len(p) for _, p in plan)
    if not n or not qw_budget(n):
        return
    for s, paths in plan:
        ll = f"{s['lat']:.2f}/{s['lon']:.2f}"
        for p in paths:
            path = p.format(ll)
            # the per-account host is semi-private: log the path only
            fetch(w, 'qw_' + kind, s['site_id'], 'obs' if kind == 'now' else 'forecast',
                  f'https://{host}{path}', {'X-QW-Api-Key': key}, log_url='qweather:' + path)

RUNNERS = {
    'metar': do_metar, 'om': do_om, 'om_aq': do_om_aq, 'hko_obs': do_hko_obs, 'hko_fcst': do_hko_fcst,
    'nws_obs': do_nws_obs, 'nws_fcst': do_nws_fcst, 'dwd_obs': do_dwd_obs, 'dwd_fcst': do_dwd_fcst,
    'jma_obs': do_jma_obs, 'jma_fcst': do_jma_fcst, 'nea_obs': do_nea_obs, 'nea_fcst': do_nea_fcst,
    'qw_now': lambda w, s: do_qw(w, s, 'now'), 'qw_fcst': lambda w, s: do_qw(w, s, 'fcst'),
}

# ---------- health ----------
def health(day):
    """Summarise one UTC day: records and failures per source and site → data/health/<day>.json."""
    out = {}
    base = os.path.join(DATA, 'archive')
    for src in sorted(os.listdir(base)) if os.path.isdir(base) else []:
        p = os.path.join(base, src, day[:4], day[5:7], f'{day}.jsonl.gz')
        if not os.path.exists(p):
            continue
        per = {}
        with gzip.open(p, 'rt', encoding='utf-8') as f:
            for line in f:
                r = json.loads(line)
                k = r['site'] or '-'
                c = per.setdefault(k, {'ok': 0, 'fail': 0})
                c['ok' if r['status'] == 200 and not r['err'] else 'fail'] += 1
        out[src] = {'size_kb': round(os.path.getsize(p) / 1024, 1), 'sites': per,
                    'ok': sum(v['ok'] for v in per.values()), 'fail': sum(v['fail'] for v in per.values())}
    free = shutil.disk_usage(ROOT).free / 1e9
    rep = {'day': day, 'disk_free_gb': round(free, 1),
           'archive_gb': round(dir_size_gb(base), 3) if os.path.isdir(base) else 0, 'sources': out}
    save_json(os.path.join(DATA, 'health', f'{day}.json'), rep)
    for src, v in out.items():
        bad = [k for k, c in v['sites'].items() if c['ok'] == 0]
        log(f"HEALTH {day} {src}: ok={v['ok']} fail={v['fail']} size={v['size_kb']}KB"
            + (f' NO-SUCCESS={",".join(bad)}' if bad else ''))
    log(f"HEALTH {day} disk_free={rep['disk_free_gb']}GB archive={rep['archive_gb']}GB")

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--only', help='comma-separated sources to run regardless of schedule')
    ap.add_argument('--all', action='store_true', help='run every source now (testing)')
    ap.add_argument('--health', nargs='?', const='yesterday', help='write health report for a UTC day (YYYY-MM-DD)')
    a = ap.parse_args()

    for d in (DATA, STATE, LOGS):
        os.makedirs(d, exist_ok=True)
    if a.health:
        day = (now_utc() - timedelta(days=1)).strftime('%Y-%m-%d') if a.health == 'yesterday' else a.health
        health(day)
        return 0

    lock = open(os.path.join(STATE, 'collect.lock'), 'w')
    try:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        log('WARN previous run still active; exiting')
        return 1
    if not disk_ok():
        return 3

    h = now_utc().hour
    srcs = a.only.split(',') if a.only else ALL_SOURCES if a.all else [s for s in ALL_SOURCES if due(s, h)]
    sites = load_sites()
    w = Writer()
    t0 = time.time()
    for src in srcs:
        try:
            RUNNERS[src](w, sites)
        except Exception as e:  # one broken source must never stop the others
            log(f'ERROR {src} crashed: {type(e).__name__}: {e}')
    if w.retry:
        time.sleep(60)
        todo, w.retry = w.retry, []
        for src, site, kind, url, headers, log_url in todo:
            st, _ = fetch(w, src, site, kind, url, headers, log_url)
            log(f"RETRY {src} {site or '-'}: {'ok' if st == 200 else 'failed again'}")
    summary = ' '.join(f'{k}={v[0]}/{v[0] + v[1]}' for k, v in sorted(w.stats.items()))
    log(f'RUN h={h:02d} {time.time() - t0:.0f}s {summary or "(nothing due)"}')
    return 0

if __name__ == '__main__':
    sys.exit(main())
