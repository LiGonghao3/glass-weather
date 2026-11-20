#!/usr/bin/env python3
"""Step 8: data quality of non-METAR stations compared with METAR stations (all from GHCNh, same window).

1. Completeness and flags, by kind (metar / synop / other) and continent: reports per day, share of days with >= 4
   reports, GHCNh quality-flag share, physically impossible values, "stuck" series (>= 24 identical consecutive
   reports), integer-only temperatures (METAR reports whole degrees in most countries).
2. Neighbour consistency: hour-matched temperature difference to the nearest eligible METAR station within 25 km
   (|dz| <= 100 m, corrected with 6.5 K/km), compared with METAR-METAR pairs under the same rule: mean, SD of the
   difference, share of |difference| > 5 and > 10 degC.
3. Height metadata: station height vs Copernicus GLO-90 DEM from the Open-Meteo elevation API (free, no key),
   share of stations off by > 50 m and > 100 m (the bias transfer law decays with |dz| / 25 m, so a wrong height
   matters).
4. Model departure at the backtest stations (fetch_fc.py): mean error of the raw d0 model mean, share of stations
   whose |mean error| > 3 degC (siting or height problems), share of reports > 12 degC from the model mean.
Output: .cache/quality.json and a text summary.
"""
import gzip, json, os, sys, time, urllib.error, urllib.request

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from common import CACHE, CONTS, UA  # noqa: E402

A0, AH = 4 * 24, 86 * 24
LAPSE = 0.0065


def series(sid):
    z = np.load(os.path.join(CACHE, 'scan', sid + '.npz'))
    t = z['temp'][A0:A0 + AH].astype(float); fl = z['flag'][A0:A0 + AH]
    return t, fl


def stuck(t):
    v = t[np.isfinite(t)]
    if len(v) < 24:
        return False
    change = np.flatnonzero(np.diff(v) != 0)                 # positions where the value changes
    edges = np.concatenate([[-1], change, [len(v) - 1]])
    return int(np.diff(edges).max()) >= 24


def dem(points):
    """Copernicus DEM heights for [(lat, lon)], 100 per request, cached."""
    path = os.path.join(CACHE, 'dem.json')
    have = json.load(open(path)) if os.path.exists(path) else {}
    todo = [p for p in points if f'{p[0]:.4f},{p[1]:.4f}' not in have]
    for i in range(0, len(todo), 100):
        chunk = todo[i:i + 100]
        url = ('https://api.open-meteo.com/v1/elevation?latitude=' + ','.join(f'{a:.4f}' for a, _ in chunk)
               + '&longitude=' + ','.join(f'{b:.4f}' for _, b in chunk))
        el = None
        for k in range(4):
            try:
                with urllib.request.urlopen(urllib.request.Request(url, headers={'User-Agent': UA}), timeout=60) as r:
                    el = json.loads(r.read())['elevation']
                break
            except urllib.error.HTTPError as e:
                body = e.read().decode(errors='replace')
                if e.code == 429:
                    print('  dem: Open-Meteo quota used up (429); using the', len(have), 'heights already cached', flush=True)
                    return have
                print('  dem retry', e.code, body[:100], flush=True); time.sleep(20 * (k + 1))
            except Exception as e:
                print('  dem retry', e, flush=True); time.sleep(20 * (k + 1))
        if el is None:
            continue
        for (a, b), e in zip(chunk, el):
            have[f'{a:.4f},{b:.4f}'] = e
        json.dump(have, open(path, 'w'))
        time.sleep(1)
    return have


def summarize(vals):
    a = np.array([v for v in vals if v is not None and np.isfinite(v)], float)
    if not len(a):
        return None
    return {'n': len(a), 'p10': round(float(np.percentile(a, 10)), 3), 'p50': round(float(np.percentile(a, 50)), 3),
            'p90': round(float(np.percentile(a, 90)), 3), 'mean': round(float(a.mean()), 3)}


def main():
    cls = json.load(open(os.path.join(CACHE, 'classified.json')))
    R = {'completeness': {}, 'pairs': {}, 'height': {}, 'model': {}}
    # ---- 1. completeness and flags
    rows = {}
    for sid, c in cls.items():
        if c['cont'] not in CONTS or c['nGood'] == 0 and c['nSynop'] + c['nMetar'] + c['nOther'] == 0:
            continue
        t, fl = series(sid)
        fin = np.isfinite(t)
        integer = fin.sum() > 50 and float(np.mean(np.abs(t[fin] - np.round(t[fin])) < 1e-6)) > 0.95
        rows[sid] = {'kind': c['kind'], 'cont': c['cont'], 'perDay': c['perDay'], 'daysOk': c['daysOk'],
                     'flag': c['flagShare'], 'gross': c['grossShare'], 'stuck': stuck(t), 'integer': integer,
                     'eligible': c['eligible']}
    for k in ('metar', 'synop', 'other'):
        for cont in CONTS + ['ALL']:
            sub = [r for r in rows.values() if r['kind'] == k and (cont == 'ALL' or r['cont'] == cont)]
            if not sub:
                continue
            R['completeness'][f'{k}/{cont}'] = {
                'stations': len(sub), 'eligibleShare': round(float(np.mean([r['eligible'] for r in sub])), 3),
                'medianPerDay': round(float(np.median([r['perDay'] for r in sub])), 1),
                'flagShareMean': round(float(np.mean([r['flag'] for r in sub])), 4),
                'grossShareMean': round(float(np.mean([r['gross'] for r in sub])), 5),
                'stuckShare': round(float(np.mean([r['stuck'] for r in sub])), 3),
                'integerShare': round(float(np.mean([r['integer'] for r in sub])), 3)}
    # ---- 2. neighbour consistency
    el = {s: c for s, c in cls.items() if c['eligible']}
    ids = list(el)
    lat = np.array([el[s]['lat'] for s in ids]); lon = np.array([el[s]['lon'] for s in ids])
    z = np.array([el[s]['elev'] for s in ids], float); kd = np.array([el[s]['kind'] for s in ids])
    metar_idx = np.nonzero(kd == 'metar')[0]
    cache = {}

    def ser(s):
        if s not in cache:
            t, fl = series(s)
            cache[s] = np.where(fl == 0, t, np.nan)
        return cache[s]
    stats = {}
    for i, s in enumerate(ids):
        r = np.radians
        d = 2 * 6371 * np.arcsin(np.sqrt(np.minimum(1, np.sin(r(lat[metar_idx] - lat[i]) / 2) ** 2 + np.cos(r(lat[i]))
                                 * np.cos(r(lat[metar_idx])) * np.sin(r(lon[metar_idx] - lon[i]) / 2) ** 2)))
        d[metar_idx == i] = np.inf
        ok = (d <= 25) & (np.abs(z[metar_idx] - z[i]) <= 100)
        if not ok.any():
            continue
        j = metar_idx[np.nonzero(ok)[0][np.argmin(d[ok])]]
        a, b = ser(s), ser(ids[j])
        diff = a - (b + LAPSE * (z[j] - z[i]))
        diff = diff[np.isfinite(diff)]
        if len(diff) < 100:
            continue
        key = ('metar-metar' if kd[i] == 'metar' else f'{kd[i]}-metar')
        for g in (key + '/ALL', key + '/' + el[s]['cont']):
            stats.setdefault(g, []).append((float(diff.mean()), float(diff.std()), float(np.mean(np.abs(diff) > 5)),
                                            float(np.mean(np.abs(diff) > 10)), float(d[np.argmin(np.where(ok, d, np.inf))])))
    for g, v in stats.items():
        a = np.array(v)
        R['pairs'][g] = {'pairs': len(a), 'medianAbsMeanDiff': round(float(np.median(np.abs(a[:, 0]))), 2),
                         'medianSD': round(float(np.median(a[:, 1])), 2), 'shareOver5': round(float(a[:, 2].mean()), 4),
                         'shareOver10': round(float(a[:, 3].mean()), 5), 'medianKm': round(float(np.median(a[:, 4])), 1),
                         'shareAbsMeanDiffOver2': round(float(np.mean(np.abs(a[:, 0]) > 2)), 3)}
    # ---- 3. height metadata vs DEM
    hd = dem([(el[s]['lat'], el[s]['lon']) for s in ids])
    for k in ('metar', 'synop', 'other'):
        dz = [abs(el[s]['elev'] - hd[f'{el[s]["lat"]:.4f},{el[s]["lon"]:.4f}']) for s in ids
              if el[s]['kind'] == k and f'{el[s]["lat"]:.4f},{el[s]["lon"]:.4f}' in hd
              and hd[f'{el[s]["lat"]:.4f},{el[s]["lon"]:.4f}'] is not None]
        if dz:
            a = np.array(dz)
            R['height'][k] = {'stations': len(a), 'medianAbs': round(float(np.median(a)), 1),
                              'over50m': round(float(np.mean(a > 50)), 3), 'over100m': round(float(np.mean(a > 100)), 3)}
    # ---- 4. model departure at backtest stations
    fcdir = os.path.join(CACHE, 'fc')
    per = {}
    for fn in os.listdir(fcdir) if os.path.isdir(fcdir) else []:
        s = fn[:-8]
        if s not in cls:
            continue
        d = json.load(gzip.open(os.path.join(fcdir, fn), 'rt'))['fc'].get('t', {}).get('0', {})
        if not d:
            continue
        m = np.nanmean(np.array([[np.nan if x is None else x for x in v[:AH]] for v in d.values()], float), 0)
        t, fl = series(s)
        t = np.where(fl == 0, t, np.nan)
        e = m - t
        e = e[np.isfinite(e)]
        if len(e) > 100:
            per[s] = (float(e.mean()), float(np.mean(np.abs(e) > 12)), cls[s]['kind'])
    for k in ('metar', 'synop', 'other'):
        v = [x for x in per.values() if x[2] == k]
        if v:
            R['model'][k] = {'stations': len(v), 'medianAbsMeanErr': round(float(np.median([abs(x[0]) for x in v])), 2),
                             'shareAbsMeanErrOver3': round(float(np.mean([abs(x[0]) > 3 for x in v])), 3),
                             'shareReportsOver12': round(float(np.mean([x[1] for x in v])), 5)}
    print(json.dumps(R, indent=1))
    json.dump(R, open(os.path.join(CACHE, 'quality.json'), 'w'), indent=1)


if __name__ == '__main__':
    main()
