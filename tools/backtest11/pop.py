#!/usr/bin/env python3
"""Backtest #11 part B: learned probabilities may not add weather no source mentions. Rules: PREREG.md. Port of popcal.js:
45-day time-decayed table per source and probability bin, learned at the nearest other airport within 200 km, k = 0.57.
Needs debug/bt3-data.json.gz. Run: python -X utf8 tools/backtest11/pop.py"""
import gzip, json, os
import numpy as np
ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')
D = json.load(gzip.open(os.path.join(ROOT, 'debug', 'bt3-data.json.gz'), 'rt', encoding='utf-8'))
EDGES, K, N0, A = np.array([.5, 10, 20, 30, 40, 50, 60, 70, 80, 90]), .57, 3, 1 / (45 * 24)
N = D['days'] * 24
S = {}
for k, s in D['stations'].items():
    wet = np.full(N, -1)
    for h, o in s['obs'].items():
        if 0 <= int(h) < N and o['wet'] is not None: wet[int(h)] = o['wet']
    if not (wet == 1).any(): continue
    arr = lambda x: np.array([[np.nan if v is None else v for v in r[:N]] for m, r in x.items() if r and m != 'cma_grapes_global'], float)
    P, Q = arr(s['fc']['pop']['0']), arr(s['fc']['p']['0'])
    S[k] = dict(s=s, wet=wet, P=P, dry=~(np.nan_to_num(Q) >= .1).any(0))
def km(a, b):
    r = np.radians; x = np.sin(r(a['lat'] - b['lat']) / 2) ** 2 + np.cos(r(a['lat'])) * np.cos(r(b['lat'])) * np.sin(r(a['lon'] - b['lon']) / 2) ** 2
    return 12742 * np.arcsin(np.sqrt(x))
out = []  # continent, day, wet, raw, now, new, touched
for k, x in S.items():
    d, j = min((km(x['s'], y['s']), j) for j, y in S.items() if j != k)
    if d > 200 or S[j]['P'].shape != x['P'].shape: continue
    L, n = S[j], len(x['P'])
    num, den = np.zeros((n, 11)), np.zeros((n, 11))
    bins = lambda p: (p[:, None] > EDGES).sum(1)
    for h in range(N):
        if h >= 24 and L['wet'][h - 24] >= 0:      # what is known a day before the hour
            p = L['P'][:, h - 24]; ok = np.isfinite(p); b = bins(np.nan_to_num(p)); i = np.arange(n)[ok]
            num[i, b[ok]] += A * (p[ok] / 100 - L['wet'][h - 24]); den[i, b[ok]] += A
        num *= 1 - A; den *= 1 - A
        if h < 14 * 24 or x['wet'][h] < 0: continue
        p = x['P'][:, h]; ok = np.isfinite(p)
        if ok.sum() < 3: continue
        i = np.arange(n)[ok]; b = bins(p[ok]); c = den[i, b]; m = c / A
        shift = np.where(c > 0, 100 * num[i, b] / np.where(c > 0, c, 1) * m / (m + N0), 0) * K
        now = np.clip(p[ok] - shift, 0, 100).mean(); raw = p[ok].mean()
        none = bool((p[ok] <= .5).all() and x['dry'][h])
        out.append((x['s']['cont'], h // 24, x['wet'][h], raw, now, raw if none else now, none))
C = np.array([o[0] for o in out]); R = np.array([o[1:] for o in out], float)
print(f'{len(R)} hours; no source mentions precipitation in {R[:,5].mean():.0%} of them, and it was wet in {100*R[R[:,5]==1][:,1].mean():.1f}% of those')
for c in ['ALL'] + sorted(set(C)):
    q = R if c == 'ALL' else R[C == c]; w = q[:, 1]
    br = [np.mean((q[:, i] / 100 - w) ** 2) for i in (2, 3, 4)]
    a, b = q[:, 3] >= 20, q[:, 4] >= 20; gone = a & ~b
    f = lambda z: f'shown {100*z.mean():.1f}% false {100*np.mean(w[z]==0):.0f}% missed {100*np.mean(~z[w==1]):.0f}%'
    print(f'{c:4} Brier raw {br[0]:.4f} now {br[1]:.4f} new {br[2]:.4f} ({100*(br[2]/br[1]-1):+.2f}%) | now {f(a)} | new {f(b)} | removed {gone.sum()}, false alarms among them {100*np.mean(w[gone]==0) if gone.any() else float("nan"):.0f}%')
