using System;
using Avalonia;

namespace ChipForge.Gui;

internal sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (!SingleInstanceCoordinator.TryForwardOrAcquire(args, out var coordinator))
            return;

        using var _ = coordinator;
        App.SingleInstance = coordinator;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
