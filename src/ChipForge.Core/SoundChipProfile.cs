namespace ChipForge.Core;

/// <summary>
/// Hardware capability descriptor for historical sound chips so the workstation UI
/// (Tracker, Piano Roll, Automation, Register Monitor, Budget) can remain chip-agnostic
/// while targeting MOS 6581/8580 SID today and additional retro chips in the future.
/// </summary>
public sealed record SoundChipProfile(
    string Id,
    string DisplayName,
    string PlatformName,
    double ClockHz,
    int ChannelsPerChip,
    int MaxChips,
    bool HasSharedChipFilter,
    IReadOnlyList<string> ChannelRoleNames,
    IReadOnlyList<string> SupportedWaveforms,
    IReadOnlyList<string> NativeExportExtensions,
    bool IsEmulationImplemented)
{
    public int MaxChannels => ChannelsPerChip * MaxChips;

    public string FormatChannelLabel(int channelIndex)
    {
        int chip = (channelIndex / Math.Max(1, ChannelsPerChip)) + 1;
        int local = channelIndex % Math.Max(1, ChannelsPerChip);
        string role = local < ChannelRoleNames.Count ? ChannelRoleNames[local] : $"CH{local + 1}";
        return MaxChips > 1 ? $"C{chip}·{role}" : role;
    }
}

/// <summary>Registry of built-in historical sound chip hardware profiles.</summary>
public static class SoundChipRegistry
{
    public static readonly SoundChipProfile Mos8580 = new(
        Id: "mos_8580",
        DisplayName: "MOS 8580 SID",
        PlatformName: "Commodore 64C",
        ClockHz: 985_248.0,
        ChannelsPerChip: 3,
        MaxChips: 3,
        HasSharedChipFilter: true,
        ChannelRoleNames: ["V1", "V2", "V3"],
        SupportedWaveforms: ["TRI", "SAW", "PUL", "NOI", "RNG", "SYN"],
        NativeExportExtensions: [".sng", ".sid", ".prg"],
        IsEmulationImplemented: true);

    public static readonly SoundChipProfile Mos6581 = new(
        Id: "mos_6581",
        DisplayName: "MOS 6581 SID",
        PlatformName: "Commodore 64",
        ClockHz: 985_248.0,
        ChannelsPerChip: 3,
        MaxChips: 3,
        HasSharedChipFilter: true,
        ChannelRoleNames: ["V1", "V2", "V3"],
        SupportedWaveforms: ["TRI", "SAW", "PUL", "NOI", "RNG", "SYN"],
        NativeExportExtensions: [".sng", ".sid", ".prg"],
        IsEmulationImplemented: true);

    public static readonly SoundChipProfile Nes2A03 = new(
        Id: "ricoh_2a03",
        DisplayName: "Ricoh 2A03 / RP2A07",
        PlatformName: "Nintendo NES / Famicom",
        ClockHz: 1_789_773.0,
        ChannelsPerChip: 5,
        MaxChips: 1,
        HasSharedChipFilter: false,
        ChannelRoleNames: ["PUL1", "PUL2", "TRI", "NOI", "DPCM"],
        SupportedWaveforms: ["PUL12", "PUL25", "PUL50", "TRI", "NOI", "DPCM"],
        NativeExportExtensions: [".nsf", ".ftm"],
        IsEmulationImplemented: false);

    public static readonly SoundChipProfile Ay8910 = new(
        Id: "ay_3_8910",
        DisplayName: "AY-3-8910 / YM2149",
        PlatformName: "Atari ST / Amstrad CPC / ZX Spectrum",
        ClockHz: 2_000_000.0,
        ChannelsPerChip: 3,
        MaxChips: 2,
        HasSharedChipFilter: false,
        ChannelRoleNames: ["A", "B", "C"],
        SupportedWaveforms: ["SQ", "NOI", "ENV"],
        NativeExportExtensions: [".ym", ".vgm"],
        IsEmulationImplemented: false);

    public static readonly SoundChipProfile Ym2612 = new(
        Id: "ym2612",
        DisplayName: "Yamaha YM2612 (OPN2)",
        PlatformName: "Sega Mega Drive / Genesis",
        ClockHz: 7_670_454.0,
        ChannelsPerChip: 6,
        MaxChips: 1,
        HasSharedChipFilter: false,
        ChannelRoleNames: ["FM1", "FM2", "FM3", "FM4", "FM5", "FM6/DAC"],
        SupportedWaveforms: ["4OP-FM", "DAC"],
        NativeExportExtensions: [".vgm", ".fur"],
        IsEmulationImplemented: false);

    public static readonly SoundChipProfile Opl2 = new(
        Id: "ym3812_opl2",
        DisplayName: "Yamaha YM3812 (OPL2)",
        PlatformName: "PC AdLib / Sound Blaster",
        ClockHz: 3_579_545.0,
        ChannelsPerChip: 9,
        MaxChips: 2,
        HasSharedChipFilter: false,
        ChannelRoleNames: ["FM1", "FM2", "FM3", "FM4", "FM5", "FM6", "FM7", "FM8", "FM9"],
        SupportedWaveforms: ["SIN", "HSIN", "ASIN", "QSIN"],
        NativeExportExtensions: [".dro", ".vgm", ".imf"],
        IsEmulationImplemented: false);

    public static readonly SoundChipProfile AmigaPaula = new(
        Id: "amiga_paula",
        DisplayName: "MOS 8364 Paula",
        PlatformName: "Commodore Amiga 500/1200",
        ClockHz: 3_546_895.0,
        ChannelsPerChip: 4,
        MaxChips: 1,
        HasSharedChipFilter: true,
        ChannelRoleNames: ["PCM1-L", "PCM2-R", "PCM3-R", "PCM4-L"],
        SupportedWaveforms: ["8BIT-PCM"],
        NativeExportExtensions: [".mod"],
        IsEmulationImplemented: false);

    public static IReadOnlyList<SoundChipProfile> All { get; } =
    [
        Mos8580,
        Mos6581,
        Nes2A03,
        Ay8910,
        Ym2612,
        Opl2,
        AmigaPaula,
    ];

    public static SoundChipProfile? FindById(string? id)
        => string.IsNullOrWhiteSpace(id)
            ? null
            : All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}
