#!/usr/bin/env python3
"""Backtest #2, step 1: choose the airports by rule and download their data (docs/plan-b-local.md section 4).

Rule for the 24 anchor airports:
  * candidates: well-known airports on every continent and in every kind of terrain (CANDIDATES below);
  * keep candidates whose hourly temperature record over the window is >= 90 % complete;
  * pick by quota per region (Africa 4, Middle East 2, South Asia 2, South-East Asia 2, East/Central Asia 3,
    Europe 3, North America 3, South America 3, Oceania 2), greedily taking the candidate farthest from everything
    already picked (max-min great-circle distance), so the sample is spread out rather than clustered.
Neighbours (for "learn the bias at airport B, apply it at A" and "airport B as the observation for A"): for each
anchor, up to 4 airports of the same IEM network within 200 km (the nearest, then the nearest in 30-80, 80-140 and
140-200 km), kept if >= 80 % complete. Two dense clusters (south China, New York) are added for short distances.

Truth: IEM METAR archive (hour-nearest report within 10 min). Forecasts: Open-Meteo Previous Runs API at the airport's
coordinates and height, 8 global models, issued 0/1/2/4/6 days ahead.
Everything is cached in debug/bt2-cache/; output: debug/bt2-data.json.
"""
import csv, gzip, hashlib, io, json, math, os, sys, time, urllib.parse, urllib.request
from datetime import date, datetime, timedelta, timezone

UA = 'glass-weather-backtest/0.2 (research)'
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
CACHE = os.path.join(ROOT, 'debug', 'bt2-cache')
OUT = os.path.join(ROOT, 'debug', 'bt2-data.json.gz')

DAYS = 90
END = date(2026, 11, 19)                       # last full UTC day (fixed so the run is reproducible)
START = END - timedelta(days=DAYS - 1)

MODELS = ['ecmwf_ifs', 'gfs_seamless', 'icon_seamless', 'jma_seamless', 'ukmo_seamless', 'meteofrance_seamless',
          'gem_seamless', 'cma_grapes_global']
LEADS = [0, 1, 2, 4, 6]                        # days ahead (Open-Meteo "previous_dayN")
ANCHOR_EXTRA = {'td': 'dew_point_2m', 'ws': 'wind_speed_10m'}
EXTRA_LEADS = [0, 2, 4]

# (id as IEM knows it, IEM network, region). US ASOS ids are 3 letters in IEM.
CANDIDATES = [
    ('HKJK', 'KE__ASOS', 'AF'), ('DNMM', 'NG__ASOS', 'AF'), ('HECA', 'EG__ASOS', 'AF'), ('FAOR', 'ZA__ASOS', 'AF'),
    ('GMMN', 'MA__ASOS', 'AF'), ('HAAB', 'ET__ASOS', 'AF'), ('FACT', 'ZA__ASOS', 'AF'), ('GOOY', 'SN__ASOS', 'AF'),
    ('HTDA', 'TZ__ASOS', 'AF'), ('DAAG', 'DZ__ASOS', 'AF'),
    ('OMDB', 'AE__ASOS', 'ME'), ('OERK', 'SA__ASOS', 'ME'), ('OIII', 'IR__ASOS', 'ME'), ('OJAI', 'JO__ASOS', 'ME'),
    ('VIDP', 'IN__ASOS', 'SAS'), ('VECC', 'IN__ASOS', 'SAS'), ('VNKT', 'NP__ASOS', 'SAS'), ('OPKC', 'PK__ASOS', 'SAS'),
    ('VCBI', 'LK__ASOS', 'SAS'), ('VOMM', 'IN__ASOS', 'SAS'),
    ('VTBS', 'TH__ASOS', 'SEA'), ('RPLL', 'PH__ASOS', 'SEA'), ('WIII', 'ID__ASOS', 'SEA'), ('VVNB', 'VN__ASOS', 'SEA'),
    ('WMKK', 'MY__ASOS', 'SEA'),
    ('ZBAA', 'CN__ASOS', 'EAS'), ('RJTT', 'JP__ASOS', 'EAS'), ('RKSI', 'KR__ASOS', 'EAS'), ('ZULS', 'CN__ASOS', 'EAS'),
    ('ZWWW', 'CN__ASOS', 'EAS'), ('UAAA', 'KZ__ASOS', 'EAS'), ('ZMCK', 'MN__ASOS', 'EAS'), ('UHWW', 'RU__ASOS', 'EAS'),
    ('ZUUU', 'CN__ASOS', 'EAS'),
    ('EGLL', 'GB__ASOS', 'EU'), ('LFPG', 'FR__ASOS', 'EU'), ('LEMD', 'ES__ASOS', 'EU'), ('LIRF', 'IT__ASOS', 'EU'),
    ('ULLI', 'RU__ASOS', 'EU'), ('ENGM', 'NO__ASOS', 'EU'), ('LSZH', 'CH__ASOS', 'EU'), ('EPWA', 'PL__ASOS', 'EU'),
    ('LGAV', 'GR__ASOS', 'EU'),
    ('DEN', 'CO_ASOS', 'NA'), ('SEA', 'WA_ASOS', 'NA'), ('MIA', 'FL_ASOS', 'NA'), ('ORD', 'IL_ASOS', 'NA'),
    ('MMMX', 'MX__ASOS', 'NA'), ('CYYZ', 'CA_ON_ASOS', 'NA'), ('ANC', 'AK_ASOS', 'NA'), ('PHX', 'AZ_ASOS', 'NA'),
    ('CYVR', 'CA_BC_ASOS', 'NA'),
    ('SBGR', 'BR__ASOS', 'SA'), ('SPJC', 'PE__ASOS', 'SA'), ('SKBO', 'CO__ASOS', 'SA'), ('SCEL', 'CL__ASOS', 'SA'),
    ('SAEZ', 'AR__ASOS', 'SA'), ('SLLP', 'BO__ASOS', 'SA'), ('SVMI', 'VE__ASOS', 'SA'),
    ('YSSY', 'AU__ASOS', 'OC'), ('NZAA', 'NZ__ASOS', 'OC'), ('YPPH', 'AU__ASOS', 'OC'), ('YBAS', 'AU__ASOS', 'OC'),
    ('NFFN', 'FJ__ASOS', 'OC'), ('NZCH', 'NZ__ASOS', 'OC'),
]
QUOTA = {'AF': 4, 'ME': 2, 'SAS': 2, 'SEA': 2, 'EAS': 3, 'EU': 3, 'NA': 3, 'SA': 3, 'OC': 2}
HIGH_EXTRA, HIGH_M = 2, 2000
CONTINENT = {'AF': 'AF', 'ME': 'AS', 'SAS': 'AS', 'SEA': 'AS', 'EAS': 'AS', 'EU': 'EU', 'NA': 'NA', 'SA': 'SA', 'OC': 'OC'}
CLUSTERS = {   # dense groups, for short distances (same lists as tools/calibrate/current_obs.py)
    'CN__ASOS': ['ZGGG', 'ZGSZ', 'ZGSD', 'ZGOW', 'ZSPD', 'ZSSS', 'ZSHC', 'ZSNJ', 'ZSWX', 'ZSNB', 'ZBAD', 'ZBTJ', 'ZUTF'],
    'HK__ASOS': ['VHHH'], 'MO__ASOS': ['VMMC'],
    'NY_ASOS': ['JFK', 'LGA', 'NYC', 'JRB', 'HPN', 'ISP', 'FRG'],
    'NJ_ASOS': ['EWR', 'TEB', 'LDJ', 'MMU', 'CDW', 'TTN', 'BLM', 'SMQ'],
}

_om_budget = []   # (time, weight) of Open-Meteo calls this run, to stay well under 600/min and 5000/h


def get(url, tries=5, om_weight=0.0):
    os.makedirs(CACHE, exist_ok=True)
    key = os.path.join(CACHE, hashlib.sha1(url.encode()).hexdigest() + '.gz')
    if os.path.exists(key):
        with gzip.open(key, 'rb') as f:
            return f.read()
    if om_weight:
        while True:
            now = time.time()
            minute = sum(w for t, w in _om_budget if now - t < 60)
            hour = sum(w for t, w in _om_budget if now - t < 3600)
            if minute + om_weight < 400 and hour + om_weight < 4000:
                break
            time.sleep(5)
        _om_budget.append((time.time(), om_weight))
    for i in range(tries):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers={'User-Agent': UA}), timeout=180) as r:
                b = r.read()
            with gzip.open(key, 'wb') as f:
                f.write(b)
            time.sleep(0.5 if om_weight else 2.0)   # IEM answers 429 to fast clients
            return b
        except Exception as e:
            print(f'  retry {i + 1}: {e}', file=sys.stderr)
            time.sleep(30 * (i + 1))
    raise RuntimeError(f'failed: {url}')


def hav(a, b):
    r = math.radians
    x = (math.sin(r(b[0] - a[0]) / 2) ** 2 + math.cos(r(a[0])) * math.cos(r(b[0])) * math.sin(r(b[1] - a[1]) / 2) ** 2)
    return 2 * 6371 * math.asin(math.sqrt(min(1, x)))


T0 = datetime(START.year, START.month, START.day, tzinfo=timezone.utc)
NH = DAYS * 24


def hidx(t):
    return int((t - T0).total_seconds() // 3600)


def metar(sid):
    """{hour index: {'t','td','ws'}} (°C, °C, m/s) and station metadata."""
    d0, d1 = START - timedelta(days=1), END + timedelta(days=1)
    q = urllib.parse.urlencode({'station': sid, 'data': ['tmpc', 'dwpc', 'sknt'], 'tz': 'Etc/UTC',
                                'format': 'onlycomma', 'missing': 'M', 'latlon': 'yes', 'elev': 'yes',
                                'report_type': [3, 4],
                                'year1': d0.year, 'month1': d0.month, 'day1': d0.day,
                                'year2': d1.year, 'month2': d1.month, 'day2': d1.day}, doseq=True)
    txt = get(f'https://mesonet.agron.iastate.edu/cgi-bin/request/asos.py?{q}').decode()
    best, meta = {}, None
    for r in csv.DictReader(io.StringIO(txt)):
        try:
            t = datetime.strptime(r['valid'], '%Y-%m-%d %H:%M').replace(tzinfo=timezone.utc)
        except (ValueError, KeyError):
            continue
        num = lambda k: float(r[k]) if r.get(k) not in (None, '', 'M') else None
        if meta is None and num('lat') is not None:
            meta = {'lat': num('lat'), 'lon': num('lon'), 'elev': num('elevation') or 0.0}
        tv = num('tmpc')
        if tv is None:
            continue
        h = (t + timedelta(minutes=30)).replace(minute=0, second=0)
        off = abs((t - h).total_seconds())
        i = hidx(h)
        if off <= 600 and 0 <= i < NH and (i not in best or off < best[i][0]):
            sk = num('sknt')
            best[i] = (off, {'t': tv, 'td': num('dwpc'), 'ws': sk * 0.514444 if sk is not None else None})
    return {i: v for i, (off, v) in best.items()}, meta


def network(net):
    g = json.loads(get(f'https://mesonet.agron.iastate.edu/geojson/network/{net}.geojson'))
    out = {}
    for f in g['features']:
        p = f['properties']
        lon, lat = f['geometry']['coordinates'][:2]
        out[p['sid']] = {'lat': lat, 'lon': lon, 'elev': p.get('elevation') or 0.0, 'name': p.get('sname')}
    return out


def forecasts(meta, extra):
    """{var: {lead: {model: [NH values]}}} at the station's coordinates and height."""
    vars_ = {'t': 'temperature_2m'}
    if extra:
        vars_.update(ANCHOR_EXTRA)
    names = []
    for k, v in vars_.items():
        for L in (LEADS if k == 't' else EXTRA_LEADS):
            names.append((k, L, v + (f'_previous_day{L}' if L else '')))
    weight = len(names) * len(MODELS) / 10 * (DAYS + 3) / 14
    q = urllib.parse.urlencode({'latitude': f"{meta['lat']:.4f}", 'longitude': f"{meta['lon']:.4f}",
                                'elevation': meta['elev'], 'start_date': START.isoformat(), 'end_date': END.isoformat(),
                                'hourly': ','.join(n for _, _, n in names), 'models': ','.join(MODELS),
                                'timezone': 'GMT', 'wind_speed_unit': 'ms'})
    j = json.loads(get(f'https://previous-runs-api.open-meteo.com/v1/forecast?{q}', om_weight=weight))
    if 'hourly' not in j:
        raise RuntimeError(j.get('reason', 'no hourly'))
    times = j['hourly']['time']
    assert len(times) == NH and times[0] == START.isoformat() + 'T00:00', (len(times), times[0])
    out = {}
    for k, L, n in names:
        for m in MODELS:
            vals = j['hourly'].get(f'{n}_{m}')
            if vals and any(v is not None for v in vals):
                out.setdefault(k, {}).setdefault(str(L), {})[m] = vals
    return out


def completeness(obs):
    return len(obs) / NH


def main():
    print(f'window {START} .. {END} ({DAYS} days)')
    cands = []
    for sid, net, reg in CANDIDATES:
        try:
            obs, meta = metar(sid)
        except Exception as e:
            print(f'  {sid}: {e}')
            continue
        c = completeness(obs)
        print(f'  {sid:5s} {reg:4s} complete {c:5.1%}' + ('' if meta else ' (no metadata)'))
        if meta and c >= 0.90:
            cands.append({'id': sid, 'net': net, 'region': reg, 'cont': CONTINENT[reg], **meta, 'obs': obs})
    # greedy max-min distance under the regional quotas
    picked = []
    left = dict(QUOTA)
    while any(left.values()):
        pool = [c for c in cands if left.get(c['region']) and c not in picked]
        if not pool:
            break
        if not picked:
            # deterministic start: the candidate farthest from the centroid of all candidates' positions
            best = max(pool, key=lambda c: sum(hav((c['lat'], c['lon']), (o['lat'], o['lon'])) for o in cands))
        else:
            best = max(pool, key=lambda c: min(hav((c['lat'], c['lon']), (p['lat'], p['lon'])) for p in picked))
        picked.append(best)
        left[best['region']] -= 1
    # terrain: two more anchors on high ground (>= 2000 m), again farthest-first, so plateaus are represented
    for _ in range(HIGH_EXTRA):
        pool = [c for c in cands if c['elev'] >= HIGH_M and c not in picked]
        if not pool:
            break
        picked.append(max(pool, key=lambda c: min(hav((c['lat'], c['lon']), (p['lat'], p['lon'])) for p in picked)))
    short = {r: n for r, n in left.items() if n}
    print('anchors:', ' '.join(p['id'] for p in picked), '| unfilled quota:', short or 'none')

    # neighbours within 200 km, same IEM network
    stations = {p['id']: {**p, 'role': 'anchor'} for p in picked}
    nets = {}
    for p in picked:
        if p['net'] not in nets:
            nets[p['net']] = network(p['net'])
        near = []
        for sid, m in nets[p['net']].items():
            if sid == p['id'] or sid in stations:
                continue
            d = hav((p['lat'], p['lon']), (m['lat'], m['lon']))
            if 0.5 < d <= 200:
                near.append((d, sid, m))
        near.sort()
        chosen = []
        if near:
            chosen.append(near[0])
        for lo, hi in ((30, 80), (80, 140), (140, 200)):
            for x in near:
                if lo < x[0] <= hi and x not in chosen:
                    chosen.append(x)
                    break
        for d, sid, m in chosen[:4]:
            try:
                obs, meta = metar(sid)
            except Exception as e:
                print(f'    {sid}: {e}')
                continue
            c = completeness(obs)
            ok = meta and c >= 0.80
            print(f'    {p["id"]} -> {sid:5s} {d:6.1f} km  complete {c:5.1%}' + ('' if ok else '  (dropped)'))
            if ok:
                stations[sid] = {'id': sid, 'net': p['net'], 'region': p['region'], 'cont': p['cont'], **meta,
                                 'obs': obs, 'role': 'neighbour', 'of': p['id']}
    for net, ids in CLUSTERS.items():
        meta_net = network(net)
        reg = 'EAS' if net in ('CN__ASOS', 'HK__ASOS', 'MO__ASOS') else 'NA'
        for sid in ids:
            if sid in stations or sid not in meta_net:
                continue
            try:
                obs, meta = metar(sid)
            except Exception as e:
                print(f'  cluster {sid}: {e}')
                continue
            c = completeness(obs)
            if meta and c >= 0.80:
                stations[sid] = {'id': sid, 'net': net, 'region': reg, 'cont': CONTINENT[reg], **meta, 'obs': obs,
                                 'role': 'cluster'}
            print(f'  cluster {sid:5s} complete {c:5.1%}')

    print(f'{len(stations)} stations; downloading forecasts')
    for sid, s in stations.items():
        try:
            s['fc'] = forecasts(s, s['role'] == 'anchor')
        except Exception as e:
            print(f'  {sid}: forecasts failed: {e}')
            s['fc'] = None
    stations = {k: v for k, v in stations.items() if v['fc']}
    for s in stations.values():
        s['obs'] = {str(k): v for k, v in s['obs'].items()}
    with gzip.open(OUT, 'wt', encoding='utf-8') as f:
        json.dump({'start': START.isoformat(), 'days': DAYS, 'models': MODELS, 'leads': LEADS,
                   'extraLeads': EXTRA_LEADS, 'stations': stations}, f)
    print('wrote', OUT, len(stations), 'stations')


if __name__ == '__main__':
    main()
