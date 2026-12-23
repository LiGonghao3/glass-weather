#!/usr/bin/env python3
"""Generates native/src/GlassWeather.Core/Alerts/alert-sources.json: which official warning feeds exist and where.

Every national weather service that publishes CAP warnings is listed in WMO's register (severeweather.wmo.int/json/
sources.json); no region or service gets its own rules beyond how its warnings name their area:
- "polygon": the warnings carry CAP polygons or circles; a position is inside or not (most services).
- "cn":      the China Meteorological Administration names no shapes, only county codes; see tools/geo/cnzones.py.
- "territory": every warning covers the whole territory (Hong Kong Observatory).
- "nws":     the US National Weather Service is asked for the warnings at a point (api.weather.gov), because its CAP
             warnings mostly name forecast zones, not shapes.
Services whose warnings only name region codes we have no shapes for yet are left out and listed at the end of the run
(MeteoAlarm's NUTS3 codes in Europe, Australia's AMOC areas, Met Éireann's EMMA ids).

"countries" decide which feeds are downloaded for a position: the country the position is in, or one within about
20 km (Geo/countries.txt, tools/geo/countries.py). Whether a warning applies is decided by its own area.
Run: python tools/geo/alertsources.py
"""
import json, os, urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
CACHE = os.path.join(ROOT, 'tools/geo/.cache')
OUT = os.path.join(ROOT, 'native/src/GlassWeather.Core/Alerts/alert-sources.json')
UA = {'User-Agent': 'glass-weather-dev/0.1 (data prep; tools/geo/alertsources.py)'}
WMO = 'https://severeweather.wmo.int/json/sources.json'
NE = 'https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/ne_50m_admin_0_countries.geojson'

# how each service names its areas, when it is not "polygon" (checked on live warnings, 2026-12-10)
MODES = {'cn-cma-xx': 'cn', 'hk-hko-xx': 'territory', 'us-noaa-nws-en': 'nws'}
# the web page a click on a warning opens, in this order: a page of the warning itself or of the place, when the service has
# one that can be addressed (here; checked on live warnings, 2026-12-23), the page the warning names (CAP <web>), else the
# service's site in WMO's register ("metLink", or here when a better page exists). None of these: the warning opens nothing.
PAGES = {'cn-cma-xx': 'https://www.nmc.cn/publish/alarm/{id}.html',
         'us-noaa-nws-en': 'https://forecast.weather.gov/MapClick.php?lat={lat}&lon={lon}',
         'hk-hko-xx': 'https://www.hko.gov.hk/en/wxinfo/dailywx/wxwarntoday.htm'}
SKIP = {'us-noaa-nws-en-marine': 'sea areas only',
        'au-bom-en': 'AMOC area codes, no shapes yet',
        'ie-met-en': 'EMMA ids, no shapes yet'}
# the NWS also warns for these territories
NWS_EXTRA = ['PR', 'VI', 'GU', 'AS', 'MP']
# services that warn for more than the one country they are registered under
ALSO = {'cw-meteo-en': ['sx']}   # Meteorological Department Curaçao: Curaçao and Sint Maarten
# registered positions known to be off (checked by hand): Viet Nam's is 15.08,107.05, just inside Laos
POSITION_OFF = {'vi-nchmf-xx'}


def cached(name, url):
    path = os.path.join(CACHE, name)
    if not os.path.exists(path):
        os.makedirs(CACHE, exist_ok=True)
        with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=300) as r:
            open(path, 'wb').write(r.read())
    return path


def parts(geom):
    polys = geom['coordinates'] if geom['type'] == 'MultiPolygon' else [geom['coordinates']]
    for poly in polys:
        xs = [p[0] for p in poly[0]]
        ys = [p[1] for p in poly[0]]
        yield [min(ys), max(ys), min(xs), max(xs)]


def grid_near(lat, lon, reach=3):
    """Countries near a position by Geo/countries.txt (tools/geo/countries.py), as the app looks them up."""
    global GRID
    if 'GRID' not in globals():
        path = os.path.join(ROOT, 'native/src/GlassWeather.Core/Geo/countries.txt')
        GRID = open(path, encoding='utf-8').read().split('\n')
    codes = GRID[0][len('countries '):].split(',')
    row, col, out = int((lat + 90) / 0.1), int((lon + 180) / 0.1), set()
    for point in filter(None, GRID[1][len('small '):].split(',')):
        code, plat, plon = point.split(':')
        if abs(float(plat) - lat) <= (reach + 1) * 0.1 and abs(float(plon) - lon) <= (reach + 1) * 0.1:
            out.add(code)
    for r in range(max(0, row - reach), min(1799, row + reach) + 1):
        for run in filter(None, GRID[2 + r].split(',')):
            span, index = run.split(':')
            first, last = map(int, span.split('-'))
            if any(first <= (col + d) % 3600 <= last for d in range(-reach, reach + 1)):
                out.add(codes[int(index) - 1])
    return out


def plain(name):
    """'Viet Nam' and 'Vietnam', 'Côte d'Ivoire' and "Cote d'Ivoire" are the same name."""
    import unicodedata
    name = unicodedata.normalize('NFKD', name).encode('ascii', 'ignore').decode().lower()
    return ''.join(ch for ch in name if ch.isalpha())


def main():
    countries, by_name = {}, {}
    for f in json.load(open(cached('ne_50m_admin_0_countries.geojson', NE), encoding='utf-8'))['features']:
        p = f['properties']
        code = (p.get('ISO_A2_EH') if p.get('ISO_A2_EH') not in (None, '-99') else p.get('ISO_A2')) or ''
        if code and code != '-99':
            countries.setdefault(code.lower(), []).extend(parts(f['geometry']))
            for key in ('NAME', 'NAME_LONG', 'ADMIN', 'NAME_EN', 'FORMAL_EN', 'GEOUNIT', 'BRK_NAME'):
                if p.get(key):
                    by_name[plain(p[key])] = code.lower()
    sources = [s['source'] for s in json.load(open(cached('wmo-sources.json', WMO), encoding='utf-8'))['sources']]
    out, skipped, nobox, unnamed, misplaced = [], [], [], [], []
    for s in sorted(sources, key=lambda s: s['sourceId']):
        sid, cc = s['sourceId'], s['authorityCountry'].lower()
        # a territory's service is registered under its sovereign (British Virgin Islands under GB): it warns where it is
        # and WMO's codes are not always ISO: its "VI" is Viet Nam, ISO's VI the US Virgin Islands. The name decides.
        named = by_name.get(plain(s.get('countryName') or ''))
        if named is None:
            unnamed.append(f"{sid} ({s.get('countryName')!r}, kept {cc})")
        cc = named or cc
        feeds = [u.strip() for u in s['capAlertFeed'].split(',') if u.strip()]
        if sid in SKIP or any('meteoalarm.org' in u for u in feeds):
            skipped.append((sid, SKIP.get(sid, 'MeteoAlarm NUTS3 codes, no shapes yet')))
            continue
        mode = MODES.get(sid, 'polygon')
        if mode == 'nws':
            feeds = ['https://api.weather.gov/alerts/active?point={lat},{lon}']
        served = [cc] + ([c.lower() for c in NWS_EXTRA] if mode == 'nws' else []) + ALSO.get(sid, [])
        if not countries.get(cc):
            nobox.append(sid)
            continue
        name = next((b['name'] for b in s['byLanguage'] if b['code'] == 'en'), s['byLanguage'][0]['name'])
        # one feed per language is enough: prefer Chinese, then English (the card is in Chinese)
        if len(feeds) > 1 and mode != 'nws':
            rank = lambda u: (0 if '/zh' in u or 'lang=zh' in u else 1 if '/en' in u or 'lang=en' in u or '-en' in u else 2)
            feeds = sorted(feeds, key=rank)[:1]
        # the service's registered position must be in (or near) a country it is placed in; a position at sea says nothing
        if s.get('latlng') and sid not in POSITION_OFF:
            lat, lon = map(float, s['latlng'].split(','))
            near = grid_near(lat, lon)
            if near and not near & set(served):
                misplaced.append(f"{sid}: placed in {served}, registered at {s['latlng']} in {sorted(near)}")
        page = PAGES.get(sid) or (s.get('metLink') or '').strip()
        out.append({'id': sid, 'name': name, 'country': cc, 'match': mode, 'feeds': feeds, 'countries': served,
                    **({'page': page} if page.startswith('http') else {})})
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, 'w', encoding='utf-8', newline='\n') as f:
        f.write('{"note": "generated by tools/geo/alertsources.py from the WMO register of CAP feeds; do not edit",\n'
                ' "sources": [\n' + ',\n'.join('  ' + json.dumps(o, ensure_ascii=False) for o in out) + '\n]}\n')
    print(f'{len(out)} services, {os.path.getsize(OUT)} bytes; skipped {len(skipped)}, no country shape {nobox}')
    for sid, why in skipped:
        print('  skipped', sid, '-', why)
    for line in misplaced:
        print('  MISPLACED', line)
    for line in unnamed:
        print('  country name not found in Natural Earth:', line)


if __name__ == '__main__':
    main()
