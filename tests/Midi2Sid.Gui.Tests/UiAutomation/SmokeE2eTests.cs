using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;
using FlaUI.UIA3;

namespace Midi2Sid.Gui.Tests.UiAutomation;

public sealed class SmokeE2eTests
{
    private readonly ITestOutputHelper _output;

    public SmokeE2eTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void LaunchApp_NavigateWorkspaces_AndCloseCleanly()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("RUN_FLAUI"), "1", StringComparison.Ordinal))
        {
            _output.WriteLine("Skipped FlaUI UIA3 smoke test (set RUN_FLAUI=1 to execute against Release Midi2Sid.Gui.exe).");
            return;
        }

        string exePath = ResolveReleaseGuiExePath();
        Assert.True(File.Exists(exePath), $"Release executable not found at: {exePath}");

        using var automation = new UIA3Automation();
        using var app = Application.Launch(exePath);
        try
        {
            var mainWinResult = Retry.WhileNull(
                () => FindMainWindow(app, automation),
                timeout: TimeSpan.FromSeconds(15),
                interval: TimeSpan.FromMilliseconds(200));

            var mainWindow = mainWinResult.Result;
            Assert.NotNull(mainWindow);
            Assert.False(app.HasExited);

            mainWindow!.SetForeground();

            // Navigate across workspace rail RadioButtons when exposed via UIA tree
            var railButtons = mainWindow
                .FindAllDescendants(cf => cf.ByControlType(ControlType.RadioButton))
                .Where(rb => rb.IsEnabled && rb.BoundingRectangle.Width is > 20 and < 90)
                .ToList();

            _output.WriteLine($"Discovered {railButtons.Count} workspace rail RadioButton elements.");
            foreach (var rb in railButtons)
            {
                try
                {
                    rb.Click();
                    Thread.Sleep(120);
                }
                catch
                {
                    // Continue smoke navigation if a transient layout shift occurs.
                }
            }

            mainWindow.Close();

            var exitResult = Retry.WhileFalse(
                () => app.HasExited,
                timeout: TimeSpan.FromSeconds(10),
                interval: TimeSpan.FromMilliseconds(100));

            Assert.True(exitResult.Result, "Midi2Sid.Gui.exe did not exit cleanly within timeout after closing main window.");
            Assert.Equal(0, app.ExitCode);
        }
        finally
        {
            if (!app.HasExited)
            {
                try
                {
                    app.Kill();
                }
                catch
                {
                    // Ignore cleanup errors if process already exited.
                }
            }
        }
    }

    private static Window? FindMainWindow(Application app, UIA3Automation automation)
    {
        try
        {
            var desktop = automation.GetDesktop();
            var pid = app.ProcessId;
            var candidates = desktop.FindAllChildren(cf =>
                cf.ByControlType(ControlType.Window).And(cf.ByProcessId(pid)));

            foreach (var el in candidates)
            {
                var win = el.AsWindow();
                // SplashWindow shares title "ChipForge Studio" at 440x236; wait for full MainWindow (>= 900px wide)
                if (string.Equals(win.Title, "ChipForge Studio", StringComparison.Ordinal)
                    && win.BoundingRectangle.Width >= 900)
                {
                    return win;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveReleaseGuiExePath()
    {
        const string canonical = @"P:\GameDev\Dev\Midi2Sid\src\Midi2Sid.Gui\bin\Release\net10.0\Midi2Sid.Gui.exe";
        if (File.Exists(canonical))
            return canonical;

        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            string probe = Path.Combine(dir, "src", "Midi2Sid.Gui", "bin", "Release", "net10.0", "Midi2Sid.Gui.exe");
            if (File.Exists(probe))
                return probe;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return canonical;
    }
}
