using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Shell;
using ChipForge.Gui.State;
using ChipForge.Gui.ViewModels;
using Xunit;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class DialogsAndConsoleTests : IDisposable
{
    private readonly string _tempDir;

    public DialogsAndConsoleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_DlgTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient cleanup failures.
        }
    }

    private static byte[] BuildTestMidi()
    {
        var track = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08,
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xC0, 0x00,
            0x00, 0x90, 0x3C, 0x64,
            0x60, 0x80, 0x3C, 0x40,
            0x00, 0xFF, 0x2F, 0x00,
        };
        var midi = new List<byte>();
        midi.AddRange(Encoding.ASCII.GetBytes("MThd"));
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x01, 0x01, 0xE0]);
        midi.AddRange(Encoding.ASCII.GetBytes("MTrk"));
        int len = track.Count;
        midi.Add((byte)((len >> 24) & 0xFF));
        midi.Add((byte)((len >> 16) & 0xFF));
        midi.Add((byte)((len >> 8) & 0xFF));
        midi.Add((byte)(len & 0xFF));
        midi.AddRange(track);
        return midi.ToArray();
    }

    [AvaloniaFact]
    public void HelpCatalogAndHelpWindow_FilterSearchSwitchNavAndHandleEmptyState()
    {
        var enArticles = HelpCatalog.GetArticles("en");
        Assert.NotEmpty(enArticles);
        var fallbackArticles = HelpCatalog.GetArticles("nonexistent-lang");
        Assert.Equal(enArticles.Count, fallbackArticles.Count);

        int trackerIdx = HelpCatalog.FindDefaultIndexForWorkspace(enArticles, Workspace.Tracker);
        Assert.InRange(trackerIdx, 0, enArticles.Count - 1);
        Assert.Equal(Workspace.Tracker, enArticles[trackerIdx].RelatedWorkspace);

        Assert.Equal("", HelpCatalog.ShortenSidebarSubtitle("   "));
        Assert.Equal("Alpha · Beta", HelpCatalog.ShortenSidebarSubtitle("Alpha, Beta"));
        string shortened = HelpCatalog.ShortenSidebarSubtitle("Very Long First Term Name With Extra Words, Second Term, Third Term");
        Assert.True(shortened.Length <= 38);

        var helpWin = new HelpWindow(Workspace.Tracker);
        try
        {
            helpWin.Show();
            Dispatcher.UIThread.RunJobs();

            var navList = helpWin.FindControl<StackPanel>("NavList")!;
            var articleHost = helpWin.FindControl<StackPanel>("ArticleHost")!;
            var searchBox = helpWin.FindControl<TextBox>("SearchBox")!;
            Assert.Equal(enArticles.Count, navList.Children.Count);

            // Click first nav item
            var firstBtn = Assert.IsType<Button>(navList.Children[0]);
            firstBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.NotEmpty(articleHost.Children);

            // Search filtering narrows nav list
            searchBox.Text = "Tracker";
            Dispatcher.UIThread.RunJobs();
            Assert.InRange(navList.Children.Count, 1, enArticles.Count);

            // Unmatched search shows HelpNoResults empty state
            searchBox.Text = "zzz_definitely_no_help_match_12345";
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(navList.Children);
            var emptyText = Assert.IsType<TextBlock>(Assert.Single(articleHost.Children));
            Assert.Equal(Loc.Instance["HelpNoResults"], emptyText.Text);

            // Escape closes HelpWindow
            helpWin.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(helpWin.IsVisible);
        }
        finally
        {
            if (helpWin.IsVisible)
                helpWin.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void StudioConfirmDialog_SupportsPrimarySecondaryCancelEscapeAndHighlightedMessage()
    {
        static StudioConfirmDialog CreateDialog(string? secondary = "Alt") =>
            new StudioConfirmDialog(
                title: "Confirm",
                primaryText: "Yes",
                cancelText: "No",
                secondaryText: secondary,
                tone: StudioDialogTone.Info)
            .WithHighlightedMessage("Open {0} here?", "song.sng");

        // 1. Highlighted message & Primary click
        var dPrimary = CreateDialog();
        try
        {
            dPrimary.Show();
            Dispatcher.UIThread.RunJobs();

            var msgText = dPrimary.FindControl<TextBlock>("MessageText")!;
            Assert.NotNull(msgText.Inlines);
            Assert.Equal(3, msgText.Inlines!.Count);
            var highlightRun = Assert.IsType<Run>(msgText.Inlines[1]);
            Assert.Equal("song.sng", highlightRun.Text);

            // Fallback when template has no {0}
            dPrimary.WithHighlightedMessage("Plain fallback", "ignored");
            Assert.Equal("Plain fallback", msgText.Text);

            dPrimary.FindControl<Button>("PrimaryBtn")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(StudioDialogResult.Primary, dPrimary.Result);
        }
        finally
        {
            if (dPrimary.IsVisible) dPrimary.Close();
            Dispatcher.UIThread.RunJobs();
        }

        // 2. Secondary click
        var dSecondary = CreateDialog("New Window");
        try
        {
            dSecondary.Show();
            Dispatcher.UIThread.RunJobs();
            var secBtn = dSecondary.FindControl<Button>("SecondaryBtn")!;
            Assert.True(secBtn.IsVisible);
            secBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(StudioDialogResult.Secondary, dSecondary.Result);
        }
        finally
        {
            if (dSecondary.IsVisible) dSecondary.Close();
            Dispatcher.UIThread.RunJobs();
        }

        // 3. Cancel click
        var dCancel = CreateDialog(null);
        try
        {
            dCancel.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.False(dCancel.FindControl<Button>("SecondaryBtn")!.IsVisible);
            dCancel.FindControl<Button>("CancelBtn")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(StudioDialogResult.Cancel, dCancel.Result);
        }
        finally
        {
            if (dCancel.IsVisible) dCancel.Close();
            Dispatcher.UIThread.RunJobs();
        }

        // 4. Escape key
        var dEscape = CreateDialog();
        try
        {
            dEscape.Show();
            Dispatcher.UIThread.RunJobs();
            dEscape.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(StudioDialogResult.Cancel, dEscape.Result);
            Assert.False(dEscape.IsVisible);
        }
        finally
        {
            if (dEscape.IsVisible) dEscape.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task ConsoleDrawer_ConvertsLevelsHandlesButtonsAndClampsResize()
    {
        using var _ = new SettingsBackupScope();
        Assert.Equal("OK", ConsoleDrawer.LevelLabelConverter.Convert(LogLevel.Success, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("WARN", ConsoleDrawer.LevelLabelConverter.Convert(LogLevel.Warning, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("ERR", ConsoleDrawer.LevelLabelConverter.Convert(LogLevel.Error, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("INFO", ConsoleDrawer.LevelLabelConverter.Convert(LogLevel.Info, typeof(string), null, CultureInfo.InvariantCulture));

        var win = new MainWindow { Width = 1280, Height = 820 };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ConsoleOpen = true;
            vm.Log.Append("info msg\nWARN: check headroom\nERROR: failed step");
            Dispatcher.UIThread.RunJobs();

            var drawer = win.GetVisualDescendants().OfType<ConsoleDrawer>().Single();

            // Copy button sets clipboard text
            var copyMethod = typeof(ConsoleDrawer).GetMethod("OnCopyClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            copyMethod.Invoke(drawer, [null, new RoutedEventArgs()]);
            string? clipText = null;
            var clipDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (DateTime.UtcNow < clipDeadline)
            {
                Dispatcher.UIThread.RunJobs();
                var cb = TopLevel.GetTopLevel(win)?.Clipboard;
                if (cb is not null)
                {
                    using var data = await cb.TryGetDataAsync();
                    clipText = data is not null ? await data.TryGetTextAsync() : null;
                }
                if (!string.IsNullOrEmpty(clipText))
                    break;
                await Task.Delay(15);
            }
            Assert.NotNull(clipText);
            Assert.Contains("info msg", clipText!, StringComparison.Ordinal);
            Assert.Contains("WARN: check headroom", clipText!, StringComparison.Ordinal);
            Assert.Contains("ERROR: failed step", clipText!, StringComparison.Ordinal);

            // Clear button empties Log
            var clearMethod = typeof(ConsoleDrawer).GetMethod("OnClearClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            clearMethod.Invoke(drawer, [null, new RoutedEventArgs()]);
            Assert.True(vm.Log.IsEmpty);

            // Resize clamp bounds [96..520] via real pointer drag on resize handle
            var resizeHandle = drawer.GetVisualDescendants()
                .OfType<Border>()
                .First(b => Grid.GetRow(b) == 0 && b.Cursor is not null);
            var handleOrigin = resizeHandle.TranslatePoint(new Point(resizeHandle.Bounds.Width / 2.0, 2.0), win)!.Value;
            win.MouseDown(handleOrigin, MouseButton.Left);
            win.MouseMove(new Point(handleOrigin.X, handleOrigin.Y - 1000.0));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(520.0, vm.ConsoleHeight);

            win.MouseMove(new Point(handleOrigin.X, handleOrigin.Y + 1000.0));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(96.0, vm.ConsoleHeight);
            win.MouseUp(new Point(handleOrigin.X, handleOrigin.Y + 1000.0), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var closeMethod = typeof(ConsoleDrawer).GetMethod("OnCloseClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            closeMethod.Invoke(drawer, [null, new RoutedEventArgs()]);
            Assert.False(vm.ConsoleOpen);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task App_OpenStartupArgAndHandleForwardedLaunch_HandleValidInvalidAndPromptPaths()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "startup.mid");
        string sngPath = Path.Combine(_tempDir, "startup.sng");
        string sidFontPath = Path.Combine(_tempDir, "startup.sidfont");
        File.WriteAllBytes(midiPath, BuildTestMidi());
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Examples", "chiptune_march.sng"), sngPath);
        SidFontArchive.Save(sidFontPath, new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                FormatVersion = SidFontArchive.FormatVersion,
                Id = "fwd_pack",
                Name = "Forwarded Pack",
                PrimaryChip = "8580",
                Multispeed = 1,
                DefaultProfile = "8580_1x",
                Profiles = ["8580_1x"],
                SupportedChipProfiles = [["8580"]],
            },
            Bank = new SidFontBank(),
            ActiveProfile = "8580_1x",
        });

        var openStartupArg = typeof(App).GetMethod("OpenStartupArgAsync", BindingFlags.Static | BindingFlags.NonPublic);
        var handleForwarded = typeof(App).GetMethod("HandleForwardedLaunchAsync", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(openStartupArg);
        Assert.NotNull(handleForwarded);

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            // 1. OpenStartupArgAsync with missing/null args returns false
            Assert.False(await Assert.IsAssignableFrom<Task<bool>>(openStartupArg!.Invoke(null, [win, new[] { Path.Combine(_tempDir, "missing.mid") }])));
            Assert.False(await Assert.IsAssignableFrom<Task<bool>>(openStartupArg.Invoke(null, [win, Array.Empty<string>()])));

            // 2. OpenStartupArgAsync with valid .sng loads into Tracker
            bool openedSng = await Assert.IsAssignableFrom<Task<bool>>(openStartupArg.Invoke(null, [win, new[] { sngPath }]));
            Assert.True(openedSng);
            Assert.Equal(Workspace.Tracker, win.ViewModel.ActiveWorkspace);

            // 3. HandleForwardedLaunchAsync restores minimized window and ignores missing path
            win.WindowState = WindowState.Minimized;
            await Assert.IsAssignableFrom<Task>(handleForwarded!.Invoke(null, [win, Path.Combine(_tempDir, "does_not_exist.mid")]));
            Assert.Equal(WindowState.Normal, win.WindowState);

            // 4. HandleForwardedLaunchAsync with .sidfont loads directly without modal prompt even when HasActiveSong is true
            await Assert.IsAssignableFrom<Task>(handleForwarded.Invoke(null, [win, sidFontPath]));
            Assert.Equal(Workspace.SidFont, win.ViewModel.ActiveWorkspace);

            // 5. HandleForwardedLaunchAsync with .mid while HasActiveSong == true shows StudioConfirmDialog -> Primary ("Open here")
            Assert.True(win.ViewModel.Session.HasActiveSong);
            var forwardTask = Assert.IsAssignableFrom<Task>(handleForwarded.Invoke(null, [win, midiPath]));
            for (int i = 0; i < 40 && win.OwnedWindows.Count == 0; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }
            var confirmDlg = win.OwnedWindows.OfType<StudioConfirmDialog>().FirstOrDefault();
            Assert.NotNull(confirmDlg);
            confirmDlg!.FindControl<Button>("PrimaryBtn")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            await forwardTask;
            Assert.Equal(midiPath, win.ViewModel.Session.InputPath);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
