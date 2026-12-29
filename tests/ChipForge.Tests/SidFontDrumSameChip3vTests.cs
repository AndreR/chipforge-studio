using ChipForge.Core;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

public sealed class SidFontDrumSameChip3vTests
{
    private static unsafe NativeSidGenome MakeDrumGenome(byte wave, byte note, byte ad = 0x06, byte sr = 0x05, float rmRatio = 1.618f)
    {
        var g = new NativeSidGenome
        {
            Ad = ad,
            Sr = sr,
            GateTimer = 0x02,
            FirstWave = 0x09,
            WtLen = 1,
            WtLoop = -1,
            PtInit = 0x0400,
            RingModRatio = rmRatio,
        };
        g.WtWave[0] = wave;
        g.WtNote[0] = note;
        return g;
    }

    [Fact]
    public void BuildSameChip3vDrumTier_ValidatesRingModAndIndependentLegality()
    {
        var rm = MakeDrumGenome(0x15, 0x80 | 55); // Triangle + RingMod
        var noise = MakeDrumGenome(0x81, 0xD8, 0x04, 0x04);
        var tri = MakeDrumGenome(0x11, 0x80 | 55);
        var sync = MakeDrumGenome(0x13, 0x80 | 55); // Triangle + HardSync
        var filt = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = 0x90,
            FiltCutoff = 0x60,
            FiltRes = 0x04,
            FiltVoiceMask = 0x07,
        };

        // Legal 2-layer RingMod(2V) + 1V (Vol3 == 0).
        var validRm = new NativeDrum3SidResult
        {
            G1 = rm,
            F1 = filt,
            G2 = noise,
            Vol1 = 15,
            Vol2 = 15,
            Vol3 = 0,
            Loss3sid = 0.85f,
            Has3sid = 1,
        };
        var rmTier = SidFontBuilderService.BuildSameChip3vDrumTier(in validRm, "8580");
        Assert.NotNull(rmTier);
        Assert.Equal(SidFontTierKinds.SameChip3v, rmTier.Kind);
        Assert.Equal(3, rmTier.Voices);
        Assert.Equal(["8580"], rmTier.Chips);
        Assert.Equal(2, rmTier.Layers.Count);
        Assert.True(rmTier.NeedsFilter);
        Assert.True(rmTier.Layers[0].HasModBits());
        Assert.False(rmTier.Layers[1].HasModBits());
        Assert.Equal(0.85f, rmTier.Loss);
        Assert.NotNull(rmTier.TableCost);
        Assert.True(rmTier.TableCost.WtRows >= 2);
        Assert.True(rmTier.TableCost.FtRows >= 1);

        // Illegal 2-layer: secondary layer carries HardSync bit.
        var badRmSecondary = validRm with { G2 = sync };
        Assert.Null(SidFontBuilderService.BuildSameChip3vDrumTier(in badRmSecondary, "8580"));

        // Illegal 2-layer: Layer 0 missing mod bits (should be SameChip2v, not SameChip3v).
        var badRmMissing = validRm with { G1 = tri };
        Assert.Null(SidFontBuilderService.BuildSameChip3vDrumTier(in badRmMissing, "8580"));

        // Legal 3-layer independent SameChip3v (Vol3 == 15, zero mod bits on all 3 layers).
        var validIndep = new NativeDrum3SidResult
        {
            G1 = tri,
            F1 = filt,
            G2 = MakeDrumGenome(0x41, 0x80 | 60),
            F2 = filt,
            G3 = noise,
            Vol1 = 15,
            Vol2 = 15,
            Vol3 = 15,
            Loss3sid = 0.72f,
            Has3sid = 1,
        };
        var indepTier = SidFontBuilderService.BuildSameChip3vDrumTier(in validIndep, "8580");
        Assert.NotNull(indepTier);
        Assert.Equal(SidFontTierKinds.SameChip3v, indepTier.Kind);
        Assert.Equal(3, indepTier.Voices);
        Assert.Equal(["8580"], indepTier.Chips);
        Assert.Equal(3, indepTier.Layers.Count);
        Assert.All(indepTier.Layers, l => Assert.False(l.HasModBits()));
        Assert.Equal(0.72f, indepTier.Loss);

        // Illegal 3-layer: any layer carrying mod bits must be rejected.
        Assert.Null(SidFontBuilderService.BuildSameChip3vDrumTier(validIndep with { G1 = rm }, "8580"));
        Assert.Null(SidFontBuilderService.BuildSameChip3vDrumTier(validIndep with { G2 = sync }, "8580"));
        Assert.Null(SidFontBuilderService.BuildSameChip3vDrumTier(validIndep with { G3 = rm }, "8580"));
    }

    [Fact]
    public unsafe void NativeOptimizeDrumAllTiersEx_GatesAndBuildsValidSameChip3v()
    {
        if (!NativeDsp.IsAvailable())
            Assert.Skip("NativeDsp unavailable; skipping native SameChip3v drum test.");

        const uint sr = 24_000;
        const int pitch = 67;
        const float gateSec = 0.14f;
        const float totalSec = 0.30f;

        var gRm = MakeDrumGenome(0x15, 0x80 | (pitch - 12), 0x06, 0x05, 1.618f);
        var gNoise = MakeDrumGenome(0x81, 0xD8, 0x04, 0x04, 1.498f);
        NativeSidGenome[] layers = [gRm, gNoise];
        NativeFilterSpec[] filters = [default, default];
        float[] detunes = [0f, 0f];
        byte[] vols = [15, 15];

        float[] refWav = new float[(int)(sr * totalSec)];
        fixed (NativeSidGenome* pG = layers)
        fixed (NativeFilterSpec* pF = filters)
        fixed (float* pD = detunes)
        fixed (byte* pV = vols)
        fixed (float* pRef = refWav)
        {
            nuint written = NativeDsp.chipforge_render_cross_sid_note_exact(
                pG, pF, pD, pV, 2, pitch, gateSec, totalSec, 1.0f, sr, 0, 1, 0, pRef, (nuint)refWav.Length);
            Assert.True(written > 0);
        }

        var seed1v = MakeDrumGenome(0x11, 0x80 | (pitch - 12), 0x04, 0x04, 1.498f);
        fixed (float* pRef = refWav)
        {
            // Opt-in disabled -> no SameChip2v / SameChip3v emitted.
            NativeSidGenome dryGOff = default;
            float dryLOff = 0f;
            NativeDrum2SidResult r2Off = default, sc2Off = default;
            NativeDrum3SidResult sc3Off = default, r3Off = default;
            int rcOff = NativeDsp.chipforge_optimize_drum_all_tiers_ex(
                pRef, (nuint)refWav.Length, gateSec, pitch, sr, 0, 1, 4, 0x1234UL,
                enableCrossSid: 0, enableSameChipMv: 0, enable3sid: 0,
                &seed1v, &dryGOff, &dryLOff, &r2Off, &sc2Off, &sc3Off, &r3Off);
            Assert.Equal(0, rcOff);
            Assert.Equal(0, sc2Off.Has2sid);
            Assert.Equal(0, sc3Off.Has3sid);

            // Opt-in enabled -> valid SameChip3v emitted and beats 1V baseline.
            NativeSidGenome dryGOn = default;
            float dryLOn = 0f;
            NativeDrum2SidResult r2On = default, sc2On = default;
            NativeDrum3SidResult sc3On = default, r3On = default;
            int rcOn = NativeDsp.chipforge_optimize_drum_all_tiers_ex(
                pRef, (nuint)refWav.Length, gateSec, pitch, sr, 0, 1, 4, 0x1234UL,
                enableCrossSid: 0, enableSameChipMv: 1, enable3sid: 0,
                &seed1v, &dryGOn, &dryLOn, &r2On, &sc2On, &sc3On, &r3On);
            Assert.Equal(0, rcOn);
            Assert.Equal(1, sc3On.Has3sid);
            Assert.True(sc3On.Loss3sid < r2On.Loss1v,
                $"Expected SameChip3v ({sc3On.Loss3sid}) < 1V ({r2On.Loss1v})");

            var built = SidFontBuilderService.BuildSameChip3vDrumTier(in sc3On, "8580");
            Assert.NotNull(built);
            Assert.Equal(SidFontTierKinds.SameChip3v, built.Kind);
            Assert.Equal(3, built.Voices);
            Assert.Equal(["8580"], built.Chips);
        }
    }
}
