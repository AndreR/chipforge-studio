using ChipForge.Core;

namespace ChipForge.Tests;

public class SidTablesAndPrunerTests
{
    [Fact]
    public void BuildTablesAndInstruments_Populates71BasePlusChords()
    {
        var chords = new List<List<int>> { new() { 4, 7 }, new() { 3, 7 } };
        var res = SidTables.BuildTablesAndInstruments(chords, sidModel: "8580", multispeed: 1);

        Assert.True(res.Instruments.Count >= GmPrograms.BaseInstCount + 2);
        Assert.True(res.Tables.WtL.Count <= 255);
        Assert.True(res.Tables.PtL.Count <= 255);
        Assert.True(res.Tables.FtL.Count <= 255);
        Assert.True(res.Tables.StL.Count <= 255);
        Assert.True(res.ChordInstMap.Count >= 2);
    }

    [Theory]
    [InlineData(0x15, 0xA8, false)] // D=5, R=8, A=1 -> R > A -> unsafe
    [InlineData(0x55, 0xA5, true)]  // D=5, R=5, A=5 -> D<=R<=A -> safe
    [InlineData(0x92, 0xC5, true)]  // D=2, R=5, A=9 -> D<=R<=A -> safe
    [InlineData(0x49, 0xA5, false)] // D=9, R=5, A=4 -> D > R -> unsafe
    public void IsNohrLfsrSafe_MatchesMos6581SiliconPhysics(byte ad, byte sr, bool expectedSafe)
    {
        Assert.Equal(expectedSafe, TablePruner.IsNohrLfsrSafe(ad, sr));
    }

    [Fact]
    public void ComputePhysicalGatetimers_ScalesWithMultispeed()
    {
        var (hr1, nohr1) = TablePruner.ComputePhysicalGatetimers(1);
        var (hr2, nohr2) = TablePruner.ComputePhysicalGatetimers(2);
        var (hr4, _) = TablePruner.ComputePhysicalGatetimers(4);

        Assert.Equal(2, hr1);
        Assert.Equal(0x82, nohr1);
        Assert.Equal(4, hr2);
        Assert.Equal(0x84, nohr2);
        Assert.Equal(7, hr4);
    }

    [Fact]
    public void EstimateGt2PackedBytes_StaysWithin255LimitForNormalPatterns()
    {
        var rows = Enumerable.Range(0, 64).Select(i => new TrackerRow
        {
            Note = (byte)(i % 4 == 0 ? 0x90 : 0xBD),
            Inst = (byte)(i == 0 ? 1 : 0),
            Cmd = 0,
            Data = 0,
        }).ToList();

        int packed = PatternOptimizer.EstimateGt2PackedBytes(rows);
        Assert.InRange(packed, 5, 255);
    }

    [Fact]
    public void TablePruner_DeduplicatesExactHardwareDuplicatesEvenUnder63()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x41, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00]);
        tables.FtL.AddRange([0x90, 0x00, 0xFF]);
        tables.FtR.AddRange([0x07, 0x14, 0x00]);

        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Lead A", Ad = 0x0F, Sr = 0x64, WtPtr = 1, FtPtr = 1, FirstWave = 0x07, IsPerNoteFilter = true },
            new() { Id = 2, Name = "Lead B", Ad = 0x0F, Sr = 0x64, WtPtr = 1, FtPtr = 1, FirstWave = 0x07, IsPerNoteFilter = true },
            new() { Id = 3, Name = "Lead C", Ad = 0x0F, Sr = 0x64, WtPtr = 1, FtPtr = 1, FirstWave = 0x07, IsPerNoteFilter = true },
        };
        var pat = new List<TrackerRow>
        {
            new() { Note = 0x80, Inst = 1 },
            new() { Note = 0x82, Inst = 2 },
            new() { Note = 0x84, Inst = 3 },
        };

        var (prunedInsts, prunedPats, _) = TablePruner.PruneUnusedInstrumentsAndTables(insts, [pat], tables, multispeed: 4);

        Assert.Single(prunedInsts);
        Assert.All(prunedPats[0], r => Assert.Equal((byte)1, r.Inst));
    }

    [Fact]
    public void TablePruner_Over63_MergesAdjacentStaticCutoffsBeforeDistinctFilterMasks()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x41, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00]);
        var insts = new List<InstrumentDef>();
        var pat = new List<TrackerRow>();

        // 61 distinct dry/ADSR melodic instruments (Id 1..61) with high usage counts (61 + 3 = 64 -> 1 merge to 63).
        for (int i = 1; i <= 61; i++)
        {
            byte ad = (byte)(((i / 16) << 4) | (i % 16));
            byte sr = (byte)((((i + 3) % 16) << 4) | 0x05);
            insts.Add(new InstrumentDef { Id = i, Name = $"M{i}", Ad = ad, Sr = sr, WtPtr = 1, FirstWave = 0x07 });
            for (int u = 0; u < 5; u++)
                pat.Add(new TrackerRow { Note = 0x80, Inst = (byte)i });
        }

        // Inst 62: static LP mask=0x02 cutoff=0x14 (DIFFERENT mask, LOWER ID than Cut16, usage=4 -> MUST NOT absorb Cut14!)
        tables.FtL.AddRange([0x90, 0x00, 0xFF]);
        tables.FtR.AddRange([0x02, 0x14, 0x00]);
        insts.Add(new InstrumentDef { Id = 62, Name = "Mask02", Ad = 0x0F, Sr = 0x64, WtPtr = 1, FtPtr = 1, FirstWave = 0x07, IsPerNoteFilter = true });
        for (int u = 0; u < 4; u++)
            pat.Add(new TrackerRow { Note = 0x84, Inst = 62 });

        // Inst 63: static LP mask=0x07 cutoff=0x14 (usage=1 -> merge candidate!)
        tables.FtL.AddRange([0x90, 0x00, 0xFF]);
        tables.FtR.AddRange([0x07, 0x14, 0x00]);
        insts.Add(new InstrumentDef { Id = 63, Name = "Cut14", Ad = 0x0F, Sr = 0x64, WtPtr = 1, FtPtr = 4, FirstWave = 0x07, IsPerNoteFilter = true });
        int cut14RowIdx = pat.Count;
        pat.Add(new TrackerRow { Note = 0x80, Inst = 63 });

        // Inst 64: static LP mask=0x07 cutoff=0x16 (same mode & mask, HIGHER ID than Mask02, usage=4 -> MUST absorb Cut14!)
        tables.FtL.AddRange([0x90, 0x00, 0xFF]);
        tables.FtR.AddRange([0x07, 0x16, 0x00]);
        insts.Add(new InstrumentDef { Id = 64, Name = "Cut16", Ad = 0x0F, Sr = 0x64, WtPtr = 1, FtPtr = 7, FirstWave = 0x07, IsPerNoteFilter = true });
        for (int u = 0; u < 4; u++)
            pat.Add(new TrackerRow { Note = 0x82, Inst = 64 });

        var (prunedInsts, prunedPats, prunedTables) = TablePruner.PruneUnusedInstrumentsAndTables(insts, [pat], tables, multispeed: 4);

        Assert.Equal(63, prunedInsts.Count);
        InstrumentDef cut16 = Assert.Single(prunedInsts, i => i.Name == "Cut16");
        Assert.Contains(prunedInsts, i => i.Name == "Mask02");
        Assert.DoesNotContain(prunedInsts, i => i.Name == "Cut14");
        Assert.Equal((byte)cut16.Id, prunedPats[0][cut14RowIdx].Inst);
        Assert.Single(prunedInsts, i => i.FtPtr > 0 && (prunedTables.FtR[i.FtPtr - 1] & 0x07) == 0x02);
    }

    [Fact]
    public void TablePruner_ExactDedup_RemapsSubLayers_AndPreservesAutotunedAndManualFlags()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x41, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00]);

        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Sub A", Ad = 0x0F, Sr = 0x64, WtPtr = 1, FirstWave = 0x07 },
            new() { Id = 2, Name = "Sub B", Ad = 0x0F, Sr = 0x64, WtPtr = 1, FirstWave = 0x07 },
            new() { Id = 3, Name = "Parent A", Ad = 0x0A, Sr = 0x84, WtPtr = 1, FirstWave = 0x07, DualLayerInstId = 1 },
            new() { Id = 4, Name = "Parent B", Ad = 0x0B, Sr = 0x84, WtPtr = 1, FirstWave = 0x07, DualLayerInstId = 2, ExtraLayers = [new ExtraVoiceLayerSpec(2, false)] },
            new() { Id = 5, Name = "Classic", Ad = 0x12, Sr = 0x74, WtPtr = 1, FirstWave = 0x07, IsAutotunedMelodic = false },
            new() { Id = 6, Name = "Autotuned", Ad = 0x12, Sr = 0x74, WtPtr = 1, FirstWave = 0x07, IsAutotunedMelodic = true },
            new() { Id = 7, Name = "Unprotected", Ad = 0x22, Sr = 0x74, WtPtr = 1, FirstWave = 0x07 },
            new() { Id = 8, Name = "Manual", Ad = 0x22, Sr = 0x74, WtPtr = 1, FirstWave = 0x07 },
        };
        var pat = new List<TrackerRow>
        {
            new() { Note = 0x80, Inst = 3 },
            new() { Note = 0x82, Inst = 4 },
            new() { Note = 0x84, Inst = 5 },
            new() { Note = 0x86, Inst = 6 },
            new() { Note = 0x88, Inst = 7 },
            new() { Note = 0x8A, Inst = 8 },
        };
        var manualIds = new HashSet<int> { 8 };

        var (prunedInsts, _, _) = TablePruner.PruneUnusedInstrumentsAndTables(
            insts, [pat], tables, multispeed: 4, manualInstrumentIds: manualIds);

        // Sub A and Sub B collapse to 1 sub-layer; Classic/Autotuned and Unprotected/Manual MUST remain distinct.
        Assert.Equal(7, prunedInsts.Count);
        var pA = Assert.Single(prunedInsts, i => i.Name == "Parent A");
        var pB = Assert.Single(prunedInsts, i => i.Name == "Parent B");
        Assert.True(pA.DualLayerInstId > 0);
        Assert.Equal(pA.DualLayerInstId, pB.DualLayerInstId);
        Assert.NotNull(pB.ExtraLayers);
        Assert.Single(pB.ExtraLayers!);
        Assert.Equal(pA.DualLayerInstId, pB.ExtraLayers![0].InstId);
        Assert.Contains(prunedInsts, i => i.Name == "Classic");
        Assert.Contains(prunedInsts, i => i.Name == "Autotuned");
        Assert.Contains(prunedInsts, i => i.Name == "Unprotected");
        Assert.Contains(prunedInsts, i => i.Name == "Manual");
    }

    [Fact]
    public void TablePruner_Over63_DoesNotTreatLoopingSweepAsStaticCutoff()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x41, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00]);
        var insts = new List<InstrumentDef>();
        var pat = new List<TrackerRow>();

        for (int i = 1; i <= 61; i++)
        {
            byte ad = (byte)(((i / 16) << 4) | (i % 16));
            byte sr = (byte)((((i + 3) % 16) << 4) | 0x05);
            insts.Add(new InstrumentDef { Id = i, Name = $"M{i}", Ad = ad, Sr = sr, WtPtr = 1, FirstWave = 0x07 });
            for (int u = 0; u < 5; u++)
                pat.Add(new TrackerRow { Note = 0x80, Inst = (byte)i });
        }

        // FtPtr 1: static LP mask=0x07 cutoff=0x14 that jumps to FtPtr 4 (a sweep!) -> MUST be treated as dynamic (+100.0).
        tables.FtL.AddRange([0x90, 0x00, 0xFF]);
        tables.FtR.AddRange([0x07, 0x14, 0x00]);
        tables.FtJumpTargets[3] = 4;
        // FtPtr 4: dynamic sweep row
        tables.FtL.AddRange([0x04, 0xFF]);
        tables.FtR.AddRange([0x08, 0x00]);
        insts.Add(new InstrumentDef { Id = 62, Name = "JumpSweep", Ad = 0x0F, Sr = 0x64, WtPtr = 1, FtPtr = 1, FirstWave = 0x07, IsPerNoteFilter = true });
        for (int u = 0; u < 4; u++)
            pat.Add(new TrackerRow { Note = 0x82, Inst = 62 });

        // FtPtr 6: static LP mask=0x07 cutoff=0x14 (usage=1 -> merge candidate).
        tables.FtL.AddRange([0x90, 0x00, 0xFF]);
        tables.FtR.AddRange([0x07, 0x14, 0x00]);
        insts.Add(new InstrumentDef { Id = 63, Name = "Cut14", Ad = 0x0F, Sr = 0x64, WtPtr = 1, FtPtr = 6, FirstWave = 0x07, IsPerNoteFilter = true });
        int cut14Row = pat.Count;
        pat.Add(new TrackerRow { Note = 0x80, Inst = 63 });

        // FtPtr 9: static LP mask=0x07 cutoff=0x16 (higher ID than JumpSweep, usage=4 -> MUST absorb Cut14!).
        tables.FtL.AddRange([0x90, 0x00, 0xFF]);
        tables.FtR.AddRange([0x07, 0x16, 0x00]);
        insts.Add(new InstrumentDef { Id = 64, Name = "Cut16", Ad = 0x0F, Sr = 0x64, WtPtr = 1, FtPtr = 9, FirstWave = 0x07, IsPerNoteFilter = true });
        for (int u = 0; u < 4; u++)
            pat.Add(new TrackerRow { Note = 0x84, Inst = 64 });

        var (prunedInsts, prunedPats, _) = TablePruner.PruneUnusedInstrumentsAndTables(insts, [pat], tables, multispeed: 4);

        Assert.Equal(63, prunedInsts.Count);
        var cut16 = Assert.Single(prunedInsts, i => i.Name == "Cut16");
        Assert.Contains(prunedInsts, i => i.Name == "JumpSweep");
        Assert.DoesNotContain(prunedInsts, i => i.Name == "Cut14");
        Assert.Equal((byte)cut16.Id, prunedPats[0][cut14Row].Inst);
    }

    [Fact]
    public void AllocateChannels_PreseededWavetableAbove255_UsesSymbolicWtJumpTargetWithoutClamping()
    {
        var padWt = new List<(byte Wave, byte Note)>(241);
        for (int i = 0; i < 240; i++)
            padWt.Add((Gt2Constants.WavePulse | Gt2Constants.WaveGate, (byte)(i % 12)));
        padWt.Add((Gt2Constants.TableEndJump, 0x00));

        var loopWt = new List<(byte Wave, byte Note)>
        {
            (Gt2Constants.WaveTri | Gt2Constants.WaveGate, 0x00),
            (Gt2Constants.WavePulse | Gt2Constants.WaveGate, 0x0C),
            (0x01, 0x00),
            (Gt2Constants.TableEndJump, 0x02), // local 1-based target 2 -> global startPtr + 1 (> 255)
        };

        var preseededInsts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Pad", Ad = 0x09, Sr = 0xA8, BaseProg = 0 },
            new() { Id = 2, Name = "Loop", Ad = 0x09, Sr = 0xA8, BaseProg = 0 },
        };
        var preseededWts = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [1] = padWt,
            [2] = loopWt,
        };

        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, Prog = 0, Pitch = 60, R0 = 0, R1 = 8, Vel = 100 },
        };

        var res = ChannelAllocator.AllocateChannels(
            events,
            totalRows: 16,
            autotune: false,
            preseededInstruments: preseededInsts,
            preseededWavetables: preseededWts);

        int loopPtr = res.Instruments[1].WtPtr;
        Assert.True(loopPtr > Gt2Constants.MaxTableRows, $"Expected loopPtr > 255, got {loopPtr}");
        int jumpRow1Based = loopPtr + loopWt.Count - 1;
        int expectedTarget = loopPtr + 1;
        Assert.Equal(Gt2Constants.TableEndJump, res.Tables.WtL[jumpRow1Based - 1]);
        Assert.Equal((byte)0x00, res.Tables.WtR[jumpRow1Based - 1]);
        Assert.True(res.Tables.WtJumpTargets.TryGetValue(jumpRow1Based, out int symTarget));
        Assert.Equal(expectedTarget, symTarget);
        Assert.True(symTarget > Gt2Constants.MaxTableRows);
    }
}
