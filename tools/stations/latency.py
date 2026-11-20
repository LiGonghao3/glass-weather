#!/usr/bin/env python3
"""Step 6: how long after the observation each source has it (the learning store tolerates ~72 h).

* GTS feed (NOAA/NWS tgftp DS.synop, 5-minute files, 24 h ring): delay = file time - observation time, per report
  (first appearance of each station-hour; corrections ignored). Uses .cache/tgftp/ (file times kept by curl -R).
* OGIMET: newest report age at query time for a fixed list of WMO stations (one per continent and climate, chosen
  as the first realtime SYNOP station of each continent in classified.json), one request each, 5 s apart.
* GHCNh: (a) build cadence: creation dates of the all-station archives for 2026 (hourly/archive listing);
  (b) per-station lag inside the newest build = build time - newest report (scan-meta.json 'last');
  (c) simulated age at availability: an observation at time t is available at the first build created at or after
  t + lag; share of observations available within 24/48/72/96/120 h over the last 30 days of builds.
Output: .cache/latency.json and a text summary.
"""
import json, os, re, sys, time, urllib.request
from datetime import datetime, timedelta, timezone

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from common import CACHE, CONTS, GHCNH, UA, get  # noqa: E402
import synop_decode  # noqa: E402


def pct(a, qs=(10, 50, 90)):
    a = np.asarray(a, float)
    return {f'p{q}': round(float(np.percentile(a, q)), 1) for q in qs} if len(a) else None


def gts(cls_by_wmo):
    d = os.path.join(CACHE, 'tgftp')
    first = {}
    for fn in sorted(os.listdir(d)):
        if not fn.startswith('sn.'):
            continue
        p = os.path.join(d, fn)
        mt = datetime.fromtimestamp(os.path.getmtime(p), timezone.utc)
        reps, _ = synop_decode.decode_file(open(p, encoding='latin-1').read(), mt.year, mt.month)
        for r in reps:
            if r.get('t') is None:
                continue
            ot = datetime.fromisoformat(r['obs_time'].replace('Z', '+00:00'))
            key = (r['station'], ot)
            delay = (mt - ot).total_seconds() / 60
            if delay < -10:
                continue
            if key not in first or delay < first[key]:
                first[key] = delay
    by = {'ALL': []}
    for (st, ot), dl in first.items():
        by['ALL'].append(dl)
        c = cls_by_wmo.get(st)
        if c:
            by.setdefault(c, []).append(dl)
    out = {k: {'n': len(v), **pct(v), 'within60min': round(float(np.mean(np.array(v) <= 60)), 3),
               'within3h': round(float(np.mean(np.array(v) <= 180)), 3)} for k, v in by.items() if v}
    return out


def ogimet(stations):
    now = datetime.now(timezone.utc)
    begin = (now - timedelta(hours=12)).strftime('%Y%m%d%H%M')
    end = now.strftime('%Y%m%d%H%M')
    res = []
    for cont, wmo in stations:
        url = f'https://www.ogimet.com/cgi-bin/getsynop?block={wmo}&begin={begin}&end={end}'
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers={'User-Agent': UA}), timeout=60) as r:
                txt = r.read().decode('latin-1')
            rows = [l.split(',') for l in txt.splitlines() if l.count(',') >= 6]
            if rows:
                y, mo, dd, hh, mi = map(int, rows[-1][1:6])
                age = (now - datetime(y, mo, dd, hh, mi, tzinfo=timezone.utc)).total_seconds() / 60
                res.append({'cont': cont, 'wmo': wmo, 'reports12h': len(rows), 'newestAgeMin': round(age)})
            else:
                res.append({'cont': cont, 'wmo': wmo, 'reports12h': 0, 'answer': txt[:120]})
        except Exception as e:
            res.append({'cont': cont, 'wmo': wmo, 'error': str(e)[:120]})
        time.sleep(5)
    return {'queriedAt': now.isoformat(), 'stations': res}


def ghcnh(cls):
    t = get(f'{GHCNH}?list-type=2&prefix=hourly/archive/&max-keys=1000', cache=False).decode()
    builds = sorted(datetime.strptime(c, '%Y%m%d').replace(tzinfo=timezone.utc)
                    for c in re.findall(r'_d2026_c(\d{8})\.tar\.gz</Key>', t))
    mods = {c: lm for c, lm in re.findall(r'_d2026_c(\d{8})\.tar\.gz</Key><LastModified>([^<]+)<', t)}
    newest = builds[-1]
    newest_mod = datetime.fromisoformat(mods[newest.strftime('%Y%m%d')].replace('Z', '+00:00'))
    meta = json.load(open(os.path.join(CACHE, 'scan-meta.json')))
    lag = {}
    for sid, m in meta['stations'].items():
        c = cls.get(sid)
        if m['last'] and c and c['eligible']:
            lagh = (newest_mod.timestamp() - m['last']) / 3600
            if lagh < 24 * 20:              # stations that stopped reporting are not "lag"
                lag[sid] = (lagh, c['cont'], c['kind'])
    gaps = [(b - a).total_seconds() / 86400 for a, b in zip(builds, builds[1:])]
    recent = [b for b in builds if b >= newest - timedelta(days=30)]
    # build publication times: the creation date plus the typical offset seen for the newest build
    off = newest_mod - newest
    pub = [b + off for b in recent]
    thresholds = [24, 48, 72, 96, 120]
    sim = {}
    pts = np.array([p.timestamp() for p in pub])
    for sid, (lagh, cont, kind) in lag.items():
        t_obs = np.arange(pts[0], pts[-1] - lagh * 3600, 3600.0)      # observations the window's builds can carry
        idx = np.searchsorted(pts, t_obs + lagh * 3600)
        ok = idx < len(pts)
        if ok.any():
            a = (pts[idx[ok]] - t_obs[ok]) / 3600
            for grp in ('ALL', cont, 'kind:' + kind):
                s = sim.setdefault(grp, {f'within{x}h': [] for x in thresholds})
                for x in thresholds:
                    s[f'within{x}h'].append(float((a <= x).mean()))
    simout = {g: {k: round(float(np.mean(v)), 3) for k, v in s.items()} for g, s in sim.items()}
    lags = {'ALL': [v[0] for v in lag.values()]}
    for v in lag.values():
        lags.setdefault(v[1], []).append(v[0]); lags.setdefault('kind:' + v[2], []).append(v[0])
    return {'builds2026': [b.date().isoformat() for b in builds], 'newestBuildPublished': newest_mod.isoformat(),
            'gapDays': pct(gaps, (0, 50, 100)), 'gapsLast30d': [round(g, 2) for g in gaps[-12:]],
            'lagHoursInNewestBuild': {k: {'n': len(v), **pct(v)} for k, v in lags.items()},
            'shareAvailableWithin': simout}


def main():
    cls = json.load(open(os.path.join(CACHE, 'classified.json')))
    by_wmo = {c['wmo']: c['cont'] for c in cls.values() if c.get('wmo') and c.get('cont')}
    out = {'gts': gts(by_wmo)}
    print('GTS feed delay (minutes):', json.dumps(out['gts']))
    pick = []
    for cont in CONTS:
        cand = sorted(c['wmo'] for c in cls.values() if c['cont'] == cont and c['realtime'] and c['eligible'])
        if cand:
            pick.append((cont, cand[len(cand) // 2]))
    out['ogimet'] = ogimet(pick)
    print('OGIMET:', json.dumps(out['ogimet']))
    out['ghcnh'] = ghcnh(cls)
    print('GHCNh:', json.dumps(out['ghcnh'], indent=1))
    json.dump(out, open(os.path.join(CACHE, 'latency.json'), 'w'), indent=1)


if __name__ == '__main__':
    main()
