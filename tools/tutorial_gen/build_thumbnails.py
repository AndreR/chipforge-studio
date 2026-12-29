#!/usr/bin/env python3
"""Reusable Louise-style YouTube thumbnail generator (1280x720) for ChipForge Studio.

Generates matching English (thumb_en.png) and German (thumb_de.png) thumbnails for
each episode by compositing:
  - Reusable dark C64 hardware PCB backdrop (assets/thumb_backdrop_chip.png)
  - Authentic ChipForge Studio icon + wordmark
  - Vertical Amber (#FF9F2E) accent rule + Cyan kicker + crisp headline + subtitle
  - Optional Louise-style spec pill via spec[lang]["chip"] or --chip (omitted by default)
  - Real high-res app screenshot on the right, smoothly blended into #0F1115

Usage:
  python tools/tutorial_gen/build_thumbnails.py [--upload-en] [--episode episode_01_quickstart] [--chip "SID 8580 · PAL 4x"]
"""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
from typing import Any

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT_DIR = Path(__file__).resolve().parent
W, H = 1280, 720

# Exact Studio Dark & VFD palette (matching docs/styles.css & Louise thumbnail)
BG_BASE = (15, 17, 21)      # #0F1115
BG_DARK = (9, 11, 14)       # #090B0E
CARD_BG = (22, 26, 33)      # #161A21
LINE_STRONG = (62, 70, 84)  # #3E4654
TEXT_MAIN = (242, 244, 248)
TEXT_SEC = (176, 184, 198)
AMBER = (255, 159, 46)      # #FF9F2E
CYAN = (94, 234, 212)       # #5EEAD4

BACKDROP_PATH = SCRIPT_DIR / "assets" / "thumb_backdrop_chip.png"
ICON_PATH = REPO_ROOT / "docs" / "assets" / "chipforge_icon.png"

THUMB_SPECS: list[dict[str, Any]] = [
    {
        "id": "episode_01_quickstart",
        "num": "01",
        "screenshot": "docs/screenshots/stage_vfd.png",
        "crop_bias": (0.50, 0.45),
        "en": {"kicker": "TUTORIAL 01", "title": "QUICK\nSTART", "sub": "First C64 SID Song in 5 Min"},
        "de": {"kicker": "FOLGE 01", "title": "SCHNELL-\nSTART", "sub": "Erster C64-SID-Song in 5 Min"},
    },
    {
        "id": "episode_02_project_tracks",
        "num": "02",
        "screenshot": "tools/tutorial_gen/screenshots/tracks_view.png",
        "crop_bias": (0.42, 0.35),
        "en": {"kicker": "TUTORIAL 02", "title": "PROJECT &\nTRACKS", "sub": "6581 / 8580 · PAL / NTSC · RAM"},
        "de": {"kicker": "FOLGE 02", "title": "PROJEKT &\nSPUREN", "sub": "6581 / 8580 · PAL / NTSC · RAM"},
    },
    {
        "id": "episode_03_arrangement",
        "num": "03",
        "screenshot": "tools/tutorial_gen/screenshots/arrangement_view.png",
        "crop_bias": (0.45, 0.32),
        "en": {"kicker": "TUTORIAL 03", "title": "ARRANGE", "sub": "Stanzas, Styles & Dynamics"},
        "de": {"kicker": "FOLGE 03", "title": "ARRANGE", "sub": "Strophen, Stile & Dynamik"},
    },
    {
        "id": "episode_04_synth",
        "num": "04",
        "screenshot": "tools/tutorial_gen/screenshots/synth_view.png",
        "crop_bias": (0.48, 0.38),
        "en": {"kicker": "TUTORIAL 04", "title": "SYNTH\nRACK", "sub": "ADSR · Filter · PWM · Tables"},
        "de": {"kicker": "FOLGE 04", "title": "SYNTH-\nRACK", "sub": "ADSR · Filter · PWM · Tabellen"},
    },
    {
        "id": "episode_05_sidfont_forge",
        "num": "05",
        "screenshot": "tools/tutorial_gen/screenshots/sidfont_detail_view.png",
        "crop_bias": (0.50, 0.42),
        "en": {"kicker": "TUTORIAL 05", "title": "SIDFONT &\nFORGE", "sub": "ERB Spectrograms & Builds"},
        "de": {"kicker": "FOLGE 05", "title": "SIDFONT &\nFORGE", "sub": "ERB-Spektrogramme & Builds"},
    },
    {
        "id": "episode_06_timeline_tracker",
        "num": "06",
        "screenshot": "tools/tutorial_gen/screenshots/tracker_view.png",
        "crop_bias": (0.42, 0.36),
        "en": {"kicker": "TUTORIAL 06", "title": "TIMELINE &\nTRACKER", "sub": "GT2 Patterns & Piano Roll"},
        "de": {"kicker": "FOLGE 06", "title": "TIMELINE &\nTRACKER", "sub": "GT2-Patterns & Piano Roll"},
    },
    {
        "id": "episode_07_tools_cli",
        "num": "07",
        "screenshot": "tools/tutorial_gen/screenshots/tools_view.png",
        "crop_bias": (0.45, 0.35),
        "en": {"kicker": "TUTORIAL 07", "title": "TOOLS &\nEXPORT", "sub": "MP4 Video · PRG · SID · CLI"},
        "de": {"kicker": "FOLGE 07", "title": "TOOLS &\nEXPORT", "sub": "MP4-Video · PRG · SID · CLI"},
    },
]


def load_font(size: int, bold: bool = False, mono: bool = False) -> ImageFont.FreeTypeFont:
    if mono:
        cands = [r"C:\Windows\Fonts\CascadiaMono.ttf", r"C:\Windows\Fonts\consola.ttf"]
    elif bold:
        cands = [r"C:\Windows\Fonts\segoeuib.ttf", r"C:\Windows\Fonts\arialbd.ttf"]
    else:
        cands = [r"C:\Windows\Fonts\segoeui.ttf", r"C:\Windows\Fonts\arial.ttf"]
    for p in cands:
        if os.path.exists(p):
            return ImageFont.truetype(p, size=size)
    return ImageFont.load_default()


def cover_crop(img: Image.Image, tw: int, th: int, bias: tuple[float, float] = (0.5, 0.5)) -> Image.Image:
    sw, sh = img.size
    scale = max(tw / sw, th / sh)
    nw, nh = int(round(sw * scale)), int(round(sh * scale))
    resized = img.resize((nw, nh), Image.Resampling.LANCZOS)
    ox = int(round((nw - tw) * bias[0]))
    oy = int(round((nh - th) * bias[1]))
    ox = max(0, min(nw - tw, ox))
    oy = max(0, min(nh - th, oy))
    return resized.crop((ox, oy, ox + tw, oy + th))


def render_thumbnail(spec: dict[str, Any], lang: str, out_path: Path, chip_override: str | None = None) -> None:
    meta = spec[lang]
    chip_text = chip_override if chip_override is not None else meta.get("chip", "")

    # 1. Base canvas from reusable dark hardware chip backdrop (fallback to pure gradient)
    if BACKDROP_PATH.exists():
        bg = cover_crop(Image.open(BACKDROP_PATH).convert("RGB"), W, H, (0.35, 0.65)).convert("RGBA")
        # Slightly darken backdrop for guaranteed text contrast
        shade = Image.new("RGBA", (W, H), (8, 10, 14, 92))
        bg = Image.alpha_composite(bg, shade)
    else:
        y = np.linspace(0.0, 1.0, H, dtype=np.float32)[:, None]
        x = np.linspace(0.0, 1.0, W, dtype=np.float32)[None, :]
        vig = np.clip(0.35 * x + 0.45 * y, 0.0, 1.0)
        arr = np.stack([
            BG_BASE[0] - vig * (BG_BASE[0] - BG_DARK[0]),
            BG_BASE[1] - vig * (BG_BASE[1] - BG_DARK[1]),
            BG_BASE[2] - vig * (BG_BASE[2] - BG_DARK[2]),
        ], axis=-1).astype(np.uint8)
        bg = Image.fromarray(arr, mode="RGB").convert("RGBA")

    # 2. Right-side real app screenshot (smoothly masked into the left dark panel)
    shot_path = REPO_ROOT / spec["screenshot"]
    shot = Image.open(shot_path).convert("RGBA")
    right_x = 490
    right_w = W - right_x
    panel_shot = cover_crop(shot, right_w, H, spec.get("crop_bias", (0.5, 0.4)))

    # Subtle contrast boost on screenshot so fine scopes/UI stay punchy at small sizes
    alpha_mask = np.ones((H, right_w), dtype=np.float32) * 255.0
    fade_w = 185
    ramp = np.linspace(0.0, 1.0, fade_w, dtype=np.float32)
    # Smoothstep curve for buttery blend matching Louise thumbnail
    ramp = ramp * ramp * (3.0 - 2.0 * ramp)
    alpha_mask[:, :fade_w] *= ramp[None, :]
    panel_shot.putalpha(Image.fromarray(alpha_mask.astype(np.uint8), mode="L"))
    bg.alpha_composite(panel_shot, dest=(right_x, 0))

    # Crisp dark vignette strip along left edge behind headline for effortless readability
    grad = np.zeros((H, W, 4), dtype=np.uint8)
    left_fade_end = 560
    xs = np.linspace(0.0, 1.0, left_fade_end, dtype=np.float32)
    a_left = (1.0 - (xs * xs * (3.0 - 2.0 * xs))) * 155.0
    grad[:, :left_fade_end, 0] = BG_DARK[0]
    grad[:, :left_fade_end, 1] = BG_DARK[1]
    grad[:, :left_fade_end, 2] = BG_DARK[2]
    grad[:, :left_fade_end, 3] = a_left[None, :].astype(np.uint8)
    bg = Image.alpha_composite(bg, Image.fromarray(grad, mode="RGBA"))

    # Hairline subtle border separating UI feel from screen edge
    draw = ImageDraw.Draw(bg)

    # 3. Top-left ChipForge Studio icon + wordmark
    if ICON_PATH.exists():
        icon = Image.open(ICON_PATH).convert("RGBA").resize((58, 58), Image.Resampling.LANCZOS)
        # Soft drop shadow under icon
        ishadow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        isd = ImageDraw.Draw(ishadow)
        isd.rounded_rectangle([46, 44, 108, 106], radius=14, fill=(0, 0, 0, 150))
        ishadow = ishadow.filter(ImageFilter.GaussianBlur(8))
        bg.alpha_composite(ishadow)
        bg.alpha_composite(icon, dest=(48, 42))
        draw = ImageDraw.Draw(bg)
    f_brand = load_font(28, bold=True)
    draw.text((120, 52), "ChipForge Studio", font=f_brand, fill=(230, 234, 242, 255))

    # 4. Left-center typography block with signature Amber vertical bar
    f_kicker = load_font(34, bold=True)
    title_lines = meta["title"].split("\n")
    max_title_w = 405
    f_title_size = 94
    while f_title_size > 56:
        f_title = load_font(f_title_size, bold=True)
        widest = max(draw.textbbox((0, 0), ln, font=f_title)[2] - draw.textbbox((0, 0), ln, font=f_title)[0] for ln in title_lines)
        if widest <= max_title_w:
            break
        f_title_size -= 2
    f_title = load_font(f_title_size, bold=True)
    f_sub = load_font(26, bold=False)

    # Measure block height to sit boldly above the CSG 8580R5 chip
    kx = 74
    top_y = (138 if chip_text else 150) if len(title_lines) == 2 else (195 if chip_text else 215)
    cur_y = top_y

    # Kicker (Cyan)
    draw.text((kx, cur_y), meta["kicker"], font=f_kicker, fill=CYAN + (255,))
    cur_y += 48

    # Headline (Crisp white, multi-line safe, tight leading for maximum card impact)
    for line in title_lines:
        bbox = draw.textbbox((0, 0), line, font=f_title)
        lh = bbox[3] - bbox[1]
        draw.text((kx, cur_y - bbox[1]), line, font=f_title, fill=TEXT_MAIN + (255,))
        cur_y += lh + 10
    cur_y += 10

    # Subtitle
    draw.text((kx, cur_y), meta["sub"], font=f_sub, fill=TEXT_SEC + (255,))
    bar_bottom = cur_y + 34

    # Vertical Amber accent bar (matching Louise thumbnail)
    draw.rounded_rectangle([48, top_y + 2, 56, bar_bottom], radius=3, fill=AMBER + (255,))

    # Optional spec pill (e.g. "SID 8580 · PAL 4x" for SID cover videos)
    if chip_text:
        f_chip = load_font(19, bold=True, mono=True)
        chip_y = bar_bottom + 24
        cb = draw.textbbox((0, 0), chip_text, font=f_chip)
        cw, ch = cb[2] - cb[0], cb[3] - cb[1]
        pad_x, pad_y = 14, 8
        draw.rounded_rectangle(
            [48, chip_y, 48 + cw + pad_x * 2, chip_y + ch + pad_y * 2],
            radius=6,
            fill=CARD_BG + (232,),
            outline=LINE_STRONG + (255,),
            width=1,
        )
        draw.text((48 + pad_x, chip_y + pad_y - cb[1]), chip_text, font=f_chip, fill=(226, 232, 240, 255))

    out_path.parent.mkdir(parents=True, exist_ok=True)
    bg.convert("RGB").save(out_path, "PNG", optimize=True)


def upload_en_thumbnails(out_root: Path, ep_filter: str | None) -> None:
    from google.oauth2.credentials import Credentials
    from googleapiclient.discovery import build
    from googleapiclient.http import MediaFileUpload

    tok = json.loads((out_root / "youtube_token.json").read_text(encoding="utf-8"))
    creds = Credentials.from_authorized_user_info(tok)
    yt = build("youtube", "v3", credentials=creds)
    rep = json.loads((out_root / "youtube_upload_report.json").read_text(encoding="utf-8"))

    for spec in THUMB_SPECS:
        eid = spec["id"]
        if ep_filter and eid != ep_filter:
            continue
        vid = rep["episodes"][eid]["videoId"]
        png = out_root / eid / "thumb_en.png"
        yt.thumbnails().set(
            videoId=vid,
            media_body=MediaFileUpload(str(png), mimetype="image/png", resumable=False),
        ).execute()
        print(f"  [ok] uploaded thumb_en.png -> {vid} ({eid})")


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", default=str(SCRIPT_DIR / "out"))
    ap.add_argument("--episode", help="Optional single episode id")
    ap.add_argument("--chip", default=None, help="Optional spec pill text below the bar (e.g. 'SID 8580 · PAL 4x')")
    ap.add_argument("--upload-en", action="store_true", help="Upload EN thumbnails via YouTube API")
    args = ap.parse_args()

    out_root = Path(args.out_dir).resolve()
    for spec in THUMB_SPECS:
        eid = spec["id"]
        if args.episode and eid != args.episode:
            continue
        for lang in ("en", "de"):
            out_png = out_root / eid / f"thumb_{lang}.png"
            render_thumbnail(spec, lang, out_png, chip_override=args.chip)
            print(f"[ok] {out_png}")

    if args.upload_en:
        print("\nUploading EN thumbnails to YouTube...")
        upload_en_thumbnails(out_root, args.episode)


if __name__ == "__main__":
    main()
