// ChipForge .sng Web Player — Main thread controller, Canvas 2D scopes, and 14-segment VFD renderer.
const SCOPE_LEN = 128;
const REGS_PER_CHIP = 25;
const DEMO_URL = "./demos/chiptune_march.sng";
const WASM_URL = "./pkg/chipforge_sng_wasm_bg.wasm";

// 14-segment bitmask: [A, B, C, D, E, F, G1, G2, H, I, J, K, L, M]
// A=top, B=top-right, C=bot-right, D=bot, E=bot-left, F=top-left, G1=mid-left, G2=mid-right,
// H=diag top-left, I=vert top-mid, J=diag top-right, K=diag bot-left, L=vert bot-mid, M=diag bot-right
const SEG14 = {
  " ": 0,
  "-": (1 << 6) | (1 << 7),
  "_": 1 << 3,
  ".": 1 << 3,
  "/": (1 << 9) | (1 << 10),
  ":": (1 << 8) | (1 << 12),
  "+": (1 << 6) | (1 << 7) | (1 << 8) | (1 << 11),
  "0": 0x003F | (1 << 9) | (1 << 10),
  "1": (1 << 1) | (1 << 2) | (1 << 9),
  "2": (1 << 0) | (1 << 1) | (1 << 6) | (1 << 7) | (1 << 4) | (1 << 3),
  "3": (1 << 0) | (1 << 1) | (1 << 2) | (1 << 3) | (1 << 7),
  "4": (1 << 5) | (1 << 6) | (1 << 7) | (1 << 1) | (1 << 2),
  "5": (1 << 0) | (1 << 5) | (1 << 6) | (1 << 7) | (1 << 2) | (1 << 3),
  "6": (1 << 0) | (1 << 5) | (1 << 4) | (1 << 3) | (1 << 2) | (1 << 6) | (1 << 7),
  "7": (1 << 0) | (1 << 1) | (1 << 2),
  "8": 0x00FF,
  "9": (1 << 0) | (1 << 1) | (1 << 2) | (1 << 3) | (1 << 5) | (1 << 6) | (1 << 7),
  "A": (1 << 0) | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 5) | (1 << 6) | (1 << 7),
  "B": (1 << 0) | (1 << 1) | (1 << 2) | (1 << 3) | (1 << 7) | (1 << 8) | (1 << 11),
  "C": (1 << 0) | (1 << 3) | (1 << 4) | (1 << 5),
  "D": (1 << 0) | (1 << 1) | (1 << 2) | (1 << 3) | (1 << 8) | (1 << 11),
  "E": (1 << 0) | (1 << 3) | (1 << 4) | (1 << 5) | (1 << 6),
  "F": (1 << 0) | (1 << 4) | (1 << 5) | (1 << 6),
  "G": (1 << 0) | (1 << 2) | (1 << 3) | (1 << 4) | (1 << 5) | (1 << 7),
  "H": (1 << 1) | (1 << 2) | (1 << 4) | (1 << 5) | (1 << 6) | (1 << 7),
  "I": (1 << 0) | (1 << 3) | (1 << 8) | (1 << 11),
  "J": (1 << 1) | (1 << 2) | (1 << 3) | (1 << 4),
  "K": (1 << 4) | (1 << 5) | (1 << 6) | (1 << 9) | (1 << 12),
  "L": (1 << 3) | (1 << 4) | (1 << 5),
  "M": (1 << 1) | (1 << 2) | (1 << 4) | (1 << 5) | (1 << 8) | (1 << 9),
  "N": (1 << 1) | (1 << 2) | (1 << 4) | (1 << 5) | (1 << 8) | (1 << 12),
  "O": 0x003F,
  "P": (1 << 0) | (1 << 1) | (1 << 4) | (1 << 5) | (1 << 6) | (1 << 7),
  "Q": 0x003F | (1 << 12),
  "R": (1 << 0) | (1 << 1) | (1 << 4) | (1 << 5) | (1 << 6) | (1 << 7) | (1 << 12),
  "S": (1 << 0) | (1 << 2) | (1 << 3) | (1 << 5) | (1 << 6) | (1 << 7),
  "T": (1 << 0) | (1 << 8) | (1 << 11),
  "U": (1 << 1) | (1 << 2) | (1 << 3) | (1 << 4) | (1 << 5),
  "V": (1 << 4) | (1 << 5) | (1 << 9) | (1 << 10),
  "W": (1 << 1) | (1 << 2) | (1 << 4) | (1 << 5) | (1 << 10) | (1 << 12),
  "X": (1 << 8) | (1 << 9) | (1 << 10) | (1 << 12),
  "Y": (1 << 5) | (1 << 1) | (1 << 6) | (1 << 7) | (1 << 11),
  "Z": (1 << 0) | (1 << 3) | (1 << 9) | (1 << 10)
};

function drawVfd14Text(canvas, text) {
  const ctx = canvas.getContext("2d");
  const dpr = Math.min(window.devicePixelRatio || 1, 2);
  const w = Math.max(240, canvas.clientWidth || 640);
  const h = Math.max(36, canvas.clientHeight || 44);
  if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(h * dpr)) {
    canvas.width = Math.round(w * dpr);
    canvas.height = Math.round(h * dpr);
  }
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, w, h);

  const cells = Math.min(26, Math.max(12, Math.floor(w / 24)));
  const cw = Math.min(24, w / cells);
  const padX = 2.5;
  const gw = cw - padX * 2;
  const gh = h - 10;
  const y0 = 5;
  const midY = y0 + gh * 0.5;
  const midX = gw * 0.5;

  const segCoords = [
    [1, y0, gw - 1, y0],                    // 0 A
    [gw, y0 + 1, gw, midY - 1],             // 1 B
    [gw, midY + 1, gw, y0 + gh - 1],        // 2 C
    [1, y0 + gh, gw - 1, y0 + gh],          // 3 D
    [0, midY + 1, 0, y0 + gh - 1],          // 4 E
    [0, y0 + 1, 0, midY - 1],               // 5 F
    [1, midY, midX - 1, midY],              // 6 G1
    [midX + 1, midY, gw - 1, midY],         // 7 G2
    [2, y0 + 2, midX - 1, midY - 2],        // 8 H (tl diag) -> mapped for I/B/D/T/M/N/X
    [gw - 2, y0 + 2, midX + 1, midY - 2],   // 9 J (tr diag)
    [2, y0 + gh - 2, midX - 1, midY + 2],   // 10 K (bl diag)
    [midX, midY + 2, midX, y0 + gh - 2],    // 11 L (bot vert)
    [midX + 1, midY + 2, gw - 2, y0 + gh - 2] // 12 M (br diag)
  ];
  // Use clean dedicated vertical top-center segment for I/B/D/T (bit 8 reused visually when needed)
  const cleanText = (text || "CHIPFORGE READY").toUpperCase().slice(0, cells).padEnd(cells, " ");

  ctx.lineCap = "round";
  ctx.lineWidth = Math.max(1.5, gw * 0.14);

  for (let i = 0; i < cells; i++) {
    const ch = cleanText[i];
    const mask = SEG14[ch] ?? 0;
    const xOff = i * cw + padX;
    const useTopVert = ch === "B" || ch === "D" || ch === "I" || ch === "T" || ch === "+";

    for (let s = 0; s < segCoords.length; s++) {
      const lit = (mask & (1 << s)) !== 0;
      let [x1, y1, x2, y2] = segCoords[s];
      if (s === 8 && useTopVert) {
        x1 = midX;
        y1 = y0 + 2;
        x2 = midX;
        y2 = midY - 2;
      }
      ctx.beginPath();
      ctx.moveTo(xOff + x1, y1);
      ctx.lineTo(xOff + x2, y2);
      if (lit) {
        ctx.strokeStyle = "#5EEAD4";
        ctx.shadowColor = "rgba(61, 214, 198, 0.65)";
        ctx.shadowBlur = 5;
      } else {
        ctx.strokeStyle = "rgba(61, 214, 198, 0.08)";
        ctx.shadowBlur = 0;
      }
      ctx.stroke();
    }
  }
  ctx.shadowBlur = 0;
}

// Optional GoatCounter cookieless event sender (no-op unless endpoint is configured)
function trackEvent(path) {
  try {
    const raw = document.getElementById("goatcounter-cfg")?.textContent || "{}";
    const cfg = JSON.parse(raw);
    if (!cfg.endpoint) return;
    if (navigator.doNotTrack === "1") return;
    const u = `${cfg.endpoint}?p=${encodeURIComponent(path)}&e=true`;
    fetch(u, { method: "GET", mode: "no-cors", keepalive: true }).catch(() => {});
  } catch {
    // Analytics must never interrupt playback
  }
}

function fmtTime(sec) {
  const s = Math.max(0, Math.floor(sec || 0));
  const m = Math.floor(s / 60);
  const r = s % 60;
  return `${String(m).padStart(2, "0")}:${String(r).padStart(2, "0")}`;
}

function hex2(v) {
  return (v & 0xFF).toString(16).toUpperCase().padStart(2, "0");
}

const el = {
  status: document.getElementById("engine-status"),
  vfdCanvas: document.getElementById("vfd-title-canvas"),
  vfdTime: document.getElementById("vfd-time"),
  author: document.getElementById("song-author"),
  hwBadge: document.getElementById("song-hw-badge"),
  copyright: document.getElementById("song-copyright"),
  seek: document.getElementById("seek-slider"),
  loopLabel: document.getElementById("loop-range-label"),
  rowCounter: document.getElementById("row-counter"),
  btnPlay: document.getElementById("btn-play"),
  btnPlayLabel: document.getElementById("btn-play-label"),
  btnRestart: document.getElementById("btn-restart"),
  btnLoop: document.getElementById("btn-loop"),
  btnLoopA: document.getElementById("btn-loop-a"),
  btnLoopB: document.getElementById("btn-loop-b"),
  btnLoopClr: document.getElementById("btn-loop-clr"),
  fileInput: document.getElementById("sng-file-input"),
  btnDemo: document.getElementById("btn-demo"),
  dropZone: document.getElementById("drop-zone"),
  errorBanner: document.getElementById("error-banner"),
  selSubtune: document.getElementById("sel-subtune"),
  btnPal: document.getElementById("btn-pal"),
  btnNtsc: document.getElementById("btn-ntsc"),
  selMs: document.getElementById("sel-ms"),
  selStereo: document.getElementById("sel-stereo"),
  chipControls: document.getElementById("chip-controls"),
  voiceGrid: document.getElementById("voice-grid"),
  regsGrid: document.getElementById("regs-grid"),
  feedbackTop: document.getElementById("feedback-link-top"),
  feedbackFooter: document.getElementById("feedback-link-footer"),
  metricsNote: document.getElementById("metrics-note")
};

let audioCtx = null;
let workletNode = null;
let wasmBytes = null;
let initPromise = null;
let currentMeta = null;
let playing = false;
let seekDragging = false;
let loopEnabled = true;
let loopA = 0;
let loopB = 0;
let currentRow = 0;
let mutedVoices = new Set();
let soloVoice = -1;
let chipIs6581 = [false, false, false];
let isNtsc = false;
let scopeCanvases = [];
let regNodes = [];

function showError(msg) {
  el.errorBanner.textContent = msg;
  el.errorBanner.hidden = !msg;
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

function updateLoopUI() {
  el.btnLoop.classList.toggle("active", loopEnabled);
  el.btnLoop.setAttribute("aria-pressed", String(loopEnabled));
  const total = currentMeta?.totalRows || 0;
  const end = loopB > loopA ? loopB : total;
  el.loopLabel.textContent = loopEnabled
    ? (loopA === 0 && end === total ? "LOOP: FULL" : `LOOP: ${loopA}..${end}`)
    : "LOOP: OFF";
  if (workletNode) {
    workletNode.port.postMessage({ type: "loop", enabled: loopEnabled, startRow: loopA, endRow: end });
  }
}

function rebuildVoiceAndChipUI(numSids) {
  el.chipControls.innerHTML = "";
  for (let c = 0; c < numSids; c++) {
    const wrap = document.createElement("div");
    wrap.className = "chip-toggle";
    const addr = c === 0 ? "$D400" : c === 1 ? "$D420" : "$D440";
    wrap.innerHTML = `<span>SID ${c + 1} (${addr})</span>`;
    const seg = document.createElement("div");
    seg.className = "seg-group";
    const b8580 = document.createElement("button");
    b8580.type = "button";
    b8580.className = `seg-btn${chipIs6581[c] ? "" : " active"}`;
    b8580.textContent = "8580";
    const b6581 = document.createElement("button");
    b6581.type = "button";
    b6581.className = `seg-btn${chipIs6581[c] ? " active" : ""}`;
    b6581.textContent = "6581";
    b8580.onclick = () => {
      chipIs6581[c] = false;
      b8580.classList.add("active");
      b6581.classList.remove("active");
      workletNode?.port.postMessage({ type: "chipModel", chipIdx: c, is6581: false });
    };
    b6581.onclick = () => {
      chipIs6581[c] = true;
      b6581.classList.add("active");
      b8580.classList.remove("active");
      workletNode?.port.postMessage({ type: "chipModel", chipIdx: c, is6581: true });
    };
    seg.append(b8580, b6581);
    wrap.append(seg);
    el.chipControls.append(wrap);
  }

  el.voiceGrid.innerHTML = "";
  scopeCanvases = [];
  for (let v = 0; v < numSids * 3; v++) {
    const chipIdx = Math.floor(v / 3) + 1;
    const chInChip = (v % 3) + 1;
    const card = document.createElement("div");
    card.className = "voice-card";
    const head = document.createElement("div");
    head.className = "voice-head";
    const name = document.createElement("span");
    name.className = "voice-name";
    name.textContent = `S${chipIdx}·V${chInChip}`;
    const btns = document.createElement("div");
    btns.className = "voice-btns";
    const mBtn = document.createElement("button");
    mBtn.type = "button";
    mBtn.textContent = "M";
    mBtn.title = "Mute voice";
    const sBtn = document.createElement("button");
    sBtn.type = "button";
    sBtn.textContent = "S";
    sBtn.title = "Solo voice";

    const syncButtons = () => {
      const mask = computeMuteMask();
      const cards = el.voiceGrid.children;
      for (let i = 0; i < cards.length; i++) {
        const isMuted = (mask & (1 << i)) !== 0;
        cards[i].classList.toggle("muted", isMuted);
        cards[i].querySelector(".m-btn").classList.toggle("active", mutedVoices.has(i));
        cards[i].querySelector(".s-btn").classList.toggle("active", soloVoice === i);
      }
      workletNode?.port.postMessage({ type: "mute", mask });
    };

    mBtn.className = "m-btn";
    sBtn.className = "s-btn";
    mBtn.onclick = () => {
      if (mutedVoices.has(v)) mutedVoices.delete(v);
      else mutedVoices.add(v);
      syncButtons();
    };
    sBtn.onclick = () => {
      soloVoice = soloVoice === v ? -1 : v;
      syncButtons();
    };
    btns.append(mBtn, sBtn);
    head.append(name, btns);

    const canvas = document.createElement("canvas");
    canvas.className = "scope-canvas";
    canvas.width = 256;
    canvas.height = 48;
    card.append(head, canvas);
    el.voiceGrid.append(card);
    scopeCanvases.push(canvas);
  }

  el.regsGrid.innerHTML = "";
  regNodes = [];
  for (let c = 0; c < numSids; c++) {
    const baseAddr = c === 0 ? 0xD400 : c === 1 ? 0xD420 : 0xD440;
    const box = document.createElement("div");
    box.className = "reg-chip-box";
    box.innerHTML = `<div class="reg-chip-title">SID ${c + 1} ($${baseAddr.toString(16).toUpperCase()})</div>`;
    const rows = [];
    const labels = [
      `V1 $${(baseAddr).toString(16).toUpperCase()}`,
      `V2 $${(baseAddr + 7).toString(16).toUpperCase()}`,
      `V3 $${(baseAddr + 14).toString(16).toUpperCase()}`,
      `FLT $${(baseAddr + 21).toString(16).toUpperCase()}`
    ];
    for (const lbl of labels) {
      const r = document.createElement("div");
      r.className = "reg-row";
      const addr = document.createElement("span");
      addr.className = "reg-addr";
      addr.textContent = lbl;
      const vals = document.createElement("span");
      vals.className = "reg-vals";
      vals.textContent = "--";
      r.append(addr, vals);
      box.append(r);
      rows.push(vals);
    }
    el.regsGrid.append(box);
    regNodes.push(rows);
  }
}

function drawScopes(scopes, numSids) {
  const numVoices = numSids * 3;
  for (let v = 0; v < numVoices && v < scopeCanvases.length; v++) {
    const canvas = scopeCanvases[v];
    const ctx = canvas.getContext("2d");
    const w = canvas.width;
    const h = canvas.height;
    ctx.clearRect(0, 0, w, h);

    ctx.strokeStyle = "rgba(61, 214, 198, 0.14)";
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(0, h / 2);
    ctx.lineTo(w, h / 2);
    ctx.stroke();

    ctx.strokeStyle = "#5EEAD4";
    ctx.lineWidth = 1.6;
    ctx.beginPath();
    const base = v * SCOPE_LEN;
    for (let i = 0; i < SCOPE_LEN; i++) {
      const x = (i / (SCOPE_LEN - 1)) * w;
      const y = h / 2 - scopes[base + i] * (h * 0.44);
      if (i === 0) ctx.moveTo(x, y);
      else ctx.lineTo(x, y);
    }
    ctx.stroke();
  }
}

function drawRegisters(regs, numSids) {
  for (let c = 0; c < numSids && c < regNodes.length; c++) {
    const off = c * REGS_PER_CHIP;
    const rowVals = (start, len) => {
      let s = "";
      for (let i = 0; i < len; i++) {
        if (i) s += " ";
        s += hex2(regs[off + start + i]);
      }
      return s;
    };
    regNodes[c][0].textContent = rowVals(0, 7);
    regNodes[c][1].textContent = rowVals(7, 7);
    regNodes[c][2].textContent = rowVals(14, 7);
    regNodes[c][3].textContent = rowVals(21, 4);
  }
}

function handleWorkletMessage(msg) {
  switch (msg.type) {
    case "ready":
      el.status.textContent = "reSID-fp Ready";
      el.btnPlay.disabled = false;
      el.btnRestart.disabled = false;
      break;
    case "loaded":
      currentMeta = msg.meta;
      playing = msg.playing;
      loopA = msg.meta.loopRow || 0;
      loopB = msg.meta.totalRows || 0;
      isNtsc = Boolean(msg.meta.isNtsc);
      mutedVoices.clear();
      soloVoice = -1;
      el.btnPal.classList.toggle("active", !isNtsc);
      el.btnNtsc.classList.toggle("active", isNtsc);
      el.author.textContent = msg.meta.author || "UNKNOWN AUTHOR";
      el.copyright.textContent = msg.meta.copyright || "";
      el.seek.max = String(Math.max(1, msg.meta.totalRows - 1));
      el.seek.value = "0";
      el.selSubtune.innerHTML = "";
      for (let i = 0; i < msg.meta.subtuneCount; i++) {
        const opt = document.createElement("option");
        opt.value = String(i);
        opt.textContent = `${i + 1} / ${msg.meta.subtuneCount}`;
        if (i === msg.meta.subtuneIndex) opt.selected = true;
        el.selSubtune.append(opt);
      }
      el.selSubtune.disabled = msg.meta.subtuneCount <= 1;
      el.btnPlayLabel.textContent = playing ? "Pause" : "Play";
      drawVfd14Text(el.vfdCanvas, msg.meta.title || "IMPORTED SNG");
      rebuildVoiceAndChipUI(msg.meta.numSids);
      updateLoopUI();
      showError("");
      break;
    case "duration":
      if (currentMeta) currentMeta.durationSec = msg.durationSec;
      break;
    case "telemetry":
      playing = msg.playing;
      currentRow = msg.row;
      el.btnPlayLabel.textContent = playing ? "Pause" : "Play";
      el.vfdTime.textContent = `${fmtTime(msg.sec)} / ${fmtTime(msg.durationSec)}`;
      el.rowCounter.textContent = `ROW ${String(msg.row).padStart(3, "0")} / ${String(msg.totalRows).padStart(3, "0")}`;
      if (!seekDragging) el.seek.value = String(msg.row);
      const speedLabel = el.selMs.value === "-1"
        ? `${currentMeta?.detectedMultispeed ?? 1}x`
        : el.selMs.options[el.selMs.selectedIndex].text;
      el.hwBadge.textContent = `${msg.numSids} SID · ${isNtsc ? "NTSC" : "PAL"} · ${speedLabel}`;
      drawScopes(msg.scopes, msg.numSids);
      drawRegisters(msg.regs, msg.numSids);
      break;
    case "error":
      showError(msg.message);
      break;
  }
}

async function ensureAudioReady() {
  if (initPromise) return initPromise;
  initPromise = (async () => {
    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    audioCtx = new AudioCtx();
    await audioCtx.audioWorklet.addModule("./worklet.js");
    workletNode = new AudioWorkletNode(audioCtx, "chipforge-sng-processor", {
      numberOfInputs: 0,
      numberOfOutputs: 1,
      outputChannelCount: [2]
    });
    const readyPromise = new Promise((resolve, reject) => {
      const prev = handleWorkletMessage;
      workletNode.port.onmessage = (ev) => {
        if (ev.data?.type === "ready") resolve();
        if (ev.data?.type === "error") reject(new Error(ev.data.message));
        prev(ev.data);
      };
    });
    workletNode.connect(audioCtx.destination);
    if (!wasmBytes) {
      const resp = await fetch(WASM_URL);
      if (!resp.ok) throw new Error(`Failed to fetch WASM (${resp.status})`);
      wasmBytes = await resp.arrayBuffer();
    }
    workletNode.port.postMessage({ type: "init", wasmBytes: wasmBytes.slice(0) });
    await readyPromise;
    workletNode.port.onmessage = (ev) => handleWorkletMessage(ev.data);
  })();
  try {
    await initPromise;
  } catch (err) {
    initPromise = null;
    el.status.textContent = "WASM Error";
    showError(String(err));
    throw err;
  }
}

async function loadSngBuffer(arrayBuffer, autoPlay, isLocalUpload) {
  await ensureAudioReady();
  if (audioCtx.state === "suspended") await audioCtx.resume();
  workletNode.port.postMessage({
    type: "load",
    bytes: arrayBuffer,
    subtune: 0,
    autoPlay
  });
  if (isLocalUpload) trackEvent("/player/event/sng_loaded_local");
}

async function loadDemo(autoPlay = false) {
  const resp = await fetch(DEMO_URL);
  if (!resp.ok) throw new Error(`Demo track not found (${resp.status})`);
  const buf = await resp.arrayBuffer();
  await loadSngBuffer(buf, autoPlay, false);
}

// UI event wiring
el.btnPlay.onclick = async () => {
  await ensureAudioReady();
  if (audioCtx.state === "suspended") await audioCtx.resume();
  if (!currentMeta) {
    await loadDemo(true);
    return;
  }
  playing = !playing;
  workletNode.port.postMessage({ type: "play", value: playing });
};

el.btnRestart.onclick = () => {
  if (!workletNode) return;
  workletNode.port.postMessage({ type: "seek", row: 0 });
};

el.btnDemo.onclick = () => loadDemo(true).catch((e) => showError(String(e)));

el.btnLoop.onclick = () => {
  loopEnabled = !loopEnabled;
  updateLoopUI();
};
el.btnLoopA.onclick = () => {
  loopA = currentRow;
  if (loopB <= loopA) loopB = currentMeta?.totalRows || loopA + 1;
  updateLoopUI();
};
el.btnLoopB.onclick = () => {
  loopB = Math.max(loopA + 1, currentRow + 1);
  updateLoopUI();
};
el.btnLoopClr.onclick = () => {
  loopA = currentMeta?.loopRow || 0;
  loopB = currentMeta?.totalRows || 0;
  updateLoopUI();
};

el.seek.addEventListener("input", () => { seekDragging = true; });
el.seek.addEventListener("change", () => {
  seekDragging = false;
  workletNode?.port.postMessage({ type: "seek", row: Number(el.seek.value) });
});

el.selSubtune.onchange = () => {
  workletNode?.port.postMessage({ type: "subtune", subtune: Number(el.selSubtune.value) });
};
el.btnPal.onclick = () => {
  isNtsc = false;
  el.btnPal.classList.add("active");
  el.btnNtsc.classList.remove("active");
  workletNode?.port.postMessage({ type: "ntsc", isNtsc: false });
};
el.btnNtsc.onclick = () => {
  isNtsc = true;
  el.btnNtsc.classList.add("active");
  el.btnPal.classList.remove("active");
  workletNode?.port.postMessage({ type: "ntsc", isNtsc: true });
};
el.selMs.onchange = () => {
  workletNode?.port.postMessage({ type: "multispeed", ms: Number(el.selMs.value) });
};
el.selStereo.onchange = () => {
  workletNode?.port.postMessage({ type: "stereo", mode: Number(el.selStereo.value) });
};

el.fileInput.onchange = async () => {
  const file = el.fileInput.files?.[0];
  if (!file) return;
  const buf = await file.arrayBuffer();
  loadSngBuffer(buf, true, true).catch((e) => showError(String(e)));
  el.fileInput.value = "";
};

["dragenter", "dragover"].forEach((ev) => {
  window.addEventListener(ev, (e) => {
    e.preventDefault();
    el.dropZone.classList.add("drag-over");
  });
});
["dragleave", "drop"].forEach((ev) => {
  window.addEventListener(ev, (e) => {
    e.preventDefault();
    el.dropZone.classList.remove("drag-over");
  });
});
window.addEventListener("drop", async (e) => {
  const file = e.dataTransfer?.files?.[0];
  if (!file) return;
  const buf = await file.arrayBuffer();
  loadSngBuffer(buf, true, true).catch((err) => showError(String(err)));
});

el.feedbackTop.addEventListener("click", () => trackEvent("/player/event/feedback_clicked"));
el.feedbackFooter.addEventListener("click", () => trackEvent("/player/event/feedback_clicked"));

window.addEventListener("resize", () => {
  drawVfd14Text(el.vfdCanvas, currentMeta?.title || "CHIPFORGE READY");
});

// Initial idle state + preload WASM/demo cleanly
drawVfd14Text(el.vfdCanvas, "CHIPFORGE READY");
el.btnPlay.disabled = false;
el.status.textContent = "Tap Play to Start";
try {
  const gcCfg = JSON.parse(document.getElementById("goatcounter-cfg")?.textContent || "{}");
  if (gcCfg.endpoint) el.metricsNote.hidden = false;
} catch { /* ignore */ }
trackEvent("/player/");

if ("serviceWorker" in navigator) {
  navigator.serviceWorker.register("./sw.js").catch(() => {});
}
