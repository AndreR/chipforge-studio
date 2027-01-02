using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Gui.State;

namespace ChipForge.Gui.Services;

/// <summary>A voice (SID mode) or track (MIDI mode) monitor toggle in the transport/monitor dock.</summary>
public sealed partial class MonitorChannel : ObservableObject
{
    public MonitorChannel(int index, string label, int colorIndex)
    {
        Index = index;
        Label = label;
        ColorIndex = colorIndex;
    }

    public int Index { get; }
    public string Label { get; }
    public int ColorIndex { get; }
    [ObservableProperty] private bool _isEnabled = true;
}

/// <summary>
/// Owns the audio preview transport (MIDI ↔ SID A/B, play/pause/stop, speed, A-B loop, seek,
/// per-voice/per-track monitor mutes, single-track audition) and polls the native player status.
/// </summary>
public sealed partial class PreviewController : ObservableObject
{
    private readonly ProjectSession _session;
    private readonly LogService _log;
    private readonly AppProgressService _progress;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _reRenderTimer;
    private readonly DispatcherTimer _prewarmTimer;
    private AppProgressService.ActivityHandle? _renderProgressHandle;
    private AppProgressService.ActivityHandle? _prewarmProgressHandle;
    private AppProgressService.ActivityHandle? _exportProgressHandle;
    private bool _previewDirty = true;
    private bool _sidCountDirty;
    private bool _channelMuteDirty;
    private bool _auditioningLead;
    private int _liveRecSuppressDepth;
    private Task<bool>? _activeRenderTask;
    private ulong _loopStartFrame;
    private ulong _loopEndFrame;

    public bool SuppressReRenderDuringLivePlay { get; set; } = true;
    [ObservableProperty] private bool _hasPendingLiveRecReRender;
    public bool IsReRenderTimerPending => _reRenderTimer.IsEnabled;

    public IDisposable BeginLiveRecordingEditScope()
    {
        _liveRecSuppressDepth++;
        return new LiveRecEditScope(this);
    }

    private sealed class LiveRecEditScope(PreviewController owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner._liveRecSuppressDepth = Math.Max(0, owner._liveRecSuppressDepth - 1);
        }
    }

    public PreviewController(ProjectSession session, LogService log, AppProgressService? progress = null)
    {
        _session = session;
        _log = log;
        _progress = progress ?? new AppProgressService();
        Loc.Instance.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is null or "" or "Item[]")
                FormatLufsGainText();
        };
        _progress.PropertyChanged += OnProgressPropertyChanged;
        _session.MidiLoaded += () =>
        {
            _previewDirty = true;
            InstrumentWarningText = "";
            ResetLoudnessAnalysis();
            Stop();
            RebuildChannels();
            SchedulePrewarmSnapshot();
        };
        _session.StrophePlanReplaced += () =>
        {
            if (_session.HasMidi && !_session.IsStandaloneMode)
                SchedulePrewarmSnapshot();
        };
        _session.TracksChanged += () =>
        {
            _previewDirty = true;
            ResetLoudnessAnalysis();
            RebuildChannels();
            if (_session.HasMidi && !_session.IsStandaloneMode)
                SchedulePrewarmSnapshot();
        };
        _session.OptionsChanged += OnSessionOptionsChanged;
        PreviewAudioService.InstrumentsCustomized += OnInstrumentsCustomized;
        PreviewAudioService.InstrumentsReset += OnInstrumentsReset;
        _session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProjectSession.NormalizeLufs))
            {
                ApplyLiveLufsGain();
                if (_session.NormalizeLufs && IsSidPreview && _session.HasActiveSong)
                    ScheduleLoudnessAnalysis();
            }
            else if (e.PropertyName is nameof(ProjectSession.Sid1ModelIndex)
                or nameof(ProjectSession.Sid2ModelIndex)
                or nameof(ProjectSession.Sid3ModelIndex)
                or nameof(ProjectSession.Multispeed)
                or nameof(ProjectSession.VideoStandardIndex)
                or nameof(ProjectSession.ViceStereoModeIndex)
                or nameof(ProjectSession.LoadedSidFile)
                or nameof(ProjectSession.ActiveSubtuneIndex))
            {
                if (e.PropertyName is nameof(ProjectSession.LoadedSidFile) or nameof(ProjectSession.ActiveSubtuneIndex)
                    && !_session.IsSidFileMode)
                    return;
                ResetLoudnessAnalysis();
                if (_session.NormalizeLufs && IsSidPreview && _session.HasActiveSong)
                    ScheduleLoudnessAnalysis();
            }
            else if (e.PropertyName == nameof(ProjectSession.NumSidsIndex))
            {
                if (IsSidPreview) RebuildChannels();
                if (_session.HasActiveSong)
                {
                    _sidCountDirty = true;
                    _previewDirty = true;
                    if (IsSidPreview && PlayingTrackIndex is null && AuditioningSlot is null && !_auditioningLead)
                    {
                        _reRenderTimer?.Stop();
                        _reRenderTimer?.Start();
                    }
                }
            }
        };
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) => Poll());
        _reRenderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _reRenderTimer.Tick += async (_, _) =>
        {
            _reRenderTimer.Stop();
            if (!_previewDirty || !_session.HasActiveSong)
                return;
            if (IsRendering)
            {
                _reRenderTimer.Start();
                return;
            }
            try
            {
                var st = PreviewAudioService.GetStatus();
                bool isPlaying = IsPlaying || st.IsPlaying;
                if (HasPendingLiveRecReRender && SuppressReRenderDuringLivePlay && isPlaying)
                    return;
                bool forcePausedSid = _sidCountDirty && _session.HasActiveSong;
                bool shouldRender = PlayingTrackIndex is null
                    && AuditioningSlot is null && !_auditioningLead
                    && (IsSidPreview
                        ? (st.IsPlaying || _session.IsStandaloneMode || _session.IsSidFileMode || forcePausedSid)
                        : (_channelMuteDirty && st.IsPlaying));
                if (shouldRender)
                {
                    _sidCountDirty = false;
                    _channelMuteDirty = false;
                    await RenderAndLoadAsync(st.CurrentSec, autoPlay: st.IsPlaying);
                }
            }
            catch (Exception ex)
            {
                _log.Append($"ERROR re-rendering preview: {ex.Message}");
            }
        };
        _prewarmTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _prewarmTimer.Tick += (_, _) =>
        {
            _prewarmTimer.Stop();
            PrewarmSnapshotAsync().FireAndForget(context: "PreviewPrewarm");
        };
        RebuildChannels();
    }

    private void OnSessionOptionsChanged()
    {
        _renderEpoch++;
        _previewDirty = true;
        bool isPlaying = IsPlaying || PreviewAudioService.GetStatus().IsPlaying;
        if (_liveRecSuppressDepth > 0 && SuppressReRenderDuringLivePlay && isPlaying)
        {
            HasPendingLiveRecReRender = true;
            _reRenderTimer.Stop();
            return;
        }
        if (IsSidPreview && PlayingTrackIndex is null
            && AuditioningSlot is null && !_auditioningLead
            && (isPlaying || _session.IsStandaloneMode || _session.IsSidFileMode))
        {
            _reRenderTimer.Stop();
            _reRenderTimer.Start();
        }
    }

    private int _warningGeneration;
    private long _renderEpoch;
    private long _transportEpoch;

    private void OnInstrumentsReset()
    {
        int gen = Volatile.Read(ref _warningGeneration);
        void Apply()
        {
            if (gen == Volatile.Read(ref _warningGeneration))
                InstrumentWarningText = "";
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private void OnInstrumentsCustomized()
    {
        int gen = Volatile.Read(ref _warningGeneration);
        void Apply()
        {
            if (gen == Volatile.Read(ref _warningGeneration))
                InstrumentWarningText = "";
            _renderEpoch++;
            _previewDirty = true;
            if (IsSidPreview && PlayingTrackIndex is null
                && AuditioningSlot is null && !_auditioningLead
                && (PreviewAudioService.GetStatus().IsPlaying || _session.IsStandaloneMode || _session.IsSidFileMode))
            {
                _reRenderTimer.Stop();
                _reRenderTimer.Start();
            }
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    [ObservableProperty] private bool _isSidPreview = true;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isRendering;
    [ObservableProperty] private bool _isPrewarming;
    public bool IsBusy => IsRendering || IsPrewarming || _progress.HasScopeActivity;

    private void OnProgressPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppProgressService.HasScopeActivity))
            OnPropertyChanged(nameof(IsBusy));
    }

    partial void OnIsRenderingChanged(bool value)
    {
        if (value)
            _renderProgressHandle ??= _progress.Begin("", isIndeterminate: true, animateScope: true, showInTaskbar: false, priority: ActivityPriority.Background);
        else
        {
            _renderProgressHandle?.Dispose();
            _renderProgressHandle = null;
        }
        OnPropertyChanged(nameof(IsBusy));
    }

    partial void OnIsPrewarmingChanged(bool value)
    {
        if (value)
            _prewarmProgressHandle ??= _progress.Begin("", isIndeterminate: true, animateScope: true, showInTaskbar: false, priority: ActivityPriority.Background);
        else
        {
            _prewarmProgressHandle?.Dispose();
            _prewarmProgressHandle = null;
        }
        OnPropertyChanged(nameof(IsBusy));
    }

    partial void OnIsExportingChanged(bool value)
    {
        if (value)
            _exportProgressHandle ??= _progress.Begin("", isIndeterminate: true, animateScope: false, showInTaskbar: false, priority: ActivityPriority.Normal);
        else
        {
            _exportProgressHandle?.Dispose();
            _exportProgressHandle = null;
        }
    }
    [ObservableProperty] private double _positionSec;
    [ObservableProperty] private double _bufferedSec;
    [ObservableProperty] private double _durationSec;
    [ObservableProperty] private string _timeText = "00:00.00";
    [ObservableProperty] private string _durationText = "00:00.00";
    [ObservableProperty] private int _speedPct = 100;
    [ObservableProperty] private double _loopStartSec;
    [ObservableProperty] private double _loopEndSec;
    [ObservableProperty] private string _loopText = "";
    [ObservableProperty] private int? _playingTrackIndex;
    [ObservableProperty] private StropheAccompanimentSlot? _auditioningSlot;
    [ObservableProperty] private bool _isExporting;
    [ObservableProperty] private string _instrumentWarningText = "";
    public bool HasInstrumentWarning => !string.IsNullOrWhiteSpace(InstrumentWarningText);
    partial void OnInstrumentWarningTextChanged(string value) => OnPropertyChanged(nameof(HasInstrumentWarning));

    private CancellationTokenSource? _lufsCts;
    private Task<LoudnessReport?>? _lufsTask;
    private long _lufsGen;
    private bool _hasLufsReport;
    [ObservableProperty] private double _lufsGainDb;
    [ObservableProperty] private string _lufsGainText = "";
    public bool HasLufsGain => _session.NormalizeLufs && IsSidPreview && !string.IsNullOrWhiteSpace(LufsGainText);
    partial void OnLufsGainTextChanged(string value) => OnPropertyChanged(nameof(HasLufsGain));
    partial void OnIsSidPreviewChanged(bool value) => ApplyLiveLufsGain();

    private void FormatLufsGainText()
    {
        if (!_hasLufsReport)
        {
            LufsGainText = "";
            return;
        }
        LufsGainText = $"{(LufsGainDb >= 0 ? "+" : "")}{LufsGainDb.ToString("0.0", Loc.Instance.CurrentCulture)} dB";
    }

    private void ResetLoudnessAnalysis()
    {
        Interlocked.Increment(ref _lufsGen);
        _lufsCts?.Cancel();
        _lufsCts?.Dispose();
        _lufsCts = null;
        _lufsTask = null;
        _hasLufsReport = false;
        LufsGainDb = 0.0;
        LufsGainText = "";
        ApplyLiveLufsGain();
    }

    private void ApplyLiveLufsGain()
    {
        OnPropertyChanged(nameof(HasLufsGain));
        double targetGain = (_session.NormalizeLufs && IsSidPreview) ? LufsGainDb : 0.0;
        LoudnessNormalizer.SetLivePlaybackGainDb(targetGain);
    }

    private void ScheduleLoudnessAnalysis()
    {
        long gen = Interlocked.Increment(ref _lufsGen);
        _lufsCts?.Cancel();
        _lufsCts?.Dispose();
        _lufsCts = null;
        _lufsTask = null;

        if (!_session.NormalizeLufs || !IsSidPreview)
        {
            ApplyLiveLufsGain();
            return;
        }

        string? sidPath = _session.LoadedSidFile?.Path;
        bool isSidFile = !string.IsNullOrWhiteSpace(sidPath) && File.Exists(sidPath);
        string? sngPath = isSidFile ? null : _session.StandaloneSong?.ImportedSngPath;
        if (!isSidFile && (string.IsNullOrWhiteSpace(sngPath) || !File.Exists(sngPath)) && !_session.HasUnsavedChanges)
            sngPath = _session.OutputPath;
        if (!isSidFile && (string.IsNullOrWhiteSpace(sngPath) || !sngPath.EndsWith(".sng", StringComparison.OrdinalIgnoreCase) || !File.Exists(sngPath)))
        {
            _hasLufsReport = false;
            LufsGainDb = 0.0;
            LufsGainText = "";
            ApplyLiveLufsGain();
            return;
        }

        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        _lufsCts = cts;
        byte chipMask = (byte)(
            (_session.Sid1ModelIndex == 1 ? 1 : 0) |
            (_session.Sid2ModelIndex == 1 ? 2 : 0) |
            (_session.Sid3ModelIndex == 1 ? 4 : 0));
        int ms = _session.Multispeed;
        bool? ntsc = isSidFile ? (_session.VideoStandardIndex == 1) : (_session.VideoStandardIndex == 1 ? true : null);
        byte stereo = (byte)Math.Clamp(_session.ViceStereoModeIndex, 0, 2);
        var sidSnap = _session.LoadedSidFile;

        _lufsTask = Task.Run<LoudnessReport?>(async () =>
        {
            try
            {
                LoudnessReport? rep;
                if (isSidFile && sidSnap is not null)
                {
                    byte[] bytes = await File.ReadAllBytesAsync(sidPath!, token);
                    rep = await LoudnessNormalizer.AnalyzeSidAsync(
                        bytes, subtune: sidSnap.ActiveSubtune, chipIs6581Mask: chipMask,
                        ntscOverride: ntsc, stereoMode: stereo,
                        durationSec: sidSnap.DurationSec, ct: token);
                }
                else
                {
                    byte[] bytes = await File.ReadAllBytesAsync(sngPath!, token);
                    rep = await LoudnessNormalizer.AnalyzeSngAsync(
                        bytes, subtune: 0, chipIs6581Mask: chipMask,
                        multispeedOverride: ms > 0 ? ms : null, ntscOverride: ntsc,
                        stereoMode: stereo, ct: token);
                }
                if (token.IsCancellationRequested || gen != Volatile.Read(ref _lufsGen)) return null;
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested || gen != Volatile.Read(ref _lufsGen)) return;
                    if (rep is not null)
                    {
                        _hasLufsReport = true;
                        LufsGainDb = rep.GainDb;
                        FormatLufsGainText();
                    }
                    else
                    {
                        _hasLufsReport = false;
                        LufsGainDb = 0.0;
                        LufsGainText = "";
                    }
                    ApplyLiveLufsGain();
                });
                return rep;
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex)
            {
                _log.Append($"[LUFS] Analysis skipped: {ex.Message}");
                return null;
            }
        }, token);
    }

    public ObservableCollection<MonitorChannel> Channels { get; } = [];

    /// <summary>Strophe section start times for the scrubber (approximated by equal division).</summary>
    public IReadOnlyList<double> Sections
    {
        get
        {
            if (PlayingTrackIndex.HasValue) return [];
            int n = _session.StrophePlan.Count;
            if (n <= 1 || DurationSec <= 0) return [];
            return Enumerable.Range(0, n).Select(i => DurationSec * i / n).ToList();
        }
    }

    /// <summary>Raised every poll tick (≈30 Hz) on the UI thread; used to drive the scope dock.</summary>
    public event Action? Tick;
    /// <summary>Raised after a SID render (instrument list may have changed due to autotune).</summary>
    public event Action? SidInstrumentsRefreshed;
    /// <summary>Raised whenever an instrument warning is produced during render/play, even if the message text repeats.</summary>
    public event Action<string>? InstrumentWarningRaised;

    public void NotifySidInstrumentsRefreshed()
    {
        SyncDurationFromPreviewMeta();
        SidInstrumentsRefreshed?.Invoke();
    }

    private HashSet<int> _mutedPositionsCache = [];

    public int MonitorVoiceCount => IsSidPreview ? _session.VoiceCount : Math.Clamp(_session.TrackSummaries.Count, 1, 9);
    public IReadOnlySet<int> MutedChannelPositions => _mutedPositionsCache;

    public ushort GetSidVoiceMuteMask()
    {
        if (!IsSidPreview) return 0;
        ushort mask = 0;
        for (int i = 0; i < Channels.Count; i++)
        {
            int idx = Channels[i].Index;
            if (!Channels[i].IsEnabled && idx >= 0 && idx < 16)
                mask |= (ushort)(1 << idx);
        }
        return mask;
    }

    private void RebuildMutedPositionsCache()
    {
        var next = new HashSet<int>();
        for (int i = 0; i < Channels.Count; i++)
        {
            if (!Channels[i].IsEnabled)
                next.Add(i);
        }
        _mutedPositionsCache = next;
    }

    public void ToggleChannelMute(int position)
    {
        if (position < 0 || position >= Channels.Count) return;
        Channels[position].IsEnabled = !Channels[position].IsEnabled;
    }

    public void ToggleChannelSolo(int position)
    {
        if (position < 0 || position >= Channels.Count) return;
        bool alreadySolo = Channels[position].IsEnabled
            && Channels.Where((_, idx) => idx != position).All(c => !c.IsEnabled);
        for (int i = 0; i < Channels.Count; i++)
            Channels[i].IsEnabled = alreadySolo || i == position;
    }

    public void Start() => _timer.Start();

    public void Shutdown()
    {
        _progress.PropertyChanged -= OnProgressPropertyChanged;
        _renderProgressHandle?.Dispose();
        _renderProgressHandle = null;
        _prewarmProgressHandle?.Dispose();
        _prewarmProgressHandle = null;
        _exportProgressHandle?.Dispose();
        _exportProgressHandle = null;
        PreviewAudioService.InstrumentsCustomized -= OnInstrumentsCustomized;
        PreviewAudioService.InstrumentsReset -= OnInstrumentsReset;
        _timer.Stop();
        _reRenderTimer.Stop();
        _prewarmTimer.Stop();
        PreviewAudioService.Stop();
    }

    partial void OnDurationSecChanged(double value) => OnPropertyChanged(nameof(Sections));
    partial void OnPlayingTrackIndexChanged(int? value) => OnPropertyChanged(nameof(Sections));

    public void NotifySectionsChanged() => OnPropertyChanged(nameof(Sections));

    private void RebuildChannels()
    {
        foreach (var old in Channels)
            old.PropertyChanged -= OnChannelPropertyChanged;
        Channels.Clear();
        if (IsSidPreview)
        {
            for (int v = 0; v < _session.VoiceCount; v++)
            {
                var ch = new MonitorChannel(v, $"V{v + 1}", v);
                ch.PropertyChanged += OnChannelPropertyChanged;
                Channels.Add(ch);
            }
        }
        else
        {
            int i = 0;
            foreach (var sum in _session.TrackSummaries)
            {
                var ov = _session.TrackOverrides.FirstOrDefault(o => o.TrackIndex == sum.TrackIndex);
                if (ov is { Enabled: false }) continue;
                var ch = new MonitorChannel(sum.TrackIndex, $"T{sum.TrackIndex}", i++);
                ch.PropertyChanged += OnChannelPropertyChanged;
                Channels.Add(ch);
            }
        }
        RebuildMutedPositionsCache();
        PreviewAudioService.SetLiveVoiceMuteMask(GetSidVoiceMuteMask());
        OnPropertyChanged(nameof(MonitorVoiceCount));
    }

    private void OnChannelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MonitorChannel.IsEnabled))
            return;
        RebuildMutedPositionsCache();
        if (IsSidPreview)
        {
            PreviewAudioService.SetLiveVoiceMuteMask(GetSidVoiceMuteMask());
            return;
        }
        _previewDirty = true;
        _channelMuteDirty = true;
        if (_session.HasActiveSong && PlayingTrackIndex is null && AuditioningSlot is null && !_auditioningLead)
        {
            var st = PreviewAudioService.GetStatus();
            if (st.IsPlaying)
            {
                _reRenderTimer.Stop();
                _reRenderTimer.Start();
            }
        }
    }

    // ───────────────────────────── Source A/B ─────────────────────────────

    public async Task SetSourceAsync(bool isSid, bool triggerRender = true)
    {
        if (IsSidPreview == isSid)
            return;
        IsSidPreview = isSid;
        var st = PreviewAudioService.GetStatus();
        bool wasPlaying = st.IsPlaying;
        double resumeSec = st.IsBufferUsable ? st.CurrentSec : 0.0;
        RebuildChannels();
        if (triggerRender && st.IsBufferUsable && _session.HasActiveSong)
            await RenderAndLoadAsync(resumeSec, wasPlaying);
    }

    // ───────────────────────────── Transport ─────────────────────────────

    private void SchedulePrewarmSnapshot()
    {
        if (!_session.HasMidi || _session.IsStandaloneMode)
            return;
        IsPrewarming = true;
        _prewarmTimer.Stop();
        _prewarmTimer.Start();
    }

    private int _prewarmSeq;
    private Task? _prewarmTask;

    public Task WaitForPrewarmAsync()
    {
        if (_prewarmTimer.IsEnabled)
        {
            _prewarmTimer.Stop();
            return PrewarmSnapshotAsync();
        }
        return _prewarmTask ?? Task.CompletedTask;
    }

    public Task PrewarmSnapshotAsync()
    {
        if (!_session.HasMidi || _session.IsStandaloneMode)
            return Task.CompletedTask;
        int seq = ++_prewarmSeq;
        var opts = _session.BuildPreviewOptions(includePlan: true);
        if (string.IsNullOrWhiteSpace(opts.MidiPath))
        {
            if (seq == _prewarmSeq)
                IsPrewarming = false;
            return Task.CompletedTask;
        }
        var task = PrewarmSnapshotCoreAsync(seq, opts);
        _prewarmTask = task;
        return task;
    }

    private async Task PrewarmSnapshotCoreAsync(int seq, ConversionOptions opts)
    {
        IsPrewarming = true;
        try
        {
            await Task.Run(() => PreviewAudioService.PrewarmSidSnapshot(opts));
            if (seq == _prewarmSeq)
            {
                SyncDurationFromPreviewMeta();
                SidInstrumentsRefreshed?.Invoke();
            }
        }
        catch (Exception ex)
        {
            _log.Append($"ERROR prewarming tracker snapshot: {ex.Message}");
        }
        finally
        {
            if (seq == _prewarmSeq)
                IsPrewarming = false;
        }
    }

    private void SyncLiveSidMuteMaskForPlayback()
    {
        if (IsSidPreview && PlayingTrackIndex is null && AuditioningSlot is null && !_auditioningLead)
            PreviewAudioService.SetLiveVoiceMuteMask(GetSidVoiceMuteMask());
    }

    public async Task PlayAsync()
    {
        var st = PreviewAudioService.GetStatus();
        // Resume a paused or stopped buffer only if options/arrangement haven't changed since last render.
        if (!_previewDirty && st.IsBufferUsable && !st.IsPlaying && PlayingTrackIndex is null)
        {
            if (st.CurrentFrame >= st.TotalFrames)
                PreviewAudioService.Seek(0);
            SyncLiveSidMuteMaskForPlayback();
            if (PreviewAudioService.Play())
                IsPlaying = true;
            return;
        }
        double resumeSec = (st.IsBufferUsable && st.CurrentFrame > 0 && st.CurrentFrame < st.TotalFrames && PlayingTrackIndex is null)
            ? st.CurrentSec
            : 0.0;
        await RenderAndLoadAsync(resumeSec, autoPlay: true);
    }

    public async Task RestartFromStartAsync()
    {
        var st = PreviewAudioService.GetStatus();
        if (!_previewDirty && !_sidCountDirty && !_channelMuteDirty
            && PlayingTrackIndex is null && AuditioningSlot is null && !_auditioningLead
            && st.IsBufferUsable)
        {
            Seek(0.0);
            if (!st.IsPlaying)
            {
                SyncLiveSidMuteMaskForPlayback();
                PreviewAudioService.Play();
                IsPlaying = true;
            }
            return;
        }
        await RenderAndLoadAsync(0.0, autoPlay: true);
    }

    public async Task TogglePlayAsync()
    {
        if (IsPlaying || PreviewAudioService.GetStatus().IsPlaying) Pause();
        else await PlayAsync();
    }

    public void Pause()
    {
        _transportEpoch++;
        PreviewAudioService.Pause();
        IsPlaying = false;
        FlushPendingLiveRecReRenderIfStopped();
    }

    public void Stop()
    {
        _transportEpoch++;
        PreviewAudioService.Stop();
        IsPlaying = false;
        PlayingTrackIndex = null;
        AuditioningSlot = null;
        _auditioningLead = false;
        PositionSec = 0;
        TimeText = "00:00.00";
        SyncDurationFromPreviewMeta();
        FlushPendingLiveRecReRenderIfStopped();
    }

    private void FlushPendingLiveRecReRenderIfStopped()
    {
        if (!HasPendingLiveRecReRender)
            return;
        HasPendingLiveRecReRender = false;
        if (_previewDirty && IsSidPreview && _session.HasActiveSong
            && PlayingTrackIndex is null && AuditioningSlot is null && !_auditioningLead)
        {
            _reRenderTimer.Stop();
            _reRenderTimer.Start();
        }
    }

    public void Panic()
    {
        Stop();
        PreviewAudioService.StopAudition();
    }

    public void Seek(double sec)
    {
        if (!double.IsFinite(sec)) sec = 0.0;
        var st = PreviewAudioService.GetStatus();
        if (!st.IsBufferUsable) return;
        ulong frame = (ulong)Math.Clamp(sec * PreviewAudioService.DefaultSampleRate, 0, st.TotalFrames);
        PreviewAudioService.Seek(frame);
        var updated = PreviewAudioService.GetStatus();
        PositionSec = updated.CurrentSec;
        TimeText = FormatTime(updated.CurrentSec, true);
    }

    /// <summary>Jumps playback to the given 0-based strophe and optionally loops that strophe.</summary>
    public async Task JumpToStropheAsync(int stropheIndex, bool loopStrophe)
    {
        if (!_session.HasMidi) return;
        long transportEpochAtStart = _transportEpoch;
        int n = Math.Max(1, _session.StrophePlan.Count);
        int idx = Math.Clamp(stropheIndex, 0, n - 1);

        if (!IsSidPreview)
            await SetSourceAsync(isSid: true, triggerRender: false);

        var st = PreviewAudioService.GetStatus();
        if (_previewDirty || !st.IsBufferUsable || PlayingTrackIndex is not null)
        {
            if (!await RenderAndLoadAsync(0.0, autoPlay: false))
                return;
        }

        st = PreviewAudioService.GetStatus();
        if (!st.IsBufferUsable || _transportEpoch != transportEpochAtStart) return;

        double totalSec = st.TotalFrames / (double)PreviewAudioService.DefaultSampleRate;
        double startSec = totalSec * idx / n;
        double endSec = totalSec * (idx + 1) / n;

        if (loopStrophe && n > 1)
        {
            bool sameLoop = Math.Abs(LoopStartSec - startSec) < 0.25 && Math.Abs(LoopEndSec - endSec) < 0.25;
            if (sameLoop)
                ClearLoop();
            else
                SetLoop(startSec, endSec);
        }
        else if (!loopStrophe)
        {
            ClearLoop();
        }

        Seek(startSec);
        SyncLiveSidMuteMaskForPlayback();
        if (_transportEpoch == transportEpochAtStart && PreviewAudioService.Play())
            IsPlaying = true;
    }

    /// <summary>Auditions a single accompaniment slot (or lead if slot is null) isolated in SID mode without altering the strophe's mute states.</summary>
    public async Task ToggleSlotAuditionAsync(int stropheIndex, StropheAccompanimentSlot? slot)
    {
        bool sameLead = slot is null && _auditioningLead && PreviewAudioService.GetStatus().IsPlaying;
        bool sameSlot = slot is not null && ReferenceEquals(AuditioningSlot, slot) && PreviewAudioService.GetStatus().IsPlaying;
        if (sameLead || sameSlot)
        {
            Stop();
            _previewDirty = true;
            return;
        }
        while (_activeRenderTask is { IsCompleted: false } inflight)
            await inflight;
        if (!_session.HasMidi || IsRendering)
            return;

        var task = ToggleSlotAuditionCoreAsync(stropheIndex, slot);
        _activeRenderTask = task;
        try
        {
            await task;
        }
        finally
        {
            if (ReferenceEquals(_activeRenderTask, task))
                _activeRenderTask = null;
        }
    }

    private async Task<bool> ToggleSlotAuditionCoreAsync(int stropheIndex, StropheAccompanimentSlot? slot)
    {
        if (!IsSidPreview)
            await SetSourceAsync(isSid: true, triggerRender: false);

        IsRendering = true;
        long transportEpochAtStart = _transportEpoch;
        _reRenderTimer.Stop();
        try
        {
            var opts = _session.BuildPreviewOptions();
            int n = Math.Max(1, _session.StrophePlan.Count);
            int sIdx = Math.Clamp(stropheIndex, 0, n - 1);
            int slotIdx = (slot is not null && sIdx < _session.StrophePlan.Count)
                ? _session.StrophePlan[sIdx].AccompanimentSlots.IndexOf(slot)
                : -1;
            if ((slot is not null && slotIdx < 0) || opts.StrophePlan is null || sIdx >= opts.StrophePlan.Count)
                return false;

            // Isolate only the chosen voice (lead or slot) in its strophe without touching the user's real plan
            var isolatedPlan = opts.StrophePlan.Select(p => p.Clone()).ToList();
            for (int i = 0; i < isolatedPlan.Count; i++)
            {
                isolatedPlan[i].LeadMuted = !(slot is null && i == sIdx);
                for (int j = 0; j < isolatedPlan[i].AccompanimentSlots.Count; j++)
                    isolatedPlan[i].AccompanimentSlots[j].Muted = !(slot is not null && i == sIdx && j == slotIdx);
            }
            opts.StrophePlan = isolatedPlan;
            if (slot is { SourceTrackIndex: null } && opts.Accompany == AccompanimentMode.Off)
                opts.Accompany = AccompanimentMode.On;

            if (!await ValidateSidPreviewAsync(opts))
                return false;

            int voiceCount = _session.VoiceCount;
            var allVoices = Enumerable.Range(0, voiceCount).ToHashSet();
            ulong totalFrames = await Task.Run(() => PreviewAudioService.LoadSidSlotAuditionPreview(opts, allVoices));

            if (totalFrames > 0)
            {
                if (_transportEpoch != transportEpochAtStart)
                    return false;
                InstrumentWarningText = "";
                PlayingTrackIndex = null;
                AuditioningSlot = slot;
                _auditioningLead = slot is null;
                _previewDirty = true; // Next normal Play will restore the full arrangement
                double totalSec = totalFrames / (double)PreviewAudioService.DefaultSampleRate;
                double startSec = totalSec * sIdx / n;
                double endSec = totalSec * (sIdx + 1) / n;
                if (n > 1)
                    SetLoop(startSec, endSec);
                Seek(startSec);
                if (PreviewAudioService.Play())
                    IsPlaying = true;
                return true;
            }
            else
            {
                Stop();
                _previewDirty = true;
                return false;
            }
        }
        catch (Exception ex)
        {
            _log.Append($"ERROR auditioning voice: {ex.Message}");
            return false;
        }
        finally
        {
            IsRendering = false;
        }
    }

    private async Task<bool> ValidateSidPreviewAsync(ConversionOptions opts)
    {
        if (PreviewAudioService.HasMissingSidFontOrInstruments(opts))
        {
            Interlocked.Increment(ref _warningGeneration);
            InstrumentWarningText = Loc.Instance["PreviewNoSidFontOrInstrumentsWarning"];
            _log.Append($"WARNING: {InstrumentWarningText}");
            InstrumentWarningRaised?.Invoke(InstrumentWarningText);
            Stop();
            _previewDirty = true;
            return false;
        }

        var missingChs = await Task.Run(() => PreviewAudioService.ValidateSidPreviewInstruments(opts));
        if (missingChs.Count > 0)
        {
            Interlocked.Increment(ref _warningGeneration);
            InstrumentWarningText = Loc.Format("PreviewMissingInstrumentWarning", string.Join(", ", missingChs.Select(c => $"V{c}")));
            _log.Append($"WARNING: {InstrumentWarningText}");
            InstrumentWarningRaised?.Invoke(InstrumentWarningText);
            Stop();
            _previewDirty = true;
            return false;
        }

        InstrumentWarningText = "";
        return true;
    }

    public async Task<bool> AutotuneAndRefreshAsync()
    {
        if (!_session.HasMidi || IsRendering)
            return false;
        if (IsSidPreview)
            return await RenderAndLoadAsync(0.0, autoPlay: false);

        IsRendering = true;
        _reRenderTimer.Stop();
        try
        {
            var opts = _session.BuildPreviewOptions();
            await Task.Run(() => PreviewAudioService.LoadSidPreview(opts));
            SyncDurationFromPreviewMeta();
            SidInstrumentsRefreshed?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            _log.Append($"ERROR autotuning SID instruments: {ex.Message}");
            return false;
        }
        finally
        {
            IsRendering = false;
        }
    }

    public async Task<bool> RenderAndLoadAsync(double seekSec, bool autoPlay)
    {
        while (_activeRenderTask is { IsCompleted: false } inflight)
            await inflight;

        if (!_session.HasActiveSong || IsRendering)
            return false;

        var task = RenderAndLoadCoreAsync(seekSec, autoPlay);
        _activeRenderTask = task;
        try
        {
            return await task;
        }
        finally
        {
            if (ReferenceEquals(_activeRenderTask, task))
                _activeRenderTask = null;
        }
    }

    private async Task<bool> RenderAndLoadCoreAsync(double seekSec, bool autoPlay)
    {
        if ((_session.IsStandaloneMode || _session.IsSidFileMode) && !IsSidPreview)
            IsSidPreview = true;

        IsRendering = true;
        long renderEpochAtStart = _renderEpoch;
        long transportEpochAtStart = _transportEpoch;
        _previewDirty = false;
        HasPendingLiveRecReRender = false;
        _sidCountDirty = false;
        _channelMuteDirty = false;
        _reRenderTimer.Stop();
        if (IsSidPreview)
        {
            _prewarmTimer.Stop();
            _prewarmSeq++;
            IsPrewarming = false;
        }
        try
        {
            var opts = _session.BuildPreviewOptions();
            bool sidMode = IsSidPreview;
            var muted = Channels.Where(c => !c.IsEnabled).Select(c => c.Index).ToHashSet();
            var trackIdx = _session.TrackSummaries.Select(t => t.TrackIndex).ToList();

            if (sidMode && !_session.IsStandaloneMode && !_session.IsSidFileMode)
            {
                if (!await ValidateSidPreviewAsync(opts))
                    return false;
            }
            else
            {
                InstrumentWarningText = "";
            }

            bool preserveEditedTimeline = !sidMode
                && !_session.BypassTrackerEdits
                && (_session.TrackerOverrides.Count > 0 || _session.MutableArrangement is { Patterns.Count: > 0 })
                && PreviewAudioService.LastTrackerSnapshot is { TotalRows: > 0 };
            var snapBeforeMidiLoad = preserveEditedTimeline ? PreviewAudioService.LastTrackerSnapshot : null;

            ulong totalFrames = await Task.Run(() =>
            {
                if (sidMode)
                    return PreviewAudioService.LoadSidPreview(opts, activeVoices: null).TotalFrames;
                var activeTracks = trackIdx.Where(t => !muted.Contains(t)).ToHashSet();
                ulong frames = PreviewAudioService.LoadMidiPreview(opts.MidiPath, opts.SoundFontPath, opts.TrackOverrides, activeTracks);
                if (snapBeforeMidiLoad is { TotalRows: > 0 })
                    PreviewAudioService.RebuildPreviewTimelineFromSnapshot(snapBeforeMidiLoad);
                return frames;
            });

            if (preserveEditedTimeline && PreviewAudioService.LastTrackerSnapshot is { TotalRows: > 0 } latestSnap)
                PreviewAudioService.RebuildPreviewTimelineFromSnapshot(latestSnap);

            PlayingTrackIndex = null;
            AuditioningSlot = null;
            _auditioningLead = false;
            if (totalFrames > 0)
            {
                bool staleRender = _renderEpoch != renderEpochAtStart;
                if (sidMode)
                {
                    PreviewAudioService.SetLiveVoiceMuteMask(GetSidVoiceMuteMask());
                    if (!staleRender)
                        ScheduleLoudnessAnalysis();
                }
                else
                {
                    ApplyLiveLufsGain();
                }
                if (!staleRender)
                {
                    ulong seekFrame = (ulong)Math.Clamp(seekSec * PreviewAudioService.DefaultSampleRate, 0, totalFrames);
                    PreviewAudioService.Seek(seekFrame);
                    if (_loopEndFrame > _loopStartFrame)
                        PreviewAudioService.SetLoop(_loopStartFrame, _loopEndFrame);
                    if (autoPlay && _transportEpoch == transportEpochAtStart && PreviewAudioService.Play())
                        IsPlaying = true;
                }
            }
            if (_renderEpoch != renderEpochAtStart)
            {
                _previewDirty = true;
                if (sidMode && PlayingTrackIndex is null
                    && AuditioningSlot is null && !_auditioningLead)
                {
                    if (PreviewAudioService.GetStatus().IsPlaying || _session.IsStandaloneMode || _session.IsSidFileMode)
                    {
                        _reRenderTimer.Stop();
                        _reRenderTimer.Start();
                    }
                    else if (_session.HasMidi)
                    {
                        SchedulePrewarmSnapshot();
                    }
                }
                return false;
            }
            SyncDurationFromPreviewMeta();
            if (sidMode)
                SidInstrumentsRefreshed?.Invoke();
            return totalFrames > 0;
        }
        catch (Exception ex)
        {
            _log.Append($"ERROR rendering preview: {ex.Message}");
            return false;
        }
        finally
        {
            IsRendering = false;
        }
    }

    /// <summary>Plays (or stops) a single MIDI track through the GM synth.</summary>
    public async Task ToggleTrackAuditionAsync(int trackIndex)
    {
        if (PlayingTrackIndex == trackIndex && PreviewAudioService.GetStatus().IsPlaying)
        {
            Stop();
            return;
        }
        if (!_session.HasMidi)
            return;
        long transportEpochAtStart = _transportEpoch;

        var opts = _session.BuildPreviewOptions();
        var singleTrack = new HashSet<int> { trackIndex };
        var overridesForPlay = _session.TrackOverrides.Select(o =>
        {
            var c = o.Clone();
            if (c.TrackIndex == trackIndex) c.Enabled = true;
            return c;
        }).ToList();

        bool preserveEditedTimeline = !_session.BypassTrackerEdits
            && (_session.TrackerOverrides.Count > 0 || _session.MutableArrangement is { Patterns.Count: > 0 })
            && PreviewAudioService.LastTrackerSnapshot is { TotalRows: > 0 };
        var snapBeforeMidiLoad = preserveEditedTimeline ? PreviewAudioService.LastTrackerSnapshot : null;

        await SetSourceAsync(isSid: false, triggerRender: false);
        ulong frames = await Task.Run(() =>
        {
            ulong f = PreviewAudioService.LoadMidiPreview(opts.MidiPath, opts.SoundFontPath, overridesForPlay, singleTrack);
            if (snapBeforeMidiLoad is { TotalRows: > 0 })
                PreviewAudioService.RebuildPreviewTimelineFromSnapshot(snapBeforeMidiLoad);
            return f;
        });
        if (preserveEditedTimeline && PreviewAudioService.LastTrackerSnapshot is { TotalRows: > 0 } latestSnap)
            PreviewAudioService.RebuildPreviewTimelineFromSnapshot(latestSnap);
        if (frames > 0 && _transportEpoch == transportEpochAtStart)
        {
            PlayingTrackIndex = trackIndex;
            if (PreviewAudioService.Play())
                IsPlaying = true;
        }
    }

    // ───────────────────────────── Speed & loop ─────────────────────────────

    partial void OnSpeedPctChanged(int value) => PreviewAudioService.SetSpeed((uint)Math.Clamp(value, 25, 200));

    public void SetLoopA()
    {
        _loopStartFrame = PreviewAudioService.GetStatus().CurrentFrame;
        if (_loopEndFrame <= _loopStartFrame) _loopEndFrame = 0;
        PreviewAudioService.SetLoop(_loopStartFrame, _loopEndFrame);
        UpdateLoopState();
    }

    public void SetLoopB()
    {
        _loopEndFrame = PreviewAudioService.GetStatus().CurrentFrame;
        if (_loopEndFrame > _loopStartFrame)
            PreviewAudioService.SetLoop(_loopStartFrame, _loopEndFrame);
        UpdateLoopState();
    }

    public void SetLoop(double aSec, double bSec)
    {
        _loopStartFrame = (ulong)Math.Max(0, aSec * PreviewAudioService.DefaultSampleRate);
        _loopEndFrame = (ulong)Math.Max(0, bSec * PreviewAudioService.DefaultSampleRate);
        if (_loopEndFrame > _loopStartFrame)
            PreviewAudioService.SetLoop(_loopStartFrame, _loopEndFrame);
        UpdateLoopState();
    }

    public void ClearLoop()
    {
        _loopStartFrame = 0;
        _loopEndFrame = 0;
        PreviewAudioService.SetLoop(0, 0);
        UpdateLoopState();
    }

    private void UpdateLoopState()
    {
        double sr = PreviewAudioService.DefaultSampleRate;
        LoopStartSec = _loopStartFrame / sr;
        LoopEndSec = _loopEndFrame > _loopStartFrame ? _loopEndFrame / sr : 0;
        LoopText = _loopEndFrame > _loopStartFrame
            ? $"{FormatTime(LoopStartSec, false)}–{FormatTime(LoopEndSec, false)}"
            : _loopStartFrame > 0 ? $"A {FormatTime(LoopStartSec, false)}" : "";
    }

    // ───────────────────────────── Export ─────────────────────────────

    public async Task<bool> EnsureRenderedAsync()
    {
        var st = PreviewAudioService.GetStatus();
        if (!st.IsBufferUsable)
            await RenderAndLoadAsync(0.0, autoPlay: false);
        return PreviewAudioService.GetStatus().IsBufferUsable;
    }

    public async Task ExportWavAsync(string path)
    {
        if (IsExporting || !await EnsureRenderedAsync()) return;
        IsExporting = true;
        try
        {
            double exportGainDb = _hasLufsReport ? LufsGainDb : 0.0;
            bool hasGain = _hasLufsReport;
            if (_session.NormalizeLufs && IsSidPreview && _lufsTask is { } pending)
            {
                try
                {
                    var rep = await pending;
                    if (rep is not null)
                    {
                        exportGainDb = rep.GainDb;
                        hasGain = true;
                    }
                }
                catch (OperationCanceledException) { }
            }
            bool ok = _session.NormalizeLufs && IsSidPreview && hasGain && Math.Abs(exportGainDb) > 1e-4
                ? LoudnessNormalizer.ExportCurrentWavNormalized(path, exportGainDb)
                : PreviewAudioService.ExportWav(path);
            if (ok)
                _log.Append($"[WAV] Exported {(IsSidPreview ? "SID" : "MIDI")} preview{(_session.NormalizeLufs && IsSidPreview && hasGain ? $" (LUFS {(exportGainDb >= 0 ? "+" : "")}{exportGainDb.ToString("0.0", Loc.Instance.CurrentCulture)} dB)" : "")}: {path}");
            else
                _log.Append($"ERROR exporting WAV: {path}");
        }
        finally
        {
            IsExporting = false;
        }
    }

    public async Task<bool> ExportMp4Async(
        string path,
        VideoExportOptions? options = null,
        ViewModels.MainViewModel? stageVm = null,
        IProgress<(int Frame, int TotalFrames)>? progress = null,
        CancellationToken ct = default)
    {
        if (!await EnsureRenderedAsync()) return false;
        IsExporting = true;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var mp4Activity = _progress.Begin(
            Loc.Instance["Mp4StatusPreparing"],
            isIndeterminate: false,
            animateScope: false,
            showInTaskbar: true,
            priority: ActivityPriority.Foreground,
            onCancel: () => linkedCts.Cancel());
        try
        {
            var opts = options ?? new VideoExportOptions();
            int chipCount = IsSidPreview && PreviewAudioService.LastSidPreviewChipCount > 0
                ? Math.Max(_session.NumSids, PreviewAudioService.LastSidPreviewChipCount)
                : _session.NumSids;
            int vCount = IsSidPreview
                ? Math.Max(MonitorVoiceCount, chipCount * 3)
                : MonitorVoiceCount;
            var timeline = PreviewAudioService.LastPreviewTimeline.ToList();
            bool isSid = IsSidPreview;
            var muted = MutedChannelPositions.ToHashSet();

            var combinedProgress = new SyncProgress<(int Frame, int TotalFrames)>(p =>
            {
                double pct = p.TotalFrames > 0 ? Math.Clamp(p.Frame * 100.0 / p.TotalFrames, 0.0, 100.0) : 0.0;
                string status = Loc.Format("Mp4StatusProgress", p.Frame, p.TotalFrames, (int)Math.Round(pct));
                mp4Activity.Report(status, pct, isIndeterminate: false);
                progress?.Report(p);
            });

            await Task.Run(() => SidVideoExporter.ExportMp4(
                path, vCount, timeline, opts, stageVm, chipCount, isSid, muted, combinedProgress, linkedCts.Token), linkedCts.Token);

            mp4Activity.Report(Loc.Instance["Mp4StatusDone"], 100.0, isIndeterminate: false);
            string enc = opts.UseCudaNvenc && SidVideoExporter.IsNvencAvailable() ? "NVENC" : "x264";
            string modeLbl = opts.Mode == VideoExportMode.Stage ? "Stage" : "Visualizer";
            _log.Append($"[MP4] Exported {modeLbl} ({opts.Width}×{opts.Height} @ {opts.Fps} fps, {enc}): {path}");
            return true;
        }
        catch (OperationCanceledException)
        {
            _log.Append("[MP4] Export cancelled.");
            return false;
        }
        catch (Exception ex)
        {
            _log.Append($"ERROR exporting MP4: {ex.Message}");
            throw;
        }
        finally
        {
            IsExporting = false;
        }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    public async Task ExportStemsAsync(string outputDir)
    {
        if (!_session.HasActiveSong || IsExporting) return;
        IsExporting = true;
        try
        {
            var opts = _session.BuildPreviewOptions();
            var files = await Task.Run(() =>
                PreviewAudioService.ExportSidStems(opts, outputDir, msg => Dispatcher.UIThread.Post(() => _log.Append(msg))));
            _log.Append(Loc.Format("LogStemExportDone", files.Count, outputDir));
        }
        catch (Exception ex)
        {
            _log.Append($"ERROR exporting stems: {ex.Message}");
        }
        finally
        {
            IsExporting = false;
        }
    }

    public string SuggestedExportName(string ext)
    {
        string baseName = _session.LoadedSidFile is { } sid
            ? Path.GetFileNameWithoutExtension(sid.Path)
            : (_session.HasMidi ? Path.GetFileNameWithoutExtension(_session.InputPath) : "preview");
        return ext == "mp4" ? $"{baseName}_sid.mp4" : $"{baseName}{(IsSidPreview ? "_sid" : "_midi")}.{ext}";
    }

    // ───────────────────────────── Polling ─────────────────────────────

    private static double ResolveMetaDurationSec()
    {
        if (PreviewAudioService.LastTimelineMeta is { TotalSec: > 0 } meta)
            return meta.TotalSec;
        var timeline = PreviewAudioService.LastPreviewTimeline;
        double maxEnd = 0;
        for (int i = 0; i < timeline.Count; i++)
        {
            double end = timeline[i].EndSec;
            if (end > maxEnd)
                maxEnd = end;
        }
        return maxEnd;
    }

    private void SyncDurationFromPreviewMeta()
    {
        var st = PreviewAudioService.GetStatus();
        if (st.IsBufferUsable)
        {
            DurationSec = st.TotalSec;
            BufferedSec = st.BufferedSec;
            DurationText = FormatTime(st.TotalSec, true);
            return;
        }
        double metaSec = _session.HasActiveSong ? ResolveMetaDurationSec() : 0.0;
        DurationSec = metaSec;
        BufferedSec = 0;
        DurationText = metaSec > 0 ? FormatTime(metaSec, true) : "00:00.00";
    }

    private void Poll()
    {
        bool wasPlaying = IsPlaying;
        var st = PreviewAudioService.GetStatus();
        IsPlaying = st.IsPlaying;
        if (wasPlaying && !st.IsPlaying)
            FlushPendingLiveRecReRenderIfStopped();
        if (st.IsBufferUsable)
        {
            DurationSec = st.TotalSec;
            BufferedSec = st.BufferedSec;
            PositionSec = st.CurrentSec;
            TimeText = FormatTime(st.CurrentSec, true);
            DurationText = FormatTime(st.TotalSec, true);
        }
        else
        {
            double metaSec = _session.HasActiveSong ? ResolveMetaDurationSec() : 0.0;
            DurationSec = metaSec;
            BufferedSec = 0;
            PositionSec = 0;
            TimeText = "00:00.00";
            DurationText = metaSec > 0 ? FormatTime(metaSec, true) : "00:00.00";
        }
        if (!st.IsPlaying && PlayingTrackIndex.HasValue)
            PlayingTrackIndex = null;
        Tick?.Invoke();
    }

    public static string FormatTime(double sec, bool withHundredths)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, sec));
        return withHundredths
            ? $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}"
            : $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}";
    }
}
