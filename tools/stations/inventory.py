#!/usr/bin/env python3
"""Step 1: station inventories (no data yet).

Downloads (cached in tools/stations/.cache/):
  * aviationweather.gov stations.cache.json.gz: the METAR stations the app itself uses (siteType contains METAR);
  * GHCNh station list (NOAA NCEI, successor of ISD) and the listing of GHCNh 2026 station-year Parquet files;
  * isd-history.csv (frozen since 2025-08, used only as an extra coordinate source for WMO station numbers).
Writes .cache/inventory.json:
  metar:   [{id, lat, lon, elev, wmo, cc}]                                   (AWC, siteType METAR)
  ghcnh:   {id: {lat, lon, elev, name, wmo, cc}}                             (GHCNh station list, 2026 files only)
  wmo:     {5-digit WMO index: {lat, lon, elev, name, src}}                  (coordinates for SYNOP station numbers)
  ghcnhKeys: [[key, lastModified, size]]                                     (2026 Parquet files)
"""
import csv, gzip, io, json, os, re, sys, urllib.parse

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from common import CACHE, GHCNH, get  # noqa: E402

AWC = 'https://aviationweather.gov/data/cache/stations.cache.json.gz'
GH_LIST = f'{GHCNH}/hourly/doc/ghcnh-station-list.txt'
ISD_HIST = 'https://noaa-isd-pds.s3.amazonaws.com/isd-history.csv'


def num(v):
    try:
        return float(v)
    except (TypeError, ValueError):
        return None


def list_keys(prefix):
    keys, tok = [], None
    while True:
        u = f'{GHCNH}?list-type=2&prefix={prefix}&max-keys=1000'
        if tok:
            u += '&continuation-token=' + urllib.parse.quote(tok)
        t = get(u, cache=False).decode()
        keys += [(k, lm, int(sz)) for k, lm, sz in
                 re.findall(r'<Key>([^<]+)</Key><LastModified>([^<]+)</LastModified>.*?<Size>(\d+)</Size>', t)]
        m = re.search(r'<NextContinuationToken>([^<]+)', t)
        if not m:
            return keys
        tok = m.group(1)


def main():
    raw = get(AWC, cache=False)
    try:
        awc = json.loads(gzip.decompress(raw))
    except OSError:
        awc = json.loads(raw)
    metar = [{'id': s['icaoId'], 'lat': s['lat'], 'lon': s['lon'], 'elev': s.get('elev') or 0.0,
              'wmo': s.get('wmoId'), 'cc': s.get('country')}
             for s in awc if 'METAR' in (s.get('siteType') or []) and re.fullmatch(r'[A-Z0-9]{4}', s.get('icaoId') or '')
             and s.get('lat') is not None]
    print('AWC METAR stations:', len(metar))

    keys_path = os.path.join(CACHE, 'ghcnh-2026-parquet-keys.json')
    if os.path.exists(keys_path):
        keys = json.load(open(keys_path))
    else:
        keys = list_keys('hourly/access/by-year/2026/parquet/')
        json.dump(keys, open(keys_path, 'w'))
    have = {k.split('GHCNh_')[1].rsplit('_2026', 1)[0] for k, _, _ in keys}
    print('GHCNh 2026 station files:', len(keys))

    gh, wmo = {}, {}
    for line in get(GH_LIST).decode('latin-1').splitlines():
        if len(line) < 80:
            continue
        sid = line[0:11].strip()
        rec = {'lat': num(line[12:20]), 'lon': num(line[21:30]), 'elev': num(line[31:37]),
               'name': line[41:80].strip(), 'wmo': line[80:85].strip() or None, 'cc': line[86:88].strip() or None}
        if rec['elev'] is not None and rec['elev'] < -900:
            rec['elev'] = None
        if sid in have:
            gh[sid] = rec
        if rec['wmo'] and rec['wmo'].isdigit() and rec['lat'] is not None:
            wmo.setdefault(rec['wmo'], {**{k: rec[k] for k in ('lat', 'lon', 'elev', 'name')}, 'src': 'ghcnh'})
    # isd-history: USAF = WMO index + '0' for WMO stations; keep the record with the latest END date
    best = {}
    for r in csv.DictReader(io.StringIO(get(ISD_HIST).decode('latin-1'))):
        u = r['USAF']
        if len(u) == 6 and u.isdigit() and u.endswith('0') and r['WBAN'] == '99999':
            w = u[:5]
            if num(r['LAT']) in (None, 0.0) and num(r['LON']) in (None, 0.0):
                continue
            if w not in best or r['END'] > best[w]['END']:
                best[w] = r
    for w, r in best.items():
        wmo.setdefault(w, {'lat': num(r['LAT']), 'lon': num(r['LON']), 'elev': num(r['ELEV(M)']),
                           'name': r['STATION NAME'], 'src': 'isd-history'})
    for m in metar:
        if m['wmo'] and str(m['wmo']).isdigit():
            wmo.setdefault(str(m['wmo']).zfill(5), {'lat': m['lat'], 'lon': m['lon'], 'elev': m['elev'], 'name': m['id'],
                                                    'src': 'awc'})
    print('GHCNh 2026 stations with coordinates:', len(gh), '| WMO indexes with coordinates:', len(wmo))
    json.dump({'metar': metar, 'ghcnh': gh, 'wmo': wmo, 'ghcnhKeys': keys},
              open(os.path.join(CACHE, 'inventory.json'), 'w'))


if __name__ == '__main__':
    main()
