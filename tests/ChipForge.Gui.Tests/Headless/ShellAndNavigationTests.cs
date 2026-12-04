using System;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ChipForge.Gui.Shell;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Tests.Headless;

public sealed class ShellAndNavigationTests
{
    [AvaloniaFact]
    public void MainWindow_ShowsAndRendersFrameCleanly()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.True(win.IsVisible);
            var frame = win.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.True(frame!.PixelSize.Width > 0);
            Assert.True(frame.PixelSize.Height > 0);
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void SplashWindow_SetStatus_UpdatesCleanly()
    {
        var splash = new SplashWindow();
        try
        {
            splash.Show();
            splash.SetStatus("Test", 75);
            Dispatcher.UIThread.RunJobs();

            var frame = splash.CaptureRenderedFrame();
            Assert.NotNull(frame);
        }
        finally
        {
            splash.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void HelpWindow_And_AboutDialog_InstantiateAndShowCleanly()
    {
        var help = new HelpWindow(Workspace.Tracker);
        try
        {
            help.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(help.CaptureRenderedFrame());
        }
        finally
        {
            help.Close();
            Dispatcher.UIThread.RunJobs();
        }

        var about = new AboutDialog();
        try
        {
            about.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(about.CaptureRenderedFrame());
        }
        finally
        {
            about.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void MainViewModel_SwitchesAcrossAllEightWorkspaces()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            Workspace[] expected =
            [
                Workspace.Project,
                Workspace.Tracks,
                Workspace.Arrangement,
                Workspace.Timeline,
                Workspace.Tracker,
                Workspace.Synth,
                Workspace.SidFont,
                Workspace.Tools,
            ];

            foreach (Workspace ws in expected)
            {
                win.ViewModel.ActiveWorkspace = ws;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(ws, win.ViewModel.ActiveWorkspace);
                Assert.False(string.IsNullOrWhiteSpace(win.ViewModel.WorkspaceTitle));
            }

            Assert.NotNull(win.CaptureRenderedFrame());
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void MainViewModel_SwitchesThemesAndLanguages_AndTogglesMonitorStage()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            int[] themes = [0, 1, 2]; // Dark, Light, System
            string[] expectedModes = ["Dark", "Light", "System"];
            for (int i = 0; i < themes.Length; i++)
            {
                win.ViewModel.ThemeIndex = themes[i];
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(themes[i], win.ViewModel.ThemeIndex);
                Assert.Equal(expectedModes[i], win.ViewModel.ThemeMode);
            }

            int langCount = win.ViewModel.Languages.Count;
            Assert.True(langCount >= 2);
            for (int i = 0; i < langCount; i++)
            {
                win.ViewModel.LanguageIndex = i;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(i, win.ViewModel.LanguageIndex);
                Assert.False(string.IsNullOrWhiteSpace(win.ViewModel.WorkspaceTitle));
            }

            win.ViewModel.MonitorStageOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(win.ViewModel.MonitorStageOpen);
            Assert.False(win.ViewModel.ShowCompactMonitor);

            win.ViewModel.MonitorStageOpen = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(win.ViewModel.MonitorStageOpen);
            Assert.Equal(win.ViewModel.MonitorOpen, win.ViewModel.ShowCompactMonitor);

            Assert.NotNull(win.CaptureRenderedFrame());
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void DarkAndLightThemes_RenderTimelineTrackerSidFontAndScopeStageCleanly()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            int[] themes = [0, 1]; // 0 = Dark, 1 = Light
            Workspace[] workspaces = [Workspace.Timeline, Workspace.Tracker, Workspace.SidFont];

            foreach (int themeIdx in themes)
            {
                win.ViewModel.ThemeIndex = themeIdx;
                win.ViewModel.MonitorStageOpen = false;
                Dispatcher.UIThread.RunJobs();

                foreach (Workspace ws in workspaces)
                {
                    win.ViewModel.ActiveWorkspace = ws;
                    Dispatcher.UIThread.RunJobs();

                    var wsFrame = win.CaptureRenderedFrame();
                    Assert.NotNull(wsFrame);
                    Assert.True(wsFrame!.PixelSize.Width > 0);
                    Assert.True(wsFrame.PixelSize.Height > 0);
                }

                win.ViewModel.MonitorStageOpen = true;
                Dispatcher.UIThread.RunJobs();
                Assert.True(win.ViewModel.MonitorStageOpen);

                var stageFrame = win.CaptureRenderedFrame();
                Assert.NotNull(stageFrame);
                Assert.True(stageFrame!.PixelSize.Width > 0);
                Assert.True(stageFrame.PixelSize.Height > 0);

                win.ViewModel.MonitorStageOpen = false;
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            win.ViewModel.MonitorStageOpen = false;
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
