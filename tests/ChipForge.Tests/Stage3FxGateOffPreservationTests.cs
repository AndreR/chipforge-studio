using ChipForge.Core;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

public sealed class Stage3FxGateOffPreservationTests
{
    private static (TrackerRow[][] ChRows, QuantizedEvent?[][] ChActiveEv, int[][] ChInstAt) CreateEmptyGrid(int numCh, int totalRows)
    {
        var chRows = new TrackerRow[numCh][];
        var chActiveEv = new QuantizedEvent?[numCh][];
        var chInstAt = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            chInstAt[c] = new int[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        return (chRows, chActiveEv, chInstAt);
    }

    private static (SongTables Tables, int FpA, int FpB) CreateTwoIncompatibleFilters()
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
        return (tables, fpA, fpB);
    }

    [Fact]
    public void ApplyDualVoiceLayering_DoesNotOverwriteGateOffAtLayerStart()
    {
        const int totalRows = 16;
        var (chRows, chActiveEv, chInstAt) = CreateEmptyGrid(numCh: 3, totalRows);
        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "Primary",
                Ad = 0x09,
                Sr = 0xA8,
                ExtraLayers = [new ExtraVoiceLayerSpec(InstId: 2, CrossChip: false, LayerVol: 15)],
            },
            new() { Id = 2, Name = "SL1 Partner", Ad = 0x09, Sr = 0xA8 },
            new() { Id = 3, Name = "SF Electric Bass", Ad = 0x09, Sr = 0xA8 },
        };

        var primaryEv = new QuantizedEvent { Id = 1, Trk = 0, Pitch = 64, R0 = 4, R1 = 8, Dyn = 1.0, Prog = 80 };
        chRows[0][4] = new TrackerRow { Note = 0x6C, Inst = 1 };
        for (int r = 4; r < 8; r++)
        {
            chActiveEv[0][r] = primaryEv;
            chInstAt[0][r] = 1;
        }

        // Ch1 has a bass note ending at row 4 with an explicit NoteKeyOff (0xBE) on row 4.
        var bassEv = new QuantizedEvent { Id = 2, Trk = 1, Pitch = 40, R0 = 0, R1 = 4, Dyn = 1.0, Prog = 33 };
        chRows[1][0] = new TrackerRow { Note = 0x64, Inst = 3 };
        for (int r = 0; r < 4; r++)
        {
            chActiveEv[1][r] = bassEv;
            chInstAt[1][r] = 3;
        }
        chRows[1][4] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        // Ch2 is busy across [4, 8) so Ch1 is the only candidate voice.
        var blockerEv = new QuantizedEvent { Id = 3, Trk = 2, Pitch = 60, R0 = 4, R1 = 8, Dyn = 1.0, Prog = 1 };
        chRows[2][4] = new TrackerRow { Note = 0x68, Inst = 3 };
        for (int r = 4; r < 8; r++)
        {
            chActiveEv[2][r] = blockerEv;
            chInstAt[2][r] = 3;
        }

        int placed = Stage3Fx.ApplyDualVoiceLayering(
            chRows, chActiveEv, chInstAt, totalRows, instruments,
            instMaxWtRel: new Dictionary<int, int>());

        Assert.Equal(0, placed);
        Assert.Equal(Gt2Constants.NoteKeyOff, chRows[1][4].Note);
        Assert.Equal((byte)0, chRows[1][4].Inst);
        Assert.Null(chActiveEv[1][4]);
    }

    [Fact]
    public void ApplyDualVoiceLayering_SkipsChannelWithGateOffAtStartAndUsesOtherFreeChannel()
    {
        const int totalRows = 16;
        var (chRows, chActiveEv, chInstAt) = CreateEmptyGrid(numCh: 3, totalRows);
        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "Primary",
                Ad = 0x09,
                Sr = 0xA8,
                ExtraLayers = [new ExtraVoiceLayerSpec(InstId: 2, CrossChip: false, LayerVol: 15)],
            },
            new() { Id = 2, Name = "SL1 Partner", Ad = 0x09, Sr = 0xA8 },
            new() { Id = 3, Name = "SF Electric Bass", Ad = 0x09, Sr = 0xA8 },
        };

        var primaryEv = new QuantizedEvent { Id = 1, Trk = 0, Pitch = 64, R0 = 4, R1 = 8, Dyn = 1.0, Prog = 80 };
        chRows[0][4] = new TrackerRow { Note = 0x6C, Inst = 1 };
        for (int r = 4; r < 8; r++)
        {
            chActiveEv[0][r] = primaryEv;
            chInstAt[0][r] = 1;
        }

        // Ch1 has a NoteKeyOff (0xBE) at row 4; Ch2 is completely free.
        var bassEv = new QuantizedEvent { Id = 2, Trk = 1, Pitch = 40, R0 = 0, R1 = 4, Dyn = 1.0, Prog = 33 };
        chRows[1][0] = new TrackerRow { Note = 0x64, Inst = 3 };
        for (int r = 0; r < 4; r++)
        {
            chActiveEv[1][r] = bassEv;
            chInstAt[1][r] = 3;
        }
        chRows[1][4] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        int placed = Stage3Fx.ApplyDualVoiceLayering(
            chRows, chActiveEv, chInstAt, totalRows, instruments,
            instMaxWtRel: new Dictionary<int, int>());

        Assert.Equal(1, placed);
        Assert.Equal(Gt2Constants.NoteKeyOff, chRows[1][4].Note);
        Assert.Equal((byte)0, chRows[1][4].Inst);
        Assert.Equal((byte)2, chRows[2][4].Inst);
        Assert.True(chActiveEv[2][4]?.IsLayerSecondary);
    }

    [Fact]
    public void ApplyDualVoiceLayering_DoesNotPlaceLayerAcrossGateOffInsideSpan()
    {
        const int totalRows = 16;
        var (chRows, chActiveEv, chInstAt) = CreateEmptyGrid(numCh: 3, totalRows);
        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "Primary",
                Ad = 0x09,
                Sr = 0xA8,
                ExtraLayers = [new ExtraVoiceLayerSpec(InstId: 2, CrossChip: false, LayerVol: 15)],
            },
            new() { Id = 2, Name = "SL1 Partner", Ad = 0x09, Sr = 0xA8 },
            new() { Id = 3, Name = "SF Electric Bass", Ad = 0x09, Sr = 0xA8 },
        };

        var primaryEv = new QuantizedEvent { Id = 1, Trk = 0, Pitch = 64, R0 = 2, R1 = 8, Dyn = 1.0, Prog = 80 };
        chRows[0][2] = new TrackerRow { Note = 0x6C, Inst = 1 };
        for (int r = 2; r < 8; r++)
        {
            chActiveEv[0][r] = primaryEv;
            chInstAt[0][r] = 1;
        }

        // Ch1 has a NoteKeyOff (0xBE) inside [2, 8) at row 5; Ch2 is occupied.
        chRows[1][5] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };
        var blockerEv = new QuantizedEvent { Id = 3, Trk = 2, Pitch = 60, R0 = 2, R1 = 8, Dyn = 1.0, Prog = 1 };
        chRows[2][2] = new TrackerRow { Note = 0x68, Inst = 3 };
        for (int r = 2; r < 8; r++)
        {
            chActiveEv[2][r] = blockerEv;
            chInstAt[2][r] = 3;
        }

        int placed = Stage3Fx.ApplyDualVoiceLayering(
            chRows, chActiveEv, chInstAt, totalRows, instruments,
            instMaxWtRel: new Dictionary<int, int>());

        Assert.Equal(0, placed);
        Assert.Equal(Gt2Constants.NoteRest, chRows[1][2].Note);
        Assert.Equal((byte)0, chRows[1][2].Inst);
        Assert.Equal(Gt2Constants.NoteKeyOff, chRows[1][5].Note);
    }

    [Fact]
    public void FilterSovereignty_ClearOrphanSubLayer_EmitsGateOffWhenPriorNoteIsOpen()
    {
        var (tables, fpA, fpB) = CreateTwoIncompatibleFilters();
        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Filt2vPrimary", Ad = 0x09, Sr = 0xA8, FtPtr = fpA, IsPerNoteFilter = true, DualLayerInstId = 2, SidFontTierKind = SidFontTierKinds.SameChip2v },
            new() { Id = 2, Name = "SL1 Partner", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsExplicitlyDryLayer = true, SidFontTierKind = SidFontTierKinds.SameChip2v },
            new() { Id = 3, Name = "Dry1vTwin", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsExplicitlyDryLayer = true, SidFontTierKind = SidFontTierKinds.Dry1v },
            new() { Id = 4, Name = "StrongFilterOwner", Ad = 0x09, Sr = 0xA8, FtPtr = fpB, IsPerNoteFilter = true, SidFontTierKind = SidFontTierKinds.Filtered1v },
            new() { Id = 5, Name = "SF Electric Bass", Ad = 0x09, Sr = 0xF8, FtPtr = 0 },
        };

        var (chRows, chActiveEv, _) = CreateEmptyGrid(numCh: 3, totalRows: 16);

        // Ch0 wins chip filter; Ch1 swaps to Dry1vTwin (Id 3); Ch2 has an open bass note from row 0
        // whose 0xBE at row 4 was overwritten by an orphaned SL1 note spanning rows 4..10.
        var sl1Ev = new QuantizedEvent { Id = 99, R0 = 4, R1 = 10, Pitch = 64, IsLayerSecondary = true };
        chRows[0][4] = new TrackerRow { Note = 0x74, Inst = 4 };
        chRows[1][4] = new TrackerRow { Note = 0x6C, Inst = 1 };
        chRows[2][0] = new TrackerRow { Note = 0x64, Inst = 5 };
        chRows[2][4] = new TrackerRow { Note = 0x6C, Inst = 2 };
        for (int r = 4; r < 10; r++)
            chActiveEv[2][r] = sl1Ev;
        chRows[2][10] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var origInstFp = new Dictionary<int, int> { [1] = fpA, [2] = 0, [3] = 0, [4] = fpB, [5] = 0 };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback> { [1] = new(3, 0.20) };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 16, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        Assert.Equal((byte)3, chRows[1][4].Inst);
        // Row 4 MUST become NoteKeyOff (0xBE) so the bass note from row 0 stops cleanly instead of hanging.
        Assert.Equal(Gt2Constants.NoteKeyOff, chRows[2][4].Note);
        Assert.Equal((byte)0, chRows[2][4].Inst);
        Assert.Null(chActiveEv[2][4]);
        // Trailing SL1 KeyOff at row 10 is redundant and cleared to NoteRest (0xBD).
        Assert.Equal(Gt2Constants.NoteRest, chRows[2][10].Note);
    }

    [Fact]
    public void FilterSovereignty_ClearOrphanSubLayer_EmitsGateOffWhenPriorKeyOnIsOpen()
    {
        var (tables, fpA, fpB) = CreateTwoIncompatibleFilters();
        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Filt2vPrimary", Ad = 0x09, Sr = 0xA8, FtPtr = fpA, IsPerNoteFilter = true, DualLayerInstId = 2, SidFontTierKind = SidFontTierKinds.SameChip2v },
            new() { Id = 2, Name = "SL1 Partner", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsExplicitlyDryLayer = true, SidFontTierKind = SidFontTierKinds.SameChip2v },
            new() { Id = 3, Name = "Dry1vTwin", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsExplicitlyDryLayer = true, SidFontTierKind = SidFontTierKinds.Dry1v },
            new() { Id = 4, Name = "StrongFilterOwner", Ad = 0x09, Sr = 0xA8, FtPtr = fpB, IsPerNoteFilter = true, SidFontTierKind = SidFontTierKinds.Filtered1v },
        };

        var (chRows, chActiveEv, _) = CreateEmptyGrid(numCh: 3, totalRows: 16);

        var sl1Ev = new QuantizedEvent { Id = 99, R0 = 4, R1 = 8, Pitch = 64, IsLayerSecondary = true };
        chRows[0][4] = new TrackerRow { Note = 0x74, Inst = 4 };
        chRows[1][4] = new TrackerRow { Note = 0x6C, Inst = 1 };
        chRows[2][1] = new TrackerRow { Note = Gt2Constants.NoteKeyOn };
        chRows[2][4] = new TrackerRow { Note = 0x6C, Inst = 2 };
        for (int r = 4; r < 8; r++)
            chActiveEv[2][r] = sl1Ev;
        chRows[2][8] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var origInstFp = new Dictionary<int, int> { [1] = fpA, [2] = 0, [3] = 0, [4] = fpB };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback> { [1] = new(3, 0.20) };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 16, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        Assert.Equal(Gt2Constants.NoteKeyOff, chRows[2][4].Note);
        Assert.Equal((byte)0, chRows[2][4].Inst);
        Assert.Equal(Gt2Constants.NoteRest, chRows[2][8].Note);
    }

    [Fact]
    public void FilterSovereignty_ClearOrphanSubLayer_EmitsNoteRestWhenPriorNoteAlreadyGatedOff()
    {
        var (tables, fpA, fpB) = CreateTwoIncompatibleFilters();
        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Filt2vPrimary", Ad = 0x09, Sr = 0xA8, FtPtr = fpA, IsPerNoteFilter = true, DualLayerInstId = 2, SidFontTierKind = SidFontTierKinds.SameChip2v },
            new() { Id = 2, Name = "SL1 Partner", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsExplicitlyDryLayer = true, SidFontTierKind = SidFontTierKinds.SameChip2v },
            new() { Id = 3, Name = "Dry1vTwin", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsExplicitlyDryLayer = true, SidFontTierKind = SidFontTierKinds.Dry1v },
            new() { Id = 4, Name = "StrongFilterOwner", Ad = 0x09, Sr = 0xA8, FtPtr = fpB, IsPerNoteFilter = true, SidFontTierKind = SidFontTierKinds.Filtered1v },
            new() { Id = 5, Name = "SF Electric Bass", Ad = 0x09, Sr = 0xF8, FtPtr = 0 },
        };

        var (chRows, chActiveEv, _) = CreateEmptyGrid(numCh: 3, totalRows: 16);

        var sl1Ev = new QuantizedEvent { Id = 99, R0 = 6, R1 = 10, Pitch = 64, IsLayerSecondary = true };
        chRows[0][6] = new TrackerRow { Note = 0x74, Inst = 4 };
        chRows[1][6] = new TrackerRow { Note = 0x6C, Inst = 1 };
        // Prior bass note at row 0 was already gated off at row 3.
        chRows[2][0] = new TrackerRow { Note = 0x64, Inst = 5 };
        chRows[2][3] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };
        chRows[2][6] = new TrackerRow { Note = 0x6C, Inst = 2 };
        for (int r = 6; r < 10; r++)
            chActiveEv[2][r] = sl1Ev;
        chRows[2][10] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var origInstFp = new Dictionary<int, int> { [1] = fpA, [2] = 0, [3] = 0, [4] = fpB, [5] = 0 };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback> { [1] = new(3, 0.20) };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 16, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        Assert.Equal(Gt2Constants.NoteKeyOff, chRows[2][3].Note);
        Assert.Equal(Gt2Constants.NoteRest, chRows[2][6].Note);
        Assert.Equal((byte)0, chRows[2][6].Inst);
        Assert.Equal(Gt2Constants.NoteRest, chRows[2][10].Note);
    }

    [Fact]
    public void FilterSovereignty_ClearOrphanSubLayer_PreservesFilterPtrCmdWhenRestoringGateOff()
    {
        var (tables, fpA, _) = CreateTwoIncompatibleFilters();
        // Use a dedicated voice-0-only HP filter so FilterSovereignty does not re-mask fpOwnerOnly.
        int fpOwnerOnly = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterHp); tables.FtR.Add(0x61);
        tables.FtL.Add(0x00); tables.FtR.Add(0xD0);
        tables.AppendFtJump(0);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Filt2vPrimary", Ad = 0x09, Sr = 0xA8, FtPtr = fpA, IsPerNoteFilter = true, DualLayerInstId = 2, SidFontTierKind = SidFontTierKinds.SameChip2v },
            new() { Id = 2, Name = "SL1 Partner", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsExplicitlyDryLayer = true, SidFontTierKind = SidFontTierKinds.SameChip2v },
            new() { Id = 3, Name = "Dry1vTwin", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsExplicitlyDryLayer = true, SidFontTierKind = SidFontTierKinds.Dry1v },
            new() { Id = 4, Name = "StrongFilterOwner", Ad = 0x09, Sr = 0xA8, FtPtr = fpOwnerOnly, IsPerNoteFilter = true, SidFontTierKind = SidFontTierKinds.Filtered1v },
            new() { Id = 5, Name = "SF Electric Bass", Ad = 0x09, Sr = 0xF8, FtPtr = 0 },
        };

        var (chRows, chActiveEv, _) = CreateEmptyGrid(numCh: 3, totalRows: 16);

        var sl1Ev = new QuantizedEvent { Id = 99, R0 = 4, R1 = 8, Pitch = 64, IsLayerSecondary = true };
        chRows[0][4] = new TrackerRow { Note = 0x74, Inst = 4 };
        chRows[1][4] = new TrackerRow { Note = 0x6C, Inst = 1 };
        chRows[2][0] = new TrackerRow { Note = 0x64, Inst = 5 };
        chRows[2][4] = new TrackerRow { Note = 0x6C, Inst = 2, Cmd = Gt2Constants.CmdSetFilterPtr, Data = (byte)fpOwnerOnly };
        for (int r = 4; r < 8; r++)
            chActiveEv[2][r] = sl1Ev;
        chRows[2][8] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var origInstFp = new Dictionary<int, int> { [1] = fpA, [2] = 0, [3] = 0, [4] = fpOwnerOnly, [5] = 0 };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback> { [1] = new(3, 0.20) };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows: 16, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        Assert.Equal(Gt2Constants.NoteKeyOff, chRows[2][4].Note);
        Assert.Equal((byte)0, chRows[2][4].Inst);
        Assert.Equal(Gt2Constants.CmdSetFilterPtr, chRows[2][4].Cmd);
        Assert.Equal((byte)fpOwnerOnly, chRows[2][4].Data);
        Assert.Equal(Gt2Constants.NoteRest, chRows[2][8].Note);
    }
}
