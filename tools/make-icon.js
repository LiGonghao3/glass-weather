// Writes build/icon.ico (16–256 px) from the procedural app icon. Run with: electron tools/make-icon.js
const { app } = require('electron');
const path = require('path');
app.whenReady().then(() => {
  const out = path.join(__dirname, '..', 'build', 'icon.ico');
  require('fs').mkdirSync(path.dirname(out), { recursive: true });
  require('../src/icon').writeIco(out);
  console.log('wrote', out);
  app.quit();
});
