#!/usr/bin/env python3
"""Step 4: classify the GHCNh stations and choose, by rule, the targets and learning sources of the transfer backtest.

Classification of every GHCNh 2026 station (scan.py output):
  * kind 'metar'  : an aviationweather.gov METAR station (the set the app uses) lies within 3 km and |dz| <= 60 m,
                    or the GHCNh id ends with that station's ICAO code;
  * kind 'synop'  : otherwise, if most temperature reports in the window came over the WMO GTS (FM-12 text SYNOP,
                    or GHCNh source 412, which includes FM-94 BUFR SYNOP);
  * kind 'other'  : otherwise (national networks that reach NOAA but not the GTS: Environment Canada, US COOP ...).
  * realtime      : a SYNOP station whose WMO index appeared in the NOAA/NWS GTS SYNOP feed (last 24 h, decoded by
                    synop_decode.py) -- the only kind a desktop client could also get without GHCNh's delay.
Eligibility (usable as truth and as a learning source), on the analysis window 2026-08-22 .. 2026-11-15:
  height known; >= 4 unflagged temperature reports on >= 80 % of days; < 1 % of reports outside [-80, 60] degC.
Continent: of the nearest GeoNames place (so all station kinds are assigned the same way).

Targets (each scored where it has truth):
  * A ("airport"): the 26 backtest-2 anchor airports (docs/backtest-2.md), matched to their GHCNh station.
  * O ("off-airport"): eligible non-METAR stations that have an eligible METAR station AND another eligible non-METAR
    station within 200 km; 10 per continent, greedy farthest-first (start: the candidate with the largest summed
    distance to the others of its continent; then the one farthest from everything already picked).
  * N ("no airport"): eligible non-METAR stations with no eligible METAR station within 200 km but another eligible
    non-METAR station within 200 km; up to 4 per continent, same greedy rule.
Learning sources per target (eligible, within 200 km, not the target itself):
  nM nearest METAR, zM smallest |dz| METAR, nX nearest non-METAR, zX smallest |dz| non-METAR, nR/zR the same among
  realtime SYNOP stations (ties on |dz|: the nearer one).
Output: .cache/selection.json and .cache/classified.json.
"""
import gzip, json, math, os, sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from common import CACHE, CONTS, continent, hav  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
A0 = 4 * 24                      # analysis window starts 4 days after the scan window (2026-08-18)
AH = 86 * 24                     # 2026-08-22 .. 2026-11-15
BT2_ANCHORS = ['FACT', 'FAOR', 'GOOY', 'HTDA', 'OIII', 'OJAI', 'RKSI', 'VCBI', 'VIDP', 'VVNB', 'WIII', 'ZMCK', 'ZWWW',
               'LEMD', 'LGAV', 'ULLI', 'CYYZ', 'KMIA', 'KPHX', 'SAEZ', 'SKBO', 'SLLP', 'SPJC', 'SVMI', 'NZCH', 'YPPH']
QUOTA_O, QUOTA_N, R = 10, 4, 200.0


def vhav(lat, lon, lats, lons):
    r = np.radians
    x = np.sin(r(lats - lat) / 2) ** 2 + np.cos(r(lat)) * np.cos(r(lats)) * np.sin(r(lons - lon) / 2) ** 2
    return 2 * 6371 * np.arcsin(np.sqrt(np.minimum(1, x)))


def load_places():
    path = os.path.join(CACHE, 'geonames', 'cities1000.txt')
    la, lo, cc = [], [], []
    for line in open(path, encoding='utf-8', errors='replace'):
        f = line.split('\t')
        if len(f) > 8 and f[6] == 'P':
            la.append(float(f[4])); lo.append(float(f[5])); cc.append(f[8])
    return np.array(la), np.array(lo), cc


def realtime_wmo():
    p = os.path.join(CACHE, 'synop-reports_stations.csv')
    if not os.path.exists(p):
        print('WARNING: no synop-reports_stations.csv (python synop_decode.py .cache/tgftp .cache/synop-reports.csv); '
              'realtime = False everywhere')
        return set()
    out = set()
    for i, line in enumerate(open(p, encoding='utf-8')):
        f = line.strip().split(',')
        # >= 4 reports in the 24 h, at least half of them with a temperature
        if i and len(f) >= 5 and int(f[1]) >= 4 and float(f[4].rstrip('%') or 0) >= 50:
            out.add(f[0])
    return out


def greedy(cands, pos, quota):
    picked = []
    if not cands:
        return picked
    start = max(cands, key=lambda c: sum(hav(*pos[c], *pos[o]) for o in cands))
    picked.append(start)
    while len(picked) < quota and len(picked) < len(cands):
        rest = [c for c in cands if c not in picked]
        picked.append(max(rest, key=lambda c: min(hav(*pos[c], *pos[p]) for p in picked)))
    return picked


def main():
    inv = json.load(open(os.path.join(CACHE, 'inventory.json')))
    meta = json.load(open(os.path.join(CACHE, 'scan-meta.json')))['stations']
    metar = inv['metar']
    mlat = np.array([m['lat'] for m in metar]); mlon = np.array([m['lon'] for m in metar])
    mel = np.array([m['elev'] if m['elev'] is not None else np.nan for m in metar], float)
    micao = {m['id']: i for i, m in enumerate(metar)}
    plat, plon, pcc = load_places()
    rt = realtime_wmo()

    cls = {}
    for sid, m in meta.items():
        if m['lat'] is None:
            continue
        z = np.load(os.path.join(CACHE, 'scan', sid + '.npz'))
        t = z['temp'][A0:A0 + AH].astype(float); fl = z['flag'][A0:A0 + AH]
        good = np.isfinite(t) & (fl == 0)
        per_day = good.reshape(-1, 24).sum(1)
        gross = np.isfinite(t) & ((t < -80) | (t > 60))
        elev = m['elev'] if m['elev'] is not None else inv['ghcnh'].get(sid, {}).get('elev')
        d = vhav(m['lat'], m['lon'], mlat, mlon)
        j = int(np.argmin(d))
        dz_ok = elev is None or not np.isfinite(mel[j]) or abs(elev - mel[j]) <= 60
        icao = sid[-4:] if sid[2] == 'I' else None
        if icao in micao and d[micao[icao]] < 10:
            kind, mid = 'metar', icao
        elif d[j] <= 3 and dz_ok:
            kind, mid = 'metar', metar[j]['id']
        else:
            # SYNOP = reports reaching NOAA over the WMO GTS: report type FM-12 (text) or, via GHCNh source code 412,
            # FM-94 (BUFR SYNOP, which many countries now send instead of text)
            tot = m['nSynop'] + m['nMetar'] + m['nOther']
            src = m.get('sources') or {}
            gts = max(m['nSynop'], src.get('412', 0))
            kind, mid = ('synop' if tot and gts >= 0.5 * tot else 'other'), None
        wmo = inv['ghcnh'].get(sid, {}).get('wmo') or (sid[-5:] if sid[2] == 'M' else None)
        k = int(np.argmin(vhav(m['lat'], m['lon'], plat, plon)))
        cont = continent(pcc[k], m['lon'])
        n_days = len(per_day)
        cls[sid] = {'id': sid, 'lat': m['lat'], 'lon': m['lon'], 'elev': elev, 'kind': kind, 'metarId': mid,
                    'wmo': wmo, 'realtime': bool(kind == 'synop' and wmo in rt), 'cont': cont, 'cc': pcc[k],
                    'nGood': int(good.sum()), 'daysOk': round(float((per_day >= 4).mean()), 3),
                    'perDay': round(float(good.sum()) / n_days, 2), 'grossShare': round(float(gross.sum()) / max(1, np.isfinite(t).sum()), 4),
                    'flagShare': round(float((np.isfinite(t) & (fl == 1)).sum()) / max(1, np.isfinite(t).sum()), 4),
                    'nearestMetarKm': round(float(d[j]), 2), 'nSynop': m['nSynop'], 'nMetar': m['nMetar'],
                    'nOther': m['nOther'], 'last': m['last'], 'sources': m.get('sources')}
        c = cls[sid]
        c['eligible'] = bool(elev is not None and c['daysOk'] >= 0.8 and c['grossShare'] < 0.01 and cont in CONTS)
    json.dump(cls, open(os.path.join(CACHE, 'classified.json'), 'w'))
    el = {s: c for s, c in cls.items() if c['eligible']}
    print(len(cls), 'classified;', len(el), 'eligible;', {k: sum(1 for c in el.values() if c['kind'] == k) for k in ('metar', 'synop', 'other')},
          'realtime synop eligible:', sum(1 for c in el.values() if c['realtime']))

    ids = list(el)
    lat = np.array([el[s]['lat'] for s in ids]); lon = np.array([el[s]['lon'] for s in ids])
    elev = np.array([el[s]['elev'] for s in ids], float)
    kind = np.array([el[s]['kind'] for s in ids]); rtm = np.array([el[s]['realtime'] for s in ids])
    pos = {s: (el[s]['lat'], el[s]['lon']) for s in ids}

    def sources(i):
        d = vhav(lat[i], lon[i], lat, lon); d[i] = np.inf
        dz = np.abs(elev - elev[i])
        out = {}
        for name, mask in (('M', kind == 'metar'), ('X', kind != 'metar'), ('R', rtm)):
            w = np.nonzero(mask & (d <= R))[0]
            if len(w):
                out['n' + name] = ids[w[np.argmin(d[w])]]
                out['z' + name] = ids[w[np.lexsort((d[w], dz[w]))[0]]]
        return out

    src = {s: sources(i) for i, s in enumerate(ids)}
    targets = {}
    # A: backtest-2 anchors
    for icao in BT2_ANCHORS:
        cand = [s for s in ids if el[s]['metarId'] == icao or (icao.startswith('K') and el[s]['metarId'] == icao)]
        if cand:
            targets[cand[0]] = {'type': 'A', 'icao': icao}
        else:
            print('  anchor', icao, 'not eligible in GHCNh')
    for cont in CONTS:
        o = [s for s in ids if el[s]['cont'] == cont and el[s]['kind'] != 'metar' and 'nM' in src[s] and 'nX' in src[s]]
        n = [s for s in ids if el[s]['cont'] == cont and el[s]['kind'] != 'metar' and 'nM' not in src[s] and 'nX' in src[s]]
        for s in greedy(o, pos, QUOTA_O):
            targets[s] = {'type': 'O'}
        for s in greedy(n, pos, QUOTA_N):
            targets[s] = {'type': 'N'}
        print(f'  {cont}: O candidates {len(o)}, N candidates {len(n)}')
    stations = {}
    for t in targets:
        targets[t]['sources'] = src[t]
        stations[t] = el[t]
        for s in src[t].values():
            stations[s] = el[s]
    print(len(targets), 'targets', {k: sum(1 for v in targets.values() if v['type'] == k) for k in 'AON'},
          len(stations), 'stations in total')
    json.dump({'targets': targets, 'stations': stations}, open(os.path.join(CACHE, 'selection.json'), 'w'), indent=1)


if __name__ == '__main__':
    main()
