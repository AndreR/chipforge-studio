using System;
using System.Collections.Generic;
using System.Diagnostics;
using ChipForge.Core;
using Xunit;

namespace ChipForge.Tests;

public class FilterTimelineViterbiTests
{
    [Fact]
    public void Viterbi_AssignsFilterToHighDeprivationVoice_AndRoutesOtherToDryTwin()
    {
        // Voice 0: Deep Saw+LP bass (DryTwin Triangle is very close -> DeltaE = 0.05)
        // Voice 1: Resonant Acid Lead (DryTwin loses character -> DeltaE = 1.80)
        var segments = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>
        {
            (
                new(IsActive: true, IsNoteOn: true, NeedsFilter: true, HasActiveSweep: false, FilterDeprivationCost: 0.05),
                new(IsActive: true, IsNoteOn: true, NeedsFilter: true, HasActiveSweep: true, FilterDeprivationCost: 1.80),
                new(IsActive: false, IsNoteOn: false, NeedsFilter: false, HasActiveSweep: false, FilterDeprivationCost: 0.0)
            ),
            (
                new(IsActive: true, IsNoteOn: false, NeedsFilter: true, HasActiveSweep: false, FilterDeprivationCost: 0.05),
                new(IsActive: true, IsNoteOn: false, NeedsFilter: true, HasActiveSweep: true, FilterDeprivationCost: 1.80),
                new(IsActive: false, IsNoteOn: false, NeedsFilter: false, HasActiveSweep: false, FilterDeprivationCost: 0.0)
            )
        };

        var decisions = Stage3Fx.SolveFilterTimelineViterbi(segments);

        Assert.Equal(2, decisions.Length);
        Assert.Equal(1, decisions[0].OwnerVoice);
        Assert.True(decisions[0].UseDryTwin0);
        Assert.False(decisions[0].UseDryTwin1);
        Assert.Equal((byte)0x02, decisions[0].FilterRoutingMask);
        Assert.Equal(1, decisions[1].OwnerVoice);
        Assert.True(decisions[1].UseDryTwin0);
    }

    [Fact]
    public void Viterbi_AvoidsMidNoteFilterStealing_WhenSweepIsActive()
    {
        // Voice 0 starts a 3-segment sweep (DeltaE = 0.90).
        // At segment 1, Voice 1 triggers a short high-cost note (DeltaE = 1.20),
        // then Voice 0 continues held at segment 2. Mid-note steal + sweep abort should be avoided.
        var segments = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>
        {
            (
                new(true, true, true, true, 0.90),
                new(false, false, false, false, 0.0),
                new(false, false, false, false, 0.0)
            ),
            (
                new(true, false, true, true, 0.90),
                new(true, true, true, false, 1.20),
                new(false, false, false, false, 0.0)
            ),
            (
                new(true, false, true, true, 0.90),
                new(false, false, false, false, 0.0),
                new(false, false, false, false, 0.0)
            )
        };

        var decisions = Stage3Fx.SolveFilterTimelineViterbi(segments);

        Assert.Equal(0, decisions[0].OwnerVoice);
        Assert.Equal(0, decisions[1].OwnerVoice); // Kept filter on Voice 0 instead of stealing mid-sweep
        Assert.True(decisions[1].UseDryTwin1);
        Assert.Equal(0, decisions[2].OwnerVoice);
    }

    [Fact]
    public void Viterbi_DryVoiceNeverOwnsFilterOrIncursPenalty_AndSoloLowCostVoiceGetsFilter()
    {
        // Segment 0: V0 is already dry (NeedsFilter=false, bogus cost=5.0), V1 inactive -> OwnerVoice must be -1.
        // Segment 1: V0 still dry and held; V1 starts a solo filtered note with small deprivation 0.01 < noteOnSwitchPenalty (0.02).
        //            Because filter was idle (prevOwner == -1), V1 must NOT be blocked by noteOnSwitchPenalty!
        // Segment 2: V0 dry held, V1 filtered note ends -> OwnerVoice returns to -1 cleanly.
        var segments = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>
        {
            (
                new(IsActive: true, IsNoteOn: true, NeedsFilter: false, HasActiveSweep: false, FilterDeprivationCost: 5.0),
                default,
                default
            ),
            (
                new(IsActive: true, IsNoteOn: false, NeedsFilter: false, HasActiveSweep: false, FilterDeprivationCost: 5.0),
                new(IsActive: true, IsNoteOn: true, NeedsFilter: true, HasActiveSweep: false, FilterDeprivationCost: 0.01),
                default
            ),
            (
                new(IsActive: true, IsNoteOn: false, NeedsFilter: false, HasActiveSweep: false, FilterDeprivationCost: 5.0),
                default,
                default
            )
        };

        var decisions = Stage3Fx.SolveFilterTimelineViterbi(segments);

        Assert.Equal(-1, decisions[0].OwnerVoice);
        Assert.Equal((byte)0x00, decisions[0].FilterRoutingMask);
        Assert.False(decisions[0].UseDryTwin0);

        Assert.Equal(1, decisions[1].OwnerVoice);
        Assert.Equal((byte)0x02, decisions[1].FilterRoutingMask);
        Assert.False(decisions[1].UseDryTwin0);
        Assert.False(decisions[1].UseDryTwin1);

        Assert.Equal(-1, decisions[2].OwnerVoice);
        Assert.Equal((byte)0x00, decisions[2].FilterRoutingMask);
    }

    [Fact]
    public void Viterbi_DryTwinPreferred_WhenDryLossBeatsFilteredLoss()
    {
        var segments = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>
        {
            (
                new(IsActive: true, IsNoteOn: true, NeedsFilter: true, HasActiveSweep: false, FilterDeprivationCost: 0.5, FilteredLoss: 0.45, DryLoss: 0.20),
                default,
                default
            )
        };

        var decisions = Stage3Fx.SolveFilterTimelineViterbi(segments);

        Assert.Equal(-1, decisions[0].OwnerVoice);
        Assert.True(decisions[0].UseDryTwin0);
        Assert.Equal((byte)0x00, decisions[0].FilterRoutingMask);
    }

    [Fact]
    public void Viterbi_DurationWeighting_FavorsSustainedNoteOverOneTickTransient()
    {
        // Voice 0: 16-tick sustained pad (per-tick DeltaE = 0.45)
        // Voice 1: 1-tick transient (per-tick DeltaE = 1.50)
        // Normalized duration weighting must favor Voice 0's sustained note.
        var segments = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>
        {
            (
                new(IsActive: true, IsNoteOn: true, NeedsFilter: true, HasActiveSweep: false, FilterDeprivationCost: 0.45, DurationTicks: 16.0),
                new(IsActive: true, IsNoteOn: true, NeedsFilter: true, HasActiveSweep: false, FilterDeprivationCost: 1.50, DurationTicks: 1.0),
                default
            )
        };

        var decisions = Stage3Fx.SolveFilterTimelineViterbi(segments);

        Assert.Equal(0, decisions[0].OwnerVoice);
        Assert.False(decisions[0].UseDryTwin0);
        Assert.True(decisions[0].UseDryTwin1);
    }

    [Fact]
    public void Viterbi_SidHardware_SharedD417Routing_AndActiveCutoffModeJump_AndGateHeldLegato()
    {
        // Segment 0: V0 (LP, cutoff 0x48) and V1 (LP, cutoff 0x4C) are compatible -> $D417 routes BOTH (0x03).
        //            V2 (BP, cutoff 0xC0) is incompatible -> routed to DryTwin2.
        // Segment 1: V0 has legato GateHeld=true note-on (LP, 0x48), V2 starts retriggered (BP, 0xD0, cost 1.60).
        //            V0 must keep filter continuity because GateHeld=true + mode/cutoff jump penalty protects active filter.
        // Segment 2: V0 & V1 stop; filter was active at t=1 (LP 0x48), and at t=2 V2 starts BP 0xD0 with small cost 0.25.
        //            Mode+cutoff jump penalty (0.40 + ~0.27 = 0.67 > 0.25) avoids snapping active filter;
        //            whereas if t=1 had filter idle (Owner=-1), t=2 would take filter with 0 jump penalty.
        var segments = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>
        {
            (
                new(true, true, true, false, 1.00, DurationTicks: 4.0, FilterMode: Gt2Constants.FilterLp, FilterCutoff: 0x48, FilterRes: 3),
                new(true, true, true, false, 0.80, DurationTicks: 4.0, FilterMode: Gt2Constants.FilterLp, FilterCutoff: 0x4C, FilterRes: 3),
                new(true, true, true, false, 0.30, DurationTicks: 4.0, FilterMode: Gt2Constants.FilterBp, FilterCutoff: 0xC0, FilterRes: 2)
            ),
            (
                new(true, true, true, false, 1.00, DurationTicks: 4.0, FilterMode: Gt2Constants.FilterLp, FilterCutoff: 0x48, GateHeld: true, FilterRes: 3),
                default,
                new(true, true, true, false, 1.60, DurationTicks: 4.0, FilterMode: Gt2Constants.FilterBp, FilterCutoff: 0xD0, GateHeld: false, FilterRes: 2)
            ),
            (
                default,
                default,
                new(true, true, true, false, 0.25, DurationTicks: 4.0, FilterMode: Gt2Constants.FilterBp, FilterCutoff: 0xD0, GateHeld: false, FilterRes: 2)
            )
        };

        var decisions = Stage3Fx.SolveFilterTimelineViterbi(segments);

        // Segment 0: V0 & V1 share $D417 filter!
        Assert.Equal(0, decisions[0].OwnerVoice);
        Assert.Equal((byte)0x03, decisions[0].FilterRoutingMask);
        Assert.False(decisions[0].UseDryTwin0);
        Assert.False(decisions[0].UseDryTwin1);
        Assert.True(decisions[0].UseDryTwin2);

        // Segment 1: GateHeld legato keeps V0 on filter rather than snapping mid-gate to V2's BP
        Assert.Equal(0, decisions[1].OwnerVoice);
        Assert.Equal((byte)0x01, decisions[1].FilterRoutingMask);
        Assert.True(decisions[1].UseDryTwin2);

        // Segment 2: Jumping active LP 0x48 -> BP 0xD0 for small 0.25 deprivation is avoided via DryTwin
        Assert.Equal(-1, decisions[2].OwnerVoice);
        Assert.True(decisions[2].UseDryTwin2);

        // Contrast: when filter is NOT active in the preceding frame, starting BP 0xD0 incurs 0 jump penalty
        var fromIdle = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>
        {
            (default, default, default),
            (default, default, new(true, true, true, false, 0.25, DurationTicks: 4.0, FilterMode: Gt2Constants.FilterBp, FilterCutoff: 0xD0))
        };
        var idleDecisions = Stage3Fx.SolveFilterTimelineViterbi(fromIdle);
        Assert.Equal(2, idleDecisions[1].OwnerVoice);
        Assert.False(idleDecisions[1].UseDryTwin2);
    }

    [Fact]
    public void Viterbi_SanitizesNaNInfinityAndNegativeInputs()
    {
        var segments = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>
        {
            (
                new(true, true, true, false, double.NaN, DurationTicks: double.PositiveInfinity),
                new(true, true, true, false, double.PositiveInfinity, DurationTicks: -4.0),
                new(true, true, true, false, 0.75, DurationTicks: 4.0)
            ),
            (
                new(true, false, true, false, -10.0, DurationTicks: double.NaN, FilteredLoss: double.NaN, DryLoss: -1.0),
                new(true, true, true, false, double.NegativeInfinity, DurationTicks: 2.0),
                new(true, false, true, false, 0.75, DurationTicks: 4.0)
            )
        };

        var decisions = Stage3Fx.SolveFilterTimelineViterbi(
            segments,
            midNoteSwitchPenalty: double.NaN,
            sweepAbortPenalty: -5.0,
            noteOnSwitchPenalty: double.PositiveInfinity,
            modeJumpPenalty: double.NegativeInfinity,
            cutoffJumpPenalty: double.NaN);

        Assert.Equal(2, decisions.Length);
        Assert.Equal(2, decisions[0].OwnerVoice);
        Assert.Equal(2, decisions[1].OwnerVoice);
        Assert.False(decisions[0].UseDryTwin2);
        Assert.False(decisions[1].UseDryTwin2);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_UsesViterbiAndSwitchesContendingVoiceToDryTwin()
    {
        var tables = new SongTables();
        // FTBL entry 1: LP cutoff 0x30, mask 0x07
        int fpBass = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x27);
        tables.FtL.Add(0x00); tables.FtR.Add(0x30);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        // FTBL entry 4: LP cutoff 0x58, mask 0x07 (cutoff diff 0x28 = 40 > 12 -> exclusive contention)
        int fpLead = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x67);
        tables.FtL.Add(0x00); tables.FtR.Add(0x58);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "FiltBass", Ad = 0x09, Sr = 0xA8, FtPtr = fpBass, IsPerNoteFilter = true },
            new() { Id = 2, Name = "DryBass", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsPerNoteFilter = false },
            new() { Id = 3, Name = "FiltLead", Ad = 0x09, Sr = 0xA8, FtPtr = fpLead, IsPerNoteFilter = true },
            new() { Id = 4, Name = "DryLead", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsPerNoteFilter = false },
        };
        var origInstFp = new Dictionary<int, int>
        {
            [1] = fpBass,
            [2] = 0,
            [3] = fpLead,
            [4] = 0,
        };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [1] = new(DryInstId: 2, FilterDeprivationCost: 0.80),
            [3] = new(DryInstId: 4, FilterDeprivationCost: 1.80),
        };

        const int totalRows = 32;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = TrackerRow.Empty;
        }

        // Rows 0..15: V0 (FiltBass) contends with V1 (FiltLead) -> V0 must switch to DryBass (Id=2), V1 keeps FiltLead (Id=3)
        chRows[0][0] = new TrackerRow { Note = 0x6C, Inst = 1 };
        chRows[1][0] = new TrackerRow { Note = 0x78, Inst = 3 };
        chRows[1][16] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        // Rows 16..31: V0 plays solo FiltBass -> V0 keeps FiltBass (Id=1)
        chRows[0][16] = new TrackerRow { Note = 0x6C, Inst = 1 };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows,
            chActiveEv,
            totalRows,
            instruments,
            tables,
            origInstFp,
            secFtMap: null,
            getSecIdFn: _ => 0,
            dryTwinFallbacks: dryFallbacks);

        // Contended segment: Voice 0 switched to DryBass (2), Voice 1 kept FiltLead (3)
        Assert.Equal((byte)2, chRows[0][0].Inst);
        Assert.Equal((byte)3, chRows[1][0].Inst);

        // $D417 routing mask at row 0 must isolate Voice 1 (bit 1 = 0x02) so DryBass on Voice 0 stays dry
        bool foundIsolatedLeadMask = false;
        for (int c = 0; c < 3; c++)
        {
            if (chRows[c][0].Cmd == Gt2Constants.CmdSetFilterPtr)
            {
                int ptr = chRows[c][0].Data;
                Assert.True(ptr >= 1 && ptr <= tables.FtR.Count);
                Assert.Equal(0x02, tables.FtR[ptr - 1] & 0x07);
                foundIsolatedLeadMask = true;
            }
        }
        Assert.True(foundIsolatedLeadMask);

        // Uncontended segment: Voice 0 retains FiltBass (1)
        Assert.Equal((byte)1, chRows[0][16].Inst);
    }

    private static List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)> Build1000ViterbiSegments()
    {
        var segments = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>(1000);
        for (int i = 0; i < 1000; i++)
        {
            bool noteOn = (i % 8) == 0;
            segments.Add((
                new(true, noteOn, true, (i % 16) < 4, 0.25, DurationTicks: 4.0, FilterMode: Gt2Constants.FilterLp, FilterCutoff: 0x40),
                new(true, (i % 12) == 0, true, false, 0.60, DurationTicks: 2.0, FilterMode: Gt2Constants.FilterBp, FilterCutoff: 0x90),
                new(true, (i % 6) == 0, false, false, 0.0, DurationTicks: 1.0)
            ));
        }
        return segments;
    }

    [Fact]
    public void Viterbi_1000Segments_ProducesValidDecisions()
    {
        var segments = Build1000ViterbiSegments();
        var decisions = Stage3Fx.SolveFilterTimelineViterbi(segments);

        Assert.Equal(1000, decisions.Length);
        Assert.Contains(decisions, d => d.OwnerVoice >= 0 && d.FilterRoutingMask != 0);
        Assert.All(decisions, d => Assert.InRange(d.OwnerVoice, -1, 2));
    }

    [Fact]
    public void Viterbi_1000Segments_CompletesUnder2ms()
    {
        if (Environment.GetEnvironmentVariable("RUN_PERF_BENCHMARKS") != "1")
            Assert.Skip("Opt-in wall-clock benchmark (set RUN_PERF_BENCHMARKS=1 to run; functional coverage runs in Viterbi_1000Segments_ProducesValidDecisions).");

        var segments = Build1000ViterbiSegments();

        // Warmup JIT past Tier-1 / dynamic PGO promotion
        for (int w = 0; w < 50; w++)
            _ = Stage3Fx.SolveFilterTimelineViterbi(segments);

        var samplesMs = new double[5];
        Stage3Fx.FilterTimelineDecision[] decisions = [];
        for (int r = 0; r < samplesMs.Length; r++)
        {
            var sw = Stopwatch.StartNew();
            decisions = Stage3Fx.SolveFilterTimelineViterbi(segments);
            sw.Stop();
            samplesMs[r] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(samplesMs);
        double medianMs = samplesMs[samplesMs.Length / 2];

        Assert.Equal(1000, decisions.Length);
        Assert.True(medianMs < 2.0, $"Median elapsed: {medianMs:F3} ms (samples: {string.Join(", ", samplesMs.Select(x => x.ToString("F3")))})");
    }

    [Fact]
    public void Viterbi_OneTickInterruption_DoesNotCheaplyAbortActiveSweep()
    {
        // Voice 0 holds a 16+1+16 tick note with an active sweep (DeltaE = 0.60).
        // Voice 1 interrupts for 1 tick with higher per-tick DeltaE = 1.50.
        // Without duration-scaling midNoteSwitchPenalty/sweepAbortPenalty down by 1/16,
        // the sweep abort + mid-note switch penalty protects Voice 0.
        var segments = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>
        {
            (
                new(true, true, true, true, 0.60, DurationTicks: 16.0, FilterMode: Gt2Constants.FilterLp, FilterCutoff: 0x40),
                default,
                default
            ),
            (
                new(true, false, true, true, 0.60, DurationTicks: 1.0, FilterMode: Gt2Constants.FilterLp, FilterCutoff: 0x40, GateHeld: true),
                new(true, true, true, false, 1.50, DurationTicks: 1.0, FilterMode: Gt2Constants.FilterBp, FilterCutoff: 0xA0),
                default
            ),
            (
                new(true, false, true, true, 0.60, DurationTicks: 16.0, FilterMode: Gt2Constants.FilterLp, FilterCutoff: 0x40, GateHeld: true),
                default,
                default
            )
        };

        var decisions = Stage3Fx.SolveFilterTimelineViterbi(segments);

        Assert.Equal(0, decisions[0].OwnerVoice);
        Assert.Equal(0, decisions[1].OwnerVoice);
        Assert.True(decisions[1].UseDryTwin1);
        Assert.Equal(0, decisions[2].OwnerVoice);
    }

    [Fact]
    public void Viterbi_HasActiveSweep_NeverSharesD417WithAnotherVoice()
    {
        // Even with identical Mode, Cutoff, and Resonance, an active sweep cannot share $D417.
        var segments = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>
        {
            (
                new(true, true, true, HasActiveSweep: true, FilterDeprivationCost: 1.50, DurationTicks: 4.0, FilterMode: Gt2Constants.FilterLp, FilterCutoff: 0x48, FilterRes: 3),
                new(true, true, true, HasActiveSweep: false, FilterDeprivationCost: 0.50, DurationTicks: 4.0, FilterMode: Gt2Constants.FilterLp, FilterCutoff: 0x48, FilterRes: 3),
                default
            )
        };

        var decisions = Stage3Fx.SolveFilterTimelineViterbi(segments);

        Assert.Equal(0, decisions[0].OwnerVoice);
        Assert.Equal((byte)0x01, decisions[0].FilterRoutingMask);
        Assert.False(decisions[0].UseDryTwin0);
        Assert.True(decisions[0].UseDryTwin1);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_Row0NoteOn_NoPhantomSegmentAndHandlesSingleRow()
    {
        var tables = new SongTables();
        int fpBass = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x27);
        tables.FtL.Add(0x00); tables.FtR.Add(0x30);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        int fpLead = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x67);
        tables.FtL.Add(0x00); tables.FtR.Add(0x60);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "FiltBass", Ad = 0x09, Sr = 0xA8, FtPtr = fpBass, IsPerNoteFilter = true },
            new() { Id = 2, Name = "DryBass", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
            new() { Id = 3, Name = "FiltLead", Ad = 0x09, Sr = 0xA8, FtPtr = fpLead, IsPerNoteFilter = true },
            new() { Id = 4, Name = "DryLead", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
        };
        var origInstFp = new Dictionary<int, int> { [1] = fpBass, [2] = 0, [3] = fpLead, [4] = 0 };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [1] = new(2, 0.50),
            [3] = new(4, 1.50),
        };

        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = [new TrackerRow { Note = c == 0 ? (byte)0x6C : (c == 1 ? (byte)0x78 : (byte)0), Inst = c == 0 ? (byte)1 : (c == 1 ? (byte)3 : (byte)0) }];
            chActiveEv[c] = [null];
        }

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 1, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        Assert.Equal((byte)2, chRows[0][0].Inst);
        Assert.Equal((byte)3, chRows[1][0].Inst);
        Assert.Equal(Gt2Constants.CmdSetFilterPtr, chRows[2][0].Cmd);
        Assert.Equal(0x02, tables.FtR[chRows[2][0].Data - 1] & 0x07);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_IsPerNoteFilterAtLaterSegment_StillEmitsMaskedPtr_AndRespectsTickOrderGuard()
    {
        var tables = new SongTables();
        int fpBass = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x27);
        tables.FtL.Add(0x00); tables.FtR.Add(0x30);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        int fpLead = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x67);
        tables.FtL.Add(0x00); tables.FtR.Add(0x60);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "FiltBass", Ad = 0x09, Sr = 0xA8, FtPtr = fpBass, IsPerNoteFilter = true },
            new() { Id = 2, Name = "DryBass", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
            new() { Id = 3, Name = "FiltLead", Ad = 0x09, Sr = 0xA8, FtPtr = fpLead, IsPerNoteFilter = true },
            new() { Id = 4, Name = "DryLead", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
        };
        var origInstFp = new Dictionary<int, int> { [1] = fpBass, [2] = 0, [3] = fpLead, [4] = 0 };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [1] = new(2, 0.50),
            [3] = new(4, 1.50),
        };

        const int totalRows = 24;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = TrackerRow.Empty;
        }

        // t=0 (row 0): V0 FiltBass -> DryBass, V1 FiltLead owns filter (mask 0x02)
        chRows[0][0] = new TrackerRow { Note = 0x6C, Inst = 1 };
        chRows[1][0] = new TrackerRow { Note = 0x78, Inst = 3 };

        // t=1 (row 8): V1 triggers a NEW note-on with IsPerNoteFilter (same targetFp as t=0!).
        // Must still emit CmdSetFilterPtr so GT2 doesn't revert to unmasked fpLead (0x07).
        chRows[1][8] = new TrackerRow { Note = 0x7A, Inst = 3 };

        // t=2 (row 16): V1 triggers a NEW note-on with IsPerNoteFilter while BOTH V1 and V2 have CmdSetSr busy.
        // Guard must prevent placing CmdSetFilterPtr on V0 (c0 < ownerIdx=1) in fallback.
        chRows[1][16] = new TrackerRow { Note = 0x7C, Inst = 3, Cmd = Gt2Constants.CmdSetSr, Data = 0x88 };
        chRows[2][16] = new TrackerRow { Cmd = Gt2Constants.CmdSetSr, Data = 0x88 };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        // At row 8, CmdSetFilterPtr must be emitted at or after V1 (c1 or c2) with mask 0x02
        bool emittedAtRow8 = false;
        for (int c = 1; c < 3; c++)
        {
            if (chRows[c][8].Cmd == Gt2Constants.CmdSetFilterPtr)
            {
                Assert.Equal(0x02, tables.FtR[chRows[c][8].Data - 1] & 0x07);
                emittedAtRow8 = true;
            }
        }
        Assert.True(emittedAtRow8);
        Assert.NotEqual(Gt2Constants.CmdSetFilterPtr, chRows[0][8].Cmd);

        // At row 16, V0 (c0) must NOT receive CmdSetFilterPtr via fallback when ownerIdx == 1
        Assert.NotEqual(Gt2Constants.CmdSetFilterPtr, chRows[0][16].Cmd);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_SkipsBreathingAndBassPluck_WhenViterbiApplied()
    {
        var tables = new SongTables();
        int fpBass = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x27);
        tables.FtL.Add(0x00); tables.FtR.Add(0x30);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        int fpLead = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x47);
        tables.FtL.Add(0x00); tables.FtR.Add(0x70);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "FiltLead", Ad = 0x09, Sr = 0xA8, FtPtr = fpLead },
            new() { Id = 2, Name = "DryLead", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
            new() { Id = 3, Name = "FiltBass", Ad = 0x09, Sr = 0xA8, FtPtr = fpBass },
            new() { Id = 4, Name = "DryBass", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
        };
        var origInstFp = new Dictionary<int, int> { [1] = fpLead, [2] = 0, [3] = fpBass, [4] = 0 };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [1] = new(2, 0.50),
            [3] = new(4, 1.80),
        };

        const int totalRows = 48;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = TrackerRow.Empty;
        }

        // c2 plays high-dyn accented bass notes every 8 rows (would trigger Bass-Pluck if not guarded)
        // c0 has huge dynamics swings (would trigger Breathing if not guarded)
        var evBass = new QuantizedEvent { R0 = 0, R1 = totalRows, Pitch = 48, Vel = 120, Dyn = 0.95 };
        var evMelLow = new QuantizedEvent { R0 = 0, R1 = 16, Pitch = 60, Vel = 50, Dyn = 0.25 };
        var evMelHigh = new QuantizedEvent { R0 = 16, R1 = totalRows, Pitch = 60, Vel = 120, Dyn = 0.99 };
        for (int r = 0; r < totalRows; r++)
        {
            if (r % 8 == 0)
                chRows[2][r] = new TrackerRow { Note = 0x6C, Inst = 3 };
            chActiveEv[2][r] = evBass;
            chActiveEv[0][r] = r < 16 ? evMelLow : evMelHigh;
        }
        chRows[0][0] = new TrackerRow { Note = 0x78, Inst = 1 };

        int initialFtCount = tables.FtL.Count;
        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        // Only Viterbi masked clones (max 1 here for fpBass mask 0x04) should be added; no Breathing or Pluck tables.
        // Only row 0 (initial Viterbi segment) should have CmdSetFilterPtr; rows 1..47 must have none.
        for (int r = 1; r < totalRows; r++)
        {
            for (int c = 0; c < 3; c++)
                Assert.NotEqual(Gt2Constants.CmdSetFilterPtr, chRows[c][r].Cmd);
        }
        Assert.Equal(initialFtCount + 3, tables.FtL.Count);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_LongFtblTable_PreservesEndJumpAndRemapsLoopTarget()
    {
        var tables = new SongTables();
        // Table 1 (10 rows > 6 body rows): header at 1-based fp=1, loops back to 1-based row 2 (fp + 1)
        int fpLong = tables.FtL.Count + 1; // 1
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x37); // row 1: header mask 0x07
        tables.FtL.Add(0x00); tables.FtR.Add(0x30);                  // row 2: cutoff 0x30
        tables.FtL.Add(0x02); tables.FtR.Add(0x01);                  // row 3
        tables.FtL.Add(0x02); tables.FtR.Add(0x01);                  // row 4
        tables.FtL.Add(0x02); tables.FtR.Add(0x01);                  // row 5
        tables.FtL.Add(0x02); tables.FtR.Add(0xFF);                  // row 6
        tables.FtL.Add(0x02); tables.FtR.Add(0xFF);                  // row 7
        tables.FtL.Add(0x02); tables.FtR.Add(0xFF);                  // row 8
        tables.FtL.Add(0x02); tables.FtR.Add(0x00);                  // row 9
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add((byte)(fpLong + 1)); // row 10: loop to row 2

        // Table 2 immediately after Table 1 to detect bleed/truncation
        int fpOther = tables.FtL.Count + 1; // 11
        tables.FtL.Add(Gt2Constants.FilterBp); tables.FtR.Add(0x57);
        tables.FtL.Add(0x00); tables.FtR.Add(0x88);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "LongFilt", Ad = 0x09, Sr = 0xA8, FtPtr = fpLong, IsPerNoteFilter = true },
            new() { Id = 2, Name = "DryLong", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
            new() { Id = 3, Name = "BpFilt", Ad = 0x09, Sr = 0xA8, FtPtr = fpOther, IsPerNoteFilter = true },
            new() { Id = 4, Name = "DryBp", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
        };
        var origInstFp = new Dictionary<int, int> { [1] = fpLong, [2] = 0, [3] = fpOther, [4] = 0 };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [1] = new(2, 1.80),
            [3] = new(4, 0.40),
        };

        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[16];
            chActiveEv[c] = new QuantizedEvent?[16];
            for (int r = 0; r < 16; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        chRows[0][0] = new TrackerRow { Note = 0x6C, Inst = 1 };
        chRows[1][0] = new TrackerRow { Note = 0x78, Inst = 3 };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 16, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        int clonedFp = 0;
        for (int c = 0; c < 3; c++)
        {
            if (chRows[c][0].Cmd == Gt2Constants.CmdSetFilterPtr)
                clonedFp = chRows[c][0].Data;
        }

        Assert.True(clonedFp >= fpOther + 3);
        // Full 10-row clone: header (offset 0) .. TableEndJump (offset 9)
        Assert.Equal(Gt2Constants.FilterLp, tables.FtL[clonedFp - 1]);
        Assert.Equal(0x31, tables.FtR[clonedFp - 1]); // masked to voice 0 (0x01), resonance 0x30 preserved
        Assert.Equal(Gt2Constants.TableEndJump, tables.FtL[clonedFp - 1 + 9]);
        // Loop target remapped from (fpLong + 1) to (clonedFp + 1)
        Assert.Equal((byte)(clonedFp + 1), tables.FtR[clonedFp - 1 + 9]);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_LegatoAfterDryTwinSubstitution_TreatedAsDry_AndLegatoIntoDrySubstitutes()
    {
        var tables = new SongTables();
        int fpBass = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x27);
        tables.FtL.Add(0x00); tables.FtR.Add(0x30);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        int fpLead = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterBp); tables.FtR.Add(0x67);
        tables.FtL.Add(0x00); tables.FtR.Add(0x90);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "FiltBass", Ad = 0x09, Sr = 0xA8, FtPtr = fpBass },
            new() { Id = 2, Name = "DryBass", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
            new() { Id = 3, Name = "FiltLead", Ad = 0x09, Sr = 0xA8, FtPtr = fpLead },
            new() { Id = 4, Name = "DryLead", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
        };
        var origInstFp = new Dictionary<int, int> { [1] = fpBass, [2] = 0, [3] = fpLead, [4] = 0 };

        // Part A: V0 starts FiltBass (Id=1) contended at row 0..15 -> DryBass (Id=2).
        // At row 16, V1 stops (KeyOff) and V0 plays a non-porta note-on (Inst=0) for rows 16..63:
        // per P15, once contention ends a fresh note-on restores FiltBass (Id=1) rather than staying stuck on DryBass.
        var dryFallbacksA = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [1] = new(2, 2.00),
            [3] = new(4, 9.00),
        };
        const int totalRows = 64;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        chRows[0][0] = new TrackerRow { Note = 0x6C, Inst = 1 };
        chRows[1][0] = new TrackerRow { Note = 0x78, Inst = 3 };
        chRows[1][16] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };
        chRows[0][16] = new TrackerRow { Note = 0x6E, Inst = 0 }; // fresh note-on after contention ends

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacksA);

        Assert.Equal((byte)2, chRows[0][0].Inst);
        Assert.Equal((byte)1, chRows[0][16].Inst);

        // Part A2: True CmdTonePorta slur (Inst=0, Cmd=0x03) after DryTwin substitution must stay Inst=0
        // and remain treated as dry (must NOT route bit 0 through the hardware filter).
        var chRowsSlur = new TrackerRow[3][];
        var chActiveEvSlur = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRowsSlur[c] = new TrackerRow[totalRows];
            chActiveEvSlur[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRowsSlur[c][r] = TrackerRow.Empty;
        }
        chRowsSlur[0][0] = new TrackerRow { Note = 0x6C, Inst = 1 };
        chRowsSlur[1][0] = new TrackerRow { Note = 0x78, Inst = 3 };
        chRowsSlur[1][16] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };
        chRowsSlur[0][16] = new TrackerRow { Note = 0x6E, Inst = 0, Cmd = Gt2Constants.CmdTonePorta, Data = 0x20 };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRowsSlur, chActiveEvSlur, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacksA);

        Assert.Equal((byte)2, chRowsSlur[0][0].Inst);
        Assert.Equal((byte)0, chRowsSlur[0][16].Inst);
        for (int c = 0; c < 3; c++)
        {
            if (chRowsSlur[c][16].Cmd == Gt2Constants.CmdSetFilterPtr)
            {
                int mask = tables.FtR[chRowsSlur[c][16].Data - 1] & 0x07;
                Assert.Equal(0, mask & 0x01);
            }
        }

        // Part B: V0 starts FiltBass (Id=1) solo at row 0..31 (keeps FiltBass), then at row 32 plays legato (Inst=0)
        // while V1 enters with FiltLead (Id=3) for rows 32..63 -> V0 at row 32 must switch to DryBass (Id=2).
        var dryFallbacksB = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [1] = new(2, 3.50),
            [3] = new(4, 7.50),
        };
        var chRowsB = new TrackerRow[3][];
        var chActiveEvB = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRowsB[c] = new TrackerRow[totalRows];
            chActiveEvB[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRowsB[c][r] = TrackerRow.Empty;
        }
        chRowsB[0][0] = new TrackerRow { Note = 0x6C, Inst = 1 };
        chRowsB[0][32] = new TrackerRow { Note = 0x6E, Inst = 0 }; // legato continuation
        chRowsB[1][32] = new TrackerRow { Note = 0x78, Inst = 3 };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRowsB, chActiveEvB, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacksB);

        Assert.Equal((byte)1, chRowsB[0][0].Inst);
        Assert.Equal((byte)2, chRowsB[0][32].Inst);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_ViterbiApplied_PreservesSectionFilterForNonDryCandWithZeroOrigFp()
    {
        var tables = new SongTables();
        int fpSec = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x23); // routes V0 & V1 (mask 0x03)
        tables.FtL.Add(0x00); tables.FtR.Add(0x48);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "SecDryCand", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
            new() { Id = 2, Name = "DryTwin", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
            new() { Id = 3, Name = "RegularPad", Ad = 0x09, Sr = 0xA8, FtPtr = 0 }, // non-DryCand, origInstFp == 0
        };
        var origInstFp = new Dictionary<int, int> { [1] = fpSec, [2] = 0, [3] = 0 };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [1] = new(2, 0.80),
        };
        var secFtMap = new Dictionary<int, int> { [0] = fpSec };

        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[16];
            chActiveEv[c] = new QuantizedEvent?[16];
            for (int r = 0; r < 16; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        chRows[0][0] = new TrackerRow { Note = 0x6C, Inst = 1 };
        chRows[1][0] = new TrackerRow { Note = 0x74, Inst = 3 };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 16, instruments, tables, origInstFp,
            secFtMap: secFtMap, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        // Both V0 (SecDryCand) and V1 (RegularPad with origInstFp==0) must remain routed through secFp (0x03).
        int placedPtr = 0;
        for (int c = 0; c < 3; c++)
        {
            if (chRows[c][0].Cmd == Gt2Constants.CmdSetFilterPtr)
                placedPtr = chRows[c][0].Data;
        }
        Assert.True(placedPtr > 0);
        Assert.Equal(0x03, tables.FtR[placedPtr - 1] & 0x07);
    }

    [Fact]
    public void CloneMaskedFilterProgram_ReusesExistingIdenticalEntry_IncludingLoopTarget()
    {
        var tables = new SongTables();
        tables.FtL.AddRange([0x90, 0x00, 0xFF]);
        tables.FtR.AddRange([0x07, 0x20, 0x00]);
        tables.FtJumpTargets[3] = 2; // Self-loop to row 2 (cutoff 0x20)

        var cacheA = new Dictionary<(int BaseFp, byte Mask), int>();
        int fp1 = FilterMaskAndCoherencePrimitives.CloneMaskedFilterProgram(tables, 1, 0x02, cacheA, Gt2Constants.MaxTableRows);
        int lenAfterFirst = tables.FtL.Count;

        // Fresh cache must still locate and reuse the already-emitted 0x02 program instead of appending duplicates.
        var cacheB = new Dictionary<(int BaseFp, byte Mask), int>();
        int fp2 = FilterMaskAndCoherencePrimitives.CloneMaskedFilterProgram(tables, 1, 0x02, cacheB, Gt2Constants.MaxTableRows);

        Assert.Equal(fp1, fp2);
        Assert.Equal(lenAfterFirst, tables.FtL.Count);
        Assert.Equal(0x02, tables.FtR[fp1 - 1] & 0x07);
        Assert.Equal(fp1 + 1, tables.GetFtJumpTarget(fp1 + 2));
    }

    [Fact]
    public void CloneMaskedFilterProgram_UnterminatedProgram_DoesNotMatchLongerSweepingPrefix()
    {
        var tables = new SongTables();
        // Longer sweeping program with mask 0x02 that starts with the same header/cutoff bytes.
        tables.FtL.AddRange([0x90, 0x00, 0x04, 0xFF]);
        tables.FtR.AddRange([0x02, 0x20, 0x08, 0x00]);
        // Unterminated 2-row program at fp=5 (mask 0x07, cutoff 0x20, NO trailing TableEndJump).
        int baseFp = tables.FtL.Count + 1;
        tables.FtL.AddRange([0x90, 0x00]);
        tables.FtR.AddRange([0x07, 0x20]);

        var cache = new Dictionary<(int BaseFp, byte Mask), int>();
        int clonedFp = FilterMaskAndCoherencePrimitives.CloneMaskedFilterProgram(tables, baseFp, 0x02, cache, Gt2Constants.MaxTableRows);

        Assert.NotEqual(1, clonedFp);
        Assert.Equal(7, clonedFp);
        Assert.Equal(9, tables.FtL.Count);
        Assert.Equal(0x02, tables.FtR[clonedFp - 1] & 0x07);
        Assert.Equal(0x00, tables.FtL[clonedFp]);
        Assert.Equal(0x20, tables.FtR[clonedFp]);
        Assert.Equal(Gt2Constants.TableEndJump, tables.FtL[clonedFp + 1]);
        Assert.Equal(0, tables.GetFtJumpTarget(clonedFp + 2));
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_ClonesAbove63_AndProtectsSustainingDryVoiceInPostPass()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x11, 0xFF, 0x81, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00, 0xDF, 0x00]);
        tables.FtL.AddRange([0xD0, 0x00, 0xFF]); // fp=1: HP+LP notch, cutoff=0x2C, mask=0x07
        tables.FtR.AddRange([0x07, 0x2C, 0x00]);
        tables.FtL.AddRange([0x90, 0x00, 0xFF]); // fp=4: incompatible LP, cutoff=0x6C, res=5, mask=0x07 (survives Step 5)
        tables.FtR.AddRange([0x57, 0x6C, 0x00]);

        var instruments = new List<InstrumentDef>();
        var origInstFp = new Dictionary<int, int>();
        // Pre-populate 63 distinct instruments so Stage 3.2 MUST clone past the 63-instrument cap.
        instruments.Add(new InstrumentDef
        {
            Id = 1, Name = "SF Ocarina", Ad = 0x2F, Sr = 0x85, WtPtr = 1, FirstWave = 0x07,
            IsAutotunedMelodic = true, IsExplicitlyDryLayer = true, SidFontTierKind = "dry_1v",
        });
        origInstFp[1] = 0;
        instruments.Add(new InstrumentDef
        {
            Id = 2, Name = "SF Dr Pedal Hi-", Ad = 0x35, Sr = 0x07, WtPtr = 3, FtPtr = 1, FirstWave = 0x07,
            IsAutotunedPerc = true, IsPerNoteFilter = true,
        });
        origInstFp[2] = 1;
        for (int id = 3; id <= 63; id++)
        {
            instruments.Add(new InstrumentDef
            {
                Id = id, Name = $"Filler_{id}", Ad = (byte)(((id / 16) << 4) | (id & 0x0F)), Sr = 0x64, WtPtr = 1, FirstWave = 0x07,
            });
            origInstFp[id] = 0;
        }

        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[72];
            chActiveEv[c] = new QuantizedEvent?[72];
            for (int r = 0; r < 72; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        // V0 triggers dry Ocarina at row 0 and sustains through row 9.
        chRows[0][0] = new TrackerRow { Note = 0xAD, Inst = 1 };
        // Row 2: V1 triggers mask=0x07 drum filter while V0 sustains -> needs mask 0x02 clone beyond 63.
        chRows[1][2] = new TrackerRow { Note = 0x90, Inst = 2 };
        // Row 4: V2 triggers mask=0x07 drum filter while V0 sustains -> needs mask 0x04 clone beyond 63.
        chRows[2][4] = new TrackerRow { Note = 0x90, Inst = 2 };
        // Row 6: V1 triggers drum WITH explicit incompatible 0x0A (fp=4, mask=0x07) that survives Step 5
        // and MUST be narrowed by the post-Stage-3.2 drySustainingMask guard.
        chRows[1][6] = new TrackerRow { Note = 0x90, Inst = 2, Cmd = Gt2Constants.CmdSetFilterPtr, Data = 4 };
        // Reference all 61 filler instruments (ID 3..63) so usedInstIdsForMaskBudget.Count == 63 before cloning.
        for (int id = 3; id <= 63; id++)
            chRows[2][8 + (id - 3)] = new TrackerRow { Note = 0x80, Inst = (byte)id };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 72, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0);

        Assert.True(instruments.Count > 63, "Stage 3.2 should clone mask-isolated drum instruments past 63 so TablePruner compacts afterward.");
        int effFpRow2 = chRows[1][2].Cmd == Gt2Constants.CmdSetFilterPtr && chRows[1][2].Data > 0
            ? chRows[1][2].Data
            : instruments[chRows[1][2].Inst - 1].FtPtr;
        int effFpRow4 = chRows[2][4].Cmd == Gt2Constants.CmdSetFilterPtr && chRows[2][4].Data > 0
            ? chRows[2][4].Data
            : instruments[chRows[2][4].Inst - 1].FtPtr;

        Assert.Equal(Gt2Constants.CmdSetFilterPtr, chRows[1][6].Cmd);
        Assert.NotEqual((byte)4, chRows[1][6].Data);
        int effFpRow6 = chRows[1][6].Data;

        Assert.Equal(0, tables.FtR[effFpRow2 - 1] & 0x01);
        Assert.NotEqual(0, tables.FtR[effFpRow2 - 1] & 0x02);
        Assert.Equal(0, tables.FtR[effFpRow4 - 1] & 0x01);
        Assert.NotEqual(0, tables.FtR[effFpRow4 - 1] & 0x04);
        Assert.Equal(0, tables.FtR[effFpRow6 - 1] & 0x01);
        Assert.NotEqual(0, tables.FtR[effFpRow6 - 1] & 0x02);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_SustainingDryVoice_DoesNotBypassSoleNewPerNoteFilter()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x11, 0xFF, 0x81, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00, 0xDF, 0x00]);
        tables.FtL.AddRange([0xD0, 0x00, 0xFF]); // fp=1: inst 2 base program (mask=0x01, cutoff=0x2C)
        tables.FtR.AddRange([0x01, 0x2C, 0x00]);
        tables.FtL.AddRange([0x90, 0x00, 0xFF]); // fp=4: incompatible LP (mask=0x01, cutoff=0x6C, res=5) -> survives Step 5
        tables.FtR.AddRange([0x51, 0x6C, 0x00]);
        var dryOc = new InstrumentDef
        {
            Id = 1, Name = "SF Ocarina", Ad = 0x2F, Sr = 0x85, WtPtr = 1, FirstWave = 0x07,
            IsAutotunedMelodic = true, IsExplicitlyDryLayer = true, SidFontTierKind = "dry_1v",
        };
        var filtOnV0 = new InstrumentDef
        {
            Id = 2, Name = "SF Filt Lead", Ad = 0x0F, Sr = 0x85, WtPtr = 3, FtPtr = 1, FirstWave = 0x07,
            IsAutotunedPerc = true, IsPerNoteFilter = true,
        };
        var instruments = new List<InstrumentDef> { dryOc, filtOnV0 };
        var origInstFp = new Dictionary<int, int> { [1] = 0, [2] = 1 };

        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[6];
            chActiveEv[c] = new QuantizedEvent?[6];
            for (int r = 0; r < 6; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        // V0 sustains dry Ocarina at row 0..1; at row 2 V1 triggers a per-note filter whose explicit incompatible 0x0A
        // (fp=4, mask=0x01 only) survives Step 5 and hits safeMask == 0 && dryTriggeredMask == 0 in the post-pass.
        chRows[0][0] = new TrackerRow { Note = 0xAD, Inst = 1 };
        chRows[1][2] = new TrackerRow { Note = 0x90, Inst = 2, Cmd = Gt2Constants.CmdSetFilterPtr, Data = 4 };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 6, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0);

        Assert.Equal(Gt2Constants.CmdSetFilterPtr, chRows[1][2].Cmd);
        Assert.Equal((byte)4, chRows[1][2].Data);
        // Must NOT be turned into bypass (mask=0x00) solely because a sustaining dry voice was present.
        Assert.Equal(0x01, tables.FtR[chRows[1][2].Data - 1] & 0x07);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_ProtectsSustainingDryVoiceFromMask07DrumFilter()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x11, 0xFF, 0x81, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00, 0xDF, 0x00]);
        tables.FtL.AddRange([0xD0, 0x00, 0xFF]); // HP+LP notch, mask=0x07
        tables.FtR.AddRange([0x07, 0x2C, 0x00]);
        var dryOc = new InstrumentDef
        {
            Id = 1, Name = "SF Ocarina", Ad = 0x2F, Sr = 0x85, WtPtr = 1, FirstWave = 0x07,
            IsAutotunedMelodic = true, IsExplicitlyDryLayer = true, SidFontTierKind = "dry_1v",
        };
        var filtDrum = new InstrumentDef
        {
            Id = 2, Name = "SF Dr Pedal Hi-", Ad = 0x35, Sr = 0x07, WtPtr = 3, FtPtr = 1, FirstWave = 0x07,
            IsAutotunedPerc = true, IsPerNoteFilter = true,
        };
        var instruments = new List<InstrumentDef> { dryOc, filtDrum };
        var origInstFp = new Dictionary<int, int> { [1] = 0, [2] = 1 };

        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[8];
            chActiveEv[c] = new QuantizedEvent?[8];
            for (int r = 0; r < 8; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        // V0 triggers dry Ocarina at row 0 and sustains through row 7.
        chRows[0][0] = new TrackerRow { Note = 0xAD, Inst = 1 };
        // V1 triggers mask=0x07 filtered hi-hat at row 2 (while V0 is sustaining on BD row).
        chRows[1][2] = new TrackerRow { Note = 0x90, Inst = 2 };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 8, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0);

        int effInst = chRows[1][2].Inst > 0 ? chRows[1][2].Inst : 2;
        int effFp = instruments[effInst - 1].FtPtr;
        for (int c = 1; c < 3; c++)
            if (chRows[c][2].Cmd == Gt2Constants.CmdSetFilterPtr && chRows[c][2].Data > 0)
                effFp = chRows[c][2].Data;

        Assert.True(effFp > 0);
        int effMask = tables.FtR[effFp - 1] & 0x07;
        Assert.Equal(0, effMask & 0x01); // Dry sustaining V0 must NOT be routed into V1's drum filter!
        Assert.NotEqual(0, effMask & 0x02); // V1's own drum filter bit stays active.
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_Row0SrBake_ClonesAbove63WithoutByteOverflow()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x41, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00]);
        var instruments = new List<InstrumentDef>();
        for (int i = 1; i <= 70; i++)
            instruments.Add(new InstrumentDef { Id = i, Name = $"I{i}", Ad = 0x09, Sr = 0x88, WtPtr = 1, BaseProg = 1 });

        const int totalRows = 80;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        // Occupy all 3 Row-0 FX slots with CmdSetSr so Row-0 FX slot baking runs while 70 instruments are active (>63).
        chRows[0][0] = new TrackerRow { Note = 0x90, Inst = 1, Cmd = Gt2Constants.CmdSetSr, Data = 0x55 };
        chRows[1][0] = new TrackerRow { Note = 0x94, Inst = 2, Cmd = Gt2Constants.CmdSetSr, Data = 0x66 };
        chRows[2][0] = new TrackerRow { Note = 0x97, Inst = 3, Cmd = Gt2Constants.CmdSetSr, Data = 0x77 };
        for (int id = 4; id <= 70; id++)
            chRows[1][id - 2] = new TrackerRow { Note = 0x90, Inst = (byte)id };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, new Dictionary<int, int>(),
            secFtMap: null, getSecIdFn: _ => 0);

        Assert.True(instruments.Count > 70, $"Expected SR-bake clones beyond 70 active instruments, got {instruments.Count}");
        Assert.True(chRows[0][0].Inst > 70);
        Assert.Equal((byte)0x55, instruments[chRows[0][0].Inst - 1].Sr);
        Assert.Equal(Gt2Constants.CmdNone, chRows[0][0].Cmd);
        Assert.True(chRows[1][0].Inst > 70 || chRows[2][0].Inst > 70);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_Row0SrBake_RespectsByteMaxValueCap()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x41, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00]);
        var instruments = new List<InstrumentDef>();
        for (int i = 1; i <= byte.MaxValue; i++)
            instruments.Add(new InstrumentDef { Id = i, Name = $"I{i}", Ad = 0x09, Sr = 0x88, WtPtr = 1, BaseProg = 1 });

        const int totalRows = 4;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        chRows[0][0] = new TrackerRow { Note = 0x90, Inst = 1, Cmd = Gt2Constants.CmdSetSr, Data = 0x55 };
        chRows[1][0] = new TrackerRow { Note = 0x94, Inst = 2, Cmd = Gt2Constants.CmdSetSr, Data = 0x66 };
        chRows[2][0] = new TrackerRow { Note = 0x97, Inst = 3, Cmd = Gt2Constants.CmdSetSr, Data = 0x77 };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, new Dictionary<int, int>(),
            secFtMap: null, getSecIdFn: _ => 0);

        Assert.Equal(byte.MaxValue, instruments.Count);
        Assert.Equal((byte)1, chRows[0][0].Inst);
        Assert.Equal(Gt2Constants.CmdSetSr, chRows[0][0].Cmd);
    }

    [Fact]
    public void Viterbi_PenalizesSequentialIncompatibleFilterJumpOnSameVoice()
    {
        // Reproduces Green Hill Zone SID3.V2 (V8): one voice flips sequentially on NoteOn from
        // BP $04 (dep=1.2) -> incompatible HP+LP $B8 (dep=0.3) -> BP $04 (dep=1.2).
        // Because the SVF topology/cutoff jumps sharply even on the same voice slot, the brief
        // conflicting island must fall back to its DryTwin instead of slamming $D440.
        var segments = new List<(Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment, Stage3Fx.FilterVoiceSegment)>
        {
            (
                new(IsActive: true, IsNoteOn: true, NeedsFilter: true, HasActiveSweep: false, FilterDeprivationCost: 1.20, DurationTicks: 2, FilterMode: 0xA0, FilterCutoff: 0x04, FilterRes: 4),
                default,
                default
            ),
            (
                new(IsActive: true, IsNoteOn: true, NeedsFilter: true, HasActiveSweep: true, FilterDeprivationCost: 0.30, DurationTicks: 2, FilterMode: 0xC0, FilterCutoff: 0xB8, FilterRes: 9),
                default,
                default
            ),
            (
                new(IsActive: true, IsNoteOn: true, NeedsFilter: true, HasActiveSweep: false, FilterDeprivationCost: 1.20, DurationTicks: 2, FilterMode: 0xA0, FilterCutoff: 0x04, FilterRes: 4),
                default,
                default
            ),
        };

        var decisions = Stage3Fx.SolveFilterTimelineViterbi(segments);

        Assert.Equal(0, decisions[0].OwnerVoice);
        Assert.False(decisions[0].UseDryTwin0);
        Assert.Equal(-1, decisions[1].OwnerVoice);
        Assert.True(decisions[1].UseDryTwin0);
        Assert.Equal(0, decisions[2].OwnerVoice);
        Assert.False(decisions[2].UseDryTwin0);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_WideningLpToLp_RespectsResDeltaSweepAnd6581Hz()
    {
        static int RunCase(byte prevRes, byte prevCut, byte newRes, byte newCut, bool newSweep, string sidModel)
        {
            var tables = new SongTables();
            int AppendLp(byte res, byte cut, bool sweep)
            {
                int fp = tables.FtL.Count + 1;
                tables.FtL.Add(Gt2Constants.FilterLp);
                tables.FtR.Add((byte)((res << 4) | 0x07));
                tables.FtL.Add(0x00);
                tables.FtR.Add(cut);
                if (sweep)
                {
                    tables.FtL.Add(0x04);
                    tables.FtR.Add(0xF8);
                }
                tables.AppendFtJump(0);
                return fp;
            }

            int fpLow = AppendLp(prevRes, prevCut, sweep: false);
            int fpHigh = AppendLp(newRes, newCut, newSweep);

            var instruments = new List<InstrumentDef>
            {
                new() { Id = 1, Name = "BassLpLow", Ad = 0x29, Sr = 0xA6, FtPtr = fpLow, IsPerNoteFilter = true, IsAutotunedMelodic = true },
                new() { Id = 2, Name = "BassDry", Ad = 0x29, Sr = 0xA6, FtPtr = 0, IsAutotunedMelodic = true, IsExplicitlyDryLayer = true },
                new() { Id = 3, Name = "PianoLpHigh", Ad = 0x38, Sr = 0x5B, FtPtr = fpHigh, IsPerNoteFilter = true, IsAutotunedMelodic = true },
                new() { Id = 4, Name = "PianoDry", Ad = 0x38, Sr = 0x5B, FtPtr = 0, IsAutotunedMelodic = true, IsExplicitlyDryLayer = true },
            };

            const int totalRows = 8;
            var chRows = new TrackerRow[3][];
            var chActiveEv = new QuantizedEvent?[3][];
            for (int c = 0; c < 3; c++)
            {
                chRows[c] = new TrackerRow[totalRows];
                chActiveEv[c] = new QuantizedEvent?[totalRows];
                for (int r = 0; r < totalRows; r++)
                    chRows[c][r] = TrackerRow.Empty;
            }

            var evBass = new QuantizedEvent { Id = 1, Trk = 2, Pitch = 40, R0 = 0, R1 = 4 };
            chRows[2][0] = new TrackerRow { Note = 0x70, Inst = 1 };
            for (int r = 0; r < 4; r++)
                chActiveEv[2][r] = evBass;
            chRows[2][4] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

            var evPiano = new QuantizedEvent { Id = 2, Trk = 0, Pitch = 72, R0 = 4, R1 = 8 };
            chRows[0][4] = new TrackerRow { Note = 0x90, Inst = 3 };
            for (int r = 4; r < 8; r++)
                chActiveEv[0][r] = evPiano;

            Stage3Fx.ApplyStage3FilterSovereignty(
                chRows, chActiveEv, totalRows, instruments, tables, new Dictionary<int, int>(),
                secFtMap: null, getSecIdFn: _ => 0,
                sidModel: sidModel,
                dryTwinFallbacks: new Dictionary<int, Stage3Fx.DryTwinFallback>
                {
                    [1] = new(2, 1.5),
                    [3] = new(4, 1.5),
                },
                secPerRow: 0.08);

            for (int c = 0; c < 3; c++)
            {
                if (chRows[c][4].Cmd == Gt2Constants.CmdSetFilterPtr)
                    return tables.FtR[chRows[c][4].Data - 1] & 0x07;
            }
            return -1;
        }

        // Static 8580 LP $07 (res=0) -> LP $1E (res=3): widens cleanly within maxResDelta=3 -> keeps ch2 bit (0x05).
        Assert.Equal(0x05, RunCase(0, 0x07, 3, 0x1E, newSweep: false, "8580"));
        // Resonance spike (res=0 -> res=14) must NOT route the unresonant bass tail into near-self-oscillation.
        Assert.Equal(0x01, RunCase(0, 0x07, 14, 0x1E, newSweep: false, "8580"));
        // Active sweep on new LP must NOT drag the releasing bass tail through the sweep.
        Assert.Equal(0x01, RunCase(0, 0x07, 2, 0x1E, newSweep: true, "8580"));
        // MOS 6581 DAC kink: 0x7F -> 0x80 is a LOWER physical cutoff Hz on 6581 -> must NOT be treated as widening.
        Assert.True(FilterMaskAndCoherencePrimitives.CutoffByteToHzExact(0x80, is6581: true)
            < FilterMaskAndCoherencePrimitives.CutoffByteToHzExact(0x7F, is6581: true));
        Assert.Equal(0x01, RunCase(0, 0x7F, 0, 0x80, newSweep: false, "6581"));
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_SoloSweepNotContention_SequentialIncompatibleTriggersViterbi()
    {
        static (int InstAtSeg1, int InstAtSeg2, byte CmdRow0, int MaskRow0) RunSequential(bool identicalSoloSweep)
        {
            var tables = new SongTables();
            int fpA = tables.FtL.Count + 1;
            tables.FtL.AddRange([Gt2Constants.FilterBp, 0x00, 0x04]);
            tables.FtR.AddRange([0xB7, 0x20, 0xF8]); // high-res BP sweep (high deprivation cost)
            tables.AppendFtJump(0);

            int fpB = fpA;
            if (!identicalSoloSweep)
            {
                fpB = tables.FtL.Count + 1;
                tables.FtL.AddRange([Gt2Constants.FilterLp, 0x00]);
                tables.FtR.AddRange([0x07, 0xB8]); // static low-res LP $B8 (low deprivation cost)
                tables.AppendFtJump(0);
            }

            var grpA = new InstrumentVariantRule { GroupId = 1, GroupName = "GrpA" };
            var grpB = new InstrumentVariantRule { GroupId = 2, GroupName = "GrpB" };
            var instruments = new List<InstrumentDef>
            {
                new() { Id = 1, Name = "SwpA", Ad = 0x29, Sr = 0xA6, FtPtr = fpA, IsPerNoteFilter = true, IsAutotunedMelodic = true, AutoVariantRule = grpA },
                new() { Id = 2, Name = "DryA", Ad = 0x29, Sr = 0xA6, FtPtr = 0, IsAutotunedMelodic = true, IsExplicitlyDryLayer = true, AutoVariantRule = grpA },
                new() { Id = 3, Name = "AltB", Ad = 0x29, Sr = 0xA6, FtPtr = fpB, IsPerNoteFilter = true, IsAutotunedMelodic = true, AutoVariantRule = grpB },
                new() { Id = 4, Name = "DryB", Ad = 0x29, Sr = 0xA6, FtPtr = 0, IsAutotunedMelodic = true, IsExplicitlyDryLayer = true, AutoVariantRule = grpB },
            };

            const int totalRows = 6;
            var chRows = new TrackerRow[3][];
            var chActiveEv = new QuantizedEvent?[3][];
            for (int c = 0; c < 3; c++)
            {
                chRows[c] = new TrackerRow[totalRows];
                chActiveEv[c] = new QuantizedEvent?[totalRows];
                for (int r = 0; r < totalRows; r++)
                    chRows[c][r] = TrackerRow.Empty;
            }

            var ev0 = new QuantizedEvent { Id = 1, Trk = 0, Pitch = 60, R0 = 0, R1 = 2 };
            var ev1 = new QuantizedEvent { Id = 2, Trk = 0, Pitch = 62, R0 = 2, R1 = 4 };
            var ev2 = new QuantizedEvent { Id = 3, Trk = 0, Pitch = 60, R0 = 4, R1 = 6 };
            chRows[0][0] = new TrackerRow { Note = 0x80, Inst = 1 };
            chRows[0][2] = new TrackerRow { Note = 0x82, Inst = (byte)(identicalSoloSweep ? 1 : 3) };
            chRows[0][4] = new TrackerRow { Note = 0x80, Inst = 1 };
            for (int r = 0; r < 2; r++) chActiveEv[0][r] = ev0;
            for (int r = 2; r < 4; r++) chActiveEv[0][r] = ev1;
            for (int r = 4; r < 6; r++) chActiveEv[0][r] = ev2;

            // dryTwinFallbacks: null — exercises the auto-built dryMap + hasContention path directly.
            Stage3Fx.ApplyStage3FilterSovereignty(
                chRows, chActiveEv, totalRows, instruments, tables, new Dictionary<int, int>(),
                secFtMap: null, getSecIdFn: _ => 0,
                dryTwinFallbacks: null,
                secPerRow: 0.08);

            byte cmdRow0 = Gt2Constants.CmdNone;
            int maskRow0 = -1;
            for (int c = 0; c < 3; c++)
            {
                if (chRows[c][0].Cmd == Gt2Constants.CmdSetFilterPtr)
                {
                    cmdRow0 = Gt2Constants.CmdSetFilterPtr;
                    maskRow0 = tables.FtR[chRows[c][0].Data - 1] & 0x07;
                    break;
                }
            }
            return (chRows[0][2].Inst, chRows[0][4].Inst, cmdRow0, maskRow0);
        }

        // Identical solo sweep continuing on voice 0 must NOT trigger Viterbi (no masked 0x01 Axx emitted at row 0).
        var (soloMid, soloEnd, soloCmd0, soloMask0) = RunSequential(identicalSoloSweep: true);
        Assert.Equal(1, soloMid);
        Assert.Equal(1, soloEnd);
        Assert.Equal(Gt2Constants.CmdNone, soloCmd0);
        Assert.Equal(-1, soloMask0);

        // Sequential incompatible filter island (high-res BP sweep -> low-res static LP $B8 -> high-res BP sweep)
        // triggers Viterbi via sequential hasContention and deterministically demotes AltB (3) to DryB (4).
        var (incMid, incEnd, _, incMask0) = RunSequential(identicalSoloSweep: false);
        Assert.Equal(0x01, incMask0);
        Assert.Equal(4, incMid);
        Assert.Equal(1, incEnd);
    }

    [Fact]
    public void ApplyStage3FilterSovereignty_RedundantMidNoteSweepCmdSetFilterPtr_StrippedOnlyWhenUninterrupted()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x21, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00]);
        // fp=1: BP sweep on V2 (mask=0x04), starting cutoff 0x8B, sweep +01/-2C, end cutoff 0x07
        const int fpSweep = 1;
        tables.FtL.AddRange([0xA0, 0x00, 0x01, 0x00, 0xFF]);
        tables.FtR.AddRange([0xE4, 0x8B, 0xD4, 0x07, 0x00]);
        // fp=6: competing BP sweep on V1 (mask=0x02)
        const int fpOther = 6;
        tables.FtL.AddRange([0xA0, 0x00, 0x01, 0x00, 0xFF]);
        tables.FtR.AddRange([0xE2, 0x8B, 0xD4, 0x07, 0x00]);

        List<InstrumentDef> MakeInstruments() =>
        [
            new() { Id = 1, Name = "DryLead", Ad = 0x29, Sr = 0xA6, WtPtr = 1, FtPtr = 0, FirstWave = 0x21, IsExplicitlyDryLayer = true },
            new() { Id = 2, Name = "CelloV2", Ad = 0x29, Sr = 0xA6, WtPtr = 1, FtPtr = fpSweep, FirstWave = 0x21, IsPerNoteFilter = true },
            new() { Id = 3, Name = "CelloV1", Ad = 0x29, Sr = 0xA6, WtPtr = 1, FtPtr = fpOther, FirstWave = 0x21, IsPerNoteFilter = true },
        ];

        TrackerRow[][] MakeEmptyRows(int totalRows)
        {
            var rows = new TrackerRow[3][];
            for (int c = 0; c < 3; c++)
            {
                rows[c] = new TrackerRow[totalRows];
                for (int r = 0; r < totalRows; r++)
                    rows[c][r] = TrackerRow.Empty;
            }
            return rows;
        }

        // Case 1: Redundant mid-note 0x0A fpSweep on rest row 2 with no intervening filter change -> MUST be stripped.
        {
            var chRows = MakeEmptyRows(6);
            var chActiveEv = new QuantizedEvent?[3][] { new QuantizedEvent?[6], new QuantizedEvent?[6], new QuantizedEvent?[6] };
            chRows[2][0] = new TrackerRow { Note = 0x84, Inst = 2, Cmd = Gt2Constants.CmdSetSr, Data = 0xD8 };
            chRows[2][2] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetFilterPtr, Data = (byte)fpSweep };
            var insts = MakeInstruments();
            Stage3Fx.ApplyStage3FilterSovereignty(
                chRows, chActiveEv, totalRows: 6, insts, tables,
                new Dictionary<int, int> { [1] = 0, [2] = fpSweep, [3] = fpOther },
                secFtMap: null, getSecIdFn: _ => 0,
                dryTwinFallbacks: null, secPerRow: 0.08);
            Assert.Equal(Gt2Constants.CmdNone, chRows[2][2].Cmd);
            Assert.Equal((byte)0, chRows[2][2].Data);
        }

        // Case 2: Competing voice loads fpOther on row 1 between note-on (row 0) and rest row (row 2) -> 0x0A fpSweep MUST be preserved.
        {
            var chRows = MakeEmptyRows(6);
            var chActiveEv = new QuantizedEvent?[3][] { new QuantizedEvent?[6], new QuantizedEvent?[6], new QuantizedEvent?[6] };
            chRows[2][0] = new TrackerRow { Note = 0x84, Inst = 2, Cmd = Gt2Constants.CmdSetSr, Data = 0xD8 };
            chRows[1][1] = new TrackerRow { Note = 0x8E, Inst = 3 };
            chRows[2][2] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetFilterPtr, Data = (byte)fpSweep };
            var insts = MakeInstruments();
            Stage3Fx.ApplyStage3FilterSovereignty(
                chRows, chActiveEv, totalRows: 6, insts, tables,
                new Dictionary<int, int> { [1] = 0, [2] = fpSweep, [3] = fpOther },
                secFtMap: null, getSecIdFn: _ => 0,
                dryTwinFallbacks: null, secPerRow: 0.08);
            Assert.Equal(Gt2Constants.CmdSetFilterPtr, chRows[2][2].Cmd);
            Assert.Equal((byte)fpSweep, chRows[2][2].Data);
        }

        // Case 3: Intervening CmdStopFilter (0x0B 00) halts sweep on row 1 -> 0x0A fpSweep restart on row 2 MUST be preserved.
        {
            var chRows = MakeEmptyRows(6);
            var chActiveEv = new QuantizedEvent?[3][] { new QuantizedEvent?[6], new QuantizedEvent?[6], new QuantizedEvent?[6] };
            chRows[2][0] = new TrackerRow { Note = 0x84, Inst = 2, Cmd = Gt2Constants.CmdSetSr, Data = 0xD8 };
            chRows[0][1] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdStopFilter, Data = 0x00 };
            chRows[2][2] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetFilterPtr, Data = (byte)fpSweep };
            var insts = MakeInstruments();
            Stage3Fx.ApplyStage3FilterSovereignty(
                chRows, chActiveEv, totalRows: 6, insts, tables,
                new Dictionary<int, int> { [1] = 0, [2] = fpSweep, [3] = fpOther },
                secFtMap: null, getSecIdFn: _ => 0,
                dryTwinFallbacks: null, secPerRow: 0.08);
            Assert.Equal(Gt2Constants.CmdSetFilterPtr, chRows[2][2].Cmd);
            Assert.Equal((byte)fpSweep, chRows[2][2].Data);
        }

        // Case 4: Intervening CmdSetFilterCutoff (0x0C xx) overrides $D416 on row 1 -> 0x0A fpSweep restore on row 2 MUST be preserved.
        {
            var chRows = MakeEmptyRows(6);
            var chActiveEv = new QuantizedEvent?[3][] { new QuantizedEvent?[6], new QuantizedEvent?[6], new QuantizedEvent?[6] };
            chRows[2][0] = new TrackerRow { Note = 0x84, Inst = 2, Cmd = Gt2Constants.CmdSetSr, Data = 0xD8 };
            chRows[0][1] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetFilterCutoff, Data = 0x20 };
            chRows[2][2] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetFilterPtr, Data = (byte)fpSweep };
            var insts = MakeInstruments();
            Stage3Fx.ApplyStage3FilterSovereignty(
                chRows, chActiveEv, totalRows: 6, insts, tables,
                new Dictionary<int, int> { [1] = 0, [2] = fpSweep, [3] = fpOther },
                secFtMap: null, getSecIdFn: _ => 0,
                dryTwinFallbacks: null, secPerRow: 0.08);
            Assert.Equal(Gt2Constants.CmdSetFilterPtr, chRows[2][2].Cmd);
            Assert.Equal((byte)fpSweep, chRows[2][2].Data);
        }
    }
}
