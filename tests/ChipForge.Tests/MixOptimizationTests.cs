using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class MixOptimizationTests : IDisposable
{
    private readonly string _tempDir;

    public MixOptimizationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_MixOptTests_{Guid.NewGuid():N}");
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
            // Ignore transient cleanup failures on Windows.
        }
    }

    [Fact]
    public unsafe void ThreeChipStringTrio_DynamicChipMasterVol_ZeroDowngrades()
    {
        var entries = new[]
        {
            MakeProgramEntry(
                prog: 40,
                name: "Violin",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.18f, layerVol: 15, baseS: 8, wave: 0x41, filter: MakeFilter(Gt2Constants.FilterLp, 0x38, 5)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.62f, layerVol: 15, baseS: 8, wave: 0x41))
                ]),
            MakeProgramEntry(
                prog: 41,
                name: "Viola",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.19f, layerVol: 9, baseS: 8, wave: 0x41, filter: MakeFilter(Gt2Constants.FilterLp, 0x48, 4)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.64f, layerVol: 9, baseS: 8, wave: 0x41))
                ]),
            MakeProgramEntry(
                prog: 42,
                name: "Cello",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.20f, layerVol: 5, baseS: 8, wave: 0x21, filter: MakeFilter(Gt2Constants.FilterLp, 0x58, 3)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.65f, layerVol: 5, baseS: 8, wave: 0x21))
                ]),
        };

        var stack = MakeStack(entries);
        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 40, r0: 0, r1: 8, pitch: 67, vel: 100, dyn: 0.9, isMelody: true),
            MakeEvent(id: 2, trk: 0, prog: 40, r0: 16, r1: 24, pitch: 69, vel: 100, dyn: 0.9, isMelody: true),
            MakeEvent(id: 3, trk: 1, prog: 41, r0: 0, r1: 8, pitch: 60, vel: 92, dyn: 0.85, isAccomp: true),
            MakeEvent(id: 4, trk: 1, prog: 41, r0: 16, r1: 24, pitch: 62, vel: 92, dyn: 0.85, isAccomp: true),
            MakeEvent(id: 5, trk: 2, prog: 42, r0: 0, r1: 8, pitch: 52, vel: 96, dyn: 0.85, isBass: true),
            MakeEvent(id: 6, trk: 2, prog: 42, r0: 16, r1: 24, pitch: 55, vel: 96, dyn: 0.85, isBass: true),
        };

        var request = new MixOptimizationRequest
        {
            ActiveCleanEvents = events,
            Instruments = [],
            Tables = new SongTables(),
            SecPerRow = 0.125,
            BarRows = 16,
            TotalRows = 32,
            NumSids = 3,
            SidModels = ["8580", "8580", "8580"],
            FilterRouting = "auto",
            Layering = true,
            SidFontStack = stack,
            EnableComboSuggestions = false,
            EnableSf2PostOptimization = false,
        };

        var result = SongMixPostOptimizer.Optimize(request, ct: TestContext.Current.CancellationToken);

        Assert.Single(result.ArrangementDecisions);
        var dec = result.ArrangementDecisions[0];

        Assert.Equal(SidFontTierKinds.Filtered1v, dec.TrackTiers[0]);
        Assert.Equal(SidFontTierKinds.Filtered1v, dec.TrackTiers[1]);
        Assert.Equal(SidFontTierKinds.Filtered1v, dec.TrackTiers[2]);
        Assert.Equal(0, result.Report.TierChanges);

        // Distributed across all 3 chips so each chip gets its own $D418 master volume.
        Assert.Equal(3, dec.TrackPrimaryChips.Values.Distinct().Count());
        Assert.All(dec.ChipVolMismatchLoss.Values, loss => Assert.Equal(0.0, loss, precision: 6));

        int chip0 = dec.TrackPrimaryChips[0];
        int chip1 = dec.TrackPrimaryChips[1];
        int chip2 = dec.TrackPrimaryChips[2];
        Assert.Equal((byte)15, dec.ChipMasterVols[chip0]);
        Assert.Equal((byte)9, dec.ChipMasterVols[chip1]);
        Assert.Equal((byte)5, dec.ChipMasterVols[chip2]);

        Assert.NotNull(result.AutotuneResult.ChipMasterVolTimeline);
        Assert.Equal((byte)9, result.AutotuneResult.ChipMasterVolTimeline![(chip1, 0)]);
        Assert.Equal((byte)5, result.AutotuneResult.ChipMasterVolTimeline[(chip2, 0)]);
    }

    [Fact]
    public void SharedChip_LayerVolConflict_DowngradesWhenLossExceedsThreshold()
    {
        var entryPrimary = MakeProgramEntry(
            prog: 80,
            name: "LeadSpike",
            cells:
            [
                MakeCell("mid", "long", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.20f, layerVol: 15, baseS: 0, wave: 0x41))
            ]);

        var entrySecondaryConflict = MakeProgramEntry(
            prog: 48,
            name: "StringsConflict",
            cells:
            [
                MakeCell("mid", "long", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.SameChip2v, voices: 2, loss: 0.24f, layerVol: 3, baseS: 8, wave: 0x21),
                    MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.255f, layerVol: 15, baseS: 8, wave: 0x21))
            ]);

        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 80, r0: 0, r1: 8, pitch: 64, vel: 127, dyn: 1.0, isMelody: true),
            MakeEvent(id: 2, trk: 0, prog: 80, r0: 16, r1: 24, pitch: 67, vel: 127, dyn: 1.0, isMelody: true),
            MakeEvent(id: 3, trk: 1, prog: 48, r0: 0, r1: 16, pitch: 55, vel: 80, dyn: 0.70, isAccomp: true),
            MakeEvent(id: 4, trk: 1, prog: 48, r0: 16, r1: 32, pitch: 57, vel: 80, dyn: 0.70, isAccomp: true),
        };

        var phrases = PhraseSegmenter.SegmentPhrases(events, totalRows: 32, barRows: 16, secPerRow: 0.125);
        var stackConflict = MakeStack([entryPrimary, entrySecondaryConflict]);
        var analysesConflict = ArrangementTrellisOptimizer.AnalyzeTrackAmbitusAndCoherence(
            events, 0.125, stackConflict, numSids: 1, chipModels: ["8580"], filterAllowed: true, multispeed: 1)
            .ToDictionary(a => a.TrackIndex);

        var resConflict = ArrangementTrellisOptimizer.OptimizeArrangement(
            phrases, analysesConflict, [], new SongTables(), stackConflict,
            numSids: 1, chipModels: ["8580"], filterAllowed: true, layering: true, multispeed: 1);

        Assert.Single(resConflict.PhraseDecisions);
        var decConflict = resConflict.PhraseDecisions[0];
        // $D418 compensation loss against primary BaseS=0 attack spike exceeds SameChip2v gain -> downgrades to 1V.
        Assert.Equal(SidFontTierKinds.Dry1v, decConflict.TrackTiers[1]);
        Assert.Equal((byte)15, decConflict.ChipMasterVols[0]);

        // Contrast: without LayerVol conflict (LayerVol=15 on SameChip2v), the trellis retains SameChip2v.
        var entrySecondaryMatched = MakeProgramEntry(
            prog: 48,
            name: "StringsMatched",
            cells:
            [
                MakeCell("mid", "long", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.SameChip2v, voices: 2, loss: 0.24f, layerVol: 15, baseS: 8, wave: 0x21),
                    MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.255f, layerVol: 15, baseS: 8, wave: 0x21))
            ]);
        var stackMatched = MakeStack([entryPrimary, entrySecondaryMatched]);
        var analysesMatched = ArrangementTrellisOptimizer.AnalyzeTrackAmbitusAndCoherence(
            events, 0.125, stackMatched, numSids: 1, chipModels: ["8580"], filterAllowed: true, multispeed: 1)
            .ToDictionary(a => a.TrackIndex);

        var resMatched = ArrangementTrellisOptimizer.OptimizeArrangement(
            phrases, analysesMatched, [], new SongTables(), stackMatched,
            numSids: 1, chipModels: ["8580"], filterAllowed: true, layering: true, multispeed: 1);

        Assert.Equal(SidFontTierKinds.SameChip2v, resMatched.PhraseDecisions[0].TrackTiers[1]);
    }

    [Fact]
    public void PhraseHysteresis_PreventsMidBarTierFlicker()
    {
        var leadEntry = MakeProgramEntry(
            prog: 48,
            name: "LeadStrings",
            cells:
            [
                MakeCell("mid", "short", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.CrossSid3v, voices: 3, loss: 0.14f, layerVol: 15, baseS: 8, wave: 0x41),
                    MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.26f, layerVol: 15, baseS: 8, wave: 0x41)),
                MakeCell("mid", "long", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.CrossSid3v, voices: 3, loss: 0.14f, layerVol: 15, baseS: 8, wave: 0x41),
                    MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.26f, layerVol: 15, baseS: 8, wave: 0x41)),
            ]);
        var padEntry = MakeProgramEntry(
            prog: 89,
            name: "PadWarm",
            cells:
            [
                MakeCell("mid", "long", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.22f, layerVol: 15, baseS: 8, wave: 0x11))
            ]);

        // 6-bar song (barRows = 16):
        // Bars 0..3 (rows 0..64): Track 0 plays steady 2 notes/bar, with a brief 1-bar density spike in Bar 2 (rows 32..47).
        // Bars 4..5 (rows 64..96): Track 0 continues alongside Track 1.
        var events = new List<QuantizedEvent>();
        int nextId = 1;
        // Bar 0 & Bar 1
        events.Add(MakeEvent(nextId++, trk: 0, prog: 48, r0: 0, r1: 8, pitch: 60, isMelody: true));
        events.Add(MakeEvent(nextId++, trk: 0, prog: 48, r0: 8, r1: 16, pitch: 62, isMelody: true));
        events.Add(MakeEvent(nextId++, trk: 0, prog: 48, r0: 16, r1: 24, pitch: 64, isMelody: true));
        events.Add(MakeEvent(nextId++, trk: 0, prog: 48, r0: 24, r1: 32, pitch: 65, isMelody: true));
        // Bar 2: brief 1-bar density spike (12 rapid attacks)
        for (int i = 0; i < 12; i++)
            events.Add(MakeEvent(nextId++, trk: 0, prog: 48, r0: 32 + i, r1: 33 + i, pitch: 67 + (i % 4), isMelody: true));
        // Bar 3
        events.Add(MakeEvent(nextId++, trk: 0, prog: 48, r0: 48, r1: 56, pitch: 64, isMelody: true));
        events.Add(MakeEvent(nextId++, trk: 0, prog: 48, r0: 56, r1: 64, pitch: 62, isMelody: true));
        // Bars 4..5: Track 0 + Track 1
        events.Add(MakeEvent(nextId++, trk: 0, prog: 48, r0: 64, r1: 72, pitch: 60, isMelody: true));
        events.Add(MakeEvent(nextId++, trk: 0, prog: 48, r0: 80, r1: 88, pitch: 60, isMelody: true));
        events.Add(MakeEvent(nextId++, trk: 1, prog: 89, r0: 64, r1: 80, pitch: 48, isAccomp: true));
        events.Add(MakeEvent(nextId++, trk: 1, prog: 89, r0: 80, r1: 96, pitch: 48, isAccomp: true));

        const int barRows = 16;
        var phrases = PhraseSegmenter.SegmentPhrases(events, totalRows: 96, barRows: barRows, secPerRow: 0.125);

        // Bar-aligned >= 2 bars per phrase; the 1-bar spike in Bar 2 is absorbed without splitting a 1-bar phrase.
        Assert.Equal(2, phrases.Count);
        Assert.Equal(0, phrases[0].StartRow);
        Assert.Equal(64, phrases[0].EndRow);
        Assert.All(phrases, p => Assert.True(p.EndRow - p.StartRow >= 2 * barRows));

        var stack = MakeStack([leadEntry, padEntry]);
        var analyses = ArrangementTrellisOptimizer.AnalyzeTrackAmbitusAndCoherence(
            events, 0.125, stack, numSids: 3, chipModels: ["8580", "8580", "8580"], filterAllowed: true, multispeed: 1)
            .ToDictionary(a => a.TrackIndex);

        var trellis = ArrangementTrellisOptimizer.OptimizeArrangement(
            phrases, analyses, [], new SongTables(), stack,
            numSids: 3, chipModels: ["8580", "8580", "8580"], filterAllowed: true, layering: true, multispeed: 1);

        Assert.Equal(2, trellis.PhraseDecisions.Count);
        Assert.Equal(0, trellis.TierChanges);
        Assert.All(trellis.PhraseDecisions, d => Assert.Equal(SidFontTierKinds.CrossSid3v, d.TrackTiers[0]));
    }

    [Fact]
    public unsafe void LoudnessWeightedFilterEscalation_QuietVoiceYieldsToDryTwin()
    {
        var leadEntry = MakeProgramEntry(
            prog: 81,
            name: "LoudLead",
            cells:
            [
                MakeCell("mid", "long", "hard", "retrigger",
                    MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.18f, layerVol: 15, baseS: 10, wave: 0x21,
                        filter: MakeFilter(Gt2Constants.FilterLp, 0x18, 6)),
                    MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.65f, layerVol: 15, baseS: 10, wave: 0x21))
            ]);

        var padEntry = MakeProgramEntry(
            prog: 89,
            name: "QuietPad",
            cells:
            [
                MakeCell("mid", "long", "soft", "retrigger",
                    MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.22f, layerVol: 15, baseS: 12, wave: 0x41,
                        filter: MakeFilter(Gt2Constants.FilterBp, 0x50, 4)),
                    MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.42f, layerVol: 15, baseS: 12, wave: 0x41))
            ]);

        var stack = MakeStack([leadEntry, padEntry]);

        // Phrase 0 (bars 0..1): quiet pad solo (holds Filtered1v entering Phrase 1).
        // Phrase 1 (bars 2..3): loud foreground lead collides with quiet pad on 1-SID with incompatible $D417 filters.
        var padPhrase0Ev = MakeEvent(id: 1, trk: 1, prog: 89, r0: 0, r1: 12, pitch: 57, vel: 42, dyn: 0.35, isAccomp: true);
        var padPhrase0Ev2 = MakeEvent(id: 2, trk: 1, prog: 89, r0: 16, r1: 28, pitch: 57, vel: 42, dyn: 0.35, isAccomp: true);
        var leadPhrase1Ev = MakeEvent(id: 3, trk: 0, prog: 81, r0: 32, r1: 44, pitch: 64, vel: 118, dyn: 1.0, isMelody: true);
        var leadPhrase1Ev2 = MakeEvent(id: 4, trk: 0, prog: 81, r0: 48, r1: 60, pitch: 67, vel: 118, dyn: 1.0, isMelody: true);
        var padPhrase1Ev = MakeEvent(id: 5, trk: 1, prog: 89, r0: 32, r1: 44, pitch: 57, vel: 42, dyn: 0.35, isAccomp: true);
        var padPhrase1Ev2 = MakeEvent(id: 6, trk: 1, prog: 89, r0: 48, r1: 60, pitch: 57, vel: 42, dyn: 0.35, isAccomp: true);

        var result = SongMixPostOptimizer.Optimize(new MixOptimizationRequest
        {
            ActiveCleanEvents = [padPhrase0Ev, padPhrase0Ev2, leadPhrase1Ev, leadPhrase1Ev2, padPhrase1Ev, padPhrase1Ev2],
            Instruments = [],
            Tables = new SongTables(),
            SecPerRow = 0.125,
            BarRows = 16,
            TotalRows = 64,
            NumSids = 1,
            SidModels = ["8580"],
            FilterRouting = "auto",
            Layering = false,
            SidFontStack = stack,
            EnableComboSuggestions = false,
            EnableSf2PostOptimization = false,
        }, ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ArrangementDecisions.Count);
        var collidingDec = result.ArrangementDecisions[1];
        var chipFilter = collidingDec.ChipFilters[0];

        Assert.Equal(ChipFilterPolicy.ExclusiveOwnerPlusDryTwins, chipFilter.Policy);
        Assert.Equal(0, chipFilter.OwnerTrackIndex);
        Assert.Equal(Gt2Constants.FilterLp, (byte)(chipFilter.FilterSpec.FiltMode & 0xF0));
        Assert.Equal((byte)0x18, chipFilter.FilterSpec.FiltCutoff);
        Assert.Contains(1, chipFilter.DryTwinTrackIndices);
        Assert.True(result.Report.ResolvedFilterConflicts >= 1);

        Assert.NotNull(result.AutotuneResult.EventInstMap);
        Assert.NotNull(result.AutotuneResult.DryTwinMap);

        int padInstId = result.AutotuneResult.EventInstMap![padPhrase1Ev.Id];
        Assert.True(result.AutotuneResult.DryTwinMap!.TryGetValue(padInstId, out var dryTwin));
        Assert.InRange(dryTwin.DryInstId, 1, result.Instruments.Count);

        var dryInst = result.Instruments[dryTwin.DryInstId - 1];
        Assert.False(dryInst.IsPerNoteFilter);
        Assert.Equal(SidFontTierKinds.Dry1v, dryInst.SidFontTierKind);
    }

    [Fact]
    public unsafe void SubVariantCoherence_And_DurationOverrunGuard()
    {
        // Track 0: narrow ambitus (MIDI 50..54, 4 semitones) crossing low (<52) / mid (52..69) register boundary
        // with incompatible waveform families (Saw 0x21 vs Pulse 0x41).
        var entryCoherence = MakeProgramEntry(
            prog: 40,
            name: "ViolinSeam",
            cells:
            [
                MakeCell("low", "long", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.25f, layerVol: 15, baseS: 8, wave: 0x21)),
                MakeCell("mid", "long", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.26f, layerVol: 15, baseS: 8, wave: 0x41)),
            ]);

        // Track 1: only has a 'short' cell (tested at 0.35s) with VibDelay > 0, while holding a note for 2.40s.
        var vibGenome = MakeGenome(ad: 0x09, sr: 0x97, wave: 0x41, vibDelay: 8, hasVib: 1, vibCmp: 4, vibShift: 4);
        var entryShortOnly = MakeProgramEntry(
            prog: 41,
            name: "ViolaShortOnly",
            cells:
            [
                MakeCell("mid", "short", "mid", "retrigger",
                    new SidFontTier
                    {
                        Kind = SidFontTierKinds.Dry1v,
                        Voices = 1,
                        Chips = ["8580"],
                        NeedsFilter = false,
                        Loss = 0.24f,
                        Layers = [SidFontLayer.FromNative(in vibGenome, default, "8580", layerVol: 15)],
                    }),
            ]);

        var stack = MakeStack([entryCoherence, entryShortOnly]);
        const double secPerRow = 0.10;

        var events = new List<QuantizedEvent>
        {
            // Track 0: 8 rows = 0.80s ("long")
            MakeEvent(id: 1, trk: 0, prog: 40, r0: 0, r1: 8, pitch: 50),
            MakeEvent(id: 2, trk: 0, prog: 40, r0: 8, r1: 16, pitch: 54),
            // Track 1: median duration = 0.30s ("short"), max duration = 2.40s (24 rows)
            MakeEvent(id: 3, trk: 1, prog: 41, r0: 0, r1: 3, pitch: 60),
            MakeEvent(id: 4, trk: 1, prog: 41, r0: 4, r1: 7, pitch: 60),
            MakeEvent(id: 5, trk: 1, prog: 41, r0: 8, r1: 11, pitch: 60),
            MakeEvent(id: 6, trk: 1, prog: 41, r0: 12, r1: 36, pitch: 60),
        };

        var analyses = ArrangementTrellisOptimizer.AnalyzeTrackAmbitusAndCoherence(
            events, secPerRow, stack, numSids: 1, chipModels: ["8580"], filterAllowed: true, multispeed: 1);

        Assert.Equal(2, analyses.Count);

        var trk0 = analyses.Single(a => a.TrackIndex == 0);
        Assert.True(trk0.UnifyToSingleCell);
        Assert.True(trk0.CollapsedSubVariantCount > 0);
        Assert.True(trk0.HasTimbralDiscontinuity);
        Assert.True(trk0.NeedsSeamPolish);

        var trk1 = analyses.Single(a => a.TrackIndex == 1);
        Assert.Equal(0.35, trk1.CellTestedGateSec, precision: 3);
        Assert.True(trk1.NeedsLongGateCheck);
        Assert.True(trk1.TargetMaxGateSec >= 2.0);
        Assert.True(trk1.HasLateTailModulation);
    }

    [Fact]
    public void ComboSuggestionAnalyzer_DetectsHighOverlapUnderVoicePressure()
    {
        var events = new List<QuantizedEvent>();
        int nextId = 1;

        // Track 0 (GM 0 Piano): 10 note-ons across rows 0..37
        for (int i = 0; i < 10; i++)
            events.Add(MakeEvent(nextId++, trk: 0, prog: 0, r0: i * 4, r1: i * 4 + 2, pitch: 60 + (i % 3)));

        // Track 1 (GM 48 Strings): 8 simultaneous note-ons with Track 0 (80% >= 70% overlap)
        for (int i = 0; i < 8; i++)
            events.Add(MakeEvent(nextId++, trk: 1, prog: 48, r0: i * 4, r1: i * 4 + 2, pitch: 64 + (i % 3)));

        // Track 2 & Track 3: concurrent at rows 8..9 (4 voices on 1-SID -> under pressure),
        // with staggered onsets and low total overlap (< 55%) so they are not merged into Track 0+1.
        events.Add(MakeEvent(nextId++, trk: 2, prog: 33, r0: 2, r1: 10, pitch: 40, isBass: true));
        events.Add(MakeEvent(nextId++, trk: 2, prog: 33, r0: 42, r1: 50, pitch: 40, isBass: true));
        events.Add(MakeEvent(nextId++, trk: 3, prog: 73, r0: 6, r1: 10, pitch: 76, isMelody: true));
        events.Add(MakeEvent(nextId++, trk: 3, prog: 73, r0: 54, r1: 66, pitch: 76, isMelody: true));

        var phrases = PhraseSegmenter.SegmentPhrases(events, totalRows: 66, barRows: 16, secPerRow: 0.125);
        var suggestions = ComboSuggestionAnalyzer.Analyze(events, phrases, numSids: 1);

        var suggestion = Assert.Single(suggestions);
        Assert.True(suggestion.EstimatedVoiceSavings >= 1);
        Assert.Equal([0, 1], suggestion.TrackIndices);
        Assert.Equal([0, 48], suggestion.GmPrograms);
    }

    [Fact]
    public unsafe void CustomSidFontExporter_CreatesAndUpdatesValidArchive()
    {
        string sidFontPath = Path.Combine(_tempDir, "song_combos.sidfont");
        var tables = new SongTables();
        var emitter = new TableEmitter(tables);
        var instruments = new List<InstrumentDef>();

        var g1 = MakeGenome(ad: 0x19, sr: 0xA6, wave: 0x41, ptInit: 0x0600);
        var f1 = MakeFilter(Gt2Constants.FilterLp, cutoff: 0x48, res: 5);
        int id1 = GenomeTables.ExportGenomeAsInstrument(
            instruments, tables, emitter, in g1, "Piano+Strings",
            baseProg: null, isPerc: false, perNoteFilter: f1, is6581: false, midiPitch: 60)!.Value;

        var inst1 = instruments[id1 - 1];
        inst1.IsSongLocalCombo = true;
        inst1.PrimaryLayerVol = 13;
        inst1.SidFontTierKind = SidFontTierKinds.Filtered1v;
        inst1.SidFontCellKey = "mid/long/mid/retrigger";

        var exported1 = CustomSidFontExporter.ExportInstrumentToCustomSidFont(
            sidFontPath, inst1, tables, sidModel: "8580", multispeed: 1,
            comboProgs: [48, 0], entryName: "Piano+Strings");

        Assert.True(File.Exists(sidFontPath));

        var loaded1 = SidFontArchive.Load(sidFontPath);
        Assert.Equal(2, loaded1.Manifest.FormatVersion);
        var loadedEntry1 = Assert.Single(loaded1.Bank.Entries);
        Assert.Equal(exported1.Id, loadedEntry1.Id);
        Assert.Equal(SidFontCategories.Combo, loadedEntry1.Category);
        Assert.NotNull(loadedEntry1.ComboLayers);
        Assert.Equal([0, 48], loadedEntry1.ComboLayers!.Select(l => l.Program).ToArray());

        var loadedCell1 = Assert.Single(loadedEntry1.Cells);
        Assert.Equal("mid/long/mid/retrigger", SidFontCellKey.Format(loadedCell1.Register, loadedCell1.Duration, loadedCell1.VelocityBand, loadedCell1.Articulation));
        var loadedTier1 = Assert.Single(loadedCell1.Tiers);
        Assert.Equal(SidFontTierKinds.Filtered1v, loadedTier1.Kind);
        Assert.True(loadedTier1.NeedsFilter);
        var loadedLayer1 = Assert.Single(loadedTier1.Layers);
        Assert.Equal((byte)13, loadedLayer1.LayerVol);

        var rg1 = loadedLayer1.ResolveGenome();
        var rf1 = loadedLayer1.ResolveFilter();
        Assert.Equal((byte)0x19, rg1.Ad);
        Assert.Equal((byte)0xA6, rg1.Sr);
        Assert.Equal((ushort)0x0600, rg1.PtInit);
        Assert.Equal(Gt2Constants.FilterLp, (byte)(rf1.FiltMode & 0xF0));
        Assert.Equal((byte)0x48, rf1.FiltCutoff);
        Assert.Equal((byte)5, (byte)(rf1.FiltRes & 0x0F));

        // Second export updates the existing entry cleanly without duplicating it.
        var g2 = MakeGenome(ad: 0x2A, sr: 0xB8, wave: 0x41, ptInit: 0x0720);
        var f2 = MakeFilter(Gt2Constants.FilterLp, cutoff: 0x64, res: 7);
        int id2 = GenomeTables.ExportGenomeAsInstrument(
            instruments, tables, emitter, in g2, "Piano+Strings",
            baseProg: null, isPerc: false, perNoteFilter: f2, is6581: false, midiPitch: 60)!.Value;

        var inst2 = instruments[id2 - 1];
        inst2.IsSongLocalCombo = true;
        inst2.PrimaryLayerVol = 11;
        inst2.SidFontTierKind = SidFontTierKinds.Filtered1v;
        inst2.SidFontCellKey = "mid/long/mid/retrigger";

        CustomSidFontExporter.ExportInstrumentToCustomSidFont(
            sidFontPath, inst2, tables, sidModel: "8580", multispeed: 1,
            comboProgs: [0, 48], entryName: "Piano+Strings");

        var loaded2 = SidFontArchive.Load(sidFontPath);
        var loadedEntry2 = Assert.Single(loaded2.Bank.Entries);
        Assert.Equal(exported1.Id, loadedEntry2.Id);

        var loadedLayer2 = loadedEntry2.Cells[0].Tiers[0].Layers[0];
        Assert.Equal((byte)11, loadedLayer2.LayerVol);
        var rg2 = loadedLayer2.ResolveGenome();
        var rf2 = loadedLayer2.ResolveFilter();
        Assert.Equal((byte)0x2A, rg2.Ad);
        Assert.Equal((byte)0xB8, rg2.Sr);
        Assert.Equal((ushort)0x0720, rg2.PtInit);
        Assert.Equal((byte)0x64, rf2.FiltCutoff);
        Assert.Equal((byte)7, (byte)(rf2.FiltRes & 0x0F));
    }

    [Fact]
    public void ProjectArchive_NonDestructiveMixOptimizationOverlay_Roundtrip()
    {
        var baselineSnap = new ProjectInstrumentSnapshot
        {
            Def = new InstrumentDef
            {
                Id = 1,
                Name = "Baseline Lead",
                Ad = 0x09,
                Sr = 0x86,
                FirstWave = 0x09,
                BaseProg = 81,
                PrimaryLayerVol = 15,
                IsPerNoteFilter = true,
                SidFontEntryId = "gm:081",
                SidFontCellKey = "mid/long/mid/retrigger",
                SidFontTierKind = SidFontTierKinds.Filtered1v,
            },
            Wavetable = [new SidFontWtRow(0x21, 0x00), new SidFontWtRow(0xFF, 0x00)],
            Genome = new SidFontGenomeData
            {
                Ad = 0x09,
                Sr = 0x86,
                WtRows = [new SidFontWtRow(0x21, 0x00)],
            },
            Filter = new SidFontFilterData
            {
                Enabled = 1,
                Mode = Gt2Constants.FilterLp,
                Cutoff = 0x40,
                Res = 4,
                VoiceMask = 0x07,
            },
        };

        var modifiedSnap = baselineSnap.DeepClone();
        modifiedSnap.Def.Name = "Polished Lead";
        modifiedSnap.Def.Ad = 0x1A;
        modifiedSnap.Def.Sr = 0x97;
        modifiedSnap.Def.SidFontTierKind = SidFontTierKinds.CrossSid2v;
        modifiedSnap = modifiedSnap with
        {
            Genome = modifiedSnap.Genome with { Ad = 0x1A, Sr = 0x97 },
            Filter = modifiedSnap.Filter with { Cutoff = 0x54, Res = 6 },
        };

        var comboSuggestion = new ComboInstrumentSuggestion
        {
            SuggestionId = "combo_0-1_0_48",
            TrackIndices = [0, 1],
            GmPrograms = [0, 48],
            Label = "Acoustic Grand Piano + String Ensemble 1",
            Reason = "80% rhythmic overlap under voice pressure (saves 1 voice).",
            EstimatedVoiceSavings = 1,
            EstimatedLossGain = 0.155,
            IsApplied = true,
            BuiltInstrumentId = 2,
        };

        var overlay = new ProjectMixOptimizationLayer
        {
            IsActive = true,
            AppliedUtc = "2026-12-09T12:00:00.0000000Z",
            Effort = "standard",
            PhraseDecisions =
            [
                new ProjectMixPhraseDecision
                {
                    StartRow = 0,
                    EndRow = 32,
                    TrackTiers = new Dictionary<int, string>
                    {
                        [0] = SidFontTierKinds.CrossSid2v,
                        [1] = SidFontTierKinds.Dry1v,
                    },
                    ChipFtPtrs = new Dictionary<int, int>
                    {
                        [0] = 3,
                        [1] = 7,
                    },
                    ChipMasterVols = new Dictionary<int, byte>
                    {
                        [0] = 15,
                        [1] = 11,
                    },
                },
            ],
            Report = new MixOptimizationReport
            {
                RanWithSf2 = true,
                ElapsedSeconds = 1.425,
                ResolvedFilterConflicts = 2,
                ChipVolumeAdjustments = 1,
                TierChanges = 1,
                UnifiedSubVariants = 3,
                BeforeMixLoss = 0.7421,
                AfterMixLoss = 0.3812,
                ComboSuggestions = [comboSuggestion],
                SummaryLines = ["Resolved 2 filter conflicts", "Unified 3 sub-variants"],
            },
        };

        var project = new ChipForgeProjectFile
        {
            Manifest = new ProjectManifest
            {
                SongTitle = "Overlay Roundtrip",
                Hardware = new ProjectHardwareSpec { NumSids = 2, SidModels = ["8580", "8580"] },
            },
            Instruments = new ProjectInstrumentsData
            {
                Entries =
                [
                    new ProjectInstrumentEntry
                    {
                        Id = 1,
                        Provenance = new ProjectInstrumentProvenance
                        {
                            SourceKind = "sidfont",
                            Info = "gm:081",
                            ImportedUtc = "2026-12-09T11:55:00.0000000Z",
                        },
                        Baseline = baselineSnap,
                        Current = modifiedSnap,
                    },
                ],
            },
            Arrangement = new ProjectArrangementData
            {
                MixOptimization = overlay,
            },
        };

        string archivePath = Path.Combine(_tempDir, "overlay_roundtrip.chipforge");
        ProjectArchive.Save(archivePath, project);

        var loaded = ProjectArchive.Load(archivePath);

        var loadedEntry = Assert.Single(loaded.Instruments.Entries);
        Assert.True(loadedEntry.IsModified);
        Assert.True(loadedEntry.Baseline.ValueEquals(baselineSnap));
        Assert.NotNull(loadedEntry.Current);
        Assert.True(loadedEntry.Current!.ValueEquals(modifiedSnap));
        Assert.False(loadedEntry.Baseline.ValueEquals(loadedEntry.Current));

        var loadedOverlay = loaded.Arrangement.MixOptimization;
        Assert.NotNull(loadedOverlay);
        Assert.True(loadedOverlay!.IsActive);
        Assert.Equal(overlay.AppliedUtc, loadedOverlay.AppliedUtc);
        Assert.Equal(overlay.Effort, loadedOverlay.Effort);

        var loadedPhrase = Assert.Single(loadedOverlay.PhraseDecisions);
        Assert.Equal(0, loadedPhrase.StartRow);
        Assert.Equal(32, loadedPhrase.EndRow);
        Assert.Equal(SidFontTierKinds.CrossSid2v, loadedPhrase.TrackTiers[0]);
        Assert.Equal(SidFontTierKinds.Dry1v, loadedPhrase.TrackTiers[1]);
        Assert.Equal(3, loadedPhrase.ChipFtPtrs[0]);
        Assert.Equal(7, loadedPhrase.ChipFtPtrs[1]);
        Assert.Equal((byte)15, loadedPhrase.ChipMasterVols[0]);
        Assert.Equal((byte)11, loadedPhrase.ChipMasterVols[1]);

        var loadedReport = loadedOverlay.Report;
        Assert.NotNull(loadedReport);
        Assert.True(loadedReport!.RanWithSf2);
        Assert.Equal(1.425, loadedReport.ElapsedSeconds, precision: 6);
        Assert.Equal(2, loadedReport.ResolvedFilterConflicts);
        Assert.Equal(1, loadedReport.ChipVolumeAdjustments);
        Assert.Equal(1, loadedReport.TierChanges);
        Assert.Equal(3, loadedReport.UnifiedSubVariants);
        Assert.Equal(0.7421, loadedReport.BeforeMixLoss, precision: 6);
        Assert.Equal(0.3812, loadedReport.AfterMixLoss, precision: 6);
        Assert.Equal(overlay.Report.SummaryLines, loadedReport.SummaryLines);

        var loadedCombo = Assert.Single(loadedReport.ComboSuggestions);
        Assert.Equal(comboSuggestion.SuggestionId, loadedCombo.SuggestionId);
        Assert.Equal(comboSuggestion.TrackIndices, loadedCombo.TrackIndices);
        Assert.Equal(comboSuggestion.GmPrograms, loadedCombo.GmPrograms);
        Assert.Equal(comboSuggestion.Label, loadedCombo.Label);
        Assert.Equal(comboSuggestion.Reason, loadedCombo.Reason);
        Assert.Equal(comboSuggestion.EstimatedVoiceSavings, loadedCombo.EstimatedVoiceSavings);
        Assert.Equal(comboSuggestion.EstimatedLossGain, loadedCombo.EstimatedLossGain, precision: 6);
        Assert.Equal(comboSuggestion.IsApplied, loadedCombo.IsApplied);
        Assert.Equal(comboSuggestion.BuiltInstrumentId, loadedCombo.BuiltInstrumentId);
    }

    private static SidFontStack MakeStack(IEnumerable<SidFontEntry> entries)
    {
        var pack = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "test_mix_opt",
                Name = "Test MixOpt Pack",
                Multispeed = 1,
                PrimaryChip = "8580",
            },
            Bank = new SidFontBank { Entries = [.. entries] },
        };
        return new SidFontStack([pack]);
    }

    private static SidFontEntry MakeProgramEntry(int prog, string name, params SidFontCell[] cells) => new()
    {
        Id = $"gm:{prog:D3}",
        Name = name,
        Category = SidFontCategories.ForGmProgram(prog),
        GmProgram = prog,
        Cells = [.. cells],
    };

    private static SidFontCell MakeCell(
        string register,
        string duration,
        string velocityBand,
        string articulation,
        params SidFontTier[] tiers) => new()
        {
            Register = register,
            Duration = duration,
            VelocityBand = velocityBand,
            Articulation = articulation,
            LoudnessDb = -14.0f,
            Tiers = [.. tiers],
        };

    private static unsafe SidFontTier MakeTier(
        string kind,
        int voices,
        float loss,
        byte layerVol,
        int baseS,
        byte wave,
        NativeFilterSpec filter = default)
    {
        int layerCount = kind switch
        {
            SidFontTierKinds.SameChip2v or SidFontTierKinds.CrossSid2v => 2,
            SidFontTierKinds.SameChip3v or SidFontTierKinds.CrossSid3v => 3,
            _ => 1,
        };
        var layers = new List<SidFontLayer>(layerCount);
        for (int i = 0; i < layerCount; i++)
        {
            var g = MakeGenome(ad: 0x08, sr: (byte)((Math.Clamp(baseS, 0, 15) << 4) | 0x06), wave: wave);
            var f = i == 0 ? filter : default;
            layers.Add(SidFontLayer.FromNative(in g, in f, "8580", detuneCents: i * 4.0f, layerVol: layerVol));
        }

        return new SidFontTier
        {
            Kind = kind,
            Voices = voices,
            Chips = Enumerable.Repeat("8580", layerCount).ToList(),
            NeedsFilter = filter.FiltEnabled != 0,
            Loss = loss,
            Layers = layers,
        };
    }

    private static unsafe NativeSidGenome MakeGenome(
        byte ad,
        byte sr,
        byte wave,
        ushort ptInit = 0x0800,
        byte vibDelay = 0,
        byte hasVib = 0,
        byte vibCmp = 0,
        byte vibShift = 0)
    {
        var g = new NativeSidGenome
        {
            Ad = ad,
            Sr = sr,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            HasVib = hasVib,
            VibDelay = vibDelay,
            VibCmp = vibCmp,
            VibShift = vibShift,
            WtLen = 1,
            WtLoop = -1,
            PtInit = ptInit,
            MaxGateSec = 1.0f,
            DurRows = -1,
        };
        g.WtWave[0] = wave;
        g.WtNote[0] = 0x00;
        return g;
    }

    private static NativeFilterSpec MakeFilter(byte mode, byte cutoff, byte res) => new()
    {
        FiltEnabled = 1,
        FiltMode = mode,
        FiltCutoff = cutoff,
        FiltRes = res,
        FiltVoiceMask = 0x07,
    };

    private static QuantizedEvent MakeEvent(
        int id,
        int trk,
        int prog,
        int r0,
        int r1,
        int pitch,
        int vel = 96,
        double dyn = 0.85,
        bool isMelody = false,
        bool isBass = false,
        bool isAccomp = false) => new()
        {
            Id = id,
            Trk = trk,
            Prog = prog,
            Progs = [prog],
            R0 = r0,
            R1 = r1,
            Pitch = pitch,
            Vel = vel,
            Dyn = dyn,
            IsMelodyRole = isMelody,
            IsBassRole = isBass,
            IsAccompaniment = isAccomp,
        };

    [Fact]
    public void PostOptimization_FullAllocation_HasZeroChipFilterConflicts()
    {
        // 1-SID arrangement with 3 simultaneous tracks demanding incompatible hardware filters (LP 0x18, BP 0x52, HP 0x70).
        // After SongMixPostOptimizer + ChannelAllocator, TrackerSnapshot.CountChipFilterConflicts(0) MUST be strictly 0!
        var events = new List<QuantizedEvent>();
        int nextId = 1;
        for (int bar = 0; bar < 4; bar++)
        {
            int r0 = bar * 16;
            events.Add(MakeEvent(nextId++, trk: 0, prog: 40, r0: r0, r1: r0 + 14, pitch: 72, vel: 118, dyn: 1.0, isMelody: true));
            events.Add(MakeEvent(nextId++, trk: 1, prog: 48, r0: r0, r1: r0 + 14, pitch: 60, vel: 72, dyn: 0.60, isAccomp: true));
            events.Add(MakeEvent(nextId++, trk: 2, prog: 42, r0: r0, r1: r0 + 14, pitch: 48, vel: 95, dyn: 0.85, isBass: true));
        }

        var tables = new SongTables();
        var emitter = new TableEmitter(tables);
        var instruments = new List<InstrumentDef>();

        var gLead = MakeGenome(ad: 0x09, sr: 0xC6, wave: 0x41, ptInit: 0x0580);
        var fLead = MakeFilter(Gt2Constants.FilterLp, cutoff: 0x18, res: 4);
        int idLead = GenomeTables.ExportGenomeAsInstrument(instruments, tables, emitter, in gLead, "Lead LP", baseProg: 40, isPerc: false, perNoteFilter: fLead, is6581: false, midiPitch: 72)!.Value;

        var gPad = MakeGenome(ad: 0x2A, sr: 0x98, wave: 0x21, ptInit: 0x0400);
        var fPad = MakeFilter(Gt2Constants.FilterBp, cutoff: 0x52, res: 6);
        int idPad = GenomeTables.ExportGenomeAsInstrument(instruments, tables, emitter, in gPad, "Pad BP", baseProg: 48, isPerc: false, perNoteFilter: fPad, is6581: false, midiPitch: 60)!.Value;

        var gBass = MakeGenome(ad: 0x08, sr: 0xB6, wave: 0x21, ptInit: 0x0400);
        var fBass = MakeFilter(Gt2Constants.FilterHp, cutoff: 0x70, res: 3);
        int idBass = GenomeTables.ExportGenomeAsInstrument(instruments, tables, emitter, in gBass, "Bass HP", baseProg: 42, isPerc: false, perNoteFilter: fBass, is6581: false, midiPitch: 48)!.Value;

        var baseEventInstMap = new Dictionary<int, int>();
        foreach (var ev in events)
            baseEventInstMap[ev.Id] = ev.Trk switch { 0 => idLead, 1 => idPad, _ => idBass };

        var baselineAuto = new AutotuneResult { EventInstMap = baseEventInstMap };
        var optRes = SongMixPostOptimizer.Optimize(new MixOptimizationRequest
        {
            ActiveCleanEvents = events,
            PercEvents = [],
            TotalRows = 64,
            BarRows = 16,
            SecPerRow = 0.125,
            NumSids = 1,
            SidModels = ["8580"],
            Multispeed = 1,
            FilterRouting = "auto",
            Instruments = instruments,
            Tables = tables,
            BaselineAutotuneResult = baselineAuto,
            Effort = MixOptimizationEffort.Fast,
        }, ct: TestContext.Current.CancellationToken);

        var alloc = ChannelAllocator.AllocateThreeChannels(
            events,
            totalRows: 64,
            autotune: true,
            secPerRow: 0.125,
            sidModel: "8580",
            barRows: 16,
            autotuneCache: optRes.AutotuneResult,
            multispeed: 1,
            numSids: 1,
            sidModels: ["8580"],
            preseededInstruments: optRes.Instruments);

        var snapshot = PreviewTrackerSnapshot.Build(
            alloc.ChRows, 64, 0.125, 16, 4, 4, 4, 1, 1, 64, [SidChipModel.Mos8580], alloc.Instruments, alloc.Tables);
        Assert.Equal(0, snapshot.CountChipFilterConflicts(0));
    }

    [Fact]
    public void ViterbiFilterSovereignty_EmitsSmoothFadeFtblOnCutoffTransition()
    {
        var tables = new SongTables();
        // Prog 1 (fp=1): LP, res=2, mask=1, cutoff=0x20, hold
        tables.FtL.AddRange([0x90, 0x00, 0xFF]);
        tables.FtR.AddRange([0x21, 0x20, 0x00]);
        // Prog 2 (fp=4): LP, res=2, mask=1, cutoff=0x78, hold
        tables.FtL.AddRange([0x90, 0x00, 0xFF]);
        tables.FtR.AddRange([0x21, 0x78, 0x00]);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "FiltLow", Ad = 0x09, Sr = 0xC6, FirstWave = 0x41, FtPtr = 1, IsPerNoteFilter = false },
            new() { Id = 2, Name = "FiltHigh", Ad = 0x09, Sr = 0xC6, FirstWave = 0x41, FtPtr = 4, IsPerNoteFilter = false },
            new() { Id = 3, Name = "DryTwin", Ad = 0x09, Sr = 0xC6, FirstWave = 0x41, FtPtr = 0, IsPerNoteFilter = false },
        };

        int totalRows = 32;
        var chRows = new TrackerRow[][]
        {
            new TrackerRow[totalRows],
            new TrackerRow[totalRows],
            new TrackerRow[totalRows],
        };
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
            chActiveEv[c] = new QuantizedEvent?[totalRows];

        var ev1 = MakeEvent(1, trk: 0, prog: 40, r0: 0, r1: 16, pitch: 60, vel: 100, dyn: 0.9, isMelody: true);
        var ev2 = MakeEvent(2, trk: 0, prog: 40, r0: 16, r1: 32, pitch: 64, vel: 100, dyn: 0.9, isMelody: true);
        for (int r = 0; r < 16; r++) chActiveEv[0][r] = ev1;
        for (int r = 16; r < 32; r++) chActiveEv[0][r] = ev2;

        chRows[0][0] = new TrackerRow { Note = 0x78, Inst = 1 };
        chRows[0][16] = new TrackerRow { Note = 0x7C, Inst = 2 };

        var origInstFp = new Dictionary<int, int> { [1] = 1, [2] = 4 };
        var dryTwins = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [1] = new(3, 0.25),
            [2] = new(3, 0.25),
        };

        int ftCountBefore = tables.FtL.Count;
        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: r => r < 16 ? 0 : 1,
            sidModel: "8580", multispeed: 1, barRows: 16,
            chipChTuple: (0, 1, 2), dryTwinFallbacks: dryTwins);

        // At row 16, a smooth fade FTBL program (> ftCountBefore) must be placed via 0x0A.
        int row16Fp = 0;
        for (int c = 0; c < 3; c++)
        {
            if (chRows[c][16].Cmd == Gt2Constants.CmdSetFilterPtr)
            {
                row16Fp = chRows[c][16].Data;
                break;
            }
        }
        Assert.True(row16Fp > ftCountBefore, $"Expected smooth fade FtPtr > {ftCountBefore}, got {row16Fp}");

        // Verify the generated FTBL program contains a non-zero cutoff sweep step (0 < ftL < 0x80, ftR != 0).
        bool hasSweepStep = false;
        for (int i = row16Fp - 1; i < tables.FtL.Count && tables.FtL[i] != Gt2Constants.TableEndJump; i++)
        {
            if (tables.FtL[i] > 0 && tables.FtL[i] < 0x80 && tables.FtR[i] != 0)
            {
                hasSweepStep = true;
                break;
            }
        }
        Assert.True(hasSweepStep, "Expected smooth cutoff fade step in generated FTBL program.");
    }

    [Fact]
    public unsafe void Mixed6581And8580_Only8580UsesDynamicChipMasterVol()
    {
        var entries = new[]
        {
            MakeProgramEntry(
                prog: 40,
                name: "Violin",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.18f, layerVol: 7, baseS: 8, wave: 0x41, filter: MakeFilter(Gt2Constants.FilterLp, 0x38, 5)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.62f, layerVol: 7, baseS: 8, wave: 0x41))
                ]),
            MakeProgramEntry(
                prog: 42,
                name: "Cello",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.20f, layerVol: 5, baseS: 8, wave: 0x21, filter: MakeFilter(Gt2Constants.FilterLp, 0x58, 3)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.65f, layerVol: 5, baseS: 8, wave: 0x21))
                ]),
        };

        var stack = MakeStack(entries);
        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 40, r0: 0, r1: 16, pitch: 67, vel: 100, dyn: 0.9, isMelody: true),
            MakeEvent(id: 2, trk: 1, prog: 42, r0: 0, r1: 16, pitch: 52, vel: 96, dyn: 0.85, isBass: true),
        };

        var result = SongMixPostOptimizer.Optimize(new MixOptimizationRequest
        {
            ActiveCleanEvents = events,
            Instruments = [],
            Tables = new SongTables(),
            SecPerRow = 0.125,
            BarRows = 16,
            TotalRows = 16,
            NumSids = 2,
            SidModels = ["6581", "8580"],
            FilterRouting = "auto",
            Layering = true,
            SidFontStack = stack,
            EnableComboSuggestions = false,
            EnableSf2PostOptimization = false,
        }, ct: TestContext.Current.CancellationToken);

        Assert.Single(result.ArrangementDecisions);
        var dec = result.ArrangementDecisions[0];
        // Chip 0 is 6581 -> must stay locked at $D418 = 15 to avoid 6581 DC clicks.
        Assert.Equal((byte)15, dec.ChipMasterVols[0]);
        // Chip 1 is 8580 -> allowed to track desired LayerVol (< 15).
        Assert.True(dec.ChipMasterVols[1] < 15, $"Expected 8580 chip 1 to use dynamic $D418 < 15, got {dec.ChipMasterVols[1]}");
    }

    [Fact]
    public void NoMasterVol_KeepsAllChipsAt15AndOmitsTimeline()
    {
        var entries = new[]
        {
            MakeProgramEntry(
                prog: 40,
                name: "Violin",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.18f, layerVol: 7, baseS: 8, wave: 0x41, filter: MakeFilter(Gt2Constants.FilterLp, 0x38, 5)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.62f, layerVol: 7, baseS: 8, wave: 0x41))
                ]),
        };

        var stack = MakeStack(entries);
        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 40, r0: 0, r1: 16, pitch: 67, vel: 100, dyn: 0.9, isMelody: true),
        };

        var result = SongMixPostOptimizer.Optimize(new MixOptimizationRequest
        {
            ActiveCleanEvents = events,
            Instruments = [],
            Tables = new SongTables(),
            SecPerRow = 0.125,
            BarRows = 16,
            TotalRows = 16,
            NumSids = 1,
            SidModels = ["8580"],
            NoMasterVol = true,
            SidFontStack = stack,
            EnableComboSuggestions = false,
            EnableSf2PostOptimization = false,
        }, ct: TestContext.Current.CancellationToken);

        Assert.Single(result.ArrangementDecisions);
        Assert.Equal((byte)15, result.ArrangementDecisions[0].ChipMasterVols[0]);
        Assert.Null(result.AutotuneResult.ChipMasterVolTimeline);
    }

    [Fact]
    public void OrchestralStage_LocksChipAssignmentAcrossPhrases()
    {
        var entries = new[]
        {
            MakeProgramEntry(
                prog: 40,
                name: "Violin",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.18f, layerVol: 15, baseS: 8, wave: 0x41, filter: MakeFilter(Gt2Constants.FilterLp, 0x38, 5)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.62f, layerVol: 15, baseS: 8, wave: 0x41))
                ]),
            MakeProgramEntry(
                prog: 42,
                name: "Cello",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.20f, layerVol: 15, baseS: 8, wave: 0x21, filter: MakeFilter(Gt2Constants.FilterHp, 0x70, 4)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.65f, layerVol: 15, baseS: 8, wave: 0x21))
                ]),
        };

        var stack = MakeStack(entries);
        // Phrase 0 (rows 0..32): Violin + Cello -> Violin on chip A, Cello on chip B.
        // Phrase 1 (rows 48..80, after rest): Violin solo; Orchestral must keep Violin on chip A.
        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 40, r0: 0, r1: 32, pitch: 67, vel: 110, dyn: 0.95, isMelody: true),
            MakeEvent(id: 2, trk: 1, prog: 42, r0: 0, r1: 32, pitch: 48, vel: 100, dyn: 0.90, isBass: true),
            MakeEvent(id: 3, trk: 0, prog: 40, r0: 48, r1: 80, pitch: 72, vel: 110, dyn: 0.95, isMelody: true),
        };

        var result = SongMixPostOptimizer.Optimize(new MixOptimizationRequest
        {
            ActiveCleanEvents = events,
            Instruments = [],
            Tables = new SongTables(),
            SecPerRow = 0.125,
            BarRows = 16,
            TotalRows = 80,
            NumSids = 2,
            SidModels = ["8580", "8580"],
            StereoStage = StereoStageMode.Orchestral,
            SidFontStack = stack,
            EnableComboSuggestions = false,
            EnableSf2PostOptimization = false,
        }, ct: TestContext.Current.CancellationToken);

        Assert.True(result.ArrangementDecisions.Count >= 2);
        int chipPhrase0 = result.ArrangementDecisions[0].TrackPrimaryChips[0];
        int chipPhrase1 = result.ArrangementDecisions[1].TrackPrimaryChips[0];
        Assert.Equal(chipPhrase0, chipPhrase1);
    }

    [Fact]
    public void MaxRamBytes_TightBudget_SuppressesCombosAndPrefersCompactTiers()
    {
        var entries = new[]
        {
            MakeProgramEntry(
                prog: 40,
                name: "Violin",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.25f, layerVol: 15, baseS: 8, wave: 0x41),
                        MakeTier(SidFontTierKinds.CrossSid2v, voices: 2, loss: 0.20f, layerVol: 15, baseS: 8, wave: 0x41))
                ]),
            MakeProgramEntry(
                prog: 42,
                name: "Cello",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.25f, layerVol: 15, baseS: 8, wave: 0x21),
                        MakeTier(SidFontTierKinds.CrossSid2v, voices: 2, loss: 0.20f, layerVol: 15, baseS: 8, wave: 0x21))
                ]),
        };

        var stack = MakeStack(entries);
        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 40, r0: 0, r1: 16, pitch: 67, vel: 100, dyn: 0.9, isMelody: true),
            MakeEvent(id: 2, trk: 1, prog: 42, r0: 0, r1: 16, pitch: 48, vel: 95, dyn: 0.85, isBass: true),
        };

        var result = SongMixPostOptimizer.Optimize(new MixOptimizationRequest
        {
            ActiveCleanEvents = events,
            Instruments = [],
            Tables = new SongTables(),
            SecPerRow = 0.125,
            BarRows = 16,
            TotalRows = 16,
            NumSids = 2,
            SidModels = ["8580", "8580"],
            MaxRamBytes = 5120,
            VoiceAlloc = VoiceAllocationMode.Fixed,
            SidFontStack = stack,
            EnableComboSuggestions = true,
            EnableSf2PostOptimization = false,
        }, ct: TestContext.Current.CancellationToken);

        Assert.Empty(result.ComboSuggestions);
        Assert.Equal(SidFontTierKinds.Dry1v, result.ArrangementDecisions[0].TrackTiers[0]);
        Assert.Equal(SidFontTierKinds.Dry1v, result.ArrangementDecisions[0].TrackTiers[1]);
    }

    [Fact]
    public void SidAudioVerifier_DetectsCleanVsClippedAndSilentPcm()
    {
        const uint sr = 22050;
        var clean = new float[sr * 4];
        for (int i = 0; i < clean.Length; i++)
            clean[i] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / sr);

        var okReport = SidAudioVerifier.VerifyPcm(clean, sr);
        Assert.True(okReport.Passed);
        Assert.Equal(0, okReport.ClippedSamples);
        Assert.Equal(0, okReport.SilenceDropCount);

        var bad = (float[])clean.Clone();
        for (int i = 0; i < 200; i++)
            bad[i] = 1.0f; // clipping
        Array.Clear(bad, (int)(sr * 2), (int)(sr * 2)); // 2s silence drop

        var badReport = SidAudioVerifier.VerifyPcm(bad, sr);
        Assert.False(badReport.Passed);
        Assert.True(badReport.ClippedSamples >= 200);
        Assert.True(badReport.SilenceDropCount >= 1);
    }

    [Fact]
    public void ViterbiFilterSovereignty_HoldsFilterAcrossSilentGapWithoutBypassFlicker()
    {
        var tables = new SongTables();
        // Prog 1 (fp=1): LP, res=3, mask=1, cutoff=0x40, hold
        tables.FtL.AddRange([0x90, 0x00, 0xFF]);
        tables.FtR.AddRange([0x31, 0x40, 0x00]);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "FiltLead", Ad = 0x09, Sr = 0xC6, FirstWave = 0x41, FtPtr = 1, IsPerNoteFilter = true },
            new() { Id = 2, Name = "DryLead", Ad = 0x09, Sr = 0xC6, FirstWave = 0x41, FtPtr = 0, IsPerNoteFilter = false },
        };

        int totalRows = 24;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
        }

        // Note 1: rows 0..8, silent gap: rows 8..16, Note 2: rows 16..24 on ch0.
        var ev1 = MakeEvent(1, trk: 0, prog: 40, r0: 0, r1: 8, pitch: 67, vel: 100, dyn: 0.9, isMelody: true);
        var ev2 = MakeEvent(2, trk: 0, prog: 40, r0: 16, r1: 24, pitch: 69, vel: 100, dyn: 0.9, isMelody: true);
        for (int r = 0; r < 8; r++) chActiveEv[0][r] = ev1;
        for (int r = 16; r < 24; r++) chActiveEv[0][r] = ev2;
        chRows[0][0] = new TrackerRow { Note = 0x78, Inst = 1 };
        chRows[0][8] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };
        chRows[0][16] = new TrackerRow { Note = 0x7A, Inst = 1 };

        var origInstFp = new Dictionary<int, int> { [1] = 1 };
        var dryTwins = new Dictionary<int, Stage3Fx.DryTwinFallback> { [1] = new(2, 0.25) };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0,
            sidModel: "8580", multispeed: 1, barRows: 16,
            chipChTuple: (0, 1, 2), dryTwinFallbacks: dryTwins);

        // Silent gap at row 8 must NOT emit a 0x0A bypass command.
        for (int c = 0; c < 3; c++)
            Assert.NotEqual(Gt2Constants.CmdSetFilterPtr, chRows[c][8].Cmd);
    }

    [Fact]
    public void DualSid_BalancesPrimaryTrackChipsAcrossLeftAndRight()
    {
        var entries = new[]
        {
            MakeProgramEntry(
                prog: 40,
                name: "Violin",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.CrossSid2v, voices: 2, loss: 0.14f, layerVol: 15, baseS: 8, wave: 0x41),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.25f, layerVol: 15, baseS: 8, wave: 0x41))
                ]),
            MakeProgramEntry(
                prog: 42,
                name: "Cello",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.CrossSid2v, voices: 2, loss: 0.14f, layerVol: 15, baseS: 8, wave: 0x21),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.25f, layerVol: 15, baseS: 8, wave: 0x21))
                ]),
        };

        var stack = MakeStack(entries);
        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 40, r0: 0, r1: 16, pitch: 67, vel: 100, dyn: 0.9, isMelody: true),
            MakeEvent(id: 2, trk: 1, prog: 42, r0: 0, r1: 16, pitch: 48, vel: 95, dyn: 0.85, isBass: true),
        };

        var phrases = PhraseSegmenter.SegmentPhrases(events, totalRows: 16, barRows: 16, secPerRow: 0.125);
        var analyses = ArrangementTrellisOptimizer.AnalyzeTrackAmbitusAndCoherence(
            events, 0.125, stack, numSids: 2, chipModels: ["8580", "8580"], filterAllowed: true, multispeed: 1)
            .ToDictionary(a => a.TrackIndex);

        var res = ArrangementTrellisOptimizer.OptimizeArrangement(
            phrases, analyses, [], new SongTables(), stack,
            numSids: 2, chipModels: ["8580", "8580"], filterAllowed: true, layering: true, multispeed: 1);

        Assert.Single(res.PhraseDecisions);
        var dec = res.PhraseDecisions[0];
        Assert.Equal(2, dec.TrackPrimaryChips.Count);
        Assert.NotEqual(dec.TrackPrimaryChips[0], dec.TrackPrimaryChips[1]);
        Assert.Contains(0, dec.TrackPrimaryChips.Values);
        Assert.Contains(1, dec.TrackPrimaryChips.Values);
    }

    [Fact]
    public void Optimize_ReportsMonotonicProgressToCompletion()
    {
        var entry = MakeProgramEntry(
            prog: 40,
            name: "Violin",
            cells:
            [
                MakeCell("mid", "long", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.25f, layerVol: 15, baseS: 8, wave: 0x41))
            ]);

        var stack = MakeStack([entry]);
        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 40, r0: 0, r1: 16, pitch: 67, vel: 100, dyn: 0.9, isMelody: true),
        };

        var reported = new List<MixOptimizationProgress>();
        var progress = new SyncProgress<MixOptimizationProgress>(p => reported.Add(p));

        SongMixPostOptimizer.Optimize(new MixOptimizationRequest
        {
            ActiveCleanEvents = events,
            Instruments = [],
            Tables = new SongTables(),
            SecPerRow = 0.125,
            BarRows = 16,
            TotalRows = 16,
            NumSids = 1,
            SidModels = ["8580"],
            SidFontStack = stack,
            EnableSf2PostOptimization = false,
        }, progress, ct: TestContext.Current.CancellationToken);

        Assert.True(reported.Count >= 5);
        Assert.Equal(100, reported[^1].Percent);
        for (int i = 1; i < reported.Count; i++)
            Assert.True(reported[i].Percent >= reported[i - 1].Percent);
    }

    [Fact]
    public void PreferTrackOverrides_RespectsExplicitSidFontTierKindWhenCompatible()
    {
        var entries = new[]
        {
            MakeProgramEntry(
                prog: 40,
                name: "Violin",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.CrossSid2v, voices: 2, loss: 0.12f, layerVol: 15, baseS: 8, wave: 0x41),
                        MakeTier(SidFontTierKinds.SameChip2v, voices: 2, loss: 0.24f, layerVol: 15, baseS: 8, wave: 0x41),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.30f, layerVol: 15, baseS: 8, wave: 0x41))
                ]),
        };

        var stack = MakeStack(entries);
        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 40, r0: 0, r1: 16, pitch: 67, vel: 100, dyn: 0.9, isMelody: true),
        };
        var overrides = new List<TrackOverride>
        {
            new() { TrackIndex = 0, SidFontTierKind = SidFontTierKinds.SameChip2v },
        };

        var phrases = PhraseSegmenter.SegmentPhrases(events, totalRows: 16, barRows: 16, secPerRow: 0.125);
        var analyses = ArrangementTrellisOptimizer.AnalyzeTrackAmbitusAndCoherence(
            events, 0.125, stack, numSids: 2, chipModels: ["8580", "8580"], filterAllowed: true, multispeed: 1, trackOverrides: overrides)
            .ToDictionary(a => a.TrackIndex);

        var resPrefer = ArrangementTrellisOptimizer.OptimizeArrangement(
            phrases, analyses, [], new SongTables(), stack,
            numSids: 2, chipModels: ["8580", "8580"], filterAllowed: true, layering: true, multispeed: 1,
            trackOverrides: overrides, preferTrackOverrides: true);

        Assert.Equal(SidFontTierKinds.SameChip2v, resPrefer.PhraseDecisions[0].TrackTiers[0]);

        var resIgnore = ArrangementTrellisOptimizer.OptimizeArrangement(
            phrases, analyses, [], new SongTables(), stack,
            numSids: 2, chipModels: ["8580", "8580"], filterAllowed: true, layering: true, multispeed: 1,
            trackOverrides: overrides, preferTrackOverrides: false);

        Assert.Equal(SidFontTierKinds.CrossSid2v, resIgnore.PhraseDecisions[0].TrackTiers[0]);
    }

    [Fact]
    public void UseLoadedInstrumentsOnly_NeverCreatesNewInstrumentsAndBalancesChips()
    {
        var tables = new SongTables();
        var loaded = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Violin", Ad = 0x19, Sr = 0xC8, FirstWave = 0x41, WtPtr = 0 },
            new() { Id = 2, Name = "Cello", Ad = 0x29, Sr = 0xA8, FirstWave = 0x21, WtPtr = 0 },
        };

        var sidFontStack = MakeStack([
            MakeProgramEntry(
                prog: 40,
                name: "SidFontViolin",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.CrossSid2v, voices: 2, loss: 0.05f, layerVol: 15, baseS: 8, wave: 0x41))
                ]),
        ]);

        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 40, r0: 0, r1: 16, pitch: 67, vel: 100, dyn: 0.9, isMelody: true),
            MakeEvent(id: 2, trk: 1, prog: 42, r0: 0, r1: 16, pitch: 48, vel: 95, dyn: 0.85, isBass: true),
        };
        var overrides = new List<TrackOverride>
        {
            new() { TrackIndex = 0, SidFontEntryName = "Violin" },
            new() { TrackIndex = 1, SidFontEntryName = "Cello" },
        };

        var result = SongMixPostOptimizer.Optimize(new MixOptimizationRequest
        {
            ActiveCleanEvents = events,
            Instruments = loaded,
            Tables = tables,
            SecPerRow = 0.125,
            BarRows = 16,
            TotalRows = 16,
            NumSids = 2,
            SidModels = ["8580", "8580"],
            SidFontStack = sidFontStack,
            TrackOverrides = overrides,
            UseLoadedInstrumentsOnly = true,
            EnableSf2PostOptimization = false,
            EnableComboSuggestions = true,
        }, ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Instruments.Count);
        var atRes = result.AutotuneResult;
        Assert.NotNull(atRes);
        var evInstMap = atRes.EventInstMap;
        Assert.NotNull(evInstMap);
        Assert.Equal(1, evInstMap[1]);
        Assert.Equal(2, evInstMap[2]);
        Assert.Empty(result.Report.ComboSuggestions);
        Assert.NotEqual(
            result.ArrangementDecisions[0].TrackPrimaryChips[0],
            result.ArrangementDecisions[0].TrackPrimaryChips[1]);
    }

    [Fact]
    public void EnforceChipZeroFilterConflicts_ClearingDuplicateCmdSetFilterPtr_ResolvesExposedNoteOnConflict()
    {
        var tables = new SongTables();
        tables.FtL.AddRange([Gt2Constants.FilterLp, 0x00, Gt2Constants.TableEndJump]);
        tables.FtR.AddRange([0x37, 0x30, 0x00]); // fp=1
        tables.FtL.AddRange([Gt2Constants.FilterBp, 0x00, Gt2Constants.TableEndJump]);
        tables.FtR.AddRange([0x47, 0x60, 0x00]); // fp=4
        tables.FtL.AddRange([Gt2Constants.FilterHp, 0x00, Gt2Constants.TableEndJump]);
        tables.FtR.AddRange([0x27, 0x90, 0x00]); // fp=7

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "LeadLp", Ad = 0x09, Sr = 0xA8, FtPtr = 1, IsPerNoteFilter = true },
            new() { Id = 2, Name = "PadBp", Ad = 0x09, Sr = 0xA8, FtPtr = 4, IsPerNoteFilter = true },
        };

        var chRows = new TrackerRow[3][];
        for (int c = 0; c < 3; c++)
            chRows[c] = Enumerable.Range(0, 4).Select(_ => TrackerRow.Empty).ToArray();

        // ch0 has a losing 0x0A command AND an underlying LeadLp note-on; ch1 has PadBp note-on; ch2 has winning 0x0A.
        // Clearing ch0's losing 0x0A exposes LeadLp (fp=1) alongside ch1's PadBp (fp=4), which must also be resolved.
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1, Cmd = Gt2Constants.CmdSetFilterPtr, Data = 4 };
        chRows[1][0] = new TrackerRow { Note = 0x6C, Inst = 2 };
        chRows[2][0] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetFilterPtr, Data = 7 };

        Stage3Fx.EnforceChipZeroFilterConflicts(chRows, 4, instruments, tables);

        var snap = PreviewTrackerSnapshot.Build(
            chRows, 4, 0.125, 4, 2, 4, 1, 4, 4, 1,
            [SidChipModel.Mos8580], instruments, tables);
        Assert.Equal(0, snap.CountChipFilterConflicts(0));
    }

    [Fact]
    public void SyncSid3TempoRows_WithFilterPtrOverride_DoesNotIntroduceSid3Conflict()
    {
        var tables = new SongTables();
        tables.FtL.AddRange([Gt2Constants.FilterLp, 0x00, Gt2Constants.TableEndJump]);
        tables.FtR.AddRange([0x37, 0x30, 0x00]); // fp=1
        tables.FtL.AddRange([Gt2Constants.FilterBp, 0x00, Gt2Constants.TableEndJump]);
        tables.FtR.AddRange([0x47, 0x60, 0x00]); // fp=4

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "LeadLp", Ad = 0x09, Sr = 0xA8, FtPtr = 1, IsPerNoteFilter = true },
            new() { Id = 2, Name = "DryBass", Ad = 0x09, Sr = 0xA8, FtPtr = 0, IsPerNoteFilter = false },
        };

        var chRows = new TrackerRow[9][];
        for (int c = 0; c < 9; c++)
            chRows[c] = Enumerable.Range(0, 8).Select(_ => TrackerRow.Empty).ToArray();

        // Global tempo command on SID1 row 2 triggers SyncSid3TempoRows across ch6..ch8.
        chRows[0][2] = new TrackerRow { Note = 0x70, Inst = 2, Cmd = Gt2Constants.CmdSetTempo, Data = 0x08 };
        // On SID3 row 2, ch7 has LeadLp (fp=1) and ch8 has DryBass note-on with chip-level 0x0A override (fp=4).
        chRows[7][2] = new TrackerRow { Note = 0x74, Inst = 1 };
        chRows[8][2] = new TrackerRow { Note = 0x68, Inst = 2, Cmd = Gt2Constants.CmdSetFilterPtr, Data = 4 };

        ChannelAllocator.SyncSid3TempoRows(chRows, 8, instruments, tables);

        var snap = PreviewTrackerSnapshot.Build(
            chRows, 8, 0.125, 8, 4, 8, 1, 4, 4, 3,
            [SidChipModel.Mos8580, SidChipModel.Mos8580, SidChipModel.Mos8580],
            instruments, tables);
        Assert.Equal(0, snap.CountChipFilterConflicts(2));
        Assert.Equal(Gt2Constants.CmdSetTempo, chRows[8][2].Cmd);
    }

    [Fact]
    public void CompactEvenBarsMultirate_DoesNotHalveDetuneInNonHalvedSlice()
    {
        var tables = new SongTables();
        tables.StL.Add(0x00);
        tables.StR.Add(0x08); // StPtr = 1 -> detune speed 8

        const int totalRows = 48; // 3 slices of 16 rows: slices 0..1 halvable, slice 2 non-halvable
        var chRows = new List<List<TrackerRow>>(3);
        for (int c = 0; c < 3; c++)
            chRows.Add(Enumerable.Range(0, totalRows).Select(_ => TrackerRow.Empty).ToList());

        // Halvable slice 0 (rows 0..15): even row 0 has detune StPtr=1; even rows 2,6,10,14 prevent a second halving pass
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1, Cmd = Gt2Constants.CmdPortaUp, Data = 1 };
        foreach (int r in new[] { 2, 6, 10, 14 })
            chRows[0][r] = new TrackerRow { Note = 0x70, Inst = 1 };
        // Halvable slice 1 (rows 16..31): even rows 16,18,22,26,30
        foreach (int r in new[] { 16, 18, 22, 26, 30 })
            chRows[0][r] = new TrackerRow { Note = 0x72, Inst = 1 };
        // Non-halvable slice 2 (rows 32..47): odd rows 33,37,41,45 keep every 4-row sub-slice unhalvable; row 32 has detune StPtr=1
        chRows[0][32] = new TrackerRow { Note = 0x74, Inst = 1, Cmd = Gt2Constants.CmdPortaUp, Data = 1 };
        foreach (int r in new[] { 33, 37, 41, 45 })
            chRows[0][r] = new TrackerRow { Note = 0x75, Inst = 1 };

        var (compRows, compTotal, halvedSlices) = Expression.CompactEvenBarsMultirate(
            chRows, totalRows, barRows: 16, tables, multispeed: 1);

        Assert.Equal(2, halvedSlices);
        Assert.Equal(32, compTotal); // 8 + 8 + 16
        // Halved slice 0 row 0 must have halved StPtr (StR == 4)
        byte halvedPtr = compRows[0][0].Data;
        Assert.NotEqual(1, halvedPtr);
        Assert.Equal(4, tables.StR[halvedPtr - 1]);
        // Non-halved slice 2 (starts at compacted row 16) must keep original StPtr = 1 (StR == 8)
        Assert.Equal(1, compRows[0][16].Data);
        Assert.Equal(8, tables.StR[compRows[0][16].Data - 1]);
    }

    [Fact]
    public void UseLoadedInstrumentsOnly_ReadsHighNibbleBaseS_ForMasterVolCompensation()
    {
        var tables = new SongTables();
        // Sr = 0xF0 => BaseS = 15 (high nibble), BaseR = 0 (low nibble).
        // Primary voice desires vol 15, two sub-layers desire vol 5. With BaseS=15, $D418 stays at 15;
        // if BaseS mistakenly read low nibble (0), $D418 would drop to 5.
        var loaded = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "RichPad",
                Ad = 0x08,
                Sr = 0xF0,
                FirstWave = 0x41,
                DualLayerInstId = 2,
                ExtraLayers =
                [
                    new ExtraVoiceLayerSpec(2, CrossChip: false, TargetChipOffset: 0, DetuneCents: 4.0f, LayerVol: 5),
                    new ExtraVoiceLayerSpec(3, CrossChip: false, TargetChipOffset: 0, DetuneCents: -4.0f, LayerVol: 5),
                ],
            },
            new() { Id = 2, Name = "SubA", Ad = 0x08, Sr = 0xF0, FirstWave = 0x41 },
            new() { Id = 3, Name = "SubB", Ad = 0x08, Sr = 0xF0, FirstWave = 0x41 },
        };

        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 48, r0: 0, r1: 16, pitch: 64, vel: 100, dyn: 0.9, isMelody: true),
        };
        var overrides = new List<TrackOverride>
        {
            new() { TrackIndex = 0, SidFontEntryName = "RichPad" },
        };

        var result = SongMixPostOptimizer.Optimize(new MixOptimizationRequest
        {
            ActiveCleanEvents = events,
            Instruments = loaded,
            Tables = tables,
            SecPerRow = 0.125,
            BarRows = 16,
            TotalRows = 16,
            NumSids = 1,
            SidModels = ["8580"],
            TrackOverrides = overrides,
            UseLoadedInstrumentsOnly = true,
            EnableSf2PostOptimization = false,
            EnableComboSuggestions = false,
        }, ct: TestContext.Current.CancellationToken);

        Assert.Single(result.ArrangementDecisions);
        Assert.Equal((byte)15, result.ArrangementDecisions[0].ChipMasterVols[0]);
    }

    [Fact]
    public void SidAudioVerifier_BuildRowTimesFromSng_HandlesHalfSpeedAndAllChannels()
    {
        var tables = new SongTables();
        tables.StL.Add(6);
        tables.StR.Add(4);

        var rows = new TrackerRow[6][];
        for (int c = 0; c < 6; c++)
            rows[c] = Enumerable.Range(0, 6).Select(_ => TrackerRow.Empty).ToArray();

        // Channel 3 (SID2) sets tempo 4 at row 2; row 4 activates Funktempo (StPtr=1 => 6, 4 ticks)
        rows[3][2] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetTempo, Data = 0x04 };
        rows[4][4] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdFunkTempo, Data = 0x01 };

        var sng = new ParsedSngSong
        {
            Title = "HalfSpeed",
            Author = "Test",
            Copyright = "Test",
            NumSids = 2,
            DetectedMultispeed = 0, // 0.5x
            InitialTempoTicks = 6,
            Instruments = [],
            Tables = tables,
            Patterns = [],
            ChannelOrders = [],
            ExpandedRows = rows,
            TotalRows = 6,
            SecPerRow = 0.24,
            EstimatedBpm = 120.0,
            BarRows = 6,
        };

        double[] times = SidAudioVerifier.BuildRowTimesFromSng(sng);
        double halfTickHz = GmPrograms.PalFps * 0.5;
        // Rows 0..1: 6 ticks each; Rows 2..3: 4 ticks each; Row 4: 6 ticks; Row 5: 4 ticks => 6+6+4+4+6+4 = 30 ticks @ 0.5x
        Assert.Equal(30.0 / halfTickHz, times[6], precision: 9);
        Assert.Equal(12.0 / halfTickHz, times[2], precision: 9);
        Assert.Equal(20.0 / halfTickHz, times[4], precision: 9);
        Assert.Equal(26.0 / halfTickHz, times[5], precision: 9);
    }

    [Fact]
    public void Dry1vVoice_RemainsExcludedFromD417FilterRouting_WithExclusiveOwnerOnChip()
    {
        // Track 0 (prog 40) only has Filtered1v -> ExclusiveOwner on chip 0; Track 1 (prog 42) is Dry1v.
        // Neither SongMixPostOptimizer (sectionFtPtrsByChip) nor Stage3Fx (!viterbiApplied or Viterbi)
        // may route Track 1's Dry1v channel into the chip's $D417 filter mask (0x07).
        var stack = MakeStack([
            MakeProgramEntry(
                prog: 40,
                name: "FilteredLead",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.12f, layerVol: 15, baseS: 10, wave: 0x41,
                            filter: MakeFilter(Gt2Constants.FilterLp, 0x38, 4)))
                ]),
            MakeProgramEntry(
                prog: 42,
                name: "DryBass",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.18f, layerVol: 15, baseS: 9, wave: 0x21))
                ]),
        ]);

        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 0, trk: 0, prog: 40, r0: 0, r1: 30, pitch: 69, vel: 110, dyn: 0.90, isMelody: true),
            MakeEvent(id: 1, trk: 1, prog: 42, r0: 0, r1: 30, pitch: 43, vel: 100, dyn: 0.85, isBass: true),
        };

        AssertDryVoicesExcludedFromChipD417(stack, events, totalRows: 32, dryTrackIdx: 1, filteredTrackIdx: 0, expectSectionFilter: false);
    }

    [Fact]
    public void Dry1vVoice_RemainsExcludedFromD417FilterRouting_WithSharedCompromiseOnChip()
    {
        // Tracks 0 & 1 share chip 0's filter under SharedCompromise while Track 2 uses Dry1v on the 3rd voice.
        // The emitted $D417 section/timeline mask must route Tracks 0 & 1's voices through the filter
        // while keeping Track 2's Dry1v voice bit cleared in FtR & 0x07.
        var stack = MakeStack([
            MakeProgramEntry(
                prog: 40,
                name: "Lead",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.10f, layerVol: 15, baseS: 10, wave: 0x41,
                            filter: MakeFilter(Gt2Constants.FilterLp, 0x30, 3)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.95f, layerVol: 15, baseS: 10, wave: 0x41))
                ]),
            MakeProgramEntry(
                prog: 48,
                name: "Pad",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.10f, layerVol: 15, baseS: 10, wave: 0x21,
                            filter: MakeFilter(Gt2Constants.FilterLp, 0x38, 3)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.95f, layerVol: 15, baseS: 10, wave: 0x21))
                ]),
            MakeProgramEntry(
                prog: 42,
                name: "DryBass",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.15f, layerVol: 15, baseS: 9, wave: 0x21))
                ]),
        ]);

        var events = new List<QuantizedEvent>
        {
            MakeEvent(id: 0, trk: 0, prog: 40, r0: 0, r1: 30, pitch: 72, vel: 110, dyn: 0.90, isMelody: true),
            MakeEvent(id: 1, trk: 1, prog: 48, r0: 0, r1: 30, pitch: 62, vel: 100, dyn: 0.80, isAccomp: true),
            MakeEvent(id: 2, trk: 2, prog: 42, r0: 0, r1: 30, pitch: 43, vel: 100, dyn: 0.85, isBass: true),
        };

        AssertDryVoicesExcludedFromChipD417(stack, events, totalRows: 32, dryTrackIdx: 2, filteredTrackIdx: 0, expectSectionFilter: true);
    }

    [Fact]
    public void MultiPhrase_SharedCompromiseFollowedByExclusiveOwner_DoesNotBypassExclusiveOwnerFilter()
    {
        // Phrase 0 (rows 0..16): Lead (LP) + Pad (LP) compete on 1 SID -> SharedCompromise emits sectionFtPtrsByChip[0][0].
        // Phrase 1 (rows 16..32): Only SoloFiltered (HP, Filtered1v only) + DryBass (Dry1v) play -> ExclusiveOwner.
        // SongMixPostOptimizer must NOT overwrite Phrase 1 with bypassPtr, and Stage3Fx (!viterbiApplied)
        // must preserve SoloFiltered's HP origInstFp instead of forcing bypass while keeping DryBass dry.
        var stack = MakeStack([
            MakeProgramEntry(
                prog: 40,
                name: "Lead",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.10f, layerVol: 15, baseS: 10, wave: 0x41,
                            filter: MakeFilter(Gt2Constants.FilterLp, 0x30, 3)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.95f, layerVol: 15, baseS: 10, wave: 0x41))
                ]),
            MakeProgramEntry(
                prog: 48,
                name: "Pad",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.10f, layerVol: 15, baseS: 10, wave: 0x21,
                            filter: MakeFilter(Gt2Constants.FilterLp, 0x38, 3)),
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.95f, layerVol: 15, baseS: 10, wave: 0x21))
                ]),
            MakeProgramEntry(
                prog: 52,
                name: "SoloFilteredHp",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.10f, layerVol: 15, baseS: 10, wave: 0x41,
                            filter: MakeFilter(Gt2Constants.FilterHp, 0x70, 4)))
                ]),
            MakeProgramEntry(
                prog: 42,
                name: "DryBass",
                cells:
                [
                    MakeCell("mid", "long", "mid", "retrigger",
                        MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.15f, layerVol: 15, baseS: 9, wave: 0x21))
                ]),
        ]);

        var events = new List<QuantizedEvent>
        {
            // Phrase 0 (rows 0..30)
            MakeEvent(id: 0, trk: 0, prog: 40, r0: 0, r1: 30, pitch: 72, vel: 110, dyn: 0.90, isMelody: true),
            MakeEvent(id: 1, trk: 1, prog: 48, r0: 0, r1: 30, pitch: 62, vel: 100, dyn: 0.80, isAccomp: true),
            // Phrase 1 (rows 48..78, separated by a 1-bar rest)
            MakeEvent(id: 2, trk: 2, prog: 52, r0: 48, r1: 78, pitch: 67, vel: 110, dyn: 0.90, isMelody: true),
            MakeEvent(id: 3, trk: 3, prog: 42, r0: 48, r1: 78, pitch: 43, vel: 100, dyn: 0.85, isBass: true),
        };

        const int totalRows = 80;
        var optRes = SongMixPostOptimizer.Optimize(new MixOptimizationRequest
        {
            ActiveCleanEvents = events,
            PercEvents = [],
            TotalRows = totalRows,
            BarRows = 16,
            SecPerRow = 0.125,
            NumSids = 1,
            SidModels = ["8580"],
            Multispeed = 1,
            FilterRouting = "auto",
            Instruments = [],
            Tables = new SongTables(),
            SidFontStack = stack,
            Effort = MixOptimizationEffort.Fast,
            EnableComboSuggestions = false,
            EnableSf2PostOptimization = false,
        }, ct: TestContext.Current.CancellationToken);

        var autotuneResult = optRes.AutotuneResult;
        ArgumentNullException.ThrowIfNull(autotuneResult);
        var secMap = autotuneResult.SectionFtPtrsByChip;
        ArgumentNullException.ThrowIfNull(secMap);

        Assert.True(secMap.TryGetValue(0, out var chip0SecMap));
        Assert.True(chip0SecMap.TryGetValue(0, out int p0Fp) && p0Fp > 0);
        Assert.False(chip0SecMap.ContainsKey(1), "ExclusiveOwner phrase 1 must not be overwritten with bypassPtr.");

        var hook = new MixResultOverlayHook(autotuneResult, optRes.Tables, optRes.Instruments);
        var alloc = ChannelAllocator.AllocateThreeChannels(
            events,
            totalRows: totalRows,
            autotune: true,
            secPerRow: 0.125,
            sidModel: "8580",
            barRows: 16,
            autotuneHook: hook,
            multispeed: 1,
            numSids: 1,
            sidModels: ["8580"]);

        var snapshot = PreviewTrackerSnapshot.Build(
            alloc.ChRows, totalRows, 0.125, 16, 4, 4, 4, 1, 1, totalRows, [SidChipModel.Mos8580], alloc.Instruments, alloc.Tables);
        Assert.Equal(0, snapshot.CountChipFilterConflicts(0));

        // Phrase 1 (rows 48..78) must remain HP-filtered (mode == "HP", hardware $D417 mask != 0), not bypassed.
        var phrase1Filter = snapshot.GetChipFilterStateAt(0, 50);
        Assert.Equal("HP", phrase1Filter.Mode);
        Assert.True(phrase1Filter.FilterPtr > 0);
        int phrase1Mask = alloc.Tables.FtR[phrase1Filter.FilterPtr - 1] & 0x07;
        Assert.NotEqual(0, phrase1Mask);

        int dryBassCh = Enumerable.Range(0, 3)
            .First(v => alloc.ChRows[v][48..].Any(r => r.Inst > 0 && string.Equals(alloc.Instruments[r.Inst - 1].SidFontTierKind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(0, phrase1Mask & (1 << dryBassCh));
    }

    private static void AssertDryVoicesExcludedFromChipD417(
        SidFontStack stack,
        List<QuantizedEvent> events,
        int totalRows,
        int dryTrackIdx,
        int filteredTrackIdx,
        bool expectSectionFilter)
    {
        var tables = new SongTables();
        var optRes = SongMixPostOptimizer.Optimize(new MixOptimizationRequest
        {
            ActiveCleanEvents = events,
            PercEvents = [],
            TotalRows = totalRows,
            BarRows = 16,
            SecPerRow = 0.125,
            NumSids = 1,
            SidModels = ["8580"],
            Multispeed = 1,
            FilterRouting = "auto",
            Instruments = [],
            Tables = tables,
            SidFontStack = stack,
            Effort = MixOptimizationEffort.Fast,
            EnableComboSuggestions = false,
            EnableSf2PostOptimization = false,
        }, ct: TestContext.Current.CancellationToken);

        var autotuneResult = optRes.AutotuneResult;
        ArgumentNullException.ThrowIfNull(autotuneResult);
        var eventInstMap = autotuneResult.EventInstMap;
        ArgumentNullException.ThrowIfNull(eventInstMap);

        bool hasChip0SecFilter = autotuneResult.SectionFtPtrsByChip is { Count: > 0 } secMap
            && secMap.TryGetValue(0, out var chip0SecMap)
            && chip0SecMap.Values.Any(fp => fp > 0);
        Assert.Equal(expectSectionFilter, hasChip0SecFilter);

        var hook = new MixResultOverlayHook(autotuneResult, optRes.Tables, optRes.Instruments);
        var alloc = ChannelAllocator.AllocateThreeChannels(
            events,
            totalRows: totalRows,
            autotune: true,
            secPerRow: 0.125,
            sidModel: "8580",
            barRows: 16,
            autotuneHook: hook,
            multispeed: 1,
            numSids: 1,
            sidModels: ["8580"]);

        var snapshot = PreviewTrackerSnapshot.Build(
            alloc.ChRows, totalRows, 0.125, 16, 4, 4, 4, 1, 1, totalRows, [SidChipModel.Mos8580], alloc.Instruments, alloc.Tables);
        Assert.Equal(0, snapshot.CountChipFilterConflicts(0));

        int origDryInstId = eventInstMap[events.First(e => e.Trk == dryTrackIdx).Id];
        int origFiltInstId = eventInstMap[events.First(e => e.Trk == filteredTrackIdx).Id];
        var dryOrigInst = optRes.Instruments.First(i => i.Id == origDryInstId);
        var filtOrigInst = optRes.Instruments.First(i => i.Id == origFiltInstId);

        var dryInstIds = alloc.Instruments
            .Where(i => (i.Name == dryOrigInst.Name || i.Name.StartsWith(dryOrigInst.Name + " ", StringComparison.Ordinal))
                        && string.Equals(i.SidFontTierKind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase))
            .Select(i => i.Id)
            .ToHashSet();
        Assert.NotEmpty(dryInstIds);

        var filtInstIds = alloc.Instruments
            .Where(i => i.Name == filtOrigInst.Name || i.Name.StartsWith(filtOrigInst.Name + " ", StringComparison.Ordinal))
            .Select(i => i.Id)
            .ToHashSet();
        Assert.NotEmpty(filtInstIds);

        int dryCh = -1;
        int filtCh = -1;
        for (int v = 0; v < 3; v++)
        {
            if (alloc.ChRows[v].Any(r => dryInstIds.Contains(r.Inst)))
                dryCh = v;
            if (alloc.ChRows[v].Any(r => filtInstIds.Contains(r.Inst)))
                filtCh = v;
        }
        Assert.True(dryCh is >= 0 and <= 2,
            $"dryCh={dryCh}, filtCh={filtCh}, dryOrig='{dryOrigInst.Name}', dryIds=[{string.Join(",", dryInstIds)}], chInsts=["
            + string.Join("; ", Enumerable.Range(0, alloc.ChRows.Length).Select(v => $"ch{v}:" + string.Join(",", alloc.ChRows[v].Where(r => r.Inst > 0).Select(r => (int)r.Inst).Distinct())))
            + "], insts=[" + string.Join(",", alloc.Instruments.Select(i => $"{i.Id}:{i.Name}")) + "]");
        Assert.True(filtCh is >= 0 and <= 2,
            $"filtCh={filtCh}, dryCh={dryCh}, filtOrig='{filtOrigInst.Name}', filtIds=[{string.Join(",", filtInstIds)}], chInsts=["
            + string.Join("; ", Enumerable.Range(0, 3).Select(v => $"ch{v}:" + string.Join(",", alloc.ChRows[v].Where(r => r.Inst > 0).Select(r => (int)r.Inst).Distinct())))
            + "], insts=[" + string.Join(",", alloc.Instruments.Select(i => $"{i.Id}:{i.Name}")) + "]");
        Assert.NotEqual(dryCh, filtCh);

        // Simulate hardware GT2 tick-0 $D417 filter pointer progression across all rows.
        int activeFp = 0;
        var curInst = new int[3];
        bool sawFilteredMaskOnLead = false;
        for (int r = 0; r < totalRows; r++)
        {
            for (int v = 0; v < 3; v++)
            {
                var row = alloc.ChRows[v][r];
                if (row.Inst > 0)
                    curInst[v] = row.Inst;

                if (row.Cmd == Gt2Constants.CmdStopFilter && row.Data == 0)
                {
                    activeFp = 0;
                }
                else if (row.Cmd == Gt2Constants.CmdSetFilterPtr && row.Data > 0)
                {
                    activeFp = row.Data;
                }
                else if (row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
                         && row.Cmd != Gt2Constants.CmdTonePorta
                         && curInst[v] > 0)
                {
                    var ins = alloc.Instruments[curInst[v] - 1];
                    if (ins.FtPtr > 0)
                        activeFp = ins.FtPtr;
                }
            }

            if (activeFp > 0 && activeFp <= alloc.Tables.FtL.Count
                && alloc.Tables.FtL[activeFp - 1] >= 0x80
                && alloc.Tables.FtL[activeFp - 1] != Gt2Constants.TableEndJump)
            {
                int mask = alloc.Tables.FtR[activeFp - 1] & 0x07;
                if ((mask & (1 << filtCh)) != 0)
                    sawFilteredMaskOnLead = true;
                if (dryInstIds.Contains(curInst[dryCh]))
                    Assert.Equal(0, mask & (1 << dryCh));
            }
        }

        Assert.True(sawFilteredMaskOnLead, "Expected filtered track to actually route through the SID chip filter.");
    }

    [Fact]
    public void OptimizeArrangement_UsesCompactUnfiltered1v_AndSensitivityWeightedDryFallback()
    {
        // Part A: cell has filtered_1v + unfiltered 1V compact (no dry_1v). When filters are disallowed,
        // the optimizer must select the real measured 'compact' tier rather than synthesizing a dummy 'dry_1v'.
        var secondaryCompact = MakeProgramEntry(
            prog: 48,
            name: "CompactDry",
            cells:
            [
                MakeCell("mid", "long", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.25f, layerVol: 15, baseS: 8, wave: 0x21,
                        filter: MakeFilter(Gt2Constants.FilterLp, 0xC0, 0)),
                    MakeTier(SidFontTierKinds.Compact, voices: 1, loss: 0.28f, layerVol: 15, baseS: 8, wave: 0x21))
            ]);
        var eventsA = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 48, r0: 0, r1: 16, pitch: 55, vel: 90, dyn: 0.8, isAccomp: true),
        };
        var phrasesA = PhraseSegmenter.SegmentPhrases(eventsA, totalRows: 16, barRows: 16, secPerRow: 0.125);
        var stackA = MakeStack([secondaryCompact]);
        var analysesA = ArrangementTrellisOptimizer.AnalyzeTrackAmbitusAndCoherence(
            eventsA, 0.125, stackA, numSids: 1, chipModels: ["8580"], filterAllowed: false, multispeed: 1)
            .ToDictionary(a => a.TrackIndex);
        var resA = ArrangementTrellisOptimizer.OptimizeArrangement(
            phrasesA, analysesA, [], new SongTables(), stackA,
            numSids: 1, chipModels: ["8580"], filterAllowed: false, layering: false, multispeed: 1);
        Assert.Equal(SidFontTierKinds.Compact, resA.PhraseDecisions[0].TrackTiers[0]);

        // Part B: both tracks only have filtered_1v (no unfiltered 1V tier) with equal loss and equal prominence.
        // Resonant BP noise must beat mild high-cutoff LP sawtooth for the single 8580 hardware filter.
        var mildLpOnly = MakeProgramEntry(
            prog: 10,
            name: "MildLpOnly",
            cells:
            [
                MakeCell("mid", "long", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.50f, layerVol: 15, baseS: 8, wave: 0x21,
                        filter: MakeFilter(Gt2Constants.FilterLp, 0xF0, 0)))
            ]);
        var resonantBpNoiseOnly = MakeProgramEntry(
            prog: 11,
            name: "ResBpNoiseOnly",
            cells:
            [
                MakeCell("mid", "long", "mid", "retrigger",
                    MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.50f, layerVol: 15, baseS: 8, wave: 0x81,
                        filter: MakeFilter(Gt2Constants.FilterBp, 0x28, 12)))
            ]);
        var eventsB = new List<QuantizedEvent>
        {
            MakeEvent(id: 1, trk: 0, prog: 10, r0: 0, r1: 16, pitch: 60, vel: 100, dyn: 0.9, isAccomp: true),
            MakeEvent(id: 2, trk: 1, prog: 11, r0: 0, r1: 16, pitch: 60, vel: 100, dyn: 0.9, isAccomp: true),
        };
        var phrasesB = PhraseSegmenter.SegmentPhrases(eventsB, totalRows: 16, barRows: 16, secPerRow: 0.125);
        var stackB = MakeStack([mildLpOnly, resonantBpNoiseOnly]);
        var analysesB = ArrangementTrellisOptimizer.AnalyzeTrackAmbitusAndCoherence(
            eventsB, 0.125, stackB, numSids: 1, chipModels: ["8580"], filterAllowed: true, multispeed: 1)
            .ToDictionary(a => a.TrackIndex);
        var resB = ArrangementTrellisOptimizer.OptimizeArrangement(
            phrasesB, analysesB, [], new SongTables(), stackB,
            numSids: 1, chipModels: ["8580"], filterAllowed: true, layering: false, multispeed: 1);
        Assert.Equal(1, resB.PhraseDecisions[0].ChipFilters[0].OwnerTrackIndex);
    }

    private sealed class MixResultOverlayHook(
        AutotuneResult overlay,
        SongTables overlayTables,
        IReadOnlyList<InstrumentDef> overlayInstruments) : IAutotuneHook
    {
        public AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
        {
            request.Tables.WtL.Clear(); request.Tables.WtL.AddRange(overlayTables.WtL);
            request.Tables.WtR.Clear(); request.Tables.WtR.AddRange(overlayTables.WtR);
            request.Tables.PtL.Clear(); request.Tables.PtL.AddRange(overlayTables.PtL);
            request.Tables.PtR.Clear(); request.Tables.PtR.AddRange(overlayTables.PtR);
            request.Tables.FtL.Clear(); request.Tables.FtL.AddRange(overlayTables.FtL);
            request.Tables.FtR.Clear(); request.Tables.FtR.AddRange(overlayTables.FtR);
            request.Tables.StL.Clear(); request.Tables.StL.AddRange(overlayTables.StL);
            request.Tables.StR.Clear(); request.Tables.StR.AddRange(overlayTables.StR);

            int maxId = overlayInstruments.Max(i => i.Id);
            request.Instruments.Clear();
            for (int id = 1; id <= maxId; id++)
                request.Instruments.Add(new InstrumentDef { Id = id, Name = $"Slot #{id:D2}" });
            foreach (var ins in overlayInstruments)
            {
                if (ins.Id >= 1 && ins.Id <= request.Instruments.Count)
                    request.Instruments[ins.Id - 1] = ins.Clone();
            }

            return overlay;
        }
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
