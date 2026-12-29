using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;

namespace ChipForge.Gui.ViewModels;

public sealed partial class TrackerViewModel
{
    public ObservableCollection<SidVoiceRegisterVm> InspectorVoices { get; } =
    [
        new SidVoiceRegisterVm { VoiceIndex = 0, VoiceHeader = "V1 · $D400–$D406" },
        new SidVoiceRegisterVm { VoiceIndex = 1, VoiceHeader = "V2 · $D407–$D40D" },
        new SidVoiceRegisterVm { VoiceIndex = 2, VoiceHeader = "V3 · $D40E–$D414" },
    ];

    [ObservableProperty] private string _inspectorChipAddr = "$D400";
    [ObservableProperty] private string _inspectorSourceTag = "SNAP";
    [ObservableProperty] private bool _isInspectorLive;
    [ObservableProperty] private string _inspectorCutLoHex = "$00";
    [ObservableProperty] private string _inspectorCutHiHex = "$00";
    [ObservableProperty] private string _inspectorCut11Text = "$000";
    [ObservableProperty] private string _inspectorResFiltHex = "$00";
    [ObservableProperty] private string _inspectorResText = "0";
    [ObservableProperty] private string _inspectorFiltVoicesText = "OFF";
    [ObservableProperty] private string _inspectorModeVolHex = "$0F";
    [ObservableProperty] private string _inspectorFilterModeText = "OFF";
    [ObservableProperty] private string _inspectorMasterVolText = "$F";

    public void UpdateLiveRegisterStrip(int refRow) => UpdateLiveRegisters(refRow);

    public void UpdateLiveRegisters(int refRow)
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0 || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices)
        {
            LiveRegisterStrip = "";
            return;
        }

        int selChip = SelectedChannel / 3;
        int selVoiceInChip = SelectedChannel % 3;
        Span<byte> selChipRegs = stackalloc byte[25];
        bool isPlaying = _preview.IsPlaying;
        long? pausedFrame = null;
        if (!isPlaying && _preview.IsSidPreview)
        {
            var status = PreviewAudioService.GetStatus();
            if (status.TotalFrames > 0 && status.SampleRate > 0)
            {
                long frameIdx = (long)Math.Round(snap.TimeForRow(refRow) * status.SampleRate);
                pausedFrame = Math.Clamp(frameIdx, 0L, (long)status.TotalFrames - 1);
            }
        }
        bool hasLiveSelChip = isPlaying
            ? PreviewAudioService.TryGetChipRegisters(selChip, selChipRegs)
            : (pausedFrame is { } pfSel && PreviewAudioService.TryGetChipRegistersAt(pfSel, selChip, selChipRegs));

        var summary = snap.GetVoiceRegisterSummaryAt(SelectedChannel, refRow);
        ushort selChipBase = SidRegisterFormatter.ParseChipBaseAddress(selChip, _session.Sid2Address);
        int regBase = selChipBase + selVoiceInChip * 7;

        if (hasLiveSelChip)
        {
            int vo = selVoiceInChip * 7;
            ushort freq = (ushort)(selChipRegs[vo] | (selChipRegs[vo + 1] << 8));
            byte ctrl = selChipRegs[vo + 4];
            byte ad = selChipRegs[vo + 5];
            byte sr = selChipRegs[vo + 6];
            string waveTxt = Gt2Formatter.FormatWaveShort((byte)(ctrl & 0xFE));
            if ((ctrl & 0x01) != 0)
                waveTxt = waveTxt == "—" ? "GATE" : $"{waveTxt}+GATE";
            byte resFilt = selChipRegs[23];
            byte modeVol = selChipRegs[24];
            string fTag = (resFilt & (1 << selVoiceInChip)) != 0
                ? $"{SidRegisterFormatter.FormatFilterModeWith3Off(modeVol)} ${selChipRegs[22]:X2}"
                : "OFF";
            LiveRegisterStrip = $"${regBase:X4} · V{SelectedChannel + 1} · {summary.NoteText} · FREQ ${freq:X4} · WAVE {waveTxt} · AD {ad:X2} · SR {sr:X2} · FLT {fTag}";
        }
        else
        {
            string waveTxt = Gt2Formatter.FormatWaveShort(summary.WaveBits);
            if (summary.GateOn)
                waveTxt = waveTxt == "—" ? "GATE" : $"{waveTxt}+GATE";
            LiveRegisterStrip = $"${regBase:X4} · V{summary.Channel + 1} · {summary.NoteText} · WAVE {waveTxt} · AD {summary.Ad:X2} · SR {summary.Sr:X2} · FLT {summary.FilterTag}";
        }

        if (!ShowRegisterInspector)
            return;

        int inspChip = Math.Clamp(InspectorChipIndex, 0, Math.Max(0, snap.NumSids - 1));
        Span<byte> inspRegs = stackalloc byte[25];
        if (inspChip == selChip && hasLiveSelChip)
        {
            ApplyChipRegisters(inspChip, selChipRegs, isLive: true);
        }
        else if (isPlaying && PreviewAudioService.TryGetChipRegisters(inspChip, inspRegs))
        {
            ApplyChipRegisters(inspChip, inspRegs, isLive: true);
        }
        else if (!isPlaying && pausedFrame is { } pfInsp && PreviewAudioService.TryGetChipRegistersAt(pfInsp, inspChip, inspRegs))
        {
            ApplyChipRegisters(inspChip, inspRegs, isLive: true);
        }
        else
        {
            BuildStaticChipRegisterSnapshot(snap, inspChip, refRow, inspRegs);
            ApplyChipRegisters(inspChip, inspRegs, isLive: false);
        }
    }

    /// <summary>Populates the structured $D400–$D418 Register Inspector fields from a 25-byte chip register block.</summary>
    public void ApplyChipRegisters(int chipIdx, ReadOnlySpan<byte> regs, bool isLive = true)
    {
        if (regs.Length < 25)
            return;

        int c = Math.Clamp(chipIdx, 0, 2);
        if (InspectorChipIndex != c)
        {
            _suppressInspectorChipRefresh = true;
            try { InspectorChipIndex = c; }
            finally { _suppressInspectorChipRefresh = false; }
        }
        InspectorChipAddr = SidRegisterFormatter.FormatChipBaseAddress(c, _session.Sid2Address);
        ushort baseAddr = SidRegisterFormatter.ParseChipBaseAddress(c, _session.Sid2Address);
        IsInspectorLive = isLive;
        InspectorSourceTag = isLive ? "LIVE" : "SNAP";

        for (int v = 0; v < 3; v++)
        {
            int o = v * 7;
            byte fLo = regs[o];
            byte fHi = regs[o + 1];
            ushort freq = (ushort)(fLo | (fHi << 8));
            byte pwLo = regs[o + 2];
            byte pwHi = regs[o + 3];
            ushort pw12 = (ushort)((pwLo | (pwHi << 8)) & 0x0FFF);
            byte ctrl = regs[o + 4];
            byte ad = regs[o + 5];
            byte sr = regs[o + 6];

            int rStart = baseAddr + o;
            var vm = InspectorVoices[v];
            vm.VoiceHeader = $"V{v + 1} · ${rStart:X4}–${rStart + 6:X4}";
            vm.FreqLoHex = $"${fLo:X2}";
            vm.FreqHiHex = $"${fHi:X2}";
            vm.FreqWordHex = $"${freq:X4}";
            vm.PwLoHex = $"${pwLo:X2}";
            vm.PwHiHex = $"${pwHi:X2}";
            vm.Pw12Hex = $"${pw12:X3}";
            vm.CtrlHex = $"${ctrl:X2}";
            vm.CtrlFlags = SidRegisterFormatter.FormatCtrlFlags(ctrl);
            vm.AdHex = $"${ad:X2}";
            vm.SrHex = $"${sr:X2}";
            vm.GateOn = (ctrl & 0x01) != 0;
        }

        byte cutLo = (byte)(regs[21] & 0x07);
        byte cutHi = regs[22];
        ushort cut11 = (ushort)(cutLo | (cutHi << 3));
        byte resFilt = regs[23];
        byte res = (byte)((resFilt >> 4) & 0x0F);
        byte modeVol = regs[24];
        byte vol = (byte)(modeVol & 0x0F);

        InspectorCutLoHex = $"${cutLo:X2}";
        InspectorCutHiHex = $"${cutHi:X2}";
        InspectorCut11Text = $"${cut11:X3}";
        InspectorResFiltHex = $"${resFilt:X2}";
        InspectorResText = $"{res:X1}";
        InspectorFiltVoicesText = SidRegisterFormatter.FormatFilterVoiceMask(resFilt);
        InspectorModeVolHex = $"${modeVol:X2}";
        InspectorFilterModeText = SidRegisterFormatter.FormatFilterModeWith3Off(modeVol);
        InspectorMasterVolText = $"${vol:X1}";
    }

    private static void BuildStaticChipRegisterSnapshot(PreviewTrackerSnapshot snap, int chipIdx, int refRow, Span<byte> dest)
    {
        dest.Clear();
        int clampedRow = Math.Clamp(refRow, 0, Math.Max(0, snap.TotalRows - 1));
        for (int v = 0; v < 3; v++)
        {
            int ch = chipIdx * 3 + v;
            if (ch >= snap.TotalVoices) continue;
            var vs = snap.GetVoiceRegisterSummaryAt(ch, clampedRow);
            int o = v * 7;
            byte ctrl = vs.WaveBits;
            if (vs.GateOn) ctrl |= 0x01;
            dest[o + 4] = ctrl;
            dest[o + 5] = vs.Ad;
            dest[o + 6] = vs.Sr;
        }
        var flt = snap.GetChipFilterStateAt(chipIdx, clampedRow);
        var (vol, _) = snap.GetChipMasterVolAt(chipIdx, clampedRow);
        byte modeByte = 0;
        if (flt.FilterPtr > 0)
        {
            if (flt.Mode.Contains("LP", StringComparison.OrdinalIgnoreCase)) modeByte |= 0x10;
            if (flt.Mode.Contains("BP", StringComparison.OrdinalIgnoreCase)) modeByte |= 0x20;
            if (flt.Mode.Contains("HP", StringComparison.OrdinalIgnoreCase)) modeByte |= 0x40;
            dest[22] = flt.Cutoff;
            dest[23] = (byte)(((flt.Resonance & 0x0F) << 4) | (flt.FilteredVoiceMask & 0x07));
        }
        dest[24] = (byte)(modeByte | (vol & 0x0F));
    }
}
