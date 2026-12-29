using ChipForge.Core;
using ChipForge.Core.Accompaniment;
using Xunit;

namespace ChipForge.Tests;

public class CoreParityTests
{
    [Fact]
    public void PyMath_MatchesPythonSemantics()
    {
        Assert.Equal(11, MusicMath.Mod(-1, 12));
        Assert.Equal(0, MusicMath.Mod(-12, 12));
        Assert.Equal(5, MusicMath.Mod(5, 12));
        Assert.Equal(-2, MusicMath.FloorDiv(-3, 2));
        Assert.Equal(2, MusicMath.RoundToInt(2.5));
        Assert.Equal(4, MusicMath.RoundToInt(3.5));
    }

    [Fact]
    public void AccompanimentRegistry_SupportsBuiltInAndCustomStyles()
    {
        var reg = AccompanimentStyleRegistry.CreateDefault();
        Assert.Contains(reg.Styles, s => s.Id == "none");
        Assert.Contains(reg.Styles, s => s.Id == "bordun");
        Assert.Contains(reg.Styles, s => s.Id == "discantus");
        Assert.Contains(reg.Styles, s => s.Id == "estampie");
        Assert.Contains(reg.Styles, s => s.Id == "organum");
        Assert.Contains(reg.Styles, s => s.Id == "arpeggio");

        var custom = new DummyTestStyle();
        reg.Register(custom);
        Assert.Same(custom, reg.Find("dummy"));
    }

    [Fact]
    public unsafe void NativeDsp_SynthesizesAndOptimizesFromCSharp()
    {
        Assert.True(NativeDsp.IsAvailable(), "chipforge_dsp.dll should load cleanly via P/Invoke");
        Assert.Equal(1u, NativeDsp.chipforge_dsp_version());

        var genome = new NativeSidGenome
        {
            Ad = 0x09,
            Sr = 0xA6,
            GateTimer = 0x02,
            FirstWave = 0x09,
            WtLen = 1,
            WtLoop = -1,
            PtInit = 0x0800,
            PtLfoTicks = 28,
            PtLfoSpeed = 10,
            VibCmp = 4,
            VibShift = 4,
            RingModRatio = 1.498f,
            MaxGateSec = 0.5f,
            DurRows = 8,
        };
        genome.WtWave[0] = 0x41;
        genome.WtNote[0] = 0x00;

        var filter = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = 0x90,
            FiltCutoff = 0x60,
            FiltRes = 2,
            FiltVoiceMask = 0x03,
        };

        float[] buf = new float[22050];
        fixed (float* pBuf = buf)
        {
            nuint written = NativeDsp.chipforge_synth_genome(
                in genome, in filter, 60, 0.4f, 1.0f, 1, 22050, 0, 1, 1, pBuf, (nuint)buf.Length, out float peak);
            Assert.True(written > 1000);
            Assert.True(peak > 0.1f);
            float maxAmp = buf.Take((int)written).Max(x => Math.Abs(x));
            Assert.True(maxAmp > 0.05f);
        }
    }

    [Fact]
    public void Pipeline_ConvertsSyntheticMidi_WithArpeggioAndMedievalStyles()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "chipforge_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            string midPath = Path.Combine(tmpDir, "test_melody.mid");
            File.WriteAllBytes(midPath, BuildSimpleTestMidi());

            var pipeline = new ConversionPipeline();
            foreach (string style in new[] { "none", "bordun", "discantus", "estampie", "organum", "arpeggio" })
            {
                string sngOut = Path.Combine(tmpDir, $"out_{style}.sng");
                var res = pipeline.Convert(new ConversionOptions
                {
                    MidiPath = midPath,
                    SngPath = sngOut,
                    Accompany = style == "none" ? AccompanimentMode.Off : AccompanimentMode.On,
                    AccompanyStyle = style,
                    FidelityReport = true,
                }, ct: TestContext.Current.CancellationToken);

                Assert.True(File.Exists(res.SngPath));
                byte[] bytes = File.ReadAllBytes(res.SngPath);
                Assert.True(bytes.Length > 100);
                Assert.Equal("GTS5", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
                Assert.NotNull(res.FidelityReport);
            }

            // Also verify 2-SID (6-voice) and 3-SID (9-voice) conversion
            foreach (int numSids in new[] { 2, 3 })
            {
                string sngMulti = Path.Combine(tmpDir, $"out_{numSids}sid.sng");
                var resM = pipeline.Convert(new ConversionOptions
                {
                    MidiPath = midPath,
                    SngPath = sngMulti,
                    NumSids = numSids,
                    SidModel = SidChipModel.Mos8580,
                    Accompany = AccompanimentMode.On,
                    AccompanyStyle = "discantus",
                }, ct: TestContext.Current.CancellationToken);
                Assert.True(File.Exists(resM.SngPath));
                Assert.Equal("GTS5", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(resM.SngPath), 0, 4));
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static byte[] BuildSimpleTestMidi()
    {
        var trk = new List<byte>();
        void AddVarLen(int v)
        {
            var stack = new Stack<byte>();
            stack.Push((byte)(v & 0x7F));
            while ((v >>= 7) > 0) stack.Push((byte)((v & 0x7F) | 0x80));
            while (stack.Count > 0) trk.Add(stack.Pop());
        }

        // Tempo 120 BPM (500000 us)
        trk.AddRange([0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20]);
        // Program 73 (Flute) on Ch 0
        trk.AddRange([0x00, 0xC0, 73]);
        int[] notes = [60, 62, 64, 65, 67, 65, 64, 62, 60];
        foreach (int n in notes)
        {
            AddVarLen(0); trk.AddRange([0x90, (byte)n, 96]);
            AddVarLen(480); trk.AddRange([0x80, (byte)n, 64]);
        }
        trk.AddRange([0x00, 0xFF, 0x2F, 0x00]);

        var midi = new List<byte>();
        midi.AddRange("MThd"u8);
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x01, 0x01, 0xE0]); // div 480
        midi.AddRange("MTrk"u8);
        int len = trk.Count;
        midi.Add((byte)((len >> 24) & 0xFF));
        midi.Add((byte)((len >> 16) & 0xFF));
        midi.Add((byte)((len >> 8) & 0xFF));
        midi.Add((byte)(len & 0xFF));
        midi.AddRange(trk);
        return midi.ToArray();
    }

    [Fact]
    public void Pipeline_FidelityReport_UsesMutableArrangementNoteOns()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "chipforge_fid_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            string midPath = Path.Combine(tmpDir, "test_melody.mid");
            File.WriteAllBytes(midPath, BuildSimpleTestMidi()); // 9 melodic notes

            var pipeline = new ConversionPipeline();

            var emptyArr = MutableArrangementData.CreateDefault(numChannels: 3, bars: 1, patternLen: 16);
            var emptyRes = pipeline.Convert(new ConversionOptions
            {
                MidiPath = midPath,
                SngPath = Path.Combine(tmpDir, "empty_arr.sng"),
                Accompany = AccompanimentMode.Off,
                AccompanyStyle = "none",
                FidelityReport = true,
                MutableArrangement = emptyArr,
            }, ct: TestContext.Current.CancellationToken);
            Assert.NotNull(emptyRes.FidelityReport);
            Assert.Equal(0.0, emptyRes.FidelityReport.NoteRetention, precision: 6);

            var partialArr = MutableArrangementData.CreateDefault(numChannels: 3, bars: 1, patternLen: 16);
            var ch0Rows = partialArr.Patterns[0].ToTrackerRows();
            ch0Rows[0] = new TrackerRow { Note = 0x80, Inst = 1 };
            ch0Rows[4] = new TrackerRow { Note = 0x82 }; // inherits Inst 1
            ch0Rows[8] = new TrackerRow { Note = 0x84, Inst = 1 };
            partialArr.Patterns[0] = MutablePatternData.FromTrackerRows(ch0Rows);

            var partialRes = pipeline.Convert(new ConversionOptions
            {
                MidiPath = midPath,
                SngPath = Path.Combine(tmpDir, "partial_arr.sng"),
                Accompany = AccompanimentMode.Off,
                AccompanyStyle = "none",
                FidelityReport = true,
                MutableArrangement = partialArr,
            }, ct: TestContext.Current.CancellationToken);
            Assert.NotNull(partialRes.FidelityReport);
            Assert.Equal(3.0 / 9.0, partialRes.FidelityReport.NoteRetention, precision: 6);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ChannelAllocator_PlacedSourceCount_WeightsPadChordBundles()
    {
        var chordEv = new QuantizedEvent
        {
            Id = 0,
            R0 = 0,
            R1 = 16,
            Pitch = 60,
            Vel = 100,
            Dyn = 1.0,
            Prog = 48,
            Progs = [48],
            Trk = 0,
            Prio = 4,
            PadChordIvs = [0, 4, 7],
        };

        var alloc = ChannelAllocator.AllocateThreeChannels(
            [chordEv],
            totalRows: 32,
            autotune: false,
            secPerRow: 0.125,
            sidModel: "8580",
            barRows: 16,
            numSids: 1,
            returnSounding: false);

        Assert.Equal(3, alloc.PlacedSourceMelodicCount);
        Assert.Equal(0, alloc.PlacedSourceDrumCount);
    }

    private sealed class DummyTestStyle : IAccompanimentStyle
    {
        public string Id => "dummy";
        public string DisplayName => "Dummy";
        public string Description => "Test";
        public double ScoreSuitability(AccompanimentContext context) => 0.0;
        public AccompanimentResult Generate(AccompanimentContext context) => new()
        {
            Events = [.. context.Events.Select(e => e.Clone())],
            ResolvedStyleId = Id,
            TotalRows = context.TotalRows,
        };
    }
}
