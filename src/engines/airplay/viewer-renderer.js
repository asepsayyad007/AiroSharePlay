// Adapted from TwinDesk shared/airplay/viewer-renderer.js (GPL-3.0).
// Decodes H.264 (WebCodecs VideoDecoder -> zero-copy WebGL2 GPU texture + VSync presentation)
// and AAC-ELD / AAC-LC (WebCodecs AudioDecoder) or ALAC (alac.js), streamed over WebSocket.
'use strict';

const LEAD = 0.06;
const MUSIC_LEAD = 0.3;
const snd = { ctx: null, gain: null, dec: null, alac: null, key: '', next: 0, seq: -1, broken: false, music: false, muted: false, off: false, vol: null, bad: 0 };

function ensureAudioContext(rate) {
  if (!snd.ctx) {
    snd.ctx = new AudioContext({ latencyHint: snd.music ? 'playback' : 'interactive', sampleRate: rate || 44100 });
    snd.gain = snd.ctx.createGain();
    snd.gain.connect(snd.ctx.destination);
    applyGain();
  }
  if (snd.ctx.state === 'suspended') {
    snd.ctx.resume().catch(() => {});
  }
  return snd.ctx;
}

ensureAudioContext(44100);
document.addEventListener('pointerdown', () => ensureAudioContext(44100));
document.addEventListener('keydown', () => ensureAudioContext(44100));

function audioDecoder(ct, spf) {
  if (snd.dec) { try { snd.dec.close(); } catch (_) {} }
  snd.dec = null;
  snd.key = `${ct}/${spf}`;
  if (ct === 2) { snd.alac = new window.Alac.AlacDecoder({ frameLength: spf || 352 }); return; }
  if (typeof AudioDecoder === 'undefined') { snd.broken = true; return; }
  snd.dec = new AudioDecoder({
    output: (a) => {
      try {
        const n = a.numberOfFrames;
        const planes = [];
        for (let i = 0; i < Math.min(a.numberOfChannels, 2); i++) {
          const p = new Float32Array(n);
          a.copyTo(p, { planeIndex: i, format: 'f32-planar' });
          planes.push(p);
        }
        play(planes, a.sampleRate);
      } finally { a.close(); }
    },
    error: (e) => { console.warn('[airplay] audio', e && e.message); snd.dec = null; },
  });
  const asc = ct === 4 ? [0x12, 0x10] : spf === 512 ? [0xf8, 0xe8, 0x40, 0x00] : [0xf8, 0xe8, 0x50, 0x00];
  snd.dec.configure({ codec: 'mp4a.40.2', sampleRate: 44100, numberOfChannels: 2, description: new Uint8Array(asc) });
}

function play(planes, rate) {
  const c = ensureAudioContext(rate);
  if (c.state === 'suspended') return;
  const n = planes[0].length;
  const buf = c.createBuffer(planes.length, n, rate);
  planes.forEach((p, i) => buf.copyToChannel(p, i));
  const lead = snd.music ? MUSIC_LEAD : LEAD;
  const now = c.currentTime;
  if (snd.next < now || snd.next > now + lead * 5) snd.next = now + lead;
  const src = c.createBufferSource();
  src.buffer = buf;
  src.connect(snd.gain);
  src.start(snd.next);
  snd.next += buf.duration;
}

function audio(m) {
  if (snd.broken) return;
  if (snd.seq >= 0) {
    const d = (m.seq - snd.seq) & 0xffff;
    if (d === 0 || (d > 0x8000 && 0x10000 - d < 64)) return;
  }
  snd.seq = m.seq;
  const ct = m.ct || 8;
  const spf = m.spf || (ct === 2 ? 352 : ct === 4 ? 1024 : 480);
  try {
    if (snd.key !== `${ct}/${spf}` || (ct !== 2 && (!snd.dec || snd.dec.state === 'closed'))) audioDecoder(ct, spf);
    if (ct === 2) {
      try { play(snd.alac.decode(m.data), 44100); } catch (e) { if (++snd.bad === 1) console.warn('[airplay] alac:', e.message); }
    } else {
      snd.dec.decode(new EncodedAudioChunk({ type: 'key', timestamp: 0, data: m.data }));
    }
  } catch (e) {
    console.warn('[airplay] no sound:', e.message);
    snd.broken = true;
  }
}

function volume(db) {
  snd.vol = !(db > -144) ? 0 : db >= 0 ? 1 : Math.pow(10, Math.max(db, -30) / 20);
  applyGain();
}
function applyGain() {
  if (snd.gain) snd.gain.gain.value = snd.muted || snd.off ? 0 : (snd.vol != null ? snd.vol : 1);
}

const bar = {
  mute: document.getElementById('mute'),
  stop: document.getElementById('stop'),
};

let idleTimer = 0;
function awake() {
  document.body.classList.remove('idle');
  clearTimeout(idleTimer);
  idleTimer = setTimeout(() => {
    if (!document.getElementById('bar').matches(':hover')) document.body.classList.add('idle');
    else awake();
  }, 2200);
}
document.addEventListener('mousemove', awake);
document.addEventListener('keydown', awake);
awake();

const isStandalone = !!((window.chrome && window.chrome.webview) || new URLSearchParams(location.search).has('standalone'));
function postHost(msg) {
  if (!isStandalone) return;
  sendCtrl(msg);
}

function toggleFull() {
  if (isStandalone) { postHost({ t: 'fullscreen', mode: 'toggle' }); return; }
  if (!document.fullscreenElement) document.documentElement.requestFullscreen().catch(() => {});
  else document.exitFullscreen().catch(() => {});
}
document.addEventListener('keydown', (e) => {
  if (e.key === 'F11' && !snd.music) { e.preventDefault(); toggleFull(); }
  else if (e.key === 'Escape' && isStandalone) { postHost({ t: 'fullscreen', mode: 'exit' }); }
});
document.getElementById('c').addEventListener('dblclick', () => { if (!snd.music) toggleFull(); });

bar.mute.addEventListener('click', () => {
  snd.muted = !snd.muted;
  bar.mute.classList.toggle('is', snd.muted);
  bar.mute.title = snd.muted ? 'Audio muted' : 'Audio';
  applyGain();
});

const canvas = document.getElementById('c');
const wait = document.getElementById('wait');
const waitTitle = document.getElementById('wait-title');
const waitSub = document.getElementById('wait-sub');
const artImg = document.getElementById('art');

// Zero-copy WebGL2 GPU texture presenter (falls back to 2D canvas if needed).
function createPresenter(cvs) {
  const gl = cvs.getContext('webgl2', { alpha: false, desynchronized: true, antialias: false, depth: false, stencil: false, powerPreference: 'high-performance' });
  if (gl) {
    const vs = gl.createShader(gl.VERTEX_SHADER);
    gl.shaderSource(vs, '#version 300 es\nconst vec2 p[4]=vec2[](vec2(-1,-1),vec2(1,-1),vec2(-1,1),vec2(1,1));out vec2 uv;void main(){vec2 v=p[gl_VertexID];uv=vec2((v.x+1.0)*0.5,1.0-(v.y+1.0)*0.5);gl_Position=vec4(v,0,1);}');
    gl.compileShader(vs);
    const fs = gl.createShader(gl.FRAGMENT_SHADER);
    gl.shaderSource(fs, '#version 300 es\nprecision mediump float;uniform sampler2D t;in vec2 uv;out vec4 o;void main(){o=texture(t,uv);}');
    gl.compileShader(fs);
    const prog = gl.createProgram();
    gl.attachShader(prog, vs); gl.attachShader(prog, fs); gl.linkProgram(prog);
    gl.useProgram(prog);
    const tex = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D, tex);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    return (frame) => {
      gl.viewport(0, 0, cvs.width, cvs.height);
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, frame);
      gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
    };
  }
  const ctx2d = cvs.getContext('2d', { alpha: false, desynchronized: true });
  return (frame) => ctx2d.drawImage(frame, 0, 0);
}

const presentFrame = createPresenter(canvas);

let dec = null;
let cfg = null;
let needKey = true;
let frameSeq = 0;
let loggedDraw = false;
let loggedDecode = false;

function presentNow(f) {
  try {
    if (canvas.width !== f.displayWidth || canvas.height !== f.displayHeight) {
      canvas.width = f.displayWidth;
      canvas.height = f.displayHeight;
      postHost({ t: 'resize', w: f.displayWidth, h: f.displayHeight });
    }
    presentFrame(f);
    wait.hidden = true;
    if (!loggedDraw) {
      loggedDraw = true;
      postHost({ t: 'diag', msg: `first frame rendered ${f.displayWidth}x${f.displayHeight}` });
    }
  } finally {
    try { f.close(); } catch (_) {}
  }
}

function makeDecoder() {
  if (dec) { try { dec.close(); } catch (_) {} }
  if (typeof VideoDecoder === 'undefined') {
    postHost({ t: 'diag', msg: 'VideoDecoder missing' });
    return;
  }
  dec = new VideoDecoder({
    output: presentNow,
    error: (e) => {
      const m = (e && e.message) || String(e);
      console.warn('[airplay] decoder', m);
      postHost({ t: 'diag', msg: `decoder error: ${m}` });
      dec = null;
      needKey = true;
    },
  });
  try {
    dec.configure({ codec: cfg.codec, description: cfg.avcC, optimizeForLatency: true, hardwareAcceleration: 'prefer-hardware' });
  } catch (_) {
    dec.configure({ codec: cfg.codec, description: cfg.avcC, optimizeForLatency: true, hardwareAcceleration: 'no-preference' });
  }
  needKey = true;
  frameSeq = 0;
  loggedDecode = false;
  loggedDraw = false;
}

function handleJson(m) {
  if (m.t === 'mode') {
    snd.music = !m.mirroring;
    snd.seq = -1;
    snd.next = 0;
    ensureAudioContext(44100);
    document.body.classList.toggle('music', snd.music);
    document.title = m.name ? `AirPlay · ${m.name}` : 'AirPlay';
    wait.hidden = false;
    waitTitle.textContent = m.text || (snd.music ? (m.name || 'AirPlay Audio') : 'Waiting for the picture…');
    waitSub.textContent = m.sub || '';
    if (!snd.music) { artImg.classList.remove('has'); artImg.removeAttribute('src'); }
    postHost({ t: 'mode', mirroring: !!m.mirroring, name: m.name || '' });
  } else if (m.t === 'mute') {
    snd.off = !!m.on;
    applyGain();
  } else if (m.t === 'config') {
    const raw = Uint8Array.from(atob(m.avcC), (ch) => ch.charCodeAt(0));
    cfg = { codec: m.codec, avcC: raw };
    try { makeDecoder(); postHost({ t: 'diag', msg: `configured ${m.codec}` }); } catch (e) { postHost({ t: 'diag', msg: `configure failed: ${e.message}` }); dec = null; }
  } else if (m.t === 'volume') {
    volume(m.db);
  } else if (m.t === 'meta') {
    if (snd.music) {
      waitTitle.textContent = m.title || 'AirPlay Audio';
      waitSub.textContent = [m.artist, m.album].filter(Boolean).join(' — ');
    }
  } else if (m.t === 'art') {
    if (m.dataUrl) { artImg.src = m.dataUrl; artImg.classList.add('has'); }
    else { artImg.classList.remove('has'); artImg.removeAttribute('src'); }
  } else if (m.t === 'flush') {
    snd.seq = -1;
    snd.next = 0;
  } else if (m.t === 'end') {
    if (dec) { try { dec.close(); } catch (_) {} dec = null; }
    cfg = null;
    needKey = true;
    frameSeq = 0;
    document.body.classList.remove('music');
    document.title = 'AirPlay';
    artImg.classList.remove('has');
    wait.hidden = false;
    waitTitle.textContent = m.text || 'Waiting for AirPlay…';
    waitSub.textContent = m.sub || 'On your iPhone, iPad, or Mac, open Screen Mirroring and choose this PC.';
    postHost({ t: 'end' });
  }
}

let ws = null;
function sendCtrl(msg) {
  if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(msg));
}
bar.stop.addEventListener('click', () => {
  sendCtrl({ t: 'stop' });
  fetch('/stop', { method: 'POST', keepalive: true }).catch(() => {});
});

function connect() {
  const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
  ws = new WebSocket(`${proto}//${location.host}/ws`);
  ws.binaryType = 'arraybuffer';
  ws.onmessage = (ev) => {
    if (typeof ev.data === 'string') {
      try { handleJson(JSON.parse(ev.data)); } catch (_) {}
      return;
    }
    const buf = new Uint8Array(ev.data);
    if (!buf.length) return;
    if (buf[0] === 0x02 && buf.length > 2) {
      if (!cfg) return;
      if (!dec || dec.state === 'closed') { try { makeDecoder(); } catch (_) { return; } }
      const key = buf[1] === 1;
      if (needKey && !key) return;
      needKey = false;
      if (dec.decodeQueueSize > 24 && !key) { needKey = true; return; }
      try {
        if (!loggedDecode) {
          loggedDecode = true;
          postHost({ t: 'diag', msg: `decoding first frame key=${key} len=${buf.length - 2}` });
        }
        dec.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp: (frameSeq++) * 16667, data: buf.subarray(2) }));
      } catch (e) { postHost({ t: 'diag', msg: `decode throw: ${e.message}` }); needKey = true; }
    } else if (buf[0] === 0x03 && buf.length > 6) {
      const ct = buf[1];
      const spf = (buf[2] << 8) | buf[3];
      const seq = (buf[4] << 8) | buf[5];
      audio({ ct, spf, seq, data: buf.subarray(6) });
    }
  };
  ws.onclose = () => {
    wait.hidden = false;
    waitTitle.textContent = 'Reconnecting…';
    waitSub.textContent = '';
    setTimeout(connect, 1000);
  };
}
connect();
