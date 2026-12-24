#!/usr/bin/env python3
"""Render German (de) localized audio tracks, .de.srt captions, and metadata
for ChipForge Studio tutorial episodes, locked to the exact millisecond timeline
of the already-rendered English 1440p MP4 videos.

Usage:
  python tools/tutorial_gen/build_dub.py [--episode episode_01_quickstart] [--upload]
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import re
import subprocess
import sys
import wave
from pathlib import Path
from typing import Any

import numpy as np
import soundfile as sf

REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT_DIR = Path(__file__).resolve().parent
SR = 24000
XFADE_S = 0.35


def get_gemini_api_key() -> str:
    key = os.environ.get("GEMINI_API_KEY", "").strip()
    if key:
        return key
    if sys.platform == "win32":
        import winreg
        try:
            with winreg.OpenKey(winreg.HKEY_CURRENT_USER, "Environment") as rk:
                val, _ = winreg.QueryValueEx(rk, "GEMINI_API_KEY")
                if val and str(val).strip():
                    return str(val).strip()
        except OSError:
            pass
    raise RuntimeError("GEMINI_API_KEY not found in environment or HKCU\\Environment.")


def synth_gemini_de(text: str, voice: str, out_wav: Path) -> None:
    from google import genai
    from google.genai import types

    client = genai.Client(api_key=get_gemini_api_key())
    # Pass raw German text directly (matching build_tutorial.py); adding instruction
    # prefixes causes gemini-3.8-flash-tts to read the instruction aloud as audio.
    resp = client.models.generate_content(
        model="gemini-3.8-flash-tts",
        contents=text,
        config=types.GenerateContentConfig(
            response_modalities=["AUDIO"],
            speech_config={"voice_config": {"prebuilt_voice_config": {"voice_name": voice}}},
        ),
    )
    part = resp.candidates[0].content.parts[0].inline_data
    data = part.data
    if isinstance(data, str):
        import base64
        data = base64.b64decode(data)
    if data[:4] == b"RIFF":
        out_wav.write_bytes(data)
    else:
        with wave.open(str(out_wav), "wb") as wf:
            wf.setnchannels(1)
            wf.setsampwidth(2)
            wf.setframerate(SR)
            wf.writeframes(data)


def normalize_to_mono_24k(wav_path: Path) -> np.ndarray:
    data, sr = sf.read(str(wav_path), dtype="float32")
    if data.ndim > 1:
        data = data.mean(axis=1)
    if sr != SR:
        tmp = wav_path.with_suffix(".24k.wav")
        subprocess.run(
            ["ffmpeg", "-y", "-i", str(wav_path), "-ar", str(SR), "-ac", "1", str(tmp)],
            check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        data, _ = sf.read(str(tmp), dtype="float32")
        tmp.unlink(missing_ok=True)
    return data


def time_stretch_audio(samples: np.ndarray, speed: float, tmp_dir: Path, tag: str) -> np.ndarray:
    """Gentle pitch-preserving ffmpeg atempo stretch (supports chaining if > 2.0)."""
    if abs(speed - 1.0) < 0.005:
        return samples
    in_wav = tmp_dir / f"_tmp_{tag}_in.wav"
    out_wav = tmp_dir / f"_tmp_{tag}_out.wav"
    sf.write(str(in_wav), samples, SR, subtype="PCM_16")
    factors: list[float] = []
    rem = speed
    while rem > 2.0:
        factors.append(2.0)
        rem /= 2.0
    while rem < 0.5:
        factors.append(0.5)
        rem /= 0.5
    factors.append(rem)
    af = ",".join(f"atempo={f:.4f}" for f in factors)
    subprocess.run(
        ["ffmpeg", "-y", "-i", str(in_wav), "-filter:a", af, "-ar", str(SR), "-ac", "1", str(out_wav)],
        check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
    )
    out, _ = sf.read(str(out_wav), dtype="float32")
    in_wav.unlink(missing_ok=True)
    out_wav.unlink(missing_ok=True)
    return out


def loop_audio(samples: np.ndarray, target_len: int) -> np.ndarray:
    if len(samples) == 0:
        return np.zeros(target_len, dtype=np.float32)
    reps = math.ceil(target_len / len(samples))
    return np.tile(samples, reps)[:target_len].copy()


def apply_fade(samples: np.ndarray, fade_in_s: float, fade_out_s: float) -> np.ndarray:
    out = samples.copy()
    fi = min(int(fade_in_s * SR), len(out) // 2)
    fo = min(int(fade_out_s * SR), len(out) // 2)
    if fi > 0:
        out[:fi] *= np.linspace(0.0, 1.0, fi, dtype=np.float32)
    if fo > 0:
        out[-fo:] *= np.linspace(1.0, 0.0, fo, dtype=np.float32)
    return out


def fmt_srt_time(seconds: float) -> str:
    ms_total = int(round(seconds * 1000))
    hh = ms_total // 3_600_000
    mm = (ms_total % 3_600_000) // 60_000
    ss = (ms_total % 60_000) // 1000
    ms = ms_total % 1000
    return f"{hh:02d}:{mm:02d}:{ss:02d},{ms:03d}"


def fmt_yt_time(seconds: float) -> str:
    s = int(seconds)
    return f"{s // 60:02d}:{s % 60:02d}"


def split_caption_chunks(text: str, max_chars: int = 84) -> list[str]:
    sentences = [s.strip() for s in re.split(r"(?<=[.!?])\s+", text.strip()) if s.strip()]
    chunks: list[str] = []
    for s in sentences:
        if len(s) <= max_chars:
            chunks.append(s)
        else:
            words = s.split()
            cur = ""
            for w in words:
                test = f"{cur} {w}".strip()
                if len(test) <= max_chars or not cur:
                    cur = test
                else:
                    chunks.append(cur)
                    cur = w
            if cur:
                chunks.append(cur)
    return chunks


def probe_duration(path: Path) -> float:
    return float(
        subprocess.check_output(
            ["ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", str(path)]
        ).decode().strip()
    )


def render_episode_dub(ep_id: str, de_data: dict[str, Any], out_root: Path, voice: str) -> dict[str, Any]:
    ep_json = SCRIPT_DIR / "episodes" / f"{ep_id}.json"
    ep = json.loads(ep_json.read_text(encoding="utf-8"))
    ep_out = out_root / ep_id
    en_cache = ep_out / "tts_cache"
    de_cache = ep_out / "tts_cache_de"
    dub_clips = ep_out / "dub_clips_de"
    de_cache.mkdir(parents=True, exist_ok=True)
    dub_clips.mkdir(parents=True, exist_ok=True)

    mp4_path = ep_out / f"{ep_id}_1440p.mp4"
    target_mp4_dur = probe_duration(mp4_path)
    xfade_s = float(ep.get("xfade_s", XFADE_S))

    music_path = REPO_ROOT / ep.get("music_bed", "tools/tutorial_gen/out/audio/chiptune_march.wav")
    music_bed = normalize_to_mono_24k(music_path) if music_path.exists() else np.zeros(SR, dtype=np.float32)

    scenes = ep["scenes"]
    narr_map = de_data["narrations"]
    de_chapters = de_data["chapters"]

    scene_wavs: list[Path] = []
    durations: list[float] = []
    srt_entries: list[str] = []
    srt_idx = 1
    chapters: list[tuple[float, str]] = []
    cursor = 0.0
    max_speed = 1.0

    print(f"\n=== {ep_id} (target MP4={target_mp4_dur:.3f}s) ===")
    for i, s in enumerate(scenes):
        sid = s["id"]
        lead_s = float(s.get("lead_s", 0.50))
        tail_s = float(s.get("tail_s", 0.75))
        demo_only_s = float(s.get("demo_only_s", 0.0))

        # Exact English scene timing from cached EN wav
        en_narr = s.get("narration", "").strip()
        en_voice_dur = 0.0
        if en_narr:
            en_key = hashlib.sha256(f"gemini|{voice}|{en_narr}".encode("utf-8")).hexdigest()[:16]
            en_wav = en_cache / f"{sid}_gemini_{voice}_{en_key}.wav"
            en_voice_dur = sf.info(str(en_wav)).duration

        total_s = max(3.0, lead_s + en_voice_dur + demo_only_s + tail_s)
        total_samples = int(round(total_s * SR))
        scene_start = cursor if i == 0 else (cursor - xfade_s)
        if i < len(de_chapters):
            chapters.append((scene_start, de_chapters[i]))

        # Synthesize German narration
        de_narr = narr_map[sid].strip()
        de_key = hashlib.sha256(f"gemini|de|direct|{voice}|{de_narr}".encode("utf-8")).hexdigest()[:16]
        de_wav = de_cache / f"{sid}_de_gemini_{voice}_{de_key}.wav"
        if not de_wav.exists():
            print(f"  [{i + 1}/{len(scenes)}] TTS {sid} ({len(de_narr)} chars)...")
            synth_gemini_de(de_narr, voice, de_wav)
        de_voice = normalize_to_mono_24k(de_wav)
        raw_dur = len(de_voice) / SR

        # Keep voice strictly within the English scene's speech window (small cushion before solo demo/tail)
        allowed_s = en_voice_dur if demo_only_s > 0 else (en_voice_dur + max(0.0, tail_s - 0.25))
        speed = 1.0
        if allowed_s > 0.1 and raw_dur > allowed_s:
            speed = raw_dur / allowed_s
            de_voice = time_stretch_audio(de_voice, speed, dub_clips, f"{i:02d}_{sid}")
            max_speed = max(max_speed, speed)
        fit_dur = len(de_voice) / SR
        print(f"  [{i + 1}/{len(scenes)}] {sid:22s} EN={en_voice_dur:5.2f}s | DE={raw_dur:5.2f}s -> {fit_dur:5.2f}s (atempo={speed:.3f}x)")

        mix = np.zeros(total_samples, dtype=np.float32)
        lead_n = int(round(lead_s * SR))
        copy_n = min(len(de_voice), max(0, total_samples - lead_n))
        if copy_n > 0:
            mix[lead_n : lead_n + copy_n] += de_voice[:copy_n]

        stype = s.get("type", "screenshot")
        if stype in ("title", "outro"):
            bed = apply_fade(loop_audio(music_bed, total_samples), 0.35, 1.0)
            mix += bed * 0.14
        elif stype == "audio_demo" and demo_only_s > 0:
            bed = apply_fade(loop_audio(music_bed, total_samples), 0.18, 1.40)
            gain = np.full(total_samples, 0.72, dtype=np.float32)
            speech_end = lead_n + int(round(en_voice_dur * SR))
            if speech_end > 0:
                duck_env = 0.11
                gain[:speech_end] = duck_env
                ramp_n = min(int(0.45 * SR), max(0, total_samples - speech_end))
                if ramp_n > 0:
                    gain[speech_end : speech_end + ramp_n] = np.linspace(duck_env, 0.72, ramp_n, dtype=np.float32)
            mix += bed * gain

        mix = np.clip(mix, -0.98, 0.98)
        scene_wav = dub_clips / f"{i:02d}_{sid}.wav"
        sf.write(str(scene_wav), mix, SR, subtype="PCM_16")
        scene_wavs.append(scene_wav)
        durations.append(total_s)

        chunks = split_caption_chunks(de_narr)
        total_chars = sum(len(c) for c in chunks) or 1
        cur_t = scene_start + lead_s
        for c in chunks:
            dur_c = fit_dur * (len(c) / total_chars)
            srt_entries.append(f"{srt_idx}\n{fmt_srt_time(cur_t)} --> {fmt_srt_time(cur_t + dur_c)}\n{c}\n")
            srt_idx += 1
            cur_t += dur_c

        cursor = scene_start + total_s

    # Exact acrossfade + loudnorm + pad/trim to match MP4 duration to the millisecond
    inputs: list[str] = []
    for p in scene_wavs:
        inputs.extend(["-i", str(p)])
    a_filters: list[str] = []
    prev_a = "[0:a]"
    for i in range(1, len(scene_wavs)):
        out_a = f"[a{i}]" if i < len(scene_wavs) - 1 else "[apre]"
        a_filters.append(f"{prev_a}[{i}:a]acrossfade=d={xfade_s:.3f}:c1=tri:c2=tri{out_a}")
        prev_a = out_a
    a_filters.append(f"[apre]loudnorm=I=-14:TP=-1.5:LRA=11,apad=whole_dur={target_mp4_dur:.3f},atrim=0:{target_mp4_dur:.3f}[aout]")

    out_m4a = ep_out / f"{ep_id}_de.m4a"
    subprocess.run(
        [
            "ffmpeg", "-y", *inputs,
            "-filter_complex", ";".join(a_filters),
            "-map", "[aout]",
            "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2",
            str(out_m4a),
        ],
        check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
    )

    srt_path = ep_out / f"{ep_id}.de.srt"
    srt_path.write_text("\n".join(srt_entries), encoding="utf-8")

    chap_lines = [f"{fmt_yt_time(t)} {title}" for t, title in chapters]
    meta_txt = f"{de_data['title']}\n\n{de_data['description']}\n\nKapitel:\n" + "\n".join(chap_lines) + "\n"
    meta_path = ep_out / "youtube_chapters_de.txt"
    meta_path.write_text(meta_txt, encoding="utf-8")

    actual_dur = probe_duration(out_m4a)
    diff = actual_dur - target_mp4_dur
    size_mb = out_m4a.stat().st_size / (1024 * 1024)
    print(f"  [ok] {out_m4a.name} ({size_mb:.2f} MB, dur={actual_dur:.3f}s, diff={diff:+.3f}s, max_atempo={max_speed:.3f}x)")
    return {
        "episode": ep_id,
        "m4a": str(out_m4a),
        "srt": str(srt_path),
        "meta": str(meta_path),
        "duration_s": round(actual_dur, 3),
        "target_s": round(target_mp4_dur, 3),
        "diff_s": round(diff, 3),
        "max_atempo": round(max_speed, 3),
    }


def upload_de_metadata_and_captions(results: list[dict[str, Any]], de_all: dict[str, Any], out_root: Path) -> None:
    from google.oauth2.credentials import Credentials
    from googleapiclient.discovery import build
    from googleapiclient.http import MediaFileUpload

    tok = json.loads((out_root / "youtube_token.json").read_text(encoding="utf-8"))
    creds = Credentials.from_authorized_user_info(tok)
    yt = build("youtube", "v3", credentials=creds)
    rep = json.loads((out_root / "youtube_upload_report.json").read_text(encoding="utf-8"))

    for r in results:
        ep_id = r["episode"]
        vid = rep["episodes"][ep_id]["videoId"]
        de_data = de_all[ep_id]

        # 1. Update localized German title & description (preserve existing snippet & localizations)
        meta_text = Path(r["meta"]).read_text(encoding="utf-8")
        parts = meta_text.split("\n\n", 1)
        de_title = parts[0].strip()
        de_desc = parts[1].strip() if len(parts) > 1 else ""

        video = yt.videos().list(part="snippet,localizations", id=vid).execute()["items"][0]
        snippet = video["snippet"]
        locs = video.get("localizations", {})
        locs["de"] = {"title": de_title, "description": de_desc}
        yt.videos().update(
            part="snippet,localizations",
            body={
                "id": vid,
                "snippet": {
                    "title": snippet["title"],
                    "description": snippet["description"],
                    "categoryId": snippet["categoryId"],
                    "defaultLanguage": "en",
                    "defaultAudioLanguage": "en",
                    **({"tags": snippet["tags"]} if "tags" in snippet else {}),
                },
                "localizations": locs,
            },
        ).execute()
        print(f"  [ok] localized de metadata on {vid} ({ep_id})")

        # 2. Upload .de.srt (replace existing manual 'de' caption if present)
        existing = yt.captions().list(part="snippet", videoId=vid).execute().get("items", [])
        for c in existing:
            if c["snippet"].get("language") == "de" and c["snippet"].get("trackKind") == "standard":
                yt.captions().delete(id=c["id"]).execute()
        yt.captions().insert(
            part="snippet",
            body={
                "snippet": {
                    "videoId": vid,
                    "language": "de",
                    "name": "Deutsch",
                    "isDraft": False,
                }
            },
            media_body=MediaFileUpload(r["srt"], mimetype="application/octet-stream", resumable=False),
        ).execute()
        print(f"  [ok] uploaded de captions on {vid} ({Path(r['srt']).name})")


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--episode", help="Optional single episode id (default: all 7)")
    ap.add_argument("--out-dir", default=str(SCRIPT_DIR / "out"))
    ap.add_argument("--voice", default="Orus")
    ap.add_argument("--upload", action="store_true", help="Upload .de.srt and localizations.de via YouTube API")
    args = ap.parse_args()

    out_root = Path(args.out_dir).resolve()
    de_all = json.loads((SCRIPT_DIR / "episodes_de.json").read_text(encoding="utf-8"))
    ep_ids = [args.episode] if args.episode else sorted(de_all.keys())

    results: list[dict[str, Any]] = []
    for eid in ep_ids:
        results.append(render_episode_dub(eid, de_all[eid], out_root, args.voice))

    summary_path = out_root / "de_dub_report.json"
    summary_path.write_text(json.dumps(results, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"\nReport written to: {summary_path}")

    if args.upload:
        print("\nUploading German metadata & .de.srt captions to YouTube...")
        upload_de_metadata_and_captions(results, de_all, out_root)
        print("ALL DONE!")


if __name__ == "__main__":
    main()
