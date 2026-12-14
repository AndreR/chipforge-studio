using System;
using System.Collections.Generic;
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
    public static string FormatChipBaseAddress(int chipIndex, string? sid2Address) => chipIndex switch
    {
        0 => "$D400",
        1 => VoiceScopeStrip.FormatSidAddress(sid2Address, "$D420"),
        _ => "$D440",
    };

    public static ushort ParseChipBaseAddress(int chipIndex, string? sid2Address)
    {
        string addr = FormatChipBaseAddress(chipIndex, sid2Address).Trim().TrimStart('$');
        if (ushort.TryParse(addr, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort parsed))
            return parsed;
        return (ushort)(0xD400 + Math.Clamp(chipIndex, 0, 2) * 0x20);
    }

    public static string FormatCtrlFlags(byte ctrl)
    {
        if (ctrl == 0)
            return "—";

        var waves = new List<string>(4);
        if ((ctrl & 0x10) != 0) waves.Add("TRI");
        if ((ctrl & 0x20) != 0) waves.Add("SAW");
        if ((ctrl & 0x40) != 0) waves.Add("PUL");
        if ((ctrl & 0x80) != 0) waves.Add("NOI");

        var flags = new List<string>(5);
        if (waves.Count > 0)
            flags.Add(string.Join('+', waves));
        if ((ctrl & 0x08) != 0) flags.Add("TEST");
        if ((ctrl & 0x04) != 0) flags.Add("RING");
        if ((ctrl & 0x02) != 0) flags.Add("SYNC");
        if ((ctrl & 0x01) != 0) flags.Add("GATE");

        return flags.Count > 0 ? string.Join(" · ", flags) : $"${ctrl:X2}";
    }

    public static string FormatFilterVoiceMask(byte resFilt)
    {
        byte mask = (byte)(resFilt & 0x0F);
        if (mask == 0)
            return "OFF";
        var parts = new List<string>(4);
        if ((mask & 0x01) != 0) parts.Add("V1");
        if ((mask & 0x02) != 0) parts.Add("V2");
        if ((mask & 0x04) != 0) parts.Add("V3");
        if ((mask & 0x08) != 0) parts.Add("EXT");
        return string.Join('+', parts);
    }

    public static string FormatFilterModeWith3Off(byte modeVol)
    {
        var parts = new List<string>(4);
        if ((modeVol & 0x10) != 0) parts.Add("LP");
        if ((modeVol & 0x20) != 0) parts.Add("BP");
        if ((modeVol & 0x40) != 0) parts.Add("HP");
        if ((modeVol & 0x80) != 0) parts.Add("3OFF");
        return parts.Count > 0 ? string.Join('+', parts) : "OFF";
    }

    private static string FormatStageVoicePart(ReadOnlySpan<byte> regs, int v)
    {
        int o = v * 7;
        ushort freq = (ushort)(regs[o] | (regs[o + 1] << 8));
        ushort pw = (ushort)((regs[o + 2] | (regs[o + 3] << 8)) & 0x0FFF);
        byte ctrl = regs[o + 4];
        byte ad = regs[o + 5];
        byte sr = regs[o + 6];
        string flags = FormatCtrlFlags(ctrl);
        return $"V{v + 1} F:{freq:X4} PW:{pw:X3} C:{ctrl:X2}({flags}) {ad:X2}/{sr:X2}";
    }

    public static string FormatStageChipLine(int chipIndex, string? sid2Address, ReadOnlySpan<byte> regs)
    {
        if (regs.Length < 25)
            return "";
        string addr = FormatChipBaseAddress(chipIndex, sid2Address);

        byte cutLo = (byte)(regs[21] & 0x07);
        byte cutHi = regs[22];
        ushort cut11 = (ushort)(cutLo | (cutHi << 3));
        byte resFilt = regs[23];
        byte res = (byte)((resFilt >> 4) & 0x0F);
        string fltVoices = FormatFilterVoiceMask(resFilt);
        byte modeVol = regs[24];
        string mode = FormatFilterModeWith3Off(modeVol);
        byte vol = (byte)(modeVol & 0x0F);

        return $"S{chipIndex + 1} {addr} │ {FormatStageVoicePart(regs, 0)} │ {FormatStageVoicePart(regs, 1)} │ {FormatStageVoicePart(regs, 2)} │ FLT CUT:{cut11:X3}({cutLo:X1}/{cutHi:X2}) R:{res:X1}({fltVoices}) {mode} V:{vol:X1}";
    }
}
