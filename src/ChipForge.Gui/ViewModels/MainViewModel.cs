using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public enum Workspace { Project = 0, Tracks = 1, Arrangement = 2, Timeline = 3, Tracker = 4, Synth = 5, SidFont = 6, Tools = 7 }

/// <summary>
/// Root view model of the single-window workstation. Aggregates the project session, services and
/// workspace view models, and owns shell UI state (active workspace, drawers, theme, language).
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly DispatcherTimer _settingsSaveTimer;
    private readonly DispatcherTimer _toastTimer;
    private int _lastNumSids = 1;
    private bool _suppressSidGuard;
    private GuiToolSettings _settings = new();
    private bool _loadingSettings;

    public MainViewModel()
    {
        Session = new ProjectSession();
        Log = new LogService();
        Progress = new AppProgressService();
        Conversion = new ConversionController(Session, Log, Progress);
        Preview = new PreviewController(Session, Log, Progress);
        MidiInput = new MidiInputService();
        Tracks = new TracksViewModel(Session, Preview);
        Arrangement = new ArrangementViewModel(Session, Preview);
        Tracker = new TrackerViewModel(Session, Preview, MidiInput);
        Timeline = new TimelineViewModel(Session, Preview);
        Synth = new SynthViewModel(Session, Preview, Progress, MidiInput);
        SidFont = new SidFontViewModel(Session);
        Forge = new ForgeViewModel(Session, Preview, SidFont);
        SyncMidiInputRouting();

        Forge.InstrumentFinished += (toastMsg, outputPath, sf2Path) =>
        {
            ShowToast(toastMsg);
            if (!SidFont.IsPackLoaded(outputPath))
                SidFont.HotReloadPackAsync(outputPath, sf2Path).FireAndForget(Log.Post, "SidFont");
        };
        Forge.EntryUpdated += (outputPath, updatedEntry, updatedVisuals) =>
        {
            SidFont.ApplyLiveEntryUpdate(outputPath, updatedEntry, updatedVisuals);
        };
        Forge.InspectTileRequested += (outputPath, sf2Path, entryId, cellKey) =>
        {
            SidFont.InspectFromForgeAsync(outputPath, sf2Path, entryId, cellKey).FireAndForget(Log.Post, "SidFont");
            ActiveWorkspace = Workspace.SidFont;
        };
        SidFont.OptimizeInForgeRequested += (packPath, entry) => Forge.OpenForEntry(packPath, entry);
        SidFont.ForgeComboRequested += (packPath, comboSpec) => Forge.OpenForCombo(packPath, comboSpec);
        SidFont.StackChanged += () =>
        {
            Session.ActiveSidFontStack = SidFont.HasPacks ? SidFont.ActiveStack : null;
            Session.ActiveSidFontPaths = SidFont.HasPacks
                ? string.Join(';', SidFont.LoadedPacks.Select(p => p.Path).Where(p => !string.IsNullOrWhiteSpace(p)))
                : null;
            UpdateCliPreview();
            ScheduleSave();
        };
        SidFont.CollapsedCategoriesChanged += ScheduleSave;
        Forge.PropertyChanged += (_, _) => ScheduleSave();

        Session.Message += m => Log.Append(m);
        Session.StatusNoticeRequested += msg =>
        {
            if (!string.IsNullOrWhiteSpace(msg))
                ShowToast(msg, 4200);
        };
        Session.OptionsChanged += OnOptionsChanged;
        Session.UndoHistory.HistoryChanged += OnUndoHistoryChanged;
        Session.CaptureUiState = () => ((int)ActiveWorkspace, Preview.LoopStartSec, Preview.LoopEndSec);
        Session.ProjectLoaded += () =>
        {
            if (Session.SavedActiveWorkspace is >= 0 and <= 7)
                ActiveWorkspace = (Workspace)Session.SavedActiveWorkspace;
            if (Session.SavedLoopEndSec > Session.SavedLoopStartSec)
                Preview.SetLoop(Session.SavedLoopStartSec, Session.SavedLoopEndSec);
            else
                Preview.ClearLoop();
        };
        Session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProjectSession.Multispeed) && !_loadingSettings)
                SidFont.SyncDefaultPackForMultispeed(Session.Multispeed);
            if (e.PropertyName is nameof(ProjectSession.HasMidi) or nameof(ProjectSession.IsBatch))
            {
                OnPropertyChanged(nameof(ShowCliPreview));
                OnPropertyChanged(nameof(StatusBarContextText));
                OnPropertyChanged(nameof(StatusBarContextTip));
            }
        };
        Tracker.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TrackerViewModel.SelectedSubColumn))
            {
                OnPropertyChanged(nameof(StatusBarContextText));
                OnPropertyChanged(nameof(StatusBarContextTip));
            }
        };
        Session.StrophePlanReplaced += Preview.NotifySectionsChanged;
        Synth.InstrumentsChanged += Arrangement.RefreshInstrumentItems;
        Synth.InstrumentsChanged += Timeline.RefreshInstrumentItems;
        Preview.SidInstrumentsRefreshed += Synth.RefreshInstruments;
        Preview.InstrumentWarningRaised += msg =>
        {
            if (!string.IsNullOrWhiteSpace(msg))
                ShowToast(msg);
        };
        Tracker.StatusNoticeRequested += msg =>
        {
            if (!string.IsNullOrWhiteSpace(msg))
                ShowToast(msg, 3600);
        };
        Arrangement.EditInstrumentRequested += id =>
        {
            CanReturnToTracker = false;
            Synth.Select(id);
            ActiveWorkspace = Workspace.Synth;
        };
        Tracks.OpenComboComposerRequested += (progs, name) =>
        {
            SidFont.OpenComboComposerWithPrograms(progs, name);
            ActiveWorkspace = Workspace.SidFont;
        };
        Arrangement.OpenComboComposerRequested += (progs, name) =>
        {
            SidFont.OpenComboComposerWithPrograms(progs, name);
            ActiveWorkspace = Workspace.SidFont;
        };
        Tracker.EditInstrumentRequested += id =>
        {
            CanReturnToTracker = true;
            Synth.Select(id);
            ActiveWorkspace = Workspace.Synth;
        };
        Timeline.OpenPatternInTrackerRequested += (ch, entry) =>
        {
            Tracker.RefreshFromPreview();
            Tracker.JumpToOrderEntry(ch, entry, seekPlayback: true, enterSinglePattern: true);
            ActiveWorkspace = Workspace.Tracker;
        };
        Log.ErrorLogged += _ => { if (AutoOpenConsoleOnError) ConsoleOpen = true; };
        Loc.Instance.PropertyChanged += OnLocalePropertyChanged;

        _settingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _settingsSaveTimer.Tick += (_, _) => { _settingsSaveTimer.Stop(); SaveSettings(); };
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2800) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); IsToastVisible = false; };

        Languages = Loc.Instance.AvailableLanguages.Select(l => l.ToUpperInvariant()).ToList();
        LoadSettings();
        _lastNumSids = Session.NumSids;
        Session.ShouldDeferChannelShrink = () =>
            !_suppressSidGuard
            && !Session.IsLoadingProject
            && !Session.IsSidReductionPromptSuppressed
            && !Session.UndoHistory.IsRestoring
            && ConfirmReduceSidCountAsync is not null
            && Session.HasActiveSong
            && Tracker.HasSnapshot
            && (Session.IsStandaloneMode || Session.HasUnsavedChanges);
        Session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProjectSession.NumSidsIndex))
                OnSessionNumSidsChanged();
        };
        UpdateCliPreview();
    }

    public ProjectSession Session { get; }
    public LogService Log { get; }
    public AppProgressService Progress { get; }
    public ConversionController Conversion { get; }
    public PreviewController Preview { get; }
    public MidiInputService MidiInput { get; }
    public TracksViewModel Tracks { get; }
    public ArrangementViewModel Arrangement { get; }
    public TimelineViewModel Timeline { get; }
    public TrackerViewModel Tracker { get; }
    public SynthViewModel Synth { get; }
    public SidFontViewModel SidFont { get; }
    public ForgeViewModel Forge { get; }

    /// <summary>Window-bound UI actions (pickers, clipboard). Set by the main window after construction.</summary>
    public ShellActions Actions { get; set; } = null!;

    /// <summary>Optional confirmation prompt when reducing SID count on unsaved/standalone songs.</summary>
    public Func<int, int, Task<bool>>? ConfirmReduceSidCountAsync { get; set; }

    private void OnSessionNumSidsChanged()
    {
        int newSids = Session.NumSids;
        int oldSids = _lastNumSids;
        _lastNumSids = newSids;

        if (_suppressSidGuard || Session.IsLoadingProject || Session.IsSidReductionPromptSuppressed
            || Session.UndoHistory.IsRestoring
            || newSids >= oldSids || !Session.HasActiveSong || !Tracker.HasSnapshot)
            return;

        bool destructive = Session.IsStandaloneMode || Session.HasUnsavedChanges;
        if (destructive && ConfirmReduceSidCountAsync is { } confirm)
        {
            HandleDestructiveSidReductionAsync(oldSids, newSids, confirm).FireAndForget(context: "ReduceSidCount");
            return;
        }

        ShowToast(Loc.Format("SidCountReducedToast", newSids, newSids * 3), 4200);
    }

    private async Task HandleDestructiveSidReductionAsync(int oldSids, int newSids, Func<int, int, Task<bool>> confirm)
    {
        bool ok = await confirm(oldSids, newSids);
        if (!ok)
        {
            _suppressSidGuard = true;
            try
            {
                Session.NumSidsIndex = Math.Clamp(oldSids - 1, 0, 2);
                _lastNumSids = Session.NumSids;
            }
            finally
            {
                _suppressSidGuard = false;
            }
            return;
        }
        Session.SyncArrangementChannelsForNumSids(pruneExtraChannels: true);
        Session.NotifyTrackerOverridesChanged();
        ShowToast(Loc.Format("SidCountReducedToast", newSids, newSids * 3), 4200);
    }

    [ObservableProperty] private Workspace _activeWorkspace = Workspace.Project;
    [ObservableProperty] private bool _canReturnToTracker;
    [ObservableProperty] private bool _consoleOpen;
    [ObservableProperty] private double _consoleHeight = 135;
    [ObservableProperty] private bool _monitorOpen = true;
    [ObservableProperty] private bool _monitorStageOpen;
    [ObservableProperty] private bool _stageHud = true;
    [ObservableProperty] private bool _stageGlow = true;
    [ObservableProperty] private bool _stageVfdMode;
    [ObservableProperty] private bool _stageChipBus = true;
    [ObservableProperty] private bool _stageRoll = true;
    [ObservableProperty] private bool _stageSpectrum = true;
    [ObservableProperty] private bool _stageSwapSid23;
    [ObservableProperty] private bool _stageVfdLocalizeFilters;
    [ObservableProperty] private bool _stageRegs;
    [ObservableProperty] private bool _autoCheckUpdates = true;
    [ObservableProperty] private bool _autoCreateBlankSongOnLaunch = true;
    [ObservableProperty] private bool _hasAvailableUpdate;
    [ObservableProperty] private string _availableUpdateVersion = "";
    [ObservableProperty] private string _availableUpdateUrl = "";
    [ObservableProperty] private string? _availableWindowsInstallerUrl;
    [ObservableProperty] private string? _availableWindowsSha256Url;
    [ObservableProperty] private bool _isCheckingUpdates;
    [ObservableProperty] private bool _isInstallingUpdate;
    [ObservableProperty] private double _updateDownloadPercent;
    [ObservableProperty] private string _updateStatusText = "";
    private DateTimeOffset? _lastUpdateCheckUtc;
    [ObservableProperty] private string _cliPreview = "";
    [ObservableProperty] private string _toastMessage = "";
    [ObservableProperty] private bool _isToastVisible;

    public ObservableCollection<string> RecentFiles { get; } = [];

    public void ShowToast(string message, int durationMs = 2800)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Dispatcher.UIThread.Post(() =>
        {
            ToastMessage = message;
            IsToastVisible = true;
            _toastTimer.Stop();
            _toastTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 1000, 8000));
            _toastTimer.Start();
        });
    }

    public void AddRecentFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        string full = Path.GetFullPath(path);
        for (int i = RecentFiles.Count - 1; i >= 0; i--)
            if (string.Equals(RecentFiles[i], full, StringComparison.OrdinalIgnoreCase))
                RecentFiles.RemoveAt(i);
        RecentFiles.Insert(0, full);
        while (RecentFiles.Count > 8)
            RecentFiles.RemoveAt(RecentFiles.Count - 1);
        ScheduleSave();
    }

    public bool ShowCompactMonitor => MonitorOpen && !MonitorStageOpen;

    partial void OnMonitorStageOpenChanged(bool value) => OnPropertyChanged(nameof(ShowCompactMonitor));
    partial void OnStageHudChanged(bool value) => ScheduleSave();
    partial void OnStageGlowChanged(bool value) => ScheduleSave();
    partial void OnStageVfdModeChanged(bool value) => ScheduleSave();
    partial void OnStageChipBusChanged(bool value) => ScheduleSave();
    partial void OnStageRollChanged(bool value) => ScheduleSave();
    partial void OnStageSpectrumChanged(bool value) => ScheduleSave();
    partial void OnStageSwapSid23Changed(bool value) => ScheduleSave();
    partial void OnStageVfdLocalizeFiltersChanged(bool value) => ScheduleSave();
    partial void OnStageRegsChanged(bool value) => ScheduleSave();
    partial void OnAutoCheckUpdatesChanged(bool value) => ScheduleSave();
    partial void OnAutoCreateBlankSongOnLaunchChanged(bool value) => ScheduleSave();

    /// <summary>True when StatusBar should show the CLI converter command instead of standalone tracker hints.</summary>
    public bool ShowCliPreview => Session.HasMidi || Session.IsBatch;

    private bool IsTrackerFxColumnActive =>
        !ShowCliPreview
        && ActiveWorkspace == Workspace.Tracker
        && Tracker.SelectedSubColumn is TrackerSubColumn.FxCmd or TrackerSubColumn.FxDataHi or TrackerSubColumn.FxDataLo;

    public string StatusBarContextText => ShowCliPreview
        ? FormatCliSummary()
        : (IsTrackerFxColumnActive
            ? Loc.Instance["StatusBarTrackerFxHint"]
            : Loc.Instance["StatusBarStandaloneHint"]);

    private string FormatCliSummary()
    {
        string raw = (Session.InputPath ?? "").Trim().TrimEnd('\\', '/');
        string name = Session.HasMidi ? Session.MidiFileName : Path.GetFileName(raw);
        return string.IsNullOrWhiteSpace(name) ? CliPreview : $"{name} → .sng";
    }

    public string StatusBarContextTip => ShowCliPreview
        ? CliPreview
        : (IsTrackerFxColumnActive
            ? Loc.Instance["StatusBarTrackerFxHintTip"]
            : Loc.Instance["StatusBarStandaloneHintTip"]);

    /// <summary>Creates a blank playable SID song on interactive startup when enabled and no song/recovery is active.</summary>
    public async Task InitializeDefaultPlayableLaunchAsync()
    {
        if (!AutoCreateBlankSongOnLaunch || Session.HasActiveSong || Session.IsBatch)
            return;
        await Tracker.CreateNewStandaloneSongAsync();
        if (string.IsNullOrWhiteSpace(_settings.Workspace))
            ActiveWorkspace = Workspace.Tracker;
    }

    public string UpdatePillText => string.IsNullOrWhiteSpace(AvailableUpdateVersion)
        ? ""
        : $"↑ v{AvailableUpdateVersion}";

    public bool CanInstallWindowsUpdate =>
        OperatingSystem.IsWindows()
        && UpdateCheckService.IsTrustedGitHubUrl(AvailableWindowsInstallerUrl)
        && UpdateCheckService.IsTrustedGitHubUrl(AvailableWindowsSha256Url);

    partial void OnAvailableUpdateVersionChanged(string value) => OnPropertyChanged(nameof(UpdatePillText));
    partial void OnAvailableWindowsInstallerUrlChanged(string? value) => OnPropertyChanged(nameof(CanInstallWindowsUpdate));
    partial void OnAvailableWindowsSha256UrlChanged(string? value) => OnPropertyChanged(nameof(CanInstallWindowsUpdate));

    public async Task CheckForUpdatesIfDueAsync()
    {
        if (!AutoCheckUpdates) return;
        if (_lastUpdateCheckUtc is { } last && (DateTimeOffset.UtcNow - last) < TimeSpan.FromHours(24))
            return;
        await CheckForUpdatesAsync(manual: false);
    }

    public async Task CheckForUpdatesAsync(bool manual = true)
    {
        if (IsCheckingUpdates) return;
        IsCheckingUpdates = true;
        if (manual)
            UpdateStatusText = Loc.Instance["UpdateChecking"];

        try
        {
            var res = await UpdateCheckService.CheckForUpdatesAsync();
            _lastUpdateCheckUtc = DateTimeOffset.UtcNow;
            ScheduleSave();

            if (res.IsUpdateAvailable)
            {
                AvailableUpdateVersion = res.LatestVersion;
                AvailableUpdateUrl = res.ReleaseUrl;
                AvailableWindowsInstallerUrl = res.WindowsInstallerUrl;
                AvailableWindowsSha256Url = res.WindowsSha256Url;
                HasAvailableUpdate = true;
                UpdateStatusText = Loc.Format("UpdateAvailableFmt", res.LatestVersion);
                if (!manual)
                    ShowToast(Loc.Format("UpdateAvailableFmt", res.LatestVersion), 4500);
            }
            else
            {
                HasAvailableUpdate = false;
                if (manual)
                    UpdateStatusText = Loc.Format("UpdateUpToDateFmt", res.CurrentVersion);
            }
        }
        catch (Exception ex)
        {
            if (manual)
                UpdateStatusText = Loc.Format("UpdateCheckErrorFmt", ex.Message);
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    public async Task InstallOrOpenUpdateAsync(Action<string>? onInstallerReady = null)
    {
        if (!HasAvailableUpdate) return;
        if (CanInstallWindowsUpdate && AvailableWindowsInstallerUrl is { } url)
        {
            if (IsInstallingUpdate) return;
            IsInstallingUpdate = true;
            UpdateDownloadPercent = 0;
            UpdateStatusText = Loc.Instance["UpdateDownloading"];
            try
            {
                var progress = new Progress<double>(p => UpdateDownloadPercent = Math.Round(p * 100.0, 1));
                string exePath = await UpdateCheckService.DownloadAndVerifyWindowsInstallerAsync(
                    url, AvailableWindowsSha256Url, progress);
                if (onInstallerReady is not null)
                    onInstallerReady(exePath);
                else
                    UpdateCheckService.LaunchWindowsInstaller(exePath);
            }
            catch (Exception ex)
            {
                UpdateStatusText = Loc.Format("UpdateCheckErrorFmt", ex.Message);
            }
            finally
            {
                IsInstallingUpdate = false;
            }
            return;
        }

        if (UpdateCheckService.IsTrustedGitHubUrl(AvailableUpdateUrl))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AvailableUpdateUrl)
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
            {
                Log.Append($"[Update] Failed to open release URL: {ex.Message}");
            }
        }
    }
    [ObservableProperty] private string _themeMode = "System";
    [ObservableProperty] private int _languageIndex;
    [ObservableProperty] private int _presetIndex;
    public bool AutoOpenConsoleOnError { get; set; } = true;

    public List<string> Languages { get; }
    public ObservableCollection<string> PresetNames { get; } = new(BuildPresetNames());

    private static string[] BuildPresetNames() =>
    [
        ProjectSession.PresetDisplayName(ProjectSession.PresetStandard),
        ProjectSession.PresetDisplayName(ProjectSession.PresetMulti2),
        ProjectSession.PresetDisplayName(ProjectSession.PresetMulti3),
        ProjectSession.PresetDisplayName(ProjectSession.PresetRomBudget),
        Loc.Instance["PresetCustom"],
    ];
    public string WorkspaceTitle => ActiveWorkspace switch
    {
        Workspace.Tracks => Loc.Instance["WsTracks"],
        Workspace.Arrangement => Loc.Instance["WsArrangement"],
        Workspace.Timeline => Loc.Instance["WsTimeline"],
        Workspace.Tracker => Loc.Instance["WsTracker"],
        Workspace.Synth => Loc.Instance["WsSynth"],
        Workspace.SidFont => Loc.Instance["WsSidFont"],
        Workspace.Tools => Loc.Instance["WsTools"],
        _ => Loc.Instance["WsProject"],
    };

    // Rail bindings (RadioButton.IsChecked ↔ workspace)
    public bool IsProject { get => ActiveWorkspace == Workspace.Project; set { if (value) ActiveWorkspace = Workspace.Project; } }
    public bool IsTracks { get => ActiveWorkspace == Workspace.Tracks; set { if (value) ActiveWorkspace = Workspace.Tracks; } }
    public bool IsArrangement { get => ActiveWorkspace == Workspace.Arrangement; set { if (value) ActiveWorkspace = Workspace.Arrangement; } }
    public bool IsTimeline { get => ActiveWorkspace == Workspace.Timeline; set { if (value) ActiveWorkspace = Workspace.Timeline; } }
    public bool IsTracker { get => ActiveWorkspace == Workspace.Tracker; set { if (value) ActiveWorkspace = Workspace.Tracker; } }
    public bool IsSynth { get => ActiveWorkspace == Workspace.Synth; set { if (value) ActiveWorkspace = Workspace.Synth; } }
    public bool IsSidFont { get => ActiveWorkspace == Workspace.SidFont; set { if (value) ActiveWorkspace = Workspace.SidFont; } }
    public bool IsTools { get => ActiveWorkspace == Workspace.Tools; set { if (value) ActiveWorkspace = Workspace.Tools; } }

    public void ReturnToTracker()
    {
        CanReturnToTracker = false;
        ActiveWorkspace = Workspace.Tracker;
    }

    public bool CanUndo => Session.UndoHistory.CanUndo;
    public bool CanRedo => Session.UndoHistory.CanRedo;
    public string UndoTip => Session.UndoHistory.UndoLabel is { } lbl
        ? Loc.Format("UndoActionTipFmt", lbl)
        : Loc.Instance["TrackerUndoTip"];
    public string RedoTip => Session.UndoHistory.RedoLabel is { } lbl
        ? Loc.Format("RedoActionTipFmt", lbl)
        : Loc.Instance["TrackerRedoTip"];

    public void Undo()
    {
        if (Session.UndoHistory.Undo())
            Session.MarkDirty();
    }

    public void Redo()
    {
        if (Session.UndoHistory.Redo())
            Session.MarkDirty();
    }

    private void OnUndoHistoryChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(UndoTip));
        OnPropertyChanged(nameof(RedoTip));
    }

    partial void OnActiveWorkspaceChanged(Workspace value)
    {
        OnPropertyChanged(nameof(IsProject));
        OnPropertyChanged(nameof(IsTracks));
        OnPropertyChanged(nameof(IsArrangement));
        OnPropertyChanged(nameof(IsTimeline));
        OnPropertyChanged(nameof(IsTracker));
        OnPropertyChanged(nameof(IsSynth));
        OnPropertyChanged(nameof(IsSidFont));
        OnPropertyChanged(nameof(IsTools));
        OnPropertyChanged(nameof(WorkspaceTitle));
        OnPropertyChanged(nameof(StatusBarContextText));
        OnPropertyChanged(nameof(StatusBarContextTip));
        if (value != Workspace.Synth)
        {
            CanReturnToTracker = false;
            Synth.ReleaseAllMidiNotes();
        }
        if (value != Workspace.Tracker)
            Tracker.ReleaseAllMidiNotes();
        SyncMidiInputRouting();
        if (value == Workspace.Timeline)
        {
            Timeline.Rebuild();
            if (ChipForge.Core.PreviewAudioService.LastPreviewTimeline.Count == 0 && Session.HasActiveSong && !Preview.IsRendering)
                EnsureTimelinePreviewAsync().FireAndForget(Log.Post, "Timeline");
        }
        else if (value == Workspace.Tracker)
        {
            Tracker.RefreshFromPreview();
            if (!Tracker.HasSnapshot && Session.HasActiveSong)
                Tracker.EnsureSnapshotAsync().FireAndForget(Log.Post, "Tracker");
        }
        ScheduleSave();
    }

    private async System.Threading.Tasks.Task EnsureTimelinePreviewAsync()
    {
        await Preview.WaitForPrewarmAsync();
        Timeline.Rebuild();
        if (ChipForge.Core.PreviewAudioService.LastPreviewTimeline.Count > 0 || !Session.HasActiveSong)
            return;
        if (!Preview.IsSidPreview)
            await Preview.SetSourceAsync(true, triggerRender: false);
        await Preview.RenderAndLoadAsync(0.0, autoPlay: false);
        Timeline.Rebuild();
    }

    partial void OnConsoleOpenChanged(bool value) => ScheduleSave();
    partial void OnMonitorOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCompactMonitor));
        ScheduleSave();
    }

    // ───────────────────────────── Options → CLI / preset / persistence ─────────────────────────────

    private void OnOptionsChanged()
    {
        if (!_loadingSettings && Session.HasActiveSong && !Session.IsLoadingProject)
            Session.MarkDirty();
        UpdateCliPreview();
        SyncPresetIndex();
        ScheduleSave();
    }

    public void UpdateCliPreview()
    {
        CliPreview = Session.BuildCliPreview();
        OnPropertyChanged(nameof(ShowCliPreview));
        OnPropertyChanged(nameof(StatusBarContextText));
        OnPropertyChanged(nameof(StatusBarContextTip));
    }

    private bool _syncingPreset;

    private void SyncPresetIndex()
    {
        _syncingPreset = true;
        try
        {
            PresetIndex = Session.ActivePresetKey switch
            {
                ProjectSession.PresetStandard => 0,
                ProjectSession.PresetMulti2 => 1,
                ProjectSession.PresetMulti3 => 2,
                ProjectSession.PresetRomBudget => 3,
                _ => 4,
            };
        }
        finally { _syncingPreset = false; }
    }

    partial void OnPresetIndexChanged(int value)
    {
        if (_syncingPreset || _loadingSettings) return;
        string? key = value switch
        {
            0 => ProjectSession.PresetStandard,
            1 => ProjectSession.PresetMulti2,
            2 => ProjectSession.PresetMulti3,
            3 => ProjectSession.PresetRomBudget,
            _ => null,
        };
        if (key is not null)
            Session.ApplyPreset(key);
        else
            SyncPresetIndex();
    }

    // ───────────────────────────── Theme & language ─────────────────────────────

    partial void OnThemeModeChanged(string value)
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = value switch
            {
                "Light" => ThemeVariant.Light,
                "System" => ThemeVariant.Default,
                _ => ThemeVariant.Dark,
            };
        }
        ScheduleSave();
    }

    public int ThemeIndex
    {
        get => ThemeMode switch { "Light" => 1, "System" => 2, _ => 0 };
        set { ThemeMode = value switch { 1 => "Light", 2 => "System", _ => "Dark" }; OnPropertyChanged(); }
    }

    partial void OnLanguageIndexChanged(int value)
    {
        if (value < 0 || value >= Languages.Count) return;
        Loc.Instance.SetLanguage(Languages[value]);
        if (!_loadingSettings) ScheduleSave();
    }

    private void SyncMidiInputRouting()
    {
        Synth.IsMidiRoutingActive = ActiveWorkspace == Workspace.Synth;
        Tracker.IsMidiRoutingActive = ActiveWorkspace == Workspace.Tracker;
    }

    public void ReleaseAllMidiAndAuditionNotes()
    {
        Synth.ReleaseAllAuditionNotes();
        Tracker.ReleaseAllMidiNotes();
    }

    private void RaiseLocalizedTexts()
    {
        MidiInput.RefreshDevices();
        string[] updatedPresets = BuildPresetNames();
        for (int i = 0; i < updatedPresets.Length; i++)
        {
            if (i < PresetNames.Count)
            {
                if (!string.Equals(PresetNames[i], updatedPresets[i], StringComparison.Ordinal))
                    PresetNames[i] = updatedPresets[i];
            }
            else
            {
                PresetNames.Add(updatedPresets[i]);
            }
        }
        OnPropertyChanged(nameof(WorkspaceTitle));
        OnPropertyChanged(nameof(UndoTip));
        OnPropertyChanged(nameof(RedoTip));
        OnPropertyChanged(nameof(StatusBarContextText));
        OnPropertyChanged(nameof(StatusBarContextTip));
        SyncPresetIndex();
    }

    // ───────────────────────────── Settings ─────────────────────────────

    internal GuiToolSettings Settings => _settings;

    private void LoadSettings()
    {
        _loadingSettings = true;
        try
        {
            var s = SettingsStore.Load();
            if (s is null)
            {
                Session.ActivePresetKey = ProjectSession.PresetStandard;
                ApplyLanguageIndex();
            }
            else
            {
                _settings = s;
                if (!string.IsNullOrWhiteSpace(s.Language))
                    Loc.Instance.SetLanguage(s.Language);
                ApplyLanguageIndex();
                SettingsStore.ApplyTo(s, Session);
                if (!string.IsNullOrWhiteSpace(s.Theme)) ThemeMode = s.Theme!;
                if (Enum.TryParse<Workspace>(s.Workspace, ignoreCase: true, out var ws) && Enum.IsDefined(ws))
                    ActiveWorkspace = ws;
                if (s.ConsoleOpen is bool co) ConsoleOpen = co;
                if (s.ConsoleHeight is double ch and >= 80 and <= 900) ConsoleHeight = ch;
                if (s.MonitorOpen is bool mo) MonitorOpen = mo;
                if (s.StageHud is bool sh) StageHud = sh;
                if (s.StageGlow is bool sg) StageGlow = sg;
                if (s.StageVfdMode is bool sv) StageVfdMode = sv;
                if (s.StageChipBus is bool scb) StageChipBus = scb;
                if (s.StageRoll is bool sr) StageRoll = sr;
                if (s.StageSpectrum is bool ss) StageSpectrum = ss;
                if (s.StageSwapSid23 is bool s23) StageSwapSid23 = s23;
                if (s.StageVfdLocalizeFilters is bool svl) StageVfdLocalizeFilters = svl;
                if (s.StageRegs is bool sreg) StageRegs = sreg;
                if (s.AutoCheckUpdates is bool acu) AutoCheckUpdates = acu;
                if (s.AutoCreateBlankSongOnLaunch is bool acb) AutoCreateBlankSongOnLaunch = acb;
                _lastUpdateCheckUtc = s.LastUpdateCheckUtc;
                RecentFiles.Clear();
                if (s.RecentFiles is { Count: > 0 })
                {
                    foreach (var rf in s.RecentFiles)
                        if (!string.IsNullOrWhiteSpace(rf) && File.Exists(rf))
                            RecentFiles.Add(rf);
                }
                if (s.CollapsedSidFontCategories is not null)
                    SidFont.SetCollapsedCategories(s.CollapsedSidFontCategories);
                if (s.SidFontPaths is { Count: 1 } && SidFontViewModel.IsDefaultManagedPackFileName(s.SidFontPaths[0]))
                {
                    string sp = s.SidFontPaths[0];
                    string resolvedPath = SidFontViewModel.ResolveDefaultPackPathForMultispeed(
                        Session.Multispeed, sp, honorEnvOverride: true) ?? sp;
                    if (!string.IsNullOrWhiteSpace(resolvedPath) && File.Exists(resolvedPath))
                        SidFont.LoadPackFile(resolvedPath, append: false);
                }
                else if (s.SidFontPaths is { Count: > 0 })
                {
                    bool first = true;
                    foreach (var sp in s.SidFontPaths)
                    {
                        if (!string.IsNullOrWhiteSpace(sp) && File.Exists(sp))
                        {
                            SidFont.LoadPackFile(sp, append: !first);
                            first = false;
                        }
                    }
                }
                SettingsStore.ApplyTo(s.Forge, Forge);
            }
            OnThemeModeChanged(ThemeMode);
            SyncPresetIndex();
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void ApplyLanguageIndex()
    {
        int idx = Languages.IndexOf(Loc.Instance.CurrentLanguage.ToUpperInvariant());
        LanguageIndex = idx >= 0 ? idx : 0;
    }

    public void ScheduleSave()
    {
        if (_loadingSettings) return;
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    public void SaveSettings()
    {
        SettingsStore.CaptureFrom(Session, _settings);
        _settings.Theme = ThemeMode;
        _settings.Workspace = ActiveWorkspace.ToString();
        _settings.ConsoleOpen = ConsoleOpen;
        _settings.ConsoleHeight = Math.Round(ConsoleHeight);
        _settings.MonitorOpen = MonitorOpen;
        _settings.StageHud = StageHud;
        _settings.StageGlow = StageGlow;
        _settings.StageVfdMode = StageVfdMode;
        _settings.StageChipBus = StageChipBus;
        _settings.StageRoll = StageRoll;
        _settings.StageSpectrum = StageSpectrum;
        _settings.StageSwapSid23 = StageSwapSid23;
        _settings.StageVfdLocalizeFilters = StageVfdLocalizeFilters;
        _settings.StageRegs = StageRegs;
        _settings.AutoCheckUpdates = AutoCheckUpdates;
        _settings.AutoCreateBlankSongOnLaunch = AutoCreateBlankSongOnLaunch;
        _settings.LastUpdateCheckUtc = _lastUpdateCheckUtc;
        _settings.RecentFiles = RecentFiles.ToList();
        _settings.SidFontPaths = SidFont.LoadedPacks
            .Select(p => p.Path)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        _settings.CollapsedSidFontCategories = [.. SidFont.CollapsedCategories];
        _settings.Forge = SettingsStore.CaptureFrom(Forge);
        SettingsStore.Save(_settings);
    }

    private void OnLocalePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or "Item[]")
            RaiseLocalizedTexts();
    }

    public void Shutdown()
    {
        Loc.Instance.PropertyChanged -= OnLocalePropertyChanged;
        _toastTimer.Stop();
        _settingsSaveTimer.Stop();
        SaveSettings();
        Conversion.Cancel();
        Conversion.Dispose();
        Preview.Shutdown();
        Tracks.Dispose();
        Arrangement.Dispose();
        Synth.Shutdown();
        (Tracker as IDisposable)?.Dispose();
        MidiInput.Dispose();
        Forge.Dispose();
        SidFont.Dispose();
        Session.Shutdown();
    }
}
