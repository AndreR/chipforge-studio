// ChipForge .sng Web Player — main-thread controller, desktop-parity VFD canvases and Canvas 2D scope stage.
import { VfdLine, VFD_CYAN, VFD_AMBER, VFD_AMBER_SOFT, VFD_RED, VFD_ICE, VFD_WHITE } from "./vfd.js";
import { createLibraryController } from "./catalog.js";

const REGS_PER_CHIP = 25;
const DEMOS = [
  { id: "piano", name: "Hamburger Ratsmusik (2-SID)", url: "./demos/hamburger_ratsmusik_2sid.sng" },
  { id: "march", name: "Chiptune March (1-SID)", url: "./demos/chiptune_march.sng" }
];
const WASM_URL = "./pkg/chipforge_sng_wasm_bg.wasm";
const MAX_HASH_B64_LEN = 24000;
const MAX_SNG_BYTES = 2 * 1024 * 1024;
const MAX_ZIP_BYTES = 32 * 1024 * 1024;
const MAX_MD5_BYTES = 16 * 1024 * 1024;
const MAX_ZIP_TOTAL_EXTRACTED = 64 * 1024 * 1024;
const MAX_ZIP_ENTRIES = 512;
const REMOTE_FETCH_TIMEOUT_MS = 15000;
const HVSC_API_VERSION_URL = "https://hvsc.de/api/v2/version";
const HVSC_API_ALLOWED_ORIGINS = new Set(["https://hvsc.de", "https://www.hvsc.de"]);
const HVSC_API_PATH = "/api/v2/version";
const HVSC_API_CACHE_KEY = "hvsc_api_v2";
const HVSC_API_FAIL_KEY = "hvsc_api_v2_fail";
const HVSC_API_TTL_MS = 24 * 60 * 60 * 1000;
const HVSC_API_FAIL_COOLDOWN_MS = 10 * 60 * 1000;
const HVSC_API_MAX_BYTES = 16 * 1024;
const HVSC_API_TIMEOUT_MS = 10000;

let hvscApiMemoryCache = null; // { version, origin, baseUrl, pathPrefix, checkedAt }
let hvscApiInflight = null;
let hvscApiLastFailAt = 0;
let hvscApiLastFailErr = "";

function isDisallowedHvscHost(hostname) {
  const h = hostname.toLowerCase().replace(/\.+$/, "");
  if (!h || h === "localhost" || h.endsWith(".localhost") || h.endsWith(".local")) return true;
  if (h.startsWith("[") || h.includes(":")) return true; // IPv6 literal
  if (/^\d{1,3}(\.\d{1,3}){3}$/.test(h)) return true; // IPv4 literal
  return false;
}

function validateHvscUnpackedUrl(rawUrl) {
  if (typeof rawUrl !== "string") return null;
  const trimmed = rawUrl.trim();
  if (!trimmed || /[\u0000-\u001f\u007f\\]/.test(trimmed)) return null;
  try {
    const schemeEnd = trimmed.indexOf("://");
    if (schemeEnd < 0) return null;
    const rawPathStart = trimmed.indexOf("/", schemeEnd + 3);
    if (rawPathStart >= 0) {
      const rawPath = trimmed.slice(rawPathStart);
      if (rawPath.split("/").some((s) => {
        const lower = s.toLowerCase();
        return s === "." || s === ".." || lower.includes("%2e") || lower.includes("%2f") || lower.includes("%5c");
      })) return null;
    }
    const u = new URL(trimmed);
    if (u.protocol !== "https:") return null;
    if (u.port !== "" || isDisallowedHvscHost(u.hostname)) return null;
    if (u.username || u.password || u.search || u.hash) return null;
    if (!u.pathname.endsWith("/")) u.pathname += "/";
    if (u.pathname.length <= 1) return null; // require a non-root path prefix
    if (u.pathname.split("/").some((s) => s === "." || s === "..")) return null;
    return { origin: u.origin, baseUrl: u.href, pathPrefix: u.pathname };
  } catch {
    return null;
  }
}

function isAllowedHvscMirrorUrl(rawUrl, mirror) {
  if (!mirror || typeof rawUrl !== "string") return false;
  try {
    const u = new URL(rawUrl);
    return u.protocol === "https:" && u.origin === mirror.origin && u.pathname.startsWith(mirror.pathPrefix);
  } catch {
    return false;
  }
}

function isAllowedHvscApiUrl(rawUrl) {
  try {
    const u = new URL(rawUrl);
    return u.protocol === "https:" && HVSC_API_ALLOWED_ORIGINS.has(u.origin) && u.pathname === HVSC_API_PATH;
  } catch {
    return false;
  }
}

async function readHvscApiMetaKey(key) {
  const db = await openSonglengthsDb();
  if (!db) return null;
  return new Promise((resolve) => {
    try {
      const req = db.transaction("meta", "readonly").objectStore("meta").get(key);
      req.onsuccess = () => resolve(req.result || null);
      req.onerror = () => resolve(null);
    } catch {
      resolve(null);
    }
  });
}

async function writeHvscApiMetaKey(key, value) {
  const db = await openSonglengthsDb();
  if (!db) return;
  await new Promise((resolve) => {
    try {
      const tx = db.transaction("meta", "readwrite");
      tx.objectStore("meta").put(value, key);
      tx.oncomplete = () => resolve();
      tx.onerror = () => resolve();
      tx.onabort = () => resolve();
    } catch {
      resolve();
    }
  });
}

async function readCachedHvscApiInfo() {
  if (hvscApiMemoryCache) return hvscApiMemoryCache;
  const saved = await readHvscApiMetaKey(HVSC_API_CACHE_KEY);
  if (!saved || typeof saved !== "object") return null;
  const validated = validateHvscUnpackedUrl(saved.baseUrl);
  if (!validated || typeof saved.version !== "number" || !Number.isInteger(saved.version) || saved.version <= 0) {
    return null;
  }
  const now = Date.now();
  const checkedAt =
    typeof saved.checkedAt === "number" && Number.isFinite(saved.checkedAt) && saved.checkedAt > 0 && saved.checkedAt <= now + HVSC_API_TTL_MS
      ? saved.checkedAt
      : 0;
  hvscApiMemoryCache = { version: saved.version, ...validated, checkedAt };
  return hvscApiMemoryCache;
}

async function writeCachedHvscApiInfo(info) {
  hvscApiMemoryCache = info;
  await writeHvscApiMetaKey(HVSC_API_CACHE_KEY, {
    version: info.version,
    baseUrl: info.baseUrl,
    checkedAt: info.checkedAt
  });
}

/**
 * Resolves the official HVSC v2 API (https://hvsc.de/api/v2/version), cached for 24h in IndexedDB
 * so the API is contacted at most once per day. Never called automatically on page load.
 */
function resolveHvscApi() {
  if (hvscApiInflight) return hvscApiInflight;

  hvscApiInflight = (async () => {
    try {
      const cached = await readCachedHvscApiInfo();
      const now = Date.now();
      const fresh = Boolean(cached && cached.checkedAt > 0 && now - cached.checkedAt < HVSC_API_TTL_MS);
      if (fresh) return cached;

      if (!hvscApiLastFailAt) {
        const savedFail = await readHvscApiMetaKey(HVSC_API_FAIL_KEY);
        if (savedFail && typeof savedFail.ts === "number" && Number.isFinite(savedFail.ts) && savedFail.ts > 0 && savedFail.ts <= now + HVSC_API_FAIL_COOLDOWN_MS) {
          hvscApiLastFailAt = savedFail.ts;
          hvscApiLastFailErr = typeof savedFail.err === "string" ? savedFail.err : "";
        }
      }
      if (hvscApiLastFailAt > 0 && now - hvscApiLastFailAt < HVSC_API_FAIL_COOLDOWN_MS) {
        if (cached) return cached;
        throw new Error(hvscApiLastFailErr || t("hvscApiError", "Could not reach the HVSC API ({0}).").replace("{0}", "cooldown"));
      }

      try {
        const fetchOpts = { referrerPolicy: "no-referrer" };
        if (typeof AbortSignal !== "undefined" && AbortSignal.timeout) {
          fetchOpts.signal = AbortSignal.timeout(HVSC_API_TIMEOUT_MS);
        }
        const resp = await fetch(HVSC_API_VERSION_URL, fetchOpts);
        if (!resp.ok) {
          throw new Error(t("hvscApiError", "Could not reach the HVSC API ({0}).").replace("{0}", String(resp.status)));
        }
        if (resp.url && !isAllowedHvscApiUrl(resp.url)) {
          throw new Error(t("hvscRedirectBlocked", "Blocked unexpected redirect outside the HVSC mirror."));
        }
        const buf = await readResponseWithLimit(resp, HVSC_API_MAX_BYTES);
        const data = JSON.parse(new TextDecoder("utf-8", { fatal: false }).decode(buf));
        const version = data?.version;
        const mirror = validateHvscUnpackedUrl(data?.unpackedUrl);
        if (typeof version !== "number" || !Number.isInteger(version) || version <= 0 || !mirror) {
          throw new Error(t("hvscApiError", "Could not reach the HVSC API ({0}).").replace("{0}", "invalid payload"));
        }
        hvscApiLastFailAt = 0;
        hvscApiLastFailErr = "";
        const info = { version, ...mirror, checkedAt: Date.now() };
        await writeCachedHvscApiInfo(info);
        await writeHvscApiMetaKey(HVSC_API_FAIL_KEY, { ts: 0, err: "" });
        return info;
      } catch (err) {
        const msg = err?.message || String(err);
        hvscApiLastFailAt = Date.now();
        hvscApiLastFailErr = msg;
        await writeHvscApiMetaKey(HVSC_API_FAIL_KEY, { ts: hvscApiLastFailAt, err: msg });
        if (cached) return cached;
        throw err;
      }
    } finally {
      hvscApiInflight = null;
    }
  })();

  return hvscApiInflight;
}
const PAL_CLOCK_HZ = 985248;
const NTSC_CLOCK_HZ = 1022727;
const SEEK_STEP_SEC = 5;

// Same palette as ChipForge.Gui VoiceScopeStrip.DefaultTraceColors.
const VOICE_COLORS = [
  "#3DD6C6", "#FF7A90", "#B6E35A",
  "#8F8CFF", "#FFB25B", "#5CC8FF",
  "#F07CE8", "#7BE0A0", "#FFD866"
];
const BUS_COLOR = "#5CC8FF";
const MASTER_COLOR = "#F59E0B";
const NOTE_NAMES = ["C-", "C#", "D-", "D#", "E-", "F-", "F#", "G-", "G#", "A-", "A#", "B-"];
const WAVE_BITS = [
  ["TRI", "T", 0x10],
  ["SAW", "S", 0x20],
  ["PLS", "P", 0x40],
  ["NOI", "N", 0x80],
  ["SYN", "Y", 0x02],
  ["RNG", "R", 0x04]
];
const CHIP_ADDR = [0xD400, 0xD420, 0xD440];

// ---------- small helpers ----------
const $ = (id) => document.getElementById(id);
const hex = (v, n) => (v >>> 0).toString(16).toUpperCase().padStart(n, "0");
const clamp = (v, a, b) => Math.min(b, Math.max(a, v));

function fmtClock(sec, cs) {
  const s = Math.max(0, sec || 0);
  const m = Math.floor(s / 60);
  const r = s - m * 60;
  const whole = Math.floor(r);
  const base = `${String(m).padStart(2, "0")}:${String(whole).padStart(2, "0")}`;
  return cs ? `${base}.${String(Math.floor((r - whole) * 100)).padStart(2, "0")}` : base;
}

/**
 * Turns a `<canvas class="vfd" data-w data-h data-c>` into a fixed-width 14-segment readout
 * (desktop `DrawBatched14Seg` port) and returns it; `setVfd` then only redraws on text changes.
 */
function resolveVfdColor(name) {
  if (name === "amber") return VFD_AMBER;
  if (name === "ice") return VFD_ICE;
  if (name === "red") return VFD_RED;
  return name || VFD_CYAN;
}

function initVfd(canvas, text = "") {
  const h = Number(canvas.dataset.h || 16);
  canvas._vfd = new VfdLine(canvas, { h, segH: Math.round(h * 0.74), fixedWidth: true });
  canvas._vfdColor = resolveVfdColor(canvas.dataset.c);
  canvas.setAttribute("role", "img");
  setVfd(canvas, text);
  return canvas;
}

function setVfd(canvas, text, color) {
  const w = Number(canvas.dataset.w || 0);
  const c = color || canvas._vfdColor;
  let t = String(text).toUpperCase();
  if (w && t.length < w) t = t.padStart(w, " ");
  if (canvas._vfdText === t && canvas._vfdActiveColor === c) return;
  canvas._vfdText = t;
  canvas._vfdActiveColor = c;
  canvas.setAttribute("aria-label", t.trim());
  canvas._vfd.set([{ k: "seg", s: t, n: w, c, pad: 0 }]);
}

/** Creates a VFD canvas element in code. */
function makeVfdCanvas(w, h, color, text = "", cls = "") {
  const c = document.createElement("canvas");
  c.className = `vfd ${cls}`.trim();
  c.dataset.w = String(w);
  c.dataset.h = String(h);
  if (color) c.dataset.c = color;
  return initVfd(c, text);
}

/** Turns a `<canvas class="tm-dot" data-cols data-c>` into a fixed-column 5x7 dot-matrix tube. */
const marqueeCanvases = [];
let marqueeActive = false;

function initDot(canvas, text = "") {
  const cols = Number(canvas.dataset.cols || 24);
  canvas._dotCols = cols;
  canvas._dotColor = resolveVfdColor(canvas.dataset.c);
  canvas._dot = new VfdLine(canvas, { h: 14, pitch: 1.25, fixedWidth: true });
  canvas._dotFull = "";
  canvas._dotOffset = -1;
  canvas._dotStartNow = 0;
  canvas.setAttribute("role", "img");
  marqueeCanvases.push(canvas);
  setDot(canvas, text);
  return canvas;
}

function setDot(canvas, text) {
  const s = String(text ?? "");
  if (canvas._dotFull === s) return;
  canvas._dotFull = s;
  canvas._dotOffset = 0;
  canvas._dotStartNow = performance.now();
  canvas.setAttribute("aria-label", s.trim());
  canvas._dot.set([{ k: "dot", s: s.slice(0, canvas._dotCols), n: canvas._dotCols, c: canvas._dotColor, pad: 0 }]);
  marqueeActive = marqueeCanvases.some((c) => c._dotFull.length > c._dotCols);
  if (marqueeActive) ensureFrame();
}

function updateMarquees(now) {
  if (!marqueeActive) return;
  for (const canvas of marqueeCanvases) {
    const full = canvas._dotFull;
    const cols = canvas._dotCols;
    if (full.length <= cols) continue;
    const maxOff = full.length - cols;
    const holdMs = 1800;
    const stepMs = 220;
    const scrollMs = maxOff * stepMs;
    const cycleMs = holdMs + scrollMs + holdMs;
    const t = (now - canvas._dotStartNow) % cycleMs;
    let off = 0;
    if (t <= holdMs) off = 0;
    else if (t <= holdMs + scrollMs) off = Math.min(maxOff, Math.floor((t - holdMs) / stepMs));
    else off = maxOff;
    if (off !== canvas._dotOffset) {
      canvas._dotOffset = off;
      canvas._dot.set([{ k: "dot", s: full.slice(off, off + cols), n: cols, c: canvas._dotColor, pad: 0 }]);
    }
  }
}

/** Creates a flexible-width composite VFD line (14-seg + 5x7 dot-matrix + annunciators). */
function makeVfdLine(h, cls = "", opts = {}) {
  const c = document.createElement("canvas");
  c.className = cls;
  c.setAttribute("role", "img");
  return new VfdLine(c, { h, ...opts });
}

function setText(node, text) {
  if (node._txt === text) return;
  node._txt = text;
  node.textContent = text;
}

function noteName(freqWord, clockHz) {
  if (!freqWord) return "---";
  const hz = (freqWord * clockHz) / 16777216;
  const midi = Math.round(69 + 12 * Math.log2(hz / 440));
  if (!Number.isFinite(midi) || midi < 0) return "---";
  const oct = clamp(Math.floor(midi / 12) - 1, 0, 9);
  return NOTE_NAMES[midi % 12] + oct;
}

function fmtHz(hz) {
  if (!(hz > 0)) return "--";
  return hz >= 1000 ? `${(hz / 1000).toFixed(1)}kHz` : `${Math.round(hz)}Hz`;
}

function ampToDb(a) {
  return a > 1e-6 ? 20 * Math.log10(a) : -120;
}

const UNSUPPORTED_EXT_ALLOWLIST = new Set(["mid", "midi", "prg", "mod", "xm"]);
const trackedOnce = new Set();
let goatCounterEndpoint = null;

// Optional GoatCounter cookieless event sender (no-op unless endpoint is configured; never sends song/file names).
function trackEvent(path) {
  if (!goatCounterEndpoint || navigator.doNotTrack === "1") return;
  try {
    fetch(`${goatCounterEndpoint}?p=${encodeURIComponent(path)}&e=true`, { method: "GET", mode: "no-cors", keepalive: true }).catch(() => {});
  } catch {
    // Analytics must never interrupt playback
  }
}

function trackOnce(path) {
  if (trackedOnce.has(path)) return;
  trackedOnce.add(path);
  trackEvent(path);
}

function speedSlug() {
  const ms = el.selMs.value === "-1" ? (currentMeta?.detectedMultispeed ?? 1) : Number(el.selMs.value);
  return ms === 0 ? "05x" : `${ms}x`;
}

function buildDspReportUrl(dspPct) {
  const n = currentMeta?.numSids || 1;
  const hw = `${n}x SID · ${isNtsc ? "NTSC" : "PAL"} · ${speedSlug()}`;
  const title = `[Web Player] High DSP load (${dspPct}%) on ${hw}`;
  const body = [
    "Related to #79 (lane-parallel SIMD multi-SID clocking).",
    "",
    "**Device model:** <!-- e.g. Pixel 6a, Galaxy A54, iPhone 13 -->",
    `**Measured DSP load:** ${dspPct}%`,
    `**Song profile:** ${hw}`,
    `**Audio sample rate:** ${sampleRate} Hz`,
    `**Viewport / DPR:** ${window.innerWidth}x${window.innerHeight} @ ${window.devicePixelRatio || 1}`,
    `**CPU cores (navigator.hardwareConcurrency):** ${navigator.hardwareConcurrency || "unknown"}`,
    `**User-Agent:** \`${navigator.userAgent}\``,
    "",
    "**Notes (stuttering / background behavior):**"
  ].join("\n");
  const q = new URLSearchParams({ title, labels: "performance,area:web-player", body });
  return `https://github.com/AndreR/chipforge-studio/issues/new?${q.toString()}`;
}

// ---------- canvas sizing (ResizeObserver, HiDPI) ----------
const canvasObserver = new ResizeObserver((entries) => {
  const dpr = Math.min(window.devicePixelRatio || 1, 2);
  for (const e of entries) {
    const c = e.target;
    const w = Math.max(1, Math.round(e.contentRect.width));
    const h = Math.max(1, Math.round(e.contentRect.height));
    c._w = w;
    c._h = h;
    c.width = Math.round(w * dpr);
    c.height = Math.round(h * dpr);
    c._dpr = dpr;
    c._dirty = true;
  }
  needsRedraw = true;
  ensureFrame();
});

function observeCanvas(c) {
  c._w = c.clientWidth || 1;
  c._h = c.clientHeight || 1;
  canvasObserver.observe(c);
  return c;
}

function beginCanvas(c) {
  const ctx = c.getContext("2d");
  const dpr = c._dpr || 1;
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, c._w, c._h);
  return ctx;
}

// ---------- drawing primitives ----------
/** Segmented VFD level meter (-36..0 dBFS): cyan, amber above -12 dB, red above -3 dB. */
function drawMeter(c, db) {
  if (!c._w) return;
  const ctx = beginCanvas(c);
  const w = c._w;
  const h = c._h;
  const segW = 4;
  const n = Math.max(4, Math.floor((w + 1) / (segW + 1)));
  const norm = clamp((db + 36) / 36, 0, 1);
  const lit = Math.round(norm * n);
  for (let i = 0; i < n; i++) {
    const segDb = -36 + ((i + 1) / n) * 36;
    const x = i * (segW + 1);
    if (i < lit) {
      ctx.fillStyle = segDb > -3 ? "#F87171" : segDb > -12 ? "#F59E0B" : "#3DD6C6";
    } else {
      ctx.fillStyle = "rgba(61, 214, 198, 0.08)";
    }
    ctx.fillRect(x, 0, segW, h);
  }
}

/** Desktop-style dual VFD bargraphs inside a SID chip card: 16-seg CUTOFF ($00..$FF) + 8-seg RES (0..F). */
function drawChipBars(c, fc11, res4, active, conflict) {
  if (!c || !c._w) return;
  const ctx = beginCanvas(c);
  const w = c._w;
  const h = c._h;
  const gap = 12;
  const resW = Math.min(84, Math.max(44, Math.round(w * 0.28)));
  const cutW = Math.max(48, w - resW - gap - 44);
  const lblFont = "700 8px Cascadia Mono, Consolas, monospace";
  ctx.font = lblFont;
  ctx.textBaseline = "middle";
  const midY = h * 0.5 + 0.5;

  const drawBar = (x0, bw, segs, norm, onCol) => {
    const segGap = 1.5;
    const sw = Math.max(2, (bw - segGap * (segs - 1)) / segs);
    const lit = active ? Math.round(clamp(norm, 0, 1) * segs) : 0;
    const barY = Math.max(1, Math.floor((h - 7) * 0.5));
    const barH = Math.min(7, h - 2);
    for (let i = 0; i < segs; i++) {
      const sx = x0 + i * (sw + segGap);
      ctx.fillStyle = i < lit ? onCol : "rgba(61, 214, 198, 0.09)";
      ctx.fillRect(sx, barY, sw, barH);
    }
  };

  ctx.fillStyle = "rgba(92, 142, 154, 0.85)";
  ctx.fillText("CUT", 0, midY);
  const cutX = 20;
  drawBar(cutX, cutW, 16, fc11 / 2047, conflict ? VFD_RED : VFD_CYAN);

  const resLblX = cutX + cutW + gap;
  ctx.fillStyle = "rgba(92, 142, 154, 0.85)";
  ctx.fillText("RES", resLblX, midY);
  drawBar(resLblX + 20, resW, 8, res4 / 15, VFD_AMBER);
}

/**
 * Rising-edge triggered oscilloscope trace with soft glow and smooth auto-gain.
 * `data[offset .. offset+len)` is chronological; the newest `view` samples after the trigger are shown.
 */
function drawScope(c, data, offset, len, view, color, state, muted, modOnly = false, modText = "") {
  if (!c._w) return;
  const ctx = beginCanvas(c);
  const w = c._w;
  const h = c._h;
  const mid = h / 2;

  ctx.strokeStyle = "rgba(255, 255, 255, 0.06)";
  ctx.lineWidth = 1;
  ctx.beginPath();
  ctx.moveTo(0, Math.round(mid) + 0.5);
  ctx.lineTo(w, Math.round(mid) + 0.5);
  ctx.stroke();

  if (data && len > 0) {
    const v = Math.min(view, len);
    let mean = 0;
    let valid = 0;
    for (let i = 0; i < len; i++) {
      const s = data[offset + i];
      if (Number.isFinite(s)) { mean += s; valid++; }
    }
    if (valid > 0) {
      mean /= valid;
      let pk = 0;
      for (let i = len - v; i < len; i++) {
        const s = data[offset + i];
        if (Number.isFinite(s)) pk = Math.max(pk, Math.abs(s - mean));
      }
      state.peak = Math.max(pk, Number.isFinite(state.peak) ? state.peak * 0.9 : 0);
      const gain = (h * 0.42) / Math.max(state.peak, 0.05);

      // Trigger: first rising crossing through the mean after the signal dipped below a hysteresis band.
      const hyst = state.peak * 0.08;
      let start = len - v;
      let armed = false;
      for (let i = 0; i <= len - v; i++) {
        const raw = data[offset + i];
        const s = Number.isFinite(raw) ? raw - mean : 0;
        if (s < -hyst) armed = true;
        else if (armed && s >= 0) { start = i; break; }
      }

      const pts = Math.min(w, v);
      ctx.beginPath();
      for (let p = 0; p < pts; p++) {
        const idx = offset + start + Math.floor((p / (pts - 1 || 1)) * (v - 1));
        const raw = data[idx];
        const s = Number.isFinite(raw) ? raw - mean : 0;
        const x = (p / (pts - 1 || 1)) * w;
        const y = mid - s * gain;
        if (p === 0) ctx.moveTo(x, y);
        else ctx.lineTo(x, y);
      }
      ctx.lineJoin = "round";
      ctx.lineCap = "round";
      ctx.strokeStyle = color;
      if (modOnly) ctx.setLineDash([5, 4]);
      const dim = muted ? 0.35 : modOnly ? 0.5 : 1;
      // Multi-pass CRT phosphor bloom (outer wash -> mid halo -> crisp beam -> subtle hot core)
      ctx.globalAlpha = 0.12 * dim;
      ctx.lineWidth = modOnly ? 5.0 : 8.5;
      ctx.stroke();
      ctx.globalAlpha = 0.28 * dim;
      ctx.lineWidth = modOnly ? 2.8 : 4.2;
      ctx.stroke();
      ctx.globalAlpha = (muted ? 0.35 : modOnly ? 0.62 : 0.96);
      ctx.lineWidth = modOnly ? 1.35 : 1.85;
      ctx.stroke();
      if (!muted && !modOnly && state.peak > 0.015) {
        ctx.globalAlpha = 0.42;
        ctx.strokeStyle = "#FFFFFF";
        ctx.lineWidth = 0.8;
        ctx.stroke();
      }
      if (modOnly) ctx.setLineDash([]);
      ctx.globalAlpha = 1;
    }
  }

  if (modText && h >= 32) {
    ctx.font = "600 9.5px Cascadia Mono, Consolas, monospace";
    ctx.textBaseline = "bottom";
    ctx.fillStyle = "rgba(255, 174, 62, 0.84)";
    ctx.fillText(modText, 7, h - 5);
  }
}

// ---------- DOM refs ----------
const el = {
  appShell: $("app-shell"),
  mobileTabs: $("mobile-tabs"),
  stage: $("stage"),
  songPillTitle: $("song-pill-title"),
  modePill: $("mode-pill"),
  playlistBadge: $("playlist-badge"),
  hwPillText: $("hw-pill-text"),
  engine: $("engine-status"),
  chipSummary: $("chip-summary"),
  voiceChips: $("voice-chips"),
  togSwap23: $("tog-swap23"),
  togBus: $("tog-bus"),
  togRoll: $("tog-roll"),
  togRta: $("tog-rta"),
  togRegs: $("tog-regs"),
  togNorm: $("tog-norm"),
  selSubtune: $("sel-subtune"),
  btnPal: $("btn-pal"),
  btnNtsc: $("btn-ntsc"),
  selMs: $("sel-ms"),
  selStereo: $("sel-stereo"),
  selLang: $("sel-lang"),
  tmSyncLamp: $("tm-sync-lamp"),
  tmSync: $("tm-sync"),
  tmTempoBtn: $("tm-tempo-btn"),
  tmBpm: $("tm-bpm"),
  tmClock: $("tm-clock"),
  tmPoly: $("tm-poly"),
  tmClipLamp: $("tm-clip-lamp"),
  tmPeakBtn: $("tm-peak-btn"),
  tmPeak: $("tm-peak"),
  tmPeakMeter: observeCanvas($("tm-peak-meter")),
  tmDsp: $("tm-dsp"),
  tmFps: $("tm-fps"),
  tmTitle: $("tm-title"),
  tmAuthor: $("tm-author"),
  tmCopy: $("tm-copy"),
  errorBanner: $("error-banner"),
  emptyState: $("empty-state"),
  live: $("live"),
  chipRow: $("chip-row"),
  voiceStage: $("voice-stage"),
  voiceGrid: $("voice-grid"),
  modBridges: observeCanvas($("mod-bridges")),
  busGrid: $("bus-grid"),
  bottomGrid: $("bottom-grid"),
  panelRoll: $("panel-roll"),
  panelSpectrum: $("panel-spectrum"),
  panelRegs: $("panel-regs"),
  masterScope: observeCanvas($("master-scope")),
  masterMeter: observeCanvas($("master-meter")),
  rollHead: $("roll-head"),
  pianoRoll: observeCanvas($("piano-roll")),
  spectrum: observeCanvas($("spectrum")),
  regs: $("regs"),
  btnStil: $("btn-stil"),
  btnShare: $("btn-share"),
  stilBackdrop: $("stil-backdrop"),
  stilModal: $("stil-modal"),
  stilPath: $("stil-path"),
  stilSource: $("stil-source"),
  stilBody: $("stil-body"),
  stilClose: $("stil-close"),
  btnWakeLock: $("btn-wakelock"),
  btnRestart: $("btn-restart"),
  btnPlay: $("btn-play"),
  btnPlayIcon: $("btn-play-icon"),
  btnStop: $("btn-stop"),
  btnNext: $("btn-next"),
  btnMute: $("btn-mute"),
  btnMuteIcon: $("btn-mute-icon"),
  volSlider: $("vol-slider"),
  tpDot: $("tp-dot"),
  tpTime: $("tp-time"),
  timeline: $("timeline"),
  tlTicks: $("tl-ticks"),
  tlSongLoop: $("tl-song-loop"),
  tlLoop: $("tl-loop"),
  tlHandleA: $("tl-handle-a"),
  tlHandleB: $("tl-handle-b"),
  tlProgress: $("tl-progress"),
  tlHead: $("tl-head"),
  seek: $("seek-slider"),
  btnLoop: $("btn-loop"),
  btnLoopA: $("btn-loop-a"),
  btnLoopB: $("btn-loop-b"),
  btnLoopClr: $("btn-loop-clr"),
  loopLabel: $("loop-range-label"),
  stState: $("st-state"),
  stText: $("st-text"),
  fileInput: $("sng-file-input"),
  btnLibrary: $("btn-library"),
  btnEmptyLibrary: $("btn-empty-library"),
  btnDemo: $("btn-demo"),
  btnEmptyDemo: $("btn-empty-demo"),
  btnEmptyDemo1: $("btn-empty-demo1"),
  dropOverlay: $("drop-overlay"),
  studioLink: $("studio-link"),
  dspReportLink: $("dsp-report-link"),
  feedbackTop: $("feedback-link-top"),
  feedbackFooter: $("feedback-link-footer"),
  metricsNote: $("metrics-note")
};

// ---------- state ----------
let audioCtx = null;
let workletNode = null;
let normGainNode = null;
let gainNode = null;
let masterVolume = 1.0;
let masterMuted = false;
let normEnabled = false;
let normGainDb = 0;
let normLastReport = null;
let normWorker = null;
let normJobSeq = 0;
let savedStereoMode = 2;

const SUPPORTED_LANGS = ["en", "de", "es", "fi", "fr", "hu", "it", "nl", "pl", "sv"];
let currentLang = "en";
let i18nDict = {};
function detectBrowserLang() {
  const nav = (navigator.language || "en").slice(0, 2).toLowerCase();
  return SUPPORTED_LANGS.includes(nav) ? nav : "en";
}
function t(key, fallback, ...args) {
  let s = (i18nDict && i18nDict[key]) || fallback;
  if (args.length) {
    s = s.replace(/\{(\d+)\}/g, (_, i) => (args[Number(i)] !== undefined ? String(args[Number(i)]) : `{${i}}`));
  }
  return s;
}
function applyI18nDom() {
  document.documentElement.lang = currentLang;
  if (el.selLang) el.selLang.value = currentLang;
  for (const node of document.querySelectorAll("[data-i18n]")) {
    const key = node.dataset.i18n;
    if (key === "noSong" && currentMeta) continue;
    const val = i18nDict[key];
    if (val) node.textContent = val;
  }
  for (const node of document.querySelectorAll("[data-i18n-title]")) {
    const val = i18nDict[node.dataset.i18nTitle];
    if (val) node.title = val;
  }
  for (const node of document.querySelectorAll("[data-i18n-aria]")) {
    const val = i18nDict[node.dataset.i18nAria];
    if (val) node.setAttribute("aria-label", val);
  }
  for (const node of document.querySelectorAll("[data-i18n-placeholder]")) {
    const val = i18nDict[node.dataset.i18nPlaceholder];
    if (val) node.setAttribute("placeholder", val);
  }
  const isMultiSid = currentMeta ? (currentMeta.numSids || 1) >= 2 : false;
  el.selStereo.title = isMultiSid
    ? t("stereoTip", "Stereo panning across multiple SID chips")
    : t("stereoMonoTip", "1-SID songs always play centered (Mono)");
  if (currentMeta?.isSid) {
    el.selMs.title = t("sidSpeedAutoTip", "Timing comes from C64 6510 CIA/VIC code");
  }
  applyNormGain();
  library?.refreshLabels?.();
}
async function loadLanguage(lang, persist = false) {
  const safe = SUPPORTED_LANGS.includes(lang) ? lang : "en";
  currentLang = safe;
  if (persist) savePrefs();
  if (safe === "en" && Object.keys(i18nDict).length === 0) {
    if (el.selLang) el.selLang.value = "en";
  }
  try {
    const resp = await fetch(`./locales/${safe}.json`, { cache: "no-cache" });
    if (resp.ok) {
      i18nDict = await resp.json();
    } else if (safe !== "en") {
      const fb = await fetch("./locales/en.json", { cache: "no-cache" });
      if (fb.ok) i18nDict = await fb.json();
    }
  } catch { /* keep bundled English text offline */ }
  applyI18nDom();
}

const PREFS_KEY = "cf_prefs";
function loadPrefs() {
  try {
    const raw = localStorage.getItem(PREFS_KEY);
    if (!raw) return {};
    const parsed = JSON.parse(raw);
    return parsed && typeof parsed === "object" ? parsed : {};
  } catch {
    return {};
  }
}
const savedPrefs = loadPrefs();
currentLang = (typeof savedPrefs.lang === "string" && SUPPORTED_LANGS.includes(savedPrefs.lang))
  ? savedPrefs.lang
  : detectBrowserLang();
if (typeof savedPrefs.norm === "boolean") normEnabled = savedPrefs.norm;
if (typeof savedPrefs.volume === "number" && Number.isFinite(savedPrefs.volume)) {
  masterVolume = clamp(savedPrefs.volume, 0, 1);
}
if (typeof savedPrefs.stereo === "number" && Number.isInteger(savedPrefs.stereo) && savedPrefs.stereo >= 0 && savedPrefs.stereo <= 2) {
  savedStereoMode = savedPrefs.stereo;
}

function savePrefs() {
  try {
    localStorage.setItem(PREFS_KEY, JSON.stringify({
      norm: normEnabled,
      bus: showBusPanel,
      roll: showRollPanel,
      rta: showRtaPanel,
      regs: showRegsPanel,
      swap23: swapSid23,
      stereo: savedStereoMode,
      volume: Number(masterVolume.toFixed(3)),
      loop: loopEnabled,
      rawTempo: showRawTempo,
      wakeLock: wakeLockWanted,
      lang: currentLang
    }));
  } catch { /* ignore storage quota or privacy-mode denial */ }
}
let bridgeAudio = null;
let bridgeAudioUrl = null;
let lastMediaPosStamp = 0;
let analyser = null;
let anaTime = null;
let anaFreq = null;
let wasmBytes = null;
let initPromise = null;
let sampleRate = 48000;
let scopeView = 768;
let scopeLen = 1152;

let currentMeta = null;
let currentSngBytes = null;
let currentDemoId = null;
let currentSourceUrl = null;
let currentHvscPath = null;
let playlist = [];
let playlistIdx = -1;
let pendingLoad = null;
let nextLoadId = 1;
let rowSecs = new Float32Array([0, 0]);
let rollData = new Float32Array(0);
let rollNoteCount = 0;
let rollMinMidi = 36;
let rollMaxMidi = 84;
let rollGrid = null;
let rollOwner = new Uint8Array(0);
let rollAlpha = new Uint8Array(0);
let rollHeadLine = null;
let smoothPlaySec = 0;
let lastFrameNow = 0;
let rollDirty = true;
let wakeLockWanted = Boolean(savedPrefs.wakeLock);
let wakeLockSentinel = null;
let playing = false;
let songEnded = false;
let seekDragging = false;
let rollScrubSec = null;
let rollDragPtrId = -1;
let rollDragStartX = 0;
let rollDragStartSec = 0;
let rollDragMoved = false;
let rollSeekThrottleTimer = 0;
let rollWheelSettleTimer = 0;
let rollLastSentRow = -1;
let rollLastSentSec = -1;
let loopEnabled = typeof savedPrefs.loop === "boolean" ? savedPrefs.loop : true;
let loopA = 0;
let loopB = 0;
let loopStartSec = 0;
let loopEndSec = 0;
let sidFrameCount = 0;
let sidEffectiveHz = 0;
let sidRollEvents = [];
let sidLastRollSec = -1;
let sidStructJobSeq = 0;
const sidStructPendingResolvers = new Map();
let songLoopStartSec = 0;
let songLoopEndSec = 0;
let songDurationSource = "fallback";
const SID_STRUCT_CACHE_KEY = "chipforge.sidStruct.v2";
const SID_STRUCT_CACHE_MAX = 512;
const songlengthsMap = new Map();
let songlengthsDbPromise = null;
let currentRow = 0;
let telemetry = null;
let needsRedraw = true;
let rafId = 0;
// Telemetry is queued and shown when its audio timestamp reaches the speaker (getOutputTimestamp),
// so scopes stay in sync with what is heard even when Android renders audio in large bursts.
const telemetryQueue = [];
let lastSec = 0;
let lastT = 0;
let controlSeq = 0;
let discardBeforeSeq = 0;
let timelineWidth = 0;
let lastAnalyserDraw = 0;
let fpsFrames = 0;
let fpsStamp = 0;
let analyserTail = 0;
let lastTelemetryWall = 0;
let sessionPlaySec = 0;
let songPlaySec = 0;
let songDspSum = 0;
let songDspCount = 0;
let songDspBucketSent = false;
let songHigh80Sec = 0;
let songHigh90Sec = 0;
let songHigh95Sec = 0;
let songHigh80Sent = false;
let songHigh95Sent = false;
let songOverloadPeak = 0;
const mutedVoices = new Set();
let soloVoice = -1;
const chipIs6581 = [false, false, false];
let isNtsc = false;
let ntscUserOverride = false;
let showRawTempo = Boolean(savedPrefs.rawTempo);
let showBusPanel = typeof savedPrefs.bus === "boolean" ? savedPrefs.bus : true;
let showRollPanel = typeof savedPrefs.roll === "boolean" ? savedPrefs.roll : true;
let showRtaPanel = typeof savedPrefs.rta === "boolean" ? savedPrefs.rta : true;
let showRegsPanel = typeof savedPrefs.regs === "boolean" ? savedPrefs.regs : true;
let swapSid23 = Boolean(savedPrefs.swap23);
let mobileTab = "mix";
const mobileMq = window.matchMedia("(max-width: 760px)");
const activeMobileTab = () => (mobileMq.matches ? mobileTab : null);

function applyStagePanelVisibility() {
  const desk = !activeMobileTab();
  el.busGrid.hidden = desk && !showBusPanel;
  el.panelRoll.hidden = desk && !showRollPanel;
  el.panelSpectrum.hidden = desk && !showRtaPanel;
  el.panelRegs.hidden = desk && !showRegsPanel;
  const vis = desk ? (1 + (showRollPanel ? 1 : 0) + (showRtaPanel ? 1 : 0) + (showRegsPanel ? 1 : 0)) : 4;
  el.bottomGrid.dataset.vis = String(vis);
  el.live.dataset.swap23 = String(desk && swapSid23 && (currentMeta?.numSids || 0) === 3);
  const syncBtn = (btn, on) => {
    btn.classList.toggle("active", on);
    btn.setAttribute("aria-pressed", String(on));
  };
  syncBtn(el.togBus, showBusPanel);
  syncBtn(el.togRoll, showRollPanel);
  syncBtn(el.togRta, showRtaPanel);
  syncBtn(el.togRegs, showRegsPanel);
  syncBtn(el.togSwap23, swapSid23);
  lastModBridgeKey = "";
  needsRedraw = true;
  rollDirty = true;
  analyserTail = Math.max(analyserTail, 2);
  ensureFrame();
}

function ensureFrame() {
  if (!rafId) rafId = requestAnimationFrame(frame);
}

function recycleTelemetry(msg) {
  if (!workletNode || !msg || !msg.regs?.buffer?.byteLength || !msg.pats?.buffer?.byteLength) return;
  try {
    workletNode.port.postMessage(
      {
        type: "recycle",
        regs: msg.regs,
        scopes: msg.scopes,
        buses: msg.buses,
        cutoffHz: msg.cutoffHz,
        insts: msg.insts,
        pats: msg.pats
      },
      [msg.regs.buffer, msg.scopes.buffer, msg.buses.buffer, msg.cutoffHz.buffer, msg.insts.buffer, msg.pats.buffer]
    );
  } catch { /* ignore if port closed or buffer detached */ }
}

function setMobileTab(tab) {
  if (tab !== "mix" && tab !== "voices" && tab !== "hw") return;
  mobileTab = tab;
  el.appShell.dataset.mtab = tab;
  el.mobileTabs.querySelectorAll(".mtab").forEach((b) => {
    const on = b.dataset.tab === tab;
    b.classList.toggle("active", on);
    b.setAttribute("aria-pressed", String(on));
  });
  el.stage.scrollTop = 0;
  needsRedraw = true;
  rollDirty = true;
  analyserTail = Math.max(analyserTail, 2);
  ensureFrame();
  if (tab !== "mix") trackOnce(`/player/event/mobile_tab/${tab}`);
}

function resetSongDspMetrics() {
  lastTelemetryWall = 0;
  songPlaySec = 0;
  songDspSum = 0;
  songDspCount = 0;
  songDspBucketSent = false;
  songHigh80Sec = 0;
  songHigh90Sec = 0;
  songHigh95Sec = 0;
  songHigh80Sent = false;
  songHigh95Sent = false;
  songOverloadPeak = 0;
  el.dspReportLink.hidden = true;
}

function updateDspMetrics(dspPct) {
  const now = performance.now();
  const dt = lastTelemetryWall ? clamp((now - lastTelemetryWall) / 1000, 0, 0.25) : 0;
  lastTelemetryWall = now;
  if (!playing || !currentMeta || dt <= 0) return;

  sessionPlaySec += dt;
  if (sessionPlaySec >= 30) trackOnce("/player/event/playback_30s");

  songPlaySec += dt;
  songDspSum += dspPct;
  songDspCount++;
  const n = currentMeta.numSids || 1;
  if (!songDspBucketSent && songPlaySec >= 5 && songDspCount >= 10) {
    songDspBucketSent = true;
    const avg = songDspSum / songDspCount;
    const bucket = avg < 30 ? "lt30" : avg < 60 ? "30_60" : avg < 85 ? "60_85" : "85plus";
    trackEvent(`/player/event/dsp_bucket/${n}sid_${bucket}`);
  }

  songHigh80Sec = dspPct >= 80 ? songHigh80Sec + dt : 0;
  songHigh90Sec = dspPct >= 90 ? songHigh90Sec + dt : 0;
  songHigh95Sec = dspPct >= 95 ? songHigh95Sec + dt : 0;
  if (!songHigh80Sent && songHigh80Sec >= 3) {
    songHigh80Sent = true;
    trackEvent(`/player/event/dsp_high/${n}sid_${speedSlug()}_80`);
  }
  if (!songHigh95Sent && songHigh95Sec >= 3) {
    songHigh95Sent = true;
    trackEvent(`/player/event/dsp_high/${n}sid_${speedSlug()}_95`);
  }
  if (songHigh90Sec >= 3 && dspPct > songOverloadPeak) {
    songOverloadPeak = dspPct;
    el.dspReportLink.href = buildDspReportUrl(songOverloadPeak);
    el.dspReportLink.textContent = `High DSP (${songOverloadPeak}%) · Report device`;
    el.dspReportLink.hidden = false;
  }
}

let voiceUi = [];
let chipUi = [];
let busUi = [];
let regUi = [];
let lastModBridgeKey = "";
const masterState = { peak: 0 };
let peakHoldDb = -120;
let spectrumBands = new Float32Array(0);
let spectrumPeaks = new Float32Array(0);
let spectrumGrid = null;

function outputTime() {
  if (!audioCtx) return 0;
  const ts = audioCtx.getOutputTimestamp ? audioCtx.getOutputTimestamp() : null;
  if (ts && ts.contextTime > 0) {
    return ts.contextTime + Math.max(0, (performance.now() - ts.performanceTime) / 1000);
  }
  return Math.max(0, audioCtx.currentTime - (audioCtx.outputLatency || audioCtx.baseLatency || 0));
}

function resetTimeline(sec) {
  while (telemetryQueue.length) recycleTelemetry(telemetryQueue.shift());
  lastSec = sec;
  smoothPlaySec = sec;
  lastT = outputTime();
  rollDirty = true;
  ensureFrame();
}

function setStatus(state, text) {
  el.engine.dataset.state = state;
  el.stState.dataset.state = state;
  setText(el.stText, text);
}

function showError(msg) {
  el.errorBanner.textContent = msg;
  el.errorBanner.hidden = !msg;
  if (msg) setStatus("error", t("statusError", "Error"));
}

function durationSec() {
  if (currentMeta?.isSid) return currentMeta.durationSec || 180;
  return rowSecs[rowSecs.length - 1] || 0;
}

function rowAtSec(t) {
  let lo = 0;
  let hi = Math.max(0, rowSecs.length - 2);
  while (lo < hi) {
    const m = (lo + hi + 1) >> 1;
    if (rowSecs[m] <= t) lo = m;
    else hi = m - 1;
  }
  return lo;
}

function computeMuteMask() {
  let mask = 0;
  const totalV = (currentMeta?.numSids || 1) * 3;
  for (let v = 0; v < totalV; v++) {
    const muted = soloVoice >= 0 ? v !== soloVoice : mutedVoices.has(v);
    if (muted) mask |= 1 << v;
  }
  return mask;
}

function syncMuteUi() {
  const mask = computeMuteMask();
  voiceUi.forEach((ui, v) => {
    const muted = (mask & (1 << v)) !== 0;
    ui.card.classList.toggle("muted", muted);
    ui.mBtn.classList.toggle("active", mutedVoices.has(v));
    ui.mBtn.setAttribute("aria-pressed", String(mutedVoices.has(v)));
    ui.sBtn.classList.toggle("active", soloVoice === v);
    ui.sBtn.setAttribute("aria-pressed", String(soloVoice === v));
    ui.chip.classList.toggle("on", !muted);
    ui.chip.classList.toggle("solo", soloVoice === v);
    ui.chip.setAttribute("aria-pressed", String(!muted));
    ui.muted = muted;
  });
  workletNode?.port.postMessage({ type: "mute", mask });
  needsRedraw = true;
  ensureFrame();
}

function toggleMute(v) {
  if (soloVoice >= 0) soloVoice = -1;
  if (mutedVoices.has(v)) mutedVoices.delete(v);
  else mutedVoices.add(v);
  trackOnce("/player/event/hw_used/mute_solo");
  syncMuteUi();
  rollDirty = true;
}

function toggleSolo(v) {
  soloVoice = soloVoice === v ? -1 : v;
  trackOnce("/player/event/hw_used/mute_solo");
  syncMuteUi();
  rollDirty = true;
}

function loopEndRow() {
  const total = currentMeta?.totalRows || 0;
  return loopB > loopA ? loopB : total;
}

function activeRollHeadFrac() {
  return currentMeta?.isSid ? 0.92 : ROLL_HEAD_FRAC;
}

function updateSongLoopUi() {
  if (!el.tlSongLoop) return;
  const dur = durationSec();
  if (currentMeta?.isSid) {
    if (songLoopEndSec > songLoopStartSec + 1.0 && dur > 0) {
      const a = clamp(songLoopStartSec / dur, 0, 1);
      const b = clamp(Math.min(songLoopEndSec, dur) / dur, a, 1);
      el.tlSongLoop.hidden = false;
      el.tlSongLoop.style.left = `${a * 100}%`;
      el.tlSongLoop.style.width = `${Math.max(0.5, (b - a) * 100)}%`;
      const tip = t("songLoopTip", "Detected song loop from {0}").replace("{0}", fmtClock(songLoopStartSec, false));
      el.tlSongLoop.title = tip;
      el.timeline.title = tip;
    } else {
      el.tlSongLoop.hidden = true;
      el.tlSongLoop.title = "";
      el.timeline.title = "";
    }
    return;
  }
  const lr = currentMeta?.loopRow || 0;
  if (lr > 0 && dur > 0 && rowSecs.length > lr) {
    const ls = rowSecs[lr] || 0;
    const a = clamp(ls / dur, 0, 1);
    el.tlSongLoop.hidden = false;
    el.tlSongLoop.style.left = `${a * 100}%`;
    el.tlSongLoop.style.width = `${Math.max(0.5, (1 - a) * 100)}%`;
    const tip = t("songLoopTip", "Detected song loop from {0}").replace("{0}", fmtClock(ls, false));
    el.tlSongLoop.title = tip;
    el.timeline.title = tip;
  } else {
    el.tlSongLoop.hidden = true;
    el.tlSongLoop.title = "";
    el.timeline.title = "";
  }
}

function updateLoopUi() {
  el.btnLoop.classList.toggle("active", loopEnabled);
  el.btnLoop.setAttribute("aria-pressed", String(loopEnabled));
  const dur = durationSec();
  if (currentMeta?.isSid) {
    const endS = loopEndSec > loopStartSec + 0.1 ? loopEndSec : dur;
    const full = loopStartSec <= 0.05 && (loopEndSec <= 0.1 || endS >= dur - 0.1);
    el.btnLoopA.classList.toggle("active", loopEnabled && loopStartSec > 0.05);
    el.btnLoopB.classList.toggle("active", loopEnabled && loopEndSec > 0.1 && loopEndSec < dur - 0.1);
    el.loopLabel.textContent = !loopEnabled
      ? "LOOP OFF"
      : full
        ? (songLoopEndSec > songLoopStartSec + 1.0
          ? `LOOP ↻ ${fmtClock(songLoopStartSec, false)}`
          : t("loopFull", "LOOP FULL"))
        : `${fmtClock(loopStartSec, false)}–${fmtClock(endS, false)}`;
    if (loopEnabled && dur > 0) {
      const a = clamp(loopStartSec / dur, 0, 1);
      const b = clamp(endS / dur, a, 1);
      el.tlLoop.hidden = false;
      el.tlLoop.style.left = `${a * 100}%`;
      el.tlLoop.style.width = `${Math.max(0, b - a) * 100}%`;
    } else {
      el.tlLoop.hidden = true;
    }
    workletNode?.port.postMessage({ type: "loopSec", enabled: loopEnabled, startSec: loopStartSec, endSec: loopEndSec });
    return;
  }
  const total = currentMeta?.totalRows || 0;
  const end = loopEndRow();
  const full = loopA === 0 && end === total;
  el.btnLoopA.classList.toggle("active", loopEnabled && loopA > 0);
  el.btnLoopB.classList.toggle("active", loopEnabled && end < total);
  el.loopLabel.textContent = !loopEnabled ? "LOOP OFF" : full ? t("loopFull", "LOOP FULL") : `ROW ${loopA}–${end}`;
  if (loopEnabled && dur > 0) {
    const a = (rowSecs[loopA] || 0) / dur;
    const b = (rowSecs[Math.min(end, rowSecs.length - 1)] || dur) / dur;
    el.tlLoop.hidden = false;
    el.tlLoop.style.left = `${a * 100}%`;
    el.tlLoop.style.width = `${Math.max(0, b - a) * 100}%`;
  } else {
    el.tlLoop.hidden = true;
  }
  workletNode?.port.postMessage({ type: "loop", enabled: loopEnabled, startRow: loopA, endRow: end });
}

function rebuildTicks() {
  el.tlTicks.innerHTML = "";
  const dur = durationSec();
  const width = el.timeline.clientWidth;
  if (!(dur > 0) || width < 40) return;
  const steps = [1, 2, 5, 10, 15, 20, 30, 60, 120, 300];
  const pxPerSec = width / dur;
  const step = steps.find((s) => s * pxPerSec >= 52) || 600;
  const frag = document.createDocumentFragment();
  for (let t = 0; t <= dur - step * 0.35; t += step) {
    const d = document.createElement("span");
    d.className = "tl-tick";
    d.style.left = `${(t / dur) * 100}%`;
    d.textContent = fmtClock(t, false).replace(/^0/, "");
    frag.append(d);
  }
  el.tlTicks.append(frag);
}

function updateTimingUi() {
  const dur = durationSec();
  el.seek.max = String(Math.max(0.01, dur));
  rebuildTicks();
  updateSongLoopUi();
  updateLoopUi();
}

function speedLabel() {
  if (el.selMs.value === "-1") {
    const ms = currentMeta?.detectedMultispeed ?? 1;
    return ms === 0 ? "0.5X" : `${ms}X`;
  }
  return el.selMs.options[el.selMs.selectedIndex].text.replace("×", "X");
}

function frameHz() {
  const base = isNtsc ? 60 : 50;
  const ms = el.selMs.value === "-1" ? (currentMeta?.detectedMultispeed ?? 1) : Number(el.selMs.value);
  return ms === 0 ? base / 2 : base * ms;
}

function updateSyncDisplay(row) {
  if (!currentMeta) {
    setVfd(el.tmSync, "T001 $000");
    el.tmSyncLamp.classList.remove("bar", "beat");
    return;
  }
  if (currentMeta.isSid) {
    const txt = playing && sidFrameCount > 0
      ? `F${String(sidFrameCount % 1000000).padStart(6, "0")}`
      : `${(currentMeta.format || "psid").toUpperCase()} V${currentMeta.formatVersion || 2}`;
    setVfd(el.tmSync, txt);
    el.tmSyncLamp.classList.remove("bar", "beat");
    return;
  }
  const barRows = Math.max(1, currentMeta.barRows || 16);
  const beatRows = barRows === 12 ? 3 : 4;
  const r = Math.max(0, row | 0);
  const bar = Math.floor(r / barRows) + 1;
  setVfd(el.tmSync, `T${String(bar).padStart(3, "0")} $${hex(r, 3)}`);
  const isBar = playing && (r % barRows) === 0;
  const isBeat = playing && !isBar && (r % beatRows) === 0;
  el.tmSyncLamp.classList.toggle("bar", isBar);
  el.tmSyncLamp.classList.toggle("beat", isBeat);
}

function updateTempoDisplay() {
  if (!currentMeta) {
    setVfd(el.tmBpm, showRawTempo ? "--- TKS" : "--- BPM");
    return;
  }
  if (currentMeta.isSid) {
    const hz = sidEffectiveHz > 1 ? sidEffectiveHz : (isNtsc ? 60 : 50);
    setVfd(el.tmBpm, `${hz.toFixed(1).padStart(5, " ")}HZ`);
    return;
  }
  const maxEnd = Math.max(0, rowSecs.length - 1);
  const barRows = Math.max(1, currentMeta.barRows || 16);
  const bRows = barRows === 12 ? 3 : 4;
  const r = clamp(currentRow, 0, Math.max(0, maxEnd - 1));
  let spanStart = Math.floor(r / bRows) * bRows;
  let spanEnd = Math.min(spanStart + bRows, maxEnd);
  if (spanEnd <= spanStart && maxEnd >= 1) {
    spanStart = Math.max(0, maxEnd - 1);
    spanEnd = maxEnd;
  }
  const spanCount = Math.max(0, spanEnd - spanStart);
  const beatDt = spanCount > 0 ? rowSecs[spanEnd] - rowSecs[spanStart] : 0;
  const rowSec = beatDt > 1e-6 && spanCount > 0 ? beatDt / spanCount : 0;

  if (showRawTempo) {
    const ms = el.selMs.value === "-1" ? (currentMeta.detectedMultispeed ?? 1) : Number(el.selMs.value);
    const tickHz = (isNtsc ? 60.0 : 50.0) * (ms === 0 ? 0.5 : Math.max(1, ms));
    // Detect GT2 funktempo alternating even/odd row ticks within the active beat window
    if (spanCount >= 2) {
      const t0 = clamp(Math.round((rowSecs[spanStart + 1] - rowSecs[spanStart]) * tickHz), 1, 255);
      const t1 = clamp(Math.round((rowSecs[spanStart + 2] - rowSecs[spanStart + 1]) * tickHz), 1, 255);
      if (t0 !== t1 && Math.abs(t0 - t1) <= 12) {
        setVfd(el.tmBpm, `F ${String(t0).padStart(2, "0")}/${String(t1).padStart(2, "0")}`);
        return;
      }
    }
    const tks = rowSec > 1e-6 ? clamp(Math.round(rowSec * tickHz), 1, 255) : (currentMeta.initialTempoTicks || 0);
    setVfd(el.tmBpm, tks > 0 ? `${String(tks).padStart(3, " ")} TKS` : "--- TKS");
  } else {
    // 1:1 Desktop TrackerSnapshot.InstantBpm: averaged across the active beat window
    const liveBpm = rowSec > 1e-6 ? Math.round(60.0 / (rowSec * bRows)) : Math.round(currentMeta.estimatedBpm || 0);
    setVfd(el.tmBpm, liveBpm > 0 ? `${String(clamp(liveBpm, 1, 999)).padStart(3, " ")} BPM` : "--- BPM");
  }
}

function toggleTempoDisplayMode() {
  showRawTempo = !showRawTempo;
  updateTempoDisplay();
  savePrefs();
}

function updateHwSummary() {
  const n = currentMeta?.numSids || 0;
  if (!n) return;
  const models = chipIs6581.slice(0, n).map((m) => (m ? "6581" : "8580")).join("/");
  const s = `${n}× ${models} · ${isNtsc ? "NTSC" : "PAL"} · ${speedLabel().toLowerCase()}`;
  setText(el.chipSummary, s);
  setText(el.hwPillText, s);
  if (currentMeta.isSid) {
    const hz = Math.round(sidEffectiveHz > 1 ? sidEffectiveHz : (isNtsc ? 60 : 50));
    setVfd(el.tmClock, `${isNtsc ? "NTSC" : "PAL"} ${hz}HZ`);
  } else {
    setVfd(el.tmClock, `${isNtsc ? "NTSC" : "PAL"} ${speedLabel()} ${frameHz()}HZ`);
  }
}

// ---------- dynamic UI construction ----------
function makeSeg(labels, activeIdx, onPick) {
  const seg = document.createElement("div");
  seg.className = "seg";
  const btns = labels.map((lbl, i) => {
    const b = document.createElement("button");
    b.type = "button";
    b.className = `seg-btn${i === activeIdx ? " active" : ""}`;
    b.setAttribute("aria-pressed", String(i === activeIdx));
    b.textContent = lbl;
    b.onclick = () => {
      btns.forEach((x, j) => {
        x.classList.toggle("active", j === i);
        x.setAttribute("aria-pressed", String(j === i));
      });
      onPick(i);
    };
    return b;
  });
  seg.append(...btns);
  return seg;
}

const HEAD_H = 22;
const ann = (s, on, c) => ({ k: "ann", s, on, c });
const lbl = (s, c) => ({ k: "lbl", s, c });
const seg = (s, n, c, pad) => ({ k: "seg", s, n, c, pad });

function rebuildStage(numSids) {
  document.documentElement.style.setProperty("--chips", String(numSids));
  el.live.dataset.chips = String(numSids);
  el.togSwap23.hidden = numSids !== 3;
  if (numSids !== 3) swapSid23 = false;
  for (const ui of voiceUi) { canvasObserver.unobserve(ui.canvas); ui.line.destroy(); }
  for (const ui of busUi) { canvasObserver.unobserve(ui.canvas); canvasObserver.unobserve(ui.meter); ui.title.destroy(); }
  for (const ui of chipUi) { canvasObserver.unobserve(ui.meter); canvasObserver.unobserve(ui.bars); ui.filter.destroy(); ui.fields.destroy(); }
  for (const lines of regUi) for (const l of lines) l.destroy();

  // Chip filter cards (desktop strip-header style)
  el.chipRow.innerHTML = "";
  chipUi = [];
  for (let c = 0; c < numSids; c++) {
    const card = document.createElement("div");
    card.className = "panel chip-card";
    card.dataset.chip = String(c);
    const top = document.createElement("div");
    top.className = "chip-top";
    const title = makeVfdCanvas(4, 18, null, `SID${c + 1}`);
    const segCtl = makeSeg(["8580", "6581"], chipIs6581[c] ? 1 : 0, (i) => {
      chipIs6581[c] = i === 1;
      if (chipIs6581[c]) trackOnce("/player/event/hw_used/6581");
      workletNode?.port.postMessage({ type: "chipModel", chipIdx: c, is6581: chipIs6581[c] });
      updateHwSummary();
      requestLoudnessScan();
    });
    segCtl.setAttribute("aria-label", `SID ${c + 1} chip model`);
    const addr = document.createElement("span");
    addr.className = "chip-addr";
    addr.textContent = `$${hex(currentMeta?.sidAddresses?.[c] ?? CHIP_ADDR[c], 4)}`;
    const filter = makeVfdLine(20, "chip-filter", { pitch: 1.75 });
    top.append(title, segCtl, addr, filter.canvas);

    const fields = makeVfdLine(18, "chip-fields", { segH: 11 });
    const bars = observeCanvas(Object.assign(document.createElement("canvas"), { className: "chip-bars" }));
    const meterRow = document.createElement("div");
    meterRow.className = "chip-meter-row";
    const ml = document.createElement("span");
    ml.className = "tm-l";
    ml.textContent = "Chip bus out (post-flt)";
    const meter = observeCanvas(Object.assign(document.createElement("canvas"), { className: "meter chip-meter" }));
    meterRow.append(ml, meter);

    card.append(top, fields.canvas, bars, meterRow);
    el.chipRow.append(card);
    chipUi.push({ filter, fields, bars, meter });
  }

  // Voice chips + scope cards with a desktop-style VFD strip header
  el.voiceChips.innerHTML = "";
  el.voiceGrid.innerHTML = "";
  voiceUi = [];
  for (let v = 0; v < numSids * 3; v++) {
    const color = VOICE_COLORS[v % VOICE_COLORS.length];
    const chip = document.createElement("button");
    chip.type = "button";
    chip.className = "vchip on";
    chip.style.setProperty("--vc", color);
    chip.textContent = `V${v + 1}`;
    chip.title = `Voice ${v + 1} (SID ${Math.floor(v / 3) + 1}) — click: mute, right-click / Shift+click: solo`;
    chip.onclick = (e) => (e.shiftKey ? toggleSolo(v) : toggleMute(v));
    chip.addEventListener("contextmenu", (e) => { e.preventDefault(); toggleSolo(v); });
    el.voiceChips.append(chip);

    const card = document.createElement("div");
    card.className = "voice-card";
    card.dataset.chip = String(Math.floor(v / 3));
    card.dataset.vrow = String(v % 3);
    card.style.setProperty("--vc", color);
    const head = document.createElement("div");
    head.className = "voice-head strip";
    const line = makeVfdLine(HEAD_H, "voice-line", { segH: 12, pitch: 1.5 });
    const btns = document.createElement("span");
    btns.className = "v-btns";
    const mBtn = Object.assign(document.createElement("button"), { type: "button", className: "m-btn", textContent: "M", title: "Mute voice" });
    mBtn.setAttribute("aria-label", `Mute voice ${v + 1}`);
    mBtn.setAttribute("aria-pressed", "false");
    const sBtn = Object.assign(document.createElement("button"), { type: "button", className: "s-btn", textContent: "S", title: "Solo voice" });
    sBtn.setAttribute("aria-label", `Solo voice ${v + 1}`);
    sBtn.setAttribute("aria-pressed", "false");
    mBtn.onclick = () => toggleMute(v);
    sBtn.onclick = () => toggleSolo(v);
    btns.append(mBtn, sBtn);
    head.append(line.canvas, btns);
    const canvas = observeCanvas(Object.assign(document.createElement("canvas"), {
      className: "scope tube",
      tabIndex: 0,
      title: `Voice ${v + 1} — click: mute, right-click / Shift+click: solo`
    }));
    canvas.setAttribute("role", "button");
    canvas.setAttribute("aria-label", `Toggle mute for voice ${v + 1} (right-click or Shift+click for solo)`);
    canvas.onclick = (e) => (e.shiftKey ? toggleSolo(v) : toggleMute(v));
    canvas.addEventListener("contextmenu", (e) => { e.preventDefault(); toggleSolo(v); });
    canvas.addEventListener("keydown", (e) => {
      if (e.key === "Enter" || e.key === " ") {
        e.preventDefault();
        if (e.shiftKey) toggleSolo(v);
        else toggleMute(v);
      }
    });
    card.append(head, canvas);
    el.voiceGrid.append(card);
    voiceUi.push({ card, chip, line, mBtn, sBtn, canvas, color, state: { peak: 0 }, muted: false, lastPw: -1, pwmHold: 0 });
  }
  lastModBridgeKey = "";

  // Chip bus scopes (POST-FLT rendered as native VFD annunciator inside the VfdLine)
  el.busGrid.innerHTML = "";
  busUi = [];
  for (let c = 0; c < numSids; c++) {
    const panel = document.createElement("div");
    panel.className = "panel scope-panel bus-card";
    panel.dataset.chip = String(c);
    const head = document.createElement("div");
    head.className = "panel-head strip";
    const title = makeVfdLine(20, "strip-line", { pitch: 1.7 });
    title.set([
      { k: "dot", s: `SID ${c + 1} BUS`, n: 0, c: VFD_CYAN },
      { k: "flex" },
      ann("POST-FLT", true, VFD_AMBER)
    ]);
    title.canvas.setAttribute("aria-label", `SID ${c + 1} BUS POST-FLT`);
    const meter = observeCanvas(Object.assign(document.createElement("canvas"), { className: "meter" }));
    meter.style.width = "96px";
    meter.style.height = "10px";
    head.append(title.canvas, meter);
    const canvas = observeCanvas(Object.assign(document.createElement("canvas"), { className: "scope tube" }));
    panel.append(head, canvas);
    el.busGrid.append(panel);
    busUi.push({ title, canvas, meter, state: { peak: 0 } });
  }

  // Register map: one composite VFD line per voice / filter block
  el.regs.innerHTML = "";
  regUi = [];
  const regH = numSids >= 3 ? 14.5 : 18;
  const regSegH = numSids >= 3 ? 9.4 : 10.5;
  for (let c = 0; c < numSids; c++) {
    const box = document.createElement("div");
    box.className = "reg-chip";
    box.dataset.chip = String(c);
    const lines = [];
    for (let v = 0; v < 4; v++) {
      const line = makeVfdLine(regH, "reg-line", { segH: regSegH });
      box.append(line.canvas);
      lines.push(line);
    }
    el.regs.append(box);
    regUi.push(lines);
  }

  syncMuteUi();
  updateHwSummary();
  applyStagePanelVisibility();
}

// ---------- telemetry rendering ----------
function filterLabel(modeBits, route) {
  if (!(route & 0x0F) || !(modeBits & 0x70)) return "FILTER BYPASS";
  const lp = modeBits & 0x10;
  const bp = modeBits & 0x20;
  const hp = modeBits & 0x40;
  if (lp && hp && !bp) return "NOTCH";
  if (lp && bp && hp) return "ALLPASS";
  if (lp && bp) return "LP+BP";
  if (bp && hp) return "BP+HP";
  return lp ? "LOWPASS" : bp ? "BANDPASS" : "HIGHPASS";
}

/**
 * Desktop-parity etched PCB modulation bridges between SID hardware voice pairs
 * (V1->V2, V2->V3 in the 8 px vertical gap; non-crossing V3->V1 dual return bus on the right margin).
 * Redraws only when bridge flags, mute mask, or overlay size change.
 */
function drawModBridges(numSids, bridgeFlags) {
  const c = el.modBridges;
  if (!c || !c._w || !c._h || numSids < 2 || voiceUi.length < numSids * 3) return;
  const stRect = el.voiceStage.getBoundingClientRect();
  if (stRect.width < 10 || stRect.height < 10) return;

  let key = `${c._w}|${c._h}|${numSids}|${computeMuteMask()}|${c._dirty ? 1 : 0}`;
  for (let i = 0; i < bridgeFlags.length; i++) key += `|${bridgeFlags[i]}`;
  if (key === lastModBridgeKey && !c._dirty) return;
  lastModBridgeKey = key;
  c._dirty = false;

  const ctx = beginCanvas(c);
  const frames = [];
  for (let v = 0; v < numSids * 3; v++) {
    const r = voiceUi[v].card.getBoundingClientRect();
    frames.push({
      left: r.left - stRect.left,
      top: r.top - stRect.top,
      right: r.right - stRect.left,
      bottom: r.bottom - stRect.top
    });
  }

  const pairs = [[0, 1], [1, 2], [2, 0]];
  const bridges = [];
  for (let chip = 0; chip < numSids; chip++) {
    const base = chip * 3;
    for (let pi = 0; pi < 3; pi++) {
      const [sLoc, dLoc] = pairs[pi];
      const srcV = base + sLoc;
      const dstV = base + dLoc;
      const flags = bridgeFlags[chip * 3 + pi] || 0;
      bridges.push({
        from: frames[srcV],
        to: frames[dstV],
        flags,
        muted: voiceUi[srcV].muted
      });
    }
  }

  const drawTrace = (isRm, active, m) => {
    const alpha = active ? (m.muted ? 0.43 : 0.88) : 0.32;
    const col = active
      ? (isRm ? `rgba(255, 174, 62, ${alpha})` : `rgba(70, 246, 218, ${alpha})`)
      : (isRm ? `rgba(68, 56, 40, ${alpha})` : `rgba(42, 74, 88, ${alpha})`);
    const glowCol = isRm ? `rgba(255, 174, 62, ${alpha * 0.35})` : `rgba(70, 246, 218, ${alpha * 0.35})`;

    ctx.beginPath();
    let padX, padY, tipX, tipY, dirY;
    if (m.to.top > m.from.bottom - 1) {
      // Downward V1->V2 / V2->V3 parallel bus lines in the 8 px vertical gap
      const xSrc = clamp(m.from.right - (isRm ? 72 : 80), m.from.left + 24, m.from.right - 14);
      const xDst = clamp(m.to.right - (isRm ? 92 : 114), m.to.left + 24, m.to.right - 14);
      const y0 = m.from.bottom - 0.5;
      const y1 = m.to.top + 0.5;
      const midY = y0 + (isRm ? 5.5 : 2.5);
      ctx.moveTo(xSrc, y0);
      ctx.lineTo(xSrc, midY);
      ctx.lineTo(xDst, midY);
      ctx.lineTo(xDst, y1);
      padX = xSrc; padY = y0;
      tipX = xDst; tipY = y1;
      dirY = 1;
    } else {
      // Non-crossing V3->V1 dual return buses along the right column margin
      const edgeX = Math.max(m.from.right, m.to.right);
      const railX = edgeX + (isRm ? 4.0 : 8.0);
      const yOff = isRm ? 15.0 : 10.5;
      const y0 = m.from.top + yOff;
      const y1 = m.to.top + yOff;
      ctx.moveTo(m.from.right - 0.5, y0);
      ctx.lineTo(railX, y0);
      ctx.lineTo(railX, y1);
      ctx.lineTo(m.to.right + 0.5, y1);
      padX = m.from.right - 0.5; padY = y0;
      tipX = m.to.right + 0.5; tipY = y1;
      dirY = 0;
    }

    ctx.lineCap = "round";
    ctx.lineJoin = "round";
    if (active) {
      ctx.strokeStyle = glowCol;
      ctx.lineWidth = 3.2;
      ctx.stroke();
    }
    ctx.strokeStyle = col;
    ctx.lineWidth = active ? 1.4 : 0.95;
    ctx.stroke();

    ctx.fillStyle = col;
    ctx.beginPath();
    ctx.arc(padX, padY, active ? 2.0 : 1.4, 0, Math.PI * 2);
    ctx.fill();

    const ah = active ? 3.2 : 2.3;
    ctx.beginPath();
    if (dirY > 0.5) {
      ctx.moveTo(tipX, tipY + 0.5);
      ctx.lineTo(tipX - ah, tipY - ah);
      ctx.lineTo(tipX + ah, tipY - ah);
    } else {
      ctx.moveTo(tipX - 0.5, tipY);
      ctx.lineTo(tipX + ah, tipY - ah);
      ctx.lineTo(tipX + ah, tipY + ah);
    }
    ctx.closePath();
    ctx.fill();
  };

  // Inactive pre-etched traces first, then active glowing traces on top
  for (const m of bridges) {
    if ((m.flags & 0x02) === 0) drawTrace(false, false, m);
    if ((m.flags & 0x04) === 0) drawTrace(true, false, m);
  }
  for (const m of bridges) {
    if ((m.flags & 0x02) !== 0) drawTrace(false, true, m);
    if ((m.flags & 0x04) !== 0) drawTrace(true, true, m);
  }
}

function renderTelemetry(t) {
  const clockHz = isNtsc ? NTSC_CLOCK_HZ : PAL_CLOCK_HZ;
  const regs = t.regs;
  if (typeof t.frameCount === "number") sidFrameCount = t.frameCount;
  if (typeof t.effectiveHz === "number" && t.effectiveHz > 0) {
    const prevHz = Math.round(sidEffectiveHz);
    sidEffectiveHz = t.effectiveHz;
    if (currentMeta?.isSid && Math.round(sidEffectiveHz) !== prevHz) {
      updateHwSummary();
    }
  }
  if (currentMeta?.isSid && typeof t.sec === "number" && (t.sec !== sidLastRollSec || sidRollEvents.length === 0)) {
    if (t.sec < sidLastRollSec - 0.1) sidRollEvents = [];
    const clk = isNtsc ? NTSC_CLOCK_HZ : PAL_CLOCK_HZ;
    const notes = new Float32Array(t.numSids * 3);
    for (let v = 0; v < t.numSids * 3; v++) {
      const cOff = Math.floor(v / 3) * REGS_PER_CHIP;
      const o = cOff + (v % 3) * 7;
      const ctrl = regs[o + 4];
      const freq = regs[o] | (regs[o + 1] << 8);
      if ((ctrl & 0x01) !== 0 && (ctrl & 0xF0) !== 0 && freq > 0) {
        const hz = (freq * clk) / 16777216;
        const midi = 69 + 12 * Math.log2(hz / 440);
        notes[v] = Number.isFinite(midi) && midi >= 12 && midi <= 108 ? midi : -1;
      } else {
        notes[v] = -1;
      }
    }
    sidRollEvents.push({ t: t.sec, notes });
    sidLastRollSec = t.sec;
    const cutoff = t.sec - Math.max(ROLL_WINDOW_SEC * 1.15, 16);
    while (sidRollEvents.length > 0 && sidRollEvents[0].t < cutoff) sidRollEvents.shift();
    rollDirty = true;
  }
  const len = scopeLen;
  const mTab = activeMobileTab();
  const drawVoices = !mTab || mTab === "voices";
  const drawChips = !mTab || mTab === "hw";
  const drawBuses = (!mTab && showBusPanel) || mTab === "mix";
  const drawRegs = (!mTab && showRegsPanel) || mTab === "hw";
  let gated = 0;

  // Compute per-chip SID hardware Ringmod (0x04 on TRI-capable carrier) & Hard-Sync (0x02) bridges:
  // pairs [0]: V1->V2, [1]: V2->V3, [2]: V3->V1
  const bridgeFlags = new Uint8Array(t.numSids * 3);
  const voiceOutMod = new Uint8Array(t.numSids * 3);
  const voiceInMod = new Uint8Array(t.numSids * 3);
  for (let c = 0; c < t.numSids; c++) {
    const cOff = c * REGS_PER_CHIP;
    for (let src = 0; src < 3; src++) {
      const dst = (src + 1) % 3;
      const dstCtrl = regs[cOff + dst * 7 + 4];
      const syn = (dstCtrl & 0x02) !== 0;
      const triCapable = (dstCtrl & 0x30) === 0x10;
      const rng = (dstCtrl & 0x04) !== 0 && triCapable;
      const flags = (syn ? 0x02 : 0) | (rng ? 0x04 : 0);
      bridgeFlags[c * 3 + src] = flags;
      voiceOutMod[c * 3 + src] = flags;
      voiceInMod[c * 3 + dst] = flags;
    }
  }

  for (let v = 0; v < voiceUi.length && v < t.numSids * 3; v++) {
    const ui = voiceUi[v];
    const chipIdx = Math.floor(v / 3);
    const vInChip = v % 3;
    const cOff = chipIdx * REGS_PER_CHIP;
    const o = cOff + vInChip * 7;
    const ctrl = regs[o + 4];
    const modeVol = regs[cOff + 24];
    const gate = (ctrl & 1) !== 0;
    if (gate) gated++;
    if (!drawVoices) continue;
    const freq = regs[o] | (regs[o + 1] << 8);
    const pw = regs[o + 2] | ((regs[o + 3] & 0x0F) << 8);
    const filtered = (regs[cOff + 23] & (1 << vInChip)) !== 0;
    const note = noteName(freq, clockHz);
    const ins = t.insts[v];
    const name = ins ? currentMeta?.instruments?.[ins - 1] || "" : "";
    const wide = ui.line.w >= 440;
    const compact = ui.line.w > 0 && ui.line.w < 360;
    const outMod = voiceOutMod[v];
    const inMod = voiceInMod[v];
    const isModDriver = outMod !== 0;
    const ad = regs[o + 5];
    const sr = regs[o + 6];
    const inaudible =
      (ctrl & 0xF0) === 0 ||
      (!gate && ad === 0 && sr === 0) ||
      (vInChip === 2 && (modeVol & 0x80) !== 0);
    const isModOnly = isModDriver && inaudible && !ui.muted;
    let modText = "";
    if (isModOnly) {
      const dstV = chipIdx * 3 + ((vInChip + 1) % 3);
      const mk = outMod === 0x06 ? "RM+SYNC" : outMod === 0x04 ? "RING-MOD" : "HARD-SYNC";
      modText = `\u25B8 MOD \u2192 V${dstV + 1} (${mk})`;
    }

    // Live PWM / PW readout on right side of header (matches Desktop VoiceScopeStrip)
    const hasPulse = (ctrl & 0x40) !== 0;
    if (hasPulse) {
      if (ui.lastPw >= 0 && Math.abs(pw - ui.lastPw) >= 4) ui.pwmHold = 18;
      else if (ui.pwmHold > 0) ui.pwmHold--;
      ui.lastPw = pw;
    } else {
      ui.lastPw = -1;
      ui.pwmHold = 0;
    }
    const pwText = hasPulse && !ui.muted && (!ui.line.w || ui.line.w >= 370)
      ? `${ui.pwmHold > 0 ? "PWM" : "PW"} $${hex(pw >> 4, 2)}`
      : "";

    const hdrCol = ui.muted ? VFD_AMBER : VFD_CYAN;
    const noteCol = ui.muted ? VFD_AMBER : (gate || isModOnly ? VFD_CYAN : "rgba(70, 250, 224, 0.52)");
    const pat = t.pats ? t.pats[v] : 0xFF;
    const parts = [
      ann(`V${v + 1}`, gate || isModOnly, hdrCol),
      { k: "gap", w: compact ? 2 : 3 },
      { k: "seg", s: note, n: 3, c: noteCol }
    ];
    if (wide && !currentMeta?.isSid) {
      parts.push(lbl("PAT"), seg(pat < 0xFF ? hex(pat, 2) : "--", 2, VFD_CYAN));
    }
    if (!currentMeta?.isSid) {
      parts.push(lbl("INS"), seg(ins ? hex(ins, 2) : "--", 2, VFD_AMBER));
    }
    parts.push(
      { k: "dot", s: name, n: 0, c: hdrCol },
      { k: "flex" }
    );
    if (pwText) {
      parts.push({ k: "dot", s: pwText, n: pwText.length, c: VFD_AMBER }, { k: "gap", w: 5 });
    }
    parts.push(ann(compact ? "F" : "FLT", filtered, VFD_AMBER));
    for (const [label, shortLabel, bit] of WAVE_BITS) {
      const bitOn = bit === 0x04 ? (inMod & 0x04) !== 0 : bit === 0x02 ? (inMod & 0x02) !== 0 : (ctrl & bit) !== 0;
      if (!wide && (bit === 0x04 || bit === 0x02) && !bitOn) continue;
      // Desktop VoiceScopeStrip: TRI/SAW/PLS = Cyan; NOI/SYN/RNG = Amber.
      const isAmber = bit === 0x80 || bit === 0x04 || bit === 0x02;
      parts.push(ann(compact ? shortLabel : label, bitOn, isAmber ? VFD_AMBER : VFD_CYAN));
    }
    if (wide || isModDriver) {
      parts.push(ann(compact ? "M" : "MOD", isModDriver, VFD_AMBER));
    }
    parts.push(ann(compact ? "G" : "GAT", gate, VFD_AMBER));
    ui.line.set(parts);
    ui.line.canvas.setAttribute("aria-label", `Voice ${v + 1} ${note} instrument ${ins} ${name}${pwText ? ` ${pwText}` : ""}`);
    drawScope(ui.canvas, t.scopes, v * len, len, scopeView, ui.color, ui.state, ui.muted, isModOnly, modText);
  }
  if (drawVoices) drawModBridges(t.numSids, bridgeFlags);

  if (drawChips || drawBuses) {
    for (let c = 0; c < chipUi.length && c < t.numSids; c++) {
      const ui = chipUi[c];
      if (drawChips) {
        const o = c * REGS_PER_CHIP;
        const fc = (regs[o + 21] & 7) | (regs[o + 22] << 3);
        const resRoute = regs[o + 23];
        const modeVol = regs[o + 24];
        const label = filterLabel(modeVol, resRoute);
        const filterActive = label !== "FILTER BYPASS";
        // Shared-filter conflict: >=2 active gated voices with distinct instruments routed through one SID filter
        let routedInstA = 0;
        let conflict = false;
        if (filterActive) {
          for (let lv = 0; lv < 3; lv++) {
            if ((resRoute & (1 << lv)) === 0) continue;
            const gv = c * 3 + lv;
            if ((regs[o + lv * 7 + 4] & 1) === 0) continue;
            const instId = t.insts[gv] || 0;
            if (!instId) continue;
            if (routedInstA === 0) routedInstA = instId;
            else if (routedInstA !== instId) { conflict = true; break; }
          }
        }
        const fText = !filterActive ? label : `${label} ~${fmtHz(t.cutoffHz[c])}`;
        const fCol = conflict ? VFD_RED : (filterActive ? VFD_AMBER : VFD_CYAN);
        ui.filter.set([{ k: "dot", s: fText, n: 0, c: fCol }]);
        ui.filter.canvas.setAttribute("aria-label", conflict ? `${fText} filter conflict` : fText);
        const fieldParts = [
          lbl("CUT"), seg(hex(fc, 3), 3, conflict ? VFD_RED : VFD_CYAN),
          lbl("RES"), seg(hex(resRoute >> 4, 1), 1, VFD_AMBER),
          lbl("VOL"), seg(hex(modeVol & 15, 1), 1, VFD_AMBER),
          lbl("MODE"), ann("LP", (modeVol & 0x10) !== 0, VFD_AMBER), ann("BP", (modeVol & 0x20) !== 0, VFD_AMBER), ann("HP", (modeVol & 0x40) !== 0, VFD_AMBER)
        ];
        if (!ui.fields.w || ui.fields.w >= 370) fieldParts.push(ann("3OFF", (modeVol & 0x80) !== 0, VFD_AMBER));
        fieldParts.push(
          { k: "gap", w: 4 },
          lbl("ROUTE"), ann("V1", (resRoute & 1) !== 0, VFD_CYAN), ann("V2", (resRoute & 2) !== 0, VFD_CYAN), ann("V3", (resRoute & 4) !== 0, VFD_CYAN)
        );
        if (!ui.fields.w || ui.fields.w >= 395) fieldParts.push(ann("EXT", (resRoute & 8) !== 0, VFD_CYAN));
        if (conflict || !ui.fields.w || ui.fields.w >= 435) fieldParts.push({ k: "gap", w: 3 }, ann("CONF", conflict, VFD_RED));
        ui.fields.set(fieldParts);
        drawChipBars(ui.bars, fc, resRoute >> 4, filterActive, conflict);
      }

      // Bus level: peak of the most recent ~1/30 s of post-filter chip output.
      const recent = Math.min(len, Math.round(sampleRate / 30));
      let pk = 0;
      for (let i = len - recent; i < len; i++) {
        const s = t.buses[c * len + i];
        if (Number.isFinite(s)) pk = Math.max(pk, Math.abs(s));
      }
      const db = ampToDb(pk);
      if (drawChips) drawMeter(ui.meter, db);
      if (drawBuses) {
        drawMeter(busUi[c].meter, db);
        drawScope(busUi[c].canvas, t.buses, c * len, len, scopeView, BUS_COLOR, busUi[c].state, false);
      }
    }
  }

  if (drawRegs) {
    for (let c = 0; c < regUi.length && c < t.numSids; c++) {
      const o = c * REGS_PER_CHIP;
      for (let v = 0; v < 3; v++) {
        const r = o + v * 7;
        const ctrl = regs[r + 4];
        const active = (ctrl & 0xF1) !== 0;
        const hexCol = active ? VFD_CYAN : VFD_WHITE;
        const showAdsr = !regUi[c][v].w || regUi[c][v].w >= 345;
        const pad = regUi[c][v].w && regUi[c][v].w < 375 ? 3 : undefined;
        const chipBase = currentMeta?.sidAddresses?.[c] ?? CHIP_ADDR[c];
        const parts = [
          seg(`$${hex(chipBase + v * 7, 4)}`, 5, VFD_CYAN, pad),
          lbl(`V${c * 3 + v + 1}`),
          lbl("F"), seg(hex(regs[r] | (regs[r + 1] << 8), 4), 4, hexCol, pad),
          lbl("PW"), seg(hex(regs[r + 2] | ((regs[r + 3] & 15) << 8), 3), 3, hexCol, pad)
        ];
        if (showAdsr) {
          parts.push(lbl("AD"), seg(hex(regs[r + 5], 2), 2, hexCol, pad), lbl("SR"), seg(hex(regs[r + 6], 2), 2, hexCol, pad));
        }
        parts.push(
          { k: "flex" },
          ann("TRI", (ctrl & 0x10) !== 0, VFD_CYAN), ann("SAW", (ctrl & 0x20) !== 0, VFD_CYAN),
          ann("PLS", (ctrl & 0x40) !== 0, VFD_CYAN), ann("NOI", (ctrl & 0x80) !== 0, VFD_CYAN),
          ann("GAT", (ctrl & 0x01) !== 0, VFD_AMBER)
        );
        regUi[c][v].set(parts);
      }
      const resRoute = regs[o + 23];
      const modeVol = regs[o + 24];
      const chipBase = currentMeta?.sidAddresses?.[c] ?? CHIP_ADDR[c];
      regUi[c][3].set([
        seg(`$${hex(chipBase + 21, 4)}`, 5, VFD_CYAN),
        lbl("FLT"),
        lbl("CUT"), seg(hex((regs[o + 21] & 7) | (regs[o + 22] << 3), 3), 3, VFD_CYAN),
        lbl("R"), seg(hex(resRoute >> 4, 1), 1, VFD_CYAN),
        lbl("V"), seg(hex(modeVol & 15, 1), 1, VFD_CYAN),
        { k: "flex" },
        ann("LP", (modeVol & 0x10) !== 0, VFD_AMBER), ann("BP", (modeVol & 0x20) !== 0, VFD_AMBER), ann("HP", (modeVol & 0x40) !== 0, VFD_AMBER),
        ann("1", (resRoute & 1) !== 0, VFD_AMBER), ann("2", (resRoute & 2) !== 0, VFD_AMBER), ann("3", (resRoute & 4) !== 0, VFD_AMBER)
      ]);
    }
  }

  setVfd(el.tmPoly, `${gated}/${t.numSids * 3}`);
  updateSyncDisplay(t.row);
  updateTempoDisplay();
}

const ROLL_NOTE_STRIDE = 6;

function setRollData(data) {
  rollData = data || new Float32Array(0);
  const rawCount = rollData.length >= 1 ? Math.floor(rollData[0]) : 0;
  rollNoteCount = rawCount > 0 && 1 + rawCount * ROLL_NOTE_STRIDE <= rollData.length ? rawCount : 0;
  const curveBase = 1 + rollNoteCount * ROLL_NOTE_STRIDE;
  let lo = 127;
  let hi = 0;
  for (let i = 0; i < rollNoteCount; i++) {
    const base = 1 + i * ROLL_NOTE_STRIDE;
    const m = rollData[base + 2];
    if (Number.isFinite(m)) {
      if (m < lo) lo = m;
      if (m > hi) hi = m;
    }
    const cStart = rollData[base + 4] | 0;
    const cLen = rollData[base + 5] | 0;
    if (cLen >= 2 && cStart >= curveBase && cStart + cLen * 2 <= rollData.length) {
      for (let p = 0; p < cLen; p++) {
        const pm = rollData[cStart + p * 2 + 1];
        if (Number.isFinite(pm)) {
          if (pm < lo) lo = pm;
          if (pm > hi) hi = pm;
        }
      }
    }
  }
  if (lo > hi) {
    rollMinMidi = 36;
    rollMaxMidi = 84;
  } else {
    rollMinMidi = Math.max(12, Math.floor(lo) - 2);
    rollMaxMidi = Math.min(108, Math.ceil(hi) + 2);
    if (rollMaxMidi - rollMinMidi < 24) {
      const mid = (rollMinMidi + rollMaxMidi) / 2;
      rollMinMidi = Math.max(12, Math.floor(mid - 12));
      rollMaxMidi = Math.min(108, rollMinMidi + 24);
    }
  }
  updateRollHead();
}

function sampleRollPitch(buf, cStart, cLen, relSec) {
  if (relSec <= buf[cStart]) return buf[cStart + 1];
  for (let p = 1; p < cLen; p++) {
    const idx = cStart + p * 2;
    const x1 = buf[idx];
    if (relSec <= x1) {
      const x0 = buf[idx - 2];
      const y0 = buf[idx - 1];
      const y1 = buf[idx + 1];
      const dx = x1 - x0;
      const t = dx > 1e-4 ? (relSec - x0) / dx : 0;
      return y0 + t * (y1 - y0);
    }
  }
  return buf[cStart + (cLen - 1) * 2 + 1];
}

function writeVfdRollDot(maxCols, maxRows, col, row, val, intensity) {
  if (col < 0 || col >= maxCols || row < 0 || row >= maxRows || intensity <= 0) return;
  const idx = row * maxCols + col;
  const cur = rollOwner[idx];
  const incomingPlaying = (val & 4) !== 0;
  const curPlaying = (cur & 4) !== 0;
  if (cur === 0 || (incomingPlaying && !curPlaying) || (incomingPlaying === curPlaying && intensity > rollAlpha[idx])) {
    rollOwner[idx] = val;
    rollAlpha[idx] = intensity;
  }
}

function updateRollHead() {
  if (!rollHeadLine) return;
  const n = currentMeta?.numSids || 1;
  const single = n === 1;
  const mint = "#78FF9C";
  rollHeadLine.set([
    { k: "dot", s: "PIANO ROLL", n: 0, c: VFD_CYAN },
    { k: "flex" },
    ...(single
      ? [ann("V1", true, VFD_CYAN), ann("V2", true, VFD_AMBER), ann("V3", true, mint)]
      : [ann("SID1", true, VFD_CYAN), ann("SID2", n >= 2, VFD_AMBER), ann("SID3", n >= 3, mint)])
  ]);
}

const ROLL_WINDOW_SEC = 6.0;
const ROLL_HEAD_FRAC = 0.35;

/**
 * Hardware-authentic VFD 4x3 discrete phosphor-dot Piano Roll (1:1 desktop ScopeDrawOperation parity):
 * - Single shared integer shift-register column `scrollCol = floor(playSec * colsPerSec) - headCol`
 *   so ALL rows and notes shift left in exact lockstep by 1 discrete 4x3 cell at a time
 * - Static `noteCol` and `spanCols` per note so bar lengths never breathe +/-1 cell while scrolling
 * - Exclusive per-cell phosphor ownership with sub-cell vertical intensity balance & fast-bend trail
 *   for GT2 `1xx`/`2xx`/`3xx` pitch bends
 */
function drawPianoRoll(playSec) {
  const c = el.pianoRoll;
  if (!c._w) return;
  const ctx = beginCanvas(c);
  const w = c._w;
  const h = c._h;
  const padX = 3;
  const padY = 3;
  const bodyW = Math.max(12, w - padX * 2);
  const bodyH = Math.max(10, h - padY * 2);
  const cellW = 4;
  const cellH = 3;
  const maxCols = Math.max(1, Math.floor(bodyW / cellW));
  const maxRows = Math.max(1, Math.floor(bodyH / cellH));
  const dpr = c._dpr || 1;

  // Cached offscreen unlit 4x3 dot matrix (rebuilt only on resize)
  const gKey = `${w}|${h}|${dpr}`;
  if (!rollGrid || rollGrid.key !== gKey) {
    const gc = document.createElement("canvas");
    gc.width = Math.round(w * dpr);
    gc.height = Math.round(h * dpr);
    const gctx = gc.getContext("2d");
    gctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    const mesh = new Path2D();
    for (let r = 0; r < maxRows; r++) {
      const py = padY + 1 + r * cellH;
      for (let col = 0; col < maxCols; col++) {
        mesh.rect(padX + 1 + col * cellW, py, 3, 2);
      }
    }
    gctx.fillStyle = "rgba(72, 108, 102, 0.15)";
    gctx.fill(mesh);
    rollGrid = { key: gKey, canvas: gc };
  }
  ctx.drawImage(rollGrid.canvas, 0, 0, w, h);

  const colsPerSec = maxCols / ROLL_WINDOW_SEC;
  const headCol = clamp(Math.round(maxCols * activeRollHeadFrac()), 0, maxCols - 1);
  const scrollCol = Math.floor(playSec * colsPerSec) - headCol;
  const winStart = scrollCol / colsPerSec;
  const winEnd = (scrollCol + maxCols) / colsPerSec;
  const pitchSpan = Math.max(1, rollMaxMidi - rollMinMidi);
  const singleSid = (currentMeta?.numSids || 1) === 1;
  const hasSidRoll = Boolean(currentMeta?.isSid && sidRollEvents.length > 0);

  if (rollNoteCount > 0 || hasSidRoll) {
    const totalCells = maxCols * maxRows;
    if (rollOwner.length < totalCells) {
      const cap = Math.max(totalCells, 4096);
      rollOwner = new Uint8Array(cap);
      rollAlpha = new Uint8Array(cap);
    }
    rollOwner.fill(0, 0, totalCells);
    rollAlpha.fill(0, 0, totalCells);

    const mask = computeMuteMask();
    if (hasSidRoll) {
      let loM = 127;
      let hiM = 0;
      for (const ev of sidRollEvents) {
        for (let v = 0; v < ev.notes.length; v++) {
          const m = ev.notes[v];
          if (m >= 0) {
            if (m < loM) loM = m;
            if (m > hiM) hiM = m;
          }
        }
      }
      if (loM <= hiM) {
        const minM = Math.max(12, Math.floor(loM) - 3);
        const maxM = Math.min(108, Math.ceil(hiM) + 3);
        rollMinMidi = minM;
        rollMaxMidi = maxM - minM < 24 ? Math.min(108, minM + 24) : maxM;
      }
      const sidSpan = Math.max(1, rollMaxMidi - rollMinMidi);
      for (let ei = 0; ei < sidRollEvents.length; ei++) {
        const ev = sidRollEvents[ei];
        const nextT = ei + 1 < sidRollEvents.length ? sidRollEvents[ei + 1].t : ev.t + 0.04;
        const rawC0 = Math.round(ev.t * colsPerSec) - scrollCol;
        const rawC1 = Math.max(rawC0, Math.round(nextT * colsPerSec) - scrollCol);
        if (rawC1 < 0 || rawC0 >= maxCols) continue;
        const c0 = Math.max(0, rawC0);
        const c1 = Math.min(maxCols - 1, rawC1);
        const isPlay = Math.abs(playSec - ev.t) < 0.08;
        for (let v = 0; v < ev.notes.length; v++) {
          if ((mask & (1 << v)) !== 0) continue;
          const m = ev.notes[v];
          if (m < 0) continue;
          const ci = singleSid ? (v % 3) : (Math.floor(v / 3) % 3);
          const val = (ci + 1) | (isPlay ? 4 : 0);
          const inten = isPlay ? 255 : 175;
          const normY = clamp((rollMaxMidi - m) / sidSpan, 0, 1);
          const row = clamp(Math.floor(normY * (maxRows - 1)), 0, maxRows - 1);
          for (let col = c0; col <= c1; col++) {
            writeVfdRollDot(maxCols, maxRows, col, row, val, inten);
          }
        }
      }
    } else {
    const curveBase = 1 + rollNoteCount * ROLL_NOTE_STRIDE;
    const searchStart = winStart - 12.0;
    let lo = 0;
    let hi = rollNoteCount;
    while (lo < hi) {
      const mid = (lo + hi) >> 1;
      if (rollData[1 + mid * ROLL_NOTE_STRIDE] < searchStart) lo = mid + 1;
      else hi = mid;
    }

    // Physical VFD pixel ownership: 1 phosphor color per (col, row); playing notes take priority over idle notes.
    for (let i = lo; i < rollNoteCount; i++) {
      const base = 1 + i * ROLL_NOTE_STRIDE;
      const s = rollData[base];
      if (s > winEnd) break;
      const e = rollData[base + 1];
      if (e < winStart) continue;
      const vIdx = rollData[base + 3] | 0;
      if ((mask & (1 << vIdx)) !== 0) continue;

      const noteCol = Math.round(s * colsPerSec);
      const spanCols = Math.max(1, Math.round((e - s) * colsPerSec));
      const c0Raw = noteCol - scrollCol;
      const c1Raw = c0Raw + spanCols - 1;
      if (c1Raw < 0 || c0Raw >= maxCols) continue;
      const c0 = Math.max(0, c0Raw);
      const c1 = Math.min(maxCols - 1, c1Raw);

      const ci = singleSid ? (vIdx % 3) : (Math.floor(vIdx / 3) % 3);
      const isPlaying = playSec >= s && playSec <= e;
      const val = (ci + 1) | (isPlaying ? 4 : 0);
      const baseInt = isPlaying ? 255 : 150;

      const cStart = rollData[base + 4] | 0;
      const cLen = rollData[base + 5] | 0;
      if (cLen >= 2 && cStart >= curveBase && cStart + cLen * 2 <= rollData.length) {
        let prevRow = -1;
        for (let col = c0; col <= c1; col++) {
          const colSec = (scrollCol + col + 0.5) / colsPerSec;
          const midiF = sampleRollPitch(rollData, cStart, cLen, colSec - s);
          const normY = clamp((rollMaxMidi - midiF) / pitchSpan, 0, 1);
          const rowF = clamp(normY * (maxRows - 1), 0, Math.max(0, maxRows - 1.001));
          const r0 = Math.floor(rowF);
          const frac = rowF - r0;

          // Sub-cell phosphor balance between adjacent 3 px rows preserves discrete matrix while gliding smoothly.
          const a0 = Math.round(baseInt * (1 - frac));
          const a1 = Math.round(baseInt * frac);
          writeVfdRollDot(maxCols, maxRows, col, r0, val, a0);
          if (frac > 0.08 && r0 + 1 < maxRows) {
            writeVfdRollDot(maxCols, maxRows, col, r0 + 1, val, a1);
          }

          // Vertical phosphor trail when a fast bend jumps >= 2 rows in one 4 px column.
          if (prevRow >= 0 && Math.abs(r0 - prevRow) >= 2) {
            const trailInt = isPlaying ? 120 : 75;
            const loR = Math.min(r0, prevRow) + 1;
            const hiR = Math.max(r0, prevRow) - 1;
            for (let tr = loR; tr <= hiR; tr++) {
              writeVfdRollDot(maxCols, maxRows, col, tr, val, trailInt);
            }
          }
          prevRow = r0;
        }
      } else {
        const midi = rollData[base + 2];
        const normY = clamp((rollMaxMidi - midi) / pitchSpan, 0, 1);
        const row = clamp(Math.floor(normY * (maxRows - 1)), 0, maxRows - 1);
        for (let col = c0; col <= c1; col++) {
          writeVfdRollDot(maxCols, maxRows, col, row, val, baseInt);
        }
      }
    }
    }

    const dimPaths = [new Path2D(), new Path2D(), new Path2D()];
    const midPaths = [new Path2D(), new Path2D(), new Path2D()];
    const litPaths = [new Path2D(), new Path2D(), new Path2D()];
    const hasDim = [false, false, false];
    const hasMid = [false, false, false];
    const hasLit = [false, false, false];
    for (let r = 0; r < maxRows; r++) {
      const rowBase = r * maxCols;
      const py = padY + 1 + r * cellH;
      for (let col = 0; col < maxCols; col++) {
        const idx = rowBase + col;
        const val = rollOwner[idx];
        if (val === 0) continue;
        const ci = (val & 3) - 1;
        const isPlay = (val & 4) !== 0;
        const inten = rollAlpha[idx];
        const px = padX + 1 + col * cellW;
        if (isPlay && inten >= 160) {
          litPaths[ci].rect(px, py, 3, 2);
          hasLit[ci] = true;
        } else if (inten >= 95) {
          midPaths[ci].rect(px, py, 3, 2);
          hasMid[ci] = true;
        } else {
          dimPaths[ci].rect(px, py, 3, 2);
          hasDim[ci] = true;
        }
      }
    }

    const cols = [VFD_CYAN, VFD_AMBER, "#78FF9C"];
    for (let ci = 0; ci < 3; ci++) {
      if (hasDim[ci]) {
        ctx.globalAlpha = 0.25;
        ctx.fillStyle = cols[ci];
        ctx.fill(dimPaths[ci]);
      }
      if (hasMid[ci]) {
        ctx.globalAlpha = 0.52;
        ctx.fillStyle = cols[ci];
        ctx.fill(midPaths[ci]);
      }
      if (hasLit[ci]) {
        ctx.globalAlpha = 0.34;
        ctx.strokeStyle = cols[ci];
        ctx.lineWidth = 2.4;
        ctx.stroke(litPaths[ci]);
        ctx.globalAlpha = 1;
        ctx.fillStyle = cols[ci];
        ctx.fill(litPaths[ci]);
      }
    }
    ctx.globalAlpha = 1;
  }

  // Quantized VFD Amber playhead column aligned to the discrete 4x3 grid
  ctx.fillStyle = "rgba(255, 170, 59, 0.88)";
  ctx.fillRect(padX + 1 + headCol * cellW, padY, 2.5, bodyH);
  rollDirty = false;
}

// ---------- Screen Wake Lock (opt-in visualizer keep-awake) ----------
async function syncWakeLock() {
  if (!("wakeLock" in navigator)) return;
  const shouldHold = wakeLockWanted && playing && document.visibilityState === "visible";
  if (shouldHold && !wakeLockSentinel) {
    try {
      wakeLockSentinel = await navigator.wakeLock.request("screen");
      wakeLockSentinel.addEventListener("release", () => { wakeLockSentinel = null; });
    } catch { /* ignore battery-saver or background denial */ }
  } else if (!shouldHold && wakeLockSentinel) {
    try { await wakeLockSentinel.release(); } catch { /* ignore */ }
    wakeLockSentinel = null;
  }
}

function drawAnalyser() {
  if (!analyser) return;
  analyser.getFloatTimeDomainData(anaTime);
  const n = anaTime.length;
  let pk = 0;
  for (let i = 0; i < n; i++) {
    const s = anaTime[i];
    if (Number.isFinite(s)) pk = Math.max(pk, Math.abs(s));
  }
  const db = ampToDb(pk);
  drawMeter(el.tmPeakMeter, db);
  peakHoldDb = Number.isFinite(peakHoldDb) ? Math.max(db, peakHoldDb - 1.2) : db;
  const clipping = db >= -0.35 || peakHoldDb >= -0.35;
  el.tmClipLamp.classList.toggle("on", clipping);
  const peakCol = clipping ? VFD_RED : VFD_AMBER;
  setVfd(el.tmPeak, peakHoldDb <= -99 ? "---.-" : peakHoldDb.toFixed(1), peakCol);

  const mTab = activeMobileTab();
  if (mTab && mTab !== "mix") return;

  drawScope(el.masterScope, anaTime, 0, n, Math.min(n, scopeView), MASTER_COLOR, masterState, false);
  drawMeter(el.masterMeter, db);
  if (!mTab && !showRtaPanel) return;

  // Spectrum RTA: desktop-style chunky VFD segmented equalizer (55 Hz–10 kHz, up to 32 bands, Cyan -> Amber -> Red + peak-hold).
  const c = el.spectrum;
  if (!c._w) return;
  analyser.getFloatFrequencyData(anaFreq);
  const ctx = beginCanvas(c);
  const w = c._w;
  const h = c._h;
  const padX = 5;
  const plotTop = 5;
  const plotBottom = h - 14;
  const plotW = Math.max(16, w - padX * 2);
  const plotH = Math.max(20, plotBottom - plotTop);
  const cols = plotW >= 340 ? 32 : plotW >= 220 ? 24 : 16;
  const rows = clamp(Math.floor(plotH / 9), 7, 14);
  const colGap = cols >= 32 ? 2 : cols >= 24 ? 2.5 : 3;
  const colW = Math.max(4, (plotW - colGap * (cols - 1)) / cols);
  const segGap = 2;
  const segH = Math.max(3, (plotH - segGap * (rows - 1)) / rows);

  if (spectrumBands.length !== cols) {
    spectrumBands = new Float32Array(cols);
    spectrumPeaks = new Float32Array(cols);
  }

  // Cached offscreen unlit VFD LED matrix + subtle dB/Hz reference grid (rebuilt only on resize)
  const dpr = c._dpr || 1;
  const gridKey = `${w}|${h}|${cols}|${rows}|${dpr}`;
  if (!spectrumGrid || spectrumGrid.key !== gridKey) {
    const gc = document.createElement("canvas");
    gc.width = Math.round(w * dpr);
    gc.height = Math.round(h * dpr);
    const gctx = gc.getContext("2d");
    gctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    gctx.strokeStyle = "rgba(42, 66, 78, 0.35)";
    gctx.lineWidth = 1;
    for (let g = 1; g < 4; g++) {
      const gy = Math.round(plotTop + (plotH * g) / 4) + 0.5;
      gctx.beginPath(); gctx.moveTo(padX, gy); gctx.lineTo(padX + plotW, gy); gctx.stroke();
    }
    for (let g = 1; g < 5; g++) {
      const gx = Math.round(padX + Math.round((cols * g) / 5) * (colW + colGap) - colGap * 0.5) + 0.5;
      gctx.beginPath(); gctx.moveTo(gx, plotTop); gctx.lineTo(gx, plotBottom); gctx.stroke();
    }
    gctx.strokeStyle = "rgba(70, 110, 124, 0.45)";
    const baseLineY = Math.round(plotBottom) + 0.5;
    gctx.beginPath(); gctx.moveTo(padX, baseLineY); gctx.lineTo(padX + plotW, baseLineY); gctx.stroke();

    const ghost = new Path2D();
    for (let ci = 0; ci < cols; ci++) {
      const cx = padX + ci * (colW + colGap);
      for (let ri = 0; ri < rows; ri++) {
        const ry = plotBottom - (ri + 1) * segH - ri * segGap;
        ghost.rect(cx, ry, colW, segH);
      }
    }
    gctx.fillStyle = "rgba(72, 108, 102, 0.17)";
    gctx.fill(ghost);
    spectrumGrid = { key: gridKey, canvas: gc };
  }
  ctx.drawImage(spectrumGrid.canvas, 0, 0, w, h);

  const binHz = sampleRate / analyser.fftSize;
  const fMin = 55;
  const fMax = Math.min(10000, sampleRate / 2);
  const ratio = Math.log(fMax / fMin);
  const amberRow = Math.floor(rows * 0.56);
  const redRow = Math.floor(rows * 0.80);

  const cyanPath = new Path2D();
  const amberPath = new Path2D();
  const redPath = new Path2D();
  let hasCyan = false;
  let hasAmber = false;
  let hasRed = false;

  for (let ci = 0; ci < cols; ci++) {
    const f0 = fMin * Math.exp((ratio * ci) / cols);
    const f1 = fMin * Math.exp((ratio * (ci + 1)) / cols);
    const i0 = Math.max(1, Math.floor(f0 / binHz));
    const i1 = Math.max(i0, Math.min(anaFreq.length - 1, Math.ceil(f1 / binHz)));
    let m = -140;
    for (let i = i0; i <= i1; i++) {
      const v = anaFreq[i];
      if (Number.isFinite(v) && v > m) m = v;
    }
    const norm = clamp((m + 80) / 52, 0, 1);
    spectrumBands[ci] = Math.max(norm, spectrumBands[ci] - 0.055);
    spectrumPeaks[ci] = Math.max(spectrumBands[ci], spectrumPeaks[ci] - 0.013);

    const litRows = Math.round(spectrumBands[ci] * rows);
    const peakRow = spectrumPeaks[ci] > 0.04 ? clamp(Math.round(spectrumPeaks[ci] * (rows - 1)), 0, rows - 1) : -1;
    const maxRi = Math.max(litRows - 1, peakRow);
    const cx = padX + ci * (colW + colGap);

    for (let ri = 0; ri <= maxRi; ri++) {
      if (ri >= litRows && ri !== peakRow) continue;
      const ry = plotBottom - (ri + 1) * segH - ri * segGap;
      if (ri >= redRow) { redPath.rect(cx, ry, colW, segH); hasRed = true; }
      else if (ri >= amberRow) { amberPath.rect(cx, ry, colW, segH); hasAmber = true; }
      else { cyanPath.rect(cx, ry, colW, segH); hasCyan = true; }
    }
  }

  const drawBand = (path, has, col) => {
    if (!has) return;
    ctx.globalAlpha = 0.28;
    ctx.strokeStyle = col;
    ctx.lineWidth = 2.4;
    ctx.stroke(path);
    ctx.globalAlpha = 1;
    ctx.fillStyle = col;
    ctx.fill(path);
  };
  drawBand(cyanPath, hasCyan, VFD_CYAN);
  drawBand(amberPath, hasAmber, VFD_AMBER);
  drawBand(redPath, hasRed, VFD_RED);

  ctx.fillStyle = "rgba(130, 152, 166, 0.78)";
  ctx.font = "9px Cascadia Mono, Consolas, monospace";
  ctx.textBaseline = "bottom";
  for (const [f, label] of [[120, "120Hz"], [500, "500Hz"], [2000, "2kHz"], [8000, "8kHz"]]) {
    if (f > fMax) continue;
    const x = padX + (Math.log(f / fMin) / ratio) * plotW;
    ctx.fillText(label, clamp(x - 10, padX, w - 34), h - 1);
  }
}

function setTimecode(elapsed, total) {
  const txt = `${elapsed}/${total}`;
  if (el.tpTime._tcText === txt) return;
  el.tpTime._tcText = txt;
  el.tpTime.setAttribute("aria-label", txt);
  // Desktop VfdTimecodeControl: elapsed in bright Cyan, '/' and duration in soft Amber.
  el.tpTime._tc.set([
    { k: "seg", s: elapsed, n: 8, c: VFD_CYAN, pad: 4 },
    { k: "seg", s: "/", n: 1, c: VFD_AMBER_SOFT, pad: 4 },
    { k: "seg", s: total, n: 8, c: VFD_AMBER_SOFT, pad: 0 }
  ]);
}

function renderTransport(outT, frameDt) {
  const dur = durationSec();
  const scrubbing = rollScrubSec !== null || seekDragging;
  const targetSec = rollScrubSec !== null
    ? rollScrubSec
    : seekDragging
      ? Number(el.seek.value)
      : playing
        ? Math.min(dur, lastSec + clamp(outT - lastT, 0, 0.1))
        : lastSec;

  // Monotonic phase-locked playhead so the Piano Roll & playhead glide smoothly at 60/120/240 FPS without telemetry jitter.
  if (scrubbing || !playing) {
    smoothPlaySec = targetSec;
  } else {
    const predicted = Math.min(dur, smoothPlaySec + frameDt);
    const drift = targetSec - predicted;
    smoothPlaySec = Math.abs(drift) > 0.18 ? targetSec : clamp(predicted + drift * 0.12, 0, dur);
  }

  const frac = dur > 0 ? clamp(smoothPlaySec / dur, 0, 1) : 0;
  let displaySec = smoothPlaySec;
  if (
    currentMeta?.isSid
    && !scrubbing
    && loopEnabled
    && !(loopEndSec > loopStartSec + 0.1)
    && songLoopEndSec > songLoopStartSec + 1.0
    && smoothPlaySec >= songLoopEndSec
  ) {
    const period = songLoopEndSec - songLoopStartSec;
    displaySec = songLoopStartSec + ((smoothPlaySec - songLoopStartSec) % period);
  }
  const dispFrac = dur > 0 ? clamp(displaySec / dur, 0, 1) : frac;
  el.tlProgress.style.transform = `scaleX(${dispFrac.toFixed(4)})`;
  el.tlHead.style.transform = `translateX(${(dispFrac * timelineWidth).toFixed(1)}px)`;
  const curStr = fmtClock(displaySec, true);
  const isFallbackSid = Boolean(currentMeta?.isSid && songDurationSource === "fallback");
  const rawTotal = fmtClock(dur, true);
  const totalStr = isFallbackSid
    ? `~${rawTotal.startsWith("0") ? rawTotal.slice(1) : rawTotal}`
    : rawTotal;
  const tcTitle = isFallbackSid
    ? "Estimated fallback duration (3:00) — load Songlengths.md5 in the HVSC/Local library for exact lengths"
    : songDurationSource === "md5"
      ? "Exact duration from HVSC Songlengths.md5"
      : "";
  if (el.tpTime.title !== tcTitle) el.tpTime.title = tcTitle;
  setTimecode(curStr, totalStr);
  if (playing && !scrubbing) syncMediaSessionPosition(displaySec, false);

  const mTab = activeMobileTab();
  if (((!mTab && showRollPanel) || mTab === "mix") && (playing || rollDirty || scrubbing || el.pianoRoll._dirty)) {
    el.pianoRoll._dirty = false;
    drawPianoRoll(smoothPlaySec);
  }
}

function syncTransportState(msg) {
  if (msg.seq >= controlSeq) {
    songEnded = Boolean(msg.ended);
    if (playing !== msg.playing) {
      const endedNaturally = playing && !msg.playing && !loopEnabled && Boolean(msg.ended);
      playing = msg.playing;
      applyPlayingUi();
      if (endedNaturally && playlist.length > 1 && playlistIdx + 1 < playlist.length) {
        playPlaylistIndex(playlistIdx + 1, true);
      }
    }
  }
  currentRow = msg.row;
  lastSec = msg.sec;
  lastT = msg.t;
  if (!seekDragging) el.seek.value = String(msg.sec);
}

function applyTelemetry(msg) {
  syncTransportState(msg);
  if (telemetry && telemetry !== msg) recycleTelemetry(telemetry);
  telemetry = msg;
  const dspPct = Math.round(msg.dspLoad * 100);
  const dspCol = dspPct >= 80 ? VFD_RED : dspPct >= 50 ? VFD_AMBER : VFD_CYAN;
  setVfd(el.tmDsp, String(dspPct), dspCol);
  updateDspMetrics(dspPct);
}

function frame(now) {
  rafId = 0;
  const outT = outputTime();
  let picked = null;
  while (telemetryQueue.length && telemetryQueue[0].t <= outT) {
    if (picked) recycleTelemetry(picked);
    picked = telemetryQueue.shift();
  }
  // Safety valve if the output clock stalls (e.g. suspended context): never let the queue grow unbounded.
  while (telemetryQueue.length > 24) {
    if (picked) recycleTelemetry(picked);
    picked = telemetryQueue.shift();
  }
  if (picked) {
    applyTelemetry(picked);
    renderTelemetry(picked);
    needsRedraw = false;
  } else if (needsRedraw && telemetry) {
    renderTelemetry(telemetry);
    needsRedraw = false;
  }
  // Master scope + RTA at ~30 Hz (same cadence as telemetry); halves canvas work on 120 Hz phones.
  if (analyser && (playing || analyserTail > 0) && now - lastAnalyserDraw >= 30) {
    lastAnalyserDraw = now;
    drawAnalyser();
    if (!playing) analyserTail--;
  }
  if (currentMeta) {
    const frameDt = lastFrameNow ? clamp((now - lastFrameNow) / 1000, 0, 0.05) : 0;
    renderTransport(outT, frameDt);
  }
  if (marqueeActive) updateMarquees(now);
  lastFrameNow = now;
  const keepRunning =
    playing ||
    marqueeActive ||
    analyserTail > 0 ||
    needsRedraw ||
    rollDirty ||
    seekDragging ||
    rollScrubSec !== null ||
    telemetryQueue.length > 0;
  if (keepRunning) {
    if (!fpsStamp) {
      fpsStamp = now;
    } else {
      fpsFrames++;
      if (now - fpsStamp >= 1000) {
        const fps = Math.round((fpsFrames * 1000) / (now - fpsStamp));
        const fpsCol = fps >= 50 || fps === 0 ? VFD_CYAN : fps >= 30 ? VFD_AMBER : VFD_RED;
        setVfd(el.tmFps, String(fps), fpsCol);
        fpsFrames = 0;
        fpsStamp = now;
      }
    }
    rafId = requestAnimationFrame(frame);
  } else {
    fpsFrames = 0;
    fpsStamp = 0;
    lastFrameNow = 0;
  }
}

// ---------- MediaSession (Android / OS notification & lockscreen controls) ----------
// Chromium requires an active <audio> >= 5 s to promote a tab to an Android/OS MediaSession;
// keeping reSID-fp connected directly to audioCtx.destination avoids MediaStream resampling wobble.
function makeSilentWavUrl() {
  const sr = 8000;
  const samples = sr * 10; // 10 s mono 8-bit unsigned PCM (0x80 = exact silence, ~80 KB)
  const buf = new ArrayBuffer(44 + samples);
  const v = new DataView(buf);
  const wStr = (o, s) => { for (let i = 0; i < s.length; i++) v.setUint8(o + i, s.charCodeAt(i)); };
  wStr(0, "RIFF"); v.setUint32(4, 36 + samples, true);
  wStr(8, "WAVE"); wStr(12, "fmt "); v.setUint32(16, 16, true);
  v.setUint16(20, 1, true); v.setUint16(22, 1, true);
  v.setUint32(24, sr, true); v.setUint32(28, sr, true);
  v.setUint16(32, 1, true); v.setUint16(34, 8, true);
  wStr(36, "data"); v.setUint32(40, samples, true);
  new Uint8Array(buf, 44).fill(0x80);
  return URL.createObjectURL(new Blob([buf], { type: "audio/wav" }));
}

function syncMediaSessionMeta() {
  if (!("mediaSession" in navigator) || typeof MediaMetadata === "undefined" || !currentMeta) return;
  const n = currentMeta.numSids || 1;
  const sub = currentMeta.subtuneCount > 1 ? ` · Subtune ${(currentMeta.subtuneIndex || 0) + 1}/${currentMeta.subtuneCount}` : "";
  try {
    navigator.mediaSession.metadata = new MediaMetadata({
      title: currentMeta.title || (currentMeta.isSid ? "Imported .sid" : "Imported .sng"),
      artist: currentMeta.author || "ChipForge Web Player",
      album: `${currentMeta.copyright ? `${currentMeta.copyright} · ` : ""}${n}× SID (${isNtsc ? "NTSC" : "PAL"})${sub}`,
      artwork: [
        { src: new URL("./icons/icon-256.png", location.href).href, sizes: "256x256", type: "image/png" },
        { src: new URL("./icons/icon-24.png", location.href).href, sizes: "24x24", type: "image/png" }
      ]
    });
  } catch { /* ignore unsupported metadata fields */ }
}

function syncMediaSessionPosition(sec, force = true) {
  if (!("mediaSession" in navigator) || !navigator.mediaSession.setPositionState || !currentMeta) return;
  const now = performance.now();
  if (!force && now - lastMediaPosStamp < 1000) return;
  const dur = durationSec();
  if (!(dur > 0)) return;
  lastMediaPosStamp = now;
  try {
    navigator.mediaSession.setPositionState({
      duration: dur,
      playbackRate: 1,
      position: clamp(sec, 0, dur)
    });
  } catch { /* ignore */ }
}

function syncMediaSessionPlayback() {
  if (bridgeAudio) {
    if (playing) bridgeAudio.play().catch(() => {});
    else bridgeAudio.pause();
  }
  if (!("mediaSession" in navigator)) return;
  navigator.mediaSession.playbackState = !currentMeta ? "none" : playing ? "playing" : "paused";
  syncMediaSessionPosition(lastSec, true);
}

function initMediaSessionHandlers() {
  if (!("mediaSession" in navigator)) return;
  const bind = (action, fn) => {
    try { navigator.mediaSession.setActionHandler(action, fn); } catch { /* unsupported action */ }
  };
  bind("play", () => setPlaying(true).catch((e) => showError(String(e))));
  bind("pause", () => setPlaying(false).catch((e) => showError(String(e))));
  bind("stop", () => stop());
  bind("seekbackward", (d) => {
    if (!currentMeta) return;
    seekSec(clamp(lastSec - (d?.seekOffset || SEEK_STEP_SEC), 0, durationSec()));
  });
  bind("seekforward", (d) => {
    if (!currentMeta) return;
    seekSec(clamp(lastSec + (d?.seekOffset || SEEK_STEP_SEC), 0, durationSec()));
  });
  bind("seekto", (d) => {
    if (!currentMeta || typeof d?.seekTime !== "number") return;
    seekSec(clamp(d.seekTime, 0, durationSec()));
  });
  bind("previoustrack", () => stepTrackOrSubtune(-1));
  bind("nexttrack", () => stepTrackOrSubtune(1));
}

function stepTrackOrSubtune(delta) {
  if (!workletNode || !currentMeta) return;
  if (playlist.length > 1) {
    const next = (playlistIdx + delta + playlist.length) % playlist.length;
    playPlaylistIndex(next, true);
    return;
  }
  const count = currentMeta.subtuneCount || 1;
  if (count > 1) {
    const next = clamp((currentMeta.subtuneIndex || 0) + delta, 0, count - 1);
    if (next !== currentMeta.subtuneIndex) {
      el.selSubtune.value = String(next);
      workletNode.port.postMessage({ type: "subtune", subtune: next });
      return;
    }
  }
  seekSec(0);
}

// ---------- master volume, playlist & shareable links ----------
const NORM_CACHE_KEY = "cf_norm_cache";
const NORM_CACHE_MAX = 640;
const normPendingResolvers = new Map();

function loadNormCache() {
  try {
    const raw = localStorage.getItem(NORM_CACHE_KEY);
    if (!raw) return {};
    const parsed = JSON.parse(raw);
    return parsed && typeof parsed === "object" ? parsed : {};
  } catch {
    return {};
  }
}

function saveNormCache(cache) {
  try {
    const keys = Object.keys(cache);
    if (keys.length > NORM_CACHE_MAX) {
      for (const k of keys.slice(0, keys.length - NORM_CACHE_MAX)) delete cache[k];
    }
    localStorage.setItem(NORM_CACHE_KEY, JSON.stringify(cache));
  } catch { /* ignore quota or privacy-mode denial */ }
}

function hashSngBytes(bytes) {
  // Fast FNV-1a 64-bit hash (BigInt not needed; two independent 32-bit lanes avoid collisions).
  let h1 = 0x811c9dc5;
  let h2 = 0x9e3779b9;
  for (let i = 0; i < bytes.length; i++) {
    const b = bytes[i];
    h1 ^= b;
    h1 = Math.imul(h1, 0x01000193);
    h2 ^= b + i;
    h2 = Math.imul(h2, 0x85ebca6b);
  }
  return `${(h1 >>> 0).toString(16)}_${(h2 >>> 0).toString(16)}_${bytes.length}`;
}

function isSidBytes(bytes) {
  return Boolean(
    bytes && bytes.length >= 4 &&
    (bytes[0] === 0x50 || bytes[0] === 0x52) &&
    bytes[1] === 0x53 && bytes[2] === 0x49 && bytes[3] === 0x44
  );
}

function buildNormCacheKey(bytes, subtune, durationSec) {
  let chipMask = 0;
  for (let c = 0; c < 3; c++) if (chipIs6581[c]) chipMask |= (1 << c);
  const ms = Number(el.selMs.value);
  const ntsc = ntscUserOverride ? (isNtsc ? 1 : 0) : -1;
  const isSid = isSidBytes(bytes);
  const dur = Number(durationSec) || currentMeta?.durationSec || 180;
  const durBucket = isSid ? Math.round(dur) : 0;
  return {
    key: `${hashSngBytes(bytes)}|${subtune}|${chipMask}|${ms}|${ntsc}|${savedStereoMode}|${durBucket}`,
    chipMask,
    ms,
    ntsc,
    stereo: savedStereoMode,
    durationSec: dur
  };
}

function applyNormGain(immediate = false) {
  const lin = normEnabled ? Math.pow(10, normGainDb / 20) : 1.0;
  if (normGainNode && audioCtx) {
    if (immediate) {
      normGainNode.gain.cancelScheduledValues(audioCtx.currentTime);
      normGainNode.gain.setValueAtTime(lin, audioCtx.currentTime);
    } else {
      normGainNode.gain.setTargetAtTime(lin, audioCtx.currentTime, 0.8);
    }
  }
  el.togNorm.classList.toggle("active", normEnabled);
  el.togNorm.setAttribute("aria-pressed", String(normEnabled));
  if (normLastReport) {
    const sign = normLastReport.gainDb >= 0 ? "+" : "";
    const status = normEnabled ? `active (${sign}${normLastReport.gainDb.toFixed(1)} dB)` : `off (would apply ${sign}${normLastReport.gainDb.toFixed(1)} dB)`;
    el.togNorm.title = `Normalize loudness to -14 LUFS: ${status} — song ${normLastReport.lufs.toFixed(1)} LUFS, peak ${normLastReport.peakDb.toFixed(1)} dBFS`;
  } else {
    el.togNorm.title = "Normalize loudness to -14 LUFS (static, peak-capped at -1 dBFS)";
  }
}

function ensureNormWorker() {
  if (normWorker || !wasmBytes || typeof Worker === "undefined") return;
  try {
    normWorker = new Worker("./norm-worker.js", { type: "module" });
    normWorker.onmessage = (ev) => {
      const m = ev.data;
      if (!m) return;
      if (m.type === "result") {
        const resolver = normPendingResolvers.get(m.jobId);
        if (resolver) {
          normPendingResolvers.delete(m.jobId);
          resolver(m);
        }
        if (m.jobId === normJobSeq) {
          normLastReport = m;
          normGainDb = Number.isFinite(m.gainDb) ? m.gainDb : 0;
          applyNormGain(false);
        }
      } else if (m.type === "error") {
        const resolver = normPendingResolvers.get(m.jobId);
        if (resolver) {
          normPendingResolvers.delete(m.jobId);
          resolver(null);
        }
      } else if (m.type === "structureResult") {
        const resolver = sidStructPendingResolvers.get(m.jobId);
        if (resolver) {
          sidStructPendingResolvers.delete(m.jobId);
          resolver(m);
        }
      } else if (m.type === "structureError") {
        const resolver = sidStructPendingResolvers.get(m.jobId);
        if (resolver) {
          sidStructPendingResolvers.delete(m.jobId);
          resolver(null);
        }
      }
    };
    normWorker.onerror = () => {
      for (const resolve of normPendingResolvers.values()) resolve(null);
      normPendingResolvers.clear();
      for (const resolve of sidStructPendingResolvers.values()) resolve(null);
      sidStructPendingResolvers.clear();
      normWorker = null;
    };
    normWorker.postMessage({ type: "init", wasmBytes: wasmBytes.slice(0) });
  } catch {
    normWorker = null;
  }
}

function scanLoudnessForBytes(bytes, subtune, immediate = false, durationSec = currentMeta?.durationSec || 180) {
  const { key, chipMask, ms, ntsc, stereo, durationSec: dur } = buildNormCacheKey(bytes, subtune, durationSec);
  const jobId = ++normJobSeq;
  const cache = loadNormCache();
  const cached = cache[key];
  if (cached && Number.isFinite(cached.gainDb)) {
    normLastReport = cached;
    normGainDb = cached.gainDb;
    applyNormGain(immediate);
    return Promise.resolve(cached);
  }
  ensureNormWorker();
  if (!normWorker) return Promise.resolve(null);
  return new Promise((resolve) => {
    normPendingResolvers.set(jobId, (res) => {
      if (res && Number.isFinite(res.gainDb)) {
        const updated = loadNormCache();
        updated[key] = {
          lufs: res.lufs,
          peakDb: res.peakDb,
          gainDb: res.gainDb,
          durationSec: res.durationSec
        };
        saveNormCache(updated);
      }
      resolve(res);
    });
    const bytesCopy = bytes.slice(0);
    normWorker.postMessage(
      { type: "analyze", jobId, bytes: bytesCopy, subtune, chipMask, ms, ntsc, stereo, durationSec: dur },
      [bytesCopy.buffer]
    );
  });
}

function requestLoudnessScan(immediate = false) {
  if (!currentSngBytes || !currentMeta) return;
  if (!normEnabled) {
    normJobSeq++;
    applyNormGain(immediate);
    return;
  }
  const dur = currentMeta.durationSec || 180;
  const { key } = buildNormCacheKey(currentSngBytes, currentMeta.subtuneIndex || 0, dur);
  const cached = loadNormCache()[key];
  if (cached && Number.isFinite(cached.gainDb)) {
    normLastReport = cached;
    normGainDb = cached.gainDb;
    applyNormGain(immediate);
    return;
  }
  scanLoudnessForBytes(currentSngBytes, currentMeta.subtuneIndex || 0, immediate, dur);
}

function applyMasterVolume() {
  const eff = masterMuted ? 0 : masterVolume;
  if (gainNode && audioCtx) {
    gainNode.gain.setTargetAtTime(eff, audioCtx.currentTime, 0.01);
  }
  el.btnMute.classList.toggle("active", masterMuted || masterVolume === 0);
  el.btnMute.setAttribute("aria-pressed", String(masterMuted || masterVolume === 0));
  el.btnMuteIcon.innerHTML = `<use href="#i-${masterMuted || masterVolume === 0 ? "vol-mute" : "vol"}"/>`;
}

function syncPlaylistUi() {
  const multi = playlist.length > 1;
  el.playlistBadge.hidden = !multi;
  if (multi) el.playlistBadge.textContent = `${playlistIdx + 1}/${playlist.length}`;
  el.btnNext.hidden = !multi;
}

function toBase64Url(bytes) {
  let bin = "";
  for (let i = 0; i < bytes.length; i += 0x8000) {
    bin += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  }
  return btoa(bin).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

function fromBase64Url(str) {
  const pad = str.length % 4 ? "=".repeat(4 - (str.length % 4)) : "";
  const bin = atob(str.replace(/-/g, "+").replace(/_/g, "/") + pad);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

async function compressBytes(bytes) {
  if (typeof CompressionStream === "undefined") return bytes;
  const cs = new CompressionStream("deflate-raw");
  const writer = cs.writable.getWriter();
  const writePromise = writer.write(bytes).then(() => writer.close());
  const readPromise = new Response(cs.readable).arrayBuffer();
  const [, buf] = await Promise.all([writePromise, readPromise]);
  return new Uint8Array(buf);
}

async function decompressBytes(bytes, maxOutBytes = MAX_SNG_BYTES) {
  if (typeof DecompressionStream === "undefined") {
    throw new Error("DecompressionStream is not supported in this browser.");
  }
  const ds = new DecompressionStream("deflate-raw");
  const writer = ds.writable.getWriter();
  const reader = ds.readable.getReader();
  const writePromise = (async () => {
    await writer.write(bytes);
    await writer.close();
  })().catch(() => {});

  const chunks = [];
  let total = 0;
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      if (!value || !value.byteLength) continue;
      total += value.byteLength;
      if (total > maxOutBytes) {
        await reader.cancel();
        throw new Error("Shared song exceeds maximum allowed size.");
      }
      chunks.push(value);
    }
  } finally {
    await writePromise;
  }
  const out = new Uint8Array(total);
  let off = 0;
  for (const chunk of chunks) {
    out.set(chunk, off);
    off += chunk.byteLength;
  }
  return out;
}

async function readResponseWithLimit(resp, maxBytes = MAX_SNG_BYTES) {
  const cl = Number(resp.headers.get("content-length"));
  if (Number.isFinite(cl) && cl > maxBytes) {
    throw new Error(`Remote file exceeds ${Math.round(maxBytes / (1024 * 1024))} MB limit.`);
  }
  if (!resp.body?.getReader) {
    const buf = await resp.arrayBuffer();
    if (buf.byteLength > maxBytes) {
      throw new Error(`Remote file exceeds ${Math.round(maxBytes / (1024 * 1024))} MB limit.`);
    }
    return buf;
  }
  const reader = resp.body.getReader();
  const chunks = [];
  let total = 0;
  while (true) {
    const { value, done } = await reader.read();
    if (done) break;
    if (!value || !value.byteLength) continue;
    total += value.byteLength;
    if (total > maxBytes) {
      await reader.cancel();
      throw new Error(`Remote file exceeds ${Math.round(maxBytes / (1024 * 1024))} MB limit.`);
    }
    chunks.push(value);
  }
  const out = new Uint8Array(total);
  let off = 0;
  for (const chunk of chunks) {
    out.set(chunk, off);
    off += chunk.byteLength;
  }
  return out.buffer;
}

async function shareCurrentSong() {
  if (!currentMeta) return;
  const base = `${location.origin}${location.pathname}`;
  let directUrl = "";
  if (currentHvscPath) {
    const encoded = currentHvscPath.split("/").map((s) => encodeURIComponent(s)).join("/");
    directUrl = `${base}?hvsc=${encoded}`;
  } else if (currentDemoId) {
    directUrl = `${base}?demo=${encodeURIComponent(currentDemoId)}`;
  } else if (currentSourceUrl) {
    directUrl = `${base}?url=${encodeURIComponent(currentSourceUrl)}`;
  }

  if (directUrl) {
    try {
      await navigator.clipboard.writeText(directUrl);
      setStatus("ok", t("shareCopied", "Share link copied to clipboard"));
      trackOnce("/player/event/share_link_copied");
    } catch {
      window.prompt(t("sharePrompt", "Copy shareable link:"), directUrl);
    }
    return;
  }

  if (!currentSngBytes) return;
  const buildHashUrl = async () => {
    const packed = await compressBytes(currentSngBytes);
    const b64 = toBase64Url(packed);
    if (b64.length > MAX_HASH_B64_LEN) return null;
    const prefix = currentMeta?.isSid ? "sid" : "sng";
    return `${base}#${prefix}=${b64}`;
  };

  // Preserve Safari clipboard user-gesture by passing an async Blob promise to ClipboardItem when available.
  if (typeof ClipboardItem !== "undefined" && navigator.clipboard?.write) {
    let resolvedUrl = "";
    let tooLarge = false;
    try {
      const item = new ClipboardItem({
        "text/plain": buildHashUrl().then((url) => {
          if (!url) {
            tooLarge = true;
            throw new Error("TOO_LARGE");
          }
          resolvedUrl = url;
          return new Blob([url], { type: "text/plain" });
        })
      });
      await navigator.clipboard.write([item]);
      setStatus("ok", t("shareCopied", "Share link copied to clipboard"));
      trackOnce("/player/event/share_link_copied");
      return;
    } catch {
      if (tooLarge) {
        setStatus("idle", t("shareTooLarge", "Song too large for URL hash — host the file and use ?url=..."));
        return;
      }
      if (resolvedUrl) {
        window.prompt(t("sharePrompt", "Copy shareable link:"), resolvedUrl);
        return;
      }
    }
  }

  try {
    const shareUrl = await buildHashUrl();
    if (!shareUrl) {
      setStatus("idle", t("shareTooLarge", "Song too large for URL hash — host the file and use ?url=..."));
      return;
    }
    try {
      await navigator.clipboard.writeText(shareUrl);
      setStatus("ok", t("shareCopied", "Share link copied to clipboard"));
      trackOnce("/player/event/share_link_copied");
    } catch {
      window.prompt(t("sharePrompt", "Copy shareable link:"), shareUrl);
    }
  } catch {
    showError(t("shareEncodeError", "Could not encode share link in this browser."));
  }
}

// ---------- Unified IndexedDB (cf_songlengths_db v2) & Songlengths.md5 ----------
const CF_DB_NAME = "cf_songlengths_db";
const CF_DB_VERSION = 2;

function openSonglengthsDb() {
  if (songlengthsDbPromise) return songlengthsDbPromise;
  if (typeof indexedDB === "undefined") return Promise.resolve(null);
  songlengthsDbPromise = new Promise((resolve) => {
    try {
      const req = indexedDB.open(CF_DB_NAME, CF_DB_VERSION);
      req.onupgradeneeded = () => {
        const db = req.result;
        if (!db.objectStoreNames.contains("entries")) db.createObjectStore("entries");
        if (!db.objectStoreNames.contains("meta")) db.createObjectStore("meta");
        if (!db.objectStoreNames.contains("handles")) db.createObjectStore("handles");
        if (!db.objectStoreNames.contains("lru")) db.createObjectStore("lru");
        if (!db.objectStoreNames.contains("playlists")) db.createObjectStore("playlists");
        try {
          req.transaction.objectStore("meta").put(
            { version: CF_DB_VERSION, updatedAt: Date.now() },
            "schema"
          );
        } catch { /* ignore */ }
      };
      req.onblocked = () => {
        console.warn("IndexedDB upgrade blocked by another tab; continuing without persistence.");
        resolve(null);
      };
      req.onsuccess = () => {
        const db = req.result;
        db.onversionchange = () => {
          try { db.close(); } catch { /* ignore */ }
          songlengthsDbPromise = null;
        };
        resolve(db);
      };
      req.onerror = () => resolve(null);
    } catch {
      resolve(null);
    }
  });
  return songlengthsDbPromise;
}

function parseSonglengthTime(tok) {
  const m = /^(\d+):(\d{1,2})(?:\.(\d+))?(?:\([A-Za-z]+\))?$/.exec(tok);
  if (!m) return 0;
  const mins = Number(m[1]);
  const secs = Number(m[2]);
  const frac = m[3] ? Number(`0.${m[3]}`) : 0;
  return mins * 60 + secs + frac;
}

function parseSonglengthsText(text) {
  const parsed = new Map();
  for (const rawLine of text.split(/\r?\n/)) {
    const line = rawLine.trim();
    if (!line || line.startsWith(";") || line.startsWith("[")) continue;
    const eq = line.indexOf("=");
    if (eq !== 32) continue;
    const md5 = line.slice(0, 32).toLowerCase();
    if (!/^[0-9a-f]{32}$/.test(md5)) continue;
    const times = line.slice(eq + 1).trim().split(/\s+/).map(parseSonglengthTime);
    if (times.some((s) => s > 0)) {
      parsed.set(md5, times);
    }
  }
  return parsed;
}

async function importSonglengthsMd5(file) {
  if (file.size > MAX_MD5_BYTES) {
    throw new Error(`“${file.name}” exceeds maximum supported Songlengths.md5 size (${Math.round(MAX_MD5_BYTES / (1024 * 1024))} MB).`);
  }
  const text = await file.text();
  const parsed = parseSonglengthsText(text);
  for (const [md5, times] of parsed) {
    songlengthsMap.set(md5, times);
  }
  const db = await openSonglengthsDb();
  if (db && parsed.size > 0) {
    try {
      const tx = db.transaction("entries", "readwrite");
      const store = tx.objectStore("entries");
      store.put(text, "__raw_md5__");
    } catch { /* ignore quota */ }
  }
  if (currentMeta?.isSid && currentMeta.md5) {
    const hit = lookupSonglength(currentMeta.md5, currentMeta.subtuneIndex || 0);
    if (hit > 0) applySidDuration(hit);
  }
  setStatus("ok", t("loadedSonglengths", "Loaded Songlengths.md5 ({0} entries)", parsed.size.toLocaleString()));
  trackOnce("/player/event/songlengths_loaded");
}

function lookupSonglength(md5, subtuneIdx) {
  if (!md5) return 0;
  const arr = songlengthsMap.get(md5.toLowerCase());
  if (!arr || !arr.length) return 0;
  return arr[subtuneIdx | 0] || 0;
}

function loadSidStructCache() {
  try {
    const raw = localStorage.getItem(SID_STRUCT_CACHE_KEY);
    return raw ? JSON.parse(raw) : {};
  } catch {
    return {};
  }
}

function saveSidStructCache(cache) {
  try {
    const keys = Object.keys(cache);
    if (keys.length > SID_STRUCT_CACHE_MAX) {
      for (const k of keys.slice(0, keys.length - SID_STRUCT_CACHE_MAX)) delete cache[k];
    }
    localStorage.setItem(SID_STRUCT_CACHE_KEY, JSON.stringify(cache));
  } catch { /* ignore quota */ }
}

function applySidStructureResult(res, runLoudnessAfter) {
  if (!currentMeta?.isSid) return;
  if (res && res.kind === "loop" && res.loopEndSec > res.loopStartSec + 1.0) {
    songLoopStartSec = res.loopStartSec;
    songLoopEndSec = res.loopEndSec;
  } else {
    songLoopStartSec = 0;
    songLoopEndSec = 0;
  }
  if (
    res
    && songDurationSource !== "md5"
    && (res.kind === "silence" || res.kind === "loop")
    && Number.isFinite(res.durationSec)
    && res.durationSec > 0
  ) {
    songDurationSource = "detected";
    currentMeta.durationSec = res.durationSec;
    if (loopEndSec > res.durationSec) {
      loopEndSec = 0;
    }
    workletNode?.port.postMessage({ type: "durationSec", sec: res.durationSec });
  }
  updateTimingUi();
  if (runLoudnessAfter) requestLoudnessScan(true);
}

function requestSidStructureScan(runLoudnessAfter = false) {
  if (!currentMeta?.isSid || !currentSngBytes) return;
  const sub = currentMeta.subtuneIndex || 0;
  const md5 = currentMeta.md5 || "";
  const key = md5 ? `${md5}:${sub}:${isNtsc ? 1 : 0}` : "";
  const jobId = ++sidStructJobSeq;
  if (key) {
    const cached = loadSidStructCache()[key];
    if (cached && (cached.kind === "silence" || cached.kind === "loop")) {
      applySidStructureResult(cached, runLoudnessAfter);
      return;
    }
  }
  ensureNormWorker();
  if (!normWorker) {
    if (runLoudnessAfter) requestLoudnessScan(true);
    return;
  }
  sidStructPendingResolvers.set(jobId, (res) => {
    if (res && key && (res.kind === "silence" || res.kind === "loop")) {
      const cache = loadSidStructCache();
      cache[key] = {
        kind: res.kind,
        durationSec: res.durationSec,
        loopStartSec: res.loopStartSec,
        loopEndSec: res.loopEndSec
      };
      saveSidStructCache(cache);
    }
    if (jobId !== sidStructJobSeq || !currentMeta?.isSid) return;
    applySidStructureResult(res, runLoudnessAfter);
  });
  const bytesCopy = currentSngBytes.slice(0);
  normWorker.postMessage(
    {
      type: "structure",
      jobId,
      bytes: bytesCopy,
      subtune: sub,
      ntscOverride: isNtsc ? 1 : 0,
      maxScanSec: 360
    },
    [bytesCopy.buffer]
  );
}

function applySidDuration(sec) {
  if (!currentMeta?.isSid || !(sec > 0)) return;
  songDurationSource = "md5";
  currentMeta.durationSec = sec;
  workletNode?.port.postMessage({ type: "durationSec", sec });
  updateTimingUi();
  requestLoudnessScan();
}

async function restoreSonglengthsFromDb() {
  const db = await openSonglengthsDb();
  if (!db) return;
  await new Promise((resolve) => {
    try {
      const req = db.transaction("entries", "readonly").objectStore("entries").get("__raw_md5__");
      req.onsuccess = () => {
        try {
          const text = req.result;
          if (typeof text === "string" && text.length) {
            for (const [md5, times] of parseSonglengthsText(text)) {
              songlengthsMap.set(md5, times);
            }
            if (currentMeta?.isSid && currentMeta.md5) {
              const hit = lookupSonglength(currentMeta.md5, currentMeta.subtuneIndex || 0);
              if (hit > 0) applySidDuration(hit);
            }
          }
        } finally {
          resolve();
        }
      };
      req.onerror = () => resolve();
    } catch {
      resolve();
    }
  });
}

// ---------- worklet messages ----------
function applyPlayingUi() {
  el.btnPlayIcon.innerHTML = `<use href="#i-${playing ? "pause" : "play"}"/>`;
  el.btnPlay.title = playing ? "Pause (Space)" : "Play (Space)";
  el.tpDot.classList.toggle("live", playing);
  if (playing) {
    analyserTail = 30;
    ensureFrame();
  } else {
    el.tmSyncLamp.classList.remove("bar", "beat");
  }
  if (currentMeta && el.engine.dataset.state !== "error") setStatus(playing ? "ok" : "idle", playing ? t("statusPlaying", "Playing") : t("statusPaused", "Paused"));
  syncMediaSessionPlayback();
  syncWakeLock();
}

function handleWorkletMessage(msg) {
  switch (msg.type) {
    case "ready":
      sampleRate = msg.sampleRate;
      scopeView = msg.scopeView;
      scopeLen = msg.scopeLen;
      break;
    case "loaded": {
      if (msg.loadId) {
        if (!pendingLoad || msg.loadId !== pendingLoad.loadId) return;
        currentSngBytes = pendingLoad.bytes;
        currentDemoId = pendingLoad.demoId;
        currentSourceUrl = pendingLoad.url;
        currentHvscPath = pendingLoad.hvscPath;
        if (pendingLoad.playlist !== null) {
          playlist = pendingLoad.playlist;
          playlistIdx = pendingLoad.playlistIdx;
        }
        const evName = msg.meta?.isSid ? "/player/event/sid_loaded_local" : "/player/event/sng_loaded_local";
        trackEvent(pendingLoad.isLocalUpload ? evName : "/player/event/demo_played");
        pendingLoad = null;
      }
      const firstLoad = !currentMeta;
      currentMeta = msg.meta;
      rowSecs = msg.rowSecs;
      sidRollEvents = [];
      sidLastRollSec = -1;
      sidFrameCount = 0;
      sidEffectiveHz = msg.meta.effectiveHz || 0;
      loopStartSec = 0;
      loopEndSec = 0;
      songLoopStartSec = 0;
      songLoopEndSec = 0;
      songDurationSource = "fallback";
      sidStructJobSeq++;
      ntscUserOverride = false;
      if (Array.isArray(msg.meta.chipModels6581)) {
        for (let c = 0; c < 3; c++) {
          chipIs6581[c] = Boolean(msg.meta.chipModels6581[c]);
        }
      } else {
        chipIs6581.fill(false);
      }
      let sidHasMd5Duration = false;
      if (msg.meta.isSid) {
        const matched = lookupSonglength(msg.meta.md5, msg.meta.subtuneIndex || 0);
        if (matched > 0) {
          sidHasMd5Duration = true;
          songDurationSource = "md5";
          currentMeta.durationSec = matched;
          workletNode?.port.postMessage({ type: "durationSec", sec: matched });
        }
        el.modePill.textContent = `${(msg.meta.format || "psid").toUpperCase()} v${msg.meta.formatVersion || 2}`;
        el.selMs.value = "-1";
        el.selMs.disabled = true;
        el.selMs.title = t("sidSpeedAutoTip", "Timing comes from C64 6510 CIA/VIC code");
      } else {
        el.modePill.textContent = "GT2 .sng";
        el.selMs.value = "-1";
        el.selMs.disabled = false;
        el.selMs.title = t("speedTip", "Playback speed");
      }
      setRollData(msg.rollData);
      songEnded = false;
      playing = msg.playing;
      loopA = msg.meta.loopRow || 0;
      loopB = msg.meta.totalRows || 0;
      isNtsc = Boolean(msg.meta.isNtsc);
      mutedVoices.clear();
      soloVoice = -1;
      cancelRollScrub();
      resetTimeline(0);
      el.btnPal.classList.toggle("active", !isNtsc);
      el.btnPal.setAttribute("aria-pressed", String(!isNtsc));
      el.btnNtsc.classList.toggle("active", isNtsc);
      el.btnNtsc.setAttribute("aria-pressed", String(isNtsc));
      const title = msg.meta.title || (msg.meta.isSid ? "Imported SID" : "Imported SNG");
      setText(el.songPillTitle, title);
      el.songPillTitle.parentElement.title = title;
      setDot(el.tmTitle, title);
      setDot(el.tmAuthor, msg.meta.author || "—");
      setDot(el.tmCopy, msg.meta.copyright || "—");
      document.title = `${title} — ChipForge ${msg.meta.isSid ? ".sid" : ".sng"} Player`;
      updateSyncDisplay(0);
      updateTempoDisplay();
      el.selSubtune.innerHTML = "";
      for (let i = 0; i < msg.meta.subtuneCount; i++) {
        const opt = document.createElement("option");
        opt.value = String(i);
        opt.textContent = `${i + 1} / ${msg.meta.subtuneCount}`;
        if (i === msg.meta.subtuneIndex) opt.selected = true;
        el.selSubtune.append(opt);
      }
      el.selSubtune.disabled = msg.meta.subtuneCount <= 1;
      const isMultiSid = (msg.meta.numSids || 1) >= 2;
      el.selStereo.disabled = !isMultiSid;
      el.selStereo.value = isMultiSid ? String(savedStereoMode) : "0";
      el.selStereo.title = isMultiSid
        ? t("stereoTip", "Stereo panning across multiple SID chips")
        : t("stereoMonoTip", "1-SID songs always play centered (Mono)");
      if (msg.meta.isSid && !sidHasMd5Duration) {
        requestSidStructureScan(true);
      } else {
        requestLoudnessScan(true);
        if (msg.meta.isSid) requestSidStructureScan(false);
      }
      el.btnRestart.disabled = false;
      el.btnStop.disabled = false;
      el.btnShare.hidden = false;
      if (el.btnStil) el.btnStil.hidden = !currentHvscPath;
      closeStilModal();
      el.emptyState.hidden = true;
      el.live.hidden = false;
      el.appShell.dataset.loaded = "true";
      syncPlaylistUi();
      rebuildStage(msg.meta.numSids);
      resetSongDspMetrics();
      trackEvent(`/player/event/song_profile/${msg.meta.numSids || 1}sid_${speedSlug()}`);
      updateTimingUi();
      showError("");
      syncMediaSessionMeta();
      applyPlayingUi();
      ensureFrame();
      if (firstLoad) requestAnimationFrame(rebuildTicks);
      break;
    }
    case "timing":
      rowSecs = msg.rowSecs;
      setRollData(msg.rollData);
      updateTimingUi();
      updateHwSummary();
      updateTempoDisplay();
      needsRedraw = true;
      rollDirty = true;
      analyserTail = Math.max(analyserTail, 2);
      ensureFrame();
      break;
    case "state":
      if (msg.seq >= discardBeforeSeq) {
        if (msg.ended || !msg.playing) {
          while (telemetryQueue.length) recycleTelemetry(telemetryQueue.shift());
        }
        syncTransportState(msg);
        updateSyncDisplay(msg.row);
        ensureFrame();
      }
      break;
    case "telemetry":
      if (msg.seq < discardBeforeSeq) {
        recycleTelemetry(msg);
      } else {
        while (telemetryQueue.length >= 6) recycleTelemetry(telemetryQueue.shift());
        telemetryQueue.push(msg);
        ensureFrame();
      }
      break;
    case "error":
      if (msg.loadId) {
        if (pendingLoad && msg.loadId !== pendingLoad.loadId) return;
        pendingLoad = null;
      } else if (playing) {
        playing = false;
        applyPlayingUi();
      }
      trackEvent("/player/event/load_error");
      showError(msg.message);
      break;
  }
}

function cleanupBridgeAudio() {
  if (bridgeAudio) {
    try { bridgeAudio.pause(); bridgeAudio.removeAttribute("src"); bridgeAudio.load(); } catch { /* ignore */ }
    bridgeAudio = null;
  }
  if (bridgeAudioUrl) {
    URL.revokeObjectURL(bridgeAudioUrl);
    bridgeAudioUrl = null;
  }
}

async function tryResumeAudioCtx(timeoutMs = 250) {
  if (!audioCtx) return false;
  if (audioCtx.state === "running") return true;
  if (navigator.userActivation && !navigator.userActivation.isActive) {
    audioCtx.resume().catch(() => {});
    return false;
  }
  let timer = 0;
  try {
    return await Promise.race([
      audioCtx.resume().then(() => audioCtx?.state === "running").catch(() => false),
      new Promise((resolve) => { timer = setTimeout(() => resolve(audioCtx?.state === "running"), timeoutMs); })
    ]);
  } catch {
    return false;
  } finally {
    clearTimeout(timer);
  }
}

async function ensureAudioReady() {
  if (initPromise) return initPromise;
  initPromise = (async () => {
    setStatus("busy", t("statusLoadingWasm", "Loading reSID-fp WASM…"));
    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    audioCtx = new AudioCtx();
    // Kick off resume synchronously inside the user gesture for iOS Safari before any await.
    if (audioCtx.state === "suspended" || audioCtx.state === "interrupted") {
      audioCtx.resume().catch(() => {});
    }
    audioCtx.onstatechange = () => {
      if (!audioCtx) return;
      if ((audioCtx.state === "interrupted" || audioCtx.state === "suspended") && playing) {
        playing = false;
        workletNode?.port.postMessage({ type: "play", value: false, seq: ++controlSeq });
        applyPlayingUi();
      }
    };
    // Unlock a 10 s silent <audio> anchor synchronously inside the user gesture so Android/OS Chrome
    // exposes MediaSession controls while reSID-fp outputs directly to audioCtx.destination (no wobble).
    if ("mediaSession" in navigator && !bridgeAudio) {
      bridgeAudioUrl = makeSilentWavUrl();
      bridgeAudio = document.createElement("audio");
      bridgeAudio.src = bridgeAudioUrl;
      bridgeAudio.loop = true;
      bridgeAudio.setAttribute("playsinline", "");
      bridgeAudio.play().catch(() => {});
    }
    await audioCtx.audioWorklet.addModule("./worklet.js");
    workletNode = new AudioWorkletNode(audioCtx, "chipforge-sng-processor", {
      numberOfInputs: 0,
      numberOfOutputs: 1,
      outputChannelCount: [2]
    });
    let rejectReady = null;
    workletNode.onprocessorerror = () => {
      if (rejectReady) {
        const rej = rejectReady;
        rejectReady = null;
        rej(new Error("AudioWorklet processor crashed during initialization."));
        return;
      }
      playing = false;
      applyPlayingUi();
      trackEvent("/player/event/engine_error");
      showError(t("workletCrashed", "AudioWorklet processor crashed — reload the page or open another song."));
    };
    analyser = audioCtx.createAnalyser();
    analyser.fftSize = 4096;
    analyser.smoothingTimeConstant = 0.55;
    anaTime = new Float32Array(analyser.fftSize);
    anaFreq = new Float32Array(analyser.frequencyBinCount);
    const readyPromise = new Promise((resolve, reject) => {
      rejectReady = reject;
      workletNode.port.onmessage = (ev) => {
        if (ev.data?.type === "ready") { rejectReady = null; resolve(); }
        if (ev.data?.type === "error") { rejectReady = null; reject(new Error(ev.data.message)); }
        handleWorkletMessage(ev.data);
      };
    });
    normGainNode = audioCtx.createGain();
    normGainNode.gain.value = normEnabled ? Math.pow(10, normGainDb / 20) : 1.0;
    gainNode = audioCtx.createGain();
    gainNode.gain.value = masterMuted ? 0 : masterVolume;
    workletNode.connect(normGainNode);
    normGainNode.connect(gainNode);
    gainNode.connect(audioCtx.destination);
    workletNode.connect(analyser);
    if (!wasmBytes) {
      const resp = await fetch(WASM_URL, { cache: "no-cache" });
      if (!resp.ok) throw new Error(`Failed to fetch WASM (${resp.status})`);
      wasmBytes = await resp.arrayBuffer();
    }
    workletNode.port.postMessage({ type: "init", wasmBytes: wasmBytes.slice(0) });
    await readyPromise;
    if (normEnabled && currentSngBytes) requestLoudnessScan();
    workletNode.port.onmessage = (ev) => handleWorkletMessage(ev.data);
    // Sync any hardware settings toggled by the user before the first song load.
    if (ntscUserOverride) {
      workletNode.port.postMessage({ type: "ntsc", isNtsc });
    }
    if (el.selMs.value !== "-1") {
      workletNode.port.postMessage({ type: "multispeed", ms: Number(el.selMs.value) });
    }
    workletNode.port.postMessage({ type: "stereo", mode: savedStereoMode });
    for (let c = 0; c < chipIs6581.length; c++) {
      if (chipIs6581[c]) workletNode.port.postMessage({ type: "chipModel", chipIdx: c, is6581: true });
    }
    setStatus("idle", t("statusEngineReady", "Engine ready"));
  })();
  try {
    await initPromise;
  } catch (err) {
    initPromise = null;
    try { workletNode?.disconnect(); } catch { /* ignore */ }
    try { normGainNode?.disconnect(); } catch { /* ignore */ }
    try { gainNode?.disconnect(); } catch { /* ignore */ }
    try { await audioCtx?.close(); } catch { /* ignore */ }
    audioCtx = null;
    workletNode = null;
    normGainNode = null;
    gainNode = null;
    analyser = null;
    anaTime = null;
    anaFreq = null;
    cleanupBridgeAudio();
    trackEvent("/player/event/engine_error");
    showError(String(err));
    throw err;
  }
}

async function loadSngBuffer(arrayBuffer, autoPlay, isLocalUpload, source = {}) {
  if (!arrayBuffer || arrayBuffer.byteLength > MAX_SNG_BYTES) {
    showError(t("fileTooLarge", "File exceeds maximum supported song size ({0} MB).", Math.round(MAX_SNG_BYTES / (1024 * 1024))));
    return;
  }
  await ensureAudioReady();
  let wantPlay = autoPlay;
  if (wantPlay && audioCtx.state !== "running") {
    const resumed = await tryResumeAudioCtx();
    if (!resumed) wantPlay = false;
  }
  const loadId = nextLoadId++;
  const seq = ++controlSeq;
  discardBeforeSeq = seq;
  pendingLoad = {
    loadId,
    bytes: new Uint8Array(arrayBuffer.slice(0)),
    demoId: source.demoId || null,
    url: source.url || null,
    hvscPath: source.hvscPath || null,
    playlist: source.playlist ?? null,
    playlistIdx: source.playlistIdx ?? -1,
    isLocalUpload
  };
  const isSid = isSidBytes(pendingLoad.bytes);
  if (normEnabled && wantPlay && !isSid) {
    const { key } = buildNormCacheKey(pendingLoad.bytes, 0, 180);
    const cached = loadNormCache()[key];
    if (cached && Number.isFinite(cached.gainDb)) {
      normLastReport = cached;
      normGainDb = cached.gainDb;
      applyNormGain(true);
    } else {
      setStatus("busy", t("statusNormalizing", "Normalizing…"));
      const timeout = new Promise((resolve) => setTimeout(() => resolve(null), 4000));
      const res = await Promise.race([scanLoudnessForBytes(pendingLoad.bytes, 0, true, 180), timeout]);
      if (!pendingLoad || pendingLoad.loadId !== loadId) return;
      if (res && Number.isFinite(res.gainDb)) {
        normLastReport = res;
        normGainDb = res.gainDb;
        applyNormGain(true);
      }
    }
  }
  setStatus("busy", t("statusLoadingSong", "Loading song…"));
  workletNode.port.postMessage({ type: "load", loadId, seq, bytes: arrayBuffer, subtune: -1, autoPlay: wantPlay });
}

async function playPlaylistIndex(idx, autoPlay = true, nextPlaylist = null) {
  const list = nextPlaylist || playlist;
  if (idx < 0 || idx >= list.length) return;
  const item = list[idx];
  try {
    if (item.demoId) {
      await ensureAudioReady();
      setStatus("busy", t("statusLoadingItem", "Loading {0}…", item.name));
      const resp = await fetch(item.url);
      if (!resp.ok) throw new Error(`Demo track not found (${resp.status})`);
      const buf = await readResponseWithLimit(resp, MAX_SNG_BYTES);
      await loadSngBuffer(buf, autoPlay, false, { demoId: item.demoId, playlist: list, playlistIdx: idx });
    } else if (item.hvscPath) {
      await playHvscByPath(item.hvscPath, autoPlay, { playlist: list, playlistIdx: idx });
    } else if (item.url) {
      await loadRemoteUrl(item.url, autoPlay, { playlist: list, playlistIdx: idx });
    } else if (item.bytes) {
      await loadSngBuffer(item.bytes.slice(0).buffer, autoPlay, true, { playlist: list, playlistIdx: idx });
    } else if (item.lazyFile) {
      const file = await item.lazyFile();
      if (!file) throw new Error(`Could not read local file: ${item.name}`);
      if (file.size > MAX_SNG_BYTES) {
        throw new Error(`“${file.name}” exceeds maximum supported file size (${Math.round(MAX_SNG_BYTES / (1024 * 1024))} MB).`);
      }
      await loadSngBuffer(await file.arrayBuffer(), autoPlay, true, {
        hvscPath: item.localHvscPath || null,
        playlist: list,
        playlistIdx: idx
      });
    } else if (item.file) {
      if (item.file.size > MAX_SNG_BYTES) {
        throw new Error(`“${item.file.name}” exceeds maximum supported file size (${Math.round(MAX_SNG_BYTES / (1024 * 1024))} MB).`);
      }
      await loadSngBuffer(await item.file.arrayBuffer(), autoPlay, true, { playlist: list, playlistIdx: idx });
    }
  } catch (e) {
    showError(String(e));
  }
}

function makeBuiltinEntry(demo) {
  return {
    id: `builtin:${demo.id}`,
    source: "builtin",
    demoId: demo.id,
    relPath: demo.url,
    dir: "",
    fileName: demo.name,
    displayName: demo.name,
    composer: "ChipForge Studio",
    category: "OTHER",
    ext: "sng",
    md5: "",
    totalSec: 0,
    subtuneCount: 0,
    durationsSec: null,
    isMultiSid: /2-SID|3-SID/i.test(demo.name),
    isHvscCompatible: false,
    searchKey: `${demo.name} ${demo.id} chipforge demo`.toLowerCase()
  };
}

async function loadDemo(autoPlay = true, demoId = "piano") {
  const nextPlaylist = DEMOS.map((d) => ({
    demoId: d.id,
    name: d.name,
    url: d.url,
    _entry: makeBuiltinEntry(d)
  }));
  const idx = Math.max(0, DEMOS.findIndex((d) => d.id === demoId));
  await playPlaylistIndex(idx, autoPlay, nextPlaylist);
}

// Note: URLSearchParams decodes unencoded '+' as space per application/x-www-form-urlencoded;
// links generated by shareCurrentSong() encode '+' as '%2B' and round-trip cleanly.
function normalizeHvscPath(raw) {
  if (typeof raw !== "string") return null;
  const trimmed = raw.trim();
  if (!trimmed || trimmed.startsWith("//")) return null;
  if (/[\u0000-\u001f\u007f\\?#]/.test(trimmed)) return null;
  if (/^[a-z][a-z0-9+.-]*:/i.test(trimmed) || trimmed.includes("://")) return null;
  let rel = trimmed.replace(/^\/+/, "");
  if (/^c64music\//i.test(rel)) rel = rel.slice("c64music/".length);
  if (!rel) return null;
  const segments = rel.split("/");
  if (segments.some((s) => !s || s === "." || s === "..")) return null;
  if (!/\.(sid|psid|rsid)$/i.test(segments[segments.length - 1])) return null;
  const encodedPath = segments.map((s) => encodeURIComponent(s)).join("/");
  return { relPath: segments.join("/"), encodedPath };
}

async function loadRemoteUrl(rawUrl, autoPlay = true, opts = {}) {
  try {
    const parsed = new URL(rawUrl, location.href);
    const sameOriginHttp = parsed.protocol === "http:" && location.protocol === "http:" && parsed.origin === location.origin;
    if (parsed.protocol !== "https:" && !sameOriginHttp) {
      showError(t("externalInvalidScheme", "Only HTTPS or same-origin HTTP song URLs are allowed."));
      return;
    }
    const hvscMirror = opts.hvscMirror || null;
    const isAllowlistedHvsc = Boolean(hvscMirror && isAllowedHvscMirrorUrl(parsed.href, hvscMirror));
    const skipConfirm = opts.confirmExternal === false && isAllowlistedHvsc;
    if (parsed.origin !== location.origin && !skipConfirm) {
      const ok = window.confirm(t("externalConfirm", "Load external song file from {0}?\n\n{1}", parsed.hostname, parsed.href));
      if (!ok) {
        setStatus("idle", t("externalCancelled", "External song load cancelled"));
        return;
      }
    }
    await ensureAudioReady();
    setStatus("busy", isAllowlistedHvsc ? t("hvscFetching", "Fetching HVSC song…") : t("fetchingRemote", "Fetching remote song…"));
    const fetchOpts = { referrerPolicy: "no-referrer" };
    if (typeof AbortSignal !== "undefined" && AbortSignal.timeout) {
      fetchOpts.signal = AbortSignal.timeout(REMOTE_FETCH_TIMEOUT_MS);
    }
    const resp = await fetch(parsed.href, fetchOpts);
    if (!resp.ok) throw new Error(`Could not fetch song (${resp.status})`);
    if (isAllowlistedHvsc && resp.url && !isAllowedHvscMirrorUrl(resp.url, hvscMirror)) {
      throw new Error(t("hvscRedirectBlocked", "Blocked unexpected redirect outside the HVSC mirror."));
    }
    const buf = await readResponseWithLimit(resp, MAX_SNG_BYTES);
    const hvscPath = isAllowlistedHvsc && opts.hvscPath ? opts.hvscPath : null;
    await loadSngBuffer(buf, autoPlay, false, {
      url: parsed.href,
      hvscPath,
      playlist: opts.playlist ?? [],
      playlistIdx: opts.playlistIdx ?? -1
    });
  } catch (e) {
    showError(String(e));
  }
}

async function inflateRawBounded(bytes, maxBytes) {
  if (typeof DecompressionStream === "undefined") {
    throw new Error("This browser lacks DecompressionStream('deflate-raw') for ZIP extraction.");
  }
  const ds = new DecompressionStream("deflate-raw");
  const writer = ds.writable.getWriter();
  const writeDone = writer.write(bytes).then(() => writer.close()).catch(() => {});
  const reader = ds.readable.getReader();
  const chunks = [];
  let total = 0;
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      total += value.byteLength;
      if (total > maxBytes) {
        await reader.cancel().catch(() => {});
        throw new Error("ZIP entry exceeds maximum allowed uncompressed size.");
      }
      chunks.push(value);
    }
    await writeDone;
  } catch (err) {
    writer.abort().catch(() => {});
    throw err;
  }
  const out = new Uint8Array(total);
  let off = 0;
  for (const ch of chunks) {
    out.set(ch, off);
    off += ch.byteLength;
  }
  return out;
}

async function extractZipFiles(zipFile) {
  if (zipFile.size > MAX_ZIP_BYTES) {
    throw new Error(`“${zipFile.name}” exceeds maximum supported .zip size (${Math.round(MAX_ZIP_BYTES / (1024 * 1024))} MB).`);
  }
  const buf = await zipFile.arrayBuffer();
  const view = new DataView(buf);
  const bytes = new Uint8Array(buf);
  const len = bytes.length;
  if (len < 22) throw new Error(`“${zipFile.name}” is not a valid ZIP archive.`);

  let eocd = -1;
  const minPos = Math.max(0, len - 65557);
  for (let i = len - 22; i >= minPos; i--) {
    if (view.getUint32(i, true) === 0x06054b50 && i + 22 + view.getUint16(i + 20, true) === len) {
      eocd = i;
      break;
    }
  }
  if (eocd < 0) throw new Error(`“${zipFile.name}” is missing a ZIP central directory.`);

  const totalEntries = view.getUint16(eocd + 10, true);
  const cdOffset = view.getUint32(eocd + 16, true);
  const cdSize = view.getUint32(eocd + 12, true);
  if (totalEntries === 0xFFFF || cdOffset === 0xFFFFFFFF || cdSize === 0xFFFFFFFF) {
    throw new Error(`“${zipFile.name}” uses unsupported ZIP64 extensions.`);
  }
  if (cdOffset + cdSize > len) throw new Error(`“${zipFile.name}” has a truncated ZIP central directory.`);

  const utf8 = new TextDecoder("utf-8", { fatal: false });
  const extracted = [];
  let totalExtracted = 0;
  let pos = cdOffset;
  for (let i = 0; i < totalEntries && pos + 46 <= len && extracted.length < MAX_ZIP_ENTRIES; i++) {
    if (view.getUint32(pos, true) !== 0x02014b50) break;
    const encrypted = (view.getUint16(pos + 8, true) & 1) !== 0;
    const method = view.getUint16(pos + 10, true);
    const compSize = view.getUint32(pos + 20, true);
    const uncompSize = view.getUint32(pos + 24, true);
    const nameLen = view.getUint16(pos + 28, true);
    const extraLen = view.getUint16(pos + 30, true);
    const commentLen = view.getUint16(pos + 32, true);
    const localOff = view.getUint32(pos + 42, true);
    const nameStart = pos + 46;
    const nameEnd = nameStart + nameLen;
    pos = nameEnd + extraLen + commentLen;
    if (nameEnd > len) break;
    if (encrypted) continue;

    const fullName = utf8.decode(bytes.subarray(nameStart, nameEnd));
    if (fullName.endsWith("/") || fullName.startsWith("__MACOSX/")) continue;
    const baseName = fullName.split(/[/\\]/).pop() || fullName;
    const isMd5 = /(?:songlengths\.md5|\.md5)$/i.test(baseName);
    const isSong = /\.(sng|sid|psid|rsid)$/i.test(baseName);
    if (!isMd5 && !isSong) continue;

    const maxBytes = isMd5 ? MAX_MD5_BYTES : MAX_SNG_BYTES;
    const budget = Math.min(maxBytes, MAX_ZIP_TOTAL_EXTRACTED - totalExtracted);
    if (budget <= 0) break;
    if (uncompSize > budget || localOff + 30 > len) continue;
    if (view.getUint32(localOff, true) !== 0x04034b50) continue;
    const lNameLen = view.getUint16(localOff + 26, true);
    const lExtraLen = view.getUint16(localOff + 28, true);
    const dataStart = localOff + 30 + lNameLen + lExtraLen;
    const dataEnd = dataStart + compSize;
    if (dataEnd > len) continue;

    const slice = bytes.subarray(dataStart, dataEnd);
    let content;
    if (method === 0) {
      if (slice.byteLength > budget) continue;
      content = slice.slice();
    } else if (method === 8) {
      content = await inflateRawBounded(slice, budget);
    } else {
      continue;
    }
    totalExtracted += content.byteLength;
    extracted.push(new File([content], baseName));
  }
  return extracted;
}

async function loadFiles(fileList) {
  const inputFiles = Array.from(fileList || []).filter(Boolean);
  if (!inputFiles.length) return;
  const all = [];
  for (const f of inputFiles) {
    if (/\.zip$/i.test(f.name)) {
      try {
        const inner = await extractZipFiles(f);
        if (!inner.length) {
          showError(t("zipEmpty", "“{0}” contains no supported .sng, .sid, or Songlengths.md5 files.", f.name));
          return;
        }
        trackOnce("/player/event/zip_loaded");
        all.push(...inner);
      } catch (e) {
        showError(String(e));
        return;
      }
    } else {
      all.push(f);
    }
  }
  const md5Files = all.filter((f) => /(?:songlengths\.md5|\.md5)$/i.test(f.name));
  for (const mf of md5Files) {
    try {
      await importSonglengthsMd5(mf);
    } catch (e) {
      showError(`Could not parse ${mf.name}: ${String(e)}`);
    }
  }
  const songFiles = all.filter((f) => /\.(sng|sid|psid|rsid)$/i.test(f.name));
  if (!songFiles.length) {
    if (md5Files.length) return;
    const first = all[0];
    const rawExt = (first.name.split(".").pop() || "").toLowerCase();
    const ext = UNSUPPORTED_EXT_ALLOWLIST.has(rawExt) ? rawExt : "other";
    trackEvent(`/player/event/unsupported_ext/${ext}`);
    showError(t("unsupportedFile", "“{0}” is not a supported .sng or .sid file.", first.name));
    return;
  }
  const oversized = songFiles.find((f) => f.size > MAX_SNG_BYTES);
  if (oversized) {
    showError(`“${oversized.name}” exceeds maximum supported file size (${Math.round(MAX_SNG_BYTES / (1024 * 1024))} MB).`);
    return;
  }
  songFiles.sort((a, b) => a.name.localeCompare(b.name, undefined, { numeric: true }));
  const nextPlaylist = songFiles.map((file) => ({ name: file.name, file }));
  if (songFiles.length > 1) trackOnce("/player/event/playlist_loaded");
  await playPlaylistIndex(0, true, nextPlaylist);
}

// ---------- transport actions ----------
async function setPlaying(wantPlaying) {
  await ensureAudioReady();
  if (audioCtx.state === "suspended" || audioCtx.state === "interrupted") {
    await audioCtx.resume();
  }
  if (!currentMeta) {
    if (wantPlaying) await loadDemo(true);
    return;
  }
  if (playing === wantPlaying) {
    syncMediaSessionPlayback();
    return;
  }
  const seq = ++controlSeq;
  if (wantPlaying && songEnded) {
    songEnded = false;
    discardBeforeSeq = seq;
    resetTimeline(0);
    syncMediaSessionPosition(0, true);
  }
  playing = wantPlaying;
  workletNode.port.postMessage({ type: "play", value: playing, seq });
  lastT = outputTime();
  applyPlayingUi();
}

async function togglePlay() {
  await setPlaying(!playing);
}

function seekRow(row) {
  if (!workletNode || !currentMeta) return;
  const r = clamp(row | 0, 0, Math.max(0, currentMeta.totalRows - 1));
  const seq = ++controlSeq;
  songEnded = false;
  discardBeforeSeq = seq;
  workletNode.port.postMessage({ type: "seek", row: r, seq });
  resetTimeline(rowSecs[r] || 0);
  syncMediaSessionPosition(rowSecs[r] || 0, true);
  analyserTail = Math.max(analyserTail, 2);
  ensureFrame();
}

function seekSec(sec) {
  if (!workletNode || !currentMeta) return;
  if (!currentMeta.isSid) {
    seekRow(rowAtSec(clamp(sec, 0, durationSec())));
    return;
  }
  const t = clamp(Number(sec) || 0, 0, Math.max(0.1, durationSec()));
  const seq = ++controlSeq;
  songEnded = false;
  discardBeforeSeq = seq;
  sidRollEvents = [];
  sidLastRollSec = -1;
  workletNode.port.postMessage({ type: "seekSec", sec: t, seq });
  resetTimeline(t);
  syncMediaSessionPosition(t, true);
  analyserTail = Math.max(analyserTail, 2);
  ensureFrame();
}

function stop() {
  if (!workletNode || !currentMeta) return;
  cancelRollScrub();
  playing = false;
  songEnded = false;
  const seq = ++controlSeq;
  discardBeforeSeq = seq;
  workletNode.port.postMessage({ type: "play", value: false, seq });
  if (currentMeta.isSid) {
    sidRollEvents = [];
    sidLastRollSec = -1;
    workletNode.port.postMessage({ type: "seekSec", sec: 0, seq });
  } else {
    workletNode.port.postMessage({ type: "seek", row: 0, seq });
  }
  resetTimeline(0);
  syncMediaSessionPosition(0, true);
  applyPlayingUi();
}

function toggleLoop() {
  loopEnabled = !loopEnabled;
  updateLoopUi();
  savePrefs();
}

function setLoopA() {
  if (!currentMeta) return;
  if (currentMeta.isSid) {
    loopStartSec = clamp(smoothPlaySec, 0, Math.max(0, durationSec() - 0.5));
    if (loopEndSec > 0 && loopEndSec <= loopStartSec + 0.1) loopEndSec = durationSec();
  } else {
    loopA = currentRow;
    if (loopB <= loopA) loopB = currentMeta.totalRows || loopA + 1;
  }
  loopEnabled = true;
  trackOnce("/player/event/hw_used/loop_ab");
  updateLoopUi();
}

function setLoopB() {
  if (!currentMeta) return;
  if (currentMeta.isSid) {
    const dur = durationSec();
    loopEndSec = clamp(Math.max(loopStartSec + 0.5, smoothPlaySec), 0.5, dur);
  } else {
    const total = currentMeta.totalRows || 1;
    loopB = Math.min(total, Math.max(loopA + 1, currentRow + 1));
  }
  loopEnabled = true;
  trackOnce("/player/event/hw_used/loop_ab");
  updateLoopUi();
}

el.btnPlay.onclick = () => togglePlay().catch((e) => showError(String(e)));
el.btnRestart.onclick = () => {
  if (playlist.length > 1 && lastSec < 2.5) {
    playPlaylistIndex((playlistIdx - 1 + playlist.length) % playlist.length, true);
  } else {
    seekSec(0);
  }
};
el.btnNext.onclick = () => {
  if (playlist.length > 1) playPlaylistIndex((playlistIdx + 1) % playlist.length, true);
};
el.btnStop.onclick = stop;
el.btnShare.onclick = () => shareCurrentSong();
el.btnMute.onclick = () => {
  masterMuted = !masterMuted;
  applyMasterVolume();
};
el.volSlider.addEventListener("input", () => {
  masterVolume = clamp(Number(el.volSlider.value) / 100, 0, 1);
  if (masterVolume > 0 && masterMuted) masterMuted = false;
  applyMasterVolume();
  savePrefs();
});
el.btnDemo.onclick = () => {
  if (currentDemoId && playlist.length > 1) {
    playPlaylistIndex((playlistIdx + 1) % playlist.length, true);
  } else {
    loadDemo(true, "piano");
  }
};
el.btnEmptyDemo.onclick = () => loadDemo(true, "piano");
el.btnEmptyDemo1.onclick = () => loadDemo(true, "march");
el.btnLoop.onclick = toggleLoop;
el.btnLoopA.onclick = setLoopA;
el.btnLoopB.onclick = setLoopB;
el.btnLoopClr.onclick = () => {
  loopA = currentMeta?.loopRow || 0;
  loopB = currentMeta?.totalRows || 0;
  loopStartSec = 0;
  loopEndSec = 0;
  updateLoopUi();
};

el.seek.addEventListener("input", () => {
  seekDragging = true;
  ensureFrame();
});
el.seek.addEventListener("change", () => {
  seekDragging = false;
  seekSec(Number(el.seek.value));
});
el.seek.addEventListener("pointerup", () => { seekDragging = false; });
el.seek.addEventListener("pointercancel", () => { seekDragging = false; });

el.selSubtune.onchange = () => {
  const seq = ++controlSeq;
  discardBeforeSeq = seq;
  workletNode?.port.postMessage({ type: "subtune", subtune: Number(el.selSubtune.value), seq });
};
el.btnPal.onclick = () => {
  isNtsc = false;
  ntscUserOverride = true;
  el.btnPal.classList.add("active");
  el.btnPal.setAttribute("aria-pressed", "true");
  el.btnNtsc.classList.remove("active");
  el.btnNtsc.setAttribute("aria-pressed", "false");
  workletNode?.port.postMessage({ type: "ntsc", isNtsc: false });
  updateHwSummary();
  if (currentMeta?.isSid) requestSidStructureScan(false);
  requestLoudnessScan();
};
el.btnNtsc.onclick = () => {
  isNtsc = true;
  ntscUserOverride = true;
  el.btnNtsc.classList.add("active");
  el.btnNtsc.setAttribute("aria-pressed", "true");
  el.btnPal.classList.remove("active");
  el.btnPal.setAttribute("aria-pressed", "false");
  workletNode?.port.postMessage({ type: "ntsc", isNtsc: true });
  trackOnce("/player/event/hw_used/ntsc");
  updateHwSummary();
  if (currentMeta?.isSid) requestSidStructureScan(false);
  requestLoudnessScan();
};
el.selMs.onchange = () => {
  workletNode?.port.postMessage({ type: "multispeed", ms: Number(el.selMs.value) });
  updateHwSummary();
  requestLoudnessScan();
};
el.selStereo.onchange = () => {
  savedStereoMode = Number(el.selStereo.value);
  workletNode?.port.postMessage({ type: "stereo", mode: savedStereoMode });
  trackOnce("/player/event/hw_used/stereo");
  requestLoudnessScan();
  savePrefs();
};
el.selLang.onchange = () => {
  loadLanguage(el.selLang.value, true);
};

let library = null;

async function copyShareText(text) {
  try {
    await navigator.clipboard.writeText(text);
    setStatus("ok", t("shareCopied", "Share link copied to clipboard"));
    trackOnce("/player/event/share_link_copied");
  } catch {
    window.prompt(t("sharePrompt", "Copy shareable link:"), text);
  }
}

async function playHvscByPath(rawPath, autoPlay = true, playlistOpts = {}) {
  const normalized = normalizeHvscPath(rawPath);
  if (!normalized) {
    showError(t("hvscInvalidPath", "Invalid ?hvsc= path. Expected a relative path to a .sid, .psid, or .rsid file in C64Music."));
    return;
  }
  const nextList = playlistOpts.playlist ?? [];
  const nextIdx = playlistOpts.playlistIdx ?? -1;

  // Local-first: if a connected local folder contains this HVSC path, never hit the remote server.
  if (library) {
    const localFile = await library.tryResolveLocalHvsc(normalized.relPath);
    if (localFile && localFile.size <= MAX_SNG_BYTES) {
      try {
        setStatus("busy", `Loading local ${localFile.name}…`);
        const buf = await localFile.arrayBuffer();
        await loadSngBuffer(buf, autoPlay, true, {
          hvscPath: normalized.relPath,
          playlist: nextList,
          playlistIdx: nextIdx
        });
        return;
      } catch (e) {
        console.warn("Local HVSC read failed, falling back to online:", e);
        setStatus("busy", t("localUnreadableFallback", "Local file unreadable — trying HVSC online…"));
      }
    }
    try {
      await ensureAudioReady();
      setStatus("busy", t("hvscFetching", "Fetching HVSC song…"));
      const res = await library.readOnlineHvscBytes(normalized.relPath);
      if (res.fromCache) setStatus("busy", t("loadingCachedHvsc", "Loading cached HVSC song…"));
      await loadSngBuffer(res.buf, autoPlay, false, {
        url: res.url,
        hvscPath: res.relPath,
        playlist: nextList,
        playlistIdx: nextIdx
      });
      return;
    } catch (e) {
      showError(String(e));
      return;
    }
  }

  try {
    const mirror = await resolveHvscApi();
    await loadRemoteUrl(`${mirror.baseUrl}${normalized.encodedPath}`, autoPlay, {
      confirmExternal: false,
      hvscPath: normalized.relPath,
      hvscMirror: mirror
    });
  } catch (e) {
    showError(String(e));
  }
}

function catalogEntryToPlaylistItem(entry) {
  if (entry.source === "builtin") {
    const demo = DEMOS.find((d) => d.id === entry.demoId);
    return demo ? { demoId: demo.id, name: demo.name, url: demo.url, _entry: entry } : null;
  }
  if (entry.source === "hvsc") {
    return { hvscPath: entry.relPath, name: entry.displayName, _entry: entry };
  }
  return {
    name: entry.displayName,
    localHvscPath: entry.isHvscCompatible ? entry.relPath : null,
    lazyFile: () => library.readLocalEntryFile(entry),
    _entry: entry
  };
}

library = createLibraryController({
  demos: DEMOS,
  getDb: openSonglengthsDb,
  getQueueEntries: () => playlist.map((x) => x._entry).filter(Boolean),
  maxMd5Bytes: MAX_MD5_BYTES,
  maxSongBytes: MAX_SNG_BYTES,
  fetchTimeoutMs: REMOTE_FETCH_TIMEOUT_MS,
  normalizeHvscPath,
  resolveHvscApi,
  readCachedHvscApiInfo,
  isAllowedHvscMirrorUrl,
  t,
  readResponseWithLimit,
  onSonglengthsParsed: (md5Map) => {
    for (const [md5, times] of md5Map) {
      songlengthsMap.set(md5, times);
    }
    if (currentMeta?.isSid && currentMeta.md5) {
      const hit = lookupSonglength(currentMeta.md5, currentMeta.subtuneIndex || 0);
      if (hit > 0) applySidDuration(hit);
    }
  },
  onHvscIndexCleared: async () => {
    songlengthsMap.clear();
    await restoreSonglengthsFromDb();
  },
  onPlayEntry: async (entry, queueContext = null) => {
    if (Array.isArray(queueContext) && queueContext.length) {
      const items = queueContext.map((e) => catalogEntryToPlaylistItem(e)).filter(Boolean);
      const idx = Math.max(0, items.findIndex((it) => it._entry?.id === entry.id));
      if (!items.length) return;
      library.close();
      await playPlaylistIndex(idx, true, items);
      return;
    }
    const item = catalogEntryToPlaylistItem(entry);
    if (!item) return;
    library.close();
    await playPlaylistIndex(0, true, [item]);
  },
  onQueueEntry: async (entry) => {
    const item = catalogEntryToPlaylistItem(entry);
    if (!item) return;
    if (!currentMeta) {
      await playPlaylistIndex(0, true, [item]);
      return;
    }
    if (!playlist.length && currentHvscPath) {
      const curEntry = library.makeHvscEntry(currentHvscPath);
      const firstItem = curEntry
        ? { hvscPath: curEntry.relPath, name: curEntry.displayName, _entry: curEntry }
        : { hvscPath: currentHvscPath, name: currentMeta.title || currentHvscPath };
      playlist = [firstItem, item];
      playlistIdx = 0;
    } else if (!playlist.length && currentDemoId) {
      const curDemo = DEMOS.find((d) => d.id === currentDemoId);
      const curEntry = curDemo ? makeBuiltinEntry(curDemo) : null;
      playlist = curDemo
        ? [{ demoId: curDemo.id, name: curDemo.name, url: curDemo.url, _entry: curEntry }, item]
        : [item];
      playlistIdx = 0;
    } else if (!playlist.length && currentSourceUrl) {
      playlist = [{ hvscPath: null, url: currentSourceUrl, name: currentMeta.title || "Current song" }, item];
      playlistIdx = 0;
    } else if (!playlist.length && currentSngBytes) {
      playlist = [{ bytes: currentSngBytes.slice(0), name: currentMeta.title || "Current song" }, item];
      playlistIdx = 0;
    } else {
      if (playlistIdx < 0) playlistIdx = 0;
      playlist = [...playlist, item];
    }
    syncPlaylistUi();
    setStatus("ok", t("addedToQueue", "Added “{0}” to playlist ({1})", entry.displayName, playlist.length));
  },
  onShareHvsc: async (entry) => {
    const base = `${location.origin}${location.pathname}`;
    if (entry.source === "builtin") {
      await copyShareText(`${base}?demo=${encodeURIComponent(entry.demoId)}`);
    } else if (entry.isHvscCompatible) {
      const encoded = entry.relPath.split("/").map((s) => encodeURIComponent(s)).join("/");
      await copyShareText(`${base}?hvsc=${encoded}`);
    }
  },
  onStatus: (state, msg) => setStatus(state, msg),
  onError: (msg) => showError(msg),
  trackOnce
});

if (el.btnLibrary) el.btnLibrary.onclick = () => library.open();
if (el.btnEmptyLibrary) el.btnEmptyLibrary.onclick = () => library.open();

let stilRequestId = 0;
function closeStilModal() {
  stilRequestId++;
  if (el.stilBackdrop) el.stilBackdrop.hidden = true;
  if (el.stilModal) el.stilModal.hidden = true;
}

function renderStilResult(result) {
  if (!el.stilBody) return;
  el.stilBody.textContent = "";
  if (el.stilSource) {
    if (result.source === "local") {
      el.stilSource.textContent = "Local STIL.txt";
    } else {
      const verTag = result.version > 0 ? ` v${result.version}` : "";
      el.stilSource.textContent = `HVSC STIL${verTag}${result.cached ? " (cached)" : ""}`;
    }
  }
  if (!result.found || !result.sections?.length) {
    const empty = document.createElement("p");
    empty.className = "stil-empty";
    empty.textContent = t("stilNotFound", "No STIL entry found for this tune.");
    el.stilBody.appendChild(empty);
    return;
  }
  const activeSub = (currentMeta?.subtuneIndex || 0) + 1;
  for (const sec of result.sections) {
    const box = document.createElement("section");
    box.className = "stil-section";
    if (sec.subtune !== null && sec.subtune === activeSub) box.classList.add("active");
    if (sec.subtune !== null) {
      const hdr = document.createElement("div");
      hdr.className = "stil-subtune";
      hdr.textContent = `Subtune #${sec.subtune}`;
      box.appendChild(hdr);
    }
    for (const f of sec.fields) {
      const row = document.createElement("div");
      row.className = "stil-field";
      const k = document.createElement("span");
      k.className = "stil-key";
      k.textContent = f.key;
      const v = document.createElement("span");
      v.className = "stil-val";
      v.textContent = f.value;
      row.append(k, v);
      box.appendChild(row);
    }
    el.stilBody.appendChild(box);
  }
}

async function openStilModal() {
  if (!currentHvscPath || !el.stilModal || !el.stilBackdrop || !el.stilBody) return;
  const reqId = ++stilRequestId;
  const relPath = currentHvscPath;
  el.stilBackdrop.hidden = false;
  el.stilModal.hidden = false;
  if (el.stilPath) el.stilPath.textContent = `/${relPath}`;
  if (el.stilSource) el.stilSource.textContent = "";
  el.stilBody.textContent = "";
  const loading = document.createElement("p");
  loading.className = "stil-empty";
  loading.textContent = t("stilChecking", "Checking local / cached STIL.txt…");
  el.stilBody.appendChild(loading);

  try {
    let result = await library.lookupStilInfo(relPath, { allowFetch: false });
    if (reqId !== stilRequestId) return;
    if (!result) {
      loading.textContent = t("stilDownloading", "Downloading STIL.txt (~3.8 MB) from official HVSC mirror…");
      result = await library.lookupStilInfo(relPath, { allowFetch: true });
      if (reqId !== stilRequestId) return;
    }
    if (!result) {
      loading.textContent = t("stilUnavailable", "STIL.txt is currently unavailable.");
      return;
    }
    renderStilResult(result);
  } catch (e) {
    if (reqId !== stilRequestId) return;
    loading.textContent = t("stilError", "Could not load STIL.txt: {0}", e?.message || e);
  }
}

if (el.btnStil) el.btnStil.onclick = () => openStilModal();
if (el.stilClose) el.stilClose.onclick = () => closeStilModal();
if (el.stilBackdrop) el.stilBackdrop.onclick = () => closeStilModal();

const MAX_DROP_FILES = 150000;
const MAX_DROP_DEPTH = 32;
function readDirectoryEntriesBatch(reader) {
  return new Promise((resolve) => {
    reader.readEntries(
      (entries) => resolve(Array.isArray(entries) ? entries : []),
      () => resolve([])
    );
  });
}

function getEntryFile(entry) {
  return new Promise((resolve) => {
    entry.file(
      (file) => resolve(file),
      () => resolve(null)
    );
  });
}

async function extractDroppedItems(dataTransfer) {
  const items = dataTransfer?.items ? Array.from(dataTransfer.items) : [];
  const entries = items
    .map((it) => (typeof it.webkitGetAsEntry === "function" ? it.webkitGetAsEntry() : null))
    .filter(Boolean);
  const hasDirectory = entries.some((e) => e.isDirectory);
  if (!hasDirectory) {
    return { hasDirectory: false, files: Array.from(dataTransfer?.files || []), relFiles: [], rootName: "" };
  }
  const relFiles = [];
  const rootName = entries.length === 1 && entries[0].isDirectory ? entries[0].name : "Dropped folder";
  const walk = async (entry, prefix, depth) => {
    if (depth > MAX_DROP_DEPTH || relFiles.length >= MAX_DROP_FILES) return;
    if (entry.isFile) {
      const file = await getEntryFile(entry);
      if (file) {
        const relPath = prefix ? `${prefix}/${entry.name}` : entry.name;
        relFiles.push({ file, relPath });
      }
      return;
    }
    if (!entry.isDirectory) return;
    if (entry.name === ".git" || entry.name === "node_modules") return;
    const reader = entry.createReader();
    const nextPrefix = prefix ? `${prefix}/${entry.name}` : entry.name;
    while (relFiles.length < MAX_DROP_FILES) {
      const batch = await readDirectoryEntriesBatch(reader);
      if (!batch.length) break;
      for (const child of batch) {
        if (relFiles.length >= MAX_DROP_FILES) break;
        await walk(child, nextPrefix, depth + 1);
      }
    }
  };
  for (const entry of entries) {
    if (relFiles.length >= MAX_DROP_FILES) break;
    await walk(entry, "", 0);
  }
  return { hasDirectory: true, files: relFiles.map((x) => x.file), relFiles, rootName };
}

el.fileInput.onchange = () => {
  const files = el.fileInput.files ? Array.from(el.fileInput.files) : [];
  el.fileInput.value = "";
  loadFiles(files);
};

// Full-window drag & drop overlay
let dragDepth = 0;
const hasFiles = (e) => Array.from(e.dataTransfer?.types || []).includes("Files");
window.addEventListener("dragenter", (e) => {
  if (!hasFiles(e)) return;
  e.preventDefault();
  dragDepth++;
  el.dropOverlay.hidden = false;
});
window.addEventListener("dragover", (e) => {
  if (hasFiles(e)) e.preventDefault();
});
window.addEventListener("dragleave", () => {
  dragDepth = Math.max(0, dragDepth - 1);
  if (!dragDepth) el.dropOverlay.hidden = true;
});
window.addEventListener("drop", async (e) => {
  e.preventDefault();
  dragDepth = 0;
  el.dropOverlay.hidden = true;
  const dropped = await extractDroppedItems(e.dataTransfer);
  if (!dropped.hasDirectory) {
    loadFiles(dropped.files);
    return;
  }
  const hasSonglengths = dropped.relFiles.some((x) => /(?:^|\/)songlengths\.md5$/i.test(x.relPath));
  const songCount = dropped.relFiles.filter((x) => /\.(sng|sid|psid|rsid)$/i.test(x.relPath)).length;
  if (hasSonglengths || songCount > 15) {
    await library.importDroppedFiles(dropped.relFiles, dropped.rootName);
    library.open("local");
    return;
  }
  loadFiles(dropped.files);
});
window.addEventListener("blur", () => {
  seekDragging = false;
  finishRollScrub(false);
  dragDepth = 0;
  el.dropOverlay.hidden = true;
});
window.addEventListener("pagehide", cleanupBridgeAudio);

// Keyboard shortcuts (ignored while typing in form fields or interacting with focused controls)
window.addEventListener("keydown", (e) => {
  if ((e.ctrlKey || e.metaKey) && !e.altKey && (e.key === "k" || e.key === "K")) {
    e.preventDefault();
    if (library.isOpen()) library.close();
    else library.open();
    return;
  }
  if (e.key === "Escape") {
    if (el.stilModal && !el.stilModal.hidden) {
      e.preventDefault();
      closeStilModal();
      return;
    }
    if (library.isOpen()) {
      e.preventDefault();
      library.close();
      return;
    }
    if (!el.dropOverlay.hidden) {
      dragDepth = 0;
      el.dropOverlay.hidden = true;
      return;
    }
  }
  if (library.isOpen()) return;
  if (e.repeat || e.ctrlKey || e.metaKey || e.altKey) return;
  const target = e.target;
  if (target?.isContentEditable) return;
  const tag = target?.tagName;
  if (tag === "INPUT" && target.type !== "range") return;
  if (tag === "SELECT" || tag === "TEXTAREA") return;
  const k = e.key;
  if (k === " ") {
    if (
      tag === "BUTTON" ||
      tag === "A" ||
      tag === "SUMMARY" ||
      tag === "INPUT" ||
      target?.closest?.('[role="button"]')
    ) return;
    e.preventDefault();
    togglePlay().catch((err) => showError(String(err)));
  } else if (k === "Home") {
    if (tag === "INPUT" && target.type === "range") return;
    if (currentMeta) {
      e.preventDefault();
      seekSec(0);
    }
  } else if ((k === "ArrowLeft" || k === "ArrowRight") && currentMeta) {
    if (tag === "INPUT" && target.type === "range") return;
    e.preventDefault();
    const t = lastSec + (k === "ArrowLeft" ? -SEEK_STEP_SEC : SEEK_STEP_SEC);
    seekSec(clamp(t, 0, durationSec()));
  } else if (k === "l" || k === "L") {
    toggleLoop();
  } else if (k === "a" || k === "A") {
    setLoopA();
  } else if (k === "b" || k === "B") {
    setLoopB();
  } else if (k === "m" || k === "M") {
    masterMuted = !masterMuted;
    applyMasterVolume();
  } else if (/^[1-9]$/.test(k)) {
    const v = Number(k) - 1;
    if (v < voiceUi.length) toggleMute(v);
  }
});

el.mobileTabs.addEventListener("click", (e) => {
  const btn = e.target.closest(".mtab");
  if (btn?.dataset.tab) setMobileTab(btn.dataset.tab);
});
mobileMq.addEventListener("change", () => {
  applyStagePanelVisibility();
});
el.tmTempoBtn.onclick = toggleTempoDisplayMode;
el.tmTempoBtn.addEventListener("keydown", (e) => {
  if (e.key === "Enter" || e.key === " ") {
    e.preventDefault();
    toggleTempoDisplayMode();
  }
});
el.tmPeakBtn.onclick = () => {
  peakHoldDb = -120;
  el.tmClipLamp.classList.remove("on");
  setVfd(el.tmPeak, "---.-", VFD_AMBER);
};
el.tmPeakBtn.addEventListener("keydown", (e) => {
  if (e.key === "Enter" || e.key === " ") {
    e.preventDefault();
    peakHoldDb = -120;
    el.tmClipLamp.classList.remove("on");
    setVfd(el.tmPeak, "---.-", VFD_AMBER);
  }
});
el.togBus.onclick = () => { showBusPanel = !showBusPanel; applyStagePanelVisibility(); savePrefs(); };
el.togRoll.onclick = () => { showRollPanel = !showRollPanel; applyStagePanelVisibility(); savePrefs(); };
el.togRta.onclick = () => { showRtaPanel = !showRtaPanel; applyStagePanelVisibility(); savePrefs(); };
el.togRegs.onclick = () => { showRegsPanel = !showRegsPanel; applyStagePanelVisibility(); savePrefs(); };
el.togNorm.onclick = () => {
  normEnabled = !normEnabled;
  savePrefs();
  if (normEnabled) {
    trackOnce("/player/event/hw_used/norm");
    if (!normLastReport) requestLoudnessScan();
  }
  applyNormGain();
};
el.togSwap23.onclick = () => { swapSid23 = !swapSid23; applyStagePanelVisibility(); savePrefs(); };
el.volSlider.value = String(Math.round(masterVolume * 100));
applyMasterVolume();
applyStagePanelVisibility();
updateLoopUi();
applyNormGain();
loadLanguage(currentLang, false);

// Draggable A/B loop boundary handles on the timeline
function bindLoopHandle(handle, isStart) {
  let ptrId = -1;
  const applyAtX = (clientX) => {
    if (!currentMeta) return;
    const r = el.timeline.getBoundingClientRect();
    const dur = durationSec();
    if (!(dur > 0) || r.width < 10) return;
    const frac = clamp((clientX - r.left) / r.width, 0, 1);
    if (currentMeta.isSid) {
      const targetS = clamp(frac * dur, 0, dur);
      if (isStart) {
        const endS = loopEndSec > 0.1 ? loopEndSec : dur;
        loopStartSec = clamp(targetS, 0, Math.max(0, endS - 0.5));
      } else {
        loopEndSec = frac >= 0.995 ? 0 : clamp(targetS, loopStartSec + 0.5, dur);
      }
      loopEnabled = true;
      trackOnce("/player/event/hw_used/loop_ab");
      updateLoopUi();
      return;
    }
    const total = currentMeta.totalRows || 1;
    if (isStart) {
      const end = loopEndRow();
      loopA = clamp(rowAtSec(frac * dur), 0, Math.max(0, end - 1));
    } else {
      const row = frac >= 0.995 ? total : rowAtSec(frac * dur) + 1;
      loopB = clamp(row, loopA + 1, total);
    }
    loopEnabled = true;
    trackOnce("/player/event/hw_used/loop_ab");
    updateLoopUi();
  };
  handle.addEventListener("pointerdown", (e) => {
    if (!currentMeta || e.button !== 0) return;
    e.preventDefault();
    e.stopPropagation();
    ptrId = e.pointerId;
    handle.classList.add("dragging");
    try { handle.setPointerCapture(e.pointerId); } catch { /* ignore */ }
    applyAtX(e.clientX);
  });
  handle.addEventListener("pointermove", (e) => {
    if (e.pointerId !== ptrId) return;
    e.preventDefault();
    applyAtX(e.clientX);
  });
  const endDrag = (e) => {
    if (e.pointerId !== ptrId) return;
    ptrId = -1;
    handle.classList.remove("dragging");
    try { handle.releasePointerCapture(e.pointerId); } catch { /* ignore */ }
  };
  handle.addEventListener("pointerup", endDrag);
  handle.addEventListener("pointercancel", endDrag);
}
bindLoopHandle(el.tlHandleA, true);
bindLoopHandle(el.tlHandleB, false);
function cancelRollScrub() {
  if (rollSeekThrottleTimer) { clearTimeout(rollSeekThrottleTimer); rollSeekThrottleTimer = 0; }
  if (rollWheelSettleTimer) { clearTimeout(rollWheelSettleTimer); rollWheelSettleTimer = 0; }
  rollScrubSec = null;
  rollDragPtrId = -1;
  rollDragMoved = false;
  rollLastSentRow = -1;
  rollLastSentSec = -1;
  el.pianoRoll.classList.remove("scrubbing");
}

function flushRollScrubSeek(force = false) {
  if (rollScrubSec === null || !currentMeta) return;
  if (currentMeta.isSid) {
    if (force || rollLastSentSec < 0 || Math.abs(rollScrubSec - rollLastSentSec) >= 0.05) {
      rollLastSentSec = rollScrubSec;
      seekSec(rollScrubSec);
    }
    return;
  }
  const r = rowAtSec(rollScrubSec);
  if (force || r !== rollLastSentRow) {
    rollLastSentRow = r;
    seekSec(rollScrubSec);
  }
}

function finishRollScrub(commit = true) {
  if (rollSeekThrottleTimer) { clearTimeout(rollSeekThrottleTimer); rollSeekThrottleTimer = 0; }
  if (rollWheelSettleTimer) { clearTimeout(rollWheelSettleTimer); rollWheelSettleTimer = 0; }
  const hadScrub = rollScrubSec !== null;
  if (commit && hadScrub) flushRollScrubSeek(false);
  rollScrubSec = null;
  rollDragPtrId = -1;
  rollDragMoved = false;
  rollLastSentRow = -1;
  rollLastSentSec = -1;
  el.pianoRoll.classList.remove("scrubbing");
  if (hadScrub) {
    rollDirty = true;
    ensureFrame();
  }
}

function setRollScrubPreview(nextSec) {
  const dur = durationSec();
  if (!(dur > 0)) return;
  rollScrubSec = clamp(nextSec, 0, dur);
  el.seek.value = String(rollScrubSec);
  rollDirty = true;
  ensureFrame();
  if (!rollSeekThrottleTimer) {
    rollSeekThrottleTimer = setTimeout(() => {
      rollSeekThrottleTimer = 0;
      flushRollScrubSeek(false);
    }, 75);
  }
}

el.pianoRoll.addEventListener("pointerdown", (e) => {
  if (!currentMeta || e.button !== 0) return;
  if (rollWheelSettleTimer) { clearTimeout(rollWheelSettleTimer); rollWheelSettleTimer = 0; }
  rollDragPtrId = e.pointerId;
  rollDragStartX = e.clientX;
  rollDragStartSec = rollScrubSec !== null ? rollScrubSec : smoothPlaySec;
  rollDragMoved = false;
  rollLastSentRow = -1;
  rollLastSentSec = -1;
  el.pianoRoll.classList.add("scrubbing");
  try { el.pianoRoll.setPointerCapture(e.pointerId); } catch { /* ignore */ }
});
el.pianoRoll.addEventListener("pointermove", (e) => {
  if (e.pointerId !== rollDragPtrId || !currentMeta) return;
  const dx = e.clientX - rollDragStartX;
  if (!rollDragMoved && Math.abs(dx) < 4) return;
  rollDragMoved = true;
  const r = el.pianoRoll.getBoundingClientRect();
  const bodyW = Math.max(12, r.width - 6);
  setRollScrubPreview(rollDragStartSec - (dx / bodyW) * ROLL_WINDOW_SEC);
});
el.pianoRoll.addEventListener("pointerup", (e) => {
  if (e.pointerId !== rollDragPtrId) return;
  try { el.pianoRoll.releasePointerCapture(e.pointerId); } catch { /* ignore */ }
  const wasDrag = rollDragMoved;
  if (wasDrag) {
    finishRollScrub(true);
  } else {
    cancelRollScrub();
    if (!currentMeta) return;
    const r = el.pianoRoll.getBoundingClientRect();
    const frac = clamp((e.clientX - r.left - 3) / Math.max(12, r.width - 6), 0, 1);
    const targetSec = smoothPlaySec + (frac - activeRollHeadFrac()) * ROLL_WINDOW_SEC;
    seekSec(clamp(targetSec, 0, durationSec()));
  }
});
el.pianoRoll.addEventListener("pointercancel", (e) => {
  if (e.pointerId !== rollDragPtrId) return;
  finishRollScrub(rollDragMoved);
});
el.pianoRoll.addEventListener("wheel", (e) => {
  if (!currentMeta) return;
  e.preventDefault();
  const scale = e.deltaMode === 1 ? 32 : e.deltaMode === 2 ? 240 : 1;
  const rawPx = Math.abs(e.deltaX) > Math.abs(e.deltaY) ? e.deltaX : e.deltaY;
  if (rawPx === 0) return;
  const baseSec = rollScrubSec !== null ? rollScrubSec : smoothPlaySec;
  // Proportional scrubbing: 100 px mouse-wheel notch = 1.0 s; fine trackpad deltas glide smoothly.
  setRollScrubPreview(baseSec + rawPx * scale * 0.01);
  if (rollWheelSettleTimer) clearTimeout(rollWheelSettleTimer);
  rollWheelSettleTimer = setTimeout(() => {
    rollWheelSettleTimer = 0;
    finishRollScrub(true);
  }, 110);
}, { passive: false });
el.studioLink.addEventListener("click", () => trackEvent("/player/event/studio_clicked"));
el.dspReportLink.addEventListener("click", () => trackOnce("/player/event/dsp_report_clicked"));
el.feedbackTop.addEventListener("click", () => trackEvent("/player/event/feedback_clicked"));
el.feedbackFooter.addEventListener("click", () => trackEvent("/player/event/feedback_clicked"));
window.addEventListener("appinstalled", () => trackOnce("/player/event/pwa_installed"));
new ResizeObserver((entries) => {
  timelineWidth = entries[0].contentRect.width;
  rebuildTicks();
}).observe(el.timeline);

// ---------- boot ----------
document.querySelectorAll("canvas.vfd").forEach((n) => initVfd(n, n.dataset.text ?? ""));
el.tpTime._tc = new VfdLine(el.tpTime, { h: Number(el.tpTime.dataset.h || 17), segH: 13, fixedWidth: true });
el.tpTime.setAttribute("role", "img");
setTimecode("00:00.00", "00:00.00");
document.querySelectorAll("canvas.tm-dot").forEach((n) => initDot(n, "—"));
document.querySelectorAll("canvas.strip-line").forEach((n) => {
  const line = new VfdLine(n, { h: 20, pitch: 1.7 });
  if (n === el.rollHead) {
    rollHeadLine = line;
    n.setAttribute("aria-label", "PIANO ROLL");
    updateRollHead();
  } else {
    const text = n.dataset.dot || "";
    const parts = [{ k: "dot", s: text, n: 0, c: n.dataset.c === "amber" ? VFD_AMBER : VFD_CYAN }];
    if (n.dataset.ann) {
      parts.push({ k: "flex" }, ann(n.dataset.ann, true, resolveVfdColor(n.dataset.annC)));
    }
    line.set(parts);
    n.setAttribute("aria-label", n.dataset.ann ? `${text} ${n.dataset.ann}` : text);
  }
});
if ("wakeLock" in navigator) {
  el.btnWakeLock.hidden = false;
  el.btnWakeLock.classList.toggle("active", wakeLockWanted);
  el.btnWakeLock.setAttribute("aria-pressed", String(wakeLockWanted));
  el.btnWakeLock.onclick = () => {
    wakeLockWanted = !wakeLockWanted;
    el.btnWakeLock.classList.toggle("active", wakeLockWanted);
    el.btnWakeLock.setAttribute("aria-pressed", String(wakeLockWanted));
    if (wakeLockWanted) trackOnce("/player/event/hw_used/wakelock");
    syncWakeLock();
    savePrefs();
  };
  document.addEventListener("visibilitychange", () => syncWakeLock());
}
if ("launchQueue" in window) {
  window.launchQueue.setConsumer(async (launchParams) => {
    const handles = launchParams?.files;
    if (!handles?.length) return;
    try {
      const files = await Promise.all(handles.map((h) => h.getFile()));
      trackOnce("/player/event/launch_file_handler");
      await loadFiles(files);
    } catch (e) {
      showError(String(e));
    }
  });
}
(async () => {
  await restoreSonglengthsFromDb();
  await library.init({ deferLocalScan: true });
  const launchParams = new URLSearchParams(location.search);
  const hashMatch = /^#(sng|sid)=([A-Za-z0-9_-]+)$/.exec(location.hash);
  if (hashMatch) {
    try {
      if (hashMatch[2].length > MAX_HASH_B64_LEN) {
        throw new Error("Shared link exceeds maximum allowed size.");
      }
      const raw = await decompressBytes(fromBase64Url(hashMatch[2]), MAX_SNG_BYTES);
      trackOnce("/player/event/launch_hash_link");
      await loadSngBuffer(raw.buffer, true, false);
      library.startDeferredLocalScan();
      return;
    } catch (e) {
      showError(t("shareDecodeError", "Could not decode shared link: {0}", e?.message || e));
    }
  }
  const hvscParam = launchParams.get("hvsc");
  if (hvscParam) {
    trackOnce("/player/event/launch_hvsc_link");
    await playHvscByPath(hvscParam, true);
    library.startDeferredLocalScan();
    return;
  }
  const remoteUrl = launchParams.get("url");
  if (remoteUrl) {
    trackOnce("/player/event/launch_url_link");
    await loadRemoteUrl(remoteUrl, true);
    library.startDeferredLocalScan();
    return;
  }
  const demoParam = launchParams.get("demo");
  if (demoParam) {
    const id = demoParam === "march" || demoParam === "1sid" ? "march" : "piano";
    await loadDemo(true, id);
  }
  library.startDeferredLocalScan();
})();
initMediaSessionHandlers();
setStatus("idle", t("statusReadyHint", "Ready — open a .sng, .sid, or .zip, or play the demo"));
try {
  const gcCfg = JSON.parse($("goatcounter-cfg")?.textContent || "{}");
  if (gcCfg.endpoint) {
    goatCounterEndpoint = gcCfg.endpoint;
    el.metricsNote.hidden = false;
  }
} catch { /* ignore */ }
trackEvent("/player/");
if (window.matchMedia?.("(display-mode: standalone)").matches || navigator.standalone) {
  trackOnce("/player/event/launch_standalone");
}
ensureFrame();

if ("serviceWorker" in navigator) {
  navigator.serviceWorker.register("./sw.js").catch((err) => {
    console.warn("Service worker registration failed:", err);
  });
}
