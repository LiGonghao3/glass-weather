"""The pictures in the README, in Chinese and English:  python design/tools/readme-shots.py [stills] [keys] [films]
(needs Pillow, numpy and a Release build of native/GlassWeather.sln and native/tools/settings-shot)

The card never appears in ordinary screenshots, so these come from the widget's own offscreen mode: the real glass shader
and card over wallpapers drawn here (own work, nobody's photo or desktop). The weather is made up; the sources listed for
each city are the ones the engine really uses there. The settings page comes from native/tools/settings-shot.

Writes design/images/card-<city>.<lang>.png, settings-sources.<lang>.png, settings-keys.<lang>.png and three looping animated
WebPs: glass-live (balloons drifting behind the card), glass-jelly (dragging) and glass-unfold (opening, closing). Their frames
come from the widget's --film mode, so the wobble is the real spring physics at a fixed pace.
"""
import json, math, subprocess, sys, tempfile
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
from pathlib import Path
import numpy as np
from PIL import Image, ImageDraw, ImageFilter

ROOT = Path(__file__).resolve().parents[2]
WIDGET = ROOT / 'native/src/GlassWeather.Widget/bin/Release/net10.0-windows/GlassWeather.Widget.exe'
SETTINGS = ROOT / 'native/tools/settings-shot/bin/Release/net10.0-windows/SettingsShot.exe'
IMAGES = ROOT / 'design/images'
W, H = 1760, 1400
COMPACT, EXPANDED = (60, 60), (908, 60)          # top-left of the two card windows (792 px wide at 200 %)
LANGS = {'zh': 'zh-Hans', 'en': 'en'}
METRIC = dict(temp='c', wind='kmh', pressure='hpa', clock='24')

# ---- wallpapers -----------------------------------------------------------------------------------------------------
SCENES = {
    'bangkok': dict(sky=[(24, 30, 72), (88, 62, 128), (226, 118, 112), (255, 190, 120)], sun=(560, 760, 92, (255, 236, 196)),
                    far=(150, 92, 134), near=(22, 20, 48), stars=170),
    'losangeles': dict(sky=[(30, 98, 186), (76, 152, 220), (156, 206, 236), (246, 232, 206)], sun=(640, 660, 76, (255, 252, 230)),
                       far=(196, 176, 158), near=(92, 58, 44)),
    'stuttgart': dict(sky=[(52, 72, 112), (92, 116, 156), (146, 166, 194), (190, 204, 220)], sun=(420, 640, 70, (232, 238, 246)),
                      far=(150, 170, 196), near=(28, 46, 66), trees=True, snow=420),
}


def ridge(rng, base, height, rough):
    """Midpoint-displacement skyline."""
    pts = np.array([0.0, rng.uniform(-.4, .4), 0.0])
    amp = 1.0
    while len(pts) < W + 1:
        mid = (pts[:-1] + pts[1:]) / 2 + rng.uniform(-1, 1, len(pts) - 1) * amp * .5
        out = np.empty(len(pts) + len(mid)); out[0::2] = pts; out[1::2] = mid
        pts, amp = out, amp * rough
    return base - height * np.interp(np.linspace(0, len(pts) - 1, W + 1), range(len(pts)), pts)


def wallpaper(sky, sun, far, near, stars=0, trees=False, snow=0):
    rng = np.random.default_rng(7)
    y = np.linspace(0, len(sky) - 1, H)
    rows = np.stack([np.interp(y, range(len(sky)), [c[i] for c in sky]) for i in range(3)], 1)
    yy, xx = np.mgrid[0:H, 0:W]
    sx, sy, r, color = sun
    glow = np.exp(-np.hypot(xx - sx, yy - sy) / 330)[..., None] * .6
    px = rows[:, None, :] * (1 - glow) + np.array(color) * glow
    img = Image.fromarray(px.clip(0, 255).astype('uint8'))
    d = ImageDraw.Draw(img)

    def dots(n, bottom, small, big, fill):
        for _ in range(n):
            x, y0, s = rng.uniform(0, W), rng.uniform(0, bottom), rng.uniform(small, big)
            d.ellipse((x - s, y0 - s, x + s, y0 + s), fill=fill)

    dots(stars, H * .42, .8, 2.4, (235, 230, 255))
    d.ellipse((sx - r, sy - r, sx + r, sy + r), fill=color)
    layers = 6
    for i in range(layers):
        t = i / (layers - 1)
        line = ridge(rng, H * (.60 + .37 * t), H * (.20 - .10 * t), .52)
        shade = tuple(int(f + (n - f) * t ** .8) for f, n in zip(far, near))
        d.polygon([(0, H)] + [(x, line[x]) for x in range(W + 1)] + [(W, H)], fill=shade)
        if trees and i >= 2:
            x = rng.uniform(0, 20)
            while x < W:
                tall = rng.uniform(26, 54) * (.6 + t)
                foot = line[int(x)] + 8
                for k in range(3):
                    top, half = foot - tall * (1 - k * .27), tall * (.13 + .07 * k)
                    d.polygon([(x, top), (x - half, top + tall * .42), (x + half, top + tall * .42)], fill=shade)
                x += rng.uniform(10, 46) * (.6 + t)
    dots(snow, H, 1.2, 4.2, (240, 245, 252))
    return img.filter(ImageFilter.GaussianBlur(.7))


# ---- demo weather ---------------------------------------------------------------------------------------------------
MODELS = {'om_ecmwf': 'ECMWF IFS', 'om_gfs': 'NOAA GFS / HRRR', 'om_icon': 'DWD ICON', 'om_jma': '日本气象厅 JMA',
          'om_ukmo': '英国气象局 UKMO', 'om_mf': '法国气象局 ARPEGE/AROME', 'om_gem': '加拿大环境部 GEM',
          'om_ch': '瑞士 MeteoSwiss ICON-CH', 'om_it': '意大利 ItaliaMeteo ICON-2I'}
GLOBAL = list(MODELS)[:7]
NWS = 'NWS Los Angeles/Oxnard CA'
CITIES = {
    'bangkok': dict(
        names={'zh-Hans': '曼谷', 'en': 'Bangkok'}, lat=13.75, lon=100.50, tz=7, now='2026-10-14T10:30', sun=('06:08', '17:58'),
        current=dict(temp=29, feels=35, humidity=84, pressure=1008, wind=11, windDeg=225, windScale=2, cat='thunder', uv=1, visibility=7),
        hours=[(29, 60, 'thunder'), (28, 80, 'thunder'), (27, 75, 'rain'), (27, 55, 'shower'), (26, 35, 'shower'), (26, 20, 'overcast'),
               (26, 10, 'partly')],
        days=[(33, 25, 80, 'thunder'), (32, 25, 70, 'thunder'), (31, 24, 65, 'rain'), (33, 25, 40, 'shower'), (34, 26, 20, 'partly'),
              (34, 26, 10, 'few'), (33, 25, 45, 'shower')],
        aqi=72, pm=(22, 41), models=GLOBAL, obs=[('metar', '机场实况（METAR）', 'VTBD', 19, 2, 21)], alerts=[]),
    'losangeles': dict(
        names={'zh-Hans': '洛杉矶', 'en': 'Los Angeles'}, lat=34.05, lon=-118.24, tz=-8, now='2026-11-09T19:12', sun=('06:21', '16:53'),
        current=dict(temp=24, feels=23, humidity=18, pressure=1016, wind=24, windDeg=45, windScale=4, cat='clear', uv=4, visibility=16),
        hours=[(24, 0, 'clear'), (25, 0, 'clear'), (26, 0, 'clear'), (27, 0, 'clear'), (26, 0, 'clear'), (24, 0, 'clear'), (21, 0, 'clear'),
               (19, 0, 'clear')],
        days=[(27, 14, 0, 'clear'), (26, 14, 0, 'clear'), (24, 13, 0, 'few'), (22, 13, 5, 'partly'), (20, 12, 35, 'shower'),
              (19, 11, 10, 'partly'), (21, 12, 0, 'clear')],
        aqi=48, pm=(9, 24), models=GLOBAL, obs=[('nws', '美国国家气象局 NWS', None, 0, 0, 0), ('metar', '机场实况（METAR）', 'KCQT', 4, -35, 25)],
        alerts=[dict(title='Wind Advisory', level='yellow', issuer=NWS, area='Los Angeles County Mountains', hours=11, language='en-US')]),
    'stuttgart': dict(
        names={'zh-Hans': '斯图加特', 'en': 'Stuttgart'}, lat=48.78, lon=9.18, tz=1, now='2026-12-05T09:40', sun=('08:02', '16:29'),
        current=dict(temp=-2, feels=-6, humidity=91, pressure=1004, wind=13, windDeg=315, windScale=3, cat='snow', uv=0, visibility=3),
        hours=[(-2, 90, 'snow'), (-2, 90, 'snow'), (-1, 85, 'snow'), (-1, 70, 'lightSnow'), (0, 60, 'lightSnow'), (0, 45, 'lightSnow'),
               (-1, 25, 'overcast'), (-2, 10, 'overcast')],
        days=[(0, -5, 90, 'snow'), (1, -4, 60, 'lightSnow'), (2, -3, 20, 'overcast'), (3, -4, 5, 'partly'), (4, -2, 10, 'partly'),
              (5, 0, 55, 'lightRain'), (6, 1, 65, 'rain')],
        aqi=31, pm=(7, 12), models=list(MODELS),
        obs=[('dwd', '德国气象局 DWD（Bright Sky）', 'Stuttgart (Schnarrenberg)', 6, 59, 16), ('metar', '机场实况（METAR）', 'EDDS', 11, 119, 20)],
        alerts=[dict(title='Official WARNING of SNOWFALL', level='yellow', issuer='DWD / Nationales Warnzentrum Offenbach',
                     area='polygonal event area', hours=8, language='en')]),
}
OFFSETS = [.6, -.9, .3, -.5, .8, .4, -.7, .5, -.5]           # what each model was corrected by, and its spread now
RAIN = [8, 14, 11, 9, 12, 10, 16, 7, 9]


def result(c, now):
    ms = lambda t: int(t.timestamp() * 1000)
    zone = timezone(timedelta(hours=c['tz']))
    midnight = now.astimezone(zone).replace(hour=0, minute=0, second=0, microsecond=0)
    at = lambda day, clock: midnight + timedelta(days=day, hours=int(clock[:2]), minutes=int(clock[3:]))
    light = lambda t: at((t.astimezone(zone).date() - midnight.date()).days, c['sun'][0]) <= t < at((t.astimezone(zone).date() - midnight.date()).days, c['sun'][1])
    hour0 = now.replace(minute=0)
    hours = c['hours'] + [(c['hours'][-1][0], 5, c['hours'][-1][2])] * (25 - len(c['hours']))
    share = 1 / (len(c['models']) + len(c['obs']))
    temp = c['current']['temp']
    sources = [dict(source=i, label=l, status='ok', ok=True, share=share, weight=1, temp=temp + .2,
                    **({} if st is None else {'obs': dict(station=st, distKm=km, dz=dz, ageMin=age)})) for i, l, st, km, dz, age in c['obs']]
    station = c['obs'][-1]
    sources += [dict(source=m, label=MODELS[m], status='ok', ok=True, share=share, weight=1, temp=temp + OFFSETS[-1 - k],
                     bias=dict(status='active', value=OFFSETS[k], station=station[2], distKm=station[3], pop=dict(status='active', value=RAIN[k])))
                for k, m in enumerate(c['models'])]
    return dict(
        tzOffset=c['tz'] * 3600, lat=c['lat'], lon=c['lon'], updatedAt=ms(now) - 120000, failed=False,
        current=dict(c['current'], n=len(sources), spread=.6, isDay=light(now)),
        hourly=[dict(t=ms(hour0 + timedelta(hours=i)), temp=t, pop=p, cat=k, isDay=light(hour0 + timedelta(hours=i))) for i, (t, p, k) in enumerate(hours)],
        daily=[dict(date=(midnight + timedelta(days=i)).strftime('%Y-%m-%d'), max=hi, min=lo, pop=p, cat=k, uv=c['current']['uv'],
                    sunrise=ms(at(i, c['sun'][0])), sunset=ms(at(i, c['sun'][1]))) for i, (hi, lo, p, k) in enumerate(c['days'])],
        minutely=None, sources=sources,
        air=dict(aqi=c['aqi'], standard='US', pm25=c['pm'][0], pm10=c['pm'][1], source='Open-Meteo (CAMS)'),
        alerts=[dict(id=f'demo-{i}', source='demo', sourceName='', title=a['title'], level=a['level'], event=a['title'], issuer=a['issuer'],
                     area=a['area'], language=a['language'], sent=ms(hour0 - timedelta(hours=2)),
                     expires=ms(hour0 + timedelta(hours=a['hours']))) for i, a in enumerate(c['alerts'])])


def profile(folder, city, lang):
    """A profile whose clock stands at the city's moment, with the city selected."""
    now = datetime.fromisoformat(CITIES[city]['now']).replace(tzinfo=timezone.utc)
    config = dict(
        schemaVersion=3, homeId=city, cityIndex=list(CITIES).index(city), layer='desktop', expanded=False, language=lang, refreshMinutes=15,
        trayHintShown=True, units=dict(temp='f', wind='mph', pressure='inhg', clock='12') if (city, lang) == ('losangeles', 'en') else METRIC,
        locations=[dict(id=k, name=c['names']['en'], names=c['names'], kind='search', lat=c['lat'], lon=c['lon']) for k, c in CITIES.items()])
    cache = {k: result(c, now) for k, c in CITIES.items()}
    folder.mkdir(parents=True)
    for file, content in (('preview.json', dict(now=int(now.timestamp() * 1000), config=config, cache=cache)), ('config.json', config),
                          ('weather-cache.json', cache)):
        (folder / file).write_text(json.dumps(content, ensure_ascii=False), 'utf-8')
    return folder


# ---- pictures -------------------------------------------------------------------------------------------------------
def card(tmp, city, short, img):
    where = profile(tmp / f'{city}-{short}', city, LANGS[short])
    img = img.copy()
    for at, file in ((COMPACT, 'compact.bmp'), (EXPANDED, 'expanded.bmp')):
        out = where / file[:-4]
        subprocess.run([str(WIDGET), '--preview', f'--profile={where}', f'--shot={out}', f'--lang={LANGS[short]}',
                        f'--backdrop={tmp / city}.bmp', f'--pos={at[0]},{at[1]}'], check=True, timeout=60)
        cut = (out / 'overflows.txt').read_text('utf-8').strip()
        if cut: print(f'  cut off in {city}.{short}: {cut}')
        img.paste(Image.open(out / file).convert('RGB'), at)
    dest = IMAGES / f'card-{city}.{short}.png'
    img.save(dest, optimize=True)
    return dest


# ---- animations -----------------------------------------------------------------------------------------------------
FPS = 30
CARD_W, PAD, COMPACT_H, FULL_H = 340, 28, 176, 600     # CardState


def film(tmp, name, city, short, scale, frames, papers, overlay=None):
    """frames: dicts for --film; papers: the backdrop picture of each frame."""
    where = profile(tmp / f'{name}-{short}', city, LANGS[short])
    (where / 'film.json').write_text(json.dumps(dict(scale=scale, fps=FPS, frames=frames)), 'utf-8')
    subprocess.run([str(WIDGET), '--preview', f'--profile={where}', f'--shot={where / "out"}', f'--lang={LANGS[short]}',
                    f'--film={where / "film.json"}'], check=True, timeout=120)
    pictures = []
    for i, (f, paper) in enumerate(zip(frames, papers)):
        img = paper.copy()
        img.paste(Image.open(where / 'out' / f'{i:04}.bmp').convert('RGB'), (round(f['x']), round(f['y'])))
        if overlay: overlay(img, i)
        pictures.append(img)
    dest = IMAGES / f'{name}.{short}.webp'
    pictures[0].save(dest, save_all=True, append_images=pictures[1:], duration=round(1000 / FPS), loop=0, quality=70 if overlay is None else 86, method=3)
    return dest


BALLOONS = [  # start (share of the way), height, size, turns per loop, colours
    (.02, 190, 70, 1, ((236, 72, 72), (255, 214, 92))), (.30, 330, 96, 1, ((46, 134, 222), (250, 250, 250))),
    (.52, 150, 58, 1, ((250, 150, 40), (120, 50, 140))), (.74, 400, 82, 1, ((34, 166, 120), (255, 236, 150))),
    (.88, 250, 64, 1, ((210, 60, 130), (255, 190, 210)))]


def balloon(d, x, y, r, a, b):
    for k in range(6):                                       # gores, from the outside in
        half = r * (1 - k / 6)
        d.ellipse((x - half, y - r, x + half, y + r), fill=a if k % 2 == 0 else b)
    d.polygon([(x - r * .62, y + r * .78), (x + r * .62, y + r * .78), (x + r * .2, y + r * 1.32), (x - r * .2, y + r * 1.32)], fill=a)
    for s in (-1, 1): d.line((x + s * r * .18, y + r * 1.3, x + s * r * .14, y + r * 1.56), fill=(70, 50, 40), width=3)
    d.rounded_rectangle((x - r * .2, y + r * 1.54, x + r * .2, y + r * 1.84), 4, fill=(120, 78, 46))


def drift(base, w, h, at):
    """The wallpaper with the balloons at one moment of their loop (0..1)."""
    img = base.resize((w * 2, h * 2), Image.BICUBIC)        # drawn at twice the size: smooth edges, sub-pixel motion
    d = ImageDraw.Draw(img)
    for start, y, r, turns, (a, b) in BALLOONS:
        t = (start + turns * at) % 1
        balloon(d, 2 * (-r * 1.3 + t * (w + r * 2.6)), 2 * (y + 14 * math.sin(2 * math.pi * (at + start))), 2 * r, a, b)
    return img.resize((w, h), Image.LANCZOS)


def scenery(paper, w, h, top):
    return paper.resize((w, round(H * w / W)), Image.LANCZOS).crop((0, top, w, top + h))


def live(tmp, paper):
    """Balloons drift from left to right behind a resting card; seamless loop."""
    w, h, n, scale = 1100, 640, FPS * 5, 2
    base = scenery(paper, w, h, 150)
    papers = [drift(base, w, h, i / n) for i in range(n)]
    x, y = (w - (CARD_W + 2 * PAD) * scale) / 2, (h - (COMPACT_H + 2 * PAD) * scale) / 2
    frames = [dict(x=x, y=y, drag=False, expanded=False, backdrop=str(tmp / f'live-{i:04}.bmp')) for i in range(n)]
    for f, img in zip(frames, papers): img.save(f['backdrop'])
    return frames, papers, scale, None


def moves(img, bmp, scale, hold, script):
    """script: (seconds, to, drag, pressed, expanded) in turn; hold: where on the card the pointer is (logical px)."""
    frames, pointer, a = [], [], script[0][1]
    for seconds, b, drag, pressed, expanded in script:
        n = round(seconds * FPS)
        for i in range(1, n + 1):
            t = i / n
            t = t ** 3 * (10 - 15 * t + 6 * t * t)           # a hand's way: smooth start and stop
            x, y = a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t
            frames.append(dict(x=x, y=y, drag=drag, expanded=expanded))
            pointer.append((x + (PAD + hold[0]) * scale, y + (PAD + hold[1]) * scale, pressed))
        a = b
    img.save(bmp)
    frames[0]['backdrop'] = str(bmp)

    def hand(picture, i):
        x, y, down = pointer[i]
        s = 4                                               # supersampled arrow
        tile = Image.new('RGBA', (80 * s, 80 * s))
        d = ImageDraw.Draw(tile)
        if down: d.ellipse((4 * s, 4 * s, 52 * s, 52 * s), fill=(255, 255, 255, 90))
        arrow = [(0, 0), (0, 24), (5.6, 18.6), (9.4, 27.4), (13.2, 25.8), (9.4, 17.2), (17, 17)]
        d.polygon([((28 + a * 1.4) * s, (28 + b * 1.4) * s) for a, b in arrow], fill=(255, 255, 255, 255), outline=(20, 20, 20, 255), width=2 * s)
        tile = tile.resize((80, 80), Image.LANCZOS)
        picture.paste(tile, (round(x) - 28, round(y) - 28), tile)

    return frames, [img] * len(frames), scale, hand


def jelly(tmp, paper):
    """Thrown right, back, right again and home."""
    w, h, scale = 1100, 560, 1.6
    img = drift(scenery(paper, w, h, 190), w, h, .06)
    left, right, low = (-10, 20), (w - (CARD_W + 2 * PAD) * scale + 10, 150), (150, 170)
    go = lambda seconds, to: (seconds, to, True, True, False)
    return moves(img, tmp / 'jelly.bmp', scale, (212, 66), [
        (.4, left, False, False, False), go(.1, left), go(.3, right), go(.55, right), go(.3, low), go(.5, low), go(.2, right), go(.2, left),
        go(.6, left), (.4, left, False, False, False)])


def unfold(tmp, paper):
    """A click opens the card, another closes it."""
    w, h, scale = 760, 960, 1.45
    img = paper.crop((330, 0, 330 + round(H * w / h), H)).resize((w, h), Image.LANCZOS)
    at = ((w - (CARD_W + 2 * PAD) * scale) / 2, 2)
    return moves(img, tmp / 'unfold.bmp', scale, (212, 66), [
        (.6, at, False, False, False), (.1, at, False, True, False), (1.8, at, False, False, True), (.1, at, False, True, True),
        (.9, at, False, False, False)])


def settings(tmp, short):
    where = profile(tmp / f'settings-{short}', 'losangeles', LANGS[short])
    dest = IMAGES / f'settings-sources.{short}.png'
    subprocess.run([str(SETTINGS), f'--profile={where}', f'--shot={dest}', '--page=sources', f'--lang={LANGS[short]}', '--scale=2'],
                   check=True, timeout=60, stdout=subprocess.DEVNULL)
    img = Image.open(dest).convert('RGB')
    # keep the page down to the end of the first card (the fusion table): the first full-width gap below it
    column = np.asarray(img)[:, 1500].astype(int)
    page = column[4]
    rows = np.flatnonzero(np.abs(column - page).sum(1) > 2)
    end = next(a for a, b in zip(rows, rows[1:]) if a > 700 and b - a > 40)
    img.crop((0, 0, img.width, int(end) + 28)).save(dest, optimize=True)
    return dest


def keys(tmp, short):
    """The "API platforms" card with the key editor of the service that README recommends open."""
    where = profile(tmp / f'keys-{short}', 'losangeles', LANGS[short])
    dest = IMAGES / f'settings-keys.{short}.png'
    subprocess.run([str(SETTINGS), f'--profile={where}', f'--shot={dest}', '--page=sources', f'--lang={LANGS[short]}', '--scale=2',
                    '--edit=' + {'zh': 'qw', 'en': 'wapi'}[short]], check=True, timeout=60, stdout=subprocess.DEVNULL)
    img = Image.open(dest).convert('RGB')
    # the second full-width card, with its heading; the navigation on the left is cut off
    column = np.asarray(img)[:, 1500].astype(int)
    rows = np.flatnonzero(np.abs(column - column[4]).sum(1) > 2)
    gaps = [(a, b) for a, b in zip(rows, rows[1:]) if a > 700 and b - a > 40]
    img.crop((430, int(gaps[0][0]) + 20, img.width - 26, int(gaps[1][0]) + 28)).save(dest, optimize=True)
    return dest


def main():
    for exe in (WIDGET, SETTINGS):
        if not exe.exists(): sys.exit(f'build first: {exe} is missing')
    with tempfile.TemporaryDirectory() as folder, ThreadPoolExecutor(6) as pool:
        tmp = Path(folder)
        papers = dict(zip(SCENES, pool.map(lambda s: wallpaper(**s), SCENES.values())))
        for city, img in papers.items(): img.save(tmp / f'{city}.bmp')
        want = sys.argv[1:] or ['stills', 'films']
        jobs = []
        if 'stills' in want:
            jobs += [pool.submit(card, tmp, city, short, papers[city]) for city in CITIES for short in LANGS]
            jobs += [pool.submit(settings, tmp, short) for short in LANGS]
        if 'stills' in want or 'keys' in want:
            jobs += [pool.submit(keys, tmp, short) for short in LANGS]
        if 'films' in want:
            for name, city, make in (('glass-live', 'losangeles', live), ('glass-jelly', 'losangeles', jelly), ('glass-unfold', 'bangkok', unfold)):
                frames, pictures, scale, hand = make(tmp, papers[city])
                jobs += [pool.submit(film, tmp, name, city, short, scale, frames, pictures, hand) for short in LANGS]
        for job in jobs:
            dest = job.result()
            print(dest.relative_to(ROOT), Image.open(dest).size, dest.stat().st_size // 1024, 'KB')


main()
