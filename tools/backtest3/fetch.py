#!/usr/bin/env python3
"""Backtest #3, step 1: precipitation truth and past precipitation forecasts at the backtest #2 airports.

Sites: the 89 airports chosen by rule in backtest #2 (tools/backtest2/fetch.py -> debug/bt2-data.json.gz; run that
first). Same window: 2026-08-22 .. 2026-11-19 (90 days).

Truth (IEM ASOS archive, every routine and special report, raw METAR + wxcodes + p01i). For the Open-Meteo hour
ending at t (an hourly "precipitation" value is the total over (t-1h, t]):
  * the hour is WET if any report with valid time in (t-55 min, t+5 min] has
      - a present-weather group with precipitation: DZ RA SN SG PL GR GS UP, with any intensity (- +) and any
        descriptor (SH TS FZ), e.g. -RA, SHRA, TSRA, FZDZ, +SN, SHGS; or
      - a recent-weather group RE.. with precipitation (RERA, RESHRA, RETSRA ...: it fell since the previous routine
        report and stopped before this one); or
      - p01i > 0 (US/Canadian 1-hour precipitation; IEM writes a trace as 0.0001 in, which counts as wet);
  * DRY if it has at least one report in the window and none of the above;
  * MISSING if there is no report in the window.
  Edge cases: VC.. (in the vicinity, 8-16 km away) is not wet; TS without a precipitation code is not wet (thunder
  heard); BLSN / DRSN (snow lifted by wind) are not wet; IC (ice crystals) is not wet (no measurable amount);
  p01i = M (missing, the normal case outside North America) is ignored.
  Two variants are stored for sensitivity checks: 'inst' = only the report nearest the hour (present weather at
  that moment, no RE, no p01i) and 'notrace' = main rule but a p01i trace alone does not make the hour wet.

Forecasts (Open-Meteo Previous Runs API, at the airport): hourly precipitation issued 0..6 days ahead
(precipitation, precipitation_previous_day1..6) and precipitation_probability (only the "day 0" stitched series
exists: precipitation_probability_previous_dayN is null for every model, and neither the Single Runs API nor the
Ensemble API keeps past ensemble runs - checked 2026-11-20, see docs/backtest-3.md section 1).
Everything is cached in debug/bt3-cache/; output: debug/bt3-data.json.gz.
"""
import csv, gzip, importlib.util, io, json, os, re, sys, urllib.parse
from datetime import datetime, timedelta, timezone

HERE = os.path.dirname(os.path.abspath(__file__))
_spec = importlib.util.spec_from_file_location('bt2fetch', os.path.join(os.path.dirname(HERE), 'backtest2', 'fetch.py'))
bt2 = importlib.util.module_from_spec(_spec)          # reuse backtest #2's cached downloader and helpers
_spec.loader.exec_module(bt2)

ROOT = bt2.ROOT
bt2.CACHE = os.path.join(ROOT, 'debug', 'bt3-cache')
bt2.UA = 'glass-weather-backtest/0.3 (research)'
OUT = os.path.join(ROOT, 'debug', 'bt3-data.json.gz')
START, END, DAYS, NH, T0 = bt2.START, bt2.END, bt2.DAYS, bt2.NH, bt2.T0

MODELS = ['ecmwf_ifs', 'gfs_seamless', 'icon_seamless', 'jma_seamless', 'ukmo_seamless', 'meteofrance_seamless',
          'gem_seamless', 'cma_grapes_global']
LEADS = [0, 1, 2, 3, 4, 5, 6]

PRECIP = re.compile(r'(DZ|RA|SN|SG|PL|GR|GS|UP)')
RECENT = re.compile(r'^RE(SH|TS|FZ)?(DZ|RA|SN|SG|PL|GR|GS|UP)')


def wet_token(tok):
    """One present-weather group -> precipitation at the station?"""
    tok = tok.strip()
    if not tok or tok.startswith('VC') or tok in ('M', 'NSW'):
        return False
    core = tok.lstrip('+-')
    if core.startswith(('BL', 'DR')):                  # blowing / drifting snow, dust, sand: lifted, not falling
        return False
    for d in ('MI', 'PR', 'BC', 'SH', 'TS', 'FZ'):
        if core.startswith(d):
            core = core[2:]
            break
    return bool(PRECIP.search(core))


def recent_wet(raw):
    body = raw.split(' RMK')[0]
    return any(RECENT.match(t) for t in body.split())


def metar_precip(sid):
    """{hour index: {'wet','inst','notrace'}} (1/0) and the number of reports used."""
    d0, d1 = START - timedelta(days=1), END + timedelta(days=1)
    q = urllib.parse.urlencode({'station': sid, 'data': ['wxcodes', 'p01i', 'metar'], 'tz': 'Etc/UTC',
                                'format': 'onlycomma', 'missing': 'M', 'trace': '0.0001', 'report_type': [3, 4],
                                'year1': d0.year, 'month1': d0.month, 'day1': d0.day,
                                'year2': d1.year, 'month2': d1.month, 'day2': d1.day}, doseq=True)
    txt = bt2.get(f'https://mesonet.agron.iastate.edu/cgi-bin/request/asos.py?{q}').decode()
    hours = {}                                         # hour index -> list of (offset_min, present, recent, p01i)
    nrep = 0
    for r in csv.DictReader(io.StringIO(txt)):
        try:
            t = datetime.strptime(r['valid'], '%Y-%m-%d %H:%M').replace(tzinfo=timezone.utc)
        except (ValueError, KeyError):
            continue
        nrep += 1
        wx = r.get('wxcodes') or ''
        present = any(wet_token(x) for x in wx.split()) if wx not in ('', 'M') else False
        recent = recent_wet(r.get('metar') or '')
        p = r.get('p01i')
        try:
            p = float(p) if p not in (None, '', 'M') else None
        except ValueError:
            p = None
        # the hour ending at t covers reports in (t-55 min, t+5 min]
        end = (t + timedelta(minutes=55)).replace(minute=0, second=0)
        off = (t - end).total_seconds() / 60          # -55 < off <= +5
        i = int((end - T0).total_seconds() // 3600)
        if 0 <= i < NH:
            hours.setdefault(i, []).append((off, present, recent, p))
    out = {}
    for i, reps in hours.items():
        anyp = any(x[1] for x in reps); anyr = any(x[2] for x in reps)
        pos = [x[3] for x in reps if x[3] is not None]
        measurable = any(v >= 0.001 for v in pos); trace = any(v > 0 for v in pos)
        near = min(reps, key=lambda x: abs(x[0]))
        out[i] = {'wet': int(anyp or anyr or trace), 'notrace': int(anyp or anyr or measurable), 'inst': int(near[1])}
    return out, nrep


def forecasts(meta):
    names = [('p', L, 'precipitation' + (f'_previous_day{L}' if L else '')) for L in LEADS] + \
            [('pop', 0, 'precipitation_probability')]
    weight = len(names) * len(MODELS) / 10 * (DAYS + 3) / 14
    q = urllib.parse.urlencode({'latitude': f"{meta['lat']:.4f}", 'longitude': f"{meta['lon']:.4f}",
                                'elevation': meta['elev'], 'start_date': START.isoformat(), 'end_date': END.isoformat(),
                                'hourly': ','.join(n for _, _, n in names), 'models': ','.join(MODELS),
                                'timezone': 'GMT'})
    j = json.loads(bt2.get(f'https://previous-runs-api.open-meteo.com/v1/forecast?{q}', om_weight=weight))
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


def main():
    src = os.path.join(ROOT, 'debug', 'bt2-data.json.gz')
    if not os.path.exists(src):
        sys.exit('run tools/backtest2/fetch.py first (it chooses the airports)')
    B = json.load(gzip.open(src, 'rt', encoding='utf-8'))
    keep = ('id', 'net', 'region', 'cont', 'lat', 'lon', 'elev', 'role', 'of')
    stations = {sid: {k: s[k] for k in keep if k in s} for sid, s in B['stations'].items()}
    print(f'window {START} .. {END}; {len(stations)} airports from backtest #2')
    for sid, s in sorted(stations.items()):
        try:
            obs, nrep = metar_precip(sid)
        except Exception as e:
            print(f'  {sid}: metar failed: {e}')
            s['obs'] = None
            continue
        wet = sum(v['wet'] for v in obs.values())
        print(f'  {sid:5s} {s["cont"]} reports {nrep:5d}  hours with data {len(obs) / NH:5.1%}  wet {wet / max(len(obs), 1):5.1%}')
        s['obs'] = {str(k): v for k, v in obs.items()}
    for sid, s in sorted(stations.items()):
        try:
            s['fc'] = forecasts(s)
        except Exception as e:
            print(f'  {sid}: forecasts failed: {e}')
            s['fc'] = None
    stations = {k: v for k, v in stations.items() if v.get('fc') and v.get('obs')}
    with gzip.open(OUT, 'wt', encoding='utf-8') as f:
        json.dump({'start': START.isoformat(), 'days': DAYS, 'models': MODELS, 'leads': LEADS, 'stations': stations}, f)
    print('wrote', OUT, len(stations), 'stations')


if __name__ == '__main__':
    main()
