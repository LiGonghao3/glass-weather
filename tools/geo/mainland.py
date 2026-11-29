#!/usr/bin/env python3
"""Generates native/src/GlassWeather.Core/Geo/mainland.txt: where maps use the GCJ-02 offset (mainland China).

A 0.1-degree grid; a cell belongs to the country of the nearest populated place (GeoNames cities1000, CC BY 4.0, already
in tools/stations/.cache/geonames). Hong Kong and Macao are cut out exactly in MapOffset.cs. Near a land border a cell can
be wrong by some km; the only consequence is that a typed coordinate there is moved, or not moved, by about 500 m.
Run: python tools/geo/mainland.py   (prints the hit rate on the places themselves, by country)
Format: one line per row from south to north: "first-last" column runs, joined by commas."""
import os
import numpy as np
from scipy.spatial import cKDTree

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
S, W, STEP, ROWS, COLS = 18.0, 73.0, 0.1, 360, 630
rows = [l.rstrip('\n').split('\t') for l in open(os.path.join(ROOT, 'tools/stations/.cache/geonames/cities1000.txt'), encoding='utf-8')]
pl = [(float(r[4]), float(r[5]), r[8]) for r in rows if S - 3 < float(r[4]) < S + 39 and W - 4 < float(r[5]) < W + 67]
la, lo = (np.array([p[i] for p in pl]) for i in (0, 1)); cc = np.array([p[2] for p in pl])
xyz = lambda a, b: np.c_[np.cos(np.radians(a)) * np.cos(np.radians(b)), np.cos(np.radians(a)) * np.sin(np.radians(b)), np.sin(np.radians(a))]
tree = cKDTree(xyz(la, lo))
gy, gx = np.meshgrid(S + (np.arange(ROWS) + .5) * STEP, W + (np.arange(COLS) + .5) * STEP, indexing='ij')
grid = np.isin(cc[tree.query(xyz(gy.ravel(), gx.ravel()))[1]], ['CN', 'HK', 'MO']).reshape(ROWS, COLS)
out = []
for r in grid:
    runs, c = [], 0
    while c < COLS:
        if r[c]:
            e = c
            while e + 1 < COLS and r[e + 1]: e += 1
            runs.append(f'{c}-{e}'); c = e
        c += 1
    out.append(','.join(runs))
path = os.path.join(ROOT, 'native/src/GlassWeather.Core/Geo/mainland.txt')
open(path, 'w', newline='\n').write('\n'.join(out) + '\n')
i, j = ((la - S) / STEP).astype(int), ((lo - W) / STEP).astype(int); ok = (i >= 0) & (i < ROWS) & (j >= 0) & (j < COLS)
hit = np.zeros(len(la), bool); hit[ok] = grid[i[ok], j[ok]]
print('size', os.path.getsize(path), '| CN places inside: %.2f%% of %d' % (100 * hit[cc == 'CN'].mean(), (cc == 'CN').sum()))
for c in ('KP', 'KR', 'JP', 'TW', 'VN', 'LA', 'MM', 'IN', 'NP', 'BT', 'PK', 'KZ', 'KG', 'TJ', 'MN', 'RU', 'PH', 'TH', 'BD'):
    m = cc == c
    if m.any(): print(c, 'wrongly inside %d of %d' % (hit[m].sum(), m.sum()), end='; ')
print()
