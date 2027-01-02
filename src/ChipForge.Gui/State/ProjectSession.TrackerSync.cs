using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ChipForge.Core;

namespace ChipForge.Gui.State;

public sealed partial class ProjectSession
{
    public void NotifyTrackerOverridesChanged() => OptionsChanged?.Invoke();

    public void EnsureTrackerBaselineArrangement(PreviewTrackerSnapshot? snap)
    {
        if (TrackerBaselineArrangement is not null || TrackerOverrides.Count > 0)
            return;
        var curArr = IsStandaloneMode ? StandaloneSong?.Arrangement : MutableArrangement;
        if (curArr is { Patterns.Count: > 0 })
            TrackerBaselineArrangement = curArr.Clone();
        else if (snap is { Patterns.Count: > 0 })
            TrackerBaselineArrangement = MutableArrangementData.FromPatternsAndOrders(
                snap.Patterns, snap.ChannelOrders, snap.ChannelLoopOrderIndices);
    }

    public TrackerStateSnapshot CaptureTrackerState(bool includeInstruments = false)
    {
        var (row, ch) = CaptureTrackerCursor?.Invoke() ?? (0, 0);
        var activeArr = IsStandaloneMode ? StandaloneSong?.Arrangement?.Clone() : MutableArrangement?.Clone();
        return new TrackerStateSnapshot(
            SubtuneIndex: ActiveSubtuneIndex,
            Overrides: TrackerOverrides.Select(o => o.Clone()).ToList(),
            Arrangement: activeArr,
            StandaloneSong: StandaloneSong?.Clone(),
            Bookmarks: TrackerBookmarks.Select(b => b.Clone()).ToList(),
            Chords: ChordTrack.Select(c => c.Clone()).ToList(),
            ChannelPatternLens: ChannelPatternLens.ToArray(),
            SelectedRow: row,
            SelectedChannel: ch,
            Instruments: includeInstruments ? PreviewAudioService.ExportProjectInstruments() : null);
    }

    public void RestoreTrackerState(TrackerStateSnapshot state)
    {
        bool prevSuspend = _suspendOptionEvents;
        _suspendOptionEvents = true;
        try
        {
            if (ActiveSubtuneIndex != state.SubtuneIndex
                && state.SubtuneIndex >= 0
                && state.SubtuneIndex < Subtunes.Count)
            {
                SwitchSubtune(state.SubtuneIndex);
            }

            if (state.Instruments is not null)
                PreviewAudioService.RestoreProjectInstruments(state.Instruments);

            TrackerOverrides = state.Overrides.Select(o => o.Clone()).ToList();
            TrackerBookmarks = state.Bookmarks.Select(b => b.Clone()).ToList();
            ChordTrack = state.Chords.Select(c => c.Clone()).ToList();
            Array.Clear(ChannelPatternLens);
            if (state.ChannelPatternLens is { Length: > 0 } lens)
                Array.Copy(lens, ChannelPatternLens, Math.Min(lens.Length, ChannelPatternLens.Length));

            if (state.StandaloneSong is not null)
            {
                StandaloneSong = state.StandaloneSong.Clone();
                if (state.Arrangement is not null)
                    StandaloneSong.Arrangement = state.Arrangement.Clone();
                MutableArrangement = null;
            }
            else
            {
                StandaloneSong = null;
                MutableArrangement = state.Arrangement?.Clone();
            }

            BypassTrackerEdits = false;
            SaveCurrentToActiveSubtune();
            OnPropertyChanged(nameof(ActiveSubtuneIndex));
            OnPropertyChanged(nameof(IsStandaloneMode));
            OnPropertyChanged(nameof(HasActiveSong));
        }
        finally
        {
            _suspendOptionEvents = prevSuspend;
        }
        TrackerStateRestored?.Invoke(state);
        NotifyTrackerOverridesChanged();
    }

    public void RestoreTrackerOverridesOnly(List<TrackerCellOverride> overrides)
    {
        TrackerOverrides = overrides.Select(o => o.Clone()).ToList();
        SaveCurrentToActiveSubtune();
        NotifyTrackerOverridesChanged();
    }

    public void PropagatePatternRowToSnapshot(
        PreviewTrackerSnapshot snap,
        int patternId,
        int patRow,
        TrackerRow patCell,
        int skipCh,
        int skipRow)
    {
        foreach (var (occCh, occEntry) in snap.FindPatternOccurrences(patternId))
        {
            if (occCh < 0 || occCh >= snap.ChannelRows.Length) continue;
            int reps = Math.Max(1, occEntry.RepeatCount);
            for (int rep = 0; rep < reps; rep++)
            {
                int occRow = occEntry.StartRow + rep * occEntry.PatternLength + patRow;
                if (occRow < 0 || occRow >= snap.ChannelRows[occCh].Length) continue;
                var occCell = patCell;
                if (occEntry.Transpose != 0 && occCell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                    occCell.Note = (byte)Math.Clamp(occCell.Note + occEntry.Transpose, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                snap.ChannelRows[occCh][occRow] = occCell;
                if (occCh != skipCh || occRow != skipRow)
                    TrackerOverrides.RemoveAll(o => o.Channel == occCh && o.Row == occRow);
            }
        }
    }

    public bool ApplyEditedCellsToArrangementAndSnapshot(
        PreviewTrackerSnapshot snap,
        IEnumerable<(int Ch, int Row)> editedCells)
    {
        TrackerCellOverride.ApplyTo(snap.ChannelRows, TrackerOverrides);
        var arr = IsStandaloneMode ? StandaloneSong?.Arrangement : MutableArrangement;
        if (arr is not { Patterns.Count: > 0 })
            return false;

        string? notice = null;
        foreach (var (ch, row) in editedCells.OrderBy(c => c.Ch).ThenBy(c => c.Row))
        {
            if (ch < 0 || ch >= snap.ChannelRows.Length || row < 0 || row >= snap.ChannelRows[ch].Length)
                continue;

            int patternId;
            int patRow;
            int transpose;
            var entry = snap.FindOrderEntryAtRow(ch, row);
            if (entry is not null && row >= entry.StartRow && row < entry.EndRow)
            {
                if (entry.PatternId < 0 || entry.PatternId >= arr.Patterns.Count)
                {
                    TrackerOverrides.RemoveAll(o => o.Channel == ch && o.Row == row);
                    snap.ChannelRows[ch][row] = TrackerRow.Empty;
                    notice ??= Loc.Format("TrackerGridInvalidPatternId", entry.PatternId, ch + 1, Math.Max(0, arr.Patterns.Count - 1), Gt2Constants.MaxPatterns);
                    continue;
                }
                int patLen = Math.Max(1, entry.PatternLength);
                patternId = entry.PatternId;
                patRow = (row - entry.StartRow) % patLen;
                transpose = entry.Transpose;
            }
            else if (!arr.TryResolveOrExtendRow(
                ch, row, snap.BarRows,
                out patternId, out patRow, out transpose, out _, out bool hitPatternCap))
            {
                TrackerOverrides.RemoveAll(o => o.Channel == ch && o.Row == row);
                snap.ChannelRows[ch][row] = TrackerRow.Empty;
                notice ??= hitPatternCap
                    ? Loc.Format("TrackerGridPatternLimitExtend", Gt2Constants.MaxPatterns, ch + 1)
                    : Loc.Format("TrackerGridTrailingRowBlocked", row, ch + 1);
                continue;
            }

            if (patRow < 0 || patRow >= arr.Patterns[patternId].RowCount)
                continue;

            var patCell = snap.ChannelRows[ch][row];
            if (transpose != 0 && patCell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                patCell.Note = (byte)Math.Clamp(patCell.Note - transpose, Gt2Constants.NoteMin, Gt2Constants.NoteMax);

            arr.SetPatternRow(patternId, patRow, patCell);
            PropagatePatternRowToSnapshot(snap, patternId, patRow, patCell, ch, row);
        }

        if (notice is not null)
            NotifyStatus(notice);

        return true;
    }

    private static string FormatStandaloneMidiInfo(StandaloneSongSpec s) =>
        Loc.Format("StandaloneMidiInfo", s.Bars, Math.Round(s.Bpm), s.TsNum, s.TsDen);

    private string FormatImportedSngMidiInfo(StandaloneSongSpec s) =>
        string.Create(Loc.Instance.CurrentCulture,
            $"SNG · {Path.GetFileName(s.ImportedSngPath ?? "")} · {NumSids}× SID · {s.Arrangement?.Patterns.Count ?? 0} {Loc.Instance["ProjectInfoPatterns"]} · ~{s.Bpm:F0} BPM");

    public void StartNewStandaloneSong(double bpm = 120.0, int bars = 16, int tsNum = 4, int tsDen = 4, int rowsPerBeat = 4, int? numSidsIndex = null)
    {
        UndoHistory.Clear();
        TrackerBaselineArrangement = null;
        ActiveProjectPath = null;
        _activeProjectCreatedUtc = null;
        MissingProjectSourcePath = null;
        InputPath = "";
        OutputPath = "";
        IsBatch = false;
        StandaloneSong = null;
        MutableArrangement = null;
        Subtunes = [];
        _subtuneMutableArrangements.Clear();
        ActiveSubtuneIndex = 0;

        if (numSidsIndex is { } sidIdx)
        {
            using (SuppressSidReductionPrompt())
                NumSidsIndex = sidIdx;
        }

        StandaloneSong = new StandaloneSongSpec
        {
            Bpm = Math.Clamp(bpm, 40.0, 240.0),
            Bars = Math.Clamp(bars, 1, 256),
            TsNum = Math.Clamp(tsNum, 2, 12),
            TsDen = tsDen,
            RowsPerBeat = Math.Clamp(rowsPerBeat, 2, 8),
        };
        StandaloneSong.Arrangement = MutableArrangementData.CreateDefault(
            NumSids * 3, StandaloneSong.Bars, StandaloneSong.BarRows);
        MutableArrangement = null;
        if (string.IsNullOrWhiteSpace(SongTitle))
            SongTitle = "Untitled SID";
        _arrangementEdited = false;
        MidiStats = null;
        MidiInfo = FormatStandaloneMidiInfo(StandaloneSong);
        TrackSummaries = [];
        TrackOverrides = [];
        StrophePlan = [];
        TrackerOverrides = [];
        Array.Clear(ChannelPatternLens);
        TrackerBookmarks = [];
        ChordTrack = [];
        Subtunes = [new SubtuneEntry { Name = "00 Main", StandaloneSong = StandaloneSong.Clone() }];
        _subtuneMutableArrangements.Clear();
        ActiveSubtuneIndex = 0;
        BypassTrackerEdits = false;

        PreviewAudioService.ClearSidInstruments();
        PreviewAudioService.ClearMixOptimizationOverlay();
        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        OnPropertyChanged(nameof(HasMidi));
        OnPropertyChanged(nameof(IsStandaloneMode));
        OnPropertyChanged(nameof(HasActiveSong));
        OnPropertyChanged(nameof(MidiFileName));
        MidiLoaded?.Invoke();
        TracksChanged?.Invoke();
        StrophePlanReplaced?.Invoke();
        OptionsChanged?.Invoke();
    }

    public void UpdateStandaloneSong(double? bpm = null, int? bars = null, int? tsNum = null, int? tsDen = null)
    {
        if (StandaloneSong is null) return;
        int prevBars = StandaloneSong.Bars;
        if (bpm.HasValue) StandaloneSong.Bpm = Math.Clamp(bpm.Value, 40.0, 240.0);
        if (bars.HasValue) StandaloneSong.Bars = Math.Clamp(bars.Value, 1, 256);
        if (tsNum.HasValue) StandaloneSong.TsNum = Math.Clamp(tsNum.Value, 2, 12);
        if (tsDen.HasValue) StandaloneSong.TsDen = tsDen.Value;
        if (StandaloneSong.Arrangement is { } arr && StandaloneSong.Bars > prevBars)
            AppendEmptyBarsToArrangement(arr, StandaloneSong.Bars - prevBars, StandaloneSong.BarRows);
        MidiInfo = FormatStandaloneMidiInfo(StandaloneSong);
        OptionsChanged?.Invoke();
    }

    public void SyncArrangementChannelsForNumSids(bool pruneExtraChannels = true)
    {
        int targetVoices = NumSids * 3;
        if (StandaloneSong?.Arrangement is { } standaloneArr)
            SyncArrangementChannelCount(standaloneArr, targetVoices, StandaloneSong.BarRows, pruneExtraChannels);
        if (MutableArrangement is { } midiArr)
        {
            int fallbackBarRows = midiArr.Patterns.FirstOrDefault()?.RowCount ?? 16;
            SyncArrangementChannelCount(midiArr, targetVoices, fallbackBarRows, pruneExtraChannels);
        }
    }

    private static void SyncArrangementChannelCount(
        MutableArrangementData arr,
        int targetVoices,
        int fallbackBarRows,
        bool pruneExtraChannels)
    {
        while (arr.ChannelOrders.Count < targetVoices)
        {
            var refSlots = arr.ChannelOrders.Count > 0 ? arr.ChannelOrders[0].Slots : [];
            var newSlots = new List<MutableOrderSlot>(Math.Max(1, refSlots.Count));
            if (refSlots.Count == 0)
            {
                int pid = AllocateEmptyPatternForArrangement(arr, fallbackBarRows);
                newSlots.Add(new MutableOrderSlot { PatternId = pid, RepeatCount = 1, Transpose = 0 });
            }
            else
            {
                foreach (var rs in refSlots)
                {
                    int len = rs.PatternId >= 0 && rs.PatternId < arr.Patterns.Count
                        ? Math.Clamp(arr.Patterns[rs.PatternId].RowCount, 1, Gt2Constants.MaxPatternRows)
                        : fallbackBarRows;
                    int pid = AllocateEmptyPatternForArrangement(arr, len);
                    newSlots.Add(new MutableOrderSlot { PatternId = pid, RepeatCount = rs.RepeatCount, Transpose = 0 });
                }
            }
            arr.ChannelOrders.Add(new MutableChannelOrderList { Slots = newSlots, LoopOrderIndex = 0 });
        }
        if (pruneExtraChannels)
        {
            while (arr.ChannelOrders.Count > targetVoices)
                arr.ChannelOrders.RemoveAt(arr.ChannelOrders.Count - 1);
        }
    }

    private static void AppendEmptyBarsToArrangement(MutableArrangementData arr, int extraBars, int barRows)
    {
        int pLen = Math.Clamp(barRows, 1, Gt2Constants.MaxPatternRows);
        for (int b = 0; b < extraBars; b++)
        {
            for (int ch = 0; ch < arr.ChannelOrders.Count; ch++)
            {
                int pid = AllocateEmptyPatternForArrangement(arr, pLen);
                arr.ChannelOrders[ch].Slots.Add(new MutableOrderSlot { PatternId = pid, RepeatCount = 1, Transpose = 0 });
            }
        }
    }

    private static int AllocateEmptyPatternForArrangement(MutableArrangementData arr, int patternLen)
    {
        int len = Math.Clamp(patternLen, 1, Gt2Constants.MaxPatternRows);
        if (arr.Patterns.Count < 180)
        {
            var rows = new TrackerRow[len];
            Array.Fill(rows, TrackerRow.Empty);
            int pid = arr.Patterns.Count;
            arr.Patterns.Add(MutablePatternData.FromTrackerRows(rows));
            return pid;
        }
        for (int i = 0; i < arr.Patterns.Count; i++)
        {
            if (arr.Patterns[i].RowCount == len && arr.Patterns[i].ToTrackerRows().All(r => r.Note == Gt2Constants.NoteRest && r.Inst == 0 && r.Cmd == 0 && r.Data == 0))
                return i;
        }
        return arr.Patterns.Count > 0 ? 0 : 0;
    }

    public void LoadSidFile(string sidPath)
    {
        if (string.IsNullOrWhiteSpace(sidPath) || !File.Exists(sidPath))
            throw new FileNotFoundException(Loc.Instance["SidLoadError"], sidPath);
        byte[] bytes = File.ReadAllBytes(sidPath);
        var spec = NativeDsp.InspectSidFile(sidPath, bytes)
            ?? throw new InvalidDataException(Loc.Instance["SidLoadError"]);
        ApplyLoadedSidSpec(spec);
    }

    public void ApplyLoadedSidSpec(SidFileSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        UndoHistory.Clear();
        TrackerBaselineArrangement = null;
        ActiveProjectPath = null;
        _activeProjectCreatedUtc = null;
        MissingProjectSourcePath = null;
        SourceAudioPath = null;
        ActiveAudioRefMap = null;
        ActiveAudioRefMapPath = null;
        _inputUpdateSeq++;
        SetInputPathSilent("");
        OutputPath = "";
        IsBatch = false;
        StandaloneSong = null;
        MutableArrangement = null;
        _arrangementEdited = false;
        MidiStats = null;
        TrackSummaries = [];
        TrackOverrides = [];
        StrophePlan = [];
        TrackerOverrides = [];
        Array.Clear(ChannelPatternLens);
        TrackerBookmarks = [];
        ChordTrack = [];
        _subtuneMutableArrangements.Clear();

        using (SuppressSidReductionPrompt())
            NumSidsIndex = Math.Clamp(spec.NumSids - 1, 0, 2);
        Sid1ModelIndex = spec.SidModels[0] == 1 ? 1 : 0;
        Sid2ModelIndex = spec.NumSids >= 2 && spec.SidModels[1] == 1 ? 1 : 0;
        Sid3ModelIndex = spec.NumSids >= 3 && spec.SidModels[2] == 1 ? 1 : 0;
        VideoStandardIndex = spec.Clock == 2 ? 1 : 0;

        SongTitle = string.IsNullOrWhiteSpace(spec.Title) ? Path.GetFileNameWithoutExtension(spec.Path) : spec.Title;
        Author = spec.Author;
        Copyright = spec.Released;
        Subtunes = [];
        for (int si = 0; si < Math.Max(1, spec.SubtuneCount); si++)
            Subtunes.Add(new SubtuneEntry { Name = $"{si + 1:D2} / {spec.SubtuneCount:D2}" });
        ActiveSubtuneIndex = Math.Clamp(spec.ActiveSubtune, 0, Math.Max(0, Subtunes.Count - 1));
        LoadedSidFile = spec;
        MidiInfo = FormatSidFileInfo(spec);
        BypassTrackerEdits = false;
        PreviewAudioService.ClearSidInstruments();
        PreviewAudioService.ClearMixOptimizationOverlay();

        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        OnPropertyChanged(nameof(IsStandaloneMode));
        MidiLoaded?.Invoke();
        TracksChanged?.Invoke();
        StrophePlanReplaced?.Invoke();
        OptionsChanged?.Invoke();
    }

    public void LoadSngFile(string sngPath)
    {
        var parsed = SngReader.ReadFile(sngPath);
        UndoHistory.Clear();
        TrackerBaselineArrangement = null;
        ActiveProjectPath = null;
        _activeProjectCreatedUtc = null;
        MissingProjectSourcePath = null;
        InputPath = "";
        OutputPath = "";
        IsBatch = false;
        StandaloneSong = null;
        LoadedSidFile = null;
        MutableArrangement = null;
        Subtunes = [];
        _subtuneMutableArrangements.Clear();
        ActiveSubtuneIndex = 0;
        using (SuppressSidReductionPrompt())
            NumSidsIndex = Math.Clamp(parsed.NumSids - 1, 0, 2);
        Multispeed = Math.Clamp(parsed.DetectedMultispeed, 0, 16);
        SongTitle = parsed.Title;
        Author = parsed.Author;
        Copyright = parsed.Copyright;

        static MutableArrangementData BuildArrangementFromSng(ParsedSngSong sng)
        {
            var patRo = sng.Patterns.Select(p => (IReadOnlyList<TrackerRow>)p).ToList();
            var decodedOrders = sng.ChannelOrders
                .Select(ord => (IReadOnlyList<TrackerOrderEntry>)PreviewTrackerSnapshot.DecodeOrderList(ord, patRo))
                .ToList();
            return MutableArrangementData.FromPatternsAndOrders(patRo, decodedOrders, sng.ChannelLoopOrderIndices);
        }

        int bars = Math.Max(1, (int)Math.Ceiling(parsed.TotalRows / (double)Math.Max(1, parsed.BarRows)));
        StandaloneSong = new StandaloneSongSpec
        {
            Bpm = Math.Round(parsed.EstimatedBpm),
            Bars = bars,
            TsNum = parsed.BarRows == 12 ? 3 : 4,
            TsDen = 4,
            RowsPerBeat = 4,
            ImportedSngPath = sngPath,
            Arrangement = BuildArrangementFromSng(parsed),
        };
        MutableArrangement = null;
        _arrangementEdited = false;
        MidiStats = null;
        MidiInfo = FormatImportedSngMidiInfo(StandaloneSong);
        TrackSummaries = [];
        TrackOverrides = [];
        StrophePlan = [];
        TrackerOverrides = [];
        Array.Clear(ChannelPatternLens);
        TrackerBookmarks = [];
        ChordTrack = [];
        Subtunes = [];
        _subtuneMutableArrangements.Clear();
        for (int si = 0; si < Math.Max(1, parsed.SubtuneCount); si++)
        {
            var subParsed = si == 0 ? parsed : SngReader.ReadFile(sngPath, parsed.DetectedMultispeed, si);
            int subBars = Math.Max(1, (int)Math.Ceiling(subParsed.TotalRows / (double)Math.Max(1, subParsed.BarRows)));
            Subtunes.Add(new SubtuneEntry
            {
                Name = si == 0 ? "00 Main" : $"{si:D2} Subtune {si + 1}",
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = Math.Round(subParsed.EstimatedBpm),
                    Bars = subBars,
                    TsNum = subParsed.BarRows == 12 ? 3 : 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    ImportedSngPath = sngPath,
                    ImportedSngSubtuneIndex = si,
                    Arrangement = si == 0 ? StandaloneSong.Arrangement.Clone() : BuildArrangementFromSng(subParsed),
                },
            });
        }
        ActiveSubtuneIndex = 0;
        BypassTrackerEdits = false;
        PreviewAudioService.ClearSidInstruments();
        PreviewAudioService.ClearMixOptimizationOverlay();

        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        OnPropertyChanged(nameof(HasMidi));
        OnPropertyChanged(nameof(IsStandaloneMode));
        OnPropertyChanged(nameof(HasActiveSong));
        OnPropertyChanged(nameof(MidiFileName));
        MidiLoaded?.Invoke();
        TracksChanged?.Invoke();
        StrophePlanReplaced?.Invoke();
        OptionsChanged?.Invoke();
    }

    private void LoadMidiData(string path)
    {
        bool hasMidi = !IsBatch && !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        if (hasMidi)
        {
            StandaloneSong = null;
            LoadedSidFile = null;
        }
        MutableArrangement = null;
        _arrangementEdited = false;

        MidiStats = hasMidi ? MidiFileStats.TryRead(path) : null;
        MidiInfo = MidiStats?.ToString();

        TrackSummaries = hasMidi ? SafeInspect(path) : [];
        TrackOverrides = TrackSummaries.Select(s => new TrackOverride { TrackIndex = s.TrackIndex, Enabled = true }).ToList();
        StrophePlan = [];
        TrackerOverrides = [];
        Array.Clear(ChannelPatternLens);
        TrackerBookmarks = [];
        ChordTrack = [];
        Subtunes = [new SubtuneEntry { Name = "00 Main" }];
        _subtuneMutableArrangements.Clear();
        ActiveSubtuneIndex = 0;
        BypassTrackerEdits = false;

        PreviewAudioService.ClearSidInstruments();
        PreviewAudioService.ClearMixOptimizationOverlay();

        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        OnPropertyChanged(nameof(IsStandaloneMode));
        OnPropertyChanged(nameof(HasActiveSong));
        OnPropertyChanged(nameof(MidiFileName));
        MidiLoaded?.Invoke();
        TracksChanged?.Invoke();
        if (hasMidi && AutoGenerateArrangementOnLoad && !_loadingProject)
        {
            StrophePlanReplaced?.Invoke();
            RegenerateDefaultPlanAsync(markEdited: false).FireAndForget(context: "Session");
        }
        else if (hasMidi)
        {
            StrophePlan = BuildNeutralMidiStrophePlan();
            StrophePlanReplaced?.Invoke();
        }
        else
        {
            StrophePlanReplaced?.Invoke();
        }
    }
}
