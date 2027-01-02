using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ChipForge.Core;
using ChipForge.Gui.Controls;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Full-workspace SID oscilloscope stage view (1×3 / 2×3 / 3×3 adaptive voice scopes + hardware telemetry).</summary>
public partial class ScopeStageView : UserControl
{
    private readonly record struct VfdTubeState(
        bool Valid,
        int ChipIdx,
        string Addr,
        bool Is6581,
        string Stereo,
        ChipFilterState Filter,
        bool V0On,
        bool V1On,
        bool V2On,
        string V0Note,
        string V1Note,
        string V2Note,
        int CutSegs,
        int ResSegs,
        int BusLit,
        int BusPeak,
        string DotText,
        string VolChar,
        string Language);

    private static readonly ChipFilterState OffFilterState = new("OFF", 0, 0, 0, false);
    private static readonly IBrush TempoNormalBrush = new SolidColorBrush(Color.Parse("#3DD6C6"));
    private static readonly IBrush TempoModifiedBrush = new SolidColorBrush(Color.Parse("#FFB257"));
    private static readonly IBrush RegLabelBrush = new SolidColorBrush(Color.Parse("#6F7C94"));
    private static readonly IBrush RegValueBrush = new SolidColorBrush(Color.Parse("#E6EEF8"));
    private static readonly IBrush RegCyanBrush = new SolidColorBrush(VfdDisplayControl.VfdCyan);
    private static readonly IBrush RegWaveIdleBrush = new SolidColorBrush(Color.Parse("#9FB5D6"));
    private static readonly IBrush RegDimBrush = new SolidColorBrush(Color.Parse("#526078"));
    private static readonly IBrush RegDividerBrush = new SolidColorBrush(Color.Parse("#1A2231"));

    private sealed class MonoVoiceRuns
    {
        public readonly Run Prefix = new();
        public readonly Run Freq = new();
        public readonly Run Pw = new();
        public readonly Run Ctrl = new();
        public readonly Run Wave = new();
    }

    private sealed class MonoRegRow
    {
        public readonly TextBlock ChipCell = new() { FontSize = 10.0, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        public readonly TextBlock V1Cell = new() { FontSize = 10.0, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        public readonly TextBlock V2Cell = new() { FontSize = 10.0, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        public readonly TextBlock V3Cell = new() { FontSize = 10.0, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        public readonly TextBlock FltCell = new() { FontSize = 10.0, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

        public readonly Run ChipLabel = new() { Foreground = RegLabelBrush };
        public readonly Run ChipAddr = new() { Foreground = RegCyanBrush, FontWeight = FontWeight.SemiBold };
        public readonly MonoVoiceRuns V1 = new();
        public readonly MonoVoiceRuns V2 = new();
        public readonly MonoVoiceRuns V3 = new();
        public readonly Run FltLabel = new();
        public readonly Run Cut = new();
        public readonly Run Res = new();
        public readonly Run Route = new();
        public readonly Run Mode = new();
        public readonly Run Vol = new();

        public void SetVisible(bool visible)
        {
            ChipCell.IsVisible = visible;
            V1Cell.IsVisible = visible;
            V2Cell.IsVisible = visible;
            V3Cell.IsVisible = visible;
            FltCell.IsVisible = visible;
        }
    }

    private MainViewModel? _vm;
    private readonly float[] _vfdBusPeaks = new float[3];
    private readonly string[] _lastVfdTips = ["", "", ""];
    private int _lastVfdCols = -1;
    private PreviewTrackerSnapshot? _cachedVfdFilterSnap;
    private int _cachedVfdFilterRow = -1;
    private readonly ChipFilterState[] _cachedVfdFilterStates = new ChipFilterState[3];
    private readonly (byte Vol, bool HasExplicitCmd)[] _cachedVfdMasterVols = new (byte, bool)[3];
    private readonly bool[] _cachedVfdFilterValid = new bool[3];
    private readonly VfdTubeState[] _lastVfdTubeStates = new VfdTubeState[3];

    private PreviewTrackerSnapshot? _cachedBudgetSnap;
    private int? _cachedBudgetMaxRam;
    private int _cachedBudgetMultispeed = int.MinValue;
    private bool _cachedBudgetNtsc;
    private string _cachedRamText = "";
    private int _cachedRamStatus;
    private string _cachedRasterText = "";
    private int _cachedRasterStatus;

    private readonly MonoRegRow[] _monoRegRows = new MonoRegRow[3];
    private readonly Border[] _monoRegDividers = new Border[4];
    private readonly VfdRegChipData[] _vfdRegRowsBuf = new VfdRegChipData[3];
    private readonly byte[] _lastRegSnapshot = new byte[3 * 25];
    private readonly bool[] _lastRegValid = new bool[3];
    private readonly string[] _lastRegAddr = ["", "", ""];
    private int _lastRegChips = -1;
    private bool? _lastRegVfdMode;

    private bool _rafRunning;
    private bool _rafScheduled;
    private bool _isAttached;
    private bool _showRawTempo;
    private OfflineStageConfig? _offlineConfig;

    public readonly record struct OfflineStageConfig(
        bool ShowHud,
        bool StageGlow,
        bool ShowVfd,
        bool VfdLocalizeFilters,
        bool ShowChipBus,
        bool ShowRoll,
        bool ShowSpectrum,
        bool SwapSid23,
        int TargetFps,
        bool HideHeader = true,
        bool ShowRegs = false);

    public ScopeStageView()
    {
        InitializeComponent();
        InitMonoRegGrid();
        StageScope.VoiceMuteToggled += v => _vm?.Preview.ToggleChannelMute(v);
        StageScope.VoiceSoloToggled += v => _vm?.Preview.ToggleChannelSolo(v);
        StageScope.SeekRequested += sec =>
        {
            if (_vm is null || _offlineConfig.HasValue) return;
            _vm.Preview.Seek(sec);
            OnStageFrame();
        };
        VfdTelemetryBar.TempoClicked += ToggleTempoDisplayMode;
        VfdTelemetryBar.TempoHoverChanged += over =>
            ToolTip.SetTip(VfdTelemetryBar, over ? Loc.Instance["StageTempoToggleTip"] : null);
        StageRegsBorder.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && StageRegsBorder.IsVisible && IsVisible && _vm is not null && !_offlineConfig.HasValue)
                OnStageFrame();
        };
        VfdRegsPanel.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && StageRegsBorder.IsVisible && IsVisible && _vm is not null && !_offlineConfig.HasValue)
                OnStageFrame();
        };
    }

    private void InitMonoRegGrid()
    {
        static Run Muted(string text) => new(text) { Foreground = RegLabelBrush };

        static void PopulateVoiceCell(TextBlock tb, MonoVoiceRuns runs)
        {
            tb.Classes.Add("mono");
            tb.Inlines!.Add(runs.Prefix);
            tb.Inlines.Add(Muted(" F:"));
            tb.Inlines.Add(runs.Freq);
            tb.Inlines.Add(Muted(" PW:"));
            tb.Inlines.Add(runs.Pw);
            tb.Inlines.Add(Muted(" C:"));
            tb.Inlines.Add(runs.Ctrl);
            tb.Inlines.Add(Muted(" "));
            tb.Inlines.Add(runs.Wave);
        }

        for (int i = 0; i < 4; i++)
        {
            var div = new Border
            {
                Width = 1,
                Background = RegDividerBrush,
                Margin = new Thickness(7, 1, 9, 1),
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            Grid.SetColumn(div, i * 2 + 1);
            Grid.SetRow(div, 0);
            _monoRegDividers[i] = div;
            StageRegsMonoGrid.Children.Add(div);
        }

        for (int r = 0; r < 3; r++)
        {
            var row = new MonoRegRow();
            row.ChipCell.Classes.Add("mono");
            row.ChipCell.Inlines!.Add(row.ChipLabel);
            row.ChipCell.Inlines.Add(Muted(" "));
            row.ChipCell.Inlines.Add(row.ChipAddr);

            PopulateVoiceCell(row.V1Cell, row.V1);
            PopulateVoiceCell(row.V2Cell, row.V2);
            PopulateVoiceCell(row.V3Cell, row.V3);

            row.FltCell.Classes.Add("mono");
            row.FltCell.Inlines!.Add(row.FltLabel);
            row.FltCell.Inlines.Add(Muted(" CUT:"));
            row.FltCell.Inlines.Add(row.Cut);
            row.FltCell.Inlines.Add(Muted(" R:"));
            row.FltCell.Inlines.Add(row.Res);
            row.FltCell.Inlines.Add(Muted(" "));
            row.FltCell.Inlines.Add(row.Route);
            row.FltCell.Inlines.Add(Muted(" "));
            row.FltCell.Inlines.Add(row.Mode);
            row.FltCell.Inlines.Add(Muted(" V:"));
            row.FltCell.Inlines.Add(row.Vol);

            Grid.SetRow(row.ChipCell, r); Grid.SetColumn(row.ChipCell, 0);
            Grid.SetRow(row.V1Cell, r);   Grid.SetColumn(row.V1Cell, 2);
            Grid.SetRow(row.V2Cell, r);   Grid.SetColumn(row.V2Cell, 4);
            Grid.SetRow(row.V3Cell, r);   Grid.SetColumn(row.V3Cell, 6);
            Grid.SetRow(row.FltCell, r);  Grid.SetColumn(row.FltCell, 8);

            row.SetVisible(r == 0);
            _monoRegRows[r] = row;
            StageRegsMonoGrid.Children.Add(row.ChipCell);
            StageRegsMonoGrid.Children.Add(row.V1Cell);
            StageRegsMonoGrid.Children.Add(row.V2Cell);
            StageRegsMonoGrid.Children.Add(row.V3Cell);
            StageRegsMonoGrid.Children.Add(row.FltCell);
        }
    }

    private void OnTempoTogglePointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            ToggleTempoDisplayMode();
        }
    }

    private void ToggleTempoDisplayMode()
    {
        _showRawTempo = !_showRawTempo;
        if (_vm is null) return;
        var p = _vm.Preview;
        var s = _vm.Session;
        var snap = _vm.Tracker.Snapshot;
        double posSec = p.IsPlaying
            ? (PreviewAudioService.GetStatus() is { TotalFrames: > 0 } st ? st.CurrentSec : 0.0)
            : p.PositionSec;
        int chipCount = p.IsPlaying && p.IsSidPreview && PreviewAudioService.LastSidPreviewChipCount > 0
            ? Math.Max(s.NumSids, PreviewAudioService.LastSidPreviewChipCount)
            : s.NumSids;
        UpdateTelemetryHud(p, s, snap, chipCount, posSec);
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
        if (_vm is not null)
        {
            _vm.Preview.Tick -= OnTick;
            _vm.Preview.PropertyChanged -= OnPreviewPropertyChanged;
        }
        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.Preview.Tick += OnTick;
            _vm.Preview.PropertyChanged += OnPreviewPropertyChanged;
            if (_isAttached && IsVisible)
            {
                OnStageFrame();
                EnsureRafStarted();
            }
        }
        else
        {
            StopRaf();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        Loc.Instance.PropertyChanged += OnLocaleChanged;
        if (IsVisible && _vm is not null)
        {
            OnStageFrame();
            EnsureRafStarted();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        StopRaf();
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]")) return;
        if (_isAttached && IsVisible && _vm is not null && !_offlineConfig.HasValue)
            OnStageFrame();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
        {
            if (IsVisible)
            {
                OnStageFrame();
                EnsureRafStarted();
            }
            else
            {
                StopRaf();
            }
        }
    }

    private void OnPreviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_offlineConfig.HasValue) return;
        if (e.PropertyName is nameof(Services.PreviewController.IsPlaying) or nameof(Services.PreviewController.IsBusy))
        {
            if (ShouldRunRaf())
                EnsureRafStarted();
            else
                StopRaf();
        }
    }

    private bool ShouldRunRaf() =>
        !_offlineConfig.HasValue && _isAttached && IsVisible && _vm is not null && (_vm.Preview.IsPlaying || _vm.Preview.IsBusy);

    private void EnsureRafStarted()
    {
        if (_rafScheduled || !ShouldRunRaf())
            return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null)
            return;
        _rafScheduled = true;
        _rafRunning = true;
        top.RequestAnimationFrame(OnRafFrame);
    }

    private void StopRaf()
    {
        _rafRunning = false;
    }

    private void OnRafFrame(TimeSpan _)
    {
        _rafScheduled = false;
        if (!ShouldRunRaf())
        {
            _rafRunning = false;
            return;
        }

        OnStageFrame();

        if (ShouldRunRaf())
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is not null)
            {
                _rafScheduled = true;
                _rafRunning = true;
                top.RequestAnimationFrame(OnRafFrame);
                return;
            }
        }
        _rafRunning = false;
    }

    private void OnTick()
    {
        if (_offlineConfig.HasValue || _vm is null || !IsVisible) return;
        if (ShouldRunRaf())
        {
            if (!_rafRunning)
                EnsureRafStarted();
            if (_rafRunning)
                return;
        }
        _rafRunning = false;
        OnStageFrame();
    }

    public void ConfigureOfflineExport(MainViewModel vm, OfflineStageConfig config)
    {
        _offlineConfig = config;
        StopRaf();
        DataContext = vm;
        StageHeaderBar.IsVisible = !config.HideHeader;
        HudPanel.IsVisible = config.ShowHud;
        StdHudBorder.IsVisible = !config.ShowVfd;
        VfdTelemetryBar.IsVisible = config.ShowVfd;
        VfdStripGrid.IsVisible = config.ShowVfd;
        StageRegsBorder.IsVisible = config.ShowRegs;
        StageRegsBorder.Classes.Set("vfd", config.ShowVfd);
        StageRegsMonoGrid.IsVisible = !config.ShowVfd;
        VfdRegsPanel.IsVisible = config.ShowVfd;
        _lastRegChips = -1;
        _lastRegVfdMode = null;

        StageScope.HideGroupHeaders = config.ShowVfd;
        StageScope.VfdMode = config.ShowVfd;
        StageScope.SwapSid23 = config.SwapSid23;
        StageScope.ShowChipBus = config.ShowChipBus;
        StageScope.StageGlow = config.StageGlow;
        StageScope.ShowRoll = config.ShowRoll;
        StageScope.ShowSpectrum = config.ShowSpectrum;
        StageScope.IsBusy = false;
        StageScope.IsLivePlaying = true;
    }

    public void DetachOfflineExport()
    {
        _offlineConfig = null;
        _lastRegChips = -1;
        _lastRegVfdMode = null;
        StopRaf();
        DataContext = null;
    }

    public void UpdateOfflineFrame(
        ulong framePos,
        double posSec,
        double deltaSec,
        int voiceCount,
        int chipCount,
        System.Collections.Generic.IReadOnlyList<PreviewNoteEvent> timeline,
        bool isSidPreview,
        System.Collections.Generic.IReadOnlySet<int>? mutedVoices)
    {
        if (_vm is null || _offlineConfig is not { } cfg) return;
        var p = _vm.Preview;
        var s = _vm.Session;
        var snap = _vm.Tracker.Snapshot;

        StageScope.DurationSec = 0.0;
        StageScope.UpdateStageTelemetry(snap, s.Sid2Address, s.NoMasterVol);
        StageScope.Update(
            posSec,
            voiceCount,
            chipCount,
            timeline,
            isSidPreview,
            mutedVoices,
            offlineFramePos: framePos,
            fixedDeltaSec: deltaSec);

        if (cfg.ShowHud)
            UpdateTelemetryHudCore(p, s, snap, chipCount, posSec, cfg);
        if (cfg.ShowVfd)
            UpdateVfdDisplaysCore(p, s, snap, chipCount, posSec, cfg, deltaSec, framePos);
        if (cfg.ShowRegs)
            UpdateStageRegisters(p, s, chipCount, framePos);
    }

    private void OnStageFrame()
    {
        if (_offlineConfig.HasValue || _vm is null || !IsVisible) return;
        var p = _vm.Preview;
        var s = _vm.Session;
        var snap = _vm.Tracker.Snapshot;
        double posSec = p.IsPlaying
            ? (PreviewAudioService.GetStatus() is { TotalFrames: > 0 } st ? st.CurrentSec : 0.0)
            : p.PositionSec;

        int chipCount = p.IsPlaying && p.IsSidPreview && PreviewAudioService.LastSidPreviewChipCount > 0
            ? Math.Max(s.NumSids, PreviewAudioService.LastSidPreviewChipCount)
            : s.NumSids;
        int voiceCount = p.IsSidPreview
            ? Math.Max(p.MonitorVoiceCount, chipCount * 3)
            : p.MonitorVoiceCount;

        StageScope.DurationSec = PreviewAudioService.GetStatus().TotalFrames > 0 ? p.DurationSec : 0.0;
        StageScope.UpdateStageTelemetry(snap, s.Sid2Address, s.NoMasterVol);
        StageScope.Update(
            posSec,
            voiceCount,
            chipCount,
            PreviewAudioService.LastPreviewTimeline,
            p.IsSidPreview,
            p.MutedChannelPositions);

        UpdateTelemetryHud(p, s, snap, chipCount, posSec);
        UpdateVfdDisplays(p, s, snap, chipCount, posSec);
        UpdateStageRegisters(p, s, chipCount, offlineFramePos: null);
    }

    private static void SetRun(Run run, string text, IBrush foreground)
    {
        if (!string.Equals(run.Text, text, StringComparison.Ordinal))
            run.Text = text;
        if (!ReferenceEquals(run.Foreground, foreground))
            run.Foreground = foreground;
    }

    private static void ApplyMonoVoice(MonoVoiceRuns runs, in VfdRegVoiceData v)
    {
        SetRun(runs.Prefix, v.Prefix, v.GateOn ? RegCyanBrush : RegLabelBrush);
        IBrush hexBrush = !v.Valid ? RegDimBrush : (v.GateOn ? RegCyanBrush : RegValueBrush);
        SetRun(runs.Freq, v.FreqHex, hexBrush);
        SetRun(runs.Pw, v.PwHex, hexBrush);
        SetRun(runs.Ctrl, v.CtrlHex, hexBrush);
        IBrush waveBrush = v.GateOn ? RegCyanBrush : (v.HasWave ? RegWaveIdleBrush : RegDimBrush);
        SetRun(runs.Wave, v.Wave7, waveBrush);
    }

    private void UpdateStageRegisters(
        Services.PreviewController p,
        State.ProjectSession s,
        int chipCount,
        ulong? offlineFramePos)
    {
        if (!StageRegsBorder.IsVisible)
            return;

        int chips = p.IsSidPreview ? Math.Clamp(chipCount, 1, 3) : 1;
        bool isVfd = _offlineConfig?.ShowVfd ?? VfdRegsPanel.IsVisible;
        bool layoutChanged = chips != _lastRegChips || isVfd != _lastRegVfdMode;
        if (layoutChanged)
        {
            for (int c = 0; c < 3; c++)
                _monoRegRows[c].SetVisible(c < chips);
            for (int i = 0; i < 4; i++)
                Grid.SetRowSpan(_monoRegDividers[i], chips);
        }

        Span<byte> regs = stackalloc byte[25];
        bool anyChipChanged = layoutChanged;

        for (int c = 0; c < chips; c++)
        {
            bool ok = offlineFramePos is { } fp
                ? PreviewAudioService.TryGetChipRegistersAt((long)fp, c, regs)
                : PreviewAudioService.TryGetChipRegisters(c, regs);

            string addr = FormatStageChipAddress(c, s, PreviewAudioService.LastTrackerSnapshot);
            var cachedSlice = _lastRegSnapshot.AsSpan(c * 25, 25);
            bool same = !layoutChanged
                && _lastRegValid[c] == ok
                && string.Equals(_lastRegAddr[c], addr, StringComparison.Ordinal)
                && (!ok || regs.SequenceEqual(cachedSlice));

            if (same)
                continue;

            anyChipChanged = true;
            _lastRegValid[c] = ok;
            _lastRegAddr[c] = addr;
            if (ok)
                regs.CopyTo(cachedSlice);

            var data = VfdRegsPanelControl.FormatChipData(c, s.Sid2Address, regs, ok);
            _vfdRegRowsBuf[c] = data;

            if (!isVfd)
            {
                var row = _monoRegRows[c];
                SetRun(row.ChipLabel, data.ChipLabel, RegLabelBrush);
                SetRun(row.ChipAddr, data.Addr, RegCyanBrush);
                ApplyMonoVoice(row.V1, data.V1);
                ApplyMonoVoice(row.V2, data.V2);
                ApplyMonoVoice(row.V3, data.V3);

                SetRun(row.FltLabel, "FLT", data.FilterActive ? RegCyanBrush : RegLabelBrush);
                IBrush fltHexBrush = !data.Valid ? RegDimBrush : (data.FilterActive ? RegCyanBrush : RegValueBrush);
                SetRun(row.Cut, data.CutHex, fltHexBrush);
                SetRun(row.Res, data.ResHex, fltHexBrush);
                SetRun(row.Route, data.Routing7, data.HasRouting ? RegCyanBrush : RegDimBrush);
                SetRun(row.Mode, data.Mode5, data.HasMode ? RegCyanBrush : RegDimBrush);
                SetRun(row.Vol, data.VolHex, data.Valid ? RegValueBrush : RegDimBrush);
            }
        }

        _lastRegChips = chips;
        _lastRegVfdMode = isVfd;

        if (isVfd && anyChipChanged)
            VfdRegsPanel.UpdateRegisters(chips, _vfdRegRowsBuf.AsSpan(0, chips));
    }

    private ChipFilterState GetCachedVfdFilterState(PreviewTrackerSnapshot? snap, int chipIdx, int curRow)
    {
        if (snap is null || chipIdx < 0 || chipIdx >= 3)
            return OffFilterState;
        if (!ReferenceEquals(_cachedVfdFilterSnap, snap) || _cachedVfdFilterRow != curRow)
        {
            _cachedVfdFilterSnap = snap;
            _cachedVfdFilterRow = curRow;
            Array.Clear(_cachedVfdFilterValid);
        }
        if (!_cachedVfdFilterValid[chipIdx])
        {
            _cachedVfdFilterStates[chipIdx] = snap.GetChipFilterStateAt(chipIdx, curRow);
            _cachedVfdMasterVols[chipIdx] = snap.GetChipMasterVolAt(chipIdx, curRow);
            _cachedVfdFilterValid[chipIdx] = true;
        }
        return _cachedVfdFilterStates[chipIdx];
    }

    private (byte Vol, bool HasExplicitCmd) GetCachedVfdMasterVol(PreviewTrackerSnapshot? snap, int chipIdx, int curRow)
    {
        if (snap is null || chipIdx < 0 || chipIdx >= 3)
            return (15, false);
        _ = GetCachedVfdFilterState(snap, chipIdx, curRow);
        return _cachedVfdMasterVols[chipIdx];
    }

    private static string FormatStageChipAddress(int chipIdx, State.ProjectSession s, PreviewTrackerSnapshot? snap) =>
        snap is null && s.LoadedSidFile is { } sidMeta && chipIdx >= 0 && chipIdx < sidMeta.SidAddresses.Length && sidMeta.SidAddresses[chipIdx] >= 0xD400
            ? $"${sidMeta.SidAddresses[chipIdx]:X4}"
            : SidRegisterFormatter.FormatChipBaseAddress(chipIdx, s.Sid2Address);

    private void UpdateVfdDisplays(Services.PreviewController p, State.ProjectSession s, PreviewTrackerSnapshot? snap, int chipCount, double posSec) =>
        UpdateVfdDisplaysCore(p, s, snap, chipCount, posSec, null, null, null);

    private void UpdateVfdDisplaysCore(
        Services.PreviewController p,
        State.ProjectSession s,
        PreviewTrackerSnapshot? snap,
        int chipCount,
        double posSec,
        OfflineStageConfig? offlineConfig,
        double? fixedDeltaSec,
        ulong? offlineFramePos)
    {
        if (!VfdStripGrid.IsVisible) return;
        int cols = p.IsSidPreview ? Math.Clamp(chipCount, 1, 3) : 1;
        if (cols != _lastVfdCols)
        {
            _lastVfdCols = cols;
            VfdStripGrid.ColumnDefinitions[1].Width = cols >= 2 ? new GridLength(12) : new GridLength(0);
            VfdStripGrid.ColumnDefinitions[2].Width = cols >= 2 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            VfdStripGrid.ColumnDefinitions[3].Width = cols >= 3 ? new GridLength(12) : new GridLength(0);
            VfdStripGrid.ColumnDefinitions[4].Width = cols >= 3 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            VfdChip1.IsVisible = cols >= 2;
            VfdChip2.IsVisible = cols >= 3;
        }

        int curRow = snap is not null && snap.TotalRows > 0 ? snap.RowForTime(posSec) : 0;

        bool swap23 = (offlineConfig?.SwapSid23 ?? (_vm?.StageSwapSid23 == true)) && cols == 3;
        bool localize = offlineConfig?.VfdLocalizeFilters ?? (_vm?.StageVfdLocalizeFilters == true);
        float decayScale = fixedDeltaSec is { } dt ? Math.Clamp((float)(dt * 60.0), 0.2f, 3.0f) : 1f;
        bool noMasterVol = s.NoMasterVol;
        string lang = Loc.Instance.CurrentLanguage;
        Span<byte> liveRegs = stackalloc byte[25];

        for (int visCol = 0; visCol < cols; visCol++)
        {
            int c = swap23 ? (visCol == 1 ? 2 : visCol == 2 ? 1 : 0) : visCol;
            var vfd = visCol switch { 0 => VfdChip0, 1 => VfdChip1, _ => VfdChip2 };
            string addr = FormatStageChipAddress(c, s, PreviewAudioService.LastTrackerSnapshot);
            bool is6581 = snap is not null && c < snap.ChipModels.Count
                ? snap.ChipModels[c] == SidChipModel.Mos6581
                : (c switch { 0 => s.Sid1ModelIndex == 1, 1 => s.Sid2ModelIndex == 1, _ => s.Sid3ModelIndex == 1 });
            string stereo = s.IsViceStereoActive && cols >= 2 ? (c == 0 ? "L" : c == 1 ? "R" : "C") : "C";
            var filt = GetCachedVfdFilterState(snap, c, curRow);
            var (masterVol, hasVolCmd) = GetCachedVfdMasterVol(snap, c, curRow);
            bool gotLiveRegs = snap is null && p.IsSidPreview && (offlineFramePos is { } fp
                ? PreviewAudioService.TryGetChipRegistersAt((long)fp, c, liveRegs)
                : PreviewAudioService.TryGetChipRegisters(c, liveRegs));
            if (gotLiveRegs)
            {
                byte fcLo = liveRegs[21];
                byte fcHi = liveRegs[22];
                byte resFilt = liveRegs[23];
                byte modeVol = liveRegs[24];
                int cut11 = ((fcHi << 3) | (fcLo & 0x07)) & 0x7FF;
                byte cut8 = (byte)Math.Clamp(cut11 >> 3, 0, 255);
                byte res4 = (byte)((resFilt >> 4) & 0x0F);
                byte route3 = (byte)(resFilt & 0x07);
                int modeBits = (modeVol >> 4) & 0x07;
                string modeStr = modeBits switch
                {
                    1 => "LP",
                    2 => "BP",
                    3 => "LP+BP",
                    4 => "HP",
                    5 => "LP+HP",
                    6 => "BP+HP",
                    7 => "LP+BP+HP",
                    _ => "OFF",
                };
                filt = new ChipFilterState(
                    Mode: modeStr,
                    Cutoff: cut8,
                    Resonance: res4,
                    FilterPtr: route3 != 0 && modeBits != 0 ? 1 : 0,
                    HasConflict: false,
                    FilteredVoiceMask: route3);
                masterVol = (byte)(modeVol & 0x0F);
                hasVolCmd = true;
            }
            string volChar = (noMasterVol && !hasVolCmd) ? "-" : $"{masterVol:X1}";

            bool fltOn = filt.FilterPtr > 0;
            int baseVoice = c * 3;
            bool vOn0 = StageScope.IsVoiceActive(baseVoice);
            bool vOn1 = StageScope.IsVoiceActive(baseVoice + 1);
            bool vOn2 = StageScope.IsVoiceActive(baseVoice + 2);
            string vNote0 = StageScope.GetVoiceNote(baseVoice);
            string vNote1 = StageScope.GetVoiceNote(baseVoice + 1);
            string vNote2 = StageScope.GetVoiceNote(baseVoice + 2);

            float rawBus = Math.Clamp(StageScope.GetChipBusLevel(c) * 1.7f, 0f, 1f);
            _vfdBusPeaks[c] = rawBus >= _vfdBusPeaks[c] ? rawBus : MathF.Max(0f, _vfdBusPeaks[c] - 0.025f * decayScale);
            int cutSegs = fltOn && filt.Cutoff > 0 ? Math.Clamp((int)Math.Ceiling((filt.Cutoff / 255.0) * 16), 1, 16) : 0;
            int resSegs = fltOn && filt.Resonance > 0 ? Math.Clamp((int)Math.Ceiling((filt.Resonance / 15.0) * 8), 1, 8) : 0;
            int busLit = (int)Math.Round(rawBus * 20);
            int busPeak = _vfdBusPeaks[c] > 0.04f ? (int)Math.Round(_vfdBusPeaks[c] * 19) : -1;
            string dotText = FormatVfdFilterReadout(filt, fltOn, is6581, localize);

            var nextState = new VfdTubeState(
                true, c, addr, is6581, stereo, filt,
                vOn0, vOn1, vOn2, vNote0, vNote1, vNote2,
                cutSegs, resSegs, busLit, busPeak, dotText, volChar, lang);

            if (_lastVfdTubeStates[visCol] == nextState)
                continue;
            _lastVfdTubeStates[visCol] = nextState;

            bool isLp = fltOn && filt.Mode.Contains("LP", StringComparison.OrdinalIgnoreCase);
            bool isBp = fltOn && filt.Mode.Contains("BP", StringComparison.OrdinalIgnoreCase);
            bool isHp = fltOn && filt.Mode.Contains("HP", StringComparison.OrdinalIgnoreCase);

            vfd.Annunciators =
            [
                new($"SID{c + 1}", true, VfdDisplayControl.VfdCyan),
                new("8580", !is6581, VfdDisplayControl.VfdCyan),
                new("6581", is6581, VfdDisplayControl.VfdAmber),
                new("L", stereo == "L", VfdDisplayControl.VfdAmber, Width: 15),
                new("C", stereo == "C", VfdDisplayControl.VfdAmber, Width: 15),
                new("R", stereo == "R", VfdDisplayControl.VfdAmber, Width: 15),
                new("LP", isLp, VfdDisplayControl.VfdAmber),
                new("BP", isBp, VfdDisplayControl.VfdAmber),
                new("HP", isHp, VfdDisplayControl.VfdAmber),
                new("CONF", filt.HasConflict, VfdDisplayControl.VfdRed),
                new("V1", vOn0, VfdDisplayControl.VfdCyan),
                new("V2", vOn1, VfdDisplayControl.VfdCyan),
                new("V3", vOn2, VfdDisplayControl.VfdCyan),
            ];

            string cutHex = fltOn ? $"{filt.Cutoff:X2}" : "00";
            string resHex = fltOn ? $"{filt.Resonance:X1}" : "0";
            string addrHex = addr.TrimStart('$');
            var cutCol = filt.HasConflict ? VfdDisplayControl.VfdRed : VfdDisplayControl.VfdCyan;
            vfd.SegmentFields =
            [
                new($"V{baseVoice + 1} NOTE", vNote0, vOn0 ? VfdDisplayControl.VfdCyan : VfdDisplayControl.VfdAmber, 3),
                new($"V{baseVoice + 2} NOTE", vNote1, vOn1 ? VfdDisplayControl.VfdCyan : VfdDisplayControl.VfdAmber, 3),
                new($"V{baseVoice + 3} NOTE", vNote2, vOn2 ? VfdDisplayControl.VfdCyan : VfdDisplayControl.VfdAmber, 3),
                new("ADDR", addrHex, VfdDisplayControl.VfdCyan, 4, FixedPrefix: "$"),
                new("CUT", cutHex, cutCol, 2, FixedPrefix: "$"),
                new("RES", resHex, VfdDisplayControl.VfdAmber, 1),
                new("VOL", volChar, VfdDisplayControl.VfdAmber, 1, FixedPrefix: "$"),
            ];
            vfd.DotMatrixText = dotText;
            vfd.DotMatrixColor = filt.HasConflict ? VfdDisplayControl.VfdRed : (fltOn ? VfdDisplayControl.VfdAmber : VfdDisplayControl.VfdCyan);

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
            if (!string.Equals(_lastVfdTips[visCol], tip, StringComparison.Ordinal))
            {
                _lastVfdTips[visCol] = tip;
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

    private void UpdateTelemetryHud(Services.PreviewController p, State.ProjectSession s, PreviewTrackerSnapshot? snap, int chipCount, double posSec) =>
        UpdateTelemetryHudCore(p, s, snap, chipCount, posSec, null);

    private void UpdateTelemetryHudCore(
        Services.PreviewController p,
        State.ProjectSession s,
        PreviewTrackerSnapshot? snap,
        int chipCount,
        double posSec,
        OfflineStageConfig? offlineConfig)
    {
        bool isPlayingOrOffline = p.IsPlaying || offlineConfig.HasValue;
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
        int curRow = 0;
        double liveBpm;
        double baseBpm = s.HasMidi ? (s.MidiStats?.Bpm ?? 0.0) : (s.StandaloneSong?.Bpm ?? 0.0);
        if (snap is not null && snap.TotalRows > 0)
        {
            curRow = snap.RowForTime(posSec);
            int barRows = Math.Max(1, snap.BarRows);
            int beatRows = Math.Max(1, snap.BeatRows);
            int bar = curRow / barRows + 1;
            posText = $"T{bar:D3} · ${curRow:X3}";

            isBarDownbeat = isPlayingOrOffline && (curRow % barRows) == 0;
            isBeat = isPlayingOrOffline && (curRow % beatRows) == 0;
            liveBpm = snap.InstantBpm(curRow, p.SpeedPct);
        }
        else
        {
            posText = $"{TimeSpan.FromSeconds(Math.Max(0, posSec)):mm\\:ss\\.f}";
            liveBpm = baseBpm > 0 ? baseBpm * (Math.Clamp(p.SpeedPct, 25, 400) / 100.0) : 0.0;
        }
        bool tempoSpeedModified = p.SpeedPct != 100 && (liveBpm > 0.0 || snap is { TotalRows: > 0 });
        string tempoText;
        if (_showRawTempo)
        {
            bool isNtsc = s.VideoStandardIndex == 1;
            if (snap is { TotalRows: > 0 })
            {
                var raw = snap.GetRawTempoAt(curRow, s.Multispeed, isNtsc);
                tempoText = raw.FunkR > 0
                    ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"F {raw.Ticks:D2}/{raw.FunkR:D2}")
                    : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{raw.Ticks,3} TKS");
            }
            else if (baseBpm > 0)
            {
                double frameHz = isNtsc ? 60.0 : 50.0;
                double tickHz = frameHz * (s.Multispeed == 0 ? 0.5 : Math.Max(1, s.Multispeed));
                int rawTicks = Math.Clamp((int)Math.Round((60.0 / (baseBpm * 4.0)) * tickHz), 2, 255);
                tempoText = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{rawTicks,3} TKS");
            }
            else
            {
                tempoText = "--- TKS";
            }
        }
        else
        {
            int roundedBpm = liveBpm > 0.0 ? Math.Clamp((int)Math.Round(liveBpm), 1, 999) : 0;
            tempoText = roundedBpm > 0
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{roundedBpm,3} BPM")
                : "--- BPM";
        }

        if (offlineConfig?.ShowVfd ?? (_vm is not null && _vm.StageVfdMode))
        {
            if (!VfdTelemetryBar.IsVisible) return;
            string vfdSync = snap is not null && snap.TotalRows > 0 ? posText.Replace(" · ", " ") : posText;
            string speedClean = s.Multispeed == 0
                ? $"1/2X {(s.VideoStandardIndex == 1 ? 30 : 25)} HZ"
                : s.MultispeedLabel
                    .Replace("0.5×", "1/2X", StringComparison.OrdinalIgnoreCase)
                    .Replace("0,5×", "1/2X", StringComparison.OrdinalIgnoreCase)
                    .Replace("0.5x", "1/2X", StringComparison.OrdinalIgnoreCase)
                    .Replace("0,5x", "1/2X", StringComparison.OrdinalIgnoreCase)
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
                int multispeed = s.Multispeed;
                bool isNtsc = s.VideoStandardIndex == 1;
                if (!ReferenceEquals(_cachedBudgetSnap, snap)
                    || _cachedBudgetMaxRam != maxRam
                    || _cachedBudgetMultispeed != multispeed
                    || _cachedBudgetNtsc != isNtsc)
                {
                    _cachedBudgetSnap = snap;
                    _cachedBudgetMaxRam = maxRam;
                    _cachedBudgetMultispeed = multispeed;
                    _cachedBudgetNtsc = isNtsc;

                    var m = snap.ComputeBudgetMetrics(maxRam);
                    _cachedRamText = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"{m.EstimatedTotalRamBytes / 1024.0,4:F1}/{m.TargetRamBytes / 1024.0,4:F1}K");
                    _cachedRamStatus = m.RamRatio > 1.0 ? 2 : (m.RamRatio >= 0.80 ? 1 : 0);

                    var r = snap.EstimateRasterTime(multispeed, isNtsc);
                    _cachedRasterText = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"{r.EstimatedLines,3}/{r.FrameLines} {r.CpuPct,3:F0}%");
                    _cachedRasterStatus = r.CpuPct > 70.0 ? 2 : (r.CpuPct >= 40.0 ? 1 : 0);
                }

                ramText = _cachedRamText;
                ramStatus = _cachedRamStatus;
                rasterText = _cachedRasterText;
                rasterStatus = _cachedRasterStatus;
            }

            int fps = offlineConfig?.TargetFps ?? (int)Math.Round(StageScope.MeasuredFps);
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
                tempoText,
                tempoSpeedModified,
                snap is not null,
                ramText,
                ramStatus,
                rasterText,
                rasterStatus,
                s.SongTitle ?? "",
                s.Author ?? "",
                s.Copyright ?? "",
                offlineConfig.HasValue ? posSec : null);
            return;
        }

        int stdFps = offlineConfig?.TargetFps ?? (int)Math.Round(StageScope.MeasuredFps);
        string fpsText = stdFps > 0 ? $"{stdFps}" : "--";
        if (!string.Equals(FpsReadout.Text, fpsText, StringComparison.Ordinal))
            FpsReadout.Text = fpsText;

        if (!string.Equals(TempoReadout.Text, tempoText, StringComparison.Ordinal))
            TempoReadout.Text = tempoText;
        var tempoBrush = tempoSpeedModified ? TempoModifiedBrush : TempoNormalBrush;
        if (!ReferenceEquals(TempoReadout.Foreground, tempoBrush))
            TempoReadout.Foreground = tempoBrush;

        string polyText = $"{active} / {totalVoices}";
        if (!string.Equals(PolyReadout.Text, polyText, StringComparison.Ordinal))
            PolyReadout.Text = polyText;
        PolyLed.Classes.Set("active", active > 0);

        string peakText = hasPeak
            ? string.Create(Loc.Instance.CurrentCulture, $"{db:+0.0;-0.0;0.0} dB")
            : "-∞ dB";
        if (!string.Equals(PeakReadout.Text, peakText, StringComparison.Ordinal))
            PeakReadout.Text = peakText;
        ClipLed.Classes.Set("clip", isClip);

        string clockText = $"{tv} · {s.MultispeedLabel}";
        if (!string.Equals(ClockReadout.Text, clockText, StringComparison.Ordinal))
            ClockReadout.Text = clockText;

        if (!string.Equals(PosReadout.Text, posText, StringComparison.Ordinal))
            PosReadout.Text = posText;
        BeatLed.Classes.Set("bar", isBarDownbeat);
        BeatLed.Classes.Set("beat", isBeat && !isBarDownbeat);
    }
}
