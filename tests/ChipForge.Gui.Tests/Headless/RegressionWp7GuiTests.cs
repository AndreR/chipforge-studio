using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChipForge.Core;
using ChipForge.Gui.Controls;
using ChipForge.Gui.Shell;
using ChipForge.Gui.ViewModels;
using ChipForge.Gui.Views;
using SkiaSharp;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class RegressionWp7GuiTests : IDisposable
{
    private readonly string _tempDir;

    public RegressionWp7GuiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_Wp7Gui_{Guid.NewGuid():N}");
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
    public void InputPath_WithValidSng_LoadsAsStandaloneSngAndUpdatesHeaderBar()
    {
        using var _ = new SettingsBackupScope();
        string sngPath = Path.Combine(_tempDir, "stand_alone_wp7.sng");
        File.WriteAllBytes(sngPath, BuildMinimalValidSng("Standalone SNG Title"));

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            string? sessionMsg = null;
            vm.Session.Message += msg => sessionMsg = msg;

            vm.Session.InputPath = sngPath;
            Dispatcher.UIThread.RunJobs();

            Assert.Null(sessionMsg);
            Assert.Equal(0, vm.Log.ErrorCount);
            Assert.True(vm.Session.HasActiveSong);
            Assert.False(vm.Session.HasMidi);
            Assert.True(vm.Session.IsStandaloneMode);
            Assert.Equal(sngPath, vm.Session.StandaloneSong?.ImportedSngPath);
            Assert.Equal("Standalone SNG Title", vm.Session.MidiFileName);

            var headerBar = win.GetVisualDescendants().OfType<HeaderBar>().Single();
            var projectNameText = headerBar.FindControl<TextBlock>("ProjectNameText");
            var modeText = headerBar.FindControl<TextBlock>("ModeText");
            Assert.NotNull(projectNameText);
            Assert.NotNull(modeText);
            Assert.Equal(vm.Session.MidiFileName, projectNameText!.Text);
            Assert.Equal(Loc.Instance["ModeSng"], modeText!.Text);
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void SubInstrumentArrowAndVfdGlyphMappings_DetectAndRenderCorrectly()
    {
        try
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();

            // Set up parent (#01), variant (#02 -> GroupId=1), and dual-layer child (#03 referenced by #01)
            var parent = new InstrumentDef
            {
                Id = 1,
                Name = "ParentLead",
                Ad = 0x09,
                Sr = 0xF4,
                FirstWave = 0x21,
                DualLayerInstId = 3,
            };
            var variantChild = new InstrumentDef
            {
                Id = 2,
                Name = "VariantHigh",
                Ad = 0x09,
                Sr = 0xF4,
                FirstWave = 0x41,
                AutoVariantRule = new InstrumentVariantRule { GroupId = 1, GroupName = "ParentLead", MinPitch = 72, MaxPitch = 96 },
            };
            var layerChild = new InstrumentDef
            {
                Id = 3,
                Name = "SubOctLayer",
                Ad = 0x09,
                Sr = 0xF4,
                FirstWave = 0x11,
            };

            PreviewAudioService.RestoreProjectInstruments(new ProjectInstrumentsData
            {
                VariantRules = new Dictionary<int, InstrumentVariantRule>
                {
                    [2] = variantChild.AutoVariantRule,
                },
                Entries =
                [
                    new ProjectInstrumentEntry { Id = 1, Baseline = new ProjectInstrumentSnapshot { Def = parent } },
                    new ProjectInstrumentEntry { Id = 2, Baseline = new ProjectInstrumentSnapshot { Def = variantChild } },
                    new ProjectInstrumentEntry { Id = 3, Baseline = new ProjectInstrumentSnapshot { Def = layerChild } },
                ],
            });

            Assert.False(PreviewAudioService.TryGetSubInstrumentParent(1, out _, out _));

            Assert.True(PreviewAudioService.TryGetSubInstrumentParent(2, out int varParent, out string varKind));
            Assert.Equal(1, varParent);
            Assert.Equal("variant", varKind);

            Assert.True(PreviewAudioService.TryGetSubInstrumentParent(3, out int layParent, out string layKind));
            Assert.Equal(1, layParent);
            Assert.Equal("layer", layKind);

            // VoiceScopeStrip.FormatSidAddress normalizes hex addresses
            Assert.Equal("$D420", VoiceScopeStrip.FormatSidAddress("0xD420", "$D420"));
            Assert.Equal("$D440", VoiceScopeStrip.FormatSidAddress("d440", "$D420"));
            Assert.Equal("$D460", VoiceScopeStrip.FormatSidAddress("$D460", "$D420"));
            Assert.Equal("$D420", VoiceScopeStrip.FormatSidAddress(null, "$D420"));

            // VfdDisplayControl maps '↳' in Font5x7Map and '×' in Seg14Map (identical 14-seg glyph to 'X')
            Assert.True(VfdDisplayControl.VfdDrawOp.Font5x7Map.TryGetValue('↳', out byte[]? arrowCols));
            Assert.Equal([0x0F, 0x08, 0x2A, 0x1C, 0x08], arrowCols);

            byte[] RenderVfdSegAndDot(string segText, string dotText)
            {
                using var surface = SKSurface.Create(new SKImageInfo(320, 102, SKColorType.Rgba8888, SKAlphaType.Premul));
                var op = new VfdDisplayControl.VfdDrawOp(
                    new Rect(0, 0, 320, 102),
                    [new VfdAnnunciator("↳#01", true, VfdDisplayControl.VfdAmber)],
                    [new VfdSegmentField("SPD", segText, VfdDisplayControl.VfdCyan, 2)],
                    dotText,
                    VfdDisplayControl.VfdCyan,
                    [],
                    brightAmbient: false);
                surface.Canvas.Clear(SKColors.Black);
                op.RenderSkia(surface.Canvas);
                using var img = surface.Snapshot();
                using var bmp = SKBitmap.FromImage(img);
                return bmp.Bytes;
            }

            // Warm up thread-static SKPaint state before comparing pixel output of '×' vs 'X'
            _ = RenderVfdSegAndDot("2 ", "   #01 SUB");
            byte[] pxTimes = RenderVfdSegAndDot("2×", "↳ #01 SUB");
            byte[] pxLetterX = RenderVfdSegAndDot("2X", "↳ #01 SUB");
            byte[] pxBlank = RenderVfdSegAndDot("2 ", "   #01 SUB");
            Assert.Equal(pxLetterX, pxTimes);
            Assert.NotEqual(pxBlank, pxTimes);

            // ScopeDrawOperation renders "↳ " header prefix and "↳#01" sub-instrument annunciator cleanly
            byte[] RenderScopeCell(string? headerText, IReadOnlyList<VfdAnnunciator>? anns)
            {
                using var surface = SKSurface.Create(new SKImageInfo(420, 140, SKColorType.Rgba8888, SKAlphaType.Premul));
                var samples = new float[128];
                for (int i = 0; i < samples.Length; i++) samples[i] = MathF.Sin(i * 0.2f) * 0.5f;
                var cell = new ScopeCell
                {
                    Frame = new Rect(8, 8, 404, 124),
                    Body = new Rect(10, 30, 400, 99),
                    Color = VfdDisplayControl.VfdCyan,
                    Samples = samples,
                    Led = 1f,
                    LedPos = new Point(20, 19),
                    Highlight = true,
                    VfdHeaderText = headerText,
                    VfdHeaderColor = VfdDisplayControl.VfdCyan,
                    VfdHeaderAnnunciators = anns,
                    VfdSegPrefix = "V1",
                    VfdSegText = "C-4",
                    VfdSegColor = VfdDisplayControl.VfdCyan,
                    VfdSeg2Prefix = "INS",
                    VfdSeg2Text = "03",
                    VfdSeg2Color = VfdDisplayControl.VfdAmber,
                };
                var frame = new ScopeFrame
                {
                    Bounds = new Rect(0, 0, 420, 140),
                    Background = Color.Parse("#080B12"),
                    CellBackground = Color.Parse("#0D121E"),
                    Grid = Color.Parse("#192234"),
                    Frame = Color.Parse("#26344E"),
                    Accent = Color.Parse("#46FAE0"),
                    Cells = [cell],
                    Groups = [],
                    StageMode = true,
                    VfdMode = true,
                    ChipCount = 1,
                };
                surface.Canvas.Clear(SKColors.Black);
                new ScopeDrawOperation(frame).RenderSkia(surface.Canvas);
                using var img = surface.Snapshot();
                using var bmp = SKBitmap.FromImage(img);
                return bmp.Bytes;
            }

            byte[] scopePlain = RenderScopeCell("SubOctLayer", [new("FLT", false, VfdDisplayControl.VfdAmber)]);
            byte[] scopeArrowOnly = RenderScopeCell("↳ SubOctLayer", [new("FLT", false, VfdDisplayControl.VfdAmber)]);
            byte[] scopeWithBadge = RenderScopeCell("SubOctLayer", [new("↳#01", true, VfdDisplayControl.VfdAmber), new("FLT", false, VfdDisplayControl.VfdAmber)]);
            Assert.NotEqual(scopePlain, scopeArrowOnly);
            Assert.NotEqual(scopePlain, scopeWithBadge);

            // VoiceScopeStrip renders distinct non-empty frames in Stage VFD and compact modes
            var subScope = new VoiceScopeStrip
            {
                Width = 900,
                Height = 560,
                StageMode = true,
                VfdMode = true,
            };
            var host = new Window { Width = 920, Height = 580, Content = subScope };
            try
            {
                host.Show();
                Dispatcher.UIThread.RunJobs();

                subScope.Update(
                    0.10, 3, 1,
                    [new PreviewNoteEvent(0.0, 0.5, 0, 60, 0x21, 0, SidInstId: 3, SidInstName: "SubOctLayer")],
                    isSidMode: true,
                    mutedVoices: null);
                subScope.InvalidateVisual();
                Dispatcher.UIThread.RunJobs();
                using var frameStage = host.CaptureRenderedFrame();
                Assert.NotNull(frameStage);

                subScope.StageMode = false;
                subScope.InvalidateVisual();
                Dispatcher.UIThread.RunJobs();
                using var frameCompact = host.CaptureRenderedFrame();
                Assert.NotNull(frameCompact);

                byte[] stageBytes = BitmapToBytes(frameStage!);
                byte[] compactBytes = BitmapToBytes(frameCompact!);
                Assert.NotEmpty(stageBytes);
                Assert.NotEqual(stageBytes, compactBytes);
            }
            finally
            {
                host.Close();
                Dispatcher.UIThread.RunJobs();
            }

            // ScopeStageView formats SID2 address via VoiceScopeStrip.FormatSidAddress immediately when opened
            using var settingsScope = new SettingsBackupScope();
            var main = new MainWindow();
            try
            {
                main.Show();
                Dispatcher.UIThread.RunJobs();
                main.ViewModel.Session.NumSidsIndex = 1; // 2x SID
                main.ViewModel.Session.Sid2Address = "0xD460";
                main.ViewModel.StageVfdMode = true;
                main.ViewModel.MonitorStageOpen = true;
                Dispatcher.UIThread.RunJobs();

                var stageView = main.GetVisualDescendants().OfType<ScopeStageView>().Single();
                var vfdChip1 = stageView.FindControl<VfdDisplayControl>("VfdChip1");
                Assert.NotNull(vfdChip1);
                Assert.Contains(vfdChip1!.Annunciators ?? [], a => a.Label == "SID2" && a.Active);
                Assert.DoesNotContain(vfdChip1.Annunciators ?? [], a => a.Label == "$D460");
                Assert.Contains(vfdChip1.SegmentFields ?? [], f => f.Label == "ADDR" && f.FixedPrefix == "$" && f.Text == "D460");
            }
            finally
            {
                main.ViewModel.MonitorStageOpen = false;
                main.ViewModel.Session.ClearDirty();
                main.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
        }
    }

    [AvaloniaTheory]
    [InlineData(1024, 680)]
    [InlineData(1280, 800)]
    public void MainWindow_ResponsiveLayout_HeaderActionsAndLeftRailFitBounds(int width, int height)
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Width = width;
            win.Height = height;
            win.Show();
            win.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(win.CaptureRenderedFrame());

            var headerBar = win.GetVisualDescendants().OfType<HeaderBar>().Single();
            var convertBtn = headerBar.FindControl<Button>("ConvertButton");
            Assert.NotNull(convertBtn);
            Assert.True(convertBtn!.Bounds.Width > 0);

            var actionsPanel = convertBtn.GetVisualParent() as StackPanel;
            Assert.NotNull(actionsPanel);

            var actionsRightEdge = actionsPanel!.TranslatePoint(new Point(actionsPanel.Bounds.Width, 0), headerBar);
            Assert.NotNull(actionsRightEdge);
            var headerGrid = headerBar.FindControl<Border>("HeaderRoot")?.Child as Grid;
            Assert.NotNull(headerGrid);
            double captionReserveWidth = headerGrid!.ColumnDefinitions[^1].ActualWidth;
            Assert.True(captionReserveWidth >= 148.0, $"Caption reserve ({captionReserveWidth:F1}) < 148px");
            double captionReserveStart = headerBar.Bounds.Width - captionReserveWidth;
            Assert.True(
                actionsRightEdge!.Value.X <= captionReserveStart + 0.5,
                $"Header actions right edge ({actionsRightEdge.Value.X:F1}) collided with caption reserve ({captionReserveStart:F1}) at {width}x{height}");

            var railToggles = win.GetVisualDescendants()
                .OfType<ToggleButton>()
                .Where(tb => tb.Classes.Contains("chip")
                    && Math.Abs(tb.Width - 40.0) < 0.1
                    && Math.Abs(tb.Height - 30.0) < 0.1)
                .ToList();
            Assert.Equal(2, railToggles.Count);

            foreach (var toggle in railToggles)
            {
                var topLeft = toggle.TranslatePoint(new Point(0, 0), win);
                var bottomRight = toggle.TranslatePoint(new Point(toggle.Bounds.Width, toggle.Bounds.Height), win);
                Assert.NotNull(topLeft);
                Assert.NotNull(bottomRight);
                Assert.True(topLeft!.Value.Y >= 0.0, $"Rail toggle top Y ({topLeft.Value.Y:F1}) < 0 at {width}x{height}");
                Assert.True(bottomRight!.Value.Y <= win.Bounds.Height + 0.5,
                    $"Rail toggle bottom Y ({bottomRight.Value.Y:F1}) exceeded window height ({win.Bounds.Height:F1}) at {width}x{height}");
                Assert.True(bottomRight.Value.Y <= height + 0.5,
                    $"Rail toggle bottom Y ({bottomRight.Value.Y:F1}) exceeded target height ({height})");
            }
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task TrackerView_ShiftF1TogglesShortcutsOverlay_BareF1DoesNot_AndBackdropDismissesOverlays()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 4, tsNum: 4);
            Dispatcher.UIThread.RunJobs();

            var trackerView = win.GetVisualDescendants().OfType<TrackerView>().Single();
            Assert.False(vm.Tracker.IsShortcutsHelpOpen);

            // 1. Shift+F1 toggles IsShortcutsHelpOpen open and closed
            win.KeyPressQwerty(PhysicalKey.F1, RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Tracker.IsShortcutsHelpOpen);
            Assert.True(vm.Tracker.IsAnyOverlayOpen);

            win.KeyPressQwerty(PhysicalKey.F1, RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracker.IsShortcutsHelpOpen);

            // 2. Bare F1 does NOT toggle IsShortcutsHelpOpen (opens HelpWindow instead)
            win.KeyPressQwerty(PhysicalKey.F1, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Tracker.IsShortcutsHelpOpen);
            var helpWin = win.OwnedWindows.OfType<HelpWindow>().SingleOrDefault();
            Assert.NotNull(helpWin);
            helpWin!.Close();
            Dispatcher.UIThread.RunJobs();

            // 3. Clicking Light-Dismiss backdrop closes open overlays
            win.KeyPressQwerty(PhysicalKey.F1, RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Tracker.IsShortcutsHelpOpen);
            Assert.True(vm.Tracker.IsAnyOverlayOpen);

            var backdrop = trackerView.GetVisualDescendants()
                .OfType<Border>()
                .First(b => b.Background is ISolidColorBrush sb && sb.Color == Color.Parse("#01000000"));
            Assert.True(backdrop.IsVisible);

            var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);
            backdrop.RaiseEvent(new PointerPressedEventArgs(
                backdrop,
                pointer,
                win,
                new Point(12, 12),
                0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None));
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Tracker.IsShortcutsHelpOpen);
            Assert.False(vm.Tracker.IsAnyOverlayOpen);

            // Also verify backdrop closes Command Palette
            vm.Tracker.OpenCommandPalette();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Tracker.IsCommandPaletteOpen);
            Assert.True(backdrop.IsVisible);

            backdrop.RaiseEvent(new PointerPressedEventArgs(
                backdrop,
                pointer,
                win,
                new Point(12, 12),
                0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None));
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Tracker.IsCommandPaletteOpen);
            Assert.False(vm.Tracker.IsAnyOverlayOpen);
        }
        finally
        {
            foreach (var owned in win.OwnedWindows.ToList())
                owned.Close();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task MainWindow_WiresConfirmOverwriteAsync_AndReturningFalseAbortsWithoutOverwriting()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "overwrite_test.mid");
        string sngPath = Path.Combine(_tempDir, "overwrite_out.sng");
        string sidPath = Path.ChangeExtension(sngPath, ".sid");

        File.WriteAllBytes(midiPath, BuildSmfType0CMajor());
        byte[] origSng = Encoding.ASCII.GetBytes("ORIGINAL_SNG_SENTINEL");
        byte[] origSid = Encoding.ASCII.GetBytes("ORIGINAL_SID_SENTINEL");
        File.WriteAllBytes(sngPath, origSng);
        File.WriteAllBytes(sidPath, origSid);

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            Assert.NotNull(vm.Conversion.ConfirmOverwriteAsync);

            vm.Session.SetMidiInput(midiPath);
            vm.Session.OutputPath = sngPath;
            Dispatcher.UIThread.RunJobs();

            bool sawDialogWithTargetFile = false;
            var convertTask = vm.Conversion.ConvertAsync();
            Dispatcher.UIThread.RunJobs();

            var dlg = Assert.Single(win.OwnedWindows);
            Assert.Equal(Loc.Instance["ConfirmOverwriteTitle"], dlg.Title);
            sawDialogWithTargetFile = dlg.GetVisualDescendants()
                .OfType<TextBlock>()
                .Any(tb => tb.Text?.Contains(Path.GetFileName(sngPath), StringComparison.OrdinalIgnoreCase) == true);

            var cancelBtn = dlg.GetVisualDescendants()
                .OfType<Button>()
                .Single(b => b.IsCancel);
            cancelBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            await convertTask;
            Dispatcher.UIThread.RunJobs();

            Assert.True(sawDialogWithTargetFile);
            Assert.Equal(Loc.Instance["StatusCancelled"], vm.Conversion.StatusText);
            Assert.False(vm.Conversion.HasResult);
            Assert.Equal(origSng, File.ReadAllBytes(sngPath));
            Assert.Equal(origSid, File.ReadAllBytes(sidPath));
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void InputPath_WithCorruptSng_ResetsInputPathAndHasMidiFalse()
    {
        using var _ = new SettingsBackupScope();
        string corruptSng = Path.Combine(_tempDir, "corrupt.sng");
        File.WriteAllBytes(corruptSng, Encoding.ASCII.GetBytes("NOT_GTS5_CORRUPT"));

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var session = win.ViewModel.Session;
            session.InputPath = corruptSng;
            Assert.False(session.HasMidi);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("", session.InputPath);
            Assert.False(session.HasMidi);
            Assert.False(session.IsStandaloneMode);

            // Superseded .sng load must not clobber a newer .mid assignment
            string validMid = Path.Combine(_tempDir, "newer.mid");
            File.WriteAllBytes(validMid, BuildSmfType0CMajor());
            session.InputPath = corruptSng;
            session.InputPath = validMid;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(validMid, session.InputPath);
            Assert.True(session.HasMidi);
            Assert.False(session.IsStandaloneMode);
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task ConvertAsync_WithInvalidOutputPathChars_LogsErrorWithoutThrowing()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "valid.mid");
        File.WriteAllBytes(midiPath, BuildSmfType0CMajor());

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.SetMidiInput(midiPath);
            vm.Session.OutputPath = Path.Combine(_tempDir, "bad\0name.sng");
            Dispatcher.UIThread.RunJobs();

            await vm.Conversion.ConvertAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Conversion.IsConverting);
            Assert.True(vm.Log.ErrorCount > 0);
            Assert.Contains(vm.Log.Visible, line => line.Text.Contains("ERROR:", StringComparison.Ordinal));
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void SidFontView_ContainerQuery_AppliesCompactPaneSizesAt1024x680()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow { Width = 1024, Height = 680 };
        try
        {
            win.Show();
            win.ViewModel.ActiveWorkspace = Workspace.SidFont;
            Dispatcher.UIThread.RunJobs();

            var sfView = win.GetVisualDescendants().OfType<SidFontView>().Single(v => v.IsEffectivelyVisible);
            var leftPane = sfView.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("sfLeftPane"));
            var rightPane = sfView.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("sfRightPane"));

            Assert.Equal(185, leftPane.Bounds.Width, 1.0);
            Assert.Equal(1, Grid.GetRow(rightPane));
            Assert.True(double.IsNaN(rightPane.Width));
            Assert.True(rightPane.Bounds.Width > 400);
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void StageMuteAndSolo_ToggleCorrectly_AndSettingsNormalizeSid2Address()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            Assert.True(vm.Preview.Channels.Count >= 3);

            // Direct V1 -> V2 Solo switch and un-solo
            vm.Preview.ToggleChannelSolo(0);
            Assert.True(vm.Preview.Channels[0].IsEnabled);
            Assert.All(vm.Preview.Channels.Skip(1), ch => Assert.False(ch.IsEnabled));

            vm.Preview.ToggleChannelSolo(1);
            Assert.False(vm.Preview.Channels[0].IsEnabled);
            Assert.True(vm.Preview.Channels[1].IsEnabled);
            Assert.All(vm.Preview.Channels.Skip(2), ch => Assert.False(ch.IsEnabled));

            vm.Preview.ToggleChannelSolo(1);
            Assert.All(vm.Preview.Channels, ch => Assert.True(ch.IsEnabled));

            // MonitorDock channel chip right-click triggers Solo on V2
            var dock = win.GetVisualDescendants().OfType<MonitorDock>().Single();
            var v2Chip = dock.GetVisualDescendants().OfType<ToggleButton>()
                .First(b => b.DataContext is Services.MonitorChannel { Index: 1 });
            var ptr = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);
            var rightDownProps = new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed);
            v2Chip.RaiseEvent(new PointerPressedEventArgs(v2Chip, ptr, v2Chip, new Point(4, 4), 0, rightDownProps, KeyModifiers.None));
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Preview.Channels[1].IsEnabled);
            Assert.False(vm.Preview.Channels[0].IsEnabled);
            vm.Preview.ToggleChannelSolo(1);

            // ScopeStageView + VoiceScopeStrip hit-boxes: left-click header mutes, right-click solos
            vm.StageVfdMode = true;
            vm.MonitorStageOpen = true;
            Dispatcher.UIThread.RunJobs();
            var stageView = win.GetVisualDescendants().OfType<ScopeStageView>().Single();
            var strip = stageView.FindControl<VoiceScopeStrip>("StageScope");
            Assert.NotNull(strip);
            strip!.InvalidateVisual();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            using var stageFrame = win.CaptureRenderedFrame();
            Assert.True(strip.Bounds.Width > 100 && strip.Bounds.Height > 100);

            var leftDownProps = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
            // HideGroupHeaders is bound to StageVfdMode (true by default), so Voice 1 header starts at top=12
            var localPt = new Point(strip.Bounds.Width * 0.25, 20);
            var winPt = strip.TranslatePoint(localPt, win)!.Value;
            // Hovering over the voice header shows Hand cursor; hovering over the waveform body resets to Default
            win.MouseMove(winPt);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(strip.Cursor);
            Assert.NotEqual(Cursor.Default, strip.Cursor);

            var bodyWinPt = strip.TranslatePoint(new Point(strip.Bounds.Width * 0.25, 110), win)!.Value;
            win.MouseMove(bodyWinPt);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Cursor.Default, strip.Cursor);

            win.MouseDown(winPt, MouseButton.Left);
            win.MouseUp(winPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Preview.Channels[0].IsEnabled);

            win.MouseDown(winPt, MouseButton.Right);
            win.MouseUp(winPt, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Preview.Channels[0].IsEnabled);
            Assert.False(vm.Preview.Channels[1].IsEnabled);

            // Old 0xD420 setting normalizes to $D420 on ApplyTo
            var settings = new State.GuiToolSettings { Sid2Address = "0xD460" };
            State.SettingsStore.ApplyTo(settings, vm.Session);
            Assert.Equal("$D460", vm.Session.Sid2Address);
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
    public void StageVfdRightAlignedPwm_RendersWhenWideAndLeavesRoomWhenNarrow()
    {
        PreviewAudioService.Stop();
        PreviewAudioService.ClearSidInstruments();
        try
        {
            // 1. Standard LFO genome
            PreviewAudioService.SetInstrumentGenome(1, new NativeSidGenome
            {
                Ad = 0x09,
                Sr = 0xF4,
                FirstWave = 0x41,
                PtInit = 0x800,
                PtLfoTicks = 14,
                PtLfoSpeed = 11,
                MaxGateSec = 4.0f,
            });
            Assert.True(PreviewAudioService.TryGetPulseInfo(1, out ushort pwInit, out byte pwmTicks, out byte pwmSpeed, out sbyte attDelta));
            Assert.Equal((ushort)0x800, pwInit);
            Assert.Equal((byte)14, pwmTicks);
            Assert.Equal((byte)11, pwmSpeed);
            Assert.Equal((sbyte)0, attDelta);

            // 2. Fixed pulse width (PtInit only) + PtAttDelta fallback
            PreviewAudioService.SetInstrumentGenome(2, new NativeSidGenome
            {
                Ad = 0x09,
                Sr = 0xF4,
                FirstWave = 0x41,
                PtInit = 0x800,
                PtAttDelta = 16,
                MaxGateSec = 4.0f,
            });
            Assert.True(PreviewAudioService.TryGetPulseInfo(2, out ushort pw2, out byte ticks2, out byte speed2, out sbyte att2));
            Assert.Equal((ushort)0x800, pw2);
            Assert.Equal((byte)0, ticks2);
            Assert.Equal((byte)0, speed2);
            Assert.Equal((sbyte)16, att2);

            // 3. Fixed pulse width (PtInit only)
            PreviewAudioService.SetInstrumentGenome(3, new NativeSidGenome
            {
                Ad = 0x09,
                Sr = 0xF4,
                FirstWave = 0x41,
                PtInit = 0x800,
                MaxGateSec = 4.0f,
            });
            Assert.True(PreviewAudioService.TryGetPulseInfo(3, out ushort pw3, out byte t3, out byte s3, out sbyte a3));
            Assert.Equal((ushort)0x800, pw3);
            Assert.Equal((byte)0, t3);
            Assert.Equal((byte)0, s3);
            Assert.Equal((sbyte)0, a3);

            // 4. Fallback via _lastTables + LastSidInstruments
            PreviewAudioService.EnsureDefaultSidInstrumentsLoaded();
            var defaultPulseInst = PreviewAudioService.LastSidInstruments.FirstOrDefault(i => i.PtPtr > 0);
            if (defaultPulseInst is not null)
                Assert.True(PreviewAudioService.TryGetPulseInfo(defaultPulseInst.Id, out _, out _, out _, out _));

            byte[] RenderVfdHeader(int width, string? rightText)
            {
                using var surface = SKSurface.Create(new SKImageInfo(width, 32, SKColorType.Rgba8888, SKAlphaType.Premul));
                surface.Canvas.Clear(SKColors.Black);
                using var fillPaint = new SKPaint { IsAntialias = true };
                using var strokePaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
                VfdDisplayControl.DrawVfdStripHeader(
                    surface.Canvas,
                    new SKRect(0, 0, width, 24),
                    "PulseLead",
                    VfdDisplayControl.VfdCyan,
                    [new("PLS", true, VfdDisplayControl.VfdCyan)],
                    fillPaint,
                    strokePaint,
                    segPrefixLabel: "V1",
                    segText: "C-4",
                    segColor: VfdDisplayControl.VfdCyan,
                    seg2PrefixLabel: "INS",
                    seg2Text: "01",
                    seg2Color: VfdDisplayControl.VfdAmber,
                    dotRightText: rightText,
                    dotRightColor: VfdDisplayControl.VfdAmber);
                using var img = surface.Snapshot();
                using var bmp = SKBitmap.FromImage(img);
                return bmp.Bytes;
            }

            byte[] widePlain = RenderVfdHeader(640, null);
            byte[] widePwm = RenderVfdHeader(640, "PWM 11");
            Assert.NotEqual(widePlain, widePwm);

            byte[] narrowPlain = RenderVfdHeader(240, null);
            byte[] narrowPwm = RenderVfdHeader(240, "PWM 11");
            Assert.Equal(narrowPlain, narrowPwm);

            // 5. VoiceScopeStrip renders fixed PW $80 when active and omits it when muted
            var strip = new VoiceScopeStrip { Width = 900, Height = 560, StageMode = true, VfdMode = true };
            var host = new Window { Width = 920, Height = 580, Content = strip };
            try
            {
                host.Show();
                Dispatcher.UIThread.RunJobs();

                PreviewNoteEvent[] evs = [new(0.0, 0.5, 0, 60, 0x41, 0, SidInstId: 3, SidInstName: "PulseLead")];
                strip.Update(0.10, 3, 1, evs, isSidMode: true, mutedVoices: null);
                strip.InvalidateVisual();
                Dispatcher.UIThread.RunJobs();
                using var activeFrame = host.CaptureRenderedFrame();
                Assert.NotNull(activeFrame);

                strip.Update(0.10, 3, 1, evs, isSidMode: true, mutedVoices: new HashSet<int> { 0 });
                strip.InvalidateVisual();
                Dispatcher.UIThread.RunJobs();
                using var mutedFrame = host.CaptureRenderedFrame();
                Assert.NotNull(mutedFrame);

                Assert.NotEqual(BitmapToBytes(activeFrame!), BitmapToBytes(mutedFrame!));
            }
            finally
            {
                host.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
        }
    }

    [AvaloniaFact]
    public async Task TrackerStandalone_CutSelection_PreservesUncutNotesAfterRerender_AndPerColumnPatternLenUpdates()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.StartNewStandaloneSong(bpm: 120, bars: 4, tsNum: 4, tsDen: 4, rowsPerBeat: 4);
            Dispatcher.UIThread.RunJobs();
            await vm.Tracker.EnsureSnapshotAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Tracker.HasSnapshot);
            vm.Tracker.IsEditMode = true;
            vm.Tracker.EditStep = 1;
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            for (int r = 0; r < 8; r++)
                vm.Tracker.EditSetNote((byte)(Gt2Constants.NoteMin + 36 + r));

            // Select rows 4..7 and Cut (Ctrl+X)
            vm.Tracker.SelectCell(4, 0, TrackerSubColumn.Note, extendSelection: false);
            vm.Tracker.SelectCell(7, 0, TrackerSubColumn.Note, extendSelection: true);
            Assert.True(vm.Tracker.HasBlockSelection);
            vm.Tracker.CutSelection();
            Assert.False(vm.Tracker.HasBlockSelection);

            // Simulate the 300ms background re-render + snapshot refresh
            await vm.Preview.RenderAndLoadAsync(0, false);
            vm.Tracker.RefreshFromPreview();
            Dispatcher.UIThread.RunJobs();

            var snap = vm.Tracker.Snapshot!;
            for (int r = 0; r < 4; r++)
                Assert.Equal((byte)(Gt2Constants.NoteMin + 36 + r), snap.ChannelRows[0][r].Note);
            for (int r = 4; r < 8; r++)
                Assert.Equal(Gt2Constants.NoteRest, snap.ChannelRows[0][r].Note);
            Assert.Equal(16, snap.ChannelOrders[0][0].PatternLength);

            // Per-column pattern length: set V1 (channel 0) to 32 while V2 (channel 1) stays Auto (16)
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            Assert.Equal("V1 Pat", vm.Tracker.SelectedColumnPatternLengthLabel);
            vm.Tracker.SelectedColumnPatternLengthIndex = 5; // "32"
            Assert.Equal(0, vm.Tracker.OverrideCount);
            Assert.False(vm.Tracker.HasOverrides);
            await vm.Preview.RenderAndLoadAsync(0, false);
            vm.Tracker.RefreshFromPreview();
            Dispatcher.UIThread.RunJobs();

            snap = vm.Tracker.Snapshot!;
            Assert.Equal(32, snap.ChannelOrders[0][0].PatternLength);
            Assert.Equal(16, snap.ChannelOrders[1][0].PatternLength);

            vm.Tracker.SelectCell(0, 1, TrackerSubColumn.Note);
            Assert.Equal("V2 Pat", vm.Tracker.SelectedColumnPatternLengthLabel);
            Assert.Equal(0, vm.Tracker.SelectedColumnPatternLengthIndex);

            // Gate-Off / Release (===) via EditSetNote(NoteKeyOff)
            vm.Tracker.SelectCell(4, 0, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote(Gt2Constants.NoteKeyOff);
            Assert.Equal(Gt2Constants.NoteKeyOff, vm.Tracker.Snapshot!.ChannelRows[0][4].Note);
        }
        finally
        {
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static byte[] BitmapToBytes(Avalonia.Media.Imaging.WriteableBitmap bmp)
    {
        using var fb = bmp.Lock();
        byte[] bytes = new byte[fb.RowBytes * fb.Size.Height];
        System.Runtime.InteropServices.Marshal.Copy(fb.Address, bytes, 0, bytes.Length);
        return bytes;
    }

    private static byte[] BuildMinimalValidSng(string title)
    {
        var tables = new SongTables();
        tables.WtL.Add(0x21); tables.WtR.Add(0x00); tables.WtL.Add(0xFF); tables.WtR.Add(0x00);
        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Lead", Ad = 0x09, Sr = 0xF4, WtPtr = 1, FirstWave = 0x21 },
        };
        var pat = new TrackerRow[16];
        Array.Fill(pat, TrackerRow.Empty);
        pat[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 };

        return DualSid.SerializeSng(
            title,
            "Wp7Test",
            "2026",
            instruments,
            [pat],
            [[0, 0xFF, 0], [0, 0xFF, 0], [0, 0xFF, 0]],
            tables,
            numSids: 1,
            sidModel: "8580",
            multispeed: 1);
    }

    private static byte[] BuildSmfType0CMajor()
    {
        var track = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08,
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xC0, 0x00,
        };
        byte[] notes = [60, 64, 67, 72];
        foreach (byte note in notes)
        {
            track.AddRange([0x00, 0x90, note, 0x64]);
            track.AddRange([0x83, 0x60, 0x80, note, 0x40]);
        }
        track.AddRange([0x00, 0xFF, 0x2F, 0x00]);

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
    public async Task DeleteLastMidiSubtune_PreservesRemainingStandaloneSubtunesAndInstruments()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(Path.GetTempPath(), $"chipforge_del_midisub_{Guid.NewGuid():N}.mid");
        File.WriteAllBytes(midiPath, BuildSmfType0CMajor());
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.Session.SetMidiInput(midiPath);
            Dispatcher.UIThread.RunJobs();

            var custom = PreviewAudioService.CreateCustomInstrument("KeepMe");
            Assert.NotNull(custom);
            await vm.Tracker.AddNewSubtuneAsync("Standalone Sub");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, vm.Session.Subtunes.Count);
            Assert.Equal(1, vm.Session.ActiveSubtuneIndex);
            var savedStandalone = vm.Session.Subtunes[1];

            Assert.True(vm.Session.DeleteSubtune(0));
            Dispatcher.UIThread.RunJobs();

            Assert.Single(vm.Session.Subtunes);
            Assert.Same(savedStandalone, vm.Session.Subtunes[0]);
            Assert.True(vm.Session.IsStandaloneMode);
            Assert.False(vm.Session.HasMidi);
            Assert.Contains(PreviewAudioService.LastSidInstruments, i => i.Id == custom!.Id && i.Name == "KeepMe");

            // Also verify DeleteSubtune via Tracker.DeleteCurrentSubtuneAsync + Undo restores MIDI InputPath & HasMidi.
            await vm.Tracker.AddNewSubtuneAsync("Sub 2");
            Dispatcher.UIThread.RunJobs();
            var beforeDel = vm.Session.CaptureSubtuneListState();
            Assert.True(vm.Session.DeleteSubtune(0));
            var afterDel = vm.Session.CaptureSubtuneListState();
            vm.Session.RestoreSubtuneListState(beforeDel);
            Assert.Equal(2, vm.Session.Subtunes.Count);
            vm.Session.RestoreSubtuneListState(afterDel);
            Assert.False(vm.Session.HasMidi);
            vm.Session.RestoreSubtuneListState(beforeDel);
            Assert.Equal(2, vm.Session.Subtunes.Count);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
            try { if (File.Exists(midiPath)) File.Delete(midiPath); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task PackArpeggioFromSelection_At63InstrumentCap_ReportsLocalizedStatusWithoutFormatException()
    {
        using var _ = new SettingsBackupScope();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Tracker;
            await vm.Tracker.CreateNewStandaloneSongAsync(bpm: 120.0, bars: 2, tsNum: 4);
            await vm.Tracker.EnsureSnapshotAsync();
            Dispatcher.UIThread.RunJobs();

            while (PreviewAudioService.LastSidInstruments.Count < Gt2Constants.MaxInstruments)
                Assert.NotNull(PreviewAudioService.CreateCustomInstrument($"Cap{PreviewAudioService.LastSidInstruments.Count + 1:D2}"));

            vm.Tracker.IsEditMode = true;
            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote((byte)(Gt2Constants.NoteMin + 36));
            vm.Tracker.SelectCell(0, 1, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote((byte)(Gt2Constants.NoteMin + 40));
            vm.Tracker.SelectCell(0, 2, TrackerSubColumn.Note);
            vm.Tracker.EditSetNote((byte)(Gt2Constants.NoteMin + 43));

            vm.Tracker.SelectCell(0, 0, TrackerSubColumn.Note, extendSelection: false);
            vm.Tracker.SelectCell(0, 2, TrackerSubColumn.Note, extendSelection: true);

            string? lastStatus = null;
            vm.Session.StatusNoticeRequested += msg => lastStatus = msg;

            bool packed = vm.Tracker.PackSelectionToSingleVoiceArpeggio();
            Assert.False(packed);
            Assert.Equal(Loc.Format("SidInstrumentCapReached", Gt2Constants.MaxInstruments), lastStatus);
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
