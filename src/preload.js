const { contextBridge, ipcRenderer } = require('electron');

const on = (ch, fn) => { const h = (_e, ...a) => fn(...a); ipcRenderer.on(ch, h); return () => ipcRenderer.removeListener(ch, h); };

contextBridge.exposeInMainWorld('gw', {
  // widget
  init: () => ipcRenderer.invoke('init'),
  setInteractive: (v) => ipcRenderer.send('set-interactive', v),
  drag: (x, y) => ipcRenderer.send('drag', { x, y }),
  dragEnd: () => ipcRenderer.send('drag-end'),
  dragBegin: (ox, oy) => ipcRenderer.send('drag-begin', { ox, oy }),
  dragRelease: () => ipcRenderer.send('drag-release'),
  onDragMove: (fn) => on('drag-move', fn),
  onDragEnd: (fn) => on('drag-ended', fn),
  onDragBlocked: (fn) => on('drag-blocked', fn),
  display: () => ipcRenderer.invoke('display'),
  contextMenu: () => ipcRenderer.send('context-menu'),
  setExpanded: (v, h) => ipcRenderer.invoke('set-expanded', v, h),
  setCityIndex: (i) => ipcRenderer.send('set-city-index', i),
  viewCity: (id) => ipcRenderer.send('view-city', id),
  openSettings: () => ipcRenderer.send('open-settings'),
  refresh: () => ipcRenderer.send('refresh'),
  onWeather: (fn) => on('weather', fn),
  onConfig: (fn) => on('config', fn),
  onCursorOut: (fn) => on('cursor-out', fn),
  onHover: (fn) => on('hover', fn),
  setRegions: (r) => ipcRenderer.send('regions', r),
  onDisplayChanged: (fn) => on('display-changed', fn),
  onCapture: (fn) => on('capture', fn),
  onDebug: (fn) => on('debug', fn),
  // settings
  getSettings: () => ipcRenderer.invoke('settings:get'),
  saveSettings: (patch) => ipcRenderer.invoke('settings:save', patch),
  search: (q) => ipcRenderer.invoke('settings:search', q),
  testQWeather: (cfg) => ipcRenderer.invoke('settings:test-qweather', cfg),
  setShortcut: (where, on) => ipcRenderer.invoke('settings:shortcut', where, on),
  exportConfig: () => ipcRenderer.invoke('settings:export'),
  openDataDir: () => ipcRenderer.invoke('open-data-dir'),
  setLayer: (v) => ipcRenderer.send('set-layer', v),
  copyDiagnostics: () => ipcRenderer.invoke('copy-diagnostics'),
  importConfig: () => ipcRenderer.invoke('settings:import'),
  openExternal: (url) => ipcRenderer.send('open-external', url),
});
