using ChipForge.Core;
using ChipForge.Core.Autotune;

namespace ChipForge.Tests;

public class AutotuneExportTests
{
    private static unsafe NativeSidGenome MakeBase(
        byte ad = 0x09,
        byte sr = 0xA6,
        byte gateTimer = Gt2Constants.DefaultGateTimer,
        byte firstWave = Gt2Constants.FirstWaveTestGate,
        params (byte Wave, byte Note)[] wtRows)
    {
        var g = new NativeSidGenome
        {
            Ad = ad,
            Sr = sr,
            GateTimer = gateTimer,
            FirstWave = firstWave,
            WtLen = (byte)Math.Clamp(wtRows.Length, 0, 16),
            WtLoop = -1,
            PtInit = 0x0800,
            RingModRatio = 1.498f,
            MaxGateSec = 0.7f,
            DurRows = 8,
        };
        for (int i = 0; i < wtRows.Length && i < 16; i++)
        {
            g.WtWave[i] = wtRows[i].Wave;
            g.WtNote[i] = wtRows[i].Note;
        }
        return g;
    }

    private static unsafe float MaxRenderDiff(
        NativeSidGenome gOrig,
        NativeFilterSpec fOrig,
        NativeSidGenome gRt,
        NativeFilterSpec fRt,
        int pitch,
        float gateSec,
        uint sampleRate = 22050,
        byte is6581 = 0,
        int multispeed = 1)
    {
        int cap = (int)Math.Ceiling((gateSec + 0.65) * sampleRate) + 256;
        var bufA = new float[cap];
        var bufB = new float[cap];
        fixed (float* pA = bufA)
        fixed (float* pB = bufB)
        {
            nuint nA = NativeDsp.chipforge_synth_genome(
                in gOrig, in fOrig, pitch, gateSec, 1.0f, 1, sampleRate, is6581, multispeed, 1,
                pA, (nuint)bufA.Length, out _);
            nuint nB = NativeDsp.chipforge_synth_genome(
                in gRt, in fRt, pitch, gateSec, 1.0f, 1, sampleRate, is6581, multispeed, 1,
                pB, (nuint)bufB.Length, out _);
            Assert.Equal(nA, nB);
            float maxDiff = 0.0f;
            int len = (int)nA;
            for (int i = 0; i < len; i++)
            {
                float d = Math.Abs(bufA[i] - bufB[i]);
                if (d > maxDiff)
                    maxDiff = d;
            }
            return maxDiff;
        }
    }

    private static void AssertRoundTripRenderParity(
        string caseName,
        NativeSidGenome gOrig,
        NativeFilterSpec fOrig,
        NativeSidGenome gRt,
        NativeFilterSpec fRt)
    {
        if (!NativeDsp.IsAvailable())
            Assert.Skip("NativeDsp unavailable; skipping native render parity assertion.");

        int[] pitches = [48, 60, 72];
        float[] gates = [0.18f, 0.70f];
        foreach (int p in pitches)
        {
            foreach (float gate in gates)
            {
                float diff = MaxRenderDiff(gOrig, fOrig, gRt, fRt, p, gate, sampleRate: 22050, is6581: 0, multispeed: 1);
                Assert.True(diff < 1e-4f, $"[{caseName}] pitch={p}, gate={gate}s max sample diff={diff} >= 1e-4");
            }
        }
    }

    private static unsafe void AssertGenomeFieldsEqual(
        string caseName,
        NativeSidGenome expected,
        NativeSidGenome actual,
        bool expectNormalizedImmediateVib = false)
    {
        Assert.Equal(expected.Ad, actual.Ad);
        Assert.Equal(expected.Sr, actual.Sr);
        Assert.Equal(expected.GateTimer, actual.GateTimer);
        Assert.Equal(expected.FirstWave, actual.FirstWave);
        Assert.Equal(expected.WtLen, actual.WtLen);
        Assert.Equal(expected.WtLoop, actual.WtLoop);
        for (int i = 0; i < expected.WtLen; i++)
        {
            Assert.True(expected.WtWave[i] == actual.WtWave[i], $"[{caseName}] WtWave[{i}] mismatch");
            Assert.True(expected.WtNote[i] == actual.WtNote[i], $"[{caseName}] WtNote[{i}] mismatch");
        }

        if (GenomeTables.GenomeUsesPulse(in expected))
        {
            Assert.Equal((ushort)(expected.PtInit & 0x0FFF), actual.PtInit);
            Assert.Equal(expected.PtAttTicks, actual.PtAttTicks);
            Assert.Equal(expected.PtAttDelta, actual.PtAttDelta);
            if (expected.PtLfoSpeed > 0 && expected.PtLfoTicks >= 2)
            {
                Assert.Equal(Math.Min(expected.PtLfoTicks, (byte)127), actual.PtLfoTicks);
                Assert.Equal(Math.Min(expected.PtLfoSpeed, (byte)127), actual.PtLfoSpeed);
            }
            else
            {
                Assert.Equal((byte)0, actual.PtLfoTicks);
                Assert.Equal((byte)0, actual.PtLfoSpeed);
            }
        }

        bool expVib = expected.HasVib != 0 || expected.VibDelay > 0;
        if (expVib)
        {
            Assert.Equal((byte)1, actual.HasVib);
            byte expDelay = expectNormalizedImmediateVib && expected.VibDelay == 0 ? (byte)1 : expected.VibDelay;
            Assert.Equal(expDelay, actual.VibDelay);
            Assert.Equal((byte)(expected.VibCmp & 0x7F), actual.VibCmp);
            Assert.Equal(Math.Clamp(expected.VibShift, (byte)2, (byte)7), actual.VibShift);
        }
        else
        {
            Assert.Equal((byte)0, actual.HasVib);
            Assert.Equal((byte)0, actual.VibDelay);
        }
    }

    private static void AssertFilterFieldsEqual(NativeFilterSpec expected, NativeFilterSpec actual)
    {
        if (expected.FiltEnabled == 0)
        {
            Assert.Equal((byte)0, actual.FiltEnabled);
            return;
        }
        Assert.Equal((byte)1, actual.FiltEnabled);
        Assert.Equal((byte)(expected.FiltMode & 0xF0), actual.FiltMode);
        Assert.Equal(Math.Min(expected.FiltRes, (byte)15), actual.FiltRes);
        byte expMask = (byte)(expected.FiltVoiceMask & 0x07);
        if (expMask == 0) expMask = 0x03;
        Assert.Equal(expMask, actual.FiltVoiceMask);
        Assert.Equal(Math.Clamp(expected.FiltCutoff, (byte)0x0C, (byte)0xF4), actual.FiltCutoff);
        Assert.Equal(expected.FiltEnvStart, actual.FiltEnvStart);
        Assert.Equal(expected.FiltEnvTicks, actual.FiltEnvTicks);
        Assert.Equal(expected.FiltEnvStep, actual.FiltEnvStep);
        Assert.Equal(expected.FiltEnvDelta, actual.FiltEnvDelta);
        if (expected.FiltLfoTicks > 0 && expected.FiltLfoSpeed > 0)
        {
            Assert.Equal(Math.Clamp(expected.FiltLfoTicks, (byte)4, (byte)127), actual.FiltLfoTicks);
            Assert.Equal(Math.Clamp(expected.FiltLfoSpeed, (byte)1, (byte)8), actual.FiltLfoSpeed);
        }
        else
        {
            Assert.Equal((byte)0, actual.FiltLfoTicks);
            Assert.Equal((byte)0, actual.FiltLfoSpeed);
        }
    }

    private static (NativeSidGenome Genome, NativeFilterSpec Filter, bool Approx, InstrumentDef Ins, SongTables Tables)
        RoundTrip(NativeSidGenome g, NativeFilterSpec f, string name = "test")
    {
        var instruments = new List<InstrumentDef>();
        var tables = new SongTables();
        var emitter = new TableEmitter(tables);
        int? id = GenomeTables.ExportGenomeAsInstrument(
            instruments, tables, emitter, in g, name,
            perNoteFilter: f.FiltEnabled != 0 ? f : null, is6581: false);
        Assert.NotNull(id);
        var ins = instruments[id!.Value - 1];
        var (g2, f2, approx) = GenomeTables.ReadGenome(ins, tables, multispeed: 1);
        return (g2, f2, approx, ins, tables);
    }

    [Fact]
    public void RoundTrip_StaticPulseWidth_MatchesFieldsAndAudio()
    {
        var g = MakeBase(ad: 0x0A, sr: 0x97, wtRows: [(0x41, 0x00)]);
        g.PtInit = 0x0620;
        var f = new NativeFilterSpec();

        var (g2, f2, approx, ins, _) = RoundTrip(g, f, "static_pw");
        Assert.False(approx);
        Assert.True(ins.PtPtr > 0);
        AssertGenomeFieldsEqual("static_pw", g, g2);
        AssertFilterFieldsEqual(f, f2);
        AssertRoundTripRenderParity("static_pw", g, f, g2, f2);
    }

    [Fact]
    public void RoundTrip_PulseLfo_FullTicks_MatchesFieldsAndAudio()
    {
        var g = MakeBase(ad: 0x1A, sr: 0xC6, wtRows: [(0x41, 0x00), (0x11, 0x00)]);
        g.PtInit = 0x0500;
        g.PtLfoTicks = 24;
        g.PtLfoSpeed = 10;
        var f = new NativeFilterSpec();

        var (g2, f2, approx, _, tables) = RoundTrip(g, f, "pw_lfo");
        Assert.False(approx);
        Assert.Equal((byte)24, tables.PtL[1]); // full ticks preserved (not /2)
        AssertGenomeFieldsEqual("pw_lfo", g, g2);
        AssertRoundTripRenderParity("pw_lfo", g, f, g2, f2);
    }

    [Fact]
    public void RoundTrip_PulseAttackAndLfo_MatchesFieldsAndAudio()
    {
        var g = MakeBase(ad: 0x09, sr: 0xB5, wtRows: [(0x41, 0x00)]);
        g.PtInit = 0x0380;
        g.PtAttTicks = 8;
        g.PtAttDelta = 24;
        g.PtLfoTicks = 20;
        g.PtLfoSpeed = 12;
        var f = new NativeFilterSpec();

        var (g2, f2, approx, ins, tables) = RoundTrip(g, f, "pw_att_lfo");
        Assert.False(approx);
        Assert.Equal((byte)(ins.PtPtr + 2), tables.PtR[ins.PtPtr + 3]); // loop points to first LFO row (offset +2)
        AssertGenomeFieldsEqual("pw_att_lfo", g, g2);
        AssertRoundTripRenderParity("pw_att_lfo", g, f, g2, f2);
    }

    [Fact]
    public void RoundTrip_PulseAttackOnly_MatchesFieldsAndAudio()
    {
        var g = MakeBase(ad: 0x08, sr: 0x86, wtRows: [(0x41, 0x00)]);
        g.PtInit = 0x0900;
        g.PtAttTicks = 10;
        g.PtAttDelta = -30;
        var f = new NativeFilterSpec();

        var (g2, f2, approx, _, _) = RoundTrip(g, f, "pw_att_only");
        Assert.False(approx);
        AssertGenomeFieldsEqual("pw_att_only", g, g2);
        AssertRoundTripRenderParity("pw_att_only", g, f, g2, f2);
    }

    [Fact]
    public void RoundTrip_Vibrato_DelayedAndImmediate_MatchesFieldsAndAudio()
    {
        var cases = new (byte Delay, byte Cmp, byte Shift)[]
        {
            (0x14, 4, 4),
            (0x0C, 2, 5),
            (0x00, 6, 3), // HasVib=1, VibDelay=0 -> normalized to VibDelay=1 for GT2 replayer
        };

        foreach (var (delay, cmp, shift) in cases)
        {
            var g = MakeBase(ad: 0x29, sr: 0xC6, wtRows: [(0x21, 0x00)]);
            g.HasVib = 1;
            g.VibDelay = delay;
            g.VibCmp = cmp;
            g.VibShift = shift;
            var f = new NativeFilterSpec();

            var (g2, f2, approx, ins, tables) = RoundTrip(g, f, $"vib_{delay}_{cmp}_{shift}");
            Assert.False(approx);
            Assert.True(ins.StPtr > 0);
            Assert.Equal((byte)(0x80 | cmp), tables.StL[ins.StPtr - 1]);
            Assert.Equal(shift, tables.StR[ins.StPtr - 1]);
            AssertGenomeFieldsEqual($"vib_{delay}_{cmp}_{shift}", g, g2, expectNormalizedImmediateVib: true);
            AssertRoundTripRenderParity($"vib_{delay}_{cmp}_{shift}", g, f, g2, f2);
        }

        // Also test VibDelay > 0 with HasVib == 0 (how mutate_genome leaves it)
        var gMut = MakeBase(ad: 0x19, sr: 0xD6, wtRows: [(0x41, 0x00)]);
        gMut.HasVib = 0;
        gMut.VibDelay = 14;
        gMut.VibCmp = 4;
        gMut.VibShift = 5;
        var (gMut2, fMut2, approxMut, insMut, _) = RoundTrip(gMut, new NativeFilterSpec(), "vib_mut");
        Assert.False(approxMut);
        Assert.True(insMut.StPtr > 0);
        Assert.Equal((byte)1, gMut2.HasVib);
        Assert.Equal((byte)14, gMut2.VibDelay);
        Assert.Equal((byte)4, gMut2.VibCmp);
        Assert.Equal((byte)5, gMut2.VibShift);
        AssertRoundTripRenderParity("vib_mut", gMut, new NativeFilterSpec(), gMut2, fMut2);
    }

    [Fact]
    public void RoundTrip_WavetableWithDelayRows_MatchesFieldsAndAudio()
    {
        var g = MakeBase(
            ad: 0x09, sr: 0xA8,
            wtRows: [(0x41, 0x00), (0x02, 0x80), (0x11, 0x00), (0x01, 0x80), (0x21, 0x00)]);
        g.PtInit = 0x0480;
        var f = new NativeFilterSpec();

        var (g2, f2, approx, _, _) = RoundTrip(g, f, "wt_delay");
        Assert.False(approx);
        AssertGenomeFieldsEqual("wt_delay", g, g2);
        AssertRoundTripRenderParity("wt_delay", g, f, g2, f2);
    }

    [Fact]
    public void RoundTrip_WavetableWithLoop_MatchesFieldsAndAudio()
    {
        var g = MakeBase(
            ad: 0x08, sr: 0xB6,
            wtRows: [(0x51, 0x00), (0x41, 0x00), (0x41, 0x0C), (0x41, 0x07)]);
        g.WtLoop = 1;
        g.PtInit = 0x0580;
        var f = new NativeFilterSpec();

        var (g2, f2, approx, ins, tables) = RoundTrip(g, f, "wt_loop");
        Assert.False(approx);
        Assert.Equal((byte)((ins.WtPtr + 1) & 0xFF), tables.WtR[ins.WtPtr + 3]);
        AssertGenomeFieldsEqual("wt_loop", g, g2);
        AssertRoundTripRenderParity("wt_loop", g, f, g2, f2);
    }

    [Fact]
    public void RoundTrip_Wavetable16Rows_WithF5F6AndF1F2Commands_MatchesFieldsAndAudio()
    {
        var g = MakeBase(
            ad: 0x0A, sr: 0xD6,
            wtRows:
            [
                (0x41, 0x00),
                (0xF1, 0x0C),
                (0x01, 0x80),
                (0xF2, 0x0C),
                (0xF5, 0x06),
                (0xF6, 0x84),
                (0x21, 0x00),
                (0x01, 0x80),
                (0x51, 0x00),
                (0x01, 0x80),
                (0x41, 0x00),
                (0x01, 0x80),
                (0x11, 0x00),
                (0x01, 0x80),
                (0x41, 0x00),
                (0x21, 0x00),
            ]);
        g.WtLoop = 14;
        g.PtInit = 0x0600;
        var f = new NativeFilterSpec();

        var (g2, f2, approx, _, _) = RoundTrip(g, f, "wt_16_cmd");
        Assert.False(approx);
        AssertGenomeFieldsEqual("wt_16_cmd", g, g2);
        AssertRoundTripRenderParity("wt_16_cmd", g, f, g2, f2);
    }

    [Fact]
    public void RoundTrip_NoiseOnset_MatchesFieldsAndAudio()
    {
        var g = MakeBase(
            ad: 0x06, sr: 0x52,
            wtRows: [(0x81, 0xD0), (0x41, 0x00), (0x11, 0x00)]);
        g.PtInit = 0x0400;
        var f = new NativeFilterSpec();

        var (g2, f2, approx, _, _) = RoundTrip(g, f, "noise_onset");
        Assert.False(approx);
        AssertGenomeFieldsEqual("noise_onset", g, g2);
        AssertRoundTripRenderParity("noise_onset", g, f, g2, f2);
    }

    [Fact]
    public void RoundTrip_RingModStyle_MatchesFieldsAndAudio()
    {
        var g = MakeBase(
            ad: 0x0A, sr: 0x88,
            gateTimer: 0x02,
            firstWave: 0x09,
            wtRows: [(0x15, 0x00), (0x55, 0x00)]);
        g.PtInit = 0x0580;
        var f = new NativeFilterSpec();

        var (g2, f2, approx, _, _) = RoundTrip(g, f, "ringmod");
        Assert.False(approx);
        AssertGenomeFieldsEqual("ringmod", g, g2);
        AssertRoundTripRenderParity("ringmod", g, f, g2, f2);
    }

    [Fact]
    public void RoundTrip_FilterStatic_MatchesFieldsAndAudio()
    {
        var g = MakeBase(ad: 0x19, sr: 0xC6, wtRows: [(0x21, 0x00)]);
        var f = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 0x68,
            FiltRes = 3,
            FiltVoiceMask = 0x07,
        };

        var (g2, f2, approx, ins, _) = RoundTrip(g, f, "flt_static");
        Assert.False(approx);
        Assert.True(ins.FtPtr > 0);
        AssertGenomeFieldsEqual("flt_static", g, g2);
        AssertFilterFieldsEqual(f, f2);
        AssertRoundTripRenderParity("flt_static", g, f, g2, f2);
    }

    [Fact]
    public void RoundTrip_FilterLfo_MatchesFieldsAndAudio()
    {
        var g = MakeBase(ad: 0x19, sr: 0xD6, wtRows: [(0x51, 0x00)]);
        g.PtInit = 0x0500;
        var f = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterBp,
            FiltCutoff = 0x70,
            FiltRes = 4,
            FiltVoiceMask = 0x03,
            FiltLfoTicks = 16,
            FiltLfoSpeed = 5,
        };

        var (g2, f2, approx, ins, tables) = RoundTrip(g, f, "flt_lfo");
        Assert.False(approx);
        Assert.Equal((byte)(ins.FtPtr + 2), tables.FtR[ins.FtPtr + 3]);
        AssertGenomeFieldsEqual("flt_lfo", g, g2);
        AssertFilterFieldsEqual(f, f2);
        AssertRoundTripRenderParity("flt_lfo", g, f, g2, f2);
    }

    [Fact]
    public void RoundTrip_FilterEnvSweep_And_EnvDeltaLfo_MatchesFieldsAndAudio()
    {
        var g = MakeBase(ad: 0x09, sr: 0x97, wtRows: [(0x21, 0x00)]);
        var fEnv = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 0x30,
            FiltRes = 2,
            FiltVoiceMask = 0x07,
            FiltEnvStart = 0xB8,
            FiltEnvTicks = 12,
            FiltEnvStep = -8,
        };

        var (g2, f2, approx, _, _) = RoundTrip(g, fEnv, "flt_env_sweep");
        Assert.False(approx);
        AssertGenomeFieldsEqual("flt_env_sweep", g, g2);
        AssertFilterFieldsEqual(fEnv, f2);
        AssertRoundTripRenderParity("flt_env_sweep", g, fEnv, g2, f2);

        var fDeltaLfo = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLpBp,
            FiltCutoff = 0x80,
            FiltRes = 3,
            FiltVoiceMask = 0x03,
            FiltEnvTicks = 6,
            FiltEnvDelta = -4,
            FiltLfoTicks = 12,
            FiltLfoSpeed = 3,
        };

        var (g3, f3, approx3, _, _) = RoundTrip(g, fDeltaLfo, "flt_delta_lfo");
        Assert.False(approx3);
        AssertGenomeFieldsEqual("flt_delta_lfo", g, g3);
        AssertFilterFieldsEqual(fDeltaLfo, f3);
        AssertRoundTripRenderParity("flt_delta_lfo", g, fDeltaLfo, g3, f3);
    }

    [Fact]
    public void TableEmitter_DeduplicatesIdenticalTables()
    {
        var tables = new SongTables();
        var emitter = new TableEmitter(tables);

        var g = MakeBase(ad: 0x19, sr: 0xC6, wtRows: [(0x41, 0x00), (0x11, 0x00)]);
        g.PtInit = 0x0580;
        g.PtAttTicks = 4;
        g.PtAttDelta = 12;
        g.PtLfoTicks = 20;
        g.PtLfoSpeed = 6;
        g.HasVib = 1;
        g.VibDelay = 16;
        g.VibCmp = 4;
        g.VibShift = 4;
        var f = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 0x60,
            FiltRes = 2,
            FiltVoiceMask = 0x07,
            FiltLfoTicks = 16,
            FiltLfoSpeed = 4,
        };

        var instruments = new List<InstrumentDef>();
        int? id1 = GenomeTables.ExportGenomeAsInstrument(instruments, tables, emitter, in g, "inst1", perNoteFilter: f);
        int wtAfter1 = tables.WtL.Count;
        int ptAfter1 = tables.PtL.Count;
        int ftAfter1 = tables.FtL.Count;
        int stAfter1 = tables.StL.Count;

        int? id2 = GenomeTables.ExportGenomeAsInstrument(instruments, tables, emitter, in g, "inst2", perNoteFilter: f);
        Assert.NotNull(id1);
        Assert.NotNull(id2);
        Assert.Equal(wtAfter1, tables.WtL.Count);
        Assert.Equal(ptAfter1, tables.PtL.Count);
        Assert.Equal(ftAfter1, tables.FtL.Count);
        Assert.Equal(stAfter1, tables.StL.Count);
        Assert.Equal(instruments[0].WtPtr, instruments[1].WtPtr);
        Assert.Equal(instruments[0].PtPtr, instruments[1].PtPtr);
        Assert.Equal(instruments[0].FtPtr, instruments[1].FtPtr);
        Assert.Equal(instruments[0].StPtr, instruments[1].StPtr);
    }

    [Fact]
    public void ReadGenome_StaticPulseInstruments_NoPhantomLfoOrMisreadAtt()
    {
        var build = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);

        // Inst #2 Traversfloete has static PT [(0x88, 0x00)] -> PtAttTicks=0, PtLfoSpeed=0, PtLfoTicks=0
        var (g2, _, approx2) = GenomeTables.ReadGenome(build.Instruments[1], build.Tables, 1);
        Assert.False(approx2);
        Assert.Equal((ushort)0x0800, g2.PtInit);
        Assert.Equal((byte)0, g2.PtAttTicks);
        Assert.Equal((sbyte)0, g2.PtAttDelta);
        Assert.Equal((byte)0, g2.PtLfoTicks);
        Assert.Equal((byte)0, g2.PtLfoSpeed);

        // Inst #1 Holzfloete sustains on triangle (0x11), so SidTables Phase-4 keeps static PT [(0x87, 0x40)]
        var (g1, _, approx1) = GenomeTables.ReadGenome(build.Instruments[0], build.Tables, 1);
        Assert.False(approx1);
        Assert.Equal((ushort)0x0740, g1.PtInit);
        Assert.Equal((byte)0, g1.PtAttTicks);
        Assert.Equal((sbyte)0, g1.PtAttDelta);
        Assert.Equal((byte)0, g1.PtLfoTicks);
        Assert.Equal((byte)0, g1.PtLfoSpeed);

        // Inst #4 Schalmei/Pommer sustains on pulse (0x41), so it keeps LFO PT [(0x82,0x00),(0x22,0x0C),(0x22,0xF4)]
        var (g4, _, approx4) = GenomeTables.ReadGenome(build.Instruments[3], build.Tables, 1);
        Assert.False(approx4);
        Assert.Equal((ushort)0x0200, g4.PtInit);
        Assert.Equal((byte)0, g4.PtAttTicks);
        Assert.Equal((sbyte)0, g4.PtAttDelta);
        Assert.Equal((byte)0x22, g4.PtLfoTicks);
        Assert.Equal((byte)12, g4.PtLfoSpeed);
    }

    [Fact]
    public void EmitFilterRows_PreventsModulo256Wrap_UpAndDown()
    {
        var g = MakeBase(ad: 0x19, sr: 0xC6, wtRows: [(0x41, 0x00)]);
        var fUp = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 0xFF,
            FiltRes = 0x02,
            FiltVoiceMask = 0x01,
            FiltEnvStart = 189,
            FiltEnvTicks = 10,
            FiltEnvStep = 10, // 189 + 10*10 = 289 (would wrap to 33 mod 256!)
        };
        var tablesUp = new SongTables();
        var emitterUp = new TableEmitter(tablesUp);
        var instsUp = new List<InstrumentDef>();
        int? idUp = GenomeTables.ExportGenomeAsInstrument(instsUp, tablesUp, emitterUp, in g, "wrap_up", perNoteFilter: fUp, midiPitch: 60, is6581: false);
        Assert.NotNull(idUp);
        int ptrUp = instsUp[0].FtPtr - 1;
        // Row 0: mode/res, Row 1: (0x00, envStart), Row 2: (safeTicks, step), Row 3: (0x00, fCut)
        Assert.Equal((byte)6, tablesUp.FtL[ptrUp + 2]); // (255 - 189) / 10 = 6
        Assert.InRange(189 + tablesUp.FtL[ptrUp + 2] * 10, 0x04, 0xFF);

        var fDown = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 0x04,
            FiltRes = 0x02,
            FiltVoiceMask = 0x01,
            FiltEnvStart = 160,
            FiltEnvTicks = 28,
            FiltEnvStep = -14, // 160 - 28*14 = -232 (would wrap below 0!)
        };
        var tablesDn = new SongTables();
        var emitterDn = new TableEmitter(tablesDn);
        var instsDn = new List<InstrumentDef>();
        int? idDn = GenomeTables.ExportGenomeAsInstrument(instsDn, tablesDn, emitterDn, in g, "wrap_dn", perNoteFilter: fDown, midiPitch: 60, is6581: false);
        Assert.NotNull(idDn);
        int ptrDn = instsDn[0].FtPtr - 1;
        Assert.Equal((byte)11, tablesDn.FtL[ptrDn + 2]); // (160 - 4) / 14 = 11
        Assert.InRange(160 - tablesDn.FtL[ptrDn + 2] * 14, 0x04, 0xFF);

        // Already at ceiling with positive step -> sweep row omitted cleanly (next row is terminator 0xFF!)
        var fAtMax = fUp;
        fAtMax.FiltEnvStart = 0xFF;
        var tablesMx = new SongTables();
        var emitterMx = new TableEmitter(tablesMx);
        var instsMx = new List<InstrumentDef>();
        int? idMx = GenomeTables.ExportGenomeAsInstrument(instsMx, tablesMx, emitterMx, in g, "wrap_max", perNoteFilter: fAtMax, midiPitch: 60, is6581: false);
        Assert.NotNull(idMx);
        int ptrMx = instsMx[0].FtPtr - 1;
        Assert.Equal((byte)0x00, tablesMx.FtL[ptrMx + 1]);
        Assert.Equal((byte)0xFF, tablesMx.FtR[ptrMx + 1]);
        Assert.Equal((byte)0xFF, tablesMx.FtL[ptrMx + 2]); // terminator (no sweep row emitted!)
        Assert.Equal((byte)0x00, tablesMx.FtR[ptrMx + 2]);

        // Keytracking-pushed wrap (FiltRes=0x42 -> 100% KT at midiPitch=96)
        var fKt = fUp;
        fKt.FiltEnvStart = 200;
        fKt.FiltEnvTicks = 20;
        fKt.FiltEnvStep = 10;
        fKt.FiltRes = 0x42;
        var tablesKt = new SongTables();
        var emitterKt = new TableEmitter(tablesKt);
        var instsKt = new List<InstrumentDef>();
        int? idKt = GenomeTables.ExportGenomeAsInstrument(instsKt, tablesKt, emitterKt, in g, "wrap_kt", perNoteFilter: fKt, midiPitch: 96, is6581: false);
        Assert.NotNull(idKt);
        int ptrKt = instsKt[0].FtPtr - 1;
        byte ktRow1L = tablesKt.FtL[ptrKt + 1];
        byte ktRow1R = tablesKt.FtR[ptrKt + 1];
        byte ktRow2L = tablesKt.FtL[ptrKt + 2];
        byte ktRow2R = tablesKt.FtR[ptrKt + 2];
        Assert.Equal((byte)0x00, ktRow1L);
        Assert.True(ktRow2L == 0xFF || (ktRow2L >= 0x01 && ktRow2L <= 0x7F && ktRow1R + ktRow2L * unchecked((sbyte)ktRow2R) <= 0xFF));

        // FiltEnvDelta cap
        var fDelta = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 220,
            FiltRes = 0x02,
            FiltVoiceMask = 0x01,
            FiltEnvTicks = 10,
            FiltEnvDelta = 10, // 220 + 10*10 = 320 (would wrap!)
        };
        var tablesDl = new SongTables();
        var emitterDl = new TableEmitter(tablesDl);
        var instsDl = new List<InstrumentDef>();
        int? idDl = GenomeTables.ExportGenomeAsInstrument(instsDl, tablesDl, emitterDl, in g, "wrap_delta", perNoteFilter: fDelta, midiPitch: 60, is6581: false);
        Assert.NotNull(idDl);
        int ptrDl = instsDl[0].FtPtr - 1;
        Assert.Equal((byte)3, tablesDl.FtL[ptrDl + 2]); // (255 - 220) / 10 = 3
        Assert.InRange(220 + tablesDl.FtL[ptrDl + 2] * 10, 0x04, 0xFF);

        // Raw FtLen > 0 path with 0x80 mode row (no 0x00 after it -> must preserve prior curCut!)
        var fRaw = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 200,
            FiltRes = 0x02,
            FiltVoiceMask = 0x01,
            FtLen = 4,
            FtLoop = -1,
        };
        unsafe
        {
            fRaw.FtL[0] = 0x00; fRaw.FtR[0] = 200;
            fRaw.FtL[1] = 0x90; fRaw.FtR[1] = 0x21; // mode/res without 0x00 -> keeps curCut=200!
            fRaw.FtL[2] = 20;   fRaw.FtR[2] = 10;   // 200 + 20*10 = 400 -> capped to 5 ticks (250)
            fRaw.FtL[3] = 0x00; fRaw.FtR[3] = 250;
        }
        var tablesRw = new SongTables();
        var emitterRw = new TableEmitter(tablesRw);
        var instsRw = new List<InstrumentDef>();
        int? idRw = GenomeTables.ExportGenomeAsInstrument(instsRw, tablesRw, emitterRw, in g, "wrap_raw", perNoteFilter: fRaw, midiPitch: 60, is6581: false);
        Assert.NotNull(idRw);
        int ptrRw = instsRw[0].FtPtr - 1;
        Assert.Equal((byte)5, tablesRw.FtL[ptrRw + 2]); // (255 - 200) / 10 = 5
        Assert.Equal((byte)10, tablesRw.FtR[ptrRw + 2]);

        // Raw FtLen > 0 drifting loop (no 0x00 reset in loop, net delta != 0) -> loop disabled (0x00), row preserved as hold
        var fLoopDrift = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FtLen = 3,
            FtLoop = 1,
        };
        unsafe
        {
            fLoopDrift.FtL[0] = 0x00; fLoopDrift.FtR[0] = 100;
            fLoopDrift.FtL[1] = 6;    fLoopDrift.FtR[1] = 4;
            fLoopDrift.FtL[2] = 6;    fLoopDrift.FtR[2] = unchecked((byte)(sbyte)-2); // net delta = +12 != 0
        }
        var tablesLd = new SongTables();
        var emitterLd = new TableEmitter(tablesLd);
        var instsLd = new List<InstrumentDef>();
        int? idLd = GenomeTables.ExportGenomeAsInstrument(instsLd, tablesLd, emitterLd, in g, "wrap_loop_drift", perNoteFilter: fLoopDrift, midiPitch: 60, is6581: false);
        Assert.NotNull(idLd);
        int ptrLd = instsLd[0].FtPtr - 1;
        Assert.Equal((byte)0xFF, tablesLd.FtL[ptrLd + 3]);
        Assert.Equal((byte)0x00, tablesLd.FtR[ptrLd + 3]); // drifting loop safely terminated
        // Raw symmetric loop (net delta == 0) keeps its loop target intact!
        var fLoopSym = fLoopDrift;
        unsafe { fLoopSym.FtR[2] = unchecked((byte)(sbyte)-4); }
        var tablesLs = new SongTables();
        var emitterLs = new TableEmitter(tablesLs);
        var instsLs = new List<InstrumentDef>();
        int? idLs = GenomeTables.ExportGenomeAsInstrument(instsLs, tablesLs, emitterLs, in g, "wrap_loop_sym", perNoteFilter: fLoopSym, midiPitch: 60, is6581: false);
        Assert.NotNull(idLs);
        int ptrLs = instsLs[0].FtPtr - 1;
        Assert.Equal((byte)0xFF, tablesLs.FtL[ptrLs + 3]);
        Assert.Equal((byte)(ptrLs + 2), tablesLs.FtR[ptrLs + 3]); // 1-based ptr to row 1 preserved!

        // Sweep inside loop BEFORE first 0x00 reset must disable loop (prevents iter-2 wrap)
        var fLoopPreReset = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FtLen = 4,
            FtLoop = 1,
        };
        unsafe
        {
            fLoopPreReset.FtL[0] = 0x90; fLoopPreReset.FtR[0] = 0x21;
            fLoopPreReset.FtL[1] = 10;   fLoopPreReset.FtR[1] = 20;
            fLoopPreReset.FtL[2] = 0x00; fLoopPreReset.FtR[2] = 0xF0;
            fLoopPreReset.FtL[3] = 10;   fLoopPreReset.FtR[3] = 5;
        }
        var tablesPr = new SongTables();
        var emitterPr = new TableEmitter(tablesPr);
        var instsPr = new List<InstrumentDef>();
        int? idPr = GenomeTables.ExportGenomeAsInstrument(instsPr, tablesPr, emitterPr, in g, "wrap_loop_prereset", perNoteFilter: fLoopPreReset, midiPitch: 60, is6581: false);
        Assert.NotNull(idPr);
        int ptrPr = instsPr[0].FtPtr - 1;
        Assert.Equal((byte)0xFF, tablesPr.FtL[ptrPr + 4]);
        Assert.Equal((byte)0x00, tablesPr.FtR[ptrPr + 4]);
    }
}
