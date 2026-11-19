// Render the existing Electron template against the same synthetic cache used by the native preview.
const { app, BrowserWindow } = require('electron');
const fs = require('node:fs');
const path = require('node:path');

const parse = key => process.argv.find(a => a.startsWith(key + '='))?.slice(key.length + 1);
const profile = parse('--profile');
const output = parse('--shot');
if (!profile || !output) throw new Error('Use --profile and --shot with isolated directories');
fs.mkdirSync(profile, { recursive: true });
fs.mkdirSync(output, { recursive: true });
app.setPath('userData', profile);
app.setPath('sessionData', profile);
app.commandLine.appendSwitch('force-device-scale-factor', '1');
app.commandLine.appendSwitch('disable-background-networking');
app.commandLine.appendSwitch('enable-unsafe-swiftshader');
app.on('window-all-closed', () => {});

app.whenReady().then(async () => {
  const bounds = {};
  for (const [name, expanded] of [['compact', false], ['expanded', true]]) {
    const height = (expanded ? 600 : 176) + 56;
    const window = new BrowserWindow({
      width: 396, height, show: false, transparent: true, frame: false, useContentSize: true, backgroundColor: '#00000000',
      webPreferences: { offscreen: true, sandbox: false, contextIsolation: false,
        preload: path.join(__dirname, 'widget-reference-preload.cjs'),
        additionalArguments: [expanded ? '--fixture-expanded' : '--fixture-compact'] },
    });
    try {
      await window.loadFile(path.join(__dirname, '../../src/renderer/index.html'));
      await window.webContents.executeJavaScript(
        'new Promise(r => { function ready() { if (document.querySelector(".temp")) requestAnimationFrame(() => requestAnimationFrame(r)); else requestAnimationFrame(ready); } ready(); })');
      const selectors = ['#card', '.place', '.dots', '.temp', '.bigicon', '.cond', '.nowcast', '.metrics', '.minute', '.minute .bars',
        '.minute .axis', '.hourly', '.hourly .row', '.hourly .h', '.hourly .ic', '.hourly .h b', '.hourly .h em',
        '.daily', '.daily .d', '.details', '.details > div', '.foot', '.iconbtn'];
      bounds[name] = await window.webContents.executeJavaScript(JSON.stringify(selectors) +
        '.map(s => { const {x,y,width,height} = document.querySelector(s).getBoundingClientRect(); return [s,x,y,width,height]; })');
      const image = await window.webContents.capturePage();
      fs.writeFileSync(path.join(output, name + '.png'), image.toPNG());
      if (expanded) {
        await window.webContents.executeJavaScript(
          'document.querySelector(".more").scrollTop = document.querySelector(".more").scrollHeight; new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)))');
        const bottom = await window.webContents.capturePage();
        fs.writeFileSync(path.join(output, 'expanded-scrolled.png'), bottom.toPNG());
      }
    } finally { window.destroy(); }
  }
  fs.writeFileSync(path.join(output, 'bounds.json'), JSON.stringify(bounds, null, 2));
  app.exit(0);
}).catch(error => { console.error(error); app.exit(1); });
