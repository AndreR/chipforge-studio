using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ChipForge.Gui.Shell;

namespace ChipForge.Gui;

public partial class App : Application
{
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
                MainWindow? main = null;
                try
                {
                    splash.SetStatus(Loc.Instance["SplashInitUi"], 30);
                    await Task.Delay(16);

                    main = new MainWindow
                    {
                        SkipAutoSaveRecoveryPrompt = hasArg,
                    };

                    splash.SetStatus(Loc.Instance["SplashLoadSidFontDsp"], 75);
                    await main.ViewModel.SidFont.AutoLoadKnownSidFontsAsync();

                    splash.SetStatus(Loc.Instance["StatusReady"], 100);
                }
                catch (Exception ex)
                {
                    main ??= new MainWindow
                    {
                        SkipAutoSaveRecoveryPrompt = hasArg,
                    };
                    main.ViewModel.Log.Append($"WARNING during startup initialization: {ex.Message}");
                }

                desktop.MainWindow = main;
                main.Show();
                splash.Close();

                bool openedSong = await OpenStartupArgAsync(main, desktop.Args);
                if (!openedSong && !main.ViewModel.Session.HasActiveSong && !main.ViewModel.Session.HasAutoSaveRecovery)
                    await main.ViewModel.InitializeDefaultPlayableLaunchAsync();
                _ = main.ViewModel.CheckForUpdatesIfDueAsync();
            }, DispatcherPriority.Background);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static bool HasValidStartupArg(string[]? args) =>
        args is { Length: > 0 } && !string.IsNullOrWhiteSpace(args[0]) && File.Exists(args[0].Trim());

    private static async Task<bool> OpenStartupArgAsync(MainWindow main, string[]? args)
    {
        if (args is not { Length: > 0 } || string.IsNullOrWhiteSpace(args[0]))
            return false;

        string rawArg = args[0].Trim();
        if (!File.Exists(rawArg))
            return false;

        try
        {
            await main.ViewModel.Actions.OpenRecentFileAsync(Path.GetFullPath(rawArg));
            return main.ViewModel.Session.HasActiveSong;
        }
        catch (Exception ex)
        {
            main.ViewModel.Log.Append($"ERROR opening startup argument '{rawArg}': {ex.Message}");
            return false;
        }
    }
}
