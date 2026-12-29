using ChipForge.Core;

namespace ChipForge.Tests;

public class MidiParserTests
{
    [Fact]
    public void EmbeddedLoudnessProfiles_LoadBoth8580And6581FromResources()
    {
        var p8580 = MidiParser.GetLoudnessProfile("8580");
        var p6581 = MidiParser.GetLoudnessProfile("6581");

        Assert.True(p8580.Count >= 71, $"Expected >= 71 8580 entries, got {p8580.Count}");
        Assert.True(p6581.Count >= 71, $"Expected >= 71 6581 entries, got {p6581.Count}");
        Assert.True(MidiParser.GetInstLufs(1, 60, profileDict: p8580) > -35.0);
        Assert.True(MidiParser.GetInstLufs(1, 60, profileDict: p6581) > -35.0);
    }

    [Theory]
    [InlineData(12, 0, 0x60)]
    [InlineData(60, 0, 0x90)]
    [InlineData(104, 0, 0xBC)]
    [InlineData(100, 12, 0xAC)] // 100-12=88, +12=100 > 95 -> folds down -12 -> 88-12=76 -> 0x60+76 = 0xAC
    [InlineData(5, 0, 0x60)]    // clamps below 12
    public void MidiPitchToGt_RespectsGt2BoundsAndWavetableOffset(int pitch, int maxWtRel, int expectedNote)
    {
        int noteByte = MidiParser.MidiPitchToGt(pitch, maxWtRel);
        Assert.InRange(noteByte, 0x60, 0xBC);
        Assert.True((noteByte - 0x60) + maxWtRel <= 95);
        Assert.Equal(expectedNote, noteByte);
    }

    [Fact]
    public void ParseMidiFull_HandlesFormat1_AndChannel9Percussion()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"m2s_mp_{Guid.NewGuid():N}.mid");
        try
        {
            File.WriteAllBytes(tmp, BuildFormat1PercAndMelodyMidi());
            var parsed = MidiParser.ParseMidiFull(tmp, out var trackPan);

            Assert.Equal(480, parsed.Division);
            Assert.Equal((3, 4), parsed.Metadata.TimeSig);
            Assert.True(parsed.Metadata.HasExplicitTs);
            Assert.Equal(2, parsed.Tracks.Count);
            Assert.Contains(parsed.Tracks[1], n => n.Program == GmPrograms.PercSnare);
            Assert.Contains(parsed.Tracks[1], n => n.Program == GmPrograms.PercTimpani);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    [Fact]
    public void NormalizeAndQuantizeTracks_QuantizesAndDetectsGrid()
    {
        var trk = new List<MidiNoteRaw>
        {
            new(0, 480, 60, 96, 73, 100, 127, 0, 0),
            new(480, 480, 64, 90, 73, 100, 127, 0, 0),
            new(960, 480, 67, 100, 73, 100, 127, 0, 0),
        };
        double grid = MidiParser.DetectOptimalGrid([trk], 480, 120.0, multispeed: 1);
        Assert.True(grid > 0);

        var (events, minT, maxRow) = MidiParser.NormalizeAndQuantizeTracks([trk], grid, 480);
        Assert.Equal(0, minT);
        Assert.Equal(3, events.Count);
        Assert.True(maxRow > events[^1].R1);
    }

    [Fact]
    public void ParseMidiFull_RejectsTruncatedNonMthdAndBadHeaderLength()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"m2s_bad_{Guid.NewGuid():N}.mid");
        try
        {
            // Too short (< 14 bytes)
            File.WriteAllBytes(tmp, [0x4D, 0x54, 0x68, 0x64, 0, 0, 0, 6]);
            Assert.Throws<InvalidDataException>(() => MidiParser.ParseMidiFull(tmp));

            // Non-MThd magic
            File.WriteAllBytes(tmp, [0x52, 0x49, 0x46, 0x46, 0, 0, 0, 6, 0, 0, 0, 1, 0x01, 0xE0]);
            Assert.Throws<InvalidDataException>(() => MidiParser.ParseMidiFull(tmp));

            // Header length < 6
            File.WriteAllBytes(tmp, [0x4D, 0x54, 0x68, 0x64, 0, 0, 0, 4, 0, 0, 0, 1, 0x01, 0xE0]);
            Assert.Throws<InvalidDataException>(() => MidiParser.ParseMidiFull(tmp));

            // Header length exceeding file size
            File.WriteAllBytes(tmp, [0x4D, 0x54, 0x68, 0x64, 0, 0, 0, 20, 0, 0, 0, 1, 0x01, 0xE0]);
            Assert.Throws<InvalidDataException>(() => MidiParser.ParseMidiFull(tmp));
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    [Fact]
    public void ParseMidiFull_HandlesRunningStatus_SysExAndUnknownChunk()
    {
        byte[] trk =
        [
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20, // 120 BPM
            // SysEx message (F0 len=3 bytes 7E 7F 09 F7) -> must be skipped cleanly and reset running status
            0x00, 0xF0, 0x04, 0x7E, 0x7F, 0x09, 0xF7,
            // Program change ch 0 -> 73
            0x00, 0xC0, 73,
            // Running status NoteOn ch 0: C4 then E4 then NoteOff via vel=0 without repeating 0x90
            0x00, 0x90, 60, 100,
            0x83, 0x60, 60, 0,   // tick 480: C4 off via running status 0x90 vel 0
            0x00, 64, 92,        // tick 480: E4 on via running status 0x90
            0x83, 0x60, 64, 0,   // tick 960: E4 off via running status 0x90 vel 0
            0x00, 0xFF, 0x2F, 0x00,
        ];

        // Build SMF declaring 2 chunks: 1 unknown "JUNK" chunk + 1 valid MTrk chunk
        byte[] header = [0x00, 0x01, 0x00, 0x02, 0x01, 0xE0];
        var smf = new List<byte>();
        smf.AddRange(TestMidiBuilder.MakeChunk("MThd", header));
        smf.AddRange(TestMidiBuilder.MakeChunk("JUNK", [0xDE, 0xAD, 0xBE, 0xEF]));
        smf.AddRange(TestMidiBuilder.MakeChunk("MTrk", trk));

        string tmp = Path.Combine(Path.GetTempPath(), $"m2s_rs_{Guid.NewGuid():N}.mid");
        try
        {
            File.WriteAllBytes(tmp, [.. smf]);
            ParsedMidi parsed = MidiParser.ParseMidiFull(tmp);
            Assert.Single(parsed.Tracks);
            Assert.Equal(2, parsed.Tracks[0].Count);
            Assert.Equal(60, parsed.Tracks[0][0].Pitch);
            Assert.Equal(0, parsed.Tracks[0][0].StartTick);
            Assert.Equal(480, parsed.Tracks[0][0].DurTick);
            Assert.Equal(64, parsed.Tracks[0][1].Pitch);
            Assert.Equal(480, parsed.Tracks[0][1].StartTick);
            Assert.Equal(480, parsed.Tracks[0][1].DurTick);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    [Fact]
    public void DetectOptimalGrid_HandlesEmptyTripletsSlow32ndAndFastTempoInputs()
    {
        // Empty tracks -> default 16th grid (480 / 4 = 120)
        double emptyGrid = MidiParser.DetectOptimalGrid([], division: 480, mainBpm: 120.0, multispeed: 1, maxRows: null, out bool isFloatEmpty);
        Assert.Equal(120.0, emptyGrid, precision: 6);
        Assert.False(isFloatEmpty);

        // Triplet-dominated track (12 IOIs of 480/3 = 160 ticks) -> triplet grid (480 / 6 = 80)
        var tripletTrack = new List<MidiNoteRaw>();
        for (int i = 0; i < 12; i++)
            tripletTrack.Add(new MidiNoteRaw(i * 160, 140, 60 + (i % 5), 96, 73, 100, 127, 0, 0));
        double tripGrid = MidiParser.DetectOptimalGrid([tripletTrack], division: 480, mainBpm: 120.0);
        Assert.Equal(80.0, tripGrid, precision: 6);

        // Slow tempo (<= 96 BPM) with >= 5 32nd-note IOIs (60 ticks at 480) -> 32nd grid (480 / 8 = 60)
        var slow32Track = new List<MidiNoteRaw>();
        for (int i = 0; i < 8; i++)
            slow32Track.Add(new MidiNoteRaw(i * 60, 55, 62, 90, 73, 100, 127, 0, 0));
        double slowGrid = MidiParser.DetectOptimalGrid([slow32Track], division: 480, mainBpm: 80.0);
        Assert.Equal(60.0, slowGrid, precision: 6);

        // Fast tempo (>= 165 BPM) with quarter/eighth durations -> coarsens to 8th grid (480 / 2 = 240)
        var fastTrack = new List<MidiNoteRaw>();
        for (int i = 0; i < 6; i++)
            fastTrack.Add(new MidiNoteRaw(i * 240, 240, 64, 96, 73, 100, 127, 0, 0));
        double fastGrid = MidiParser.DetectOptimalGrid([fastTrack], division: 480, mainBpm: 180.0);
        Assert.Equal(240.0, fastGrid, precision: 6);
    }

    [Fact]
    public void GetInstLufs_AndQuantizeDurationToMusicalBin_HandleFallbacksAndAnchors()
    {
        var customProfile = new Dictionary<string, LoudnessProfileEntry>
        {
            ["10"] = new()
            {
                AvgSustainLufs = -20.0,
                PitchAnchors =
                [
                    [48.0, -24.0],
                    [72.0, -16.0],
                ],
            },
            ["11"] = new()
            {
                AvgSustainLufs = -19.5,
                PitchAnchors = [[60.0, -18.0]],
            },
            ["12"] = new()
            {
                AvgSustainLufs = -21.0,
            },
        };

        // Missing instrument -> -26.0 default
        Assert.Equal(-26.0, MidiParser.GetInstLufs(999, 60, customProfile), precision: 6);
        // Null pitch -> AvgSustainLufs
        Assert.Equal(-20.0, MidiParser.GetInstLufs(10, null, customProfile), precision: 6);
        // Midpoint interpolation (60 halfway between 48 and 72 -> -20.0)
        Assert.Equal(-20.0, MidiParser.GetInstLufs(10, 60, customProfile), precision: 6);
        // Clamped extrapolation below min anchor (t clamped to -1.0 -> -24 + (-1)*8 = -32)
        Assert.Equal(-32.0, MidiParser.GetInstLufs(10, 0, customProfile), precision: 6);
        // Clamped extrapolation above max anchor (t clamped to 2.0 -> -24 + 2*8 = -8)
        Assert.Equal(-8.0, MidiParser.GetInstLufs(10, 120, customProfile), precision: 6);
        // Single anchor / no anchor fallbacks
        Assert.Equal(-18.0, MidiParser.GetInstLufs(11, 72, customProfile), precision: 6);
        Assert.Equal(-21.0, MidiParser.GetInstLufs(12, 60, customProfile), precision: 6);

        // QuantizeDurationToMusicalBin
        Assert.Equal(8, MidiParser.QuantizeDurationToMusicalBin(durRows: 3, secPerRow: 0.125));
        Assert.Equal(1, MidiParser.QuantizeDurationToMusicalBin(durRows: 0));
        Assert.Equal(1, MidiParser.QuantizeDurationToMusicalBin(durRows: 1));
        Assert.Equal(4, MidiParser.QuantizeDurationToMusicalBin(durRows: 4));
        Assert.Equal(8, MidiParser.QuantizeDurationToMusicalBin(durRows: 7));
        Assert.Equal(16, MidiParser.QuantizeDurationToMusicalBin(durRows: 15));
    }

    private static byte[] BuildFormat1PercAndMelodyMidi()
    {
        byte[] t0 =
        [
            0x00, 0xFF, 0x58, 0x04, 0x03, 0x02, 0x18, 0x08, // 3/4
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,       // 120 BPM
            0x00, 0xC0, 73,                                  // Flute
            0x00, 0x90, 60, 96,
            0x83, 0x60, 0x80, 60, 64,
            0x00, 0xFF, 0x2F, 0x00,
        ];
        byte[] t1 =
        [
            0x00, 0x99, 36, 110, // Kick -> PercTimpani
            0x81, 0x70, 0x89, 36, 64,
            0x00, 0x99, 38, 100, // Snare -> PercSnare
            0x81, 0x70, 0x89, 38, 64,
            0x00, 0xFF, 0x2F, 0x00,
        ];

        return TestMidiBuilder.BuildSmf(format: 1, division: 480, t0, t1);
    }
}
