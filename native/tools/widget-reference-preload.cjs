const fixture = require('../src/GlassWeather.Widget/Assets/Preview.json');
const noop = () => {};
Date.now = () => fixture.now;
navigator.mediaDevices.getDisplayMedia = () => new Promise(() => {});
window.gw = {
  init: async () => ({
    layout: { PAD: 28, CARD_W: 340, CARD_H_COMPACT: 176, CARD_H_MAX: 600 },
    config: { ...fixture.config, expanded: process.argv.includes('--fixture-expanded'),
      glass: { blur: 4, refraction: 1, dispersion: .14, tint: .07, dark: .35, fadeLocked: true } },
    weather: fixture.config.locations.map(l => ({ ...l, isHome: l.id === fixture.config.homeId, result: fixture.cache[l.id] })),
    debug: true,
  }),
  display: async () => ({ bounds: { x: 0, y: 0, width: 396, height: 656 } }),
  setRegions: noop, onHover: noop, onCursorOut: noop, onDragMove: noop, onDragEnd: noop, onDragBlocked: noop,
  onDisplayChanged: noop, onCapture: noop, onDebug: noop, onWeather: noop, onConfig: noop,
};
