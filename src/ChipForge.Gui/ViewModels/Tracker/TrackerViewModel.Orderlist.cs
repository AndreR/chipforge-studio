using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using ChipForge.Core;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed partial class TrackerViewModel
{
    // ───────────────────────────── Order-Matrix & Pattern Navigation ─────────────────────────────

    public void JumpToOrderEntry(int channel, TrackerOrderEntry entry, bool seekPlayback = true, bool enterSinglePattern = false)
    {
        if (Snapshot is null) return;
        SelectedChannel = Math.Clamp(channel, 0, Snapshot.TotalVoices - 1);
        SelectedRow = Math.Clamp(entry.StartRow, 0, Math.Max(0, Snapshot.TotalRows - 1));
        ApplyFocusedPattern(SelectedChannel, entry);
        OrderSlotFocused?.Invoke(SelectedChannel, entry.OrderIndex);
        if (enterSinglePattern)
            ViewMode = TrackerViewMode.SinglePattern;
        UpdateCellSummary();
        if (seekPlayback)
            _preview.Seek(Snapshot.TimeForRow(SelectedRow));
        VisualsChanged?.Invoke();
    }

    public void StepFocusedPattern(int delta)
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.ChannelOrders.Count) return;
        var list = snap.ChannelOrders[SelectedChannel];
        if (list.Count == 0) return;

        var cur = snap.FindOrderEntryAtRow(SelectedChannel, FocusedPatternStartRow);
        int idx = cur is not null ? cur.OrderIndex : 0;
        int nextIdx = Math.Clamp(idx + delta, 0, list.Count - 1);
        JumpToOrderEntry(SelectedChannel, list[nextIdx], seekPlayback: true, enterSinglePattern: false);
    }

    public void LoopFocusedPattern()
    {
        if (Snapshot is not { } snap || FocusedPatternLength <= 0) return;
        double startSec = snap.TimeForRow(FocusedPatternStartRow);
        double endSec = snap.TimeForRow(Math.Min(snap.TotalRows, FocusedPatternStartRow + FocusedPatternLength));
        if (endSec <= startSec) return;
        _preview.SetLoop(startSec, endSec);
        _preview.Seek(startSec);
        if (!_preview.IsPlaying)
            _preview.PlayAsync().FireAndForget(context: "Tracker");
    }

    public void ExitSinglePatternMode() => ViewMode = TrackerViewMode.Patterns;

    private void SyncFocusedPatternFromSelection()
    {
        if (Snapshot is not { } snap) return;
        var entry = snap.FindOrderEntryAtRow(SelectedChannel, SelectedRow);
        if (entry is not null && SelectedRow >= entry.StartRow && SelectedRow < entry.EndRow)
        {
            ApplyFocusedPattern(SelectedChannel, entry);
        }
        else
        {
            FocusedPatternStartRow = Math.Max(0, (SelectedRow / snap.BarRows) * snap.BarRows);
            FocusedPatternLength = Math.Min(snap.BarRows, Math.Max(1, snap.TotalRows - FocusedPatternStartRow));
            FocusedPatternId = 0;
            FocusedPatternHeader = Loc.Format("TrackerFocusedBarHeader", snap.BarForRow(FocusedPatternStartRow), FocusedPatternLength);
        }
    }

    private void ApplyFocusedPattern(int channel, TrackerOrderEntry entry)
    {
        if (Snapshot is not { } snap) return;
        FocusedPatternStartRow = entry.StartRow;
        FocusedPatternLength = Math.Min(entry.PatternLength, Math.Max(1, snap.TotalRows - entry.StartRow));
        FocusedPatternId = entry.PatternId;

        var occ = snap.FindPatternOccurrences(entry.PatternId);
        string barPrefix = Loc.Instance["TrackerBarPrefix"];
        var bars = occ.Select(o => $"{barPrefix}{snap.BarForRow(o.Entry.StartRow)}").Distinct().Take(6).ToList();
        string barsList = bars.Count > 0 ? string.Join(", ", bars) + (occ.Count > 6 ? ", …" : "") : "";
        string tr = entry.Transpose != 0 ? $" · {Gt2Formatter.FormatTranspose(entry.Transpose)} st" : "";
        string rep = entry.RepeatCount > 1 ? $" · ×{entry.RepeatCount}" : "";
        int sharedChannels = occ.Select(o => o.Channel).Distinct().Count();
        string sharedSuffix = sharedChannels > 1 ? $" · {Loc.Format("TrackerPatternSharedFmt", sharedChannels)}" : "";
        FocusedPatternHeader = Loc.Format("TrackerFocusedPatternHeader",
            $"{entry.PatternId:X2}", channel + 1, FocusedPatternLength, rep, tr,
            snap.BarForRow(entry.StartRow), occ.Count, barsList) + sharedSuffix;
    }

    // ───────────────────────────── Order-Matrix Block Operations ─────────────────────────────

    private (int BlockStart, int BlockLen) GetCurrentBarBlockRange()
    {
        if (Snapshot is not { } snap) return (0, 16);
        int bl = Math.Max(1, snap.BarRows);
        int start = (Math.Clamp(SelectedRow, 0, Math.Max(0, snap.TotalRows - 1)) / bl) * bl;
        int len = Math.Min(bl, Math.Max(1, snap.TotalRows - start));
        return (start, len);
    }

    // ───────────────────────────── Mutable Orderlist & Pattern Lifecycle ─────────────────────────────

    private MutableArrangementData? GetActiveMutableArrangement()
        => _session.IsStandaloneMode ? _session.StandaloneSong?.Arrangement : _session.MutableArrangement;

    private void ApplyChannelPatternLengthToArrangement(int ch, int? targetLenNullable)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || Snapshot is not { } snap)
            return;
        if (ch < 0 || ch >= arr.ChannelOrders.Count || ch >= snap.ChannelRows.Length || snap.TotalRows <= 0)
            return;

        int targetLen = Math.Clamp(targetLenNullable ?? snap.BarRows, 1, Gt2Constants.MaxPatternRows);
        var cloned = arr.Clone();
        var col = snap.ChannelRows[ch];

        int oldLoopSlot = cloned.ChannelOrders[ch].LoopOrderIndex;
        int oldLoopRow = oldLoopSlot >= 0 && ch < snap.ChannelOrders.Count && oldLoopSlot < snap.ChannelOrders[ch].Count
            ? snap.ChannelOrders[ch][oldLoopSlot].StartRow
            : 0;

        var newChSlots = new List<MutableOrderSlot>();
        int newLoopSlot = 0;
        int newChTotalRows = 0;
        for (int start = 0; start < snap.TotalRows; start += targetLen)
        {
            int len = Math.Min(targetLen, snap.TotalRows - start);
            var chunk = new TrackerRow[len];
            Array.Copy(col, start, chunk, 0, len);

            int pid = -1;
            for (int p = 0; p < cloned.Patterns.Count; p++)
            {
                if (cloned.Patterns[p].RowCount != len) continue;
                var existing = cloned.Patterns[p].ToTrackerRows();
                bool match = true;
                for (int r = 0; r < len; r++)
                {
                    if (existing[r].Note != chunk[r].Note || existing[r].Inst != chunk[r].Inst
                        || existing[r].Cmd != chunk[r].Cmd || existing[r].Data != chunk[r].Data)
                    {
                        match = false;
                        break;
                    }
                }
                if (match) { pid = p; break; }
            }
            if (pid < 0)
            {
                pid = cloned.Patterns.Count;
                cloned.Patterns.Add(MutablePatternData.FromTrackerRows(chunk));
            }
            if (oldLoopRow >= start && oldLoopRow < start + len)
                newLoopSlot = newChSlots.Count;
            newChSlots.Add(new MutableOrderSlot { PatternId = pid, RepeatCount = 1, Transpose = 0 });
            newChTotalRows += len;
        }

        cloned.ChannelOrders[ch].Slots = newChSlots;
        cloned.ChannelOrders[ch].LoopOrderIndex = newChSlots.Count > 0
            ? Math.Clamp(newLoopSlot, 0, newChSlots.Count - 1)
            : 0;

        // Compact unused pattern IDs across all channels
        var usedIds = new SortedSet<int>();
        foreach (var ord in cloned.ChannelOrders)
            foreach (var sl in ord.Slots)
                if (sl.PatternId >= 0 && sl.PatternId < cloned.Patterns.Count)
                    usedIds.Add(sl.PatternId);
        var idMap = new Dictionary<int, int>(usedIds.Count);
        var compactedPats = new List<MutablePatternData>(usedIds.Count);
        foreach (int oldId in usedIds)
        {
            idMap[oldId] = compactedPats.Count;
            compactedPats.Add(cloned.Patterns[oldId]);
        }
        cloned.Patterns = compactedPats;
        foreach (var ord in cloned.ChannelOrders)
            foreach (var sl in ord.Slots)
                if (idMap.TryGetValue(sl.PatternId, out int mapped))
                    sl.PatternId = mapped;

        _session.TrackerBaselineArrangement = null;
        _pendingEditedCells.Clear();
        _session.TrackerOverrides.Clear();
        ResetBypassEditsQuietly();
        RebuildOverrideLookup();

        SetActiveMutableArrangement(cloned);
        RebuildSnapshotImmediate(cloned);
        _session.NotifyTrackerOverridesChanged();
        VisualsChanged?.Invoke();
    }

    private void SetActiveMutableArrangement(MutableArrangementData? arr)
    {
        if (_session.IsStandaloneMode)
        {
            if (_session.StandaloneSong is not null)
                _session.StandaloneSong.Arrangement = arr;
        }
        else
        {
            _session.MutableArrangement = arr;
        }
    }

    public MutableArrangementData? EnsureMutableArrangement()
    {
        if (_session.IsStandaloneMode && _session.StandaloneSong is { } standalone)
        {
            if (standalone.Arrangement is { Patterns.Count: > 0 } existing)
                return existing;
            if (Snapshot is { Patterns.Count: > 0 } snap)
            {
                standalone.Arrangement = MutableArrangementData.FromPatternsAndOrders(
                    snap.Patterns, snap.ChannelOrders, snap.ChannelLoopOrderIndices);
                ReplayPendingOverridesToArrangement(snap);
                return standalone.Arrangement;
            }
            standalone.Arrangement = MutableArrangementData.CreateDefault(
                _session.NumSids * 3, standalone.Bars, standalone.BarRows);
            return standalone.Arrangement;
        }

        if (_session.MutableArrangement is { Patterns.Count: > 0 } existingMidi)
            return existingMidi;

        if (Snapshot is { Patterns.Count: > 0 } midiSnap)
        {
            _session.MutableArrangement = MutableArrangementData.FromPatternsAndOrders(
                midiSnap.Patterns, midiSnap.ChannelOrders, midiSnap.ChannelLoopOrderIndices);
            ReplayPendingOverridesToArrangement(midiSnap);
            return _session.MutableArrangement;
        }

        return null;
    }

    private void ReplayPendingOverridesToArrangement(PreviewTrackerSnapshot snap)
    {
        if (_session.TrackerOverrides.Count == 0)
            return;
        var editedCells = _session.TrackerOverrides
            .Select(o => (o.Channel, o.Row))
            .ToList();
        _session.ApplyEditedCellsToArrangementAndSnapshot(snap, editedCells);
    }

    public (int Channel, int SlotIndex) ResolveFocusedOrderSlot()
    {
        if (Snapshot is not { } snap || snap.TotalVoices <= 0)
            return (0, 0);
        int ch = Math.Clamp(SelectedChannel, 0, snap.TotalVoices - 1);
        var entry = snap.FindOrderEntryAtRow(ch, SelectedRow);
        if (entry is null)
            return (ch, 0);
        if (SelectedRow < entry.StartRow || SelectedRow >= entry.EndRow)
            return (ch, Math.Max(0, snap.ChannelOrders[ch].Count - 1));
        return (ch, entry.OrderIndex);
    }

    public void AssignOrderSlotPattern(int ch, int slotIdx, int patternId)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var slots = arr.ChannelOrders[ch].Slots;
        if (slotIdx < 0 || slotIdx >= slots.Count) return;
        if (patternId < 0) return;
        if (patternId >= Gt2Constants.MaxPatterns)
        {
            _session.NotifyStatus(patternId == arr.Patterns.Count
                ? Loc.Format("TrackerOrdPatternLimitNew", Gt2Constants.MaxPatterns)
                : Loc.Format("TrackerOrdInvalidPatternId", patternId, Gt2Constants.MaxPatterns));
            return;
        }

        if (patternId > arr.Patterns.Count)
        {
            _session.NotifyStatus(Loc.Format("TrackerOrdPatternMissing", patternId, arr.Patterns.Count, Gt2Constants.MaxPatterns));
            return;
        }

        PushUndoState();
        if (patternId == arr.Patterns.Count)
        {
            int curPid = slots[slotIdx].PatternId;
            int len = curPid >= 0 && curPid < arr.Patterns.Count
                ? Math.Clamp(arr.Patterns[curPid].RowCount, 1, Gt2Constants.MaxPatternRows)
                : (Snapshot?.BarRows ?? 16);
            var emptyRows = new TrackerRow[len];
            Array.Fill(emptyRows, TrackerRow.Empty);
            arr.Patterns.Add(MutablePatternData.FromTrackerRows(emptyRows));
        }

        slots[slotIdx].PatternId = patternId;
        CommitArrangementStructureEdit(ch, slotIdx, "Assign Pattern");
    }

    public void InsertOrderSlot(int ch, int slotIdx, bool clonePattern = false)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        if (chOrd.Slots.Count == 0) return;
        int clampedSlot = Math.Clamp(slotIdx, 0, chOrd.Slots.Count - 1);
        int curPid = chOrd.Slots[clampedSlot].PatternId;

        PushUndoState();
        bool hitPatternCap = arr.Patterns.Count >= Gt2Constants.MaxPatterns;
        int newPid;
        if (!hitPatternCap)
        {
            if (clonePattern && curPid >= 0 && curPid < arr.Patterns.Count)
            {
                newPid = arr.Patterns.Count;
                arr.Patterns.Add(arr.Patterns[curPid].Clone());
            }
            else
            {
                int len = curPid >= 0 && curPid < arr.Patterns.Count
                    ? Math.Clamp(arr.Patterns[curPid].RowCount, 1, Gt2Constants.MaxPatternRows)
                    : (Snapshot?.BarRows ?? 16);
                var emptyRows = new TrackerRow[len];
                Array.Fill(emptyRows, TrackerRow.Empty);
                newPid = arr.Patterns.Count;
                arr.Patterns.Add(MutablePatternData.FromTrackerRows(emptyRows));
            }
        }
        else
        {
            newPid = clonePattern ? curPid : 0;
        }

        int insertAt = clampedSlot + 1;
        chOrd.Slots.Insert(insertAt, new MutableOrderSlot { PatternId = newPid, RepeatCount = 1, Transpose = 0 });
        if (chOrd.LoopOrderIndex >= insertAt)
            chOrd.LoopOrderIndex = Math.Clamp(chOrd.LoopOrderIndex + 1, 0, chOrd.Slots.Count - 1);
        CommitArrangementStructureEdit(ch, insertAt, "Insert Order Slot");
        if (hitPatternCap)
            _session.NotifyStatus(Loc.Format("TrackerOrdPatternLimitNew", Gt2Constants.MaxPatterns));
    }

    public void DuplicateOrderSlot(int ch, int slotIdx)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        if (slotIdx < 0 || slotIdx >= chOrd.Slots.Count) return;

        PushUndoState();
        int insertAt = slotIdx + 1;
        chOrd.Slots.Insert(insertAt, chOrd.Slots[slotIdx].Clone());
        if (chOrd.LoopOrderIndex >= insertAt)
            chOrd.LoopOrderIndex = Math.Clamp(chOrd.LoopOrderIndex + 1, 0, chOrd.Slots.Count - 1);
        CommitArrangementStructureEdit(ch, insertAt);
    }

    public void DeleteOrderSlot(int ch, int slotIdx)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        if (chOrd.Slots.Count <= 1 || slotIdx < 0 || slotIdx >= chOrd.Slots.Count) return;

        PushUndoState();
        chOrd.Slots.RemoveAt(slotIdx);
        if (chOrd.LoopOrderIndex > slotIdx)
            chOrd.LoopOrderIndex--;
        chOrd.LoopOrderIndex = Math.Clamp(chOrd.LoopOrderIndex, 0, chOrd.Slots.Count - 1);
        CommitArrangementStructureEdit(ch, Math.Min(slotIdx, chOrd.Slots.Count - 1));
    }

    public void MakeOrderSlotUnique(int ch, int slotIdx)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        if (slotIdx < 0 || slotIdx >= chOrd.Slots.Count) return;
        if (arr.Patterns.Count >= Gt2Constants.MaxPatterns)
        {
            _session.NotifyStatus(Loc.Format("TrackerOrdPatternLimitUnique", Gt2Constants.MaxPatterns));
            return;
        }

        int srcPid = chOrd.Slots[slotIdx].PatternId;
        if (srcPid < 0 || srcPid >= arr.Patterns.Count) return;

        PushUndoState();
        int newPid = arr.Patterns.Count;
        arr.Patterns.Add(arr.Patterns[srcPid].Clone());
        chOrd.Slots[slotIdx].PatternId = newPid;
        CommitArrangementStructureEdit(ch, slotIdx);
    }

    public void MoveOrderSlot(int ch, int slotIdx, int delta)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || delta == 0 || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        int targetIdx = slotIdx + delta;
        if (slotIdx < 0 || slotIdx >= chOrd.Slots.Count || targetIdx < 0 || targetIdx >= chOrd.Slots.Count)
            return;

        PushUndoState();
        (chOrd.Slots[slotIdx], chOrd.Slots[targetIdx]) = (chOrd.Slots[targetIdx], chOrd.Slots[slotIdx]);
        if (chOrd.LoopOrderIndex == slotIdx)
            chOrd.LoopOrderIndex = targetIdx;
        else if (chOrd.LoopOrderIndex == targetIdx)
            chOrd.LoopOrderIndex = slotIdx;
        CommitArrangementStructureEdit(ch, targetIdx);
    }

    public void SetOrderSlotRepeat(int ch, int slotIdx, int repeat)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var slots = arr.ChannelOrders[ch].Slots;
        if (slotIdx < 0 || slotIdx >= slots.Count) return;
        int clamped = Math.Clamp(repeat, 1, 16);
        if (slots[slotIdx].RepeatCount == clamped) return;

        PushUndoState();
        slots[slotIdx].RepeatCount = clamped;
        CommitArrangementStructureEdit(ch, slotIdx);
    }

    public void SetOrderSlotTranspose(int ch, int slotIdx, int transpose)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var slots = arr.ChannelOrders[ch].Slots;
        if (slotIdx < 0 || slotIdx >= slots.Count) return;
        int clamped = Math.Clamp(transpose, -16, 14);
        if (slots[slotIdx].Transpose == clamped) return;

        PushUndoState();
        slots[slotIdx].Transpose = clamped;
        CommitArrangementStructureEdit(ch, slotIdx);
    }

    public void SetChannelLoopOrderIndex(int ch, int slotIdx)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        int clamped = Math.Clamp(slotIdx, 0, Math.Max(0, chOrd.Slots.Count - 1));
        if (chOrd.LoopOrderIndex == clamped) return;

        PushUndoState();
        chOrd.LoopOrderIndex = clamped;
        CommitArrangementStructureEdit(ch, clamped);
    }

    private bool TryResolveFocusedPatternForEdit(
        out MutableArrangementData arr,
        out int patternId,
        out int orderIndex,
        out List<TrackerRow> sourceRows,
        out int localRow)
    {
        arr = null!;
        patternId = -1;
        orderIndex = 0;
        sourceRows = null!;
        localRow = 0;

        if (EnsureMutableArrangement() is not { } mutable || Snapshot is not { } snap)
            return false;
        var entry = snap.FindOrderEntryAtRow(SelectedChannel, SelectedRow);
        if (entry is not null && (SelectedRow < entry.StartRow || SelectedRow >= entry.EndRow))
            entry = null;
        int pid = entry?.PatternId ?? FocusedPatternId;
        if (pid < 0 || pid >= mutable.Patterns.Count)
            return false;

        var rows = mutable.GetPatternRows(pid);
        int len = rows.Count;
        if (len < 1)
            return false;

        arr = mutable;
        patternId = pid;
        orderIndex = entry?.OrderIndex ?? 0;
        sourceRows = rows;
        localRow = entry is not null
            ? (SelectedRow - entry.StartRow) % Math.Max(1, len)
            : Math.Clamp(SelectedRow - FocusedPatternStartRow, 0, Math.Max(0, len - 1));
        return true;
    }

    public void ResizeFocusedPattern(int newLen)
    {
        if (!TryResolveFocusedPatternForEdit(out var arr, out int pid, out int orderIndex, out _, out _))
            return;
        int clamped = Math.Clamp(newLen, 1, Gt2Constants.MaxPatternRows);
        if (arr.Patterns[pid].RowCount == clamped) return;

        PushUndoState();
        arr.ResizePattern(pid, clamped);
        CommitArrangementStructureEdit(SelectedChannel, orderIndex);
    }

    public bool ExpandCurrentPattern()
    {
        if (!TryResolveFocusedPatternForEdit(out var arr, out int pid, out int orderIndex, out var srcRows, out int localRow))
            return false;

        int oldLen = srcRows.Count;
        int newLen = oldLen * 2;
        if (newLen > Gt2Constants.MaxPatternRows)
            return false;

        var expanded = new List<TrackerRow>(newLen);
        for (int r = 0; r < oldLen; r++)
        {
            var evenRow = srcRows[r];
            var oddRow = TrackerRow.Empty;
            if (evenRow.Cmd == Gt2Constants.CmdNoteDelay && evenRow.Data >= 2 && evenRow.Note != Gt2Constants.NoteRest)
            {
                oddRow = new TrackerRow
                {
                    Note = evenRow.Note,
                    Inst = evenRow.Inst,
                    Cmd = 0,
                    Data = 0,
                };
                evenRow = TrackerRow.Empty;
            }
            expanded.Add(evenRow);
            expanded.Add(oddRow);
        }

        PushUndoState();
        arr.Patterns[pid] = MutablePatternData.FromTrackerRows(expanded);
        CommitArrangementStructureEdit(SelectedChannel, orderIndex, "Expand Pattern ×2", mappedLocalRow: localRow * 2);
        return true;
    }

    public bool ShrinkCurrentPattern()
    {
        if (!TryResolveFocusedPatternForEdit(out var arr, out int pid, out int orderIndex, out var srcRows, out int localRow))
            return false;

        int oldLen = srcRows.Count;
        if (oldLen < 8 || (oldLen % 2) != 0)
            return false;
        int newLen = oldLen / 2;

        var shrunk = new List<TrackerRow>(newLen);
        for (int k = 0; k < newLen; k++)
        {
            var evenRow = srcRows[2 * k];
            var oddRow = srcRows[2 * k + 1];
            if (evenRow.Note == Gt2Constants.NoteRest && oddRow.Note != Gt2Constants.NoteRest)
            {
                evenRow.Note = oddRow.Note;
                evenRow.Inst = oddRow.Inst;
                if (evenRow.Cmd == 0 && evenRow.Data == 0)
                {
                    evenRow.Cmd = Gt2Constants.CmdNoteDelay;
                    evenRow.Data = 0x03;
                }
            }
            shrunk.Add(evenRow);
        }

        PushUndoState();
        arr.Patterns[pid] = MutablePatternData.FromTrackerRows(shrunk);
        CommitArrangementStructureEdit(SelectedChannel, orderIndex, "Shrink Pattern ÷2", mappedLocalRow: localRow / 2);
        return true;
    }

    private void RestoreMappedLocalRow(int mappedLocalRow)
    {
        if (Snapshot is not { } updatedSnap) return;
        var newEntry = updatedSnap.FindOrderEntryAtRow(SelectedChannel, SelectedRow);
        if (newEntry is not null && newEntry.EndRow > newEntry.StartRow)
        {
            SelectedRow = Math.Clamp(newEntry.StartRow + mappedLocalRow, newEntry.StartRow, newEntry.EndRow - 1);
            SyncFocusedPatternFromSelection();
            UpdateCellSummary();
            VisualsChanged?.Invoke();
        }
    }

    public void ExecuteOrderContextAction(int ch, int slotIdx, OrderContextAction action)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        if (slotIdx < 0 || slotIdx >= chOrd.Slots.Count) return;
        var slot = chOrd.Slots[slotIdx];

        switch (action)
        {
            case OrderContextAction.NewEmpty:
                AssignOrderSlotPattern(ch, slotIdx, arr.Patterns.Count);
                break;
            case OrderContextAction.MakeUnique:
                MakeOrderSlotUnique(ch, slotIdx);
                break;
            case OrderContextAction.InsertSlot:
                InsertOrderSlot(ch, slotIdx, clonePattern: false);
                break;
            case OrderContextAction.DuplicateSlot:
                DuplicateOrderSlot(ch, slotIdx);
                break;
            case OrderContextAction.DeleteSlot:
                DeleteOrderSlot(ch, slotIdx);
                break;
            case OrderContextAction.RepeatIncrement:
                SetOrderSlotRepeat(ch, slotIdx, slot.RepeatCount + 1);
                break;
            case OrderContextAction.RepeatDecrement:
                SetOrderSlotRepeat(ch, slotIdx, slot.RepeatCount - 1);
                break;
            case OrderContextAction.TransposeIncrement:
                SetOrderSlotTranspose(ch, slotIdx, slot.Transpose + 1);
                break;
            case OrderContextAction.TransposeDecrement:
                SetOrderSlotTranspose(ch, slotIdx, slot.Transpose - 1);
                break;
            case OrderContextAction.TransposeReset:
                SetOrderSlotTranspose(ch, slotIdx, 0);
                break;
            case OrderContextAction.SetLoop:
                SetChannelLoopOrderIndex(ch, slotIdx);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, null);
        }
    }

    public async Task OptimizeAndDeduplicatePatternsAsync()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return;

        int expectedSubtune = _session.ActiveSubtuneIndex;
        bool expectedStandalone = _session.IsStandaloneMode;
        var expectedSong = _session.StandaloneSong;
        string expectedInput = _session.InputPath;

        var activeArr = GetActiveMutableArrangement();
        var prevLoopRows = new int?[snap.TotalVoices];
        for (int c = 0; c < snap.TotalVoices && c < snap.ChannelOrders.Count; c++)
        {
            int oldLoopSlot = activeArr is not null && c < activeArr.ChannelOrders.Count
                ? activeArr.ChannelOrders[c].LoopOrderIndex
                : (c < snap.ChannelLoopOrderIndices.Count ? snap.ChannelLoopOrderIndices[c] : 0);
            if (oldLoopSlot > 0 && oldLoopSlot < snap.ChannelOrders[c].Count)
                prevLoopRows[c] = snap.ChannelOrders[c][oldLoopSlot].StartRow;
        }

        var beforeArr = activeArr?.Clone()
            ?? MutableArrangementData.FromPatternsAndOrders(snap.Patterns, snap.ChannelOrders, snap.ChannelLoopOrderIndices);
        var before = _session.CaptureTrackerState() with { Arrangement = beforeArr };

        var chRowsList = snap.ChannelRows.Select(c => c.ToList()).ToList();
        var instruments = snap.Instruments.ToList();
        var tables = snap.Tables;
        int? overridePlen = _session.BuildPreviewOptions().PatternLen;
        int?[]? chPatLens = _session.SnapshotChannelPatternLens();

        var (patterns, chOrders, _, _) = await Task.Run(() =>
            PatternOptimizer.OptimizePatternsAndOrderlists(
                chRowsList, snap.TotalRows, overridePlen, instruments, tables, chPatLens));

        if (_disposed
            || !ReferenceEquals(Snapshot, snap)
            || _session.ActiveSubtuneIndex != expectedSubtune
            || _session.IsStandaloneMode != expectedStandalone
            || !ReferenceEquals(_session.StandaloneSong, expectedSong)
            || !string.Equals(_session.InputPath, expectedInput, StringComparison.Ordinal))
        {
            return;
        }

        var patRo = patterns.Select(p => (IReadOnlyList<TrackerRow>)p).ToList();
        var decodedOrders = new List<IReadOnlyList<TrackerOrderEntry>>(chOrders.Count);
        var loopIndices = new List<int>(chOrders.Count);
        for (int c = 0; c < chOrders.Count; c++)
        {
            var (entries, loopIdx) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(chOrders[c], patRo);
            if (c < prevLoopRows.Length && prevLoopRows[c] is int loopRow && entries.Count > 0)
            {
                int mapped = entries.Count - 1;
                for (int s = 0; s < entries.Count; s++)
                {
                    if ((entries[s].StartRow <= loopRow && loopRow < entries[s].EndRow) || entries[s].StartRow >= loopRow)
                    {
                        mapped = s;
                        break;
                    }
                }
                loopIdx = mapped;
            }
            decodedOrders.Add(entries);
            loopIndices.Add(loopIdx);
        }

        var optimizedArr = MutableArrangementData.FromPatternsAndOrders(patRo, decodedOrders, loopIndices);
        SetActiveMutableArrangement(optimizedArr);
        var (ch, slotIdx) = ResolveFocusedOrderSlot();
        CommitArrangementStructureEdit(ch, slotIdx, undoLabel: null);
        if (!_session.UndoHistory.IsRestoring)
        {
            var after = _session.CaptureTrackerState();
            _session.UndoHistory.Push(new DelegateUndoCommand(
                "Optimize Patterns",
                undo: () => _session.RestoreTrackerState(before),
                redo: () => _session.RestoreTrackerState(after)));
        }
    }

    private void CommitArrangementStructureEdit(int focusCh, int focusSlotIdx, string? undoLabel = "Orderlist Edit", int? mappedLocalRow = null)
    {
        var arr = GetActiveMutableArrangement();
        if (arr is null)
        {
            DiscardPendingUndo();
            return;
        }

        _session.TrackerBaselineArrangement = null;
        _pendingEditedCells.Clear();
        _session.TrackerOverrides.Clear();
        ResetBypassEditsQuietly();
        RebuildOverrideLookup();

        RebuildSnapshotImmediate(arr);
        if (Snapshot is { } snap)
        {
            if (_session.StandaloneSong is { } spec)
                spec.Bars = Math.Clamp((int)Math.Ceiling(snap.TotalRows / (double)Math.Max(1, snap.BarRows)), 1, 256);

            int ch = Math.Clamp(focusCh, 0, Math.Max(0, snap.TotalVoices - 1));
            SelectedChannel = ch;
            if (ch < snap.ChannelOrders.Count && snap.ChannelOrders[ch].Count > 0)
            {
                int slot = Math.Clamp(focusSlotIdx, 0, snap.ChannelOrders[ch].Count - 1);
                var entry = snap.ChannelOrders[ch][slot];
                SelectedRow = Math.Clamp(entry.StartRow, 0, Math.Max(0, snap.TotalRows - 1));
                ApplyFocusedPattern(ch, entry);
                OrderSlotFocused?.Invoke(ch, slot);
            }
            if (mappedLocalRow is int mapped)
                RestoreMappedLocalRow(mapped);
            else
                UpdateCellSummary();
        }

        _session.MarkDirty();
        _session.NotifyTrackerOverridesChanged();
        VisualsChanged?.Invoke();
        if (undoLabel is not null)
            CommitPendingUndo(undoLabel);
        else
            DiscardPendingUndo();
    }

    private void RebuildSnapshotImmediate(MutableArrangementData arr, TrackerRow[][]? preExpandedRows = null, int? preTotalRows = null)
    {
        var oldSnap = Snapshot;
        int numSids = oldSnap?.NumSids ?? _session.NumSids;
        int voices = numSids * 3;
        TrackerRow[][] chRows;
        int totalRows;
        if (preExpandedRows is not null && preTotalRows.HasValue)
        {
            chRows = preExpandedRows;
            totalRows = Math.Max(1, preTotalRows.Value);
        }
        else
        {
            chRows = arr.ExpandToChannelRows(voices, out totalRows);
            totalRows = Math.Max(1, totalRows);
            if (!_session.BypassTrackerEdits && _session.TrackerOverrides.Count > 0)
                TrackerCellOverride.ApplyTo(chRows, _session.TrackerOverrides);
        }

        int barRows = oldSnap?.BarRows ?? (_session.StandaloneSong?.BarRows ?? 16);
        int beatRows = oldSnap?.BeatRows ?? Math.Clamp(_session.StandaloneSong?.RowsPerBeat ?? 4, 2, 8);
        int tsNum = _session.IsStandaloneMode && _session.StandaloneSong is { } stSpecMeter ? stSpecMeter.TsNum : (oldSnap?.TsNum ?? 4);
        int tsDen = _session.IsStandaloneMode && _session.StandaloneSong is { } stSpecDen ? stSpecDen.TsDen : (oldSnap?.TsDen ?? 4);
        double secPerRow = _session.IsStandaloneMode && _session.StandaloneSong is { } stSpecBpm
            ? stSpecBpm.SecPerRow
            : (oldSnap?.SecPerRow ?? 0.125);
        var instruments = PreviewAudioService.LastSidInstruments.Count > 0
            ? PreviewAudioService.LastSidInstruments.ToList()
            : (oldSnap?.Instruments.ToList() ?? []);
        var tables = oldSnap?.Tables ?? new SongTables();
        var chipModels = oldSnap?.ChipModels ?? Enumerable.Repeat(_session.Is6581 ? SidChipModel.Mos6581 : SidChipModel.Mos8580, numSids).ToArray();

        int ms = _session.Multispeed;
        double frameHz = _session.VideoStandardIndex == 1 ? 60.0 : 50.0;
        double tickHz = frameHz * (ms == 0 ? 0.5 : Math.Max(1, ms));
        int fallbackTicks = Math.Clamp((int)Math.Round(secPerRow * tickHz), 2, 127);
        double[] rowTimes = SngReader.ComputeRowTimestamps(chRows, tables, totalRows, tickHz, fallbackTicks);
        double totalDurSec = rowTimes.Length > totalRows ? rowTimes[totalRows] : totalRows * secPerRow;
        double avgSecPerRow = totalRows > 0 && totalDurSec > 0 ? totalDurSec / totalRows : secPerRow;

        int stropheCount = oldSnap?.StropheCount ?? 1;
        int stropheStride = stropheCount > 1 ? Math.Max(1, totalRows / stropheCount) : totalRows;

        var newSnap = PreviewTrackerSnapshot.BuildFromArrangement(
            arr, chRows, totalRows, avgSecPerRow, barRows, beatRows, stropheStride, stropheCount,
            tsNum, tsDen, numSids, chipModels, instruments, tables, rowTimes);

        PreviewAudioService.SetTrackerSnapshot(newSnap);
        if (newSnap.TotalRows > 0)
            PreviewAudioService.RebuildPreviewTimelineFromSnapshot(newSnap);
        Snapshot = newSnap;
        HasSnapshot = newSnap.TotalRows > 0;
        StatsText = FormatStatsText(newSnap);
        SelectedRow = Math.Clamp(SelectedRow, 0, Math.Max(0, newSnap.TotalRows - 1));
        SelectedChannel = Math.Clamp(SelectedChannel, 0, Math.Max(0, newSnap.TotalVoices - 1));
        UpdateBudgetMetrics(newSnap);
        SyncFocusedPatternFromSelection();
        UpdateCellSummary();
    }

    // ───────────────────────────── C64 Budget, Raster & Register Metrics ─────────────────────────────

    private void UpdateBudgetMetrics(PreviewTrackerSnapshot snap)
    {
        var culture = Loc.Instance.CurrentCulture;
        int? maxRam = int.TryParse(_session.MaxRamBytesText?.Trim(), out int parsedRam) && parsedRam > 0 ? parsedRam : null;
        var m = snap.ComputeBudgetMetrics(maxRam);

        RamUsageText = $"{(m.EstimatedTotalRamBytes / 1024.0).ToString("F1", culture)} / {(m.TargetRamBytes / 1024.0).ToString("F1", culture)} KB";
        RamProgressPct = Math.Clamp(m.RamRatio * 100.0, 0.0, 100.0);
        RamStatusBrush = BrushForRatio(m.RamRatio);
        RamTooltip = Loc.Format("TrackerRamTooltip",
            m.EstimatedTotalRamBytes.ToString("N0", culture),
            m.TargetRamBytes.ToString("N0", culture),
            snap.NumSids,
            m.PlayerOverheadBytes.ToString("N0", culture),
            m.PatternCount,
            m.PackedPatternBytes.ToString("N0", culture),
            snap.TotalVoices,
            m.OrderTotalBytes.ToString("N0", culture),
            m.OrderPeakChannelBytes,
            m.ActiveInstrumentCount,
            ((m.ActiveInstrumentCount * 9) + ((m.WtRows + m.PtRows + m.FtRows + m.StRows) * 2)).ToString("N0", culture));

        PatternsBudgetText = $"{m.PatternCount}/{m.MaxPatterns} ({snap.ReusePct.ToString("F0", culture)} % Dedup)";
        PatternsStatusBrush = BrushForRatio(m.PatternRatio);
        InstBudgetText = $"{m.ActiveInstrumentCount}/{m.MaxInstruments}";
        InstStatusBrush = m.ActiveInstrumentCount > m.MaxInstruments
            ? StatusRedBrush
            : (m.ActiveInstrumentCount >= 54 ? StatusAmberBrush : StatusNeutralBrush);
        TablesBudgetText = $"WT {m.WtRows} · PT {m.PtRows} · FT {m.FtRows} · ST {m.StRows} / {m.MaxTableRows}";
        int peakTableRows = Math.Max(Math.Max(m.WtRows, m.PtRows), Math.Max(m.FtRows, m.StRows));
        TablesStatusBrush = peakTableRows >= m.MaxTableRows
            ? StatusRedBrush
            : (peakTableRows >= 220 ? StatusAmberBrush : StatusNeutralBrush);
        OrderPeakText = $"{m.OrderPeakChannelBytes}/{m.MaxOrderBytes} B";
        OrderStatusBrush = BrushForRatio(m.OrderPeakRatio);

        var r = snap.EstimateRasterTime(_session.Multispeed, _session.VideoStandardIndex == 1);
        RasterBudgetText = Loc.Format("TrackerRasterBudgetFmt", r.EstimatedLines, r.FrameLines, r.CpuPct.ToString("F0", culture));
        RasterStatusBrush = r.CpuPct switch
        {
            > 70.0 => StatusRedBrush,
            >= 40.0 => StatusAmberBrush,
            _ => StatusGreenBrush,
        };
    }

    private static IBrush BrushForRatio(double ratio) => ratio switch
    {
        > 1.0 => StatusRedBrush,     // red (over limit)
        >= 0.80 => StatusAmberBrush, // amber (warning)
        _ => StatusGreenBrush,       // emerald (healthy)
    };
}
