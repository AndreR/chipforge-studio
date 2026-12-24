using ChipForge.Core;
using ChipForge.Core.Autotune;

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
            new() { Note = 0x7E, Inst = 1 },
            new() { Note = 0x7F, Inst = 2 },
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

        var f8Wt = new List<(byte Wave, byte Note)>
        {
            (Gt2Constants.WaveSaw | Gt2Constants.WaveGate, 0x00),
            (0xF8, 0x01), // local 1-based 0xF8 jump target 1 -> global startPtr (> 255)
        };

        var preseededInsts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Pad", Ad = 0x09, Sr = 0xA8, BaseProg = 0 },
            new() { Id = 2, Name = "Loop", Ad = 0x09, Sr = 0xA8, BaseProg = 0 },
            new() { Id = 3, Name = "F8Jump", Ad = 0x09, Sr = 0xA8, BaseProg = 0 },
        };
        var preseededWts = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [1] = padWt,
            [2] = loopWt,
            [3] = f8Wt,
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

        int f8Ptr = res.Instruments[2].WtPtr;
        int f8JumpRow1Based = f8Ptr + 1;
        Assert.Equal((byte)0xF8, res.Tables.WtL[f8JumpRow1Based - 1]);
        Assert.Equal((byte)0x00, res.Tables.WtR[f8JumpRow1Based - 1]);
        Assert.True(res.Tables.WtJumpTargets.TryGetValue(f8JumpRow1Based, out int f8SymTarget));
        Assert.Equal(f8Ptr, f8SymTarget);
        Assert.True(f8SymTarget > Gt2Constants.MaxTableRows);

        // Compacting a snapshot referencing the >255 preseeded instruments must produce valid 6502 tables <= 255.
        var snapRows = new TrackerRow[3][];
        for (int c = 0; c < 3; c++)
        {
            snapRows[c] = new TrackerRow[8];
            for (int r = 0; r < 8; r++)
                snapRows[c][r] = TrackerRow.Empty;
        }
        snapRows[0][0] = new TrackerRow { Note = 0x90, Inst = 2 };
        snapRows[1][0] = new TrackerRow { Note = 0x94, Inst = 3 };
        var (snapInsts, _, snapTables) = TablePruner.CompactForPlaybackSnapshot(
            res.Instruments, snapRows, 8, res.Tables, multispeed: 1);
        Assert.True(snapTables.WtL.Count <= Gt2Constants.MaxTableRows);
        TablePruner.Validate6502Tables(snapTables, snapInsts, throwOnNoWaveform: true);
    }

    [Fact]
    public void PruneUnusedInstrumentsAndTables_Above63AndTableOverflow_ProtectsSpecialInstsAndRemapsSubLayers()
    {
        var tables = new SongTables();
        var insts = new List<InstrumentDef>();
        var pat = new List<TrackerRow>();

        // 60 regular melodic instruments with distinct 5-row wavetables -> 300 WT rows (> 255 table overflow!)
        // UsageCount = 1 so they are valid merge candidates before special instruments.
        for (int i = 1; i <= 60; i++)
        {
            int wp = tables.WtL.Count + 1;
            tables.WtL.AddRange([0x41, (byte)(0x01 + (i % 7)), 0x41, (byte)(0x02 + ((i * 3) % 11)), 0xFF]);
            tables.WtR.AddRange([(byte)(i % 12), (byte)((i * 2) % 12), (byte)((i * 5) % 12), (byte)((i * 7) % 12), 0x00]);
            insts.Add(new InstrumentDef { Id = i, Name = $"Mel{i}", Ad = (byte)(0x08 + (i % 5)), Sr = (byte)(0x40 + (i % 10) * 16), WtPtr = wp, FirstWave = 0x07, BaseProg = i % 8 });
            pat.Add(new TrackerRow { Note = 0x90, Inst = (byte)i });
        }

        int AddSmallWt(byte wave, byte note)
        {
            int wp = tables.WtL.Count + 1;
            tables.WtL.AddRange([wave, 0xFF]);
            tables.WtR.AddRange([note, 0x00]);
            return wp;
        }

        // Protected special instruments (ids 61..65) + sub-layer target (66) -> total 66 > 63 AND WTBL > 255!
        insts.Add(new InstrumentDef { Id = 61, Name = "RmMod", Ad = 0x00, Sr = 0x00, WtPtr = AddSmallWt(0x10, 0x00), FirstWave = 0x08, IsRingmodModulator = true });
        insts.Add(new InstrumentDef { Id = 62, Name = "RmCar", Ad = 0x09, Sr = 0xA8, WtPtr = AddSmallWt(0x15, 0x00), FirstWave = 0x07, IsRingmodCarrier = true });
        insts.Add(new InstrumentDef { Id = 63, Name = "Chord", Ad = 0x09, Sr = 0xA8, WtPtr = AddSmallWt(0x41, 0x04), FirstWave = 0x07, IsChord = true });
        insts.Add(new InstrumentDef { Id = 64, Name = "Combo", Ad = 0x09, Sr = 0xA8, WtPtr = AddSmallWt(0x21, 0x07), FirstWave = 0x07, IsSongLocalCombo = true });
        insts.Add(new InstrumentDef { Id = 66, Name = "SubLayer", Ad = 0x0A, Sr = 0xB8, WtPtr = AddSmallWt(0x41, 0x0C), FirstWave = 0x07, BaseProg = 50 });
        insts.Add(new InstrumentDef
        {
            Id = 65,
            Name = "LayeredLead",
            Ad = 0x09,
            Sr = 0xC8,
            WtPtr = AddSmallWt(0x41, 0x00),
            FirstWave = 0x07,
            BaseProg = 80,
            DualLayerInstId = 66,
            ExtraLayers = [new ExtraVoiceLayerSpec(InstId: 66, CrossChip: true, TargetChipOffset: 1, DetuneCents: 6f, LayerVol: 12)],
        });
        foreach (int id in new[] { 61, 62, 63, 64, 65, 66 })
            pat.Add(new TrackerRow { Note = 0x90, Inst = (byte)id });

        var (prunedInsts, _, prunedTables) = TablePruner.PruneUnusedInstrumentsAndTables(insts, [pat], tables, multispeed: 1);

        Assert.InRange(prunedInsts.Count, 1, Gt2Constants.MaxInstruments);
        Assert.InRange(prunedTables.WtL.Count, 1, Gt2Constants.MaxTableRows);
        Assert.Contains(prunedInsts, i => i.IsRingmodModulator);
        Assert.Contains(prunedInsts, i => i.IsRingmodCarrier);
        Assert.Contains(prunedInsts, i => i.IsChord);
        Assert.Contains(prunedInsts, i => i.IsSongLocalCombo);

        var lead = Assert.Single(prunedInsts, i => i.Name == "LayeredLead");
        Assert.True(lead.DualLayerInstId >= 1 && lead.DualLayerInstId <= prunedInsts.Count);
        Assert.NotNull(lead.ExtraLayers);
        Assert.Single(lead.ExtraLayers!);
        Assert.True(lead.ExtraLayers[0].InstId >= 1 && lead.ExtraLayers[0].InstId <= prunedInsts.Count);
        TablePruner.Validate6502Tables(prunedTables, prunedInsts, throwOnNoWaveform: true);
    }

    [Fact]
    public void ExportGenomeAsInstrument_At254WithMultipleExtraLayers_CapsAt255WithoutTableLeak()
    {
        var instruments = new List<InstrumentDef>(byte.MaxValue);
        for (int i = 1; i <= 254; i++)
            instruments.Add(new InstrumentDef { Id = i, Name = $"I{i}", Ad = 0x09, Sr = 0x88, WtPtr = 1 });

        var tables = new SongTables();
        var emitter = new TableEmitter();
        var genome = new NativeSidGenome
        {
            Ad = 0x09,
            Sr = 0xA8,
            GateTimer = 0x02,
            FirstWave = 0x07,
            WtLen = 1,
        };

        int? first = GenomeTables.ExportGenomeAsInstrument(instruments, tables, emitter, in genome, "Layer1", baseProg: 0);
        int wtCountAt255 = tables.WtL.Count;
        int ptCountAt255 = tables.PtL.Count;
        int ftCountAt255 = tables.FtL.Count;
        int stCountAt255 = tables.StL.Count;
        int? second = GenomeTables.ExportGenomeAsInstrument(instruments, tables, emitter, in genome, "Layer2", baseProg: 0);

        Assert.Equal(byte.MaxValue, first);
        Assert.Null(second);
        Assert.Equal(byte.MaxValue, instruments.Count);
        Assert.All(instruments, i => Assert.InRange(i.Id, 1, byte.MaxValue));
        Assert.Equal(wtCountAt255, tables.WtL.Count);
        Assert.Equal(ptCountAt255, tables.PtL.Count);
        Assert.Equal(ftCountAt255, tables.FtL.Count);
        Assert.Equal(stCountAt255, tables.StL.Count);
    }

    [Fact]
    public void TablePruner_Over63_CollapsesDrumFilterClonesBeforeMelodicBases()
    {
        var tables = new SongTables();
        int wtLead = tables.WtL.Count + 1;
        tables.WtL.Add(0x11); tables.WtR.Add(0x00); tables.AppendWtJump(0);
        int wtDrum = tables.WtL.Count + 1;
        tables.WtL.Add(0x81); tables.WtR.Add(0xC0); tables.AppendWtJump(0);

        int AddStaticFilter(byte mask, byte cutoff)
        {
            int fp = tables.FtL.Count + 1;
            tables.FtL.Add(0x90); tables.FtR.Add((byte)(0x20 | mask));
            tables.FtL.Add(0x00); tables.FtR.Add(cutoff);
            tables.AppendFtJump(0);
            return fp;
        }

        var insts = new List<InstrumentDef>();
        var pat = new List<TrackerRow>();

        // 1 unique low-count melodic lead (must SURVIVE)
        insts.Add(new InstrumentDef { Id = 1, Name = "SF Ocarina", Ad = 0x2F, Sr = 0x85, WtPtr = wtLead, FirstWave = 0xFF, BaseProg = 79 });
        pat.Add(new TrackerRow { Note = 0xA0, Inst = 1 });

        // 10 drum bases + 60 redundant filter-mask clones (total 71 > 63).
        // Even though the clones have IsAutotunedPerc = true and higher usage than the lead,
        // redundant clones must collapse into their own surviving family sibling first!
        int nextId = 2;
        for (int d = 0; d < 10; d++)
        {
            int baseId = nextId++;
            int baseFp = AddStaticFilter(0x01, (byte)(0x30 + d * 4));
            insts.Add(new InstrumentDef
            {
                Id = baseId, Name = $"SL1 Drum {d}", Ad = 0x05, Sr = (byte)(0x10 + d),
                WtPtr = wtDrum, FtPtr = baseFp, IsPerNoteFilter = true, IsAutotunedPerc = true,
            });
            for (int r = 0; r < 10; r++)
                pat.Add(new TrackerRow { Note = 0x90, Inst = (byte)baseId });

            for (int c = 0; c < 6; c++)
            {
                int cloneId = nextId++;
                int cloneFp = AddStaticFilter((byte)(0x02 + (c % 5)), (byte)(0x30 + d * 4 + c));
                insts.Add(new InstrumentDef
                {
                    Id = cloneId, Name = $"SL1 Drum {d}", Ad = 0x05, Sr = (byte)(0x10 + d),
                    WtPtr = wtDrum, FtPtr = cloneFp, IsPerNoteFilter = true, IsAutotunedPerc = true,
                    BakedFromInstId = baseId,
                });
                for (int r = 0; r < 2; r++)
                    pat.Add(new TrackerRow { Note = 0x90, Inst = (byte)cloneId });
            }
        }

        var (prunedInsts, _, _) = TablePruner.PruneUnusedInstrumentsAndTables(insts, [pat], tables, multispeed: 4);

        Assert.Equal(Gt2Constants.MaxInstruments, prunedInsts.Count);
        Assert.Contains(prunedInsts, i => i.Name == "SF Ocarina");
        for (int d = 0; d < 10; d++)
            Assert.Contains(prunedInsts, i => i.Name == $"SL1 Drum {d}");
    }

    [Fact]
    public void TablePruner_Over63_PrefersNarrowerFilterMaskOverWidening0x07()
    {
        var tables = new SongTables();
        int wtDrum = tables.WtL.Count + 1;
        tables.WtL.Add(0x81); tables.WtR.Add(0xC0); tables.AppendWtJump(0);
        int AddBpFilter(byte mask, byte cutoff)
        {
            int fp = tables.FtL.Count + 1;
            tables.FtL.Add(0xA0); tables.FtR.Add(mask);
            tables.FtL.Add(0x00); tables.FtR.Add(cutoff);
            tables.AppendFtJump(0);
            return fp;
        }

        int fpWide = AddBpFilter(0x07, 0x68);   // hijacks all 3 voices
        int fpNarrow = AddBpFilter(0x04, 0x68); // isolates V3 only
        var insts = new List<InstrumentDef>();
        var pat = new List<TrackerRow>();

        // 62 distinct unrelated melodic instruments (fill 62 slots, avoid exact Pass 1 dedup)
        for (int i = 1; i <= 62; i++)
        {
            insts.Add(new InstrumentDef
            {
                Id = i, Name = $"Mel{i}",
                Ad = (byte)(((i / 16) << 4) | (i & 0x0F)),
                Sr = (byte)(((i % 15) << 4) | ((i * 3) & 0x0F)),
                WtPtr = wtDrum,
            });
            for (int r = 0; r < 5; r++)
                pat.Add(new TrackerRow { Note = 0x90, Inst = (byte)i });
        }

        // Drum base (more usages, wide 0x07 mask) + clone (fewer usages, narrow 0x04 mask) -> 64 > 63.
        insts.Add(new InstrumentDef { Id = 63, Name = "SL1 Hat", Ad = 0x06, Sr = 0x07, WtPtr = wtDrum, FtPtr = fpWide, IsPerNoteFilter = true, IsAutotunedPerc = true });
        for (int r = 0; r < 20; r++)
            pat.Add(new TrackerRow { Note = 0x90, Inst = 63 });

        insts.Add(new InstrumentDef { Id = 64, Name = "SL1 Hat", Ad = 0x06, Sr = 0x07, WtPtr = wtDrum, FtPtr = fpNarrow, IsPerNoteFilter = true, IsAutotunedPerc = true, BakedFromInstId = 63 });
        pat.Add(new TrackerRow { Note = 0x90, Inst = 64 });

        var (prunedInsts, _, prunedTables) = TablePruner.PruneUnusedInstrumentsAndTables(insts, [pat], tables, multispeed: 4);

        Assert.Equal(Gt2Constants.MaxInstruments, prunedInsts.Count);
        var hat = Assert.Single(prunedInsts, i => i.Name == "SL1 Hat");
        Assert.True(hat.FtPtr > 0);
        Assert.Equal((byte)0x04, (byte)(prunedTables.FtR[hat.FtPtr - 1] & 0x07));
    }

    [Fact]
    public void TablePruner_Over63_KeepsFilterInsteadOfDryClone_AndPrunesUnreferencedSubLayers()
    {
        var tables = new SongTables();
        int wtDrum = tables.WtL.Count + 1;
        tables.WtL.Add(0x81); tables.WtR.Add(0xC0); tables.AppendWtJump(0);
        int AddBpFilter(byte mask, byte cutoff)
        {
            int fp = tables.FtL.Count + 1;
            tables.FtL.Add(0xA0); tables.FtR.Add(mask);
            tables.FtL.Add(0x00); tables.FtR.Add(cutoff);
            tables.AppendFtJump(0);
            return fp;
        }

        int fpWide = AddBpFilter(0x07, 0x68);
        int fpNarrow = AddBpFilter(0x04, 0x68);
        var insts = new List<InstrumentDef>();
        var pat = new List<TrackerRow>();

        for (int i = 1; i <= 61; i++)
        {
            insts.Add(new InstrumentDef
            {
                Id = i, Name = $"Mel{i}",
                Ad = (byte)(((i / 16) << 4) | (i & 0x0F)),
                Sr = (byte)(((i % 15) << 4) | ((i * 3) & 0x0F)),
                WtPtr = wtDrum,
            });
            for (int r = 0; r < 5; r++)
                pat.Add(new TrackerRow { Note = 0x90, Inst = (byte)i });
        }

        // Unreferenced sub-layer (Id=65) referenced ONLY by DrumLayerInstId on Id=62.
        insts.Add(new InstrumentDef { Id = 62, Name = "SL1 Hat Wide", Ad = 0x06, Sr = 0x07, WtPtr = wtDrum, FtPtr = fpWide, IsPerNoteFilter = true, IsAutotunedPerc = true, DrumLayerInstId = 65 });
        for (int r = 0; r < 20; r++)
            pat.Add(new TrackerRow { Note = 0x90, Inst = 62 });

        insts.Add(new InstrumentDef { Id = 63, Name = "SL1 Hat Dry", Ad = 0x06, Sr = 0x07, WtPtr = wtDrum, FtPtr = 0, IsPerNoteFilter = false, IsAutotunedPerc = true, BakedFromInstId = 62 });
        for (int r = 0; r < 10; r++)
            pat.Add(new TrackerRow { Note = 0x90, Inst = 63 });

        insts.Add(new InstrumentDef { Id = 64, Name = "SL1 Hat Narrow", Ad = 0x06, Sr = 0x07, WtPtr = wtDrum, FtPtr = fpNarrow, IsPerNoteFilter = true, IsAutotunedPerc = true, BakedFromInstId = 62 });
        pat.Add(new TrackerRow { Note = 0x90, Inst = 64 });

        insts.Add(new InstrumentDef { Id = 65, Name = "DeadSubLayer", Ad = 0x09, Sr = 0x15, WtPtr = wtDrum, FtPtr = fpWide, IsPerNoteFilter = true, IsAutotunedPerc = true });

        var (prunedInsts, _, prunedTables) = TablePruner.PruneUnusedInstrumentsAndTables(
            insts, [pat], tables, multispeed: 4);

        Assert.Equal(Gt2Constants.MaxInstruments, prunedInsts.Count);
        Assert.DoesNotContain(prunedInsts, i => i.Name == "DeadSubLayer");
        // Narrow filtered clone (0x04) must merge with its wide same-mode sibling (0x07 -> flipped to 0x04),
        // NOT collapse into the unfiltered ft=00 clone.
        var keptNarrow = Assert.Single(prunedInsts, i => i.Name == "SL1 Hat Narrow");
        Assert.True(keptNarrow.FtPtr > 0);
        Assert.Equal((byte)0x04, (byte)(prunedTables.FtR[keptNarrow.FtPtr - 1] & 0x07));
        Assert.Contains(prunedInsts, i => i.Name == "SL1 Hat Dry" && i.FtPtr == 0);
    }

    [Fact]
    public void TablePruner_Over63_StaticPrefersDynamicSiblingOverDryClone()
    {
        var tables = new SongTables();
        int wtDrum = tables.WtL.Count + 1;
        tables.WtL.Add(0x81); tables.WtR.Add(0xC0); tables.AppendWtJump(0);

        int fpStatic = tables.FtL.Count + 1;
        tables.FtL.AddRange([0xA0, 0x00]); tables.FtR.AddRange([0x04, 0x68]); tables.AppendFtJump(0);

        // Dynamic/swept active filter program (!fa.Ok in TryReadStaticFilter, IsActiveFilterPtr == true).
        int fpDynamic = tables.FtL.Count + 1;
        tables.FtL.AddRange([0xA0, 0x00, 0x04, 0x00]);
        tables.FtR.AddRange([0x04, 0x30, 0x08, 0x70]);
        tables.AppendFtJump(0);

        var insts = new List<InstrumentDef>();
        var pat = new List<TrackerRow>();
        for (int i = 1; i <= 61; i++)
        {
            insts.Add(new InstrumentDef
            {
                Id = i, Name = $"Mel{i}",
                Ad = (byte)(((i / 16) << 4) | (i & 0x0F)),
                Sr = (byte)(((i % 15) << 4) | ((i * 3) & 0x0F)),
                WtPtr = wtDrum,
            });
            for (int r = 0; r < 5; r++)
                pat.Add(new TrackerRow { Note = 0x90, Inst = (byte)i });
        }

        // Dynamic sibling (20 uses), Dry ft=00 sibling (10 uses), Static sibling (1 use) -> 64 > 63.
        insts.Add(new InstrumentDef { Id = 62, Name = "Hat Dyn", Ad = 0x06, Sr = 0x07, WtPtr = wtDrum, FtPtr = fpDynamic, IsPerNoteFilter = true, IsAutotunedPerc = true });
        for (int r = 0; r < 20; r++) pat.Add(new TrackerRow { Note = 0x90, Inst = 62 });

        insts.Add(new InstrumentDef { Id = 63, Name = "Hat Dry", Ad = 0x06, Sr = 0x07, WtPtr = wtDrum, FtPtr = 0, IsPerNoteFilter = false, IsAutotunedPerc = true, BakedFromInstId = 62 });
        for (int r = 0; r < 10; r++) pat.Add(new TrackerRow { Note = 0x90, Inst = 63 });

        insts.Add(new InstrumentDef { Id = 64, Name = "Hat Static", Ad = 0x06, Sr = 0x07, WtPtr = wtDrum, FtPtr = fpStatic, IsPerNoteFilter = true, IsAutotunedPerc = true, BakedFromInstId = 62 });
        pat.Add(new TrackerRow { Note = 0x90, Inst = 64 });

        var (prunedInsts, _, _) = TablePruner.PruneUnusedInstrumentsAndTables(
            insts, [pat], tables, multispeed: 4);

        Assert.Equal(Gt2Constants.MaxInstruments, prunedInsts.Count);
        Assert.DoesNotContain(prunedInsts, i => i.Name == "Hat Static");
        Assert.Contains(prunedInsts, i => i.Name == "Hat Dyn" && i.FtPtr > 0);
        Assert.Contains(prunedInsts, i => i.Name == "Hat Dry" && i.FtPtr == 0);
    }

    [Fact]
    public void TablePruner_Over63_FlippedSurvivingDrumCloneKeepsPercProtection()
    {
        var tables = new SongTables();
        int wtDrum = tables.WtL.Count + 1;
        tables.WtL.Add(0x81); tables.WtR.Add(0xC0); tables.AppendWtJump(0);

        int fpWide = tables.FtL.Count + 1;
        tables.FtL.AddRange([0xA0, 0x00]); tables.FtR.AddRange([0x07, 0x68]); tables.AppendFtJump(0);
        int fpNarrow = tables.FtL.Count + 1;
        tables.FtL.AddRange([0xA0, 0x00]); tables.FtR.AddRange([0x04, 0x68]); tables.AppendFtJump(0);

        var insts = new List<InstrumentDef>();
        var pat = new List<TrackerRow>();
        // 63 melodic instruments (Id 1..63, Mel1 has only 1 usage so it should be dropped AFTER the drum clone flip).
        for (int i = 1; i <= 63; i++)
        {
            insts.Add(new InstrumentDef
            {
                Id = i, Name = $"Mel{i}",
                Ad = (byte)(((i / 16) << 4) | (i & 0x0F)),
                Sr = (byte)(((i % 15) << 4) | ((i * 3) & 0x0F)),
                WtPtr = wtDrum,
            });
            // Drum Narrow ends up with 2 + 20 = 22 usages after Merge 1; Mel1 has 25 (> 22) and Mel2..63 have 30
            // so ONLY IsAutotunedPerc (key2=1) saves Drum Narrow from being dropped in Merge 2.
            int reps = i == 1 ? 25 : 30;
            for (int r = 0; r < reps; r++)
                pat.Add(new TrackerRow { Note = 0x90, Inst = (byte)i });
        }
        // Drum base (64, wide 0x07, 20 uses) + narrow clone (65, narrow 0x04, 2 uses) -> 65 > 63 (2 merges).
        // Merge 1 flips 64 -> 65 (65 is now sole survivor of family 64, famCounts==1).
        // Merge 2 must preserve 65 (IsAutotunedPerc) and drop Mel1 (25 uses > 22), NOT drop 65 as a melody.
        insts.Add(new InstrumentDef { Id = 64, Name = "Drum Base", Ad = 0x06, Sr = 0x07, WtPtr = wtDrum, FtPtr = fpWide, IsPerNoteFilter = true, IsAutotunedPerc = true });
        for (int r = 0; r < 20; r++) pat.Add(new TrackerRow { Note = 0x90, Inst = 64 });

        insts.Add(new InstrumentDef { Id = 65, Name = "Drum Narrow", Ad = 0x06, Sr = 0x07, WtPtr = wtDrum, FtPtr = fpNarrow, IsPerNoteFilter = true, IsAutotunedPerc = true, BakedFromInstId = 64 });
        for (int r = 0; r < 2; r++) pat.Add(new TrackerRow { Note = 0x90, Inst = 65 });

        var (prunedInsts, _, prunedTables) = TablePruner.PruneUnusedInstrumentsAndTables(
            insts, [pat], tables, multispeed: 4);

        Assert.Equal(Gt2Constants.MaxInstruments, prunedInsts.Count);
        var kept = Assert.Single(prunedInsts, i => i.Name == "Drum Narrow");
        Assert.Equal((byte)0x04, (byte)(prunedTables.FtR[kept.FtPtr - 1] & 0x07));
        Assert.DoesNotContain(prunedInsts, i => i.Name == "Mel1");
    }

    [Fact]
    public void TablePruner_OrderLists_DropsUnusedInst1ForContinuationPattern_AndKeepsWhenTrulyUnset()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x11, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00]);

        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Holzfloete", Ad = 0x1A, Sr = 0xE6, WtPtr = 1, FirstWave = 0x09 },
            new() { Id = 2, Name = "SF Ocarina", Ad = 0x2F, Sr = 0x85, WtPtr = 1, FirstWave = 0xFF, IsAutotunedMelodic = true },
        };

        // Pattern 0 sets Inst=2; Pattern 1 continues with Note=0xA8, Inst=0 (valid continuation!).
        var pat0 = new List<TrackerRow> { new() { Note = 0xA0, Inst = 2 } };
        var pat1 = new List<TrackerRow> { new() { Note = 0xA8, Inst = 0 } };
        byte[][] orderSafe = [[0x00, 0x01, 0xFF, 0x00]];

        var (prunedSafe, _, _) = TablePruner.PruneUnusedInstrumentsAndTables(
            insts, [pat0, pat1], tables, multispeed: 4, orderLists: orderSafe);

        Assert.Single(prunedSafe);
        Assert.Equal("SF Ocarina", prunedSafe[0].Name);

        // If a channel starts directly with pat1 (Inst=0 before any Inst>0), Inst 1 MUST be preserved.
        byte[][] orderUnset = [[0x01, 0x00, 0xFF, 0x00]];
        var (prunedUnset, _, _) = TablePruner.PruneUnusedInstrumentsAndTables(
            insts, [pat0, pat1], tables, multispeed: 4, orderLists: orderUnset);

        Assert.Equal(2, prunedUnset.Count);
        Assert.Contains(prunedUnset, i => i.Name == "Holzfloete");
    }

    private static (List<InstrumentDef> Insts, List<List<TrackerRow>> Pats, SongTables Tables) BuildOver63DecayFlipFixture(
        byte baseSr,
        byte trimGateTimer = 7,
        byte trimPtPtr = 0)
    {
        var tables = new SongTables();
        tables.WtL.AddRange([0x11, 0xFF]);
        tables.WtR.AddRange([0x00, 0x00]);
        tables.PtL.AddRange([0x01, 0xFF]);
        tables.PtR.AddRange([0x00, 0x00]);

        // 1..61: unique dummy instruments so total used == 64 (forces 1 merge to 63).
        var insts = new List<InstrumentDef>();
        var pat = new List<TrackerRow>();
        for (int i = 1; i <= 61; i++)
        {
            insts.Add(new InstrumentDef
            {
                Id = i,
                Name = $"D{i:00}",
                Ad = (byte)(((i % 16) << 4) | ((i / 16) % 16)),
                Sr = (byte)(((i / 4) << 4) | ((i * 3) % 16)),
                WtPtr = 1,
                FirstWave = (byte)(0x10 + ((i % 4) << 4)),
                GateTimer = 7,
            });
            for (int k = 0; k < 20; k++)
                pat.Add(new TrackerRow { Note = 0x70, Inst = (byte)i });
        }

        // 62: Family root (Ocarina base), 63: trimmed clone (higher count), 64: tempo-baked base-decay clone (lower count).
        insts.Add(new InstrumentDef
        {
            Id = 62,
            Name = "BaseOc",
            Ad = 0x2F,
            Sr = baseSr,
            WtPtr = 1,
            PtPtr = 0,
            GateTimer = 7,
            FirstWave = 0x11,
        });
        insts.Add(new InstrumentDef
        {
            Id = 63,
            Name = "TrimOc",
            Ad = 0x2C,
            Sr = 0x25,
            WtPtr = 1,
            PtPtr = trimPtPtr,
            GateTimer = trimGateTimer,
            FirstWave = 0x11,
            BakedFromInstId = 62,
        });
        insts.Add(new InstrumentDef
        {
            Id = 64,
            Name = "TempOc",
            Ad = 0x2F,
            Sr = 0x25,
            WtPtr = 1,
            PtPtr = 0,
            GateTimer = 7,
            FirstWave = 0x11,
            BakedFromInstId = 62,
        });

        for (int k = 0; k < 10; k++)
            pat.Add(new TrackerRow { Note = 0x80, Inst = 62, Cmd = 0x04, Data = 0x11 });
        for (int k = 0; k < 5; k++)
            pat.Add(new TrackerRow { Note = 0x82, Inst = 63 });
        // Occupy TempOc's FX slot so Pass 1.5 lossless Sr->CmdSetSr collapse leaves all 64
        // instruments active, forcing the >63 DecayFlip merge decision to run.
        pat.Add(new TrackerRow { Note = 0x84, Inst = 64, Cmd = 0x04, Data = 0x11 });

        return (insts, [pat], tables);
    }

    [Fact]
    public void DecayFlip_PreservesBaseDecayOverTrimmedSibling()
    {
        var (insts, pats, tables) = BuildOver63DecayFlipFixture(baseSr: 0x85);
        var (pruned, _, _) = TablePruner.PruneUnusedInstrumentsAndTables(insts, pats, tables, multispeed: 4);

        Assert.Equal(63, pruned.Count);
        Assert.Contains(pruned, i => i.Name == "TempOc" && i.Ad == 0x2F && i.Sr == 0x25);
        Assert.DoesNotContain(pruned, i => i.Name == "TrimOc");
    }

    [Fact]
    public void DecayFlip_DoesNotFlipWhenBaseSustainIsMax()
    {
        var (insts, pats, tables) = BuildOver63DecayFlipFixture(baseSr: 0xF5);
        var (pruned, _, _) = TablePruner.PruneUnusedInstrumentsAndTables(insts, pats, tables, multispeed: 4);

        Assert.Equal(63, pruned.Count);
        Assert.Contains(pruned, i => i.Name == "TrimOc" && i.Ad == 0x2C && i.Sr == 0x25);
        Assert.DoesNotContain(pruned, i => i.Name == "TempOc");
    }

    [Fact]
    public void DecayFlip_DoesNotFlipWhenHardwareFieldsDiffer()
    {
        var (insts, pats, tables) = BuildOver63DecayFlipFixture(baseSr: 0x85, trimGateTimer: 6, trimPtPtr: 1);
        var (pruned, _, _) = TablePruner.PruneUnusedInstrumentsAndTables(insts, pats, tables, multispeed: 4);

        Assert.Equal(63, pruned.Count);
        Assert.Contains(pruned, i => i.Name == "TrimOc" && i.Ad == 0x2C && i.Sr == 0x25);
        Assert.DoesNotContain(pruned, i => i.Name == "TempOc");
    }
}
