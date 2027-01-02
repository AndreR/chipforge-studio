using ChipForge.Core;
using Xunit;

namespace ChipForge.Tests;

public sealed class NoteDelayPercussionTests
{
    private static MidiNoteRaw Perc(int startTick, int durTick, int pitch, int vel, int prog, int rawDrumNote) =>
        new(startTick, durTick, pitch, vel, prog, Cc7: 100, Cc11: 127, Cc1: 0, PitchBend: 0, RawDrumNote: rawDrumNote);

    [Fact]
    public void Quantizer_TripletPercussionRoll_PreservesNearUniformSubRowTiming()
    {
        // 4/4 at 105 BPM, PPQ=192, grid=24 (1/32 row = 71.4ms -> ~14.3 frames at 200Hz MS=4x).
        // 1/16-triplet roll: deltas = 36, 36 ticks = 1.5, 1.5 rows.
        int ppq = 192;
        int tempoUs = 571_429; // ~105 BPM
        int multispeed = 4;    // 200 Hz
        double grid = 24.0;
        double secPerRow = (grid / ppq) * (tempoUs / 1_000_000.0);
        double framesPerRow = secPerRow * GmPrograms.PalFps * multispeed;

        var drumTrack = new List<MidiNoteRaw>
        {
            Perc(0,  18, 60, 96, GmPrograms.PercWoodblock, 60),
            Perc(36, 18, 60, 96, GmPrograms.PercWoodblock, 60),
            Perc(72, 18, 60, 96, GmPrograms.PercWoodblock, 60),
        };

        var (events, _, _) = MidiParser.NormalizeAndQuantizeTracks(
            [drumTrack],
            grid: grid,
            division: ppq,
            tempos: [(0, tempoUs)],
            multispeed: multispeed,
            numSids: 3);

        Assert.Equal(3, events.Count);
        var ordered = events.OrderBy(e => e.R0).ThenBy(e => e.SubRowDelayFrames).ToList();

        Assert.Equal(0, ordered[0].R0);
        Assert.Equal(0, ordered[0].SubRowDelayFrames);
        Assert.Equal(1, ordered[1].R0);
        Assert.True(ordered[1].SubRowDelayFrames > 0, "Middle triplet hit must retain a nonzero sub-row frame delay");
        Assert.Equal(3, ordered[2].R0);
        Assert.Equal(0, ordered[2].SubRowDelayFrames);

        double f0 = ordered[0].R0 * framesPerRow + ordered[0].SubRowDelayFrames;
        double f1 = ordered[1].R0 * framesPerRow + ordered[1].SubRowDelayFrames;
        double f2 = ordered[2].R0 * framesPerRow + ordered[2].SubRowDelayFrames;
        double d1 = f1 - f0;
        double d2 = f2 - f1;
        Assert.True(Math.Abs(d1 - d2) <= 1.0, $"Triplet deltas should match within ±1 frame, got d1={d1:F2}, d2={d2:F2}");
    }

    [Fact]
    public void Quantizer_StraightGridPercussion_HasZeroSubRowDelay()
    {
        var drumTrack = new List<MidiNoteRaw>
        {
            Perc(0,   24, 36, 100, GmPrograms.PercTimpani, 36),
            Perc(48,  24, 38, 100, GmPrograms.PercSnare, 38),
            Perc(96,  24, 36, 100, GmPrograms.PercTimpani, 36),
            Perc(144, 24, 38, 100, GmPrograms.PercSnare, 38),
        };

        var (events, _, _) = MidiParser.NormalizeAndQuantizeTracks(
            [drumTrack],
            grid: 24.0,
            division: 192,
            tempos: [(0, 500_000)],
            multispeed: 4,
            numSids: 3);

        Assert.All(events, ev => Assert.Equal(0, ev.SubRowDelayFrames));
    }

    [Fact]
    public void QuantizedEvent_Clone_CopiesSubRowDelayFrames()
    {
        var ev = new QuantizedEvent { R0 = 4, R1 = 5, Pitch = 60, SubRowDelayFrames = 7 };
        var clone = ev.Clone();
        Assert.Equal(7, clone.SubRowDelayFrames);
    }

    [Fact]
    public void Quantizer_Stage2Percussion_EmitsCmdNoteDelayForTripletHit()
    {
        var melodyTrack = new List<MidiNoteRaw>
        {
            new(0, 192, 64, 96, 0, Cc7: 100, Cc11: 127, Cc1: 0, PitchBend: 0),
        };
        var drumTrack = new List<MidiNoteRaw>
        {
            Perc(0,  18, 60, 108, GmPrograms.PercWoodblock, 60),
            Perc(36, 18, 60, 108, GmPrograms.PercWoodblock, 60),
            Perc(72, 18, 60, 108, GmPrograms.PercWoodblock, 60),
        };
        var (events, _, maxRow) = MidiParser.NormalizeAndQuantizeTracks(
            [melodyTrack, drumTrack], grid: 24.0, division: 192, tempos: [(0, 571_429)], multispeed: 4, numSids: 3);

        var alloc = ChannelAllocator.AllocateChannels(
            events, totalRows: Math.Max(16, maxRow), numSids: 3, multispeed: 4, sidModel: "8580");

        var delayedCells = alloc.ChRows
            .SelectMany(col => col)
            .Where(r => r.Cmd == Gt2Constants.CmdNoteDelay && r.Data > 0)
            .ToList();
        Assert.NotEmpty(delayedCells);
    }

    [Fact]
    public void Quantizer_NegativePickupPercussion_DoesNotReceivePositiveSubRowDelay()
    {
        var drumTrack = new List<MidiNoteRaw>
        {
            Perc(10, 12, 60, 96, GmPrograms.PercWoodblock, 60),
            Perc(48, 12, 60, 96, GmPrograms.PercWoodblock, 60),
            Perc(96, 12, 60, 96, GmPrograms.PercWoodblock, 60),
            Perc(144, 12, 60, 96, GmPrograms.PercWoodblock, 60),
        };
        var (events, _, _) = MidiParser.NormalizeAndQuantizeTracks(
            [drumTrack], grid: 48.0, division: 192, tempos: [(0, 500_000)], multispeed: 4, numSids: 3);
        Assert.All(events, e => Assert.True(e.SubRowDelayFrames >= 0 && e.R0 >= 0));
    }

    [Fact]
    public void Quantizer_DistinctSubRowDelaysOnSameRow_BothSurviveDedup()
    {
        // Two woodblock hits inside row 0 at 0 and 18 ticks (grid=36 -> 0.0 and 0.5 rows).
        var drumTrack = new List<MidiNoteRaw>
        {
            Perc(0,  10, 60, 100, GmPrograms.PercWoodblock, 60),
            Perc(18, 10, 60, 80,  GmPrograms.PercWoodblock, 60),
        };
        var (events, _, _) = MidiParser.NormalizeAndQuantizeTracks(
            [drumTrack], grid: 36.0, division: 192, tempos: [(0, 500_000)], multispeed: 4, numSids: 3);

        var row0Hits = events.Where(e => e.R0 == 0).OrderBy(e => e.SubRowDelayFrames).ToList();
        Assert.Equal(2, row0Hits.Count);
        Assert.Equal(0, row0Hits[0].SubRowDelayFrames);
        Assert.True(row0Hits[1].SubRowDelayFrames > 0);
    }

    [Fact]
    public void Stage2Percussion_SoftTripletHit_PreservesBothNoteDelayAndBakedVelocity()
    {
        var melodyTrack = new List<MidiNoteRaw>
        {
            new(0, 192, 64, 96, 0, Cc7: 100, Cc11: 127, Cc1: 0, PitchBend: 0),
        };
        var drumTrack = new List<MidiNoteRaw>
        {
            Perc(0,  18, 60, 64, GmPrograms.PercWoodblock, 60),
            Perc(36, 18, 60, 64, GmPrograms.PercWoodblock, 60),
            Perc(72, 18, 60, 64, GmPrograms.PercWoodblock, 60),
        };
        var (events, _, maxRow) = MidiParser.NormalizeAndQuantizeTracks(
            [melodyTrack, drumTrack], grid: 24.0, division: 192, tempos: [(0, 571_429)], multispeed: 4, numSids: 3);

        var alloc = ChannelAllocator.AllocateChannels(
            events, totalRows: Math.Max(16, maxRow), numSids: 3, multispeed: 4, sidModel: "8580");

        var delayed = alloc.ChRows
            .SelectMany(col => col)
            .FirstOrDefault(r => r.Cmd == Gt2Constants.CmdNoteDelay && r.Data > 0);
        Assert.NotEqual(default, delayed);
        var inst = alloc.Instruments[delayed.Inst - 1];
        Assert.True(inst.BakedFromInstId > 0 || (inst.Sr >> 4) < 2,
            "Soft delayed drum hit should bake velocity FX into an instrument clone when base SR/AD allows it");
    }
}
