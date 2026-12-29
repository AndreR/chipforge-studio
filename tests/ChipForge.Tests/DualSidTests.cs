using ChipForge.Core;

namespace ChipForge.Tests;

public class DualSidTests
{
    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 5)]
    [InlineData(4, 3)]
    [InlineData(5, 4)]
    [InlineData(6, 8)]
    [InlineData(7, 6)]
    [InlineData(8, 7)]
    public void RingmodModulatorOf_IsStrictlyChipLocal(int targetCh, int expectedModCh)
    {
        Assert.Equal(expectedModCh, DualSid.RingmodModulatorOf(targetCh));
        Assert.Equal(DualSid.SidChipOf(targetCh), DualSid.SidChipOf(expectedModCh));
    }

    [Fact]
    public void ResolveSidModels_ExpandsAndValidatesPerChip()
    {
        Assert.Equal(["8580"], DualSid.ResolveSidModels("8580", 1));
        Assert.Equal(["8580", "6581"], DualSid.ResolveSidModels("8580", 2, ["8580", "6581"]));
        Assert.Equal(["6581", "6581", "6581"], DualSid.ResolveSidModels("6581", 3));
    }

    [Fact]
    public void PatchPsidHeaderFlags_SetsModelAndSidAddresses()
    {
        byte[] dummyPsid = new byte[124];
        dummyPsid[0] = (byte)'P';
        dummyPsid[1] = (byte)'S';
        dummyPsid[2] = (byte)'I';
        dummyPsid[3] = (byte)'D';
        dummyPsid[4] = 0x00;
        dummyPsid[5] = 0x02; // PSID v2

        byte[] patched8580 = DualSid.PatchPsidHeaderFlags(dummyPsid, "8580", 1);
        Assert.Equal(0x20, patched8580[0x77] & 0x30);

        byte[] patched6581 = DualSid.PatchPsidHeaderFlags(dummyPsid, "6581", 1);
        Assert.Equal(0x10, patched6581[0x77] & 0x30);
    }

    [Fact]
    public void SerializeSng_ProducesValidGts5ForSingleAndMultiSid()
    {
        var tbl = SidTables.BuildTablesAndInstruments(new List<List<int>>(), "8580", 1);
        var pat = new List<TrackerRow>
        {
            new() { Note = 0x90, Inst = 1, Cmd = 0, Data = 0 },
            new() { Note = 0xBD, Inst = 0, Cmd = 0, Data = 0 },
        };
        var patterns = new List<List<TrackerRow>> { pat };
        var (prunedInsts, prunedPats, prunedTbl) = TablePruner.PruneUnusedInstrumentsAndTables(tbl.Instruments, patterns, tbl.Tables, 1);

        byte[] sng1 = DualSid.SerializeSng("Test", "Auth", "Copy", prunedInsts, prunedPats, [[0, 0xFF, 0], [0, 0xFF, 0], [0, 0xFF, 0]], prunedTbl, numSids: 1);
        Assert.Equal("GTS5", System.Text.Encoding.ASCII.GetString(sng1, 0, 4));

        var orders6 = Enumerable.Range(0, 6).Select(_ => new byte[] { 0, 0xFF, 0 }).ToList();
        byte[] sng2 = DualSid.SerializeSng("Test2", "Auth", "Copy", prunedInsts, prunedPats, orders6, prunedTbl, numSids: 2);
        Assert.Equal("GTS5", System.Text.Encoding.ASCII.GetString(sng2, 0, 4));
        Assert.True(sng2.Length > sng1.Length);
    }

    [Fact]
    public void InjectDualVoiceLayering_SplitsSemitoneTransposeAndMicroDetune()
    {
        const int totalRows = 8;
        var chRows = Enumerable.Range(0, 6)
            .Select(_ => Enumerable.Range(0, totalRows).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray())
            .ToArray();
        var chActiveEv = Enumerable.Range(0, 6).Select(_ => new QuantizedEvent?[totalRows]).ToArray();
        var chInstAt = Enumerable.Range(0, 6).Select(_ => new int[totalRows]).ToArray();

        int primaryPitch = 60; // C4
        var ev = new QuantizedEvent { R0 = 0, R1 = 4, Pitch = primaryPitch, Dyn = 1.0, Prog = 16, Progs = [16] };
        chRows[0][0].Note = (byte)MidiParser.MidiPitchToGt(primaryPitch, 0);
        chRows[0][0].Inst = 1;
        for (int r = 0; r < 4; r++)
        {
            chActiveEv[0][r] = ev;
            chInstAt[0][r] = 1;
        }

        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "Primary",
                Sr = 0xF4,
                ExtraLayers =
                [
                    new ExtraVoiceLayerSpec(InstId: 2, CrossChip: true, TargetChipOffset: 1, DetuneCents: -1200.0f, LayerVol: 12),
                ],
            },
            new()
            {
                Id = 2,
                Name = "SubOct",
                Sr = 0xF4,
            },
        };
        var tables = new SongTables();
        var instMaxWtRel = new Dictionary<int, int> { [1] = 0, [2] = 0 };

        int layered = Stage3Fx.ApplyDualVoiceLayering(
            chRows, chActiveEv, chInstAt, totalRows, instruments, instMaxWtRel, tables: tables);

        Assert.Equal(1, layered);
        // Secondary layer placed on chip 1 (channel 3) must be transposed down 12 semitones (MIDI 48), with NO bogus porta detune!
        Assert.Equal((byte)MidiParser.MidiPitchToGt(primaryPitch - 12, 0), chRows[3][0].Note);
        Assert.Equal((byte)2, chRows[3][0].Inst);
        Assert.Equal(Gt2Constants.CmdNone, chRows[3][1].Cmd);
    }

    [Fact]
    public void MultiSid_Step3b_AllowsCrossChipSpillOntoCh8_WhenChip0BassPlaysLowNote()
    {
        // Use 3 SIDs so chip-2 ch 8 is reached strictly via Step 3b (spillPref never includes ch 8).
        // Occupy ch 0, 1, 3, 4, 5, 6, 7 across rows 0..8 and ch 2 with a primary low bass starting at row 4.
        // An extra voice preferring ch 3 at row 0..8 must spill onto chip 2's ch 8 for the FULL span
        // (not be blocked by chip 0's Pitch=36 bass at row 4).
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 1, R0 = 0, R1 = 8, Pitch = 72, Prog = 80, Progs = [80], PrefCh = 0, LockCh = 0, Prio = 10, Dyn = 1.0 },
            new() { Id = 2, Trk = 2, R0 = 0, R1 = 8, Pitch = 64, Prog = 48, Progs = [48], PrefCh = 1, LockCh = 1, Prio = 9, Dyn = 1.0 },
            new() { Id = 3, Trk = 3, R0 = 0, R1 = 8, Pitch = 67, Prog = 73, Progs = [73], PrefCh = 3, LockCh = 3, Prio = 9, Dyn = 1.0 },
            new() { Id = 4, Trk = 4, R0 = 0, R1 = 8, Pitch = 60, Prog = 49, Progs = [49], PrefCh = 4, LockCh = 4, Prio = 9, Dyn = 1.0 },
            new() { Id = 5, Trk = 5, R0 = 0, R1 = 8, Pitch = 58, Prog = 48, Progs = [48], PrefCh = 5, LockCh = 5, Prio = 9, Dyn = 1.0 },
            new() { Id = 6, Trk = 6, R0 = 0, R1 = 8, Pitch = 62, Prog = 48, Progs = [48], PrefCh = 6, LockCh = 6, Prio = 9, Dyn = 1.0 },
            new() { Id = 7, Trk = 7, R0 = 0, R1 = 8, Pitch = 69, Prog = 48, Progs = [48], PrefCh = 7, LockCh = 7, Prio = 9, Dyn = 1.0 },
            // Chip 0 low bass starting at row 4 (must NOT block chip 2's ch 8)
            new() { Id = 8, Trk = 8, R0 = 4, R1 = 8, Pitch = 36, Prog = 32, Progs = [32], PrefCh = 2, LockCh = 2, Prio = 8, Dyn = 1.0 },
            // Spill candidate preferring locked ch 3 (spillPref = [4,0,1,5], reaches ch 8 only via Step 3b)
            new() { Id = 9, Trk = 9, R0 = 0, R1 = 8, Pitch = 76, Prog = 81, Progs = [81], PrefCh = 3, Prio = 5, Dyn = 1.0 },
        };

        var res = ChannelAllocator.AllocateChannels(
            events, totalRows: 10, numSids: 3, voiceAlloc: "poly", layering: false, reverb: false, returnSounding: true);

        Assert.Contains(res.SoundingEvents!, s => s.Pitch == 76 && s.Ch == 8 && s.R0 == 0 && s.R1 == 8);
        Assert.Contains(res.SoundingEvents!, s => s.Pitch == 36 && s.Ch == 2 && s.R0 == 4);
    }

    [Fact]
    public void MultiSid_Step3b_RespectsSameChipLowNoteReservation_OnCh8()
    {
        // Use 3 SIDs so chip-2 ch 8 is reached strictly via Step 3b (spillPref never includes ch 8).
        // Occupy ch 0..7 across rows 0..8 and place a chip-2 low note (PrefCh=6, Pitch=48) starting at row 4.
        // Ch 8 is on the SAME chip (chip 2) so the Step 3b spill candidate at row 0..8 must yield ch 8 at row 4.
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 1, R0 = 0, R1 = 8, Pitch = 72, Prog = 80, Progs = [80], PrefCh = 0, LockCh = 0, Prio = 10, Dyn = 1.0 },
            new() { Id = 2, Trk = 2, R0 = 0, R1 = 8, Pitch = 64, Prog = 48, Progs = [48], PrefCh = 1, LockCh = 1, Prio = 9, Dyn = 1.0 },
            new() { Id = 3, Trk = 3, R0 = 0, R1 = 8, Pitch = 40, Prog = 32, Progs = [32], PrefCh = 2, LockCh = 2, Prio = 9, Dyn = 1.0 },
            new() { Id = 4, Trk = 4, R0 = 0, R1 = 8, Pitch = 67, Prog = 73, Progs = [73], PrefCh = 3, LockCh = 3, Prio = 9, Dyn = 1.0 },
            new() { Id = 5, Trk = 5, R0 = 0, R1 = 8, Pitch = 60, Prog = 49, Progs = [49], PrefCh = 4, LockCh = 4, Prio = 9, Dyn = 1.0 },
            new() { Id = 6, Trk = 6, R0 = 0, R1 = 8, Pitch = 58, Prog = 48, Progs = [48], PrefCh = 5, LockCh = 5, Prio = 9, Dyn = 1.0 },
            new() { Id = 7, Trk = 7, R0 = 0, R1 = 4, Pitch = 62, Prog = 48, Progs = [48], PrefCh = 6, LockCh = 6, Prio = 9, Dyn = 1.0 },
            new() { Id = 8, Trk = 8, R0 = 0, R1 = 8, Pitch = 69, Prog = 48, Progs = [48], PrefCh = 7, LockCh = 7, Prio = 9, Dyn = 1.0 },
            // Same-chip low note starting at row 4 reserves chip 2's bass voice (ch 8) from row 4 onward
            new() { Id = 9, Trk = 9, R0 = 4, R1 = 8, Pitch = 48, Prog = 48, Progs = [48], PrefCh = 6, LockCh = 6, Prio = 9, Dyn = 1.0 },
            // Spill candidate at row 0..8 preferring locked ch 3 (spillPref = [4,0,1,5], never ch 8)
            new() { Id = 10, Trk = 10, R0 = 0, R1 = 8, Pitch = 76, Prog = 81, Progs = [81], PrefCh = 3, Prio = 5, Dyn = 1.0 },
        };

        var res = ChannelAllocator.AllocateChannels(
            events, totalRows: 10, numSids: 3, voiceAlloc: "poly", layering: false, reverb: false, returnSounding: true);

        // Ch 8 holds the spill strictly across 0..4 and yields at row 4 where the same-chip low note starts
        Assert.Contains(res.SoundingEvents!, s => s.Pitch == 76 && s.Ch == 8 && s.R0 == 0 && s.R1 == 4);
        Assert.DoesNotContain(res.SoundingEvents!, s => s.Pitch == 76 && s.Ch == 8 && s.R1 > 4);
    }

    [Fact]
    public void MultiSid_ChipAffinityMap_ProtectsMappedBassSlotInsteadOfCh2()
    {
        // Both Id 9 (bass, PrefCh=2 -> rolePrio 2, mapped by chipAffinityMap to chip 2 -> ch 8)
        // and Id 10 (melody, PrefCh=0 -> rolePrio 3, spillPref never includes ch 8) start at row 0.
        // Id 10 is processed BEFORE Id 9 on row 0: without the chipAffinityMap check in RowEventBlocksCand,
        // Id 10 steals ch 8 on row 0 and Step 2 cannot preempt curR0 == r, robbing Id 9 of ch 8.
        var cache = new AutotuneResult
        {
            Sections = [(0, 10)],
            ChipAffinityMap = new Dictionary<(int SecId, string ProgKey), int>
            {
                [(0, "32")] = 2,
            },
        };
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 1, R0 = 0, R1 = 8, Pitch = 72, Prog = 80, Progs = [80], PrefCh = 0, LockCh = 0, Prio = 10, Dyn = 1.0 },
            new() { Id = 2, Trk = 2, R0 = 0, R1 = 8, Pitch = 64, Prog = 48, Progs = [48], PrefCh = 1, LockCh = 1, Prio = 9, Dyn = 1.0 },
            new() { Id = 3, Trk = 3, R0 = 0, R1 = 8, Pitch = 40, Prog = 33, Progs = [33], PrefCh = 2, LockCh = 2, Prio = 9, Dyn = 1.0 },
            new() { Id = 4, Trk = 4, R0 = 0, R1 = 8, Pitch = 67, Prog = 73, Progs = [73], PrefCh = 3, LockCh = 3, Prio = 9, Dyn = 1.0 },
            new() { Id = 5, Trk = 5, R0 = 0, R1 = 8, Pitch = 60, Prog = 49, Progs = [49], PrefCh = 4, LockCh = 4, Prio = 9, Dyn = 1.0 },
            new() { Id = 6, Trk = 6, R0 = 0, R1 = 8, Pitch = 58, Prog = 48, Progs = [48], PrefCh = 5, LockCh = 5, Prio = 9, Dyn = 1.0 },
            new() { Id = 7, Trk = 7, R0 = 0, R1 = 8, Pitch = 62, Prog = 48, Progs = [48], PrefCh = 6, LockCh = 6, Prio = 9, Dyn = 1.0 },
            new() { Id = 8, Trk = 8, R0 = 0, R1 = 8, Pitch = 69, Prog = 48, Progs = [48], PrefCh = 7, LockCh = 7, Prio = 9, Dyn = 1.0 },
            // Low bass (PrefCh=2, NOT locked) mapped by chipAffinityMap to chip 2 (primaryPref = [8])
            new() { Id = 9, Trk = 9, R0 = 0, R1 = 8, Pitch = 36, Prog = 32, Progs = [32], PrefCh = 2, Prio = 8, Dyn = 1.0 },
            // Spill candidate preferring locked ch 0 (rolePrio=3 > bass rolePrio=2, spillPref=[3,4,1,5,2], never ch 8)
            new() { Id = 10, Trk = 10, R0 = 0, R1 = 8, Pitch = 76, Prog = 81, Progs = [81], PrefCh = 0, Prio = 5, Dyn = 1.0 },
        };

        var res = ChannelAllocator.AllocateChannels(
            events, totalRows: 10, autotune: true, autotuneHook: new StubAutotuneHook(cache), numSids: 3, voiceAlloc: "poly", layering: false, reverb: false, returnSounding: true);

        Assert.Contains(res.SoundingEvents!, s => s.Pitch == 36 && s.Ch == 8 && s.R0 == 0 && s.R1 == 8);
        Assert.DoesNotContain(res.SoundingEvents!, s => s.Pitch == 76 && s.Ch == 8);
    }

    [Fact]
    public void MultiSid_UnassignedLowNote_ReservesCh2Only_LeavesCh8Free()
    {
        // Use 3 SIDs so chip-2 ch 8 is reached strictly via Step 3b (spillPref for PrefCh=3 never includes ch 8).
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 1, R0 = 0, R1 = 8, Pitch = 72, Prog = 80, Progs = [80], PrefCh = 0, LockCh = 0, Prio = 10, Dyn = 1.0 },
            new() { Id = 2, Trk = 2, R0 = 0, R1 = 8, Pitch = 64, Prog = 48, Progs = [48], PrefCh = 1, LockCh = 1, Prio = 9, Dyn = 1.0 },
            new() { Id = 3, Trk = 3, R0 = 0, R1 = 8, Pitch = 67, Prog = 73, Progs = [73], PrefCh = 3, LockCh = 3, Prio = 9, Dyn = 1.0 },
            new() { Id = 4, Trk = 4, R0 = 0, R1 = 8, Pitch = 60, Prog = 49, Progs = [49], PrefCh = 4, LockCh = 4, Prio = 9, Dyn = 1.0 },
            new() { Id = 5, Trk = 5, R0 = 0, R1 = 8, Pitch = 58, Prog = 48, Progs = [48], PrefCh = 5, LockCh = 5, Prio = 9, Dyn = 1.0 },
            new() { Id = 6, Trk = 6, R0 = 0, R1 = 8, Pitch = 62, Prog = 48, Progs = [48], PrefCh = 6, LockCh = 6, Prio = 9, Dyn = 1.0 },
            new() { Id = 7, Trk = 7, R0 = 0, R1 = 8, Pitch = 69, Prog = 48, Progs = [48], PrefCh = 7, LockCh = 7, Prio = 9, Dyn = 1.0 },
            // Unassigned low note (PrefCh=null) must reserve ch 2, NOT ch 8
            new() { Id = 8, Trk = 8, R0 = 4, R1 = 8, Pitch = 40, Prog = 32, Progs = [32], PrefCh = null, Prio = 8, Dyn = 1.0 },
            // Spill candidate preferring locked ch 3 (reaches ch 8 only via Step 3b)
            new() { Id = 9, Trk = 9, R0 = 0, R1 = 8, Pitch = 76, Prog = 81, Progs = [81], PrefCh = 3, Prio = 5, Dyn = 1.0 },
        };

        var res = ChannelAllocator.AllocateChannels(
            events, totalRows: 10, numSids: 3, voiceAlloc: "poly", layering: false, reverb: false, returnSounding: true);

        Assert.Contains(res.SoundingEvents!, s => s.Pitch == 76 && s.Ch == 8 && s.R0 == 0 && s.R1 == 8);
        Assert.Contains(res.SoundingEvents!, s => s.Pitch == 40 && s.Ch == 2 && s.R0 == 4);
    }

    [Fact]
    public void SingleSid_LowNoteOnCh1_StillBlocksCh2InPolyMode()
    {
        // R1=6 (<8) ensures isSustHarmony is false so prefCh=0 keeps spillPref=[1] and enters Step 3b for ch 2.
        // Dyn=0.50 (< 0.55) skips post-allocation FillOpportunisticVoiceSlots so this strictly tests Step 3b / RowEventBlocksCand.
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 1, R0 = 0, R1 = 6, Pitch = 72, Prog = 80, Progs = [80], PrefCh = 0, LockCh = 0, Prio = 10, Dyn = 1.0 },
            new() { Id = 2, Trk = 2, R0 = 0, R1 = 4, Pitch = 64, Prog = 48, Progs = [48], PrefCh = 1, LockCh = 1, Prio = 9, Dyn = 1.0 },
            new() { Id = 3, Trk = 3, R0 = 4, R1 = 8, Pitch = 44, Prog = 48, Progs = [48], PrefCh = 1, LockCh = 1, Prio = 9, Dyn = 1.0 },
            new() { Id = 4, Trk = 4, R0 = 0, R1 = 6, Pitch = 76, Prog = 81, Progs = [81], PrefCh = 0, Prio = 5, Dyn = 0.50 },
        };

        var res = ChannelAllocator.AllocateChannels(
            events, totalRows: 10, numSids: 1, voiceAlloc: "poly", layering: false, reverb: false, returnSounding: true);

        // On single-SID, the low note on ch 1 at row 4 still reserves ch 2 so Step 3b must NOT place the spill on ch 2
        Assert.DoesNotContain(res.SoundingEvents!, s => s.Pitch == 76 && s.Ch == 2);
    }

    [Fact]
    public void PolyMode_SameTrackOverlappingPitches_SpillToIdleVoicesBeforeStealing()
    {
        var cache = new AutotuneResult
        {
            Sections = [(0, 20)],
            ChipAffinityMap = new Dictionary<(int SecId, string ProgKey), int>
            {
                [(0, "46")] = 0, // Orchestral Harp pinned to chip 0 (voices 0..2); chip 1 (voices 3..5) is idle
            },
        };
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0, R1 = 16, Pitch = 60, Prog = 46, Progs = [46], PrefCh = 0, Prio = 8, Dyn = 1.0 },
            new() { Id = 2, Trk = 0, R0 = 2, R1 = 16, Pitch = 64, Prog = 46, Progs = [46], PrefCh = 0, Prio = 8, Dyn = 1.0 },
            new() { Id = 3, Trk = 0, R0 = 4, R1 = 16, Pitch = 67, Prog = 46, Progs = [46], PrefCh = 0, Prio = 8, Dyn = 1.0 },
            new() { Id = 4, Trk = 0, R0 = 6, R1 = 16, Pitch = 72, Prog = 46, Progs = [46], PrefCh = 0, Prio = 8, Dyn = 1.0 },
        };

        var res = ChannelAllocator.AllocateChannels(
            events, totalRows: 20, autotune: true, autotuneHook: new StubAutotuneHook(cache),
            numSids: 2, voiceAlloc: "poly", layering: false, reverb: false, returnSounding: true);

        var placed = res.SoundingEvents!.Where(s => s.Prog == 46).OrderBy(s => s.R0).ToList();
        Assert.Equal(4, placed.Count);
        Assert.Equal(4, placed.Select(s => s.Ch).Distinct().Count());
        Assert.Contains(placed, s => s.Ch >= 3);
        Assert.All(placed.Take(3), s => Assert.True(s.R1 >= 8, $"Expected note pitch {s.Pitch} not to be truncated before row 8 (actual R1={s.R1})."));
    }

    private sealed class StubAutotuneHook(AutotuneResult result) : IAutotuneHook
    {
        public AutotuneResult AutotuneSongInstruments(AutotuneRequest request) => result;
    }
}
