// Coordinate parsing: decimal degrees, degrees-minutes, degrees-minutes-seconds,
// with N/S/E/W, 北纬/南纬/东经/西经, symbols ° ' " ′ ″ or 度 分 秒, full-width punctuation.
// Works in the browser (window.Coords) and in Node (module.exports) for tests.
(function (root) {
  function normalize(s) {
    return String(s || '')
      .replace(/[！-～]/g, (c) => String.fromCharCode(c.charCodeAt(0) - 0xFEE0)) // full-width -> ASCII
      .replace(/[′’‘`´]/g, "'").replace(/[″“”]/g, '"').replace(/''/g, '"')
      .replace(/度/g, '°').replace(/分/g, "'").replace(/秒/g, '"')
      .replace(/北纬/g, ' N ').replace(/南纬/g, ' S ').replace(/东经/g, ' E ').replace(/西经/g, ' W ')
      .replace(/[，、;；|]/g, ',')
      .trim();
  }

  // numbers -> decimal degrees
  function combine(nums, neg) {
    const [d, m = 0, s = 0] = nums.map(Number);
    if (nums.length > 3 || m < 0 || m >= 60 || s < 0 || s >= 60) return null;
    if ((nums.length > 1) && !Number.isInteger(d)) return null;
    const v = Math.abs(d) + m / 60 + s / 3600;
    return (neg || d < 0 || Object.is(d, -0)) ? -v : v;
  }

  // a single angle; axis 'lat' | 'lon' | undefined
  function parseAngle(input, axis) {
    const s = normalize(input).toUpperCase();
    if (!s) return { error: '为空' };
    const hemi = (s.match(/[NSEW]/g) || []);
    if (hemi.length > 1) return { error: '包含多个方向字母' };
    const h = hemi[0];
    if (h && axis === 'lat' && /[EW]/.test(h)) return { error: '纬度只能是 N/S（北纬/南纬）' };
    if (h && axis === 'lon' && /[NS]/.test(h)) return { error: '经度只能是 E/W（东经/西经）' };
    const nums = s.replace(/[NSEW]/g, ' ').match(/-?\d+(?:\.\d+)?/g);
    if (!nums) return { error: '没有找到数字' };
    const v = combine(nums, h === 'S' || h === 'W');
    if (v == null) return { error: '分或秒超出范围（应小于 60）' };
    const max = axis === 'lat' || h === 'N' || h === 'S' ? 90 : 180;
    if (Math.abs(v) > max) return { error: `超出范围（±${max}）` };
    return { value: v, axis: h ? (/[NS]/.test(h) ? 'lat' : 'lon') : axis };
  }

  // "23.13, 113.35" | "23°7'45\"N 113°15'52\"E" | "东经113°15′52″ 北纬23°7′45″" | "23 7 45 113 15 52"
  function parsePair(input) {
    const s = normalize(input).toUpperCase();
    if (!s) return { error: '为空' };
    let parts;
    if (s.includes(',')) {
      parts = s.split(',').map((x) => x.trim()).filter(Boolean);
    } else if ((s.match(/[NSEW]/g) || []).length === 2) {
      // split at the hemisphere letters: both prefixes ("N.. E..") or both suffixes ("..N ..E")
      const i = /^[NSEW]/.test(s) ? s.slice(1).search(/[NSEW]/) + 1 : s.search(/[NSEW]/) + 1;
      parts = [s.slice(0, i), s.slice(i)];
    } else {
      const nums = s.match(/-?\d+(?:\.\d+)?/g) || [];
      if (nums.length === 2 || nums.length === 4 || nums.length === 6) {
        const k = nums.length / 2;
        parts = [nums.slice(0, k).join(' '), nums.slice(k).join(' ')];
      } else return { error: '无法拆分成纬度和经度，请用逗号分隔' };
    }
    if (parts.length !== 2) return { error: '应该是两个数值：纬度, 经度' };
    let a = parseAngle(parts[0]), b = parseAngle(parts[1]);
    if (a.error) return { error: '第一个值' + a.error };
    if (b.error) return { error: '第二个值' + b.error };
    // explicit hemisphere letters may put longitude first
    if (a.axis === 'lon' || b.axis === 'lat') [a, b] = [b, a];
    if (Math.abs(a.value) > 90) return { error: '纬度超出 ±90，是不是经纬度写反了？' };
    if (Math.abs(b.value) > 180) return { error: '经度超出 ±180' };
    return { lat: a.value, lon: b.value };
  }

  function toDms(v, axis) {
    const h = axis === 'lat' ? (v >= 0 ? 'N' : 'S') : (v >= 0 ? 'E' : 'W');
    let a = Math.abs(v), d = Math.floor(a), m = Math.floor((a - d) * 60), s = ((a - d) * 60 - m) * 60;
    if (s >= 59.95) { s = 0; m += 1; } if (m >= 60) { m = 0; d += 1; }
    return `${d}°${m}′${s.toFixed(1)}″${h}`;
  }

  const api = { parseAngle, parsePair, toDms };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  else root.Coords = api;
})(typeof window !== 'undefined' ? window : globalThis);
