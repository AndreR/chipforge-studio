using System;
using System.Collections.Generic;
using System.Linq;
using ChipForge.Core;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed partial class SynthViewModel
{
    private sealed record SynthUndoState(
        ProjectInstrumentsData Instruments,
        List<StrophePlanEntry> StrophePlan,
        bool ArrangementEdited,
        List<TrackerCellOverride> Overrides,
        MutableArrangementData? ActiveArrangement,
        int? SelectedId,
        ProjectMixOptimizationLayer? MixOptimization);

    private static ProjectMixOptimizationLayer? CloneMixOptimizationLayer(ProjectMixOptimizationLayer? layer)
    {
        if (layer is null) return null;
        return layer.Report?.ComboSuggestions is { } suggs
            ? layer with { Report = layer.Report with { ComboSuggestions = suggs.ToList() } }
            : layer;
    }

    private MutableArrangementData? GetActiveArrangement() =>
        _session.IsStandaloneMode ? _session.StandaloneSong?.Arrangement : _session.MutableArrangement;

    private static bool ArrangementsEqual(MutableArrangementData? a, MutableArrangementData? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.Patterns.Count != b.Patterns.Count || a.ChannelOrders.Count != b.ChannelOrders.Count)
            return false;
        for (int i = 0; i < a.Patterns.Count; i++)
        {
            if (a.Patterns[i].RowCount != b.Patterns[i].RowCount
                || !a.Patterns[i].RowBytes.AsSpan().SequenceEqual(b.Patterns[i].RowBytes))
            {
                return false;
            }
        }
        for (int ch = 0; ch < a.ChannelOrders.Count; ch++)
        {
            var oa = a.ChannelOrders[ch];
            var ob = b.ChannelOrders[ch];
            if (oa.LoopOrderIndex != ob.LoopOrderIndex || oa.Slots.Count != ob.Slots.Count)
                return false;
            for (int s = 0; s < oa.Slots.Count; s++)
            {
                if (oa.Slots[s].PatternId != ob.Slots[s].PatternId
                    || oa.Slots[s].RepeatCount != ob.Slots[s].RepeatCount
                    || oa.Slots[s].Transpose != ob.Slots[s].Transpose)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private void SyncTrackerSnapshotFromArrangement(PreviewTrackerSnapshot prevSnap, MutableArrangementData arr)
    {
        int voices = Math.Max(1, prevSnap.NumSids) * 3;
        var chRows = arr.ExpandToChannelRows(voices, out int totalRows);
        if (!_session.BypassTrackerEdits && _session.TrackerOverrides.Count > 0)
            TrackerCellOverride.ApplyTo(chRows, _session.TrackerOverrides);
        var insts = PreviewAudioService.LastSidInstruments.Count > 0
            ? PreviewAudioService.LastSidInstruments.Select(i => i.Clone()).ToList()
            : prevSnap.Instruments.Select(i => i.Clone()).ToList();
        var updatedSnap = PreviewTrackerSnapshot.BuildFromArrangement(
            arr,
            chRows,
            totalRows,
            prevSnap.SecPerRow,
            prevSnap.BarRows,
            prevSnap.BeatRows,
            prevSnap.StropheStrideRows,
            prevSnap.StropheCount,
            prevSnap.TsNum,
            prevSnap.TsDen,
            prevSnap.NumSids,
            prevSnap.ChipModels,
            insts,
            prevSnap.Tables,
            prevSnap.RowTimesSec);
        PreviewAudioService.SetTrackerSnapshot(updatedSnap);
    }

    private SynthUndoState CaptureSynthUndoState() => new(
        Instruments: PreviewAudioService.ExportProjectInstruments(),
        StrophePlan: ProjectSession.CloneStrophePlan(_session.StrophePlan),
        ArrangementEdited: _session.IsArrangementEdited,
        Overrides: _session.TrackerOverrides.Select(o => o.Clone()).ToList(),
        ActiveArrangement: GetActiveArrangement()?.Clone(),
        SelectedId: Selected?.Id,
        MixOptimization: CloneMixOptimizationLayer(PreviewAudioService.GetActiveMixOptimizationLayer()));

    private void RestoreSynthUndoState(SynthUndoState state)
    {
        _restoringUndo = true;
        try
        {
            PreviewAudioService.RestoreProjectInstruments(state.Instruments);
            PreviewAudioService.SetActiveMixOptimizationLayer(CloneMixOptimizationLayer(state.MixOptimization));

            if (!ProjectSession.StrophePlansEqual(_session.StrophePlan, state.StrophePlan)
                || _session.IsArrangementEdited != state.ArrangementEdited)
            {
                _session.RestoreStrophePlan(state.StrophePlan, state.ArrangementEdited);
            }
            bool overridesChanged = !TrackerOverridesEqual(_session.TrackerOverrides, state.Overrides);
            if (overridesChanged)
            {
                _session.RestoreTrackerOverridesOnly(state.Overrides);
            }
            if (!ArrangementsEqual(GetActiveArrangement(), state.ActiveArrangement))
            {
                var restoredArr = state.ActiveArrangement?.Clone();
                if (_session.IsStandaloneMode && _session.StandaloneSong is not null)
                    _session.StandaloneSong.Arrangement = restoredArr;
                else if (!_session.IsStandaloneMode)
                    _session.MutableArrangement = restoredArr;
                _session.SaveCurrentToActiveSubtune();
                if (restoredArr is { Patterns.Count: > 0 } && PreviewAudioService.LastTrackerSnapshot is { } prevSnap)
                    SyncTrackerSnapshotFromArrangement(prevSnap, restoredArr);
                else if (restoredArr is null && _session.HasMidi && !_session.IsStandaloneMode && !_preview.IsPlaying)
                    PreviewAudioService.PrewarmSidSnapshot(_session.BuildPreviewOptions(includePlan: true));
                _session.NotifyTrackerOverridesChanged();
            }
            else if (overridesChanged && GetActiveArrangement() is { Patterns.Count: > 0 } curArr && PreviewAudioService.LastTrackerSnapshot is { } prevSnap2)
            {
                SyncTrackerSnapshotFromArrangement(prevSnap2, curArr);
            }

            RefreshInstruments();
            RebuildStRows();
            if (state.SelectedId is { } sid)
                Select(sid);
            _preview.NotifySidInstrumentsRefreshed();
            _session.MarkDirty();
        }
        finally
        {
            _restoringUndo = false;
        }
    }

    private void PushSynthUndo(string label, SynthUndoState before, SynthUndoState after)
    {
        if (_suppressUndoPush || _restoringUndo || _session.UndoHistory.IsRestoring)
            return;
        _session.UndoHistory.Push(new DelegateUndoCommand(
            label,
            undo: () => RestoreSynthUndoState(before),
            redo: () => RestoreSynthUndoState(after)));
    }

    private void PushSynthCoalesced(string propKey, string label, SynthUndoState before, SynthUndoState after)
    {
        if (_suppressUndoPush || _restoringUndo || _session.UndoHistory.IsRestoring || Current is null)
            return;
        _session.UndoHistory.PushCoalesced(
            $"synth:{Current.Id}:{propKey}",
            label,
            undo: () => RestoreSynthUndoState(before),
            redo: () => RestoreSynthUndoState(after));
    }

    private void PushTableUndo(string? coalesceKey, string label, SynthUndoState before, SynthUndoState after)
    {
        if (coalesceKey is not null && Current is not null)
            PushSynthCoalesced(coalesceKey, label, before, after);
        else
            PushSynthUndo(label, before, after);
    }

    private static bool TrackerOverridesEqual(IReadOnlyList<TrackerCellOverride> a, IReadOnlyList<TrackerCellOverride> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var oa = a[i];
            var ob = b[i];
            if (oa.Channel != ob.Channel
                || oa.Row != ob.Row
                || oa.Note != ob.Note
                || oa.Inst != ob.Inst
                || oa.Cmd != ob.Cmd
                || oa.Data != ob.Data)
            {
                return false;
            }
        }
        return true;
    }

    private static bool RowsEqual(IReadOnlyList<SidFontWtRow>? a, IReadOnlyList<SidFontWtRow>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }
}
