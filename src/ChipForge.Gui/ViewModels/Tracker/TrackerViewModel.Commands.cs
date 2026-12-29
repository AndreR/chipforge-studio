using System;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed record TrackerCommandItem(string Id, string Title, string Shortcut, string Category);

public sealed partial class TrackerViewModel
{
    public ObservableCollection<TrackerCommandItem> FilteredCommands { get; } = [];

    [ObservableProperty] private bool _isCommandPaletteOpen;
    [ObservableProperty] private string _commandSearchText = "";
    [ObservableProperty] private bool _isFindReplaceOpen;
    [ObservableProperty] private string _findInstHex = "01";
    [ObservableProperty] private string _replaceInstHex = "03";
    [ObservableProperty] private bool _findCurrentVoiceOnly;
    [ObservableProperty] private bool _isShortcutsHelpOpen;

    public bool IsAnyOverlayOpen => IsCommandPaletteOpen || IsFindReplaceOpen || IsShortcutsHelpOpen;

    partial void OnIsCommandPaletteOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyOverlayOpen));
    partial void OnIsFindReplaceOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyOverlayOpen));
    partial void OnIsShortcutsHelpOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyOverlayOpen));
    partial void OnCommandSearchTextChanged(string value) => RefreshFilteredCommands();

    // ───────────────────────────── Command Palette (Ctrl+K) ─────────────────────────────

    private static TrackerCommandItem[] AllCommands =>
    [
        new("new_song", Loc.Instance["TrackerCmdNewSong"], "", Loc.Instance["TrackerCmdCatFile"]),
        new("import_sng", Loc.Instance["TrackerCmdImportSng"], "", Loc.Instance["TrackerCmdCatFile"]),
        new("export_mid", Loc.Instance["TrackerCmdExportMid"], "", Loc.Instance["TrackerCmdCatFile"]),
        new("add_subtune", Loc.Instance["TrackerCmdAddSubtune"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("rename_subtune", Loc.Instance["TrackerCmdRenameSubtune"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("clone_subtune", Loc.Instance["TrackerCmdCloneSubtune"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("delete_subtune", Loc.Instance["TrackerCmdDeleteSubtune"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("move_subtune_up", Loc.Instance["TrackerCmdMoveSubtuneUp"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("move_subtune_down", Loc.Instance["TrackerCmdMoveSubtuneDown"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("toggle_edit", Loc.Instance["TrackerCmdToggleEdit"], "Space", Loc.Instance["TrackerCmdCatEditor"]),
        new("toggle_wide", Loc.Instance["TrackerCmdToggleWide"], "", Loc.Instance["TrackerCmdCatView"]),
        new("play_from_start", Loc.Instance["TrackerCmdPlayFromStart"], "Ctrl+F5", Loc.Instance["TrackerCmdCatPlayback"]),
        new("loop_pattern", Loc.Instance["TrackerCmdLoopPattern"], "Ctrl+L", Loc.Instance["TrackerCmdCatPlayback"]),
        new("panic", Loc.Instance["TrackerCmdPanic"], "Shift+Esc", Loc.Instance["TrackerCmdCatPlayback"]),
        new("mute_voice", Loc.Instance["TrackerCmdMuteVoice"], "F9", Loc.Instance["TrackerCmdCatPlayback"]),
        new("solo_voice", Loc.Instance["TrackerCmdSoloVoice"], "F10", Loc.Instance["TrackerCmdCatPlayback"]),
        new("audition_row", Loc.Instance["TrackerCmdAuditionRow"], "Alt+Space", Loc.Instance["TrackerCmdCatPlayback"]),
        new("pack_arp", Loc.Instance["TrackerCmdPackArp"], "", Loc.Instance["TrackerCmdCatComp"]),
        new("triad", Loc.Instance["TrackerCmdTriad"], "", Loc.Instance["TrackerCmdCatComp"]),
        new("bordun", Loc.Instance["TrackerCmdBordun"], "", Loc.Instance["TrackerCmdCatComp"]),
        new("humanize", Loc.Instance["TrackerCmdHumanize"], "", Loc.Instance["TrackerCmdCatGroove"]),
        new("legato", Loc.Instance["TrackerCmdLegato"], "", Loc.Instance["TrackerCmdCatGroove"]),
        new("swing", Loc.Instance["TrackerCmdSwing"], "", Loc.Instance["TrackerCmdCatGroove"]),
        new("interp_fx", Loc.Instance["TrackerCmdInterpFx"], "Ctrl+I", Loc.Instance["TrackerCmdCatEditor"]),
        new("select_all", Loc.Instance["TrackerCmdSelectAll"], "Ctrl+A", Loc.Instance["TrackerCmdCatEditor"]),
        new("mix_paste", Loc.Instance["TrackerCmdMixPaste"], "Ctrl+Shift+V", Loc.Instance["TrackerCmdCatEditor"]),
        new("flood_selection", Loc.Instance["TrackerCmdFloodSelection"], "Ctrl+F", Loc.Instance["TrackerCmdCatEditor"]),
        new("insert_row_all", Loc.Instance["TrackerCmdInsertRowAll"], "Ctrl+Ins", Loc.Instance["TrackerCmdCatEditor"]),
        new("delete_row_all", Loc.Instance["TrackerCmdDeleteRowAll"], "Ctrl+Shift+Back", Loc.Instance["TrackerCmdCatEditor"]),
        new("expand_pattern", Loc.Instance["TrackerCmdExpandPattern"], "Ctrl+Shift+E", Loc.Instance["TrackerCmdCatEditor"]),
        new("shrink_pattern", Loc.Instance["TrackerCmdShrinkPattern"], "Ctrl+Shift+D", Loc.Instance["TrackerCmdCatEditor"]),
        new("apply_inst_selection", Loc.Instance["TrackerCmdApplyInstSelection"], "Ctrl+Click", Loc.Instance["TrackerCmdCatEditor"]),
        new("toggle_drums", Loc.Instance["TrackerCmdToggleDrums"], "", Loc.Instance["TrackerCmdCatTools"]),
        new("toggle_regs", Loc.Instance["TrackerCmdToggleRegs"], "", Loc.Instance["TrackerCmdCatView"]),
        new("find_replace", Loc.Instance["TrackerCmdFindReplace"], "Ctrl+H", Loc.Instance["TrackerCmdCatTools"]),
        new("next_conflict", Loc.Instance["TrackerCmdNextConflict"], "", Loc.Instance["TrackerCmdCatDiag"]),
        new("optimize_patterns", Loc.Instance["TrackerOptimizePatterns"], "", Loc.Instance["TrackerCmdCatTools"]),
        new("stream_u64", Loc.Instance["TrackerCmdStreamU64"], "", Loc.Instance["TrackerCmdCatHardware"]),
        new("bypass_edits", Loc.Instance["TrackerCmdBypassEdits"], "", Loc.Instance["TrackerCmdCatEditor"]),
        new("capture_notes", Loc.Instance["TrackerCmdCaptureNotes"], "", Loc.Instance["TrackerCmdCatEditor"]),
        new("shortcuts_help", Loc.Instance["TrackerCmdShortcutsHelp"], "Shift+F1", Loc.Instance["TrackerCmdCatHelp"]),
    ];

    public void RefreshFilteredCommands()
    {
        FilteredCommands.Clear();
        string q = (CommandSearchText ?? "").Trim();
        foreach (var cmd in AllCommands)
        {
            if (string.IsNullOrEmpty(q)
                || cmd.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || cmd.Category.Contains(q, StringComparison.OrdinalIgnoreCase)
                || cmd.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                || cmd.Shortcut.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredCommands.Add(cmd);
            }
        }
    }

    public void OpenCommandPalette()
    {
        IsFindReplaceOpen = false;
        IsShortcutsHelpOpen = false;
        CommandSearchText = "";
        RefreshFilteredCommands();
        IsCommandPaletteOpen = true;
    }

    public void CloseCommandPalette() => IsCommandPaletteOpen = false;

    public void OpenFindReplace()
    {
        IsCommandPaletteOpen = false;
        IsShortcutsHelpOpen = false;
        if (FocusedInstrumentId > 0)
            FindInstHex = $"{FocusedInstrumentId:X2}";
        IsFindReplaceOpen = true;
    }

    public void CloseFindReplace() => IsFindReplaceOpen = false;

    public void ToggleShortcutsHelp()
    {
        bool next = !IsShortcutsHelpOpen;
        if (next)
        {
            IsCommandPaletteOpen = false;
            IsFindReplaceOpen = false;
        }
        IsShortcutsHelpOpen = next;
    }

    public void CloseAllOverlays()
    {
        IsCommandPaletteOpen = false;
        IsFindReplaceOpen = false;
        IsShortcutsHelpOpen = false;
    }

    public bool ExecuteBuiltInCommand(string id)
    {
        switch (id)
        {
            case "toggle_edit":
                IsEditMode = !IsEditMode;
                return true;
            case "add_subtune":
                AddNewSubtuneAsync().FireAndForget(context: "Tracker");
                return true;
            case "rename_subtune":
                BeginRenameSubtune();
                return true;
            case "clone_subtune":
                CloneCurrentSubtuneAsync().FireAndForget(context: "Tracker");
                return true;
            case "delete_subtune":
                DeleteCurrentSubtuneAsync().FireAndForget(context: "Tracker");
                return true;
            case "move_subtune_up":
                MoveCurrentSubtuneAsync(-1).FireAndForget(context: "Tracker");
                return true;
            case "move_subtune_down":
                MoveCurrentSubtuneAsync(+1).FireAndForget(context: "Tracker");
                return true;
            case "toggle_wide":
                IsWideMode = !IsWideMode;
                return true;
            case "play_from_start":
                _preview.Seek(0);
                _preview.PlayAsync().FireAndForget(context: "Tracker");
                return true;
            case "loop_pattern":
                LoopFocusedPattern();
                return true;
            case "panic":
                _preview.Panic();
                return true;
            case "mute_voice":
                _ = ToggleVoiceMuteAsync(SelectedChannel);
                return true;
            case "solo_voice":
                _ = SoloVoiceAsync(SelectedChannel);
                return true;
            case "audition_row":
                AuditionCurrentRowChord();
                return true;
            case "triad":
                ApplyCompositionHelper(0);
                return true;
            case "bordun":
                ApplyCompositionHelper(1);
                return true;
            case "humanize":
                ApplyGrooveHelper(0);
                return true;
            case "legato":
                ApplyGrooveHelper(1);
                return true;
            case "swing":
                ApplyGrooveHelper(2);
                return true;
            case "interp_fx":
                InterpolateFxInSelection();
                return true;
            case "select_all":
                SelectAllCycle();
                return true;
            case "mix_paste":
                PasteAtCursor(mix: true);
                return true;
            case "flood_selection":
                FloodSelection();
                return true;
            case "insert_row_all":
                InsertRowOnCurrentVoice(allVoices: true);
                return true;
            case "delete_row_all":
                DeleteRowOnCurrentVoice(allVoices: true);
                return true;
            case "expand_pattern":
                ExpandCurrentPattern();
                return true;
            case "shrink_pattern":
                ShrinkCurrentPattern();
                return true;
            case "apply_inst_selection":
                ApplyInstrumentFromDock(FocusedInstrumentId, forceAssign: true);
                return true;
            case "toggle_drums":
                ShowDrumSequencer = !ShowDrumSequencer;
                return true;
            case "toggle_regs":
                ShowRegisterInspector = !ShowRegisterInspector;
                return true;
            case "find_replace":
                OpenFindReplace();
                return true;
            case "next_conflict":
                JumpToNextFilterConflict();
                return true;
            case "bypass_edits":
                if (HasOverrides)
                    BypassEdits = !BypassEdits;
                return true;
            case "capture_notes":
                CaptureRecentNotesToCursor();
                return true;
            case "shortcuts_help":
                ToggleShortcutsHelp();
                return true;
            default:
                return false;
        }
    }

    // ───────────────────────────── Find & Replace (Ctrl+H) ─────────────────────────────

    public int ReplaceInstrumentInSong()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return 0;
        if (!byte.TryParse((FindInstHex ?? "").Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte fromInst)
            || !byte.TryParse((ReplaceInstHex ?? "").Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte toInst))
            return 0;

        if (fromInst == 0 || toInst == 0 || fromInst > Gt2Constants.MaxInstruments || toInst > Gt2Constants.MaxInstruments || fromInst == toInst)
            return 0;

        int c0 = FindCurrentVoiceOnly ? Math.Clamp(SelectedChannel, 0, snap.TotalVoices - 1) : 0;
        int c1 = FindCurrentVoiceOnly ? c0 : snap.TotalVoices - 1;
        int count = 0;
        bool pushed = false;

        for (int ch = c0; ch <= c1; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int r = 0; r < snap.TotalRows; r++)
            {
                if (col[r].Inst != fromInst) continue;
                if (!pushed) { PushUndoState(); pushed = true; }
                var ov = GetOrCreateOverride(ch, r);
                ov.Inst = toInst;
                count++;
            }
        }

        if (count > 0)
            CommitLiveEdit(advanceRow: false, "Replace Instrument");
        return count;
    }

    public int StripAllFxInSelectionOrVoice()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return 0;

        int r0, r1, c0, c1;
        if (HasBlockSelection)
        {
            (r0, r1, c0, c1) = GetEffectiveSelectionRange();
            r0 = Math.Clamp(r0, 0, snap.TotalRows - 1);
            r1 = Math.Clamp(r1, r0, snap.TotalRows - 1);
            c0 = Math.Clamp(c0, 0, snap.TotalVoices - 1);
            c1 = Math.Clamp(c1, c0, snap.TotalVoices - 1);
        }
        else
        {
            r0 = 0;
            r1 = snap.TotalRows - 1;
            c0 = FindCurrentVoiceOnly || SelectedChannel >= 0
                ? Math.Clamp(SelectedChannel, 0, snap.TotalVoices - 1)
                : 0;
            c1 = c0;
        }

        int count = 0;
        bool pushed = false;
        for (int ch = c0; ch <= c1; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int r = r0; r <= r1; r++)
            {
                if (col[r].Cmd == 0 && col[r].Data == 0) continue;
                if (!pushed) { PushUndoState(); pushed = true; }
                var ov = GetOrCreateOverride(ch, r);
                ov.Cmd = 0;
                ov.Data = 0;
                count++;
            }
        }

        if (count > 0)
            CommitLiveEdit(advanceRow: false, "Strip FX");
        return count;
    }

    public bool JumpToNextFilterConflict()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return false;
        int start = Math.Clamp(SelectedRow, 0, snap.TotalRows - 1);
        for (int offset = 1; offset <= snap.TotalRows; offset++)
        {
            int r = (start + offset) % snap.TotalRows;
            for (int chip = 0; chip < snap.NumSids; chip++)
            {
                if (!snap.GetChipFilterStateAt(chip, r).HasConflict)
                    continue;
                int targetCh = (SelectedChannel / 3 == chip) ? SelectedChannel : chip * 3;
                SelectCell(r, targetCh, seekIfRequested: true);
                return true;
            }
        }
        return false;
    }
}
