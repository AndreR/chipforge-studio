namespace ChipForge.Core;

/// <summary>Live SID chip filter state at a given song row.</summary>
public sealed record ChipFilterState(string Mode, byte Cutoff, byte Resonance, int FilterPtr, bool HasConflict, byte FilteredVoiceMask = 0);

/// <summary>Estimated C64 raster-time budget per video frame for the GoatTracker 2 player.</summary>
public sealed record C64RasterEstimate(int EstimatedLines, int FrameLines, double CpuPct, int CallsPerFrame);

/// <summary>Hardware-level SID register summary ($D400–$D418) for a single voice at a given row.</summary>
public sealed record VoiceRegisterSummary(int Channel, string NoteText, byte WaveBits, byte Ad, byte Sr, bool GateOn, string FilterTag);

/// <summary>Effective GoatTracker 2 raw speed at a row: <see cref="Ticks"/> ticks/row, or alternating <see cref="Ticks"/>/<see cref="FunkR"/> when <see cref="FunkR"/> &gt; 0.</summary>
public readonly record struct RawTempoState(int Ticks, int FunkR);

/// <summary>Hardware-accurate GoatTracker 2 / C64 memory &amp; table budget breakdown.</summary>
public sealed record TrackerBudgetMetrics(
    int PatternCount,
    int MaxPatterns,
    int PackedPatternBytes,
    int OrderTotalBytes,
    int OrderPeakChannelBytes,
    int MaxOrderBytes,
    int ActiveInstrumentCount,
    int MaxInstruments,
    int WtRows,
    int PtRows,
    int FtRows,
    int StRows,
    int MaxTableRows,
    int PlayerOverheadBytes,
    int EstimatedTotalRamBytes,
    int TargetRamBytes)
{
    public double RamRatio => TargetRamBytes > 0 ? EstimatedTotalRamBytes / (double)TargetRamBytes : 0.0;
    public double PatternRatio => MaxPatterns > 0 ? PatternCount / (double)MaxPatterns : 0.0;
    public double OrderPeakRatio => MaxOrderBytes > 0 ? OrderPeakChannelBytes / (double)MaxOrderBytes : 0.0;
}

/// <summary>One decoded GoatTracker 2 orderlist slot on a single SID voice channel.</summary>
public sealed record TrackerOrderEntry(
    int OrderIndex,
    int PatternId,
    int StartRow,
    int PatternLength,
    int RepeatCount,
    int Transpose)
{
    public int TotalRows => PatternLength * Math.Max(1, RepeatCount);
    public int EndRow => StartRow + TotalRows;
}

/// <summary>
/// Immutable snapshot of the generated GoatTracker 2 song structure (linear rows, optimized
/// patterns, decoded per-channel orderlists, instruments and tables) for live inspection and
/// editing in the modern Tracker workspace.
/// </summary>
public sealed class PreviewTrackerSnapshot
{
    public required int NumSids { get; init; }
    public required IReadOnlyList<SidChipModel> ChipModels { get; init; }
    public required int TotalRows { get; init; }
    public required double SecPerRow { get; init; }
    public required int BarRows { get; init; }
    public required int BeatRows { get; init; }
    public required int StropheStrideRows { get; init; }
    public required int StropheCount { get; init; }
    public required int TsNum { get; init; }
    public required int TsDen { get; init; }
    public required TrackerRow[][] ChannelRows { get; init; }
    public required IReadOnlyList<IReadOnlyList<TrackerRow>> Patterns { get; init; }
    public required IReadOnlyList<IReadOnlyList<TrackerOrderEntry>> ChannelOrders { get; init; }
    public IReadOnlyList<int> ChannelLoopOrderIndices { get; init; } = [];
    public required int BasePatternLen { get; init; }
    public required double ReusePct { get; init; }
    public required IReadOnlyList<InstrumentDef> Instruments { get; init; }
    public required SongTables Tables { get; init; }
    public string? PatternOptimizationWarning { get; init; }

    public int TotalVoices => NumSids * 3;
    public double TotalSec => RowTimesSec is { Length: > 0 } rt
        ? rt[Math.Min(TotalRows, rt.Length - 1)]
        : TotalRows * SecPerRow;

    public double[]? RowTimesSec { get; init; }

    private sealed record RawTempoCache(int Multispeed, bool IsNtsc, RawTempoState[] States);
    private volatile RawTempoCache? _rawTempoCache;

    public int RowForTime(double sec)
    {
        if (TotalRows <= 0) return 0;
        if (RowTimesSec is { Length: > 1 } rt)
        {
            if (sec <= rt[0]) return 0;
            int hi = Math.Min(TotalRows, rt.Length - 1);
            if (sec >= rt[hi]) return TotalRows - 1;
            int idx = Array.BinarySearch(rt, 0, hi + 1, sec);
            if (idx < 0) idx = ~idx - 1;
            return Math.Clamp(idx, 0, TotalRows - 1);
        }
        if (SecPerRow <= 0) return 0;
        return Math.Clamp((int)(sec / SecPerRow), 0, TotalRows - 1);
    }

    public double TimeForRow(int row)
    {
        int r = Math.Max(0, row);
        if (RowTimesSec is { Length: > 0 } rt)
            return rt[Math.Min(r, rt.Length - 1)];
        return r * SecPerRow;
    }

    /// <summary>
    /// Computes the instantaneous live tempo in BPM around <paramref name="row"/>,
    /// averaging across the containing beat in <see cref="RowTimesSec"/> (absorbing
    /// 0x0E Funktempo alternation while tracking 0x0F tempo changes) and scaling
    /// by <paramref name="speedPct"/>. Returns 0 when timing metadata is unavailable.
    /// </summary>
    public double InstantBpm(int row, int speedPct = 100)
    {
        int bRows = Math.Max(1, BeatRows);
        double rowSec = SecPerRow;
        if (RowTimesSec is { Length: > 1 } rt && TotalRows > 0)
        {
            int maxEnd = Math.Min(TotalRows, rt.Length - 1);
            if (maxEnd >= 1)
            {
                int r = Math.Clamp(row, 0, maxEnd - 1);
                int spanStart = (r / bRows) * bRows;
                int spanEnd = Math.Min(spanStart + bRows, maxEnd);
                if (spanEnd <= spanStart)
                {
                    spanStart = Math.Max(0, maxEnd - 1);
                    spanEnd = maxEnd;
                }
                double dt = rt[spanEnd] - rt[spanStart];
                int count = spanEnd - spanStart;
                if (dt > 1e-6 && count > 0)
                    rowSec = dt / count;
            }
        }
        if (rowSec <= 1e-6) return 0.0;
        double speedScale = Math.Clamp(speedPct, 25, 400) / 100.0;
        return (60.0 / (rowSec * bRows)) * speedScale;
    }

    /// <summary>
    /// Returns the active GoatTracker 2 raw speed (ticks/row, or alternating Funktempo pair)
    /// at <paramref name="row"/> for the given engine rate (<paramref name="multispeed"/>, <paramref name="isNtsc"/>).
    /// </summary>
    public RawTempoState GetRawTempoAt(int row, int multispeed, bool isNtsc)
    {
        double frameHz = isNtsc ? 60.0 : 50.0;
        double tickHz = frameHz * (multispeed == 0 ? 0.5 : Math.Max(1, multispeed));
        if (TotalRows <= 0)
        {
            int fallback = SecPerRow > 1e-6 ? Math.Clamp((int)Math.Round(SecPerRow * tickHz), 2, 255) : 6;
            return new RawTempoState(fallback, 0);
        }

        var cache = _rawTempoCache;
        if (cache is null || cache.Multispeed != multispeed || cache.IsNtsc != isNtsc)
        {
            var states = new RawTempoState[TotalRows];
            int curTicks = SecPerRow > 1e-6 ? Math.Clamp((int)Math.Round(SecPerRow * tickHz), 2, 255) : 6;
            int funkL = curTicks;
            int funkR = 0;
            bool funkActive = false;
            bool seenTempoCmd = false;
            int bRows = Math.Max(1, BeatRows);
            int maxEnd = RowTimesSec is { Length: > 1 } rt0 ? Math.Min(TotalRows, rt0.Length - 1) : 0;

            for (int r = 0; r < TotalRows; r++)
            {
                for (int ch = 0; ch < ChannelRows.Length; ch++)
                {
                    var col = ChannelRows[ch];
                    if (r >= col.Length) continue;
                    var cell = col[r];
                    if (cell.Cmd == Gt2Constants.CmdFunkTempo && cell.Data > 0)
                    {
                        int idx = cell.Data - 1;
                        if (idx < Tables.StL.Count && idx < Tables.StR.Count
                            && Tables.StL[idx] >= 2 && Tables.StR[idx] >= 2)
                        {
                            funkL = Tables.StL[idx];
                            funkR = Tables.StR[idx];
                            funkActive = true;
                            seenTempoCmd = true;
                        }
                    }
                    else if (cell.Cmd == Gt2Constants.CmdSetTempo)
                    {
                        byte d = cell.Data;
                        if (d < 0x80)
                        {
                            if (d >= 2)
                            {
                                curTicks = d;
                                funkActive = false;
                                seenTempoCmd = true;
                            }
                            else if (Tables.StL.Count > 0 && Tables.StR.Count > 0
                                && Tables.StL[0] >= 2 && Tables.StR[0] >= 2)
                            {
                                funkL = Tables.StL[0];
                                funkR = Tables.StR[0];
                                funkActive = true;
                                seenTempoCmd = true;
                            }
                        }
                        else if (ch == 0)
                        {
                            int localT = d & 0x7F;
                            if (localT >= 2)
                            {
                                curTicks = localT;
                                funkActive = false;
                                seenTempoCmd = true;
                            }
                        }
                    }
                }

                if (!seenTempoCmd && RowTimesSec is { Length: > 1 } rt && maxEnd >= 1)
                {
                    int rr = Math.Clamp(r, 0, maxEnd - 1);
                    int spanStart = (rr / bRows) * bRows;
                    int spanEnd = Math.Min(spanStart + bRows, maxEnd);
                    if (spanEnd <= spanStart) { spanStart = Math.Max(0, maxEnd - 1); spanEnd = maxEnd; }
                    double dt = rt[spanEnd] - rt[spanStart];
                    int count = spanEnd - spanStart;
                    if (dt > 1e-6 && count > 0)
                    {
                        int est = Math.Clamp((int)Math.Round((dt / count) * tickHz), 2, 255);
                        states[r] = new RawTempoState(est, 0);
                        continue;
                    }
                }

                states[r] = funkActive ? new RawTempoState(funkL, funkR) : new RawTempoState(curTicks, 0);
            }

            cache = new RawTempoCache(multispeed, isNtsc, states);
            _rawTempoCache = cache;
        }

        return cache.States[Math.Clamp(row, 0, cache.States.Length - 1)];
    }

    public int BarForRow(int row)
    {
        int br = Math.Max(1, BarRows);
        return (Math.Max(0, row) / br) + 1;
    }

    public int StropheForRow(int row)
    {
        if (StropheCount <= 1 || StropheStrideRows <= 0) return 0;
        return Math.Clamp(Math.Max(0, row) / StropheStrideRows, 0, StropheCount - 1);
    }

    public TrackerOrderEntry? FindOrderEntryAtRow(int channel, int row)
    {
        if (channel < 0 || channel >= ChannelOrders.Count) return null;
        var list = ChannelOrders[channel];
        if (list.Count == 0) return null;
        int lo = 0, hi = list.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            var e = list[mid];
            if (row < e.StartRow) hi = mid - 1;
            else if (row >= e.EndRow) lo = mid + 1;
            else return e;
        }
        return list[^1];
    }

    public InstrumentDef? FindInstrument(int id)
    {
        if (id <= 0) return null;
        for (int i = 0; i < Instruments.Count; i++)
            if (Instruments[i].Id == id)
                return Instruments[i];
        return null;
    }

    /// <summary>Finds all (channel, orderEntry) occurrences of a given GT2 pattern ID across the song.</summary>
    public List<(int Channel, TrackerOrderEntry Entry)> FindPatternOccurrences(int patternId)
    {
        var result = new List<(int, TrackerOrderEntry)>();
        if (patternId < 0) return result;
        for (int ch = 0; ch < ChannelOrders.Count; ch++)
        {
            foreach (var entry in ChannelOrders[ch])
            {
                if (entry.PatternId == patternId)
                    result.Add((ch, entry));
            }
        }
        return result;
    }

    /// <summary>Counts how many note triggers each instrument ID has across all channels.</summary>
    public Dictionary<int, int> CountInstrumentTriggers()
    {
        var counts = new Dictionary<int, int>();
        for (int ch = 0; ch < ChannelRows.Length; ch++)
        {
            var rows = ChannelRows[ch];
            for (int r = 0; r < rows.Length; r++)
            {
                byte inst = rows[r].Inst;
                byte note = rows[r].Note;
                if (inst > 0 && note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                    counts[inst] = counts.TryGetValue(inst, out int c) ? c + 1 : 1;
            }
        }
        return counts;
    }

    /// <summary>Computes hardware-accurate GoatTracker 2 / C64 RAM, pattern, orderlist and table budgets.</summary>
    public TrackerBudgetMetrics ComputeBudgetMetrics(int? maxRamBytes = null)
    {
        int patBytes = 0;
        for (int i = 0; i < Patterns.Count; i++)
            patBytes += PatternOptimizer.EstimateGt2PackedBytes(Patterns[i]) + 2; // +2 bytes ptr table

        int orderTotal = 0;
        int orderPeak = 0;
        for (int ch = 0; ch < ChannelOrders.Count; ch++)
        {
            var list = ChannelOrders[ch];
            int chBytes = 2; // 0xFF + loop pos
            int prevTransp = 0;
            foreach (var e in list)
            {
                if (e.Transpose != prevTransp) { chBytes++; prevTransp = e.Transpose; }
                if (e.RepeatCount > 1) chBytes++;
                chBytes++; // pattern id
            }
            orderTotal += chBytes;
            if (chBytes > orderPeak) orderPeak = chBytes;
        }

        var usedInsts = CountInstrumentTriggers();
        // Also include instruments explicitly referenced in any row (even without a new note)
        var referencedWtPtrs = new HashSet<int>();
        var referencedPtPtrs = new HashSet<int>();
        var referencedFtPtrs = new HashSet<int>();
        for (int ch = 0; ch < ChannelRows.Length; ch++)
        {
            var col = ChannelRows[ch];
            for (int r = 0; r < col.Length; r++)
            {
                var cell = col[r];
                if (cell.Inst > 0 && !usedInsts.ContainsKey(cell.Inst))
                    usedInsts[cell.Inst] = 0;
                if (cell.Cmd == Gt2Constants.CmdSetWavePtr && cell.Data > 0) referencedWtPtrs.Add(cell.Data);
                else if (cell.Cmd == Gt2Constants.CmdSetPulsePtr && cell.Data > 0) referencedPtPtrs.Add(cell.Data);
                else if (cell.Cmd == Gt2Constants.CmdSetFilterPtr && cell.Data > 0) referencedFtPtrs.Add(cell.Data);
            }
        }

        int activeInsts = usedInsts.Count;
        int instBytes = activeInsts * 9; // 9 packed register bytes per GT2 instrument

        // Count only table rows actually reachable by used instruments & FX pointers (mirrors TablePruner)
        var usedWt = new HashSet<int>();
        var usedPt = new HashSet<int>();
        var usedFt = new HashSet<int>();
        var usedSt = new HashSet<int>();

        static void TraceTable(List<byte> left, List<byte> right, int startPtr, HashSet<int> visited)
        {
            int idx = startPtr;
            int guard = 0;
            while (idx >= 1 && idx <= left.Count && guard++ < 256)
            {
                if (!visited.Add(idx)) break;
                byte l = left[idx - 1];
                if (l == Gt2Constants.TableEndJump)
                {
                    int target = idx <= right.Count ? right[idx - 1] : 0;
                    if (target >= 1 && target <= left.Count && !visited.Contains(target))
                    {
                        idx = target;
                        continue;
                    }
                    break;
                }
                idx++;
            }
        }

        foreach (int instId in usedInsts.Keys)
        {
            var ins = FindInstrument(instId);
            if (ins is null) continue;
            if (ins.WtPtr > 0) TraceTable(Tables.WtL, Tables.WtR, ins.WtPtr, usedWt);
            if (ins.PtPtr > 0) TraceTable(Tables.PtL, Tables.PtR, ins.PtPtr, usedPt);
            if (ins.FtPtr > 0) TraceTable(Tables.FtL, Tables.FtR, ins.FtPtr, usedFt);
            if (ins.StPtr > 0) TraceTable(Tables.StL, Tables.StR, ins.StPtr, usedSt);
        }
        foreach (int p in referencedWtPtrs) TraceTable(Tables.WtL, Tables.WtR, p, usedWt);
        foreach (int p in referencedPtPtrs) TraceTable(Tables.PtL, Tables.PtR, p, usedPt);
        foreach (int p in referencedFtPtrs) TraceTable(Tables.FtL, Tables.FtR, p, usedFt);

        int wt = usedWt.Count;
        int pt = usedPt.Count;
        int ft = usedFt.Count;
        int st = usedSt.Count;
        int tableBytes = (wt + pt + ft + st) * 2;

        // Typical relocated GT2 player code footprint (1-SID ~1.3 KB, 2-SID ~1.9 KB, 3-SID ~2.4 KB)
        int playerOverhead = NumSids switch { 1 => 1320, 2 => 1900, _ => 2420 };
        int totalRam = playerOverhead + patBytes + orderTotal + instBytes + tableBytes;
        int targetRam = maxRamBytes is > 0 ? maxRamBytes.Value : Gt2Constants.DefaultStandaloneC64RamBytes;

        return new TrackerBudgetMetrics(
            PatternCount: Patterns.Count,
            MaxPatterns: Gt2Constants.MaxPatterns,
            PackedPatternBytes: patBytes,
            OrderTotalBytes: orderTotal,
            OrderPeakChannelBytes: orderPeak,
            MaxOrderBytes: Gt2Constants.MaxOrderBytes,
            ActiveInstrumentCount: activeInsts,
            MaxInstruments: Gt2Constants.MaxInstruments,
            WtRows: wt,
            PtRows: pt,
            FtRows: ft,
            StRows: st,
            MaxTableRows: Gt2Constants.MaxTableRows,
            PlayerOverheadBytes: playerOverhead,
            EstimatedTotalRamBytes: totalRam,
            TargetRamBytes: targetRam);
    }

    /// <summary>
    /// Computes the active SID chip filter state (mode, cutoff, resonance) at <paramref name="row"/>
    /// and detects whether 2+ voices on the same chip simultaneously request conflicting filter pointers.
    /// </summary>
    public ChipFilterState GetChipFilterStateAt(int chipIdx, int row)
    {
        int baseCh = chipIdx * 3;
        if (chipIdx < 0 || baseCh >= ChannelRows.Length || TotalRows <= 0)
            return new ChipFilterState("OFF", 0, 0, 0, false);

        int clampedRow = Math.Clamp(row, 0, TotalRows - 1);
        int activePtr = 0;
        byte voiceMask = 0;
        byte? cutoffOverride = null;

        // Scan backwards up to 32 rows to find the most recent filter activation on this chip
        int scanStart = Math.Max(0, clampedRow - 32);
        for (int r = scanStart; r <= clampedRow; r++)
        {
            for (int v = 0; v < 3 && baseCh + v < ChannelRows.Length; v++)
            {
                var cell = ChannelRows[baseCh + v][r];
                int cellPtr = -1;
                if (cell.Cmd == Gt2Constants.CmdStopFilter && cell.Data == 0)
                {
                    cellPtr = 0;
                    voiceMask &= (byte)~(1 << v);
                    cutoffOverride = null;
                }
                else if (cell.Cmd == Gt2Constants.CmdSetFilterPtr && cell.Data > 0)
                {
                    cellPtr = cell.Data;
                    voiceMask |= (byte)(1 << v);
                    cutoffOverride = null;
                }
                else if (cell.Inst > 0 && cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                {
                    var ins = FindInstrument(cell.Inst);
                    if (ins is { FtPtr: > 0 })
                    {
                        cellPtr = ins.FtPtr;
                        voiceMask |= (byte)(1 << v);
                        cutoffOverride = null;
                    }
                    else if (ins is not null)
                    {
                        voiceMask &= (byte)~(1 << v);
                    }
                }

                if (cell.Cmd == Gt2Constants.CmdSetFilterCutoff)
                    cutoffOverride = cell.Data;

                if (cellPtr >= 0)
                {
                    activePtr = cellPtr;
                }
            }
        }

        bool conflict = HasRowFilterConflict(baseCh, clampedRow);
        if (activePtr <= 0 || activePtr > Tables.FtL.Count)
            return new ChipFilterState("OFF", cutoffOverride ?? 0, 0, 0, conflict);

        string mode = "LP";
        byte cutoff = 0;
        byte res = 0;
        int idx = activePtr;
        int guard = 0;
        while (idx >= 1 && idx <= Tables.FtL.Count && guard++ < 8)
        {
            byte l = Tables.FtL[idx - 1];
            byte r = idx <= Tables.FtR.Count ? Tables.FtR[idx - 1] : (byte)0;
            if (l == Gt2Constants.TableEndJump) break;
            if (l >= 0x80)
            {
                mode = Gt2Formatter.FormatFilterMode(l);
                res = (byte)((r >> 4) & 0x0F);
            }
            else if (l == 0x00)
            {
                cutoff = r;
                break;
            }
            idx++;
        }

        if (cutoffOverride is byte ov)
            cutoff = ov;

        return new ChipFilterState(mode, cutoff, res, activePtr, conflict, voiceMask);
    }

    /// <summary>
    /// Returns the active master volume nibble (<c>0..15</c>) for <paramref name="chipIdx"/> at <paramref name="row"/>
    /// by scanning backwards for the most recent <see cref="Gt2Constants.CmdSetMasterVol"/> command on that chip's 3 voices.
    /// </summary>
    public (byte Vol, bool HasExplicitCmd) GetChipMasterVolAt(int chipIdx, int row)
    {
        int baseCh = chipIdx * 3;
        if (chipIdx < 0 || baseCh >= ChannelRows.Length || TotalRows <= 0)
            return (15, false);

        int clampedRow = Math.Clamp(row, 0, TotalRows - 1);
        for (int r = clampedRow; r >= 0; r--)
        {
            for (int v = 2; v >= 0; v--)
            {
                int ch = baseCh + v;
                if (ch >= ChannelRows.Length) continue;
                var cell = ChannelRows[ch][r];
                if (cell.Cmd == Gt2Constants.CmdSetMasterVol)
                    return ((byte)(cell.Data & 0x0F), true);
            }
        }
        return (15, false);
    }

    private bool HasRowFilterConflict(int baseCh, int row, int[]? activeInst = null)
    {
        if (row < 0 || row >= TotalRows || baseCh < 0 || baseCh >= ChannelRows.Length)
            return false;

        if (activeInst is null)
        {
            activeInst = new int[3];
            for (int v = 0; v < 3 && baseCh + v < ChannelRows.Length; v++)
            {
                for (int rPrev = row - 1; rPrev >= 0; rPrev--)
                {
                    byte instPrev = ChannelRows[baseCh + v][rPrev].Inst;
                    if (instPrev > 0)
                    {
                        activeInst[v] = instPrev;
                        break;
                    }
                }
            }
        }

        int firstNotePtr = 0;
        bool multiNoteConflict = false;
        int notePtrCount = 0;
        int noteVc0 = -1, noteVal0 = 0;
        int noteVc1 = -1, noteVal1 = 0;
        int noteVc2 = -1, noteVal2 = 0;

        int firstCmdPtr = 0;
        int winCmdPtr = 0;
        bool multiCmdConflict = false;
        int maxCmdVc = -1;

        for (int v = 0; v < 3 && baseCh + v < ChannelRows.Length; v++)
        {
            var cell = ChannelRows[baseCh + v][row];
            if (cell.Inst > 0)
                activeInst[v] = cell.Inst;
            int effInst = activeInst[v];

            if (cell.Cmd == Gt2Constants.CmdSetFilterPtr && cell.Data > 0)
            {
                if (firstCmdPtr == 0)
                    firstCmdPtr = cell.Data;
                else if (cell.Data != firstCmdPtr)
                    multiCmdConflict = true;
                winCmdPtr = cell.Data;
                maxCmdVc = v;
            }
            else if (effInst > 0
                     && cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
                     && cell.Cmd != Gt2Constants.CmdTonePorta)
            {
                var ins = FindInstrument(effInst);
                if (ins is { FtPtr: > 0 })
                {
                    if (firstNotePtr == 0)
                        firstNotePtr = ins.FtPtr;
                    else if (ins.FtPtr != firstNotePtr)
                        multiNoteConflict = true;
                    if (notePtrCount == 0) { noteVc0 = v; noteVal0 = ins.FtPtr; }
                    else if (notePtrCount == 1) { noteVc1 = v; noteVal1 = ins.FtPtr; }
                    else { noteVc2 = v; noteVal2 = ins.FtPtr; }
                    notePtrCount++;
                }
            }
        }

        bool noteOverwritesCmd = winCmdPtr > 0 && (
            (noteVc0 > maxCmdVc && noteVal0 != winCmdPtr) ||
            (noteVc1 > maxCmdVc && noteVal1 != winCmdPtr) ||
            (noteVc2 > maxCmdVc && noteVal2 != winCmdPtr));

        return multiCmdConflict || multiNoteConflict || noteOverwritesCmd;
    }

    /// <summary>
    /// Counts rows where 2+ voices on the same SID chip simultaneously trigger conflicting filter pointers.
    /// In GT2 c0->c1->c2 tick-0 order, a single chip-level 0x0A override placed at or after a single filtered
    /// voice's note-on (e.g. masked $D417 routing from FilterTimelineViterbi) is intentional and conflict-free.
    /// </summary>
    public int CountChipFilterConflicts(int chipIdx)
    {
        int baseCh = chipIdx * 3;
        if (chipIdx < 0 || baseCh >= ChannelRows.Length) return 0;
        int conflicts = 0;
        var activeInst = new int[3];
        for (int r = 0; r < TotalRows; r++)
        {
            if (HasRowFilterConflict(baseCh, r, activeInst))
                conflicts++;
        }
        return conflicts;
    }

    /// <summary>
    /// Estimates C64 rasterlines consumed per video frame by the GoatTracker 2 player
    /// from active voice channels, chip filter usage, modulation tables, and multispeed.
    /// </summary>
    public C64RasterEstimate EstimateRasterTime(int multispeed, bool isNtsc = false)
    {
        int frameLines = isNtsc ? 263 : 312;
        int callsPerFrame = multispeed == 0 ? 1 : Math.Clamp(multispeed, 1, 8);
        int baseLinesPerCall = NumSids switch { 1 => 10, 2 => 16, _ => 22 };

        int activeChannels = 0;
        int activeFilterChips = 0;
        for (int chip = 0; chip < NumSids; chip++)
        {
            bool chipUsesFilter = false;
            int baseCh = chip * 3;
            for (int v = 0; v < 3; v++)
            {
                int ch = baseCh + v;
                if (ch >= ChannelRows.Length)
                    break;
                var rows = ChannelRows[ch];
                bool chActive = false;
                int activeInst = 0;
                for (int r = 0; r < rows.Length; r++)
                {
                    var cell = rows[r];
                    if (cell.Inst > 0)
                        activeInst = cell.Inst;

                    bool hasNoteOrGate = (cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                        || cell.Note == Gt2Constants.NoteKeyOff
                        || cell.Note == Gt2Constants.NoteKeyOn;
                    if (hasNoteOrGate || cell.Cmd != Gt2Constants.CmdNone || cell.Data != 0)
                        chActive = true;

                    if ((cell.Cmd == Gt2Constants.CmdSetFilterPtr && cell.Data > 0)
                        || (cell.Cmd == Gt2Constants.CmdStopFilter && cell.Data > 0))
                    {
                        chipUsesFilter = true;
                    }
                    else if (!chipUsesFilter && cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax && activeInst > 0)
                    {
                        var ins = FindInstrument(activeInst);
                        if (ins is { FtPtr: > 0 })
                            chipUsesFilter = true;
                    }
                }
                if (chActive)
                    activeChannels++;
            }
            if (chipUsesFilter)
                activeFilterChips++;
        }

        if (activeFilterChips == 0 && Tables.FtL.Count > 0)
            activeFilterChips = 1;

        int modLines = (Tables.PtL.Count > 0 ? 3 : 0) + (Tables.WtL.Count > 0 ? 2 : 0);
        int linesPerCall = baseLinesPerCall + activeChannels * 3 + activeFilterChips * 5 + modLines;

        int est = multispeed == 0
            ? Math.Max(1, linesPerCall / 2)
            : Math.Clamp(linesPerCall * callsPerFrame, 1, frameLines * 8);
        double pct = Math.Min(100.0, (est / (double)frameLines) * 100.0);
        return new C64RasterEstimate(est, frameLines, pct, callsPerFrame);
    }

    /// <summary>Computes a concise live SID register snapshot ($D404/$D405/$D406 + chip filter) for one voice at <paramref name="row"/>.</summary>
    public VoiceRegisterSummary GetVoiceRegisterSummaryAt(int ch, int row)
    {
        if (ch < 0 || ch >= ChannelRows.Length || TotalRows <= 0)
            return new VoiceRegisterSummary(ch, "···", 0, 0, 0, false, "OFF");

        int clamped = Math.Clamp(row, 0, TotalRows - 1);
        var col = ChannelRows[ch];
        byte activeNote = Gt2Constants.NoteRest;
        int activeInst = 0;
        bool gate = false;
        byte srOverride = 0;
        bool hasSrOv = false;

        int scanStart = Math.Max(0, clamped - 64);
        for (int r = scanStart; r <= clamped; r++)
        {
            var c = col[r];
            if (c.Inst > 0) activeInst = c.Inst;
            if (c.Note == Gt2Constants.NoteKeyOff) { gate = false; }
            else if (c.Note == Gt2Constants.NoteKeyOn) { gate = true; }
            else if (c.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
            {
                activeNote = c.Note;
                gate = true;
                hasSrOv = false;
            }
            if (c.Cmd == Gt2Constants.CmdSetSr) { srOverride = c.Data; hasSrOv = true; }
        }

        var ins = FindInstrument(activeInst);
        byte wave = ins is not null && ins.WtPtr > 0 && ins.WtPtr <= Tables.WtL.Count
            ? Tables.WtL[ins.WtPtr - 1]
            : (ins?.FirstWave ?? 0);
        byte ad = ins?.Ad ?? 0;
        byte sr = hasSrOv ? srOverride : (ins?.Sr ?? 0);
        var filt = GetChipFilterStateAt(ch / 3, clamped);
        string fTag = filt.FilterPtr > 0 ? $"{filt.Mode} ${filt.Cutoff:X2}" : "OFF";

        return new VoiceRegisterSummary(ch, Gt2Formatter.FormatNote(activeNote), wave, ad, sr, gate, fTag);
    }

    /// <summary>Builds a complete snapshot from allocated channel rows, optimizing GT2 patterns &amp; orderlists.</summary>
    public static PreviewTrackerSnapshot Build(
        TrackerRow[][] chRows,
        int totalRows,
        double secPerRow,
        int barRows,
        int beatRows,
        int stropheStrideRows,
        int stropheCount,
        int tsNum,
        int tsDen,
        int numSids,
        IReadOnlyList<SidChipModel> chipModels,
        List<InstrumentDef> instruments,
        SongTables tables,
        int? overridePatternLen = null,
        double[]? rowTimesSec = null,
        int?[]? channelPatternLens = null)
    {
        int voices = Math.Clamp(numSids, 1, 3) * 3;
        var clonedRows = new TrackerRow[voices][];
        var chRowsList = new List<List<TrackerRow>>(voices);
        for (int ch = 0; ch < voices; ch++)
        {
            var src = ch < chRows.Length ? chRows[ch] : [];
            var dst = new TrackerRow[Math.Max(totalRows, src.Length)];
            for (int r = 0; r < dst.Length; r++)
                dst[r] = r < src.Length ? src[r] : new TrackerRow { Note = Gt2Constants.NoteRest };
            clonedRows[ch] = dst;
            chRowsList.Add(new List<TrackerRow>(dst));
        }

        List<IReadOnlyList<TrackerRow>> patternsOut = [];
        List<IReadOnlyList<TrackerOrderEntry>> ordersOut = [];
        List<int> loopIndicesOut = [];
        int basePlen = Math.Clamp(barRows > 0 ? barRows : 16, 4, 128);
        double reusePct = 0.0;
        string? patternOptimizationWarning = null;

        try
        {
            if (totalRows > 0)
            {
                var (patterns, chOrders, bestCand, reuse) = PatternOptimizer.OptimizePatternsAndOrderlists(
                    chRowsList, totalRows, overridePatternLen, instruments, tables, channelPatternLens);
                patternsOut = patterns.Select(p => (IReadOnlyList<TrackerRow>)p.ToArray()).ToList();
                basePlen = bestCand;
                reusePct = reuse;
                for (int ch = 0; ch < voices; ch++)
                {
                    var rawOrd = ch < chOrders.Count ? chOrders[ch] : [];
                    var (entries, loopIdx) = DecodeOrderListWithLoop(rawOrd, patternsOut);
                    ordersOut.Add(entries);
                    loopIndicesOut.Add(loopIdx);
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            patternOptimizationWarning = ex.Message;
            System.Diagnostics.Trace.TraceWarning($"[TrackerSnapshot] Pattern optimization fallback: {ex.Message}");
            patternsOut = [];
            ordersOut = [];
            loopIndicesOut = [];
            for (int ch = 0; ch < voices; ch++)
            {
                ordersOut.Add([]);
                loopIndicesOut.Add(0);
            }
        }

        while (ordersOut.Count < voices)
            ordersOut.Add([]);
        while (loopIndicesOut.Count < voices)
            loopIndicesOut.Add(0);

        return new PreviewTrackerSnapshot
        {
            NumSids = Math.Clamp(numSids, 1, 3),
            ChipModels = chipModels.ToArray(),
            TotalRows = totalRows,
            SecPerRow = secPerRow,
            RowTimesSec = rowTimesSec,
            BarRows = Math.Max(1, barRows),
            BeatRows = Math.Max(1, beatRows),
            StropheStrideRows = Math.Max(0, stropheStrideRows),
            StropheCount = Math.Max(1, stropheCount),
            TsNum = tsNum,
            TsDen = tsDen,
            ChannelRows = clonedRows,
            Patterns = patternsOut,
            ChannelOrders = ordersOut,
            ChannelLoopOrderIndices = loopIndicesOut,
            BasePatternLen = basePlen,
            ReusePct = reusePct,
            Instruments = instruments.ToArray(),
            Tables = tables,
            PatternOptimizationWarning = patternOptimizationWarning,
        };
    }

    /// <summary>Builds a complete snapshot directly from a user-edited <see cref="MutableArrangementData"/> without running <see cref="PatternOptimizer"/>.</summary>
    public static PreviewTrackerSnapshot BuildFromArrangement(
        MutableArrangementData arrangement,
        TrackerRow[][] chRows,
        int totalRows,
        double secPerRow,
        int barRows,
        int beatRows,
        int stropheStrideRows,
        int stropheCount,
        int tsNum,
        int tsDen,
        int numSids,
        IReadOnlyList<SidChipModel> chipModels,
        List<InstrumentDef> instruments,
        SongTables tables,
        double[]? rowTimesSec = null)
    {
        ArgumentNullException.ThrowIfNull(arrangement);
        int voices = Math.Clamp(numSids, 1, 3) * 3;
        int effTotalRows = Math.Max(1, totalRows);
        var clonedRows = new TrackerRow[voices][];
        for (int ch = 0; ch < voices; ch++)
        {
            var src = ch < chRows.Length ? chRows[ch] : [];
            var dst = new TrackerRow[Math.Max(effTotalRows, src.Length)];
            for (int r = 0; r < dst.Length; r++)
                dst[r] = r < src.Length ? src[r] : TrackerRow.Empty;
            clonedRows[ch] = dst;
        }

        var patternsOut = arrangement.Patterns
            .Select(p => (IReadOnlyList<TrackerRow>)p.ToTrackerRows().ToArray())
            .ToList();

        var ordersOut = new List<IReadOnlyList<TrackerOrderEntry>>(voices);
        var loopIndicesOut = new List<int>(voices);
        int totalInstances = 0;

        for (int ch = 0; ch < voices; ch++)
        {
            if (ch < arrangement.ChannelOrders.Count)
            {
                var chOrd = arrangement.ChannelOrders[ch];
                var entries = new List<TrackerOrderEntry>(chOrd.Slots.Count);
                int curRow = 0;
                for (int s = 0; s < chOrd.Slots.Count; s++)
                {
                    var slot = chOrd.Slots[s];
                    int pid = slot.PatternId;
                    int plen = pid >= 0 && pid < patternsOut.Count
                        ? Math.Max(1, patternsOut[pid].Count)
                        : Math.Max(1, barRows);
                    int rep = Math.Clamp(slot.RepeatCount, 1, 16);
                    int transp = Math.Clamp(slot.Transpose, -16, 14);
                    var entry = new TrackerOrderEntry(s, pid, curRow, plen, rep, transp);
                    entries.Add(entry);
                    curRow += entry.TotalRows;
                    totalInstances++;
                }
                ordersOut.Add(entries);
                loopIndicesOut.Add(Math.Clamp(chOrd.LoopOrderIndex, 0, Math.Max(0, entries.Count - 1)));
            }
            else
            {
                ordersOut.Add([]);
                loopIndicesOut.Add(0);
            }
        }

        int basePlen = patternsOut.Count > 0
            ? Math.Clamp(MusicMath.RoundToInt(patternsOut.Average(p => p.Count)), 1, Gt2Constants.MaxPatternRows)
            : Math.Clamp(barRows > 0 ? barRows : 16, 4, Gt2Constants.MaxPatternRows);
        double reusePct = totalInstances > 0
            ? Math.Max(0.0, (1.0 - (patternsOut.Count / (double)totalInstances)) * 100.0)
            : 0.0;

        return new PreviewTrackerSnapshot
        {
            NumSids = Math.Clamp(numSids, 1, 3),
            ChipModels = chipModels.ToArray(),
            TotalRows = effTotalRows,
            SecPerRow = secPerRow,
            RowTimesSec = rowTimesSec,
            BarRows = Math.Max(1, barRows),
            BeatRows = Math.Max(1, beatRows),
            StropheStrideRows = Math.Max(0, stropheStrideRows),
            StropheCount = Math.Max(1, stropheCount),
            TsNum = tsNum,
            TsDen = tsDen,
            ChannelRows = clonedRows,
            Patterns = patternsOut,
            ChannelOrders = ordersOut,
            ChannelLoopOrderIndices = loopIndicesOut,
            BasePatternLen = basePlen,
            ReusePct = reusePct,
            Instruments = instruments.ToArray(),
            Tables = tables,
        };
    }

    public static (List<TrackerOrderEntry> Entries, int LoopOrderIndex) DecodeOrderListWithLoop(
        byte[] rawOrder,
        IReadOnlyList<IReadOnlyList<TrackerRow>> patterns)
    {
        var result = new List<TrackerOrderEntry>();
        var entryByteRanges = new List<(int StartByte, int EndByte)>();
        int curRow = 0;
        int curTransp = 0;
        int nextRepeat = 1;
        int orderIdx = 0;
        int entryStartByte = -1;
        int loopByteOffset = 0;
        bool hasLoopByte = false;

        for (int i = 0; i < rawOrder.Length; i++)
        {
            byte b = rawOrder[i];
            if (b == 0xFF)
            {
                if (i + 1 < rawOrder.Length)
                {
                    loopByteOffset = rawOrder[i + 1];
                    hasLoopByte = true;
                }
                break;
            }
            if (b is >= 0xD0 and <= 0xDF)
            {
                if (entryStartByte < 0) entryStartByte = i;
                nextRepeat = (b - 0xD0) + 1;
                continue;
            }
            if (b is >= 0xE0 and <= 0xFE)
            {
                if (entryStartByte < 0) entryStartByte = i;
                curTransp = b - 0xF0;
                continue;
            }

            int startByte = entryStartByte >= 0 ? entryStartByte : i;
            entryStartByte = -1;
            int pid = b;
            int plen = pid >= 0 && pid < patterns.Count ? Math.Max(1, patterns[pid].Count) : 16;
            var entry = new TrackerOrderEntry(orderIdx++, pid, curRow, plen, nextRepeat, curTransp);
            result.Add(entry);
            entryByteRanges.Add((startByte, i));
            curRow += entry.TotalRows;
            nextRepeat = 1;
        }

        int loopIdx = 0;
        if (hasLoopByte && entryByteRanges.Count > 0)
        {
            int matched = -1;
            for (int e = 0; e < entryByteRanges.Count; e++)
            {
                if (loopByteOffset >= entryByteRanges[e].StartByte && loopByteOffset <= entryByteRanges[e].EndByte)
                {
                    matched = e;
                    break;
                }
            }
            loopIdx = matched >= 0
                ? matched
                : (loopByteOffset > entryByteRanges[^1].EndByte ? entryByteRanges.Count - 1 : 0);
        }
        return (result, loopIdx);
    }

    public static List<TrackerOrderEntry> DecodeOrderList(
        byte[] rawOrder,
        IReadOnlyList<IReadOnlyList<TrackerRow>> patterns)
        => DecodeOrderListWithLoop(rawOrder, patterns).Entries;
}

/// <summary>Human-readable GoatTracker 2 cell and FX formatters for the modern Tracker UI.</summary>
public static class Gt2Formatter
{
    private static readonly string[] NoteNames = ["C-", "C#", "D-", "D#", "E-", "F-", "F#", "G-", "G#", "A-", "A#", "B-"];

    public static string FormatNote(byte gt2Note, int transpose = 0)
    {
        if (gt2Note == Gt2Constants.NoteRest) return "···";
        if (gt2Note == Gt2Constants.NoteKeyOff) return "===";
        if (gt2Note == Gt2Constants.NoteKeyOn) return "+++";
        if (gt2Note < Gt2Constants.NoteMin || gt2Note > Gt2Constants.NoteMax) return "···";
        int idx = Math.Clamp((gt2Note - Gt2Constants.NoteMin) + transpose, 0, 95);
        int oct = idx / 12;
        int semi = idx % 12;
        return $"{NoteNames[semi]}{oct}";
    }

    public static string FormatInst(byte inst) => inst == 0 ? "··" : $"{inst:X2}";

    public static string FormatInstShort(InstrumentDef? ins, byte instId)
    {
        if (instId == 0) return "··";
        if (ins is null || string.IsNullOrWhiteSpace(ins.Name)) return $"#{instId:X2}";
        string name = ins.Name.Trim();
        int slash = name.IndexOf('/');
        if (slash > 1) name = name[..slash].Trim();
        int plus = name.IndexOf('+');
        if (plus > 2 && name.Length > 9) name = name[..plus].Trim();
        return name.Length > 8 ? name[..8] : name;
    }

    public static string FormatCmd(byte cmd, byte data) => cmd switch
    {
        0 when data == 0 => "···",
        Gt2Constants.CmdNoteDelay => $"G{data:X2}",
        Gt2Constants.CmdNoteCut => $"S{data:X2}",
        _ => $"{cmd:X1}{data:X2}",
    };

    public static bool TryParseFxHex(string? hex, out byte cmd, out byte data)
    {
        cmd = 0;
        data = 0;
        if (string.IsNullOrWhiteSpace(hex) || hex.Length != 3)
            return false;
        char c = char.ToUpperInvariant(hex[0]);
        if (c == 'G')
            cmd = Gt2Constants.CmdNoteDelay;
        else if (c == 'S')
            cmd = Gt2Constants.CmdNoteCut;
        else if (!byte.TryParse(hex.AsSpan(0, 1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out cmd))
            return false;
        return byte.TryParse(hex.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out data);
    }

    public static string FormatCmdShort(byte cmd, byte data)
    {
        if (cmd == 0 && data == 0) return "···";
        if (cmd == Gt2Constants.CmdArpeggio) return $"Arp {(data >> 4) & 0xF:X1}/{data & 0xF:X1}";
        return cmd switch
        {
            Gt2Constants.CmdPortaUp => $"Up {data:X2}",
            Gt2Constants.CmdPortaDown => $"Dn {data:X2}",
            Gt2Constants.CmdTonePorta => data == 0 ? "Legato" : $"Prt {data:X2}",
            Gt2Constants.CmdVibrato => $"Vib {(data >> 4) & 0xF:X1}/{data & 0xF:X1}",
            Gt2Constants.CmdSetAd => $"AD {(data >> 4) & 0xF:X1}/{data & 0xF:X1}",
            Gt2Constants.CmdSetSr => $"SR {(data >> 4) & 0xF:X1}/{data & 0xF:X1}",
            Gt2Constants.CmdSetWave => $"Wav {data:X2}",
            Gt2Constants.CmdSetWavePtr => $"WT ${data:X2}",
            Gt2Constants.CmdSetPulsePtr => $"PT ${data:X2}",
            Gt2Constants.CmdSetFilterPtr => $"Flt ${data:X2}",
            Gt2Constants.CmdStopFilter => data == 0 ? "FltOff" : $"Flt {data:X2}",
            Gt2Constants.CmdSetFilterCutoff => $"Cut ${data:X2}",
            Gt2Constants.CmdSetMasterVol => $"Vol {data:X2}",
            Gt2Constants.CmdFunkTempo => $"Fnk {data:X2}",
            Gt2Constants.CmdSetTempo => $"Tpo {data:D2}",
            Gt2Constants.CmdNoteDelay => $"Dly {data:X2}",
            Gt2Constants.CmdNoteCut => $"NCut {data:X2}",
            _ => $"{cmd:X1}{data:X2}",
        };
    }

    public static string FormatTranspose(int transpose)
        => transpose == 0 ? "" : (transpose > 0 ? $"+{transpose}" : $"{transpose}");

    public static string DescribeCmd(byte cmd, byte data)
    {
        if (cmd == 0 && data == 0) return "";
        if (cmd == Gt2Constants.CmdArpeggio) return $"Inline Arpeggio · +{(data >> 4) & 0xF}/+{data & 0xF} st";
        return cmd switch
        {
            Gt2Constants.CmdPortaUp => $"Slide Up · Speed ${data:X2}",
            Gt2Constants.CmdPortaDown => $"Slide Down · Speed ${data:X2}",
            Gt2Constants.CmdTonePorta => $"Tone Portamento · Speed ${data:X2}",
            Gt2Constants.CmdVibrato => $"Vibrato · Speed {(data >> 4) & 0xF:X1} / Depth {data & 0xF:X1}",
            Gt2Constants.CmdSetAd => $"Set Attack/Decay · A={(data >> 4) & 0xF:X1} D={data & 0xF:X1}",
            Gt2Constants.CmdSetSr => $"Set Sustain/Release · S={(data >> 4) & 0xF:X1} R={data & 0xF:X1}",
            Gt2Constants.CmdSetWave => $"Set Wave · ${data:X2}",
            Gt2Constants.CmdSetWavePtr => $"Wavetable Ptr · ${data:X2}",
            Gt2Constants.CmdSetPulsePtr => $"Pulsetable Ptr · ${data:X2}",
            Gt2Constants.CmdSetFilterPtr => $"Filtertable Ptr · ${data:X2}",
            Gt2Constants.CmdStopFilter => $"Filter Control · ${data:X2}",
            Gt2Constants.CmdSetFilterCutoff => $"Set Filter Cutoff · ${data:X2}",
            Gt2Constants.CmdSetMasterVol => $"Master Vol / Pan · ${data:X2}",
            Gt2Constants.CmdFunkTempo => $"Funk Tempo · ${data:X2}",
            Gt2Constants.CmdSetTempo => $"Tempo · {data} ticks/row",
            Gt2Constants.CmdNoteDelay => $"Note Delay · {data} ticks",
            Gt2Constants.CmdNoteCut => $"Note Cut · {data} ticks",
            _ => $"FX {cmd:X1}{data:X2}",
        };
    }

    public static string FormatWaveShort(byte wave)
    {
        if (wave == 0) return "—";
        var parts = new List<string>(4);
        if ((wave & Gt2Constants.WaveTri) != 0) parts.Add("TRI");
        if ((wave & Gt2Constants.WaveSaw) != 0) parts.Add("SAW");
        if ((wave & Gt2Constants.WavePulse) != 0) parts.Add("PUL");
        if ((wave & Gt2Constants.WaveNoise) != 0) parts.Add("NOI");
        if ((wave & Gt2Constants.WaveRingMod) != 0) parts.Add("RNG");
        if ((wave & Gt2Constants.WaveSync) != 0) parts.Add("SYN");
        return parts.Count > 0 ? string.Join("+", parts) : $"${wave:X2}";
    }

    public static string FormatFilterMode(byte modeByte)
    {
        byte hi = (byte)(modeByte & 0xF0);
        return hi switch
        {
            Gt2Constants.FilterLp => "LP",
            Gt2Constants.FilterBp => "BP",
            Gt2Constants.FilterLpBp => "LP+BP",
            Gt2Constants.FilterHp => "HP",
            Gt2Constants.FilterLpHp => "LP+HP",
            Gt2Constants.FilterBpHp => "BP+HP",
            Gt2Constants.FilterLpBpHp => "LP+BP+HP",
            _ => "OFF",
        };
    }
}
