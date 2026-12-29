using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.Preview;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

[Collection("PreviewAudioService")]
public sealed class ProjectAudioSessionTests
{
    [Fact]
    public void ProjectAudioSession_TwoInstances_MaintainCompletelyIsolatedStateAndEvents()
    {
        PreviewAudioService.ResetInstrumentCustomizations();
        PreviewAudioService.ClearSidInstruments();

        var sessionA = new ProjectAudioSession();
        var sessionB = new ProjectAudioSession();

        int eventsA = 0;
        int eventsB = 0;
        int resetsA = 0;
        sessionA.InstrumentsCustomized += () => eventsA++;
        sessionB.InstrumentsCustomized += () => eventsB++;
        sessionA.InstrumentsReset += () => resetsA++;

        var customA = sessionA.Instruments.CreateCustomInstrument("SessionA_Lead");
        Assert.NotNull(customA);
        sessionA.Instruments.SetInstrumentWavetableSteps(customA!, [(0x41, 0x00), (0xFF, 0x01)]);
        sessionA.Instruments.SetVariantRule(customA.Id, new InstrumentVariantRule { GroupId = customA.Id, GroupName = "Lead" });
        sessionA.Instruments.SetCustomSpeedTable([(0x84, 0x05)]);
        int ftPtr = sessionA.Instruments.EnsureFilterTableEntry(is6581: false, cutoff: 0x70);
        Assert.True(ftPtr > 0);
        sessionA.Playback.SetPreviewTimeline([new PreviewNoteEvent(0.0, 0.5, 0, 60, 0x41, 0, customA.Id, customA.Name)], sidChipCount: 1);

        Assert.Single(sessionA.Instruments.LastSidInstruments);
        Assert.True(sessionA.Instruments.IsManualInstrumentMode);
        Assert.Single(sessionA.Playback.LastPreviewTimeline);
        Assert.Equal(1, sessionA.Playback.LastSidPreviewChipCount);
        Assert.True(eventsA > 0);

        // Session B and PreviewAudioService.DefaultSession remain untouched
        Assert.Empty(sessionB.Instruments.LastSidInstruments);
        Assert.False(sessionB.Instruments.IsManualInstrumentMode);
        Assert.Empty(sessionB.Instruments.GetCustomSpeedTable());
        Assert.Empty(sessionB.Instruments.GetCustomFilterTable());
        Assert.Empty(sessionB.Playback.LastPreviewTimeline);
        Assert.Equal(0, sessionB.Playback.LastSidPreviewChipCount);
        Assert.Equal(0, eventsB);

        Assert.Empty(PreviewAudioService.LastSidInstruments);
        Assert.Empty(PreviewAudioService.LastPreviewTimeline);

        // Baseline tracking & reset work independently on sessionA
        var edited = customA.Clone();
        edited.Ad = 0x55;
        sessionA.Instruments.MarkInstrumentCustomized(edited);
        Assert.True(sessionA.InstrumentArchive.IsInstrumentModifiedFromBaseline(customA.Id));
        Assert.True(sessionA.InstrumentArchive.ResetInstrumentToBaseline(customA.Id));
        Assert.False(sessionA.InstrumentArchive.IsInstrumentModifiedFromBaseline(customA.Id));

        sessionA.Instruments.ResetInstrumentCustomizations();
        Assert.Equal(1, resetsA);
        Assert.False(sessionA.Instruments.IsManualInstrumentMode);
    }

    [Fact]
    public void ConversionOptions_WithAndDeepClone_PreserveAllFieldsAndIsolateMutableCollections()
    {
        var orig = new ConversionOptions
        {
            MidiPath = "song.mid",
            SngPath = "song.sng",
            SongTitle = "Test Title",
            Author = "Tester",
            Copyright = "2026",
            TrackerTempo = 6,
            PatternLen = 32,
            ChannelPatternLens = [32, 16, 32],
            Accompany = AccompanimentMode.On,
            AccompanyStyle = "baroque",
            FidelityReport = true,
            Autotune = true,
            AutotuneAlways = true,
            AutotuneEffort = AutotuneEffort.Thorough,
            AutotuneIterations = 250,
            AutotuneSeed = 9999,
            SidModel = SidChipModel.Mos6581,
            SidModels = [SidChipModel.Mos6581, SidChipModel.Mos8580],
            NumSids = 2,
            Sid2Address = 0xD440,
            StereoStage = StereoStageMode.Spectral,
            ViceStereoPreviewMode = 2,
            MaxRamBytes = 16384,
            NoMasterVol = true,
            Multispeed = 2,
            Reverb = true,
            VoiceAlloc = VoiceAllocationMode.Poly,
            Brightness = 0.25,
            FilterRouting = FilterRoutingMode.Separate,
            AudibilityMode = AudibilityMode.Relaxed,
            Layering = false,
            Gt2RelocPath = "gt2reloc.exe",
            Zx02Path = "zx02.exe",
            Strophes = 3,
            VideoStandard = VideoStandard.Ntsc,
            Subtunes = [new SubtuneEntry { Name = "Sub0" }],
            StandaloneSong = new StandaloneSongSpec { Bpm = 140, Bars = 4 },
            MutableArrangement = new MutableArrangementData { Patterns = [new MutablePatternData { RowCount = 16 }] },
            CustomInstruments = new ProjectInstrumentsData { ManualInstrumentMode = true },
        };

        var cloned = orig.DeepClone() with { MidiPath = "other.mid" };

        Assert.Equal("other.mid", cloned.MidiPath);
        Assert.Equal(orig.SngPath, cloned.SngPath);
        Assert.Equal(orig.AutotuneEffort, cloned.AutotuneEffort);
        Assert.Equal(orig.AutotuneIterations, cloned.AutotuneIterations);
        Assert.Equal(orig.AutotuneSeed, cloned.AutotuneSeed);
        Assert.Equal(orig.Sid2Address, cloned.Sid2Address);
        Assert.Equal(orig.Gt2RelocPath, cloned.Gt2RelocPath);
        Assert.Equal(orig.Zx02Path, cloned.Zx02Path);
        Assert.Equal(orig.FidelityReport, cloned.FidelityReport);
        Assert.Equal(orig.ViceStereoPreviewMode, cloned.ViceStereoPreviewMode);
        Assert.Same(orig.CustomInstruments, cloned.CustomInstruments);

        // Mutating cloned arrays/objects does not leak back into orig
        cloned.ChannelPatternLens![0] = 64;
        cloned.SidModels![1] = SidChipModel.Mos6581;
        cloned.Subtunes![0].Name = "Changed";
        cloned.MutableArrangement!.Patterns[0].RowCount = 32;

        Assert.Equal(32, orig.ChannelPatternLens[0]);
        Assert.Equal(SidChipModel.Mos8580, orig.SidModels[1]);
        Assert.Equal("Sub0", orig.Subtunes[0].Name);
        Assert.Equal(16, orig.MutableArrangement.Patterns[0].RowCount);
    }

    [Fact]
    public void StatelessCoreServices_DoNotMutateDefaultPreviewAudioSession()
    {
        PreviewAudioService.ResetInstrumentCustomizations();
        PreviewAudioService.ClearSidInstruments();

        var customData = new ProjectInstrumentsData
        {
            ManualInstrumentMode = true,
            ManualAllowedIds = [1],
            Entries =
            [
                new ProjectInstrumentEntry
                {
                    Id = 1,
                    Baseline = new ProjectInstrumentSnapshot
                    {
                        Def = new InstrumentDef { Id = 1, Name = "StatelessInst", Ad = 0x1A, Sr = 0xA6, FirstWave = 0x41 },
                        Wavetable = [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0xFF, 0x01)],
                        Genome = new SidFontGenomeData { Ad = 0x1A, Sr = 0xA6, FirstWave = 0x41 },
                    },
                },
            ],
        };

        var instruments = new List<InstrumentDef>();
        var tables = new SongTables();
        var ids = ProjectInstrumentApplier.ApplyProjectInstrumentsToExport(
            instruments, tables, customData, is6581: false, standaloneMode: true, isImportedSng: false);

        Assert.Contains(1, ids);
        Assert.Single(instruments);
        Assert.Empty(PreviewAudioService.LastSidInstruments);
        Assert.False(PreviewAudioService.IsManualInstrumentMode);

        var overlay = new AutotuneResult
        {
            InstMap = new() { [(null, "0", null, null, null)] = 1 },
            Sections = [(0, 16)],
        };
        var hook = MixOptimizationRunner.CreateOverlayHook(overlay, tables, instruments);
        Assert.NotNull(hook);
        Assert.Null(PreviewAudioService.GetActiveMixOptimizationLayer());
        Assert.Null(PreviewAudioService.TryCreateActiveMixOverlayHook());
    }
}
