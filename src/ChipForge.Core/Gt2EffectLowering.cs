namespace ChipForge.Core;

/// <summary>
/// Lowers ChipForge-extended pattern FX (<c>0xy</c> inline arpeggio, <c>Gxx</c> note delay,
/// <c>Sxx</c> note cut) into standard GoatTracker 2 GTS5 opcodes (<c>0x00..0x0F</c>) and
/// deduplicated WTBL/instrument entries prior to <c>.sng</c> / <c>.sid</c> export.
/// Live preview in <c>audio_player.rs</c> executes the raw opcodes natively without lowering.
/// </summary>
public static class Gt2EffectLowering
{
    private readonly record struct ChannelLowerState(int ActiveInstId, bool InstOverridden, byte LastSetWave);

    public static (List<InstrumentDef> Instruments, List<List<TrackerRow>> Patterns, SongTables Tables)
        LowerForSngExport(
            IReadOnlyList<InstrumentDef> instruments,
            IReadOnlyList<List<TrackerRow>> patterns,
            SongTables tables,
            IReadOnlyList<IReadOnlyList<byte[]>>? subtuneOrders = null,
            Action<string>? warn = null,
            bool reserveEmptyForTripleSid = false)
    {
        bool hasExtendedFx = false;
        for (int p = 0; p < patterns.Count && !hasExtendedFx; p++)
        {
            var pat = patterns[p];
            for (int r = 0; r < pat.Count; r++)
            {
                var cell = pat[r];
                if ((cell.Cmd == Gt2Constants.CmdArpeggio && cell.Data != 0)
                    || cell.Cmd >= Gt2Constants.CmdNoteDelay)
                {
                    hasExtendedFx = true;
                    break;
                }
            }
        }

        if (!hasExtendedFx)
            return ([.. instruments], [.. patterns], tables);

        var outInsts = instruments.Select(i => i.Clone()).ToList();
        var instById = new Dictionary<int, InstrumentDef>(outInsts.Count);
        int maxInstId = 0;
        foreach (var ins in outInsts)
        {
            instById[ins.Id] = ins;
            if (ins.Id > maxInstId)
                maxInstId = ins.Id;
        }

        var outTables = new SongTables();
        outTables.WtL.AddRange(tables.WtL);
        outTables.WtR.AddRange(tables.WtR);
        outTables.PtL.AddRange(tables.PtL);
        outTables.PtR.AddRange(tables.PtR);
        outTables.FtL.AddRange(tables.FtL);
        outTables.FtR.AddRange(tables.FtR);
        outTables.StL.AddRange(tables.StL);
        outTables.StR.AddRange(tables.StR);

        var origPatterns = new List<IReadOnlyList<TrackerRow>>(patterns.Count);
        var outPatterns = new List<List<TrackerRow>>(patterns.Count);
        foreach (var pat in patterns)
        {
            var copy = new List<TrackerRow>(pat);
            origPatterns.Add(copy);
            outPatterns.Add([.. pat]);
        }

        var arpLoopCache = new Dictionary<(byte X, byte Y), int>();
        var arpFiniteCache = new Dictionary<(byte X, byte Y, int Ticks), int>();
        var arpPrefixCache = new Dictionary<(byte Wave, byte StepByte, int JumpPtr), int>();
        var cutCache = new Dictionary<(byte WaveOff, int WaitCalls), int>();
        var extCutCache = new Dictionary<(int OrigWtPtr, byte FirstWave, int HoldTicks, bool RunsTick0), int>();
        var cutWithInitWaveCache = new Dictionary<(byte Wave, byte WaveOff, int HoldTicks, bool RunsTick0), int>();
        var cutInstCache = new Dictionary<(int BaseInstId, int HoldTicks), int>();
        var delayKeyOnCache = new Dictionary<(byte WaveOff, byte WaveOn, int DelayTicks, byte JumpTarget), int>();
        var delayWtCache = new Dictionary<(byte Wave, byte WaveOff, int DelayTicks, int OrigWtPtr, bool IsLegato, bool FirstWaveHasWave), int>();
        var delayInstCache = new Dictionary<(int BaseInstId, int DelayTicks), int>();
        var waveOverrideInstCache = new Dictionary<(int BaseInstId, byte Wave), int>();
        int stopArpWtPtr = 0;

        int TryAllocLinearWt(IReadOnlyList<(byte L, byte R)> rows)
        {
            if (outTables.WtL.Count + rows.Count > Gt2Constants.MaxTableRows)
                return 0;
            int ptr = outTables.WtL.Count + 1;
            foreach (var (l, r) in rows)
            {
                outTables.WtL.Add(l);
                outTables.WtR.Add(r);
            }
            return ptr;
        }

        static void AppendWaitCalls(List<(byte L, byte R)> rows, int waitCalls)
        {
            int rem = waitCalls;
            while (rem > 0)
            {
                int take = Math.Min(rem, 16);
                rows.Add(((byte)(take - 1), 0x80));
                rem -= take;
            }
        }

        static bool RunsWtblOnTick0(byte note, InstrumentDef? ins)
        {
            if (note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax)
                return true;
            if (ins is null)
                return true;
            return ins.FirstWave == 0 || ins.FirstWave >= 0xFE || ins.WtPtr == 0;
        }

        int EnsureStopArpWt()
        {
            if (stopArpWtPtr > 0)
                return stopArpWtPtr;
            stopArpWtPtr = TryAllocLinearWt([(0x00, 0x00), (Gt2Constants.TableEndJump, 0x00)]);
            return stopArpWtPtr;
        }

        int GetOrCreateWaitAndWaveCutWt(byte waveOff, int waitCalls)
        {
            var key = (waveOff, waitCalls);
            if (cutCache.TryGetValue(key, out int cached))
                return cached;

            var rows = new List<(byte L, byte R)>();
            AppendWaitCalls(rows, waitCalls);
            rows.Add((waveOff, 0x80));
            rows.Add((Gt2Constants.TableEndJump, 0x00));
            int ptr = TryAllocLinearWt(rows);
            if (ptr > 0)
                cutCache[key] = ptr;
            return ptr;
        }

        byte ResolveActiveWave(InstrumentDef? ins)
        {
            if (ins is { FirstWave: >= 0x10 and < 0xE0 })
                return ins.FirstWave;
            if (ins is { WtPtr: > 0 })
            {
                int idx = ins.WtPtr;
                for (int guard = 0; guard < 16 && idx >= 1 && idx <= outTables.WtL.Count; guard++)
                {
                    byte lw = outTables.WtL[idx - 1];
                    if (lw == Gt2Constants.TableEndJump)
                    {
                        byte target = outTables.WtR[idx - 1];
                        if (target == 0)
                            break;
                        idx = target;
                        continue;
                    }
                    if (lw == 0xF7 && outTables.WtR[idx - 1] is >= 0x10 and < 0xE0)
                        return outTables.WtR[idx - 1];
                    if (lw is >= 0x10 and < 0xE0)
                        return lw;
                    idx++;
                }
            }
            return (byte)(Gt2Constants.WavePulse | Gt2Constants.WaveGate); // $41 fallback
        }

        int GetOrCreateExtendedCutWt(InstrumentDef ins, int holdTicks, bool runsTick0)
        {
            var key = (ins.WtPtr, ins.FirstWave, holdTicks, runsTick0);
            if (extCutCache.TryGetValue(key, out int cached))
                return cached;

            int remTicks = runsTick0 ? holdTicks : Math.Max(0, holdTicks - 1);
            byte curWave = ResolveActiveWave(ins);
            var rows = new List<(byte L, byte R)>();

            int ptr = ins.WtPtr;
            int guard = 0;
            while (remTicks > 0 && ptr >= 1 && ptr <= outTables.WtL.Count && guard++ < 256)
            {
                byte lw = outTables.WtL[ptr - 1];
                byte rw = outTables.WtR[ptr - 1];
                if (lw == Gt2Constants.TableEndJump)
                {
                    if (rw == 0)
                        break;
                    ptr = rw;
                    continue;
                }

                if (lw >= 0xF0)
                {
                    rows.Add((lw, rw));
                    remTicks--;
                    if (lw == 0xF7)
                        curWave = rw;
                    if (lw == 0xF8)
                    {
                        if (rw == 0)
                            break;
                        ptr = rw;
                    }
                    else
                    {
                        ptr++;
                    }
                }
                else if (lw > 0x0F)
                {
                    rows.Add((lw, rw));
                    remTicks--;
                    curWave = lw < 0xE0 ? lw : (byte)(lw & 0x0F);
                    ptr++;
                }
                else
                {
                    int rowCalls = lw + 1;
                    int take = Math.Min(remTicks, rowCalls);
                    if (take == rowCalls)
                    {
                        rows.Add((lw, rw));
                        remTicks -= take;
                        ptr++;
                    }
                    else
                    {
                        rows.Add(((byte)(take - 1), 0x80));
                        remTicks = 0;
                    }
                }
            }

            if (remTicks > 0)
                AppendWaitCalls(rows, remTicks);

            byte waveOff = (byte)(curWave & ~Gt2Constants.WaveGate);
            rows.Add((waveOff, 0x80));
            rows.Add((Gt2Constants.TableEndJump, 0x00));
            int outPtr = TryAllocLinearWt(rows);
            if (outPtr > 0)
                extCutCache[key] = outPtr;
            return outPtr;
        }

        int GetOrCreateArpPrefixWt(byte wave, byte stepByte, int jumpPtr)
        {
            var key = (wave, stepByte, jumpPtr);
            if (arpPrefixCache.TryGetValue(key, out int cached))
                return cached;
            int ptr = TryAllocLinearWt([(wave, stepByte), (Gt2Constants.TableEndJump, (byte)jumpPtr)]);
            if (ptr > 0)
                arpPrefixCache[key] = ptr;
            return ptr;
        }

        int GetOrCreateLoopingArpWt(byte x, byte y)
        {
            var key = (x, y);
            if (arpLoopCache.TryGetValue(key, out int cached))
                return cached;
            if (outTables.WtL.Count + 4 > Gt2Constants.MaxTableRows)
                return 0;
            int ptr = outTables.WtL.Count + 1;
            outTables.WtL.Add(0x00);
            outTables.WtR.Add(0x00);
            outTables.WtL.Add(0x00);
            outTables.WtR.Add(x);
            outTables.WtL.Add(0x00);
            outTables.WtR.Add(y);
            outTables.WtL.Add(Gt2Constants.TableEndJump);
            outTables.WtR.Add((byte)(ptr & 0xFF));
            arpLoopCache[key] = ptr;
            return ptr;
        }

        int GetOrCreateFiniteArpWt(byte x, byte y, int ticks)
        {
            var key = (x, y, ticks);
            if (arpFiniteCache.TryGetValue(key, out int cached))
                return cached;
            var rows = new List<(byte L, byte R)>(ticks + 2);
            for (int t = 0; t < ticks; t++)
            {
                byte semi = (t % 3) switch
                {
                    1 => x,
                    2 => y,
                    _ => 0x00,
                };
                rows.Add((0x00, semi));
            }
            rows.Add((0x00, 0x00));
            rows.Add((Gt2Constants.TableEndJump, 0x00));
            int ptr = TryAllocLinearWt(rows);
            if (ptr > 0)
                arpFiniteCache[key] = ptr;
            return ptr;
        }

        InstrumentDef? ResolveInst(int id)
        {
            if (id > 0 && instById.TryGetValue(id, out var found))
                return found;
            if (instById.TryGetValue(1, out var def1))
                return def1;
            return outInsts.FirstOrDefault();
        }

        int CloneInstWith(InstrumentDef baseIns, Action<InstrumentDef> mutator)
        {
            if (outInsts.Count >= Gt2Constants.MaxInstruments || maxInstId >= 255)
                return 0;
            var clone = baseIns.Clone();
            clone.Id = ++maxInstId;
            mutator(clone);
            outInsts.Add(clone);
            instById[clone.Id] = clone;
            return clone.Id;
        }

        int CloneCutInst(InstrumentDef baseIns, int holdTicks, int wtPtr)
        {
            var cKey = (baseIns.Id, holdTicks);
            if (cutInstCache.TryGetValue(cKey, out int cached))
                return cached;
            int id = CloneInstWith(baseIns, ins =>
            {
                ins.WtPtr = wtPtr;
                ins.Name = TruncateName($"{ins.Name}+S{holdTicks:X1}", 15);
            });
            if (id > 0)
                cutInstCache[cKey] = id;
            return id;
        }

        int ResolveArpEntryPtr(int seqPtr, bool runsTick0, bool needsInitialWave, InstrumentDef? activeIns, byte x)
        {
            if (!needsInitialWave)
                return runsTick0 ? seqPtr : seqPtr + 1;
            byte wave = ResolveActiveWave(activeIns);
            return runsTick0
                ? GetOrCreateArpPrefixWt(wave, 0x00, seqPtr + 1)
                : GetOrCreateArpPrefixWt(wave, x, seqPtr + 2);
        }

        int defaultInstId = outInsts.Any(i => i.Id == 1) ? 1 : (outInsts.FirstOrDefault()?.Id ?? 1);
        int wtblDrop0xy = 0, wtblDrop0xyStop = 0, wtblDropSxx = 0, wtblDropGxx = 0;
        int instDropSxx = 0, instDropGxx = 0, unknownDrop = 0, patSplitOverflow = 0;

        (List<TrackerRow> LoweredRows, ChannelLowerState ExitState) LowerPattern(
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

                InstrumentDef? activeIns = ResolveInst(activeInstId);

                if (row.Cmd == Gt2Constants.CmdArpeggio && row.Data != 0)
                {
                    byte x = (byte)((row.Data >> 4) & 0x0F);
                    byte y = (byte)(row.Data & 0x0F);
                    bool runsTick0 = RunsWtblOnTick0(row.Note, activeIns);
                    bool needsInitialWave = row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
                        && (activeIns is null || activeIns.FirstWave < 0x10 || activeIns.FirstWave >= 0xE0);

                    bool canPlaceStopOnNextRow = r + 1 < pat.Count
                        && pat[r + 1].Note == Gt2Constants.NoteRest
                        && pat[r + 1].Cmd == Gt2Constants.CmdNone
                        && pat[r + 1].Data == 0;
                    bool nextRowHardResetsWtbl = r + 1 < pat.Count
                        && pat[r + 1].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
                        && pat[r + 1].Cmd != Gt2Constants.CmdTonePorta
                        && !(pat[r + 1].Cmd == Gt2Constants.CmdNoteDelay && pat[r + 1].Data > 0)
                        && !(pat[r + 1].Cmd == Gt2Constants.CmdNoteCut && pat[r + 1].Data == 0);

                    int targetPtr = 0;
                    if (canPlaceStopOnNextRow || nextRowHardResetsWtbl)
                    {
                        int arpPtr = GetOrCreateLoopingArpWt(x, y);
                        if (arpPtr > 0)
                        {
                            targetPtr = ResolveArpEntryPtr(arpPtr, runsTick0, needsInitialWave, activeIns, x);

                            if (targetPtr > 0 && canPlaceStopOnNextRow)
                            {
                                int stopPtr = EnsureStopArpWt();
                                if (stopPtr > 0)
                                {
                                    var next = pat[r + 1];
                                    next.Cmd = Gt2Constants.CmdSetWavePtr;
                                    next.Data = (byte)stopPtr;
                                    pat[r + 1] = next;
                                }
                                else
                                {
                                    wtblDrop0xyStop++;
                                }
                            }
                        }
                    }
                    else
                    {
                        int finiteTicks = Math.Max(2, effectiveRowTempo);
                        int finitePtr = GetOrCreateFiniteArpWt(x, y, finiteTicks);
                        if (finitePtr == 0 && finiteTicks > 3)
                            finitePtr = GetOrCreateFiniteArpWt(x, y, 3);

                        if (finitePtr > 0)
                            targetPtr = ResolveArpEntryPtr(finitePtr, runsTick0, needsInitialWave, activeIns, x);
                        else if (arpLoopCache.TryGetValue((x, y), out int fallbackLoop))
                            targetPtr = ResolveArpEntryPtr(fallbackLoop, runsTick0, needsInitialWave, activeIns, x);
                    }

                    if (targetPtr > 0)
                    {
                        row.Cmd = Gt2Constants.CmdSetWavePtr;
                        row.Data = (byte)targetPtr;
                    }
                    else
                    {
                        wtblDrop0xy++;
                        row.Cmd = Gt2Constants.CmdNone;
                        row.Data = 0;
                    }
                    pat[r] = row;
                }
                else if (row.Cmd == Gt2Constants.CmdNoteCut)
                {
                    if (row.Data == 0)
                    {
                        row.Note = Gt2Constants.NoteKeyOff;
                        row.Inst = 0;
                        row.Cmd = Gt2Constants.CmdNone;
                        row.Data = 0;
                    }
                    else if (row.Note == Gt2Constants.NoteKeyOff)
                    {
                        row.Cmd = Gt2Constants.CmdNone;
                        row.Data = 0;
                    }
                    else
                    {
                        int holdTicks = row.Data;
                        bool isNoteTrigger = row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax;
                        bool loweredByClone = false;
                        bool instCloneFailed = false;

                        if (isNoteTrigger && activeIns is not null && activeIns.WtPtr > 0)
                        {
                            bool runsTick0 = RunsWtblOnTick0(row.Note, activeIns);
                            int extCutPtr = GetOrCreateExtendedCutWt(activeIns, holdTicks, runsTick0);
                            if (extCutPtr > 0)
                            {
                                int cutInstId = CloneCutInst(activeIns, holdTicks, extCutPtr);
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
                            byte wave = ResolveActiveWave(activeIns);
                            byte waveOff = (byte)(wave & ~Gt2Constants.WaveGate);
                            bool runsTick0 = RunsWtblOnTick0(row.Note, activeIns);
                            if (holdTicks >= 2)
                            {
                                var kwKey = (wave, waveOff, holdTicks, runsTick0);
                                if (!cutWithInitWaveCache.TryGetValue(kwKey, out int initCutPtr))
                                {
                                    var rows = new List<(byte L, byte R)> { (wave, 0x80) };
                                    AppendWaitCalls(rows, runsTick0 ? holdTicks - 1 : holdTicks - 2);
                                    rows.Add((waveOff, 0x80));
                                    rows.Add((Gt2Constants.TableEndJump, 0x00));
                                    initCutPtr = TryAllocLinearWt(rows);
                                    if (initCutPtr > 0)
                                        cutWithInitWaveCache[kwKey] = initCutPtr;
                                }
                                if (initCutPtr > 0)
                                {
                                    int cutInstId = CloneCutInst(activeIns, holdTicks, initCutPtr);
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
                                int cutPtr = GetOrCreateWaitAndWaveCutWt(waveOff, holdTicks);
                                if (cutPtr > 0)
                                {
                                    var wKey = (activeIns.Id, wave);
                                    if (!waveOverrideInstCache.TryGetValue(wKey, out int wInstId))
                                    {
                                        wInstId = CloneInstWith(activeIns, ins =>
                                        {
                                            ins.FirstWave = wave;
                                            ins.Name = TruncateName($"{ins.Name}+W", 15);
                                        });
                                        if (wInstId > 0)
                                            waveOverrideInstCache[wKey] = wInstId;
                                    }
                                    if (wInstId > 0)
                                    {
                                        row.Inst = (byte)wInstId;
                                        channelInstOverridden = true;
                                    }
                                    else
                                    {
                                        instDropSxx++;
                                    }
                                    row.Cmd = Gt2Constants.CmdSetWavePtr;
                                    row.Data = (byte)cutPtr;
                                    loweredByClone = true;
                                }
                            }
                        }

                        if (!loweredByClone)
                        {
                            byte wave = (!isNoteTrigger && lastSetWave != 0) ? lastSetWave : ResolveActiveWave(activeIns);
                            byte waveOff = (byte)(wave & ~Gt2Constants.WaveGate);
                            int waitCalls = isNoteTrigger && !RunsWtblOnTick0(row.Note, activeIns)
                                ? Math.Max(0, holdTicks - 1)
                                : holdTicks;
                            int cutPtr = GetOrCreateWaitAndWaveCutWt(waveOff, waitCalls);
                            if (cutPtr > 0)
                            {
                                if (instCloneFailed)
                                    instDropSxx++;
                                row.Cmd = Gt2Constants.CmdSetWavePtr;
                                row.Data = (byte)cutPtr;
                            }
                            else
                            {
                                wtblDropSxx++;
                                if (instCloneFailed)
                                    instDropSxx++;
                                row.Cmd = Gt2Constants.CmdNone;
                                row.Data = 0;
                            }
                        }
                    }
                    pat[r] = row;
                }
                else if (row.Cmd == Gt2Constants.CmdNoteDelay)
                {
                    if (row.Data == 0 || row.Note == Gt2Constants.NoteRest)
                    {
                        row.Cmd = Gt2Constants.CmdNone;
                        row.Data = 0;
                    }
                    else if (row.Note == Gt2Constants.NoteKeyOff)
                    {
                        byte wave = lastSetWave != 0 ? lastSetWave : ResolveActiveWave(activeIns);
                        byte waveOff = (byte)(wave & ~Gt2Constants.WaveGate);
                        int cutPtr = GetOrCreateWaitAndWaveCutWt(waveOff, row.Data);
                        if (cutPtr > 0)
                        {
                            row.Note = Gt2Constants.NoteRest;
                            row.Inst = 0;
                            row.Cmd = Gt2Constants.CmdSetWavePtr;
                            row.Data = (byte)cutPtr;
                        }
                        else if (row.Data >= 3 && r + 1 < pat.Count
                            && pat[r + 1].Note == Gt2Constants.NoteRest
                            && pat[r + 1].Cmd == Gt2Constants.CmdNone
                            && pat[r + 1].Data == 0)
                        {
                            wtblDropGxx++;
                            var next = pat[r + 1];
                            next.Note = Gt2Constants.NoteKeyOff;
                            pat[r + 1] = next;
                            row = TrackerRow.Empty;
                        }
                        else
                        {
                            wtblDropGxx++;
                            row.Cmd = Gt2Constants.CmdNone;
                            row.Data = 0;
                        }
                    }
                    else if (row.Note == Gt2Constants.NoteKeyOn)
                    {
                        int delayTicks = row.Data;
                        byte wave = lastSetWave != 0 ? lastSetWave : ResolveActiveWave(activeIns);
                        byte waveOn = (byte)(wave | Gt2Constants.WaveGate);
                        byte waveOff = (byte)(wave & ~Gt2Constants.WaveGate);
                        int origWtPtr = activeIns?.WtPtr ?? 0;
                        byte jumpTarget = origWtPtr is >= 1 and <= 255 ? (byte)origWtPtr : (byte)0x00;
                        var kKey = (waveOff, waveOn, delayTicks, jumpTarget);
                        if (!delayKeyOnCache.TryGetValue(kKey, out int keyOnPtr))
                        {
                            var wtRows = new List<(byte L, byte R)> { (waveOff, 0x80) };
                            AppendWaitCalls(wtRows, delayTicks - 1);
                            wtRows.Add((waveOn, 0x80));
                            wtRows.Add((Gt2Constants.TableEndJump, jumpTarget));
                            keyOnPtr = TryAllocLinearWt(wtRows);
                            if (keyOnPtr > 0)
                                delayKeyOnCache[kKey] = keyOnPtr;
                        }

                        if (keyOnPtr > 0)
                        {
                            row.Cmd = Gt2Constants.CmdSetWavePtr;
                            row.Data = (byte)keyOnPtr;
                        }
                        else
                        {
                            wtblDropGxx++;
                            row.Cmd = Gt2Constants.CmdNone;
                            row.Data = 0;
                        }
                    }
                    else
                    {
                        int delayTicks = row.Data;
                        bool isLegato = activeIns is not null && activeIns.FirstWave >= 0xFE;
                        bool firstWaveHasWave = activeIns is not null && activeIns.FirstWave is >= 0x10 and < 0xE0;
                        byte wave = ResolveActiveWave(activeIns);
                        byte waveOff = (byte)(wave & ~Gt2Constants.WaveGate);
                        int origWtPtr = activeIns?.WtPtr ?? 0;
                        byte jumpTarget = origWtPtr is >= 1 and <= 255 ? (byte)origWtPtr : (byte)0x00;

                        int dWtPtr;
                        if (!isLegato && origWtPtr > 0 && !firstWaveHasWave && delayTicks == 1)
                        {
                            dWtPtr = origWtPtr;
                        }
                        else
                        {
                            var wtKey = (wave, waveOff, delayTicks, origWtPtr, isLegato, firstWaveHasWave);
                            if (!delayWtCache.TryGetValue(wtKey, out dWtPtr))
                            {
                                var wtRows = new List<(byte L, byte R)>();
                                if (isLegato)
                                {
                                    wtRows.Add((waveOff, 0x80));
                                    AppendWaitCalls(wtRows, delayTicks - 1);
                                    if (origWtPtr > 0)
                                    {
                                        wtRows.Add((Gt2Constants.TableEndJump, jumpTarget));
                                    }
                                    else
                                    {
                                        wtRows.Add((wave, 0x00));
                                        wtRows.Add((Gt2Constants.TableEndJump, 0x00));
                                    }
                                }
                                else if (origWtPtr > 0 && !firstWaveHasWave)
                                {
                                    AppendWaitCalls(wtRows, delayTicks - 1);
                                    wtRows.Add((Gt2Constants.TableEndJump, jumpTarget));
                                }
                                else
                                {
                                    AppendWaitCalls(wtRows, delayTicks - 1);
                                    wtRows.Add((wave, 0x00));
                                    wtRows.Add((Gt2Constants.TableEndJump, jumpTarget));
                                }

                                dWtPtr = TryAllocLinearWt(wtRows);
                                if (dWtPtr > 0)
                                    delayWtCache[wtKey] = dWtPtr;
                            }
                        }

                        int dInstId = 0;
                        if (dWtPtr > 0 && activeIns is not null)
                        {
                            var iKey = (activeIns.Id, delayTicks);
                            if (!delayInstCache.TryGetValue(iKey, out dInstId))
                            {
                                byte cloneFirstWave = isLegato ? activeIns.FirstWave : Gt2Constants.WaveTest;
                                dInstId = CloneInstWith(activeIns, ins =>
                                {
                                    ins.FirstWave = cloneFirstWave;
                                    ins.WtPtr = dWtPtr;
                                    ins.Name = TruncateName($"{ins.Name}+G{delayTicks:X1}", 15);
                                });
                                if (dInstId > 0)
                                    delayInstCache[iKey] = dInstId;
                            }
                        }

                        if (dInstId > 0)
                        {
                            row.Inst = (byte)dInstId;
                            channelInstOverridden = true;
                        }
                        else if (dWtPtr == 0)
                        {
                            wtblDropGxx++;
                        }
                        else if (activeIns is not null)
                        {
                            instDropGxx++;
                        }
                        row.Cmd = Gt2Constants.CmdNone;
                        row.Data = 0;
                    }
                    pat[r] = row;
                }
                else if (row.Cmd >= 0x10)
                {
                    unknownDrop++;
                    row.Cmd = Gt2Constants.CmdNone;
                    row.Data = 0;
                    pat[r] = row;
                }
                else
                {
                    pat[r] = row;
                }
            }

            return (pat, new ChannelLowerState(activeInstId, channelInstOverridden, lastSetWave));
        }

        if (subtuneOrders is { Count: > 0 })
        {
            var maxTempoByPatRow = ComputeOrderlistMaxTempos(origPatterns, outTables, subtuneOrders);
            var patVisitCache = new Dictionary<(int OrigPid, ChannelLowerState Entry), (int TargetPid, ChannelLowerState Exit)>();
            var assignedFirstVisit = new bool[origPatterns.Count];
            int dummyTempo = 6;

            (int TargetPid, ChannelLowerState Exit) ResolveLoweredPattern(int origPid, ChannelLowerState entryState)
            {
                var key = (origPid, entryState);
                if (patVisitCache.TryGetValue(key, out var cached))
                    return cached;

                var (loweredRows, exitState) = LowerPattern(
                    origPatterns[origPid], origPid, entryState, ref dummyTempo, maxTempoByPatRow);
                int targetPid;
                if (!assignedFirstVisit[origPid])
                {
                    assignedFirstVisit[origPid] = true;
                    outPatterns[origPid] = loweredRows;
                    targetPid = origPid;
                }
                else if (RowsEqual(loweredRows, outPatterns[origPid]))
                {
                    targetPid = origPid;
                }
                else
                {
                    targetPid = -1;
                    for (int pid = origPatterns.Count; pid < outPatterns.Count; pid++)
                    {
                        if (RowsEqual(loweredRows, outPatterns[pid]))
                        {
                            targetPid = pid;
                            break;
                        }
                    }
                    if (targetPid < 0)
                    {
                        int maxPatterns = reserveEmptyForTripleSid
                            && !DualSid.IsPatternEmpty(loweredRows)
                            && !outPatterns.Any(DualSid.IsPatternEmpty)
                            ? Gt2Constants.MaxPatterns - 1
                            : Gt2Constants.MaxPatterns;
                        if (outPatterns.Count < maxPatterns)
                        {
                            targetPid = outPatterns.Count;
                            outPatterns.Add(loweredRows);
                        }
                        else
                        {
                            patSplitOverflow++;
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
                    var (entries, loopIdx) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(subOrd[ch], origPatterns);
                    if (entries.Count == 0)
                        continue;

                    var state = new ChannelLowerState(defaultInstId, false, 0);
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
                        if (origPid < 0 || origPid >= origPatterns.Count)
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
                        if (loopOrigPid >= 0 && loopOrigPid < origPatterns.Count)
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
            for (int p = 0; p < origPatterns.Count; p++)
            {
                if (!assignedFirstVisit[p])
                    (outPatterns[p], _) = LowerPattern(origPatterns[p], p, new ChannelLowerState(defaultInstId, false, 0), ref unrefTempo, maxTempoByPatRow);
            }
        }
        else
        {
            var seqState = new ChannelLowerState(defaultInstId, false, 0);
            int curTempoTicks = 6;
            for (int p = 0; p < origPatterns.Count; p++)
            {
                (outPatterns[p], seqState) = LowerPattern(origPatterns[p], p, seqState, ref curTempoTicks, maxTempoByPatRow: null);
            }
        }

        EmitLoweringWarnings(
            warn, wtblDrop0xy, wtblDrop0xyStop, wtblDropSxx, wtblDropGxx,
            instDropSxx, instDropGxx, unknownDrop, patSplitOverflow);

        return (outInsts, outPatterns, outTables);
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

    private static void EmitLoweringWarnings(
        Action<string>? warn,
        int wtblDrop0xy,
        int wtblDrop0xyStop,
        int wtblDropSxx,
        int wtblDropGxx,
        int instDropSxx,
        int instDropGxx,
        int unknownDrop,
        int patSplitOverflow)
    {
        if (warn is null)
            return;

        int totalWtblDrops = wtblDrop0xy + wtblDrop0xyStop + wtblDropSxx + wtblDropGxx;
        if (totalWtblDrops > 0)
        {
            var parts = new List<string>(4);
            if (wtblDrop0xy > 0) parts.Add($"{wtblDrop0xy}x 0xy");
            if (wtblDrop0xyStop > 0) parts.Add($"{wtblDrop0xyStop}x 0xy-stop");
            if (wtblDropSxx > 0) parts.Add($"{wtblDropSxx}x Sxx");
            if (wtblDropGxx > 0) parts.Add($"{wtblDropGxx}x Gxx");
            warn($"  -> WARN: Gt2EffectLowering hit WTBL > {Gt2Constants.MaxTableRows} row limit; could not lower {string.Join(", ", parts)} -> dropped to CmdNone.");
        }

        int totalInstDrops = instDropSxx + instDropGxx;
        if (totalInstDrops > 0)
        {
            var parts = new List<string>(2);
            if (instDropSxx > 0) parts.Add($"{instDropSxx}x Sxx");
            if (instDropGxx > 0) parts.Add($"{instDropGxx}x Gxx");
            warn($"  -> WARN: Gt2EffectLowering hit Inst > {Gt2Constants.MaxInstruments} instrument limit; could not clone instrument for {string.Join(", ", parts)}.");
        }

        if (unknownDrop > 0)
            warn($"  -> WARN: Gt2EffectLowering dropped {unknownDrop} unsupported extended FX (>= 0x10) to CmdNone.");

        if (patSplitOverflow > 0)
            warn($"  -> WARN: Gt2EffectLowering hit Pattern > {Gt2Constants.MaxPatterns} limit; could not split {patSplitOverflow} shared pattern(s) across instrument boundaries.");
    }

    private static string TruncateName(string name, int maxLen)
    {
        if (string.IsNullOrEmpty(name)) return "";
        return name.Length <= maxLen ? name : name[..maxLen];
    }
}
