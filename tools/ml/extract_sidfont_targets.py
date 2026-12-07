#!/usr/bin/env python3
"""
Round 3 Extractor:
Produces 3 zero-leakage training files in %TEMP%\cf_ml\:
1. hvsc_priors.bin       : 22-float multi-row WT targets from HVSC + Medieval + 112 disjoint GM banks
2. sf2_train_specs.bin   : Loss-weighted 1V (MuseScore + FluidR3) specs across 112 disjoint GM programs
3. layer2_specs.bin      : Loss-weighted Cross-SID 2V (Layer0, Layer1) specs across 112 disjoint GM programs
Strictly excludes all 16 holdout GM programs: {0, 4, 6, 11, 16, 19, 24, 33, 40, 48, 56, 65, 73, 80, 81, 88}.
"""

import argparse
import json
import math
import os
import struct
import zipfile
from pathlib import Path

MAGIC = 0x43464D4C
MAGIC_CFBK = 0x4B424643  # "CFBK" (SidFontBucketStore FormatVersion 3)
SIDSEEDS_FORMAT_VERSION = 3
SIDSEEDS_MAX_RECORDS = 1_000_000
SIDSEEDS_MAX_PAYLOAD = 1_000_000
NATIVE_GENOME_STRUCT = struct.Struct("<9BBbB16B16BHBbBBHffiBbH16B16BfB3B")  # 108 bytes
NATIVE_FILTER_STRUCT = struct.Struct("<7B2b7Bb16B16B")  # 49 bytes
N_TGT = 22
HOLDOUT_GM = {0, 4, 6, 11, 16, 19, 24, 33, 40, 48, 56, 65, 73, 80, 81, 88}

WAVE_LUT = [0x11, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81, 0x17, 0x43]
REG_TO_MIDI = {"low": 48, "mid": 60, "high": 72}
VEL_TO_MIDI = {"soft": 64, "med": 100, "loud": 124}
SIDSEEDS_REG_TO_MIDI = {"low": 48, "mid": 60, "high": 79}
SIDSEEDS_VEL_TO_MIDI = {"soft": 64, "mid": 100, "med": 100, "hard": 124, "loud": 124}
SIDSEEDS_DUR_TO_GATE = {"short": 0.20, "long": 0.80, "sustained": 0.95}


def nearest_wave_cls(w: int) -> int:
    if w in WAVE_LUT:
        return WAVE_LUT.index(w)
    hi = w & 0xF0
    for idx, cand in enumerate(WAVE_LUT[:8]):
        if (cand & 0xF0) == hi:
            return idx
    return 3


def nearest_filt_cls(mode: int) -> int:
    m = mode & 0x70
    if m == 0x30:
        return 4  # LP+BP
    if m == 0x50:
        return 5  # Notch
    if m & 0x10:
        return 1  # LP
    if m & 0x20:
        return 2  # BP
    if m & 0x40:
        return 3  # HP
    return 1


def encode_layer_to_target(layer: dict, ms_scale: int) -> list[float] | None:
    g = layer.get("genome")
    if not g:
        return None
    wt_rows = g.get("wt_rows") or []

    # Extract ordered stages: (wave, note_offset, delay_ticks_after)
    stages = []
    for r in wt_rows:
        w = int(r.get("wave", 0))
        n = int(r.get("note", 0))
        if w >= 0x10 and w < 0xF0:
            note_off = 0
            if n < 0x60:
                note_off = n if n < 48 else 0
            elif n >= 0x80 and n <= 0xDF:
                note_off = n - 0x80
            stages.append([w, note_off, 0])
        elif 1 <= w <= 0x0F and stages:
            stages[-1][2] += w

    if not stages:
        return None

    att_w = stages[0][0]
    att_t = 0.0
    mid_w = stages[0][0]
    mid_off = 0
    mid_t = 0.0
    sust_w = stages[-1][0]

    if len(stages) >= 3:
        att_w = stages[0][0]
        att_t = min(max(stages[0][2] / max(ms_scale, 1), 1.0), 4.0) / 4.0
        mid_w = stages[1][0]
        mid_off = stages[1][1]
        mid_t = min(max(stages[1][2] / max(ms_scale, 1), 1.0), 6.0) / 6.0
        sust_w = stages[-1][0]
    elif len(stages) == 2:
        if stages[0][0] != stages[1][0] or stages[0][1] != 0:
            att_w = stages[0][0]
            att_t = min(max(stages[0][2] / max(ms_scale, 1), 1.0), 4.0) / 4.0
            if stages[0][1] != 0:
                mid_w = stages[0][0]
                mid_off = stages[0][1]
                mid_t = min(max(stages[0][2] / max(ms_scale, 1), 1.0), 6.0) / 6.0
            sust_w = stages[1][0]

    wt_loop_flag = 1.0 if int(g.get("wt_loop", -1)) >= 0 else 0.0
    mid_off_norm = min(max((mid_off + 12) / 36.0, 0.0), 1.0)

    ad = int(g.get("ad", 0x09))
    sr = int(g.get("sr", 0xA0))
    att = ((ad >> 4) & 0xF) / 15.0
    dec = (ad & 0xF) / 15.0
    sus = ((sr >> 4) & 0xF) / 15.0
    rel = (sr & 0xF) / 15.0

    pt_init = min(max((int(g.get("pt_init", 0x0800)) - 0x0100) / (0x0F00 - 0x0100), 0.0), 1.0)
    pt_att_delta = min(max(int(g.get("pt_att_delta", 0)) / 32.0, -1.0), 1.0)
    has_vib = 1.0 if int(g.get("has_vib", 0)) != 0 else 0.0
    rm_ratio = min(max((float(g.get("ring_mod_ratio", 1.498)) - 0.5) / 2.5, 0.0), 1.0)

    filt = layer.get("filter") or {}
    if int(filt.get("enabled", 0)) != 0:
        filt_cls = float(nearest_filt_cls(int(filt.get("mode", 0x90))))
        filt_cut = min(max(int(filt.get("cutoff", 0x48)) / 255.0, 0.0), 1.0)
        filt_res = min(max(int(filt.get("res", 0)) / 15.0, 0.0), 1.0)
        filt_ticks = min(max((int(filt.get("env_ticks", 0)) / max(ms_scale, 1)) / 40.0, 0.0), 1.0)
        filt_step = min(max(int(filt.get("env_step", 0)) / 16.0, -1.0), 1.0)
    else:
        filt_cls, filt_cut, filt_res, filt_ticks, filt_step = 0.0, 0.5, 0.0, 0.0, 0.0

    detune_cents = min(max(float(layer.get("detune_cents", 0.0)) / 25.0, -1.0), 1.0)
    layer_vol = min(max(float(layer.get("layer_vol", 15)) / 15.0, 0.0), 1.0)

    return [
        float(nearest_wave_cls(sust_w)),  # 0
        att, dec, sus, rel,               # 1..4
        pt_init,                          # 5
        pt_att_delta,                     # 6
        has_vib,                          # 7
        rm_ratio,                         # 8
        filt_cls,                         # 9
        filt_cut,                         # 10
        filt_res,                         # 11
        filt_ticks,                       # 12
        filt_step,                        # 13
        float(nearest_wave_cls(att_w)),   # 14
        att_t,                            # 15
        float(nearest_wave_cls(mid_w)),   # 16
        mid_off_norm,                     # 17
        mid_t,                            # 18
        wt_loop_flag,                     # 19
        detune_cents,                     # 20
        layer_vol,                        # 21
    ]


def _map_native_wave(w: int) -> int:
    """Normalize RingMod/Sync wave bits onto WAVE_LUT representatives (0x17, 0x43)."""
    if w in WAVE_LUT:
        return w
    if (w & 0xF0) == 0x10 and (w & 0x06) != 0:
        return 0x17
    if (w & 0xF0) == 0x40 and (w & 0x02) != 0:
        return 0x43
    return w


def encode_native_to_target(
    g_bytes: bytes,
    f_bytes: bytes,
    ms_scale: int,
    detune_cents: float = 0.0,
    layer_vol: int = 15,
) -> list[float] | None:
    """Convert raw NativeSidGenome (108B) + NativeFilterSpec (49B) into a 22-float target."""
    if len(g_bytes) != NATIVE_GENOME_STRUCT.size or len(f_bytes) != NATIVE_FILTER_STRUCT.size:
        return None
    g = NATIVE_GENOME_STRUCT.unpack(g_bytes)
    flt = NATIVE_FILTER_STRUCT.unpack(f_bytes)

    wt_len = min(max(int(g[9]), 0), 16)
    wt_rows = [{"wave": _map_native_wave(int(g[12 + i])), "note": int(g[28 + i])} for i in range(wt_len)]
    rm_ratio = float(g[50])
    if not math.isfinite(rm_ratio):
        rm_ratio = 1.498

    layer = {
        "detune_cents": float(detune_cents),
        "layer_vol": int(layer_vol),
        "genome": {
            "ad": int(g[0]),
            "sr": int(g[1]),
            "has_vib": int(g[5]),
            "wt_loop": int(g[10]),
            "wt_rows": wt_rows,
            "pt_init": int(g[44]),
            "pt_att_delta": int(g[46]),
            "ring_mod_ratio": rm_ratio,
        },
        "filter": {
            "enabled": int(flt[0]),
            "mode": int(flt[1]),
            "cutoff": int(flt[2]),
            "res": int(flt[3]),
            "env_ticks": int(flt[6]),
            "env_step": int(flt[7]),
        },
    }
    return encode_layer_to_target(layer, ms_scale)


def _normalize_bucket_key(key: str) -> str:
    if not key or not key.strip():
        return key
    sep = key.find("|")
    if sep <= 0:
        return key
    rest = key[sep + 1 :]
    if "|" not in rest:
        return key
    return f"{key[:sep]}|{rest.replace('|', '/')}"


def _infer_ms_scale(path: Path) -> int:
    name = path.stem.lower()
    if "_4x" in name:
        return 4
    if "_2x" in name:
        return 2
    return 1


class _BinReader:
    """Minimal safe reader matching C# BinaryReader / SidFontBucketStore FormatVersion 3."""

    def __init__(self, data: bytes):
        self.data = data
        self.pos = 0
        self.length = len(data)

    def remaining(self) -> int:
        return self.length - self.pos

    def read_fmt(self, fmt: str) -> tuple:
        sz = struct.calcsize(fmt)
        if self.remaining() < sz:
            raise ValueError(f"Unexpected EOF reading {fmt} at {self.pos}/{self.length}")
        res = struct.unpack_from(fmt, self.data, self.pos)
        self.pos += sz
        return res

    def read_count(self, min_bytes_per_item: int) -> int:
        if self.remaining() < 4:
            raise ValueError(f"Unexpected EOF reading count at {self.pos}/{self.length}")
        count = struct.unpack_from("<i", self.data, self.pos)[0]
        self.pos += 4
        if count < 0 or count > SIDSEEDS_MAX_RECORDS:
            raise ValueError(f"Invalid record count {count}")
        if count * min_bytes_per_item > self.remaining():
            raise ValueError(f"Record count {count} exceeds remaining bytes {self.remaining()}")
        return count

    def read_string(self) -> str:
        byte_len = 0
        shift = 0
        while True:
            if self.remaining() < 1 or shift >= 35:
                raise ValueError(f"Invalid string length prefix at {self.pos}")
            b = self.data[self.pos]
            self.pos += 1
            if shift == 28 and (b & 0xF8) != 0:
                raise ValueError(f"String length prefix overflow at {self.pos}")
            byte_len |= (b & 0x7F) << shift
            if (b & 0x80) == 0:
                break
            shift += 7
        if byte_len > SIDSEEDS_MAX_PAYLOAD or byte_len > self.remaining():
            raise ValueError(f"String byte length {byte_len} out of bounds")
        if byte_len == 0:
            return ""
        raw = self.data[self.pos : self.pos + byte_len]
        self.pos += byte_len
        return raw.decode("utf-8")

    def read_payload(self) -> bytes:
        if self.remaining() < 4:
            raise ValueError(f"Unexpected EOF reading payload length at {self.pos}")
        expected_len = struct.unpack_from("<i", self.data, self.pos)[0]
        self.pos += 4
        if expected_len < 0 or expected_len > SIDSEEDS_MAX_PAYLOAD or expected_len > self.remaining():
            raise ValueError(f"Invalid payload length {expected_len}")
        if expected_len == 0:
            return b""
        raw = self.data[self.pos : self.pos + expected_len]
        self.pos += expected_len
        return raw

    def read_consumed_map(self) -> dict[str, set[int]]:
        result: dict[str, set[int]] = {}
        n_buckets = self.read_count(min_bytes_per_item=5)
        for _ in range(n_buckets):
            key = _normalize_bucket_key(self.read_string())
            hash_count = self.read_count(min_bytes_per_item=8)
            if hash_count == 0:
                continue
            hashes = self.read_fmt(f"<{hash_count}Q")
            result.setdefault(key, set()).update(hashes)
        return result


def read_sidseeds_v3(path: Path) -> tuple[dict[str, list], dict[str, list]]:
    """
    Parse a SidFontBucketStore FormatVersion 3 (.sidseeds) binary file.
    Returns (buckets, multi_buckets), sorted by ascending score and filtered against consumed sets.
    """
    data = path.read_bytes()
    if len(data) < 28:
        raise ValueError(f"File too small for FormatVersion 3 .sidseeds: {path}")

    r = _BinReader(data)
    magic, version, _next_seed_offset = r.read_fmt("<IIQ")
    if magic != MAGIC_CFBK:
        raise ValueError(f"Invalid .sidseeds magic {hex(magic)} in {path} (expected {hex(MAGIC_CFBK)})")
    if version != SIDSEEDS_FORMAT_VERSION:
        raise ValueError(f"Unsupported .sidseeds version {version} in {path} (expected {SIDSEEDS_FORMAT_VERSION})")

    consumed_by_bucket = r.read_consumed_map()

    bucket_count = r.read_count(min_bytes_per_item=5)
    buckets: dict[str, list] = {}
    g_sz = NATIVE_GENOME_STRUCT.size
    f_sz = NATIVE_FILTER_STRUCT.size
    for _ in range(bucket_count):
        key = _normalize_bucket_key(r.read_string())
        entry_count = r.read_count(min_bytes_per_item=22)
        consumed_set = consumed_by_bucket.get(key)
        lst = buckets.setdefault(key, [])
        for _ in range(entry_count):
            score, patch_hash, is_rm, is_consumed = r.read_fmt("<fQ??")
            g_bytes = r.read_payload()
            f_bytes = r.read_payload()
            if len(g_bytes) != g_sz or len(f_bytes) != f_sz or math.isnan(score):
                raise ValueError(f"Invalid bucket entry in {path} ({key})")
            if not is_consumed and (consumed_set is None or patch_hash not in consumed_set):
                lst.append((float(score), int(patch_hash), bool(is_rm), g_bytes, f_bytes))

    for key in list(buckets.keys()):
        lst = buckets[key]
        if not lst:
            del buckets[key]
            continue
        lst.sort(key=lambda e: (e[0], e[1]))
        seen_hashes: set[int] = set()
        deduped = []
        for e in lst:
            if e[1] not in seen_hashes:
                seen_hashes.add(e[1])
                deduped.append(e)
        buckets[key] = deduped

    multi_count = r.read_count(min_bytes_per_item=5)
    multi_buckets: dict[str, list] = {}
    for _ in range(multi_count):
        mkey = _normalize_bucket_key(r.read_string())
        m_entries = r.read_count(min_bytes_per_item=39)
        mlist = multi_buckets.setdefault(mkey, [])
        for _ in range(m_entries):
            voices, vol2, vol3, score, combo_hash = r.read_fmt("<3BfQ")
            if voices not in (2, 3) or math.isnan(score):
                raise ValueError(f"Invalid multi-bucket entry in {path} ({mkey})")
            g1 = r.read_payload()
            f1 = r.read_payload()
            g2 = r.read_payload()
            f2 = r.read_payload()
            g3 = r.read_payload()
            f3 = r.read_payload()
            if len(g1) != g_sz or len(f1) != f_sz or len(g2) != g_sz or len(f2) != f_sz:
                raise ValueError(f"Invalid 2V payload sizes in {path} ({mkey})")
            if voices == 3:
                if len(g3) != g_sz or len(f3) != f_sz:
                    raise ValueError(f"Invalid 3V payload sizes in {path} ({mkey})")
            elif len(g3) != 0 or len(f3) != 0:
                raise ValueError(f"Unexpected 3V payload bytes on 2V entry in {path} ({mkey})")
            mlist.append((int(voices), int(vol2), int(vol3), float(score), int(combo_hash), g1, f1, g2, f2, g3, f3))

    consumed_multi_by_bucket: dict[str, set[int]] = {}
    if r.remaining() > 0:
        consumed_multi_by_bucket = r.read_consumed_map()
    if r.remaining() != 0:
        raise ValueError(f"Trailing {r.remaining()} bytes at end of {path}")

    for mkey in list(multi_buckets.keys()):
        mlist = multi_buckets[mkey]
        cset = consumed_multi_by_bucket.get(mkey)
        if cset:
            mlist = [e for e in mlist if e[4] not in cset]
        if not mlist:
            del multi_buckets[mkey]
            continue
        mlist.sort(key=lambda e: (e[3], e[0], e[4]))
        seen_multi: set[tuple[int, int]] = set()
        deduped = []
        for e in mlist:
            sig = (e[0], e[4])
            if sig not in seen_multi:
                seen_multi.add(sig)
                deduped.append(e)
        multi_buckets[mkey] = deduped

    return buckets, multi_buckets


def _parse_bucket_key(key: str) -> tuple[str, int, int, int, float] | None:
    """Parse 'gm:NNN|reg/dur/vel/trig' or 'perc:NN|reg/dur/vel/trig'."""
    if "|" not in key:
        return None
    entry_id, cell = key.split("|", 1)
    parts = cell.split("/")
    reg = parts[0].lower() if len(parts) >= 1 else "mid"
    dur = parts[1].lower() if len(parts) >= 2 else "long"
    vel_band = parts[2].lower() if len(parts) >= 3 else "mid"
    base_midi = SIDSEEDS_REG_TO_MIDI.get(reg, 60)
    vel = SIDSEEDS_VEL_TO_MIDI.get(vel_band, 100)
    gate = SIDSEEDS_DUR_TO_GATE.get(dur, 0.80)

    if entry_id.startswith("gm:"):
        try:
            gm = int(entry_id[3:])
        except ValueError:
            return None
        if gm < 0 or gm in HOLDOUT_GM:
            return None
        return ("gm", gm, base_midi, vel, gate)
    if entry_id.startswith("perc:"):
        try:
            note = int(entry_id[5:])
        except ValueError:
            return None
        return ("perc", note, base_midi, vel, gate)
    return None


def _score_to_weight(score: float) -> float:
    loss = float(score)
    if not math.isfinite(loss) or loss < 0.0:
        loss = 1.0
    return max(0.10, min(2.0, math.exp(-0.8 * loss)))


def extract_from_sidseeds(
    path: Path,
    hvsc_priors: list,
    sf2_specs: list,
    l2_specs: list,
    seen_progs: set[int],
    top_k: int = 1,
) -> dict[str, int]:
    """
    Export top hits from _buckets (1V Dry, 1V Filtered, RingMod/Sync, Drums)
    and _multiBuckets (2V/3V) in a FormatVersion 3 .sidseeds store.
    """
    ms_scale = _infer_ms_scale(path)
    buckets, multi_buckets = read_sidseeds_v3(path)
    counts = {
        "dry_1v": 0,
        "filtered_1v": 0,
        "ringmod_1v": 0,
        "drums_1v": 0,
        "multi_2v": 0,
        "multi_3v": 0,
        "priors_added": 0,
        "sf2_added": 0,
        "l2_added": 0,
    }
    seen_prior_hashes: set[int] = set()
    k_limit = max(1, int(top_k))

    for key, entries in buckets.items():
        parsed = _parse_bucket_key(key)
        if parsed is None:
            continue
        kind_tag, prog_or_note, base_midi, vel, gate = parsed

        if kind_tag == "perc":
            taken = 0
            for score, patch_hash, _is_rm, g_bytes, f_bytes in entries:
                tgt = encode_native_to_target(g_bytes, f_bytes, ms_scale)
                if tgt is None:
                    continue
                counts["drums_1v"] += 1
                if patch_hash not in seen_prior_hashes:
                    seen_prior_hashes.add(patch_hash)
                    hvsc_priors.append(tgt)
                    counts["priors_added"] += 1
                taken += 1
                if taken >= k_limit:
                    break
            continue

        gm = prog_or_note
        seen_progs.add(gm)
        cat_counts = {"dry": 0, "filtered": 0, "ringmod": 0}
        for score, patch_hash, is_rm, g_bytes, f_bytes in entries:
            filt_enabled = f_bytes[0] != 0
            if is_rm:
                cat = "ringmod"
            elif filt_enabled:
                cat = "filtered"
            else:
                cat = "dry"
            if cat_counts[cat] >= k_limit:
                continue

            tgt = encode_native_to_target(g_bytes, f_bytes, ms_scale)
            if tgt is None:
                continue

            cat_counts[cat] += 1
            if cat == "dry":
                counts["dry_1v"] += 1
            elif cat == "filtered":
                counts["filtered_1v"] += 1
            else:
                counts["ringmod_1v"] += 1

            if patch_hash not in seen_prior_hashes:
                seen_prior_hashes.add(patch_hash)
                hvsc_priors.append(tgt)
                counts["priors_added"] += 1

            weight = _score_to_weight(score)
            for sf2_id in (0, 1):
                sf2_specs.append((int(gm), int(base_midi), float(gate), int(vel), sf2_id, weight, tgt))
                counts["sf2_added"] += 1

            if all(v >= k_limit for v in cat_counts.values()):
                break

    for mkey, mentries in multi_buckets.items():
        parsed = _parse_bucket_key(mkey)
        if parsed is None:
            continue
        kind_tag, prog_or_note, base_midi, vel, gate = parsed
        v_counts = {2: 0, 3: 0}

        for voices, vol2, vol3, score, combo_hash, g1, f1, g2, f2, g3, f3 in mentries:
            if v_counts[voices] >= k_limit:
                continue
            t0 = encode_native_to_target(g1, f1, ms_scale, detune_cents=0.0, layer_vol=15)
            t1 = encode_native_to_target(g2, f2, ms_scale, detune_cents=0.0, layer_vol=vol2)
            if t0 is None or t1 is None:
                continue
            t2 = None
            if voices == 3:
                t2 = encode_native_to_target(g3, f3, ms_scale, detune_cents=0.0, layer_vol=vol3)
                if t2 is None:
                    continue

            v_counts[voices] += 1
            if voices == 2:
                counts["multi_2v"] += 1
            else:
                counts["multi_3v"] += 1

            # Include individual voices as Stage-1 priors (using combo_hash mixed with voice idx)
            for v_idx, t_voice in enumerate((t0, t1) if t2 is None else (t0, t1, t2)):
                hvsc_priors.append(t_voice)
                counts["priors_added"] += 1

            if kind_tag == "gm":
                gm = prog_or_note
                seen_progs.add(gm)
                weight = _score_to_weight(score)
                l2_specs.append((int(gm), int(base_midi), float(gate), int(vel), weight, t0, t1))
                counts["l2_added"] += 1
                if t2 is not None:
                    l2_specs.append((int(gm), int(base_midi), float(gate), int(vel), weight * 0.85, t0, t2))
                    counts["l2_added"] += 1

            if v_counts[2] >= k_limit and v_counts[3] >= k_limit:
                break

    return counts


def main():
    temp_dir = Path(os.environ.get("TEMP", "/tmp")) / "cf_ml"
    temp_dir.mkdir(parents=True, exist_ok=True)
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=Path, default=temp_dir)
    ap.add_argument("--sidseeds", nargs="+", type=Path, default=None)
    ap.add_argument("--sidseeds-top-k", type=int, default=1)
    args = ap.parse_args()
    args.out_dir.mkdir(parents=True, exist_ok=True)

    sidfont_dir = Path(r"P:\GameDev\Dev\ChipForgeStudio\sidfonts")
    gm_banks = [
        (sidfont_dir / "Default_GM_8580_1x.sidfont", 1),
        (sidfont_dir / "Default_GM_8580_2x.sidfont", 2),
        (sidfont_dir / "Default_GM_8580_4x.sidfont", 4),
    ]
    extra_banks = [
        (sidfont_dir / "HVSC_Classics_8580_1x.sidfont", 1),
        (sidfont_dir / "Medieval_Classics_8580_1x.sidfont", 1),
    ]

    hvsc_priors = []
    sf2_specs = []
    l2_specs = []
    seen_progs = set()

    for path, ms_scale in extra_banks:
        if not path.exists():
            continue
        with zipfile.ZipFile(path) as z:
            d = json.loads(z.read("bank.json"))
        for entry in d.get("entries", []):
            for cell in entry.get("cells", []):
                for tier in cell.get("tiers", []):
                    for layer in tier.get("layers") or []:
                        tgt = encode_layer_to_target(layer, ms_scale)
                        if tgt is not None:
                            hvsc_priors.append(tgt)

    for path, ms_scale in gm_banks:
        if not path.exists():
            continue
        with zipfile.ZipFile(path) as z:
            d = json.loads(z.read("bank.json"))
        for entry in d.get("entries", []):
            gm = entry.get("gm_program")
            if gm is None or gm < 0 or gm in HOLDOUT_GM:
                continue
            seen_progs.add(gm)
            for cell in entry.get("cells", []):
                reg = (cell.get("register") or "mid").lower()
                vel_band = (cell.get("velocity_band") or "med").lower()
                base_midi = REG_TO_MIDI.get(reg, 60)
                vel = VEL_TO_MIDI.get(vel_band, 100)
                for tier in cell.get("tiers", []):
                    kind = tier.get("kind")
                    loss = float(tier.get("loss", 1.0))
                    if not math.isfinite(loss) or loss < 0.0:
                        loss = 1.0
                    weight = max(0.10, min(2.0, math.exp(-0.8 * loss)))
                    layers = tier.get("layers") or []
                    if kind in ("dry_1v", "filtered_1v") and layers:
                        tgt = encode_layer_to_target(layers[0], ms_scale)
                        if tgt is None:
                            continue
                        hvsc_priors.append(tgt)
                        for sf2_id in (0, 1):  # 0 = MuseScore_General, 1 = FluidR3_GM
                            for dp in (-3, 0, 3):
                                midi = max(36, min(84, base_midi + dp))
                                sf2_specs.append((int(gm), int(midi), 0.80, int(vel), sf2_id, weight, tgt))
                    elif kind == "cross_sid_2v" and len(layers) >= 2:
                        t0 = encode_layer_to_target(layers[0], ms_scale)
                        t1 = encode_layer_to_target(layers[1], ms_scale)
                        if t0 is None or t1 is None:
                            continue
                        for dp in (-3, 0, 3):
                            midi = max(36, min(84, base_midi + dp))
                            l2_specs.append((int(gm), int(midi), 0.80, int(vel), weight, t0, t1))

    if args.sidseeds:
        for seeds_path in args.sidseeds:
            if not seeds_path.exists():
                raise FileNotFoundError(f".sidseeds file not found: {seeds_path}")
            st = extract_from_sidseeds(
                seeds_path,
                hvsc_priors,
                sf2_specs,
                l2_specs,
                seen_progs,
                top_k=args.sidseeds_top_k,
            )
            print(
                f"[extract-sidseeds] {seeds_path.name}: "
                f"dry_1v={st['dry_1v']}, filt_1v={st['filtered_1v']}, "
                f"rm_1v={st['ringmod_1v']}, drums_1v={st['drums_1v']}, "
                f"2v={st['multi_2v']}, 3v={st['multi_3v']} | "
                f"+priors={st['priors_added']}, +sf2={st['sf2_added']}, +l2={st['l2_added']}"
            )

    # Write hvsc_priors.bin
    p_hvsc = args.out_dir / "hvsc_priors.bin"
    with open(p_hvsc, "wb") as f:
        f.write(struct.pack("<4I", MAGIC, len(hvsc_priors), 0, N_TGT))
        for t in hvsc_priors:
            f.write(struct.pack(f"<{N_TGT}f", *t))

    # Write sf2_train_specs.bin: (gm:i32, midi:i32, gate:f32, vel:u32, sf2_id:u32, weight:f32, tgt[22])
    p_sf2 = args.out_dir / "sf2_train_specs.bin"
    with open(p_sf2, "wb") as f:
        f.write(struct.pack("<4I", MAGIC, len(sf2_specs), 0, N_TGT))
        for gm, midi, gate, vel, sf2_id, w, tgt in sf2_specs:
            f.write(struct.pack("<2if2If", gm, midi, gate, vel, sf2_id, w))
            f.write(struct.pack(f"<{N_TGT}f", *tgt))

    # Write layer2_specs.bin: (gm:i32, midi:i32, gate:f32, vel:u32, weight:f32, t0[22], t1[22])
    p_l2 = args.out_dir / "layer2_specs.bin"
    with open(p_l2, "wb") as f:
        f.write(struct.pack("<4I", MAGIC, len(l2_specs), 0, N_TGT))
        for gm, midi, gate, vel, w, t0, t1 in l2_specs:
            f.write(struct.pack("<2ifIf", gm, midi, gate, vel, w))
            f.write(struct.pack(f"<{N_TGT}f", *t0))
            f.write(struct.pack(f"<{N_TGT}f", *t1))

    print(
        f"[extract-r3] hvsc_priors={len(hvsc_priors)} | "
        f"sf2_specs={len(sf2_specs)} ({len(seen_progs)} disjoint GMs x 2 SF2s) | "
        f"layer2_specs={len(l2_specs)} (0 holdout leakage)"
    )


if __name__ == "__main__":
    main()
