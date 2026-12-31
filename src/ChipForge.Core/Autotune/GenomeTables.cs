using System.Text;

namespace ChipForge.Core.Autotune;

/// <summary>
/// Per-song table emission context with content-based deduplication caches for
/// GoatTracker 2 WTBL, PTBL, FTBL, and STBL entries.
/// </summary>
public sealed class TableEmitter
{
    private readonly Dictionary<string, int> _wtCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _ptCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _ftCache = new(StringComparer.Ordinal);
    private readonly Dictionary<(byte L, byte R), int> _stCache = new();

    public TableEmitter()
    {
    }

    public TableEmitter(SongTables? seedTables)
    {
        if (seedTables is null)
            return;

        int stCount = Math.Min(seedTables.StL.Count, seedTables.StR.Count);
        for (int i = 0; i < stCount; i++)
        {
            _stCache.TryAdd((seedTables.StL[i], seedTables.StR[i]), i + 1);
        }
    }

    /// <summary>
    /// Appends the genome's wavetable rows verbatim (up to 16 rows including 0xF1..0xF7 commands)
    /// and a trailing 0xFF jump/stop row, returning the 1-based WTBL pointer.
    /// </summary>
    public unsafe int AppendWavetable(SongTables tables, in NativeSidGenome g)
    {
        NativeSidGenome genome = g;
        int wtLen = Math.Clamp((int)genome.WtLen, 1, 16);
        int? loopOffset = (genome.WtLoop >= 0 && genome.WtLoop < wtLen) ? genome.WtLoop : null;

        var rows = new List<(byte W, byte N)>(wtLen);
        if (genome.WtLen == 0)
        {
            rows.Add((0x41, 0x00));
            loopOffset = null;
        }
        else
        {
            bool hasPitchLogic = false;
            if (loopOffset is not null)
            {
                for (int i = 0; i < wtLen; i++)
                {
                    byte w = genome.WtWave[i];
                    byte n = genome.WtNote[i];
                    if (w is 0xF1 or 0xF2 or 0xF3 || (w < 0xF0 && n != 0x00 && n != 0x80))
                    {
                        hasPitchLogic = true;
                        break;
                    }
                }
            }
            for (int i = 0; i < wtLen; i++)
            {
                byte w = genome.WtWave[i];
                byte n = genome.WtNote[i];
                if (loopOffset is { } ls && !hasPitchLogic && i >= ls && w < 0xF0 && n == 0x00)
                {
                    // Pure waveform/shimmer/re-gate loop: use 0x80 ("unchanged") so GT2 never
                    // resets ch.freq / ch.vibtime on every loop cycle (eliminates 66.7 Hz FM rattle).
                    n = 0x80;
                }
                if (w is 0xF1 or 0xF2 && n > 0)
                {
                    // GT2 WTBL 0xF1/0xF2 takes a 1-based STBL pointer (0x00 = stop);
                    // allocate/reuse a deduplicated (0x00, speed) STBL row so TablePruner
                    // and the 6502 player preserve the exact portamento speed.
                    int stPtr = AppendPortamentoSpeedRow(tables, n);
                    n = (byte)Math.Clamp(stPtr, 0, Gt2Constants.MaxTableRows);
                }
                rows.Add((w, n));
            }
        }

        string key = BuildTableKey(rows, loopOffset);
        if (_wtCache.TryGetValue(key, out int cached))
            return cached;

        int startPtr = tables.WtL.Count + 1;
        foreach (var (w, n) in rows)
        {
            tables.WtL.Add(w);
            tables.WtR.Add(n);
        }

        tables.AppendWtJump(loopOffset is { } lo ? startPtr + lo : 0);

        _wtCache[key] = startPtr;
        return startPtr;
    }

    /// <summary>
    /// Appends pulse table rows reproducing Rust <c>build_temp_ptbl_static</c> byte-for-byte
    /// (initial PW row, optional attack ramp, optional full-tick symmetric LFO + loop target),
    /// returning the 1-based PTBL pointer.
    /// </summary>
    public unsafe int AppendPulseTable(SongTables tables, in NativeSidGenome g)
    {
        List<(byte L, byte R)> rows;
        int? loopOffset = null;
        if (g.PtLen > 0)
        {
            int len = Math.Clamp((int)g.PtLen, 1, 16);
            rows = new List<(byte L, byte R)>(len);
            for (int i = 0; i < len; i++)
                rows.Add((g.PtL[i], g.PtR[i]));
            if (g.PtLoop >= 0 && g.PtLoop < len)
                loopOffset = g.PtLoop;
        }
        else
        {
            ushort pwInit = (ushort)(g.PtInit & 0x0FFF);
            rows = new List<(byte L, byte R)>(4)
            {
                ((byte)(0x80 | ((pwInit >> 8) & 0x0F)), (byte)(pwInit & 0xFF))
            };

            int lfoTargetOffset = 1; // 0-based index of first LFO row (1 without attack, 2 with attack)
            if (g.PtAttTicks > 0 && g.PtAttDelta != 0)
            {
                byte attTicks = Math.Clamp(g.PtAttTicks, (byte)1, (byte)127);
                byte attDelta = unchecked((byte)g.PtAttDelta);
                rows.Add((attTicks, attDelta));
                lfoTargetOffset = 2;
            }

            byte lfoSpeed = Math.Min(g.PtLfoSpeed, (byte)127);
            byte lfoTicks = Math.Min(g.PtLfoTicks, (byte)127);
            if (lfoSpeed > 0 && lfoTicks >= 2)
            {
                rows.Add((lfoTicks, lfoSpeed));
                rows.Add((lfoTicks, (byte)((256 - lfoSpeed) & 0xFF)));
                loopOffset = lfoTargetOffset;
            }
        }

        string key = BuildTableKey(rows, loopOffset);
        if (_ptCache.TryGetValue(key, out int cached))
            return cached;

        int startPtr = tables.PtL.Count + 1;
        foreach (var (l, r) in rows)
        {
            tables.PtL.Add(l);
            tables.PtR.Add(r);
        }

        tables.AppendPtJump(loopOffset is { } lo ? startPtr + lo : 0);

        _ptCache[key] = startPtr;
        return startPtr;
    }

    /// <summary>
    /// Appends filter program rows reproducing Rust <c>build_temp_ftbl_static</c> byte-for-byte
    /// (mode/res/mask header, initial cutoff, optional env start/ticks/step or env_delta, optional LFO + loop target).
    /// Returns 0 when <paramref name="f"/> is disabled.
    /// </summary>
    public unsafe int AppendFilterProgram(SongTables tables, in NativeFilterSpec f, bool is6581 = false, int midiPitch = 60)
    {
        if (f.FiltEnabled == 0)
            return 0;

        if (f.FtLen > 0)
        {
            int len = Math.Clamp((int)f.FtLen, 1, 16);
            byte ftCutFloor = is6581 ? (byte)0x34 : (byte)0x04;
            bool applyKt = (f.FiltRes >> 4) > 0 && midiPitch != 60;
            var rawRows = new List<(byte L, byte R)>(len);
            int? loopIdx = (f.FtLoop >= 0 && f.FtLoop < len) ? f.FtLoop : null;
            int? curCut = null;
            bool loopStartsWithReset = false;
            bool loopAnyReset = false;
            bool loopSweepBeforeReset = false;
            int loopNetDelta = 0;
            for (int i = 0; i < len; i++)
            {
                byte l = f.FtL[i];
                byte r = f.FtR[i];
                bool inLoop = loopIdx.HasValue && i >= loopIdx.Value;
                if (l == 0x00)
                {
                    if (applyKt)
                    {
                        r = Math.Clamp(r, ftCutFloor, (byte)0xFF);
                        r = GenomeTables.ApplyFilterKeytrack(r, midiPitch, f.FiltRes, is6581);
                    }
                    curCut = r;
                    if (inLoop)
                    {
                        loopAnyReset = true;
                        if (!loopSweepBeforeReset)
                            loopStartsWithReset = true;
                    }
                    rawRows.Add((0x00, r));
                }
                else if (l >= 0x01 && l <= 0x7F && r != 0x00)
                {
                    if (inLoop && !loopStartsWithReset)
                        loopSweepBeforeReset = true;
                    if (curCut.HasValue)
                    {
                        int step = unchecked((sbyte)r);
                        int maxTicks = step > 0
                            ? (0xFF - curCut.Value) / step
                            : (curCut.Value - ftCutFloor) / (-step);
                        int safeTicks = Math.Min((int)l, Math.Max(maxTicks, 0));
                        if (safeTicks > 0)
                        {
                            curCut = curCut.Value + safeTicks * step;
                            rawRows.Add(((byte)safeTicks, r));
                            if (inLoop)
                                loopNetDelta += safeTicks * step;
                        }
                        else
                        {
                            // Zero-step hold preserves row count and ft_loop indices without wrapping.
                            rawRows.Add((l, 0x00));
                        }
                    }
                    else
                    {
                        rawRows.Add((l, r));
                        if (inLoop)
                            loopNetDelta += l * unchecked((sbyte)r);
                    }
                }
                else
                {
                    // Mode/res rows (>= 0x80) without a following 0x00 keep prior filt_cutoff in exec_ftbl.
                    rawRows.Add((l, r));
                }
            }
            int? rawLoop = (loopIdx.HasValue && (loopStartsWithReset || (!loopAnyReset && loopNetDelta == 0)))
                ? loopIdx
                : null;
            string rawKey = BuildTableKey(rawRows, rawLoop);
            if (_ftCache.TryGetValue(rawKey, out int rawCached))
                return rawCached;
            int rawStart = tables.FtL.Count + 1;
            foreach (var (l, r) in rawRows)
            {
                tables.FtL.Add(l);
                tables.FtR.Add(r);
            }
            tables.AppendFtJump(rawLoop is { } rlo ? rawStart + rlo : 0);
            _ftCache[rawKey] = rawStart;
            return rawStart;
        }

        byte fMode = (byte)(f.FiltMode & 0xF0);
        if (fMode == 0)
            fMode = Gt2Constants.FilterLp;
        else
            fMode |= 0x80;

        byte fRes = (byte)(f.FiltRes & 0x0F);
        byte fMask = (byte)(f.FiltVoiceMask & 0x0F);

        byte cutFloor = is6581 ? (byte)0x34 : (byte)0x04;
        byte fCut = Math.Clamp(
            GenomeTables.ApplyFilterKeytrack(Math.Clamp(f.FiltCutoff, cutFloor, (byte)0xFF), midiPitch, f.FiltRes, is6581),
            cutFloor,
            (byte)0xFF);
        byte resMask = (byte)((fRes << 4) | fMask);

        var rows = new List<(byte L, byte R)>(5);
        int? loopOffset = null;

        if (f.FiltStage2Delay > 0)
        {
            bool s1Bypass = (f.FiltMode & 0x70) == 0;
            byte s1Mode = s1Bypass ? Gt2Constants.FilterLp : fMode;
            byte s1Mask = s1Bypass ? (byte)0x00 : fMask;
            byte s2Delay = Math.Clamp(f.FiltStage2Delay, (byte)1, (byte)32);
            bool s2Bypass = (f.FiltStage2Mode & 0x70) == 0;
            byte s2Mode = s2Bypass ? Gt2Constants.FilterLp : (byte)(0x80 | (f.FiltStage2Mode & 0x70));
            byte s2Res = (byte)((f.FiltStage2ResMask >> 4) & 0x0F);
            byte s2Mask = s2Bypass ? (byte)0x00 : fMask;
            byte s2Cut = Math.Clamp(
                GenomeTables.ApplyFilterKeytrack(Math.Clamp(f.FiltStage2Cutoff, cutFloor, (byte)0xFF), midiPitch, f.FiltRes, is6581),
                cutFloor,
                (byte)0xFF);
            rows.Add((s1Mode, (byte)((fRes << 4) | s1Mask)));
            rows.Add((0x00, fCut));
            rows.Add((s2Delay, 0x00));
            rows.Add((s2Mode, (byte)((s2Res << 4) | s2Mask)));
            rows.Add((0x00, s2Cut));
        }
        else if (f.FiltEnvTicks > 0 && f.FiltEnvStep != 0)
        {
            byte envStart = GenomeTables.ApplyFilterKeytrack(
                Math.Clamp(f.FiltEnvStart, cutFloor, (byte)0xFF),
                midiPitch,
                f.FiltRes,
                is6581);
            int rawTicks = Math.Clamp(f.FiltEnvTicks, (byte)1, (byte)127);
            int step = f.FiltEnvStep;
            int maxTicks = step > 0
                ? (0xFF - envStart) / step
                : (envStart - cutFloor) / (-step);
            int safeTicks = Math.Min(rawTicks, maxTicks);
            rows.Add(((byte)(0x80 | (fMode & 0x70)), resMask));
            if (safeTicks > 0)
            {
                rows.Add((0x00, envStart));
                rows.Add(((byte)(safeTicks & 0x7F), unchecked((byte)step)));
            }
            rows.Add((0x00, fCut));
        }
        else
        {
            rows.Add((fMode, resMask));
            rows.Add((0x00, fCut));

            if (f.FiltEnvTicks > 0 && f.FiltEnvDelta != 0)
            {
                int rawTicks = Math.Clamp(f.FiltEnvTicks, (byte)1, (byte)127);
                int delta = f.FiltEnvDelta;
                int maxTicks = delta > 0
                    ? (0xFF - fCut) / delta
                    : (fCut - cutFloor) / (-delta);
                int safeTicks = Math.Min(rawTicks, maxTicks);
                if (safeTicks > 0)
                {
                    rows.Add(((byte)safeTicks, unchecked((byte)delta)));
                }
            }

            if (f.FiltLfoTicks > 0 && f.FiltLfoSpeed > 0)
            {
                loopOffset = rows.Count;
                byte tClamped = Math.Clamp(f.FiltLfoTicks, (byte)4, (byte)127);
                byte sClamped = Math.Clamp(f.FiltLfoSpeed, (byte)1, (byte)8);
                rows.Add((tClamped, sClamped));
                rows.Add((tClamped, (byte)((256 - sClamped) & 0xFF)));
            }
        }

        string key = BuildTableKey(rows, loopOffset);
        if (_ftCache.TryGetValue(key, out int cached))
            return cached;

        int startPtr = tables.FtL.Count + 1;
        foreach (var (l, r) in rows)
        {
            tables.FtL.Add(l);
            tables.FtR.Add(r);
        }

        tables.AppendFtJump(loopOffset is { } lo ? startPtr + lo : 0);

        _ftCache[key] = startPtr;
        return startPtr;
    }

    /// <summary>
    /// Appends or reuses an explicit filter-bypass FTBL entry (<c>0x90 0x00</c> followed by <c>0xFF 0x00</c>)
    /// so transitioning from a filtered section to an unfiltered section clears SID <c>$D417</c> instead of leaking.
    /// </summary>
    public int AppendFilterBypass(SongTables tables)
    {
        // Only return/allocate bypass pointers <= 254 because TrackerRow.Data (CmdSetFilterPtr 0x0A) is a 1-byte pointer.
        int maxSearchIdx = Math.Min(tables.FtL.Count - 1, Gt2Constants.MaxTableRows - 1);
        for (int i = 0; i < maxSearchIdx; i++)
        {
            if (tables.FtL[i] == Gt2Constants.FilterLp
                && tables.FtR[i] == 0x00
                && tables.FtL[i + 1] == Gt2Constants.TableEndJump
                && tables.GetFtJumpTarget(i + 2) == 0)
            {
                return i + 1;
            }
        }

        if (tables.FtL.Count > Gt2Constants.MaxTableRows - 2)
            return 0;

        int startPtr = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp);
        tables.FtR.Add(0x00);
        tables.AppendFtJump(0);
        return startPtr;
    }

    /// <summary>
    /// Appends or reuses a simple portamento speedtable row <c>(0x00, speed)</c>, returning a 1-based STBL pointer
    /// within <c>1..255</c>. If STBL is already at the 255-row GTS5 limit, snaps to the nearest existing
    /// <c>(0x00, existingSpeed)</c> row rather than overflowing the 1-byte WTBL operand.
    /// </summary>
    public int AppendPortamentoSpeedRow(SongTables tables, byte speed)
    {
        if (speed == 0)
            return 0;

        var key = ((byte)0x00, speed);
        if (_stCache.TryGetValue(key, out int cached)
            && cached >= 1 && cached <= tables.StL.Count && cached <= Gt2Constants.MaxTableRows
            && tables.StL[cached - 1] == 0x00 && tables.StR[cached - 1] == speed)
        {
            return cached;
        }

        int scanMax = Math.Min(tables.StL.Count, Math.Min(tables.StR.Count, Gt2Constants.MaxTableRows));
        for (int i = 0; i < scanMax; i++)
        {
            if (tables.StL[i] == 0x00 && tables.StR[i] == speed)
            {
                _stCache[key] = i + 1;
                return i + 1;
            }
        }

        if (tables.StL.Count < Gt2Constants.MaxTableRows)
        {
            tables.StL.Add(0x00);
            tables.StR.Add(speed);
            int ptr = tables.StL.Count;
            _stCache[key] = ptr;
            return ptr;
        }

        // STBL saturated at 255 rows: snap to nearest existing simple portamento row (StL == 0x00).
        int bestPtr = 0;
        int bestDist = int.MaxValue;
        for (int i = 0; i < scanMax; i++)
        {
            if (tables.StL[i] != 0x00)
                continue;
            int dist = Math.Abs(tables.StR[i] - speed);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestPtr = i + 1;
            }
        }
        return bestPtr;
    }

    /// <summary>
    /// Appends or reuses a calculated-vibrato speedtable row (L = 0x80 | (vibCmp &amp; 0x7F), R = clamp(vibShift, 2, 7)),
    /// returning the 1-based STBL pointer.
    /// </summary>
    public int AppendVibratoSpeedRow(SongTables tables, byte vibCmp, byte vibShift)
    {
        byte stL = (byte)(0x80 | (vibCmp & 0x7F));
        byte stR = Math.Clamp(vibShift, (byte)2, (byte)7);
        var key = (stL, stR);

        if (_stCache.TryGetValue(key, out int cached))
            return cached;

        tables.StL.Add(stL);
        tables.StR.Add(stR);
        int ptr = tables.StL.Count;
        _stCache[key] = ptr;
        return ptr;
    }

    private static string BuildTableKey(List<(byte L, byte R)> rows, int? loopOffset)
    {
        var sb = new StringBuilder(rows.Count * 6 + 4);
        for (int i = 0; i < rows.Count; i++)
        {
            if (i > 0)
                sb.Append(';');
            sb.Append(rows[i].L.ToString("X2"));
            sb.Append(':');
            sb.Append(rows[i].R.ToString("X2"));
        }
        sb.Append('|');
        sb.Append(loopOffset.HasValue ? loopOffset.Value.ToString() : "N");
        return sb.ToString();
    }
}

/// <summary>
/// Faithful bidirectional conversion between GoatTracker 2 <see cref="InstrumentDef"/> + <see cref="SongTables"/>
/// and native <see cref="NativeSidGenome"/> / <see cref="NativeFilterSpec"/>.
/// </summary>
public static class GenomeTables
{
    public static unsafe bool GenomeUsesPulse(in NativeSidGenome g)
    {
        NativeSidGenome genome = g;
        int n = Math.Min((int)genome.WtLen, 16);
        for (int i = 0; i < n; i++)
        {
            byte w = genome.WtWave[i];
            if (w is >= 0x40 and < 0xE0 && (w & 0x40) != 0)
                return true;
        }
        byte fw = genome.FirstWave;
        return fw is >= 0x40 and < 0xE0 && (fw & 0x40) != 0;
    }

    public static (NativeSidGenome Genome, NativeFilterSpec Filter, bool Approximate)
        ReadGenome(InstrumentDef ins, SongTables tables, int multispeed = 1)
    {
        var (g, f, approx, _) = ReadGenomeDetailed(ins, tables, multispeed);
        return (g, f, approx);
    }

    public static unsafe (NativeSidGenome Genome, NativeFilterSpec Filter, bool Approximate, string Notes)
        ReadGenomeDetailed(InstrumentDef ins, SongTables tables, int multispeed = 1)
    {
        _ = multispeed; // Tables passed in are already built for the target multispeed.
        bool approximate = false;
        var notes = new List<string>();

        var g = new NativeSidGenome
        {
            Ad = ins.Ad,
            Sr = ins.Sr,
            GateTimer = ins.GateTimer,
            FirstWave = ins.FirstWave,
            RoleCh = 0,
            HasVib = 0,
            VibDelay = 0,
            VibCmp = 0,
            VibShift = 0,
            WtLen = 0,
            WtLoop = -1,
            PtInit = 0x0800,
            PtAttTicks = 0,
            PtAttDelta = 0,
            PtLfoTicks = 0,
            PtLfoSpeed = 0,
            RingModRatio = 1.498f,
            MaxGateSec = -1.0f,
            DurRows = -1,
        };

        // 1. Wavetable (WT)
        if (ins.WtPtr >= 1 && ins.WtPtr <= tables.WtL.Count)
        {
            int idx = ins.WtPtr;
            int cnt = 0;
            bool ended = false;
            var visited = new HashSet<int>();
            while (idx >= 1 && idx <= tables.WtL.Count && visited.Add(idx))
            {
                byte lw = tables.WtL[idx - 1];
                byte rw = tables.WtR[idx - 1];
                if (lw == Gt2Constants.TableEndJump)
                {
                    ended = true;
                    int symTarget = tables.GetWtJumpTarget(idx);
                    if (symTarget == 0)
                    {
                        g.WtLoop = -1;
                    }
                    else if (symTarget >= ins.WtPtr && symTarget < ins.WtPtr + cnt)
                    {
                        g.WtLoop = (sbyte)(symTarget - ins.WtPtr);
                    }
                    else
                    {
                        g.WtLoop = -1;
                        approximate = true;
                        notes.Add($"WT jump target 0x{symTarget:X2} outside sequence [{ins.WtPtr}..{ins.WtPtr + cnt - 1}]");
                    }
                    break;
                }

                if (cnt < 16)
                {
                    g.WtWave[cnt] = lw;
                    if (lw is 0xF1 or 0xF2 && rw > 0)
                    {
                        if (rw <= tables.StL.Count && rw <= tables.StR.Count && tables.StL[rw - 1] == 0x00)
                        {
                            g.WtNote[cnt] = tables.StR[rw - 1];
                        }
                        else
                        {
                            g.WtNote[cnt] = 0;
                            approximate = true;
                            notes.Add($"WT 0x{lw:X2} STBL ptr 0x{rw:X2} is not a simple (0x00, speed) row");
                        }
                    }
                    else
                    {
                        g.WtNote[cnt] = rw;
                    }
                    cnt++;
                }
                else
                {
                    approximate = true;
                    notes.Add("WT longer than 16 rows; truncated");
                    break;
                }
                idx++;
            }

            if (!ended && cnt < 16)
            {
                approximate = true;
                notes.Add("WT ended without 0xFF marker");
            }
            g.WtLen = (byte)cnt;
        }
        else
        {
            approximate = true;
            notes.Add($"Missing or invalid WtPtr={ins.WtPtr}");
        }

        // 2. Pulsetable (PT)
        if (ins.PtPtr == 0)
        {
            g.PtInit = 0x0800;
            g.PtAttTicks = 0;
            g.PtAttDelta = 0;
            g.PtLfoTicks = 0;
            g.PtLfoSpeed = 0;
        }
        else if (ins.PtPtr >= 1 && ins.PtPtr <= tables.PtL.Count)
        {
            var ptRows = ReadTableRows(tables.PtL, tables.PtR, tables.PtJumpTargets, ins.PtPtr, out int ptJumpTarget, out bool ptEnded);
            if (!ptEnded)
            {
                approximate = true;
                notes.Add("PT ended without 0xFF marker");
            }

            if (ptRows.Count == 0 || ptRows[0].L < 0x80)
            {
                g.PtInit = 0x0800;
                approximate = true;
                notes.Add("PT missing initial >=0x80 row");
            }
            else
            {
                g.PtInit = (ushort)(((ptRows[0].L & 0x0F) << 8) | ptRows[0].R);

                if (ptRows.Count == 1 && ptJumpTarget == 0)
                {
                    // Static pulse width
                }
                else if (ptRows.Count == 2
                         && ptJumpTarget == 0
                         && ptRows[1].L is >= 1 and < 0x80
                         && ptRows[1].R != 0)
                {
                    // Attack ramp without LFO
                    g.PtAttTicks = ptRows[1].L;
                    g.PtAttDelta = unchecked((sbyte)ptRows[1].R);
                }
                else if (ptRows.Count == 3
                         && ptRows[1].L is >= 1 and < 0x80
                         && ptRows[2].L == ptRows[1].L
                         && ptJumpTarget == ins.PtPtr + 1
                         && IsSignedOppositePair(ptRows[1].R, ptRows[2].R, out byte lfoSpeed2))
                {
                    g.PtLfoTicks = ptRows[1].L;
                    g.PtLfoSpeed = lfoSpeed2;
                    if (g.PtLfoTicks < 2)
                    {
                        approximate = true;
                        notes.Add($"PT LFO ticks={g.PtLfoTicks} < 2 (native renderer requires >=2)");
                    }
                }
                else if (ptRows.Count == 4
                         && ptRows[1].L is >= 1 and < 0x80
                         && ptRows[2].L is >= 1 and < 0x80
                         && ptRows[3].L == ptRows[2].L
                         && ptJumpTarget == ins.PtPtr + 2
                         && IsSignedOppositePair(ptRows[2].R, ptRows[3].R, out byte lfoSpeed4))
                {
                    g.PtAttTicks = ptRows[1].L;
                    g.PtAttDelta = unchecked((sbyte)ptRows[1].R);
                    g.PtLfoTicks = ptRows[2].L;
                    g.PtLfoSpeed = lfoSpeed4;
                    if (g.PtLfoTicks < 2)
                    {
                        approximate = true;
                        notes.Add($"PT LFO ticks={g.PtLfoTicks} < 2 (native renderer requires >=2)");
                    }
                }
                else
                {
                    int ptCount = Math.Min(ptRows.Count, 16);
                    g.PtLen = (byte)ptCount;
                    g.PtLoop = ptJumpTarget >= ins.PtPtr && ptJumpTarget < ins.PtPtr + ptCount
                        ? (sbyte)(ptJumpTarget - ins.PtPtr)
                        : (sbyte)-1;
                    for (int i = 0; i < ptCount; i++)
                    {
                        g.PtL[i] = ptRows[i].L;
                        g.PtR[i] = ptRows[i].R;
                    }
                    if (ptRows.Count > 16)
                    {
                        approximate = true;
                        notes.Add($"PT truncated from {ptRows.Count} to 16 rows");
                    }
                }
            }
        }
        else
        {
            approximate = true;
            notes.Add($"Invalid PtPtr={ins.PtPtr}");
        }

        // 3. Speedtable / Vibrato (ST)
        if (ins.StPtr > 0 && ins.StPtr <= tables.StL.Count)
        {
            byte stL = tables.StL[ins.StPtr - 1];
            byte stR = tables.StR[ins.StPtr - 1];
            if ((stL & 0x80) != 0)
            {
                g.HasVib = 1;
                g.VibDelay = ins.VibDelay;
                g.VibCmp = (byte)(stL & 0x7F);
                g.VibShift = stR;
                if (g.VibShift < 2 || g.VibShift > 7)
                {
                    notes.Add($"VibShift={g.VibShift} will be clamped to [2,7] by native renderer");
                }
            }
            else
            {
                g.HasVib = 0;
                g.VibDelay = 0;
                approximate = true;
                notes.Add($"ST entry {ins.StPtr} lacks bit7 calculated-vibrato flag (0x{stL:X2}:0x{stR:X2})");
            }
        }
        else if (ins.StPtr > tables.StL.Count)
        {
            approximate = true;
            notes.Add($"Invalid StPtr={ins.StPtr}");
        }

        // 4. Filtertable (FT)
        var filter = new NativeFilterSpec();
        if (ins.FtPtr > 0 && ins.FtPtr <= tables.FtL.Count)
        {
            var ftRows = ReadTableRows(tables.FtL, tables.FtR, tables.FtJumpTargets, ins.FtPtr, out int ftJumpTarget, out bool ftEnded);
            if (!ftEnded)
            {
                approximate = true;
                notes.Add("FT ended without 0xFF marker");
            }

            if (ftRows.Count >= 2 && ftRows[0].L >= 0x80 && ftRows[1].L == 0x00)
            {
                filter.FiltEnabled = 1;
                filter.FiltMode = (byte)(ftRows[0].L & 0xF0);
                filter.FiltRes = (byte)((ftRows[0].R >> 4) & 0x0F);
                filter.FiltVoiceMask = (byte)(ftRows[0].R & 0x0F);

                if (ftRows.Count == 2 && ftJumpTarget == 0)
                {
                    filter.FiltCutoff = ftRows[1].R;
                }
                else if (ftRows.Count == 3
                         && ftRows[2].L is >= 1 and < 0x80
                         && ftJumpTarget == 0)
                {
                    filter.FiltCutoff = ftRows[1].R;
                    filter.FiltEnvTicks = ftRows[2].L;
                    filter.FiltEnvDelta = unchecked((sbyte)ftRows[2].R);
                }
                else if (ftRows.Count == 4
                         && ftRows[2].L is >= 1 and < 0x80
                         && ftRows[3].L == 0x00
                         && ftJumpTarget == 0)
                {
                    // Sweep envelope variant: (mode, res|mask), (0x00, envStart), (envTicks, envStep), (0x00, finalCutoff)
                    filter.FiltEnvStart = ftRows[1].R;
                    filter.FiltEnvTicks = ftRows[2].L;
                    filter.FiltEnvStep = unchecked((sbyte)ftRows[2].R);
                    filter.FiltCutoff = ftRows[3].R;
                }
                else if (ftRows.Count == 4
                         && ftRows[2].L is >= 1 and < 0x80
                         && ftRows[3].L == ftRows[2].L
                         && ftJumpTarget == ins.FtPtr + 2
                         && IsSignedOppositePair(ftRows[2].R, ftRows[3].R, out byte filtLfoSpd))
                {
                    filter.FiltCutoff = ftRows[1].R;
                    filter.FiltLfoTicks = ftRows[2].L;
                    filter.FiltLfoSpeed = filtLfoSpd;
                    if (filter.FiltLfoTicks < 4 || filter.FiltLfoSpeed > 8)
                    {
                        notes.Add($"FT LFO ({filter.FiltLfoTicks},{filter.FiltLfoSpeed}) will be clamped by native renderer");
                    }
                }
                else if (ftRows.Count == 5
                         && ftRows[2].L is >= 1 and < 0x80
                         && ftRows[3].L is >= 1 and < 0x80
                         && ftRows[4].L == ftRows[3].L
                         && ftJumpTarget == ins.FtPtr + 3
                         && IsSignedOppositePair(ftRows[3].R, ftRows[4].R, out byte filtLfoSpd5))
                {
                    filter.FiltCutoff = ftRows[1].R;
                    filter.FiltEnvTicks = ftRows[2].L;
                    filter.FiltEnvDelta = unchecked((sbyte)ftRows[2].R);
                    filter.FiltLfoTicks = ftRows[3].L;
                    filter.FiltLfoSpeed = filtLfoSpd5;
                    if (filter.FiltLfoTicks < 4 || filter.FiltLfoSpeed > 8)
                    {
                        notes.Add($"FT LFO ({filter.FiltLfoTicks},{filter.FiltLfoSpeed}) will be clamped by native renderer");
                    }
                }
                else
                {
                    filter.FiltCutoff = ftRows[1].R;
                    int ftCount = Math.Min(ftRows.Count, 16);
                    filter.FtLen = (byte)ftCount;
                    filter.FtLoop = ftJumpTarget >= ins.FtPtr && ftJumpTarget < ins.FtPtr + ftCount
                        ? (sbyte)(ftJumpTarget - ins.FtPtr)
                        : (sbyte)-1;
                    for (int i = 0; i < ftCount; i++)
                    {
                        filter.FtL[i] = ftRows[i].L;
                        filter.FtR[i] = ftRows[i].R;
                    }
                    if (ftRows.Count > 16)
                    {
                        approximate = true;
                        notes.Add($"FT truncated from {ftRows.Count} to 16 rows");
                    }
                }
            }
            else
            {
                approximate = true;
                notes.Add($"Unrecognized FT header (rows={ftRows.Count})");
            }
        }
        else if (ins.FtPtr > tables.FtL.Count)
        {
            approximate = true;
            notes.Add($"Invalid FtPtr={ins.FtPtr}");
        }

        return (g, filter, approximate, string.Join("; ", notes));
    }

    public static int AppendWavetable(SongTables tables, in NativeSidGenome g, TableEmitter? emitter = null) =>
        (emitter ?? new TableEmitter()).AppendWavetable(tables, in g);

    public static int AppendPulseTable(SongTables tables, in NativeSidGenome g, TableEmitter? emitter = null) =>
        (emitter ?? new TableEmitter()).AppendPulseTable(tables, in g);

    public static float FilterKeytrackFactor(byte filtRes) => ((filtRes >> 4) & 0x07) switch
    {
        1 => 0.25f,
        2 => 0.50f,
        3 => 0.75f,
        4 => 1.00f,
        _ => 0.0f,
    };

    public static byte ApplyFilterKeytrack(byte cutoff, int midiPitch, byte filtRes, bool is6581 = false) =>
        NativeDsp.ApplyFilterKeytrack(cutoff, midiPitch, filtRes, is6581);

    public static int AppendFilterProgram(SongTables tables, in NativeFilterSpec f, TableEmitter? emitter = null, bool is6581 = false, int midiPitch = 60) =>
        (emitter ?? new TableEmitter()).AppendFilterProgram(tables, in f, is6581, midiPitch);

    public static int AppendVibratoSpeedRow(SongTables tables, byte vibCmp, byte vibShift, TableEmitter? emitter = null) =>
        (emitter ?? new TableEmitter()).AppendVibratoSpeedRow(tables, vibCmp, vibShift);

    /// <summary>
    /// Exports a <see cref="NativeSidGenome"/> (and optional per-note <see cref="NativeFilterSpec"/>)
    /// into <paramref name="instruments"/> and <paramref name="tables"/> via <paramref name="emitter"/>,
    /// returning the 1-based instrument ID.
    /// </summary>
    public static int? ExportGenomeAsInstrument(
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        in NativeSidGenome g,
        string name,
        int? baseProg = null,
        bool isPerc = false,
        NativeFilterSpec? perNoteFilter = null,
        bool is6581 = false,
        bool forcePulseTable = false,
        int midiPitch = 60)
    {
        if (instruments.Count >= byte.MaxValue)
            return null;

        int wtPtr = emitter.AppendWavetable(tables, in g);
        int ptPtr = (forcePulseTable || GenomeUsesPulse(in g) || g.PtLen > 0) ? emitter.AppendPulseTable(tables, in g) : 0;

        bool hasVib = g.HasVib != 0 || (g.VibDelay > 0 && (g.VibCmp & 0x7F) > 0 && g.VibShift > 0);
        byte vibDelay = hasVib ? (g.VibDelay > 0 ? g.VibDelay : (byte)1) : (byte)0;
        int stPtr = hasVib ? emitter.AppendVibratoSpeedRow(tables, g.VibCmp, g.VibShift) : 0;

        int ftPtr = 0;
        bool isPerNoteFilter = false;
        if (perNoteFilter is { FiltEnabled: not 0 } pnf)
        {
            ftPtr = emitter.AppendFilterProgram(tables, in pnf, is6581, midiPitch);
            isPerNoteFilter = ftPtr > 0;
        }

        int newId = instruments.Count + 1;
        instruments.Add(new InstrumentDef
        {
            Id = newId,
            Name = name,
            Ad = g.Ad,
            Sr = g.Sr,
            WtPtr = wtPtr,
            PtPtr = ptPtr,
            FtPtr = ftPtr,
            StPtr = stPtr,
            VibDelay = vibDelay,
            GateTimer = g.GateTimer,
            FirstWave = g.FirstWave,
            IsAutotunedMelodic = !isPerc,
            IsAutotunedPerc = isPerc,
            IsUnpitchedPerc = isPerc,
            IsNonTransposable = isPerc,
            IsPerNoteFilter = isPerNoteFilter,
            BaseProg = baseProg,
        });
        return newId;
    }

    private static List<(byte L, byte R)> ReadTableRows(
        IReadOnlyList<byte> colL,
        IReadOnlyList<byte> colR,
        IReadOnlyDictionary<int, int>? jumpTargets,
        int startPtr,
        out int jumpTarget,
        out bool ended)
    {
        var rows = new List<(byte L, byte R)>();
        jumpTarget = 0;
        ended = false;
        int idx = startPtr;
        var visited = new HashSet<int>();
        while (idx >= 1 && idx <= colL.Count && visited.Add(idx) && rows.Count < 64)
        {
            byte l = colL[idx - 1];
            byte r = colR[idx - 1];
            if (l == Gt2Constants.TableEndJump)
            {
                jumpTarget = jumpTargets is not null && jumpTargets.TryGetValue(idx, out int sym) ? sym : r;
                ended = true;
                break;
            }
            rows.Add((l, r));
            idx++;
        }
        return rows;
    }

    private static bool IsSignedOppositePair(byte rPos, byte rNeg, out byte magnitude)
    {
        int a = unchecked((sbyte)rPos);
        int b = unchecked((sbyte)rNeg);
        if (a > 0 && a <= 127 && b == -a)
        {
            magnitude = (byte)a;
            return true;
        }
        magnitude = 0;
        return false;
    }
}
