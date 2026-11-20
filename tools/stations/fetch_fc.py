#!/usr/bin/env python3
"""Step 5: Open-Meteo Previous Runs forecasts at the stations chosen by select.py (.cache/selection.json).

Same source and conventions as tools/backtest2/fetch.py: forecasts at the station's coordinates and height, models
issued 0/1/2 days ahead (d4 left out to stay inside the free daily quota). GRAPES is left out (the engine no longer uses it, docs/backtest-2.md question 5) and so is
d6 (not corrected by the engine). Responses are cached per station; the run stops cleanly when Open-Meteo answers
with a daily/hourly limit and can simply be started again later.
Output: .cache/fc/<station>.json.gz  {var: {lead: {model: [values per hour of the window]}}}
"""
import gzip, json, os, sys, time, urllib.error, urllib.parse, urllib.request
from datetime import date

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from common import CACHE, UA  # noqa: E402

START, END = date(2026, 8, 22), date(2026, 11, 15)     # analysis window (GHCNh is complete to ~11-16)
MODELS = ['ecmwf_ifs', 'gfs_seamless', 'icon_seamless', 'jma_seamless', 'ukmo_seamless', 'meteofrance_seamless',
          'gem_seamless']
LEADS = [0, 1, 2]
OUT = os.path.join(CACHE, 'fc')
_budget = []


def weight():
    return len(LEADS) * len(MODELS) / 10 * ((END - START).days + 1) / 14


def fetch(st):
    path = os.path.join(OUT, st['id'] + '.json.gz')
    if os.path.exists(path):
        return 'cached'
    names = [('t', L, 'temperature_2m' + (f'_previous_day{L}' if L else '')) for L in LEADS]
    q = urllib.parse.urlencode({'latitude': f"{st['lat']:.4f}", 'longitude': f"{st['lon']:.4f}",
                                'elevation': st['elev'], 'start_date': START.isoformat(), 'end_date': END.isoformat(),
                                'hourly': ','.join(n for _, _, n in names), 'models': ','.join(MODELS),
                                'timezone': 'GMT'})
    url = f'https://previous-runs-api.open-meteo.com/v1/forecast?{q}'
    w = weight()
    while True:
        now = time.time()
        if sum(x for t, x in _budget if now - t < 60) + w < 400 and sum(x for t, x in _budget if now - t < 3600) + w < 4000:
            break
        time.sleep(5)
    _budget.append((time.time(), w))
    for i in range(4):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers={'User-Agent': UA}), timeout=180) as r:
                j = json.loads(r.read())
            break
        except urllib.error.HTTPError as e:
            body = e.read().decode(errors='replace')
            if e.code == 429 or 'limit' in body.lower():
                return 'LIMIT ' + body[:200]
            if i == 3:
                return f'error {e.code} {body[:200]}'
        except Exception as e:
            if i == 3:
                return f'error {e}'
        time.sleep(20 * (i + 1))
    out = {}
    for k, L, n in names:
        for m in MODELS:
            v = j['hourly'].get(f'{n}_{m}')
            if v and any(x is not None for x in v):
                out.setdefault(k, {}).setdefault(str(L), {})[m] = v
    with gzip.open(path, 'wt', encoding='utf-8') as f:
        json.dump({'start': START.isoformat(), 'times': len(j['hourly']['time']), 'fc': out}, f)
    time.sleep(0.5)
    return 'ok'


def main():
    os.makedirs(OUT, exist_ok=True)
    sel = json.load(open(os.path.join(CACHE, 'selection.json')))
    sts = sel['stations']
    todo = [s for s in sts.values() if not os.path.exists(os.path.join(OUT, s['id'] + '.json.gz'))]
    print(f'{len(sts)} stations, {len(todo)} to fetch, weight {weight():.1f} each = {weight() * len(todo):.0f}', flush=True)
    for n, s in enumerate(todo, 1):
        r = fetch(s)
        if r.startswith('LIMIT'):
            print('stopped by the Open-Meteo limit after', n - 1, 'stations:', r, flush=True)
            sys.exit(2)
        if r != 'ok':
            print(s['id'], r, flush=True)
        if n % 20 == 0:
            print(f'{n}/{len(todo)}', flush=True)
    print('done', flush=True)


if __name__ == '__main__':
    main()
