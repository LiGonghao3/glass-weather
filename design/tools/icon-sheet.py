"""Render design/images/icons.png (every icon in Icons.json) and design/images/app-icon.png (icon.ico at 256 px).

Run from the repository root after changing an icon:  python design/tools/icon-sheet.py
Needs Pillow and Microsoft Edge (headless) for the SVG sheet.
"""
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parents[2]
ASSETS = ROOT / 'native/src/GlassWeather.Widget/Assets'
OUT = ROOT / 'design/images'
EDGE = [Path(os.environ.get(v, '')) / 'Microsoft/Edge/Application/msedge.exe'
        for v in ('ProgramFiles(x86)', 'ProgramFiles')]


def sheet():
    icons = json.loads((ASSETS / 'Icons.json').read_text(encoding='utf-8'))
    cells = ''.join(
        f'<div class="c"><div class="i">{svg}</div><div class="s">{svg}</div><span>{key}</span></div>'
        for key, svg in icons.items())
    html = ('<!DOCTYPE html><meta charset="utf-8"><style>'
            'body{margin:0;padding:16px;background:#3a4f6b;color:#fff;font:12px "Segoe UI",sans-serif;'
            'display:grid;grid-template-columns:repeat(8,104px);gap:12px 8px}'
            '.c{text-align:center}.i{width:64px;height:64px;margin:auto}'
            '.s{width:22px;height:22px;margin:4px auto}span{opacity:.8}</style>' + cells)
    rows = -(-len(icons) // 8)
    edge = next((p for p in EDGE if p.is_file()), None)
    if edge is None:
        sys.exit('Microsoft Edge not found')
    with tempfile.TemporaryDirectory() as tmp:
        page = Path(tmp) / 'icons.html'
        page.write_text(html, encoding='utf-8')
        subprocess.run([str(edge), '--headless=new', '--disable-gpu', '--hide-scrollbars',
                        f'--window-size={32 + 8 * 112},{32 + rows * 128}',
                        f'--screenshot={OUT / "icons.png"}', page.as_uri()], check=True, capture_output=True)


def app_icon():
    ico = Image.open(ASSETS / 'icon.ico')
    ico.size = max(ico.info['sizes'])
    ico.save(OUT / 'app-icon.png')


if __name__ == '__main__':
    OUT.mkdir(parents=True, exist_ok=True)
    sheet()
    app_icon()
    print('wrote', OUT / 'icons.png', 'and', OUT / 'app-icon.png')
