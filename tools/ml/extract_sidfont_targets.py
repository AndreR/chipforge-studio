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
N_TGT = 22
HOLDOUT_GM = {0, 4, 6, 11, 16, 19, 24, 33, 40, 48, 56, 65, 73, 80, 81, 88}

WAVE_LUT = [0x11, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81, 0x17, 0x43]
REG_TO_MIDI = {"low": 48, "mid": 60, "high": 72}
VEL_TO_MIDI = {"soft": 64, "med": 100, "loud": 124}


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


def main():
    temp_dir = Path(os.environ.get("TEMP", "/tmp")) / "cf_ml"
    temp_dir.mkdir(parents=True, exist_ok=True)
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=Path, default=temp_dir)
    args = ap.parse_args()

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
