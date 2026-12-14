using System;
using System.Collections.Generic;
using ChipForge.Core;

namespace ChipForge.Gui.State;

public interface IUndoableCommand
{
    string Label { get; }
    void Undo();
    void Redo();
}

public sealed class DelegateUndoCommand(string label, Action undo, Action redo) : IUndoableCommand
{
    private readonly Action _undo = undo ?? throw new ArgumentNullException(nameof(undo));
    private readonly Action _redo = redo ?? throw new ArgumentNullException(nameof(redo));

    public string Label { get; } = label;

    public void Undo() => _undo();
    public void Redo() => _redo();
}

internal sealed class CoalescingUndoCommand(
    string coalesceKey,
    string label,
    Action undo,
    Action redo,
    DateTime updatedUtc) : IUndoableCommand
{
    private readonly Action _undo = undo ?? throw new ArgumentNullException(nameof(undo));
    private Action _redo = redo ?? throw new ArgumentNullException(nameof(redo));

    public string CoalesceKey { get; } = coalesceKey;
    public string Label { get; private set; } = label;
    public DateTime UpdatedUtc { get; private set; } = updatedUtc;

    public void Update(string label, Action redo, DateTime updatedUtc)
    {
        Label = label;
        _redo = redo ?? throw new ArgumentNullException(nameof(redo));
        UpdatedUtc = updatedUtc;
    }

    public void Undo() => _undo();
    public void Redo() => _redo();
}

public sealed record TrackerStateSnapshot(
    int SubtuneIndex,
    List<TrackerCellOverride> Overrides,
    MutableArrangementData? Arrangement,
    StandaloneSongSpec? StandaloneSong,
    List<TrackerBookmark> Bookmarks,
    List<ChordTrackEntry> Chords,
    int?[] ChannelPatternLens,
    int SelectedRow,
    int SelectedChannel,
    ProjectInstrumentsData? Instruments = null);

public sealed record SubtuneListUndoSnapshot(
    List<SubtuneEntry> Subtunes,
    int ActiveSubtuneIndex,
    StandaloneSongSpec? StandaloneSong,
    MutableArrangementData? MutableArrangement,
    List<TrackerCellOverride> TrackerOverrides,
    List<TrackerBookmark> Bookmarks,
    List<ChordTrackEntry> ChordTrack,
    int?[] ChannelPatternLens,
    bool BypassTrackerEdits,
    Dictionary<int, MutableArrangementData> SubtuneMutableArrangements,
    string InputPath = "",
    bool IsBatch = false,
    MidiFileStats? MidiStats = null,
    string? MidiInfo = null,
    IReadOnlyList<MidiTrackSummary>? TrackSummaries = null,
    List<TrackOverride>? TrackOverrides = null,
    List<StrophePlanEntry>? StrophePlan = null);

/// <summary>
/// Unified studio-wide Undo/Redo history stack (max 100 entries) shared across all workspaces.
/// </summary>
public sealed class UndoHistoryService
{
    public const int MaxEntries = 100;

    private readonly List<IUndoableCommand> _undo = new();
    private readonly List<IUndoableCommand> _redo = new();

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string? UndoLabel => _undo.Count > 0 ? _undo[^1].Label : null;
    public string? RedoLabel => _redo.Count > 0 ? _redo[^1].Label : null;
    public bool IsRestoring { get; private set; }

    public event Action? HistoryChanged;

    public void Push(IUndoableCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (IsRestoring)
            return;

        _redo.Clear();
        _undo.Add(command);
        if (_undo.Count > MaxEntries)
            _undo.RemoveAt(0);
        HistoryChanged?.Invoke();
    }

    public void PushCoalesced(string coalesceKey, string label, Action undo, Action redo, int windowMs = 450)
    {
        ArgumentException.ThrowIfNullOrEmpty(coalesceKey);
        ArgumentNullException.ThrowIfNull(undo);
        ArgumentNullException.ThrowIfNull(redo);
        if (IsRestoring)
            return;

        DateTime now = DateTime.UtcNow;
        if (_undo.Count > 0
            && _undo[^1] is CoalescingUndoCommand last
            && string.Equals(last.CoalesceKey, coalesceKey, StringComparison.Ordinal)
            && (now - last.UpdatedUtc).TotalMilliseconds <= windowMs)
        {
            last.Update(label, redo, now);
            _redo.Clear();
            HistoryChanged?.Invoke();
            return;
        }

        Push(new CoalescingUndoCommand(coalesceKey, label, undo, redo, now));
    }

    public bool Undo()
    {
        if (IsRestoring || _undo.Count == 0)
            return false;

        var cmd = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Add(cmd);
        IsRestoring = true;
        try
        {
            cmd.Undo();
        }
        finally
        {
            IsRestoring = false;
        }
        HistoryChanged?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (IsRestoring || _redo.Count == 0)
            return false;

        var cmd = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _undo.Add(cmd);
        IsRestoring = true;
        try
        {
            cmd.Redo();
        }
        finally
        {
            IsRestoring = false;
        }
        HistoryChanged?.Invoke();
        return true;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
        HistoryChanged?.Invoke();
    }
}
