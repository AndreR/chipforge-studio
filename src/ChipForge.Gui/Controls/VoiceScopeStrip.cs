using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using ChipForge.Core;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Multi-voice oscilloscope dock: per-voice reconstructed waveforms grouped per SID chip
/// (or T1..Tn tracks in MIDI mode), a real MASTER scope, a compact piano roll and a spectrum.
/// Call <see cref="Update"/> ~30×/s. Traces are drawn with direct Skia (phosphor glow).
/// </summary>
public partial class VoiceScopeStrip : WidgetBase
{
    /// <summary>Default trace palette (matches Trace1..Trace9 tokens).</summary>
    public static readonly IReadOnlyList<Color> DefaultTraceColors =
    [
        Color.Parse("#3DD6C6"), Color.Parse("#FF7A90"), Color.Parse("#B6E35A"),
        Color.Parse("#8F8CFF"), Color.Parse("#FFB25B"), Color.Parse("#5CC8FF"),
        Color.Parse("#F07CE8"), Color.Parse("#7BE0A0"), Color.Parse("#FFD866"),
    ];

    private const int SampleCount = 128;
    private const double RollWindowSec = 4.0, RollPlayheadFrac = 0.30, ReleaseSec = 0.15;

    /// <summary>Per-voice trace colors (index = voice); null = <see cref="DefaultTraceColors"/>.</summary>
    [GeneratedStyledProperty]
    public partial IReadOnlyList<Color>? TraceColors { get; set; }

    /// <summary>Strip background (ScopeBgColor).</summary>
    public static readonly StyledProperty<Color> ScopeBackgroundProperty =
        AvaloniaProperty.Register<VoiceScopeStrip, Color>(nameof(ScopeBackground), Color.Parse("#0A0C10"));

    /// <inheritdoc cref="ScopeBackgroundProperty"/>
    public Color ScopeBackground
    {
        get => GetValue(ScopeBackgroundProperty);
        set => SetValue(ScopeBackgroundProperty, value);
    }

    /// <summary>Grid line color (ScopeGridColor).</summary>
    public static readonly StyledProperty<Color> GridColorProperty =
        AvaloniaProperty.Register<VoiceScopeStrip, Color>(nameof(GridColor), Color.Parse("#1A1F28"));

    /// <inheritdoc cref="GridColorProperty"/>
    public Color GridColor
    {
        get => GetValue(GridColorProperty);
        set => SetValue(GridColorProperty, value);
    }

    /// <summary>Cell frame / centre line color (ScopeLineColor).</summary>
    public static readonly StyledProperty<Color> FrameColorProperty =
        AvaloniaProperty.Register<VoiceScopeStrip, Color>(nameof(FrameColor), Color.Parse("#262D38"));

    /// <inheritdoc cref="FrameColorProperty"/>
    public Color FrameColor
    {
        get => GetValue(FrameColorProperty);
        set => SetValue(FrameColorProperty, value);
    }

    /// <summary>MASTER trace color (LcdTextColor).</summary>
    public static readonly StyledProperty<Color> MasterColorProperty =
        AvaloniaProperty.Register<VoiceScopeStrip, Color>(nameof(MasterColor), Color.Parse("#FFB257"));

    /// <inheritdoc cref="MasterColorProperty"/>
    public Color MasterColor
    {
        get => GetValue(MasterColorProperty);
        set => SetValue(MasterColorProperty, value);
    }

    /// <summary>Playhead / highlight color (AccentColor).</summary>
    public static readonly StyledProperty<Color> PlayheadColorProperty =
        AvaloniaProperty.Register<VoiceScopeStrip, Color>(nameof(PlayheadColor), Color.Parse("#FF9F2E"));

    /// <inheritdoc cref="PlayheadColorProperty"/>
    public Color PlayheadColor
    {
        get => GetValue(PlayheadColorProperty);
        set => SetValue(PlayheadColorProperty, value);
    }

    /// <summary>Brush for the "M" muted badge (MuteBrush).</summary>
    [GeneratedStyledProperty]
    public partial IBrush? MuteBrush { get; set; }

    /// <summary>Show the piano roll (when width permits).</summary>
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool ShowRoll { get; set; }

    /// <summary>Show the spectrum (when width permits).</summary>
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool ShowSpectrum { get; set; }

    /// <summary>When true on multi-SID, annotate chip headers with VICE stereo routing (L/R/C).</summary>
    [GeneratedStyledProperty(DefaultValue = false)]
    public partial bool ViceStereo { get; set; }

    /// <summary>When true, animate the spectrum bars in classic car-radio equalizer style while prewarming/rendering.</summary>
    [GeneratedStyledProperty(DefaultValue = false)]
    public partial bool IsBusy { get; set; }

    /// <summary>When true, audio playback is actively advancing (keeps live FFT instead of busy scanner).</summary>
    [GeneratedStyledProperty(DefaultValue = false)]
    public partial bool IsLivePlaying { get; set; }

    /// <summary>When true in StageMode, show a post-filter Master Bus oscilloscope row per SID chip.</summary>
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool ShowChipBus { get; set; }

    /// <summary>When true in StageMode, hide the compact chip headers (e.g. when external VFD tubes are shown).</summary>
    [GeneratedStyledProperty(DefaultValue = false)]
    public partial bool HideGroupHeaders { get; set; }

    /// <summary>When true in StageMode, render integrated VFD headers and segmented VFD spectrum.</summary>
    [GeneratedStyledProperty(DefaultValue = false)]
    public partial bool VfdMode { get; set; }

    /// <summary>When true in 3-SID mode, swaps visual columns of SID 2 and SID 3 so Center sits in the middle.</summary>
    [GeneratedStyledProperty(DefaultValue = false)]
    public partial bool SwapSid23 { get; set; }

    private static readonly Color ChipBusColor = Color.Parse("#56E0FF");

    private const int RingSlots = 8;
    private const int MaxVoices = 9;
    private const int MaxChips = 3;
    private const int SpectrumBinCount = 32;

    private double _busyPhase;
    private long _lastBusyTick = System.Diagnostics.Stopwatch.GetTimestamp();
    private int _ringSlot;
    private int _lastUpdateSlot;
    private int _renderRingSlot;
    private readonly float[][] _masterRing = CreateRing2D(RingSlots, SampleCount);
    private readonly float[][] _binsRing = CreateRing2D(RingSlots, SpectrumBinCount);
    private readonly float[][] _peaksRing = CreateRing2D(RingSlots, SpectrumBinCount);
    private readonly float[][][] _voiceRing = CreateRing3D(RingSlots, MaxVoices, SampleCount);
    private readonly float[][][] _chipRing = CreateRing3D(RingSlots, MaxChips, SampleCount);
    private readonly List<WeakReference<ScopeFrame>>[] _updateSlotOwners = CreateOwnerLists(RingSlots);
    private readonly List<WeakReference<ScopeFrame>>[] _renderSlotOwners = CreateOwnerLists(RingSlots);
    private float[][] _activeChipScopes;
    private readonly bool[] _hasChipScopes = new bool[MaxChips];
    private readonly PreviewNoteEvent?[] _bestScratch = new PreviewNoteEvent?[MaxVoices];
    private readonly bool[] _usedRealScopeScratch = new bool[MaxVoices];
    private readonly byte[] _chipFilterVoiceMasksScratch = new byte[MaxChips];
    private readonly VfdAnnunciator[][][] _vfdAnnunciatorRing = CreateAnnunciatorRing(RingSlots, MaxVoices, 10);
    private static readonly VfdAnnunciator[] ChipBusPostFltOn = [new("POST-FLT", true, VfdDisplayControl.VfdAmber)];
    private static readonly VfdAnnunciator[] ChipBusPostFltOff = [new("POST-FLT", false, VfdDisplayControl.VfdAmber)];
    private static readonly ChipFilterState OffFilterState = new("OFF", 0, 0, 0, false);
    private StageChipTelemetry[] _lastChipTelemetry = [];
    private int _hoveredChipIdx = -1;
    private readonly string?[] _stagePatTags = new string?[9];

    /// <summary>When true, renders a full-screen adaptive 1×3 / 2×3 / 3×3 oscilloscope stage layout.</summary>
    [GeneratedStyledProperty(DefaultValue = false)]
    public partial bool StageMode { get; set; }

    /// <summary>When true in StageMode, enables enhanced CRT phosphor bloom and subtle scanlines.</summary>
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool StageGlow { get; set; }

    private static readonly IImmutableSolidColorBrush FallbackMute = new ImmutableSolidColorBrush(Color.Parse("#E8C547"));
    private static readonly IImmutableSolidColorBrush OnBadge = new ImmutableSolidColorBrush(Color.Parse("#14100A"));
    private static readonly IImmutableSolidColorBrush ModulatorBadgeBg = new ImmutableSolidColorBrush(Color.FromArgb(36, 255, 178, 87));
    private static readonly IImmutableSolidColorBrush ModulatorBadgeFg = new ImmutableSolidColorBrush(Color.Parse("#FFB257"));

    // state from Update()
    private double _t;
    private int _voices = 3, _chips = 1;
    private bool _sid = true;
    private IReadOnlyList<PreviewNoteEvent> _timeline = [];
    private IReadOnlySet<int>? _muted;
    private VoiceState[] _voiceStates = [];
    private float[] _master;
    private float[] _bins;
    private readonly float[] _scopeBuf = new float[SampleCount];
    private readonly float[] _binBuf = new float[SpectrumBinCount];
    private readonly float[] _smooth = new float[SpectrumBinCount];
    private readonly float[] _specPeakHold = new float[SpectrumBinCount];
    private float[] _specPeaks;
    private IReadOnlyList<PreviewNoteEvent>? _rangeFor;
    private int _rangeCount, _pitchLo = 36, _pitchHi = 84;
    private bool _timelineSorted;
    private double _maxEventDurationSec;
    private float _masterRms, _masterPeakHold;
    private byte[] _latchedModFlags = [];
    private PreviewTrackerSnapshot? _stageSnapshot;
    private PreviewTrackerSnapshot? _cachedStageFilterSnap;
    private int _cachedStageFilterRow = -1;
    private readonly ChipFilterState[] _cachedStageFilterStates = new ChipFilterState[MaxChips];
    private readonly (byte Vol, bool HasExplicitCmd)[] _cachedStageMasterVols = new (byte, bool)[MaxChips];
    private readonly bool[] _cachedStageFilterValid = new bool[MaxChips];
    private string _stageSid2Address = "$D420";
    private static readonly Avalonia.Input.Cursor HandCursor = new(Avalonia.Input.StandardCursorType.Hand);
    private static readonly Avalonia.Input.Cursor SizeWeCursor = new(Avalonia.Input.StandardCursorType.SizeWestEast);
    private readonly List<(Rect Frame, double HeaderBottom, int VoiceIdx)> _stageVoiceHitBoxes = [];
    private Rect _lastRollRect;
    private bool _isScrubbingRoll;
    private double _rollDragStartX;
    private double _rollDragStartSec;

    /// <summary>Total media duration in seconds used to clamp Piano Roll scrubbing.</summary>
    public double DurationSec { get; set; }

    public event Action<int>? VoiceMuteToggled;
    public event Action<int>? VoiceSoloToggled;
    public event Action<double>? SeekRequested;
    private bool _stageNoMasterVol;

    /// <summary>Live smoothed Master Peak (0..1) for external dB/clip telemetry.</summary>
    public float MasterPeakLevel => _masterPeakHold;

    /// <summary>Count of currently sounding (unmuted) voices in the last frame.</summary>
    public int ActiveVoiceCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _voiceStates.Length; i++)
                if (_voiceStates[i].Sounding && !_voiceStates[i].Muted) count++;
            return count;
        }
    }

    /// <summary>Returns the current voice note label (e.g. "F-5" or "---") for external VFD telemetry.</summary>
    public string GetVoiceNote(int voiceIdx) =>
        voiceIdx >= 0 && voiceIdx < _voiceStates.Length && !string.IsNullOrWhiteSpace(_voiceStates[voiceIdx].Note)
            ? _voiceStates[voiceIdx].Note
            : "---";

    /// <summary>Returns whether a voice is currently sounding and unmuted.</summary>
    public bool IsVoiceActive(int voiceIdx) =>
        voiceIdx >= 0 && voiceIdx < _voiceStates.Length && _voiceStates[voiceIdx].Sounding && !_voiceStates[voiceIdx].Muted;

    /// <summary>Returns the live RMS level (0..1) of the specified chip's post-filter bus.</summary>
    public float GetChipBusLevel(int chipIdx)
    {
        if (chipIdx < 0 || chipIdx >= MaxChips || !_hasChipScopes[chipIdx]) return 0f;
        var cs = _activeChipScopes[chipIdx];
        float sumSq = 0f;
        for (int k = 0; k < cs.Length; k++) sumSq += cs[k] * cs[k];
        return cs.Length > 0 ? MathF.Sqrt(sumSq / cs.Length) : 0f;
    }

    private static float[][] CreateRing2D(int d0, int d1)
    {
        var arr = new float[d0][];
        for (int i = 0; i < d0; i++)
            arr[i] = new float[d1];
        return arr;
    }

    private static float[][][] CreateRing3D(int d0, int d1, int d2)
    {
        var arr = new float[d0][][];
        for (int i = 0; i < d0; i++)
            arr[i] = CreateRing2D(d1, d2);
        return arr;
    }

    private static VfdAnnunciator[][][] CreateAnnunciatorRing(int d0, int d1, int len)
    {
        var arr = new VfdAnnunciator[d0][][];
        for (int i = 0; i < d0; i++)
        {
            arr[i] = new VfdAnnunciator[d1][];
            for (int j = 0; j < d1; j++)
                arr[i][j] = new VfdAnnunciator[len];
        }
        return arr;
    }

    private static List<WeakReference<ScopeFrame>>[] CreateOwnerLists(int count)
    {
        var arr = new List<WeakReference<ScopeFrame>>[count];
        for (int i = 0; i < count; i++)
            arr[i] = [];
        return arr;
    }

    private static bool IsSlotInUse(List<WeakReference<ScopeFrame>>[] owners, int slot)
    {
        var list = owners[slot];
        bool inUse = false;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].TryGetTarget(out _))
                inUse = true;
            else
                list.RemoveAt(i);
        }
        return inUse;
    }

    private static int AcquireFreeSlot(List<WeakReference<ScopeFrame>>[] owners, ref int cursor)
    {
        for (int offset = 1; offset <= RingSlots; offset++)
        {
            int candidate = (cursor + offset) % RingSlots;
            if (!IsSlotInUse(owners, candidate))
            {
                cursor = candidate;
                return candidate;
            }
        }
        return -1;
    }

    private static void TrackSlotOwner(List<WeakReference<ScopeFrame>>[] owners, int slot, ScopeFrame frame)
    {
        var list = owners[slot];
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!list[i].TryGetTarget(out _))
                list.RemoveAt(i);
        }
        list.Add(new WeakReference<ScopeFrame>(frame));
    }

    /// <summary>Provides optional tracker snapshot + chip addressing for rich StageMode chip headers.</summary>
    public void UpdateStageTelemetry(PreviewTrackerSnapshot? snapshot, string? sid2Address, bool noMasterVol)
    {
        _stageSnapshot = snapshot;
        _stageSid2Address = FormatSidAddress(sid2Address, "$D420");
        _stageNoMasterVol = noMasterVol;
    }

    internal static string FormatSidAddress(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Trim().ToUpperInvariant();
        if (s.StartsWith("0X", StringComparison.Ordinal)) s = "$" + s[2..];
        else if (!s.StartsWith('$')) s = "$" + s;
        return s;
    }

    private readonly record struct VoiceState(
        float[]? Samples,
        string Note,
        string Wave,
        float Led,
        bool Muted,
        bool Sounding,
        int ModTargetVoice = -1,
        byte ModFlags = 0,
        byte WaveMask = 0,
        int InstId = 0,
        string InstName = "",
        bool ModulatorIsAudible = false);

    static VoiceScopeStrip()
    {
        FontSizeProperty.OverrideDefaultValue<VoiceScopeStrip>(9.5);
        ClipToBoundsProperty.OverrideDefaultValue<VoiceScopeStrip>(true);
        AffectsRender<VoiceScopeStrip>(TraceColorsProperty, ScopeBackgroundProperty, GridColorProperty, FrameColorProperty,
            MasterColorProperty, PlayheadColorProperty, MuteBrushProperty, ShowRollProperty, ShowSpectrumProperty,
            ViceStereoProperty, StageModeProperty, StageGlowProperty, ShowChipBusProperty, HideGroupHeadersProperty, VfdModeProperty, SwapSid23Property);
    }

    public VoiceScopeStrip()
    {
        _master = _masterRing[0];
        _bins = _binsRing[0];
        _specPeaks = _peaksRing[0];
        _activeChipScopes = _chipRing[0];
        PointerMoved += OnStripPointerMoved;
        PointerPressed += OnStripPointerPressed;
        PointerReleased += OnStripPointerReleased;
        PointerCaptureLost += (_, _) => FinishRollScrub(null);
        PointerExited += (_, _) =>
        {
            _hoveredChipIdx = -1;
            ToolTip.SetTip(this, null);
            if (!_isScrubbingRoll && Cursor != Avalonia.Input.Cursor.Default)
                Cursor = Avalonia.Input.Cursor.Default;
        };
    }

    private void FinishRollScrub(Avalonia.Input.IPointer? pointer)
    {
        if (!_isScrubbingRoll) return;
        _isScrubbingRoll = false;
        pointer?.Capture(null);
        if (Cursor != Avalonia.Input.Cursor.Default)
            Cursor = Avalonia.Input.Cursor.Default;
    }

    private void OnStripPointerReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        if (!_isScrubbingRoll || e.InitialPressMouseButton != Avalonia.Input.MouseButton.Left) return;
        FinishRollScrub(e.Pointer);
        e.Handled = true;
    }

    private void OnStripPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        var pt = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        if (!_isScrubbingRoll && props.PointerUpdateKind == Avalonia.Input.PointerUpdateKind.LeftButtonPressed
            && SeekRequested is not null && double.IsFinite(DurationSec) && DurationSec > 0
            && _lastRollRect.Width > 1 && _lastRollRect.Contains(pt))
        {
            _isScrubbingRoll = true;
            _rollDragStartX = pt.X;
            _rollDragStartSec = _t;
            e.Pointer.Capture(this);
            if (Cursor != SizeWeCursor)
                Cursor = SizeWeCursor;
            e.Handled = true;
            return;
        }

        if (!StageMode || _stageVoiceHitBoxes.Count == 0)
            return;

        foreach (var (frame, headerBottom, voiceIdx) in _stageVoiceHitBoxes)
        {
            if (!frame.Contains(pt)) continue;

            if (props.IsRightButtonPressed || (props.IsLeftButtonPressed && e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control)))
            {
                VoiceSoloToggled?.Invoke(voiceIdx);
                e.Handled = true;
                return;
            }
            if (props.IsLeftButtonPressed && pt.Y <= headerBottom)
            {
                VoiceMuteToggled?.Invoke(voiceIdx);
                e.Handled = true;
                return;
            }
            break;
        }
    }

    private void OnStripPointerMoved(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        var pt = e.GetPosition(this);
        if (_isScrubbingRoll)
        {
            if (!double.IsFinite(DurationSec) || DurationSec <= 0)
            {
                FinishRollScrub(e.Pointer);
                e.Handled = true;
                return;
            }
            if (_lastRollRect.Width > 1)
            {
                double dx = pt.X - _rollDragStartX;
                double targetSec = _rollDragStartSec - dx / _lastRollRect.Width * RollWindowSec;
                targetSec = Math.Clamp(targetSec, 0.0, DurationSec);
                if (Math.Abs(targetSec - _t) > 1e-4)
                {
                    _t = targetSec;
                    SeekRequested?.Invoke(targetSec);
                    InvalidateVisual();
                }
            }
            e.Handled = true;
            return;
        }

        if (SeekRequested is not null && double.IsFinite(DurationSec) && DurationSec > 0
            && _lastRollRect.Width > 1 && _lastRollRect.Contains(pt))
        {
            if (_hoveredChipIdx >= 0)
            {
                _hoveredChipIdx = -1;
                ToolTip.SetTip(this, null);
            }
            if (Cursor != SizeWeCursor)
                Cursor = SizeWeCursor;
            return;
        }

        if (!StageMode)
        {
            if (_hoveredChipIdx >= 0)
            {
                _hoveredChipIdx = -1;
                ToolTip.SetTip(this, null);
            }
            if (Cursor != Avalonia.Input.Cursor.Default)
                Cursor = Avalonia.Input.Cursor.Default;
            return;
        }

        bool overVoiceHeader = false;
        for (int i = 0; i < _stageVoiceHitBoxes.Count; i++)
        {
            var (frame, headerBottom, _) = _stageVoiceHitBoxes[i];
            if (frame.Contains(pt) && pt.Y <= headerBottom)
            {
                overVoiceHeader = true;
                break;
            }
        }
        var desiredCursor = overVoiceHeader ? HandCursor : Avalonia.Input.Cursor.Default;
        if (Cursor != desiredCursor)
            Cursor = desiredCursor;

        if (_lastChipTelemetry.Length == 0)
        {
            if (_hoveredChipIdx >= 0)
            {
                _hoveredChipIdx = -1;
                ToolTip.SetTip(this, null);
            }
            return;
        }
        int hit = -1;
        for (int i = 0; i < _lastChipTelemetry.Length; i++)
        {
            if (_lastChipTelemetry[i].Rect.Contains(pt))
            {
                hit = i;
                break;
            }
        }
        if (hit >= 0)
        {
            var ch = _lastChipTelemetry[hit];
            string conflict = ch.FilterConflict ? Loc.Instance["StageVfdConflict"] : "";
            string tip = Loc.Format("StageVfdTipFmt", ch.ChipTitle, ch.FilterMode, ch.Cutoff, ch.Resonance, conflict);
            ToolTip.SetTip(this, tip);
            _hoveredChipIdx = hit;
        }
        else if (_hoveredChipIdx >= 0)
        {
            _hoveredChipIdx = -1;
            ToolTip.SetTip(this, null);
        }
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) => new(600, 120);

    private Color TraceColor(int v)
    {
        var p = TraceColors is { Count: > 0 } tc ? tc : DefaultTraceColors;
        return p[Math.Abs(v) % p.Count];
    }

    /// <summary>
    /// Feeds a new frame. Pulls the mixed master scope/spectrum from <see cref="PreviewAudioService"/>
    /// and reconstructs per-voice waveforms from the note timeline.
    /// </summary>
    public void Update(double currentSec, int voiceCount, int chipCount, IReadOnlyList<PreviewNoteEvent> timeline,
        bool isSidMode, IReadOnlySet<int>? mutedVoices, ulong? offlineFramePos = null, double? fixedDeltaSec = null)
    {
        int slot = AcquireFreeSlot(_updateSlotOwners, ref _ringSlot);
        _lastUpdateSlot = slot;

        _t = currentSec;
        _sid = isSidMode;
        _chips = Math.Max(1, chipCount);
        _voices = isSidMode
            ? Math.Clamp(Math.Max(voiceCount, _chips * 3), 1, MaxVoices)
            : Math.Clamp(voiceCount, 1, MaxVoices);
        _timeline = timeline ?? [];
        _muted = mutedVoices;
        EnsureTimelineIndexed();

        // Master scope + spectrum (fence-tracked ring slot → safe snapshot for render thread)
        if (offlineFramePos is { } fpMaster)
            PreviewAudioService.GetScopeAndSpectrumAt(fpMaster, _scopeBuf, _binBuf);
        else
            PreviewAudioService.GetScopeAndSpectrum(_scopeBuf, _binBuf);
        if (IsBusy)
        {
            float maxLive = 0f;
            if (IsLivePlaying)
            {
                for (int i = 0; i < _binBuf.Length; i++)
                    if (_binBuf[i] > maxLive) maxLive = _binBuf[i];
            }
            if (!IsLivePlaying || maxLive < 0.02f)
            {
                long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
                double dtSec = Math.Clamp(System.Diagnostics.Stopwatch.GetElapsedTime(_lastBusyTick, nowTs).TotalSeconds, 0.004, 0.08);
                _lastBusyTick = nowTs;
                _busyPhase += dtSec * 4.2;
                int nBins = _binBuf.Length;
                // Classic car-radio bouncing equalizer scanner across the spectrum bands
                double center = (Math.Sin(_busyPhase) * 0.5 + 0.5) * (nBins - 1);
                double secondary = (Math.Sin(_busyPhase * 1.7 + 1.8) * 0.5 + 0.5) * (nBins - 1);
                for (int i = 0; i < nBins; i++)
                {
                    double d1 = Math.Abs(i - center);
                    double d2 = Math.Abs(i - secondary);
                    float v1 = MathF.Exp(-(float)(d1 * d1) / 7.5f) * 0.85f;
                    float v2 = MathF.Exp(-(float)(d2 * d2) / 14.0f) * 0.45f;
                    float baseWave = 0.10f + 0.08f * MathF.Sin((float)_busyPhase * 2.3f + i * 0.45f);
                    _binBuf[i] = Math.Clamp(MathF.Max(v1, v2) + baseWave, 0f, 1f);
                }
            }
        }
        else
        {
            _lastBusyTick = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        var master = slot >= 0 ? _masterRing[slot] : new float[SampleCount];
        Array.Copy(_scopeBuf, master, master.Length);
        var bins = slot >= 0 ? _binsRing[slot] : new float[SpectrumBinCount];
        var peaks = slot >= 0 ? _peaksRing[slot] : new float[SpectrumBinCount];
        float decayScale = fixedDeltaSec is { } fixedDt ? Math.Clamp((float)(fixedDt * 60.0), 0.2f, 3.0f) : 1f;
        for (int i = 0; i < _smooth.Length; i++)
        {
            _smooth[i] = _smooth[i] * 0.55f + _binBuf[i] * 0.45f;
            bins[i] = _smooth[i];
            _specPeakHold[i] = _smooth[i] >= _specPeakHold[i]
                ? _smooth[i]
                : MathF.Max(0f, _specPeakHold[i] - 0.014f * decayScale);
            peaks[i] = _specPeakHold[i];
        }
        _master = master;
        _bins = bins;
        _specPeaks = peaks;

        // Compute Master RMS + decaying Peak-Hold for studio VU meter
        double sumSq = 0;
        float masterPeak = 0;
        for (int i = 0; i < master.Length; i++)
        {
            float a = MathF.Abs(master[i]);
            if (a > masterPeak) masterPeak = a;
            sumSq += master[i] * master[i];
        }
        float rms = master.Length > 0 ? MathF.Sqrt((float)(sumSq / master.Length)) : 0f;
        float truePeak = Math.Clamp(masterPeak, 0f, 1f);
        float trueRms = Math.Clamp(rms, 0f, 1f);
        _masterRms = _masterRms * 0.55f + trueRms * 0.45f;
        _masterPeakHold = truePeak >= _masterPeakHold ? truePeak : MathF.Max(0f, _masterPeakHold - 0.022f * decayScale);

        bool needChipBus = StageMode && _sid && ShowChipBus;
        var chipSlot = slot >= 0
            ? _chipRing[slot]
            : (needChipBus ? CreateRing2D(MaxChips, SampleCount) : []);
        if (needChipBus)
        {
            int chipLim = Math.Min(MaxChips, _chips);
            for (int c = 0; c < chipLim; c++)
                _hasChipScopes[c] = offlineFramePos is { } fpChip
                    ? PreviewAudioService.TryGetChipScopeAt(c, fpChip, chipSlot[c])
                    : PreviewAudioService.TryGetChipScope(c, chipSlot[c]);
            for (int c = chipLim; c < MaxChips; c++)
                _hasChipScopes[c] = false;
        }
        else
        {
            Array.Clear(_hasChipScopes);
        }
        _activeChipScopes = chipSlot;

        // Active/releasing note per voice (latest start wins)
        var best = _bestScratch;
        Array.Clear(best, 0, _voices);
        if (_timelineSorted)
        {
            double startBound = currentSec - ReleaseSec - _maxEventDurationSec - 1e-6;
            for (int i = LowerBoundTimeline(startBound); i < _timeline.Count; i++)
            {
                var ev = _timeline[i];
                if (ev.StartSec > currentSec) break;
                if (ev.VoiceIdx < 0 || ev.VoiceIdx >= _voices) continue;
                if (currentSec > ev.EndSec + ReleaseSec) continue;
                var cur = best[ev.VoiceIdx];
                if (cur is null || ev.StartSec > cur.StartSec) best[ev.VoiceIdx] = ev;
            }
        }
        else
        {
            for (int i = 0; i < _timeline.Count; i++)
            {
                var ev = _timeline[i];
                if (ev.VoiceIdx < 0 || ev.VoiceIdx >= _voices) continue;
                if (ev.StartSec > currentSec || currentSec > ev.EndSec + ReleaseSec) continue;
                var cur = best[ev.VoiceIdx];
                if (cur is null || ev.StartSec > cur.StartSec) best[ev.VoiceIdx] = ev;
            }
        }

        uint frameSeed = (uint)(currentSec * 30);
        var states = new VoiceState[_voices];
        var usedRealScope = _usedRealScopeScratch;
        Array.Clear(usedRealScope, 0, _voices);
        var voiceSlot = slot >= 0 ? _voiceRing[slot] : CreateRing2D(_voices, SampleCount);
        bool canTapLiveAudio = false;
        if (offlineFramePos.HasValue)
        {
            canTapLiveAudio = isSidMode;
        }
        else if (isSidMode)
        {
            try
            {
                var st = PreviewAudioService.GetStatus();
                canTapLiveAudio = st.IsPlaying || (st.IsBufferUsable && st.CurrentFrame > 0 && st.CurrentFrame < st.TotalFrames);
            }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }
        }
        bool anyRealAudio = false;
        if (_latchedModFlags.Length != _voices)
            _latchedModFlags = new byte[_voices];
        for (int v = 0; v < _voices; v++)
        {
            bool muted = _muted?.Contains(v) == true;
            var ev = best[v];
            if (canTapLiveAudio)
            {
                var realSamples = voiceSlot[v];
                bool gotVoice = offlineFramePos is { } fpVoice
                    ? PreviewAudioService.TryGetVoiceScopeAt(v, fpVoice, realSamples)
                    : PreviewAudioService.TryGetVoiceScope(v, realSamples);
                if (gotVoice)
                {
                    usedRealScope[v] = true;
                    float peak = 0f;
                    for (int i = 0; i < realSamples.Length; i++)
                    {
                        float a = MathF.Abs(realSamples[i]);
                        if (a > peak) peak = a;
                    }
                    bool hasAudio = peak > 0.008f;
                    if (hasAudio) anyRealAudio = true;
                    bool sounding = ev is not null && currentSec <= ev.EndSec;
                    bool hasLiveCtrl = offlineFramePos is { } fpCtrl
                        ? PreviewAudioService.TryGetVoiceCtrlAt(v, fpCtrl, out byte liveCtrl)
                        : PreviewAudioService.TryGetVoiceCtrl(v, out liveCtrl);
                    byte effWaveMask = hasLiveCtrl && (hasAudio || sounding)
                        ? (byte)(liveCtrl & 0xFE)
                        : (ev?.WaveMask ?? 0);
                    if (!hasAudio && ev is null)
                    {
                        states[v] = new VoiceState(null, "---", "", 0, muted, false);
                    }
                    else
                    {
                        bool inaudibleMod = ev is { IsInaudibleModulator: true };
                        bool realSounding = !inaudibleMod && (sounding || hasAudio);
                        string noteLbl = ev is not null ? FormatTrackerNote(ev.Pitch) : "---";
                        string tag = ev is not null ? FormatSidInstTag(ev) : "SID";
                        float led = inaudibleMod ? (hasAudio ? 0.28f : 0f) : Math.Clamp(peak * 1.4f, 0f, 1f);
                        states[v] = new VoiceState(hasAudio ? realSamples : null, noteLbl, tag, led, muted, realSounding,
                            WaveMask: effWaveMask, InstId: ev?.SidInstId ?? 0, InstName: (ev?.SidInstName ?? "").Trim());
                    }
                    continue;
                }
            }

            if (ev is null)
            {
                states[v] = new VoiceState(null, "---", "", 0, muted, false);
                continue;
            }
            double dt = currentSec - ev.StartSec;
            double amp = Math.Min(1, dt / 0.010) * (1 - 0.25 * Math.Min(1, dt / 0.25));
            bool isSounding = currentSec <= ev.EndSec;
            if (!isSounding) amp *= Math.Max(0, 1 - (currentSec - ev.EndSec) / ReleaseSec);
            double cycles = Math.Clamp(1 + (ev.Pitch - 36) * 7.0 / 48.0, 1, 8);
            var samples = voiceSlot[v];
            string wtag;
            if (isSidMode)
            {
                byte rawModFlags = (byte)(ev.WaveMask & 0x06);
                byte modFlagsEff = (byte)((rawModFlags & 0x02) | ((ev.WaveMask & 0x30) == 0x10 ? (rawModFlags & 0x04) : 0));
                int chipBase = (v / 3) * 3;
                int modV = chipBase + ((v % 3) + 2) % 3;
                double modCycles = modV < _voices && best[modV] is { } modEv
                    ? Math.Clamp(1 + (modEv.Pitch - 36) * 7.0 / 48.0, 1, 8)
                    : cycles * 1.498;
                Synthesize(samples, ev.WaveMask, cycles, amp, frameSeed * 2654435761u ^ (uint)(v * 40503), modFlagsEff, modCycles);
                wtag = FormatSidInstTag(ev);
            }
            else
            {
                bool isDrum = (ev.WaveMask & 0x80) != 0;
                SynthesizeMidi(samples, ev.Prog, isDrum, cycles, amp, frameSeed * 2654435761u ^ (uint)(v * 40503));
                wtag = isDrum ? "DRM" : $"GM{ev.Prog:D2}";
            }
            states[v] = new VoiceState(
                samples,
                FormatTrackerNote(ev.Pitch),
                wtag,
                ev.IsInaudibleModulator ? 0.28f : (float)amp,
                muted,
                !ev.IsInaudibleModulator && isSounding,
                WaveMask: ev.WaveMask,
                InstId: ev.SidInstId,
                InstName: (ev.SidInstName ?? "").Trim());
        }

        // Annotate SID Ring-Mod / Hard-Sync modulator voices (V3->V1, V1->V2, V2->V3)
        // whether silent/muted (rendering oscillator tap + inaudible badge) or concurrently audible.
        if (isSidMode)
        {
            bool anyRealScopeUsed = false;
            for (int v = 0; v < _voices; v++)
                if (usedRealScope[v]) { anyRealScopeUsed = true; break; }

            if (anyRealScopeUsed && !anyRealAudio)
            {
                Array.Clear(_latchedModFlags);
            }
            else
            {
                for (int v = 0; v < _voices; v++)
                {
                    var ev = best[v];
                    int chipBase = (v / 3) * 3;
                    int modV = chipBase + ((v % 3) + 2) % 3;
                    if (modV >= _voices) continue;

                    bool vActive = states[v].Sounding || states[v].Samples is not null;
                    bool modStillHasSignal = best[modV] is null && states[modV].Samples is not null;

                    byte carrierWm = states[v].WaveMask != 0 ? states[v].WaveMask : (ev?.WaveMask ?? 0);
                    byte rawModFlags = carrierWm != 0
                        ? (byte)((carrierWm & 0x02) | ((carrierWm & 0x30) == 0x10 ? (carrierWm & 0x04) : 0))
                        : _latchedModFlags[v];
                    if (rawModFlags == 0 || (!vActive && ev is null && !modStillHasSignal))
                    {
                        _latchedModFlags[v] = 0;
                        continue;
                    }
                    _latchedModFlags[v] = rawModFlags;

                    string modKind = rawModFlags switch
                    {
                        0x06 => "RM+S",
                        0x04 => "RM",
                        _ => "SYNC",
                    };
                    string roleBadge = $"{modKind}→V{(v % 3) + 1}";

                    bool evInaudibleMod = best[modV]?.IsInaudibleModulator == true;
                    bool modIsAudible = !evInaudibleMod && (best[modV] is not null || states[modV].Sounding);
                    if (modIsAudible)
                    {
                        var curMod = states[modV];
                        string updatedWave = string.IsNullOrEmpty(curMod.Wave) ? roleBadge : $"{curMod.Wave} · {roleBadge}";
                        states[modV] = curMod with
                        {
                            Wave = updatedWave,
                            ModTargetVoice = v,
                            ModFlags = rawModFlags,
                            ModulatorIsAudible = true,
                        };
                        continue;
                    }

                    var modEv = best[modV];
                    float[]? modSamples = (usedRealScope[modV] || modEv is not null) ? states[modV].Samples : null;
                    if (modSamples is null)
                    {
                        int refPitch = modEv?.Pitch ?? ev?.Pitch ?? 60;
                        byte refWave = (modEv?.WaveMask ?? 0) != 0 ? modEv!.WaveMask : (byte)0x10;
                        double modCycles = Math.Clamp(1 + (refPitch - 36) * 7.0 / 48.0, 1, 8);
                        modSamples = voiceSlot[modV];
                        Synthesize(modSamples, refWave, modCycles, 0.72, frameSeed * 2654435761u ^ (uint)(modV * 40503));
                    }
                    string modTag = $"{roleBadge} · {Loc.Instance["ScopeModSilentSuffix"]}";
                    var prevMod = states[modV];
                    bool hasModEvent = modEv is not null;
                    states[modV] = new VoiceState(
                        modSamples,
                        hasModEvent ? prevMod.Note : "---",
                        hasModEvent && !string.IsNullOrEmpty(prevMod.Wave) ? $"{prevMod.Wave} · {modTag}" : modTag,
                        modSamples is not null ? 0.28f : 0f,
                        prevMod.Muted,
                        false,
                        v,
                        rawModFlags,
                        InstId: hasModEvent ? prevMod.InstId : 0,
                        InstName: hasModEvent ? prevMod.InstName : "",
                        WaveMask: prevMod.WaveMask);
                }
            }
        }
        _voiceStates = states;
        InvalidateVisual();
    }

    /// <summary>Generates an idealised SID waveform shape (with optional hard-sync / TRI ring-mod) into <paramref name="dst"/>.</summary>
    internal static void Synthesize(float[] dst, byte wave, double cycles, double amp, uint seed, byte modFlags = 0, double modCycles = 0)
    {
        int bits = (wave >> 4) & 0x0F;
        if (bits == 0) bits = 0x1; // unknown → triangle
        bool noise = (bits & 0x8) != 0;
        int tonal = bits & 0x7;
        bool useSync = (modFlags & 0x02) != 0 && modCycles > 0.0;
        // Hardware SID Ring-Mod only affects triangle-bearing non-sawtooth carriers: (waveform & 3) == 1
        bool useRingMod = (modFlags & 0x04) != 0 && modCycles > 0.0 && (tonal & 0x03) == 1;
        int n = dst.Length;
        uint rng = seed | 1;
        float held = 0;
        double stepCar = cycles / Math.Max(1, n - 1);
        double stepMod = modCycles / Math.Max(1, n - 1);
        double carPh = 0.0;
        double modPh = 0.0;
        for (int i = 0; i < n; i++)
        {
            double ph = carPh - Math.Floor(carPh);
            double tri = ph < 0.5 ? 4 * ph - 1 : 3 - 4 * ph;
            if (useRingMod && modPh >= 0.5)
                tri = -tri;
            double saw = 2 * ph - 1;
            double pul = ph < 0.5 ? 1 : -1;
            double val;
            if (noise)
            {
                if ((i & 1) == 0)
                {
                    rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
                    held = (rng & 0xFFFF) / 32767.5f - 1f;
                }
                val = tonal == 0 ? held : held * 0.35;
            }
            else if (tonal is 1 or 2 or 4)
            {
                val = tonal == 1 ? tri : tonal == 2 ? saw : pul;
            }
            else
            {
                // combined waveforms ≈ bitwise AND of the unipolar components (quieter, gated shapes)
                double u = 1;
                if ((tonal & 1) != 0) u *= (tri + 1) / 2;
                if ((tonal & 2) != 0) u *= (saw + 1) / 2;
                if ((tonal & 4) != 0) u *= (pul + 1) / 2;
                val = (2 * u - 1) * 0.8;
            }
            dst[i] = (float)(val * amp);
            carPh += stepCar;
            modPh += stepMod;
            if (modPh >= 1.0)
            {
                modPh -= Math.Floor(modPh);
                if (useSync)
                    carPh = 0.0;
            }
        }
    }

    /// <summary>Generates a smooth harmonic waveform for GM MIDI tracks (distinct from raw SID shapes).</summary>
    private static void SynthesizeMidi(float[] dst, int prog, bool isDrum, double cycles, double amp, uint seed)
    {
        int n = dst.Length;
        if (isDrum)
        {
            uint rng = seed | 1;
            for (int i = 0; i < n; i++)
            {
                rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
                double env = Math.Exp(-i / (n * 0.35));
                dst[i] = (float)((((rng & 0xFFFF) / 32767.5) - 1.0) * env * amp);
            }
            return;
        }
        // Subtle harmonic coloring by GM family: woodwinds/pads = pure sine, strings/brass/keys = warm overtones
        int fam = Math.Clamp(prog, 0, 127) / 8;
        double h2 = fam is 9 or 11 ? 0.08 : 0.28; // Flute/Pad very pure; Piano/Strings/Brass warmer
        double h3 = fam is 7 or 8 ? 0.20 : 0.10;  // Brass/Reed slightly richer 3rd harmonic
        double norm = 1.0 / (1.0 + h2 + h3);
        for (int i = 0; i < n; i++)
        {
            double ang = (i / (double)(n - 1)) * cycles * Math.Tau;
            double v = (Math.Sin(ang) + h2 * Math.Sin(2 * ang) + h3 * Math.Sin(3 * ang)) * norm;
            dst[i] = (float)(v * amp);
        }
    }

    private void EnsureTimelineIndexed()
    {
        if (ReferenceEquals(_rangeFor, _timeline) && _rangeCount == _timeline.Count) return;
        _rangeFor = _timeline;
        _rangeCount = _timeline.Count;
        int lo = 127, hi = 0;
        bool sorted = true;
        double prevStart = double.NegativeInfinity;
        double maxDur = 0.0;
        for (int i = 0; i < _timeline.Count; i++)
        {
            var ev = _timeline[i];
            int p = ev.Pitch;
            if (p < lo) lo = p;
            if (p > hi) hi = p;
            if (double.IsNaN(ev.StartSec) || double.IsNaN(ev.EndSec) || ev.StartSec < prevStart)
                sorted = false;
            if (!double.IsNaN(ev.StartSec))
                prevStart = ev.StartSec;
            double dur = ev.EndSec - ev.StartSec;
            if (dur > maxDur) maxDur = dur;
        }
        if (lo > hi) { lo = 36; hi = 84; }
        if (hi - lo < 24) { int mid = (lo + hi) / 2; lo = mid - 12; hi = mid + 12; }
        _pitchLo = lo - 2;
        _pitchHi = hi + 2;
        _timelineSorted = sorted;
        _maxEventDurationSec = maxDur;
    }

    private int LowerBoundTimeline(double targetStartSec)
    {
        int lo = 0, hi = _timeline.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_timeline[mid].StartSec < targetStartSec)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    private long _fpsWindowStart = System.Diagnostics.Stopwatch.GetTimestamp();
    private int _fpsFrameCount;
    public double MeasuredFps { get; private set; }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 60 || h < 40)
        {
            _lastRollRect = default;
            return;
        }

        _fpsFrameCount++;
        double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_fpsWindowStart).TotalSeconds;
        if (elapsed >= 0.5)
        {
            MeasuredFps = _fpsFrameCount / elapsed;
            _fpsFrameCount = 0;
            _fpsWindowStart = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        if (StageMode)
        {
            RenderStage(context, w, h);
            return;
        }

        const double pad = 6, gap = 4, groupGap = 10, headerH = 15;
        double groupH = _sid ? 14 : 0;
        int n = Math.Max(1, _voices);
        int groups = _sid ? (n + 2) / 3 : 1;
        double W = w - pad * 2;
        double rollW = Math.Clamp(W * 0.2, 140, 320), specW = Math.Clamp(W * 0.12, 90, 200);
        bool showRoll = ShowRoll, showSpec = ShowSpectrum;
        double cellW;
        while (true)
        {
            double avail = W - (showRoll ? rollW + gap : 0) - (showSpec ? specW + gap : 0) - groupGap;
            double gaps = (n - 1) * gap + (groups - 1) * (groupGap - gap);
            cellW = (avail - gaps) / (n + 1.4);
            if (cellW < 72 && showRoll) { showRoll = false; continue; }
            if (cellW < 72 && showSpec) { showSpec = false; continue; }
            break;
        }
        cellW = Math.Max(20, cellW);
        double top = pad + groupH, cellH = h - pad - top;

        var cells = new List<ScopeCell>(n + 1);
        var groupRects = new List<(Rect, string)>();
        var states = _voiceStates;
        double x = pad;
        for (int v = 0; v < n; v++)
        {
            if (_sid && v > 0 && v % 3 == 0) x += groupGap - gap;
            if (_sid && v % 3 == 0)
            {
                int chipIdx = v / 3;
                int inGroup = Math.Min(3, n - v);
                string chipLbl = ViceStereo && groups >= 2
                    ? chipIdx switch { 0 => "SID 1 · L", 1 => "SID 2 · R", _ => "SID 3 · C" }
                    : $"SID {chipIdx + 1}";
                groupRects.Add((new Rect(x, pad, inGroup * cellW + (inGroup - 1) * gap, groupH), chipLbl));
            }
            var fr = new Rect(x, top, cellW, cellH);
            var st = v < states.Length ? states[v] : new VoiceState(null, "---", "", 0, _muted?.Contains(v) == true, false);
            bool isModOnly = st.ModTargetVoice >= 0 && !st.ModulatorIsAudible;
            cells.Add(new ScopeCell
            {
                Frame = fr,
                Body = new Rect(fr.X + 1, fr.Y + headerH, fr.Width - 2, Math.Max(4, fr.Height - headerH - 2)),
                Color = TraceColor(v),
                Samples = st.Samples,
                Led = st.Sounding ? 1f : st.Led * 0.5f,
                LedPos = new Point(fr.X + 8, fr.Y + headerH / 2 + 0.5),
                Muted = st.Muted,
                Highlight = st.Sounding || isModOnly,
                IsModulatorOnly = isModOnly,
            });
            x += cellW + gap;
        }
        x += groupGap - gap;
        var masterRect = new Rect(x, top, cellW * 1.4, cellH);
        if (_sid) groupRects.Add((new Rect(x, pad, masterRect.Width, groupH), "OUT"));
        cells.Add(new ScopeCell
        {
            Frame = masterRect,
            Body = new Rect(masterRect.X + 1, masterRect.Y + headerH, masterRect.Width - 2, Math.Max(4, masterRect.Height - headerH - 2)),
            Color = MasterColor,
            Samples = _master,
        });
        x += masterRect.Width + gap;

        Rect rollRect = default, specRect = default;
        RollNote[]? roll = null;
        double playX = 0;
        if (showRoll)
        {
            rollRect = new Rect(x, top, rollW, cellH);
            x += rollW + gap;
            roll = BuildRoll(rollRect, out playX);
        }
        _lastRollRect = showRoll ? rollRect : default;
        if (showSpec)
            specRect = new Rect(x, top, Math.Max(20, w - pad - x), cellH);

        var bg = ScopeBackground;
        var frame = new ScopeFrame
        {
            Bounds = new Rect(0, 0, w, h),
            Background = bg,
            CellBackground = ScopeDrawOperation.Lerp(bg, Colors.White, 0.025),
            Grid = GridColor,
            Frame = FrameColor,
            Accent = PlayheadColor,
            Cells = cells.ToArray(),
            Groups = groupRects.ToArray(),
            RollRect = rollRect,
            RollNotes = roll,
            PlayheadX = playX,
            SpecRect = specRect,
            Bins = showSpec ? _bins : null,
            SpecPeaks = showSpec ? _specPeaks : null,
            SpecLow = TraceColor(5),
            SpecHigh = TraceColor(1),
            ChipCount = _sid ? Math.Clamp((n + 2) / 3, 1, 3) : 1,
        };
        _lastChipTelemetry = [];
        if (_lastUpdateSlot >= 0)
            TrackSlotOwner(_updateSlotOwners, _lastUpdateSlot, frame);
        context.Custom(new ScopeDrawOperation(frame));

        // Roll/spectrum frames (drawn as cells too for consistent look)
        // ------------------------------------------------------------------ text overlay
        var label = LabelFg;
        var text = TextFg;
        double fs = FontSize;
        foreach (var (r, s) in groupRects)
            context.DrawText(GetText(s, label, fs * 0.95, mono: true, bold: true), new Point(r.X + 2, r.Y - 1));

        for (int v = 0; v < n; v++)
        {
            var c = cells[v];
            var st = v < states.Length ? states[v] : default;
            var fr = c.Frame;
            double ty = fr.Y + 1.5;
            string name = _sid ? $"V{v % 3 + 1}" : $"T{v + 1}";
            IBrush nameBrush = st.Sounding && !c.Muted ? Brush(c.Color) : label;
            var nameFt = GetText(name, nameBrush, fs, mono: true, bold: true);
            context.DrawText(nameFt, new Point(fr.X + 14, ty));
            double right = fr.Right - 4;
            if (c.Muted)
            {
                var mft = GetText("M", OnBadge, fs * 0.9, mono: true, bold: true);
                var br = new Rect(right - mft.Width - 4, ty + 0.5, mft.Width + 4, mft.Height - 1);
                context.DrawRectangle(MuteBrush ?? FallbackMute, null, new RoundedRect(br, 2));
                context.DrawText(mft, new Point(br.X + 2, ty));
                right = br.X - 4;
            }
            if (st.Samples is not null)
            {
                var noteFt = GetText(st.Note ?? "", c.Muted ? label : text, fs, mono: true, bold: true);
                double nx = fr.X + 14 + nameFt.Width + 5;
                double tagLeft = nx + noteFt.Width + 5;
                if (nx + noteFt.Width <= right)
                    context.DrawText(noteFt, new Point(nx, ty));

                string rawTag = st.Wave ?? "";
                if (rawTag.Length > 0 && right > tagLeft + 14)
                {
                    double maxW = right - tagLeft;
                    IBrush tagBrush = st.ModTargetVoice >= 0 ? ModulatorBadgeFg : label;
                    var wft = GetText(rawTag, tagBrush, fs * 0.88, mono: true, bold: st.ModTargetVoice >= 0);
                    if (wft.Width > maxW)
                    {
                        // Trim gracefully to fit narrow cells (e.g. "#05 Timp…" or "#05")
                        int keep = rawTag.Length - 1;
                        while (keep >= 3)
                        {
                            string cand = keep <= 3 ? rawTag[..keep] : rawTag[..keep].TrimEnd() + "…";
                            wft = GetText(cand, tagBrush, fs * 0.88, mono: true, bold: st.ModTargetVoice >= 0);
                            if (wft.Width <= maxW) break;
                            keep--;
                        }
                    }
                    if (wft.Width <= maxW)
                    {
                        if (st.ModTargetVoice >= 0)
                        {
                            var br = new Rect(right - wft.Width - 6, ty + 0.5, wft.Width + 6, wft.Height);
                            context.DrawRectangle(ModulatorBadgeBg, null, new RoundedRect(br, 2));
                            context.DrawText(wft, new Point(br.X + 3, ty + 0.5));
                        }
                        else
                        {
                            context.DrawText(wft, new Point(right - wft.Width, ty + 0.5));
                        }
                    }
                }
            }
        }
        {
            var mf = cells[n].Frame;
            context.DrawText(GetText("MASTER", label, fs, mono: true, bold: true), new Point(mf.X + 6, mf.Y + 1.5));
        }
        if (showRoll)
        {
            context.DrawRectangle(null, Pen(Brush(FrameColor), 1), new RoundedRect(rollRect.Deflate(0.5), 4));
            context.DrawText(GetText("ROLL", label, fs, mono: true, bold: true), new Point(rollRect.X + 6, rollRect.Y + 1.5));
        }
        if (showSpec)
        {
            context.DrawRectangle(null, Pen(Brush(FrameColor), 1), new RoundedRect(specRect.Deflate(0.5), 4));
            context.DrawText(GetText("SPECTRUM", label, fs, mono: true, bold: true), new Point(specRect.X + 6, specRect.Y + 1.5));
        }
    }

    private ChipFilterState GetCachedStageFilterState(PreviewTrackerSnapshot? snap, int chipIdx, int curRow)
    {
        if (snap is null || chipIdx < 0 || chipIdx >= MaxChips)
            return OffFilterState;
        if (!ReferenceEquals(_cachedStageFilterSnap, snap) || _cachedStageFilterRow != curRow)
        {
            _cachedStageFilterSnap = snap;
            _cachedStageFilterRow = curRow;
            Array.Clear(_cachedStageFilterValid);
        }
        if (!_cachedStageFilterValid[chipIdx])
        {
            _cachedStageFilterStates[chipIdx] = snap.GetChipFilterStateAt(chipIdx, curRow);
            _cachedStageMasterVols[chipIdx] = snap.GetChipMasterVolAt(chipIdx, curRow);
            _cachedStageFilterValid[chipIdx] = true;
        }
        return _cachedStageFilterStates[chipIdx];
    }

    private (byte Vol, bool HasExplicitCmd) GetCachedStageMasterVol(PreviewTrackerSnapshot? snap, int chipIdx, int curRow)
    {
        if (snap is null || chipIdx < 0 || chipIdx >= MaxChips)
            return (15, false);
        _ = GetCachedStageFilterState(snap, chipIdx, curRow);
        return _cachedStageMasterVols[chipIdx];
    }

    private void RenderStage(DrawingContext context, double w, double h)
    {
        bool vfdMode = _sid && VfdMode;
        int renderSlot = vfdMode ? AcquireFreeSlot(_renderSlotOwners, ref _renderRingSlot) : -1;

        const double pad = 12, gap = 8, colGap = 12;
        double fs = Math.Clamp(h * 0.020, 11.5, 14.5);
        double headerH = Math.Round(fs + 11);
        bool showGroupHeader = _sid && !HideGroupHeaders;
        double groupH = showGroupHeader ? 38 : 0;

        int n = Math.Max(1, _voices);
        int cols = _sid ? Math.Clamp((n + 2) / 3, 1, 3) : (n <= 3 ? 1 : n <= 6 ? 2 : 3);
        bool showChipBus = _sid && ShowChipBus;
        int rows = _sid ? (showChipBus ? 4 : Math.Min(3, n)) : (n + cols - 1) / cols;

        bool showRoll = ShowRoll;
        bool showSpec = ShowSpectrum;
        double bottomH = Math.Clamp(h * 0.25, 96, 210);
        double top = pad + groupH + (showGroupHeader ? 6 : 0);
        double voiceAreaH = Math.Max(60, h - pad - bottomH - colGap - top);
        double cellW = Math.Max(40, (w - pad * 2 - (cols - 1) * colGap) / cols);
        double cellH = Math.Max(36, (voiceAreaH - (rows - 1) * gap) / rows);

        var cells = new List<ScopeCell>(n + 1);
        var groupRects = new List<(Rect, string)>();
        var chipTelemetry = new List<StageChipTelemetry>(cols);
        var states = _voiceStates;
        var chipScopes = _activeChipScopes;

        var snap = _stageSnapshot;
        int curRow = snap is not null && snap.TotalRows > 0 ? snap.RowForTime(_t) : 0;

        if (showGroupHeader)
        {
            for (int c = 0; c < cols; c++)
            {
                int visCol = (_sid && SwapSid23 && cols == 3) ? (c == 1 ? 2 : c == 2 ? 1 : 0) : c;
                double gx = pad + visCol * (cellW + colGap);
                var hr = new Rect(gx, pad, cellW, groupH);
                string stereoTag = ViceStereo && cols >= 2
                    ? c switch { 0 => " · L", 1 => " · R", _ => " · C" }
                    : "";
                string addr = c switch
                {
                    0 => "$D400",
                    1 => _stageSid2Address,
                    _ => "$D440",
                };
                string model = snap is not null && c < snap.ChipModels.Count && snap.ChipModels[c] == SidChipModel.Mos6581
                    ? "6581"
                    : "8580";
                string chipLbl = $"SID {c + 1} · {model} · {addr}{stereoTag}";
                groupRects.Add((hr, chipLbl));

                var filt = GetCachedStageFilterState(snap, c, curRow);

                byte activeMask = 0;
                var vNotes = new string[3];
                for (int vi = 0; vi < 3; vi++)
                {
                    int vIdx = c * 3 + vi;
                    if (vIdx < states.Length && states[vIdx].Sounding && !states[vIdx].Muted)
                        activeMask |= (byte)(1 << vi);
                    vNotes[vi] = vIdx < states.Length && !string.IsNullOrWhiteSpace(states[vIdx].Note)
                        ? states[vIdx].Note
                        : "---";
                }

                float busLevel = 0f;
                if (c < MaxChips && _hasChipScopes[c])
                {
                    var cs = chipScopes[c];
                    float sumSqBus = 0f;
                    for (int k = 0; k < cs.Length; k++)
                        sumSqBus += cs[k] * cs[k];
                    busLevel = cs.Length > 0 ? MathF.Sqrt(sumSqBus / cs.Length) : 0f;
                }

                var (masterVol, hasVolCmd) = GetCachedStageMasterVol(snap, c, curRow);
                string volLabel = (_stageNoMasterVol && !hasVolCmd) ? "VOL —" : $"VOL ${masterVol:X1}";
                chipTelemetry.Add(new StageChipTelemetry(
                    hr,
                    chipLbl,
                    filt.FilterPtr > 0 ? $"{filt.Mode} ${filt.Cutoff:X2} R{filt.Resonance:X1}" : "FLT OFF",
                    filt.Cutoff,
                    filt.Resonance,
                    filt.FilterPtr > 0,
                    filt.HasConflict,
                    activeMask,
                    TraceColor(c * 3),
                    TraceColor(c * 3),
                    TraceColor(c * 3 + 1),
                    TraceColor(c * 3 + 2),
                    volLabel,
                    vNotes,
                    busLevel));
            }
        }

        var chipFilterVoiceMasks = _chipFilterVoiceMasksScratch;
        Array.Clear(chipFilterVoiceMasks);
        if (vfdMode && snap is { TotalRows: > 0 })
        {
            for (int c = 0; c < Math.Min(MaxChips, cols); c++)
                chipFilterVoiceMasks[c] = GetCachedStageFilterState(snap, c, curRow).FilteredVoiceMask;
        }
        Array.Clear(_stagePatTags);
        _stageVoiceHitBoxes.Clear();
        for (int v = 0; v < n; v++)
        {
            int rawCol = _sid ? v / 3 : v % cols;
            int col = (_sid && SwapSid23 && cols == 3) ? (rawCol == 1 ? 2 : rawCol == 2 ? 1 : 0) : rawCol;
            int row = _sid ? v % 3 : v / cols;
            double x = pad + col * (cellW + colGap);
            double y = top + row * (cellH + gap);
            var fr = new Rect(x, y, cellW, cellH);
            _stageVoiceHitBoxes.Add((fr, fr.Y + headerH, v));
            var st = v < states.Length ? states[v] : new VoiceState(null, "---", "", 0, _muted?.Contains(v) == true, false);
            bool isModOnly = st.ModTargetVoice >= 0 && !st.ModulatorIsAudible;
            string vName = _sid ? $"V{v + 1}" : $"T{v + 1}";
            string vfdNote = st.Samples is not null ? st.Note : "---";
            string vfdInstName = vfdMode && st.Samples is not null
                ? (!string.IsNullOrEmpty(st.InstName) ? st.InstName : st.Wave)
                : "";
            if (vfdMode && st.Samples is not null && st.InstId > 0
                && PreviewAudioService.TryGetSubInstrumentParent(st.InstId, out int parentInstId, out _)
                && !vfdInstName.StartsWith('↳'))
            {
                vfdInstName = string.IsNullOrEmpty(vfdInstName)
                    ? $"↳#{parentInstId:D2}"
                    : $"↳#{parentInstId:D2} {vfdInstName}";
            }
            string? modReticle = null;
            if (isModOnly && st.ModTargetVoice >= 0)
            {
                string mk = st.ModFlags switch { 0x06 => "RM+SYNC", 0x04 => "RING-MOD", _ => "HARD-SYNC" };
                modReticle = $"▸ REF · {Loc.Format("ScopeModInaudibleBanner", mk, (st.ModTargetVoice % 3) + 1)}";
            }
            string vfdInstId = st.Samples is not null && st.InstId > 0 ? $"{st.InstId:D2}" : "--";
            string? patHex = null;
            if (_sid && snap is { TotalRows: > 0 })
            {
                var ord = snap.FindOrderEntryAtRow(v, curRow);
                if (ord is { } o)
                    patHex = $"{o.PatternId:X2}";
            }
            if (v < _stagePatTags.Length)
                _stagePatTags[v] = patHex is not null ? $"P{patHex}" : null;

            bool isFiltered = _sid && (chipFilterVoiceMasks[Math.Clamp(v / 3, 0, 2)] & (1 << (v % 3))) != 0;
            IReadOnlyList<VfdAnnunciator>? vfdAnns = vfdMode
                ? BuildVoiceVfdAnnunciators(renderSlot, v, st, isFiltered)
                : null;
            string? pwText = null;
            if (vfdMode && st.Samples is not null && !st.Muted && st.InstId > 0)
            {
                bool hasPulse = (st.WaveMask & 0x40) != 0
                    || st.Wave.Contains("PLS", StringComparison.OrdinalIgnoreCase)
                    || st.Wave.Contains("PUL", StringComparison.OrdinalIgnoreCase);
                if (hasPulse && PreviewAudioService.TryGetPulseInfo(st.InstId, out ushort pwInit, out _, out byte pwmSpeed, out sbyte attDelta))
                {
                    pwText = pwmSpeed > 0
                        ? $"PWM {pwmSpeed}"
                        : attDelta != 0
                            ? $"PWM {(attDelta >= 0 ? "+" : "-")}{Math.Abs((int)attDelta)}"
                            : $"PW ${(pwInit >> 4):X2}";
                }
            }
            string? vfdRightDotText = pwText;
            Color vfdRightColor = VfdDisplayControl.VfdAmber;
            cells.Add(new ScopeCell
            {
                Frame = fr,
                Body = new Rect(fr.X + 2, fr.Y + headerH, fr.Width - 4, Math.Max(8, fr.Height - headerH - 3)),
                Color = TraceColor(v),
                Samples = st.Samples,
                Led = st.Sounding ? 1f : st.Led * 0.5f,
                LedPos = new Point(fr.X + 13, fr.Y + headerH / 2 + 0.5),
                Muted = st.Muted,
                Highlight = st.Sounding || isModOnly,
                IsModulatorOnly = isModOnly,
                VfdHeaderText = vfdMode ? vfdInstName : null,
                VfdHeaderColor = st.Muted ? VfdDisplayControl.VfdAmber : VfdDisplayControl.VfdCyan,
                VfdHeaderRightText = vfdRightDotText,
                VfdHeaderRightColor = vfdRightColor,
                VfdHeaderAnnunciators = vfdAnns,
                VfdSegPrefix = vfdMode ? vName : null,
                VfdSegText = vfdMode ? vfdNote : null,
                VfdSegColor = st.Muted ? VfdDisplayControl.VfdAmber : VfdDisplayControl.VfdCyan,
                VfdSeg2Prefix = vfdMode && _sid ? "PAT" : null,
                VfdSeg2Text = vfdMode && _sid ? (patHex ?? "--") : null,
                VfdSeg2Color = patHex is not null
                    ? (st.Muted ? VfdDisplayControl.VfdAmber : VfdDisplayControl.VfdCyan)
                    : VfdDisplayControl.VfdAmber,
                VfdSeg3Prefix = vfdMode ? "INS" : null,
                VfdSeg3Text = vfdMode ? vfdInstId : null,
                VfdSeg3Color = VfdDisplayControl.VfdAmber,
                ModReticleText = modReticle,
            });
        }

        List<ModBridge>? modBridges = null;
        if (_sid)
        {
            for (int c = 0; c < cols; c++)
            {
                int vBase = c * 3;
                if (vBase + 2 >= n || vBase + 2 >= cells.Count) continue;
                for (int offset = 0; offset < 3; offset++)
                {
                    int srcV = vBase + offset;             // V1->V2, V2->V3, V3->V1
                    int dstV = vBase + ((offset + 1) % 3);
                    var srcSt = srcV < states.Length ? states[srcV] : default;
                    byte activeFlags = srcSt.ModTargetVoice == dstV && (srcSt.ModulatorIsAudible || srcSt.Samples is not null)
                        ? srcSt.ModFlags
                        : (byte)0;
                    float fromModX = float.NaN, toSynX = float.NaN, toRngX = float.NaN;
                    if (vfdMode)
                    {
                        var srcCell = cells[srcV];
                        var dstCell = cells[dstV];
                        (fromModX, _, _) = VfdPrimitives.GetHeaderBridgeAnchors(
                            (float)srcCell.Frame.Left + 1f,
                            (float)srcCell.Frame.Top + 1f,
                            (float)srcCell.Frame.Right - 1f,
                            Math.Max((float)srcCell.Frame.Top + 14f, (float)srcCell.Body.Top - 1f),
                            srcCell.VfdHeaderAnnunciators,
                            srcCell.VfdRightReserved);
                        (_, toSynX, toRngX) = VfdPrimitives.GetHeaderBridgeAnchors(
                            (float)dstCell.Frame.Left + 1f,
                            (float)dstCell.Frame.Top + 1f,
                            (float)dstCell.Frame.Right - 1f,
                            Math.Max((float)dstCell.Frame.Top + 14f, (float)dstCell.Body.Top - 1f),
                            dstCell.VfdHeaderAnnunciators,
                            dstCell.VfdRightReserved);
                    }
                    modBridges ??= [];
                    modBridges.Add(new ModBridge(
                        cells[srcV].Frame,
                        cells[dstV].Frame,
                        activeFlags,
                        srcSt.Muted,
                        srcSt.ModulatorIsAudible,
                        fromModX,
                        toSynX,
                        toRngX));
                }
            }
        }

        if (showChipBus)
        {
            for (int c = 0; c < cols; c++)
            {
                int visCol = (_sid && SwapSid23 && cols == 3) ? (c == 1 ? 2 : c == 2 ? 1 : 0) : c;
                double x = pad + visCol * (cellW + colGap);
                double y = top + 3 * (cellH + gap);
                var fr = new Rect(x, y, cellW, cellH);
                float[]? chipSmp = c < MaxChips && _hasChipScopes[c] ? chipScopes[c] : null;
                float chipBusLvl = chipSmp is not null ? GetChipBusLevel(c) : 0f;
                cells.Add(new ScopeCell
                {
                    Frame = fr,
                    Body = new Rect(fr.X + 2, fr.Y + headerH, fr.Width - 4, Math.Max(8, fr.Height - headerH - 3)),
                    Color = ChipBusColor,
                    Samples = chipSmp,
                    Led = chipSmp is not null ? 0.85f : 0f,
                    LedPos = new Point(fr.X + 13, fr.Y + headerH / 2 + 0.5),
                    Highlight = chipSmp is not null,
                    VfdHeaderText = vfdMode ? $"SID {c + 1} BUS" : null,
                    VfdHeaderColor = VfdDisplayControl.VfdCyan,
                    VfdHeaderAnnunciators = vfdMode
                        ? (chipSmp is not null ? ChipBusPostFltOn : ChipBusPostFltOff)
                        : null,
                    VfdRightReserved = vfdMode ? 98f : 0f,
                    VfdBusMeterLevel = vfdMode ? chipBusLvl : null,
                });
            }
        }

        // Bottom Visualizer Strip: MASTER + optional ROLL + optional SPECTRUM
        double by = top + voiceAreaH + colGap;
        double bw = w - pad * 2;
        double masterWeight = 1.35;
        double rollWeight = showRoll ? 1.25 : 0;
        double specWeight = showSpec ? 0.90 : 0;
        double totalWeight = masterWeight + rollWeight + specWeight;
        int bottomPanels = 1 + (showRoll ? 1 : 0) + (showSpec ? 1 : 0);
        double availBottomW = bw - (bottomPanels - 1) * gap;

        double bx = pad;
        double masterW = availBottomW * (masterWeight / totalWeight);
        var masterRect = new Rect(bx, by, masterW, bottomH);
        float masterVuReserve = masterW >= 420 ? 256f : (masterW >= 230 ? 156f : 0f);
        cells.Add(new ScopeCell
        {
            Frame = masterRect,
            Body = new Rect(masterRect.X + 2, masterRect.Y + headerH, masterRect.Width - 4, Math.Max(8, masterRect.Height - headerH - 3)),
            Color = MasterColor,
            Samples = _master,
            VfdHeaderText = vfdMode ? "MASTER OUT" : null,
            VfdHeaderColor = VfdDisplayControl.VfdAmber,
            VfdRightReserved = masterVuReserve,
        });
        bx += masterW + gap;

        Rect rollRect = default, specRect = default;
        RollNote[]? roll = null;
        double playX = 0;
        if (showRoll)
        {
            double rollW = availBottomW * (rollWeight / totalWeight);
            rollRect = new Rect(bx, by, rollW, bottomH);
            bx += rollW + gap;
            roll = BuildRoll(rollRect, out playX);
        }
        _lastRollRect = showRoll ? rollRect : default;
        if (showSpec)
            specRect = new Rect(bx, by, Math.Max(40, w - pad - bx), bottomH);

        var bg = ScopeBackground;
        var frame = new ScopeFrame
        {
            Bounds = new Rect(0, 0, w, h),
            Background = bg,
            CellBackground = ScopeDrawOperation.Lerp(bg, Colors.White, 0.03),
            Grid = GridColor,
            Frame = FrameColor,
            Accent = PlayheadColor,
            Cells = cells.ToArray(),
            Groups = groupRects.ToArray(),
            RollRect = rollRect,
            RollNotes = roll,
            PlayheadX = playX,
            SpecRect = specRect,
            Bins = showSpec ? _bins : null,
            SpecPeaks = showSpec ? _specPeaks : null,
            SpecLow = TraceColor(5),
            SpecHigh = TraceColor(1),
            StageMode = true,
            EnhancedGlow = StageGlow,
            ExpandedVfd = false,
            VfdMode = vfdMode,
            ChipCount = _sid ? cols : 1,
            ChipTelemetry = chipTelemetry.Count > 0 ? chipTelemetry.ToArray() : null,
            ModBridges = modBridges is { Count: > 0 } ? [.. modBridges] : null,
            MasterRms = _masterRms,
            MasterPeak = _masterPeakHold,
        };
        _lastChipTelemetry = chipTelemetry.ToArray();
        if (_lastUpdateSlot >= 0)
            TrackSlotOwner(_updateSlotOwners, _lastUpdateSlot, frame);
        if (renderSlot >= 0)
            TrackSlotOwner(_renderSlotOwners, renderSlot, frame);
        context.Custom(new ScopeDrawOperation(frame));

        var label = LabelFg;
        var text = TextFg;
        if (chipTelemetry.Count > 0)
        {
            foreach (var ch in chipTelemetry)
            {
                double hty = ch.Rect.Y + (ch.Rect.Height - fs * 1.15) / 2 + 1;
                var titleFt = GetText(ch.ChipTitle, text, fs * 0.88, mono: true, bold: true);
                context.DrawText(titleFt, new Point(ch.Rect.X + 10, hty));

                // Filter mode + Cutoff + Resonance readout beside title if space permits
                double fltX = ch.Rect.X + 10 + titleFt.Width + 14;
                double reservedRight = ch.Rect.Width >= 300 ? 278 : (ch.Rect.Width >= 240 ? 186 : 74);
                double maxFltW = ch.Rect.Right - reservedRight - fltX;
                if (maxFltW > 46)
                {
                    IBrush fBrush = ch.FilterConflict
                        ? Brush(Color.Parse("#FF5C5C"))
                        : (ch.FilterActive ? Brush(Color.Parse("#F0B45A")) : label);
                    string fText = maxFltW > 130 ? $"{ch.FilterMode} · {ch.VolumeLabel}" : ch.FilterMode;
                    var fFt = GetText(fText, fBrush, fs * 0.82, mono: true, bold: ch.FilterActive);
                    if (fFt.Width <= maxFltW)
                        context.DrawText(fFt, new Point(fltX, hty + 0.5));
                }
            }
        }
        else
        {
            foreach (var (r, s) in groupRects)
                context.DrawText(GetText(s, label, fs * 0.92, mono: true, bold: true), new Point(r.X + 4, r.Y + 1));
        }

        if (!vfdMode)
        {
            for (int v = 0; v < n; v++)
            {
                var c = cells[v];
                var st = v < states.Length ? states[v] : default;
                var fr = c.Frame;
                double ty = fr.Y + (headerH - fs * 1.25) / 2;
                string name = _sid ? $"V{v + 1}" : $"T{v + 1}";
                IBrush nameBrush = st.Sounding && !c.Muted ? Brush(c.Color) : label;
                var nameFt = GetText(name, nameBrush, fs, mono: true, bold: true);
                context.DrawText(nameFt, new Point(fr.X + 24, ty));

                double right = fr.Right - 8;
                if (c.Muted)
                {
                    var mft = GetText("MUTE", OnBadge, fs * 0.78, mono: true, bold: true);
                    var br = new Rect(right - mft.Width - 8, ty + 1, mft.Width + 8, mft.Height);
                    context.DrawRectangle(MuteBrush ?? FallbackMute, null, new RoundedRect(br, 3));
                    context.DrawText(mft, new Point(br.X + 4, ty + 1));
                    right = br.X - 6;
                }
                double afterNameX = fr.X + 24 + nameFt.Width;
                string? patTag = v < _stagePatTags.Length ? _stagePatTags[v] : null;
                if (!string.IsNullOrEmpty(patTag))
                {
                    var patFt = GetText(patTag, label, fs * 0.9, mono: true);
                    double patX = afterNameX + 8;
                    if (patX + patFt.Width <= right)
                    {
                        context.DrawText(patFt, new Point(patX, ty + 0.5));
                        afterNameX = patX + patFt.Width;
                    }
                }
                if (st.Samples is not null)
                {
                    var noteFt = GetText(st.Note ?? "", c.Muted ? label : text, fs, mono: true, bold: true);
                    double nx = afterNameX + 10;
                    double tagLeft = nx + noteFt.Width + 10;
                    if (nx + noteFt.Width <= right)
                        context.DrawText(noteFt, new Point(nx, ty));

                    string rawTag = st.Wave ?? "";
                    if (rawTag.Length > 0 && right > tagLeft + 16)
                    {
                        double maxW = right - tagLeft;
                        IBrush tagBrush = st.ModTargetVoice >= 0 ? ModulatorBadgeFg : label;
                        var wft = GetText(rawTag, tagBrush, fs * 0.9, mono: true, bold: st.ModTargetVoice >= 0);
                        if (wft.Width > maxW)
                        {
                            int keep = rawTag.Length - 1;
                            while (keep >= 3)
                            {
                                string cand = keep <= 3 ? rawTag[..keep] : rawTag[..keep].TrimEnd() + "…";
                                wft = GetText(cand, tagBrush, fs * 0.9, mono: true, bold: st.ModTargetVoice >= 0);
                                if (wft.Width <= maxW) break;
                                keep--;
                            }
                        }
                        if (wft.Width <= maxW)
                        {
                            if (st.ModTargetVoice >= 0)
                            {
                                var br = new Rect(right - wft.Width - 6, ty + 0.5, wft.Width + 6, wft.Height);
                                context.DrawRectangle(ModulatorBadgeBg, null, new RoundedRect(br, 2));
                                context.DrawText(wft, new Point(br.X + 3, ty + 0.5));
                            }
                            else
                            {
                                context.DrawText(wft, new Point(right - wft.Width, ty + 0.5));
                            }
                        }
                    }
                }
            }

            if (showChipBus)
            {
                for (int c = 0; c < cols; c++)
                {
                    var cell = cells[n + c];
                    var fr = cell.Frame;
                    double ty = fr.Y + (headerH - fs * 1.25) / 2;
                    var busFt = GetText($"SID {c + 1} BUS · POST-FLT", Brush(ChipBusColor), fs * 0.92, mono: true, bold: true);
                    context.DrawText(busFt, new Point(fr.X + 24, ty));
                }
            }

            double bty = by + (headerH - fs * 1.25) / 2;
            context.DrawText(GetText("MASTER OUT", Brush(MasterColor), fs * 0.92, mono: true, bold: true), new Point(masterRect.X + 10, bty));
            if (showRoll)
            {
                context.DrawRectangle(null, Pen(Brush(FrameColor), 1), new RoundedRect(rollRect.Deflate(0.5), 7));
                context.DrawText(GetText("PIANO ROLL", label, fs * 0.92, mono: true, bold: true), new Point(rollRect.X + 10, bty));
            }
            if (showSpec)
            {
                context.DrawRectangle(null, Pen(Brush(FrameColor), 1), new RoundedRect(specRect.Deflate(0.5), 7));
                context.DrawText(GetText("SPECTRUM", label, fs * 0.92, mono: true, bold: true), new Point(specRect.X + 10, bty));
            }
        }
        else
        {
            if (showRoll) context.DrawRectangle(null, Pen(Brush(FrameColor), 1), new RoundedRect(rollRect.Deflate(0.5), 7));
            if (showSpec) context.DrawRectangle(null, Pen(Brush(FrameColor), 1), new RoundedRect(specRect.Deflate(0.5), 7));
        }

        if (showSpec && specRect.Width >= 180)
        {
            string[] freqLabels = ["120Hz", "500Hz", "2kHz", "8kHz"];
            double plotW = specRect.Width - 8;
            double fy = specRect.Bottom - 13.5;
            int vfdCols = plotW >= 240 ? 32 : 16;
            double vfdColGap = vfdCols >= 32 ? 1.8 : 2.5;
            double vfdColW = Math.Max(3.0, (plotW - vfdColGap * (vfdCols - 1)) / vfdCols);
            for (int fi = 0; fi < freqLabels.Length; fi++)
            {
                double fx = vfdMode
                    ? specRect.X + 4 + (int)Math.Round(vfdCols * (fi + 1) / 5.0) * (vfdColW + vfdColGap) - vfdColGap * 0.5
                    : specRect.X + 4 + plotW * ((fi + 1) / 5.0);
                var fft = GetText(freqLabels[fi], label, 9.0, mono: true);
                context.DrawText(fft, new Point(fx - fft.Width * 0.5, fy));
            }
        }
    }

    private IReadOnlyList<VfdAnnunciator> BuildVoiceVfdAnnunciators(int renderSlot, int voiceIdx, VoiceState st, bool isFiltered)
    {
        bool active = st.Samples is not null && !st.Muted;
        byte wm = st.WaveMask;
        string w = st.Wave ?? "";
        bool tri = active && ((wm & 0x10) != 0 || w.Contains("TRI", StringComparison.OrdinalIgnoreCase));
        bool saw = active && ((wm & 0x20) != 0 || w.Contains("SAW", StringComparison.OrdinalIgnoreCase));
        bool pls = active && ((wm & 0x40) != 0 || w.Contains("PLS", StringComparison.OrdinalIgnoreCase) || w.Contains("PUL", StringComparison.OrdinalIgnoreCase));
        bool noi = active && ((wm & 0x80) != 0 || w.Contains("NOI", StringComparison.OrdinalIgnoreCase) || w.Contains("NSE", StringComparison.OrdinalIgnoreCase));
        bool allowRoleFallback = wm == 0 && st.ModTargetVoice < 0;
        bool syn = active && ((wm & 0x02) != 0 || (allowRoleFallback && w.Contains("SYN", StringComparison.OrdinalIgnoreCase)));
        bool triCapable = (wm & 0x30) == 0x10 || (wm == 0 && w.Contains("TRI", StringComparison.OrdinalIgnoreCase));
        bool rng = active && (((wm & 0x04) != 0 && triCapable)
            || (allowRoleFallback && (w.Contains("RM", StringComparison.OrdinalIgnoreCase) || w.Contains("RING", StringComparison.OrdinalIgnoreCase))));

        bool hasSub = active && st.InstId > 0 && PreviewAudioService.TryGetSubInstrumentParent(st.InstId, out _, out _);
        VfdAnnunciator[] arr = renderSlot >= 0 ? _vfdAnnunciatorRing[renderSlot][voiceIdx] : new VfdAnnunciator[10];
        int idx = 0;
        arr[idx++] = new("SUB", hasSub, VfdDisplayControl.VfdAmber);

        arr[idx++] = new("FLT", active && isFiltered, VfdDisplayControl.VfdAmber);
        arr[idx++] = new("TRI", tri, VfdDisplayControl.VfdCyan);
        arr[idx++] = new("SAW", saw, VfdDisplayControl.VfdCyan);
        arr[idx++] = new("PLS", pls, VfdDisplayControl.VfdCyan);
        arr[idx++] = new("NOI", noi, VfdDisplayControl.VfdAmber);
        arr[idx++] = new("SYN", syn, VfdDisplayControl.VfdAmber);
        arr[idx++] = new("RNG", rng, VfdDisplayControl.VfdAmber);
        bool modDriver = st.ModTargetVoice >= 0 && (st.ModulatorIsAudible || st.Samples is not null);
        arr[idx++] = new("MOD", modDriver, VfdDisplayControl.VfdAmber);
        arr[idx] = new("MUTE", st.Muted, VfdDisplayControl.VfdRed);
        return arr;
    }

    private RollNote[] BuildRoll(Rect r, out double playX)
    {
        EnsureTimelineIndexed();
        double tPivot = _t;
        if (StageMode && _sid && VfdMode && r.Width > 0)
        {
            double secPerCell = RollWindowSec * 4.0 / r.Width;
            tPivot = Math.Floor(_t / secPerCell) * secPerCell;
        }
        double tMin = tPivot - RollWindowSec * RollPlayheadFrac, tMax = tMin + RollWindowSec;
        playX = r.X + r.Width * RollPlayheadFrac;
        double top = r.Y + 17, bottom = r.Bottom - 4;
        double span = Math.Max(1, _pitchHi - _pitchLo);
        var list = new List<RollNote>();
        if (_timelineSorted)
        {
            double startBound = tMin - _maxEventDurationSec - 1e-6;
            for (int i = LowerBoundTimeline(startBound); i < _timeline.Count; i++)
            {
                var ev = _timeline[i];
                if (ev.StartSec > tMax) break;
                if (ev.EndSec < tMin) continue;
                AddRollNote(list, ev, r, tMin, top, bottom, span);
            }
        }
        else
        {
            for (int i = 0; i < _timeline.Count; i++)
            {
                var ev = _timeline[i];
                if (ev.EndSec < tMin || ev.StartSec > tMax) continue;
                AddRollNote(list, ev, r, tMin, top, bottom, span);
            }
        }
        return list.ToArray();
    }

    private void AddRollNote(List<RollNote> list, PreviewNoteEvent ev, Rect r, double tMin, double top, double bottom, double span)
    {
        double x0 = r.X + (ev.StartSec - tMin) / RollWindowSec * r.Width;
        double x1 = r.X + (ev.EndSec - tMin) / RollWindowSec * r.Width;
        double y = bottom - Math.Clamp((ev.Pitch - _pitchLo) / span, 0, 1) * (bottom - top);
        bool muted = _muted?.Contains(ev.VoiceIdx) == true;
        var col = TraceColor(ev.VoiceIdx);
        if (muted) col = WithAlpha(col, 0.3);
        byte colorIdx = _voices <= 3
            ? (byte)(ev.VoiceIdx % 3)
            : (byte)Math.Clamp(ev.VoiceIdx / 3, 0, 2);
        RollPitchPoint[]? pitchPts = null;
        if (ev.PitchCurve is { Length: >= 2 } curve)
        {
            pitchPts = new RollPitchPoint[curve.Length];
            for (int pi = 0; pi < curve.Length; pi++)
            {
                double ptSec = ev.StartSec + curve[pi].OffsetSec;
                double px = r.X + (ptSec - tMin) / RollWindowSec * r.Width;
                double py = bottom - Math.Clamp((curve[pi].PitchFloat - _pitchLo) / span, 0, 1) * (bottom - top);
                pitchPts[pi] = new RollPitchPoint((float)px, (float)py);
            }
        }
        list.Add(new RollNote((float)x0, (float)x1, (float)y, col, ev.StartSec <= _t && _t <= ev.EndSec && !muted, colorIdx, pitchPts));
    }

    private static string FormatSidInstTag(PreviewNoteEvent ev)
    {
        if (ev.SidInstId > 0)
        {
            string name = (ev.SidInstName ?? "").Trim();
            string baseTag = name.Length > 0 ? $"#{ev.SidInstId:D2} {name}" : $"#{ev.SidInstId:D2}";
            return PreviewAudioService.TryGetSubInstrumentParent(ev.SidInstId, out _, out _)
                ? $"↳ {baseTag}"
                : baseTag;
        }
        return FormatWave(ev.WaveMask);
    }

    private readonly Dictionary<Color, IBrush> _brushes = new();

    private IBrush Brush(Color c)
    {
        if (!_brushes.TryGetValue(c, out var b))
        {
            if (_brushes.Count > 64) _brushes.Clear();
            _brushes[c] = b = new ImmutableSolidColorBrush(c);
        }
        return b;
    }
}
