using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Controls;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class CustomControlsRenderTests
{
    private static byte[] BitmapToBytes(WriteableBitmap bmp)
    {
        using var fb = bmp.Lock();
        byte[] bytes = new byte[fb.RowBytes * fb.Size.Height];
        Marshal.Copy(fb.Address, bytes, 0, bytes.Length);
        return bytes;
    }

    private static void AssertFrameNonUniform(WriteableBitmap? frame)
    {
        Assert.NotNull(frame);
        Assert.True(frame!.PixelSize.Width > 0 && frame.PixelSize.Height > 0);
        byte[] bytes = BitmapToBytes(frame);
        Assert.True(bytes.Length >= 8);
        bool hasVariation = false;
        for (int i = 4; i < bytes.Length; i += 4)
        {
            if (bytes[i] != bytes[0] || bytes[i + 1] != bytes[1] || bytes[i + 2] != bytes[2])
            {
                hasVariation = true;
                break;
            }
        }
        Assert.True(hasVariation, "Rendered frame was completely uniform/blank.");
    }

    [AvaloniaFact]
    public void ValueControlBase_And_Knob_CoercionFormattingAndInteractionsWork()
    {
        var knob = new Knob
        {
            Width = 90,
            Height = 90,
            Minimum = -10.0,
            Maximum = 10.0,
            DefaultValue = 0.0,
            Step = 0.5,
            IsBipolar = true,
            Label = "Cutoff",
            DragPixels = 100.0,
            Value = 0.0,
        };

        // Coercion & Step snapping
        knob.Value = 99.0;
        Assert.Equal(10.0, knob.Value);
        knob.Value = -99.0;
        Assert.Equal(-10.0, knob.Value);
        knob.Value = 1.3;
        Assert.Equal(1.5, knob.Value);
        knob.Value = double.NaN;
        Assert.Equal(-10.0, knob.Value);

        // Minimum/Maximum re-coercion
        knob.Minimum = 2.0;
        Assert.Equal(2.0, knob.Value);
        knob.Minimum = -10.0;
        knob.Value = 0.0;

        // Formatting: default, ValueFormat, ValueFormatter
        Assert.Equal("0.00", knob.FormatValue(0.0));
        knob.ValueFormat = "+0.0;-0.0;0.0";
        Assert.Equal("+2.5", knob.FormatValue(2.5));
        knob.ValueFormatter = v => $"K={v.ToString("0.0", CultureInfo.InvariantCulture)}";
        Assert.Equal("K=2.5", knob.FormatValue(2.5));
        knob.ValueFormatter = null;
        knob.ValueFormat = null;

        var committed = new List<double>();
        knob.ValueCommitted += (_, v) => committed.Add(v);

        var host = new Window { Width = 140, Height = 130, Content = knob };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();

            using var initialFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(initialFrame);
            byte[] initialBytes = BitmapToBytes(initialFrame!);

            var center = knob.TranslatePoint(new Point(knob.Bounds.Width * 0.5, knob.Bounds.Height * 0.35), host)!.Value;

            // Pointer drag upward increases value & commits on release
            host.MouseDown(center, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(knob.IsDragging);

            host.MouseMove(new Point(center.X, center.Y - 25));
            Dispatcher.UIThread.RunJobs();
            double afterDrag = knob.Value;
            Assert.True(afterDrag > 0.0, $"Expected knob value > 0 after upward drag, got {afterDrag}");

            host.MouseUp(new Point(center.X, center.Y - 25), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(knob.IsDragging);
            Assert.Single(committed);
            Assert.Equal(afterDrag, committed[0]);

            using var changedFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(changedFrame);
            Assert.NotEqual(initialBytes, BitmapToBytes(changedFrame!));

            // Fine drag with Shift changes less than normal drag for same pixel delta (test with continuous Step=0)
            // Use a slight offset from previous click center so Avalonia's headless click tracker treats it as a fresh drag (ClickCount=1), not a double-click.
            knob.Step = 0.0;
            knob.Value = 0.0;
            committed.Clear();
            var fineStart = new Point(center.X + 4, center.Y);
            host.MouseDown(fineStart, MouseButton.Left, RawInputModifiers.Shift);
            host.MouseMove(new Point(fineStart.X, fineStart.Y - 25), RawInputModifiers.Shift);
            host.MouseUp(new Point(fineStart.X, fineStart.Y - 25), MouseButton.Left, RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            Assert.InRange(knob.Value, 0.2, 1.0); // 25/100 * 20 * 0.1 = 0.5

            // Mouse wheel stepping
            knob.Step = 0.5;
            knob.Value = 0.0;
            committed.Clear();
            host.MouseWheel(center, new Vector(0, 1), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.5, knob.Value);
            Assert.Single(committed);

            // Keyboard stepping: Up, Down, PageUp, PageDown, Home, End
            knob.Focus();
            Dispatcher.UIThread.RunJobs();
            knob.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up });
            Assert.Equal(1.0, knob.Value);
            knob.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down });
            Assert.Equal(0.5, knob.Value);
            knob.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageUp });
            Assert.True(knob.Value > 0.5);
            knob.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.End });
            Assert.Equal(10.0, knob.Value);
            knob.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Home });
            Assert.Equal(-10.0, knob.Value);

            // Double-click resets to DefaultValue (0.0)
            var ptr = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            knob.RaiseEvent(new PointerPressedEventArgs(
                knob, ptr, host, center, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None, clickCount: 2));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.0, knob.Value);

            // IsEnabled = false blocks wheel and key changes
            knob.IsEnabled = false;
            host.MouseWheel(center, new Vector(0, 1), RawInputModifiers.None);
            knob.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up });
            Assert.Equal(0.0, knob.Value);
        }
        finally
        {
            host.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Fader_HorizontalAndVertical_RenderJumpDragResetAndStep()
    {
        var fader = new Fader
        {
            Width = 220,
            Height = 32,
            Orientation = Orientation.Horizontal,
            Minimum = -1.0,
            Maximum = 1.0,
            DefaultValue = 0.0,
            Step = 0.1,
            IsBipolar = true,
            Label = "Bright",
            Value = 0.0,
        };

        var committed = new List<double>();
        fader.ValueCommitted += (_, v) => committed.Add(v);

        var host = new Window { Width = 260, Height = 160, Content = fader };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();

            using var horizFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(horizFrame);

            // Click on right side of groove jumps value above 0.5 and drag shifts further
            var rightGroove = fader.TranslatePoint(new Point(fader.Bounds.Width * 0.78, fader.Bounds.Height * 0.5), host)!.Value;
            host.MouseDown(rightGroove, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(fader.Value > 0.3, $"Expected groove jump > 0.3, got {fader.Value}");

            host.MouseMove(new Point(rightGroove.X + 12, rightGroove.Y));
            host.MouseUp(new Point(rightGroove.X + 12, rightGroove.Y), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(committed);

            // Wheel & keyboard stepping
            double beforeWheel = fader.Value;
            host.MouseWheel(rightGroove, new Vector(0, -1), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(fader.Value < beforeWheel);

            fader.Focus();
            fader.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
            Assert.Equal(Math.Round(beforeWheel, 1), Math.Round(fader.Value, 1));

            // Double-click resets to DefaultValue
            var ptr = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            var faderCenter = fader.TranslatePoint(new Point(fader.Bounds.Width * 0.5, fader.Bounds.Height * 0.5), host)!.Value;
            fader.RaiseEvent(new PointerPressedEventArgs(
                fader, ptr, host, faderCenter, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None, clickCount: 2));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.0, fader.Value);

            // Switch to Vertical orientation and verify drag + render
            fader.Orientation = Orientation.Vertical;
            fader.Width = 48;
            fader.Height = 130;
            fader.InvalidateMeasure();
            fader.InvalidateVisual();
            Dispatcher.UIThread.RunJobs();

            using var vertFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(vertFrame);
            Assert.NotEqual(BitmapToBytes(horizFrame!), BitmapToBytes(vertFrame!));

            var topGroove = fader.TranslatePoint(new Point(fader.Bounds.Width * 0.5, fader.Bounds.Height * 0.25), host)!.Value;
            host.MouseDown(topGroove, MouseButton.Left);
            host.MouseUp(topGroove, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(fader.Value > 0.2, $"Expected vertical top click > 0.2, got {fader.Value}");
        }
        finally
        {
            host.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void ValueStepper_FormattersCoercionAndInteractionsWork()
    {
        Assert.Equal("\u22122 Oct", ValueStepper.OctaveFormatter(-2));
        Assert.Equal("\u00b10 Oct", ValueStepper.OctaveFormatter(0));
        Assert.Equal("+1 Oct", ValueStepper.OctaveFormatter(1));

        Assert.Equal("0.5\u00d7", ValueStepper.MultispeedFormatter(0));
        Assert.Equal("1\u00d7", ValueStepper.MultispeedFormatter(1));
        Assert.Equal("4\u00d7", ValueStepper.MultispeedFormatter(4));

        var stepper = new ValueStepper
        {
            Width = 110,
            Height = 26,
            Minimum = -2,
            Maximum = 3,
            DefaultValue = 0,
            Formatter = ValueStepper.OctaveFormatter,
            Value = 0,
        };

        stepper.Value = -99;
        Assert.Equal(-2, stepper.Value);
        stepper.Value = 99;
        Assert.Equal(3, stepper.Value);
        stepper.Value = 0;

        var committed = new List<int>();
        stepper.ValueCommitted += (_, v) => committed.Add(v);

        var host = new Window { Width = 150, Height = 60, Content = stepper };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();

            using var frame0 = host.CaptureRenderedFrame();
            AssertFrameNonUniform(frame0);

            // Click right arrow (+1)
            var rightArrow = stepper.TranslatePoint(new Point(stepper.Bounds.Width - 8, stepper.Bounds.Height * 0.5), host)!.Value;
            host.MouseDown(rightArrow, MouseButton.Left);
            host.MouseUp(rightArrow, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, stepper.Value);
            Assert.Equal([1], committed);

            // Click left arrow (-1)
            var leftArrow = stepper.TranslatePoint(new Point(8, stepper.Bounds.Height * 0.5), host)!.Value;
            host.MouseDown(leftArrow, MouseButton.Left);
            host.MouseUp(leftArrow, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, stepper.Value);

            // Wheel & keyboard stepping
            var center = stepper.TranslatePoint(new Point(stepper.Bounds.Width * 0.5, stepper.Bounds.Height * 0.5), host)!.Value;
            host.MouseWheel(center, new Vector(0, 1), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, stepper.Value);

            stepper.Focus();
            stepper.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up });
            Assert.Equal(2, stepper.Value);
            stepper.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Home });
            Assert.Equal(-2, stepper.Value);
            stepper.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.End });
            Assert.Equal(3, stepper.Value);

            // Center double-click resets to DefaultValue (0)
            var ptr = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            stepper.RaiseEvent(new PointerPressedEventArgs(
                stepper, ptr, host, center, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None, clickCount: 2));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, stepper.Value);

            using var frameReset = host.CaptureRenderedFrame();
            AssertFrameNonUniform(frameReset);

            // Disabled guard
            stepper.IsEnabled = false;
            host.MouseDown(rightArrow, MouseButton.Left);
            host.MouseUp(rightArrow, MouseButton.Left);
            host.MouseWheel(center, new Vector(0, 1), RawInputModifiers.None);
            stepper.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
            Assert.Equal(0, stepper.Value);
        }
        finally
        {
            host.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void RangeBar_RendersDistinctNonBlankFrames()
    {
        var bar = new RangeBar
        {
            Width = 180,
            Height = 14,
            Low = 36,
            High = 72,
            ReferenceLow = 48,
            ReferenceHigh = 84,
        };

        var host = new Window { Width = 220, Height = 50, Content = bar };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();

            using var frameA = host.CaptureRenderedFrame();
            AssertFrameNonUniform(frameA);

            bar.Low = 60;
            bar.High = 108;
            Dispatcher.UIThread.RunJobs();

            using var frameB = host.CaptureRenderedFrame();
            AssertFrameNonUniform(frameB);
            Assert.NotEqual(BitmapToBytes(frameA!), BitmapToBytes(frameB!));

            // Extreme out-of-range values clamp cleanly during render
            bar.Low = -10;
            bar.High = 150;
            Dispatcher.UIThread.RunJobs();
            using var frameC = host.CaptureRenderedFrame();
            AssertFrameNonUniform(frameC);
        }
        finally
        {
            host.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void SidFontSpectrogramControl_RendersCompactAndExpandedWithVisuals()
    {
        string prevLang = Loc.Instance.CurrentLanguage;
        var control = new SidFontSpectrogramControl
        {
            Width = 520,
            Height = 290,
            ExpandedMode = false,
        };

        var host = new Window { Width = 960, Height = 500, Content = control };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();

            // 1. Empty state (null visuals)
            using var emptyFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(emptyFrame);

            // 2. Populated RefVisual & SidVisual in compact mode
            var refRms = new byte[SidFontVisualRecord.RmsLength];
            var sidRms = new byte[SidFontVisualRecord.RmsLength];
            var refErb = new byte[SidFontVisualRecord.ErbLength];
            var sidErb = new byte[SidFontVisualRecord.ErbLength];
            for (int i = 0; i < SidFontVisualRecord.RmsLength; i++)
            {
                refRms[i] = (byte)Math.Clamp(220 - i, 10, 255);
                sidRms[i] = (byte)Math.Clamp(200 - (int)(i * 0.9), 10, 255);
            }
            for (int t = 0; t < SidFontVisualRecord.ErbTimeFrames; t++)
            {
                for (int b = 0; b < SidFontVisualRecord.ErbBands; b++)
                {
                    int idx = t * SidFontVisualRecord.ErbBands + b;
                    refErb[idx] = (byte)((b * 2 + t) % 240);
                    sidErb[idx] = (byte)((b * 2 + (t / 2)) % 240);
                }
            }

            control.RefVisual = new SidFontVisualRecord(refRms, refErb);
            control.SidVisual = new SidFontVisualRecord(sidRms, sidErb);
            Dispatcher.UIThread.RunJobs();

            using var compactPopulated = host.CaptureRenderedFrame();
            AssertFrameNonUniform(compactPopulated);
            Assert.NotEqual(BitmapToBytes(emptyFrame!), BitmapToBytes(compactPopulated!));

            // 3. Expanded mode with 24-band ERB profile & axis labels
            control.ExpandedMode = true;
            control.Width = 920;
            control.Height = 460;
            Dispatcher.UIThread.RunJobs();

            using var expandedFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(expandedFrame);
            Assert.NotEqual(BitmapToBytes(compactPopulated!), BitmapToBytes(expandedFrame!));

            // 4. Locale switch refreshes cleanly
            Loc.Instance.SetLanguage("de");
            Dispatcher.UIThread.RunJobs();
            using var deFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(deFrame);
        }
        finally
        {
            Loc.Instance.SetLanguage(prevLang);
            host.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void ForgeClusterMapControl_RendersTilesTicksPulseAndHitTestsClick()
    {
        var map = new ForgeClusterMapControl
        {
            Width = 660,
            Height = 320,
        };

        ForgeClusterTile? clicked = null;
        map.TileClicked += t => clicked = t;

        var host = new Window { Width = 700, Height = 360, Content = map };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();

            // Empty render
            using var emptyFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(emptyFrame);

            // Build 54 melodic cells (covering all visual states) + 4 drum cells
            var tiles = new List<ForgeClusterTile>();
            ForgeTileVisualState[] states =
            [
                ForgeTileVisualState.Done,
                ForgeTileVisualState.Running,
                ForgeTileVisualState.Improved,
                ForgeTileVisualState.TierImproved,
                ForgeTileVisualState.Worsened,
                ForgeTileVisualState.Aliased,
                ForgeTileVisualState.Skipped,
                ForgeTileVisualState.Failed,
                ForgeTileVisualState.Queued,
            ];
            string[] ranges = ["low", "mid", "high"];
            string[] durs = ["short", "long", "sust"];
            string[] vels = ["hard", "mid", "soft"];
            string[] arts = ["stacc", "legato"];

            int idx = 0;
            foreach (string r in ranges)
                foreach (string d in durs)
                    foreach (string v in vels)
                        foreach (string a in arts)
                        {
                            var st = states[idx % states.Length];
                            tiles.Add(new ForgeClusterTile
                            {
                                Index = idx,
                                EntryId = "gm_000",
                                EntryName = "Acoustic Grand Piano",
                                GmNumber = 0,
                                IsDrum = false,
                                Category = "Piano",
                                CellKey = $"{r}_{d}_{v}_{a}",
                                State = st,
                                PreviousLoss = st is ForgeTileVisualState.Improved or ForgeTileVisualState.Worsened ? 0.65f : null,
                                BestLoss = 0.22f + (idx % 5) * 0.18f,
                                AliasReason = st == ForgeTileVisualState.Aliased ? "mirror" : null,
                                ActiveWorkerId = st == ForgeTileVisualState.Running ? 0 : -1,
                                CompletedUnchangedInRun = st == ForgeTileVisualState.Done && idx % 2 == 0,
                                IsFilterMatched = idx % 7 != 0,
                                IsFilterPreviewHighlighted = idx % 4 == 0,
                            });
                            idx++;
                        }

            for (int d = 0; d < 4; d++)
            {
                tiles.Add(new ForgeClusterTile
                {
                    Index = idx,
                    EntryId = $"drum_{36 + d}",
                    EntryName = $"Drum {36 + d}",
                    GmNumber = 36 + d,
                    IsDrum = true,
                    Category = "Drums",
                    CellKey = "drum_hit",
                    State = d == 0 ? ForgeTileVisualState.Running : ForgeTileVisualState.Done,
                    BestLoss = 0.18f + d * 0.15f,
                    ActiveWorkerId = d == 0 ? 1 : -1,
                });
                idx++;
            }

            map.SetTiles(tiles);
            Dispatcher.UIThread.RunJobs();

            using var populatedFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(populatedFrame);
            Assert.NotEqual(BitmapToBytes(emptyFrame!), BitmapToBytes(populatedFrame!));

            // Pulse tick on running tiles
            map.TickPulse(0.35);
            Dispatcher.UIThread.RunJobs();
            using var pulsedFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(pulsedFrame);

            // Hover and click over first tile near top-left (_padX=8, _padY=8)
            var tilePt = map.TranslatePoint(new Point(12, 12), host)!.Value;
            host.MouseMove(tilePt);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(ToolTip.GetTip(map));

            host.MouseDown(tilePt, MouseButton.Left);
            host.MouseUp(tilePt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(clicked);
            Assert.Equal("gm_000", clicked!.EntryId);

            // Moving off tiles clears tooltip
            var emptyPt = map.TranslatePoint(new Point(map.Bounds.Width - 6, map.Bounds.Height - 6), host)!.Value;
            host.MouseMove(emptyPt);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(ToolTip.GetTip(map));
        }
        finally
        {
            host.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void SidVisualizerControl_UpdateFrameAndRender_ProducesNonBlankOutput()
    {
        PreviewAudioService.Stop();
        PreviewAudioService.ClearSidInstruments();
        try
        {
            var viz = new SidVisualizerControl
            {
                Width = 640,
                Height = 260,
            };

            var notes = new List<PreviewNoteEvent>
            {
                new(0.0, 0.8, 0, 60, 0x41, 0, SidInstId: 1, SidInstName: "PulseLead"),
                new(0.1, 0.9, 1, 48, 0x21, 0, SidInstId: 2, SidInstName: "SawBass"),
                new(0.2, 0.5, 2, 72, 0x81, 0, SidInstId: 3, SidInstName: "NoiseHat"),
                new(0.0, 0.6, 3, 55, 0x11, 0, SidInstId: 4, SidInstName: "TriPad"),
            };

            var host = new Window { Width = 680, Height = 300, Content = viz };
            try
            {
                host.Show();
                Dispatcher.UIThread.RunJobs();

                viz.UpdateFrame(0.25, 3, notes);
                Dispatcher.UIThread.RunJobs();
                using var frame3V = host.CaptureRenderedFrame();
                AssertFrameNonUniform(frame3V);

                viz.UpdateFrameAt(1024, 0.35, 6, notes);
                viz.InvalidateVisual();
                Dispatcher.UIThread.RunJobs();
                using var frame6V = host.CaptureRenderedFrame();
                AssertFrameNonUniform(frame6V);
                Assert.NotEqual(BitmapToBytes(frame3V!), BitmapToBytes(frame6V!));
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
}
