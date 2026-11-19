// Liquid glass renderer (WebGL2).
// Pipeline: crop the live screen capture to this window -> separable gaussian blur (half res)
// -> composite: rounded-rect SDF, lens refraction at the bezel, RGB dispersion, specular rim, shadow.
// All shape math is in window CSS pixels with y pointing down.

const VS = `#version 300 es
in vec2 aPos; out vec2 vUv;
void main(){ vUv = aPos*0.5+0.5; gl_Position = vec4(aPos,0.,1.); }`;

// Pass 1: copy the part of the screen behind the window into a texture (window space, y-down rows flipped for GL).
const FS_CROP = `#version 300 es
precision highp float;
in vec2 vUv; out vec4 o;
uniform sampler2D uScreen; uniform vec2 uWin; uniform vec2 uWinPos; uniform vec4 uDisp; uniform float uHasSrc;
void main(){
  vec2 p = vec2(vUv.x, 1.0 - vUv.y) * uWin;            // window css px, y-down
  vec2 uv = (uWinPos + p - uDisp.xy) / uDisp.zw;          // display uv, y-down (video rows are top-first)
  vec3 c = texture(uScreen, clamp(uv, vec2(0.0005), vec2(0.9995))).rgb;
  o = vec4(mix(vec3(0.16,0.18,0.22), c, uHasSrc), 1.0);
}`;

const FS_BLUR = `#version 300 es
precision highp float;
in vec2 vUv; out vec4 o;
uniform sampler2D uTex; uniform vec2 uDir; uniform float uSigma; uniform float uStep;
void main(){
  if (uSigma < 0.3) { o = texture(uTex, vUv); return; }
  vec3 acc = vec3(0.); float wsum = 0.;
  for (int i = -12; i <= 12; i++) {
    float x = float(i) * uStep;
    float w = exp(-0.5 * x * x / (uSigma * uSigma));
    acc += texture(uTex, vUv + uDir * x).rgb * w; wsum += w;
  }
  o = vec4(acc / wsum, 1.);
}`;

const FS_GLASS = `#version 300 es
precision highp float;
in vec2 vUv; out vec4 o;
uniform sampler2D uBlur;     // blurred background, window space
uniform sampler2D uSharp;    // unblurred background (used toward the rim)
uniform vec2 uWin;           // window size css px
uniform vec2 uCenter;        // card center (css px, deformed)
uniform vec2 uHalf;          // card half size
uniform vec2 uScale;         // jelly stretch
uniform float uRadius, uBezel, uRefract, uDispersion, uTint, uOpacity, uDark;

float sdRound(vec2 p, vec2 b, float r){
  vec2 q = abs(p) - b + r;
  return length(max(q, 0.)) + min(max(q.x, q.y), 0.) - r;
}
float sdf(vec2 p){ return sdRound((p - uCenter) / uScale, uHalf, uRadius) * min(uScale.x, uScale.y); }
float gSharp = 0.0;
vec3 bg(vec2 p){ vec2 uv = vec2(p.x / uWin.x, 1.0 - p.y / uWin.y); return mix(texture(uBlur, uv).rgb, texture(uSharp, uv).rgb, gSharp); }

void main(){
  vec2 p = vec2(vUv.x, 1.0 - vUv.y) * uWin;
  float d = sdf(p);
  float aa = 0.8;
  float inside = 1.0 - smoothstep(-aa, aa, d);

  // soft drop shadow outside the card
  float ds = sdf(p - vec2(0., 6.));
  float shadow = (1.0 - inside) * 0.22 * exp(-max(ds, 0.) / 11.0) * smoothstep(-6., 4., ds);

  if (inside <= 0.0) { o = vec4(0., 0., 0., shadow * uOpacity); return; }

  // outward normal from the SDF gradient
  vec2 e = vec2(1.0, 0.0);
  vec2 n = normalize(vec2(sdf(p + e.xy) - sdf(p - e.xy), sdf(p + e.yx) - sdf(p - e.yx)) + 1e-6);

  // lens profile: 0 deep inside, rising steeply toward the rim
  float t = clamp(-d / uBezel, 0., 1.);          // 1 at bezel inner edge, 0 at rim
  float edge = pow(1.0 - t, 1.6);
  float disp = uRefract * uBezel * 0.95 * edge;
  gSharp = smoothstep(0.0, 0.85, edge) * 0.85;   // rim shows crisp refracted content, centre stays frosted

  // refraction bends rays toward the centre; RGB use slightly different indices -> dispersion
  float k = uDispersion;
  vec3 col;
  col.r = bg(p - n * disp * (1.0 - k)).r;
  col.g = bg(p - n * disp).g;
  col.b = bg(p - n * disp * (1.0 + k)).b;

  // saturation boost + tint + adaptive darkening on bright backgrounds (keeps white text readable)
  float lum = dot(col, vec3(0.2126, 0.7152, 0.0722));
  col = mix(vec3(lum), col, 1.18);
  col = mix(col, vec3(1.0), uTint);
  col *= 1.0 - uDark * smoothstep(0.45, 0.95, lum);

  // specular rim: bright top-left, faint bottom-right, plus inner bezel glow
  vec2 L = normalize(vec2(-0.6, -0.8));
  float rim = smoothstep(1.6, 0.0, abs(d + 1.0));   // thin line hugging the rim
  float facing = max(dot(n, L), 0.0), back = max(dot(n, -L), 0.0);
  float spec = rim * (0.12 + 0.75 * pow(facing, 1.5) + 0.35 * pow(back, 2.0));
  float glow = edge * (0.10 * facing + 0.04);
  col += vec3(spec + glow);

  o = vec4(col * inside * uOpacity, inside * uOpacity);
}`;

function compile(gl, type, src) {
  const s = gl.createShader(type);
  gl.shaderSource(s, src); gl.compileShader(s);
  if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(s));
  return s;
}
function program(gl, fs) {
  const p = gl.createProgram();
  gl.attachShader(p, compile(gl, gl.VERTEX_SHADER, VS));
  gl.attachShader(p, compile(gl, gl.FRAGMENT_SHADER, fs));
  gl.bindAttribLocation(p, 0, 'aPos');
  gl.linkProgram(p);
  if (!gl.getProgramParameter(p, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(p));
  const u = {};
  const n = gl.getProgramParameter(p, gl.ACTIVE_UNIFORMS);
  for (let i = 0; i < n; i++) { const info = gl.getActiveUniform(p, i); u[info.name] = gl.getUniformLocation(p, info.name); }
  return { p, u };
}

export class Glass {
  constructor(canvas, { preserve = false } = {}) {
    this.canvas = canvas;
    const gl = canvas.getContext('webgl2', { alpha: true, premultipliedAlpha: true, antialias: false, preserveDrawingBuffer: preserve });
    if (!gl) throw new Error('WebGL2 不可用');
    this.gl = gl;
    this.crop = program(gl, FS_CROP);
    this.blur = program(gl, FS_BLUR);
    this.glass = program(gl, FS_GLASS);
    const vb = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, vb);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);
    this.screenTex = this.tex();
    this.fbos = [];
    this.video = null;
    this.disp = { x: 0, y: 0, width: 1, height: 1 };
    this.params = { blur: 4, refraction: 1, dispersion: 0.14, tint: 0.07, dark: 0.35 };
  }

  tex() {
    const gl = this.gl, t = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D, t);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, 1, 1, 0, gl.RGBA, gl.UNSIGNED_BYTE, new Uint8Array([40, 44, 52, 255]));
    return t;
  }

  ensureFbos(w, h) {
    if (this.fbos.length && this.fboW === w && this.fboH === h) return;
    const gl = this.gl;
    for (const f of this.fbos) { gl.deleteFramebuffer(f.fb); gl.deleteTexture(f.tex); }
    this.fbos = [0, 1, 2].map(() => {
      const tex = this.tex();
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA8, w, h, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
      const fb = gl.createFramebuffer();
      gl.bindFramebuffer(gl.FRAMEBUFFER, fb);
      gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, tex, 0);
      return { fb, tex };
    });
    this.fboW = w; this.fboH = h;
  }

  setSource(video, displayBounds) { this.video = video; this.disp = displayBounds; this.hasSrc = !!video; }
  setParams(p) { Object.assign(this.params, p); }

  // card: {cx, cy, hw, hh, r, sx, sy}; winPos: {x, y} screen DIP; extraDispersion from drag velocity
  render({ card, winPos, opacity = 1, extraDispersion = 0, newFrame = true }) {
    const gl = this.gl, c = this.canvas;
    const dpr = window.devicePixelRatio || 1;
    const W = c.clientWidth, H = c.clientHeight;
    const pw = Math.round(W * dpr), ph = Math.round(H * dpr);
    if (c.width !== pw || c.height !== ph) { c.width = pw; c.height = ph; }
    const bw = Math.max(2, Math.round(W * dpr * 0.5)), bh = Math.max(2, Math.round(H * dpr * 0.5));
    this.ensureFbos(bw, bh);

    // upload newest capture frame
    const v = this.video;
    const live = v && v.readyState >= 2 && v.videoWidth > 0;
    if (live && newFrame) {
      gl.bindTexture(gl.TEXTURE_2D, this.screenTex);
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, v);
    }

    gl.disable(gl.BLEND);
    // crop
    gl.bindFramebuffer(gl.FRAMEBUFFER, this.fbos[2].fb);
    gl.viewport(0, 0, bw, bh);
    gl.useProgram(this.crop.p);
    gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, this.screenTex);
    gl.uniform1i(this.crop.u.uScreen, 0);
    gl.uniform2f(this.crop.u.uWin, W, H);
    gl.uniform2f(this.crop.u.uWinPos, winPos.x, winPos.y);
    gl.uniform4f(this.crop.u.uDisp, this.disp.x, this.disp.y, this.disp.width, this.disp.height);
    gl.uniform1f(this.crop.u.uHasSrc, live ? 1 : 0);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);

    // blur H then V (sigma in half-res texels)
    const sigma = this.params.blur * dpr * 0.5;
    gl.useProgram(this.blur.p);
    gl.uniform1f(this.blur.u.uSigma, sigma);
    gl.uniform1f(this.blur.u.uStep, Math.max(1, sigma / 5));
    gl.bindFramebuffer(gl.FRAMEBUFFER, this.fbos[1].fb);
    gl.bindTexture(gl.TEXTURE_2D, this.fbos[2].tex);
    gl.uniform2f(this.blur.u.uDir, 1 / bw, 0);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
    gl.bindFramebuffer(gl.FRAMEBUFFER, this.fbos[0].fb);
    gl.bindTexture(gl.TEXTURE_2D, this.fbos[1].tex);
    gl.uniform2f(this.blur.u.uDir, 0, 1 / bh);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);

    // composite
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    gl.viewport(0, 0, pw, ph);
    gl.clearColor(0, 0, 0, 0); gl.clear(gl.COLOR_BUFFER_BIT);
    const g = this.glass.u, P = this.params;
    gl.useProgram(this.glass.p);
    gl.bindTexture(gl.TEXTURE_2D, this.fbos[0].tex);
    gl.uniform1i(g.uBlur, 0);
    gl.activeTexture(gl.TEXTURE1); gl.bindTexture(gl.TEXTURE_2D, this.fbos[2].tex);
    gl.uniform1i(g.uSharp, 1);
    gl.activeTexture(gl.TEXTURE0);
    gl.uniform2f(g.uWin, W, H);
    gl.uniform2f(g.uCenter, card.cx, card.cy);
    gl.uniform2f(g.uHalf, card.hw, card.hh);
    gl.uniform2f(g.uScale, card.sx || 1, card.sy || 1);
    gl.uniform1f(g.uRadius, card.r);
    gl.uniform1f(g.uBezel, 26);
    gl.uniform1f(g.uRefract, P.refraction);
    gl.uniform1f(g.uDispersion, P.dispersion + extraDispersion);
    gl.uniform1f(g.uTint, P.tint);
    gl.uniform1f(g.uDark, P.dark);
    gl.uniform1f(g.uOpacity, opacity);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
  }
}
