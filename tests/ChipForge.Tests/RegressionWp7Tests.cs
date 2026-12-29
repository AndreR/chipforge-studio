using System.Text;
using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

[Collection("PreviewAudioService")]
public sealed class RegressionWp7Tests : IDisposable
{
    private readonly string _tempDir;

    public RegressionWp7Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cf_wp7_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient cleanup failures.
        }
    }

    [Fact]
    public void MissingGt2Reloc_SingleAndDualSid_PreservesExistingSidAndReportsRelocFailed()
    {
        string midiPath = Path.Combine(_tempDir, "reloc_test.mid");
        string sng1Path = Path.Combine(_tempDir, "reloc1.sng");
        string sid1Path = Path.ChangeExtension(sng1Path, ".sid");
        string sng2Path = Path.Combine(_tempDir, "reloc2.sng");
        string sid2Path = Path.ChangeExtension(sng2Path, ".sid");

        File.WriteAllBytes(midiPath, BuildSmfType0CMajor());
        byte[] sentinel1 = Encoding.ASCII.GetBytes("EXISTING_SID_1_SENTINEL_BYTES");
        byte[] sentinel2 = Encoding.ASCII.GetBytes("EXISTING_SID_2_SENTINEL_BYTES");
        File.WriteAllBytes(sid1Path, sentinel1);
        File.WriteAllBytes(sid2Path, sentinel2);

        var pipeline = new ConversionPipeline();
        var logs1 = new List<string>();

        // 1-SID conversion with explicit missing gt2reloc path (no process-wide env mutation)
        var res1 = pipeline.Convert(new ConversionOptions
        {
            MidiPath = midiPath,
            SngPath = sng1Path,
            NumSids = 1,
            SidModel = SidChipModel.Mos8580,
            Gt2RelocPath = Path.Combine(_tempDir, "nonexistent_gt2reloc.exe"),
        }, logs1.Add, ct: TestContext.Current.CancellationToken);

        Assert.False(res1.RelocSucceeded);
        Assert.Null(res1.SidPath);
        Assert.True(File.Exists(res1.SngPath));
        Assert.True(new FileInfo(res1.SngPath).Length > 0);
        Assert.Equal(sentinel1, File.ReadAllBytes(sid1Path));
        Assert.Contains(logs1, l => l.Contains("Tools -> gt2reloc", StringComparison.Ordinal));

        // Direct 2-SID DualSid.RelocateDualSid call with explicit missing GTUltra relocator path
        byte[] sngBytes = File.ReadAllBytes(res1.SngPath);
        var logs2 = new List<string>();
        var (ok, outSidPath, binSize, _) = DualSid.RelocateDualSid(
            sngBytes, sng2Path, sid2Path, sidModel: "8580", multispeed: 1, numSids: 2,
            log: logs2.Add,
            gtUltraRelocExplicit: Path.Combine(_tempDir, "nonexistent_gtultra_reloc.exe"));

        Assert.False(ok);
        Assert.Equal(0, binSize);
        Assert.Equal(sid2Path, outSidPath);
        Assert.Equal(sentinel2, File.ReadAllBytes(sid2Path));
        Assert.Contains(logs2, l => l.Contains("GTULTRA_RELOC", StringComparison.Ordinal));
        Assert.DoesNotContain(logs2, l => l.Contains("Tools -> gt2reloc", StringComparison.Ordinal));
    }

    [Fact]
    public void LongInstrumentNames_PreservedInAllocatorTablesAndArchive_TruncatedOnlyOnSngOrInsExport()
    {
        const string longName = "Harpsichord Baroque Concertino"; // 30 chars (> 15)
        Assert.True(longName.Length > 15);

        // 1. SidTables chord name > 15 chars (e.g. stepF != default adds "@3f" -> "Laute0+4+7+11@3f" = 16 chars)
        var built = SidTables.BuildTablesAndInstruments([[4, 7, 11]], sidModel: "8580", multispeed: 2);
        Assert.Contains(built.Instruments, i => i.Name.Length > 15);

        // 2. ChannelAllocator preserves >15 char instrument names
        var preseeded = new List<InstrumentDef>
        {
            new() { Id = 1, Name = longName, Ad = 0x09, Sr = 0xF4, WtPtr = 1, FirstWave = 0x21 },
        };
        var qEvents = new List<QuantizedEvent>
        {
            new() { Id = 0, Trk = 0, R0 = 0, R1 = 8, Pitch = 60, Dyn = 1.0, Prog = 6, Progs = [6] },
        };
        var alloc = ChannelAllocator.AllocateChannels(
            qEvents, totalRows: 16, preseededInstruments: preseeded, allowClassicFallback: true);
        Assert.Contains(alloc.Instruments, i => i.Name == longName);

        // 3. ProjectArchive preserves >15 char instrument names across save/load
        string projPath = Path.Combine(_tempDir, "long_names.chipforge");
        var projFile = new ChipForgeProjectFile
        {
            Instruments = new ProjectInstrumentsData
            {
                Entries =
                [
                    new ProjectInstrumentEntry
                    {
                        Id = 1,
                        Baseline = new ProjectInstrumentSnapshot
                        {
                            Def = new InstrumentDef { Id = 1, Name = longName, Ad = 0x09, Sr = 0xF4 },
                        },
                    },
                ],
            },
        };
        ProjectArchive.Save(projPath, projFile);
        var loadedProj = ProjectArchive.Load(projPath);
        Assert.Single(loadedProj.Instruments.Entries);
        Assert.Equal(longName, loadedProj.Instruments.Entries[0].Effective.Def.Name);

        // 4. DualSid.SerializeSng truncates to 15 chars (16-byte field with NUL terminator)
        var tables = new SongTables();
        tables.WtL.Add(0x21); tables.WtR.Add(0x00); tables.WtL.Add(0xFF); tables.WtR.Add(0x00);
        var pat = Enumerable.Range(0, 16)
            .Select(r => r == 0
                ? new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 }
                : new TrackerRow { Note = Gt2Constants.NoteRest })
            .ToArray();
        byte[] sngBytes = DualSid.SerializeSng(
            "LongNameTest", "Author", "2026",
            [new InstrumentDef { Id = 1, Name = longName, Ad = 0x09, Sr = 0xF4, WtPtr = 1, FirstWave = 0x21 }],
            [pat],
            [[0, 0xFF, 0], [0, 0xFF, 0], [0, 0xFF, 0]],
            tables,
            numSids: 1);

        var parsedSng = SngReader.ReadBytes(sngBytes);
        Assert.Equal(longName[..15], parsedSng.Instruments[0].Name);

        // 5. SidFontInsCodec.ExportToInsBytes truncates to the 16-byte GTI5 name field
        var layer = new SidFontLayer
        {
            Chip = "8580",
            Genome = new SidFontGenomeData
            {
                Ad = 0x09,
                Sr = 0xF4,
                FirstWave = 0x21,
                WtRows = [new SidFontWtRow(0x21, 0x00)],
            },
        };
        byte[] insBytes = SidFontInsCodec.ExportToInsBytes(layer, longName);
        string insName = Encoding.ASCII.GetString(insBytes, 13, 16).TrimEnd('\0');
        Assert.Equal(longName[..16], insName);
    }

    [Fact]
    public void MoreThan63Instruments_SurviveTrackerSnapshot_PrunedOnlyUponSngExport()
    {
        const int totalInsts = 75;
        var tables = new SongTables();
        tables.WtL.Add(0x21); tables.WtR.Add(0x00); tables.WtL.Add(0xFF); tables.WtR.Add(0x00);

        var instruments = new List<InstrumentDef>(totalInsts);
        for (int i = 1; i <= totalInsts; i++)
        {
            instruments.Add(new InstrumentDef
            {
                Id = i,
                Name = $"Inst_{i:D2}_FullBank",
                Ad = (byte)(((i / 16) << 4) | (i & 0x0F)),
                Sr = 0xF4,
                WtPtr = 1,
                FirstWave = 0x21,
            });
        }

        // Reference all 75 instruments in ChannelRows so snapshot & budget reflect >63 instruments
        var chRows = new TrackerRow[3][];
        for (int ch = 0; ch < 3; ch++)
        {
            chRows[ch] = Enumerable.Range(0, 32)
                .Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest })
                .ToArray();
        }
        for (int i = 0; i < totalInsts; i++)
        {
            int ch = i / 25;
            int r = i % 25;
            chRows[ch][r] = new TrackerRow
            {
                Note = (byte)(Gt2Constants.NoteMin + 36 + (i % 24)),
                Inst = (byte)(i + 1),
            };
        }

        var snap = PreviewTrackerSnapshot.Build(
            chRows, 32, 0.125, 16, 4, 32, 1, 4, 4, 1,
            [SidChipModel.Mos8580], instruments, tables);

        Assert.Equal(totalInsts, snap.Instruments.Count);
        var budget = snap.ComputeBudgetMetrics();
        Assert.Equal(totalInsts, budget.ActiveInstrumentCount);
        Assert.Equal(Gt2Constants.MaxInstruments, budget.MaxInstruments);

        // DualSid.SerializeSng enforces GT2's <= 63 instrument limit
        var emptyOrd = new byte[] { 0, 0xFF, 0 };
        var dummyPat = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToArray();
        Assert.Throws<ArgumentException>(() => DualSid.SerializeSng(
            "TooMany", "Auth", "2026",
            instruments, [dummyPat], [emptyOrd, emptyOrd, emptyOrd], tables, numSids: 1));

        // When only 3 instruments are used out of 75, TablePruner prunes to <= 63 so SNG export succeeds
        var sparsePat = Enumerable.Range(0, 16).Select(r => r switch
        {
            0 => new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 },
            4 => new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 52), Inst = 40 },
            8 => new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 55), Inst = 75 },
            _ => TrackerRow.Empty,
        }).ToList();

        var (prunedInsts, prunedPats, prunedTables) = TablePruner.PruneUnusedInstrumentsAndTables(
            instruments, [sparsePat], tables, multispeed: 1);

        Assert.True(prunedInsts.Count <= Gt2Constants.MaxInstruments);
        Assert.Equal(3, prunedInsts.Count);

        byte[] sngBytes = DualSid.SerializeSng(
            "PrunedOk", "Auth", "2026",
            prunedInsts, prunedPats, [emptyOrd, emptyOrd, emptyOrd], prunedTables, numSids: 1);
        Assert.Equal("GTS5", Encoding.ASCII.GetString(sngBytes, 0, 4));
    }

    [Fact]
    public void Pipeline_RejectsNonPsidGarbageFromGt2Reloc_PreservesExistingSid()
    {
        string midiPath = Path.Combine(_tempDir, "bad_magic.mid");
        string sngPath = Path.Combine(_tempDir, "bad_magic.sng");
        string sidPath = Path.ChangeExtension(sngPath, ".sid");

        File.WriteAllBytes(midiPath, BuildSmfType0CMajor());
        byte[] sentinel = Encoding.ASCII.GetBytes("VALID_EXISTING_SID_SENTINEL");
        File.WriteAllBytes(sidPath, sentinel);

        string fakeReloc = CreateFakeNonPsidRelocExecutable(_tempDir);

        var res = new ConversionPipeline().Convert(new ConversionOptions
        {
            MidiPath = midiPath,
            SngPath = sngPath,
            NumSids = 1,
            SidModel = SidChipModel.Mos8580,
            Gt2RelocPath = fakeReloc,
        }, _ => { }, ct: TestContext.Current.CancellationToken);

        Assert.False(res.RelocSucceeded);
        Assert.Null(res.SidPath);
        Assert.Equal(sentinel, File.ReadAllBytes(sidPath));
    }

    [Fact]
    public unsafe void TryGetPulseInfo_HandlesRaw4RowPtblGenome()
    {
        PreviewAudioService.Stop();
        PreviewAudioService.ClearSidInstruments();
        try
        {
            var rawGenome = new NativeSidGenome { Ad = 0x09, Sr = 0xF4, FirstWave = 0x41, PtLen = 4, PtLoop = 2, MaxGateSec = 4.0f };
            rawGenome.PtL[0] = 0x88; rawGenome.PtR[0] = 0x00; // $800 init
            rawGenome.PtL[1] = 0x03; rawGenome.PtR[1] = 0x10; // attack ramp +16
            rawGenome.PtL[2] = 0x0A; rawGenome.PtR[2] = 0x07; // LFO +7
            rawGenome.PtL[3] = 0x0A; rawGenome.PtR[3] = 0xF9; // LFO -7
            PreviewAudioService.SetInstrumentGenome(2, rawGenome);

            Assert.True(PreviewAudioService.TryGetPulseInfo(2, out ushort pwInit, out byte pwmTicks, out byte pwmSpeed, out sbyte attDelta));
            Assert.Equal((ushort)0x800, pwInit);
            Assert.Equal((byte)10, pwmTicks);
            Assert.Equal((byte)7, pwmSpeed);
            Assert.Equal((sbyte)16, attDelta);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
        }
    }

    [Fact]
    public void PatternOptimizer_ChannelPatternLens_AppliesPerColumnIndependently()
    {
        var chRows = new TrackerRow[3][];
        for (int ch = 0; ch < 3; ch++)
        {
            chRows[ch] = new TrackerRow[64];
            for (int r = 0; r < 64; r++)
                chRows[ch][r] = new TrackerRow
                {
                    Note = (r % 2 == 0) ? (byte)(Gt2Constants.NoteMin + 24 + ch * 4 + (r % 7)) : Gt2Constants.NoteRest,
                    Inst = 1,
                };
        }

        var snap = PreviewTrackerSnapshot.Build(
            chRows, totalRows: 64, secPerRow: 0.125, barRows: 16, beatRows: 4,
            stropheStrideRows: 64, stropheCount: 1, tsNum: 4, tsDen: 4, numSids: 1,
            chipModels: [SidChipModel.Mos8580],
            instruments: [new InstrumentDef { Id = 1, Name = "Lead", Ad = 0x09, Sr = 0xF4, FirstWave = 0x41 }],
            tables: new SongTables(),
            channelPatternLens: [32, 8, null]);

        Assert.All(snap.ChannelOrders[0], e => Assert.Equal(32, e.PatternLength));
        Assert.All(snap.ChannelOrders[1], e => Assert.Equal(8, e.PatternLength));
        Assert.NotEmpty(snap.ChannelOrders[2]);
    }

    [Fact]
    public void Pipeline_RelocateSngBytes_StandaloneExceedingMaxRamBytes_ReturnsRelocFailed()
    {
        string sngPath = Path.Combine(_tempDir, "ram_exceeded.sng");
        string sidPath = Path.ChangeExtension(sngPath, ".sid");
        string fakeReloc = CreateFakeNonPsidRelocExecutable(_tempDir);

        var res = new ConversionPipeline().Convert(new ConversionOptions
        {
            SngPath = sngPath,
            NumSids = 1,
            SidModel = SidChipModel.Mos8580,
            MaxRamBytes = 50,
            Gt2RelocPath = fakeReloc,
            StandaloneSong = new StandaloneSongSpec
            {
                Bpm = 120.0,
                Bars = 2,
                TsNum = 4,
                TsDen = 4,
                RowsPerBeat = 4,
            },
        }, _ => { }, ct: TestContext.Current.CancellationToken);

        Assert.False(res.RelocSucceeded);
        Assert.Null(res.SidPath);
        Assert.False(File.Exists(sidPath));
        Assert.Equal(140, res.RelocatedBytes);
        Assert.True(File.Exists(res.SngPath));
    }

    [Fact]
    public unsafe void ExportGenomeAsInstrument_CustomPtLenViaWtblF7OrF9_ExportsPtPtrAndValidVibCheck()
    {
        var tables = new SongTables();
        var emitter = new TableEmitter();
        var instruments = new List<InstrumentDef>();

        // 1. Custom PTBL activated via WTBL $F7/$F9 (FirstWave = 0x11 triangle, no literal 0x40..0xDF wave)
        //    plus leftover VibDelay = 3 with VibCmp = 0, VibShift = 0 (must NOT emit StPtr!)
        var g = new NativeSidGenome
        {
            Ad = 0x09,
            Sr = 0xF4,
            FirstWave = 0x11,
            WtLen = 3,
            WtLoop = -1,
            PtLen = 2,
            PtLoop = -1,
            HasVib = 0,
            VibDelay = 3,
            VibCmp = 0,
            VibShift = 0,
        };
        g.WtWave[0] = 0x11; g.WtNote[0] = 0x00;
        g.WtWave[1] = 0xF9; g.WtNote[1] = 0x01;
        g.WtWave[2] = 0xF7; g.WtNote[2] = 0x41;
        g.PtL[0] = 0x84; g.PtR[0] = 0x00;
        g.PtL[1] = 0x04; g.PtR[1] = 0x10;

        int? id = GenomeTables.ExportGenomeAsInstrument(
            instruments, tables, emitter, in g, "CustomPtblViaF7F9");

        Assert.NotNull(id);
        Assert.Single(instruments);
        Assert.True(instruments[0].PtPtr > 0, "PtLen > 0 must export PtPtr even when WTBL activates pulse via $F7/$F9");
        Assert.Equal(0, instruments[0].StPtr);
        Assert.Equal((byte)0, instruments[0].VibDelay);

        // 2. When HasVib == 0 and VibDelay > 0 with valid VibCmp > 0 and VibShift > 0, StPtr IS exported
        var gVib = g;
        gVib.VibCmp = 4;
        gVib.VibShift = 4;
        int? idVib = GenomeTables.ExportGenomeAsInstrument(
            instruments, tables, emitter, in gVib, "ValidFallbackVib");

        Assert.NotNull(idVib);
        Assert.True(instruments[1].StPtr > 0);
        Assert.Equal((byte)3, instruments[1].VibDelay);
    }

    [Fact]
    public void CustomSidFontExporter_SparseInstrumentIds_ResolvesExtraLayersById()
    {
        var tables = new SongTables();
        tables.WtL.Add(0x21); tables.WtR.Add(0x00); tables.WtL.Add(0xFF); tables.WtR.Add(0x00);

        var primary = new InstrumentDef
        {
            Id = 1,
            Name = "PrimarySparse",
            Ad = 0x09,
            Sr = 0xF4,
            WtPtr = 1,
            FirstWave = 0x21,
            ExtraLayers = [new ExtraVoiceLayerSpec(InstId: 10, CrossChip: false, DetuneCents: 7f, LayerVol: 12)],
        };
        var subSparse = new InstrumentDef
        {
            Id = 10,
            Name = "SubLayerAt10",
            Ad = 0x0A,
            Sr = 0xC6,
            WtPtr = 1,
            FirstWave = 0x21,
        };
        var unrelated = new InstrumentDef
        {
            Id = 25,
            Name = "Unrelated",
            Ad = 0x00,
            Sr = 0x00,
            WtPtr = 1,
            FirstWave = 0x11,
        };

        string outPath = Path.Combine(_tempDir, "sparse_custom.sidfont");
        var entry = CustomSidFontExporter.ExportInstrumentToCustomSidFont(
            outPath,
            primary,
            tables,
            sidModel: "8580",
            multispeed: 1,
            entryId: "user:sparse_test",
            allInstruments: [primary, subSparse, unrelated]);

        Assert.Single(entry.Cells);
        Assert.Single(entry.Cells[0].Tiers);
        var tier = entry.Cells[0].Tiers[0];
        Assert.Equal(2, tier.Layers.Count);
        Assert.NotNull(tier.Layers[0].Genome);
        Assert.NotNull(tier.Layers[1].Genome);
        Assert.Equal((byte)0x09, tier.Layers[0].Genome!.Ad);
        Assert.Equal((byte)0x0A, tier.Layers[1].Genome!.Ad);
        Assert.Equal(7f, tier.Layers[1].DetuneCents);
        Assert.Equal((byte)12, tier.Layers[1].LayerVol);
    }

    private static string CreateFakeNonPsidRelocExecutable(string dir)
    {
        string payload = new string('A', 140);
        if (OperatingSystem.IsWindows())
        {
            string cmdPath = Path.Combine(dir, "fake_gt2reloc.cmd");
            File.WriteAllText(cmdPath, $"@echo off\r\n> \"%~2\" <nul set /p=\"{payload}\"\r\nexit /b 0\r\n", Encoding.ASCII);
            return cmdPath;
        }

        string shPath = Path.Combine(dir, "fake_gt2reloc.sh");
        File.WriteAllText(shPath, $"#!/bin/sh\nprintf '%s' '{payload}' > \"$2\"\nexit 0\n", Encoding.ASCII);
        File.SetUnixFileMode(shPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shPath;
    }

    private static byte[] BuildSmfType0CMajor()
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
        midi.AddRange(Encoding.ASCII.GetBytes("MThd"));
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x01, 0x01, 0xE0]);
        midi.AddRange(Encoding.ASCII.GetBytes("MTrk"));
        int len = track.Count;
        midi.Add((byte)((len >> 24) & 0xFF));
        midi.Add((byte)((len >> 16) & 0xFF));
        midi.Add((byte)((len >> 8) & 0xFF));
        midi.Add((byte)(len & 0xFF));
        midi.AddRange(track);
        return midi.ToArray();
    }
}
