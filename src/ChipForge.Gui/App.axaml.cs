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
                try
                {
                    splash.SetStatus("Initialisiere Oberfläche…", 30);
                    await Task.Delay(16);

                    var main = new MainWindow
                    {
                        SkipAutoSaveRecoveryPrompt = HasValidStartupArg(desktop.Args),
                    };

                    splash.SetStatus("Lade SidFont-Bank & DSP…", 75);
                    await main.ViewModel.SidFont.AutoLoadKnownSidFontsAsync();

                    splash.SetStatus("Bereit", 100);
                    desktop.MainWindow = main;
                    main.Show();
                    splash.Close();
                    await OpenStartupArgAsync(main, desktop.Args);
                    _ = main.ViewModel.CheckForUpdatesIfDueAsync();
                }
                catch
                {
                    var fallback = new MainWindow
                    {
                        SkipAutoSaveRecoveryPrompt = HasValidStartupArg(desktop.Args),
                    };
                    desktop.MainWindow = fallback;
                    fallback.Show();
                    splash.Close();
                    await OpenStartupArgAsync(fallback, desktop.Args);
                }
            }, DispatcherPriority.Background);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static bool HasValidStartupArg(string[]? args) =>
        args is { Length: > 0 } && !string.IsNullOrWhiteSpace(args[0]) && File.Exists(args[0].Trim());

    private static async Task OpenStartupArgAsync(MainWindow main, string[]? args)
    {
        if (args is not { Length: > 0 } || string.IsNullOrWhiteSpace(args[0]))
            return;

        string rawArg = args[0].Trim();
        if (!File.Exists(rawArg))
            return;

        try
        {
            await main.ViewModel.Actions.OpenRecentFileAsync(Path.GetFullPath(rawArg));
        }
        catch (Exception ex)
        {
            main.ViewModel.Log.Append($"ERROR opening startup argument '{rawArg}': {ex.Message}");
        }
    }
}
