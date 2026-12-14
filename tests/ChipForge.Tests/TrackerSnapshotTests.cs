using ChipForge.Core;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

[CollectionDefinition("PreviewAudioService", DisableParallelization = true)]
public sealed class PreviewAudioServiceCollectionDefinition;

[Collection("PreviewAudioService")]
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
    public void TrackerCellOverride_AppliesSelectivelyAndRoundTripsInProjectArchive()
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

        // .chipforge archive roundtrip
        string tmp = Path.Combine(Path.GetTempPath(), $"cf_tracker_ov_{Guid.NewGuid():N}.chipforge");
        try
        {
            var proj = new ChipForgeProjectFile
            {
                Tracker = new ProjectTrackerData
                {
                    Subtunes = [new SubtuneEntry { Name = "00 Main", TrackerOverrides = overrides }],
                }
            };
            ProjectArchive.Save(tmp, proj);
            var loaded = ProjectArchive.Load(tmp);
            Assert.Single(loaded.Tracker.Subtunes);
            var loadedOvs = loaded.Tracker.Subtunes[0].TrackerOverrides;
            Assert.Equal(2, loadedOvs.Count);
            Assert.Equal((byte)0x26, loadedOvs[0].Data);
            Assert.Equal((byte)Gt2Constants.NoteKeyOff, loadedOvs[1].Note);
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

            var res = new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken);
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
            Assert.Equal(26, raster.EstimatedLines);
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
    public void EstimateRasterTime_SparseSongIsStrictlyFewerLinesThanDense9VoiceFilteredSongWithTables()
    {
        var sparseTables = new SongTables();
        var sparseRows = Enumerable.Range(0, 3)
            .Select(_ => Enumerable.Range(0, 16).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray())
            .ToArray();
        var sparseSnap = PreviewTrackerSnapshot.Build(
            sparseRows, 16, 0.125, 16, 4, 16, 1, 4, 4, 1,
            [SidChipModel.Mos8580],
            [new InstrumentDef { Id = 1, Name = "Empty" }],
            sparseTables);

        var sparse3SidRows = Enumerable.Range(0, 9)
            .Select(_ => Enumerable.Range(0, 16).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray())
            .ToArray();
        var sparse3SidSnap = PreviewTrackerSnapshot.Build(
            sparse3SidRows, 16, 0.125, 16, 4, 16, 1, 4, 4, 3,
            [SidChipModel.Mos8580, SidChipModel.Mos8580, SidChipModel.Mos8580],
            [new InstrumentDef { Id = 1, Name = "Empty" }],
            new SongTables());

        var denseTables = new SongTables();
        denseTables.WtL.Add(0x21); denseTables.WtR.Add(0x00); denseTables.WtL.Add(0xFF); denseTables.WtR.Add(0x00);
        denseTables.PtL.Add(0x10); denseTables.PtR.Add(0x80); denseTables.PtL.Add(0xFF); denseTables.PtR.Add(0x00);
        denseTables.FtL.Add(0x90); denseTables.FtR.Add(0xF7); denseTables.FtL.Add(0xFF); denseTables.FtR.Add(0x00);

        var denseInst = new InstrumentDef { Id = 1, Name = "FilteredLead", WtPtr = 1, PtPtr = 1, FtPtr = 1 };
        var denseRows = Enumerable.Range(0, 9)
            .Select(ch => Enumerable.Range(0, 16).Select(r => r == 0
                ? new TrackerRow
                {
                    Note = (byte)(Gt2Constants.NoteMin + 48 + (ch % 12)),
                    Inst = 1,
                    Cmd = Gt2Constants.CmdSetFilterPtr,
                    Data = 1,
                }
                : new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray())
            .ToArray();

        var denseSnap = PreviewTrackerSnapshot.Build(
            denseRows, 16, 0.125, 16, 4, 16, 1, 4, 4, 3,
            [SidChipModel.Mos8580, SidChipModel.Mos8580, SidChipModel.Mos8580],
            [denseInst],
            denseTables);

        var sparse1 = sparseSnap.EstimateRasterTime(multispeed: 1, isNtsc: false);
        var sparse3 = sparse3SidSnap.EstimateRasterTime(multispeed: 1, isNtsc: false);
        var dense = denseSnap.EstimateRasterTime(multispeed: 1, isNtsc: false);

        Assert.True(sparse1.EstimatedLines < dense.EstimatedLines,
            $"Expected sparse 1-SID ({sparse1.EstimatedLines}) < dense 9-voice filtered ({dense.EstimatedLines})");
        Assert.True(sparse3.EstimatedLines < dense.EstimatedLines,
            $"Expected empty 3-SID ({sparse3.EstimatedLines}) < dense 9-voice filtered ({dense.EstimatedLines})");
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

            var res = new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken);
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
    public void ConvertStandaloneMultiSubtune_TripleSid_ExportsAndRoundTripsViaSngReader()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_3sid_multi_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string tmpSng = Path.Combine(tmpDir, "triple_multi.sng");

            static MutablePatternData MakePat(int rows, params (int Row, byte Note, byte Inst, byte Cmd, byte Data)[] cells)
            {
                var arr = new TrackerRow[rows];
                Array.Fill(arr, TrackerRow.Empty);
                foreach (var (r, n, i, c, d) in cells)
                    arr[r] = new TrackerRow { Note = n, Inst = i, Cmd = c, Data = d };
                return MutablePatternData.FromTrackerRows(arr);
            }

            static MutableArrangementData Make9ChArrangement(
                List<MutablePatternData> patterns,
                List<MutableChannelOrderList> orders) => new()
            {
                Patterns = patterns,
                ChannelOrders = orders,
            };

            // Subtune 0: 32 rows (2 slots of 16), loop-back to order index 1 on Ch 0, distinct notes on all 3 SID chips (Ch 0, 3, 6, 8)
            var sub0Pats = new List<MutablePatternData>
            {
                MakePat(16, (0, (byte)(Gt2Constants.NoteMin + 48), 1, Gt2Constants.CmdSetTempo, 0x06)), // C-4, F06
                MakePat(16, (0, (byte)(Gt2Constants.NoteMin + 52), 1, 0, 0)),                           // E-4
                MakePat(16, (4, (byte)(Gt2Constants.NoteMin + 36), 1, 0, 0)),                           // C-3 (SID2 Ch 3)
                MakePat(16, (2, (byte)(Gt2Constants.NoteMin + 60), 1, 0, 0)),                           // C-5 (SID3 Ch 6)
                MakePat(16, (8, (byte)(Gt2Constants.NoteMin + 67), 1, Gt2Constants.CmdSetAd, 0x24)),  // G-5 + 5xy (SID3 Ch 8)
                MakePat(16),                                                                            // Empty
            };
            var sub0Orders = new List<MutableChannelOrderList>
            {
                new() { Slots = [new() { PatternId = 0 }, new() { PatternId = 1, Transpose = 2 }], LoopOrderIndex = 1 }, // Ch 0
                new() { Slots = [new() { PatternId = 5 }, new() { PatternId = 5 }], LoopOrderIndex = 0 },                // Ch 1
                new() { Slots = [new() { PatternId = 5 }, new() { PatternId = 5 }], LoopOrderIndex = 0 },                // Ch 2
                new() { Slots = [new() { PatternId = 2, RepeatCount = 2 }], LoopOrderIndex = 0 },                        // Ch 3 (SID2)
                new() { Slots = [new() { PatternId = 5 }, new() { PatternId = 5 }], LoopOrderIndex = 0 },                // Ch 4
                new() { Slots = [new() { PatternId = 5 }, new() { PatternId = 5 }], LoopOrderIndex = 0 },                // Ch 5
                new() { Slots = [new() { PatternId = 3 }, new() { PatternId = 5 }], LoopOrderIndex = 0 },                // Ch 6 (SID3)
                new() { Slots = [new() { PatternId = 5 }, new() { PatternId = 5 }], LoopOrderIndex = 0 },                // Ch 7
                new() { Slots = [new() { PatternId = 4 }, new() { PatternId = 4 }], LoopOrderIndex = 1 },                // Ch 8 (SID3)
            };

            // Subtune 1: 16 rows, distinct notes + TrackerOverrides on Ch 4 (SID2) and Ch 7 (SID3)
            var sub1Pats = new List<MutablePatternData>
            {
                MakePat(16, (0, (byte)(Gt2Constants.NoteMin + 55), 1, Gt2Constants.CmdSetTempo, 0x05)), // G-4, F05
                MakePat(16),
            };
            var sub1Orders = Enumerable.Range(0, 9)
                .Select(ch => new MutableChannelOrderList
                {
                    Slots = [new() { PatternId = ch == 0 ? 0 : 1 }],
                    LoopOrderIndex = 0,
                })
                .ToList();

            // Subtune 2: 24 rows (12-row 3/4 patterns!), distinct notes on Ch 0, Ch 5, Ch 8
            var sub2Pats = new List<MutablePatternData>
            {
                MakePat(12, (0, (byte)(Gt2Constants.NoteMin + 45), 1, Gt2Constants.CmdSetTempo, 0x07)), // A-3, F07
                MakePat(12, (6, (byte)(Gt2Constants.NoteMin + 57), 1, 0, 0)),                           // A-4 (SID2 Ch 5)
                MakePat(12, (3, (byte)(Gt2Constants.NoteMin + 69), 1, 0, 0)),                           // A-5 (SID3 Ch 8)
                MakePat(12),
            };
            var sub2Orders = Enumerable.Range(0, 9)
                .Select(ch => new MutableChannelOrderList
                {
                    Slots = [new() { PatternId = ch switch { 0 => 0, 5 => 1, 8 => 2, _ => 3 }, RepeatCount = 2 }],
                    LoopOrderIndex = 0,
                })
                .ToList();

            var sub0 = new SubtuneEntry
            {
                Name = "00 Overworld",
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 120,
                    Bars = 2,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    Arrangement = Make9ChArrangement(sub0Pats, sub0Orders),
                },
            };
            var sub1 = new SubtuneEntry
            {
                Name = "01 Boss",
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 140,
                    Bars = 1,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    Arrangement = Make9ChArrangement(sub1Pats, sub1Orders),
                },
                TrackerOverrides =
                [
                    new TrackerCellOverride { Channel = 4, Row = 2, Note = (byte)(Gt2Constants.NoteMin + 50), Inst = 1 }, // D-4 on SID2 Ch 4
                    new TrackerCellOverride { Channel = 7, Row = 10, Note = (byte)(Gt2Constants.NoteMin + 64), Inst = 1 }, // E-5 on SID3 Ch 7
                ],
            };
            var sub2 = new SubtuneEntry
            {
                Name = "02 Waltz",
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 110,
                    Bars = 2,
                    TsNum = 3,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    Arrangement = Make9ChArrangement(sub2Pats, sub2Orders),
                },
            };

            var opts = new ConversionOptions
            {
                MidiPath = "",
                SngPath = tmpSng,
                SongTitle = "Triple Multi Test",
                Author = "ChipForge",
                Copyright = "2026",
                NumSids = 3,
                SidModel = SidChipModel.Mos8580,
                SidModels = [SidChipModel.Mos8580, SidChipModel.Mos6581, SidChipModel.Mos8580],
                VideoStandard = VideoStandard.Ntsc,
                StandaloneSong = sub0.StandaloneSong.Clone(),
                Subtunes = [sub0, sub1, sub2],
            };

            var res = new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(res.SngPath));
            byte[] sngBytes = File.ReadAllBytes(res.SngPath);
            Assert.Equal("GTS5", System.Text.Encoding.ASCII.GetString(sngBytes, 0, 4));
            Assert.Equal(6, sngBytes[100]); // 3 logical 3-SID subtunes == 6 paired 6-channel GTS5 subtunes

            // Re-import all 3 logical subtunes via SngReader and verify exact 9-ch state
            var p0 = SngReader.ReadFile(res.SngPath, subtuneIndex: 0);
            Assert.Equal(3, p0.NumSids);
            Assert.Equal(3, p0.SubtuneCount);
            Assert.Equal(0, p0.SubtuneIndex);
            Assert.True(p0.IsNtsc);
            Assert.Equal(9, p0.ChannelOrders.Count);
            Assert.Equal(9, p0.ExpandedRows.Length);
            Assert.Equal(32, p0.TotalRows);
            Assert.Equal(16, p0.BarRows);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 48), p0.ExpandedRows[0][0].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 54), p0.ExpandedRows[0][16].Note); // E-4 transposed +2 -> F#4
            Assert.Equal((byte)(Gt2Constants.NoteMin + 36), p0.ExpandedRows[3][4].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 36), p0.ExpandedRows[3][20].Note); // RepeatCount=2
            Assert.Equal((byte)(Gt2Constants.NoteMin + 60), p0.ExpandedRows[6][2].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 67), p0.ExpandedRows[8][8].Note);
            Assert.Equal(Gt2Constants.CmdSetAd, p0.ExpandedRows[8][8].Cmd);
            Assert.Equal((byte)0x24, p0.ExpandedRows[8][8].Data);
            Assert.Equal(1, p0.ChannelLoopOrderIndices[0]);
            Assert.Equal(1, p0.ChannelLoopOrderIndices[8]);

            var p1 = SngReader.ReadFile(res.SngPath, subtuneIndex: 1);
            Assert.Equal(3, p1.NumSids);
            Assert.Equal(3, p1.SubtuneCount);
            Assert.Equal(1, p1.SubtuneIndex);
            Assert.Equal(9, p1.ExpandedRows.Length);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 55), p1.ExpandedRows[0][0].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 50), p1.ExpandedRows[4][2].Note); // TrackerOverride on Ch 4
            Assert.Equal((byte)(Gt2Constants.NoteMin + 64), p1.ExpandedRows[7][10].Note); // TrackerOverride on Ch 7

            var p2 = SngReader.ReadFile(res.SngPath, subtuneIndex: 2);
            Assert.Equal(3, p2.NumSids);
            Assert.Equal(3, p2.SubtuneCount);
            Assert.Equal(2, p2.SubtuneIndex);
            Assert.Equal(9, p2.ExpandedRows.Length);
            Assert.Equal(24, p2.TotalRows);
            Assert.Equal(12, p2.BarRows);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 45), p2.ExpandedRows[0][0].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 57), p2.ExpandedRows[5][6].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 57), p2.ExpandedRows[5][18].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 69), p2.ExpandedRows[8][3].Note);

            // Verify 3-SID multi-subtune relocation path produces valid PSID v4 header
            byte[] templatePsidV4 = new byte[128];
            templatePsidV4[0] = (byte)'P'; templatePsidV4[1] = (byte)'S'; templatePsidV4[2] = (byte)'I'; templatePsidV4[3] = (byte)'D';
            templatePsidV4[5] = 0x04; // PSID v4
            templatePsidV4[7] = 0x7C; // dataOffset = 124
            templatePsidV4[15] = 0x03; // songs = 3 logical subtunes
            templatePsidV4[17] = 0x01; // startSong = 1
            string fakeReloc = CreateFakePsidRelocExecutable(tmpDir, templatePsidV4);

            var (okSid, outSidPath, binSize, _) = ConversionPipeline.RelocateSngBytes(
                sngBytes, tmpSng,
                numSids: 3,
                sidModel: "8580",
                chipModels: ["8580", "6581", "8580"],
                multispeed: 1,
                sid2Addr: DualSid.DefaultSid2Address,
                maxRamBytes: null,
                gt2RelocExplicit: null,
                zx02Explicit: null,
                commit: true,
                log: _ => { },
                isNtsc: true,
                gtUltraRelocExplicit: fakeReloc);

            Assert.True(okSid);
            Assert.Equal(128, binSize);
            Assert.True(File.Exists(outSidPath));
            byte[] sidBytes = File.ReadAllBytes(outSidPath);
            Assert.Equal((byte)0x04, sidBytes[5]); // PSID v4
            Assert.Equal((byte)0x03, sidBytes[15]); // 3 songs preserved
            Assert.Equal((byte)0x42, sidBytes[Gt2Constants.PsidSecondSidAddrOffset]); // $D420
            Assert.Equal((byte)0x44, sidBytes[Gt2Constants.PsidThirdSidAddrOffset]); // $D440
            Assert.Equal((byte)0x02, sidBytes[Gt2Constants.PsidFlagsHighOffset] & 0x03); // SID3 8580
            Assert.Equal((byte)0x68, sidBytes[Gt2Constants.PsidFlagsLowOffset] & 0xFC); // SID1 8580 (0x20) | SID2 6581 (0x40) | NTSC (0x08)
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DualSid_SerializeMultiSubtuneSng_TripleSid_EnforcesLimitsAndDistinguishesFromDualSid()
    {
        var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
        IReadOnlyList<InstrumentDef> insts = [built.Instruments[0]];

        var nonEmptyPat = Enumerable.Range(0, 16)
            .Select(r => r == 0 ? new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 } : TrackerRow.Empty)
            .ToArray();
        var emptyPat = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToArray();

        // 1. Maximum 16 logical 3-SID subtunes (32 paired GTS5 subtunes) succeeds and round-trips cleanly
        IReadOnlyList<IReadOnlyList<TrackerRow>> pats = [nonEmptyPat, emptyPat];
        var orders16 = Enumerable.Range(0, Gt2Constants.MaxSubtunes / 2)
            .Select(s => (IReadOnlyList<byte[]>)Enumerable.Range(0, 9)
                .Select(ch => ch == s % 9 ? new byte[] { 0x00, 0xFF, 0x00 } : new byte[] { 0x01, 0xFF, 0x00 })
                .ToList())
            .ToList();

        byte[] sng16 = DualSid.SerializeMultiSubtuneSng(
            "Max 3SID", "Auth", "2026", insts, pats, orders16, built.Tables, numSids: 3);
        Assert.Equal(Gt2Constants.MaxSubtunes, sng16[100]);
        var parsedLast = SngReader.ReadBytes(sng16, subtuneIndex: 15);
        Assert.Equal(3, parsedLast.NumSids);
        Assert.Equal(16, parsedLast.SubtuneCount);
        Assert.Equal((byte)(Gt2Constants.NoteMin + 48), parsedLast.ExpandedRows[15 % 9][0].Note);

        // 2. 17 logical 3-SID subtunes exceeds GTS5 paired limit (34 > 32) and throws cleanly
        var orders17 = orders16.Concat([orders16[0]]).ToList();
        Assert.Throws<ArgumentException>(() => DualSid.SerializeMultiSubtuneSng(
            "Too Many 3SID", "Auth", "2026", insts, pats, orders17, built.Tables, numSids: 3));

        // 3. 208 non-empty patterns leaves no room for GTUltra dummy pattern -> throws cleanly without silent corruption
        var fullNonEmptyPats = Enumerable.Range(0, Gt2Constants.MaxPatterns)
            .Select(i => (IReadOnlyList<TrackerRow>)Enumerable.Range(0, 16)
                .Select(r => r == 0 ? new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + (i % 48)), Inst = 1 } : TrackerRow.Empty)
                .ToArray())
            .ToList();
        IReadOnlyList<IReadOnlyList<byte[]>> twoSubOrders =
        [
            Enumerable.Range(0, 9).Select(_ => new byte[] { 0x00, 0xFF, 0x00 }).ToList(),
            Enumerable.Range(0, 9).Select(_ => new byte[] { 0x01, 0xFF, 0x00 }).ToList(),
        ];
        Assert.Throws<ArgumentException>(() => DualSid.SerializeMultiSubtuneSng(
            "Full 208", "Auth", "2026", insts, fullNonEmptyPats, twoSubOrders, built.Tables, numSids: 3));

        // 4. 208 patterns WITH an existing empty pattern reuses emptyPid and succeeds cleanly
        var fullWithOneEmpty = fullNonEmptyPats.Take(Gt2Constants.MaxPatterns - 1)
            .Append((IReadOnlyList<TrackerRow>)emptyPat)
            .ToList();
        byte[] sng208 = DualSid.SerializeMultiSubtuneSng(
            "Reuse Empty", "Auth", "2026", insts, fullWithOneEmpty, twoSubOrders, built.Tables, numSids: 3);
        var parsed208 = SngReader.ReadBytes(sng208, subtuneIndex: 1);
        Assert.Equal(3, parsed208.NumSids);
        Assert.Equal(2, parsed208.SubtuneCount);
        Assert.Equal(Gt2Constants.MaxPatterns, parsed208.Patterns.Count);

        // 5. Negative check: a 4-subtune 2-SID song whose first pair has empty ch 3..5 in subtune 1
        //    must NOT be misclassified as a 2-subtune 3-SID song!
        IReadOnlyList<IReadOnlyList<byte[]>> dual4Orders =
        [
            Enumerable.Range(0, 6).Select(ch => ch == 0 ? new byte[] { 0x00, 0xFF, 0x00 } : new byte[] { 0x01, 0xFF, 0x00 }).ToList(),
            Enumerable.Range(0, 6).Select(ch => ch == 0 ? new byte[] { 0x00, 0xFF, 0x00 } : new byte[] { 0x01, 0xFF, 0x00 }).ToList(),
            Enumerable.Range(0, 6).Select(ch => ch == 0 ? new byte[] { 0x00, 0xFF, 0x00 } : new byte[] { 0x01, 0xFF, 0x00 }).ToList(),
            Enumerable.Range(0, 6).Select(ch => ch == 4 ? new byte[] { 0x00, 0xFF, 0x00 } : new byte[] { 0x01, 0xFF, 0x00 }).ToList(),
        ];
        byte[] sngDual4 = DualSid.SerializeMultiSubtuneSng(
            "Dual 4Sub", "Auth", "2026", insts, pats, dual4Orders, built.Tables, numSids: 2);
        var parsedDual4 = SngReader.ReadBytes(sngDual4, subtuneIndex: 3);
        Assert.Equal(2, parsedDual4.NumSids);
        Assert.Equal(4, parsedDual4.SubtuneCount);
        Assert.Equal((byte)(Gt2Constants.NoteMin + 48), parsedDual4.ExpandedRows[4][0].Note);
    }

    private static string CreateFakePsidRelocExecutable(string dir, string payload, int exitCode = 0)
        => CreateFakePsidRelocExecutable(dir, System.Text.Encoding.ASCII.GetBytes(payload), exitCode);

    private static string CreateFakePsidRelocExecutable(string dir, byte[] payloadBytes, int exitCode = 0)
    {
        string tplPath = Path.Combine(dir, $"fake_psid_tpl_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(tplPath, payloadBytes);
        if (OperatingSystem.IsWindows())
        {
            string cmdPath = Path.Combine(dir, $"fake_gt2reloc_{Guid.NewGuid():N}.cmd");
            string body = exitCode == 0
                ? $"@echo off\r\ncopy /y \"{tplPath}\" \"%~2\" >nul\r\nexit /b 0\r\n"
                : $"@echo off\r\nexit /b {exitCode}\r\n";
            File.WriteAllText(cmdPath, body, System.Text.Encoding.ASCII);
            return cmdPath;
        }

        string shPath = Path.Combine(dir, $"fake_gt2reloc_{Guid.NewGuid():N}.sh");
        string shBody = exitCode == 0
            ? $"#!/bin/sh\ncp '{tplPath}' \"$2\"\nexit 0\n"
            : $"#!/bin/sh\nexit {exitCode}\n";
        File.WriteAllText(shPath, shBody, System.Text.Encoding.ASCII);
        File.SetUnixFileMode(shPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shPath;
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

    [Fact]
    public void InstrumentDef_Clone_PreservesAutoVariantRule()
    {
        var orig = new InstrumentDef
        {
            Id = 5,
            Name = "SF Violin",
            AutoVariantRule = new InstrumentVariantRule
            {
                GroupId = 2,
                GroupName = "Violin",
                MinPitch = 52,
                MaxPitch = 84,
                MinVelocity = 32,
                MaxVelocity = 110,
                MinDurationSec = 0.25f,
                MaxDurationSec = 3.5f,
                Articulation = "legato",
            },
        };
        var copy = orig.Clone();
        Assert.NotNull(copy.AutoVariantRule);
        Assert.Equal(2, copy.AutoVariantRule!.GroupId);
        Assert.Equal("Violin", copy.AutoVariantRule.GroupName);
        Assert.Equal(52, copy.AutoVariantRule.MinPitch);
        Assert.Equal(84, copy.AutoVariantRule.MaxPitch);
        Assert.Equal(32, copy.AutoVariantRule.MinVelocity);
        Assert.Equal(110, copy.AutoVariantRule.MaxVelocity);
        Assert.Equal(0.25f, copy.AutoVariantRule.MinDurationSec);
        Assert.Equal(3.5f, copy.AutoVariantRule.MaxDurationSec);
        Assert.Equal("legato", copy.AutoVariantRule.Articulation);
    }

    [Fact]
    public unsafe void PreviewAudioService_PreservesCustomizedAndMultiLayerSidFontInstrumentsAcrossReRenders()
    {
        string tmpMidi = Path.Combine(Path.GetTempPath(), $"cf_cust_inst_{Guid.NewGuid():N}.mid");
        try
        {
            // Minimal Format 1 MIDI: 2 tracks (Track 0 meta, Track 1 Violin prog 40, Track 2 Recorder prog 74)
            var midi = new List<byte>();
            midi.AddRange("MThd"u8);
            midi.AddRange([0, 0, 0, 6, 0, 1, 0, 3, 0x01, 0xE0]); // format 1, 3 tracks, div 480
            void AddTrack(params byte[] evBytes)
            {
                midi.AddRange("MTrk"u8);
                int len = evBytes.Length + 4;
                midi.AddRange([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
                midi.AddRange(evBytes);
                midi.AddRange([0x00, 0xFF, 0x2F, 0x00]);
            }
            AddTrack(0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20); // 120 BPM
            AddTrack(0x00, 0xC0, 40, 0x00, 0x90, 69, 100, 0x83, 0x60, 0x80, 69, 0);
            AddTrack(0x00, 0xC1, 74, 0x00, 0x91, 64, 96, 0x83, 0x60, 0x81, 64, 0);
            File.WriteAllBytes(tmpMidi, [.. midi]);

            PreviewAudioService.ClearSidInstruments();
            var opts = new ConversionOptions
            {
                MidiPath = tmpMidi,
                SidModel = SidChipModel.Mos8580,
                NumSids = 1,
                Multispeed = 1,
            };

            // Without SidFont/Autotune or manual instruments, no Classic GM instruments are auto-created
            Assert.True(PreviewAudioService.HasMissingSidFontOrInstruments(opts));
            PreviewAudioService.PrewarmSidSnapshot(opts);
            Assert.Empty(PreviewAudioService.LastSidInstruments);

            // Creating a manual instrument satisfies the prerequisite without creating Classic GM fallback slots
            var initManual = PreviewAudioService.CreateCustomInstrument("Init Manual");
            Assert.NotNull(initManual);
            Assert.False(PreviewAudioService.HasMissingSidFontOrInstruments(opts));
            PreviewAudioService.PrewarmSidSnapshot(opts);
            Assert.True(PreviewAudioService.LastSidInstruments.Count >= 1);
            int targetId = PreviewAudioService.LastSidInstruments[0].Id;

            var g1 = new NativeSidGenome { Ad = 0x19, Sr = 0xA4, GateTimer = 0x02, FirstWave = 0x09, WtLen = 1, WtLoop = -1 };
            g1.WtWave[0] = 0x41; g1.WtNote[0] = 0x00;
            var g2 = new NativeSidGenome { Ad = 0x19, Sr = 0xA4, GateTimer = 0x02, FirstWave = 0x09, WtLen = 1, WtLoop = -1 };
            g2.WtWave[0] = 0x21; g2.WtNote[0] = 0x00;
            var f = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x80, FiltRes = 4, FiltVoiceMask = 0x07 };
            var l1 = ChipForge.Core.SidFont.SidFontLayer.FromNative(in g1, in f, "8580");
            var l2 = ChipForge.Core.SidFont.SidFontLayer.FromNative(in g2, in f, "8580") with { DetuneCents = 7f, LayerVol = 12 };

            var twoVoiceTier = new ChipForge.Core.SidFont.SidFontTier
            {
                Kind = ChipForge.Core.SidFont.SidFontTierKinds.SameChip2v,
                Voices = 2,
                Chips = ["8580"],
                NeedsFilter = true,
                Loss = 0.12f,
                Layers = [l1, l2],
            };

            var replaced = PreviewAudioService.ImportOrReplaceFromSidFontTier(twoVoiceTier, "Oboe 2V", replaceInstrumentId: targetId);
            Assert.NotNull(replaced);
            Assert.Equal(targetId, replaced!.Id);
            Assert.NotNull(replaced.ExtraLayers);
            Assert.Single(replaced.ExtraLayers!);
            int subId = replaced.ExtraLayers[0].InstId;
            var rules = PreviewAudioService.GetAllVariantRules();
            Assert.False(rules.ContainsKey(subId));
            Assert.Equal(targetId, PreviewAudioService.ResolveVariantInstrumentId(targetId, 60, 100, 0.5f, false));
            Assert.Equal(subId, PreviewAudioService.ResolveVariantInstrumentId(subId, 60, 100, 0.5f, false));

            // Replacing the 2V instrument with a 1V tier must clean up the old SL1 sub-layer
            var oneVoiceTier = new ChipForge.Core.SidFont.SidFontTier
            {
                Kind = ChipForge.Core.SidFont.SidFontTierKinds.Filtered1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = true,
                Loss = 0.20f,
                Layers = [l1],
            };
            var replaced1v = PreviewAudioService.ImportOrReplaceFromSidFontTier(oneVoiceTier, "Violin 1V", replaceInstrumentId: targetId);
            Assert.NotNull(replaced1v);
            Assert.Null(replaced1v!.ExtraLayers);
            Assert.Equal(0, replaced1v.DualLayerInstId);
            Assert.Null(PreviewAudioService.LastSidInstruments.FirstOrDefault(i => i.Id == subId));

            // Re-import 2V tier for the rest of the test
            replaced = PreviewAudioService.ImportOrReplaceFromSidFontTier(twoVoiceTier, "Oboe 2V", replaceInstrumentId: targetId)!;
            subId = replaced.ExtraLayers![0].InstId;

            // Re-running PrewarmSidSnapshot (as Play/Render does) must NOT overwrite or drop the customized 2V instrument!
            PreviewAudioService.PrewarmSidSnapshot(opts);
            var afterPrimary = PreviewAudioService.LastSidInstruments.FirstOrDefault(i => i.Id == targetId);
            var afterSub = PreviewAudioService.LastSidInstruments.FirstOrDefault(i => i.Id == subId);
            Assert.NotNull(afterPrimary);
            Assert.NotNull(afterSub);
            Assert.Equal("Oboe 2V", afterPrimary!.Name);
            Assert.Equal(0x19, afterPrimary.Ad);
            Assert.Equal(subId, afterPrimary.DualLayerInstId);

            // Add another instrument so deleting targetId+subId still leaves >= 1 instrument
            var extra = PreviewAudioService.CreateCustomInstrument("KeepMe");
            Assert.NotNull(extra);
            Assert.True(PreviewAudioService.DeleteInstrument(targetId));
            PreviewAudioService.PrewarmSidSnapshot(opts);
            Assert.Null(PreviewAudioService.LastSidInstruments.FirstOrDefault(i => i.Id == targetId));
            Assert.Null(PreviewAudioService.LastSidInstruments.FirstOrDefault(i => i.Id == subId));
            Assert.NotNull(PreviewAudioService.LastSidInstruments.FirstOrDefault(i => i.Id == extra!.Id));
            Assert.NotEmpty(PreviewAudioService.ValidateSidPreviewInstruments(opts));

            // Even if StrophePlan changes (forcing PrepareSidAllocationCore), no new Classic GM or unrequested SidFont instruments are added in manual mode
            int countBeforePlanChange = PreviewAudioService.LastSidInstruments.Count;
            var optsWithPlan = new ConversionOptions
            {
                MidiPath = opts.MidiPath,
                SidModel = opts.SidModel,
                NumSids = opts.NumSids,
                Multispeed = opts.Multispeed,
                StrophePlan =
                [
                    new StrophePlanEntry
                    {
                        StropheIndex = 0,
                        LeadSidInstrumentId = PreviewAudioService.LastSidInstruments[0].Id,
                        AccompanimentSlots = [new StropheAccompanimentSlot { SourceTrackIndex = 2, SidInstrumentId = targetId }],
                    }
                ],
            };
            PreviewAudioService.PrewarmSidSnapshot(optsWithPlan);
            Assert.Equal(countBeforePlanChange, PreviewAudioService.LastSidInstruments.Count);

            // Deleting the last remaining instrument is also allowed and leaves an empty palette
            while (PreviewAudioService.LastSidInstruments.Count > 0)
                Assert.True(PreviewAudioService.DeleteInstrument(PreviewAudioService.LastSidInstruments[^1].Id));
            Assert.Empty(PreviewAudioService.LastSidInstruments);

            // Resetting customizations without a SidFont leaves no Classic GM instruments (requires SidFont or manual creation)
            PreviewAudioService.ResetInstrumentCustomizations();
            Assert.True(PreviewAudioService.HasMissingSidFontOrInstruments(opts));
            PreviewAudioService.PrewarmSidSnapshot(opts);
            Assert.Empty(PreviewAudioService.LastSidInstruments);
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
            if (File.Exists(tmpMidi)) File.Delete(tmpMidi);
        }
    }

    [Fact]
    public void CustomSidFont2V_HighWtNoteOffset_FoldsDownOctavesInPreviewAndLayering()
    {
        string tmpMidi = Path.Combine(Path.GetTempPath(), $"chipforge_oboe_fold_{Guid.NewGuid():N}.mid");
        var midi = new List<byte>();
        midi.AddRange("MThd"u8);
        midi.AddRange([0, 0, 0, 6, 0, 1, 0, 3, 0x01, 0xE0]); // format 1, 3 tracks, div 480
        void AddTrack(params byte[] evBytes)
        {
            midi.AddRange("MTrk"u8);
            int len = evBytes.Length + 4;
            midi.AddRange([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
            midi.AddRange(evBytes);
            midi.AddRange([0x00, 0xFF, 0x2F, 0x00]);
        }
        AddTrack(0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20); // 120 BPM
        AddTrack(
            0x00, 0xC0, 40,
            0x00, 0x90, 67, 100, 0x81, 0x70, 0x80, 67, 0,
            0x00, 0x90, 69, 100, 0x83, 0x60, 0x80, 69, 0,
            0x00, 0x90, 71, 100, 0x83, 0x60, 0x80, 71, 0,
            0x00, 0x90, 72, 100, 0x83, 0x60, 0x80, 72, 0);
        AddTrack(
            0x00, 0xC1, 74,
            0x00, 0x91, 94, 96, 0x81, 0x70, 0x81, 94, 0,
            0x00, 0x91, 96, 96, 0x83, 0x60, 0x81, 96, 0,
            0x00, 0x91, 98, 96, 0x83, 0x60, 0x81, 98, 0,
            0x00, 0x91, 101, 96, 0x83, 0x60, 0x81, 101, 0);
        File.WriteAllBytes(tmpMidi, [.. midi]);

        var g0 = new NativeSidGenome { Ad = 0x4F, Sr = 0xC6, GateTimer = 0x02, FirstWave = 0x21, WtLen = 1, WtLoop = -1 };
        var g1 = new NativeSidGenome { Ad = 0x4F, Sr = 0xC6, GateTimer = 0x02, FirstWave = 0x11, WtLen = 2, WtLoop = -1 };
        unsafe
        {
            g0.WtWave[0] = 0x21; g0.WtNote[0] = 0x00;
            g1.WtWave[0] = 0xE0; g1.WtNote[0] = 0x80;
            g1.WtWave[1] = 0x11; g1.WtNote[1] = 0x18; // +24 semitones
        }
        var f = new NativeFilterSpec();
        var layer0 = ChipForge.Core.SidFont.SidFontLayer.FromNative(in g0, in f, "8580");
        var layer1 = ChipForge.Core.SidFont.SidFontLayer.FromNative(in g1, in f, "8580") with { DetuneCents = 10f, LayerVol = 15 };
        var tier1v = new ChipForge.Core.SidFont.SidFontTier { Kind = "filtered_1v", Voices = 1, Chips = ["8580"], Layers = [layer0] };
        var tier2v = new ChipForge.Core.SidFont.SidFontTier { Kind = "same_chip_2v", Voices = 2, Chips = ["8580"], Layers = [layer0, layer1] };

        PreviewAudioService.ClearSidInstruments();
        try
        {
            // Simulate opening a MIDI/project before importing manual instruments (populates _lastPreparedAlloc)
            PreviewAudioService.PrewarmSidSnapshot(new ConversionOptions
            {
                MidiPath = tmpMidi,
                Autotune = true,
                NumSids = 2,
                Multispeed = 4,
            });

            var violin = PreviewAudioService.ImportOrReplaceFromSidFontTier(tier1v, "Violin")!;
            var oboe = PreviewAudioService.ImportOrReplaceFromSidFontTier(tier2v, "Oboe")!;
            int subId = oboe.DualLayerInstId;
            Assert.True(subId > 0);
            var subDef = PreviewAudioService.LastSidInstruments.First(i => i.Id == subId);

            var opts = new ConversionOptions
            {
                MidiPath = tmpMidi,
                Autotune = true,
                NumSids = 2,
                Multispeed = 4,
                Layering = true,
                Accompany = AccompanimentMode.On,
                StrophePlan =
                [
                    new StrophePlanEntry
                    {
                        StropheIndex = 1,
                        LeadSidInstrumentId = oboe.Id,
                        AccompanimentSlots = [new StropheAccompanimentSlot { RoleId = "discantus", SourceTrackIndex = 0, SidInstrumentId = violin.Id }],
                    }
                ],
            };
            Assert.Empty(PreviewAudioService.ValidateSidPreviewInstruments(opts));
            PreviewAudioService.PrewarmSidSnapshot(opts);
            var tl = PreviewAudioService.LastPreviewTimeline;
            var primaryNotes = tl.Where(n => n.SidInstId == oboe.Id).ToList();
            var subNotes = tl.Where(n => n.SidInstId == subId).ToList();
            Assert.True(primaryNotes.Count > 0, $"Expected primary Oboe (#{oboe.Id}) notes, got {primaryNotes.Count} / total={tl.Count}");
            Assert.True(subNotes.Count > 0, $"Expected SL1 Oboe (#{subId}) notes, got {subNotes.Count} / total={tl.Count}: [{string.Join(", ", tl.Take(6).Select(n => $"ch{n.VoiceIdx}:#{n.SidInstId}({n.Pitch})"))}]");
            Assert.True(primaryNotes.Select(n => n.VoiceIdx).Distinct().Union(subNotes.Select(n => n.VoiceIdx).Distinct()).Count() >= 2,
                "Expected primary and sub-layer of 2V Oboe to play on two distinct SID voices.");

            // Legacy .chipforge.json files that stored subId in VariantRules before primaryId must still resolve to primaryId!
            PreviewAudioService.RestoreVariantRules(new Dictionary<int, InstrumentVariantRule>
            {
                [subId] = new InstrumentVariantRule { GroupId = oboe.Id, GroupName = "Oboe" },
                [oboe.Id] = new InstrumentVariantRule { GroupId = oboe.Id, GroupName = "Oboe" },
            });
            Assert.Equal(oboe.Id, PreviewAudioService.ResolveVariantInstrumentId(oboe.Id, 72, 96, 0.5f, false));
            Assert.Equal(subId, PreviewAudioService.ResolveVariantInstrumentId(subId, 72, 96, 0.5f, false));

            // Deleting an unrelated instrument and reassigning tracks in StrophePlan must not leave stale unassigned-cell errors
            var tempInst = PreviewAudioService.CreateCustomInstrument("TempToDelete");
            Assert.NotNull(tempInst);
            Assert.True(PreviewAudioService.DeleteInstrument(tempInst!.Id));
            Assert.Empty(PreviewAudioService.ValidateSidPreviewInstruments(opts));
            foreach (var n in subNotes)
            {
                Assert.True(n.Pitch + 24 <= Gt2Constants.MidiNoteOffset + Gt2Constants.MaxFreqTableIndex,
                    $"Expected SL1 Oboe note {n.Pitch} + 24 wtNote to fold within SID frequency range, got {n.Pitch + 24}.");
            }

            PreviewAudioService.AuditionSidInstrumentLayers([(oboe, 0f, (byte)15), (subDef, 10f, (byte)15)], 60, is6581: false, multispeed: 4, gateSec: 0.05f);
            PreviewAudioService.ReleaseAuditionNote(60);
            PreviewAudioService.ReleaseAudition();
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
            if (File.Exists(tmpMidi)) File.Delete(tmpMidi);
        }
    }

    [Fact]
    public void LiveAudition_HighPitchWithWtNote24_FoldsDownAndReleaseNoteIsSymmetric()
    {
        var g0 = new NativeSidGenome { Ad = 0x4F, Sr = 0xC6, GateTimer = 0x02, FirstWave = 0x21, WtLen = 1, WtLoop = -1 };
        var g1 = new NativeSidGenome { Ad = 0x4F, Sr = 0xC6, GateTimer = 0x02, FirstWave = 0x11, WtLen = 2, WtLoop = -1 };
        unsafe
        {
            g0.WtWave[0] = 0x21; g0.WtNote[0] = 0x00;
            g1.WtWave[0] = 0xE0; g1.WtNote[0] = 0x80;
            g1.WtWave[1] = 0x11; g1.WtNote[1] = 0x18; // +24 semitones
        }
        var f = new NativeFilterSpec();
        var layer0 = ChipForge.Core.SidFont.SidFontLayer.FromNative(in g0, in f, "8580");
        var layer1 = ChipForge.Core.SidFont.SidFontLayer.FromNative(in g1, in f, "8580") with { DetuneCents = 0f, LayerVol = 15 };
        var tier2v = new ChipForge.Core.SidFont.SidFontTier { Kind = "same_chip_2v", Voices = 2, Chips = ["8580"], Layers = [layer0, layer1] };

        PreviewAudioService.ClearSidInstruments();
        try
        {
            var oboe = PreviewAudioService.ImportOrReplaceFromSidFontTier(tier2v, "Oboe HighFold")!;
            var subDef = PreviewAudioService.LastSidInstruments.First(i => i.Id == oboe.DualLayerInstId);

            // Verify high pitch (84) with wtNote +24 folds down cleanly within GT2 frequency table bounds
            var builtNotes = PreviewAudioService.BuildLiveAuditionNotes(
                [(oboe, 0f, (byte)15), (subDef, 0f, (byte)15)],
                pitch: 84, multispeed: 4, gateSec: 0.0f);
            Assert.Equal(2, builtNotes.Length);
            Assert.Equal(84, builtNotes[0].Pitch);
            Assert.True(builtNotes[1].Pitch < 84, $"Expected high pitch 84 + wtNote 24 to fold down, got {builtNotes[1].Pitch}");
            Assert.True(builtNotes[1].Pitch + 24 <= Gt2Constants.MidiNoteOffset + Gt2Constants.MaxFreqTableIndex);

            PreviewAudioService.AuditionSidInstrumentLayers(
                [(oboe, 0f, (byte)15), (subDef, 0f, (byte)15)],
                pitch: 84, is6581: false, multispeed: 4, gateSec: 0.0f);
            PreviewAudioService.ReleaseAuditionNote(84);

            // Clamped keyPitch symmetry for out-of-range pitches (100 -> 96, 20 -> 24)
            var highNotes = PreviewAudioService.BuildLiveAuditionNotes([(oboe, 0f, (byte)15)], pitch: 100, multispeed: 4, gateSec: 0.0f);
            Assert.Single(highNotes);
            Assert.InRange(highNotes[0].Pitch, 12, 108);
            var lowNotes = PreviewAudioService.BuildLiveAuditionNotes([(oboe, 0f, (byte)15)], pitch: 20, multispeed: 4, gateSec: 0.0f);
            Assert.Single(lowNotes);
            Assert.InRange(lowNotes[0].Pitch, 12, 108);

            PreviewAudioService.AuditionSidInstrument(oboe, pitch: 100, is6581: false, multispeed: 4, gateSec: 0.0f);
            PreviewAudioService.ReleaseAuditionNote(100);
            PreviewAudioService.AuditionSidInstrument(oboe, pitch: 20, is6581: false, multispeed: 4, gateSec: 0.0f);
            PreviewAudioService.ReleaseAuditionNote(20);
            PreviewAudioService.ReleaseAudition();
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
        }
    }

    [Fact]
    public void AllocateThreeChannels_NoClassicFallback_DoesNotCrashInSplitOrOpportunisticAndPreservesManualInstruments()
    {
        var manualInst = new InstrumentDef
        {
            Id = 1,
            Name = "Manual Lead",
            Ad = 0x19,
            Sr = 0xA4,
            FirstWave = 0x41,
            GateTimer = 0x02,
        };

        // 5 simultaneous high-dynamics melodic events + 2 percussion events on a single SID (3 channels)
        // triggers droppedMelEvents -> FillOpportunisticVoiceSlots and Stage2Percussion with allowClassicFallback=false.
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, R0 = 0, R1 = 8, Pitch = 72, Vel = 110, Dyn = 0.90, Trk = 1, Prog = 40, Progs = new HashSet<int> { 40 }, ForcedInst = 1 },
            new() { Id = 2, R0 = 0, R1 = 8, Pitch = 64, Vel = 100, Dyn = 0.85, Trk = 2, Prog = 48, Progs = new HashSet<int> { 48 } },
            new() { Id = 3, R0 = 0, R1 = 8, Pitch = 60, Vel = 95, Dyn = 0.80, Trk = 3, Prog = 48, Progs = new HashSet<int> { 48 } },
            new() { Id = 4, R0 = 0, R1 = 8, Pitch = 55, Vel = 90, Dyn = 0.75, Trk = 4, Prog = 48, Progs = new HashSet<int> { 48 } },
            new() { Id = 5, R0 = 0, R1 = 8, Pitch = 48, Vel = 90, Dyn = 0.70, Trk = 5, Prog = 43, Progs = new HashSet<int> { 43 } },
            // Gap at rows 8..16 on channel 1/2 allows opportunistic fill / split-and-resume for a second cluster
            new() { Id = 6, R0 = 10, R1 = 14, Pitch = 67, Vel = 100, Dyn = 0.85, Trk = 2, Prog = 48, Progs = new HashSet<int> { 48 } },
            // Percussion events (must NOT inject Classic GM IDs 23/28/46/47/54/55/64 when allowClassicFallback == false)
            new() { Id = 7, R0 = 0, R1 = 1, Pitch = 38, Vel = 100, Dyn = 0.90, Trk = 9, Prog = GmPrograms.PercSnare, Progs = new HashSet<int> { GmPrograms.PercSnare }, IsDrum = true, RawDrumNote = 38 },
            new() { Id = 8, R0 = 4, R1 = 5, Pitch = 36, Vel = 100, Dyn = 0.90, Trk = 9, Prog = 118, Progs = new HashSet<int> { 118 }, IsDrum = true, RawDrumNote = 36 },
        };

        var res = ChannelAllocator.AllocateThreeChannels(
            events,
            totalRows: 16,
            returnSounding: true,
            autotune: false,
            secPerRow: 0.125,
            sidModel: "8580",
            barRows: 16,
            numSids: 1,
            maxRamBytes: null,
            allowClassicFallback: false,
            preseededInstruments: [manualInst]);

        Assert.Single(res.Instruments);
        Assert.Equal(1, res.Instruments[0].Id);
        Assert.Equal("Manual Lead", res.Instruments[0].Name);

        int missingSentinel = Gt2Constants.MaxInstruments + 1;
        for (int ch = 0; ch < res.ChRows.Length; ch++)
        {
            for (int r = 0; r < res.ChRows[ch].Length; r++)
            {
                byte inst = res.ChRows[ch][r].Inst;
                Assert.True(inst == 0 || inst == 1 || inst == missingSentinel,
                    $"Unexpected Inst {inst} at ch={ch}, r={r} when allowClassicFallback=false (only 0, 1, or missingSentinel={missingSentinel} allowed).");
            }
        }
    }

    [Fact]
    public void PrewarmSidSnapshot_AppliesMidiTempoSlowdownToSnapshotAndTimeline()
    {
        string tmpMidi = Path.Combine(Path.GetTempPath(), $"cf_tempo_slow_{Guid.NewGuid():N}.mid");
        try
        {
            static void WriteVarLen(List<byte> buf, int val)
            {
                var stack = new Stack<byte>();
                stack.Push((byte)(val & 0x7F));
                val >>= 7;
                while (val > 0)
                {
                    stack.Push((byte)((val & 0x7F) | 0x80));
                    val >>= 7;
                }
                while (stack.Count > 0)
                    buf.Add(stack.Pop());
            }

            var midi = new List<byte>();
            midi.AddRange("MThd"u8);
            midi.AddRange([0, 0, 0, 6, 0, 1, 0, 2, 0x01, 0xE0]); // format 1, 2 tracks, div 480

            void AddTrack(List<byte> evBytes)
            {
                midi.AddRange("MTrk"u8);
                int len = evBytes.Count + 4;
                midi.AddRange([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
                midi.AddRange(evBytes);
                midi.AddRange([0x00, 0xFF, 0x2F, 0x00]);
            }

            // Track 0: 132 BPM (454545 us = 0x06EF91) at tick 0, then slowdown to 40 BPM (1500000 us = 0x16E360) at tick 3840
            var t0 = new List<byte>();
            t0.AddRange([0x00, 0xFF, 0x51, 0x03, 0x06, 0xEF, 0x91]);
            WriteVarLen(t0, 3840);
            t0.AddRange([0xFF, 0x51, 0x03, 0x16, 0xE3, 0x60]);
            AddTrack(t0);

            // Track 1: 8 quarter notes (ticks 0..3840 at 132 BPM) + 4 quarter notes (ticks 3840..5760 at 40 BPM)
            var t1 = new List<byte>();
            t1.AddRange([0x00, 0xC0, 40]);
            for (int i = 0; i < 12; i++)
            {
                t1.Add(0x00);
                t1.AddRange([0x90, (byte)(60 + (i % 5)), 100]);
                WriteVarLen(t1, 480);
                t1.AddRange([0x80, (byte)(60 + (i % 5)), 0]);
            }
            AddTrack(t1);
            File.WriteAllBytes(tmpMidi, [.. midi]);

            PreviewAudioService.ClearSidInstruments();
            var opts = new ConversionOptions
            {
                MidiPath = tmpMidi,
                SidModel = SidChipModel.Mos8580,
                NumSids = 1,
                Multispeed = 1,
                Autotune = true,
                AutotuneIterations = 1,
                Accompany = AccompanimentMode.Off,
                Strophes = 1,
            };

            PreviewAudioService.PrewarmSidSnapshot(opts);

            var snap = PreviewAudioService.LastTrackerSnapshot;
            Assert.NotNull(snap);
            Assert.NotNull(snap!.RowTimesSec);
            Assert.True(snap.TotalRows >= 40);

            bool hasTempoCmd = false;
            for (int ch = 0; ch < snap.ChannelRows.Length; ch++)
            {
                for (int r = 0; r < snap.TotalRows; r++)
                {
                    if (snap.ChannelRows[ch][r].Cmd is Gt2Constants.CmdSetTempo or Gt2Constants.CmdFunkTempo)
                    {
                        hasTempoCmd = true;
                        break;
                    }
                }
            }
            Assert.True(hasTempoCmd, "Expected expressive MIDI tempo commands in ChannelRows.");

            double earlyRowDt = snap.TimeForRow(1) - snap.TimeForRow(0);
            int lastRow = snap.TotalRows - 1;
            double lateRowDt = snap.TimeForRow(lastRow) - snap.TimeForRow(lastRow - 1);
            Assert.True(lateRowDt > earlyRowDt * 2.5,
                $"Expected late row duration ({lateRowDt:F4}s) to reflect 40 BPM slowdown vs early row ({earlyRowDt:F4}s).");

            var lastEv = PreviewAudioService.LastPreviewTimeline.OrderBy(e => e.StartSec).LastOrDefault();
            Assert.NotNull(lastEv);
            Assert.True(lastEv!.StartSec > snap.TotalRows * earlyRowDt * 0.8,
                $"Expected final timeline event StartSec ({lastEv.StartSec:F2}s) to reflect cumulative slowdown.");
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
            if (File.Exists(tmpMidi)) File.Delete(tmpMidi);
        }
    }

    [Fact]
    public void InstantBpm_ReflectsBeatLocalTimingChangesFunktempoAndSpeedOverride()
    {
        var tables = new SongTables();
        var rows = new TrackerRow[3][];
        for (int ch = 0; ch < 3; ch++)
            rows[ch] = Enumerable.Range(0, 8).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray();
        rows[0][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 };
        rows[1][4] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 52), Inst = 1 };

        // Beat 0 (rows 0..3): 0.50s total with Funktempo-style alternation (0.10 / 0.15 / 0.10 / 0.15) -> 120 BPM steady
        // Beat 1 (rows 4..7): 0.40s total (0.10 per row) -> 150 BPM
        double[] rowTimes = [0.00, 0.10, 0.25, 0.35, 0.50, 0.60, 0.70, 0.80, 0.90];

        var snap = PreviewTrackerSnapshot.Build(
            rows, 8, 0.125, 8, 4, 8, 1, 4, 4, 1,
            [SidChipModel.Mos8580],
            [new InstrumentDef { Id = 1, Name = "Lead" }],
            tables,
            overridePatternLen: 4,
            rowTimesSec: rowTimes);

        // Funktempo jitter inside beat 0 averages cleanly to 120 BPM on every row in the beat
        for (int r = 0; r < 4; r++)
        {
            Assert.Equal(120.0, snap.InstantBpm(r, 100), 1e-6);
            Assert.Equal(180.0, snap.InstantBpm(r, 150), 1e-6);
        }

        // Beat 1 reflects 0x0F acceleration to 150 BPM
        Assert.Equal(150.0, snap.InstantBpm(4, 100), 1e-6);
        Assert.Equal(75.0, snap.InstantBpm(4, 50), 1e-6);

        // Raw ticks fallback from RowTimesSec @ PAL 1x (50 Hz): 0.125s -> 6 ticks, 0.10s -> 5 ticks
        Assert.Equal(new RawTempoState(6, 0), snap.GetRawTempoAt(1, multispeed: 1, isNtsc: false));
        Assert.Equal(new RawTempoState(5, 0), snap.GetRawTempoAt(5, multispeed: 1, isNtsc: false));

        // Explicit GT2 0x0F + 0x0E Funktempo commands take precedence over beat estimation
        var fkTables = new SongTables();
        fkTables.StL.Add(7);
        fkTables.StR.Add(5);
        var fkRows = new TrackerRow[3][];
        for (int ch = 0; ch < 3; ch++)
            fkRows[ch] = Enumerable.Range(0, 8).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray();
        fkRows[0][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1, Cmd = Gt2Constants.CmdSetTempo, Data = 0x08 };
        fkRows[0][4] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 50), Inst = 1, Cmd = Gt2Constants.CmdFunkTempo, Data = 0x01 };
        var fkSnap = PreviewTrackerSnapshot.Build(
            fkRows, 8, 0.125, 8, 4, 8, 1, 4, 4, 1,
            [SidChipModel.Mos8580],
            [new InstrumentDef { Id = 1, Name = "Lead" }],
            fkTables,
            rowTimesSec: rowTimes);
        Assert.Equal(new RawTempoState(8, 0), fkSnap.GetRawTempoAt(2, multispeed: 1, isNtsc: false));
        Assert.Equal(new RawTempoState(7, 5), fkSnap.GetRawTempoAt(6, multispeed: 1, isNtsc: false));

        // Channel order entries map cleanly to distinct patterns for V1 and V2
        var ordV1Beat0 = snap.FindOrderEntryAtRow(0, 2);
        var ordV2Beat1 = snap.FindOrderEntryAtRow(1, 5);
        Assert.NotNull(ordV1Beat0);
        Assert.NotNull(ordV2Beat1);
        Assert.NotEqual(ordV1Beat0!.PatternId, ordV2Beat1!.PatternId);
    }

    [Fact]
    public unsafe void RunPostImportMixOptimization_AndPrewarmSidSnapshot_HasZeroFilterConflicts_WithCompetingStaticFilters()
    {
        string tmpMidi = Path.Combine(Path.GetTempPath(), $"cf_mixopt_filter_{Guid.NewGuid():N}.mid");
        try
        {
            static void WriteVarLen(List<byte> buf, int val)
            {
                var stack = new Stack<byte>();
                stack.Push((byte)(val & 0x7F));
                val >>= 7;
                while (val > 0)
                {
                    stack.Push((byte)((val & 0x7F) | 0x80));
                    val >>= 7;
                }
                while (stack.Count > 0)
                    buf.Add(stack.Pop());
            }

            var midi = new List<byte>();
            midi.AddRange("MThd"u8);
            midi.AddRange([0, 0, 0, 6, 0, 1, 0, 3, 0x01, 0xE0]); // format 1, 3 tracks, div 480

            void AddTrack(List<byte> evBytes)
            {
                midi.AddRange("MTrk"u8);
                int len = evBytes.Count + 4;
                midi.AddRange([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
                midi.AddRange(evBytes);
                midi.AddRange([0x00, 0xFF, 0x2F, 0x00]);
            }

            // Track 0: tempo 120 BPM
            AddTrack([0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20]);

            // Track 1 (ch 0, prog 40) & Track 2 (ch 1, prog 48): simultaneous notes over 2 bars
            for (int t = 0; t < 2; t++)
            {
                var trk = new List<byte>();
                byte ch = (byte)t;
                byte prog = t == 0 ? (byte)40 : (byte)48;
                byte pitch = t == 0 ? (byte)72 : (byte)60;
                trk.AddRange([0x00, (byte)(0xC0 | ch), prog]);
                for (int i = 0; i < 4; i++)
                {
                    trk.Add(0x00);
                    trk.AddRange([(byte)(0x90 | ch), pitch, 100]);
                    WriteVarLen(trk, 960);
                    trk.AddRange([(byte)(0x80 | ch), pitch, 0]);
                }
                AddTrack(trk);
            }
            File.WriteAllBytes(tmpMidi, [.. midi]);

            static SidFontEntry MakeStaticFilterEntry(int prog, string name, byte mode, byte cut, byte res)
            {
                var g = new NativeSidGenome
                {
                    Ad = 0x09,
                    Sr = 0xC8,
                    GateTimer = Gt2Constants.DefaultGateTimer,
                    FirstWave = Gt2Constants.FirstWaveTestGate,
                    WtLen = 1,
                    WtLoop = -1,
                    PtInit = 0x0500,
                    MaxGateSec = 1.0f,
                    DurRows = -1,
                };
                g.WtWave[0] = 0x41;
                g.WtNote[0] = 0x00;

                var f = new NativeFilterSpec
                {
                    FiltEnabled = 1,
                    FiltMode = mode,
                    FiltCutoff = cut,
                    FiltRes = res,
                    FiltVoiceMask = 0x07,
                    FiltEnvTicks = 0, // static filter -> MaterializeTrellisDecisions sets IsPerNoteFilter=false while FtPtr>0
                };
                NativeFilterSpec dryF = default;
                var tierFilt = new SidFontTier
                {
                    Kind = SidFontTierKinds.Filtered1v,
                    Voices = 1,
                    Chips = ["8580"],
                    NeedsFilter = true,
                    Loss = 0.15f,
                    Layers = [SidFontLayer.FromNative(in g, in f, "8580", 0f, 15)],
                };
                var tierDry = new SidFontTier
                {
                    Kind = SidFontTierKinds.Dry1v,
                    Voices = 1,
                    Chips = ["8580"],
                    NeedsFilter = false,
                    Loss = 0.55f,
                    Layers = [SidFontLayer.FromNative(in g, in dryF, "8580", 0f, 15)],
                };
                return new SidFontEntry
                {
                    Id = $"gm:{prog:D3}",
                    Name = name,
                    Category = SidFontCategories.ForGmProgram(prog),
                    GmProgram = prog,
                    Cells =
                    [
                        new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", LoudnessDb = -14.0f, Tiers = [tierFilt, tierDry] },
                    ],
                };
            }

            var pack = new SidFontFile
            {
                Manifest = new SidFontManifest { Id = "test", Name = "test", PrimaryChip = "8580", Multispeed = 1 },
                Bank = new SidFontBank
                {
                    Entries =
                    [
                        MakeStaticFilterEntry(40, "ViolinLP", Gt2Constants.FilterLp, 0x20, 5),
                        MakeStaticFilterEntry(48, "StringsHP", Gt2Constants.FilterHp, 0x80, 4),
                    ],
                },
            };
            var stack = new SidFontStack([pack]);

            PreviewAudioService.ClearSidInstruments();
            var opts = new ConversionOptions
            {
                MidiPath = tmpMidi,
                SidFontStack = stack,
                SidModel = SidChipModel.Mos8580,
                NumSids = 1,
                Multispeed = 1,
                Autotune = true,
                Accompany = AccompanimentMode.Off,
                Strophes = 1,
            };

            PreviewAudioService.RunPostImportMixOptimization(opts, MixOptimizationEffort.Fast, ct: TestContext.Current.CancellationToken);
            PreviewAudioService.PrewarmSidSnapshot(opts);

            var snap = PreviewAudioService.LastTrackerSnapshot;
            Assert.NotNull(snap);
            Assert.Equal(0, snap!.CountChipFilterConflicts(0));
        }
        finally
        {
            PreviewAudioService.ClearMixOptimizationOverlay();
            PreviewAudioService.ClearSidInstruments();
            if (File.Exists(tmpMidi)) File.Delete(tmpMidi);
        }
    }

    [Fact]
    public void MutableArrangementData_ExpandRepeatTransposeResize_AndRoundTripsSngAndArchive()
    {
        var defUnder = MutableArrangementData.CreateDefault(numChannels: 3, bars: 4, patternLen: 16);
        Assert.Equal(12, defUnder.Patterns.Count);
        Assert.Equal(3, defUnder.ChannelOrders.Count);
        Assert.Equal(4, defUnder.ChannelOrders[0].Slots.Count);

        var defOver = MutableArrangementData.CreateDefault(numChannels: 3, bars: 70, patternLen: 16);
        Assert.Equal(180, defOver.Patterns.Count);
        Assert.Equal(0, defOver.ChannelOrders[0].Slots[^1].PatternId);

        var arr = MutableArrangementData.CreateDefault(numChannels: 3, bars: 2, patternLen: 8);
        arr.SetPatternRow(0, 0, new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 });
        arr.ResizePattern(0, 12);
        Assert.Equal(12, arr.Patterns[0].RowCount);
        Assert.Equal(Gt2Constants.NoteRest, arr.GetPatternRows(0)[11].Note);

        arr.ChannelOrders[0].Slots =
        [
            new MutableOrderSlot { PatternId = 0, RepeatCount = 1, Transpose = 0 },
            new MutableOrderSlot { PatternId = 0, RepeatCount = 2, Transpose = 2 },
        ];
        arr.ChannelOrders[0].LoopOrderIndex = 1;

        var expanded = arr.ExpandToChannelRows(3, out int totalRows);
        Assert.Equal(36, totalRows);
        Assert.Equal((byte)(Gt2Constants.NoteMin + 48), expanded[0][0].Note);
        Assert.Equal((byte)(Gt2Constants.NoteMin + 50), expanded[0][12].Note);
        Assert.Equal((byte)(Gt2Constants.NoteMin + 50), expanded[0][24].Note);

        // Encode -> SNG -> SngReader roundtrip preserves LoopOrderIndex = 1
        byte[] rawOrd0 = PatternOptimizer.EncodeMutableOrderlistBytes(arr.ChannelOrders[0]);
        byte[] rawOrd1 = PatternOptimizer.EncodeMutableOrderlistBytes(arr.ChannelOrders[1]);
        byte[] rawOrd2 = PatternOptimizer.EncodeMutableOrderlistBytes(arr.ChannelOrders[2]);
        Assert.Equal((byte)0xFF, rawOrd0[^2]);
        Assert.Equal((byte)0x01, rawOrd0[^1]);

        var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
        var patsRo = arr.Patterns.Select(p => (IReadOnlyList<TrackerRow>)p.ToTrackerRows()).ToList();
        byte[] sngBytes = DualSid.SerializeSng(
            "Mutable Loop", "Test", "2026",
            [built.Instruments[0]], patsRo, [rawOrd0, rawOrd1, rawOrd2], built.Tables,
            numSids: 1, sidModel: "8580", multispeed: 1);

        var parsed = SngReader.ReadBytes(sngBytes);
        Assert.Equal(1, parsed.ChannelLoopOrderIndices[0]);
        var (decEntries, decLoop) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(parsed.ChannelOrders[0], patsRo);
        Assert.Equal(1, decLoop);
        Assert.Equal(2, decEntries.Count);
        Assert.Equal((0, 0, 12, 1, 0), (decEntries[0].PatternId, decEntries[0].StartRow, decEntries[0].PatternLength, decEntries[0].RepeatCount, decEntries[0].Transpose));
        Assert.Equal((0, 12, 12, 2, 2), (decEntries[1].PatternId, decEntries[1].StartRow, decEntries[1].PatternLength, decEntries[1].RepeatCount, decEntries[1].Transpose));

        // .chipforge archive save/load roundtrip preserves Arrangement and subtune ChannelPatternLens
        string tmpZip = Path.Combine(Path.GetTempPath(), $"cf_mut_arr_{Guid.NewGuid():N}.chipforge");
        try
        {
            var spec = new StandaloneSongSpec { Bpm = 120, Bars = 2, TsNum = 4, TsDen = 4, RowsPerBeat = 4, Arrangement = arr.Clone() };
            var sub = new SubtuneEntry { Name = "00 Main", StandaloneSong = spec.Clone(), ChannelPatternLens = [32, null, 16] };
            var proj = new ChipForgeProjectFile
            {
                Manifest = new ProjectManifest
                {
                    Source = new ProjectSourceSpec { InputKind = "standalone" },
                    Engine = new ProjectEngineSpec { ChannelPatternLens = [16, null, null] },
                },
                Tracker = new ProjectTrackerData { StandaloneSong = spec, Subtunes = [sub] },
            };
            ProjectArchive.Save(tmpZip, proj);
            var loaded = ProjectArchive.Load(tmpZip);
            Assert.NotNull(loaded.Tracker.StandaloneSong?.Arrangement);
            Assert.Equal(1, loaded.Tracker.StandaloneSong!.Arrangement!.ChannelOrders[0].LoopOrderIndex);
            Assert.Equal(12, loaded.Tracker.StandaloneSong.Arrangement.Patterns[0].RowCount);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 48), loaded.Tracker.StandaloneSong.Arrangement.GetPatternRows(0)[0].Note);

            var applied = new ConversionOptions();
            ProjectArchive.ApplyToOptions(loaded, applied);
            Assert.NotNull(applied.ChannelPatternLens);
            Assert.Equal(32, applied.ChannelPatternLens![0]);
            Assert.Null(applied.ChannelPatternLens[1]);
            Assert.Equal(16, applied.ChannelPatternLens[2]);
        }
        finally
        {
            if (File.Exists(tmpZip)) File.Delete(tmpZip);
        }
    }

    [Fact]
    public void PipelineConvert_StandaloneArrangement_PreservesSharedPatternTransposedRepeatAndLoopIndex()
    {
        string tmpSng = Path.Combine(Path.GetTempPath(), $"m2s_mut_pipe_{Guid.NewGuid():N}.sng");
        try
        {
            var pat0 = Enumerable.Range(0, 16).Select(r => r == 0
                ? new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 }
                : TrackerRow.Empty).ToArray();
            var pat1 = Enumerable.Range(0, 8).Select(_ => TrackerRow.Empty).ToArray();

            var arr = new MutableArrangementData
            {
                Patterns =
                [
                    MutablePatternData.FromTrackerRows(pat0),
                    MutablePatternData.FromTrackerRows(pat1),
                ],
                ChannelOrders =
                [
                    new MutableChannelOrderList
                    {
                        LoopOrderIndex = 1,
                        Slots =
                        [
                            new MutableOrderSlot { PatternId = 0, RepeatCount = 1, Transpose = 0 },
                            new MutableOrderSlot { PatternId = 0, RepeatCount = 2, Transpose = 3 },
                        ],
                    },
                    new MutableChannelOrderList
                    {
                        LoopOrderIndex = 0,
                        Slots = [new MutableOrderSlot { PatternId = 1, RepeatCount = 1, Transpose = 0 }],
                    },
                    new MutableChannelOrderList
                    {
                        LoopOrderIndex = 0,
                        Slots = [new MutableOrderSlot { PatternId = 1, RepeatCount = 1, Transpose = 0 }],
                    },
                ],
            };

            var opts = new ConversionOptions
            {
                MidiPath = "",
                SngPath = tmpSng,
                SongTitle = "Mutable Order Test",
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 120,
                    Bars = 3,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    Arrangement = arr,
                },
            };

            var res = new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(res.SngPath));

            var parsed = SngReader.ReadFile(res.SngPath);
            // Slot 0 gets an isolated copy with initial CmdSetTempo so shared Slot 1 does NOT re-fire tempo on repeat.
            Assert.Equal(3, parsed.Patterns.Count);
            Assert.Equal(1, parsed.ChannelLoopOrderIndices[0]);
            Assert.Equal((byte)0xFF, parsed.ChannelOrders[0][^2]);
            Assert.Equal((byte)0x01, parsed.ChannelOrders[0][^1]);

            var patsRo = parsed.Patterns.Select(p => (IReadOnlyList<TrackerRow>)p).ToList();
            var (decCh0, loopCh0) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(parsed.ChannelOrders[0], patsRo);
            Assert.Equal(1, loopCh0);
            Assert.Equal(2, decCh0.Count);
            Assert.Equal((0, 16, 1, 0), (decCh0[0].StartRow, decCh0[0].PatternLength, decCh0[0].RepeatCount, decCh0[0].Transpose));
            Assert.Equal((16, 16, 2, 3), (decCh0[1].StartRow, decCh0[1].PatternLength, decCh0[1].RepeatCount, decCh0[1].Transpose));
            Assert.NotEqual(decCh0[0].PatternId, decCh0[1].PatternId);
            Assert.Equal(Gt2Constants.CmdSetTempo, parsed.ExpandedRows[0][0].Cmd);
            Assert.Equal((byte)0, parsed.ExpandedRows[0][16].Cmd);
            Assert.Equal((byte)0, parsed.ExpandedRows[0][32].Cmd);

            Assert.Equal((byte)(Gt2Constants.NoteMin + 48), parsed.ExpandedRows[0][0].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 51), parsed.ExpandedRows[0][16].Note);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 51), parsed.ExpandedRows[0][32].Note);
        }
        finally
        {
            if (File.Exists(tmpSng)) File.Delete(tmpSng);
            string sid = Path.ChangeExtension(tmpSng, ".sid");
            if (File.Exists(sid)) File.Delete(sid);
        }
    }

    [Fact]
    public void OrderList_LoopByteOffset_AndLoopTransposeReset_RoundTripsCleanly()
    {
        var pat0 = Enumerable.Range(0, 8).Select(_ => TrackerRow.Empty).ToArray();
        var pat1 = Enumerable.Range(0, 8).Select(_ => TrackerRow.Empty).ToArray();
        IReadOnlyList<IReadOnlyList<TrackerRow>> patsRo = [pat0, pat1];

        // Case A: Slot 0 has Transpose=+2 and Repeat=2 (3 bytes: 0xF2, 0xD1, 0x00), so Slot 1 starts at byte offset 3.
        var orderA = new MutableChannelOrderList
        {
            LoopOrderIndex = 1,
            Slots =
            [
                new MutableOrderSlot { PatternId = 0, RepeatCount = 2, Transpose = 2 },
                new MutableOrderSlot { PatternId = 1, RepeatCount = 1, Transpose = 0 },
            ],
        };
        byte[] rawA = PatternOptimizer.EncodeMutableOrderlistBytes(orderA);
        Assert.Equal([0xF2, 0xD1, 0x00, 0xF0, 0x01, 0xFF, 0x03], rawA);

        var (decA, loopA) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(rawA, patsRo);
        Assert.Equal(1, loopA);
        Assert.Equal(2, decA.Count);
        Assert.Equal((0, 0, 8, 2, 2), (decA[0].PatternId, decA[0].StartRow, decA[0].PatternLength, decA[0].RepeatCount, decA[0].Transpose));
        Assert.Equal((1, 16, 8, 1, 0), (decA[1].PatternId, decA[1].StartRow, decA[1].PatternLength, decA[1].RepeatCount, decA[1].Transpose));

        // Full SNG binary round-trip preserves LoopOrderIndex = 1 when Slot 0 has prefix bytes
        var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
        byte[] trivialOrd = [0x00, 0xFF, 0x00];
        byte[] sngBytes = DualSid.SerializeSng(
            "Loop Offset", "Test", "2026",
            [built.Instruments[0]], patsRo, [rawA, trivialOrd, trivialOrd], built.Tables,
            numSids: 1, sidModel: "8580", multispeed: 1);
        var parsed = SngReader.ReadBytes(sngBytes);
        Assert.Equal(1, parsed.ChannelLoopOrderIndices[0]);

        // Case B: Slot 0 has Transpose=0, Slot 1 has Transpose=3, LoopOrderIndex=0 -> must emit 0xF0 at byte 0.
        var orderB = new MutableChannelOrderList
        {
            LoopOrderIndex = 0,
            Slots =
            [
                new MutableOrderSlot { PatternId = 0, RepeatCount = 1, Transpose = 0 },
                new MutableOrderSlot { PatternId = 1, RepeatCount = 1, Transpose = 3 },
            ],
        };
        byte[] rawB = PatternOptimizer.EncodeMutableOrderlistBytes(orderB);
        Assert.Equal([0xF0, 0x00, 0xF3, 0x01, 0xFF, 0x00], rawB);
        var (_, loopB) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(rawB, patsRo);
        Assert.Equal(0, loopB);

        // Case C: Slot 0 (+2), Slot 1 (+2, loop target), Slot 2 (0) -> must emit 0xF2 at Slot 1 (byte 2) and loop to 0x02.
        var orderC = new MutableChannelOrderList
        {
            LoopOrderIndex = 1,
            Slots =
            [
                new MutableOrderSlot { PatternId = 0, RepeatCount = 1, Transpose = 2 },
                new MutableOrderSlot { PatternId = 1, RepeatCount = 1, Transpose = 2 },
                new MutableOrderSlot { PatternId = 1, RepeatCount = 1, Transpose = 0 },
            ],
        };
        byte[] rawC = PatternOptimizer.EncodeMutableOrderlistBytes(orderC);
        Assert.Equal([0xF2, 0x00, 0xF2, 0x01, 0xF0, 0x01, 0xFF, 0x02], rawC);
        var (decC, loopC) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(rawC, patsRo);
        Assert.Equal(1, loopC);
        Assert.Equal(3, decC.Count);

        // Case D: EncodeOrderlistBytes with loopOrderIndex = 1 after a repeated/transposed run uses byte offset.
        byte[] rawOrdItems = PatternOptimizer.EncodeOrderlistBytes(
            [(0, 2), (0, 2), (1, 0)],
            idMap: null,
            loopOrderIndex: 1);
        Assert.Equal([0xF2, 0xD1, 0x00, 0xF0, 0x01, 0xFF, 0x03], rawOrdItems);
        var (_, loopD) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(rawOrdItems, patsRo);
        Assert.Equal(1, loopD);
    }

    [Fact]
    public void BuildFromMutableArrangement_TrackerOverridesOnSharedPatternAndRepeat_DoesNotCorruptOtherOccurrences()
    {
        string tmpSng = Path.Combine(Path.GetTempPath(), $"cf_mut_ov_iso_{Guid.NewGuid():N}.sng");
        try
        {
            var pat0 = Enumerable.Range(0, 16).Select(r => r == 0
                ? new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 }
                : TrackerRow.Empty).ToArray();
            var unusedPat = Enumerable.Range(0, 16).Select(r => r == 0
                ? new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 60), Inst = 5 }
                : TrackerRow.Empty).ToArray();
            var patEmpty = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToArray();

            var arr = new MutableArrangementData
            {
                Patterns =
                [
                    MutablePatternData.FromTrackerRows(pat0),      // 0: shared across ch0 slots & ch1
                    MutablePatternData.FromTrackerRows(unusedPat), // 1: unreferenced (must be pruned)
                    MutablePatternData.FromTrackerRows(patEmpty),  // 2: ch1/ch2 filler
                ],
                ChannelOrders =
                [
                    new MutableChannelOrderList
                    {
                        LoopOrderIndex = 1,
                        Slots =
                        [
                            new MutableOrderSlot { PatternId = 0, RepeatCount = 2, Transpose = 0 },
                            new MutableOrderSlot { PatternId = 0, RepeatCount = 1, Transpose = 2 },
                        ],
                    },
                    new MutableChannelOrderList
                    {
                        LoopOrderIndex = 0,
                        Slots =
                        [
                            new MutableOrderSlot { PatternId = 0, RepeatCount = 1, Transpose = 0 },
                            new MutableOrderSlot { PatternId = 2, RepeatCount = 2, Transpose = 0 },
                        ],
                    },
                    new MutableChannelOrderList
                    {
                        LoopOrderIndex = 0,
                        Slots = [new MutableOrderSlot { PatternId = 2, RepeatCount = 3, Transpose = 0 }],
                    },
                ],
            };

            var opts = new ConversionOptions
            {
                MidiPath = "",
                SngPath = tmpSng,
                SongTitle = "Override Isolation",
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 120,
                    Bars = 3,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    Arrangement = arr,
                },
                TrackerOverrides =
                [
                    new TrackerCellOverride
                    {
                        Channel = 0,
                        Row = 2, // inside repeat 0 of Ch 0 Slot 0
                        Note = (byte)(Gt2Constants.NoteMin + 55),
                        Inst = 1,
                        Cmd = Gt2Constants.CmdSetAd,
                        Data = 0x26,
                    },
                ],
            };

            var res = new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(res.SngPath));

            // Caller's arrangement must remain untouched
            Assert.Equal(3, arr.Patterns.Count);
            Assert.Equal(2, arr.ChannelOrders[0].Slots.Count);
            Assert.Equal(Gt2Constants.NoteRest, arr.GetPatternRows(0)[2].Note);

            var parsed = SngReader.ReadFile(res.SngPath);
            // Ch 0 Slot 0 Repeat 0 (row 2) has the override
            Assert.Equal((byte)(Gt2Constants.NoteMin + 55), parsed.ExpandedRows[0][2].Note);
            Assert.Equal(Gt2Constants.CmdSetAd, parsed.ExpandedRows[0][2].Cmd);
            Assert.Equal((byte)0x26, parsed.ExpandedRows[0][2].Data);

            // Ch 0 Slot 0 Repeat 1 (row 18), Ch 0 Slot 1 (row 34), and Ch 1 Slot 0 (row 2) are NOT corrupted
            Assert.Equal(Gt2Constants.NoteRest, parsed.ExpandedRows[0][18].Note);
            Assert.Equal((byte)0, parsed.ExpandedRows[0][18].Cmd);
            Assert.Equal(Gt2Constants.NoteRest, parsed.ExpandedRows[0][34].Note);
            Assert.Equal((byte)0, parsed.ExpandedRows[0][34].Cmd);
            Assert.Equal(Gt2Constants.NoteRest, parsed.ExpandedRows[1][2].Note);
            Assert.Equal((byte)0, parsed.ExpandedRows[1][2].Cmd);

            // LoopOrderIndex on Ch 0 shifted cleanly past the unrolled Slot 0 to the transposed Slot 1
            Assert.Equal(2, parsed.ChannelLoopOrderIndices[0]);

            // Unreferenced pattern 1 (with Inst=5) was pruned before serialization
            Assert.Single(parsed.Instruments);
        }
        finally
        {
            if (File.Exists(tmpSng)) File.Delete(tmpSng);
            string sid = Path.ChangeExtension(tmpSng, ".sid");
            if (File.Exists(sid)) File.Delete(sid);
        }
    }

    [Fact]
    public void PrewarmSidSnapshot_MutableArrangement_NonManualMode_PreservesArrangementInstruments()
    {
        string tmpMidi = Path.Combine(Path.GetTempPath(), $"cf_mut_prewarm_{Guid.NewGuid():N}.mid");
        try
        {
            var midi = new List<byte>();
            midi.AddRange("MThd"u8);
            midi.AddRange([0, 0, 0, 6, 0, 1, 0, 3, 0x01, 0xE0]); // format 1, 3 tracks, div 480
            // Track 0: tempo 120 BPM
            midi.AddRange("MTrk"u8);
            byte[] t0 = [0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20, 0x00, 0xFF, 0x2F, 0x00];
            midi.AddRange([(byte)(t0.Length >> 24), (byte)(t0.Length >> 16), (byte)(t0.Length >> 8), (byte)t0.Length]);
            midi.AddRange(t0);
            // Track 1: Prog 0, one quarter note -> allocated Inst #1
            midi.AddRange("MTrk"u8);
            byte[] t1 = [0x00, 0xC0, 0x00, 0x00, 0x90, 60, 100, 0x83, 0x60, 0x80, 60, 0x00, 0xFF, 0x2F, 0x00];
            midi.AddRange([(byte)(t1.Length >> 24), (byte)(t1.Length >> 16), (byte)(t1.Length >> 8), (byte)t1.Length]);
            midi.AddRange(t1);
            // Track 2: Prog 24, one quarter note -> allocated Inst #2
            midi.AddRange("MTrk"u8);
            byte[] t2 = [0x00, 0xC1, 24, 0x00, 0x91, 64, 100, 0x83, 0x60, 0x81, 64, 0x00, 0xFF, 0x2F, 0x00];
            midi.AddRange([(byte)(t2.Length >> 24), (byte)(t2.Length >> 16), (byte)(t2.Length >> 8), (byte)t2.Length]);
            midi.AddRange(t2);
            File.WriteAllBytes(tmpMidi, [.. midi]);

            // Arrangement references ONLY Inst #2 (drops #1): non-manual CompactUsedInstruments must keep #2 at Id 2 without dropping or renumbering to 1!
            var arr = MutableArrangementData.CreateDefault(numChannels: 3, bars: 1, patternLen: 16);
            arr.SetPatternRow(0, 0, new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 2 });

            PreviewAudioService.ClearSidInstruments();
            var opts = new ConversionOptions
            {
                MidiPath = tmpMidi,
                SidModel = SidChipModel.Mos8580,
                NumSids = 1,
                Multispeed = 1,
                Autotune = true,
                AutotuneIterations = 1,
                Accompany = AccompanimentMode.Off,
                Strophes = 1,
                MutableArrangement = arr,
            };

            PreviewAudioService.PrewarmSidSnapshot(opts);

            Assert.Contains(PreviewAudioService.LastSidInstruments, i => i.Id == 2);
            Assert.NotNull(PreviewAudioService.LastTrackerSnapshot);
            Assert.Contains(PreviewAudioService.LastTrackerSnapshot!.Instruments, i => i.Id == 2);
            Assert.Equal((byte)2, PreviewAudioService.LastTrackerSnapshot.ChannelRows[0][0].Inst);
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
            if (File.Exists(tmpMidi)) File.Delete(tmpMidi);
        }
    }

    [Fact]
    public void PatternIdsAbove207_WithUnreferencedGap_RemapCleanlyWithoutClampingTo207_AndTruncatedOrderlistComputesExactTailLoopOffset()
    {
        string tmpSng = Path.Combine(Path.GetTempPath(), $"m2s_gt208_{Guid.NewGuid():N}.sng");
        try
        {
            // Build 210 patterns where 0..207 are dummy/unreferenced (except 0 on Ch1/2) and Pattern 209 carries F#5!
            var arr = new MutableArrangementData { Patterns = [], ChannelOrders = [] };
            for (int p = 0; p <= 209; p++)
            {
                var rows = new TrackerRow[8];
                Array.Fill(rows, TrackerRow.Empty);
                if (p == 207)
                    rows[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 12), Inst = 1 }; // trap pattern at 207
                if (p == 209)
                    rows[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 66), Inst = 1 }; // F#5 target pattern at 209!
                arr.Patterns.Add(MutablePatternData.FromTrackerRows(rows));
            }
            arr.ChannelOrders.Add(new MutableChannelOrderList
            {
                LoopOrderIndex = 0,
                Slots =
                [
                    new MutableOrderSlot { PatternId = 0, RepeatCount = 1, Transpose = 0 },
                    new MutableOrderSlot { PatternId = 209, RepeatCount = 1, Transpose = 0 },
                ],
            });
            arr.ChannelOrders.Add(new MutableChannelOrderList { Slots = [new MutableOrderSlot { PatternId = 0 }] });
            arr.ChannelOrders.Add(new MutableChannelOrderList { Slots = [new MutableOrderSlot { PatternId = 0 }] });

            var opts = new ConversionOptions
            {
                SngPath = tmpSng,
                SongTitle = "Remap Above 207",
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 120,
                    Bars = 1,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    Arrangement = arr,
                },
            };

            var res = new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken);
            var parsed = SngReader.ReadFile(res.SngPath);
            // Slot 1 must decode to F#5 (from Pattern 209), NOT NoteMin+12 (which would happen if clamped to 207!)
            Assert.Equal((byte)(Gt2Constants.NoteMin + 66), parsed.ExpandedRows[0][8].Note);

            // Verify truncated MaxOrderBytes encoding derives endTransp & loop byte offset from the emitted prefix, not truncated Slots[^1]
            var longOrd = new MutableChannelOrderList { LoopOrderIndex = 1, Slots = [] };
            for (int i = 0; i < 160; i++)
                longOrd.Slots.Add(new MutableOrderSlot { PatternId = 0, RepeatCount = 2, Transpose = i % 2 == 0 ? 1 : -1 }); // 2 bytes + 1 transp -> overflows 254 bytes
            byte[] encoded = PatternOptimizer.EncodeMutableOrderlistBytes(longOrd);
            Assert.True(encoded.Length <= Gt2Constants.MaxOrderBytes + 2);
            var dummyPat = Enumerable.Range(0, 8).Select(_ => TrackerRow.Empty).ToArray();
            var (decLong, decLoopLong) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(encoded, [dummyPat]);
            Assert.Equal(1, decLoopLong);
            Assert.True(decLong.Count < 160);
            // Emitted tail transpose vs Loop slot transpose (Slot 1 has Transpose = -1) must match cleanly when encoded prefix truncates
            int emittedEndTransp = decLong[^1].Transpose;
            int loopTargetStartByte = encoded[^1];
            Assert.True(loopTargetStartByte < encoded.Length - 2);
            if (emittedEndTransp != decLong[1].Transpose)
            {
                // Must have emitted explicit transpose byte at loop target start byte!
                Assert.Equal((byte)((0xF0 + decLong[1].Transpose) & 0xFF), encoded[loopTargetStartByte]);
            }
        }
        finally
        {
            if (File.Exists(tmpSng)) File.Delete(tmpSng);
            string sid = Path.ChangeExtension(tmpSng, ".sid");
            if (File.Exists(sid)) File.Delete(sid);
        }
    }

    [Fact]
    public void LoadStandaloneSidPreview_BlankSong_RendersSilentBufferForPlaybackAndSeek()
    {
        try
        {
            var opts = new ConversionOptions
            {
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 120.0,
                    Bars = 4,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                },
            };

            var (frames, voices) = PreviewAudioService.LoadSidPreview(opts);
            Assert.Equal(3, voices);
            Assert.True(frames > 0, $"Blank standalone song must render non-zero frames for transport playback, got {frames}");
            Assert.Equal(1, PreviewAudioService.LastSidPreviewChipCount);
            Assert.Empty(PreviewAudioService.LastPreviewTimeline);
            Assert.Equal(frames, PreviewAudioService.GetStatus().TotalFrames);

            Assert.True(PreviewAudioService.Play());
            Assert.True(PreviewAudioService.GetStatus().IsPlaying);

            ulong seekTarget = Math.Min(frames / 2, (ulong)PreviewAudioService.DefaultSampleRate);
            PreviewAudioService.Seek(seekTarget);
            Assert.Equal(seekTarget, PreviewAudioService.GetStatus().CurrentFrame);
        }
        finally
        {
            PreviewAudioService.Stop();
        }
    }

    [Fact]
    public void NtscSngFooter_RoundTripsThroughSerializeAndSngReader_AndStandaloneSidSetsPsidNtscClockBit()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_ntsc_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
            var pat = Enumerable.Range(0, 16)
                .Select(r => r == 0
                    ? new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1, Cmd = Gt2Constants.CmdSetTempo, Data = 6 }
                    : TrackerRow.Empty)
                .ToArray();
            IReadOnlyList<IReadOnlyList<TrackerRow>> patsRo = [pat];
            var orders6 = Enumerable.Range(0, 6).Select(_ => new byte[] { 0x00, 0xFF, 0x00 }).ToList();

            byte[] palSng = DualSid.SerializeSng(
                "PAL Song", "Auth", "2026",
                [built.Instruments[0]], patsRo, orders6, built.Tables,
                numSids: 2, sidModel: "8580", multispeed: 1, isNtsc: false);
            byte[] ntscSng = DualSid.SerializeSng(
                "NTSC Song", "Auth", "2026",
                [built.Instruments[0]], patsRo, orders6, built.Tables,
                numSids: 2, sidModel: "8580", multispeed: 1, isNtsc: true);

            var palParsed = SngReader.ReadBytes(palSng);
            var ntscParsed = SngReader.ReadBytes(ntscSng);

            Assert.False(palParsed.IsNtsc);
            Assert.True(ntscParsed.IsNtsc);
            Assert.Equal(6.0 / GmPrograms.PalFps, palParsed.SecPerRow, 6);
            Assert.Equal(6.0 / GmPrograms.NtscFps, ntscParsed.SecPerRow, 6);
            Assert.True(ntscParsed.SecPerRow < palParsed.SecPerRow);

            // Standalone 1-SID export with VideoStandard.Ntsc sets PSID 0x77 bit 3 (0x08)
            string fakeReloc = CreateFakePsidRelocExecutable(tmpDir, "PSID02" + new string('A', 134));
            string sngPath = Path.Combine(tmpDir, "ntsc_standalone.sng");
            var res = new ConversionPipeline().Convert(new ConversionOptions
            {
                SngPath = sngPath,
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                VideoStandard = VideoStandard.Ntsc,
                Gt2RelocPath = fakeReloc,
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 120.0,
                    Bars = 2,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                },
            }, _ => { }, TestContext.Current.CancellationToken);

            Assert.True(res.RelocSucceeded);
            Assert.NotNull(res.SidPath);
            byte[] sidBytes = File.ReadAllBytes(res.SidPath!);
            Assert.Equal(0x08, sidBytes[Gt2Constants.PsidFlagsLowOffset] & 0x0C);
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SidToPrgExporter_InspectSidForPrg_DetectsWarningsAndRejectsOversizedPayload()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_prg_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string warnSid = Path.Combine(tmpDir, "warn.sid");
            byte[] psidWarn = new byte[0x7C + 16];
            psidWarn[0] = (byte)'P'; psidWarn[1] = (byte)'S'; psidWarn[2] = (byte)'I'; psidWarn[3] = (byte)'D';
            psidWarn[5] = 0x03; // PSID v3
            psidWarn[7] = 0x7C; // dataOffset = 0x7C
            psidWarn[8] = 0x10; psidWarn[9] = 0x00;   // loadAddr = $1000
            psidWarn[10] = 0x10; psidWarn[11] = 0x00; // initAddr = $1000
            psidWarn[12] = 0x10; psidWarn[13] = 0x03; // playAddr = $1003
            psidWarn[Gt2Constants.PsidFlagsLowOffset] = 0x28; // 8580 + NTSC (0x08)
            psidWarn[Gt2Constants.PsidSecondSidAddrOffset] = 0x42; // $D420
            psidWarn[0x7C] = 0x60;
            File.WriteAllBytes(warnSid, psidWarn);

            var warnInfo = SidToPrgExporter.InspectSidForPrg(warnSid, multispeed: 2);
            Assert.True(warnInfo.IsValidPsid);
            Assert.True(warnInfo.IsMultiSid);
            Assert.True(warnInfo.IsMultispeed);
            Assert.True(warnInfo.IsNtsc);
            Assert.False(warnInfo.IsTooLarge);
            Assert.Null(warnInfo.ErrorKey);
            Assert.Contains("PrgWarnMultiSid", warnInfo.WarningKeys);
            Assert.Contains("PrgWarnMultispeed", warnInfo.WarningKeys);
            Assert.Contains("PrgWarnNtsc", warnInfo.WarningKeys);

            string oversizedSid = Path.Combine(tmpDir, "oversized.sid");
            string oversizedPrg = Path.Combine(tmpDir, "oversized.prg");
            byte[] psidBig = new byte[0x7C + 65281]; // 256 pages (> 255)
            psidBig[0] = (byte)'P'; psidBig[1] = (byte)'S'; psidBig[2] = (byte)'I'; psidBig[3] = (byte)'D';
            psidBig[5] = 0x02;
            psidBig[7] = 0x7C;
            psidBig[8] = 0x10; psidBig[9] = 0x00;
            psidBig[10] = 0x10; psidBig[11] = 0x00;
            psidBig[12] = 0x10; psidBig[13] = 0x03;
            File.WriteAllBytes(oversizedSid, psidBig);

            var bigInfo = SidToPrgExporter.InspectSidForPrg(oversizedSid, multispeed: 1);
            Assert.True(bigInfo.IsValidPsid);
            Assert.True(bigInfo.IsTooLarge);
            Assert.Equal(256, bigInfo.Pages);
            Assert.Equal("PrgErrTooLarge", bigInfo.ErrorKey);

            Assert.Throws<InvalidOperationException>(() => SidToPrgExporter.ExportPrgFromSid(oversizedSid, oversizedPrg));
            Assert.False(File.Exists(oversizedPrg));

            var tryRes = SidToPrgExporter.TryExportPrgFromSid(oversizedSid, oversizedPrg, multispeed: 1);
            Assert.False(tryRes.Ok);
            Assert.Equal("PrgErrTooLarge", tryRes.ErrorKey);
            Assert.False(File.Exists(oversizedPrg));

            // PSID v1 (payload starts at 0x76) with non-zero bytes at 0x77 / 0x7A must NOT emit MultiSid or Ntsc warnings
            string v1Sid = Path.Combine(tmpDir, "psid_v1.sid");
            string v1Prg = Path.Combine(tmpDir, "psid_v1.prg");
            byte[] psidV1 = new byte[0x76 + 16];
            psidV1[0] = (byte)'P'; psidV1[1] = (byte)'S'; psidV1[2] = (byte)'I'; psidV1[3] = (byte)'D';
            psidV1[5] = 0x01; // PSID v1
            psidV1[7] = 0x76; // dataOffset = 0x76
            psidV1[8] = 0x10; psidV1[9] = 0x00;
            psidV1[10] = 0x10; psidV1[11] = 0x00;
            psidV1[12] = 0x10; psidV1[13] = 0x03;
            psidV1[0x76] = 0xA9;
            psidV1[0x77] = 0x08; // payload byte 1 (would look like NTSC flag in v2+)
            psidV1[0x7A] = 0x42; // payload byte 4 (would look like SID2 addr in v3+)
            psidV1[0x7B] = 0x60;
            File.WriteAllBytes(v1Sid, psidV1);

            var v1Info = SidToPrgExporter.InspectSidForPrg(v1Sid, multispeed: 1);
            Assert.True(v1Info.IsValidPsid);
            Assert.False(v1Info.IsMultiSid);
            Assert.False(v1Info.IsNtsc);
            Assert.False(v1Info.IsMultispeed);
            Assert.Empty(v1Info.WarningKeys);
            Assert.Null(v1Info.ErrorKey);

            var v1Export = SidToPrgExporter.TryExportPrgFromSid(v1Sid, v1Prg, multispeed: 1);
            Assert.True(v1Export.Ok);
            Assert.Empty(v1Export.WarningKeys);
            Assert.Null(v1Export.ErrorKey);
            Assert.True(File.Exists(v1Prg));

            // Halfspeed (multispeed == 0 -> 0.5x) must emit PrgWarnMultispeed
            var halfSpeedInfo = SidToPrgExporter.InspectSidForPrg(v1Sid, multispeed: 0);
            Assert.True(halfSpeedInfo.IsMultispeed);
            Assert.Contains("PrgWarnMultispeed", halfSpeedInfo.WarningKeys);

            // Target C64 copy bounds overflow ($E000 + $2100 = 33 pages -> copyEnd $10100 > $10000)
            string highCopySid = Path.Combine(tmpDir, "high_copy.sid");
            string highCopyPrg = Path.Combine(tmpDir, "high_copy.prg");
            byte[] psidHigh = new byte[0x7C + 0x2100];
            psidHigh[0] = (byte)'P'; psidHigh[1] = (byte)'S'; psidHigh[2] = (byte)'I'; psidHigh[3] = (byte)'D';
            psidHigh[5] = 0x02;
            psidHigh[7] = 0x7C;
            psidHigh[8] = 0xE0; psidHigh[9] = 0x00;   // loadAddr = $E000
            psidHigh[10] = 0xE0; psidHigh[11] = 0x00;
            psidHigh[12] = 0xE0; psidHigh[13] = 0x03;
            File.WriteAllBytes(highCopySid, psidHigh);

            var highInfo = SidToPrgExporter.InspectSidForPrg(highCopySid, multispeed: 1);
            Assert.True(highInfo.IsValidPsid);
            Assert.True(highInfo.IsTooLarge);
            Assert.Equal("PrgErrLoadAddressOverlap", highInfo.ErrorKey);
            Assert.Throws<InvalidOperationException>(() => SidToPrgExporter.ExportPrgFromSid(highCopySid, highCopyPrg));
            var highTry = SidToPrgExporter.TryExportPrgFromSid(highCopySid, highCopyPrg, multispeed: 1);
            Assert.False(highTry.Ok);
            Assert.Equal("PrgErrLoadAddressOverlap", highTry.ErrorKey);
            Assert.False(File.Exists(highCopyPrg));
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Pipeline_RelocateSngBytes_DualSidExceedingMaxRamBytes_ReturnsRelocFailedWithoutWritingSid()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_dual_ram_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
            var pat = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToArray();
            IReadOnlyList<IReadOnlyList<TrackerRow>> patsRo = [pat];
            var orders6 = Enumerable.Range(0, 6).Select(_ => new byte[] { 0x00, 0xFF, 0x00 }).ToList();
            byte[] sngBytes = DualSid.SerializeSng(
                "Dual RAM Test", "Auth", "2026",
                [built.Instruments[0]], patsRo, orders6, built.Tables,
                numSids: 2, sidModel: "8580", multispeed: 1, isNtsc: false);

            string sngPath = Path.Combine(tmpDir, "dual_ram.sng");
            string sidPath = Path.ChangeExtension(sngPath, ".sid");
            string fakeReloc = CreateFakePsidRelocExecutable(tmpDir, new string('A', 140));

            // 1. Dry-run (commit: false) measures BinSize and returns Ok=true without writing .sid or .sng
            var dryDual = DualSid.RelocateDualSid(
                sngBytes, sngPath, sidPath,
                sidModel: "8580", multispeed: 1, numSids: 2, sid2Addr: DualSid.DefaultSid2Address,
                commit: false, sidModels: ["8580", "8580"], log: _ => { },
                gtUltraRelocExplicit: fakeReloc, isNtsc: false, maxRamBytes: 50);
            Assert.True(dryDual.Ok);
            Assert.Equal(140, dryDual.BinSize);
            Assert.False(File.Exists(sidPath));
            Assert.False(File.Exists(sngPath));

            var dryPipe = ConversionPipeline.RelocateSngBytes(
                sngBytes, sngPath,
                numSids: 2,
                sidModel: "8580",
                chipModels: ["8580", "8580"],
                multispeed: 1,
                sid2Addr: DualSid.DefaultSid2Address,
                maxRamBytes: 50,
                gt2RelocExplicit: null,
                zx02Explicit: null,
                commit: false,
                log: _ => { },
                isNtsc: false,
                gtUltraRelocExplicit: fakeReloc);
            Assert.True(dryPipe.Ok);
            Assert.Equal(140, dryPipe.BinSize);
            Assert.False(File.Exists(sidPath));
            Assert.False(File.Exists(sngPath));

            // 2. commit: true with tight maxRamBytes fails cleanly and leaves neither .sid nor .sng on disk
            var (ok, outSidPath, binSize, _) = ConversionPipeline.RelocateSngBytes(
                sngBytes, sngPath,
                numSids: 2,
                sidModel: "8580",
                chipModels: ["8580", "8580"],
                multispeed: 1,
                sid2Addr: DualSid.DefaultSid2Address,
                maxRamBytes: 50,
                gt2RelocExplicit: null,
                zx02Explicit: null,
                commit: true,
                log: _ => { },
                isNtsc: false,
                gtUltraRelocExplicit: fakeReloc);

            Assert.False(ok);
            Assert.Equal(sidPath, outSidPath);
            Assert.Equal(140, binSize);
            Assert.False(File.Exists(sidPath));
            Assert.False(File.Exists(sngPath));
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Gt2Formatter_FormatsExtendedSubRowFxAndParsesHex()
    {
        Assert.Equal("037", Gt2Formatter.FormatCmd(Gt2Constants.CmdArpeggio, 0x37));
        Assert.Equal("Arp 3/7", Gt2Formatter.FormatCmdShort(Gt2Constants.CmdArpeggio, 0x37));
        Assert.Contains("+3/+7", Gt2Formatter.DescribeCmd(Gt2Constants.CmdArpeggio, 0x37));

        Assert.Equal("G03", Gt2Formatter.FormatCmd(Gt2Constants.CmdNoteDelay, 0x03));
        Assert.Equal("Dly 03", Gt2Formatter.FormatCmdShort(Gt2Constants.CmdNoteDelay, 0x03));
        Assert.Contains("Note Delay", Gt2Formatter.DescribeCmd(Gt2Constants.CmdNoteDelay, 0x03));

        Assert.Equal("S02", Gt2Formatter.FormatCmd(Gt2Constants.CmdNoteCut, 0x02));
        Assert.Equal("NCut 02", Gt2Formatter.FormatCmdShort(Gt2Constants.CmdNoteCut, 0x02));
        Assert.Contains("Note Cut", Gt2Formatter.DescribeCmd(Gt2Constants.CmdNoteCut, 0x02));

        Assert.True(Gt2Formatter.TryParseFxHex("G03", out byte c1, out byte d1));
        Assert.Equal((Gt2Constants.CmdNoteDelay, (byte)0x03), (c1, d1));
        Assert.True(Gt2Formatter.TryParseFxHex("s0a", out byte c2, out byte d2));
        Assert.Equal((Gt2Constants.CmdNoteCut, (byte)0x0A), (c2, d2));
        Assert.True(Gt2Formatter.TryParseFxHex("037", out byte c3, out byte d3));
        Assert.Equal((Gt2Constants.CmdArpeggio, (byte)0x37), (c3, d3));
    }

    [Fact]
    public void Gt2EffectLowering_AndSngExport_Lowers0xyGxxSxxIntoValidGt2CommandsAndTables()
    {
        var insts = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "PulseLead",
                Ad = 0x09,
                Sr = 0xA6,
                FirstWave = 0x41,
                GateTimer = 0x02,
                WtPtr = 0,
            }
        };
        var pat = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1, Cmd = Gt2Constants.CmdArpeggio, Data = 0x37 };
        pat[2] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 52), Inst = 1, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x03 };
        pat[4] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 55), Inst = 1, Cmd = Gt2Constants.CmdNoteCut, Data = 0x02 };
        pat[6] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 60), Inst = 1, Cmd = Gt2Constants.CmdNoteCut, Data = 0x00 };

        var (lowInsts, lowPats, lowTables) = Gt2EffectLowering.LowerForSngExport(insts, [pat], new SongTables());
        Assert.All(lowPats[0], r => Assert.True(r.Cmd <= 0x0F, $"Expected GT2 cmd <= 0x0F, got 0x{r.Cmd:X2}"));

        // Row 0: 037 -> CmdSetWavePtr pointing to 4-byte looping arp block [0x00/0x00, 0x00/0x03, 0x00/0x07, 0xFF/ptr]
        Assert.Equal(Gt2Constants.CmdSetWavePtr, lowPats[0][0].Cmd);
        int arpPtr = lowPats[0][0].Data;
        Assert.True(arpPtr >= 1);
        Assert.Equal((byte)0x00, lowTables.WtL[arpPtr - 1]);
        Assert.Equal((byte)0x00, lowTables.WtR[arpPtr - 1]);
        Assert.Equal((byte)0x03, lowTables.WtR[arpPtr]);
        Assert.Equal((byte)0x07, lowTables.WtR[arpPtr + 1]);
        Assert.Equal((byte)0xFF, lowTables.WtL[arpPtr + 2]);
        Assert.Equal((byte)arpPtr, lowTables.WtR[arpPtr + 2]);
        // Row 1: stop arp block emitted
        Assert.Equal(Gt2Constants.CmdSetWavePtr, lowPats[0][1].Cmd);

        // Row 2: G03 -> cloned instrument with FirstWave=$08 + WTBL delay
        Assert.Equal(Gt2Constants.CmdNone, lowPats[0][2].Cmd);
        Assert.True(lowPats[0][2].Inst > 1);
        var delayIns = lowInsts.Single(i => i.Id == lowPats[0][2].Inst);
        Assert.Equal(Gt2Constants.WaveTest, delayIns.FirstWave);
        Assert.True(delayIns.WtPtr >= 1);

        // Row 4: S02 -> CmdSetWavePtr to gate-off ($40) WTBL
        Assert.Equal(Gt2Constants.CmdSetWavePtr, lowPats[0][4].Cmd);
        int cutPtr = lowPats[0][4].Data;
        Assert.True(cutPtr >= 1);
        Assert.Equal((byte)0x40, lowTables.WtL[cutPtr]);

        // Row 6: S00 -> immediate NoteKeyOff ($BE)
        Assert.Equal(Gt2Constants.NoteKeyOff, lowPats[0][6].Note);
        Assert.Equal(Gt2Constants.CmdNone, lowPats[0][6].Cmd);

        // End-to-end Pipeline.Convert standalone .sng export + SngReader roundtrip
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_p32_sng_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string sngPath = Path.Combine(tmpDir, "p32_fx.sng");
            var arr = MutableArrangementData.CreateDefault(3, 1, 16);
            arr.Patterns[0] = MutablePatternData.FromTrackerRows(pat);
            var opts = new ConversionOptions
            {
                MidiPath = "",
                SngPath = sngPath,
                NumSids = 1,
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 120.0,
                    Bars = 1,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    Arrangement = arr,
                },
            };
            new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(sngPath));
            var parsed = SngReader.ReadFile(sngPath);
            foreach (var p in parsed.Patterns)
            {
                foreach (var r in p)
                {
                    Assert.True(r.Cmd <= 0x0F, $"Exported .sng contains invalid GT2 cmd 0x{r.Cmd:X2}");
                    Assert.False(r.Cmd == 0 && r.Data != 0, "Exported .sng must not retain raw 0xy command");
                }
            }

            // Verify lowered rows survived TablePruner in exported .sng
            var expPat = parsed.ExpandedRows[0];
            Assert.Equal(Gt2Constants.CmdSetWavePtr, expPat[0].Cmd);
            Assert.Equal(Gt2Constants.CmdSetWavePtr, expPat[1].Cmd);
            Assert.Equal(Gt2Constants.CmdNone, expPat[2].Cmd);
            Assert.True(expPat[2].Inst > 1);
            Assert.Equal(Gt2Constants.WaveTest, parsed.Instruments.Single(i => i.Id == expPat[2].Inst).FirstWave);
            Assert.Equal(Gt2Constants.CmdNone, expPat[4].Cmd); // Inst 1 has WtPtr > 0 -> cloned +S2 preserves WTBL & FirstWave
            Assert.True(expPat[4].Inst > 1);
            Assert.Equal(Gt2Constants.FirstWaveTestGate, parsed.Instruments.Single(i => i.Id == expPat[4].Inst).FirstWave);
            Assert.Equal(Gt2Constants.NoteKeyOff, expPat[6].Note);
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Gt2EffectLowering_RoundTrip_HandlesEdgeCasesAndSurvivesTablePruner()
    {
        // Build custom instrument bank covering:
        // 1: PulseDry (FirstWave=0x41, WtPtr=0)
        // 2: LegatoStr (FirstWave=0xFF, GateTimer=0x81, WtPtr=1 -> Saw+Gate 0x21)
        // 3: TestBitWt (FirstWave=0x09, WtPtr=3 -> Noise 0x81 -> Pulse 0x41)
        // 4: ZeroFirstWaveWt (FirstWave=0x00, WtPtr=6 -> Tri 0x11 -> Pulse 0x41)
        var tables = new SongTables();
        // WTBL 1..2 (LegatoStr)
        tables.WtL.Add(0x21); tables.WtR.Add(0x00);
        tables.WtL.Add(0xFF); tables.WtR.Add(0x00);
        // WTBL 3..5 (TestBitWt)
        tables.WtL.Add(0x81); tables.WtR.Add(0x90);
        tables.WtL.Add(0x41); tables.WtR.Add(0x80);
        tables.WtL.Add(0xFF); tables.WtR.Add(0x00);
        // WTBL 6..8 (ZeroFirstWaveWt)
        tables.WtL.Add(0x11); tables.WtR.Add(0x00);
        tables.WtL.Add(0x41); tables.WtR.Add(0x80);
        tables.WtL.Add(0xFF); tables.WtR.Add(0x00);

        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "PulseDry", Ad = 0x09, Sr = 0xA6, FirstWave = 0x41, GateTimer = 0x02, WtPtr = 0 },
            new() { Id = 2, Name = "LegatoStr", Ad = 0x29, Sr = 0xC6, FirstWave = 0xFF, GateTimer = 0x81, WtPtr = 1 },
            new() { Id = 3, Name = "TestBitWt", Ad = 0x0A, Sr = 0x49, FirstWave = 0x09, GateTimer = 0x02, WtPtr = 3 },
            new() { Id = 4, Name = "ZeroFwWt", Ad = 0x1A, Sr = 0xE6, FirstWave = 0x00, GateTimer = 0x02, WtPtr = 6 },
        };

        // Pattern 0 (16 rows):
        //  0: C-4 Inst=2 G03 (Legato FirstWave=0xFF -> must preserve FirstWave=0xFF!)
        //  1: D-4 Inst=0 Cmd=None (H1: must NOT inherit +G3 clone, must restore Inst 2!)
        //  2: E-4 Inst=0 G05 (H1: must clone Inst 2 (+G5), NOT double-clone +G3!)
        //  3: === Inst=0 G02 (M9: delayed KeyOff Data=2 before occupied row 4)
        //  4: +++ Inst=0 G03 (M9: delayed KeyOn with CmdSetWavePtr, Inst uncorrupted)
        //  5: F-4 Inst=1 S01 (H3: S01 must wait 1 tick before $40 cut, NOT cut on tick 0!)
        //  6: G-4 Inst=1 S20 (H3: S20=32 ticks must emit chained 0x0F hold rows)
        //  7: A-4 Inst=3 S04 (H3: WtPtr>0 + FirstWave=0x09 preserved & extended)
        //  8: B-4 Inst=4 G03 (M9: FirstWave=0x00 + WtPtr>0 jumps to origWtPtr without duplicating 0x11)
        //  9: C-5 Inst=1 G20 (M9: G20=32 ticks chained 0x0F wait rows)
        // 10: D-5 Inst=2 037 (M8: WtPtr>0 phase-aligned + finite arp before === on row 11)
        // 11: === Inst=0 Cmd=None
        // 12: E-5 Inst=1 047 (M8: finite arp at pattern end / before FX)
        // 13..14: Empty
        // 15: F-5 Inst=1 025 (M8: pattern end -> finite self-terminating arp, no leak!)
        var pat0 = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat0[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 2, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x03 };
        pat0[1] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 50), Inst = 0, Cmd = Gt2Constants.CmdNone, Data = 0x00 };
        pat0[2] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 52), Inst = 0, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x05 };
        pat0[3] = new TrackerRow { Note = Gt2Constants.NoteKeyOff, Inst = 0, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x02 };
        pat0[4] = new TrackerRow { Note = Gt2Constants.NoteKeyOn, Inst = 0, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x03 };
        pat0[5] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 53), Inst = 1, Cmd = Gt2Constants.CmdNoteCut, Data = 0x01 };
        pat0[6] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 55), Inst = 1, Cmd = Gt2Constants.CmdNoteCut, Data = 0x20 };
        pat0[7] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 57), Inst = 3, Cmd = Gt2Constants.CmdNoteCut, Data = 0x04 };
        pat0[8] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 59), Inst = 4, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x03 };
        pat0[9] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 60), Inst = 1, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x20 };
        pat0[10] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 62), Inst = 2, Cmd = Gt2Constants.CmdArpeggio, Data = 0x37 };
        pat0[11] = new TrackerRow { Note = Gt2Constants.NoteKeyOff, Inst = 0, Cmd = Gt2Constants.CmdNone, Data = 0x00 };
        pat0[12] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 64), Inst = 1, Cmd = Gt2Constants.CmdArpeggio, Data = 0x47 };
        pat0[13] = new TrackerRow { Note = Gt2Constants.NoteRest, Inst = 0, Cmd = Gt2Constants.CmdSetWave, Data = 0x21 };
        pat0[15] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 65), Inst = 1, Cmd = Gt2Constants.CmdArpeggio, Data = 0x25 };

        // Direct lowering checks
        var (lowInsts, lowPats, lowTables) = Gt2EffectLowering.LowerForSngExport(insts, [pat0], tables);
        Assert.Equal((byte)2, lowPats[0][1].Inst); // H1: restored to Inst 2, not +G3!
        Assert.NotEqual(lowPats[0][0].Inst, lowPats[0][2].Inst);
        var legatoClone = lowInsts.Single(i => i.Id == lowPats[0][0].Inst);
        Assert.Equal((byte)0xFF, legatoClone.FirstWave);
        var g20Clone = lowInsts.Single(i => i.Id == lowPats[0][9].Inst);
        Assert.Equal((byte)0x0F, lowTables.WtL[g20Clone.WtPtr - 1]); // 31 wait calls = 0x0F (16) + 0x0E (15)
        Assert.Equal((byte)0x0E, lowTables.WtL[g20Clone.WtPtr]);

        // ZeroFirstWaveWt (row 8): WTBL wait row followed by FF -> origWtPtr (6), no duplicate 0x11
        var zeroFwClone = lowInsts.Single(i => i.Id == lowPats[0][8].Inst);
        Assert.Equal((byte)0x01, lowTables.WtL[zeroFwClone.WtPtr - 1]);
        Assert.Equal((byte)0xFF, lowTables.WtL[zeroFwClone.WtPtr]);
        Assert.Equal((byte)6, lowTables.WtR[zeroFwClone.WtPtr]);

        // S01 (row 5): must hold 1 tick (0x00, 0x80) before 0x40 cut!
        Assert.Equal(Gt2Constants.CmdSetWavePtr, lowPats[0][5].Cmd);
        int s01Ptr = lowPats[0][5].Data;
        Assert.Equal((byte)0x00, lowTables.WtL[s01Ptr - 1]);
        Assert.Equal((byte)0x40, lowTables.WtL[s01Ptr]);

        // S20 (row 6): chained 0x0F hold rows (32 ticks = 0x0F + 0x0F) before 0x40 cut
        int s20Ptr = lowPats[0][6].Data;
        Assert.Equal((byte)0x0F, lowTables.WtL[s20Ptr - 1]);
        Assert.Equal((byte)0x0F, lowTables.WtL[s20Ptr]);
        Assert.Equal((byte)0x40, lowTables.WtL[s20Ptr + 1]);

        // TestBitWt S04 (row 7): preserves FirstWave=0x09 and extends original WTBL (0x81, 0x41)
        var testCutClone = lowInsts.Single(i => i.Id == lowPats[0][7].Inst);
        Assert.Equal((byte)0x09, testCutClone.FirstWave);
        Assert.Equal((byte)0x81, lowTables.WtL[testCutClone.WtPtr - 1]);
        Assert.Equal((byte)0x41, lowTables.WtL[testCutClone.WtPtr]);
        Assert.Equal((byte)0x40, lowTables.WtL[testCutClone.WtPtr + 2]);

        // Delayed KeyOff (row 3) & delayed KeyOn (row 4)
        Assert.Equal(Gt2Constants.NoteRest, lowPats[0][3].Note);
        Assert.Equal(Gt2Constants.CmdSetWavePtr, lowPats[0][3].Cmd);
        Assert.Equal(Gt2Constants.NoteKeyOn, lowPats[0][4].Note);
        Assert.Equal(Gt2Constants.CmdSetWavePtr, lowPats[0][4].Cmd);
        Assert.Equal(0, lowPats[0][4].Inst);

        // Finite arp before === (row 10) and at pattern end (row 15) must terminate with (0x00, 0x00), (0xFF, 0x00)
        int endArpPtr = lowPats[0][15].Data;
        Assert.True(endArpPtr >= 1);
        Assert.Equal((byte)0x00, lowTables.WtL[endArpPtr - 1]);
        Assert.Equal((byte)0x00, lowTables.WtR[endArpPtr - 1]);
        int termIdx = endArpPtr - 1;
        while (termIdx < lowTables.WtL.Count && lowTables.WtL[termIdx] != Gt2Constants.TableEndJump)
            termIdx++;
        Assert.True(termIdx < lowTables.WtL.Count);
        Assert.Equal((byte)0x00, lowTables.WtR[termIdx]);
        Assert.Equal((byte)0x00, lowTables.WtR[termIdx - 1]);

        // Full Pipeline.Convert -> TablePruner -> Gt2EffectLowering -> SngReader.ReadFile roundtrip
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_fx_rt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string seedSngPath = Path.Combine(tmpDir, "seed.sng");
            string outSngPath = Path.Combine(tmpDir, "exported.sng");
            var emptyPat = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
            byte[] seedSng = DualSid.SerializeSng(
                "Seed", "Auth", "2026",
                insts,
                [(IReadOnlyList<TrackerRow>)pat0, (IReadOnlyList<TrackerRow>)emptyPat],
                [[0x00, 0xFF, 0x00], [0x01, 0xFF, 0x00], [0x01, 0xFF, 0x00]],
                tables);
            File.WriteAllBytes(seedSngPath, seedSng);

            var arr = MutableArrangementData.CreateDefault(3, 1, 16);
            arr.Patterns[0] = MutablePatternData.FromTrackerRows(pat0);

            var opts = new ConversionOptions
            {
                SngPath = outSngPath,
                NumSids = 1,
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 120.0,
                    Bars = 1,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    ImportedSngPath = seedSngPath,
                    Arrangement = arr,
                },
            };
            new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(outSngPath));

            var parsed = SngReader.ReadFile(outSngPath);
            var exp = parsed.ExpandedRows[0];
            Assert.All(exp, r =>
            {
                Assert.True(r.Cmd <= 0x0F, $"Unexpected extended cmd 0x{r.Cmd:X2}");
                Assert.False(r.Cmd == 0 && r.Data != 0, "Raw 0xy survived export");
            });

            // H2 + M9: LegatoStr (+G3) kept FirstWave=0xFF after TablePruner!
            var expLegatoG3 = parsed.Instruments.Single(i => i.Id == exp[0].Inst);
            Assert.Equal((byte)0xFF, expLegatoG3.FirstWave);
            // H1: Row 1 (Inst==0 in source) was restored to non-delayed Inst 2, NOT +G3!
            Assert.Equal(2, exp[1].Inst);
            // M9: G20 wait-chain (0x0F, 0x0E) survived TablePruner into .sng
            var expG20 = parsed.Instruments.Single(i => i.Id == exp[9].Inst);
            Assert.Equal((byte)0x0F, parsed.Tables.WtL[expG20.WtPtr - 1]);
            Assert.Equal((byte)0x0E, parsed.Tables.WtL[expG20.WtPtr]);
            // M9: +++ G03 retained NoteKeyOn + CmdSetWavePtr
            Assert.Equal(Gt2Constants.NoteKeyOn, exp[4].Note);
            Assert.Equal(Gt2Constants.CmdSetWavePtr, exp[4].Cmd);
            // H3: S01 non-silent hold row (0x00) before 0x40 cut survived TablePruner
            Assert.Equal(Gt2Constants.CmdSetWavePtr, exp[5].Cmd);
            int expS01 = exp[5].Data;
            Assert.Equal((byte)0x00, parsed.Tables.WtL[expS01 - 1]);
            Assert.Equal((byte)0x40, parsed.Tables.WtL[expS01]);
            // H3: S04 on TestBitWt preserved FirstWave=0x09 after TablePruner
            var expTestCut = parsed.Instruments.Single(i => i.Id == exp[7].Inst);
            Assert.Equal((byte)0x09, expTestCut.FirstWave);
            // M8: finite arp at row 15 terminates with (0x00, 0x00) + (0xFF, 0x00)
            Assert.Equal(Gt2Constants.CmdSetWavePtr, exp[15].Cmd);
            int expArpEnd = exp[15].Data;
            int pIdx = expArpEnd - 1;
            while (pIdx < parsed.Tables.WtL.Count && parsed.Tables.WtL[pIdx] != Gt2Constants.TableEndJump)
                pIdx++;
            Assert.True(pIdx < parsed.Tables.WtL.Count);
            Assert.Equal((byte)0x00, parsed.Tables.WtR[pIdx]);
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DualSid_RelocateDualSid_WritesSngWhenRelocatorFailsAndCommitTrue()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_dualfail_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
            var pat = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToArray();
            var orders6 = Enumerable.Range(0, 6).Select(_ => new byte[] { 0x00, 0xFF, 0x00 }).ToList();
            byte[] sngBytes = DualSid.SerializeSng(
                "Fail Test", "Auth", "2026",
                [built.Instruments[0]], [pat], orders6, built.Tables,
                numSids: 2, sidModel: "8580", multispeed: 1, isNtsc: false);

            string sngPath = Path.Combine(tmpDir, "fail_reloc.sng");
            string sidPath = Path.ChangeExtension(sngPath, ".sid");
            string failingReloc = CreateFakePsidRelocExecutable(tmpDir, Array.Empty<byte>(), exitCode: 1);

            var (ok, _, _, _) = DualSid.RelocateDualSid(
                sngBytes, sngPath, sidPath,
                sidModel: "8580", multispeed: 1, numSids: 2, sid2Addr: DualSid.DefaultSid2Address,
                commit: true, sidModels: ["8580", "8580"], log: _ => { },
                gtUltraRelocExplicit: failingReloc, isNtsc: false, maxRamBytes: null);

            Assert.False(ok);
            Assert.True(File.Exists(sngPath));
            Assert.Equal(sngBytes, File.ReadAllBytes(sngPath));
            Assert.False(File.Exists(sidPath));
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TripleSid_MultiSubtune_ReservesPatternSlot207WhenNoEmptyPatternExists()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_3sid_207_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 2 subtunes x 104 unique non-empty patterns = 208 non-empty patterns -> must throw reserving slot 207 for 3-SID dummy channel!
            static MutableArrangementData BuildDistinctSubtune(int subTag)
            {
                var arr = new MutableArrangementData();
                for (int i = 0; i < 104; i++)
                {
                    var rows = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToArray();
                    rows[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + (i % 64)), Inst = 1 };
                    rows[1 + subTag] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 10 + (i / 64)), Inst = 1 };
                    arr.Patterns.Add(MutablePatternData.FromTrackerRows(rows));
                }
                for (int ch = 0; ch < 9; ch++)
                {
                    var ord = new MutableChannelOrderList();
                    for (int i = 0; i < 104; i++)
                        ord.Slots.Add(new MutableOrderSlot { PatternId = i });
                    arr.ChannelOrders.Add(ord);
                }
                return arr;
            }

            var sub1Arr = BuildDistinctSubtune(0);
            var sub2Arr = BuildDistinctSubtune(1);

            var opts = new ConversionOptions
            {
                SngPath = Path.Combine(tmpDir, "triple_208.sng"),
                NumSids = 3,
                StandaloneSong = new StandaloneSongSpec { Bpm = 120.0, Bars = 1, TsNum = 4, TsDen = 4, RowsPerBeat = 4 },
                Subtunes =
                [
                    new SubtuneEntry { Name = "Sub1", StandaloneSong = new StandaloneSongSpec { Bpm = 120.0, Bars = 1, TsNum = 4, TsDen = 4, RowsPerBeat = 4, Arrangement = sub1Arr } },
                    new SubtuneEntry { Name = "Sub2", StandaloneSong = new StandaloneSongSpec { Bpm = 120.0, Bars = 1, TsNum = 4, TsDen = 4, RowsPerBeat = 4, Arrangement = sub2Arr } },
                ],
            };

            var ex = Assert.Throws<InvalidOperationException>(
                () => new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken));
            Assert.Contains("207", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ConvertMidiMultiSubtune_ExportsIdenticalSngWhetherSubtune0OrSubtune1IsActive()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_midi_multisub_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        PreviewAudioService.ClearSidInstruments();
        try
        {
            string midiPath = Path.Combine(tmpDir, "source_theme.mid");
            File.WriteAllBytes(midiPath, BuildSmfType0CMajorTestMidi());

            byte sub0OverrideNote = (byte)(Gt2Constants.NoteMin + 60); // C-5 override on MIDI Subtune 0
            byte sub1Note = (byte)(Gt2Constants.NoteMin + 43);         // G-3 in Standalone Subtune 1

            var sub1Arr = MutableArrangementData.CreateDefault(3, bars: 1, patternLen: 16);
            sub1Arr.SetPatternRow(0, 0, new TrackerRow { Note = sub1Note, Inst = 1 });

            var sub0 = new SubtuneEntry
            {
                Name = "00 Main",
                StandaloneSong = null,
                TrackerOverrides = [new TrackerCellOverride { Channel = 2, Row = 0, Note = sub0OverrideNote, Inst = 1 }],
            };
            var sub1 = new SubtuneEntry
            {
                Name = "01 Bonus",
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 135.0,
                    Bars = 1,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    Arrangement = sub1Arr,
                },
            };

            string sngFrom0 = Path.Combine(tmpDir, "from_sub0.sng");
            string sngFrom1 = Path.Combine(tmpDir, "from_sub1.sng");
            string fakeReloc = Path.Combine(tmpDir, "missing_gt2reloc.exe");

            var optsSub0 = new ConversionOptions
            {
                MidiPath = midiPath,
                SngPath = sngFrom0,
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                Multispeed = 1,
                Gt2RelocPath = fakeReloc,
                StandaloneSong = null,
                MutableArrangement = null,
                TrackerOverrides = sub0.TrackerOverrides.Select(o => o.Clone()).ToList(),
                Subtunes = [sub0.Clone(), sub1.Clone()],
                CustomInstruments = null,
            };

            var optsSub1 = new ConversionOptions
            {
                MidiPath = midiPath,
                SngPath = sngFrom1,
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                Multispeed = 1,
                Gt2RelocPath = fakeReloc,
                StandaloneSong = sub1.StandaloneSong.Clone(),
                MutableArrangement = null,
                TrackerOverrides = null,
                Subtunes = [sub0.Clone(), sub1.Clone()],
                CustomInstruments = PreviewAudioService.ExportProjectInstruments(),
            };

            var res0 = new ConversionPipeline().Convert(optsSub0, _ => { }, TestContext.Current.CancellationToken);
            var res1 = new ConversionPipeline().Convert(optsSub1, _ => { }, TestContext.Current.CancellationToken);

            Assert.True(File.Exists(res0.SngPath));
            Assert.True(File.Exists(res1.SngPath));

            byte[] bytes0 = File.ReadAllBytes(res0.SngPath);
            byte[] bytes1 = File.ReadAllBytes(res1.SngPath);
            Assert.Equal(bytes0, bytes1);

            var parsed0 = SngReader.ReadFile(res0.SngPath, multispeedOverride: 1, subtuneIndex: 0);
            var parsed1 = SngReader.ReadFile(res0.SngPath, multispeedOverride: 1, subtuneIndex: 1);
            Assert.Equal(2, parsed0.SubtuneCount);
            Assert.Equal(sub0OverrideNote, parsed0.ExpandedRows[2][0].Note);
            Assert.NotEqual(sub1Note, parsed0.ExpandedRows[0][0].Note);
            Assert.Equal(sub1Note, parsed1.ExpandedRows[0][0].Note);
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MidiSubtune0_MutableArrangement_RoundTripsInArchiveAndExportsIdenticallyFromSubtune0Or1()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_midi_mutarr_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        PreviewAudioService.ClearSidInstruments();
        try
        {
            string midiPath = Path.Combine(tmpDir, "mut_source.mid");
            File.WriteAllBytes(midiPath, BuildSmfType0CMajorTestMidi());

            byte sub0MutNote = (byte)(Gt2Constants.NoteMin + 52); // E-4 in Subtune 0's materialized MutableArrangement
            byte sub1Note = (byte)(Gt2Constants.NoteMin + 45);    // A-3 in Subtune 1

            var sub0MutArr = MutableArrangementData.CreateDefault(3, bars: 1, patternLen: 16);
            sub0MutArr.SetPatternRow(0, 0, new TrackerRow { Note = sub0MutNote, Inst = 1 });

            var sub1Arr = MutableArrangementData.CreateDefault(3, bars: 1, patternLen: 16);
            sub1Arr.SetPatternRow(0, 0, new TrackerRow { Note = sub1Note, Inst = 1 });

            var sub0 = new SubtuneEntry
            {
                Name = "00 Main",
                StandaloneSong = null,
                MutableArrangement = sub0MutArr,
            };
            var sub1 = new SubtuneEntry
            {
                Name = "01 Alt",
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 128.0,
                    Bars = 1,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    Arrangement = sub1Arr,
                },
            };

            string projPath = Path.Combine(tmpDir, "midi_multi.chipforge");
            var proj = new ChipForgeProjectFile
            {
                Manifest = new ProjectManifest
                {
                    ActiveSubtuneIndex = 1,
                    Source = new ProjectSourceSpec { InputKind = "midi", MidiPath = midiPath },
                    Hardware = new ProjectHardwareSpec { NumSids = 1, Multispeed = 1 },
                },
                Tracker = new ProjectTrackerData
                {
                    Subtunes = [sub0.Clone(), sub1.Clone()],
                    StandaloneSong = sub1.StandaloneSong.Clone(),
                    MutableArrangement = null,
                },
            };
            ProjectArchive.Save(projPath, proj);

            var loaded = ProjectArchive.Load(projPath);
            Assert.Equal(2, loaded.Tracker.Subtunes.Count);
            Assert.NotNull(loaded.Tracker.Subtunes[0].MutableArrangement);
            Assert.Equal(sub0MutNote, loaded.Tracker.Subtunes[0].MutableArrangement!.Patterns[0].ToTrackerRows()[0].Note);

            string fakeReloc = Path.Combine(tmpDir, "missing_gt2reloc.exe");

            var optsFrom1 = new ConversionOptions { MidiPath = midiPath, SngPath = Path.Combine(tmpDir, "out_from1.sng"), Gt2RelocPath = fakeReloc };
            ProjectArchive.ApplyToOptions(loaded, optsFrom1, tmpDir);

            var loadedAsSub0 = loaded with
            {
                Manifest = loaded.Manifest with { ActiveSubtuneIndex = 0 },
                Tracker = loaded.Tracker with
                {
                    StandaloneSong = null,
                    MutableArrangement = loaded.Tracker.Subtunes[0].MutableArrangement?.Clone(),
                },
            };
            var optsFrom0 = new ConversionOptions { MidiPath = midiPath, SngPath = Path.Combine(tmpDir, "out_from0.sng"), Gt2RelocPath = fakeReloc };
            ProjectArchive.ApplyToOptions(loadedAsSub0, optsFrom0, tmpDir);

            var res0 = new ConversionPipeline().Convert(optsFrom0, _ => { }, TestContext.Current.CancellationToken);
            var res1 = new ConversionPipeline().Convert(optsFrom1, _ => { }, TestContext.Current.CancellationToken);

            Assert.Equal(File.ReadAllBytes(res0.SngPath), File.ReadAllBytes(res1.SngPath));

            var parsed0 = SngReader.ReadFile(res0.SngPath, multispeedOverride: 1, subtuneIndex: 0);
            var parsed1 = SngReader.ReadFile(res0.SngPath, multispeedOverride: 1, subtuneIndex: 1);
            Assert.Equal(2, parsed0.SubtuneCount);
            Assert.Equal(sub0MutNote, parsed0.ExpandedRows[0][0].Note);
            Assert.Equal(sub1Note, parsed1.ExpandedRows[0][0].Note);
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static byte[] BuildSmfType0CMajorTestMidi()
    {
        var track = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08,
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xC0, 0x00,
        };
        byte[] notes = [60, 64, 67, 72];
        foreach (byte note in notes)
        {
            track.AddRange([0x00, 0x90, note, 0x64]);
            track.AddRange([0x83, 0x60, 0x80, note, 0x40]);
        }
        track.AddRange([0x00, 0xFF, 0x2F, 0x00]);

        var midi = new List<byte>();
        midi.AddRange(System.Text.Encoding.ASCII.GetBytes("MThd"));
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x01, 0x01, 0xE0]);
        midi.AddRange(System.Text.Encoding.ASCII.GetBytes("MTrk"));
        int len = track.Count;
        midi.Add((byte)((len >> 24) & 0xFF));
        midi.Add((byte)((len >> 16) & 0xFF));
        midi.Add((byte)((len >> 8) & 0xFF));
        midi.Add((byte)(len & 0xFF));
        midi.AddRange(track);
        return midi.ToArray();
    }

    [Fact]
    public void Gt2EffectLowering_ContinuousTempoAcrossPatterns_FiniteArpCoversFullTempo()
    {
        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Pulse", Ad = 0x09, Sr = 0xA6, FirstWave = 0x41, GateTimer = 0x02, WtPtr = 0 },
        };

        // Ch0: Pat0 (F0C = 12 ticks) -> Pat1 (last row 037 finite arp)
        // Ch1: Pat2 (empty) -> Pat3 (last row 047 finite arp, inherits global F0C across patterns & voices!)
        var pat0 = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat0[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1, Cmd = Gt2Constants.CmdSetTempo, Data = 0x0C };
        var pat1 = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat1[15] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 52), Inst = 1, Cmd = Gt2Constants.CmdArpeggio, Data = 0x37 };
        var pat2 = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        var pat3 = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat3[15] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 55), Inst = 1, Cmd = Gt2Constants.CmdArpeggio, Data = 0x47 };

        byte[][] chOrders =
        [
            [0x00, 0x01, 0xFF, 0x00],
            [0x02, 0x03, 0xFF, 0x00],
            [0x02, 0x02, 0xFF, 0x00],
        ];

        var (_, lowPats, lowTables) = Gt2EffectLowering.LowerForSngExport(
            insts, [pat0, pat1, pat2, pat3], new SongTables(), [chOrders]);

        static int CountArpTicksBeforeStop(SongTables tbl, int ptr1Based)
        {
            int count = 0;
            for (int i = ptr1Based - 1; i < tbl.WtL.Count; i++)
            {
                if (tbl.WtL[i] == Gt2Constants.TableEndJump)
                    break;
                count++;
            }
            // Finite arp emits `ticks` rows + 1 reset row (0x00, 0x00) before 0xFF/0x00
            return count - 1;
        }

        Assert.Equal(Gt2Constants.CmdSetWavePtr, lowPats[1][15].Cmd);
        Assert.Equal(12, CountArpTicksBeforeStop(lowTables, lowPats[1][15].Data));

        Assert.Equal(Gt2Constants.CmdSetWavePtr, lowPats[3][15].Cmd);
        Assert.Equal(12, CountArpTicksBeforeStop(lowTables, lowPats[3][15].Data));

        // Sequential lowering without orderlists must also carry F0C across patterns
        var (_, seqPats, seqTables) = Gt2EffectLowering.LowerForSngExport(insts, [pat0, pat1], new SongTables());
        Assert.Equal(Gt2Constants.CmdSetWavePtr, seqPats[1][15].Cmd);
        Assert.Equal(12, CountArpTicksBeforeStop(seqTables, seqPats[1][15].Data));
    }

    [Fact]
    public void Gt2EffectLowering_PreservesLogicalInstAcrossPatternBoundaryAfterDelayOrCutClone()
    {
        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Lead1", Ad = 0x09, Sr = 0xA6, FirstWave = 0x41, GateTimer = 0x02, WtPtr = 0 },
            new() { Id = 2, Name = "Bass2", Ad = 0x18, Sr = 0x94, FirstWave = 0x21, GateTimer = 0x02, WtPtr = 0 },
        };

        // Pat0 (Ch0): ends with Inst=2 + G03 (cloned to +G3)
        var pat0 = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat0[15] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 36), Inst = 2, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x03 };

        // Pat1 (shared on Ch0 after Pat0, and on Ch1 after Pat2 which leaves Inst=1 active!)
        var pat1 = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat1[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 0, Cmd = Gt2Constants.CmdNone, Data = 0x00 };

        // Pat2 (Ch1): sets Inst=1 without clone
        var pat2 = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat2[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 60), Inst = 1, Cmd = Gt2Constants.CmdNone, Data = 0x00 };

        var chOrders = new List<byte[]>
        {
            new byte[] { 0x00, 0x01, 0xFF, 0x00 },
            new byte[] { 0x02, 0x01, 0xFF, 0x00 },
            new byte[] { 0x02, 0x02, 0xFF, 0x00 },
        };

        var (lowInsts, lowPats, _) = Gt2EffectLowering.LowerForSngExport(
            insts, [pat0, pat1, pat2], new SongTables(), [chOrders]);

        // Pat0 row 15 got cloned (+G3)
        Assert.True(lowPats[0][15].Inst > 2);
        Assert.Contains(lowInsts, i => i.Id == lowPats[0][15].Inst && i.Name.Contains("+G3"));

        // Ch0 slot 1 must restore logical Inst=2 (not inherit +G3 and not overwrite Ch1's Inst=1!)
        var ch0Entries = PreviewTrackerSnapshot.DecodeOrderList(chOrders[0], lowPats);
        var ch1Entries = PreviewTrackerSnapshot.DecodeOrderList(chOrders[1], lowPats);
        Assert.Equal((byte)2, lowPats[ch0Entries[1].PatternId][0].Inst);
        Assert.Equal((byte)0, lowPats[ch1Entries[1].PatternId][0].Inst);
    }

    [Fact]
    public void TablePruner_PreservesFunkTempoF00F01AndExySpeedTableEntries()
    {
        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Pulse", Ad = 0x09, Sr = 0xA6, FirstWave = 0x41, GateTimer = 0x02, WtPtr = 0 },
        };
        var tables = new SongTables();
        // STBL[1] = (0x08, 0x04) used by F00/F01; STBL[2] = (0x06, 0x05) unused; STBL[3] = (0x09, 0x03) used by E03
        tables.StL.AddRange([0x08, 0x06, 0x09]);
        tables.StR.AddRange([0x04, 0x05, 0x03]);

        var pat = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1, Cmd = Gt2Constants.CmdSetTempo, Data = 0x00 };
        pat[4] = new TrackerRow { Note = Gt2Constants.NoteRest, Inst = 0, Cmd = Gt2Constants.CmdFunkTempo, Data = 0x03 };

        var (_, pPats, pTables) = TablePruner.PruneUnusedInstrumentsAndTables(insts, [pat], tables);

        Assert.Equal(2, pTables.StL.Count);
        Assert.Equal((byte)0x08, pTables.StL[0]);
        Assert.Equal((byte)0x04, pTables.StR[0]);
        Assert.Equal((byte)0x09, pTables.StL[1]);
        Assert.Equal((byte)0x03, pTables.StR[1]);
        Assert.Equal(Gt2Constants.CmdSetTempo, pPats[0][0].Cmd);
        Assert.Equal((byte)0x00, pPats[0][0].Data);
        Assert.Equal(Gt2Constants.CmdFunkTempo, pPats[0][4].Cmd);
        Assert.Equal((byte)0x02, pPats[0][4].Data);

        // F01 alone must also keep STBL slot 1 alive
        var patF01 = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        patF01[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1, Cmd = Gt2Constants.CmdSetTempo, Data = 0x01 };
        var (_, pPatsF01, pTablesF01) = TablePruner.PruneUnusedInstrumentsAndTables(insts, [patF01], tables);
        Assert.Single(pTablesF01.StL);
        Assert.Equal((byte)0x08, pTablesF01.StL[0]);
        Assert.Equal((byte)0x04, pTablesF01.StR[0]);
        Assert.Equal((byte)0x01, pPatsF01[0][0].Data);
    }

    [Fact]
    public void Gt2EffectLowering_LogsExplicitWarnings_OnWtbl255AndInst63Overflow()
    {
        var inst1 = new InstrumentDef { Id = 1, Name = "Pulse", Ad = 0x09, Sr = 0xA6, FirstWave = 0x41, GateTimer = 0x02, WtPtr = 0 };

        // Case 1: WTBL > 255 overflow
        var fullTables = new SongTables();
        for (int i = 0; i < Gt2Constants.MaxTableRows; i++)
        {
            fullTables.WtL.Add(0x41);
            fullTables.WtR.Add(0x00);
        }
        var patWtbl = Enumerable.Range(0, 8).Select(_ => TrackerRow.Empty).ToList();
        patWtbl[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1, Cmd = Gt2Constants.CmdArpeggio, Data = 0x37 };
        patWtbl[2] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 50), Inst = 1, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x03 };
        patWtbl[4] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 52), Inst = 1, Cmd = Gt2Constants.CmdNoteCut, Data = 0x02 };

        var wtblWarnings = new List<string>();
        var (_, lowWtblPats, _) = Gt2EffectLowering.LowerForSngExport([inst1], [patWtbl], fullTables, warn: wtblWarnings.Add);
        Assert.Contains(wtblWarnings, w => w.Contains("WTBL", StringComparison.Ordinal) && w.Contains("255", StringComparison.Ordinal));
        Assert.Equal(Gt2Constants.CmdNone, lowWtblPats[0][0].Cmd);
        Assert.Equal(Gt2Constants.CmdNone, lowWtblPats[0][2].Cmd);
        Assert.Equal(Gt2Constants.CmdNone, lowWtblPats[0][4].Cmd);

        // Case 2: Inst > 63 overflow
        var insts63 = Enumerable.Range(1, Gt2Constants.MaxInstruments)
            .Select(id => new InstrumentDef
            {
                Id = id,
                Name = $"Inst{id}",
                Ad = 0x09,
                Sr = 0xA6,
                FirstWave = 0x41,
                GateTimer = 0x02,
                WtPtr = 0,
            })
            .ToList();
        var patInst = Enumerable.Range(0, 8).Select(_ => TrackerRow.Empty).ToList();
        patInst[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x03 };

        var instWarnings = new List<string>();
        var (_, lowInstPats, _) = Gt2EffectLowering.LowerForSngExport(insts63, [patInst], new SongTables(), warn: instWarnings.Add);
        Assert.Contains(instWarnings, w => w.Contains("63", StringComparison.Ordinal));
        Assert.Equal(Gt2Constants.CmdNone, lowInstPats[0][0].Cmd);
    }

    [Fact]
    public void ConvertMidiMultiSubtune_FallbackInitSid_PointsLoopToOwnWtPtr_WhenBaseTablesNonEmpty()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_initsid_wt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        PreviewAudioService.ClearSidInstruments();
        try
        {
            string midiPath = Path.Combine(tmpDir, "source.mid");
            File.WriteAllBytes(midiPath, BuildSmfType0CMajorTestMidi());

            var altInst = new InstrumentDef
            {
                Id = 2,
                Name = "Alt Lead",
                Ad = 0x19,
                Sr = 0xA6,
                FirstWave = 0x09,
                GateTimer = 0x02,
                WtPtr = 1,
            };
            var customInsts = new ProjectInstrumentsData
            {
                ManualInstrumentMode = true,
                ManualAllowedIds = [2],
                Entries =
                [
                    new ProjectInstrumentEntry
                    {
                        Id = 2,
                        Baseline = new ProjectInstrumentSnapshot
                        {
                            Def = altInst,
                            Wavetable = [new SidFontWtRow(0x21, 0x00), new SidFontWtRow(Gt2Constants.TableEndJump, 0x01)],
                            Genome = new SidFontGenomeData
                            {
                                Ad = 0x19,
                                Sr = 0xA6,
                                FirstWave = 0x09,
                                GateTimer = 0x02,
                                WtLoop = 0,
                                WtRows = [new SidFontWtRow(0x21, 0x00)],
                            },
                        },
                    },
                ],
            };

            var sub0 = new SubtuneEntry
            {
                Name = "00 Main",
                StandaloneSong = null,
                TrackerOverrides = [new TrackerCellOverride { Channel = 0, Row = 0, Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 2 }],
            };
            var sub1Arr = MutableArrangementData.CreateDefault(3, bars: 1, patternLen: 16);
            sub1Arr.SetPatternRow(0, 0, new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 43), Inst = 1 });
            var sub1 = new SubtuneEntry
            {
                Name = "01 Sub",
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 120.0,
                    Bars = 1,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                    Arrangement = sub1Arr,
                },
            };

            string sngPath = Path.Combine(tmpDir, "out.sng");
            var opts = new ConversionOptions
            {
                MidiPath = midiPath,
                SngPath = sngPath,
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                Multispeed = 1,
                Gt2RelocPath = Path.Combine(tmpDir, "missing_gt2reloc.exe"),
                Subtunes = [sub0, sub1],
                CustomInstruments = customInsts,
            };

            var res = new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken);
            var parsed = SngReader.ReadFile(res.SngPath, multispeedOverride: 1, subtuneIndex: 0);
            var initSid = Assert.Single(parsed.Instruments, i => i.Id == 1);
            Assert.True(initSid.WtPtr > 1, $"Expected fallback Init SID after existing WT entries, got WtPtr={initSid.WtPtr}");
            Assert.Equal((byte)0x41, parsed.Tables.WtL[initSid.WtPtr - 1]);
            Assert.Equal(Gt2Constants.TableEndJump, parsed.Tables.WtL[initSid.WtPtr]);
            Assert.Equal((byte)initSid.WtPtr, parsed.Tables.WtR[initSid.WtPtr]);
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BuildMidiSubtune0Options_ForwardsAutotuneEffortIterationsAndSeed()
    {
        var opts = new ConversionOptions
        {
            MidiPath = "dummy.mid",
            Autotune = true,
            AutotuneAlways = true,
            AutotuneEffort = AutotuneEffort.Master,
            AutotuneIterations = 320,
            AutotuneSeed = 98765,
        };
        var sub0 = new SubtuneEntry { Name = "00 Main" };

        var subOpts = ConversionPipeline.BuildMidiSubtune0Options(opts, sub0, numSids: 1, multispeed: 1, subMutArr: null);

        Assert.True(subOpts.Autotune);
        Assert.True(subOpts.AutotuneAlways);
        Assert.Equal<AutotuneEffort?>(AutotuneEffort.Master, subOpts.AutotuneEffort);
        Assert.Equal(320, subOpts.AutotuneIterations);
        Assert.Equal(98765, subOpts.AutotuneSeed);
    }

    [Fact]
    public unsafe void FirstWaveLegatoOrNoInit_PreservedWithoutBecomingTableEndJump()
    {
        static byte[] BuildMinimalIns(byte firstWave)
        {
            using var ms = new MemoryStream(36);
            using var bw = new BinaryWriter(ms, System.Text.Encoding.ASCII, leaveOpen: true);
            bw.Write("GTI5"u8);
            bw.Write((byte)0x1A); // Ad
            bw.Write((byte)0xA6); // Sr
            bw.Write((byte)0x00); // WtPtr
            bw.Write((byte)0x00); // PtPtr
            bw.Write((byte)0x00); // FtPtr
            bw.Write((byte)0x00); // StPtr
            bw.Write((byte)0x00); // VibDelay
            bw.Write((byte)0x02); // GateTimer
            bw.Write(firstWave);  // FirstWave
            byte[] name = new byte[16];
            System.Text.Encoding.ASCII.GetBytes("LegatoTest").CopyTo(name, 0);
            bw.Write(name);
            bw.Write(new byte[] { 0x00, 0x00, 0x00, 0x00 }); // 4 empty tables
            bw.Flush();
            return ms.ToArray();
        }

        PreviewAudioService.ClearSidInstruments();
        try
        {
            foreach (byte fw in new byte[] { 0xFE, 0xFF })
            {
                var entry = SidFontInsCodec.ImportFromInsBytes(BuildMinimalIns(fw));
                var layer = entry.Cells[0].Tiers[0].Layers[0];
                Assert.NotNull(layer.Genome);
                Assert.Equal(fw, layer.Genome.FirstWave);
                Assert.Empty(layer.Genome.WtRows);
                var insGenome = layer.ResolveGenome();
                Assert.Equal((byte)0, insGenome.WtLen);
                Assert.NotEqual(Gt2Constants.TableEndJump, insGenome.WtWave[0]);

                var ins = new InstrumentDef { Id = 1, Name = "Legato", Ad = 0x1A, Sr = 0xA6, FirstWave = fw, GateTimer = 0x02, WtPtr = 0 };
                var previewGenome = PreviewAudioService.BuildGenomeFromInstrument(ins, new SongTables());
                Assert.Equal(fw, previewGenome.FirstWave);
                Assert.Equal((byte)0x21, previewGenome.WtWave[0]);
                Assert.NotEqual(Gt2Constants.TableEndJump, previewGenome.WtWave[0]);
            }

            var pulseIns = new InstrumentDef { Id = 2, Name = "PulseNoGate", Ad = 0x1A, Sr = 0xA6, FirstWave = 0x40, GateTimer = 0x02, WtPtr = 0 };
            var pulseGenome = PreviewAudioService.BuildGenomeFromInstrument(pulseIns, new SongTables());
            Assert.Equal((byte)0x41, pulseGenome.WtWave[0]);
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
        }
    }

    [Fact]
    public unsafe void BuildGenomeAndRelocation_RelativizesLocalWtOperandsAndPreservesCrossInstrumentJumps()
    {
        PreviewAudioService.ClearSidInstruments();
        try
        {
            var tables = new SongTables();
            // Pad WT rows 1..9 (owned by Inst #1)
            for (int i = 0; i < 9; i++)
            {
                tables.WtL.Add(0x21);
                tables.WtR.Add(0x00);
            }
            // Pad PT rows 1..5, then Inst #2 PT at 6..7
            for (int i = 0; i < 5; i++)
            {
                tables.PtL.Add(0x88);
                tables.PtR.Add(0x00);
            }
            tables.PtL.Add(0x88); tables.PtR.Add(0x00);
            tables.PtL.Add(0x10); tables.PtR.Add(0x02);
            tables.PtL.Add(Gt2Constants.TableEndJump); tables.PtR.Add(0x00);

            // Pad FT rows 1..3, then Inst #2 FT at 4..5
            for (int i = 0; i < 3; i++)
            {
                tables.FtL.Add(0x90);
                tables.FtR.Add(0x7F);
            }
            tables.FtL.Add(0x90); tables.FtR.Add(0x7F);
            tables.FtL.Add(0x01); tables.FtR.Add(0x04);
            tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

            // Inst #2 WT starting at 10 (rows 10..17): mix of local >= basePtr and cross-instrument < basePtr jumps
            tables.WtL.Add(0x41); tables.WtR.Add(0x00); // row 10 (step 0)
            tables.WtL.Add(0xF8); tables.WtR.Add(13);   // row 11 (step 1): local WT >= 10 -> local 4
            tables.WtL.Add(0xF8); tables.WtR.Add(2);    // row 12 (step 2): cross-instrument WT < 10 -> 2
            tables.WtL.Add(0xF9); tables.WtR.Add(7);    // row 13 (step 3): local PT >= 6 -> local 2
            tables.WtL.Add(0xF9); tables.WtR.Add(2);    // row 14 (step 4): cross-instrument PT < 6 -> 2
            tables.WtL.Add(0xFA); tables.WtR.Add(5);    // row 15 (step 5): local FT >= 4 -> local 2
            tables.WtL.Add(0xFA); tables.WtR.Add(1);    // row 16 (step 6): cross-instrument FT < 4 -> 1
            tables.WtL.Add(Gt2Constants.TableEndJump); tables.WtR.Add(10); // row 17 (step 7): local loop -> 1

            var ins2 = new InstrumentDef
            {
                Id = 2,
                Name = "CrossJump",
                Ad = 0x1A,
                Sr = 0xA6,
                FirstWave = 0x09,
                GateTimer = 0x02,
                WtPtr = 10,
                PtPtr = 6,
                FtPtr = 4,
                IsPerNoteFilter = true,
            };

            // 1. Non-customized BuildGenomeFromInstrument must relativize local 0xF8/0xF9/0xFA and leave < basePtr untouched
            var g = PreviewAudioService.BuildGenomeFromInstrument(ins2, tables);
            Assert.Equal((byte)7, g.WtLen);
            Assert.Equal((sbyte)0, g.WtLoop);
            Assert.Equal((byte)4, g.WtNote[1]);
            Assert.Equal((byte)2, g.WtNote[2]);
            Assert.Equal((byte)2, g.WtNote[3]);
            Assert.Equal((byte)2, g.WtNote[4]);
            Assert.Equal((byte)2, g.WtNote[5]);
            Assert.Equal((byte)1, g.WtNote[6]);

            // 2. ReadWavetableStepsFromTables marks external < basePtr steps; ApplyCustomInstrumentToTables reuses existing match without duplicating
            var extSteps = new HashSet<int>();
            var wt = PreviewAudioService.ReadWavetableStepsFromTables(tables, ins2.WtPtr, ins2.PtPtr, ins2.FtPtr, extSteps);
            Assert.Equal(new[] { 2, 4, 6 }, extSteps.OrderBy(x => x).ToArray());

            var cloneReuse = ins2.Clone();
            int wtCountBefore = tables.WtL.Count;
            PreviewAudioService.ApplyCustomInstrumentToTables(cloneReuse, tables, new ChipForge.Core.Autotune.TableEmitter(tables), is6581: false, wt, customG: null, customF: null, externalWtSteps: null);
            Assert.Equal(10, cloneReuse.WtPtr);
            Assert.Equal(wtCountBefore, tables.WtL.Count);

            // 3. Editing step 0 forces relocation at startPtr=18: local jumps relocate, cross-instrument < basePtr stay exact
            wt[0] = (0x21, 0x00);
            var cloneMoved = ins2.Clone();
            PreviewAudioService.ApplyCustomInstrumentToTables(cloneMoved, tables, new ChipForge.Core.Autotune.TableEmitter(tables), is6581: false, wt, customG: null, customF: null, externalWtSteps: extSteps);
            Assert.Equal(18, cloneMoved.WtPtr);
            Assert.Equal((byte)21, tables.WtR[18]); // 18 + 4 - 1 (local 0xF8)
            Assert.Equal((byte)2, tables.WtR[19]);  // preserved cross-instrument 0xF8
            Assert.Equal((byte)7, tables.WtR[20]);  // 6 + 2 - 1 (local 0xF9)
            Assert.Equal((byte)2, tables.WtR[21]);  // preserved cross-instrument 0xF9
            Assert.Equal((byte)5, tables.WtR[22]);  // 4 + 2 - 1 (local 0xFA)
            Assert.Equal((byte)1, tables.WtR[23]);  // preserved cross-instrument 0xFA
            Assert.Equal((byte)18, tables.WtR[24]); // 18 + 1 - 1 (local 0xFF)
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
        }
    }

    [Fact]
    public void ConvertStandaloneMultiSubtune_MovedMidiSubtuneAtIndex1_ExportsIdentically()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_moved_midi_sub_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        PreviewAudioService.ClearSidInstruments();
        try
        {
            string midiPath = Path.Combine(tmpDir, "source.mid");
            File.WriteAllBytes(midiPath, BuildSmfType0CMajorTestMidi());

            var subArr = MutableArrangementData.CreateDefault(3, bars: 1, patternLen: 16);
            subArr.SetPatternRow(0, 0, new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 43), Inst = 1 });
            var standaloneSpec = new StandaloneSongSpec
            {
                Bpm = 120.0,
                Bars = 1,
                TsNum = 4,
                TsDen = 4,
                RowsPerBeat = 4,
                Arrangement = subArr,
            };

            var subMidiA = new SubtuneEntry { Name = "00 Main", StandaloneSong = null };
            var subStandaloneA = new SubtuneEntry { Name = "01 Sub", StandaloneSong = standaloneSpec.Clone() };
            string sngA = Path.Combine(tmpDir, "a.sng");
            var optsA = new ConversionOptions
            {
                MidiPath = midiPath,
                SngPath = sngA,
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                Multispeed = 1,
                Gt2RelocPath = Path.Combine(tmpDir, "missing_gt2reloc.exe"),
                Subtunes = [subMidiA, subStandaloneA],
            };
            var resA = new ConversionPipeline().Convert(optsA, _ => { }, TestContext.Current.CancellationToken);

            // Simulate MoveCurrentSubtuneAsync(+1): MIDI subtune is now at index 1 while Standalone is at index 0.
            var subStandaloneB = new SubtuneEntry { Name = "00 Sub", StandaloneSong = standaloneSpec.Clone() };
            var subMidiB = new SubtuneEntry { Name = "01 Main", StandaloneSong = null };
            string sngB = Path.Combine(tmpDir, "b.sng");
            var optsB = new ConversionOptions
            {
                MidiPath = midiPath,
                SngPath = sngB,
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                Multispeed = 1,
                Gt2RelocPath = Path.Combine(tmpDir, "missing_gt2reloc.exe"),
                StandaloneSong = standaloneSpec.Clone(),
                Subtunes = [subStandaloneB, subMidiB],
            };
            var resB = new ConversionPipeline().Convert(optsB, _ => { }, TestContext.Current.CancellationToken);

            var parsedA = SngReader.ReadFile(resA.SngPath, multispeedOverride: 1, subtuneIndex: 0);
            var parsedB = SngReader.ReadFile(resB.SngPath, multispeedOverride: 1, subtuneIndex: 1);
            Assert.Equal(parsedA.TotalRows, parsedB.TotalRows);
            Assert.Equal(parsedA.SecPerRow, parsedB.SecPerRow, precision: 6);
            for (int ch = 0; ch < 3; ch++)
                Assert.Equal(parsedA.ExpandedRows[ch], parsedB.ExpandedRows[ch]);

            var parsedB0 = SngReader.ReadFile(resB.SngPath, multispeedOverride: 1, subtuneIndex: 0);
            Assert.Equal((byte)(Gt2Constants.NoteMin + 43), parsedB0.ExpandedRows[0][0].Note);
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Gt2EffectLowering_TripleSidReserve207Patterns_CapsSplitOverflow()
    {
        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Pulse", Ad = 0x09, Sr = 0xA6, FirstWave = 0x41, GateTimer = 0x02, WtPtr = 0 },
        };

        // 207 unique non-empty patterns (0..206), with pattern 206 shared across a +G3 boundary.
        var pats = new List<List<TrackerRow>>(Gt2Constants.MaxPatterns - 1);
        var pat0 = Enumerable.Range(0, 4).Select(_ => TrackerRow.Empty).ToList();
        pat0[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x03 };
        pats.Add(pat0);

        for (int p = 1; p < Gt2Constants.MaxPatterns - 2; p++)
        {
            var pat = Enumerable.Range(0, 4).Select(_ => TrackerRow.Empty).ToList();
            pat[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + (p % 72)), Inst = 1 };
            pat[1] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + (p / 72)), Inst = 1 };
            pats.Add(pat);
        }

        // Pattern 206: leading Inst==0 note row shared between Ch0 (after +G3) and Ch1 (un-overridden)
        var patShared = Enumerable.Range(0, 4).Select(_ => TrackerRow.Empty).ToList();
        patShared[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 60), Inst = 0 };
        pats.Add(patShared);

        Assert.Equal(Gt2Constants.MaxPatterns - 1, pats.Count);

        var chOrders = new List<byte[]>
        {
            new byte[] { 0x00, 0xCE, 0xFF, 0x00 }, // Ch0: Pat0 (+G3) -> Pat206 (needs split)
            new byte[] { 0x01, 0xCE, 0xFF, 0x00 }, // Ch1: Pat1 -> Pat206 (clean)
            new byte[] { 0x01, 0x01, 0xFF, 0x00 },
        };

        var warnings3Sid = new List<string>();
        var (_, pats3Sid, _) = Gt2EffectLowering.LowerForSngExport(
            insts, pats, new SongTables(), [chOrders], warn: warnings3Sid.Add, reserveEmptyForTripleSid: true);
        Assert.Equal(Gt2Constants.MaxPatterns - 1, pats3Sid.Count);
        Assert.Contains(warnings3Sid, w => w.Contains("Pattern >", StringComparison.Ordinal));

        var warnings1Sid = new List<string>();
        var (_, pats1Sid, _) = Gt2EffectLowering.LowerForSngExport(
            insts, pats, new SongTables(), [chOrders], warn: warnings1Sid.Add, reserveEmptyForTripleSid: false);
        Assert.Equal(Gt2Constants.MaxPatterns, pats1Sid.Count);
        Assert.DoesNotContain(warnings1Sid, w => w.Contains("Pattern >", StringComparison.Ordinal));
    }

    [Fact]
    public void Gt2EffectLowering_LoopBackAfterInstrumentChange_ResetsGxxClone()
    {
        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Lead1", Ad = 0x09, Sr = 0xA6, FirstWave = 0x41, GateTimer = 0x02, WtPtr = 0 },
            new() { Id = 2, Name = "Bass2", Ad = 0x18, Sr = 0x94, FirstWave = 0x21, GateTimer = 0x02, WtPtr = 0 },
        };

        // Pat0 (loop target at index 0): row 0 has Inst==0 (defaults to Inst=1 on pass 1),
        // then row 8 switches to Inst=2 with +G03, leaving InstOverridden=true and ActiveInstId=2 at loop end.
        var pat0 = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat0[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 0 };
        pat0[8] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 36), Inst = 2, Cmd = Gt2Constants.CmdNoteDelay, Data = 0x03 };

        var pat1 = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat1[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 60), Inst = 1 };

        var chOrders = new List<byte[]>
        {
            new byte[] { 0x00, 0xFF, 0x00 },
            new byte[] { 0x01, 0xFF, 0x00 },
            new byte[] { 0x01, 0xFF, 0x00 },
        };

        var (lowInsts, lowPats, _) = Gt2EffectLowering.LowerForSngExport(
            insts, [pat0, pat1], new SongTables(), [chOrders]);

        var ch0Entries = PreviewTrackerSnapshot.DecodeOrderList(chOrders[0], lowPats);
        var loopPat = lowPats[ch0Entries[0].PatternId];
        Assert.Equal((byte)1, loopPat[0].Inst);
        Assert.True(loopPat[8].Inst > 2);
        Assert.Contains(lowInsts, i => i.Id == loopPat[8].Inst && i.Name.Contains("+G3"));
    }

    [Fact]
    public unsafe void BuildGenomeFromInstrument_SanitizesExternalJumpsForLiveVoiceAndRoundTripsArchive()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_ext_wt_rt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        PreviewAudioService.ClearSidInstruments();
        try
        {
            var tables = new SongTables();
            for (int i = 0; i < 9; i++)
            {
                tables.WtL.Add(0x21);
                tables.WtR.Add(0x00);
            }
            for (int i = 0; i < 5; i++)
            {
                tables.PtL.Add(0x88);
                tables.PtR.Add(0x00);
            }
            tables.PtL.Add(0x88); tables.PtR.Add(0x00);
            tables.PtL.Add(0x10); tables.PtR.Add(0x02);
            tables.PtL.Add(Gt2Constants.TableEndJump); tables.PtR.Add(0x00);

            for (int i = 0; i < 3; i++)
            {
                tables.FtL.Add(0x90);
                tables.FtR.Add(0x7F);
            }
            tables.FtL.Add(0x90); tables.FtR.Add(0x7F);
            tables.FtL.Add(0x01); tables.FtR.Add(0x04);
            tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

            tables.WtL.Add(0x41); tables.WtR.Add(0x00); // step 0 (row 10)
            tables.WtL.Add(0xF8); tables.WtR.Add(13);   // step 1: local -> 4
            tables.WtL.Add(0xF8); tables.WtR.Add(2);    // step 2: external -> 2 (< basePtr=10)
            tables.WtL.Add(0xF9); tables.WtR.Add(7);    // step 3: local -> 2
            tables.WtL.Add(0xF9); tables.WtR.Add(2);    // step 4: external -> 2 (< basePtr=6)
            tables.WtL.Add(0xFA); tables.WtR.Add(5);    // step 5: local -> 2
            tables.WtL.Add(0xFA); tables.WtR.Add(1);    // step 6: external -> 1 (< basePtr=4)
            tables.WtL.Add(Gt2Constants.TableEndJump); tables.WtR.Add(10); // step 7: local loop -> 1

            var ins1 = new InstrumentDef { Id = 1, Name = "Base1", Ad = 0x1A, Sr = 0xA6, FirstWave = 0x09, GateTimer = 0x02, WtPtr = 1, PtPtr = 1, FtPtr = 1 };
            var ins2 = new InstrumentDef { Id = 2, Name = "CrossJump", Ad = 0x1A, Sr = 0xA6, FirstWave = 0x09, GateTimer = 0x02, WtPtr = 10, PtPtr = 6, FtPtr = 4, IsPerNoteFilter = true };

            // LiveVoice sanitization zeroes external < basePtr operands so LiveVoice stops instead of jumping to local step 1/2.
            var liveG = PreviewAudioService.BuildGenomeFromInstrument(ins2, tables, sanitizeExternalJumps: true);
            Assert.Equal((byte)7, liveG.WtLen);
            Assert.Equal((sbyte)0, liveG.WtLoop);
            Assert.Equal((byte)4, liveG.WtNote[1]);
            Assert.Equal((byte)0, liveG.WtNote[2]);
            Assert.Equal((byte)2, liveG.WtNote[3]);
            Assert.Equal((byte)0, liveG.WtNote[4]);
            Assert.Equal((byte)2, liveG.WtNote[5]);
            Assert.Equal((byte)0, liveG.WtNote[6]);

            // Round-trip through .chipforge archive + standalone table materialization preserves exact cross-instrument jump targets.
            var pat0 = Enumerable.Range(0, 8).Select(r => new TrackerRow
            {
                Note = r == 0 ? (byte)(Gt2Constants.NoteMin + 48) : Gt2Constants.NoteRest,
                Inst = r == 0 ? (byte)2 : (byte)0,
            }).ToList();
            List<byte[]> orders = [[0x00, 0xFF, 0x00], [0x00, 0xFF, 0x00], [0x00, 0xFF, 0x00]];
            string sngPath = Path.Combine(tmpDir, "cross.sng");
            File.WriteAllBytes(sngPath, DualSid.SerializeSng("Cross", "Test", "2026", [ins1, ins2], [pat0], orders, tables, 1, "8580", 1));

            var previewOpts = new ConversionOptions
            {
                MidiPath = "",
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                StandaloneSong = new StandaloneSongSpec { ImportedSngPath = sngPath, Bpm = 120, Bars = 1, TsNum = 4, TsDen = 4, RowsPerBeat = 4 },
            };
            PreviewAudioService.LoadSidPreview(previewOpts);
            PreviewAudioService.MarkInstrumentCustomized(ins2);

            string archivePath = Path.Combine(tmpDir, "roundtrip.chipforge");
            ProjectArchive.Save(archivePath, new ChipForgeProjectFile
            {
                Instruments = PreviewAudioService.ExportProjectInstruments(),
            });
            PreviewAudioService.ClearSidInstruments();
            var loaded = ProjectArchive.Load(archivePath);
            PreviewAudioService.RestoreProjectInstruments(loaded.Instruments);

            var rebuiltInsts = new List<InstrumentDef>();
            var rebuiltTables = new SongTables();
            PreviewAudioService.ApplyProjectInstrumentsToExport(rebuiltInsts, rebuiltTables, loaded.Instruments, standaloneMode: true, isImportedSng: false);
            var rtIns2 = Assert.Single(rebuiltInsts, i => i.Id == 2);
            int rtBase = rtIns2.WtPtr - 1;
            Assert.Equal((byte)0xF8, rebuiltTables.WtL[rtBase + 2]);
            Assert.Equal((byte)2, rebuiltTables.WtR[rtBase + 2]); // preserved cross-instrument WT jump (not shifted!)
            Assert.Equal((byte)0xF9, rebuiltTables.WtL[rtBase + 4]);
            Assert.Equal((byte)2, rebuiltTables.WtR[rtBase + 4]); // preserved cross-instrument PT jump
            Assert.Equal((byte)0xFA, rebuiltTables.WtL[rtBase + 6]);
            Assert.Equal((byte)1, rebuiltTables.WtR[rtBase + 6]); // preserved cross-instrument FT jump
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CreateCustomInstrument_And_DuplicateInstrument_EnforceMax63Cap()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_cap63_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        PreviewAudioService.ClearSidInstruments();
        try
        {
            // DuplicateInstrument must reject at 63 BEFORE flipping manual mode on.
            var fullInsts = Enumerable.Range(1, Gt2Constants.MaxInstruments)
                .Select(id => new InstrumentDef
                {
                    Id = id,
                    Name = $"I{id:D2}",
                    Ad = 0x1A,
                    Sr = 0xA6,
                    FirstWave = 0x41,
                    GateTimer = 0x02,
                })
                .ToList();
            var tables = new SongTables();
            tables.WtL.Add(0x41); tables.WtR.Add(0x00);
            tables.WtL.Add(Gt2Constants.TableEndJump); tables.WtR.Add(0x01);
            var pat0 = Enumerable.Range(0, 8).Select(r => new TrackerRow
            {
                Note = r == 0 ? (byte)(Gt2Constants.NoteMin + 48) : Gt2Constants.NoteRest,
                Inst = r == 0 ? (byte)1 : (byte)0,
            }).ToList();
            List<byte[]> orders = [[0x00, 0xFF, 0x00], [0x00, 0xFF, 0x00], [0x00, 0xFF, 0x00]];
            string sngPath = Path.Combine(tmpDir, "full63.sng");
            File.WriteAllBytes(sngPath, DualSid.SerializeSng("Full63", "Test", "2026", fullInsts, [pat0], orders, tables, 1, "8580", 1));

            PreviewAudioService.LoadSidPreview(new ConversionOptions
            {
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                StandaloneSong = new StandaloneSongSpec { ImportedSngPath = sngPath, Bpm = 120, Bars = 1, TsNum = 4, TsDen = 4, RowsPerBeat = 4 },
            });
            Assert.False(PreviewAudioService.IsManualInstrumentMode);
            Assert.Equal(0, PreviewAudioService.DuplicateInstrument(1));
            Assert.False(PreviewAudioService.IsManualInstrumentMode);
            Assert.Equal(Gt2Constants.MaxInstruments, PreviewAudioService.LastSidInstruments.Count);

            // CreateCustomInstrument and ImportInstrumentPatch enforce the 63-instrument limit cleanly.
            PreviewAudioService.ClearSidInstruments();
            for (int i = 1; i <= Gt2Constants.MaxInstruments; i++)
            {
                var created = PreviewAudioService.CreateCustomInstrument($"Custom {i:D2}");
                Assert.NotNull(created);
                Assert.InRange(created!.Id, 1, Gt2Constants.MaxInstruments);
            }
            Assert.Equal(Gt2Constants.MaxInstruments, PreviewAudioService.LastSidInstruments.Count);

            Assert.Null(PreviewAudioService.CreateCustomInstrument("Overflow64"));
            Assert.Null(PreviewAudioService.ImportInstrumentPatch(
                "Patch64", 0x1A, 0xA6, 0x02, 0x09, 0x00,
                [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0xFF, 0x01)],
                genome: null,
                filter: null));
            Assert.Equal(Gt2Constants.MaxInstruments, PreviewAudioService.LastSidInstruments.Count);
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SixteenStepWavetable_WithLocalLoopAtStep16_PreservesWtLoopAndDoesNotTreatLoopAsExternal()
    {
        PreviewAudioService.ResetInstrumentCustomizations();
        PreviewAudioService.ClearSidInstruments();
        try
        {
            var ins = PreviewAudioService.CreateCustomInstrument("Wt16Loop");
            Assert.NotNull(ins);
            var steps = new List<(byte Wave, byte Note)>(17);
            for (int i = 0; i < 16; i++)
                steps.Add((0x41, (byte)i));
            steps.Add((Gt2Constants.TableEndJump, 0x01));

            PreviewAudioService.SetInstrumentWavetableSteps(ins!, steps);
            var snap = PreviewAudioService.ExportInstrumentPatch(ins!);
            Assert.NotNull(snap);
            Assert.Equal(16, snap.Genome.WtRows.Count);
            Assert.Equal(0, snap.Genome.WtLoop);

            var exportedProject = PreviewAudioService.ExportProjectInstruments();
            // Round-trip via RestoreProjectInstruments must preserve local WtLoop == 0 (not misclassify step 16 as external).
            PreviewAudioService.ClearSidInstruments();
            PreviewAudioService.RestoreProjectInstruments(exportedProject);
            var restored = Assert.Single(PreviewAudioService.LastSidInstruments);
            var reExported = PreviewAudioService.ExportInstrumentPatch(restored);
            Assert.Equal(16, reExported.Genome.WtRows.Count);
            Assert.Equal(0, reExported.Genome.WtLoop);
            Assert.NotNull(reExported.ExternalWtSteps is null || reExported.ExternalWtSteps.Count == 0 ? reExported : null);
        }
        finally
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
        }
    }
}
