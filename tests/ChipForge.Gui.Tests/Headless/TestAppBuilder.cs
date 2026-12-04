using Avalonia;
using Avalonia.Headless;
using ChipForge.Gui;

[assembly: AvaloniaTestApplication(typeof(ChipForge.Gui.Tests.Headless.TestAppBuilder))]

namespace ChipForge.Gui.Tests.Headless;

public sealed class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false,
            });
}
