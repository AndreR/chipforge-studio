using System;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Gui.Controls;

namespace ChipForge.Gui.ViewModels;

/// <summary>
/// Observable view-model row representing one SID voice's hardware registers ($D400–$D406 / +$07 / +$0E).
/// Updated in-place to avoid collection churn and layout jumps during 30–60 fps telemetry ticks.
/// </summary>
public sealed partial class SidVoiceRegisterVm : ObservableObject
{
    public int VoiceIndex { get; init; }

    [ObservableProperty] private string _voiceHeader = "";
    [ObservableProperty] private string _freqLoHex = "$00";
    [ObservableProperty] private string _freqHiHex = "$00";
    [ObservableProperty] private string _freqWordHex = "$0000";
    [ObservableProperty] private string _pwLoHex = "$00";
    [ObservableProperty] private string _pwHiHex = "$00";
    [ObservableProperty] private string _pw12Hex = "$000";
    [ObservableProperty] private string _ctrlHex = "$00";
    [ObservableProperty] private string _ctrlFlags = "—";
    [ObservableProperty] private string _adHex = "$00";
    [ObservableProperty] private string _srHex = "$00";
    [ObservableProperty] private bool _gateOn;
}

/// <summary>Formatting helpers for live SID hardware registers ($D400–$D418).</summary>
internal static class SidRegisterFormatter
{
    private static readonly string[] CtrlFlagsTable = BuildCtrlFlagsTable();

    private static readonly string[] FilterVoiceMaskTable =
    [
        "OFF",
        "V1",
        "V2",
        "V1+V2",
        "V3",
        "V1+V3",
        "V2+V3",
        "V1+V2+V3",
        "EXT",
        "V1+EXT",
        "V2+EXT",
        "V1+V2+EXT",
        "V3+EXT",
        "V1+V3+EXT",
        "V2+V3+EXT",
        "V1+V2+V3+EXT",
    ];

    private static readonly string[] FilterModeWith3OffTable =
    [
        "OFF",
        "LP",
        "BP",
        "LP+BP",
        "HP",
        "LP+HP",
        "BP+HP",
        "LP+BP+HP",
        "3OFF",
        "LP+3OFF",
        "BP+3OFF",
        "LP+BP+3OFF",
        "HP+3OFF",
        "LP+HP+3OFF",
        "BP+HP+3OFF",
        "LP+BP+HP+3OFF",
    ];

    private static string[] BuildCtrlFlagsTable()
    {
        var table = new string[256];
        table[0] = "—";
        var sb = new System.Text.StringBuilder(32);
        for (int i = 1; i < 256; i++)
        {
            sb.Clear();
            bool hasWave = false;
            if ((i & 0x10) != 0) { sb.Append("TRI"); hasWave = true; }
            if ((i & 0x20) != 0) { if (hasWave) sb.Append('+'); sb.Append("SAW"); hasWave = true; }
            if ((i & 0x40) != 0) { if (hasWave) sb.Append('+'); sb.Append("PUL"); hasWave = true; }
            if ((i & 0x80) != 0) { if (hasWave) sb.Append('+'); sb.Append("NOI"); hasWave = true; }

            bool hasFlag = hasWave;
            if ((i & 0x08) != 0) { if (hasFlag) sb.Append(" · "); sb.Append("TEST"); hasFlag = true; }
            if ((i & 0x04) != 0) { if (hasFlag) sb.Append(" · "); sb.Append("RING"); hasFlag = true; }
            if ((i & 0x02) != 0) { if (hasFlag) sb.Append(" · "); sb.Append("SYNC"); hasFlag = true; }
            if ((i & 0x01) != 0) { if (hasFlag) sb.Append(" · "); sb.Append("GATE"); }

            table[i] = sb.ToString();
        }
        return table;
    }

    public static string FormatChipBaseAddress(int chipIndex, string? sid2Address) => chipIndex switch
    {
        0 => "$D400",
        1 => VoiceScopeStrip.FormatSidAddress(sid2Address, "$D420"),
        _ => "$D440",
    };

    public static ushort ParseChipBaseAddress(int chipIndex, string? sid2Address)
    {
        if (chipIndex == 0)
            return 0xD400;
        if (chipIndex != 1)
            return 0xD440;
        ReadOnlySpan<char> addr = FormatChipBaseAddress(1, sid2Address).AsSpan().Trim().TrimStart('$');
        if (ushort.TryParse(addr, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort parsed))
            return parsed;
        return 0xD420;
    }

    public static string FormatCtrlFlags(byte ctrl) => CtrlFlagsTable[ctrl];

    public static string FormatFilterVoiceMask(byte resFilt) => FilterVoiceMaskTable[resFilt & 0x0F];

    public static string FormatFilterModeWith3Off(byte modeVol) => FilterModeWith3OffTable[(modeVol >> 4) & 0x0F];

    public static string FormatVfdWave7(byte ctrl) => ((ctrl >> 4) & 0x0F) switch
    {
        0x00 => (ctrl & 0x08) != 0 ? "TEST   " : ((ctrl & 0x01) != 0 ? "GATE   " : "---    "),
        0x01 => "TRI    ",
        0x02 => "SAW    ",
        0x03 => "TRI+SAW",
        0x04 => "PUL    ",
        0x05 => "TRI+PUL",
        0x06 => "SAW+PUL",
        0x07 => "T+S+P  ",
        0x08 => "NOI    ",
        0x09 => "TRI+NOI",
        0x0A => "SAW+NOI",
        0x0B => "T+S+N  ",
        0x0C => "PUL+NOI",
        0x0D => "T+P+N  ",
        0x0E => "S+P+N  ",
        _ => "T+S+P+N",
    };

    public static string FormatVfdFilterRouting7(byte resFilt) => (resFilt & 0x0F) switch
    {
        0x00 => "(OFF  )",
        0x01 => "(V1   )",
        0x02 => "(V2   )",
        0x03 => "(V1+V2)",
        0x04 => "(V3   )",
        0x05 => "(V1+V3)",
        0x06 => "(V2+V3)",
        0x07 => "(1+2+3)",
        0x08 => "(EXT  )",
        0x09 => "(V1+EX)",
        0x0A => "(V2+EX)",
        0x0B => "(1+2+E)",
        0x0C => "(V3+EX)",
        0x0D => "(1+3+E)",
        0x0E => "(2+3+E)",
        _ => "(123+E)",
    };

    public static string FormatVfdFilterMode5(byte modeVol) => ((modeVol >> 4) & 0x0F) switch
    {
        0x00 => "--   ",
        0x01 => "LP   ",
        0x02 => "BP   ",
        0x03 => "LP+BP",
        0x04 => "HP   ",
        0x05 => "LP+HP",
        0x06 => "BP+HP",
        0x07 => "L+B+H",
        0x08 => "3OFF ",
        0x09 => "LP+3O",
        0x0A => "BP+3O",
        0x0B => "LB+3O",
        0x0C => "HP+3O",
        0x0D => "LH+3O",
        0x0E => "BH+3O",
        _ => "LBH3O",
    };
}
