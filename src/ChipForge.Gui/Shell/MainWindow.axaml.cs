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
    private Shell.ForgeWindow? _forgeWindow;
    private bool _allowCloseWithoutPrompt;
    private bool _showingClosePrompt;
    private bool _hasStartupAutoSavePrompted;

    internal bool SkipAutoSaveRecoveryPrompt { get; set; }

    public MainViewModel ViewModel => _vm;

    public MainWindow()
    {
        _vm = new MainViewModel();
        _vm.Actions = new ShellActions(this, _vm)
        {
            ConfirmDiscardChangesAsync = ConfirmDiscardOrSaveAsync,
        };
        _vm.ConfirmReduceSidCountAsync = ConfirmReduceSidCountAsync;
        _vm.Conversion.ConfirmOverwriteAsync = ConfirmOverwriteFilesAsync;
        _vm.Forge.OpenWindowRequested += OpenOrFocusForgeWindow;
        _vm.Forge.PropertyChanged += OnForgePropertyChanged;
        _vm.Progress.PropertyChanged += OnGlobalProgressPropertyChanged;
        DataContext = _vm;
        InitializeComponent();

        RestoreWindowBounds();
        AddHandler(DragDrop.DragOverEvent, (_, e) => ShellActions.OnDragOver(e));
        AddHandler(DragDrop.DropEvent, (_, e) => _vm.Actions.OnDrop(e));
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        Opened += async (_, _) =>
        {
            _vm.Preview.Start();
            await PromptAutoSaveRecoveryAsync();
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
        _vm.Shutdown();
    }

    private async Task<bool> ConfirmDiscardOrSaveAsync()
    {
        string choice = "cancel";
        var dlg = new Window
        {
            Title = Loc.Instance["UnsavedTitle"],
            Width = 420,
            Height = 165,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        if (this.TryFindResource("BgBaseBrush", ActualThemeVariant, out var bgObj) && bgObj is IBrush bgBrush)
            dlg.Background = bgBrush;

        var btnSave = new Button { Content = Loc.Instance["UnsavedSave"], Padding = new Thickness(14, 6) };
        btnSave.Classes.Add("accent");
        btnSave.Click += (_, _) => { choice = "save"; dlg.Close(); };

        var btnDiscard = new Button { Content = Loc.Instance["UnsavedDiscard"], Padding = new Thickness(12, 6) };
        btnDiscard.Classes.Add("ghost");
        btnDiscard.Click += (_, _) => { choice = "discard"; dlg.Close(); };

        var btnCancel = new Button { Content = Loc.Instance["UnsavedCancel"], Padding = new Thickness(12, 6) };
        btnCancel.Classes.Add("ghost");
        btnCancel.Click += (_, _) => { choice = "cancel"; dlg.Close(); };

        dlg.Content = new Border
        {
            Padding = new Thickness(20),
            Child = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text = Loc.Instance["UnsavedPrompt"],
                        FontSize = 12.5,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { btnCancel, btnDiscard, btnSave },
                    },
                },
            },
        };

        await dlg.ShowDialog(this);
        if (choice == "save")
            return await _vm.Actions.SaveProjectAsync();
        return choice == "discard";
    }

    private async Task<bool> ConfirmReduceSidCountAsync(int oldSids, int newSids)
    {
        bool confirmed = false;
        var dlg = new Window
        {
            Title = Loc.Instance["WindowTitle"],
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var btnReduce = new Button { Content = Loc.Instance["ReduceSidsConfirmBtn"], MinWidth = 100 };
        btnReduce.Classes.Add("accent");
        btnReduce.Click += (_, _) => { confirmed = true; dlg.Close(); };

        var btnCancel = new Button { Content = Loc.Instance["CancelBtn"], MinWidth = 90 };
        btnCancel.Classes.Add("ghost");
        btnCancel.Click += (_, _) => { confirmed = false; dlg.Close(); };

        dlg.Content = new Border
        {
            Padding = new Thickness(20),
            Child = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text = Loc.Format("ReduceSidsPromptFmt", oldSids, newSids, newSids * 3 + 1, oldSids * 3),
                        FontSize = 12.5,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { btnCancel, btnReduce },
                    },
                },
            },
        };

        await dlg.ShowDialog(this);
        return confirmed;
    }

    private async Task<bool> ConfirmOverwriteFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return true;

        const int maxShown = 6;
        string list = string.Join("\n", paths.Take(maxShown).Select(p => "• " + Path.GetFileName(p)));
        if (paths.Count > maxShown)
            list += $"\n… (+{paths.Count - maxShown})";

        bool confirmed = false;
        var dlg = new Window
        {
            Title = Loc.Instance["ConfirmOverwriteTitle"],
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        if (this.TryFindResource("BgBaseBrush", ActualThemeVariant, out var bgObj) && bgObj is IBrush bgBrush)
            dlg.Background = bgBrush;

        var btnOverwrite = new Button { Content = Loc.Instance["ConfirmOverwriteYes"], Padding = new Thickness(14, 6), MinWidth = 100 };
        btnOverwrite.Classes.Add("accent");
        btnOverwrite.Click += (_, _) => { confirmed = true; dlg.Close(); };

        var btnCancel = new Button { Content = Loc.Instance["CancelBtn"], Padding = new Thickness(12, 6), MinWidth = 90, IsCancel = true };
        btnCancel.Classes.Add("ghost");
        btnCancel.Click += (_, _) => { confirmed = false; dlg.Close(); };

        dlg.Content = new Border
        {
            Padding = new Thickness(20),
            Child = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text = Loc.Format("ConfirmOverwritePrompt", paths.Count, list),
                        FontSize = 12.5,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { btnCancel, btnOverwrite },
                    },
                },
            },
        };

        await dlg.ShowDialog(this);
        return confirmed;
    }

    private async Task PromptAutoSaveRecoveryAsync()
    {
        if (_hasStartupAutoSavePrompted)
            return;
        _hasStartupAutoSavePrompted = true;
        if (SkipAutoSaveRecoveryPrompt || _vm.Session.HasActiveSong || !_vm.Session.HasAutoSaveRecovery)
            return;

        bool restore = false;
        var dlg = new Window
        {
            Title = Loc.Instance["AutoSaveRecoveryTitle"],
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        if (this.TryFindResource("BgBaseBrush", ActualThemeVariant, out var bgObj) && bgObj is IBrush bgBrush)
            dlg.Background = bgBrush;

        var btnRestore = new Button { Content = Loc.Instance["AutoSaveRecoveryRestore"], Padding = new Thickness(14, 6), MinWidth = 100 };
        btnRestore.Classes.Add("accent");
        btnRestore.Click += (_, _) => { restore = true; dlg.Close(); };

        var btnDiscard = new Button { Content = Loc.Instance["AutoSaveRecoveryDiscard"], Padding = new Thickness(12, 6), MinWidth = 90 };
        btnDiscard.Classes.Add("ghost");
        btnDiscard.Click += (_, _) => { restore = false; dlg.Close(); };

        dlg.Content = new Border
        {
            Padding = new Thickness(20),
            Child = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text = Loc.Instance["AutoSaveRecoveryPrompt"],
                        FontSize = 12.5,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { btnDiscard, btnRestore },
                    },
                },
            },
        };

        await dlg.ShowDialog(this);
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
}
