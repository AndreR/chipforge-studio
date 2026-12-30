// AudioWorkletProcessor running the single-threaded chipforge_sng_wasm module.
// Pre-allocates all WASM scratch buffers and a recycled telemetry buffer pool once
// so process() performs zero steady-state heap allocations.
import "./text-polyfill.js";
import initWasm, { WasmSngPlayer } from "./pkg/chipforge_sng_wasm.js";

const MAX_CHIPS = 3;
const MAX_VOICES = 9;
const REGS_PER_CHIP = 25;
const SCOPE_RING_LEN = 4096; // must match chipforge_sid_core::sng_player::SCOPE_RING_LEN
// ~16 ms visible scope window plus 50 % headroom for rising-edge trigger search on the main thread.
const SCOPE_VIEW_SEC = 0.016;
const TELEMETRY_POOL_SIZE = 12;

class ChipForgeSngProcessor extends AudioWorkletProcessor {
  constructor() {
    super();
    this.player = null;
    this.ready = false;
    this.playing = false;
    this.ended = false;
    this.lastSeq = 0;
    this.blockL = new Float32Array(128);
    this.blockR = new Float32Array(128);
    this.scopeView = Math.round(sampleRate * SCOPE_VIEW_SEC);
    this.scopeLen = Math.min(SCOPE_RING_LEN, Math.round(this.scopeView * 1.5));
    this.chipRegView = new Uint8Array(REGS_PER_CHIP);
    this.scopeTmp = new Float32Array(this.scopeLen);
    this.telemetryPool = [];
    for (let i = 0; i < TELEMETRY_POOL_SIZE; i++) {
      this.telemetryPool.push({
        regs: new Uint8Array(MAX_CHIPS * REGS_PER_CHIP),
        scopes: new Float32Array(MAX_VOICES * this.scopeLen),
        buses: new Float32Array(MAX_CHIPS * this.scopeLen),
        cutoffHz: new Float32Array(MAX_CHIPS),
        insts: new Uint8Array(MAX_VOICES),
        pats: new Uint8Array(MAX_VOICES)
      });
    }
    this.telemetryAccum = 0;
    this.telemetryInterval = Math.max(1, Math.round(sampleRate / 30));
    // DSP load estimate: Date.now() ms ticks inside render() are an unbiased sampler of render time.
    this.busyMs = 0;
    this.busyFrames = 0;
    this.dspLoad = 0;

    this.port.onmessage = (ev) => this._handleMessage(ev.data);
  }

  async _handleMessage(msg) {
    const loadId = msg.loadId ?? 0;
    try {
      if (typeof msg.seq === "number" && msg.seq > this.lastSeq) {
        this.lastSeq = msg.seq;
      }
      switch (msg.type) {
        case "recycle": {
          if (
            msg.regs instanceof Uint8Array &&
            msg.scopes instanceof Float32Array &&
            msg.buses instanceof Float32Array &&
            msg.cutoffHz instanceof Float32Array &&
            msg.insts instanceof Uint8Array &&
            msg.pats instanceof Uint8Array &&
            this.telemetryPool.length < TELEMETRY_POOL_SIZE
          ) {
            this.telemetryPool.push({
              regs: msg.regs,
              scopes: msg.scopes,
              buses: msg.buses,
              cutoffHz: msg.cutoffHz,
              insts: msg.insts,
              pats: msg.pats
            });
          }
          break;
        }
        case "init": {
          await initWasm({ module_or_path: msg.wasmBytes });
          this.player = new WasmSngPlayer(sampleRate);
          this.ready = true;
          this.port.postMessage({ type: "ready", sampleRate, scopeView: this.scopeView, scopeLen: this.scopeLen });
          break;
        }
        case "load": {
          if (!this.player) return;
          const sub = typeof msg.subtune === "number" ? msg.subtune | 0 : -1;
          const json = this.player.load_song(new Uint8Array(msg.bytes), sub);
          this.ended = false;
          this.playing = Boolean(msg.autoPlay);
          this._sendLoaded(json, loadId);
          break;
        }
        case "subtune": {
          if (!this.player) return;
          const json = this.player.set_subtune(msg.subtune || 0);
          this.ended = false;
          this._sendLoaded(json, 0);
          break;
        }
        case "play":
          if (msg.value && this.ended && this.player) {
            this.player.seek_row(0);
            this.player.seek_sec(0);
            this.ended = false;
          }
          this.playing = Boolean(msg.value);
          this._sendState();
          this._sendTelemetry();
          break;
        case "seek":
          if (this.player) {
            this.player.seek_row(msg.row | 0);
            this.ended = false;
            this._sendState();
            this._sendTelemetry();
          }
          break;
        case "seekSec":
          if (this.player) {
            this.player.seek_sec(Number(msg.sec) || 0);
            this.ended = false;
            this._sendState();
            this._sendTelemetry();
          }
          break;
        case "loop":
          if (this.player) this.player.set_loop(Boolean(msg.enabled), msg.startRow | 0, msg.endRow | 0);
          break;
        case "loopSec":
          if (this.player) {
            this.player.set_loop_sec(Boolean(msg.enabled), Number(msg.startSec) || 0, Number(msg.endSec) || 0);
          }
          break;
        case "durationSec":
          if (this.player) this.player.set_duration_sec(Number(msg.sec) || 180);
          break;
        case "chipModel":
          if (this.player) {
            this.player.set_chip_is_6581(msg.chipIdx | 0, Boolean(msg.is6581));
            this._sendTelemetry();
          }
          break;
        case "ntsc":
          if (this.player) {
            this.player.set_ntsc(Boolean(msg.isNtsc));
            this._sendTiming();
            this._sendTelemetry();
          }
          break;
        case "multispeed":
          if (this.player) {
            this.player.set_multispeed(msg.ms | 0);
            this._sendTiming();
            this._sendTelemetry();
          }
          break;
        case "stereo":
          if (this.player) this.player.set_stereo_mode(msg.mode | 0);
          break;
        case "mute":
          if (this.player) this.player.set_mute_mask(msg.mask & 0x1ff);
          break;
      }
    } catch (err) {
      this.port.postMessage({ type: "error", message: String(err), loadId });
    }
  }

  _rowSecs() {
    const secs = new Float32Array(this.player.get_total_rows() + 1);
    this.player.get_row_start_secs(secs);
    return secs;
  }

  _sendLoaded(json, loadId) {
    const rowSecs = this._rowSecs();
    const rollData = this.player.get_piano_roll_data();
    this.port.postMessage(
      { type: "loaded", loadId, seq: this.lastSeq, meta: JSON.parse(json), playing: this.playing, rowSecs, rollData },
      [rowSecs.buffer, rollData.buffer]
    );
    this._sendTelemetry();
  }

  _sendTiming() {
    const rowSecs = this._rowSecs();
    const rollData = this.player.get_piano_roll_data();
    this.port.postMessage({ type: "timing", rowSecs, rollData }, [rowSecs.buffer, rollData.buffer]);
  }

  _sendState() {
    if (!this.player) return;
    this.port.postMessage({
      type: "state",
      t: currentTime,
      seq: this.lastSeq,
      playing: this.playing,
      ended: this.ended,
      row: this.player.get_playhead_row(),
      totalRows: this.player.get_total_rows(),
      sec: this.player.get_playhead_sec()
    });
  }

  _sendTelemetry() {
    if (!this.player) return;
    const pkt = this.telemetryPool.pop();
    if (!pkt) return; // Backpressure: wait for main thread to recycle buffers (zero allocs)
    const numSids = Math.min(MAX_CHIPS, this.player.get_num_sids());
    const numVoices = numSids * 3;
    const len = this.scopeLen;
    const { regs, scopes, buses, cutoffHz, insts, pats } = pkt;
    for (let c = 0; c < numSids; c++) {
      this.player.get_chip_regs(c, this.chipRegView);
      regs.set(this.chipRegView, c * REGS_PER_CHIP);
      this.player.get_chip_bus_scope(c, this.scopeTmp);
      buses.set(this.scopeTmp, c * len);
      cutoffHz[c] = this.player.get_chip_cutoff_hz(c);
    }
    for (let v = 0; v < numVoices; v++) {
      this.player.get_voice_scope(v, this.scopeTmp);
      scopes.set(this.scopeTmp, v * len);
    }
    this.player.get_voice_insts(insts);
    this.player.get_voice_pats(pats);
    this.port.postMessage(
      {
        type: "telemetry",
        t: currentTime,
        seq: this.lastSeq,
        dspLoad: this.dspLoad,
        playing: this.playing,
        ended: this.ended,
        row: this.player.get_playhead_row(),
        totalRows: this.player.get_total_rows(),
        sec: this.player.get_playhead_sec(),
        frameCount: this.player.get_frame_count(),
        effectiveHz: this.player.get_effective_hz(),
        numSids,
        regs,
        scopes,
        buses,
        cutoffHz,
        insts,
        pats
      },
      [regs.buffer, scopes.buffer, buses.buffer, cutoffHz.buffer, insts.buffer, pats.buffer]
    );
  }

  process(_inputs, outputs) {
    const out = outputs[0];
    if (!out || out.length === 0) return true;
    const outL = out[0];
    const outR = out.length > 1 ? out[1] : null;
    const frames = outL.length;

    if (!this.ready || !this.player || !this.playing) {
      outL.fill(0);
      if (outR) outR.fill(0);
      return true;
    }

    const t0 = Date.now();
    try {
      if (frames === 128) {
        const alive = this.player.render(this.blockL, this.blockR);
        outL.set(this.blockL);
        if (outR) outR.set(this.blockR);
        if (!alive) {
          this.playing = false;
          this.ended = true;
          this._sendState();
          this._sendTelemetry();
          return true;
        }
      } else {
        let off = 0;
        while (off < frames) {
          const n = Math.min(128, frames - off);
          const lView = n === 128 ? this.blockL : this.blockL.subarray(0, n);
          const rView = n === 128 ? this.blockR : this.blockR.subarray(0, n);
          const alive = this.player.render(lView, rView);
          outL.set(lView, off);
          if (outR) outR.set(rView, off);
          off += n;
          if (!alive) {
            this.playing = false;
            this.ended = true;
            if (off < frames) {
              outL.fill(0, off);
              if (outR) outR.fill(0, off);
            }
            this._sendState();
            this._sendTelemetry();
            return true;
          }
        }
      }
    } catch (err) {
      this.playing = false;
      outL.fill(0);
      if (outR) outR.fill(0);
      this.port.postMessage({ type: "error", message: `Audio engine trap: ${String(err)}`, loadId: 0 });
      this._sendState();
      this._sendTelemetry();
      return true;
    }

    this.busyMs += Date.now() - t0;
    this.busyFrames += frames;
    if (this.busyFrames >= sampleRate) {
      this.dspLoad = this.busyMs / ((this.busyFrames / sampleRate) * 1000);
      this.busyMs = 0;
      this.busyFrames = 0;
    }

    this.telemetryAccum += frames;
    if (this.telemetryAccum >= this.telemetryInterval) {
      this.telemetryAccum -= this.telemetryInterval;
      this._sendTelemetry();
    }
    return true;
  }
}

registerProcessor("chipforge-sng-processor", ChipForgeSngProcessor);
