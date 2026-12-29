// Minimal UTF-8 TextDecoder/TextEncoder fallback for AudioWorkletGlobalScope
// on browsers that omit them. Imported before wasm-bindgen ES module glue.
if (typeof globalThis.TextDecoder === "undefined") {
  globalThis.TextDecoder = class {
    decode(bytes) {
      if (!bytes) return "";
      const u8 = bytes instanceof Uint8Array
        ? bytes
        : new Uint8Array(bytes.buffer, bytes.byteOffset, bytes.byteLength);
      let s = "";
      for (let i = 0; i < u8.length; i++) {
        const b = u8[i];
        if (b < 0x80) s += String.fromCharCode(b);
        else if (b < 0xE0 && i + 1 < u8.length) {
          s += String.fromCharCode(((b & 0x1F) << 6) | (u8[++i] & 0x3F));
        } else if (b < 0xF0 && i + 2 < u8.length) {
          s += String.fromCharCode(((b & 0x0F) << 12) | ((u8[++i] & 0x3F) << 6) | (u8[++i] & 0x3F));
        } else {
          s += "?";
          i += 3;
        }
      }
      return s;
    }
  };
}
if (typeof globalThis.TextEncoder === "undefined") {
  globalThis.TextEncoder = class {
    encode(str) {
      const out = [];
      for (let i = 0; i < str.length; i++) {
        const c = str.charCodeAt(i);
        out.push(c < 0x80 ? c : 0x3F);
      }
      return new Uint8Array(out);
    }
  };
}
