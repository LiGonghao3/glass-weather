// "On the desktop" window layer (Windows): the widget sits directly above the desktop (wallpaper + icons) and below
// every normal window, like Rainmeter's "On Desktop" position.
//
// How (no window ownership tricks — making Progman the owner broke hit-testing on Windows 11, so clicks fell through):
//  - normally the widget is inserted in the z-order right above the desktop window (Progman), see placeAboveDesktop();
//  - while the desktop itself is the foreground window (Win+D, the "show desktop" corner, clicking the wallpaper),
//    the caller lifts the widget to the top so it stays visible and clickable, and puts it back once another window
//    becomes active (see foregroundIsDesktop()).
let api = null;
function load() {
  if (api !== null) return api;
  api = false;
  if (process.platform !== 'win32') return api;
  try {
    const koffi = require('koffi');
    const u = koffi.load('user32.dll');
    api = {
      koffi,
      FindWindowW: u.func('void* __stdcall FindWindowW(str16 cls, str16 name)'),
      GetWindow: u.func('void* __stdcall GetWindow(void* hwnd, uint cmd)'),
      GetForegroundWindow: u.func('void* __stdcall GetForegroundWindow()'),
      GetClassNameW: u.func('int __stdcall GetClassNameW(void* hwnd, _Out_ uint16_t* buf, int max)'),
      SetWindowPos: u.func('bool __stdcall SetWindowPos(void* hwnd, void* after, int x, int y, int cx, int cy, uint flags)'),
      SetWindowLongPtrW: u.func('intptr __stdcall SetWindowLongPtrW(void* hwnd, int index, intptr value)'),
      GetAsyncKeyState: u.func('int16 __stdcall GetAsyncKeyState(int vkey)'),
      GetWindowLongW: u.func('int32 __stdcall GetWindowLongW(void* hwnd, int index)'),
      GetSystemMetrics: u.func('int __stdcall GetSystemMetrics(int index)'),
    };
  } catch (e) { api = false; module.exports.loadError = e; }
  return api;
}

const GW_HWNDPREV = 3, GWLP_HWNDPARENT = -8;
const SWP = { NOSIZE: 0x1, NOMOVE: 0x2, NOACTIVATE: 0x10, NOOWNERZORDER: 0x200 };
const FLAGS = SWP.NOMOVE | SWP.NOSIZE | SWP.NOACTIVATE | SWP.NOOWNERZORDER;

function hwndOf(win) {
  const b = win.getNativeWindowHandle();
  return b.length >= 8 ? b.readBigUInt64LE(0) : BigInt(b.readUInt32LE(0));
}
const addr = (a, p) => (p ? BigInt(a.koffi.address(p)) : 0n);
const ptr = (a, n) => a.koffi.as(n, 'void*');

function className(a, p) {
  if (!p) return '';
  const buf = new Uint16Array(64);
  const n = a.GetClassNameW(p, buf, 64);
  return String.fromCharCode(...buf.slice(0, Math.max(0, n)));
}

function supported() { return !!load(); }

// true while the desktop itself is the active window (Win+D, "show desktop", a click on the wallpaper)
function foregroundIsDesktop() {
  const a = load(); if (!a) return false;
  const c = className(a, a.GetForegroundWindow());
  return c === 'Progman' || c === 'WorkerW';
}

// put the widget right above the desktop window: below every normal window, above wallpaper and icons
function placeAboveDesktop(win) {
  const a = load(); if (!a || !win || win.isDestroyed()) return false;
  const me = hwndOf(win);
  const progman = a.FindWindowW('Progman', null); if (!progman) return false;
  const above = addr(a, a.GetWindow(progman, GW_HWNDPREV));   // the window directly above the desktop
  if (above === me) return true;                               // already there
  // SetWindowPos(me, X) places us directly BELOW X, i.e. between that window and the desktop
  return above ? a.SetWindowPos(ptr(a, me), ptr(a, above), 0, 0, 0, 0, FLAGS) : false;
}

// undo the earlier "owned by the desktop" approach on windows that still carry it
function clearOwner(win) {
  const a = load(); if (!a || !win || win.isDestroyed()) return false;
  a.SetWindowLongPtrW(ptr(a, hwndOf(win)), GWLP_HWNDPARENT, 0);
  return true;
}

// is the (primary) mouse button physically down right now? null when unknown (non-Windows / no FFI)
function primaryButtonDown() {
  const a = load(); if (!a) return null;
  const swapped = a.GetSystemMetrics(23) !== 0;            // SM_SWAPBUTTON: left-handed mouse
  return (a.GetAsyncKeyState(swapped ? 0x02 : 0x01) & 0x8000) !== 0;
}

// the window's REAL topmost state (WS_EX_TOPMOST), independent of what Electron thinks
function isTopmost(win) {
  const a = load(); if (!a || !win || win.isDestroyed()) return null;
  return (a.GetWindowLongW(ptr(a, hwndOf(win)), -20) & 0x8) !== 0;
}

module.exports = { supported, foregroundIsDesktop, placeAboveDesktop, clearOwner, primaryButtonDown, isTopmost, loadError: null };
