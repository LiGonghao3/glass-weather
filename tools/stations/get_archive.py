#!/usr/bin/env python3
"""Download a large file with N parallel HTTP range requests (resumable), e.g. the GHCNh 2026 archive tar.

Usage: python tools/stations/get_archive.py <url> <out> [streams]
Byte ranges are tracked in <out>.manifest.json as segments [start, end, file]. On a restart, every unfinished
segment keeps what it already has and its remainder is split again so that `streams` connections run in parallel
(servers that throttle per connection then go faster). When all segments are complete they are joined in order.
"""
import json, os, sys, threading, time, urllib.request

UA = 'glass-weather-research/0.1 (station density study)'


def size_of(url):
    req = urllib.request.Request(url, method='HEAD', headers={'User-Agent': UA})
    with urllib.request.urlopen(req, timeout=60) as r:
        return int(r.headers['Content-Length'])


def fetch(url, seg, status, k):
    lo, hi, path = seg
    while True:
        have = os.path.getsize(path) if os.path.exists(path) else 0
        if lo + have > hi:
            status[k] = 'done'
            return
        try:
            req = urllib.request.Request(url, headers={'User-Agent': UA, 'Range': f'bytes={lo + have}-{hi}'})
            with urllib.request.urlopen(req, timeout=120) as r, open(path, 'ab') as f:
                while True:
                    b = r.read(1 << 20)
                    if not b:
                        break
                    f.write(b)
        except Exception as e:
            status[k] = f'retry {e}'
            time.sleep(10)


def plan(out, total, streams):
    man = out + '.manifest.json'
    if os.path.exists(man):
        segs = json.load(open(man))
    else:       # adopt part files of an older 8-way run if present
        step = -(-total // 8)
        segs = [[k * step, min(total, (k + 1) * step) - 1, f'{out}.part{k}'] for k in range(8)] \
            if os.path.exists(f'{out}.part0') else [[0, total - 1, f'{out}.seg0']]
    done, todo = [], []
    for lo, hi, path in segs:
        have = os.path.getsize(path) if os.path.exists(path) else 0
        if lo + have > hi:
            done.append([lo, hi, path])
        else:
            if have:
                done.append([lo, lo + have - 1, path])      # freeze what is there
            todo.append([lo + have, hi])
    left = sum(hi - lo + 1 for lo, hi in todo)
    chunk = max(1, -(-left // streams))
    new = []
    n = 0
    for lo, hi in todo:
        a = lo
        while a <= hi:
            b = min(hi, a + chunk - 1)
            new.append([a, b, f'{out}.s{int(time.time())}_{n}']); n += 1
            a = b + 1
    segs = sorted(done + new)
    json.dump(segs, open(man, 'w'))
    return segs, new


def main():
    url, out = sys.argv[1], sys.argv[2]
    streams = int(sys.argv[3]) if len(sys.argv) > 3 else 8
    total = size_of(url)
    segs, new = plan(out, total, streams)
    status = {}
    th = [threading.Thread(target=fetch, args=(url, s, status, k), daemon=True) for k, s in enumerate(new)]
    for t in th:
        t.start()
    t0 = time.time()
    got0 = sum(os.path.getsize(p) for _, _, p in segs if os.path.exists(p))
    while any(t.is_alive() for t in th):
        time.sleep(30)
        got = sum(os.path.getsize(p) for _, _, p in segs if os.path.exists(p))
        print(f'{got / 1e6:.0f} / {total / 1e6:.0f} MB  {(got - got0) / 1e6 / (time.time() - t0):.1f} MB/s', flush=True)
    pos = 0
    with open(out, 'wb') as f:
        for lo, hi, p in segs:
            assert lo == pos, (lo, pos)
            with open(p, 'rb') as g:
                g.seek(0)
                left = hi - lo + 1
                while left:
                    b = g.read(min(left, 1 << 24))
                    if not b:
                        raise RuntimeError(f'short segment {p}')
                    f.write(b); left -= len(b)
            pos = hi + 1
    assert os.path.getsize(out) == total, (os.path.getsize(out), total)
    for p in {p for _, _, p in segs}:
        os.remove(p)
    os.remove(out + '.manifest.json')
    print('done', out, total, flush=True)


if __name__ == '__main__':
    main()
