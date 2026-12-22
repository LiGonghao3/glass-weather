#!/usr/bin/env python3
"""Backtest #8: intensity word of a wet day, worst hour (A) against the 24-hour total (B). Rules: PREREG.md. No network."""
import gzip, json, os
import numpy as np
from collections import Counter, defaultdict
from datetime import date
ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')
MODELS = ['ecmwf_ifs025', 'gfs_seamless', 'icon_seamless', 'jma_seamless', 'ukmo_seamless', 'meteofrance_seamless', 'gem_seamless']
SNOW = {71: 0, 77: 0, 85: 0, 73: 1, 75: 2, 86: 2}
RAIN = {51: 0, 53: 0, 55: 0, 61: 0, 80: 0, 81: 0, 63: 1, 65: 2, 82: 3}
SEV = {('snow', 0): 8, ('snow', 1): 9, ('snow', 2): 10, ('rain', 0): 7, ('rain', 1): 8, ('rain', 2): 9, ('rain', 3): 10}
OTHER = {56: 9, 57: 9, 66: 9, 67: 9, 95: 10, 96: 10, 99: 10}
EDGES = {'snow': [2.5, 5, 10], 'rain': [10, 25, 50]}
level = lambda kind, mm: int(np.searchsorted(EDGES[kind], mm + 1e-9, side='right'))

def continent(s):
    la, lo = s['lat'], s['lon']
    if lo < -25: return 'N America' if la > 13 else 'S America'
    if la > 35 and lo < 60: return 'Europe'
    if lo < 60 and la < 35 and not (lo > 35 and la > 13): return 'Africa'
    return 'Oceania' if la < -10 else 'Asia'

def source_day(codes, mm):
    if sum(c is not None and p is not None for c, p in zip(codes, mm)) < 20 or sum(p or 0 for p in mm) < 0.2 - 1e-9: return None
    best = None
    for c in codes:
        for kind, table in (('snow', SNOW), ('rain', RAIN)):
            if c in table and (best is None or SEV[kind, table[c]] > best[0]): best = (SEV[kind, table[c]], kind, table[c])
        if c in OTHER and (best is None or OTHER[c] > best[0]): best = (OTHER[c], 'other', 0)
    if best is None or best[1] == 'other': return None
    kind, table = best[1], SNOW if best[1] == 'snow' else RAIN
    return kind, best[2], level(kind, sum(p or 0 for c, p in zip(codes, mm) if c in table))

rows = []
for s in json.load(gzip.open(os.path.join(ROOT, 'debug', 'bt8-data.json.gz'), 'rt', encoding='utf-8')):
    fc, dates = s['fc'], sorted(s['obs'])
    P = [fc.get('precipitation_' + m) or [None] * len(fc['time']) for m in MODELS]
    C = [fc.get('weather_code_' + m) or [None] * len(fc['time']) for m in MODELS]
    mean = np.nan_to_num(np.nanmean(np.array(P + [[0] * len(fc['time'])], float), axis=0))
    base = lambda d: (date.fromisoformat(d) - date(2025, 11, 30)).days * 24 - round(s['lon'] / 15) + 1
    prcp = np.array([s['obs'][d][0] for d in dates])
    def corr(k):
        x = np.array([mean[max(0, base(d) + k):base(d) + k + 24].sum() for d in dates])
        return np.corrcoef(x, prcp)[0, 1] if x.std() and prcp.std() else -1
    shift = max((0, -6, 6, -12, 12), key=corr)
    for d in dates:
        mm, tmax = s['obs'][d]
        a = base(d) + shift
        if mm < 0.1 or a < 0: continue
        got = [g for g in (source_day(c[a:a + 24], p[a:a + 24]) for c, p in zip(C, P)) if g]
        if len(got) < 4: continue
        fused = []
        for i in (1, 2):
            n = Counter((g[0], g[i]) for g in got)
            fused.append(max(n, key=lambda k: (n[k], k[1])))
        kind = fused[0][0]
        if fused[1][0] != kind or (kind == 'snow' and tmax is not None and tmax > 2): continue
        rows.append((kind, continent(s), d, s['id'], fused[0][1], fused[1][1], level(kind, mm)))
rng = np.random.default_rng(8)
for kind in ('snow', 'rain'):
    R = [r for r in rows if r[0] == kind]
    print(f'\n=== {kind}: {len(R)} days, {len({r[3] for r in R})} stations')
    for cont in ['ALL'] + sorted({r[1] for r in R}):
        Q = [r for r in R if cont in ('ALL', r[1])]
        A, B, O = (np.array([r[i] for r in Q]) for i in (4, 5, 6))
        by = defaultdict(list)
        for i, r in enumerate(Q): by[r[2]].append((int(B[i] == O[i]) - int(A[i] == O[i])))
        sums = np.array([[sum(v), len(v)] for v in by.values()])
        bs = sums[rng.integers(0, len(sums), (2000, len(sums)))].sum(axis=1)
        lo, hi = np.percentile(100 * bs[:, 0] / bs[:, 1], [2.5, 97.5])
        print(f'{cont:10} n={len(Q):5} exact A {100*np.mean(A==O):5.1f}  B {100*np.mean(B==O):5.1f}  diff {100*np.mean((B==O)*1.-(A==O)):+5.1f} [{lo:+.1f},{hi:+.1f}]'
              f'  |err| {np.mean(abs(A-O)):.2f}/{np.mean(abs(B-O)):.2f}  bias {np.mean(A-O):+.2f}/{np.mean(B-O):+.2f}')
    for name, i in (('A', 4), ('B', 5)):
        print(' ', name, 'rows observed class, cols shown class:', [[sum(r[6] == o and r[i] == c for r in R) for c in range(4)] for o in range(4)])
