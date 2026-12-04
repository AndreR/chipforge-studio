using System;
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

                    var main = new MainWindow();

                    splash.SetStatus("Lade SidFont-Bank & DSP…", 75);
                    await main.ViewModel.SidFont.AutoLoadKnownSidFontsAsync();

                    splash.SetStatus("Bereit", 100);
                    desktop.MainWindow = main;
                    main.Show();
                    splash.Close();
                }
                catch
                {
                    var fallback = new MainWindow();
                    desktop.MainWindow = fallback;
                    fallback.Show();
                    splash.Close();
                }
            }, DispatcherPriority.Background);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
