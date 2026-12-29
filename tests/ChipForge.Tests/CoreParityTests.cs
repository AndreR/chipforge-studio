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
    public void Pipeline_ConvertsSyntheticMidi_WithArpeggioAndMedievalStyles()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "chipforge_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            string midPath = Path.Combine(tmpDir, "test_melody.mid");
            byte[] melodyMidi = TestMidiBuilder.BuildSimpleMelody(
                [60, 62, 64, 65, 67, 65, 64, 62, 60],
                program: 73,
                velocity: 96,
                noteDurTicks: 480,
                noteOffVelocity: 64);
            File.WriteAllBytes(midPath, melodyMidi);

            var pipeline = new ConversionPipeline();
            int? noneNoteCount = null;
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
                Assert.Equal(style, res.ResolvedAccompanyStyle);
                byte[] bytes = File.ReadAllBytes(res.SngPath);
                Assert.Equal("GTS5", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
                Assert.NotNull(res.FidelityReport);

                ParsedSngSong parsed = SngReader.ReadBytes(bytes);
                Assert.Equal(1, parsed.NumSids);
                Assert.Equal(3, parsed.ExpandedRows.Length);
                Assert.True(parsed.TotalRows > 0);
                int activeVoices = parsed.ExpandedRows.Count(col =>
                    col.Any(r => r.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax));
                int noteCount = parsed.ExpandedRows.Sum(col =>
                    col.Count(r => r.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax));
                if (style == "none")
                {
                    noneNoteCount = noteCount;
                    Assert.True(activeVoices >= 1);
                }
                else
                {
                    Assert.True(activeVoices > 1, $"Expected accompaniment style '{style}' to emit notes on >1 voice, got {activeVoices}.");
                    Assert.True(noteCount > noneNoteCount!.Value,
                        $"Expected accompaniment style '{style}' to emit more notes than 'none' ({noteCount} vs {noneNoteCount.Value}).");
                }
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
                Assert.Equal("discantus", resM.ResolvedAccompanyStyle);
                byte[] multiBytes = File.ReadAllBytes(resM.SngPath);
                Assert.Equal("GTS5", System.Text.Encoding.ASCII.GetString(multiBytes, 0, 4));

                ParsedSngSong parsedM = SngReader.ReadBytes(multiBytes);
                Assert.Equal(numSids, parsedM.NumSids);
                Assert.Equal(numSids * 3, parsedM.ExpandedRows.Length);
                int activeMultiVoices = parsedM.ExpandedRows.Count(col =>
                    col.Any(r => r.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax));
                Assert.True(activeMultiVoices > 1, $"Expected {numSids}-SID conversion with discantus to populate >1 voice, got {activeMultiVoices}.");
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Pipeline_FidelityReport_UsesMutableArrangementNoteOns()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "chipforge_fid_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            string midPath = Path.Combine(tmpDir, "test_melody.mid");
            File.WriteAllBytes(midPath, TestMidiBuilder.BuildSimpleMelody(
                [60, 62, 64, 65, 67, 65, 64, 62, 60],
                program: 73,
                velocity: 96,
                noteDurTicks: 480,
                noteOffVelocity: 64)); // 9 melodic notes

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
