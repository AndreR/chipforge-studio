// Dedicated module worker running offline BS.1770 LUFS loudness scans via chipforge_sng_wasm
// so normalization analysis never stalls the main UI thread or AudioWorklet.
import initWasm, { analyze_song_loudness } from "./pkg/chipforge_sng_wasm.js";

let ready = false;
let initPromise = null;

self.onmessage = async (ev) => {
  const msg = ev.data;
  if (!msg) return;
  try {
    if (msg.type === "init") {
      if (!initPromise) {
        initPromise = initWasm({ module_or_path: msg.wasmBytes }).then(() => {
          ready = true;
        });
      }
      await initPromise;
      self.postMessage({ type: "ready" });
      return;
    }
    if (msg.type === "analyze") {
      if (initPromise) await initPromise;
      if (!ready) return;
      const json = analyze_song_loudness(
        new Uint8Array(msg.bytes),
        msg.subtune | 0,
        msg.chipMask & 0x7,
        msg.ms | 0,
        msg.ntsc | 0,
        msg.stereo | 0,
        Number(msg.durationSec) || 180
      );
      const data = JSON.parse(json);
      self.postMessage({ type: "result", jobId: msg.jobId, ...data });
    }
  } catch (err) {
    self.postMessage({ type: "error", jobId: msg.jobId ?? 0, message: String(err) });
  }
};
