using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using ChipForge.Gui.Services;
using ChipForge.Gui.Services.MediaTransport;
using ChipForge.Gui.State;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui;

/// <summary>
/// Single-window workstation shell: header, workspace rail, workspace host, transport,
/// monitor dock, console drawer and status bar. Owns global shortcuts and drag &amp; drop.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly IMediaTransportService _mediaTransport = MediaTransportServiceFactory.CreateDefault();
    private Shell.ForgeWindow? _forgeWindow;
    private bool _allowCloseWithoutPrompt;
    private bool _showingClosePrompt;
    private bool _hasStartupAutoSavePrompted;

    internal bool SkipAutoSaveRecoveryPrompt { get; set; }

    public MainViewModel ViewModel => _vm;

    public MainWindow() : this(new MainViewModel())
    {
    }

    public MainWindow(MainViewModel viewModel)
    {
        _vm = viewModel;
        _vm.Actions = new ShellActions(this, _vm)
        {
            ConfirmDiscardChangesAsync = ConfirmDiscardOrSaveAsync,
        };
        _vm.ConfirmReduceSidCountAsync = ConfirmReduceSidCountAsync;
        _vm.Conversion.ConfirmOverwriteAsync = ConfirmOverwriteFilesAsync;
        _vm.Forge.OpenWindowRequested += OpenOrFocusForgeWindow;
        _vm.Forge.PropertyChanged += OnForgePropertyChanged;
        _vm.Progress.PropertyChanged += OnGlobalProgressPropertyChanged;
        _vm.Preview.PropertyChanged += OnPreviewPropertyChanged;
        Loc.Instance.PropertyChanged += OnLocalePropertyChanged;
        _mediaTransport.PlayPauseRequested += OnMediaPlayPauseRequested;
        _mediaTransport.StopRequested += OnMediaStopRequested;
        _mediaTransport.PreviousRequested += OnMediaPreviousRequested;
        DataContext = _vm;
        InitializeComponent();

        RestoreWindowBounds();
        AddHandler(DragDrop.DragOverEvent, (_, e) => ShellActions.OnDragOver(e));
        AddHandler(DragDrop.DropEvent, (_, e) => _vm.RunSafe(vm => vm.Actions.OnDropAsync(e), "Drop", showToast: true));
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        Opened += async (_, _) =>
        {
            try
            {
                _vm.Preview.Start();
                _mediaTransport.Initialize(this);
                SyncMediaTransportLabels();
                SyncMediaTransportState();
                await PromptAutoSaveRecoveryAsync();
            }
            catch (Exception ex)
            {
                _vm.Log.Append($"[WindowOpened] ERROR: {ex.Message}");
            }
        };
        Closing += OnWindowClosing;
    }

    private void OpenOrFocusForgeWindow()
    {
        if (_forgeWindow is { IsVisible: true })
        {
            _forgeWindow.Activate();
            return;
        }
        _forgeWindow = new Shell.ForgeWindow(_vm.Forge);
        _forgeWindow.Closed += (_, _) => _forgeWindow = null;
        _forgeWindow.Opened += (_, _) => SyncWindowsTaskbarProgress();
        _forgeWindow.Show(this);
    }

    private void OnForgePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ForgeViewModel.IsRunning)
            or nameof(ForgeViewModel.IsPaused)
            or nameof(ForgeViewModel.ProgressPercent))
        {
            SyncWindowsTaskbarProgress();
        }
    }

    private void OnGlobalProgressPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppProgressService.HasTaskbarProgress)
            or nameof(AppProgressService.TaskbarProgress))
        {
            SyncWindowsTaskbarProgress();
        }
    }

    private void SyncWindowsTaskbarProgress()
    {
        var mainState = _vm.Progress.HasTaskbarProgress
            ? WindowsTaskbarProgress.State.Normal
            : !_vm.Forge.IsRunning
                ? WindowsTaskbarProgress.State.NoProgress
                : _vm.Forge.IsPaused
                    ? WindowsTaskbarProgress.State.Paused
                    : WindowsTaskbarProgress.State.Normal;
        double mainPct = _vm.Progress.HasTaskbarProgress
            ? _vm.Progress.TaskbarProgress
            : _vm.Forge.ProgressPercent;
        WindowsTaskbarProgress.SetProgress(this, mainState, mainPct);

        if (_forgeWindow is { IsVisible: true })
        {
            var forgeState = !_vm.Forge.IsRunning
                ? WindowsTaskbarProgress.State.NoProgress
                : _vm.Forge.IsPaused
                    ? WindowsTaskbarProgress.State.Paused
                    : WindowsTaskbarProgress.State.Normal;
            WindowsTaskbarProgress.SetProgress(_forgeWindow, forgeState, _vm.Forge.ProgressPercent);
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_allowCloseWithoutPrompt && _vm.Session.HasUnsavedChanges)
        {
            e.Cancel = true;
            if (!_showingClosePrompt)
                _ = PromptUnsavedAndCloseAsync();
            return;
        }
        CaptureWindowBounds();
        _mediaTransport.PlayPauseRequested -= OnMediaPlayPauseRequested;
        _mediaTransport.StopRequested -= OnMediaStopRequested;
        _mediaTransport.PreviousRequested -= OnMediaPreviousRequested;
        _vm.Forge.OpenWindowRequested -= OpenOrFocusForgeWindow;
        _vm.Forge.PropertyChanged -= OnForgePropertyChanged;
        _vm.Progress.PropertyChanged -= OnGlobalProgressPropertyChanged;
        _vm.Preview.PropertyChanged -= OnPreviewPropertyChanged;
        Loc.Instance.PropertyChanged -= OnLocalePropertyChanged;
        _mediaTransport.Dispose();
        _vm.Shutdown();
    }

    private void OnMediaPlayPauseRequested() =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = _vm.Preview.TogglePlayAsync());

    private void OnMediaStopRequested() =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _vm.Preview.Stop());

    private void OnMediaPreviousRequested() =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _vm.Preview.Seek(0.0));

    private void OnPreviewPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PreviewController.IsPlaying)
            or nameof(PreviewController.DurationSec))
        {
            SyncMediaTransportState();
        }
    }

    private void OnLocalePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        SyncMediaTransportLabels();

    private void SyncMediaTransportLabels() =>
        _mediaTransport.UpdateLabels(
            Loc.Instance["ActionPlay"],
            Loc.Instance["PausePreview"],
            Loc.Instance["StopPreview"],
            Loc.Instance["RewindTip"]);

    private void SyncMediaTransportState()
    {
        bool hasMedia = _vm.Preview.DurationSec > 0.0 || _vm.Session.HasActiveSong;
        _mediaTransport.UpdateState(
            _vm.Preview.IsPlaying,
            hasMedia,
            GetCurrentProjectDisplayName(),
            _vm.Preview.PositionSec,
            _vm.Preview.DurationSec);
    }

    private string? GetCurrentProjectDisplayName()
    {
        var s = _vm.Session;
        if (!string.IsNullOrWhiteSpace(s.ActiveProjectPath))
            return Path.GetFileNameWithoutExtension(s.ActiveProjectPath.Trim());
        if (s.IsStandaloneMode)
        {
            if (!string.IsNullOrWhiteSpace(s.SongTitle))
                return s.SongTitle.Trim();
            if (!string.IsNullOrWhiteSpace(s.StandaloneSong?.ImportedSngPath))
                return Path.GetFileNameWithoutExtension(s.StandaloneSong.ImportedSngPath.Trim());
            return null;
        }
        if (s.HasMidi)
            return Path.GetFileNameWithoutExtension(s.InputPath.Trim());
        if (s.IsBatch && !string.IsNullOrWhiteSpace(s.InputPath))
            return Path.GetFileName(s.InputPath.TrimEnd('\\', '/'));
        return null;
    }

    private async Task<bool> ConfirmDiscardOrSaveAsync()
    {
        var dlg = new Shell.StudioConfirmDialog(
            title: Loc.Instance["UnsavedTitle"],
            primaryText: Loc.Instance["UnsavedSave"],
            cancelText: Loc.Instance["UnsavedCancel"],
            secondaryText: Loc.Instance["UnsavedDiscard"],
            tone: Shell.StudioDialogTone.Warning,
            iconResourceKey: "IconWarning",
            isPrimaryDefault: true);

        string? projectName = GetCurrentProjectDisplayName();
        if (!string.IsNullOrWhiteSpace(projectName))
            dlg.WithHighlightedMessage(Loc.Instance["UnsavedPromptNamed"], projectName);
        else
            dlg.WithMessage(Loc.Instance["UnsavedPrompt"]);

        var result = await dlg.ShowDialogAsync(this);
        if (result == Shell.StudioDialogResult.Primary)
            return await _vm.Actions.SaveProjectAsync();
        return result == Shell.StudioDialogResult.Secondary;
    }

    private async Task<bool> ConfirmReduceSidCountAsync(int oldSids, int newSids)
    {
        var dlg = new Shell.StudioConfirmDialog(
                title: Loc.Instance["ReduceSidsTitle"],
                primaryText: Loc.Instance["ReduceSidsConfirmBtn"],
                cancelText: Loc.Instance["CancelBtn"],
                tone: Shell.StudioDialogTone.Warning,
                iconResourceKey: "IconWarning")
            .WithMessage(Loc.Format("ReduceSidsPromptFmt", oldSids, newSids, newSids * 3 + 1, oldSids * 3));

        return await dlg.ShowDialogAsync(this) == Shell.StudioDialogResult.Primary;
    }

    private async Task<bool> ConfirmOverwriteFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return true;

        const int maxShown = 6;
        string list = string.Join("\n", paths.Take(maxShown).Select(p => "• " + Path.GetFileName(p)));
        if (paths.Count > maxShown)
            list += $"\n… (+{paths.Count - maxShown})";

        var dlg = new Shell.StudioConfirmDialog(
                title: Loc.Instance["ConfirmOverwriteTitle"],
                primaryText: Loc.Instance["ConfirmOverwriteYes"],
                cancelText: Loc.Instance["CancelBtn"],
                tone: Shell.StudioDialogTone.Warning,
                iconResourceKey: "IconWarning",
                width: 480)
            .WithMessage(Loc.Format("ConfirmOverwritePrompt", paths.Count, list));

        return await dlg.ShowDialogAsync(this) == Shell.StudioDialogResult.Primary;
    }

    private async Task PromptAutoSaveRecoveryAsync()
    {
        if (_hasStartupAutoSavePrompted)
            return;
        _hasStartupAutoSavePrompted = true;
        if (SkipAutoSaveRecoveryPrompt || _vm.Session.HasActiveSong || !_vm.Session.HasAutoSaveRecovery)
            return;

        var dlg = new Shell.StudioConfirmDialog(
                title: Loc.Instance["AutoSaveRecoveryTitle"],
                primaryText: Loc.Instance["AutoSaveRecoveryRestore"],
                cancelText: Loc.Instance["AutoSaveRecoveryDiscard"],
                tone: Shell.StudioDialogTone.Info,
                iconResourceKey: "IconSave",
                isPrimaryDefault: true)
            .WithMessage(Loc.Instance["AutoSaveRecoveryPrompt"]);

        bool restore = await dlg.ShowDialogAsync(this) == Shell.StudioDialogResult.Primary;
        if (restore)
        {
            if (_vm.Session.TryRestoreAutoSave())
            {
                _vm.Session.MarkDirty();
                if (!_vm.Preview.IsSidPreview && _vm.Session.HasActiveSong)
                    await _vm.Preview.SetSourceAsync(true, triggerRender: false);
                if (_vm.Session.HasActiveSong)
                    await _vm.Preview.RenderAndLoadAsync(0, false);
                _vm.Tracker.RefreshFromPreview();
                _vm.ShowToast(Loc.Instance["TrackerAutoSaveRestored"]);
                _vm.Log.Append(Loc.Instance["TrackerAutoSaveRestored"]);
            }
            else
            {
                ProjectSession.DeleteAutoSaveFile();
                string msg = Loc.Instance["TrackerAutoSaveRestoreFailed"];
                _vm.Log.Append($"ERROR: {msg}");
                _vm.ShowToast(msg, 4500);
            }
        }
        else
        {
            ProjectSession.DeleteAutoSaveFile();
        }
    }

    private async Task PromptUnsavedAndCloseAsync()
    {
        _showingClosePrompt = true;
        try
        {
            if (await ConfirmDiscardOrSaveAsync())
            {
                _vm.Session.ClearDirty();
                _allowCloseWithoutPrompt = true;
                Close();
            }
        }
        finally
        {
            _showingClosePrompt = false;
        }
    }

    private void RestoreWindowBounds()
    {
        var s = _vm.Settings;
        if (s.WindowWidth is double w and >= 1024 && s.WindowHeight is double h and >= 680)
        {
            Width = w;
            Height = h;
        }
        if (s.WindowMaximized == true)
            WindowState = WindowState.Maximized;
    }

    private void CaptureWindowBounds()
    {
        var s = _vm.Settings;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            s.WindowWidth = Math.Round(Bounds.Width);
            s.WindowHeight = Math.Round(Bounds.Height);
        }
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool inText = FocusManager?.GetFocusedElement() is TextBox;

        try
        {
        switch (e.Key)
        {
            case Key.N when ctrl && !alt && !shift:
                e.Handled = true;
                await _vm.Actions.NewStandaloneSongAsync();
                break;
            case Key.O when ctrl && shift && !alt:
                e.Handled = true;
                await _vm.Actions.LoadProjectAsync();
                break;
            case Key.O when ctrl && !alt && !shift:
                e.Handled = true;
                await _vm.Actions.OpenMidiAsync();
                break;
            case Key.S when ctrl && shift && !alt:
                e.Handled = true;
                await _vm.Actions.SaveProjectAsAsync();
                break;
            case Key.S when ctrl && !alt && !shift:
                e.Handled = true;
                await _vm.Actions.SaveProjectAsync();
                break;
            case Key.Z when ctrl && shift && !alt && !inText:
                e.Handled = true;
                _vm.Redo();
                break;
            case Key.Z when ctrl && !alt && !shift && !inText:
                e.Handled = true;
                _vm.Undo();
                break;
            case Key.Y when ctrl && !alt && !shift && !inText:
                e.Handled = true;
                _vm.Redo();
                break;
            case Key.F1 when !ctrl && !alt && shift && _vm.IsTracker:
                e.Handled = true;
                _vm.Tracker.ToggleShortcutsHelp();
                break;
            case Key.F1 when !ctrl && !alt && !shift:
                e.Handled = true;
                await new Shell.HelpWindow(_vm.ActiveWorkspace).ShowDialog(this);
                break;
            case Key.F5 when ctrl && !alt && !shift:
                e.Handled = true;
                await _vm.Preview.RestartFromStartAsync();
                break;
            case Key.F5 when !ctrl && !alt && !shift:
                e.Handled = true;
                await _vm.Conversion.ConvertAsync();
                break;
            case Key.F9 when !inText && !ctrl && !alt && !shift && _vm.Preview.IsSidPreview:
                e.Handled = true;
                await _vm.Tracker.ToggleVoiceMuteAsync(_vm.Tracker.SelectedChannel);
                break;
            case Key.F10 when !inText && !ctrl && !alt && !shift && _vm.Preview.IsSidPreview:
                e.Handled = true;
                await _vm.Tracker.SoloVoiceAsync(_vm.Tracker.SelectedChannel);
                break;
            case Key.F11 when !ctrl && !alt && !shift:
                e.Handled = true;
                _vm.MonitorStageOpen = !_vm.MonitorStageOpen;
                break;
            case Key.Escape when !ctrl && !alt && shift:
                e.Handled = true;
                foreach (var tg in this.GetVisualDescendants().OfType<Controls.TrackerGridControl>())
                    tg.ReleaseAllHeldJamKeys();
                foreach (var sv in this.GetVisualDescendants().OfType<Views.SynthView>())
                    sv.ReleaseAllHeldKeys();
                foreach (var pk in this.GetVisualDescendants().OfType<Controls.PianoKeyboard>())
                    pk.ClearHeld();
                _vm.ReleaseAllMidiAndAuditionNotes();
                _vm.Preview.Panic();
                break;
            case Key.Escape when !ctrl && !alt && !shift && _vm.MonitorStageOpen:
                e.Handled = true;
                _vm.MonitorStageOpen = false;
                break;
            case Key.Escape when !ctrl && !alt && !shift && _vm.Conversion.IsConverting:
                e.Handled = true;
                _vm.Conversion.Cancel();
                break;
            case >= Key.D1 and <= Key.D9 when !inText && !ctrl && alt && _vm.Preview.IsSidPreview:
            {
                e.Handled = true;
                int ch = e.Key - Key.D1;
                if (shift)
                    await _vm.Tracker.SoloVoiceAsync(ch);
                else
                    await _vm.Tracker.ToggleVoiceMuteAsync(ch);
                break;
            }
            case >= Key.NumPad1 and <= Key.NumPad9 when !inText && !ctrl && alt && _vm.Preview.IsSidPreview:
            {
                e.Handled = true;
                int ch = e.Key - Key.NumPad1;
                if (shift)
                    await _vm.Tracker.SoloVoiceAsync(ch);
                else
                    await _vm.Tracker.ToggleVoiceMuteAsync(ch);
                break;
            }
            case >= Key.D1 and <= Key.D8 when ctrl && !alt && !shift:
                e.Handled = true;
                _vm.ActiveWorkspace = (Workspace)(e.Key - Key.D1);
                break;
            case Key.OemTilde when ctrl && !alt:
                e.Handled = true;
                _vm.ConsoleOpen = !_vm.ConsoleOpen;
                break;
            case Key.Space when ctrl && !alt && !inText:
                e.Handled = true;
                await _vm.Preview.TogglePlayAsync();
                break;
        }
        }
        catch (Exception ex)
        {
            _vm.Log.Append($"[KeyDown] ERROR: {ex.Message}");
            _vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
        }
    }
}
