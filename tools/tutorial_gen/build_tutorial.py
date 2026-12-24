#!/usr/bin/env python3
"""Automated 1080p tutorial video generator for ChipForge Studio.

Reads an episode JSON script and produces:
  - <out>/<id>/<id>_1080p.mp4   (1920x1080 @ 30fps, H.264 + AAC, -14 LUFS)
  - <out>/<id>/<id>.en.srt      (exact timestamps, original spelling)
  - <out>/<id>/youtube_chapters.txt

Design language:
  - Exact Studio Dark & VFD tokens from docs/styles.css (aligned with Tokens.axaml)
  - Editorial broadcast / oscilloscope aesthetic: no fake macOS dots, no SaaS glows/grids,
    no pill soup; crisp hairline rules, numbered steps, corner registration ticks,
    tactile keycaps, and layout variety across scene types.
  - Smooth 0.35s crossfades (ffmpeg xfade + silent-safe acrossfade)
  - Animated ease-in-out vector cursor, subtle VFD-cyan click ripples, timed highlight boxes,
    and optional screenshot swaps on click via scene.actions.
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
from PIL import Image, ImageDraw, ImageFilter, ImageFont

REPO_ROOT = Path(__file__).resolve().parents[2]
W, H = 1920, 1080
FPS = 30
SR = 24000
XFADE_S = 0.35

# Exact Studio Dark & VFD palette from docs/styles.css (aligned with Tokens.axaml)
BG_BASE = (15, 17, 21)          # #0F1115
BG_RAIL = (12, 14, 17)          # #0C0E11
BG_PANEL = (21, 24, 30)         # #15181E
CARD_BG = (27, 31, 39)          # #1B1F27
CARD_HEADER = (32, 37, 46)      # #20252E
LINE_SUBTLE = (37, 42, 51)      # #252A33
LINE_STRONG = (52, 59, 71)      # #343B47

TEXT_MAIN = (230, 233, 239)     # #E6E9EF
TEXT_SEC = (163, 171, 185)      # #A3ABB9
TEXT_MUTED = (107, 115, 131)    # #6B7383
TEXT_ON_ACCENT = (20, 16, 10)   # #14100A

AMBER = (255, 159, 46)          # #FF9F2E
CYAN = (61, 214, 198)           # #3DD6C6
CYAN_TEXT = (94, 234, 212)      # #5EEAD4


def load_font(size: int, bold: bool = False, mono: bool = False) -> ImageFont.FreeTypeFont:
    candidates: list[str]
    if mono:
        candidates = [
            r"C:\Windows\Fonts\CascadiaMono.ttf",
            r"C:\Windows\Fonts\consola.ttf",
            r"C:\Windows\Fonts\cour.ttf",
        ]
    elif bold:
        candidates = [
            r"C:\Windows\Fonts\segoeuib.ttf",
            r"C:\Windows\Fonts\arialbd.ttf",
            r"C:\Windows\Fonts\calibrib.ttf",
        ]
    else:
        candidates = [
            r"C:\Windows\Fonts\segoeui.ttf",
            r"C:\Windows\Fonts\arial.ttf",
            r"C:\Windows\Fonts\calibri.ttf",
        ]
    for path in candidates:
        if os.path.exists(path):
            return ImageFont.truetype(path, size=size)
    return ImageFont.load_default()


def make_background() -> Image.Image:
    """Clean, grounded studio graphite canvas with subtle edge vignette and rail bands."""
    y = np.linspace(-1.0, 1.0, H, dtype=np.float32)[:, None]
    x = np.linspace(-1.0, 1.0, W, dtype=np.float32)[None, :]
    # Very gentle radial vignette (keeps center true to #0F1115, edges toward #0C0E11)
    vig = np.clip((x * x * 0.45 + y * y * 0.55), 0.0, 1.0)
    r = BG_BASE[0] - vig * (BG_BASE[0] - BG_RAIL[0])
    g = BG_BASE[1] - vig * (BG_BASE[1] - BG_RAIL[1])
    b = BG_BASE[2] - vig * (BG_BASE[2] - BG_RAIL[2])
    # Deterministic micro-dither (+/-1) to prevent H.264 banding on dark flat areas
    rng = np.random.default_rng(64)
    dither = rng.integers(-1, 2, size=(H, W, 1), dtype=np.int16)
    arr = np.clip(np.stack([r, g, b], axis=-1).astype(np.int16) + dither, 0, 255).astype(np.uint8)
    img = Image.fromarray(arr, mode="RGB").convert("RGBA")
    return img


def wrap_text(draw: ImageDraw.ImageDraw, text: str, font: ImageFont.FreeTypeFont, max_w: int) -> list[str]:
    words = text.split()
    lines: list[str] = []
    cur = ""
    for w in words:
        test = f"{cur} {w}".strip()
        bbox = draw.textbbox((0, 0), test, font=font)
        if bbox[2] - bbox[0] <= max_w or not cur:
            cur = test
        else:
            lines.append(cur)
            cur = w
    if cur:
        lines.append(cur)
    return lines


def draw_keycap(draw: ImageDraw.ImageDraw, x: int, y: int, label: str, font: ImageFont.FreeTypeFont) -> int:
    """Tactile hardware keycap with crisp lower 2px bezel."""
    bbox = draw.textbbox((0, 0), label, font=font)
    tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
    kw = tw + 26
    kh = th + 16
    # Bottom lip (shadow bezel)
    draw.rounded_rectangle([x, y + 3, x + kw, y + kh + 3], radius=6, fill=(8, 10, 13, 255), outline=LINE_SUBTLE + (255,), width=1)
    # Key top
    draw.rounded_rectangle([x, y, x + kw, y + kh], radius=6, fill=CARD_HEADER + (255,), outline=LINE_STRONG + (255,), width=1)
    draw.text((x + 13, y + 7 - bbox[1]), label, font=font, fill=TEXT_MAIN)
    return x + kw + 10


def draw_corner_ticks(
    draw: ImageDraw.ImageDraw,
    x0: int,
    y0: int,
    x1: int,
    y1: int,
    length: int = 12,
    color: tuple[int, int, int, int] = (61, 214, 198, 160),
    width: int = 2,
) -> None:
    """Subtle oscilloscope/broadcast viewfinder corner registration marks."""
    draw.line([(x0, y0), (x0 + length, y0)], fill=color, width=width)
    draw.line([(x0, y0), (x0, y0 + length)], fill=color, width=width)
    draw.line([(x1 - length, y0), (x1, y0)], fill=color, width=width)
    draw.line([(x1, y0), (x1, y0 + length)], fill=color, width=width)
    draw.line([(x0, y1 - length), (x0, y1)], fill=color, width=width)
    draw.line([(x0, y1), (x0 + length, y1)], fill=color, width=width)
    draw.line([(x1 - length, y1), (x1, y1)], fill=color, width=width)
    draw.line([(x1, y1 - length), (x1, y1)], fill=color, width=width)


def draw_scope_trace(canvas: Image.Image, x0: int, y_mid: int, width: int, amp: float) -> None:
    """4x supersampled anti-aliased SID pulse+triangle trace for crisp vector-like edges."""
    ss = 4
    pad_y = int(amp * 1.4)
    tw, th = width, pad_y * 2
    hi = Image.new("RGBA", (tw * ss, th * ss), (0, 0, 0, 0))
    od = ImageDraw.Draw(hi)
    ym = th * ss * 0.5
    # Faint baseline rule
    od.line([(0, ym), (tw * ss, ym)], fill=LINE_SUBTLE + (190,), width=ss)
    pts_cyan: list[tuple[float, float]] = []
    pts_amber: list[tuple[float, float]] = []
    steps = 480
    for i in range(steps + 1):
        u = i / steps
        px = u * tw * ss
        env = math.sin(u * math.pi) ** 0.72
        phase = (u * 5.0) % 1.0
        # Slight finite rise/fall slope so pulse edges read smoothly without harsh stair-stepping
        pulse = 1.0 if phase < 0.38 else -1.0
        py_c = ym - pulse * amp * ss * 0.62 * env
        pts_cyan.append((px, py_c))
        tri = 2.0 * abs(2.0 * ((u * 3.0 + 0.15) % 1.0) - 1.0) - 1.0
        py_a = ym - tri * amp * ss * 0.85 * env
        pts_amber.append((px, py_a))
    od.line(pts_amber, fill=AMBER + (140,), width=int(2.2 * ss), joint="curve")
    od.line(pts_cyan, fill=CYAN + (225,), width=int(2.2 * ss), joint="curve")
    smooth = hi.resize((tw, th), Image.Resampling.LANCZOS)
    canvas.alpha_composite(smooth, dest=(x0, y_mid - pad_y))


def draw_screenshot_plate(
    canvas: Image.Image,
    img_path: Path,
    box: tuple[int, int, int, int],
    show_ticks: bool = True,
) -> tuple[int, int, int, int]:
    """Mount screenshot directly in a razor-sharp 1px studio bezel (no fake OS chrome)."""
    x0, y0, x1, y1 = box
    bw, bh = x1 - x0, y1 - y0
    src = Image.open(img_path).convert("RGBA")
    sw, sh = src.size
    pad = 2
    scale = min((bw - pad * 2 - 20) / sw, (bh - pad * 2 - 20) / sh)
    nw, nh = int(sw * scale), int(sh * scale)
    resized = src.resize((nw, nh), Image.Resampling.LANCZOS)

    ix = x0 + (bw - nw) // 2
    iy = y0 + (bh - nh) // 2

    # Grounded soft drop shadow
    shadow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    sd = ImageDraw.Draw(shadow)
    sd.rectangle([ix + 4, iy + 8, ix + nw + 4, iy + nh + 8], fill=(0, 0, 0, 155))
    shadow = shadow.filter(ImageFilter.GaussianBlur(16))
    canvas.alpha_composite(shadow)

    # Crisp 1px bezel directly around authentic app window
    d = ImageDraw.Draw(canvas)
    d.rectangle([ix - pad, iy - pad, ix + nw + pad, iy + nh + pad], fill=BG_PANEL + (255,), outline=LINE_STRONG + (255,), width=1)
    canvas.paste(resized, (ix, iy), resized)

    if show_ticks:
        draw_corner_ticks(d, ix - 9, iy - 9, ix + nw + 9, iy + nh + 9, length=14, color=CYAN + (135,), width=2)

    return ix, iy, nw, nh


def draw_chrome_header(
    canvas: Image.Image,
    idx: int,
    total: int,
    section_label: str,
    headline: str,
    is_demo: bool = False,
) -> None:
    """Consistent flat broadcast top strip + section typography (no pill soup)."""
    d = ImageDraw.Draw(canvas)
    f_meta = load_font(15, bold=True, mono=True)
    f_h2 = load_font(38, bold=True)

    # Top studio rail
    d.rectangle([0, 0, W, 56], fill=BG_RAIL + (255,))
    d.line([(0, 56), (W, 56)], fill=LINE_SUBTLE + (255,), width=1)
    # Razor-thin amber progress bar embedded at top edge
    prog_w = int(W * ((idx + 1) / max(1, total)))
    d.rectangle([0, 0, prog_w, 3], fill=AMBER + (255,))

    # Left breadcrumb label (natural casing)
    step_str = f"{idx + 1:02d} / {total:02d}"
    d.text((72, 19), step_str, font=f_meta, fill=AMBER)
    sw = d.textbbox((0, 0), step_str, font=f_meta)[2]
    d.text((72 + sw + 14, 19), "—", font=f_meta, fill=LINE_STRONG)
    lbl = section_label
    d.text((72 + sw + 38, 19), lbl, font=f_meta, fill=CYAN_TEXT)

    if is_demo:
        lw = d.textbbox((0, 0), lbl, font=f_meta)[2]
        dx = 72 + sw + 38 + lw + 22
        d.ellipse([dx, 24, dx + 8, 32], fill=AMBER)
        d.text((dx + 16, 19), "Audio demo", font=f_meta, fill=AMBER)

    # Right brand mark (natural casing)
    brand = "ChipForge Studio"
    bw = d.textbbox((0, 0), brand, font=f_meta)[2]
    d.text((W - 72 - bw, 19), brand, font=f_meta, fill=TEXT_MUTED)

    # Main scene headline
    d.text((72, 82), headline, font=f_h2, fill=TEXT_MAIN)


def render_base_scene(
    scene: dict[str, Any],
    episode: dict[str, Any],
    idx: int,
    total: int,
) -> tuple[Image.Image, tuple[int, int, int, int] | None, list[dict[str, Any]]]:
    canvas = make_background()
    d = ImageDraw.Draw(canvas)
    img_rect: tuple[int, int, int, int] | None = None
    bullet_meta: list[dict[str, Any]] = []

    stype = scene.get("type", "screenshot")
    ep_badge = episode.get("badge", "Episode 01")
    series = episode.get("series", "ChipForge Studio")

    f_meta = load_font(16, bold=True, mono=True)
    f_h1 = load_font(60, bold=True)
    f_h2 = load_font(38, bold=True)
    f_sub = load_font(24, bold=False)
    f_body = load_font(22, bold=False)
    f_num = load_font(18, bold=True, mono=True)
    f_mono = load_font(22, mono=True)
    f_mono_sm = load_font(16, mono=True)
    f_key = load_font(17, bold=True, mono=True)

    if stype == "title":
        # Thin amber top bar
        d.rectangle([0, 0, W, 3], fill=AMBER + (255,))
        # Subtle header line
        d.text((96, 52), f"{ep_badge}   /   {series}", font=f_meta, fill=CYAN_TEXT)
        d.line([(96, 86), (W - 96, 86)], fill=LINE_SUBTLE + (255,), width=1)

        icon_path = REPO_ROOT / "docs" / "assets" / "chipforge_icon.png"
        if icon_path.exists():
            icon = Image.open(icon_path).convert("RGBA")
            icon.thumbnail((124, 124), Image.Resampling.LANCZOS)
            canvas.paste(icon, (96, 190), icon)

        preview = scene.get("preview_image")
        max_title_w = 880 if preview else 1500
        title_lines = wrap_text(d, scene["headline"], f_h1, max_title_w)
        ty = 356
        for line in title_lines:
            d.text((96, ty), line, font=f_h1, fill=TEXT_MAIN)
            ty += 74

        if scene.get("subtitle"):
            sub_lines = wrap_text(d, scene["subtitle"], f_sub, 820)
            ty += 16
            for line in sub_lines:
                d.text((96, ty), line, font=f_sub, fill=TEXT_SEC)
                ty += 36

        # Crisp spec strip (editorial typography instead of rounded pills)
        pills = scene.get("pills", [])
        if pills:
            spec_line = "   ·   ".join(pills)
            d.text((96, ty + 34), spec_line, font=f_meta, fill=TEXT_MUTED)

        # Procedural oscilloscope trace motif at bottom left
        draw_scope_trace(canvas, 96, 900, 820, 44)
        d.text((96, 966), "MOS 8580 / 6581   ·   PAL / NTSC   ·   GoatTracker 2 compatible", font=f_mono_sm, fill=TEXT_MUTED)

        if preview:
            p = REPO_ROOT / preview
            if p.exists():
                img_rect = draw_screenshot_plate(canvas, p, (1030, 170, 1840, 880), show_ticks=True)

    elif stype == "outro":
        d.rectangle([0, 0, W, 3], fill=AMBER + (255,))
        d.text((96, 52), f"{ep_badge} complete   /   Next in series", font=f_meta, fill=AMBER)
        d.line([(96, 86), (W - 96, 86)], fill=LINE_SUBTLE + (255,), width=1)

        d.text((96, 152), scene["headline"], font=f_h2, fill=TEXT_MAIN)
        d.line([(96, 224), (1220, 224)], fill=LINE_SUBTLE + (255,), width=1)

        # Clean tracklist-style index (no boxy cards)
        cy = 264
        for bi, item in enumerate(scene.get("bullets", [])):
            parts = item.split("—", 1)
            if len(parts) == 2:
                tag, desc = parts[0].strip(), parts[1].strip()
            else:
                tag, desc = f"Next {bi + 1}", item
            d.text((96, cy + 4), tag, font=f_meta, fill=AMBER)
            d.text((264, cy), desc, font=f_sub, fill=TEXT_MAIN)
            cy += 78
            d.line([(96, cy - 18), (1220, cy - 18)], fill=LINE_SUBTLE + (255,), width=1)

        if scene.get("subtitle"):
            d.text((96, cy + 36), scene["subtitle"], font=f_mono_sm, fill=CYAN_TEXT)

        # Subtle hardware trace accent
        draw_scope_trace(canvas, 96, 895, 960, 34)

        logo_path = REPO_ROOT / "docs" / "assets" / "von_blankenburg_logo.png"
        if logo_path.exists():
            logo = Image.open(logo_path).convert("RGBA")
            logo.thumbnail((360, 360), Image.Resampling.LANCZOS)
            canvas.paste(logo, (1410, 290), logo)

    elif stype == "audio_demo":
        # Full-width cinema showcase for variety (breaks up repeated split slides!)
        chap_label = scene.get("chapter_label", f"STEP {idx + 1}").replace("•", "/").strip()
        draw_chrome_header(canvas, idx, total, chap_label, scene["headline"], is_demo=True)

        img_rel = scene.get("image")
        if img_rel and (REPO_ROOT / img_rel).exists():
            img_rect = draw_screenshot_plate(canvas, REPO_ROOT / img_rel, (72, 148, 1848, 916), show_ticks=True)

        # Bottom minimal studio strip
        d.rectangle([0, 944, W, H], fill=BG_RAIL + (255,))
        d.line([(0, 944), (W, 944)], fill=LINE_SUBTLE + (255,), width=1)
        note = scene.get("lower_third", "")
        if note:
            d.rectangle([72, 982, 76, 1020], fill=AMBER + (255,))
            d.text((96, 986), note, font=f_body, fill=TEXT_MAIN)
        keycaps = scene.get("keycaps", [])
        if keycaps:
            kx = W - 72 - sum(d.textbbox((0, 0), k, font=f_key)[2] + 36 for k in keycaps)
            for k in keycaps:
                kx = draw_keycap(d, kx, 982, k, f_key)

    elif stype == "cli":
        chap_label = scene.get("chapter_label", f"STEP {idx + 1}").replace("•", "/").strip()
        draw_chrome_header(canvas, idx, total, chap_label, scene["headline"])

        # Clean Windows/PowerShell-styled console frame (NO fake macOS traffic lights!)
        tx0, ty0, tx1, ty1 = 72, 168, 1848, 868
        d.rectangle([tx0, ty0, tx1, ty1], fill=BG_RAIL + (255,), outline=LINE_STRONG + (255,), width=1)
        d.rectangle([tx0, ty0, tx1, ty0 + 42], fill=CARD_HEADER + (255,))
        d.line([(tx0, ty0 + 42), (tx1, ty0 + 42)], fill=LINE_SUBTLE + (255,), width=1)
        d.text((tx0 + 22, ty0 + 12), "PS>", font=f_mono_sm, fill=AMBER)
        d.text((tx0 + 66, ty0 + 12), scene.get("terminal_title", "PowerShell — ChipForge.Tools"), font=f_mono_sm, fill=TEXT_SEC)
        draw_corner_ticks(d, tx0 - 8, ty0 - 8, tx1 + 8, ty1 + 8, length=12, color=AMBER + (120,), width=2)

        # Gutter line numbers + syntax-colored commands (skip blank line spacing cleanly)
        ly = ty0 + 84
        line_no = 1
        for line in scene.get("commands", []):
            if line.strip() == "":
                ly += 28
                continue
            d.text((tx0 + 26, ly + 2), f"{line_no:02d}", font=f_mono_sm, fill=LINE_STRONG)
            if line.startswith("#"):
                col = TEXT_MUTED
            elif line.startswith("$") or line.startswith(">"):
                col = CYAN_TEXT
            else:
                col = AMBER
            d.text((tx0 + 78, ly), line, font=f_mono, fill=col)
            ly += 48
            line_no += 1

        # Clean bottom caption strip
        d.rectangle([0, 944, W, H], fill=BG_RAIL + (255,))
        d.line([(0, 944), (W, 944)], fill=LINE_SUBTLE + (255,), width=1)
        note = scene.get("lower_third", "")
        if note:
            d.rectangle([72, 982, 76, 1020], fill=AMBER + (255,))
            d.text((96, 986), note, font=f_body, fill=TEXT_MAIN)

    else:
        # Balanced editorial split layout (no bulky outer card-box!)
        chap_label = scene.get("chapter_label", f"STEP {idx + 1}").replace("•", "/").strip()
        draw_chrome_header(canvas, idx, total, chap_label, scene["headline"])

        bullets = scene.get("bullets", [])
        keycaps = scene.get("keycaps", [])

        img_rel = scene.get("image")
        img_path = REPO_ROOT / img_rel if img_rel else None

        if bullets:
            # Left open column with crisp vertical hairline accent
            lx0, lx1 = 72, 578
            col_top, col_bot = 178, 888
            d.line([(lx0, col_top), (lx0, col_bot)], fill=LINE_SUBTLE + (255,), width=2)

            # Pre-measure bullet heights to vertically balance them nicely
            reserve_keys = 104 if keycaps else 0
            avail_h = (col_bot - col_top - reserve_keys)
            wrapped_items: list[list[str]] = [wrap_text(d, btxt, f_body, (lx1 - lx0) - 70) for btxt in bullets]
            item_heights = [len(lines) * 32 for lines in wrapped_items]
            total_text_h = sum(item_heights)
            gap = max(24, min(48, (avail_h - total_text_h) // max(1, len(bullets) + 1)))
            by = col_top + max(18, (avail_h - (total_text_h + gap * (len(bullets) - 1))) // 2)

            for bi, lines in enumerate(wrapped_items):
                item_top = by
                bullet_meta.append({
                    "rail_x": lx0,
                    "num_x": lx0 + 20,
                    "num_y": by + 2,
                    "label": f"{bi + 1:02d}",
                    "top": item_top,
                    "bot": item_top + len(lines) * 32,
                })
                # Base numeral drawn in calm VFD cyan; animated Amber overlay glides across during playback
                d.text((lx0 + 20, by + 2), f"{bi + 1:02d}", font=f_num, fill=CYAN_TEXT)
                for line in lines:
                    d.text((lx0 + 64, by), line, font=f_body, fill=TEXT_MAIN)
                    by += 32
                by += gap

            if keycaps:
                ky = col_bot - 66
                d.line([(lx0 + 20, ky - 26), (lx1 - 8, ky - 26)], fill=LINE_SUBTLE + (255,), width=1)
                d.text((lx0 + 20, ky - 50), "Keys", font=load_font(14, bold=True, mono=True), fill=TEXT_MUTED)
                kx = lx0 + 20
                for k in keycaps:
                    kx = draw_keycap(d, kx, ky - 8, k, f_key)

            if img_path and img_path.exists():
                img_rect = draw_screenshot_plate(canvas, img_path, (620, 152, 1848, 906), show_ticks=True)
        else:
            if img_path and img_path.exists():
                img_rect = draw_screenshot_plate(canvas, img_path, (72, 152, 1848, 906), show_ticks=True)

        # Clean bottom caption strip
        d.rectangle([0, 944, W, H], fill=BG_RAIL + (255,))
        d.line([(0, 944), (W, 944)], fill=LINE_SUBTLE + (255,), width=1)
        note = scene.get("lower_third", "")
        if note:
            d.rectangle([72, 982, 76, 1020], fill=AMBER + (255,))
            d.text((96, 986), note, font=f_body, fill=TEXT_MAIN)

    return canvas.convert("RGBA"), img_rect, bullet_meta


def ease_in_out_cubic(u: float) -> float:
    u = max(0.0, min(1.0, u))
    return 4 * u * u * u if u < 0.5 else 1 - ((-2 * u + 2) ** 3) / 2


def draw_cursor(draw: ImageDraw.ImageDraw, x: float, y: float, alpha: int = 255) -> None:
    pts_shadow = [(x + p[0] + 2, y + p[1] + 3) for p in [(0, 0), (0, 26), (7, 20), (12, 31), (16, 29), (11, 18), (20, 18)]]
    pts = [(x + p[0], y + p[1]) for p in [(0, 0), (0, 26), (7, 20), (12, 31), (16, 29), (11, 18), (20, 18)]]
    draw.polygon(pts_shadow, fill=(0, 0, 0, int(alpha * 0.48)))
    draw.polygon(pts, fill=(245, 248, 252, alpha), outline=(15, 17, 21, alpha))


def render_animated_clip(
    base_rgba: Image.Image,
    img_rect: tuple[int, int, int, int] | None,
    actions: list[dict[str, Any]],
    scene_wav: Path,
    total_s: float,
    out_mp4: Path,
    demo_video: Path | None = None,
    demo_video_start_s: float = 0.0,
    bullet_meta: list[dict[str, Any]] | None = None,
    speech_start_s: float = 0.45,
    speech_dur_s: float = 0.0,
    bullet_times: list[float] | None = None,
) -> None:
    total_frames = max(1, int(round(total_s * FPS)))
    events: list[dict[str, Any]] = sorted(actions, key=lambda a: float(a.get("at", 0.0)))
    bullets = bullet_meta or []

    # Live embedded MP4 inside the studio bezel (e.g. Scope Stage export from ChipForge Studio)
    if demo_video is not None and demo_video.exists() and img_rect is not None:
        ix, iy, nw, nh = img_rect
        nw = max(2, nw & ~1)
        nh = max(2, nh & ~1)
        base_png = out_mp4.with_suffix(".base.png")
        base_rgba.convert("RGB").save(base_png, "PNG")
        fg = (
            f"[1:v]fps={FPS},scale={nw}:{nh}:flags=lanczos,setpts=PTS-STARTPTS[vid];"
            f"[0:v][vid]overlay={ix}:{iy}:shortest=1[vout]"
        )
        subprocess.run(
            [
                "ffmpeg", "-y",
                "-loop", "1", "-framerate", str(FPS), "-i", str(base_png),
                "-stream_loop", "-1", "-ss", f"{demo_video_start_s:.3f}", "-i", str(demo_video),
                "-i", str(scene_wav),
                "-filter_complex", fg,
                "-map", "[vout]", "-map", "2:a",
                "-t", f"{total_s:.3f}",
                "-c:v", "libx264", "-preset", "medium", "-crf", "18", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2",
                "-shortest",
                str(out_mp4),
            ],
            check=True,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        base_png.unlink(missing_ok=True)
        return

    if (not events or img_rect is None) and not bullets:
        static_png = out_mp4.with_suffix(".static.png")
        base_rgba.convert("RGB").save(static_png, "PNG")
        subprocess.run(
            [
                "ffmpeg", "-y",
                "-loop", "1", "-framerate", str(FPS), "-i", str(static_png),
                "-i", str(scene_wav),
                "-t", f"{total_s:.3f}",
                "-c:v", "libx264", "-preset", "medium", "-crf", "18", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2",
                "-shortest",
                str(out_mp4),
            ],
            check=True,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        static_png.unlink(missing_ok=True)
        return

    ix, iy, nw, nh = img_rect if img_rect is not None else (0, 0, 1, 1)
    swaps: dict[str, Image.Image] = {}
    for ev in events:
        if ev.get("image"):
            p = REPO_ROOT / ev["image"]
            if p.exists():
                swaps[ev["image"]] = Image.open(p).convert("RGBA").resize((nw, nh), Image.Resampling.LANCZOS)

    start_x = ix + nw * 0.50
    start_y = iy + nh * 0.65

    cmd = [
        "ffmpeg", "-y",
        "-f", "rawvideo", "-vcodec", "rawvideo",
        "-s", f"{W}x{H}", "-pix_fmt", "rgb24", "-r", str(FPS),
        "-i", "-",
        "-i", str(scene_wav),
        "-c:v", "libx264", "-preset", "medium", "-crf", "18", "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2",
        "-shortest",
        str(out_mp4),
    ]
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    assert proc.stdin is not None

    segments = []
    prev_x, prev_y = start_x, start_y
    for ev in events:
        t_start = float(ev.get("at", 0.0))
        dur = max(0.35, float(ev.get("duration", 0.85)))
        tx, ty = ev.get("to", [0.5, 0.5])
        end_x = ix + nw * float(tx)
        end_y = iy + nh * float(ty)
        segments.append({
            "t0": t_start,
            "t1": t_start + dur,
            "p0": (prev_x, prev_y),
            "p1": (end_x, end_y),
            "click": bool(ev.get("click", False)),
            "highlight": ev.get("highlight"),
            "hl_hold": float(ev.get("hold", 3.6)),
            "swap_image": ev.get("image"),
            "callout": ev.get("callout"),
        })
        prev_x, prev_y = end_x, end_y

    f_tag = load_font(15, bold=True, mono=True)
    f_num_hi = load_font(18, bold=True, mono=True)
    base_with_swap = base_rgba
    active_swap: str | None = None
    span_dur = speech_dur_s if speech_dur_s > 0.5 else max(2.0, total_s - speech_start_s - 0.5)

    for fi in range(total_frames):
        t = fi / FPS
        for seg in segments:
            if seg["swap_image"] and seg["swap_image"] in swaps and t >= seg["t1"] and active_swap != seg["swap_image"]:
                active_swap = seg["swap_image"]
                tmp_base = base_rgba.copy()
                tmp_base.paste(swaps[active_swap], (ix, iy), swaps[active_swap])
                base_with_swap = tmp_base

        cx, cy = start_x, start_y
        cur_alpha = 0
        if segments:
            first_t0 = segments[0]["t0"]
            last_end = segments[-1]["t1"] + 2.2
            if t >= first_t0 - 0.2 and t <= last_end + 0.4:
                if t < first_t0:
                    cur_alpha = int(255 * ((t - (first_t0 - 0.2)) / 0.2))
                elif t > last_end:
                    cur_alpha = int(255 * max(0.0, 1.0 - (t - last_end) / 0.4))
                else:
                    cur_alpha = 255
                for seg in segments:
                    if t < seg["t0"]:
                        break
                    elif t <= seg["t1"]:
                        u = ease_in_out_cubic((t - seg["t0"]) / (seg["t1"] - seg["t0"]))
                        cx = seg["p0"][0] + (seg["p1"][0] - seg["p0"][0]) * u
                        cy = seg["p0"][1] + (seg["p1"][1] - seg["p0"][1]) * u
                        break
                    else:
                        cx, cy = seg["p1"]

        overlay = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        od = ImageDraw.Draw(overlay)
        dirty = False

        # Wandering Amber rail notch + active bullet number (01 -> 02 -> 03 -> 04)
        if bullets:
            n_b = len(bullets)
            if bullet_times and len(bullet_times) == n_b:
                # Pick the bullet with the largest timestamp <= t (works even if timestamps are non-monotonic)
                started = [(float(bt), bi) for bi, bt in enumerate(bullet_times) if t >= float(bt)]
                if started:
                    best_bt, raw_idx = max(started, key=lambda pair: pair[0])
                    local_t = max(0.0, t - best_bt)
                else:
                    raw_idx = 0
                    local_t = 0.0
            else:
                progress = max(0.0, min(0.9999, (t - speech_start_s) / span_dur))
                raw_idx = int(progress * n_b)
                seg_len = span_dur / n_b
                local_t = max(0.0, (t - speech_start_s) - raw_idx * seg_len)
            # Smooth glide between consecutive bullet positions over 0.35s at each transition
            if raw_idx > 0 and local_t < 0.35:
                u = ease_in_out_cubic(local_t / 0.35)
                prev_b, cur_b = bullets[raw_idx - 1], bullets[raw_idx]
                ry0 = prev_b["top"] + (cur_b["top"] - prev_b["top"]) * u
                ry1 = prev_b["bot"] + (cur_b["bot"] - prev_b["bot"]) * u
            else:
                cur_b = bullets[raw_idx]
                ry0, ry1 = cur_b["top"], cur_b["bot"]
            rx = bullets[raw_idx]["rail_x"]
            od.line([(rx, int(ry0)), (rx, int(ry1))], fill=AMBER + (255,), width=3)
            act = bullets[raw_idx]
            od.text((act["num_x"], act["num_y"]), act["label"], font=f_num_hi, fill=AMBER + (255,))
            dirty = True

        for seg in segments:
            hl = seg["highlight"]
            if hl and len(hl) == 4:
                h_start = seg["t1"] - 0.15
                h_end = seg["t1"] + seg["hl_hold"]
                if h_start <= t <= h_end + 0.35:
                    if t < h_start + 0.25:
                        a = (t - h_start) / 0.25
                    elif t > h_end:
                        a = max(0.0, 1.0 - (t - h_end) / 0.35)
                    else:
                        a = 1.0
                    hx0 = int(ix + hl[0] * nw)
                    hy0 = int(iy + hl[1] * nh)
                    hx1 = int(ix + hl[2] * nw)
                    hy1 = int(iy + hl[3] * nh)
                    od.rectangle(
                        [hx0, hy0, hx1, hy1],
                        fill=(61, 214, 198, int(22 * a)),
                        outline=(61, 214, 198, int(235 * a)),
                        width=2,
                    )
                    if seg["callout"]:
                        tb = od.textbbox((0, 0), seg["callout"], font=f_tag)
                        cw = (tb[2] - tb[0]) + 22
                        ch = (tb[3] - tb[1]) + 14
                        ty = hy0 - ch - 8
                        if ty < iy + 4:
                            ty = min(iy + nh - ch - 6, hy1 + 8)
                        od.rectangle(
                            [hx0, ty, hx0 + cw, ty + ch],
                            fill=(12, 14, 17, int(242 * a)),
                            outline=(61, 214, 198, int(220 * a)),
                            width=1,
                        )
                        od.rectangle([hx0, ty, hx0 + 3, ty + ch], fill=(255, 159, 46, int(245 * a)))
                        od.text((hx0 + 12, ty + 6 - tb[1]), seg["callout"], font=f_tag, fill=(230, 233, 239, int(255 * a)))
                    dirty = True

            if seg["click"]:
                dt = t - seg["t1"]
                if 0.0 <= dt <= 0.55:
                    u = dt / 0.55
                    rad = 8 + 28 * (1 - (1 - u) ** 2)
                    ra = int(215 * (1 - u))
                    rx, ry = seg["p1"]
                    od.ellipse([rx - rad, ry - rad, rx + rad, ry + rad], outline=(61, 214, 198, ra), width=2)
                    dirty = True

        if cur_alpha > 0:
            draw_cursor(od, cx, cy, cur_alpha)
            dirty = True

        frame = Image.alpha_composite(base_with_swap, overlay).convert("RGB") if dirty else base_with_swap.convert("RGB")
        proc.stdin.write(frame.tobytes())

    proc.stdin.close()
    ret = proc.wait()
    if ret != 0:
        raise RuntimeError(f"ffmpeg failed with exit code {ret} for {out_mp4}")


def get_gemini_key() -> str:
    key = os.environ.get("GEMINI_API_KEY")
    if not key and sys.platform == "win32":
        import winreg
        for root, sub in [
            (winreg.HKEY_CURRENT_USER, r"Environment"),
            (winreg.HKEY_LOCAL_MACHINE, r"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"),
        ]:
            try:
                with winreg.OpenKey(root, sub) as k:
                    val, _ = winreg.QueryValueEx(k, "GEMINI_API_KEY")
                    if val:
                        key = str(val)
                        break
            except OSError:
                continue
    if not key:
        raise RuntimeError("GEMINI_API_KEY not found in environment or Windows registry.")
    return key


def synth_gemini(text: str, voice: str, out_wav: Path, model: str = "gemini-3.8-flash-tts") -> None:
    from google import genai
    from google.genai import types

    client = genai.Client(api_key=get_gemini_key())
    resp = client.models.generate_content(
        model=model,
        contents=text,
        config=types.GenerateContentConfig(
            response_modalities=["AUDIO"],
            speech_config={"voice_config": {"prebuilt_voice_config": {"voice_name": voice}}},
        ),
    )
    part = resp.candidates[0].content.parts[0].inline_data
    data = part.data
    if data[:4] == b"RIFF":
        out_wav.write_bytes(data)
    else:
        with wave.open(str(out_wav), "wb") as wf:
            wf.setnchannels(1)
            wf.setsampwidth(2)
            wf.setframerate(SR)
            wf.writeframes(data)


def synth_kokoro(text: str, voice: str, out_wav: Path, model_dir: Path) -> None:
    from kokoro_onnx import Kokoro
    k = Kokoro(str(model_dir / "kokoro-v1.0.onnx"), str(model_dir / "voices-v1.0.bin"))
    samples, sr = k.create(text, voice=voice, speed=1.0, lang="en-us")
    sf.write(str(out_wav), samples, sr)


def synth_edge(text: str, voice: str, out_wav: Path) -> None:
    tmp_mp3 = out_wav.with_suffix(".mp3")
    subprocess.run(
        [sys.executable, "-m", "edge_tts", "--voice", voice, "--text", text, "--write-media", str(tmp_mp3)],
        check=True,
    )
    subprocess.run(
        ["ffmpeg", "-y", "-i", str(tmp_mp3), "-ar", str(SR), "-ac", "1", str(out_wav)],
        check=True,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    tmp_mp3.unlink(missing_ok=True)


def normalize_to_mono_24k(wav_path: Path) -> np.ndarray:
    data, sr = sf.read(str(wav_path), dtype="float32")
    if data.ndim > 1:
        data = data.mean(axis=1)
    if sr != SR:
        tmp = wav_path.with_suffix(".24k.wav")
        subprocess.run(
            ["ffmpeg", "-y", "-i", str(wav_path), "-ar", str(SR), "-ac", "1", str(tmp)],
            check=True,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        data, _ = sf.read(str(tmp), dtype="float32")
        tmp.unlink(missing_ok=True)
    return data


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


def concat_with_xfade(
    clip_paths: list[Path],
    durations: list[float],
    xfade_s: float,
    out_mp4: Path,
    out_w: int = W,
    out_h: int = H,
) -> None:
    if len(clip_paths) == 1:
        v_args = ["-c:v", "copy"] if (out_w, out_h) == (W, H) else [
            "-vf", f"scale={out_w}:{out_h}:flags=lanczos",
            "-c:v", "libx264", "-preset", "medium", "-crf", "17", "-pix_fmt", "yuv420p",
        ]
        subprocess.run(
            [
                "ffmpeg", "-y", "-i", str(clip_paths[0]),
                *v_args, "-af", "loudnorm=I=-14:TP=-1.5:LRA=11",
                "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2",
                "-movflags", "+faststart", str(out_mp4),
            ],
            check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        return

    inputs: list[str] = []
    for p in clip_paths:
        inputs.extend(["-i", str(p)])

    v_filters: list[str] = []
    a_filters: list[str] = []
    cum = durations[0]
    prev_v = "[0:v]"
    prev_a = "[0:a]"
    for i in range(1, len(clip_paths)):
        offset = max(0.0, cum - xfade_s)
        is_last = i == len(clip_paths) - 1
        out_v = f"[v{i}]" if (not is_last or (out_w, out_h) != (W, H)) else "[vout]"
        out_a = f"[a{i}]" if not is_last else "[apre]"
        v_filters.append(f"{prev_v}[{i}:v]xfade=transition=fade:duration={xfade_s:.3f}:offset={offset:.3f}{out_v}")
        a_filters.append(f"{prev_a}[{i}:a]acrossfade=d={xfade_s:.3f}:c1=tri:c2=tri{out_a}")
        prev_v = out_v
        prev_a = out_a
        cum = offset + durations[i]

    if (out_w, out_h) != (W, H):
        v_filters.append(f"{prev_v}scale={out_w}:{out_h}:flags=lanczos[vout]")

    a_filters.append("[apre]loudnorm=I=-14:TP=-1.5:LRA=11[aout]")
    filter_complex = ";".join(v_filters + a_filters)

    subprocess.run(
        [
            "ffmpeg", "-y",
            *inputs,
            "-filter_complex", filter_complex,
            "-map", "[vout]", "-map", "[aout]",
            "-c:v", "libx264", "-preset", "medium", "-crf", "17", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2",
            "-movflags", "+faststart",
            str(out_mp4),
        ],
        check=True,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )


def build_episode(args: argparse.Namespace) -> None:
    ep_path = Path(args.episode).resolve()
    episode = json.loads(ep_path.read_text(encoding="utf-8"))
    ep_id = episode["id"]
    out_dir = Path(args.out_dir).resolve() / ep_id
    cache_dir = out_dir / "tts_cache"
    frames_dir = out_dir / "frames"
    clips_dir = out_dir / "clips"
    for d in (out_dir, cache_dir, frames_dir, clips_dir):
        d.mkdir(parents=True, exist_ok=True)

    music_path = REPO_ROOT / episode.get("music_bed", "tools/tutorial_gen/out/audio/chiptune_march.wav")
    music_bed = normalize_to_mono_24k(music_path) if music_path.exists() else np.zeros(SR, dtype=np.float32)

    scenes: list[dict[str, Any]] = episode["scenes"]
    xfade_s = float(episode.get("xfade_s", XFADE_S))
    srt_entries: list[str] = []
    srt_idx = 1
    chapters: list[tuple[float, str]] = []
    seen_chapters: set[str] = set()
    clip_paths: list[Path] = []
    durations: list[float] = []
    timeline_cursor = 0.0

    for i, scene in enumerate(scenes):
        print(f"[{i + 1}/{len(scenes)}] {scene['id']} ({scene.get('type', 'screenshot')})")
        base_rgba, img_rect, bullet_meta = render_base_scene(scene, episode, i, len(scenes))
        frame_png = frames_dir / f"{i:02d}_{scene['id']}.png"
        base_rgba.convert("RGB").save(frame_png, "PNG")

        narration = scene.get("narration", "").strip()
        lead_s = float(scene.get("lead_s", 0.50))
        tail_s = float(scene.get("tail_s", 0.75))
        demo_only_s = float(scene.get("demo_only_s", 0.0))

        voice_audio = np.zeros(0, dtype=np.float32)
        if narration:
            tts_key = hashlib.sha256(f"{args.tts}|{args.voice}|{narration}".encode("utf-8")).hexdigest()[:16]
            wav_cache = cache_dir / f"{scene['id']}_{args.tts}_{args.voice}_{tts_key}.wav"
            if not wav_cache.exists():
                if args.tts == "gemini":
                    synth_gemini(narration, args.voice, wav_cache)
                elif args.tts == "kokoro":
                    synth_kokoro(narration, args.voice, wav_cache, Path(args.kokoro_dir))
                elif args.tts == "edge":
                    synth_edge(narration, args.voice, wav_cache)
                else:
                    raise ValueError(f"Unknown TTS backend: {args.tts}")
            voice_audio = normalize_to_mono_24k(wav_cache)

        total_s = max(3.0, lead_s + (len(voice_audio) / SR) + demo_only_s + tail_s)
        total_samples = int(round(total_s * SR))
        mix = np.zeros(total_samples, dtype=np.float32)

        lead_n = int(round(lead_s * SR))
        if len(voice_audio) > 0:
            mix[lead_n : lead_n + len(voice_audio)] += voice_audio

        stype = scene.get("type", "screenshot")
        if stype in ("title", "outro"):
            bed = apply_fade(loop_audio(music_bed, total_samples), 0.35, 1.0)
            mix += bed * 0.14
        elif stype == "audio_demo" and demo_only_s > 0:
            # Play demo music from t=0.0s softly ducked under narration, then smoothly swell
            # to full level for the solo window so embedded Scope Stage video is 100% frame-locked!
            bed = apply_fade(loop_audio(music_bed, total_samples), 0.18, 1.40)
            gain = np.full(total_samples, 0.72, dtype=np.float32)
            speech_end = lead_n + len(voice_audio)
            if speech_end > 0:
                duck_env = 0.11
                gain[:speech_end] = duck_env
                ramp_n = min(int(0.45 * SR), max(0, total_samples - speech_end))
                if ramp_n > 0:
                    gain[speech_end : speech_end + ramp_n] = np.linspace(duck_env, 0.72, ramp_n, dtype=np.float32)
            mix += bed * gain

        mix = np.clip(mix, -0.98, 0.98)
        scene_wav = clips_dir / f"{i:02d}_{scene['id']}.wav"
        sf.write(str(scene_wav), mix, SR, subtype="PCM_16")

        scene_start = timeline_cursor if i == 0 else (timeline_cursor - xfade_s)
        chap_title = scene.get("chapter_title")
        if chap_title and chap_title not in seen_chapters:
            chapters.append((scene_start, chap_title))
            seen_chapters.add(chap_title)

        if narration and len(voice_audio) > 0:
            chunks = split_caption_chunks(narration)
            voice_dur = len(voice_audio) / SR
            total_chars = sum(len(c) for c in chunks) or 1
            cur_t = scene_start + lead_s
            for c in chunks:
                dur_c = voice_dur * (len(c) / total_chars)
                srt_entries.append(f"{srt_idx}\n{fmt_srt_time(cur_t)} --> {fmt_srt_time(cur_t + dur_c)}\n{c}\n")
                srt_idx += 1
                cur_t += dur_c

        demo_vid_rel = scene.get("demo_video")
        demo_vid_path = (REPO_ROOT / demo_vid_rel) if demo_vid_rel else None
        demo_vid_start = float(scene.get("demo_video_start_s", 0.0))
        clip_mp4 = clips_dir / f"{i:02d}_{scene['id']}.mp4"
        render_animated_clip(
            base_rgba,
            img_rect,
            scene.get("actions", []),
            scene_wav,
            total_s,
            clip_mp4,
            demo_video=demo_vid_path,
            demo_video_start_s=demo_vid_start,
            bullet_meta=bullet_meta,
            speech_start_s=lead_s,
            speech_dur_s=(len(voice_audio) / SR),
            bullet_times=scene.get("bullet_times"),
        )
        clip_paths.append(clip_mp4)
        durations.append(total_s)
        timeline_cursor = scene_start + total_s

    out_w, out_h = (2560, 1440) if args.res == "1440p" else (1920, 1080)
    res_tag = "1440p" if args.res == "1440p" else "1080p"
    final_mp4 = out_dir / f"{ep_id}_{res_tag}.mp4"
    concat_with_xfade(clip_paths, durations, xfade_s, final_mp4, out_w=out_w, out_h=out_h)

    srt_path = out_dir / f"{ep_id}.en.srt"
    srt_path.write_text("\n".join(srt_entries), encoding="utf-8")

    chap_lines = [f"{fmt_yt_time(t)} {title}" for t, title in chapters]
    desc = episode.get("youtube_description", "")
    chap_txt = "\n".join(chap_lines)
    (out_dir / "youtube_chapters.txt").write_text(
        f"{episode['title']}\n\n{desc}\n\nChapters:\n{chap_txt}\n",
        encoding="utf-8",
    )

    size_mb = final_mp4.stat().st_size / (1024 * 1024)
    print(f"\nDONE: {final_mp4} ({size_mb:.2f} MB, {fmt_yt_time(timeline_cursor)})")
    print(f"SRT : {srt_path}")
    print(f"META: {out_dir / 'youtube_chapters.txt'}")


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--episode", required=True, help="Path to episode JSON script")
    ap.add_argument("--out-dir", default=str(REPO_ROOT / "tools" / "tutorial_gen" / "out"))
    ap.add_argument("--tts", choices=["gemini", "kokoro", "edge"], default="gemini")
    ap.add_argument("--voice", default="Orus")
    ap.add_argument("--kokoro-dir", default="")
    ap.add_argument("--res", choices=["1080p", "1440p"], default="1440p")
    args = ap.parse_args()
    build_episode(args)


if __name__ == "__main__":
    main()
