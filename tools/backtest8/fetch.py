#!/usr/bin/env python3
"""Backtest #8 data: GHCN-Daily PRCP/TMAX and Open-Meteo archived forecasts -> debug/bt8-data.json.gz (see PREREG.md)."""
import concurrent.futures as cf, gzip, json, os, time, urllib.parse, urllib.request
ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')
OUT, CACHE = os.path.join(ROOT, 'debug', 'bt8-data.json.gz'), os.path.join(ROOT, 'debug', 'bt8-cache')
MODELS = ['ecmwf_ifs025', 'gfs_seamless', 'icon_seamless', 'jma_seamless', 'ukmo_seamless', 'meteofrance_seamless', 'gem_seamless']
START, END = '2025-12-01', '2026-02-28'

def get(url, name, tries=3):
    path = os.path.join(CACHE, name)
    if os.path.exists(path):
        return open(path, encoding='utf-8').read()
    for k in range(tries):
        try:
            with urllib.request.urlopen(url, timeout=120) as r: body = r.read().decode('utf-8', 'replace')
            break
        except Exception:
            if k == tries - 1: raise
            time.sleep(5)
    with open(path + '.part', 'w', encoding='utf-8') as f: f.write(body)
    os.replace(path + '.part', path)
    return body

def main():
    os.makedirs(CACHE, exist_ok=True)
    cells = {}
    for line in get('https://www.ncei.noaa.gov/pub/data/ghcn/daily/ghcnd-stations.txt', 'stations.txt').splitlines():
        if line[72:75] != 'GSN': continue
        sid, lat, lon = line[:11], float(line[12:20]), float(line[21:30])
        if -60 < lat < 72: cells.setdefault((int(lat // 10), int(lon // 20)), []).append((sid, lat, lon))
    ids = [s for c in cells.values() for s in c]
    def obs(chunk):
        q = urllib.parse.urlencode({'dataset': 'daily-summaries', 'stations': ','.join(s[0] for s in chunk), 'startDate': START,
            'endDate': END, 'dataTypes': 'PRCP,TMAX', 'format': 'json', 'units': 'metric'})
        return json.loads(get('https://www.ncei.noaa.gov/access/services/data/v1?' + q, f'obs-{chunk[0][0]}.json') or '[]')
    truth = {}
    with cf.ThreadPoolExecutor(4) as ex:
        for rows in ex.map(obs, [ids[i:i + 40] for i in range(0, len(ids), 40)]):
            for r in rows:
                if r.get('PRCP') not in (None, ''):
                    truth.setdefault(r['STATION'], {})[r['DATE']] = [float(r['PRCP']), float(r['TMAX']) if r.get('TMAX') else None]
    chosen = []
    for c in cells.values():
        full = [s for s in c if len(truth.get(s[0], {})) >= 70]
        if full: chosen.append(max(full, key=lambda s: (len(truth[s[0]]), s[0])))
    print(len(ids), 'GSN stations,', len(chosen), 'chosen', flush=True)
    def fc(s):
        q = urllib.parse.urlencode({'latitude': s[1], 'longitude': s[2], 'start_date': '2025-11-30', 'end_date': '2026-03-01',
            'hourly': 'weather_code,precipitation', 'models': ','.join(MODELS), 'timezone': 'GMT'})
        return json.loads(get('https://historical-forecast-api.open-meteo.com/v1/forecast?' + q, f'fc-{s[0]}.json'))['hourly']
    out, failed = [], []
    t0 = time.time()
    def one(s):   # the archive answers in 30-40 s; 4 at a time stays far below the free tier's 600 weighted calls a minute
        try: return {'id': s[0], 'lat': s[1], 'lon': s[2], 'obs': truth[s[0]], 'fc': fc(s)}
        except Exception as e: return s[0], str(e)[:80]
    with cf.ThreadPoolExecutor(4) as ex:
        for i, r in enumerate(ex.map(one, chosen)):
            (out if isinstance(r, dict) else failed).append(r)
            print(i + 1, '/', len(chosen), round(time.time() - t0), 's', flush=True)
    with gzip.open(OUT, 'wt', encoding='utf-8') as f: json.dump(out, f)
    print('saved', len(out), 'failed', failed[:5], len(failed), round(time.time() - t0), 's')
main()
