#!/usr/bin/env python3
"""Upload ChipForge Studio tutorial episodes (MP4 + .en.srt + chapters) to YouTube.

Requires a local OAuth 2.0 Desktop App client_secret JSON (kept outside git).
The OAuth token and upload report are stored inside tools/tutorial_gen/out/ (gitignored).
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path

from google.auth.transport.requests import Request
from google.oauth2.credentials import Credentials
from google_auth_oauthlib.flow import InstalledAppFlow
from googleapiclient.discovery import build
from googleapiclient.errors import HttpError
from googleapiclient.http import MediaFileUpload

REPO_ROOT = Path(__file__).resolve().parents[2]
EPISODES_DIR = REPO_ROOT / "tools" / "tutorial_gen" / "episodes"
OUT_DIR = REPO_ROOT / "tools" / "tutorial_gen" / "out"
TOKEN_PATH = OUT_DIR / "youtube_token.json"
REPORT_PATH = OUT_DIR / "youtube_upload_report.json"

SCOPES = [
    "https://www.googleapis.com/auth/youtube.upload",
    "https://www.googleapis.com/auth/youtube.force-ssl",
]


def get_youtube_client(client_secret: Path):
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    creds: Credentials | None = None
    if TOKEN_PATH.exists():
        creds = Credentials.from_authorized_user_file(str(TOKEN_PATH), SCOPES)
    if not creds or not creds.valid:
        if creds and creds.expired and creds.refresh_token:
            creds.refresh(Request())
        else:
            flow = InstalledAppFlow.from_client_secrets_file(str(client_secret), SCOPES)
            creds = flow.run_local_server(port=0, prompt="consent")
        TOKEN_PATH.write_text(creds.to_json(), encoding="utf-8")
    return build("youtube", "v3", credentials=creds)


def parse_chapters_file(path: Path, fallback_title: str, fallback_desc: str) -> tuple[str, str]:
    if not path.exists():
        return fallback_title, fallback_desc
    raw = path.read_text(encoding="utf-8").strip()
    parts = raw.split("\n\n", 1)
    title = parts[0].strip() if parts else fallback_title
    desc = parts[1].strip() if len(parts) > 1 else fallback_desc
    return title[:100], desc[:4900]


def get_or_create_playlist(yt, title: str, description: str, privacy: str) -> str:
    resp = yt.playlists().list(part="snippet,status", mine=True, maxResults=50).execute()
    for item in resp.get("items", []):
        if item["snippet"]["title"] == title:
            return item["id"]
    created = yt.playlists().insert(
        part="snippet,status",
        body={
            "snippet": {
                "title": title,
                "description": description,
                "defaultLanguage": "en",
            },
            "status": {"privacyStatus": privacy},
        },
    ).execute()
    return created["id"]


def upload_captions(yt, video_id: str, srt_path: Path) -> bool:
    if not srt_path.exists():
        print(f"  [skip] no SRT found: {srt_path.name}")
        return False
    try:
        media = MediaFileUpload(str(srt_path), mimetype="application/x-subrip", resumable=False)
        yt.captions().insert(
            part="snippet",
            body={
                "snippet": {
                    "videoId": video_id,
                    "language": "en",
                    "name": "English",
                    "isDraft": False,
                }
            },
            media_body=media,
        ).execute()
        print(f"  [ok] uploaded captions: {srt_path.name}")
        return True
    except HttpError as ex:
        print(f"  [warn] captions upload failed ({ex.resp.status}): {ex.reason}")
        return False


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--client-secret", required=True, help="Path to OAuth 2.0 Desktop App client_secret.json")
    ap.add_argument("--privacy", choices=["private", "unlisted", "public"], default="private")
    ap.add_argument("--playlist", default="ChipForge Studio Tutorials")
    ap.add_argument("--only", nargs="*", help="Optional episode ids to upload (e.g. episode_01_quickstart)")
    args = ap.parse_args()

    secret_path = Path(args.client_secret).expanduser().resolve()
    if not secret_path.exists():
        raise FileNotFoundError(f"client_secret not found: {secret_path}")

    yt = get_youtube_client(secret_path)

    existing_report: dict[str, dict] = {}
    if REPORT_PATH.exists():
        try:
            existing_report = json.loads(REPORT_PATH.read_text(encoding="utf-8")).get("episodes", {})
        except Exception:
            existing_report = {}

    playlist_id = get_or_create_playlist(
        yt,
        args.playlist,
        "Complete tutorial series for ChipForge Studio — C64 multi-SID workstation, MIDI converter, and GoatTracker 2 tracker.\nhttps://github.com/AndreR/chipforge-studio",
        args.privacy,
    )
    print(f"Playlist: {args.playlist} (https://www.youtube.com/playlist?list={playlist_id})")

    ep_files = sorted(EPISODES_DIR.glob("episode_*.json"))
    results = dict(existing_report)

    for ep_file in ep_files:
        ep = json.loads(ep_file.read_text(encoding="utf-8"))
        ep_id = ep["id"]
        if args.only and ep_id not in args.only:
            continue
        if ep_id in results and results[ep_id].get("videoId"):
            print(f"[skip] already uploaded {ep_id}: {results[ep_id]['url']}")
            continue

        ep_out = OUT_DIR / ep_id
        mp4 = ep_out / f"{ep_id}_1440p.mp4"
        if not mp4.exists():
            mp4 = ep_out / f"{ep_id}_1080p.mp4"
        if not mp4.exists():
            print(f"[skip] no MP4 found for {ep_id}")
            continue

        srt = ep_out / f"{ep_id}.en.srt"
        chap_file = ep_out / "youtube_chapters.txt"
        title, desc = parse_chapters_file(chap_file, ep["title"], ep.get("youtube_description", ""))

        print(f"\nUploading {ep_id}: {title} ({mp4.stat().st_size / (1024*1024):.1f} MB)...")
        media = MediaFileUpload(str(mp4), mimetype="video/mp4", chunksize=8 * 1024 * 1024, resumable=True)
        req = yt.videos().insert(
            part="snippet,status",
            body={
                "snippet": {
                    "title": title,
                    "description": desc,
                    "tags": ["C64", "Commodore 64", "SID", "ChipForge Studio", "GoatTracker", "chiptune", "MIDI", "tutorial"],
                    "categoryId": "28",
                    "defaultLanguage": "en",
                    "defaultAudioLanguage": "en",
                },
                "status": {
                    "privacyStatus": args.privacy,
                    "selfDeclaredMadeForKids": False,
                },
            },
            media_body=media,
        )

        resp = None
        while resp is None:
            status, resp = req.next_chunk()
            if status:
                print(f"  progress: {int(status.progress() * 100)}%")

        vid = resp["id"]
        url = f"https://youtu.be/{vid}"
        print(f"  [ok] uploaded: {url}")

        captions_ok = upload_captions(yt, vid, srt)

        yt.playlistItems().insert(
            part="snippet",
            body={
                "snippet": {
                    "playlistId": playlist_id,
                    "resourceId": {"kind": "youtube#video", "videoId": vid},
                }
            },
        ).execute()
        print("  [ok] added to playlist")

        results[ep_id] = {
            "videoId": vid,
            "url": url,
            "title": title,
            "privacy": args.privacy,
            "captions": captions_ok,
        }
        REPORT_PATH.write_text(
            json.dumps(
                {
                    "playlistId": playlist_id,
                    "playlistUrl": f"https://www.youtube.com/playlist?list={playlist_id}",
                    "episodes": results,
                },
                indent=2,
            ),
            encoding="utf-8",
        )

    print(f"\nDONE! Playlist: https://www.youtube.com/playlist?list={playlist_id}")
    print(f"Report: {REPORT_PATH}")


if __name__ == "__main__":
    main()
