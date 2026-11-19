import { readFile, mkdir, writeFile } from 'node:fs/promises';

const source = await readFile(new URL('../../src/renderer/icons.js', import.meta.url), 'utf8');
const { weatherIcon, ui } = await import('data:text/javascript;base64,' + Buffer.from(source).toString('base64'));
const icons = {};
for (const id of ['clear', 'few', 'partly', 'overcast', 'fog', 'haze', 'dust', 'drizzle', 'shower',
  'rain', 'heavyRain', 'thunder', 'sleet', 'snow']) {
  icons[id] = weatherIcon(id, true);
  icons[id + '-night'] = weatherIcon(id, false);
}
icons.unknown = weatherIcon(null);
for (const id of ['pin', 'gear', 'refresh', 'chevron']) {
  icons[id] = ui[id].replaceAll('currentColor', '#ffffff').replace('<svg ', '<svg xmlns="http://www.w3.org/2000/svg" ');
}
for (const id in icons) icons[id] = icons[id].replace(' aria-hidden="true"', '');
const folder = new URL('../src/GlassWeather.Widget/Assets/', import.meta.url);
await mkdir(folder, { recursive: true });
await writeFile(new URL('Icons.json', folder), JSON.stringify(icons, null, 2) + '\n');
