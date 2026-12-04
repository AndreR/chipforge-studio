using Avalonia;
using Avalonia.Headless;
using Midi2Sid.Gui;

[assembly: AvaloniaTestApplication(typeof(Midi2Sid.Gui.Tests.Headless.TestAppBuilder))]

namespace Midi2Sid.Gui.Tests.Headless;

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
