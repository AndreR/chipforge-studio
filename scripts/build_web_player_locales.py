#!/usr/bin/env python3
"""Extracts compact web-player locale JSON files from src/ChipForge.Gui/Locales/*.json.

Keeps src/ChipForge.Gui/Locales as the single source of truth while keeping browser
downloads tiny (~2-3 KB per language instead of ~95 KB).
"""
import json
import pathlib
import sys

LANGS = ("en", "de", "es", "fi", "fr", "hu", "it", "nl", "pl", "sv")

# Maps web-player key -> key inside src/ChipForge.Gui/Locales/{lang}.json
KEY_MAP = {
    # Reused Desktop keys
    "play": "ActionPlay",
    "pause": "PausePreview",
    "stop": "StopPreview",
    "loopATip": "LoopATip",
    "loopBTip": "LoopBTip",
    "loopClearTip": "LoopClearTip",
    "stereoHeadphone": "ViceStereoHeadphone",
    "stereoMono": "ViceStereoMono",
    "speedTip": "SpeedTip",
    "author": "Author",
    "copy": "Copyright",
    "songTitle": "SongTitle",
    # Web-player keys
    "noSong": "WebPlayerNoSong",
    "openFiles": "WebPlayerOpenFiles",
    "sidSpeedAutoTip": "WebPlayerSidSpeedAutoTip",
    "openTip": "WebPlayerOpenTip",
    "demo": "WebPlayerDemo",
    "demoTip": "WebPlayerDemoTip",
    "shareTip": "WebPlayerShareTip",
    "wakeLockTip": "WebPlayerWakeLockTip",
    "feedback": "WebPlayerFeedback",
    "studioTip": "WebPlayerStudioTip",
    "tabMix": "WebPlayerTabMix",
    "tabVoices": "WebPlayerTabVoices",
    "tabHw": "WebPlayerTabHw",
    "stageLabel": "WebPlayerStageLabel",
    "subtune": "WebPlayerSubtune",
    "clock": "WebPlayerClock",
    "speed": "WebPlayerSpeed",
    "stereo": "WebPlayerStereo",
    "stereoTip": "WebPlayerStereoTip",
    "stereoMonoTip": "WebPlayerStereoMonoTip",
    "stereoHardLR": "WebPlayerHardLR",
    "swap23Tip": "WebPlayerSwap23Tip",
    "busTip": "WebPlayerBusTip",
    "rollTip": "WebPlayerRollTip",
    "rtaTip": "WebPlayerRtaTip",
    "regsTip": "WebPlayerRegsTip",
    "norm": "WebPlayerNorm",
    "normTip": "WebPlayerNormTip",
    "emptySub": "WebPlayerEmptySub",
    "emptyDesc": "WebPlayerEmptyDesc",
    "play2SidDemo": "WebPlayerPlay2SidDemo",
    "oneSidDemo": "WebPlayer1SidDemo",
    "openDots": "WebPlayerOpenDots",
    "emptyHint": "WebPlayerEmptyHint",
    "dropTitle": "WebPlayerDropTitle",
    "ready": "WebPlayerReady",
    "local": "WebPlayerLocal",
    "feedbackLong": "WebPlayerFeedbackLong",
    "metrics": "WebPlayerMetrics",
    "highDsp": "WebPlayerHighDsp",
    "restartTip": "WebPlayerRestartTip",
    "playPauseTip": "WebPlayerPlayPauseTip",
    "nextTip": "WebPlayerNextTip",
    "loopTip": "WebPlayerLoopTip",
    "songLoopTip": "WebPlayerSongLoopTip",
    "muteTip": "WebPlayerMuteTip",
    "loopFull": "WebPlayerLoopFull",
    "rollSeekTip": "WebPlayerRollSeekTip",
    "languageTip": "WebPlayerLanguageTip",
    "libBtn": "WebPlayerLibBtn",
    "libTip": "WebPlayerLibTip",
    "browseLib": "WebPlayerBrowseLib",
    "libTitle": "WebPlayerLibTitle",
    "libTabBuiltin": "WebPlayerLibTabBuiltin",
    "libTabLocal": "WebPlayerLibTabLocal",
    "libTabPlaylists": "WebPlayerLibTabPlaylists",
    "libChooseFolder": "WebPlayerLibChooseFolder",
    "libReconnect": "WebPlayerLibReconnect",
    "libDisconnect": "WebPlayerLibDisconnect",
    "libRefresh": "WebPlayerLibRefresh",
    "libClear": "WebPlayerLibClear",
    "libSearchPlaceholder": "WebPlayerLibSearchPlaceholder",
    "libOptinTitle": "WebPlayerLibOptinTitle",
    "libLoadHvsc": "WebPlayerLibLoadHvsc",
    "libPlayAll": "WebPlayerLibPlayAll",
    "libSaveQueue": "WebPlayerLibSaveQueue",
    "libNewPlaylist": "WebPlayerLibNewPlaylist",
    "libRename": "WebPlayerLibRename",
    "libLegalShort": "WebPlayerLibLegalShort",
    "hvscOptinDesc": "WebPlayerLibOptinDesc",
    "hvscOptinLegal": "WebPlayerLibOptinLegal",
    "hvscUpdateAvailable": "WebPlayerLibHvscUpdateAvailable",
    "hvscFetching": "WebPlayerHvscFetching",
    "hvscInvalidPath": "WebPlayerHvscInvalidPath",
    "hvscApiError": "WebPlayerHvscApiError",
    "hvscRedirectBlocked": "WebPlayerHvscRedirectBlocked",
    "hvscRefreshTip": "WebPlayerHvscRefreshTip",
    "hvscIndexDownloading": "WebPlayerHvscIndexDownloading",
    "hvscCheckingUpdate": "WebPlayerHvscCheckingUpdate",
    "statusPlaying": "WebPlayerStatusPlaying",
    "statusPaused": "WebPlayerStatusPaused",
    "statusError": "WebPlayerStatusError",
    "statusNormalizing": "WebPlayerStatusNormalizing",
    "statusLoadingSong": "WebPlayerStatusLoadingSong",
    "statusLoadingItem": "WebPlayerStatusLoadingItem",
    "statusLoadingWasm": "WebPlayerStatusLoadingWasm",
    "statusEngineReady": "WebPlayerStatusEngineReady",
    "statusReadyHint": "WebPlayerStatusReadyHint",
    "shareCopied": "WebPlayerShareCopied",
    "sharePrompt": "WebPlayerSharePrompt",
    "shareTooLarge": "WebPlayerShareTooLarge",
    "shareEncodeError": "WebPlayerShareEncodeError",
    "shareDecodeError": "WebPlayerShareDecodeError",
    "loadedSonglengths": "WebPlayerLoadedSonglengths",
    "externalConfirm": "WebPlayerExternalConfirm",
    "externalCancelled": "WebPlayerExternalCancelled",
    "externalInvalidScheme": "WebPlayerExternalInvalidScheme",
    "fetchingRemote": "WebPlayerFetchingRemote",
    "loadingCachedHvsc": "WebPlayerLoadingCachedHvsc",
    "localUnreadableFallback": "WebPlayerLocalUnreadableFallback",
    "addedToQueue": "WebPlayerAddedToQueue",
    "workletCrashed": "WebPlayerWorkletCrashed",
    "fileTooLarge": "WebPlayerFileTooLarge",
    "zipEmpty": "WebPlayerZipEmpty",
    "unsupportedFile": "WebPlayerUnsupportedFile",
    "stilTitle": "WebPlayerStilTitle",
    "stilChecking": "WebPlayerStilChecking",
    "stilDownloading": "WebPlayerStilDownloading",
    "stilUnavailable": "WebPlayerStilUnavailable",
    "stilNotFound": "WebPlayerStilNotFound",
    "stilError": "WebPlayerStilError",
    "libFavAdded": "WebPlayerLibFavAdded",
    "libFavRemoved": "WebPlayerLibFavRemoved",
    "libPromptNewPl": "WebPlayerLibPromptNewPlaylist",
    "libPromptSaveQ": "WebPlayerLibPromptSaveQueue",
    "libPromptRenamePl": "WebPlayerLibPromptRenamePlaylist",
    "libConfirmDeletePl": "WebPlayerLibConfirmDeletePlaylist",
    "libPlCreated": "WebPlayerLibPlaylistCreated",
    "libPlSaved": "WebPlayerLibPlaylistSaved",
    "libPlDeleted": "WebPlayerLibPlaylistDeleted",
    "libPlExported": "WebPlayerLibPlaylistExported",
    "libPlImported": "WebPlayerLibPlaylistImported",
    "libPlImportTooLarge": "WebPlayerLibPlaylistImportTooLarge",
    "libPlImportError": "WebPlayerLibPlaylistImportError",
    "libPlEmpty": "WebPlayerLibPlaylistEmpty",
    "libNoMatches": "WebPlayerLibNoMatches",
    "libNoFolder": "WebPlayerLibNoFolder",
    "libLocalScanning": "WebPlayerLibLocalScanning",
    "libLocalConnected": "WebPlayerLibLocalConnected",
    "libLocalDisconnected": "WebPlayerLibLocalDisconnected",
    "libLocalPermDenied": "WebPlayerLibLocalPermissionDenied",
    "libLocalIndexing": "WebPlayerLibLocalIndexing",
    "libLocalIndexed": "WebPlayerLibLocalIndexed",
    "libHvscRefreshing": "WebPlayerLibHvscRefreshing",
    "libHvscDownloading": "WebPlayerLibHvscDownloading",
    "libHvscLoaded": "WebPlayerLibHvscLoaded",
    "libHvscCleared": "WebPlayerLibHvscCleared",
    "libHvscNotLoaded": "WebPlayerLibHvscNotLoaded",
    "libReconnectHint": "WebPlayerLibReconnectHint",
}


def main() -> int:
    root = pathlib.Path(__file__).resolve().parent.parent
    src_dir = root / "src" / "ChipForge.Gui" / "Locales"
    out_dir = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else None
    if out_dir is not None:
        out_dir.mkdir(parents=True, exist_ok=True)

    missing = []
    for lang in LANGS:
        src_path = src_dir / f"{lang}.json"
        data = json.loads(src_path.read_text(encoding="utf-8-sig"))
        compact = {}
        for web_key, desktop_key in KEY_MAP.items():
            val = data.get(desktop_key)
            if not isinstance(val, str) or not val:
                missing.append(f"{lang}.json missing {desktop_key} (for {web_key})")
                continue
            compact[web_key] = val
        if out_dir is not None:
            out_path = out_dir / f"{lang}.json"
            out_path.write_text(
                json.dumps(compact, ensure_ascii=False, separators=(",", ":")),
                encoding="utf-8",
            )

    if missing:
        for m in missing:
            print(f"ERROR: {m}", file=sys.stderr)
        return 1

    print(f"Validated {len(LANGS)} locales x {len(KEY_MAP)} keys" + (f" -> {out_dir}" if out_dir else ""))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
