#!/usr/bin/env python3
"""Generates native/src/GlassWeather.Core/Geo/cn-counties.txt: which county (GB/T 2260 code) a position in mainland China is in.

Why: the China Meteorological Administration's CAP warnings name no area shape, only codes. Every warning's identifier starts
with the 6-digit code of the issuing observatory's county (or city / province, ending in 00 / 0000), and a county observatory
warns for its own county. So a position's county code is all the widget needs to pick the warnings that apply there.

Sources (downloaded into tools/geo/.cache/ on the first run):
- county shapes: geoBoundaries CHN ADM3 (from OpenStreetMap, ODbL 1.0; (c) OpenStreetMap contributors). English names only.
- county codes: Wikidata, property P442 with the item's coordinate (CC0). One point per county, usually its seat.
A shape takes the code of the Wikidata county whose point lies inside it and whose name matches best; without a point
inside, a county of the same name within 150 km (some Wikidata points
are far off). The output is a derived database of the OSM data, so it is ODbL as well.

Grid: 0.02 degrees (about 2 km), cells by their centre. Near a county border a position can be put into the neighbour;
the only consequence is that it sees that county's warnings instead (neighbouring counties' warnings are mostly alike).
Format: first line "codes" then the counties comma-separated, each its codes joined by "|" (index 1 = first county); then one line per row from south to
north, "first-last:index" runs joined by commas (columns from the west edge). Run: python tools/geo/cnzones.py
"""
import csv, json, os, re, sys, urllib.parse, urllib.request
import numpy as np
from matplotlib.path import Path

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
CACHE = os.path.join(ROOT, 'tools/geo/.cache')
OUT = os.path.join(ROOT, 'native/src/GlassWeather.Core/Geo/cn-counties.txt')
S, W, STEP, ROWS, COLS = 18.0, 73.0, 0.02, 1800, 3125   # 18-54 N, 73-135.5 E
UA = {'User-Agent': 'glass-weather-dev/0.1 (data prep; tools/geo/cnzones.py)'}
GB_URL = ('https://www.geoboundaries.org/data/snapshots/1c423398df24ddf6e730b116567d2181c9782778d0459c3f3b76ca2f9f12b6bc/'
          'gbOpen/CHN/ADM3/geoBoundaries-CHN-ADM3_simplified.geojson')
SPARQL = """SELECT ?item ?code ?rank ?coord ?dissolved ?en ?zh WHERE {
  ?item p:P442 ?st . ?st ps:P442 ?code . ?st wikibase:rank ?rank . FILTER(STRLEN(?code) = 8)
  OPTIONAL { ?item wdt:P625 ?coord . }
  OPTIONAL { ?item wdt:P576 ?dissolved . }
  OPTIONAL { ?item rdfs:label ?en FILTER(LANG(?en) = "en") }
  OPTIONAL { ?item rdfs:label ?zh FILTER(LANG(?zh) = "zh") }
}"""


def cached(name, url, headers=UA):
    path = os.path.join(CACHE, name)
    if not os.path.exists(path):
        os.makedirs(CACHE, exist_ok=True)
        with urllib.request.urlopen(urllib.request.Request(url, headers=headers), timeout=300) as r:
            data = r.read()
        open(path, 'wb').write(data)
    return path


def norm(name):
    s = re.sub(r'[^a-z]', '', (name or '').lower())
    # the generic part of a county name, in English or pinyin; what is left is the proper name
    for suffix in ('autonomouscounty', 'autonomousbanner', 'specialdistrict', 'forestrydistrict', 'district', 'county',
                   'banner', 'city', 'xian', 'shi', 'qu', 'qi'):
        if s.endswith(suffix) and len(s) > len(suffix) + 2:
            s = s[:-len(suffix)]
            break
    return s


def same_name(item, shape):
    zh = re.sub(r'[^\u4e00-\u9fff]', '', shape)
    if zh:   # a few shapes carry the Chinese name only, or first
        return bool(item['zh']) and re.sub(r'[区县市旗]$', '', item['zh']) == re.sub(r'[区县市旗]$', '', zh)
    a, b = norm(item['en']), norm(shape)
    return bool(a) and bool(b) and (a == b or (min(len(a), len(b)) >= 4 and (a.startswith(b) or b.startswith(a))))


# Cities without counties have only a prefecture-level code, which Wikidata does not give with 6 digits; Jiayuguan's three
# "districts" in the shapes are not official divisions.
CITY_SHAPES = {'Dongguan City': '441900', 'Zhongshan City': '442000', 'Danzhou City': '460400',
               'Jingtie District': '620200', 'Xiongguan District': '620200', 'Changcheng District': '620200'}


def counties():
    """One entry per Wikidata county: its point and all its codes (the CMA still uses some old ones, e.g. 110228 for Miyun)."""
    path = cached('wikidata-p442.csv', 'https://query.wikidata.org/sparql?' + urllib.parse.urlencode({'query': SPARQL}),
                  {**UA, 'Accept': 'text/csv'})
    items = {}
    for r in csv.DictReader(open(path, encoding='utf-8')):
        code = r['code'].replace(' ', '')
        m = re.match(r'Point\(([-\d.]+) ([-\d.]+)\)', r['coord'] or '')
        if not m or r['dissolved'] or not code.isdigit() or code[2:] == '0000' or code[:2] in ('71', '81', '82'):
            continue
        it = items.setdefault(r['item'], {'codes': set(), 'lon': float(m[1]), 'lat': float(m[2]), 'en': r['en'], 'zh': r['zh']})
        it['codes'].add(code)
    out = []
    for it in items.values():
        # a prefecture-level code (ending in 00) is kept only for cities without counties (Dongguan 441900, Zhongshan, ...)
        it['city'] = all(c[4:] == '00' for c in it['codes'])
        it['codes'] = sorted(it['codes'])
        out.append(it)
    return out


def rings(geom):
    polys = geom['coordinates'] if geom['type'] == 'MultiPolygon' else [geom['coordinates']]
    return [[np.asarray(r, float) for r in poly] for poly in polys]


def inside(poly, pts):
    hit = Path(poly[0]).contains_points(pts)
    for hole in poly[1:]:
        hit &= ~Path(hole).contains_points(pts)
    return hit


def main():
    cs = counties()
    pts = np.array([[c['lon'], c['lat']] for c in cs])
    shapes = json.load(open(cached('geoBoundaries-CHN-ADM3_simplified.geojson', GB_URL), encoding='utf-8'))['features']
    codes, index = [], {}
    grid = np.zeros((ROWS, COLS), np.int32)
    orphan = np.zeros((ROWS, COLS), bool)   # inside a shape that got no county: filled from the nearest county below
    unmatched, by_name, by_point = [], 0, 0

    def cells(polys):
        for p in polys:
            lo, hi = p[0].min(0), p[0].max(0)
            c0, c1 = max(0, int((lo[0] - W) / STEP)), min(COLS - 1, int((hi[0] - W) / STEP) + 1)
            r0, r1 = max(0, int((lo[1] - S) / STEP)), min(ROWS - 1, int((hi[1] - S) / STEP) + 1)
            if c0 > c1 or r0 > r1:
                continue
            gx, gy = np.meshgrid(W + (np.arange(c0, c1 + 1) + .5) * STEP, S + (np.arange(r0, r1 + 1) + .5) * STEP)
            yield (slice(r0, r1 + 1), slice(c0, c1 + 1)), inside(p, np.c_[gx.ravel(), gy.ravel()]).reshape(gx.shape)

    for f in shapes:
        name = f['properties']['shapeName']
        polys = rings(f['geometry'])
        hit = np.zeros(len(cs), bool)
        for p in polys:
            lo, hi = p[0].min(0), p[0].max(0)
            box = (pts[:, 0] >= lo[0]) & (pts[:, 0] <= hi[0]) & (pts[:, 1] >= lo[1]) & (pts[:, 1] <= hi[1])
            if box.any():
                sub = np.where(box)[0]
                hit[sub[inside(p, pts[sub])]] = True
        cand = list(np.where(hit)[0])
        named = [i for i in cand if same_name(cs[i], name)]
        counties_in = [i for i in cand if not cs[i]['city']]
        if name in CITY_SHAPES:
            pick = {'codes': [CITY_SHAPES[name]]}
            by_name += 1
        elif named:
            pick = cs[named[0]]
            by_name += 1
        elif len(counties_in) == 1:
            pick = cs[counties_in[0]]
            by_point += 1
        else:
            cx, cy = np.concatenate([p[0] for p in polys]).mean(0)
            near = [i for i in range(len(cs)) if same_name(cs[i], name)
                    and np.hypot((cs[i]['lon'] - cx) * np.cos(np.radians(cy)), cs[i]['lat'] - cy) * 111 < 150]
            if not near:
                unmatched.append((name, [cs[i]['en'] for i in cand][:4]))
                for sl, h in cells(polys):
                    orphan[sl] |= h
                continue
            pick = cs[near[0]]
            by_name += 1
        key = '|'.join(pick['codes'])
        if key not in index:
            codes.append(key)
            index[key] = len(codes)
        for sl, h in cells(polys):
            grid[sl][h] = index[key]

    # shapes without a county (merged or renamed since the shapes were drawn, generic names like "Chengqu"): their area
    # belongs to whichever county is nearest. Hong Kong and Macao are cut out at run time (MapOffset's borders).
    from scipy import ndimage
    fill = orphan & (grid == 0)
    _, (ri, ci) = ndimage.distance_transform_edt(grid == 0, return_indices=True)
    grid[fill] = grid[ri[fill], ci[fill]]

    lines = ['codes ' + ','.join(codes)]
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

    # checks: the county's own point falls into its own code; how many counties have no shape at all
    lookup = lambda lat, lon: grid[int((lat - S) / STEP), int((lon - W) / STEP)] if S <= lat < S + ROWS * STEP and W <= lon < W + COLS * STEP else 0
    own = sum(1 for c in cs if lookup(c['lat'], c['lon']) and set(codes[lookup(c['lat'], c['lon']) - 1].split('|')) & set(c['codes']))
    print(f'size {os.path.getsize(OUT)} bytes | shapes {len(shapes)}: by name {by_name}, single point {by_point}, unmatched {len(unmatched)}')
    flat = {x for k in codes for x in k.split('|')}
    print(f'counties in grid {len(codes)} of {len(cs)} Wikidata counties | county points in their own county: {own} of {len(cs)}')
    for u in unmatched[:40]:
        print('  unmatched', u)
    if len(sys.argv) > 1:   # optional: CAP issuer codes to check, one per line
        issuers = {l.strip()[:6] for l in open(sys.argv[1]) if l.strip()}
        county = {c for c in issuers if c[4:] != '00'}
        print(f'issuer counties in grid: {len(county & flat)} of {len(county)}; missing {sorted(county - flat)[:30]}')


if __name__ == '__main__':
    main()
