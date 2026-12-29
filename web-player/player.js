// ChipForge .sng Web Player — main-thread controller, desktop-parity VFD canvases and Canvas 2D scope stage.
import { VfdLine, VFD_CYAN, VFD_AMBER } from "./vfd.js";

const REGS_PER_CHIP = 25;
const DEMO_URL = "./demos/chiptune_march.sng";
const WASM_URL = "./pkg/chipforge_sng_wasm_bg.wasm";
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
const WAVE_BITS = [["TRI", 0x10], ["SAW", 0x20], ["PLS", 0x40], ["NOI", 0x80], ["RNG", 0x04], ["SYN", 0x02], ["GAT", 0x01]];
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
function initVfd(canvas, text = "") {
  const h = Number(canvas.dataset.h || 16);
  canvas._vfd = new VfdLine(canvas, { h, segH: Math.round(h * 0.74), fixedWidth: true });
  canvas._vfdColor = canvas.dataset.c === "amber" ? VFD_AMBER : canvas.dataset.c || VFD_CYAN;
  canvas.setAttribute("role", "img");
  setVfd(canvas, text);
  return canvas;
}

function setVfd(canvas, text) {
  const w = Number(canvas.dataset.w || 0);
  let t = String(text).toUpperCase();
  if (w && t.length < w) t = t.padStart(w, " ");
  if (canvas._vfdText === t) return;
  canvas._vfdText = t;
  canvas.setAttribute("aria-label", t.trim());
  canvas._vfd.set([{ k: "seg", s: t, n: w, c: canvas._vfdColor, pad: 0 }]);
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
function initDot(canvas, text = "") {
  const cols = Number(canvas.dataset.cols || 24);
  canvas._dotCols = cols;
  canvas._dotColor = canvas.dataset.c === "amber" ? VFD_AMBER : VFD_CYAN;
  canvas._dot = new VfdLine(canvas, { h: 15, pitch: 1.3, fixedWidth: true });
  canvas.setAttribute("role", "img");
  setDot(canvas, text);
  return canvas;
}

function setDot(canvas, text) {
  const s = String(text ?? "");
  if (canvas._dotText === s) return;
  canvas._dotText = s;
  canvas.setAttribute("aria-label", s.trim());
  canvas._dot.set([{ k: "dot", s, n: canvas._dotCols, c: canvas._dotColor, pad: 0 }]);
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

// Optional GoatCounter cookieless event sender (no-op unless endpoint is configured)
function trackEvent(path) {
  try {
    const cfg = JSON.parse($("goatcounter-cfg")?.textContent || "{}");
    if (!cfg.endpoint || navigator.doNotTrack === "1") return;
    fetch(`${cfg.endpoint}?p=${encodeURIComponent(path)}&e=true`, { method: "GET", mode: "no-cors", keepalive: true }).catch(() => {});
  } catch {
    // Analytics must never interrupt playback
  }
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

/**
 * Rising-edge triggered oscilloscope trace with soft glow and smooth auto-gain.
 * `data[offset .. offset+len)` is chronological; the newest `view` samples after the trigger are shown.
 */
function drawScope(c, data, offset, len, view, color, state, muted) {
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
  if (!data || len <= 0) return;

  const v = Math.min(view, len);
  let mean = 0;
  for (let i = 0; i < len; i++) mean += data[offset + i];
  mean /= len;

  let pk = 0;
  for (let i = len - v; i < len; i++) pk = Math.max(pk, Math.abs(data[offset + i] - mean));
  state.peak = Math.max(pk, (state.peak || 0) * 0.9);
  const gain = (h * 0.42) / Math.max(state.peak, 0.05);

  // Trigger: first rising crossing through the mean after the signal dipped below a hysteresis band.
  const hyst = state.peak * 0.08;
  let start = len - v;
  let armed = false;
  for (let i = 0; i <= len - v; i++) {
    const s = data[offset + i] - mean;
    if (s < -hyst) armed = true;
    else if (armed && s >= 0) { start = i; break; }
  }

  const pts = Math.min(w, v);
  ctx.beginPath();
  for (let p = 0; p < pts; p++) {
    const idx = offset + start + Math.floor((p / (pts - 1 || 1)) * (v - 1));
    const x = (p / (pts - 1 || 1)) * w;
    const y = mid - (data[idx] - mean) * gain;
    if (p === 0) ctx.moveTo(x, y);
    else ctx.lineTo(x, y);
  }
  ctx.lineJoin = "round";
  ctx.globalAlpha = muted ? 0.08 : 0.22;
  ctx.strokeStyle = color;
  ctx.lineWidth = 4;
  ctx.stroke();
  ctx.globalAlpha = muted ? 0.35 : 1;
  ctx.lineWidth = 1.6;
  ctx.stroke();
  ctx.globalAlpha = 1;
}

// ---------- DOM refs ----------
const el = {
  songPillTitle: $("song-pill-title"),
  hwPillText: $("hw-pill-text"),
  engine: $("engine-status"),
  chipSummary: $("chip-summary"),
  voiceChips: $("voice-chips"),
  selSubtune: $("sel-subtune"),
  btnPal: $("btn-pal"),
  btnNtsc: $("btn-ntsc"),
  selMs: $("sel-ms"),
  selStereo: $("sel-stereo"),
  tmTime: $("tm-time"),
  tmBpm: $("tm-bpm"),
  tmClock: $("tm-clock"),
  tmPoly: $("tm-poly"),
  tmPeak: $("tm-peak"),
  tmPeakMeter: observeCanvas($("tm-peak-meter")),
  tmRow: $("tm-row"),
  tmDsp: $("tm-dsp"),
  tmFps: $("tm-fps"),
  tmTitle: $("tm-title"),
  tmAuthor: $("tm-author"),
  tmCopy: $("tm-copy"),
  errorBanner: $("error-banner"),
  emptyState: $("empty-state"),
  live: $("live"),
  chipRow: $("chip-row"),
  voiceGrid: $("voice-grid"),
  busGrid: $("bus-grid"),
  masterScope: observeCanvas($("master-scope")),
  masterMeter: observeCanvas($("master-meter")),
  spectrum: observeCanvas($("spectrum")),
  regs: $("regs"),
  btnRestart: $("btn-restart"),
  btnPlay: $("btn-play"),
  btnPlayIcon: $("btn-play-icon"),
  btnStop: $("btn-stop"),
  tpDot: $("tp-dot"),
  tpTime: $("tp-time"),
  timeline: $("timeline"),
  tlTicks: $("tl-ticks"),
  tlLoop: $("tl-loop"),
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
  btnDemo: $("btn-demo"),
  btnEmptyDemo: $("btn-empty-demo"),
  dropOverlay: $("drop-overlay"),
  feedbackTop: $("feedback-link-top"),
  feedbackFooter: $("feedback-link-footer"),
  metricsNote: $("metrics-note")
};

// ---------- state ----------
let audioCtx = null;
let workletNode = null;
let analyser = null;
let anaTime = null;
let anaFreq = null;
let wasmBytes = null;
let initPromise = null;
let sampleRate = 48000;
let scopeView = 768;
let scopeLen = 1152;

let currentMeta = null;
let rowSecs = new Float32Array([0, 0]);
let playing = false;
let seekDragging = false;
let loopEnabled = true;
let loopA = 0;
let loopB = 0;
let currentRow = 0;
let telemetry = null;
let needsRedraw = true;
// Telemetry is queued and shown when its audio timestamp reaches the speaker (getOutputTimestamp),
// so scopes stay in sync with what is heard even when Android renders audio in large bursts.
const telemetryQueue = [];
let lastSec = 0;
let lastT = 0;
let localToggleT = -1;
let discardBeforeT = -1;
let timelineWidth = 0;
let lastAnalyserDraw = 0;
let fpsFrames = 0;
let fpsStamp = 0;
let analyserTail = 0;
const mutedVoices = new Set();
let soloVoice = -1;
const chipIs6581 = [false, false, false];
let isNtsc = false;

let voiceUi = [];
let chipUi = [];
let busUi = [];
let regUi = [];
const masterState = { peak: 0 };
let peakHoldDb = -120;
let spectrumBands = new Float32Array(0);
let spectrumPeaks = new Float32Array(0);
let spectrumPatterns = null;

function outputTime() {
  if (!audioCtx) return 0;
  const ts = audioCtx.getOutputTimestamp ? audioCtx.getOutputTimestamp() : null;
  if (ts && ts.contextTime > 0) {
    return ts.contextTime + Math.max(0, (performance.now() - ts.performanceTime) / 1000);
  }
  return Math.max(0, audioCtx.currentTime - (audioCtx.outputLatency || audioCtx.baseLatency || 0));
}

function resetTimeline(sec) {
  telemetryQueue.length = 0;
  lastSec = sec;
  lastT = outputTime();
}

function setStatus(state, text) {
  el.engine.dataset.state = state;
  el.stState.dataset.state = state;
  setText(el.stText, text);
}

function showError(msg) {
  el.errorBanner.textContent = msg;
  el.errorBanner.hidden = !msg;
  if (msg) setStatus("error", "Error");
}

function durationSec() {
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
    ui.sBtn.classList.toggle("active", soloVoice === v);
    ui.chip.classList.toggle("on", !muted);
    ui.chip.classList.toggle("solo", soloVoice === v);
    ui.muted = muted;
  });
  workletNode?.port.postMessage({ type: "mute", mask });
  needsRedraw = true;
}

function toggleMute(v) {
  if (soloVoice >= 0) soloVoice = -1;
  if (mutedVoices.has(v)) mutedVoices.delete(v);
  else mutedVoices.add(v);
  syncMuteUi();
}

function toggleSolo(v) {
  soloVoice = soloVoice === v ? -1 : v;
  syncMuteUi();
}

function loopEndRow() {
  const total = currentMeta?.totalRows || 0;
  return loopB > loopA ? loopB : total;
}

function updateLoopUi() {
  el.btnLoop.classList.toggle("active", loopEnabled);
  el.btnLoop.setAttribute("aria-pressed", String(loopEnabled));
  const total = currentMeta?.totalRows || 0;
  const end = loopEndRow();
  const full = loopA === 0 && end === total;
  el.btnLoopA.classList.toggle("active", loopEnabled && loopA > 0);
  el.btnLoopB.classList.toggle("active", loopEnabled && end < total);
  el.loopLabel.textContent = !loopEnabled ? "LOOP OFF" : full ? "LOOP FULL" : `ROW ${loopA}–${end}`;
  const dur = durationSec();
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

function updateHwSummary() {
  const n = currentMeta?.numSids || 0;
  if (!n) return;
  const models = chipIs6581.slice(0, n).map((m) => (m ? "6581" : "8580")).join("/");
  const s = `${n}× ${models} · ${isNtsc ? "NTSC" : "PAL"} · ${speedLabel().toLowerCase()}`;
  setText(el.chipSummary, s);
  setText(el.hwPillText, s);
  setVfd(el.tmClock, `${isNtsc ? "NTSC" : "PAL"} ${speedLabel()} ${frameHz()}HZ`);
}

// ---------- dynamic UI construction ----------
function makeSeg(labels, activeIdx, onPick) {
  const seg = document.createElement("div");
  seg.className = "seg";
  const btns = labels.map((lbl, i) => {
    const b = document.createElement("button");
    b.type = "button";
    b.className = `seg-btn${i === activeIdx ? " active" : ""}`;
    b.textContent = lbl;
    b.onclick = () => {
      btns.forEach((x, j) => x.classList.toggle("active", j === i));
      onPick(i);
    };
    return b;
  });
  seg.append(...btns);
  return seg;
}

function makeBadge(text) {
  const b = document.createElement("span");
  b.className = "badge";
  b.textContent = text;
  return b;
}

const HEAD_H = 22;
const ann = (s, on, c) => ({ k: "ann", s, on, c });
const lbl = (s, c) => ({ k: "lbl", s, c });
const seg = (s, n, c) => ({ k: "seg", s, n, c });

function rebuildStage(numSids) {
  document.documentElement.style.setProperty("--chips", String(numSids));
  el.live.dataset.chips = String(numSids);
  for (const ui of voiceUi) { canvasObserver.unobserve(ui.canvas); ui.line.destroy(); }
  for (const ui of busUi) { canvasObserver.unobserve(ui.canvas); canvasObserver.unobserve(ui.meter); ui.title.destroy(); }
  for (const ui of chipUi) { canvasObserver.unobserve(ui.meter); ui.filter.destroy(); ui.fields.destroy(); }
  for (const lines of regUi) for (const l of lines) l.destroy();

  // Chip filter cards (desktop strip-header style)
  el.chipRow.innerHTML = "";
  chipUi = [];
  for (let c = 0; c < numSids; c++) {
    const card = document.createElement("div");
    card.className = "panel chip-card";
    const top = document.createElement("div");
    top.className = "chip-top";
    const title = makeVfdCanvas(4, 18, null, `SID${c + 1}`);
    const segCtl = makeSeg(["8580", "6581"], chipIs6581[c] ? 1 : 0, (i) => {
      chipIs6581[c] = i === 1;
      workletNode?.port.postMessage({ type: "chipModel", chipIdx: c, is6581: chipIs6581[c] });
      updateHwSummary();
    });
    segCtl.setAttribute("aria-label", `SID ${c + 1} chip model`);
    const addr = document.createElement("span");
    addr.className = "chip-addr";
    addr.textContent = `$${hex(CHIP_ADDR[c], 4)}`;
    const filter = makeVfdLine(20, "chip-filter", { pitch: 1.75 });
    top.append(title, segCtl, addr, filter.canvas);

    const fields = makeVfdLine(18, "chip-fields", { segH: 11 });
    const meterRow = document.createElement("div");
    meterRow.className = "chip-meter-row";
    const ml = document.createElement("span");
    ml.className = "tm-l";
    ml.textContent = "Chip bus out (post-flt)";
    const meter = observeCanvas(Object.assign(document.createElement("canvas"), { className: "meter chip-meter" }));
    meterRow.append(ml, meter);

    card.append(top, fields.canvas, meterRow);
    el.chipRow.append(card);
    chipUi.push({ filter, fields, meter });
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
    chip.title = `Voice ${v + 1} (SID ${Math.floor(v / 3) + 1}) — click: mute, Shift+click: solo`;
    chip.onclick = (e) => (e.shiftKey ? toggleSolo(v) : toggleMute(v));
    el.voiceChips.append(chip);

    const card = document.createElement("div");
    card.className = "voice-card";
    card.style.setProperty("--vc", color);
    const head = document.createElement("div");
    head.className = "voice-head strip";
    const line = makeVfdLine(HEAD_H, "voice-line", { segH: 12, pitch: 1.5 });
    const btns = document.createElement("span");
    btns.className = "v-btns";
    const mBtn = Object.assign(document.createElement("button"), { type: "button", className: "m-btn", textContent: "M", title: "Mute voice" });
    const sBtn = Object.assign(document.createElement("button"), { type: "button", className: "s-btn", textContent: "S", title: "Solo voice" });
    mBtn.onclick = () => toggleMute(v);
    sBtn.onclick = () => toggleSolo(v);
    btns.append(mBtn, sBtn);
    head.append(line.canvas, btns);
    const canvas = observeCanvas(Object.assign(document.createElement("canvas"), { className: "scope tube" }));
    card.append(head, canvas);
    el.voiceGrid.append(card);
    voiceUi.push({ card, chip, line, mBtn, sBtn, canvas, color, state: { peak: 0 }, muted: false });
  }

  // Chip bus scopes
  el.busGrid.innerHTML = "";
  busUi = [];
  for (let c = 0; c < numSids; c++) {
    const panel = document.createElement("div");
    panel.className = "panel scope-panel bus-card";
    const head = document.createElement("div");
    head.className = "panel-head strip";
    const title = makeVfdLine(20, "strip-line", { pitch: 1.7 });
    title.set([{ k: "dot", s: `SID ${c + 1} BUS`, n: 0, c: BUS_COLOR }]);
    title.canvas.setAttribute("aria-label", `SID ${c + 1} BUS`);
    const pf = makeBadge("POST-FLT");
    pf.classList.add("amber-on");
    const meter = observeCanvas(Object.assign(document.createElement("canvas"), { className: "meter" }));
    meter.style.width = "96px";
    meter.style.height = "10px";
    head.append(title.canvas, pf, meter);
    const canvas = observeCanvas(Object.assign(document.createElement("canvas"), { className: "scope tube" }));
    panel.append(head, canvas);
    el.busGrid.append(panel);
    busUi.push({ title, canvas, meter, state: { peak: 0 } });
  }

  // Register map: one composite VFD line per voice / filter block
  el.regs.innerHTML = "";
  regUi = [];
  const regH = numSids >= 3 ? 13.5 : 18;
  const regSegH = numSids >= 3 ? 8.8 : 10.5;
  for (let c = 0; c < numSids; c++) {
    const box = document.createElement("div");
    box.className = "reg-chip";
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

function renderTelemetry(t) {
  const clockHz = isNtsc ? NTSC_CLOCK_HZ : PAL_CLOCK_HZ;
  const regs = t.regs;
  const len = scopeLen;
  let gated = 0;

  for (let v = 0; v < voiceUi.length && v < t.numSids * 3; v++) {
    const ui = voiceUi[v];
    const chipIdx = Math.floor(v / 3);
    const vInChip = v % 3;
    const o = chipIdx * REGS_PER_CHIP + vInChip * 7;
    const freq = regs[o] | (regs[o + 1] << 8);
    const ctrl = regs[o + 4];
    const gate = (ctrl & 1) !== 0;
    const filtered = (regs[chipIdx * REGS_PER_CHIP + 23] & (1 << vInChip)) !== 0;
    if (gate) gated++;
    const note = noteName(freq, clockHz);
    const ins = t.insts[v];
    const name = ins ? currentMeta?.instruments?.[ins - 1] || "" : "";
    const wide = ui.line.w >= 430;
    const parts = [
      ann(`V${v + 1}`, gate, ui.color),
      { k: "gap", w: 3 },
      { k: "seg", s: note, n: 3, c: gate ? ui.color : "rgba(70, 250, 224, 0.28)" },
      lbl("INS"),
      seg(ins ? hex(ins, 2) : "--", 2, VFD_AMBER),
      { k: "dot", s: name, n: 0, c: ui.color },
      { k: "flex" },
      ann("FLT", filtered, VFD_AMBER)
    ];
    for (const [label, bit] of WAVE_BITS) {
      if (!wide && (bit === 0x04 || bit === 0x02)) continue;
      parts.push(ann(label, (ctrl & bit) !== 0, bit === 0x01 ? VFD_AMBER : ui.color));
    }
    ui.line.set(parts);
    ui.line.canvas.setAttribute("aria-label", `Voice ${v + 1} ${note} instrument ${ins} ${name}`);
    drawScope(ui.canvas, t.scopes, v * len, len, scopeView, ui.color, ui.state, ui.muted);
  }

  for (let c = 0; c < chipUi.length && c < t.numSids; c++) {
    const ui = chipUi[c];
    const o = c * REGS_PER_CHIP;
    const fc = (regs[o + 21] & 7) | (regs[o + 22] << 3);
    const resRoute = regs[o + 23];
    const modeVol = regs[o + 24];
    const label = filterLabel(modeVol, resRoute);
    const fText = label === "FILTER BYPASS" ? label : `${label} ~${fmtHz(t.cutoffHz[c])}`;
    ui.filter.set([{ k: "dot", s: fText, n: 0, c: label === "FILTER BYPASS" ? "rgba(70, 250, 224, 0.65)" : VFD_CYAN }]);
    ui.filter.canvas.setAttribute("aria-label", fText);
    const fieldParts = [
      lbl("CUT"), seg(hex(fc, 3), 3),
      lbl("RES"), seg(hex(resRoute >> 4, 1), 1),
      lbl("VOL"), seg(hex(modeVol & 15, 1), 1),
      lbl("MODE"), ann("LP", (modeVol & 0x10) !== 0), ann("BP", (modeVol & 0x20) !== 0), ann("HP", (modeVol & 0x40) !== 0)
    ];
    if (!ui.fields.w || ui.fields.w >= 370) fieldParts.push(ann("3OFF", (modeVol & 0x80) !== 0, VFD_AMBER));
    fieldParts.push(
      { k: "gap", w: 4 },
      lbl("ROUTE"), ann("V1", (resRoute & 1) !== 0), ann("V2", (resRoute & 2) !== 0), ann("V3", (resRoute & 4) !== 0)
    );
    if (!ui.fields.w || ui.fields.w >= 395) fieldParts.push(ann("EXT", (resRoute & 8) !== 0));
    ui.fields.set(fieldParts);

    // Bus level: peak of the most recent ~1/30 s of post-filter chip output.
    const recent = Math.min(len, Math.round(sampleRate / 30));
    let pk = 0;
    for (let i = len - recent; i < len; i++) pk = Math.max(pk, Math.abs(t.buses[c * len + i]));
    const db = ampToDb(pk);
    drawMeter(ui.meter, db);
    drawMeter(busUi[c].meter, db);
    drawScope(busUi[c].canvas, t.buses, c * len, len, scopeView, BUS_COLOR, busUi[c].state, false);
  }

  for (let c = 0; c < regUi.length && c < t.numSids; c++) {
    const o = c * REGS_PER_CHIP;
    for (let v = 0; v < 3; v++) {
      const r = o + v * 7;
      const ctrl = regs[r + 4];
      const color = VOICE_COLORS[(c * 3 + v) % VOICE_COLORS.length];
      const showAdsr = !regUi[c][v].w || regUi[c][v].w >= 345;
      const parts = [
        seg(`$${hex(CHIP_ADDR[c] + v * 7, 4)}`, 5),
        lbl(`V${c * 3 + v + 1}`, color),
        lbl("F"), seg(hex(regs[r] | (regs[r + 1] << 8), 4), 4),
        lbl("PW"), seg(hex(regs[r + 2] | ((regs[r + 3] & 15) << 8), 3), 3)
      ];
      if (showAdsr) {
        parts.push(lbl("AD"), seg(hex(regs[r + 5], 2), 2), lbl("SR"), seg(hex(regs[r + 6], 2), 2));
      }
      parts.push(
        { k: "flex" },
        ann("TRI", (ctrl & 0x10) !== 0, color), ann("SAW", (ctrl & 0x20) !== 0, color),
        ann("PLS", (ctrl & 0x40) !== 0, color), ann("NOI", (ctrl & 0x80) !== 0, color),
        ann("GAT", (ctrl & 0x01) !== 0, VFD_AMBER)
      );
      regUi[c][v].set(parts);
    }
    const resRoute = regs[o + 23];
    const modeVol = regs[o + 24];
    regUi[c][3].set([
      seg(`$${hex(CHIP_ADDR[c] + 21, 4)}`, 5),
      lbl("FLT"),
      lbl("CUT"), seg(hex((regs[o + 21] & 7) | (regs[o + 22] << 3), 3), 3),
      lbl("R"), seg(hex(resRoute >> 4, 1), 1),
      lbl("V"), seg(hex(modeVol & 15, 1), 1),
      { k: "flex" },
      ann("LP", (modeVol & 0x10) !== 0), ann("BP", (modeVol & 0x20) !== 0), ann("HP", (modeVol & 0x40) !== 0),
      ann("1", (resRoute & 1) !== 0), ann("2", (resRoute & 2) !== 0), ann("3", (resRoute & 4) !== 0)
    ]);
  }

  setVfd(el.tmPoly, `${gated}/${t.numSids * 3}`);
  setVfd(el.tmRow, `${String(t.row).padStart(3, "0")}/${String(t.totalRows).padStart(3, "0")}`);
}

function drawAnalyser() {
  if (!analyser) return;
  analyser.getFloatTimeDomainData(anaTime);
  const n = anaTime.length;
  let pk = 0;
  for (let i = 0; i < n; i++) pk = Math.max(pk, Math.abs(anaTime[i]));
  drawScope(el.masterScope, anaTime, 0, n, Math.min(n, scopeView), MASTER_COLOR, masterState, false);
  const db = ampToDb(pk);
  drawMeter(el.masterMeter, db);
  drawMeter(el.tmPeakMeter, db);
  peakHoldDb = Math.max(db, peakHoldDb - 1.2);
  setVfd(el.tmPeak, peakHoldDb <= -99 ? "---.-" : peakHoldDb.toFixed(1));

  // Spectrum RTA: log-spaced bands 40 Hz–16 kHz, segmented VFD bars with amber peak-hold caps.
  const c = el.spectrum;
  if (!c._w) return;
  analyser.getFloatFrequencyData(anaFreq);
  const ctx = beginCanvas(c);
  const w = c._w;
  const h = c._h - 12;
  const bands = clamp(Math.floor(w / 10), 16, 64);
  if (spectrumBands.length !== bands) {
    spectrumBands = new Float32Array(bands);
    spectrumPeaks = new Float32Array(bands);
  }
  const binHz = sampleRate / analyser.fftSize;
  const fMin = 40;
  const fMax = Math.min(16000, sampleRate / 2);
  const ratio = Math.log(fMax / fMin);
  const segH = 3;
  const segs = Math.max(4, Math.floor(h / (segH + 1)));
  const bw = w / bands;
  // One fillRect per layer: repeating segment patterns (lit / ghost) are anchored to the bar bottom.
  if (!spectrumPatterns || spectrumPatterns.h !== h) {
    const mk = (color) => {
      const tile = document.createElement("canvas");
      tile.width = 1;
      tile.height = segH + 1;
      const tctx = tile.getContext("2d");
      tctx.fillStyle = color;
      tctx.fillRect(0, 1, 1, segH);
      return ctx.createPattern(tile, "repeat");
    };
    spectrumPatterns = { h, lit: mk("#3DD6C6"), ghost: mk("rgba(61, 214, 198, 0.06)") };
  }
  const base = h - segs * (segH + 1);
  ctx.save();
  ctx.translate(0, base);
  ctx.fillStyle = spectrumPatterns.ghost;
  for (let b = 0; b < bands; b++) {
    ctx.fillRect(Math.floor(b * bw) + 1, 0, Math.max(1, Math.floor(bw) - 2), segs * (segH + 1));
  }
  ctx.fillStyle = spectrumPatterns.lit;
  for (let b = 0; b < bands; b++) {
    const f0 = fMin * Math.exp((ratio * b) / bands);
    const f1 = fMin * Math.exp((ratio * (b + 1)) / bands);
    const i0 = Math.max(1, Math.floor(f0 / binHz));
    const i1 = Math.max(i0, Math.min(anaFreq.length - 1, Math.ceil(f1 / binHz)));
    let m = -140;
    for (let i = i0; i <= i1; i++) m = Math.max(m, anaFreq[i]);
    const norm = clamp((m + 90) / 80, 0, 1);
    spectrumBands[b] = Math.max(norm, spectrumBands[b] - 0.06);
    spectrumPeaks[b] = Math.max(spectrumBands[b], spectrumPeaks[b] - 0.014);
    const lit = Math.round(spectrumBands[b] * segs);
    if (lit > 0) {
      ctx.fillRect(Math.floor(b * bw) + 1, (segs - lit) * (segH + 1), Math.max(1, Math.floor(bw) - 2), lit * (segH + 1));
    }
  }
  ctx.fillStyle = "#F59E0B";
  for (let b = 0; b < bands; b++) {
    const peakSeg = Math.min(segs - 1, Math.round(spectrumPeaks[b] * segs));
    if (peakSeg > 0 && peakSeg >= Math.round(spectrumBands[b] * segs)) {
      ctx.fillRect(Math.floor(b * bw) + 1, (segs - peakSeg - 1) * (segH + 1) + 1, Math.max(1, Math.floor(bw) - 2), segH);
    }
  }
  ctx.restore();
  ctx.fillStyle = "#5F6878";
  ctx.font = "9px Cascadia Mono, Consolas, monospace";
  ctx.textBaseline = "bottom";
  for (const [f, lbl] of [[100, "100HZ"], [1000, "1KHZ"], [10000, "10KHZ"]]) {
    if (f > fMax) continue;
    const x = (Math.log(f / fMin) / ratio) * w;
    ctx.fillText(lbl, Math.min(w - 32, x), c._h);
  }
}

function renderTransport(outT) {
  const dur = durationSec();
  let sec = lastSec;
  if (playing && !seekDragging) sec = Math.min(dur, lastSec + clamp(outT - lastT, 0, 0.1));
  if (seekDragging) sec = Number(el.seek.value);
  const frac = dur > 0 ? clamp(sec / dur, 0, 1) : 0;
  el.tlProgress.style.transform = `scaleX(${frac.toFixed(4)})`;
  el.tlHead.style.transform = `translateX(${(frac * timelineWidth).toFixed(1)}px)`;
  setVfd(el.tpTime, `${fmtClock(sec, true)}/${fmtClock(dur, true)}`);
  setVfd(el.tmTime, fmtClock(sec, true));
}

function applyTelemetry(msg) {
  if (msg.t >= localToggleT && playing !== msg.playing) {
    playing = msg.playing;
    applyPlayingUi();
  }
  currentRow = msg.row;
  lastSec = msg.sec;
  lastT = msg.t;
  telemetry = msg;
  if (!seekDragging) el.seek.value = String(msg.sec);
  setVfd(el.tmDsp, String(Math.round(msg.dspLoad * 100)));
}

function frame(now) {
  const outT = outputTime();
  let picked = null;
  while (telemetryQueue.length && telemetryQueue[0].t <= outT) picked = telemetryQueue.shift();
  // Safety valve if the output clock stalls (e.g. suspended context): never let the queue grow unbounded.
  while (telemetryQueue.length > 24) picked = telemetryQueue.shift();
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
  if (currentMeta) renderTransport(outT);
  fpsFrames++;
  if (now - fpsStamp >= 1000) {
    setVfd(el.tmFps, String(Math.round((fpsFrames * 1000) / (now - fpsStamp))));
    fpsFrames = 0;
    fpsStamp = now;
  }
  requestAnimationFrame(frame);
}

// ---------- worklet messages ----------
function applyPlayingUi() {
  el.btnPlayIcon.innerHTML = `<use href="#i-${playing ? "pause" : "play"}"/>`;
  el.btnPlay.title = playing ? "Pause (Space)" : "Play (Space)";
  el.tpDot.classList.toggle("live", playing);
  if (playing) analyserTail = 30;
  if (currentMeta && el.engine.dataset.state !== "error") setStatus(playing ? "ok" : "idle", playing ? "Playing" : "Paused");
}

function handleWorkletMessage(msg) {
  switch (msg.type) {
    case "ready":
      sampleRate = msg.sampleRate;
      scopeView = msg.scopeView;
      scopeLen = msg.scopeLen;
      break;
    case "loaded": {
      const firstLoad = !currentMeta;
      currentMeta = msg.meta;
      rowSecs = msg.rowSecs;
      playing = msg.playing;
      loopA = msg.meta.loopRow || 0;
      loopB = msg.meta.totalRows || 0;
      isNtsc = Boolean(msg.meta.isNtsc);
      mutedVoices.clear();
      soloVoice = -1;
      resetTimeline(0);
      el.btnPal.classList.toggle("active", !isNtsc);
      el.btnNtsc.classList.toggle("active", isNtsc);
      const title = msg.meta.title || "Imported SNG";
      setText(el.songPillTitle, title);
      el.songPillTitle.parentElement.title = title;
      setDot(el.tmTitle, title);
      setDot(el.tmAuthor, msg.meta.author || "—");
      setDot(el.tmCopy, msg.meta.copyright || "—");
      document.title = `${title} — ChipForge .sng Player`;
      setVfd(el.tmBpm, msg.meta.estimatedBpm > 0 ? String(Math.round(msg.meta.estimatedBpm)) : "---");
      el.selSubtune.innerHTML = "";
      for (let i = 0; i < msg.meta.subtuneCount; i++) {
        const opt = document.createElement("option");
        opt.value = String(i);
        opt.textContent = `${i + 1} / ${msg.meta.subtuneCount}`;
        if (i === msg.meta.subtuneIndex) opt.selected = true;
        el.selSubtune.append(opt);
      }
      el.selSubtune.disabled = msg.meta.subtuneCount <= 1;
      el.btnRestart.disabled = false;
      el.btnStop.disabled = false;
      el.emptyState.hidden = true;
      el.live.hidden = false;
      rebuildStage(msg.meta.numSids);
      updateTimingUi();
      showError("");
      applyPlayingUi();
      if (firstLoad) requestAnimationFrame(rebuildTicks);
      break;
    }
    case "timing":
      rowSecs = msg.rowSecs;
      updateTimingUi();
      updateHwSummary();
      break;
    case "telemetry":
      if (msg.t >= discardBeforeT) telemetryQueue.push(msg);
      break;
    case "error":
      showError(msg.message);
      break;
  }
}

async function ensureAudioReady() {
  if (initPromise) return initPromise;
  initPromise = (async () => {
    setStatus("busy", "Loading reSID-fp WASM…");
    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    audioCtx = new AudioCtx();
    await audioCtx.audioWorklet.addModule("./worklet.js");
    workletNode = new AudioWorkletNode(audioCtx, "chipforge-sng-processor", {
      numberOfInputs: 0,
      numberOfOutputs: 1,
      outputChannelCount: [2]
    });
    analyser = audioCtx.createAnalyser();
    analyser.fftSize = 4096;
    analyser.smoothingTimeConstant = 0.55;
    anaTime = new Float32Array(analyser.fftSize);
    anaFreq = new Float32Array(analyser.frequencyBinCount);
    const readyPromise = new Promise((resolve, reject) => {
      workletNode.port.onmessage = (ev) => {
        if (ev.data?.type === "ready") resolve();
        if (ev.data?.type === "error") reject(new Error(ev.data.message));
        handleWorkletMessage(ev.data);
      };
    });
    workletNode.connect(audioCtx.destination);
    workletNode.connect(analyser);
    if (!wasmBytes) {
      const resp = await fetch(WASM_URL);
      if (!resp.ok) throw new Error(`Failed to fetch WASM (${resp.status})`);
      wasmBytes = await resp.arrayBuffer();
    }
    workletNode.port.postMessage({ type: "init", wasmBytes: wasmBytes.slice(0) });
    await readyPromise;
    workletNode.port.onmessage = (ev) => handleWorkletMessage(ev.data);
    setStatus("idle", "Engine ready");
  })();
  try {
    await initPromise;
  } catch (err) {
    initPromise = null;
    showError(String(err));
    throw err;
  }
}

async function loadSngBuffer(arrayBuffer, autoPlay, isLocalUpload) {
  await ensureAudioReady();
  if (audioCtx.state === "suspended") await audioCtx.resume();
  setStatus("busy", "Parsing .sng…");
  workletNode.port.postMessage({ type: "load", bytes: arrayBuffer, subtune: 0, autoPlay });
  if (isLocalUpload) trackEvent("/player/event/sng_loaded_local");
}

async function loadDemo(autoPlay = true) {
  try {
    await ensureAudioReady();
    setStatus("busy", "Loading demo…");
    const resp = await fetch(DEMO_URL);
    if (!resp.ok) throw new Error(`Demo track not found (${resp.status})`);
    await loadSngBuffer(await resp.arrayBuffer(), autoPlay, false);
  } catch (e) {
    showError(String(e));
  }
}

async function loadFile(file) {
  if (!file) return;
  if (!/\.sng$/i.test(file.name)) {
    showError(`“${file.name}” is not a GoatTracker .sng file.`);
    return;
  }
  try {
    await loadSngBuffer(await file.arrayBuffer(), true, true);
  } catch (e) {
    showError(String(e));
  }
}

// ---------- transport actions ----------
async function togglePlay() {
  await ensureAudioReady();
  if (audioCtx.state === "suspended") await audioCtx.resume();
  if (!currentMeta) {
    await loadDemo(true);
    return;
  }
  playing = !playing;
  workletNode.port.postMessage({ type: "play", value: playing });
  localToggleT = audioCtx.currentTime;
  lastT = outputTime();
  applyPlayingUi();
}

function seekRow(row) {
  if (!workletNode || !currentMeta) return;
  const r = clamp(row | 0, 0, Math.max(0, currentMeta.totalRows - 1));
  workletNode.port.postMessage({ type: "seek", row: r });
  discardBeforeT = audioCtx.currentTime;
  resetTimeline(rowSecs[r] || 0);
}

function stop() {
  if (!workletNode || !currentMeta) return;
  playing = false;
  workletNode.port.postMessage({ type: "play", value: false });
  localToggleT = audioCtx.currentTime;
  seekRow(0);
  applyPlayingUi();
}

function toggleLoop() {
  loopEnabled = !loopEnabled;
  updateLoopUi();
}

function setLoopA() {
  if (!currentMeta) return;
  loopA = currentRow;
  if (loopB <= loopA) loopB = currentMeta.totalRows || loopA + 1;
  loopEnabled = true;
  updateLoopUi();
}

function setLoopB() {
  if (!currentMeta) return;
  loopB = Math.max(loopA + 1, currentRow + 1);
  loopEnabled = true;
  updateLoopUi();
}

el.btnPlay.onclick = () => togglePlay().catch((e) => showError(String(e)));
el.btnRestart.onclick = () => seekRow(0);
el.btnStop.onclick = stop;
el.btnDemo.onclick = () => loadDemo(true);
el.btnEmptyDemo.onclick = () => loadDemo(true);
el.btnLoop.onclick = toggleLoop;
el.btnLoopA.onclick = setLoopA;
el.btnLoopB.onclick = setLoopB;
el.btnLoopClr.onclick = () => {
  loopA = currentMeta?.loopRow || 0;
  loopB = currentMeta?.totalRows || 0;
  updateLoopUi();
};

el.seek.addEventListener("input", () => { seekDragging = true; });
el.seek.addEventListener("change", () => {
  seekDragging = false;
  seekRow(rowAtSec(Number(el.seek.value)));
});

el.selSubtune.onchange = () => {
  workletNode?.port.postMessage({ type: "subtune", subtune: Number(el.selSubtune.value) });
};
el.btnPal.onclick = () => {
  isNtsc = false;
  el.btnPal.classList.add("active");
  el.btnNtsc.classList.remove("active");
  workletNode?.port.postMessage({ type: "ntsc", isNtsc: false });
  updateHwSummary();
};
el.btnNtsc.onclick = () => {
  isNtsc = true;
  el.btnNtsc.classList.add("active");
  el.btnPal.classList.remove("active");
  workletNode?.port.postMessage({ type: "ntsc", isNtsc: true });
  updateHwSummary();
};
el.selMs.onchange = () => {
  workletNode?.port.postMessage({ type: "multispeed", ms: Number(el.selMs.value) });
  updateHwSummary();
};
el.selStereo.onchange = () => {
  workletNode?.port.postMessage({ type: "stereo", mode: Number(el.selStereo.value) });
};

el.fileInput.onchange = () => {
  const file = el.fileInput.files?.[0];
  el.fileInput.value = "";
  loadFile(file);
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
window.addEventListener("drop", (e) => {
  e.preventDefault();
  dragDepth = 0;
  el.dropOverlay.hidden = true;
  loadFile(e.dataTransfer?.files?.[0]);
});

// Keyboard shortcuts (ignored while typing in form fields)
window.addEventListener("keydown", (e) => {
  if (e.ctrlKey || e.metaKey || e.altKey) return;
  const tag = e.target?.tagName;
  if (tag === "INPUT" && e.target.type !== "range") return;
  if (tag === "SELECT" || tag === "TEXTAREA") return;
  const k = e.key;
  if (k === " ") {
    e.preventDefault();
    togglePlay().catch((err) => showError(String(err)));
  } else if (k === "Home") {
    seekRow(0);
  } else if ((k === "ArrowLeft" || k === "ArrowRight") && currentMeta) {
    e.preventDefault();
    const t = lastSec + (k === "ArrowLeft" ? -SEEK_STEP_SEC : SEEK_STEP_SEC);
    seekRow(rowAtSec(clamp(t, 0, durationSec())));
  } else if (k === "l" || k === "L") {
    toggleLoop();
  } else if (k === "a" || k === "A") {
    setLoopA();
  } else if (k === "b" || k === "B") {
    setLoopB();
  } else if (/^[1-9]$/.test(k)) {
    const v = Number(k) - 1;
    if (v < voiceUi.length) toggleMute(v);
  }
});

el.feedbackTop.addEventListener("click", () => trackEvent("/player/event/feedback_clicked"));
el.feedbackFooter.addEventListener("click", () => trackEvent("/player/event/feedback_clicked"));
new ResizeObserver((entries) => {
  timelineWidth = entries[0].contentRect.width;
  rebuildTicks();
}).observe(el.timeline);

// ---------- boot ----------
document.querySelectorAll("canvas.vfd").forEach((n) => initVfd(n, n.dataset.text ?? ""));
document.querySelectorAll("canvas.tm-dot").forEach((n) => initDot(n, "—"));
document.querySelectorAll("canvas.strip-line").forEach((n) => {
  const line = new VfdLine(n, { h: 20, pitch: 1.7 });
  const text = n.dataset.dot || "";
  line.set([{ k: "dot", s: text, n: 0, c: n.dataset.c === "amber" ? VFD_AMBER : VFD_CYAN }]);
  n.setAttribute("aria-label", text);
});
setStatus("idle", "Ready — open a .sng or play the demo");
try {
  const gcCfg = JSON.parse($("goatcounter-cfg")?.textContent || "{}");
  if (gcCfg.endpoint) el.metricsNote.hidden = false;
} catch { /* ignore */ }
trackEvent("/player/");
requestAnimationFrame(frame);

if ("serviceWorker" in navigator) {
  navigator.serviceWorker.register("./sw.js").catch(() => {});
}
