using ChipForge.Core;
using Xunit;

namespace ChipForge.Tests;

public sealed class LoudnessNormalizerTests
{
    [Fact]
    public void GainDbToLinear_ClampsAndHandlesNonFinite()
    {
        Assert.Equal(1.0, LoudnessNormalizer.GainDbToLinear(0.0), 6);
        Assert.Equal(1.0, LoudnessNormalizer.GainDbToLinear(double.NaN), 6);
        Assert.Equal(LoudnessNormalizer.GainDbToLinear(18.0), LoudnessNormalizer.GainDbToLinear(99.0), 6);
        Assert.Equal(LoudnessNormalizer.GainDbToLinear(-18.0), LoudnessNormalizer.GainDbToLinear(-99.0), 6);
        Assert.True(LoudnessNormalizer.GainDbToLinear(6.0) > 1.99 && LoudnessNormalizer.GainDbToLinear(6.0) < 2.01);
    }

    [Fact]
    public void ApplyStaticGain_ClampsWithoutWrapping()
    {
        float[] samples = [0.5f, -0.5f, 0.25f];
        LoudnessNormalizer.ApplyStaticGain(samples, 12.0);
        Assert.Equal(1.0f, samples[0]);
        Assert.Equal(-1.0f, samples[1]);
        Assert.True(samples[2] > 0.99f && samples[2] <= 1.0f);
    }

    [Fact]
    public void AnalyzeSng_InvalidBytes_ReturnsNullSafely()
    {
        Assert.Null(LoudnessNormalizer.AnalyzeSng([]));
        Assert.Null(LoudnessNormalizer.AnalyzeSng([1, 2, 3, 4]));
    }

    [Fact]
    public void AnalyzeSng_ChiptuneMarch_MatchesSharedRustLoudnessInvariants()
    {
        if (!NativeDsp.IsAvailable())
            return;

        string sngPath = Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "src", "ChipForge.Gui", "Examples", "chiptune_march.sng");
        if (!File.Exists(sngPath))
            return;

        byte[] bytes = File.ReadAllBytes(sngPath);
        var report = LoudnessNormalizer.AnalyzeSng(bytes, subtune: 0, chipIs6581Mask: 0, stereoMode: 2);
        Assert.NotNull(report);
        Assert.InRange(report!.Lufs, -60.0, 0.0);
        Assert.InRange(report.PeakDb, -40.0, 6.0);
        Assert.True(report.PeakDb + report.GainDb <= LoudnessNormalizer.PeakCeilingDb + 1e-4,
            $"Gain exceeded peak ceiling: {report}");
        Assert.True(report.DurationSec > 1.0);
    }
}
