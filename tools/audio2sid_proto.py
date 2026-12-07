#!/usr/bin/env python3
"""
Audio2Sid Phase A Pipeline:
  1. Decode input audio -> 48 kHz stereo WAV via ffmpeg
  2. Stem separation via audio-separator on CUDA:
     - band mode: 6-stem separation (htdemucs_6s) + MDX23C-DrumSep
     - orchestral mode: 2-stem Drums vs. Full Orchestra + MDX23C-DrumSep
     - auto mode: inspects 6-stem energy/bleed and switches to orchestral if needed
  3. Beat & tempo tracking via beat_this (with librosa fallback)
  4. Transcription:
     - band mode: basic-pitch per melodic stem + drum onset peak picking
     - orchestral mode: YourMT3+ multi-instrument transcription on no_drums + drum onset peak picking
       (with basic-pitch fallback if YourMT3+ is unavailable)
  5. Reference snippet extraction -> refs/*.wav + audio_refs.json
     - orchestral mode only emits melodic snippets for tracks with truly isolated solo notes
"""

from __future__ import annotations

import argparse
import contextlib
import json
import logging
import os
import re
import subprocess
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Dict, List, Optional, Tuple

import librosa
import mido
import numpy as np
import soundfile as sf
from scipy.signal import butter, sosfiltfilt

TARGET_SR = 48000
DEFAULT_MODEL_DIR = Path(__file__).resolve().parent.parent / "audio2sid_models"
DEFAULT_SEP_MODEL = "htdemucs_6s.yaml"
DEFAULT_ORCH_SEP_MODEL = "htdemucs_ft.yaml"
DRUMSEP_MODEL = "MDX23C-DrumSep-aufr33-jarredou.ckpt"

MELODIC_GM_PROGRAMS: Dict[str, int] = {
    "piano": 0,
    "bass": 33,
    "guitar": 25,
    "vocals": 54,
    "other": 81,
}

# Standard GM remapping for YourMT3+ custom singing-voice indices
YOURMT3_GM_REMAP: Dict[int, Tuple[int, str]] = {
    100: (52, "Choir Aahs"),
    101: (53, "Voice Oohs"),
}

DRUM_CLASSES: Dict[str, int] = {
    "kick": 36,
    "snare": 38,
    "hihat": 42,
    "toms": 47,
    "cymbals": 49,
}

DRUMSEP_STEM_ALIASES: Dict[str, str] = {
    "kick": "kick",
    "snare": "snare",
    "toms": "toms",
    "tom": "toms",
    "hh": "hihat",
    "hihat": "hihat",
    "hi-hat": "hihat",
    "ride": "cymbals",
    "crash": "cymbals",
    "cymbals": "cymbals",
}

logging.basicConfig(
    level=logging.INFO,
    format="[%(asctime)s] %(levelname)s: %(message)s",
    datefmt="%H:%M:%S",
)
log = logging.getLogger("audio2sid")


@dataclass
class NoteEvent:
    start_sec: float
    end_sec: float
    pitch: int
    confidence: float
    velocity_dyn: float


def note_midi_vel(n: NoteEvent) -> int:
    return int(np.clip(round(n.velocity_dyn * 115.0 + 12.0), 1, 127))


def measure_max_polyphony(notes: List[NoteEvent]) -> int:
    if not notes:
        return 0
    events: List[Tuple[float, int]] = []
    for n in notes:
        events.append((round(n.start_sec, 6), 1))
        events.append((round(n.end_sec, 6), -1))
    # Process note-offs before note-ons at the exact same timestamp
    events.sort(key=lambda e: (e[0], e[1]))
    cur = 0
    peak = 0
    for _t, delta in events:
        cur += delta
        if cur > peak:
            peak = cur
    return peak


@dataclass
class DrumHit:
    time_sec: float
    midi_note: int
    strength: float
    velocity_dyn: float
    source_stem: str


@contextlib.contextmanager
def _pushd(target_dir: Path):
    prev = Path.cwd()
    os.chdir(str(target_dir))
    try:
        yield
    finally:
        os.chdir(str(prev))


def decode_audio_ffmpeg(input_path: Path, out_wav: Path, sample_rate: int = TARGET_SR) -> None:
    out_wav.parent.mkdir(parents=True, exist_ok=True)
    cmd = [
        "ffmpeg",
        "-y",
        "-hide_banner",
        "-loglevel",
        "error",
        "-i",
        str(input_path),
        "-ar",
        str(sample_rate),
        "-ac",
        "2",
        "-c:a",
        "pcm_s16le",
        str(out_wav),
    ]
    log.info("Decoding input audio with ffmpeg -> %s", out_wav)
    try:
        proc = subprocess.run(cmd, capture_output=True, text=True)
    except FileNotFoundError as exc:
        raise RuntimeError("ffmpeg binary not found in PATH; install ffmpeg to decode input audio.") from exc
    if proc.returncode != 0:
        raise RuntimeError(f"ffmpeg decode failed ({proc.returncode}): {proc.stderr.strip()}")


def load_mono_48k(wav_path: Path) -> np.ndarray:
    audio, sr = sf.read(str(wav_path), dtype="float32", always_2d=True)
    mono = np.mean(audio, axis=1).astype(np.float32)
    if sr != TARGET_SR:
        mono = librosa.resample(mono, orig_sr=sr, target_sr=TARGET_SR).astype(np.float32)
    return mono


def load_stereo_48k(wav_path: Path) -> np.ndarray:
    audio, sr = sf.read(str(wav_path), dtype="float32", always_2d=True)
    if audio.shape[1] == 1:
        audio = np.repeat(audio, 2, axis=1)
    elif audio.shape[1] > 2:
        audio = audio[:, :2]
    if sr != TARGET_SR:
        ch0 = librosa.resample(audio[:, 0], orig_sr=sr, target_sr=TARGET_SR)
        ch1 = librosa.resample(audio[:, 1], orig_sr=sr, target_sr=TARGET_SR)
        audio = np.stack([ch0, ch1], axis=1).astype(np.float32)
    return audio.astype(np.float32)


def is_stem_silent(audio: np.ndarray, rms_thresh: float = 0.002, peak_thresh: float = 0.015) -> bool:
    if audio.size == 0:
        return True
    rms = float(np.sqrt(np.mean(audio * audio)))
    peak = float(np.max(np.abs(audio)))
    return rms < rms_thresh and peak < peak_thresh


def _extract_stem_tag(filename: str) -> str:
    matches = re.findall(r"_\(([^)]+)\)(?:_|\.)", filename)
    if matches:
        return matches[-1].strip().lower()
    stem = Path(filename).stem.lower()
    for token in ("vocals", "drums", "bass", "guitar", "piano", "other", "kick", "snare", "toms", "hh", "ride", "crash"):
        if re.search(rf"(?:^|[_\-\s(]){re.escape(token)}(?:$|[_\-\s)])", stem):
            return token
    return stem


def _resolve_sep_output_paths(output_dir: Path, returned_files: List[str]) -> Dict[str, Path]:
    resolved: Dict[str, Path] = {}
    for item in returned_files:
        p = Path(item)
        if not p.is_absolute():
            p = output_dir / p
        if not p.exists():
            candidate = output_dir / p.name
            if candidate.exists():
                p = candidate
        if p.exists():
            tag = _extract_stem_tag(p.name)
            resolved[tag] = p
    return resolved


def _run_drumsep(
    drums_wav: Optional[Path],
    stems_dir: Path,
    model_dir: Path,
    use_drumsep: bool,
) -> Dict[str, List[Path]]:
    drum_sub_paths: Dict[str, List[Path]] = {}
    if not use_drumsep or drums_wav is None or not drums_wav.exists():
        return drum_sub_paths

    drums_mono = load_mono_48k(drums_wav)
    if is_stem_silent(drums_mono):
        return drum_sub_paths

    from audio_separator.separator import Separator

    drum_dir = stems_dir / "drumsep"
    drum_dir.mkdir(parents=True, exist_ok=True)
    log.info("Running DrumSep (%s) on drums stem...", DRUMSEP_MODEL)
    try:
        drum_sep = Separator(
            log_level=logging.INFO,
            model_file_dir=str(model_dir),
            output_dir=str(drum_dir),
            output_format="WAV",
            sample_rate=TARGET_SR,
            use_soundfile=True,
        )
        drum_sep.load_model(model_filename=DRUMSEP_MODEL)
        inst = drum_sep.model_instance
        if hasattr(inst, "demix") and hasattr(inst, "prepare_mix"):
            inst.audio_file_path = str(drums_wav)
            inst.audio_file_base = drums_wav.stem
            mix = inst.prepare_mix(str(drums_wav))
            sources = inst.demix(mix)
            if hasattr(inst, "clear_gpu_cache"):
                inst.clear_gpu_cache()
            if hasattr(inst, "clear_file_specific_paths"):
                inst.clear_file_specific_paths()
            if isinstance(sources, dict):
                drum_sr = int(getattr(inst, "sample_rate", TARGET_SR))
                for stem_key, stem_arr in sources.items():
                    arr = np.asarray(stem_arr, dtype=np.float32)
                    if arr.ndim == 2 and arr.shape[0] <= 2 and arr.shape[1] > arr.shape[0]:
                        arr = arr.T
                    peak = float(np.max(np.abs(arr))) if arr.size else 0.0
                    if peak > 0.95:
                        arr = arr * (0.95 / peak)
                    out_p = drum_dir / f"{drums_wav.stem}_({stem_key})_drumsep.wav"
                    sf.write(str(out_p), arr, drum_sr, subtype="PCM_16")
                    canon = DRUMSEP_STEM_ALIASES.get(stem_key.strip().lower())
                    if canon is not None:
                        drum_sub_paths.setdefault(canon, []).append(out_p)
            else:
                with _pushd(drum_dir):
                    drum_files = drum_sep.separate(str(drums_wav))
                _collect_drumsep_files(drum_files, drum_dir, drum_sub_paths)
        else:
            with _pushd(drum_dir):
                drum_files = drum_sep.separate(str(drums_wav))
            _collect_drumsep_files(drum_files, drum_dir, drum_sub_paths)
        log.info("DrumSep sub-stems: %s", {k: [x.name for x in v] for k, v in drum_sub_paths.items()})
    except Exception as exc:
        log.warning("DrumSep failed (%s); falling back to band-split drum peak picking.", exc)
        drum_sub_paths.clear()

    return drum_sub_paths


def _collect_drumsep_files(drum_files: List[str], drum_dir: Path, drum_sub_paths: Dict[str, List[Path]]) -> None:
    for item in drum_files:
        p = Path(item)
        if not p.is_absolute():
            p = drum_dir / p
        if not p.exists():
            p = drum_dir / p.name
        if not p.exists():
            continue
        tag = _extract_stem_tag(p.name)
        canon = DRUMSEP_STEM_ALIASES.get(tag)
        if canon is not None:
            drum_sub_paths.setdefault(canon, []).append(p)


def _build_no_drums_wav(decoded_wav: Path, stem_paths: Dict[str, Path], out_wav: Path) -> Path:
    out_wav.parent.mkdir(parents=True, exist_ok=True)
    non_drum_keys = [k for k in stem_paths.keys() if k != "drums"]
    if non_drum_keys:
        acc: Optional[np.ndarray] = None
        for k in non_drum_keys:
            arr = load_stereo_48k(stem_paths[k])
            if acc is None:
                acc = arr
            else:
                if len(arr) > len(acc):
                    padded = np.zeros_like(arr)
                    padded[: len(acc)] = acc
                    acc = padded
                n = min(len(acc), len(arr))
                acc[:n] += arr[:n]
        if acc is not None and acc.size > 0:
            peak = float(np.max(np.abs(acc)))
            if peak > 0.98:
                acc = acc * (0.98 / peak)
            sf.write(str(out_wav), acc, TARGET_SR, subtype="PCM_16")
            return out_wav

    mix = load_stereo_48k(decoded_wav)
    drums_p = stem_paths.get("drums")
    if drums_p is not None and drums_p.exists():
        drums = load_stereo_48k(drums_p)
        n = min(len(mix), len(drums))
        mix[:n] -= drums[:n]
    peak = float(np.max(np.abs(mix))) if mix.size > 0 else 0.0
    if peak > 0.98:
        mix = mix * (0.98 / peak)
    sf.write(str(out_wav), mix, TARGET_SR, subtype="PCM_16")
    return out_wav


def detect_orchestral_mode(stem_paths: Dict[str, Path]) -> Tuple[bool, str]:
    rms_map: Dict[str, float] = {}
    for k in ("vocals", "guitar", "piano", "bass", "other"):
        p = stem_paths.get(k)
        if p is not None and p.exists():
            arr = load_mono_48k(p)
            rms_map[k] = float(np.sqrt(np.mean(arr * arr)))
        else:
            rms_map[k] = 0.0

    melodic_sq = sum(v * v for v in rms_map.values())
    if melodic_sq <= 1e-8:
        return False, "silent melodic stems"

    other_share = (rms_map["other"] ** 2) / melodic_sq
    guitar_share = (rms_map["guitar"] ** 2) / melodic_sq
    vocals_share = (rms_map["vocals"] ** 2) / melodic_sq

    stats = (
        f"rms(other={rms_map['other']:.4f}, guitar={rms_map['guitar']:.4f}, "
        f"vocals={rms_map['vocals']:.4f}, piano={rms_map['piano']:.4f}, bass={rms_map['bass']:.4f}) "
        f"other_share={other_share:.2f}"
    )

    # Orchestral / symphonic / karaoke bleed signatures in htdemucs_6s:
    # 1) 'other' carries >= 30% of melodic energy AND bleed appears in guitar + vocals/piano
    # 2) 'other' dominates (>= 50% of melodic energy)
    # 3) Symphonic string/brass spread across other + guitar + piano (> 0.012 each) with modest vocals
    bleed_across_guitar_vocals = rms_map["guitar"] >= 0.008 and rms_map["vocals"] >= 0.008
    if other_share >= 0.50:
        return True, f"other-dominant ({stats})"
    if other_share >= 0.25 and bleed_across_guitar_vocals:
        return True, f"orchestral bleed across other+guitar+vocals ({stats})"
    if guitar_share >= 0.20 and other_share >= 0.20 and vocals_share >= 0.05 and rms_map["piano"] >= 0.012:
        return True, f"broad orchestral spread ({stats})"

    return False, f"band-separated ({stats})"


def separate_stems(
    decoded_wav: Path,
    stems_dir: Path,
    model_dir: Path,
    sep_model: str,
    use_drumsep: bool,
    mode: str,
) -> Tuple[str, Dict[str, Path], Dict[str, List[Path]], Optional[Path]]:
    from audio_separator.separator import Separator

    stems_dir.mkdir(parents=True, exist_ok=True)
    model_dir.mkdir(parents=True, exist_ok=True)

    # Choose separation model: in explicit orchestral mode, use 4-stem htdemucs_ft (if sep_model left at default)
    # so drums are cleanly isolated and non-drum stems sum losslessly into no_drums.wav.
    chosen_model = sep_model
    if mode == "orchestral" and sep_model == DEFAULT_SEP_MODEL:
        chosen_model = DEFAULT_ORCH_SEP_MODEL

    log.info("Running stem separation (%s, mode=%s) on audio-separator...", chosen_model, mode)
    separator = Separator(
        log_level=logging.INFO,
        model_file_dir=str(model_dir),
        output_dir=str(stems_dir),
        output_format="WAV",
        normalization_threshold=1.0,
        amplification_threshold=0.0,
        sample_rate=TARGET_SR,
        use_soundfile=True,
    )

    try:
        separator.load_model(model_filename=chosen_model)
    except Exception as exc:
        fallback = "htdemucs.yaml" if mode == "orchestral" else DEFAULT_SEP_MODEL
        if chosen_model != fallback:
            log.warning("Failed to load sep-model '%s' (%s); falling back to %s", chosen_model, exc, fallback)
            separator.load_model(model_filename=fallback)
        else:
            raise

    with _pushd(stems_dir):
        out_files = separator.separate(str(decoded_wav))
    stem_paths = _resolve_sep_output_paths(stems_dir, out_files)
    if not stem_paths:
        raise RuntimeError(f"Stem separation produced no output files in {stems_dir}")
    log.info("Separated stems: %s", {k: v.name for k, v in stem_paths.items()})

    resolved_mode = mode
    if mode == "auto":
        is_orch, reason = detect_orchestral_mode(stem_paths)
        resolved_mode = "orchestral" if is_orch else "band"
        log.info("Auto mode resolved to '%s' (%s)", resolved_mode, reason)

    no_drums_wav: Optional[Path] = None
    if resolved_mode == "orchestral":
        no_drums_wav = _build_no_drums_wav(decoded_wav, stem_paths, stems_dir / "no_drums_48k.wav")
        log.info("Built full-orchestra no_drums stem: %s", no_drums_wav)

    drum_sub_paths = _run_drumsep(stem_paths.get("drums"), stems_dir, model_dir, use_drumsep)
    return resolved_mode, stem_paths, drum_sub_paths, no_drums_wav


def _fit_clean_beat_grid(raw_beats: np.ndarray, duration_sec: Optional[float] = None) -> Tuple[float, np.ndarray]:
    """Filter double-triggers/dropouts and fit a RANSAC beat regression grid."""
    if raw_beats.size < 2:
        return 120.0, raw_beats

    # 1. Remove sub-beat double-triggers relative to coarse median IBI
    raw_ibis = np.diff(raw_beats)
    valid_ibis = raw_ibis[(raw_ibis >= 0.25) & (raw_ibis <= 1.5)]
    coarse_beat = float(np.median(valid_ibis)) if valid_ibis.size > 0 else 0.5

    dedup: List[float] = [float(raw_beats[0])]
    for b in raw_beats[1:]:
        if (float(b) - dedup[-1]) >= 0.45 * coarse_beat:
            dedup.append(float(b))
    clean_b = np.asarray(dedup, dtype=np.float64)
    if clean_b.size < 4:
        ibis = np.diff(clean_b)
        ibis = ibis[(ibis >= 0.25) & (ibis <= 1.5)]
        tempo = float(60.0 / np.median(ibis)) if ibis.size > 0 else 120.0
        return round(tempo, 2), clean_b

    # 2. RANSAC linear tempo fit: t(k) = t0 + k * beat_sec
    ibis = np.diff(clean_b)
    cand_ibis = ibis[(ibis >= 0.4 * coarse_beat) & (ibis <= 1.6 * coarse_beat)]
    if cand_ibis.size == 0:
        cand_ibis = np.array([coarse_beat])

    best_inliers = np.zeros(clean_b.size, dtype=bool)
    best_count = -1
    best_rms = 1e9
    best_t0 = float(clean_b[0])
    best_period = float(np.median(cand_ibis))

    # Sample candidate periods from percentiles of clean IBIs AND long-span beat pairs
    # (single 20ms-quantized IBIs miss exact fractional BPMs like 110.00 BPM over 400+ beats)
    seed_list = list(np.percentile(cand_ibis, [10, 25, 40, 50, 60, 75, 90]))
    n_cb = clean_b.size
    for span in (16, 32, 64, 128):
        if n_cb > span:
            for start_i in range(0, n_cb - span, max(1, (n_cb - span) // 6)):
                dt = float(clean_b[start_i + span] - clean_b[start_i])
                k_est = max(1, int(round(dt / coarse_beat)))
                p_est = dt / k_est
                if 0.25 <= p_est <= 1.5:
                    seed_list.append(p_est)
    period_seeds = np.unique(np.round(np.asarray(seed_list, dtype=np.float64), 5))
    anchor_indices = np.linspace(0, n_cb - 1, min(16, n_cb), dtype=int)

    for p_seed in period_seeds:
        if p_seed <= 0.2:
            continue
        tol = 0.12 * p_seed
        for idx0 in anchor_indices:
            t0_seed = float(clean_b[idx0])
            ks = np.round((clean_b - t0_seed) / p_seed)
            res = np.abs(clean_b - (t0_seed + ks * p_seed))
            inliers = res <= tol
            cnt = int(np.sum(inliers))
            if cnt < 3:
                continue
            # OLS refine on inliers
            k_in = ks[inliers]
            t_in = clean_b[inliers]
            if np.ptp(k_in) < 1.0:
                continue
            slope, intercept = np.polyfit(k_in, t_in, 1)
            if not np.isfinite(slope) or not np.isfinite(intercept) or slope <= 0.15 or slope >= 2.0:
                continue
            res_fit = np.abs(clean_b - (intercept + np.round((clean_b - intercept) / slope) * slope))
            inliers_fit = res_fit <= tol
            cnt_fit = int(np.sum(inliers_fit))
            rms_fit = float(np.sqrt(np.mean(res_fit[inliers_fit] ** 2))) if cnt_fit > 0 else 1e9
            if cnt_fit > best_count or (cnt_fit == best_count and rms_fit < best_rms):
                best_count = cnt_fit
                best_rms = rms_fit
                best_inliers = inliers_fit
                best_t0 = float(intercept)
                best_period = float(slope)

    if best_count >= max(4, int(0.45 * clean_b.size)) and best_rms < 0.08 * best_period:
        # Constant-tempo grid: reconstruct clean, gap-free beat array
        end_t = duration_sec if duration_sec is not None else float(clean_b[-1]) + best_period
        k_min = int(np.floor((0.0 - best_t0) / best_period))
        while best_t0 + k_min * best_period < 0.0:
            k_min += 1
        k_max = int(np.ceil((end_t - best_t0) / best_period))
        fitted_beats = best_t0 + np.arange(k_min, k_max + 1, dtype=np.float64) * best_period
        fitted_beats = fitted_beats[(fitted_beats >= 0.0) & (fitted_beats <= end_t + 0.5 * best_period)]
        tempo_val = round(60.0 / best_period, 2)
        log.info(
            "RANSAC beat regression: %.2f BPM (inliers=%d/%d, resid_rms=%.2f ms)",
            tempo_val,
            best_count,
            int(clean_b.size),
            best_rms * 1000.0,
        )
        return tempo_val, fitted_beats

    # Rubato fallback: keep clean inliers and interpolate large gaps
    ibis_clean = np.diff(clean_b)
    ibis_clean = ibis_clean[(ibis_clean >= 0.25) & (ibis_clean <= 1.5)]
    tempo_val = float(60.0 / np.median(ibis_clean)) if ibis_clean.size > 0 else 120.0
    return round(tempo_val, 2), clean_b


def track_beats_and_tempo(decoded_wav: Path, model_dir: Path, duration_sec: Optional[float] = None) -> Tuple[float, np.ndarray]:
    os.environ["TORCH_HOME"] = str(model_dir / "torch_hub")
    (model_dir / "torch_hub").mkdir(parents=True, exist_ok=True)

    beats = np.array([], dtype=np.float64)
    try:
        import torch
        torch.hub.set_dir(str(model_dir / "torch_hub"))
        from beat_this.inference import File2Beats

        device = "cuda" if torch.cuda.is_available() else "cpu"
        log.info("Tracking beats & tempo via beat_this (device=%s)...", device)
        try:
            tracker = File2Beats(checkpoint_path="final0", device=device, float16=False, dbn=True)
        except Exception as dbn_exc:
            log.info("beat_this dbn=True unavailable (%s); falling back to dbn=False + RANSAC.", dbn_exc)
            tracker = File2Beats(checkpoint_path="final0", device=device, float16=False, dbn=False)
        raw_beats, _downbeats = tracker(str(decoded_wav))
        beats = np.asarray(raw_beats, dtype=np.float64)
        beats = beats[np.isfinite(beats)]
        beats.sort()
    except Exception as exc:
        log.warning("beat_this failed (%s); falling back to librosa beat tracker.", exc)

    if beats.size < 2:
        log.info("Running librosa beat_track fallback...")
        mono = load_mono_48k(decoded_wav)
        tempo, beat_frames = librosa.beat.beat_track(y=mono, sr=TARGET_SR, units="time")
        beats = np.asarray(beat_frames, dtype=np.float64)
        tempo_val = float(np.atleast_1d(tempo)[0]) if (tempo is not None and np.size(tempo) > 0) else 120.0
        if beats.size >= 2:
            tempo_val, beats = _fit_clean_beat_grid(beats, duration_sec=duration_sec)
    else:
        tempo_val, beats = _fit_clean_beat_grid(beats, duration_sec=duration_sec)

    if not np.isfinite(tempo_val) or tempo_val <= 10.0:
        tempo_val = 120.0

    while tempo_val < 50.0:
        tempo_val *= 2.0
    while tempo_val > 210.0:
        tempo_val *= 0.5

    tempo_val = round(tempo_val, 2)
    log.info("Estimated tempo: %.2f BPM (%d clean beats)", tempo_val, int(beats.size))
    return tempo_val, beats


def build_quantize_grid(duration_sec: float, tempo_bpm: float, beats: np.ndarray, quantize: int) -> np.ndarray:
    subdivs = max(1, quantize // 4)
    beat_sec = 60.0 / max(tempo_bpm, 1.0)
    step_sec = beat_sec / subdivs

    if beats.size >= 2:
        grid_points: List[float] = []
        t = float(beats[0]) - step_sec
        while t >= -step_sec * 0.5:
            grid_points.append(max(0.0, t))
            t -= step_sec
        grid_points.reverse()

        for i in range(len(beats) - 1):
            b0 = float(beats[i])
            b1 = float(beats[i + 1])
            if 0.25 * beat_sec <= (b1 - b0) <= 2.5 * beat_sec:
                for s in range(subdivs):
                    grid_points.append(b0 + (b1 - b0) * (s / subdivs))
            else:
                cur = b0
                while cur < b1 - 0.5 * step_sec:
                    grid_points.append(cur)
                    cur += step_sec

        t = float(beats[-1])
        while t <= duration_sec + step_sec:
            grid_points.append(t)
            t += step_sec
        return np.unique(np.round(np.asarray(grid_points, dtype=np.float64), 6))

    n_steps = int(np.ceil((duration_sec + step_sec) / step_sec)) + 1
    return np.arange(n_steps, dtype=np.float64) * step_sec


def quantize_index(t_sec: float, grid: np.ndarray) -> int:
    idx = int(np.searchsorted(grid, t_sec))
    if idx <= 0:
        return 0
    if idx >= len(grid):
        return len(grid) - 1
    return idx - 1 if (t_sec - float(grid[idx - 1])) <= (float(grid[idx]) - t_sec) else idx


def quantize_time(t_sec: float, grid: np.ndarray) -> float:
    return float(grid[quantize_index(t_sec, grid)])


def load_basic_pitch_model():
    import basic_pitch
    from basic_pitch.inference import Model

    onnx_path = basic_pitch.build_icassp_2022_model_path(basic_pitch.FilenameSuffix.onnx)
    if Path(onnx_path).exists():
        log.info("Loading basic-pitch ONNX model: %s", onnx_path)
        return Model(onnx_path)
    from basic_pitch.inference import ICASSP_2022_MODEL_PATH
    log.info("Loading basic-pitch SavedModel: %s", ICASSP_2022_MODEL_PATH)
    return Model(ICASSP_2022_MODEL_PATH)


def _dedupe_notes(notes: List[NoteEvent]) -> List[NoteEvent]:
    notes.sort(key=lambda n: (n.start_sec, n.pitch))
    deduped: List[NoteEvent] = []
    for note in notes:
        merged = False
        for prev in reversed(deduped):
            if prev.pitch == note.pitch and note.start_sec < prev.end_sec + 0.025:
                if note.start_sec <= prev.start_sec + 0.03:
                    prev.end_sec = max(prev.end_sec, note.end_sec)
                    prev.confidence = max(prev.confidence, note.confidence)
                    prev.velocity_dyn = max(prev.velocity_dyn, note.velocity_dyn)
                    merged = True
                    break
        if not merged:
            deduped.append(note)
    return deduped


def transcribe_melodic_stem_basic_pitch(
    stem_wav: Path,
    stem_audio_48k: np.ndarray,
    bp_model,
    tempo_bpm: float,
    stem_name: str,
    mix_ref_peak: Optional[float] = None,
) -> List[NoteEvent]:
    from basic_pitch.inference import predict

    min_freq = 32.0 if stem_name == "bass" else 40.0
    max_freq = 500.0 if stem_name == "bass" else 3600.0

    _model_out, _midi, raw_events = predict(
        str(stem_wav),
        model_or_model_path=bp_model,
        onset_threshold=0.45,
        frame_threshold=0.30,
        minimum_note_length=40.0,
        minimum_frequency=min_freq,
        maximum_frequency=max_freq,
        multiple_pitch_bends=False,
        melodia_trick=True,
        midi_tempo=tempo_bpm,
    )

    if stem_audio_48k.size == 0:
        return []
    stem_peak = float(np.max(np.abs(stem_audio_48k))) + 1e-8
    ref_peak = max(stem_peak, float(mix_ref_peak) if mix_ref_peak is not None else 0.0)
    gate_peak = max(0.004, ref_peak * 0.025)
    filtered: List[NoteEvent] = []
    for ev in raw_events:
        start_s, end_s, pitch_midi, amp = float(ev[0]), float(ev[1]), int(ev[2]), float(ev[3])
        if len(ev) > 4 and ev[4] is not None and len(ev[4]) > 0:
            bends = np.asarray(ev[4], dtype=np.float64)
            if bends.size >= 3:
                lo_i = max(0, bends.size // 5)
                hi_i = max(lo_i + 1, bends.size - lo_i)
                med_bend = float(np.median(bends[lo_i:hi_i]))
            else:
                med_bend = float(np.median(bends))
            if abs(med_bend) >= 1.5:
                pitch_midi = int(np.clip(pitch_midi + int(round(med_bend / 3.0)), 21, 108))

        if (end_s - start_s) < 0.040 or amp < 0.25 or pitch_midi < 21 or pitch_midi > 108:
            continue

        i0 = max(0, int(start_s * TARGET_SR))
        i1 = min(len(stem_audio_48k), max(i0 + 1, int(end_s * TARGET_SR)))
        if i0 >= len(stem_audio_48k) or i1 <= i0:
            continue
        seg = stem_audio_48k[i0:i1]
        if seg.size == 0:
            continue
        seg_peak = float(np.max(np.abs(seg)))
        if seg_peak < gate_peak:
            continue

        vel_dyn = float(np.clip(0.6 * (seg_peak / ref_peak) + 0.4 * amp, 0.12, 1.0))
        filtered.append(
            NoteEvent(
                start_sec=start_s,
                end_sec=end_s,
                pitch=pitch_midi,
                confidence=amp,
                velocity_dyn=vel_dyn,
            )
        )

    return _dedupe_notes(filtered)


def transcribe_with_yourmt3(
    no_drums_wav: Path,
    no_drums_mono_48k: np.ndarray,
    model_dir: Path,
) -> Tuple[Dict[str, Tuple[int, List[NoteEvent]]], List[DrumHit]]:
    import torch
    import torchaudio

    ymt_dir = model_dir / "YourMT3"
    ckpt_rel = "amt/logs/2024/mc13_256_g4_all_v7_mt3f_sqr_rms_moe_wf4_n8k2_silu_rope_rp_b36_nops/checkpoints/last.ckpt"
    if not (ymt_dir / ckpt_rel).exists():
        raise FileNotFoundError(f"YourMT3+ checkpoint not found at {ymt_dir / ckpt_rel}")

    src_dir = str((ymt_dir / "amt" / "src").resolve())
    root_dir = str(ymt_dir.resolve())
    if src_dir not in sys.path:
        sys.path.insert(0, src_dir)
    if root_dir not in sys.path:
        sys.path.insert(0, root_dir)

    from collections import Counter
    from model_helper import load_model_checkpoint
    from utils.audio import slice_padded_array
    from utils.event2note import merge_zipped_note_events_and_ties_to_notes
    from utils.note2event import mix_notes

    use_cuda = torch.cuda.is_available()
    device = torch.device("cuda" if use_cuda else "cpu")
    precision = "16" if use_cuda else "32"
    bsz = 16 if use_cuda else 4

    args = [
        "mc13_256_g4_all_v7_mt3f_sqr_rms_moe_wf4_n8k2_silu_rope_rp_b36_nops@last.ckpt",
        "-p", "2024",
        "-tk", "mc13_full_plus_256",
        "-dec", "multi-t5",
        "-nl", "26",
        "-enc", "perceiver-tf",
        "-sqr", "1",
        "-ff", "moe",
        "-wf", "4",
        "-nmoe", "8",
        "-kmoe", "2",
        "-act", "silu",
        "-epe", "rope",
        "-rp", "1",
        "-ac", "spec",
        "-hop", "300",
        "-atc", "1",
        "-pr", precision,
        "-wb", "disabled",
    ]

    log.info("Loading YourMT3+ (YPTF.MoE+Multi, device=%s, precision=%s)...", device, precision)
    with _pushd(ymt_dir):
        model = load_model_checkpoint(args=args, device="cpu").to(device)
        model.eval()

        audio, sr = torchaudio.load(uri=str(no_drums_wav))
        if audio.numel() == 0:
            return {}, []
        audio = torch.mean(audio, dim=0).unsqueeze(0)
        target_sr = int(model.audio_cfg["sample_rate"])
        if sr != target_sr:
            audio = torchaudio.functional.resample(audio, sr, target_sr)
        input_frames = int(model.audio_cfg["input_frames"])
        audio_segments = slice_padded_array(audio, input_frames, input_frames)
        if audio_segments.shape[0] == 0:
            return {}, []
        audio_segments = torch.from_numpy(audio_segments.astype("float32")).to(device).unsqueeze(1)

        log.info("Running YourMT3+ inference on %d segments (bsz=%d)...", audio_segments.shape[0], bsz)
        with torch.no_grad():
            pred_token_arr, _ = model.inference_file(bsz=bsz, audio_segments=audio_segments)

        num_channels = model.task_manager.num_decoding_channels
        n_items = audio_segments.shape[0]
        start_secs_file = [input_frames * i / target_sr for i in range(n_items)]
        pred_notes_in_file = []
        n_err_cnt = Counter()
        for ch in range(num_channels):
            pred_token_arr_ch = [arr[:, ch, :] for arr in pred_token_arr]
            zipped_note_events_and_tie, _list_events, ne_err_cnt = model.task_manager.detokenize_list_batches(
                pred_token_arr_ch, start_secs_file, return_events=True
            )
            pred_notes_ch, n_err_cnt_ch = merge_zipped_note_events_and_ties_to_notes(zipped_note_events_and_tie)
            pred_notes_in_file.append(pred_notes_ch)
            n_err_cnt += n_err_cnt_ch
        pred_notes = mix_notes(pred_notes_in_file)

    inv_vocab = model.midi_output_inverse_vocab
    # Clean up GPU memory before downstream steps
    del model
    if use_cuda:
        torch.cuda.empty_cache()

    ref_peak = float(np.percentile(np.abs(no_drums_mono_48k), 99)) + 1e-8
    grouped: Dict[int, Tuple[str, List[NoteEvent]]] = {}
    fallback_drums: List[DrumHit] = []

    for note in pred_notes:
        start_s = float(note.onset)
        end_s = float(note.offset)
        dur = end_s - start_s
        pitch = int(note.pitch)
        if note.is_drum:
            fallback_drums.append(
                DrumHit(
                    time_sec=start_s,
                    midi_note=pitch,
                    strength=0.8,
                    velocity_dyn=0.8,
                    source_stem="yourmt3_drum",
                )
            )
            continue

        if dur < 0.040 or pitch < 21 or pitch > 108:
            continue

        gm_prog, gm_name = inv_vocab.get(int(note.program), (int(note.program), f"Program {note.program}"))
        if gm_prog in YOURMT3_GM_REMAP:
            gm_prog, gm_name = YOURMT3_GM_REMAP[gm_prog]

        i0 = max(0, int(start_s * TARGET_SR))
        i1 = min(len(no_drums_mono_48k), max(i0 + 1, int(end_s * TARGET_SR)))
        seg = no_drums_mono_48k[i0:i1]
        seg_peak = float(np.max(np.abs(seg))) if seg.size else 0.0
        if seg_peak < 0.003:
            continue
        vel_dyn = float(np.clip(seg_peak / ref_peak, 0.25, 1.0))

        ev = NoteEvent(
            start_sec=start_s,
            end_sec=end_s,
            pitch=pitch,
            confidence=0.85,
            velocity_dyn=vel_dyn,
        )
        if gm_prog not in grouped:
            grouped[gm_prog] = (gm_name, [])
        grouped[gm_prog][1].append(ev)

    tracks: Dict[str, Tuple[int, List[NoteEvent]]] = {}
    for gm_prog, (gm_name, evs) in sorted(grouped.items()):
        deduped = _dedupe_notes(evs)
        if deduped:
            tracks[gm_name] = (int(gm_prog), deduped)
            log.info("  YourMT3+ track GM %3d (%s): %d notes", gm_prog, gm_name, len(deduped))

    return tracks, fallback_drums


def _bandpass(audio: np.ndarray, low_hz: float, high_hz: float, sr: int = TARGET_SR) -> np.ndarray:
    nyq = sr * 0.5
    lo = max(15.0, low_hz) / nyq
    hi = min(nyq - 100.0, high_hz) / nyq
    if lo >= hi:
        return audio
    sos = butter(4, [lo, hi], btype="bandpass", output="sos")
    return sosfiltfilt(sos, audio).astype(np.float32)


def detect_drum_hits_in_audio(
    audio_48k: np.ndarray,
    midi_note: int,
    source_stem: str,
    min_gap_sec: float = 0.06,
) -> List[DrumHit]:
    if is_stem_silent(audio_48k, rms_thresh=0.0010, peak_thresh=0.008):
        return []

    hop = 256
    pad_samples = int(0.05 * TARGET_SR)
    padded = np.concatenate([np.zeros(pad_samples, dtype=np.float32), audio_48k])
    is_hf_cymbal = source_stem in ("hihat", "crash", "ride", "cymbals")
    oenv_fmin = 3000.0 if is_hf_cymbal else 25.0
    oenv = librosa.onset.onset_strength(
        y=padded, sr=TARGET_SR, hop_length=hop, fmin=oenv_fmin, aggregate=np.mean
    )
    if oenv.size == 0 or float(np.max(oenv)) <= 0.0:
        return []

    pos_oenv = oenv[oenv > 0.0]
    if source_stem in ("crash", "ride", "cymbals"):
        oenv_scale = float(np.percentile(pos_oenv, 98)) if pos_oenv.size > 10 else float(np.max(oenv))
        oenv_norm = np.clip(oenv / (oenv_scale + 1e-8), 0.0, 1.5)
        delta = 0.18
        win_post = 0.120
        min_abs_gate = 0.014
        peak_ratio_gate = 0.10
    else:
        oenv_norm = oenv / (float(np.max(oenv)) + 1e-8)
        delta = 0.25
        win_post = 0.055
        min_abs_gate = 0.025
        peak_ratio_gate = 0.14
    wait_frames = max(1, int(round(min_gap_sec * TARGET_SR / hop)))
    peaks = librosa.util.peak_pick(
        oenv_norm,
        pre_max=2,
        post_max=2,
        pre_avg=4,
        post_avg=4,
        delta=delta,
        wait=wait_frames,
    )

    stem_peak = float(np.max(np.abs(audio_48k))) + 1e-8
    noise_floor = float(np.percentile(np.abs(audio_48k), 60))
    raw_hits: List[Tuple[float, float, float]] = []

    for frame in peaks:
        # Compensate onset_strength spectral-flux lookahead (~15 ms)
        t_peak = max(0.0, float(frame * hop / TARGET_SR) - 0.05)
        i0 = max(0, int((t_peak - 0.025) * TARGET_SR))
        i1 = min(len(audio_48k), int((t_peak + win_post) * TARGET_SR))
        win = audio_48k[i0:i1]
        if win.size == 0:
            continue
        local_peak = float(np.max(np.abs(win)))
        if local_peak < max(min_abs_gate, noise_floor * 3.5, stem_peak * peak_ratio_gate):
            continue

        # Spectral bleed check for snare vs kick leakage
        if source_stem == "snare" and local_peak < 0.28 * stem_peak and win.size >= 512:
            spec = np.abs(np.fft.rfft(win * np.hanning(win.size)))
            freqs = np.fft.rfftfreq(win.size, 1.0 / TARGET_SR)
            e_low = float(np.sum(spec[(freqs >= 25.0) & (freqs <= 150.0)] ** 2))
            e_hi = float(np.sum(spec[(freqs >= 200.0) & (freqs <= 4000.0)] ** 2))
            if e_low > 2.5 * max(e_hi, 1e-12):
                continue

        # Refine onset timestamp to first crossing of 25% of local_peak inside search window
        onset_thresh = 0.25 * local_peak
        above = np.flatnonzero(np.abs(win) >= onset_thresh)
        t_onset = (i0 + int(above[0])) / float(TARGET_SR) if above.size > 0 else t_peak
        raw_hits.append((t_onset, float(oenv_norm[frame]), local_peak))

    if not raw_hits:
        return []

    hit_peaks = np.asarray([hp for _t, _s, hp in raw_hits], dtype=np.float64)
    if source_stem in ("crash", "ride", "cymbals"):
        vel_ref = float(np.percentile(hit_peaks, 95)) + 1e-8
    else:
        vel_ref = stem_peak
    hits: List[DrumHit] = []
    for t_onset, strength, local_peak in raw_hits:
        vel_dyn = float(np.clip(local_peak / vel_ref, 0.20, 1.0))
        hits.append(
            DrumHit(
                time_sec=t_onset,
                midi_note=midi_note,
                strength=strength,
                velocity_dyn=vel_dyn,
                source_stem=source_stem,
            )
        )
    return hits


def transcribe_drums(
    stem_paths: Dict[str, Path],
    drum_sub_paths: Dict[str, List[Path]],
) -> Tuple[List[DrumHit], Dict[str, np.ndarray]]:
    drum_audio_by_class: Dict[str, np.ndarray] = {}
    all_hits: List[DrumHit] = []

    if drum_sub_paths:
        for dclass, paths in drum_sub_paths.items():
            if dclass == "cymbals":
                # Detect crash (49) and ride (51) separately so loud rides do not mask crashes
                combined: Optional[np.ndarray] = None
                for p in paths:
                    arr = load_mono_48k(p)
                    pname = p.name.lower()
                    sub_name = "ride" if "ride" in pname else ("crash" if "crash" in pname else "cymbals")
                    sub_midi = 51 if sub_name == "ride" else DRUM_CLASSES[dclass]
                    if not is_stem_silent(arr, rms_thresh=0.0008, peak_thresh=0.008):
                        all_hits.extend(detect_drum_hits_in_audio(arr, sub_midi, sub_name))
                        drum_audio_by_class[sub_name] = arr
                    if combined is None:
                        combined = arr.copy()
                    else:
                        if len(arr) > len(combined):
                            padded = np.zeros_like(arr)
                            padded[: len(combined)] = combined
                            combined = padded
                        n = min(len(combined), len(arr))
                        combined[:n] += arr[:n]
                if combined is not None and not is_stem_silent(combined, rms_thresh=0.0008, peak_thresh=0.008):
                    drum_audio_by_class[dclass] = combined
                continue

            midi_note = DRUM_CLASSES[dclass]
            merged_audio: Optional[np.ndarray] = None
            for p in paths:
                arr = load_mono_48k(p)
                if merged_audio is None:
                    merged_audio = arr
                else:
                    n = min(len(merged_audio), len(arr))
                    merged_audio[:n] += arr[:n]
            if merged_audio is None or is_stem_silent(merged_audio):
                continue
            drum_audio_by_class[dclass] = merged_audio
            all_hits.extend(detect_drum_hits_in_audio(merged_audio, midi_note, dclass))
    elif "drums" in stem_paths:
        drums_mono = load_mono_48k(stem_paths["drums"])
        if not is_stem_silent(drums_mono):
            bands = {
                "kick": (25.0, 150.0),
                "snare": (180.0, 2200.0),
                "hihat": (6000.0, 16000.0),
                "toms": (100.0, 380.0),
                "cymbals": (4200.0, 12000.0),
            }
            for dclass, (lo, hi) in bands.items():
                filtered = _bandpass(drums_mono, lo, hi, TARGET_SR)
                if is_stem_silent(filtered):
                    continue
                drum_audio_by_class[dclass] = filtered
                all_hits.extend(detect_drum_hits_in_audio(filtered, DRUM_CLASSES[dclass], dclass))

    all_hits.sort(key=lambda h: (h.time_sec, h.midi_note))
    return all_hits, drum_audio_by_class


def _deglue_and_prune_track(
    notes: List[NoteEvent],
    program: int,
    step_sec: float = 0.125,
) -> List[NoteEvent]:
    if not notes:
        return []

    min_dur_sec = max(0.040, 0.35 * step_sec)
    merge_gap_sec = max(0.030, 0.45 * step_sec)
    overtone_win_sec = max(0.025, 0.45 * step_sec)

    # 1. Merge chunk-split same-pitch notes separated by < merge_gap_sec
    by_pitch: Dict[int, List[NoteEvent]] = {}
    for n in notes:
        by_pitch.setdefault(n.pitch, []).append(
            NoteEvent(n.start_sec, n.end_sec, n.pitch, n.confidence, n.velocity_dyn)
        )

    merged_all: List[NoteEvent] = []
    for _pitch, plist in by_pitch.items():
        plist.sort(key=lambda x: (x.start_sec, x.end_sec))
        cur_list: List[NoteEvent] = []
        for n in plist:
            if cur_list and (n.start_sec - cur_list[-1].end_sec) < merge_gap_sec:
                prev = cur_list[-1]
                prev.end_sec = max(prev.end_sec, n.end_sec)
                prev.confidence = max(prev.confidence, n.confidence)
                prev.velocity_dyn = max(prev.velocity_dyn, n.velocity_dyn)
            else:
                cur_list.append(n)
        merged_all.extend(cur_list)

    # 2. Drop reverb-tail / bleed blips (< min_dur_sec or low-vel overlapping stronger note)
    dur_filtered = [n for n in merged_all if (n.end_sec - n.start_sec) >= min_dur_sec]
    dur_filtered.sort(key=lambda x: (x.start_sec, -x.velocity_dyn, x.pitch))

    kept_vel: List[NoteEvent] = []
    for n in dur_filtered:
        if note_midi_vel(n) < 42:
            overlaps_stronger = any(
                (other is not n)
                and other.start_sec < (n.end_sec - 0.1 * step_sec)
                and other.end_sec > (n.start_sec + 0.1 * step_sec)
                and other.velocity_dyn >= (n.velocity_dyn + 0.05)
                and (other.end_sec - other.start_sec) >= min_dur_sec
                for other in dur_filtered
            )
            if overlaps_stronger:
                continue
        kept_vel.append(n)

    # 3. Prune simultaneous harmonic overtone ghosts (+12, +19, +24 within overtone_win_sec)
    #    Skip for chromatic percussion / bell programs (GM 8..15)
    if 8 <= program <= 15:
        return kept_vel

    is_overtone = [False] * len(kept_vel)
    for i, hi in enumerate(kept_vel):
        for j, lo in enumerate(kept_vel):
            if i == j or is_overtone[j]:
                continue
            diff = hi.pitch - lo.pitch
            if diff not in (12, 19, 24):
                continue
            vel_tol = 0.15 if lo.pitch < 45 else 0.06
            if abs(hi.start_sec - lo.start_sec) <= overtone_win_sec and hi.velocity_dyn <= lo.velocity_dyn + vel_tol:
                is_overtone[i] = True
                break

    return [n for idx, n in enumerate(kept_vel) if not is_overtone[idx]]


def _viterbi_monophonic_path(
    groups: List[List[Tuple[NoteEvent, int, float]]],
    mu_reg: float,
    step_sec: float,
    reg_weight: float,
    high_soft_limit: Optional[float] = None,
    low_soft_limit: Optional[float] = None,
) -> List[Tuple[NoteEvent, int]]:
    """Global DP / Viterbi decoder over quantized onset groups to prevent octave jumps & flip-flops."""
    if not groups:
        return []

    n_grp = len(groups)
    dp_scores: List[List[float]] = []
    back_ptrs: List[List[int]] = []

    def _emit_score(n: NoteEvent, bonus: float) -> float:
        dur_steps = max(1.0, (n.end_sec - n.start_sec) / max(step_sec, 1e-4))
        dur_sc = min(2.5, dur_steps * 0.45)
        reg_pen = reg_weight * abs(float(n.pitch) - mu_reg)
        if high_soft_limit is not None and n.pitch > high_soft_limit:
            reg_pen += 0.25 * ((float(n.pitch) - high_soft_limit) ** 1.5)
        if low_soft_limit is not None and n.pitch < low_soft_limit:
            reg_pen += 0.25 * ((low_soft_limit - float(n.pitch)) ** 1.5)
        return 6.0 * n.velocity_dyn + 2.0 * n.confidence + dur_sc + bonus - reg_pen

    def _trans_score(p_prev: int, p_cur: int) -> float:
        jump = abs(p_cur - p_prev)
        oct_pen = 5.0 if jump >= 12 else 0.0
        leap_pen = 0.45 * max(0, jump - 7)
        step_pen = 0.14 * jump
        return -(step_pen + leap_pen + oct_pen)

    first_scores = [_emit_score(n, bonus) for n, _prog, bonus in groups[0]]
    dp_scores.append(first_scores)
    back_ptrs.append([-1] * len(groups[0]))

    for t in range(1, n_grp):
        prev_grp = groups[t - 1]
        cur_grp = groups[t]
        cur_dp: List[float] = []
        cur_bp: List[int] = []
        for j, (cn, _cp, c_bonus) in enumerate(cur_grp):
            em = _emit_score(cn, c_bonus)
            best_val = -1e18
            best_i = 0
            for i, (pn, _pp, _pb) in enumerate(prev_grp):
                val = dp_scores[t - 1][i] + _trans_score(pn.pitch, cn.pitch) + em
                if val > best_val:
                    best_val = val
                    best_i = i
            cur_dp.append(best_val)
            cur_bp.append(best_i)
        dp_scores.append(cur_dp)
        back_ptrs.append(cur_bp)

    chosen_idx = [0] * n_grp
    chosen_idx[-1] = int(np.argmax(dp_scores[-1]))
    for t in range(n_grp - 1, 0, -1):
        chosen_idx[t - 1] = back_ptrs[t][chosen_idx[t]]

    return [(groups[t][chosen_idx[t]][0], groups[t][chosen_idx[t]][1]) for t in range(n_grp)]


def _enforce_monophonic_bass(
    candidates: List[Tuple[NoteEvent, bool]],
    grid: np.ndarray,
) -> List[NoteEvent]:
    """Build strictly monophonic bass line on the quantize grid via Viterbi DP."""
    if not candidates:
        return []

    step_sec = float(np.median(np.diff(grid))) if len(grid) > 1 else 0.125
    # Estimate data-driven bass register center from low/confident candidates
    low_pitches: List[float] = []
    low_weights: List[float] = []
    for n, is_ded in candidates:
        if n.pitch <= 55:
            w = n.velocity_dyn * max(0.05, n.end_sec - n.start_sec) * (2.0 if is_ded else 1.0)
            low_pitches.append(float(n.pitch))
            low_weights.append(w)
    if low_pitches:
        order_w = np.argsort(low_pitches)
        sp = np.asarray(low_pitches)[order_w]
        sw = np.cumsum(np.asarray(low_weights)[order_w])
        mu_bass = float(sp[np.searchsorted(sw, 0.45 * sw[-1])])
    else:
        mu_bass = 38.0

    # Group by quantized grid slot index
    by_slot: Dict[int, List[Tuple[NoteEvent, int, float]]] = {}
    for note, is_dedicated in candidates:
        if (note.end_sec - note.start_sec) < 0.35 * step_sec:
            continue
        k0 = quantize_index(note.start_sec, grid)
        k1 = quantize_index(note.end_sec, grid)
        if k1 <= k0:
            k1 = min(len(grid) - 1, k0 + 1)
        qs = float(grid[k0])
        qe = float(grid[k1]) if k1 > k0 else qs + step_sec
        qn = NoteEvent(qs, qe, note.pitch, note.confidence, note.velocity_dyn)
        bonus = (2.5 if is_dedicated else 0.0)
        by_slot.setdefault(k0, []).append((qn, 33, bonus))

    if not by_slot:
        return []

    groups = [by_slot[k] for k in sorted(by_slot.keys())]
    path = _viterbi_monophonic_path(
        groups,
        mu_reg=mu_bass,
        step_sec=step_sec,
        reg_weight=0.10,
        high_soft_limit=52.0,
    )

    mono: List[NoteEvent] = []
    for n, _prog in path:
        if mono:
            prev = mono[-1]
            if prev.end_sec > n.start_sec:
                prev.end_sec = n.start_sec
            if (prev.end_sec - prev.start_sec) < 0.5 * step_sec:
                mono.pop()
        mono.append(n)

    if mono and (mono[-1].end_sec - mono[-1].start_sec) < 0.5 * step_sec:
        mono.pop()
    return mono


def _enforce_monophonic_skyline(
    candidates: List[Tuple[NoteEvent, int, float]],
    grid: np.ndarray,
) -> Tuple[List[NoteEvent], List[int]]:
    """Extract strictly monophonic lead melody on the quantize grid via Viterbi DP."""
    if not candidates:
        return [], []

    step_sec = float(np.median(np.diff(grid))) if len(grid) > 1 else 0.125
    # Estimate data-driven lead register center (60th percentile of weighted candidates)
    pitches_w: List[float] = []
    weights_w: List[float] = []
    for n, _prog, sal in candidates:
        if (n.end_sec - n.start_sec) >= 0.35 * step_sec:
            w = n.velocity_dyn * max(0.05, n.end_sec - n.start_sec) * (1.0 + max(0.0, sal))
            pitches_w.append(float(n.pitch))
            weights_w.append(w)
    if pitches_w:
        order_w = np.argsort(pitches_w)
        sp = np.asarray(pitches_w)[order_w]
        sw = np.cumsum(np.asarray(weights_w)[order_w])
        mu_lead = float(sp[np.searchsorted(sw, 0.60 * sw[-1])])
    else:
        mu_lead = 68.0

    by_slot: Dict[int, List[Tuple[NoteEvent, int, float]]] = {}
    for n, prog, salience in candidates:
        if (n.end_sec - n.start_sec) < 0.35 * step_sec:
            continue
        k0 = quantize_index(n.start_sec, grid)
        k1 = quantize_index(n.end_sec, grid)
        if k1 <= k0:
            k1 = min(len(grid) - 1, k0 + 1)
        qs = float(grid[k0])
        qe = float(grid[k1]) if k1 > k0 else qs + step_sec
        qn = NoteEvent(qs, qe, n.pitch, n.confidence, n.velocity_dyn)
        prog_bonus = 1.5 if prog in (52, 53, 54, 64, 72, 80, 81) else (0.5 if prog in (0, 2, 48, 56) else 0.0)
        by_slot.setdefault(k0, []).append((qn, prog, 4.0 * salience + prog_bonus))

    if not by_slot:
        return [], []

    groups = [by_slot[k] for k in sorted(by_slot.keys())]
    path = _viterbi_monophonic_path(
        groups,
        mu_reg=mu_lead,
        step_sec=step_sec,
        reg_weight=0.08,
        low_soft_limit=52.0,
    )

    mono: List[NoteEvent] = []
    mono_progs: List[int] = []
    for n, prog in path:
        if mono:
            prev = mono[-1]
            if prev.end_sec > n.start_sec:
                prev.end_sec = n.start_sec
            if (prev.end_sec - prev.start_sec) < 0.5 * step_sec:
                mono.pop()
                mono_progs.pop()
        mono.append(n)
        mono_progs.append(prog)

    if mono and (mono[-1].end_sec - mono[-1].start_sec) < 0.5 * step_sec:
        mono.pop()
        mono_progs.pop()

    return mono, mono_progs


def _build_thinned_chords(
    candidates: List[Tuple[NoteEvent, int]],
    bass_notes: List[NoteEvent],
    lead_notes: List[NoteEvent],
    grid: np.ndarray,
    max_voices: int = 3,
    min_dur_steps: int = 2,
    min_reattack_steps: int = 2,
) -> Tuple[List[NoteEvent], int]:
    if not candidates:
        return [], 0

    step_sec = float(np.median(np.diff(grid))) if len(grid) > 1 else 0.125
    min_dur_sec = max(step_sec, min_dur_steps * step_sec)
    min_reattack_sec = max(step_sec, min_reattack_steps * step_sec)

    # Heal/merge consecutive same-pitch fragments separated by <= 1 grid step before thinning
    by_pitch: Dict[int, List[Tuple[NoteEvent, int]]] = {}
    for n, prog in candidates:
        by_pitch.setdefault(n.pitch, []).append((n, prog))

    merged_candidates: List[Tuple[NoteEvent, int]] = []
    for _pitch, items in by_pitch.items():
        items.sort(key=lambda item: item[0].start_sec)
        cur_n, cur_p = items[0]
        for nxt_n, nxt_p in items[1:]:
            if nxt_n.start_sec - cur_n.end_sec <= step_sec * 1.05:
                cur_n = NoteEvent(
                    cur_n.start_sec,
                    max(cur_n.end_sec, nxt_n.end_sec),
                    cur_n.pitch,
                    max(cur_n.confidence, nxt_n.confidence),
                    max(cur_n.velocity_dyn, nxt_n.velocity_dyn),
                )
            else:
                merged_candidates.append((cur_n, cur_p))
                cur_n, cur_p = nxt_n, nxt_p
        merged_candidates.append((cur_n, cur_p))

    quantized: List[Tuple[NoteEvent, int]] = []
    prog_counts: Dict[int, int] = {}

    for n, prog in merged_candidates:
        # Drop sub-grid transient blips instead of extending them into chords
        if (n.end_sec - n.start_sec) < 0.5 * step_sec:
            continue
        qs = quantize_time(n.start_sec, grid)
        qe = quantize_time(n.end_sec, grid)
        if qe - qs < min_dur_sec - 1e-4:
            qe = quantize_time(qs + min_dur_sec, grid)
            if qe <= qs:
                qe = qs + min_dur_sec
        quantized.append((NoteEvent(qs, qe, n.pitch, n.confidence, n.velocity_dyn), prog))
        prog_counts[prog] = prog_counts.get(prog, 0) + 1

    if not quantized:
        return [], 0

    # Estimate global 7-note scale pitch classes (Krumhansl-Schmuckler style) from weighted Bass+Lead+Chords
    pc_hist = np.zeros(12, dtype=np.float64)
    for n in bass_notes:
        pc_hist[n.pitch % 12] += 1.5 * n.velocity_dyn * max(step_sec, n.end_sec - n.start_sec)
    for n in lead_notes:
        pc_hist[n.pitch % 12] += 1.5 * n.velocity_dyn * max(step_sec, n.end_sec - n.start_sec)
    for n, _p in quantized:
        pc_hist[n.pitch % 12] += n.velocity_dyn * max(step_sec, n.end_sec - n.start_sec)

    major_prof = np.array([6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88])
    minor_prof = np.array([6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17])
    best_corr = -1e9
    scale_pcs: set[int] = set(range(12))
    if float(np.sum(pc_hist)) > 0.0 and float(np.std(pc_hist)) > 1e-12:
        for root in range(12):
            for prof, offsets in ((major_prof, (0, 2, 4, 5, 7, 9, 11)), (minor_prof, (0, 2, 3, 5, 7, 8, 10))):
                rot = np.roll(prof, root)
                corr = float(np.corrcoef(pc_hist, rot)[0, 1])
                if np.isfinite(corr) and corr > best_corr:
                    best_corr = corr
                    scale_pcs = {(root + off) % 12 for off in offsets}

    # Group slightly arpeggiated / offset chord tones into musical beat-subdivision windows
    group_win = max(step_sec, min_reattack_sec)
    quantized.sort(key=lambda item: (item[0].start_sec, -item[0].velocity_dyn, item[0].pitch))
    slices: List[Tuple[float, List[NoteEvent]]] = []
    for n, _prog in quantized:
        if not slices or (n.start_sec - slices[-1][0]) >= group_win - 1e-4:
            slices.append((n.start_sec, [n]))
        else:
            slices[-1][1].append(NoteEvent(slices[-1][0], max(slices[-1][0] + min_dur_sec, n.end_sec), n.pitch, n.confidence, n.velocity_dyn))

    def _active_pitches_at(notes_list: List[NoteEvent], t: float) -> set[int]:
        return {x.pitch % 12 for x in notes_list if x.start_sec <= t + step_sec and x.end_sec >= t + 0.1 * step_sec}

    active: List[NoteEvent] = []
    result: List[NoteEvent] = []
    last_slice_t = -1.0
    prev_centroid = 62.0

    for slot_t, slot_notes in slices:
        # Prune finished active voices
        active = [a for a in active if a.end_sec > slot_t + 1e-4]

        if last_slice_t >= 0.0 and (slot_t - last_slice_t) < min_reattack_sec - 1e-4:
            continue

        bass_pcs = _active_pitches_at(bass_notes, slot_t)
        active_leads = [l for l in lead_notes if l.start_sec <= slot_t + step_sec and l.end_sec >= slot_t + 0.1 * step_sec]
        lead_pcs = {l.pitch % 12 for l in active_leads}

        best_by_pc: Dict[int, NoteEvent] = {}
        for n in slot_notes:
            pc = n.pitch % 12
            if pc in bass_pcs and n.pitch < 56:
                continue
            if any(abs(l.pitch - n.pitch) <= 12 and (l.pitch % 12) == pc for l in active_leads):
                continue
            # Avoid harsh m2/M7 clashes against simultaneous Lead
            if any((abs(l.pitch - n.pitch) % 12) in (1, 11) for l in active_leads):
                continue
            # Drop weak out-of-scale ghost notes
            if pc not in scale_pcs and n.velocity_dyn < 0.55:
                continue

            prev_n = best_by_pc.get(pc)
            vl_bonus = -0.05 * abs(float(n.pitch) - prev_centroid)
            reg_bonus = 0.5 if 48 <= n.pitch <= 76 else -0.3
            scale_bonus = 0.4 if pc in scale_pcs else -0.6
            score_n = n.velocity_dyn * 2.0 + min(1.0, n.end_sec - n.start_sec) + vl_bonus + reg_bonus + scale_bonus
            if prev_n is None:
                best_by_pc[pc] = n
            else:
                vl_p = -0.05 * abs(float(prev_n.pitch) - prev_centroid)
                reg_p = 0.5 if 48 <= prev_n.pitch <= 76 else -0.3
                scale_p = 0.4 if (prev_n.pitch % 12) in scale_pcs else -0.6
                score_p = prev_n.velocity_dyn * 2.0 + min(1.0, prev_n.end_sec - prev_n.start_sec) + vl_p + reg_p + scale_p
                if score_n > score_p:
                    best_by_pc[pc] = n

        dedup_slot = list(best_by_pc.values())
        if not dedup_slot:
            continue

        # Common-tone retention: keep active voices whose PC is still in the new chord (up to 1 bar),
        # and release voices that are NOT common tones when a substantive new chord arrives
        max_hold_sec = 8.0 * step_sec
        slot_pcs = {n.pitch % 12 for n in dedup_slot}
        still_held: List[NoteEvent] = []
        for a in active:
            if (a.pitch % 12) in slot_pcs and (slot_t - a.start_sec) < max_hold_sec:
                # Extend common tone smoothly if the new slice sustains further
                matching = best_by_pc.get(a.pitch % 12)
                if matching is not None and matching.end_sec > a.end_sec:
                    a.end_sec = min(a.start_sec + max_hold_sec, matching.end_sec)
                still_held.append(a)
            elif len(dedup_slot) >= 2 and (slot_t - a.start_sec) >= min_reattack_sec - 1e-4:
                a.end_sec = slot_t
            elif (slot_t - a.start_sec) >= max_hold_sec:
                a.end_sec = slot_t
            else:
                still_held.append(a)
        active = still_held

        active_pcs = {a.pitch % 12 for a in active}
        dedup_slot = [n for n in dedup_slot if (n.pitch % 12) not in active_pcs]
        if not dedup_slot:
            last_slice_t = slot_t
            continue

        slots_free = max(0, max_voices - len(active))
        if slots_free == 0:
            continue

        dedup_slot.sort(
            key=lambda n: (
                n.velocity_dyn * 2.0
                + min(1.0, n.end_sec - n.start_sec)
                - 0.05 * abs(float(n.pitch) - prev_centroid)
                + (0.5 if 48 <= n.pitch <= 76 else 0.0)
            ),
            reverse=True,
        )
        chosen_slot = dedup_slot[:slots_free]
        for n in chosen_slot:
            c = NoteEvent(n.start_sec, n.end_sec, n.pitch, n.confidence, n.velocity_dyn)
            result.append(c)
            active.append(c)
        if active:
            prev_centroid = float(np.mean([a.pitch for a in active]))
        last_slice_t = slot_t

    # Final hard safety sweep guaranteeing polyphony <= max_voices even after quantization
    result.sort(key=lambda n: (n.start_sec, -n.velocity_dyn, n.pitch))
    safe_result: List[NoteEvent] = []
    active_safe: List[NoteEvent] = []
    for n in result:
        active_safe = [a for a in active_safe if a.end_sec > n.start_sec]
        if len(active_safe) < max_voices:
            safe_result.append(n)
            active_safe.append(n)

    dominant_prog = max(prog_counts.items(), key=lambda kv: kv[1])[0] if prog_counts else 0
    return safe_result, dominant_prog


def clean_drum_hits(drum_hits: List[DrumHit], min_refractory_sec: float = 0.085) -> List[DrumHit]:
    if not drum_hits:
        return []
    by_note: Dict[int, List[DrumHit]] = {}
    for h in drum_hits:
        by_note.setdefault(h.midi_note, []).append(h)

    cleaned: List[DrumHit] = []
    for _note, hits in by_note.items():
        hits.sort(key=lambda h: h.time_sec)
        kept: List[DrumHit] = []
        for h in hits:
            if kept and (h.time_sec - kept[-1].time_sec) < min_refractory_sec:
                if h.strength > kept[-1].strength or h.velocity_dyn > kept[-1].velocity_dyn:
                    kept[-1] = h
            else:
                kept.append(h)
        cleaned.extend(kept)

    cleaned.sort(key=lambda h: (h.time_sec, h.midi_note))
    return cleaned


def clean_arrangement(
    melodic_tracks: Dict[str, Tuple[int, List[NoteEvent]]],
    drum_hits: List[DrumHit],
    grid: np.ndarray,
    resolved_mode: str,
    melodic_audio: Optional[Dict[str, np.ndarray]] = None,
) -> Tuple[Dict[str, Tuple[int, List[NoteEvent]]], List[DrumHit]]:
    """Transform raw AMT output into a clean 4-5 track SID-ready arrangement."""
    raw_melodic_count = sum(len(notes) for _prog, notes in melodic_tracks.values())
    log.info("Running clean SID arrangement pass on %d raw melodic notes across %d tracks...", raw_melodic_count, len(melodic_tracks))

    # Step 1: De-glue & ghost-note prune each raw track
    step_sec = float(np.median(np.diff(grid))) if len(grid) > 1 else 0.125
    pruned_tracks: Dict[str, Tuple[int, List[NoteEvent]]] = {}
    for name, (prog, notes) in melodic_tracks.items():
        cleaned = _deglue_and_prune_track(notes, prog, step_sec=step_sec)
        if cleaned:
            pruned_tracks[name] = (prog, cleaned)

    # Identify optional sparse Bell / Chromatic Percussion track (GM 8..15 with <= 120 notes)
    bell_name: Optional[str] = None
    bell_track: Optional[Tuple[int, List[NoteEvent]]] = None
    if resolved_mode == "orchestral":
        for name, (prog, notes) in pruned_tracks.items():
            if 8 <= prog <= 15 and 4 <= len(notes) <= 120:
                # Cap bell/arp polyphony to <= 2 voices cleanly
                bell_notes, _ = _build_thinned_chords(
                    [(n, prog) for n in notes],
                    bass_notes=[],
                    lead_notes=[],
                    grid=grid,
                    max_voices=2,
                    min_dur_steps=1,
                    min_reattack_steps=1,
                )
                if bell_notes:
                    bell_name = name
                    bell_track = (prog, bell_notes)
                break

    # Step 2: Monophonic Bass (GM 33)
    dedicated_bass_notes: List[NoteEvent] = []
    for name, (prog, notes) in pruned_tracks.items():
        if prog == 33 or name.lower() == "bass":
            dedicated_bass_notes.extend(notes)

    bass_candidates: List[Tuple[NoteEvent, bool]] = [(n, True) for n in dedicated_bass_notes]
    used_for_bass: set[int] = {id(n) for n in dedicated_bass_notes}

    # If bass track is sparse (< 40 notes in orchestral or < 6 notes in band), harvest low-register fundamentals (<= 52)
    sparse_threshold = 40 if resolved_mode == "orchestral" else 6
    if len(dedicated_bass_notes) < sparse_threshold:
        for name, (prog, notes) in pruned_tracks.items():
            if prog == 33 or name.lower() == "bass" or name == bell_name:
                continue
            for n in notes:
                if n.pitch <= 52:
                    bass_candidates.append((n, False))
                    used_for_bass.add(id(n))

    bass_notes = _enforce_monophonic_bass(bass_candidates, grid=grid)

    # Step 3: Time-varying Bar-Salience Lead Melody (vocals vs other/piano per bar)
    step_sec = float(np.median(np.diff(grid))) if len(grid) > 1 else 0.125
    bar_sec = max(1.0, 16.0 * step_sec)
    lead_candidates: List[Tuple[NoteEvent, int, float]] = []
    used_for_lead: set[int] = set()

    eligible_lead_stems: List[str] = [
        name
        for name, (prog, _ns) in pruned_tracks.items()
        if prog != 33 and name.lower() != "bass" and name != bell_name
    ]

    if resolved_mode == "band" and eligible_lead_stems:
        max_t = max((n.end_sec for s in eligible_lead_stems for n in pruned_tracks[s][1]), default=0.0)
        n_bars = max(1, int(np.ceil(max_t / bar_sec)))
        # Pre-index notes per stem & bar
        stem_bar_notes: Dict[str, List[List[NoteEvent]]] = {
            s: [[] for _ in range(n_bars)] for s in eligible_lead_stems
        }
        for s in eligible_lead_stems:
            for n in pruned_tracks[s][1]:
                if id(n) in used_for_bass:
                    continue
                if s == "vocals" and n.pitch < 48:
                    continue
                if s != "vocals" and not (54 <= n.pitch <= 92):
                    continue
                b = min(n_bars - 1, max(0, int(n.start_sec / bar_sec)))
                stem_bar_notes[s][b].append(n)

        for b in range(n_bars):
            t0 = b * bar_sec
            t1 = (b + 1) * bar_sec
            bar_rms: Dict[str, float] = {}
            for s in eligible_lead_stems:
                if melodic_audio and s in melodic_audio:
                    arr = melodic_audio[s]
                    i0 = max(0, int(t0 * TARGET_SR))
                    i1 = min(len(arr), int(t1 * TARGET_SR))
                    bar_rms[s] = float(np.sqrt(np.mean(arr[i0:i1] ** 2))) if i1 > i0 else 0.0
                else:
                    b_notes = stem_bar_notes[s][b]
                    bar_rms[s] = float(sum(n.velocity_dyn for n in b_notes))
            total_rms = sum(bar_rms.values()) + 1e-8

            bar_scores: Dict[str, float] = {}
            for s in eligible_lead_stems:
                b_notes = stem_bar_notes[s][b]
                if not b_notes:
                    bar_scores[s] = -1e9
                    continue
                e_share = bar_rms[s] / total_rms
                vocal_prior = 0.30 if (s == "vocals" and e_share >= 0.22) else 0.0
                mean_vel = float(np.mean([n.velocity_dyn for n in b_notes]))
                arp_penalty = 0.0
                if s != "vocals" and len(b_notes) >= 6:
                    b_sorted = sorted(b_notes, key=lambda n: n.start_sec)
                    p_seq = [n.pitch for n in b_sorted]
                    ioi_seq = [b_sorted[i + 1].start_sec - b_sorted[i].start_sec for i in range(len(b_sorted) - 1)]
                    if is_cyclic_arpeggio_window(p_seq, ioi_seq):
                        arp_penalty = 0.25
                bar_scores[s] = e_share + vocal_prior + 0.25 * mean_vel - arp_penalty

            best_stem = max(eligible_lead_stems, key=lambda s: bar_scores[s])
            if bar_scores[best_stem] > -1e8:
                prog_b = pruned_tracks[best_stem][0]
                sal = float(np.clip(bar_scores[best_stem], 0.0, 1.5))
                for n in stem_bar_notes[best_stem][b]:
                    lead_candidates.append((n, prog_b, sal))
                    used_for_lead.add(id(n))
    else:
        for name, (prog, notes) in pruned_tracks.items():
            if prog == 33 or name.lower() == "bass" or name == bell_name:
                continue
            for n in notes:
                if id(n) not in used_for_bass and 54 <= n.pitch <= 92:
                    lead_candidates.append((n, prog, 0.5))
                    used_for_lead.add(id(n))

    lead_notes, lead_progs = _enforce_monophonic_skyline(lead_candidates, grid=grid)
    if lead_progs:
        prog_freq: Dict[int, int] = {}
        for p in lead_progs:
            prog_freq[p] = prog_freq.get(p, 0) + 1
        lead_prog = max(prog_freq.items(), key=lambda kv: kv[1])[0]
    else:
        lead_prog = 80

    # Step 4: Thinned Chords / Accompaniment (max 3 simultaneous voices)
    chord_candidates: List[Tuple[NoteEvent, int]] = []
    # Also exclude notes whose exact (onset, pitch) match selected Lead/Bass notes
    lead_sig = {(round(n.start_sec, 2), n.pitch) for n in lead_notes}
    bass_sig = {(round(n.start_sec, 2), n.pitch) for n in bass_notes}

    for name, (prog, notes) in pruned_tracks.items():
        if prog == 33 or name.lower() == "bass" or name == bell_name:
            continue
        for n in notes:
            if id(n) in used_for_bass:
                continue
            sig = (round(n.start_sec, 2), n.pitch)
            if sig in lead_sig or sig in bass_sig:
                continue
            # Exclude notes strictly covered by an identical-pitch Lead note
            if any(l.pitch == n.pitch and abs(l.start_sec - n.start_sec) <= 0.05 for l in lead_notes):
                continue
            chord_candidates.append((n, prog))

    chord_notes, chord_prog = _build_thinned_chords(
        chord_candidates,
        bass_notes=bass_notes,
        lead_notes=lead_notes,
        grid=grid,
        max_voices=3,
        min_dur_steps=2,
        min_reattack_steps=2,
    )
    if chord_prog == lead_prog and chord_notes:
        # Keep distinct GM program for Chords when Lead already uses that GM (e.g. Piano 0 vs Strings 48)
        chord_prog = 48 if lead_prog != 48 else 0

    cleaned_tracks: Dict[str, Tuple[int, List[NoteEvent]]] = {}
    if lead_notes:
        cleaned_tracks["Lead"] = (lead_prog, lead_notes)
    if bass_notes:
        cleaned_tracks["Bass"] = (33, bass_notes)
    if chord_notes:
        cleaned_tracks["Chords"] = (chord_prog, chord_notes)
    if bell_track is not None:
        cleaned_tracks["Arp/Bell"] = bell_track

    step_sec = float(np.median(np.diff(grid))) if len(grid) > 1 else 0.125
    cleaned_drums = clean_drum_hits(drum_hits, min_refractory_sec=0.75 * step_sec)

    total_clean_mel = sum(len(ns) for _p, ns in cleaned_tracks.values())
    log.info(
        "Clean arrangement summary: %d -> %d melodic notes across %d tracks; %d -> %d drum hits",
        raw_melodic_count,
        total_clean_mel,
        len(cleaned_tracks),
        len(drum_hits),
        len(cleaned_drums),
    )
    for tname, (tprog, tnotes) in cleaned_tracks.items():
        log.info(
            "  Clean track %-10s (GM %3d): %4d notes, max_polyphony=%d",
            tname,
            tprog,
            len(tnotes),
            measure_max_polyphony(tnotes),
        )

    return cleaned_tracks, cleaned_drums


def write_quantized_midi(
    out_midi: Path,
    tempo_bpm: float,
    grid: np.ndarray,
    melodic_tracks: Dict[str, Tuple[int, List[NoteEvent]]],
    drum_hits: List[DrumHit],
    quantize: int = 16,
) -> None:
    ticks_per_beat = 480
    subdivs = max(1, quantize // 4)
    tick_step = max(1, ticks_per_beat // subdivs)
    mid = mido.MidiFile(type=1, ticks_per_beat=ticks_per_beat)

    meta_track = mido.MidiTrack()
    meta_track.name = "Tempo"
    tempo_us = int(round(mido.bpm2tempo(tempo_bpm)))
    meta_track.append(mido.MetaMessage("set_tempo", tempo=tempo_us, time=0))
    meta_track.append(
        mido.MetaMessage(
            "time_signature",
            numerator=4,
            denominator=4,
            clocks_per_click=24,
            notated_32nd_notes_per_beat=8,
            time=0,
        )
    )
    meta_track.append(mido.MetaMessage("end_of_track", time=0))
    mid.tracks.append(meta_track)

    avail_channels = [0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12, 13, 14, 15]

    # Sort tracks deterministically by GM program, capping channel count cleanly
    ordered = [(name, prog, notes) for name, (prog, notes) in melodic_tracks.items() if notes]
    if len(ordered) > len(avail_channels):
        ordered.sort(key=lambda item: len(item[2]), reverse=True)
        ordered = ordered[: len(avail_channels)]
    ordered.sort(key=lambda item: item[1])

    for ch_idx, (track_name, program, notes) in enumerate(ordered):
        channel = avail_channels[ch_idx]
        track = mido.MidiTrack()
        track.append(mido.MetaMessage("track_name", name=track_name, time=0))
        track.append(mido.Message("program_change", channel=channel, program=int(np.clip(program, 0, 127)), time=0))

        events: List[Tuple[int, int, mido.Message]] = []
        for n in notes:
            k0 = quantize_index(n.start_sec, grid)
            k1 = quantize_index(n.end_sec, grid)
            if k1 <= k0:
                k1 = k0 + 1
            t0 = k0 * tick_step
            t1 = k1 * tick_step
            vel = int(np.clip(round(n.velocity_dyn * 115.0 + 12.0), 1, 127))
            events.append((t0, 1, mido.Message("note_on", channel=channel, note=n.pitch, velocity=vel, time=0)))
            events.append((t1, 0, mido.Message("note_off", channel=channel, note=n.pitch, velocity=0, time=0)))

        events.sort(key=lambda e: (e[0], e[1], e[2].note))
        last_tick = 0
        for tick, _order, msg in events:
            delta = max(0, tick - last_tick)
            track.append(msg.copy(time=delta))
            last_tick = tick
        track.append(mido.MetaMessage("end_of_track", time=0))
        mid.tracks.append(track)

    if drum_hits:
        drum_track = mido.MidiTrack()
        drum_track.append(mido.MetaMessage("track_name", name="drums", time=0))
        drum_events: List[Tuple[int, int, mido.Message]] = []
        seen_onsets = set()
        drum_dur_ticks = max(1, tick_step // 2)
        for h in drum_hits:
            k0 = quantize_index(h.time_sec, grid)
            t0 = k0 * tick_step
            key = (t0, h.midi_note)
            if key in seen_onsets:
                continue
            seen_onsets.add(key)
            t1 = t0 + drum_dur_ticks
            vel = int(np.clip(round(h.velocity_dyn * 115.0 + 12.0), 1, 127))
            drum_events.append((t0, 1, mido.Message("note_on", channel=9, note=h.midi_note, velocity=vel, time=0)))
            drum_events.append((t1, 0, mido.Message("note_off", channel=9, note=h.midi_note, velocity=0, time=0)))

        drum_events.sort(key=lambda e: (e[0], e[1], e[2].note))
        last_tick = 0
        for tick, _order, msg in drum_events:
            delta = max(0, tick - last_tick)
            drum_track.append(msg.copy(time=delta))
            last_tick = tick
        drum_track.append(mido.MetaMessage("end_of_track", time=0))
        mid.tracks.append(drum_track)

    out_midi.parent.mkdir(parents=True, exist_ok=True)
    mid.save(str(out_midi))
    log.info("Wrote quantized MIDI: %s (%d tracks)", out_midi, len(mid.tracks))


def _peak_normalize(audio: np.ndarray, target_peak: float = 0.85) -> np.ndarray:
    peak = float(np.max(np.abs(audio)))
    if peak < 1e-6:
        return audio.astype(np.float32)
    return (audio * (target_peak / peak)).astype(np.float32)


def _apply_edge_fades(audio: np.ndarray, fade_in_ms: float = 2.0, fade_out_ms: float = 8.0) -> np.ndarray:
    out = audio.copy()
    n_in = min(len(out) // 4, int(round(fade_in_ms * 0.001 * TARGET_SR)))
    n_out = min(len(out) // 4, int(round(fade_out_ms * 0.001 * TARGET_SR)))
    if n_in > 1:
        out[:n_in] *= np.linspace(0.0, 1.0, n_in, dtype=np.float32)
    if n_out > 1:
        out[-n_out:] *= np.linspace(1.0, 0.0, n_out, dtype=np.float32)
    return out


def _compute_local_snr(audio: np.ndarray, start_sec: float, end_sec: float) -> float:
    i0 = max(0, int(start_sec * TARGET_SR))
    i1 = min(len(audio), max(i0 + 1, int(end_sec * TARGET_SR)))
    sig_rms = float(np.sqrt(np.mean(audio[i0:i1] ** 2))) + 1e-8

    pre0 = max(0, int((start_sec - 0.05) * TARGET_SR))
    pre1 = i0
    if pre1 - pre0 > 16:
        noise_rms = float(np.sqrt(np.mean(audio[pre0:pre1] ** 2))) + 1e-8
    else:
        noise_rms = float(np.percentile(np.abs(audio), 25)) + 1e-8
    return 20.0 * float(np.log10(sig_rms / noise_rms))


def _write_melodic_ref_candidates(
    program: int,
    chosen_pool: List[Tuple[float, NoteEvent, float]],
    audio_48k: np.ndarray,
    refs_dir: Path,
    max_refs: int,
) -> List[dict]:
    total_sec = len(audio_48k) / TARGET_SR
    chosen_pool.sort(key=lambda item: item[0], reverse=True)

    selected: List[Tuple[NoteEvent, float]] = []
    seen_pitches = set()
    for _score, n, next_start in chosen_pool:
        if len(selected) >= max_refs:
            break
        if n.pitch not in seen_pitches or len(chosen_pool) <= max_refs:
            selected.append((n, next_start))
            seen_pitches.add(n.pitch)

    if len(selected) < max_refs:
        for _score, n, next_start in chosen_pool:
            if len(selected) >= max_refs:
                break
            if all(existing is not n for existing, _ in selected):
                selected.append((n, next_start))

    results: List[dict] = []
    for ref_idx, (n, next_start) in enumerate(selected):
        slice_start = max(0.0, n.start_sec - 0.005)
        tail_limit = min(total_sec, n.end_sec + 0.15)
        if next_start > n.end_sec + 0.02:
            tail_limit = min(tail_limit, next_start - 0.015)
        slice_end = max(slice_start + 0.05, tail_limit)

        i0 = int(round(slice_start * TARGET_SR))
        i1 = min(len(audio_48k), int(round(slice_end * TARGET_SR)))
        snippet = audio_48k[i0:i1]
        if snippet.size < int(0.04 * TARGET_SR) or float(np.max(np.abs(snippet))) < 1e-4:
            continue

        snippet = _apply_edge_fades(_peak_normalize(snippet, 0.85))
        # Verify true fundamental F0 via YIN to avoid 1-2 octave label mismatches
        ref_pitch = int(n.pitch)
        try:
            f0 = librosa.yin(snippet, fmin=28.0, fmax=3600.0, sr=TARGET_SR, frame_length=4096, hop_length=512)
            valid_f0 = f0[np.isfinite(f0) & (f0 > 28.0) & (f0 < 3600.0)]
            min_frames = 1 if snippet.size < 4096 else 3
            if valid_f0.size >= min_frames:
                midi_est = float(np.median(librosa.hz_to_midi(valid_f0)))
                est_round = int(round(midi_est))
                diff_oct = abs(est_round - ref_pitch)
                if diff_oct in (11, 12, 13, 23, 24, 25):
                    log.info(
                        "  Ref F0 octave fix (GM %d): label %d -> %.1f (using %d)",
                        program,
                        ref_pitch,
                        midi_est,
                        est_round,
                    )
                    ref_pitch = int(np.clip(est_round, 21, 108))
                elif diff_oct > 4:
                    continue
                # Odd-harmonic parity guard against -1 octave subharmonic lock
                f0_hz_chk = float(librosa.midi_to_hz(ref_pitch))
                if ref_pitch <= 84 and _odd_harmonic_ratio(snippet, f0_hz_chk, TARGET_SR) < 0.15:
                    log.info(
                        "  Ref F0 odd-harmonic parity fix (GM %d): %d -> %d",
                        program,
                        ref_pitch,
                        min(108, ref_pitch + 12),
                    )
                    ref_pitch = min(108, ref_pitch + 12)
        except Exception as exc:
            log.debug("YIN F0 verification skipped for GM %d: %s", program, exc)

        wav_name = f"prog_{program}_{ref_idx}.wav"
        sf.write(str(refs_dir / wav_name), snippet, TARGET_SR, subtype="PCM_16")

        gate_sec = round(float(np.clip(n.end_sec - n.start_sec, 0.05, 2.0)), 4)
        results.append(
            {
                "wav_path": f"refs/{wav_name}",
                "midi_pitch": ref_pitch,
                "gate_sec": gate_sec,
                "velocity_dyn": round(float(n.velocity_dyn), 4),
            }
        )

    return results


def _odd_harmonic_ratio(snippet: np.ndarray, f0_hz: float, sr: int) -> float:
    """Computes fraction of harmonic power on odd harmonics (1,3,5,7*f0) vs (1..8*f0).
    Values < 0.15 strongly indicate a -1 octave subharmonic error."""
    if f0_hz <= 20.0 or snippet.size < 256:
        return 1.0
    n_fft = 1 << int(np.ceil(np.log2(max(2048, min(snippet.size, 16384)))))
    win = np.hanning(min(snippet.size, n_fft))
    seg = snippet[: win.size] * win
    spec = np.abs(np.fft.rfft(seg, n=n_fft)) ** 2
    df = sr / float(n_fft)
    odd_e = 0.0
    tot_e = 0.0
    for k in range(1, 9):
        fk = k * f0_hz
        if fk >= sr * 0.45:
            break
        b = int(round(fk / df))
        tol_bins = max(1, int(round(fk * 0.03 / df)))
        lo = max(1, b - tol_bins)
        hi = min(spec.size, b + tol_bins + 1)
        e = float(np.sum(spec[lo:hi]))
        tot_e += e
        if (k % 2) == 1:
            odd_e += e
    return (odd_e / tot_e) if tot_e > 1e-12 else 1.0


def is_cyclic_arpeggio_window(pitches: List[int], iois_sec: List[float]) -> bool:
    """Detects cyclic 3- or 4-note accompaniment arpeggios via pitch-class lag autocorrelation
    and uniform inter-onset intervals (IOI)."""
    if len(pitches) < 6 or len(iois_sec) < 5:
        return False
    arr = np.array(pitches, dtype=np.float64)
    pc = np.mod(arr, 12.0)
    if len(set(int(x) for x in pc.tolist())) < 2:
        return False
    best_lag_match = 0.0
    for lag in (3, 4, 6):
        if len(pc) > lag:
            matches = np.mean(pc[:-lag] == pc[lag:])
            if matches > best_lag_match:
                best_lag_match = float(matches)
    valid_iois = [dt for dt in iois_sec if dt > 0.02]
    if len(valid_iois) < 5:
        return False
    ioi_arr = np.array(valid_iois, dtype=np.float64)
    med_ioi = float(np.median(ioi_arr))
    ioi_cv = float(np.std(ioi_arr) / max(1e-4, med_ioi))
    return best_lag_match >= 0.65 and med_ioi <= 0.20 and ioi_cv <= 0.25


def extract_melodic_refs_band(
    program: int,
    notes: List[NoteEvent],
    audio_48k: np.ndarray,
    refs_dir: Path,
    max_refs: int = 3,
) -> List[dict]:
    if not notes or is_stem_silent(audio_48k):
        return []

    total_sec = len(audio_48k) / TARGET_SR
    strict_candidates: List[Tuple[float, NoteEvent, float]] = []
    relaxed_candidates: List[Tuple[float, NoteEvent, float]] = []

    for idx, n in enumerate(notes):
        dur = n.end_sec - n.start_sec
        if dur < 0.08:
            continue

        has_overlap_strict = False
        next_start = total_sec
        for j, other in enumerate(notes):
            if j == idx:
                continue
            if other.start_sec > n.start_sec:
                next_start = min(next_start, other.start_sec)
            if other.end_sec > (n.start_sec - 0.05) and other.start_sec < (n.end_sec + 0.10):
                has_overlap_strict = True

        snr_db = _compute_local_snr(audio_48k, n.start_sec, n.end_sec)
        score = snr_db + 8.0 * n.confidence + 4.0 * n.velocity_dyn

        if not has_overlap_strict and 0.20 <= dur <= 1.00:
            strict_candidates.append((score, n, next_start))
        elif 0.12 <= dur <= 1.50:
            overlap_penalty = 15.0 if has_overlap_strict else 0.0
            relaxed_candidates.append((score - overlap_penalty, n, next_start))

    pool = strict_candidates if strict_candidates else relaxed_candidates
    return _write_melodic_ref_candidates(program, pool, audio_48k, refs_dir, max_refs)


def extract_melodic_refs_orchestral(
    program: int,
    notes: List[NoteEvent],
    all_notes_across_tracks: List[NoteEvent],
    no_drums_audio_48k: np.ndarray,
    refs_dir: Path,
    max_refs: int = 3,
    min_snr_db: float = 12.0,
) -> List[dict]:
    """Extract snippets ONLY when notes are isolated across the entire orchestra mix."""
    if not notes or is_stem_silent(no_drums_audio_48k):
        return []

    total_sec = len(no_drums_audio_48k) / TARGET_SR
    strict_candidates: List[Tuple[float, NoteEvent, float]] = []

    for n in notes:
        dur = n.end_sec - n.start_sec
        if not (0.20 <= dur <= 1.00):
            continue

        has_overlap = False
        next_start = total_sec
        for other in all_notes_across_tracks:
            if other is n:
                continue
            if other.start_sec > n.start_sec:
                next_start = min(next_start, other.start_sec)
            if other.end_sec > (n.start_sec - 0.05) and other.start_sec < (n.end_sec + 0.10):
                has_overlap = True
                break

        if has_overlap:
            continue

        snr_db = _compute_local_snr(no_drums_audio_48k, n.start_sec, n.end_sec)
        if snr_db < min_snr_db:
            continue

        score = snr_db + 8.0 * n.confidence + 4.0 * n.velocity_dyn
        strict_candidates.append((score, n, next_start))

    if not strict_candidates:
        return []
    return _write_melodic_ref_candidates(program, strict_candidates, no_drums_audio_48k, refs_dir, max_refs)


def extract_drum_refs(
    drum_hits: List[DrumHit],
    drum_audio_by_class: Dict[str, np.ndarray],
    refs_dir: Path,
) -> Dict[str, dict]:
    refs: Dict[str, dict] = {}
    hits_by_class: Dict[str, List[DrumHit]] = {}
    for h in drum_hits:
        hits_by_class.setdefault(h.source_stem, []).append(h)

    drum_targets = [
        ("kick", 36, "kick"),
        ("snare", 38, "snare"),
        ("hihat", 42, "hihat"),
        ("toms", 47, "toms"),
        ("crash", 49, "cymbals"),
        ("ride", 51, "cymbals"),
        ("cymbals", 49, "cymbals"),
    ]
    for hit_key, midi_note, fallback_audio_key in drum_targets:
        if str(midi_note) in refs:
            continue
        audio_48k = drum_audio_by_class.get(hit_key)
        if audio_48k is None:
            audio_48k = drum_audio_by_class.get(fallback_audio_key)
        hits = hits_by_class.get(hit_key, [])
        if audio_48k is None or not hits or is_stem_silent(audio_48k):
            continue

        total_sec = len(audio_48k) / TARGET_SR
        best_score = -1e9
        best_hit: Optional[DrumHit] = None
        best_next_t = total_sec

        for idx, h in enumerate(hits):
            next_t = hits[idx + 1].time_sec if idx + 1 < len(hits) else total_sec
            prev_t = hits[idx - 1].time_sec if idx > 0 else -1.0
            isolated = (h.time_sec - prev_t) >= 0.08 and (next_t - h.time_sec) >= 0.16
            snr_db = _compute_local_snr(audio_48k, h.time_sec, min(total_sec, h.time_sec + 0.14))
            score = snr_db + (12.0 if isolated else 0.0) + 5.0 * h.strength
            if score > best_score:
                best_score = score
                best_hit = h
                best_next_t = next_t

        if best_hit is None:
            continue

        slice_start = max(0.0, best_hit.time_sec - 0.005)
        slice_end = min(total_sec, best_hit.time_sec + 0.25)
        if best_next_t > best_hit.time_sec + 0.08:
            slice_end = min(slice_end, best_next_t - 0.015)

        i0 = int(round(slice_start * TARGET_SR))
        i1 = min(len(audio_48k), int(round(slice_end * TARGET_SR)))
        snippet = audio_48k[i0:i1]
        if snippet.size < int(0.03 * TARGET_SR) or float(np.max(np.abs(snippet))) < 1e-4:
            continue

        snippet = _apply_edge_fades(_peak_normalize(snippet, 0.85), fade_in_ms=1.0, fade_out_ms=10.0)
        wav_name = f"drum_{midi_note}.wav"
        sf.write(str(refs_dir / wav_name), snippet, TARGET_SR, subtype="PCM_16")

        abs_snip = np.abs(snippet)
        above = np.where(abs_snip >= 0.05 * float(np.max(abs_snip)))[0]
        gate_sec = float((above[-1] - above[0]) / TARGET_SR) if above.size > 0 else 0.14
        gate_sec = round(float(np.clip(gate_sec, 0.06, 0.35)), 4)

        refs[str(midi_note)] = {
            "wav_path": f"refs/{wav_name}",
            "midi_pitch": int(midi_note),
            "gate_sec": gate_sec,
            "velocity_dyn": round(float(best_hit.velocity_dyn), 4),
        }

    return refs


def run_pipeline(args: argparse.Namespace) -> Path:
    input_path = Path(args.input).resolve()
    if not input_path.exists():
        raise FileNotFoundError(f"Input audio not found: {input_path}")

    out_dir = Path(args.out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    stems_dir = out_dir / "stems"
    refs_dir = out_dir / "refs"
    refs_dir.mkdir(parents=True, exist_ok=True)
    model_dir = Path(args.model_dir).resolve()

    # 1. Decode
    decoded_wav = out_dir / "decoded_48k.wav"
    decode_audio_ffmpeg(input_path, decoded_wav, TARGET_SR)
    decoded_info = sf.info(str(decoded_wav))
    if decoded_info.frames <= 0 or decoded_info.samplerate <= 0:
        raise RuntimeError(f"Decoded audio is empty or invalid: {decoded_wav}")
    duration_sec = float(decoded_info.frames) / float(decoded_info.samplerate)

    # 2. Stem separation (+ auto mode resolution)
    resolved_mode, stem_paths, drum_sub_paths, no_drums_wav = separate_stems(
        decoded_wav=decoded_wav,
        stems_dir=stems_dir,
        model_dir=model_dir,
        sep_model=args.sep_model,
        use_drumsep=args.drumsep,
        mode=args.mode,
    )

    # 3. Beat & Tempo tracking
    tempo_bpm, beats = track_beats_and_tempo(decoded_wav, model_dir, duration_sec=duration_sec)
    grid = build_quantize_grid(duration_sec, tempo_bpm, beats, args.quantize)

    # 4. Transcription
    drum_hits, drum_audio_by_class = transcribe_drums(stem_paths, drum_sub_paths)
    log.info("Detected %d drum hits across %d classes", len(drum_hits), len(drum_audio_by_class))

    melodic_tracks: Dict[str, Tuple[int, List[NoteEvent]]] = {}
    melodic_refs: Dict[str, List[dict]] = {}
    no_drums_mono: Optional[np.ndarray] = None
    melodic_audio: Dict[str, np.ndarray] = {}

    if resolved_mode == "orchestral":
        assert no_drums_wav is not None
        no_drums_mono = load_mono_48k(no_drums_wav)
        if not is_stem_silent(no_drums_mono):
            try:
                melodic_tracks, fallback_drums = transcribe_with_yourmt3(no_drums_wav, no_drums_mono, model_dir)
                if not drum_hits and fallback_drums:
                    drum_hits = fallback_drums
                    log.info("Using %d drum hits from YourMT3+ fallback", len(drum_hits))
            except Exception as exc:
                log.warning("YourMT3+ failed (%s); falling back to basic-pitch on no_drums.", exc)
                bp_model = load_basic_pitch_model()
                notes = transcribe_melodic_stem_basic_pitch(no_drums_wav, no_drums_mono, bp_model, tempo_bpm, "other")
                if notes:
                    melodic_tracks["Strings"] = (48, notes)
    else:
        bp_model = load_basic_pitch_model()
        loaded_stems: List[Tuple[str, int, Path, np.ndarray]] = []
        mix_ref_peak = 0.0
        for stem_name, program in MELODIC_GM_PROGRAMS.items():
            stem_wav = stem_paths.get(stem_name)
            if stem_wav is None or not stem_wav.exists():
                continue
            audio_48k = load_mono_48k(stem_wav)
            if is_stem_silent(audio_48k):
                log.info("Skipping silent stem: %s", stem_name)
                continue
            mix_ref_peak = max(mix_ref_peak, float(np.max(np.abs(audio_48k))))
            loaded_stems.append((stem_name, program, stem_wav, audio_48k))

        for stem_name, program, stem_wav, audio_48k in loaded_stems:
            melodic_audio[stem_name] = audio_48k
            log.info("Transcribing melodic stem '%s' (GM %d)...", stem_name, program)
            notes = transcribe_melodic_stem_basic_pitch(
                stem_wav, audio_48k, bp_model, tempo_bpm, stem_name, mix_ref_peak=mix_ref_peak
            )
            log.info("  -> %d notes detected in '%s'", len(notes), stem_name)
            if notes:
                melodic_tracks[stem_name] = (program, notes)

    # Optional Clean SID Arrangement Pass
    if args.arrangement == "clean":
        melodic_tracks, drum_hits = clean_arrangement(
            melodic_tracks=melodic_tracks,
            drum_hits=drum_hits,
            grid=grid,
            resolved_mode=resolved_mode,
            melodic_audio=melodic_audio,
        )

    # Clear any stale reference WAVs before writing refs for the final arrangement
    for old_wav in refs_dir.glob("*.wav"):
        old_wav.unlink(missing_ok=True)

    if resolved_mode == "orchestral" and no_drums_mono is not None:
        all_notes_across_tracks = [n for (_prog, notes) in melodic_tracks.values() for n in notes]
        for track_name, (program, notes) in melodic_tracks.items():
            refs_list = extract_melodic_refs_orchestral(
                program=program,
                notes=notes,
                all_notes_across_tracks=all_notes_across_tracks,
                no_drums_audio_48k=no_drums_mono,
                refs_dir=refs_dir,
                max_refs=3,
            )
            if refs_list:
                melodic_refs[str(program)] = refs_list
                log.info("  Extracted %d clean solo snippet(s) for GM %d (%s)", len(refs_list), program, track_name)
            else:
                log.info("  Omitted GM %d (%s) from audio_refs (dense polyphony -> .sidfont/SF2 fallback)", program, track_name)
    elif melodic_audio:
        prog_to_stem = {prog: sname for sname, prog in MELODIC_GM_PROGRAMS.items()}
        fallback_stem_audio = next(iter(melodic_audio.values()))
        for track_name, (program, notes) in melodic_tracks.items():
            stem_key = track_name if track_name in melodic_audio else prog_to_stem.get(program)
            stem_arr = melodic_audio.get(stem_key, fallback_stem_audio) if stem_key else fallback_stem_audio
            refs_list = extract_melodic_refs_band(
                program=program,
                notes=notes,
                audio_48k=stem_arr,
                refs_dir=refs_dir,
                max_refs=3,
            )
            if refs_list:
                melodic_refs[str(program)] = refs_list

    out_midi = out_dir / "transcribed.mid"
    write_quantized_midi(out_midi, tempo_bpm, grid, melodic_tracks, drum_hits, quantize=args.quantize)

    drum_refs = extract_drum_refs(drum_hits, drum_audio_by_class, refs_dir)
    refs_payload = {
        "source_audio": str(input_path),
        "mode": resolved_mode,
        "arrangement": args.arrangement,
        "tempo_bpm": float(tempo_bpm),
        "melodic": melodic_refs,
        "drums": drum_refs,
    }
    out_refs_json = out_dir / "audio_refs.json"
    out_refs_json.write_text(json.dumps(refs_payload, indent=2), encoding="utf-8")
    log.info("Wrote reference manifest: %s", out_refs_json)
    return out_refs_json


def parse_args(argv: Optional[List[str]] = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Audio2Sid [BETA] Phase A: Stem Separation, MIDI Transcription & Ref Extractor")
    parser.add_argument("--input", required=True, help="Input audio path (mp3, ogg, flac, wav)")
    parser.add_argument("--out-dir", required=True, help="Output directory for stems, MIDI, and refs")
    parser.add_argument(
        "--mode",
        choices=["auto", "band", "orchestral"],
        default="auto",
        help="Separation & transcription mode: auto, band, or orchestral (default: auto)",
    )
    parser.add_argument(
        "--arrangement",
        choices=["clean", "raw"],
        default="clean",
        help="MIDI arrangement pass: clean (SID-ready 4-5 tracks) or raw (all detected tracks) (default: clean)",
    )
    parser.add_argument(
        "--sep-model",
        default=DEFAULT_SEP_MODEL,
        help=f"audio-separator model filename (default: {DEFAULT_SEP_MODEL}; orchestral uses {DEFAULT_ORCH_SEP_MODEL})",
    )
    parser.add_argument(
        "--drumsep",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="Enable MDX23C-DrumSep sub-stem separation (default: True; use --no-drumsep to disable)",
    )
    parser.add_argument(
        "--quantize",
        type=int,
        choices=[16, 32],
        default=16,
        help="MIDI grid quantization subdivision (16 or 32, default: 16)",
    )
    parser.add_argument(
        "--model-dir",
        default=str(DEFAULT_MODEL_DIR),
        help=f"Directory to cache downloaded models (default: {DEFAULT_MODEL_DIR})",
    )
    return parser.parse_args(argv)


def main(argv: Optional[List[str]] = None) -> int:
    args = parse_args(argv)
    run_pipeline(args)
    return 0


if __name__ == "__main__":
    sys.exit(main())
