using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Controls;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class VisualizerAndAdsrEditorTests
{
    [AvaloniaFact]
    public void AdsrEnvelopeEditor_PointerDragAndRelease_FiresEnvelopeCommittedExactlyOnce()
    {
        var editor = new AdsrEnvelopeEditor
        {
            Width = 220,
            Height = 110,
            Attack = 1,
            Decay = 9,
            Sustain = 10,
            Release = 6,
            IsEditable = true,
            ShowCaption = true,
        };

        int changedCount = 0;
        int committedCount = 0;
        editor.EnvelopeChanged += (_, _) => changedCount++;
        editor.EnvelopeCommitted += (_, _) => committedCount++;

        var win = new Window
        {
            Width = 260,
            Height = 150,
            Content = editor,
        };

        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            using var initialFrame = win.CaptureRenderedFrame();
            Assert.NotNull(initialFrame);

            // Attack peak node is at (_xA, _padTop) ~= (32.24, 12) for (A=1, D=9, S=10, R=6) at 220x110.
            var startWinPt = editor.TranslatePoint(new Point(32.24, 12), win)!.Value;
            var dragWinPt = editor.TranslatePoint(new Point(68, 12), win)!.Value;

            win.MouseDown(startWinPt, MouseButton.Left);
            win.MouseMove(dragWinPt);
            win.MouseUp(dragWinPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.True(editor.Attack > 1);
            Assert.True(changedCount >= 1);
            Assert.Equal(1, committedCount);

            // Subsequent render after drag completes cleanly with updated cached geometry/captions.
            using var afterFrame = win.CaptureRenderedFrame();
            Assert.NotNull(afterFrame);
        }
        finally
        {
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void AdsrEnvelopeEditor_RenderEnabledAndDisabled_Succeeds()
    {
        var editor = new AdsrEnvelopeEditor
        {
            Width = 220,
            Height = 110,
            Attack = 3,
            Decay = 7,
            Sustain = 8,
            Release = 5,
        };

        var win = new Window
        {
            Width = 260,
            Height = 150,
            Content = editor,
        };

        static byte[] ReadBgraBytes(Avalonia.Media.Imaging.Bitmap bmp)
        {
            int stride = bmp.PixelSize.Width * 4;
            byte[] buf = new byte[stride * bmp.PixelSize.Height];
            var pin = System.Runtime.InteropServices.GCHandle.Alloc(buf, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                bmp.CopyPixels(new PixelRect(bmp.PixelSize), pin.AddrOfPinnedObject(), buf.Length, stride);
            }
            finally
            {
                pin.Free();
            }
            return buf;
        }

        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            using var f1 = win.CaptureRenderedFrame();
            Assert.NotNull(f1);
            byte[] b1 = ReadBgraBytes(f1!);
            Assert.Contains(b1, b => b != 0);

            editor.SetAdsr(0x28, 0xC4);
            editor.IsEnabled = false;
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            using var f2 = win.CaptureRenderedFrame();
            Assert.NotNull(f2);
            byte[] b2 = ReadBgraBytes(f2!);
            Assert.NotEqual(b1, b2);

            editor.IsEnabled = true;
            editor.ShowCaption = false;
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            using var f3 = win.CaptureRenderedFrame();
            Assert.NotNull(f3);
            byte[] b3 = ReadBgraBytes(f3!);
            Assert.NotEqual(b2, b3);
            Assert.NotEqual(b1, b3);
        }
        finally
        {
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void SidVisualizerControl_RendersMultipleFramesCleanly()
    {
        var vis = new SidVisualizerControl
        {
            Width = 640,
            Height = 360,
        };
        IReadOnlyList<PreviewNoteEvent> timeline =
        [
            new PreviewNoteEvent(0.0, 0.4, 0, 60, 0x41, 0, 1, "PulseLead"),
            new PreviewNoteEvent(0.1, 0.6, 1, 48, 0x21, 0, 2, "SawBass"),
            new PreviewNoteEvent(0.5, 0.8, 2, 72, 0x81, 0, 3, "NoiseHat"),
        ];

        var win = new Window
        {
            Width = 640,
            Height = 360,
            Content = vis,
        };

        static byte[] ReadBgraBytes(Avalonia.Media.Imaging.Bitmap bmp)
        {
            int stride = bmp.PixelSize.Width * 4;
            byte[] buf = new byte[stride * bmp.PixelSize.Height];
            var pin = System.Runtime.InteropServices.GCHandle.Alloc(buf, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                bmp.CopyPixels(new PixelRect(bmp.PixelSize), pin.AddrOfPinnedObject(), buf.Length, stride);
            }
            finally
            {
                pin.Free();
            }
            return buf;
        }

        try
        {
            win.Show();
            vis.UpdateFrame(0.20, 6, timeline);
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            using var f1 = win.CaptureRenderedFrame();
            Assert.NotNull(f1);
            byte[] b1 = ReadBgraBytes(f1!);
            Assert.Contains(b1, b => b != 0);

            vis.UpdateFrame(0.55, 6, timeline);
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            using var f2 = win.CaptureRenderedFrame();
            Assert.NotNull(f2);
            byte[] b2 = ReadBgraBytes(f2!);
            Assert.NotEqual(b1, b2);
        }
        finally
        {
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void SidRegisterFormatter_FormatsAllByteMasksAccurately()
    {
        for (int b = 0; b <= 255; b++)
        {
            byte ctrl = (byte)b;
            string expected;
            if (ctrl == 0)
            {
                expected = "—";
            }
            else
            {
                var waves = new List<string>(4);
                if ((ctrl & 0x10) != 0) waves.Add("TRI");
                if ((ctrl & 0x20) != 0) waves.Add("SAW");
                if ((ctrl & 0x40) != 0) waves.Add("PUL");
                if ((ctrl & 0x80) != 0) waves.Add("NOI");

                var flags = new List<string>(5);
                if (waves.Count > 0) flags.Add(string.Join('+', waves));
                if ((ctrl & 0x08) != 0) flags.Add("TEST");
                if ((ctrl & 0x04) != 0) flags.Add("RING");
                if ((ctrl & 0x02) != 0) flags.Add("SYNC");
                if ((ctrl & 0x01) != 0) flags.Add("GATE");
                expected = string.Join(" · ", flags);
            }

            Assert.Equal(expected, SidRegisterFormatter.FormatCtrlFlags(ctrl));
        }

        for (int r = 0; r < 16; r++)
        {
            byte rf = (byte)(0xA0 | r);
            var parts = new List<string>(4);
            if ((r & 0x01) != 0) parts.Add("V1");
            if ((r & 0x02) != 0) parts.Add("V2");
            if ((r & 0x04) != 0) parts.Add("V3");
            if ((r & 0x08) != 0) parts.Add("EXT");
            string expectedMask = parts.Count > 0 ? string.Join('+', parts) : "OFF";
            Assert.Equal(expectedMask, SidRegisterFormatter.FormatFilterVoiceMask(rf));
        }

        for (int m = 0; m < 16; m++)
        {
            byte mv = (byte)((m << 4) | 0x0F);
            var parts = new List<string>(4);
            if ((m & 0x01) != 0) parts.Add("LP");
            if ((m & 0x02) != 0) parts.Add("BP");
            if ((m & 0x04) != 0) parts.Add("HP");
            if ((m & 0x08) != 0) parts.Add("3OFF");
            string expectedMode = parts.Count > 0 ? string.Join('+', parts) : "OFF";
            Assert.Equal(expectedMode, SidRegisterFormatter.FormatFilterModeWith3Off(mv));
        }

        Assert.Equal((ushort)0xD400, SidRegisterFormatter.ParseChipBaseAddress(0, "$D460"));
        Assert.Equal((ushort)0xD460, SidRegisterFormatter.ParseChipBaseAddress(1, "0xD460"));
        Assert.Equal((ushort)0xD440, SidRegisterFormatter.ParseChipBaseAddress(2, "$D460"));
    }

    [AvaloniaFact]
    public void ForgeViewModel_HandleMutation_UsesSharedImmutableBrushes()
    {
        using var _ = new SettingsBackupScope();
        var mainVm = new MainViewModel();
        try
        {
            var forge = mainVm.Forge;
            var ev1 = new SidFontMutationEvent(
                DateTime.UtcNow,
                "gm_000",
                "Acoustic Grand Piano",
                "mid_long",
                SidFontMutationKind.CellImproved,
                null,
                0.250f,
                0.140f,
                "Improved cell",
                [
                    new SidFontTierDiff("1V", 0.250f, 0.140f, "improved"),
                    new SidFontTierDiff("2V", null, 0.120f, "new"),
                ],
                WorkerId: 0);

            var ev2 = new SidFontMutationEvent(
                DateTime.UtcNow,
                "gm_001",
                "Bright Acoustic Piano",
                "mid_long",
                SidFontMutationKind.CellImproved,
                null,
                0.300f,
                0.190f,
                "Improved cell 2",
                [
                    new SidFontTierDiff("1V", 0.300f, 0.190f, "improved"),
                    new SidFontTierDiff("2V", 0.180f, 0.180f, "kept"),
                ],
                WorkerId: 0);

            forge.HandleMutation(ev1);
            forge.HandleMutation(ev2);

            Assert.Equal(2, forge.FilteredMutationRows.Count);
            var row2 = forge.FilteredMutationRows[0];
            var row1 = forge.FilteredMutationRows[1];

            Assert.IsAssignableFrom<IImmutableSolidColorBrush>(row1.KindBrush);
            Assert.IsAssignableFrom<IImmutableSolidColorBrush>(row1.DeltaBrush);
            Assert.Same(row1.KindBrush, row2.KindBrush);
            Assert.Same(row1.DeltaBrush, row2.DeltaBrush);
            Assert.Same(row1.TierDiffs[0].ActionBrush, row2.TierDiffs[0].ActionBrush);
            Assert.IsAssignableFrom<IImmutableSolidColorBrush>(row2.TierDiffs[1].ActionBrush);
        }
        finally
        {
            mainVm.Shutdown();
        }
    }
}
