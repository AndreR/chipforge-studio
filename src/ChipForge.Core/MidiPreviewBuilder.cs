namespace ChipForge.Core;

/// <summary>
/// Stateless helpers for building dry MIDI preview note/controller streams,
/// track-override filtering, and pitch-trajectory curves.
/// </summary>
internal static class MidiPreviewBuilder
{
    private const double PalFreqWordHz = 0.058725357;

    /// <summary>
    /// Pitch sent to the SoundFont: percussion notes carry the original GM drum key (<see cref="MidiNoteRaw.RawDrumNote"/>);
    /// <see cref="MidiNoteRaw.Pitch"/> is only the SID-oriented remapped pitch and would select the wrong drum sample.
    /// </summary>
    internal static int ResolveMidiPreviewPitch(MidiNoteRaw n, bool isPerc) =>
        Math.Clamp(isPerc && n.RawDrumNote.HasValue ? n.RawDrumNote.Value : n.Pitch, 0, 127);

    /// <summary>Converts the source-file controller / pitch-bend events of one channel into timed preview events.</summary>
    internal static IEnumerable<NativeMidiPreviewCtrl> BuildMidiPreviewControls(
        IReadOnlyList<MidiChannelEvent> events,
        int synthChannel,
        Func<int, double> tickToSec)
    {
        foreach (var e in events)
        {
            yield return new NativeMidiPreviewCtrl
            {
                TimeSec = (float)tickToSec(e.Tick),
                Channel = synthChannel,
                Kind = e.IsPitchBend ? NativeMidiPreviewCtrl.KindPitchBend : NativeMidiPreviewCtrl.KindControlChange,
                Number = e.IsPitchBend ? 0 : e.Number,
                Value = e.Value,
            };
        }
    }

    internal static List<List<MidiNoteRaw>> ApplyTrackFilter(
        List<List<MidiNoteRaw>> rawTracks,
        IReadOnlyList<TrackOverride>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
            return rawTracks;
        var byIdx = overrides.ToDictionary(o => o.TrackIndex);
        var res = new List<List<MidiNoteRaw>>(rawTracks.Count);
        for (int i = 0; i < rawTracks.Count; i++)
        {
            if (!byIdx.TryGetValue(i, out var ov)) { res.Add(rawTracks[i]); continue; }
            if (!ov.Enabled) { res.Add([]); continue; }
            res.Add(ov.ProgramOverride is { } p
                ? rawTracks[i].Select(n => n with { Program = Math.Clamp(p, 0, 127) }).ToList()
                : rawTracks[i]);
        }
        return res;
    }

    private static double MidiToPalFreqWord(double midiPitch) =>
        Math.Clamp(440.0 * Math.Pow(2.0, (midiPitch - 69.0) / 12.0) / PalFreqWordHz, 1.0, 65535.0);

    private static double PalFreqWordToMidi(double freqWord) =>
        69.0 + 12.0 * Math.Log2(Math.Max(1.0, freqWord) * PalFreqWordHz / 440.0);

    internal static PitchCurveSample[]? BuildMidiNotePitchCurve(
        int startTick,
        int endTick,
        double startSec,
        double endSec,
        int basePitch,
        IReadOnlyList<PitchBendPoint> curve,
        Func<int, double> tickToSec)
    {
        if (curve.Count == 0)
            return null;
        double maxAbs = 0.0;
        for (int i = 0; i < curve.Count; i++)
        {
            double a = Math.Abs(curve[i].Semitones);
            if (a > maxAbs) maxAbs = a;
        }
        if (maxAbs < 0.08)
            return null;

        float durSec = (float)Math.Max(0.03, endSec - startSec);
        var pts = new List<PitchCurveSample>(curve.Count + 2);
        double firstOff = Math.Clamp(tickToSec(startTick + curve[0].DeltaTick) - startSec, 0.0, durSec);
        if (firstOff > 0.004)
            pts.Add(new PitchCurveSample(0f, basePitch));
        for (int i = 0; i < curve.Count; i++)
        {
            int tick = Math.Clamp(startTick + curve[i].DeltaTick, startTick, endTick);
            float off = (float)Math.Clamp(tickToSec(tick) - startSec, 0.0, durSec);
            float p = (float)Math.Clamp(basePitch + curve[i].Semitones, 0.0, 127.0);
            if (pts.Count > 0 && Math.Abs(pts[^1].OffsetSec - off) < 0.001f && Math.Abs(pts[^1].PitchFloat - p) < 0.02f)
                continue;
            pts.Add(new PitchCurveSample(off, p));
        }
        if (pts.Count > 0 && pts[^1].OffsetSec < durSec - 0.004f)
            pts.Add(new PitchCurveSample(durSec, pts[^1].PitchFloat));
        return pts.Count >= 2 ? [.. pts] : null;
    }

    internal static PitchCurveSample[]? SampleTrackerPitchCurve(
        TrackerRow[] col,
        int rStart,
        int rEnd,
        int targetMidiPitch,
        SongTables tables,
        double[]? rowTimes,
        double fallbackSecPerRow,
        double prevFreqWord,
        out double endFreqWord)
    {
        double targetFw = MidiToPalFreqWord(targetMidiPitch);
        double curFw = targetFw;
        double startSec = SidAllocationPreparer.RowTimeAt(rowTimes, rStart, fallbackSecPerRow);
        bool hasAnySlide = false;
        int lim = Math.Min(rEnd, col.Length);

        for (int r = rStart; r < lim; r++)
        {
            if (col[r].Cmd is Gt2Constants.CmdPortaUp or Gt2Constants.CmdPortaDown or Gt2Constants.CmdTonePorta)
            {
                hasAnySlide = true;
                break;
            }
        }
        if (!hasAnySlide)
        {
            endFreqWord = targetFw;
            return null;
        }

        double maxDevSt = 0.0;
        var pts = new List<PitchCurveSample>(Math.Min(64, (lim - rStart) * 2 + 2));
        byte activeCmd = Gt2Constants.CmdNone;
        byte activePtr = 0;

        for (int r = rStart; r < lim; r++)
        {
            var row = col[r];
            double rt0 = SidAllocationPreparer.RowTimeAt(rowTimes, r, fallbackSecPerRow);
            double rt1 = SidAllocationPreparer.RowTimeAt(rowTimes, r + 1, fallbackSecPerRow);
            double rDur = Math.Max(0.01, rt1 - rt0);
            int ticks = Math.Clamp((int)Math.Round(rDur * 50.0), 1, 24);

            if (row.Cmd is Gt2Constants.CmdPortaUp or Gt2Constants.CmdPortaDown or Gt2Constants.CmdTonePorta)
            {
                activeCmd = row.Cmd;
                activePtr = row.Data;
                if (activeCmd == Gt2Constants.CmdTonePorta && r == rStart && prevFreqWord > 1.0 && Math.Abs(prevFreqWord - targetFw) > 1.0)
                    curFw = prevFreqWord;
            }
            else if (row.Cmd != Gt2Constants.CmdNone || row.Data != 0)
            {
                activeCmd = Gt2Constants.CmdNone;
                activePtr = 0;
            }

            double pStart = PalFreqWordToMidi(curFw);
            double dSt0 = Math.Abs(pStart - targetMidiPitch);
            if (dSt0 > maxDevSt) maxDevSt = dSt0;
            float off0 = (float)Math.Max(0.0, rt0 - startSec);
            if (pts.Count == 0 || Math.Abs(pts[^1].OffsetSec - off0) > 0.001f || Math.Abs(pts[^1].PitchFloat - pStart) > 0.02)
                pts.Add(new PitchCurveSample(off0, (float)Math.Clamp(pStart, 0.0, 127.0)));

            if (activeCmd != Gt2Constants.CmdNone && activePtr > 0 && activePtr <= Math.Min(tables.StL.Count, tables.StR.Count))
            {
                byte stL = tables.StL[activePtr - 1];
                byte stR = tables.StR[activePtr - 1];
                double deltaFwPerTick;
                if ((stL & 0x80) != 0)
                {
                    double nextSemiFw = MidiToPalFreqWord(Math.Min(127.0, targetMidiPitch + 1.0));
                    double semitoneDiff = Math.Max(0.0, nextSemiFw - targetFw);
                    deltaFwPerTick = stR < 32 ? Math.Floor(semitoneDiff / (1L << stR)) : 0.0;
                }
                else
                {
                    deltaFwPerTick = (stL << 8) | stR;
                }
                if (deltaFwPerTick > 0.0)
                {
                    double step = deltaFwPerTick * ticks;
                    if (activeCmd == Gt2Constants.CmdPortaUp)
                        curFw = Math.Min(65535.0, curFw + step);
                    else if (activeCmd == Gt2Constants.CmdPortaDown)
                        curFw = Math.Max(1.0, curFw - step);
                    else if (activeCmd == Gt2Constants.CmdTonePorta)
                    {
                        if (curFw < targetFw)
                            curFw = Math.Min(targetFw, curFw + step);
                        else if (curFw > targetFw)
                            curFw = Math.Max(targetFw, curFw - step);
                    }
                }
            }
            else if (activeCmd == Gt2Constants.CmdTonePorta && activePtr == 0 && r == rStart && prevFreqWord > 1.0)
            {
                curFw = targetFw;
            }

            double pEnd = PalFreqWordToMidi(curFw);
            double dSt1 = Math.Abs(pEnd - targetMidiPitch);
            if (dSt1 > maxDevSt) maxDevSt = dSt1;
            float off1 = (float)Math.Max(0.0, rt1 - startSec);
            if (Math.Abs(pEnd - pStart) > 0.02 || r == lim - 1)
                pts.Add(new PitchCurveSample(off1, (float)Math.Clamp(pEnd, 0.0, 127.0)));
        }

        endFreqWord = curFw;
        return maxDevSt >= 0.08 && pts.Count >= 2 ? [.. pts] : null;
    }
}
