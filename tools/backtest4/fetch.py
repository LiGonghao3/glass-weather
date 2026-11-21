#!/usr/bin/env python3
"""Backtest #4, step 1: sky-condition truth and past cloud forecasts at the backtest #2 airports (docs/backtest-4.md).

Sites and window: the 89 airports chosen by rule in backtest #2 (debug/bt2-data.json.gz), 2026-08-22 .. 2026-11-19.

Truth: every routine and special METAR of the window, parsed from the raw text that backtest #3 already downloaded from
the IEM archive (debug/bt3-cache, same URL, so nothing is downloaded again). Per report we keep:
  t        minutes since the window start (UTC)
  cat      the product's own category, a line-by-line port of metarToCat() in src/core/providers/metar.js
           (present weather first, then the highest cover: OVC/VV -> overcast, BKN/SCT -> partly, FEW -> few,
           CAVOK/SKC/CLR/NSC/NCD -> clear)
  cov      highest cover code (FEW SCT BKN OVC VV, or the clear code, or None when the sky group is missing / //////)
  low      highest cover code among layers below 10,000 ft (about 3 km, the top of Open-Meteo's "low" cloud), with
           the clear code when there is no such layer
  top      height (ft) of the highest reported layer, or None
  auto     1 when the report says AUTO (no human checked the sky: ceilometers see up to about 12,000 ft)
  wx       present-weather groups (IEM wxcodes column)

Forecasts (Open-Meteo Previous Runs API, at the airport's coordinates and height, the product's 7 models, no GRAPES):
  * all 89 airports, "day 0" (the stitched latest run): cloud_cover, weather_code, cloud_cover_low/mid/high
    (low/mid/high exist only for day 0; *_previous_dayN of them is empty, checked 2026-11-21)
  * anchors and neighbours (63 airports), issued 1, 2, 4, 6 days ahead: cloud_cover_previous_dayN for all 7 models
    and weather_code_previous_dayN for ICON only. The other six models' weather code is a fixed function of their
    total cloud cover (0 below 20 %, 1 below 50 %, 2 below 80 %, else 3) when dry, and a precipitation code when the
    hour's amount is >= 0.1 mm (backtest #3); analyze.py checks both on day 0, where the real codes are known.
    ICON's code is DWD's own and is not a function of the total cloud cover, so it is downloaded.
Open-Meteo quota: the user's widget shares this machine's free quota, so this script keeps its own budget well under
the limits (150 weighted calls per minute, 1,800 per hour) and stops at once if Open-Meteo says a limit is reached.
Run again to resume: everything is cached in debug/bt4-cache/.
Output: debug/bt4-data.json.gz.
"""
import csv, gzip, hashlib, importlib.util, io, json, os, re, sys, time, urllib.error, urllib.parse, urllib.request
from datetime import datetime, timedelta, timezone

HERE = os.path.dirname(os.path.abspath(__file__))
_spec = importlib.util.spec_from_file_location('bt2fetch', os.path.join(os.path.dirname(HERE), 'backtest2', 'fetch.py'))
bt2 = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(bt2)

ROOT = bt2.ROOT
BT3_CACHE = os.path.join(ROOT, 'debug', 'bt3-cache')
CACHE = os.path.join(ROOT, 'debug', 'bt4-cache')
OUT = os.path.join(ROOT, 'debug', 'bt4-data.json.gz')
UA = 'glass-weather-backtest/0.4 (research)'
START, END, DAYS, NH, T0 = bt2.START, bt2.END, bt2.DAYS, bt2.NH, bt2.T0

MODELS = ['ecmwf_ifs', 'gfs_seamless', 'icon_seamless', 'jma_seamless', 'ukmo_seamless', 'meteofrance_seamless',
          'gem_seamless']
LEADS = [1, 2, 4, 6]
D0_VARS = ['cloud_cover', 'weather_code', 'cloud_cover_low', 'cloud_cover_mid', 'cloud_cover_high']
MIN_LIMIT, HOUR_LIMIT = 150, 1800

# ------------------------------------------------------------------ METAR parsing
RANK = {'FEW': 1, 'SCT': 2, 'BKN': 3, 'OVC': 4, 'VV': 5}
CLEAR = ('CAVOK', 'SKC', 'CLR', 'NSC', 'NCD')
LAYER = re.compile(r'^(FEW|SCT|BKN|OVC)(\d{3}|///)(CB|TCU|///)?$')
VV = re.compile(r'^VV(\d{3}|///)$')
UNKNOWN = re.compile(r'^/{6}(CB|TCU|///)?$')


def parse_sky(raw):
    """raw METAR -> (cov, low, top, auto)."""
    body = re.split(r'\s(?:RMK|TEMPO|BECMG|NOSIG)\b', ' ' + raw)[0]
    toks = body.split()
    auto = int('AUTO' in toks)
    layers, clear, unknown = [], None, False
    for t in toks:
        m = LAYER.match(t)
        if m:
            h = int(m.group(2)) * 100 if m.group(2) != '///' else None
            layers.append((m.group(1), h))
            continue
        m = VV.match(t)
        if m:
            layers.append(('VV', int(m.group(1)) * 100 if m.group(1) != '///' else 0))
            continue
        if t in CLEAR:
            clear = t
        elif UNKNOWN.match(t):
            unknown = True
    if layers:
        cov = max(layers, key=lambda x: RANK[x[0]])[0]
        lows = [c for c, h in layers if h is None or h < 10000]   # unknown height (BKN///): count as low
        low = max(lows, key=lambda c: RANK[c]) if lows else 'CLR'
        tops = [h for c, h in layers if h is not None]
        return cov, low, (max(tops) if tops else None), auto
    if clear:
        return clear, clear, None, auto
    return None, None, None, auto   # no sky group, or ////// (an AUTO sensor that saw nothing usable)


def metar_to_cat(wx, cover):
    """Line-by-line port of metarToCat() in src/core/providers/metar.js."""
    groups = [g for g in (wx or '').split() if g and not g.startswith('VC') and not g.startswith('RE')]

    def has(pat):
        r = re.compile(pat)
        for g in groups:
            if r.search(g):
                return g
        return None
    heavy = lambda g: g.startswith('+')
    light = lambda g: g.startswith('-')
    if has(r'TS'):
        return 'thunder'
    if has(r'FZ(RA|DZ)'):
        return 'freezing'
    g = has(r'SN|SG')
    if g and has(r'RA|DZ'):
        return 'sleet'
    if g:
        return 'heavySnow' if heavy(g) else 'lightSnow' if light(g) else 'snow'
    if has(r'(PL|GR|GS)'):
        return 'sleet'
    g = has(r'SHRA|SH$')
    if g:
        return 'heavyRain' if heavy(g) else 'shower'
    g = has(r'RA')
    if g:
        return 'heavyRain' if heavy(g) else 'lightRain' if light(g) else 'rain'
    if has(r'DZ'):
        return 'drizzle'
    if has(r'FG|BR'):
        return 'fog'
    if has(r'HZ|FU'):
        return 'haze'
    if has(r'DU|SA|DS|SS|PO'):
        return 'dust'
    c = (cover or '').upper()
    if c in ('OVC', 'OVX', 'VV'):
        return 'overcast'
    if c in ('BKN', 'SCT'):
        return 'partly'
    if c == 'FEW':
        return 'few'
    if c in CLEAR:
        return 'clear'
    return None


def bt3_url(sid):
    """The exact IEM URL tools/backtest3/fetch.py used (so the cached file is found)."""
    d0, d1 = START - timedelta(days=1), END + timedelta(days=1)
    q = urllib.parse.urlencode({'station': sid, 'data': ['wxcodes', 'p01i', 'metar'], 'tz': 'Etc/UTC',
                                'format': 'onlycomma', 'missing': 'M', 'trace': '0.0001', 'report_type': [3, 4],
                                'year1': d0.year, 'month1': d0.month, 'day1': d0.day,
                                'year2': d1.year, 'month2': d1.month, 'day2': d1.day}, doseq=True)
    return f'https://mesonet.agron.iastate.edu/cgi-bin/request/asos.py?{q}'


def metar_reports(sid):
    bt2.CACHE = BT3_CACHE
    bt2.UA = UA
    txt = bt2.get(bt3_url(sid)).decode()          # cached by backtest #3; downloads (slowly) only if missing
    out = []
    for r in csv.DictReader(io.StringIO(txt)):
        try:
            t = datetime.strptime(r['valid'], '%Y-%m-%d %H:%M').replace(tzinfo=timezone.utc)
        except (ValueError, KeyError):
            continue
        tm = int((t - T0).total_seconds() // 60)
        if tm < -24 * 60 or tm > (NH + 24) * 60:
            continue
        raw = r.get('metar') or ''
        cov, low, top, auto = parse_sky(raw)
        wx = r.get('wxcodes') or ''
        wx = '' if wx == 'M' else wx
        out.append([tm, metar_to_cat(wx, cov), cov, low, top, auto, wx])
    out.sort(key=lambda x: x[0])
    return out


# ------------------------------------------------------------------ Open-Meteo with our own budget
_budget = []


class QuotaStop(Exception):
    pass


def om_get(url, weight):
    os.makedirs(CACHE, exist_ok=True)
    key = os.path.join(CACHE, hashlib.sha1(url.encode()).hexdigest() + '.gz')
    if os.path.exists(key):
        with gzip.open(key, 'rb') as f:
            return f.read()
    while True:
        now = time.time()
        minute = sum(w for t, w in _budget if now - t < 60)
        hour = sum(w for t, w in _budget if now - t < 3600)
        if minute + weight <= MIN_LIMIT and hour + weight <= HOUR_LIMIT:
            break
        time.sleep(10)
    _budget.append((time.time(), weight))
    for i in range(3):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers={'User-Agent': UA}), timeout=180) as r:
                b = r.read()
            j = json.loads(b)
            if j.get('error'):
                raise QuotaStop(j.get('reason'))
            with gzip.open(key, 'wb') as f:
                f.write(b)
            time.sleep(1.0)
            return b
        except urllib.error.HTTPError as e:
            body = e.read().decode(errors='replace')
            if e.code == 429 or 'limit' in body.lower():
                raise QuotaStop(f'HTTP {e.code}: {body[:200]}')
            print(f'  retry {i + 1}: HTTP {e.code} {body[:200]}', file=sys.stderr)
        except QuotaStop:
            raise
        except Exception as e:
            print(f'  retry {i + 1}: {e}', file=sys.stderr)
        time.sleep(30 * (i + 1))
    raise RuntimeError(f'failed: {url}')


def om(meta, names, models):
    weight = len(names) * len(models) / 10 * (DAYS + 3) / 14
    q = urllib.parse.urlencode({'latitude': f"{meta['lat']:.4f}", 'longitude': f"{meta['lon']:.4f}",
                                'elevation': meta['elev'], 'start_date': START.isoformat(), 'end_date': END.isoformat(),
                                'hourly': ','.join(names), 'models': ','.join(models), 'timezone': 'GMT'})
    j = json.loads(om_get(f'https://previous-runs-api.open-meteo.com/v1/forecast?{q}', weight))
    if 'hourly' not in j:
        raise RuntimeError(j.get('reason', 'no hourly'))
    times = j['hourly']['time']
    assert len(times) == NH and times[0] == START.isoformat() + 'T00:00', (len(times), times[0])
    out = {}
    for n in names:
        for m in models:
            vals = j['hourly'].get(f'{n}_{m}')
            if vals and any(v is not None for v in vals):
                out.setdefault(n, {})[m] = vals
    return out, weight


def main():
    B = json.load(gzip.open(os.path.join(ROOT, 'debug', 'bt2-data.json.gz'), 'rt', encoding='utf-8'))
    keep = ('id', 'net', 'region', 'cont', 'lat', 'lon', 'elev', 'role', 'of')
    stations = {sid: {k: s[k] for k in keep if k in s} for sid, s in B['stations'].items()}
    print(f'window {START} .. {END}; {len(stations)} airports from backtest #2', flush=True)
    for sid, s in sorted(stations.items()):
        s['rep'] = metar_reports(sid)
    print('METARs parsed', flush=True)
    spent = 0.0
    try:
        for sid, s in sorted(stations.items()):                 # pass 1: day 0, every airport
            s['d0'], w = om(s, D0_VARS, MODELS)
            spent += w
        print(f'day 0 done ({spent:.0f} weighted calls this run)', flush=True)
        for sid, s in sorted(stations.items()):                 # pass 2: leads, anchors and neighbours
            if s['role'] not in ('anchor', 'neighbour'):
                continue
            cc, w1 = om(s, [f'cloud_cover_previous_day{L}' for L in LEADS], MODELS)
            wc, w2 = om(s, [f'weather_code_previous_day{L}' for L in LEADS], ['icon_seamless'])
            s['lead'] = {'cc': {str(L): cc.get(f'cloud_cover_previous_day{L}', {}) for L in LEADS},
                         'wc_icon': {str(L): (wc.get(f'weather_code_previous_day{L}', {}) or {}).get('icon_seamless')
                                     for L in LEADS}}
            spent += w1 + w2
            print(f'  {sid:5s} leads ok ({spent:.0f})', flush=True)
    except QuotaStop as e:
        print(f'STOPPED: Open-Meteo says {e}. Cached so far is kept; run again later.', flush=True)
        sys.exit(2)
    with gzip.open(OUT, 'wt', encoding='utf-8') as f:
        json.dump({'start': START.isoformat(), 'days': DAYS, 'models': MODELS, 'leads': LEADS, 'stations': stations}, f)
    print('wrote', OUT, len(stations), 'stations', flush=True)


if __name__ == '__main__':
    main()
