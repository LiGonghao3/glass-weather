# Backtest: do hand-written weights beat equal weights / data-driven weights?
# Truth = airport METAR (IEM archive). Forecasts = Open-Meteo Previous Runs API at the airport point.
import json, time, urllib.request, datetime as dt, math, sys, os

OUT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'debug'); os.makedirs(OUT, exist_ok=True)
DAYS = 90
MODELS = ['ecmwf_ifs025', 'gfs_seamless', 'icon_seamless', 'jma_seamless', 'cma_grapes_global']
HAND = {'ecmwf_ifs025': 1.3, 'gfs_seamless': 0.6, 'icon_seamless': 0.8, 'jma_seamless': 0.7, 'cma_grapes_global': 1.5}
LEADS = [('d0', ''), ('d1', '_previous_day1'), ('d2', '_previous_day2'), ('d4', '_previous_day4')]
SITES = [('VMMC', 'Macau airport (south China coast)'), ('ZWWW', 'Urumqi airport (arid north-west)')]

def get(url):
    req = urllib.request.Request(url, headers={'User-Agent': 'glass-weather-backtest/0.1'})
    with urllib.request.urlopen(req, timeout=60) as r: return r.read().decode()

def metar(st):
    end = dt.date.today(); start = end - dt.timedelta(days=DAYS + 2)
    url = (f'https://mesonet.agron.iastate.edu/cgi-bin/request/asos.py?station={st}&data=tmpc'
           f'&year1={start.year}&month1={start.month}&day1={start.day}&year2={end.year}&month2={end.month}&day2={end.day}'
           f'&tz=Etc/UTC&format=onlycomma&latlon=yes&missing=M&report_type=3')
    for i in range(5):
        txt = get(url)
        if txt.startswith('station'): break
        time.sleep(8)
    obs, lat, lon = {}, None, None
    for line in txt.splitlines()[1:]:
        p = line.split(',')
        if len(p) < 5 or p[4] == 'M': continue
        t = p[1]
        if not t.endswith(':00'): continue          # on-the-hour routine reports only
        obs[t.replace(' ', 'T')] = float(p[4]); lon, lat = float(p[2]), float(p[3])
    return obs, lat, lon

def forecasts(lat, lon):
    vars_ = ','.join(f'temperature_2m{s}' for _, s in LEADS)
    url = (f'https://previous-runs-api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&hourly={vars_}'
           f'&models={",".join(MODELS)}&past_days={DAYS}&forecast_days=1&timezone=GMT')
    h = json.loads(get(url))['hourly']
    return h['time'], h

def wmean(vals, w):
    num = sum(w[m] * v for m, v in vals.items()); den = sum(w[m] for m in vals)
    return num / den if den else None

def run(st, label):
    obs, lat, lon = metar(st)
    times, H = forecasts(lat, lon)
    res = {}
    for lead, suf in LEADS:
        delay = {'d0': 1, 'd1': 2, 'd2': 3, 'd4': 5}[lead] * 24      # hours until errors for this lead are known
        rows = []
        for i, t in enumerate(times):
            if t not in obs: continue
            f = {m: H.get(f'temperature_2m{suf}_{m}', [None] * len(times))[i] for m in MODELS}
            if any(v is None for v in f.values()): continue
            rows.append((t, f, obs[t]))
        n = len(rows); half = n // 2
        # online stats per model: EWMA of error (bias) and |error| (MAE), as NOAA NBM does ("decaying average")
        a = 0.02    # ~ 50-sample memory (about 2 days of hourly samples... per hour-of-day we use all hours)
        bias = {m: 0.0 for m in MODELS}; mae = {m: 1.5 for m in MODELS}; hist = []
        for t, f, y in rows:
            hist.append((dict(bias), dict(mae)))
            for m in MODELS:
                e = f[m] - y
                bias[m] = (1 - a) * bias[m] + a * e
                mae[m] = (1 - a) * mae[m] + a * abs(e - bias[m])
        scores = {k: [] for k in ['equal', 'hand', 'invMAE', 'bc+equal', 'bc+invMAE', 'bc+invMAE(shrunk)'] + MODELS}
        for j, (t, f, y) in enumerate(rows):
            if j < half: continue                       # evaluate on second half only (first half = warm-up)
            k = j - delay
            if k < 0: continue
            b, s = hist[k]                              # stats known at forecast issue time
            for m in MODELS: scores[m].append(abs(f[m] - y))
            eq = {m: 1 for m in MODELS}
            scores['equal'].append(abs(wmean(f, eq) - y))
            scores['hand'].append(abs(wmean(f, HAND) - y))
            fc = {m: f[m] - b[m] for m in MODELS}
            inv = {m: 1 / max(s[m], 0.3) ** 2 for m in MODELS}
            raw_inv = {m: 1 / max(sum(abs(rows[q][1][m] - rows[q][2]) for q in range(max(0, k - 50), k + 1)) / min(51, k + 1), 0.3) ** 2 for m in MODELS}
            scores['invMAE'].append(abs(wmean(f, raw_inv) - y))
            scores['bc+equal'].append(abs(wmean(fc, eq) - y))
            scores['bc+invMAE'].append(abs(wmean(fc, inv) - y))
            tot = sum(inv.values()); shr = {m: 0.5 * inv[m] / tot + 0.5 / len(MODELS) for m in MODELS}
            scores['bc+invMAE(shrunk)'].append(abs(wmean(fc, shr) - y))
        res[lead] = {k: (sum(v) / len(v) if v else None) for k, v in scores.items()}
        res[lead]['_n'] = len(scores['equal'])
    return {'site': st, 'label': label, 'lat': lat, 'lon': lon, 'nObs': len(obs), 'res': res}

out = []
for st, label in SITES:
    out.append(run(st, label)); time.sleep(10)
json.dump(out, open(os.path.join(OUT, 'backtest.json'), 'w'), indent=1)
for r in out:
    print(f"\n== {r['site']} {r['label']}  obs={r['nObs']}")
    keys = ['equal', 'hand', 'invMAE', 'bc+equal', 'bc+invMAE', 'bc+invMAE(shrunk)'] + MODELS
    print('method'.ljust(20) + ''.join(l.rjust(8) for l, _ in LEADS))
    for k in keys:
        print(k.ljust(20) + ''.join(f"{r['res'][l][k]:8.2f}" if r['res'][l][k] is not None else '     n/a' for l, _ in LEADS))
    print('n'.ljust(20) + ''.join(f"{r['res'][l]['_n']:8d}" for l, _ in LEADS))
