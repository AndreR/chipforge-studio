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
        if (StandaloneSong is { } s)
            MidiInfo = string.IsNullOrWhiteSpace(s.ImportedSngPath)
                ? FormatStandaloneMidiInfo(s)
                : FormatImportedSngMidiInfo(s);
        else if (MidiStats is { } ms)
            MidiInfo = ms.ToString();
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
        if (HasActiveSong)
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
    public string? MissingProjectSourcePath { get; private set; }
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
    public ChipForge.Core.Audio2Sid.AudioRefMap? ActiveAudioRefMap { get; private set; }
    /// <summary>Path to <c>audio_refs.json</c> for Audio2Sid conversion.</summary>
    public string? ActiveAudioRefMapPath { get; private set; }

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
    public List<MidiTrackSummary> TrackSummaries { get; private set; } = [];
    public List<TrackOverride> TrackOverrides { get; private set; } = [];
    public List<StrophePlanEntry> StrophePlan { get; private set; } = [];
    public List<TrackerCellOverride> TrackerOverrides { get; private set; } = [];
    public int?[] ChannelPatternLens { get; private set; } = new int?[9];
    public int?[]? SnapshotChannelPatternLens() => ChannelPatternLens.Any(x => x is not null) ? ChannelPatternLens.ToArray() : null;
    public List<TrackerBookmark> TrackerBookmarks { get; private set; } = [];
    public List<ChordTrackEntry> ChordTrack { get; private set; } = [];
    public List<SubtuneEntry> Subtunes { get; private set; } = [new SubtuneEntry { Name = "00 Main" }];
    public int ActiveSubtuneIndex { get; private set; }
    public StandaloneSongSpec? StandaloneSong { get; private set; }
    public MutableArrangementData? MutableArrangement { get; set; }
    public bool BypassTrackerEdits { get; set; }

    public int MaxSubtuneCount => NumSids == 3 ? Gt2Constants.MaxSubtunes / 2 : Gt2Constants.MaxSubtunes;

    public void SwitchSubtune(int targetIndex)
    {
        if (Subtunes.Count == 0) Subtunes.Add(new SubtuneEntry { Name = "00 Main" });
        int clamped = Math.Clamp(targetIndex, 0, Subtunes.Count - 1);
        if (clamped == ActiveSubtuneIndex) return;

        // Save current state into active subtune
        SaveCurrentToActiveSubtune();
        ActiveSubtuneIndex = clamped;
        LoadActiveSubtuneFromEntry();
    }

    public int AddNewSubtune(string? name = null)
    {
        if (Subtunes.Count == 0) Subtunes.Add(new SubtuneEntry { Name = "00 Main" });
        if (Subtunes.Count >= MaxSubtuneCount)
            return -1;
        SaveCurrentToActiveSubtune();
        int idx = Subtunes.Count;
        string label = string.IsNullOrWhiteSpace(name) ? $"{idx:D2} Subtune {idx + 1}" : $"{idx:D2} {name.Trim()}";
        double bpm = StandaloneSong?.Bpm
            ?? (MidiStats is { Bpm: > 0 } ms ? Math.Clamp(Math.Round(ms.Bpm, 1), 40.0, 240.0) : 120.0);
        int tsNum = StandaloneSong?.TsNum
            ?? (MidiStats is { TimeSigNum: > 0 } msNum ? Math.Clamp(msNum.TimeSigNum, 2, 12) : 4);
        int tsDen = StandaloneSong?.TsDen
            ?? (MidiStats is { TimeSigDen: > 0 } msDen ? msDen.TimeSigDen : 4);
        var newSpec = new StandaloneSongSpec
        {
            Bpm = bpm,
            Bars = 8,
            TsNum = tsNum,
            TsDen = tsDen,
            RowsPerBeat = StandaloneSong?.RowsPerBeat ?? 4,
        };
        newSpec.Arrangement = MutableArrangementData.CreateDefault(NumSids * 3, newSpec.Bars, newSpec.BarRows);
        Subtunes.Add(new SubtuneEntry
        {
            Name = label,
            StandaloneSong = newSpec,
        });
        SwitchSubtune(idx);
        return idx;
    }

    public bool RenameSubtune(int index, string newName)
    {
        if (index < 0 || index >= Subtunes.Count)
            return false;
        string trimmed = (newName ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(Subtunes[index].Name, trimmed, StringComparison.Ordinal))
            return false;
        Subtunes[index].Name = trimmed;
        OptionsChanged?.Invoke();
        return true;
    }

    public int CloneSubtune(int index, PreviewTrackerSnapshot? fallbackSnapshot = null)
    {
        if (Subtunes.Count == 0) Subtunes.Add(new SubtuneEntry { Name = "00 Main" });
        if (index < 0 || index >= Subtunes.Count)
            return -1;
        SaveCurrentToActiveSubtune();
        if (Subtunes.Count >= MaxSubtuneCount)
            return -1;

        var src = Subtunes[index];
        var clone = src.Clone();
        clone.Name = BuildUniqueSubtuneCopyName(src.Name);

        MutableArrangementData? cachedArr = _subtuneMutableArrangements.TryGetValue(src, out var foundArr)
            ? foundArr.Clone()
            : src.MutableArrangement?.Clone();

        bool isCloningActive = index == ActiveSubtuneIndex;
        if (clone.StandaloneSong is null)
        {
            PreviewTrackerSnapshot? effectiveSnap = isCloningActive
                ? (fallbackSnapshot is { Patterns.Count: > 0 }
                    ? fallbackSnapshot
                    : PreviewAudioService.LastTrackerSnapshot)
                : null;
            if (cachedArr is null && effectiveSnap is not { Patterns.Count: > 0 } && HasMidi)
            {
                var midiOpts = BuildPreviewOptions();
                midiOpts.StandaloneSong = null;
                midiOpts.MutableArrangement = null;
                midiOpts.TrackerOverrides = src.TrackerOverrides.Count > 0
                    ? src.TrackerOverrides.Select(o => o.Clone()).ToList()
                    : null;
                midiOpts.ChannelPatternLens = src.ChannelPatternLens?.ToArray();
                PreviewAudioService.PrewarmSidSnapshot(midiOpts);
                effectiveSnap = PreviewAudioService.LastTrackerSnapshot;
            }

            MutableArrangementData? materializedArr = cachedArr
                ?? (effectiveSnap is { Patterns.Count: > 0 }
                    ? MutableArrangementData.FromPatternsAndOrders(
                        effectiveSnap.Patterns,
                        effectiveSnap.ChannelOrders,
                        effectiveSnap.ChannelLoopOrderIndices)
                    : null);

            int rowsPerBeat = Math.Clamp(effectiveSnap?.BeatRows ?? 4, 2, 8);
            int tsNum = Math.Clamp(effectiveSnap?.TsNum ?? MidiStats?.TimeSigNum ?? 4, 2, 12);
            int tsDen = effectiveSnap?.TsDen ?? MidiStats?.TimeSigDen ?? 4;
            int barRows = Math.Max(1, effectiveSnap?.BarRows ?? (tsNum * rowsPerBeat));
            int bars;
            if (materializedArr is not null)
            {
                int totalRows = effectiveSnap?.TotalRows ?? 0;
                if (totalRows <= 0)
                    materializedArr.ExpandToChannelRows(NumSids * 3, out totalRows);
                bars = Math.Clamp((int)Math.Ceiling(Math.Max(1, totalRows) / (double)barRows), 1, 256);
            }
            else
            {
                bars = 8;
                materializedArr = MutableArrangementData.CreateDefault(NumSids * 3, bars, barRows);
            }

            double bpm = MidiStats?.Bpm > 0
                ? MidiStats.Bpm
                : (effectiveSnap is { SecPerRow: > 0 }
                    ? 60.0 / (effectiveSnap.SecPerRow * rowsPerBeat)
                    : 120.0);
            bpm = Math.Clamp(Math.Round(bpm, 1), 40.0, 240.0);

            clone.StandaloneSong = new StandaloneSongSpec
            {
                Bpm = bpm,
                Bars = bars,
                TsNum = tsNum,
                TsDen = tsDen,
                RowsPerBeat = rowsPerBeat,
                Arrangement = materializedArr,
            };
            clone.MutableArrangement = null;
        }
        else
        {
            if (clone.StandaloneSong.Arrangement is null)
            {
                if (cachedArr is not null)
                    clone.StandaloneSong.Arrangement = cachedArr.Clone();
                else if (string.IsNullOrWhiteSpace(clone.StandaloneSong.ImportedSngPath)
                         && fallbackSnapshot is { Patterns.Count: > 0 })
                    clone.StandaloneSong.Arrangement = MutableArrangementData.FromPatternsAndOrders(
                        fallbackSnapshot.Patterns,
                        fallbackSnapshot.ChannelOrders,
                        fallbackSnapshot.ChannelLoopOrderIndices);
            }
            clone.MutableArrangement = null;
        }

        int insertIndex = index + 1;
        Subtunes.Insert(insertIndex, clone);
        if (insertIndex <= ActiveSubtuneIndex)
            ActiveSubtuneIndex++;
        SwitchSubtune(insertIndex);
        return insertIndex;
    }

    public bool DeleteSubtune(int index)
    {
        if (Subtunes.Count <= 1 || index < 0 || index >= Subtunes.Count)
            return false;

        SaveCurrentToActiveSubtune();
        var removed = Subtunes[index];
        _subtuneMutableArrangements.Remove(removed);
        Subtunes.RemoveAt(index);

        if (!string.Equals(Path.GetExtension((InputPath ?? "").Trim()), ".sng", StringComparison.OrdinalIgnoreCase)
            && Subtunes.All(s => s.StandaloneSong is not null))
        {
            _suppressInputPathUpdate = true;
            try
            {
                InputPath = "";
            }
            finally
            {
                _suppressInputPathUpdate = false;
            }
            IsBatch = false;
            MidiStats = null;
            MidiInfo = null;
            TrackSummaries = [];
            TrackOverrides = [];
            StrophePlan = [];
            OnPropertyChanged(nameof(HasMidi));
            OnPropertyChanged(nameof(IsStandaloneMode));
            OnPropertyChanged(nameof(HasActiveSong));
            OnPropertyChanged(nameof(MidiFileName));
            TracksChanged?.Invoke();
            StrophePlanReplaced?.Invoke();
        }

        ActiveSubtuneIndex = ActiveSubtuneIndex >= Subtunes.Count
            ? Subtunes.Count - 1
            : (index < ActiveSubtuneIndex ? ActiveSubtuneIndex - 1 : ActiveSubtuneIndex);
        ActiveSubtuneIndex = Math.Clamp(ActiveSubtuneIndex, 0, Subtunes.Count - 1);
        LoadActiveSubtuneFromEntry();
        return true;
    }

    public bool MoveSubtune(int index, int delta)
    {
        if (delta == 0 || index < 0 || index >= Subtunes.Count)
            return false;
        int targetIndex = index + delta;
        if (targetIndex < 0 || targetIndex >= Subtunes.Count)
            return false;

        SaveCurrentToActiveSubtune();
        var activeEntry = ActiveSubtuneIndex >= 0 && ActiveSubtuneIndex < Subtunes.Count
            ? Subtunes[ActiveSubtuneIndex]
            : null;

        var moved = Subtunes[index];
        Subtunes.RemoveAt(index);
        Subtunes.Insert(targetIndex, moved);

        if (activeEntry is not null)
        {
            int newActive = Subtunes.IndexOf(activeEntry);
            if (newActive >= 0 && newActive != ActiveSubtuneIndex)
            {
                ActiveSubtuneIndex = newActive;
                OnPropertyChanged(nameof(ActiveSubtuneIndex));
            }
        }
        OptionsChanged?.Invoke();
        return true;
    }

    public SubtuneListUndoSnapshot CaptureSubtuneListState()
    {
        SaveCurrentToActiveSubtune();
        var arrMap = new Dictionary<int, MutableArrangementData>();
        for (int i = 0; i < Subtunes.Count; i++)
        {
            if (_subtuneMutableArrangements.TryGetValue(Subtunes[i], out var arr))
                arrMap[i] = arr.Clone();
        }
        return new SubtuneListUndoSnapshot(
            Subtunes: Subtunes.Select(s => s.Clone()).ToList(),
            ActiveSubtuneIndex: ActiveSubtuneIndex,
            StandaloneSong: StandaloneSong?.Clone(),
            MutableArrangement: MutableArrangement?.Clone(),
            TrackerOverrides: TrackerOverrides.Select(o => o.Clone()).ToList(),
            Bookmarks: TrackerBookmarks.Select(b => b.Clone()).ToList(),
            ChordTrack: ChordTrack.Select(c => c.Clone()).ToList(),
            ChannelPatternLens: ChannelPatternLens.ToArray(),
            BypassTrackerEdits: BypassTrackerEdits,
            SubtuneMutableArrangements: arrMap,
            InputPath: InputPath ?? "",
            IsBatch: IsBatch,
            MidiStats: MidiStats,
            MidiInfo: MidiInfo,
            TrackSummaries: TrackSummaries.ToArray(),
            TrackOverrides: TrackOverrides.Select(o => o.Clone()).ToList(),
            StrophePlan: CloneStrophePlan(StrophePlan));
    }

    public void RestoreSubtuneListState(SubtuneListUndoSnapshot state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _suppressInputPathUpdate = true;
        try
        {
            InputPath = state.InputPath ?? "";
        }
        finally
        {
            _suppressInputPathUpdate = false;
        }
        IsBatch = state.IsBatch;
        MidiStats = state.MidiStats;
        MidiInfo = state.MidiInfo;
        TrackSummaries = state.TrackSummaries is not null ? state.TrackSummaries.ToList() : [];
        TrackOverrides = state.TrackOverrides is not null ? state.TrackOverrides.Select(o => o.Clone()).ToList() : [];
        StrophePlan = state.StrophePlan is not null ? CloneStrophePlan(state.StrophePlan) : [];

        Subtunes = state.Subtunes.Count > 0
            ? state.Subtunes.Select(s => s.Clone()).ToList()
            : [new SubtuneEntry { Name = "00 Main" }];
        _subtuneMutableArrangements.Clear();
        foreach (var (idx, arr) in state.SubtuneMutableArrangements)
        {
            if (idx >= 0 && idx < Subtunes.Count && arr is not null)
            {
                Subtunes[idx].MutableArrangement = arr.Clone();
                _subtuneMutableArrangements.AddOrUpdate(Subtunes[idx], arr.Clone());
            }
        }

        ActiveSubtuneIndex = Math.Clamp(state.ActiveSubtuneIndex, 0, Subtunes.Count - 1);
        TrackerBaselineArrangement = null;
        StandaloneSong = state.StandaloneSong?.Clone();
        MutableArrangement = state.MutableArrangement?.Clone();
        if (MutableArrangement is not null)
        {
            Subtunes[ActiveSubtuneIndex].MutableArrangement = MutableArrangement.Clone();
            _subtuneMutableArrangements.AddOrUpdate(Subtunes[ActiveSubtuneIndex], MutableArrangement.Clone());
        }
        TrackerOverrides = state.TrackerOverrides.Select(o => o.Clone()).ToList();
        TrackerBookmarks = state.Bookmarks.Select(b => b.Clone()).ToList();
        ChordTrack = state.ChordTrack.Select(c => c.Clone()).ToList();
        Array.Clear(ChannelPatternLens);
        if (state.ChannelPatternLens is { Length: > 0 } lens)
            Array.Copy(lens, ChannelPatternLens, Math.Min(lens.Length, ChannelPatternLens.Length));
        BypassTrackerEdits = state.BypassTrackerEdits;
        SaveCurrentToActiveSubtune();
        OnPropertyChanged(nameof(HasMidi));
        OnPropertyChanged(nameof(MidiFileName));
        TracksChanged?.Invoke();
        StrophePlanReplaced?.Invoke();
        NotifyActiveSubtunePropertiesChanged();
        OptionsChanged?.Invoke();
    }

    private void LoadActiveSubtuneFromEntry()
    {
        TrackerBaselineArrangement = null;
        var next = Subtunes[ActiveSubtuneIndex];
        StandaloneSong = next.StandaloneSong?.Clone();
        MutableArrangement = _subtuneMutableArrangements.TryGetValue(next, out var cachedArr)
            ? cachedArr.Clone()
            : next.MutableArrangement?.Clone();
        if (MutableArrangement is not null && cachedArr is null)
            _subtuneMutableArrangements.AddOrUpdate(next, MutableArrangement.Clone());
        TrackerOverrides = next.TrackerOverrides.Select(o => o.Clone()).ToList();
        TrackerBookmarks = next.Bookmarks.Select(b => b.Clone()).ToList();
        ChordTrack = next.Chords.Select(c => c.Clone()).ToList();
        Array.Clear(ChannelPatternLens);
        if (next.ChannelPatternLens is { Length: > 0 } nextLens)
            Array.Copy(nextLens, ChannelPatternLens, Math.Min(nextLens.Length, ChannelPatternLens.Length));
        BypassTrackerEdits = false;
        NotifyActiveSubtunePropertiesChanged();
        OptionsChanged?.Invoke();
    }

    private void NotifyActiveSubtunePropertiesChanged()
    {
        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        OnPropertyChanged(nameof(HasMidi));
        OnPropertyChanged(nameof(IsStandaloneMode));
        OnPropertyChanged(nameof(HasActiveSong));
        OnPropertyChanged(nameof(MidiFileName));
    }

    private string BuildUniqueSubtuneCopyName(string sourceName)
    {
        const string copySuffix = " (Copy)";
        string baseName = string.IsNullOrWhiteSpace(sourceName) ? "Subtune" : sourceName.Trim();
        string stem = baseName.EndsWith(copySuffix, StringComparison.OrdinalIgnoreCase)
            ? baseName[..^copySuffix.Length].TrimEnd()
            : baseName;
        string candidate = $"{stem}{copySuffix}";
        if (!Subtunes.Any(s => string.Equals(s.Name, candidate, StringComparison.OrdinalIgnoreCase)))
            return candidate;

        int n = 2;
        while (Subtunes.Any(s => string.Equals(s.Name, $"{stem} (Copy {n})", StringComparison.OrdinalIgnoreCase)))
            n++;
        return $"{stem} (Copy {n})";
    }

    public void SaveCurrentToActiveSubtune()
    {
        if (ActiveSubtuneIndex < 0 || ActiveSubtuneIndex >= Subtunes.Count) return;
        var cur = Subtunes[ActiveSubtuneIndex];
        cur.StandaloneSong = StandaloneSong?.Clone();
        cur.MutableArrangement = MutableArrangement?.Clone();
        if (MutableArrangement is not null)
            _subtuneMutableArrangements.AddOrUpdate(cur, MutableArrangement.Clone());
        else
            _subtuneMutableArrangements.Remove(cur);
        cur.TrackerOverrides = TrackerOverrides.Select(o => o.Clone()).ToList();
        cur.Bookmarks = TrackerBookmarks.Select(b => b.Clone()).ToList();
        cur.Chords = ChordTrack.Select(c => c.Clone()).ToList();
        cur.ChannelPatternLens = SnapshotChannelPatternLens();
    }

    public void NotifyTrackerOverridesChanged() => OptionsChanged?.Invoke();

    public void EnsureTrackerBaselineArrangement(PreviewTrackerSnapshot? snap)
    {
        if (TrackerBaselineArrangement is not null || TrackerOverrides.Count > 0)
            return;
        var curArr = IsStandaloneMode ? StandaloneSong?.Arrangement : MutableArrangement;
        if (curArr is { Patterns.Count: > 0 })
            TrackerBaselineArrangement = curArr.Clone();
        else if (snap is { Patterns.Count: > 0 })
            TrackerBaselineArrangement = MutableArrangementData.FromPatternsAndOrders(
                snap.Patterns, snap.ChannelOrders, snap.ChannelLoopOrderIndices);
    }

    public TrackerStateSnapshot CaptureTrackerState(bool includeInstruments = false)
    {
        var (row, ch) = CaptureTrackerCursor?.Invoke() ?? (0, 0);
        var activeArr = IsStandaloneMode ? StandaloneSong?.Arrangement?.Clone() : MutableArrangement?.Clone();
        return new TrackerStateSnapshot(
            SubtuneIndex: ActiveSubtuneIndex,
            Overrides: TrackerOverrides.Select(o => o.Clone()).ToList(),
            Arrangement: activeArr,
            StandaloneSong: StandaloneSong?.Clone(),
            Bookmarks: TrackerBookmarks.Select(b => b.Clone()).ToList(),
            Chords: ChordTrack.Select(c => c.Clone()).ToList(),
            ChannelPatternLens: ChannelPatternLens.ToArray(),
            SelectedRow: row,
            SelectedChannel: ch,
            Instruments: includeInstruments ? PreviewAudioService.ExportProjectInstruments() : null);
    }

    public void RestoreTrackerState(TrackerStateSnapshot state)
    {
        bool prevSuspend = _suspendOptionEvents;
        _suspendOptionEvents = true;
        try
        {
            if (ActiveSubtuneIndex != state.SubtuneIndex
                && state.SubtuneIndex >= 0
                && state.SubtuneIndex < Subtunes.Count)
            {
                SwitchSubtune(state.SubtuneIndex);
            }

            if (state.Instruments is not null)
                PreviewAudioService.RestoreProjectInstruments(state.Instruments);

            TrackerOverrides = state.Overrides.Select(o => o.Clone()).ToList();
            TrackerBookmarks = state.Bookmarks.Select(b => b.Clone()).ToList();
            ChordTrack = state.Chords.Select(c => c.Clone()).ToList();
            Array.Clear(ChannelPatternLens);
            if (state.ChannelPatternLens is { Length: > 0 } lens)
                Array.Copy(lens, ChannelPatternLens, Math.Min(lens.Length, ChannelPatternLens.Length));

            if (state.StandaloneSong is not null)
            {
                StandaloneSong = state.StandaloneSong.Clone();
                if (state.Arrangement is not null)
                    StandaloneSong.Arrangement = state.Arrangement.Clone();
                MutableArrangement = null;
            }
            else
            {
                StandaloneSong = null;
                MutableArrangement = state.Arrangement?.Clone();
            }

            BypassTrackerEdits = false;
            SaveCurrentToActiveSubtune();
            OnPropertyChanged(nameof(ActiveSubtuneIndex));
            OnPropertyChanged(nameof(IsStandaloneMode));
            OnPropertyChanged(nameof(HasActiveSong));
        }
        finally
        {
            _suspendOptionEvents = prevSuspend;
        }
        TrackerStateRestored?.Invoke(state);
        NotifyTrackerOverridesChanged();
    }

    public void RestoreTrackerOverridesOnly(List<TrackerCellOverride> overrides)
    {
        TrackerOverrides = overrides.Select(o => o.Clone()).ToList();
        SaveCurrentToActiveSubtune();
        NotifyTrackerOverridesChanged();
    }

    public void PropagatePatternRowToSnapshot(
        PreviewTrackerSnapshot snap,
        int patternId,
        int patRow,
        TrackerRow patCell,
        int skipCh,
        int skipRow)
    {
        foreach (var (occCh, occEntry) in snap.FindPatternOccurrences(patternId))
        {
            if (occCh < 0 || occCh >= snap.ChannelRows.Length) continue;
            int reps = Math.Max(1, occEntry.RepeatCount);
            for (int rep = 0; rep < reps; rep++)
            {
                int occRow = occEntry.StartRow + rep * occEntry.PatternLength + patRow;
                if (occRow < 0 || occRow >= snap.ChannelRows[occCh].Length) continue;
                var occCell = patCell;
                if (occEntry.Transpose != 0 && occCell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                    occCell.Note = (byte)Math.Clamp(occCell.Note + occEntry.Transpose, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                snap.ChannelRows[occCh][occRow] = occCell;
                if (occCh != skipCh || occRow != skipRow)
                    TrackerOverrides.RemoveAll(o => o.Channel == occCh && o.Row == occRow);
            }
        }
    }

    public bool ApplyEditedCellsToArrangementAndSnapshot(
        PreviewTrackerSnapshot snap,
        IEnumerable<(int Ch, int Row)> editedCells)
    {
        TrackerCellOverride.ApplyTo(snap.ChannelRows, TrackerOverrides);
        var arr = IsStandaloneMode ? StandaloneSong?.Arrangement : MutableArrangement;
        if (arr is not { Patterns.Count: > 0 })
            return false;

        string? notice = null;
        foreach (var (ch, row) in editedCells.OrderBy(c => c.Ch).ThenBy(c => c.Row))
        {
            if (ch < 0 || ch >= snap.ChannelRows.Length || row < 0 || row >= snap.ChannelRows[ch].Length)
                continue;

            int patternId;
            int patRow;
            int transpose;
            var entry = snap.FindOrderEntryAtRow(ch, row);
            if (entry is not null && row >= entry.StartRow && row < entry.EndRow)
            {
                if (entry.PatternId < 0 || entry.PatternId >= arr.Patterns.Count)
                {
                    TrackerOverrides.RemoveAll(o => o.Channel == ch && o.Row == row);
                    snap.ChannelRows[ch][row] = TrackerRow.Empty;
                    notice ??= Loc.Format("TrackerGridInvalidPatternId", entry.PatternId, ch + 1, Math.Max(0, arr.Patterns.Count - 1), Gt2Constants.MaxPatterns);
                    continue;
                }
                int patLen = Math.Max(1, entry.PatternLength);
                patternId = entry.PatternId;
                patRow = (row - entry.StartRow) % patLen;
                transpose = entry.Transpose;
            }
            else if (!arr.TryResolveOrExtendRow(
                ch, row, snap.BarRows,
                out patternId, out patRow, out transpose, out _, out bool hitPatternCap))
            {
                TrackerOverrides.RemoveAll(o => o.Channel == ch && o.Row == row);
                snap.ChannelRows[ch][row] = TrackerRow.Empty;
                notice ??= hitPatternCap
                    ? Loc.Format("TrackerGridPatternLimitExtend", Gt2Constants.MaxPatterns, ch + 1)
                    : Loc.Format("TrackerGridTrailingRowBlocked", row, ch + 1);
                continue;
            }

            if (patRow < 0 || patRow >= arr.Patterns[patternId].RowCount)
                continue;

            var patCell = snap.ChannelRows[ch][row];
            if (transpose != 0 && patCell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                patCell.Note = (byte)Math.Clamp(patCell.Note - transpose, Gt2Constants.NoteMin, Gt2Constants.NoteMax);

            arr.SetPatternRow(patternId, patRow, patCell);
            PropagatePatternRowToSnapshot(snap, patternId, patRow, patCell, ch, row);
        }

        if (notice is not null)
            NotifyStatus(notice);

        return true;
    }

    public static List<StrophePlanEntry> CloneStrophePlan(IReadOnlyList<StrophePlanEntry> source) =>
        source.Select(s => s.Clone()).ToList();

    public static bool StrophePlansEqual(IReadOnlyList<StrophePlanEntry>? a, IReadOnlyList<StrophePlanEntry>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!StrophePlanEntryEquals(a[i], b[i]))
                return false;
        }
        return true;
    }

    private static bool StrophePlanEntryEquals(StrophePlanEntry a, StrophePlanEntry b) =>
        a.StropheIndex == b.StropheIndex
        && a.LeadProgramOverride == b.LeadProgramOverride
        && a.LeadSidInstrumentId == b.LeadSidInstrumentId
        && a.LeadOctaveShift == b.LeadOctaveShift
        && a.LeadDynamicsScale.Equals(b.LeadDynamicsScale)
        && a.LeadMuted == b.LeadMuted
        && a.LeadOrnamentLevel == b.LeadOrnamentLevel
        && a.LeadStereoPan == b.LeadStereoPan
        && BarOverrideListsEqual(a.LeadBarOverrides, b.LeadBarOverrides)
        && AccompanimentSlotListsEqual(a.AccompanimentSlots, b.AccompanimentSlots);

    private static bool AccompanimentSlotListsEqual(IReadOnlyList<StropheAccompanimentSlot> a, IReadOnlyList<StropheAccompanimentSlot> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (!string.Equals(x.RoleId, y.RoleId, StringComparison.Ordinal)
                || x.SourceTrackIndex != y.SourceTrackIndex
                || x.ProgramOverride != y.ProgramOverride
                || x.SidInstrumentId != y.SidInstrumentId
                || x.OctaveShift != y.OctaveShift
                || !x.DynamicsScale.Equals(y.DynamicsScale)
                || !x.ActivityScale.Equals(y.ActivityScale)
                || x.OrnamentLevel != y.OrnamentLevel
                || x.StereoPan != y.StereoPan
                || x.Muted != y.Muted
                || !BarOverrideListsEqual(x.BarOverrides, y.BarOverrides))
                return false;
        }
        return true;
    }

    private static bool BarOverrideListsEqual(IReadOnlyList<BarOverride>? a, IReadOnlyList<BarOverride>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.StartBar != y.StartBar
                || x.EndBar != y.EndBar
                || x.Muted != y.Muted
                || x.SidInstrumentId != y.SidInstrumentId
                || x.OctaveShift != y.OctaveShift
                || Nullable.Compare(x.DynamicsScale, y.DynamicsScale) != 0
                || Nullable.Compare(x.ActivityScale, y.ActivityScale) != 0
                || x.OrnamentLevel != y.OrnamentLevel
                || x.StereoPan != y.StereoPan)
                return false;
        }
        return true;
    }

    public void RestoreStrophePlan(
        IReadOnlyList<StrophePlanEntry> plan,
        bool markEdited = true,
        int? strophesIndex = null)
    {
        StrophePlan = CloneStrophePlan(plan);
        _arrangementEdited = markEdited;
        if (strophesIndex is int idx)
            StrophesIndex = idx;
        StrophePlanReplaced?.Invoke();
        OptionsChanged?.Invoke();
    }

    public bool HasMidi => !IsBatch
        && !string.Equals(Path.GetExtension((InputPath ?? "").Trim()), ".sng", StringComparison.OrdinalIgnoreCase)
        && File.Exists(InputPath?.Trim() ?? "");
    public bool IsStandaloneMode => StandaloneSong is not null;
    public bool HasActiveSong => HasMidi || IsStandaloneMode;
    public string MidiFileName => HasMidi ? Path.GetFileName((InputPath ?? "").Trim()) : (IsStandaloneMode ? (string.IsNullOrWhiteSpace(SongTitle) ? Loc.Instance["StandaloneNewSongTitle"] : SongTitle) : "");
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
        nameof(MidiInfo), nameof(MidiStats), nameof(IsBatch), nameof(ActivePresetKey), nameof(IsPlanBusy), nameof(HasUnsavedChanges), nameof(ActiveProjectPath),
    ];

    private static readonly HashSet<string> PresetNeutralProps =
    [
        nameof(InputPath), nameof(OutputPath), nameof(Recursive), nameof(SongTitle), nameof(Author), nameof(Copyright),
        nameof(Gt2RelocPath), nameof(Zx02Path), nameof(VsidPath), nameof(Gt2ExePath), nameof(Ultimate64Host),
        nameof(SoundFontPath), nameof(TempoText), nameof(StrophesIndex), nameof(Sid2Address),
        nameof(UseSidFont), nameof(AutotuneAlways),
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
        InputPath = folder;
        OutputPath = folder;
    }

    private int _inputUpdateSeq;
    private bool _suppressInputPathUpdate;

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
        IsBatch = !string.IsNullOrEmpty(path) && Directory.Exists(path);
        OnPropertyChanged(nameof(HasMidi));
        OnPropertyChanged(nameof(IsStandaloneMode));
        OnPropertyChanged(nameof(HasActiveSong));
        OnPropertyChanged(nameof(MidiFileName));
        LoadMidiData(path);
    }

    private static string FormatStandaloneMidiInfo(StandaloneSongSpec s) =>
        Loc.Format("StandaloneMidiInfo", s.Bars, Math.Round(s.Bpm), s.TsNum, s.TsDen);

    private string FormatImportedSngMidiInfo(StandaloneSongSpec s) =>
        string.Create(Loc.Instance.CurrentCulture,
            $"SNG · {Path.GetFileName(s.ImportedSngPath ?? "")} · {NumSids}× SID · {s.Arrangement?.Patterns.Count ?? 0} {Loc.Instance["ProjectInfoPatterns"]} · ~{s.Bpm:F0} BPM");

    public void StartNewStandaloneSong(double bpm = 120.0, int bars = 16, int tsNum = 4, int tsDen = 4, int rowsPerBeat = 4, int? numSidsIndex = null)
    {
        UndoHistory.Clear();
        TrackerBaselineArrangement = null;
        ActiveProjectPath = null;
        _activeProjectCreatedUtc = null;
        MissingProjectSourcePath = null;
        InputPath = "";
        OutputPath = "";
        IsBatch = false;
        StandaloneSong = null;
        MutableArrangement = null;
        Subtunes = [];
        _subtuneMutableArrangements.Clear();
        ActiveSubtuneIndex = 0;

        if (numSidsIndex is { } sidIdx)
        {
            using (SuppressSidReductionPrompt())
                NumSidsIndex = sidIdx;
        }

        StandaloneSong = new StandaloneSongSpec
        {
            Bpm = Math.Clamp(bpm, 40.0, 240.0),
            Bars = Math.Clamp(bars, 1, 256),
            TsNum = Math.Clamp(tsNum, 2, 12),
            TsDen = tsDen,
            RowsPerBeat = Math.Clamp(rowsPerBeat, 2, 8),
        };
        StandaloneSong.Arrangement = MutableArrangementData.CreateDefault(
            NumSids * 3, StandaloneSong.Bars, StandaloneSong.BarRows);
        MutableArrangement = null;
        if (string.IsNullOrWhiteSpace(SongTitle))
            SongTitle = "Untitled SID";
        _arrangementEdited = false;
        MidiStats = null;
        MidiInfo = FormatStandaloneMidiInfo(StandaloneSong);
        TrackSummaries = [];
        TrackOverrides = [];
        StrophePlan = [];
        TrackerOverrides = [];
        Array.Clear(ChannelPatternLens);
        TrackerBookmarks = [];
        ChordTrack = [];
        Subtunes = [new SubtuneEntry { Name = "00 Main", StandaloneSong = StandaloneSong.Clone() }];
        _subtuneMutableArrangements.Clear();
        ActiveSubtuneIndex = 0;
        BypassTrackerEdits = false;

        PreviewAudioService.ClearSidInstruments();
        PreviewAudioService.ClearMixOptimizationOverlay();
        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        OnPropertyChanged(nameof(HasMidi));
        OnPropertyChanged(nameof(IsStandaloneMode));
        OnPropertyChanged(nameof(HasActiveSong));
        OnPropertyChanged(nameof(MidiFileName));
        MidiLoaded?.Invoke();
        TracksChanged?.Invoke();
        StrophePlanReplaced?.Invoke();
        OptionsChanged?.Invoke();
    }

    public void UpdateStandaloneSong(double? bpm = null, int? bars = null, int? tsNum = null, int? tsDen = null)
    {
        if (StandaloneSong is null) return;
        int prevBars = StandaloneSong.Bars;
        if (bpm.HasValue) StandaloneSong.Bpm = Math.Clamp(bpm.Value, 40.0, 240.0);
        if (bars.HasValue) StandaloneSong.Bars = Math.Clamp(bars.Value, 1, 256);
        if (tsNum.HasValue) StandaloneSong.TsNum = Math.Clamp(tsNum.Value, 2, 12);
        if (tsDen.HasValue) StandaloneSong.TsDen = tsDen.Value;
        if (StandaloneSong.Arrangement is { } arr && StandaloneSong.Bars > prevBars)
            AppendEmptyBarsToArrangement(arr, StandaloneSong.Bars - prevBars, StandaloneSong.BarRows);
        MidiInfo = FormatStandaloneMidiInfo(StandaloneSong);
        OptionsChanged?.Invoke();
    }

    public void SyncArrangementChannelsForNumSids(bool pruneExtraChannels = true)
    {
        int targetVoices = NumSids * 3;
        if (StandaloneSong?.Arrangement is { } standaloneArr)
            SyncArrangementChannelCount(standaloneArr, targetVoices, StandaloneSong.BarRows, pruneExtraChannels);
        if (MutableArrangement is { } midiArr)
        {
            int fallbackBarRows = midiArr.Patterns.FirstOrDefault()?.RowCount ?? 16;
            SyncArrangementChannelCount(midiArr, targetVoices, fallbackBarRows, pruneExtraChannels);
        }
    }

    private static void SyncArrangementChannelCount(
        MutableArrangementData arr,
        int targetVoices,
        int fallbackBarRows,
        bool pruneExtraChannels)
    {
        while (arr.ChannelOrders.Count < targetVoices)
        {
            var refSlots = arr.ChannelOrders.Count > 0 ? arr.ChannelOrders[0].Slots : [];
            var newSlots = new List<MutableOrderSlot>(Math.Max(1, refSlots.Count));
            if (refSlots.Count == 0)
            {
                int pid = AllocateEmptyPatternForArrangement(arr, fallbackBarRows);
                newSlots.Add(new MutableOrderSlot { PatternId = pid, RepeatCount = 1, Transpose = 0 });
            }
            else
            {
                foreach (var rs in refSlots)
                {
                    int len = rs.PatternId >= 0 && rs.PatternId < arr.Patterns.Count
                        ? Math.Clamp(arr.Patterns[rs.PatternId].RowCount, 1, Gt2Constants.MaxPatternRows)
                        : fallbackBarRows;
                    int pid = AllocateEmptyPatternForArrangement(arr, len);
                    newSlots.Add(new MutableOrderSlot { PatternId = pid, RepeatCount = rs.RepeatCount, Transpose = 0 });
                }
            }
            arr.ChannelOrders.Add(new MutableChannelOrderList { Slots = newSlots, LoopOrderIndex = 0 });
        }
        if (pruneExtraChannels)
        {
            while (arr.ChannelOrders.Count > targetVoices)
                arr.ChannelOrders.RemoveAt(arr.ChannelOrders.Count - 1);
        }
    }

    private static void AppendEmptyBarsToArrangement(MutableArrangementData arr, int extraBars, int barRows)
    {
        int pLen = Math.Clamp(barRows, 1, Gt2Constants.MaxPatternRows);
        for (int b = 0; b < extraBars; b++)
        {
            for (int ch = 0; ch < arr.ChannelOrders.Count; ch++)
            {
                int pid = AllocateEmptyPatternForArrangement(arr, pLen);
                arr.ChannelOrders[ch].Slots.Add(new MutableOrderSlot { PatternId = pid, RepeatCount = 1, Transpose = 0 });
            }
        }
    }

    private static int AllocateEmptyPatternForArrangement(MutableArrangementData arr, int patternLen)
    {
        int len = Math.Clamp(patternLen, 1, Gt2Constants.MaxPatternRows);
        if (arr.Patterns.Count < 180)
        {
            var rows = new TrackerRow[len];
            Array.Fill(rows, TrackerRow.Empty);
            int pid = arr.Patterns.Count;
            arr.Patterns.Add(MutablePatternData.FromTrackerRows(rows));
            return pid;
        }
        for (int i = 0; i < arr.Patterns.Count; i++)
        {
            if (arr.Patterns[i].RowCount == len && arr.Patterns[i].ToTrackerRows().All(r => r.Note == Gt2Constants.NoteRest && r.Inst == 0 && r.Cmd == 0 && r.Data == 0))
                return i;
        }
        return arr.Patterns.Count > 0 ? 0 : 0;
    }

    public void LoadSngFile(string sngPath)
    {
        var parsed = SngReader.ReadFile(sngPath);
        UndoHistory.Clear();
        TrackerBaselineArrangement = null;
        ActiveProjectPath = null;
        _activeProjectCreatedUtc = null;
        MissingProjectSourcePath = null;
        InputPath = "";
        OutputPath = "";
        IsBatch = false;
        StandaloneSong = null;
        MutableArrangement = null;
        Subtunes = [];
        _subtuneMutableArrangements.Clear();
        ActiveSubtuneIndex = 0;
        using (SuppressSidReductionPrompt())
            NumSidsIndex = Math.Clamp(parsed.NumSids - 1, 0, 2);
        Multispeed = Math.Clamp(parsed.DetectedMultispeed, 0, 16);
        SongTitle = parsed.Title;
        Author = parsed.Author;
        Copyright = parsed.Copyright;

        static MutableArrangementData BuildArrangementFromSng(ParsedSngSong sng)
        {
            var patRo = sng.Patterns.Select(p => (IReadOnlyList<TrackerRow>)p).ToList();
            var decodedOrders = sng.ChannelOrders
                .Select(ord => (IReadOnlyList<TrackerOrderEntry>)PreviewTrackerSnapshot.DecodeOrderList(ord, patRo))
                .ToList();
            return MutableArrangementData.FromPatternsAndOrders(patRo, decodedOrders, sng.ChannelLoopOrderIndices);
        }

        int bars = Math.Max(1, (int)Math.Ceiling(parsed.TotalRows / (double)Math.Max(1, parsed.BarRows)));
        StandaloneSong = new StandaloneSongSpec
        {
            Bpm = Math.Round(parsed.EstimatedBpm),
            Bars = bars,
            TsNum = parsed.BarRows == 12 ? 3 : 4,
            TsDen = 4,
            RowsPerBeat = 4,
            ImportedSngPath = sngPath,
            Arrangement = BuildArrangementFromSng(parsed),
        };
        MutableArrangement = null;
        _arrangementEdited = false;
        MidiStats = null;
        MidiInfo = FormatImportedSngMidiInfo(StandaloneSong);
        TrackSummaries = [];
        TrackOverrides = [];
        StrophePlan = [];
        TrackerOverrides = [];
        Array.Clear(ChannelPatternLens);
        TrackerBookmarks = [];
        ChordTrack = [];
        Subtunes = [];
        _subtuneMutableArrangements.Clear();
        for (int si = 0; si < Math.Max(1, parsed.SubtuneCount); si++)
        {
            var subParsed = si == 0 ? parsed : SngReader.ReadFile(sngPath, parsed.DetectedMultispeed, si);
            int subBars = Math.Max(1, (int)Math.Ceiling(subParsed.TotalRows / (double)Math.Max(1, subParsed.BarRows)));
            Subtunes.Add(new SubtuneEntry
            {
                Name = si == 0 ? "00 Main" : $"{si:D2} Subtune {si + 1}",
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = Math.Round(subParsed.EstimatedBpm),
                    Bars = subBars,
                    TsNum = subParsed.BarRows == 12 ? 3 : 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    ImportedSngPath = sngPath,
                    ImportedSngSubtuneIndex = si,
                    Arrangement = si == 0 ? StandaloneSong.Arrangement.Clone() : BuildArrangementFromSng(subParsed),
                },
            });
        }
        ActiveSubtuneIndex = 0;
        BypassTrackerEdits = false;
        PreviewAudioService.ClearSidInstruments();
        PreviewAudioService.ClearMixOptimizationOverlay();

        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        OnPropertyChanged(nameof(HasMidi));
        OnPropertyChanged(nameof(IsStandaloneMode));
        OnPropertyChanged(nameof(HasActiveSong));
        OnPropertyChanged(nameof(MidiFileName));
        MidiLoaded?.Invoke();
        TracksChanged?.Invoke();
        StrophePlanReplaced?.Invoke();
        OptionsChanged?.Invoke();
    }

    private void LoadMidiData(string path)
    {
        bool hasMidi = !IsBatch && !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        if (hasMidi)
            StandaloneSong = null;
        MutableArrangement = null;
        _arrangementEdited = false;

        MidiStats = hasMidi ? MidiFileStats.TryRead(path) : null;
        MidiInfo = MidiStats?.ToString();

        TrackSummaries = hasMidi ? SafeInspect(path) : [];
        TrackOverrides = TrackSummaries.Select(s => new TrackOverride { TrackIndex = s.TrackIndex, Enabled = true }).ToList();
        StrophePlan = [];
        TrackerOverrides = [];
        Array.Clear(ChannelPatternLens);
        TrackerBookmarks = [];
        ChordTrack = [];
        Subtunes = [new SubtuneEntry { Name = "00 Main" }];
        _subtuneMutableArrangements.Clear();
        ActiveSubtuneIndex = 0;
        BypassTrackerEdits = false;

        PreviewAudioService.ClearSidInstruments();
        PreviewAudioService.ClearMixOptimizationOverlay();

        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        OnPropertyChanged(nameof(IsStandaloneMode));
        OnPropertyChanged(nameof(HasActiveSong));
        OnPropertyChanged(nameof(MidiFileName));
        MidiLoaded?.Invoke();
        TracksChanged?.Invoke();
        if (hasMidi && AutoGenerateArrangementOnLoad && !_loadingProject)
        {
            StrophePlanReplaced?.Invoke();
            RegenerateDefaultPlanAsync(markEdited: false).FireAndForget(context: "Session");
        }
        else if (hasMidi)
        {
            StrophePlan = BuildNeutralMidiStrophePlan();
            StrophePlanReplaced?.Invoke();
        }
        else
        {
            StrophePlanReplaced?.Invoke();
        }
    }

    public List<StrophePlanEntry> BuildNeutralMidiStrophePlan()
    {
        var enabled = TrackSummaries
            .Where(s => TrackOverrides.FirstOrDefault(o => o.TrackIndex == s.TrackIndex)?.Enabled ?? true)
            .ToList();
        if (enabled.Count == 0)
            return [];

        var mel = enabled.Where(s => !s.IsPercussion && TrackOverrides.FirstOrDefault(o => o.TrackIndex == s.TrackIndex)?.Role != TrackRoleOverride.Percussion).ToList();
        // Match MedievalTheory.ExpandShortPieceStrophes: compute maxNotes strictly over melodic tracks (excluding percussion)
        // so ProjectSession and ExpandShortPieceStrophes never disagree on leadTrk and silently drop a track.
        int maxMelNotes = mel.Count > 0 ? mel.Max(s => s.NoteCount) : 0;
        int? leadTrk = mel.Count > 0
            ? mel.MaxBy(s =>
            {
                var ov = TrackOverrides.FirstOrDefault(o => o.TrackIndex == s.TrackIndex);
                return (ov?.Role == TrackRoleOverride.Lead ? 100.0 : 0.0)
                    + s.AvgPitch
                    + (s.NoteCount >= 0.4 * maxMelNotes ? 12.0 : -24.0);
            })?.TrackIndex
            : null;

        var slots = new List<StropheAccompanimentSlot>();
        foreach (var s in enabled)
        {
            if (s.TrackIndex == leadTrk)
                continue;
            var ov = TrackOverrides.FirstOrDefault(o => o.TrackIndex == s.TrackIndex);
            bool isPerc = s.IsPercussion || ov?.Role == TrackRoleOverride.Percussion;
            string roleId = isPerc ? "percussion" : (ov?.Role == TrackRoleOverride.Bass ? "bass" : "discantus");
            slots.Add(new StropheAccompanimentSlot
            {
                RoleId = roleId,
                SourceTrackIndex = s.TrackIndex,
                ProgramOverride = ov?.ProgramOverride,
                DynamicsScale = 1.0,
                Muted = false,
            });
        }

        return
        [
            new StrophePlanEntry
            {
                StropheIndex = 1,
                LeadOrnamentLevel = 0,
                AccompanimentSlots = slots,
            },
        ];
    }

    private static List<MidiTrackSummary> SafeInspect(string path)
    {
        try
        {
            return PreviewAudioService.InspectTracks(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"[Session] SafeInspect failed for '{path}': {ex.Message}");
            return [];
        }
    }

    /// <summary>(Re)builds the automatic strophe plan in the background.</summary>
    public async Task RegenerateDefaultPlanAsync(bool markEdited)
    {
        if (!HasMidi)
            return;
        int req = ++_planRequestId;
        IsPlanBusy = true;
        try
        {
            var opts = BuildPreviewOptions(includePlan: false);
            var plan = await Task.Run(() =>
            {
                try { return PreviewAudioService.BuildDefaultStrophePlan(opts); }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Session] BuildDefaultStrophePlan failed: {ex.Message}");
                    return new List<StrophePlanEntry>();
                }
            });
            if (req != _planRequestId)
                return;
            StrophePlan = plan;
            _arrangementEdited = markEdited;
            StrophePlanReplaced?.Invoke();
        }
        finally
        {
            if (req == _planRequestId)
                IsPlanBusy = false;
        }
    }

    public bool IsArrangementEdited => _arrangementEdited;

    /// <summary>Marks the strophe plan as user-edited (it will be passed to the converter).</summary>
    public void MarkArrangementEdited()
    {
        _arrangementEdited = true;
        OptionsChanged?.Invoke();
    }

    public void NotifyTracksChanged()
    {
        TracksChanged?.Invoke();
        OptionsChanged?.Invoke();
    }

    public bool HasCustomTrackOverrides =>
        TrackOverrides.Any(o => !o.Enabled
            || o.ProgramOverride.HasValue
            || o.Role != TrackRoleOverride.Auto
            || !string.IsNullOrWhiteSpace(o.SidFontEntryId)
            || !string.IsNullOrWhiteSpace(o.SidFontTierKind));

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

    public void SaveAutoSaveSnapshot()
    {
        if (IsSecondaryInstance)
            return;
        try
        {
            SaveCurrentToActiveSubtune();
            SaveProject(AutoSavePath);
            _autoSaveDirty = false;
        }
        catch
        {
            // Never throw from background auto-save
        }
    }

    public bool TryRestoreAutoSave()
    {
        if (!File.Exists(AutoSavePath))
            return false;
        try
        {
            LoadProject(AutoSavePath);
            UndoHistory.Clear();
            _autoSaveDirty = false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool _loadingProject;
    internal bool IsLoadingProject => _loadingProject;

    public void LoadProject(string path)
    {
        var proj = ProjectArchive.Load(path);
        string? projectDir = Path.GetDirectoryName(Path.GetFullPath(path));
        var m = proj.Manifest;
        var src = m.Source;

        string? resolvedSngPath = null;
        string? resolvedMidiPath = null;
        if (proj.EmbeddedSourceBytes is { Length: > 0 } raw)
        {
            string defaultName = string.Equals(src.InputKind, "sng", StringComparison.OrdinalIgnoreCase) ? "song.sng" : "song.mid";
            string rawName = !string.IsNullOrWhiteSpace(src.OriginalFileName)
                ? Path.GetFileName(src.OriginalFileName)
                : "";
            string fileName = (string.IsNullOrWhiteSpace(rawName) || rawName is "." or "..") ? defaultName : rawName;
            string hexSha = string.Concat((src.MidiSha256 ?? "").Where(Uri.IsHexDigit));
            string subKey = hexSha.Length >= 8
                ? hexSha[..Math.Min(12, hexSha.Length)].ToLowerInvariant()
                : Guid.NewGuid().ToString("N")[..12];
            string cacheDir = Path.Combine(ProjectSourceCacheDir, subKey);
            Directory.CreateDirectory(cacheDir);
            string extractedPath = Path.Combine(cacheDir, fileName);
            File.WriteAllBytes(extractedPath, raw);
            if (string.Equals(src.InputKind, "sng", StringComparison.OrdinalIgnoreCase))
                resolvedSngPath = extractedPath;
            else
                resolvedMidiPath = extractedPath;
        }
        else if (string.Equals(src.InputKind, "midi", StringComparison.OrdinalIgnoreCase)
            || (!string.Equals(src.InputKind, "sng", StringComparison.OrdinalIgnoreCase)
                && (!string.IsNullOrWhiteSpace(src.MidiPath) || !string.IsNullOrWhiteSpace(src.MidiRelativePath))))
        {
            resolvedMidiPath = ProjectArchive.ResolveExistingPath(projectDir, src.MidiRelativePath, src.MidiPath);
        }
        else if (string.Equals(src.InputKind, "sng", StringComparison.OrdinalIgnoreCase))
        {
            resolvedSngPath = ProjectArchive.ResolveExistingPath(projectDir, src.MidiRelativePath, proj.Tracker.StandaloneSong?.ImportedSngPath);
        }

        _suspendOptionEvents = true;
        _loadingProject = true;
        try
        {
        try
        {
            // Reset all transient session state first so same-path reloads, "none", or missing sources never leave stale data.
            UndoHistory.Clear();
            TrackerBaselineArrangement = null;
            _planRequestId++;
            IsPlanBusy = false;
            PreviewAudioService.ClearSidInstruments();
            InputPath = "";
            OutputPath = "";
            SoundFontPath = "";
            StandaloneSong = null;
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

            if (!string.IsNullOrWhiteSpace(resolvedSngPath) && File.Exists(resolvedSngPath))
            {
                LoadSngFile(resolvedSngPath);
            }
            else if (!string.IsNullOrWhiteSpace(resolvedMidiPath) && File.Exists(resolvedMidiPath))
            {
                InputPath = resolvedMidiPath;
            }
            else if (proj.EmbeddedSourceBytes is not { Length: > 0 })
            {
                if (string.Equals(src.InputKind, "midi", StringComparison.OrdinalIgnoreCase))
                {
                    MissingProjectSourcePath = src.OriginalFileName ?? src.MidiRelativePath ?? src.MidiPath ?? "song.mid";
                    NotifyMessage($"WARNING: Project source MIDI file not found: {MissingProjectSourcePath}");
                }
                else if (string.Equals(src.InputKind, "sng", StringComparison.OrdinalIgnoreCase))
                {
                    MissingProjectSourcePath = src.OriginalFileName ?? src.MidiRelativePath ?? proj.Tracker.StandaloneSong?.ImportedSngPath ?? "song.sng";
                    NotifyMessage($"WARNING: Project source SNG file not found: {MissingProjectSourcePath}");
                }
            }
            _planRequestId++;

            bool isAutoSave = string.Equals(Path.GetFullPath(path), Path.GetFullPath(AutoSavePath), StringComparison.OrdinalIgnoreCase);
            ActiveProjectPath = isAutoSave ? null : Path.GetFullPath(path);
            _activeProjectCreatedUtc = string.IsNullOrWhiteSpace(m.CreatedUtc) ? null : m.CreatedUtc;

            // Restore hardware & engine settings
            NumSidsIndex = Math.Clamp(m.Hardware.NumSids - 1, 0, 2);
            if (m.Hardware.SidModels.Count > 0)
                Sid1ModelIndex = string.Equals(m.Hardware.SidModels[0], "6581", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            if (m.Hardware.SidModels.Count > 1)
                Sid2ModelIndex = string.Equals(m.Hardware.SidModels[1], "6581", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            if (m.Hardware.SidModels.Count > 2)
                Sid3ModelIndex = string.Equals(m.Hardware.SidModels[2], "6581", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            // GTUltra's gt2reloc CLI only assembles SID2BASE=$D420; clamp any legacy address on load.
            Sid2Address = "$D420";
            VideoStandardIndex = m.Hardware.VideoStandard == VideoStandard.Ntsc ? 1 : 0;
            Multispeed = Math.Clamp(m.Hardware.Multispeed, 0, 16);
            ViceStereoModeIndex = Math.Clamp(m.Hardware.ViceStereoPreviewMode, 0, 2);

            StrophesIndex = m.Engine.Strophes is >= 1 and <= 6 ? m.Engine.Strophes.Value : 0;
            AccompanyModeIndex = m.Engine.Accompany switch { AccompanimentMode.On => 1, AccompanimentMode.Off => 2, _ => 0 };
            if (!string.IsNullOrWhiteSpace(m.Engine.AccompanyStyle))
            {
                int styleIdx = StyleOptions.ToList().FindIndex(s =>
                    string.Equals(s.Id, m.Engine.AccompanyStyle, StringComparison.OrdinalIgnoreCase));
                if (styleIdx >= 0) AccompanyStyleIndex = styleIdx;
            }
            VoiceAllocIndex = m.Engine.VoiceAlloc switch { VoiceAllocationMode.Fixed => 1, VoiceAllocationMode.Poly => 2, _ => 0 };
            StereoStageIndex = m.Engine.StereoStage == StereoStageMode.Spectral ? 1 : 0;
            FilterRoutingIndex = Math.Clamp((int)m.Engine.FilterRouting, 0, 2);
            AudibilityIndex = m.Engine.AudibilityMode == AudibilityMode.Relaxed ? 1 : 0;
            Layering = m.Engine.Layering;
            ReverbIndex = m.Engine.Reverb switch { true => 1, false => 2, _ => 0 };
            Brightness = m.Engine.Brightness;
            NoMasterVol = m.Engine.NoMasterVol;
            FidelityReport = m.Engine.FidelityReport;
            Autotune = m.Engine.Autotune;
            AutotuneAlways = m.Engine.AutotuneAlways;
            TempoText = m.Engine.TrackerTempo?.ToString() ?? "";
            MaxRamBytesText = m.Engine.MaxRamBytes?.ToString() ?? "";
            Array.Clear(ChannelPatternLens);
            if (m.Engine.ChannelPatternLens is { Length: > 0 } loadedLens)
                Array.Copy(loadedLens, ChannelPatternLens, Math.Min(loadedLens.Length, ChannelPatternLens.Length));

            SongTitle = m.SongTitle ?? "";
            Author = m.Author ?? "";
            Copyright = m.Copyright ?? "";
            if (!string.IsNullOrWhiteSpace(src.OutputPath))
                OutputPath = src.OutputPath;

            if (ProjectArchive.ResolveExistingPath(projectDir, src.SoundFontRelativePath, src.SoundFontPath) is { } sf2Path)
                SoundFontPath = sf2Path;
            if (ProjectArchive.ResolveExistingPath(projectDir, null, src.AudioRefMapPath) is { } refMapPath)
            {
                ActiveAudioRefMapPath = refMapPath;
                try
                {
                    ActiveAudioRefMap = ChipForge.Core.Audio2Sid.AudioRefMap.Load(refMapPath);
                }
                catch (Exception ex)
                {
                    ActiveAudioRefMap = null;
                    NotifyMessage($"WARNING: Failed to load AudioRefMap '{refMapPath}': {ex.Message}");
                }
            }
            UseSidFont = src.UseSidFont;
            EmbedSourceMidi = src.EmbedSourceMidi;
            if (src.SidFontRefs.Count > 0)
            {
                var resolvedPacks = src.SidFontRefs
                    .Select(r => ProjectArchive.ResolveExistingPath(projectDir, r.RelativePath, r.Path))
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .ToList();
                ActiveSidFontPaths = resolvedPacks.Count > 0 ? string.Join(";", resolvedPacks!) : null;
                ActiveSidFontStack = !string.IsNullOrWhiteSpace(ActiveSidFontPaths)
                    ? SidFontStack.LoadFromPathSpec(ActiveSidFontPaths)
                    : null;
                if (ActiveSidFontStack is { Packs.Count: > 0 } loadedStack)
                {
                    var affectedPackLabels = new List<string>();
                    int totalAffectedEntries = 0;
                    int totalAffectedLayers = 0;
                    foreach (var pack in loadedStack.Packs)
                    {
                        var (affectedEntries, affectedLayers) = SidFontArchive.CountNoWaveformLayers(pack.Bank);
                        if (affectedLayers > 0)
                        {
                            string packLabel = !string.IsNullOrWhiteSpace(pack.Manifest.Name)
                                ? pack.Manifest.Name
                                : (!string.IsNullOrWhiteSpace(pack.Manifest.Id) ? pack.Manifest.Id : "SidFont");
                            affectedPackLabels.Add(packLabel);
                            totalAffectedEntries += affectedEntries;
                            totalAffectedLayers += affectedLayers;
                        }
                    }

                    if (totalAffectedLayers > 0)
                    {
                        NotifyStatus(Loc.Format(
                            "SidFontLegacyNoWfWarning",
                            string.Join(", ", affectedPackLabels),
                            totalAffectedLayers,
                            totalAffectedEntries));
                    }
                }
            }
            else
            {
                ActiveSidFontPaths = null;
                ActiveSidFontStack = null;
            }
        }
        finally
        {
            _suspendOptionEvents = false;
        }

        var byTrk = proj.Arrangement.Tracks.ToDictionary(t => t.TrackIndex);
        foreach (var ov in TrackOverrides)
        {
            if (byTrk.TryGetValue(ov.TrackIndex, out var loaded))
            {
                ov.Enabled = loaded.Enabled;
                ov.ProgramOverride = loaded.ProgramOverride;
                ov.Role = loaded.Role;
                ov.SidFontEntryId = loaded.SidFontEntryId;
                ov.SidFontEntryName = loaded.SidFontEntryName;
                ov.SidFontTierKind = loaded.SidFontTierKind;
            }
        }
        if (TrackOverrides.Count == 0 && proj.Arrangement.Tracks.Count > 0)
            TrackOverrides = proj.Arrangement.Tracks.Select(t => t.Clone()).ToList();

        if (proj.Arrangement.StrophePlan.Count > 0)
        {
            _planRequestId++;
            StrophePlan = proj.Arrangement.StrophePlan.Select(s => s.Clone()).ToList();
            _arrangementEdited = true;
            StrophePlanReplaced?.Invoke();
        }
        else if (TrackSummaries.Count == 0)
        {
            StrophePlan = [];
            StrophePlanReplaced?.Invoke();
        }

        TrackerBookmarks = proj.Arrangement.TrackerBookmarks.Select(b => b.Clone()).ToList();
        ChordTrack = proj.Arrangement.ChordTrack.Select(c => c.Clone()).ToList();
        Subtunes = proj.Tracker.Subtunes.Count > 0
            ? proj.Tracker.Subtunes.Select(s => s.Clone()).ToList()
            : [new SubtuneEntry { Name = "00 Main" }];
        foreach (var sub in Subtunes)
        {
            if (sub.MutableArrangement is not null)
                _subtuneMutableArrangements.AddOrUpdate(sub, sub.MutableArrangement.Clone());
        }
        if (!string.IsNullOrWhiteSpace(resolvedSngPath))
        {
            foreach (var sub in Subtunes)
            {
                if (sub.StandaloneSong is not null && !string.IsNullOrWhiteSpace(sub.StandaloneSong.ImportedSngPath))
                    sub.StandaloneSong.ImportedSngPath = resolvedSngPath;
            }
        }
        ActiveSubtuneIndex = Math.Clamp(m.ActiveSubtuneIndex, 0, Math.Max(0, Subtunes.Count - 1));
        if (ActiveSubtuneIndex < Subtunes.Count)
        {
            var curSub = Subtunes[ActiveSubtuneIndex];
            TrackerOverrides = curSub.TrackerOverrides.Select(o => o.Clone()).ToList();
            if (Subtunes.Count > 1 || curSub.Bookmarks.Count > 0) TrackerBookmarks = curSub.Bookmarks.Select(b => b.Clone()).ToList();
            if (Subtunes.Count > 1 || curSub.Chords.Count > 0) ChordTrack = curSub.Chords.Select(c => c.Clone()).ToList();
            if (curSub.ChannelPatternLens is { Length: > 0 } subLens)
            {
                Array.Clear(ChannelPatternLens);
                Array.Copy(subLens, ChannelPatternLens, Math.Min(subLens.Length, ChannelPatternLens.Length));
            }
        }
        else
        {
            TrackerOverrides = [];
        }
        OnPropertyChanged(nameof(ActiveSubtuneIndex));
        BypassTrackerEdits = proj.Tracker.BypassTrackerEdits;
        var subMutArr = ActiveSubtuneIndex < Subtunes.Count
            ? Subtunes[ActiveSubtuneIndex].MutableArrangement?.Clone()
            : null;
        MutableArrangement = ActiveSubtuneIndex > 0
            ? (subMutArr ?? proj.Tracker.MutableArrangement?.Clone())
            : (proj.Tracker.MutableArrangement?.Clone() ?? subMutArr);
        if (MutableArrangement is not null && ActiveSubtuneIndex < Subtunes.Count)
        {
            Subtunes[ActiveSubtuneIndex].MutableArrangement = MutableArrangement.Clone();
            _subtuneMutableArrangements.AddOrUpdate(Subtunes[ActiveSubtuneIndex], MutableArrangement.Clone());
        }
        if (proj.Tracker.StandaloneSong is not null)
        {
            StandaloneSong = proj.Tracker.StandaloneSong.Clone();
            if (!string.IsNullOrWhiteSpace(resolvedSngPath))
                StandaloneSong.ImportedSngPath = resolvedSngPath;
            OnPropertyChanged(nameof(IsStandaloneMode));
            OnPropertyChanged(nameof(HasActiveSong));
            OnPropertyChanged(nameof(MidiFileName));
        }
        else
        {
            OnPropertyChanged(nameof(IsStandaloneMode));
            OnPropertyChanged(nameof(HasActiveSong));
            OnPropertyChanged(nameof(MidiFileName));
        }

        SavedActiveWorkspace = m.ActiveWorkspace;
        SavedLoopStartSec = m.LoopStartSec;
        SavedLoopEndSec = m.LoopEndSec;

        PreviewAudioService.RestoreProjectInstruments(proj.Instruments);
        PreviewAudioService.SetActiveMixOptimizationLayer(proj.Arrangement.MixOptimization);
        TracksChanged?.Invoke();
        OptionsChanged?.Invoke();
        ProjectLoaded?.Invoke();
        }
        finally
        {
            _loadingProject = false;
        }
    }

    public void SaveProject(string path)
    {
        SaveCurrentToActiveSubtune();
        foreach (var sub in Subtunes)
        {
            if (sub.StandaloneSong is null
                && sub.MutableArrangement is null
                && _subtuneMutableArrangements.TryGetValue(sub, out var cachedArr))
            {
                sub.MutableArrangement = cachedArr.Clone();
            }
        }
        string fullPath = Path.GetFullPath(path);
        string? projectDir = Path.GetDirectoryName(fullPath);

        if (CaptureUiState is { } capture)
        {
            var (ws, loopStart, loopEnd) = capture();
            SavedActiveWorkspace = ws;
            SavedLoopStartSec = loopStart;
            SavedLoopEndSec = loopEnd;
        }

        bool isAutoSave = string.Equals(fullPath, Path.GetFullPath(AutoSavePath), StringComparison.OrdinalIgnoreCase);
        string createdUtc = !string.IsNullOrWhiteSpace(_activeProjectCreatedUtc)
            ? _activeProjectCreatedUtc
            : DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        if (!isAutoSave)
        {
            _activeProjectCreatedUtc = createdUtc;
            ActiveProjectPath = fullPath;
        }

        string? primarySngPath = StandaloneSong?.ImportedSngPath
            ?? Subtunes.Select(s => s.StandaloneSong?.ImportedSngPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
        string inputKind = HasMidi
            ? "midi"
            : (!string.IsNullOrWhiteSpace(primarySngPath)
                ? "sng"
                : (IsStandaloneMode || Subtunes.Any(s => s.StandaloneSong is not null) ? "standalone" : "none"));

        string? srcFilePath = inputKind switch
        {
            "midi" when !string.IsNullOrWhiteSpace(InputPath) && File.Exists(InputPath) => InputPath,
            "sng" when !string.IsNullOrWhiteSpace(primarySngPath) && File.Exists(primarySngPath) => primarySngPath,
            _ => null,
        };

        byte[]? embeddedBytes = null;
        string? embeddedEntry = null;
        if (EmbedSourceMidi && srcFilePath is not null)
        {
            embeddedBytes = File.ReadAllBytes(srcFilePath);
            embeddedEntry = inputKind == "sng" ? "source/song.sng" : "source/song.mid";
        }

        var sidFontRefs = (ActiveSidFontPaths ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => new ProjectSidFontRef
            {
                Path = p,
                RelativePath = ProjectArchive.MakeRelativePathSafe(projectDir, p),
            })
            .ToList();

        TryBuildOptions(out var opts, out _);
        var proj = new ChipForgeProjectFile
        {
            Manifest = new ProjectManifest
            {
                CreatedUtc = createdUtc,
                SongTitle = NullIfBlank(SongTitle),
                Author = NullIfBlank(Author),
                Copyright = NullIfBlank(Copyright),
                ActiveWorkspace = SavedActiveWorkspace,
                ActiveSubtuneIndex = ActiveSubtuneIndex,
                LoopStartSec = SavedLoopStartSec,
                LoopEndSec = SavedLoopEndSec,
                Source = new ProjectSourceSpec
                {
                    InputKind = inputKind,
                    EmbeddedSourceEntry = embeddedEntry,
                    OriginalFileName = srcFilePath is not null ? Path.GetFileName(srcFilePath) : null,
                    MidiPath = NullIfBlank(srcFilePath ?? InputPath),
                    MidiRelativePath = ProjectArchive.MakeRelativePathSafe(projectDir, srcFilePath ?? NullIfBlank(InputPath)),
                    MidiSha256 = ProjectArchive.ComputeFileSha256(srcFilePath),
                    OutputPath = NullIfBlank(OutputPath),
                    SoundFontPath = NullIfBlank(SoundFontPath),
                    SoundFontRelativePath = ProjectArchive.MakeRelativePathSafe(projectDir, NullIfBlank(SoundFontPath)),
                    AudioRefMapPath = NullIfBlank(ActiveAudioRefMapPath),
                    UseSidFont = UseSidFont,
                    EmbedSourceMidi = EmbedSourceMidi,
                    SidFontRefs = sidFontRefs,
                },
                Hardware = new ProjectHardwareSpec
                {
                    NumSids = NumSids,
                    SidModels =
                    [
                        Sid1ModelIndex == 1 ? "6581" : "8580",
                        Sid2ModelIndex == 1 ? "6581" : "8580",
                        Sid3ModelIndex == 1 ? "6581" : "8580",
                    ],
                    Sid2Address = Sid2Address,
                    VideoStandard = VideoStandardIndex == 1 ? VideoStandard.Ntsc : VideoStandard.Pal,
                    Multispeed = Multispeed,
                    ViceStereoPreviewMode = ViceStereoModeIndex,
                },
                Engine = new ProjectEngineSpec
                {
                    Accompany = AccompanyModeIndex switch { 1 => AccompanimentMode.On, 2 => AccompanimentMode.Off, _ => AccompanimentMode.Auto },
                    AccompanyStyle = AccompanyStyleId,
                    Strophes = StrophesValue,
                    VoiceAlloc = VoiceAllocIndex switch { 1 => VoiceAllocationMode.Fixed, 2 => VoiceAllocationMode.Poly, _ => VoiceAllocationMode.Auto },
                    StereoStage = StereoStageIndex == 1 ? StereoStageMode.Spectral : StereoStageMode.Orchestral,
                    FilterRouting = (FilterRoutingMode)Math.Clamp(FilterRoutingIndex, 0, 2),
                    AudibilityMode = AudibilityIndex == 1 ? AudibilityMode.Relaxed : AudibilityMode.Conservative,
                    Layering = Layering,
                    Reverb = ReverbIndex switch { 1 => true, 2 => false, _ => null },
                    Brightness = Math.Round(Brightness, 2),
                    NoMasterVol = NoMasterVol,
                    FidelityReport = FidelityReport,
                    Autotune = opts?.Autotune ?? Autotune,
                    AutotuneAlways = AutotuneAlways,
                    TrackerTempo = opts?.TrackerTempo,
                    PatternLen = opts?.PatternLen,
                    ChannelPatternLens = SnapshotChannelPatternLens(),
                    MaxRamBytes = opts?.MaxRamBytes,
                },
            },
            Instruments = PreviewAudioService.ExportProjectInstruments(),
            Arrangement = new ProjectArrangementData
            {
                Tracks = TrackOverrides.Select(t => t.Clone()).ToList(),
                StrophePlan = StrophePlan.Select(s => s.Clone()).ToList(),
                ChordTrack = ChordTrack.Select(c => c.Clone()).ToList(),
                TrackerBookmarks = TrackerBookmarks.Select(b => b.Clone()).ToList(),
                MixOptimization = PreviewAudioService.GetActiveMixOptimizationLayer(),
            },
            Tracker = new ProjectTrackerData
            {
                Subtunes = Subtunes.Select(s => s.Clone()).ToList(),
                BypassTrackerEdits = BypassTrackerEdits,
                StandaloneSong = StandaloneSong?.Clone(),
                MutableArrangement = MutableArrangement?.Clone(),
            },
            EmbeddedSourceBytes = embeddedBytes,
        };
        ProjectArchive.Save(path, proj);
    }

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
        opts.MutableArrangement = MutableArrangement?.Clone();
        return opts;
    }

    public static ConversionOptions CloneOptions(ConversionOptions src, string midiPath, string? sngPath) => new()
    {
        MidiPath = midiPath,
        SngPath = sngPath,
        SongTitle = src.SongTitle,
        Author = src.Author,
        Copyright = src.Copyright,
        SidModel = src.SidModel,
        SidModels = src.SidModels,
        NumSids = src.NumSids,
        Sid2Address = src.Sid2Address,
        StereoStage = src.StereoStage,
        ViceStereoPreviewMode = src.ViceStereoPreviewMode,
        Multispeed = src.Multispeed,
        TrackerTempo = src.TrackerTempo,
        PatternLen = src.PatternLen,
        ChannelPatternLens = src.ChannelPatternLens?.ToArray(),
        VoiceAlloc = src.VoiceAlloc,
        Reverb = src.Reverb,
        AudibilityMode = src.AudibilityMode,
        Accompany = src.Accompany,
        AccompanyStyle = src.AccompanyStyle,
        Autotune = src.Autotune,
        AutotuneAlways = src.AutotuneAlways,
        SidFontStack = src.SidFontStack,
        SidFontPath = src.SidFontPath,
        AudioRefMap = src.AudioRefMap,
        AudioRefMapPath = src.AudioRefMapPath,
        SoundFontPath = src.SoundFontPath,
        Brightness = src.Brightness,
        FilterRouting = src.FilterRouting,
        Layering = src.Layering,
        MaxRamBytes = src.MaxRamBytes,
        NoMasterVol = src.NoMasterVol,
        FidelityReport = src.FidelityReport,
        Gt2RelocPath = src.Gt2RelocPath,
        Zx02Path = src.Zx02Path,
        Strophes = src.Strophes,
        VideoStandard = src.VideoStandard,
        TrackOverrides = src.TrackOverrides,
        StrophePlan = src.StrophePlan,
        TrackerOverrides = src.TrackerOverrides,
        Subtunes = src.Subtunes?.Select(s => s.Clone()).ToList(),
        StandaloneSong = src.StandaloneSong?.Clone(),
        MutableArrangement = src.MutableArrangement?.Clone(),
        CustomInstruments = src.CustomInstruments,
    };

    // ───────────────────────────── CLI preview ─────────────────────────────

    public string BuildCliPreview()
    {
        if (IsStandaloneMode)
        {
            if (!string.IsNullOrWhiteSpace(StandaloneSong?.ImportedSngPath))
                return $"# Standalone SNG: {Path.GetFileName(StandaloneSong.ImportedSngPath)}";
            string standaloneTitle = NullIfBlank(SongTitle) ?? "Untitled SID";
            return string.Format(CultureInfo.InvariantCulture,
                "# Standalone SID: {0} ({1}x SID, {2:F0} BPM, {3}/{4})",
                standaloneTitle, NumSids, StandaloneSong?.Bpm ?? 120.0, StandaloneSong?.TsNum ?? 4, StandaloneSong?.TsDen ?? 4);
        }

        var args = new List<string> { "chipforge" };
        args.Add(QuoteArg(NullIfBlank(InputPath) ?? "<input.mid>"));

        var sngPath = NullIfBlank(OutputPath);
        if (sngPath is not null && !IsBatch) { args.Add("-o"); args.Add(QuoteArg(sngPath)); }
        else if (IsBatch && sngPath is not null) { args.Add("--out-dir"); args.Add(QuoteArg(sngPath)); }

        if (IsBatch && Recursive) args.Add("--recursive");

        if (NumSids > 1) args.Add($"--num-sids {NumSids}");

        var sid1 = ModelName(Sid1ModelIndex);
        if (NumSids > 1)
        {
            var sid2 = ModelName(Sid2ModelIndex);
            var sid3 = ModelName(Sid3ModelIndex);
            args.Add(NumSids == 2 ? $"--sid-models {sid1},{sid2}" : $"--sid-models {sid1},{sid2},{sid3}");
            if (StereoStageIndex == 1) args.Add("--stereo-stage spectral");
        }
        else if (sid1 != "8580")
        {
            args.Add($"--sid-model {sid1}");
        }

        if (Multispeed != 1) args.Add($"--multispeed {Multispeed}");
        if (StrophesValue is { } st) args.Add($"--strophes {st}");
        if (VideoStandardIndex == 1) args.Add("--video-standard ntsc");
        if (NullIfBlank(TempoText) is { } tempo) args.Add($"--tempo {tempo}");
        if (VoiceAllocIndex == 1) args.Add("--voice-alloc fixed");
        else if (VoiceAllocIndex == 2) args.Add("--voice-alloc poly");
        if (ReverbIndex == 1) args.Add("--reverb");
        else if (ReverbIndex == 2) args.Add("--no-reverb");
        if (AudibilityIndex == 1) args.Add("--audibility-mode relaxed");
        if (AccompanyModeIndex == 1) args.Add("--accompany always");
        else if (AccompanyModeIndex == 2) args.Add("--accompany off");
        var styleId = AccompanyStyleId;
        if (!styleId.Equals("auto", StringComparison.OrdinalIgnoreCase)) args.Add($"--accompany-style {styleId}");
        if (!Layering) args.Add("--no-layering");
        if (NoMasterVol) args.Add("--no-master-vol");
        if (FidelityReport) args.Add("--fidelity");
        if (NullIfBlank(MaxRamBytesText) is { } maxRam) args.Add($"--max-ram-bytes {maxRam}");

        if (UseSidFont && NullIfBlank(ActiveSidFontPaths) is { } sfPaths)
            args.Add($"--sidfont {QuoteArg(sfPaths)}");
        if (Autotune)
        {
            args.Add("--autotune");
            if (AutotuneAlways) args.Add("--autotune-always");
            if (NullIfBlank(SoundFontPath) is { } sf2) args.Add($"--soundfont {QuoteArg(sf2)}");
            double bright = Math.Round(Brightness, 2);
            if (Math.Abs(bright) > 0.001) args.Add($"--brightness {bright.ToString("0.##", CultureInfo.InvariantCulture)}");
            if (FilterRoutingIndex == 1) args.Add("--filter-routing separate");
            else if (FilterRoutingIndex == 2) args.Add("--filter-routing all");
        }

        if (NullIfBlank(SongTitle) is { } title) args.Add($"--title {QuoteArg(title)}");
        if (NullIfBlank(Author) is { } author) args.Add($"--author {QuoteArg(author)}");
        if (NullIfBlank(Copyright) is { } copy) args.Add($"--copyright {QuoteArg(copy)}");

        return string.Join(' ', args);
    }

    // ───────────────────────────── Helpers ─────────────────────────────

    public static string QuoteArg(string val) => val.Contains(' ') ? $"\"{val}\"" : val;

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
