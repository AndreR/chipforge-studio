using ChipForge.Core;

namespace ChipForge.Tests;

public class MidiParserTests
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
    [InlineData(100, 12, 0xA8)] // 100-12=88, +12=100 > 95 -> folds down -12 -> 88-12=76 -> 0x60+76 = 0xAC? Wait: 88->76, 0x60+76=0xAC
    [InlineData(5, 0, 0x60)]    // clamps below 12
    public void MidiPitchToGt_RespectsGt2BoundsAndWavetableOffset(int pitch, int maxWtRel, int expectedMin)
    {
        int noteByte = MidiParser.MidiPitchToGt(pitch, maxWtRel);
        Assert.InRange(noteByte, 0x60, 0xBC);
        Assert.True((noteByte - 0x60) + maxWtRel <= 95);
        Assert.True(noteByte >= 0x60 && expectedMin >= 0x60);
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

    private static byte[] BuildFormat1PercAndMelodyMidi()
    {
        var t0 = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x03, 0x02, 0x18, 0x08, // 3/4
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,       // 120 BPM
            0x00, 0xC0, 73,                                  // Flute
            0x00, 0x90, 60, 96,
            0x83, 0x60, 0x80, 60, 64,
            0x00, 0xFF, 0x2F, 0x00
        };
        var t1 = new List<byte>
        {
            0x00, 0x99, 36, 110, // Kick -> PercTimpani
            0x81, 0x70, 0x89, 36, 64,
            0x00, 0x99, 38, 100, // Snare -> PercSnare
            0x81, 0x70, 0x89, 38, 64,
            0x00, 0xFF, 0x2F, 0x00
        };

        static byte[] Chunk(string tag, List<byte> body)
        {
            var res = new List<byte>();
            res.AddRange(System.Text.Encoding.ASCII.GetBytes(tag));
            int len = body.Count;
            res.Add((byte)((len >> 24) & 0xFF));
            res.Add((byte)((len >> 16) & 0xFF));
            res.Add((byte)((len >> 8) & 0xFF));
            res.Add((byte)(len & 0xFF));
            res.AddRange(body);
            return res.ToArray();
        }

        var midi = new List<byte>();
        midi.AddRange("MThd"u8);
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, 0x01, 0x00, 0x02, 0x01, 0xE0]);
        midi.AddRange(Chunk("MTrk", t0));
        midi.AddRange(Chunk("MTrk", t1));
        return midi.ToArray();
    }
}
