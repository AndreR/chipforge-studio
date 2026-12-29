using ChipForge.Core;

namespace ChipForge.Tests;

public sealed class SoundChipProfileTests
{
    [Theory]
    [InlineData("mos_8580", 0, "C1·V1")]
    [InlineData("mos_8580", 2, "C1·V3")]
    [InlineData("mos_8580", 3, "C2·V1")]
    [InlineData("mos_8580", 8, "C3·V3")]
    [InlineData("ay_3_8910", 0, "C1·A")]
    [InlineData("ay_3_8910", 4, "C2·B")]
    [InlineData("ricoh_2a03", 0, "PUL1")]
    [InlineData("ricoh_2a03", 4, "DPCM")]
    [InlineData("ym2612", 5, "FM6/DAC")]
    [InlineData("amiga_paula", 3, "PCM4-L")]
    public void FormatChannelLabel_FormatsSingleAndMultiChipLabelsCorrectly(
        string profileId,
        int channelIndex,
        string expectedLabel)
    {
        SoundChipProfile? profile = SoundChipRegistry.FindById(profileId);
        Assert.NotNull(profile);
        Assert.Equal(expectedLabel, profile.FormatChannelLabel(channelIndex));
    }

    [Fact]
    public void FormatChannelLabel_FallsBackToChN_WhenRoleNameMissing()
    {
        var customSingle = new SoundChipProfile(
            Id: "custom_1",
            DisplayName: "Custom",
            PlatformName: "Custom",
            ClockHz: 1_000_000,
            ChannelsPerChip: 4,
            MaxChips: 1,
            HasSharedChipFilter: false,
            ChannelRoleNames: ["A", "B"],
            SupportedWaveforms: ["SQ"],
            NativeExportExtensions: [".bin"],
            IsEmulationImplemented: false);

        Assert.Equal("A", customSingle.FormatChannelLabel(0));
        Assert.Equal("CH3", customSingle.FormatChannelLabel(2));
        Assert.Equal("CH4", customSingle.FormatChannelLabel(3));
    }

    [Fact]
    public void FindById_HandlesNullWhitespaceUnknownAndCaseInsensitivity()
    {
        Assert.Null(SoundChipRegistry.FindById(null));
        Assert.Null(SoundChipRegistry.FindById(""));
        Assert.Null(SoundChipRegistry.FindById("   "));
        Assert.Null(SoundChipRegistry.FindById("unknown_chip_id"));

        Assert.Same(SoundChipRegistry.Mos8580, SoundChipRegistry.FindById("mos_8580"));
        Assert.Same(SoundChipRegistry.Mos6581, SoundChipRegistry.FindById("MOS_6581"));
        Assert.Same(SoundChipRegistry.Nes2A03, SoundChipRegistry.FindById("Ricoh_2A03"));
    }

    [Fact]
    public void AllProfiles_HaveConsistentMaxChannelsAndRoleNames()
    {
        Assert.NotEmpty(SoundChipRegistry.All);
        foreach (SoundChipProfile profile in SoundChipRegistry.All)
        {
            Assert.Equal(profile.ChannelsPerChip * profile.MaxChips, profile.MaxChannels);
            Assert.Equal(profile.ChannelsPerChip, profile.ChannelRoleNames.Count);
        }
    }
}
