// Minimal RFC 3629 UTF-8 TextDecoder/TextEncoder fallback for AudioWorkletGlobalScope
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
        const b0 = u8[i];
        if (b0 < 0x80) {
          s += String.fromCharCode(b0);
        } else if (b0 >= 0xC2 && b0 <= 0xDF && i + 1 < u8.length && (u8[i + 1] & 0xC0) === 0x80) {
          s += String.fromCharCode(((b0 & 0x1F) << 6) | (u8[i + 1] & 0x3F));
          i += 1;
        } else if (
          b0 >= 0xE0 && b0 <= 0xEF &&
          i + 2 < u8.length &&
          (u8[i + 1] & 0xC0) === 0x80 &&
          (u8[i + 2] & 0xC0) === 0x80
        ) {
          const cp = ((b0 & 0x0F) << 12) | ((u8[i + 1] & 0x3F) << 6) | (u8[i + 2] & 0x3F);
          if (cp >= 0x800 && (cp < 0xD800 || cp > 0xDFFF)) {
            s += String.fromCharCode(cp);
            i += 2;
          } else {
            s += "\uFFFD";
          }
        } else if (
          b0 >= 0xF0 && b0 <= 0xF4 &&
          i + 3 < u8.length &&
          (u8[i + 1] & 0xC0) === 0x80 &&
          (u8[i + 2] & 0xC0) === 0x80 &&
          (u8[i + 3] & 0xC0) === 0x80
        ) {
          const cp =
            ((b0 & 0x07) << 18) |
            ((u8[i + 1] & 0x3F) << 12) |
            ((u8[i + 2] & 0x3F) << 6) |
            (u8[i + 3] & 0x3F);
          if (cp >= 0x10000 && cp <= 0x10FFFF) {
            s += String.fromCodePoint(cp);
            i += 3;
          } else {
            s += "\uFFFD";
          }
        } else {
          // Invalid leading or truncated sequence: emit U+FFFD and advance only 1 byte.
          s += "\uFFFD";
        }
      }
      return s;
    }
  };
}
if (typeof globalThis.TextEncoder === "undefined") {
  globalThis.TextEncoder = class {
    encode(str) {
      const s = String(str ?? "");
      const out = [];
      for (let i = 0; i < s.length; i++) {
        let cp = s.codePointAt(i);
        if (cp > 0xFFFF) i++;
        else if (cp >= 0xD800 && cp <= 0xDFFF) cp = 0xFFFD; // unpaired UTF-16 surrogate
        if (cp < 0x80) {
          out.push(cp);
        } else if (cp < 0x800) {
          out.push(0xC0 | (cp >> 6), 0x80 | (cp & 0x3F));
        } else if (cp < 0x10000) {
          out.push(0xE0 | (cp >> 12), 0x80 | ((cp >> 6) & 0x3F), 0x80 | (cp & 0x3F));
        } else {
          out.push(
            0xF0 | (cp >> 18),
            0x80 | ((cp >> 12) & 0x3F),
            0x80 | ((cp >> 6) & 0x3F),
            0x80 | (cp & 0x3F)
          );
        }
      }
      return new Uint8Array(out);
    }
  };
}
