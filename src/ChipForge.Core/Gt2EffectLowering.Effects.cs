namespace ChipForge.Core;

public static partial class Gt2EffectLowering
{
    private static (List<TrackerRow> LoweredRows, ChannelLowerState ExitState) LowerPattern(
        LoweringContext ctx,
        IReadOnlyList<TrackerRow> srcPat,
        int origPid,
        ChannelLowerState entryState,
        ref int curTempoTicks,
        IReadOnlyDictionary<(int Pid, int Row), int>? maxTempoByPatRow)
    {
        var pat = new List<TrackerRow>(srcPat);
        int activeInstId = entryState.ActiveInstId;
        bool channelInstOverridden = entryState.InstOverridden;
        byte lastSetWave = entryState.LastSetWave;

        for (int r = 0; r < pat.Count; r++)
        {
            var row = pat[r];
            UpdateTrackTempo(ctx.OutTables, row, ref curTempoTicks);

            int effectiveRowTempo = maxTempoByPatRow is not null && maxTempoByPatRow.TryGetValue((origPid, r), out int orderTempo)
                ? orderTempo
                : curTempoTicks;

            if (row.Inst > 0)
            {
                activeInstId = row.Inst;
                channelInstOverridden = false;
            }
            else if (channelInstOverridden && row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
            {
                // Restore logical instrument on subsequent Inst==0 note rows so GT2 runtime
                // does not inherit a previous row's +Gxx/+Sxx cloned instrument.
                row.Inst = (byte)activeInstId;
                channelInstOverridden = false;
            }

            if (row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
                && row.Cmd != Gt2Constants.CmdTonePorta)
            {
                lastSetWave = 0;
            }
            if (row.Cmd == Gt2Constants.CmdSetWave && row.Data is >= 0x10 and < 0xE0)
                lastSetWave = row.Data;

            InstrumentDef? activeIns = ctx.ResolveInst(activeInstId);

            if (row.Cmd == Gt2Constants.CmdArpeggio && row.Data != 0)
            {
                LowerArpeggioRow(ctx, pat, r, ref row, activeIns, effectiveRowTempo);
            }
            else if (row.Cmd == Gt2Constants.CmdNoteCut)
            {
                LowerNoteCutRow(ctx, ref row, activeIns, lastSetWave, ref channelInstOverridden);
            }
            else if (row.Cmd == Gt2Constants.CmdNoteDelay)
            {
                LowerNoteDelayRow(ctx, pat, r, ref row, activeIns, lastSetWave, ref channelInstOverridden);
            }
            else if (row.Cmd >= 0x10)
            {
                ctx.UnknownDrop++;
                row.Cmd = Gt2Constants.CmdNone;
                row.Data = 0;
            }

            pat[r] = row;
        }

        return (pat, new ChannelLowerState(activeInstId, channelInstOverridden, lastSetWave));
    }

    private static void UpdateTrackTempo(SongTables outTables, TrackerRow row, ref int curTempoTicks)
    {
        if (row.Cmd == Gt2Constants.CmdSetTempo)
        {
            if (row.Data >= 2)
            {
                int t = row.Data >= 0x80 ? (row.Data & 0x7F) : row.Data;
                if (t >= 2)
                    curTempoTicks = t;
            }
            else if (outTables.StL.Count >= 1 && outTables.StR.Count >= 1)
            {
                int avg = (outTables.StL[0] + outTables.StR[0]) / 2;
                if (avg >= 2)
                    curTempoTicks = avg;
            }
        }
        else if (row.Cmd == Gt2Constants.CmdFunkTempo && row.Data > 0
            && row.Data <= outTables.StL.Count && row.Data <= outTables.StR.Count)
        {
            int avg = (outTables.StL[row.Data - 1] + outTables.StR[row.Data - 1]) / 2;
            if (avg >= 2)
                curTempoTicks = avg;
        }
    }

    private static void LowerArpeggioRow(
        LoweringContext ctx,
        List<TrackerRow> pat,
        int rowIndex,
        ref TrackerRow row,
        InstrumentDef? activeIns,
        int effectiveRowTempo)
    {
        byte x = (byte)((row.Data >> 4) & 0x0F);
        byte y = (byte)(row.Data & 0x0F);
        bool runsTick0 = LoweringContext.RunsWtblOnTick0(row.Note, activeIns);
        bool needsInitialWave = row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
            && (activeIns is null || activeIns.FirstWave < 0x10 || activeIns.FirstWave >= 0xE0);

        bool canPlaceStopOnNextRow = rowIndex + 1 < pat.Count
            && pat[rowIndex + 1].Note == Gt2Constants.NoteRest
            && pat[rowIndex + 1].Cmd == Gt2Constants.CmdNone
            && pat[rowIndex + 1].Data == 0;
        bool nextRowHardResetsWtbl = rowIndex + 1 < pat.Count
            && pat[rowIndex + 1].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
            && pat[rowIndex + 1].Cmd != Gt2Constants.CmdTonePorta
            && !(pat[rowIndex + 1].Cmd == Gt2Constants.CmdNoteDelay && pat[rowIndex + 1].Data > 0)
            && !(pat[rowIndex + 1].Cmd == Gt2Constants.CmdNoteCut && pat[rowIndex + 1].Data == 0);

        int targetPtr = 0;
        if (canPlaceStopOnNextRow || nextRowHardResetsWtbl)
        {
            int arpPtr = ctx.GetOrCreateLoopingArpWt(x, y);
            if (arpPtr > 0)
            {
                targetPtr = ctx.ResolveArpEntryPtr(arpPtr, runsTick0, needsInitialWave, activeIns, x);
                if (targetPtr > 0 && canPlaceStopOnNextRow)
                {
                    int stopPtr = ctx.EnsureStopArpWt();
                    if (stopPtr > 0)
                    {
                        var next = pat[rowIndex + 1];
                        next.Cmd = Gt2Constants.CmdSetWavePtr;
                        next.Data = (byte)stopPtr;
                        pat[rowIndex + 1] = next;
                    }
                    else
                    {
                        ctx.WtblDrop0xyStop++;
                    }
                }
            }
        }
        else
        {
            int finiteTicks = Math.Max(2, effectiveRowTempo);
            int finitePtr = ctx.GetOrCreateFiniteArpWt(x, y, finiteTicks);
            if (finitePtr == 0 && finiteTicks > 3)
                finitePtr = ctx.GetOrCreateFiniteArpWt(x, y, 3);

            if (finitePtr > 0)
                targetPtr = ctx.ResolveArpEntryPtr(finitePtr, runsTick0, needsInitialWave, activeIns, x);
            else if (ctx.TryGetCachedLoopingArpWt(x, y, out int fallbackLoop))
                targetPtr = ctx.ResolveArpEntryPtr(fallbackLoop, runsTick0, needsInitialWave, activeIns, x);
        }

        if (targetPtr > 0)
        {
            row.Cmd = Gt2Constants.CmdSetWavePtr;
            row.Data = (byte)targetPtr;
        }
        else
        {
            ctx.WtblDrop0xy++;
            row.Cmd = Gt2Constants.CmdNone;
            row.Data = 0;
        }
    }

    private static void LowerNoteCutRow(
        LoweringContext ctx,
        ref TrackerRow row,
        InstrumentDef? activeIns,
        byte lastSetWave,
        ref bool channelInstOverridden)
    {
        if (row.Data == 0)
        {
            row.Note = Gt2Constants.NoteKeyOff;
            row.Inst = 0;
            row.Cmd = Gt2Constants.CmdNone;
            row.Data = 0;
            return;
        }
        if (row.Note == Gt2Constants.NoteKeyOff)
        {
            row.Cmd = Gt2Constants.CmdNone;
            row.Data = 0;
            return;
        }

        int holdTicks = row.Data;
        bool isNoteTrigger = row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax;
        bool loweredByClone = false;
        bool instCloneFailed = false;

        if (isNoteTrigger && activeIns is not null && activeIns.WtPtr > 0)
        {
            bool runsTick0 = LoweringContext.RunsWtblOnTick0(row.Note, activeIns);
            int extCutPtr = ctx.GetOrCreateExtendedCutWt(activeIns, holdTicks, runsTick0);
            if (extCutPtr > 0)
            {
                int cutInstId = ctx.CloneCutInst(activeIns, holdTicks, extCutPtr);
                if (cutInstId > 0)
                {
                    row.Inst = (byte)cutInstId;
                    row.Cmd = Gt2Constants.CmdNone;
                    row.Data = 0;
                    channelInstOverridden = true;
                    loweredByClone = true;
                }
                else
                {
                    instCloneFailed = true;
                }
            }
        }
        else if (isNoteTrigger && activeIns is not null && activeIns.FirstWave <= 0x0F)
        {
            byte wave = ctx.ResolveActiveWave(activeIns);
            byte waveOff = (byte)(wave & ~Gt2Constants.WaveGate);
            bool runsTick0 = LoweringContext.RunsWtblOnTick0(row.Note, activeIns);
            if (holdTicks >= 2)
            {
                int initCutPtr = ctx.GetOrCreateCutWithInitWaveWt(wave, waveOff, holdTicks, runsTick0);
                if (initCutPtr > 0)
                {
                    int cutInstId = ctx.CloneCutInst(activeIns, holdTicks, initCutPtr);
                    if (cutInstId > 0)
                    {
                        row.Inst = (byte)cutInstId;
                        row.Cmd = Gt2Constants.CmdNone;
                        row.Data = 0;
                        channelInstOverridden = true;
                        loweredByClone = true;
                    }
                    else
                    {
                        instCloneFailed = true;
                    }
                }
            }
            else
            {
                int cutPtr = ctx.GetOrCreateWaitAndWaveCutWt(waveOff, holdTicks);
                if (cutPtr > 0)
                {
                    int wInstId = ctx.GetOrCreateWaveOverrideInst(activeIns, wave);
                    if (wInstId > 0)
                    {
                        row.Inst = (byte)wInstId;
                        channelInstOverridden = true;
                    }
                    else
                    {
                        ctx.InstDropSxx++;
                    }
                    row.Cmd = Gt2Constants.CmdSetWavePtr;
                    row.Data = (byte)cutPtr;
                    loweredByClone = true;
                }
            }
        }

        if (!loweredByClone)
        {
            byte wave = (!isNoteTrigger && lastSetWave != 0) ? lastSetWave : ctx.ResolveActiveWave(activeIns);
            byte waveOff = (byte)(wave & ~Gt2Constants.WaveGate);
            int waitCalls = isNoteTrigger && !LoweringContext.RunsWtblOnTick0(row.Note, activeIns)
                ? Math.Max(0, holdTicks - 1)
                : holdTicks;
            int cutPtr = ctx.GetOrCreateWaitAndWaveCutWt(waveOff, waitCalls);
            if (cutPtr > 0)
            {
                if (instCloneFailed)
                    ctx.InstDropSxx++;
                row.Cmd = Gt2Constants.CmdSetWavePtr;
                row.Data = (byte)cutPtr;
            }
            else
            {
                ctx.WtblDropSxx++;
                if (instCloneFailed)
                    ctx.InstDropSxx++;
                row.Cmd = Gt2Constants.CmdNone;
                row.Data = 0;
            }
        }
    }

    private static void LowerNoteDelayRow(
        LoweringContext ctx,
        List<TrackerRow> pat,
        int rowIndex,
        ref TrackerRow row,
        InstrumentDef? activeIns,
        byte lastSetWave,
        ref bool channelInstOverridden)
    {
        if (row.Data == 0 || row.Note == Gt2Constants.NoteRest)
        {
            row.Cmd = Gt2Constants.CmdNone;
            row.Data = 0;
            return;
        }

        if (row.Note == Gt2Constants.NoteKeyOff)
        {
            byte wave = lastSetWave != 0 ? lastSetWave : ctx.ResolveActiveWave(activeIns);
            byte waveOff = (byte)(wave & ~Gt2Constants.WaveGate);
            int cutPtr = ctx.GetOrCreateWaitAndWaveCutWt(waveOff, row.Data);
            if (cutPtr > 0)
            {
                row.Note = Gt2Constants.NoteRest;
                row.Inst = 0;
                row.Cmd = Gt2Constants.CmdSetWavePtr;
                row.Data = (byte)cutPtr;
            }
            else if (row.Data >= 3 && rowIndex + 1 < pat.Count
                && pat[rowIndex + 1].Note == Gt2Constants.NoteRest
                && pat[rowIndex + 1].Cmd == Gt2Constants.CmdNone
                && pat[rowIndex + 1].Data == 0)
            {
                ctx.WtblDropGxx++;
                var next = pat[rowIndex + 1];
                next.Note = Gt2Constants.NoteKeyOff;
                pat[rowIndex + 1] = next;
                row = TrackerRow.Empty;
            }
            else
            {
                ctx.WtblDropGxx++;
                row.Cmd = Gt2Constants.CmdNone;
                row.Data = 0;
            }
            return;
        }

        if (row.Note == Gt2Constants.NoteKeyOn)
        {
            int delayTicks = row.Data;
            byte wave = lastSetWave != 0 ? lastSetWave : ctx.ResolveActiveWave(activeIns);
            byte waveOn = (byte)(wave | Gt2Constants.WaveGate);
            byte waveOff = (byte)(wave & ~Gt2Constants.WaveGate);
            int origWtPtr = activeIns?.WtPtr ?? 0;
            byte jumpTarget = origWtPtr is >= 1 and <= 255 ? (byte)origWtPtr : (byte)0x00;
            int keyOnPtr = ctx.GetOrCreateDelayKeyOnWt(waveOff, waveOn, delayTicks, jumpTarget);

            if (keyOnPtr > 0)
            {
                row.Cmd = Gt2Constants.CmdSetWavePtr;
                row.Data = (byte)keyOnPtr;
            }
            else
            {
                ctx.WtblDropGxx++;
                row.Cmd = Gt2Constants.CmdNone;
                row.Data = 0;
            }
            return;
        }

        int noteDelayTicks = row.Data;
        bool isLegato = activeIns is not null && activeIns.FirstWave >= 0xFE;
        bool firstWaveHasWave = activeIns is not null && activeIns.FirstWave is >= 0x10 and < 0xE0;
        byte noteWave = ctx.ResolveActiveWave(activeIns);
        byte noteWaveOff = (byte)(noteWave & ~Gt2Constants.WaveGate);
        int noteOrigWtPtr = activeIns?.WtPtr ?? 0;
        byte noteJumpTarget = noteOrigWtPtr is >= 1 and <= 255 ? (byte)noteOrigWtPtr : (byte)0x00;

        int dWtPtr = (!isLegato && noteOrigWtPtr > 0 && !firstWaveHasWave && noteDelayTicks == 1)
            ? noteOrigWtPtr
            : ctx.GetOrCreateDelayWt(noteWave, noteWaveOff, noteDelayTicks, noteOrigWtPtr, isLegato, firstWaveHasWave, noteJumpTarget);

        int dInstId = 0;
        if (dWtPtr > 0 && activeIns is not null)
        {
            byte cloneFirstWave = isLegato ? activeIns.FirstWave : Gt2Constants.WaveTest;
            dInstId = ctx.GetOrCreateDelayInst(activeIns, noteDelayTicks, cloneFirstWave, dWtPtr);
        }

        if (dInstId > 0)
        {
            row.Inst = (byte)dInstId;
            channelInstOverridden = true;
        }
        else if (dWtPtr == 0)
        {
            ctx.WtblDropGxx++;
        }
        else if (activeIns is not null)
        {
            ctx.InstDropGxx++;
        }
        row.Cmd = Gt2Constants.CmdNone;
        row.Data = 0;
    }
}
