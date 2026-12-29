using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChipForge.Core;
using ChipForge.Gui.Shell;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class ShellAndNavigationTests
{
    [AvaloniaFact]
    public void SplashWindow_SetStatus_UpdatesCleanly()
    {
        var splash = new SplashWindow();
        try
        {
            splash.Show();
            splash.SetStatus("Test", 75);
            Dispatcher.UIThread.RunJobs();

            var statusLabel = splash.FindControl<TextBlock>("StatusLabel");
            var percentLabel = splash.FindControl<TextBlock>("PercentLabel");
            var progress = splash.FindControl<ProgressBar>("LoadProgress");
            Assert.NotNull(statusLabel);
            Assert.NotNull(percentLabel);
            Assert.NotNull(progress);
            Assert.Equal("Test", statusLabel!.Text);
            Assert.Equal("75 %", percentLabel!.Text);
            Assert.Equal(75.0, progress!.Value);

            splash.SetStatus("Done", 120);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Done", statusLabel.Text);
            Assert.Equal("100 %", percentLabel.Text);
            Assert.Equal(100.0, progress.Value);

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
        var articles = HelpCatalog.GetArticles(Loc.Instance.CurrentLanguage);
        int trackerIdx = HelpCatalog.FindDefaultIndexForWorkspace(articles, Workspace.Tracker);
        var trackerArticle = articles[trackerIdx];

        var help = new HelpWindow(Workspace.Tracker);
        try
        {
            help.Show();
            Dispatcher.UIThread.RunJobs();

            var navList = help.FindControl<StackPanel>("NavList");
            var articleHost = help.FindControl<StackPanel>("ArticleHost");
            var searchBox = help.FindControl<TextBox>("SearchBox");
            Assert.NotNull(navList);
            Assert.NotNull(articleHost);
            Assert.NotNull(searchBox);

            Assert.Equal(articles.Count, navList!.Children.Count);
            var activeNavBtn = Assert.Single(navList.Children.OfType<Button>(), b => b.Classes.Contains("active"));
            var activeTitle = Assert.IsType<TextBlock>(Assert.IsType<StackPanel>(activeNavBtn.Content).Children[0]);
            Assert.Equal(trackerArticle.Title, activeTitle.Text);

            var headerStack = Assert.IsType<StackPanel>(articleHost!.Children[0]);
            Assert.Equal(trackerArticle.Title, Assert.IsType<TextBlock>(headerStack.Children[0]).Text);
            Assert.Equal(trackerArticle.Subtitle, Assert.IsType<TextBlock>(headerStack.Children[1]).Text);
            Assert.True(articleHost.Children.Count >= 2 + trackerArticle.Sections.Count);

            searchBox!.Text = trackerArticle.Title;
            Dispatcher.UIThread.RunJobs();
            Assert.InRange(navList.Children.Count, 1, articles.Count - 1);

            searchBox.Text = "zzz_unmatched_query_999";
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(navList.Children);
            var noResultTb = Assert.IsType<TextBlock>(Assert.Single(articleHost.Children));
            Assert.Equal(Loc.Instance["HelpNoResults"], noResultTb.Text);

            searchBox.Text = "";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(articles.Count, navList.Children.Count);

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

            var versionText = about.FindControl<TextBlock>("VersionText");
            var backendText = about.FindControl<TextBlock>("BackendStatusText");
            var updateSection = about.FindControl<StackPanel>("UpdateSection");
            Assert.NotNull(versionText);
            Assert.NotNull(backendText);
            Assert.NotNull(updateSection);

            Assert.False(string.IsNullOrWhiteSpace(versionText!.Text));
            Assert.StartsWith("v", versionText.Text);
            bool hasDsp = NativeDsp.IsAvailable();
            bool hasCuda = hasDsp && NativeDsp.chipforge_cuda_available() != 0;
            string expectedBackendKey = hasCuda
                ? "AboutBackendCuda"
                : (hasDsp ? "AboutBackendCpu" : "AboutBackendManaged");
            Assert.Equal(Loc.Instance[expectedBackendKey], backendText!.Text);
            Assert.False(updateSection!.IsVisible);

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
            Assert.True(win.IsVisible);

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
    public void MainViewModel_SwitchesThemesAndLanguages_AndTogglesMonitorStage()
    {
        using var _ = new SettingsBackupScope();
        string prevLang = Loc.Instance.CurrentLanguage;
        var prevTheme = Avalonia.Application.Current?.RequestedThemeVariant;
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
            Loc.Instance.SetLanguage(prevLang);
            if (Avalonia.Application.Current is not null)
                Avalonia.Application.Current.RequestedThemeVariant = prevTheme;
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

    [AvaloniaFact]
    public async Task SynthView_MixOptimizationCard_EffortLocalizationAndBusyStates_WorkCleanly()
    {
        using var _ = new SettingsBackupScope();
        string tempMidi = Path.Combine(Path.GetTempPath(), $"chipforge_mixopt_{Guid.NewGuid():N}.mid");
        File.WriteAllBytes(tempMidi,
        [
            0x4D, 0x54, 0x68, 0x64, 0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x01, 0x01, 0xE0,
            0x4D, 0x54, 0x72, 0x6B, 0x00, 0x00, 0x00, 0x10,
            0x00, 0xC0, 0x00,
            0x00, 0x90, 0x3C, 0x64,
            0x60, 0x80, 0x3C, 0x40,
            0x00, 0xFF, 0x2F, 0x00,
        ]);
        var win = new MainWindow { Width = 1024, Height = 680 };
        try
        {
            win.Show();
            win.ViewModel.Session.SoundFontPath = "";
            win.ViewModel.Session.SetMidiInput(tempMidi);
            Dispatcher.UIThread.RunJobs();
            await win.ViewModel.Preview.WaitForPrewarmAsync();
            for (int i = 0; i < 200 && (win.ViewModel.Preview.IsRendering || win.ViewModel.Preview.IsPrewarming); i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(25);
            }
            Dispatcher.UIThread.RunJobs();
            Assert.False(win.ViewModel.Preview.IsRendering || win.ViewModel.Preview.IsPrewarming);
            win.ViewModel.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            var synth = win.ViewModel.Synth;
            synth.MixOptEffortIndex = 2; // Thorough
            synth.MixOptEffortIndex = -1; // Avalonia ComboBox detach writeback must be ignored
            Assert.Equal(2, synth.MixOptEffortIndex);

            // Switch languages and verify Effort selection survives & MixReportHeader localizes Effort
            int deIdx = win.ViewModel.Languages.IndexOf("DE");
            int enIdx = win.ViewModel.Languages.IndexOf("EN");
            Assert.True(deIdx >= 0 && enIdx >= 0);

            PreviewAudioService.SetActiveMixOptimizationLayer(new ProjectMixOptimizationLayer
            {
                IsActive = true,
                Effort = "thorough",
                Report = new MixOptimizationReport
                {
                    RanWithSf2 = false,
                    ElapsedSeconds = 3.4,
                    ResolvedFilterConflicts = 2,
                    ChipVolumeAdjustments = 1,
                    TierChanges = 1,
                    UnifiedSubVariants = 0,
                    BeforeMixLoss = 0.510,
                    AfterMixLoss = 0.420,
                    ComboSuggestions =
                    [
                        new ComboInstrumentSuggestion
                        {
                            SuggestionId = "combo_0-1_40_42",
                            TrackIndices = [0, 1],
                            GmPrograms = [40, 42],
                            Label = "Violin + Cello",
                            Reason = "75% overlap",
                            EstimatedVoiceSavings = 1,
                            OverlapRatio = 0.75,
                            IsParallelInterval = true,
                            SavesFilterContention = true,
                            IsApplied = true,
                            BuiltInstrumentId = 5,
                        },
                    ],
                },
            });

            win.ViewModel.LanguageIndex = deIdx;
            synth.RefreshMixOptimizationState();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, synth.MixOptEffortIndex);
            Assert.True(synth.HasMixOptimizationOverlay);
            Assert.Contains(Loc.Instance["MixOptEffortThorough"], synth.MixReportHeaderText);
            Assert.Contains("(1)", synth.MixComboSuggestionsLabel);
            Assert.Equal(string.Format(Loc.Instance.CurrentCulture, "{0:F3} → {1:F3}", 0.510, 0.420), synth.MixStatLossValue);
            Assert.True(synth.IsMixLossImproved);
            var row = Assert.Single(synth.ComboSuggestions);
            Assert.Equal("#05", row.BuiltInstrumentBadge);
            Assert.Contains(Loc.Instance["MixOptComboFilterContention"], row.Reason);

            // Verify joined Bootstrap-style btnGroup geometry (constant width across options + matching height + 1px shared border)
            var effortCombo = win.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "MixOptEffortCombo");
            var optBtn = win.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "OptimizeMixBtn");
            double widthThorough = effortCombo.Bounds.Width;
            synth.MixOptEffortIndex = 0;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(widthThorough, effortCombo.Bounds.Width, 0.5);
            synth.MixOptEffortIndex = 2;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(effortCombo.Bounds.Height, optBtn.Bounds.Height, 0.5);
            Assert.Equal(effortCombo.Bounds.Right - 1.0, optBtn.Bounds.Left, 0.5);

            win.ViewModel.LanguageIndex = enIdx;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, synth.MixOptEffortIndex);
            Assert.Contains("Thorough", synth.MixReportHeaderText);
            Assert.Contains("relieves filter contention", row.Reason);

            // Global AppProgressService drives StatusBar, Taskbar, and Preview.IsBusy (scope spectrum animation)
            bool cancelled = false;
            using (var activity = win.ViewModel.Progress.Begin(
                status: "50% · Stage B: Testing layout",
                isIndeterminate: false,
                animateScope: true,
                showInTaskbar: true,
                onCancel: () => cancelled = true))
            {
                activity.Report(percent: 50.0);
                synth.IsMixOptimizing = true;
                Dispatcher.UIThread.RunJobs();

                Assert.True(win.ViewModel.Progress.IsActive);
                Assert.False(win.ViewModel.Progress.IsIndeterminate);
                Assert.Equal(50.0, win.ViewModel.Progress.Progress, 0.1);
                Assert.True(win.ViewModel.Progress.HasTaskbarProgress);
                Assert.True(win.ViewModel.Progress.CanCancel);
                Assert.True(win.ViewModel.Preview.IsBusy);
                Assert.False(synth.CanResetAuto);
                Assert.False(synth.CanDeleteSelected);
                Assert.False(synth.CanExportSelectedToCustomSidFont);
                Assert.False(synth.CanBuildSf2);
                Assert.False(synth.CanRunMixAction);
                Assert.False(synth.CanOptimizeMix);

                var frame = win.CaptureRenderedFrame();
                Assert.NotNull(frame);
                Assert.True(frame!.PixelSize.Width >= 1024);

                win.ViewModel.Progress.CancelActive();
                Assert.True(cancelled);
                synth.IsMixOptimizing = false;
            }
            Dispatcher.UIThread.RunJobs();
            for (int i = 0; i < 200 && win.ViewModel.Preview.IsBusy; i++)
            {
                Dispatcher.UIThread.RunJobs();
                System.Threading.Thread.Sleep(25);
            }
            Assert.False(win.ViewModel.Progress.IsActive);
            Assert.False(win.ViewModel.Preview.IsBusy);
        }
        finally
        {
            PreviewAudioService.ClearMixOptimizationOverlay();
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
            try { if (File.Exists(tempMidi)) File.Delete(tempMidi); } catch { }
        }
    }

    [AvaloniaFact]
    public void ScopeStageView_ShowsLiveTempoAndRendersStandardAndVfdHudCleanly()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            win.ViewModel.Session.StartNewStandaloneSong(bpm: 120.0, bars: 4, tsNum: 4, tsDen: 4, rowsPerBeat: 4);
            win.ViewModel.MonitorStageOpen = true;
            win.ViewModel.StageVfdMode = false;
            Dispatcher.UIThread.RunJobs();

            var stage = win.GetVisualDescendants().OfType<ChipForge.Gui.Shell.ScopeStageView>().Single();
            var tempoReadout = stage.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "TempoReadout");
            var vfdBar = stage.GetVisualDescendants().OfType<ChipForge.Gui.Controls.VfdTelemetryBarControl>().Single();

            var updateMethod = typeof(ChipForge.Gui.Shell.ScopeStageView).GetMethod(
                "UpdateTelemetryHud",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var toggleMethod = typeof(ChipForge.Gui.Shell.ScopeStageView).GetMethod(
                "ToggleTempoDisplayMode",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(updateMethod);
            Assert.NotNull(toggleMethod);

            // <100 BPM vs >=100 BPM preserves constant fixed-width display without shifting layout
            win.ViewModel.Session.StartNewStandaloneSong(bpm: 95.0, bars: 4, tsNum: 4, tsDen: 4, rowsPerBeat: 4);
            updateMethod!.Invoke(stage, [win.ViewModel.Preview, win.ViewModel.Session, null, 1, 0.0]);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(" 95 BPM", tempoReadout.Text);
            double widthUnder100 = tempoReadout.Bounds.Width;

            win.ViewModel.Session.StartNewStandaloneSong(bpm: 120.0, bars: 4, tsNum: 4, tsDen: 4, rowsPerBeat: 4);
            updateMethod.Invoke(stage, [win.ViewModel.Preview, win.ViewModel.Session, null, 1, 0.0]);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("120 BPM", tempoReadout.Text);
            Assert.Equal(widthUnder100, tempoReadout.Bounds.Width, 0.1);

            win.ViewModel.Preview.SpeedPct = 150;
            updateMethod.Invoke(stage, [win.ViewModel.Preview, win.ViewModel.Session, null, 1, 0.0]);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("180 BPM", tempoReadout.Text);
            Assert.Equal(widthUnder100, tempoReadout.Bounds.Width, 0.1);

            // Click toggle switches cleanly between BPM and raw ticks/row (and back)
            toggleMethod!.Invoke(stage, null);
            Dispatcher.UIThread.RunJobs();
            Assert.EndsWith(" TKS", tempoReadout.Text);
            Assert.Equal(7, tempoReadout.Text!.Length);
            Assert.Equal(widthUnder100, tempoReadout.Bounds.Width, 0.1);

            toggleMethod.Invoke(stage, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("180 BPM", tempoReadout.Text);

            win.ViewModel.StageVfdMode = true;
            Dispatcher.UIThread.RunJobs();
            updateMethod.Invoke(stage, [win.ViewModel.Preview, win.ViewModel.Session, null, 1, 0.0]);
            vfdBar.UpdateTelemetry("T001 $000", 2, "PAL 1X", "1/3", true, "-12.0DB", 0.5f, false, 60, " 95 BPM", false, true, "1.2/32.0K", 0, "32/312  10%", 0, "", "", "");
            Dispatcher.UIThread.RunJobs();

            // VFD voice header always reserves all 10 annunciator etchings (including fixed SUB and MOD flags)
            var scopeStrip = stage.GetVisualDescendants().OfType<ChipForge.Gui.Controls.VoiceScopeStrip>().Single();
            var buildAnn = typeof(ChipForge.Gui.Controls.VoiceScopeStrip).GetMethod(
                "BuildVoiceVfdAnnunciators",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var voiceStateType = typeof(ChipForge.Gui.Controls.VoiceScopeStrip).GetNestedType(
                "VoiceState",
                System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(buildAnn);
            Assert.NotNull(voiceStateType);
            var idleState = Activator.CreateInstance(voiceStateType!);
            var anns = Assert.IsAssignableFrom<IReadOnlyList<ChipForge.Gui.Controls.VfdAnnunciator>>(
                buildAnn!.Invoke(scopeStrip, [-1, 0, idleState, false]));
            Assert.Equal(10, anns.Count);
            Assert.Equal("SUB", anns[0].Label);
            Assert.False(anns[0].Active);
            Assert.Equal("FLT", anns[1].Label);
            Assert.Equal("MOD", anns[8].Label);
            Assert.False(anns[8].Active);
            Assert.Equal("MUTE", anns[9].Label);

            Assert.NotNull(win.CaptureRenderedFrame());
        }
        finally
        {
            win.ViewModel.MonitorStageOpen = false;
            win.ViewModel.Preview.SpeedPct = 100;
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void VoiceScopeStrip_RendersCouplingOnBothSynthesizeAndConcurrentAudibleModulator()
    {
        // 1. Hardware-accurate Synthesize coupling: RM affects TRI (0x11) only, HardSync resets phase for any wave
        var plainTri = new float[128];
        var rmTri = new float[128];
        var plainSaw = new float[128];
        var rmSawNoTri = new float[128];
        var syncSaw = new float[128];
        ChipForge.Gui.Controls.VoiceScopeStrip.Synthesize(plainTri, 0x11, 2.0, 0.9, 1);
        ChipForge.Gui.Controls.VoiceScopeStrip.Synthesize(rmTri, 0x11, 2.0, 0.9, 1, modFlags: 0x04, modCycles: 3.1);
        ChipForge.Gui.Controls.VoiceScopeStrip.Synthesize(plainSaw, 0x21, 2.0, 0.9, 1);
        ChipForge.Gui.Controls.VoiceScopeStrip.Synthesize(rmSawNoTri, 0x21, 2.0, 0.9, 1, modFlags: 0x04, modCycles: 3.1);
        ChipForge.Gui.Controls.VoiceScopeStrip.Synthesize(syncSaw, 0x21, 2.0, 0.9, 1, modFlags: 0x02, modCycles: 2.7);

        Assert.NotEqual(plainTri, rmTri);
        Assert.Equal(plainSaw, rmSawNoTri); // SAW without TRI ignores RingMod on real SID
        Assert.NotEqual(plainSaw, syncSaw);

        // 2. Concurrent audible modulator (V1 playing C-3 while modulating V2 TRI+RM C-4) keeps own note & gains role tag
        PreviewAudioService.Stop();
        var scope = new ChipForge.Gui.Controls.VoiceScopeStrip
        {
            Width = 900,
            Height = 540,
            StageMode = true,
            VfdMode = true,
        };
        var win = new Window { Width = 920, Height = 560, Content = scope };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var timeline = new PreviewNoteEvent[]
            {
                new(0.0, 1.0, 0, 48, 0x21, 0, SidInstId: 1, SidInstName: "Bass"),   // V1: audible modulator
                new(0.0, 1.0, 1, 60, 0x15, 0, SidInstId: 2, SidInstName: "RmLead"), // V2: TRI+RM carrier
            };
            scope.Update(0.25, 3, 1, timeline, isSidMode: true, mutedVoices: null);
            scope.InvalidateVisual();
            Dispatcher.UIThread.RunJobs();

            var statesField = typeof(ChipForge.Gui.Controls.VoiceScopeStrip).GetField(
                "_voiceStates",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var states = statesField!.GetValue(scope) as Array;
            Assert.NotNull(states);
            Assert.True(states!.Length >= 3);

            var v0 = states.GetValue(0)!;
            var vsType = v0.GetType();
            Assert.Equal("C-3", (string)vsType.GetProperty("Note")!.GetValue(v0)!);
            Assert.Contains("RM→V2", (string)vsType.GetProperty("Wave")!.GetValue(v0)!);
            Assert.True((bool)vsType.GetProperty("ModulatorIsAudible")!.GetValue(v0)!);
            Assert.Equal(1, (int)vsType.GetProperty("ModTargetVoice")!.GetValue(v0)!);

            // Carrier with non-TRI waveform + RM bit does NOT light [RNG] annunciator; audible modulator lights [MOD]
            var buildAnn = typeof(ChipForge.Gui.Controls.VoiceScopeStrip).GetMethod(
                "BuildVoiceVfdAnnunciators",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var modAnns = Assert.IsAssignableFrom<IReadOnlyList<ChipForge.Gui.Controls.VfdAnnunciator>>(
                buildAnn!.Invoke(scope, [-1, 0, v0, false]));
            Assert.True(modAnns.Single(a => a.Label == "MOD").Active);

            var sawRmState = Activator.CreateInstance(
                vsType,
                [new float[128], "C-4", "Saw", 0.5f, false, true, -1, (byte)0, (byte)0x25, 2, "Saw", false]);
            var anns = Assert.IsAssignableFrom<IReadOnlyList<ChipForge.Gui.Controls.VfdAnnunciator>>(
                buildAnn.Invoke(scope, [-1, 1, sawRmState, false]));
            var rngAnn = anns.Single(a => a.Label == "RNG");
            Assert.False(rngAnn.Active);

            Assert.NotNull(win.CaptureRenderedFrame());
        }
        finally
        {
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task AppProgressService_StaleWorkerPublish_DoesNotReviveAfterSyncDispose()
    {
        var progress = new ChipForge.Gui.Services.AppProgressService();
        var activity = progress.Begin("initial", isIndeterminate: false, animateScope: true);
        Assert.True(progress.IsActive);

        // Worker thread queues Apply(active=true) asynchronously onto Dispatcher.UIThread without draining it yet.
        await System.Threading.Tasks.Task.Run(() => activity.Report(status: "stale worker", percent: 55.0));

        // UI thread completes synchronously while queued worker callback is still pending.
        activity.Dispose();
        Assert.False(progress.IsActive);

        // Draining the queued stale callback must NOT revive IsActive or StatusText.
        Dispatcher.UIThread.RunJobs();
        Assert.False(progress.IsActive);
        Assert.False(progress.HasScopeActivity);
        Assert.Equal("", progress.StatusText);
        Assert.Equal(0.0, progress.Progress);
    }

    [AvaloniaFact]
    public async Task SynthViewModel_IsBusyAndIsMixOptimizing_NotifyCanUseLoadedInstrumentsOnly()
    {
        using var _ = new SettingsBackupScope();
        string tempMidi = Path.Combine(Path.GetTempPath(), $"chipforge_mixopt_{Guid.NewGuid():N}.mid");
        File.WriteAllBytes(tempMidi,
        [
            0x4D, 0x54, 0x68, 0x64, 0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x01, 0x01, 0xE0,
            0x4D, 0x54, 0x72, 0x6B, 0x00, 0x00, 0x00, 0x10,
            0x00, 0xC0, 0x00,
            0x00, 0x90, 0x3C, 0x64,
            0x60, 0x80, 0x3C, 0x40,
            0x00, 0xFF, 0x2F, 0x00,
        ]);
        var win = new MainWindow { Width = 1024, Height = 680 };
        try
        {
            win.Show();
            win.ViewModel.Session.SoundFontPath = "";
            win.ViewModel.Session.SetMidiInput(tempMidi);
            Dispatcher.UIThread.RunJobs();
            await win.ViewModel.Preview.WaitForPrewarmAsync();
            for (int i = 0; i < 200 && (win.ViewModel.Preview.IsRendering || win.ViewModel.Preview.IsPrewarming); i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(25);
            }
            Dispatcher.UIThread.RunJobs();
            Assert.False(win.ViewModel.Preview.IsRendering || win.ViewModel.Preview.IsPrewarming);
            win.ViewModel.ActiveWorkspace = Workspace.Synth;
            Dispatcher.UIThread.RunJobs();

            var synth = win.ViewModel.Synth;
            var changedProps = new List<string>();
            synth.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is not null) changedProps.Add(e.PropertyName);
            };

            synth.IsBusy = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(nameof(SynthViewModel.CanUseLoadedInstrumentsOnly), changedProps);
            Assert.False(synth.CanUseLoadedInstrumentsOnly);

            changedProps.Clear();
            synth.IsBusy = false;
            synth.IsMixOptimizing = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(nameof(SynthViewModel.CanUseLoadedInstrumentsOnly), changedProps);
            Assert.False(synth.CanUseLoadedInstrumentsOnly);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Synth.IsBusy = false;
            win.ViewModel.Synth.IsMixOptimizing = false;
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
            try { if (File.Exists(tempMidi)) File.Delete(tempMidi); } catch { }
        }
    }

    [AvaloniaFact]
    public void VoiceScopeStrip_InaudibleModulatorNoteAndBridgeAnchors_RenderCorrectly()
    {
        var scope = new ChipForge.Gui.Controls.VoiceScopeStrip
        {
            StageMode = true,
            VfdMode = true,
            Width = 920,
            Height = 560,
        };
        var win = new Window { Width = 920, Height = 560, Content = scope };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var timeline = new PreviewNoteEvent[]
            {
                new(0.0, 1.0, 0, 87, 0x10, 0, SidInstId: 68, SidInstName: "RingMod Silent", IsInaudibleModulator: true),
                new(0.0, 1.0, 1, 68, 0x15, 0, SidInstId: 72, SidInstName: "SF String Ensemble 1 RM"),
            };
            scope.Update(0.25, 3, 1, timeline, isSidMode: true, mutedVoices: null);
            scope.InvalidateVisual();
            Dispatcher.UIThread.RunJobs();

            var statesField = typeof(ChipForge.Gui.Controls.VoiceScopeStrip).GetField(
                "_voiceStates",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var states = statesField!.GetValue(scope) as Array;
            Assert.NotNull(states);
            var v0 = states!.GetValue(0)!;
            var vsType = v0.GetType();
            Assert.False((bool)vsType.GetProperty("ModulatorIsAudible")!.GetValue(v0)!);
            Assert.False((bool)vsType.GetProperty("Sounding")!.GetValue(v0)!);
            Assert.Equal(1, (int)vsType.GetProperty("ModTargetVoice")!.GetValue(v0)!);
            Assert.Equal(68, (int)vsType.GetProperty("InstId")!.GetValue(v0)!);
            Assert.Equal("RingMod Silent", (string)vsType.GetProperty("InstName")!.GetValue(v0)!);
            Assert.NotEqual("---", (string)vsType.GetProperty("Note")!.GetValue(v0)!);
            Assert.Equal(1, scope.ActiveVoiceCount);

            // Inaudible modulator preserves its own pitch & waveform instead of overwriting with carrier pitch
            var v0Samples = (float[]?)vsType.GetProperty("Samples")!.GetValue(v0);
            Assert.NotNull(v0Samples);
            var expectedCarrierPitchSamples = new float[v0Samples!.Length];
            double carrierCycles = Math.Clamp(1 + (68 - 36) * 7.0 / 48.0, 1, 8);
            ChipForge.Gui.Controls.VoiceScopeStrip.Synthesize(expectedCarrierPitchSamples, 0x10, carrierCycles, 0.72, unchecked((uint)(0.25 * 30) * 2654435761u));
            Assert.NotEqual(expectedCarrierPitchSamples, v0Samples);

            var buildAnn = typeof(ChipForge.Gui.Controls.VoiceScopeStrip).GetMethod(
                "BuildVoiceVfdAnnunciators",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var modAnns = Assert.IsAssignableFrom<IReadOnlyList<ChipForge.Gui.Controls.VfdAnnunciator>>(
                buildAnn!.Invoke(scope, [-1, 0, v0, false]));
            Assert.True(modAnns.Single(a => a.Label == "MOD").Active);
            Assert.True(modAnns.Single(a => a.Label == "TRI").Active);
            Assert.False(modAnns.Single(a => a.Label == "RNG").Active);
            Assert.False(modAnns.Single(a => a.Label == "SYN").Active);

            var (modX, synX, rngX) = ChipForge.Gui.Controls.VfdPrimitives.GetHeaderBridgeAnchors(
                1f, 1f, 440f, 20f, modAnns);
            Assert.False(float.IsNaN(modX));
            Assert.False(float.IsNaN(synX));
            Assert.False(float.IsNaN(rngX));
            Assert.True(synX < rngX && rngX < modX, $"Expected SYN < RNG < MOD, got SYN={synX}, RNG={rngX}, MOD={modX}");

            Assert.NotNull(win.CaptureRenderedFrame());
        }
        finally
        {
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task ApplySongTemplateAndLoadSng_From3SidWithSid3Notes_NeverPromptsSidReductionOrLosesTemplateState()
    {
        using var _ = new SettingsBackupScope();
        string tempDir = Path.Combine(Path.GetTempPath(), $"cf_p47_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            int confirmCalls = 0;
            vm.ConfirmReduceSidCountAsync = (_, _) =>
            {
                confirmCalls++;
                return Task.FromResult(false);
            };

            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.ApplySongTemplateAsync("orchestral_3sid");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, confirmCalls);
            Assert.Equal(3, vm.Session.NumSids);
            Assert.NotNull(vm.Tracker.Snapshot);
            Assert.Equal(9, vm.Tracker.Snapshot!.TotalVoices);

            byte sid3Note = (byte)(Gt2Constants.NoteMin + 48);
            vm.Tracker.IsEditMode = true;
            vm.Tracker.SelectCell(row: 0, channel: 6, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote(sid3Note, applyCurrentInst: true);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(sid3Note, vm.Tracker.Snapshot!.ChannelRows[6][0].Note);

            await vm.Tracker.ApplySongTemplateAsync("c64_game");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, confirmCalls);
            Assert.Equal(0, vm.Session.NumSidsIndex);
            Assert.Equal(1, vm.Session.NumSids);
            Assert.Equal("6138", vm.Session.MaxRamBytesText);
            Assert.NotNull(vm.Session.StandaloneSong);
            Assert.Equal(125.0, vm.Session.StandaloneSong!.Bpm);
            Assert.Equal(4, vm.Session.StandaloneSong.TsNum);
            Assert.Equal(3, vm.Session.StandaloneSong.Arrangement!.ChannelOrders.Count);
            Assert.Equal(3, vm.Session.Subtunes[0].StandaloneSong!.Arrangement!.ChannelOrders.Count);
            Assert.NotNull(vm.Tracker.Snapshot);
            Assert.Equal(3, vm.Tracker.Snapshot!.TotalVoices);

            await vm.Tracker.ApplySongTemplateAsync("orchestral_3sid");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, vm.Session.NumSids);
            vm.Tracker.SelectCell(row: 0, channel: 6, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote(sid3Note, applyCurrentInst: true);
            Dispatcher.UIThread.RunJobs();

            var tbl = SidTables.BuildTablesAndInstruments(new List<List<int>>(), "8580", 1);
            var pat = new List<TrackerRow>
            {
                new() { Note = (byte)(Gt2Constants.NoteMin + 36), Inst = 1, Cmd = 0, Data = 0 },
                new() { Note = Gt2Constants.NoteKeyOff, Inst = 0, Cmd = 0, Data = 0 },
            };
            var (prunedInsts, prunedPats, prunedTbl) = TablePruner.PruneUnusedInstrumentsAndTables(
                tbl.Instruments, new List<List<TrackerRow>> { pat }, tbl.Tables, 1);
            byte[] sng1 = DualSid.SerializeSng(
                "OneSidTest", "Tester", "CC0",
                prunedInsts, prunedPats,
                [[0, 0xFF, 0], [0, 0xFF, 0], [0, 0xFF, 0]],
                prunedTbl, numSids: 1);
            string sngPath = Path.Combine(tempDir, "one_sid.sng");
            File.WriteAllBytes(sngPath, sng1);

            await vm.Tracker.ImportSngFileAsync(sngPath);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, confirmCalls);
            Assert.Equal(0, vm.Session.NumSidsIndex);
            Assert.Equal(1, vm.Session.NumSids);
            Assert.Equal(sngPath, vm.Session.StandaloneSong?.ImportedSngPath);
            Assert.Equal(3, vm.Session.StandaloneSong!.Arrangement!.ChannelOrders.Count);
            Assert.NotNull(vm.Tracker.Snapshot);
            Assert.Equal(3, vm.Tracker.Snapshot!.TotalVoices);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void VfdTelemetryBar_UsesFixed32CharMetadataTubesAndMarqueeAt1024And1440()
    {
        static byte[] RenderBar(float width, int height, string title, double scrollTimeSec)
        {
            using var surf = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo((int)width, height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul));
            Assert.NotNull(surf);
            surf!.Canvas.Clear(SkiaSharp.SKColors.Black);
            ChipForge.Gui.Controls.VfdTelemetryBarControl.DrawTelemetryBar(
                surf.Canvas, new SkiaSharp.SKRect(0, 0, width, height),
                "T001 $000", 1, "PAL 1X", "3/3", true, "-6.0DB", 0.5f, false, 60,
                "120 BPM", false, true, "12.0/32.0K", 0, "40/312 13%", 0, null,
                title, "Max Mustermann", "2026 Studio", 0, scrollTimeSec);
            using var img = surf.Snapshot();
            using var bmp = SkiaSharp.SKBitmap.FromImage(img);
            return bmp.Bytes;
        }

        string long40 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcd";
        string exact32 = new string('A', 32);

        foreach (float width in new[] { 1024f, 1440f })
        {
            int h = ChipForge.Gui.Controls.VfdTelemetryBarControl.ComputeTelemetryLayout(
                width, "T001 $000", "PAL 1X", "3/3", "-6.0DB", true,
                "12.0/32.0K", "40/312 13%",
                "01-Intro", "Max Mustermann", "2026 Studio",
                out _, out int headerMode);
            Assert.Equal(2, headerMode);
            Assert.Equal(52, h);

            using var blankSurf = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo((int)width, h, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul));
            Assert.NotNull(blankSurf);
            blankSurf!.Canvas.Clear(SkiaSharp.SKColors.Black);
            using var blankImg = blankSurf.Snapshot();
            using var blankBmp = SkiaSharp.SKBitmap.FromImage(blankImg);
            byte[] pxIntro = RenderBar(width, h, "01-Intro", 0.0);
            Assert.NotEqual(blankBmp.Bytes, pxIntro);

            byte[] pxExact0 = RenderBar(width, h, exact32, 0.0);
            byte[] pxExact3 = RenderBar(width, h, exact32, 3.0);
            Assert.Equal(pxExact0, pxExact3);

            byte[] pxScroll0 = RenderBar(width, h, long40, 0.0);
            byte[] pxScroll3 = RenderBar(width, h, long40, 3.0);
            Assert.NotEqual(pxScroll0, pxScroll3);
        }

        // Short/exact-fit strings stay static; >32 char strings marquee-scroll with pauses at start/end
        Assert.Equal("01-Intro", ChipForge.Gui.Controls.VfdTelemetryBarControl.SliceMarqueeText("01-Intro", 32, 5.0));
        Assert.Equal(exact32, ChipForge.Gui.Controls.VfdTelemetryBarControl.SliceMarqueeText(exact32, 32, 3.0));

        Assert.Equal(long40[..32], ChipForge.Gui.Controls.VfdTelemetryBarControl.SliceMarqueeText(long40, 32, 0.5));
        int endOffset = ChipForge.Gui.Controls.VfdTelemetryBarControl.ComputeMarqueeOffset(long40.Length, 32, 1.6 + 7 * 0.22 + 0.2);
        Assert.Equal(long40.Length - 32, endOffset);
        Assert.Equal(long40[^32..], ChipForge.Gui.Controls.VfdTelemetryBarControl.SliceMarqueeText(long40, 32, 1.6 + 7 * 0.22 + 0.2));
    }

    [AvaloniaFact]
    public async Task StatusBar_ShowsRenderingPreviewWhenBusy_AndTransportUpdatesDurationFromMeta()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            var statusBar = win.GetVisualDescendants().OfType<StatusBar>().Single();
            var statusLabel = statusBar.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "StatusLabel");

            Assert.Equal(Loc.Instance["StatusReady"], statusLabel.Text);

            vm.Preview.IsPrewarming = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Loc.Instance["StatusRenderingPreview"], statusLabel.Text);

            vm.Preview.IsPrewarming = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Loc.Instance["StatusReady"], statusLabel.Text);

            // Render a standalone song to populate LastTimelineMeta/LastPreviewTimeline, then Stop() (TotalFrames == 0)
            // and verify Transport duration stays populated via metadata instead of reverting to 00:00.00.
            vm.Session.StartNewStandaloneSong(bpm: 120.0, bars: 4, tsNum: 4, tsDen: 4, rowsPerBeat: 4);
            bool rendered = await vm.Preview.RenderAndLoadAsync(0.0, autoPlay: false);
            Assert.True(rendered);
            vm.Preview.Stop();
            vm.Preview.NotifySidInstrumentsRefreshed();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Preview.DurationSec > 0.0);
            Assert.NotEqual("00:00.00", vm.Preview.DurationText);

            var pollMethod = typeof(ChipForge.Gui.Services.PreviewController).GetMethod(
                "Poll",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(pollMethod);
            pollMethod!.Invoke(vm.Preview, null);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Preview.DurationSec > 0.0);
            Assert.NotEqual("00:00.00", vm.Preview.DurationText);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Lifecycle_HeaderBarAndMainWindow_UnsubscribeLocForgeAndProgressOnClose()
    {
        using var _ = new SettingsBackupScope();
        static Delegate[] GetEventTargets(object target, string fieldName)
        {
            System.Reflection.FieldInfo? field = null;
            for (var t = target.GetType(); t is not null; t = t.BaseType)
            {
                field = t.GetField(
                    fieldName,
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);
                if (field is not null)
                    break;
            }
            Assert.NotNull(field);
            return (field.GetValue(target) as MulticastDelegate)?.GetInvocationList() ?? [];
        }

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            var headerBar = win.GetVisualDescendants().OfType<HeaderBar>().Single();

            int countBeforeRebind = GetEventTargets(Loc.Instance, "PropertyChanged").Length;
            for (int i = 0; i < 4; i++)
            {
                headerBar.DataContext = null;
                headerBar.DataContext = vm;
            }
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(countBeforeRebind, GetEventTargets(Loc.Instance, "PropertyChanged").Length);

            Assert.Contains(win, GetEventTargets(vm.Forge, "PropertyChanged").Select(d => d.Target));
            Assert.Contains(win, GetEventTargets(vm.Forge, "OpenWindowRequested").Select(d => d.Target));
            Assert.Contains(win, GetEventTargets(vm.Progress, "PropertyChanged").Select(d => d.Target));
            Assert.Contains(win, GetEventTargets(vm.Preview, "PropertyChanged").Select(d => d.Target));

            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();

            object[] leakedTargets =
            [
                win,
                headerBar,
                vm,
                vm.Conversion,
                vm.Tracks,
                vm.Arrangement,
                vm.Forge,
                vm.SidFont,
                vm.Synth,
                vm.Tracker,
                vm.Session,
            ];
            var remainingLocTargets = GetEventTargets(Loc.Instance, "PropertyChanged")
                .Select(d => d.Target)
                .Where(t => t is not null)
                .ToArray();
            foreach (object obj in leakedTargets)
                Assert.DoesNotContain(obj, remainingLocTargets);

            Assert.DoesNotContain(win, GetEventTargets(vm.Forge, "PropertyChanged").Select(d => d.Target));
            Assert.DoesNotContain(win, GetEventTargets(vm.Forge, "OpenWindowRequested").Select(d => d.Target));
            Assert.DoesNotContain(win, GetEventTargets(vm.Progress, "PropertyChanged").Select(d => d.Target));
            Assert.DoesNotContain(win, GetEventTargets(vm.Preview, "PropertyChanged").Select(d => d.Target));
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            if (win.IsVisible)
            {
                win.ViewModel.Session.ClearDirty();
                win.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
    }

    [AvaloniaFact]
    public void TaskExtensions_RunSafe_CatchesAsyncExceptionsAndLogsError()
    {
        using var _ = new SettingsBackupScope();
        var vm = new MainViewModel();
        try
        {
            vm.RunSafe(_ => Task.FromException(new InvalidOperationException("boom")), "TestOp", showToast: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Contains(vm.Log.Visible, line => line.Text.Contains("[TestOp] ERROR: boom", StringComparison.Ordinal));
            Assert.True(vm.IsToastVisible);
        }
        finally
        {
            vm.Shutdown();
        }
    }
}
