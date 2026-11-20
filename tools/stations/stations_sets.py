#!/usr/bin/env python3
"""Step 3b: the station sets compared in density.py, written to .cache/stations-sets.json.

  src awc   : METAR stations from aviationweather.gov (what the app uses today);
  src gts   : SYNOP stations seen in the real-time NOAA/NWS GTS feed (>= 4 reports in 24 h, >= 50 % with temperature),
              coordinates from the GHCNh station list / isd-history / AWC by WMO index;
  src ghcnh : GHCNh stations classified as non-METAR and eligible (select_sites.py), i.e. usable but delayed.
Stations without a known height get the Copernicus GLO-90 DEM height (Open-Meteo elevation API); stations
without coordinates are left out and counted.
"""
import json, os, sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from common import CACHE  # noqa: E402
from quality import dem  # noqa: E402


def main():
    inv = json.load(open(os.path.join(CACHE, 'inventory.json')))
    out = [{'id': m['id'], 'lat': m['lat'], 'lon': m['lon'], 'elev': m['elev'], 'kind': 'metar', 'realtime': True,
            'src': 'awc'} for m in inv['metar'] if m['elev'] is not None]
    nogeo, noz = 0, []
    for i, line in enumerate(open(os.path.join(CACHE, 'synop-reports_stations.csv'), encoding='utf-8')):
        f = line.strip().split(',')
        if not i or len(f) < 5 or int(f[1]) < 4 or float(f[4].rstrip('%') or 0) < 50:
            continue
        w = inv['wmo'].get(f[0])
        if not w or w['lat'] is None:
            nogeo += 1
            continue
        if w['elev'] is None:
            noz.append(w)
        out.append({'id': 'W' + f[0], 'lat': w['lat'], 'lon': w['lon'], 'elev': w['elev'], 'kind': 'synop',
                    'realtime': True, 'src': 'gts'})
    if noz:
        hd = dem([(w['lat'], w['lon']) for w in noz])
        for x in out:
            if x['elev'] is None:
                x['elev'] = hd.get(f"{x['lat']:.4f},{x['lon']:.4f}")
        out = [x for x in out if x['elev'] is not None]
    cls = json.load(open(os.path.join(CACHE, 'classified.json')))
    for c in cls.values():
        if c['eligible'] and c['kind'] != 'metar':
            out.append({'id': c['id'], 'lat': c['lat'], 'lon': c['lon'], 'elev': c['elev'], 'kind': c['kind'],
                        'realtime': c['realtime'], 'src': 'ghcnh'})
    n = {s: sum(1 for x in out if x['src'] == s) for s in ('awc', 'gts', 'ghcnh')}
    print(n, '| GTS SYNOP without coordinates:', nogeo, 'heights from DEM:', len(noz))
    json.dump(out, open(os.path.join(CACHE, 'stations-sets.json'), 'w'))


if __name__ == '__main__':
    main()
