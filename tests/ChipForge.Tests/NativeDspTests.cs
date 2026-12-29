using ChipForge.Core;

namespace ChipForge.Tests;

public class NativeDspTests
{
    private static unsafe NativeSidGenome MakeGenome(byte wave, byte ad = 0x09, byte sr = 0xA6)
    {
        var g = new NativeSidGenome
        {
            Ad = ad,
            Sr = sr,
            GateTimer = 0x02,
            FirstWave = 0x09,
            WtLen = 1,
            WtLoop = -1,
            PtInit = 0x0800,
            PtLfoTicks = 28,
            PtLfoSpeed = 10,
            VibCmp = 4,
            VibShift = 4,
            RingModRatio = 1.498f,
            MaxGateSec = 0.5f,
            DurRows = 8,
        };
        g.WtWave[0] = wave;
        g.WtNote[0] = 0x00;
        return g;
    }

    [Theory]
    [InlineData((byte)0x11, (byte)0)] // Tri 8580
    [InlineData((byte)0x21, (byte)0)] // Saw 8580
    [InlineData((byte)0x41, (byte)0)] // Pulse 8580
    [InlineData((byte)0x51, (byte)0)] // Tri+Pulse 8580
    [InlineData((byte)0x61, (byte)1)] // Saw+Pulse 6581
    [InlineData((byte)0x71, (byte)0)] // Tri+Saw+Pulse 8580
    [InlineData((byte)0x81, (byte)0)] // Noise 8580
    public unsafe void SynthGenome_ProducesAudibleSignalAcrossWaveformsAndChips(byte wave, byte is6581)
    {
        Assert.True(NativeDsp.IsAvailable());
        var g = MakeGenome(wave);
        var f = new NativeFilterSpec { FiltEnabled = 1, FiltMode = 0x90, FiltCutoff = 0x70, FiltRes = 3, FiltVoiceMask = 0x03 };

        float[] buf = new float[22050];
        fixed (float* pBuf = buf)
        {
            nuint n = NativeDsp.chipforge_synth_genome(in g, in f, 60, 0.35f, 1.0f, 1, 22050, is6581, 1, 1, pBuf, (nuint)buf.Length, out float peak);
            Assert.True(n > 1000);
            Assert.True(peak > 0.1f);
            Assert.True(buf.Take((int)n).Max(Math.Abs) > 0.02f);
        }
    }

    [Fact]
    public unsafe void EvalLoss_SelfLossNearZero_MismatchedHigher()
    {
        var targetG = MakeGenome(0x21, ad: 0x08, sr: 0xB5);
        var otherG = MakeGenome(0x11, ad: 0x5A, sr: 0x42);
        var f = new NativeFilterSpec { FiltEnabled = 1, FiltMode = 0x90, FiltCutoff = 0x60, FiltRes = 2, FiltVoiceMask = 0x03 };

        float[] refWav = new float[22050];
        nuint refLen;
        fixed (float* pRef = refWav)
        {
            refLen = NativeDsp.chipforge_synth_genome(in targetG, in f, 60, 0.35f, 1.0f, 1, 22050, 0, 1, 1, pRef, (nuint)refWav.Length, out _);
            float*[] ptrs = [pRef];
            nuint[] lens = [refLen];
            var sample = new NativeNoteSample { MidiPitch = 60, GateSec = 0.35f, VelocityDyn = 1.0f };

            fixed (float** ppPtrs = ptrs)
            fixed (nuint* pLens = lens)
            {
                float selfLoss = NativeDsp.chipforge_eval_loss_ex(ppPtrs, pLens, &sample, 1, in targetG, in f, 22050, 0, 1, 1, 0.0f, 0, 0);
                float diffLoss = NativeDsp.chipforge_eval_loss_ex(ppPtrs, pLens, &sample, 1, in otherG, in f, 22050, 0, 1, 1, 0.0f, 0, 0);
                Assert.True(selfLoss < 1e-4f, $"Expected self-loss ~0, got {selfLoss}");
                Assert.True(diffLoss > selfLoss + 0.05f, $"Expected mismatched loss > self-loss, got {diffLoss} vs {selfLoss}");
            }
        }
    }

    [Fact]
    public unsafe void OptimizeInstrument_ReducesLossFromMismatchedSeed()
    {
        var targetG = MakeGenome(0x41, ad: 0x06, sr: 0xD4);
        var seedG = MakeGenome(0x11, ad: 0x39, sr: 0x68);
        var f = new NativeFilterSpec { FiltEnabled = 1, FiltMode = 0x90, FiltCutoff = 0x68, FiltRes = 2, FiltVoiceMask = 0x03 };

        float[] refWav = new float[22050];
        fixed (float* pRef = refWav)
        {
            nuint refLen = NativeDsp.chipforge_synth_genome(in targetG, in f, 60, 0.35f, 1.0f, 1, 22050, 0, 1, 1, pRef, (nuint)refWav.Length, out _);
            float*[] ptrs = [pRef];
            nuint[] lens = [refLen];
            var sample = new NativeNoteSample { MidiPitch = 60, GateSec = 0.35f, VelocityDyn = 1.0f };

            fixed (float** ppPtrs = ptrs)
            fixed (nuint* pLens = lens)
            {
                int rc = NativeDsp.chipforge_optimize_instrument(
                    ppPtrs, pLens, &sample, 1, in seedG, in f, 45, 1364UL, 1, 22050, 0, 1, 0.0f,
                    out var bestG, out float initLoss, out float bestLoss);
                Assert.Equal(0, rc);
                Assert.True(bestLoss <= initLoss, $"Expected bestLoss <= initLoss ({bestLoss} <= {initLoss})");
                Assert.True(bestG.WtLen >= 1);
            }
        }
    }

    [Fact]
    public unsafe void RenderSf2Probe_FallbackProducesAudibleSignal()
    {
        float[] buf = new float[16000];
        int[] progs = [40];
        fixed (int* pProgs = progs)
        fixed (float* pBuf = buf)
        {
            nuint n = NativeDsp.chipforge_render_sf2_probe(null, pProgs, (nuint)progs.Length, 60, 0.25f, 0.45f, 22050, 0, pBuf, (nuint)buf.Length);
            Assert.True(n > 5000);
            Assert.True(buf.Take((int)n).Max(Math.Abs) > 0.05f);

            nuint np = NativeDsp.chipforge_render_sf2_probe(null, pProgs, 0, 36, 0.14f, 0.30f, 22050, 1, pBuf, (nuint)buf.Length);
            Assert.True(np > 3000);
            Assert.True(buf.Take((int)np).Max(Math.Abs) > 0.05f);
        }
    }

    [Fact]
    public void RustAutotuneHook_OptimizesInstrumentsAndFilters()
    {
        var buildRes = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
        var events = new List<QuantizedEvent>
        {
            new() { R0 = 0, R1 = 8, Pitch = 60, Prog = 40, Dyn = 0.85, Progs = [40] },
            new() { R0 = 8, R1 = 16, Pitch = 64, Prog = 40, Dyn = 0.85, Progs = [40] },
            new() { R0 = 16, R1 = 24, Pitch = 48, Prog = 42, Dyn = 0.80, Progs = [42] },
        };
        var percEvents = new List<QuantizedEvent>
        {
            new() { R0 = 0, R1 = 2, Pitch = 36, Prog = 128, Dyn = 1.0, RawDrumNote = 36, Progs = [128] },
        };

        var req = new AutotuneRequest(
            events, buildRes.Instruments, buildRes.Tables, buildRes.FxPtrs,
            new Dictionary<string, LoudnessProfileEntry>(), 0.08, "8580", 16, 1, 0.0, "auto",
            new HashSet<int>(), percEvents, 1, ["8580"], "orchestral", true, 4, null, false);

        var hook = new RustAutotuneHook(soundFontPath: null, iterations: 30, seed: 1364);
        var res = hook.AutotuneSongInstruments(req);

        Assert.NotEmpty(res.Sections);
        Assert.NotEmpty(res.InstMap);
        Assert.NotNull(res.PercInstMap);
        Assert.True(res.PercInstMap!.ContainsKey(36));
        int pid = res.PercInstMap[36];
        Assert.True(buildRes.Instruments[pid - 1].DrumLayerInstId > 0);
    }

    [Fact]
    public unsafe void OptimizeDrum_And_RefineLegatoRetrigger_FromCSharp()
    {
        float[] drumRef = new float[8000];
        fixed (float* pDrum = drumRef)
        {
            nuint dn = NativeDsp.chipforge_render_sf2_probe(null, null, 0, 36, 0.14f, 0.32f, 22050, 1, pDrum, (nuint)drumRef.Length);
            Assert.True(dn > 500);
            var sample = new NativeNoteSample { MidiPitch = 36, GateSec = 0.14f, VelocityDyn = 1.0f };
            var seedD = MakeGenome(0x81, ad: 0x06, sr: 0x42);
            int rcD = NativeDsp.chipforge_optimize_drum_ex(pDrum, dn, in sample, in seedD, 40, 1364UL, 22050, 0, 1, 0, out var bestD, out var bestDrumFilt, out float initL, out float bestL);
            Assert.Equal(0, rcD);
            Assert.Equal(0, bestDrumFilt.FiltEnabled);
            Assert.True(bestL <= initL);
            Assert.True(bestD.WtLen >= 1);
        }

        var gLeg = MakeGenome(0x21, ad: 0x56, sr: 0xC5);
        var filt = new NativeFilterSpec { FiltEnabled = 0, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x60, FiltRes = 1, FiltVoiceMask = 0x03 };
        float[] legRef = new float[16000];
        fixed (float* pLeg = legRef)
        {
            nuint ln = NativeDsp.chipforge_synth_genome(in gLeg, in filt, 60, 0.35f, 1.0f, 1, 22050, 0, 1, 1, pLeg, (nuint)legRef.Length, out _);
            var sLeg = new NativeNoteSample { MidiPitch = 60, GateSec = 0.35f, VelocityDyn = 1.0f };
            int rcL = NativeDsp.chipforge_refine_legato_retrigger(pLeg, ln, in sLeg, in gLeg, in filt, 22050, 0, 1, 0.0f, out var outLeg);
            Assert.Equal(0, rcL);
            Assert.True(outLeg.WtLen >= 1);
        }
    }

    [Fact]
    public unsafe void SearchOptions_LayoutAndEffortPresets_MatchPhase3Spec()
    {
        Assert.Equal(32, sizeof(NativeSearchOptions));

        var fast = SearchOptionsPresets.Fast();
        Assert.Equal((uint)32, fast.Options.StructSize);
        Assert.Equal((uint)22050, fast.SampleRateHint);
        Assert.Equal((byte)0, fast.Options.EnableOnsetAlign);
        Assert.Equal((byte)0, fast.Options.EnableAnalyticalSeeds);
        Assert.Equal((byte)0, fast.Options.EnableCoordPolish);
        Assert.Equal((byte)0, fast.Options.EnableAaDecimation);
        Assert.Equal((byte)0, fast.Options.Enable48kPolish);
        Assert.Equal((byte)0, fast.Options.MaxInnerThreads);

        var normal = SearchOptionsPresets.Normal();
        Assert.Equal((uint)32, normal.Options.StructSize);
        Assert.Equal((uint)22050, normal.SampleRateHint);
        Assert.Equal((byte)1, normal.Options.EnableOnsetAlign);
        Assert.Equal((byte)1, normal.Options.EnableAnalyticalSeeds);
        Assert.Equal((byte)1, normal.Options.EnableCoordPolish);
        Assert.Equal((byte)1, normal.Options.EnableAaDecimation);
        Assert.Equal((byte)0, normal.Options.Enable48kPolish);
        Assert.Equal((byte)0, normal.Options.MaxInnerThreads);

        foreach (var eff in new[] { AutotuneEffort.Thorough, AutotuneEffort.Exhaustive })
        {
            var cfg = SearchOptionsPresets.Get(eff);
            Assert.Equal((uint)32, cfg.Options.StructSize);
            Assert.Equal((uint)48000, cfg.SampleRateHint);
            Assert.Equal((byte)1, cfg.Options.EnableOnsetAlign);
            Assert.Equal((byte)1, cfg.Options.EnableAnalyticalSeeds);
            Assert.Equal((byte)1, cfg.Options.EnableCoordPolish);
            Assert.Equal((byte)1, cfg.Options.EnableAaDecimation);
            Assert.Equal((byte)1, cfg.Options.Enable48kPolish);
            Assert.Equal((byte)0, cfg.Options.MaxInnerThreads);
        }
    }

    [Fact]
    public unsafe void MaxInnerThreads_InlineMatchesGlobalRayon_BitIdentical()
    {
        var seedG = MakeGenome(0x41, ad: 0x19, sr: 0xA8);
        var f = new NativeFilterSpec();
        int[] progs = [40];
        float[] refWav = new float[22050];
        fixed (int* pProgs = progs)
        fixed (float* pRef = refWav)
        {
            nuint len = NativeDsp.chipforge_render_sf2_probe(null, pProgs, 1, 60, 0.35f, 0.60f, 22050, 0, pRef, (nuint)refWav.Length);
            float*[] ptrs = [pRef];
            nuint[] lens = [len];
            var sample = new NativeNoteSample { MidiPitch = 60, GateSec = 0.35f, VelocityDyn = 0.8f };
            var optsGlobal = SearchOptionsPresets.Normal().Options;
            var optsInline = optsGlobal;
            optsInline.MaxInnerThreads = 1;

            fixed (float** ppPtrs = ptrs)
            fixed (nuint* pLens = lens)
            {
                int rc0 = NativeDsp.chipforge_optimize_instrument_ex(
                    ppPtrs, pLens, &sample, 1, in seedG, in f, 60, 1364UL, 1, 22050, 0, 1, 0f,
                    out var g0, out float i0, out float b0, in optsGlobal);
                int rc1 = NativeDsp.chipforge_optimize_instrument_ex(
                    ppPtrs, pLens, &sample, 1, in seedG, in f, 60, 1364UL, 1, 22050, 0, 1, 0f,
                    out var g1, out float i1, out float b1, in optsInline);

                Assert.Equal(0, rc0);
                Assert.Equal(0, rc1);
                Assert.Equal(BitConverter.SingleToInt32Bits(i0), BitConverter.SingleToInt32Bits(i1));
                Assert.Equal(BitConverter.SingleToInt32Bits(b0), BitConverter.SingleToInt32Bits(b1));
                Assert.Equal(g0.Ad, g1.Ad);
                Assert.Equal(g0.Sr, g1.Sr);
                Assert.Equal(g0.PtInit, g1.PtInit);
                Assert.Equal(g0.WtLen, g1.WtLen);
            }
        }
    }

    [Fact]
    public unsafe void RefineInstrumentVariantsEx_StructLayout252AndPreferredFilterSmokeTest()
    {
        Assert.Equal(668, sizeof(NativeInstrumentVariantsResult));

        var targetG = MakeGenome(0x21, ad: 0x26, sr: 0xA6);
        var targetF = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = 0x90,
            FiltCutoff = 0x44,
            FiltRes = 3,
            FiltVoiceMask = 0x07,
        };
        float[] refWav = new float[48000];
        fixed (float* pRef = refWav)
        {
            nuint len = NativeDsp.chipforge_synth_genome(
                in targetG, in targetF, 60, 0.70f, 0.8f, 1, 48000, 0, 1, 1,
                pRef, (nuint)refWav.Length, out _);
            float*[] ptrs = [pRef];
            nuint[] lens = [len];
            var sample = new NativeNoteSample { MidiPitch = 60, GateSec = 0.70f, VelocityDyn = 0.8f };
            var dryWinner = MakeGenome(0x11, ad: 0x26, sr: 0xA6);
            var opts = SearchOptionsPresets.Normal().Options;

            fixed (float** ppPtrs = ptrs)
            fixed (nuint* pLens = lens)
            {
                int rc = NativeDsp.chipforge_refine_instrument_variants_ex(
                    ppPtrs, pLens, &sample, 1, in dryWinner, 48000, 0, 1, 0f, in opts, out var res);
                Assert.Equal(0, rc);
                Assert.Equal((byte)1, res.HasFiltered1v);
                Assert.True(res.Filtered1vLoss < res.Dry1vLoss - 0.015f);
                Assert.Equal((byte)1, res.Filtered1vFilter.FiltEnabled);
            }
        }
    }

    [Fact]
    public unsafe void CrossSidVariants_StructLayout420_And_RenderWithLayerVol()
    {
        Assert.Equal(828, sizeof(NativeCrossSidVariantsResult));

        var g1 = MakeGenome(0x21, ad: 0x09, sr: 0xC8);
        var g2 = MakeGenome(0x81, ad: 0x02, sr: 0x02);
        var g3 = MakeGenome(0x21, ad: 0x09, sr: 0xC8);
        NativeSidGenome* genomes = stackalloc NativeSidGenome[3] { g1, g2, g3 };
        NativeFilterSpec* filters = stackalloc NativeFilterSpec[3];
        float* detunes = stackalloc float[3] { 0f, 0f, 6f };
        byte* vols = stackalloc byte[3] { 15, 4, 15 };

        nuint monoLen = NativeDsp.chipforge_render_cross_sid_note_exact(
            genomes, filters, detunes, vols, 3, 60, 0.35f, 0.0f, 0.8f, 22050, 0, 1, 0, null, 0);
        Assert.True(monoLen > 1000);

        float[] mono = new float[monoLen];
        fixed (float* pMono = mono)
        {
            nuint w = NativeDsp.chipforge_render_cross_sid_note_exact(
                genomes, filters, detunes, vols, 3, 60, 0.35f, 0.0f, 0.8f, 22050, 0, 1, 0, pMono, monoLen);
            Assert.Equal(monoLen, w);
        }

        nuint stLen = NativeDsp.chipforge_render_cross_sid_note_stereo(
            genomes, filters, detunes, vols, 3, 60, 0.35f, 0.8f, 22050, 0, 1, 0, null, 0);
        Assert.Equal(monoLen * 2, stLen);
    }
}
