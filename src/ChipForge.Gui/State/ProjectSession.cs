using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Core.Accompaniment;
using ChipForge.Core.SidFont;

namespace ChipForge.Gui.State;

public sealed record AccompanimentStyleOption(string Id, string DisplayName, string Description);

/// <summary>
/// Single source of truth for the whole project: conversion options, hardware setup, metadata,
/// MIDI track overrides and the strophe/accompaniment plan. Every view binds to this object,
/// so edits take effect immediately (no "apply" step between windows anymore).
/// Combo-backed options are stored as indices to stay compatible with the persisted settings format.
/// </summary>
public sealed partial class ProjectSession : ObservableObject
{
    public const string PresetStandard = "standard";
    public const string PresetMulti2 = "multi2";
    public const string PresetMulti3 = "multi3";
    public const string PresetRomBudget = "rom_budget";

    private bool _suspendOptionEvents;
    private bool _applyingPreset;
    private bool _arrangementEdited;
    private bool _autoSaveDirty;
    private int _planRequestId;
    private string? _activeProjectCreatedUtc;
    private readonly DispatcherTimer _autoSaveTimer;
    private readonly ConditionalWeakTable<SubtuneEntry, MutableArrangementData> _subtuneMutableArrangements = new();

    public ProjectSession()
    {
        RebuildStyleOptions();
        Loc.Instance.PropertyChanged += OnLocPropertyChanged;
        OptionsChanged += () =>
        {
            if (!IsLoadingProject && HasActiveSong && (HasUnsavedChanges || TrackerOverrides.Count > 0))
                _autoSaveDirty = true;
        };
        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        _autoSaveTimer.Tick += (_, _) =>
        {
            if (!IsSecondaryInstance && _autoSaveDirty && HasActiveSong && (HasUnsavedChanges || TrackerOverrides.Count > 0))
                SaveAutoSaveSnapshot();
        };
        _autoSaveTimer.Start();
    }

    private void OnLocPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]"))
            return;

        RebuildStyleOptions(keepSelection: true);
        OnPropertyChanged(nameof(MultispeedLabel));
        OnPropertyChanged(nameof(SoundFontLabel));
        OnPropertyChanged(nameof(HardwareRasterWarningText));
        if (LoadedSidFile is { } sid)
            MidiInfo = FormatSidFileInfo(sid);
        else if (StandaloneSong is { } s)
            MidiInfo = string.IsNullOrWhiteSpace(s.ImportedSngPath)
                ? FormatStandaloneMidiInfo(s)
                : FormatImportedSngMidiInfo(s);
        else if (MidiStats is { } ms)
            MidiInfo = ms.ToString();
    }

    internal string FormatSidFileInfo(SidFileSpec spec)
    {
        string clockLabel = VideoStandardIndex == 1 ? "NTSC" : "PAL";
        string durLabel = TimeSpan.FromSeconds(spec.DurationSec).ToString(@"m\:ss", Loc.Instance.CurrentCulture);
        return Loc.Format("SidInfoFmt", spec.Format, spec.Version, spec.NumSids, clockLabel, spec.SubtuneCount, durLabel);
    }

    public bool IsSecondaryInstance { get; set; }

    public void ClearDirty()
    {
        HasUnsavedChanges = false;
        _autoSaveDirty = false;
        if (!IsSecondaryInstance)
            DeleteAutoSaveFile();
    }

    public void MarkDirty()
    {
        if (HasActiveSong && !IsSidFileMode)
        {
            HasUnsavedChanges = true;
            _autoSaveDirty = true;
        }
    }

    internal void MarkAutoSaveDirty()
    {
        if (HasActiveSong)
            _autoSaveDirty = true;
    }

    public static void DeleteAutoSaveFile()
    {
        try
        {
            if (File.Exists(AutoSavePath))
                File.Delete(AutoSavePath);
        }
        catch
        {
            // Best-effort cleanup of autosave file.
        }
    }

    public void Shutdown()
    {
        _autoSaveTimer.Stop();
        Loc.Instance.PropertyChanged -= OnLocPropertyChanged;
        if (IsSecondaryInstance)
            return;
        if (_autoSaveDirty && HasActiveSong && (HasUnsavedChanges || TrackerOverrides.Count > 0))
            SaveAutoSaveSnapshot();
        else if (!HasUnsavedChanges)
            DeleteAutoSaveFile();
    }

    /// <summary>Raised whenever a conversion-relevant option changes (drives CLI preview, custom-preset detection, settings save).</summary>
    public event Action? OptionsChanged;
    /// <summary>Raised after a MIDI file was (re)loaded and track/plan data is available.</summary>
    public event Action? MidiLoaded;
    /// <summary>Raised when the strophe plan instance was replaced (regenerated / loaded).</summary>
    public event Action? StrophePlanReplaced;
    /// <summary>Raised when track overrides changed (mute/solo/program/role).</summary>
    public event Action? TracksChanged;
    /// <summary>Informational messages for the console (e.g. preset applied, drop handled).</summary>
    public event Action<string>? Message;
    /// <summary>Toast/status notice raised for user-facing warnings or blocked actions.</summary>
    public event Action<string>? StatusNoticeRequested;
    /// <summary>Raised after a <c>.chipforge</c> project has been loaded.</summary>
    public event Action? ProjectLoaded;
    /// <summary>Raised after a tracker state snapshot is restored by Undo/Redo.</summary>
    public event Action<TrackerStateSnapshot>? TrackerStateRestored;
    internal void NotifyMessage(string text) => Message?.Invoke(text);

    /// <summary>Raises a user-facing status/toast notice and logs it to the session message stream.</summary>
    public void NotifyStatus(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        Message?.Invoke(text);
        StatusNoticeRequested?.Invoke(text);
    }

    public UndoHistoryService UndoHistory { get; } = new();
    internal Func<(int Row, int Channel)>? CaptureTrackerCursor { get; set; }
    internal Func<bool>? ShouldDeferChannelShrink { get; set; }
    internal MutableArrangementData? TrackerBaselineArrangement { get; set; }

    private int _sidReductionPromptSuppressDepth;
    internal bool IsSidReductionPromptSuppressed => _sidReductionPromptSuppressDepth > 0;

    /// <summary>Temporarily suppresses destructive SID-count reduction prompts while replacing the active song.</summary>
    internal IDisposable SuppressSidReductionPrompt()
    {
        _sidReductionPromptSuppressDepth++;
        return new SidReductionPromptSuppressionScope(this);
    }

    private sealed class SidReductionPromptSuppressionScope(ProjectSession owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner._sidReductionPromptSuppressDepth = Math.Max(0, owner._sidReductionPromptSuppressDepth - 1);
        }
    }

    // ───────────────────────────── Input / Output ─────────────────────────────

    [ObservableProperty] private bool _hasUnsavedChanges;
    [ObservableProperty] private string? _activeProjectPath;
    [ObservableProperty] private string _inputPath = "";
    [ObservableProperty] private string _outputPath = "";
    [ObservableProperty] private bool _recursive;
    [ObservableProperty] private bool _isBatch;
    [ObservableProperty] private string? _midiInfo;
    [ObservableProperty] private MidiFileStats? _midiStats;
    public string? MissingProjectSourcePath { get; internal set; }
    public int SavedActiveWorkspace { get; set; }
    public double SavedLoopStartSec { get; set; }
    public double SavedLoopEndSec { get; set; }
    internal Func<(int ActiveWorkspace, double LoopStartSec, double LoopEndSec)>? CaptureUiState { get; set; }

    // ───────────────────────────── Hardware ─────────────────────────────
    private static readonly PropertyChangedEventArgs NumSidsIndexChangedArgs = new(nameof(NumSidsIndex));
    private int _numSidsIndex;          // 0..2 → 1..3 SIDs
    public int NumSidsIndex
    {
        get => _numSidsIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, 2);
            if (clamped == _numSidsIndex)
                return;
            if (clamped == 2 && !_loadingProject && Subtunes.Count > Gt2Constants.MaxSubtunes / 2)
            {
                string msg = Loc.Format("TripleSidSubtuneLimitBlocked", Gt2Constants.MaxSubtunes / 2, Subtunes.Count);
                NotifyMessage(msg);
                StatusNoticeRequested?.Invoke(msg);
                // Notify UI bindings directly without re-entering ProjectSession.OnPropertyChanged (avoids SyncArrangementChannelsForNumSids / RegenerateDefaultPlanAsync / OptionsChanged).
                base.OnPropertyChanged(NumSidsIndexChangedArgs);
                Dispatcher.UIThread.Post(() => base.OnPropertyChanged(NumSidsIndexChangedArgs));
                return;
            }
            SetProperty(ref _numSidsIndex, clamped);
        }
    }
    [ObservableProperty] private int _sid1ModelIndex;        // 0 = 8580, 1 = 6581
    [ObservableProperty] private int _sid2ModelIndex;
    [ObservableProperty] private int _sid3ModelIndex;
    [ObservableProperty] private string _sid2Address = "$D420";
    [ObservableProperty] private int _stereoStageIndex;      // orchestral, spectral
    [ObservableProperty] private int _viceStereoModeIndex;   // 0 = Mono, 1 = VICE Stereo (100/0), 2 = Headphone Crossfeed (85/25)

    public bool IsViceStereoActive => ViceStereoModeIndex > 0;
    public string ViceStereoLabel => ViceStereoModeIndex switch
    {
        1 => Loc.Instance["ViceStereoBtn"],
        2 => Loc.Instance["ViceStereoHeadphone"],
        _ => Loc.Instance["ViceStereoMono"]
    };

    public void CycleViceStereoMode() => ViceStereoModeIndex = (ViceStereoModeIndex + 1) % 3;
    [ObservableProperty] private int _multispeed = 4;        // 0 = 0.5x .. 16
    [ObservableProperty] private int _videoStandardIndex;    // PAL, NTSC
    [ObservableProperty] private string _maxRamBytesText = "";
    [ObservableProperty] private bool _noMasterVol;
    [ObservableProperty] private bool _layering = true;

    // ───────────────────────────── Metadata ─────────────────────────────
    [ObservableProperty] private string _songTitle = "";
    [ObservableProperty] private string _author = "";
    [ObservableProperty] private string _copyright = "";

    // ───────────────────────────── Arrangement / Audio ─────────────────────────────
    [ObservableProperty] private int _voiceAllocIndex;       // auto, fixed, poly
    [ObservableProperty] private int _arpeggioPolicyIndex;   // auto, classic, piano, roll, off
    [ObservableProperty] private bool _normalizeLufs;        // ITU-R BS.1770-4 -14 LUFS playback & WAV export
    [ObservableProperty] private int _reverbIndex;           // Auto, On, Off
    [ObservableProperty] private int _audibilityIndex;       // conservative, relaxed
    [ObservableProperty] private string _tempoText = "";
    private int _strophesIndex; // 0 = Auto, 1 = Off, 2..6
    public int StrophesIndex
    {
        get => _strophesIndex;
        set
        {
            if (value < 0) return;
            SetProperty(ref _strophesIndex, value);
        }
    }

    private static readonly System.ComponentModel.PropertyChangedEventArgs StrophesIndexChangedArgs = new(nameof(StrophesIndex));

    internal void RefreshStrophesIndexBinding() =>
        base.OnPropertyChanged(StrophesIndexChangedArgs);
    [ObservableProperty] private int _accompanyModeIndex;    // Auto, On, Off
    [ObservableProperty] private int _accompanyStyleIndex;
    [ObservableProperty] private bool _fidelityReport = true;

    // ───────────────────────────── Autotune / DSP / SidFont ─────────────────────────────
    [ObservableProperty] private bool _autotune;
    [ObservableProperty] private bool _useSidFont = true;
    [ObservableProperty] private bool _embedSourceMidi = true;
    [ObservableProperty] private bool _autoGenerateArrangementOnLoad;
    [ObservableProperty] private bool _autotuneAlways;
    [ObservableProperty] private string _soundFontPath = "";
    [ObservableProperty] private double _brightness;
    [ObservableProperty] private int _filterRoutingIndex;    // auto, separate, all

    /// <summary>Live in-process SidFont stack synced from <c>SidFontViewModel</c> (runtime only).</summary>
    public SidFontStack? ActiveSidFontStack { get; set; }
    /// <summary>Semicolon-separated paths of loaded <c>.sidfont</c> packs for CLI preview and fallback.</summary>
    public string? ActiveSidFontPaths { get; set; }
    /// <summary>Original audio source path when imported via Audio2Sid.</summary>
    public string? SourceAudioPath { get; private set; }
    /// <summary>Isolated original-audio reference snippets extracted by Audio2Sid.</summary>
    public ChipForge.Core.Audio2Sid.AudioRefMap? ActiveAudioRefMap { get; internal set; }
    /// <summary>Path to <c>audio_refs.json</c> for Audio2Sid conversion.</summary>
    public string? ActiveAudioRefMapPath { get; internal set; }

    // ───────────────────────────── External tools ─────────────────────────────
    [ObservableProperty] private string _gt2RelocPath = "";
    [ObservableProperty] private string _zx02Path = "";
    [ObservableProperty] private string _vsidPath = "";
    [ObservableProperty] private string _gt2ExePath = "";
    [ObservableProperty] private string _ultimate64Host = "";

    // ───────────────────────────── Presets ─────────────────────────────
    [ObservableProperty] private string? _activePresetKey = PresetStandard;

    // ───────────────────────────── Project data ─────────────────────────────
    [ObservableProperty] private bool _isPlanBusy;

    public ObservableCollection<AccompanimentStyleOption> StyleOptions { get; } = [];
    public List<MidiTrackSummary> TrackSummaries { get; internal set; } = [];
    public List<TrackOverride> TrackOverrides { get; internal set; } = [];
    public List<StrophePlanEntry> StrophePlan { get; internal set; } = [];
    public List<TrackerCellOverride> TrackerOverrides { get; internal set; } = [];
    public int?[] ChannelPatternLens { get; private set; } = new int?[9];
    public int?[]? SnapshotChannelPatternLens() => ChannelPatternLens.Any(x => x is not null) ? ChannelPatternLens.ToArray() : null;
    public List<TrackerBookmark> TrackerBookmarks { get; internal set; } = [];
    public List<ChordTrackEntry> ChordTrack { get; internal set; } = [];
    public List<SubtuneEntry> Subtunes { get; internal set; } = [new SubtuneEntry { Name = "00 Main" }];
    public int ActiveSubtuneIndex { get; internal set; }
    public StandaloneSongSpec? StandaloneSong { get; internal set; }
    public MutableArrangementData? MutableArrangement { get; set; }
    public bool BypassTrackerEdits { get; set; }

    public bool HasMidi => !IsBatch
        && !IsSidFileMode
        && !IsSidFileExtension(InputPath)
        && !string.Equals(Path.GetExtension((InputPath ?? "").Trim()), ".sng", StringComparison.OrdinalIgnoreCase)
        && File.Exists(InputPath?.Trim() ?? "");
    public bool IsStandaloneMode => StandaloneSong is not null;
    public bool IsSidFileMode => LoadedSidFile is not null;
    public bool HasActiveSong => HasMidi || IsStandaloneMode || IsSidFileMode;
    public string MidiFileName => HasMidi
        ? Path.GetFileName((InputPath ?? "").Trim())
        : IsSidFileMode
            ? (string.IsNullOrWhiteSpace(SongTitle) ? Path.GetFileName(LoadedSidFile!.Path) : SongTitle)
            : (IsStandaloneMode ? (string.IsNullOrWhiteSpace(SongTitle) ? Loc.Instance["StandaloneNewSongTitle"] : SongTitle) : "");

    public static bool IsSidFileExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path.Trim());
        return ext.Equals(".sid", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".psid", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".rsid", StringComparison.OrdinalIgnoreCase);
    }

    [ObservableProperty] private SidFileSpec? _loadedSidFile;
    public int NumSids => Math.Clamp(NumSidsIndex + 1, 1, 3);
    public bool IsMultiSid => NumSids >= 2;
    public bool IsTripleSid => NumSids >= 3;
    public bool Is6581 => Sid1ModelIndex == 1;
    public int VoiceCount => NumSids * 3;
    public string MultispeedLabel => Multispeed == 0
        ? $"{0.5.ToString("0.#", Loc.Instance.CurrentCulture)}× · {BaseHz / 2} Hz"
        : $"{Multispeed}× · {Multispeed * BaseHz} Hz";
    public bool IsHardwareRasterWarningSevere => NumSids >= 3 && Multispeed >= 4;
    public bool HasHardwareRasterWarning =>
        IsHardwareRasterWarningSevere || (NumSids == 2 && Multispeed >= 4) || (NumSids >= 3 && Multispeed >= 2);
    public string HardwareRasterWarningText => IsHardwareRasterWarningSevere
        ? Loc.Instance["HardwareRasterWarn3Sid4x"]
        : HasHardwareRasterWarning
            ? Loc.Instance["HardwareRasterNote2Sid4x"]
            : string.Empty;
    private int BaseHz => VideoStandardIndex == 1 ? 60 : 50;
    public bool HasSoundFont => !string.IsNullOrWhiteSpace(SoundFontPath) && File.Exists(SoundFontPath);
    public string SoundFontLabel => HasSoundFont ? Path.GetFileName(SoundFontPath) : Loc.Instance["Sf2Fallback"];
    public int? MaxRamBytes => int.TryParse(MaxRamBytesText?.Trim(), out var v) && v > 0 ? v : null;
    public int? StrophesValue => StrophesIndex is >= 1 and <= 6 ? StrophesIndex : null;
    public bool ArrangementEdited => _arrangementEdited;

    public static string ModelName(int idx) => idx == 1 ? "6581" : "8580";

    /// <summary>Compact one-line hardware summary for the header chip, e.g. "2× 8580/6581 · PAL · 1×".</summary>
    public string HardwareSummary
    {
        get
        {
            string models = NumSids switch
            {
                2 => $"{ModelName(Sid1ModelIndex)}/{ModelName(Sid2ModelIndex)}",
                3 => $"{ModelName(Sid1ModelIndex)}/{ModelName(Sid2ModelIndex)}/{ModelName(Sid3ModelIndex)}",
                _ => ModelName(Sid1ModelIndex),
            };
            string tv = VideoStandardIndex == 1 ? "NTSC" : "PAL";
            string ms = Multispeed == 0 ? "½×" : $"{Multispeed}×";
            return $"{NumSids}× {models} · {tv} · {ms}";
        }
    }

    // ───────────────────────────── Change plumbing ─────────────────────────────

    private static readonly HashSet<string> NonOptionProps =
    [
        nameof(MidiInfo), nameof(MidiStats), nameof(IsBatch), nameof(ActivePresetKey), nameof(IsPlanBusy), nameof(HasUnsavedChanges), nameof(ActiveProjectPath), nameof(NormalizeLufs), nameof(LoadedSidFile),
    ];

    private static readonly HashSet<string> PresetNeutralProps =
    [
        nameof(InputPath), nameof(OutputPath), nameof(Recursive), nameof(SongTitle), nameof(Author), nameof(Copyright),
        nameof(Gt2RelocPath), nameof(Zx02Path), nameof(VsidPath), nameof(Gt2ExePath), nameof(Ultimate64Host),
        nameof(SoundFontPath), nameof(TempoText), nameof(StrophesIndex), nameof(Sid2Address),
        nameof(UseSidFont), nameof(AutotuneAlways), nameof(NormalizeLufs), nameof(LoadedSidFile),
    ];

    private static readonly HashSet<string> PlanAffectingProps =
    [
        nameof(StrophesIndex), nameof(AccompanyModeIndex), nameof(AccompanyStyleIndex), nameof(NumSidsIndex),
    ];

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        string name = e.PropertyName ?? "";

        switch (name)
        {
            case nameof(LoadedSidFile):
                OnPropertyChanged(nameof(IsSidFileMode));
                OnPropertyChanged(nameof(HasMidi));
                OnPropertyChanged(nameof(HasActiveSong));
                OnPropertyChanged(nameof(MidiFileName));
                break;
            case nameof(InputPath):
                OnInputPathUpdated();
                break;
            case nameof(NumSidsIndex):
                SyncArrangementChannelsForNumSids(pruneExtraChannels: !(ShouldDeferChannelShrink?.Invoke() ?? false));
                OnPropertyChanged(nameof(NumSids));
                OnPropertyChanged(nameof(MaxSubtuneCount));
                OnPropertyChanged(nameof(IsMultiSid));
                OnPropertyChanged(nameof(IsTripleSid));
                OnPropertyChanged(nameof(VoiceCount));
                OnPropertyChanged(nameof(HardwareSummary));
                OnPropertyChanged(nameof(IsHardwareRasterWarningSevere));
                OnPropertyChanged(nameof(HasHardwareRasterWarning));
                OnPropertyChanged(nameof(HardwareRasterWarningText));
                break;
            case nameof(ViceStereoModeIndex):
                OnPropertyChanged(nameof(IsViceStereoActive));
                OnPropertyChanged(nameof(ViceStereoLabel));
                break;
            case nameof(Sid1ModelIndex):
                OnPropertyChanged(nameof(Is6581));
                OnPropertyChanged(nameof(HardwareSummary));
                break;
            case nameof(Sid2ModelIndex) or nameof(Sid3ModelIndex):
                OnPropertyChanged(nameof(HardwareSummary));
                break;
            case nameof(Multispeed) or nameof(VideoStandardIndex):
                OnPropertyChanged(nameof(MultispeedLabel));
                OnPropertyChanged(nameof(HardwareSummary));
                OnPropertyChanged(nameof(IsHardwareRasterWarningSevere));
                OnPropertyChanged(nameof(HasHardwareRasterWarning));
                OnPropertyChanged(nameof(HardwareRasterWarningText));
                break;
            case nameof(SoundFontPath):
                OnPropertyChanged(nameof(HasSoundFont));
                OnPropertyChanged(nameof(SoundFontLabel));
                break;
            case nameof(MaxRamBytesText):
                OnPropertyChanged(nameof(MaxRamBytes));
                break;
            case nameof(StrophesIndex):
                OnPropertyChanged(nameof(StrophesValue));
                break;
        }

        if (_suspendOptionEvents || NonOptionProps.Contains(name) || name is nameof(NumSids) or nameof(MaxSubtuneCount) or nameof(IsMultiSid)
            or nameof(IsTripleSid) or nameof(VoiceCount) or nameof(HardwareSummary) or nameof(Is6581)
            or nameof(MultispeedLabel) or nameof(IsHardwareRasterWarningSevere) or nameof(HasHardwareRasterWarning)
            or nameof(HardwareRasterWarningText) or nameof(HasSoundFont) or nameof(SoundFontLabel) or nameof(MaxRamBytes)
            or nameof(StrophesValue) or nameof(HasMidi) or nameof(MidiFileName))
            return;

        if (!_applyingPreset && !PresetNeutralProps.Contains(name))
            ActivePresetKey = null;

        if (PlanAffectingProps.Contains(name) && !_arrangementEdited && AutoGenerateArrangementOnLoad)
            RegenerateDefaultPlanAsync(markEdited: false).FireAndForget(context: "Session");

        OptionsChanged?.Invoke();
    }

    /// <summary>Runs <paramref name="action"/> without firing option/preset events (used for settings load & presets).</summary>
    public void Batch(Action action)
    {
        bool prev = _suspendOptionEvents;
        _suspendOptionEvents = true;
        try { action(); }
        finally { _suspendOptionEvents = prev; }
        OptionsChanged?.Invoke();
    }

    // ───────────────────────────── Accompaniment styles ─────────────────────────────

    private void RebuildStyleOptions(bool keepSelection = false)
    {
        string? prevId = keepSelection && AccompanyStyleIndex >= 0 && AccompanyStyleIndex < StyleOptions.Count
            ? StyleOptions[AccompanyStyleIndex].Id
            : null;
        bool prev = _suspendOptionEvents;
        _suspendOptionEvents = true;
        try
        {
            StyleOptions.Clear();
            StyleOptions.Add(new AccompanimentStyleOption("auto", Loc.Instance["AutoStyleName"], Loc.Instance["AutoStyleDesc"]));
            foreach (var style in AccompanimentStyleRegistry.CreateDefault().Styles)
                StyleOptions.Add(new AccompanimentStyleOption(style.Id, style.DisplayName, style.Description));
            int idx = prevId is null ? 0 : Math.Max(0, StyleOptions.ToList().FindIndex(s => s.Id == prevId));
            AccompanyStyleIndex = -1;
            AccompanyStyleIndex = idx;
        }
        finally { _suspendOptionEvents = prev; }
    }

    public string AccompanyStyleId =>
        AccompanyStyleIndex >= 0 && AccompanyStyleIndex < StyleOptions.Count ? StyleOptions[AccompanyStyleIndex].Id : "auto";

    public void SelectAccompanyStyleById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        int idx = StyleOptions.ToList().FindIndex(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) AccompanyStyleIndex = idx;
    }

    // ───────────────────────────── Presets ─────────────────────────────

    public void ApplyPreset(string key)
    {
        _applyingPreset = true;
        try
        {
            switch (key)
            {
                case PresetStandard:
                    Sid1ModelIndex = 0; NumSidsIndex = 0; Multispeed = 4; MaxRamBytesText = ""; NoMasterVol = false;
                    AccompanyModeIndex = 0; AccompanyStyleIndex = 0;
                    break;
                case PresetMulti2:
                    Sid1ModelIndex = 0; Sid2ModelIndex = 0; NumSidsIndex = 1; Sid2Address = "$D420"; Multispeed = 4;
                    MaxRamBytesText = ""; NoMasterVol = false; AccompanyModeIndex = 0;
                    break;
                case PresetMulti3:
                    if (Subtunes.Count > Gt2Constants.MaxSubtunes / 2)
                    {
                        string msg = Loc.Format("TripleSidSubtuneLimitBlocked", Gt2Constants.MaxSubtunes / 2, Subtunes.Count);
                        NotifyMessage(msg);
                        StatusNoticeRequested?.Invoke(msg);
                        return;
                    }
                    Sid1ModelIndex = 0; Sid2ModelIndex = 0; Sid3ModelIndex = 0; NumSidsIndex = 2; Sid2Address = "$D420";
                    Multispeed = 4; MaxRamBytesText = ""; NoMasterVol = false; AccompanyModeIndex = 0;
                    break;
                case PresetRomBudget:
                    Sid1ModelIndex = 0; NumSidsIndex = 0; Multispeed = 1; MaxRamBytesText = "5120"; NoMasterVol = true;
                    FidelityReport = true; AccompanyModeIndex = 0;
                    break;
                default:
                    return;
            }
            ActivePresetKey = key;
        }
        finally { _applyingPreset = false; }
        Message?.Invoke($"[Preset] {Loc.Instance["PresetApplied"]}: {PresetDisplayName(key)}");
        OptionsChanged?.Invoke();
    }

    public static string PresetDisplayName(string? key) => key switch
    {
        PresetStandard => Loc.Instance["PresetStandard1Sid"],
        PresetMulti2 => Loc.Instance["PresetMultiSid2"],
        PresetMulti3 => Loc.Instance["PresetMultiSid3"],
        PresetRomBudget => Loc.Instance["PresetRomBudget"],
        _ => Loc.Instance["PresetCustom"],
    };

    // ───────────────────────────── MIDI loading ─────────────────────────────

    /// <summary>Sets a single MIDI file as input and derives the .sng output path.</summary>
    public void SetMidiInput(string midiPath)
    {
        UndoHistory.Clear();
        TrackerBaselineArrangement = null;
        PreviewAudioService.ClearMixOptimizationOverlay();
        ActiveProjectPath = null;
        _activeProjectCreatedUtc = null;
        MissingProjectSourcePath = null;
        SourceAudioPath = null;
        ActiveAudioRefMap = null;
        ActiveAudioRefMapPath = null;
        InputPath = midiPath;
        OutputPath = Path.ChangeExtension(midiPath, ".sng");
    }

    /// <summary>Sets an Audio2Sid-extracted MIDI + AudioRefMap as input, keeping the .sng output next to the source audio.</summary>
    public void SetAudioExtractedInput(
        string sourceAudioPath,
        string transcribedMidiPath,
        ChipForge.Core.Audio2Sid.AudioRefMap? refMap,
        string? refMapPath)
    {
        UndoHistory.Clear();
        TrackerBaselineArrangement = null;
        PreviewAudioService.ClearMixOptimizationOverlay();
        ActiveProjectPath = null;
        _activeProjectCreatedUtc = null;
        MissingProjectSourcePath = null;
        SourceAudioPath = sourceAudioPath;
        ActiveAudioRefMap = refMap;
        ActiveAudioRefMapPath = refMapPath;
        InputPath = transcribedMidiPath;
        OutputPath = Path.ChangeExtension(sourceAudioPath, ".sng");
        Autotune = true;
    }

    /// <summary>Sets a batch folder as input (output defaults to the same folder).</summary>
    public void SetBatchInput(string folder)
    {
        UndoHistory.Clear();
        TrackerBaselineArrangement = null;
        ActiveProjectPath = null;
        _activeProjectCreatedUtc = null;
        MissingProjectSourcePath = null;
        LoadedSidFile = null;
        InputPath = folder;
        OutputPath = folder;
    }

    private int _inputUpdateSeq;
    private bool _suppressInputPathUpdate;

    internal void SetInputPathSilent(string value)
    {
        if (string.Equals(InputPath, value, StringComparison.Ordinal))
            return;
        _suppressInputPathUpdate = true;
        try
        {
            InputPath = value;
        }
        finally
        {
            _suppressInputPathUpdate = false;
        }
    }

    private void OnInputPathUpdated()
    {
        if (_suppressInputPathUpdate)
            return;
        int seq = ++_inputUpdateSeq;
        string path = InputPath?.Trim() ?? "";
        if (!string.IsNullOrEmpty(path)
            && File.Exists(path)
            && Path.GetExtension(path).Equals(".sng", StringComparison.OrdinalIgnoreCase))
        {
            IsBatch = false;
            OnPropertyChanged(nameof(HasMidi));
            OnPropertyChanged(nameof(IsStandaloneMode));
            OnPropertyChanged(nameof(HasActiveSong));
            OnPropertyChanged(nameof(MidiFileName));
            Dispatcher.UIThread.Post(() =>
            {
                if (seq != _inputUpdateSeq || !string.Equals(InputPath?.Trim(), path, StringComparison.OrdinalIgnoreCase))
                    return;
                try
                {
                    LoadSngFile(path);
                }
                catch (Exception ex)
                {
                    Message?.Invoke($"ERROR loading .sng '{Path.GetFileName(path)}': {ex.Message}");
                    if (seq == _inputUpdateSeq && string.Equals(InputPath?.Trim(), path, StringComparison.OrdinalIgnoreCase))
                        InputPath = "";
                }
            });
            return;
        }
        if (!string.IsNullOrEmpty(path) && IsSidFileExtension(path) && File.Exists(path))
        {
            long sidSeq = _inputUpdateSeq;
            IsBatch = false;
            OnPropertyChanged(nameof(HasMidi));
            OnPropertyChanged(nameof(IsStandaloneMode));
            OnPropertyChanged(nameof(IsSidFileMode));
            OnPropertyChanged(nameof(HasActiveSong));
            OnPropertyChanged(nameof(MidiFileName));
            Dispatcher.UIThread.Post(() =>
            {
                if (sidSeq != _inputUpdateSeq || !string.Equals(InputPath?.Trim(), path, StringComparison.OrdinalIgnoreCase))
                    return;
                try
                {
                    LoadSidFile(path);
                }
                catch (Exception ex)
                {
                    Message?.Invoke($"ERROR loading .sid '{Path.GetFileName(path)}': {ex.Message}");
                    if (sidSeq == _inputUpdateSeq && string.Equals(InputPath?.Trim(), path, StringComparison.OrdinalIgnoreCase))
                        InputPath = "";
                }
            });
            return;
        }
        IsBatch = !string.IsNullOrEmpty(path) && Directory.Exists(path);
        OnPropertyChanged(nameof(HasMidi));
        OnPropertyChanged(nameof(IsStandaloneMode));
        OnPropertyChanged(nameof(HasActiveSong));
        OnPropertyChanged(nameof(MidiFileName));
        LoadMidiData(path);
    }

    // ───────────────────────────── Project files (.chipforge) ─────────────────────────────

    public static string AutoSavePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChipForge", "autosave.chipforge");

    public static IReadOnlyList<string> GetBundledExamplePaths()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "Examples");
        if (!Directory.Exists(dir))
            return [];
        return Directory.EnumerateFiles(dir, "*.*", SearchOption.TopDirectoryOnly)
            .Where(p => Path.GetExtension(p).Equals(".chipforge", StringComparison.OrdinalIgnoreCase)
                     || Path.GetExtension(p).Equals(".sng", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => Path.GetExtension(p).Equals(".sng", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string FormatExampleDisplayName(string path)
    {
        string name = Path.GetFileName(path);
        return name.ToLowerInvariant() switch
        {
            "cyber_arp_1sid.chipforge" => "Cyber Arp (1-SID)",
            "midnight_pulse_2sid.chipforge" => "Midnight Pulse (2-SID)",
            "chiptune_march.sng" => "Chiptune March (.sng)",
            _ => Path.GetFileNameWithoutExtension(name).Replace('_', ' '),
        };
    }

    public static string ProjectSourceCacheDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChipForge", "project_cache");

    public bool HasAutoSaveRecovery => !IsSecondaryInstance && File.Exists(AutoSavePath);

    public void SaveAutoSaveSnapshot() => ProjectPersistenceService.SaveAutoSaveSnapshot(this);

    public bool TryRestoreAutoSave() => ProjectPersistenceService.TryRestoreAutoSave(this);

    private bool _loadingProject;
    internal bool IsLoadingProject => _loadingProject;
    internal string? ActiveProjectCreatedUtc { get => _activeProjectCreatedUtc; set => _activeProjectCreatedUtc = value; }
    internal void ClearAutoSaveDirty() => _autoSaveDirty = false;
    internal void BumpPlanRequestId() => _planRequestId++;
    internal void SetArrangementEditedFlag(bool edited) => _arrangementEdited = edited;
    internal void NotifyStrophePlanReplaced() => StrophePlanReplaced?.Invoke();
    internal void CacheSubtuneMutableArrangement(SubtuneEntry sub, MutableArrangementData arr) => _subtuneMutableArrangements.AddOrUpdate(sub, arr);

    internal void MaterializeCachedSubtuneArrangements()
    {
        foreach (var sub in Subtunes)
        {
            if (sub.StandaloneSong is null
                && sub.MutableArrangement is null
                && _subtuneMutableArrangements.TryGetValue(sub, out var cachedArr))
            {
                sub.MutableArrangement = cachedArr.Clone();
            }
        }
    }

    internal void ResetTransientStateForLoad()
    {
        UndoHistory.Clear();
        TrackerBaselineArrangement = null;
        _planRequestId++;
        IsPlanBusy = false;
        PreviewAudioService.ClearSidInstruments();
        InputPath = "";
        OutputPath = "";
        SoundFontPath = "";
        StandaloneSong = null;
        LoadedSidFile = null;
        SourceAudioPath = null;
        ActiveAudioRefMap = null;
        ActiveAudioRefMapPath = null;
        MissingProjectSourcePath = null;
        MidiStats = null;
        MidiInfo = null;
        TrackSummaries = [];
        TrackOverrides = [];
        StrophePlan = [];
        TrackerOverrides = [];
        TrackerBookmarks = [];
        ChordTrack = [];
        Subtunes = [new SubtuneEntry { Name = "00 Main" }];
        _subtuneMutableArrangements.Clear();
        ActiveSubtuneIndex = 0;
        SavedActiveWorkspace = 0;
        SavedLoopStartSec = 0;
        SavedLoopEndSec = 0;
    }

    internal void RunUnderProjectLoad(Action restoreOptions, Action applyArrangementAndTracker)
    {
        _suspendOptionEvents = true;
        _loadingProject = true;
        try
        {
            try { restoreOptions(); }
            finally { _suspendOptionEvents = false; }
            applyArrangementAndTracker();
        }
        finally
        {
            _loadingProject = false;
        }
    }

    internal void NotifyLoadedSubtuneAndMode()
    {
        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        OnPropertyChanged(nameof(IsStandaloneMode));
        OnPropertyChanged(nameof(HasActiveSong));
        OnPropertyChanged(nameof(MidiFileName));
    }

    internal void RaiseProjectLoadedSignals()
    {
        TracksChanged?.Invoke();
        OptionsChanged?.Invoke();
        ProjectLoaded?.Invoke();
    }

    public void LoadProject(string path) => ProjectPersistenceService.LoadProject(this, path);

    public void SaveProject(string path) => ProjectPersistenceService.SaveProject(this, path);

    // ───────────────────────────── Options building ─────────────────────────────

    public bool TryBuildOptions(out ConversionOptions? options, out string? error)
    {
        options = null;
        error = null;

        int? maxRamBytes = null;
        var maxRamText = MaxRamBytesText?.Trim();
        if (!string.IsNullOrWhiteSpace(maxRamText))
        {
            if (!int.TryParse(maxRamText, out int parsedMaxRam) || parsedMaxRam <= 0)
            {
                error = $"Invalid Max RAM Bytes value '{maxRamText}'.";
                return false;
            }
            maxRamBytes = parsedMaxRam;
        }

        int? trackerTempo = null;
        var tempoText = TempoText?.Trim();
        if (!string.IsNullOrWhiteSpace(tempoText))
        {
            if (!int.TryParse(tempoText, out int parsedTempo) || parsedTempo <= 0)
            {
                error = $"Invalid Tempo Override value '{tempoText}'.";
                return false;
            }
            trackerTempo = parsedTempo;
        }

        var sid1 = OptionEnumExtensions.ParseSidChipModel(ModelName(Sid1ModelIndex));
        var sid2 = OptionEnumExtensions.ParseSidChipModel(ModelName(Sid2ModelIndex));
        var sid3 = OptionEnumExtensions.ParseSidChipModel(ModelName(Sid3ModelIndex));
        SidChipModel[]? sidModels = NumSids switch
        {
            2 => [sid1, sid2],
            3 => [sid1, sid2, sid3],
            _ => null
        };

        SaveCurrentToActiveSubtune();

        options = new ConversionOptions
        {
            MidiPath = InputPath?.Trim() ?? "",
            SongTitle = NullIfBlank(SongTitle),
            Author = NullIfBlank(Author),
            Copyright = NullIfBlank(Copyright),
            SidModel = sid1,
            SidModels = sidModels,
            NumSids = NumSids,
            Sid2Address = DualSid.DefaultSid2Address,
            StereoStage = StereoStageIndex == 1 ? StereoStageMode.Spectral : StereoStageMode.Orchestral,
            ViceStereoPreviewMode = ViceStereoModeIndex,
            Multispeed = Multispeed,
            TrackerTempo = trackerTempo,
            VoiceAlloc = VoiceAllocIndex switch { 1 => VoiceAllocationMode.Fixed, 2 => VoiceAllocationMode.Poly, _ => VoiceAllocationMode.Auto },
            ArpeggioPolicy = (ArpeggioPolicy)Math.Clamp(ArpeggioPolicyIndex, 0, 4),
            Reverb = ReverbIndex switch { 1 => true, 2 => false, _ => null },
            AudibilityMode = AudibilityIndex == 1 ? AudibilityMode.Relaxed : AudibilityMode.Conservative,
            Accompany = AccompanyModeIndex switch { 1 => AccompanimentMode.On, 2 => AccompanimentMode.Off, _ => AccompanimentMode.Auto },
            AccompanyStyle = AccompanyStyleId,
            Autotune = Autotune || ActiveAudioRefMap is not null,
            AutotuneAlways = AutotuneAlways,
            SidFontStack = UseSidFont && ActiveSidFontStack is { Packs.Count: > 0 } ? ActiveSidFontStack : null,
            SidFontPath = UseSidFont ? NullIfBlank(ActiveSidFontPaths) : null,
            AudioRefMap = ActiveAudioRefMap,
            AudioRefMapPath = ActiveAudioRefMapPath,
            SoundFontPath = NullIfBlank(SoundFontPath),
            Brightness = Math.Round(Brightness, 2),
            FilterRouting = (FilterRoutingMode)Math.Clamp(FilterRoutingIndex, 0, 2),
            Layering = Layering,
            MaxRamBytes = maxRamBytes,
            NoMasterVol = NoMasterVol,
            FidelityReport = FidelityReport,
            Gt2RelocPath = NullIfBlank(Gt2RelocPath),
            Zx02Path = NullIfBlank(Zx02Path),
            Strophes = StrophesValue,
            VideoStandard = VideoStandardIndex == 1 ? VideoStandard.Ntsc : VideoStandard.Pal,
            TrackOverrides = HasCustomTrackOverrides ? TrackOverrides.Select(t => t.Clone()).ToList() : null,
            StrophePlan = StrophePlan.Count > 0 ? StrophePlan.Select(s => s.Clone()).ToList() : null,
            TrackerOverrides = !BypassTrackerEdits && TrackerOverrides.Count > 0 ? TrackerOverrides.Select(o => o.Clone()).ToList() : null,
            ChannelPatternLens = SnapshotChannelPatternLens(),
            Subtunes = Subtunes.Count > 1 ? Subtunes.Select(s => s.Clone()).ToList() : null,
            StandaloneSong = StandaloneSong?.Clone(),
            SidFile = LoadedSidFile?.Clone(),
            MutableArrangement = MutableArrangement?.Clone(),
            CustomInstruments = !IsBatch && (IsStandaloneMode || PreviewAudioService.HasExportableCustomInstruments)
                ? PreviewAudioService.ExportProjectInstruments()
                : null,
        };
        return true;
    }

    /// <summary>
    /// Options for audio previews and plan generation. Never fails: invalid text fields fall back to defaults.
    /// Track overrides and the current plan are always included so the preview reflects the arrangement on screen.
    /// </summary>
    public ConversionOptions BuildPreviewOptions(bool includePlan = true)
    {
        SaveCurrentToActiveSubtune();
        if (!TryBuildOptions(out var opts, out _) || opts is null)
        {
            opts = new ConversionOptions
            {
                MidiPath = InputPath?.Trim() ?? "",
                SidModel = Is6581 ? SidChipModel.Mos6581 : SidChipModel.Mos8580,
                NumSids = NumSids,
                Multispeed = Multispeed,
                Autotune = Autotune,
                SoundFontPath = NullIfBlank(SoundFontPath),
                Brightness = Math.Round(Brightness, 2),
                FilterRouting = (FilterRoutingMode)Math.Clamp(FilterRoutingIndex, 0, 2),
                Strophes = StrophesValue,
            };
        }
        opts.TrackOverrides = TrackOverrides.Select(t => t.Clone()).ToList();
        opts.StrophePlan = includePlan && StrophePlan.Count > 0 ? StrophePlan.Select(s => s.Clone()).ToList() : null;
        opts.TrackerOverrides = !BypassTrackerEdits && TrackerOverrides.Count > 0 ? TrackerOverrides.Select(o => o.Clone()).ToList() : null;
        opts.ChannelPatternLens = SnapshotChannelPatternLens();
        opts.Subtunes = Subtunes.Count > 1 ? Subtunes.Select(s => s.Clone()).ToList() : null;
        opts.StandaloneSong = StandaloneSong?.Clone();
        opts.SidFile = LoadedSidFile?.Clone();
        opts.MutableArrangement = MutableArrangement?.Clone();
        return opts;
    }

    public static ConversionOptions CloneOptions(ConversionOptions src, string midiPath, string? sngPath) =>
        src.DeepClone() with { MidiPath = midiPath, SngPath = sngPath };

    // ───────────────────────────── CLI preview ─────────────────────────────

    public string BuildCliPreview() => CliPreviewBuilder.Build(this);

    // ───────────────────────────── Helpers ─────────────────────────────

    public static string QuoteArg(string val) => CliPreviewBuilder.QuoteArg(val);

    public static bool TryParseHexOrDec(string raw, out int value)
    {
        var s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        if (s.StartsWith('$'))
            return int.TryParse(s[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    public static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>Quick statistics of a MIDI file for the project info tiles.</summary>
public sealed record MidiFileStats(int Tracks, int Notes, double Bpm, int TimeSigNum, int TimeSigDen, double DurationSec)
{
    public string DurationText => $"{(int)(DurationSec / 60):D2}:{(int)(DurationSec % 60):D2}";
    public string BpmText => Bpm.ToString("F1", Loc.Instance.CurrentCulture);
    public string TimeSigText => $"{TimeSigNum}/{TimeSigDen}";

    public override string ToString() =>
        string.Create(Loc.Instance.CurrentCulture,
            $"MIDI: {Tracks} {Loc.Instance["MidiStatsTracksUnit"]} · {Notes} {Loc.Instance["MidiStatsNotesUnit"]} · {BpmText} BPM · {TimeSigText} · ~{DurationText}");

    public static MidiFileStats? TryRead(string path)
    {
        try
        {
            var parsed = MidiParser.ParseMidiFull(path);
            int nonEmptyTracks = parsed.Tracks.Count(t => t.Count > 0);
            int totalNotes = parsed.Tracks.Sum(t => t.Count);
            int maxTick = parsed.Tracks.SelectMany(t => t).Select(n => n.StartTick + n.DurTick).DefaultIfEmpty(0).Max();
            double bpm = parsed.MainBpm > 0 ? parsed.MainBpm : 120.0;
            double secs = parsed.Division > 0 ? (maxTick / (double)parsed.Division) * (60.0 / bpm) : 0.0;
            return new MidiFileStats(nonEmptyTracks, totalNotes, bpm, parsed.Metadata.TimeSig.Num, parsed.Metadata.TimeSig.Den, secs);
        }
        catch
        {
            return null;
        }
    }
}
