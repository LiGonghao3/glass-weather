const { app, BrowserWindow, ipcMain, screen, session, desktopCapturer, Tray, Menu, globalShortcut, powerMonitor, shell, dialog } = require('electron');
const path = require('path');
const fs = require('fs');
const { Config } = require('./config');
const { WeatherService } = require('./core');
const qw = require('./core/providers/qweather');
const { appIcon, writeIco } = require('./icon');
const { init: initLog, log } = require('./log');
const desktopLayer = require('./desktop-layer');

// ---- layout constants (CSS px / DIP); keep in sync with renderer/app.js
const PAD = 28, CARD_W = 340, CARD_H_MAX = 600;
const WIN_W = CARD_W + PAD * 2, WIN_H = CARD_H_MAX + PAD * 2;
const CARD_H_COMPACT = 176;
// must match build.appId in package.json (installer shortcuts carry it; notifications and taskbar grouping use it)
const APP_ID = 'io.github.glassweather.widget';

// Chromium marks a window's page "hidden" when Windows reports it fully covered / transparent for a while (native
// occlusion tracking). Once that happened to this non-focusable widget, the page stopped receiving mouse buttons
// after it became visible again — the widget looked frozen after sitting under other windows on the desktop layer.
// The widget renders continuously anyway (it samples the screen behind it), so occlusion tracking buys nothing here.
app.commandLine.appendSwitch('disable-features', 'CalculateNativeWinOcclusion');

const args = process.argv.slice(1);
const DEBUG_SNAPSHOT = args.includes('--debug-snapshot');
const profileArg = args.find(a => a.startsWith('--profile='));
// isolated runs (tests with their own data folder, debug snapshots) must not touch anything global:
// shortcuts, autostart, the Ctrl+Alt+W hotkey, the first-run balloon
const ISOLATED = !!profileArg || DEBUG_SNAPSHOT;

// Stale development or pinned launchers should follow the installed native app after cutover.
// Explicit isolated runs still serve as the Electron reference for visual and integration tests.
if (!ISOLATED && process.platform === 'win32' && process.env.LOCALAPPDATA) {
  const native = path.join(process.env.LOCALAPPDATA, 'Programs', 'GlassWeather.Native', 'GlassWeather.Widget.exe');
  if (fs.existsSync(native) && fs.existsSync(path.join(path.dirname(native), 'native-default'))) {
    const forwarded = args.filter(a => /^(?:--(?:show|hide|reset-position|snapshot)|--(?:layer|position-locked|click-through)=.+)$/.test(a));
    const child = require('node:child_process').spawn(native, forwarded, {
      cwd: path.dirname(native), detached: true, windowsHide: true, stdio: 'ignore',
    });
    child.once('spawn', () => { child.unref(); app.exit(0); });
    child.once('error', error => { console.error('Could not start Glass Weather Native:', error.message); app.exit(1); });
    return;
  }
}

// Pin the data folder to %APPDATA%\glass-weather so a future installer/productName change can't "lose" user settings.
app.setPath('userData', profileArg ? path.resolve(profileArg.slice(10)) : path.join(app.getPath('appData'), 'glass-weather'));

initLog(app.getPath('userData'));
log('--- start', `v${app.getVersion()}`, `electron ${process.versions.electron}`, args.filter(a => a.startsWith('--')).join(' '));
process.on('uncaughtException', (e) => log('uncaughtException', e));
process.on('unhandledRejection', (e) => log('unhandledRejection', e));
app.on('render-process-gone', (_e, wc, d) => log('render-process-gone', wc.getURL().split('/').pop(), d.reason, d.exitCode));
app.on('child-process-gone', (_e, d) => log('child-process-gone', d.type, d.reason, d.exitCode));

// Only one instance may touch the config/caches. app.quit() is asynchronous, so a second instance must stop right
// here: exit immediately and never reach whenReady (it used to create a second widget, tray and config writer).
const gotLock = app.requestSingleInstanceLock();
if (!gotLock) { log('another instance is running -> exit'); app.exit(0); }

let config, weather, widget, settingsWin, tray, icoPath;
let quitting = false;
let interactive = false;
let cursorInside = false;

function displayFor(bounds) { return screen.getDisplayMatching(bounds); }

function defaultPosition() {
  const wa = screen.getPrimaryDisplay().workArea;
  return { x: wa.x + wa.width - WIN_W + PAD - 24, y: wa.y + 24 - PAD };
}

function validPosition(p) {
  if (!p) return false;
  const card = { x: p.x + PAD, y: p.y + PAD, width: CARD_W, height: CARD_H_COMPACT };
  return screen.getAllDisplays().some(d => {
    const a = d.workArea;
    return card.x + 40 > a.x && card.x + card.width - 40 < a.x + a.width && card.y + 20 > a.y && card.y < a.y + a.height - 20;
  });
}

function setInteractive(on) {
  if (!widget || widget.isDestroyed() || interactive === on) return;
  interactive = on; if (process.env.GW_DIAG) log('[diag] interactive', on);
  // no { forward: true }: the main process polls the cursor itself (forwarding hooks broke on the desktop layer)
  widget.setIgnoreMouseEvents(!on);
}

function createWidget() {
  const c = config.get();
  widgetShown = true;
  const pos = validPosition(c.position) ? c.position : defaultPosition();
  widget = new BrowserWindow({
    x: Math.round(pos.x), y: Math.round(pos.y), width: WIN_W, height: WIN_H,
    transparent: true, frame: false, resizable: false, maximizable: false, minimizable: false,
    fullscreenable: false, skipTaskbar: true, alwaysOnTop: true, hasShadow: false, focusable: false,
    show: false, backgroundColor: '#00000000', icon: appIcon(64),
    webPreferences: { preload: path.join(__dirname, 'preload.js'), backgroundThrottling: false, sandbox: true },
  });
  widget.setAlwaysOnTop(config.get().layer === 'top', 'floating');
  // Exclude ourselves from screen capture (WDA_EXCLUDEFROMCAPTURE) so the glass can sample what is behind it.
  widget.setContentProtection(true);
  widget.setIgnoreMouseEvents(true);
  interactive = false;
  watchContents(widget, 'widget');
  widget.loadFile(path.join(__dirname, 'renderer', 'index.html'));
  widget.once('ready-to-show', () => { widget.showInactive(); applyLayer(); });
  // The widget is never really closed (e.g. "close all windows" on the taskbar group): only hidden.
  widget.on('close', (e) => {
    if (quitting) return;
    e.preventDefault();
    send('capture', false);
    hideWidget();
    buildTray();
  });
  widget.on('closed', () => { widget = null; });

  let lastDisplay = displayFor(widget.getBounds()).id;
  widget.on('moved', () => {
    const d = displayFor(widget.getBounds());
    if (d.id !== lastDisplay) { lastDisplay = d.id; send('display-changed', displayInfo()); }
  });
}

function displayInfo() {
  const d = widget && !widget.isDestroyed() ? displayFor(widget.getBounds()) : screen.getPrimaryDisplay();
  return { id: d.id, bounds: d.bounds, workArea: d.workArea, scaleFactor: d.scaleFactor };
}

function send(ch, ...a) { if (widget && !widget.isDestroyed()) widget.webContents.send(ch, ...a); }

function setupCapture() {
  session.defaultSession.setDisplayMediaRequestHandler(async (_req, cb) => {
    try {
      const d = displayInfo();
      const sources = await desktopCapturer.getSources({ types: ['screen'], thumbnailSize: { width: 0, height: 0 } });
      const src = sources.find(s => s.display_id === String(d.id)) || sources[0];
      cb({ video: src });
    } catch (e) { console.error('capture failed', e); cb({}); }
  }, { useSystemPicker: false });
}

// Cursor polling: tells the renderer when the pointer has left the window (forwarded events stop then).
// The main process decides mouse pass-through itself: the renderer reports where the card and the dots are,
// and the cursor is polled against them. This works on every window layer (forwarded mouse events don't reach a
// window that sits on the desktop layer).
let hitRegions = null, dragging = false, lastHover = 'none';
function inRoundRect(px, py, r) {
  if (!r || px < r.x || py < r.y || px > r.x + r.w || py > r.y + r.h) return false;
  const rad = r.r || 0, cx = Math.min(Math.max(px, r.x + rad), r.x + r.w - rad), cy = Math.min(Math.max(py, r.y + rad), r.y + r.h - rad);
  return (px - cx) ** 2 + (py - cy) ** 2 <= rad * rad;
}
function hitAt(lx, ly) {
  if (!hitRegions) return 'none';
  if (inRoundRect(lx, ly, hitRegions.dots)) return 'dots';
  return inRoundRect(lx, ly, hitRegions.card) ? 'card' : 'none';
}
function startCursorPoll() {
  setInterval(() => {
    if (!isShown()) return;
    const p = screen.getCursorScreenPoint(), b = widget.getBounds();
    const inside = p.x >= b.x && p.x < b.x + b.width && p.y >= b.y && p.y < b.y + b.height;
    const h = inside ? hitAt(p.x - b.x, p.y - b.y) : 'none';
    if (h !== lastHover) { lastHover = h; send('hover', h); }
    if (inside !== cursorInside) { cursorInside = inside; if (!inside) send('cursor-out'); }
    if (dragging) return;
    // click-through only exists on the always-on-top layer; elsewhere the card is always clickable
    const through = currentLayer() === 'top' && config.get().clickThrough;
    setInteractive(!through && h !== 'none');
  }, 40);
}

function snapAndSave() {
  if (!widget || widget.isDestroyed()) return;
  const b = widget.getBounds();
  const d = displayFor(b), a = d.workArea, M = 10, S = 18;
  const card = { l: b.x + PAD, t: b.y + PAD, r: b.x + PAD + CARD_W };
  let x = b.x, y = b.y;
  if (Math.abs(card.l - (a.x + M)) < S) x = a.x + M - PAD;
  if (Math.abs(card.r - (a.x + a.width - M)) < S) x = a.x + a.width - M - CARD_W - PAD;
  if (Math.abs(card.t - (a.y + M)) < S) y = a.y + M - PAD;
  if (x !== b.x || y !== b.y) widget.setBounds({ x, y, width: WIN_W, height: WIN_H });
  config.set({ position: { x, y } });
}

// Keep the (possibly expanded) card on screen; returns the window position.
function ensureOnScreen(cardH) {
  const b = widget.getBounds();
  const a = displayFor(b).workArea;
  const bottom = b.y + PAD + cardH;
  let y = b.y;
  if (bottom > a.y + a.height - 8) y = Math.max(a.y + 8 - PAD, a.y + a.height - 8 - cardH - PAD);
  if (y !== b.y) widget.setBounds({ x: b.x, y, width: WIN_W, height: WIN_H });
  return { x: b.x, y };
}

function ensureWidget() {
  if (!widget || widget.isDestroyed()) { createWidget(); return true; }
  return false;
}

// "Hidden" never really hides the window: once a non-focusable Electron window has been hidden and shown again,
// Chromium stops delivering mouse button events to the page (wheel still works) — the "frozen widget" bug.
// So hiding = fully transparent + click-through + capture paused; the OS window itself stays shown.
let widgetShown = true;
function isShown() { return !!widget && !widget.isDestroyed() && widget.isVisible() && widgetShown; }
function hideWidget() {
  if (!widget || widget.isDestroyed()) return;
  widgetShown = false;
  send('capture', false);
  widget.setOpacity(0);
  setInteractive(false);
}
function showWidget() {
  if (!widget || widget.isDestroyed()) return;
  widgetShown = true;
  if (!widget.isVisible()) widget.showInactive();
  widget.setOpacity(1);
  applyLayer();
  send('capture', true);
}

function toggleWidget(show) {
  if (ensureWidget()) { buildTray(); return; } // freshly created windows show themselves
  const vis = show ?? !isShown();
  if (vis) showWidget(); else hideWidget();
  buildTray();
}

// Window layer: 'desktop' (default: right above the wallpaper/icons, below all windows; visible and clickable while
// the desktop is shown), 'normal' (an ordinary window) or 'top' (always on top of everything).
const LAYERS = { desktop: '在桌面上（推荐）', normal: '普通窗口', top: '始终置顶' };
let liftedForDesktop = false;
function currentLayer() {
  const l = config.get().layer;
  if (l === 'desktop' && !desktopLayer.supported()) return 'normal';
  return LAYERS[l] ? l : 'desktop';
}
function setTop(on, level, why) {
  if (!widget || widget.isDestroyed()) return;
  if (process.env.GW_DIAG) log('[diag] alwaysOnTop', on, level || '', why);
  widget.setAlwaysOnTop(on, level);
}
function applyLayer() {
  if (!widget || widget.isDestroyed()) return;
  const layer = currentLayer();
  desktopLayer.clearOwner(widget);
  liftedForDesktop = false;
  setTop(layer === 'top', 'floating', 'applyLayer ' + layer);
  if (layer === 'desktop') desktopLayer.placeAboveDesktop(widget);
  else if (layer === 'normal') widget.moveTop();
}

function setLayer(layer) {
  if (!LAYERS[layer]) return;
  config.set({ layer });
  applyLayer();
  send('config', config.public());
  buildTray();
}

// Desktop layer upkeep: while the desktop is the active window (Win+D, "show desktop", clicking the wallpaper) lift
// the widget to the top so it shows and takes clicks; otherwise keep it just above the desktop.
function watchDesktopHost() {
  if (process.platform !== 'win32' || !desktopLayer.supported()) return;
  let tick = 0;
  setInterval(() => {
    // self-healing invariant: the real topmost state must match the layer (and say so when something else changed it)
    if (widget && !widget.isDestroyed() && isShown() && !dragging) {
      const want = currentLayer() === 'top' || (currentLayer() === 'desktop' && liftedForDesktop);
      const real = desktopLayer.isTopmost(widget);
      if (real !== null && real !== want) {
        log('layer invariant restored: topmost', want, 'layer', currentLayer(), 'electron thought', widget.isAlwaysOnTop());
        setTop(!want, undefined, 'invariant reset'); setTop(want, currentLayer() === 'top' ? 'floating' : 'normal', 'invariant');
        if (!want && currentLayer() === 'desktop') desktopLayer.placeAboveDesktop(widget);
      }
    }
    if (currentLayer() !== 'desktop') return;
    if (!widget || widget.isDestroyed()) { if (!quitting) { log('widget window gone, recreating'); ensureWidget(); buildTray(); } return; }
    if (!isShown() || dragging) return;
    const desk = desktopLayer.foregroundIsDesktop();
    if (desk && !liftedForDesktop) { liftedForDesktop = true; setTop(true, 'normal', 'desktop shown'); }
    else if (!desk && liftedForDesktop) { liftedForDesktop = false; setTop(false, undefined, 'desktop left'); desktopLayer.placeAboveDesktop(widget); }
    else if (!desk && ++tick % 12 === 0) desktopLayer.placeAboveDesktop(widget);   // every ~3 s
  }, 250);
}

function setOption(patch) {
  config.set(patch);
  send('config', config.public());
  if (settingsWin && !settingsWin.isDestroyed()) settingsWin.webContents.send('config', config.public());
  buildTray();
}

// shared by the tray menu and the widget's right-click menu
function widgetMenuItems() {
  const c = config.get(), layer = currentLayer();
  return [
    { label: '立即刷新', click: () => weather.refreshAll(true) },
    { label: '锁定位置（防止误拖动）', type: 'checkbox', checked: !!c.positionLocked, click: (i) => setOption({ positionLocked: i.checked }) },
    { label: '显示层级', submenu: Object.entries(LAYERS).map(([k, label]) => ({ label, type: 'radio', checked: layer === k, click: () => setLayer(k) })) },
    { label: '鼠标穿透（仅"始终置顶"时）', type: 'checkbox', checked: !!c.clickThrough, enabled: layer === 'top', click: (i) => setOption({ clickThrough: i.checked }) },
    { label: '重置位置', click: resetPosition },
  ];
}

function resetPosition() {
  const p = defaultPosition(); ensureWidget();
  widget.setBounds({ ...p, width: WIN_W, height: WIN_H }); config.set({ position: p }); toggleWidget(true);
}

function applyAutostart(on) {
  const opts = { openAtLogin: !!on };
  if (!app.isPackaged) { opts.path = process.execPath; opts.args = [path.resolve(app.getAppPath())]; }
  app.setLoginItemSettings(opts);
}

function openSettings() {
  if (settingsWin && !settingsWin.isDestroyed()) { settingsWin.show(); settingsWin.focus(); return; }
  settingsWin = new BrowserWindow({
    width: 560, height: 760, minWidth: 480, minHeight: 520, title: 'Glass Weather 设置',
    backgroundMaterial: 'mica', autoHideMenuBar: true, icon: appIcon(64), show: false,
    backgroundColor: '#00000000',
    webPreferences: { preload: path.join(__dirname, 'preload.js'), sandbox: true },
  });
  settingsWin.setMenu(null);
  watchContents(settingsWin, 'settings');
  settingsWin.loadFile(path.join(__dirname, 'settings', 'settings.html'));
  settingsWin.once('ready-to-show', () => settingsWin.show());
  settingsWin.on('closed', () => { settingsWin = null; });
}

function buildTray() {
  if (!tray) {
    tray = new Tray(appIcon(32));
    tray.setToolTip('Glass Weather');
    tray.on('click', () => toggleWidget());
  }
  const c = config.get();
  tray.setContextMenu(Menu.buildFromTemplate([
    { label: isShown() ? '隐藏小组件' : '显示小组件', accelerator: 'Ctrl+Alt+W', click: () => toggleWidget() },
    ...widgetMenuItems().filter(i => i.label !== '立即刷新' && i.label !== '重置位置'),
    { label: '立即刷新', click: () => weather.refreshAll(true) },
    { type: 'separator' },
    { label: '设置…', click: openSettings },
    { label: '开机自启', type: 'checkbox', checked: !!c.autostart, click: (i) => { config.set({ autostart: i.checked }); applyAutostart(i.checked); } },
    { label: '重置位置', click: resetPosition },
    { type: 'separator' },
    { label: '退出', click: () => app.quit() },
  ]));
}

// Windows 11 puts new tray icons in the ^ overflow, where users don't find them: say so once.
function showTrayHintOnce() {
  if (config.get().trayHintShown || ISOLATED || process.platform !== 'win32' || !tray) return;
  setTimeout(() => {
    try {
      tray.displayBalloon({
        iconType: 'info', title: 'Glass Weather 在后台运行',
        content: '图标在任务栏右下角的 ^ 里，可以把它拖到任务栏上常驻。Ctrl+Alt+W 显示或隐藏小组件。',
      });
      config.set({ trayHintShown: true });
    } catch (e) { log('tray hint failed', e); }
  }, 3000);
}

// Plain-text report for bug reports: versions, OS, config summary and the end of main.log.
// No API key, no host, no coordinates or location names.
function diagnostics() {
  const os = require('os');
  const c = config.get();
  let logTail = '';
  const NL = String.fromCharCode(10);
  try { logTail = fs.readFileSync(path.join(app.getPath('userData'), 'main.log'), 'utf8').split(NL).slice(-120).join(NL); } catch (e) { logTail = `(main.log unreadable: ${e.code || e.message})`; }
  const summary = {
    app: app.getVersion(), packaged: app.isPackaged, electron: process.versions.electron, chrome: process.versions.chrome,
    os: `${os.type()} ${os.release()} ${os.arch()}`, locale: app.getLocale(),
    displays: screen.getAllDisplays().map(d => `${d.size.width}x${d.size.height}@${d.scaleFactor}`),
    config: { schemaVersion: c.schemaVersion, locations: c.locations.length, regions: c.locations.map(l => l.region),
      qweather: { host: !!c.qweather.host, key: !!c.qweather.keyEnc }, providers: c.providers, layer: c.layer, positionLocked: c.positionLocked, clickThrough: c.clickThrough, expanded: c.expanded,
      autostart: c.autostart, recovered: config.public().recovered },
    sources: weather.state().map(l => (l.result?.sources || []).map(s => `${s.source}:${s.status}`).join(' ')),
  };
  return `Glass Weather diagnostics ${new Date().toISOString()}
${JSON.stringify(summary, null, 2)}

--- main.log (tail) ---
${logTail}`;
}

function broadcastWeather(state) {
  send('weather', state);
  if (settingsWin && !settingsWin.isDestroyed()) settingsWin.webContents.send('weather', state);
}

function setupIpc() {
  ipcMain.handle('init', () => ({
    config: config.public(), weather: weather.state(), display: displayInfo(),
    layout: { PAD, CARD_W, CARD_H_MAX, CARD_H_COMPACT }, debug: DEBUG_SNAPSHOT, diag: !!process.env.GW_DIAG,
  }));
  ipcMain.on('set-interactive', (_e, on) => setInteractive(!!on));
  ipcMain.on('regions', (_e, r) => { hitRegions = r; });

  // Drag driven by the main process: follow the system cursor while the mouse button is held. Below 4 px it's a click.
  let drag = null;
  const finishDrag = () => {
    if (!drag) return;
    clearInterval(drag.timer);
    const moved = drag.moved; drag = null; dragging = false;
    if (process.env.GW_DIAG) log('[diag] drag end', moved, JSON.stringify(widget && !widget.isDestroyed() && widget.getBounds()));
    if (moved) snapAndSave();
    send('drag-ended', { moved });
  };
  ipcMain.on('drag-begin', (_e, { ox, oy }) => {
    if (!widget || widget.isDestroyed()) return;
    if (process.env.GW_DIAG) log('[diag] drag-begin', ox, oy, drag ? '(previous still open)' : '');
    if (drag) finishDrag();
    const start = screen.getCursorScreenPoint();
    drag = { ox, oy, start, moved: false, released: false, t0: Date.now() };
    drag.timer = setInterval(() => {
      if (!drag || !widget || widget.isDestroyed()) return finishDrag();
      const p = screen.getCursorScreenPoint();
      const far = Math.hypot(p.x - start.x, p.y - start.y) >= 4;
      // position locked: tell the user instead of silently not moving (that looked like a frozen widget)
      if (!drag.moved && far && config.get().positionLocked && !drag.blocked) { drag.blocked = true; send('drag-blocked'); }
      if (!drag.moved && !config.get().positionLocked && far) {
        drag.moved = true; dragging = true; setInteractive(true);
        if (process.env.GW_DIAG) log('[diag] drag start');
      }
      if (drag.moved) {
        const x = Math.round(p.x - drag.ox), y = Math.round(p.y - drag.oy);
        widget.setBounds({ x, y, width: WIN_W, height: WIN_H });
        send('drag-move', { x, y });
      }
      // A drag ends as soon as the button is physically up (even if the renderer's release event was lost).
      // A press that never moved is a click: wait for the renderer's release so the click isn't lost in a race
      // (400 ms safety net), then report moved=false and the renderer handles the click.
      const down = desktopLayer.primaryButtonDown();
      if (down === false && !drag.upAt) drag.upAt = Date.now();
      if (drag.moved ? (down === false || (down === null && drag.released)) : (drag.released || (drag.upAt && Date.now() - drag.upAt > 400))) finishDrag();
      else if (down === null && Date.now() - drag.t0 > 15000) finishDrag();
    }, 8);
  });
  ipcMain.on('drag-release', () => {
    if (process.env.GW_DIAG) log('[diag] drag-release', drag ? (drag.moved ? 'moved' : 'click') : '(no drag)');
    if (!drag) return;
    drag.released = true;
    if (!drag.moved || desktopLayer.primaryButtonDown() !== true) finishDrag();
  });
  ipcMain.on('drag', (_e, { x, y }) => {
    if (!dragging && process.env.GW_DIAG) log('[diag] drag start', x, y);
    dragging = true;
    if (widget && !widget.isDestroyed()) widget.setBounds({ x: Math.round(x), y: Math.round(y), width: WIN_W, height: WIN_H });
  });
  ipcMain.on('drag-end', () => { if (process.env.GW_DIAG) log('[diag] drag end', JSON.stringify(widget && widget.getBounds())); dragging = false; snapAndSave(); });
  ipcMain.handle('display', () => displayInfo());
  ipcMain.on('context-menu', () => {
    if (!widget || widget.isDestroyed()) return;
    if (process.env.GW_DIAG) log('[diag] context-menu requested');
    const menu = Menu.buildFromTemplate([
      ...widgetMenuItems(), { type: 'separator' },
      { label: '设置…', click: openSettings },
      { label: '隐藏小组件', click: () => toggleWidget(false) },
    ]);
    // The widget window can't take focus, and Windows closes a popup menu owned by such a window immediately.
    // The tray icon may open a menu at the cursor from anywhere, so the menu is shown through it.
    const t0 = Date.now();
    if (process.env.GW_DIAG) menu.once('menu-will-close', () => log('[diag] context menu closed after', Date.now() - t0, 'ms'));
    if (tray && !tray.isDestroyed() && process.platform === 'win32') tray.popUpContextMenu(menu, screen.getCursorScreenPoint());
    else menu.popup({ window: widget });
    if (process.env.GW_DIAG) log('[diag] popUpContextMenu returned after', Date.now() - t0, 'ms');
  });
  ipcMain.on('set-layer', (_e, v) => setLayer(String(v)));
  ipcMain.handle('set-expanded', (_e, v, cardH) => {
    config.set({ expanded: !!v });
    return v ? ensureOnScreen(cardH) : null;
  });
  ipcMain.on('set-city-index', (_e, i) => config.set({ cityIndex: i }));
  ipcMain.on('view-city', (_e, id) => weather.refreshIfStale(id, 15));
  ipcMain.on('open-settings', () => openSettings());
  ipcMain.on('refresh', () => weather.refreshAll(true));

  // settings window
  ipcMain.handle('settings:get', () => {
    const registry = require('./core/providers/registry');
    return { config: config.public(), weather: weather.state(), shortcuts: shortcutStatus(), providers: registry.publicInfo(config.get().providers) };
  });
  ipcMain.handle('settings:export', async () => {
    const r = await dialog.showSaveDialog(settingsWin, {
      title: '导出配置', defaultPath: path.join(app.getPath('documents'), `glass-weather-配置-${new Date().toISOString().slice(0, 10)}.json`),
      filters: [{ name: 'JSON', extensions: ['json'] }],
    });
    if (r.canceled || !r.filePath) return { ok: false, canceled: true };
    try { fs.writeFileSync(r.filePath, JSON.stringify(config.exportData(), null, 2)); return { ok: true, file: r.filePath }; }
    catch (e) { return { ok: false, error: e.message }; }
  });
  ipcMain.handle('settings:import', async () => {
    const r = await dialog.showOpenDialog(settingsWin, { title: '导入配置', properties: ['openFile'], filters: [{ name: 'JSON', extensions: ['json'] }] });
    if (r.canceled || !r.filePaths[0]) return { ok: false, canceled: true };
    let obj;
    try { obj = JSON.parse(fs.readFileSync(r.filePaths[0], 'utf8')); } catch { return { ok: false, error: '文件不是有效的 JSON' }; }
    const res = config.importData(obj);
    if (res.ok) { applyAutostart(config.get().autostart); send('config', config.public()); buildTray(); weather.refreshAll(true); }
    return { ...res, config: config.public() };
  });
  ipcMain.handle('settings:shortcut', (_e, where, on) => {
    const file = shortcutPath(where);
    try {
      if (on) { if (!writeShortcut(where)) throw new Error('创建失败'); }
      else if (fs.existsSync(file)) fs.unlinkSync(file);
      return { ok: true, shortcuts: shortcutStatus() };
    } catch (e) { return { ok: false, error: e.message, shortcuts: shortcutStatus() }; }
  });
  ipcMain.handle('settings:save', (_e, patch) => {
    const { qweatherKey, ...rest } = patch;
    const sig = () => JSON.stringify([config.get().locations.map(l => [l.id, l.lat, l.lon, l.region]), config.get().homeId, config.get().qweather.host, config.get().weights, config.get().providers]);
    const before = sig();
    config.set(rest);
    if (qweatherKey !== undefined) config.setQWeatherKey(qweatherKey);
    if ('autostart' in rest) applyAutostart(rest.autostart);
    const after = sig();
    send('config', config.public());
    buildTray();
    if (before !== after || qweatherKey !== undefined) weather.refreshAll(true);
    else weather.emit('update', weather.state());
    return config.public();
  });
  ipcMain.handle('settings:search', async (_e, q) => {
    try { return { ok: true, results: await weather.search(q) }; } catch (e) { return { ok: false, error: e.message }; }
  });
  ipcMain.handle('settings:test-qweather', async (_e, { host, key }) => {
    const cfg = { host: host || config.get().qweather.host, key: key || config.getQWeatherKey() };
    try { return await qw.test(cfg); } catch (e) { return { ok: false, error: e.message, status: e.status }; }
  });
  ipcMain.on('open-external', (_e, url) => { if (/^https:\/\//.test(url)) shell.openExternal(url); });
  ipcMain.handle('open-data-dir', () => shell.openPath(app.getPath('userData')));
  ipcMain.handle('copy-diagnostics', () => {
    const { clipboard } = require('electron');
    const text = diagnostics(); clipboard.writeText(text); log('diagnostics copied');
    return { ok: true, chars: text.length };
  });
}

function shortcutPath(where) {
  const dir = where === 'desktop' ? app.getPath('desktop')
    : path.join(app.getPath('appData'), 'Microsoft', 'Windows', 'Start Menu', 'Programs');
  return path.join(dir, 'Glass Weather.lnk');
}
function writeShortcut(where) {
  const file = shortcutPath(where);
  fs.mkdirSync(path.dirname(file), { recursive: true });
  return shell.writeShortcutLink(file, fs.existsSync(file) ? 'replace' : 'create', {
    target: process.execPath,
    args: app.isPackaged ? '' : `"${path.resolve(app.getAppPath())}"`,
    cwd: app.isPackaged ? path.dirname(process.execPath) : path.resolve(app.getAppPath()),
    icon: icoPath, iconIndex: 0, appUserModelId: APP_ID, description: 'Glass Weather 液态玻璃天气小组件',
  });
}

// The program folder may have moved (or the app was updated): re-point autostart and existing shortcuts at this copy.
// Only repair what is broken: a shortcut whose target no longer exists (the folder was moved / an old version was
// removed). A shortcut pointing at another working copy (installed + dev build side by side) is left alone.
function repairLaunchPaths() {
  if (ISOLATED) return;
  if (config.get().autostart) {
    const s = app.getLoginItemSettings(app.isPackaged ? {} : { path: process.execPath, args: [path.resolve(app.getAppPath())] });
    if (!s.openAtLogin) applyAutostart(true);
  }
  for (const where of ['startmenu', 'desktop']) {
    const file = shortcutPath(where);
    if (!fs.existsSync(file)) continue;
    try {
      const target = shell.readShortcutLink(file).target;
      if (target && fs.existsSync(target)) continue;
      writeShortcut(where); log('repaired shortcut', where);
    } catch (e) { log('shortcut repair failed', where, e); }
  }
}

function shortcutStatus() {
  return { desktop: fs.existsSync(shortcutPath('desktop')), startmenu: fs.existsSync(shortcutPath('startmenu')) };
}

function debugSnapshot() {
  // Saves what the widget renders (glass + UI) for verification; the window itself is hidden from screen capture.
  const out = path.join(process.cwd(), 'debug');
  fs.mkdirSync(out, { recursive: true });
  const shot = (name) => widget.webContents.capturePage().then(img => fs.writeFileSync(path.join(out, `${name}.png`), img.toPNG()));
  const log = (...m) => fs.appendFileSync(path.join(out, 'log.txt'), m.join(' ') + '\n');
  const steps = [
    [7000, () => shot('compact')],
    [7300, () => widget.webContents.executeJavaScript(`document.querySelector('.dots i[data-idx="1"]').click()`)],
    [8200, () => shot('dot-switched')],
    [8400, () => { widget.close(); log('after close: destroyed=', widget ? widget.isDestroyed() : 'null', 'visible=', isShown()); }],
    [8800, () => { toggleWidget(); log('after tray toggle: visible=', isShown()); }],
    [9000, () => send('debug', 'expand')],
    [11000, () => shot('expanded')],
    [12600, () => log('config.locations=', JSON.stringify(config.get().locations.map(l => [l.id, l.name, l.kind])), 'homeId=', config.get().homeId)],
    [13000, () => app.quit()],
  ];
  if (args.includes('--debug-settings')) {
    steps.push([2000, () => openSettings()]);
    steps.push([5000, () => settingsWin.webContents.capturePage().then(img => fs.writeFileSync(path.join(out, 'settings1.png'), img.toPNG()))]);
    steps.push([4000, () => settingsWin.webContents.executeJavaScript(`document.querySelector('[data-tab=coord]').click(); const i = document.querySelector('#cPair'); i.value = '22°17′N 114°10′E'; i.dispatchEvent(new Event('input')); window.scrollTo(0, 0)`)]);
    steps.push([5200, () => settingsWin.webContents.executeJavaScript('window.scrollTo(0, 99999)')]);
    steps.push([6000, () => settingsWin.webContents.capturePage().then(img => fs.writeFileSync(path.join(out, 'settings2.png'), img.toPNG()))]);
    steps.push([6400, () => settingsWin.webContents.executeJavaScript(`document.querySelector('#qwState').scrollIntoView({block:'start'}); window.scrollBy(0, -60)`)]);
    steps.push([6900, () => settingsWin.webContents.capturePage().then(img => fs.writeFileSync(path.join(out, 'settings-qw.png'), img.toPNG()))]);
    steps.push([7300, () => settingsWin.webContents.executeJavaScript(`document.querySelector('#srcLoc').scrollIntoView({block:'start'}); window.scrollBy(0, -50)`)]);
    steps.push([7800, () => settingsWin.webContents.capturePage().then(img => fs.writeFileSync(path.join(out, 'settings-src.png'), img.toPNG()))]);
    steps.push([8200, () => settingsWin.webContents.executeJavaScript(`window.scrollTo(0, 99999)`)]);
    steps.push([8700, () => settingsWin.webContents.capturePage().then(img => fs.writeFileSync(path.join(out, 'settings-other.png'), img.toPNG()))]);
  }
  for (const [t, fn] of steps) setTimeout(fn, t);
}

// launching again (shortcut / Start menu) while running just brings the widget back
// A second launch normally just shows the widget. `electron . --snapshot` (developer aid) instead makes the RUNNING
// instance capture itself — the widget is excluded from normal screenshots — and log its state to main.log.
app.on('second-instance', (_e, argv) => {
  if (argv.includes('--snapshot')) { selfSnapshot(); return; }
  if (argv.includes('--reset-position')) { log('reset position from command line'); resetPosition(); return; }
  if (argv.includes('--show')) { toggleWidget(true); return; }
  if (argv.includes('--hide')) { toggleWidget(false); return; }
  const lockArg = argv.find(a => a.startsWith('--position-locked='));
  if (lockArg) { setOption({ positionLocked: lockArg.endsWith('=on') }); return; }
  const ctArg = argv.find(a => a.startsWith('--click-through='));
  if (ctArg) { setOption({ clickThrough: ctArg.endsWith('=on') }); return; }
  const layerArg = argv.find(a => a.startsWith('--layer='));
  if (layerArg) { log('layer from command line', layerArg); setLayer(layerArg.slice(8)); return; }
  log('second-instance -> show');
  toggleWidget(true);
});

function selfSnapshot() {
  const dir = app.getPath('userData');
  const st = { visible: isShown(), bounds: widget && !widget.isDestroyed() ? widget.getBounds() : null,
    interactive, cursorInside, layer: currentLayer(), positionLocked: config.get().positionLocked, clickThrough: config.get().clickThrough, expanded: config.get().expanded, tray: !!tray && !tray.isDestroyed(),
    settingsOpen: !!(settingsWin && !settingsWin.isDestroyed()), displays: screen.getAllDisplays().map(d => d.bounds), cursor: screen.getCursorScreenPoint(),
    cityIndex: config.get().cityIndex, dragging, lifted: liftedForDesktop, hover: lastHover, regions: !!hitRegions,
    alwaysOnTop: widget && !widget.isDestroyed() ? widget.isAlwaysOnTop() : null, topmost: desktopLayer.isTopmost(widget), desktopForeground: desktopLayer.foregroundIsDesktop() };
  log('snapshot state', st);
  try { fs.writeFileSync(path.join(dir, 'state.json'), JSON.stringify({ t: Date.now(), ...st })); } catch {}
  const shot = (win, name) => win && !win.isDestroyed() && win.webContents.capturePage()
    .then(img => { fs.writeFileSync(path.join(dir, `snapshot-${name}.png`), img.toPNG()); log('snapshot saved', name); })
    .catch(e => log('snapshot failed', name, e));
  shot(widget, 'widget'); shot(settingsWin, 'settings');
  if (widget && !widget.isDestroyed()) widget.webContents.executeJavaScript('JSON.stringify({ ready: !!window.__gwReady, html: document.body.innerText.slice(0, 300) })')
    .then(r => log('widget dom', r)).catch(e => log('widget dom failed', e));
}
app.on('before-quit', () => { quitting = true; });

// forward renderer warnings/errors and hangs to main.log
function watchContents(win, name) {
  win.webContents.on('console-message', (e) => { if (e.level === 'warning' || e.level === 'error') log(`[${name}] ${e.level}:`, e.message, `${(e.sourceId || '').split('/').pop()}:${e.lineNumber}`); });
  win.webContents.on('did-fail-load', (_e, code, desc) => log(`[${name}] did-fail-load`, code, desc));
  win.on('unresponsive', () => log(`[${name}] unresponsive`));
  win.on('responsive', () => log(`[${name}] responsive again`));
}

app.whenReady().then(() => {
  if (!gotLock) return;
  app.setAppUserModelId(APP_ID);
  config = new Config();
  log('config', JSON.stringify({ fresh: config.fresh, recovered: config.recovered, unreadable: config.unreadable, locations: config.get().locations.length }), ...config.loadLog);
  if (config.unreadable) {
    // the file exists but can't be read right now (e.g. scanned at boot): keep retrying, never overwrite it
    const started = Date.now();
    const t = setInterval(() => {
      if (config.retryLoad()) {
        clearInterval(t);
        log('config readable again', ...config.loadLog.slice(-1));
        send('config', config.public()); buildTray(); weather.refreshAll(true);
      } else if (Date.now() - started > 10 * 60e3) { clearInterval(t); log('config still unreadable after 10 min'); }
    }, 2000);
  }
  weather = new WeatherService({
    getConfig: () => config.get(),
    getQWeather: () => config.qweather(),
    cachePath: path.join(app.getPath('userData'), 'weather-cache.json'),
  });
  weather.on('update', broadcastWeather);

  const step = (name, fn) => { try { fn(); log('ok', name); } catch (e) { log('FAILED', name, e); } };
  step('icon', () => { icoPath = writeIco(path.join(app.getPath('userData'), 'icon.ico')); });
  step('ipc', setupIpc);
  step('launch paths', repairLaunchPaths);
  step('capture', setupCapture);
  step('widget', createWidget);
  step('tray', buildTray);
  step('tray hint', showTrayHintOnce);
  step('cursor poll', startCursorPoll);
  step('desktop layer watch', watchDesktopHost);
  step('weather', () => weather.start());

  if (!ISOLATED) globalShortcut.register('Control+Alt+W', () => toggleWidget());

  powerMonitor.on('suspend', () => send('capture', false));
  powerMonitor.on('lock-screen', () => send('capture', false));
  const wake = () => { if (isShown()) send('capture', true); setTimeout(() => weather.refreshAll(false), 5000); };
  powerMonitor.on('resume', wake);
  powerMonitor.on('unlock-screen', wake);
  screen.on('display-metrics-changed', () => send('display-changed', displayInfo()));

  // first run only when there was no config at all (not when it merely couldn't be read)
  if (config.fresh && !DEBUG_SNAPSHOT) setTimeout(openSettings, 800);
  if (DEBUG_SNAPSHOT) {
    if (args.includes('--debug-bg')) {
      // colourful test pattern behind the widget, to judge refraction/dispersion
      const b = widget.getBounds();
      const bg = new BrowserWindow({ x: b.x - 60, y: b.y - 40, width: b.width + 120, height: b.height + 80, frame: false, show: true, focusable: false });
      bg.loadURL('data:text/html,' + encodeURIComponent(`<body style="margin:0;height:100vh;background:
        repeating-linear-gradient(90deg,rgba(0,0,0,.85) 0 3px,transparent 3px 40px),
        repeating-linear-gradient(0deg,rgba(255,255,255,.7) 0 2px,transparent 2px 40px),
        linear-gradient(135deg,#ff5e62,#ff9966 25%,#ffd86f 45%,#56ccf2 70%,#7f53ac);
        font:bold 44px sans-serif;color:#123"><div style="position:absolute;top:120px;left:100px">液态玻璃 Liquid Glass 23°</div></body>`));
    }
    debugSnapshot();
  }
});

app.on('window-all-closed', () => { /* keep running in the tray */ });
app.on('will-quit', () => globalShortcut.unregisterAll());
