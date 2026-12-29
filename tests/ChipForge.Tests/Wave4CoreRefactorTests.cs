using ChipForge.Core;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class Wave4CoreRefactorTests : IDisposable
{
    private readonly string _tempDir;

    public Wave4CoreRefactorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_Wave4Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        CoreFileIo.TryDeleteFile(_tempDir);
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    [Theory]
    [InlineData("8580", SidChipModel.Mos8580)]
    [InlineData(" 6581 ", SidChipModel.Mos6581)]
    [InlineData("MOS6581", SidChipModel.Mos6581)]
    [InlineData("mos8580", SidChipModel.Mos8580)]
    public void OptionEnumExtensions_ParseSidChipModel_AcceptsValidValues(string raw, SidChipModel expected)
    {
        Assert.Equal(expected, OptionEnumExtensions.ParseSidChipModel(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("9999")]
    [InlineData("6582")]
    public void OptionEnumExtensions_ParseSidChipModel_ThrowsOnInvalidValues(string? raw)
    {
        Assert.Throws<ArgumentException>(() => OptionEnumExtensions.ParseSidChipModel(raw));
    }

    [Fact]
    public void OptionEnumExtensions_AllOptionParsers_RejectUnknownValues()
    {
        Assert.Equal(StereoStageMode.Spectral, OptionEnumExtensions.ParseStereoStageMode("Spectral"));
        Assert.Throws<ArgumentException>(() => OptionEnumExtensions.ParseStereoStageMode("wide"));

        Assert.Equal(VoiceAllocationMode.Poly, OptionEnumExtensions.ParseVoiceAllocationMode("poly"));
        Assert.Throws<ArgumentException>(() => OptionEnumExtensions.ParseVoiceAllocationMode("bogus"));

        Assert.Equal(FilterRoutingMode.Separate, OptionEnumExtensions.ParseFilterRoutingMode("separate"));
        Assert.Throws<ArgumentException>(() => OptionEnumExtensions.ParseFilterRoutingMode("none"));

        Assert.Equal(AudibilityMode.Relaxed, OptionEnumExtensions.ParseAudibilityMode("relaxed"));
        Assert.Throws<ArgumentException>(() => OptionEnumExtensions.ParseAudibilityMode("strict"));

        Assert.Throws<ArgumentException>(() =>
            ConversionCliHelper.ParseArgs(["song.mid", "--mix-opt-effort", "bogus"], allowMixOpt: true));
    }

    [Theory]
    [InlineData(null, false, "8580", SidChipModel.Mos8580)]
    [InlineData("8580", false, "8580", SidChipModel.Mos8580)]
    [InlineData("6581", true, "6581", SidChipModel.Mos6581)]
    [InlineData("MOS 6581R4", true, "6581", SidChipModel.Mos6581)]
    public void DualSid_Is6581AndNormalize_HandleStringsAndEnumsConsistently(
        string? raw,
        bool expectedIs6581,
        string expectedNorm,
        SidChipModel expectedEnum)
    {
        Assert.Equal(expectedIs6581, DualSid.Is6581(raw));
        Assert.Equal(expectedIs6581, DualSid.Is6581(expectedEnum));
        Assert.Equal(expectedNorm, DualSid.NormalizeChipModel(raw));
        Assert.Equal(expectedEnum, DualSid.ToSidChipModel(raw));
    }

    [Fact]
    public void CoreFileIo_AtomicWriteSnapshotAndSha256_WorkEndToEnd()
    {
        string target = Path.Combine(_tempDir, "nested", "test.json");
        CoreFileIo.AtomicWriteText(target, "{\"a\":1}\r\n{\"b\":2}", normalizeLf: true);

        Assert.True(File.Exists(target));
        string text = File.ReadAllText(target);
        Assert.Equal("{\"a\":1}\n{\"b\":2}\n", text);

        using (var ms = CoreFileIo.OpenReadSnapshot(target))
        {
            using var reader = new StreamReader(ms);
            Assert.Equal("{\"a\":1}\n{\"b\":2}\n", reader.ReadToEnd());
        }

        string sha = CoreFileIo.ComputeFileSha256(target);
        Assert.Equal(64, sha.Length);
        Assert.Equal(sha, CoreFileIo.ComputeFileSha256OrNull(target));
        Assert.Null(CoreFileIo.ComputeFileSha256OrNull(Path.Combine(_tempDir, "missing.json")));

        CoreFileIo.TryDeleteFile(target);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void SidFontTier_EstimateWtRows_UsesTableCostOrLayerComputeTableCost()
    {
        var layer = SidFontLayer.FromNative(
            new NativeSidGenome { FirstWave = 0x09, WtLen = 2 },
            default,
            "8580");
        var withoutCost = new SidFontTier
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = ["8580"],
            Loss = 0.5f,
            Layers = [layer],
        };
        Assert.Equal(layer.ComputeTableCost().WtRows, withoutCost.EstimateWtRows());

        var withCost = withoutCost with { TableCost = new SidFontTableCost { WtRows = 7 } };
        Assert.Equal(7, withCost.EstimateWtRows());
    }

    [Fact]
    public unsafe void NativeDsp_PinnedWaveBatch_PinsAndDisposes()
    {
        float[] w1 = [0.1f, -0.2f];
        float[] w2 = [0.3f, 0.4f, 0.5f];
        using var batch = new NativeDsp.PinnedWaveBatch([w1, w2]);
        Assert.Equal(2, batch.Count);
        Assert.Equal((nuint)2, batch.Lens[0]);
        Assert.Equal((nuint)3, batch.Lens[1]);
        Assert.Equal(0.1f, batch.Ptrs[0][0]);
        Assert.Equal(0.5f, batch.Ptrs[1][2]);
    }
}
