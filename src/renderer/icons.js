// Weather icons as inline SVG (64x64 viewBox). Colourful, soft-gradient style.
let uid = 0;

const defs = (id) => `
<defs>
  <radialGradient id="sun${id}" cx="40%" cy="35%" r="70%"><stop offset="0" stop-color="#FFE98A"/><stop offset="1" stop-color="#FFB627"/></radialGradient>
  <linearGradient id="cl${id}" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#FFFFFF"/><stop offset="1" stop-color="#D5DEEA"/></linearGradient>
  <linearGradient id="dk${id}" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#C9D2DE"/><stop offset="1" stop-color="#8E9AAB"/></linearGradient>
  <linearGradient id="mn${id}" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#FFF6D0"/><stop offset="1" stop-color="#E9D38A"/></linearGradient>
</defs>`;

const sun = (id, cx = 32, cy = 32, r = 12, rays = true) => `
  ${rays ? Array.from({ length: 8 }, (_, i) => {
    const a = (i * Math.PI) / 4, r1 = r + 5, r2 = r + 10;
    return `<line x1="${cx + Math.cos(a) * r1}" y1="${cy + Math.sin(a) * r1}" x2="${cx + Math.cos(a) * r2}" y2="${cy + Math.sin(a) * r2}" stroke="#FFC93C" stroke-width="3.2" stroke-linecap="round"/>`;
  }).join('') : ''}
  <circle cx="${cx}" cy="${cy}" r="${r}" fill="url(#sun${id})"/>`;

const moon = (id, cx = 32, cy = 30, r = 13) => `
  <path d="M${cx + r * 0.35} ${cy - r} a${r} ${r} 0 1 0 ${r * 0.65} ${r * 1.55} a${r * 0.82} ${r * 0.82} 0 0 1 ${-r * 0.65} ${-r * 1.55}z" fill="url(#mn${id})"/>`;

const cloud = (id, dx = 0, dy = 0, s = 1, dark = false) => `
  <g transform="translate(${dx} ${dy}) scale(${s})">
    <path d="M18 46h28a10 10 0 0 0 1.5-19.9A14 14 0 0 0 20.6 24 11 11 0 0 0 18 46z" fill="url(#${dark ? 'dk' : 'cl'}${id})"/>
  </g>`;

const drops = (n, heavy = false) => {
  const xs = n === 2 ? [26, 38] : n === 3 ? [22, 32, 42] : [20, 28, 36, 44];
  return xs.map((x, i) => `<line x1="${x}" y1="${50 + (i % 2) * 2}" x2="${x - 3}" y2="${(heavy ? 60 : 57) + (i % 2) * 2}" stroke="#5BB4FF" stroke-width="${heavy ? 3.2 : 2.6}" stroke-linecap="round"/>`).join('');
};
const flakes = (xs = [24, 32, 40]) => xs.map((x, i) => `<circle cx="${x}" cy="${54 + (i % 2) * 4}" r="2.4" fill="#FFFFFF"/>`).join('');
const lines = (color, ys = [44, 50, 56]) => ys.map((y, i) => `<line x1="${14 + (i % 2) * 6}" y1="${y}" x2="${50 - (i % 2) * 4}" y2="${y}" stroke="${color}" stroke-width="3" stroke-linecap="round"/>`).join('');

export function weatherIcon(key, isDay = true) {
  const id = ++uid;
  let body;
  const celestial = (x, y, r) => (isDay ? sun(id, x, y, r, false) : moon(id, x, y, r));
  switch (key) {
    case 'clear': body = isDay ? sun(id) : moon(id, 30, 32, 15); break;
    case 'few': body = celestial(24, 24, 11) + cloud(id, 8, 8, 0.8); break;
    case 'partly': body = celestial(22, 22, 11) + cloud(id, 2, 2, 0.95); break;
    case 'overcast': body = cloud(id, -6, -8, 0.85, true) + cloud(id, 2, 0, 1); break;
    case 'fog': body = cloud(id, 0, -10, 0.95) + lines('#E6ECF3', [44, 50, 56]); break;
    case 'haze': body = (isDay ? sun(id, 32, 26, 11, false) : moon(id, 32, 26, 11)) + lines('#D9C8A6', [42, 48, 54]); break;
    case 'dust': body = lines('#D7B27A', [24, 32, 40, 48]); break;
    case 'drizzle': body = cloud(id, 0, -8) + drops(2); break;
    case 'shower': body = celestial(20, 20, 9) + cloud(id, 2, -6) + drops(3); break;
    case 'rain': body = cloud(id, 0, -8) + drops(3); break;
    case 'heavyRain': body = cloud(id, 0, -8, 1, true) + drops(4, true); break;
    case 'thunder': body = cloud(id, 0, -10, 1, true) + `<path d="M34 38l-8 12h6l-3 10 10-14h-6l4-8z" fill="#FFD43B"/>` + drops(2); break;
    case 'sleet': body = cloud(id, 0, -8) + `<line x1="26" y1="51" x2="23" y2="58" stroke="#5BB4FF" stroke-width="2.6" stroke-linecap="round"/>` + flakes([36, 42]); break;
    case 'snow': body = cloud(id, 0, -8) + flakes(); break;
    default: body = cloud(id, 0, 0);
  }
  return `<svg viewBox="0 0 64 64" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">${defs(id)}${body}</svg>`;
}

// Small line icons for UI chrome
export const ui = {
  lock: `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="5" y="11" width="14" height="10" rx="2.5"/><path d="M8 11V7.5a4 4 0 0 1 8 0V11"/></svg>`,
  unlock: `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="5" y="11" width="14" height="10" rx="2.5"/><path d="M8 11V7.5a4 4 0 0 1 7.6-1.7"/></svg>`,
  pin: `<svg viewBox="0 0 24 24" fill="currentColor"><path d="M12 2a7 7 0 0 0-7 7c0 5 7 13 7 13s7-8 7-13a7 7 0 0 0-7-7zm0 9.5A2.5 2.5 0 1 1 12 6.5a2.5 2.5 0 0 1 0 5z"/></svg>`,
  gear: `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.7 1.7 0 0 0 .3 1.8l.1.1a2 2 0 1 1-2.8 2.8l-.1-.1a1.7 1.7 0 0 0-1.8-.3 1.7 1.7 0 0 0-1 1.5V21a2 2 0 1 1-4 0v-.1a1.7 1.7 0 0 0-1.1-1.5 1.7 1.7 0 0 0-1.8.3l-.1.1a2 2 0 1 1-2.8-2.8l.1-.1a1.7 1.7 0 0 0 .3-1.8 1.7 1.7 0 0 0-1.5-1H3a2 2 0 1 1 0-4h.1a1.7 1.7 0 0 0 1.5-1.1 1.7 1.7 0 0 0-.3-1.8l-.1-.1a2 2 0 1 1 2.8-2.8l.1.1a1.7 1.7 0 0 0 1.8.3H9a1.7 1.7 0 0 0 1-1.5V3a2 2 0 1 1 4 0v.1a1.7 1.7 0 0 0 1 1.5 1.7 1.7 0 0 0 1.8-.3l.1-.1a2 2 0 1 1 2.8 2.8l-.1.1a1.7 1.7 0 0 0-.3 1.8V9a1.7 1.7 0 0 0 1.5 1H21a2 2 0 1 1 0 4h-.1a1.7 1.7 0 0 0-1.5 1z"/></svg>`,
  refresh: `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M21 12a9 9 0 1 1-2.6-6.4"/><path d="M21 3v6h-6"/></svg>`,
  chevron: `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="M6 9l6 6 6-6"/></svg>`,
  drop: `<svg viewBox="0 0 24 24" fill="currentColor"><path d="M12 2.5s-6.5 7.3-6.5 12a6.5 6.5 0 0 0 13 0c0-4.7-6.5-12-6.5-12z"/></svg>`,
};
