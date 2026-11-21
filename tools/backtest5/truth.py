#!/usr/bin/env python3
"""Backtest #5, truth: rebuild hourly precipitation truth from the cached IEM ASOS CSVs.

Pre-registered rules (copied from tools/backtest5/PREREG.md, section "Truth"):

  Hourly (bt3 section 2): 'wet' (main), 'inst', 'notrace' (gate sensitivity truths). Diagnostic truth
  'nodz': as 'wet' but an hour whose only precipitation evidence is drizzle (every precipitation token
  present or RE is DZ / FZDZ / REDZ, and no measurable p01i >= 0.01 in) counts as dry.

The bt3 rules themselves (tools/backtest3/fetch.py metar_precip(), docstring):
  * the hour ending at t covers reports in (t - 55 min, t + 5 min];
  * WET if any report in the window has a present-weather precipitation group (DZ RA SN SG PL GR GS UP,
    any intensity/descriptor), or a recent-weather RE.. group with precipitation, or p01i > 0
    (IEM writes a trace as 0.0001 in, which counts as wet);
  * DRY if there is at least one report and none of the above; MISSING if there is no report;
  * VC.., TS without precipitation, BLSN/DRSN and IC are not wet; p01i = M is ignored;
  * 'inst' = present weather of the report nearest the hour; 'notrace' = main rule but p01i has to be
    measurable (bt3's threshold 0.001 in) to make the hour wet.

Additional per-hour flags required by backtest #5:
  dz  wet and every precipitation token (wet present-weather tokens and RE groups) is drizzle
      (DZ, -DZ, +DZ, FZDZ, REDZ ...), and no p01i >= 0.01 in;
  tr  wet only because of a p01i trace (no wet present token, no wet RE group, p01i > 0 and < 0.01 in);
  re  wet only because of an RE group (no wet present token, no p01i > 0);
  lt  wet and every wet present-weather token has '-' intensity (and there is at least one);
  ty  0 dry, 1 drizzle only (as dz), 2 other precipitation (for wet hours not dz), -1 missing.

Nothing is downloaded: bt3fetch.bt2.get is replaced by a cache-only reader with the same sha1 key.
Output: debug/bt5-truth.json.gz. Stops if wet/inst/notrace differ from bt3-data.json.gz in any hour.
"""
import gzip, hashlib, importlib.util, io, json, os, re, sys, time, urllib.parse
from datetime import datetime, timedelta, timezone

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(ROOT, 'debug', 'bt5-truth.json.gz')
CACHE = os.path.join(ROOT, 'debug', 'bt3-cache')
DATA3 = os.path.join(ROOT, 'debug', 'bt3-data.json.gz')

# import bt3's fetch.py the way bt3 does (it only defines functions at import time)
_spec = importlib.util.spec_from_file_location(
    'bt3fetch', os.path.join(os.path.dirname(HERE), 'backtest3', 'fetch.py'))
bt3fetch = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(bt3fetch)
bt3fetch.bt2.CACHE = CACHE                      # not used by the cache-only reader below


def cache_get(url, tries=5, om_weight=0.0):
    """Stand-in for bt2.get: read only the cache file with the same sha1 key, never the network."""
    key = os.path.join(CACHE, hashlib.sha1(url.encode()).hexdigest() + '.gz')
    if not os.path.exists(key):
        raise FileNotFoundError(f'not in cache: {key}  (url {url})')
    with gzip.open(key, 'rb') as f:
        return f.read()


bt3fetch.bt2.get = cache_get

START, END, DAYS, NH, T0 = bt3fetch.START, bt3fetch.END, bt3fetch.DAYS, bt3fetch.NH, bt3fetch.T0
PRECIP_TYPES = ('DZ', 'RA', 'SN', 'SG', 'PL', 'GR', 'GS', 'UP')
TYPE_RE = re.compile('|'.join(PRECIP_TYPES))
t0 = time.time()
log = lambda *a: print(f'[{time.time() - t0:6.1f}s]', *a, flush=True)


def metar_url(sid):
    """Exactly the URL of tools/backtest3/fetch.py metar_precip()."""
    d0, d1 = START - timedelta(days=1), END + timedelta(days=1)
    q = urllib.parse.urlencode({'station': sid, 'data': ['wxcodes', 'p01i', 'metar'], 'tz': 'Etc/UTC',
                                'format': 'onlycomma', 'missing': 'M', 'trace': '0.0001', 'report_type': [3, 4],
                                'year1': d0.year, 'month1': d0.month, 'day1': d0.day,
                                'year2': d1.year, 'month2': d1.month, 'day2': d1.day}, doseq=True)
    return f'https://mesonet.agron.iastate.edu/cgi-bin/request/asos.py?{q}'


def present_types(tok):
    """Precipitation types of one present-weather token, after intensity and one descriptor."""
    core = tok.strip().lstrip('+-')
    if core.startswith(('BL', 'DR')):
        return []
    for d in ('MI', 'PR', 'BC', 'SH', 'TS', 'FZ'):
        if core.startswith(d):
            core = core[2:]
            break
    return TYPE_RE.findall(core)


def parse(sid):
    """Parse one cached CSV. Returns (base, flags): base is bt3's wet/inst/notrace, flags adds dz/tr/re/lt/ty."""
    txt = cache_get(metar_url(sid)).decode()
    hours = {}                                  # hour index -> list of (off, present, recent, p, wet present tokens, RE tokens)
    nrep = 0
    for r in csv_rows(txt):
        try:
            t = datetime.strptime(r['valid'], '%Y-%m-%d %H:%M').replace(tzinfo=timezone.utc)
        except (ValueError, KeyError):
            continue
        nrep += 1
        wx = r.get('wxcodes') or ''
        toks = wx.split() if wx not in ('', 'M') else []
        present_toks = [x for x in toks if bt3fetch.wet_token(x)]
        present = bool(present_toks)
        body = (r.get('metar') or '').split(' RMK')[0]
        recent_toks = [x for x in body.split() if bt3fetch.RECENT.match(x)]
        recent = bool(recent_toks)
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
            hours.setdefault(i, []).append((off, present, recent, p, present_toks, recent_toks))
    base, flags = {}, {}
    for i, reps in hours.items():
        anyp = any(x[1] for x in reps)
        anyr = any(x[2] for x in reps)
        pos = [x[3] for x in reps if x[3] is not None]
        measurable = any(v >= 0.001 for v in pos)      # bt3's notrace threshold
        trace = any(v > 0 for v in pos)
        near = min(reps, key=lambda x: abs(x[0]))
        base[i] = {'wet': int(anyp or anyr or trace), 'notrace': int(anyp or anyr or measurable),
                   'inst': int(near[1])}

        # every precipitation token of the hour: wet present tokens + RE groups
        all_present = [x for rep in reps for x in rep[4]]
        all_recent = [x for rep in reps for x in rep[5]]
        ptoks = all_present + all_recent
        dz_tokens = []
        for x in all_present:
            ts = present_types(x)
            if ts:
                dz_tokens.append(all(t == 'DZ' for t in ts))
        for x in all_recent:
            m = bt3fetch.RECENT.match(x)
            if m:
                dz_tokens.append(m.group(2) == 'DZ')
        wet = base[i]['wet']
        no_measurable = not any(v >= 0.01 for v in pos)     # pre-registered 0.01 in
        dz = int(wet and bool(ptoks) and bool(dz_tokens) and all(dz_tokens) and no_measurable)
        tr = int(wet and not anyp and not anyr and any(0 < v < 0.01 for v in pos)
                 and not any(v >= 0.01 for v in pos))
        re_only = int(wet and not anyp and anyr and not any(v > 0 for v in pos))
        lt = int(bool(wet) and bool(all_present) and all(x.strip().startswith('-') for x in all_present))
        ty = -1 if not reps else (0 if not wet else (1 if dz else 2))
        flags[i] = {'wet': wet, 'inst': base[i]['inst'], 'notrace': base[i]['notrace'],
                    'dz': dz, 'tr': tr, 're': re_only, 'lt': lt, 'ty': ty}
    return base, flags, nrep


def csv_rows(txt):
    import csv
    return csv.DictReader(io.StringIO(txt))


def main():
    D = json.load(gzip.open(DATA3, 'rt', encoding='utf-8'))
    sids = sorted(D['stations'])
    log(f'window {START} .. {END}; {len(sids)} stations; cache {CACHE}')
    out = {}
    bad = 0
    for sid in sids:
        base, flags, nrep = parse(sid)
        # independent run of bt3's own function through the cache-only get (same URL, same rules)
        obs_bt3, nrep2 = bt3fetch.metar_precip(sid)
        if nrep != nrep2:
            log(f'  {sid}: report count differs {nrep} vs {nrep2}')
        # agreement check against the stored bt3 data
        stored = D['stations'][sid].get('obs') or {}
        nhr = nwet = ncmp = nok = 0
        diffs = []
        for h in range(NH):
            b = stored.get(str(h))
            p = base.get(h)
            ncmp += 1
            if b is None:
                if p is not None:
                    diffs.append((h, 'ours has a report', p, None))
                continue
            nhr += 1
            nwet += int(b['wet'])
            if p is None:
                diffs.append((h, 'ours missing', None, b))
                continue
            if all(int(p[k]) == int(b[k]) for k in ('wet', 'inst', 'notrace')):
                nok += 1
            else:
                diffs.append((h, 'value', p, b))
        # compare our base with a fresh call of bt3's metar_precip too
        for h in range(NH):
            p, q = base.get(h), obs_bt3.get(h)
            if (p is None) != (q is None) or (p is not None and any(p[k] != q[k] for k in ('wet', 'inst', 'notrace'))):
                diffs.append((h, 'bt3 re-run differs', p, q))
        ok = (not diffs)
        share = nwet / max(nhr, 1)
        log(f'  {sid:5s} {D["stations"][sid]["cont"]} reports {nrep:5d}  hours with data {nhr / NH:5.1%}  '
            f'wet {share:5.1%}  agreement {nok / max(nhr, 1):6.2%}  {"OK" if ok else "MISMATCH"}')
        if not ok:
            bad += 1
            for d in diffs[:15]:
                log(f'      differing hour {d}')
        arr = {k: [flags.get(h, {}).get(k, -1) for h in range(NH)]
               for k in ('wet', 'inst', 'notrace', 'dz', 'tr', 're', 'lt', 'ty')}
        out[sid] = arr
    if bad:
        log(f'STOP: {bad} stations differ from bt3-data.json.gz')
        sys.exit(1)
    payload = {'start': START.isoformat(), 'days': DAYS,
               'stations': {sid: out[sid] for sid in sids}}
    with gzip.open(OUT, 'wt', encoding='utf-8') as f:
        json.dump(payload, f, separators=(',', ':'))
    log(f'wrote {OUT} ({len(out)} stations, T={NH})')


if __name__ == '__main__':
    main()
