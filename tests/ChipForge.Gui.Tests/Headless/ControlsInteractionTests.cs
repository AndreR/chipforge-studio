using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using ChipForge.Core;
using ChipForge.Gui.Controls;

namespace ChipForge.Gui.Tests.Headless;

public sealed class ControlsInteractionTests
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

    private static (Point Attack, Point DecaySustain, Point SustainLine, Point GateRelease) ComputeAdsrNodes(AdsrEnvelopeEditor ed)
    {
        double w = ed.Bounds.Width, h = ed.Bounds.Height;
        double padX = 12, padTop = 12;
        double padBot = ed.ShowCaption ? Math.Ceiling(ed.FontSize * 1.3) + 10 : 10;
        double gw = Math.Max(20, w - padX * 2);
        double gh = Math.Max(10, h - padTop - padBot);
        double baseY = padTop + gh;

        double aW = 0.06 + 0.24 * (ed.Attack / 15.0);
        double dW = 0.08 + 0.26 * (ed.Decay / 15.0);
        const double sW = 0.24;
        double rW = 0.08 + 0.26 * (ed.Release / 15.0);
        double sum = aW + dW + sW + rW;

        double xA = padX + (aW / sum) * gw;
        double xD = xA + (dW / sum) * gw;
        double xS = xD + (sW / sum) * gw;
        double ySus = baseY - ed.Sustain / 15.0 * gh;

        return (
            new Point(xA, padTop),
            new Point(xD, ySus),
            new Point((xD + xS) / 2.0, ySus),
            new Point(xS, ySus));
    }

    [AvaloniaFact]
    public void AdsrEnvelopeEditor_PackingClampingFormattingAndNodeInteractionsWork()
    {
        Assert.Equal("8ms", AdsrEnvelopeEditor.FmtMs(8));
        Assert.Equal("1.5s", AdsrEnvelopeEditor.FmtMs(1500));

        var ed = new AdsrEnvelopeEditor
        {
            Width = 280,
            Height = 140,
            ShowCaption = true,
            IsEditable = true,
        };

        // Clamping via CoerceNibble
        ed.Attack = -5;
        ed.Decay = 20;
        ed.Sustain = 99;
        ed.Release = -1;
        Assert.Equal(0, ed.Attack);
        Assert.Equal(15, ed.Decay);
        Assert.Equal(15, ed.Sustain);
        Assert.Equal(0, ed.Release);

        // SetAdsr <-> AdByte / SrByte round-trip
        ed.SetAdsr(0x3A, 0xC5);
        Assert.Equal(3, ed.Attack);
        Assert.Equal(10, ed.Decay);
        Assert.Equal(12, ed.Sustain);
        Assert.Equal(5, ed.Release);
        Assert.Equal((byte)0x3A, ed.AdByte);
        Assert.Equal((byte)0xC5, ed.SrByte);

        ed.SetAdsr(0x55, 0x85);

        int changedCount = 0;
        int committedCount = 0;
        ed.EnvelopeChanged += (_, _) => changedCount++;
        ed.EnvelopeCommitted += (_, _) => committedCount++;

        var host = new Window { Width = 320, Height = 180, Content = ed };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();

            using var initialFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(initialFrame);
            byte[] initialBytes = BitmapToBytes(initialFrame!);

            // Wheel on Attack node
            var nodes = ComputeAdsrNodes(ed);
            var attackPt = ed.TranslatePoint(nodes.Attack, host)!.Value;
            host.MouseWheel(attackPt, new Vector(0, 1), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(6, ed.Attack);
            Assert.Equal(1, changedCount);
            Assert.Equal(1, committedCount);

            // Drag Attack node right (+Attack)
            int beforeDragCommit = committedCount;
            nodes = ComputeAdsrNodes(ed);
            attackPt = ed.TranslatePoint(nodes.Attack, host)!.Value;
            host.MouseDown(attackPt, MouseButton.Left);
            host.MouseMove(new Point(attackPt.X + 24, attackPt.Y));
            host.MouseUp(new Point(attackPt.X + 24, attackPt.Y), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ed.Attack > 6, $"Expected Attack > 6 after rightward drag, got {ed.Attack}");
            Assert.True(committedCount > beforeDragCommit);

            // Drag DecaySustain node right & down (+Decay, -Sustain)
            beforeDragCommit = committedCount;
            nodes = ComputeAdsrNodes(ed);
            var dsPt = ed.TranslatePoint(nodes.DecaySustain, host)!.Value;
            int prevDecay = ed.Decay, prevSus = ed.Sustain;
            host.MouseDown(dsPt, MouseButton.Left);
            host.MouseMove(new Point(dsPt.X + 22, dsPt.Y + 25));
            host.MouseUp(new Point(dsPt.X + 22, dsPt.Y + 25), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ed.Decay > prevDecay);
            Assert.True(ed.Sustain < prevSus);
            Assert.True(committedCount > beforeDragCommit);

            // Wheel on SustainLine (+Sustain)
            beforeDragCommit = committedCount;
            nodes = ComputeAdsrNodes(ed);
            var susLinePt = ed.TranslatePoint(nodes.SustainLine, host)!.Value;
            int beforeSusWheel = ed.Sustain;
            host.MouseWheel(susLinePt, new Vector(0, 1), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(beforeSusWheel + 1, ed.Sustain);
            Assert.Equal(beforeDragCommit + 1, committedCount);

            // Drag GateRelease node left (+Release because dragging Gate-Off left expands Release)
            beforeDragCommit = committedCount;
            nodes = ComputeAdsrNodes(ed);
            var grPt = ed.TranslatePoint(nodes.GateRelease, host)!.Value;
            int beforeRel = ed.Release;
            host.MouseDown(grPt, MouseButton.Left);
            host.MouseMove(new Point(grPt.X - 24, grPt.Y));
            host.MouseUp(new Point(grPt.X - 24, grPt.Y), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ed.Release > beforeRel, $"Expected Release > {beforeRel}, got {ed.Release}");
            Assert.True(committedCount > beforeDragCommit);

            using var editedFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(editedFrame);
            Assert.NotEqual(initialBytes, BitmapToBytes(editedFrame!));

            // IsEditable = false guard prevents pointer drag & wheel mutations
            ed.IsEditable = false;
            byte savedAd = ed.AdByte;
            byte savedSr = ed.SrByte;
            int savedChanged = changedCount;
            int savedCommitted = committedCount;

            nodes = ComputeAdsrNodes(ed);
            attackPt = ed.TranslatePoint(nodes.Attack, host)!.Value;
            host.MouseDown(attackPt, MouseButton.Left);
            host.MouseMove(new Point(attackPt.X - 30, attackPt.Y));
            host.MouseUp(new Point(attackPt.X - 30, attackPt.Y), MouseButton.Left);
            host.MouseWheel(attackPt, new Vector(0, -1), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(savedAd, ed.AdByte);
            Assert.Equal(savedSr, ed.SrByte);
            Assert.Equal(savedChanged, changedCount);
            Assert.Equal(savedCommitted, committedCount);
        }
        finally
        {
            host.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void TransportScrubber_SeekLoopDragShiftCreateDoubleClickClearAndGuardWork()
    {
        var scrubber = new TransportScrubber
        {
            Width = 412,
            Height = 40,
            Duration = 40.0,
            Position = 4.0,
            BufferedDuration = 28.0,
            LoopStart = 8.0,
            LoopEnd = 20.0,
            Sections = [0.0, 12.0, 24.0],
            SectionLabels = ["Intro", "Chorus", "Outro"],
            IsLoopEditable = true,
        };

        var seeks = new List<double>();
        var loops = new List<(double A, double B)>();
        scrubber.SeekRequested += s => seeks.Add(s);
        scrubber.LoopChanged += (a, b) => loops.Add((a, b));

        var host = new Window { Width = 440, Height = 80, Content = scrubber };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();

            using var initialFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(initialFrame);

            const double padX = 6.0;
            double trackW = scrubber.Bounds.Width - padX * 2.0; // 400.0 => 10 px/sec
            double XOf(double sec) => padX + (sec / scrubber.Duration) * trackW;

            // 1. Seek drag (at 30s -> drag to 34s)
            var seekStart = scrubber.TranslatePoint(new Point(XOf(30.0), 20), host)!.Value;
            var seekEnd = scrubber.TranslatePoint(new Point(XOf(34.0), 20), host)!.Value;
            host.MouseDown(seekStart, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(scrubber.IsScrubbing);
            host.MouseMove(seekEnd);
            host.MouseUp(seekEnd, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(scrubber.IsScrubbing);
            Assert.Single(seeks);
            Assert.InRange(seeks[0], 33.5, 34.5);
            Assert.InRange(scrubber.Position, 33.5, 34.5);

            // 2. Drag LoopA handle (x = XOf(8.0)) right to 12s
            var loopAPt = scrubber.TranslatePoint(new Point(XOf(8.0), 20), host)!.Value;
            var loopANew = scrubber.TranslatePoint(new Point(XOf(12.0), 20), host)!.Value;
            host.MouseDown(loopAPt, MouseButton.Left);
            host.MouseMove(loopANew);
            host.MouseUp(loopANew, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(loops);
            Assert.InRange(loops[0].A, 11.5, 12.5);
            Assert.InRange(loops[0].B, 19.5, 20.5);

            // 3. Drag LoopB handle (x = XOf(20.0)) right to 26s
            var loopBPt = scrubber.TranslatePoint(new Point(XOf(20.0), 20), host)!.Value;
            var loopBNew = scrubber.TranslatePoint(new Point(XOf(26.0), 20), host)!.Value;
            host.MouseDown(loopBPt, MouseButton.Left);
            host.MouseMove(loopBNew);
            host.MouseUp(loopBNew, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, loops.Count);
            Assert.InRange(loops[1].A, 7.5, 8.5);
            Assert.InRange(loops[1].B, 25.5, 26.5);

            // 4. Double-click inside loop clears loop (LoopChanged(0, 0))
            var ptr = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            var loopMidPt = scrubber.TranslatePoint(new Point(XOf(14.0), 20), host)!.Value;
            scrubber.RaiseEvent(new PointerPressedEventArgs(
                scrubber, ptr, host, loopMidPt, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None, clickCount: 2));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, loops.Count);
            Assert.Equal((0.0, 0.0), loops[2]);

            // 5. Shift+drag creates a new loop (even when LoopStart=LoopEnd=0)
            scrubber.LoopStart = 0;
            scrubber.LoopEnd = 0;
            var shiftA = scrubber.TranslatePoint(new Point(XOf(2.0), 20), host)!.Value;
            var shiftB = scrubber.TranslatePoint(new Point(XOf(10.0), 20), host)!.Value;
            host.MouseDown(shiftA, MouseButton.Left, RawInputModifiers.Shift);
            host.MouseMove(shiftB, RawInputModifiers.Shift);
            host.MouseUp(shiftB, MouseButton.Left, RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(4, loops.Count);
            Assert.InRange(loops[3].A, 1.5, 2.5);
            Assert.InRange(loops[3].B, 9.5, 10.5);

            // 6. Keyboard seeking
            scrubber.Position = 10.0;
            scrubber.Focus();
            scrubber.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
            Assert.Equal(11.0, scrubber.Position);
            scrubber.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right, KeyModifiers = KeyModifiers.Shift });
            Assert.Equal(21.0, scrubber.Position);
            scrubber.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Home });
            Assert.Equal(0.0, scrubber.Position);
            scrubber.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.End });
            Assert.Equal(40.0, scrubber.Position);

            // 7. IsLoopEditable = false ignores loop handle drag & double-click clear, falling back to seek
            scrubber.IsLoopEditable = false;
            scrubber.LoopStart = 8.0;
            scrubber.LoopEnd = 20.0;
            int loopCountBefore = loops.Count;
            int seekCountBefore = seeks.Count;
            host.MouseDown(loopAPt, MouseButton.Left);
            host.MouseUp(loopAPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(loopCountBefore, loops.Count);
            Assert.Equal(seekCountBefore + 1, seeks.Count);
        }
        finally
        {
            host.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void PianoRollControl_RendersAndDispatchesLegendSeekLoopAndEditEvents()
    {
        var notes = new List<PreviewNoteEvent>
        {
            new(0.0, 1.5, 0, 60, 0x41, 0, SidInstId: 1, SidInstName: "Lead"),
            new(2.0, 3.5, 1, 48, 0x21, 0, SidInstId: 2, SidInstName: "Bass",
                PitchCurve: [new(0.0f, 48f), new(0.7f, 50f), new(1.4f, 48f)]),
            new(4.0, 5.5, 0, 72, 0x11, 0, SidInstId: 1, SidInstName: "Lead"),
        };

        var pr = new PianoRollControl
        {
            Width = 640,
            Height = 360,
            BarWidth = 80.0,
            NoteHeight = 12.0,
        };
        pr.SetData(notes, stropheCount: 1, barsPerStrophe: 4, barDurationSec: 2.0, totalSec: 8.0);
        pr.UpdatePlayback(positionSec: 0.5, loopStartSec: 2.0, loopEndSec: 4.0);

        int? focusedVoice = null;
        double? seekedSec = null;
        (double A, double B)? loopRange = null;
        bool loopCleared = false;
        (int Voice, double Sec, int Pitch)? drawn = null;
        (int Voice, double Sec, int Pitch)? deleted = null;
        (int Voice, double StartSec, int OldPitch, int NewPitch)? moved = null;
        (int Voice, double StartSec, double NewEndSec)? resized = null;

        pr.VoiceFocusClicked += v => focusedVoice = v;
        pr.SeekRequested += s => seekedSec = s;
        pr.LoopRangeRequested += (a, b) => loopRange = (a, b);
        pr.LoopClearRequested += () => loopCleared = true;
        pr.NoteDrawRequested += (v, s, p) => drawn = (v, s, p);
        pr.NoteDeleteRequested += (v, s, p) => deleted = (v, s, p);
        pr.NoteMovePitchRequested += (v, s, op, np) => moved = (v, s, op, np);
        pr.NoteResizeRequested += (v, s, ne) => resized = (v, s, ne);

        var host = new Window { Width = 680, Height = 400, RequestedThemeVariant = ThemeVariant.Dark, Content = pr };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();

            using var darkFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(darkFrame);

            // Light theme render smoke
            host.RequestedThemeVariant = ThemeVariant.Light;
            pr.InvalidateVisual();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            using var lightFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(lightFrame);
            Assert.NotEqual(BitmapToBytes(darkFrame!), BitmapToBytes(lightFrame!));
            host.RequestedThemeVariant = ThemeVariant.Dark;
            pr.InvalidateVisual();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);

            // 1. Voice legend left-click focuses voice 1 (y = 24 + 36 + 1*17 + 6 = 83)
            var v1LegendPt = pr.TranslatePoint(new Point(32, PianoRollControl.RulerHeight + 36 + 17 + 6), host)!.Value;
            host.MouseDown(v1LegendPt, MouseButton.Left);
            host.MouseUp(v1LegendPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, focusedVoice);

            // Right-click legend toggles hidden voice and triggers redraw
            host.MouseDown(v1LegendPt, MouseButton.Right);
            host.MouseUp(v1LegendPt, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            // Right-click again to unhide
            host.MouseDown(v1LegendPt, MouseButton.Right);
            host.MouseUp(v1LegendPt, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();

            // 2. Non-edit left-click on grid raises SeekRequested
            double gridClickX = PianoRollControl.LeftGutterWidth + (3.0 / 8.0) * (4 * 80.0);
            var gridSeekPt = pr.TranslatePoint(new Point(gridClickX, 100), host)!.Value;
            host.MouseDown(gridSeekPt, MouseButton.Left);
            host.MouseUp(gridSeekPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(seekedSec);
            Assert.InRange(seekedSec!.Value, 2.8, 3.2);

            // 3. Ruler right-drag sets loop range; single right-click on ruler clears loop
            var rulerBar0 = pr.TranslatePoint(new Point(PianoRollControl.LeftGutterWidth + 20, 10), host)!.Value;
            var rulerBar2 = pr.TranslatePoint(new Point(PianoRollControl.LeftGutterWidth + 2 * 80 + 20, 10), host)!.Value;
            host.MouseDown(rulerBar0, MouseButton.Right);
            host.MouseMove(rulerBar2);
            host.MouseUp(rulerBar2, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(loopRange);
            Assert.Equal((0.0, 6.0), loopRange!.Value);

            host.MouseDown(rulerBar0, MouseButton.Right);
            host.MouseUp(rulerBar0, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.True(loopCleared);

            // 4. Edit mode interactions
            pr.IsEditMode = true;
            double XOfSec(double sec) => PianoRollControl.LeftGutterWidth + (sec / 8.0) * (4 * 80.0);
            double YOfPitch(int pitch) => PianoRollControl.RulerHeight + (pr.MaxPitch - pitch) * pr.NoteHeight + pr.NoteHeight * 0.5;

            // Draw note on empty space (sec=6.0, pitch=64)
            var emptyCellPt = pr.TranslatePoint(new Point(XOfSec(6.0), YOfPitch(64)), host)!.Value;
            host.MouseDown(emptyCellPt, MouseButton.Left);
            host.MouseUp(emptyCellPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(drawn);
            Assert.Equal(64, drawn!.Value.Pitch);
            Assert.InRange(drawn.Value.Sec, 5.8, 6.2);

            // Drag pitch on note 0 (Start=0, End=1.5, Pitch=60) -> move to pitch 62
            var noteBodyPt = pr.TranslatePoint(new Point(XOfSec(0.5), YOfPitch(60)), host)!.Value;
            var noteMovedPt = pr.TranslatePoint(new Point(XOfSec(0.5), YOfPitch(62)), host)!.Value;
            host.MouseDown(noteBodyPt, MouseButton.Left);
            host.MouseMove(noteMovedPt);
            host.MouseUp(noteMovedPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(moved);
            Assert.Equal((0, 0.0, 60, 62), moved!.Value);

            // Resize right edge of note 0 (xEnd - pt.X <= 9.0)
            var noteEdgePt = pr.TranslatePoint(new Point(XOfSec(1.5) - 3, YOfPitch(60)), host)!.Value;
            var noteResizePt = pr.TranslatePoint(new Point(XOfSec(2.5), YOfPitch(60)), host)!.Value;
            host.MouseDown(noteEdgePt, MouseButton.Left);
            host.MouseMove(noteResizePt);
            host.MouseUp(noteResizePt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(resized);
            Assert.Equal(0, resized!.Value.Voice);
            Assert.InRange(resized.Value.NewEndSec, 2.3, 2.7);

            // Right-click note 0 deletes it
            host.MouseDown(noteBodyPt, MouseButton.Right);
            host.MouseUp(noteBodyPt, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(deleted);
            Assert.Equal((0, 0.0, 60), deleted!.Value);
        }
        finally
        {
            host.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void TimelinePlaylistControl_RendersAndDispatchesSelectPaintDoubleClickAndRulerEvents()
    {
        var lanes = new List<PlaylistLaneInfo>
        {
            new(0, "Lead Track", "LEAD · V1", Brushes.Orange, Colors.Orange, true, 0, 0),
            new(1, "Bass Arp", "BASS · V2", Brushes.DeepSkyBlue, Colors.DeepSkyBlue, false, 1, 1),
        };
        var notes = new List<PreviewNoteEvent>
        {
            new(0.0, 1.0, 0, 60, 0x41, 0),
            new(2.0, 3.0, 1, 48, 0x21, 0),
        };
        var muted = new HashSet<(int Lane, int Strophe, int Bar1)>
        {
            (1, 0, 3),
        };

        var playlist = new TimelinePlaylistControl
        {
            Width = 640,
            Height = 200,
            BarWidth = 64.0,
        };
        playlist.SetData(
            lanes,
            stropheCount: 2,
            barsPerStrophe: 3,
            barDurationSec: 2.0,
            totalSec: 12.0,
            notes: notes,
            cellStateProvider: (l, s, b) => new PlaylistCellState(!muted.Contains((l, s, b)), b == 2, b == 2 ? "x2" : null));
        playlist.UpdatePlayback(1.0, 2.0, 6.0);

        var selections = new List<PlaylistSelection>();
        var mutePaints = new List<(int Lane, int Strophe, int Bar1, bool Muted)>();
        PlaylistSelection? doubleClicked = null;
        double? seekedSec = null;
        (double A, double B)? loopRange = null;
        bool loopCleared = false;

        playlist.SelectionChanged += s => selections.Add(s);
        playlist.CellMutePainted += (l, s, b, m) =>
        {
            mutePaints.Add((l, s, b, m));
            if (m) muted.Add((l, s, b));
            else muted.Remove((l, s, b));
        };
        playlist.CellDoubleClicked += s => doubleClicked = s;
        playlist.SeekRequested += sec => seekedSec = sec;
        playlist.LoopRangeRequested += (a, b) => loopRange = (a, b);
        playlist.LoopClearRequested += () => loopCleared = true;

        var host = new Window { Width = 680, Height = 240, Content = playlist };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();

            using var frame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(frame);

            double BarCenterX(int globalBar) => TimelinePlaylistControl.TrackHeaderWidth + (globalBar + 0.5) * playlist.BarWidth;
            double LaneCenterY(int laneIdx) => TimelinePlaylistControl.HeaderHeight + (laneIdx + 0.5) * TimelinePlaylistControl.RowHeight;

            // 1. Ruler left-click seeks
            var rulerBar1 = playlist.TranslatePoint(new Point(BarCenterX(1), 20), host)!.Value;
            host.MouseDown(rulerBar1, MouseButton.Left);
            host.MouseUp(rulerBar1, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(seekedSec);
            Assert.InRange(seekedSec!.Value, 2.5, 3.5);

            // 2. Ruler right-drag creates loop; single right-click clears loop
            var rulerBar0 = playlist.TranslatePoint(new Point(BarCenterX(0), 20), host)!.Value;
            var rulerBar2 = playlist.TranslatePoint(new Point(BarCenterX(2), 20), host)!.Value;
            host.MouseDown(rulerBar0, MouseButton.Right);
            host.MouseMove(rulerBar2);
            host.MouseUp(rulerBar2, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((0.0, 6.0), loopRange);

            host.MouseDown(rulerBar0, MouseButton.Right);
            host.MouseUp(rulerBar0, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.True(loopCleared);

            // 3. Track header click selects entire strophe range for lane 1
            var header1 = playlist.TranslatePoint(new Point(40, LaneCenterY(1)), host)!.Value;
            host.MouseDown(header1, MouseButton.Left);
            host.MouseUp(header1, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new PlaylistSelection(1, 0, 1, 3), selections[^1]);

            // 4. Left-drag across active bars 1..2 on lane 0 selects range
            var cell00 = playlist.TranslatePoint(new Point(BarCenterX(0), LaneCenterY(0)), host)!.Value;
            var cell01 = playlist.TranslatePoint(new Point(BarCenterX(1), LaneCenterY(0)), host)!.Value;
            host.MouseDown(cell00, MouseButton.Left);
            host.MouseMove(cell01);
            host.MouseUp(cell01, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new PlaylistSelection(0, 0, 1, 2), selections[^1]);

            // 5. Right-click active bar mutes it
            host.MouseDown(cell01, MouseButton.Right);
            host.MouseUp(cell01, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains((0, 0, 2, true), mutePaints);

            // 6. Left-click muted bar (lane 1, bar 3) unmutes it
            var cell12 = playlist.TranslatePoint(new Point(BarCenterX(2), LaneCenterY(1)), host)!.Value;
            host.MouseDown(cell12, MouseButton.Left);
            host.MouseUp(cell12, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains((1, 0, 3, false), mutePaints);

            // 7. Double-click cell raises CellDoubleClicked
            var ptr = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            playlist.RaiseEvent(new PointerPressedEventArgs(
                playlist, ptr, host, cell00, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None, clickCount: 2));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new PlaylistSelection(0, 0, 1, 1), doubleClicked);
        }
        finally
        {
            host.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void AutomationLaneControl_RendersDynamicsAndFilterAndDrawsPoints()
    {
        var ch0 = new TrackerRow[16];
        for (int i = 0; i < ch0.Length; i++)
            ch0[i] = TrackerRow.Empty;
        ch0[0] = new TrackerRow { Note = 0xBD, Inst = 0, Cmd = Gt2Constants.CmdSetSr, Data = 0x45 };
        ch0[4] = new TrackerRow { Note = 0xBD, Inst = 0, Cmd = Gt2Constants.CmdSetSr, Data = 0xC5 };
        ch0[8] = new TrackerRow { Note = 0xBD, Inst = 0, Cmd = Gt2Constants.CmdSetSr, Data = 0x85 };
        ch0[2] = new TrackerRow { Note = 0xBD, Inst = 0, Cmd = Gt2Constants.CmdSetFilterPtr, Data = 0x08 };
        ch0[10] = new TrackerRow { Note = 0xBD, Inst = 0, Cmd = Gt2Constants.CmdStopFilter, Data = 0x00 };

        var snap = new PreviewTrackerSnapshot
        {
            NumSids = 1,
            ChipModels = [SidChipModel.Mos8580],
            TotalRows = 16,
            SecPerRow = 0.25,
            BarRows = 4,
            BeatRows = 1,
            StropheStrideRows = 16,
            StropheCount = 1,
            TsNum = 4,
            TsDen = 4,
            ChannelRows = [ch0, new TrackerRow[16], new TrackerRow[16]],
            Patterns = [],
            ChannelOrders = [],
            BasePatternLen = 16,
            ReusePct = 0.0,
            Instruments = [],
            Tables = new SongTables(),
        };

        var lane = new AutomationLaneControl
        {
            Width = 580,
            BarWidth = 80.0,
            PlayheadSec = 1.0,
        };

        var drawn = new List<(double TimeSec, double Value01)>();
        lane.AutomationDrawn += (t, v) => drawn.Add((t, v));

        var host = new Window { Width = 620, Height = 120, Content = lane };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();

            // Empty hint frame
            using var emptyFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(emptyFrame);

            // Dynamics mode (Mode = 0)
            lane.Mode = 0;
            lane.SetData(snap, focusedVoice: 0, stropheCount: 1, barsPerStrophe: 4, barDurationSec: 1.0, totalSec: 4.0);
            Dispatcher.UIThread.RunJobs();
            using var dynFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(dynFrame);
            Assert.NotEqual(BitmapToBytes(emptyFrame!), BitmapToBytes(dynFrame!));

            // Filter mode (Mode = 1)
            lane.Mode = 1;
            Dispatcher.UIThread.RunJobs();
            using var filtFrame = host.CaptureRenderedFrame();
            AssertFrameNonUniform(filtFrame);
            Assert.NotEqual(BitmapToBytes(dynFrame!), BitmapToBytes(filtFrame!));

            // Draw automation curve across grid
            var p0 = lane.TranslatePoint(new Point(AutomationLaneControl.LeftGutterWidth + 40, 20), host)!.Value;
            var p1 = lane.TranslatePoint(new Point(AutomationLaneControl.LeftGutterWidth + 160, 56), host)!.Value;
            host.MouseDown(p0, MouseButton.Left);
            host.MouseMove(p1);
            host.MouseUp(p1, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.True(drawn.Count >= 2, $"Expected >= 2 automation points emitted, got {drawn.Count}");
            Assert.True(drawn[0].Value01 > drawn[^1].Value01, "Expected higher normalized value at top of lane than bottom.");
        }
        finally
        {
            host.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
