#!/usr/bin/env python3
"""Backtest #11 part A: one voting rule for every weather category. Rules: PREREG.md.
Needs debug/bt4-data.json.gz. Run: python -X utf8 tools/backtest11/analyze.py"""
import gzip, json, os
from collections import Counter, defaultdict
import numpy as np
ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')
D = json.load(gzip.open(os.path.join(ROOT, 'debug', 'bt4-data.json.gz'), 'rt', encoding='utf-8'))
SEV = dict(clear=0, few=1, partly=2, overcast=3, fog=4, haze=4, dust=5, drizzle=6, shower=7, lightRain=7, rain=8, heavyRain=9,
           storm=10, thunder=10, freezing=9, sleet=9, lightSnow=8, snow=9, heavySnow=10, blizzard=11)
KIND = {'sky': ['clear', 'few', 'partly', 'overcast'], 'rain': [('drizzle', 'shower', 'lightRain'), 'rain', 'heavyRain', 'storm'],
        'snow': ['lightSnow', 'snow', 'heavySnow', 'blizzard']}
WHERE = {c: (k, i) for k, L in KIND.items() for i, g in enumerate(L) for c in ([g] if isinstance(g, str) else g)}
for c in SEV: WHERE.setdefault(c, (c, 0))
WET = {c for c in SEV if SEV[c] >= 6}
WMO = {0: 'clear', 1: 'few', 2: 'partly', 3: 'overcast', 45: 'fog', 48: 'fog', 51: 'lightRain', 53: 'lightRain', 55: 'lightRain', 56: 'freezing',
       57: 'freezing', 66: 'freezing', 67: 'freezing', 61: 'lightRain', 63: 'rain', 65: 'heavyRain', 71: 'lightSnow', 77: 'lightSnow',
       85: 'lightSnow', 73: 'snow', 75: 'heavySnow', 86: 'heavySnow', 80: 'shower', 81: 'shower', 82: 'storm', 95: 'thunder', 96: 'thunder', 99: 'thunder'}
MM = {51: .1, 53: .5, 55: 1.0, 71: .1, 73: .3, 75: 1.2, 85: .1, 86: 1.2}
top = lambda n: max(n, key=lambda c: (n[c], SEV[c]))

def fuse(cats, share, rule):
    cats = [c for c in cats if c]
    wet = [c for c in cats if c in WET]
    pool = wet if len(wet) / len(cats) >= share - 1e-9 else [c for c in cats if c not in WET]
    if rule == 'P': return top(Counter(pool))
    kinds = Counter(WHERE[c][0] for c in pool)
    m = max(kinds.values())
    best = None
    for k in (k for k in kinds if kinds[k] == m):
        L = sorted((c for c in pool if WHERE[c][0] == k), key=lambda c: WHERE[c][1])
        ranks = [WHERE[c][1] for c in L]
        mid = ranks[(len(L) - 1) // 2]
        if rule == 'G2':
            n = Counter(ranks); mid = min((r for r in n if n[r] == max(n.values())), key=lambda r: (abs(r - mid), r))
        c = top(Counter(c for c in L if WHERE[c][1] == mid))
        if best is None or SEV[c] > SEV[best]: best = c
    return best

SKY = {'clear': 0, 'few': 1, 'partly': 2, 'overcast': 3, 'fog': 3, 'haze': 3, 'dust': 3}
def day_cat(cats, hours, wet):
    if wet: return max((c for c in cats if c in WET), key=lambda c: SEV[c], default='lightRain')
    s = sorted(3 if c in WET else SKY[c] for c, h in zip(cats, hours) if c and 8 <= h <= 18)
    return KIND['sky'][s[(len(s) - 1) // 2]] if len(s) >= 6 else None

same = lambda c: 'lightRain' if c in ('drizzle', 'shower') else c
RULES = ('P', 'G1', 'G2')
rows = {'hour': [], 'day': []}   # (day, continent, main truth, BKN truth, P, G1, G2)
for s in D['stations'].values():
    codes = [s['d0']['weather_code'][m] for m in D['models']]
    n, off = D['days'] * 24, round(s['lon'] / 15)
    near = {}
    for r in s['rep']:
        h = round(r[0] / 60)
        if r[1] and abs(r[0] - h * 60) <= 15 and (h not in near or abs(r[0] - h * 60) < near[h][0]):
            near[h] = (abs(r[0] - h * 60), r[1], 'overcast' if r[1] == 'partly' and r[2] == 'BKN' else r[1])
    for h in range(n):
        cats = [WMO.get(c[h]) for c in codes if c]
        if h in near and sum(c is not None for c in cats) >= 4:
            rows['hour'].append((h // 24, s['cont'], near[h][1], near[h][2], *(fuse(cats, .5, r) for r in RULES)))
    for d in range(1, D['days'] - 1):
        a = d * 24 - off
        T = [near.get(h) for h in range(a, a + 24)]
        if sum(t is not None for t in T) < 18: continue
        votes = []
        for c in codes:
            if not c or any(x is None for x in c[a:a + 24]): continue
            mm = sum(MM.get(x, 1.3) for x in c[a:a + 24] if x >= 51)
            votes.append(day_cat([WMO[x] for x in c[a:a + 24]], range(24), mm >= .2 - 1e-9))
        truth = [day_cat([t and t[i] for t in T], range(24), sum(bool(t) and t[1] in WET for t in T) >= 2) for i in (1, 2)]
        if sum(v is not None for v in votes) >= 4 and truth[0] and truth[1]:
            rows['day'].append((d, s['cont'], *truth, *(fuse(votes, .7, r) for r in RULES)))

rng = np.random.default_rng(11)
draw = rng.integers(0, D['days'], (1000, D['days']))
def ci(day, delta):
    a, n = np.bincount(day, delta, D['days']), np.bincount(day, minlength=D['days'])
    return np.percentile(100 * a[draw].sum(1) / n[draw].sum(1), [2.5, 97.5])
def ets(t, p):
    h = (t & p).sum(); e = t.sum() * p.sum() / len(t); return (h - e) / (t.sum() + p.sum() - h - e)
for name, R in rows.items():
    day = np.array([r[0] for r in R]); cont = np.array([r[1] for r in R])
    V = np.array([[same(c) for c in r[2:]] for r in R])
    print(f'\n=== {name}: {len(R)}   changed by G1 {np.mean(V[:,3]!=V[:,2]):.1%}, by G2 {np.mean(V[:,4]!=V[:,2]):.1%}')
    for i, cal in ((0, 'main'), (1, 'BKN=overcast')):
        for j, r in ((3, 'G1'), (4, 'G2')):
            delta = (V[:, j] == V[:, i]) * 1. - (V[:, 2] == V[:, i])
            lo, hi = ci(day, delta)
            out = f'{cal:13} {r} hit {100*np.mean(V[:,2]==V[:,i]):.1f} -> {100*np.mean(V[:,j]==V[:,i]):.1f}  {100*delta.mean():+.2f} [{lo:+.2f},{hi:+.2f}] |'
            for c in sorted(set(cont)):
                q = cont == c; l, u = ci(day[q], delta[q]); out += f' {c} {100*delta[q].mean():+.2f}{"*" if l > 0 or u < 0 else ""}'
            print(out)
    kinds = np.vectorize(lambda c: WHERE[c][0])(V)
    for k in ('rain', 'thunder', 'snow', 'fog', 'haze', 'dust'):
        t = kinds[:, 0] == k
        if t.sum() >= 20: print(f'  {k:8} real {t.sum():6} shown', ' '.join(f'{r} {(kinds[:,j]==k).sum()} ETS {ets(t, kinds[:,j]==k):.3f}' for j, r in ((2, 'P'), (3, 'G1'), (4, 'G2'))))
    for i, cal in ((0, 'main'), (1, 'BKN')):
        q = (kinds[:, i] == 'sky') & (kinds[:, 2:] == 'sky').all(1); rk = np.vectorize(lambda c: WHERE[c][1])
        print(f'  sky {cal:5} mean level error', ' '.join(f'{r} {np.mean(abs(rk(V[q,j])-rk(V[q,i]))):.3f}' for j, r in ((2, 'P'), (3, 'G1'), (4, 'G2'))))
