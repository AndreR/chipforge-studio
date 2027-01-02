using ChipForge.Core;
using ChipForge.Core.Accompaniment;
using Xunit;

namespace ChipForge.Tests;

public sealed class ArpeggioPolicyTests
{
    [Theory]
    [InlineData("auto", ArpeggioPolicy.Auto)]
    [InlineData("classic", ArpeggioPolicy.ClassicC64)]
    [InlineData("piano", ArpeggioPolicy.PianoNatural)]
    [InlineData("roll", ArpeggioPolicy.RollOnly)]
    [InlineData("off", ArpeggioPolicy.Off)]
    public void OptionEnumExtensions_ArpeggioPolicy_RoundTrips(string cli, ArpeggioPolicy expected)
    {
        Assert.Equal(expected, OptionEnumExtensions.ParseArpeggioPolicy(cli));
        Assert.Equal(cli, expected.ToCliString());
    }

    [Fact]
    public void ArpeggioStyle_HonorsPianoRollAndOffPolicies()
    {
        var melody = new List<QuantizedEvent>
        {
            new() { R0 = 0, R1 = 8, Pitch = 72, Vel = 80, Dyn = 0.70, Prog = 0, Progs = [0], Trk = 0 },
            new() { R0 = 8, R1 = 16, Pitch = 74, Vel = 82, Dyn = 0.72, Prog = 0, Progs = [0], Trk = 0 },
        };

        AccompanimentResult Run(ArpeggioPolicy policy) => new ArpeggioStyle().Generate(new AccompanimentContext
        {
            Events = melody.Select(e => e.Clone()).ToList(),
            TotalRows = 16,
            Division = 480,
            Grid = 120,
            MidiPath = "",
            Metadata = new MidiMetadata(),
            NumSids = 1,
            Force = true,
            BarRows = 16,
            BeatRows = 4,
            ArpeggioPolicy = policy,
        });

        var classic = Run(ArpeggioPolicy.ClassicC64).Events.Where(e => e.Trk == 98).ToList();
        var piano = Run(ArpeggioPolicy.PianoNatural).Events.Where(e => e.Trk == 98).ToList();
        var roll = Run(ArpeggioPolicy.RollOnly).Events.Where(e => e.Trk == 98).ToList();
        var off = Run(ArpeggioPolicy.Off).Events.Where(e => e.Trk == 98).ToList();

        Assert.NotEmpty(classic);
        Assert.NotEmpty(piano);
        Assert.True(classic.Count >= piano.Count, "Classic C64 arp should be at least as dense as natural piano arp");
        Assert.Contains(piano, e => e.Legato);
        Assert.Equal(3, roll.Count);
        Assert.All(roll, e => Assert.NotNull(e.RollStepFrames));
        Assert.Empty(off);
    }

    [Fact]
    public void ChannelAllocator_OffPolicy_EmitsNoChordArpeggioInstruments()
    {
        var events = new List<QuantizedEvent>
        {
            new() { R0 = 0, R1 = 8, Pitch = 76, Vel = 96, Dyn = 0.9, Prog = 0, Progs = [0], Trk = 0, Prio = 10 },
            new() { R0 = 0, R1 = 8, Pitch = 60, Vel = 80, Dyn = 0.75, Prog = 24, Progs = [24], Trk = 1, Prio = 5 },
            new() { R0 = 0, R1 = 8, Pitch = 64, Vel = 80, Dyn = 0.75, Prog = 24, Progs = [24], Trk = 1, Prio = 5 },
            new() { R0 = 0, R1 = 8, Pitch = 67, Vel = 80, Dyn = 0.75, Prog = 24, Progs = [24], Trk = 1, Prio = 5 },
            new() { R0 = 0, R1 = 8, Pitch = 48, Vel = 92, Dyn = 0.85, Prog = 32, Progs = [32], Trk = 2, Prio = 8 },
        };

        var alloc = ChannelAllocator.AllocateChannels(
            events, totalRows: 12, numSids: 1, arpeggioPolicy: ArpeggioPolicy.Off);

        var usedInstIds = alloc.ChRows
            .SelectMany(col => col)
            .Where(r => r.Inst > 0)
            .Select(r => (int)r.Inst)
            .Distinct()
            .ToList();
        Assert.DoesNotContain(usedInstIds, id => id >= 1 && id <= alloc.Instruments.Count && alloc.Instruments[id - 1].IsChord);
    }

    [Fact]
    public void ChannelAllocator_RollOnly_DoesNotEmitUnrolledChordArpeggios()
    {
        var events = new List<QuantizedEvent>
        {
            new() { R0 = 0, R1 = 8, Pitch = 76, Vel = 96, Dyn = 0.9, Prog = 0, Progs = [0], Trk = 0, Prio = 10 },
            new() { R0 = 0, R1 = 8, Pitch = 60, Vel = 80, Dyn = 0.75, Prog = 24, Progs = [24], Trk = 1, Prio = 5 },
            new() { R0 = 0, R1 = 8, Pitch = 64, Vel = 80, Dyn = 0.75, Prog = 24, Progs = [24], Trk = 1, Prio = 5 },
            new() { R0 = 0, R1 = 8, Pitch = 67, Vel = 80, Dyn = 0.75, Prog = 24, Progs = [24], Trk = 1, Prio = 5 },
            new() { R0 = 0, R1 = 8, Pitch = 48, Vel = 92, Dyn = 0.85, Prog = 32, Progs = [32], Trk = 2, Prio = 8 },
        };

        var alloc = ChannelAllocator.AllocateChannels(
            events, totalRows: 12, numSids: 1, arpeggioPolicy: ArpeggioPolicy.RollOnly);

        var usedInstIds = alloc.ChRows
            .SelectMany(col => col)
            .Where(r => r.Inst > 0)
            .Select(r => (int)r.Inst)
            .Distinct()
            .ToList();
        Assert.DoesNotContain(usedInstIds, id => id >= 1 && id <= alloc.Instruments.Count && alloc.Instruments[id - 1].IsChord);
    }

    [Fact]
    public void ChannelAllocator_PianoNaturalWithoutAutotune_DoesNotFallbackToLoopingClassicChord()
    {
        var events = new List<QuantizedEvent>
        {
            new() { R0 = 0, R1 = 8, Pitch = 76, Vel = 96, Dyn = 0.9, Prog = 0, Progs = [0], Trk = 0, Prio = 10 },
            new() { R0 = 0, R1 = 8, Pitch = 60, Vel = 70, Dyn = 0.65, Prog = 0, Progs = [0], Trk = 1, Prio = 5 },
            new() { R0 = 0, R1 = 8, Pitch = 64, Vel = 70, Dyn = 0.65, Prog = 0, Progs = [0], Trk = 1, Prio = 5 },
            new() { R0 = 0, R1 = 8, Pitch = 67, Vel = 70, Dyn = 0.65, Prog = 0, Progs = [0], Trk = 1, Prio = 5 },
            new() { R0 = 0, R1 = 8, Pitch = 48, Vel = 92, Dyn = 0.85, Prog = 32, Progs = [32], Trk = 2, Prio = 8 },
        };

        var alloc = ChannelAllocator.AllocateChannels(
            events, totalRows: 12, numSids: 1, autotune: false, arpeggioPolicy: ArpeggioPolicy.PianoNatural);

        var usedInstIds = alloc.ChRows
            .SelectMany(col => col)
            .Where(r => r.Inst > 0)
            .Select(r => (int)r.Inst)
            .Distinct()
            .ToList();
        Assert.DoesNotContain(usedInstIds, id => id >= 1 && id <= alloc.Instruments.Count && alloc.Instruments[id - 1].IsChord);
    }

    [Fact]
    public void ArpeggioStyle_RollStepScalesWithSecPerRowAndMultispeed()
    {
        var melody = new List<QuantizedEvent>
        {
            new() { R0 = 0, R1 = 8, Pitch = 72, Vel = 80, Dyn = 0.70, Prog = 0, Progs = [0], Trk = 0 },
        };

        int GetRollStep(double secPerRow, int ms) => new ArpeggioStyle().Generate(new AccompanimentContext
        {
            Events = melody.Select(e => e.Clone()).ToList(),
            TotalRows = 16,
            Division = 480,
            Grid = 120,
            MidiPath = "",
            Metadata = new MidiMetadata(),
            NumSids = 1,
            Force = true,
            BarRows = 16,
            BeatRows = 4,
            ArpeggioPolicy = ArpeggioPolicy.RollOnly,
            SecPerRow = secPerRow,
            Multispeed = ms,
        }).Events.First(e => e.Trk == 98).RollStepFrames!.Value;

        int step1x = GetRollStep(secPerRow: 0.12, ms: 1);
        int step4x = GetRollStep(secPerRow: 0.12, ms: 4);
        Assert.True(step4x > step1x, $"Expected 4x rollStep ({step4x}) > 1x rollStep ({step1x})");
    }

    [Fact]
    public void ChannelAllocator_PadChordIvs_RespectsOffAndUnrolledRollOnly()
    {
        var events = new List<QuantizedEvent>
        {
            new() { R0 = 0, R1 = 8, Pitch = 60, Vel = 80, Dyn = 0.75, Prog = 24, Progs = [24], Trk = 0, PadChordIvs = [0, 4, 7] },
            new() { R0 = 0, R1 = 8, Pitch = 48, Vel = 92, Dyn = 0.85, Prog = 32, Progs = [32], Trk = 1 },
        };

        foreach (var policy in new[] { ArpeggioPolicy.Off, ArpeggioPolicy.RollOnly })
        {
            var alloc = ChannelAllocator.AllocateChannels(
                events.Select(e => e.Clone()).ToList(), totalRows: 12, numSids: 1, arpeggioPolicy: policy);
            var usedInstIds = alloc.ChRows
                .SelectMany(col => col)
                .Where(r => r.Inst > 0)
                .Select(r => (int)r.Inst)
                .Distinct()
                .ToList();
            Assert.DoesNotContain(usedInstIds, id => id >= 1 && id <= alloc.Instruments.Count && alloc.Instruments[id - 1].IsChord);
        }
    }
}
