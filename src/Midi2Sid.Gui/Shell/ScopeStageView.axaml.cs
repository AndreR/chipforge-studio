using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Midi2Sid.Core;
using Midi2Sid.Gui.ViewModels;

namespace Midi2Sid.Gui.Shell;

/// <summary>Full-workspace SID oscilloscope stage view (1×3 / 2×3 / 3×3 adaptive voice scopes + hardware telemetry).</summary>
public partial class ScopeStageView : UserControl
{
    private MainViewModel? _vm;

    public ScopeStageView()
    {
        InitializeComponent();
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

    private void OnTick()
    {
        if (_vm is null || !IsVisible) return;
        var p = _vm.Preview;
        var s = _vm.Session;
        var snap = _vm.Tracker.Snapshot;

        StageScope.UpdateStageTelemetry(snap, s.Sid2Address, s.NoMasterVol);
        StageScope.Update(
            p.PositionSec,
            p.MonitorVoiceCount,
            s.NumSids,
            PreviewAudioService.LastPreviewTimeline,
            p.IsSidPreview,
            p.MutedChannelPositions);

        UpdateTelemetryHud(p, s, snap);
    }

    private void UpdateTelemetryHud(Services.PreviewController p, State.ProjectSession s, PreviewTrackerSnapshot? snap)
    {
        int totalVoices = p.IsSidPreview
            ? Math.Clamp(Math.Max(p.MonitorVoiceCount, s.NumSids * 3), 1, 9)
            : Math.Clamp(p.MonitorVoiceCount, 1, 9);
        int active = StageScope.ActiveVoiceCount;

        PolyReadout.Text = $"{active} / {totalVoices}";
        PolyLed.Classes.Set("active", active > 0);

        float peak = StageScope.MasterPeakLevel;
        if (peak <= 0.0005f)
        {
            PeakReadout.Text = "-∞ dB";
            ClipLed.Classes.Set("clip", false);
        }
        else
        {
            double db = 20.0 * Math.Log10(peak);
            PeakReadout.Text = $"{db:+0.0;-0.0;0.0} dB";
            ClipLed.Classes.Set("clip", db >= -0.35);
        }

        string tv = s.VideoStandardIndex == 1 ? "NTSC" : "PAL";
        ClockReadout.Text = $"{tv} · {s.MultispeedLabel}";

        if (snap is not null && snap.SecPerRow > 0)
        {
            int row = Math.Clamp((int)Math.Floor(p.PositionSec / snap.SecPerRow), 0, Math.Max(0, snap.TotalRows - 1));
            int barRows = Math.Max(1, snap.BarRows);
            int beatRows = Math.Max(1, snap.BeatRows);
            int bar = row / barRows + 1;
            PosReadout.Text = $"T{bar:D3} · ${row:X3}";

            bool isBarDownbeat = p.IsPlaying && (row % barRows) == 0;
            bool isBeat = p.IsPlaying && (row % beatRows) == 0;
            BeatLed.Classes.Set("bar", isBarDownbeat);
            BeatLed.Classes.Set("beat", isBeat && !isBarDownbeat);
        }
        else
        {
            PosReadout.Text = $"{TimeSpan.FromSeconds(Math.Max(0, p.PositionSec)):mm\\:ss\\.f}";
            BeatLed.Classes.Set("bar", false);
            BeatLed.Classes.Set("beat", false);
        }
    }
}
