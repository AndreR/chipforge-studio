using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using ChipForge.Gui.Controls;
using SkiaSharp;
using Xunit;

namespace ChipForge.Gui.Tests.Headless;

public class VfdPerfBenchmarkTest
{
    private readonly ITestOutputHelper _out;
    public VfdPerfBenchmarkTest(ITestOutputHelper output) => _out = output;

    [Fact(Explicit = true)]
    [Trait("Category", "Benchmark")]
    public void MeasureVfdVsStandardRenderFps()
    {
        const int W = 1920, H = 920;
        using var surface = SKSurface.Create(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;

        // Build realistic 9-voice + 3-bus + Master + Roll(300 notes) + Spec(64 bins) ScopeFrame
        var samples = new float[256];
        for (int i = 0; i < samples.Length; i++) samples[i] = MathF.Sin(i * 0.15f) * 0.6f;

        var cells = new ScopeCell[13];
        double cw = (W - 48) / 3.0;
        double ch = 120;
        for (int i = 0; i < 9; i++)
        {
            int col = i / 3, row = i % 3;
            var fr = new Rect(12 + col * (cw + 12), 12 + row * (ch + 8), cw, ch);
            cells[i] = new ScopeCell
            {
                Frame = fr,
                Body = new Rect(fr.X + 2, fr.Y + 22, fr.Width - 4, fr.Height - 25),
                Color = VfdDisplayControl.VfdCyan,
                Samples = samples,
                Led = 1f,
                LedPos = new Point(fr.X + 12, fr.Y + 11),
                Highlight = true,
                VfdHeaderText = "LEAD_SAW_01",
                VfdHeaderColor = VfdDisplayControl.VfdCyan,
                VfdHeaderAnnunciators =
                [
                    new("FLT", true, VfdDisplayControl.VfdAmber),
                    new("TRI", false, VfdDisplayControl.VfdCyan),
                    new("SAW", true, VfdDisplayControl.VfdCyan),
                    new("PLS", false, VfdDisplayControl.VfdCyan),
                    new("NOI", false, VfdDisplayControl.VfdCyan),
                    new("SYN", false, VfdDisplayControl.VfdAmber),
                    new("RNG", false, VfdDisplayControl.VfdAmber),
                    new("MUTE", false, VfdDisplayControl.VfdRed),
                ],
                VfdSegPrefix = $"V{i + 1}",
                VfdSegText = "C#4",
                VfdSeg2Prefix = "INS",
                VfdSeg2Text = "03",
            };
        }
        for (int c = 0; c < 3; c++)
        {
            var fr = new Rect(12 + c * (cw + 12), 12 + 3 * (ch + 8), cw, ch);
            cells[9 + c] = new ScopeCell
            {
                Frame = fr,
                Body = new Rect(fr.X + 2, fr.Y + 22, fr.Width - 4, fr.Height - 25),
                Color = VfdDisplayControl.VfdCyan,
                Samples = samples,
                Led = 0.85f,
                LedPos = new Point(fr.X + 12, fr.Y + 11),
                Highlight = true,
                VfdHeaderText = $"SID {c + 1} BUS",
                VfdHeaderColor = VfdDisplayControl.VfdCyan,
                VfdHeaderAnnunciators = [new("POST-FLT", true, VfdDisplayControl.VfdAmber)],
                VfdRightReserved = 98f,
                VfdBusMeterLevel = 0.72f,
            };
        }
        var masterFr = new Rect(12, 560, 740, 210);
        cells[12] = new ScopeCell
        {
            Frame = masterFr,
            Body = new Rect(masterFr.X + 2, masterFr.Y + 22, masterFr.Width - 4, masterFr.Height - 25),
            Color = VfdDisplayControl.VfdCyan,
            Samples = samples,
            Led = 1f,
            LedPos = new Point(masterFr.X + 12, masterFr.Y + 11),
            Highlight = true,
            VfdHeaderText = "MASTER OUT",
            VfdHeaderColor = VfdDisplayControl.VfdCyan,
        };

        var rollRect = new Rect(764, 560, 620, 210);
        var specRect = new Rect(1396, 560, 512, 210);
        var notes = new RollNote[300];
        for (int i = 0; i < notes.Length; i++)
        {
            float x0 = (float)(rollRect.X + 4 + (i % 60) * 10);
            notes[i] = new RollNote(x0, x0 + 28, (float)(rollRect.Y + 28 + (i % 50) * 3.4f), VfdDisplayControl.VfdCyan, i % 12 == 0, (byte)(i % 3));
        }
        var bins = new float[64];
        var peaks = new float[64];
        for (int i = 0; i < 64; i++) { bins[i] = 0.65f; peaks[i] = 0.82f; }

        ScopeFrame MakeFrame(bool vfd) => new()
        {
            Bounds = new Rect(0, 0, W, H),
            Background = Color.Parse("#080B12"),
            CellBackground = Color.Parse("#0D121E"),
            Grid = Color.Parse("#192234"),
            Frame = Color.Parse("#26344E"),
            Accent = Color.Parse("#46FAE0"),
            Cells = cells,
            Groups = [],
            RollRect = rollRect,
            RollNotes = notes,
            PlayheadX = rollRect.X + 240,
            SpecRect = specRect,
            Bins = bins,
            SpecPeaks = peaks,
            SpecLow = VfdDisplayControl.VfdCyan,
            SpecHigh = VfdDisplayControl.VfdAmber,
            StageMode = true,
            EnhancedGlow = true,
            VfdMode = vfd,
            ChipCount = 3,
            MasterRms = 0.45f,
            MasterPeak = 0.78f,
        };

        var stdOp = new ScopeDrawOperation(MakeFrame(false));
        var vfdOp = new ScopeDrawOperation(MakeFrame(true));

        var noRollNoSpecFrame = new ScopeFrame
        {
            Bounds = new Rect(0, 0, W, H),
            Background = Color.Parse("#080B12"),
            CellBackground = Color.Parse("#0D121E"),
            Grid = Color.Parse("#192234"),
            Frame = Color.Parse("#26344E"),
            Accent = Color.Parse("#46FAE0"),
            Cells = cells,
            Groups = [],
            RollRect = rollRect,
            RollNotes = null,
            PlayheadX = rollRect.X + 240,
            SpecRect = specRect,
            Bins = null,
            SpecPeaks = null,
            SpecLow = VfdDisplayControl.VfdCyan,
            SpecHigh = VfdDisplayControl.VfdAmber,
            StageMode = true,
            EnhancedGlow = true,
            VfdMode = true,
            ChipCount = 3,
            MasterRms = 0.45f,
            MasterPeak = 0.78f,
        };
        var vfdHeadersOnlyOp = new ScopeDrawOperation(noRollNoSpecFrame);

        var noSpecFrame = new ScopeFrame
        {
            Bounds = noRollNoSpecFrame.Bounds,
            Background = noRollNoSpecFrame.Background,
            CellBackground = noRollNoSpecFrame.CellBackground,
            Grid = noRollNoSpecFrame.Grid,
            Frame = noRollNoSpecFrame.Frame,
            Accent = noRollNoSpecFrame.Accent,
            Cells = cells,
            Groups = [],
            RollRect = rollRect,
            RollNotes = notes,
            PlayheadX = rollRect.X + 240,
            SpecRect = specRect,
            Bins = null,
            SpecPeaks = null,
            SpecLow = noRollNoSpecFrame.SpecLow,
            SpecHigh = noRollNoSpecFrame.SpecHigh,
            StageMode = true,
            EnhancedGlow = true,
            VfdMode = true,
            ChipCount = 3,
            MasterRms = 0.45f,
            MasterPeak = 0.78f,
        };
        var vfdPlusRollOp = new ScopeDrawOperation(noSpecFrame);

        // Warmup
        stdOp.RenderSkia(canvas);
        vfdHeadersOnlyOp.RenderSkia(canvas);
        vfdPlusRollOp.RenderSkia(canvas);
        vfdOp.RenderSkia(canvas);
        VfdTelemetryBarControl.DrawTelemetryBar(canvas, new SKRect(0, 0, W, 28), "T021 $289", 1, "PAL 1X 50HZ", "9/9", true, "-5.4DB", 0.85f, false, 60, "120 BPM", false, true, "18.5/32.0K", 0, "54/312 17%", 0, null, "TESTSONG", "TESTER", "", 0, 0.0);

        const int frames = 60;
        var sw = Stopwatch.StartNew();
        for (int f = 0; f < frames; f++) stdOp.RenderSkia(canvas);
        sw.Stop();
        double stdMs = sw.Elapsed.TotalMilliseconds / frames;

        sw.Restart();
        for (int f = 0; f < frames; f++) vfdHeadersOnlyOp.RenderSkia(canvas);
        sw.Stop();
        double vfdHdrMs = sw.Elapsed.TotalMilliseconds / frames;

        sw.Restart();
        for (int f = 0; f < frames; f++) vfdPlusRollOp.RenderSkia(canvas);
        sw.Stop();
        double vfdRollMs = sw.Elapsed.TotalMilliseconds / frames;

        sw.Restart();
        for (int f = 0; f < frames; f++) vfdOp.RenderSkia(canvas);
        sw.Stop();
        double vfdScopeMs = sw.Elapsed.TotalMilliseconds / frames;

        sw.Restart();
        for (int f = 0; f < frames; f++)
            VfdTelemetryBarControl.DrawTelemetryBar(canvas, new SKRect(0, 0, W, 28), "T021 $289", 1, "PAL 1X 50HZ", "9/9", true, "-5.4DB", 0.85f, false, 60, "120 BPM", false, true, "18.5/32.0K", 0, "54/312 17%", 0, null, "TESTSONG", "TESTER", "", 0, 0.0);
        sw.Stop();
        double vfdBarMs = sw.Elapsed.TotalMilliseconds / frames;

        _out.WriteLine($"Standard Scope:     {stdMs:F2} ms/frame ({1000.0 / stdMs:F1} FPS)");
        _out.WriteLine($"VFD Headers Only:   {vfdHdrMs:F2} ms/frame");
        _out.WriteLine($"VFD + PianoRoll:    {vfdRollMs:F2} ms/frame (Roll delta: {vfdRollMs - vfdHdrMs:F2} ms)");
        _out.WriteLine($"VFD + Roll + Spec:  {vfdScopeMs:F2} ms/frame (Spec delta: {vfdScopeMs - vfdRollMs:F2} ms, {1000.0 / vfdScopeMs:F1} FPS)");
        _out.WriteLine($"VFD Telemetry:      {vfdBarMs:F2} ms/frame ({1000.0 / vfdBarMs:F1} FPS)");
        _out.WriteLine($"VFD Total:          {vfdScopeMs + vfdBarMs:F2} ms/frame ({1000.0 / (vfdScopeMs + vfdBarMs):F1} FPS)");
        Assert.True(stdMs > 0 && vfdScopeMs > 0 && vfdBarMs > 0);
    }

    [Fact]
    public void VfdDrawOp_RendersLitCyanAndAmberPixels()
    {
        // Verify VfdDrawOp actually renders lit cyan/amber pixels
        using var tubeSurf = SKSurface.Create(new SKImageInfo(600, 96, SKColorType.Rgba8888, SKAlphaType.Premul));
        var tubeOp = new VfdDisplayControl.VfdDrawOp(
            new Rect(0, 0, 600, 96),
            [new("SID1", true, VfdDisplayControl.VfdCyan)],
            [new("V1", "C#4", VfdDisplayControl.VfdCyan, 3)],
            "LP+BP ~7.3KHZ",
            VfdDisplayControl.VfdAmber,
            [new("CUTOFF", "$00|$FF", 16, 10, -1, VfdDisplayControl.VfdCyan, VfdDisplayControl.VfdCyan, VfdDisplayControl.VfdCyan, 16, 16, 1.0)],
            false);
        tubeOp.RenderSkia(tubeSurf.Canvas);
        tubeSurf.Flush();
        using var img = tubeSurf.Snapshot();
        using var bmp = SKBitmap.FromImage(img);
        int litPixels = 0;
        for (int y = 0; y < 96; y++)
            for (int x = 0; x < 600; x++)
            {
                var px = bmp.GetPixel(x, y);
                if (px.Green > 150 && (px.Blue > 150 || px.Red > 150)) litPixels++;
            }
        _out.WriteLine($"VfdDrawOp lit pixels: {litPixels}, bg={bmp.GetPixel(300, 48)}, ann={bmp.GetPixel(20, 15)}, bar={bmp.GetPixel(25, 69)}");
        Assert.True(litPixels > 200, $"Expected >200 lit VFD pixels, got {litPixels}");
    }
}
