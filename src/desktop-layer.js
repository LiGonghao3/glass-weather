// "On the desktop" window layer (Windows): the widget sits directly above the wallpaper and desktop icons, below every
// normal window, and stays visible on "Show desktop" (Win+D) — like Rainmeter's "On Desktop" position.
// How: make the desktop window (Progman) the OWNER of our window. Owned windows always stay above their owner and are
// not minimized with other apps, while any normal window brought to the front covers them.
// Explorer restarts recreate Progman, so callers re-check `desktopHost()` periodically and re-attach.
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
      SetWindowLongPtrW: u.func('intptr __stdcall SetWindowLongPtrW(void* hwnd, int index, intptr value)'),
      GetWindowLongPtrW: u.func('intptr __stdcall GetWindowLongPtrW(void* hwnd, int index)'),
      SetWindowPos: u.func('bool __stdcall SetWindowPos(void* hwnd, intptr after, int x, int y, int cx, int cy, uint flags)'),
      IsWindow: u.func('bool __stdcall IsWindow(void* hwnd)'),
    };
  } catch (e) { api = false; module.exports.loadError = e; }
  return api;
}

const GWLP_HWNDPARENT = -8;
const HWND_BOTTOM = 1;
const SWP = { NOSIZE: 0x1, NOMOVE: 0x2, NOACTIVATE: 0x10, NOOWNERZORDER: 0x200 };

const hwndOf = (win) => {
  const b = win.getNativeWindowHandle();
  return b.length >= 8 ? b.readBigUInt64LE(0) : BigInt(b.readUInt32LE(0));
};
const asPtr = (a, v) => (typeof v === 'bigint' ? a.koffi.as(v, 'void*') : v);

function supported() { return !!load(); }

// the desktop window's handle as a number (0 if not found); changes when Explorer restarts
function desktopHost() {
  const a = load(); if (!a) return 0n;
  const p = a.FindWindowW('Progman', null);
  return p ? BigInt(a.koffi.address(p)) : 0n;
}

function setOwner(win, owner) {
  const a = load(); if (!a || !win || win.isDestroyed()) return false;
  const h = hwndOf(win);
  a.SetWindowLongPtrW(a.koffi.as(h, 'void*'), GWLP_HWNDPARENT, owner);
  return true;
}

// attach to the desktop and drop to the bottom of the z-order (still above the owner = above the desktop)
function attach(win) {
  const a = load(); if (!a || !win || win.isDestroyed()) return false;
  const host = desktopHost(); if (!host) return false;
  setOwner(win, host);
  a.SetWindowPos(asPtr(a, hwndOf(win)), HWND_BOTTOM, 0, 0, 0, 0, SWP.NOMOVE | SWP.NOSIZE | SWP.NOACTIVATE | SWP.NOOWNERZORDER);
  return true;
}

// keep it under every normal window (an owned window can't go below its owner, so this never hides it)
function toBottom(win) {
  const a = load(); if (!a || !win || win.isDestroyed()) return false;
  return a.SetWindowPos(asPtr(a, hwndOf(win)), HWND_BOTTOM, 0, 0, 0, 0, SWP.NOMOVE | SWP.NOSIZE | SWP.NOACTIVATE | SWP.NOOWNERZORDER);
}

function detach(win) { return setOwner(win, 0n); }

function ownerOf(win) {
  const a = load(); if (!a || !win || win.isDestroyed()) return 0n;
  return BigInt(a.GetWindowLongPtrW(asPtr(a, hwndOf(win)), GWLP_HWNDPARENT));
}

module.exports = { supported, desktopHost, attach, detach, toBottom, ownerOf, loadError: null };
