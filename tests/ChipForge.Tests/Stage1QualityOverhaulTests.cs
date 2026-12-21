using ChipForge.Core;
using ChipForge.Core.Accompaniment;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

public sealed class Stage1QualityOverhaulTests
{
    [Fact]
    public unsafe void Mod256_SymbolicJumpTargets_Above255_CompactWithoutWraparoundOrHang()
    {
        var tables = new SongTables();
        var emitter = new TableEmitter(tables);

        // Append 260 dummy unreachable rows so the real looping wavetable starts past row 255 (> byte.MaxValue).
        for (int i = 0; i < 260; i++)
        {
            tables.WtL.Add(0x41);
            tables.WtR.Add((byte)(i & 0x0F));
        }

        var genome = new NativeSidGenome
        {
            Ad = 0x08,
            Sr = 0xA6,
            FirstWave = 0xFF,
            GateTimer = 0x07,
            WtLen = 3,
            WtLoop = 1,
        };
        genome.WtWave[0] = 0x41; genome.WtNote[0] = 0x00;
        genome.WtWave[1] = 0x21; genome.WtNote[1] = 0x0C;
        genome.WtWave[2] = 0x41; genome.WtNote[2] = 0x00;

        int rawWtPtr = emitter.AppendWavetable(tables, in genome);
        Assert.True(rawWtPtr > 255);
        Assert.True(tables.HasJumpTargetAbove255());
        Assert.Equal(rawWtPtr + 1, tables.GetWtJumpTarget(rawWtPtr + 3));

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "HighPtrLoop", Ad = 0x08, Sr = 0xA6, WtPtr = rawWtPtr, FirstWave = 0xFF },
        };
        var patterns = new List<List<TrackerRow>>
        {
            new()
            {
                new TrackerRow { Note = 0x6C, Inst = 1 },
                new TrackerRow { Note = Gt2Constants.NoteRest },
            },
        };

        var (prunedInsts, _, prunedTables) = TablePruner.PruneUnusedInstrumentsAndTables(
            instruments, patterns, tables, multispeed: 4);

        Assert.Single(prunedInsts);
        Assert.True(prunedTables.WtL.Count <= 255);
        int newWtPtr = prunedInsts[0].WtPtr;
        Assert.InRange(newWtPtr, 1, prunedTables.WtL.Count);
        Assert.Equal(Gt2Constants.TableEndJump, prunedTables.WtL[newWtPtr + 2]);
        // Loop target must point exactly to row newWtPtr + 1 (not wrapped modulo 256!).
        Assert.Equal((byte)(newWtPtr + 1), prunedTables.WtR[newWtPtr + 2]);

        var warnings = TablePruner.Validate6502Tables(prunedTables, prunedInsts, throwOnNoWaveform: true);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Validate6502Tables_RejectsFFToFFChainAndDetectsNoWaveform()
    {
        // 1. FF -> FF jump chain must throw (6502 CPU hang hazard, as seen in WT[5A]: FF 45 -> WT[45]: FF 00)
        var hangTables = new SongTables();
        hangTables.WtL.Add(0x41); hangTables.WtR.Add(0x00);
        hangTables.WtL.Add(0xFF); hangTables.WtR.Add(0x00); // row 2: FF 00
        hangTables.WtL.Add(0x81); hangTables.WtR.Add(0xD0);
        hangTables.WtL.Add(0xFF); hangTables.WtR.Add(0x02); // row 4: FF 02 -> lands on FF 00!
        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "HangInst", WtPtr = 3, FirstWave = 0xFF },
        };
        Assert.Throws<InvalidOperationException>(() => TablePruner.Validate6502Tables(hangTables, insts));

        // 2. NO_WF wavetable ([F5:5C, F6:09, FF:00] with FW=FF) yields warning when non-strict, throws when strict
        var noWfTables = new SongTables();
        noWfTables.WtL.Add(0xF5); noWfTables.WtR.Add(0x5C);
        noWfTables.WtL.Add(0xF6); noWfTables.WtR.Add(0x09);
        noWfTables.WtL.Add(0xFF); noWfTables.WtR.Add(0x00);
        var noWfInsts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "NoWfInst", WtPtr = 1, FirstWave = 0xFF },
        };
        var warns = TablePruner.Validate6502Tables(noWfTables, noWfInsts, throwOnNoWaveform: false);
        Assert.Single(warns);
        Assert.Throws<InvalidOperationException>(() => TablePruner.Validate6502Tables(noWfTables, noWfInsts, throwOnNoWaveform: true));
    }

    [Fact]
    public void CompactForPlaybackSnapshot_PreservesCallerTrackerIdsWhileCompactingOver255Rows()
    {
        var tables = new SongTables();
        for (int i = 0; i < 260; i++)
        {
            tables.WtL.Add(0x11);
            tables.WtR.Add(0x00);
        }
        int usedWtPtr = tables.WtL.Count + 1;
        tables.WtL.Add(0x41); tables.WtR.Add(0x00);
        tables.AppendWtJump(usedWtPtr);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "UnusedSlot1", WtPtr = 1, FirstWave = 0xFF },
            new() { Id = 7, Name = "ActiveSlot7", WtPtr = usedWtPtr, FirstWave = 0xFF },
        };
        var chRows = new TrackerRow[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[8];
            for (int r = 0; r < 8; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        chRows[0][0] = new TrackerRow { Note = 0x6C, Inst = 7 };

        var (snapInsts, snapRows, snapTables) = TablePruner.CompactForPlaybackSnapshot(
            instruments, chRows, totalRows: 8, tables, multispeed: 4);

        // Caller state must remain untouched (ID 7 still intact for interactive Tracker UI):
        Assert.Equal(2, instruments.Count);
        Assert.Equal(7, instruments[1].Id);
        Assert.Equal((byte)7, chRows[0][0].Inst);
        Assert.True(tables.WtL.Count > 255);

        // Snapshot passed to audio_player.rs must be compacted <= 255, valid, and keep intact WtPtr & ADSR:
        Assert.True(snapTables.WtL.Count <= 255);
        Assert.Single(snapInsts);
        Assert.InRange(snapInsts[0].WtPtr, 1, snapTables.WtL.Count);
        Assert.Equal(instruments[1].Ad, snapInsts[0].Ad);
        Assert.Equal(instruments[1].GateTimer, snapInsts[0].GateTimer);
        Assert.Equal((byte)1, snapRows[0][0].Inst);
        TablePruner.Validate6502Tables(snapTables, snapInsts, throwOnNoWaveform: true);
    }

    [Fact]
    public void GetOrCreateSectionManagedClone_NeverMapsAutotunedPercToHolzfloeteWhenAt255Capacity()
    {
        var tables = new SongTables();
        tables.WtL.Add(0x41); tables.WtR.Add(0x00); tables.AppendWtJump(0);
        int fp1 = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x57);
        tables.FtL.Add(0x00); tables.FtR.Add(0x30);
        tables.AppendFtJump(0);
        int fp2 = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterHp); tables.FtR.Add(0x47);
        tables.FtL.Add(0x00); tables.FtR.Add(0xC0);
        tables.AppendFtJump(0);

        // Fill instruments to byte.MaxValue (255) with Id=1 'Holzfloete' (BaseProg=null, FtPtr=0).
        var instruments = new List<InstrumentDef>(byte.MaxValue)
        {
            new() { Id = 1, Name = "Holzfloete", Ad = 0x1A, Sr = 0xE6, WtPtr = 1, FtPtr = 0, BaseProg = null },
        };
        for (int id = 2; id <= 253; id++)
            instruments.Add(new InstrumentDef { Id = id, Name = $"Filler{id}", Ad = 0x09, Sr = 0xA8, WtPtr = 1, FtPtr = 0, BaseProg = 10 });

        // Id=254 melodic filtered owner, Id=255 autotuned filtered drum (BaseProg == null!)
        instruments.Add(new InstrumentDef { Id = 254, Name = "SF Lead", Ad = 0x09, Sr = 0xA8, WtPtr = 1, FtPtr = fp1, IsPerNoteFilter = true, IsAutotunedMelodic = true, BaseProg = 87 });
        instruments.Add(new InstrumentDef { Id = 255, Name = "SF Dr Pedal Hi-", Ad = 0x06, Sr = 0x47, WtPtr = 1, FtPtr = fp2, IsPerNoteFilter = true, IsAutotunedPerc = true, BaseProg = null });

        const int totalRows = 260;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        // Row 0 conflict: Lead (fp1) on Ch0 + Drum (fp2) on Ch2; Row 4 second drum hit so IsSafeToClearFtPtr returns false.
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 254 };
        chRows[2][0] = new TrackerRow { Note = 0x60, Inst = 255 };
        chRows[2][4] = new TrackerRow { Note = 0x60, Inst = 255 };
        // Reference all remaining 253 filler instruments (Id=1..253) on later rows so all 255 slots are genuinely active.
        for (int id = 1; id <= 253; id++)
            chRows[1][5 + id] = new TrackerRow { Note = 0x60, Inst = (byte)id };

        var origInstFp = new Dictionary<int, int> { [254] = fp1, [255] = fp2 };
        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0);

        Assert.NotEqual((byte)1, chRows[2][0].Inst);
        Assert.Equal((byte)255, chRows[2][0].Inst);
        // Verify Stage3 actually neutralized the conflicting drum filter instead of being a no-op:
        Assert.Equal(0, instruments[254].FtPtr);
        Assert.False(instruments[254].IsPerNoteFilter);
    }

    [Fact]
    public void GetOrCreateSectionManagedClone_ClonesAbove63WithoutClearingOrigFtPtr()
    {
        var tables = new SongTables();
        tables.WtL.Add(0x41); tables.WtR.Add(0x00); tables.AppendWtJump(0);
        int fp1 = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x57);
        tables.FtL.Add(0x00); tables.FtR.Add(0x30);
        tables.AppendFtJump(0);
        int fp2 = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterHp); tables.FtR.Add(0x47);
        tables.FtL.Add(0x00); tables.FtR.Add(0xC0);
        tables.AppendFtJump(0);

        var instruments = new List<InstrumentDef>(Gt2Constants.MaxInstruments)
        {
            new() { Id = 1, Name = "Holzfloete", Ad = 0x1A, Sr = 0xE6, WtPtr = 1, FtPtr = 0, BaseProg = null },
        };
        for (int id = 2; id <= 61; id++)
            instruments.Add(new InstrumentDef { Id = id, Name = $"Filler{id}", Ad = 0x09, Sr = 0xA8, WtPtr = 1, FtPtr = 0, BaseProg = 10 });
        instruments.Add(new InstrumentDef { Id = 62, Name = "SF Lead", Ad = 0x09, Sr = 0xA8, WtPtr = 1, FtPtr = fp1, IsPerNoteFilter = true, IsAutotunedMelodic = true, BaseProg = 87 });
        instruments.Add(new InstrumentDef { Id = 63, Name = "SF Dr Pedal Hi-", Ad = 0x06, Sr = 0x47, WtPtr = 1, FtPtr = fp2, IsPerNoteFilter = true, IsAutotunedPerc = true, BaseProg = null });

        const int totalRows = 68;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 62 };
        chRows[2][0] = new TrackerRow { Note = 0x60, Inst = 63 };
        chRows[2][4] = new TrackerRow { Note = 0x60, Inst = 63 };
        for (int id = 1; id <= 61; id++)
            chRows[1][5 + id] = new TrackerRow { Note = 0x60, Inst = (byte)id };

        var origInstFp = new Dictionary<int, int> { [62] = fp1, [63] = fp2 };
        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0);

        Assert.True(instruments.Count > Gt2Constants.MaxInstruments, $"Expected clone above 63, got {instruments.Count}");
        Assert.True(instruments[62].FtPtr > 0, "Expected original drum FtPtr to remain active (not cleared to 0)");
        Assert.Equal(Gt2Constants.FilterHp, tables.FtL[instruments[62].FtPtr - 1]);
        Assert.True(instruments[62].IsPerNoteFilter);
        Assert.True(chRows[2][0].Inst > Gt2Constants.MaxInstruments, $"Expected row 0 drum to use clone > 63, got {chRows[2][0].Inst}");
        Assert.Equal(0, instruments[chRows[2][0].Inst - 1].FtPtr);
    }

    [Fact]
    public void IsNeutralUnmodifiedStrophePlan_DistinguishesUntouchedNeutralFromEditedOrAuditioned()
    {
        var neutral = new List<StrophePlanEntry>
        {
            new()
            {
                StropheIndex = 1,
                LeadOrnamentLevel = 0,
                AccompanimentSlots =
                [
                    new StropheAccompanimentSlot { RoleId = "discantus", SourceTrackIndex = 1, DynamicsScale = 1.0, Muted = false },
                    new StropheAccompanimentSlot { RoleId = "percussion", SourceTrackIndex = 2, DynamicsScale = 1.0, Muted = false },
                ],
            },
        };
        Assert.True(MedievalTheory.IsNeutralUnmodifiedStrophePlan(neutral));

        // Assigning LeadSidInstrumentId (as C166 does without calling MarkArrangementEdited) makes it active!
        var withLeadInst = neutral.Select(s => s.Clone()).ToList();
        withLeadInst[0].LeadSidInstrumentId = 2;
        Assert.False(MedievalTheory.IsNeutralUnmodifiedStrophePlan(withLeadInst));

        // Muting a slot (as ToggleSlotAuditionAsync does) makes it active!
        var auditionMuted = neutral.Select(s => s.Clone()).ToList();
        auditionMuted[0].AccompanimentSlots[1].Muted = true;
        Assert.False(MedievalTheory.IsNeutralUnmodifiedStrophePlan(auditionMuted));

        // Synthetic accompaniment slot (SourceTrackIndex == null) makes it active!
        var withSynthSlot = neutral.Select(s => s.Clone()).ToList();
        withSynthSlot[0].AccompanimentSlots.Add(new StropheAccompanimentSlot { RoleId = "bordun", SourceTrackIndex = null });
        Assert.False(MedievalTheory.IsNeutralUnmodifiedStrophePlan(withSynthSlot));
    }

    [Fact]
    public void FilterSovereignty_IsExplicitlyDryLayer_ProtectsDry2vLayerWithoutDroppingRegularSecFilteredVoice()
    {
        var tables = new SongTables();
        int fpSec = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x47); // Mask = 0x07 (all 3 voices)
        tables.FtL.Add(0x00); tables.FtR.Add(0x28);
        tables.AppendFtJump(0);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "FilteredLead", Ad = 0x09, Sr = 0xA8, FtPtr = 0, SidFontTierKind = SidFontTierKinds.Filtered1v, IsExplicitlyDryLayer = false },
            new() { Id = 2, Name = "DryCross2vSub", Ad = 0x09, Sr = 0xA8, FtPtr = 0, SidFontTierKind = SidFontTierKinds.CrossSid2v, IsExplicitlyDryLayer = true },
            new() { Id = 3, Name = "RegularSecPad", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsExplicitlyDryLayer = false },
        };
        var origInstFp = new Dictionary<int, int> { [1] = fpSec, [2] = 0, [3] = 0 };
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
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1 }; // V0 filtered lead
        chRows[1][0] = new TrackerRow { Note = 0x6C, Inst = 2 }; // V1 dry CrossSid2v layer -> must be excluded (bit 1 = 0)
        chRows[2][0] = new TrackerRow { Note = 0x64, Inst = 3 }; // V2 regular pad -> must stay filtered (bit 2 = 1)

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 16, instruments, tables, origInstFp,
            secFtMap: secFtMap, getSecIdFn: _ => 0);

        int placedPtr = 0;
        for (int c = 0; c < 3; c++)
        {
            if (chRows[c][0].Cmd == Gt2Constants.CmdSetFilterPtr)
                placedPtr = chRows[c][0].Data;
        }
        Assert.True(placedPtr > 0);
        int effMask = tables.FtR[placedPtr - 1] & 0x07;
        Assert.Equal(0x05, effMask); // V0 (bit 0) + V2 (bit 2) filtered; V1 (bit 1, DryCross2vSub) excluded!
    }

    [Fact]
    public void FilterSovereignty_ViterbiDryTwinSubstitution_CleansUpOrphanedSl1SubLayerNotes()
    {
        var tables = new SongTables();
        int fpA = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x47);
        tables.FtL.Add(0x00); tables.FtR.Add(0x20);
        tables.AppendFtJump(0);
        int fpB = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterHp); tables.FtR.Add(0x67);
        tables.FtL.Add(0x00); tables.FtR.Add(0xD0);
        tables.AppendFtJump(0);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Filt2vPrimary", Ad = 0x09, Sr = 0xA8, FtPtr = fpA, IsPerNoteFilter = true, DualLayerInstId = 2, SidFontTierKind = SidFontTierKinds.SameChip2v },
            new() { Id = 2, Name = "SL1 Partner", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsExplicitlyDryLayer = true, SidFontTierKind = SidFontTierKinds.SameChip2v },
            new() { Id = 3, Name = "Dry1vTwin", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsExplicitlyDryLayer = true, SidFontTierKind = SidFontTierKinds.Dry1v },
            new() { Id = 4, Name = "StrongFilterOwner", Ad = 0x09, Sr = 0xA8, FtPtr = fpB, IsPerNoteFilter = true, SidFontTierKind = SidFontTierKinds.Filtered1v },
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

        // Ch0 plays strong filtered owner (no dry twin -> wins chip filter);
        // Ch1 plays Filt2vPrimary (cheap dry twin = 0.20 -> Viterbi swaps to Dry1vTwin);
        // Ch2 holds its SL1 secondary-layer note placed earlier by Stage3Fx.ApplyDualVoiceLayering.
        var sl1Ev = new QuantizedEvent { Id = 99, R0 = 0, R1 = 8, Pitch = 64, IsLayerSecondary = true };
        chRows[0][0] = new TrackerRow { Note = 0x74, Inst = 4 };
        chRows[1][0] = new TrackerRow { Note = 0x6C, Inst = 1 };
        chRows[2][0] = new TrackerRow { Note = 0x6C, Inst = 2 };
        for (int r = 0; r < 8; r++)
            chActiveEv[2][r] = sl1Ev;
        chRows[2][8] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var origInstFp = new Dictionary<int, int> { [1] = fpA, [2] = 0, [3] = 0, [4] = fpB };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback> { [1] = new(3, 0.20) };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 16, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        // Ch1 swapped to Dry1vTwin (Id 3) -> orphaned SL1 note + KeyOff on Ch2 must be cleared!
        Assert.Equal((byte)3, chRows[1][0].Inst);
        Assert.Equal(Gt2Constants.NoteRest, chRows[2][0].Note);
        Assert.Equal((byte)0, chRows[2][0].Inst);
        Assert.Equal(Gt2Constants.NoteRest, chRows[2][8].Note);
    }

    [Fact]
    public void VoiceScoring_WindowedSalience_PreservesEarlyLeadWhenHighSoloEntersLate()
    {
        // Pad (Trk 0) + 6-note strummed Guitar (Trk 1, high raw note count) + early Lead 8 (Trk 2, rows 0..64)
        // + late Ocarina (Trk 3, rows 64..128, much higher AvgPitch).
        var events = new List<QuantizedEvent>();
        int id = 1;
        // Pad (long chords)
        for (int r = 0; r < 128; r += 32)
        {
            events.Add(new QuantizedEvent { Id = id++, Trk = 0, Prog = 50, Pitch = 55, R0 = r, R1 = r + 32, Vel = 70, Dyn = 0.65 });
            events.Add(new QuantizedEvent { Id = id++, Trk = 0, Prog = 50, Pitch = 59, R0 = r, R1 = r + 32, Vel = 70, Dyn = 0.65 });
            events.Add(new QuantizedEvent { Id = id++, Trk = 0, Prog = 50, Pitch = 62, R0 = r, R1 = r + 32, Vel = 70, Dyn = 0.65 });
        }
        // 6-note strummed Guitar (many raw notes, high polyphony, top pitch 76 > Lead 8's 74 so rk==0 promotion cannot mask broken PrefCh!)
        int[] strumPitches = [50, 55, 59, 62, 67, 76];
        for (int r = 0; r < 128; r += 4)
        {
            foreach (int sp in strumPitches)
                events.Add(new QuantizedEvent { Id = id++, Trk = 1, Prog = 26, Pitch = sp, R0 = r, R1 = r + 2, Vel = 80, Dyn = 0.70 });
        }
        // Early Lead 8 (monophonic, pitch 74, rows 0..64)
        for (int r = 0; r < 64; r += 4)
            events.Add(new QuantizedEvent { Id = id++, Trk = 2, Prog = 87, Pitch = 74, R0 = r, R1 = r + 3, Vel = 105, Dyn = 0.90 });
        // Late Ocarina (monophonic, pitch 88, rows 64..128)
        for (int r = 64; r < 128; r += 4)
            events.Add(new QuantizedEvent { Id = id++, Trk = 3, Prog = 79, Pitch = 88, R0 = r, R1 = r + 3, Vel = 105, Dyn = 0.90 });

        var alloc = ChannelAllocator.AllocateThreeChannels(
            events, totalRows: 128, autotune: false, secPerRow: 0.08, barRows: 16, numSids: 1, returnSounding: true);

        // Windowed VoiceScoring must give early Lead 8 (pitch 74) Ch0 even though Guitar's top strum pitch is 76 (> 74),
        // and then hand Ch0 to late Ocarina (pitch 88) once Ocarina enters at row 64!
        byte leadGtNote = (byte)MidiParser.MidiPitchToGt(74);
        byte ocarinaGtNote = (byte)MidiParser.MidiPitchToGt(88);
        int leadOnCh0 = 0;
        for (int r = 0; r < 64; r += 4)
        {
            if (alloc.ChRows[0][r].Note == leadGtNote)
                leadOnCh0++;
        }
        int ocarinaOnCh0 = 0;
        for (int r = 64; r < 128; r += 4)
        {
            if (alloc.ChRows[0][r].Note == ocarinaGtNote)
                ocarinaOnCh0++;
        }
        Assert.True(leadOnCh0 >= 12, $"Expected early Lead 8 (pitch 74) to beat Guitar (pitch 76) on Ch0 in rows 0..64, got {leadOnCh0}/16.");
        Assert.True(ocarinaOnCh0 >= 12, $"Expected late Ocarina (pitch 88) to take Ch0 in rows 64..128, got {ocarinaOnCh0}/16.");
    }

    [Fact]
    public void ViterbiDryTwinSubstitution_PreservesChip0FilterCmdOnOrphanedSubLayerRow()
    {
        var tables = new SongTables();
        tables.WtL.Add(0x41); tables.WtR.Add(0x00); tables.AppendWtJump(0);
        int fp1 = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x47);
        tables.FtL.Add(0x00); tables.FtR.Add(0x28);
        tables.AppendFtJump(0);
        int fp2 = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterHp); tables.FtR.Add(0x47);
        tables.FtL.Add(0x00); tables.FtR.Add(0xB8);
        tables.AppendFtJump(0);

        // 2-SID setup: Chip 0 (ch 0..2) has a 0x0A filter command on ch 0 row 0.
        // Chip 1 (ch 3..5): ch 3 has Primary (id 1, fp1) & ch 4 has stronger Primary (id 2, fp2, dual-layer -> SL1 id 3 on ch 0).
        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "SF Owner", WtPtr = 1, FtPtr = fp1, IsPerNoteFilter = true, IsAutotunedMelodic = true, SidFontTierKind = "filtered_1v" },
            new() { Id = 2, Name = "SF Cross2v", WtPtr = 1, FtPtr = fp2, IsPerNoteFilter = true, IsAutotunedMelodic = true, SidFontTierKind = "cross_sid_2v", DualLayerInstId = 3 },
            new() { Id = 3, Name = "SF Cross2v SL1", WtPtr = 1, FtPtr = 0, IsAutotunedMelodic = true, IsExplicitlyDryLayer = true },
            new() { Id = 4, Name = "SF Cross2v DryTwin", WtPtr = 1, FtPtr = 0, IsAutotunedMelodic = true, SidFontTierKind = "dry_1v", IsExplicitlyDryLayer = true },
        };
        var chRows = new TrackerRow[6][];
        var chActiveEv = new QuantizedEvent?[6][];
        for (int c = 0; c < 6; c++)
        {
            chRows[c] = new TrackerRow[8];
            chActiveEv[c] = new QuantizedEvent?[8];
            for (int r = 0; r < 8; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        var evOwner = new QuantizedEvent { Id = 1, Trk = 0, Prog = 80, Pitch = 72, R0 = 0, R1 = 8, PrefCh = 3, Prio = 12 };
        var evCross = new QuantizedEvent { Id = 2, Trk = 1, Prog = 26, Pitch = 60, R0 = 0, R1 = 4, PrefCh = 4, Prio = 4 };
        var evSl1 = new QuantizedEvent { Id = 3, Trk = 1, Prog = 26, Pitch = 60, R0 = 0, R1 = 4, PrefCh = 0, Prio = 4, IsLayerSecondary = true };

        chRows[3][0] = new TrackerRow { Note = 0x70, Inst = 1 };
        chRows[4][0] = new TrackerRow { Note = 0x64, Inst = 2 };
        // Chip 0 channel 0 already carries a 0x0A filter command alongside the SL1 note:
        chRows[0][0] = new TrackerRow { Note = 0x64, Inst = 3, Cmd = Gt2Constants.CmdSetFilterPtr, Data = (byte)fp1 };
        for (int r = 0; r < 8; r++) chActiveEv[3][r] = evOwner;
        for (int r = 0; r < 4; r++) { chActiveEv[4][r] = evCross; chActiveEv[0][r] = evSl1; }

        var dryTwinMap = new Dictionary<int, Stage3Fx.DryTwinFallback> { [2] = new(4, 0.2) };
        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 8, instruments, tables,
            origInstFp: new Dictionary<int, int> { [1] = fp1, [2] = fp2 },
            secFtMap: null, getSecIdFn: _ => 0, chipChTuple: (3, 4, 5), dryTwinFallbacks: dryTwinMap);

        Assert.Equal((byte)4, chRows[4][0].Inst);
        Assert.Equal(Gt2Constants.NoteRest, chRows[0][0].Note);
        Assert.Equal((byte)0, chRows[0][0].Inst);
        // Critical: Chip 0's 0x0A filter command on row 0 MUST survive SL1 cleanup!
        Assert.Equal(Gt2Constants.CmdSetFilterPtr, chRows[0][0].Cmd);
        Assert.Equal((byte)fp1, chRows[0][0].Data);
    }

    [Fact]
    public void Validate6502Tables_Recognizes0xF7SetWaveAnd0xF8Jump()
    {
        var tables = new SongTables();
        // WT 1: 0xF7 0x41 (CMD_SET_WAVE -> 0x41) then 0xFF 0x00
        tables.WtL.Add(0xF7); tables.WtR.Add(0x41);
        tables.AppendWtJump(0);
        // WT 3: 0xF8 0x05 (jump to row 5), row 4 dummy, row 5: 0x21 0x00, row 6: 0xFF 0x00
        tables.WtL.Add(0xF8); tables.WtR.Add(0x05);
        tables.AppendWtJump(0);
        tables.WtL.Add(0x21); tables.WtR.Add(0x00);
        tables.AppendWtJump(0);

        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "ViaF7", WtPtr = 1, FirstWave = 0xFF },
            new() { Id = 2, Name = "ViaF8", WtPtr = 3, FirstWave = 0xFF },
        };

        var warnings = TablePruner.Validate6502Tables(tables, insts, throwOnNoWaveform: true);
        Assert.Empty(warnings);
    }

    [Fact]
    public void IsNeutralUnmodifiedStrophePlan_RejectsCustomRoleId()
    {
        var editedRole = new List<StrophePlanEntry>
        {
            new()
            {
                StropheIndex = 1,
                LeadOrnamentLevel = 0,
                AccompanimentSlots =
                [
                    new StropheAccompanimentSlot { RoleId = "bass", SourceTrackIndex = 1, DynamicsScale = 1.0, Muted = false },
                ],
            },
        };
        Assert.False(MedievalTheory.IsNeutralUnmodifiedStrophePlan(editedRole));
    }

    [Fact]
    public void PrimaryLayerVol_ScalesEmittedSustainBelowBaseS()
    {
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, Prog = 40, Pitch = 69, R0 = 0, R1 = 12, Vel = 120, Dyn = 1.0, PrefCh = 0, Prio = 12, ForcedInst = 1 },
        };

        var preseeded = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "QuietPrimary",
                Ad = 0x08,
                Sr = 0xE6, // BaseS = 14, BaseR = 6
                PrimaryLayerVol = 7, // ~47% -> effBaseS = round(14 * 7/15) = 7 < 14
                FirstWave = 0xFF,
                GateTimer = 0x07,
            },
        };
        var preseededWt = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [1] = [(0x41, 0x00), (0xFF, 0x00)],
        };

        var alloc = ChannelAllocator.AllocateThreeChannels(
            events, totalRows: 16, autotune: false, secPerRow: 0.08, barRows: 16, numSids: 1,
            allowClassicFallback: false, preseededInstruments: preseeded, preseededWavetables: preseededWt);

        // Ch0 row 0 must emit CmdSetSr (0x06) scaling sustain down from 0xE (14) to ~0x7 (7), preserving release 0x6.
        Assert.Equal(Gt2Constants.CmdSetSr, alloc.ChRows[0][0].Cmd);
        int emittedS = (alloc.ChRows[0][0].Data >> 4) & 0x0F;
        int emittedR = alloc.ChRows[0][0].Data & 0x0F;
        Assert.Equal(7, emittedS);
        Assert.Equal(6, emittedR);
    }

    [Fact]
    public void EvaluateAccompanimentAndStropheGating_NullOrEmptyPlanUnderAuto_DoesNotExpandOrSynthesize()
    {
        var (_, _, runAccNull, expandNull) =
            MedievalTheory.EvaluateAccompanimentAndStropheGating(null, AccompanimentMode.Auto, strophes: null);
        Assert.False(runAccNull);
        Assert.False(expandNull);

        var (_, _, runAccEmpty, expandEmpty) =
            MedievalTheory.EvaluateAccompanimentAndStropheGating([], AccompanimentMode.Auto, strophes: null);
        Assert.False(runAccEmpty);
        Assert.False(expandEmpty);

        // Explicit strophes >= 2 or AccompanimentMode.On still opt in cleanly.
        var (_, _, runAccSt2, expandSt2) =
            MedievalTheory.EvaluateAccompanimentAndStropheGating(null, AccompanimentMode.Auto, strophes: 2);
        Assert.False(runAccSt2);
        Assert.True(expandSt2);

        var (_, _, runAccOn, expandOn) =
            MedievalTheory.EvaluateAccompanimentAndStropheGating(null, AccompanimentMode.On, strophes: null);
        Assert.True(runAccOn);
        Assert.True(expandOn);

        var (_, _, runAccOnSt1, expandOnSt1) =
            MedievalTheory.EvaluateAccompanimentAndStropheGating(null, AccompanimentMode.On, strophes: 1);
        Assert.True(runAccOnSt1);
        Assert.False(expandOnSt1);
    }
}
