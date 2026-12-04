using ChipForge.Core;
using Xunit;

namespace ChipForge.Tests;

public sealed class TrackerSnapshotTests
{
    [Fact]
    public void DecodeOrderList_HandlesRepeatsTranspositionsAndLoopEnd()
    {
        var pat0 = Enumerable.Range(0, 16).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray();
        var pat1 = Enumerable.Range(0, 8).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray();
        IReadOnlyList<IReadOnlyList<TrackerRow>> patterns = [pat0, pat1];

        // Repeat 2x pat0 (32 rows), transpose +2 then pat1 (8 rows), transpose -2 then pat0 (16 rows), end/loop
        byte[] rawOrder = [0xD1, 0x00, 0xF2, 0x01, 0xEE, 0x00, 0xFF, 0x00];
        var decoded = PreviewTrackerSnapshot.DecodeOrderList(rawOrder, patterns);

        Assert.Equal(3, decoded.Count);
        Assert.Equal((0, 0, 16, 2, 0), (decoded[0].PatternId, decoded[0].StartRow, decoded[0].PatternLength, decoded[0].RepeatCount, decoded[0].Transpose));
        Assert.Equal((1, 32, 8, 1, 2), (decoded[1].PatternId, decoded[1].StartRow, decoded[1].PatternLength, decoded[1].RepeatCount, decoded[1].Transpose));
        Assert.Equal((0, 40, 16, 1, -2), (decoded[2].PatternId, decoded[2].StartRow, decoded[2].PatternLength, decoded[2].RepeatCount, decoded[2].Transpose));
    }

    [Fact]
    public void Gt2Formatter_FormatsNotesAndFxConsistently()
    {
        Assert.Equal("C-0", Gt2Formatter.FormatNote(Gt2Constants.NoteMin));
        Assert.Equal("A-4", Gt2Formatter.FormatNote((byte)(Gt2Constants.NoteMin + 57)));
        Assert.Equal("===", Gt2Formatter.FormatNote(Gt2Constants.NoteKeyOff));
        Assert.Equal("+++", Gt2Formatter.FormatNote(Gt2Constants.NoteKeyOn));
        Assert.Equal("···", Gt2Formatter.FormatNote(Gt2Constants.NoteRest));

        Assert.Equal("426", Gt2Formatter.FormatCmd(Gt2Constants.CmdVibrato, 0x26));
        Assert.Equal("Vib 2/6", Gt2Formatter.FormatCmdShort(Gt2Constants.CmdVibrato, 0x26));
        Assert.Equal("Legato", Gt2Formatter.FormatCmdShort(Gt2Constants.CmdTonePorta, 0x00));
        Assert.Equal("SR 5/6", Gt2Formatter.FormatCmdShort(Gt2Constants.CmdSetSr, 0x56));
        Assert.Equal("Fiedel", Gt2Formatter.FormatInstShort(new InstrumentDef { Id = 3, Name = "Fiedel/Violine" }, 3));
        Assert.Contains("Vibrato", Gt2Formatter.DescribeCmd(Gt2Constants.CmdVibrato, 0x26));
        Assert.Equal("···", Gt2Formatter.FormatCmd(0, 0));
    }

    [Fact]
    public void TrackerCellOverride_AppliesSelectivelyAndRoundTripsInProjectJson()
    {
        var chRows = new TrackerRow[3][];
        for (int c = 0; c < 3; c++)
            chRows[c] = Enumerable.Range(0, 8).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray();
        chRows[0][2] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 3, Cmd = 0, Data = 0 };

        var overrides = new List<TrackerCellOverride>
        {
            new() { Channel = 0, Row = 2, Note = (byte)(Gt2Constants.NoteMin + 55), Cmd = Gt2Constants.CmdVibrato, Data = 0x26 },
            new() { Channel = 1, Row = 4, Note = Gt2Constants.NoteKeyOff, Inst = 0 },
        };

        TrackerCellOverride.ApplyTo(chRows, overrides);
        Assert.Equal((byte)(Gt2Constants.NoteMin + 55), chRows[0][2].Note);
        Assert.Equal(3, chRows[0][2].Inst); // untouched field preserved
        Assert.Equal(Gt2Constants.CmdVibrato, chRows[0][2].Cmd);
        Assert.Equal(0x26, chRows[0][2].Data);
        Assert.Equal(Gt2Constants.NoteKeyOff, chRows[1][4].Note);

        // .m2s.json roundtrip
        string tmp = Path.Combine(Path.GetTempPath(), $"m2s_tracker_ov_{Guid.NewGuid():N}.m2s.json");
        try
        {
            var proj = new ArrangementProject { TrackerOverrides = overrides };
            ArrangementProjectSerializer.Save(tmp, proj);
            var loaded = ArrangementProjectSerializer.Load(tmp);
            Assert.NotNull(loaded.TrackerOverrides);
            Assert.Equal(2, loaded.TrackerOverrides!.Count);
            Assert.Equal((byte)0x26, loaded.TrackerOverrides[0].Data);
            Assert.Equal((byte)Gt2Constants.NoteKeyOff, loaded.TrackerOverrides[1].Note);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void ComputeBudgetMetrics_ReportsConsistentRamAndTableTotals()
    {
        var rows = new TrackerRow[3][];
        for (int ch = 0; ch < 3; ch++)
            rows[ch] = Enumerable.Range(0, 16).Select(r => new TrackerRow
            {
                Note = r % 4 == 0 ? (byte)(Gt2Constants.NoteMin + 48 + ch) : Gt2Constants.NoteRest,
                Inst = r % 4 == 0 ? (byte)1 : (byte)0
            }).ToArray();

        var tables = new SongTables();
        tables.WtL.Add(0x41); tables.WtR.Add(0x00);
        tables.WtL.Add(0xFF); tables.WtR.Add(0x00);
        // Unreferenced extra wavetable chain belonging to an unused instrument (must be pruned from budget!)
        tables.WtL.Add(0x21); tables.WtR.Add(0x00);
        tables.WtL.Add(0xFF); tables.WtR.Add(0x00);
        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "TestLead", Ad = 0x1A, Sr = 0xE6, WtPtr = 1 },
            new() { Id = 2, Name = "UnusedInst", Ad = 0x09, Sr = 0x00, WtPtr = 3 },
        };

        var snap = PreviewTrackerSnapshot.Build(
            rows, 16, 0.12, 16, 4, 16, 1, 4, 4, 1, [SidChipModel.Mos8580], insts, tables);
        var m = snap.ComputeBudgetMetrics(maxRamBytes: 4096);

        Assert.True(m.PatternCount >= 1);
        Assert.Equal(Gt2Constants.MaxPatterns, m.MaxPatterns);
        Assert.Equal(1, m.ActiveInstrumentCount);
        Assert.Equal(2, m.WtRows);
        Assert.Equal(4096, m.TargetRamBytes);
        Assert.True(m.EstimatedTotalRamBytes > m.PlayerOverheadBytes);
        Assert.True(m.OrderPeakChannelBytes >= 3);
    }

    [Fact]
    public void ConvertStandaloneSong_WritesValidSngWithoutMidi()
    {
        string tmpSng = Path.Combine(Path.GetTempPath(), $"m2s_standalone_{Guid.NewGuid():N}.sng");
        try
        {
            var opts = new ConversionOptions
            {
                MidiPath = "",
                SngPath = tmpSng,
                SongTitle = "Greenfield Test",
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                StandaloneSong = new StandaloneSongSpec { Bpm = 120, Bars = 4, TsNum = 4, TsDen = 4, RowsPerBeat = 4 },
                TrackerOverrides =
                [
                    new TrackerCellOverride { Channel = 0, Row = 0, Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 },
                    new TrackerCellOverride { Channel = 0, Row = 4, Note = (byte)(Gt2Constants.NoteMin + 52), Inst = 1 },
                    new TrackerCellOverride { Channel = 0, Row = 8, Note = (byte)(Gt2Constants.NoteMin + 55), Inst = 1 },
                    new TrackerCellOverride { Channel = 0, Row = 12, Note = Gt2Constants.NoteKeyOff, Inst = 0 },
                ],
            };

            var res = new ConversionPipeline().Convert(opts, _ => { });
            Assert.True(File.Exists(res.SngPath));
            var bytes = File.ReadAllBytes(res.SngPath);
            Assert.True(bytes.Length > 100);
            Assert.Equal("GTS5", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal("standalone", res.ResolvedAccompanyStyle);

            // Roundtrip read back via SngReader
            var parsed = SngReader.ReadFile(res.SngPath);
            Assert.Equal("Greenfield Test", parsed.Title);
            Assert.Equal(1, parsed.NumSids);
            Assert.True(parsed.Instruments.Count >= 1);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 48), parsed.ExpandedRows[0][0].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 52), parsed.ExpandedRows[0][4].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 55), parsed.ExpandedRows[0][8].Note);
            Assert.Equal(Gt2Constants.NoteKeyOff, parsed.ExpandedRows[0][12].Note);
        }
        finally
        {
            if (File.Exists(tmpSng)) File.Delete(tmpSng);
            string sid = Path.ChangeExtension(tmpSng, ".sid");
            if (File.Exists(sid)) File.Delete(sid);
        }
    }

    [Fact]
    public void SngReader_RoundTripsDualSidSng()
    {
        var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
        var pat0 = Enumerable.Range(0, 16).Select(r => new TrackerRow
        {
            Note = r == 0 ? (byte)(Gt2Constants.NoteMin + 60) : Gt2Constants.NoteRest,
            Inst = r == 0 ? (byte)1 : (byte)0,
            Cmd = r == 0 ? Gt2Constants.CmdSetTempo : (byte)0,
            Data = r == 0 ? (byte)6 : (byte)0,
        }).ToList();
        var pat1 = Enumerable.Range(0, 16).Select(r => new TrackerRow
        {
            Note = r == 4 ? (byte)(Gt2Constants.NoteMin + 48) : Gt2Constants.NoteRest,
            Inst = r == 4 ? (byte)1 : (byte)0,
        }).ToList();

        List<byte[]> orders =
        [
            [0x00, 0xFF, 0x00],
            [0x01, 0xFF, 0x00],
            [0x01, 0xFF, 0x00],
            [0x00, 0xFF, 0x00],
            [0x01, 0xFF, 0x00],
            [0x01, 0xFF, 0x00],
        ];

        var sngBytes = DualSid.SerializeSng(
            "Dual Test", "Andre", "2026",
            [built.Instruments[0]], [pat0, pat1], orders, built.Tables,
            numSids: 2, sidModel: "8580", multispeed: 1);

        var parsed = SngReader.ReadBytes(sngBytes);
        Assert.Equal(2, parsed.NumSids);
        Assert.Equal("Dual Test", parsed.Title);
        Assert.Equal("Andre", parsed.Author);
        Assert.Equal(6, parsed.ExpandedRows.Length);
        Assert.Equal((byte)(Gt2Constants.NoteMin + 60), parsed.ExpandedRows[0][0].Note);
        Assert.Equal((byte)(Gt2Constants.NoteMin + 48), parsed.ExpandedRows[1][4].Note);
        Assert.Equal((byte)(Gt2Constants.NoteMin + 60), parsed.ExpandedRows[3][0].Note);
    }

    [Fact]
    public void ChipFilterState_DetectsModeCutoffAndSimultaneousConflicts()
    {
        var tables = new SongTables();
        // Filter chain #1: LP + Res 4, Cutoff $42
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x47);
        tables.FtL.Add(0x00); tables.FtR.Add(0x42);
        tables.FtL.Add(0xFF); tables.FtR.Add(0x00);
        // Filter chain #2: HP + Res 2, Cutoff $88
        tables.FtL.Add(Gt2Constants.FilterHp); tables.FtR.Add(0x27);
        tables.FtL.Add(0x00); tables.FtR.Add(0x88);
        tables.FtL.Add(0xFF); tables.FtR.Add(0x00);

        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "WarmLead", FtPtr = 1 },
            new() { Id = 2, Name = "BrightPad", FtPtr = 4 },
        };

        var rows = new TrackerRow[3][];
        for (int ch = 0; ch < 3; ch++)
            rows[ch] = Enumerable.Range(0, 8).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray();

        // Row 0: clean single filter activation (V1 uses FtPtr=1)
        rows[0][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 };
        // Row 4: conflict (V1 uses FtPtr=1, V2 simultaneously uses FtPtr=4 on same SID chip!)
        rows[0][4] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 52), Inst = 1 };
        rows[1][4] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 55), Inst = 2 };

        var snap = PreviewTrackerSnapshot.Build(
            rows, 8, 0.12, 8, 4, 8, 1, 4, 4, 1, [SidChipModel.Mos8580], insts, tables);

        var st0 = snap.GetChipFilterStateAt(0, 0);
        Assert.Equal("LP", st0.Mode);
        Assert.Equal((byte)0x42, st0.Cutoff);
        Assert.Equal((byte)4, st0.Resonance);
        Assert.False(st0.HasConflict);

        var st4 = snap.GetChipFilterStateAt(0, 4);
        Assert.True(st4.HasConflict);
        Assert.Equal(1, snap.CountChipFilterConflicts(0));
    }

    [Fact]
    public void MidiExporter_WritesValidSmfType1ReadableByMidiParser()
    {
        var tables = new SongTables();
        var insts = new List<InstrumentDef> { new() { Id = 1, Name = "Lead" } };
        var rows = new TrackerRow[3][];
        for (int ch = 0; ch < 3; ch++)
            rows[ch] = Enumerable.Range(0, 16).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray();

        rows[0][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 }; // C4 (MIDI 60)
        rows[0][4] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 52), Inst = 1 }; // E4 (MIDI 64)
        rows[0][8] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var snap = PreviewTrackerSnapshot.Build(
            rows, 16, 0.125, 16, 4, 16, 1, 4, 4, 1, [SidChipModel.Mos8580], insts, tables);

        string tmpMid = Path.Combine(Path.GetTempPath(), $"m2s_export_{Guid.NewGuid():N}.mid");
        try
        {
            MidiExporter.ExportToFile(snap, tmpMid, "Tracker Roundtrip");
            Assert.True(File.Exists(tmpMid));
            var parsed = MidiParser.ParseMidiFull(tmpMid);
            var allNotes = parsed.Tracks.SelectMany(t => t).ToList();
            Assert.Equal(2, allNotes.Count);
            Assert.Equal(60, allNotes[0].Pitch);
            Assert.Equal(64, allNotes[1].Pitch);

            // Verify C64 raster estimate & live SID register summary
            var raster = snap.EstimateRasterTime(multispeed: 2, isNtsc: false);
            Assert.Equal(44, raster.EstimatedLines);
            Assert.Equal(312, raster.FrameLines);
            var reg = snap.GetVoiceRegisterSummaryAt(0, 4);
            Assert.True(reg.GateOn);
            Assert.Equal("E-4", reg.NoteText);

            // Verify multi-chip profile registry foundation
            Assert.True(SoundChipRegistry.Mos8580.IsEmulationImplemented);
            Assert.Equal(9, SoundChipRegistry.Mos8580.MaxChannels);
            Assert.Equal(5, SoundChipRegistry.Nes2A03.ChannelsPerChip);
            Assert.NotNull(SoundChipRegistry.FindById("ym2612"));
        }
        finally
        {
            if (File.Exists(tmpMid)) File.Delete(tmpMid);
        }
    }

    [Fact]
    public void ConvertStandaloneMultiSubtune_WritesTwoSubtunesIntoSingleGts5Sng()
    {
        string tmpSng = Path.Combine(Path.GetTempPath(), $"m2s_multisub_{Guid.NewGuid():N}.sng");
        try
        {
            var sub0 = new SubtuneEntry
            {
                Name = "00 Title",
                StandaloneSong = new StandaloneSongSpec { Bpm = 120, Bars = 2, TsNum = 4, TsDen = 4, RowsPerBeat = 4 },
                TrackerOverrides = [new TrackerCellOverride { Channel = 0, Row = 0, Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 }],
            };
            var sub1 = new SubtuneEntry
            {
                Name = "01 Tavern",
                StandaloneSong = new StandaloneSongSpec { Bpm = 132, Bars = 2, TsNum = 4, TsDen = 4, RowsPerBeat = 4 },
                TrackerOverrides = [new TrackerCellOverride { Channel = 0, Row = 0, Note = (byte)(Gt2Constants.NoteMin + 55), Inst = 3 }],
            };

            var opts = new ConversionOptions
            {
                MidiPath = "",
                SngPath = tmpSng,
                SongTitle = "Multi Subtune Test",
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                StandaloneSong = sub0.StandaloneSong.Clone(),
                Subtunes = [sub0, sub1],
            };

            var res = new ConversionPipeline().Convert(opts, _ => { });
            Assert.True(File.Exists(res.SngPath));
            var bytes = File.ReadAllBytes(res.SngPath);
            Assert.Equal("GTS5", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal(2, bytes[100]); // 2 subtunes packed into one GTS5 file!
        }
        finally
        {
            if (File.Exists(tmpSng)) File.Delete(tmpSng);
            string sid = Path.ChangeExtension(tmpSng, ".sid");
            if (File.Exists(sid)) File.Delete(sid);
        }
    }

    [Fact]
    public void SngReader_ComputeRowTimestamps_HonorsMidSongTempoAndFunkTempo()
    {
        var tables = new SongTables();
        tables.StL.Add(4);
        tables.StR.Add(2);
        var rows = new TrackerRow[3][];
        for (int ch = 0; ch < 3; ch++)
            rows[ch] = Enumerable.Range(0, 8).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray();

        // Row 0: F03 on ch1 (0.06s/row @ 50Hz) -> rows 0, 1 = 0.06 + 0.06 = 0.12s
        rows[1][0] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetTempo, Data = 3 };
        // Row 2: F06 on ch0 (0.12s/row @ 50Hz) -> rows 2, 3 = 0.12 + 0.12 = 0.24s (cum 0.36s)
        rows[0][2] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetTempo, Data = 6 };
        // Row 4: E01 Funktempo (4, 2 ticks -> 0.08, 0.04) -> rows 4, 5 = 0.12s (cum 0.48s)
        rows[2][4] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdFunkTempo, Data = 1 };
        // Row 6: F03 back to 0.06s/row -> rows 6, 7 = 0.12s (cum 0.60s)
        rows[0][6] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetTempo, Data = 3 };

        double[] rt = SngReader.ComputeRowTimestamps(rows, tables, 8, tickHz: 50.0, initialTempoTicks: 6);
        Assert.Equal(9, rt.Length);
        Assert.Equal(0.00, rt[0], 4);
        Assert.Equal(0.06, rt[1], 4);
        Assert.Equal(0.12, rt[2], 4);
        Assert.Equal(0.24, rt[3], 4);
        Assert.Equal(0.36, rt[4], 4);
        Assert.Equal(0.44, rt[5], 4);
        Assert.Equal(0.48, rt[6], 4);
        Assert.Equal(0.60, rt[8], 4);

        var snap = PreviewTrackerSnapshot.Build(
            rows, 8, 0.075, 4, 2, 8, 1, 4, 4, 1, [SidChipModel.Mos8580],
            [new InstrumentDef { Id = 1, Name = "Test" }], tables, rowTimesSec: rt);
        Assert.Equal(0.36, snap.TimeForRow(4), 4);
        Assert.Equal(4, snap.RowForTime(0.40));
        Assert.Equal(6, snap.RowForTime(0.50));
    }
}
