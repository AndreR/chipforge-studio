using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ChipForge.Gui.Shell;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui;

public partial class App : Application
{
    private static readonly SemaphoreSlim ForwardedLaunchGate = new(1, 1);

    internal static SingleInstanceCoordinator? SingleInstance { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var splash = new SplashWindow();
            desktop.MainWindow = splash;
            splash.Show();

            Dispatcher.UIThread.Post(async () =>
            {
                bool hasArg = HasValidStartupArg(desktop.Args);
                bool isSecondary = SingleInstanceCoordinator.HasNewWindowFlag(desktop.Args);
                MainWindow? main = null;
                MainViewModel? vm = null;
                try
                {
                    await splash.SetStatusAndRenderAsync(Loc.Instance["SplashInitUi"], 20);
                    vm = new MainViewModel();

                    await splash.SetStatusAndRenderAsync(Loc.Instance["SplashInitUi"], 45);
                    main = new MainWindow(vm)
                    {
                        SkipAutoSaveRecoveryPrompt = hasArg || isSecondary,
                    };
                    main.ViewModel.Session.IsSecondaryInstance = isSecondary;

                    await splash.SetStatusAndRenderAsync(Loc.Instance["SplashLoadSidFontDsp"], 70);
                    await main.ViewModel.SidFont.AutoLoadKnownSidFontsAsync();

                    await splash.SetStatusAndRenderAsync(Loc.Instance["StatusReady"], 100);
                }
                catch (Exception ex)
                {
                    if (main is null)
                    {
                        vm?.Shutdown();
                        main = new MainWindow
                        {
                            SkipAutoSaveRecoveryPrompt = hasArg || isSecondary,
                        };
                    }
                    main.ViewModel.Session.IsSecondaryInstance = isSecondary;
                    main.ViewModel.Log.Append($"WARNING during startup initialization: {ex.Message}");
                }

                try
                {
                    desktop.MainWindow = main;
                    main.Show();
                    splash.Close();

                    bool openedSong = await OpenStartupArgAsync(main, desktop.Args);
                    if (!openedSong && !main.ViewModel.Session.HasActiveSong && !main.ViewModel.Session.HasAutoSaveRecovery)
                        await main.ViewModel.InitializeDefaultPlayableLaunchAsync();

                    // Attach IPC handler AFTER initial startup loading completes so buffered
                    // launches during splash/load see the settled HasActiveSong state.
                    if (SingleInstance is { } coordinator)
                    {
                        MainWindow primaryWindow = main;
                        coordinator.AttachHandler(filePath =>
                            Dispatcher.UIThread.Post(async () => await HandleForwardedLaunchAsync(primaryWindow, filePath)));
                    }

                    _ = main.ViewModel.CheckForUpdatesIfDueAsync();
                }
                catch (Exception ex)
                {
                    main.ViewModel.Log.Append($"ERROR completing startup sequence: {ex.Message}");
                }
            }, DispatcherPriority.Background);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task HandleForwardedLaunchAsync(MainWindow main, string? filePath)
    {
        await ForwardedLaunchGate.WaitAsync();
        try
        {
            if (main.WindowState == WindowState.Minimized)
                main.WindowState = WindowState.Normal;
            if (!main.IsVisible)
                main.Show();
            main.Activate();

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return;

            string fullPath = Path.GetFullPath(filePath);
            if (main.ViewModel.Session.HasActiveSong && SingleInstanceCoordinator.ReplacesActiveProjectOnOpen(fullPath))
            {
                var dlg = new StudioConfirmDialog(
                        title: Loc.Instance["OpenExternalTitle"],
                        primaryText: Loc.Instance["OpenExternalHere"],
                        cancelText: Loc.Instance["CancelBtn"],
                        secondaryText: Loc.Instance["OpenExternalNewWindow"],
                        tone: StudioDialogTone.Info,
                        iconResourceKey: "IconFolderOpen",
                        isPrimaryDefault: true)
                    .WithHighlightedMessage(Loc.Instance["OpenExternalPromptNamed"], Path.GetFileName(fullPath));

                var choice = await dlg.ShowDialogAsync(main);
                if (choice == StudioDialogResult.Secondary)
                {
                    if (!SingleInstanceCoordinator.LaunchNewWindow(fullPath))
                    {
                        string msg = Loc.Format("OpenExternalNewWindowError", Path.GetFileName(fullPath));
                        main.ViewModel.Log.Append($"ERROR: {msg}");
                        main.ViewModel.ShowToast(Loc.Format("ToastError", msg), 4000);
                    }
                    return;
                }
                if (choice != StudioDialogResult.Primary)
                    return;
            }

            await main.ViewModel.Actions.OpenRecentFileAsync(fullPath);
        }
        catch (Exception ex)
        {
            try
            {
                main.ViewModel.Log.Append($"ERROR opening forwarded file '{filePath}': {ex.Message}");
            }
            catch
            {
                // Window may already be shutting down.
            }
        }
        finally
        {
            ForwardedLaunchGate.Release();
        }
    }

    private static bool HasValidStartupArg(string[]? args) =>
        SingleInstanceCoordinator.ExtractStartupFilePath(args) is not null;

    private static async Task<bool> OpenStartupArgAsync(MainWindow main, string[]? args)
    {
        string? rawArg = SingleInstanceCoordinator.ExtractStartupFilePath(args);
        if (rawArg is null)
            return false;

        try
        {
            await main.ViewModel.Actions.OpenRecentFileAsync(rawArg);
            return main.ViewModel.Session.HasActiveSong;
        }
        catch (Exception ex)
        {
            main.ViewModel.Log.Append($"ERROR opening startup argument '{rawArg}': {ex.Message}");
            return false;
        }
    }
}
