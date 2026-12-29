using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChipForge.Core;
using ChipForge.Gui.Shell;
using ChipForge.Gui.ViewModels;
using ChipForge.Gui.Views;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class WorkspaceViewsInteractionTests : IDisposable
{
    private readonly string _tempDir;

    public WorkspaceViewsInteractionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_ViewsTests_{Guid.NewGuid():N}");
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

    [AvaloniaFact]
    public void ToolsView_LedsAndCultureAwareBrightnessReadout_UpdateLive()
    {
        using var _ = new SettingsBackupScope();
        string prevLang = Loc.Instance.CurrentLanguage;
        string dummyTool = Path.Combine(_tempDir, "tool.exe");
        File.WriteAllText(dummyTool, "stub");
        string missingTool = Path.Combine(_tempDir, "does_not_exist.exe");

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tools;
            Dispatcher.UIThread.RunJobs();

            var toolsView = win.GetVisualDescendants().OfType<ToolsView>().Single();
            var ledGt2Reloc = toolsView.FindControl<Border>("LedGt2Reloc")!;
            var ledZx02 = toolsView.FindControl<Border>("LedZx02")!;
            var ledVsid = toolsView.FindControl<Border>("LedVsid")!;
            var ledGt2 = toolsView.FindControl<Border>("LedGt2")!;
            var ledU64 = toolsView.FindControl<Border>("LedU64")!;
            var brightnessText = toolsView.FindControl<TextBlock>("BrightnessValueText")!;

            // Missing paths set "error" and clear "ok"
            vm.Session.Gt2RelocPath = missingTool;
            vm.Session.Zx02Path = missingTool;
            vm.Session.VsidPath = missingTool;
            vm.Session.Gt2ExePath = missingTool;
            vm.Session.Ultimate64Host = "";
            Dispatcher.UIThread.RunJobs();

            Assert.Contains("error", ledGt2Reloc.Classes);
            Assert.DoesNotContain("ok", ledGt2Reloc.Classes);
            Assert.Contains("error", ledZx02.Classes);
            Assert.Contains("error", ledVsid.Classes);
            Assert.Contains("error", ledGt2.Classes);
            Assert.DoesNotContain("ok", ledU64.Classes);

            // Existing paths set "ok" and clear "error"
            vm.Session.Gt2RelocPath = dummyTool;
            vm.Session.Zx02Path = dummyTool;
            vm.Session.VsidPath = dummyTool;
            vm.Session.Gt2ExePath = dummyTool;
            vm.Session.Ultimate64Host = "192.168.1.64";
            Dispatcher.UIThread.RunJobs();

            Assert.Contains("ok", ledGt2Reloc.Classes);
            Assert.DoesNotContain("error", ledGt2Reloc.Classes);
            Assert.Contains("ok", ledZx02.Classes);
            Assert.Contains("ok", ledVsid.Classes);
            Assert.Contains("ok", ledGt2.Classes);
            Assert.Contains("ok", ledU64.Classes);

            // Culture-aware brightness formatting across language switches
            vm.Session.Brightness = 0.35;
            Loc.Instance.SetLanguage("de");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("+0,35", brightnessText.Text);

            Loc.Instance.SetLanguage("en");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("+0.35", brightnessText.Text);

            vm.Session.Brightness = -0.25;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("-0.25", brightnessText.Text);

            using var frame = win.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.True(frame!.PixelSize.Width > 0 && frame.PixelSize.Height > 0);
        }
        finally
        {
            Loc.Instance.SetLanguage(prevLang);
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void TransportBar_PlayIconSwapAndRenderLedBusyClass_RespondToPreviewState()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            var bar = win.GetVisualDescendants().OfType<TransportBar>().Single();
            var playButton = bar.FindControl<Button>("PlayButton")!;
            var playIcon = bar.FindControl<PathIcon>("PlayIcon")!;
            var renderLed = bar.FindControl<Border>("RenderLed")!;

            var iconPlay = (Geometry)bar.FindResource("IconPlay")!;
            var iconPause = (Geometry)bar.FindResource("IconPause")!;

            Assert.Same(iconPlay, playIcon.Data);
            Assert.DoesNotContain("busy", renderLed.Classes);

            vm.Preview.IsPlaying = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Same(iconPause, playIcon.Data);
            Assert.Equal(Loc.Instance["PausePreview"], ToolTip.GetTip(playButton));

            vm.Preview.IsPlaying = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Same(iconPlay, playIcon.Data);
            Assert.Equal(Loc.Instance["PlayPreviewTip"], ToolTip.GetTip(playButton));

            vm.Preview.IsRendering = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("busy", renderLed.Classes);

            vm.Preview.IsRendering = false;
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("busy", renderLed.Classes);

            using var frame = win.CaptureRenderedFrame();
            Assert.NotNull(frame);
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
