#!/usr/bin/env python3
"""
Audio2Sid Phase A Prototype Pipeline:
  1. Decode input audio -> 48 kHz stereo WAV via ffmpeg
  2. Stem separation via audio-separator on CUDA (htdemucs_6s + optional MDX23C-DrumSep)
  3. Beat & tempo tracking via beat_this (with librosa fallback)
  4. Polyphonic melodic transcription via basic-pitch + drum onset peak picking -> transcribed.mid
  5. Isolated single-note reference snippet extraction -> refs/*.wav + audio_refs.json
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
DEFAULT_MODEL_DIR = Path(r"P:\GameDev\Dev\ChipForgeStudio\audio2sid_models")
DEFAULT_SEP_MODEL = "htdemucs_6s.yaml"
DRUMSEP_MODEL = "MDX23C-DrumSep-aufr33-jarredou.ckpt"

MELODIC_GM_PROGRAMS: Dict[str, int] = {
    "piano": 0,
    "bass": 33,
    "guitar": 25,
    "vocals": 54,
    "other": 81,
}

DRUM_CLASSES: Dict[str, int] = {
    "kick": 36,
    "snare": 38,
    "hihat": 42,
    "toms": 47,
    "cymbals": 49,
}

# Mapping from MDX23C-DrumSep output stem labels to canonical drum classes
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


@dataclass
class DrumHit:
    time_sec: float
    midi_note: int
    strength: float
    velocity_dyn: float
    source_stem: str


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
    proc = subprocess.run(cmd, capture_output=True, text=True)
    if proc.returncode != 0:
        raise RuntimeError(f"ffmpeg decode failed ({proc.returncode}): {proc.stderr.strip()}")


def load_mono_48k(wav_path: Path) -> np.ndarray:
    audio, sr = sf.read(str(wav_path), dtype="float32", always_2d=True)
    mono = np.mean(audio, axis=1).astype(np.float32)
    if sr != TARGET_SR:
        mono = librosa.resample(mono, orig_sr=sr, target_sr=TARGET_SR).astype(np.float32)
    return mono


def is_stem_silent(audio: np.ndarray, rms_thresh: float = 0.002, peak_thresh: float = 0.015) -> bool:
    if audio.size == 0:
        return True
    rms = float(np.sqrt(np.mean(audio * audio)))
    peak = float(np.max(np.abs(audio)))
    return rms < rms_thresh and peak < peak_thresh


def _extract_stem_tag(filename: str) -> str:
    # audio-separator formats outputs like "<name>_(Vocals)_<model>.wav"
    matches = re.findall(r"_\(([^)]+)\)_", filename)
    if matches:
        return matches[-1].strip().lower()
    stem = Path(filename).stem.lower()
    for token in ("vocals", "drums", "bass", "guitar", "piano", "other", "kick", "snare", "toms", "hh", "ride", "crash"):
        if token in stem:
            return token
    return stem


def _resolve_sep_output_paths(output_dir: Path, returned_files: List[str]) -> Dict[str, Path]:
    resolved: Dict[str, Path] = {}
    for item in returned_files:
        p = Path(item)
        if not p.is_absolute():
            p = output_dir / p
        if not p.exists():
            # Fallback search inside output_dir
            candidate = output_dir / p.name
            if candidate.exists():
                p = candidate
        if p.exists():
            tag = _extract_stem_tag(p.name)
            resolved[tag] = p
    return resolved


@contextlib.contextmanager
def _pushd(target_dir: Path):
    prev = Path.cwd()
    os.chdir(str(target_dir))
    try:
        yield
    finally:
        os.chdir(str(prev))


def separate_stems(
    decoded_wav: Path,
    stems_dir: Path,
    model_dir: Path,
    sep_model: str,
    use_drumsep: bool,
) -> Tuple[Dict[str, Path], Dict[str, List[Path]]]:
    from audio_separator.separator import Separator

    stems_dir.mkdir(parents=True, exist_ok=True)
    model_dir.mkdir(parents=True, exist_ok=True)

    log.info("Running stem separation (%s) on audio-separator...", sep_model)
    separator = Separator(
        log_level=logging.INFO,
        model_file_dir=str(model_dir),
        output_dir=str(stems_dir),
        output_format="WAV",
        sample_rate=TARGET_SR,
        use_soundfile=True,
    )

    try:
        separator.load_model(model_filename=sep_model)
    except Exception as exc:
        if sep_model != DEFAULT_SEP_MODEL:
            log.warning("Failed to load sep-model '%s' (%s); falling back to %s", sep_model, exc, DEFAULT_SEP_MODEL)
            separator.load_model(model_filename=DEFAULT_SEP_MODEL)
        else:
            raise

    with _pushd(stems_dir):
        out_files = separator.separate(str(decoded_wav))
    stem_paths = _resolve_sep_output_paths(stems_dir, out_files)
    log.info("Separated stems: %s", {k: v.name for k, v in stem_paths.items()})

    drum_sub_paths: Dict[str, List[Path]] = {}
    drums_wav = stem_paths.get("drums")
    if use_drumsep and drums_wav is not None and drums_wav.exists():
        drums_mono = load_mono_48k(drums_wav)
        if not is_stem_silent(drums_mono):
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
                    inst.clear_gpu_cache()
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
                else:
                    with _pushd(drum_dir):
                        drum_files = drum_sep.separate(str(drums_wav))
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
                log.info("DrumSep sub-stems: %s", {k: [x.name for x in v] for k, v in drum_sub_paths.items()})
            except Exception as exc:
                log.warning("DrumSep failed (%s); falling back to band-split drum peak picking.", exc)
                drum_sub_paths.clear()

    return stem_paths, drum_sub_paths


def track_beats_and_tempo(decoded_wav: Path, model_dir: Path) -> Tuple[float, np.ndarray]:
    os.environ["TORCH_HOME"] = str(model_dir / "torch_hub")
    (model_dir / "torch_hub").mkdir(parents=True, exist_ok=True)

    beats = np.array([], dtype=np.float64)
    try:
        import torch
        torch.hub.set_dir(str(model_dir / "torch_hub"))
        from beat_this.inference import File2Beats

        device = "cuda" if torch.cuda.is_available() else "cpu"
        log.info("Tracking beats & tempo via beat_this (device=%s)...", device)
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
        tempo_val = float(np.atleast_1d(tempo)[0]) if tempo is not None else 0.0
        if beats.size >= 2:
            ibis = np.diff(beats)
            ibis = ibis[(ibis > 0.20) & (ibis < 2.0)]
            if ibis.size > 0:
                tempo_val = float(60.0 / np.median(ibis))
        if tempo_val <= 20.0 or not np.isfinite(tempo_val):
            tempo_val = 120.0
    else:
        ibis = np.diff(beats)
        ibis = ibis[(ibis > 0.20) & (ibis < 2.0)]
        tempo_val = float(60.0 / np.median(ibis)) if ibis.size > 0 else 120.0

    # Clamp extreme octave errors to standard musical range 50..210 BPM
    while tempo_val < 50.0:
        tempo_val *= 2.0
    while tempo_val > 210.0:
        tempo_val *= 0.5

    tempo_val = round(tempo_val, 2)
    log.info("Estimated tempo: %.2f BPM (%d detected beats)", tempo_val, int(beats.size))
    return tempo_val, beats


def build_quantize_grid(duration_sec: float, tempo_bpm: float, beats: np.ndarray, quantize: int) -> np.ndarray:
    subdivs = max(1, quantize // 4)  # 4 for 16th, 8 for 32nd
    beat_sec = 60.0 / max(tempo_bpm, 1.0)
    step_sec = beat_sec / subdivs

    if beats.size >= 2:
        grid_points: List[float] = []
        # Extrapolate backwards from beat 0
        t = float(beats[0]) - step_sec
        while t >= -step_sec * 0.5:
            grid_points.append(max(0.0, t))
            t -= step_sec
        grid_points.reverse()

        # Subdivide each beat interval
        for i in range(len(beats) - 1):
            b0 = float(beats[i])
            b1 = float(beats[i + 1])
            # Only subdivide if interval is reasonable; otherwise fall back to constant step
            if 0.25 * beat_sec <= (b1 - b0) <= 2.5 * beat_sec:
                for s in range(subdivs):
                    grid_points.append(b0 + (b1 - b0) * (s / subdivs))
            else:
                cur = b0
                while cur < b1 - 0.5 * step_sec:
                    grid_points.append(cur)
                    cur += step_sec

        # Extrapolate forward from last beat
        t = float(beats[-1])
        while t <= duration_sec + step_sec:
            grid_points.append(t)
            t += step_sec
        grid = np.unique(np.round(np.asarray(grid_points, dtype=np.float64), 6))
        return grid

    n_steps = int(np.ceil((duration_sec + step_sec) / step_sec)) + 1
    return np.arange(n_steps, dtype=np.float64) * step_sec


def quantize_time(t_sec: float, grid: np.ndarray) -> float:
    idx = int(np.searchsorted(grid, t_sec))
    if idx <= 0:
        return float(grid[0])
    if idx >= len(grid):
        return float(grid[-1])
    before = float(grid[idx - 1])
    after = float(grid[idx])
    return before if (t_sec - before) <= (after - t_sec) else after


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


def transcribe_melodic_stem(
    stem_wav: Path,
    stem_audio_48k: np.ndarray,
    bp_model,
    tempo_bpm: float,
    stem_name: str,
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

    stem_peak = float(np.max(np.abs(stem_audio_48k))) + 1e-8
    filtered: List[NoteEvent] = []
    for ev in raw_events:
        start_s, end_s, pitch_midi, amp = float(ev[0]), float(ev[1]), int(ev[2]), float(ev[3])
        dur = end_s - start_s
        if dur < 0.040 or amp < 0.25:
            continue
        if pitch_midi < 21 or pitch_midi > 108:
            continue

        i0 = max(0, int(start_s * TARGET_SR))
        i1 = min(len(stem_audio_48k), max(i0 + 1, int(end_s * TARGET_SR)))
        seg = stem_audio_48k[i0:i1]
        seg_rms = float(np.sqrt(np.mean(seg * seg)))
        seg_peak = float(np.max(np.abs(seg)))
        if seg_peak < 0.005:
            continue

        vel_dyn = float(np.clip(0.6 * (seg_peak / stem_peak) + 0.4 * amp, 0.15, 1.0))
        filtered.append(
            NoteEvent(
                start_sec=start_s,
                end_sec=end_s,
                pitch=pitch_midi,
                confidence=amp,
                velocity_dyn=vel_dyn,
            )
        )

    # Sort & deduplicate overlapping notes of the exact same pitch
    filtered.sort(key=lambda n: (n.start_sec, n.pitch))
    deduped: List[NoteEvent] = []
    for note in filtered:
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
    if is_stem_silent(audio_48k, rms_thresh=0.0015, peak_thresh=0.01):
        return []

    hop = 256  # ~5.33 ms at 48 kHz
    # Pad 50 ms at start so hits right at t=0.0s produce a clear onset peak
    pad_samples = int(0.05 * TARGET_SR)
    padded = np.concatenate([np.zeros(pad_samples, dtype=np.float32), audio_48k])
    oenv = librosa.onset.onset_strength(y=padded, sr=TARGET_SR, hop_length=hop, aggregate=np.mean)
    if oenv.size == 0 or float(np.max(oenv)) <= 0.0:
        return []

    oenv_norm = oenv / (float(np.max(oenv)) + 1e-8)
    wait_frames = max(1, int(round(min_gap_sec * TARGET_SR / hop)))
    peaks = librosa.util.peak_pick(
        oenv_norm,
        pre_max=2,
        post_max=2,
        pre_avg=4,
        post_avg=4,
        delta=0.18,
        wait=wait_frames,
    )

    stem_peak = float(np.max(np.abs(audio_48k))) + 1e-8
    noise_floor = float(np.percentile(np.abs(audio_48k), 60))
    hits: List[DrumHit] = []
    for frame in peaks:
        t_sec = max(0.0, float(frame * hop / TARGET_SR) - 0.05)
        # Refine onset slightly backwards/forwards to local energy rise
        i0 = max(0, int((t_sec - 0.010) * TARGET_SR))
        i1 = min(len(audio_48k), int((t_sec + 0.045) * TARGET_SR))
        win = audio_48k[i0:i1]
        if win.size == 0:
            continue
        local_peak = float(np.max(np.abs(win)))
        if local_peak < max(0.015, noise_floor * 3.0, stem_peak * 0.08):
            continue
        vel_dyn = float(np.clip(local_peak / stem_peak, 0.20, 1.0))
        hits.append(
            DrumHit(
                time_sec=t_sec,
                midi_note=midi_note,
                strength=float(oenv_norm[frame]),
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
            hits = detect_drum_hits_in_audio(merged_audio, midi_note, dclass)
            all_hits.extend(hits)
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


def write_quantized_midi(
    out_midi: Path,
    tempo_bpm: float,
    grid: np.ndarray,
    melodic_notes: Dict[str, List[NoteEvent]],
    drum_hits: List[DrumHit],
) -> None:
    ticks_per_beat = 480
    mid = mido.MidiFile(type=1, ticks_per_beat=ticks_per_beat)

    # Track 0: Tempo & Time Signature meta
    meta_track = mido.MidiTrack()
    meta_track.name = "Tempo"
    tempo_us = int(round(mido.bpm2tempo(tempo_bpm)))
    meta_track.append(mido.MetaMessage("set_tempo", tempo=tempo_us, time=0))
    meta_track.append(mido.MetaMessage("time_signature", numerator=4, denominator=4, clocks_per_click=24, notated_32nd_notes_per_beat=8, time=0))
    meta_track.append(mido.MetaMessage("end_of_track", time=0))
    mid.tracks.append(meta_track)

    def sec_to_ticks(t_sec: float) -> int:
        return max(0, int(round(t_sec * (tempo_bpm / 60.0) * ticks_per_beat)))

    min_step_sec = float(grid[1] - grid[0]) if len(grid) > 1 else (60.0 / tempo_bpm / 4.0)

    # Allocate non-drum channels (skip channel 9)
    avail_channels = [0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12, 13, 14, 15]
    ch_idx = 0

    for stem_name, notes in melodic_notes.items():
        if not notes:
            continue
        program = MELODIC_GM_PROGRAMS[stem_name]
        channel = avail_channels[ch_idx % len(avail_channels)]
        ch_idx += 1

        track = mido.MidiTrack()
        track.append(mido.MetaMessage("track_name", name=stem_name, time=0))
        track.append(mido.Message("program_change", channel=channel, program=program, time=0))

        events: List[Tuple[int, int, mido.Message]] = []
        for n in notes:
            qs = quantize_time(n.start_sec, grid)
            qe = quantize_time(n.end_sec, grid)
            if qe <= qs:
                qe = qs + min_step_sec
            t0 = sec_to_ticks(qs)
            t1 = max(t0 + 1, sec_to_ticks(qe))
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
        for h in drum_hits:
            qt = quantize_time(h.time_sec, grid)
            t0 = sec_to_ticks(qt)
            key = (t0, h.midi_note)
            if key in seen_onsets:
                continue
            seen_onsets.add(key)
            t1 = max(t0 + 1, sec_to_ticks(qt + min(min_step_sec, 0.12)))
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


def extract_melodic_refs(
    stem_name: str,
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

        # Find nearest overlapping/neighboring note in the same stem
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

    chosen_pool = strict_candidates if strict_candidates else relaxed_candidates
    chosen_pool.sort(key=lambda item: item[0], reverse=True)

    # Prefer distinct pitches when multiple snippets are extracted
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
        wav_name = f"prog_{program}_{ref_idx}.wav"
        wav_path = refs_dir / wav_name
        sf.write(str(wav_path), snippet, TARGET_SR, subtype="PCM_16")

        gate_sec = round(float(np.clip(n.end_sec - n.start_sec, 0.05, 2.0)), 4)
        results.append(
            {
                "wav_path": f"refs/{wav_name}",
                "midi_pitch": int(n.pitch),
                "gate_sec": gate_sec,
                "velocity_dyn": round(float(n.velocity_dyn), 4),
            }
        )

    return results


def extract_drum_refs(
    drum_hits: List[DrumHit],
    drum_audio_by_class: Dict[str, np.ndarray],
    refs_dir: Path,
) -> Dict[str, dict]:
    refs: Dict[str, dict] = {}
    hits_by_class: Dict[str, List[DrumHit]] = {}
    for h in drum_hits:
        hits_by_class.setdefault(h.source_stem, []).append(h)

    for dclass, midi_note in DRUM_CLASSES.items():
        audio_48k = drum_audio_by_class.get(dclass)
        hits = hits_by_class.get(dclass, [])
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
        wav_path = refs_dir / wav_name
        sf.write(str(wav_path), snippet, TARGET_SR, subtype="PCM_16")

        # Estimate audible decay duration for gate_sec
        abs_snip = np.abs(snippet)
        above = np.where(abs_snip >= 0.05 * float(np.max(abs_snip)))[0]
        if above.size > 0:
            gate_sec = float((above[-1] - above[0]) / TARGET_SR)
        else:
            gate_sec = 0.14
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
    duration_sec = float(decoded_info.frames) / float(decoded_info.samplerate)

    # 2. Stem separation
    stem_paths, drum_sub_paths = separate_stems(
        decoded_wav=decoded_wav,
        stems_dir=stems_dir,
        model_dir=model_dir,
        sep_model=args.sep_model,
        use_drumsep=args.drumsep,
    )

    # 3. Beat & Tempo tracking
    tempo_bpm, beats = track_beats_and_tempo(decoded_wav, model_dir)
    grid = build_quantize_grid(duration_sec, tempo_bpm, beats, args.quantize)

    # 4. Transcription
    bp_model = load_basic_pitch_model()
    melodic_notes: Dict[str, List[NoteEvent]] = {}
    melodic_audio: Dict[str, np.ndarray] = {}

    for stem_name, program in MELODIC_GM_PROGRAMS.items():
        stem_wav = stem_paths.get(stem_name)
        if stem_wav is None or not stem_wav.exists():
            continue
        audio_48k = load_mono_48k(stem_wav)
        if is_stem_silent(audio_48k):
            log.info("Skipping silent stem: %s", stem_name)
            continue
        melodic_audio[stem_name] = audio_48k
        log.info("Transcribing melodic stem '%s' (GM %d)...", stem_name, program)
        notes = transcribe_melodic_stem(stem_wav, audio_48k, bp_model, tempo_bpm, stem_name)
        log.info("  -> %d notes detected in '%s'", len(notes), stem_name)
        if notes:
            melodic_notes[stem_name] = notes

    drum_hits, drum_audio_by_class = transcribe_drums(stem_paths, drum_sub_paths)
    log.info("Detected %d drum hits across %d classes", len(drum_hits), len(drum_audio_by_class))

    out_midi = out_dir / "transcribed.mid"
    write_quantized_midi(out_midi, tempo_bpm, grid, melodic_notes, drum_hits)

    # 5. Reference snippet extraction
    melodic_refs: Dict[str, List[dict]] = {}
    for stem_name, notes in melodic_notes.items():
        program = MELODIC_GM_PROGRAMS[stem_name]
        refs_list = extract_melodic_refs(
            stem_name=stem_name,
            program=program,
            notes=notes,
            audio_48k=melodic_audio[stem_name],
            refs_dir=refs_dir,
            max_refs=3,
        )
        if refs_list:
            melodic_refs[str(program)] = refs_list

    drum_refs = extract_drum_refs(drum_hits, drum_audio_by_class, refs_dir)

    refs_payload = {
        "source_audio": str(input_path),
        "tempo_bpm": float(tempo_bpm),
        "melodic": melodic_refs,
        "drums": drum_refs,
    }
    out_refs_json = out_dir / "audio_refs.json"
    out_refs_json.write_text(json.dumps(refs_payload, indent=2), encoding="utf-8")
    log.info("Wrote reference manifest: %s", out_refs_json)
    return out_refs_json


def parse_args(argv: Optional[List[str]] = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Audio2Sid Phase A: Stem Separation, MIDI Transcription & Ref Extractor")
    parser.add_argument("--input", required=True, help="Input audio path (mp3, ogg, flac, wav)")
    parser.add_argument("--out-dir", required=True, help="Output directory for stems, MIDI, and refs")
    parser.add_argument(
        "--sep-model",
        default=DEFAULT_SEP_MODEL,
        help=f"audio-separator model filename (default: {DEFAULT_SEP_MODEL})",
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
