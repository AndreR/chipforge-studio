// AudioWorkletProcessor running the single-threaded chipforge_sng_wasm module.
// Pre-allocates all scratch buffers once to avoid GC/allocations inside process().
import "./text-polyfill.js";
import initWasm, { WasmSngPlayer } from "./pkg/chipforge_sng_wasm.js";

const SCOPE_LEN = 128;
const MAX_CHIPS = 3;
const MAX_VOICES = 9;
const REGS_PER_CHIP = 25;

class ChipForgeSngProcessor extends AudioWorkletProcessor {
  constructor() {
    super();
    this.player = null;
    this.ready = false;
    this.playing = false;
    this.blockL = new Float32Array(128);
    this.blockR = new Float32Array(128);
    this.regsBuf = new Uint8Array(MAX_CHIPS * REGS_PER_CHIP);
    this.chipRegView = new Uint8Array(REGS_PER_CHIP);
    this.scopeBuf = new Float32Array(MAX_VOICES * SCOPE_LEN);
    this.voiceScopeView = new Float32Array(SCOPE_LEN);
    this.telemetryAccum = 0;
    this.telemetryInterval = Math.max(1, Math.round(sampleRate / 30));

    this.port.onmessage = (ev) => this._handleMessage(ev.data);
  }

  async _handleMessage(msg) {
    try {
      switch (msg.type) {
        case "init": {
          await initWasm({ module_or_path: msg.wasmBytes });
          this.player = new WasmSngPlayer(sampleRate);
          this.ready = true;
          this.port.postMessage({ type: "ready" });
          break;
        }
        case "load": {
          if (!this.player) return;
          const bytes = new Uint8Array(msg.bytes);
          const json = this.player.load_sng(bytes, msg.subtune || 0);
          this.playing = Boolean(msg.autoPlay);
          this.port.postMessage({ type: "loaded", meta: JSON.parse(json), playing: this.playing });
          this._sendTelemetry();
          break;
        }
        case "subtune": {
          if (!this.player) return;
          const json = this.player.set_subtune(msg.subtune || 0);
          this.port.postMessage({ type: "loaded", meta: JSON.parse(json), playing: this.playing });
          this._sendTelemetry();
          break;
        }
        case "play":
          this.playing = Boolean(msg.value);
          this._sendTelemetry();
          break;
        case "seek":
          if (this.player) {
            this.player.seek_row(msg.row | 0);
            this._sendTelemetry();
          }
          break;
        case "loop":
          if (this.player) {
            this.player.set_loop(Boolean(msg.enabled), msg.startRow | 0, msg.endRow | 0);
          }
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
            this.port.postMessage({ type: "duration", durationSec: this.player.get_duration_sec() });
            this._sendTelemetry();
          }
          break;
        case "multispeed":
          if (this.player) {
            this.player.set_multispeed(msg.ms | 0);
            this.port.postMessage({ type: "duration", durationSec: this.player.get_duration_sec() });
            this._sendTelemetry();
          }
          break;
        case "stereo":
          if (this.player) {
            this.player.set_stereo_mode(msg.mode | 0);
          }
          break;
        case "mute":
          if (this.player) {
            this.player.set_mute_mask(msg.mask & 0x1ff);
          }
          break;
      }
    } catch (err) {
      this.port.postMessage({ type: "error", message: String(err) });
    }
  }

  _sendTelemetry() {
    if (!this.player) return;
    const numSids = Math.min(MAX_CHIPS, this.player.get_num_sids());
    for (let c = 0; c < numSids; c++) {
      this.player.get_chip_regs(c, this.chipRegView);
      this.regsBuf.set(this.chipRegView, c * REGS_PER_CHIP);
    }
    const numVoices = numSids * 3;
    for (let v = 0; v < numVoices; v++) {
      this.player.get_voice_scope(v, this.voiceScopeView);
      this.scopeBuf.set(this.voiceScopeView, v * SCOPE_LEN);
    }
    this.port.postMessage({
      type: "telemetry",
      playing: this.playing,
      row: this.player.get_playhead_row(),
      totalRows: this.player.get_total_rows(),
      sec: this.player.get_playhead_sec(),
      durationSec: this.player.get_duration_sec(),
      numSids,
      regs: this.regsBuf.slice(0, numSids * REGS_PER_CHIP),
      scopes: this.scopeBuf.slice(0, numVoices * SCOPE_LEN)
    });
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

    if (frames === 128) {
      const alive = this.player.render(this.blockL, this.blockR);
      outL.set(this.blockL);
      if (outR) outR.set(this.blockR);
      if (!alive) {
        this.playing = false;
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
          if (off < frames) {
            outL.fill(0, off);
            if (outR) outR.fill(0, off);
          }
          this._sendTelemetry();
          return true;
        }
      }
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
