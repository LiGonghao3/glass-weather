#!/usr/bin/env python3
"""Calibrate the "current conditions" weights from real data (evidence for src/core/fusion/priors.js).

Measures, at the current hour:
  1. how wrong each model is vs airport METARs (Open-Meteo Historical Forecast API = first hours of each run),
     and how correlated the models' errors are (→ how much an equal-weight model mean is worth);
  2. how wrong "use the observation from an airport d km away" is, as a function of distance and height
     difference (pairs of airports);
  3. how fast an observation goes stale (change of the same station's value over 30/60/90 min).

Usage:  python tools/calibrate/current_obs.py [--days 60] [--out debug/current_obs.json]
Raw downloads are cached in debug/calib-cache/ (git-ignored).
"""
import argparse, csv, hashlib, io, json, math, os, sys, time, urllib.parse, urllib.request
from datetime import date, datetime, timedelta, timezone

import numpy as np

UA = 'glass-weather-calibrate/0.1 (research)'
CACHE = os.path.join('debug', 'calib-cache')

# Airports in clusters, so that many pairs at 10–200 km exist. China/HK/Macau (integer °C reports) and the
# New York area (ASOS, 0.1 °C) as a dense reference.
STATIONS = {
    'CN__ASOS': ['ZGGG', 'ZGSZ', 'ZGSD', 'ZGOW', 'ZSPD', 'ZSSS', 'ZSHC', 'ZSNJ', 'ZSWX', 'ZSNB', 'ZBAA', 'ZBAD', 'ZBTJ',
                 'ZUUU', 'ZUTF', 'ZUCK', 'ZLXY', 'ZWWW', 'ZYTX', 'ZHHH', 'ZGHA', 'ZSAM', 'ZSFZ', 'ZJHK', 'ZPPP', 'ZLLL'],
    'HK__ASOS': ['VHHH'],
    'MO__ASOS': ['VMMC'],
    # IEM uses 3-letter ids for US ASOS stations (JFK, not KJFK); dense, so many pairs below 25 km
    'NY_ASOS': ['JFK', 'LGA', 'NYC', 'JRB', 'HPN', 'ISP', 'FRG'],
    'NJ_ASOS': ['EWR', 'TEB', 'LDJ', 'MMU', 'CDW', 'TTN', 'BLM', 'SMQ'],
}
MODELS = ['ecmwf_ifs', 'gfs_seamless', 'icon_seamless', 'jma_seamless', 'ukmo_seamless', 'meteofrance_seamless',
          'gem_seamless', 'cma_grapes_global']
VARS = {'t': 'temperature_2m', 'td': 'dew_point_2m', 'ws': 'wind_speed_10m', 'p': 'pressure_msl'}
LAPSE = 6.5 / 1000  # °C per metre


def get(url, tries=4):
    os.makedirs(CACHE, exist_ok=True)
    key = os.path.join(CACHE, hashlib.sha1(url.encode()).hexdigest() + '.cache')
    if os.path.exists(key):
        with open(key, 'rb') as f:
            return f.read()
    for i in range(tries):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers={'User-Agent': UA}), timeout=120) as r:
                b = r.read()
            with open(key, 'wb') as f:
                f.write(b)
            time.sleep(1.0)
            return b
        except Exception as e:
            print(f'  retry {i + 1}: {e}', file=sys.stderr)
            time.sleep(5 * (i + 1))
    raise RuntimeError(f'failed: {url}')


def station_meta():
    meta = {}
    for net, ids in STATIONS.items():
        g = json.loads(get(f'https://mesonet.agron.iastate.edu/geojson/network/{net}.geojson'))
        for f in g['features']:
            p = f['properties']
            if p['sid'] in ids:
                lon, lat = f['geometry']['coordinates'][:2]
                meta[p['sid']] = {'lat': lat, 'lon': lon, 'elev': p['elevation'] or 0.0, 'net': net}
    missing = [s for ids in STATIONS.values() for s in ids if s not in meta]
    if missing:
        print('stations without metadata (skipped):', missing, file=sys.stderr)
    return meta


def hour_key(dt):
    return dt.replace(minute=0, second=0, microsecond=0)


def metar_series(sid, d0, d1):
    """Hourly obs nearest to :00 (±10 min) → {hour: {'t','td','ws','p'}} in °C, °C, m/s, hPa."""
    q = urllib.parse.urlencode({'station': sid, 'data': ['tmpc', 'dwpc', 'sknt', 'mslp', 'alti'], 'tz': 'Etc/UTC',
                                'format': 'onlycomma', 'missing': 'M', 'report_type': [3, 4],
                                'year1': d0.year, 'month1': d0.month, 'day1': d0.day,
                                'year2': d1.year, 'month2': d1.month, 'day2': d1.day}, doseq=True)
    txt = get(f'https://mesonet.agron.iastate.edu/cgi-bin/request/asos.py?{q}').decode()
    best = {}
    raw = []
    for r in csv.DictReader(io.StringIO(txt)):
        try:
            t = datetime.strptime(r['valid'], '%Y-%m-%d %H:%M').replace(tzinfo=timezone.utc)
        except (ValueError, KeyError):
            continue
        num = lambda k: float(r[k]) if r.get(k) not in (None, '', 'M') else None
        v = {'t': num('tmpc'), 'td': num('dwpc'),
             'ws': num('sknt') * 0.514444 if num('sknt') is not None else None,
             'p': num('mslp') if num('mslp') is not None else (num('alti') * 33.8639 if num('alti') is not None else None)}
        if v['t'] is None:
            continue
        raw.append((t, v['t']))
        h = hour_key(t + timedelta(minutes=30))  # nearest hour
        off = abs((t - h).total_seconds())
        if off <= 600 and (h not in best or off < best[h][0]):
            best[h] = (off, v)
    return {h: v for h, (off, v) in best.items()}, sorted(raw)


def model_series(m, d0, d1):
    q = urllib.parse.urlencode({'latitude': f"{m['lat']:.4f}", 'longitude': f"{m['lon']:.4f}",
                                'elevation': m['elev'], 'start_date': d0.isoformat(), 'end_date': d1.isoformat(),
                                'hourly': ','.join(VARS.values()), 'models': ','.join(MODELS),
                                'timezone': 'GMT', 'wind_speed_unit': 'ms'})
    j = json.loads(get(f'https://historical-forecast-api.open-meteo.com/v1/forecast?{q}'))
    hrs = [datetime.fromisoformat(t).replace(tzinfo=timezone.utc) for t in j['hourly']['time']]
    out = {}
    for mod in MODELS:
        series = {}
        for k, var in VARS.items():
            vals = j['hourly'].get(f'{var}_{mod}')
            if vals is None:
                continue
            for h, v in zip(hrs, vals):
                if v is not None:
                    series.setdefault(h, {})[k] = v
        out[mod] = series
    return out


def haversine(a, b):
    r = math.radians
    x = (math.sin(r(b['lat'] - a['lat']) / 2) ** 2
         + math.cos(r(a['lat'])) * math.cos(r(b['lat'])) * math.sin(r(b['lon'] - a['lon']) / 2) ** 2)
    return 2 * 6371 * math.asin(math.sqrt(x))


def stats(e):
    e = np.asarray(e, float)
    if len(e) < 30:
        return None
    return {'n': int(len(e)), 'bias': round(float(e.mean()), 3), 'mae': round(float(np.abs(e).mean()), 3),
            'rmse': round(float(np.sqrt((e ** 2).mean())), 3), 'sd': round(float(e.std()), 3)}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--days', type=int, default=60)
    ap.add_argument('--out', default=os.path.join('debug', 'current_obs.json'))
    a = ap.parse_args()
    d1 = date.today() - timedelta(days=2)
    d0 = d1 - timedelta(days=a.days - 1)
    meta = station_meta()
    print(f'{len(meta)} stations, {d0} … {d1}')

    obs, raw = {}, {}
    mods = {}
    for sid, m in sorted(meta.items()):
        obs[sid], raw[sid] = metar_series(sid, d0, d1)
        mods[sid] = model_series(m, d0, d1)
        print(f'  {sid}: {len(obs[sid])} obs hours')

    res = {'period': [d0.isoformat(), d1.isoformat()], 'stations': len(meta), 'models': {}, 'model_mean': {},
           'model_corr': {}, 'pairs': {}, 'staleness': {}}

    # 1. models vs obs, per variable; China/HK/MO and US separately (integer vs 0.1 °C reports)
    groups = {'CN': [s for s in meta if meta[s]['net'] in ('CN__ASOS', 'HK__ASOS', 'MO__ASOS')],
              'US': [s for s in meta if meta[s]['net'] in ('NY_ASOS', 'NJ_ASOS')]}
    for g, sids in groups.items():
        for k in VARS:
            per_model = {mod: [] for mod in MODELS}
            mean_err, rows = [], []
            for sid in sids:
                for h, o in obs[sid].items():
                    if o.get(k) is None:
                        continue
                    vals = {mod: mods[sid][mod].get(h, {}).get(k) for mod in MODELS}
                    if k == 'ws' and o[k] < 0.5:   # calm: anemometer threshold, direction/speed unreliable
                        continue
                    if g == 'US' and 'cma_grapes_global' in vals:
                        vals.pop('cma_grapes_global')
                    have = {mod: v for mod, v in vals.items() if v is not None}
                    for mod, v in have.items():
                        per_model[mod].append(v - o[k])
                    if len(have) >= 5:
                        mean_err.append(np.mean(list(have.values())) - o[k])
                        rows.append([have.get(mod, np.nan) - o[k] for mod in MODELS])
            res['models'].setdefault(g, {})[k] = {mod: stats(e) for mod, e in per_model.items() if stats(e)}
            res['model_mean'].setdefault(g, {})[k] = stats(mean_err)
            # mean pairwise correlation of model errors (bias removed)
            R = np.array(rows, float)
            cols = [i for i in range(R.shape[1]) if np.isfinite(R[:, i]).mean() > 0.8] if len(R) else []
            cs = []
            for i in cols:
                for j in cols:
                    if i < j:
                        ok = np.isfinite(R[:, i]) & np.isfinite(R[:, j])
                        if ok.sum() > 100:
                            cs.append(np.corrcoef(R[ok, i], R[ok, j])[0, 1])
            res['model_corr'].setdefault(g, {})[k] = round(float(np.mean(cs)), 3) if cs else None

    # 2. airport pairs: error of "use the other airport's value", by distance; temperature lapse-corrected
    bins = [(0, 15), (15, 30), (30, 50), (50, 100), (100, 200), (200, 400)]
    grp = {s: g for g, sids in groups.items() for s in sids}
    for k in ('t', 'td', 'ws', 'p'):
        rows = []
        for a_ in meta:
            for b_ in meta:
                if a_ >= b_ or grp.get(a_) != grp.get(b_):
                    continue
                d = haversine(meta[a_], meta[b_])
                if d > 400:
                    continue
                dz = meta[b_]['elev'] - meta[a_]['elev']
                diffs = []
                for h, oa in obs[a_].items():
                    ob = obs[b_].get(h)
                    if ob and oa.get(k) is not None and ob.get(k) is not None:
                        corr = LAPSE * dz if k in ('t', 'td') else 0.0
                        diffs.append(ob[k] + corr - oa[k])
                s = stats(diffs)
                if s:
                    rows.append({'g': grp[a_], 'a': a_, 'b': b_, 'km': round(d, 1), 'dz': round(dz), **s})
        res['pairs'][k] = {'pairs': rows, 'by_distance': {}, 'fit': {}}
        for g in groups:
            for lo, hi in bins:
                sel = [r for r in rows if r['g'] == g and lo <= r['km'] < hi]
                if sel:
                    res['pairs'][k]['by_distance'][f'{g} {lo}-{hi}'] = {
                        'pairs': len(sel), 'median_km': float(np.median([r['km'] for r in sel])),
                        'rmse': round(float(np.sqrt(np.mean([r['rmse'] ** 2 for r in sel]))), 3),
                        'mae': round(float(np.mean([r['mae'] for r in sel])), 3)}
            # least-squares fit of rmse² = s0² + a·km (+ b·|dz|) over pairs ≤ 150 km
            sel = [r for r in rows if r['g'] == g and r['km'] <= 150]
            if len(sel) >= 4:
                X = np.array([[1.0, r['km'], abs(r['dz'])] for r in sel])
                y = np.array([r['rmse'] ** 2 for r in sel])
                coef, *_ = np.linalg.lstsq(X, y, rcond=None)
                res['pairs'][k]['fit'][g] = {'n': len(sel), 's0sq': round(float(coef[0]), 4),
                                             'per_km': round(float(coef[1]), 5), 'per_m_dz': round(float(coef[2]), 5)}

    # 3. staleness: change of the same station's temperature after Δt
    for dt_min in (30, 60, 90, 120):
        ch = []
        for sid, series in raw.items():
            ts = [t for t, _ in series]
            vs = [v for _, v in series]
            j = 0
            for i, t in enumerate(ts):
                target = t + timedelta(minutes=dt_min)
                while j < len(ts) and ts[j] < target - timedelta(minutes=5):
                    j += 1
                if j < len(ts) and abs((ts[j] - target).total_seconds()) <= 300:
                    ch.append(vs[j] - vs[i])
        res['staleness'][str(dt_min)] = stats(ch)

    os.makedirs(os.path.dirname(a.out), exist_ok=True)
    with open(a.out, 'w', encoding='utf-8') as f:
        json.dump(res, f, ensure_ascii=False, indent=1)
    print('wrote', a.out)

    # compact summary
    for g in res['model_mean']:
        for k in VARS:
            mm = res['model_mean'][g][k]
            best = min(res['models'][g][k].items(), key=lambda kv: kv[1]['rmse']) if res['models'][g][k] else None
            print(f"[{g}] {k}: model-mean rmse={mm and mm['rmse']} bias={mm and mm['bias']} | best single "
                  f"{best and best[0]} rmse={best and best[1]['rmse']} | mean corr={res['model_corr'][g][k]}")
    for k in ('t', 'td', 'ws', 'p'):
        print(f"pairs {k}:", json.dumps(res['pairs'][k]['by_distance']), json.dumps(res['pairs'][k]['fit']))
    print('staleness t:', json.dumps(res['staleness']))


if __name__ == '__main__':
    main()
