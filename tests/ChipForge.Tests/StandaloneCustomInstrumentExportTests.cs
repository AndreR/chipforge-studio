using ChipForge.Core;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

[Collection("PreviewAudioService")]
public sealed class StandaloneCustomInstrumentExportTests
{
    private static ProjectInstrumentEntry BuildCustomSynthEntry(
        int id,
        string name,
        byte ad,
        byte sr,
        byte gateTimer,
        byte firstWave,
        byte vibDelay,
        List<SidFontWtRow> wavetable,
        ushort ptInit = 0,
        byte ptAttTicks = 0,
        sbyte ptAttDelta = 0,
        byte ptLfoTicks = 0,
        byte ptLfoSpeed = 0,
        byte hasVib = 0,
        byte vibCmp = 0,
        byte vibShift = 0,
        SidFontFilterData? filter = null,
        string sourceKind = "free")
    {
        var def = new InstrumentDef
        {
            Id = id,
            Name = name,
            Ad = ad,
            Sr = sr,
            GateTimer = gateTimer,
            FirstWave = firstWave,
            VibDelay = vibDelay,
            IsPerNoteFilter = filter is { Enabled: > 0 },
        };

        var genome = new SidFontGenomeData
        {
            Ad = ad,
            Sr = sr,
            GateTimer = gateTimer,
            FirstWave = firstWave,
            HasVib = hasVib,
            VibDelay = vibDelay,
            VibCmp = vibCmp,
            VibShift = vibShift,
            PtInit = ptInit,
            PtAttTicks = ptAttTicks,
            PtAttDelta = ptAttDelta,
            PtLfoTicks = ptLfoTicks,
            PtLfoSpeed = ptLfoSpeed,
            MaxGateSec = 4.0f,
        };

        var snap = new ProjectInstrumentSnapshot
        {
            Def = def,
            Wavetable = wavetable,
            Genome = genome,
            Filter = filter ?? new SidFontFilterData(),
        };

        return new ProjectInstrumentEntry
        {
            Id = id,
            Provenance = new ProjectInstrumentProvenance { SourceKind = sourceKind },
            Baseline = snap,
            Current = snap.DeepClone(),
        };
    }

    [Fact]
    public void StandaloneScratch_CustomSynthInstrument_PreservesAdsrTablesAndGateTimer()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_p1_standalone_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string outSng = Path.Combine(tmpDir, "custom_standalone.sng");
        string fakeReloc = Path.Combine(tmpDir, "missing_gt2reloc.exe");

        try
        {
            // Choose Ad=0x29, Sr=0xF6 (S=0xF, A=2 < R=6) and GateTimer=0x84, FirstWave=0x41:
            // TablePruner's non-manual rewrite block would normally overwrite Ad -> 0x22,
            // GateTimer -> 0x02, and FirstWave -> 0xFF.
            var entry = BuildCustomSynthEntry(
                id: 3,
                name: "CustomPulseLead",
                ad: 0x29,
                sr: 0xF6,
                gateTimer: 0x84,
                firstWave: 0x41,
                vibDelay: 0x12,
                wavetable:
                [
                    new SidFontWtRow(0x41, 0x00),
                    new SidFontWtRow(0x21, 0x0C),
                    new SidFontWtRow(0xFF, 0x01),
                ],
                ptInit: 0x0640,
                ptAttTicks: 3,
                ptAttDelta: 12,
                ptLfoTicks: 5,
                ptLfoSpeed: 8,
                hasVib: 1,
                vibCmp: 6,
                vibShift: 5,
                filter: new SidFontFilterData
                {
                    Enabled = 1,
                    Mode = 0x10,
                    Cutoff = 0x70,
                    Res = 0x05,
                    VoiceMask = 0x07,
                    EnvStart = 0xB0,
                    EnvTicks = 4,
                    EnvStep = -12,
                });

            var customData = new ProjectInstrumentsData
            {
                ManualInstrumentMode = true,
                ManualAllowedIds = [3],
                Entries = [entry],
            };

            var opts = new ConversionOptions
            {
                SngPath = outSng,
                SongTitle = "Custom Standalone",
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                Multispeed = 1,
                Gt2RelocPath = fakeReloc,
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 120.0,
                    Bars = 2,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                },
                TrackerOverrides =
                [
                    new TrackerCellOverride { Channel = 0, Row = 0, Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 3 },
                    new TrackerCellOverride { Channel = 0, Row = 4, Note = Gt2Constants.NoteKeyOff },
                ],
                CustomInstruments = customData,
            };

            var res = new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(res.SngPath));

            var sng = SngReader.ReadFile(res.SngPath);
            // Must contain ONLY the custom instrument bank (remapped 3 -> 1), NOT the 71-patch GM bank
            var ins = Assert.Single(sng.Instruments);
            Assert.Equal("CustomPulseLead", ins.Name);
            Assert.Equal(0x29, ins.Ad);
            Assert.Equal(0xF6, ins.Sr);
            Assert.Equal(0x84, ins.GateTimer);
            Assert.Equal(0x41, ins.FirstWave);
            Assert.Equal(0x12, ins.VibDelay);

            Assert.True(ins.WtPtr >= 1);
            Assert.True(ins.PtPtr >= 1);
            Assert.True(ins.FtPtr >= 1);
            Assert.True(ins.StPtr >= 1);

            // Verify WTBL content at WtPtr
            int wt0 = ins.WtPtr - 1;
            Assert.Equal((0x41, 0x00), (sng.Tables.WtL[wt0], sng.Tables.WtR[wt0]));
            Assert.Equal((0x21, 0x0C), (sng.Tables.WtL[wt0 + 1], sng.Tables.WtR[wt0 + 1]));
            Assert.Equal((0xFF, (byte)ins.WtPtr), (sng.Tables.WtL[wt0 + 2], sng.Tables.WtR[wt0 + 2]));

            // Verify PTBL starts with init PW 0x0640 -> (0x86, 0x40)
            int pt0 = ins.PtPtr - 1;
            Assert.Equal((0x86, 0x40), (sng.Tables.PtL[pt0], sng.Tables.PtR[pt0]));

            // Verify FTBL starts with LP filter header (0x90, 0x57) and env start 0xB0
            int ft0 = ins.FtPtr - 1;
            Assert.Equal((0x90, 0x57), (sng.Tables.FtL[ft0], sng.Tables.FtR[ft0]));
            Assert.Equal((0x00, 0xB0), (sng.Tables.FtL[ft0 + 1], sng.Tables.FtR[ft0 + 1]));

            // Verify STBL vibrato row (0x86, 0x05)
            int st0 = ins.StPtr - 1;
            Assert.Equal((0x86, 0x05), (sng.Tables.StL[st0], sng.Tables.StR[st0]));
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void StandaloneMultiSubtune_CustomInstruments_PreservedAcrossSubtunes()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_p1_multisub_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string outSng = Path.Combine(tmpDir, "custom_multisub.sng");
        string fakeReloc = Path.Combine(tmpDir, "missing_gt2reloc.exe");

        try
        {
            var instLead = BuildCustomSynthEntry(
                id: 2,
                name: "SubLead",
                ad: 0x1A,
                sr: 0xF5,
                gateTimer: 0x83,
                firstWave: 0x21,
                vibDelay: 0x08,
                wavetable: [new SidFontWtRow(0x21, 0x00), new SidFontWtRow(0xFF, 0x00)],
                hasVib: 1,
                vibCmp: 4,
                vibShift: 4);

            var instBass = BuildCustomSynthEntry(
                id: 5,
                name: "SubBass",
                ad: 0x09,
                sr: 0xC4,
                gateTimer: 0x03,
                firstWave: 0x41,
                vibDelay: 0x00,
                wavetable: [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0xFF, 0x00)],
                ptInit: 0x0400);

            var spec0 = new StandaloneSongSpec { Bpm = 120.0, Bars = 2, TsNum = 4, TsDen = 4, RowsPerBeat = 4 };
            var spec1 = new StandaloneSongSpec { Bpm = 140.0, Bars = 2, TsNum = 4, TsDen = 4, RowsPerBeat = 4 };

            var opts = new ConversionOptions
            {
                SngPath = outSng,
                SongTitle = "Multi Sub Custom",
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                Multispeed = 1,
                Gt2RelocPath = fakeReloc,
                StandaloneSong = spec0,
                Subtunes =
                [
                    new SubtuneEntry
                    {
                        Name = "00 Main",
                        StandaloneSong = spec0,
                        TrackerOverrides =
                        [
                            new TrackerCellOverride { Channel = 0, Row = 0, Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 2 },
                        ],
                    },
                    new SubtuneEntry
                    {
                        Name = "01 Boss",
                        StandaloneSong = spec1,
                        TrackerOverrides =
                        [
                            new TrackerCellOverride { Channel = 0, Row = 0, Note = (byte)(Gt2Constants.NoteMin + 36), Inst = 5 },
                        ],
                    },
                ],
                CustomInstruments = new ProjectInstrumentsData
                {
                    ManualInstrumentMode = true,
                    ManualAllowedIds = [2, 5],
                    Entries = [instLead, instBass],
                },
            };

            var res = new ConversionPipeline().Convert(opts, _ => { }, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(res.SngPath));

            var sng0 = SngReader.ReadFile(res.SngPath, subtuneIndex: 0);
            Assert.Equal(2, sng0.SubtuneCount);
            Assert.Equal(2, sng0.Instruments.Count);

            var lead = sng0.Instruments[0];
            Assert.Equal("SubLead", lead.Name);
            Assert.Equal(0x1A, lead.Ad);
            Assert.Equal(0xF5, lead.Sr);
            Assert.Equal(0x83, lead.GateTimer);
            Assert.Equal(0x21, lead.FirstWave);
            Assert.True(lead.StPtr >= 1);

            var bass = sng0.Instruments[1];
            Assert.Equal("SubBass", bass.Name);
            Assert.Equal(0x09, bass.Ad);
            Assert.Equal(0xC4, bass.Sr);
            Assert.Equal(0x03, bass.GateTimer);
            Assert.Equal(0x41, bass.FirstWave);
            Assert.True(bass.PtPtr >= 1);

            var sng1 = SngReader.ReadFile(res.SngPath, subtuneIndex: 1);
            Assert.Equal(2, sng1.ExpandedRows[0][0].Inst);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void TablePruner_SparseInstrumentIds_AndLayeredRefs_DoesNotThrow()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([(byte)0x41, (byte)0xFF]);
        tables.WtR.AddRange([(byte)0x00, (byte)0x00]);
        tables.WtL.AddRange([(byte)0x21, (byte)0xFF]);
        tables.WtR.AddRange([(byte)0x00, (byte)0x00]);

        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 3,
                Name = "SparseLead",
                Ad = 0x29,
                Sr = 0xF6,
                GateTimer = 0x84,
                FirstWave = 0x41,
                WtPtr = 1,
                DualLayerInstId = 5,
                ExtraLayers = [new ExtraVoiceLayerSpec(5, CrossChip: false)],
            },
            new()
            {
                Id = 5,
                Name = "SparseLayerSub",
                Ad = 0x18,
                Sr = 0xC4,
                GateTimer = 0x82,
                FirstWave = 0x21,
                WtPtr = 3,
            },
        };

        var patterns = new List<List<TrackerRow>>
        {
            new()
            {
                new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 3 },
                new TrackerRow { Note = Gt2Constants.NoteRest },
            },
        };

        var (pInsts, pPats, pTables) = TablePruner.PruneUnusedInstrumentsAndTables(
            instruments, patterns, tables, multispeed: 1, manualInstrumentIds: new HashSet<int> { 3, 5 });

        Assert.Equal(2, pInsts.Count);
        Assert.Equal(1, pInsts[0].Id);
        Assert.Equal("SparseLead", pInsts[0].Name);
        Assert.Equal(2, pInsts[0].DualLayerInstId);
        Assert.NotNull(pInsts[0].ExtraLayers);
        Assert.Equal(2, pInsts[0].ExtraLayers![0].InstId);
        Assert.Equal(0x29, pInsts[0].Ad);
        Assert.Equal(0x84, pInsts[0].GateTimer);
        Assert.Equal(0x41, pInsts[0].FirstWave);

        Assert.Equal(2, pInsts[1].Id);
        Assert.Equal("SparseLayerSub", pInsts[1].Name);
        Assert.Equal(1, pPats[0][0].Inst);
        Assert.True(pTables.WtL.Count >= 4);
    }

    [Fact]
    public void TablePruner_SparseIds_DefaultInstFallbackPicksMinExistingId()
    {
        var tables = new SongTables();
        tables.WtL.AddRange([(byte)0x21, (byte)0xFF]);
        tables.WtR.AddRange([(byte)0x00, (byte)0x00]);

        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 4,
                Name = "OnlyInst4",
                Ad = 0x1A,
                Sr = 0xA6,
                GateTimer = 0x02,
                FirstWave = 0x21,
                WtPtr = 1,
            },
        };

        var patterns = new List<List<TrackerRow>>
        {
            new()
            {
                new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 0 },
                new TrackerRow { Note = Gt2Constants.NoteRest },
            },
        };

        var (pInsts, _, _) = TablePruner.PruneUnusedInstrumentsAndTables(instruments, patterns, tables, multispeed: 1);
        var kept = Assert.Single(pInsts);
        Assert.Equal(1, kept.Id);
        Assert.Equal("OnlyInst4", kept.Name);
    }

    [Fact]
    public void PreviewAudioService_HasExportableCustomInstruments_And_ProjectArchiveRoundTrip()
    {
        string tmpFile = Path.Combine(Path.GetTempPath(), $"cf_p1_proj_{Guid.NewGuid():N}.chipforge");
        PreviewAudioService.ResetInstrumentCustomizations();
        PreviewAudioService.ClearSidInstruments();
        try
        {
            Assert.False(PreviewAudioService.HasExportableCustomInstruments);

            var imported = PreviewAudioService.ImportInstrumentPatch(
                name: "ArchiveLead",
                ad: 0x27,
                sr: 0xD5,
                gateTimer: 0x83,
                firstWave: 0x41,
                vibDelay: 0x0A,
                wtSteps: [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0xFF, 0x01)],
                genome: new SidFontGenomeData { Ad = 0x27, Sr = 0xD5, GateTimer = 0x83, FirstWave = 0x41, PtInit = 0x0700, HasVib = 1, VibCmp = 4, VibShift = 5 },
                filter: new SidFontFilterData { Enabled = 1, Mode = 0x10, Cutoff = 0x80, Res = 0x30, VoiceMask = 0x07 });

            Assert.True(PreviewAudioService.HasExportableCustomInstruments);
            var exported = PreviewAudioService.ExportProjectInstruments();
            Assert.Single(exported.Entries);

            var proj = new ChipForgeProjectFile
            {
                Instruments = exported,
                Tracker = new ProjectTrackerData
                {
                    StandaloneSong = new StandaloneSongSpec { Bpm = 120.0, Bars = 4 },
                },
            };
            ProjectArchive.Save(tmpFile, proj);
            var loaded = ProjectArchive.Load(tmpFile);

            var opts = new ConversionOptions();
            ProjectArchive.ApplyToOptions(loaded, opts);
            var customIns = opts.CustomInstruments;
            Assert.NotNull(customIns);
            var entry = Assert.Single(customIns.Entries);
            Assert.NotNull(imported);
            Assert.Equal(imported.Id, entry.Id);
            Assert.Equal("ArchiveLead", entry.Effective!.Def.Name);
        }
        finally
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            if (File.Exists(tmpFile))
                File.Delete(tmpFile);
        }
    }

    private sealed class TestMixAutotuneHook(int mappedInstId, InstrumentDef? extraHookInst = null) : IAutotuneHook
    {
        public AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
        {
            if (extraHookInst is not null && !request.Instruments.Any(i => i.Id == extraHookInst.Id))
                request.Instruments.Add(extraHookInst.Clone());

            return new AutotuneResult
            {
                InstMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>
                {
                    [(null, "0", null, null, null)] = mappedInstId,
                },
                Sections = [(0, request.ActiveCleanEvents.Count > 0 ? Math.Max(1, request.ActiveCleanEvents.Max(e => e.R1)) : 1)],
            };
        }
    }

    [Fact]
    public void PipelineConvert_MidiWithAutotuneHookAndCustomInstruments_PreservesBoth()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_midi_hook_custom_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string tmpMidi = Path.Combine(tmpDir, "hook_custom.mid");
        string outSng = Path.Combine(tmpDir, "hook_custom.sng");
        string fakeReloc = Path.Combine(tmpDir, "missing_gt2reloc.exe");

        try
        {
            var midi = new List<byte>();
            midi.AddRange("MThd"u8);
            midi.AddRange([0, 0, 0, 6, 0, 1, 0, 2, 0x01, 0xE0]);
            midi.AddRange("MTrk"u8);
            byte[] t0 = [0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20, 0x00, 0xFF, 0x2F, 0x00];
            midi.AddRange([(byte)(t0.Length >> 24), (byte)(t0.Length >> 16), (byte)(t0.Length >> 8), (byte)t0.Length]);
            midi.AddRange(t0);
            midi.AddRange("MTrk"u8);
            byte[] t1 = [0x00, 0xC0, 0x00, 0x00, 0x90, 60, 100, 0x83, 0x60, 0x80, 60, 0x00, 0xFF, 0x2F, 0x00];
            midi.AddRange([(byte)(t1.Length >> 24), (byte)(t1.Length >> 16), (byte)(t1.Length >> 8), (byte)t1.Length]);
            midi.AddRange(t1);
            File.WriteAllBytes(tmpMidi, [.. midi]);

            var hookCombo = new InstrumentDef
            {
                Id = 72,
                Name = "MixHookCombo",
                Ad = 0x18,
                Sr = 0xE4,
                GateTimer = 0x02,
                FirstWave = 0x41,
                WtPtr = 1,
                IsSongLocalCombo = true,
            };

            var editedLead = BuildCustomSynthEntry(
                id: 3,
                name: "UserCustomLead",
                ad: 0x29,
                sr: 0xF6,
                gateTimer: 0x84,
                firstWave: 0x41,
                vibDelay: 0x10,
                wavetable: [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0xFF, 0x01)],
                sourceKind: "free");

            var customData = new ProjectInstrumentsData
            {
                ManualInstrumentMode = false,
                Entries = [editedLead],
            };

            var opts = new ConversionOptions
            {
                MidiPath = tmpMidi,
                SngPath = outSng,
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                Multispeed = 1,
                Accompany = AccompanimentMode.Off,
                Strophes = 1,
                Gt2RelocPath = fakeReloc,
                CustomInstruments = customData,
                TrackerOverrides =
                [
                    new TrackerCellOverride { Channel = 1, Row = 0, Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 3 },
                ],
            };

            var pipeline = new ConversionPipeline(autotuneHook: new TestMixAutotuneHook(72, hookCombo));
            var res = pipeline.Convert(opts, _ => { }, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(res.SngPath));

            var sng = SngReader.ReadFile(res.SngPath);
            Assert.Contains(sng.Instruments, i => i.Name == "MixHookCombo");
            var customIns = Assert.Single(sng.Instruments, i => i.Name == "UserCustomLead");
            Assert.Equal(0x29, customIns.Ad);
            Assert.Equal(0xF6, customIns.Sr);
            Assert.Equal(0x84, customIns.GateTimer);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void ApplyProjectInstrumentsToExport_EmptyManualBank_And_NonVibSpeedPtr_HandledCorrectly()
    {
        // Case A: ManualInstrumentMode=true with 0 entries must clear default bank in standalone export
        var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
        Assert.True(built.Instruments.Count > 1);
        var emptyManual = new ProjectInstrumentsData
        {
            ManualInstrumentMode = true,
            Entries = [],
        };
        PreviewAudioService.ApplyProjectInstrumentsToExport(
            built.Instruments, built.Tables, emptyManual, is6581: false, standaloneMode: true, isImportedSng: false);
        Assert.Empty(built.Instruments);
        Assert.Empty(built.Tables.WtL);

        // Case B: !isImportedSng standalone mode preserves valid non-vibrato StPtr into copied SpeedTable
        var entry = BuildCustomSynthEntry(
            id: 1,
            name: "SwingInst",
            ad: 0x09,
            sr: 0xC6,
            gateTimer: 0x02,
            firstWave: 0x21,
            vibDelay: 0x00,
            wavetable: [new SidFontWtRow(0x21, 0x00), new SidFontWtRow(0xFF, 0x00)],
            hasVib: 0);
        entry.Current!.Def.StPtr = 1;

        var withSwingSt = new ProjectInstrumentsData
        {
            ManualInstrumentMode = true,
            ManualAllowedIds = [1],
            Entries = [entry],
            SpeedTable = [new SidFontWtRow(0x08, 0x04)],
        };

        var instsB = new List<InstrumentDef>();
        var tablesB = new SongTables();
        PreviewAudioService.ApplyProjectInstrumentsToExport(
            instsB, tablesB, withSwingSt, is6581: false, standaloneMode: true, isImportedSng: false);

        var ins = Assert.Single(instsB);
        Assert.Equal(1, ins.StPtr);
        Assert.Single(tablesB.StL);
        Assert.Equal((byte)0x08, tablesB.StL[0]);
        Assert.Equal((byte)0x04, tablesB.StR[0]);
    }

    [Fact]
    public void ProjectArchive_ApplyToOptions_PreservesCustomInstruments_WhenOnlyTablesNonEmpty()
    {
        var projSpeedOnly = new ChipForgeProjectFile
        {
            Instruments = new ProjectInstrumentsData
            {
                ManualInstrumentMode = false,
                Entries = [],
                SpeedTable = [new SidFontWtRow(0x08, 0x04)],
            },
        };
        var optsSpeed = new ConversionOptions();
        ProjectArchive.ApplyToOptions(projSpeedOnly, optsSpeed);
        Assert.NotNull(optsSpeed.CustomInstruments);
        Assert.Single(optsSpeed.CustomInstruments!.SpeedTable!);

        var projFilterOnly = new ChipForgeProjectFile
        {
            Instruments = new ProjectInstrumentsData
            {
                ManualInstrumentMode = false,
                Entries = [],
                FilterTable = [new SidFontWtRow(0x90, 0x57), new SidFontWtRow(0x00, 0x60), new SidFontWtRow(0xFF, 0x00)],
            },
        };
        var optsFilter = new ConversionOptions();
        ProjectArchive.ApplyToOptions(projFilterOnly, optsFilter);
        Assert.NotNull(optsFilter.CustomInstruments);
        Assert.Equal(3, optsFilter.CustomInstruments!.FilterTable!.Count);
    }

    [Fact]
    public void RestoreProjectInstruments_PreservesTrackerSnapshotWhenAlreadyLoaded()
    {
        PreviewAudioService.ResetInstrumentCustomizations();
        PreviewAudioService.ClearSidInstruments();
        try
        {
            var imported = PreviewAudioService.ImportInstrumentPatch(
                name: "InitialLead",
                ad: 0x19,
                sr: 0xA6,
                gateTimer: 0x02,
                firstWave: 0x41,
                vibDelay: 0x00,
                wtSteps: [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0xFF, 0x00)],
                genome: new SidFontGenomeData { Ad = 0x19, Sr = 0xA6, GateTimer = 0x02, FirstWave = 0x41 },
                filter: new SidFontFilterData());

            Assert.NotNull(imported);
            var standaloneOpts = new ConversionOptions
            {
                NumSids = 1,
                SidModel = SidChipModel.Mos8580,
                StandaloneSong = new StandaloneSongSpec
                {
                    Bpm = 120,
                    Bars = 1,
                    TsNum = 4,
                    TsDen = 4,
                    RowsPerBeat = 4,
                },
                TrackerOverrides =
                [
                    new TrackerCellOverride { Channel = 0, Row = 0, Note = (byte)(Gt2Constants.NoteMin + 48), Inst = (byte)imported.Id },
                ],
            };
            PreviewAudioService.LoadSidPreview(standaloneOpts);
            Assert.NotNull(PreviewAudioService.LastTrackerSnapshot);

            var beforeUndo = PreviewAudioService.ExportProjectInstruments();
            var edited = imported.Clone();
            edited.Ad = 0x44;
            edited.Sr = 0x88;
            PreviewAudioService.MarkInstrumentCustomized(edited);

            PreviewAudioService.RestoreProjectInstruments(beforeUndo);
            Assert.NotNull(PreviewAudioService.LastTrackerSnapshot);
            var restoredIns = Assert.Single(PreviewAudioService.LastTrackerSnapshot!.Instruments);
            Assert.Equal((byte)0x19, restoredIns.Ad);
            Assert.Equal((byte)0xA6, restoredIns.Sr);
        }
        finally
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
        }
    }

    [Fact]
    public void RestoreProjectInstruments_PreservesDisabledFilterFtblAndVoiceMask_AndTableEnsureEdgeCases()
    {
        PreviewAudioService.ResetInstrumentCustomizations();
        PreviewAudioService.ClearSidInstruments();
        try
        {
            var imported = PreviewAudioService.ImportInstrumentPatch(
                name: "DisabledFiltInst",
                ad: 0x09,
                sr: 0xA6,
                gateTimer: 0x02,
                firstWave: 0x41,
                vibDelay: 0x00,
                wtSteps: [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0xFF, 0x00)],
                genome: new SidFontGenomeData { Ad = 0x09, Sr = 0xA6, GateTimer = 0x02, FirstWave = 0x41 },
                filter: new SidFontFilterData());

            var customFilt = new NativeFilterSpec
            {
                FiltEnabled = 0, // disabled, but with explicit multi-row FTBL + VoiceMask=0!
                FiltMode = Gt2Constants.FilterBpHp,
                FiltCutoff = 0x6A,
                FiltRes = 9,
                FiltVoiceMask = 0x00,
                FtLen = 2,
                FtLoop = 1,
            };
            unsafe
            {
                customFilt.FtL[0] = 0xE0;
                customFilt.FtR[0] = 0x90;
                customFilt.FtL[1] = 0x00;
                customFilt.FtR[1] = 0x6A;
            }
            PreviewAudioService.SetInstrumentFilter(imported!.Id, customFilt);

            var exported = PreviewAudioService.ExportProjectInstruments();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();

            PreviewAudioService.RestoreProjectInstruments(exported);
            // Untouched non-filter instrument must NOT get poisoned with all-zero _customFilters (must preserve default Cutoff=0x80, VoiceMask=0x07, Mode=FilterLp)
            var untouched = PreviewAudioService.ImportInstrumentPatch(
                name: "UntouchedNoFilt",
                ad: 0x09,
                sr: 0xA6,
                gateTimer: 0x02,
                firstWave: 0x41,
                vibDelay: 0x00,
                wtSteps: [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0xFF, 0x00)],
                genome: new SidFontGenomeData { Ad = 0x09, Sr = 0xA6, GateTimer = 0x02, FirstWave = 0x41 },
                filter: new SidFontFilterData());

            var exportedWithUntouched = PreviewAudioService.ExportProjectInstruments();
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
            PreviewAudioService.RestoreProjectInstruments(exportedWithUntouched);

            Assert.NotNull(untouched);
            var untouchedFilt = PreviewAudioService.GetInstrumentFilter(untouched.Id);
            Assert.Equal((byte)0, untouchedFilt.FiltEnabled);
            Assert.Equal(Gt2Constants.FilterLp, untouchedFilt.FiltMode);
            Assert.Equal((byte)0x80, untouchedFilt.FiltCutoff);
            Assert.Equal((byte)0x07, untouchedFilt.FiltVoiceMask);

            // RestoreProjectInstruments still preserves explicitly customized disabled filter (with VoiceMask=0 & FtRows)
            var restoredFilt = PreviewAudioService.GetInstrumentFilterData(imported.Id);
            Assert.Equal((byte)0, restoredFilt.Enabled);
            Assert.Equal(Gt2Constants.FilterBpHp, restoredFilt.Mode);
            Assert.Equal((byte)0x6A, restoredFilt.Cutoff);
            Assert.Equal((byte)9, restoredFilt.Res);
            Assert.Equal((byte)0x00, restoredFilt.VoiceMask);
            Assert.NotNull(restoredFilt.FtRows);
            Assert.Equal(2, restoredFilt.FtRows!.Count);
            Assert.Equal((sbyte)1, restoredFilt.FtLoop);

            // EnsureFilterTableEntry returns 0 when FTBL cannot fit 3 more rows AND does not enter custom mode on read-only miss
            var fullFt = new List<SidFontWtRow>();
            for (int i = 0; i < Gt2Constants.MaxTableRows - 1; i++)
                fullFt.Add(new SidFontWtRow(0x00, (byte)(i & 0xFF)));
            PreviewAudioService.RestoreProjectInstruments(new ProjectInstrumentsData { FilterTable = fullFt });
            Assert.Equal(0, PreviewAudioService.EnsureFilterTableEntry(false));
        }
        finally
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            PreviewAudioService.ClearSidInstruments();
        }
    }
}
