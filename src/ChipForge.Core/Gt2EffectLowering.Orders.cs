namespace ChipForge.Core;

public static partial class Gt2EffectLowering
{
    private static void LowerSubtuneOrders(
        LoweringContext ctx,
        IReadOnlyList<IReadOnlyList<byte[]>> subtuneOrders)
    {
        var maxTempoByPatRow = ComputeOrderlistMaxTempos(ctx.OrigPatterns, ctx.OutTables, subtuneOrders);
        var patVisitCache = new Dictionary<(int OrigPid, ChannelLowerState Entry), (int TargetPid, ChannelLowerState Exit)>();
        var assignedFirstVisit = new bool[ctx.OrigPatterns.Count];
        int dummyTempo = 6;

        (int TargetPid, ChannelLowerState Exit) ResolveLoweredPattern(int origPid, ChannelLowerState entryState)
        {
            var key = (origPid, entryState);
            if (patVisitCache.TryGetValue(key, out var cached))
                return cached;

            var (loweredRows, exitState) = LowerPattern(
                ctx, ctx.OrigPatterns[origPid], origPid, entryState, ref dummyTempo, maxTempoByPatRow);
            int targetPid;
            if (!assignedFirstVisit[origPid])
            {
                assignedFirstVisit[origPid] = true;
                ctx.OutPatterns[origPid] = loweredRows;
                targetPid = origPid;
            }
            else if (RowsEqual(loweredRows, ctx.OutPatterns[origPid]))
            {
                targetPid = origPid;
            }
            else
            {
                targetPid = -1;
                for (int pid = ctx.OrigPatterns.Count; pid < ctx.OutPatterns.Count; pid++)
                {
                    if (RowsEqual(loweredRows, ctx.OutPatterns[pid]))
                    {
                        targetPid = pid;
                        break;
                    }
                }
                if (targetPid < 0)
                {
                    int maxPatterns = ctx.ReserveEmptyForTripleSid
                        && !DualSid.IsPatternEmpty(loweredRows)
                        && !ctx.OutPatterns.Any(DualSid.IsPatternEmpty)
                        ? Gt2Constants.MaxPatterns - 1
                        : Gt2Constants.MaxPatterns;
                    if (ctx.OutPatterns.Count < maxPatterns)
                    {
                        targetPid = ctx.OutPatterns.Count;
                        ctx.OutPatterns.Add(loweredRows);
                    }
                    else
                    {
                        ctx.PatSplitOverflow++;
                        targetPid = origPid;
                    }
                }
            }

            var res = (targetPid, exitState);
            patVisitCache[key] = res;
            return res;
        }

        foreach (var subOrd in subtuneOrders)
        {
            for (int ch = 0; ch < subOrd.Count; ch++)
            {
                var (entries, loopIdx) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(subOrd[ch], ctx.OrigPatterns);
                if (entries.Count == 0)
                    continue;

                var state = new ChannelLowerState(ctx.DefaultInstId, false, 0);
                var newSlots = new List<MutableOrderSlot>(entries.Count);
                var firstNewSlotOfOrig = new int[entries.Count];
                var entryStateAtOrig = new ChannelLowerState[entries.Count];
                bool orderChanged = false;

                for (int eIdx = 0; eIdx < entries.Count; eIdx++)
                {
                    firstNewSlotOfOrig[eIdx] = newSlots.Count;
                    entryStateAtOrig[eIdx] = state;
                    var entry = entries[eIdx];
                    int origPid = entry.PatternId;
                    if (origPid < 0 || origPid >= ctx.OrigPatterns.Count)
                    {
                        newSlots.Add(new MutableOrderSlot
                        {
                            PatternId = origPid,
                            RepeatCount = Math.Clamp(entry.RepeatCount, 1, 16),
                            Transpose = Math.Clamp(entry.Transpose, -16, 14),
                        });
                        continue;
                    }

                    int rep = Math.Clamp(entry.RepeatCount, 1, 16);
                    var repPids = new List<int>(rep);
                    for (int rIdx = 0; rIdx < rep; rIdx++)
                    {
                        var (targetPid, exitState) = ResolveLoweredPattern(origPid, state);
                        repPids.Add(targetPid);
                        if (targetPid != origPid)
                            orderChanged = true;
                        if (exitState == state && rIdx + 1 < rep)
                        {
                            for (int rem = rIdx + 1; rem < rep; rem++)
                                repPids.Add(targetPid);
                            break;
                        }
                        state = exitState;
                    }

                    int idxR = 0;
                    while (idxR < repPids.Count)
                    {
                        int pidRun = repPids[idxR];
                        int runLen = 1;
                        while (idxR + runLen < repPids.Count && repPids[idxR + runLen] == pidRun)
                            runLen++;
                        newSlots.Add(new MutableOrderSlot
                        {
                            PatternId = pidRun,
                            RepeatCount = runLen,
                            Transpose = Math.Clamp(entry.Transpose, -16, 14),
                        });
                        idxR += runLen;
                    }
                }

                // If the channel ends with an overridden +Gxx/+Sxx clone, ensure the loop target
                // also restores the logical instrument on any leading Inst==00 note row,
                // even when the channel switched to a different instrument inside the loop.
                if (state.InstOverridden && entries.Count > 0)
                {
                    int clampedLoop = Math.Clamp(loopIdx, 0, entries.Count - 1);
                    int loopOrigPid = entries[clampedLoop].PatternId;
                    if (loopOrigPid >= 0 && loopOrigPid < ctx.OrigPatterns.Count)
                    {
                        var loopEntryState = entryStateAtOrig[clampedLoop];
                        var resetState = state.ActiveInstId == loopEntryState.ActiveInstId
                            ? state
                            : loopEntryState with { InstOverridden = true };
                        var (loopTargetPid, _) = ResolveLoweredPattern(loopOrigPid, resetState);
                        int loopNewSlotIdx = firstNewSlotOfOrig[clampedLoop];
                        if (loopNewSlotIdx >= 0 && loopNewSlotIdx < newSlots.Count
                            && newSlots[loopNewSlotIdx].PatternId != loopTargetPid)
                        {
                            var origLoopSlot = newSlots[loopNewSlotIdx];
                            if (origLoopSlot.RepeatCount <= 1)
                            {
                                newSlots[loopNewSlotIdx] = new MutableOrderSlot
                                {
                                    PatternId = loopTargetPid,
                                    RepeatCount = 1,
                                    Transpose = origLoopSlot.Transpose,
                                };
                            }
                            else
                            {
                                newSlots[loopNewSlotIdx] = new MutableOrderSlot
                                {
                                    PatternId = loopTargetPid,
                                    RepeatCount = 1,
                                    Transpose = origLoopSlot.Transpose,
                                };
                                newSlots.Insert(loopNewSlotIdx + 1, new MutableOrderSlot
                                {
                                    PatternId = origLoopSlot.PatternId,
                                    RepeatCount = origLoopSlot.RepeatCount - 1,
                                    Transpose = origLoopSlot.Transpose,
                                });
                            }
                            orderChanged = true;
                        }
                    }
                }

                if (orderChanged && subOrd is IList<byte[]> mutableSubOrd)
                {
                    int newLoop = newSlots.Count > 0 && loopIdx < firstNewSlotOfOrig.Length
                        ? Math.Clamp(firstNewSlotOfOrig[loopIdx], 0, newSlots.Count - 1)
                        : 0;
                    mutableSubOrd[ch] = PatternOptimizer.EncodeMutableOrderlistBytes(
                        new MutableChannelOrderList { Slots = newSlots, LoopOrderIndex = newLoop });
                }
            }
        }

        // Lower any unreferenced patterns defensively
        int unrefTempo = 6;
        for (int p = 0; p < ctx.OrigPatterns.Count; p++)
        {
            if (!assignedFirstVisit[p])
                (ctx.OutPatterns[p], _) = LowerPattern(ctx, ctx.OrigPatterns[p], p, new ChannelLowerState(ctx.DefaultInstId, false, 0), ref unrefTempo, maxTempoByPatRow);
        }
    }

    private static Dictionary<(int Pid, int Row), int> ComputeOrderlistMaxTempos(
        IReadOnlyList<IReadOnlyList<TrackerRow>> patterns,
        SongTables tables,
        IReadOnlyList<IReadOnlyList<byte[]>> subtuneOrders)
    {
        var maxTempo = new Dictionary<(int Pid, int Row), int>();
        foreach (var chOrders in subtuneOrders)
        {
            if (chOrders.Count == 0)
                continue;
            var decoded = new List<List<TrackerOrderEntry>>(chOrders.Count);
            int totalRows = 0;
            for (int ch = 0; ch < chOrders.Count; ch++)
            {
                var entries = PreviewTrackerSnapshot.DecodeOrderListWithLoop(chOrders[ch], patterns).Entries;
                decoded.Add(entries);
                if (entries.Count > 0 && entries[^1].EndRow > totalRows)
                    totalRows = entries[^1].EndRow;
            }
            if (totalRows <= 0)
                continue;

            var slotCursor = new int[chOrders.Count];
            var chLocalTempo = new int[chOrders.Count];
            int globalTempo = 6;
            bool funkActive = false;
            int funkL = 6, funkR = 6, funkStep = 0;

            for (int r = 0; r < totalRows; r++)
            {
                for (int ch = 0; ch < chOrders.Count; ch++)
                {
                    var entries = decoded[ch];
                    while (slotCursor[ch] < entries.Count && r >= entries[slotCursor[ch]].EndRow)
                        slotCursor[ch]++;
                    if (slotCursor[ch] >= entries.Count)
                        continue;
                    var entry = entries[slotCursor[ch]];
                    if (r < entry.StartRow || entry.PatternId < 0 || entry.PatternId >= patterns.Count)
                        continue;
                    var pat = patterns[entry.PatternId];
                    if (pat.Count == 0)
                        continue;
                    int pr = (r - entry.StartRow) % pat.Count;
                    var cell = pat[pr];
                    if (cell.Cmd == Gt2Constants.CmdSetTempo)
                    {
                        if (cell.Data < 0x80)
                        {
                            if (cell.Data >= 2)
                            {
                                globalTempo = cell.Data;
                                funkActive = false;
                                Array.Clear(chLocalTempo);
                            }
                            else if (tables.StL.Count >= 1 && tables.StR.Count >= 1 && tables.StL[0] >= 2 && tables.StR[0] >= 2)
                            {
                                funkL = tables.StL[0];
                                funkR = tables.StR[0];
                                funkActive = true;
                                funkStep = 0;
                                Array.Clear(chLocalTempo);
                            }
                        }
                        else
                        {
                            int lt = cell.Data & 0x7F;
                            if (lt >= 2)
                                chLocalTempo[ch] = lt;
                        }
                    }
                    else if (cell.Cmd == Gt2Constants.CmdFunkTempo && cell.Data > 0
                        && cell.Data <= tables.StL.Count && cell.Data <= tables.StR.Count
                        && tables.StL[cell.Data - 1] >= 2 && tables.StR[cell.Data - 1] >= 2)
                    {
                        funkL = tables.StL[cell.Data - 1];
                        funkR = tables.StR[cell.Data - 1];
                        funkActive = true;
                        funkStep = 0;
                        Array.Clear(chLocalTempo);
                    }
                }

                int globalRowTicks = funkActive ? ((funkStep++ & 1) == 0 ? funkL : funkR) : globalTempo;
                for (int ch = 0; ch < chOrders.Count; ch++)
                {
                    if (slotCursor[ch] >= decoded[ch].Count)
                        continue;
                    var entry = decoded[ch][slotCursor[ch]];
                    if (r < entry.StartRow || r >= entry.EndRow || entry.PatternId < 0 || entry.PatternId >= patterns.Count)
                        continue;
                    var pat = patterns[entry.PatternId];
                    if (pat.Count == 0)
                        continue;
                    int pr = (r - entry.StartRow) % pat.Count;
                    int eff = chLocalTempo[ch] >= 2 ? chLocalTempo[ch] : globalRowTicks;
                    if (!maxTempo.TryGetValue((entry.PatternId, pr), out int prev) || eff > prev)
                        maxTempo[(entry.PatternId, pr)] = eff;
                }
            }
        }
        return maxTempo;
    }

    private static bool RowsEqual(IReadOnlyList<TrackerRow> a, IReadOnlyList<TrackerRow> b)
    {
        if (a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Note != b[i].Note || a[i].Inst != b[i].Inst || a[i].Cmd != b[i].Cmd || a[i].Data != b[i].Data)
                return false;
        }
        return true;
    }

    private static void EmitLoweringWarnings(LoweringContext ctx, Action<string>? warn)
    {
        if (warn is null)
            return;

        int totalWtblDrops = ctx.WtblDrop0xy + ctx.WtblDrop0xyStop + ctx.WtblDropSxx + ctx.WtblDropGxx;
        if (totalWtblDrops > 0)
        {
            var parts = new List<string>(4);
            if (ctx.WtblDrop0xy > 0) parts.Add($"{ctx.WtblDrop0xy}x 0xy");
            if (ctx.WtblDrop0xyStop > 0) parts.Add($"{ctx.WtblDrop0xyStop}x 0xy-stop");
            if (ctx.WtblDropSxx > 0) parts.Add($"{ctx.WtblDropSxx}x Sxx");
            if (ctx.WtblDropGxx > 0) parts.Add($"{ctx.WtblDropGxx}x Gxx");
            warn($"  -> WARN: Gt2EffectLowering hit WTBL > {Gt2Constants.MaxTableRows} row limit; could not lower {string.Join(", ", parts)} -> dropped to CmdNone.");
        }

        int totalInstDrops = ctx.InstDropSxx + ctx.InstDropGxx;
        if (totalInstDrops > 0)
        {
            var parts = new List<string>(2);
            if (ctx.InstDropSxx > 0) parts.Add($"{ctx.InstDropSxx}x Sxx");
            if (ctx.InstDropGxx > 0) parts.Add($"{ctx.InstDropGxx}x Gxx");
            warn($"  -> WARN: Gt2EffectLowering hit Inst > {Gt2Constants.MaxInstruments} instrument limit; could not clone instrument for {string.Join(", ", parts)}.");
        }

        if (ctx.UnknownDrop > 0)
            warn($"  -> WARN: Gt2EffectLowering dropped {ctx.UnknownDrop} unsupported extended FX (>= 0x10) to CmdNone.");

        if (ctx.PatSplitOverflow > 0)
            warn($"  -> WARN: Gt2EffectLowering hit Pattern > {Gt2Constants.MaxPatterns} limit; could not split {ctx.PatSplitOverflow} shared pattern(s) across instrument boundaries.");
    }
}
