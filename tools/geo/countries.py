#!/usr/bin/env python3
"""Generates native/src/GlassWeather.Core/Geo/countries.txt: which country a position is in, worldwide.

Why: warning feeds are chosen by country. Rectangles are far too coarse (Russia's covers Xinjiang and Mongolia), and every
needless feed means hundreds of CAP documents downloaded for nothing.
Source: Natural Earth admin-0 countries 1:50m (public domain), cached by tools/geo/alertsources.py.
Grid: 0.1 degrees, cells by their centre. Format: first line "countries" then the ISO 3166-1 alpha-2 codes (lower case,
index 1 = first); second line "small" then "code:lat:lon" for each part smaller than a cell (no cell of its own);
then one line per row from south (-90) to north, "first-last:index" runs joined by commas, columns from
-180. Sea is 0. Run: python tools/geo/countries.py
"""
import json, os
import numpy as np
from matplotlib.path import Path

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SRC = os.path.join(ROOT, 'tools/geo/.cache/ne_50m_admin_0_countries.geojson')
OUT = os.path.join(ROOT, 'native/src/GlassWeather.Core/Geo/countries.txt')
STEP, ROWS, COLS = 0.1, 1800, 3600


def main():
    grid = np.zeros((ROWS, COLS), np.int16)
    codes, index, small = [], {}, []
    feats = json.load(open(SRC, encoding='utf-8'))['features']
    # small countries last (by the size of their parts' boxes), so an enclave is not painted over by the one around it
    def area(f):
        polys = f['geometry']['coordinates'] if f['geometry']['type'] == 'MultiPolygon' else [f['geometry']['coordinates']]
        return sum((np.ptp([p[0] for p in poly[0]]) * np.ptp([p[1] for p in poly[0]])) for poly in polys)
    feats.sort(key=lambda f: -area(f))
    for f in feats:
        p = f['properties']
        code = (p.get('ISO_A2_EH') if p.get('ISO_A2_EH') not in (None, '-99') else p.get('ISO_A2')) or ''
        if not code or code == '-99':
            continue
        code = code.lower()
        if code not in index:
            codes.append(code)
            index[code] = len(codes)
        polys = f['geometry']['coordinates'] if f['geometry']['type'] == 'MultiPolygon' else [f['geometry']['coordinates']]
        for poly in polys:
            ring = np.asarray(poly[0], float)
            lo, hi = ring.min(0), ring.max(0)
            c0, c1 = max(0, int((lo[0] + 180) / STEP)), min(COLS - 1, int((hi[0] + 180) / STEP) + 1)
            r0, r1 = max(0, int((lo[1] + 90) / STEP)), min(ROWS - 1, int((hi[1] + 90) / STEP) + 1)
            gx, gy = np.meshgrid(-180 + (np.arange(c0, c1 + 1) + .5) * STEP, -90 + (np.arange(r0, r1 + 1) + .5) * STEP)
            pts = np.c_[gx.ravel(), gy.ravel()]
            hit = Path(ring).contains_points(pts)
            for hole in poly[1:]:
                hit &= ~Path(np.asarray(hole, float)).contains_points(pts)
            grid[r0:r1 + 1, c0:c1 + 1][hit.reshape(gx.shape)] = index[code]
            if not hit.any():
                # smaller than a cell (Macao, Sint Maarten, atolls of Tuvalu or the Maldives): kept as a point, so it is
                # found near its centre without taking a cell from a neighbour (St-Martin's centre is in Sint Maarten's cell)
                cx, cy = ring.mean(0)
                small.append(f'{code}:{cy:.3f}:{cx:.3f}')
    lines = ['countries ' + ','.join(codes), 'small ' + ','.join(small)]
    for row in grid:
        runs, c = [], 0
        while c < COLS:
            v = row[c]
            if v:
                e = c
                while e + 1 < COLS and row[e + 1] == v:
                    e += 1
                runs.append(f'{c}-{e}:{v}')
                c = e
            c += 1
        lines.append(','.join(runs))
    open(OUT, 'w', newline='\n').write('\n'.join(lines) + '\n')
    look = lambda lat, lon: codes[grid[int((lat + 90) / STEP), int((lon + 180) / STEP)] - 1] if grid[int((lat + 90) / STEP), int((lon + 180) / STEP)] else None
    print('small parts', len(small))
    print('size', os.path.getsize(OUT), 'countries', len(codes))
    for name, lat, lon in [('Urumqi', 43.86, 87.52), ('Zhuhai', 22.25, 113.53), ('Macao', 22.19, 113.54), ('HK', 22.30, 114.17),
                           ('Berlin', 52.52, 13.40), ('Toronto', 43.65, -79.38), ('Moscow', 55.75, 37.62), ('Vatican', 41.904, 12.453),
                           ('Singapore', 1.35, 103.82), ('Male', 4.175, 73.51), ('Philipsburg', 18.03, -63.05), ('Funafuti', -8.52, 179.2), ('Honolulu', 21.31, -157.86), ('San Juan', 18.47, -66.11)]:
        print(' ', name, look(lat, lon))


if __name__ == '__main__':
    main()
