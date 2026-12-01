using System.Text;
using Midi2Sid.Core;

namespace Midi2Sid.Tools.Common;

/// <summary>
/// Faithful conversion from GoatTracker 2 <see cref="InstrumentDef"/> + <see cref="SongTables"/>
/// to native <see cref="NativeSidGenome"/> and <see cref="NativeFilterSpec"/>.
/// </summary>
public static class InstrumentGenomes
{
    public static unsafe (NativeSidGenome Genome, NativeFilterSpec Filter, bool Approximate, string Notes)
        FromInstrument(InstrumentDef ins, SongTables tables, int multispeed = 1)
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
                    if (rw == 0)
                    {
                        g.WtLoop = -1;
                    }
                    else if (rw >= ins.WtPtr && rw < ins.WtPtr + cnt)
                    {
                        g.WtLoop = (sbyte)(rw - ins.WtPtr);
                    }
                    else
                    {
                        g.WtLoop = -1;
                        approximate = true;
                        notes.Add($"WT jump target 0x{rw:X2} outside sequence [{ins.WtPtr}..{ins.WtPtr + cnt - 1}]");
                    }
                    break;
                }

                if (cnt < 16)
                {
                    g.WtWave[cnt] = lw;
                    g.WtNote[cnt] = rw;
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
            var ptRows = ReadTableRows(tables.PtL, tables.PtR, ins.PtPtr, out int ptJumpTarget, out bool ptEnded);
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
                    approximate = true;
                    notes.Add($"Unrecognized PT shape (rows={ptRows.Count}, jump={ptJumpTarget})");
                    if (ptRows.Count >= 2 && ptRows[1].L is >= 1 and < 0x80)
                    {
                        g.PtAttTicks = ptRows[1].L;
                        g.PtAttDelta = unchecked((sbyte)ptRows[1].R);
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
            var ftRows = ReadTableRows(tables.FtL, tables.FtR, ins.FtPtr, out int ftJumpTarget, out bool ftEnded);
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
                filter.FiltVoiceMask = (byte)(ftRows[0].R & 0x07);
                filter.FiltCutoff = ftRows[1].R;

                if (ftRows.Count == 2 && ftJumpTarget == 0)
                {
                    // Static filter
                }
                else if (ftRows.Count == 4
                         && ftRows[2].L is >= 1 and < 0x80
                         && ftRows[3].L == ftRows[2].L
                         && ftJumpTarget == ins.FtPtr + 2
                         && IsSignedOppositePair(ftRows[2].R, ftRows[3].R, out byte filtLfoSpd))
                {
                    filter.FiltLfoTicks = ftRows[2].L;
                    filter.FiltLfoSpeed = filtLfoSpd;
                    if (filter.FiltLfoTicks < 4 || filter.FiltLfoSpeed > 8)
                    {
                        notes.Add($"FT LFO ({filter.FiltLfoTicks},{filter.FiltLfoSpeed}) will be clamped by native renderer");
                    }
                }
                else if (ftRows.Count == 3
                         && ftRows[2].L is >= 1 and < 0x80
                         && ftJumpTarget == 0)
                {
                    filter.FiltEnvTicks = ftRows[2].L;
                    filter.FiltEnvDelta = unchecked((sbyte)ftRows[2].R);
                }
                else
                {
                    approximate = true;
                    notes.Add($"Unrecognized FT shape (rows={ftRows.Count}, jump={ftJumpTarget})");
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

    public static unsafe string FormatGenomeSummary(InstrumentDef ins, NativeSidGenome g, NativeFilterSpec f, bool approx, string notes)
    {
        var sb = new StringBuilder();
        sb.Append($"[{ins.Id,2}] {ins.Name,-16} ");
        sb.Append($"AD=0x{g.Ad:X2} SR=0x{g.Sr:X2} GT=0x{g.GateTimer:X2} FW=0x{g.FirstWave:X2} | ");
        sb.Append("WT=[");
        for (int i = 0; i < g.WtLen; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append($"({g.WtWave[i]:X2}:{g.WtNote[i]:X2})");
        }
        sb.Append($"] loop={g.WtLoop} | ");
        sb.Append($"PT=0x{g.PtInit:X3}");
        if (g.PtAttTicks > 0 && g.PtAttDelta != 0)
            sb.Append($" att=({g.PtAttTicks},{g.PtAttDelta:+#;-#;0})");
        if (g.PtLfoSpeed > 0)
            sb.Append($" lfo=({g.PtLfoTicks},+/-{g.PtLfoSpeed})");
        if (g.HasVib != 0)
            sb.Append($" | VIB(del=0x{g.VibDelay:X2},cmp={g.VibCmp},sh={g.VibShift})");
        if (f.FiltEnabled != 0)
        {
            sb.Append($" | FLT(mode=0x{f.FiltMode:X2},cut=0x{f.FiltCutoff:X2},res={f.FiltRes},mask=0x{f.FiltVoiceMask:X1}");
            if (f.FiltLfoSpeed > 0)
                sb.Append($",lfo=({f.FiltLfoTicks},+/-{f.FiltLfoSpeed})");
            sb.Append(')');
        }
        if (approx)
            sb.Append($" | APPROX: {notes}");
        else if (!string.IsNullOrEmpty(notes))
            sb.Append($" | NOTE: {notes}");
        return sb.ToString();
    }

    private static List<(byte L, byte R)> ReadTableRows(
        IReadOnlyList<byte> colL,
        IReadOnlyList<byte> colR,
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
                jumpTarget = r;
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
