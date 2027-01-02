using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ChipForge.Core;

namespace ChipForge.Gui.State;

public sealed partial class ProjectSession
{
    public int MaxSubtuneCount => NumSids == 3 ? Gt2Constants.MaxSubtunes / 2 : Gt2Constants.MaxSubtunes;

    public void SwitchSubtune(int targetIndex)
    {
        if (LoadedSidFile is { } sid && File.Exists(sid.Path))
        {
            int sidClamped = Math.Clamp(targetIndex, 0, Math.Max(0, sid.SubtuneCount - 1));
            if (sidClamped == ActiveSubtuneIndex && sidClamped == sid.ActiveSubtune) return;
            bool ntscOverride = VideoStandardIndex == 1;
            byte[] bytes = File.ReadAllBytes(sid.Path);
            var updated = NativeDsp.InspectSidFile(sid.Path, bytes, subtune: sidClamped, ntscOverride: ntscOverride);
            if (updated is not null)
                ApplySidSubtuneSpec(updated, sidClamped);
            return;
        }

        if (Subtunes.Count == 0) Subtunes.Add(new SubtuneEntry { Name = "00 Main" });
        int clamped = Math.Clamp(targetIndex, 0, Subtunes.Count - 1);
        if (clamped == ActiveSubtuneIndex) return;

        // Save current state into active subtune
        SaveCurrentToActiveSubtune();
        ActiveSubtuneIndex = clamped;
        LoadActiveSubtuneFromEntry();
    }

    public void ApplySidSubtuneSpec(SidFileSpec updated, int subtuneIndex)
    {
        ArgumentNullException.ThrowIfNull(updated);
        ActiveSubtuneIndex = Math.Clamp(subtuneIndex, 0, Math.Max(0, updated.SubtuneCount - 1));
        LoadedSidFile = updated;
        MidiInfo = FormatSidFileInfo(updated);
        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        OptionsChanged?.Invoke();
    }

    public int AddNewSubtune(string? name = null)
    {
        if (Subtunes.Count == 0) Subtunes.Add(new SubtuneEntry { Name = "00 Main" });
        if (Subtunes.Count >= MaxSubtuneCount)
            return -1;
        SaveCurrentToActiveSubtune();
        int idx = Subtunes.Count;
        string label = string.IsNullOrWhiteSpace(name) ? $"{idx:D2} Subtune {idx + 1}" : $"{idx:D2} {name.Trim()}";
        double bpm = StandaloneSong?.Bpm
            ?? (MidiStats is { Bpm: > 0 } ms ? Math.Clamp(Math.Round(ms.Bpm, 1), 40.0, 240.0) : 120.0);
        int tsNum = StandaloneSong?.TsNum
            ?? (MidiStats is { TimeSigNum: > 0 } msNum ? Math.Clamp(msNum.TimeSigNum, 2, 12) : 4);
        int tsDen = StandaloneSong?.TsDen
            ?? (MidiStats is { TimeSigDen: > 0 } msDen ? msDen.TimeSigDen : 4);
        var newSpec = new StandaloneSongSpec
        {
            Bpm = bpm,
            Bars = 8,
            TsNum = tsNum,
            TsDen = tsDen,
            RowsPerBeat = StandaloneSong?.RowsPerBeat ?? 4,
        };
        newSpec.Arrangement = MutableArrangementData.CreateDefault(NumSids * 3, newSpec.Bars, newSpec.BarRows);
        Subtunes.Add(new SubtuneEntry
        {
            Name = label,
            StandaloneSong = newSpec,
        });
        SwitchSubtune(idx);
        return idx;
    }

    public bool RenameSubtune(int index, string newName)
    {
        if (index < 0 || index >= Subtunes.Count)
            return false;
        string trimmed = (newName ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(Subtunes[index].Name, trimmed, StringComparison.Ordinal))
            return false;
        Subtunes[index].Name = trimmed;
        OptionsChanged?.Invoke();
        return true;
    }

    public int CloneSubtune(int index, PreviewTrackerSnapshot? fallbackSnapshot = null)
    {
        if (Subtunes.Count == 0) Subtunes.Add(new SubtuneEntry { Name = "00 Main" });
        if (index < 0 || index >= Subtunes.Count)
            return -1;
        SaveCurrentToActiveSubtune();
        if (Subtunes.Count >= MaxSubtuneCount)
            return -1;

        var src = Subtunes[index];
        var clone = src.Clone();
        clone.Name = BuildUniqueSubtuneCopyName(src.Name);

        MutableArrangementData? cachedArr = _subtuneMutableArrangements.TryGetValue(src, out var foundArr)
            ? foundArr.Clone()
            : src.MutableArrangement?.Clone();

        bool isCloningActive = index == ActiveSubtuneIndex;
        if (clone.StandaloneSong is null)
        {
            PreviewTrackerSnapshot? effectiveSnap = isCloningActive
                ? (fallbackSnapshot is { Patterns.Count: > 0 }
                    ? fallbackSnapshot
                    : PreviewAudioService.LastTrackerSnapshot)
                : null;
            if (cachedArr is null && effectiveSnap is not { Patterns.Count: > 0 } && HasMidi)
            {
                var midiOpts = BuildPreviewOptions();
                midiOpts.StandaloneSong = null;
                midiOpts.MutableArrangement = null;
                midiOpts.TrackerOverrides = src.TrackerOverrides.Count > 0
                    ? src.TrackerOverrides.Select(o => o.Clone()).ToList()
                    : null;
                midiOpts.ChannelPatternLens = src.ChannelPatternLens?.ToArray();
                PreviewAudioService.PrewarmSidSnapshot(midiOpts);
                effectiveSnap = PreviewAudioService.LastTrackerSnapshot;
            }

            MutableArrangementData? materializedArr = cachedArr
                ?? (effectiveSnap is { Patterns.Count: > 0 }
                    ? MutableArrangementData.FromPatternsAndOrders(
                        effectiveSnap.Patterns,
                        effectiveSnap.ChannelOrders,
                        effectiveSnap.ChannelLoopOrderIndices)
                    : null);

            int rowsPerBeat = Math.Clamp(effectiveSnap?.BeatRows ?? 4, 2, 8);
            int tsNum = Math.Clamp(effectiveSnap?.TsNum ?? MidiStats?.TimeSigNum ?? 4, 2, 12);
            int tsDen = effectiveSnap?.TsDen ?? MidiStats?.TimeSigDen ?? 4;
            int barRows = Math.Max(1, effectiveSnap?.BarRows ?? (tsNum * rowsPerBeat));
            int bars;
            if (materializedArr is not null)
            {
                int totalRows = effectiveSnap?.TotalRows ?? 0;
                if (totalRows <= 0)
                    materializedArr.ExpandToChannelRows(NumSids * 3, out totalRows);
                bars = Math.Clamp((int)Math.Ceiling(Math.Max(1, totalRows) / (double)barRows), 1, 256);
            }
            else
            {
                bars = 8;
                materializedArr = MutableArrangementData.CreateDefault(NumSids * 3, bars, barRows);
            }

            double bpm = MidiStats?.Bpm > 0
                ? MidiStats.Bpm
                : (effectiveSnap is { SecPerRow: > 0 }
                    ? 60.0 / (effectiveSnap.SecPerRow * rowsPerBeat)
                    : 120.0);
            bpm = Math.Clamp(Math.Round(bpm, 1), 40.0, 240.0);

            clone.StandaloneSong = new StandaloneSongSpec
            {
                Bpm = bpm,
                Bars = bars,
                TsNum = tsNum,
                TsDen = tsDen,
                RowsPerBeat = rowsPerBeat,
                Arrangement = materializedArr,
            };
            clone.MutableArrangement = null;
        }
        else
        {
            if (clone.StandaloneSong.Arrangement is null)
            {
                if (cachedArr is not null)
                    clone.StandaloneSong.Arrangement = cachedArr.Clone();
                else if (string.IsNullOrWhiteSpace(clone.StandaloneSong.ImportedSngPath)
                         && fallbackSnapshot is { Patterns.Count: > 0 })
                    clone.StandaloneSong.Arrangement = MutableArrangementData.FromPatternsAndOrders(
                        fallbackSnapshot.Patterns,
                        fallbackSnapshot.ChannelOrders,
                        fallbackSnapshot.ChannelLoopOrderIndices);
            }
            clone.MutableArrangement = null;
        }

        int insertIndex = index + 1;
        Subtunes.Insert(insertIndex, clone);
        if (insertIndex <= ActiveSubtuneIndex)
            ActiveSubtuneIndex++;
        SwitchSubtune(insertIndex);
        return insertIndex;
    }

    public bool DeleteSubtune(int index)
    {
        if (Subtunes.Count <= 1 || index < 0 || index >= Subtunes.Count)
            return false;

        SaveCurrentToActiveSubtune();
        var removed = Subtunes[index];
        _subtuneMutableArrangements.Remove(removed);
        Subtunes.RemoveAt(index);

        if (!string.Equals(Path.GetExtension((InputPath ?? "").Trim()), ".sng", StringComparison.OrdinalIgnoreCase)
            && Subtunes.All(s => s.StandaloneSong is not null))
        {
            _suppressInputPathUpdate = true;
            try
            {
                InputPath = "";
            }
            finally
            {
                _suppressInputPathUpdate = false;
            }
            IsBatch = false;
            MidiStats = null;
            MidiInfo = null;
            TrackSummaries = [];
            TrackOverrides = [];
            StrophePlan = [];
            OnPropertyChanged(nameof(HasMidi));
            OnPropertyChanged(nameof(IsStandaloneMode));
            OnPropertyChanged(nameof(HasActiveSong));
            OnPropertyChanged(nameof(MidiFileName));
            TracksChanged?.Invoke();
            StrophePlanReplaced?.Invoke();
        }

        ActiveSubtuneIndex = ActiveSubtuneIndex >= Subtunes.Count
            ? Subtunes.Count - 1
            : (index < ActiveSubtuneIndex ? ActiveSubtuneIndex - 1 : ActiveSubtuneIndex);
        ActiveSubtuneIndex = Math.Clamp(ActiveSubtuneIndex, 0, Subtunes.Count - 1);
        LoadActiveSubtuneFromEntry();
        return true;
    }

    public bool MoveSubtune(int index, int delta)
    {
        if (delta == 0 || index < 0 || index >= Subtunes.Count)
            return false;
        int targetIndex = index + delta;
        if (targetIndex < 0 || targetIndex >= Subtunes.Count)
            return false;

        SaveCurrentToActiveSubtune();
        var activeEntry = ActiveSubtuneIndex >= 0 && ActiveSubtuneIndex < Subtunes.Count
            ? Subtunes[ActiveSubtuneIndex]
            : null;

        var moved = Subtunes[index];
        Subtunes.RemoveAt(index);
        Subtunes.Insert(targetIndex, moved);

        if (activeEntry is not null)
        {
            int newActive = Subtunes.IndexOf(activeEntry);
            if (newActive >= 0 && newActive != ActiveSubtuneIndex)
            {
                ActiveSubtuneIndex = newActive;
                OnPropertyChanged(nameof(ActiveSubtuneIndex));
            }
        }
        OptionsChanged?.Invoke();
        return true;
    }

    public SubtuneListUndoSnapshot CaptureSubtuneListState()
    {
        SaveCurrentToActiveSubtune();
        var arrMap = new Dictionary<int, MutableArrangementData>();
        for (int i = 0; i < Subtunes.Count; i++)
        {
            if (_subtuneMutableArrangements.TryGetValue(Subtunes[i], out var arr))
                arrMap[i] = arr.Clone();
        }
        return new SubtuneListUndoSnapshot(
            Subtunes: Subtunes.Select(s => s.Clone()).ToList(),
            ActiveSubtuneIndex: ActiveSubtuneIndex,
            StandaloneSong: StandaloneSong?.Clone(),
            MutableArrangement: MutableArrangement?.Clone(),
            TrackerOverrides: TrackerOverrides.Select(o => o.Clone()).ToList(),
            Bookmarks: TrackerBookmarks.Select(b => b.Clone()).ToList(),
            ChordTrack: ChordTrack.Select(c => c.Clone()).ToList(),
            ChannelPatternLens: ChannelPatternLens.ToArray(),
            BypassTrackerEdits: BypassTrackerEdits,
            SubtuneMutableArrangements: arrMap,
            InputPath: InputPath ?? "",
            IsBatch: IsBatch,
            MidiStats: MidiStats,
            MidiInfo: MidiInfo,
            TrackSummaries: TrackSummaries.ToArray(),
            TrackOverrides: TrackOverrides.Select(o => o.Clone()).ToList(),
            StrophePlan: CloneStrophePlan(StrophePlan));
    }

    public void RestoreSubtuneListState(SubtuneListUndoSnapshot state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _suppressInputPathUpdate = true;
        try
        {
            InputPath = state.InputPath ?? "";
        }
        finally
        {
            _suppressInputPathUpdate = false;
        }
        IsBatch = state.IsBatch;
        MidiStats = state.MidiStats;
        MidiInfo = state.MidiInfo;
        TrackSummaries = state.TrackSummaries is not null ? state.TrackSummaries.ToList() : [];
        TrackOverrides = state.TrackOverrides is not null ? state.TrackOverrides.Select(o => o.Clone()).ToList() : [];
        StrophePlan = state.StrophePlan is not null ? CloneStrophePlan(state.StrophePlan) : [];

        Subtunes = state.Subtunes.Count > 0
            ? state.Subtunes.Select(s => s.Clone()).ToList()
            : [new SubtuneEntry { Name = "00 Main" }];
        _subtuneMutableArrangements.Clear();
        foreach (var (idx, arr) in state.SubtuneMutableArrangements)
        {
            if (idx >= 0 && idx < Subtunes.Count && arr is not null)
            {
                Subtunes[idx].MutableArrangement = arr.Clone();
                _subtuneMutableArrangements.AddOrUpdate(Subtunes[idx], arr.Clone());
            }
        }

        ActiveSubtuneIndex = Math.Clamp(state.ActiveSubtuneIndex, 0, Subtunes.Count - 1);
        TrackerBaselineArrangement = null;
        StandaloneSong = state.StandaloneSong?.Clone();
        MutableArrangement = state.MutableArrangement?.Clone();
        if (MutableArrangement is not null)
        {
            Subtunes[ActiveSubtuneIndex].MutableArrangement = MutableArrangement.Clone();
            _subtuneMutableArrangements.AddOrUpdate(Subtunes[ActiveSubtuneIndex], MutableArrangement.Clone());
        }
        TrackerOverrides = state.TrackerOverrides.Select(o => o.Clone()).ToList();
        TrackerBookmarks = state.Bookmarks.Select(b => b.Clone()).ToList();
        ChordTrack = state.ChordTrack.Select(c => c.Clone()).ToList();
        Array.Clear(ChannelPatternLens);
        if (state.ChannelPatternLens is { Length: > 0 } lens)
            Array.Copy(lens, ChannelPatternLens, Math.Min(lens.Length, ChannelPatternLens.Length));
        BypassTrackerEdits = state.BypassTrackerEdits;
        SaveCurrentToActiveSubtune();
        OnPropertyChanged(nameof(HasMidi));
        OnPropertyChanged(nameof(MidiFileName));
        TracksChanged?.Invoke();
        StrophePlanReplaced?.Invoke();
        NotifyActiveSubtunePropertiesChanged();
        OptionsChanged?.Invoke();
    }

    private void LoadActiveSubtuneFromEntry()
    {
        TrackerBaselineArrangement = null;
        var next = Subtunes[ActiveSubtuneIndex];
        StandaloneSong = next.StandaloneSong?.Clone();
        MutableArrangement = _subtuneMutableArrangements.TryGetValue(next, out var cachedArr)
            ? cachedArr.Clone()
            : next.MutableArrangement?.Clone();
        if (MutableArrangement is not null && cachedArr is null)
            _subtuneMutableArrangements.AddOrUpdate(next, MutableArrangement.Clone());
        TrackerOverrides = next.TrackerOverrides.Select(o => o.Clone()).ToList();
        TrackerBookmarks = next.Bookmarks.Select(b => b.Clone()).ToList();
        ChordTrack = next.Chords.Select(c => c.Clone()).ToList();
        Array.Clear(ChannelPatternLens);
        if (next.ChannelPatternLens is { Length: > 0 } nextLens)
            Array.Copy(nextLens, ChannelPatternLens, Math.Min(nextLens.Length, ChannelPatternLens.Length));
        BypassTrackerEdits = false;
        NotifyActiveSubtunePropertiesChanged();
        OptionsChanged?.Invoke();
    }

    private void NotifyActiveSubtunePropertiesChanged()
    {
        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        OnPropertyChanged(nameof(HasMidi));
        OnPropertyChanged(nameof(IsStandaloneMode));
        OnPropertyChanged(nameof(HasActiveSong));
        OnPropertyChanged(nameof(MidiFileName));
    }

    private string BuildUniqueSubtuneCopyName(string sourceName)
    {
        const string copySuffix = " (Copy)";
        string baseName = string.IsNullOrWhiteSpace(sourceName) ? "Subtune" : sourceName.Trim();
        string stem = baseName.EndsWith(copySuffix, StringComparison.OrdinalIgnoreCase)
            ? baseName[..^copySuffix.Length].TrimEnd()
            : baseName;
        string candidate = $"{stem}{copySuffix}";
        if (!Subtunes.Any(s => string.Equals(s.Name, candidate, StringComparison.OrdinalIgnoreCase)))
            return candidate;

        int n = 2;
        while (Subtunes.Any(s => string.Equals(s.Name, $"{stem} (Copy {n})", StringComparison.OrdinalIgnoreCase)))
            n++;
        return $"{stem} (Copy {n})";
    }

    public void SaveCurrentToActiveSubtune()
    {
        if (ActiveSubtuneIndex < 0 || ActiveSubtuneIndex >= Subtunes.Count) return;
        var cur = Subtunes[ActiveSubtuneIndex];
        cur.StandaloneSong = StandaloneSong?.Clone();
        cur.MutableArrangement = MutableArrangement?.Clone();
        if (MutableArrangement is not null)
            _subtuneMutableArrangements.AddOrUpdate(cur, MutableArrangement.Clone());
        else
            _subtuneMutableArrangements.Remove(cur);
        cur.TrackerOverrides = TrackerOverrides.Select(o => o.Clone()).ToList();
        cur.Bookmarks = TrackerBookmarks.Select(b => b.Clone()).ToList();
        cur.Chords = ChordTrack.Select(c => c.Clone()).ToList();
        cur.ChannelPatternLens = SnapshotChannelPatternLens();
    }

    // ───────────────────────────── Strophe Plan Operations ─────────────────────────────

    public static List<StrophePlanEntry> CloneStrophePlan(IReadOnlyList<StrophePlanEntry> source) =>
        source.Select(s => s.Clone()).ToList();

    public static bool StrophePlansEqual(IReadOnlyList<StrophePlanEntry>? a, IReadOnlyList<StrophePlanEntry>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!StrophePlanEntryEquals(a[i], b[i]))
                return false;
        }
        return true;
    }

    private static bool StrophePlanEntryEquals(StrophePlanEntry a, StrophePlanEntry b) =>
        a.StropheIndex == b.StropheIndex
        && a.LeadProgramOverride == b.LeadProgramOverride
        && a.LeadSidInstrumentId == b.LeadSidInstrumentId
        && a.LeadOctaveShift == b.LeadOctaveShift
        && a.LeadDynamicsScale.Equals(b.LeadDynamicsScale)
        && a.LeadMuted == b.LeadMuted
        && a.LeadOrnamentLevel == b.LeadOrnamentLevel
        && a.LeadStereoPan == b.LeadStereoPan
        && BarOverrideListsEqual(a.LeadBarOverrides, b.LeadBarOverrides)
        && AccompanimentSlotListsEqual(a.AccompanimentSlots, b.AccompanimentSlots);

    private static bool AccompanimentSlotListsEqual(IReadOnlyList<StropheAccompanimentSlot> a, IReadOnlyList<StropheAccompanimentSlot> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (!string.Equals(x.RoleId, y.RoleId, StringComparison.Ordinal)
                || x.SourceTrackIndex != y.SourceTrackIndex
                || x.ProgramOverride != y.ProgramOverride
                || x.SidInstrumentId != y.SidInstrumentId
                || x.OctaveShift != y.OctaveShift
                || !x.DynamicsScale.Equals(y.DynamicsScale)
                || !x.ActivityScale.Equals(y.ActivityScale)
                || x.OrnamentLevel != y.OrnamentLevel
                || x.StereoPan != y.StereoPan
                || x.Muted != y.Muted
                || !BarOverrideListsEqual(x.BarOverrides, y.BarOverrides))
                return false;
        }
        return true;
    }

    private static bool BarOverrideListsEqual(IReadOnlyList<BarOverride>? a, IReadOnlyList<BarOverride>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.StartBar != y.StartBar
                || x.EndBar != y.EndBar
                || x.Muted != y.Muted
                || x.SidInstrumentId != y.SidInstrumentId
                || x.OctaveShift != y.OctaveShift
                || Nullable.Compare(x.DynamicsScale, y.DynamicsScale) != 0
                || Nullable.Compare(x.ActivityScale, y.ActivityScale) != 0
                || x.OrnamentLevel != y.OrnamentLevel
                || x.StereoPan != y.StereoPan)
                return false;
        }
        return true;
    }

    public void RestoreStrophePlan(
        IReadOnlyList<StrophePlanEntry> plan,
        bool markEdited = true,
        int? strophesIndex = null)
    {
        StrophePlan = CloneStrophePlan(plan);
        _arrangementEdited = markEdited;
        if (strophesIndex is int idx)
            StrophesIndex = idx;
        StrophePlanReplaced?.Invoke();
        OptionsChanged?.Invoke();
    }

    public List<StrophePlanEntry> BuildNeutralMidiStrophePlan()
    {
        var enabled = TrackSummaries
            .Where(s => TrackOverrides.FirstOrDefault(o => o.TrackIndex == s.TrackIndex)?.Enabled ?? true)
            .ToList();
        if (enabled.Count == 0)
            return [];

        var mel = enabled.Where(s => !s.IsPercussion && TrackOverrides.FirstOrDefault(o => o.TrackIndex == s.TrackIndex)?.Role != TrackRoleOverride.Percussion).ToList();
        // Match MedievalTheory.ExpandShortPieceStrophes: compute maxNotes strictly over melodic tracks (excluding percussion)
        // so ProjectSession and ExpandShortPieceStrophes never disagree on leadTrk and silently drop a track.
        int maxMelNotes = mel.Count > 0 ? mel.Max(s => s.NoteCount) : 0;
        int? leadTrk = mel.Count > 0
            ? mel.MaxBy(s =>
            {
                var ov = TrackOverrides.FirstOrDefault(o => o.TrackIndex == s.TrackIndex);
                return (ov?.Role == TrackRoleOverride.Lead ? 100.0 : 0.0)
                    + s.AvgPitch
                    + (s.NoteCount >= 0.4 * maxMelNotes ? 12.0 : -24.0);
            })?.TrackIndex
            : null;

        var slots = new List<StropheAccompanimentSlot>();
        foreach (var s in enabled)
        {
            if (s.TrackIndex == leadTrk)
                continue;
            var ov = TrackOverrides.FirstOrDefault(o => o.TrackIndex == s.TrackIndex);
            bool isPerc = s.IsPercussion || ov?.Role == TrackRoleOverride.Percussion;
            string roleId = isPerc ? "percussion" : (ov?.Role == TrackRoleOverride.Bass ? "bass" : "discantus");
            slots.Add(new StropheAccompanimentSlot
            {
                RoleId = roleId,
                SourceTrackIndex = s.TrackIndex,
                ProgramOverride = ov?.ProgramOverride,
                DynamicsScale = 1.0,
                Muted = false,
            });
        }

        return
        [
            new StrophePlanEntry
            {
                StropheIndex = 1,
                LeadOrnamentLevel = 0,
                AccompanimentSlots = slots,
            },
        ];
    }

    private static List<MidiTrackSummary> SafeInspect(string path)
    {
        try
        {
            return PreviewAudioService.InspectTracks(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"[Session] SafeInspect failed for '{path}': {ex.Message}");
            return [];
        }
    }

    /// <summary>(Re)builds the automatic strophe plan in the background.</summary>
    public async Task RegenerateDefaultPlanAsync(bool markEdited)
    {
        if (!HasMidi)
            return;
        int req = ++_planRequestId;
        IsPlanBusy = true;
        try
        {
            var opts = BuildPreviewOptions(includePlan: false);
            var plan = await Task.Run(() =>
            {
                try { return PreviewAudioService.BuildDefaultStrophePlan(opts); }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Session] BuildDefaultStrophePlan failed: {ex.Message}");
                    return new List<StrophePlanEntry>();
                }
            });
            if (req != _planRequestId)
                return;
            StrophePlan = plan;
            _arrangementEdited = markEdited;
            StrophePlanReplaced?.Invoke();
        }
        finally
        {
            if (req == _planRequestId)
                IsPlanBusy = false;
        }
    }

    public bool IsArrangementEdited => _arrangementEdited;

    /// <summary>Marks the strophe plan as user-edited (it will be passed to the converter).</summary>
    public void MarkArrangementEdited()
    {
        _arrangementEdited = true;
        OptionsChanged?.Invoke();
    }

    public void NotifyTracksChanged()
    {
        TracksChanged?.Invoke();
        OptionsChanged?.Invoke();
    }

    public bool HasCustomTrackOverrides =>
        TrackOverrides.Any(o => !o.Enabled
            || o.ProgramOverride.HasValue
            || o.Role != TrackRoleOverride.Auto
            || !string.IsNullOrWhiteSpace(o.SidFontEntryId)
            || !string.IsNullOrWhiteSpace(o.SidFontTierKind));
}
