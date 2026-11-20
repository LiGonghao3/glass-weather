"""Shared helpers for tools/stations/: cached HTTP, distances, continents. Caches live in tools/stations/.cache/."""
import gzip, hashlib, math, os, sys, time, urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
CACHE = os.path.join(HERE, '.cache')
UA = 'glass-weather-research/0.1 (station density study)'
GHCNH = 'https://www.ncei.noaa.gov/oa/global-historical-climatology-network'


def get(url, tries=5, cache=True, sleep=0.3, headers=None, timeout=180):
    """GET with an on-disk gzip cache keyed by URL (cache=False for things that change, like listings)."""
    os.makedirs(os.path.join(CACHE, 'http'), exist_ok=True)
    key = os.path.join(CACHE, 'http', hashlib.sha1(url.encode()).hexdigest() + '.gz')
    if cache and os.path.exists(key):
        with gzip.open(key, 'rb') as f:
            return f.read()
    h = {'User-Agent': UA}
    h.update(headers or {})
    for i in range(tries):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers=h), timeout=timeout) as r:
                b = r.read()
            if cache:
                with gzip.open(key, 'wb') as f:
                    f.write(b)
            time.sleep(sleep)
            return b
        except Exception as e:
            code = getattr(e, 'code', None)
            if code == 404:
                raise
            print(f'  retry {i + 1}: {e} {url[:120]}', file=sys.stderr)
            time.sleep(10 * (i + 1))
    raise RuntimeError(f'failed: {url}')


def hav(lat1, lon1, lat2, lon2):
    r = math.radians
    x = math.sin(r(lat2 - lat1) / 2) ** 2 + math.cos(r(lat1)) * math.cos(r(lat2)) * math.sin(r(lon2 - lon1) / 2) ** 2
    return 2 * 6371 * math.asin(math.sqrt(min(1.0, x)))


# continent of a country (ISO-3166 alpha-2), used for every table. Same six as docs/backtest-2.md; the Middle East and
# Central Asia are in AS, Central America and the Caribbean in NA, Russia split at 60°E (EU west, AS east).
_CONT = {
 'AF': 'DZ AO BJ BW BF BI CV CM CF TD KM CG CD CI DJ EG GQ ER SZ ET GA GM GH GN GW KE LS LR LY MG MW ML MR MU YT MA MZ NA NE NG RE RW SH ST SN SC SL SO ZA SS SD TZ TG TN UG EH ZM ZW',
 'AS': 'AF AM AZ BH BD BT BN KH CN CY GE HK IN ID IR IQ IL JP JO KZ KW KG LA LB MO MY MV MN MM NP KP OM PK PS PH QA SA SG KR LK SY TW TJ TH TL TR TM AE UZ VN YE IO',
 'EU': 'AX AL AD AT BY BE BA BG HR CZ DK EE FO FI FR DE GI GR GG HU IS IE IM IT JE XK LV LI LT LU MT MD MC ME NL MK NO PL PT RO SM RS SK SI ES SJ SE CH UA GB VA',
 'NA': 'AI AG AW BS BB BZ BM BQ VG CA KY CR CU CW DM DO SV GL GD GP GT HT HN JM MQ MX MS NI PA PR BL KN LC MF PM VC SX TT TC US VI UM',
 'SA': 'AR BO BR CL CO EC FK GF GY PY PE SR UY VE GS',
 'OC': 'AS AU CK FJ PF GU KI MH FM NR NC NZ NU NF MP PW PG PN WS SB TK TO TV VU WF',
 'AN': 'AQ TF HM BV',
}
CONT = {c: k for k, v in _CONT.items() for c in v.split()}
CONTS = ['AF', 'AS', 'EU', 'NA', 'SA', 'OC']


def continent(cc, lon=None):
    if cc == 'RU':
        return 'EU' if (lon is not None and lon < 60) else 'AS'
    return CONT.get(cc)
