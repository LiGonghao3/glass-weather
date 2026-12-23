#!/usr/bin/env python3
"""Backtest #10: does today's row describe the whole day (A) or only what is left of it (B)? Rules: PREREG.md.
Needs debug/bt4-data.json.gz and debug/bt5-truth.json.gz (backtests 4 and 5). Run: python -X utf8 tools/backtest10/analyze.py"""
import gzip, json, os
from collections import defaultdict
import numpy as np
ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')
load = lambda f: json.load(gzip.open(os.path.join(ROOT, 'debug', f), 'rt', encoding='utf-8'))
D, T = load('bt4-data.json.gz'), load('bt5-truth.json.gz')['stations']
MM = {51: .1, 53: .5, 55: 1.0, 71: .1, 73: .3, 75: 1.2, 85: .1, 86: 1.2}
mm = lambda c: 0 if c is None or c < 51 else MM.get(c, 1.3)
HOURS = (8, 12, 16, 20)
rows = []  # (day, continent, hour, truth, A, B)
for sid, s in D['stations'].items():
    if sid not in T or not any(w == 1 for w in T[sid]['wet']): continue
    wet, off = T[sid]['wet'], round(s['lon'] / 15)
    amount = [[mm(c) for c in codes] if codes else None for codes in s['d0']['weather_code'].values()]
    amount = [a for a in amount if a and any(a)]
    for d in range(1, D['days'] - 1):
        a = d * 24 - off
        whole = np.mean([sum(m[a:a + 24]) >= .2 - 1e-9 for m in amount]) >= .7 - 1e-9
        for h in HOURS:
            truth = wet[a + h + 1:a + 25]
            if any(x not in (0, 1) for x in truth): continue
            rest = np.mean([sum(m[a + h + 1:a + 25]) >= .2 - 1e-9 for m in amount]) >= .7 - 1e-9
            rows.append((d, s['cont'], h, any(truth), whole, rest))
R = np.array([(d, h, t, a, b) for d, _, h, t, a, b in rows], int); CONT = np.array([r[1] for r in rows])
rng = np.random.default_rng(10)
draws = rng.integers(0, D['days'], (2000, D['days']))
def line(name, sel):
    r = R[sel]; t, a, b = r[:, 2], r[:, 3], r[:, 4]
    diff = np.bincount(r[:, 0], (b == t).astype(int) - (a == t), D['days']); n = np.bincount(r[:, 0], minlength=D['days'])
    boot = diff[draws].sum(1) / n[draws].sum(1) * 100; lo, hi = np.percentile(boot, [2.5, 97.5])
    fa = lambda x: 100 * np.mean(t[x == 1] == 0) if (x == 1).any() else float('nan')
    miss = lambda x: 100 * np.mean(x[t == 1] == 0) if (t == 1).any() else float('nan')
    print(f'{name:10} n={len(r):6} hit A {100*np.mean(a==t):5.1f} B {100*np.mean(b==t):5.1f} diff {100*np.mean((b==t)*1.-(a==t)):+5.1f} [{lo:+.1f}, {hi:+.1f}]'
          f' | wet icon but dry A {fa(a):4.0f}% B {fa(b):4.0f}% | wet missed A {miss(a):4.0f}% B {miss(b):4.0f}%')
for h in HOURS: line(f'{h:02}:00', R[:, 1] == h)
for c in sorted(set(CONT)): line(c, CONT == c)
line('all', np.ones(len(R), bool))
