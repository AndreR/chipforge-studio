using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Core;
using ChipForge.Gui.Controls;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Full-workspace SID oscilloscope stage view (1×3 / 2×3 / 3×3 adaptive voice scopes + hardware telemetry).</summary>
public partial class ScopeStageView : UserControl
{
    private MainViewModel? _vm;
    private readonly float[] _vfdBusPeaks = new float[3];
    private readonly string[] _lastVfdTips = ["", "", ""];

    public ScopeStageView()
    {
        InitializeComponent();
        StageScope.VoiceMuteToggled += v => _vm?.Preview.ToggleChannelMute(v);
        StageScope.VoiceSoloToggled += v => _vm?.Preview.ToggleChannelSolo(v);
    }

    private void OnChannelChipPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (_vm is null || sender is not Control { DataContext: Services.MonitorChannel ch })
            return;
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            int pos = _vm.Preview.Channels.IndexOf(ch);
            if (pos >= 0)
            {
                _vm.Preview.ToggleChannelSolo(pos);
                e.Handled = true;
            }
        }
    }

    private void OnCycleViceStereoClick(object? sender, RoutedEventArgs e) =>
        _vm?.Session.CycleViceStereoMode();

    private void OnExitStageClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.MonitorStageOpen = false;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.Preview.Tick -= OnTick;
        _vm = DataContext as MainViewModel;
        if (_vm is not null) _vm.Preview.Tick += OnTick;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsVisible)
            OnTick();
    }

    private void OnTick()
    {
        if (_vm is null || !IsVisible) return;
        var p = _vm.Preview;
        var s = _vm.Session;
        var snap = _vm.Tracker.Snapshot;

        int chipCount = p.IsPlaying && p.IsSidPreview && PreviewAudioService.LastSidPreviewChipCount > 0
            ? Math.Max(s.NumSids, PreviewAudioService.LastSidPreviewChipCount)
            : s.NumSids;
        int voiceCount = p.IsSidPreview
            ? Math.Max(p.MonitorVoiceCount, chipCount * 3)
            : p.MonitorVoiceCount;

        StageScope.UpdateStageTelemetry(snap, s.Sid2Address, s.NoMasterVol);
        StageScope.Update(
            p.PositionSec,
            voiceCount,
            chipCount,
            PreviewAudioService.LastPreviewTimeline,
            p.IsSidPreview,
            p.MutedChannelPositions);

        UpdateTelemetryHud(p, s, snap, chipCount);
        UpdateVfdDisplays(p, s, snap, chipCount);
    }

    private void UpdateVfdDisplays(Services.PreviewController p, State.ProjectSession s, PreviewTrackerSnapshot? snap, int chipCount)
    {
        if (!VfdStripGrid.IsVisible) return;
        int cols = p.IsSidPreview ? Math.Clamp(chipCount, 1, 3) : 1;
        VfdStripGrid.ColumnDefinitions[1].Width = cols >= 2 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        VfdStripGrid.ColumnDefinitions[2].Width = cols >= 3 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        VfdChip1.IsVisible = cols >= 2;
        VfdChip2.IsVisible = cols >= 3;

        VfdDisplayControl[] tubes = [VfdChip0, VfdChip1, VfdChip2];
        int curRow = snap is not null && snap.TotalRows > 0 ? snap.RowForTime(p.PositionSec) : 0;

        bool swap23 = _vm?.StageSwapSid23 == true && cols == 3;
        for (int visCol = 0; visCol < cols; visCol++)
        {
            int c = swap23 ? (visCol == 1 ? 2 : visCol == 2 ? 1 : 0) : visCol;
            var vfd = tubes[visCol];
            string addr = c switch { 0 => "$D400", 1 => VoiceScopeStrip.FormatSidAddress(s.Sid2Address, "$D420"), _ => "$D440" };
            bool is6581 = snap is not null && c < snap.ChipModels.Count && snap.ChipModels[c] == SidChipModel.Mos6581;
            string stereo = s.IsViceStereoActive && cols >= 2 ? (c == 0 ? "L" : c == 1 ? "R" : "C") : "C";
            var filt = snap is not null
                ? snap.GetChipFilterStateAt(c, curRow)
                : new ChipFilterState("OFF", 0, 0, 0, false);

            bool fltOn = filt.FilterPtr > 0;
            bool isLp = fltOn && filt.Mode.Contains("LP", StringComparison.OrdinalIgnoreCase);
            bool isBp = fltOn && filt.Mode.Contains("BP", StringComparison.OrdinalIgnoreCase);
            bool isHp = fltOn && filt.Mode.Contains("HP", StringComparison.OrdinalIgnoreCase);

            bool[] vOn = new bool[3];
            string[] vNotes = new string[3];
            for (int vi = 0; vi < 3; vi++)
            {
                int vIdx = c * 3 + vi;
                vOn[vi] = StageScope.IsVoiceActive(vIdx);
                vNotes[vi] = StageScope.GetVoiceNote(vIdx);
            }

            vfd.Annunciators =
            [
                new($"SID{c + 1}", true, VfdDisplayControl.VfdCyan),
                new(addr, true, VfdDisplayControl.VfdCyan),
                new("8580", !is6581, VfdDisplayControl.VfdCyan),
                new("6581", is6581, VfdDisplayControl.VfdAmber),
                new("L", stereo == "L", VfdDisplayControl.VfdAmber, Width: 15),
                new("C", stereo == "C", VfdDisplayControl.VfdAmber, Width: 15),
                new("R", stereo == "R", VfdDisplayControl.VfdAmber, Width: 15),
                new("LP", isLp, VfdDisplayControl.VfdAmber),
                new("BP", isBp, VfdDisplayControl.VfdAmber),
                new("HP", isHp, VfdDisplayControl.VfdAmber),
                new("CONF", filt.HasConflict, VfdDisplayControl.VfdRed),
                new("V1", vOn[0], VfdDisplayControl.VfdCyan),
                new("V2", vOn[1], VfdDisplayControl.VfdCyan),
                new("V3", vOn[2], VfdDisplayControl.VfdCyan),
            ];

            string cutHex = fltOn ? $"{filt.Cutoff:X2}" : "00";
            string resHex = fltOn ? $"{filt.Resonance:X1}" : "0";
            var cutCol = filt.HasConflict ? VfdDisplayControl.VfdRed : VfdDisplayControl.VfdCyan;
            vfd.SegmentFields =
            [
                new($"V{c * 3 + 1} NOTE", vNotes[0], vOn[0] ? VfdDisplayControl.VfdCyan : VfdDisplayControl.VfdAmber, 3),
                new($"V{c * 3 + 2} NOTE", vNotes[1], vOn[1] ? VfdDisplayControl.VfdCyan : VfdDisplayControl.VfdAmber, 3),
                new($"V{c * 3 + 3} NOTE", vNotes[2], vOn[2] ? VfdDisplayControl.VfdCyan : VfdDisplayControl.VfdAmber, 3),
                new("CUT", cutHex, cutCol, 2, FixedPrefix: "$"),
                new("RES", resHex, VfdDisplayControl.VfdAmber, 1),
                new("VOL", s.NoMasterVol ? "-" : "F", VfdDisplayControl.VfdAmber, 1, FixedPrefix: "$"),
            ];
            vfd.DotMatrixText = FormatVfdFilterReadout(filt, fltOn, is6581, _vm?.StageVfdLocalizeFilters == true);
            vfd.DotMatrixColor = filt.HasConflict ? VfdDisplayControl.VfdRed : (fltOn ? VfdDisplayControl.VfdAmber : VfdDisplayControl.VfdCyan);

            float rawBus = Math.Clamp(StageScope.GetChipBusLevel(c) * 1.7f, 0f, 1f);
            _vfdBusPeaks[c] = rawBus >= _vfdBusPeaks[c] ? rawBus : MathF.Max(0f, _vfdBusPeaks[c] - 0.025f);
            int cutSegs = fltOn && filt.Cutoff > 0 ? Math.Clamp((int)Math.Ceiling((filt.Cutoff / 255.0) * 16), 1, 16) : 0;
            int resSegs = fltOn && filt.Resonance > 0 ? Math.Clamp((int)Math.Ceiling((filt.Resonance / 15.0) * 8), 1, 8) : 0;
            int busLit = (int)Math.Round(rawBus * 20);
            int busPeak = _vfdBusPeaks[c] > 0.04f ? (int)Math.Round(_vfdBusPeaks[c] * 19) : -1;

            vfd.Bargraphs =
            [
                new("CUTOFF", "$00|$40|$80|$C0|$FF", 16, cutSegs, -1, cutCol, cutCol, cutCol, 16, 16, 1.0),
                new("RES 0-F", "0|7|F", 8, resSegs, -1, VfdDisplayControl.VfdAmber, VfdDisplayControl.VfdAmber, VfdDisplayControl.VfdRed, 4, 6, 0.50),
                new("CHIP BUS OUT (POST-FLT)", "-36|-24|-18|-12|-6|-3|0dB", 20, busLit, busPeak,
                    VfdDisplayControl.VfdCyan, VfdDisplayControl.VfdAmber, VfdDisplayControl.VfdRed, 12, 16, 1.25),
            ];

            string conflictStr = filt.HasConflict ? Loc.Instance["StageVfdConflict"] : "";
            string title = $"SID {c + 1} · {(is6581 ? "6581" : "8580")} · {addr}";
            string tip = Loc.Format("StageVfdTipFmt", title, fltOn ? filt.Mode : "OFF", filt.Cutoff, filt.Resonance, conflictStr);
            if (!string.Equals(_lastVfdTips[c], tip, StringComparison.Ordinal))
            {
                _lastVfdTips[c] = tip;
                ToolTip.SetTip(vfd, tip);
            }
        }
    }

    private static string FormatVfdFilterReadout(ChipFilterState filt, bool fltOn, bool is6581, bool localize)
    {
        if (filt.HasConflict) return localize ? Loc.Instance["VfdFilterConflict"] : "FILTER CONFLICT!";
        if (!fltOn) return localize ? Loc.Instance["VfdFilterBypass"] : "FILTER BYPASS";

        double norm = filt.Cutoff / 255.0;
        double hz = is6581
            ? 150.0 + Math.Pow(norm, 1.60) * 10350.0
            : 30.0 + Math.Pow(norm, 1.35) * 11970.0;
        string hzStr = hz >= 1000.0 ? $"~{hz / 1000.0:F1}kHz" : $"~{hz:F0}Hz";
        string MapToken(string tok) => tok switch
        {
            "LP" => localize ? Loc.Instance["VfdFilterLp"] : "LOWPASS",
            "BP" => localize ? Loc.Instance["VfdFilterBp"] : "BANDPASS",
            "HP" => localize ? Loc.Instance["VfdFilterHp"] : "HIGHPASS",
            "OFF" => localize ? Loc.Instance["VfdFilterOff"] : "OFF",
            _ => tok,
        };
        string modeFull = filt.Mode.Contains('+')
            ? string.Join('+', Array.ConvertAll(filt.Mode.Split('+'), MapToken))
            : MapToken(filt.Mode);
        return $"{modeFull} {hzStr}";
    }

    private void UpdateTelemetryHud(Services.PreviewController p, State.ProjectSession s, PreviewTrackerSnapshot? snap, int chipCount)
    {
        int totalVoices = p.IsSidPreview
            ? Math.Clamp(Math.Max(p.MonitorVoiceCount, chipCount * 3), 1, 9)
            : Math.Clamp(p.MonitorVoiceCount, 1, 9);
        int active = StageScope.ActiveVoiceCount;

        float peak = StageScope.MasterPeakLevel;
        bool hasPeak = peak > 0.0005f;
        double db = hasPeak ? 20.0 * Math.Log10(peak) : -96.0;
        bool isClip = hasPeak && db >= -0.35;

        string tv = s.VideoStandardIndex == 1 ? "NTSC" : "PAL";
        string posText;
        bool isBarDownbeat = false;
        bool isBeat = false;
        if (snap is not null && snap.TotalRows > 0)
        {
            int row = snap.RowForTime(p.PositionSec);
            int barRows = Math.Max(1, snap.BarRows);
            int beatRows = Math.Max(1, snap.BeatRows);
            int bar = row / barRows + 1;
            posText = $"T{bar:D3} · ${row:X3}";

            isBarDownbeat = p.IsPlaying && (row % barRows) == 0;
            isBeat = p.IsPlaying && (row % beatRows) == 0;
        }
        else
        {
            posText = $"{TimeSpan.FromSeconds(Math.Max(0, p.PositionSec)):mm\\:ss\\.f}";
        }

        if (_vm is not null && _vm.StageVfdMode)
        {
            if (!VfdTelemetryBar.IsVisible) return;
            string vfdSync = snap is not null && snap.TotalRows > 0 ? posText.Replace(" · ", " ") : posText;
            string speedClean = s.MultispeedLabel
                .Replace("0.5×", "1/2X", StringComparison.OrdinalIgnoreCase)
                .Replace("0.5x", "1/2X", StringComparison.OrdinalIgnoreCase)
                .Replace("×", "X", StringComparison.Ordinal)
                .Replace(" · ", " ", StringComparison.Ordinal)
                .Replace("·", " ", StringComparison.Ordinal)
                .Trim();
            string vfdClock = $"{tv} {speedClean}".ToUpperInvariant();
            string vfdPeak = hasPeak
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{db:+0.0;-0.0;0.0}DB")
                : "-INF DB";
            float peakNorm = hasPeak ? Math.Clamp((float)((db + 36.0) / 36.0), 0f, 1f) : 0f;

            string ramText = "";
            int ramStatus = 0;
            string rasterText = "";
            int rasterStatus = 0;
            if (snap is not null)
            {
                int? maxRam = int.TryParse(s.MaxRamBytesText?.Trim(), out int parsedRam) && parsedRam > 0 ? parsedRam : null;
                var m = snap.ComputeBudgetMetrics(maxRam);
                ramText = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{m.EstimatedTotalRamBytes / 1024.0:F1}/{m.TargetRamBytes / 1024.0:F1}K");
                ramStatus = m.RamRatio > 1.0 ? 2 : (m.RamRatio >= 0.80 ? 1 : 0);

                var r = snap.EstimateRasterTime(s.Multispeed, s.VideoStandardIndex == 1);
                rasterText = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{r.EstimatedLines}/{r.FrameLines}  {r.CpuPct:F0}%");
                rasterStatus = r.CpuPct > 70.0 ? 2 : (r.CpuPct >= 40.0 ? 1 : 0);
            }

            int fps = (int)Math.Round(StageScope.MeasuredFps);
            VfdTelemetryBar.UpdateTelemetry(
                vfdSync,
                isBarDownbeat ? 2 : (isBeat ? 1 : 0),
                vfdClock,
                $"{active}/{totalVoices}",
                active > 0,
                vfdPeak,
                peakNorm,
                isClip,
                fps,
                snap is not null,
                ramText,
                ramStatus,
                rasterText,
                rasterStatus);
            return;
        }

        int stdFps = (int)Math.Round(StageScope.MeasuredFps);
        FpsReadout.Text = stdFps > 0 ? $"{stdFps}" : "--";
        PolyReadout.Text = $"{active} / {totalVoices}";
        PolyLed.Classes.Set("active", active > 0);

        PeakReadout.Text = hasPeak ? $"{db:+0.0;-0.0;0.0} dB" : "-∞ dB";
        ClipLed.Classes.Set("clip", isClip);

        ClockReadout.Text = $"{tv} · {s.MultispeedLabel}";
        PosReadout.Text = posText;
        BeatLed.Classes.Set("bar", isBarDownbeat);
        BeatLed.Classes.Set("beat", isBeat && !isBarDownbeat);
    }
}
