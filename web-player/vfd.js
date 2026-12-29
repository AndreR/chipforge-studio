// VFD text rendering for the web player — 1:1 port of ChipForge.Gui Controls/Vfd/VfdPrimitives.cs
// (DrawBatched14Seg, DrawBatchedDotMatrix, Font5x7, strip annunciators) onto Canvas 2D.

// Segment bit layout (desktop Seg14Map): 0 A, 1 B, 2 C, 3 D, 4 E, 5 F, 6 G1, 7 G2, 8 H, 9 J, 10 K, 11 L, 12 M, 13 N
const SEG14 = {
  " ": 0x0000, "-": 0x00C0, "_": 0x0008, "+": 0x12C0, "/": 0x0C00, "#": 0x12FA, "$": 0x12ED,
  "0": 0x0C3F, "1": 0x0406, "2": 0x00DB, "3": 0x008F, "4": 0x00E6, "5": 0x2069, "6": 0x00FD,
  "7": 0x0007, "8": 0x00FF, "9": 0x00EF,
  A: 0x00F7, B: 0x128F, C: 0x0039, D: 0x120F, E: 0x00F9, F: 0x0071, G: 0x00BD, H: 0x00F6,
  I: 0x1209, J: 0x001E, K: 0x2470, L: 0x0038, M: 0x0536, N: 0x2136, O: 0x003F, P: 0x00F3,
  Q: 0x203F, R: 0x20F3, S: 0x00ED, T: 0x1201, U: 0x003E, V: 0x0C30, W: 0x2836, X: 0x2D00,
  "×": 0x2D00, Y: 0x1500, Z: 0x0C09
};

// 5x7 column-major glyphs (bit r = row r), desktop Font5x7.
const FONT5X7 = {
  " ": [0, 0, 0, 0, 0], "-": [8, 8, 8, 8, 8], ":": [0, 0x14, 0, 0, 0], ".": [0, 0x40, 0, 0, 0],
  "$": [0x24, 0x2A, 0x7F, 0x2A, 0x12], "#": [0x14, 0x7F, 0x14, 0x7F, 0x14], "/": [0x20, 0x10, 8, 4, 2],
  "+": [8, 8, 0x3E, 8, 8], "0": [0x3E, 0x51, 0x49, 0x45, 0x3E], "1": [0, 0x42, 0x7F, 0x40, 0],
  "2": [0x42, 0x61, 0x51, 0x49, 0x46], "3": [0x21, 0x41, 0x45, 0x4B, 0x31], "4": [0x18, 0x14, 0x12, 0x7F, 0x10],
  "5": [0x27, 0x45, 0x45, 0x45, 0x39], "6": [0x3C, 0x4A, 0x49, 0x49, 0x30], "7": [1, 0x71, 9, 5, 3],
  "8": [0x36, 0x49, 0x49, 0x49, 0x36], "9": [6, 0x49, 0x49, 0x29, 0x1E],
  A: [0x7E, 0x11, 0x11, 0x11, 0x7E], B: [0x7F, 0x49, 0x49, 0x49, 0x36], C: [0x3E, 0x41, 0x41, 0x41, 0x22],
  D: [0x7F, 0x41, 0x41, 0x22, 0x1C], E: [0x7F, 0x49, 0x49, 0x49, 0x41], F: [0x7F, 9, 9, 9, 1],
  G: [0x3E, 0x41, 0x49, 0x49, 0x7A], H: [0x7F, 8, 8, 8, 0x7F], I: [0, 0x41, 0x7F, 0x41, 0],
  J: [0x20, 0x40, 0x41, 0x3F, 1], K: [0x7F, 8, 0x14, 0x22, 0x41], L: [0x7F, 0x40, 0x40, 0x40, 0x40],
  M: [0x7F, 2, 0x0C, 2, 0x7F], N: [0x7F, 4, 8, 0x10, 0x7F], O: [0x3E, 0x41, 0x41, 0x41, 0x3E],
  P: [0x7F, 9, 9, 9, 6], Q: [0x3E, 0x41, 0x51, 0x21, 0x5E], R: [0x7F, 9, 0x19, 0x29, 0x46],
  S: [0x46, 0x49, 0x49, 0x49, 0x31], T: [1, 1, 0x7F, 1, 1], U: [0x3F, 0x40, 0x40, 0x40, 0x3F],
  V: [0x1F, 0x20, 0x40, 0x20, 0x1F], W: [0x3F, 0x40, 0x38, 0x40, 0x3F], X: [0x63, 0x14, 8, 0x14, 0x63],
  Y: [7, 8, 0x70, 8, 7], Z: [0x61, 0x51, 0x49, 0x45, 0x43],
  "(": [0, 0x1C, 0x22, 0x41, 0], ")": [0, 0x41, 0x22, 0x1C, 0], "[": [0, 0x7F, 0x41, 0x41, 0],
  "]": [0, 0x41, 0x41, 0x7F, 0], "_": [0x40, 0x40, 0x40, 0x40, 0x40], "&": [0x36, 0x49, 0x55, 0x22, 0x50],
  "=": [0x14, 0x14, 0x14, 0x14, 0x14], "!": [0, 0, 0x5F, 0, 0], "?": [2, 1, 0x51, 9, 6],
  ",": [0, 0x50, 0x30, 0, 0], ";": [0, 0x56, 0x36, 0, 0], "'": [0, 5, 3, 0, 0], "\"": [0, 7, 0, 7, 0],
  "~": [8, 4, 8, 0x10, 8], "%": [0x23, 0x13, 8, 0x64, 0x62], "°": [0, 6, 9, 6, 0], "·": [0, 0, 8, 0, 0],
  "→": [8, 8, 0x2A, 0x1C, 8], "×": [0x22, 0x14, 8, 0x14, 0x22],
  a: [0x20, 0x54, 0x54, 0x54, 0x78], b: [0x7F, 0x48, 0x44, 0x44, 0x38], c: [0x38, 0x44, 0x44, 0x44, 0x20],
  d: [0x38, 0x44, 0x44, 0x48, 0x7F], e: [0x38, 0x54, 0x54, 0x54, 0x18], f: [8, 0x7E, 9, 1, 2],
  g: [0x1C, 0x52, 0x52, 0x52, 0x3E], h: [0x7F, 8, 4, 4, 0x78], i: [0, 0x44, 0x7D, 0x40, 0],
  j: [0x20, 0x40, 0x44, 0x3D, 0], k: [0x7F, 0x10, 0x28, 0x44, 0], l: [0, 0x41, 0x7F, 0x40, 0],
  m: [0x7C, 4, 0x18, 4, 0x78], n: [0x7C, 8, 4, 4, 0x78], o: [0x38, 0x44, 0x44, 0x44, 0x38],
  p: [0x7C, 0x14, 0x14, 0x14, 8], q: [8, 0x14, 0x14, 0x18, 0x7C], r: [0x7C, 8, 4, 4, 8],
  s: [0x48, 0x54, 0x54, 0x54, 0x20], t: [4, 0x3F, 0x44, 0x40, 0x20], u: [0x3C, 0x40, 0x40, 0x20, 0x7C],
  v: [0x1C, 0x20, 0x40, 0x20, 0x1C], w: [0x3C, 0x40, 0x30, 0x40, 0x3C], x: [0x44, 0x28, 0x10, 0x28, 0x44],
  y: [0x0C, 0x50, 0x50, 0x50, 0x3C], z: [0x44, 0x64, 0x54, 0x4C, 0x44],
  "Ä": [0x7C, 0x13, 0x12, 0x13, 0x7C], "Ö": [0x3C, 0x43, 0x42, 0x43, 0x3C], "Ü": [0x3E, 0x41, 0x40, 0x41, 0x3E],
  "ä": [0x20, 0x55, 0x54, 0x55, 0x78], "ö": [0x38, 0x45, 0x44, 0x45, 0x38], "ü": [0x3C, 0x41, 0x40, 0x21, 0x7C],
  "ß": [0x7E, 1, 0x49, 0x55, 0x22], "é": [0x38, 0x54, 0x56, 0x55, 0x18], "è": [0x38, 0x55, 0x56, 0x54, 0x18],
  "ê": [0x38, 0x56, 0x55, 0x56, 0x18], "á": [0x20, 0x54, 0x56, 0x55, 0x78], "à": [0x20, 0x55, 0x56, 0x54, 0x78],
  "ó": [0x38, 0x44, 0x46, 0x45, 0x38], "ú": [0x3C, 0x40, 0x42, 0x21, 0x7C], "Å": [0x7C, 0x12, 0x13, 0x12, 0x7C]
};

export const VFD_CYAN = "#46FAE0";
export const VFD_AMBER = "#FFAA3B";
export const VFD_AMBER_SOFT = "rgba(255, 170, 59, 0.82)";
export const VFD_RED = "#FF4D61";
export const VFD_ICE = "rgba(159, 181, 214, 0.94)";
export const VFD_WHITE = "rgba(225, 246, 250, 0.94)";
export const VFD_LABEL = "rgba(92, 142, 154, 0.82)";
const OFF_PHOSPHOR = "rgba(72, 108, 102, 0.33)";
const ANN_FONT_FAMILY = "Consolas, 'Cascadia Mono', 'JetBrains Mono', monospace";

const DPR = () => Math.min(window.devicePixelRatio || 1, 2);

/** 14-segment metrics for a given glyph height (desktop: segW = segH * 0.58, gap ≈ 3.2 px @ 13 px). */
function segMetrics(charH) {
  const charW = charH * 0.58;
  const gap = Math.max(2, charH * 0.24);
  return { charH, charW, gap, slant: charW * 0.08, cell: charW + gap };
}

/** 5x7 dot-matrix metrics for a given dot pitch (desktop strip header rounding). */
function dotMetrics(pitch) {
  const p = Math.round(pitch * 4) / 4;
  const dot = Math.max(0.75, p - Math.max(0.3, p * 0.28));
  const charGap = Math.round(Math.max(1.5, p * 1.1) * 2) / 2;
  return { pitch: p, dot, charGap, cell: 5 * p + charGap };
}

function addSeg(path, x0, y0, x1, y1) {
  path.moveTo(x0, y0);
  path.lineTo(x1, y1);
}

/** Draws `text` as slanted thin 14-segment glyphs with unlit ghost segments (DrawBatched14Seg, useBlur=false). */
export function draw14Seg(ctx, text, n, x0, top, charH, onCol, offCol = OFF_PHOSPHOR) {
  const m = segMetrics(charH);
  const on = new Path2D();
  const off = new Path2D();
  const dots = new Path2D();
  const src = String(text ?? "").toUpperCase();
  const count = Math.max(n, src.length);
  const slant = m.slant;
  for (let i = 0; i < count; i++) {
    const ch = i < src.length ? src[i] : " ";
    const lx = x0 + i * m.cell;
    const rx = lx + m.charW;
    const mx = (lx + rx) * 0.5;
    const ty = top;
    const my = top + charH * 0.5;
    const by = top + charH;
    if (ch === ":" || ch === ".") {
      const r = Math.min(1.9, Math.max(0.9, charH * 0.085));
      if (ch === ":") {
        dots.moveTo(mx + r, ty + charH * 0.28);
        dots.arc(mx, ty + charH * 0.28, r, 0, Math.PI * 2);
        dots.moveTo(mx + r, ty + charH * 0.72);
        dots.arc(mx, ty + charH * 0.72, r, 0, Math.PI * 2);
      } else {
        dots.moveTo(mx + r, by);
        dots.arc(mx, by, r, 0, Math.PI * 2);
      }
      continue;
    }
    const mask = SEG14[ch] ?? 0;
    const tlx = lx + slant, trx = rx + slant, tmx = mx + slant;
    const mlx = lx + slant * 0.5, mrx = rx + slant * 0.5, mmx = mx + slant * 0.5;
    const blx = lx, brx = rx, bmx = mx;
    for (let bit = 0; bit < 14; bit++) {
      const p = (mask >> bit) & 1 ? on : off;
      switch (bit) {
        case 0: addSeg(p, tlx + 1, ty, trx - 1, ty); break;
        case 1: addSeg(p, trx, ty + 1, mrx, my - 1); break;
        case 2: addSeg(p, mrx, my + 1, brx, by - 1); break;
        case 3: addSeg(p, blx + 1, by, brx - 1, by); break;
        case 4: addSeg(p, mlx, my + 1, blx, by - 1); break;
        case 5: addSeg(p, tlx, ty + 1, mlx, my - 1); break;
        case 6: addSeg(p, mlx + 1, my, mmx - 0.8, my); break;
        case 7: addSeg(p, mmx + 0.8, my, mrx - 1, my); break;
        case 8: addSeg(p, tlx + 1.2, ty + 1.2, mmx - 0.8, my - 1); break;
        case 9: addSeg(p, tmx, ty + 1, mmx, my - 1); break;
        case 10: addSeg(p, trx - 1.2, ty + 1.2, mmx + 0.8, my - 1); break;
        case 11: addSeg(p, mmx - 0.8, my + 1, blx + 1.2, by - 1.2); break;
        case 12: addSeg(p, mmx, my + 1, bmx, by - 1); break;
        case 13: addSeg(p, mmx + 0.8, my + 1, brx - 1.2, by - 1.2); break;
      }
    }
  }
  const sw = Math.min(charH > 16 ? 2.4 : 1.8, Math.max(1.1, charH * 0.11));
  ctx.lineCap = "round";
  ctx.strokeStyle = offCol;
  ctx.lineWidth = sw * 0.85;
  ctx.stroke(off);
  ctx.globalAlpha = 65 / 255;
  ctx.strokeStyle = onCol;
  ctx.lineWidth = sw * 2.4;
  ctx.stroke(on);
  ctx.globalAlpha = 1;
  ctx.lineWidth = sw;
  ctx.stroke(on);
  ctx.fillStyle = onCol;
  ctx.fill(dots);
  return count * m.cell + slant;
}

const DOT_OFF_CACHE = new Map();

/** Cached offscreen canvas containing `cols` unlit 5x7 dot-matrix cells (matches desktop GetCachedDotOffImage). */
function getCachedDotOffCanvas(cols, m, offCol, dpr) {
  const key = `${cols}|${m.pitch}|${m.dot}|${m.charGap}|${offCol}|${dpr}`;
  let cached = DOT_OFF_CACHE.get(key);
  if (cached) return cached;
  if (DOT_OFF_CACHE.size >= 64) {
    DOT_OFF_CACHE.delete(DOT_OFF_CACHE.keys().next().value);
  }
  const w = Math.max(4, Math.ceil(cols * m.cell));
  const h = Math.max(4, Math.ceil(7 * m.pitch));
  const offC = document.createElement("canvas");
  offC.width = Math.round(w * dpr);
  offC.height = Math.round(h * dpr);
  const octx = offC.getContext("2d");
  octx.setTransform(dpr, 0, 0, dpr, 0, 0);
  const p = new Path2D();
  for (let i = 0; i < cols; i++) {
    const cx = i * m.cell;
    for (let c = 0; c < 5; c++) {
      const dx = cx + c * m.pitch;
      for (let r = 0; r < 7; r++) {
        p.rect(dx, r * m.pitch, m.dot, m.dot);
      }
    }
  }
  octx.fillStyle = offCol;
  octx.fill(p);
  cached = { canvas: offC, w, h };
  DOT_OFF_CACHE.set(key, cached);
  return cached;
}

/** Draws `cols` 5x7 cells: cached unlit dot grid + lit glyph dots with a soft square glow (DrawBatchedDotMatrix). */
export function drawDotMatrix(ctx, text, cols, x0, top, pitch, onCol, offCol = OFF_PHOSPHOR, dpr = DPR()) {
  const m = dotMetrics(pitch);
  const bg = getCachedDotOffCanvas(cols, m, offCol, dpr);
  ctx.drawImage(bg.canvas, x0, top, bg.w, bg.h);

  const on = new Path2D();
  const src = String(text ?? "");
  const limit = Math.min(cols, src.length);
  let hasOn = false;
  for (let i = 0; i < limit; i++) {
    const ch = src[i];
    if (ch === " ") continue;
    const glyph = FONT5X7[ch] ?? FONT5X7[ch.toUpperCase()] ?? FONT5X7[" "];
    const cx = x0 + i * m.cell;
    for (let c = 0; c < 5; c++) {
      const bits = glyph[c];
      if (!bits) continue;
      const dx = cx + c * m.pitch;
      for (let r = 0; r < 7; r++) {
        if ((bits >> r) & 1) {
          on.rect(dx, top + r * m.pitch, m.dot, m.dot);
          hasOn = true;
        }
      }
    }
  }
  if (hasOn) {
    ctx.globalAlpha = 65 / 255;
    ctx.strokeStyle = onCol;
    ctx.lineWidth = Math.max(1.5, m.dot * 1.15);
    ctx.lineJoin = "miter";
    ctx.stroke(on);
    ctx.globalAlpha = 1;
    ctx.fillStyle = onCol;
    ctx.fill(on);
  }
  return cols * m.cell;
}

function annFont(h) {
  return `700 ${Math.min(9.5, Math.max(7.2, h * 0.36)).toFixed(1)}px ${ANN_FONT_FAMILY}`;
}

/**
 * A single canvas rendering one VFD line composed of parts, re-rendered only when content or size changes.
 * Parts: {k:"seg", s, n, c} | {k:"dot", s, n, c} (n = 0 → fill remaining width) | {k:"ann", s, on, c, box}
 *        {k:"lbl", s} | {k:"gap", w} | {k:"flex"} (everything after it is right-aligned)
 */
export class VfdLine {
  constructor(canvas, opts = {}) {
    this.canvas = canvas;
    this.h = opts.h ?? (Number(canvas.dataset.h) || 18);
    this.segH = opts.segH ?? Math.round(this.h * 0.66);
    this.pitch = opts.pitch ?? Math.max(1.3, Math.min(2.6, (this.h - 6) / 7));
    this.fixedWidth = opts.fixedWidth ?? false;
    this.parts = [];
    this.key = "";
    this.w = 0;
    canvas._vfdLine = this;
    canvas.style.height = `${this.h}px`;
    canvas.classList.add("vfd-line");
    if (!this.fixedWidth) {
      VfdLine.observer.observe(canvas);
    }
  }

  destroy() {
    if (!this.fixedWidth) VfdLine.observer.unobserve(this.canvas);
    this.canvas._vfdLine = null;
  }

  static observer = new ResizeObserver((entries) => {
    for (const e of entries) {
      const line = e.target._vfdLine;
      if (!line) continue;
      const w = Math.round(e.contentRect.width);
      if (w !== line.w) {
        line.w = w;
        line.key = "";
        line.render();
      }
    }
  });

  /** Natural width of `parts` without fill fields (used for fixed-width readouts). */
  measure(parts) {
    const ctx = this.canvas.getContext("2d");
    ctx.font = annFont(this.h);
    let w = 4;
    for (const p of parts) w += this.partWidth(ctx, p, 0) + 0;
    return Math.ceil(w);
  }

  partWidth(ctx, p, fillW) {
    switch (p.k) {
      case "seg": return Math.max(p.n || 0, String(p.s).length) * segMetrics(this.segH).cell + segMetrics(this.segH).slant + (p.pad ?? 6);
      case "dot": return p.n ? p.n * dotMetrics(this.pitch).cell + (p.pad ?? 6) : fillW;
      case "ann": return ctx.measureText(p.s).width + (p.box === false ? 4 : 8) + 3;
      case "lbl": return ctx.measureText(p.s).width + 5;
      case "gap": return p.w;
      default: return 0;
    }
  }

  set(parts) {
    const key = JSON.stringify(parts);
    if (key === this.key && this.w) return;
    this.parts = parts;
    this.key = key;
    if (this.fixedWidth) {
      const w = this.measure(parts.filter((p) => p.k !== "flex"));
      if (w !== this.w) {
        this.w = w;
        this.canvas.style.width = `${w}px`;
      }
    }
    this.render();
  }

  render() {
    const c = this.canvas;
    c._vfdLine = this;
    const w = this.w || Math.round(c.clientWidth);
    if (!w) return;
    const dpr = DPR();
    const bw = Math.round(w * dpr);
    const bh = Math.round(this.h * dpr);
    if (c.width !== bw || c.height !== bh) {
      c.width = bw;
      c.height = bh;
    }
    const ctx = c.getContext("2d");
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, this.h);
    ctx.font = annFont(this.h);
    ctx.textBaseline = "middle";

    const flexAt = this.parts.findIndex((p) => p.k === "flex");
    const left = flexAt >= 0 ? this.parts.slice(0, flexAt) : this.parts;
    const right = flexAt >= 0 ? this.parts.slice(flexAt + 1) : [];
    const rightW = right.reduce((s, p) => s + this.partWidth(ctx, p, 0), 0);
    const fixedLeftW = left.reduce((s, p) => s + this.partWidth(ctx, p, 0), 0);
    const fillW = Math.max(0, w - 4 - fixedLeftW - rightW - 4);

    let x = 2;
    for (const p of left) x += this.drawPart(ctx, p, x, fillW, dpr);
    let rx = Math.max(x + 2, w - 2 - rightW);
    for (const p of right) rx += this.drawPart(ctx, p, rx, 0, dpr);
  }

  drawPart(ctx, p, x, fillW, dpr) {
    const h = this.h;
    const mid = h / 2;
    switch (p.k) {
      case "seg": {
        draw14Seg(ctx, p.s, p.n || 0, x, mid - this.segH / 2, this.segH, p.c || VFD_CYAN, p.off);
        return this.partWidth(ctx, p, 0);
      }
      case "dot": {
        let pitch = this.pitch;
        let m = dotMetrics(pitch);
        if (!p.n && p.s && fillW > 0 && p.s.length * m.cell > fillW) {
          // Floor quantized pitch on narrow mobile strips so text like "BANDPASS ~724Hz" never clips.
          let target = Math.floor(Math.max(1.0, (fillW / p.s.length) / 6.2) * 4) / 4;
          while (target > 1.0 && p.s.length * dotMetrics(target).cell > fillW) target -= 0.25;
          pitch = Math.min(pitch, Math.max(1.0, target));
          m = dotMetrics(pitch);
        }
        const cols = p.n || Math.max(0, Math.floor(fillW / m.cell));
        if (cols > 0) drawDotMatrix(ctx, p.s, cols, x, mid - (7 * m.pitch) / 2, pitch, p.c || VFD_CYAN, p.off, dpr);
        return p.n ? this.partWidth(ctx, p, 0) : fillW;
      }
      case "ann": {
        const tw = ctx.measureText(p.s).width;
        const bw = tw + (p.box === false ? 4 : 8);
        const bh = Math.min(h - 5, 13);
        const col = p.on ? (p.c || VFD_CYAN) : OFF_PHOSPHOR;
        if (p.box !== false) {
          if (p.on) {
            ctx.globalAlpha = 52 / 255;
            ctx.strokeStyle = col;
            ctx.lineWidth = 2.2;
            ctx.strokeRect(x + 0.5, mid - bh / 2 + 0.5, bw - 1, bh - 1);
            ctx.globalAlpha = 1;
          }
          ctx.strokeStyle = col;
          ctx.lineWidth = 0.8;
          ctx.strokeRect(x + 0.5, mid - bh / 2 + 0.5, bw - 1, bh - 1);
        }
        ctx.fillStyle = col;
        ctx.fillText(p.s, x + (bw - tw) / 2, mid + 0.5);
        return bw + 3;
      }
      case "lbl": {
        ctx.fillStyle = p.c || VFD_LABEL;
        ctx.fillText(p.s, x, mid + 0.5);
        return ctx.measureText(p.s).width + 5;
      }
      case "gap": return p.w;
      default: return 0;
    }
  }
}
