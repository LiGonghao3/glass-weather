// Crash-safe file writes shared by config and caches.
const fs = require('fs');
const crypto = require('crypto');

const sleepSync = (ms) => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);

// Write to a temp sibling, fsync, then rename over the target, so a crash leaves either the old or the new file.
// Windows quirks: antivirus/indexer can hold the target for a moment (EPERM/EBUSY/EACCES → retry with backoff), and
// virtualised/redirected folders can refuse renames (EXDEV). As a last resort the temp file is copied over the target.
function writeFileAtomic(file, text) {
  const tmp = `${file}.tmp-${crypto.randomBytes(4).toString('hex')}`;
  const fd = fs.openSync(tmp, 'w');
  try { fs.writeSync(fd, text); fs.fsyncSync(fd); } finally { fs.closeSync(fd); }
  let delay = 20;
  for (let i = 0; ; i++) {
    try { fs.renameSync(tmp, file); return; }
    catch (e) {
      const transient = ['EPERM', 'EBUSY', 'EACCES'].includes(e.code);
      if (!transient && e.code !== 'EXDEV') { try { fs.unlinkSync(tmp); } catch {} throw e; }
      if (e.code === 'EXDEV' || i >= 8) {
        try { fs.copyFileSync(tmp, file); } finally { try { fs.unlinkSync(tmp); } catch {} }
        return;
      }
      sleepSync(delay); delay = Math.min(delay * 2, 250);
    }
  }
}

module.exports = { writeFileAtomic };
