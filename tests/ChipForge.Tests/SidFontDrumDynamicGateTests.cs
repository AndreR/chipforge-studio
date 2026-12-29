using ChipForge.Core;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

public sealed class SidFontDrumDynamicGateTests
{
    private const uint Sr = 48_000;

    [Fact]
    public void ComputeDynamicDrumGateSec_ShortSignalUnder100ms_ReturnsExactDefault()
    {
        var wav = new float[(int)(2.05f * Sr)];
        int activeLen = (int)(0.08f * Sr);
        for (int i = 0; i < activeLen; i++)
            wav[i] = 0.8f * MathF.Sin(2f * MathF.PI * 1000f * i / Sr);

        float gate = SidFontBuilderService.ComputeDynamicDrumGateSec(wav, Sr);
        Assert.Equal(SidFontBuilderService.DefaultDrumGateSec, gate);
        Assert.Equal(0.14f, gate);
    }

    [Fact]
    public void ComputeDynamicDrumGateSec_NormalKickDecay_ReturnsExactDefault()
    {
        var wav = new float[(int)(2.05f * Sr)];
        for (int i = 0; i < wav.Length; i++)
            wav[i] = MathF.Sin(2f * MathF.PI * 110f * i / Sr) * MathF.Exp(-i / (Sr * 0.035f));

        float gate = SidFontBuilderService.ComputeDynamicDrumGateSec(wav, Sr);
        Assert.Equal(0.14f, gate);
    }

    [Fact]
    public void ComputeDynamicDrumGateSec_DelayedLongSwell_ScalesUpToMaxGate()
    {
        // Bell Tree-like profile: near-silent onset, peak around 420 ms, active past 1.80 s.
        var wav = new float[(int)(2.05f * Sr)];
        for (int i = 0; i < wav.Length; i++)
        {
            float t = i / (float)Sr;
            if (t < 0.35f)
                continue;
            float env = t < 0.42f
                ? (t - 0.35f) / 0.07f
                : MathF.Exp(-(t - 0.42f) / 1.15f);
            wav[i] = 0.91f * env * MathF.Sin(2f * MathF.PI * 4800f * t);
        }

        float gate = SidFontBuilderService.ComputeDynamicDrumGateSec(wav, Sr);
        Assert.True(gate > 0.50f && gate <= SidFontBuilderService.MaxDynamicDrumGateSec,
            $"Expected delayed long swell gate in (0.50, 1.80], got {gate:F3}");
        Assert.Equal(SidFontBuilderService.MaxDynamicDrumGateSec, gate);
    }

    [Fact]
    public void ComputeDynamicDrumGateSec_MidLengthBurst_ScalesProportionally()
    {
        var wav = new float[(int)(2.05f * Sr)];
        int activeLen = (int)(0.75f * Sr);
        for (int i = 0; i < activeLen; i++)
            wav[i] = 0.7f * MathF.Sin(2f * MathF.PI * 2167f * i / Sr);

        float gate = SidFontBuilderService.ComputeDynamicDrumGateSec(wav, Sr);
        Assert.InRange(gate, 0.75f, 0.85f);
        Assert.Equal(gate, SidFontBuilderService.ComputeDynamicDrumGateSec(wav, Sr));
    }

    [Fact]
    public void ComputeDynamicDrumGateSec_SilentEmptyAndInvalidInputs_ReturnsExactDefault()
    {
        Assert.Equal(0.14f, SidFontBuilderService.ComputeDynamicDrumGateSec([], Sr));
        Assert.Equal(0.14f, SidFontBuilderService.ComputeDynamicDrumGateSec(new float[1024], 0));
        Assert.Equal(0.14f, SidFontBuilderService.ComputeDynamicDrumGateSec(new float[(int)(2.05f * Sr)], Sr));
        Assert.Equal(0.14f, SidFontBuilderService.ComputeDynamicDrumGateSec(new float[100], Sr));

        var subFloorAndNan = new float[(int)(1.0f * Sr)];
        for (int i = 0; i < subFloorAndNan.Length; i++)
            subFloorAndNan[i] = (i % 13 == 0) ? float.NaN : 1e-7f;
        Assert.Equal(0.14f, SidFontBuilderService.ComputeDynamicDrumGateSec(subFloorAndNan, Sr));
    }

    [Fact]
    public void ComputeDynamicDrumGateSec_QuietTailBelow5Percent_StaysAtDefault()
    {
        var wav = new float[(int)(2.05f * Sr)];
        int loudEnd = (int)(0.09f * Sr);
        int quietEnd = (int)(0.80f * Sr);
        for (int i = 0; i < loudEnd; i++)
            wav[i] = 1.0f * MathF.Sin(2f * MathF.PI * 180f * i / Sr);
        for (int i = loudEnd; i < quietEnd; i++)
            wav[i] = 0.03f * MathF.Sin(2f * MathF.PI * 180f * i / Sr); // 3% of peak < 5% threshold

        float gate = SidFontBuilderService.ComputeDynamicDrumGateSec(wav, Sr);
        Assert.Equal(0.14f, gate);
    }

    [Fact]
    public void ComputeDynamicDrumProbeLength_ExtendedRangePreservesLongSwell()
    {
        var swell = new float[(int)(2.05f * Sr)];
        for (int i = 0; i < swell.Length; i++)
        {
            float t = i / (float)Sr;
            swell[i] = t >= 0.40f ? 0.8f * MathF.Sin(2f * MathF.PI * 5000f * t) : 0f;
        }

        int defaultLen = SidFontBuilderService.ComputeDynamicDrumProbeLength(swell, Sr);
        Assert.Equal((int)MathF.Ceiling(1.25f * Sr), defaultLen);

        int extendedLen = SidFontBuilderService.ComputeDynamicDrumProbeLength(
            swell, Sr, maxDrumSec: 2.05f, minDrumSec: 1.80f);
        Assert.True(extendedLen >= (int)(1.80f * Sr) && extendedLen <= swell.Length,
            $"Expected extended length in [1.80s, 2.05s], got {extendedLen / (float)Sr:F3}s");
    }

    [Fact]
    public void ResolveDynamicDrumGateSec_Sf2Probe_IsDeterministicAndCoversProbeLength()
    {
        if (!NativeDsp.IsAvailable())
            Assert.Skip("NativeDsp unavailable; skipping SF2 dynamic drum gate test.");

        string? sf2Path = FindLocalSf2();
        if (sf2Path is null)
            Assert.Skip("No local MuseScore_General.sf2 / TimGM6mb.sf2 found; skipping SF2 guard.");

        // PERC36 (Kick) and PERC84 (Bell Tree)
        float kick1 = SidFontBuilderService.ResolveDynamicDrumGateSec(sf2Path, 36, Sr, drumKit: 0);
        float kick2 = SidFontBuilderService.ResolveDynamicDrumGateSec(sf2Path, 36, Sr, drumKit: 0);
        Assert.Equal(kick1, kick2);
        Assert.InRange(kick1, SidFontBuilderService.DefaultDrumGateSec, SidFontBuilderService.MaxDynamicDrumGateSec);

        float bell1 = SidFontBuilderService.ResolveDynamicDrumGateSec(sf2Path, 84, Sr, drumKit: 0);
        float bell2 = SidFontBuilderService.ResolveDynamicDrumGateSec(sf2Path, 84, Sr, drumKit: 0);
        Assert.Equal(bell1, bell2);
        Assert.InRange(bell1, SidFontBuilderService.DefaultDrumGateSec, SidFontBuilderService.MaxDynamicDrumGateSec);

        float[] bellWav = SidFontBuilderService.RenderDynamicDrumProbe(sf2Path, 84, Sr, bell1, drumKit: 0);
        Assert.True(bellWav.Length >= (int)(bell1 * Sr),
            $"Expected rendered probe >= {bell1:F2}s, got {bellWav.Length / (float)Sr:F3}s");
    }

    private static string? FindLocalSf2()
    {
        string[] candidates =
        [
            @"P:\GameDev\Dev\ChipForgeStudio\MuseScore_General.sf2",
            @"P:\GameDev\Dev\ChipForgeStudio\.venv-audio2sid\Lib\site-packages\pretty_midi\TimGM6mb.sf2",
        ];
        foreach (string path in candidates)
        {
            if (File.Exists(path))
                return path;
        }
        return null;
    }
}
