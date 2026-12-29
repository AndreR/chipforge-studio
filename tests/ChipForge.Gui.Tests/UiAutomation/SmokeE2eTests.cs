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

namespace ChipForge.Gui.Tests.UiAutomation;

[Collection("PreviewAudioService")]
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
            _output.WriteLine("Skipped FlaUI UIA3 smoke test (set RUN_FLAUI=1 to execute against Release ChipForge.Gui.exe).");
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
                    if (rb.Patterns.SelectionItem.IsSupported)
                        rb.Patterns.SelectionItem.Pattern.Select();
                    else if (rb.Patterns.Invoke.IsSupported)
                        rb.Patterns.Invoke.Pattern.Invoke();
                    Thread.Sleep(100);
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

            Assert.True(exitResult.Result, "ChipForge.Gui.exe did not exit cleanly within timeout after closing main window.");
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

    [Fact]
    public void HelpWindow_And_FullscreenStage_OpenAndCloseCleanly()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("RUN_FLAUI"), "1", StringComparison.Ordinal))
        {
            _output.WriteLine("Skipped FlaUI secondary-window test (set RUN_FLAUI=1 to execute against Release ChipForge.Gui.exe).");
            return;
        }

        string exePath = ResolveReleaseGuiExePath();
        Assert.True(File.Exists(exePath), $"Release executable not found at: {exePath}");

        using var automation = new UIA3Automation();
        using var app = Application.Launch(exePath);
        try
        {
            var mainWindow = Retry.WhileNull(
                () => FindMainWindow(app, automation),
                timeout: TimeSpan.FromSeconds(15),
                interval: TimeSpan.FromMilliseconds(200)).Result;
            Assert.NotNull(mainWindow);

            // 1. Invoke the '?' Help button via UIA (avoids SendInput UIPI restrictions) -> opens secondary HelpWindow
            var helpBtn = Retry.WhileNull(
                () => mainWindow!.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName("?"))),
                timeout: TimeSpan.FromSeconds(5),
                interval: TimeSpan.FromMilliseconds(150)).Result;
            Assert.NotNull(helpBtn);
            helpBtn!.Patterns.Invoke.Pattern.Invoke();

            var helpWindow = Retry.WhileNull(
                () => FindSecondaryWindow(app, automation, mainWindow!),
                timeout: TimeSpan.FromSeconds(5),
                interval: TimeSpan.FromMilliseconds(150)).Result;
            Assert.NotNull(helpWindow);
            _output.WriteLine($"Opened secondary HelpWindow: '{helpWindow!.Title}'");

            var closeHelpBtn = helpWindow
                .FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                .FirstOrDefault(b =>
                {
                    string n = b.Properties.Name.ValueOrDefault ?? "";
                    return n.Contains("Schließen", StringComparison.OrdinalIgnoreCase)
                        || n.Contains("Close", StringComparison.OrdinalIgnoreCase);
                });
            if (closeHelpBtn is not null)
                closeHelpBtn.Patterns.Invoke.Pattern.Invoke();
            else
                helpWindow.Close();

            var helpClosed = Retry.WhileTrue(
                () => FindSecondaryWindow(app, automation, mainWindow!) is not null,
                timeout: TimeSpan.FromSeconds(5),
                interval: TimeSpan.FromMilliseconds(150)).Success;
            Assert.True(helpClosed, "HelpWindow did not close cleanly.");

            // 2. Toggle the Fullscreen Stage button via pure UIA TogglePattern (no SendInput), then exit Stage
            var stageBtn = mainWindow!
                .FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                .FirstOrDefault(b =>
                {
                    string n = b.Properties.Name.ValueOrDefault ?? "";
                    return n.Contains("Vollbild", StringComparison.OrdinalIgnoreCase)
                        || n.Contains("Fullscreen", StringComparison.OrdinalIgnoreCase);
                });
            Assert.NotNull(stageBtn);
            if (stageBtn!.Patterns.Toggle.IsSupported)
                stageBtn.Patterns.Toggle.Pattern.Toggle();
            else if (stageBtn.Patterns.Invoke.IsSupported)
                stageBtn.Patterns.Invoke.Pattern.Invoke();
            Thread.Sleep(250);
            Assert.False(app.HasExited);

            var exitStageBtn = mainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                .FirstOrDefault(b =>
                {
                    string n = b.Properties.Name.ValueOrDefault ?? "";
                    return n.Contains("Beenden", StringComparison.OrdinalIgnoreCase)
                        || n.Contains("Exit", StringComparison.OrdinalIgnoreCase);
                });
            if (exitStageBtn is not null && exitStageBtn.Patterns.Invoke.IsSupported)
                exitStageBtn.Patterns.Invoke.Pattern.Invoke();
            else if (stageBtn.Patterns.Toggle.IsSupported)
                stageBtn.Patterns.Toggle.Pattern.Toggle();
            Thread.Sleep(200);

            // 3. Clean exit
            mainWindow.Close();
            var exited = Retry.WhileFalse(
                () => app.HasExited,
                timeout: TimeSpan.FromSeconds(10),
                interval: TimeSpan.FromMilliseconds(100)).Result;
            Assert.True(exited, "ChipForge.Gui.exe did not exit cleanly after secondary-window test.");
            Assert.Equal(0, app.ExitCode);
        }
        finally
        {
            if (!app.HasExited)
            {
                try { app.Kill(); } catch { }
            }
        }
    }

    private static Window? FindSecondaryWindow(Application app, UIA3Automation automation, Window mainWindow)
    {
        try
        {
            var mainHandle = mainWindow.Properties.NativeWindowHandle.ValueOrDefault;

            // Owned Avalonia windows (Show(owner)) appear as UIA children of the owner window
            foreach (var el in mainWindow.FindAllChildren(cf => cf.ByControlType(ControlType.Window)))
            {
                var win = el.AsWindow();
                var h = win.Properties.NativeWindowHandle.ValueOrDefault;
                if (h != IntPtr.Zero && h != mainHandle && win.BoundingRectangle.Width > 300)
                    return win;
            }

            var desktop = automation.GetDesktop();
            var pid = app.ProcessId;
            foreach (var el in desktop.FindAllChildren(cf => cf.ByControlType(ControlType.Window).And(cf.ByProcessId(pid))))
            {
                var win = el.AsWindow();
                var h = win.Properties.NativeWindowHandle.ValueOrDefault;
                if (h != IntPtr.Zero && h != mainHandle && win.BoundingRectangle.Width > 300)
                    return win;
            }
            return null;
        }
        catch
        {
            return null;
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
        const string canonical = @"P:\GameDev\Dev\Midi2Sid\src\ChipForge.Gui\bin\Release\net10.0\ChipForge.Gui.exe";
        if (File.Exists(canonical))
            return canonical;

        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            string probe = Path.Combine(dir, "src", "ChipForge.Gui", "bin", "Release", "net10.0", "ChipForge.Gui.exe");
            if (File.Exists(probe))
                return probe;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return canonical;
    }
}
