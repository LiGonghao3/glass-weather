#!/usr/bin/env python3
"""Probe the WMO WIS2 Global Broker (public MQTT, user/password 'everyone') for surface SYNOP notifications.

Listens for N seconds on the WIS2 core surface-observation topics, and reports message rate, payload size and the
delay between the observation time (properties.datetime) and the notification ('pubtime'). Needs paho-mqtt.
Usage: python probe_wis2.py [seconds] [broker]
"""
import json, ssl, sys, time
from datetime import datetime, timezone
import paho.mqtt.client as mqtt

SECS = int(sys.argv[1]) if len(sys.argv) > 1 else 120
HOST = sys.argv[2] if len(sys.argv) > 2 else 'globalbroker.meteo.fr'
TOPICS = ['origin/a/wis2/+/data/core/weather/surface-based-observations/synop',
          'cache/a/wis2/+/data/core/weather/surface-based-observations/synop']
stats = {'n': 0, 'bytes': 0, 'delays': [], 'centres': {}, 'topics': {}, 'stations': set(), 'sample': None, 'links': []}


def iso(s):
    try:
        return datetime.fromisoformat(s.replace('Z', '+00:00'))
    except Exception:
        return None


def on_connect(c, u, f, rc, props=None):
    print('connected', rc)
    for t in TOPICS:
        c.subscribe(t)


def on_message(c, u, m):
    stats['n'] += 1; stats['bytes'] += len(m.payload)
    tp = m.topic.split('/')
    stats['topics'][tp[0]] = stats['topics'].get(tp[0], 0) + 1
    stats['centres'][tp[3]] = stats['centres'].get(tp[3], 0) + 1
    try:
        j = json.loads(m.payload)
    except Exception:
        return
    p = j.get('properties', {})
    if stats['sample'] is None:
        stats['sample'] = j
    ob, pub = iso(p.get('datetime') or ''), iso(p.get('pubtime') or '')
    if ob and pub:
        stats['delays'].append((pub - ob).total_seconds() / 60)
    if p.get('wigos_station_identifier'):
        stats['stations'].add(p['wigos_station_identifier'])
    for l in j.get('links', [])[:1]:
        if len(stats['links']) < 5:
            stats['links'].append(l.get('href'))


c = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, protocol=mqtt.MQTTv5)
c.username_pw_set('everyone', 'everyone')
c.tls_set(cert_reqs=ssl.CERT_REQUIRED)
c.on_connect = on_connect; c.on_message = on_message
c.connect(HOST, 8883, 60)
c.loop_start(); time.sleep(SECS); c.loop_stop()
d = sorted(stats['delays'])
q = lambda f: round(d[int(f * (len(d) - 1))], 1) if d else None
print(json.dumps({'broker': HOST, 'seconds': SECS, 'messages': stats['n'], 'perHour': round(stats['n'] * 3600 / SECS),
                  'kBperHour': round(stats['bytes'] * 3600 / SECS / 1024), 'distinctStations': len(stats['stations']),
                  'topicRoots': stats['topics'], 'centresTop': sorted(stats['centres'].items(), key=lambda x: -x[1])[:15],
                  'delayMinutes': {'p10': q(.1), 'p50': q(.5), 'p90': q(.9)}, 'links': stats['links'],
                  'sample': stats['sample']}, indent=1, default=str)[:6000])
